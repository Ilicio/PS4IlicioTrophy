using PS4Trophy.Core.Models;
using PS4Trophy.Data;
using Xunit;

namespace PS4Trophy.Core.Tests;

public class SqliteRepositoriesTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppDbContext _db;

    public SqliteRepositoriesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ps4t_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _db = new AppDbContext(Path.Combine(_tempDir, "test.db"));
        _db.InitializeSchema();
    }

    [Fact]
    public async Task PortfolioIndexer_IndexesFoldersAndSearchesFast()
    {
        string? dir = AppContext.BaseDirectory;
        string? sampleRoot = null;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.GetFullPath(Path.Combine(dir, "..", "PS4-Mount", "PS4-Trophy-Mounter", "decrypted"));
            if (Directory.Exists(candidate)) { sampleRoot = candidate; break; }
            dir = Path.GetDirectoryName(dir);
        }
        Assert.NotNull(sampleRoot);

        var repo = new PortfolioRepository(_db);
        var summary = await repo.IndexPortfolioDirectoryAsync(sampleRoot!, null, null);
        Assert.Equal(2, summary.TotalScanned);
        Assert.Equal(2, summary.IndexedOrUpdated);
        Assert.Equal(0, summary.Errors);

        var (total, items) = await repo.SearchGamesAsync("NPWR12514");
        Assert.Equal(1, total);
        Assert.Equal(73, items[0].TotalTrophies);
        Assert.Equal(4, items[0].DlcGroupsCount);
    }

    [Fact]
    public async Task PsnProfileRepository_StoresMultipleProfilesPerGame()
    {
        var repo = new PsnProfileRepository(_db);
        var t1 = new List<PsnProfileTrophyRecord>
        {
            new(0, "Plat", TrophyGrade.Platinum, "Base", new DateTime(2023, 1, 2, 12, 0, 0, DateTimeKind.Utc))
        };
        var t2 = new List<PsnProfileTrophyRecord>
        {
            new(0, "Plat", TrophyGrade.Platinum, "Base", new DateTime(2024, 5, 6, 18, 0, 0, DateTimeKind.Utc))
        };

        await repo.SaveProfileAsync("NPWR12514_00", "JogadorA", "https://psnprofiles.com/trophies/1/JogadorA", "Game X", 100, t1);
        await repo.SaveProfileAsync("NPWR12514_00", "JogadorB", "https://psnprofiles.com/trophies/1/JogadorB", "Game X", 100, t2);

        var list = await repo.GetProfilesForGameAsync("NPWR12514_00");
        Assert.Equal(2, list.Count);

        var trophiesB = await repo.GetProfileTrophiesAsync(list[0].Id);
        Assert.Single(trophiesB);
    }

    [Fact]
    public void ConfigRepositories_SavesResignAndFtpProfiles()
    {
        var cfg = new ConfigRepositories(_db);
        long id = cfg.SaveResignProfile(null, "Minha Conta", "7C7339044012AAD9", "Ilicio", "Principal", true);
        Assert.True(id > 0);
        var profiles = cfg.GetResignProfiles();
        Assert.Single(profiles);
        Assert.Equal("7c7339044012aad9", profiles[0].UserIdHex);

        cfg.SaveFtpServer(new FtpServerRow(0, "PS4 Sala", "Casa", "192.168.1.103", 1337, 744, 9020, "Anonymous", "", "", true));
        Assert.Single(cfg.GetFtpServers());
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }
}
