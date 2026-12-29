using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SyncUpRocks.Api.Services;
using SyncUpRocks.Data.Transformers;

namespace SyncUpRocks.Unit.Tests;

/// <summary>
/// Exercises the real ffmpeg pipeline. Test fixtures are generated on the fly (a sine tone), so no audio file is
/// checked in and no lyric/copyrighted content is involved.
/// </summary>
public class AudioTranscoderTests
{
    private static readonly Lazy<bool> FfmpegAvailable = new(() =>
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("ffmpeg")
            {
                ArgumentList = { "-version" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });

            return process is not null && process.WaitForExit(5000) && process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    });

    [Fact]
    public async Task Rejects_non_audio_bytes()
    {
        var transcoder = CreateTranscoder();

        await using var input = new MemoryStream("<html><script>alert(1)</script></html>"u8.ToArray());
        var result = await transcoder.ToOpusWebmAsync(input, TargetKbps, StoredBytes, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("mp3, ogg and webm", result.Error);
    }

    [Fact]
    public async Task Rejects_a_fake_header_with_body_that_is_not_audio()
    {
        var transcoder = CreateTranscoder();

        // OggS magic, then garbage: passes the cheap header check and has to be rejected by ffprobe.
        var bytes = "OggS"u8.ToArray().Concat(new byte[256]).ToArray();
        await using var input = new MemoryStream(bytes);
        var result = await transcoder.ToOpusWebmAsync(input, TargetKbps, StoredBytes, CancellationToken.None);

        Assert.False(result.Success);
    }

    [Fact]
    public async Task Converts_mp3_to_opus_webm()
    {
        if (!FfmpegAvailable.Value)
            return; // dev machines and the API image have ffmpeg; a bare CI image does not.

        var source = await GenerateAudio("mp3", "libmp3lame", ".mp3");
        try
        {
            var transcoder = CreateTranscoder();
            await using var input = File.OpenRead(source);
            using var result = await transcoder.ToOpusWebmAsync(input, TargetKbps, StoredBytes, CancellationToken.None);

            Assert.True(result.Success, result.Error);
            Assert.True(result.Length > 0);
            Assert.True(result.Length <= AudioLimits.MaxUploadBytes);

            // EBML header: whatever goes in, WebM comes out.
            var header = ReadHeader(result, 4);
            Assert.Equal(0x1A, header[0]);
            Assert.Equal(0x45, header[1]);
            Assert.Equal(0xDF, header[2]);
            Assert.Equal(0xA3, header[3]);
            Assert.InRange(result.DurationSeconds, 0.5, 2.0);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    public async Task Converts_webm_to_opus_webm()
    {
        if (!FfmpegAvailable.Value)
            return;

        // Re-uploading a previously stored file must work: same container, already Opus.
        var source = await GenerateAudio("webm", "libopus", ".webm");
        try
        {
            var transcoder = CreateTranscoder();
            await using var input = File.OpenRead(source);
            using var result = await transcoder.ToOpusWebmAsync(input, TargetKbps, StoredBytes, CancellationToken.None);

            Assert.True(result.Success, result.Error);
            Assert.Equal(0x1A, ReadHeader(result, 1)[0]);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    public async Task Converts_ogg_to_opus_webm()
    {
        if (!FfmpegAvailable.Value)
            return;

        var source = await GenerateAudio("ogg", "libvorbis", ".ogg");
        try
        {
            var transcoder = CreateTranscoder();
            await using var input = File.OpenRead(source);
            var result = await transcoder.ToOpusWebmAsync(input, TargetKbps, StoredBytes, CancellationToken.None);

            Assert.True(result.Success, result.Error);
            Assert.True(result.Length > 0);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    public async Task Rejects_audio_longer_than_the_limit()
    {
        if (!FfmpegAvailable.Value)
            return;

        var source = await GenerateSilence(TimeSpan.FromSeconds(AudioLimits.MaxDurationSeconds + 5));
        try
        {
            var transcoder = CreateTranscoder();
            await using var input = File.OpenRead(source);
            var result = await transcoder.ToOpusWebmAsync(input, TargetKbps, StoredBytes, CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("longer than", result.Error);
        }
        finally
        {
            File.Delete(source);
        }
    }

    private const int TargetKbps = AudioLimits.OpusBitrateKbps;
    private const long StoredBytes = 30 * 1024 * 1024;

    /// <summary>
    /// Optional sanity check against a real, locally owned recording: set AUDIO_SAMPLE to its path. Nothing is
    /// copied into the repo.
    /// </summary>
    [Fact]
    public async Task Converts_a_real_recording_when_a_sample_is_provided()
    {
        var path = Environment.GetEnvironmentVariable("AUDIO_SAMPLE");
        if (!FfmpegAvailable.Value || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        var transcoder = CreateTranscoder();
        await using var input = File.OpenRead(path);
        using var result = await transcoder.ToOpusWebmAsync(input, TargetKbps, StoredBytes, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Length <= StoredBytes);
        Assert.InRange(result.DurationSeconds, 1, AudioLimits.MaxDurationSeconds);
    }

    [Fact]
    public async Task Lowers_the_bitrate_to_fit_the_stored_cap()
    {
        if (!FfmpegAvailable.Value)
            return;

        var source = await GenerateSilence(TimeSpan.FromSeconds(120));
        try
        {
            var transcoder = CreateTranscoder();
            await using var input = File.OpenRead(source);
            using var result = await transcoder.ToOpusWebmAsync(input, TargetKbps, 512 * 1024, CancellationToken.None);

            Assert.True(result.Success, result.Error);
            Assert.True(result.Length <= 512 * 1024, $"encoded {result.Length} bytes");
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    public async Task Disposing_the_result_deletes_the_temp_file()
    {
        if (!FfmpegAvailable.Value)
            return;

        var source = await GenerateAudio("mp3", "libmp3lame", ".mp3");
        try
        {
            var transcoder = CreateTranscoder();
            await using var input = File.OpenRead(source);
            var result = await transcoder.ToOpusWebmAsync(input, TargetKbps, StoredBytes, CancellationToken.None);

            Assert.True(result.Success, result.Error);

            var path = result.FilePath!;
            Assert.True(File.Exists(path));

            result.Dispose();

            Assert.False(File.Exists(path));
            Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
        }
        finally
        {
            File.Delete(source);
        }
    }

    private static byte[] ReadHeader(AudioTranscodeResult result, int count)
    {
        using var stream = result.OpenRead();
        var buffer = new byte[count];
        var read = 0;

        while (read < count)
        {
            var chunk = stream.Read(buffer, read, count - read);
            if (chunk == 0) break;
            read += chunk;
        }

        return buffer[..read];
    }

    private static FfmpegAudioTranscoder CreateTranscoder()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        return new FfmpegAudioTranscoder(NullLogger<FfmpegAudioTranscoder>.Instance, configuration);
    }

    private static Task<string> GenerateAudio(string format, string codec, string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"audio-test-{Guid.NewGuid():N}{extension}");
        return RunFfmpeg(
        [
            "-nostdin", "-y", "-v", "error",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=1",
            "-c:a", codec,
            "-f", format,
            path
        ], path);
    }

    private static Task<string> GenerateSilence(TimeSpan duration)
    {
        var path = Path.Combine(Path.GetTempPath(), $"audio-test-{Guid.NewGuid():N}.ogg");
        return RunFfmpeg(
        [
            "-nostdin", "-y", "-v", "error",
            "-f", "lavfi", "-i", "anullsrc=r=8000:cl=mono",
            "-t", duration.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-c:a", "libvorbis",
            "-f", "ogg",
            path
        ], path);
    }

    private static async Task<string> RunFfmpeg(string[] arguments, string expectedPath)
    {
        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)!;
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        Assert.True(process.ExitCode == 0, stderr);
        Assert.True(File.Exists(expectedPath), stderr);

        return expectedPath;
    }
}
