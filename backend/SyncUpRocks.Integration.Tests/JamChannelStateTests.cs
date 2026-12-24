using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SyncUpRocks.Api.Controllers.User;

namespace SyncUpRocks.Integration.Tests;

[CollectionDefinition("JamChannels")]
public sealed class JamChannelsCollection
{
}

[Collection("JamChannels")]
public sealed class JamChannelStateTests(TierLimitsApiFactory factory) : IClassFixture<TierLimitsApiFactory>
{
    [Fact]
    public async Task SseReceivesPeriodicChannelStateSnapshot()
    {
        using var client = factory.CreateClient();
        var userId = Guid.NewGuid();

        using var create = await CreateChannel(client, userId, "state broadcast");
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        string identifier;
        using (var body = JsonDocument.Parse(await create.Content.ReadAsStringAsync()))
            identifier = body.RootElement.GetProperty("data").GetProperty("identifier").GetString()!;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = CreateSseRequest(userId, identifier, "host-connection");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);

        var state = await ReadSseEventAsync(reader, "state", cts.Token);
        Assert.NotNull(state);

        using var stateBody = JsonDocument.Parse(state);
        var root = stateBody.RootElement;
        Assert.Equal(identifier, root.GetProperty("channelIdentifier").GetString());
        Assert.Equal(userId.ToString(), root.GetProperty("hostUser").GetString());
        Assert.Equal("host-connection", root.GetProperty("hostConnectionIdentifier").GetString());
        Assert.True(root.TryGetProperty("ownershipEpoch", out _));
        Assert.False(root.TryGetProperty("code", out _));
    }

    [Fact]
    public async Task HostLossClosesChannelAndRejectsLateJoins()
    {
        using var client = factory.CreateClient();
        var hostUser = Guid.NewGuid();
        var guestUser = Guid.NewGuid();

        using var create = await CreateChannel(client, hostUser, "host loss");
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        string identifier;
        using (var body = JsonDocument.Parse(await create.Content.ReadAsStringAsync()))
            identifier = body.RootElement.GetProperty("data").GetProperty("identifier").GetString()!;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sseRequest = CreateSseRequest(guestUser, identifier, "guest-connection");
        using var sseResponse = await client.SendAsync(sseRequest, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, sseResponse.StatusCode);

        await using var sseStream = await sseResponse.Content.ReadAsStreamAsync(cts.Token);
        using var sseReader = new StreamReader(sseStream);
        Assert.NotNull(await ReadSseEventAsync(sseReader, "ready", cts.Token));

        var now = DateTimeOffset.UtcNow;
        var grace = TimeSpan.FromMinutes(5);
        var tombstone = TimeSpan.FromMinutes(1);

        // First observation starts the grace window; advancing past it closes the channel.
        UserJamController.ReapLostHosts(now, grace, tombstone);
        var terminated = UserJamController.ReapLostHosts(now.AddMinutes(5), grace, tombstone);
        Assert.True(terminated >= 1);

        var ended = await ReadSseEventAsync(sseReader, "host-ended", cts.Token);
        Assert.NotNull(ended);
        using (var endedBody = JsonDocument.Parse(ended))
        {
            Assert.Equal("host-lost", endedBody.RootElement.GetProperty("reason").GetString());
            Assert.False(endedBody.RootElement.TryGetProperty("code", out _));
        }

        // The tombstone rejects joins with a closing response and SSE with 204.
        using var closingJoin = await JoinChannel(client, guestUser, identifier, "1234", "late-guest");
        Assert.Equal(HttpStatusCode.Gone, closingJoin.StatusCode);

        using var closingSse = await client.SendAsync(
            CreateSseRequest(guestUser, identifier, "late-guest"),
            HttpCompletionOption.ResponseHeadersRead,
            cts.Token);
        Assert.Equal(HttpStatusCode.NoContent, closingSse.StatusCode);

        // Once the tombstone expires, the channel is gone.
        UserJamController.ReapLostHosts(now.AddMinutes(5).AddSeconds(61), grace, tombstone);
        using var goneJoin = await JoinChannel(client, guestUser, identifier, "1234", "late-guest");
        Assert.Equal(HttpStatusCode.NotFound, goneJoin.StatusCode);
    }

    [Fact]
    public async Task ChannelListShowsOpenChannelsToOwnerAndOtherUsers()
    {
        using var client = factory.CreateClient();
        var hostUser = Guid.NewGuid();
        var otherUser = Guid.NewGuid();

        using var create = await CreateChannel(client, hostUser, "listed channel");
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        string identifier;
        using (var body = JsonDocument.Parse(await create.Content.ReadAsStringAsync()))
            identifier = body.RootElement.GetProperty("data").GetProperty("identifier").GetString()!;

        using var ownerList = await GetChannelList(client, hostUser);
        Assert.Equal(HttpStatusCode.OK, ownerList.StatusCode);
        using (var body = JsonDocument.Parse(await ownerList.Content.ReadAsStringAsync()))
        {
            Assert.True(body.RootElement.GetProperty("success").GetBoolean());
            var channels = body.RootElement.GetProperty("data");
            var listed = channels.EnumerateArray().Single(c => c.GetProperty("identifier").GetString() == identifier);
            Assert.Equal("host-connection", listed.GetProperty("connectionIdentifier").GetString());
            Assert.Equal(0, listed.GetProperty("ownershipEpoch").GetInt32());
        }

        using var otherList = await GetChannelList(client, otherUser);
        Assert.Equal(HttpStatusCode.OK, otherList.StatusCode);
        using (var body = JsonDocument.Parse(await otherList.Content.ReadAsStringAsync()))
        {
            Assert.True(body.RootElement.GetProperty("success").GetBoolean());
            var channels = body.RootElement.GetProperty("data");
            Assert.Contains(channels.EnumerateArray(), c => c.GetProperty("identifier").GetString() == identifier);
        }
    }

    [Fact]
    public async Task HostDeleteClosesChannelAndNotifiesGuest()
    {
        using var client = factory.CreateClient();
        var hostUser = Guid.NewGuid();
        var guestUser = Guid.NewGuid();

        using var create = await CreateChannel(client, hostUser, "host delete");
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        string identifier;
        using (var body = JsonDocument.Parse(await create.Content.ReadAsStringAsync()))
            identifier = body.RootElement.GetProperty("data").GetProperty("identifier").GetString()!;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sseRequest = CreateSseRequest(guestUser, identifier, "guest-connection");
        using var sseResponse = await client.SendAsync(sseRequest, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, sseResponse.StatusCode);

        await using var sseStream = await sseResponse.Content.ReadAsStreamAsync(cts.Token);
        using var sseReader = new StreamReader(sseStream);
        Assert.NotNull(await ReadSseEventAsync(sseReader, "ready", cts.Token));

        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/musician/jam/channel/delete/{identifier}");
        delete.Headers.Add("X-Test-User", hostUser.ToString());
        using var deleteResponse = await client.SendAsync(delete, cts.Token);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);

        var ended = await ReadSseEventAsync(sseReader, "host-ended", cts.Token);
        Assert.NotNull(ended);
        using (var endedBody = JsonDocument.Parse(ended))
            Assert.Equal("host-ended", endedBody.RootElement.GetProperty("reason").GetString());

        using var closingJoin = await JoinChannel(client, guestUser, identifier, "1234", "late-guest");
        Assert.Equal(HttpStatusCode.Gone, closingJoin.StatusCode);
    }

    [Fact]
    public async Task HostReturnBeforeGraceKeepsChannelOpen()
    {
        using var client = factory.CreateClient();
        var hostUser = Guid.NewGuid();
        var guestUser = Guid.NewGuid();

        using var create = await CreateChannel(client, hostUser, "host returns");
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        string identifier;
        using (var body = JsonDocument.Parse(await create.Content.ReadAsStringAsync()))
            identifier = body.RootElement.GetProperty("data").GetProperty("identifier").GetString()!;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var hostRequest = CreateSseRequest(hostUser, identifier, "host-connection");
        using var hostResponse = await client.SendAsync(hostRequest, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, hostResponse.StatusCode);

        var now = DateTimeOffset.UtcNow;
        var grace = TimeSpan.FromMinutes(5);
        var tombstone = TimeSpan.FromMinutes(1);

        UserJamController.ReapLostHosts(now, grace, tombstone);
        UserJamController.ReapLostHosts(now.AddMinutes(5), grace, tombstone);

        using var join = await JoinChannel(client, guestUser, identifier, "1234", "guest-connection");
        Assert.Equal(HttpStatusCode.OK, join.StatusCode);
    }

    private static async Task<HttpResponseMessage> GetChannelList(HttpClient client, Guid userId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/musician/jam/channel");
        request.Headers.Add("X-Test-User", userId.ToString());
        return await client.SendAsync(request);
    }

    private static HttpRequestMessage CreateSseRequest(Guid userId, string identifier, string connectionIdentifier)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/musician/jam/channel/join/{identifier}/1234/{connectionIdentifier}/events");
        request.Headers.Add("X-Test-User", userId.ToString());
        return request;
    }

    private static async Task<HttpResponseMessage> CreateChannel(HttpClient client, Guid userId, string name)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/musician/jam/channel/create");
        request.Headers.Add("X-Test-User", userId.ToString());
        request.Content = JsonContent.Create(new
        {
            connectionIdentifier = "host-connection",
            friendlyName = name,
            code = "1234"
        });

        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> JoinChannel(
        HttpClient client,
        Guid userId,
        string identifier,
        string code,
        string connectionIdentifier)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/musician/jam/channel/join/{identifier}/{code}/{connectionIdentifier}");
        request.Headers.Add("X-Test-User", userId.ToString());
        return await client.SendAsync(request);
    }

    private static async Task<string?> ReadSseEventAsync(StreamReader reader, string eventName, CancellationToken cancellationToken)
    {
        string? currentEvent = null;
        string? data = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
                return null;

            if (line.Length == 0)
            {
                if (currentEvent == eventName && data is not null)
                    return data;

                currentEvent = null;
                data = null;
                continue;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
                currentEvent = line["event:".Length..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
                data = line["data:".Length..].Trim();
        }

        return null;
    }
}
