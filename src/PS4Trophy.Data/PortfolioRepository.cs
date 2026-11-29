using Microsoft.Data.Sqlite;
using PS4Trophy.Core.Binary;
using PS4Trophy.Core.Models;
using PS4Trophy.Core.Services;

namespace PS4Trophy.Data;

public sealed record PortfolioGameRow(
    string NpwrId,
    string CusaId,
    string Title,
    string FolderPath,
    bool HasTitleDat,
    bool HasTransDat,
    int TotalTrophies,
    int UnlockedCount,
    int BaseCount,
    int DlcGroupsCount,
    string? CoverPath,
    string MetadataSource,
    string CurrentUserIdHex,
    int PsnProfilesCount,
    string LastIndexedAt,
    string ConfPath = "",
    string DataPath = "");

public sealed record PortfolioIndexSummary(
    int TotalScanned,
    int IndexedOrUpdated,
    int Errors,
    TimeSpan Elapsed);

/// <summary>
/// Repositório SQLite de alta performance para o portfólio de 12.000+ jogos locais.
/// </summary>
public sealed class PortfolioRepository
{
    private readonly AppDbContext _db;
    private readonly TrophyLocalDbReader _localDbReader;

    public PortfolioRepository(AppDbContext db, TrophyLocalDbReader? localDbReader = null)
    {
        _db = db;
        _localDbReader = localDbReader ?? new TrophyLocalDbReader();
    }

    public async Task<PortfolioIndexSummary> IndexPortfolioDirectoryAsync(
        string portfolioRootDir,
        string? masterDbPath,
        string? coversDir,
        IProgress<(int done, int total, string current)>? progress = null,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(portfolioRootDir) || !Directory.Exists(portfolioRootDir))
            return new PortfolioIndexSummary(0, 0, 0, sw.Elapsed);

        // 1. Carrega todo trophy_local.db master uma única vez em memória
        var masterMeta = new Dictionary<string, GameMetadataBundle>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(masterDbPath) && File.Exists(masterDbPath))
        {
            masterMeta = _localDbReader.ReadAllGamesFromDb(masterDbPath);
        }
        else
        {
            string autoDb = Path.Combine(portfolioRootDir, "trophy_local.db");
            if (File.Exists(autoDb))
                masterMeta = _localDbReader.ReadAllGamesFromDb(autoDb);
        }

        // 2. Mapeia capas locais em O(1)
        var coverMap = BuildCoverMap(coversDir);

        // 3. Descobre pastas NPWR* em layout plano (NPWR*) e em layout PS4 (conf/NPWR* + data/NPWR*)
        var flatMap = DiscoverNpwrMap(portfolioRootDir);
        var confMap = DiscoverNpwrMap(Path.Combine(portfolioRootDir, "conf"));
        var dataMap = DiscoverNpwrMap(Path.Combine(portfolioRootDir, "data"));

        var allNpwrs = flatMap.Keys
            .Union(confMap.Keys, StringComparer.OrdinalIgnoreCase)
            .Union(dataMap.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        int total = allNpwrs.Length;
        int indexed = 0;
        int errors = 0;

        await Task.Run(() =>
        {
            using var conn = _db.OpenConnection();
            const int batchSize = 250;

            for (int offset = 0; offset < allNpwrs.Length; offset += batchSize)
            {
                ct.ThrowIfCancellationRequested();
                int end = Math.Min(offset + batchSize, allNpwrs.Length);
                int count = end - offset;

                // Fase 1: leitura de .DAT / .TRP em paralelo para acelerar catálogos de 12k+ jogos
                var batchPrepared = new PreparedGameIndex?[count];
                Parallel.For(0, count, new ParallelOptions { CancellationToken = ct }, idx =>
                {
                    string npwr = allNpwrs[offset + idx];
                    flatMap.TryGetValue(npwr, out string? flatDir);
                    confMap.TryGetValue(npwr, out string? confDir);
                    dataMap.TryGetValue(npwr, out string? dataDir);

                    string titleDat = flatDir != null ? Path.Combine(flatDir, "TRPTITLE.DAT") : string.Empty;
                    string transDat = flatDir != null ? Path.Combine(flatDir, "TRPTRANS.DAT") : string.Empty;
                    bool hasTitle = !string.IsNullOrEmpty(titleDat) && File.Exists(titleDat);
                    bool hasTrans = !string.IsNullOrEmpty(transDat) && File.Exists(transDat);

                    try
                    {
                        TrophyBinaryDocument? doc = null;
                        if (hasTitle && hasTrans)
                            doc = TrophyBinaryDocument.LoadFromFiles(titleDat, transDat);

                        masterMeta.TryGetValue(npwr, out var meta);
                        bool hasTrpIcon = false;
                        string? trpPath = confDir != null ? Path.Combine(confDir, "TROPHY.TRP") : null;

                        if (!string.IsNullOrEmpty(trpPath) && File.Exists(trpPath))
                        {
                            var (iconPresent, trpMeta) = TrpArchiveReader.InspectTrp(
                                trpPath,
                                _localDbReader,
                                npwr,
                                parseMetadata: meta == null || !coverMap.ContainsKey(npwr));
                            hasTrpIcon = iconPresent;
                            if (meta == null && trpMeta != null)
                                meta = trpMeta;
                        }

                        if (meta == null)
                        {
                            string? sfmFlat = flatDir != null ? Path.Combine(flatDir, "TROPCONF.SFM") : null;
                            string? sfmConf = confDir != null ? Path.Combine(confDir, "TROPCONF.SFM") : null;
                            if (!string.IsNullOrEmpty(sfmFlat) && File.Exists(sfmFlat))
                                meta = _localDbReader.TryReadFromTropConfSfm(sfmFlat, npwr);
                            else if (!string.IsNullOrEmpty(sfmConf) && File.Exists(sfmConf))
                                meta = _localDbReader.TryReadFromTropConfSfm(sfmConf, npwr);
                        }

                        if (doc != null && meta != null)
                            doc.ApplyMetadata(meta.Trophies, meta.GameTitle);

                        string? cover = FindCoverForGame(npwr, flatDir, confDir, trpPath, hasTrpIcon, coverMap);
                        string primaryFolder = (hasTitle && hasTrans && flatDir != null)
                            ? flatDir
                            : confDir ?? flatDir ?? dataDir ?? string.Empty;

                        var summary = doc?.BuildSummary(meta?.GameTitle);
                        string gameTitle = meta?.GameTitle ?? summary?.GameTitle ?? npwr;
                        string cusaId = summary?.CusaId ?? string.Empty;
                        string userHex = summary?.AccountIdHex ?? string.Empty;
                        int totalCount = summary?.TotalCount ?? meta?.Trophies.Count ?? 0;
                        int unlockedCount = summary?.UnlockedCount ?? 0;
                        int baseCount = summary?.BaseCount ?? meta?.Trophies.Values.Count(t => t.GroupId <= 0) ?? 0;
                        int dlcGroups = summary?.DlcGroupCount ?? meta?.Trophies.Values.Where(t => t.GroupId > 0).Select(t => t.GroupId).Distinct().Count() ?? 0;
                        string metaSource = meta?.Source ?? (doc != null ? "dat" : (!string.IsNullOrEmpty(confDir) || !string.IsNullOrEmpty(dataDir) ? "conf_data" : "none"));

                        batchPrepared[idx] = new PreparedGameIndex(
                            npwr, cusaId, gameTitle, primaryFolder,
                            confDir ?? string.Empty, dataDir ?? string.Empty,
                            hasTitle, hasTrans, totalCount, unlockedCount, baseCount, dlcGroups,
                            cover, metaSource, userHex, doc, meta);
                    }
                    catch
                    {
                        batchPrepared[idx] = null;
                    }
                });

                // Fase 2: gravação em lote em uma única transação SQLite
                using var tx = conn.BeginTransaction();
                using var upsertGame = CreateUpsertGameCommand(conn, tx);
                using var deleteTrophies = CreateDeleteTrophiesCommand(conn, tx);
                using var insertTrophy = CreateInsertTrophyCommand(conn, tx);
                string nowIso = DateTime.UtcNow.ToString("O");

                for (int idx = 0; idx < count; idx++)
                {
                    ct.ThrowIfCancellationRequested();
                    var item = batchPrepared[idx];
                    string npwr = allNpwrs[offset + idx];

                    if (item == null)
                    {
                        errors++;
                    }
                    else
                    {
                        upsertGame.Parameters["$npwr"].Value = item.Npwr;
                        upsertGame.Parameters["$cusa"].Value = item.Cusa;
                        upsertGame.Parameters["$title"].Value = item.Title;
                        upsertGame.Parameters["$folder"].Value = item.Folder;
                        upsertGame.Parameters["$confPath"].Value = item.ConfPath;
                        upsertGame.Parameters["$dataPath"].Value = item.DataPath;
                        upsertGame.Parameters["$hasTitle"].Value = item.HasTitle ? 1 : 0;
                        upsertGame.Parameters["$hasTrans"].Value = item.HasTrans ? 1 : 0;
                        upsertGame.Parameters["$total"].Value = item.Total;
                        upsertGame.Parameters["$unlocked"].Value = item.Unlocked;
                        upsertGame.Parameters["$baseCount"].Value = item.BaseCount;
                        upsertGame.Parameters["$dlcGroups"].Value = item.DlcGroups;
                        upsertGame.Parameters["$cover"].Value = (object?)item.Cover ?? DBNull.Value;
                        upsertGame.Parameters["$metaSrc"].Value = item.MetaSource;
                        upsertGame.Parameters["$userHex"].Value = item.UserHex;
                        upsertGame.Parameters["$now"].Value = nowIso;
                        upsertGame.ExecuteNonQuery();

                        if (item.Doc != null || item.Meta != null)
                        {
                            deleteTrophies.Parameters["$npwr"].Value = item.Npwr;
                            deleteTrophies.ExecuteNonQuery();

                            IEnumerable<(int id, int groupId, int grade, string name, string desc, bool hidden)> rowsToSave =
                                item.Doc != null
                                    ? item.Doc.Trophies.Select(t => (t.Id, t.GroupId, (int)t.Grade, t.Name, t.Description, t.IsHidden))
                                    : item.Meta!.Trophies.Values.Select(t => (t.TrophyId, t.GroupId, (int)t.Grade, t.Name, t.Description, t.IsHidden));

                            foreach (var row in rowsToSave)
                            {
                                insertTrophy.Parameters["$npwr"].Value = item.Npwr;
                                insertTrophy.Parameters["$tid"].Value = row.id;
                                insertTrophy.Parameters["$gid"].Value = row.groupId;
                                insertTrophy.Parameters["$grade"].Value = row.grade;
                                insertTrophy.Parameters["$name"].Value = row.name;
                                insertTrophy.Parameters["$desc"].Value = row.desc;
                                insertTrophy.Parameters["$hidden"].Value = row.hidden ? 1 : 0;
                                insertTrophy.ExecuteNonQuery();
                            }
                        }

                        indexed++;
                    }

                    int globalPos = offset + idx + 1;
                    if (globalPos % 50 == 0 || globalPos == total)
                        progress?.Report((globalPos, total, npwr));
                }

                tx.Commit();
            }

            // 4. Remove do SQLite qualquer jogo que não exista mais no diretório raiz do portfólio (inclui limpeza total quando vazio)
            var foundSet = new HashSet<string>(allNpwrs, StringComparer.OrdinalIgnoreCase);
            var staleIds = new List<string>();
            using (var listCmd = conn.CreateCommand())
            {
                listCmd.CommandText = "SELECT npwr_id FROM portfolio_games";
                using var r = listCmd.ExecuteReader();
                while (r.Read())
                {
                    string id = r.GetString(0);
                    if (!foundSet.Contains(id))
                        staleIds.Add(id);
                }
            }

            if (staleIds.Count > 0)
            {
                using var delTx = conn.BeginTransaction();
                if (foundSet.Count == 0)
                {
                    using var clearCmd = conn.CreateCommand();
                    clearCmd.Transaction = delTx;
                    clearCmd.CommandText = "DELETE FROM portfolio_games";
                    clearCmd.ExecuteNonQuery();
                }
                else
                {
                    using var delCmd = conn.CreateCommand();
                    delCmd.Transaction = delTx;
                    delCmd.CommandText = "DELETE FROM portfolio_games WHERE npwr_id = $npwr";
                    var npwrParam = delCmd.Parameters.Add("$npwr", SqliteType.Text);
                    foreach (string staleId in staleIds)
                    {
                        npwrParam.Value = staleId;
                        delCmd.ExecuteNonQuery();
                    }
                }
                delTx.Commit();
            }
        }, ct);

        sw.Stop();
        return new PortfolioIndexSummary(total, indexed, errors, sw.Elapsed);
    }

    private sealed record PreparedGameIndex(
        string Npwr,
        string Cusa,
        string Title,
        string Folder,
        string ConfPath,
        string DataPath,
        bool HasTitle,
        bool HasTrans,
        int Total,
        int Unlocked,
        int BaseCount,
        int DlcGroups,
        string? Cover,
        string MetaSource,
        string UserHex,
        TrophyBinaryDocument? Doc,
        GameMetadataBundle? Meta);

    private static Dictionary<string, string> DiscoverNpwrMap(string dirPath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
            return map;

        foreach (string dir in Directory.GetDirectories(dirPath, "NPWR*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(dir);
            if (!string.IsNullOrWhiteSpace(name) && Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly).Any())
                map[name] = dir;
        }
        return map;
    }

    public async Task UpsertSingleGameAsync(
        string npwr,
        string folderPath,
        string? gameTitle,
        string? coverPath,
        TrophyBinaryDocument? doc,
        GameMetadataBundle? meta,
        CancellationToken ct = default,
        string confPath = "",
        string dataPath = "")
    {
        await Task.Run(() =>
        {
            using var conn = _db.OpenConnection();
            using var tx = conn.BeginTransaction();
            using var upsertGame = CreateUpsertGameCommand(conn, tx);
            using var deleteTrophies = CreateDeleteTrophiesCommand(conn, tx);
            using var insertTrophy = CreateInsertTrophyCommand(conn, tx);

            if (doc != null && meta != null)
                doc.ApplyMetadata(meta.Trophies, meta.GameTitle);

            var summary = doc?.BuildSummary(gameTitle ?? meta?.GameTitle);
            string resolvedTitle = !string.IsNullOrWhiteSpace(gameTitle)
                ? gameTitle
                : meta?.GameTitle ?? summary?.GameTitle ?? npwr;

            string nowIso = DateTime.UtcNow.ToString("O");
            int baseCnt = summary?.BaseCount ?? meta?.Trophies.Values.Count(t => t.GroupId <= 0) ?? 0;
            int dlcCnt = summary?.DlcGroupCount ?? meta?.Trophies.Values.Where(t => t.GroupId > 0).Select(t => t.GroupId).Distinct().Count() ?? 0;

            upsertGame.Parameters["$npwr"].Value = npwr;
            upsertGame.Parameters["$cusa"].Value = summary?.CusaId ?? string.Empty;
            upsertGame.Parameters["$title"].Value = resolvedTitle;
            upsertGame.Parameters["$folder"].Value = folderPath;
            upsertGame.Parameters["$confPath"].Value = confPath ?? string.Empty;
            upsertGame.Parameters["$dataPath"].Value = dataPath ?? string.Empty;
            upsertGame.Parameters["$hasTitle"].Value = File.Exists(Path.Combine(folderPath, "TRPTITLE.DAT")) ? 1 : 0;
            upsertGame.Parameters["$hasTrans"].Value = File.Exists(Path.Combine(folderPath, "TRPTRANS.DAT")) ? 1 : 0;
            upsertGame.Parameters["$total"].Value = summary?.TotalCount ?? meta?.Trophies.Count ?? 0;
            upsertGame.Parameters["$unlocked"].Value = summary?.UnlockedCount ?? 0;
            upsertGame.Parameters["$baseCount"].Value = baseCnt;
            upsertGame.Parameters["$dlcGroups"].Value = dlcCnt;
            upsertGame.Parameters["$cover"].Value = (object?)coverPath ?? DBNull.Value;
            upsertGame.Parameters["$metaSrc"].Value = meta?.Source ?? (doc != null ? "dat" : (!string.IsNullOrEmpty(confPath) || !string.IsNullOrEmpty(dataPath) ? "conf_data" : "none"));
            upsertGame.Parameters["$userHex"].Value = summary?.AccountIdHex ?? string.Empty;
            upsertGame.Parameters["$now"].Value = nowIso;
            upsertGame.ExecuteNonQuery();

            if (doc != null || meta != null)
            {
                deleteTrophies.Parameters["$npwr"].Value = npwr;
                deleteTrophies.ExecuteNonQuery();

                IEnumerable<(int id, int groupId, int grade, string name, string desc, bool hidden)> rows =
                    doc != null
                        ? doc.Trophies.Select(t => (t.Id, t.GroupId, (int)t.Grade, t.Name, t.Description, t.IsHidden))
                        : meta!.Trophies.Values.Select(t => (t.TrophyId, t.GroupId, (int)t.Grade, t.Name, t.Description, t.IsHidden));

                foreach (var r in rows)
                {
                    insertTrophy.Parameters["$npwr"].Value = npwr;
                    insertTrophy.Parameters["$tid"].Value = r.id;
                    insertTrophy.Parameters["$gid"].Value = r.groupId;
                    insertTrophy.Parameters["$grade"].Value = r.grade;
                    insertTrophy.Parameters["$name"].Value = r.name;
                    insertTrophy.Parameters["$desc"].Value = r.desc;
                    insertTrophy.Parameters["$hidden"].Value = r.hidden ? 1 : 0;
                    insertTrophy.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }, ct);
    }

    public async Task<(int TotalCount, IReadOnlyList<PortfolioGameRow> Items)> SearchGamesAsync(
        string? query,
        string filterMode = "all",
        int offset = 0,
        int limit = 10,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            using var conn = _db.OpenConnection();
            string where = BuildSearchWhereClause(query, filterMode);

            using var countCmd = conn.CreateCommand();
            countCmd.CommandText = $"SELECT COUNT(*) FROM portfolio_games g {where}";
            if (!string.IsNullOrWhiteSpace(query))
                countCmd.Parameters.AddWithValue("$q", $"%{query.Trim()}%");
            int total = Convert.ToInt32(countCmd.ExecuteScalar());

            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT g.npwr_id, g.cusa_id, g.title, g.folder_path, g.has_title_dat, g.has_trans_dat,
                       g.total_trophies, g.unlocked_count, g.base_count, g.dlc_groups_count,
                       g.cover_path, g.metadata_source, g.current_user_id_hex,
                       (SELECT COUNT(*) FROM psn_profiles p WHERE p.npwr_id = g.npwr_id) AS psn_cnt,
                       g.last_indexed_at, g.conf_path, g.data_path
                FROM portfolio_games g
                {where}
                ORDER BY g.title COLLATE NOCASE ASC, g.npwr_id ASC
                LIMIT $limit OFFSET $offset
                """;
            if (!string.IsNullOrWhiteSpace(query))
                cmd.Parameters.AddWithValue("$q", $"%{query.Trim()}%");
            cmd.Parameters.AddWithValue("$limit", limit);
            cmd.Parameters.AddWithValue("$offset", offset);

            var items = new List<PortfolioGameRow>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                items.Add(new PortfolioGameRow(
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.GetString(3),
                    r.GetInt32(4) != 0,
                    r.GetInt32(5) != 0,
                    r.GetInt32(6),
                    r.GetInt32(7),
                    r.GetInt32(8),
                    r.GetInt32(9),
                    r.IsDBNull(10) ? null : r.GetString(10),
                    r.GetString(11),
                    r.GetString(12),
                    r.GetInt32(13),
                    r.GetString(14),
                    r.GetString(15),
                    r.GetString(16)));
            }

            return (total, (IReadOnlyList<PortfolioGameRow>)items);
        }, ct);
    }

    public async Task<IReadOnlyList<string>> GetAllMatchingNpwrIdsAsync(
        string? query,
        string filterMode = "all",
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            using var conn = _db.OpenConnection();
            string where = BuildSearchWhereClause(query, filterMode);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT g.npwr_id
                FROM portfolio_games g
                {where}
                ORDER BY g.title COLLATE NOCASE ASC, g.npwr_id ASC
                """;
            if (!string.IsNullOrWhiteSpace(query))
                cmd.Parameters.AddWithValue("$q", $"%{query.Trim()}%");

            var list = new List<string>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(r.GetString(0));
            return (IReadOnlyList<string>)list;
        }, ct);
    }

    private static string BuildSearchWhereClause(string? query, string filterMode)
    {
        var conditions = new List<string>();
        if (!string.IsNullOrWhiteSpace(query))
            conditions.Add("(g.npwr_id LIKE $q OR g.title LIKE $q OR g.cusa_id LIKE $q)");

        switch (filterMode)
        {
            case "with_psn":
                conditions.Add("EXISTS (SELECT 1 FROM psn_profiles p WHERE p.npwr_id = g.npwr_id)");
                break;
            case "missing_meta":
                conditions.Add("(g.metadata_source = 'none' OR g.metadata_source = 'dat' OR g.title = g.npwr_id)");
                break;
            case "with_dlc":
                conditions.Add("(g.dlc_groups_count > 0 OR EXISTS (SELECT 1 FROM portfolio_trophies pt WHERE pt.npwr_id = g.npwr_id AND pt.group_id > 0))");
                break;
            case "conf_data":
                conditions.Add("(g.conf_path != '' OR g.data_path != '')");
                break;
            case "editable_dat":
                conditions.Add("(g.has_title_dat = 1 AND g.has_trans_dat = 1)");
                break;
        }

        return conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : string.Empty;
    }

    public async Task<HashSet<string>> GetAllNpwrIdsAsync(CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var conn = _db.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT npwr_id FROM portfolio_games";
            using var r = cmd.ExecuteReader();
            while (r.Read()) set.Add(r.GetString(0));
            return set;
        }, ct);
    }

    public async Task<Dictionary<string, string>> LookupTitlesAsync(IEnumerable<string> npwrs, CancellationToken ct = default)
    {
        var wanted = npwrs.Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        return await Task.Run(() =>
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var conn = _db.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT npwr_id, title FROM portfolio_games WHERE title != '' AND title != npwr_id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string id = r.GetString(0);
                if (wanted.Contains(id))
                    map[id] = r.GetString(1);
            }
            return map;
        }, ct);
    }

    /// <summary>
    /// Confere quais NPWRs realmente ainda existem no disco (pasta raiz, conf/ e data/) e remove registros órfãos do SQLite
    /// caso o usuário tenha deletado as pastas pelo Windows Explorer antes de clicar em "Atualizar" no Console PS4.
    /// </summary>
    public async Task<(HashSet<string> LiveNpwrIds, int PrunedCount)> ReconcilePs4PortfolioStatusAsync(
        string portfolioRootDir,
        IEnumerable<string> candidateNpwrs,
        CancellationToken ct = default)
    {
        var candidateList = candidateNpwrs
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return await Task.Run(() =>
        {
            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (candidateList.Count == 0)
                return (live, 0);

            using var conn = _db.OpenConnection();
            var dbRows = new Dictionary<string, (string Folder, string Conf, string Data, bool HasTitle, bool HasTrans)>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT npwr_id, folder_path, conf_path, data_path, has_title_dat, has_trans_dat FROM portfolio_games";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    dbRows[r.GetString(0)] = (
                        r.GetString(1),
                        r.GetString(2),
                        r.GetString(3),
                        r.GetInt32(4) != 0,
                        r.GetInt32(5) != 0);
                }
            }

            bool hasRoot = !string.IsNullOrWhiteSpace(portfolioRootDir) && Directory.Exists(portfolioRootDir);
            var toPrune = new List<string>();

            foreach (string npwr in candidateList)
            {
                ct.ThrowIfCancellationRequested();
                dbRows.TryGetValue(npwr, out var row);
                bool hasRow = dbRows.ContainsKey(npwr);

                bool hasFlatRoot = hasRoot && HasDatFiles(Path.Combine(portfolioRootDir, npwr));
                bool hasFlatStored = hasRow && HasDatFiles(row.Folder);
                bool hasConfRoot = hasRoot && HasAnyFiles(Path.Combine(portfolioRootDir, "conf", npwr));
                bool hasDataRoot = hasRoot && HasAnyFiles(Path.Combine(portfolioRootDir, "data", npwr));
                bool hasConfStored = hasRow && HasAnyFiles(row.Conf);
                bool hasDataStored = hasRow && HasAnyFiles(row.Data);

                bool confOk = hasConfRoot || hasConfStored;
                bool dataOk = hasDataRoot || hasDataStored;
                bool flatOk = hasFlatRoot || hasFlatStored;

                if (flatOk || (confOk && dataOk))
                {
                    live.Add(npwr);
                    continue;
                }

                // Se tinha apenas conf registrado originalmente (sem data) e esse conf ainda existe fora de conf+data, mantém
                if (hasRow && !string.IsNullOrEmpty(row.Conf) && string.IsNullOrEmpty(row.Data) && confOk)
                {
                    live.Add(npwr);
                    continue;
                }

                // Se foi deletado do disco (ambas ou qualquer parte essencial removida), remove do SQLite para refletir "Novo p/ Portfólio"
                if (hasRow)
                    toPrune.Add(npwr);
            }

            if (toPrune.Count > 0)
            {
                using var tx = conn.BeginTransaction();
                using var delCmd = conn.CreateCommand();
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM portfolio_games WHERE npwr_id = $npwr";
                var param = delCmd.Parameters.Add("$npwr", SqliteType.Text);
                foreach (string npwr in toPrune)
                {
                    param.Value = npwr;
                    delCmd.ExecuteNonQuery();
                }
                tx.Commit();
            }

            return (live, toPrune.Count);
        }, ct);
    }

    private static bool HasAnyFiles(string? dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
            return false;
        return Directory.EnumerateFiles(dirPath, "*", SearchOption.TopDirectoryOnly).Any();
    }

    private static bool HasDatFiles(string? dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
            return false;
        return File.Exists(Path.Combine(dirPath, "TRPTITLE.DAT")) &&
               File.Exists(Path.Combine(dirPath, "TRPTRANS.DAT"));
    }

    public async Task<PortfolioGameRow?> GetGameByNpwrAsync(string npwrId, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            using var conn = _db.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT g.npwr_id, g.cusa_id, g.title, g.folder_path, g.has_title_dat, g.has_trans_dat,
                       g.total_trophies, g.unlocked_count, g.base_count, g.dlc_groups_count,
                       g.cover_path, g.metadata_source, g.current_user_id_hex,
                       (SELECT COUNT(*) FROM psn_profiles p WHERE p.npwr_id = g.npwr_id) AS psn_cnt,
                       g.last_indexed_at, g.conf_path, g.data_path
                FROM portfolio_games g
                WHERE g.npwr_id = $npwr
                """;
            cmd.Parameters.AddWithValue("$npwr", npwrId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;

            return new PortfolioGameRow(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetInt32(4) != 0, r.GetInt32(5) != 0, r.GetInt32(6), r.GetInt32(7),
                r.GetInt32(8), r.GetInt32(9), r.IsDBNull(10) ? null : r.GetString(10),
                r.GetString(11), r.GetString(12), r.GetInt32(13), r.GetString(14),
                r.GetString(15), r.GetString(16));
        }, ct);
    }

    public async Task<Dictionary<int, TrophyMetadataItem>> GetStoredTrophyMetadataAsync(string npwrId, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var map = new Dictionary<int, TrophyMetadataItem>();
            using var conn = _db.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT trophy_id, name, description, grade, group_id, is_hidden
                FROM portfolio_trophies
                WHERE npwr_id = $npwr
                ORDER BY trophy_id ASC
                """;
            cmd.Parameters.AddWithValue("$npwr", npwrId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                int tid = r.GetInt32(0);
                map[tid] = new TrophyMetadataItem(
                    tid,
                    r.GetString(1),
                    r.GetString(2),
                    (TrophyGrade)r.GetInt32(3),
                    r.GetInt32(4),
                    r.GetInt32(5) != 0);
            }
            return map;
        }, ct);
    }

    /// <summary>
    /// Enriquece os títulos/troféus ausentes do portfólio usando múltiplos arquivos trophy_local.db.
    /// </summary>
    public async Task<int> ImportMasterMetadataDbAsync(string dbPath, CancellationToken ct = default)
    {
        var games = _localDbReader.ReadAllGamesFromDb(dbPath);
        if (games.Count == 0) return 0;

        return await Task.Run(() =>
        {
            int updated = 0;
            using var conn = _db.OpenConnection();
            using var tx = conn.BeginTransaction();

            using var updateGame = conn.CreateCommand();
            updateGame.Transaction = tx;
            updateGame.CommandText = """
                UPDATE portfolio_games
                SET title = $title,
                    total_trophies = CASE WHEN $total > 0 THEN $total ELSE total_trophies END,
                    base_count = CASE WHEN $baseCount > 0 THEN $baseCount ELSE base_count END,
                    dlc_groups_count = CASE WHEN $dlcGroups > 0 THEN $dlcGroups ELSE dlc_groups_count END,
                    metadata_source = 'trophy_local.db',
                    updated_at = $now
                WHERE npwr_id = $npwr
                """;
            updateGame.Parameters.Add("$title", SqliteType.Text);
            updateGame.Parameters.Add("$total", SqliteType.Integer);
            updateGame.Parameters.Add("$baseCount", SqliteType.Integer);
            updateGame.Parameters.Add("$dlcGroups", SqliteType.Integer);
            updateGame.Parameters.Add("$now", SqliteType.Text);
            updateGame.Parameters.Add("$npwr", SqliteType.Text);

            using var delTrophies = CreateDeleteTrophiesCommand(conn, tx);
            using var insTrophy = CreateInsertTrophyCommand(conn, tx);

            string nowIso = DateTime.UtcNow.ToString("O");
            foreach (var kv in games)
            {
                ct.ThrowIfCancellationRequested();
                int totalCnt = kv.Value.Trophies.Count;
                int baseCnt = kv.Value.Trophies.Values.Count(t => t.GroupId <= 0);
                int dlcCnt = kv.Value.Trophies.Values.Where(t => t.GroupId > 0).Select(t => t.GroupId).Distinct().Count();

                updateGame.Parameters["$title"].Value = kv.Value.GameTitle;
                updateGame.Parameters["$total"].Value = totalCnt;
                updateGame.Parameters["$baseCount"].Value = baseCnt;
                updateGame.Parameters["$dlcGroups"].Value = dlcCnt;
                updateGame.Parameters["$now"].Value = nowIso;
                updateGame.Parameters["$npwr"].Value = kv.Key;
                int rows = updateGame.ExecuteNonQuery();
                if (rows > 0)
                {
                    delTrophies.Parameters["$npwr"].Value = kv.Key;
                    delTrophies.ExecuteNonQuery();
                    foreach (var t in kv.Value.Trophies.Values)
                    {
                        insTrophy.Parameters["$npwr"].Value = kv.Key;
                        insTrophy.Parameters["$tid"].Value = t.TrophyId;
                        insTrophy.Parameters["$gid"].Value = t.GroupId;
                        insTrophy.Parameters["$grade"].Value = (int)t.Grade;
                        insTrophy.Parameters["$name"].Value = t.Name;
                        insTrophy.Parameters["$desc"].Value = t.Description;
                        insTrophy.Parameters["$hidden"].Value = t.IsHidden ? 1 : 0;
                        insTrophy.ExecuteNonQuery();
                    }
                    updated++;
                }
            }

            tx.Commit();
            return updated;
        }, ct);
    }

    private static Dictionary<string, string> BuildCoverMap(string? coversDir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(coversDir) || !Directory.Exists(coversDir))
            return map;

        foreach (string file in Directory.GetFiles(coversDir))
        {
            string ext = Path.GetExtension(file);
            if (!ext.Equals(".png", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
                continue;

            string key = Path.GetFileNameWithoutExtension(file);
            if (key.StartsWith("NPWR", StringComparison.OrdinalIgnoreCase))
                map[key] = file;
        }
        return map;
    }

    private static string? FindCoverForGame(
        string npwr,
        string? flatDir,
        string? confDir,
        string? trpPath,
        bool hasTrpIcon,
        Dictionary<string, string> coverMap)
    {
        var candidates = new List<string>(4);

        if (coverMap.TryGetValue(npwr, out string? mapped) && File.Exists(mapped))
            candidates.Add(mapped);

        foreach (string? dir in new[] { flatDir, confDir })
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
            foreach (string fileName in new[] { "ICON0.PNG", "ICON0.JPG", "ICON0.JPEG", "cover.png", "cover.jpg" })
            {
                string path = Path.Combine(dir, fileName);
                if (File.Exists(path))
                {
                    candidates.Add(path);
                    break;
                }
            }
        }

        if (candidates.Count > 0)
        {
            // Se houver múltiplas capas (ex: pasta Covers + pasta do jogo), prioriza a modificada mais recentemente
            return candidates
                .OrderByDescending(p => File.GetLastWriteTimeUtc(p))
                .First();
        }

        if (hasTrpIcon && !string.IsNullOrEmpty(trpPath))
            return $"trp://{trpPath}";

        return null;
    }

    private static SqliteCommand CreateUpsertGameCommand(SqliteConnection conn, SqliteTransaction tx)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO portfolio_games (
                npwr_id, cusa_id, title, folder_path, conf_path, data_path, has_title_dat, has_trans_dat,
                total_trophies, unlocked_count, base_count, dlc_groups_count,
                cover_path, metadata_source, current_user_id_hex, last_indexed_at, updated_at
            ) VALUES (
                $npwr, $cusa, $title, $folder, $confPath, $dataPath, $hasTitle, $hasTrans,
                $total, $unlocked, $baseCount, $dlcGroups,
                $cover, $metaSrc, $userHex, $now, $now
            )
            ON CONFLICT(npwr_id) DO UPDATE SET
                cusa_id = CASE WHEN excluded.cusa_id != '' THEN excluded.cusa_id ELSE portfolio_games.cusa_id END,
                title = CASE WHEN excluded.title != excluded.npwr_id THEN excluded.title ELSE portfolio_games.title END,
                folder_path = excluded.folder_path,
                conf_path = CASE WHEN excluded.conf_path != '' THEN excluded.conf_path ELSE portfolio_games.conf_path END,
                data_path = CASE WHEN excluded.data_path != '' THEN excluded.data_path ELSE portfolio_games.data_path END,
                has_title_dat = excluded.has_title_dat,
                has_trans_dat = excluded.has_trans_dat,
                total_trophies = CASE WHEN excluded.total_trophies > 0 THEN excluded.total_trophies ELSE portfolio_games.total_trophies END,
                unlocked_count = excluded.unlocked_count,
                base_count = CASE WHEN excluded.base_count > 0 THEN excluded.base_count ELSE portfolio_games.base_count END,
                dlc_groups_count = excluded.dlc_groups_count,
                cover_path = excluded.cover_path,
                metadata_source = CASE WHEN excluded.metadata_source != 'none' THEN excluded.metadata_source ELSE portfolio_games.metadata_source END,
                current_user_id_hex = CASE WHEN excluded.current_user_id_hex != '' THEN excluded.current_user_id_hex ELSE portfolio_games.current_user_id_hex END,
                last_indexed_at = excluded.last_indexed_at,
                updated_at = excluded.updated_at;
            """;
        cmd.Parameters.Add("$npwr", SqliteType.Text);
        cmd.Parameters.Add("$cusa", SqliteType.Text);
        cmd.Parameters.Add("$title", SqliteType.Text);
        cmd.Parameters.Add("$folder", SqliteType.Text);
        cmd.Parameters.Add("$confPath", SqliteType.Text);
        cmd.Parameters.Add("$dataPath", SqliteType.Text);
        cmd.Parameters.Add("$hasTitle", SqliteType.Integer);
        cmd.Parameters.Add("$hasTrans", SqliteType.Integer);
        cmd.Parameters.Add("$total", SqliteType.Integer);
        cmd.Parameters.Add("$unlocked", SqliteType.Integer);
        cmd.Parameters.Add("$baseCount", SqliteType.Integer);
        cmd.Parameters.Add("$dlcGroups", SqliteType.Integer);
        cmd.Parameters.Add("$cover", SqliteType.Text);
        cmd.Parameters.Add("$metaSrc", SqliteType.Text);
        cmd.Parameters.Add("$userHex", SqliteType.Text);
        cmd.Parameters.Add("$now", SqliteType.Text);
        return cmd;
    }

    private static SqliteCommand CreateDeleteTrophiesCommand(SqliteConnection conn, SqliteTransaction tx)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM portfolio_trophies WHERE npwr_id = $npwr";
        cmd.Parameters.Add("$npwr", SqliteType.Text);
        return cmd;
    }

    private static SqliteCommand CreateInsertTrophyCommand(SqliteConnection conn, SqliteTransaction tx)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO portfolio_trophies (npwr_id, trophy_id, group_id, grade, name, description, is_hidden)
            VALUES ($npwr, $tid, $gid, $grade, $name, $desc, $hidden)
            """;
        cmd.Parameters.Add("$npwr", SqliteType.Text);
        cmd.Parameters.Add("$tid", SqliteType.Integer);
        cmd.Parameters.Add("$gid", SqliteType.Integer);
        cmd.Parameters.Add("$grade", SqliteType.Integer);
        cmd.Parameters.Add("$name", SqliteType.Text);
        cmd.Parameters.Add("$desc", SqliteType.Text);
        cmd.Parameters.Add("$hidden", SqliteType.Integer);
        return cmd;
    }
}
