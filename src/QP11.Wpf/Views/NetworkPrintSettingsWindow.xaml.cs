using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using QP11.Wpf.Services;

namespace QP11.Wpf.Views;

/// <summary>
/// 网络打印设置窗口：配置打印服务器地址与打印机，持久化到本机 printsettings.json。
/// 仅作为客户端的电脑需要开启；打印服务器（USB 直连打印机的那台电脑）无需配置。
/// </summary>
public partial class NetworkPrintSettingsWindow : Window
{
    public NetworkPrintSettingsWindow()
    {
        InitializeComponent();
        var s = PrintSettingsService.Load().RemotePrint;
        chkEnabled.IsChecked = s.Enabled;
        chkServerMode.IsChecked = s.ServerMode;
        txtServerUrl.Text = s.ServerUrl;
        // 已保存的打印机名先填入下拉（待点击「获取打印机列表」后刷新为服务器实际列表）
        if (!string.IsNullOrEmpty(s.BillPrinterName)) cboBillPrinter.Items.Add(s.BillPrinterName);
        if (!string.IsNullOrEmpty(s.LabelPrinterName)) cboLabelPrinter.Items.Add(s.LabelPrinterName);
        cboBillPrinter.SelectedItem = s.BillPrinterName;
        cboLabelPrinter.SelectedItem = s.LabelPrinterName;
        UpdateControlsState();
    }

    private void UpdateControlsState()
    {
        bool enabled = chkEnabled.IsChecked == true;
        btnTest.IsEnabled = enabled;
        cboBillPrinter.IsEnabled = enabled;
        cboLabelPrinter.IsEnabled = enabled;
    }

    private void Enabled_Changed(object sender, RoutedEventArgs e) => UpdateControlsState();

    private void ServerUrl_Changed(object sender, TextChangedEventArgs e)
    {
        // 地址修改后旧打印机列表可能失效，置灰提示重新获取（不自动清空已选项）
        if (cboBillPrinter.Items.Count > 0 || cboLabelPrinter.Items.Count > 0)
            txtHint.Text = "服务器地址已修改，请点击「获取打印机列表」刷新打印机";
    }

    /// <summary>获取打印服务器打印机列表（兼作连接测试）</summary>
    private async void BtnTest_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(txtServerUrl.Text))
        {
            MessageBox.Show("请先填写服务器地址", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        btnTest.IsEnabled = false;
        btnTest.Content = "获取中...";
        try
        {
            var printers = await RemotePrintHelper.GetServerPrintersAsync(txtServerUrl.Text.Trim());
            if (printers.Count == 0)
            {
                MessageBox.Show("连接成功，但打印服务器上未找到打印机", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            FillPrinterCombo(cboBillPrinter, printers);
            FillPrinterCombo(cboLabelPrinter, printers);
            txtHint.Text = $"连接成功，共 {printers.Count} 台打印机。请选择后保存。";
            txtHint.Foreground = System.Windows.Media.Brushes.Green;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"连接失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            txtHint.Text = "连接失败，请检查服务器地址、A 电脑是否开机且程序在运行、防火墙是否放行 5000 端口";
            txtHint.Foreground = System.Windows.Media.Brushes.Red;
        }
        finally
        {
            btnTest.IsEnabled = true;
            btnTest.Content = "获取打印机列表";
        }
    }

    private static void FillPrinterCombo(ComboBox combo, List<string> printers)
    {
        var selected = combo.SelectedItem?.ToString();
        combo.Items.Clear();
        foreach (var p in printers) combo.Items.Add(p);
        combo.SelectedItem = !string.IsNullOrEmpty(selected) && printers.Contains(selected)
            ? selected
            : printers.FirstOrDefault();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var enabled = chkEnabled.IsChecked == true;
        var serverUrl = txtServerUrl.Text.Trim();
        if (enabled && string.IsNullOrEmpty(serverUrl))
        {
            MessageBox.Show("启用网络打印必须填写服务器地址", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var settings = PrintSettingsService.Load();
        var wasServerMode = settings.RemotePrint.ServerMode;
        settings.RemotePrint.Enabled = enabled;
        settings.RemotePrint.ServerMode = chkServerMode.IsChecked == true;
        settings.RemotePrint.ServerUrl = serverUrl;
        settings.RemotePrint.BillPrinterName = cboBillPrinter.SelectedItem?.ToString() ?? "";
        settings.RemotePrint.LabelPrinterName = cboLabelPrinter.SelectedItem?.ToString() ?? "";
        PrintSettingsService.Save(settings);

        // 服务器模式：立即拉起本机 Web 服务（程序下次启动时由 App 启动逻辑自动开启）
        var msg = "网络打印设置已保存";
        if (settings.RemotePrint.ServerMode)
        {
            if (!App.WebServiceIsRunning)
            {
                App.StartWebServer();
                msg += "，本机 Web 服务已启动";
            }
        }
        else if (wasServerMode)
        {
            msg += "；本机已取消服务器模式，如需停止 Web 服务请在桌面页手动操作";
        }

        MessageBox.Show(msg, "提示", MessageBoxButton.OK, MessageBoxImage.Information);
        Close();
    }
}
