using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PS4Trophy.App;

/// <summary>
/// Janela auxiliar WebView2 para captura do PSNProfiles quando a requisição HTTP direta
/// exige renderização JS ou verificação humana. Monitora o DOM automaticamente e captura
/// os troféus sem exigir clique manual assim que a lista é renderizada.
/// </summary>
public sealed class PsnBrowserDialog : Form
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly WebView2 _webView;
    private readonly Button _captureBtn;
    private readonly Label _statusLabel;
    private readonly string _targetUrl;
    private readonly System.Windows.Forms.Timer _autoPollTimer;

    private bool _checkingDom;
    private bool _capturedDone;

    public string? CapturedHtml { get; private set; }
    public string FinalUrl { get; private set; }

    public PsnBrowserDialog(string url, Icon? appIcon, string userDataFolder)
    {
        _targetUrl = url;
        FinalUrl = url;

        Text = "PS4 Ilicio Trophy — Captura Automática PSNProfiles";
        Size = new Size(1120, 760);
        MinimumSize = new Size(880, 580);
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Color.FromArgb(30, 30, 30);
        ForeColor = Color.FromArgb(232, 232, 234);
        if (appIcon != null) Icon = appIcon;

        var topBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 46,
            BackColor = Color.FromArgb(42, 42, 43),
            Padding = new Padding(12, 8, 12, 8)
        };

        _statusLabel = new Label
        {
            Dock = DockStyle.Fill,
            Text = "Carregando página... A captura dos troféus ocorrerá automaticamente assim que a lista aparecer.",
            ForeColor = Color.FromArgb(208, 208, 212),
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Segoe UI", 9.5f)
        };

        _captureBtn = new Button
        {
            Dock = DockStyle.Right,
            Width = 175,
            Text = "Capturar Agora",
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(10, 132, 255),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _captureBtn.FlatAppearance.BorderSize = 0;
        _captureBtn.Click += async (_, _) => await CaptureCurrentDomAsync();

        topBar.Controls.Add(_statusLabel);
        topBar.Controls.Add(_captureBtn);

        _webView = new WebView2 { Dock = DockStyle.Fill };
        Controls.Add(_webView);
        Controls.Add(topBar);

        _autoPollTimer = new System.Windows.Forms.Timer { Interval = 600 };
        _autoPollTimer.Tick += async (_, _) => await PollForTrophyTableAsync();

        Load += async (_, _) =>
        {
            EnableDarkTitleBar(Handle);
            var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            await _webView.EnsureCoreWebView2Async(env);
            _webView.CoreWebView2.NavigationCompleted += async (_, e) =>
            {
                FinalUrl = _webView.Source?.ToString() ?? _targetUrl;
                if (e.IsSuccess)
                    await PollForTrophyTableAsync();
                if (!_capturedDone && !_autoPollTimer.Enabled)
                    _autoPollTimer.Start();
            };
            _webView.Source = new Uri(_targetUrl);
            _autoPollTimer.Start();
        };

        FormClosed += (_, _) =>
        {
            _autoPollTimer.Stop();
            _autoPollTimer.Dispose();
        };
    }

    private async Task PollForTrophyTableAsync()
    {
        if (_checkingDom || _capturedDone || IsDisposed || _webView.CoreWebView2 == null)
            return;

        _checkingDom = true;
        try
        {
            const string probeScript = """
                (() => {
                  const hasRows = document.querySelectorAll('.box tr.completed, .box .typo-top-date, table.zebra tr.completed, table.zebra a.title, .box.no-top-border tr td a.title').length > 0;
                  const title = (document.title || '').toLowerCase();
                  const body = (document.body && document.body.innerText ? document.body.innerText : '').slice(0, 600).toLowerCase();
                  const blocked = title.includes('just a moment') ||
                                  title.includes('attention required') ||
                                  body.includes('verify you are human') ||
                                  body.includes('checking your browser');
                  return { ready: hasRows && !blocked, blocked };
                })()
                """;

            string resultJson = await _webView.CoreWebView2.ExecuteScriptAsync(probeScript);
            using var doc = JsonDocument.Parse(resultJson);
            var root = doc.RootElement;
            bool ready = root.TryGetProperty("ready", out var rEl) && rEl.GetBoolean();
            bool blocked = root.TryGetProperty("blocked", out var bEl) && bEl.GetBoolean();

            if (ready)
            {
                _autoPollTimer.Stop();
                _statusLabel.Text = "Lista de troféus detectada! Capturando automaticamente...";
                await CaptureCurrentDomAsync();
                return;
            }

            if (blocked)
            {
                _statusLabel.Text = "Verificação humana detectada — conclua no navegador abaixo que a captura continuará automaticamente.";
            }
        }
        catch
        {
            // Ignora erro transitório durante redirecionamento de página
        }
        finally
        {
            _checkingDom = false;
        }
    }

    private async Task CaptureCurrentDomAsync()
    {
        if (_capturedDone || _webView.CoreWebView2 == null) return;
        _capturedDone = true;
        _autoPollTimer.Stop();
        _captureBtn.Enabled = false;
        _captureBtn.Text = "Extraindo...";
        try
        {
            string rawJson = await _webView.CoreWebView2.ExecuteScriptAsync("document.documentElement.outerHTML");
            CapturedHtml = JsonSerializer.Deserialize<string>(rawJson);
            FinalUrl = _webView.Source?.ToString() ?? _targetUrl;
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex)
        {
            _capturedDone = false;
            _captureBtn.Enabled = true;
            _captureBtn.Text = "Capturar Agora";
            _autoPollTimer.Start();
            MessageBox.Show($"Erro ao capturar HTML: {ex.Message}", "PS4 Ilicio Trophy", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void EnableDarkTitleBar(IntPtr hwnd)
    {
        int useDark = 1;
        _ = DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
    }
}
