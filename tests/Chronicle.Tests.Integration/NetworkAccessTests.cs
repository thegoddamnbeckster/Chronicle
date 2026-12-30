using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chronicle.Tests.Integration;

public sealed class NetworkAccessTests : IDisposable
{
    // Its own database per test: the rules are one shared setting.
    private readonly ChronicleApiFactory factory = new();

    public void Dispose() => factory.Dispose();

    private const string PeerHeader = "X-Test-Peer";
    private const string Url = "/api/v1/settings/network-access";

    // The in-process server has no client address, so a test names one.
    private sealed class Peer : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, n) =>
            {
                if (ctx.Request.Headers.TryGetValue(PeerHeader, out var p)) ctx.Connection.RemoteIpAddress = IPAddress.Parse(p.ToString());
                return n();
            });
            next(app);
        };
    }

    private async Task<HttpClient> AdminAsync()
    {
        var client = factory.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IStartupFilter, Peer>())).CreateClient();
        var name = "net" + Guid.NewGuid().ToString("N")[..8];
        await client.PostAsJsonAsync("/api/v1/auth/register", new { username = name, email = name + "@x.test", password = "Passw0rd!123" });
        await factory.SetAdminAsync(name);
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = name, password = "Passw0rd!123" });
        var data = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", data.GetProperty("token").GetString());
        return client;
    }

    private static Task<HttpResponseMessage> HealthFrom(HttpClient client, string peer)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        request.Headers.Add(PeerHeader, peer);
        return client.SendAsync(request);
    }

    [Fact]
    public async Task ByDefault_AnAddressFromElsewhereIsRefused_UntilItIsAllowed()
    {
        var client = await AdminAsync();
        var refused = await HealthFrom(client, "203.0.113.9");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("NETWORK_NOT_ALLOWED", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await HealthFrom(client, "127.0.0.1")).StatusCode);

        var saved = await client.PutAsJsonAsync(Url, new { allowed = new[] { "local", "203.0.113.0/24" }, blocked = new[] { "203.0.113.10" } });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await HealthFrom(client, "203.0.113.9")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await HealthFrom(client, "203.0.113.10")).StatusCode);
    }

    [Fact]
    public async Task RulesThatWouldLockTheCallerOut_AndMistypedEntries_AreNotSaved()
    {
        var client = await AdminAsync();
        client.DefaultRequestHeaders.Add(PeerHeader, "127.0.0.1");
        var bad = await client.PutAsJsonAsync(Url, new { allowed = new[] { "10.0.0.300" } });
        Assert.Contains("INVALID_ENTRY", await bad.Content.ReadAsStringAsync());

        // Through the web server on this computer, from a device elsewhere: refused until it is allowed.
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.9");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Url)).StatusCode);

        client.DefaultRequestHeaders.Remove("X-Forwarded-For");
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(Url, new { allowed = new[] { "any" } })).StatusCode);
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.9");

        var locked = await client.PutAsJsonAsync(Url, new { allowed = new[] { "192.168.200.1" } });
        Assert.Contains("WOULD_LOCK_OUT", await locked.Content.ReadAsStringAsync());
        var current = (await client.GetFromJsonAsync<JsonElement>(Url)).GetProperty("data");
        Assert.Equal("any", current.GetProperty("allowed")[0].GetString());
        Assert.Equal("203.0.113.9", current.GetProperty("yourAddress").GetString());
    }
}
