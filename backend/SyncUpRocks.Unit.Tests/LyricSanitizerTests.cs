using System.Text;
using SyncUpRocks.Types;

namespace SyncUpRocks.Unit.Tests;

public class LyricSanitizerTests
{
    [Fact]
    public void KeepsLettersInAnyLanguageNumbersAndSpaces()
    {
        const string input = "Ångström 42 naïve 日本語 12 Ελληνικά";

        var result = LyricSanitizer.Sanitize(input);

        Assert.Equal(input, result.Text);
        Assert.Equal(0, result.StrippedCharacters);
        Assert.False(result.Changed);
    }

    [Fact]
    public void NormalisesTabsAndNonBreakingSpacesToASingleSpace()
    {
        var result = LyricSanitizer.Sanitize("[00:07.75]Hello\tworld\u00a0again");

        Assert.Equal("[00:07.75]Hello world again", result.Text);
        Assert.Equal(2, result.StrippedCharacters);
        Assert.True(result.Changed);
    }

    [Fact]
    public void StripsCharactersThatCannotAppearInASong()
    {
        var result = LyricSanitizer.Sanitize("[00:07.75]<b>Rock</b> | \"loud\" \\ % ` ;");

        // Quotes are allowed now, so they survive; < > | \ % ` ; are still stripped.
        Assert.Equal("[00:07.75]bRockb  \"loud\"", result.Text);
        Assert.True(result.StrippedCharacters > 0);
        Assert.DoesNotContain('<', result.Text);
        Assert.DoesNotContain('>', result.Text);
        Assert.DoesNotContain('/', result.Text);
        Assert.DoesNotContain('|', result.Text);
        Assert.DoesNotContain(';', result.Text);
    }

    [Fact]
    public void KeepsQuotesAndAsterisks()
    {
        const string input = "[00:00.00]She said \"hello\" *2* and it's fine";

        var result = LyricSanitizer.Sanitize(input);

        Assert.Equal(input, result.Text);
        Assert.Equal(0, result.StrippedCharacters);
        Assert.False(result.Changed);
    }

    [Fact]
    public void KeepsTheDocumentedPunctuationSet()
    {
        const string input = "[00:00.00]Oh! (yes) - it's @ #1 + more? & 2.5, x:y ~ tilde \"quoted\" *2*";

        var result = LyricSanitizer.Sanitize(input);

        Assert.Equal(input, result.Text);
        Assert.Equal(0, result.StrippedCharacters);
    }

    [Theory]
    [InlineData("[00:01.00]<script>alert(\"pwned\")</script>")]
    [InlineData("[00:01.00]<img src=x onerror=alert(1)>")]
    [InlineData("[00:01.00]javascript:alert(1)")]
    public void ScriptPayloadsAreStripped(string payload)
    {
        var once = LyricSanitizer.Sanitize(payload);
        var twice = LyricSanitizer.Sanitize(once.Text);

        // Quotes are allowed characters now (they are inert text); the payload itself
        // must still lose every character that could form a tag or a URL.
        Assert.DoesNotContain('<', once.Text);
        Assert.DoesNotContain('>', once.Text);
        Assert.DoesNotContain('=', once.Text);
        Assert.DoesNotContain('/', once.Text);
        Assert.DoesNotContain(';', once.Text);
        Assert.Equal(once.Text, twice.Text);
        Assert.Equal(0, twice.StrippedCharacters);
    }

    [Fact]
    public void PreservesLrcLineTimesWordTimesAndChordTokens()
    {
        const string input = "[00:07.75][00:09.15]<00:10.51>{00:12.44,A#dim}{00:13.63,C/G} Hello";

        var result = LyricSanitizer.Sanitize(input);

        Assert.Equal(input, result.Text);
        Assert.Equal(0, result.StrippedCharacters);
    }

    [Fact]
    public void KeepsLrcMetadataBlocks()
    {
        const string input = "[ar:Some Artist]\n[ti:Song Title]\n[offset:+500]\n[00:00.00]First line";

        var result = LyricSanitizer.Sanitize(input);

        Assert.Equal(input, result.Text);
        Assert.Equal(0, result.StrippedCharacters);
    }

    [Fact]
    public void TrimsLinesAndRemovesEmptyLines()
    {
        var result = LyricSanitizer.Sanitize("[00:00.00]First line\n   \n\t\n[00:05.00]Second line   ");

        Assert.Equal("[00:00.00]First line\n[00:05.00]Second line", result.Text);
        Assert.True(result.Changed);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("   ", 0)]
    [InlineData(" \t \n\r\n", 1)] // the single tab is normalised, everything else is blank
    public void HandlesEmptyInput(string input, int expectedStripped)
    {
        var result = LyricSanitizer.Sanitize(input);

        Assert.Equal(string.Empty, result.Text);
        Assert.Equal(expectedStripped, result.StrippedCharacters);
    }

    [Fact]
    public void NullInputIsTreatedAsEmpty()
    {
        var result = LyricSanitizer.Sanitize(null);

        Assert.Equal(string.Empty, result.Text);
        Assert.False(result.Changed);
    }

    [Fact]
    public void CrlfLineEndingsAreNotReportedAsAChange()
    {
        var result = LyricSanitizer.Sanitize("[00:00.00]One\r\n[00:05.00]Two");

        Assert.Equal("[00:00.00]One\n[00:05.00]Two", result.Text);
        Assert.Equal(0, result.StrippedCharacters);
        Assert.False(result.Changed);
    }

    [Fact]
    public void StripsCarriageReturnsLeavingOnlyLineFeeds()
    {
        var result = LyricSanitizer.Sanitize("[00:00.00]One\r\n[00:05.00]Two\r[00:09.00]Three");

        Assert.Equal("[00:00.00]One\n[00:05.00]Two[00:09.00]Three", result.Text);
        Assert.DoesNotContain('\r', result.Text);
        Assert.Contains('\n', result.Text);
        Assert.Equal(0, result.StrippedCharacters);
        Assert.False(result.Changed);
    }

    [Fact]
    public void SanitizingIsIdempotent()
    {
        const string dirty = "[00:01.00]<b>Hello</b>\tworld & \"friends\"\n\n[00:05.00]Bye!";

        var once = LyricSanitizer.Sanitize(dirty);
        var twice = LyricSanitizer.Sanitize(once.Text);

        Assert.Equal(once.Text, twice.Text);
        Assert.Equal(0, twice.StrippedCharacters);
        Assert.False(twice.Changed);
    }

    [Fact]
    public void ValidateAcceptsCleanContent()
    {
        var clean = LyricSanitizer.Sanitize("[00:00.00]First line\n[00:05.00]Second line").Text;

        Assert.True(LyricSanitizer.TryValidate(clean, out var error));
        Assert.Equal(string.Empty, error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void ValidateRejectsEmptyContent(string? content)
    {
        Assert.False(LyricSanitizer.TryValidate(content, out var error));
        Assert.Contains("empty", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateRejectsTooManyLines()
    {
        var content = string.Join('\n', Enumerable.Repeat("[00:00.00]Line", LyricSanitizer.MaxLines + 1));

        Assert.False(LyricSanitizer.TryValidate(content, out var error));
        Assert.Contains("too many lines", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateRejectsOverlongLines()
    {
        var content = "[00:00.00]" + new string('a', LyricSanitizer.MaxLineLength);

        Assert.False(LyricSanitizer.TryValidate(content, out var error));
        Assert.Contains("line is too long", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateRejectsOversizedContent()
    {
        var content = string.Join('\n', Enumerable.Repeat(new string('a', LyricSanitizer.MaxLineLength), 40));

        Assert.False(LyricSanitizer.TryValidate(content, out var error));
        Assert.Contains("too long", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DecodesPlainUtf8()
    {
        var bytes = Encoding.UTF8.GetBytes("[00:00.00]Ångström naïve 日本語");

        Assert.True(LyricSanitizer.TryDecodeUtf8(bytes, out var text, out var error));
        Assert.Equal("[00:00.00]Ångström naïve 日本語", text);
        Assert.Equal(string.Empty, error);
    }

    [Fact]
    public void ByteOrderMarkIsJustAnUnsupportedCharacter()
    {
        // No BOM handling by design: files are assumed to be UTF-8, so the BOM decodes to
        // U+FEFF and is stripped like any other character that is not allowed in a lyric.
        // The upload endpoint then rejects the file on StrippedCharacters.
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("[00:00.00]Hello")).ToArray();

        Assert.True(LyricSanitizer.TryDecodeUtf8(bytes, out var text, out _));
        Assert.StartsWith("\uFEFF", text);

        var sanitized = LyricSanitizer.Sanitize(text);
        Assert.Equal("[00:00.00]Hello", sanitized.Text);
        Assert.Equal(1, sanitized.StrippedCharacters);
    }

    [Fact]
    public void RejectsInvalidUtf8InsteadOfReplacementCharacters()
    {
        var bytes = new byte[] { 0x5B, 0x30, 0x30, 0xFF, 0x3A, 0x30, 0x30, 0x5D };

        Assert.False(LyricSanitizer.TryDecodeUtf8(bytes, out _, out var error));
        Assert.Equal("Lyric file is not valid UTF-8 text.", error);
    }

    [Fact]
    public void KeepsAngleBracketChordTokens()
    {
        // A real library line: the chord is attached with <time,chord>, which used to
        // look like two unsupported characters and got the file rejected.
        const string input = "[01:25.66](Hey) and <01:28.60,Am>(ho) and {01:29.90,G}Bowery";

        var result = LyricSanitizer.Sanitize(input);

        Assert.Equal(input, result.Text);
        Assert.Equal(0, result.StrippedCharacters);
    }

    [Fact]
    public void KeepsFractionlessAndColonSeparatedLineTimes()
    {
        const string input = "[00:07]First\n[01:02:75]Second";

        var result = LyricSanitizer.Sanitize(input);

        Assert.Equal(input, result.Text);
        Assert.Equal(0, result.StrippedCharacters);
    }

    [Fact]
    public void KeepsChordsOutsideTheSimpleCharacterSet()
    {
        const string input = "{00:12.44,C(add9)} {00:13.00,D/F#} {00:14.00,G7sus4} {00:15.00,D°} {00:16.00,Bb7}";

        var result = LyricSanitizer.Sanitize(input);

        Assert.Equal(input, result.Text);
        Assert.Equal(0, result.StrippedCharacters);
    }

    [Fact]
    public void StillStripsThingsThatOnlyLookLikeTimestamps()
    {
        const string input = "[00:00.00]<script>alert(1)</script>";

        var result = LyricSanitizer.Sanitize(input);

        Assert.DoesNotContain('<', result.Text);
        Assert.DoesNotContain('>', result.Text);
        Assert.DoesNotContain(';', result.Text);
        Assert.Equal(5, result.StrippedCharacters);
    }

    [Fact]
    public void LimitsMatchTheFrontend()
    {
        // Mirrors LYRIC_LIMITS in
        // bandguy-frontend-web/packages/shared/src/parsers/lyrics/LyricSanitizer.ts.
        // If one side moves, the other must move with it.
        Assert.Equal(10_000, LyricSanitizer.MaxCharacters);
        Assert.Equal(15_000, LyricSanitizer.MaxBytes);
        Assert.Equal(200, LyricSanitizer.MaxLines);
        Assert.Equal(500, LyricSanitizer.MaxLineLength);
    }

    [Fact]
    public void ValidateRejectsTooManyCharacters()
    {
        // 19 lines of 499 + one of 500 = exactly the character budget, and every line is
        // inside the per-line limit so only the total can trip the check.
        var atLimit = string.Join('\n', Enumerable.Repeat(new string('a', 499), 19).Append(new string('a', 500)));
        var overLimit = atLimit + "a";
        Assert.Equal(LyricSanitizer.MaxCharacters, atLimit.Length);

        Assert.True(LyricSanitizer.TryValidate(atLimit, out _));
        Assert.False(LyricSanitizer.TryValidate(overLimit, out var error));
        Assert.Equal("Lyric content is too long (max 10,000 characters).", error);
    }

    [Fact]
    public void ValidateRejectsTooManyUtf8Bytes()
    {
        // 6,000 CJK characters is under the character limit but 18,000 bytes, so the
        // transport cap has to be measured separately - that is what the API receives.
        var content = new string('日', 6_000);

        Assert.True(content.Length < LyricSanitizer.MaxCharacters);
        Assert.True(Encoding.UTF8.GetByteCount(content) > LyricSanitizer.MaxBytes);
        Assert.False(LyricSanitizer.TryValidate(content, out var error));
        Assert.Equal("Lyric content is too large (max 15,000 bytes).", error);
    }

    [Fact]
    public void ValidateMeasuresTheSanitizedTextNotTheRawInput()
    {
        // 250 lines, but 60 of them are blank and the sanitizer drops them: the stored
        // text is 190 lines and has to pass. Validating the raw input rejected this.
        var raw = string.Join('\n', Enumerable.Range(0, 250).Select(i => i % 4 == 0 ? "   " : "[00:00.00]Line"));

        Assert.True(raw.Split('\n').Length > LyricSanitizer.MaxLines);

        var sanitized = LyricSanitizer.Sanitize(raw);
        Assert.Equal(187, sanitized.Text.Split('\n').Length);
        Assert.True(LyricSanitizer.TryValidate(sanitized.Text, out var error));
        Assert.Equal(string.Empty, error);
    }

}
