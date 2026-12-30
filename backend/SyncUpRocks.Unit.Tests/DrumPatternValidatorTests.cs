using System.Buffers.Binary;
using System.Text;
using SyncUpRocks.Data.Importers.DrumTab.v1;

namespace SyncUpRocks.Unit.Tests;

public class DrumPatternValidatorTests
{
    public static TheoryData<string, byte[]> ValidPatterns => new()
    {
        { "one hit", BuildPattern() },
        { "empty hits", BuildPattern(hits: []) },
        { "sections", BuildPattern(sections: [(0u, "Intro"), (1920u, "Verse 3")], version: 2) }
    };

    [Theory]
    [MemberData(nameof(ValidPatterns))]
    public void AcceptsAStructurallyValidPattern(string name, byte[] bytes)
    {
        Assert.True(DrumPatternValidator.TryValidate(bytes, out var error), $"{name}: {error}");
        Assert.Null(error);
    }

    [Fact]
    public void RejectsUnsortedSections()
    {
        var bytes = BuildPattern(sections: [(1920u, "Verse 3"), (0u, "Intro")], version: 2);

        Assert.False(DrumPatternValidator.TryValidate(bytes, out var error));
        Assert.Equal("Drum-pattern sections are not sorted.", error);
    }

    [Fact]
    public void RejectsAnOverlongSectionName()
    {
        var bytes = BuildPattern(sections: [(0u, new string('x', DrumPatternFormat.MaxSectionNameBytes + 1))], version: 2);

        Assert.False(DrumPatternValidator.TryValidate(bytes, out var error));
        Assert.Contains("section name", error);
    }

    [Fact]
    public void RejectsBadMagic()
    {
        var bytes = BuildPattern();
        bytes[0] = (byte)'X';

        Assert.False(DrumPatternValidator.TryValidate(bytes, out var error));
        Assert.Equal("Not a SyncUpRocks drum pattern.", error);
    }

    [Fact]
    public void RejectsTruncatedAndTrailingBytes()
    {
        var bytes = BuildPattern();

        Assert.False(DrumPatternValidator.TryValidate(bytes[..^1], out _));

        var extended = new byte[bytes.Length + 1];
        bytes.CopyTo(extended, 0);
        Assert.False(DrumPatternValidator.TryValidate(extended, out var error));
        Assert.Equal("Drum-pattern length does not match its header.", error);
    }

    [Fact]
    public void RejectsReservedEventFlags()
    {
        var bytes = BuildPattern();
        bytes[^1] = 0x80;

        Assert.False(DrumPatternValidator.TryValidate(bytes, out var error));
        Assert.Contains("reserved", error);
    }

    [Fact]
    public void RejectsAnOutOfRangeLane()
    {
        var bytes = BuildPattern();
        bytes[^3] = 9;

        Assert.False(DrumPatternValidator.TryValidate(bytes, out var error));
        Assert.Equal("Drum-pattern lane is out of range.", error);
    }

    [Fact]
    public void RejectsZeroVelocity()
    {
        var bytes = BuildPattern();
        bytes[^2] = 0;

        Assert.False(DrumPatternValidator.TryValidate(bytes, out var error));
        Assert.Equal("Drum-pattern velocity must be 1-127.", error);
    }

    [Fact]
    public void ExposesTheFormatContract()
    {
        Assert.Equal("application/vnd.syncuprocks.drum-pattern", DrumPatternFormat.ContentType);
        Assert.Equal(9, DrumPatternFormat.LaneCount);
        Assert.Equal(480, DrumPatternFormat.PpQ);
    }

    private static byte[] BuildPattern(
        int[]? hits = null,
        (uint Tick, string Name)[]? sections = null,
        int version = 1)
    {
        hits ??= [0, 8, 110, 1];
        sections ??= [];

        const int header = 20;
        const int tempos = 2;
        const int meters = 1;
        var hitCount = hits.Length / 4;
        var sectionBytes = sections.Sum(section => 5 + Encoding.UTF8.GetByteCount(section.Name));

        var bytes = new byte[header + tempos * 6 + meters * 6 + hitCount * 7 + sectionBytes];
        var span = bytes.AsSpan();
        Encoding.ASCII.GetBytes("SUDP", span);
        span[4] = (byte)version;
        span[5] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..], 480);
        span[8] = 9;
        span[9] = (byte)(version >= 2 ? sections.Length : 0);
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(span[12..], tempos);
        BinaryPrimitives.WriteUInt16LittleEndian(span[14..], meters);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], (uint)hitCount);

        var offset = header;
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(span[(offset + 4)..], 120);
        offset += 6;
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], 1920);
        BinaryPrimitives.WriteUInt16LittleEndian(span[(offset + 4)..], 90);
        offset += 6;

        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], 0);
        span[offset + 4] = 4;
        span[offset + 5] = 4;
        offset += 6;

        for (var index = 0; index < hits.Length; index += 4)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], (uint)hits[index]);
            span[offset + 4] = (byte)hits[index + 1];
            span[offset + 5] = (byte)hits[index + 2];
            span[offset + 6] = (byte)hits[index + 3];
            offset += 7;
        }

        foreach (var section in sections)
        {
            var name = Encoding.UTF8.GetBytes(section.Name);
            BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], section.Tick);
            span[offset + 4] = (byte)name.Length;
            name.CopyTo(span[(offset + 5)..]);
            offset += 5 + name.Length;
        }

        return bytes;
    }
}
