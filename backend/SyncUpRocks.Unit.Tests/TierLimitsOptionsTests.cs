using SyncUpRocks.Data.Access.Quotas;

namespace SyncUpRocks.Unit.Tests;

public class TierLimitsOptionsTests
{
    private static TierQuotaOptions CreateOptions() => new()
    {
        Setlists = 5,
        Songs = 15,
        ActiveJamSessions = 1,
        ClientsPerJam = 5
    };

    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public void SetlistLimitAllowsOnlyCreationBelowCap(int currentCount, bool expected)
    {
        Assert.Equal(expected, CreateOptions().CanCreateSetlist(currentCount));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void BandLimitAllowsOnlyCreationBelowCap(int currentCount, bool expected)
    {
        var options = CreateOptions();
        options.Bands = 1;

        Assert.Equal(expected, options.CanCreateBand(currentCount));
    }

    [Fact]
    public void ZeroBandLimitBlocksCreationButStaysComplete()
    {
        var options = CreateOptions();
        options.Bands = 0;

        Assert.False(options.CanCreateBand(0));
        Assert.True(TierQuotaOptions.IsComplete(CreateLimits().Musician["Basic"]));
    }

    [Theory]
    [InlineData(14, 1, true)]
    [InlineData(15, 1, false)]
    [InlineData(14, 2, false)]
    public void SongLimitAccountsForAllSongsBeingCreated(int currentCount, int additionalCount, bool expected)
    {
        Assert.Equal(expected, CreateOptions().CanCreateSongs(currentCount, additionalCount));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void ActiveJamLimitAllowsOnlyOneSession(int currentCount, bool expected)
    {
        Assert.Equal(expected, CreateOptions().CanCreateJamSession(currentCount));
    }

    private static TierLimitsOptions CreateLimits() => new()
    {
        Musician = new()
        {
            ["Basic"] = new TierQuotaOptions { Setlists = 5, Songs = 15, Bands = 0, ActiveJamSessions = 1, ClientsPerJam = 5, AudioTracksPerSong = 1, AudioUploadMegabytes = 25, AudioBitrateKbps = 64, StorageMegabytes = 30 },
            ["Silver"] = new TierQuotaOptions { Setlists = 25, Songs = 100, Bands = 1, ActiveJamSessions = 2, ClientsPerJam = 8, AudioTracksPerSong = 3, AudioUploadMegabytes = 30, AudioBitrateKbps = 96, StorageMegabytes = 250 }
        }
    };

    [Theory]
    [InlineData("Basic", 15)]
    [InlineData("basic", 15)]
    [InlineData("Silver", 100)]
    public void FindMatchesTheTierNameIgnoringCase(string tierName, int expectedSongs)
    {
        var limits = CreateLimits().Find(QuotaSubjectKind.Musician, tierName);

        Assert.NotNull(limits);
        Assert.Equal(expectedSongs, limits.Songs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Unobtainium")]
    public void FindReturnsNullWhenNoLimitIsConfigured(string? tierName)
    {
        Assert.Null(CreateLimits().Find(QuotaSubjectKind.Musician, tierName));
    }

    [Fact]
    public void MusicianTiersAreNeverUsedForBands()
    {
        var limits = CreateLimits();

        Assert.NotNull(limits.Find(QuotaSubjectKind.Musician, "Silver"));
        Assert.Null(limits.Find(QuotaSubjectKind.Band, "Silver"));
    }

    [Fact]
    public void IsCompleteRequiresEveryPositiveLimit()
    {
        Assert.True(TierQuotaOptions.IsComplete(CreateLimits().Musician["Silver"]));

        var partial = CreateLimits().Musician["Silver"];
        partial.AudioUploadMegabytes = 0;

        Assert.False(TierQuotaOptions.IsComplete(partial));
        Assert.False(TierQuotaOptions.IsComplete(null));
    }

    [Theory]
    [InlineData(0, 30 * 1024 * 1024, true)]
    [InlineData(29 * 1024 * 1024, 1 * 1024 * 1024, true)]
    [InlineData(29 * 1024 * 1024 + 1, 1 * 1024 * 1024, false)]
    [InlineData(0, 30 * 1024 * 1024 + 1, false)]
    public void StorageLimitAccountsForCurrentAndAdditionalBytes(long currentBytes, long additionalBytes, bool expected)
    {
        Assert.Equal(expected, CreateLimits().Musician["Basic"].CanStore(currentBytes, additionalBytes));
    }
}
