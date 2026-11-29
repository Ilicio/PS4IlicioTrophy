using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Dom;
using PS4Trophy.Core.Models;

namespace PS4Trophy.Web;

public sealed record PsnProfilesParseResult(
    bool Success,
    bool RequiresInteractiveBrowser,
    string GameTitle,
    string PlayerName,
    double CompletionPct,
    IReadOnlyList<PsnProfileTrophyRecord> Trophies,
    string? ErrorMessage);

/// <summary>
/// Analisa o HTML de uma página de troféus de usuário no PSNProfiles usando AngleSharp,
/// extraindo título, tipo (Platina/Ouro/Prata/Bronze), grupo Base/DLC e timestamp UTC.
/// </summary>
public sealed partial class PsnProfilesParser
{
    public async Task<PsnProfilesParseResult> ParseHtmlAsync(string html, string sourceUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return new PsnProfilesParseResult(false, false, string.Empty, string.Empty, 0, Array.Empty<PsnProfileTrophyRecord>(), "HTML vazio.");
        }

        var context = BrowsingContext.New(Configuration.Default);
        var document = await context.OpenAsync(req => req.Content(html), ct);

        var boxes = document.QuerySelectorAll(".box.no-top-border, .box");
        var leafTables = document.QuerySelectorAll("table")
            .Where(t => t.QuerySelector("table") == null &&
                        t.QuerySelector("tr td a.title, tr.completed, .typo-top-date") != null)
            .ToList();

        if (boxes.Length == 0 && leafTables.Count == 0)
        {
            bool gate = LooksLikeBotGate(html);
            return new PsnProfilesParseResult(
                false,
                true,
                string.Empty,
                ExtractPlayerFromUrl(sourceUrl),
                0,
                Array.Empty<PsnProfileTrophyRecord>(),
                gate
                    ? "O PSNProfiles solicitou verificação no navegador."
                    : "Contêineres de troféus (.box.no-top-border) não encontrados. Pode exigir carregamento completo no navegador.");
        }

        string playerName = ExtractPlayerFromUrl(sourceUrl);
        if (string.IsNullOrWhiteSpace(playerName))
        {
            playerName = document.QuerySelector(".user-bar .username, .dropdown-toggle.username")?.TextContent?.Trim() ?? "Platinador";
        }

        string gameTitle = document.QuerySelector(".title-bar h3")?.TextContent?.Trim()
            ?? document.QuerySelector("h3")?.TextContent?.Trim()
            ?? string.Empty;
        gameTitle = Regex.Replace(gameTitle, @"\s+Trophies\s*$", "", RegexOptions.IgnoreCase).Trim();
        if (!string.IsNullOrWhiteSpace(playerName) && playerName != "Platinador")
        {
            gameTitle = Regex.Replace(
                gameTitle,
                @"^" + Regex.Escape(playerName) + @"\s*(?:'s|’s|'|’|›|»|>)?\s*",
                string.Empty,
                RegexOptions.IgnoreCase).Trim();
        }
        int sepIdx = gameTitle.IndexOf('›');
        if (sepIdx >= 0 && sepIdx < gameTitle.Length - 1)
            gameTitle = gameTitle[(sepIdx + 1)..].Trim();

        double completionPct = ParseCompletionPct(document);

        var records = new List<PsnProfileTrophyRecord>();
        var seenRows = new HashSet<IElement>();
        int seq = 0;

        // Mapeia cada tabela folha de troféus ao seu rótulo de grupo (Base / DLC)
        var tableGroups = new List<(IElement Table, string GroupLabel)>();
        if (boxes.Length > 0)
        {
            int boxGroupIdx = 0;
            foreach (var box in boxes)
            {
                var tablesInBox = box.QuerySelectorAll("table")
                    .Where(t => t.QuerySelector("table") == null &&
                                t.QuerySelector("tr td a.title, tr.completed, .typo-top-date") != null)
                    .ToList();

                if (tablesInBox.Count == 0) continue;

                string boxLabel = box.QuerySelector(":scope > span.title, :scope > h3, :scope > .title-bar, span.title, h3, .title-bar")?.TextContent?.Trim()
                    ?? (boxGroupIdx == 0 ? "Jogo Base" : $"DLC {boxGroupIdx}");
                if (boxGroupIdx == 0 && string.IsNullOrWhiteSpace(boxLabel)) boxLabel = "Jogo Base";

                foreach (var tbl in tablesInBox)
                {
                    if (tableGroups.Any(x => ReferenceEquals(x.Table, tbl)))
                        continue;

                    string tblLabel = tbl.PreviousElementSibling?.QuerySelector("span.title, h3")?.TextContent?.Trim()
                        ?? (tbl.PreviousElementSibling?.TagName.Equals("H3", StringComparison.OrdinalIgnoreCase) == true
                            ? tbl.PreviousElementSibling.TextContent.Trim()
                            : null)
                        ?? boxLabel;
                    tableGroups.Add((tbl, string.IsNullOrWhiteSpace(tblLabel) ? boxLabel : tblLabel));
                }
                boxGroupIdx++;
            }
        }

        foreach (var tbl in leafTables)
        {
            if (!tableGroups.Any(x => ReferenceEquals(x.Table, tbl)))
                tableGroups.Add((tbl, tableGroups.Count == 0 ? "Jogo Base" : $"DLC {tableGroups.Count}"));
        }

        foreach (var (trophyTable, groupLabel) in tableGroups)
        {
            foreach (var row in trophyTable.QuerySelectorAll("tr"))
            {
                if (!seenRows.Add(row)) continue;

                var cells = row.QuerySelectorAll("td");
                if (cells.Length < 2) continue;

                var titleEl = row.QuerySelector("a.title");
                if (titleEl == null) continue;

                string? href = titleEl.GetAttribute("href");
                if (!string.IsNullOrWhiteSpace(href) &&
                    !href.Contains("/trophy", StringComparison.OrdinalIgnoreCase) &&
                    !href.Contains("/t/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string trophyTitle = titleEl.TextContent?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(trophyTitle)) continue;

                TrophyGrade? grade = DetectGrade(row);
                DateTime? unlockedUtc = ExtractRowTimestampUtc(row, cells);

                if (grade == null && unlockedUtc == null) continue;
                if (unlockedUtc == null &&
                    (string.Equals(trophyTitle, groupLabel, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(trophyTitle, playerName, StringComparison.OrdinalIgnoreCase) ||
                     trophyTitle.Equals("Base Game", StringComparison.OrdinalIgnoreCase) ||
                     trophyTitle.Equals("Jogo Base", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                records.Add(new PsnProfileTrophyRecord(seq++, trophyTitle, grade, groupLabel, unlockedUtc));
            }
        }

        if (records.Count == 0 || records.All(r => r.UnlockedAtUtc == null))
        {
            bool missingPlayerSegment = string.IsNullOrWhiteSpace(ExtractPlayerFromUrl(sourceUrl));
            string errMsg = missingPlayerSegment
                ? "Esta URL não aponta para o perfil de um jogador no PSNProfiles. Use o link completo (ex: https://psnprofiles.com/trophies/ID-jogo/NomeDoJogador)."
                : "Nenhum troféu conquistado com data válida foi encontrado nesta página.";

            return new PsnProfilesParseResult(
                false,
                false,
                gameTitle,
                playerName,
                completionPct,
                records,
                errMsg);
        }

        return new PsnProfilesParseResult(true, false, gameTitle, playerName, completionPct, records, null);
    }

    public static bool LooksLikeBotGate(string html)
    {
        return html.Contains("Just a moment...", StringComparison.OrdinalIgnoreCase)
            || html.Contains("cf-browser-verification", StringComparison.OrdinalIgnoreCase)
            || html.Contains("challenge-platform", StringComparison.OrdinalIgnoreCase)
            || html.Contains("Attention Required! | Cloudflare", StringComparison.OrdinalIgnoreCase)
            || html.Contains("Verify you are human", StringComparison.OrdinalIgnoreCase);
    }

    public static DateTime? ParsePsnDateToUtc(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string cleaned = MultiSpaceRegex().Replace(raw.Replace('\n', ' ').Replace('\r', ' ').Replace(",", " "), " ").Trim();
        cleaned = OrdinalSuffixRegex().Replace(cleaned, "$1");
        cleaned = Regex.Replace(cleaned, @"\bSept\b", "Sep", RegexOptions.IgnoreCase);
        cleaned = NormalizeLocalizedMonthTokens(cleaned);

        string[] formats =
        [
            "d MMM yyyy h:mm:ss tt",
            "d MMM yyyy hh:mm:ss tt",
            "d MMM yyyy h:mm tt",
            "d MMM yyyy hh:mm tt",
            "d MMM yyyy H:mm:ss",
            "d MMM yyyy HH:mm:ss",
            "d MMM yyyy H:mm",
            "d MMM yyyy HH:mm",
            "MMM d yyyy h:mm:ss tt",
            "MMM d yyyy h:mm tt",
            "MMM d yyyy H:mm:ss",
            "MMM d yyyy H:mm",
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-dd HH:mm",
            "d MMM yyyy"
        ];

        if (DateTime.TryParseExact(cleaned, formats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime dt))
        {
            return dt;
        }

        var m12 = PsnRegex().Match(cleaned);
        if (m12.Success)
        {
            string timePart = m12.Groups[4].Value;
            string fmt = timePart.Count(c => c == ':') == 2 ? "d MMM yyyy h:mm:ss tt" : "d MMM yyyy h:mm tt";
            string normalized = $"{m12.Groups[1].Value} {m12.Groups[2].Value} {m12.Groups[3].Value} {timePart} {m12.Groups[5].Value.ToUpperInvariant()}";
            if (DateTime.TryParseExact(normalized, fmt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dt))
            {
                return dt;
            }
        }

        var m24 = Psn24Regex().Match(cleaned);
        if (m24.Success)
        {
            string timePart = m24.Groups[4].Value;
            string fmt = timePart.Count(c => c == ':') == 2 ? "d MMM yyyy H:mm:ss" : "d MMM yyyy H:mm";
            string normalized = $"{m24.Groups[1].Value} {m24.Groups[2].Value} {m24.Groups[3].Value} {timePart}";
            if (DateTime.TryParseExact(normalized, fmt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dt))
            {
                return dt;
            }
        }

        var mRev = PsnMonthFirstRegex().Match(cleaned);
        if (mRev.Success)
        {
            string timePart = mRev.Groups[4].Value;
            string ampm = mRev.Groups[5].Value;
            if (!string.IsNullOrEmpty(ampm))
            {
                string fmt = timePart.Count(c => c == ':') == 2 ? "MMM d yyyy h:mm:ss tt" : "MMM d yyyy h:mm tt";
                string normalized = $"{mRev.Groups[1].Value} {mRev.Groups[2].Value} {mRev.Groups[3].Value} {timePart} {ampm.ToUpperInvariant()}";
                if (DateTime.TryParseExact(normalized, fmt, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dt))
                {
                    return dt;
                }
            }
            else
            {
                string fmt = timePart.Count(c => c == ':') == 2 ? "MMM d yyyy H:mm:ss" : "MMM d yyyy H:mm";
                string normalized = $"{mRev.Groups[1].Value} {mRev.Groups[2].Value} {mRev.Groups[3].Value} {timePart}";
                if (DateTime.TryParseExact(normalized, fmt, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dt))
                {
                    return dt;
                }
            }
        }

        return null;
    }

    private static DateTime? ExtractRowTimestampUtc(IElement row, IHtmlCollection<IElement> cells)
    {
        string? top = row.QuerySelector(".typo-top-date")?.TextContent?.Trim();
        string? bottom = row.QuerySelector(".typo-bottom-date")?.TextContent?.Trim();
        if (!string.IsNullOrWhiteSpace(top))
        {
            string combined = !string.IsNullOrWhiteSpace(bottom) ? $"{top} {bottom}" : top;
            var dt = ParsePsnDateToUtc(combined);
            if (dt.HasValue) return dt;
        }

        string? genericTop = row.QuerySelector(".typo-top")?.TextContent?.Trim();
        string? genericBottom = row.QuerySelector(".typo-bottom")?.TextContent?.Trim();
        if (!string.IsNullOrWhiteSpace(genericTop) && !genericTop.Contains('%'))
        {
            string combined = !string.IsNullOrWhiteSpace(genericBottom) ? $"{genericTop} {genericBottom}" : genericTop;
            var dt = ParsePsnDateToUtc(combined);
            if (dt.HasValue) return dt;
        }

        foreach (var attrEl in row.QuerySelectorAll("time[datetime], [title], [data-date]"))
        {
            string? cand = attrEl.GetAttribute("datetime") ?? attrEl.GetAttribute("data-date") ?? attrEl.GetAttribute("title");
            if (string.IsNullOrWhiteSpace(cand)) continue;
            var dt = ParsePsnDateToUtc(cand);
            if (dt.HasValue) return dt;
        }

        for (int i = 2; i < cells.Length; i++)
        {
            string text = cells[i].TextContent;
            if (string.IsNullOrWhiteSpace(text)) continue;
            var dt = ParsePsnDateToUtc(text);
            if (dt.HasValue) return dt;
        }

        return ParsePsnDateToUtc(row.TextContent);
    }

    private static string NormalizeLocalizedMonthTokens(string text)
    {
        text = Regex.Replace(text, @"\bFev\b", "Feb", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bAbr\b", "Apr", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bMai\b", "May", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bAgo\b", "Aug", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bSet\b", "Sep", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bOut\b", "Oct", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bDez\b", "Dec", RegexOptions.IgnoreCase);
        return text;
    }

    private static TrophyGrade? DetectGrade(IElement row)
    {
        var imgs = row.QuerySelectorAll("img, span");
        foreach (var el in imgs)
        {
            string hint = string.Join(' ',
                el.GetAttribute("title") ?? "",
                el.GetAttribute("alt") ?? "",
                el.GetAttribute("src") ?? "",
                el.ClassName ?? "").ToLowerInvariant();

            if (hint.Contains("platinum") || hint.Contains("platina")) return TrophyGrade.Platinum;
            if (hint.Contains("gold") || hint.Contains("ouro")) return TrophyGrade.Gold;
            if (hint.Contains("silver") || hint.Contains("prata")) return TrophyGrade.Silver;
            if (hint.Contains("bronze")) return TrophyGrade.Bronze;
        }
        return null;
    }

    private static double ParseCompletionPct(IDocument doc)
    {
        string text = doc.QuerySelector(".progress-bar span, .completion")?.TextContent ?? string.Empty;
        var m = Regex.Match(text, @"(\d+(?:[.,]\d+)?)%");
        if (m.Success && double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double pct))
            return pct;
        return 0;
    }

    private static string ExtractPlayerFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return string.Empty;
        var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // Ex: /trophies/3671-batman-arkham-knight/Username
        return segs.Length >= 3 && segs[0].Equals("trophies", StringComparison.OrdinalIgnoreCase)
            ? Uri.UnescapeDataString(segs[2])
            : string.Empty;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"\b(\d{1,2})\s*(?:st|nd|rd|th)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OrdinalSuffixRegex();

    [GeneratedRegex(@"(\d{1,2})\s+([A-Za-z]{3})\s+(\d{4})\s+(\d{1,2}:\d{2}(?::\d{2})?)\s*(AM|PM)", RegexOptions.IgnoreCase)]
    private static partial Regex PsnRegex();

    [GeneratedRegex(@"(\d{1,2})\s+([A-Za-z]{3})\s+(\d{4})\s+(\d{1,2}:\d{2}(?::\d{2})?)", RegexOptions.IgnoreCase)]
    private static partial Regex Psn24Regex();

    [GeneratedRegex(@"([A-Za-z]{3})\s+(\d{1,2})\s+(\d{4})\s+(\d{1,2}:\d{2}(?::\d{2})?)\s*(AM|PM)?", RegexOptions.IgnoreCase)]
    private static partial Regex PsnMonthFirstRegex();
}
