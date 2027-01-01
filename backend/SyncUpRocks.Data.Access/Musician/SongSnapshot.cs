using System.Data;
using Dapper;

namespace SyncUpRocks.Data.Access.Musician;

/// <summary>
/// Keeps musician.songs.snapshot_total_size in step with the current version of each active fileset on the
/// song's tracks. Callers that change a track, a fileset or a fileset version must refresh the affected song in
/// the same transaction; quota checks and the song overview read the column instead of recomputing it.
/// </summary>
internal static class SongSnapshot
{
    private const string CurrentSizeSql = @"
        COALESCE((
            SELECT SUM(latest.file_size_bytes)
            FROM musician.songs_tracks st
            INNER JOIN musician.filesets fs ON fs.id = st.fileset_id AND fs.is_deleted = FALSE
            INNER JOIN LATERAL (
                SELECT fv.file_size_bytes
                FROM musician.file_versions fv
                WHERE fv.fileset_id = fs.id
                ORDER BY fv.version_number DESC
                LIMIT 1
            ) latest ON TRUE
            WHERE st.song_id = songs.id
                AND st.fileset_id IS NOT NULL
                AND latest.file_size_bytes IS NOT NULL
        ), 0)";

    private const string RefreshBySongIdSql = @"
        UPDATE musician.songs
        SET snapshot_total_size = " + CurrentSizeSql + @"
        WHERE id = @SongId;";

    private const string RefreshByFilesetIdSql = @"
        UPDATE musician.songs
        SET snapshot_total_size = " + CurrentSizeSql + @"
        WHERE id IN (SELECT song_id FROM musician.songs_tracks WHERE fileset_id = @FilesetId);";

    public static Task RefreshForSongAsync(IDbConnection connection, IDbTransaction? transaction, long songId) =>
        connection.ExecuteAsync(RefreshBySongIdSql, new { SongId = songId }, transaction);

    public static Task RefreshForFilesetAsync(IDbConnection connection, IDbTransaction? transaction, long filesetId) =>
        connection.ExecuteAsync(RefreshByFilesetIdSql, new { FilesetId = filesetId }, transaction);
}
