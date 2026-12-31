using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using QP11.Core.Interfaces;
using QP11.Services;
using QP11.Wpf.Services;

namespace QP11.Wpf.Views;

public class BillPrintData
{
    public string? BillType { get; set; }
    public string? Sn { get; set; }
    public string? DateText { get; set; }
    public string? PartnerName { get; set; }
    public string? PartnerPhone { get; set; }
    public string? PartnerContact { get; set; }
    public string? PartnerAddress { get; set; }
    public string? WorkerName { get; set; }
    public string? CompanyName { get; set; }
    public string? CompanyAddress { get; set; }
    public string? CompanyPhone { get; set; }
    public string? Memo { get; set; }
    public List<BillPrintItem> Items { get; set; } = new();
    public decimal TotalAmount { get; set; }
    public decimal Cash { get; set; }
    public decimal Weixin { get; set; }
    public decimal Zhifubao { get; set; }
    public decimal Arrearage { get; set; }
    public string? PaymentMethod { get; set; }
    public string? DeliveryMethod { get; set; }

    /// <summary>
    /// 把明细配件绑定的工厂内部编码（part_factory_no）追加到明细行备注，仅供打印展示，不写库。
    /// 仅销售单/退货单生效；多个内部编号按编号排序后用英文逗号分隔（A,B）。
    /// </summary>
    public async Task AppendFactoryNosToItemMemoAsync()
    {
        if (Items.Count == 0) return;
        if (BillType != "销售" && BillType != "退货") return;

        var partNos = Items.Select(i => i.PartNo?.Trim())
            .Where(s => !string.IsNullOrEmpty(s))
            .Select(s => s!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (partNos.Count == 0) return;

        try
        {
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();
            var rows = await db.QueryAsync<FactoryNoPrintRow>(
                @"SELECT d.partno AS PartNo, f.factory_no AS FactoryNo
                  FROM part_factory_no f
                  INNER JOIN part_data d ON d.partid = f.partid
                  WHERE d.partno IN @PartNos",
                new { PartNos = partNos });

            var map = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                var partNo = row.PartNo?.Trim();
                var factoryNo = row.FactoryNo?.Trim();
                if (string.IsNullOrEmpty(partNo) || string.IsNullOrEmpty(factoryNo)) continue;
                if (!map.TryGetValue(partNo, out var set))
                {
                    set = new SortedSet<string>(StringComparer.Ordinal);
                    map[partNo] = set;
                }
                set.Add(factoryNo);
            }

            foreach (var item in Items)
            {
                var key = item.PartNo?.Trim();
                if (string.IsNullOrEmpty(key) || !map.TryGetValue(key, out var set) || set.Count == 0) continue;
                var codes = string.Join(",", set);
                item.Memo = string.IsNullOrWhiteSpace(item.Memo) ? codes : item.Memo.Trim() + " " + codes;
            }
        }
        catch (Exception ex)
        {
            // 留痕/编码展示失败不影响正常打印
            Serilog.Log.Warning(ex, "打印追加工厂内部编码失败");
        }
    }

    /// <summary>从数据库加载公司信息并填充到当前实例</summary>
    public async Task LoadCompanyInfoAsync()
    {
        try
        {
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();
            var row = await db.QueryFirstOrDefaultAsync<dynamic>("SELECT TOP 1 qc, tel, mobile, address FROM business_infor");
            if (row != null)
            {
                CompanyName = row.qc?.ToString() ?? "";
                CompanyPhone = row.tel?.ToString() ?? row.mobile?.ToString() ?? "";
                CompanyAddress = row.address?.ToString() ?? "";
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "加载公司信息失败");
        }
    }
}

/// <summary>打印时查询工厂内部编码的临时行</summary>
internal sealed class FactoryNoPrintRow
{
    public string? PartNo { get; set; }
    public string? FactoryNo { get; set; }
}

public class BillPrintItem
{
    public int Index { get; set; }
    public string? PartNo { get; set; }
    public string? PartName { get; set; }
    public string? Cartype { get; set; }
    public string? Unit { get; set; }
    public decimal Price { get; set; }
    public decimal PfPrice { get; set; }
    public int Amount { get; set; }
    public decimal Subtotal { get; set; }
    public string? Place { get; set; }
    public string? Area { get; set; }
    public string? Memo { get; set; }
    public string? Brand { get; set; }
    public decimal BillPrice { get; set; }
    public decimal DiscountRate { get; set; }
}

public partial class PrintPreviewWindow : Window
{
    private readonly BillPrintData? _billData;
    private readonly DataTable? _tableData;
    private readonly string _title;

    /// <summary>明细行零件编码/零件名原始值快照，打印结束或关闭预览时还原（改动不写库）</summary>
    private readonly List<(BillPrintItem Item, string? PartNo, string? PartName)> _originalValues = new();

    /// <summary>当前正在编辑的单元格状态（同一时间只允许一处编辑）</summary>
    private CellEditState? _editState;

    public PrintPreviewWindow(BillPrintData billData, string title = "打印预览")
    {
        InitializeComponent();
        _billData = billData;
        _title = title;
        Title = title;
        CaptureOriginalValues();
        LoadPrinters();
        LoadPrintSettings();
        BuildBillDocument();
        // 网络打印模式：打印机下拉刷新为打印服务器的打印机列表（获取失败保留本机列表兜底）
        if (RemotePrintHelper.IsEnabled) RefreshRemotePrintersAsync();
    }

    /// <summary>Esc 键关闭预览窗口</summary>
    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    public PrintPreviewWindow(DataTable data, string title = "打印预览")
    {
        InitializeComponent();
        _tableData = data;
        _title = title;
        Title = title;
        rbStyle1.Visibility = Visibility.Collapsed;
        rbStyle2.Visibility = Visibility.Collapsed;
        rbStyle3.Visibility = Visibility.Collapsed;
        txtHeight.Visibility = Visibility.Collapsed;
        LoadPrinters();
        BuildTableDocument();
    }

    private void LoadPrinters()
    {
        cmbPrinter.Items.Clear();
        var printServer = new System.Printing.LocalPrintServer();
        foreach (var queue in printServer.GetPrintQueues())
            cmbPrinter.Items.Add(queue.Name);

        // 选中配置的默认打印机
        var settings = PrintSettingsService.Load();
        var savedName = settings.PagePrint.PrinterName;
        if (!string.IsNullOrEmpty(savedName))
        {
            for (int i = 0; i < cmbPrinter.Items.Count; i++)
            {
                if (cmbPrinter.Items[i]?.ToString() == savedName)
                {
                    cmbPrinter.SelectedIndex = i;
                    break;
                }
            }
        }
        if (cmbPrinter.SelectedIndex < 0 && cmbPrinter.Items.Count > 0)
            cmbPrinter.SelectedIndex = 0;

        txtCopies.Text = settings.PagePrint.Copies.ToString();
    }

    /// <summary>网络打印模式：打印机下拉刷新为打印服务器的打印机列表（异步，失败保留本机列表）</summary>
    private async void RefreshRemotePrintersAsync()
    {
        try
        {
            var printers = await RemotePrintHelper.GetServerPrintersAsync();
            if (printers.Count == 0) return;

            var preferred = PrintSettingsService.Load().RemotePrint.BillPrinterName;
            cmbPrinter.Items.Clear();
            foreach (var p in printers)
                cmbPrinter.Items.Add(p);

            for (int i = 0; i < cmbPrinter.Items.Count; i++)
            {
                if (cmbPrinter.Items[i]?.ToString() == preferred)
                {
                    cmbPrinter.SelectedIndex = i;
                    break;
                }
            }
            if (cmbPrinter.SelectedIndex < 0 && cmbPrinter.Items.Count > 0)
                cmbPrinter.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            // 获取失败（服务器未开机等）保留本机打印机列表，用户打印时会询问回退本机
            Serilog.Log.Warning(ex, "获取打印服务器打印机列表失败");
        }
    }

    private void LoadPrintSettings()
    {
        var settings = PrintSettingsService.Load();
        var bill = settings.BillPrint;

        rbStyle1.IsChecked = bill.PrintStyle == 1;
        rbStyle2.IsChecked = bill.PrintStyle == 2;
        rbStyle3.IsChecked = bill.PrintStyle == 3;

        var height = bill.PrintStyle switch
        {
            2 => bill.PrintHeight2,
            3 => bill.PrintHeight3,
            _ => bill.PrintHeight1
        };
        txtHeight.Text = height.ToString();
    }

    private int GetStyle()
    {
        return rbStyle1.IsChecked == true ? 1 : rbStyle2.IsChecked == true ? 2 : 3;
    }

    private void Style_Changed(object sender, RoutedEventArgs e)
    {
        var settings = PrintSettingsService.Load();
        var height = GetStyle() switch
        {
            2 => settings.BillPrint.PrintHeight2,
            3 => settings.BillPrint.PrintHeight3,
            _ => settings.BillPrint.PrintHeight1
        };
        txtHeight.Text = height.ToString();
        if (_billData != null) BuildBillDocument();
    }

    private void BtnApplyHeight_Click(object sender, RoutedEventArgs e)
    {
        if (_billData != null) BuildBillDocument();
    }

    private void BuildBillDocument()
    {
        if (_billData == null) return;

        // 重建文档前先提交正在编辑的单元格，避免输入丢失
        FinishCellEdit(true);

        // 应用高度到设置
        var settings = PrintSettingsService.Load();
        if (double.TryParse(txtHeight.Text, out var h) && h >= 0 && h <= 999)
        {
            switch (settings.BillPrint.PrintStyle)
            {
                case 1: settings.BillPrint.PrintHeight1 = h; break;
                case 2: settings.BillPrint.PrintHeight2 = h; break;
                case 3: settings.BillPrint.PrintHeight3 = h; break;
            }
        }
        settings.BillPrint.PrintStyle = GetStyle();

        // 获取对应单据类型的列配置
        var billType = _billData.BillType ?? "销售";
        var columns = settings.BillPrint.GetColumns(billType);

        var doc = BillDocumentBuilder.Build(_billData, columns, settings);
        docReader.Document = doc;

        // 为明细表零件编码/零件名单元格挂接双击就地编辑
        AttachCellEditors(doc, columns);
    }

    #region 零件编码/零件名就地编辑（仅本次打印生效，不写库）

    /// <summary>编辑单元格状态</summary>
    private sealed class CellEditState
    {
        public TextBox Editor = null!;
        public TableCell Cell = null!;
        public BlockUIContainer Container = null!;
        public TextBlock Text = null!;
        public BillPrintItem Item = null!;
        public bool IsPartNo;
    }

    private void CaptureOriginalValues()
    {
        _originalValues.Clear();
        if (_billData == null) return;
        foreach (var item in _billData.Items)
            _originalValues.Add((item, item.PartNo, item.PartName));
    }

    private void RestoreOriginalValues()
    {
        foreach (var (item, partNo, partName) in _originalValues)
        {
            item.PartNo = partNo;
            item.PartName = partName;
        }
    }

    /// <summary>给明细表的零件编码/零件名单元格挂接双击编辑（其余列保持原样）</summary>
    private void AttachCellEditors(FlowDocument doc, List<PrintColumnConfig> columns)
    {
        if (_billData == null) return;

        var visibleColumns = columns.Where(c => c.Visible).OrderBy(c => c.Order).ToList();
        var table = doc.Blocks.OfType<Table>().FirstOrDefault();
        var rows = table?.RowGroups.FirstOrDefault()?.Rows;
        if (rows == null || rows.Count < 2) return;

        // 数据行按构建顺序与 _billData.Items 一一对应（首行为表头）
        var dataRowCount = Math.Min(_billData.Items.Count, rows.Count - 1);
        for (var itemIndex = 0; itemIndex < dataRowCount; itemIndex++)
        {
            var item = _billData.Items[itemIndex];
            var row = rows[itemIndex + 1];
            for (var colIndex = 0; colIndex < visibleColumns.Count && colIndex < row.Cells.Count; colIndex++)
            {
                var field = visibleColumns[colIndex].DataField ?? visibleColumns[colIndex].Key;
                var isPartNo = field is "PartNo" or "partno";
                var isPartName = field is "PartName" or "name";
                if (!isPartNo && !isPartName) continue;

                if (row.Cells[colIndex].Blocks.FirstBlock is not BlockUIContainer { Child: TextBlock tb }) continue;

                tb.Cursor = Cursors.IBeam;
                tb.ToolTip = "双击修改（仅本次打印生效）";
                tb.MouseLeftButtonDown += (s, e) => OnCellMouseLeftButtonDown(e, tb, item, isPartNo);
            }
        }
    }

    private void OnCellMouseLeftButtonDown(MouseButtonEventArgs e, TextBlock source, BillPrintItem item, bool isPartNo)
    {
        if (e.ClickCount != 2) return;
        e.Handled = true;
        BeginCellEdit(source, item, isPartNo);
    }

    private void BeginCellEdit(TextBlock source, BillPrintItem item, bool isPartNo)
    {
        // 同一时间只允许一处编辑，先放弃上一处未提交的输入
        FinishCellEdit(false);

        if (source.Parent is not BlockUIContainer container || container.Parent is not TableCell cell) return;

        var editor = new TextBox
        {
            Text = (isPartNo ? item.PartNo : item.PartName) ?? "",
            FontFamily = source.FontFamily,
            FontSize = source.FontSize,
            Height = source.Height,
            Padding = source.Padding,
            BorderThickness = new Thickness(0),
            Background = Brushes.White,
            VerticalContentAlignment = VerticalAlignment.Center,
            TextAlignment = source.TextAlignment
        };

        _editState = new CellEditState
        {
            Editor = editor,
            Cell = cell,
            Container = container,
            Text = source,
            Item = item,
            IsPartNo = isPartNo
        };

        editor.PreviewKeyDown += Editor_PreviewKeyDown;
        editor.LostKeyboardFocus += Editor_LostKeyboardFocus;

        cell.Blocks.Clear();
        cell.Blocks.Add(new BlockUIContainer(editor));

        // 进入编辑即全选，便于直接覆盖输入
        editor.Dispatcher.BeginInvoke(new Action(() =>
        {
            editor.Focus();
            editor.SelectAll();
        }), DispatcherPriority.Input);
    }

    private void Editor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender != _editState?.Editor) return;

        if (e.Key == Key.Enter)
        {
            // 回车提交；标记 Handled 避免冒泡触发窗口按钮
            e.Handled = true;
            FinishCellEdit(true);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            FinishCellEdit(false);
        }
    }

    private void Editor_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender == _editState?.Editor) FinishCellEdit(true);
    }

    /// <summary>结束编辑：提交则写回内存数据并保留新值，否则还原原显示值</summary>
    private void FinishCellEdit(bool commit)
    {
        var state = _editState;
        if (state == null) return;
        _editState = null;

        state.Editor.PreviewKeyDown -= Editor_PreviewKeyDown;
        state.Editor.LostKeyboardFocus -= Editor_LostKeyboardFocus;

        if (commit)
        {
            var value = state.Editor.Text;
            if (state.IsPartNo) state.Item.PartNo = value;
            else state.Item.PartName = value;
            state.Text.Text = value;
        }

        state.Cell.Blocks.Clear();
        state.Cell.Blocks.Add(state.Container);
    }

    /// <summary>关闭预览时放弃未提交的编辑并还原原值</summary>
    protected override void OnClosed(EventArgs e)
    {
        FinishCellEdit(false);
        RestoreOriginalValues();
        base.OnClosed(e);
    }

    #endregion

    private void BuildTableDocument()
    {
        if (_tableData == null || _tableData.Rows.Count == 0) return;

        var doc = new FlowDocument
        {
            FontFamily = new FontFamily("Microsoft YaHei"),
            FontSize = 12,
            PagePadding = new Thickness(40)
        };

        var titlePara = new Paragraph(new Run(_title))
        {
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            TextAlignment = TextAlignment.Center
        };
        doc.Blocks.Add(titlePara);

        doc.Blocks.Add(new Paragraph(new Run($"打印时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}"))
        {
            FontSize = 10,
            Foreground = Brushes.Gray,
            TextAlignment = TextAlignment.Right
        });

        var table = new Table { CellSpacing = 0, BorderBrush = Brushes.Black, BorderThickness = new Thickness(0.5) };
        for (int i = 0; i < _tableData.Columns.Count; i++)
            table.Columns.Add(new TableColumn());

        var rowGroup = new TableRowGroup();

        var headerRow = new TableRow { Background = Brushes.LightGray };
        foreach (DataColumn col in _tableData.Columns)
        {
            headerRow.Cells.Add(new TableCell(new Paragraph(new Run(col.ColumnName)))
            {
                FontWeight = FontWeights.Bold,
                BorderBrush = Brushes.Black,
                BorderThickness = new Thickness(0.5),
                Padding = new Thickness(4)
            });
        }
        rowGroup.Rows.Add(headerRow);

        foreach (DataRow dr in _tableData.Rows)
        {
            var row = new TableRow();
            foreach (DataColumn col in _tableData.Columns)
            {
                row.Cells.Add(new TableCell(new Paragraph(new Run(dr[col]?.ToString() ?? "")))
                {
                    BorderBrush = Brushes.Black,
                    BorderThickness = new Thickness(0.5),
                    Padding = new Thickness(4)
                });
            }
            rowGroup.Rows.Add(row);
        }

        table.RowGroups.Add(rowGroup);
        doc.Blocks.Add(table);

        doc.Blocks.Add(new Paragraph(new Run($"共 {_tableData.Rows.Count} 条记录"))
        {
            FontSize = 10,
            Foreground = Brushes.Gray
        });

        docReader.Document = doc;
    }

    private DateTime _lastPrintTime = DateTime.MinValue;
    /// <summary>打印按钮冷却间隔：4 秒内不能连续点击，避免重复打印</summary>
    private static readonly TimeSpan PrintCooldown = TimeSpan.FromSeconds(4);

    private async void BtnPrint_Click(object sender, RoutedEventArgs e)
    {
        // 防重复打印：4 秒内不允许多次点击
        if (DateTime.Now - _lastPrintTime < PrintCooldown)
        {
            MessageBox.Show("打印任务已发送，请勿连续点击（4 秒内不可重复打印）", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _lastPrintTime = DateTime.Now;

        // 提交正在编辑的单元格，确保本次打印使用最新值
        FinishCellEdit(true);

        var printerName = cmbPrinter.SelectedItem?.ToString();
        if (string.IsNullOrEmpty(printerName))
        {
            MessageBox.Show("未选择打印机", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var copies = 1;
        if (int.TryParse(txtCopies.Text, out var c) && c > 0)
            copies = c;

        // 网络打印：单据打印发往打印服务器（对账单等 DataTable 打印仍走本机）
        if (_billData != null && RemotePrintHelper.IsEnabled)
        {
            await PrintBillRemoteAsync(printerName, copies);
            return;
        }

        try
        {
            // 保存当前打印机选择和份数到设置
            var settings = PrintSettingsService.Load();
            settings.PagePrint.PrinterName = printerName;
            settings.PagePrint.Copies = copies;
            PrintSettingsService.Save(settings);

            // 单据打印：用不含“标签打印”操作列的干净文档发送打印，与“保存时立即打印”布局完全一致，
            // 避免预览交互列抬高行高导致打印分页时表头与第一行之间出现空白
            // 对账单等 DataTable 打印无操作列，直接使用预览文档
            var doc = _billData != null
                ? BillDocumentBuilder.Build(_billData,
                    settings.BillPrint.GetColumns(_billData.BillType ?? "销售"), settings)
                : docReader.Document;

            var paginator = ((IDocumentPaginatorSource)doc).DocumentPaginator;
            var printServer = new System.Printing.LocalPrintServer();
            var queue = printServer.GetPrintQueue(printerName)
                        ?? throw new InvalidOperationException($"未找到打印机: {printerName}");

            // 使用独立的PrintTicket设置份数，避免Commit需要管理员权限
            var ticket = queue.DefaultPrintTicket.Clone();
            ticket.CopyCount = copies;

            var writer = System.Printing.PrintQueue.CreateXpsDocumentWriter(queue);
            writer.Write(paginator, ticket);

            // 打印成功后登记打印状态（仅销售单/退货单；失败不登记，避免漏提醒）
            await MarkPrintedAsync();

            if (_billData != null)
            {
                // 本次打印已完成：还原零件编码/零件名原值，预览同步恢复为原始内容
                RestoreOriginalValues();
                BuildBillDocument();
            }
            else
            {
                // 打印后重新赋值文档，防止预览变空白
                docReader.Document = null;
                docReader.Document = doc;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打印失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// 网络打印单据：发送打印服务器执行（打印状态由服务器登记），失败询问回退本机打印。
    /// 回退本机时使用本机打印设置中保存的打印机（为空取默认打印机），份数沿用本次输入。
    /// </summary>
    private async Task PrintBillRemoteAsync(string printerName, int copies)
    {
        var billData = _billData!;
        var settings = PrintSettingsService.Load();
        try
        {
            // 保存份数（打印机名为服务器打印机，不覆盖本机 PagePrint.PrinterName）
            settings.PagePrint.Copies = copies;
            PrintSettingsService.Save(settings);

            var decision = await RemotePrintHelper.TryPrintBillRemotelyAsync(
                billData.Sn ?? "", billData.BillType ?? "销售", printerName, copies);
            if (decision == RemotePrintDecision.Cancelled) return;

            if (decision == RemotePrintDecision.UseLocal)
            {
                // 回退本机打印
                var printServer = new System.Printing.LocalPrintServer();
                var localName = settings.PagePrint.PrinterName;
                var queue = !string.IsNullOrEmpty(localName)
                    ? printServer.GetPrintQueue(localName) ?? printServer.DefaultPrintQueue
                    : printServer.DefaultPrintQueue;
                if (queue == null)
                    throw new InvalidOperationException($"未找到本机打印机: {localName}");

                using (queue)
                {
                    var doc = BillDocumentBuilder.Build(billData,
                        settings.BillPrint.GetColumns(billData.BillType ?? "销售"), settings);
                    var ticket = queue.DefaultPrintTicket.Clone();
                    ticket.CopyCount = copies;
                    var writer = System.Printing.PrintQueue.CreateXpsDocumentWriter(queue);
                    writer.Write(((IDocumentPaginatorSource)doc).DocumentPaginator, ticket);
                }

                // 本机打印由本机登记打印状态
                await MarkPrintedAsync();
            }
            // RemoteDone：打印状态已由打印服务器登记，无需重复

            // 本次打印已完成：还原零件编码/零件名原值，预览同步恢复为原始内容
            RestoreOriginalValues();
            BuildBillDocument();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打印失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>登记当前单据的打印状态（非销售/退货单、无单号或登记失败时静默跳过）</summary>
    private async Task MarkPrintedAsync()
    {
        var billType = _billData?.BillType;
        var sn = _billData?.Sn;
        if (string.IsNullOrWhiteSpace(billType) || string.IsNullOrWhiteSpace(sn)) return;
        if (billType != PrintLogService.BillTypeSell && billType != PrintLogService.BillTypeReturn) return;

        try
        {
            var printLogService = App.ServiceProvider.GetRequiredService<PrintLogService>();
            await printLogService.MarkPrintedAsync(billType, sn, App.CurrentUser?.Username);
        }
        catch (Exception ex)
        {
            // 登记失败不影响打印本身
            Serilog.Log.Warning(ex, "登记单据打印状态失败: {Sn}", sn);
        }
    }

    private async void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        var data = _billData != null ? BillDataToDataTable() : _tableData;
        if (data == null) return;
        try
        {
            var exportService = new ExportService();
            var path = await exportService.ExportToExcelAsync(data, $"{_title}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx");
            MessageBox.Show($"导出成功!\n文件: {path}", "提示");
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "导出Excel失败"); MessageBox.Show($"导出失败: {ex.Message}", "错误"); }
    }

    private DataTable BillDataToDataTable()
    {
        if (_billData == null) return new DataTable();

        // 根据当前列配置生成导出表
        var settings = PrintSettingsService.Load();
        var billType = _billData.BillType ?? "销售";
        var columns = settings.BillPrint.GetColumns(billType)
            .Where(c => c.Visible)
            .OrderBy(c => c.Order)
            .ToList();

        var dt = new DataTable();
        foreach (var col in columns)
            dt.Columns.Add(col.Header, typeof(string));

        foreach (var item in _billData.Items)
        {
            var values = new List<string>();
            foreach (var col in columns)
            {
                var field = col.DataField ?? col.Key;
                values.Add(field switch
                {
                    "Index" or "index" => item.Index.ToString(),
                    "PartNo" or "partno" => item.PartNo ?? "",
                    "PartName" or "name" => item.PartName ?? "",
                    "Cartype" or "cartype" => item.Cartype ?? "",
                    "Price" or "price" => item.Price > 0 ? item.Price.ToString(col.Format ?? "N2") : "",
                    "PfPrice" or "pfprice" => item.PfPrice > 0 ? item.PfPrice.ToString(col.Format ?? "N2") : "",
                    "BillPrice" or "billprice" => item.BillPrice > 0 ? item.BillPrice.ToString(col.Format ?? "N2") : "",
                    "Unit" or "unit" => item.Unit ?? "",
                    "Amount" or "amount" => Math.Abs(item.Amount).ToString(),
                    "Subtotal" or "subtotal" => Math.Abs(item.Subtotal).ToString(col.Format ?? "N2"),
                    "Place" or "place" => item.Place ?? "",
                    "Area" or "area" => item.Area ?? "",
                    "Brand" or "brand" => item.Brand ?? "",
                    "DiscountRate" or "discount" => item.DiscountRate > 0 ? item.DiscountRate.ToString("N0") + "%" : "",
                    "Memo" or "memo" => item.Memo ?? "",
                    _ => ""
                });
            }
            dt.Rows.Add(values.ToArray());
        }
        return dt;
    }
}
