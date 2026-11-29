using System.Text.Json;
using Microsoft.Data.Sqlite;
using PS4Trophy.Core.Binary;

namespace PS4Trophy.Data;

public sealed record ResignProfileRow(
    long Id,
    string Name,
    string UserIdHex,
    string Ps4UserName,
    string Notes,
    bool IsDefault,
    string AvatarPath = "");

public sealed record FtpServerRow(
    long Id,
    string Name,
    string Folder,
    string Ip,
    int FtpPort,
    int DbgPort,
    int BinLoaderPort,
    string LogonType,
    string Username,
    string Password,
    bool IsDefault);

public sealed class AppSettingsModel
{
    public string PortfolioRootDir { get; set; } = string.Empty;
    public string MasterDbPath { get; set; } = string.Empty;
    public string CoversDir { get; set; } = string.Empty;
    public string BackupsDir { get; set; } = string.Empty;
    public string LogsDir { get; set; } = string.Empty;
    public bool DisplayLocalTime { get; set; } = true;
    public bool AutoBackupBeforeEdit { get; set; } = true;
    public bool AutoDirectApplyToPs4 { get; set; } = true;
    public string LastPs4Ip { get; set; } = string.Empty;
    public int LastPs4DbgPort { get; set; } = 744;
    public int LastPs4FtpPort { get; set; } = 1337;
    public int LastPs4BinPort { get; set; } = 9020;
}

public sealed class ConfigRepositories
{
    private readonly AppDbContext _db;

    public ConfigRepositories(AppDbContext db)
    {
        _db = db;
    }

    // =========================================================================
    // RESIGN USER ID PROFILES
    // =========================================================================
    public IReadOnlyList<ResignProfileRow> GetResignProfiles()
    {
        var list = new List<ResignProfileRow>();
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, user_id_hex, ps4_user_name, notes, is_default, avatar_path FROM resign_profiles ORDER BY is_default DESC, name COLLATE NOCASE ASC";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new ResignProfileRow(
                r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5) != 0,
                r.IsDBNull(6) ? string.Empty : r.GetString(6)));
        }
        return list;
    }

    public long SaveResignProfile(long? id, string name, string userIdHex, string ps4UserName, string notes, bool isDefault, string? avatarPath = null)
    {
        string normalizedHex = TrophyBinaryDocument.NormalizeAccountHex(userIdHex);
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();

        if (isDefault)
        {
            using var clearDef = conn.CreateCommand();
            clearDef.Transaction = tx;
            clearDef.CommandText = "UPDATE resign_profiles SET is_default = 0";
            clearDef.ExecuteNonQuery();
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (id.HasValue && id.Value > 0)
        {
            cmd.CommandText = """
                UPDATE resign_profiles
                SET name = $name, user_id_hex = $hex, ps4_user_name = $ps4user, notes = $notes, is_default = $def,
                    avatar_path = CASE WHEN $hasAvatar = 1 THEN $avatar ELSE avatar_path END
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$id", id.Value);
            cmd.Parameters.AddWithValue("$hasAvatar", avatarPath != null ? 1 : 0);
            cmd.Parameters.AddWithValue("$avatar", avatarPath ?? string.Empty);
        }
        else
        {
            cmd.CommandText = """
                INSERT INTO resign_profiles (name, user_id_hex, ps4_user_name, notes, is_default, avatar_path, created_at)
                VALUES ($name, $hex, $ps4user, $notes, $def, $avatar, $now)
                RETURNING id;
                """;
            cmd.Parameters.AddWithValue("$avatar", avatarPath ?? string.Empty);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        }

        cmd.Parameters.AddWithValue("$name", name.Trim());
        cmd.Parameters.AddWithValue("$hex", normalizedHex);
        cmd.Parameters.AddWithValue("$ps4user", ps4UserName?.Trim() ?? string.Empty);
        cmd.Parameters.AddWithValue("$notes", notes?.Trim() ?? string.Empty);
        cmd.Parameters.AddWithValue("$def", isDefault ? 1 : 0);

        long finalId = id.HasValue && id.Value > 0
            ? (ExecuteReturningId(cmd, id.Value))
            : Convert.ToInt64(cmd.ExecuteScalar());

        tx.Commit();
        return finalId;
    }

    public void DeleteResignProfile(long id)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM resign_profiles WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    // =========================================================================
    // FTP / PS4 SERVERS
    // =========================================================================
    public IReadOnlyList<FtpServerRow> GetFtpServers()
    {
        var list = new List<FtpServerRow>();
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, folder, ip, ftp_port, dbg_port, binloader_port, logon_type, username, password, is_default FROM ftp_servers ORDER BY is_default DESC, folder COLLATE NOCASE ASC, name COLLATE NOCASE ASC";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new FtpServerRow(
                r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetInt32(4), r.GetInt32(5), r.GetInt32(6),
                r.GetString(7), r.GetString(8), r.GetString(9), r.GetInt32(10) != 0));
        }
        return list;
    }

    public long SaveFtpServer(FtpServerRow srv)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();

        if (srv.IsDefault)
        {
            using var clearDef = conn.CreateCommand();
            clearDef.Transaction = tx;
            clearDef.CommandText = "UPDATE ftp_servers SET is_default = 0";
            clearDef.ExecuteNonQuery();
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (srv.Id > 0)
        {
            cmd.CommandText = """
                UPDATE ftp_servers
                SET name=$name, folder=$folder, ip=$ip, ftp_port=$ftp, dbg_port=$dbg, binloader_port=$bin,
                    logon_type=$logon, username=$user, password=$pass, is_default=$def
                WHERE id=$id
                """;
            cmd.Parameters.AddWithValue("$id", srv.Id);
        }
        else
        {
            cmd.CommandText = """
                INSERT INTO ftp_servers (name, folder, ip, ftp_port, dbg_port, binloader_port, logon_type, username, password, is_default)
                VALUES ($name, $folder, $ip, $ftp, $dbg, $bin, $logon, $user, $pass, $def)
                RETURNING id;
                """;
        }

        cmd.Parameters.AddWithValue("$name", srv.Name.Trim());
        cmd.Parameters.AddWithValue("$folder", string.IsNullOrWhiteSpace(srv.Folder) ? "Meus Consoles" : srv.Folder.Trim());
        cmd.Parameters.AddWithValue("$ip", srv.Ip.Trim());
        cmd.Parameters.AddWithValue("$ftp", srv.FtpPort);
        cmd.Parameters.AddWithValue("$dbg", srv.DbgPort);
        cmd.Parameters.AddWithValue("$bin", srv.BinLoaderPort);
        cmd.Parameters.AddWithValue("$logon", string.IsNullOrWhiteSpace(srv.LogonType) ? "Anonymous" : srv.LogonType.Trim());
        cmd.Parameters.AddWithValue("$user", srv.Username ?? string.Empty);
        cmd.Parameters.AddWithValue("$pass", srv.Password ?? string.Empty);
        cmd.Parameters.AddWithValue("$def", srv.IsDefault ? 1 : 0);

        long finalId = srv.Id > 0 ? ExecuteReturningId(cmd, srv.Id) : Convert.ToInt64(cmd.ExecuteScalar());
        tx.Commit();
        return finalId;
    }

    public void DeleteFtpServer(long id)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM ftp_servers WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public int ImportLegacyFtpTreeJson(string jsonPath)
    {
        if (!File.Exists(jsonPath)) return 0;
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        int count = 0;

        void Walk(JsonElement node, string currentFolder)
        {
            bool isFolder = node.TryGetProperty("IsFolder", out var fEl) && fEl.GetBoolean();
            string name = node.TryGetProperty("Name", out var nEl) ? nEl.GetString() ?? "PS4" : "PS4";
            if (!isFolder)
            {
                string ip = node.TryGetProperty("Ip", out var ipEl) ? ipEl.GetString() ?? string.Empty : string.Empty;
                string portStr = node.TryGetProperty("Port", out var pEl) ? pEl.GetString() ?? "2121" : "2121";
                if (!string.IsNullOrWhiteSpace(ip))
                {
                    int ftpPort = int.TryParse(portStr, out int p) ? p : 2121;
                    string logon = node.TryGetProperty("LogonType", out var lEl) ? lEl.GetString() ?? "Anonymous" : "Anonymous";
                    string user = node.TryGetProperty("Username", out var uEl) ? uEl.GetString() ?? string.Empty : string.Empty;
                    string pass = node.TryGetProperty("Password", out var pwEl) ? pwEl.GetString() ?? string.Empty : string.Empty;
                    SaveFtpServer(new FtpServerRow(0, name, currentFolder, ip, ftpPort, 744, 9020, logon, user, pass, count == 0));
                    count++;
                }
            }
            if (node.TryGetProperty("Children", out var children) && children.ValueKind == JsonValueKind.Array)
            {
                string nextFolder = isFolder && name != "Meus Sites" ? name : currentFolder;
                foreach (var child in children.EnumerateArray())
                    Walk(child, nextFolder);
            }
        }

        Walk(doc.RootElement, "Meus Consoles");
        return count;
    }

    // =========================================================================
    // APP SETTINGS
    // =========================================================================
    public AppSettingsModel GetSettings(string defaultDataRoot)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM app_settings";
        using var r = cmd.ExecuteReader();
        while (r.Read()) map[r.GetString(0)] = r.GetString(1);

        string rawMaster = map.GetValueOrDefault("MasterDbPath", string.Empty);
        string resolvedMaster = string.IsNullOrWhiteSpace(rawMaster)
            ? Path.Combine(defaultDataRoot, "db", "trophy_local.db")
            : rawMaster;

        return new AppSettingsModel
        {
            PortfolioRootDir = map.GetValueOrDefault("PortfolioRootDir", Path.Combine(defaultDataRoot, "portfolio")),
            MasterDbPath = resolvedMaster,
            CoversDir = map.GetValueOrDefault("CoversDir", Path.Combine(defaultDataRoot, "covers")),
            BackupsDir = map.GetValueOrDefault("BackupsDir", Path.Combine(defaultDataRoot, "backups")),
            LogsDir = map.GetValueOrDefault("LogsDir", Path.Combine(defaultDataRoot, "logs")),
            DisplayLocalTime = !bool.TryParse(map.GetValueOrDefault("DisplayLocalTime", "true"), out var local) || local,
            AutoBackupBeforeEdit = !bool.TryParse(map.GetValueOrDefault("AutoBackupBeforeEdit", "true"), out var bak) || bak,
            AutoDirectApplyToPs4 = !bool.TryParse(map.GetValueOrDefault("AutoDirectApplyToPs4", "true"), out var direct) || direct,
            LastPs4Ip = map.GetValueOrDefault("LastPs4Ip", string.Empty),
            LastPs4DbgPort = int.TryParse(map.GetValueOrDefault("LastPs4DbgPort", "744"), out var dp) ? dp : 744,
            LastPs4FtpPort = int.TryParse(map.GetValueOrDefault("LastPs4FtpPort", "1337"), out var fp) ? fp : 1337,
            LastPs4BinPort = int.TryParse(map.GetValueOrDefault("LastPs4BinPort", "9020"), out var bp) ? bp : 9020
        };
    }

    public void SaveSettings(AppSettingsModel settings)
    {
        var pairs = new Dictionary<string, string>
        {
            ["PortfolioRootDir"] = settings.PortfolioRootDir ?? string.Empty,
            ["MasterDbPath"] = settings.MasterDbPath ?? string.Empty,
            ["CoversDir"] = settings.CoversDir ?? string.Empty,
            ["BackupsDir"] = settings.BackupsDir ?? string.Empty,
            ["LogsDir"] = settings.LogsDir ?? string.Empty,
            ["DisplayLocalTime"] = settings.DisplayLocalTime.ToString(),
            ["AutoBackupBeforeEdit"] = settings.AutoBackupBeforeEdit.ToString(),
            ["AutoDirectApplyToPs4"] = settings.AutoDirectApplyToPs4.ToString(),
            ["LastPs4Ip"] = settings.LastPs4Ip ?? string.Empty,
            ["LastPs4DbgPort"] = settings.LastPs4DbgPort.ToString(),
            ["LastPs4FtpPort"] = settings.LastPs4FtpPort.ToString(),
            ["LastPs4BinPort"] = settings.LastPs4BinPort.ToString()
        };

        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO app_settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.Add("$k", SqliteType.Text);
        cmd.Parameters.Add("$v", SqliteType.Text);

        foreach (var kv in pairs)
        {
            cmd.Parameters["$k"].Value = kv.Key;
            cmd.Parameters["$v"].Value = kv.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static long ExecuteReturningId(SqliteCommand cmd, long id)
    {
        cmd.ExecuteNonQuery();
        return id;
    }
}
