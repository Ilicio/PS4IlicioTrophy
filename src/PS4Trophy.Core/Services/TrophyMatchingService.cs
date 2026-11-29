using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PS4Trophy.Core.Models;

namespace PS4Trophy.Core.Services;

/// <summary>
/// Realiza o pareamento inteligente entre troféus locais e registros capturados do PSNProfiles
/// priorizando Nome normalizado + Tipo/Grade, evitando desalinhamento por DLCs ou troféus ausentes.
/// </summary>
public sealed partial class TrophyMatchingService
{
    public IReadOnlyList<(TrophyEntry Local, PsnProfileTrophyRecord? Remote, string Strategy, double Confidence)> MatchTrophies(
        IReadOnlyList<TrophyEntry> localTrophies,
        IReadOnlyList<PsnProfileTrophyRecord> remoteRecords)
    {
        var cleanedRemote = remoteRecords
            .Where(r => !(r.UnlockedAtUtc == null &&
                         (!r.Grade.HasValue ||
                          string.Equals(r.Title, r.GroupLabel, StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(r.Title, "Base Game", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(r.Title, "Jogo Base", StringComparison.OrdinalIgnoreCase))))
            .ToList();
        if (cleanedRemote.Count > 0)
            remoteRecords = cleanedRemote;

        var usedRemoteIndices = new HashSet<int>();
        var results = new (TrophyEntry Local, PsnProfileTrophyRecord? Remote, string Strategy, double Confidence)[localTrophies.Count];

        // 1ª Passada: Nome normalizado + Grade idêntica
        for (int i = 0; i < localTrophies.Count; i++)
        {
            var local = localTrophies[i];
            string localNorm = NormalizeTitle(local.Name);
            if (string.IsNullOrEmpty(localNorm)) continue;

            for (int r = 0; r < remoteRecords.Count; r++)
            {
                if (usedRemoteIndices.Contains(r)) continue;
                var remote = remoteRecords[r];
                if (remote.Grade.HasValue && remote.Grade.Value != local.Grade) continue;

                if (NormalizeTitle(remote.Title) == localNorm)
                {
                    usedRemoteIndices.Add(r);
                    results[i] = (local, remote, "Nome + Tipo", 1.0);
                    break;
                }
            }
        }

        // 2ª Passada: Nome normalizado exato (independente do tipo)
        for (int i = 0; i < localTrophies.Count; i++)
        {
            if (results[i].Remote != null) continue;
            var local = localTrophies[i];
            string localNorm = NormalizeTitle(local.Name);
            if (string.IsNullOrEmpty(localNorm)) continue;

            for (int r = 0; r < remoteRecords.Count; r++)
            {
                if (usedRemoteIndices.Contains(r)) continue;
                if (NormalizeTitle(remoteRecords[r].Title) == localNorm)
                {
                    usedRemoteIndices.Add(r);
                    results[i] = (local, remoteRecords[r], "Nome Exato", 0.92);
                    break;
                }
            }
        }

        // 3ª Passada: Similaridade textual alta (>= 0.80) com mesmo tipo (evita falsos positivos em títulos curtos)
        for (int i = 0; i < localTrophies.Count; i++)
        {
            if (results[i].Remote != null) continue;
            var local = localTrophies[i];
            string localNorm = NormalizeTitle(local.Name);
            if (string.IsNullOrEmpty(localNorm) || localNorm.StartsWith("trofeu #", StringComparison.Ordinal))
                continue;

            int bestIdx = -1;
            double bestScore = 0;

            for (int r = 0; r < remoteRecords.Count; r++)
            {
                if (usedRemoteIndices.Contains(r)) continue;
                var remote = remoteRecords[r];
                if (remote.Grade.HasValue && remote.Grade.Value != local.Grade) continue;

                double score = ComputeSimilarity(localNorm, NormalizeTitle(remote.Title));
                if (score > bestScore && score >= 0.80)
                {
                    bestScore = score;
                    bestIdx = r;
                }
            }

            if (bestIdx >= 0)
            {
                usedRemoteIndices.Add(bestIdx);
                results[i] = (local, remoteRecords[bestIdx], "Nome Aproximado", Math.Round(bestScore, 2));
            }
        }

        // 4ª Passada: Correlação sequencial por índice + tipo (essencial quando pastas locais estão em PT-BR e PSNProfiles em Inglês)
        for (int i = 0; i < localTrophies.Count; i++)
        {
            if (results[i].Remote != null) continue;
            var local = localTrophies[i];

            if (i < remoteRecords.Count && !usedRemoteIndices.Contains(i))
            {
                var remote = remoteRecords[i];
                if (!remote.Grade.HasValue || remote.Grade.Value == local.Grade)
                {
                    usedRemoteIndices.Add(i);
                    results[i] = (local, remote, "Sequencial + Tipo", 0.88);
                    continue;
                }
            }
        }

        // 5ª Passada: Correlação sequencial relativa por grupo (Base vs DLCs caso o índice global tenha deslocado)
        var remoteGroups = BuildRemoteGroups(remoteRecords);
        var localGroupCounters = new Dictionary<int, int>();
        for (int i = 0; i < localTrophies.Count; i++)
        {
            int gKey = localTrophies[i].GroupId <= 0 ? 0 : localTrophies[i].GroupId;
            int localPosInGroup = localGroupCounters.TryGetValue(gKey, out int c) ? c : 0;
            localGroupCounters[gKey] = localPosInGroup + 1;

            if (results[i].Remote != null) continue;
            var local = localTrophies[i];

            if (gKey < remoteGroups.Count && localPosInGroup < remoteGroups[gKey].Count)
            {
                int rIdx = remoteGroups[gKey][localPosInGroup];
                if (!usedRemoteIndices.Contains(rIdx))
                {
                    var remote = remoteRecords[rIdx];
                    if (!remote.Grade.HasValue || remote.Grade.Value == local.Grade)
                    {
                        usedRemoteIndices.Add(rIdx);
                        results[i] = (local, remote, "Sequencial (Grupo + Tipo)", 0.82);
                        continue;
                    }
                }
            }
        }

        // 6ª Passada: Fallback sequencial puro por posição para os restantes ainda sem correspondência
        for (int i = 0; i < localTrophies.Count; i++)
        {
            if (results[i].Remote != null) continue;
            var local = localTrophies[i];

            if (i < remoteRecords.Count && !usedRemoteIndices.Contains(i))
            {
                usedRemoteIndices.Add(i);
                results[i] = (local, remoteRecords[i], "Sequencial (Posição)", 0.70);
            }
            else
            {
                results[i] = (local, null, "Sem correspondência", 0.0);
            }
        }

        return results;
    }

    private static List<List<int>> BuildRemoteGroups(IReadOnlyList<PsnProfileTrophyRecord> remoteRecords)
    {
        var groups = new List<List<int>>();
        string? currentLabel = null;
        foreach (var (rec, idx) in remoteRecords.Select((r, idx) => (r, idx)))
        {
            string label = rec.GroupLabel ?? string.Empty;
            if (groups.Count == 0 || !string.Equals(label, currentLabel, StringComparison.OrdinalIgnoreCase))
            {
                groups.Add(new List<int>());
                currentLabel = label;
            }
            groups[^1].Add(idx);
        }
        return groups;
    }

    public static string NormalizeTitle(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        string decomposed = text.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char ch in decomposed)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }

        string lower = sb.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
        lower = NonAlnumRegex().Replace(lower, " ");
        return MultiSpaceRegex().Replace(lower, " ").Trim();
    }

    private static double ComputeSimilarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1.0;

        int maxLen = Math.Max(a.Length, b.Length);
        int dist = LevenshteinDistance(a, b);
        return 1.0 - ((double)dist / maxLen);
    }

    private static int LevenshteinDistance(string s, string t)
    {
        int n = s.Length;
        int m = t.Length;
        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }

        return prev[m];
    }

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonAlnumRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();
}
