using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QP11.Core.Models;

namespace QP11.Wpf.Views;

/// <summary>
/// 修改库存窗口：输入修改后的库存数量，实时显示差异（正增负减）。
/// 只负责收集目标数量，落库与进货历史留痕由 StockAdjustService 完成。
/// </summary>
public partial class StockModifyWindow : Window
{
    private readonly long _currentAmount;

    /// <summary>修改后的库存数量（点击确定后有效）</summary>
    public long NewAmount { get; private set; }

    public StockModifyWindow(PartStockDisplay part)
    {
        InitializeComponent();
        _currentAmount = part.Amount ?? 0;
        txtPartNo.Text = part.PartNo ?? "";
        txtName.Text = part.Name ?? "";
        txtCurrent.Text = _currentAmount.ToString();
        txtPlace.Text = string.IsNullOrWhiteSpace(part.Place) ? "—" : part.Place;
        txtNewAmount.Text = _currentAmount.ToString();

        Loaded += (_, _) =>
        {
            txtNewAmount.Focus();
            txtNewAmount.SelectAll();
        };
        UpdateDiff();
    }

    private void TxtNewAmount_TextChanged(object sender, TextChangedEventArgs e) => UpdateDiff();

    private void UpdateDiff()
    {
        if (!long.TryParse(txtNewAmount.Text.Trim(), out var value))
        {
            txtDiff.Text = "请输入整数";
            txtDiff.Foreground = Brushes.Gray;
            return;
        }

        var diff = value - _currentAmount;
        if (diff == 0)
        {
            txtDiff.Text = "无变化";
            txtDiff.Foreground = Brushes.Gray;
        }
        else
        {
            txtDiff.Text = diff > 0 ? $"+{diff}" : diff.ToString();
            txtDiff.Foreground = diff > 0 ? Brushes.Green : Brushes.Red;
        }
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (!long.TryParse(txtNewAmount.Text.Trim(), out var value))
        {
            MessageBox.Show("请输入有效的整数库存数量", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            txtNewAmount.Focus();
            txtNewAmount.SelectAll();
            return;
        }
        if (value < 0)
        {
            MessageBox.Show("库存数量不能小于 0", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            txtNewAmount.Focus();
            txtNewAmount.SelectAll();
            return;
        }
        if (value == _currentAmount)
        {
            MessageBox.Show("库存未发生变化，无需修改", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        NewAmount = value;
        DialogResult = true;
    }
}
