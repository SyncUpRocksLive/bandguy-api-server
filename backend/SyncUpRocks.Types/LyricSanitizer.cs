using System.Text;
using System.Text.RegularExpressions;

namespace SyncUpRocks.Types;

/// <summary>
/// Result of sanitising lyric content.
/// </summary>
/// <param name="Text">Clean lyric text. May be empty when the input was empty or all garbage.</param>
/// <param name="StrippedCharacters">
/// Number of unsupported characters that were stripped, plus tabs / non-breaking spaces normalised to a space.
/// Whitespace tidy-up (blank lines, trailing spaces) is not counted here - only genuinely invalid content.
/// </param>
/// <param name="Changed">True when the clean text differs from the input (line endings excluded).</param>
public readonly record struct LyricSanitizeResult(string Text, int StrippedCharacters, bool Changed);

/// <summary>
/// Lyric (LRC) sanitizer - server side double check of the frontend implementation.
/// Mirrors bandguy-frontend-web/packages/shared/src/parsers/lyrics/LyricSanitizer.ts.
///
/// Allowed outside of LRC syntax tokens: letters (any language), numbers, spaces,
/// the LRC characters []{ },:. and the punctuation ! ? @ # ( ) - + &amp; ' ~ " *
/// Everything else is stripped, so script injection is impossible by construction.
///
/// LRC syntax tokens are preserved verbatim. Anything that merely looks like an angle
/// bracket (for example a script tag) is not a timestamp, so it is stripped:
///   line times:   [00:07.75]  [00:07]  [00:07:75]
///   word times:   &lt;00:09.15&gt;  {00:09.15}
///   chords:       {00:12.44,C}  &lt;01:28.60,Am&gt;  {00:12.44,C(add9)}
/// The token pattern mirrors bandguy-frontend-web/packages/shared/src/parsers/lyrics/LrcGrammar.ts.
/// A token the frontend parser understands must never be reported as unsupported content.
///
/// Deliberate asymmetry: the LRC *grammar* (structure, ordering, repeated timestamps) is
/// validated on the client only, because the parser lives in TypeScript
/// (LrcGrammar.ts / validateLyrics). This side guarantees what matters for storage - no
/// script payload, no invalid bytes, and the same size limits - and never rejects
/// a file the client accepted for a structural reason it cannot reproduce.
///
/// Files are assumed to be UTF-8. There is deliberately no byte order mark handling and no
/// encoding detection: a UTF-8 BOM decodes to U+FEFF, which is not an allowed lyric
/// character, so it is stripped like any other junk and the caller rejects the upload on
/// StrippedCharacters. UTF-16 content decodes to NUL-riddled text and is stripped the same
/// way. One rule, no guessing.
///
/// Carriage returns are stripped as well: \n is the only line break, so CRLF (Windows)
/// and lone CR endings both end up without a \r. Line-ending normalisation is never
/// reported as dropped content.
/// </summary>
public static partial class LyricSanitizer
{
    private const string AllowedLrcCharacters = "[]{},:.";
    private const string AllowedPunctuation = "!.?@#()-+&'~\"*";

    /// <summary>
    /// Structural limits for stored lyric text. Mirrors
    /// bandguy-frontend-web/packages/shared/src/parsers/lyrics/LyricSanitizer.ts
    /// (<c>LYRIC_LIMITS</c>): same numbers, same messages, same order of checks. If you
    /// change a value here, change it there and update both test suites. The server is
    /// the second opinion, not a different rulebook.
    /// </summary>
    public const int MaxLines = 200;

    /// <summary>Maximum length of a single lyric line.</summary>
    public const int MaxLineLength = 500;

    /// <summary>Maximum characters in the stored lyric text.</summary>
    public const int MaxCharacters = 10_000;

    /// <summary>
    /// Maximum UTF-8 size of the stored lyric text. This is also the upload transport cap
    /// (<c>DeprecatedController</c> rejects a larger file with 413), so a character count
    /// alone would let a multi-byte lyric pass the editor and fail the upload.
    /// </summary>
    public const int MaxBytes = 15_000;

    [GeneratedRegex(@"\[\d{1,3}:\d{2}(?:[.:]\d{1,3})?\]|<\d{1,3}:\d{2}(?:[.:]\d{1,3})?(?:,[A-Za-z0-9#/+()°\-]+)?>|\{\d{1,3}:\d{2}(?:[.:]\d{1,3})?(?:,[A-Za-z0-9#/+()°\-]+)?\}")]
    private static partial Regex LrcToken();

    /// <summary>Never writes a byte order mark, and invalid byte sequences throw instead of becoming U+FFFD.</summary>
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Encodes lyric text as strict UTF-8 without a byte order mark, for storage.</summary>
    public static byte[] EncodeUtf8(string text) => StrictUtf8.GetBytes(text);

    /// <summary>
    /// Decodes lyric content as strict UTF-8. Invalid byte sequences are reported instead of
    /// being turned into replacement characters; there is no encoding detection, so a byte
    /// order mark is simply decoded as U+FEFF and handled by <see cref="Sanitize"/>.
    /// </summary>
    public static bool TryDecodeUtf8(ReadOnlySpan<byte> bytes, out string text, out string error)
    {
        text = string.Empty;
        error = string.Empty;

        try
        {
            text = StrictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            error = "Lyric file is not valid UTF-8 text.";
            return false;
        }
    }

    public static LyricSanitizeResult Sanitize(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return new LyricSanitizeResult(string.Empty, 0, false);
        }

        var normalized = input.Replace("\r", string.Empty);
        var stripped = 0;
        var builder = new StringBuilder(normalized.Length);
        var position = 0;

        // Keep recognised LRC tokens verbatim, sanitise everything around them.
        foreach (Match match in LrcToken().Matches(normalized))
        {
            AppendSanitized(builder, normalized[position..match.Index], ref stripped);
            builder.Append(match.Value);
            position = match.Index + match.Length;
        }

        AppendSanitized(builder, normalized[position..], ref stripped);

        // Trim each line and drop empty ones.
        var text = string.Join('\n', builder
            .ToString()
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0));

        return new LyricSanitizeResult(text, stripped, !string.Equals(text, normalized, StringComparison.Ordinal));
    }

    /// <summary>
    /// Structural limits for lyric content: non-empty, bounded characters, UTF-8 bytes, lines
    /// and line length.
    ///
    /// Pass the <b>sanitized</b> text (<see cref="Sanitize"/> result): the sanitizer trims lines
    /// and drops blank ones, so validating the raw input would count lines that are never
    /// stored and reject content the editor accepts.
    /// </summary>
    public static bool TryValidate(string? text, out string error)
    {
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Lyric content cannot be empty.";
            return false;
        }

        if (text.Length > MaxCharacters)
        {
            error = $"Lyric content is too long (max {MaxCharacters:N0} characters).";
            return false;
        }

        if (Encoding.UTF8.GetByteCount(text) > MaxBytes)
        {
            error = $"Lyric content is too large (max {MaxBytes:N0} bytes).";
            return false;
        }

        var lines = text.Split('\n');
        if (lines.Length > MaxLines)
        {
            error = $"Lyric content has too many lines (max {MaxLines}).";
            return false;
        }

        foreach (var line in lines)
        {
            if (line.Length > MaxLineLength)
            {
                error = $"A lyric line is too long (max {MaxLineLength} characters).";
                return false;
            }
        }

        return true;
    }

    public static bool IsAllowed(Rune rune)
    {
        if (rune.Value == ' ')
        {
            return true;
        }

        if (Rune.IsLetter(rune) || Rune.IsNumber(rune))
        {
            return true;
        }

        return rune.IsBmp
            && (AllowedLrcCharacters.Contains((char)rune.Value) || AllowedPunctuation.Contains((char)rune.Value));
    }

    private static void AppendSanitized(StringBuilder builder, string text, ref int stripped)
    {
        if (text.Length == 0)
        {
            return;
        }

        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value == '\n')
            {
                builder.Append('\n');
                continue;
            }

            if (rune.Value == '\t' || rune.Value == 0x00A0)
            {
                builder.Append(' ');
                stripped++;
                continue;
            }

            if (IsAllowed(rune))
            {
                builder.Append(rune.ToString());
                continue;
            }

            stripped++;
        }
    }
}
