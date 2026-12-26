using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace SyncUpRocks.Integration.Tests;

public sealed class ServerInfoApiTests(ServerInfoApiFactory factory) : IClassFixture<ServerInfoApiFactory>
{
    [Fact]
    public async Task ServerInfoRejectsUnauthenticatedRequests()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/server_info");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ServerInfoExposesOnlyVersionAndFeaturesToSignedInUsers()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", Guid.NewGuid().ToString());

        using var response = await client.GetAsync("/api/server_info");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;

        Assert.Equal(JsonValueKind.Object, root.ValueKind);

        var fields = root.EnumerateObject().Select(property => property.Name).OrderBy(name => name).ToArray();
        Assert.Equal(["apiVersion", "features"], fields);

        var apiVersion = root.GetProperty("apiVersion");
        Assert.Equal(JsonValueKind.String, apiVersion.ValueKind);
        Assert.False(string.IsNullOrWhiteSpace(apiVersion.GetString()));

        Assert.Equal(JsonValueKind.Object, root.GetProperty("features").ValueKind);
    }
}

/// <summary>
/// Starts the real pipeline with only tier limits and an integration auth handler configured, so the
/// endpoint can be exercised both anonymously and as a signed-in account.
/// </summary>
public sealed class ServerInfoApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TierLimits:Basic:Setlists"] = "5",
                ["TierLimits:Basic:Songs"] = "15",
                ["TierLimits:Basic:ActiveJamSessions"] = "1",
                ["TierLimits:Basic:ClientsPerJam"] = "5",
                ["TierLimits:Basic:AudioTracksPerSong"] = "1",
                ["TierLimits:Basic:AudioUploadMegabytes"] = "25",
                ["TierLimits:Basic:AudioStoredMegabytes"] = "6"
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthenticationHandler.SchemeName;
                options.DefaultChallengeScheme = TestAuthenticationHandler.SchemeName;
            }).AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(
                TestAuthenticationHandler.SchemeName,
                _ => { });
        });
    }
}
