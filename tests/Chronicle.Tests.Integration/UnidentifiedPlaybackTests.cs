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

        private async Task<List<Notification>> NotificationsAsync(int userId, string device)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
            return await db.Notifications.AsNoTracking()
                .Where(n => n.UserId == userId && n.Kind == NotificationKinds.ScrobbleUnidentified && n.Title.StartsWith(device))
                .ToListAsync();
        }

        private static async Task<bool> Notified(HttpResponseMessage r) =>
            JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("data").GetProperty("notified").GetBoolean();

        [Fact]
        public async Task TellsTheOwnerOnce_UntilItIsRead()
        {
            var (client, userId) = await SignInAsync();
            var device = $"TV {Guid.NewGuid():N}";

            var first = await client.PostAsJsonAsync(Url, Report(device));
            var second = await client.PostAsJsonAsync(Url, Report(device));

            first.StatusCode.Should().Be(HttpStatusCode.OK);
            (await Notified(first)).Should().BeTrue();
            (await Notified(second)).Should().BeFalse();
            var note = (await NotificationsAsync(userId, device)).Should().ContainSingle().Subject;
            note.Body.Should().Contain("5 minutes").And.Contain("LOADING, PLAYING");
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
