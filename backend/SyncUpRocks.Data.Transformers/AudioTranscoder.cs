using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SyncUpRocks.Data.Transformers;

/// <summary>Limits for a stored audio track - a song-length backing or click track, not a full album.</summary>
public static class AudioLimits
{
    /// <summary>Hard transport bound - the furthest any request may go before the tier limits are applied.</summary>
    public const long MaxUploadBytes = 30 * 1024 * 1024;

    /// <summary>Global encoded-output ceiling. Tier total-storage limits are enforced separately.</summary>
    public const long MaxStoredBytes = 30 * 1024 * 1024;

    public const int MaxDurationSeconds = 600;
    public const int OpusBitrateKbps = 96;
    public const int MinOpusBitrateKbps = 48;
    public const int MaxOpusBitrateKbps = 160;
    public const string StoredContentType = "audio/webm";
}

/// <summary>
/// Outcome of a transcode. The encoded file lives in a temp directory owned by this result: stream it with
/// <see cref="OpenRead"/> and dispose the result to delete the temp directory. Nothing is held in memory - a
/// track can be tens of megabytes and the API is multi-tenant.
/// </summary>
public sealed class AudioTranscodeResult : IDisposable
{
    private readonly string? workDirectory;

    private AudioTranscodeResult(bool success, string? error, string? filePath, long length, double durationSeconds, string? workDirectory)
    {
        Success = success;
        Error = error;
        FilePath = filePath;
        Length = length;
        DurationSeconds = durationSeconds;
        this.workDirectory = workDirectory;
    }

    public bool Success { get; }

    public string? Error { get; }

    /// <summary>Temp file holding the encoded output. Valid until the result is disposed.</summary>
    public string? FilePath { get; }

    /// <summary>Byte length of the encoded output.</summary>
    public long Length { get; }

    public double DurationSeconds { get; }

    public static AudioTranscodeResult Fail(string error) => new(false, error, null, 0, 0, null);

    public static AudioTranscodeResult Ok(string filePath, long length, double durationSeconds, string workDirectory) =>
        new(true, null, filePath, length, durationSeconds, workDirectory);

    public FileStream OpenRead() => new(
        FilePath ?? throw new InvalidOperationException("This transcode produced no file."),
        FileMode.Open,
        FileAccess.Read,
        FileShare.Read,
        64 * 1024,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    public void Dispose() => DeleteQuietly(workDirectory);

    internal static void DeleteQuietly(string? directory)
    {
        if (directory is null)
            return;

        try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// Validates an uploaded audio file and re-encodes it to Opus/WebM. The re-encode is the scan: it decodes the
/// container and writes a fresh canonical stream, so tags, trailing payloads and anything that is not audio do
/// not survive. Fails closed when ffmpeg cannot run.
/// </summary>
public interface IAudioTranscoder
{
    /// <param name="maxStoredBytes">Encoded output ceiling; the bitrate is lowered to fit when the input is long.</param>
    Task<AudioTranscodeResult> ToOpusWebmAsync(Stream input, int targetBitrateKbps, long maxStoredBytes, CancellationToken token);
}

public sealed class FfmpegAudioTranscoder(
    ILogger<FfmpegAudioTranscoder> logger,
    IConfiguration configuration) : IAudioTranscoder
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan EncodeTimeout = TimeSpan.FromSeconds(60);

    private readonly string _ffmpeg = configuration["Audio:FfmpegPath"] ?? "ffmpeg";
    private readonly string _ffprobe = configuration["Audio:FfprobePath"] ?? "ffprobe";

    public async Task<AudioTranscodeResult> ToOpusWebmAsync(Stream input, int targetBitrateKbps, long maxStoredBytes, CancellationToken token)
    {
        var workDirectory = Path.Combine(Path.GetTempPath(), $"audio-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDirectory);

        var inputPath = Path.Combine(workDirectory, "input");
        var outputPath = Path.Combine(workDirectory, "output.webm");

        try
        {
            await using (var file = File.Create(inputPath))
                await input.CopyToAsync(file, token);

            if (!await HasSupportedMagicAsync(inputPath, token))
                return Fail(workDirectory, "Only mp3, ogg and webm audio files are supported.");

            var probe = await RunAsync(_ffprobe, ["-v", "error", "-show_entries", "stream=codec_type", "-show_entries", "format=duration", "-of", "json", inputPath], ProbeTimeout, token);
            if (probe.ExitCode != 0)
            {
                logger.LogWarning("ffprobe rejected an upload: {StdErr}", Tail(probe.StdErr));
                return Fail(workDirectory, "The file is not readable audio.");
            }

            var (audioStreams, otherStreams, durationSeconds) = ReadProbe(probe.StdOut);
            if (audioStreams == 0)
                return Fail(workDirectory, "The file has no audio stream.");

            if (otherStreams > 0)
                return Fail(workDirectory, "The file contains non-audio streams.");

            if (durationSeconds > AudioLimits.MaxDurationSeconds)
                return Fail(workDirectory, $"Audio is longer than {AudioLimits.MaxDurationSeconds / 60} minutes.");

            var bitrateKbps = SelectBitrateKbps(durationSeconds, targetBitrateKbps, maxStoredBytes);
            var encode = await RunAsync(
                _ffmpeg,
                [
                    "-nostdin", "-y", "-v", "error",
                    "-i", inputPath,
                    "-map", "0:a:0",
                    "-map_metadata", "-1", // drops ID3/Vorbis tags, the usual place a payload hides
                    "-vn", "-sn", "-dn",
                    "-ac", "2",
                    "-c:a", "libopus", "-b:a", $"{bitrateKbps}k",
                    "-f", "webm",
                    outputPath
                ],
                EncodeTimeout,
                token);

            if (encode.ExitCode != 0)
            {
                logger.LogWarning("ffmpeg failed to transcode an upload: {StdErr}", Tail(encode.StdErr));
                return Fail(workDirectory, "The audio could not be converted.");
            }

            var length = new FileInfo(outputPath).Length;
            if (length == 0)
                return Fail(workDirectory, "The converted audio is empty.");

            if (length > maxStoredBytes)
                return Fail(workDirectory, "The converted audio is too large.");

            // The temp directory now belongs to the caller: disposing the result deletes it.
            return AudioTranscodeResult.Ok(outputPath, length, durationSeconds, workDirectory);
        }
        catch (OperationCanceledException)
        {
            AudioTranscodeResult.DeleteQuietly(workDirectory);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Audio validation failed");
            return Fail(workDirectory, "The audio could not be processed.");
        }
    }

    private static AudioTranscodeResult Fail(string workDirectory, string error)
    {
        AudioTranscodeResult.DeleteQuietly(workDirectory);
        return AudioTranscodeResult.Fail(error);
    }

    /// <summary>Uses the tier's target bitrate, lowering it only when the stored ceiling requires it.</summary>
    private static int SelectBitrateKbps(double durationSeconds, int targetBitrateKbps, long maxStoredBytes)
    {
        var target = Math.Clamp(
            targetBitrateKbps,
            AudioLimits.MinOpusBitrateKbps,
            AudioLimits.MaxOpusBitrateKbps);

        if (durationSeconds <= 0 || maxStoredBytes <= 0)
            return target;

        // ~8% margin for container overhead, so the result lands under the cap rather than just over it.
        var fittingKbps = (int)(maxStoredBytes * 8.0 / durationSeconds / 1000.0 * 0.92);

        return Math.Clamp(
            Math.Min(target, fittingKbps),
            AudioLimits.MinOpusBitrateKbps,
            target);
    }

    private static async Task<bool> HasSupportedMagicAsync(string path, CancellationToken token)
    {
        var header = new byte[12];
        await using (var stream = File.OpenRead(path))
        {
            var read = await stream.ReadAsync(header, token);
            if (read < 4)
                return false;
        }

        var isOgg = header[0] == 'O' && header[1] == 'g' && header[2] == 'g' && header[3] == 'S';
        var isId3 = header[0] == 'I' && header[1] == 'D' && header[2] == '3';
        var isMp3Frame = header[0] == 0xFF && (header[1] & 0xE0) == 0xE0;
        // EBML header: WebM/Matroska, i.e. an already transcoded file being re-uploaded.
        var isWebm = header[0] == 0x1A && header[1] == 0x45 && header[2] == 0xDF && header[3] == 0xA3;

        return isOgg || isId3 || isMp3Frame || isWebm;
    }

    private static (int AudioStreams, int OtherStreams, double DurationSeconds) ReadProbe(string json)
    {
        using var document = JsonDocument.Parse(json);

        var audio = 0;
        var other = 0;

        if (document.RootElement.TryGetProperty("streams", out var streams))
        {
            foreach (var stream in streams.EnumerateArray())
            {
                var codecType = stream.TryGetProperty("codec_type", out var type) ? type.GetString() : null;
                if (string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase))
                    audio++;
                else
                    other++;
            }
        }

        var duration = 0d;
        if (document.RootElement.TryGetProperty("format", out var format)
            && format.TryGetProperty("duration", out var durationElement))
        {
            double.TryParse(durationElement.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out duration);
        }

        return (audio, other, duration);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
        string fileName,
        string[] arguments,
        TimeSpan timeout,
        CancellationToken token)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Unable to start {fileName}");

        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutSource.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (token.IsCancellationRequested)
                throw;

            return (-1, "", $"timed out after {timeout.TotalSeconds:0}s");
        }

        return (process.ExitCode, await stdout, await stderr);
    }

    private static string Tail(string value) => value.Length <= 500 ? value.Trim() : value[^500..].Trim();
}
