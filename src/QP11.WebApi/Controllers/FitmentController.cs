using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using QP11.Core.Entities;
using QP11.Core.Interfaces;
using QP11.Services;

namespace QP11.WebApi.Controllers;

/// <summary>
/// 配件适配详情页 — 供业务员在 B 点内网直接打开（无需登录）。
/// 链接带 HMAC 签名与有效期；页面不展示价格、不展示完整车架号。
/// </summary>
[ApiController]
public class FitmentController : ControllerBase
{
    private readonly IVinQueryService _vin;
    private readonly IVinLocalMatchService _localMatch;
    private readonly IMemoryCache _cache;
    private readonly IConfiguration _config;
    private readonly ILogger<FitmentController> _logger;
    private readonly Services.ShortLinkService _shortLinks;

    public FitmentController(
        IVinQueryService vin,
        IVinLocalMatchService localMatch,
        IMemoryCache cache,
        IConfiguration config,
        ILogger<FitmentController> logger,
        Services.ShortLinkService shortLinks)
    {
        _vin = vin;
        _localMatch = localMatch;
        _cache = cache;
        _config = config;
        _logger = logger;
        _shortLinks = shortLinks;
    }

    /// <summary>配件适配详情页：/vinfit?vin=xxx&amp;exp=unix秒&amp;sig=hmac</summary>
    [HttpGet("/vinfit")]
    public async Task<IActionResult> Page(
        [FromQuery] string? vin,
        [FromQuery] string? exp,
        [FromQuery] string? sig,
        [FromQuery] string? kw,
        CancellationToken ct)
    {
        var secret = _config["WechatBot:Fitment:LinkSecret"] ?? "";
        if (string.IsNullOrWhiteSpace(secret))
            return Html(ErrorPage("服务未配置", "请联系管理员在 QP11 中配置配件卡片链接密钥。"));

        vin = (vin ?? "").Trim().ToUpperInvariant();
        if (vin.Length != 17)
            return Html(ErrorPage("车架号无效", "链接中的车架号格式不正确。"));

        if (!long.TryParse(exp, out var expUnix))
            return Html(ErrorPage("链接无效", "链接缺少有效期参数。"));

        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expUnix)
            return Html(ErrorPage("链接已过期", "请联系业务员重新发送车架号。"));

        var keyword = (kw ?? "").Trim();
        var expect = Sign(secret, vin, expUnix, keyword);
        var actual = (sig ?? "").Trim().ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(expect), Encoding.ASCII.GetBytes(actual)))
            return Html(ErrorPage("链接无效", "签名校验失败，请让业务员重新发送。"));

        return await RenderFitment(vin, keyword, ct);
    }

    /// <summary>短链详情页：/s/{code}，短码即访问凭证（ShortLinkService 随机生成，不可枚举）。</summary>
    [HttpGet("/s/{code}")]
    public async Task<IActionResult> ShortLink(string code, CancellationToken ct)
    {
        code = (code ?? "").Trim();
        if (code.Length == 0 || code.Length > 32)
            return Html(ErrorPage("链接无效", "短链格式不正确，请联系业务员重新发送。"));

        var rec = _shortLinks.Resolve(code);
        if (rec == null)
            return Html(ErrorPage("链接无效或已过期", "请联系业务员重新发送车架号。"));

        return await RenderFitment(rec.Vin, rec.Keyword, ct);
    }

    /// <summary>查询并渲染适配详情页（长链接与短链共用；5 分钟页面缓存）。</summary>
    private async Task<IActionResult> RenderFitment(string vin, string keyword, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(25));

            var cacheKey = $"vinfit:{vin}|{keyword}";
            if (!_cache.TryGetValue(cacheKey, out FitmentViewData? data) || data == null)
            {
                data = await BuildAsync(vin, keyword, cts.Token);
                if (data != null)
                    _cache.Set(cacheKey, data, TimeSpan.FromMinutes(5));
            }

            if (data == null)
                return Html(ErrorPage("查询失败", "车架号解析失败或数据源暂时不可用，请稍后重试。"));

            _logger.LogInformation("[Fitment] 详情页打开 VIN={Vin} KW={Kw} 配件数={Count}", vin, keyword, data.Total);
            return Html(RenderPage(vin, data));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Fitment] 详情页查询异常 VIN={Vin}", vin);
            return Html(ErrorPage("查询失败", "服务暂时不可用，请稍后重试。"));
        }
    }

    private async Task<FitmentViewData?> BuildAsync(string vin, string keyword, CancellationToken ct)
    {
        var vehicle = await _vin.DecodeVinAsync(vin, ct);
        if (vehicle == null) return null;

        var data = new FitmentViewData { Vehicle = vehicle };

        if (_vin.GetLoggedInSources().Count == 0)
        {
            data.SourcesUnavailable = true;
            return data;
        }

        var categories = new List<FitmentCategory>();
        var first = await _vin.GetPartCardsAsync(vin, vehicle, 1, ct);
        if (first == null && _vin.GetLoggedInSources().Count == 0)
        {
            data.SourcesUnavailable = true;
            return data;
        }

        if (first != null)
        {
            foreach (var c in first.Categories)
                categories.Add(new FitmentCategory { Name = c.CategoryName ?? "其他配件", Items = [.. c.Products] });

            // 最多再取 2 页，避免页面加载过慢
            var maxPage = Math.Min(first.Pages, 3);
            for (var page = 2; page <= maxPage; page++)
            {
                var next = await _vin.GetPartCardsAsync(vin, vehicle, page, ct);
                if (next == null) break;
                foreach (var c in next.Categories)
                {
                    var exist = categories.FirstOrDefault(x => x.Name == (c.CategoryName ?? "其他配件"));
                    if (exist != null) exist.Items.AddRange(c.Products);
                    else categories.Add(new FitmentCategory { Name = c.CategoryName ?? "其他配件", Items = [.. c.Products] });
                }
            }
        }

        // 按客户文字筛选品类（如“前减总成 下摆臂 拉杆”）；未命中时回退全部
        var pairs = categories
            .SelectMany(c => c.Items.Select(p => (Category: c.Name, Card: p)))
            .ToList();
        var filter = PartKeywordMatcher.Filter(pairs, keyword, vin);
        data.FilterText = filter.CleanText;
        data.FilterTerms = filter.Terms;
        data.FilterApplied = filter.Applied;
        data.FilterFallback = filter.Fallback;
        if (filter.Applied)
        {
            var allowed = new HashSet<VinPartCard>(pairs.Select(x => x.Card));
            foreach (var c in categories)
                c.Items = c.Items.Where(allowed.Contains).ToList();
        }

        var allCards = categories.SelectMany(c => c.Items).ToList();
        if (allCards.Count > 0)
        {
            try
            {
                await _localMatch.EnrichWithLocalDataAsync(allCards, vehicle);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Fitment] 本地库存匹配失败 VIN={Vin}", vin);
            }
        }

        // 本地有货优先，其余保持原顺序
        foreach (var c in categories)
            c.Items = c.Items.OrderByDescending(p => p.StockAmount > 0).ToList();

        data.Categories = categories.Where(c => c.Items.Count > 0).ToList();
        data.Total = data.Categories.Sum(c => c.Items.Count);
        data.InStock = allCards.Count(p => p.StockAmount > 0);
        return data;
    }

    private static string Sign(string secret, string vin, long expUnix, string keyword)
    {
        var payload = Encoding.UTF8.GetBytes($"{vin}|{expUnix}|{keyword}");
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(payload)).ToLowerInvariant();
    }

    private static string RenderPage(string vin, FitmentViewData data)
    {
        var v = data.Vehicle;
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1,maximum-scale=1,viewport-fit=cover\">");
        sb.Append("<meta name=\"theme-color\" content=\"#1f6feb\">");
        sb.Append("<title>配件适配结果</title><style>");
        sb.Append(":root{--blue:#1f6feb;--bg:#f2f4f7;--text:#1f2329;--gray:#8a9099;--line:#eef0f2}");
        sb.Append("*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}");
        sb.Append("body{margin:0;background:var(--bg);color:var(--text);font-family:-apple-system,BlinkMacSystemFont,\"Segoe UI\",\"PingFang SC\",\"Microsoft YaHei\",sans-serif;font-size:14px}");
        sb.Append(".wrap{max-width:720px;margin:0 auto;padding-bottom:28px}");
        sb.Append(".hero{background:linear-gradient(135deg,#1f6feb,#3b82f6);color:#fff;padding:22px 18px 30px}");
        sb.Append(".hero h1{margin:0;font-size:20px;font-weight:600;letter-spacing:.5px}");
        sb.Append(".hero .sub{margin-top:6px;font-size:14px;opacity:.92}");
        sb.Append(".chips{display:flex;flex-wrap:wrap;gap:6px;margin-top:12px}");
        sb.Append(".chip{font-size:12px;padding:4px 10px;border-radius:999px;background:rgba(255,255,255,.18)}");
        sb.Append(".stats{display:flex;gap:10px;margin:-16px 12px 0;position:relative}");
        sb.Append(".stat{flex:1;background:#fff;border-radius:14px;padding:14px;text-align:center;box-shadow:0 4px 14px rgba(31,111,235,.10)}");
        sb.Append(".stat b{display:block;font-size:24px;color:var(--blue);line-height:1.2}.stat span{font-size:12px;color:var(--gray)}");
        sb.Append(".filterbar{margin:10px 12px 0;font-size:12px;color:var(--blue);background:#eef4ff;border-radius:10px;padding:8px 12px}");
        sb.Append(".block{background:#fff;border-radius:14px;margin:12px;padding:12px 14px;box-shadow:0 1px 4px rgba(0,0,0,.04)}");
        sb.Append(".cat-head{display:flex;align-items:center;justify-content:space-between;padding:6px 2px 10px;border-bottom:1px solid var(--line)}");
        sb.Append(".cat-name{font-size:15px;font-weight:600;padding-left:8px;border-left:4px solid var(--blue)}");
        sb.Append(".cat-count{font-size:12px;color:var(--gray)}");
        sb.Append(".item{display:flex;gap:12px;padding:12px 0;border-bottom:1px dashed var(--line)}");
        sb.Append(".item:last-child{border-bottom:0;padding-bottom:4px}");
        sb.Append(".thumb{position:relative;width:84px;height:84px;flex:0 0 84px;border-radius:10px;overflow:hidden;background:#f5f6f7;display:flex;align-items:center;justify-content:center}");
        sb.Append(".thumb img{width:100%;height:100%;object-fit:cover;display:block;background:#fff}");
        sb.Append(".thumb .ph{position:absolute;top:50%;left:50%;transform:translate(-50%,-50%);font-size:11px;color:#b9bec7}");
        sb.Append(".meta{flex:1;min-width:0;display:flex;flex-direction:column;justify-content:center}");
        sb.Append(".name{font-size:15px;font-weight:600;line-height:1.35;display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical;overflow:hidden}");
        sb.Append(".model{margin-top:5px;font-size:12px;color:var(--gray);word-break:break-all;line-height:1.4}");
        sb.Append(".badge{display:inline-block;align-self:flex-start;margin-top:7px;font-size:12px;padding:3px 9px;border-radius:999px}");
        sb.Append(".badge.ok{background:#e8f7ee;color:#1a7f37}.badge.no{background:#f2f3f5;color:#8a9099}");
        sb.Append(".warn{background:#fff7e6;color:#ad6800;border-radius:12px;margin:12px;padding:12px 14px;font-size:13px;line-height:1.6}");
        sb.Append(".tip{font-size:12px;color:var(--gray);text-align:center;margin:18px 16px 0;line-height:1.7}");
        sb.Append(".viewer{position:fixed;inset:0;background:rgba(0,0,0,.92);display:none;align-items:center;justify-content:center;z-index:99;padding:16px}");
        sb.Append(".viewer.show{display:flex}.viewer img{max-width:100%;max-height:100%;border-radius:8px}");
        sb.Append(".err{background:#fff;border-radius:14px;margin:24px 12px;padding:32px 18px;text-align:center}");
        sb.Append(".err h2{font-size:18px;margin:0 0 10px}.err p{color:var(--gray);font-size:14px;margin:0;line-height:1.7}");
        sb.Append("</style></head><body><div class=\"wrap\">");

        sb.Append("<header class=\"hero\"><h1>配件适配结果</h1><div class=\"sub\">");
        sb.Append(WebUtility.HtmlEncode(string.Join(" · ", new[]
            { v.Brand, v.Series, v.Models, v.DisplacementWithT }
            .Where(x => !string.IsNullOrWhiteSpace(x)))));
        sb.Append("</div><div class=\"chips\">");
        AppendChip(sb, "VIN ···" + vin[^6..]);
        AppendChip(sb, v.YearRange);
        AppendChip(sb, v.DriveMode);
        AppendChip(sb, v.GearboxType);
        sb.Append("</div></header>");

        sb.Append("<div class=\"stats\">");
        sb.Append("<div class=\"stat\"><b>").Append(data.Total).Append("</b><span>适配配件</span></div>");
        sb.Append("<div class=\"stat\"><b>").Append(data.InStock).Append("</b><span>本地有货</span></div>");
        sb.Append("</div>");

        if (data.FilterApplied && data.FilterTerms.Count > 0)
            sb.Append("<div class=\"filterbar\">筛选：")
              .Append(WebUtility.HtmlEncode(string.Join(" · ", data.FilterTerms)))
              .Append("</div>");
        else if (data.FilterFallback)
            sb.Append("<div class=\"warn\">未匹配到「")
              .Append(WebUtility.HtmlEncode(data.FilterText))
              .Append("」相关配件，已显示全部适配配件。</div>");

        if (data.SourcesUnavailable)
            sb.Append("<div class=\"warn\">配件数据源未登录，暂时无法查询适配配件。请联系管理员在 QP11 中登录 318car / 品秀。</div>");
        else if (data.Total == 0)
            sb.Append("<div class=\"warn\">该车型暂无适配配件数据。</div>");
        else
        {
            foreach (var cat in data.Categories)
            {
                sb.Append("<section class=\"block\"><div class=\"cat-head\"><span class=\"cat-name\">")
                  .Append(WebUtility.HtmlEncode(cat.Name)).Append("</span><span class=\"cat-count\">")
                  .Append(cat.Items.Count).Append(" 项</span></div>");

                foreach (var p in cat.Items)
                {
                    var img = SafeImageUrl(p.FirstImgUrl);
                    sb.Append("<div class=\"item\">");
                    if (img != null)
                    {
                        var safe = WebUtility.HtmlEncode(img);
                        sb.Append("<div class=\"thumb\" data-src=\"").Append(safe)
                          .Append("\" onclick=\"openViewer(this.dataset.src)\">")
                          .Append("<span class=\"ph\">暂无图片</span>")
                          .Append("<img loading=\"lazy\" src=\"").Append(safe)
                          .Append("\" alt=\"\" onerror=\"this.remove()\"></div>");
                    }
                    else
                    {
                        sb.Append("<div class=\"thumb\"><span class=\"ph\">暂无图片</span></div>");
                    }

                    sb.Append("<div class=\"meta\"><div class=\"name\">")
                      .Append(WebUtility.HtmlEncode(p.Name ?? "未命名配件")).Append("</div>");
                    var model = string.IsNullOrWhiteSpace(p.Model) ? p.PartNumber : p.Model;
                    if (!string.IsNullOrWhiteSpace(model))
                        sb.Append("<div class=\"model\">").Append(WebUtility.HtmlEncode(model)).Append("</div>");
                    if (p.StockAmount > 0)
                        sb.Append("<span class=\"badge ok\">有货 ").Append(p.StockAmount).Append("</span>");
                    else
                        sb.Append("<span class=\"badge no\">缺货</span>");
                    sb.Append("</div></div>");
                }
                sb.Append("</section>");
            }
        }

        sb.Append("<div class=\"tip\">数据来源：318car / 品秀 · 本地库存仅供参考<br>")
          .Append(WebUtility.HtmlEncode(DateTime.Now.ToString("yyyy-MM-dd HH:mm")))
          .Append(" 更新</div>");
        sb.Append("</div>");
        sb.Append("<div class=\"viewer\" id=\"viewer\" onclick=\"this.classList.remove('show')\">")
          .Append("<img id=\"viewerImg\" alt=\"\"></div>");
        sb.Append("<script>function openViewer(u){if(!u)return;")
          .Append("document.getElementById('viewerImg').src=u;")
          .Append("document.getElementById('viewer').classList.add('show');}</script>");
        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static void AppendChip(StringBuilder sb, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        sb.Append("<span class=\"chip\">").Append(WebUtility.HtmlEncode(text)).Append("</span>");
    }

    /// <summary>只允许 http/https 图片地址，防止 javascript: 等伪协议。</summary>
    private static string? SafeImageUrl(string? url)
    {
        var u = (url ?? "").Trim();
        if (u.StartsWith("//")) u = "http:" + u;
        if (u.Length == 0) return null;
        return Uri.TryCreate(u, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.ToString()
            : null;
    }

    private static string ErrorPage(string title, string message)
    {
        return "<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">" +
               "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1,viewport-fit=cover\">" +
               "<title>配件适配结果</title><style>" +
               "body{margin:0;background:#f2f4f7;color:#1f2329;" +
               "font-family:-apple-system,BlinkMacSystemFont,\"PingFang SC\",\"Microsoft YaHei\",sans-serif}" +
               ".hero{background:linear-gradient(135deg,#1f6feb,#3b82f6);color:#fff;padding:22px 18px}" +
               ".hero h1{margin:0;font-size:20px;font-weight:600}" +
               ".err{background:#fff;border-radius:14px;margin:16px 12px;padding:32px 18px;text-align:center;" +
               "box-shadow:0 4px 14px rgba(31,111,235,.08)}" +
               ".err h2{font-size:18px;margin:0 0 10px}.err p{color:#8a9099;font-size:14px;margin:0;line-height:1.7}" +
               "</style></head><body><div class=\"hero\"><h1>配件适配结果</h1></div>" +
               "<div class=\"err\"><h2>" + WebUtility.HtmlEncode(title) + "</h2><p>" +
               WebUtility.HtmlEncode(message) + "</p></div></body></html>";
    }

    private ContentResult Html(string html)
        => Content(html, "text/html; charset=utf-8");

    private sealed class FitmentCategory
    {
        public string Name { get; set; } = "";
        public List<VinPartCard> Items { get; set; } = [];
    }

    private sealed class FitmentViewData
    {
        public VinDecodeResult Vehicle { get; set; } = new();
        public List<FitmentCategory> Categories { get; set; } = [];
        public int Total { get; set; }
        public int InStock { get; set; }
        public bool SourcesUnavailable { get; set; }

        // 品类筛选状态
        public string FilterText { get; set; } = "";
        public List<string> FilterTerms { get; set; } = [];
        public bool FilterApplied { get; set; }
        public bool FilterFallback { get; set; }
    }
}
