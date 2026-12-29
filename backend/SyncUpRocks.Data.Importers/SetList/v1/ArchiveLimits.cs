using System.IO.Compression;

namespace SyncUpRocks.Data.Importers.SetList.v1;

/// <summary>
/// Bounds for an imported archive. These are format limits - what a legitimate Mixing Room export looks like
/// today (lyrics only, a setlist of songs with a handful of tracks each) - not tier limits; the caller still
/// applies the owner's TierQuotaOptions on top.
/// </summary>
public static class ArchiveLimits
{
    public const int MaxSongs = 100;
    public const int MaxTracksPerSong = 20;
    public const int MaxEntries = 3000;
    public const long MaxBytesPerEntry = 128 * 1024;
    public const long MaxBytesTotal = 2 * 1024 * 1024;

    /// <summary>
    /// True when a `song_path` from the archive's JSON is a single directory name. Anything else - blank, a
    /// traversal, an absolute path, a nested path - is not a shape a real export produces.
    /// </summary>
    public static bool IsSafeSegment(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value != "."
        && value != ".."
        && !value.Contains('/')
        && !value.Contains('\\');
}

/// <summary>
/// Extracts an uploaded archive without trusting it: entries must stay inside the destination, and the entry
/// count plus the bytes actually written are capped, so a compression bomb is refused instead of filling the
/// temp volume. Declared entry sizes are ignored because a crafted archive can lie about them.
/// </summary>
public static class ArchiveExtractor
{
    private const int BufferSize = 81920;

    public static bool TryExtract(string archivePath, string destination, out string? failure) =>
        TryExtract(archivePath, destination, ArchiveLimits.MaxEntries, ArchiveLimits.MaxBytesPerEntry, ArchiveLimits.MaxBytesTotal, out failure);

    public static bool TryExtract(
        string archivePath,
        string destination,
        int maxEntries,
        long maxBytesPerEntry,
        long maxBytesTotal,
        out string? failure)
    {
        failure = null;

        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > maxEntries)
        {
            failure = $"Archive has {archive.Entries.Count} entries; the limit is {maxEntries}";
            return false;
        }

        Directory.CreateDirectory(destination);
        var root = Path.GetFullPath(destination);
        var buffer = new byte[BufferSize];
        long totalWritten = 0;

        foreach (var entry in archive.Entries)
        {
            // Directory entries carry a trailing separator and no name; files create their own parents below.
            if (string.IsNullOrWhiteSpace(entry.Name))
                continue;

            if (!TryResolvePath(root, entry.FullName, out var target))
            {
                failure = $"Archive entry '{entry.FullName}' escapes the extraction directory";
                return false;
            }

            var parent = Path.GetDirectoryName(target);
            if (parent is null)
            {
                failure = $"Archive entry '{entry.FullName}' has no parent directory";
                return false;
            }

            Directory.CreateDirectory(parent);

            long entryWritten = 0;
            using var input = entry.Open();
            using var output = File.Create(target);

            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                entryWritten += read;
                totalWritten += read;

                if (entryWritten > maxBytesPerEntry)
                {
                    failure = $"Archive entry '{entry.FullName}' exceeds {maxBytesPerEntry} bytes";
                    return false;
                }

                if (totalWritten > maxBytesTotal)
                {
                    failure = $"Archive expands beyond {maxBytesTotal} bytes";
                    return false;
                }

                output.Write(buffer, 0, read);
            }
        }

        return true;
    }

    /// <summary>
    /// Resolves a path read from the archive's JSON (a song directory, a track file) under <paramref name="root"/>.
    /// The values come from the uploaded archive, so a traversal or an absolute path is rejected outright.
    /// </summary>
    public static bool TryResolveFile(string root, string relativePath, out string fullPath) =>
        TryResolvePath(Path.GetFullPath(root), relativePath, out fullPath);

    private static bool TryResolvePath(string root, string relativePath, out string fullPath)
    {
        fullPath = string.Empty;

        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return false;

        var candidate = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!IsInside(root, candidate))
            return false;

        fullPath = candidate;
        return true;
    }

    private static bool IsInside(string root, string candidate)
    {
        var withSeparator = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return candidate.Length > withSeparator.Length
            && candidate.StartsWith(withSeparator, comparison);
    }
}
