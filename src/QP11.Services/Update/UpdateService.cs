using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;

namespace QP11.Services.Update;

/// <summary>应用更新服务</summary>
public class UpdateService : IDisposable
{
    /// <summary>低于该大小不分片，直接单线程下载</summary>
    private const long ParallelDownloadThresholdBytes = 8L * 1024 * 1024;

    /// <summary>单个分片的最小字节数（避免小文件切成过多碎片）</summary>
    private const long MinSegmentBytes = 4L * 1024 * 1024;

    private readonly GitHubReleaseClient _client;
    private readonly string _appDir;
    private bool _disposed;

    /// <summary>应用退出回调（由 WPF 层设置，用于关闭应用）</summary>
    public Action? ShutdownApp { get; set; }

    /// <summary>GitHub 访问令牌（私有仓库下载时用于认证）</summary>
    public string AccessToken { get; set; } = string.Empty;

    /// <summary>
    /// GitHub 下载加速代理前缀（如 https://ghfast.top/ ），拼接在安装包下载 URL 之前。
    /// 留空则直连 GitHub 下载。
    /// </summary>
    public string DownloadProxy { get; set; } = string.Empty;

    /// <summary>多线程下载线程数（1 表示禁用多线程，默认 4）</summary>
    public int DownloadThreads { get; set; } = 4;

    public UpdateService(GitHubReleaseClient client)
    {
        _client = client;
        // 去掉末尾的目录分隔符，避免 bat 脚本中引号提前闭合
        _appDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>获取当前应用版本号</summary>
    public static Version GetCurrentVersion()
    {
        var asm = Assembly.GetEntryAssembly();
        return asm?.GetName().Version ?? new Version(1, 0, 0);
    }

    /// <summary>检查更新</summary>
    public async Task<UpdateInfo?> CheckUpdateAsync()
    {
        var currentVersion = GetCurrentVersion();
        return await _client.GetLatestUpdateAsync(currentVersion);
    }

    /// <summary>
    /// 下载安装包并启动更新。
    /// 下载完成后生成更新脚本：等待主进程退出 → 启动 EXE 安装程序 → 退出当前应用。
    /// </summary>
    public async Task DownloadAndInstallAsync(UpdateInfo info, IProgress<(long downloaded, long total)>? progress = null)
    {
        var exePath = await DownloadInstallerAsync(info, progress);
        var tempDir = Path.GetDirectoryName(exePath)!;

        // 生成更新脚本：等待主进程退出 → 启动安装程序 → 清理临时文件
        var scriptPath = Path.Combine(tempDir, "update.bat");
        var pid = Process.GetCurrentProcess().Id;

        var lines = new List<string>
        {
            "@echo off",
            "",
            "rem 等待主进程退出",
            ":wait_loop",
            $"tasklist /fi \"PID eq {pid}\" 2>nul | find /i \"{pid}\" >nul",
            "if not errorlevel 1 (",
            "    timeout /t 1 /nobreak >nul",
            "    goto wait_loop",
            ")",
            "timeout /t 1 /nobreak >nul",
            "",
            "rem 启动安装程序",
            $"start \"\" \"{exePath}\"",
            "",
            "rem 安装完成后清理临时文件（延迟等待安装完成）",
            "timeout /t 10 /nobreak >nul",
            $"rd /s /q \"{tempDir}\" 2>nul",
            "",
            "exit"
        };
        var script = string.Join("\r\n", lines);
        File.WriteAllText(scriptPath, script, System.Text.Encoding.Default);

        // 启动更新脚本（必须用 ShellExecute 才能执行 start 等命令）
        Process.Start(new ProcessStartInfo
        {
            FileName = scriptPath,
            CreateNoWindow = true,
            UseShellExecute = true,
            WorkingDirectory = tempDir,
            WindowStyle = ProcessWindowStyle.Hidden
        });

        // 通过回调退出当前应用
        ShutdownApp?.Invoke();
    }

    /// <summary>
    /// 仅下载并校验安装包，返回本地文件路径（不退出程序，便于复用与验证）。
    /// 服务器支持 Range 且文件足够大时启用多线程分片下载；不支持或分片失败时自动回退单线程。
    /// </summary>
    public async Task<string> DownloadInstallerAsync(
        UpdateInfo info,
        IProgress<(long downloaded, long total)>? progress = null,
        CancellationToken ct = default)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "QP11_Update");
        // 强制清理旧临时目录（可能被上次未完成的更新残留）
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        Directory.CreateDirectory(tempDir);

        var exePath = Path.Combine(tempDir, $"setup_v{info.Version}.exe");

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };

        // 记录下载 URL 用于调试；配置代理时拼接加速前缀
        var downloadUrl = info.DownloadUrl;
        if (!string.IsNullOrEmpty(DownloadProxy))
            downloadUrl = $"{DownloadProxy.TrimEnd('/')}/{downloadUrl.TrimStart('/')}";
        System.Diagnostics.Debug.WriteLine($"[Update] Download URL: {downloadUrl}");
        System.Diagnostics.Debug.WriteLine($"[Update] Expected file size: {info.FileSize}");

        // 探测是否支持 Range 分片（同时拿到重定向后的最终地址、总大小与 Content-Type）
        var probe = await ProbeDownloadAsync(http, downloadUrl, info.FileSize, ct);
        var total = probe.TotalSize > 0 ? probe.TotalSize : info.FileSize;
        var contentType = probe.ContentType;

        var useParallel = probe.SupportsRange && DownloadThreads > 1 && total >= ParallelDownloadThresholdBytes;
        if (useParallel)
        {
            try
            {
                System.Diagnostics.Debug.WriteLine($"[Update] 多线程下载: threads={DownloadThreads}, total={total}");
                await DownloadParallelAsync(http, probe, exePath, total, progress, ct);
            }
            catch (Exception ex)
            {
                // 分片不受支持/代理异常/分片失败：清理半成品后回退单线程，保证更新可用
                System.Diagnostics.Debug.WriteLine($"[Update] 多线程下载失败，回退单线程: {ex.Message}");
                CleanupPartFiles(exePath);
                try { if (File.Exists(exePath)) File.Delete(exePath); } catch { }
                progress?.Report((0, total));

                // 分片失败可能发生在签名下载地址过期后，回退前重新探测一次拿新地址
                try { probe = await ProbeDownloadAsync(http, downloadUrl, info.FileSize, ct); }
                catch (Exception probeEx) { System.Diagnostics.Debug.WriteLine($"[Update] 回退前重新探测失败，继续使用原地址: {probeEx.Message}"); }

                await DownloadSingleAsync(http, probe, exePath, total, progress, ct);
            }
        }
        else
        {
            System.Diagnostics.Debug.WriteLine("[Update] 单线程下载");
            await DownloadSingleAsync(http, probe, exePath, total, progress, ct);
        }

        // 校验文件完整性
        var fileInfo = new FileInfo(exePath);
        if (fileInfo.Length == 0)
            throw new InvalidOperationException("下载的文件为空，请检查网络连接后重试。");
        if (total > 0 && fileInfo.Length != total)
            throw new InvalidOperationException($"下载文件大小不匹配：期望 {total} 字节，实际 {fileInfo.Length} 字节");

        // 检查是否为有效的 PE/EXE 文件（MZ 魔数）
        var header = new byte[(int)Math.Min(200L, fileInfo.Length)];
        using (var headerStream = File.OpenRead(exePath))
        {
            _ = headerStream.Read(header, 0, header.Length);
        }
        if (header.Length < 2 || header[0] != 0x4D || header[1] != 0x5A)
        {
            File.Delete(exePath);
            var preview = System.Text.Encoding.UTF8.GetString(header);
            System.Diagnostics.Debug.WriteLine($"[Update] Not an EXE! First bytes: {BitConverter.ToString(header.Take(16).ToArray())}");
            System.Diagnostics.Debug.WriteLine($"[Update] Content preview: {preview}");
            throw new InvalidOperationException(
                $"下载内容不是有效的 EXE 安装文件！\n" +
                $"URL: {downloadUrl}\n" +
                $"Content-Type: {contentType}\n" +
                $"下载大小: {fileInfo.Length} 字节\n\n" +
                $"可能原因：GitHub Release 中未上传正确的 EXE 安装包附件。");
        }

        // MD5 校验
        if (!string.IsNullOrEmpty(info.Md5))
        {
            using var md5 = MD5.Create();
            using var checkStream = File.OpenRead(exePath);
            var hash = BitConverter.ToString(md5.ComputeHash(checkStream))
                .Replace("-", "").ToLowerInvariant();
            if (hash != info.Md5.ToLowerInvariant())
            {
                File.Delete(exePath);
                throw new InvalidOperationException("文件校验失败，安装包可能已被篡改，请稍后重试。");
            }
        }

        return exePath;
    }

    /// <summary>
    /// 探测下载地址：发一个 0-0 的 Range 请求。
    /// 206 表示支持分片，并从 Content-Range 拿到完整文件大小；200 表示服务器忽略 Range。
    /// 同时记录重定向后的最终地址（GitHub 会跳转到带签名的 CDN 地址）。
    /// </summary>
    private async Task<DownloadProbe> ProbeDownloadAsync(
        HttpClient http, string url, long fallbackSize, CancellationToken ct)
    {
        var probeUri = new Uri(url);
        using var request = CreateRequest(url, attachAuth: !string.IsNullOrEmpty(AccessToken));
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var finalUri = response.RequestMessage?.RequestUri ?? probeUri;
        var contentType = response.Content.Headers.ContentType?.ToString() ?? "unknown";
        var supportsRange = response.StatusCode == HttpStatusCode.PartialContent;
        var total = response.Content.Headers.ContentRange?.Length
                    ?? response.Content.Headers.ContentLength
                    ?? fallbackSize;

        // 只有最终地址与请求地址同主机时才继续带令牌（重定向到 CDN 后无需、也不应携带）
        var attachAuth = !string.IsNullOrEmpty(AccessToken) && SameHost(finalUri, probeUri);

        System.Diagnostics.Debug.WriteLine(
            $"[Update] Probe: status={(int)response.StatusCode}, range={supportsRange}, total={total}, final={finalUri}");

        return new DownloadProbe(finalUri.ToString(), total, supportsRange, attachAuth, contentType);
    }

    /// <summary>单线程流式下载（原有逻辑，作为多线程不可用时的回退）</summary>
    private async Task DownloadSingleAsync(
        HttpClient http, DownloadProbe probe, string exePath, long totalHint,
        IProgress<(long downloaded, long total)>? progress, CancellationToken ct)
    {
        using var request = CreateRequest(probe.FinalUrl, probe.AttachAuthorization);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? totalHint;
        var downloaded = 0L;
        var buffer = new byte[256 * 1024];

        using var contentStream = await response.Content.ReadAsStreamAsync(ct);
        using var fileStream = new FileStream(exePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        int read;
        while ((read = await contentStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
            downloaded += read;
            progress?.Report((downloaded, total));
        }
        progress?.Report((downloaded, total));
    }

    /// <summary>
    /// 多线程分片下载：按 Range 切成 N 段并发下载到 .part 文件，全部完成后按顺序合并。
    /// 任一分片失败（服务器不支持/返回异常/字节数不符）都会抛出，由上层回退单线程。
    /// </summary>
    private async Task DownloadParallelAsync(
        HttpClient http, DownloadProbe probe, string exePath, long total,
        IProgress<(long downloaded, long total)>? progress, CancellationToken ct)
    {
        var threads = Math.Clamp(DownloadThreads, 2, 8);
        var maxBySize = (int)Math.Max(1, total / MinSegmentBytes);
        var segmentCount = Math.Max(2, Math.Min(threads, maxBySize));
        var partPaths = new string[segmentCount];
        var downloaded = new long[1];
        var reportGate = new object();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = new List<Task>(segmentCount);

        try
        {
            for (var i = 0; i < segmentCount; i++)
            {
                var index = i;
                var start = total * index / segmentCount;
                var end = index == segmentCount - 1 ? total - 1 : total * (index + 1) / segmentCount - 1;
                var partPath = $"{exePath}.part{index}";
                partPaths[index] = partPath;

                tasks.Add(Task.Run(async () =>
                {
                    using var request = CreateRequest(probe.FinalUrl, probe.AttachAuthorization);
                    request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);

                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    if (response.StatusCode != HttpStatusCode.PartialContent)
                        throw new InvalidOperationException($"服务器未返回分片内容（HTTP {(int)response.StatusCode}）");

                    var expected = end - start + 1;
                    var buffer = new byte[128 * 1024];
                    long received = 0;

                    using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
                    using var file = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                    int read;
                    while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token)) > 0)
                    {
                        if (received + read > expected)
                            throw new InvalidOperationException($"分片 {index + 1} 返回字节数超出预期");

                        await file.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                        received += read;

                        // lock 保证进度值按顺序上报，避免进度条回跳
                        lock (reportGate)
                        {
                            downloaded[0] += read;
                            progress?.Report((downloaded[0], total));
                        }
                    }

                    if (received != expected)
                        throw new InvalidOperationException($"分片 {index + 1} 下载不完整：{received}/{expected}");
                }, cts.Token));
            }

            await Task.WhenAll(tasks);
        }
        catch
        {
            cts.Cancel();
            try { await Task.WhenAll(tasks); } catch { }
            throw;
        }

        // 按分片顺序合并
        using (var output = new FileStream(exePath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
        {
            foreach (var partPath in partPaths)
            {
                using var input = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
                await input.CopyToAsync(output, cts.Token);
            }
        }
        CleanupPartFiles(exePath);
    }

    private HttpRequestMessage CreateRequest(string url, bool attachAuth)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (attachAuth && !string.IsNullOrEmpty(AccessToken))
            request.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", AccessToken);
        return request;
    }

    private static bool SameHost(Uri a, Uri b) =>
        string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;

    private static void CleanupPartFiles(string exePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            foreach (var path in Directory.GetFiles(dir, Path.GetFileName(exePath) + ".part*"))
                File.Delete(path);
        }
        catch { }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _client.Dispose();
            _disposed = true;
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>下载探测结果</summary>
    private sealed class DownloadProbe
    {
        public DownloadProbe(string finalUrl, long totalSize, bool supportsRange, bool attachAuthorization, string contentType)
        {
            FinalUrl = finalUrl;
            TotalSize = totalSize;
            SupportsRange = supportsRange;
            AttachAuthorization = attachAuthorization;
            ContentType = contentType;
        }

        public string FinalUrl { get; }
        public long TotalSize { get; }
        public bool SupportsRange { get; }
        public bool AttachAuthorization { get; }
        public string ContentType { get; }
    }
}
