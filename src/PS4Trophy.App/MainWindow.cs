using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using PS4Trophy.App.Bridge;

namespace PS4Trophy.App;

/// <summary>
/// Janela principal desktop (1240×820) com barra de título escura nativa Windows, ícone icone.ico
/// e Microsoft Edge WebView2 renderizando a interface Dark Pro 100% offline.
/// </summary>
public sealed class MainWindow : Form
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly WebBridge _bridge;
    private readonly WebView2 _webView;
    private readonly string _webViewUserDataDir;

    public MainWindow(WebBridge bridge)
    {
        _bridge = bridge;

        Text = "PS4 Ilicio Trophy";
        Size = new Size(1240, 820);
        MinimumSize = new Size(980, 660);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(30, 30, 30);

        string icoPath = ResolveIconPath();
        if (File.Exists(icoPath))
            Icon = new Icon(icoPath);

        _webViewUserDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PS4Trophy",
            "WebView2");
        Directory.CreateDirectory(_webViewUserDataDir);

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(30, 30, 30)
        };
        Controls.Add(_webView);

        _bridge.AttachUiContext(this, PushEventToWeb, OpenInteractivePsnBrowserAsync);

        Load += MainWindow_Load;
        FormClosing += (_, _) => _bridge.OnAppClosing();
    }

    private async void MainWindow_Load(object? sender, EventArgs e)
    {
        EnableDarkTitleBar(Handle);

        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, _webViewUserDataDir);
            await _webView.EnsureCoreWebView2Async(env);

            var settings = _webView.CoreWebView2.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = true;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;

            string wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "app.ps4trophy.local",
                wwwroot,
                CoreWebView2HostResourceAccessKind.Allow);

            // Rota customizada para servir capas locais fora de wwwroot de forma segura
            _webView.CoreWebView2.AddWebResourceRequestedFilter("https://cover.ps4trophy.local/*", CoreWebView2WebResourceContext.Image);
            _webView.CoreWebView2.WebResourceRequested += OnCoverResourceRequested;

            _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            _webView.Source = new Uri("https://app.ps4trophy.local/index.html");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Não foi possível inicializar o Microsoft Edge WebView2 Runtime.\n\nDetalhes: {ex.Message}",
                "PS4 Ilicio Trophy — Erro de Inicialização",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private void OnCoverResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            var uri = new Uri(e.Request.Uri);
            string npwr = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/'));
            var (stream, mime) = _bridge.OpenCoverStream(npwr);
            if (stream != null)
            {
                e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(
                    stream,
                    200,
                    "OK",
                    $"Content-Type: {mime}\r\nCache-Control: no-store, no-cache, must-revalidate\r\nPragma: no-cache");
                return;
            }
        }
        catch { }

        e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "");
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            string raw = e.WebMessageAsJson;
            string responseJson = await _bridge.HandleMessageAsync(raw);
            if (!IsDisposed && _webView.CoreWebView2 != null)
            {
                _webView.CoreWebView2.PostWebMessageAsJson(responseJson);
            }
        }
        catch (Exception ex)
        {
            PushEventToWeb("log", new { message = $"[Bridge Erro] {ex.Message}" });
        }
    }

    private void PushEventToWeb(string eventName, object payload)
    {
        if (IsDisposed) return;

        void Post()
        {
            if (IsDisposed || _webView.CoreWebView2 == null) return;
            string json = JsonSerializer.Serialize(new { type = "event", eventName, payload }, WebBridge.JsonOptions);
            _webView.CoreWebView2.PostWebMessageAsJson(json);
        }

        if (InvokeRequired) BeginInvoke(Post);
        else Post();
    }

    private Task<(string? html, string finalUrl)> OpenInteractivePsnBrowserAsync(string url)
    {
        var tcs = new TaskCompletionSource<(string?, string)>();
        void ShowDialogOnUi()
        {
            using var dlg = new PsnBrowserDialog(url, Icon, _webViewUserDataDir);
            if (dlg.ShowDialog(this) == DialogResult.OK)
                tcs.TrySetResult((dlg.CapturedHtml, dlg.FinalUrl));
            else
                tcs.TrySetResult((null, url));
        }

        if (InvokeRequired) BeginInvoke(ShowDialogOnUi);
        else ShowDialogOnUi();

        return tcs.Task;
    }

    private static string ResolveIconPath()
    {
        string local = Path.Combine(AppContext.BaseDirectory, "icone.ico");
        if (File.Exists(local)) return local;

        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, "imagens", "icone.ico");
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        return string.Empty;
    }

    private static void EnableDarkTitleBar(IntPtr hwnd)
    {
        int useDark = 1;
        _ = DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
    }
}
