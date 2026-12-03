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
    private static readonly object _writeLock = new();

    public WechatBotController(IConfiguration config, ILogger<WechatBotController> logger)
    {
        _config = config;
        _logger = logger;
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
            ocr = new
            {
                enhanceSmallText = !bool.TryParse(section["Ocr:EnhanceSmallText"], out var ocrOn) || ocrOn
            },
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
}

public class WatchGroupsRequest
{
    /// <summary>add / remove</summary>
    public string? Action { get; set; }
    public string? Group { get; set; }
}
