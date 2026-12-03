using Microsoft.AspNetCore.Mvc;
using QP11.Core.Interfaces;
using QP11.Services;

namespace QP11.WebApi.Controllers;

/// <summary>
/// VIN 解码接口 — 供微信机器人服务调用。
/// 鉴权：请求头 X-Bot-Key（见 Program.cs 认证中间件），与 Web 用户 Token 隔离。
/// </summary>
[ApiController]
[Route("api/vin")]
public class VinController : ControllerBase
{
    private readonly IVinQueryService _vinQueryService;
    private readonly IVinLocalMatchService _localMatchService;
    private readonly ILogger<VinController> _logger;

    public VinController(IVinQueryService vinQueryService,
        IVinLocalMatchService localMatchService,
        ILogger<VinController> logger)
    {
        _vinQueryService = vinQueryService;
        _localMatchService = localMatchService;
        _logger = logger;
    }

    /// <summary>根据 17 位车架号解析车型信息</summary>
    [HttpPost("decode")]
    public async Task<IActionResult> Decode([FromBody] VinDecodeRequest? request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Vin))
            return Ok(new { success = false, error = "车架号不能为空" });

        var vin = request.Vin.Trim().ToUpperInvariant();
        if (vin.Length != 17)
            return Ok(new { success = false, error = "车架号必须为 17 位" });

        try
        {
            var result = await _vinQueryService.DecodeVinAsync(vin);
            if (result == null)
            {
                _logger.LogWarning("[Vin] 解码失败: {Vin}", vin);
                return Ok(new { success = false, error = "车架号解析失败，请检查车架号是否正确" });
            }

            _logger.LogInformation("[Vin] 解码成功: {Vin}", vin);
            return Ok(new
            {
                success = true,
                vin = result.Vin,
                brand = result.Brand,
                series = result.Series,
                models = result.Models,
                displacement = result.DisplacementWithT,
                engine = result.EngineModel,
                yearRange = result.YearRange,
                driveMode = result.DriveMode,
                gearboxType = result.GearboxType
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Vin] 解码异常: {Vin}", vin);
            return Ok(new { success = false, error = "车架号解析异常，请稍后重试" });
        }
    }

    /// <summary>配件适配摘要 — 供机器人渲染微信图片卡片（不返回价格）</summary>
    [HttpPost("fitment")]
    public async Task<IActionResult> Fitment([FromBody] VinDecodeRequest? request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Vin))
            return Ok(new { success = false, error = "车架号不能为空" });

        var vin = request.Vin.Trim().ToUpperInvariant();
        if (vin.Length != 17)
            return Ok(new { success = false, error = "车架号必须为 17 位" });

        try
        {
            if (_vinQueryService.GetLoggedInSources().Count == 0)
                return Ok(new { success = false, error = "配件数据源未登录" });

            var vehicle = await _vinQueryService.DecodeVinAsync(vin);
            if (vehicle == null)
                return Ok(new { success = false, error = "车架号解析失败" });

            var page = await _vinQueryService.GetPartCardsAsync(vin, vehicle, 1);
            var pairs = page?.Categories
                .SelectMany(c => c.Products.Select(p => (Category: c.CategoryName ?? "其他配件", Card: p)))
                .ToList() ?? [];

            // 与详情页一致：最多再取 2 页，保证筛选结果不被第一页截断
            if (page != null)
            {
                var maxPage = Math.Min(page.Pages, 3);
                for (var p = 2; p <= maxPage; p++)
                {
                    var next = await _vinQueryService.GetPartCardsAsync(vin, vehicle, p);
                    if (next == null) break;
                    pairs.AddRange(next.Categories.SelectMany(c =>
                        c.Products.Select(prod => (Category: c.CategoryName ?? "其他配件", Card: prod))));
                }
            }

            // 按客户文字筛选品类（如“前减总成 下摆臂 拉杆”）；未命中回退全部
            var filter = PartKeywordMatcher.Filter(pairs, request.Keyword, vin);

            if (pairs.Count > 0)
            {
                try
                {
                    await _localMatchService.EnrichWithLocalDataAsync(pairs.Select(x => x.Card), vehicle);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Vin] 本地库存匹配失败: {Vin}", vin);
                }
            }

            var items = pairs
                .OrderByDescending(x => x.Card.StockAmount > 0)
                .Select(x => new
                {
                    category = x.Category,
                    name = x.Card.Name ?? "",
                    model = string.IsNullOrWhiteSpace(x.Card.Model) ? x.Card.PartNumber ?? "" : x.Card.Model,
                    inStock = x.Card.StockAmount > 0,
                    stock = x.Card.StockAmount,
                    source = x.Card.SourceName ?? ""
                })
                .ToList();

            _logger.LogInformation("[Vin] 配件摘要: {Vin} 共 {Total} 项，首页 {Count} 项", vin,
                page?.Total ?? items.Count, items.Count);

            return Ok(new
            {
                success = true,
                vehicle = new
                {
                    brand = vehicle.Brand,
                    series = vehicle.Series,
                    models = vehicle.Models,
                    displacement = vehicle.DisplacementWithT,
                    yearRange = vehicle.YearRange
                },
                total = filter.Applied ? items.Count : (page?.Total ?? items.Count),
                inStock = items.Count(i => i.inStock),
                keyword = filter.CleanText,
                filterTerms = filter.Terms,
                filterApplied = filter.Applied,
                filterFallback = filter.Fallback,
                items
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Vin] 配件摘要异常: {Vin}", vin);
            return Ok(new { success = false, error = "配件查询异常，请稍后重试" });
        }
    }
}

/// <summary>VIN 解码/配件摘要请求</summary>
public class VinDecodeRequest
{
    public string? Vin { get; set; }

    /// <summary>客户文字里的品类筛选词（如“前减总成 下摆臂 拉杆”），为空表示不过滤</summary>
    public string? Keyword { get; set; }
}
