using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Extensions.DependencyInjection;
using QP11.Services;

namespace QP11.Wpf.Views;

/// <summary>
/// 客户分类年度对账表（可复用内页）：按 Category（外地月结/虹梅月结等）出"客户 × 1~12月未做账金额 + 备注"。
/// 金额口径 = bill_sell.arrear（单据挂账字段，与销售明细/一键做账一致），做账后清零、月度金额同步减少。
/// 支持 Ctrl+C 复制催账话术（Shift 逐格挑选月份，仅限同一客户），备注独立表按客户×年度存储。
/// </summary>
public partial class MonthlyFinanceControl : UserControl
{
    private readonly MonthlyFinanceService _service;
    /// <summary>本页对应的客户分类（client_infor.level 值）</summary>
    public string Category { get; set; } = QP11.Core.Constants.ClientCategory.Monthly;

    private int _year;
    private bool _suppressRowLimit;
    /// <summary>查询结果全量列表（筛选下拉在内存中过滤，不重查数据库）</summary>
    private List<FinanceRowItem> _allItems = new();

    public MonthlyFinanceControl()
    {
        InitializeComponent();
        _service = App.ServiceProvider.GetRequiredService<MonthlyFinanceService>();

        // 年份下拉：近 3 年（最大到当前年，未来年份不显示），默认当年
        var current = DateTime.Now.Year;
        cboYear.ItemsSource = Enumerable.Range(current - 2, 3).ToList();
        cboYear.SelectedItem = current;
        _year = current;

        // 筛选下拉：全部/DP/非DP/开票（内存过滤）+ 合计筛选：全部/合计为0/合计非0
        cboFilter.ItemsSource = new[] { "全部", "DP", "非DP", "开票" };
        cboFilter.SelectedIndex = 0;
        cboTotalFilter.ItemsSource = new[] { "全部", "合计为0", "合计非0" };
        cboTotalFilter.SelectedIndex = 0;

        // 页签切换/首次显示时自动查询（Tab 常驻复用实例，做账后切回自动刷新最新金额）
        rootGrid.IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue) _ = QueryAsync();
        };
    }

    private async void BtnQuery_Click(object sender, RoutedEventArgs e)
    {
        if (cboYear.SelectedItem is not int y) return;
        _year = y;
        await QueryAsync();
    }

    private async Task QueryAsync()
    {
        try
        {
            txtStats.Text = "正在查询...";
            var rows = await _service.GetMonthlyFinanceAsync(_year, Category);
            // 虹梅月结：与 WPS 表自定义排序一致——
            // ① 分类（名称含"N区"=有区号 → 名称含"二期"=二期客户 → 其余=无区号）
            // ② 区号升序 ③ 号升序 ④ 客户名称；其他分类按拼音首字母
            if (Category == QP11.Core.Constants.ClientCategory.HongMei)
            {
                rows = rows
                    .Select(r => new { Row = r, Zone = ExtractZoneHao(r.Name) })
                    .OrderBy(x => ClassRankHongMei(x.Row.Name, x.Zone.Zone != null))
                    .ThenBy(x => x.Zone.Zone ?? int.MaxValue)
                    .ThenBy(x => x.Zone.Hao ?? int.MaxValue)
                    .ThenBy(x => x.Row.Name, StringComparer.Ordinal)
                    .Select(x => x.Row)
                    .ToList();
            }
            else
            {
                rows = rows
                    .OrderBy(r => QP11.Wpf.Helpers.PinyinHelper.GetPinyinInitials(r.Name ?? ""), StringComparer.OrdinalIgnoreCase)
                    .ThenBy(r => r.Name, StringComparer.Ordinal)
                    .ToList();
            }
            var items = rows.Select(r => new FinanceRowItem
            {
                Cid = r.Cid,
                Name = r.Name,
                IsCurrentYear = _year == DateTime.Now.Year,
                Months = r.Months,
                M1 = CellText(r.Months[0], 1, _year),
                M2 = CellText(r.Months[1], 2, _year),
                M3 = CellText(r.Months[2], 3, _year),
                M4 = CellText(r.Months[3], 4, _year),
                M5 = CellText(r.Months[4], 5, _year),
                M6 = CellText(r.Months[5], 6, _year),
                M7 = CellText(r.Months[6], 7, _year),
                M8 = CellText(r.Months[7], 8, _year),
                M9 = CellText(r.Months[8], 9, _year),
                M10 = CellText(r.Months[9], 10, _year),
                M11 = CellText(r.Months[10], 11, _year),
                M12 = CellText(r.Months[11], 12, _year),
                Note = r.Note
            }).ToList();
            if (items.Count == 0)
            {
                _allItems = new List<FinanceRowItem>();
                dgMain.ItemsSource = _allItems;
                txtStats.Text = $"{_year} 年没有{Category}客户，请先到客户管理给客户设置【{Category}】分类";
                return;
            }
            dgMain.ItemsSource = _allItems = items;
            ApplyFilter();
        }
        catch (Exception ex)
        {
            txtStats.Text = "";
            MessageBox.Show($"查询失败: {ex.Message}", "错误");
        }
    }

    /// <summary>筛选下拉变更（内存过滤，不重查数据库）</summary>
    private void CboFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_allItems.Count == 0) return;
        ApplyFilter();
    }

    /// <summary>合计筛选下拉变更（内存过滤，不重查数据库）</summary>
    private void CboTotalFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_allItems.Count == 0) return;
        ApplyFilter();
    }

    /// <summary>
    /// 按两个筛选下拉组合过滤客户（客户名筛选 + 合计筛选，均为内存过滤不重查数据库）：
    /// 客户名：全部 / DP（名称带DP） / 非DP（排除带DP） / 开票（名称带开票），DP 大小写不限；
    /// 合计：全部 / 合计为0 / 合计非0
    /// </summary>
    private void ApplyFilter()
    {
        var mode = cboFilter.SelectedItem as string ?? "全部";
        IEnumerable<FinanceRowItem> q = _allItems;
        switch (mode)
        {
            case "DP":
                q = q.Where(r => (r.Name ?? "").Contains("DP", StringComparison.OrdinalIgnoreCase));
                break;
            case "非DP":
                q = q.Where(r => !(r.Name ?? "").Contains("DP", StringComparison.OrdinalIgnoreCase));
                break;
            case "开票":
                q = q.Where(r => (r.Name ?? "").Contains("开票", StringComparison.Ordinal));
                break;
        }
        var totalMode = cboTotalFilter.SelectedItem as string ?? "全部";
        if (totalMode == "合计为0")
            q = q.Where(r => r.Total == 0);
        else if (totalMode == "合计非0")
            q = q.Where(r => r.Total != 0);

        var list = q.ToList();
        dgMain.ItemsSource = list;
        txtStats.Text = list.Count == _allItems.Count
            ? $"{Category}客户共 {list.Count} 个（{_year} 年）"
            : $"显示 {list.Count}/{_allItems.Count} 个客户（{_year} 年）";
    }

    /// <summary>Ctrl+C 复制（备注编辑态放行）：合计格=催账话术 / 名称列=客户名称列表 / 月份格=月份话术</summary>
    private void DgMain_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.C || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        if (e.OriginalSource is TextBox) return; // 正在编辑备注时走默认复制
        e.Handled = true;
        CopySelection();
    }

    /// <summary>
    /// Ctrl+C 分派：
    /// 1) 仅选中客户名称列（支持按住左键下滑跨行多选）→ 复制客户名称，每行一个；
    /// 2) 选中合计单元格（仅一个客户）→ 复制催账话术（全部非零月份，排除当月，不带客户名）；
    /// 3) 选中月份单元格 → 复制所选月份话术（仅限同一客户）。
    /// </summary>
    private void CopySelection()
    {
        if (dgMain.ItemsSource is not IEnumerable<FinanceRowItem>) return;
        var cells = dgMain.SelectedCells.Cast<DataGridCellInfo>().ToList();
        if (cells.Count == 0) return;

        static bool IsNameCol(DataGridCellInfo c) => c.Column?.Header?.ToString() == "客户名称";
        var nameCells = cells.Where(IsNameCol).ToList();
        var otherCells = cells.Where(c => !IsNameCol(c)).ToList();

        // 1) 客户名称列表复制
        if (otherCells.Count == 0 && nameCells.Count > 0)
        {
            var names = nameCells
                .Select(c => (c.Item as FinanceRowItem)?.Name ?? "")
                .Where(n => n.Length > 0)
                .Distinct()
                .ToList();
            if (names.Count == 0) return;
            var (ok, err) = ClipboardNative.SetTextWithRetry(string.Join("\r\n", names));
            if (!ok)
            {
                MessageBox.Show($"复制到剪贴板失败: {err}", "错误");
                return;
            }
            txtStats.Text = $"已复制 {names.Count} 个客户名称";
            return;
        }

        // 2) 催账话术（合计单元格触发）
        // 注意：DataGridCellInfo 是结构体，FirstOrDefault 未命中返回 default 而非 null，
        // 不能用 != null 判断（CS8073 恒真），否则月份多选会误入本分支后静默返回
        if (cells.Any(c => c.Column?.Header?.ToString() == "合计"))
        {
            if (cells.Select(c => c.Item).Distinct().Count() > 1)
            {
                MessageBox.Show("一次只能复制一个客户的账单，请勿跨客户选择", "提示");
                return;
            }
            var totalRow = cells.Select(c => c.Item).OfType<FinanceRowItem>().FirstOrDefault();
            if (totalRow != null) CopyReminderCore(totalRow);
            return;
        }

        // 3) 月份话术（原逻辑）
        var rowGroups = cells.GroupBy(c => c.Item).ToList();
        if (rowGroups.Count != 1 || rowGroups[0].Key is not FinanceRowItem monthRow) return;
        var months = rowGroups[0]
            .Select(c => MonthFromHeader(c.Column?.Header?.ToString()))
            .Where(m => m.HasValue).Select(m => m!.Value)
            .Distinct().OrderBy(m => m).ToList();
        if (months.Count > 0)
            CopyReminderCore(monthRow, months);
    }

    /// <summary>生成并复制催账话术；months 为空时默认整行全部非零月份（自动排除当月）</summary>
    private void CopyReminderCore(FinanceRowItem row, List<int>? months = null)
    {
        if (months == null || months.Count == 0)
        {
            months = Enumerable.Range(1, 12).Where(m => row.MonthVals[m - 1] != 0).ToList();
        }
        // 复制排除当月：当前年的当月未结束（页面显示"待统计"），不进催账话术
        months.RemoveAll(m => row.IsCurrentYear && m == DateTime.Now.Month);
        if (months.Count == 0)
        {
            MessageBox.Show($"{row.Name} 当前没有待收款月份（全部为 0）", "提示");
            return;
        }

        var parts = months.Select(m => $"{m}月{FormatAmt(row.MonthVals[m - 1])}");
        var sum = months.Sum(m => row.MonthVals[m - 1]);
        // 不带客户名前缀（用户要求，直接粘贴发送）
        var text = $"{string.Join("，", parts)}，货款一共{FormatAmt(sum)}，安排一下！";
        try
        {
            // Win32 API + 重试：WPF Clipboard.SetText 偶发 CLIPBRD_E_CANT_OPEN（剪贴板被其他程序短暂占用）
            var (ok, err) = ClipboardNative.SetTextWithRetry(text);
            if (!ok)
            {
                MessageBox.Show($"复制到剪贴板失败: {err}", "错误");
                return;
            }
            txtStats.Text = $"已复制催账信息（{months.Count} 个月，合计 {sum:0.##}）";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"复制到剪贴板失败: {ex.Message}", "错误");
        }
    }

    /// <summary>列头解析月份（"8月"→8；名称/合计/备注等返回 null）</summary>
    private static int? MonthFromHeader(string? header)
    {
        if (string.IsNullOrEmpty(header) || !header.EndsWith("月")) return null;
        return int.TryParse(header.TrimEnd('月'), out var m) && m >= 1 && m <= 12 ? m : null;
    }

    /// <summary>
    /// 客户名称列：清空现有选择后交给 DataGrid 原生处理（单击选中 / 按住左键下滑跨行多选，复制客户名称用）；
    /// 其他列：Shift+点击 = 逐个挑选月份（选中/取消该格，不做范围框选），且仅限同一客户行内。
    /// 备注列不拦截（正常进入编辑）。
    /// </summary>
    private void DgMain_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is TextBox) return; // 备注编辑态放行
        var cell = FindCellAncestor(e.OriginalSource as DependencyObject);
        if (cell == null) return;

        // 客户名称列 → 原生跨行多选
        if (cell.Column?.Header?.ToString() == "客户名称")
        {
            if (dgMain.SelectedCells.Count > 0)
            {
                _suppressRowLimit = true;
                try { dgMain.UnselectAllCells(); }
                finally { _suppressRowLimit = false; }
            }
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0) return;

        var selectedItems = dgMain.SelectedCells.Cast<DataGridCellInfo>()
            .Select(c => c.Item).Distinct().ToList();

        if (selectedItems.Count == 0)
        {
            // 无任何选中时的第一次 Shift+点击：先建立当前单元格锚点再选中。
            // 直接设容器 IsSelected 会被 DataGrid 的空 CurrentCell 状态重置（实测首次点击不生效）
            _suppressRowLimit = true;
            try
            {
                dgMain.CurrentCell = new DataGridCellInfo(cell);
                cell.IsSelected = true;
                cell.Focus();
            }
            finally { _suppressRowLimit = false; }
            e.Handled = true;
            return;
        }

        if (selectedItems.Any(i => !ReferenceEquals(i, cell.DataContext)))
        {
            MessageBox.Show("只能选择同一客户的月份单元格", "提示");
            e.Handled = true;
            return;
        }

        cell.IsSelected = !cell.IsSelected;
        e.Handled = true; // 阻止 DataGrid 默认的 Shift 范围框选
    }

    /// <summary>可视树向上找所属单元格</summary>
    private static DataGridCell? FindCellAncestor(DependencyObject? source)
    {
        for (var d = source; d != null; d = System.Windows.Media.VisualTreeHelper.GetParent(d))
            if (d is DataGridCell cell) return cell;
        return null;
    }

    /// <summary>
    /// 禁止跨行多选：催账只能同一客户的月份。检测到选中单元格跨行时，
    /// 自动收缩到最近一次点击的行（Shift/Ctrl 点到其他行会重置为该行单格）。
    /// 纯客户名称列的跨行选择放行（批量复制客户名称用）。
    /// </summary>
    private void DgMain_SelectedCellsChanged(object sender, SelectedCellsChangedEventArgs e)
    {
        if (_suppressRowLimit) return;
        // 纯名称列（含跨行）放行；名称列点击清空选择时 AddedCells 为空也放行
        if (e.AddedCells.Count == 0 || e.AddedCells.All(c => c.Column?.Header?.ToString() == "客户名称")) return;
        var items = dgMain.SelectedCells.Cast<DataGridCellInfo>().Select(c => c.Item).Distinct().ToList();
        if (items.Count <= 1) return;

        var keepItem = e.AddedCells.Count > 0 ? e.AddedCells.Last().Item : items.Last();
        var keep = dgMain.SelectedCells.Cast<DataGridCellInfo>()
            .Where(c => ReferenceEquals(c.Item, keepItem)).ToList();

        _suppressRowLimit = true;
        try
        {
            dgMain.UnselectAllCells();
            foreach (var cell in keep)
                SelectCellContainer(cell);
        }
        finally { _suppressRowLimit = false; }
    }

    /// <summary>容器层选中单个单元格（虚拟化下刚点击的行一定已生成容器）</summary>
    private void SelectCellContainer(DataGridCellInfo cell)
    {
        if (cell.Item == null || cell.Column == null) return;
        if (dgMain.ItemContainerGenerator.ContainerFromItem(cell.Item) is DataGridRow rowContainer)
        {
            var presenter = FindVisualChild<System.Windows.Controls.Primitives.DataGridCellsPresenter>(rowContainer);
            var target = presenter?.Items.OfType<DataGridCell>().FirstOrDefault(c => c.Column == cell.Column);
            if (target != null) target.IsSelected = true;
        }
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T found) return found;
            var deeper = FindVisualChild<T>(child);
            if (deeper != null) return deeper;
        }
        return null;
    }

    /// <summary>金额格式：整数不带小数（775），小数保留（775.5）</summary>
    private static string FormatAmt(decimal d) => d.ToString("0.##");

    /// <summary>
    /// 月份单元格显示文本：查询当前年的"当月"（未结束）显示"待统计"不计算，
    /// 其他月份显示金额整数（不带小数）
    /// </summary>
    private static string CellText(decimal value, int month, int year)
        => year == DateTime.Now.Year && month == DateTime.Now.Month ? "待统计" : value.ToString("N0");

    /// <summary>
    /// 虹梅月结第一级排序键（对应 WPS 表"分类"列的自定义次序：有区号 → 二期客户 → 无区号）。
    /// 二期判定优先：名称含"二期"=二期客户(1)，无论有无区号；其余含"N区"=有区号(0)；其余=无区号(2)
    /// </summary>
    private static int ClassRankHongMei(string? name, bool hasZone)
    {
        var n = name ?? "";
        if (n.Contains("二期", StringComparison.Ordinal)) return 1;
        return hasZone ? 0 : 2;
    }

    /// <summary>从客户名称提取园区"区号+号"（"虹梅阁致24区6号"→(24,6)；"4区1号"→(4,1)；无"N区"返回 (null,null)）</summary>
    private static (int? Zone, int? Hao) ExtractZoneHao(string? name)
    {
        if (string.IsNullOrEmpty(name)) return (null, null);
        var m = System.Text.RegularExpressions.Regex.Match(name, @"(\d+)\s*区");
        if (!m.Success) return (null, null);
        int zone = int.Parse(m.Groups[1].Value);
        // 区号后面紧跟的"M号"（4区8号 → 号=8；有区无号 → null 排该区内最后）
        var m2 = System.Text.RegularExpressions.Regex.Match(name.Substring(m.Index + m.Length), @"^\s*(\d+)\s*号");
        return (zone, m2.Success ? int.Parse(m2.Groups[1].Value) : (int?)null);
    }

    /// <summary>备注单元格编辑提交后保存（独立备注表，客户×年度一条）</summary>
    private async void DgMain_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit) return;
        if (e.Column.Header?.ToString() != "备注") return;
        if (e.Row.Item is not FinanceRowItem item || string.IsNullOrEmpty(item.Cid)) return;

        var newText = (e.EditingElement as System.Windows.Controls.TextBox)?.Text ?? "";
        try
        {
            await _service.SaveNoteAsync(item.Cid!, _year, newText);
            txtStats.Text = $"已保存备注：{item.Name}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存备注失败: {ex.Message}", "错误");
        }
    }

    /// <summary>导出当前年份对账表到 Excel</summary>
    private async void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (dgMain.ItemsSource is not IEnumerable<FinanceRowItem> items || !items.Any())
        {
            MessageBox.Show("无数据可导出，请先查询", "提示");
            return;
        }

        try
        {
            var dt = new DataTable();
            dt.Columns.Add("客户名称");
            dt.Columns.Add("合计");
            for (int m = 1; m <= 12; m++) dt.Columns.Add($"{m}月");
            dt.Columns.Add("备注");

            foreach (var it in items)
            {
                var row = dt.NewRow();
                row["客户名称"] = it.Name ?? "";
                row["合计"] = it.Total;
                // 导出用显示文本（当前年的当月显示"待统计"，与页面一致）
                row["1月"] = it.M1; row["2月"] = it.M2; row["3月"] = it.M3; row["4月"] = it.M4;
                row["5月"] = it.M5; row["6月"] = it.M6; row["7月"] = it.M7; row["8月"] = it.M8;
                row["9月"] = it.M9; row["10月"] = it.M10; row["11月"] = it.M11; row["12月"] = it.M12;
                row["备注"] = it.Note ?? "";
                dt.Rows.Add(row);
            }

            var exportSvc = App.ServiceProvider.GetRequiredService<ExportService>();
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出对账表",
                Filter = "Excel 文件 (*.xlsx)|*.xlsx",
                FileName = $"对账表_{Category}_{_year}.xlsx",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
            };
            if (dlg.ShowDialog() != true) return;
            var (path, error) = await exportSvc.ExportMultiSheetToPathAsync(
                dlg.FileName, (dt, $"对账{_year}", new HashSet<int>()));
            if (error != null) MessageBox.Show(error, "导出失败");
            else MessageBox.Show($"导出成功：{path}", "提示");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败: {ex.Message}", "错误");
        }
    }

    /// <summary>跳转到销售明细对账：活跃客户换成当前筛选后的客户（含真实单数/金额），日期当年1月~上月月底</summary>
    private async void BtnGoSellQuery_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var filtered = (dgMain.ItemsSource as IEnumerable<FinanceRowItem>)?.ToList() ?? new List<FinanceRowItem>();
            if (filtered.Count == 0)
            {
                MessageBox.Show("当前列表为空（未查询或筛选结果为空）", "提示");
                return;
            }
            txtStats.Text = "正在获取客户...";
            var stats = await _service.GetClientStatsAsync(
                filtered.Select(f => f.Cid!).ToList(),
                new DateTime(DateTime.Today.Year, 1, 1),
                new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1));
            var statMap = stats.ToDictionary(s => s.Cid, s => (s.SellCount, s.TotalAmount));
            var clients = filtered.Select(f =>
            {
                var (cnt, total) = statMap.TryGetValue(f.Cid ?? "", out var v) ? v : (0, 0m);
                return (f.Cid ?? "", f.Name ?? "", cnt, total);
            }).ToList();
            if (Application.Current.MainWindow is not MainWindow main)
            {
                txtStats.Text = "";
                return;
            }
            txtStats.Text = "";
            main.OpenSellQueryForMonthlyClients(clients);
        }
        catch (Exception ex)
        {
            txtStats.Text = "";
            MessageBox.Show($"跳转失败: {ex.Message}", "错误");
        }
    }
}

/// <summary>负数金额判断（月度列红色高亮触发用）：decimal &lt; 0，或字符串以 - 开头（M1~M12 显示文本）返回 true</summary>
public class NegativeToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is decimal d) return d < 0;
        if (value is string s && s.StartsWith("-")) return true;
        return false;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>字符串包含判断（客户名带"开票"黄色高亮触发用）：value 包含 parameter 关键字返回 true</summary>
public class StringContainsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is string s && parameter is string kw && kw.Length > 0 && s.Contains(kw, StringComparison.Ordinal);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>金额为 0 判断（月度单元格淡灰背景触发用）：decimal 为 0 或金额字符串解析为 0 返回 true</summary>
public class ZeroToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is decimal d) return d == 0;
        if (value is string s && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v))
            return v == 0;
        return false;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// Win32 剪贴板写入（用户指定方案）：OpenClipboard 失败时重试，
/// 规避 WPF Clipboard.SetText 偶发的 CLIPBRD_E_CANT_OPEN（剪贴板被微信/输入法等短暂占用）
/// </summary>
public static class ClipboardNative
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();
    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    public static (bool Ok, string Error) SetTextWithRetry(string text, int retries = 10)
    {
        for (int attempt = 1; attempt <= retries; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(50);
                continue;
            }
            try
            {
                EmptyClipboard();
                var bytes = Encoding.Unicode.GetBytes(text + "\0");
                var hMem = GlobalAlloc(GMEM_MOVEABLE, (nuint)bytes.Length);
                if (hMem == IntPtr.Zero) return (false, "GlobalAlloc 失败");
                var ptr = GlobalLock(hMem);
                if (ptr == IntPtr.Zero)
                {
                    GlobalFree(hMem);
                    return (false, "GlobalLock 失败");
                }
                try { Marshal.Copy(bytes, 0, ptr, bytes.Length); }
                finally { GlobalUnlock(hMem); }
                if (SetClipboardData(CF_UNICODETEXT, hMem) == IntPtr.Zero)
                {
                    // 失败时系统未接管内存，需要自行释放；成功后归系统所有，不能再 Free
                    GlobalFree(hMem);
                    return (false, "SetClipboardData 失败");
                }
                return (true, "");
            }
            finally { CloseClipboard(); }
        }
        return (false, $"剪贴板被其他程序占用（已重试 {retries} 次仍无法打开）");
    }
}

/// <summary>月结对账行（DataGrid 绑定用）。M1~M12 为显示文本：当月（未结束）显示"待统计"，其他月为金额字符串。</summary>
public class FinanceRowItem
{
    public string? Cid { get; set; }
    public string? Name { get; set; }

    /// <summary>每月显示文本（下标 0=1月；当月=未结束显示"待统计"）</summary>
    public string M1 { get; set; } = "";
    public string M2 { get; set; } = "";
    public string M3 { get; set; } = "";
    public string M4 { get; set; } = "";
    public string M5 { get; set; } = "";
    public string M6 { get; set; } = "";
    public string M7 { get; set; } = "";
    public string M8 { get; set; } = "";
    public string M9 { get; set; } = "";
    public string M10 { get; set; } = "";
    public string M11 { get; set; } = "";
    public string M12 { get; set; } = "";
    public string? Note { get; set; }

    /// <summary>查询年份是否为当前年（决定合计是否排除未结束的当月）</summary>
    public bool IsCurrentYear { get; set; }

    /// <summary>每月未做账金额（下标 0=1月，全 12 个月，复制催账用）</summary>
    public decimal[] Months { get; set; } = new decimal[12];

    /// <summary>合计：当前年时排除未结束的当月（"待统计"不计算），历史年 12 个月全算</summary>
    public decimal Total => IsCurrentYear
        ? Months.Take(Math.Max(0, DateTime.Now.Month - 1)).Sum()
        : Months.Sum();

    /// <summary>月份金额数组（下标 0=1月，催账复制用）</summary>
    public decimal[] MonthVals => Months;
}
