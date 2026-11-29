using System.Buffers.Binary;
using System.Globalization;

namespace PS4Trophy.Core.Binary;

/// <summary>
/// Codifica e decodifica timestamps Sony PS4 (microssegundos em UTC desde 0001-01-01 00:00:00).
/// </summary>
public static class SonyTimeCodec
{
    private const long TicksPerMicrosecond = 10; // 1 tick .NET = 100 ns = 0.1 us

    /// <summary>
    /// Decodifica 8 bytes big-endian em DateTime UTC, ou null quando zerado (troféu bloqueado).
    /// </summary>
    public static DateTime? DecodeTicks(ReadOnlySpan<byte> bigEndian8)
    {
        if (bigEndian8.Length < 8)
            return null;

        ulong microseconds = BinaryPrimitives.ReadUInt64BigEndian(bigEndian8);
        if (microseconds == 0)
            return null;

        if (microseconds > (ulong)(DateTime.MaxValue.Ticks / TicksPerMicrosecond))
            return null;

        long ticks = (long)(microseconds * TicksPerMicrosecond);
        return new DateTime(ticks, DateTimeKind.Utc);
    }

    /// <summary>
    /// Codifica um DateTime (convertido para UTC) em 8 bytes big-endian no formato Sony.
    /// </summary>
    public static void EncodeTicks(DateTime dateTime, Span<byte> destination8)
    {
        if (destination8.Length < 8)
            throw new ArgumentException("Buffer de destino precisa de ao menos 8 bytes.", nameof(destination8));

        DateTime utc = dateTime.Kind == DateTimeKind.Utc
            ? dateTime
            : dateTime.ToUniversalTime();

        ulong microseconds = (ulong)(utc.Ticks / TicksPerMicrosecond);
        BinaryPrimitives.WriteUInt64BigEndian(destination8, microseconds);
    }

    /// <summary>
    /// Converte uma data/hora UTC para texto formatado no fuso configurado (Local ou UTC).
    /// </summary>
    public static string FormatDisplay(DateTime? utc, bool displayLocalTime, string format = "yyyy-MM-dd HH:mm:ss")
    {
        if (utc is null)
            return string.Empty;

        DateTime normalized = DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc);
        DateTime target = displayLocalTime ? normalized.ToLocalTime() : normalized;
        return target.ToString(format, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Interpreta uma string "yyyy-MM-dd HH:mm:ss" ou ISO-8601 para DateTime UTC.
    /// </summary>
    public static bool TryParseInputToUtc(string input, bool inputIsLocalTime, out DateTime utcResult)
    {
        utcResult = default;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        string trimmed = input.Trim().Replace('T', ' ');
        string[] formats = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "dd/MM/yyyy HH:mm:ss", "dd/MM/yyyy HH:mm"];

        var styles = inputIsLocalTime
            ? DateTimeStyles.AssumeLocal
            : DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;

        if (DateTime.TryParseExact(trimmed, formats, CultureInfo.InvariantCulture, styles, out DateTime parsed))
        {
            utcResult = parsed.ToUniversalTime();
            return true;
        }

        if (DateTime.TryParse(input, CultureInfo.InvariantCulture, styles, out parsed))
        {
            utcResult = parsed.ToUniversalTime();
            return true;
        }

        return false;
    }
}
