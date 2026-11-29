using System.Buffers.Binary;
using System.Text;
using PS4Trophy.Core.Binary;
using PS4Trophy.Core.Models;
using PS4Trophy.Core.Services;
using PS4Trophy.Data;
using Xunit;

namespace PS4Trophy.Core.Tests;

public class ConfDataAndTrpTests
{
    [Fact]
    public void TrpArchiveReader_ExtractsLocalizedMetadataAndIcon()
    {
        string tempDir = CreateTempDir();
        try
        {
            string trpPath = Path.Combine(tempDir, "TROPHY.TRP");
            CreateSyntheticTrp(trpPath);

            var reader = new TrophyLocalDbReader();
            var (hasIcon, meta) = TrpArchiveReader.InspectTrp(trpPath, reader, "NPWR99999_00", parseMetadata: true);

            Assert.True(hasIcon);
            Assert.NotNull(meta);
            Assert.Equal("Jogo Teste BR", meta!.GameTitle);
            Assert.Equal(2, meta.Trophies.Count);
            Assert.Equal("Platina Suprema", meta.Trophies[0].Name);
            Assert.Equal(TrophyGrade.Platinum, meta.Trophies[0].Grade);
            Assert.Equal("Troféu DLC", meta.Trophies[1].Name);
            Assert.Equal(1, meta.Trophies[1].GroupId);

            byte[]? icon = TrpArchiveReader.ExtractIconBytes(trpPath);
            Assert.NotNull(icon);
            Assert.Equal((byte)0x89, icon![0]);
            Assert.Equal((byte)'P', icon[1]);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task PortfolioRepository_IndexesBothConfDataAndFlatDatLayouts()
    {
        string tempDir = CreateTempDir();
        try
        {
            string portfolioRoot = Path.Combine(tempDir, "portfolio");
            string confGameDir = Path.Combine(portfolioRoot, "conf", "NPWR99999_00");
            string dataGameDir = Path.Combine(portfolioRoot, "data", "NPWR99999_00");
            Directory.CreateDirectory(confGameDir);
            Directory.CreateDirectory(dataGameDir);

            CreateSyntheticTrp(Path.Combine(confGameDir, "TROPHY.TRP"));
            await File.WriteAllTextAsync(Path.Combine(confGameDir, "TRPPARAM.INI"), "NPWR=NPWR99999_00");
            await File.WriteAllBytesAsync(Path.Combine(dataGameDir, "sealedkey"), new byte[32]);
            await File.WriteAllBytesAsync(Path.Combine(dataGameDir, "trophy.img"), new byte[64]);

            // Inclui também uma pasta plana com TRPTITLE.DAT + TRPTRANS.DAT
            string flatSample = FindSampleDir("NPWR15587_00");
            string flatDest = Path.Combine(portfolioRoot, "NPWR15587_00");
            Directory.CreateDirectory(flatDest);
            File.Copy(Path.Combine(flatSample, "TRPTITLE.DAT"), Path.Combine(flatDest, "TRPTITLE.DAT"));
            File.Copy(Path.Combine(flatSample, "TRPTRANS.DAT"), Path.Combine(flatDest, "TRPTRANS.DAT"));

            string dbPath = Path.Combine(tempDir, "test_app.db");
            var db = new AppDbContext(dbPath);
            db.InitializeSchema();
            var repo = new PortfolioRepository(db);

            var summary = await repo.IndexPortfolioDirectoryAsync(portfolioRoot, null, null);
            Assert.Equal(2, summary.TotalScanned);
            Assert.Equal(2, summary.IndexedOrUpdated);
            Assert.Equal(0, summary.Errors);

            var (confTotal, confItems) = await repo.SearchGamesAsync(null, "conf_data", 0, 20);
            Assert.Equal(1, confTotal);
            var confGame = Assert.Single(confItems);
            Assert.Equal("NPWR99999_00", confGame.NpwrId);
            Assert.Equal("Jogo Teste BR", confGame.Title);
            Assert.False(string.IsNullOrEmpty(confGame.ConfPath));
            Assert.False(string.IsNullOrEmpty(confGame.DataPath));
            Assert.StartsWith("trp://", confGame.CoverPath, StringComparison.OrdinalIgnoreCase);

            var (datTotal, datItems) = await repo.SearchGamesAsync(null, "editable_dat", 0, 20);
            Assert.Equal(1, datTotal);
            Assert.Equal("NPWR15587_00", datItems[0].NpwrId);

            var storedTrophies = await repo.GetStoredTrophyMetadataAsync("NPWR99999_00");
            Assert.Equal(2, storedTrophies.Count);
            Assert.Equal(1, storedTrophies[1].GroupId);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task PortfolioRepository_Reindex_CleansRemovedGamesAndEmptyDirectory()
    {
        string tempDir = CreateTempDir();
        try
        {
            string portfolioRoot = Path.Combine(tempDir, "portfolio");
            string confGameDir = Path.Combine(portfolioRoot, "conf", "NPWR99999_00");
            string dataGameDir = Path.Combine(portfolioRoot, "data", "NPWR99999_00");
            Directory.CreateDirectory(confGameDir);
            Directory.CreateDirectory(dataGameDir);
            CreateSyntheticTrp(Path.Combine(confGameDir, "TROPHY.TRP"));
            await File.WriteAllBytesAsync(Path.Combine(dataGameDir, "sealedkey"), new byte[32]);

            string flatSample = FindSampleDir("NPWR15587_00");
            string flatDest = Path.Combine(portfolioRoot, "NPWR15587_00");
            Directory.CreateDirectory(flatDest);
            File.Copy(Path.Combine(flatSample, "TRPTITLE.DAT"), Path.Combine(flatDest, "TRPTITLE.DAT"));
            File.Copy(Path.Combine(flatSample, "TRPTRANS.DAT"), Path.Combine(flatDest, "TRPTRANS.DAT"));

            string dbPath = Path.Combine(tempDir, "test_app.db");
            var db = new AppDbContext(dbPath);
            db.InitializeSchema();
            var repo = new PortfolioRepository(db);

            await repo.IndexPortfolioDirectoryAsync(portfolioRoot, null, null);
            Assert.Equal(2, (await repo.SearchGamesAsync(null)).TotalCount);

            // Remove um jogo e reindexa -> precisa remover o ausente do SQLite
            Directory.Delete(flatDest, true);
            await repo.IndexPortfolioDirectoryAsync(portfolioRoot, null, null);
            var (afterOneTotal, afterOneItems) = await repo.SearchGamesAsync(null);
            Assert.Equal(1, afterOneTotal);
            Assert.Equal("NPWR99999_00", afterOneItems[0].NpwrId);

            // Remove todas as pastas deixando o portfólio vazio e reindexa -> banco deve zerar
            Directory.Delete(confGameDir, true);
            Directory.Delete(dataGameDir, true);
            var emptySummary = await repo.IndexPortfolioDirectoryAsync(portfolioRoot, null, null);
            Assert.Equal(0, emptySummary.TotalScanned);
            Assert.Equal(0, (await repo.SearchGamesAsync(null)).TotalCount);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task PortfolioRepository_ReconcilePs4PortfolioStatus_DetectsDeletedConfDataFolders()
    {
        string tempDir = CreateTempDir();
        try
        {
            string portfolioRoot = Path.Combine(tempDir, "portfolio");
            string confGameDir = Path.Combine(portfolioRoot, "conf", "NPWR88888_00");
            string dataGameDir = Path.Combine(portfolioRoot, "data", "NPWR88888_00");
            Directory.CreateDirectory(confGameDir);
            Directory.CreateDirectory(dataGameDir);
            CreateSyntheticTrp(Path.Combine(confGameDir, "TROPHY.TRP"));
            await File.WriteAllBytesAsync(Path.Combine(dataGameDir, "sealedkey"), new byte[32]);

            string dbPath = Path.Combine(tempDir, "test_app.db");
            var db = new AppDbContext(dbPath);
            db.InitializeSchema();
            var repo = new PortfolioRepository(db);

            await repo.IndexPortfolioDirectoryAsync(portfolioRoot, null, null);

            var (liveBefore, prunedBefore) = await repo.ReconcilePs4PortfolioStatusAsync(portfolioRoot, new[] { "NPWR88888_00" });
            Assert.Contains("NPWR88888_00", liveBefore);
            Assert.Equal(0, prunedBefore);

            // Deleta conf e data no Windows Explorer sem passar por "Reindexar"
            Directory.Delete(confGameDir, true);
            Directory.Delete(dataGameDir, true);

            var (liveAfter, prunedAfter) = await repo.ReconcilePs4PortfolioStatusAsync(portfolioRoot, new[] { "NPWR88888_00" });
            Assert.DoesNotContain("NPWR88888_00", liveAfter);
            Assert.Equal(1, prunedAfter);
            Assert.Null(await repo.GetGameByNpwrAsync("NPWR88888_00"));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task PortfolioRepository_Reindex_UpdatesReplacedAndDeletedCovers()
    {
        string tempDir = CreateTempDir();
        try
        {
            string portfolioRoot = Path.Combine(tempDir, "portfolio");
            string coversDir = Path.Combine(tempDir, "covers");
            Directory.CreateDirectory(coversDir);

            string flatSample = FindSampleDir("NPWR15587_00");
            string gameDir = Path.Combine(portfolioRoot, "NPWR15587_00");
            Directory.CreateDirectory(gameDir);
            File.Copy(Path.Combine(flatSample, "TRPTITLE.DAT"), Path.Combine(gameDir, "TRPTITLE.DAT"));
            File.Copy(Path.Combine(flatSample, "TRPTRANS.DAT"), Path.Combine(gameDir, "TRPTRANS.DAT"));

            string oldCover = Path.Combine(coversDir, "NPWR15587_00.png");
            await File.WriteAllBytesAsync(oldCover, new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 1 });

            var db = new AppDbContext(Path.Combine(tempDir, "covers_test.db"));
            db.InitializeSchema();
            var repo = new PortfolioRepository(db);

            await repo.IndexPortfolioDirectoryAsync(portfolioRoot, null, coversDir);
            var row1 = await repo.GetGameByNpwrAsync("NPWR15587_00");
            Assert.Equal(oldCover, row1!.CoverPath);

            // Deleta a capa antiga de coversDir e coloca nova capa dentro da própria pasta do jogo -> deve atualizar CoverPath
            File.Delete(oldCover);
            string newFolderCover = Path.Combine(gameDir, "ICON0.PNG");
            await File.WriteAllBytesAsync(newFolderCover, new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 2 });

            await repo.IndexPortfolioDirectoryAsync(portfolioRoot, null, coversDir);
            var row2 = await repo.GetGameByNpwrAsync("NPWR15587_00");
            Assert.Equal(newFolderCover, row2!.CoverPath);

            // Deleta todas as capas e reindexa -> CoverPath deve zerar para null (não manter caminho morto)
            File.Delete(newFolderCover);
            await repo.IndexPortfolioDirectoryAsync(portfolioRoot, null, coversDir);
            var row3 = await repo.GetGameByNpwrAsync("NPWR15587_00");
            Assert.Null(row3!.CoverPath);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task MasterDbService_EnrichesFromPortfolioTrp_AndMergesExternalDb()
    {
        string tempDir = CreateTempDir();
        try
        {
            string portfolioRoot = Path.Combine(tempDir, "portfolio");
            string confGameDir = Path.Combine(portfolioRoot, "conf", "NPWR99999_00");
            Directory.CreateDirectory(confGameDir);
            CreateSyntheticTrp(Path.Combine(confGameDir, "TROPHY.TRP"));

            string masterDbPath = Path.Combine(tempDir, "db", "trophy_local.db");
            var masterSvc = new MasterDbService();
            var summary = await masterSvc.EnrichFromPortfolioAsync(masterDbPath, portfolioRoot);

            Assert.Equal(1, summary.GamesUpserted);
            Assert.Equal(2, summary.TrophiesUpserted);

            var titles = masterSvc.LookupGameTitles(masterDbPath, new[] { "NPWR99999_00" });
            Assert.Equal("Jogo Teste BR", titles["NPWR99999_00"]);

            var stats = masterSvc.GetStats(masterDbPath);
            Assert.True(stats.Exists);
            Assert.Equal(1, stats.GamesCount);
            Assert.Equal(2, stats.TrophiesCount);

            // Mescla outro trophy_local.db externo mantendo o jogo já existente
            string extDbPath = Path.Combine(tempDir, "ext_trophy_local.db");
            masterSvc.UpsertBundles(extDbPath, new[]
            {
                new GameMetadataBundle(
                    "NPWR77777_00",
                    "External Game",
                    "external",
                    new Dictionary<int, TrophyMetadataItem>
                    {
                        [0] = new(0, "Ext Plat", "All done", TrophyGrade.Platinum, -1, false)
                    })
            });

            var mergeSummary = await masterSvc.MergeExternalDbAsync(masterDbPath, extDbPath, overwriteExisting: false);
            Assert.Equal(1, mergeSummary.GamesUpserted);

            var statsAfter = masterSvc.GetStats(masterDbPath);
            Assert.Equal(2, statsAfter.GamesCount);
            Assert.Equal(3, statsAfter.TrophiesCount);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void CreateSyntheticTrp(string outputPath)
    {
        byte[] tropConf = Encoding.UTF8.GetBytes("""
            <?xml version="1.0" encoding="utf-8"?>
            <trophyconf version="1.1">
              <title-name>Fallback EN</title-name>
              <trophy id="0" ttype="P" hidden="no" gid="000">
                <name>Plat EN</name>
                <detail>All trophies</detail>
              </trophy>
              <trophy id="1" ttype="B" hidden="no" gid="001">
                <name>DLC EN</name>
                <detail>DLC detail</detail>
              </trophy>
            </trophyconf>
            """);

        byte[] tropBr = Encoding.UTF8.GetBytes("""
            <?xml version="1.0" encoding="utf-8"?>
            <trophyconf version="1.1">
              <title-name>Jogo Teste BR</title-name>
              <trophy id="0">
                <name>Platina Suprema</name>
                <detail>Todos os troféus</detail>
              </trophy>
              <trophy id="1">
                <name>Troféu DLC</name>
                <detail>Conquista da expansão</detail>
              </trophy>
            </trophyconf>
            """);

        byte[] pngHeader = { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 };

        var entries = new (string name, byte[] data)[]
        {
            ("TROPCONF.SFM", tropConf),
            ("TROP_10.SFM", tropBr),
            ("ICON0.PNG", pngHeader)
        };

        const int headerSize = 64;
        const int entrySize = 64;
        int dataStart = headerSize + entries.Length * entrySize;

        using var ms = new MemoryStream();
        ms.SetLength(dataStart);
        var offsets = new long[entries.Length];
        ms.Position = dataStart;

        for (int i = 0; i < entries.Length; i++)
        {
            offsets[i] = ms.Position;
            ms.Write(entries[i].data);
        }

        byte[] hdr = new byte[headerSize];
        BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(0x00, 4), TrpArchiveReader.TrpMagic);
        BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(0x04, 4), 2u);
        BinaryPrimitives.WriteUInt64BigEndian(hdr.AsSpan(0x08, 8), (ulong)ms.Length);
        BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(0x10, 4), (uint)entries.Length);
        BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(0x14, 4), (uint)entrySize);
        ms.Position = 0;
        ms.Write(hdr);

        for (int i = 0; i < entries.Length; i++)
        {
            byte[] row = new byte[entrySize];
            Encoding.ASCII.GetBytes(entries[i].name).CopyTo(row, 0);
            BinaryPrimitives.WriteUInt64BigEndian(row.AsSpan(0x20, 8), (ulong)offsets[i]);
            BinaryPrimitives.WriteUInt64BigEndian(row.AsSpan(0x28, 8), (ulong)entries[i].data.Length);
            ms.Write(row);
        }

        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    private static string FindSampleDir(string npwr)
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.GetFullPath(Path.Combine(dir, "..", "PS4-Mount", "PS4-Trophy-Mounter", "decrypted", npwr));
            if (Directory.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        throw new DirectoryNotFoundException($"Sample {npwr} not found.");
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ps4trophy_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}
