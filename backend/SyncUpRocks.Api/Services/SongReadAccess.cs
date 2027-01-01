using System.Text.Json;
using SyncUpRocks.Api.Caches;
using SyncUpRocks.Data.Access.Musician.Interfaces;
using SyncUpRocks.Data.Access.S3;

namespace SyncUpRocks.Api.Services;

/// <summary>
/// Read side of a musician's library: songs, setlists and stored track files.
///
/// This type deliberately performs NO ownership checks - it cannot tell who is asking. Callers must verify the
/// owner of what they got back (<see cref="SongDefinition.OwnerId"/>, <see cref="SetlistDefinition.OwnerId"/>,
/// <see cref="FilesetDefinition.OwnerId"/>) before returning it. The owner API checks against the caller's own
/// account; the shared API checks against the jam ticket's host.
/// </summary>
public class SongReadAccess(
    IMusicianDataAccess musicianDataAccess,
    SongInformationCache songInformationCache,
    IS3DataTransfer dataTransfer)
{
    public async Task<SongOverviewItem[]> GetSongsOverview(long ownerId)
    {
        var songs = await musicianDataAccess.Song.GetSongs(ownerId, false);

        return songs
            .Where(s => !s.InTrash && s.Id.HasValue)
            .Select(s => new SongOverviewItem(
                s.Id!.Value,
                s.Name,
                s.SetOrder,
                null,
                s.CreatedAt.ToUnixTimeMilliseconds(),
                s.DurationMilliseconds,
                null,
                s.SnapshotTotalSize))
            .ToArray();
    }

    public async Task<SetOverviewItem[]> GetSetlistsOverview(long ownerId)
    {
        var rows = await musicianDataAccess.Setlist.GetSetListsSongsOverview(ownerId);

        return rows
            .GroupBy(x => x.SetlistId)
            .Select(group =>
            {
                var first = group.First();

                return new SetOverviewItem(
                    MusicianId: first.OwnerId,
                    Id: first.SetlistId!.Value,
                    Name: first.SetlistName,
                    CreatedAtMsUtc: first.SetlistCreatedAt.ToUnixTimeMilliseconds(),
                    Songs: group
                        .OrderBy(s => s.SongSetOrder)
                        .Where(s => s.SongId.HasValue)
                        .Select(s => new SongOverviewItem(
                            Id: s.SongId!.Value,
                            Name: s.SongName,
                            SetOrder: s.SongSetOrder))
                        .ToArray());
            })
            .ToArray();
    }

    public async Task<SetCompleteItem?> GetSetlistComplete(long setlistId, bool useCache = true)
    {
        var data = await songInformationCache.GetCompleteMusicianSetlist(setlistId, useCache);
        if (data?.Set.Id is null)
            return null;

        var fileSizeByFilesetId = FileSizeByFilesetId(data.LatestFileVersions);
        var fileUploadMsByFilesetId = FileUploadMsByFilesetId(data.LatestFileVersions);
        var tracksBySong = data.Tracks.ToLookup(t => t.SongId);

        var songs = data.Songs
            .Where(s => s.Id.HasValue)
            .Select(s => ProjectSong(
                s,
                data.Set.OwnerId,
                s.SetOrder,
                tracksBySong[s.Id!.Value],
                fileSizeByFilesetId,
                fileUploadMsByFilesetId))
            .ToArray();

        return new SetCompleteItem(
            MusicianId: data.Set.OwnerId,
            Id: data.Set.Id!.Value,
            Name: data.Set.Name,
            CreatedAtMsUtc: data.Set.CreatedAt.ToUnixTimeMilliseconds(),
            Songs: songs,
            Configuration: data.Set.Configuration);
    }

    public async Task<SongItem?> GetSongComplete(long songId)
    {
        var data = await musicianDataAccess.GetSongComplete(songId);
        if (data?.Song.Id is null)
            return null;

        var fileSizeByFilesetId = FileSizeByFilesetId(data.LatestFileVersions);
        var fileUploadMsByFilesetId = FileUploadMsByFilesetId(data.LatestFileVersions);
        var tracks = data.Tracks.ToLookup(t => t.SongId);

        return ProjectSong(
            data.Song,
            data.Song.OwnerId,
            setOrder: 0,
            tracks[data.Song.Id!.Value],
            fileSizeByFilesetId,
            fileUploadMsByFilesetId);
    }

    public Task<FilesetDefinition?> GetFileset(long filesetId)
        => musicianDataAccess.Fileset.GetFilesetById(filesetId);

    /// <summary>
    /// Resolve the stored version to serve. Exactly one of <paramref name="fileVersionId"/> (row id) or
    /// <paramref name="versionNumber"/> (per-fileset version) selects it; neither means "latest".
    /// </summary>
    public async Task<FileVersionDefinition?> GetFileVersion(long filesetId, long? fileVersionId, int? versionNumber)
    {
        var versions = await musicianDataAccess.Fileset.GetFileVersions(filesetId, onlyLatest: false);

        if (fileVersionId is long id)
            return versions.FirstOrDefault(f => f.Id == id);

        if (versionNumber is int number)
            return versions.FirstOrDefault(f => f.VersionNumber == number);

        return versions.OrderByDescending(f => f.VersionNumber).FirstOrDefault();
    }

    /// <summary>Open an already resolved version; callers that need validators resolve it first.</summary>
    public async Task<FileVersionContent?> OpenFileVersion(FileVersionDefinition version)
    {
        if (version.FileProviderId is not long providerId)
            return null;

        var stream = await dataTransfer.GetDataStream(providerId, version.FileLocation);
        var contentType = string.IsNullOrWhiteSpace(version.ContentType) ? "application/octet-stream" : version.ContentType;

        return new FileVersionContent(stream, contentType, version);
    }

    private static Dictionary<long, long> FileSizeByFilesetId(IEnumerable<FileVersionDefinition> versions) =>
        versions
            .Where(version => version.FilesetId.HasValue)
            .GroupBy(version => version.FilesetId!.Value)
            .ToDictionary(group => group.Key, group => group.Sum(version => version.FileSizeBytes));

    private static Dictionary<long, long?> FileUploadMsByFilesetId(IEnumerable<FileVersionDefinition> versions) =>
        versions
            .Where(version => version.FilesetId.HasValue)
            .GroupBy(version => version.FilesetId!.Value)
            .ToDictionary(group => group.Key, group => (long?)group.Max(version => version.UploadedAt).ToUnixTimeMilliseconds());

    private static SongItem ProjectSong(
        SongDefinition song,
        long musicianId,
        int setOrder,
        IEnumerable<TrackDefinition> tracks,
        Dictionary<long, long> fileSizeByFilesetId,
        Dictionary<long, long?> fileUploadMsByFilesetId)
    {
        var trackList = tracks.ToArray();
        long SizeOf(TrackDefinition track) =>
            track.FileSetId.HasValue ? fileSizeByFilesetId.GetValueOrDefault(track.FileSetId.Value) : 0;
        long? LatestFileUploadMs(TrackDefinition track) =>
            track.FileSetId.HasValue ? fileUploadMsByFilesetId.GetValueOrDefault(track.FileSetId.Value) : null;

        return new SongItem(
            Id: song.Id!.Value,
            MusicianId: musicianId,
            Name: song.Name,
            DurationMilliseconds: song.DurationMilliseconds,
            CreatedAtMsUtc: song.CreatedAt.ToUnixTimeMilliseconds(),
            SetOrder: setOrder,
            Configuration: song.Configuration is not null ? JsonSerializer.Serialize(song.Configuration) : null,
            TotalFileSizeBytes: trackList.Sum(SizeOf),
            Tracks: trackList
                .Select(t => new TrackItem(
                    Id: t.Id ?? 0,
                    SongId: t.SongId,
                    FileSetId: t.FileSetId ?? 0,
                    FileSizeBytes: SizeOf(t),
                    Name: t.Name,
                    Type: t.Type,
                    Format: t.Format,
                    CreatedAtMsUtc: t.CreatedAt.ToUnixTimeMilliseconds(),
                    VersionNumber: t.VersionNumber,
                    Configuration: t.Configuration is not null ? JsonSerializer.Serialize(t.Configuration) : null,
                    FileUploadedAtMsUtc: LatestFileUploadMs(t)))
                .ToArray());
    }
}

public sealed record FileVersionContent(Stream Stream, string ContentType, FileVersionDefinition Version);
