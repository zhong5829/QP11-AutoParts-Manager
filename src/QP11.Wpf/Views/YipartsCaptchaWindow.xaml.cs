using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Serilog;

namespace QP11.Wpf.Views;

/// <summary>
/// 宜配网（跑街令）短信验证码前置的顶象滑块验证窗口。
/// 内嵌 WebView2 加载顶象 H5 验证码（appId 与跑街令 App 一致），人工滑动通过后把 token 带回调用方。
/// </summary>
public partial class YipartsCaptchaWindow : Window
{
    /// <summary>顶象 appId（与跑街令 App 内一致）</summary>
    private const string DingxiangAppId = "207e27b7f25507104d966ddfba8a2382";
    private const string DingxiangApiServer = "https://cap.dingxiang-inc.com";
    private const string VirtualHost = "pjl.paojd.cn";

    /// <summary>验证通过后拿到的 token（传给发短信接口的 captcha 参数）</summary>
    public string? Token { get; private set; }

    /// <summary>模态弹出验证码窗口，返回验证 token；取消/失败返回 null</summary>
    public static string? ShowAndGetToken(Window owner)
    {
        var win = new YipartsCaptchaWindow { Owner = owner };
        return win.ShowDialog() == true ? win.Token : null;
    }

    public YipartsCaptchaWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await InitAsync();
    }

    private async Task InitAsync()
    {
        try
        {
            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QP11", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            await webView.EnsureCoreWebView2Async(env);

            var core = webView.CoreWebView2;
            core.WebMessageReceived += OnWebMessage;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;

            var htmlDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QP11", "captcha");
            Directory.CreateDirectory(htmlDir);
            var htmlPath = Path.Combine(htmlDir, "yiparts_captcha.html");
            File.WriteAllText(htmlPath, BuildHtml(), new UTF8Encoding(false));

            // 映射到 pjl.paojd.cn 域名下加载，尽量贴近宜配网自有域名环境
            core.NavigationCompleted += (_, args) =>
            {
                if (args.IsSuccess)
                {
                    txtHint.Text = "请向右拖动滑块完成拼图";
                    txtHint.Foreground = System.Windows.Media.Brushes.Gray;
                }
                else
                {
                    txtHint.Text = "验证码页面加载失败，请检查网络后重试";
                    txtHint.Foreground = System.Windows.Media.Brushes.Firebrick;
                }
            };
            core.SetVirtualHostNameToFolderMapping(VirtualHost, htmlDir, CoreWebView2HostResourceAccessKind.Allow);
            core.Navigate($"https://{VirtualHost}/{Path.GetFileName(htmlPath)}");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "宜配网验证码窗口初始化失败");
            txtHint.Text = "验证码组件加载失败：" + ex.Message;
            txtHint.Foreground = System.Windows.Media.Brushes.Firebrick;
        }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var raw = e.TryGetWebMessageAsString();
            if (string.IsNullOrEmpty(raw)) return;
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            switch (type)
            {
                case "ready":
                    txtHint.Text = "请向右拖动滑块完成拼图";
                    txtHint.Foreground = System.Windows.Media.Brushes.Gray;
                    break;
                case "success":
                    var token = root.TryGetProperty("token", out var tk) ? tk.GetString() : null;
                    if (string.IsNullOrEmpty(token))
                    {
                        txtHint.Text = "验证未通过，请重试";
                        return;
                    }
                    Token = token;
                    DialogResult = true;
                    break;
                case "fail":
                    txtHint.Text = "验证失败，请重新滑动";
                    txtHint.Foreground = System.Windows.Media.Brushes.Firebrick;
                    break;
                case "closed":
                    txtHint.Text = "验证码已关闭，请点击“发送验证码”重试";
                    break;
                case "error":
                    var msg = root.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
                    txtHint.Text = "验证码加载失败：" + msg;
                    txtHint.Foreground = System.Windows.Media.Brushes.Firebrick;
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "宜配网验证码消息解析失败");
        }
    }

    private static string BuildHtml()
    {
        return $$"""
<!doctype html>
<html>
<head>
<meta charset="utf-8">
<title>captcha</title>
<style>
html,body{margin:0;padding:0;background:#fff;font-family:"Microsoft YaHei",Arial,sans-serif}
#c1{width:330px;margin:16px auto 0}
#msg{margin:12px auto 0;text-align:center;color:#666;font-size:13px;width:330px;line-height:1.5}
</style>
</head>
<body>
<div id="c1"></div>
<div id="msg">正在加载验证码...</div>
<script src="https://cdn.dingxiang-inc.com/ctu-group/captcha-ui/v5/index.js" crossorigin="anonymous"></script>
<script>
(function () {
  function send(o) {
    try { if (window.chrome && chrome.webview) chrome.webview.postMessage(JSON.stringify(o)); } catch (e) { }
  }
  function setMsg(t) { document.getElementById('msg').textContent = t; }
  try {
    if (!window._dx || !_dx.Captcha) {
      setMsg('验证码组件加载失败，请检查网络');
      send({ type: 'error', msg: '验证码组件加载失败' });
      return;
    }
    _dx.Captcha(document.getElementById('c1'), {
      appId: '{{DingxiangAppId}}',
      apiServer: '{{DingxiangApiServer}}',
      style: 'embed',
      success: function (token) { send({ type: 'success', token: token }); },
      fail: function () { send({ type: 'fail' }); },
      close: function () { send({ type: 'closed' }); },
      ready: function () { setMsg('请向右拖动滑块完成拼图'); send({ type: 'ready' }); }
    });
  } catch (err) {
    setMsg('验证码加载失败：' + err);
    send({ type: 'error', msg: String(err) });
  }
})();
</script>
</body>
</html>
""";
    }
}
