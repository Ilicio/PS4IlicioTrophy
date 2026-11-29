using System.Buffers.Binary;
using PS4Trophy.Core.Binary;
using PS4Trophy.Core.Models;
using PS4Trophy.Core.Services;
using Xunit;

namespace PS4Trophy.Core.Tests;

public class TrophyBinaryTests
{
    private static string SampleDir(string npwr)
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

    [Fact]
    public void LoadFromFiles_ReadsAllTrophiesIncludingLockedAndDlcGroups()
    {
        string dir = SampleDir("NPWR12514_00");
        var doc = TrophyBinaryDocument.LoadFromFiles(
            Path.Combine(dir, "TRPTITLE.DAT"),
            Path.Combine(dir, "TRPTRANS.DAT"));

        Assert.Equal("NPWR12514_00", doc.NpwrId);
        Assert.Equal("CUSA05904_00", doc.CusaId);
        Assert.Equal("7c7339044012aad9", doc.AccountIdHex);
        Assert.Equal(73, doc.Trophies.Count);

        var summary = doc.BuildSummary();
        Assert.Equal(51, summary.BaseCount);
        Assert.Equal(4, summary.DlcGroupCount);
        Assert.Equal(0, summary.UnlockedCount);
        Assert.Equal(TrophyGrade.Platinum, doc.Trophies[0].Grade);
        Assert.Equal(1, doc.Trophies[51].GroupId);
        Assert.Equal(4, doc.Trophies[72].GroupId);
    }

    [Fact]
    public void UnlockLockAndResign_UpdatesBothFilesAndHeaderCount()
    {
        string dir = SampleDir("NPWR15587_00");
        var doc = TrophyBinaryDocument.LoadFromFiles(
            Path.Combine(dir, "TRPTITLE.DAT"),
            Path.Combine(dir, "TRPTRANS.DAT"));

        var utc = new DateTime(2025, 11, 20, 18, 30, 15, DateTimeKind.Utc);
        doc.UnlockTrophy(0, utc);
        doc.UnlockTrophy(5, utc.AddMinutes(5));
        doc.SetAccountId("AABBCCDDEEFF0011");

        byte[] titleBytes = doc.GetTitleBytes();
        byte[] transBytes = doc.GetTransBytes();

        var reloaded = TrophyBinaryDocument.LoadFromBytes(titleBytes, transBytes);
        Assert.Equal("aabbccddeeff0011", reloaded.AccountIdHex);
        Assert.Equal(2, reloaded.BuildSummary().UnlockedCount);
        Assert.True(reloaded.Trophies[0].IsUnlocked);
        Assert.Equal(utc, reloaded.Trophies[0].UnlockedAtUtc);
        Assert.True(reloaded.Trophies[5].IsUnlocked);
        Assert.False(reloaded.Trophies[1].IsUnlocked);
        // Header 0x1A4 guarda unlockedCount + 1 (row 0 = cabeçalho)
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(transBytes.AsSpan(0x1A4, 4)));

        // Verifica layout compatível com unlocker.exe na linha do troféu 5 (row 6)
        long row5Off = reloaded.Trophies[5].TransRecordOffset!.Value;
        Assert.Equal(0x02, transBytes[(int)row5Off + 0x17]);
        Assert.Equal(0x00, transBytes[(int)row5Off + 0x25]);
        Assert.Equal(5, BinaryPrimitives.ReadInt32BigEndian(transBytes.AsSpan((int)row5Off + 0x40, 4)));
        Assert.Equal((int)reloaded.Trophies[5].Grade, BinaryPrimitives.ReadInt32BigEndian(transBytes.AsSpan((int)row5Off + 0x44, 4)));
        Assert.Equal(0x20, transBytes[(int)row5Off + 0x4A]);

        // Agora bloqueia o troféu 0
        reloaded.LockTrophy(0);
        Assert.Equal(1, reloaded.BuildSummary().UnlockedCount);
        Assert.False(reloaded.Trophies[0].IsUnlocked);
        Assert.Null(reloaded.Trophies[0].UnlockedAtUtc);

        byte[] afterLockTrans = reloaded.GetTransBytes();
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(afterLockTrans.AsSpan(0x1A4, 4)));
        long row0Off = reloaded.Trophies[0].TransRecordOffset!.Value;
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(afterLockTrans.AsSpan((int)row0Off + 0x14, 4)));
        Assert.Equal(0x00, afterLockTrans[(int)row0Off + 0x25]);
    }

    [Fact]
    public void Autopop_BaseOnly_PlatinumLast_WithInterval()
    {
        string dir = SampleDir("NPWR12514_00");
        var doc = TrophyBinaryDocument.LoadFromFiles(
            Path.Combine(dir, "TRPTITLE.DAT"),
            Path.Combine(dir, "TRPTRANS.DAT"));

        var editor = new TrophyEditorService();
        var startUtc = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

        int count = editor.ApplyAutopop(doc, new AutopopOptions(
            BaseTimestampUtc: startUtc,
            Scope: TrophyScopeMode.BaseGameOnly,
            IntervalSeconds: 2,
            PlatinumLast: true));

        Assert.Equal(51, count);
        Assert.Equal(51, doc.BuildSummary().UnlockedCount);
        // Platina (id 0) deve ter o maior timestamp
        DateTime platTime = doc.Trophies[0].UnlockedAtUtc!.Value;
        Assert.Equal(startUtc.AddSeconds(50 * 2), platTime);
        // DLC (id 51) permanece bloqueado
        Assert.False(doc.Trophies[51].IsUnlocked);
    }

    [Fact]
    public void CustomTimestamps_DeltaShiftAndProportionalStretch_WorkAccurately()
    {
        string dir = SampleDir("NPWR15587_00");
        var doc = TrophyBinaryDocument.LoadFromFiles(
            Path.Combine(dir, "TRPTITLE.DAT"),
            Path.Combine(dir, "TRPTRANS.DAT"));

        doc.ApplyMetadata(new Dictionary<int, TrophyMetadataItem>
        {
            [0] = new(0, "Plat Trophy", "", TrophyGrade.Platinum, -1, false),
            [1] = new(1, "First Steps", "", TrophyGrade.Bronze, -1, false),
            [2] = new(2, "Mid Way", "", TrophyGrade.Silver, -1, false)
        });

        var remote = new List<PsnProfileTrophyRecord>
        {
            new(0, "First Steps", TrophyGrade.Bronze, "Base", new DateTime(2020, 1, 1, 10, 0, 0, DateTimeKind.Utc)),
            new(1, "Mid Way", TrophyGrade.Silver, "Base", new DateTime(2020, 1, 1, 11, 0, 0, DateTimeKind.Utc)),
            new(2, "Plat Trophy", TrophyGrade.Platinum, "Base", new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc))
        };

        var editor = new TrophyEditorService();

        // 1. Delta Shift (preserva span de 2h)
        var newLast = new DateTime(2026, 8, 10, 20, 0, 0, DateTimeKind.Utc);
        int appliedDelta = editor.ApplyCustomTimestamps(doc, remote, new CustomTimestampOptions(newLast));
        Assert.Equal(3, appliedDelta);
        Assert.Equal(new DateTime(2026, 8, 10, 18, 0, 0, DateTimeKind.Utc), doc.Trophies[1].UnlockedAtUtc);
        Assert.Equal(new DateTime(2026, 8, 10, 19, 0, 0, DateTimeKind.Utc), doc.Trophies[2].UnlockedAtUtc);
        Assert.Equal(newLast, doc.Trophies[0].UnlockedAtUtc);

        // 2. Proportional Stretch (comprime 2h para 1h: 18:00 -> 19:00, meio vira 18:30)
        var newFirst = new DateTime(2026, 8, 10, 18, 0, 0, DateTimeKind.Utc);
        var stretchedLast = new DateTime(2026, 8, 10, 19, 0, 0, DateTimeKind.Utc);
        editor.ApplyCustomTimestamps(doc, remote, new CustomTimestampOptions(stretchedLast, NewFirstTrophyUtc: newFirst));
        Assert.Equal(newFirst, doc.Trophies[1].UnlockedAtUtc);
        Assert.Equal(new DateTime(2026, 8, 10, 18, 30, 0, DateTimeKind.Utc), doc.Trophies[2].UnlockedAtUtc);
        Assert.Equal(stretchedLast, doc.Trophies[0].UnlockedAtUtc);
    }

    [Fact]
    public void SonyTimeCodec_ConvertsUtcAndLocalRoundTrip()
    {
        var utc = new DateTime(2024, 3, 15, 22, 45, 30, DateTimeKind.Utc);
        Span<byte> buf = stackalloc byte[8];
        SonyTimeCodec.EncodeTicks(utc, buf);
        DateTime? decoded = SonyTimeCodec.DecodeTicks(buf);
        Assert.Equal(utc, decoded);
    }

    [Fact]
    public void UnlockBlankSample_MatchesUnlockerBinaryLayout()
    {
        string dir = SampleDir("NPWR12514_00");
        var doc = TrophyBinaryDocument.LoadFromFiles(
            Path.Combine(dir, "TRPTITLE.DAT"),
            Path.Combine(dir, "TRPTRANS.DAT"));

        var editor = new TrophyEditorService();
        int count = editor.ApplyAutopop(doc, new AutopopOptions(
            BaseTimestampUtc: new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc),
            Scope: TrophyScopeMode.All));

        Assert.Equal(73, count);
        byte[] trans = doc.GetTransBytes();

        // Header 0x1A4 deve armazenar 73 + 1 = 74 (row 0 = cabeçalho + 73 desbloqueados)
        Assert.Equal(74u, BinaryPrimitives.ReadUInt32BigEndian(trans.AsSpan(0x1A4, 4)));

        // Platinum id 0 -> grade 1
        long r0 = doc.Trophies[0].TransRecordOffset!.Value;
        Assert.Equal(0x02, trans[(int)r0 + 0x17]);
        Assert.Equal(0, BinaryPrimitives.ReadInt32BigEndian(trans.AsSpan((int)r0 + 0x40, 4)));
        Assert.Equal(1, BinaryPrimitives.ReadInt32BigEndian(trans.AsSpan((int)r0 + 0x44, 4)));

        // Troféu 72 -> grade correta do próprio TRPTITLE.DAT (Bronze=4, Silver=3, Gold=2)
        long rLast = doc.Trophies[72].TransRecordOffset!.Value;
        Assert.Equal(0x02, trans[(int)rLast + 0x17]);
        Assert.Equal(0x00, trans[(int)rLast + 0x25]);
        Assert.Equal(72, BinaryPrimitives.ReadInt32BigEndian(trans.AsSpan((int)rLast + 0x40, 4)));
        Assert.Equal((int)doc.Trophies[72].Grade, BinaryPrimitives.ReadInt32BigEndian(trans.AsSpan((int)rLast + 0x44, 4)));
        Assert.Equal(0x20, trans[(int)rLast + 0x4A]);
    }

    [Fact]
    public void UnlockerToolRunner_PopulatesBlankDatInPlace_AndPreservesAutopopTimestamps()
    {
        string src = SampleDir("NPWR12514_00");
        string tmp = Path.Combine(Path.GetTempPath(), "ps4trophy_unlocker_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string titlePath = Path.Combine(tmp, "TRPTITLE.DAT");
            string transPath = Path.Combine(tmp, "TRPTRANS.DAT");
            File.Copy(Path.Combine(src, "TRPTITLE.DAT"), titlePath);
            File.Copy(Path.Combine(src, "TRPTRANS.DAT"), transPath);

            bool ok = UnlockerToolRunner.TryRunInPlace(titlePath, transPath, out string details);
            Assert.True(ok, details);

            var unlockedDoc = TrophyBinaryDocument.LoadFromFiles(titlePath, transPath);
            Assert.Equal(73, unlockedDoc.BuildSummary().UnlockedCount);

            var editor = new TrophyEditorService();
            var targetUtc = new DateTime(2026, 11, 28, 19, 30, 0, DateTimeKind.Utc);
            editor.ApplyAutopop(unlockedDoc, new AutopopOptions(targetUtc, TrophyScopeMode.All));
            unlockedDoc.SaveToFiles(titlePath, transPath);

            var reloaded = TrophyBinaryDocument.LoadFromFiles(titlePath, transPath);
            Assert.Equal(73, reloaded.BuildSummary().UnlockedCount);
            Assert.All(reloaded.Trophies, t => Assert.Equal(targetUtc, t.UnlockedAtUtc));
        }
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        }
    }
}
