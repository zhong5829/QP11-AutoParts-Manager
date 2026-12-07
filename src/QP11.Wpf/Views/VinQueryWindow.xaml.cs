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
}

public partial class VinQueryWindow : Window, INotifyPropertyChanged
{
    private readonly IVinQueryService _vinService;
    private readonly IVinLocalMatchService _localMatchService;
    private readonly MainWindow _mainWindow;

    // 配件列表视图状态
    private bool _isShowingPartList;
    private List<VinPartCategoryGroup>? _currentPartCategories;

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

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public VinQueryWindow(IVinQueryService vinService, IVinLocalMatchService localMatchService, MainWindow mainWindow)
    {
        InitializeComponent();
        _vinService = vinService;
        _localMatchService = localMatchService;
        _mainWindow = mainWindow;

        InitializeSourceLoginItems();
        _vinService.SourceStatusChanged += OnSourceStatusChanged;

        DataContext = this;
        Loaded += VinQueryWindow_Loaded;
    }

    private async void VinQueryWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await _vinService.StartupRefreshAsync();
        RefreshSourceLoginStatus();

        if (IsLoggedIn)
            txtVinInput.Focus();
    }

    #region 登录

    private void OnSourceStatusChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() => RefreshSourceLoginStatus());
    }

    private void RefreshSourceLoginStatus()
    {
        var allSources = _vinService.GetAllSources();
        var loggedInSources = _vinService.GetLoggedInSources();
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
        var loggedInSources = _vinService.GetLoggedInSources();
        var loggedInNames = loggedInSources.Select(s => s.SourceName).ToHashSet();
        var lastPhone = LoadLastPhone();

        _sourceLoginItems.Add(new VinSourceLoginItem
        {
            SourceName = "318car",
            Phone = lastPhone,
            IsSourceLoggedIn = loggedInNames.Contains("318car")
        });

        if (_vinService is CompositeVinQueryService composite)
        {
            _sourceLoginItems.Add(new VinSourceLoginItem
            {
                SourceName = "品秀",
                Phone = lastPhone,
                IsSourceLoggedIn = loggedInNames.Contains("品秀")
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
                var ok = await _vinService.SendSourceSmsAsync(item.SourceName, item.Phone);
                item.LoginStatus = ok ? "验证码已发送" : "发送失败";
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
                var ok = await _vinService.LoginSourceAsync(item.SourceName, item.Phone, item.SmsCode);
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
                    item.LoginStatus = "登录失败，请检查验证码";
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
        if (_currentVehicleInfo is not VinDecodeResult v || string.IsNullOrEmpty(v.Brand)) return;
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
            var loggedInSources = _vinService.GetLoggedInSources();
            if (loggedInSources.Count == 0)
            {
                Messages.Add(new VinChatMessage { IsUser = false, Text = "数据源Token已失效，请重新登录后再查询" });
                RefreshSourceLoginStatus();
                SyncPartListViewAfterQuery(null);
                ScrollToBottom();
                return;
            }

            // Step 1: VIN解码
            var vehicleInfo = await _vinService.DecodeVinAsync(vin);
            if (vehicleInfo == null)
            {
                var stillLoggedIn = _vinService.GetLoggedInSources();
                if (stillLoggedIn.Count == 0)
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

            // Step 2: 获取适配配件（自动加载所有页）
            var firstPage = await _vinService.GetPartCardsAsync(vin, vehicleInfo, 1);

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

            // Step 3: 匹配本地库存（委托给VinLocalMatchService）
            if (allCategories.Count > 0)
            {
                await _localMatchService.EnrichWithLocalDataAsync(allCategories.SelectMany(c => c.Products), vehicleInfo);
            }

            // Step 4: 添加系统消息气泡
            var msg = new VinChatMessage
            {
                IsUser = false,
                VehicleInfo = vehicleInfo,
                PartCategories = allCategories,
                Vin = vin
            };
            Messages.Add(msg);
            // 停留在旧结果页时，直接切换到本次查询结果的配件适配列表
            SyncPartListViewAfterQuery(allCategories);

            // Step 5: 检查各数据源错误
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

            // 标记命中的编号（UI高亮），并开启"适配车型"入口（仅编号搜索场景）
            foreach (var card in allCategories.SelectMany(c => c.Products))
            {
                card.IsModelHighlighted = !string.IsNullOrEmpty(card.Model)
                    && card.Model.Contains(keyword, StringComparison.OrdinalIgnoreCase);
                card.ShowAdaptVehicle = true;
            }

            // 本地库存匹配（无车型上下文，跳过车型评分）
            await _localMatchService.EnrichWithLocalDataAsync(allCategories.SelectMany(c => c.Products), null);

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

            _currentVin = null;
            _currentVehicleInfo = null;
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
        if (msg?.PartCategories == null || msg.PartCategories.Count == 0) return;
        ShowPartListView(msg.PartCategories);
    }

    private void ShowPartListView(List<VinPartCategoryGroup> categories)
    {
        _currentPartCategories = categories;
        _isShowingPartList = true;

        // 顶部完整车架号信息两行（仅 VIN 查询结果时有；编号搜索时 _currentVin 为空则隐藏）
        // 第一行：车架号 + 品牌系列 + 车型 + 年款；第二行：发动机/排量/底盘号/驱动/变速箱
        txtPartListVin.Inlines.Clear();
        txtPartListVehicle.Inlines.Clear();
        if (!string.IsNullOrEmpty(_currentVin))
        {
            var gray = System.Windows.Media.Brushes.Gray;
            var blue = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x15, 0x65, 0xC0));
            txtPartListVin.Inlines.Add(new System.Windows.Documents.Run("车架号：") { Foreground = gray });
            txtPartListVin.Inlines.Add(new System.Windows.Documents.Run(_currentVin)
            {
                Foreground = blue,
                FontWeight = FontWeights.Bold
            });
            txtPartListVehicle.Visibility = Visibility.Collapsed;
            if (_currentVehicleInfo is VinDecodeResult v)
            {
                var line1 = string.Join("  ", new[] { v.Brand, v.Series, v.Models,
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

        var all = categories.SelectMany(c => c.Products).ToList();
        var allMatched = all.Count(p => p.IsLocalMatched);

        lstPartCategories.Items.Clear();
        lstPartCategories.Items.Add(new VinCategoryNavItem
        {
            DisplayName = $"全部 ({allMatched}/{all.Count})",
            Products = all
        });
        foreach (var cat in categories)
        {
            var matched = cat.Products.Count(p => p.IsLocalMatched);
            lstPartCategories.Items.Add(new VinCategoryNavItem
            {
                DisplayName = $"{cat.CategoryName} ({matched}/{cat.Products.Count})",
                Products = cat.Products
            });
        }
        lstPartCategories.SelectedIndex = 0;

        txtPartListSummary.Text = $"共 {all.Count} 个配件，已匹配 {allMatched} 个本地库存";
        partListPanel.Visibility = Visibility.Visible;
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
            ShowPartListView(categories);
    }

    private void LstPartCategories_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isShowingPartList) return;
        if (lstPartCategories.SelectedItem is VinCategoryNavItem item)
        {
            icPartItems.ItemsSource = item.Products
                .OrderByDescending(p => p.IsLocalMatched)
                .ToList();
        }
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
