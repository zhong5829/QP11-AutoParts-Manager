using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using QP11.Core.Constants;
using QP11.Core.Entities;
using QP11.Core.Models;
using QP11.Core.Interfaces;
using QP11.Services;
using QP11.Wpf.ViewModels;
using QP11.Wpf.Helpers;
using QP11.Wpf.Services.LabelPrint;

namespace QP11.Wpf.Views;

public class SellControlItem : INotifyPropertyChanged
{
    public long? Partid { get; set; }
    public string? PartNo { get; set; }
    public string? PartName { get; set; }
    public string? Cartype { get; set; }
    public string? CarMark { get; set; }
    public string? Place { get; set; }
    public string? Memo { get; set; }

    private decimal _price;
    public decimal Price
    {
        get => _price;
        set { _price = value; OnPropertyChanged(nameof(Price)); OnPropertyChanged(nameof(SubTotal)); }
    }

    private decimal _billPrice;
    public decimal BillPrice
    {
        get => _billPrice;
        set { _billPrice = value; OnPropertyChanged(nameof(BillPrice)); OnPropertyChanged(nameof(SubTotal)); }
    }

    private decimal _amount = 1;
    public decimal Amount
    {
        get => _amount;
        set { _amount = value; OnPropertyChanged(nameof(Amount)); OnPropertyChanged(nameof(SubTotal)); }
    }

    public decimal SubTotal => Math.Round(Price * Amount, 2);

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class BillSellDisplay : INotifyPropertyChanged
{
    private string? _memo;
    public string? Sn { get; set; }
    public DateTime? Datetime { get; set; }
    public string? Client { get; set; }
    public string? Worker { get; set; }
    public decimal? Total { get; set; }
    public decimal? BillTotal { get; set; }
    public int? Flag { get; set; }

    public string? Memo
    {
        get => _memo;
        set { _memo = value; OnPropertyChanged(nameof(Memo)); }
    }

    public string? FlagText => BusinessConstants.GetFlagText(Flag ?? 0);

    /// <summary>打印状态是否纳入跟踪（销售单/退货单跟踪，报损等其他单据不跟踪）</summary>
    public bool IsPrintTracked =>
        Flag == (int)BusinessConstants.BillFlag.Confirmed ||
        Flag == (int)BusinessConstants.BillFlag.Returned;

    private bool _printed;
    /// <summary>是否已打印（仅对 IsPrintTracked 为真的单据有意义）</summary>
    public bool Printed
    {
        get => _printed;
        set
        {
            if (_printed == value) return;
            _printed = value;
            OnPropertyChanged(nameof(Printed));
            OnPropertyChanged(nameof(PrintStatusText));
            OnPropertyChanged(nameof(PrintStatusColor));
        }
    }

    public string PrintStatusText => !IsPrintTracked ? "—" : (Printed ? "已打印" : "未打印");

    public Brush PrintStatusColor =>
        !IsPrintTracked ? Brushes.Gray : (Printed ? Brushes.Green : Brushes.Red);

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class SellControl : UserControl, ITabContent
{
    private readonly SellViewModel _viewModel;
    private readonly ISellRepository _sellRepo;
    private readonly IBuyRepository _buyRepo;
    private readonly IClientRepository _clientRepo;
    private readonly IDbConnectionFactory _dbFactory;
    private readonly IPartRepository _partRepo;
    private List<ClientInfor> _allClients = new();

    private bool _isQueryMode;
    private bool _isReturnMode;
    private bool _hideScrapPlace = true; // 隐藏废品仓（默认勾选）
    private int _lastQueryBoxIndex; // 记录上次聚焦的查询输入框索引
    private BillSell? _selectedBill;

    // 收款方式勾选联动：_suppressPayToggle 防止程序改金额/勾选时触发联动逻辑；
    // _legacyPaymentEditMode 表示编辑历史"部分/分笔付款"单据时，允许直接改各方式金额
    private bool _suppressPayToggle;
    private bool _legacyPaymentEditMode;

    // 双击 Shift 定位到客户输入框：记录上次 Shift 按下时刻，两次间隔 ≤ 500ms 视为双击
    private DateTime _lastShiftPressTime = DateTime.MinValue;
    private const double ShiftDoubleClickIntervalMs = 500;

    public bool HideScrapPlace
    {
        get => _hideScrapPlace;
        set => _hideScrapPlace = value;
    }
    public string TabTitle => "销售开单";
    public bool HasUnsavedChanges => _viewModel.Details.Count > 0;

    public event EventHandler? RequestClose;

    /// <summary>
    /// 由外部页面（销售明细页双击明细行）打开的整单编辑Tab：保存成功后直接关闭本Tab
    /// </summary>
    public bool CloseOnSave { get; set; }

    /// <summary>整单编辑保存成功后触发（仅 CloseOnSave 模式），供打开方刷新数据</summary>
    public event EventHandler? EditSaved;

    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };

    public SellControl(SellViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _sellRepo = App.ServiceProvider.GetRequiredService<ISellRepository>();
        _buyRepo = App.ServiceProvider.GetRequiredService<IBuyRepository>();
        _clientRepo = App.ServiceProvider.GetRequiredService<IClientRepository>();
        _dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
        _partRepo = App.ServiceProvider.GetRequiredService<IPartRepository>();
        _queryTextBoxes = new[] { txtPartNo, txtPartName, txtCartype, txtClass };
        dgDetails.ItemsSource = _viewModel.Details;
        dtBillDate.SelectedDate = DateTime.Now;
        dtQStart.SelectedDate = DateTime.Today;
        dtQEnd.SelectedDate = DateTime.Today;
        Loaded += SellControl_Loaded;
        IsVisibleChanged += SellControl_IsVisibleChanged;
        _searchTimer.Tick += (s, e) => { _searchTimer.Stop(); _ = LoadPartList(); };
        PreviewKeyDown += SellControl_PreviewKeyDown;
        cboClient.ClientSelected += CboClient_ClientSelected; // 客户未分类提醒
        LoadDropdowns();
    }

    /// <summary>
    /// 选中客户后检测分类（复用 level 字段存虹梅/月结/散单）：
    /// 未分类时提醒设置，可一键弹出快捷分类小窗，取消则继续开单不阻断
    /// </summary>
    private void CboClient_ClientSelected(object? sender, EventArgs e)
    {
        if (sender is not Controls.ClientSearchBox box || box.SelectedClient is not { } client) return;
        if (!string.IsNullOrWhiteSpace(client.Level)) return;
        if (MessageBox.Show($"客户「{client.Name}」未设置客户分类（虹梅/月结/散单）。\n\n是否现在设置？（分类用于后续财务对账）",
                "客户分类提醒", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        var dlg = new ClientCategoryEditWindow(client) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
            client.Level = dlg.SelectedCategory; // 同步开单页客户缓存，本次会话不再重复提醒
    }

    private void SellControl_Loaded(object sender, RoutedEventArgs e)
    {
        // 开单模式：配件列表后台加载，不阻塞窗口显示；查询模式：查单据列表
        if (_isQueryMode)
            BtnSearchBills_Click(this, new RoutedEventArgs());
        else
            _ = LoadPartList();

        txtPartName.Focus();
        txtPartName.SelectAll();
    }

    private void SellControl_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            BtnSearchBills_Click(this, new RoutedEventArgs());
        }
    }

    /// <summary>从VIN查询窗口添加配件明细</summary>
    public void AddDetailFromVin(long partId, string partNo, string partName, decimal price, decimal billPrice, decimal amount, string? carMark, string? cartype, string? memo)
    {
        _viewModel.Details.Add(new SellControlItem
        {
            Partid = partId,
            PartNo = partNo,
            PartName = partName,
            Price = price,
            BillPrice = billPrice,
            Amount = amount,
            CarMark = carMark,
            Cartype = cartype,
            Memo = memo
        });
    }

    /// <summary>获取当前客户名称（供VIN窗口使用）</summary>
    public string? GetCurrentClientName()
    {
        return cboClient.SearchText;
    }

    private async void LoadDropdowns()
    {
        try
        {
            // 2个查询并行执行，而非串行等待
            var clientsTask = _viewModel.LoadClientsAsync();
            var usersTask = _viewModel.LoadUsersAsync();

            await Task.WhenAll(clientsTask, usersTask);

            var clients = await clientsTask;
            _allClients = clients;
            cboClient.SetClients(_allClients);
            txtQClient.SetClients(_allClients);

            var users = await usersTask;
            cboWorker.ItemsSource = users;
            cboWorker.DisplayMemberPath = "Name";
            cboWorker.SelectedValuePath = "Username";

            var currentUsername = App.CurrentUser?.Username;
            if (!string.IsNullOrEmpty(currentUsername))
            {
                var currentUser = users.FirstOrDefault(u => u.Username == currentUsername);
                if (currentUser != null)
                    cboWorker.SelectedItem = currentUser;
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "LoadDropdowns 失败");
        }
    }




    private async Task LoadPartList()
    {
        try
        {
            var partNo = string.IsNullOrWhiteSpace(txtPartNo.Text) ? null : txtPartNo.Text;
            var partName = string.IsNullOrWhiteSpace(txtPartName.Text) ? null : txtPartName.Text.Trim();
            var cartype = string.IsNullOrWhiteSpace(txtCartype.Text) ? null : txtCartype.Text.Trim();
            var className = string.IsNullOrWhiteSpace(txtClass.Text) ? null : txtClass.Text.Trim();
            var queryMode = cmbQueryMode.SelectedIndex;

            var data = await _viewModel.LoadPartListAsync(partNo, partName, cartype, className, queryMode, _hideScrapPlace);
            dgParts.ItemsSource = data;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "加载配件列表失败");
        }
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T result) return result;
            var descendant = FindVisualChild<T>(child);
            if (descendant != null) return descendant;
        }
        return null;
    }

    /// <summary>双击 Shift 定位到客户输入框（开单模式 cboClient，查询模式 txtQClient）</summary>
    private void SellControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.LeftShift && e.Key != Key.RightShift) return;
        if (e.IsRepeat) return; // 长按自动重复不算双击

        var now = DateTime.Now;
        bool isDoubleClick = (now - _lastShiftPressTime).TotalMilliseconds <= ShiftDoubleClickIntervalMs;
        _lastShiftPressTime = now;
        if (!isDoubleClick) return;

        e.Handled = true;
        if (_isQueryMode)
            txtQClient.FocusInput();
        else
            cboClient.FocusInput();
    }

    private void TxtPartQuery_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private readonly TextBox[] _queryTextBoxes;

    private void QueryTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox current) return;

        int index = Array.IndexOf(_queryTextBoxes, current);
        if (index < 0) return;

        if (e.Key == Key.Right)
        {
            e.Handled = true;
            int next = (index + 1) % 4;
            _queryTextBoxes[next].Focus();
            _queryTextBoxes[next].SelectAll();
        }
        else if (e.Key == Key.Left)
        {
            e.Handled = true;
            int prev = (index - 1 + 4) % 4;
            _queryTextBoxes[prev].Focus();
            _queryTextBoxes[prev].SelectAll();
        }
        else if (e.Key == Key.Down && dgParts.Items.Count > 0)
        {
            e.Handled = true;
            dgParts.SelectedIndex = 0;
            dgParts.ScrollIntoView(dgParts.Items[0]);
            dgParts.CurrentCell = new DataGridCellInfo(dgParts.Items[0], dgParts.Columns[0]);
            Dispatcher.BeginInvoke(() =>
            {
                dgParts.Focus();
                var row = (DataGridRow)dgParts.ItemContainerGenerator.ContainerFromIndex(0);
                if (row != null)
                {
                    var cell = FindVisualChild<DataGridCell>(row);
                    cell?.Focus();
                }
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    /// <summary>查询输入框获得焦点时全选文字，并记录索引</summary>
    private void QueryTextBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb)
        {
            int idx = Array.IndexOf(_queryTextBoxes, tb);
            if (idx >= 0) _lastQueryBoxIndex = idx;
            Dispatcher.BeginInvoke(() => tb.SelectAll(), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            var title = btn.Content?.ToString() ?? tag;
            var mainWin = Window.GetWindow(this) as MainWindow;
            mainWin?.OpenFunctionTab(tag, title);
        }
    }

    private void NavCalc_Click(object sender, RoutedEventArgs e)
    {
        System.Diagnostics.Process.Start("calc.exe");
    }

    private void NavNotepad_Click(object sender, RoutedEventArgs e)
    {
        // 打开备忘录功能页（数据存数据库，按操作员隔离）
        (Window.GetWindow(this) as MainWindow)?.OpenFunctionTab("memo", "备忘录");
    }

    private void DgParts_MouseDoubleClick(object sender, MouseButtonEventArgs? e)
    {
        if (dgParts.SelectedItem == null) return;
        try
        {
            if (dgParts.SelectedItem is not PartStockDisplay row) return;
            long partid = row.PartId;
            string partno = row.PartNo ?? "";
            string name = row.Name ?? "";
            string cartype = row.CarType ?? "";
            decimal lsprice = row.LsPrice ?? 0m;
            decimal pfprice = row.PfPrice ?? 0m;
            int stockAmount = row.Amount == null ? 0 : (int)row.Amount.Value;

            // 库存为0时，打开只读模式查看销售/进货历史
            if (stockAmount <= 0)
            {
                var historyDlg = new SellEditDialog(partid, partno, name, lsprice, pfprice, stockAmount, _sellRepo, _buyRepo, _clientRepo, _dbFactory, cboClient.SearchText, cartype, readOnly: true);
                historyDlg.Owner = Window.GetWindow(this);
                historyDlg.ShowDialog();
                return;
            }

            // BUG2: 废品仓配件需二次确认
            if (!string.IsNullOrEmpty(row.Place) && row.Place.Trim() == "废品仓")
            {
                var confirm = MessageBox.Show(
                    $"配件 [{partno} {name}] 为废品仓库存，是否确定出售？",
                    "废品仓提示", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;
            }

            // 先检查该配件是否已在明细中，避免重复添加导致超开库存
            var existing = _viewModel.Details.FirstOrDefault(d => d.Partid == partid);
            if (existing != null)
            {
                var confirm = MessageBox.Show(
                    $"配件 [{partno} {name}] 已在明细中，是否修改？",
                    "提示", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (confirm == MessageBoxResult.Yes)
                {
                    // 弹出编辑窗口，用新数据替换原明细
                    var editDlg = new SellEditDialog(partid, partno, name, lsprice, pfprice, stockAmount, _sellRepo, _buyRepo, _clientRepo, _dbFactory, cboClient.SearchText, cartype);
                    editDlg.Owner = Window.GetWindow(this);
                    if (editDlg.ShowDialog() == true && editDlg.IsConfirmed)
                    {
                        existing.Price = editDlg.Price;
                        existing.BillPrice = editDlg.BillPrice;
                        existing.Amount = editDlg.Amount;
                        existing.CarMark = editDlg.CarMark;
                        existing.Cartype = editDlg.Cartype;
                        existing.Memo = editDlg.Memo ?? "";
                        UpdateTotals();
                    }
                }
                return; // 无论选择是/否都不再走新增逻辑
            }

            // 不存在则正常弹出编辑窗口新增
            var dlg = new SellEditDialog(partid, partno, name, lsprice, pfprice, stockAmount, _sellRepo, _buyRepo, _clientRepo, _dbFactory, cboClient.SearchText, cartype);
            dlg.Owner = Window.GetWindow(this);
            if (dlg.ShowDialog() == true && dlg.IsConfirmed)
            {
                _viewModel.Details.Add(new SellControlItem
                {
                    Partid = partid,
                    PartNo = partno,
                    PartName = name,
                    Price = dlg.Price,
                    BillPrice = dlg.BillPrice,
                    Amount = dlg.Amount,
                    CarMark = dlg.CarMark,
                    Cartype = dlg.Cartype,
                    Place = row.Place,
                    Memo = dlg.Memo ?? ""
                });

                UpdateTotals();
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "添加配件到明细失败");
        }
    }

    private void MiHideScrap_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi)
            _hideScrapPlace = mi.IsChecked;
        _ = LoadPartList();
    }

    /// <summary>右键点击行时先选中该行，保证右键菜单作用于目标配件</summary>
    private void DgParts_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var dg = (DataGrid)sender;
        if (ItemsControl.ContainerFromElement(dg, (DependencyObject)e.OriginalSource) is DataGridRow row)
        {
            row.IsSelected = true;
            dg.SelectedItem = row.Item;
        }
    }

    /// <summary>
    /// 右键菜单：把选中配件的库存改为指定数量。
    /// 差异写入 stock_adjust_log，只合并显示在各"进货历史"中（供应商=库存修改），不生成采购单。
    /// </summary>
    private async void MiModifyStock_Click(object sender, RoutedEventArgs e)
    {
        if (dgParts.SelectedItem is not PartStockDisplay row)
        {
            MessageBox.Show("请先在配件列表中选择一行配件", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new StockModifyWindow(row) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var service = App.ServiceProvider.GetRequiredService<StockAdjustService>();
            var result = await service.AdjustAsync(row.PartId, dlg.NewAmount, App.CurrentUser?.Username);

            MessageBox.Show($"库存已修改：{result.Before} → {result.After}（差异 {result.Delta:+#;-#;0} 已写入进货历史）",
                "提示", MessageBoxButton.OK, MessageBoxImage.Information);

            // 刷新库存列并保持选中同一配件
            await LoadPartList();
            if (dgParts.ItemsSource is IEnumerable<PartStockDisplay> list)
            {
                var match = list.FirstOrDefault(p => p.PartId == row.PartId);
                if (match != null)
                {
                    dgParts.SelectedItem = match;
                    dgParts.ScrollIntoView(match);
                }
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "修改库存失败 PartId={PartId}", row.PartId);
            MessageBox.Show($"修改库存失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>右键菜单：修改选中配件的档案属性，保存后立即刷新配件列表</summary>
    private async void MiEditPart_Click(object sender, RoutedEventArgs e)
    {
        if (dgParts.SelectedItem is not PartStockDisplay row)
        {
            MessageBox.Show("请先在配件列表中选择一行配件", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var part = await _partRepo.GetByIdAsync(row.PartId);
            if (part == null)
            {
                MessageBox.Show("配件档案不存在", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var dlg = new PartEditWindow(part) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() != true) return;

            // 保存成功：重新加载列表反映最新属性，并尽量保持选中同一配件
            await LoadPartList();
            if (dgParts.ItemsSource is IEnumerable<PartStockDisplay> list)
            {
                var match = list.FirstOrDefault(p => p.PartId == row.PartId);
                if (match != null)
                {
                    dgParts.SelectedItem = match;
                    dgParts.ScrollIntoView(match);
                }
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "修改配件属性失败");
            MessageBox.Show($"修改配件属性失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DgParts_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && dgParts.SelectedItem != null)
        {
            e.Handled = true;
            DgParts_MouseDoubleClick(sender, null);
        }
        else if (e.Key == Key.F4 && dgParts.SelectedItem != null)
        {
            e.Handled = true;
            DgParts_MouseDoubleClick(sender, null);
        }
        else if (e.Key == Key.Right && dgParts.SelectedItem != null)
        {
            // 右键跳到下一个查询输入框
            e.Handled = true;
            _lastQueryBoxIndex = (_lastQueryBoxIndex + 1) % _queryTextBoxes.Length;
            _queryTextBoxes[_lastQueryBoxIndex].Focus();
            _queryTextBoxes[_lastQueryBoxIndex].SelectAll();
        }
        else if (e.Key == Key.Left && dgParts.SelectedItem != null)
        {
            // 左键跳到上一个查询输入框
            e.Handled = true;
            _lastQueryBoxIndex = (_lastQueryBoxIndex - 1 + _queryTextBoxes.Length) % _queryTextBoxes.Length;
            _queryTextBoxes[_lastQueryBoxIndex].Focus();
            _queryTextBoxes[_lastQueryBoxIndex].SelectAll();
        }
    }

    private async void DgParts_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (dgParts.SelectedItem == null) return;
        if (dgParts.SelectedItem is not PartStockDisplay row) return;

        try
        {
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();
            var picture = await db.QueryFirstOrDefaultAsync<byte[]>(
                "SELECT picture FROM part_data WHERE partid=@PartId",
                new { PartId = row.PartId });
            if (picture != null && picture.Length > 0)
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.StreamSource = new MemoryStream(picture);
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.EndInit();
                bitmap.Freeze();
                imgPart.Source = bitmap;
            }
            else
            {
                imgPart.Source = null;
            }
        }
        catch { imgPart.Source = null; }
    }

    private void ImgPart_Click(object sender, MouseButtonEventArgs e)
    {
        if (imgPart.Source == null) return;
        OpenImagePreview();
    }

    private void ImgPart_Preview_Click(object sender, RoutedEventArgs e)
    {
        if (imgPart.Source == null) return;
        OpenImagePreview();
    }

    private void OpenImagePreview()
    {
        if (imgPart.Source is not BitmapSource source) return;

        var dlg = new Window
        {
            Title = "配件图片预览",
            Width = Math.Min(source.PixelWidth + 40, SystemParameters.PrimaryScreenWidth - 80),
            Height = Math.Min(source.PixelHeight + 60, SystemParameters.PrimaryScreenHeight - 80),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.CanResizeWithGrip,
            Background = SystemColors.ControlBrush
        };

        var toolbar = new ToolBar();
        var btnCopy = new Button { Content = "复制图片", Width = 80, Height = 26 };
        btnCopy.Click += (_, _) => CopyPartImageToClipboard();
        var btnClose = new Button { Content = "关闭", Width = 55, Height = 24, Margin = new Thickness(8, 0, 0, 0) };
        btnClose.Click += (_, _) => dlg.Close();
        toolbar.Items.Add(btnCopy);
        toolbar.Items.Add(btnClose);

        var imgView = new Image { Source = source, Stretch = Stretch.Uniform };

        var sp = new StackPanel();
        sp.Children.Add(toolbar);
        sp.Children.Add(imgView);
        dlg.Content = sp;

        dlg.ShowDialog();
    }

    private void ImgPart_Copy_Click(object sender, RoutedEventArgs e)
    {
        CopyPartImageToClipboard();
    }

    private void CopyPartImageToClipboard()
    {
        if (imgPart.Source is not BitmapSource source)
        {
            MessageBox.Show("没有可复制的图片", "提示");
            return;
        }
        try
        {
            // 将 BitmapSource 编码为 PNG 流后写入剪贴板
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            ms.Position = 0;

            Clipboard.Clear();
            var dataObj = new DataObject();
            dataObj.SetData("PNG", ms);
            dataObj.SetImage(source);
            Clipboard.SetDataObject(dataObj, true);

            MessageBox.Show("已复制到剪贴板", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"复制失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UpdateTotals()
    {
        if (!IsLoaded) return;

        var total = _viewModel.Details.Sum(d => d.Price * d.Amount);
        txtTotal.Text = total.ToString("N2");

        var discountRate = decimal.TryParse(txtDiscountRate.Text, out var dr) ? dr : 0m;
        var billTotal = discountRate > 0 ? Math.Round(total * discountRate, 2) : total;
        txtBillTotal.Text = billTotal.ToString("N2");

        txtSumTotal.Text = total.ToString("N2");
        txtSumBillTotal.Text = billTotal.ToString("N2");
        txtSumAmount.Text = _viewModel.Details.Sum(d => d.Amount).ToString();

        SyncCheckedPayAmount();
        UpdateArrear();
    }

    private void UpdateArrear()
    {
        if (!IsLoaded) return;

        var billTotal = decimal.TryParse(txtBillTotal.Text, out var bt) ? bt : 0;
        var cash = decimal.TryParse(txtCash.Text, out var c) ? c : 0;
        var checks = decimal.TryParse(txtChecks.Text, out var ck) ? ck : 0;
        var zhifubao = decimal.TryParse(txtZhifubao.Text, out var z) ? z : 0;
        var weixin = decimal.TryParse(txtWeixin.Text, out var w) ? w : 0;
        var paid = cash + checks + zhifubao + weixin;
        txtArrear.Text = Math.Max(0, billTotal - paid).ToString("N2");
    }

    private void TxtDiscountRate_TextChanged(object sender, TextChangedEventArgs e) => UpdateTotals();

    private void Payment_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateChecknoEnabled();
        UpdateArrear();
    }

    /// <summary>收款方式勾选框（单选互斥）：勾选即该方式收开票全额 → 欠款0（结算后全额做账）；取消勾选 → 全额挂账</summary>
    private void PayMethod_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressPayToggle || !IsLoaded || sender is not CheckBox chk) return;

        var pairing = new (CheckBox Check, TextBox Amount)[]
        {
            (chkCash, txtCash), (chkChecks, txtChecks), (chkZhifubao, txtZhifubao), (chkWeixin, txtWeixin)
        };

        // 一旦按勾选口径收款，退出历史分笔付款的金额可编辑状态
        SetLegacyPaymentEdit(false);

        var billTotal = decimal.TryParse(txtBillTotal.Text, out var bt) ? bt : 0m;
        _suppressPayToggle = true;
        try
        {
            foreach (var (other, amount) in pairing)
            {
                if (other == chk) continue;
                other.IsChecked = false;
                amount.Text = "0";
            }
        }
        finally
        {
            _suppressPayToggle = false;
        }

        var amountBox = pairing.First(p => p.Check == chk).Amount;
        amountBox.Text = chk.IsChecked == true ? billTotal.ToString("N2") : "0";

        UpdateChecknoEnabled();
        UpdateArrear();
    }

    /// <summary>明细/折扣变化后，把已勾选收款方式的只读金额同步为最新开票总额，保持"全额做账"</summary>
    private void SyncCheckedPayAmount()
    {
        if (_legacyPaymentEditMode || _suppressPayToggle) return;

        var billTotal = decimal.TryParse(txtBillTotal.Text, out var bt) ? bt : 0m;
        var target = chkCash.IsChecked == true ? txtCash
            : chkChecks.IsChecked == true ? txtChecks
            : chkZhifubao.IsChecked == true ? txtZhifubao
            : chkWeixin.IsChecked == true ? txtWeixin
            : null;
        if (target == null) return;

        var text = billTotal.ToString("N2");
        if (target.Text != text) target.Text = text;
    }

    /// <summary>历史单据存在部分/分笔付款时，切换到金额可编辑模式（默认勾选口径金额只读）</summary>
    private void SetLegacyPaymentEdit(bool enabled)
    {
        if (_legacyPaymentEditMode == enabled) return;

        _legacyPaymentEditMode = enabled;
        foreach (var box in new[] { txtCash, txtChecks, txtZhifubao, txtWeixin })
        {
            box.IsReadOnly = !enabled;
            box.Background = enabled ? Brushes.White : Brushes.LightGray;
        }
        txtPayHint.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>支票号仅勾选"支票"（或历史分笔付款含支票金额）时可填</summary>
    private void UpdateChecknoEnabled()
    {
        var enabled = _legacyPaymentEditMode
            ? decimal.TryParse(txtChecks.Text, out var ck) && ck > 0.01m
            : chkChecks.IsChecked == true;
        txtCheckno.IsEnabled = enabled;
        if (!enabled) txtCheckno.Text = "";
    }

    /// <summary>编辑历史单据时还原收款状态：单一方式全额=勾选；部分/分笔=金额可编辑；未收款=全额挂账</summary>
    private void ApplyPaymentsToUi(BillSell bill)
    {
        var methods = new (CheckBox Check, TextBox Amount, decimal Value)[]
        {
            (chkCash, txtCash, bill.Cash ?? 0m),
            (chkChecks, txtChecks, bill.Checks ?? 0m),
            (chkZhifubao, txtZhifubao, bill.Zhifubao ?? 0m),
            (chkWeixin, txtWeixin, bill.Weixin ?? 0m)
        };
        var paid = methods.Sum(m => m.Value);
        var billTotal = decimal.TryParse(txtBillTotal.Text, out var bt) ? bt : 0m;

        _suppressPayToggle = true;
        try
        {
            foreach (var m in methods)
            {
                m.Check.IsChecked = false;
                m.Amount.Text = m.Value.ToString("N2");
            }

            var used = methods.Where(m => m.Value > 0.01m).ToList();
            // 单一方式且已收合计=开票总额 → 视为"勾选全额做账"
            var isSingleFull = used.Count == 1 && Math.Abs(paid - billTotal) < 0.01m;
            if (isSingleFull)
            {
                used[0].Check.IsChecked = true;
                used[0].Amount.Text = billTotal.ToString("N2");
            }
            // 部分付款/分笔付款 → 保留原金额并允许直接修改（不丢历史数据）
            SetLegacyPaymentEdit(!isSingleFull && paid > 0.01m);
        }
        finally
        {
            _suppressPayToggle = false;
        }

        UpdateChecknoEnabled();
        UpdateArrear();
    }

    private void BtnSwitchMode_Click(object sender, RoutedEventArgs e) => ToggleMode();

    private async void BtnMultiCodeQuery_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new MultiCodeQueryDialog
        {
            Owner = Window.GetWindow(this)
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var data = await _viewModel.LoadPartListByCodesAsync(dlg.Codes, _hideScrapPlace);
            dgParts.ItemsSource = data;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "多条件查询失败");
            MessageBox.Show($"多条件查询失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ToggleMode()
    {
        _isQueryMode = !_isQueryMode;
        if (_isQueryMode)
        {
            panelOrderMode.Visibility = Visibility.Collapsed;
            panelQueryMode.Visibility = Visibility.Visible;
            BtnSearchBills_Click(this, new RoutedEventArgs());
        }
        else
        {
            panelOrderMode.Visibility = Visibility.Visible;
            panelQueryMode.Visibility = Visibility.Collapsed;
            // 切回开单模式时重置表单
            ClearBill();
            // 保留配件列表的查询结果：不再自动刷新，
            // 否则 F3 往返会按空条件重新查询，覆盖之前的多条件查询等结果
        }
    }

    public async void LoadBillForEdit(string sn)
    {
        try
        {
            var bill = await _viewModel.LoadBillForEditAsync(sn);
            if (bill == null)
            {
                MessageBox.Show($"单据 {sn} 不存在", "错误");
                return;
            }

            txtBillNo.Text = bill.Sn;
            dtBillDate.SelectedDate = bill.Datetime;

            // 通过客户ID查找客户名称
            if (!string.IsNullOrEmpty(bill.Client))
            {
                var client = _allClients.FirstOrDefault(c => c.Cid == bill.Client);
                cboClient.SetClient(client);
            }
            else
            {
                cboClient.ClearSelection();
            }

            // 业务员：按workid查名字显示
            if (!string.IsNullOrEmpty(bill.Worker))
            {
                try
                {
                    var wName = await _viewModel.GetWorkerNameAsync(bill.Worker);
                    if (!string.IsNullOrEmpty(wName))
                    {
                        var match = cboWorker.Items.Cast<UserInfor>()
                            .FirstOrDefault(u => u.Name == wName);
                        if (match != null)
                            cboWorker.SelectedItem = match;
                        else
                            cboWorker.Text = wName;
                    }
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "匹配业务员失败");
                }
            }
            txtCheckno.Text = bill.Checkno ?? "";
            var dbRate = bill.DiscountRate ?? 0m;
            txtDiscountRate.Text = (dbRate == 0m || dbRate >= 1m) ? "0" : dbRate.ToString();
            txtMemo.Text = bill.Memo ?? "";

            var details = await _viewModel.LoadDetailsAsync(sn);
            _viewModel.Details.Clear();
            foreach (var d in details)
            {
                _viewModel.Details.Add(new SellControlItem
                {
                    Partid = d.Partid,
                    PartNo = d.Partno,
                    PartName = d.Name,
                    Cartype = d.Cartype,
                    CarMark = d.CarMark,
                    Place = d.Place,
                    Price = d.Price ?? 0,
                    BillPrice = d.BillPrice ?? 0,
                    Amount = d.Amount ?? 0,
                    Memo = d.Memo
                });
            }
            UpdateTotals();
            // 按历史收款金额还原勾选/挂账状态（部分/分笔付款单据保留金额可编辑）
            ApplyPaymentsToUi(bill);
            // ClearBill() 已在 ToggleMode 中执行过，需重新设置编辑标志
            _viewModel.IsEditMode = true;
            _viewModel.EditSn = sn;

            if (_isQueryMode) ToggleMode();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"加载单据失败: {ex.Message}", "错误");
        }
    }

    #region 查询模式

    /// <summary>查询模式明细区：打印选中明细行的商品标签（替代原打印预览文档中的标签打印按钮）</summary>
    private void BtnQueryLabelPrint_Click(object sender, RoutedEventArgs e)
    {
        if (dgQueryDetails.SelectedItem is not DetailSell d || string.IsNullOrWhiteSpace(d.Partno))
        {
            MessageBox.Show("请先在下方明细中选择一行配件", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var dlg = new LabelPrintDialog(new LabelPrintItem
        {
            PartNo = d.Partno,
            Name = d.Name ?? "",
            CarType = d.Cartype ?? ""
        });
        if (Application.Current.MainWindow is { IsVisible: true } mainWin)
            dlg.Owner = mainWin;
        dlg.ShowDialog();
    }

    private async void BtnSearchBills_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // DatePicker 手动输入日期时 SelectedDate 不会自动同步，需优先从 Text 解析
            var qStart = dtQStart.SelectedDate;
            if (DateTime.TryParse(dtQStart.Text, out var ps)) qStart = ps;
            var qEnd = dtQEnd.SelectedDate;
            if (DateTime.TryParse(dtQEnd.Text, out var pe)) qEnd = pe;

            if (!TryParseBillSnQuery(txtQBillSn.Text, out var snExact, out var snFrom, out var snTo, out var snError))
            {
                MessageBox.Show(snError, "单号格式不正确", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var display = await _viewModel.SearchBillsAsync(qStart, qEnd, txtQClient.SearchText, snExact, snFrom, snTo);
            dgBills.ItemsSource = display;
            await ApplyPrintStatusAsync(display);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"查询失败: {ex.Message}", "错误");
        }
    }

    /// <summary>
    /// 解析查询条单号输入：留空不过滤；单个单号精确匹配；A-B 为闭区间范围（两端都包含）。
    /// 数字单号补足 8 位前导零，与 SerialNumberService 生成 bill_sell.sn 的存储口径一致。
    /// </summary>
    private static bool TryParseBillSnQuery(string? input, out string? exact, out string? from, out string? to, out string? error)
    {
        exact = null;
        from = null;
        to = null;
        error = null;

        var text = input?.Trim();
        if (string.IsNullOrEmpty(text)) return true;

        var dashIndex = text.IndexOf('-');
        if (dashIndex > 0)
        {
            if (text.IndexOf('-', dashIndex + 1) >= 0)
            {
                error = "单号范围只能包含一个“-”，请使用 起始单号-结束单号，例如 00308349-00308351。";
                return false;
            }

            var start = NormalizeBillSn(text[..dashIndex].Trim());
            var end = NormalizeBillSn(text[(dashIndex + 1)..].Trim());
            if (start.Length == 0 || end.Length == 0)
            {
                error = "单号范围两端不能为空，请使用 起始单号-结束单号，例如 00308349-00308351。";
                return false;
            }
            if (start.Any(char.IsWhiteSpace) || end.Any(char.IsWhiteSpace))
            {
                error = "单号不能包含空格，请检查输入。";
                return false;
            }
            if (string.CompareOrdinal(start, end) > 0)
            {
                error = "起始单号不能大于结束单号，请检查输入。";
                return false;
            }

            from = start;
            to = end;
            return true;
        }

        if (dashIndex == 0)
        {
            error = "单号范围缺少起始单号，请使用 起始单号-结束单号，例如 00308349-00308351。";
            return false;
        }

        exact = NormalizeBillSn(text);
        if (exact.Any(char.IsWhiteSpace))
        {
            exact = null;
            error = "单号不能包含空格，请检查输入。";
            return false;
        }
        return true;
    }

    /// <summary>数字单号不足 8 位时补足前导零；非数字单号（如历史 MIS 单号）保持原样。</summary>
    private static string NormalizeBillSn(string sn) =>
        sn.Length < 8 && sn.All(c => c is >= '0' and <= '9') ? sn.PadLeft(8, '0') : sn;


    /// <summary>填充单据的打印状态（仅销售单/退货单参与跟踪）</summary>
    private static async Task ApplyPrintStatusAsync(IEnumerable<BillSellDisplay> bills)
    {
        try
        {
            var tracked = bills.Where(b => b.IsPrintTracked && !string.IsNullOrEmpty(b.Sn)).ToList();
            if (tracked.Count == 0) return;

            var printLogService = App.ServiceProvider.GetRequiredService<PrintLogService>();
            var printed = await printLogService.GetPrintedSnsAsync(tracked.Select(b => b.Sn!));
            foreach (var b in tracked)
                b.Printed = printed.Contains(b.Sn!);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "查询单据打印状态失败");
        }
    }

    /// <summary>右键点击行时先选中该行，保证右键菜单作用于目标单据</summary>
    private void DgBills_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var dg = (DataGrid)sender;
        if (ItemsControl.ContainerFromElement(dg, (DependencyObject)e.OriginalSource) is DataGridRow row)
        {
            row.IsSelected = true;
            dg.SelectedItem = row.Item;
        }
    }

    /// <summary>人工标记为已打印（应对补打、漏打等自动标记无法覆盖的情况）</summary>
    private async void MarkPrinted_Click(object sender, RoutedEventArgs e)
    {
        if (dgBills.SelectedItem is not BillSellDisplay row || string.IsNullOrEmpty(row.Sn)) return;
        if (!row.IsPrintTracked)
        {
            MessageBox.Show("仅销售单/退货单跟踪打印状态", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var billType = row.Flag == (int)BusinessConstants.BillFlag.Returned
            ? PrintLogService.BillTypeReturn : PrintLogService.BillTypeSell;
        try
        {
            var printLogService = App.ServiceProvider.GetRequiredService<PrintLogService>();
            await printLogService.MarkPrintedAsync(billType, row.Sn, App.CurrentUser?.Username);
            row.Printed = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"标记失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>取消打印标记，使该单据重新计入未打印</summary>
    private async void UnmarkPrinted_Click(object sender, RoutedEventArgs e)
    {
        if (dgBills.SelectedItem is not BillSellDisplay row || string.IsNullOrEmpty(row.Sn)) return;
        if (!row.IsPrintTracked)
        {
            MessageBox.Show("仅销售单/退货单跟踪打印状态", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var printLogService = App.ServiceProvider.GetRequiredService<PrintLogService>();
            await printLogService.UnmarkPrintedAsync(row.Sn);
            row.Printed = false;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"取消标记失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DgBills_LoadingRow(object sender, DataGridRowEventArgs e)
    {
        try
        {
            if (e.Row.Item is BillSellDisplay row)
            {
                int flag = row.Flag ?? 0;
                if (flag == 2)
                {
                    e.Row.Foreground = Brushes.Red;
                    e.Row.Background = new SolidColorBrush(Color.FromArgb(30, 255, 200, 200));
                }
                else
                {
                    e.Row.Foreground = Brushes.Black;
                    e.Row.Background = null;
                }
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "DgBills_LoadingRow 失败");
        }
    }

    private async void DgBills_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (dgBills.SelectedItem == null) return;
        try
        {
            if (dgBills.SelectedItem is not BillSellDisplay row) return;
            string sn = row.Sn ?? "";
            if (string.IsNullOrEmpty(sn)) return;

            _selectedBill = await _viewModel.LoadBillForEditAsync(sn);
            if (_selectedBill == null) return;

            txtQBillNo.Text = _selectedBill.Sn;
            txtQDate.Text = _selectedBill.Datetime?.ToString("yyyy-MM-dd") ?? "";

            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db2 = await dbFactory.CreateAsync();
            var clientName = await db2.QueryFirstOrDefaultAsync<string>(
                "SELECT name FROM client_infor WHERE cid=@Cid", new { Cid = _selectedBill.Client });
            txtQClientName.Text = clientName ?? _selectedBill.Client ?? "";

            var workerName = await _viewModel.GetWorkerNameAsync(_selectedBill.Worker ?? "");
            txtQWorkerName.Text = workerName ?? _selectedBill.Worker ?? "";
            txtQStatus.Text = BusinessConstants.GetFlagText(_selectedBill.Flag ?? 0);

            var details = await _viewModel.LoadDetailsAsync(sn);
            dgQueryDetails.ItemsSource = details;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "DgBills_SelectionChanged 失败");
        }
    }

    private async void DgBills_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.Column.Header?.ToString() != "备注") return;
        if (e.EditAction == DataGridEditAction.Cancel) return;

        if (e.Row.Item is not BillSellDisplay bill) return;

        var textBox = e.EditingElement as TextBox;
        var newMemo = textBox?.Text?.Trim() ?? "";

        if (newMemo == (bill.Memo ?? "")) return;

        if (bill.Flag == (int)BusinessConstants.BillFlag.Returned)
        {
            if (App.CurrentUser == null)
            {
                e.Cancel = true;
                return;
            }
            var pwdDlg = new MemoConfirmDialog(App.CurrentUser)
            {
                Owner = Window.GetWindow(this)
            };
            if (pwdDlg.ShowDialog() != true)
            {
                e.Cancel = true;
                return;
            }
        }

        try
        {
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();
            await db.ExecuteAsync("UPDATE bill_sell SET memo=@Memo WHERE sn=@Sn", new { Memo = newMemo, Sn = bill.Sn });
            bill.Memo = newMemo;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"修改备注失败: {ex.Message}", "错误");
            e.Cancel = true;
        }
    }

    #endregion

    private async void BtnPrintBill_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedBill == null)
        {
            MessageBox.Show("请先选择要打印的单据", "提示");
            return;
        }
        try
        {
            // 单据类型按 flag 判定：flag=2 为退货单，需用退货的打印列配置，不能写死为销售
            var isReturnBill = _selectedBill.Flag == (int)BusinessConstants.BillFlag.Returned;
            var billData = new BillPrintData
            {
                BillType = isReturnBill ? "退货" : "销售",
                Sn = _selectedBill.Sn,
                DateText = _selectedBill.Datetime?.ToString("yyyy-MM-dd") ?? "",
                PartnerName = txtQClientName.Text,
                PartnerPhone = _allClients.FirstOrDefault(c => c.Cid == _selectedBill.Client)?.Mobile
                    ?? _allClients.FirstOrDefault(c => c.Cid == _selectedBill.Client)?.Tel ?? "",
                PartnerContact = _allClients.FirstOrDefault(c => c.Cid == _selectedBill.Client)?.Linkman ?? "",
                PartnerAddress = _allClients.FirstOrDefault(c => c.Cid == _selectedBill.Client)?.Address ?? "",
                WorkerName = txtQWorkerName.Text,
                TotalAmount = _selectedBill.Total ?? 0,
                Cash = _selectedBill.Cash ?? 0,
                Weixin = _selectedBill.Weixin ?? 0,
                Zhifubao = _selectedBill.Zhifubao ?? 0,
                Arrearage = _selectedBill.Arrear ?? 0,
                Memo = _selectedBill.Memo ?? "",
                DeliveryMethod = "自提"
            };
            await billData.LoadCompanyInfoAsync();

            var idx = 1;

            if (_isQueryMode && dgQueryDetails.ItemsSource is System.Collections.IEnumerable queryDetails)
            {
                foreach (var d in queryDetails.OfType<DetailSell>())
                {
                    billData.Items.Add(new BillPrintItem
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
                        Brand = "",
                        DiscountRate = d.DiscountRate ?? 0,
                        Memo = d.Memo
                    });
                }
            }
            else
            {
                foreach (var d in _viewModel.Details)
                {
                    billData.Items.Add(new BillPrintItem
                    {
                        Index = idx++,
                        PartNo = d.PartNo,
                        PartName = d.PartName,
                        Cartype = d.Cartype,
                        Unit = "",
                        Price = d.Price,
                        PfPrice = 0,
                        BillPrice = d.BillPrice,
                        Amount = (int)d.Amount,
                        Subtotal = d.SubTotal,
                        Place = d.Place ?? "",
                        Area = "",
                        Brand = "",
                        DiscountRate = 0,
                        Memo = d.Memo
                    });
                }
            }

            // 明细备注追加工厂内部编码（仅打印展示，不写库）
            await billData.AppendFactoryNosToItemMemoAsync();

            var dlg = new PrintPreviewWindow(billData, $"{(isReturnBill ? "退货单" : "销售单")}-{_selectedBill.Sn}")
            {
                Owner = Window.GetWindow(this)
            };
            dlg.ShowDialog();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打印预览失败: {ex.Message}", "错误");
        }
    }

    #region ITabContent

    public void OnAdd()
    {
        if (_isQueryMode)
        {
            ToggleMode();
            return;
        }
        txtPartName.Focus();
        txtPartName.SelectAll();
    }

    public async void OnEdit()
    {
        if (_isQueryMode)
        {
            // 查询模式：从单据列表获取选中的单号
            if (_selectedBill == null)
            {
                MessageBox.Show("请先在单据列表中选择要编辑的单据", "提示");
                return;
            }

            // 退货单需要密码验证后跳转到销售退货页面
            if (_selectedBill.Flag == (int)BusinessConstants.BillFlag.Returned)
            {
                var dlg = new MemoConfirmDialog(App.CurrentUser!);
                dlg.Title = "退货单编辑验证";
                if (dlg.ShowDialog() != true) return;

                var mainWin = Window.GetWindow(this) as MainWindow;
                mainWin?.OpenReturnEditTab(_selectedBill.Sn!);
                return;
            }

            // 发生过退货的销售单：编辑前需密码验证（防误改已产生退货关联的单据）
            var hasReturned = await _sellRepo.IsReturnedSourceSnAsync(_selectedBill.Sn!);
            if (hasReturned)
            {
                var returnedEditDlg = new MemoConfirmDialog(App.CurrentUser!);
                returnedEditDlg.Title = "已退货销售单编辑验证";
                if (returnedEditDlg.ShowDialog() != true) return;
            }

            // 普通销售单：设置编辑标志后切回开单模式并加载
            _viewModel.IsEditMode = true;
            _viewModel.EditSn = _selectedBill.Sn;
            var sn = _selectedBill.Sn;
            ToggleMode();
            LoadBillForEdit(sn!);
            return;
        }

        var item = GetDetailTargetItem();
        if (item == null) return;

        try
        {
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();
            var part = db.QueryFirstOrDefault<dynamic>(
                "SELECT partid, partno, name, lsprice, pfprice, amount, place FROM part_stock WHERE partid=@PartId",
                new { PartId = item.Partid });

            if (part == null) return;

            long partId = Convert.ToInt64(part.partid);
            string partNo = part.partno ?? "";
            string partName = part.name ?? "";
            decimal lsprice = part.lsprice == null ? 0m : Convert.ToDecimal(part.lsprice);
            decimal pfprice = part.pfprice == null ? 0m : Convert.ToDecimal(part.pfprice);
            int stockAmount = part.amount == null ? 0 : Convert.ToInt32(part.amount);

            var dlg = new SellEditDialog(partId, partNo, partName, lsprice, pfprice, stockAmount, _sellRepo, _buyRepo, _clientRepo, _dbFactory, cboClient.SearchText, item.Cartype ?? "");
            dlg.SetEditValues(item.Amount, item.Price, item.BillPrice, item.CarMark, item.Cartype, item.Memo);
            dlg.Owner = Window.GetWindow(this);
            if (dlg.ShowDialog() == true && dlg.IsConfirmed)
            {
                item.Price = dlg.Price;
                item.BillPrice = dlg.BillPrice;
                item.Amount = dlg.Amount;
                item.CarMark = dlg.CarMark;
                item.Cartype = dlg.Cartype;
                UpdateTotals();
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "编辑明细失败");
        }
    }

    public void OnQuery() => ToggleMode();

    public void OnDelete()
    {
        if (_isQueryMode)
        {
            VoidSelectedBill();
            return;
        }
        var item = GetDetailTargetItem();
        if (item != null)
        {
            _viewModel.Details.Remove(item);
            UpdateTotals();
        }
    }

    /// <summary>
    /// 获取明细区当前目标行。该表为单元格选择模式（SelectionUnit=Cell），
    /// DataGrid.SelectedItem 恒为空，必须改用当前单元格所在行。
    /// </summary>
    private SellControlItem? GetDetailTargetItem()
    {
        if (dgDetails.CurrentCell.IsValid && dgDetails.CurrentCell.Item is SellControlItem cellItem)
            return cellItem;
        if (dgDetails.CurrentItem is SellControlItem currentItem)
            return currentItem;
        return null;
    }

    /// <summary>右键点击明细单元格时将该单元格设为当前单元格，保证右键菜单作用于目标行</summary>
    private void DgDetails_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 单元格编辑中不改变当前单元格，避免打断编辑
        if (Keyboard.FocusedElement is TextBox tb && dgDetails.IsAncestorOf(tb)) return;

        var cell = ItemsControl.ContainerFromElement(dgDetails, (DependencyObject)e.OriginalSource) as DataGridCell;
        if (cell == null) return;

        var info = new DataGridCellInfo(cell);
        dgDetails.CurrentCell = info;
        dgDetails.SelectedCells.Clear();
        dgDetails.SelectedCells.Add(info);
    }

    private void DgDetails_Delete_Click(object sender, RoutedEventArgs e)
    {
        var item = GetDetailTargetItem();
        if (item == null) return;
        if (MessageBox.Show($"确定删除 [{item.PartName}]？", "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        _viewModel.Details.Remove(item);
        UpdateTotals();
    }

    private void DgDetails_Price_LostFocus(object sender, RoutedEventArgs e)
    {
        // 编辑器 TextBox 的 DataContext 即所在行数据，失焦时用它可以避免当前单元格已切换导致的取错行
        if (sender is not TextBox tb || tb.DataContext is not SellControlItem item) return;
        if (decimal.TryParse(tb.Text, out var price) && price != item.BillPrice)
            item.BillPrice = price;
        UpdateTotals();
    }

    private void DgDetails_PreparingCellForEdit(object sender, DataGridPreparingCellForEditEventArgs e)
    {
        if (e.EditingElement is TextBox tb)
            Dispatcher.BeginInvoke(new Action(() => tb.SelectAll()), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>禁用 Ctrl+A 全选明细区：焦点不在明细区编辑文本框内时按 Ctrl+A 不再选中所有单元格（编辑中 TextBox 的 Ctrl+A 全选文本不受影响）</summary>
    private void DgDetails_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Delete 键删除当前明细行；单元格编辑中（如单价输入框）时交给编辑框处理，不拦截
        if (e.Key == Key.Delete && !(Keyboard.FocusedElement is TextBox tbEdit && dgDetails.IsAncestorOf(tbEdit)))
        {
            var item = GetDetailTargetItem();
            if (item != null)
            {
                _viewModel.Details.Remove(item);
                UpdateTotals();
                e.Handled = true;
                return;
            }
        }

        if (e.Key != Key.A || Keyboard.Modifiers != ModifierKeys.Control) return;
        if (Keyboard.FocusedElement is TextBox tb && dgDetails.IsAncestorOf(tb)) return;
        e.Handled = true;
    }

    public void OnSave() => SaveBill();

    public void OnSettle() => SettleBill();

    public void OnPrint() => BtnPrintBill_Click(this, new RoutedEventArgs());

    public void OnReturn()
    {
        // 跳转到销售退货页面
        var mainWin = Window.GetWindow(this) as MainWindow;
        mainWin?.OpenFunctionTab("138", "销售退货");
    }

    public void OnCancel()
    {
        // F9 取消 = 放弃当前开单回到初始状态：重置表单 + 重置配件查询条件与列表；
        // 与 F3 模式往返"保留查询结果"的语义区分开
        ClearBill();
        ResetPartQuery();
    }

    public void OnHistory() { }

    public void OnClose() => RequestClose?.Invoke(this, EventArgs.Empty);

    #endregion


    private async void SaveBill()
    {
        if (_isQueryMode) return;
        if (_viewModel.Details.Count == 0)
        {
            MessageBox.Show("请添加销售明细", "提示");
            return;
        }

        // 提交DataGrid中正在编辑的单元格，确保绑定值已更新到数据源
        dgDetails.CommitEdit(DataGridEditingUnit.Row, true);

        var clientId = cboClient.SelectedClientId;
        var clientText = cboClient.SearchText.Trim();
        if (string.IsNullOrEmpty(clientId))
        {
            if (string.IsNullOrEmpty(clientText))
            {
                MessageBox.Show("请选择客户", "提示");
                cboClient.Focus();
                return;
            }
            clientId = await _viewModel.ResolveClientIdAsync(clientText);
            if (string.IsNullOrEmpty(clientId))
            {
                MessageBox.Show($"客户 \"{clientText}\" 不存在，请从列表中选择有效客户", "提示");
                cboClient.Focus();
                return;
            }
        }

        try
        {
            IsEnabled = false;

            var discountRate = decimal.TryParse(txtDiscountRate.Text, out var dr) ? dr : 0m;
            var cash = decimal.TryParse(txtCash.Text, out var c) ? c : 0;
            var weixin = decimal.TryParse(txtWeixin.Text, out var w) ? w : 0;
            var zhifubao = decimal.TryParse(txtZhifubao.Text, out var z) ? z : 0;
            var checks = decimal.TryParse(txtChecks.Text, out var ck) ? ck : 0;

            var workerName = (cboWorker.SelectedItem as UserInfor)?.Name ?? cboWorker.Text.Trim();
            var workerId = !string.IsNullOrEmpty(workerName)
                ? await _viewModel.ResolveWorkerIdAsync(workerName)
                : workerName;

            // DatePicker 手动输入日期时 SelectedDate 不会自动同步，需优先从 Text 解析
            // 合并当前时间部分，避免同日单据无法按录入时间排序
            var billDate = dtBillDate.SelectedDate;
            if (DateTime.TryParse(dtBillDate.Text, out var parsedDate))
                billDate = parsedDate;
            billDate = (billDate?.Date ?? DateTime.Now.Date) + DateTime.Now.TimeOfDay;

            var result = await _viewModel.SaveBillAsync(
                _viewModel.EditSn,
                _viewModel.IsEditMode,
                _viewModel.IsReturnMode,
                clientId,
                billDate,
                workerId,
                App.CurrentUser?.Username,
                discountRate,
                cash, weixin, zhifubao, checks,
                txtMemo.Text,
                txtCheckno.Text);

            if (result.Success)
            {
                txtBillNo.Text = result.BillNo;

                // 构建打印数据（在清空明细之前）
                var printData = await BuildPrintDataAsync(result.BillNo);

                var dlg = new SettlementResultDialog(result.BillNo, result.BillTotal, result.TotalPaid, result.Arrear)
                {
                    Owner = Window.GetWindow(this),
                    PrintData = printData
                };
                dlg.ShowDialog();

                ClearBill();
                // 保存单据完成 = 一笔业务结束：重置配件查询状态（清条件框 + 恢复默认列表），
                // 未勾选打印跳查询模式再 F3 回来、勾选打印停留开单模式，两种路径都是干净状态；
                // 与 F3 纯往返"保留查询结果"的语义区分开
                ResetPartQuery();
                if (CloseOnSave)
                {
                    // 由销售明细页打开的编辑Tab：通知打开方刷新后直接关闭本Tab
                    EditSaved?.Invoke(this, EventArgs.Empty);
                    RequestClose?.Invoke(this, EventArgs.Empty);
                    return;
                }
                if (!dlg.PrintNow)
                {
                    // 未勾选打印 → 跳转查询模式
                    if (!_isQueryMode) ToggleMode();
                    BtnSearchBills_Click(this, new RoutedEventArgs());
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存失败:\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void SettleBill()
    {
        if (_isQueryMode) return;
        if (_viewModel.Details.Count == 0) return;
        if (string.IsNullOrEmpty(txtBillNo.Text))
        {
            MessageBox.Show("请先保存单据", "提示");
            return;
        }

        try
        {
            await _viewModel.SettleBillAsync(txtBillNo.Text);
            MessageBox.Show("结算成功", "提示");
            ClearBill();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"结算失败: {ex.Message}", "错误");
        }
    }

    private async void VoidSelectedBill()
    {
        if (_selectedBill == null)
        {
            MessageBox.Show("请选择要作废的单据", "提示");
            return;
        }

        if (MessageBox.Show($"确定删除单据 [{_selectedBill.Sn}]? 删除后不可恢复，库存将回补", "确认",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        try
        {
            await _viewModel.VoidBillAsync(_selectedBill.Sn!);
            _selectedBill = null;
            txtQBillNo.Text = "";
            txtQDate.Text = "";
            txtQClientName.Text = "";
            txtQWorkerName.Text = "";
            txtQStatus.Text = "";
            dgQueryDetails.ItemsSource = null;
            BtnSearchBills_Click(this, new RoutedEventArgs());
            MessageBox.Show("单据已删除，库存已回补", "提示");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"删除失败: {ex.Message}", "错误");
        }
    }

    /// <summary>
    /// 根据当前表单数据构建打印数据（必须在 ClearBill 之前调用）
    /// </summary>
    private async Task<BillPrintData> BuildPrintDataAsync(string billNo)
    {
        var clientObj = _allClients.FirstOrDefault(c => c.Cid == cboClient.SelectedClientId);
        var workerName = (cboWorker.SelectedItem as UserInfor)?.Name ?? cboWorker.Text.Trim();

        // DatePicker 手动输入日期时 SelectedDate 不会自动同步
        var printDate = dtBillDate.SelectedDate;
        if (DateTime.TryParse(dtBillDate.Text, out var ppd)) printDate = ppd;

        var billData = new BillPrintData
        {
            BillType = _isReturnMode ? "退货" : "销售",
            Sn = billNo,
            DateText = printDate?.ToString("yyyy-MM-dd") ?? "",
            PartnerName = cboClient.SearchText,
            PartnerPhone = clientObj?.Mobile ?? clientObj?.Tel ?? "",
            PartnerContact = clientObj?.Linkman ?? "",
            PartnerAddress = clientObj?.Address ?? "",
            WorkerName = workerName,
            TotalAmount = _viewModel.Details.Sum(d => d.Price * d.Amount),
            Cash = decimal.TryParse(txtCash.Text, out var c) ? c : 0,
            Weixin = decimal.TryParse(txtWeixin.Text, out var w) ? w : 0,
            Zhifubao = decimal.TryParse(txtZhifubao.Text, out var z) ? z : 0,
            Arrearage = decimal.TryParse(txtArrear.Text, out var a) ? a : 0,
            Memo = txtMemo.Text?.Trim() ?? "",
            DeliveryMethod = "自提"
        };
        await billData.LoadCompanyInfoAsync();

        var idx = 1;
        foreach (var d in _viewModel.Details)
        {
            billData.Items.Add(new BillPrintItem
            {
                Index = idx++,
                PartNo = d.PartNo,
                PartName = d.PartName,
                Cartype = d.Cartype,
                Unit = "",
                Price = d.Price,
                PfPrice = 0,
                BillPrice = d.BillPrice,
                Amount = (int)d.Amount,
                Subtotal = d.SubTotal,
                Place = d.Place ?? "",
                Area = "",
                Brand = "",
                DiscountRate = 0,
                Memo = d.Memo
            });
        }

        // 明细备注追加工厂内部编码（仅打印展示，不写库）
        await billData.AppendFactoryNosToItemMemoAsync();
        return billData;
    }

    /// <summary>
    /// 保存单据完成后重置配件查询状态：清空条件框并恢复默认配件列表。
    /// 仅在业务完成（保存成功）时调用；F3 模式往返不清（保留用户查询结果）
    /// </summary>
    private void ResetPartQuery()
    {
        txtPartNo.Text = "";
        txtPartName.Text = "";
        txtCartype.Text = "";
        txtClass.Text = "";
        _ = LoadPartList();
    }

    private void ClearBill()
    {
        _selectedBill = null;
        _viewModel.IsEditMode = false;  // 重置编辑模式标志
        _viewModel.EditSn = null;       // 重置单号
        _viewModel.Details.Clear();
        // 注意：配件查询区的条件框（txtPartNo/txtPartName/txtCartype/txtClass）与查询结果
        // 不在此处重置——它们是独立的搜索工具，模式切换/取消/保存后都应保留，
        // 否则 F3 切换查询模式会丢失用户之前的查询条件与结果
        txtBillNo.Text = "";
        dtBillDate.SelectedDate = DateTime.Now;
        cboClient.ClearSelection();
        // 注意：业务员(cboWorker)不在 ClearBill 中重置，避免查询/开单模式切换时丢失选择
        // 仅在新建(F1)和取消(F9)时才重置业务员
        txtCheckno.Text = "";
        txtDiscountRate.Text = "0";
        txtTotal.Text = "";
        txtBillTotal.Text = "";
        _suppressPayToggle = true;
        try
        {
            chkCash.IsChecked = false;
            chkChecks.IsChecked = false;
            chkZhifubao.IsChecked = false;
            chkWeixin.IsChecked = false;
            txtCash.Text = "0";
            txtChecks.Text = "0";
            txtZhifubao.Text = "0";
            txtWeixin.Text = "0";
        }
        finally
        {
            _suppressPayToggle = false;
        }
        SetLegacyPaymentEdit(false);
        UpdateChecknoEnabled();
        txtArrear.Text = "0";
        txtMemo.Text = "";
        txtSumTotal.Text = "0.00";
        txtSumBillTotal.Text = "0.00";
        txtSumAmount.Text = "0";

        if (_isReturnMode)
        {
            _isReturnMode = false;
            _viewModel.IsReturnMode = false;
            txtModeIndicator.Visibility = Visibility.Collapsed;
            dgDetails.Columns[2].Header = "数量";
        }
    }
}
