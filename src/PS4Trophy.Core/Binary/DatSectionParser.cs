using System.Buffers.Binary;

namespace PS4Trophy.Core.Binary;

public readonly record struct DatSectionInfo(
    uint SectionId,
    uint EntrySize,
    uint Flag1,
    uint Count,
    long Offset)
{
    public int Stride => (int)EntrySize + 16;
}

/// <summary>
/// Analisa a tabela de seções do cabeçalho binário dos arquivos TRPTITLE.DAT e TRPTRANS.DAT do PS4.
/// </summary>
public sealed class DatSectionParser
{
    private readonly Dictionary<uint, DatSectionInfo> _sections = new();

    public uint Magic { get; }
    public uint Version { get; }
    public IReadOnlyDictionary<uint, DatSectionInfo> Sections => _sections;

    private DatSectionParser(uint magic, uint version, Dictionary<uint, DatSectionInfo> sections)
    {
        Magic = magic;
        Version = version;
        _sections = sections;
    }

    public static DatSectionParser Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 0x50)
            throw new InvalidDataException($"Arquivo DAT muito pequeno ({data.Length} bytes).");

        uint magic = BinaryPrimitives.ReadUInt32BigEndian(data[0..4]);
        uint version = BinaryPrimitives.ReadUInt32BigEndian(data[4..8]);
        uint sectionCount = BinaryPrimitives.ReadUInt32BigEndian(data[8..12]);

        if (sectionCount == 0 || sectionCount > 64 || 0x30 + (sectionCount * 32) > data.Length)
            throw new InvalidDataException($"Tabela de seções inválida no arquivo DAT (seções={sectionCount}).");

        var sections = new Dictionary<uint, DatSectionInfo>((int)sectionCount);
        for (int i = 0; i < sectionCount; i++)
        {
            int entryOff = 0x30 + (i * 32);
            var span = data.Slice(entryOff, 32);
            uint sid = BinaryPrimitives.ReadUInt32BigEndian(span[0..4]);
            uint entrySize = BinaryPrimitives.ReadUInt32BigEndian(span[4..8]);
            uint flag1 = BinaryPrimitives.ReadUInt32BigEndian(span[8..12]);
            uint count = BinaryPrimitives.ReadUInt32BigEndian(span[12..16]);
            ulong offset = BinaryPrimitives.ReadUInt64BigEndian(span[16..24]);

            sections[sid] = new DatSectionInfo(sid, entrySize, flag1, count, (long)offset);
        }

        return new DatSectionParser(magic, version, sections);
    }

    public bool TryGetSection(uint sectionId, out DatSectionInfo info)
        => _sections.TryGetValue(sectionId, out info);

    public DatSectionInfo GetRequiredSection(uint sectionId)
    {
        if (!_sections.TryGetValue(sectionId, out var info))
            throw new InvalidDataException($"Seção obrigatória 0x{sectionId:X} não encontrada no arquivo DAT.");
        return info;
    }
}
