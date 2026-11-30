using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Documents;
using QP11.Wpf.Services;
using QP11.Wpf.Services.LabelPrint;

namespace QP11.Wpf.Views;

/// <summary>
/// 标签打印对话框：由单据打印预览的「标签打印」按钮唤起，
/// 读取该行编码/名称/车型，支持数量、模板、打印机设置，确定后静默打印。
/// </summary>
public partial class LabelPrintDialog : Window
{
    private readonly LabelPrintItem _baseItem;
    /// <summary>零件编码/配件名称原始值快照，打印完成后还原（改动仅本次打印生效，不写库）</summary>
    private readonly string? _originalPartNo;
    private readonly string? _originalName;

    public LabelPrintDialog(LabelPrintItem item)
    {
        InitializeComponent();
        _originalPartNo = item.PartNo;
        _originalName = item.Name;
        // 固定引用：预览编辑器与打印都操作同一份数据（双击修改后立即生效）
        _baseItem = new LabelPrintItem { PartNo = item.PartNo, Name = item.Name, CarType = item.CarType };
        txtPartNo.Text = _baseItem.PartNo;
        txtName.Text = _baseItem.Name;
        txtCarType.Text = _baseItem.CarType;
        LoadTemplates();
        LoadPrinters();
        ApplyPrinterBinding();
        // 网络打印模式：打印机下拉刷新为打印服务器的打印机列表（获取失败保留本机列表）
        if (RemotePrintHelper.IsEnabled)
        {
            var labelPrinter = Services.PrintSettingsService.Load().RemotePrint.LabelPrinterName;
            Services.RemotePrintHelper.RefreshPrinterComboAsync(cboPrinter, labelPrinter, ApplyPrinterBinding);
        }
        editor.ItemsChanged += (_, _) => SyncInputsFromEditor();
        BuildPreview();
    }

    private void LoadTemplates()
    {
        cboTemplate.Items.Clear();
        foreach (var tpl in LabelTemplateService.GetAll())
            cboTemplate.Items.Add(tpl);
        if (cboTemplate.Items.Count > 0)
            cboTemplate.SelectedIndex = 0;
    }

    private void LoadPrinters()
    {
        cboPrinter.Items.Clear();
        var printServer = new System.Printing.LocalPrintServer();
        foreach (var queue in printServer.GetPrintQueues())
            cboPrinter.Items.Add(queue.Name);

        var settings = PrintSettingsService.Load();
        var savedName = settings.PagePrint.PrinterName;
        if (!string.IsNullOrEmpty(savedName))
        {
            for (int i = 0; i < cboPrinter.Items.Count; i++)
            {
                if (cboPrinter.Items[i]?.ToString() == savedName)
                {
                    cboPrinter.SelectedIndex = i;
                    break;
                }
            }
        }
        if (cboPrinter.SelectedIndex < 0 && cboPrinter.Items.Count > 0)
            cboPrinter.SelectedIndex = 0;
    }

    private LabelPrintItem CurrentItem()
    {
        // 同步输入框到基准行（双击修改由 ItemsChanged 回填输入框，此处保持一致）
        _baseItem.PartNo = txtPartNo.Text;
        _baseItem.Name = txtName.Text;
        _baseItem.CarType = txtCarType.Text;
        return _baseItem;
    }

    /// <summary>预览中双击修改文字后回填输入框</summary>
    private void SyncInputsFromEditor()
    {
        if (editor.Items.Count == 0) return;
        var it = editor.Items[0];
        txtPartNo.Text = it.PartNo ?? "";
        txtName.Text = it.Name ?? "";
        if (txtCarType.Text != (it.CarType ?? ""))
            txtCarType.Text = it.CarType ?? "";
    }

    private int CurrentCopies()
    {
        if (int.TryParse(txtCopies.Text, out var c) && c > 0 && c <= 9999) return c;
        return 1;
    }

    private void Template_Changed(object sender, RoutedEventArgs e)
    {
        BuildPreview();
        ApplyPrinterBinding();
    }

    /// <summary>切换/加载模板时联动打印机：模板有绑定则自动选中绑定打印机（用户可手动改选覆盖）</summary>
    private void ApplyPrinterBinding()
    {
        if (cboTemplate.SelectedItem is not LabelTemplate tpl) return;
        var bound = LabelTemplateService.GetBoundPrinter(tpl.Name);
        if (string.IsNullOrEmpty(bound)) return;
        for (int i = 0; i < cboPrinter.Items.Count; i++)
        {
            if (cboPrinter.Items[i]?.ToString() == bound)
            {
                cboPrinter.SelectedIndex = i;
                break;
            }
        }
    }

    private void Copies_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => BuildPreview();

    /// <summary>零件编码编辑实时刷新预览（仅本次打印生效）</summary>
    private void PartNo_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => BuildPreview();

    /// <summary>配件名称编辑实时刷新预览（仅本次打印生效）</summary>
    private void Name_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => BuildPreview();

    /// <summary>车型编辑实时刷新预览（仅本次打印生效）</summary>
    private void CarType_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => BuildPreview();

    private void BuildPreview()
    {
        if (cboTemplate.SelectedItem is not LabelTemplate tpl) return;
        editor.SetTemplate(tpl);
        editor.SetItems(new[] { CurrentItem() });
    }

    /// <summary>打印完成后还原零件编码/配件名称原值（仅内存，不写库）</summary>
    private void RestoreOriginalValues()
    {
        _baseItem.PartNo = _originalPartNo;
        _baseItem.Name = _originalName;
        txtPartNo.Text = _originalPartNo ?? "";
        txtName.Text = _originalName ?? "";
    }

    private async void BtnPrint_Click(object sender, RoutedEventArgs e)
    {
        var printerName = cboPrinter.SelectedItem?.ToString();
        if (string.IsNullOrEmpty(printerName))
        {
            MessageBox.Show("请选择打印机", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (cboTemplate.SelectedItem is not LabelTemplate tpl)
        {
            MessageBox.Show("请选择标签模板", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var items = Enumerable.Repeat(editor.Items.FirstOrDefault() ?? CurrentItem(), CurrentCopies());
            var (doc, _) = LabelLayoutBuilder.Build(items, tpl);

            // 网络打印：标签文档在本机渲染（模板/份数均在本机），XPS 发往打印服务器输出
            if (RemotePrintHelper.IsEnabled)
            {
                var decision = await RemotePrintHelper.TryPrintLabelRemotelyAsync(
                    doc, printerName, $"标签_{tpl.Name}_{DateTime.Now:HHmmss}.xps");
                if (decision == RemotePrintDecision.Cancelled) return;
                if (decision == RemotePrintDecision.RemoteDone)
                {
                    RestoreOriginalValues();
                    DialogResult = true;
                    return;
                }
                // 回退本机打印：改用本机打印设置中的打印机（为空取默认打印机）
                printerName = PrintSettingsService.Load().PagePrint.PrinterName
                              ?? new System.Printing.LocalPrintServer().DefaultPrintQueue?.Name;
                if (string.IsNullOrEmpty(printerName))
                {
                    MessageBox.Show("未找到本机可用打印机", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
            }

            LabelPrintHelper.Print(doc, printerName, tpl);
            // 本次打印已完成：还原零件编码/配件名称原值
            RestoreOriginalValues();
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打印失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}

/// <summary>标签静默打印辅助：FixedDocument + PrintQueue + 模板纸张尺寸</summary>
public static class LabelPrintHelper
{
    /// <summary>
    /// 静默打印标签文档。PageMediaSize 以模板页尺寸（mm）换算为 1/96 英寸交给驱动。
    /// </summary>
    public static void Print(FixedDocument doc, string printerName, LabelTemplate tpl)
    {
        var printServer = new System.Printing.LocalPrintServer();
        var queue = printServer.GetPrintQueue(printerName)
                    ?? throw new InvalidOperationException($"未找到打印机: {printerName}");

        var pp = doc.DocumentPaginator.PageSize;
        var ticket = queue.DefaultPrintTicket.Clone();
        ticket.CopyCount = 1;
        ticket.PageMediaSize = new System.Printing.PageMediaSize((int)pp.Width, (int)pp.Height);

        var writer = System.Printing.PrintQueue.CreateXpsDocumentWriter(queue);
        writer.Write(doc.DocumentPaginator, ticket);
    }
}