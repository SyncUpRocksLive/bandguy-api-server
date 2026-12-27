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
            ["Basic"] = new TierQuotaOptions { Setlists = 5, Songs = 15, ActiveJamSessions = 1, ClientsPerJam = 5, AudioTracksPerSong = 1, AudioUploadMegabytes = 25, AudioStoredMegabytes = 6 },
            ["Silver"] = new TierQuotaOptions { Setlists = 25, Songs = 100, ActiveJamSessions = 2, ClientsPerJam = 8, AudioTracksPerSong = 3, AudioUploadMegabytes = 30, AudioStoredMegabytes = 24 }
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
        partial.AudioStoredMegabytes = 0;

        Assert.False(TierQuotaOptions.IsComplete(partial));
        Assert.False(TierQuotaOptions.IsComplete(null));
    }
}
