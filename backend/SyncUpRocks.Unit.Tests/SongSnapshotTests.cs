using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SyncUpRocks.Data.Access;
using SyncUpRocks.Data.Access.Account;
using SyncUpRocks.Data.Access.Musician;
using SyncUpRocks.Data.Access.Musician.Interfaces;
using SyncUpRocks.Data.Access.S3;
using Xunit;

namespace SyncUpRocks.Unit.Tests;

/// <summary>
/// Every path that changes a track, its fileset or a fileset version must refresh the owning song's
/// snapshot_total_size, because quota checks read that column instead of walking the file versions.
/// </summary>
public class SongSnapshotTests : IClassFixture<DataAccessFixture>
{
    private readonly DataAccessFixture _dataAccess;
    private readonly MusicianDataAccess _access;

    public SongSnapshotTests(DataAccessFixture dataAccess)
    {
        _dataAccess = dataAccess;
        _access = new MusicianDataAccess(new ValueBasedOptionsMonitor<ConnectionStrings>(dataAccess.ConnectionStrings));
    }

    [Fact]
    public async Task SnapshotFollowsTheNewestFileVersionAndTrackDeletion()
    {
        var ownerId = await _dataAccess.GetOrCreateUser(Guid.NewGuid());
        var song = new SongDefinition
        {
            CreatedAt = DateTimeOffset.UtcNow,
            DurationMilliseconds = 1000,
            InTrash = false,
            OwnerId = ownerId,
            Name = Guid.NewGuid().ToString()
        };
        await _access.Song.SaveSong(song);
        var songId = song.Id!.Value;

        var fileset = new FilesetDefinition { CreatedAt = DateTimeOffset.UtcNow, IsDeleted = false, OwnerId = ownerId };
        await _access.Fileset.SaveFileset(fileset);
        var filesetId = fileset.Id!.Value;

        var trackId = await CreateTrack(songId, filesetId);

        Assert.Equal(0, (await ReadSong(songId)).SnapshotTotalSize ?? 0);
        Assert.Equal(0, (await _access.GetCurrentUsage(ownerId)).TotalDataBytes);

        await AddVersion(filesetId, 1000, ownerId);
        Assert.Equal(1000, (await ReadSong(songId)).SnapshotTotalSize);
        Assert.Equal(1000, (await _access.GetCurrentUsage(ownerId)).TotalDataBytes);

        // A new version supersedes the old one rather than adding to it.
        await AddVersion(filesetId, 4000, ownerId);
        Assert.Equal(4000, (await ReadSong(songId)).SnapshotTotalSize);
        Assert.Equal(4000, (await _access.GetCurrentUsage(ownerId)).TotalDataBytes);

        await _access.Song.DeleteTrack(songId, trackId, ownerId);
        Assert.Equal(0, (await ReadSong(songId)).SnapshotTotalSize);
        Assert.Equal(0, (await _access.GetCurrentUsage(ownerId)).TotalDataBytes);

        await _access.Song.DeleteSong(songId, ownerId);
    }

    private async Task<long> CreateTrack(long songId, long filesetId)
    {
        var track = new TrackDefinition
        {
            SongId = songId,
            FileSetId = filesetId,
            Name = "Audio",
            Type = "Audio",
            Format = "Audio",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await _access.Song.SaveSongTrack(track);
        return track.Id!.Value;
    }

    private async Task AddVersion(long filesetId, long sizeBytes, long ownerId)
    {
        await _access.Fileset.SaveFilesetVersion(new FileVersionDefinition
        {
            FilesetId = filesetId,
            FileProviderId = await FirstProviderId(),
            FileLocation = $"snapshot-test/{Guid.NewGuid()}",
            FileSizeBytes = sizeBytes,
            ContentType = "audio/webm",
            UploadedAt = DateTimeOffset.UtcNow
        }, null, null);
    }

    private async Task<long> FirstProviderId()
    {
        using var connection = new Npgsql.NpgsqlConnection(_dataAccess.ConnectionStrings.BandguyDatabase);
        return await Dapper.SqlMapper.ExecuteScalarAsync<long>(connection, "SELECT id FROM app.file_providers ORDER BY id LIMIT 1;");
    }

    private async Task<SongDefinition> ReadSong(long songId) =>
        (await _access.Song.GetSongs((await _access.Song.GetSong(songId))!.OwnerId, true)).Single(s => s.Id == songId);
}
