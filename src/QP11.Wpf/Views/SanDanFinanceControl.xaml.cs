using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using QP11.Core.Constants;
using QP11.Services;

namespace QP11.Wpf.Views;

/// <summary>散单对账行（DataGrid 绑定用）</summary>
public class SanDanRowItem
{
    public string? Cid { get; set; }
    public string? Name { get; set; }
    /// <summary>未做账金额（2026-01-01 ~ 当天，负数为退货冲减）</summary>
    public decimal Amount { get; set; }
    public string? Note { get; set; }
    /// <summary>最早未结账单据日期（arrear&lt;&gt;0 的最早单据日期；无未结账单据为 null）</summary>
    public DateTime? OldestOpenDate { get; set; }
    /// <summary>超期级别：0 正常 / 1 超1个月（行黄） / 2 超3个月（行红+放大加粗）</summary>
    public int WarnLevel { get; set; }
}

/// <summary>
/// 散单对账页（新版财务管理第三页签）：
/// 无年份概念，数据源固定 2026-01-01 ~ 当天；排版左右两栏并排（客户对半分），每栏三列：客户名称/金额/备注。
/// 金额口径与月结/虹梅对账一致 = bill_sell.arrear（单据挂账字段），负数为退货冲减；
/// 字体颜色规则相同（开票客户名称黄色、负数金额红色）；备注按客户×2026 存 client_finance_note。
/// </summary>
public partial class SanDanFinanceControl : UserControl
{
    /// <summary>散单数据起始年份（备注表 year 字段用它）</summary>
    private const int SanDanStartYear = 2026;

    private readonly MonthlyFinanceService _service;
    /// <summary>查询结果全量列表（筛选下拉在内存中过滤，不重查数据库）</summary>
    private List<SanDanRowItem> _allItems = new();

    public SanDanFinanceControl()
    {
        InitializeComponent();
        _service = App.ServiceProvider.GetRequiredService<MonthlyFinanceService>();
        cboFilter.ItemsSource = new[] { "全部", "DP", "非DP", "开票" };
        cboFilter.SelectedIndex = 0;

        // 页签切换/首次显示时自动查询（做账后切回自动刷新）
        rootGrid.IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue) _ = QueryAsync();
        };
    }

    private async void BtnQuery_Click(object sender, RoutedEventArgs e)
    {
        await QueryAsync();
    }

    private async Task QueryAsync()
    {
        try
        {
            txtStats.Text = "正在查询...";
            var today = DateTime.Today;
            var rows = await _service.GetArrearTotalsAsync(ClientCategory.Loose,
                new DateTime(SanDanStartYear, 1, 1), today.AddDays(1));
            // 金额为 0 的客户不显示
            rows = rows.Where(r => r.Amount != 0).ToList();
            var noteMap = await _service.GetNotesByYearAsync(SanDanStartYear);

            _allItems = rows
                .Select(r =>
                {
                    var item = new SanDanRowItem
                    {
                        Cid = r.Cid,
                        Name = r.Name,
                        Amount = r.Amount,
                        Note = noteMap.TryGetValue(r.Cid ?? "", out var n) ? n : null,
                        OldestOpenDate = r.OldestOpenDate
                    };
                    // 超期级别：最早未结账单据距今 >3 个月红(2)、>1 个月黄(1)
                    if (item.OldestOpenDate.HasValue)
                    {
                        var age = today - item.OldestOpenDate.Value;
                        if (age > TimeSpan.FromDays(90)) item.WarnLevel = 2;
                        else if (age > TimeSpan.FromDays(30)) item.WarnLevel = 1;
                    }
                    return item;
                })
                // 红色(2)和黄色(1)优先排序，同级内最早未结账单据在前；普通行按金额从大到小
                .OrderByDescending(r => r.WarnLevel)
                .ThenByDescending(r => r.WarnLevel == 0 ? r.Amount : 0m)
                .ThenBy(r => r.OldestOpenDate ?? DateTime.MaxValue)
                .ThenBy(r => r.Name, StringComparer.Ordinal)
                .ToList();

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

    /// <summary>按筛选下拉过滤客户：全部 / DP（名称带DP） / 非DP（排除带DP） / 开票（名称带开票），DP 大小写不限；过滤后重新分左右两栏</summary>
    private void ApplyFilter()
    {
        var mode = cboFilter.SelectedItem as string ?? "全部";
        IEnumerable<SanDanRowItem> q = _allItems;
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
        var list = q.ToList();

        // 左右两栏对半分（按拼音序上下拆：左栏前半、右栏后半）
        var half = (list.Count + 1) / 2;
        dgLeft.ItemsSource = list.Take(half).ToList();
        dgRight.ItemsSource = list.Skip(half).ToList();

        txtStats.Text = list.Count == 0
            ? $"没有{ClientCategory.Loose}客户，请先到客户管理给客户设置【{ClientCategory.Loose}】分类"
            : (list.Count == _allItems.Count
                ? $"{ClientCategory.Loose}客户共 {list.Count} 个（{SanDanStartYear}-01-01 ~ {DateTime.Today:MM-dd}）"
                : $"显示 {list.Count}/{_allItems.Count} 个客户（{SanDanStartYear}-01-01 ~ {DateTime.Today:MM-dd}）");
    }

    /// <summary>备注单元格编辑提交后保存（左右两栏共用，客户×2026 一条）</summary>
    private async void Dg_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit) return;
        if (e.Column.Header?.ToString() != "备注") return;
        if (e.Row.Item is not SanDanRowItem item || string.IsNullOrEmpty(item.Cid)) return;

        var newText = (e.EditingElement as System.Windows.Controls.TextBox)?.Text ?? "";
        try
        {
            await _service.SaveNoteAsync(item.Cid!, SanDanStartYear, newText);
            txtStats.Text = $"已保存备注：{item.Name}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存备注失败: {ex.Message}", "错误");
        }
    }

    /// <summary>导出当前散单对账表到 Excel（全量不分栏，导出两栏合并内容）</summary>
    private async void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (_allItems.Count == 0)
        {
            MessageBox.Show("无数据可导出，请先查询", "提示");
            return;
        }

        try
        {
            var dt = new System.Data.DataTable();
            dt.Columns.Add("客户名称");
            dt.Columns.Add("金额");
            dt.Columns.Add("备注");
            foreach (var it in _allItems)
            {
                var row = dt.NewRow();
                row["客户名称"] = it.Name ?? "";
                row["金额"] = it.Amount;
                row["备注"] = it.Note ?? "";
                dt.Rows.Add(row);
            }

            var exportSvc = App.ServiceProvider.GetRequiredService<ExportService>();
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出散单对账表",
                Filter = "Excel 文件 (*.xlsx)|*.xlsx",
                FileName = $"散单对账表_{SanDanStartYear}-{DateTime.Today:yyyyMMdd}.xlsx",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
            };
            if (dlg.ShowDialog() != true) return;
            var (path, error) = await exportSvc.ExportMultiSheetToPathAsync(
                dlg.FileName, (dt, "散单对账", new HashSet<int>()));
            if (error != null) MessageBox.Show(error, "导出失败");
            else MessageBox.Show($"导出成功：{path}", "提示");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导出失败: {ex.Message}", "错误");
        }
    }

    /// <summary>跳转到销售明细对账：活跃客户换成当前筛选后的散单客户（含真实单数/金额），日期当年1月~上月月底</summary>
    private async void BtnGoSellQuery_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var filtered = ApplyFilterList();
            if (filtered.Count == 0)
            {
                MessageBox.Show("当前列表为空（未查询或筛选结果为空）", "提示");
                return;
            }
            txtStats.Text = "正在获取客户...";
            // 散单跳转：日期=当天往前推一年（一年前的今天 ~ 今天）
            var today = DateTime.Today;
            var jumpStart = today.AddYears(-1);
            var stats = await _service.GetClientStatsAsync(
                filtered.Select(f => f.Cid!).ToList(), jumpStart, today.AddDays(1));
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
            main.OpenSellQueryForMonthlyClients(clients, jumpStart, today);
        }
        catch (Exception ex)
        {
            txtStats.Text = "";
            MessageBox.Show($"跳转失败: {ex.Message}", "错误");
        }
    }

    /// <summary>按当前筛选条件返回客户列表</summary>
    private List<SanDanRowItem> ApplyFilterList()
    {
        var mode = cboFilter.SelectedItem as string ?? "全部";
        IEnumerable<SanDanRowItem> q = _allItems;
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
        return q.ToList();
    }
}
