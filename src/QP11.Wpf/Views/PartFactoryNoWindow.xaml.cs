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

    /// <summary>配件档案仓位快照（partid → part_data.place）。
    /// 多条件查询返回的 Place 来自库存表，无库存行的配件仓位为空会漏过废品仓过滤，
    /// 故统一以档案仓位兜底判断。</summary>
    private Dictionary<long, string?> _origPlaceMap = new();

    /// <summary>绑定数快照（partid → 绑定的内部编号数量），配件列表"绑定数"列用</summary>
    private Dictionary<long, int> _bindCountMap = new();

    /// <summary>把绑定数快照套到配件行上（未绑定的显示为空）</summary>
    private void ApplyBindCounts(IEnumerable<PartData> parts)
    {
        foreach (var p in parts)
            p.BindCount = _bindCountMap.TryGetValue(p.Partid, out var c) && c > 0 ? c : null;
    }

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
            _origPlaceMap = _allParts.ToDictionary(p => p.Partid, p => p.Place);

            // 填充库存列（part_stock 多仓位行累加）
            var stockMap = await repo.GetStockAmountMapAsync();
            foreach (var p in _allParts)
            {
                if (stockMap.TryGetValue(p.Partid, out var amt))
                    p.StockAmount = amt;
            }

            // 填充绑定数列
            _bindCountMap = await _service.GetBindingCountsAsync();
            ApplyBindCounts(_allParts);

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

        // 废品仓排除：显示行仓位（可能来自库存表）与档案仓位任一为废品仓即排除
        bool IsWaste(PartData p) =>
            string.Equals(p.Place?.Trim(), "废品仓", StringComparison.Ordinal)
            || (_origPlaceMap.TryGetValue(p.Partid, out var op)
                && string.Equals(op?.Trim(), "废品仓", StringComparison.Ordinal));
        IEnumerable<PartData> source = _allParts.Where(p => !IsWaste(p));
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

    // ── 搜索交互：三条件实时防抖查询 + 多条件查询弹窗 + 回车过滤 + 自动全选 + 左右方向键切换 ──

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    /// <summary>
    /// 多条件查询：弹窗输入多个配件编号（每行一个），按编号模糊匹配刷新配件列表
    /// （与销售开单页/配件选择窗口的 BtnMultiCodeQuery_Click 行为一致）
    /// </summary>
    private async void BtnMultiCodeQuery_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new MultiCodeQueryDialog { Owner = this };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var repo = App.ServiceProvider.GetRequiredService<Core.Interfaces.IPartRepository>();
            var data = await repo.GetStockListByCodesAsync(dlg.Codes, includeNoStockParts: true);
            _allParts = data.Select(p => new PartData
            {
                Partid = p.PartId,
                Partno = p.PartNo,
                Name = p.Name,
                Cartype = p.CarType,
                Carname = p.CarName,
                Unit = p.Unit,
                Place = p.Place,
                Inprice = p.InPrice,
                Lsprice = p.LsPrice,
                Pfprice = p.PfPrice,
                Memo = p.Memo,
                StockAmount = p.Amount,
                Isck = p.Isck,
                StockWarning = p.Warning
            }).ToList();

            // 多条件查询结果补上绑定数（列表对象是新new的，快照按 partid 回填）
            ApplyBindCounts(_allParts);

            // 清空三条件，让多条件查询结果完整显示（三条件仍可在结果内继续回车过滤）
            txtSearchPartNo.Text = "";
            txtSearchName.Text = "";
            txtSearchCartype.Text = "";
            ApplyPartFilter();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "多条件查询失败");
            MessageBox.Show($"多条件查询失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>搜索框内回车 = 按当前三条件过滤</summary>
    private void TxtSearch_Enter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ApplyPartFilter();
        }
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
            // 绑定数列同步 +1（PartData 非 INPC，Items.Refresh 刷新当前行显示）
            _bindCountMap.TryGetValue(_selectedPart.Partid, out var prevCnt);
            _bindCountMap[_selectedPart.Partid] = prevCnt + 1;
            _selectedPart.BindCount = prevCnt + 1;
            dgParts.Items.Refresh();
            // 工厂名称保留不清空：连续给多个配件绑定同一工厂时无需重复选择，
            // 切换配件也不清除，仅用户手动改名时才变更
            txtFactoryNo.Text = "";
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
            // 绑定数列同步 -1
            if (_bindCountMap.TryGetValue(binding.Partid, out var cur) && cur > 1)
                _bindCountMap[binding.Partid] = cur - 1;
            else
                _bindCountMap.Remove(binding.Partid);
            ApplyBindCounts(_displayParts);
            dgParts.Items.Refresh();
            await LoadBindingsAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "删除内部编号绑定失败 id={Id}", binding.Id);
            MessageBox.Show($"删除失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
