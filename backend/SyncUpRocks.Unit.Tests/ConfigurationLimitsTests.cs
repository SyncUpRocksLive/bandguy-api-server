using System.Text;
using SyncUpRocks.Types;

namespace SyncUpRocks.Unit.Tests;

public class ConfigurationLimitsTests
{
    [Fact]
    public void CountsUtf8BytesRatherThanCharacters()
    {
        var configuration = new string('é', ConfigurationLimits.MaxTrackConfigurationBytes / 2 + 1);

        Assert.False(ConfigurationLimits.IsWithinLimit(configuration, ConfigurationLimits.MaxTrackConfigurationBytes));
    }

    [Fact]
    public void AllowsNullAndEmptyConfiguration()
    {
        Assert.True(ConfigurationLimits.IsWithinLimit(null, ConfigurationLimits.MaxTrackConfigurationBytes));
        Assert.True(ConfigurationLimits.IsWithinLimit("", ConfigurationLimits.MaxTrackConfigurationBytes));
    }

    [Fact]
    public void AllowsAConfigurationAtTheLimit()
    {
        var configuration = new string('x', ConfigurationLimits.MaxSongConfigurationBytes);

        Assert.Equal(ConfigurationLimits.MaxSongConfigurationBytes, Encoding.UTF8.GetByteCount(configuration));
        Assert.True(ConfigurationLimits.IsWithinLimit(configuration, ConfigurationLimits.MaxSongConfigurationBytes));
    }

    [Fact]
    public void RejectsAConfigurationOneByteOverTheLimit()
    {
        var configuration = new string('x', ConfigurationLimits.MaxSongConfigurationBytes + 1);

        Assert.False(ConfigurationLimits.IsWithinLimit(configuration, ConfigurationLimits.MaxSongConfigurationBytes));
    }
}
