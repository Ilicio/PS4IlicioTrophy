using System.Buffers.Binary;
using System.Text;
using PS4Trophy.Core.Services;

namespace PS4Trophy.Core.Binary;

public sealed record TrpEntry(string Name, long Offset, long Size);

/// <summary>
/// Leitor leve de arquivos PlayStation TROPHY.TRP (formato big-endian não criptografado encontrado em /user/trophy/conf/NPWR...).
/// Extrai TROPCONF.SFM / TROP_*.SFM e ICON0.PNG diretamente em memória para indexação rápida de milhares de jogos.
/// </summary>
public static class TrpArchiveReader
{
    public const uint TrpMagic = 0xDCA24D00;
    private const int HeaderSize = 64;

    public static IReadOnlyList<TrpEntry> ReadEntries(string trpPath)
    {
        if (!File.Exists(trpPath)) return Array.Empty<TrpEntry>();
        using var fs = new FileStream(trpPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadEntries(fs);
    }

    public static IReadOnlyList<TrpEntry> ReadEntries(Stream stream)
    {
        if (stream.Length < HeaderSize)
            return Array.Empty<TrpEntry>();

        stream.Position = 0;
        Span<byte> hdr = stackalloc byte[HeaderSize];
        if (stream.Read(hdr) < HeaderSize)
            return Array.Empty<TrpEntry>();

        uint magic = BinaryPrimitives.ReadUInt32BigEndian(hdr[0x00..0x04]);
        if (magic != TrpMagic)
            return Array.Empty<TrpEntry>();

        uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(hdr[0x10..0x14]);
        uint entrySize = BinaryPrimitives.ReadUInt32BigEndian(hdr[0x14..0x18]);
        if (entryCount == 0 || entryCount > 4096 || entrySize < 48 || entrySize > 512)
            return Array.Empty<TrpEntry>();

        long tableBytes = (long)entryCount * entrySize;
        if (HeaderSize + tableBytes > stream.Length)
            return Array.Empty<TrpEntry>();

        var entries = new List<TrpEntry>((int)entryCount);
        byte[] entryBuf = new byte[entrySize];
        stream.Position = HeaderSize;

        for (int i = 0; i < entryCount; i++)
        {
            int read = stream.Read(entryBuf, 0, (int)entrySize);
            if (read < 48) break;

            string name = ReadAsciiZ(entryBuf, 0, 32).Trim();
            ulong off = BinaryPrimitives.ReadUInt64BigEndian(entryBuf.AsSpan(0x20, 8));
            ulong size = BinaryPrimitives.ReadUInt64BigEndian(entryBuf.AsSpan(0x28, 8));

            if (!string.IsNullOrEmpty(name) &&
                off <= (ulong)long.MaxValue &&
                size <= (ulong)int.MaxValue &&
                (long)off + (long)size <= stream.Length)
            {
                entries.Add(new TrpEntry(name, (long)off, (long)size));
            }
        }

        return entries;
    }

    public static byte[]? ExtractEntryBytes(string trpPath, params string[] candidateNames)
    {
        if (!File.Exists(trpPath) || candidateNames.Length == 0)
            return null;

        using var fs = new FileStream(trpPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var entries = ReadEntries(fs);
        if (entries.Count == 0) return null;

        TrpEntry? chosen = null;
        foreach (string cand in candidateNames)
        {
            chosen = entries.FirstOrDefault(e => e.Name.Equals(cand, StringComparison.OrdinalIgnoreCase));
            if (chosen != null) break;
        }

        if (chosen == null || chosen.Size <= 0)
            return null;

        byte[] data = new byte[chosen.Size];
        fs.Position = chosen.Offset;
        int totalRead = 0;
        while (totalRead < data.Length)
        {
            int n = fs.Read(data, totalRead, data.Length - totalRead);
            if (n <= 0) break;
            totalRead += n;
        }

        return totalRead == data.Length ? data : null;
    }

    public static byte[]? ExtractIconBytes(string trpPath)
    {
        if (!File.Exists(trpPath)) return null;

        using var fs = new FileStream(trpPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var entries = ReadEntries(fs);
        if (entries.Count == 0) return null;

        var chosen = entries.FirstOrDefault(e => e.Name.Equals("ICON0.PNG", StringComparison.OrdinalIgnoreCase))
            ?? entries.FirstOrDefault(e => e.Name.StartsWith("ICON0_", StringComparison.OrdinalIgnoreCase) &&
                                           e.Name.EndsWith(".PNG", StringComparison.OrdinalIgnoreCase));

        if (chosen == null || chosen.Size <= 0) return null;

        byte[] data = new byte[chosen.Size];
        fs.Position = chosen.Offset;
        int totalRead = 0;
        while (totalRead < data.Length)
        {
            int n = fs.Read(data, totalRead, data.Length - totalRead);
            if (n <= 0) break;
            totalRead += n;
        }
        return totalRead == data.Length ? data : null;
    }

    /// <summary>
    /// Extrai metadados e detecta se há capa ICON0.PNG em uma única leitura do arquivo TROPHY.TRP (ideal para indexação de 12k jogos).
    /// </summary>
    public static (bool hasIcon, GameMetadataBundle? metadata) InspectTrp(
        string trpPath,
        TrophyLocalDbReader dbReader,
        string npwrFallback,
        bool parseMetadata = true)
    {
        if (!File.Exists(trpPath)) return (false, null);

        using var fs = new FileStream(trpPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var entries = ReadEntries(fs);
        if (entries.Count == 0) return (false, null);

        bool hasIcon = entries.Any(e =>
            e.Size > 0 &&
            (e.Name.Equals("ICON0.PNG", StringComparison.OrdinalIgnoreCase) ||
             (e.Name.StartsWith("ICON0_", StringComparison.OrdinalIgnoreCase) &&
              e.Name.EndsWith(".PNG", StringComparison.OrdinalIgnoreCase))));

        if (!parseMetadata)
            return (hasIcon, null);

        var meta = ExtractMetadataFromStream(fs, entries, dbReader, npwrFallback);
        return (hasIcon, meta);
    }

    /// <summary>
    /// Extrai e mescla TROPCONF.SFM (estrutura/grades/grupos) com o arquivo localizado preferencial
    /// (TROP_10.SFM pt-BR, TROP_17.SFM pt-PT, TROP_01.SFM en-US, TROP_00.SFM ou TROP.SFM).
    /// </summary>
    public static GameMetadataBundle? ExtractMetadata(string trpPath, TrophyLocalDbReader dbReader, string npwrFallback)
    {
        if (!File.Exists(trpPath)) return null;

        using var fs = new FileStream(trpPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var entries = ReadEntries(fs);
        if (entries.Count == 0) return null;

        return ExtractMetadataFromStream(fs, entries, dbReader, npwrFallback);
    }

    private static GameMetadataBundle? ExtractMetadataFromStream(
        FileStream fs,
        IReadOnlyList<TrpEntry> entries,
        TrophyLocalDbReader dbReader,
        string npwrFallback)
    {
        GameMetadataBundle? baseMeta = ReadSfmEntry(fs, entries, dbReader, npwrFallback, "TROPCONF.SFM");
        GameMetadataBundle? locMeta = ReadSfmEntry(
            fs,
            entries,
            dbReader,
            npwrFallback,
            "TROP_10.SFM", // Português (BR)
            "TROP_17.SFM", // Português (PT)
            "TROP_01.SFM", // Inglês (US)
            "TROP_00.SFM", // Japonês/padrão
            "TROP.SFM");

        if (baseMeta == null && locMeta == null)
        {
            var anySfm = entries.FirstOrDefault(e => e.Name.EndsWith(".SFM", StringComparison.OrdinalIgnoreCase));
            if (anySfm != null)
                return ReadSfmFromEntry(fs, anySfm, npwrFallback, dbReader);
            return null;
        }

        if (baseMeta == null) return locMeta;
        if (locMeta == null) return baseMeta;

        var merged = new Dictionary<int, Models.TrophyMetadataItem>(baseMeta.Trophies.Count);
        foreach (var kv in baseMeta.Trophies)
        {
            if (locMeta.Trophies.TryGetValue(kv.Key, out var locItem))
            {
                string bestName = !string.IsNullOrWhiteSpace(locItem.Name) && !locItem.Name.StartsWith("Troféu #")
                    ? locItem.Name
                    : kv.Value.Name;
                string bestDesc = !string.IsNullOrWhiteSpace(locItem.Description)
                    ? locItem.Description
                    : kv.Value.Description;
                merged[kv.Key] = kv.Value with { Name = bestName, Description = bestDesc };
            }
            else
            {
                merged[kv.Key] = kv.Value;
            }
        }

        foreach (var kv in locMeta.Trophies)
        {
            if (!merged.ContainsKey(kv.Key))
                merged[kv.Key] = kv.Value;
        }

        string title = !string.IsNullOrWhiteSpace(locMeta.GameTitle) && locMeta.GameTitle != npwrFallback
            ? locMeta.GameTitle
            : baseMeta.GameTitle;

        return new GameMetadataBundle(npwrFallback, title, "TROPHY.TRP", merged);
    }

    private static GameMetadataBundle? ReadSfmEntry(
        FileStream fs,
        IReadOnlyList<TrpEntry> entries,
        TrophyLocalDbReader dbReader,
        string npwrFallback,
        params string[] names)
    {
        foreach (string name in names)
        {
            var entry = entries.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (entry != null)
            {
                var meta = ReadSfmFromEntry(fs, entry, npwrFallback, dbReader);
                if (meta != null) return meta;
            }
        }
        return null;
    }

    private static GameMetadataBundle? ReadSfmFromEntry(
        FileStream fs,
        TrpEntry entry,
        string npwrFallback,
        TrophyLocalDbReader reader)
    {
        if (entry.Size <= 0) return null;
        byte[] buf = new byte[entry.Size];
        fs.Position = entry.Offset;
        int totalRead = 0;
        while (totalRead < buf.Length)
        {
            int n = fs.Read(buf, totalRead, buf.Length - totalRead);
            if (n <= 0) break;
            totalRead += n;
        }
        if (totalRead != buf.Length) return null;

        using var ms = new MemoryStream(buf);
        return reader.TryReadFromTropConfSfmStream(ms, npwrFallback);
    }

    private static string ReadAsciiZ(byte[] buf, int offset, int maxLen)
    {
        int len = 0;
        while (len < maxLen && offset + len < buf.Length && buf[offset + len] != 0)
            len++;
        return Encoding.ASCII.GetString(buf, offset, len);
    }
}
