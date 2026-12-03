using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using Chronicle.Services;
using Chronicle.Services.Plugins;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace Chronicle.Tests.Unit.Services;

/// <summary>
/// A plugin that needs a person who is not there (or who declines) ends its run with <see cref="PluginRunStoppedException"/>: nothing is
/// marked failed, no retry is counted, and the next item is not tried. Only work a person started hears about it.
/// </summary>
public sealed class EnrichmentRunStoppedTests : IDisposable
{
    private readonly string PluginId = "chronicle.plugin.stoptest" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chronicle-stop-" + Guid.NewGuid().ToString("N"));
    private readonly DbContextOptions<ChronicleDbContext> _options;
    private readonly Mock<IPluginRegistry> _registry = new();
    private readonly Mock<IMetadataProvider> _provider = new();
    private readonly List<bool> _personStartedSeen = [];

    public EnrichmentRunStoppedTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DbContextOptionsBuilder<ChronicleDbContext>().UseSqlite($"Data Source={Path.Combine(_dir, "t.db")};Pooling=False").Options;
        using var db = new ChronicleDbContext(_options);
        db.Database.EnsureCreated();

        _provider.Setup(p => p.PluginId).Returns(PluginId);
        _provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = "music" }]);
        _provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                _personStartedSeen.Add(PluginCallContext.IsPersonStarted);
                throw new PluginRunStoppedException(PluginId, "nobody is at the screen");
            });
        _registry.Setup(r => r.GetMetadataProvider(PluginId)).Returns(_provider.Object);
        _registry.Setup(r => r.GetMediaLocators()).Returns(() => []);
        _registry.Setup(r => r.GetMetadataProviderEntries()).Returns(() => []);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* scratch */ }
    }

    private MetadataEnrichmentService NewService(ChronicleDbContext shared)
    {
        var services = new ServiceCollection();
        services.AddSingleton(shared);
        services.AddSingleton(_registry.Object);
        return new MetadataEnrichmentService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IMetadataResolutionService>(), Mock.Of<IMovieCollectionService>(), Mock.Of<IMetadataUrlValidator>(),
            Mock.Of<IPersonResolutionService>(), Mock.Of<ILogger<MetadataEnrichmentService>>());
    }

    private async Task SeedTwoPendingAsync(ChronicleDbContext db)
    {
        var type = await db.MediaTypes.FirstAsync(t => t.Name == "music");
        foreach (var name in new[] { "One", "Two" })
        {
            var item = new MediaItem { Name = name, MediaTypeId = type.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.MediaItems.Add(item);
            await db.SaveChangesAsync();
            db.MediaEnrichments.Add(new MediaItemEnrichment { MediaItemId = item.Id, PluginId = PluginId, Status = EnrichmentStatus.Pending, MaxRetries = 3 });
        }
        await db.SaveChangesAsync();
    }

    private async Task AssertNothingWasChargedToTheItemsAsync()
    {
        await using var check = new ChronicleDbContext(_options);
        var rows = await check.MediaEnrichments.AsNoTracking().Where(e => e.PluginId == PluginId).ToListAsync();
        rows.Should().HaveCount(2).And.OnlyContain(r => r.Status == EnrichmentStatus.Pending && r.RetryCount == 0 && r.LastAttemptedAt == null);
    }

    [Fact]
    public async Task ABackgroundRunEndsQuietly_AtTheFirstItem()
    {
        await using var db = new ChronicleDbContext(_options);
        await SeedTwoPendingAsync(db);

        await NewService(db).EnrichPendingAsync(PluginId);

        _personStartedSeen.Should().Equal(false);
        await AssertNothingWasChargedToTheItemsAsync();
    }

    [Fact]
    public async Task ARunAPersonStartedReportsWhyItStopped()
    {
        await using var db = new ChronicleDbContext(_options);
        await SeedTwoPendingAsync(db);

        using var person = PluginCallContext.BeginPersonStarted();
        var run = () => NewService(db).EnrichPendingAsync(PluginId);

        await run.Should().ThrowAsync<PluginRunStoppedException>().WithMessage("nobody is at the screen");
        _personStartedSeen.Should().Equal(true);
        await AssertNothingWasChargedToTheItemsAsync();
    }

    [Fact]
    public async Task ARefreshThatIsStopped_KeepsTheStoredMatch()
    {
        await using var db = new ChronicleDbContext(_options);
        await SeedTwoPendingAsync(db);
        var row = await db.MediaEnrichments.FirstAsync(e => e.PluginId == PluginId);
        var attempted = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        (row.Status, row.ExternalId, row.LastAttemptedAt, row.LastCompletedAt) = (EnrichmentStatus.Completed, "kept-id", attempted, attempted);
        await db.SaveChangesAsync();
        _provider.Setup(p => p.GetByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PluginRunStoppedException(PluginId, "nobody is at the screen"));

        using var person = PluginCallContext.BeginPersonStarted();
        var run = () => NewService(db).EnrichItemAsync(row.MediaItemId, PluginId, new EnrichmentOptions(EnrichmentMode.Force));

        await run.Should().ThrowAsync<PluginRunStoppedException>();
        await using var check = new ChronicleDbContext(_options);
        var after = await check.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == row.Id);
        after.Status.Should().Be(EnrichmentStatus.Completed);
        after.ExternalId.Should().Be("kept-id");
        after.LastAttemptedAt.Should().Be(attempted);
    }

    [Fact]
    public async Task TheMarkFlowsIntoStartedWork_AndEndsWithItsScope()
    {
        Task<bool> started;
        using (PluginCallContext.BeginPersonStarted())
            started = Task.Run(async () => { await Task.Yield(); return PluginCallContext.IsPersonStarted; });

        (await started).Should().BeTrue();
        PluginCallContext.IsPersonStarted.Should().BeFalse();
    }
}
