using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;

namespace Chronicle.Tests.Integration
{
    /// <summary>A music scrobble over HTTP: artist, album and title together, or a clear refusal.</summary>
    public class MusicScrobbleHttpTests : IClassFixture<ChronicleApiFactory>
    {
        private readonly ChronicleApiFactory _factory;

        public MusicScrobbleHttpTests(ChronicleApiFactory factory) { factory.SeedDatabase(); _factory = factory; }

        private async Task<HttpClient> SignInAsync()
        {
            var reg = await _factory.CreateClient().PostAsJsonAsync("/api/v1/auth/register",
                new { username = $"mu_{Guid.NewGuid():N}", password = "Password123!" });
            var data = JsonDocument.Parse(await reg.Content.ReadAsStringAsync()).RootElement.GetProperty("data");
            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", data.GetProperty("token").GetString()!);
            return client;
        }

        [Fact]
        public async Task ATrackWithArtistAlbumAndTitle_IsAccepted()
        {
            var client = await SignInAsync();
            var name = Guid.NewGuid().ToString("N");

            var r = await client.PostAsJsonAsync("/api/v1/scrobble", new
            {
                title = $"Song {name}", mediaType = "track", artistName = $"Artist {name}", albumName = $"Album {name}",
                progressPercent = 30, watchedPercent = 100, deviceName = "PC · MusicBee",
            });

            r.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task AnArtistWithoutAnAlbum_IsRefused_WithAClearCode()
        {
            var client = await SignInAsync();

            var r = await client.PostAsJsonAsync("/api/v1/scrobble", new
            {
                title = "Song", mediaType = "track", artistName = "Artist", progressPercent = 30, deviceName = "PC · MusicBee",
            });

            r.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await r.Content.ReadAsStringAsync()).Should().Contain("ALBUM_REQUIRED");
        }

        [Fact]
        public async Task AStoppedDevice_DisappearsFromNowPlaying_UntilItReportsAgain()
        {
            var client = await SignInAsync();
            var name = Guid.NewGuid().ToString("N");
            object Report() => new
            {
                title = $"Song {name}", mediaType = "track", artistName = $"Artist {name}", albumName = $"Album {name}",
                progressPercent = 30, watchedPercent = 100, deviceName = $"PC {name}",
            };
            async Task<string> NowPlayingAsync() => await (await client.GetAsync("/api/v1/scrobble/active")).Content.ReadAsStringAsync();

            (await client.PostAsJsonAsync("/api/v1/scrobble", Report())).StatusCode.Should().Be(HttpStatusCode.OK);
            (await NowPlayingAsync()).Should().Contain($"Song {name}");

            (await client.PostAsJsonAsync("/api/v1/scrobble/stopped", new { deviceName = $"PC {name}" })).StatusCode.Should().Be(HttpStatusCode.OK);
            (await NowPlayingAsync()).Should().NotContain($"Song {name}");

            await Task.Delay(50);
            await client.PostAsJsonAsync("/api/v1/scrobble", Report());
            (await NowPlayingAsync()).Should().Contain($"Song {name}");
        }
    }
}
