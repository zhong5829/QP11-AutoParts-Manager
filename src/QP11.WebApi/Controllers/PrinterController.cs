using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using QP11.WebApi.Services;

namespace QP11.WebApi.Controllers;

/// <summary>
/// 网络打印接口：供桌面客户端（B 电脑）调用打印服务器（A 电脑）完成打印。
/// 单据打印传单号（服务端查库渲染，格式以服务器为准）；标签打印传 XPS 文件（客户端渲染，服务器仅输出）。
/// 鉴权：X-Print-Key 共享密钥（豁免 Web 端 Token，见 Program.cs 中间件）。
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class PrinterController : ControllerBase
{
    private readonly ILogger<PrinterController> _logger;

    public PrinterController(ILogger<PrinterController> logger)
    {
        _logger = logger;
    }

    /// <summary>枚举打印服务器本机打印机列表（兼作连接测试）</summary>
    [HttpGet("list")]
    public IActionResult ListPrinters()
    {
        var authError = CheckAuth();
        if (authError != null) return authError;

        try
        {
            string[]? printers = null;
            InvokeOnDispatcher(() =>
            {
                var wpfAsm = Assembly.Load("QP11.Wpf");
                var svcType = wpfAsm.GetType("QP11.Wpf.Services.WebPrintService")
                    ?? throw new Exception("未找到 WebPrintService 类型");
                var method = svcType.GetMethod("GetPrinterList", Type.EmptyTypes)
                    ?? throw new Exception("未找到 GetPrinterList 方法");
                printers = (string[])method.Invoke(null, null)!;
            });
            return Ok(new { printers = printers ?? Array.Empty<string>() });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PrinterList] 异常: {Msg}", ex.Message);
            return BadRequest(new { error = "获取打印机列表失败，请稍后重试" });
        }
    }

    /// <summary>单据网络打印：客户端传单号，服务端查库渲染并输出到指定打印机</summary>
    [HttpPost("print")]
    public IActionResult PrintBill([FromBody] PrintBillRequest request)
    {
        var authError = CheckAuth();
        if (authError != null) return authError;

        if (string.IsNullOrWhiteSpace(request.Sn)) return BadRequest(new { error = "单号不能为空" });
        if (string.IsNullOrWhiteSpace(request.BillType)) return BadRequest(new { error = "单据类型不能为空" });

        try
        {
            string? error = null;
            InvokeOnDispatcher(() =>
            {
                var wpfAsm = Assembly.Load("QP11.Wpf");
                var svcType = wpfAsm.GetType("QP11.Wpf.Services.WebPrintService")
                    ?? throw new Exception("未找到 WebPrintService 类型");
                var method = svcType.GetMethods()
                    .FirstOrDefault(m => m.Name == "SilentPrintBill" && m.IsStatic && m.GetParameters().Length == 5)
                    ?? throw new Exception("未找到 SilentPrintBill(5参数) 方法");
                var task = (Task<string?>)method.Invoke(null,
                    new object?[] { request.Sn, request.BillType, request.PrinterName, request.Operator, request.Copies })!;
                error = task.GetAwaiter().GetResult();
            });

            if (error != null)
                return BadRequest(new { error = $"打印失败: {error}" });

            _logger.LogInformation("[PrintBill] 单据 {Sn} 已由网络客户端发送至打印机 {Printer}", request.Sn, request.PrinterName);
            return Ok(new { success = true, message = $"单据 {request.Sn} 已发送打印" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PrintBill] 异常: {Msg}", ex.Message);
            return BadRequest(new { error = "打印失败，请稍后重试" });
        }
    }

    /// <summary>文件网络打印（标签）：客户端渲染好的 XPS 文档，服务器直接输出到指定打印机</summary>
    [HttpPost("print-file")]
    public async Task<IActionResult> PrintFile([FromBody] PrintFileRequest request)
    {
        var authError = CheckAuth();
        if (authError != null) return authError;

        if (string.IsNullOrWhiteSpace(request.PrinterName)) return BadRequest(new { error = "打印机不能为空" });
        if (string.IsNullOrWhiteSpace(request.XpsBase64)) return BadRequest(new { error = "打印文档不能为空" });

        var tempPath = Path.Combine(Path.GetTempPath(), $"qp11_netprint_{Guid.NewGuid():N}.xps");
        try
        {
            var bytes = Convert.FromBase64String(request.XpsBase64);
            if (bytes.Length == 0) return BadRequest(new { error = "打印文档为空" });
            await System.IO.File.WriteAllBytesAsync(tempPath, bytes);

            string? error = null;
            InvokeOnDispatcher(() =>
            {
                var wpfAsm = Assembly.Load("QP11.Wpf");
                var svcType = wpfAsm.GetType("QP11.Wpf.Services.WebPrintService")
                    ?? throw new Exception("未找到 WebPrintService 类型");
                var method = svcType.GetMethod("SilentPrintFile", new[] { typeof(string), typeof(string) })
                    ?? throw new Exception("未找到 SilentPrintFile 方法");
                error = (string?)method.Invoke(null, new object[] { request.PrinterName, tempPath });
            });

            if (error != null)
                return BadRequest(new { error = $"打印失败: {error}" });

            _logger.LogInformation("[PrintFile] 文件 {File} 已由网络客户端发送至打印机 {Printer}", request.FileName, request.PrinterName);
            return Ok(new { success = true, message = "已发送打印" });
        }
        catch (FormatException)
        {
            return BadRequest(new { error = "打印文档数据无效" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PrintFile] 异常: {Msg}", ex.Message);
            return BadRequest(new { error = "打印失败，请稍后重试" });
        }
        finally
        {
            try { if (System.IO.File.Exists(tempPath)) System.IO.File.Delete(tempPath); }
            catch { /* 临时文件清理失败不影响响应 */ }
        }
    }

    /// <summary>校验共享密钥，非法时返回 401 响应</summary>
    private IActionResult? CheckAuth()
    {
        var key = Request.Headers[PrintApiAuth.HeaderName].ToString();
        if (key == PrintApiAuth.Key) return null;
        return Unauthorized(new { error = "打印接口鉴权失败" });
    }

    /// <summary>
    /// 打印操作需在 WPF UI 线程执行（复用 SellController 的反射 Dispatcher 模式）
    /// </summary>
    private static void InvokeOnDispatcher(Action action)
    {
        var pfAsm = Assembly.Load("PresentationFramework");
        var appType = pfAsm.GetType("System.Windows.Application")!;
        var app = appType.GetProperty("Current")!.GetValue(null);
        if (app == null) throw new Exception("Application.Current 为空，无法访问UI线程");

        var dispatcher = app.GetType().GetProperty("Dispatcher")!.GetValue(app)!;
        var invokeMethod = dispatcher.GetType().GetMethods()
            .FirstOrDefault(m => m.Name == "Invoke" && m.GetParameters().Length == 1)
            ?? throw new Exception("未找到 Dispatcher.Invoke 方法");

        invokeMethod.Invoke(dispatcher, new object[] { action });
    }
}

/// <summary>单据网络打印请求体</summary>
public class PrintBillRequest
{
    public string Sn { get; set; } = "";
    /// <summary>单据类型：销售/退货/采购</summary>
    public string BillType { get; set; } = "销售";
    /// <summary>打印服务器上的打印机名称（空则用服务器默认打印机）</summary>
    public string? PrinterName { get; set; }
    /// <summary>发起打印的客户端操作员（用于打印状态登记）</summary>
    public string? Operator { get; set; }
    /// <summary>份数（&gt;0 时覆盖服务器份数设置）</summary>
    public int Copies { get; set; } = 0;
}

/// <summary>文件（标签）网络打印请求体</summary>
public class PrintFileRequest
{
    public string PrinterName { get; set; } = "";
    public string? FileName { get; set; }
    /// <summary>XPS 文件内容的 Base64 编码</summary>
    public string XpsBase64 { get; set; } = "";
}
