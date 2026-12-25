using System.IO.Compression;
using System.Text;
using SyncUpRocks.Data.Importers.SetList.v1;

namespace SyncUpRocks.Unit.Tests;

public sealed class ImportArchiveLimitsTests : IDisposable
{
    private const string SyntheticLyric = "[00:12.20]It's a test line\n[00:15.00]hello world\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"import-limits-{Guid.NewGuid():N}");

    public ImportArchiveLimitsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void ExtractsAWellFormedArchive()
    {
        var archive = CreateArchive(("setlist.json", "{}"), ("songs/a/detail.json", "{}"), ("songs/a/0.lrc", SyntheticLyric));
        var destination = Path.Combine(_root, "ok");

        Assert.True(ArchiveExtractor.TryExtract(archive, destination, out var failure), failure);
        Assert.Equal(SyntheticLyric, File.ReadAllText(Path.Combine(destination, "songs", "a", "0.lrc")));
    }

    [Fact]
    public void RefusesACompressionBomb()
    {
        // Each entry fits the per-entry cap; together they deflate to a few KB but expand to 4 MB.
        var chunk = new byte[100 * 1024];
        var entries = Enumerable.Range(0, 40)
            .Select(i => ($"songs/s{i}/0.lrc", (ReadOnlyMemory<byte>)chunk))
            .ToArray();
        var archive = CreateArchive(entries);
        var destination = Path.Combine(_root, "bomb");

        Assert.False(ArchiveExtractor.TryExtract(archive, destination, out var failure));
        Assert.Contains("expands beyond", failure);

        var written = Directory.Exists(destination)
            ? Directory.GetFiles(destination, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)
            : 0;
        Assert.True(written <= ArchiveLimits.MaxBytesTotal, $"wrote {written} bytes before refusing");
    }

    [Fact]
    public void RefusesAnEntryLargerThanThePerEntryLimit()
    {
        var archive = CreateArchive(("huge.lrc", new byte[ArchiveLimits.MaxBytesPerEntry + 1]), compressed: false);
        var destination = Path.Combine(_root, "huge");

        Assert.False(ArchiveExtractor.TryExtract(archive, destination, out var failure));
        Assert.Contains("exceeds", failure);
    }

    [Fact]
    public void RefusesTooManyEntries()
    {
        var entries = Enumerable.Range(0, ArchiveLimits.MaxEntries + 1)
            .Select(i => ($"f{i}.lrc", (ReadOnlyMemory<byte>)Array.Empty<byte>()))
            .ToArray();
        var archive = CreateArchive(entries);
        var destination = Path.Combine(_root, "many");

        Assert.False(ArchiveExtractor.TryExtract(archive, destination, out var failure));
        Assert.Contains("entries", failure);
    }

    [Theory]
    [InlineData("../escape.lrc")]
    [InlineData("songs/../../escape.lrc")]
    public void RefusesAnEntryOutsideTheDestination(string entryName)
    {
        var archive = CreateArchive((entryName, "x"));
        var destination = Path.Combine(_root, "escape");

        Assert.False(ArchiveExtractor.TryExtract(archive, destination, out var failure));
        Assert.Contains("escapes", failure);
        Assert.False(File.Exists(Path.Combine(_root, "escape.lrc")));
    }

    [Theory]
    [InlineData("../../etc")]
    [InlineData("/etc")]
    public void RefusesASongPathThatLeavesTheArchive(string songPath)
    {
        Assert.False(ArchiveExtractor.TryResolveFile(_root, Path.Combine("songs", songPath, "detail.json"), out _));
    }

    [Theory]
    [InlineData("song-1", true)]
    [InlineData("song_1", true)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("..", false)]
    [InlineData(".", false)]
    [InlineData("a/b", false)]
    [InlineData("..\\x", false)]
    [InlineData("/etc", false)]
    public void OnlyASingleDirectoryNameIsASafeSongPath(string songPath, bool expected)
    {
        Assert.Equal(expected, ArchiveLimits.IsSafeSegment(songPath));
    }

    [Fact]
    public void ResolvesASongPathInsideTheArchive()
    {
        Assert.True(ArchiveExtractor.TryResolveFile(_root, Path.Combine("songs", "song-1", "0.lrc"), out var resolved));
        Assert.StartsWith(Path.GetFullPath(_root), resolved);
        Assert.EndsWith("0.lrc", resolved);
    }

    private string CreateArchive(params (string Name, string Content)[] entries) =>
        CreateArchive(entries.Select(e => (e.Name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(e.Content))).ToArray());

    private string CreateArchive((string Name, byte[] Content) entry, bool compressed) =>
        CreateArchive([(entry.Name, (ReadOnlyMemory<byte>)entry.Content)], compressed);

    private string CreateArchive((string Name, ReadOnlyMemory<byte> Content)[] entries, bool compressed = true)
    {
        var archivePath = Path.Combine(_root, $"archive-{Guid.NewGuid():N}.zip");
        using var stream = File.Create(archivePath);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);

        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name, compressed ? CompressionLevel.SmallestSize : CompressionLevel.NoCompression);
            using var entryStream = entry.Open();
            entryStream.Write(content.Span);
        }

        return archivePath;
    }
}
