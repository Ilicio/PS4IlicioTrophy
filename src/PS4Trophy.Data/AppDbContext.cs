using Microsoft.Data.Sqlite;

namespace PS4Trophy.Data;

/// <summary>
/// Contexto SQLite unificado do PS4 Ilicio Trophy (Portfólio 12k+, Perfis PSNProfiles, Perfis User ID, Servidores FTP e Configurações).
/// </summary>
public sealed class AppDbContext
{
    public string DbPath { get; }
    public string ConnectionString { get; }

    public AppDbContext(string dbPath)
    {
        DbPath = Path.GetFullPath(dbPath);
        Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(ConnectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA foreign_keys=ON;
            PRAGMA temp_store=MEMORY;
            """;
        pragma.ExecuteNonQuery();
        return conn;
    }

    public void InitializeSchema()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS portfolio_games (
                npwr_id TEXT PRIMARY KEY,
                cusa_id TEXT NOT NULL DEFAULT '',
                title TEXT NOT NULL DEFAULT '',
                folder_path TEXT NOT NULL,
                conf_path TEXT NOT NULL DEFAULT '',
                data_path TEXT NOT NULL DEFAULT '',
                has_title_dat INTEGER NOT NULL DEFAULT 0,
                has_trans_dat INTEGER NOT NULL DEFAULT 0,
                total_trophies INTEGER NOT NULL DEFAULT 0,
                unlocked_count INTEGER NOT NULL DEFAULT 0,
                base_count INTEGER NOT NULL DEFAULT 0,
                dlc_groups_count INTEGER NOT NULL DEFAULT 0,
                cover_path TEXT NULL,
                metadata_source TEXT NOT NULL DEFAULT 'none',
                current_user_id_hex TEXT NOT NULL DEFAULT '',
                last_indexed_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_portfolio_title ON portfolio_games(title);
            CREATE INDEX IF NOT EXISTS idx_portfolio_meta ON portfolio_games(metadata_source);

            CREATE TABLE IF NOT EXISTS portfolio_trophies (
                npwr_id TEXT NOT NULL,
                trophy_id INTEGER NOT NULL,
                group_id INTEGER NOT NULL DEFAULT -1,
                grade INTEGER NOT NULL DEFAULT 4,
                name TEXT NOT NULL DEFAULT '',
                description TEXT NOT NULL DEFAULT '',
                is_hidden INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (npwr_id, trophy_id),
                FOREIGN KEY (npwr_id) REFERENCES portfolio_games(npwr_id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS psn_profiles (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                npwr_id TEXT NOT NULL,
                player_name TEXT NOT NULL,
                source_url TEXT NOT NULL DEFAULT '',
                game_title_web TEXT NOT NULL DEFAULT '',
                total_captured INTEGER NOT NULL DEFAULT 0,
                has_platinum INTEGER NOT NULL DEFAULT 0,
                completion_pct REAL NOT NULL DEFAULT 0,
                first_trophy_utc TEXT NULL,
                last_trophy_utc TEXT NULL,
                captured_at TEXT NOT NULL,
                UNIQUE(npwr_id, source_url)
            );

            CREATE INDEX IF NOT EXISTS idx_psn_profiles_npwr ON psn_profiles(npwr_id);

            CREATE TABLE IF NOT EXISTS psn_profile_trophies (
                profile_id INTEGER NOT NULL,
                seq_index INTEGER NOT NULL,
                trophy_title TEXT NOT NULL,
                grade INTEGER NULL,
                group_label TEXT NOT NULL DEFAULT '',
                unlocked_at_utc TEXT NULL,
                PRIMARY KEY (profile_id, seq_index),
                FOREIGN KEY (profile_id) REFERENCES psn_profiles(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS resign_profiles (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                user_id_hex TEXT NOT NULL,
                ps4_user_name TEXT NOT NULL DEFAULT '',
                notes TEXT NOT NULL DEFAULT '',
                is_default INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS ftp_servers (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                folder TEXT NOT NULL DEFAULT 'Meus Consoles',
                ip TEXT NOT NULL,
                ftp_port INTEGER NOT NULL DEFAULT 2121,
                dbg_port INTEGER NOT NULL DEFAULT 744,
                binloader_port INTEGER NOT NULL DEFAULT 9020,
                logon_type TEXT NOT NULL DEFAULT 'Anonymous',
                username TEXT NOT NULL DEFAULT '',
                password TEXT NOT NULL DEFAULT '',
                is_default INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS app_settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();

        EnsureColumnExists(conn, "portfolio_games", "conf_path", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnExists(conn, "portfolio_games", "data_path", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnExists(conn, "resign_profiles", "avatar_path", "TEXT NOT NULL DEFAULT ''");

        using var backfill = conn.CreateCommand();
        backfill.CommandText = """
            UPDATE portfolio_games
            SET
                total_trophies = COALESCE((SELECT COUNT(*) FROM portfolio_trophies pt WHERE pt.npwr_id = portfolio_games.npwr_id), 0),
                base_count = COALESCE((SELECT COUNT(*) FROM portfolio_trophies pt WHERE pt.npwr_id = portfolio_games.npwr_id AND pt.group_id <= 0), 0),
                dlc_groups_count = COALESCE((SELECT COUNT(DISTINCT pt.group_id) FROM portfolio_trophies pt WHERE pt.npwr_id = portfolio_games.npwr_id AND pt.group_id > 0), 0)
            WHERE (total_trophies = 0 OR dlc_groups_count = 0)
              AND EXISTS (SELECT 1 FROM portfolio_trophies pt WHERE pt.npwr_id = portfolio_games.npwr_id);

            DELETE FROM psn_profile_trophies
            WHERE unlocked_at_utc IS NULL
              AND EXISTS (
                SELECT 1 FROM psn_profiles p
                WHERE p.id = psn_profile_trophies.profile_id
                  AND p.source_url NOT LIKE 'legacy://%'
                  AND (
                    LOWER(TRIM(psn_profile_trophies.trophy_title)) = LOWER(TRIM(psn_profile_trophies.group_label))
                    OR LOWER(TRIM(psn_profile_trophies.trophy_title)) = LOWER(TRIM(p.player_name))
                    OR LOWER(TRIM(psn_profile_trophies.trophy_title)) IN ('base game', 'jogo base')
                  )
              );
            """;
        backfill.ExecuteNonQuery();
    }

    private static void EnsureColumnExists(SqliteConnection conn, string table, string column, string ddlType)
    {
        using var check = conn.CreateCommand();
        check.CommandText = $"PRAGMA table_info({table})";
        using var r = check.ExecuteReader();
        while (r.Read())
        {
            if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return;
        }

        using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {ddlType}";
        alter.ExecuteNonQuery();
    }
}
