using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SyncUpRocks.Data.Importers.Library.v1;

namespace SyncUpRocks.Unit.Tests;

public sealed class LibraryArchiveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"library-archive-{Guid.NewGuid():N}");

    public LibraryArchiveTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void ManifestRoundTripsFullSongData()
    {
        var manifest = new LibraryArchiveManifestDocument
        {
            Kind = LibraryArchiveManifest.SongKind,
            ExportedAt = DateTimeOffset.UtcNow,
            Songs =
            [
                new LibraryArchiveSong
                {
                    Name = "Synthetic Song",
                    DurationMilliseconds = 12345,
                    Configuration = JsonSerializer.SerializeToElement(new { tags = new[] { "phil", "drums" } }),
                    Tracks =
                    [
                        new LibraryArchiveTrack
                        {
                            Name = "Cue",
                            Type = "Global",
                            Format = "MarkerCue",
                            Configuration = JsonSerializer.SerializeToElement(new { schemaVersion = 1, markers = Array.Empty<object>() })
                        },
                        new LibraryArchiveTrack
                        {
                            Name = "Audio",
                            Type = "Sync",
                            Format = "Audio",
                            File = "songs/song-1/0.webm",
                            ContentType = "audio/webm"
                        }
                    ]
                }
            ]
        };

        var json = JsonSerializer.Serialize(manifest);
        var parsed = JsonSerializer.Deserialize<LibraryArchiveManifestDocument>(json);

        Assert.NotNull(parsed);
        Assert.Equal(LibraryArchiveManifest.SongKind, parsed.Kind);
        Assert.Single(parsed.Songs);
        Assert.Equal(12345, parsed.Songs[0].DurationMilliseconds);
        Assert.Equal("audio/webm", parsed.Songs[0].Tracks[1].ContentType);
        Assert.Equal(JsonValueKind.Object, parsed.Songs[0].Tracks[0].Configuration!.Value.ValueKind);
    }

    [Fact]
    public void DetectsTheNewManifestAndIgnoresLegacyArchives()
    {
        var modern = CreateArchive(("manifest.json", "{}"), ("songs/song-1/0.lrc", "x"));
        var legacy = CreateArchive(("setlist.json", "{}"), ("songs/a/0.lrc", "x"));

        Assert.True(SongArchiveImporter.HasManifest(modern));
        Assert.False(SongArchiveImporter.HasManifest(legacy));
    }

    [Theory]
    [InlineData("songs/song-1/0.webm", true)]
    [InlineData("songs/song-1/nested/0.webm", true)]
    [InlineData("../escape.webm", false)]
    [InlineData("songs/../../escape.webm", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("songs\\song-1\\0.webm", false)]
    [InlineData("", false)]
    public void ValidatesArchiveRelativePaths(string path, bool expected)
    {
        Assert.Equal(expected, LibraryArchiveLimits.IsSafeRelativePath(path));
    }

    private string CreateArchive(params (string Name, string Content)[] entries)
    {
        var archivePath = Path.Combine(_root, $"archive-{Guid.NewGuid():N}.zip");
        using var stream = File.Create(archivePath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);

        foreach (var (name, content) in entries)
        {
            var entry = archive.CreateEntry(name);
            using var entryStream = entry.Open();
            entryStream.Write(Encoding.UTF8.GetBytes(content));
        }

        return archivePath;
    }
}
