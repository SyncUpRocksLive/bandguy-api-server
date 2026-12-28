using System.Text;
using SyncUpRocks.Api.Services;
using SyncUpRocks.Types;

namespace SyncUpRocks.Unit.Tests;

public class SongWriteAccessTests
{
    [Fact]
    public void ReplacingUploadedLyricsDoesNotAppendTheOriginal()
    {
        const string uploaded = "[00:00.00]<b>First line</b>\n[00:06.80]Second line";
        var sanitized = LyricSanitizer.Sanitize(uploaded);
        var buffer = new MemoryStream(Encoding.UTF8.GetBytes(uploaded));

        SongWriteAccess.ReplaceWithSanitizedLyric(buffer, sanitized.Text);

        Assert.Equal(Encoding.UTF8.GetBytes(sanitized.Text), buffer.ToArray());
        Assert.DoesNotContain("<b>", Encoding.UTF8.GetString(buffer.ToArray()));
    }

    [Fact]
    public void ReplacingA20LineLyricKeeps20Lines()
    {
        var uploaded = string.Join('\n', Enumerable.Range(1, 20).Select(i => $"[00:{i - 1:00}.00]Test line {i}"));
        var buffer = new MemoryStream(Encoding.UTF8.GetBytes(uploaded));

        SongWriteAccess.ReplaceWithSanitizedLyric(buffer, uploaded);

        Assert.Equal(20, Encoding.UTF8.GetString(buffer.ToArray()).Split('\n').Length);
    }
}
