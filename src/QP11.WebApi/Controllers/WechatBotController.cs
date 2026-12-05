using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;

namespace QP11.WebApi.Controllers;

/// <summary>
/// 微信机器人配置下发接口 — 机器人服务启动/定时拉取桌面端配置。
/// 鉴权：请求头 X-Bot-Key（见 Program.cs 认证中间件）。
/// </summary>
[ApiController]
[Route("api/wechat-bot")]
public class WechatBotController : ControllerBase
{
    private readonly IConfiguration _config;
    private readonly ILogger<WechatBotController> _logger;
    private readonly Services.ShortLinkService _shortLinks;
    private static readonly object _writeLock = new();

    public WechatBotController(IConfiguration config, ILogger<WechatBotController> logger,
        Services.ShortLinkService shortLinks)
    {
        _config = config;
        _logger = logger;
        _shortLinks = shortLinks;
    }

    /// <summary>获取微信机器人配置（appsettings.json 的 WechatBot 节）</summary>
    [HttpGet("config")]
    public IActionResult GetConfig()
    {
        var section = _config.GetSection("WechatBot");
        var enabled = bool.TryParse(section["Enabled"], out var en) && en;
        var watchGroups = section.GetSection("WatchGroups").Get<string[]>() ?? Array.Empty<string>();

        _logger.LogInformation("[WechatBot] 配置下发，Enabled={Enabled} WatchGroups={Count}", enabled, watchGroups.Length);
        return Ok(new
        {
            enabled,
            watchGroups,
            llm = new
            {
                provider = section["Llm:Provider"] ?? "",
                apiKey = section["Llm:ApiKey"] ?? "",
                baseUrl = section["Llm:BaseUrl"] ?? "",
                model = section["Llm:Model"] ?? ""
            },
            // 回复模板为空时（客户机 appsettings.json 缺 ReplyTemplate 键）用默认模板兜底
            replyTemplate = string.IsNullOrWhiteSpace(section["ReplyTemplate"])
                ? Services.WechatBotDefaults.ReplyTemplate
                : section["ReplyTemplate"]!,
            fitment = new
            {
                enabled = bool.TryParse(section["Fitment:Enabled"], out var fitOn) && fitOn,
                linkBaseUrl = section["Fitment:LinkBaseUrl"] ?? "",
                linkSecret = section["Fitment:LinkSecret"] ?? "",
                linkHours = int.TryParse(section["Fitment:LinkHours"], out var hours) && hours > 0 ? hours : 168
            }
        });
    }

    /// <summary>
    /// 管理员在群里发指令时，机器人调用本接口增删监听群（写回 appsettings.json）。
    /// </summary>
    [HttpPost("watch-groups")]
    public IActionResult UpdateWatchGroups([FromBody] WatchGroupsRequest? request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Group))
            return BadRequest(new { error = "group 不能为空" });

        var action = (request.Action ?? "").Trim().ToLowerInvariant();
        if (action != "add" && action != "remove")
            return BadRequest(new { error = "action 只支持 add / remove" });

        try
        {
            lock (_writeLock)
            {
                var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
                var json = JsonNode.Parse(System.IO.File.ReadAllText(path))?.AsObject() ?? new JsonObject();

                if (json["WechatBot"] is not JsonObject section)
                {
                    section = new JsonObject();
                    json["WechatBot"] = section;
                }

                var names = new List<string>();
                if (section["WatchGroups"] is JsonArray oldArr)
                {
                    foreach (var n in oldArr)
                    {
                        var s = n?.ToString();
                        if (!string.IsNullOrWhiteSpace(s)) names.Add(s);
                    }
                }

                var group = request.Group.Trim();
                if (action == "add")
                {
                    if (!names.Any(n => string.Equals(n, group, StringComparison.OrdinalIgnoreCase)))
                        names.Add(group);
                }
                else
                {
                    names.RemoveAll(n => string.Equals(n, group, StringComparison.OrdinalIgnoreCase));
                }

                var arr = new JsonArray();
                foreach (var n in names) arr.Add(n);
                section["WatchGroups"] = arr;

                System.IO.File.WriteAllText(path,
                    json.ToJsonString(new JsonSerializerOptions
                    {
                        WriteIndented = true,
                        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
                    }),
                    new UTF8Encoding(false));

                _logger.LogInformation("[WechatBot] 监听群已更新({Action}): {Group}，当前共 {Count} 个",
                    action, group, names.Count);
                return Ok(new { success = true, watchGroups = names });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[WechatBot] 更新监听群失败");
            return StatusCode(500, new { error = "更新监听群失败：" + ex.Message });
        }
    }

    /// <summary>
    /// 机器人换取配件详情页短链：签名在服务端完成（LinkSecret 不再下发给机器人），
    /// 返回形如 {LinkBaseUrl}/s/{code} 的短链接。
    /// </summary>
    [HttpPost("short-link")]
    public IActionResult CreateShortLink([FromBody] ShortLinkRequest? request)
    {
        var vin = (request?.Vin ?? "").Trim().ToUpperInvariant();
        if (vin.Length != 17)
            return BadRequest(new { error = "vin 必须是 17 位车架号" });

        var keyword = (request?.Keyword ?? "").Trim();
        var hours = request?.Hours ?? 168;
        if (hours < 1) hours = 168;
        if (hours > 24 * 365) hours = 24 * 365; // 上限一年

        var base_url = NormalizeBaseUrl(_config["WechatBot:Fitment:LinkBaseUrl"] ?? "");
        if (string.IsNullOrWhiteSpace(base_url))
            return StatusCode(500, new { error = "未配置配件详情页地址（WechatBot:Fitment:LinkBaseUrl）" });

        try
        {
            var exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + hours * 3600L;
            var code = _shortLinks.Create(vin, exp, keyword);
            var url = $"{base_url}/s/{code}";
            _logger.LogInformation("[WechatBot] 短链创建 VIN={Vin} KW={Kw} Code={Code}", vin, keyword, code);
            return Ok(new { success = true, url, code });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[WechatBot] 短链创建失败 VIN={Vin}", vin);
            return StatusCode(500, new { error = "短链创建失败：" + ex.Message });
        }
    }

    /// <summary>规范化详情页地址：补 http:// 与默认端口 5000（与机器人端 normalize_base_url 一致）。</summary>
    private static string NormalizeBaseUrl(string url)
    {
        url = (url ?? "").Trim().TrimEnd('/');
        if (url.Length == 0) return "";
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "http://" + url;
        var uri = new Uri(url);
        var host = uri.Authority;
        if (!host.Contains(':')) host += ":5000";
        return $"{uri.Scheme}://{host}";
    }
}

public class WatchGroupsRequest
{
    /// <summary>add / remove</summary>
    public string? Action { get; set; }
    public string? Group { get; set; }
}

public class ShortLinkRequest
{
    /// <summary>17 位车架号</summary>
    public string? Vin { get; set; }
    /// <summary>品类筛选关键词（可空）</summary>
    public string? Keyword { get; set; }
    /// <summary>有效期小时数（默认 168）</summary>
    public int Hours { get; set; } = 168;
}
