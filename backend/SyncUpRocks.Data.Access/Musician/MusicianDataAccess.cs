using System.Data;
using System.Linq;
using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;
using SyncUpRocks.Data.Access.Musician.Interfaces;

namespace SyncUpRocks.Data.Access.Musician;

public class MusicianDataAccess(
    IOptionsMonitor<ConnectionStrings> _connectionMonitor) : IMusicianDataAccess
{
    public IMusicianSetlistAccess Setlist { get; } = new MusicianSetlistAccess(_connectionMonitor);

    public IMusicianSongAccess Song { get; } = new MusicianSongAccess(_connectionMonitor);

    public IMusicianFilesetAccess Fileset { get; } = new MusicianFilesetAccess(_connectionMonitor);

    public async Task<(IDbConnection connection, IDbTransaction transaction)> CreateTransactionConnection()
        => await CreateTransactionConnection(IsolationLevel.RepeatableRead);

    public async Task<(IDbConnection connection, IDbTransaction transaction)> CreateTransactionConnection(IsolationLevel isolationLevel)
    {
        var connection = new NpgsqlConnection(_connectionMonitor.CurrentValue.BandguyDatabase);
        await connection.OpenAsync();
        var transaction = await connection.BeginTransactionAsync(isolationLevel);
        return (connection, transaction);
    }

    public async Task AcquireAccountQuotaLock(long ownerId, IDbConnection connection, IDbTransaction transaction)
    {
        await connection.ExecuteAsync(
            "SELECT pg_advisory_xact_lock(@OwnerId)",
            new { OwnerId = ownerId },
            transaction);
    }

    public async Task<MusicianCurrentUsage> GetCurrentUsage(
        long ownerId,
        IDbConnection? connection = null,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        const string sql = @"
            SELECT
                (SELECT COUNT(*) FROM musician.songs WHERE musician_id = @OwnerId AND in_trash = FALSE) AS Songs,
                (SELECT COUNT(*) FROM musician.setlists WHERE musician_id = @OwnerId) AS Sets,
                0::BIGINT AS Bands,
                COALESCE((
                    -- Only the current version of each active fileset counts. Deleted/trash content and
                    -- older versions are excluded: they are pruned without any retention promise and the
                    -- user has no control over those bytes.
                    SELECT SUM(latest.file_size_bytes)
                    FROM musician.filesets fs
                    INNER JOIN (
                        SELECT DISTINCT ON (fv.fileset_id) fv.fileset_id, fv.file_size_bytes
                        FROM musician.file_versions fv
                        WHERE fv.fileset_id IN (
                            SELECT id FROM musician.filesets
                            WHERE musician_id = @OwnerId AND is_deleted = FALSE
                        )
                        ORDER BY fv.fileset_id, fv.version_number DESC
                    ) latest ON latest.fileset_id = fs.id
                    INNER JOIN (
                        SELECT DISTINCT st.fileset_id
                        FROM musician.songs_tracks st
                        INNER JOIN musician.songs s ON s.id = st.song_id
                        WHERE st.fileset_id IS NOT NULL AND s.in_trash = FALSE
                    ) active_tracks ON active_tracks.fileset_id = fs.id
                    WHERE fs.musician_id = @OwnerId
                        AND fs.is_deleted = FALSE
                        AND latest.file_size_bytes IS NOT NULL
                ), 0)::BIGINT AS TotalDataBytes;
        ";

        var command = new CommandDefinition(
            sql,
            new { OwnerId = ownerId },
            transaction,
            cancellationToken: cancellationToken);

        if (connection is not null)
            return await connection.QuerySingleAsync<MusicianCurrentUsage>(command);

        using var ownedConnection = new NpgsqlConnection(_connectionMonitor.CurrentValue.BandguyDatabase);
        await ownedConnection.OpenAsync(cancellationToken);
        return await ownedConnection.QuerySingleAsync<MusicianCurrentUsage>(command);
    }

    public async Task<MusicianSetlistComplete?> GetSetlistComplete(long setlistId)
    {
        const string sql = @"
            -- 1. The Setlist
            SELECT 
                id AS Id,
                musician_id AS OwnerId,
                name AS Name,
                created_at AS CreatedAt,
                (SELECT COUNT(*) FROM musician.setlist_songs ss WHERE ss.setlist_id = sl.id) AS SongCount
            FROM musician.setlists sl WHERE id = @id;

            -- 2. All Songs in this setlist (via the junction table)
            SELECT 
                s.id AS Id,
                s.musician_id AS OwnerId,
                s.name AS Name,
                s.duration_ms AS DurationMilliseconds,
                s.created_at AS CreatedAt,
                s.in_trash AS InTrash,
                s.configuration AS Configuration, 
                ss.set_order AS SetOrder
            FROM musician.songs s
                JOIN musician.setlist_songs ss ON s.id = ss.song_id
            WHERE ss.setlist_id = @id ORDER BY ss.set_order ASC;

            -- 3. All Tracks for those songs
            SELECT 
                st.id AS Id,
                st.song_id AS SongId,
                st.fileset_id AS FileSetId,
                st.name AS Name,
                st.type AS Type,
                st.format AS Format,
                st.created_at AS CreatedAt,
                st.version_number AS VersionNumber,
                st.configuration AS Configuration
            FROM musician.songs_tracks st
            WHERE st.song_id IN (SELECT song_id FROM musician.setlist_songs WHERE setlist_id = @id);

            -- 4. All Filesets linked to those tracks
            SELECT 
                fs.id AS Id,
                fs.musician_id AS OwnerId,
                fs.created_at AS CreatedAt,
                fs.is_deleted AS IsDeleted
            FROM musician.filesets fs
            WHERE fs.id IN (
                SELECT fileset_id FROM musician.songs_tracks 
                WHERE song_id IN (SELECT song_id FROM musician.setlist_songs WHERE setlist_id = @id)
            );

            -- 5. The specific versions needed (Latest per Fileset) TODO: Is this query right? handle NULL? multiple??
            SELECT DISTINCT ON (fv.fileset_id) 
                fv.id AS Id,
                fv.fileset_id AS FilesetId,
                fv.version_number AS VersionNumber,
                fv.file_provider_id AS FileProviderId,
                fv.file_location AS FileLocation,
                fv.file_size_bytes AS FileSizeBytes,
                fv.content_type AS ContentType,
                fv.checksum_sha256 AS ChecksumSha256,
                fv.uploaded_at AS UploadedAt
            FROM musician.file_versions fv
            WHERE fv.fileset_id IN (
                SELECT fileset_id FROM musician.songs_tracks 
                WHERE song_id IN (SELECT song_id FROM musician.setlist_songs WHERE setlist_id = @id)
            )
            ORDER BY fv.fileset_id, fv.version_number DESC;
            ";

        using var connection = new NpgsqlConnection(_connectionMonitor.CurrentValue.BandguyDatabase);
        await connection.OpenAsync();

        // Add a transaction so our multi query has stable data
        using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        using var multi = await connection.QueryMultipleAsync(sql, new { id = setlistId }, transaction);

        var setlist = await multi.ReadSingleOrDefaultAsync<SetlistDefinition?>();
        if (setlist == null)
            return null;

        return new MusicianSetlistComplete(
            setlist,
            [.. (await multi.ReadAsync<SongDefinition>())],
            [.. (await multi.ReadAsync<TrackDefinition>())],
            [.. (await multi.ReadAsync<FilesetDefinition>())],
            [.. (await multi.ReadAsync<FileVersionDefinition>())]
        );
    }

    public async Task<MusicianSongComplete?> GetSongComplete(long songId)
    {
        const string sql = @"
            SELECT 
                s.id AS Id,
                s.musician_id AS OwnerId,
                s.name AS Name,
                s.duration_ms AS DurationMilliseconds,
                s.created_at AS CreatedAt,
                s.in_trash AS InTrash,
                s.configuration AS Configuration, 
                0 AS SetOrder
            FROM musician.songs s
            WHERE s.id = @Id;

            SELECT 
                st.id AS Id,
                st.song_id AS SongId,
                st.fileset_id AS FileSetId,
                st.name AS Name,
                st.type AS Type,
                st.format AS Format,
                st.created_at AS CreatedAt,
                st.version_number AS VersionNumber,
                st.configuration AS Configuration
            FROM musician.songs_tracks st
            WHERE st.song_id = @Id;

            SELECT 
                fs.id AS Id,
                fs.musician_id AS OwnerId,
                fs.created_at AS CreatedAt,
                fs.is_deleted AS IsDeleted
            FROM musician.filesets fs
            WHERE fs.id IN (
                SELECT fileset_id FROM musician.songs_tracks 
                WHERE song_id IN (SELECT song_id FROM musician.songs_tracks WHERE song_id = @Id)
            );

            SELECT DISTINCT ON (fv.fileset_id) 
                fv.id AS Id,
                fv.fileset_id AS FilesetId,
                fv.version_number AS VersionNumber,
                fv.file_provider_id AS FileProviderId,
                fv.file_location AS FileLocation,
                fv.file_size_bytes AS FileSizeBytes,
                fv.content_type AS ContentType,
                fv.checksum_sha256 AS ChecksumSha256,
                fv.uploaded_at AS UploadedAt
            FROM musician.file_versions fv
            WHERE fv.fileset_id IN (
                SELECT fileset_id FROM musician.songs_tracks 
                WHERE song_id IN (SELECT song_id FROM musician.songs_tracks WHERE song_id = @Id)
            )
            ORDER BY fv.fileset_id, fv.version_number DESC;
            ";

        using var connection = new NpgsqlConnection(_connectionMonitor.CurrentValue.BandguyDatabase);
        await connection.OpenAsync();

        // Add a transaction so our multi query has stable data
        using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        using var multi = await connection.QueryMultipleAsync(sql, new { id = songId }, transaction);

        var song = await multi.ReadSingleOrDefaultAsync<SongDefinition?>();
        if (song == null)
            return null;

        return new MusicianSongComplete(
            song,
            [.. (await multi.ReadAsync<TrackDefinition>())],
            [.. (await multi.ReadAsync<FilesetDefinition>())],
            [.. (await multi.ReadAsync<FileVersionDefinition>())]
        );
    }
}
