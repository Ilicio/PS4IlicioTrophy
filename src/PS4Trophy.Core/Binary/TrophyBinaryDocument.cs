using System.Buffers.Binary;
using System.Text;
using PS4Trophy.Core.Models;

namespace PS4Trophy.Core.Binary;

/// <summary>
/// Representa o par binário TRPTITLE.DAT + TRPTRANS.DAT em memória,
/// realizando leitura e gravação determinísticas via tabela de seções.
/// </summary>
public sealed class TrophyBinaryDocument
{
    private const uint SecAccount = 0x00000002;
    private const uint SecHeaderInfo = 0x00000100;
    private const uint SecTransEntries = 0x00000200;
    private const uint SecTitleDefs = 0x00000500;
    private const uint SecTitleStates = 0x00000800;

    private readonly byte[] _titleBytes;
    private readonly byte[] _transBytes;
    private readonly DatSectionParser _titleParser;
    private readonly DatSectionParser _transParser;

    private readonly long _titleAccountOffset;
    private readonly long _transAccountOffset;
    private readonly long _transUnlockedCountOffset;
    private readonly DatSectionInfo _titleDefSec;
    private readonly DatSectionInfo _titleStateSec;
    private readonly DatSectionInfo _transSec;

    private readonly List<TrophyEntry> _trophies = new();
    private readonly Dictionary<int, int> _trophyIndexById = new();

    public string NpwrId { get; }
    public string CusaId { get; }
    public string AccountIdHex { get; private set; }
    public IReadOnlyList<TrophyEntry> Trophies => _trophies;

    private TrophyBinaryDocument(
        byte[] titleBytes,
        byte[] transBytes,
        DatSectionParser titleParser,
        DatSectionParser transParser)
    {
        _titleBytes = titleBytes;
        _transBytes = transBytes;
        _titleParser = titleParser;
        _transParser = transParser;

        var tAcctSec = _titleParser.GetRequiredSection(SecAccount);
        var xAcctSec = _transParser.GetRequiredSection(SecAccount);
        _titleAccountOffset = tAcctSec.Offset + 0x30;
        _transAccountOffset = xAcctSec.Offset + 0x30;

        AccountIdHex = ReadAccountIdHex(_transBytes, _transAccountOffset);

        var xInfoSec = _transParser.GetRequiredSection(SecHeaderInfo);
        NpwrId = ReadAsciiZ(_transBytes, (int)xInfoSec.Offset + 0x10, 16);
        if (string.IsNullOrWhiteSpace(NpwrId) && _titleParser.TryGetSection(SecHeaderInfo, out var tInfoSec))
        {
            string cand = ReadAsciiZ(_titleBytes, (int)tInfoSec.Offset + 0x10, 16);
            if (cand.StartsWith("NPWR", StringComparison.OrdinalIgnoreCase))
                NpwrId = cand;
        }

        _transUnlockedCountOffset = xInfoSec.Offset + 0x44;

        _titleDefSec = _titleParser.GetRequiredSection(SecTitleDefs);
        _titleStateSec = _titleParser.GetRequiredSection(SecTitleStates);
        _transSec = _transParser.GetRequiredSection(SecTransEntries);

        CusaId = ReadAsciiZ(_transBytes, (int)_transSec.Offset + 0x30, 16);
        if (string.IsNullOrWhiteSpace(CusaId))
            CusaId = NpwrId;

        ParseTrophies();
    }

    public static TrophyBinaryDocument LoadFromFiles(string titleDatPath, string transDatPath)
    {
        byte[] title = File.ReadAllBytes(titleDatPath);
        byte[] trans = File.ReadAllBytes(transDatPath);
        return LoadFromBytes(title, trans);
    }

    public static TrophyBinaryDocument LoadFromBytes(byte[] titleBytes, byte[] transBytes)
    {
        byte[] titleCopy = (byte[])titleBytes.Clone();
        byte[] transCopy = (byte[])transBytes.Clone();
        var titleParser = DatSectionParser.Parse(titleCopy);
        var transParser = DatSectionParser.Parse(transCopy);
        return new TrophyBinaryDocument(titleCopy, transCopy, titleParser, transParser);
    }

    public byte[] GetTitleBytes() => (byte[])_titleBytes.Clone();
    public byte[] GetTransBytes() => (byte[])_transBytes.Clone();

    public void SaveToFiles(string titleDatPath, string transDatPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(titleDatPath))!);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(transDatPath))!);
        File.WriteAllBytes(titleDatPath, _titleBytes);
        File.WriteAllBytes(transDatPath, _transBytes);
    }

    private void ParseTrophies()
    {
        _trophies.Clear();
        _trophyIndexById.Clear();

        var defsById = new Dictionary<int, (TrophyGrade grade, bool hidden, int groupId)>();
        int defStride = _titleDefSec.Stride;
        for (int i = 0; i < _titleDefSec.Count; i++)
        {
            long rowOff = _titleDefSec.Offset + ((long)i * defStride);
            if (rowOff + defStride > _titleBytes.Length) break;
            var span = _titleBytes.AsSpan((int)rowOff, defStride);

            int tid = BinaryPrimitives.ReadInt32BigEndian(span.Slice(0x10, 4));
            int gradeRaw = BinaryPrimitives.ReadInt32BigEndian(span.Slice(0x14, 4));
            int hiddenRaw = BinaryPrimitives.ReadInt32BigEndian(span.Slice(0x18, 4));
            int group2 = BinaryPrimitives.ReadInt32BigEndian(span.Slice(0x24, 4));

            var grade = Enum.IsDefined(typeof(TrophyGrade), gradeRaw)
                ? (TrophyGrade)gradeRaw
                : TrophyGrade.Bronze;

            defsById[tid] = (grade, hiddenRaw != 0, group2);
        }

        int stateStride = _titleStateSec.Stride;
        int transStride = _transSec.Stride;

        for (int i = 0; i < _titleStateSec.Count; i++)
        {
            long stateOff = _titleStateSec.Offset + ((long)i * stateStride);
            if (stateOff + stateStride > _titleBytes.Length) break;
            var span = _titleBytes.AsSpan((int)stateOff, stateStride);

            int tid = BinaryPrimitives.ReadInt32BigEndian(span.Slice(0x10, 4));
            byte unlockState = span[0x17];
            DateTime? t1 = SonyTimeCodec.DecodeTicks(span.Slice(0x20, 8));
            DateTime? t2 = SonyTimeCodec.DecodeTicks(span.Slice(0x28, 8));

            long? transOff = null;
            int transRowIndex = tid + 1; // row 0 em 0x200 é o cabeçalho do CUSA
            long candidateTransOff = _transSec.Offset + ((long)transRowIndex * transStride);
            if (transRowIndex >= 1 && transRowIndex < _transSec.Count && candidateTransOff + transStride <= _transBytes.Length)
            {
                transOff = candidateTransOff;
            }

            defsById.TryGetValue(tid, out var def);
            if (def.grade == 0) def.grade = tid == 0 ? TrophyGrade.Platinum : TrophyGrade.Bronze;

            bool isUnlocked = unlockState == 0x01 || t1.HasValue;

            var entry = new TrophyEntry
            {
                Id = tid,
                Grade = def.grade,
                IsHidden = def.hidden,
                GroupId = def.groupId,
                Name = $"Troféu #{tid}",
                Description = string.Empty,
                IsUnlocked = isUnlocked,
                UnlockedAtUtc = isUnlocked ? t1 : null,
                SecondaryTimestampUtc = isUnlocked ? t2 : null,
                TitleRecordOffset = stateOff,
                TransRecordOffset = transOff
            };

            _trophyIndexById[tid] = _trophies.Count;
            _trophies.Add(entry);
        }
    }

    public void ApplyMetadata(IReadOnlyDictionary<int, TrophyMetadataItem> metadataById, string? gameTitle = null)
    {
        foreach (var trophy in _trophies)
        {
            if (metadataById.TryGetValue(trophy.Id, out var meta))
            {
                if (!string.IsNullOrWhiteSpace(meta.Name))
                    trophy.Name = meta.Name;
                if (!string.IsNullOrWhiteSpace(meta.Description))
                    trophy.Description = meta.Description;
                trophy.Grade = meta.Grade;
                trophy.GroupId = meta.GroupId;
                trophy.IsHidden = meta.IsHidden;
            }
        }
    }

    public TrophySetSummary BuildSummary(string? gameTitle = null)
    {
        var groups = _trophies.Select(t => t.GroupId <= 0 ? -1 : t.GroupId).Distinct().OrderBy(g => g).ToList();
        return new TrophySetSummary
        {
            NpwrId = NpwrId,
            CusaId = CusaId,
            GameTitle = string.IsNullOrWhiteSpace(gameTitle) ? NpwrId : gameTitle,
            AccountIdHex = AccountIdHex,
            TotalCount = _trophies.Count,
            UnlockedCount = _trophies.Count(t => t.IsUnlocked),
            BaseCount = _trophies.Count(t => t.GroupId <= 0),
            DlcGroupCount = groups.Count(g => g > 0),
            AvailableGroups = groups,
            Trophies = _trophies
        };
    }

    /// <summary>
    /// Altera o Account/User ID (16 dígitos hexadecimais / 8 bytes) tanto em TRPTITLE.DAT quanto em TRPTRANS.DAT.
    /// </summary>
    public void SetAccountId(string hex16)
    {
        string normalized = NormalizeAccountHex(hex16);
        byte[] bytes = Convert.FromHexString(normalized);

        if (_titleAccountOffset + 8 > _titleBytes.Length || _transAccountOffset + 8 > _transBytes.Length)
            throw new InvalidDataException("Offsets de Account ID fora dos limites do arquivo.");

        Buffer.BlockCopy(bytes, 0, _titleBytes, (int)_titleAccountOffset, 8);
        Buffer.BlockCopy(bytes, 0, _transBytes, (int)_transAccountOffset, 8);
        AccountIdHex = normalized;
    }

    /// <summary>
    /// Desbloqueia o troféu e grava timestamps + flags consistentes em TRPTITLE.DAT e TRPTRANS.DAT.
    /// </summary>
    public void UnlockTrophy(int trophyId, DateTime unlockUtc, DateTime? secondaryUtc = null)
    {
        if (!_trophyIndexById.TryGetValue(trophyId, out int idx))
            throw new KeyNotFoundException($"Troféu ID {trophyId} não encontrado.");

        var trophy = _trophies[idx];
        DateTime utc1 = DateTime.SpecifyKind(unlockUtc.ToUniversalTime(), DateTimeKind.Utc);
        DateTime utc2 = DateTime.SpecifyKind((secondaryUtc ?? utc1).ToUniversalTime(), DateTimeKind.Utc);

        Span<byte> t1Buf = stackalloc byte[8];
        Span<byte> t2Buf = stackalloc byte[8];
        SonyTimeCodec.EncodeTicks(utc1, t1Buf);
        SonyTimeCodec.EncodeTicks(utc2, t2Buf);

        // 1. Atualiza TRPTITLE.DAT (seção 0x800)
        int tOff = (int)trophy.TitleRecordOffset;
        _titleBytes[tOff + 0x17] = 0x01;
        _titleBytes[tOff + 0x1A] = 0x20;
        t1Buf.CopyTo(_titleBytes.AsSpan(tOff + 0x20, 8));
        t2Buf.CopyTo(_titleBytes.AsSpan(tOff + 0x28, 8));

        // 2. Atualiza TRPTRANS.DAT (seção 0x200)
        if (trophy.TransRecordOffset.HasValue)
        {
            int xOff = (int)trophy.TransRecordOffset.Value;
            // Garante cabeçalho de slot e marcador de transação 0x02
            BinaryPrimitives.WriteInt32BigEndian(_transBytes.AsSpan(xOff + 0x00, 4), 0x00000200);
            BinaryPrimitives.WriteInt32BigEndian(_transBytes.AsSpan(xOff + 0x04, 4), (int)_transSec.EntrySize);
            BinaryPrimitives.WriteInt32BigEndian(_transBytes.AsSpan(xOff + 0x10, 4), trophyId + 1);
            BinaryPrimitives.WriteInt32BigEndian(_transBytes.AsSpan(xOff + 0x14, 4), 2);
            _transBytes[xOff + 0x25] = 0x00;

            // Copia CUSA ID do cabeçalho (row 0 + 0x30)
            Buffer.BlockCopy(_transBytes, (int)_transSec.Offset + 0x30, _transBytes, xOff + 0x30, 16);

            int gradeVal = (int)trophy.Grade is >= 1 and <= 4 ? (int)trophy.Grade : (int)TrophyGrade.Bronze;
            BinaryPrimitives.WriteInt32BigEndian(_transBytes.AsSpan(xOff + 0x40, 4), trophyId);
            BinaryPrimitives.WriteInt32BigEndian(_transBytes.AsSpan(xOff + 0x44, 4), gradeVal);
            _transBytes[xOff + 0x4A] = 0x20;
            t1Buf.CopyTo(_transBytes.AsSpan(xOff + 0x50, 8));
            t2Buf.CopyTo(_transBytes.AsSpan(xOff + 0x58, 8));
        }

        trophy.IsUnlocked = true;
        trophy.UnlockedAtUtc = utc1;
        trophy.SecondaryTimestampUtc = utc2;

        UpdateUnlockedCountHeader();
    }

    /// <summary>
    /// Bloqueia/zera um troféu, limpando timestamps e flags em ambos os arquivos.
    /// </summary>
    public void LockTrophy(int trophyId)
    {
        if (!_trophyIndexById.TryGetValue(trophyId, out int idx))
            throw new KeyNotFoundException($"Troféu ID {trophyId} não encontrado.");

        var trophy = _trophies[idx];

        int tOff = (int)trophy.TitleRecordOffset;
        _titleBytes[tOff + 0x17] = 0x00;
        _titleBytes[tOff + 0x1A] = 0x00;
        Array.Clear(_titleBytes, tOff + 0x20, 16);

        if (trophy.TransRecordOffset.HasValue)
        {
            int xOff = (int)trophy.TransRecordOffset.Value;
            Array.Clear(_transBytes, xOff + 0x14, 4);
            _transBytes[xOff + 0x25] = 0x00;
            Array.Clear(_transBytes, xOff + 0x30, 0x30);
        }

        trophy.IsUnlocked = false;
        trophy.UnlockedAtUtc = null;
        trophy.SecondaryTimestampUtc = null;

        UpdateUnlockedCountHeader();
    }

    private void UpdateUnlockedCountHeader()
    {
        uint unlockedCount = (uint)_trophies.Count(t => t.IsUnlocked);
        // Row 0 da seção 0x200 conta como 1 entrada no cabeçalho de TRPTRANS.DAT (compatível com Sony/unlocker.exe)
        uint headerCount = unlockedCount + 1;
        if (_transUnlockedCountOffset + 4 <= _transBytes.Length)
        {
            BinaryPrimitives.WriteUInt32BigEndian(
                _transBytes.AsSpan((int)_transUnlockedCountOffset, 4),
                headerCount);
        }
    }

    public static string NormalizeAccountHex(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            throw new ArgumentException("User ID hexadecimal não pode ficar vazio.");

        string cleaned = hex.Trim().Replace(" ", "").Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        if (cleaned.Length != 16 || !cleaned.All(Uri.IsHexDigit))
            throw new ArgumentException("O User ID deve conter exatamente 16 caracteres hexadecimais.");

        return cleaned.ToLowerInvariant();
    }

    private static string ReadAccountIdHex(byte[] buffer, long offset)
    {
        if (offset < 0 || offset + 8 > buffer.Length)
            return string.Empty;
        return Convert.ToHexString(buffer.AsSpan((int)offset, 8)).ToLowerInvariant();
    }

    private static string ReadAsciiZ(byte[] buffer, int offset, int maxLen)
    {
        if (offset < 0 || offset >= buffer.Length) return string.Empty;
        int end = Math.Min(buffer.Length, offset + maxLen);
        int len = 0;
        while (offset + len < end && buffer[offset + len] != 0)
            len++;
        return Encoding.ASCII.GetString(buffer, offset, len).Trim();
    }
}
