using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.DependencyInjection;
using QP11.Core.Entities;
using QP11.Core.Interfaces;
using QP11.Services;
using QP11.Services.Vin;
using QP11.Wpf.Converters;
using QP11.Wpf.Utilities;

namespace QP11.Wpf.Views;

/// <summary>聊天消息模型</summary>
public class VinChatMessage : INotifyPropertyChanged
{
    public bool IsUser { get; set; }
    private string? _text;
    public string? Text
    {
        get => _text;
        set { _text = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasText)); }
    }
    public VinDecodeResult? VehicleInfo { get; set; }
    /// <summary>配达丰（318car + 品秀）配件分类</summary>
    public List<VinPartCategoryGroup>? PartCategories { get; set; }
    public VinPartCard? ExpandedCard { get; set; }
    public string? Vin { get; set; }

    /// <summary>按编号搜索时的关键词（VIN查询时为null）</summary>
    public string? SearchKeyword { get; set; }

    /// <summary>原图字节（发给本地 OCR）</summary>
    public byte[]? ImageBytes { get; set; }

    /// <summary>缩略图（气泡内显示）</summary>
    public System.Windows.Media.ImageSource? ImagePreview { get; set; }

    public bool HasImage => ImageBytes is not null && ImageBytes.Length > 0;
    public bool HasText => !string.IsNullOrEmpty(Text);
    public bool HasImagePreview => ImagePreview is not null;

    public int PartCount => PartCategories?.SelectMany(c => c.Products).Count() ?? 0;
    public int MatchedCount => PartCategories?.SelectMany(c => c.Products).Count(p => p.IsLocalMatched) ?? 0;

    /// <summary>配件汇总卡片标题（编号搜索与VIN适配区分显示）</summary>
    public string SummaryTitle => string.IsNullOrEmpty(SearchKeyword) ? "配件适配结果" : $"编号搜索：{SearchKeyword}";

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>数据源登录项（用于登录面板绑定）</summary>
public class VinSourceLoginItem : INotifyPropertyChanged
{
    public string SourceName { get; set; } = "";
    public bool IsSourceLoggedIn { get; set; }
    public string Phone { get; set; } = "";
    public string SmsCode { get; set; } = "";
    public string LoginStatus { get; set; } = "";
    public bool IsSendingSms { get; set; }
    public int SmsCountdown { get; set; }
    public string SendSmsButtonText => SmsCountdown > 0 ? $"重发({SmsCountdown}s)" : "发送验证码";
    public string TokenExpiryText { get; set; } = "";

    public event PropertyChangedEventHandler? PropertyChanged;
    public void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>配件分类导航项</summary>
public class VinCategoryNavItem
{
    public string DisplayName { get; set; } = "";
    public List<VinPartCard> Products { get; set; } = [];
    /// <summary>关联对象（宜配网标签下存 YipartsBrand）</summary>
    public object? Tag { get; set; }
}

public partial class VinQueryWindow : Window, INotifyPropertyChanged
{
    private readonly IVinQueryService _vinService;
    private readonly IVinLocalMatchService _localMatchService;
    private readonly MainWindow _mainWindow;
    /// <summary>宜配网数据源（独立于配达丰组合，不参与 Composite 合并）</summary>
    private readonly YipartsDataSource? _yiparts;

    // 配件列表视图状态
    private bool _isShowingPartList;
    private List<VinPartCategoryGroup>? _currentPartCategories;
    private List<VinPartCategoryGroup> _displayedDafengCategories = [];
    // 配达丰：左侧分类项（含“全部”）与右侧显示列表按分类缓存，切换标签/分类时避免重复构建
    private List<VinCategoryNavItem> _dafengNavItems = [];
    private readonly Dictionary<VinCategoryNavItem, List<VinPartCard>> _displayListCache = [];
    private string _activePartGroup = GroupDafeng;
    // 宜配网两段式按需加载状态（点标签→中国品牌列表；点品牌→该品牌商品；绝不自动全量拉取）
    private YipartsBrandList? _displayedYipartsCtx;
    private bool _displayedYipartsLoading;
    private bool _displayedYipartsLoaded;
    private List<VinCategoryNavItem> _yipartsNavItems = [];
    private readonly Dictionary<string, List<VinPartCard>> _yipartsProductsCache = [];
    private const string GroupDafeng = "配达丰";

    // 登录相关
    private bool _isLoggedIn;
    public bool IsLoggedIn
    {
        get => _isLoggedIn;
        set { _isLoggedIn = value; OnPropertyChanged(); }
    }

    private ObservableCollection<VinSourceLoginItem> _sourceLoginItems = [];
    public ObservableCollection<VinSourceLoginItem> SourceLoginItems => _sourceLoginItems;

    // 查询相关
    private string _vinInput = "";
    public string VinInput
    {
        get => _vinInput;
        set { _vinInput = value; OnPropertyChanged(); }
    }

    public ObservableCollection<VinChatMessage> Messages { get; } = [];

    private bool _isQuerying;
    public bool IsQuerying
    {
        get => _isQuerying;
        set { _isQuerying = value; OnPropertyChanged(); }
    }

    // 当前查询状态
    private string? _currentVin;
    private VinDecodeResult? _currentVehicleInfo;

    // 适配页当前展示的车架号/车型（来自对应结果消息，可能与最后一次查询不同——
    // 打开历史结果气泡时二者会不一致，复制/点击复制必须用展示值而非最新查询值）
    private string? _displayedVin;
    private VinDecodeResult? _displayedVehicleInfo;

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public VinQueryWindow(IVinQueryService vinService, IVinLocalMatchService localMatchService, MainWindow mainWindow)
    {
        InitializeComponent();
        _vinService = vinService;
        _localMatchService = localMatchService;
        _mainWindow = mainWindow;
        _yiparts = App.ServiceProvider.GetService<YipartsDataSource>();

        InitializeSourceLoginItems();
        _vinService.SourceStatusChanged += OnSourceStatusChanged;

        DataContext = this;
        Loaded += VinQueryWindow_Loaded;
    }

    private async void VinQueryWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // 宜配网不在打开窗口/查询时主动请求（含续期），只有用户点击「宜配网」标签后才按需请求与续期
        await _vinService.StartupRefreshAsync();
        RefreshSourceLoginStatus();

        if (IsLoggedIn)
            txtVinInput.Focus();
    }

    /// <summary>全部数据源：配达丰（318car+品秀，来自组合服务）+ 宜配网</summary>
    private List<IVinDataSource> GetAllSourcesCombined()
    {
        var list = _vinService.GetAllSources();
        if (_yiparts != null && !list.Any(s => s.SourceName == _yiparts.SourceName))
            list.Add(_yiparts);
        return list;
    }

    private List<IVinDataSource> GetLoggedInSourcesCombined()
        => GetAllSourcesCombined().Where(s => s.IsLoggedIn).ToList();

    #region 登录

    private void OnSourceStatusChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() => RefreshSourceLoginStatus());
    }

    private void RefreshSourceLoginStatus()
    {
        var allSources = GetAllSourcesCombined();
        var loggedInSources = GetLoggedInSourcesCombined();
        var loggedInNames = loggedInSources.Select(s => s.SourceName).ToHashSet();

        foreach (var item in _sourceLoginItems)
        {
            var wasLoggedIn = item.IsSourceLoggedIn;
            item.IsSourceLoggedIn = loggedInNames.Contains(item.SourceName);
            item.OnPropertyChanged(nameof(item.IsSourceLoggedIn));

            var source = allSources.FirstOrDefault(s => s.SourceName == item.SourceName);
            var expiry = source?.GetTokenExpiryTime();
            item.TokenExpiryText = expiry.HasValue
                ? $"到期: {expiry.Value:HH:mm}" + (expiry.Value.Date != DateTime.Today ? $" ({expiry.Value:MM/dd})" : "")
                : (item.IsSourceLoggedIn ? "已登录" : "");
            item.OnPropertyChanged(nameof(item.TokenExpiryText));

            if (wasLoggedIn && !item.IsSourceLoggedIn)
            {
                item.LoginStatus = "登录已过期，请重新登录";
                item.OnPropertyChanged(nameof(item.LoginStatus));
                panelSourceLogin.Visibility = Visibility.Visible;
            }
        }

        IsLoggedIn = _sourceLoginItems.Any(s => s.IsSourceLoggedIn);
    }

    /// <summary>从持久化文件加载上次使用的手机号</summary>
    private static string LoadLastPhone()
    {
        try
        {
            var path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data", "vin_last_phone.json");
            if (!System.IO.File.Exists(path)) return "";
            var json = System.IO.File.ReadAllText(path);
            var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("phone", out var p) ? p.GetString() ?? "" : "";
        }
        catch { return ""; }
    }

    /// <summary>保存手机号到持久化文件</summary>
    private static void SaveLastPhone(string phone)
    {
        try
        {
            var dir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data");
            System.IO.Directory.CreateDirectory(dir);
            var path = System.IO.Path.Combine(dir, "vin_last_phone.json");
            var json = System.Text.Json.JsonSerializer.Serialize(new { phone });
            System.IO.File.WriteAllText(path, json);
        }
        catch { /* 保存失败不影响主流程 */ }
    }

    private void InitializeSourceLoginItems()
    {
        _sourceLoginItems.Clear();
        var loggedInNames = GetLoggedInSourcesCombined().Select(s => s.SourceName).ToHashSet();
        var lastPhone = LoadLastPhone();

        // 登录项与实际数据源一致：318car、品秀（配达丰组合）+ 宜配网
        foreach (var src in GetAllSourcesCombined())
        {
            _sourceLoginItems.Add(new VinSourceLoginItem
            {
                SourceName = src.SourceName,
                Phone = lastPhone,
                IsSourceLoggedIn = loggedInNames.Contains(src.SourceName)
            });
        }

        icSourceLogins.ItemsSource = _sourceLoginItems;
        IsLoggedIn = _sourceLoginItems.Any(s => s.IsSourceLoggedIn);
    }

    private async void BtnSourceSendSms_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is VinSourceLoginItem item)
        {
            if (string.IsNullOrWhiteSpace(item.Phone) || item.Phone.Length != 11)
            {
                item.LoginStatus = "请输入11位手机号";
                item.OnPropertyChanged(nameof(item.LoginStatus));
                return;
            }

            item.IsSendingSms = true;
            item.LoginStatus = "发送中...";
            item.OnPropertyChanged(nameof(item.IsSendingSms));
            item.OnPropertyChanged(nameof(item.LoginStatus));

            try
            {
                bool ok;
                string? err = null;
                if (string.Equals(item.SourceName, YipartsDataSource.YipartsSourceName, StringComparison.Ordinal))
                {
                    if (_yiparts == null)
                    {
                        item.LoginStatus = "宜配网数据源未启用";
                        return;
                    }
                    // 宜配网发短信前需先过顶象滑块验证码（人工滑动）
                    var captchaToken = YipartsCaptchaWindow.ShowAndGetToken(this);
                    if (string.IsNullOrEmpty(captchaToken))
                    {
                        item.LoginStatus = "";
                        return;
                    }
                    item.LoginStatus = "发送中...";
                    item.OnPropertyChanged(nameof(item.LoginStatus));
                    ok = await _yiparts.SendSmsAsync(item.Phone, CancellationToken.None, captchaToken);
                    err = _yiparts.LastError;
                }
                else
                {
                    ok = await _vinService.SendSourceSmsAsync(item.SourceName, item.Phone);
                }
                item.LoginStatus = ok ? "验证码已发送" : (string.IsNullOrEmpty(err) ? "发送失败" : err!);
                if (ok)
                {
                    SaveLastPhone(item.Phone);
                    item.SmsCountdown = 60;
                    item.OnPropertyChanged(nameof(item.SendSmsButtonText));
                    var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                    timer.Tick += (s, ev) =>
                    {
                        item.SmsCountdown--;
                        item.OnPropertyChanged(nameof(item.SendSmsButtonText));
                        item.IsSendingSms = item.SmsCountdown > 0;
                        item.OnPropertyChanged(nameof(item.IsSendingSms));
                        if (item.SmsCountdown <= 0) timer.Stop();
                    };
                    timer.Start();
                }
            }
            catch (Exception ex)
            {
                item.LoginStatus = $"发送失败: {ex.Message}";
            }
            finally
            {
                item.IsSendingSms = false;
                item.OnPropertyChanged(nameof(item.IsSendingSms));
                item.OnPropertyChanged(nameof(item.LoginStatus));
            }
        }
    }

    private async void BtnSourceLogin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is VinSourceLoginItem item)
        {
            if (string.IsNullOrWhiteSpace(item.SmsCode))
            {
                item.LoginStatus = "请输入验证码";
                item.OnPropertyChanged(nameof(item.LoginStatus));
                return;
            }

            item.LoginStatus = "登录中...";
            item.OnPropertyChanged(nameof(item.LoginStatus));

            try
            {
                var isYiparts = string.Equals(item.SourceName, YipartsDataSource.YipartsSourceName, StringComparison.Ordinal);
                var ok = isYiparts
                    ? (_yiparts != null && await _yiparts.LoginAsync(item.Phone, item.SmsCode))
                    : await _vinService.LoginSourceAsync(item.SourceName, item.Phone, item.SmsCode);
                if (ok)
                {
                    item.IsSourceLoggedIn = true;
                    item.LoginStatus = "";
                    item.OnPropertyChanged(nameof(item.IsSourceLoggedIn));
                    item.OnPropertyChanged(nameof(item.LoginStatus));
                    IsLoggedIn = _sourceLoginItems.Any(s => s.IsSourceLoggedIn);

                    SaveLastPhone(item.Phone);
                    RefreshSourceLoginStatus();

                    // 自动填充手机号到其他未登录数据源
                    foreach (var other in _sourceLoginItems.Where(s => s != item && !s.IsSourceLoggedIn))
                    {
                        if (string.IsNullOrEmpty(other.Phone))
                        {
                            other.Phone = item.Phone;
                            other.OnPropertyChanged(nameof(other.Phone));
                        }
                    }

                    if (_sourceLoginItems.All(s => s.IsSourceLoggedIn))
                        panelSourceLogin.Visibility = Visibility.Collapsed;

                    txtVinInput.Focus();
                }
                else
                {
                    var yErr = string.Equals(item.SourceName, YipartsDataSource.YipartsSourceName, StringComparison.Ordinal)
                        ? _yiparts?.LastError : null;
                    item.LoginStatus = string.IsNullOrEmpty(yErr) ? "登录失败，请检查验证码" : $"登录失败：{yErr}";
                }
            }
            catch (Exception ex)
            {
                item.LoginStatus = $"登录失败: {ex.Message}";
            }
            item.OnPropertyChanged(nameof(item.LoginStatus));
        }
    }

    private void SourceTag_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1) return;
        if (sender is FrameworkElement fe && fe.DataContext is VinSourceLoginItem item)
        {
            if (!item.IsSourceLoggedIn)
                panelSourceLogin.Visibility = Visibility.Visible;
        }
    }

    private void VehicleCard_CopyInfo(object sender, RoutedEventArgs e)
    {
        // 取右键所在气泡消息自带的车型信息，不能用 _currentVehicleInfo（最后一次查询——
        // 连续查了多个车架号后，在旧结果卡片上复制会变成最新车架号的解析结果）
        var msg = (sender as FrameworkElement)?.DataContext as VinChatMessage;
        if (msg?.VehicleInfo is not VinDecodeResult v || string.IsNullOrEmpty(v.Brand)) return;
        var lines = new List<string>();
        if (!string.IsNullOrEmpty(v.Vin)) lines.Add($"车架号: {v.Vin}");
        if (!string.IsNullOrEmpty(v.Brand) || !string.IsNullOrEmpty(v.Series))
            lines.Add($"{v.Brand} {v.Series}".Trim());
        if (!string.IsNullOrEmpty(v.Models)) lines.Add($"车型: {v.Models}");
        if (!string.IsNullOrEmpty(v.YearRange)) lines.Add($"年款: {v.YearRange}");
        if (!string.IsNullOrEmpty(v.EngineModel)) lines.Add($"发动机: {v.EngineModel}");
        if (!string.IsNullOrEmpty(v.DisplacementWithT)) lines.Add($"排量: {v.DisplacementWithT}");
        if (!string.IsNullOrEmpty(v.ChassisCode4)) lines.Add($"底盘号: {v.ChassisCode4}");
        if (!string.IsNullOrEmpty(v.DriveMode)) lines.Add($"驱动: {v.DriveMode}");
        if (!string.IsNullOrEmpty(v.GearboxType)) lines.Add($"变速箱: {v.GearboxType}");
        if (lines.Count > 0)
            WinClipboard.SetText(string.Join(Environment.NewLine, lines));
    }

    private void SourceTag_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 2 && sender is FrameworkElement fe && fe.DataContext is VinSourceLoginItem item)
        {
            e.Handled = true;
            item.IsSourceLoggedIn = false;
            item.LoginStatus = "请重新登录";
            item.TokenExpiryText = "";
            item.SmsCode = "";
            item.OnPropertyChanged(nameof(item.IsSourceLoggedIn));
            item.OnPropertyChanged(nameof(item.LoginStatus));
            item.OnPropertyChanged(nameof(item.TokenExpiryText));
            item.OnPropertyChanged(nameof(item.SmsCode));
            panelSourceLogin.Visibility = Visibility.Visible;
            IsLoggedIn = _sourceLoginItems.Any(s => s.IsSourceLoggedIn);
        }
    }

    private void BtnCollapseSourcePanel_Click(object sender, RoutedEventArgs e)
    {
        panelSourceLogin.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region 图片识别

    private bool _ocrBusy;   // 与文字查询的 IsQuerying 分离，防抢占

    /// <summary>📷 按钮：文件选择对话框选图片 → 本地识别 → 自动查询。</summary>
    private async void BtnImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择车架号图片",
            Filter = "图片|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var (bytes, mime) = await LoadImageFileAsync(dlg.FileName);
            await SendImageAsync(bytes, mime, System.IO.Path.GetFileName(dlg.FileName));
        }
        catch (Exception ex)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = ex.Message });
            ScrollToBottom();
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var files = (string[]?)e.Data.GetData(DataFormats.FileDrop) ?? [];
        var file = files.FirstOrDefault(f => IsImageExtension(System.IO.Path.GetExtension(f)));
        if (file == null)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = "请拖入图片文件（png/jpg/bmp 等）" });
            ScrollToBottom();
            return;
        }
        try
        {
            var (bytes, mime) = await LoadImageFileAsync(file);
            await SendImageAsync(bytes, mime, System.IO.Path.GetFileName(file));
        }
        catch (Exception ex)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = ex.Message });
            ScrollToBottom();
        }
    }

    /// <summary>
    /// 图片识别全流程：用户气泡（缩略图+来源）→ 本地引擎识别（Task.Run 防 UI 冻结）→
    /// 成功自动查询（VIN 不再重发文字气泡）。autoOpenPartList=true（外部入口）时识别成功自动切到配件适配列表。
    /// </summary>
    private async Task SendImageAsync(byte[] bytes, string mime, string originDesc, bool autoOpenPartList = false)
    {
        if (_ocrBusy || IsQuerying)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = "当前有识别/查询进行中，请稍候" });
            ScrollToBottom();
            return;
        }

        var invalid = VinImageSupport.ValidateImage(bytes, mime);
        if (invalid != null)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = $"图片无效：{invalid}" });
            ScrollToBottom();
            return;
        }

        _ocrBusy = true;
        try
        {
            Serilog.Log.Information("[VinImg] send src={Src} mime={Mime} bytes={Bytes}", originDesc, mime, bytes.Length);

            // 1. 用户气泡：缩略图 + 来源说明
            Messages.Add(new VinChatMessage
            {
                IsUser = true,
                Text = $"车架号图片（{originDesc}）",
                ImageBytes = bytes,
                ImagePreview = CreateThumbnail(bytes),
            });

            // 2. 占位消息（INPC，识别后原地更新文字）
            var busyMsg = new VinChatMessage { Text = "正在本地识别车架号…" + (LocalVinOcrEngine.IsEngineReady ? "" : "（首次需加载模型，稍慢）") };
            Messages.Add(busyMsg);
            ScrollToBottom();

            // 3. 后台线程识别（OCR 是 CPU 密集，必须 Task.Run 防止 UI 冻结）
            var local = await Task.Run(() => LocalVinOcrEngine.Recognize(bytes));
            Serilog.Log.Information("[VinImg] local ocr ok={Ok} vin={Vin} err={Err}", local.Success, local.Vin, local.Error);

            // 4. 原地更新结果
            busyMsg.Text = local.Success
                ? $"✅ 识别到车架号：{local.Vin}，正在查询…"
                : $"❌ 车架号识别失败：{local.Error}\n可重新拍摄更清晰的图片，或手动输入车架号查询。";
            ScrollToBottom();

            // 5. 成功 → 自动查询（addUserBubble=false：VIN 已在识别消息中，不重发文字气泡）
            if (local.Success && local.Vin != null)
            {
                if (autoOpenPartList && !_isShowingPartList)
                    _isShowingPartList = true;   // 外部入口业务规则：识别成功自动打开配件适配列表
                await QueryByVinAsync(local.Vin, addUserBubble: false);
            }
        }
        finally { _ocrBusy = false; }
    }

    /// <summary>外部入口（主窗 VIN 快捷栏）：发送图片到本窗口识别并自动查询/打开适配列表。</summary>
    public async void QueryFromExternalImage(byte[] bytes, string mime, string originDesc)
    {
        // 前置窗口并获得焦点（与文本路径 QueryFromExternal 一致），主窗粘贴后用户能立即看到识别进度
        Activate();
        txtVinInput.Focus();
        if (_isShowingPartList)
            BackToChatView();
        await SendImageAsync(bytes, mime, originDesc, autoOpenPartList: true);
    }

    /// <summary>读取剪贴板位图并编码为 PNG；无图片返回 null。</summary>
    public static byte[]? TryGetClipboardImage()
    {
        try
        {
            if (!Clipboard.ContainsImage()) return null;
            var img = Clipboard.GetImage();
            if (img == null) return null;
            BitmapSource safe = img;
            try { safe = new WriteableBitmap(img); }   // 坑①：InteropBitmap 直接编码偶发像素异常 → WriteableBitmap 同步拷贝
            catch { }
            try { safe = new FormatConvertedBitmap(safe, System.Windows.Media.PixelFormats.Bgr24, null, 0); }   // 坑②：剪贴板 DIB alpha=0 → BGRA 直转 PNG 全透明 → 必须丢 alpha
            catch { }
            return EncodeBitmap(safe, new PngBitmapEncoder());
        }
        catch { return null; }   // 剪贴板占用等 COM 异常静默
    }

    private static bool IsImageExtension(string ext) => ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp";

    /// <summary>读文件 → 非空校验 → bmp 统一转 png。返回字节与 mime。</summary>
    private static async Task<(byte[] Bytes, string Mime)> LoadImageFileAsync(string path)
    {
        var mime = System.IO.Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            _ => throw new InvalidOperationException("不支持的图片格式"),
        };
        var bytes = await System.IO.File.ReadAllBytesAsync(path);
        if (bytes.Length == 0) throw new InvalidOperationException("图片文件为空");
        if (bytes.Length > VinImageSupport.MaxImageBytes) throw new InvalidOperationException("图片超过 10MB 大小限制");
        if (mime == "image/bmp")
            (bytes, mime) = (EncodeBitmap(BitmapFrame.Create(new System.IO.MemoryStream(bytes)), new PngBitmapEncoder()), "image/png");
        return (bytes, mime);
    }

    private static byte[] EncodeBitmap(BitmapSource source, BitmapEncoder encoder)
    {
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new System.IO.MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    /// <summary>气泡缩略图（解码器端缩放 320px，禁用 TransformedBitmap 延迟渲染防空白像素）。</summary>
    private static System.Windows.Media.ImageSource? CreateThumbnail(byte[] bytes)
    {
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = 320;
            img.StreamSource = new System.IO.MemoryStream(bytes);
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch { return null; }
    }

    #endregion

    #region VIN查询

    private async void BtnQuery_Click(object sender, RoutedEventArgs e)
    {
        await QueryVinAsync();
    }

    private async void TxtVinInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Ctrl+V 且剪贴板有图片 → 拦截粘贴，走图片识别（文本粘贴不受影响）
        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            bool hasImage = false;
            try { hasImage = Clipboard.ContainsImage(); } catch { /* 剪贴板占用等异常按无图片处理 */ }
            if (hasImage)
            {
                e.Handled = true;
                var png = TryGetClipboardImage();
                if (png != null)
                    _ = SendImageAsync(png, "image/png", "剪贴板粘贴");
                else
                {
                    Messages.Add(new VinChatMessage { IsUser = false, Text = "剪贴板图片读取失败，请直接拖入图片文件" });
                    ScrollToBottom();
                }
                return;
            }
        }

        if (e.Key == Key.Enter && !IsQuerying)
        {
            e.Handled = true;
            await QueryVinAsync();
        }
    }

    private async Task QueryVinAsync()
    {
        var input = VinInput.Trim();
        if (input.Length == 0)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = "请输入17位VIN码或配件编号" });
            ScrollToBottom();
            return;
        }

        if (input.Length == 17)
            await QueryByVinAsync(input.ToUpperInvariant());
        else
            await QueryByKeywordAsync(input);
    }

    /// <summary>VIN查询流程（17位VIN码）。addUserBubble=false：VIN 已在图片识别消息中展示，不重发文字气泡。</summary>
    private async Task QueryByVinAsync(string vin, bool addUserBubble = true)
    {
        if (addUserBubble)
        {
            Messages.Add(new VinChatMessage { IsUser = true, Text = vin });
            VinInput = "";
        }
        ScrollToBottom();

        IsQuerying = true;
        try
        {
            // 查询阶段只使用配达丰（318car+品秀）解码与查配件；宜配网数据只在用户点击「宜配网」标签后才请求
            var dafengLoggedIn = _vinService.GetLoggedInSources();
            var yipartsLoggedIn = _yiparts != null && _yiparts.IsLoggedIn;
            if (dafengLoggedIn.Count == 0)
            {
                var text = yipartsLoggedIn
                    ? "请先在登录页登录配达丰数据源（318car / 品秀）后再查询车架号（宜配网在配件适配页点「宜配网」标签后才查询）"
                    : "数据源Token已失效，请重新登录后再查询";
                Messages.Add(new VinChatMessage { IsUser = false, Text = text });
                RefreshSourceLoginStatus();
                SyncPartListViewAfterQuery(null);
                ScrollToBottom();
                return;
            }

            // Step 1: VIN解码（仅配达丰，不触发任何宜配网请求）
            var vehicleInfo = await _vinService.DecodeVinAsync(vin);
            if (vehicleInfo == null)
            {
                if (_vinService.GetLoggedInSources().Count == 0)
                {
                    Messages.Add(new VinChatMessage { IsUser = false, Text = "数据源Token已失效，请重新登录后再查询" });
                    RefreshSourceLoginStatus();
                }
                else
                {
                    Messages.Add(new VinChatMessage { IsUser = false, Text = "VIN解码失败，未找到车型信息" });
                }
                SyncPartListViewAfterQuery(null);
                ScrollToBottom();
                return;
            }

            // 解码成功即记录当前 VIN/车型（配件适配列表顶部的车架号信息行依赖它，
            // 必须在 SyncPartListViewAfterQuery 切页之前赋值）
            _currentVin = vin;
            _currentVehicleInfo = vehicleInfo;

            // Step 2: 配达丰适配配件（按原流程加载全部分页；宜配网改为点标签后两段式按需加载，这里不发任何宜配网请求）
            var dafengCategories = await LoadDafengPartsAsync(vin, vehicleInfo);
            if (dafengCategories.Count == 0 && _vinService.GetLoggedInSources().Count == 0)
            {
                Messages.Add(new VinChatMessage { IsUser = false, Text = "数据源Token已失效，请重新登录后再查询" });
                RefreshSourceLoginStatus();
                SyncPartListViewAfterQuery(null);
                ScrollToBottom();
                return;
            }

            // Step 3: 匹配本地库存（仅配达丰做本地库存匹配；宜配网数据不做本地库存匹配）
            if (dafengCategories.Count > 0)
            {
                await _localMatchService.EnrichWithLocalDataAsync(
                    dafengCategories.SelectMany(c => c.Products), vehicleInfo);
            }

            // Step 4: 添加系统消息气泡
            var msg = new VinChatMessage
            {
                IsUser = false,
                VehicleInfo = vehicleInfo,
                PartCategories = dafengCategories,
                Vin = vin
            };
            Messages.Add(msg);
            // 停留在旧结果页时，直接切换到本次查询结果的配件适配列表（默认展示配达丰）
            SyncPartListViewAfterQuery(dafengCategories);

            // Step 5: 检查配达丰各数据源错误
            if (_vinService is CompositeVinQueryService composite && composite.LastQueryErrors.Count > 0)
            {
                var errorParts = composite.LastQueryErrors.Select(kv => $"【{kv.Key}】{kv.Value}");
                Messages.Add(new VinChatMessage { IsUser = false, Text = "部分数据源查询异常: " + string.Join("; ", errorParts) });
                RefreshSourceLoginStatus();
            }
        }
        catch (Exception ex)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = $"查询失败: {ex.Message}" });
            SyncPartListViewAfterQuery(null);
        }
        finally
        {
            IsQuerying = false;
            ScrollToBottom();
        }
    }

    /// <summary>配达丰（318car + 品秀）配件加载：加载全部分页 + 分类合并展示</summary>
    private async Task<List<VinPartCategoryGroup>> LoadDafengPartsAsync(string vin, VinDecodeResult vehicleInfo)
    {
        var firstPage = await _vinService.GetPartCardsAsync(vin, vehicleInfo, 1);
        if (firstPage == null) return [];
        var allCategories = firstPage.Categories;
        if (firstPage.Current < firstPage.Pages)
        {
            for (int page = 2; page <= firstPage.Pages; page++)
            {
                var nextPage = await _vinService.GetPartCardsAsync(vin, vehicleInfo, page);
                if (nextPage == null) break;
                foreach (var cat in nextPage.Categories)
                {
                    var existing = allCategories.FirstOrDefault(c => c.TenantCategoryId == cat.TenantCategoryId);
                    if (existing != null)
                        existing.Products.AddRange(cat.Products);
                    else
                        allCategories.Add(cat);
                }
            }
        }
        // 分类合并展示（转向拉杆球头/控制臂/恒稳减震器总成/四川减震器），本地匹配不受影响
        return MergeDisplayCategories(allCategories);
    }
    /// <summary>按配件编号/型号/名称关键词搜索（不依赖VIN，全库搜索）</summary>
    private async Task QueryByKeywordAsync(string keyword)
    {
        Messages.Add(new VinChatMessage { IsUser = true, Text = keyword });
        VinInput = "";
        ScrollToBottom();

        IsQuerying = true;
        try
        {
            if (_vinService.GetLoggedInSources().Count == 0)
            {
                Messages.Add(new VinChatMessage { IsUser = false, Text = "数据源Token已失效，请重新登录后再查询" });
                RefreshSourceLoginStatus();
                SyncPartListViewAfterQuery(null);
                ScrollToBottom();
                return;
            }

            // 单次最多加载10页（150条），避免过短关键词命中全库时产生大量请求
            const int maxPages = 10;
            var firstPage = await _vinService.SearchByKeywordAsync(keyword, 1);

            if (firstPage == null && _vinService.GetLoggedInSources().Count == 0)
            {
                Messages.Add(new VinChatMessage { IsUser = false, Text = "数据源Token已失效，请重新登录后再查询" });
                RefreshSourceLoginStatus();
                SyncPartListViewAfterQuery(null);
                ScrollToBottom();
                return;
            }

            var allCategories = firstPage?.Categories ?? [];

            if (firstPage != null && firstPage.Current < firstPage.Pages)
            {
                var lastPage = Math.Min(firstPage.Pages, maxPages);
                for (int page = 2; page <= lastPage; page++)
                {
                    var nextPage = await _vinService.SearchByKeywordAsync(keyword, page);
                    if (nextPage == null) break;
                    foreach (var cat in nextPage.Categories)
                    {
                        var existing = allCategories.FirstOrDefault(c => c.TenantCategoryId == cat.TenantCategoryId);
                        if (existing != null)
                            existing.Products.AddRange(cat.Products);
                        else
                            allCategories.Add(cat);
                    }
                }
            }

            if (allCategories.Count == 0)
            {
                Messages.Add(new VinChatMessage { IsUser = false, Text = $"未找到编号/型号/名称包含\"{keyword}\"的配件" });
                SyncPartListViewAfterQuery(null);
                ScrollToBottom();
                return;
            }

            // 分类合并展示（与VIN适配查询同一套合并规则）
            allCategories = MergeDisplayCategories(allCategories);

            // 标记命中的编号（UI高亮），并开启"适配车型"入口（仅编号搜索场景）
            foreach (var card in allCategories.SelectMany(c => c.Products))
            {
                card.IsModelHighlighted = !string.IsNullOrEmpty(card.Model)
                    && card.Model.Contains(keyword, StringComparison.OrdinalIgnoreCase);
                card.ShowAdaptVehicle = true;
            }

            // 本地库存匹配（无车型上下文，跳过车型评分）
            await _localMatchService.EnrichWithLocalDataAsync(allCategories.SelectMany(c => c.Products), null);

            // 编号搜索不依赖车架号，先清空再切页，避免适配页顶部残留上一个车架号的车型信息
            _currentVin = null;
            _currentVehicleInfo = null;

            Messages.Add(new VinChatMessage
            {
                IsUser = false,
                SearchKeyword = keyword,
                PartCategories = allCategories
            });
            // 停留在旧结果页时，直接切换到本次搜索结果的配件适配列表
            SyncPartListViewAfterQuery(allCategories);

            if (_vinService is CompositeVinQueryService composite && composite.LastQueryErrors.Count > 0)
            {
                var errorParts = composite.LastQueryErrors.Select(kv => $"【{kv.Key}】{kv.Value}");
                Messages.Add(new VinChatMessage { IsUser = false, Text = "部分数据源查询异常: " + string.Join("; ", errorParts) });
                RefreshSourceLoginStatus();
            }
        }
        catch (Exception ex)
        {
            Messages.Add(new VinChatMessage { IsUser = false, Text = $"查询失败: {ex.Message}" });
            SyncPartListViewAfterQuery(null);
        }
        finally
        {
            IsQuerying = false;
            ScrollToBottom();
        }
    }

    /// <summary>展开/收起某个配件的适配车型（首次点击时才请求）</summary>
    // ===== 适配页分类合并（2026-12-08 需求：仅改桌面端展示，不影响机器人） =====
    /// <summary>318car 原分类名 → 合并后目标分类名</summary>
    private static readonly Dictionary<string, string> CategoryMergeMap = new(StringComparer.Ordinal)
    {
        ["前平衡杆"] = "稳定杆球头",
        ["后平衡杆"] = "稳定杆球头",
        ["内球头"] = "转向拉杆球头",
        ["外球头"] = "转向拉杆球头",
        ["前控制臂球头"] = "控制臂",
        ["前控制臂"] = "控制臂",
        ["前减振器"] = "恒稳减震器/总成",
        ["后减振器"] = "恒稳减震器/总成",
        ["前减震器"] = "四川减震器",
        ["后减震器"] = "四川减震器",
        ["OPT前减震器"] = "OPT减震器",
        ["OPT后减震器"] = "OPT减震器",
        ["前轮毂轴承"] = "轮毂单元",
        ["前轮毂单元"] = "轮毂单元",
        ["后轮毂单元"] = "轮毂单元",
        ["后轮毂轴承"] = "轮毂单元",
        ["轮胎螺帽"] = "轮毂单元",
        ["轮胎螺杆"] = "轮毂单元",
        ["轮胎螺丝"] = "轮毂单元",
        ["油底壳螺丝"] = "轮毂单元",
        ["后避震修理包"] = "减震器附件",
        ["减震器附件"] = "减震器附件",
        ["平面轴承"] = "减震器附件",
        ["前减振器顶胶"] = "减震器附件",
        ["前平衡杆胶套"] = "稳定杆衬套",
        ["后平衡杆胶套"] = "稳定杆衬套",
        ["稳定杆衬套"] = "稳定杆衬套",
    };

    /// <summary>按产品品牌路由合并目标（分类里混放品牌时兜底），非减振器分类走分类名映射</summary>
    private static string ResolveMergeTarget(string sourceName, VinPartCard card)
    {
        var brand = card.TenantBrandName ?? "";
        switch (sourceName)
        {
            case "前减振器" or "后减振器" or "前减震器" or "后减震器":
                if (brand.Contains("日昭")) return "四川减震器";
                if (brand.Contains("恒稳") || brand.Contains("HW")) return "恒稳减震器/总成";
                break;   // 品牌无法识别时按分类名兜底
            case "前平衡杆" or "后平衡杆":
                if (brand.Contains("携豹")) return "稳定杆球头";
                return sourceName;   // 非携豹不合并，保持原分类
        }
        return CategoryMergeMap[sourceName];
    }

    /// <summary>合并分类内的小分类标签：默认取原分类名；前/后平衡杆按产品名区分（同一分类里混装前后产品）</summary>
    private static string ResolveSubLabel(string sourceName, VinPartCard card)
    {
        if (sourceName is "前平衡杆" or "后平衡杆")
        {
            var text = $"{card.Model} {card.Name}";
            if (text.Contains("后平衡杆")) return "后平衡杆球头";
            if (text.Contains("前平衡杆")) return "前平衡杆球头";
        }
        return sourceName;
    }

    /// <summary>合并同目标分类并保持首次出现顺序，原分类名不在映射表内的不动；
    /// 合并后的卡片带 SubCategory 标签供列表小分类分组展示</summary>
    private static List<VinPartCategoryGroup> MergeDisplayCategories(List<VinPartCategoryGroup> categories)
    {
        if (categories.Count == 0) return categories;

        var result = new List<VinPartCategoryGroup>();
        var mergedIndex = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var cat in categories)
        {
            var name = cat.CategoryName ?? "";
            if (!CategoryMergeMap.ContainsKey(name))
            {
                result.Add(cat);
                continue;
            }

            foreach (var card in cat.Products)
            {
                var target = ResolveMergeTarget(name, card);
                if (!mergedIndex.TryGetValue(target, out var idx))
                {
                    mergedIndex[target] = result.Count;
                    result.Add(new VinPartCategoryGroup
                    {
                        TenantCategoryId = cat.TenantCategoryId,
                        CategoryName = target
                    });
                    idx = result.Count - 1;
                }
                if (target != name)
                    card.SubCategory = ResolveSubLabel(name, card);
                result[idx].Products.Add(card);
            }
        }

        return result;
    }

    /// <summary>配件列表展示：带 SubCategory 的卡片按小分类分组（组间插标题行，标题与分类名相同时省略），
    /// 无标签的直接已匹配优先排序</summary>
    private static List<VinPartCard> BuildPartDisplayList(List<VinPartCard> products, string categoryName)
    {
        if (!products.Any(p => !string.IsNullOrEmpty(p.SubCategory)))
            return products.OrderByDescending(p => p.IsLocalMatched).ToList();

        var groups = new List<KeyValuePair<string, List<VinPartCard>>>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in products)
        {
            var sub = p.SubCategory ?? "";
            if (!index.TryGetValue(sub, out var i))
            {
                index[sub] = groups.Count;
                groups.Add(new(sub, new List<VinPartCard>()));
                i = groups.Count - 1;
            }
            groups[i].Value.Add(p);
        }

        var list = new List<VinPartCard>();
        foreach (var g in groups)
        {
            if (g.Key.Length > 0 && g.Key != categoryName)
                list.Add(new VinPartCard { IsSubHeader = true, SubHeaderName = g.Key });
            list.AddRange(g.Value.OrderByDescending(p => p.IsLocalMatched));
        }
        return list;
    }

    private async void AdaptVehicle_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not VinPartCard card) return;
        e.Handled = true;

        if (fe.Parent is not StackPanel infoPanel) return;
        var box = infoPanel.Children.OfType<Border>().FirstOrDefault(b => b.Name == "adaptBox");
        if (box == null) return;

        // 已加载过则仅切换显隐
        if (box.Tag is true)
        {
            box.Visibility = box.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            return;
        }

        var textBlock = box.Child as TextBlock;
        box.Visibility = Visibility.Visible;
        if (textBlock != null) textBlock.Text = "加载中...";

        try
        {
            var brands = await _vinService.GetAdaptVehiclesAsync(card.Id);
            if (textBlock != null)
            {
                textBlock.Text = brands.Count == 0
                    ? "暂无适配车型数据"
                    : string.Join("\n", brands.Select(b =>
                        $"{b.BrandName}：{string.Join(" / ", b.Vehicles.Select(v => v.DisplayText).Distinct())}"));
            }
            box.Tag = true;
        }
        catch (Exception ex)
        {
            if (textBlock != null) textBlock.Text = $"加载失败: {ex.Message}";
        }
    }

    /// <summary>添加配件到销售明细</summary>
    public void AddPartToSellDetail(VinPartCard card)
    {
        if (!card.IsLocalMatched || card.LocalPartId == null)
        {
            MessageBox.Show("该配件未匹配到本地库存，无法添加", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var sellControl = _mainWindow.GetActiveSellControl();
        if (sellControl == null)
        {
            MessageBox.Show("请先打开销售开单页面后再添加配件", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        VinLocalMatch selected;
        if (card.LocalCandidates.Count > 1)
        {
            var selectDlg = new VinCandidateSelectWindow(card.LocalCandidates, card.Model ?? "");
            selectDlg.Owner = this;
            if (selectDlg.ShowDialog() != true || selectDlg.SelectedItem == null)
                return;
            selected = selectDlg.SelectedItem;
        }
        else
        {
            selected = card.LocalCandidates[0];
        }

        var clientName = sellControl.GetCurrentClientName();
        var sellRepo = App.ServiceProvider.GetRequiredService<ISellRepository>();
        var buyRepo = App.ServiceProvider.GetRequiredService<IBuyRepository>();
        var clientRepo = App.ServiceProvider.GetRequiredService<IClientRepository>();
        var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
        var dlg = new SellEditDialog(
            selected.PartId,
            selected.PartNo ?? "",
            selected.Name ?? "",
            selected.LsPrice,
            selected.PfPrice,
            selected.StockAmount,
            sellRepo, buyRepo, clientRepo, dbFactory,
            clientName,
            selected.CarType ?? "",
            selected.StockAmount == 0);
        dlg.Owner = this;

        if (dlg.ShowDialog() == true && dlg.IsConfirmed)
        {
            sellControl.AddDetailFromVin(
                selected.PartId,
                selected.PartNo ?? "",
                selected.Name ?? "",
                dlg.Price,
                dlg.BillPrice,
                dlg.Amount,
                dlg.CarMark,
                dlg.Cartype,
                dlg.Memo);
        }
    }

    private void BtnAddPart_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is VinPartCard card)
            AddPartToSellDetail(card);
    }

    private void BtnAddPartItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is VinPartCard card)
            AddPartToSellDetail(card);
    }

    private void PartImg_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is VinPartCard card && card.ImgUrlList.Count > 0)
        {
            e.Handled = true;
            var viewer = new VinImageViewerWindow(card.ImgUrlList);
            viewer.Owner = this;
            viewer.Show();
        }
    }

    private void BtnPartSummary_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var msg = fe.DataContext as VinChatMessage;
        if (msg == null) return;
        var hasDafeng = msg.PartCategories is { Count: > 0 };
        // 配达丰无数据时，若已登录宜配网仍可点开适配页切到宜配网标签（宜配网点标签后才按需加载）
        var canYiparts = _yiparts != null && _yiparts.IsLoggedIn && !string.IsNullOrEmpty(msg.Vin);
        if (!hasDafeng && !canYiparts) return;
        // 顶部车架号信息必须取本条消息自带的 VIN/车型，而非 _currentVin（最后一次查询）——
        // 切换车架号后再点旧结果气泡时，二者不一致会导致车型信息张冠李戴
        ShowPartListView(msg.PartCategories ?? [], msg.Vin, msg.VehicleInfo);
    }

    private void ShowPartListView(List<VinPartCategoryGroup> dafengCategories, string? vin, VinDecodeResult? vehicleInfo)
    {
        _currentPartCategories = dafengCategories;
        _isShowingPartList = true;
        _displayedVin = vin;
        _displayedVehicleInfo = vehicleInfo;
        _displayedDafengCategories = dafengCategories ?? [];
        // 配达丰：左侧分类项与右侧显示列表只构建一次，切换标签/分类时直接复用
        _displayListCache.Clear();
        _dafengNavItems = BuildNavItems(_displayedDafengCategories);
        // 宜配网：重置两段式按需加载状态（点标签后才请求品牌列表，绝不预加载）
        _displayedYipartsCtx = null;
        _displayedYipartsLoading = false;
        _displayedYipartsLoaded = false;
        _yipartsNavItems = [];
        _yipartsProductsCache.Clear();

        // 顶部完整车架号信息两行（仅 VIN 查询结果时有；编号搜索时 vin 为空则隐藏）
        // 第一行：车架号 + 品牌系列 + 车型 + 年款；第二行：发动机/排量/底盘号/驱动/变速箱
        txtPartListVin.Inlines.Clear();
        txtPartListVehicle.Inlines.Clear();
        if (!string.IsNullOrEmpty(vin))
        {
            var gray = System.Windows.Media.Brushes.Gray;
            var blue = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x15, 0x65, 0xC0));
            txtPartListVin.Inlines.Add(new System.Windows.Documents.Run("车架号：") { Foreground = gray });

            // 蓝色车架号做成可点击链接：点击复制 VIN 并弹悬浮气泡提示
            var vinLink = new System.Windows.Documents.Hyperlink(
                new System.Windows.Documents.Run(vin) { FontWeight = FontWeights.Bold })
            {
                Foreground = blue,
                TextDecorations = null,
                Cursor = Cursors.Hand,
            };
            vinLink.Click += VinLink_Click;
            txtPartListVin.Inlines.Add(vinLink);
            txtPartListVehicle.Visibility = Visibility.Collapsed;
            if (vehicleInfo is VinDecodeResult v)
            {
                // 完整车型名（品牌+系列/车型去重，如 广汽埃安Aion S PLUS），避免系列与车型重复展示
                var line1 = string.Join("  ", new[] { BuildVehicleDisplayName(v),
                        string.IsNullOrEmpty(v.YearRange) ? "" : $"年款: {v.YearRange}" }
                    .Where(s => !string.IsNullOrEmpty(s)));
                if (line1.Length > 0)
                    txtPartListVin.Inlines.Add(new System.Windows.Documents.Run("　" + line1) { Foreground = gray });

                var line2 = string.Join("  ", new[]
                    {
                        string.IsNullOrEmpty(v.EngineModel) ? "" : $"发动机: {v.EngineModel}",
                        string.IsNullOrEmpty(v.DisplacementWithT) ? "" : $"排量: {v.DisplacementWithT}",
                        string.IsNullOrEmpty(v.ChassisCode4) ? "" : $"底盘号: {v.ChassisCode4}",
                        string.IsNullOrEmpty(v.DriveMode) ? "" : $"驱动: {v.DriveMode}",
                        string.IsNullOrEmpty(v.GearboxType) ? "" : $"变速箱: {v.GearboxType}",
                    }.Where(s => !string.IsNullOrEmpty(s)));
                if (line2.Length > 0)
                {
                    txtPartListVehicle.Text = line2;
                    txtPartListVehicle.Visibility = Visibility.Visible;
                }
            }
            txtPartListVin.Visibility = Visibility.Visible;
        }
        else
        {
            txtPartListVin.Visibility = Visibility.Collapsed;
            txtPartListVehicle.Visibility = Visibility.Collapsed;
        }

        // 复制按钮仅在 VIN 查询结果页显示（编号搜索无车架号信息可复制）
        btnCopyPartList.Visibility = string.IsNullOrEmpty(vin) ? Visibility.Collapsed : Visibility.Visible;
        // 配达丰 / 宜配网 标签栏：仅 VIN 查询结果页显示（编号搜索隐藏），默认展示配达丰
        partGroupTabBar.Visibility = string.IsNullOrEmpty(vin) ? Visibility.Collapsed : Visibility.Visible;

        SelectPartGroup(GroupDafeng);
        partListPanel.Visibility = Visibility.Visible;
    }

    /// <summary>配达丰：按分类列表构建左侧导航项（含"全部"）</summary>
    private static List<VinCategoryNavItem> BuildNavItems(List<VinPartCategoryGroup> categories)
    {
        var all = categories.SelectMany(c => c.Products).ToList();
        var allMatched = all.Count(p => p.IsLocalMatched);
        var items = new List<VinCategoryNavItem>
        {
            new() { DisplayName = $"全部 ({allMatched}/{all.Count})", Products = all }
        };
        foreach (var cat in categories)
        {
            var matched = cat.Products.Count(p => p.IsLocalMatched);
            items.Add(new VinCategoryNavItem
            {
                DisplayName = $"{cat.CategoryName} ({matched}/{cat.Products.Count})",
                Products = cat.Products
            });
        }
        return items;
    }

    /// <summary>切换配件适配页数据源标签（配达丰 / 宜配网）</summary>
    private void SelectPartGroup(string group)
    {
        _activePartGroup = string.Equals(group, YipartsDataSource.YipartsSourceName, StringComparison.Ordinal)
            ? YipartsDataSource.YipartsSourceName
            : GroupDafeng;
        UpdatePartGroupTabStyles();

        if (_activePartGroup == YipartsDataSource.YipartsSourceName)
        {
            SelectYipartsGroup();
            return;
        }

        var navItems = _dafengNavItems;
        var all = navItems.Count > 0 ? navItems[0].Products : [];
        if (!ReferenceEquals(lstPartCategories.ItemsSource, navItems))
            lstPartCategories.ItemsSource = navItems;
        lstPartCategories.SelectedIndex = 0;
        // ItemsSource 未变且原本就选中 0 时不会触发 SelectionChanged，这里显式刷新右侧
        ShowCategoryItems(navItems.Count > 0 ? navItems[0] : null);

        if (all.Count == 0)
            txtPartListSummary.Text = "配达丰暂无配件数据";
        else
            txtPartListSummary.Text = $"{_activePartGroup} 共 {all.Count} 个配件，已匹配 {all.Count(p => p.IsLocalMatched)} 个本地库存";
    }

    #region 宜配网两段式按需加载

    /// <summary>宜配网标签：未登录提示；未加载过则首次点标签时拉中国品牌列表；已加载则显示品牌列表</summary>
    private void SelectYipartsGroup()
    {
        if (_yiparts == null || !_yiparts.IsLoggedIn)
        {
            ResetPartCategoryList();
            txtPartListSummary.Text = "宜配网未登录，请先在登录页登录宜配网数据源";
            return;
        }
        if (string.IsNullOrEmpty(_displayedVin))
        {
            ResetPartCategoryList();
            txtPartListSummary.Text = "宜配网暂不支持按编号搜索";
            return;
        }
        if (!_displayedYipartsLoaded && !_displayedYipartsLoading)
        {
            _ = LoadYipartsBrandsAsync(_displayedVin);
            return;
        }
        RenderYipartsBrandList();
    }

    private void ResetPartCategoryList()
    {
        lstPartCategories.ItemsSource = new List<VinCategoryNavItem>();
        ShowCategoryItems(null);
    }

    private void RenderYipartsBrandList()
    {
        if (_displayedYipartsLoading)
        {
            ResetPartCategoryList();
            txtPartListSummary.Text = "宜配网正在加载中国品牌...";
            return;
        }
        if (_yipartsNavItems.Count == 0)
        {
            ResetPartCategoryList();
            txtPartListSummary.Text = "宜配网暂无数据（该车型在传动系统/转向系统/前后桥下无中国品牌配件）";
            return;
        }
        if (!ReferenceEquals(lstPartCategories.ItemsSource, _yipartsNavItems))
            lstPartCategories.ItemsSource = _yipartsNavItems;
        // 不自动选中品牌（避免额外请求），由用户点击左侧品牌
        lstPartCategories.SelectedIndex = -1;
        ShowCategoryItems(null);
        txtPartListSummary.Text = $"宜配网 中国品牌共 {_yipartsNavItems.Count} 个，请在左侧选择品牌查看配件";
    }

    /// <summary>首次进入宜配网标签：VIN解码(1请求) + 分类树/中国品牌列表(2请求，有缓存)；不查任何品牌商品</summary>
    private async Task LoadYipartsBrandsAsync(string vin)
    {
        if (_yiparts == null) return;
        _displayedYipartsLoading = true;
        RenderYipartsBrandList();
        try
        {
            // 配达丰的车型信息不含宜配网 mod3Id，这里由宜配网自己解码一次（1请求）
            var yVehicle = await _yiparts.DecodeVinAsync(vin);
            YipartsBrandList? list = null;
            if (yVehicle != null)
                list = await _yiparts.GetChinaBrandListAsync(vin, yVehicle);

            if (!_isShowingPartList || !string.Equals(_displayedVin, vin, StringComparison.Ordinal))
                return; // 页面已切走，丢弃结果

            _displayedYipartsLoading = false;
            if (list == null)
            {
                _displayedYipartsLoaded = false;
                _displayedYipartsCtx = null;
                _yipartsNavItems = [];
                if (_activePartGroup == YipartsDataSource.YipartsSourceName)
                {
                    ResetPartCategoryList();
                    txtPartListSummary.Text = $"宜配网加载失败：{_yiparts.LastError ?? "未知错误"}（可重新点击宜配网标签重试）";
                }
                return;
            }

            _displayedYipartsCtx = list;
            _displayedYipartsLoaded = true;
            _yipartsNavItems = list.Brands
                .Select(b => new VinCategoryNavItem
                {
                    DisplayName = string.IsNullOrEmpty(b.Name) ? b.ShopId : b.Name,
                    Tag = b
                })
                .ToList();
            _yipartsProductsCache.Clear();

            if (_isShowingPartList && string.Equals(_displayedVin, vin, StringComparison.Ordinal)
                && _activePartGroup == YipartsDataSource.YipartsSourceName)
                RenderYipartsBrandList();
        }
        catch (Exception ex)
        {
            _displayedYipartsLoading = false;
            _displayedYipartsLoaded = false;
            if (_isShowingPartList && string.Equals(_displayedVin, vin, StringComparison.Ordinal)
                && _activePartGroup == YipartsDataSource.YipartsSourceName)
            {
                ResetPartCategoryList();
                txtPartListSummary.Text = $"宜配网加载失败：{ex.Message}";
            }
        }
    }

    /// <summary>点左侧某中国品牌：加载该品牌在三大分类下的商品（1 个请求，有缓存）并显示</summary>
    private void ShowYipartsBrandProducts(YipartsBrand brand)
    {
        if (_yipartsProductsCache.TryGetValue(brand.ShopId, out var cached))
        {
            icPartItems.ItemsSource = BuildPartDisplayList(cached, "");
            txtPartListSummary.Text = $"宜配网 · {brand.Name} 共 {cached.Count} 个配件";
            return;
        }
        icPartItems.ItemsSource = null;
        txtPartListSummary.Text = $"宜配网 · {brand.Name} 正在加载配件...";
        _ = LoadYipartsBrandProductsAsync(brand);
    }

    private async Task LoadYipartsBrandProductsAsync(YipartsBrand brand)
    {
        var ctx = _displayedYipartsCtx;
        if (ctx == null || _yiparts == null) return;
        var vin = _displayedVin;
        try
        {
            var products = await _yiparts.GetBrandProductsAsync(ctx, brand);
            if (!_isShowingPartList || !string.Equals(_displayedVin, vin, StringComparison.Ordinal)
                || !ReferenceEquals(_displayedYipartsCtx, ctx))
                return; // 页面/车型已切换，丢弃结果（已写入数据源缓存，下次点品牌秒出）

            if (products == null)
            {
                if (_activePartGroup == YipartsDataSource.YipartsSourceName)
                    txtPartListSummary.Text = $"宜配网 · {brand.Name} 加载失败：{_yiparts.LastError ?? "未知错误"}";
                return;
            }
            _yipartsProductsCache[brand.ShopId] = products;
            var selected = (lstPartCategories.SelectedItem as VinCategoryNavItem)?.Tag as YipartsBrand;
            if (_activePartGroup == YipartsDataSource.YipartsSourceName && selected?.ShopId == brand.ShopId)
            {
                icPartItems.ItemsSource = BuildPartDisplayList(products, "");
                txtPartListSummary.Text = $"宜配网 · {brand.Name} 共 {products.Count} 个配件";
            }
        }
        catch (Exception ex)
        {
            if (_isShowingPartList && string.Equals(_displayedVin, vin, StringComparison.Ordinal))
                txtPartListSummary.Text = $"宜配网 · {brand.Name} 加载失败：{ex.Message}";
        }
    }

    #endregion

    /// <summary>配达丰：右侧显示指定分类的配件列表（按分类缓存显示顺序，避免切换时反复重排）</summary>
    private void ShowCategoryItems(VinCategoryNavItem? item)
    {
        if (item == null)
        {
            icPartItems.ItemsSource = null;
            return;
        }
        if (!_displayListCache.TryGetValue(item, out var display))
        {
            // DisplayName 形如 "减震器附件 (5/6)"，截掉计数后缀取纯分类名
            var catName = item.DisplayName;
            var idx = catName.LastIndexOf(" (");
            if (idx > 0) catName = catName[..idx];
            display = BuildPartDisplayList(item.Products, catName);
            _displayListCache[item] = display;
        }
        icPartItems.ItemsSource = display;
    }

    private void UpdatePartGroupTabStyles()
    {
        void Apply(Button btn, bool active)
        {
            btn.Background = active
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x21, 0x96, 0xF3))
                : System.Windows.Media.Brushes.Transparent;
            btn.Foreground = active
                ? System.Windows.Media.Brushes.White
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0x55, 0x55));
            btn.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        }
        Apply(btnTabDafeng, _activePartGroup != YipartsDataSource.YipartsSourceName);
        Apply(btnTabYiparts, _activePartGroup == YipartsDataSource.YipartsSourceName);
    }

    private void PartGroupTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string group)
            SelectPartGroup(group);
    }    /// <summary>复制按钮：Win32 剪贴板复制车架号信息 + 当前选中分类的配件清单</summary>
    private void BtnCopyPartList_Click(object sender, RoutedEventArgs e)
    {
        var text = BuildCopyText();
        if (string.IsNullOrEmpty(text)) return;

        WinClipboard.SetText(text);

        // 按钮短暂显示"已复制"反馈
        if (sender is Button btn)
        {
            btn.Content = "已复制";
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            timer.Tick += (s, ev) => { btn.Content = "复制"; timer.Stop(); };
            timer.Start();
        }
    }

    /// <summary>点击蓝色车架号：复制 17 位 VIN 并弹出"车架号已复制"悬浮气泡</summary>
    private void VinLink_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_displayedVin)) return;
        WinClipboard.SetText(_displayedVin);
        ShowCopyHint(txtPartListVin, "车架号已复制");
        e.Handled = true;
    }

    /// <summary>悬浮气泡提示（复用单例，1.5 秒自动关闭）</summary>
    private System.Windows.Controls.Primitives.Popup? _copyHintPopup;
    private System.Windows.Threading.DispatcherTimer? _copyHintTimer;

    private void ShowCopyHint(System.Windows.FrameworkElement target, string text)
    {
        if (_copyHintPopup == null)
        {
            _copyHintPopup = new System.Windows.Controls.Primitives.Popup
            {
                Placement = System.Windows.Controls.Primitives.PlacementMode.Top,
                AllowsTransparency = true,
                StaysOpen = true,
            };
            var border = new System.Windows.Controls.Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2E, 0x7D, 0x32)),
                CornerRadius = new System.Windows.CornerRadius(4),
                Padding = new System.Windows.Thickness(12, 6, 12, 6),
            };
            border.Child = new System.Windows.Controls.TextBlock
            {
                Text = text,
                Foreground = System.Windows.Media.Brushes.White,
                FontSize = 12,
            };
            _copyHintPopup.Child = border;
            _copyHintTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            _copyHintTimer.Tick += (s, ev) =>
            {
                _copyHintTimer!.Stop();
                _copyHintPopup!.IsOpen = false;
            };
        }

        _copyHintPopup.PlacementTarget = target;
        _copyHintPopup.IsOpen = false;
        _copyHintPopup.IsOpen = true;
        _copyHintTimer!.Stop();
        _copyHintTimer.Start();
    }

    /// <summary>
    /// 组装完整车型名：品牌 + 系列/车型去重。车型(Models)已包含系列(Series)时只显示车型，
    /// 避免出现「广汽埃安 Aion Aion S PLUS」这类重复；车型为空回退系列。
    /// </summary>
    private static string BuildVehicleDisplayName(VinDecodeResult v)
    {
        var series = v.Series ?? "";
        var models = v.Models ?? "";

        var modelPart = models;
        if (string.IsNullOrEmpty(modelPart))
        {
            modelPart = series;
        }
        else if (!string.IsNullOrEmpty(series) && !models.StartsWith(series, StringComparison.Ordinal))
        {
            modelPart = series + models;
        }

        return $"{v.Brand}{modelPart}";
    }

    /// <summary>
    /// 组装复制文本：车架号信息三行 + 分隔线 + 选中分类的配件清单（选「全部」时仅车架号信息）。
    /// 空字段自动省略。
    /// </summary>
    private string? BuildCopyText()
    {
        if (_displayedVehicleInfo is not VinDecodeResult v || string.IsNullOrEmpty(_displayedVin)) return null;

        var lines = new List<string> { $"车架号:{_displayedVin}" };

        // 第二行：完整车型名（品牌+系列/车型去重，如 广汽埃安Aion S PLUS） + 年款
        var line2 = string.Join(" ", new[]
        {
            BuildVehicleDisplayName(v),
            string.IsNullOrEmpty(v.YearRange) ? "" : $"年款:{v.YearRange}",
        }.Where(s => !string.IsNullOrEmpty(s)));
        if (line2.Length > 0) lines.Add(line2);

        // 第三行：发动机 / 排量 / 底盘号 / 驱动 / 变速箱
        var line3 = string.Join(" ", new[]
            {
                string.IsNullOrEmpty(v.EngineModel) ? "" : $"发动机:{v.EngineModel}",
                string.IsNullOrEmpty(v.DisplacementWithT) ? "" : $"排量:{v.DisplacementWithT}",
                string.IsNullOrEmpty(v.ChassisCode4) ? "" : $"底盘号:{v.ChassisCode4}",
                string.IsNullOrEmpty(v.DriveMode) ? "" : $"驱动:{v.DriveMode}",
                string.IsNullOrEmpty(v.GearboxType) ? "" : $"变速箱:{v.GearboxType}",
            }.Where(s => !string.IsNullOrEmpty(s)));
        if (line3.Length > 0) lines.Add(line3);

        // 选中具体分类（支持 Shift/Ctrl 多选，非「全部」）时追加分隔线 + 各分类配件清单
        var selectedCats = lstPartCategories.SelectedItems.OfType<VinCategoryNavItem>()
            .Where(i => i.Products.Count > 0 && !i.DisplayName.StartsWith("全部"))
            .ToList();
        if (selectedCats.Count > 0)
        {
            lines.Add("-------------------------------");
            for (int i = 0; i < selectedCats.Count; i++)
            {
                var item = selectedCats[i];

                // DisplayName 形如 "半轴 (3/5)"，截掉计数后缀取分类名
                var name = item.DisplayName;
                var idx = name.LastIndexOf(" (");
                if (idx > 0) name = name[..idx];

                lines.Add($"*********{name}*********");
                foreach (var p in item.Products)
                {
                    var partLine = string.Join(" ", new[]
                        {
                            p.Model ?? "",
                            p.Name ?? "",
                            p.InstallationLocation ?? "",
                        }.Where(s => !string.IsNullOrEmpty(s)));
                    if (partLine.Length > 0) lines.Add(partLine);
                }
                if (i < selectedCats.Count - 1) lines.Add("");   // 分类块之间空行分隔
            }
            lines.Add("");
            lines.Add("『请核实车架号与实车是否一致，适配数据仅供参考，如有差异请及时反馈』");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private void BackToChatView()
    {
        if (!_isShowingPartList) return;
        _isShowingPartList = false;
        partListPanel.Visibility = Visibility.Collapsed;
    }

    private void BtnPartListBack_Click(object sender, RoutedEventArgs e)
    {
        BackToChatView();
    }

    /// <summary>
    /// 查询结束时同步视图：若窗口正停留在旧的配件适配列表页，先切回聊天视图；
    /// 本次查询有结果时直接进入新结果的配件适配列表，无需手动点返回再找新消息。
    /// </summary>
    private void SyncPartListViewAfterQuery(List<VinPartCategoryGroup>? categories)
    {
        if (!_isShowingPartList) return;
        BackToChatView();
        if (categories != null && categories.Count > 0)
            ShowPartListView(categories, _currentVin, _currentVehicleInfo);
    }

    /// <summary>
    /// 拦截分类点击：Shift（或 Shift+Ctrl 等）交给 Multiple 模式原生 toggle（加入/移出选中）；
    /// 无 Shift 的点击（含 Ctrl，Ctrl 不再有特殊行为）替换为仅选中该分类。
    /// </summary>
    private void LstPartCategories_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var container = ItemsControl.ContainerFromElement(lstPartCategories, e.OriginalSource as DependencyObject) as ListBoxItem;
        if (container == null) return;
        if (container.DataContext is not VinCategoryNavItem item) return;

        // 宜配网标签下左侧是中国品牌（单选即可），不启用 Shift 多选
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift
            && _activePartGroup != YipartsDataSource.YipartsSourceName)
            return;   // 放行：Multiple 模式原生点击 toggle

        e.Handled = true;
        _syncingCategorySelection = true;
        try
        {
            lstPartCategories.SelectedItems.Clear();
            lstPartCategories.SelectedItems.Add(item);
        }
        finally { _syncingCategorySelection = false; }
    }

    private bool _syncingCategorySelection;

    private void LstPartCategories_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingCategorySelection)
        {
            // 延迟到 ListBox 完成本次内部选区更新之后再移除「全部」，避免与进行中的选择操作冲突
            Dispatcher.BeginInvoke(new Action(EnforceAllExclusiveSelection),
                System.Windows.Threading.DispatcherPriority.Background);
        }

        // 宜配网标签：左侧是 中国品牌 列表，点品牌才按需加载该品牌商品
        if (_activePartGroup == YipartsDataSource.YipartsSourceName)
        {
            var brandItem = lstPartCategories.SelectedItems.OfType<VinCategoryNavItem>()
                .LastOrDefault(i => i.Tag is YipartsBrand);
            if (brandItem?.Tag is YipartsBrand brand)
                ShowYipartsBrandProducts(brand);
            else
                ShowCategoryItems(null);
            return;
        }

        // 显示：优先最后一个非「全部」选中项（enforce 前的即时反馈），仅选「全部」时显示全部
        var item = lstPartCategories.SelectedItems.OfType<VinCategoryNavItem>()
            .LastOrDefault(i => !i.DisplayName.StartsWith("全部"))
            ?? lstPartCategories.SelectedItem as VinCategoryNavItem;
        ShowCategoryItems(item);
    }

    /// <summary>「全部」为独占项：Shift toggle 多选中包含「全部」时自动取消其选中，仅保留具体分类</summary>
    private void EnforceAllExclusiveSelection()
    {
        if (_syncingCategorySelection) return;
        if (lstPartCategories.SelectedItems.Count <= 1) return;

        var allItem = lstPartCategories.Items.OfType<VinCategoryNavItem>()
            .FirstOrDefault(i => i.DisplayName.StartsWith("全部"));
        if (allItem == null || !lstPartCategories.SelectedItems.Contains(allItem)) return;

        _syncingCategorySelection = true;
        try
        {
            lstPartCategories.SelectedItems.Remove(allItem);
            // 注意：此处禁止对 SelectedItem 赋值——多选 ListBox 下 SelectedItem 是单选语义，
            // 赋值会清空其他选中项（Shift 选区塌缩成单项的根因）；
            // 右侧显示由 SelectionChanged 里 LastOrDefault(非全部) 逻辑保证指向最后点击的分类
        }
        finally { _syncingCategorySelection = false; }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isShowingPartList)
        {
            e.Handled = true;
            BackToChatView();
        }
    }

    public async void QueryFromExternal(string vin)
    {
        VinInput = vin;
        Activate();
        await QueryVinAsync();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ScrollToBottom()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (FindName("scrollViewer") is ScrollViewer sv)
                sv.ScrollToEnd();
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    #endregion
}
