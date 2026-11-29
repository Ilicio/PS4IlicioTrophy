using Microsoft.Data.Sqlite;
using PS4Trophy.Core.Binary;
using PS4Trophy.Core.Services;

namespace PS4Trophy.Data;

public sealed record MasterDbStats(int GamesCount, int TrophiesCount, long FileSizeBytes, bool Exists);

public sealed record MasterDbEnrichSummary(int TotalScanned, int GamesUpserted, int TrophiesUpserted, TimeSpan Elapsed);

/// <summary>
/// Gerencia o arquivo central trophy_local.db (schema compatível com PS4: tbl_trophy_title e tbl_trophy_flag),
/// permitindo enriquecimento offline a partir de conf/TROPHY.TRP / TROPCONF.SFM e mesclagem com outros bancos .db.
/// </summary>
public sealed class MasterDbService
{
    private readonly TrophyLocalDbReader _reader;

    public MasterDbService(TrophyLocalDbReader? reader = null)
    {
        _reader = reader ?? new TrophyLocalDbReader();
    }

    public static void EnsureSchema(string masterDbPath)
    {
        if (string.IsNullOrWhiteSpace(masterDbPath)) return;
        string? dir = Path.GetDirectoryName(Path.GetFullPath(masterDbPath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var conn = new SqliteConnection($"Data Source={masterDbPath};Mode=ReadWriteCreate");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS tbl_trophy_title (
                trophy_title_id TEXT PRIMARY KEY,
                title TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS tbl_trophy_flag (
                trophy_title_id TEXT NOT NULL,
                trophyid INTEGER NOT NULL,
                title TEXT NOT NULL DEFAULT '',
                description TEXT NOT NULL DEFAULT '',
                grade INTEGER NOT NULL DEFAULT 4,
                groupid INTEGER NOT NULL DEFAULT -1,
                hidden INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (trophy_title_id, trophyid)
            );
            CREATE INDEX IF NOT EXISTS idx_ttf_title_id ON tbl_trophy_flag(trophy_title_id);
            """;
        cmd.ExecuteNonQuery();
    }

    public MasterDbStats GetStats(string masterDbPath)
    {
        if (string.IsNullOrWhiteSpace(masterDbPath) || !File.Exists(masterDbPath))
            return new MasterDbStats(0, 0, 0, false);

        try
        {
            long size = new FileInfo(masterDbPath).Length;
            if (size == 0) return new MasterDbStats(0, 0, 0, true);

            using var conn = new SqliteConnection($"Data Source={masterDbPath};Mode=ReadOnly");
            conn.Open();

            int games = 0;
            int trophies = 0;
            if (TableExists(conn, "tbl_trophy_title"))
            {
                using var c1 = conn.CreateCommand();
                c1.CommandText = "SELECT COUNT(*) FROM tbl_trophy_title";
                games = Convert.ToInt32(c1.ExecuteScalar());
            }
            if (TableExists(conn, "tbl_trophy_flag"))
            {
                using var c2 = conn.CreateCommand();
                c2.CommandText = "SELECT COUNT(*) FROM tbl_trophy_flag";
                trophies = Convert.ToInt32(c2.ExecuteScalar());
            }
            return new MasterDbStats(games, trophies, size, true);
        }
        catch
        {
            return new MasterDbStats(0, 0, 0, File.Exists(masterDbPath));
        }
    }

    public Dictionary<string, string> LookupGameTitles(string? masterDbPath, IEnumerable<string> npwrs)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(masterDbPath) || !File.Exists(masterDbPath) || new FileInfo(masterDbPath).Length == 0)
            return map;

        try
        {
            var wanted = npwrs.Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (wanted.Count == 0) return map;

            using var conn = new SqliteConnection($"Data Source={masterDbPath};Mode=ReadOnly");
            conn.Open();
            if (!TableExists(conn, "tbl_trophy_title")) return map;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT trophy_title_id, title FROM tbl_trophy_title";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string id = r.IsDBNull(0) ? string.Empty : r.GetString(0).Trim();
                string title = r.IsDBNull(1) ? string.Empty : r.GetString(1).Trim();
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrWhiteSpace(title) && wanted.Contains(id))
                    map[id] = title;
            }
        }
        catch { }
        return map;
    }

    public (int gamesUpserted, int trophiesUpserted) UpsertBundles(
        string masterDbPath,
        IEnumerable<GameMetadataBundle> bundles,
        bool overwriteExisting = false)
    {
        EnsureSchema(masterDbPath);
        using var conn = new SqliteConnection($"Data Source={masterDbPath};Mode=ReadWriteCreate");
        conn.Open();
        EnsureTablesOnConnection(conn);

        using var tx = conn.BeginTransaction();
        using var upTitle = conn.CreateCommand();
        upTitle.Transaction = tx;
        upTitle.CommandText = overwriteExisting
            ? "INSERT INTO tbl_trophy_title (trophy_title_id, title) VALUES ($npwr, $title) ON CONFLICT(trophy_title_id) DO UPDATE SET title = excluded.title"
            : "INSERT INTO tbl_trophy_title (trophy_title_id, title) VALUES ($npwr, $title) ON CONFLICT(trophy_title_id) DO UPDATE SET title = CASE WHEN tbl_trophy_title.title = '' OR tbl_trophy_title.title = tbl_trophy_title.trophy_title_id THEN excluded.title ELSE tbl_trophy_title.title END";
        var pNpwr1 = upTitle.Parameters.Add("$npwr", SqliteType.Text);
        var pTitle1 = upTitle.Parameters.Add("$title", SqliteType.Text);

        using var upFlag = conn.CreateCommand();
        upFlag.Transaction = tx;
        upFlag.CommandText = overwriteExisting
            ? """
              INSERT INTO tbl_trophy_flag (trophy_title_id, trophyid, title, description, grade, groupid, hidden)
              VALUES ($npwr, $tid, $title, $desc, $grade, $gid, $hidden)
              ON CONFLICT(trophy_title_id, trophyid) DO UPDATE SET
                title = excluded.title,
                description = excluded.description,
                grade = excluded.grade,
                groupid = excluded.groupid,
                hidden = excluded.hidden
              """
            : """
              INSERT INTO tbl_trophy_flag (trophy_title_id, trophyid, title, description, grade, groupid, hidden)
              VALUES ($npwr, $tid, $title, $desc, $grade, $gid, $hidden)
              ON CONFLICT(trophy_title_id, trophyid) DO UPDATE SET
                title = CASE WHEN tbl_trophy_flag.title = '' OR tbl_trophy_flag.title LIKE 'Troféu #%' THEN excluded.title ELSE tbl_trophy_flag.title END,
                description = CASE WHEN tbl_trophy_flag.description = '' THEN excluded.description ELSE tbl_trophy_flag.description END
              """;
        var pNpwr2 = upFlag.Parameters.Add("$npwr", SqliteType.Text);
        var pTid = upFlag.Parameters.Add("$tid", SqliteType.Integer);
        var pTitle2 = upFlag.Parameters.Add("$title", SqliteType.Text);
        var pDesc = upFlag.Parameters.Add("$desc", SqliteType.Text);
        var pGrade = upFlag.Parameters.Add("$grade", SqliteType.Integer);
        var pGid = upFlag.Parameters.Add("$gid", SqliteType.Integer);
        var pHidden = upFlag.Parameters.Add("$hidden", SqliteType.Integer);

        int gamesCount = 0;
        int trophiesCount = 0;

        foreach (var bundle in bundles)
        {
            if (string.IsNullOrWhiteSpace(bundle.NpwrId)) continue;
            pNpwr1.Value = bundle.NpwrId;
            pTitle1.Value = string.IsNullOrWhiteSpace(bundle.GameTitle) ? bundle.NpwrId : bundle.GameTitle;
            upTitle.ExecuteNonQuery();
            gamesCount++;

            foreach (var t in bundle.Trophies.Values)
            {
                pNpwr2.Value = bundle.NpwrId;
                pTid.Value = t.TrophyId;
                pTitle2.Value = t.Name ?? string.Empty;
                pDesc.Value = t.Description ?? string.Empty;
                pGrade.Value = (int)t.Grade;
                pGid.Value = t.GroupId;
                pHidden.Value = t.IsHidden ? 1 : 0;
                upFlag.ExecuteNonQuery();
                trophiesCount++;
            }
        }

        tx.Commit();
        return (gamesCount, trophiesCount);
    }

    public async Task<MasterDbEnrichSummary> EnrichFromPortfolioAsync(
        string masterDbPath,
        string portfolioRootDir,
        IProgress<(int done, int total, string current)>? progress = null,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        EnsureSchema(masterDbPath);

        if (string.IsNullOrWhiteSpace(portfolioRootDir) || !Directory.Exists(portfolioRootDir))
            return new MasterDbEnrichSummary(0, 0, 0, sw.Elapsed);

        var sourcesByNpwr = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string baseDir in new[] { Path.Combine(portfolioRootDir, "conf"), portfolioRootDir })
        {
            if (!Directory.Exists(baseDir)) continue;
            foreach (string dir in Directory.GetDirectories(baseDir, "NPWR*", SearchOption.TopDirectoryOnly))
            {
                string npwr = Path.GetFileName(dir);
                string trp = Path.Combine(dir, "TROPHY.TRP");
                string sfm = Path.Combine(dir, "TROPCONF.SFM");
                if (File.Exists(trp)) sourcesByNpwr.TryAdd(npwr, trp);
                else if (File.Exists(sfm)) sourcesByNpwr.TryAdd(npwr, sfm);
            }
        }

        var keys = sourcesByNpwr.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();
        int total = keys.Length;
        int gamesUpserted = 0;
        int trophiesUpserted = 0;

        await Task.Run(() =>
        {
            const int batchSize = 250;
            for (int offset = 0; offset < keys.Length; offset += batchSize)
            {
                ct.ThrowIfCancellationRequested();
                int end = Math.Min(offset + batchSize, keys.Length);
                int count = end - offset;

                var batchBundles = new GameMetadataBundle?[count];
                Parallel.For(0, count, new ParallelOptions { CancellationToken = ct }, idx =>
                {
                    string npwr = keys[offset + idx];
                    string src = sourcesByNpwr[npwr];
                    try
                    {
                        batchBundles[idx] = src.EndsWith(".TRP", StringComparison.OrdinalIgnoreCase)
                            ? TrpArchiveReader.ExtractMetadata(src, _reader, npwr)
                            : _reader.TryReadFromTropConfSfm(src, npwr);
                    }
                    catch
                    {
                        batchBundles[idx] = null;
                    }
                });

                var valid = batchBundles.Where(b => b != null).Cast<GameMetadataBundle>().ToList();
                if (valid.Count > 0)
                {
                    var (g, t) = UpsertBundles(masterDbPath, valid, overwriteExisting: true);
                    gamesUpserted += g;
                    trophiesUpserted += t;
                }

                progress?.Report((end, total, keys[end - 1]));
            }
        }, ct);

        sw.Stop();
        return new MasterDbEnrichSummary(total, gamesUpserted, trophiesUpserted, sw.Elapsed);
    }

    public async Task<MasterDbEnrichSummary> MergeExternalDbAsync(
        string masterDbPath,
        string externalDbPath,
        bool overwriteExisting = false,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        EnsureSchema(masterDbPath);

        var external = _reader.ReadAllGamesFromDb(externalDbPath);
        if (external.Count == 0)
            return new MasterDbEnrichSummary(0, 0, 0, sw.Elapsed);

        var (g, t) = await Task.Run(() => UpsertBundles(masterDbPath, external.Values, overwriteExisting), ct);
        sw.Stop();
        return new MasterDbEnrichSummary(external.Count, g, t, sw.Elapsed);
    }

    private static void EnsureTablesOnConnection(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS tbl_trophy_title (
                trophy_title_id TEXT PRIMARY KEY,
                title TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS tbl_trophy_flag (
                trophy_title_id TEXT NOT NULL,
                trophyid INTEGER NOT NULL,
                title TEXT NOT NULL DEFAULT '',
                description TEXT NOT NULL DEFAULT '',
                grade INTEGER NOT NULL DEFAULT 4,
                groupid INTEGER NOT NULL DEFAULT -1,
                hidden INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (trophy_title_id, trophyid)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private static bool TableExists(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name";
        cmd.Parameters.AddWithValue("$name", tableName);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }
}
