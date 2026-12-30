using System.Buffers.Binary;
using System.Text;

namespace SyncUpRocks.Data.Importers.DrumTab.v1;

/// <summary>
/// Compact binary drum pattern (`SUDP`). Mirrors packages/shared/src/parsers/tracks/DrumTabPattern.ts.
/// </summary>
public static class DrumPatternFormat
{
    public const int Version = 2;
    public const int PpQ = 480;
    public const int LaneCount = 9;
    public const int MaxBytes = 1024 * 1024;
    public const int MaxEvents = 100_000;
    public const int MaxBars = 2000;
    public const int MaxTempos = 4096;
    public const int MaxMeters = 4096;
    public const int MaxSections = 255;
    public const int MaxSectionNameBytes = 64;
    public const int MaxTick = 0x7fffffff;
    public const string ContentType = "application/vnd.syncuprocks.drum-pattern";
    public const string FileExtension = ".sudp";

    public static ReadOnlySpan<byte> Magic => "SUDP"u8;
}

/// <summary>
/// Structural validation before a drum pattern is written to object storage. This is deliberately a
/// one-pass byte check: the API never parses a Guitar Pro file.
/// </summary>
public static class DrumPatternValidator
{
    private const int HeaderBytes = 20;
    private const int TempoBytes = 6;
    private const int MeterBytes = 6;
    private const int EventBytes = 7;
    private const int SectionFixedBytes = 5;
    private const int EventFlagMask = 0x0f;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool TryValidate(ReadOnlySpan<byte> data, out string? error)
    {
        error = null;

        if (data.Length < HeaderBytes)
        {
            error = "Drum pattern is truncated.";
            return false;
        }

        if (data.Length > DrumPatternFormat.MaxBytes)
        {
            error = "Drum pattern is too large.";
            return false;
        }

        if (!data[..4].SequenceEqual(DrumPatternFormat.Magic))
        {
            error = "Not a SyncUpRocks drum pattern.";
            return false;
        }

        var version = data[4];
        if (version != 1 && version != DrumPatternFormat.Version)
        {
            error = $"Unsupported drum-pattern version {version}.";
            return false;
        }

        if (data[5] != 0)
        {
            error = "Drum-pattern header flags are reserved.";
            return false;
        }

        var ppq = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
        if (ppq is < 1 or > 9600)
        {
            error = "Drum-pattern PPQ is out of range.";
            return false;
        }

        if (data[8] != DrumPatternFormat.LaneCount)
        {
            error = "Drum-pattern lane count is unsupported.";
            return false;
        }

        if (version == 1 && data[9] != 0)
        {
            error = "Drum-pattern reserved header byte must be zero.";
            return false;
        }

        var sectionCount = version >= 2 ? data[9] : 0;
        if (sectionCount > DrumPatternFormat.MaxSections)
        {
            error = "Drum-pattern has too many sections.";
            return false;
        }

        var barCount = BinaryPrimitives.ReadUInt16LittleEndian(data[10..]);
        if (barCount is < 1 or > DrumPatternFormat.MaxBars)
        {
            error = $"Drum-pattern bar count must be 1-{DrumPatternFormat.MaxBars}.";
            return false;
        }

        var tempoCount = BinaryPrimitives.ReadUInt16LittleEndian(data[12..]);
        var meterCount = BinaryPrimitives.ReadUInt16LittleEndian(data[14..]);
        var eventCount = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);

        if (tempoCount is < 1 or > DrumPatternFormat.MaxTempos)
        {
            error = "Drum-pattern tempo map is empty or too large.";
            return false;
        }

        if (meterCount is < 1 or > DrumPatternFormat.MaxMeters)
        {
            error = "Drum-pattern meter map is empty or too large.";
            return false;
        }

        if (eventCount > DrumPatternFormat.MaxEvents)
        {
            error = "Drum-pattern has too many events.";
            return false;
        }

        var expectedBytes = (long)HeaderBytes
            + (long)tempoCount * TempoBytes
            + (long)meterCount * MeterBytes
            + (long)eventCount * EventBytes;
        if (data.Length < expectedBytes)
        {
            error = "Drum-pattern length does not match its header.";
            return false;
        }

        var offset = HeaderBytes;
        var previousTick = -1L;

        for (var index = 0; index < tempoCount; index++)
        {
            var tick = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
            var bpm = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 4)..]);
            if (tick > DrumPatternFormat.MaxTick)
            {
                error = "Drum-pattern tempo position is out of range.";
                return false;
            }

            if (tick < previousTick)
            {
                error = "Drum-pattern tempo map is not sorted.";
                return false;
            }

            if (bpm is < 1 or > 1000)
            {
                error = "Drum-pattern tempo is out of range.";
                return false;
            }

            previousTick = tick;
            offset += TempoBytes;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(data[HeaderBytes..]) != 0)
        {
            error = "Drum-pattern tempo map must start at tick 0.";
            return false;
        }

        previousTick = -1;
        var meterStart = offset;
        for (var index = 0; index < meterCount; index++)
        {
            var tick = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
            var numerator = data[offset + 4];
            var denominator = data[offset + 5];
            if (tick > DrumPatternFormat.MaxTick)
            {
                error = "Drum-pattern meter position is out of range.";
                return false;
            }

            if (tick < previousTick)
            {
                error = "Drum-pattern meter map is not sorted.";
                return false;
            }

            if (numerator is < 1 or > 64)
            {
                error = "Drum-pattern meter numerator is out of range.";
                return false;
            }

            if (!IsPowerOfTwo(denominator) || denominator > 64)
            {
                error = "Drum-pattern meter denominator must be a power of two (max 64).";
                return false;
            }

            previousTick = tick;
            offset += MeterBytes;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(data[meterStart..]) != 0)
        {
            error = "Drum-pattern meter map must start at tick 0.";
            return false;
        }

        previousTick = -1;
        for (var index = 0; index < eventCount; index++)
        {
            var tick = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
            var lane = data[offset + 4];
            var velocity = data[offset + 5];
            var flags = data[offset + 6];
            if (tick > DrumPatternFormat.MaxTick)
            {
                error = "Drum-pattern event position is out of range.";
                return false;
            }

            if (tick < previousTick)
            {
                error = "Drum-pattern events are not sorted.";
                return false;
            }

            if (lane >= DrumPatternFormat.LaneCount)
            {
                error = "Drum-pattern lane is out of range.";
                return false;
            }

            if (velocity is < 1 or > 127)
            {
                error = "Drum-pattern velocity must be 1-127.";
                return false;
            }

            if ((flags & ~EventFlagMask) != 0)
            {
                error = "Drum-pattern event flags contain reserved bits.";
                return false;
            }

            previousTick = tick;
            offset += EventBytes;
        }

        previousTick = -1;
        for (var index = 0; index < sectionCount; index++)
        {
            if (offset + SectionFixedBytes > data.Length)
            {
                error = "Drum-pattern length does not match its header.";
                return false;
            }

            var tick = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
            offset += 4;
            var nameLength = data[offset++];
            if (tick > DrumPatternFormat.MaxTick)
            {
                error = "Drum-pattern section position is out of range.";
                return false;
            }

            if (tick < previousTick)
            {
                error = "Drum-pattern sections are not sorted.";
                return false;
            }

            if (nameLength is < 1 or > DrumPatternFormat.MaxSectionNameBytes)
            {
                error = $"Drum-pattern section name must be 1-{DrumPatternFormat.MaxSectionNameBytes} bytes.";
                return false;
            }

            if (offset + nameLength > data.Length)
            {
                error = "Drum-pattern length does not match its header.";
                return false;
            }

            if (!IsValidUtf8(data.Slice(offset, nameLength)))
            {
                error = "Drum-pattern section name is not valid UTF-8.";
                return false;
            }

            offset += nameLength;
            previousTick = tick;
        }

        if (offset != data.Length)
        {
            error = "Drum-pattern length does not match its header.";
            return false;
        }

        return true;
    }

    private static bool IsPowerOfTwo(byte value) => value > 0 && (value & (value - 1)) == 0;

    private static bool IsValidUtf8(ReadOnlySpan<byte> value)
    {
        try
        {
            _ = StrictUtf8.GetString(value);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
