using System.Net;

namespace PS4Trophy.Web;

/// <summary>
/// Cliente HTTP leve para capturar páginas do PSNProfiles sem depender de Selenium/ChromeDriver,
/// indicando fallback automático para a aba/modal WebView2 integrada caso o site exija verificação no navegador.
/// </summary>
public sealed class PsnProfilesClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly PsnProfilesParser _parser;

    public PsnProfilesClient(PsnProfilesParser? parser = null)
    {
        _parser = parser ?? new PsnProfilesParser();

        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true
        };

        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9,pt-BR;q=0.8");
    }

    public async Task<PsnProfilesParseResult> FetchAndParseAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new PsnProfilesParseResult(false, false, string.Empty, string.Empty, 0, Array.Empty<Core.Models.PsnProfileTrophyRecord>(), "URL inválida.");
        }

        try
        {
            using var resp = await _http.GetAsync(uri, ct);
            string html = await resp.Content.ReadAsStringAsync(ct);

            if ((int)resp.StatusCode is 403 or 429 or 503)
            {
                return new PsnProfilesParseResult(
                    false,
                    true,
                    string.Empty,
                    string.Empty,
                    0,
                    Array.Empty<Core.Models.PsnProfileTrophyRecord>(),
                    $"HTTP {(int)resp.StatusCode} — abrir no navegador integrado WebView2 para concluir.");
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new PsnProfilesParseResult(
                    false,
                    false,
                    string.Empty,
                    string.Empty,
                    0,
                    Array.Empty<Core.Models.PsnProfileTrophyRecord>(),
                    $"Falha HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).");
            }

            return await _parser.ParseHtmlAsync(html, url, ct);
        }
        catch (TaskCanceledException)
        {
            return new PsnProfilesParseResult(false, true, string.Empty, string.Empty, 0, Array.Empty<Core.Models.PsnProfileTrophyRecord>(), "Tempo esgotado na requisição HTTP.");
        }
        catch (Exception ex)
        {
            return new PsnProfilesParseResult(false, true, string.Empty, string.Empty, 0, Array.Empty<Core.Models.PsnProfileTrophyRecord>(), ex.Message);
        }
    }

    public Task<PsnProfilesParseResult> ParseBrowserHtmlAsync(string html, string url, CancellationToken ct = default)
        => _parser.ParseHtmlAsync(html, url, ct);

    public void Dispose()
    {
        _http.Dispose();
    }
}
