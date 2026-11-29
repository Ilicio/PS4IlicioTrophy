using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PS4Trophy.Core.Models;

namespace PS4Trophy.Data;

public sealed record PsnProfileRow(
    long Id,
    string NpwrId,
    string PlayerName,
    string SourceUrl,
    string GameTitleWeb,
    int TotalCaptured,
    bool HasPlatinum,
    double CompletionPct,
    DateTime? FirstTrophyUtc,
    DateTime? LastTrophyUtc,
    string CapturedAt,
    int DlcGroupsCount = 0);

/// <summary>
/// Repositório SQLite para armazenar múltiplos perfis platinadores do PSNProfiles por jogo (NPWR).
/// </summary>
public sealed class PsnProfileRepository
{
    private readonly AppDbContext _db;

    public PsnProfileRepository(AppDbContext db)
    {
        _db = db;
    }

    public async Task<long> SaveProfileAsync(
        string npwrId,
        string playerName,
        string sourceUrl,
        string gameTitleWeb,
        double completionPct,
        IReadOnlyList<PsnProfileTrophyRecord> trophies,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            using var conn = _db.OpenConnection();
            using var tx = conn.BeginTransaction();

            var validDates = trophies.Where(t => t.UnlockedAtUtc.HasValue).Select(t => t.UnlockedAtUtc!.Value).ToList();
            DateTime? firstUtc = validDates.Count > 0 ? validDates.Min() : null;
            DateTime? lastUtc = validDates.Count > 0 ? validDates.Max() : null;
            bool hasPlat = trophies.Any(t => t.Grade == TrophyGrade.Platinum && t.UnlockedAtUtc.HasValue);

            string cleanUrl = string.IsNullOrWhiteSpace(sourceUrl)
                ? $"local://{npwrId}/{playerName}"
                : sourceUrl.Trim();

            using var upsert = conn.CreateCommand();
            upsert.Transaction = tx;
            upsert.CommandText = """
                INSERT INTO psn_profiles (
                    npwr_id, player_name, source_url, game_title_web, total_captured,
                    has_platinum, completion_pct, first_trophy_utc, last_trophy_utc, captured_at
                ) VALUES (
                    $npwr, $player, $url, $title, $total,
                    $plat, $pct, $first, $last, $now
                )
                ON CONFLICT(npwr_id, source_url) DO UPDATE SET
                    player_name = excluded.player_name,
                    game_title_web = excluded.game_title_web,
                    total_captured = excluded.total_captured,
                    has_platinum = excluded.has_platinum,
                    completion_pct = excluded.completion_pct,
                    first_trophy_utc = excluded.first_trophy_utc,
                    last_trophy_utc = excluded.last_trophy_utc,
                    captured_at = excluded.captured_at
                RETURNING id;
                """;
            upsert.Parameters.AddWithValue("$npwr", npwrId.Trim().ToUpperInvariant());
            upsert.Parameters.AddWithValue("$player", string.IsNullOrWhiteSpace(playerName) ? "Platinador" : playerName.Trim());
            upsert.Parameters.AddWithValue("$url", cleanUrl);
            upsert.Parameters.AddWithValue("$title", gameTitleWeb ?? string.Empty);
            upsert.Parameters.AddWithValue("$total", trophies.Count(t => t.UnlockedAtUtc.HasValue));
            upsert.Parameters.AddWithValue("$plat", hasPlat ? 1 : 0);
            upsert.Parameters.AddWithValue("$pct", completionPct);
            upsert.Parameters.AddWithValue("$first", (object?)firstUtc?.ToString("O") ?? DBNull.Value);
            upsert.Parameters.AddWithValue("$last", (object?)lastUtc?.ToString("O") ?? DBNull.Value);
            upsert.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));

            long profileId = Convert.ToInt64(upsert.ExecuteScalar());

            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM psn_profile_trophies WHERE profile_id = $pid";
                del.Parameters.AddWithValue("$pid", profileId);
                del.ExecuteNonQuery();
            }

            using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO psn_profile_trophies (profile_id, seq_index, trophy_title, grade, group_label, unlocked_at_utc)
                    VALUES ($pid, $seq, $title, $grade, $grp, $utc)
                    """;
                ins.Parameters.Add("$pid", SqliteType.Integer);
                ins.Parameters.Add("$seq", SqliteType.Integer);
                ins.Parameters.Add("$title", SqliteType.Text);
                ins.Parameters.Add("$grade", SqliteType.Integer);
                ins.Parameters.Add("$grp", SqliteType.Text);
                ins.Parameters.Add("$utc", SqliteType.Text);

                foreach (var t in trophies)
                {
                    ins.Parameters["$pid"].Value = profileId;
                    ins.Parameters["$seq"].Value = t.SeqIndex;
                    ins.Parameters["$title"].Value = t.Title;
                    ins.Parameters["$grade"].Value = t.Grade.HasValue ? (int)t.Grade.Value : DBNull.Value;
                    ins.Parameters["$grp"].Value = t.GroupLabel ?? string.Empty;
                    ins.Parameters["$utc"].Value = (object?)t.UnlockedAtUtc?.ToString("O") ?? DBNull.Value;
                    ins.ExecuteNonQuery();
                }
            }

            tx.Commit();
            return profileId;
        }, ct);
    }

    public async Task<IReadOnlyList<PsnProfileRow>> GetProfilesForGameAsync(string npwrId, CancellationToken ct = default)
        => await SearchProfilesAsync(npwrId, exactNpwr: true, ct);

    public async Task<IReadOnlyList<PsnProfileRow>> SearchProfilesAsync(
        string? query = null,
        bool exactNpwr = false,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            using var conn = _db.OpenConnection();
            using var cmd = conn.CreateCommand();

            const string selectCols = """
                id, npwr_id, player_name, source_url, game_title_web, total_captured,
                has_platinum, completion_pct, first_trophy_utc, last_trophy_utc, captured_at,
                MAX(
                    COALESCE((
                        SELECT CASE WHEN COUNT(DISTINCT NULLIF(TRIM(pt.group_label), '')) > 1
                                    THEN COUNT(DISTINCT NULLIF(TRIM(pt.group_label), '')) - 1
                                    ELSE 0 END
                        FROM psn_profile_trophies pt
                        WHERE pt.profile_id = psn_profiles.id
                          AND (pt.unlocked_at_utc IS NOT NULL OR pt.grade IS NOT NULL)
                    ), 0),
                    COALESCE((SELECT g.dlc_groups_count FROM portfolio_games g WHERE g.npwr_id = psn_profiles.npwr_id), 0)
                ) AS dlc_cnt
                """;

            if (!string.IsNullOrWhiteSpace(query))
            {
                cmd.CommandText = exactNpwr
                    ? $"SELECT {selectCols} FROM psn_profiles WHERE npwr_id = $q ORDER BY total_captured DESC, captured_at DESC"
                    : $"SELECT {selectCols} FROM psn_profiles WHERE npwr_id LIKE $q OR player_name LIKE $q OR game_title_web LIKE $q ORDER BY captured_at DESC";
                cmd.Parameters.AddWithValue("$q", exactNpwr ? query.Trim() : $"%{query.Trim()}%");
            }
            else
            {
                cmd.CommandText = $"SELECT {selectCols} FROM psn_profiles ORDER BY captured_at DESC";
            }

            var list = new List<PsnProfileRow>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new PsnProfileRow(
                    r.GetInt64(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.GetString(3),
                    r.GetString(4),
                    r.GetInt32(5),
                    r.GetInt32(6) != 0,
                    r.GetDouble(7),
                    r.IsDBNull(8) ? null : DateTime.Parse(r.GetString(8), null, System.Globalization.DateTimeStyles.RoundtripKind),
                    r.IsDBNull(9) ? null : DateTime.Parse(r.GetString(9), null, System.Globalization.DateTimeStyles.RoundtripKind),
                    r.GetString(10),
                    r.GetInt32(11)));
            }

            return (IReadOnlyList<PsnProfileRow>)list;
        }, ct);
    }

    public async Task<IReadOnlyList<PsnProfileTrophyRecord>> GetProfileTrophiesAsync(long profileId, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var list = new List<PsnProfileTrophyRecord>();
            using var conn = _db.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT seq_index, trophy_title, grade, group_label, unlocked_at_utc
                FROM psn_profile_trophies
                WHERE profile_id = $pid
                ORDER BY seq_index ASC
                """;
            cmd.Parameters.AddWithValue("$pid", profileId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                TrophyGrade? grade = r.IsDBNull(2) ? null : (TrophyGrade)r.GetInt32(2);
                DateTime? utc = r.IsDBNull(4) ? null : DateTime.Parse(r.GetString(4), null, System.Globalization.DateTimeStyles.RoundtripKind);
                list.Add(new PsnProfileTrophyRecord(r.GetInt32(0), r.GetString(1), grade, r.GetString(3), utc));
            }
            return (IReadOnlyList<PsnProfileTrophyRecord>)list;
        }, ct);
    }

    public async Task DeleteProfileAsync(long profileId, CancellationToken ct = default)
    {
        await Task.Run(() =>
        {
            using var conn = _db.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM psn_profiles WHERE id = $pid";
            cmd.Parameters.AddWithValue("$pid", profileId);
            cmd.ExecuteNonQuery();
        }, ct);
    }

    /// <summary>
    /// Importa arquivos JSON legados (repositorio_trofeus/NPWRxxxxx_00.json) do IliciusPS4Trophy para o novo SQLite.
    /// </summary>
    public async Task<int> ImportLegacyJsonDirectoryAsync(string repoDir, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoDir) || !Directory.Exists(repoDir))
            return 0;

        int imported = 0;
        foreach (string file in Directory.GetFiles(repoDir, "NPWR*.json"))
        {
            ct.ThrowIfCancellationRequested();
            string npwr = Path.GetFileNameWithoutExtension(file);
            try
            {
                string json = await File.ReadAllTextAsync(file, Encoding.UTF8, ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var dataEl)) continue;

                var list = new List<PsnProfileTrophyRecord>();
                foreach (var item in dataEl.EnumerateArray())
                {
                    int seq = item.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : list.Count;
                    string title = item.TryGetProperty("title", out var titleEl) ? FixMojibake(titleEl.GetString() ?? string.Empty) : string.Empty;
                    string? timeStr = item.TryGetProperty("time", out var timeEl) ? timeEl.GetString() : null;

                    DateTime? utc = null;
                    if (!string.IsNullOrWhiteSpace(timeStr) &&
                        DateTime.TryParseExact(timeStr, "yyyy-MM-dd HH:mm:ss", null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out DateTime parsed))
                    {
                        utc = parsed;
                    }

                    list.Add(new PsnProfileTrophyRecord(seq, title, null, "Importado JSON", utc));
                }

                if (list.Count > 0)
                {
                    await SaveProfileAsync(npwr, "Legado (JSON)", $"legacy://{npwr}.json", string.Empty, 0, list, ct);
                    imported++;
                }
            }
            catch
            {
                // Pula JSON inválido sem abortar o lote
            }
        }
        return imported;
    }

    private static readonly Dictionary<char, byte> Cp1252Extras = new()
    {
        ['\u20AC'] = 0x80, ['\u201A'] = 0x82, ['\u0192'] = 0x83, ['\u201E'] = 0x84, ['\u2026'] = 0x85,
        ['\u2020'] = 0x86, ['\u2021'] = 0x87, ['\u02C6'] = 0x88, ['\u2030'] = 0x89, ['\u0160'] = 0x8A,
        ['\u2039'] = 0x8B, ['\u0152'] = 0x8C, ['\u017D'] = 0x8E, ['\u2018'] = 0x91, ['\u2019'] = 0x92,
        ['\u201C'] = 0x93, ['\u201D'] = 0x94, ['\u2022'] = 0x95, ['\u2013'] = 0x96, ['\u2014'] = 0x97,
        ['\u02DC'] = 0x98, ['\u2122'] = 0x99, ['\u0161'] = 0x9A, ['\u203A'] = 0x9B, ['\u0153'] = 0x9C,
        ['\u017E'] = 0x9E, ['\u0178'] = 0x9F
    };

    public static string FixMojibake(string input)
    {
        if (string.IsNullOrEmpty(input) || (!input.Contains('Ã') && !input.Contains('â')))
            return input;

        try
        {
            byte[] bytes = new byte[input.Length];
            for (int i = 0; i < input.Length; i++)
            {
                char ch = input[i];
                if (ch <= 0xFF) bytes[i] = (byte)ch;
                else if (Cp1252Extras.TryGetValue(ch, out byte b)) bytes[i] = b;
                else return input;
            }
            string decoded = Encoding.UTF8.GetString(bytes);
            return decoded.Contains('\uFFFD') ? input : decoded;
        }
        catch
        {
            return input;
        }
    }
}
