using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Chronicle.Core.Models;
using Chronicle.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Chronicle.Tests.Integration
{
    /// <summary>A scrobbler saying "something is playing and I cannot tell what".</summary>
    public class UnidentifiedPlaybackTests : IClassFixture<ChronicleApiFactory>
    {
        private const string Url = "/api/v1/scrobble/unidentified";
        private readonly ChronicleApiFactory _factory;

        public UnidentifiedPlaybackTests(ChronicleApiFactory factory) { factory.SeedDatabase(); _factory = factory; }

        private async Task<(HttpClient Client, int UserId)> SignInAsync()
        {
            var reg = await _factory.CreateClient().PostAsJsonAsync("/api/v1/auth/register",
                new { username = $"un_{Guid.NewGuid():N}", password = "Password123!" });
            var data = JsonDocument.Parse(await reg.Content.ReadAsStringAsync()).RootElement.GetProperty("data");
            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", data.GetProperty("token").GetString()!);
            return (client, data.GetProperty("user").GetProperty("id").GetInt32());
        }

        private static object Report(string device) => new
        {
            deviceName = device,
            playingSeconds = 300,
            heard = new[] { new { kind = "PLAYING", secondsAgo = 290 }, new { kind = "LOADING", secondsAgo = 301 } },
        };

        [Fact]
        public async Task OnlyLogsIt_NobodyIsNotified()
        {
            var (client, userId) = await SignInAsync();
            var device = $"TV {Guid.NewGuid():N}";

            var response = await client.PostAsJsonAsync(Url, Report(device));

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
                .GetProperty("data").GetProperty("notified").GetBoolean().Should().BeFalse();
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
            (await db.Notifications.CountAsync(n => n.UserId == userId && n.Title.StartsWith(device))).Should().Be(0);
        }

        [Fact]
        public async Task RecordsNothingInTheLibraryOrHistory()
        {
            var (client, userId) = await SignInAsync();

            await client.PostAsJsonAsync(Url, new { deviceName = $"TV {Guid.NewGuid():N}", playingSeconds = 400 });

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
            (await db.InteractionEvents.CountAsync(e => e.UserId == userId)).Should().Be(0);
        }

        [Theory]
        [InlineData("", "PLAYING")]
        [InlineData("TV", "Some Film Title")]
        public async Task RefusesNoDevice_AndAnythingButSignalNames(string device, string kind)
        {
            var (client, _) = await SignInAsync();

            var response = await client.PostAsJsonAsync(Url,
                new { deviceName = device, playingSeconds = 300, heard = new[] { new { kind, secondsAgo = 1 } } });

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        [Fact]
        public async Task NeedsASignedInUser()
        {
            var response = await _factory.CreateClient().PostAsJsonAsync(Url, Report("TV"));

            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }
}
