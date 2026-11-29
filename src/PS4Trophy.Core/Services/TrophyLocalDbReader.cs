using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using PS4Trophy.Core.Models;

namespace PS4Trophy.Core.Services;

public sealed record GameMetadataBundle(
    string NpwrId,
    string GameTitle,
    string Source,
    IReadOnlyDictionary<int, TrophyMetadataItem> Trophies);

/// <summary>
/// Lê metadados oficiais de jogos e troféus a partir de trophy_local.db (SQLite PS4)
/// e de TROPCONF.SFM quando presente na pasta local.
/// </summary>
public sealed class TrophyLocalDbReader
{
    public Dictionary<string, GameMetadataBundle> ReadAllGamesFromDb(string dbPath)
    {
        var result = new Dictionary<string, GameMetadataBundle>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath) || new FileInfo(dbPath).Length == 0)
            return result;

        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        conn.Open();

        if (!TableExists(conn, "tbl_trophy_title") || !TableExists(conn, "tbl_trophy_flag"))
            return result;

        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT trophy_title_id, title FROM tbl_trophy_title";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string npwr = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
                string title = reader.IsDBNull(1) ? string.Empty : reader.GetString(1).Trim();
                if (!string.IsNullOrEmpty(npwr))
                    titles[npwr] = title;
            }
        }

        var trophiesByGame = new Dictionary<string, Dictionary<int, TrophyMetadataItem>>(StringComparer.OrdinalIgnoreCase);
        bool hasHiddenCol = ColumnExists(conn, "tbl_trophy_flag", "hidden");

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = hasHiddenCol
                ? "SELECT trophy_title_id, trophyid, title, description, grade, groupid, hidden FROM tbl_trophy_flag ORDER BY trophy_title_id, trophyid"
                : "SELECT trophy_title_id, trophyid, title, description, grade, groupid, 0 FROM tbl_trophy_flag ORDER BY trophy_title_id, trophyid";

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string npwr = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
                if (string.IsNullOrEmpty(npwr)) continue;

                int tid = reader.GetInt32(1);
                string name = reader.IsDBNull(2) ? $"Troféu #{tid}" : reader.GetString(2);
                string desc = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
                int gradeRaw = reader.IsDBNull(4) ? 4 : reader.GetInt32(4);
                int groupId = reader.IsDBNull(5) ? -1 : reader.GetInt32(5);
                bool hidden = !reader.IsDBNull(6) && reader.GetInt32(6) != 0;

                var grade = Enum.IsDefined(typeof(TrophyGrade), gradeRaw)
                    ? (TrophyGrade)gradeRaw
                    : TrophyGrade.Bronze;

                if (!trophiesByGame.TryGetValue(npwr, out var map))
                {
                    map = new Dictionary<int, TrophyMetadataItem>();
                    trophiesByGame[npwr] = map;
                }

                map[tid] = new TrophyMetadataItem(tid, name, desc, grade, groupId, hidden);
            }
        }

        foreach (var npwr in titles.Keys.Union(trophiesByGame.Keys, StringComparer.OrdinalIgnoreCase))
        {
            titles.TryGetValue(npwr, out var gameTitle);
            trophiesByGame.TryGetValue(npwr, out var trophyMap);
            result[npwr] = new GameMetadataBundle(
                npwr,
                string.IsNullOrWhiteSpace(gameTitle) ? npwr : gameTitle,
                "trophy_local.db",
                trophyMap ?? new Dictionary<int, TrophyMetadataItem>());
        }

        return result;
    }

    public GameMetadataBundle? TryReadFromTropConfSfm(string sfmPath, string npwrFallback)
    {
        if (!File.Exists(sfmPath)) return null;

        try
        {
            using var fs = File.OpenRead(sfmPath);
            return TryReadFromTropConfSfmStream(fs, npwrFallback);
        }
        catch
        {
            return null;
        }
    }

    public GameMetadataBundle? TryReadFromTropConfSfmStream(Stream xmlStream, string npwrFallback)
    {
        try
        {
            var doc = XDocument.Load(xmlStream);
            var root = doc.Root;
            if (root == null) return null;

            string titleName = root.Element("title-name")?.Value?.Trim() ?? npwrFallback;
            var map = new Dictionary<int, TrophyMetadataItem>();

            foreach (var el in root.Descendants("trophy"))
            {
                if (!int.TryParse(el.Attribute("id")?.Value, out int tid))
                    continue;

                string ttype = (el.Attribute("ttype")?.Value ?? "B").Trim().ToUpperInvariant();
                var grade = ttype switch
                {
                    "P" => TrophyGrade.Platinum,
                    "G" => TrophyGrade.Gold,
                    "S" => TrophyGrade.Silver,
                    _ => TrophyGrade.Bronze
                };

                bool hidden = string.Equals(el.Attribute("hidden")?.Value, "yes", StringComparison.OrdinalIgnoreCase);
                int groupId = int.TryParse(el.Attribute("gid")?.Value, out int gid) ? (gid <= 0 ? -1 : gid) : -1;

                string name = el.Element("name")?.Value?.Trim() ?? $"Troféu #{tid}";
                string detail = el.Element("detail")?.Value?.Trim() ?? string.Empty;

                map[tid] = new TrophyMetadataItem(tid, name, detail, grade, groupId, hidden);
            }

            return new GameMetadataBundle(npwrFallback, titleName, "TROPCONF.SFM", map);
        }
        catch
        {
            return null;
        }
    }

    private static bool TableExists(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name";
        cmd.Parameters.AddWithValue("$name", tableName);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    private static bool ColumnExists(SqliteConnection conn, string tableName, string columnName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
