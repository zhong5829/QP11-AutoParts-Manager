using System.Printing;
using System.Windows.Documents;
using QP11.Core.Interfaces;
using QP11.Services;
using Dapper;
using Microsoft.Extensions.DependencyInjection;

namespace QP11.Wpf.Services;

/// <summary>
/// 供 WebApi 调用的静默打印服务。
/// WebApi 通过反射调用（打印操作需在 UI 线程执行）。
/// </summary>
public static class WebPrintService
{
    /// <summary>
    /// 静默打印销售单（无预览窗口，直接输出到默认打印机）—— Web 端 /sell/print/{sn} 使用
    /// </summary>
    public static async Task<string?> SilentPrintBill(string sn)
    {
        return await SilentPrintBill(sn, "销售", "", "WebApi", 0);
    }

    /// <summary>
    /// 静默打印单据（支持销售/退货/采购，可指定打印机），供 /printer/print 网络打印接口调用。
    /// 打印格式（列配置/纸张/份数）以本机（打印服务器）printsettings.json 为准。
    /// copies &gt; 0 时覆盖本机份数设置。operatorName 为发起打印的客户端操作员。
    /// 返回 null 表示成功。
    /// </summary>
    public static async Task<string?> SilentPrintBill(string sn, string billType, string printerName, string operatorName, int copies = 0)
    {
        try
        {
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            var billData = new Views.BillPrintData { BillType = billType, Sn = sn, DeliveryMethod = "自提" };

            using (var db = await dbFactory.CreateAsync())
            {
                if (billType == "采购")
                {
                    var buyRepo = App.ServiceProvider.GetRequiredService<IBuyRepository>();
                    var bill = await buyRepo.GetBySnAsync(sn);
                    if (bill == null) return "单据不存在";

                    var sRow = await db.QueryFirstOrDefaultAsync<dynamic>(
                        "SELECT name FROM supplier_infor WHERE sid = @Id", new { Id = bill.Supplier });
                    billData.PartnerName = sRow?.name?.ToString() ?? "";
                    billData.DateText = bill.Datetime?.ToString("yyyy-MM-dd") ?? "";
                    billData.WorkerName = bill.Worker ?? "";
                    billData.TotalAmount = bill.Total ?? 0;
                    billData.Cash = bill.Cash ?? 0;
                    billData.Weixin = bill.Weixin ?? 0;
                    billData.Zhifubao = bill.Zhifubao ?? 0;
                    billData.Arrearage = bill.Arrear ?? 0;
                    billData.Memo = bill.Memo ?? "";

                    int idx = 1;
                    foreach (var d in await buyRepo.GetDetailsAsync(sn))
                    {
                        billData.Items.Add(new Views.BillPrintItem
                        {
                            Index = idx++,
                            PartNo = d.Partno,
                            PartName = d.Name,
                            Cartype = d.Cartype ?? "",
                            Unit = d.Unit ?? "",
                            Price = d.Inprice ?? 0,
                            PfPrice = d.Pfprice ?? 0,
                            Amount = (int)(d.Amount ?? 0),
                            Subtotal = d.Stotal ?? 0,
                            Place = d.Place ?? "",
                            Memo = d.Memo
                        });
                    }
                }
                else
                {
                    // 销售单/退货单（退货单：sn 前缀 TH 或 total<0，与桌面端 BillDocumentBuilder 判定一致）
                    var sellRepo = App.ServiceProvider.GetRequiredService<ISellRepository>();
                    var bill = await sellRepo.GetBySnAsync(sn);
                    if (bill == null) return "单据不存在";

                    var cRow = await db.QueryFirstOrDefaultAsync<dynamic>(
                        "SELECT name FROM client_infor WHERE cid = @Id", new { Id = bill.Client });
                    billData.PartnerName = cRow?.name?.ToString() ?? "";
                    billData.DateText = bill.Datetime?.ToString("yyyy-MM-dd") ?? "";
                    billData.WorkerName = bill.Worker ?? "";
                    billData.TotalAmount = bill.Total ?? 0;
                    billData.Cash = bill.Cash ?? 0;
                    billData.Weixin = bill.Weixin ?? 0;
                    billData.Zhifubao = bill.Zhifubao ?? 0;
                    billData.Arrearage = bill.Arrear ?? 0;
                    billData.Memo = bill.Memo ?? "";

                    int idx = 1;
                    foreach (var d in await sellRepo.GetDetailsAsync(sn))
                    {
                        billData.Items.Add(new Views.BillPrintItem
                        {
                            Index = idx++,
                            PartNo = d.Partno,
                            PartName = d.Name,
                            Cartype = d.Cartype,
                            Unit = d.Unit,
                            Price = d.Price ?? 0,
                            PfPrice = 0,
                            BillPrice = d.BillPrice ?? 0,
                            Amount = (int)(d.Amount ?? 0),
                            Subtotal = d.Stotal ?? 0,
                            Place = d.Place,
                            Area = d.Area ?? "",
                            DiscountRate = d.DiscountRate ?? 0,
                            Memo = d.Memo
                        });
                    }
                }
            }

            await billData.LoadCompanyInfoAsync();
            // 明细备注追加工厂内部编码（网络静默打印同样生效，仅打印展示）
            await billData.AppendFactoryNosToItemMemoAsync();

            var settings = PrintSettingsService.Load();
            var columns = settings.BillPrint.GetColumns(billType);
            var doc = Views.BillDocumentBuilder.Build(billData, columns, settings);

            PrintDocument(doc, printerName, copies);

            // 打印成功后登记打印状态（仅销售单/退货单，采购单不参与打印跟踪）
            if (billType != "采购")
            {
                try
                {
                    var printLogService = App.ServiceProvider.GetRequiredService<PrintLogService>();
                    await printLogService.MarkPrintedAsync(billType, billData.Sn!, string.IsNullOrEmpty(operatorName) ? "WebApi" : operatorName);
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "登记单据打印状态失败: {Sn}", billData.Sn);
                }
            }

            return null; // null 表示成功
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// 静默打印 B 端传来的 XPS 文件（标签打印网关），供 /printer/print-file 网络打印接口调用。
    /// 份数（标签重复）已包含在 XPS 文档内，不登记打印状态。
    /// 纸张尺寸按文档首页尺寸设置 PageMediaSize——与桌面端 LabelPrintHelper.Print 行为一致，
    /// 否则打印机驱动用默认纸张渲染导致标签排版错位。
    /// 返回 null 表示成功。
    /// </summary>
    public static string? SilentPrintFile(string printerName, string xpsFilePath)
    {
        try
        {
            using var queue = ResolveQueue(printerName);
            using var xpsDoc = new System.Windows.Xps.Packaging.XpsDocument(xpsFilePath, System.IO.FileAccess.Read);
            var seq = xpsDoc.GetFixedDocumentSequence()
                      ?? throw new InvalidOperationException("XPS 文档内容无效");
            var paginator = seq.DocumentPaginator;
            var pageSize = paginator.GetPage(0).Size;

            var ticket = queue.DefaultPrintTicket.Clone();
            ticket.CopyCount = 1;
            ticket.PageMediaSize = new PageMediaSize(pageSize.Width, pageSize.Height);

            var writer = PrintQueue.CreateXpsDocumentWriter(queue);
            writer.Write(paginator, ticket);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>枚举本机打印机名称列表（供网络客户端选择），按名称排序</summary>
    public static string[] GetPrinterList()
    {
        var server = new LocalPrintServer();
        return server.GetPrintQueues()
            .Select(q => q.Name)
            .OrderBy(n => n)
            .ToArray();
    }

    /// <summary>按名称解析打印机队列，名称为空时取默认打印机</summary>
    private static PrintQueue ResolveQueue(string? printerName)
    {
        var server = new LocalPrintServer();
        if (string.IsNullOrWhiteSpace(printerName))
            return server.DefaultPrintQueue ?? throw new InvalidOperationException("未找到可用打印机");
        return server.GetPrintQueue(printerName)
               ?? throw new InvalidOperationException($"未找到打印机: {printerName}");
    }

    /// <summary>FlowDocument 输出到指定打印机（copies &gt; 0 时设置打印份数）。
    /// 按文档页面尺寸设置 PageMediaSize——驱动默认纸张比文档更宽时内容会靠左锚定（web端打印偏左问题）</summary>
    private static void PrintDocument(FlowDocument doc, string? printerName, int copies)
    {
        var paginator = ((System.Windows.Documents.IDocumentPaginatorSource)doc).DocumentPaginator;
        using var queue = ResolveQueue(printerName);
        var ticket = queue.DefaultPrintTicket.Clone();
        ticket.CopyCount = copies > 0 ? copies : 1;
        ticket.PageMediaSize = new PageMediaSize(paginator.PageSize.Width, paginator.PageSize.Height);
        var writer = PrintQueue.CreateXpsDocumentWriter(queue);
        writer.Write(paginator, ticket);
    }
}
