using System;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using QP11.Core.Entities;
using QP11.Core.Interfaces;
using QP11.Services.Update;

namespace QP11.Wpf.Views;

public partial class SettingsWindow : Window
{
    private readonly IDatabaseInfoService _dbInfoService;

    public SettingsWindow(IDatabaseInfoService dbInfoService)
    {
        _dbInfoService = dbInfoService;
        InitializeComponent();
        cboProvider.SelectedIndex = _dbInfoService.Provider.Equals("Odbc", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        LoadCompanyInfo();
        LoadWechatBotConfig();
        InitBotControls();
        txtCurrentVer.Text = $"当前版本：v{UpdateService.GetCurrentVersion()}";
    }

    #region 机器人运行控制（启动/停止/群列表）

    private DispatcherTimer? _botStatusTimer;
    private bool _awaitingStart;
    private DateTime _startedAt;
    private string _hookDllPath = "";
    private const int DefaultHookApiPort = 30001;
    private const int DefaultHookCallbackPort = 18998;

    private string BotSetting(string key)
        => App.ServiceProvider.GetRequiredService<IConfiguration>()[$"WechatBot:{key}"] ?? "";

    private string[] SavedWatchGroups()
        => App.ServiceProvider.GetRequiredService<IConfiguration>()
               .GetSection("WechatBot:WatchGroups").Get<string[]>() ?? Array.Empty<string>();

    private void InitBotControls()
    {
        var dir = BotSetting("BotDir");
        txtBotDir.Text = string.IsNullOrWhiteSpace(dir)
            ? Path.Combine(AppContext.BaseDirectory, "bot") : dir;
        var py = BotSetting("PythonExe");
        txtPythonExe.Text = string.IsNullOrWhiteSpace(py) ? "python" : py;

        var saved = SavedWatchGroups();
        LoadGroupCheckboxes(saved.Select(v => new BotSession { Id = v, Name = v }), new HashSet<string>(saved));

        _botStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _botStatusTimer.Tick += (_, _) => UpdateBotStatus();
        _botStatusTimer.Start();
        UpdateBotStatus();
    }

    private sealed class BotSession
    {
        public string Id = "";
        public string Name = "";
    }

    /// <summary>重建群列表勾选框；Tag 存会话 id（群改名不受影响），界面显示群名。</summary>
    private void LoadGroupCheckboxes(IEnumerable<BotSession> sessions, ISet<string> checkedSet)
    {
        pnlGroups.Children.Clear();
        foreach (var s in sessions
                     .Where(s => !string.IsNullOrWhiteSpace(s.Id))
                     .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
                     .Select(g => g.First()))
        {
            pnlGroups.Children.Add(new CheckBox
            {
                Content = string.IsNullOrWhiteSpace(s.Name) ? s.Id : s.Name,
                Tag = s.Id,
                // 兼容旧配置里存的是群名：名称也被勾选过就勾上
                IsChecked = checkedSet.Contains(s.Id) || checkedSet.Contains(s.Name),
                Margin = new Thickness(0, 2, 0, 2),
            });
        }
    }

    private List<string> CheckedGroups()
        => pnlGroups.Children.OfType<CheckBox>()
            .Where(cb => cb.IsChecked == true && cb.Tag is string)
            .Select(cb => (string)cb.Tag)
            .ToList();

    private void UpdateBotStatus()
    {
        var running = false;
        var pid = 0;
        try
        {
            var pidFile = Path.Combine(txtBotDir.Text.Trim(), "run.pid");
            if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out pid))
            {
                using var p = Process.GetProcessById(pid);
                running = !p.HasExited;
            }
        }
        catch { running = false; }

        txtBotStatus.Text = running ? $"运行中（PID {pid}）" : "未运行";
        txtBotStatus.Foreground = running ? Brushes.Green : Brushes.Gray;
        btnBotStart.IsEnabled = !running;
        btnBotStop.IsEnabled = running;

        if (running && _awaitingStart)
        {
            _awaitingStart = false;
            // 仅当仍在显示启动提示时才覆盖，避免打断“刷新群列表”等操作的结果
            if (txtGroupHint.Text.StartsWith("启动中", StringComparison.Ordinal))
                txtGroupHint.Text = "机器人运行中（监听群变更 1 分钟内生效）";
        }
        else if (!running && _awaitingStart && (DateTime.Now - _startedAt).TotalSeconds > 20)
        {
            _awaitingStart = false;
            txtGroupHint.Text = "启动失败或已退出，请查看 bot\\logs\\vinbot.log";
        }
    }

    private (string python, string botDir, string script)? ResolveBotPaths()
    {
        var dir = txtBotDir.Text.Trim();
        var script = Path.Combine(dir, "wechat_vin_bot.py");
        if (!File.Exists(script))
        {
            MessageBox.Show($"找不到机器人脚本：\n{script}\n\n请检查“机器人目录”。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        var python = string.IsNullOrWhiteSpace(txtPythonExe.Text) ? "python" : txtPythonExe.Text.Trim();
        return (python, dir, script);
    }

    private void BtnBotStart_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ResolveBotPaths() is not { } paths) return;

            // 1) 微信客户端：填写地址优先，其次运行中的进程/常见安装路径
            var wechatExe = ResolveWeChatExe(showError: true);
            if (string.IsNullOrWhiteSpace(wechatExe)) return;
            var clientDir = Path.GetDirectoryName(wechatExe);
            if (string.IsNullOrWhiteSpace(clientDir)) return;

            // 2) 未注入 version.dll 时，先提示注入
            if (!File.Exists(Path.Combine(clientDir, "version.dll")))
            {
                var r = MessageBox.Show(
                    $"客户端目录未发现 version.dll：\n{clientDir}\n\n是否现在一键注入？",
                    "Hook 未注入", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (r != MessageBoxResult.Yes || !InjectHook(clientDir)) return;
            }

            // 3) 同步 hook.client_dir 到机器人 config.json（文件队列需要）
            var (apiPort, callbackPort) = HookPorts(paths.botDir);
            SyncHookClientDir(paths.botDir, clientDir, apiPort, callbackPort);

            // 4) 微信未运行时，带 Hook 参数启动
            if (Process.GetProcessesByName("Weixin").Length == 0)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = wechatExe,
                    Arguments = $"StartPort={apiPort} RecvType=1 CallBackURL=http://127.0.0.1:{callbackPort}/recv",
                    WorkingDirectory = clientDir,
                    UseShellExecute = true,
                });
                txtHookHint.Text = $"已启动微信（端口 {apiPort}，回调 {callbackPort}）";
                Serilog.Log.Information("已带 Hook 参数启动微信: {Exe} StartPort={Api} Callback={Cb}",
                    wechatExe, apiPort, callbackPort);
            }
            else
            {
                txtHookHint.Text = "微信已在运行：请完全退出微信后重新点“启动机器人”（需带 Hook 参数启动）";
                Serilog.Log.Warning("微信已在运行，跳过启动；请退出微信后重试以带 Hook 参数启动");
            }

            // 5) 启动机器人（Hook 暂时不可用时机器人会自动重试）
            var psi = new ProcessStartInfo
            {
                FileName = paths.python,
                Arguments = $"-E \"{paths.script}\"",
                WorkingDirectory = paths.botDir,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            Process.Start(psi);
            _awaitingStart = true;
            _startedAt = DateTime.Now;
            txtGroupHint.Text = "启动中，等待初始化...";
            Serilog.Log.Information("已启动微信机器人: {Dir}", paths.botDir);
            _ = Task.Delay(2000).ContinueWith(_ => Dispatcher.Invoke(UpdateBotStatus));
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "启动微信机器人失败");
            MessageBox.Show($"启动失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static readonly string[] CommonWeChatPaths =
    {
        @"D:\weixin\Weixin.exe",
        @"C:\Program Files\Tencent\Weixin\Weixin.exe",
        @"C:\Program Files (x86)\Tencent\Weixin\Weixin.exe",
    };

    /// <summary>解析微信客户端 exe：填写值 → 运行中进程 → 常见安装路径。</summary>
    private string? ResolveWeChatExe(bool showError)
    {
        var text = txtWeChatExe.Text.Trim();
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                if (File.Exists(text)) return text;
                var asDir = Path.Combine(text, "Weixin.exe");
                if (File.Exists(asDir)) return asDir;
            }
            catch { /* 非法路径 */ }
        }

        foreach (var p in Process.GetProcessesByName("Weixin"))
        {
            try
            {
                var f = p.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(f) && File.Exists(f)) return f;
            }
            catch { /* 权限不足，忽略 */ }
        }

        foreach (var p in CommonWeChatPaths)
            if (File.Exists(p)) return p;

        if (showError)
            MessageBox.Show("请先填写微信客户端地址（Weixin.exe 完整路径），或先启动微信后重试。",
                "未找到微信客户端", MessageBoxButton.OK, MessageBoxImage.Warning);
        return null;
    }

    private void BtnBrowseWeChatExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择微信客户端（Weixin.exe）",
            Filter = "微信客户端|Weixin.exe|可执行文件|*.exe",
            CheckFileExists = true,
        };
        var current = txtWeChatExe.Text.Trim();
        if (File.Exists(current)) dlg.InitialDirectory = Path.GetDirectoryName(current);
        if (dlg.ShowDialog() == true) txtWeChatExe.Text = dlg.FileName;
    }

    private void BtnInjectHook_Click(object sender, RoutedEventArgs e)
    {
        var exe = ResolveWeChatExe(showError: true);
        if (string.IsNullOrWhiteSpace(exe)) return;
        var dir = Path.GetDirectoryName(exe);
        if (string.IsNullOrWhiteSpace(dir)) return;
        if (InjectHook(dir)) txtHookHint.Text = "注入成功，可点“启动机器人”";
    }

    /// <summary>把 version.dll 复制到微信客户端目录（已有文件先备份）。</summary>
    private bool InjectHook(string clientDir)
    {
        if (Process.GetProcessesByName("Weixin").Length > 0)
        {
            MessageBox.Show("请先完全退出微信（含托盘图标）再注入。", "微信正在运行",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        var dll = ResolveHookDll();
        if (string.IsNullOrWhiteSpace(dll)) return false;

        var target = Path.Combine(clientDir, "version.dll");
        try
        {
            if (!string.Equals(Path.GetFullPath(dll), Path.GetFullPath(target),
                    StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(target))
                {
                    var backup = target + ".bak-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                    File.Copy(target, backup, overwrite: true);
                    Serilog.Log.Information("已备份旧 version.dll: {Backup}", backup);
                }
                File.Copy(dll, target, overwrite: true);
            }
            Serilog.Log.Information("Hook DLL 已注入: {Dll} -> {Target}", dll, target);
            EnsureHookMarkers(clientDir);
            MessageBox.Show($"注入成功：\n{target}", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "注入 Hook DLL 失败");
            MessageBox.Show($"注入失败：{ex.Message}\n\n请确认微信已完全退出；若微信安装在 Program Files，请以管理员身份运行本程序。",
                "注入失败", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    /// <summary>
    /// 写入原图重放所需的标记文件，目录跟随用户设置的微信客户端目录，不写死盘符：
    /// hook-vuprobe.on 装探针钩子、hook-cdn-replay.on 开原图重放、
    /// hook-cdn-replay.dir 指定重放输出目录（&lt;客户端目录&gt;\cdndl-replay）。
    /// .dir 由 Hook 按 ANSI 路径读取，这里按系统活动代码页写字节，中文目录也能用。
    /// </summary>
    private void EnsureHookMarkers(string clientDir)
    {
        try
        {
            File.WriteAllText(Path.Combine(clientDir, "hook-vuprobe.on"), "");
            File.WriteAllText(Path.Combine(clientDir, "hook-cdn-replay.on"), "");
            var replayDir = Path.Combine(clientDir, "cdndl-replay");
            Directory.CreateDirectory(replayDir);
            File.WriteAllBytes(Path.Combine(clientDir, "hook-cdn-replay.dir"),
                Encoding.GetEncoding(0).GetBytes(replayDir));
            Serilog.Log.Information("Hook 原图重放标记已写入: {Dir}", replayDir);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "写入 Hook 原图重放标记失败");
        }
    }

    /// <summary>查找 Hook DLL（不弹窗）：已选路径 → 设置 → 机器人/程序目录。</summary>
    private string? FindHookDllQuiet()
    {
        if (!string.IsNullOrWhiteSpace(_hookDllPath) && File.Exists(_hookDllPath))
            return _hookDllPath;
        var saved = BotSetting("HookDllPath");
        if (!string.IsNullOrWhiteSpace(saved) && File.Exists(saved))
            return saved;

        var botDir = txtBotDir.Text.Trim();
        // 优先程序目录（随发布内置），其次机器人目录，最后当前工作目录
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "version.dll"),
            Path.Combine(AppContext.BaseDirectory, "hook", "version.dll"),
            Path.Combine(AppContext.BaseDirectory, "bot", "version.dll"),
            string.IsNullOrWhiteSpace(botDir) ? "" : Path.Combine(botDir, "version.dll"),
            string.IsNullOrWhiteSpace(botDir) ? "" : Path.Combine(botDir, "hook", "version.dll"),
            string.IsNullOrWhiteSpace(Environment.CurrentDirectory) ? ""
                : Path.Combine(Environment.CurrentDirectory, "version.dll"),
        };
        foreach (var c in candidates)
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c)) return c;
        return null;
    }

    /// <summary>查找 Hook DLL：找不到时弹窗手动选择。</summary>
    private string? ResolveHookDll()
    {
        var found = FindHookDllQuiet();
        if (!string.IsNullOrWhiteSpace(found)) return found;

        var dlg = new OpenFileDialog
        {
            Title = "选择 Hook DLL（version.dll）",
            Filter = "DLL 文件|*.dll|所有文件|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog() != true) return null;
        _hookDllPath = dlg.FileName;
        PersistHookDllPath(_hookDllPath);
        return _hookDllPath;
    }

    /// <summary>把选中的 DLL 路径写回 appsettings.json，下次免重复选择。</summary>
    private void PersistHookDllPath(string path)
    {
        try
        {
            var configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
            if (!File.Exists(configPath)) return;
            var json = JsonNode.Parse(File.ReadAllText(configPath))?.AsObject() ?? new JsonObject();
            if (json["WechatBot"] is not JsonObject section)
            {
                section = new JsonObject();
                json["WechatBot"] = section;
            }
            section["HookDllPath"] = path;
            File.WriteAllText(configPath, json.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
            }), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "保存 HookDllPath 失败");
        }
    }

    /// <summary>从机器人 config.json 读取 Hook 端口，缺省 30001/18998。</summary>
    private (int apiPort, int callbackPort) HookPorts(string botDir)
    {
        var apiPort = DefaultHookApiPort;
        var callbackPort = DefaultHookCallbackPort;
        var cfg = ReadBotConfigJson(botDir);
        var baseUrl = cfg?["hook"]?["base_url"]?.ToString();
        if (!string.IsNullOrWhiteSpace(baseUrl) &&
            Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.Port > 0)
            apiPort = uri.Port;
        if (int.TryParse(cfg?["hook"]?["callback_port"]?.ToString(), out var cb) && cb > 0)
            callbackPort = cb;
        return (apiPort, callbackPort);
    }

    /// <summary>把 hook.client_dir 写入机器人 config.json，确保文件队列可用。</summary>
    private void SyncHookClientDir(string botDir, string clientDir, int apiPort, int callbackPort)
    {
        try
        {
            var path = Path.Combine(botDir, "config.json");
            if (!File.Exists(path)) return;
            var json = JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? new JsonObject();
            if (json["hook"] is not JsonObject hook)
            {
                hook = new JsonObject();
                json["hook"] = hook;
            }
            hook["client_dir"] = clientDir;
            if (string.IsNullOrWhiteSpace(hook["base_url"]?.ToString()))
                hook["base_url"] = $"http://127.0.0.1:{apiPort}";
            if (string.IsNullOrWhiteSpace(hook["callback_port"]?.ToString()))
                hook["callback_port"] = callbackPort;
            File.WriteAllText(path, json.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
            }), new UTF8Encoding(false));
            Serilog.Log.Information("已同步 hook.client_dir={Dir} 到机器人配置", clientDir);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "同步 hook.client_dir 失败");
        }
    }

    private async void BtnBotStop_Click(object sender, RoutedEventArgs e)
    {
        var dir = txtBotDir.Text.Trim();
        var stoppedAny = false;
        try
        {
            btnBotStop.IsEnabled = false;
            txtGroupHint.Text = "正在停止机器人...";

            // 1) 先写 STOP 标记：机器人每轮循环、发送消息前都会检查，能立即停止操作微信界面
            var stopFile = Path.Combine(dir, "STOP");
            try { File.WriteAllText(stopFile, "1"); } catch { }

            // 2) 再按 run.pid 结束进程树（兼容旧版没有 STOP 检查的进程）
            var pidFile = Path.Combine(dir, "run.pid");
            if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid))
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(5000);
                    stoppedAny = true;
                }
                catch (ArgumentException)
                {
                    // 进程已不存在（PID 文件残留）
                }
            }

            // 3) 给机器人留出收尾时间（避免刚写的 STOP 被进程退出时的清理逻辑误删）
            await Task.Delay(3000);
            try { File.Delete(stopFile); } catch { }
            try { File.Delete(pidFile); } catch { }

            Serilog.Log.Information("已停止微信机器人 Dir={Dir} PidFile={PidFile} 进程已结束={Any}",
                dir, pidFile, stoppedAny);

            // 4) 优雅关闭微信（可选，勾选框控制）：向主窗口发 WM_CLOSE，等同手动点 X。
            //    Hook 运行在微信进程内，强杀会让 SQLite WAL 无法收尾导致数据库损坏，
            //    因此绝不 Kill：15 秒未退出则提示手动关闭。
            if (chkCloseWechatOnStop.IsChecked == true)
            {
                txtGroupHint.Text = "正在关闭微信...";
                var closed = false;
                try
                {
                    var hasWindow = false;
                    foreach (var p in Process.GetProcessesByName("Weixin"))
                    {
                        if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero)
                        {
                            hasWindow = true;
                            p.CloseMainWindow();
                        }
                        p.Dispose();
                    }

                    if (!hasWindow)
                    {
                        closed = true; // 微信本来就没在运行
                    }
                    else
                    {
                        var deadline = DateTime.UtcNow.AddMilliseconds(15000);
                        while (DateTime.UtcNow < deadline)
                        {
                            await Task.Delay(500);
                            var stillOpen = false;
                            foreach (var p in Process.GetProcessesByName("Weixin"))
                            {
                                if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero) stillOpen = true;
                                p.Dispose();
                            }
                            if (!stillOpen) { closed = true; break; }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "停止机器人后优雅关闭微信失败");
                }
                Serilog.Log.Information("停止机器人后关闭微信：GracefulClosed={Closed}", closed);
                txtGroupHint.Text = closed
                    ? "机器人已停止，微信已关闭"
                    : "机器人已停止；微信未能自动退出，请手动关闭（勿结束进程，避免数据库损坏）";
            }
            else
            {
                txtGroupHint.Text = "机器人已停止";
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "停止微信机器人失败");
            MessageBox.Show($"停止失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            UpdateBotStatus();
        }
    }

    private async void BtnRefreshGroups_Click(object sender, RoutedEventArgs e)
    {
        if (ResolveBotPaths() is not { } paths) return;

        btnRefreshGroups.IsEnabled = false;
        txtGroupHint.Text = "正在读取微信会话...";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = paths.python,
                Arguments = $"-E \"{paths.script}\" --probe --json",
                WorkingDirectory = paths.botDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi)!;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { try { p.Kill(entireProcessTree: true); } catch { } }

            var stdout = await outTask;
            var stderr = await errTask;
            var line = stdout.Split('\n')
                .FirstOrDefault(l => l.StartsWith("SESSIONS_JSON:", StringComparison.Ordinal));

            if (line == null)
            {
                txtGroupHint.Text = "读取失败：" + (string.IsNullOrWhiteSpace(stderr) ? "未返回会话列表" : stderr.Trim());
                return;
            }

            var json = line["SESSIONS_JSON:".Length..].Trim();
            var sessions = new List<BotSession>();
            foreach (var node in JsonNode.Parse(json)?.AsArray() ?? new JsonArray())
            {
                if (node is JsonObject o)
                {
                    var id = o["id"]?.ToString() ?? "";
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    sessions.Add(new BotSession { Id = id, Name = o["name"]?.ToString() ?? id });
                }
                else if (node is not null)
                {
                    // 兼容旧版脚本输出的纯字符串数组
                    var s = node.ToString();
                    if (!string.IsNullOrWhiteSpace(s)) sessions.Add(new BotSession { Id = s, Name = s });
                }
            }

            var keep = new HashSet<string>(CheckedGroups());
            foreach (var g in SavedWatchGroups()) keep.Add(g);
            var known = new HashSet<string>(sessions.Select(s => s.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var k in keep.Where(k => !known.Contains(k)))
                sessions.Add(new BotSession { Id = k, Name = k });

            LoadGroupCheckboxes(sessions, keep);
            txtGroupHint.Text = $"已读取 {sessions.Count} 个会话；勾选要监听的群后点“保存”（按会话 id 保存，群改名不影响监听）";
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "读取微信群列表失败");
            txtGroupHint.Text = "读取失败：" + ex.Message;
        }
        finally
        {
            btnRefreshGroups.IsEnabled = true;
        }
    }

    #endregion

    #region 微信机器人一键自检与修复

    /// <summary>机器人 Python 依赖清单（与 bot/requirements.txt 保持一致）</summary>
    private static readonly string[] BotPythonDeps = { "httpx", "PIL", "zstandard", "Crypto", "av" };

    /// <summary>pip 安装镜像链：单个镜像 403/超时/限流时自动换下一个</summary>
    private static readonly string[] PipMirrors =
    {
        "https://pypi.tuna.tsinghua.edu.cn/simple",
        "https://mirrors.aliyun.com/pypi/simple/",
        "https://mirrors.ustc.edu.cn/pypi/simple",
        "https://pypi.org/simple",
    };

    private const string DefaultBotBaseUrl = "http://127.0.0.1:5000";

    private sealed class BotSelfCheckResult
    {
        public bool ScriptExists;
        public bool RequirementsExists;
        public bool ExampleConfigExists;
        public bool ConfigExists;
        public bool ApiKeyMatch;
        public bool BaseUrlSet;
        public bool PythonOk;
        public string PythonError = "";
        public string PythonPath = "";
        public string PythonVersion = "";
        public List<string> MissingDeps = new();
        // Hook 架构相关
        public bool HookBackendExists;
        public bool ImageDecoderExists;
        public bool VersionDllExists;
        public bool HookMarkersReady = true;
        public string HookMarkerNote = "";

        public bool AllOk => ScriptExists && RequirementsExists && ExampleConfigExists
                             && ConfigExists && ApiKeyMatch && BaseUrlSet && PythonOk && MissingDeps.Count == 0
                             && HookBackendExists && ImageDecoderExists && VersionDllExists && HookMarkersReady;
    }

    /// <summary>读取 bot/config.json 顶层对象；文件缺失或解析失败返回 null</summary>
    private JsonObject? ReadBotConfigJson(string botDir)
    {
        try
        {
            var path = Path.Combine(botDir, "config.json");
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path))?.AsObject();
        }
        catch { return null; }
    }

    /// <summary>运行 Python 命令并捕获输出（ASCII 输出，不做编码指定）</summary>
    private static async Task<(bool Ok, string Output)> RunPythonAsync(string python, string arguments, string workDir, int timeoutSeconds)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = python,
                Arguments = arguments,
                WorkingDirectory = workDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (false, "执行超时");
            }
            var stdout = await outTask;
            var stderr = await errTask;
            return (p.ExitCode == 0, (p.ExitCode == 0 ? stdout : stderr).Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>一键自检：脚本/配置/密钥/Python/依赖逐项检查，结果弹窗展示</summary>
    private async void BtnSelfCheck_Click(object sender, RoutedEventArgs e)
    {
        var dir = txtBotDir.Text.Trim();
        btnSelfCheck.IsEnabled = false;
        txtCheckHint.Text = "正在自检...";
        try
        {
            var r = await RunSelfCheckAsync(dir);
            ShowCheckReport(r);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "微信机器人自检失败");
            MessageBox.Show($"自检失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            btnSelfCheck.IsEnabled = true;
            txtCheckHint.Text = "";
        }
    }

    /// <summary>执行全部自检项</summary>
    private async Task<BotSelfCheckResult> RunSelfCheckAsync(string dir)
    {
        var r = new BotSelfCheckResult();

        r.ScriptExists = File.Exists(Path.Combine(dir, "wechat_vin_bot.py"));
        r.RequirementsExists = File.Exists(Path.Combine(dir, "requirements.txt"));
        r.ExampleConfigExists = File.Exists(Path.Combine(dir, "config.example.json"));
        // Hook 架构：后端、图片解密脚本、注入用 DLL、原图重放标记
        r.HookBackendExists = File.Exists(Path.Combine(dir, "wx_backend", "hook_backend.py"));
        r.ImageDecoderExists = File.Exists(Path.Combine(dir, "tools", "decode_wechat_image.py"));
        r.VersionDllExists = FindHookDllQuiet() != null;
        var wechatExe = ResolveWeChatExe(showError: false);
        var clientDir = string.IsNullOrWhiteSpace(wechatExe)
            ? "" : Path.GetDirectoryName(wechatExe) ?? "";
        if (string.IsNullOrWhiteSpace(clientDir))
        {
            r.HookMarkersReady = true;
            r.HookMarkerNote = "未配置微信客户端目录，注入后生效";
        }
        else
        {
            var markers = new[] { "hook-vuprobe.on", "hook-cdn-replay.on", "hook-cdn-replay.dir" };
            var missing = markers.Where(m => !File.Exists(Path.Combine(clientDir, m))).ToList();
            r.HookMarkersReady = missing.Count == 0;
            r.HookMarkerNote = r.HookMarkersReady
                ? clientDir : "缺少 " + string.Join("、", missing);
        }

        var cfg = ReadBotConfigJson(dir);
        r.ConfigExists = cfg != null;
        var expectedKey = txtBotApiKey.Password;
        var actualKey = cfg?["qp11"]?["bot_api_key"]?.ToString() ?? "";
        r.ApiKeyMatch = cfg != null && !string.IsNullOrEmpty(actualKey) && actualKey == expectedKey;
        var baseUrl = cfg?["qp11"]?["base_url"]?.ToString() ?? "";
        r.BaseUrlSet = cfg != null && !string.IsNullOrWhiteSpace(baseUrl);

        var python = string.IsNullOrWhiteSpace(txtPythonExe.Text) ? "python" : txtPythonExe.Text.Trim();
        // -E 忽略 PYTHONHOME/PYTHONPATH 等环境变量：主程序进程可能继承被污染的 PYTHON* 变量，
        // 导致模块搜索路径被重定向、site-packages 全部探测不到（误报全缺）
        var (verOk, verOut) = await RunPythonAsync(python,
            "-E -c \"import sys; print('PYEXE:' + sys.executable); print('VER:' + sys.version.split()[0])\"", dir, 15);
        if (!verOk)
        {
            r.PythonOk = false;
            r.PythonError = verOut;
        }
        else
        {
            r.PythonOk = true;
            // 记录自检实际使用的解释器：多 Python 环境下依赖装在别的环境会误报缺失，报告里显示路径便于定位
            var exeLine = verOut.Split('\n').FirstOrDefault(l => l.StartsWith("PYEXE:"));
            var verLine = verOut.Split('\n').FirstOrDefault(l => l.StartsWith("VER:"));
            r.PythonPath = exeLine?["PYEXE:".Length..].Trim() ?? python;
            r.PythonVersion = verLine?["VER:".Length..].Trim() ?? "";
        }
        if (r.PythonOk)
        {
            // 逐模块探测依赖（find_spec 不真正导入，速度快且不会因缺依赖报 ImportError）
            var mods = string.Join(",", BotPythonDeps);
            var cmd = $"-E -c \"import importlib.util as u; mods=['{mods}']; print('MISSING:' + ','.join(m for m in mods if u.find_spec(m) is None))\"";
            var (depOk, depOut) = await RunPythonAsync(python, cmd, dir, 30);
            if (depOk)
            {
                var line = depOut.Split('\n').FirstOrDefault(l => l.StartsWith("MISSING:"));
                r.MissingDeps = line?["MISSING:".Length..]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries).ToList() ?? new List<string>();
            }
            else
            {
                r.PythonOk = false;
                r.PythonError = depOut;
            }
        }
        return r;
    }

    /// <summary>自检报告弹窗</summary>
    private void ShowCheckReport(BotSelfCheckResult r, string title = "自检结果")
    {
        var sb = new StringBuilder();
        void Row(bool ok, string label) => sb.AppendLine((ok ? "[通过] " : "[异常] ") + label);
        Row(r.ScriptExists, "机器人脚本 wechat_vin_bot.py");
        Row(r.RequirementsExists, "依赖清单 requirements.txt");
        Row(r.ExampleConfigExists, "配置模板 config.example.json");
        Row(r.HookBackendExists, "Hook 后端 wx_backend/hook_backend.py");
        Row(r.ImageDecoderExists, "图片解密脚本 tools/decode_wechat_image.py");
        Row(r.VersionDllExists, "Hook 注入程序 version.dll");
        Row(r.HookMarkersReady, "原图重放标记（" + r.HookMarkerNote + "）");
        Row(r.ConfigExists, "机器人配置 config.json");
        Row(r.ApiKeyMatch, "接口密钥与桌面端一致");
        Row(r.BaseUrlSet, "机器人服务地址 qp11.base_url");
        Row(r.PythonOk, "Python 可执行" + (r.PythonOk
            ? $"：{r.PythonPath}（{r.PythonVersion}）——依赖安装到这个环境才有效"
            : "（" + r.PythonError + "）"));
        sb.AppendLine(r.MissingDeps.Count == 0
            ? "[通过] Python 依赖完整"
            : $"[异常] 缺少 Python 依赖：{string.Join("、", r.MissingDeps)}");

        var fixable = r.ScriptExists && r.RequirementsExists && r.PythonOk;
        sb.AppendLine();
        sb.AppendLine(fixable
            ? (r.AllOk ? "全部通过，可以启动机器人。" : "以上异常均可点击「一键修复」自动处理。")
            : "存在无法自动修复的问题：脚本/依赖清单缺失请重新安装程序（2.2.47 以上）；Python 缺失请安装 Python 3.10+ 并加入 PATH。");
        MessageBox.Show(sb.ToString(), title, MessageBoxButton.OK,
            r.AllOk ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    /// <summary>一键修复：config.json 补建、密钥/服务地址写入、Python 依赖自动安装，完成后重新自检</summary>
    private async void BtnFixBot_Click(object sender, RoutedEventArgs e)
    {
        var dir = txtBotDir.Text.Trim();
        btnFixBot.IsEnabled = false;
        try
        {
            var r = await RunSelfCheckAsync(dir);

            // 1) 无法自动修复项先拦截
            if (!r.ScriptExists || !r.RequirementsExists)
            {
                MessageBox.Show("机器人脚本或依赖清单缺失，无法自动修复。\n请重新安装/更新程序（2.2.47 以上），安装包已内置 bot 目录。",
                    "一键修复", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!r.HookBackendExists || !r.ImageDecoderExists)
            {
                MessageBox.Show("机器人 Hook 后端或图片解密脚本缺失，无法自动修复。\n请重新安装/更新程序（安装包已内置 bot 目录）。",
                    "一键修复", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!r.PythonOk)
            {
                MessageBox.Show($"Python 不可执行，无法自动修复。\n请安装 Python 3.10+（勾选 Add to PATH）后重试。\n\n错误：{r.PythonError}",
                    "一键修复", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 2) config.json 缺失 → 从模板复制并注入服务地址/密钥
            var cfg = ReadBotConfigJson(dir);
            var configPath = Path.Combine(dir, "config.json");
            if (cfg == null)
            {
                if (!r.ExampleConfigExists)
                {
                    MessageBox.Show("缺少配置模板 config.example.json，无法创建配置。\n请重新安装程序。", "一键修复",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                cfg = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "config.example.json")))?.AsObject()
                      ?? new JsonObject();
                txtCheckHint.Text = "已创建 config.json";
            }
            if (cfg["qp11"] is not JsonObject qp11)
            {
                qp11 = new JsonObject();
                cfg["qp11"] = qp11;
            }
            var changed = false;
            if (string.IsNullOrWhiteSpace(qp11["base_url"]?.ToString()))
            {
                qp11["base_url"] = DefaultBotBaseUrl;
                changed = true;
            }
            var expectedKey = txtBotApiKey.Password;
            if (!string.IsNullOrEmpty(expectedKey) && qp11["bot_api_key"]?.ToString() != expectedKey)
            {
                qp11["bot_api_key"] = expectedKey;
                changed = true;
            }
            if (changed || !File.Exists(configPath))
            {
                File.WriteAllText(configPath,
                    cfg.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                    new UTF8Encoding(false));
                txtCheckHint.Text = "配置已写入 config.json";
            }

            // 2.5) 原图重放标记缺失 → 按设置页的微信客户端目录补写
            if (!r.HookMarkersReady)
            {
                var wechatExe = ResolveWeChatExe(showError: false);
                var clientDir = string.IsNullOrWhiteSpace(wechatExe)
                    ? "" : Path.GetDirectoryName(wechatExe) ?? "";
                if (!string.IsNullOrWhiteSpace(clientDir))
                {
                    EnsureHookMarkers(clientDir);
                    txtCheckHint.Text = "已补写原图重放标记";
                }
            }

            // 3) 缺失依赖 → pip 自动安装（多镜像自动重试：单个镜像 403/超时时换下一个，可能数分钟）
            var python = string.IsNullOrWhiteSpace(txtPythonExe.Text) ? "python" : txtPythonExe.Text.Trim();
            if (r.MissingDeps.Count > 0)
            {
                txtCheckHint.Text = $"正在安装缺失依赖（{string.Join("、", r.MissingDeps)}），可能需要几分钟...";
                var reqPath = Path.Combine(dir, "requirements.txt");
                var (ok, output) = (false, "");
                var errors = new StringBuilder();
                foreach (var mirror in PipMirrors)
                {
                    txtCheckHint.Text = $"正在安装缺失依赖（{string.Join("、", r.MissingDeps)}），镜像：{new Uri(mirror).Host}...";
                    (ok, output) = await RunPythonAsync(python,
                        $"-E -m pip install -r \"{reqPath}\" -i {mirror} --disable-pip-version-check", dir, 300);
                    if (ok) break;
                    errors.AppendLine($"[{new Uri(mirror).Host}] {output.Split('\n').FirstOrDefault(l => l.Contains("ERROR")) ?? output}");
                    Serilog.Log.Warning("pip 镜像 {Mirror} 安装失败：{Output}", mirror, output);
                }
                if (!ok)
                {
                    MessageBox.Show($"依赖安装失败（所有镜像均失败），请检查客户机网络或代理设置后重试。\n\n{errors}",
                        "一键修复", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
                txtCheckHint.Text = "依赖安装完成，正在复查...";
            }

            // 4) 重新自检确认
            var after = await RunSelfCheckAsync(dir);
            ShowCheckReport(after, "修复后自检结果");
            txtCheckHint.Text = after.AllOk ? "修复完成，全部通过，可以启动机器人" : "仍有未通过项，请查看自检结果";
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "微信机器人一键修复失败");
            MessageBox.Show($"修复失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            btnFixBot.IsEnabled = true;
        }
    }

    #endregion

    #region 微信机器人配置

    /// <summary>加载微信机器人配置（appsettings.json 的 WechatBot 节）</summary>
    private void LoadWechatBotConfig()
    {
        try
        {
            var section = App.ServiceProvider.GetRequiredService<IConfiguration>().GetSection("WechatBot");

            chkWechatBotEnabled.IsChecked = bool.TryParse(section["Enabled"], out var enabled) && enabled;
            // 停止时同时关闭微信：客户机旧配置缺键时默认开启（缺键 TryParse 为 false，需显式兜底）
            chkCloseWechatOnStop.IsChecked = bool.TryParse(section["CloseWechatOnStop"], out var closeOn) ? closeOn : true;

            txtWeChatExe.Text = section["WeChatExePath"] ?? "";
            _hookDllPath = section["HookDllPath"] ?? "";
            if (string.IsNullOrWhiteSpace(txtWeChatExe.Text))
            {
                var detected = ResolveWeChatExe(showError: false);
                if (!string.IsNullOrWhiteSpace(detected)) txtWeChatExe.Text = detected;
            }

            var provider = section["Llm:Provider"] ?? "qwen";
            cboLlmProvider.SelectedItem = null;
            foreach (var item in cboLlmProvider.Items)
            {
                if (item is ComboBoxItem cbi &&
                    string.Equals(cbi.Tag?.ToString(), provider, StringComparison.OrdinalIgnoreCase))
                {
                    cboLlmProvider.SelectedItem = cbi;
                    break;
                }
            }
            if (cboLlmProvider.SelectedItem == null) cboLlmProvider.SelectedIndex = 0;

            txtLlmApiKey.Password = section["Llm:ApiKey"] ?? "";
            txtLlmBaseUrl.Text = section["Llm:BaseUrl"] ?? "";
            txtLlmModel.Text = section["Llm:Model"] ?? "";
            txtBotApiKey.Password = section["BotApiKey"] ?? "";
            // 回复模板为空时（客户机 appsettings.json 保留旧文件、缺 WechatBot 节或 ReplyTemplate 键）用默认模板兜底
            txtReplyTemplate.Text = string.IsNullOrWhiteSpace(section["ReplyTemplate"])
                ? QP11.WebApi.Services.WechatBotDefaults.ReplyTemplate
                : section["ReplyTemplate"]!;

            chkFitmentEnabled.IsChecked = bool.TryParse(section["Fitment:Enabled"], out var fitOn) && fitOn;
            txtFitmentBaseUrl.Text = section["Fitment:LinkBaseUrl"] ?? "";
            txtFitmentSecret.Text = section["Fitment:LinkSecret"] ?? "";
            txtFitmentHours.Text = string.IsNullOrWhiteSpace(section["Fitment:LinkHours"]) ? "168" : section["Fitment:LinkHours"];
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "加载微信机器人配置失败");
        }
    }

    /// <summary>保存微信机器人配置到 appsettings.json（保留其他配置节）</summary>
    private void BtnSaveWechatBot_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
            var json = JsonNode.Parse(File.ReadAllText(configPath))?.AsObject() ?? new JsonObject();

            if (json["WechatBot"] is not JsonObject section)
            {
                section = new JsonObject();
                json["WechatBot"] = section;
            }

            section["Enabled"] = chkWechatBotEnabled.IsChecked == true;
            section["CloseWechatOnStop"] = chkCloseWechatOnStop.IsChecked == true;

            if (section["Llm"] is not JsonObject llm)
            {
                llm = new JsonObject();
                section["Llm"] = llm;
            }
            llm["Provider"] = cboLlmProvider.SelectedItem is ComboBoxItem sel ? sel.Tag?.ToString() ?? "qwen" : "qwen";
            llm["ApiKey"] = txtLlmApiKey.Password.Trim();
            llm["BaseUrl"] = txtLlmBaseUrl.Text.Trim();
            llm["Model"] = txtLlmModel.Text.Trim();

            section["BotApiKey"] = txtBotApiKey.Password.Trim();
            section["ReplyTemplate"] = txtReplyTemplate.Text;
            section["BotDir"] = txtBotDir.Text.Trim();
            section["PythonExe"] = txtPythonExe.Text.Trim();
            section["WeChatExePath"] = txtWeChatExe.Text.Trim();
            if (!string.IsNullOrWhiteSpace(_hookDllPath)) section["HookDllPath"] = _hookDllPath;

            if (section["Fitment"] is not JsonObject fitment)
            {
                fitment = new JsonObject();
                section["Fitment"] = fitment;
            }
            fitment["Enabled"] = chkFitmentEnabled.IsChecked == true;
            fitment["LinkBaseUrl"] = NormalizeBaseUrl(txtFitmentBaseUrl.Text);
            txtFitmentBaseUrl.Text = fitment["LinkBaseUrl"]?.ToString() ?? "";
            fitment["LinkSecret"] = txtFitmentSecret.Text.Trim();
            fitment["LinkHours"] = int.TryParse(txtFitmentHours.Text.Trim(), out var fitHours) && fitHours > 0 ? fitHours : 168;

            var groups = new JsonArray();
            foreach (var g in CheckedGroups()) groups.Add(g);
            // 群列表一个都没加载出来时（例如没刷新过），不覆盖原有勾选，
            // 否则会把 WatchGroups 误清空，导致机器人不再处理任何群
            var hasGroupBoxes = pnlGroups.Children.OfType<CheckBox>().Any();
            if (hasGroupBoxes || groups.Count > 0)
                section["WatchGroups"] = groups;
            else
                Serilog.Log.Information("群列表未加载，保留原有 WatchGroups 配置不变");

            File.WriteAllText(configPath, json.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
            }), new UTF8Encoding(false));

            // 同步接口密钥到机器人 config.json（机器人靠它调用本系统，无法通过接口下发）
            var keySynced = false;
            try
            {
                var botDir = txtBotDir.Text.Trim();
                var botConfigPath = string.IsNullOrWhiteSpace(botDir) ? "" : Path.Combine(botDir, "config.json");
                if (!string.IsNullOrEmpty(botConfigPath) && File.Exists(botConfigPath))
                {
                    var botJson = JsonNode.Parse(File.ReadAllText(botConfigPath))?.AsObject() ?? new JsonObject();
                    if (botJson["qp11"] is not JsonObject qp11)
                    {
                        qp11 = new JsonObject();
                        botJson["qp11"] = qp11;
                    }
                    qp11["bot_api_key"] = txtBotApiKey.Password.Trim();

                    // Hook 客户端目录同步给机器人（文件队列 hook-queue/ 依赖它）
                    var wechatExe = ResolveWeChatExe(showError: false);
                    if (!string.IsNullOrWhiteSpace(wechatExe))
                    {
                        var clientDir = Path.GetDirectoryName(wechatExe);
                        if (!string.IsNullOrWhiteSpace(clientDir))
                        {
                            if (botJson["hook"] is not JsonObject hook)
                            {
                                hook = new JsonObject();
                                botJson["hook"] = hook;
                            }
                            hook["client_dir"] = clientDir;
                            if (string.IsNullOrWhiteSpace(hook["base_url"]?.ToString()))
                                hook["base_url"] = $"http://127.0.0.1:{DefaultHookApiPort}";
                            if (string.IsNullOrWhiteSpace(hook["callback_port"]?.ToString()))
                                hook["callback_port"] = DefaultHookCallbackPort;
                        }
                    }

                    File.WriteAllText(botConfigPath, botJson.ToJsonString(new JsonSerializerOptions
                    {
                        WriteIndented = true,
                        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
                    }), new UTF8Encoding(false));
                    keySynced = true;
                    Serilog.Log.Information("已同步机器人接口密钥到 {Path}", botConfigPath);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "同步机器人接口密钥失败");
            }

            Serilog.Log.Information("微信机器人配置已保存: {Path}，监听群 {Count} 个，密钥同步={Synced}",
                configPath, groups.Count, keySynced);
            MessageBox.Show(keySynced
                    ? "配置保存成功，机器人密钥已自动同步。\n监听群与密钥变更将在机器人 1 分钟内自动应用。"
                    : "微信机器人配置保存成功。\n监听群变更将在机器人 1 分钟内自动应用。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            txtGroupHint.Text = $"已保存，当前勾选 {groups.Count} 个群";
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "保存微信机器人配置失败");
            MessageBox.Show($"保存失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>生成内部接口密钥（48 位十六进制）</summary>
    private void BtnGenerateBotKey_Click(object sender, RoutedEventArgs e)
    {
        txtBotApiKey.Password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    }

    /// <summary>规范化详情页地址：补 http:// 与默认端口 5000（B 点 QP11 端口）。</summary>
    private static string NormalizeBaseUrl(string? raw)
    {
        var url = (raw ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "http://" + url;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var builder = new UriBuilder(uri) { Port = uri.IsDefaultPort ? 5000 : uri.Port };
            return builder.Uri.GetLeftPart(UriPartial.Authority);
        }
        return url;
    }

    /// <summary>生成配件详情页链接密钥（48 位十六进制，B 点 QP11 需配置同一值）</summary>
    private void BtnGenerateFitmentSecret_Click(object sender, RoutedEventArgs e)
    {
        txtFitmentSecret.Text = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    }

    #endregion

    private async void LoadCompanyInfo()
    {
        try
        {
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();
            var row = await db.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT TOP 1 * FROM business_infor");
            if (row != null)
            {
                txtCompanyName.Text = row.qc?.ToString() ?? "";
                txtCompanyPhone.Text = row.tel?.ToString() ?? row.mobile?.ToString() ?? "";
                txtCompanyAddr.Text = row.address?.ToString() ?? "";
                txtTaxNo.Text = row.tax?.ToString() ?? "";
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "加载公司信息失败");
        }
    }

    private async void BtnSaveCompany_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();
            var existing = await db.QueryFirstOrDefaultAsync<int?>("SELECT TOP 1 1 FROM business_infor");
            if (existing.HasValue)
            {
                await db.ExecuteAsync(
                    "UPDATE business_infor SET qc=@Name, tel=@Phone, address=@Addr, tax=@TaxNo",
                    new { Name = txtCompanyName.Text, Phone = txtCompanyPhone.Text, Addr = txtCompanyAddr.Text, TaxNo = txtTaxNo.Text });
            }
            else
            {
                await db.ExecuteAsync(
                    "INSERT INTO business_infor (qc, tel, address, tax) VALUES (@Name, @Phone, @Addr, @TaxNo)",
                    new { Name = txtCompanyName.Text, Phone = txtCompanyPhone.Text, Addr = txtCompanyAddr.Text, TaxNo = txtTaxNo.Text });
            }
            MessageBox.Show("公司信息保存成功", "提示");
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "保存公司信息失败"); MessageBox.Show($"保存失败: {ex.Message}", "错误"); }
    }

    private async void BtnTestConnection_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();
            var result = await db.QueryFirstOrDefaultAsync<int>("SELECT 1");
            MessageBox.Show("数据库连接成功!", "测试结果", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "数据库连接测试失败"); MessageBox.Show($"连接失败:\n{ex.Message}", "测试结果", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private async void BtnBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "备份文件|*.bak|SQL脚本|*.sql",
            FileName = $"qipei_backup_{DateTime.Now:yyyyMMdd_HHmmss}.bak",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            txtBackupStatus.Text = "正在备份...";
            IsEnabled = false;

            // 远程SQL Server(ODBC模式): BACKUP DATABASE 只能写到服务端本地磁盘
            // 改用导出SQL脚本的方式备份到用户选择的本地路径
            if (_dbInfoService.Provider.Equals("Odbc", StringComparison.OrdinalIgnoreCase))
            {
                await BackupAsSqlScriptAsync(dlg.FileName);
                txtBackupStatus.Text = $"备份完成(SQL脚本): {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n路径: {dlg.FileName}";
                MessageBox.Show($"备份成功!\n已导出为SQL脚本文件。\n文件: {dlg.FileName}", "提示");
            }
            else
            {
                var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();
                await db.ExecuteAsync($"BACKUP DATABASE qipei TO DISK = '{dlg.FileName}' WITH FORMAT");
                txtBackupStatus.Text = $"备份完成: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n路径: {dlg.FileName}";
                MessageBox.Show($"备份成功!\n文件: {dlg.FileName}", "提示");
            }
        }
        catch (Exception ex) { txtBackupStatus.Text = $"备份失败: {ex.Message}"; MessageBox.Show($"备份失败: {ex.Message}", "错误"); }
        finally { IsEnabled = true; }
    }

    /// <summary>将数据库所有表数据导出为SQL脚本（用于远程SQL Server的本地备份）</summary>
    private async Task BackupAsSqlScriptAsync(string filePath)
    {
        var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
        using var db = await dbFactory.CreateAsync();
        var tables = await db.QueryAsync<string>(
            "SELECT name FROM sysobjects WHERE xtype='U' ORDER BY name");

        using var writer = new StreamWriter(filePath, false, System.Text.Encoding.UTF8);
        writer.WriteLine("-- QP11 数据库备份脚本");
        writer.WriteLine("-- 生成时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        writer.WriteLine();

        foreach (var tableName in tables)
        {
            bool identityOn = false;
            try
            {
                writer.WriteLine($"-- ========== 表: {tableName} ==========");
                // 使用强类型查询替代 dynamic，避免 SQL Server 2000 ODBC 的 RuntimeBinderException
                var columnRows = await db.QueryAsync($@"
                    SELECT c.name AS colname, t.name AS typename
                    FROM syscolumns c JOIN systypes t ON c.xtype=t.xtype
                    WHERE c.id = OBJECT_ID('{tableName}')
                    ORDER BY c.colorder");

                var colNames = new List<string>();
                var colTypes = new List<string>();
                foreach (IDictionary<string, object> col in columnRows)
                {
                    colNames.Add((col["colname"] ?? "").ToString()!);
                    colTypes.Add((col["typename"] ?? "").ToString()!);
                }

                writer.WriteLine($"DELETE FROM [{tableName}];");
                writer.WriteLine($"SET IDENTITY_INSERT [{tableName}] ON;");
                identityOn = true;

                // 分批导出数据
                var rows = await db.QueryAsync($"SELECT * FROM [{tableName}]");
                foreach (IDictionary<string, object> row in rows)
                {
                    var values = new List<string>();
                    for (int i = 0; i < colNames.Count; i++)
                    {
                        var val = row.ContainsKey(colNames[i]) ? row[colNames[i]] : null;
                        var typeName = colTypes[i];
                        if (val == null || val == DBNull.Value)
                            values.Add("NULL");
                        else if (typeName.Contains("char") || typeName.Contains("text") || typeName.Contains("nvarchar") || typeName.Contains("varchar"))
                            values.Add("'" + val!.ToString()!.Replace("'", "''") + "'");
                        else if (typeName.Contains("datetime"))
                            values.Add("'" + Convert.ToDateTime(val).ToString("yyyy-MM-dd HH:mm:ss.fff") + "'");
                        else
                            values.Add(val!.ToString()!);
                    }
                    writer.WriteLine($"INSERT INTO [{tableName}] ({string.Join(", ", colNames)}) VALUES ({string.Join(", ", values)});");
                }
            }
            catch (Exception ex)
            {
                writer.WriteLine($"-- 导出表 [{tableName}] 失败: {ex.Message}");
            }
            finally
            {
                if (identityOn)
                    writer.WriteLine($"SET IDENTITY_INSERT [{tableName}] OFF;");
                writer.WriteLine();
            }
        }

        await writer.FlushAsync();
    }

    private async void BtnRestore_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "备份文件|*.bak;*.sql",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
        };
        if (dlg.ShowDialog() != true) return;

        if (MessageBox.Show("恢复数据将覆盖当前数据库，确认继续?", "警告", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        try
        {
            txtBackupStatus.Text = "正在恢复...";
            IsEnabled = false;
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();

            // ODBC远程模式：备份文件实际是SQL脚本（无论扩展名是什么），逐条执行恢复
            if (_dbInfoService.Provider.Equals("Odbc", StringComparison.OrdinalIgnoreCase)
                || dlg.FileName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            {
                var rawSql = File.ReadAllText(dlg.FileName);
                var sqlStatements = rawSql.Split(new[] { ";\r\n", ";\n", ";\r" }, StringSplitOptions.RemoveEmptyEntries);
                int count = 0, failCount = 0;
                var firstError = "";
                // 使用原生 ADO.NET 保持同一物理连接打开，确保 IDENTITY_INSERT 会话状态不丢失
                if (db.State != System.Data.ConnectionState.Open) await db.OpenAsync();
                using var cmd = db.CreateCommand();
                foreach (var sql in sqlStatements)
                {
                    var trimmed = sql.Trim();
                    if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("--")) continue;
                    try
                    {
                        cmd.CommandText = trimmed;
                        cmd.ExecuteNonQuery();
                        count++;
                    }
                    catch (Exception ex)
                    {
                        failCount++;
                        if (string.IsNullOrEmpty(firstError))
                            firstError = $"SQL: {trimmed.Substring(0, Math.Min(trimmed.Length, 80))}...\n错误: {ex.Message}";
                    }
                }
                txtBackupStatus.Text = $"恢复完成: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n成功 {count} 条, 失败 {failCount} 条";
                MessageBox.Show(failCount == 0
                    ? "数据恢复成功!"
                    : $"恢复完成（部分语句失败，已跳过）\n\n成功: {count} 条\n失败: {failCount} 条\n\n首条错误:\n{firstError}",
                    failCount > 0 ? "警告" : "提示",
                    MessageBoxButton.OK,
                    failCount > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            }
            else
            {
                // .bak 文件 RESTORE（仅本地SqlClient模式）
                await db.ExecuteAsync($"USE master; ALTER DATABASE qipei SET SINGLE_USER WITH ROLLBACK IMMEDIATE; RESTORE DATABASE qipei FROM DISK = '{dlg.FileName}' WITH REPLACE; ALTER DATABASE qipei SET MULTI_USER;");
                txtBackupStatus.Text = $"恢复完成: {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
                MessageBox.Show("数据恢复成功!", "提示");
            }
        }
        catch (Exception ex) { txtBackupStatus.Text = $"恢复失败: {ex.Message}"; MessageBox.Show($"恢复失败: {ex.Message}", "错误"); }
        finally { IsEnabled = true; }
    }

    private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        var updateService = App.UpdateService;
        if (updateService == null)
        {
            MessageBox.Show("更新服务未初始化", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        btnCheckUpdate.IsEnabled = false;
        txtUpdateStatus.Text = "正在检查更新...";

        try
        {
            var update = await updateService.CheckUpdateAsync();
            if (update == null)
            {
                txtUpdateStatus.Text = "当前已是最新版本";
                return;
            }

            var dialog = new UpdateWindow(update, updateService);
            dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            txtUpdateStatus.Text = $"检查更新失败：{ex.Message}";
        }
        finally
        {
            btnCheckUpdate.IsEnabled = true;
        }
    }
}
