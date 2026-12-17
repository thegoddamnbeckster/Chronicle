using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using Chronicle.Services;
using Chronicle.Services.Plugins;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Chronicle.Tests.Unit.Services;

/// <summary>
/// Some ids arrive as bare numbers in a numbering movies and shows share (TheTVDB's): the same number can name a film and
/// an unrelated series, so an imported play is matched by id only to an item of its own kind.
/// </summary>
public class SyncIdShapeMatchingTests : IDisposable
{
    private const string PluginId = "chronicle.plugin.trakt";
    private readonly ChronicleDbContext _db;
    private readonly SyncOrchestrationService _svc;

    public SyncIdShapeMatchingTests()
    {
        RegistryFixtures.LoadBuiltIns();
        _db = new ChronicleDbContext(new DbContextOptionsBuilder<ChronicleDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        _db.MediaTypes.AddRange(
            new MediaType { Id = 1, Name = "movies", DisplayName = "Movies", HierarchyLevels = 1, CreatedAt = DateTime.UtcNow },
            new MediaType { Id = 2, Name = "tv", DisplayName = "TV", HierarchyLevels = 3, CreatedAt = DateTime.UtcNow },
            new MediaType { Id = 5, Name = "anime", DisplayName = "Anime", HierarchyLevels = 3, CreatedAt = DateTime.UtcNow });
        _db.SaveChanges();

        _svc = new SyncOrchestrationService(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<IPluginRegistry>(), Mock.Of<IMetadataResolutionService>(),
            NullLogger<SyncOrchestrationService>.Instance, Mock.Of<IHostApplicationLifetime>());
    }

    public void Dispose() => _db.Dispose();

    private MediaItem AddWithTvdb(string name, int typeId, string tvdb)
    {
        var item = new MediaItem { Name = name, MediaTypeId = typeId, HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(item);
        _db.SaveChanges();
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = item.Id, Source = "tvdb", ExternalId = tvdb });
        _db.SaveChanges();
        return item;
    }

    private static ImportedWatchEvent Watch(string mediaType, string tvdb) => new(
        ExternalId: $"trakt:{mediaType}:1", AdditionalIds: new Dictionary<string, string> { ["tvdb"] = tvdb },
        MediaType: mediaType, Title: "x", Year: null,
        WatchedAt: DateTimeOffset.FromUnixTimeSeconds(1700000000), ProgressPercent: 100);

    [Fact]
    public async Task AMovieWatch_FindsTheMovie_NotAShowHoldingTheSameNumber()
    {
        AddWithTvdb("Some Series", 2, "12345");          // added first, so an unscoped lookup would find it
        var movie = AddWithTvdb("Some Film", 1, "12345");

        var (item, isNew) = await _svc.MatchOrCreateAsync(_db, Watch("movie", "12345"), PluginId, default);

        isNew.Should().BeFalse();
        item.Id.Should().Be(movie.Id);
    }

    [Fact]
    public async Task ATvWatch_StillFindsAShowFiledUnderAnime()
    {
        var anime = AddWithTvdb("Some Anime", 5, "777");

        var (item, isNew) = await _svc.MatchOrCreateAsync(_db, Watch("show", "777"), PluginId, default);

        isNew.Should().BeFalse();
        item.Id.Should().Be(anime.Id);
    }
}
