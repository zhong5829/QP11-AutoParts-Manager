using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Documents;

namespace QP11.Wpf.Services;

/// <summary>网络打印结果决策：已由打印服务器处理 / 回退本机打印 / 用户取消</summary>
public enum RemotePrintDecision
{
    /// <summary>打印服务器已受理打印任务，调用方无需再走本机打印</summary>
    RemoteDone,
    /// <summary>未启用网络打印、打印失败用户选择回退，调用方继续走本机打印逻辑</summary>
    UseLocal,
    /// <summary>打印失败且用户拒绝回退，调用方直接结束本次打印</summary>
    Cancelled
}

/// <summary>
/// 网络打印分发器：把打印任务发往打印服务器（A 电脑内嵌 WebApi /api/printer/*）。
/// 单据打印传单号（服务器查库渲染，格式以服务器为准）；
/// 标签打印传本机渲染好的 XPS 文档（模板与份数均在本机，格式以本机为准）。
/// 打印失败时弹窗询问是否回退本机打印。
/// </summary>
public static class RemotePrintHelper
{
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(8) };

    /// <summary>是否启用网络打印（读取本机 printsettings.json 的 RemotePrint 节）</summary>
    public static bool IsEnabled
    {
        get
        {
            var s = PrintSettingsService.Load().RemotePrint;
            return s.Enabled && !string.IsNullOrWhiteSpace(s.ServerUrl);
        }
    }

    private static string NormalizeUrl(string url)
    {
        url = url.Trim().TrimEnd('/');
        return url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? url : "http://" + url;
    }

    /// <summary>
    /// 获取打印服务器上的打印机列表（兼作连接测试）。
    /// serverUrlOverride 用于设置窗口测试未保存的地址。
    /// 连接失败或鉴权失败抛异常，由调用方提示。
    /// </summary>
    public static async Task<List<string>> GetServerPrintersAsync(string? serverUrlOverride = null)
    {
        var s = PrintSettingsService.Load().RemotePrint;
        var serverUrl = string.IsNullOrWhiteSpace(serverUrlOverride) ? s.ServerUrl : serverUrlOverride;
        var url = NormalizeUrl(serverUrl) + "/api/printer/list";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add(QP11.WebApi.Services.PrintApiAuth.HeaderName, QP11.WebApi.Services.PrintApiAuth.Key);
        var response = await _http.SendAsync(request);

        // 打印服务器返回 HTML（如旧版本程序把未知路由兜底到 index.html）说明对方未部署网络打印接口
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        if (contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("打印服务器程序版本过旧（未包含网络打印接口），请先将 A 电脑程序升级到 2.2.44 以上");

        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(ExtractError(json, response, "获取打印机列表失败"));

        PrinterListResponse? doc;
        try
        {
            doc = JsonSerializer.Deserialize<PrinterListResponse>(json);
        }
        catch
        {
            throw new InvalidOperationException("打印服务器返回数据异常，请确认 A 电脑程序已升级到 2.2.44 以上");
        }
        if (doc?.Printers == null)
            throw new InvalidOperationException("打印服务器未返回打印机列表，请确认 A 电脑程序已升级到 2.2.44 以上");

        return doc.Printers;
    }

    /// <summary>
    /// 单据网络打印（单号方式）：发送到打印服务器渲染打印，成功由服务器登记打印状态。
    /// 启用网络打印时调用；返回决策，RemoteDone 时不需再登记打印状态。
    /// </summary>
    public static async Task<RemotePrintDecision> TryPrintBillRemotelyAsync(string sn, string billType, string printerName, int copies)
    {
        if (!IsEnabled) return RemotePrintDecision.UseLocal;

        var error = await PrintBillViaServerAsync(sn, billType, printerName, copies);
        if (error == null) return RemotePrintDecision.RemoteDone;
        return AskFallback($"打印服务器打印单据 {sn} 失败:\n{error}");
    }

    /// <summary>
    /// 标签网络打印（XPS 文件方式）：本机渲染好的标签文档发往打印服务器输出。
    /// 模板、纸张尺寸、份数（文档内重复）均以本机为准，服务器仅作为打印网关。
    /// </summary>
    public static async Task<RemotePrintDecision> TryPrintLabelRemotelyAsync(FixedDocument doc, string printerName, string fileName)
    {
        if (!IsEnabled) return RemotePrintDecision.UseLocal;

        // XPS 序列化触及 UI 线程创建的 FixedDocument，需在 UI 线程执行（调用方均为 UI 事件处理）
        string xpsBase64;
        var tempPath = Path.Combine(Path.GetTempPath(), $"qp11_netlabel_{Guid.NewGuid():N}.xps");
        try
        {
            using (var xpsDoc = new System.Windows.Xps.Packaging.XpsDocument(tempPath, FileAccess.Write))
            {
                var writer = System.Windows.Xps.Packaging.XpsDocument.CreateXpsDocumentWriter(xpsDoc);
                writer.Write(doc.DocumentPaginator);
            }
            xpsBase64 = Convert.ToBase64String(await File.ReadAllBytesAsync(tempPath));
        }
        catch (Exception ex)
        {
            return AskFallback($"生成标签打印文档失败:\n{ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }

        var error = await PrintFileViaServerAsync(printerName, fileName, xpsBase64);
        if (error == null) return RemotePrintDecision.RemoteDone;
        return AskFallback($"打印服务器打印标签失败:\n{error}");
    }

    /// <summary>
    /// 网络打印模式：把打印机下拉刷新为打印服务器的打印机列表（异步，失败保留本机列表）。
    /// preferredName 优先选中（如网络打印设置中保存的打印机）；刷新完成后执行 onCompleted（如模板绑定联动）。
    /// </summary>
    public static async void RefreshPrinterComboAsync(System.Windows.Controls.ComboBox combo, string? preferredName, Action? onCompleted = null)
    {
        try
        {
            var printers = await GetServerPrintersAsync();
            if (printers.Count == 0) return;

            var previous = combo.SelectedItem?.ToString();
            combo.Items.Clear();
            foreach (var p in printers)
                combo.Items.Add(p);

            var target = !string.IsNullOrEmpty(preferredName) && printers.Contains(preferredName) ? preferredName
                       : !string.IsNullOrEmpty(previous) && printers.Contains(previous) ? previous
                       : printers[0];
            combo.SelectedItem = target;
            onCompleted?.Invoke();
        }
        catch (Exception ex)
        {
            // 获取失败（服务器未开机等）保留本机打印机列表，用户打印时会询问回退本机
            Serilog.Log.Warning(ex, "获取打印服务器打印机列表失败");
        }
    }

    /// <summary>失败回退询问：返回用户决策</summary>
    private static RemotePrintDecision AskFallback(string message)
    {
        var answer = MessageBox.Show(
            message + "\n\n是否改用本机打印机打印？",
            "网络打印", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        return answer == MessageBoxResult.Yes ? RemotePrintDecision.UseLocal : RemotePrintDecision.Cancelled;
    }

    /// <summary>单据打印 HTTP 调用，成功返回 null，失败返回错误描述</summary>
    private static async Task<string?> PrintBillViaServerAsync(string sn, string billType, string printerName, int copies)
    {
        var s = PrintSettingsService.Load().RemotePrint;
        var url = NormalizeUrl(s.ServerUrl) + "/api/printer/print";
        var payload = JsonSerializer.Serialize(new
        {
            Sn = sn,
            BillType = billType,
            PrinterName = printerName,
            Operator = App.CurrentUser?.Username,
            Copies = copies
        });
        return await PostAsync(url, payload, $"无法连接打印服务器（{s.ServerUrl}），请确认 A 电脑已开机且程序在运行");
    }

    /// <summary>文件（标签）打印 HTTP 调用，成功返回 null，失败返回错误描述</summary>
    private static async Task<string?> PrintFileViaServerAsync(string printerName, string fileName, string xpsBase64)
    {
        var s = PrintSettingsService.Load().RemotePrint;
        var url = NormalizeUrl(s.ServerUrl) + "/api/printer/print-file";
        var payload = JsonSerializer.Serialize(new
        {
            PrinterName = printerName,
            FileName = fileName,
            XpsBase64 = xpsBase64
        });
        return await PostAsync(url, payload, $"无法连接打印服务器（{s.ServerUrl}），请确认 A 电脑已开机且程序在运行");
    }

    private static async Task<string?> PostAsync(string url, string jsonPayload, string connectError)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
            };
            request.Headers.Add(QP11.WebApi.Services.PrintApiAuth.HeaderName, QP11.WebApi.Services.PrintApiAuth.Key);
            var response = await _http.SendAsync(request);

            // 旧版本打印服务器把未知路由兜底到 index.html（HTTP 200），必须识别为版本过旧而非打印成功
            var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            if (contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
                return "打印服务器程序版本过旧（未包含网络打印接口），请先将 A 电脑程序升级到 2.2.44 以上";

            var json = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode) return null;
            return ExtractError(json, response, "打印服务器返回错误");
        }
        catch (HttpRequestException)
        {
            return connectError;
        }
        catch (TaskCanceledException)
        {
            return "打印服务器响应超时，请确认 A 电脑程序在运行且网络正常";
        }
    }

    /// <summary>从错误响应中提取 error 字段，解析失败时返回状态码描述</summary>
    private static string ExtractError(string json, HttpResponseMessage response, string fallback)
    {
        try
        {
            var doc = JsonSerializer.Deserialize<ErrorResponse>(json);
            if (!string.IsNullOrEmpty(doc?.Error)) return doc.Error;
        }
        catch { }
        return $"{fallback} (HTTP {(int)response.StatusCode})";
    }

    private class ErrorResponse
    {
        // 服务端匿名对象序列化为小写 "error"，需显式指定名称（默认反序列化大小写敏感）
        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    private class PrinterListResponse
    {
        // 服务端匿名对象序列化为小写 "printers"，需显式指定名称（默认反序列化大小写敏感）
        [JsonPropertyName("printers")]
        public List<string> Printers { get; set; } = new();
    }
}
