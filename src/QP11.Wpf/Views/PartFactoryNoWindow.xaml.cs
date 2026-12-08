using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using QP11.Core.Entities;
using QP11.Services;

namespace QP11.Wpf.Views;

/// <summary>
/// 工厂内部编号绑定窗口
/// 手动为数据库中已有配件绑定工厂内部编号（一个配件可绑定多个编号，重复编号自动检测）
/// </summary>
public partial class PartFactoryNoWindow : Window
{
    private readonly PartFactoryNoService _service;
    private List<PartData> _allParts = new();
    private PartData? _selectedPart;
    /// <summary>三条件实时查询防抖计时器</summary>
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };

    /// <summary>无限下滑加载：过滤结果与已渲染行</summary>
    private const int PageSize = 200;
    private List<PartData> _filteredParts = new();
    private readonly ObservableCollection<PartData> _displayParts = new();
    private int _loadedCount;
    private bool _loadingMore;

    public PartFactoryNoWindow()
    {
        InitializeComponent();
        _service = App.ServiceProvider.GetRequiredService<PartFactoryNoService>();
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); ApplyPartFilter(); };
        dgParts.ItemsSource = _displayParts;
        Loaded += PartFactoryNoWindow_Loaded;
    }

    private async void PartFactoryNoWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= PartFactoryNoWindow_Loaded;
        txtStatus.Text = "正在加载配件数据...";
        try
        {
            var repo = App.ServiceProvider.GetRequiredService<Core.Interfaces.IPartRepository>();
            _allParts = (await repo.GetAllAsync()).ToList();
            txtStatus.Text = $"配件共 {_allParts.Count} 个";
        }
        catch (Exception ex)
        {
            txtStatus.Text = "加载配件数据失败";
            Serilog.Log.Warning(ex, "内部编号绑定窗口加载配件列表失败");
            MessageBox.Show($"加载配件数据失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        ApplyPartFilter();

        // 加载供应商数据源（工厂名称下拉：拼音码检索、上下键选择、回车确认）
        try
        {
            var supplierRepo = App.ServiceProvider.GetRequiredService<Core.Interfaces.ISupplierRepository>();
            cboFactoryName.SetSuppliers((await supplierRepo.GetAllAsync()).ToList());
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "内部编号绑定窗口加载供应商列表失败");
        }
    }

    /// <summary>三条件过滤配件列表（编码/名称/车型 AND 组合，模糊匹配；结果分批渲染支持无限下滑）</summary>
    private void ApplyPartFilter()
    {
        var kwNo = txtSearchPartNo.Text?.Trim() ?? "";
        var kwName = txtSearchName.Text?.Trim() ?? "";
        var kwType = txtSearchCartype.Text?.Trim() ?? "";

        IEnumerable<PartData> source = _allParts.Where(p => !string.Equals(p.Place?.Trim(), "废品仓", StringComparison.Ordinal));
        if (kwNo.Length > 0)
            source = source.Where(p => p.Partno?.IndexOf(kwNo, StringComparison.OrdinalIgnoreCase) >= 0);
        if (kwName.Length > 0)
            source = source.Where(p => p.Name?.IndexOf(kwName, StringComparison.OrdinalIgnoreCase) >= 0);
        if (kwType.Length > 0)
            source = source.Where(p => p.Cartype?.IndexOf(kwType, StringComparison.OrdinalIgnoreCase) >= 0);

        _filteredParts = source.ToList();
        _loadedCount = 0;
        _loadingMore = false;
        _displayParts.Clear();
        LoadMoreParts();
        txtPartStats.Text = $"显示 {_displayParts.Count}/{_filteredParts.Count} 个";
    }

    /// <summary>追加下一批过滤结果到列表（滚动到底部自动调用）</summary>
    private void LoadMoreParts()
    {
        if (_loadedCount >= _filteredParts.Count) return;
        foreach (var p in _filteredParts.Skip(_loadedCount).Take(PageSize))
            _displayParts.Add(p);
        _loadedCount += PageSize;
        txtPartStats.Text = $"显示 {_displayParts.Count}/{_filteredParts.Count} 个";
    }

    /// <summary>滚动接近底部时自动加载下一批（无限下滑）</summary>
    private void DgParts_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_loadingMore || e.ExtentHeight <= 0) return;
        if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 50 && _loadedCount < _filteredParts.Count)
        {
            _loadingMore = true;
            dgParts.Dispatcher.BeginInvoke(() =>
            {
                try { LoadMoreParts(); }
                finally { _loadingMore = false; }
            }, DispatcherPriority.Background);
        }
    }

    // ── 搜索交互：实时防抖 + 自动全选 + 左右方向键切换（与标签打印页一致） ──

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void TxtSearch_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox tb)
            tb.Dispatcher.BeginInvoke(() => tb.SelectAll(), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void TxtSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox tb) return;
        bool atStart = tb.CaretIndex == 0;
        bool atEnd = tb.CaretIndex >= tb.Text.Length;
        bool allSelected = tb.SelectionLength > 0 && tb.SelectionLength == tb.Text.Length;

        // 光标在端部或全选状态时，左右方向键切换输入框
        if (e.Key == Key.Left && (atStart || allSelected))
        {
            e.Handled = true;
            MoveSearchFocus(-1);
        }
        else if (e.Key == Key.Right && (atEnd || allSelected))
        {
            e.Handled = true;
            MoveSearchFocus(1);
        }
    }

    private void MoveSearchFocus(int delta)
    {
        var boxes = new[] { txtSearchPartNo, txtSearchName, txtSearchCartype };
        int idx = -1;
        for (int i = 0; i < boxes.Length; i++)
        {
            if (boxes[i].IsKeyboardFocusWithin) { idx = i; break; }
        }
        if (idx < 0) return;
        int next = idx + delta;
        if (next >= 0 && next < boxes.Length)
            boxes[next].Dispatcher.BeginInvoke(() =>
            {
                boxes[next].Focus();
                boxes[next].SelectAll();
            }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private async void DgParts_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedPart = dgParts.SelectedItem as PartData;
        if (_selectedPart == null)
        {
            txtSelectedPart.Text = "未选择配件";
            dgBindings.ItemsSource = null;
            return;
        }

        txtSelectedPart.Text = $"{_selectedPart.Partno} - {_selectedPart.Name}";
        await LoadBindingsAsync();
    }

    private async Task LoadBindingsAsync()
    {
        if (_selectedPart == null) return;
        try
        {
            var bindings = await _service.GetByPartIdAsync(_selectedPart.Partid);
            dgBindings.ItemsSource = bindings;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "加载内部编号绑定失败 partid={Partid}", _selectedPart.Partid);
            MessageBox.Show($"加载绑定数据失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnBind_Click(object sender, RoutedEventArgs e)
    {
        await BindAsync();
    }

    private async void TxtFactoryNo_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await BindAsync();
        }
    }

    private async System.Threading.Tasks.Task BindAsync()
    {
        if (_selectedPart == null)
        {
            MessageBox.Show("请先在左侧选择要绑定的配件", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var factoryNo = txtFactoryNo.Text?.Trim() ?? "";
        if (factoryNo.Length == 0)
        {
            MessageBox.Show("请输入工厂内部编号", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            txtFactoryNo.Focus();
            return;
        }

        try
        {
            var error = await _service.AddAsync(_selectedPart.Partid, factoryNo, cboFactoryName.SearchText?.Trim());
            if (error != null)
            {
                MessageBox.Show(error, "绑定失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            txtStatus.Text = $"已绑定内部编号 {factoryNo} → {_selectedPart.Partno}";
            txtFactoryNo.Text = "";
            cboFactoryName.ClearSelection();
            txtFactoryNo.Focus();
            await LoadBindingsAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "绑定内部编号异常");
            MessageBox.Show($"绑定失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnDeleteBinding_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not PartFactoryNo binding) return;
        if (MessageBox.Show($"确定删除内部编号 {binding.FactoryNo} 的绑定？", "确认",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        try
        {
            await _service.DeleteAsync(binding.Id);
            txtStatus.Text = $"已删除内部编号 {binding.FactoryNo}";
            await LoadBindingsAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "删除内部编号绑定失败 id={Id}", binding.Id);
            MessageBox.Show($"删除失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
