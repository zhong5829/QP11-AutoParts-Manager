using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Data;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using QP11.Core.Entities;
using QP11.Core.Interfaces;
using QP11.Wpf.Helpers;

namespace QP11.Wpf.Views;

/// <summary>
/// 客户管理窗口，提供客户的增删改查功能
/// </summary>
public partial class ClientManagerWindow : Window
{
    private readonly IClientRepository _clientRepo;
    public ObservableCollection<ClientInfor> Clients { get; } = new();

    private List<ClientInfor> _allClients = new();
    private Dictionary<string, string> _clientPyCache = new();
    private System.ComponentModel.ICollectionView? _clientView;
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    public ClientManagerWindow(IClientRepository clientRepo)
    {
        _clientRepo = clientRepo;
        InitializeComponent();
        dgClients.ItemsSource = Clients;
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); FilterClientsCore(); };
        cboCatFilter.ItemsSource = new[] { "全部", "虹梅", "月结", "散单", "未分类" };
        cboCatFilter.SelectedIndex = 0;
        cboCategory.ItemsSource = QP11.Core.Constants.ClientCategory.All;
        LoadClients();

        // 本窗口被 WindowHostControl 移植内容常驻 Tab：切回该 Tab 时根 Grid 重新变为可见，
        // 此时重载数据，保证在开单页等处修改过的客户分类/信息及时显示（窗口实例一直复用，
        // 不重载会一直显示首次加载的旧快照）
        ((System.Windows.Controls.Panel)this.Content).IsVisibleChanged += Root_IsVisibleChanged;
    }

    private void Root_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue) LoadClients();
    }

    /// <summary>
    /// 加载客户列表（全量加载到内存）
    /// </summary>
    private async void LoadClients()
    {
        try
        {
            _allClients = (await _clientRepo.GetAllAsync()).ToList();
            _clientPyCache = _allClients.Where(c => !string.IsNullOrEmpty(c.Name))
                .ToDictionary(c => c.Cid ?? "", c => PinyinHelper.GetPinyinInitials(c.Name!));
            Clients.Clear();
            foreach (var c in _allClients) Clients.Add(c);
            _clientView = new CollectionViewSource { Source = Clients }.View;
            dgClients.ItemsSource = _clientView;
            // 重新加载会新建 CollectionView（Filter 被重置为空），必须按当前下拉选择重新应用分类筛选，
            // 否则下拉显示"虹梅"而列表显示全部
            FilterClientsCore();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"加载客户失败: {ex.Message}", "错误");
        }
    }

    /// <summary>
    /// 搜索框文本变化时防抖过滤
    /// </summary>
    private void TxtSearch_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    /// <summary>
    /// 内存过滤客户列表（按分类、名称、地址、电话分别匹配）
    /// </summary>
    private void FilterClientsCore()
    {
        try
        {
            if (_clientView == null) return;
            var cat = cboCatFilter.SelectedItem as string ?? "全部";
            var name = txtName.Text.Trim();
            var address = txtAddress.Text.Trim();
            var tel = txtTel.Text.Trim();

            if (cat == "全部" && string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(address) && string.IsNullOrWhiteSpace(tel))
            {
                _clientView.Filter = null;
                txtCount.Text = $"共 {Clients.Count} 条记录";
                return;
            }

            var nameLower = name.ToLower();
            _clientView.Filter = obj =>
            {
                if (obj is not ClientInfor c) return false;

                // 分类匹配（"未分类"= level 为空）
                if (cat != "全部")
                {
                    if (cat == "未分类")
                    {
                        if (!string.IsNullOrWhiteSpace(c.Level)) return false;
                    }
                    else if (!string.Equals(c.Level?.Trim(), cat, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
                // 名称匹配（支持拼音首字母）
                if (!string.IsNullOrEmpty(name))
                {
                    bool nameMatch = c.Name?.Contains(name, StringComparison.OrdinalIgnoreCase) == true;
                    if (!nameMatch)
                        nameMatch = _clientPyCache.TryGetValue(c.Cid ?? "", out var py) && py.StartsWith(nameLower, StringComparison.OrdinalIgnoreCase);
                    if (!nameMatch && !string.IsNullOrEmpty(c.NamePy))
                        nameMatch = c.NamePy.StartsWith(nameLower, StringComparison.OrdinalIgnoreCase);
                    if (!nameMatch) return false;
                }
                // 地址匹配
                if (!string.IsNullOrEmpty(address))
                {
                    if (c.Address?.Contains(address, StringComparison.OrdinalIgnoreCase) != true) return false;
                }
                // 电话匹配
                if (!string.IsNullOrEmpty(tel))
                {
                    if ((c.Tel?.Contains(tel, StringComparison.OrdinalIgnoreCase) != true)
                        && (c.Mobile?.Contains(tel) != true)) return false;
                }
                return true;
            };
            txtCount.Text = $"共 {_clientView.Cast<object>().Count()} 条记录";
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "筛选客户失败");
        }
        finally { }
    }

    /// <summary>
    /// 查询按钮点击
    /// </summary>
    private void BtnSearch_Click(object sender, RoutedEventArgs e)
    {
        _searchTimer.Stop();
        FilterClientsCore();
    }

    /// <summary>分类筛选下拉变更（复用防抖计时器）</summary>
    private void CboCatFilter_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    /// <summary>
    /// Shift 框选修复：筛选/刷新后 DataGrid 内部框选锚点会残留失效的旧行，
    /// 此时按住 Shift 点第一个客户，锚点不在视图内导致第一个选不中。
    /// 检测到当前无有效选中时，把本次 Shift 点击降级为普通单击选中（建立新锚点），
    /// 后续 Shift 点击即可正常框选。
    /// </summary>
    private void DgClients_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) == 0) return;
        if (dgClients.SelectedItems.Count > 0) return;

        if (System.Windows.Controls.ItemsControl.ContainerFromElement(dgClients, e.OriginalSource as System.Windows.DependencyObject)
            is System.Windows.Controls.DataGridRow row)
        {
            dgClients.SelectedItem = row.Item;
            dgClients.CurrentCell = new System.Windows.Controls.DataGridCellInfo(row.Item, dgClients.Columns[0]);
            e.Handled = true;
        }
    }

    /// <summary>
    /// 全选当前筛选结果显示的客户（虚拟化下未滚到的行 DataGrid 也会自动纳入选择），
    /// 配合"应用到选中"批量修改分类；Ctrl+A 等效
    /// </summary>
    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
    {
        dgClients.SelectAll();
    }

    /// <summary>
    /// 将选中客户（支持多选）的分类改为下拉框所选分类
    /// </summary>
    private async void BtnApplyCategory_Click(object sender, RoutedEventArgs e)
    {
        var cat = cboCategory.SelectedItem as string;
        if (string.IsNullOrEmpty(cat))
        {
            MessageBox.Show("请先在下拉框选择要应用的分类", "提示");
            return;
        }
        var selected = dgClients.SelectedItems.Cast<ClientInfor>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("请先选中要修改分类的客户（支持 Ctrl/Shift 多选）", "提示");
            return;
        }
        if (MessageBox.Show($"确定将选中的 {selected.Count} 个客户分类全部设为「{cat}」？",
                "确认", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        try
        {
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();
            foreach (var c in selected)
            {
                await db.ExecuteAsync("UPDATE client_infor SET [level]=@Lv WHERE cid=@Cid",
                    new { Lv = cat, Cid = c.Cid! });
                c.Level = cat;
            }
            txtCount.Text = $"已将 {selected.Count} 个客户分类设为「{cat}」";
            // ClientInfor 非 INPC，改完内存值必须 Refresh 才能重绘"分类"列单元格
            dgClients.Items.Refresh();
            // 按新分类重新过滤（如筛选了"虹梅"，改成"月结"的行会立即移出列表）
            FilterClientsCore();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"修改分类失败: {ex.Message}", "错误");
        }
    }

    /// <summary>
    /// 批量粘贴客户名单修改分类（弹窗，按名称精确匹配）
    /// </summary>
    private void BtnBatchPaste_Click(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var dlg = new ClientBatchCategoryWindow(_allClients);
        if (owner != null && owner.IsLoaded) dlg.Owner = owner;
        if (dlg.ShowDialog() == true) LoadClients();
    }

    /// <summary>
    /// 新增客户
    /// </summary>
    private void BtnAdd_Click(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var dlg = new ClientEditWindow();
        if (owner != null && owner.IsLoaded) dlg.Owner = owner;
        if (dlg.ShowDialog() == true) LoadClients();
    }

    /// <summary>
    /// 编辑选中的客户
    /// </summary>
    private void BtnEdit_Click(object sender, RoutedEventArgs e)
    {
        if (dgClients.SelectedItem is not ClientInfor client)
        {
            MessageBox.Show("请选择要编辑的客户", "提示");
            return;
        }
        var owner = Window.GetWindow(this);
        var dlg = new ClientEditWindow(client);
        if (owner != null && owner.IsLoaded) dlg.Owner = owner;
        if (dlg.ShowDialog() == true) LoadClients();
    }

    /// <summary>
    /// 逻辑删除选中的客户
    /// </summary>
    private async void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        if (dgClients.SelectedItem is not ClientInfor client) return;
        if (MessageBox.Show($"确定删除客户 [{client.Name}]?", "确认", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        try
        {
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();
            await db.ExecuteAsync("DELETE FROM client_infor WHERE cid=@Cid", new { Cid = client.Cid! });
            LoadClients();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"删除失败: {ex.Message}", "错误");
        }
    }

    /// <summary>
    /// 双击客户行进入编辑
    /// </summary>
    private void DgClients_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        BtnEdit_Click(sender, e);
    }
}
