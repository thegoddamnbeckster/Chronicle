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
    // MediaController.GetPeople (GET /media/{id}/people) is the mirror of
    // PeopleController.GetCredits -- see PeopleTests.cs -- walking title -> people instead of
    // person -> titles. Per-user request (2026-08-30): "on the media item detail I would like
    // a section with the people involved."
    public class MediaPeopleTests : IClassFixture<ChronicleApiFactory>
    {
        private readonly ChronicleApiFactory _factory;

        public MediaPeopleTests(ChronicleApiFactory factory)
        {
            factory.SeedDatabase();
            _factory = factory;
        }

        private async Task<HttpClient> AuthedClientAsync()
        {
            var client = _factory.CreateClient();
            var username = $"mediapeople_{Guid.NewGuid():N}";
            var reg = await client.PostAsJsonAsync("/api/v1/auth/register",
                new { username, password = "Password123!" });
            var token = JsonDocument.Parse(await reg.Content.ReadAsStringAsync())
                .RootElement.GetProperty("data").GetProperty("token").GetString()!;
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        [Fact]
        public async Task GetPeople_MergesRolesPerPerson_ListsAWaitingCreditByNameOnly_OrdersByBilling()
        {
            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();

                var moviesType = await db.MediaTypes.FirstOrDefaultAsync(t => t.Name == "movies")
                    ?? (await db.MediaTypes.AddAsync(new MediaType
                    {
                        Name = "movies", DisplayName = "Movies", HierarchyLevels = 1,
                        InteractionVerb = "watched", ProgressUnit = "minutes",
                        IsBuiltIn = true, IsActive = true, CreatedAt = DateTime.UtcNow,
                    })).Entity;
                var peopleType = await db.MediaTypes.FirstOrDefaultAsync(t => t.Name == "people")
                    ?? (await db.MediaTypes.AddAsync(new MediaType
                    {
                        Name = "people", IsPersonType = true, DisplayName = "People", HierarchyLevels = 1,
                        InteractionVerb = "viewed", ProgressUnit = "percent",
                        IsBuiltIn = true, IsActive = true, CreatedAt = DateTime.UtcNow,
                    })).Entity;
                await db.SaveChangesAsync();

                var movie = new MediaItem
                {
                    MediaTypeId = moviesType.Id, Name = "Test Movie", Year = 2020, HierarchyLevel = 0,
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
                // Billed second (BillingOrder 1) but holds two credits (Director + Writer) that
                // must collapse into a single card with both roles.
                var director = new MediaItem
                {
                    MediaTypeId = peopleType.Id, Name = "Director Writer", HierarchyLevel = 0,
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
                // Billed first (BillingOrder 0).
                var leadActor = new MediaItem
                {
                    MediaTypeId = peopleType.Id, Name = "Lead Actor", HierarchyLevel = 0,
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
                db.MediaItems.AddRange(movie, director, leadActor);
                await db.SaveChangesAsync();

                db.MediaCredits.AddRange(
                    new MediaCredit { MediaItemId = movie.Id, PersonMediaItemId = leadActor.Id, PersonName = "Lead Actor", Role = "Actor", BillingOrder = 0, Source = "test" },
                    new MediaCredit { MediaItemId = movie.Id, PersonMediaItemId = director.Id, PersonName = "Director Writer", Role = "Director", BillingOrder = 1, Source = "test" },
                    new MediaCredit { MediaItemId = movie.Id, PersonMediaItemId = director.Id, PersonName = "Director Writer", Role = "Writer", BillingOrder = 1, Source = "test" },
                    // A credit still waiting for its person: listed by name, with no person page to open.
                    new MediaCredit { MediaItemId = movie.Id, PersonMediaItemId = null, PersonName = "Unresolved Person", Role = "Actor", Source = "test" }
                );
                await db.SaveChangesAsync();

                var client = await AuthedClientAsync();
                var resp = await client.GetAsync($"/api/v1/media/{movie.Id}/people");
                resp.EnsureSuccessStatusCode();

                var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var items = body.RootElement.GetProperty("data").EnumerateArray().ToList();

                items.Should().HaveCount(3);
                items.Select(i => i.GetProperty("name").GetString()).Should().Equal("Lead Actor", "Director Writer", "Unresolved Person");
                items[2].GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);

                var directorEntry = items.Single(i => i.GetProperty("name").GetString() == "Director Writer");
                directorEntry.GetProperty("roles").EnumerateArray()
                    .Select(r => r.GetString()).Should().BeEquivalentTo("Director", "Writer");
            }
        }

        /// <summary>
        /// Per-user request (2026-09-19): "For just the actors, I want to see the role they're
        /// playing" -- the character name a person plays on THIS title. Must come from their own
        /// Actor-role credit specifically, not leak in from an unrelated crew credit on the same
        /// title (e.g. an actor who's also credited as Executive Producer, matching the real
        /// Brett Goldstein/Ted Lasso shape this was built for).
        /// </summary>
        [Fact]
        public async Task GetPeople_ActorWithCharacterName_ReturnsIt_CrewCreditDoesNot()
        {
            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();

                var moviesType = await db.MediaTypes.FirstOrDefaultAsync(t => t.Name == "movies")
                    ?? (await db.MediaTypes.AddAsync(new MediaType
                    {
                        Name = "movies", DisplayName = "Movies", HierarchyLevels = 1,
                        InteractionVerb = "watched", ProgressUnit = "minutes",
                        IsBuiltIn = true, IsActive = true, CreatedAt = DateTime.UtcNow,
                    })).Entity;
                var peopleType = await db.MediaTypes.FirstOrDefaultAsync(t => t.Name == "people")
                    ?? (await db.MediaTypes.AddAsync(new MediaType
                    {
                        Name = "people", IsPersonType = true, DisplayName = "People", HierarchyLevels = 1,
                        InteractionVerb = "viewed", ProgressUnit = "percent",
                        IsBuiltIn = true, IsActive = true, CreatedAt = DateTime.UtcNow,
                    })).Entity;
                await db.SaveChangesAsync();

                var show = new MediaItem
                {
                    MediaTypeId = moviesType.Id, Name = "Test Show", Year = 2020, HierarchyLevel = 0,
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
                // Actor AND Executive Producer on the same title -- the character must come
                // from the Actor credit only, never the crew one.
                var actorProducer = new MediaItem
                {
                    MediaTypeId = peopleType.Id, Name = "Actor Producer", HierarchyLevel = 0,
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
                var crewOnly = new MediaItem
                {
                    MediaTypeId = peopleType.Id, Name = "Crew Only", HierarchyLevel = 0,
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
                db.MediaItems.AddRange(show, actorProducer, crewOnly);
                await db.SaveChangesAsync();

                db.MediaCredits.AddRange(
                    new MediaCredit { MediaItemId = show.Id, PersonMediaItemId = actorProducer.Id, PersonName = "Actor Producer", Role = "Actor", CharacterName = "Roy Kent", BillingOrder = 0, Source = "test" },
                    new MediaCredit { MediaItemId = show.Id, PersonMediaItemId = actorProducer.Id, PersonName = "Actor Producer", Role = "Executive Producer", BillingOrder = 0, Source = "test" },
                    new MediaCredit { MediaItemId = show.Id, PersonMediaItemId = crewOnly.Id, PersonName = "Crew Only", Role = "Director", BillingOrder = 1, Source = "test" }
                );
                await db.SaveChangesAsync();

                var client = await AuthedClientAsync();
                var resp = await client.GetAsync($"/api/v1/media/{show.Id}/people");
                resp.EnsureSuccessStatusCode();

                var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var items = body.RootElement.GetProperty("data").EnumerateArray().ToList();

                var actorEntry = items.Single(i => i.GetProperty("name").GetString() == "Actor Producer");
                actorEntry.GetProperty("characterName").GetString().Should().Be("Roy Kent");

                var crewEntry = items.Single(i => i.GetProperty("name").GetString() == "Crew Only");
                crewEntry.GetProperty("characterName").ValueKind.Should().Be(JsonValueKind.Null);
            }
        }
    }
}
