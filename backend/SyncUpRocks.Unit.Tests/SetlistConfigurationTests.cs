using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using SyncUpRocks.Data.Access;
using SyncUpRocks.Data.Access.Musician;
using SyncUpRocks.Data.Access.Musician.Interfaces;
using Xunit;

namespace SyncUpRocks.Unit.Tests;

/// <summary>
/// Setlist pacing is written on its own path, so renaming a setlist cannot clear it and another account
/// cannot write it.
/// </summary>
public class SetlistConfigurationTests : IClassFixture<DataAccessFixture>
{
    private readonly DataAccessFixture _dataAccess;
    private readonly MusicianDataAccess _access;

    public SetlistConfigurationTests(DataAccessFixture dataAccess)
    {
        _dataAccess = dataAccess;
        _access = new MusicianDataAccess(new ValueBasedOptionsMonitor<ConnectionStrings>(dataAccess.ConnectionStrings));
    }

    [Fact]
    public async Task ConfigurationSurvivesARenameAndIsScopedToTheOwner()
    {
        var ownerId = await _dataAccess.GetOrCreateUser(Guid.NewGuid());
        var otherOwnerId = await _dataAccess.GetOrCreateUser(Guid.NewGuid());

        var setlist = new SetlistDefinition
        {
            OwnerId = ownerId,
            Name = Guid.NewGuid().ToString(),
            CreatedAt = DateTimeOffset.UtcNow
        };
        await _access.Setlist.SaveSetlist(setlist);
        var setlistId = setlist.Id!.Value;

        const string configuration = """{"transitions":[{"afterPosition":1,"kind":"count-in","beats":4,"bpm":120}]}""";
        await _access.Setlist.SaveSetlistConfiguration(setlistId, ownerId, configuration);

        var afterRename = await _access.GetSetlistComplete(setlistId);
        Assert.NotNull(afterRename);
        AssertJsonEqual(configuration, afterRename!.Set.Configuration);

        setlist.Name = Guid.NewGuid().ToString();
        await _access.Setlist.SaveSetlist(setlist);

        var renamed = await _access.GetSetlistComplete(setlistId);
        AssertJsonEqual(configuration, renamed!.Set.Configuration);

        // Another account cannot touch it.
        await _access.Setlist.SaveSetlistConfiguration(setlistId, otherOwnerId, null);
        var untouched = await _access.GetSetlistComplete(setlistId);
        AssertJsonEqual(configuration, untouched!.Set.Configuration);

        await _access.Setlist.SaveSetlistConfiguration(setlistId, ownerId, null);
        var cleared = await _access.GetSetlistComplete(setlistId);
        Assert.Null(cleared!.Set.Configuration);

        await _access.Setlist.DeleteSetlist(setlistId, ownerId);
    }

    // jsonb rewrites key order and spacing, so compare the document, not the text.
    private static void AssertJsonEqual(string expected, string? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual!)),
            $"Expected {expected} but got {actual}");
}
