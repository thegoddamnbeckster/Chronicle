using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using Chronicle.Services;
using Chronicle.Services.Plugins;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Chronicle.Tests.Unit.Services;

public class MetadataEnrichmentServiceTests : IDisposable
{
    private readonly ChronicleDbContext _db;
    private readonly Mock<IPluginRegistry> _registry;
    private readonly MetadataEnrichmentService _svc;
    private User _user = null!;
    private MediaType _mediaType = null!;
    // How long the queue was asked to wait for a provider that stopped answering. The waits themselves return at once.
    private readonly List<TimeSpan> _waits = [];
    private readonly List<int> _completedWhenWaiting = [];

    public MetadataEnrichmentServiceTests()
    {
        RegistryFixtures.LoadBuiltIns();
        // The host's own call guard retries a pause twice with 2 s and 4 s sleeps; here those take no time.
        ProviderCallGuard.SetRetryDelayForCurrentContext(TimeSpan.Zero);
        var opts = new DbContextOptionsBuilder<ChronicleDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        _db = new ChronicleDbContext(opts);
        // The starting values the database migration seeds for the two enrichment rules that are settings, not code.
        _db.AppSettings.AddRange(
            new AppSetting { Key = MetadataEnrichmentService.SameWorkTypesSettingKey, Value = "[[\"books\",\"audiobooks\"]]" },
            new AppSetting { Key = MetadataEnrichmentService.SharedIdScopesSettingKey, Value = "[{\"mediaType\":\"music\",\"level\":2,\"requireSameName\":true,\"requireSameArtist\":true}]" },
            new AppSetting { Key = MetadataEnrichmentService.SameEntityTypesSettingKey, Value = "[{\"mediaTypes\":[\"books\",\"audiobooks\",\"music\",\"people\"],\"level\":0,\"requireSameName\":true}]" });
        _db.SaveChanges();
        _registry = new Mock<IPluginRegistry>();
        var scopeFactory = BuildScopeFactory(_db, _registry.Object);
        _svc = new MetadataEnrichmentService(scopeFactory, Mock.Of<IMetadataResolutionService>(), Mock.Of<IMovieCollectionService>(), Mock.Of<IMetadataUrlValidator>(), Mock.Of<IPersonResolutionService>(), Mock.Of<ILogger<MetadataEnrichmentService>>(),
            pauseDelay: (d, _) =>
            {
                _waits.Add(d);
                _completedWhenWaiting.Add(_db.MediaEnrichments.AsNoTracking().Count(e => e.Status == EnrichmentStatus.Completed));
                return Task.CompletedTask;
            });
    }

    [Fact]
    public async Task EnrichPendingAsync_CallsGetByIdWhenExternalIdKnown()
    {
        var (item, status) = await SeedItemWithStatus("artist:abc-123", EnrichmentStatus.Pending);

        var mockProvider = new Mock<IMetadataProvider>();
        mockProvider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        mockProvider.Setup(p => p.GetByIdAsync("artist:abc-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Radiohead", ExternalId = "artist:abc-123" });
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz"))
            .Returns(mockProvider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        var updated = await _db.MediaEnrichments.FindAsync(status.Id);
        updated!.Status.Should().Be(EnrichmentStatus.Completed);
        updated.LastCompletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task EnrichPendingAsync_APendingRowWhoseItemWasDeleted_IsRemoved_AndTheRunEnds()
    {
        // Three such rows kept IMDb "Running" for over a day: Pending forever, never eligible, so the pass loop
        // retried without end.
        _db.MediaEnrichments.Add(new MediaItemEnrichment
        {
            MediaItemId = 987654, PluginId = "chronicle.plugin.imdb", Status = EnrichmentStatus.Pending, MaxRetries = 3,
        });
        await _db.SaveChangesAsync();
        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.imdb");
        provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = "movies" }]);
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.imdb")).Returns(provider.Object);

        var run = _svc.EnrichPendingAsync("chronicle.plugin.imdb");
        (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20)))).Should().BeSameAs(run, "the run must end, not retry forever");
        await run;

        (await _db.MediaEnrichments.AnyAsync(e => e.PluginId == "chronicle.plugin.imdb")).Should().BeFalse();
    }

    private async Task<(MediaItem Track, MediaItem Other, MediaItemEnrichment Row)> TwoTracksOfOneRecordingAsync(string trackName, string otherName, string pluginId, string recordingId)
    {
        var music = await EnsureMediaTypeAsync("music");
        var artist = new MediaItem { Name = "Artist", MediaTypeId = music.Id, HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(artist);
        await _db.SaveChangesAsync();
        var album = new MediaItem { Name = "Album", MediaTypeId = music.Id, HierarchyLevel = 1, ParentId = artist.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var hits = new MediaItem { Name = "Greatest Hits", MediaTypeId = music.Id, HierarchyLevel = 1, ParentId = artist.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.AddRange(album, hits);
        await _db.SaveChangesAsync();
        var track = new MediaItem { Name = trackName, MediaTypeId = music.Id, HierarchyLevel = 2, ParentId = album.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var other = new MediaItem { Name = otherName, MediaTypeId = music.Id, HierarchyLevel = 2, ParentId = hits.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.AddRange(track, other);
        await _db.SaveChangesAsync();
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = other.Id, Source = Chronicle.Core.Helpers.PluginIdHelper.ToSource(pluginId), ExternalId = recordingId });
        var row = new MediaItemEnrichment { MediaItemId = track.Id, PluginId = pluginId, ExternalId = recordingId, Status = EnrichmentStatus.Pending, MaxRetries = 3 };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();
        return (track, other, row);
    }

    private void MusicProvider(string pluginId, string recordingId)
    {
        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns(pluginId);
        provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = "music", HierarchyLevels = 3 }]);
        provider.Setup(p => p.GetByIdAsync(recordingId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Kryptonite", ExternalId = recordingId });
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate> { new(new MediaMetadata { Title = "Kryptonite", ExternalId = recordingId }, 95, "test") });
        _registry.Setup(r => r.GetMetadataProvider(pluginId)).Returns(provider.Object);
    }

    [Fact]
    public async Task EnrichPendingAsync_TheSameRecordingOnTwoAlbums_IsMatchedOnBoth_NotRefusedAsADuplicate()
    {
        // One track item per release, all of them the same recording: it is what a greatest hits is.
        var (_, _, row) = await TwoTracksOfOneRecordingAsync("Kryptonite", "Kryptonite", "chronicle.plugin.musicbrainz", "recording:r1");
        MusicProvider("chronicle.plugin.musicbrainz", "recording:r1");

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        var saved = await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == row.Id);
        Assert.True(saved.Status == EnrichmentStatus.Completed, saved.DiagnosticsJson);
    }

    [Fact]
    public async Task EnrichPendingAsync_TheSameRecordingIdOnATrackWithADifferentName_IsStillRefused()
    {
        // "Kryptonite" is not "Kryptonite (live)": sharing an id between differently named tracks is a wrong match, not a release.
        var (_, _, row) = await TwoTracksOfOneRecordingAsync("Kryptonite", "Kryptonite (live)", "chronicle.plugin.musicbrainz", "recording:r2");
        MusicProvider("chronicle.plugin.musicbrainz", "recording:r2");

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        var saved = await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == row.Id);
        Assert.Equal(EnrichmentStatus.NotFound, saved.Status);
        Assert.Contains("already belongs", saved.ErrorMessage);
    }

    [Fact]
    public async Task EnrichPendingAsync_ATrackRefusedOnlyBecauseTheSameRecordingIsOnAnotherAlbum_IsPutBackInTheQueue()
    {
        var (track, other, row) = await TwoTracksOfOneRecordingAsync("Kryptonite", "Kryptonite", "chronicle.plugin.musicbrainz", "recording:r3");
        row.Status = EnrichmentStatus.NotFound;
        row.ErrorMessage = $"Matched external id recording:r3 already belongs to a different item ({other.Id}, \"Kryptonite\") -- likely a duplicate. Not merged.";
        await _db.SaveChangesAsync();
        MusicProvider("chronicle.plugin.musicbrainz", "recording:r3");

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        // put back in the queue, searched again, and matched now that the same recording on another album is not a duplicate
        Assert.Equal(EnrichmentStatus.Completed, (await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == row.Id)).Status);
        Assert.NotNull(track);
    }

    [Fact]
    public void IsSharedIdPair_NeedsTheSameTypeLevelNameAndArtist()
    {
        var scopes = new List<MetadataEnrichmentService.SharedIdScope> { new("music", 2, true, true) };
        MediaItem Track(string name, string artist = "Artist", int level = 2, string type = "music")
        {
            var top = new MediaItem { Name = artist, NormalizedName = artist.ToLower(), NormalizedNameLoose = artist.ToLower().Replace(" ", ""), HierarchyLevel = 0 };
            var album = new MediaItem { Name = "Album", NormalizedNameLoose = "album", HierarchyLevel = 1, Parent = top };
            return new() { Name = name, NormalizedName = name.ToLower(), NormalizedNameLoose = name.ToLower().Replace(" ", ""), HierarchyLevel = level, Parent = album, MediaType = new MediaType { Name = type } };
        }
        Assert.True(MetadataEnrichmentService.IsSharedIdPair(scopes, Track("It's Not Me"), Track("it's not me")));
        Assert.False(MetadataEnrichmentService.IsSharedIdPair(scopes, Track("Kryptonite"), Track("Kryptonite (live)")));
        Assert.False(MetadataEnrichmentService.IsSharedIdPair(scopes, Track("Angel", "Aerosmith"), Track("Angel", "Massive Attack")));   // two songs of one title
        Assert.True(MetadataEnrichmentService.IsSharedIdPair(scopes, Track("Angel", "Various Artists"), Track("Angel", "Aerosmith")));   // a compilation
        Assert.False(MetadataEnrichmentService.IsSharedIdPair(scopes, Track("A", level: 1), Track("A", level: 1)));          // albums are not in scope
        Assert.False(MetadataEnrichmentService.IsSharedIdPair(scopes, Track("A"), Track("A", type: "audiobooks")));
        Assert.True(MetadataEnrichmentService.IsSharedIdPair([new("music", 1, false, false)], Track("A", level: 1), Track("B", level: 1)));
    }

    [Fact]
    public async Task AManualFixMatch_IsRecordedInTheRowsDiagnostics_AsOne()
    {
        // A person correcting a match is the best evidence of what the automatic search missed, so it is kept.
        var (item, row) = await SeedItemWithStatus(null, EnrichmentStatus.NotFound);
        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = "music" }]);
        provider.Setup(p => p.GetByIdAsync("artist:abc-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Radiohead", ExternalId = "artist:abc-123" });
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz")).Returns(provider.Object);
        _registry.Setup(r => r.GetMetadataProviderEntries()).Returns([]);

        await _svc.EnrichItemAsync(item.Id, "chronicle.plugin.musicbrainz",
            new EnrichmentOptions(EnrichmentMode.Force, IdOverride: "artist:abc-123", Cascade: false));

        var saved = await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == row.Id);
        Assert.Equal(EnrichmentStatus.Completed, saved.Status);
        using var diag = System.Text.Json.JsonDocument.Parse(saved.DiagnosticsJson!);
        Assert.Equal("Matched by a manual Fix Match.", diag.RootElement.GetProperty("failureReason").GetString());
        var manual = diag.RootElement.GetProperty("manualFix");
        Assert.Equal("artist:abc-123", manual.GetProperty("input").GetString());
        Assert.Equal(item.Name, manual.GetProperty("libraryName").GetString());
    }

    [Fact]
    public async Task AnAutomaticMatch_HasNoManualFixInItsDiagnostics()
    {
        var (item, status) = await SeedItemWithStatus("artist:abc-123", EnrichmentStatus.Pending);
        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        provider.Setup(p => p.GetByIdAsync("artist:abc-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Radiohead", ExternalId = "artist:abc-123" });
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz")).Returns(provider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        var saved = await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == status.Id);
        using var diag = System.Text.Json.JsonDocument.Parse(saved.DiagnosticsJson!);
        Assert.False(diag.RootElement.TryGetProperty("manualFix", out var m) && m.ValueKind != System.Text.Json.JsonValueKind.Null);
        Assert.Equal("Matched successfully.", diag.RootElement.GetProperty("failureReason").GetString());
    }

    [Fact]
    public void IsSameWorkTypePair_BooksAndAudiobooks_AreOne_ButTheSameTypeOrAStrangerIsNot()
    {
        var groups = new List<string[]> { new[] { "books", "audiobooks" } };
        MetadataEnrichmentService.IsSameWorkTypePair(groups, "books", "Audiobooks").Should().BeTrue();
        MetadataEnrichmentService.IsSameWorkTypePair(groups, "books", "books").Should().BeFalse("a duplicate within one type is still a duplicate");
        MetadataEnrichmentService.IsSameWorkTypePair(groups, "movies", "fanedits").Should().BeFalse();
        MetadataEnrichmentService.IsSameWorkTypePair(groups, "books", null).Should().BeFalse();
    }

    [Fact]
    public async Task EnrichPendingAsync_ABookWhoseIdBelongsToItsAudiobook_IsMatched_NotRefusedAsADuplicate()
    {
        // Open Library's id for "The Martian" sat on the audiobook, so the book was marked not found for good.
        var books = await EnsureMediaTypeAsync("books");
        var audio = await EnsureMediaTypeAsync("audiobooks");
        var audiobook = new MediaItem { Name = "The Martian", MediaTypeId = audio.Id, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var book      = new MediaItem { Name = "The Martian", MediaTypeId = books.Id, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.AddRange(audiobook, book);
        await _db.SaveChangesAsync();
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = audiobook.Id, Source = "openlibrary", ExternalId = "OL17091839W" });
        var row = new MediaItemEnrichment { MediaItemId = book.Id, PluginId = "chronicle.plugin.openlibrary", ExternalId = "OL17091839W", Status = EnrichmentStatus.Pending, MaxRetries = 3 };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.openlibrary");
        provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = "books", HierarchyLevels = 3 }]);
        provider.Setup(p => p.GetByIdAsync("OL17091839W", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "The Martian", ExternalId = "OL17091839W", PosterUrl = "https://covers.openlibrary.org/b/id/1-L.jpg" });
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.openlibrary")).Returns(provider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.openlibrary");

        (await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == row.Id)).Status.Should().Be(EnrichmentStatus.Completed);
    }

    [Fact]
    public async Task EnrichPendingAsync_ABookMatchedToTheIdOfItsSeriesPlaceholder_ReplacesThePlaceholder()
    {
        // Live: the user's "Enemy A[n]t the Gates" was matched to Hardcover's id for the book, which Hardcover's placeholder
        // "Enemy A(n)t the Gates" in the same series already held -- and both stayed, side by side, until the weekly series check.
        var audio = await EnsureMediaTypeAsync("audiobooks");
        var author = new MediaItem { Name = "RinoZ", MediaTypeId = audio.Id, HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(author);
        await _db.SaveChangesAsync();
        var series = new MediaItem { Name = "Chrysalis", MediaTypeId = audio.Id, HierarchyLevel = 1, ParentId = author.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(series);
        await _db.SaveChangesAsync();
        var real = new MediaItem { Name = "Enemy A[n]t the Gates", MediaTypeId = audio.Id, HierarchyLevel = 2, ParentId = series.Id, Number = 5, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            MetadataJson = """{"fileScanner":{"filePaths":["E:/Audio Books/RinoZ/Chrysalis - 5 - (2024) - Enemy A[n]t the Gates"]}}""" };
        var stub = new MediaItem { Name = "Enemy A(n)t the Gates", MediaTypeId = audio.Id, HierarchyLevel = 2, ParentId = series.Id, Number = 5, IsStub = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.AddRange(real, stub);
        await _db.SaveChangesAsync();
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = stub.Id, Source = "hardcover", ExternalId = "hardcover:1184387" });
        var row = new MediaItemEnrichment { MediaItemId = real.Id, PluginId = "hardcover", ExternalId = "hardcover:1184387", Status = EnrichmentStatus.Pending, MaxRetries = 3 };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("hardcover");
        provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = "audiobooks", HierarchyLevels = 3 }]);
        provider.Setup(p => p.GetByIdAsync("hardcover:1184387", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Enemy A(n)t the Gates", ExternalId = "hardcover:1184387" });
        _registry.Setup(r => r.GetMetadataProvider("hardcover")).Returns(provider.Object);

        await _svc.EnrichPendingAsync("hardcover");

        (await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == row.Id)).Status.Should().Be(EnrichmentStatus.Completed);
        (await _db.MediaItems.AnyAsync(m => m.Id == stub.Id)).Should().BeFalse("the placeholder is the same book");
        (await _db.MediaItems.AnyAsync(m => m.Id == real.Id)).Should().BeTrue();
        (await _db.MediaExternalIds.CountAsync(e => e.ExternalId == "hardcover:1184387")).Should().Be(1);
        (await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == row.Id)).LastCompletedAt.Should().NotBeNull("the match just made must not be queued for another pass");
    }

    [Fact]
    public async Task EnrichPendingAsync_AnAuthorsAlternateNames_BecomeAliases_SoAFolderUnderAPenNameFindsThem()
    {
        var audio = await EnsureMediaTypeAsync("audiobooks");
        var author = new MediaItem { Name = "Jeremy Robinson", MediaTypeId = audio.Id, HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(author);
        await _db.SaveChangesAsync();
        _db.MediaItemAliases.Add(new MediaItemAlias { MediaItemId = author.Id, Alias = "Jeremiah Knight", Source = "merge", CreatedAt = DateTime.UtcNow });
        var row = new MediaItemEnrichment { MediaItemId = author.Id, PluginId = "hardcover", ExternalId = "hardcover:author:131566", Status = EnrichmentStatus.Pending, MaxRetries = 3 };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("hardcover");
        provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = "audiobooks", HierarchyLevels = 3 }]);
        provider.Setup(p => p.GetByIdAsync("hardcover:author:131566", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata
            {
                Title = "Jeremy Robinson", ExternalId = "hardcover:author:131566",
                AlternateNames = ["Jeremy Bishop", "jeremiah knight", "Jeremy Robinson", "", "  "],
            });
        _registry.Setup(r => r.GetMetadataProvider("hardcover")).Returns(provider.Object);

        await _svc.EnrichPendingAsync("hardcover");

        var aliases = await _db.MediaItemAliases.AsNoTracking().Where(a => a.MediaItemId == author.Id).ToListAsync();
        aliases.Select(a => a.Alias).Should().BeEquivalentTo(["Jeremiah Knight", "Jeremy Bishop"],
            "its own name and blanks are not aliases, and a name already recorded (any case) is not repeated");
        aliases.Single(a => a.Alias == "Jeremy Bishop").Source.Should().Be("plugin:hardcover");
        aliases.Single(a => a.Alias == "Jeremiah Knight").Source.Should().Be("merge", "an existing alias is left as it was");
    }

    [Fact]
    public async Task EnrichPendingAsync_ABooksAlternateNames_AreNotAliases()
    {
        var audio = await EnsureMediaTypeAsync("audiobooks");
        var author = new MediaItem { Name = "A", MediaTypeId = audio.Id, HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(author);
        await _db.SaveChangesAsync();
        var book = new MediaItem { Name = "The Book", MediaTypeId = audio.Id, HierarchyLevel = 2, ParentId = author.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(book);
        await _db.SaveChangesAsync();
        var row = new MediaItemEnrichment { MediaItemId = book.Id, PluginId = "hardcover", ExternalId = "hardcover:7", Status = EnrichmentStatus.Pending, MaxRetries = 3 };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();
        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("hardcover");
        provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = "audiobooks", HierarchyLevels = 3 }]);
        provider.Setup(p => p.GetByIdAsync("hardcover:7", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "The Book", ExternalId = "hardcover:7", AlternateNames = ["Another Title"] });
        _registry.Setup(r => r.GetMetadataProvider("hardcover")).Returns(provider.Object);

        await _svc.EnrichPendingAsync("hardcover");

        (await _db.MediaItemAliases.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task EnrichPendingAsync_ABookRefusedOnlyBecauseOfItsAudiobook_IsPutBackInTheQueue()
    {
        var books = await EnsureMediaTypeAsync("books");
        var audio = await EnsureMediaTypeAsync("audiobooks");
        var audiobook = new MediaItem { Name = "Artemis", MediaTypeId = audio.Id, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var book      = new MediaItem { Name = "Artemis", MediaTypeId = books.Id, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var dup       = new MediaItem { Name = "Artemis", MediaTypeId = books.Id, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.AddRange(audiobook, book, dup);
        await _db.SaveChangesAsync();
        var refused = new MediaItemEnrichment { MediaItemId = book.Id, PluginId = "chronicle.plugin.openlibrary", Status = EnrichmentStatus.NotFound, MaxRetries = 3,
            ErrorMessage = $"Matched external id OL1W already belongs to a different item ({audiobook.Id}, \"Artemis\") -- likely a duplicate. Not merged." };
        var genuine = new MediaItemEnrichment { MediaItemId = dup.Id, PluginId = "chronicle.plugin.openlibrary", Status = EnrichmentStatus.NotFound, MaxRetries = 3,
            ErrorMessage = $"Matched external id OL1W already belongs to a different item ({book.Id}, \"Artemis\") -- likely a duplicate. Not merged." };
        _db.MediaEnrichments.AddRange(refused, genuine);
        await _db.SaveChangesAsync();

        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.openlibrary");
        provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = "books", HierarchyLevels = 3 }]);
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ScoredCandidate>());
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.openlibrary")).Returns(provider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.openlibrary");

        // The twin was searched again (the provider found nothing, so it is NotFound for that reason now), the genuine
        // duplicate was left alone with its original message.
        ((await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == refused.Id)).ErrorMessage ?? "").Should().NotContain("already belongs");
        (await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == genuine.Id)).ErrorMessage.Should().Contain("already belongs");
    }

    /// <summary>A scanner-created artist "C+C Music Factory" against a provider candidate with a different name.</summary>
    private async Task<MediaItemEnrichment> EnrichScannerArtistAgainst(ScoredCandidate candidate)
    {
        var item = new MediaItem
        {
            Name = "C+C Music Factory",
            MediaTypeId = (await EnsureMediaTypeAsync("music")).Id,
            HierarchyLevel = 0,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            MetadataJson = """{"fileScanner":{"folderPath":"E:/Music/C+C Music Factory"}}""",
        };
        _db.MediaItems.Add(item);
        await _db.SaveChangesAsync();
        var row = new MediaItemEnrichment
        {
            MediaItemId = item.Id, PluginId = "chronicle.plugin.lastfm",
            Status = EnrichmentStatus.Pending, MaxRetries = 3,
        };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.lastfm");
        provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = "music" }]);
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate> { candidate });
        provider.Setup(p => p.GetByIdAsync(candidate.Metadata.ExternalId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(candidate.Metadata);
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.lastfm")).Returns(provider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.lastfm");
        return (await _db.MediaEnrichments.FindAsync(row.Id))!;
    }

    private static MediaMetadata CandidateMeta() =>
        new() { Title = "Music Factory Orchestra", ExternalId = "artist:Music%20Factory%20Orchestra" };

    [Fact]
    public async Task EnrichPendingAsync_AnIdentifierMatch_IsNotRejectedForANameThatDiffersByPunctuation()
    {
        var row = await EnrichScannerArtistAgainst(
            new ScoredCandidate(CandidateMeta(), 100, "musicbrainz id match") { IdentifierMatch = true });

        row.Status.Should().Be(EnrichmentStatus.Completed);
    }

    [Fact]
    public async Task EnrichPendingAsync_ANameOnlyMatchWithTooLittleOverlap_IsStillRejected_AndSaysWhy()
    {
        var row = await EnrichScannerArtistAgainst(new ScoredCandidate(CandidateMeta(), 100, "title exact"));

        row.Status.Should().Be(EnrichmentStatus.NotFound);
        row.DiagnosticsJson.Should().Contain("word overlap is under 60%")
            .And.NotContain("none met the confidence");
    }

    [Fact]
    public async Task EnrichPendingAsync_ALowScore_IsRejectedAsBelowTheThreshold_AndSaysSo()
    {
        var row = await EnrichScannerArtistAgainst(new ScoredCandidate(CandidateMeta(), 10, "weak"));

        row.Status.Should().Be(EnrichmentStatus.NotFound);
        row.DiagnosticsJson.Should().Contain("below the confidence threshold");
    }

    [Fact]
    public async Task GetEnrichmentRecordsAsync_OmitsRowForNoLongerInstalledPlugin()
    {
        // Regression test (2026-09-11): uninstalling a plugin never touches its old
        // media_enrichment rows, so a row for a plugin that's since been removed just sits
        // there forever. Without filtering by what's currently registered, the media detail
        // page rendered a permanent, unrefreshable card for it -- confirmed live with a
        // "TheTVDB" card that kept appearing on every show despite that plugin not being
        // installed in this environment at all.
        var (item, _) = await SeedItemWithStatus("thetvdb:123", EnrichmentStatus.Failed, pluginId: "chronicle.plugin.thetvdb");
        await SeedItemWithStatus("tmdb:456", EnrichmentStatus.Completed, pluginId: "chronicle.plugin.tmdb", name: item.Name);
        // SeedItemWithStatus creates a new item each call -- re-target the second row onto
        // the same item so both plugins are being asked about the one item under test.
        var secondRow = await _db.MediaEnrichments.OrderByDescending(e => e.Id).FirstAsync();
        secondRow.MediaItemId = item.Id;
        await _db.SaveChangesAsync();

        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.tmdb")).Returns(Mock.Of<IMetadataProvider>());
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.thetvdb")).Returns((IMetadataProvider?)null);

        var records = await _svc.GetEnrichmentRecordsAsync(item.Id);

        records.Should().ContainSingle();
        records[0].PluginId.Should().Be("chronicle.plugin.tmdb");
    }

    [Fact]
    public async Task EnrichPendingAsync_RemovesKnownCollectionContainer()
    {
        // Regression test for a real production bug (2026-09-05): a movie collection container
        // already has its own genuine identity from MovieCollectionService.EnsureCollectionStubsAsync
        // (a completely separate pipeline from this one) -- nothing here should ever attempt a
        // normal name-based search against it. TMDB/FanartTV happened to reject a "collection:"
        // prefixed reference on their own (wrong id format for what they expect), but nothing
        // stopped a plugin with no such check from matching some unrelated real article and
        // overwriting the collection's own correct name/art with it. Confirmed live: "The Fast
        // and the Furious" collection (real identity "The Fast and the Furious Collection") had
        // its Name overwritten with the Wikipedia article for the first film alone.
        //
        // Removed entirely, not merely marked Skipped -- per-user correction (2026-09-08), made
        // about a different but structurally identical case (SIMKL season/episode rows) and
        // extended to this one for the same reason: a row that can never become eligible has
        // nothing worth keeping a historical record of.
        var (item, status) = await SeedItemWithStatus(null, EnrichmentStatus.Pending);
        _db.MediaExternalIds.Add(new MediaExternalId
        {
            MediaItemId = item.Id, Source = "tmdb", ExternalId = "collection:9485"
        });
        await _db.SaveChangesAsync();

        var mockProvider = new Mock<IMetadataProvider>();
        mockProvider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        mockProvider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport { MediaTypeName = "music" }]);
        mockProvider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ScoredCandidate(
                new MediaMetadata { Title = "Wrong Match", ExternalId = "wikipedia:en:Wrong_Match" }, 100, "should never be called")]);
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz"))
            .Returns(mockProvider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        mockProvider.Verify(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()), Times.Never);
        var updated = await _db.MediaEnrichments.FindAsync(status.Id);
        updated.Should().BeNull("the row should be removed entirely, not left behind in any status");
    }

    [Fact]
    public async Task EnrichPendingAsync_SweepsUpRowsAPreviousBuildLeftSkippedAsCollectionContainers()
    {
        // This method used to just mark Status = Skipped instead of deleting -- this proves a
        // row already left in that now-obsolete state gets swept up and actually removed too.
        var (item, status) = await SeedItemWithStatus(null, EnrichmentStatus.Skipped);
        status.ErrorMessage = "This item is a collection container -- its identity and artwork " +
                               "come from the collection-specific pipeline, not per-item enrichment.";
        _db.MediaExternalIds.Add(new MediaExternalId
        {
            MediaItemId = item.Id, Source = "tmdb", ExternalId = "collection:9485"
        });
        await _db.SaveChangesAsync();

        var mockProvider = new Mock<IMetadataProvider>();
        mockProvider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        mockProvider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport { MediaTypeName = "music" }]);
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz"))
            .Returns(mockProvider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        var updated = await _db.MediaEnrichments.FindAsync(status.Id);
        updated.Should().BeNull();
    }

    [Fact]
    public async Task EnrichPendingAsync_RemovesHierarchyLevelThePluginDeclaresEmpty()
    {
        // Root-caused live (2026-09-08): Chronicle.Plugin.Simkl has no standalone season/episode
        // search, so it already returns [] for those immediately (no API call) -- but the row
        // sat Pending forever regardless, competing for a batch-pass slot a real rate-limit trip
        // could strand alongside genuinely enrichable items, and inflating the visible Pending
        // count. A plugin declares "nothing to offer at this level" via an EMPTY (not absent)
        // LevelFields entry for that level; such rows get REMOVED from the queue entirely (not
        // merely marked Skipped -- per-user correction the same day, once the first version of
        // this fix landed 23,638 rows in that state: "if they're not meant for SIMKL, they
        // should not be in the SIMKL queue... REMOVE them. Not skip them."), and WITHOUT ever
        // calling SearchAsync.
        var mediaType = await EnsureMediaTypeAsync("tv");
        var season = new MediaItem
        {
            Name           = "Season 1",
            MediaTypeId    = mediaType.Id,
            HierarchyLevel = 1,
            CreatedAt      = DateTime.UtcNow,
            UpdatedAt      = DateTime.UtcNow,
        };
        _db.MediaItems.Add(season);
        await _db.SaveChangesAsync();

        var row = new MediaItemEnrichment
        {
            MediaItemId = season.Id,
            PluginId    = "chronicle.plugin.simkl",
            Status      = EnrichmentStatus.Pending,
            MaxRetries  = 3,
        };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        var mockProvider = new Mock<IMetadataProvider>();
        mockProvider.Setup(p => p.PluginId).Returns("chronicle.plugin.simkl");
        mockProvider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport
            {
                MediaTypeName = "tv",
                LevelFields   = new() { [1] = [], [2] = [] },
            }]);
        mockProvider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ScoredCandidate(
                new MediaMetadata { Title = "Should never be called", ExternalId = "simkl:tv:1" }, 100, "n/a")]);
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.simkl")).Returns(mockProvider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.simkl");

        mockProvider.Verify(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()), Times.Never);
        var updated = await _db.MediaEnrichments.FindAsync(row.Id);
        updated.Should().BeNull("the row should be removed entirely, not left behind in any status");
    }

    [Fact]
    public async Task EnrichPendingAsync_SweepsUpRowsAPreviousBuildLeftSkippedForHierarchyReasons()
    {
        // This method used to just mark Status = Skipped instead of deleting -- this proves a
        // row already left in that now-obsolete state (from before this behavior changed) gets
        // swept up and actually removed too, not left behind forever as stale history.
        var mediaType = await EnsureMediaTypeAsync("tv");
        var season = new MediaItem
        {
            Name           = "Season 1",
            MediaTypeId    = mediaType.Id,
            HierarchyLevel = 1,
            CreatedAt      = DateTime.UtcNow,
            UpdatedAt      = DateTime.UtcNow,
        };
        _db.MediaItems.Add(season);
        await _db.SaveChangesAsync();

        var row = new MediaItemEnrichment
        {
            MediaItemId  = season.Id,
            PluginId     = "chronicle.plugin.simkl",
            Status       = EnrichmentStatus.Skipped,
            ErrorMessage = "'chronicle.plugin.simkl' does not support searching at hierarchy " +
                           "level 1 of media type 'tv'.",
            MaxRetries   = 3,
        };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        var mockProvider = new Mock<IMetadataProvider>();
        mockProvider.Setup(p => p.PluginId).Returns("chronicle.plugin.simkl");
        mockProvider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport
            {
                MediaTypeName = "tv",
                LevelFields   = new() { [1] = [], [2] = [] },
            }]);
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.simkl")).Returns(mockProvider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.simkl");

        var updated = await _db.MediaEnrichments.FindAsync(row.Id);
        updated.Should().BeNull();
    }

    [Fact]
    public async Task EnrichPendingAsync_StillSearchesRootLevel_WhenOnlySubLevelsAreDeclaredEmpty()
    {
        // The level check must be precise, not "this plugin declared ANY empty level for this
        // type, so skip every row of that type" -- a root-level show (HierarchyLevel 0) is
        // exactly what SIMKL's search DOES support; only levels 1/2 (season/episode) are empty.
        var mediaType = await EnsureMediaTypeAsync("tv");
        var show = new MediaItem
        {
            Name           = "Real Show",
            MediaTypeId    = mediaType.Id,
            HierarchyLevel = 0,
            CreatedAt      = DateTime.UtcNow,
            UpdatedAt      = DateTime.UtcNow,
        };
        _db.MediaItems.Add(show);
        await _db.SaveChangesAsync();

        var row = new MediaItemEnrichment
        {
            MediaItemId = show.Id,
            PluginId    = "chronicle.plugin.simkl",
            Status      = EnrichmentStatus.Pending,
            MaxRetries  = 3,
        };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        var mockProvider = new Mock<IMetadataProvider>();
        mockProvider.Setup(p => p.PluginId).Returns("chronicle.plugin.simkl");
        mockProvider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport
            {
                MediaTypeName = "tv",
                LevelFields   = new() { [1] = [], [2] = [] },
            }]);
        mockProvider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ScoredCandidate(
                new MediaMetadata { Title = "Real Show", ExternalId = "simkl:tv:1" }, 100, "exact-title")]);
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.simkl")).Returns(mockProvider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.simkl");

        mockProvider.Verify(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()), Times.Once);
        var updated = await _db.MediaEnrichments.FindAsync(row.Id);
        updated!.Status.Should().Be(EnrichmentStatus.Completed);
    }

    [Fact]
    public async Task EnrichPendingAsync_IncrementsRetryCountOnFailure()
    {
        var (item, status) = await SeedItemWithStatus(null, EnrichmentStatus.Pending);

        var mockProvider = new Mock<IMetadataProvider>();
        mockProvider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        mockProvider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport { MediaTypeName = "music" }]);
        // A genuine per-item failure -- NOT an HttpRequestException with a null status code
        // (transport-level: DNS/connection-refused/TLS) or a 429 (both special-cased to leave
        // the row Pending instead, see the two tests immediately following this one), a 404
        // (NotFound), or an InvalidOperationException (Skipped -- "plugin misconfigured", not a
        // per-item failure). A 500 falls through to the generic failure path this test covers.
        mockProvider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Internal server error.", null, System.Net.HttpStatusCode.InternalServerError));
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz"))
            .Returns(mockProvider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        var updated = await _db.MediaEnrichments.FindAsync(status.Id);
        updated!.Status.Should().Be(EnrichmentStatus.Failed);
        updated.RetryCount.Should().Be(1);
        updated.ErrorMessage.Should().Contain("Internal server error.");
    }

    [Fact]
    public async Task EnrichPendingAsync_TransportLevelNetworkError_LeavesPendingWithoutBurningRetryBudget()
    {
        // Regression test for a real production behavior change (2026-09-04, per-user request:
        // "if there is network trouble, I would rather that the pending items stay pending so we
        // don't lose the ability to scan them"): a transport-level failure (DNS, connection
        // refused, TLS -- HttpRequestException.StatusCode is null because no response was ever
        // received) must not count against RetryCount/Exhausted like a real per-item failure
        // does. Confirmed live: a brief DNS outage failed TMDB, TVMaze, and Wikipedia enrichment
        // simultaneously for the same item, each with an unrelated host but the identical error.
        var (item, status) = await SeedItemWithStatus(null, EnrichmentStatus.Pending);

        var mockProvider = new Mock<IMetadataProvider>();
        mockProvider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        mockProvider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport { MediaTypeName = "music" }]);
        mockProvider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("No such host is known."));
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz"))
            .Returns(mockProvider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        var updated = await _db.MediaEnrichments.FindAsync(status.Id);
        updated!.Status.Should().Be(EnrichmentStatus.Pending);
        updated.RetryCount.Should().Be(0);
        updated.LastAttemptedAt.Should().BeNull();
    }

    [Fact]
    public async Task EnrichPendingAsync_RateLimited_LeavesPendingWithoutBurningRetryBudget()
    {
        // Sibling of the transport-level-error test above -- a 429 is the same "not this item's
        // fault, don't burn retry budget toward Exhausted" case, just from the provider actively
        // responding rather than being unreachable.
        var (item, status) = await SeedItemWithStatus(null, EnrichmentStatus.Pending);

        var mockProvider = new Mock<IMetadataProvider>();
        mockProvider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        mockProvider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport { MediaTypeName = "music" }]);
        mockProvider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Too many requests.", null, System.Net.HttpStatusCode.TooManyRequests));
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz"))
            .Returns(mockProvider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        var updated = await _db.MediaEnrichments.FindAsync(status.Id);
        updated!.Status.Should().Be(EnrichmentStatus.Pending);
        updated.RetryCount.Should().Be(0);
        updated.LastAttemptedAt.Should().BeNull();
    }


    // ── The queue keeps running until nothing is pending (owner, 2026-11-16) ──

    private Mock<IMetadataProvider> MusicSearchProvider(Func<MediaSearchContext, int, ScoredCandidate[]> answer)
    {
        var calls = 0;
        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = "music" }]);
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .Returns((MediaSearchContext c, CancellationToken _) =>
            {
                Interlocked.Increment(ref _searches);
                return Task.FromResult<IReadOnlyList<ScoredCandidate>>(answer(c, ++calls));
            });
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz")).Returns(provider.Object);
        return provider;
    }

    private static ScoredCandidate[] Found(string title) =>
        [new ScoredCandidate(new MediaMetadata { Title = title, ExternalId = "artist:" + title }, 95, "test")];

    private static HttpRequestException RateLimited(TimeSpan? retryAfter = null)
    {
        var ex = new HttpRequestException("Too many requests.", null, System.Net.HttpStatusCode.TooManyRequests);
        if (retryAfter is { } after) ex.Data["RetryAfter"] = after;     // how a plugin says how long the provider asked for
        return ex;
    }

    private int _searches;

    [Fact]
    public async Task EnrichPendingAsync_AProviderThatStopsAnsweringIsWaitedFor_AndTheQueueCarriesOn()
    {
        // It used to END the plugin's run at the first rate limit or lost connection, leaving everything else pending until the next
        // scheduled run. Now the queue waits (a minute, then doubling) and goes on from the same item.
        var (_, row) = await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Radiohead");
        MusicSearchProvider((c, n) => n <= 3 + 3 ? throw RateLimited() : Found("Radiohead"));

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        (await _db.MediaEnrichments.FindAsync(row.Id))!.Status.Should().Be(EnrichmentStatus.Completed);
        _waits.Should().Equal(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120));
    }

    [Fact]
    public async Task EnrichPendingAsync_AnItemThatKeepsPausing_IsMovedPast_AndEveryOtherItemIsStillEnriched()
    {
        // One item whose lookups always fail must not hold the queue: the run goes on to the others, then leaves it for the next run.
        var (_, poison) = await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Poison");
        var (_, fine1) = await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Fine One");
        var (_, fine2) = await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Fine Two");
        MusicSearchProvider((c, n) => c.Name.Contains("poison", StringComparison.OrdinalIgnoreCase)
            ? throw RateLimited()
            : Found(c.Name));

        var run = _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");
        (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)))).Should().BeSameAs(run, "the run ends when only the problem item is left");
        await run;

        (await _db.MediaEnrichments.FindAsync(fine1.Id))!.Status.Should().Be(EnrichmentStatus.Completed);
        (await _db.MediaEnrichments.FindAsync(fine2.Id))!.Status.Should().Be(EnrichmentStatus.Completed);
        var left = (await _db.MediaEnrichments.FindAsync(poison.Id))!;
        left.Status.Should().Be(EnrichmentStatus.Pending);      // left for the next run, not failed
        left.RetryCount.Should().Be(0);                          // and no retry spent on it
    }

    [Fact]
    public async Task EnrichPendingAsync_AProviderThatNeverReturns_EndsTheRunOnlyAfterTheWholeOutageAllowance()
    {
        // Several items, so it is the connection and not one item: the queue waits as long as it takes.
        var rows = new List<MediaItemEnrichment>();
        foreach (var name in new[] { "One", "Two", "Three", "Four" })
            rows.Add((await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: name)).Item2);
        MusicSearchProvider((c, n) => throw RateLimited());

        var run = _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");
        (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)))).Should().BeSameAs(run, "even a dead provider must not hold the task forever");
        await run;

        // It waited the full twelve hours (60 s doubling, no single wait over fifteen minutes) before giving up; every item is untouched.
        _waits.Aggregate(TimeSpan.Zero, (a, b) => a + b).Should().BeGreaterThanOrEqualTo(TimeSpan.FromHours(12));
        _waits.Max().Should().Be(TimeSpan.FromMinutes(15));
        foreach (var r in rows)
        {
            var left = (await _db.MediaEnrichments.FindAsync(r.Id))!;
            left.Status.Should().Be(EnrichmentStatus.Pending);
            left.RetryCount.Should().Be(0);
        }
    }

    [Fact]
    public async Task EnrichPendingAsync_ADeadProvider_IsProbedOncePerWait_NotOncePerItem()
    {
        // Thirty items and a provider that does not answer: the queue must not try each item in turn (that would hammer a service
        // that is already down); once three different items in a row get no answer it waits and probes again, one item per wait.
        for (var i = 0; i < 30; i++) await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Item " + i);
        MusicSearchProvider((c, n) => throw RateLimited());

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        var attempts = _searches / 3;      // the host's own guard makes three calls per attempt
        attempts.Should().BeLessThanOrEqualTo(_waits.Count + 6, "about one attempt per wait, plus the first few items");
    }

    [Fact]
    public async Task EnrichPendingAsync_ASingleItemThatNeverAnswers_IsLeftForTheNextRun_NotWaitedForTwelveHours()
    {
        var (_, row) = await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Radiohead");
        MusicSearchProvider((c, n) => throw RateLimited());

        var run = _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");
        (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)))).Should().BeSameAs(run);
        await run;

        // With one item there is no telling an outage from a bad item, so it goes to the back of the queue three times and is then left
        // for the next scheduled run: a few minutes of waiting, not half a day.
        _waits.Aggregate(TimeSpan.Zero, (a, b) => a + b).Should().BeLessThan(TimeSpan.FromHours(1));
        var left = (await _db.MediaEnrichments.FindAsync(row.Id))!;
        left.Status.Should().Be(EnrichmentStatus.Pending);
        left.RetryCount.Should().Be(0);
    }

    [Fact]
    public async Task EnrichPendingAsync_AWaitLongerThanAFewMinutesForOneItem_SendsItToTheBackOfTheQueue_AndDoesTheRestFirst()
    {
        // The provider tells us to wait half an hour for ONE item. The queue does not sit there: it goes on with every other item.
        var (_, held) = await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Held");
        var (_, fine1) = await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Fine One");
        var (_, fine2) = await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Fine Two");
        MusicSearchProvider((c, n) => c.Name.Contains("held", StringComparison.OrdinalIgnoreCase)
            ? throw RateLimited(TimeSpan.FromMinutes(30))
            : Found(c.Name));

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        (await _db.MediaEnrichments.FindAsync(fine1.Id))!.Status.Should().Be(EnrichmentStatus.Completed);
        (await _db.MediaEnrichments.FindAsync(fine2.Id))!.Status.Should().Be(EnrichmentStatus.Completed);
        var left = (await _db.MediaEnrichments.FindAsync(held.Id))!;
        left.Status.Should().Be(EnrichmentStatus.Pending);       // left for a later run
        left.RetryCount.Should().Be(0);
        // The long wait is only ever taken once nothing else is left to do: both other items were finished before the queue first waited.
        _waits.Should().NotBeEmpty();
        _waits.Should().OnlyContain(w => w >= TimeSpan.FromMinutes(29.9) && w <= TimeSpan.FromMinutes(30), "what the provider asked for (less the moments already spent), and no shorter wait before it");
        _completedWhenWaiting.Should().OnlyContain(n => n == 2, "the queue did the rest of its work before it waited");
    }

    [Fact]
    public async Task EnrichPendingAsync_AProvidersOwnLongWait_IsHonoured_WhenItIsTheWholeConnection()
    {
        // Every item is told to wait twenty minutes: that is the connection, so the queue waits at least that long, once, and not per item.
        for (var i = 0; i < 6; i++) await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Item " + i);
        MusicSearchProvider((c, n) => throw RateLimited(TimeSpan.FromMinutes(20)));

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        _waits.Should().NotBeEmpty();
        _waits.Should().OnlyContain(w => w >= TimeSpan.FromMinutes(20), "the provider asked for twenty minutes and is given them, with no shorter wait");
    }

    [Fact]
    public async Task EnrichPendingAsync_AProviderOutOfRequestsUntilTomorrow_IsWaitedForInFull_AndTheRunFinishesTheQueue()
    {
        // A daily quota that runs out mid-morning is back at midnight, sixteen hours on: longer than the twelve-hour outage allowance.
        // That is not an outage. The queue pauses the whole time the provider asked for and then finishes every item in the same run.
        var rows = new List<MediaItemEnrichment>();
        foreach (var name in new[] { "One", "Two", "Three", "Four" })
            rows.Add((await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: name)).Item2);
        MusicSearchProvider((c, n) => _waits.Count == 0 ? throw RateLimited(TimeSpan.FromHours(16)) : Found(c.Name));

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        foreach (var r in rows)
            (await _db.MediaEnrichments.FindAsync(r.Id))!.Status.Should().Be(EnrichmentStatus.Completed);
        _waits.Aggregate(TimeSpan.Zero, (a, b) => a + b).Should().BeGreaterThanOrEqualTo(TimeSpan.FromHours(15.9));
    }

    [Fact]
    public async Task EnrichPendingAsync_AProviderThatRefusesForDaysOnEnd_EndsTheRun_NotWaitedForForever()
    {
        // Out of requests is waited out however long a day takes; a provider that still has not answered once after a week is not
        // out of requests, it is broken (a revoked key, say), and the run ends so the schedule and the notices can take over.
        for (var i = 0; i < 4; i++) await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Item " + i);
        MusicSearchProvider((c, n) => throw RateLimited(TimeSpan.FromHours(20)));

        var run = _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");
        (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)))).Should().BeSameAs(run);
        await run;

        _waits.Aggregate(TimeSpan.Zero, (a, b) => a + b).Should().BeGreaterThanOrEqualTo(TimeSpan.FromDays(7));
    }

    [Fact]
    public async Task EnrichPendingAsync_AProblemItemThatFailsOutright_DoesNotStopTheNextOne()
    {
        // An ordinary per-item failure: marked Failed (a retry spent), and the queue goes on to the next item.
        var (_, bad) = await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Broken");
        var (_, good) = await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Fine");
        MusicSearchProvider((c, n) => c.Name.Contains("broken", StringComparison.OrdinalIgnoreCase)
            ? throw new HttpRequestException("Internal server error.", null, System.Net.HttpStatusCode.InternalServerError)
            : Found(c.Name));

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        (await _db.MediaEnrichments.FindAsync(bad.Id))!.Status.Should().Be(EnrichmentStatus.Failed);
        (await _db.MediaEnrichments.FindAsync(good.Id))!.Status.Should().Be(EnrichmentStatus.Completed);
    }

    [Fact]
    public async Task ResyncAllForPluginAsync_WaitsForAProviderThatStopsAnswering_InsteadOfEndingAtTheFirstPause()
    {
        // It used to end the whole task at the first pause, and the next run began again from the first item.
        var (item, _) = await SeedItemWithStatus(null, EnrichmentStatus.Completed, name: "Radiohead");
        _db.UserLibraries.Add(new UserLibrary { UserId = _user.Id, MediaItemId = item.Id, Status = LibraryStatus.Unwatched, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await _db.SaveChangesAsync();
        var searches = MusicSearchProvider((c, n) => n <= 3 + 3 ? throw RateLimited() : Found("Radiohead"));
        _registry.Setup(r => r.GetMetadataProviderEntries()).Returns([("chronicle.plugin.musicbrainz", searches.Object, (string?)null)]);

        await _svc.ResyncAllForPluginAsync("chronicle.plugin.musicbrainz");

        _waits.Should().Equal(TimeSpan.FromSeconds(60));       // one short wait; the second pause sends the item to the back and the next go succeeds
        searches.Verify(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()), Times.AtLeast(3));
    }

    [Fact]
    public async Task EnrichPendingAsync_SetsExhaustedWhenRetriesExceeded()
    {
        var (item, status) = await SeedItemWithStatus(null, EnrichmentStatus.Failed, retryCount: 2, maxRetries: 3);

        var mockProvider = new Mock<IMetadataProvider>();
        mockProvider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        mockProvider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport { MediaTypeName = "music" }]);
        mockProvider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("Still broken"));
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz"))
            .Returns(mockProvider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        var updated = await _db.MediaEnrichments.FindAsync(status.Id);
        updated!.Status.Should().Be(EnrichmentStatus.Exhausted);
        updated.RetryCount.Should().Be(3);
    }

    // ── ResolveItemConcurrency: per-user request (2026-08-30) "is it possible to have
    // multiple instances or threads working against each one?" -- plugin-declared (not
    // hardcoded) enrichment concurrency, read from PluginManifest.MaxEnrichmentConcurrency.

    [Fact]
    public void ResolveItemConcurrency_PluginDeclaresHigherValue_ReturnsIt()
    {
        var manifests = new[]
        {
            new PluginManifest { PluginId = "chronicle.plugin.tmdb", MaxEnrichmentConcurrency = 8 },
            new PluginManifest { PluginId = "chronicle.plugin.wikipedia", MaxEnrichmentConcurrency = 1 },
        };

        MetadataEnrichmentService.ResolveItemConcurrency(manifests, "chronicle.plugin.tmdb")
            .Should().Be(8);
    }

    [Fact]
    public void ResolveItemConcurrency_PluginNotDeclared_DefaultsToOne()
    {
        // Wikipedia's own manifest never sets max_enrichment_concurrency -- its default C#
        // property value (1) applies, matching today's existing strictly-sequential behaviour.
        var manifests = new[]
        {
            new PluginManifest { PluginId = "chronicle.plugin.wikipedia" },
        };

        MetadataEnrichmentService.ResolveItemConcurrency(manifests, "chronicle.plugin.wikipedia")
            .Should().Be(1);
    }

    [Fact]
    public void ResolveItemConcurrency_PluginNotFoundAtAll_DefaultsToOne()
    {
        MetadataEnrichmentService.ResolveItemConcurrency([], "chronicle.plugin.unknown")
            .Should().Be(1);
    }

    [Fact]
    public void ResolveItemConcurrency_PluginIdMatchIsCaseInsensitive()
    {
        var manifests = new[]
        {
            new PluginManifest { PluginId = "Chronicle.Plugin.TMDB", MaxEnrichmentConcurrency = 8 },
        };

        MetadataEnrichmentService.ResolveItemConcurrency(manifests, "chronicle.plugin.tmdb")
            .Should().Be(8);
    }

    [Fact]
    public void ResolveItemConcurrency_NeverReturnsLessThanOne()
    {
        // A malformed/malicious manifest (e.g. max_enrichment_concurrency: 0 or negative)
        // must never disable enrichment entirely or throw when used to size a SemaphoreSlim.
        var manifests = new[]
        {
            new PluginManifest { PluginId = "chronicle.plugin.bad", MaxEnrichmentConcurrency = 0 },
        };

        MetadataEnrichmentService.ResolveItemConcurrency(manifests, "chronicle.plugin.bad")
            .Should().Be(1);
    }

    // ── Consolidation regression tests: the batch path (EnrichPendingAsync) and the
    // single-item path (EnrichItemAsync/Fix Match) now share one implementation. These
    // guard the safety checks that previously existed only on the single-item path and
    // were silently absent from the batch/scheduled path.

    [Fact]
    public async Task EnrichPendingAsync_RejectsLowConfidenceCandidate_LeavesNotFound()
    {
        // Prior to consolidation, the batch path applied NO confidence threshold at all —
        // it accepted whatever scored highest, even a near-zero-score garbage candidate.
        var (item, status) = await SeedItemWithStatus(null, EnrichmentStatus.Pending, name: "Some Obscure Thing");

        var provider = SetupProvider("chronicle.plugin.musicbrainz", "music");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ScoredCandidate(
                    new MediaMetadata { Title = "Unrelated Result", ExternalId = "artist:zzz" },
                    Score: 10, ScoreReason: "barely matches")
            ]);

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        var updated = await _db.MediaEnrichments.FindAsync(status.Id);
        updated!.Status.Should().Be(EnrichmentStatus.NotFound);
        provider.Verify(p => p.GetByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnrichPendingAsync_RejectsFanEditTitleMismatch_LeavesNotFound()
    {
        // The original bug this whole project started from: a fan-edit stub whose name
        // includes a subtitle ("Alien - Darksteel Cut") getting silently identified as the
        // canonical movie ("Alien") because the title search matched on the first word.
        // This guard existed only on the single-item path before consolidation — the
        // scheduled/batch pass (what actually runs unattended) had no such protection.
        var mt = new MediaType
        {
            Name = "fanedits", DisplayName = "Fan Edits", HierarchyLevels = 1,
            HierarchyLabels = "Edit", InteractionVerb = "watched", ProgressUnit = "edits"
        };
        _db.MediaTypes.Add(mt);
        await _db.SaveChangesAsync();

        var item = new MediaItem
        {
            Name = "Alien - Darksteel Cut (2023)",
            MediaTypeId = mt.Id,
            HierarchyLevel = 0,
            MetadataJson = "{\"fileScanner\":{\"filePaths\":[\"E:/Movies/Alien - Darksteel Cut (2023)/file.mkv\"]}}",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(item);
        await _db.SaveChangesAsync();
        var row = new MediaItemEnrichment
        {
            MediaItemId = item.Id, PluginId = "chronicle.plugin.tmdb",
            Status = EnrichmentStatus.Pending, MaxRetries = 3,
        };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        var provider = SetupProvider("chronicle.plugin.tmdb", "fanedits");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ScoredCandidate(
                    new MediaMetadata { Title = "Alien", Year = 1979, ExternalId = "movie:348" },
                    Score: 90, ScoreReason: "title contains, high confidence")
            ]);

        await _svc.EnrichPendingAsync("chronicle.plugin.tmdb");

        var updated = await _db.MediaEnrichments.FindAsync(row.Id);
        updated!.Status.Should().Be(EnrichmentStatus.NotFound);
        provider.Verify(p => p.GetByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnrichPendingAsync_AcceptsHighConfidenceRealTitleMatch()
    {
        // Sanity counterpart to the two rejection tests above — a genuine match with a
        // real title (no fan-edit subtitle) and a high score must still go through.
        var mt = new MediaType
        {
            Name = "fanedits", DisplayName = "Fan Edits", HierarchyLevels = 1,
            HierarchyLabels = "Edit", InteractionVerb = "watched", ProgressUnit = "edits"
        };
        _db.MediaTypes.Add(mt);
        await _db.SaveChangesAsync();

        var item = new MediaItem
        {
            Name = "Alien (1979)",
            MediaTypeId = mt.Id,
            HierarchyLevel = 0,
            MetadataJson = "{\"fileScanner\":{\"filePaths\":[\"E:/Movies/Alien (1979)/file.mkv\"]}}",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(item);
        await _db.SaveChangesAsync();
        var row = new MediaItemEnrichment
        {
            MediaItemId = item.Id, PluginId = "chronicle.plugin.tmdb",
            Status = EnrichmentStatus.Pending, MaxRetries = 3,
        };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        var provider = SetupProvider("chronicle.plugin.tmdb", "fanedits");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ScoredCandidate(
                    new MediaMetadata { Title = "Alien", Year = 1979, ExternalId = "movie:348" },
                    Score: 90, ScoreReason: "title exact, year exact")
            ]);
        provider.Setup(p => p.GetByIdAsync("movie:348", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Alien", Year = 1979, ExternalId = "movie:348" });

        await _svc.EnrichPendingAsync("chronicle.plugin.tmdb");

        var updated = await _db.MediaEnrichments.FindAsync(row.Id);
        updated!.Status.Should().Be(EnrichmentStatus.Completed);
        updated.ExternalId.Should().Be("movie:348");
    }

    [Fact]
    public async Task ResetAsync_Single_ResetsToPending()
    {
        var (item, status) = await SeedItemWithStatus(null, EnrichmentStatus.Exhausted, retryCount: 3);

        await _svc.ResetAsync("chronicle.plugin.musicbrainz", ResetScope.Single, item.Id);

        var updated = await _db.MediaEnrichments.FindAsync(status.Id);
        updated!.Status.Should().Be(EnrichmentStatus.Pending);
        updated.RetryCount.Should().Be(0);
        updated.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task SkipAsync_SetsSkippedStatus()
    {
        var (item, status) = await SeedItemWithStatus(null, EnrichmentStatus.Pending);

        await _svc.SkipAsync(item.Id, "chronicle.plugin.musicbrainz");

        var updated = await _db.MediaEnrichments.FindAsync(status.Id);
        updated!.Status.Should().Be(EnrichmentStatus.Skipped);
    }

    [Fact]
    public async Task SeedEnrichmentRowsFromExternalIdsAsync_NeverSeedsOrKeepsAHierarchyLevelThePluginDeclaresEmpty()
    {
        // Root-caused live (2026-09-08): EnrichPendingAsync's own RemoveHierarchyUnsupportedPendingAsync
        // correctly removes these rows on its own pass, but SeedEnrichmentRowsFromExternalIdsAsync
        // (Phase 3) runs on EVERY API startup (PluginHostService) and had no idea LevelFields
        // existed -- it recreated the exact rows the other method had just removed, so the
        // chronicle.plugin.simkl queue was reported back up to 29,656 pending items after two
        // routine restarts. This asserts BOTH halves of that regression at once: a pre-existing
        // stale row for this level gets pruned (Phase 3b), and no new one gets seeded (Phase 3)
        // in the very same call.
        var mediaType = await EnsureMediaTypeAsync("tv");
        var season = new MediaItem
        {
            Name = "Season 1", MediaTypeId = mediaType.Id, HierarchyLevel = 1,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(season);
        await _db.SaveChangesAsync();

        // Stale row seeded before this fix existed -- must be pruned, not left behind.
        _db.MediaEnrichments.Add(new MediaItemEnrichment
        {
            MediaItemId = season.Id, PluginId = "chronicle.plugin.simkl",
            Status = EnrichmentStatus.Pending, MaxRetries = 3,
        });

        // A genuinely new external-id candidate is needed so Phase 1's own "nothing new to seed"
        // early-out doesn't skip the whole method (and Phases 2/3/3b, where this fix lives) before
        // it even gets to look at the season row above -- unrelated to what's under test here.
        _db.Plugins.Add(new Chronicle.Core.Models.Plugin
        {
            PluginId = "chronicle.plugin.simkl", Name = "SIMKL", Author = "Test", Version = "1.0.0",
            DllPath = "/fake/path.dll", IsEnabled = true, InstalledAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        var show = new MediaItem
        {
            Name = "Real Show", MediaTypeId = mediaType.Id, HierarchyLevel = 0,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(show);
        await _db.SaveChangesAsync();
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = show.Id, Source = "simkl", ExternalId = "simkl:tv:999" });
        await _db.SaveChangesAsync();

        var mockProvider = new Mock<IMetadataProvider>();
        mockProvider.Setup(p => p.PluginId).Returns("chronicle.plugin.simkl");
        mockProvider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport { MediaTypeName = "tv", LevelFields = new() { [1] = [], [2] = [] } }]);
        _registry.Setup(r => r.GetMetadataProviderEntries())
            .Returns(new List<(string, IMetadataProvider, string?)> { ("chronicle.plugin.simkl", mockProvider.Object, null) });

        await _svc.SeedEnrichmentRowsFromExternalIdsAsync();

        var row = await _db.MediaEnrichments
            .FirstOrDefaultAsync(e => e.MediaItemId == season.Id && e.PluginId == "chronicle.plugin.simkl");
        row.Should().BeNull("a hierarchy level the plugin declares empty must never have a queued row, seeded here or left over from before");
    }

    [Fact]
    public async Task SeedEnrichmentRowsFromExternalIdsAsync_NeverSeedsOrKeepsAKnownCollectionContainer()
    {
        // Same regression, for the other exclusion Phase 3 was missing: a collection container
        // (identified by its own "collection:" external id) has its identity/artwork come from
        // MovieCollectionService.EnsureCollectionStubsAsync, not per-item enrichment -- but
        // Phase 3 iterated every MediaItem of a supported type with no such check at all.
        var mediaType = await EnsureMediaTypeAsync("movie");
        var container = new MediaItem
        {
            Name = "Toy Story Collection", MediaTypeId = mediaType.Id, HierarchyLevel = 0,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(container);
        await _db.SaveChangesAsync();
        _db.MediaExternalIds.Add(new MediaExternalId
        {
            MediaItemId = container.Id, Source = "tmdb", ExternalId = "collection:9485"
        });
        _db.MediaEnrichments.Add(new MediaItemEnrichment
        {
            MediaItemId = container.Id, PluginId = "chronicle.plugin.musicbrainz",
            Status = EnrichmentStatus.Pending, MaxRetries = 3,
        });

        // A genuinely new external-id candidate is needed so Phase 1's own "nothing new to seed"
        // early-out doesn't skip the whole method (and Phases 2/3/3b, where this fix lives) before
        // it even gets to look at the container row above -- unrelated to what's under test here.
        _db.Plugins.Add(new Chronicle.Core.Models.Plugin
        {
            PluginId = "chronicle.plugin.musicbrainz", Name = "MusicBrainz", Author = "Test", Version = "1.0.0",
            DllPath = "/fake/path.dll", IsEnabled = true, InstalledAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        var realMovie = new MediaItem
        {
            Name = "Real Movie", MediaTypeId = mediaType.Id, HierarchyLevel = 0,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(realMovie);
        await _db.SaveChangesAsync();
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = realMovie.Id, Source = "musicbrainz", ExternalId = "musicbrainz:release-group:xyz" });
        await _db.SaveChangesAsync();

        var mockProvider = new Mock<IMetadataProvider>();
        mockProvider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        mockProvider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport { MediaTypeName = "movie" }]);
        _registry.Setup(r => r.GetMetadataProviderEntries())
            .Returns(new List<(string, IMetadataProvider, string?)> { ("chronicle.plugin.musicbrainz", mockProvider.Object, null) });

        await _svc.SeedEnrichmentRowsFromExternalIdsAsync();

        var row = await _db.MediaEnrichments
            .FirstOrDefaultAsync(e => e.MediaItemId == container.Id && e.PluginId == "chronicle.plugin.musicbrainz");
        row.Should().BeNull("a known collection container must never have a queued enrichment row, seeded here or left over from before");
    }

    [Fact]
    public async Task SeedEnrichmentRowsFromExternalIdsAsync_NeverCreatesTheRowsPhase3bWouldPruneAgain()
    {
        // Every restart created ~11,000 Pending rows from external ids (a collection container's "tmdb" id, an episode level
        // the plugin declares empty) and Phase 3b deleted the very same rows a minute later: ~22,000 writes into a
        // 1.5M-row table per restart, with the write lock held. Phase 1 now applies the same exclusions, so such rows are
        // never inserted at all -- asserted by watching the inserts, since the end state is the same either way.
        var movie = await EnsureMediaTypeAsync("movie");
        var tv = await EnsureMediaTypeAsync("tv");
        _db.Plugins.Add(new Chronicle.Core.Models.Plugin
        {
            PluginId = "chronicle.plugin.simkl", Name = "SIMKL", Author = "Test", Version = "1.0.0",
            DllPath = "/fake/path.dll", IsEnabled = true, InstalledAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        MediaItem Item(string name, MediaType type, int level) => new()
        {
            Name = name, MediaTypeId = type.Id, HierarchyLevel = level, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        var container = Item("Toy Story Collection", movie, 0);
        var realMovie = Item("Real Movie", movie, 0);
        var season = Item("Season 1", tv, 1);
        var episode = Item("Episode 1", tv, 2);
        _db.MediaItems.AddRange(container, realMovie, season, episode);
        await _db.SaveChangesAsync();
        _db.MediaExternalIds.AddRange(
            new MediaExternalId { MediaItemId = container.Id, Source = "simkl", ExternalId = "collection:9485" },
            new MediaExternalId { MediaItemId = realMovie.Id, Source = "simkl", ExternalId = "simkl:movie:1" },
            new MediaExternalId { MediaItemId = season.Id, Source = "simkl", ExternalId = "simkl:tv:2:1" },
            new MediaExternalId { MediaItemId = episode.Id, Source = "simkl", ExternalId = "simkl:tv:2:1:1" });
        await _db.SaveChangesAsync();

        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.simkl");
        provider.Setup(p => p.GetSupportedMediaTypes()).Returns(
        [
            new MediaTypeSupport { MediaTypeName = "movie" },
            new MediaTypeSupport { MediaTypeName = "tv", LevelFields = new() { [1] = [] } },   // seasons: nothing to fetch
        ]);
        _registry.Setup(r => r.GetMetadataProviderEntries())
            .Returns(new List<(string, IMetadataProvider, string?)> { ("chronicle.plugin.simkl", provider.Object, null) });

        var inserted = new List<int>();
        _db.SavingChanges += (_, _) => inserted.AddRange(
            _db.ChangeTracker.Entries<MediaItemEnrichment>().Where(e => e.State == EntityState.Added).Select(e => e.Entity.MediaItemId));

        await _svc.SeedEnrichmentRowsFromExternalIdsAsync();

        inserted.Should().Contain(realMovie.Id).And.Contain(episode.Id);          // what should be queued is
        inserted.Should().NotContain(container.Id, "a collection container never has a queued row");
        inserted.Should().NotContain(season.Id, "a level the plugin declares empty never has a queued row");
    }

    [Theory]
    [InlineData("""{"chronicle.plugin.tmdb":{"title":"x"}}""", "chronicle.plugin.tmdb", true)]
    [InlineData("""{"other":1,"tmdb":{"title":"x"}}""", "chronicle.plugin.tmdb", true)]              // short-form key written by older code
    [InlineData("""{"a":{"chronicle.plugin.tmdb":1}}""", "chronicle.plugin.tmdb", false)]            // nested is not top level
    [InlineData("""{"a":[1,2,{"tmdb":3}],"b":"tmdb"}""", "chronicle.plugin.tmdb", false)]
    [InlineData("""{"b":{"deep":{"deeper":[1,{"x":2}]}},"chronicle.plugin.tmdb":null}""", "chronicle.plugin.tmdb", true)]   // skips whole values
    [InlineData("{}", "chronicle.plugin.tmdb", false)]
    [InlineData("[]", "chronicle.plugin.tmdb", false)]
    [InlineData("not json", "chronicle.plugin.tmdb", false)]
    [InlineData("""{"chronicle.plugin.tmdb":""", "chronicle.plugin.tmdb", false)]                    // truncated
    [InlineData("""{"chronicle.plugin.tmdb":{}} trailing""", "chronicle.plugin.tmdb", false)]        // garbage after the object
    [InlineData("""{"chronicle.plugin.tmdb":{},"b":""", "chronicle.plugin.tmdb", false)]              // key first, damage later
    [InlineData("", "chronicle.plugin.tmdb", false)]
    [InlineData(null, "chronicle.plugin.tmdb", false)]
    [InlineData("""{"hardcover":{}}""", "hardcover", true)]                                           // a plugin id with no dot
    public void HasPluginDataInJson_LooksOnlyAtTheTopLevelKeys(string? json, string pluginId, bool expected) =>
        MetadataEnrichmentService.HasPluginDataInJson(json, pluginId).Should().Be(expected);

    [Fact]
    public void TheEnrichmentKeySet_ComparesPluginIdsCaseInsensitively_AndKeepsItemsApart()
    {
        var set = new MetadataEnrichmentService.EnrichmentKeySet();
        set.Add(7, "Chronicle.Plugin.TMDB").Should().BeTrue();

        set.Add(7, "chronicle.plugin.tmdb").Should().BeFalse();               // the same pair
        set.Contains(7, "CHRONICLE.PLUGIN.TMDB").Should().BeTrue();
        set.Contains(8, "chronicle.plugin.tmdb").Should().BeFalse();          // another item
        set.Contains(7, "chronicle.plugin.simkl").Should().BeFalse();         // another plugin
        set.Add(int.MaxValue, "x").Should().BeTrue();
        set.Contains(int.MaxValue, "x").Should().BeTrue();
        set.Count.Should().Be(2);
    }

    [Fact]
    public async Task SeedEnrichmentRowsFromExternalIdsAsync_ResetsCompletedRowsWithNoPluginData_AcrossPages()
    {
        // The "stuck rows" repair now reads a thousand rows at a time instead of every row at once; rows on both sides of
        // a page boundary (and several pages in) must still be found.
        var type = await EnsureMediaTypeAsync("movie");
        _db.Plugins.Add(new Chronicle.Core.Models.Plugin
        {
            PluginId = "chronicle.plugin.tmdb", Name = "TMDB", Author = "Test", Version = "1.0.0",
            DllPath = "/fake/path.dll", IsEnabled = true, InstalledAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        var withData = new List<MediaItemEnrichment>();
        var wiped = new List<MediaItemEnrichment>();
        for (var i = 0; i < 2300; i++)
        {
            var has = i % 7 != 0;
            var item = new MediaItem
            {
                Name = "M" + i, MediaTypeId = type.Id, HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                MetadataJson = has ? """{"chronicle.plugin.tmdb":{"title":"x"}}""" : """{"fileScanner":{}}""",
            };
            _db.MediaItems.Add(item);
            var row = new MediaItemEnrichment { MediaItem = item, PluginId = "chronicle.plugin.tmdb", Status = EnrichmentStatus.Completed, MaxRetries = 3 };
            _db.MediaEnrichments.Add(row);
            (has ? withData : wiped).Add(row);
        }
        // one new external id so Phase 1 does not return before the repair pass
        var extra = new MediaItem { Name = "Extra", MediaTypeId = type.Id, HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(extra);
        await _db.SaveChangesAsync();
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = extra.Id, Source = "tmdb", ExternalId = "tmdb:movie:1" });
        await _db.SaveChangesAsync();
        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.tmdb");
        provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = "movie" }]);
        _registry.Setup(r => r.GetMetadataProviderEntries())
            .Returns(new List<(string, IMetadataProvider, string?)> { ("chronicle.plugin.tmdb", provider.Object, null) });

        await _svc.SeedEnrichmentRowsFromExternalIdsAsync();

        _db.ChangeTracker.Clear();
        var statuses = await _db.MediaEnrichments.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.Status);
        wiped.Should().OnlyContain(r => statuses[r.Id] == EnrichmentStatus.Pending);          // every wiped row, on every page
        withData.Should().OnlyContain(r => statuses[r.Id] == EnrichmentStatus.Completed);     // none of the others
    }

    [Fact]
    public async Task EnrichPendingAsync_DoesNotTreatAThreeLevelAuthorAsACollectionContainer()
    {
        // Root-caused live (2026-09-28): "audiobooks" carries SupportsCollections=true (for its
        // own SERIES-level grouping, mirrored by BookSeriesService) but is a 3-level
        // Author -> Series -> Book type, not a flat "movies"-shaped one. The collection-container
        // exclusion (both here and in GetCollectionContainerIdsForExclusionAsync) used to catch
        // ANY level-0 SupportsCollections item with children, wrongly netting a real audiobook
        // AUTHOR alongside genuine flat collection containers -- Isaac Asimov had zero Hardcover
        // enrichment despite the plugin supporting author lookups, purely for having series
        // children. HierarchyLevels == 1 now narrows the exclusion to genuinely flat types, so
        // this author's own Pending row must survive and actually be attempted.
        var mt = new MediaType
        {
            Name = "audiobooks", DisplayName = "Audiobooks", HierarchyLevels = 3,
            HierarchyLabels = "Author,Series,Book", InteractionVerb = "listened", ProgressUnit = "chapters",
            SupportsCollections = true,
        };
        _db.MediaTypes.Add(mt);
        await _db.SaveChangesAsync();

        var author = new MediaItem
        {
            Name = "Isaac Asimov", MediaTypeId = mt.Id, HierarchyLevel = 0,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(author);
        await _db.SaveChangesAsync();
        var series = new MediaItem
        {
            Name = "Foundation", MediaTypeId = mt.Id, HierarchyLevel = 1, ParentId = author.Id,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(series);
        await _db.SaveChangesAsync();

        var row = new MediaItemEnrichment
        {
            MediaItemId = author.Id, PluginId = "chronicle.plugin.hardcover",
            Status = EnrichmentStatus.Pending, MaxRetries = 3,
        };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        var provider = SetupProvider("chronicle.plugin.hardcover", "audiobooks");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ScoredCandidate(
                    new MediaMetadata { Title = "Isaac Asimov", ExternalId = "hardcover:author:1" },
                    Score: 90, ScoreReason: "author name exact")
            ]);
        provider.Setup(p => p.GetByIdAsync("hardcover:author:1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Isaac Asimov", ExternalId = "hardcover:author:1" });

        await _svc.EnrichPendingAsync("chronicle.plugin.hardcover");

        provider.Verify(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce,
            "a real author with an identity of its own must still be searched, not silently excluded as a collection container");
        var updated = await _db.MediaEnrichments.FindAsync(row.Id);
        updated.Should().NotBeNull("the row must not be removed as a collection container");
        updated!.Status.Should().Be(EnrichmentStatus.Completed);
    }

    // ── a collection-level item never keeps a single title's IMDb entry (found 2026-11-07) ─────────────────────────
    // A series container is often named exactly like the series' first game ("Battlestar Galactica"), so a provider matched the CONTAINER
    // to that one game before the container sweep existed. The sweep removed the queue rows but left the match, so the collection page
    // kept showing a single game's IMDb entry. IMDb has no collections: such a match is cleared the way Clear Match clears it.

    private const string ImdbBlob = "{\"chronicle.plugin.imdb\":{\"source\":\"imdb\",\"title\":\"Battlestar Galactica\",\"year\":2003},\"chronicle.plugin.igdb\":{\"source\":\"igdb\",\"title\":\"Battlestar Galactica\"}}";

    private async Task<MediaItem> GameWithImdbMatchAsync(string name, bool hasChild)
    {
        var mt = new MediaType
        {
            Name = "game", DisplayName = "Video Games", HierarchyLevels = 1, HierarchyLabels = "Game",
            InteractionVerb = "played", ProgressUnit = "percent", SupportsCollections = true,
        };
        _db.MediaTypes.Add(mt);
        await _db.SaveChangesAsync();
        var item = new MediaItem { Name = name, MediaTypeId = mt.Id, HierarchyLevel = 0, MetadataJson = ImdbBlob, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(item);
        await _db.SaveChangesAsync();
        if (hasChild)
            _db.MediaItems.Add(new MediaItem { Name = name + " Deadlock", MediaTypeId = mt.Id, HierarchyLevel = 1, ParentId = item.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        _db.MediaExternalIds.AddRange(
            new MediaExternalId { MediaItemId = item.Id, Source = "igdb", ExternalId = "5744" },
            new MediaExternalId { MediaItemId = item.Id, Source = "imdb", ExternalId = "tt0368594" });
        _db.MediaEnrichments.Add(new MediaItemEnrichment
        {
            MediaItemId = item.Id, PluginId = "chronicle.plugin.imdb", Status = EnrichmentStatus.Completed, ExternalId = "tt0368594", MaxRetries = 3,
        });
        await _db.SaveChangesAsync();
        SetupProvider("chronicle.plugin.imdb", "game");
        return item;
    }

    private (MetadataEnrichmentService Svc, Mock<IMetadataResolutionService> Resolution) ServiceWithResolutionMock()
    {
        var resolution = new Mock<IMetadataResolutionService>();
        var svc = new MetadataEnrichmentService(BuildScopeFactory(_db, _registry.Object), resolution.Object, Mock.Of<IMovieCollectionService>(),
            Mock.Of<IMetadataUrlValidator>(), Mock.Of<IPersonResolutionService>(), Mock.Of<ILogger<MetadataEnrichmentService>>(),
            pauseDelay: (d, _) => { _waits.Add(d); return Task.CompletedTask; });
        return (svc, resolution);
    }

    [Fact]
    public async Task EnrichPendingAsync_ACollectionLevelItemLosesItsImdbMatch_ButKeepsEveryOtherProvidersData()
    {
        var item = await GameWithImdbMatchAsync("Battlestar Galactica", hasChild: true);
        var (svc, resolution) = ServiceWithResolutionMock();

        await svc.EnrichPendingAsync("chronicle.plugin.imdb");

        _db.ChangeTracker.Clear();
        var after = await _db.MediaItems.Include(m => m.ExternalIds).FirstAsync(m => m.Id == item.Id);
        after.ExternalIds.Select(e => e.Source).Should().BeEquivalentTo(["igdb"], "IMDb's id goes, IGDB's stays");
        after.MetadataJson.Should().NotContain("chronicle.plugin.imdb").And.Contain("chronicle.plugin.igdb");
        (await _db.MediaEnrichments.AnyAsync(e => e.MediaItemId == item.Id && e.PluginId == "chronicle.plugin.imdb")).Should().BeFalse("its IMDb queue row is swept too");
        resolution.Verify(r => r.ResolveAsync(It.Is<MediaItem>(m => m.Id == item.Id), It.IsAny<ChronicleDbContext>(), It.IsAny<CancellationToken>()), Times.Once,
            "the item is re-resolved from what remains, as Clear Match does");
    }

    [Fact]
    public async Task EnrichPendingAsync_ARealGameWithNoChildrenKeepsItsImdbMatch()
    {
        var item = await GameWithImdbMatchAsync("Battlestar Galactica", hasChild: false);
        var (svc, resolution) = ServiceWithResolutionMock();

        await svc.EnrichPendingAsync("chronicle.plugin.imdb");

        _db.ChangeTracker.Clear();
        var after = await _db.MediaItems.Include(m => m.ExternalIds).FirstAsync(m => m.Id == item.Id);
        after.ExternalIds.Select(e => e.Source).Should().BeEquivalentTo(["igdb", "imdb"]);
        after.MetadataJson.Should().Contain("chronicle.plugin.imdb");
        resolution.Verify(r => r.ResolveAsync(It.IsAny<MediaItem>(), It.IsAny<ChronicleDbContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnrichPendingAsync_AnotherProvidersPassDoesNotTouchACollectionsImdbMatch()
    {
        var item = await GameWithImdbMatchAsync("Battlestar Galactica", hasChild: true);
        var (svc, resolution) = ServiceWithResolutionMock();
        SetupProvider("chronicle.plugin.igdb", "game");

        await svc.EnrichPendingAsync("chronicle.plugin.igdb");

        _db.ChangeTracker.Clear();
        (await _db.MediaExternalIds.AnyAsync(e => e.MediaItemId == item.Id && e.Source == "imdb")).Should().BeTrue("only IMDb's own pass clears IMDb's match");
        resolution.Verify(r => r.ResolveAsync(It.IsAny<MediaItem>(), It.IsAny<ChronicleDbContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetStatsAsync_ReturnsCountsPerPlugin()
    {
        // Seed a Plugin record — GetStatsAsync now returns one row per installed plugin
        _db.Plugins.Add(new Chronicle.Core.Models.Plugin
        {
            PluginId = "chronicle.plugin.musicbrainz",
            Name = "MusicBrainz",
            Author = "Test",
            Version = "1.0.0",
            DllPath = "/fake/path.dll",
            IsEnabled = true,
            InstalledAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();

        var mockProvider = new Mock<IMetadataProvider>();
        _registry.Setup(r => r.GetMetadataProviderEntries())
            .Returns(new List<(string, IMetadataProvider, string?)>
            {
                ("chronicle.plugin.musicbrainz", mockProvider.Object, null)
            });

        await SeedItemWithStatus(null, EnrichmentStatus.Pending);
        await SeedItemWithStatus(null, EnrichmentStatus.Completed);

        var stats = await _svc.GetStatsAsync();

        stats.Should().HaveCount(1);
        stats[0].PluginId.Should().Be("chronicle.plugin.musicbrainz");
        stats[0].Pending.Should().Be(1);
        stats[0].Completed.Should().Be(1);
    }

    private static Chronicle.Core.Models.Plugin PluginRow(string id, string name, DateTime? blockedAt) => new()
    {
        PluginId = id, Name = name, Author = "Test", Version = "1.0.0", DllPath = "/fake/path.dll",
        IsEnabled = true, InstalledAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, IntegrityBlockedAt = blockedAt,
    };

    [Fact]
    public async Task GetStatsAsync_ListsThePluginsAlphabetically_NotInInstallOrder()
    {
        // Installed (and so stored) in this order: Zeta, deezer, Alpha, Open Library.
        var entries = new List<(string, IMetadataProvider, string?)>();
        foreach (var (id, name) in new[] { ("chronicle.plugin.zeta", "Zeta"), ("chronicle.plugin.deezer", "deezer"), ("chronicle.plugin.alpha", "Alpha"), ("chronicle.plugin.openlibrary", "Open Library") })
        {
            _db.Plugins.Add(PluginRow(id, name, null));
            entries.Add((id, new Mock<IMetadataProvider>().Object, null));
        }
        await _db.SaveChangesAsync();
        _registry.Setup(r => r.GetMetadataProviderEntries()).Returns(entries);

        var stats = await _svc.GetStatsAsync();

        stats.Select(s => s.PluginName).Should().Equal("Alpha", "deezer", "Open Library", "Zeta");   // case-insensitive
    }

    [Fact]
    public async Task GetStatsAsync_ListsABlockedPluginWithItsReason_InsteadOfLettingItVanish()
    {
        // Blocked for unapproved file changes: not loaded, so not a registered provider -- but it has enrichment history.
        var blockedAt = DateTime.UtcNow;
        _db.Plugins.Add(PluginRow("chronicle.plugin.musicbrainz", "MusicBrainz", blockedAt));
        await _db.SaveChangesAsync();
        _registry.Setup(r => r.GetMetadataProviderEntries()).Returns(new List<(string, IMetadataProvider, string?)>());
        await SeedItemWithStatus(null, EnrichmentStatus.Completed);

        var stats = await _svc.GetStatsAsync();

        stats.Should().ContainSingle();
        stats[0].PluginId.Should().Be("chronicle.plugin.musicbrainz");
        stats[0].Completed.Should().Be(1);
        stats[0].IntegrityBlockedAt.Should().Be(blockedAt);
    }

    [Fact]
    public async Task GetStatsAsync_DoesNotListABlockedPluginThatNeverEnrichedAnything()
    {
        // A blocked file scanner (or any non-metadata plugin) has no enrichment rows: not a row in this table.
        _db.Plugins.Add(PluginRow("chronicle.plugin.filescanner", "File Scanner", DateTime.UtcNow));
        await _db.SaveChangesAsync();
        _registry.Setup(r => r.GetMetadataProviderEntries()).Returns(new List<(string, IMetadataProvider, string?)>());

        (await _svc.GetStatsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task GetStatsAsync_DoesNotListAnUnloadedPluginThatIsNotBlocked()
    {
        _db.Plugins.Add(PluginRow("chronicle.plugin.musicbrainz", "MusicBrainz", null));
        await _db.SaveChangesAsync();
        _registry.Setup(r => r.GetMetadataProviderEntries()).Returns(new List<(string, IMetadataProvider, string?)>());
        await SeedItemWithStatus(null, EnrichmentStatus.Completed);

        (await _svc.GetStatsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task GetStatsAsync_ALoadedPluginIsNotMarkedBlocked()
    {
        _db.Plugins.Add(PluginRow("chronicle.plugin.musicbrainz", "MusicBrainz", null));
        await _db.SaveChangesAsync();
        _registry.Setup(r => r.GetMetadataProviderEntries()).Returns(new List<(string, IMetadataProvider, string?)>
        {
            ("chronicle.plugin.musicbrainz", new Mock<IMetadataProvider>().Object, null)
        });

        (await _svc.GetStatsAsync()).Single().IntegrityBlockedAt.Should().BeNull();
    }

    [Fact]
    public async Task EnrichPendingAsync_SetsNotFoundWhenResultHasNoExternalId()
    {
        var (item, status) = await SeedItemWithStatus("artist:abc-123", EnrichmentStatus.Pending);

        var mockProvider = new Mock<IMetadataProvider>();
        mockProvider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        mockProvider.Setup(p => p.GetByIdAsync("artist:abc-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Unknown", ExternalId = null! });
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz"))
            .Returns(mockProvider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        var updated = await _db.MediaEnrichments.FindAsync(status.Id);
        updated!.Status.Should().Be(EnrichmentStatus.NotFound);
    }

    [Fact]
    public async Task ResetAsync_AllExhausted_ResetsOnlyExhaustedRows()
    {
        var (_, exhaustedStatus) = await SeedItemWithStatus(null, EnrichmentStatus.Exhausted, retryCount: 3);
        var (_, skippedStatus)   = await SeedItemWithStatus(null, EnrichmentStatus.Skipped);

        await _svc.ResetAsync("chronicle.plugin.musicbrainz", ResetScope.AllExhausted);

        var exhausted = await _db.MediaEnrichments.FindAsync(exhaustedStatus.Id);
        var skipped   = await _db.MediaEnrichments.FindAsync(skippedStatus.Id);
        exhausted!.Status.Should().Be(EnrichmentStatus.Pending);
        exhausted.RetryCount.Should().Be(0);
        skipped!.Status.Should().Be(EnrichmentStatus.Skipped); // unchanged
    }

    [Fact]
    public async Task ResetAsync_AllForPlugin_LeavesSkippedRowsAlone()
    {
        var (_, failedStatus)  = await SeedItemWithStatus(null, EnrichmentStatus.Failed);
        var (_, skippedStatus) = await SeedItemWithStatus(null, EnrichmentStatus.Skipped);

        await _svc.ResetAsync("chronicle.plugin.musicbrainz", ResetScope.AllForPlugin);

        var failed  = await _db.MediaEnrichments.FindAsync(failedStatus.Id);
        var skipped = await _db.MediaEnrichments.FindAsync(skippedStatus.Id);
        failed!.Status.Should().Be(EnrichmentStatus.Pending);
        skipped!.Status.Should().Be(EnrichmentStatus.Skipped); // unchanged
    }

    [Fact]
    public async Task ResetAsync_AllSkipped_ResetsSkippedRowsToPending()
    {
        // Arrange — seed one Skipped and one Exhausted enrichment row
        var (_, skippedStatus)  = await SeedItemWithStatus(null, EnrichmentStatus.Skipped);
        var (_, exhaustedStatus) = await SeedItemWithStatus(null, EnrichmentStatus.Exhausted, retryCount: 3);

        // Act
        await _svc.ResetAsync("chronicle.plugin.musicbrainz", ResetScope.AllSkipped);

        // Assert — Skipped row becomes Pending; Exhausted row is unchanged
        var skipped  = await _db.MediaEnrichments.FindAsync(skippedStatus.Id);
        var exhausted = await _db.MediaEnrichments.FindAsync(exhaustedStatus.Id);
        skipped!.Status.Should().Be(EnrichmentStatus.Pending);
        skipped.RetryCount.Should().Be(0);
        exhausted!.Status.Should().Be(EnrichmentStatus.Exhausted); // unchanged
    }

    // ── GetItemsAsync tests ───────────────────────────────────────────────────

    [Fact]
    public async Task GetItemsAsync_FiltersByPluginId()
    {
        // Arrange: two enrichment rows for different plugins
        await SeedItemWithStatus(null, EnrichmentStatus.Pending, pluginId: "chronicle.plugin.musicbrainz");
        await SeedItemWithStatus(null, EnrichmentStatus.Pending, pluginId: "chronicle.plugin.tmdb");

        // Act: fetch items for only one plugin
        var result = await _svc.GetItemsAsync("chronicle.plugin.musicbrainz", null, 1, 50, null, CancellationToken.None);

        // Assert: only the MusicBrainz item is returned
        result.Total.Should().Be(1);
        result.Items.Should().HaveCount(1);
    }

    [Fact]
    public async Task GetItemsAsync_FiltersByStatus()
    {
        // Arrange: one Pending and one NotFound row for the same plugin
        await SeedItemWithStatus(null, EnrichmentStatus.Pending, pluginId: "chronicle.plugin.musicbrainz");
        await SeedItemWithStatus(null, EnrichmentStatus.NotFound, pluginId: "chronicle.plugin.musicbrainz");

        // Act: filter by NotFound status
        var result = await _svc.GetItemsAsync("chronicle.plugin.musicbrainz", "NotFound", 1, 50, null, CancellationToken.None);

        // Assert: only the NotFound row is returned
        result.Total.Should().Be(1);
        result.Items.Should().HaveCount(1);
        result.Items[0].Status.Should().Be(EnrichmentStatus.NotFound);
    }

    [Fact]
    public async Task GetItemsAsync_PaginatesCorrectly()
    {
        // Arrange: five items for one plugin
        for (var i = 0; i < 5; i++)
            await SeedItemWithStatus(null, EnrichmentStatus.Pending, pluginId: "chronicle.plugin.musicbrainz");

        // Act: request page 1 with pageSize 2
        var result = await _svc.GetItemsAsync("chronicle.plugin.musicbrainz", null, 1, 2, null, CancellationToken.None);

        // Assert: two items on this page, total is five
        result.Items.Should().HaveCount(2);
        result.Total.Should().Be(5);
        result.PageSize.Should().Be(2);
        result.Page.Should().Be(1);
    }

    [Fact]
    public async Task GetItemsAsync_SearchFiltersByName()
    {
        // Arrange: two items with distinct names
        await SeedItemWithStatus(null, EnrichmentStatus.Pending, pluginId: "chronicle.plugin.musicbrainz", name: "Metallica");
        await SeedItemWithStatus(null, EnrichmentStatus.Pending, pluginId: "chronicle.plugin.musicbrainz", name: "Alanis Morissette");

        // Act: search for "Metallica"
        var result = await _svc.GetItemsAsync("chronicle.plugin.musicbrainz", null, 1, 50, "Metallica", CancellationToken.None);

        // Assert: only the Metallica item is returned
        result.Total.Should().Be(1);
        result.Items.Should().HaveCount(1);
        result.Items[0].Name.Should().Be("Metallica");
    }

    // ── FilenameStem population tests ────────────────────────────────────────

    [Fact]
    public async Task EnrichPendingAsync_PopulatesFilenameStem_FromFileScannerFilePaths()
    {
        // Arrange: item whose tag says "(LP version)" but filename stem is the clean title.
        var item = new MediaItem
        {
            Name          = "Duck and Run (LP version)",
            MediaTypeId   = (await EnsureMediaTypeAsync("music")).Id,
            HierarchyLevel = 2,
            CreatedAt     = DateTime.UtcNow,
            UpdatedAt     = DateTime.UtcNow,
            MetadataJson  = """{"fileScanner":{"filePaths":["H:/Music/3 Doors Down/Away From the Sun/01 - Duck and Run.mp3"]}}""",
        };
        _db.MediaItems.Add(item);
        await _db.SaveChangesAsync();

        var row = new MediaItemEnrichment
        {
            MediaItemId = item.Id,
            PluginId    = "chronicle.plugin.musicbrainz",
            Status      = EnrichmentStatus.Pending,
            MaxRetries  = 3,
        };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        MediaSearchContext? capturedCtx = null;
        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        provider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport { MediaTypeName = "music" }]);
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .Callback((MediaSearchContext ctx, CancellationToken _) => capturedCtx = ctx)
            .ReturnsAsync(new List<ScoredCandidate>());
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz"))
            .Returns(provider.Object);

        // Act
        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        // Assert: FilenameStem must be the clean title stripped of the track-number prefix
        capturedCtx.Should().NotBeNull();
        capturedCtx!.FilenameStem.Should().Be("Duck and Run");
    }

    [Fact]
    public async Task EnrichPendingAsync_FilenameStemNull_WhenStemMatchesItemName()
    {
        // Arrange: filename stem equals the item name — no meaningful difference, so null expected.
        var item = new MediaItem
        {
            Name          = "Kryptonite",
            MediaTypeId   = (await EnsureMediaTypeAsync("music")).Id,
            HierarchyLevel = 2,
            CreatedAt     = DateTime.UtcNow,
            UpdatedAt     = DateTime.UtcNow,
            MetadataJson  = """{"fileScanner":{"filePaths":["H:/Music/3 Doors Down/The Better Life/02 - Kryptonite.mp3"]}}""",
        };
        _db.MediaItems.Add(item);
        await _db.SaveChangesAsync();

        var row = new MediaItemEnrichment
        {
            MediaItemId = item.Id,
            PluginId    = "chronicle.plugin.musicbrainz",
            Status      = EnrichmentStatus.Pending,
            MaxRetries  = 3,
        };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        MediaSearchContext? capturedCtx = null;
        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        provider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport { MediaTypeName = "music" }]);
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .Callback((MediaSearchContext ctx, CancellationToken _) => capturedCtx = ctx)
            .ReturnsAsync(new List<ScoredCandidate>());
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz"))
            .Returns(provider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        capturedCtx.Should().NotBeNull();
        capturedCtx!.FilenameStem.Should().BeNull("stem equals item name — no useful fallback");
    }

    [Fact]
    public async Task EnrichPendingAsync_FilenameStemNull_WhenNoFileScannerMetadata()
    {
        // Arrange: item imported from TMDB (no fileScanner metadata).
        var item = new MediaItem
        {
            Name          = "Blade Runner",
            MediaTypeId   = (await EnsureMediaTypeAsync("movies")).Id,
            HierarchyLevel = 0,
            CreatedAt     = DateTime.UtcNow,
            UpdatedAt     = DateTime.UtcNow,
            MetadataJson  = null,
        };
        _db.MediaItems.Add(item);
        await _db.SaveChangesAsync();

        var row = new MediaItemEnrichment
        {
            MediaItemId = item.Id,
            PluginId    = "chronicle.plugin.tmdb",
            Status      = EnrichmentStatus.Pending,
            MaxRetries  = 3,
        };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        MediaSearchContext? capturedCtx = null;
        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.tmdb");
        provider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport { MediaTypeName = "movies" }]);
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .Callback((MediaSearchContext ctx, CancellationToken _) => capturedCtx = ctx)
            .ReturnsAsync(new List<ScoredCandidate>());
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.tmdb"))
            .Returns(provider.Object);

        await _svc.EnrichPendingAsync("chronicle.plugin.tmdb");

        capturedCtx.Should().NotBeNull();
        capturedCtx!.FilenameStem.Should().BeNull("no fileScanner metadata present");
    }

    // ── an author and that author's People record are one entity, not duplicates ──

    private async Task<MediaType> EnsurePeopleTypeAsync()
    {
        var existing = await _db.MediaTypes.FirstOrDefaultAsync(m => m.Name == "people");
        if (existing is not null) return existing;
        var mt = new MediaType { Name = "people", DisplayName = "People", HierarchyLevels = 1, HierarchyLabels = "Person", IsPersonType = true };
        _db.MediaTypes.Add(mt);
        await _db.SaveChangesAsync();
        return mt;
    }

    /// <summary>The audiobook library's author item, and the People record (always a stub) that already holds the same Open Library id.</summary>
    private async Task<(MediaItem Author, MediaItem Person, MediaItemEnrichment Row)> AuthorAndPersonAsync(
        string authorName, string personName, string olId, string authorType = "audiobooks")
    {
        var people = await EnsurePeopleTypeAsync();
        var claimant = authorType == "people" ? people : await EnsureMediaTypeAsync(authorType);
        var author = new MediaItem { Name = authorName, MediaTypeId = claimant.Id, HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var person = new MediaItem { Name = personName, MediaTypeId = people.Id, HierarchyLevel = 0, IsStub = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.AddRange(author, person);
        await _db.SaveChangesAsync();
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = person.Id, Source = "openlibrary", ExternalId = olId });
        var row = new MediaItemEnrichment { MediaItemId = author.Id, PluginId = "chronicle.plugin.openlibrary", ExternalId = olId, Status = EnrichmentStatus.Pending, MaxRetries = 3 };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();
        return (author, person, row);
    }

    private void OpenLibraryAuthorProvider(string olId, string typeName)
    {
        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.openlibrary");
        provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = typeName, HierarchyLevels = 3 }]);
        provider.Setup(p => p.GetByIdAsync(olId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Shemer Kuznits", ExternalId = olId });
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.openlibrary")).Returns(provider.Object);
    }

    [Fact]
    public async Task EnrichPendingAsync_AnAuthorWhoseIdIsHeldByTheSameNamedPersonRecord_IsMatched_NotRefusedAsADuplicate()
    {
        // Live (2026-10-19, Shemer Kuznits): Fix Match on the audiobook library's author was refused because the People record
        // made from the same author already held the Open Library id - and the working entry was wiped. They are one person.
        var (_, _, row) = await AuthorAndPersonAsync("Shemer Kuznits", "Shemer Kuznits", "OL7630410A");
        OpenLibraryAuthorProvider("OL7630410A", "audiobooks");

        await _svc.EnrichPendingAsync("chronicle.plugin.openlibrary");

        var saved = await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == row.Id);
        Assert.True(saved.Status == EnrichmentStatus.Completed, saved.ErrorMessage);
    }

    [Fact]
    public async Task EnrichPendingAsync_AnAuthorAndAPersonRecordWithDifferentNames_AreStillRefused()
    {
        // The pairing is by name as well: an author's id on some other person's record is a wrong match.
        var (_, _, row) = await AuthorAndPersonAsync("Shemer Kuznits", "Someone Else", "OL7630410A");
        OpenLibraryAuthorProvider("OL7630410A", "audiobooks");

        await _svc.EnrichPendingAsync("chronicle.plugin.openlibrary");

        var saved = await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == row.Id);
        Assert.Equal(EnrichmentStatus.NotFound, saved.Status);
        Assert.Contains("already belongs", saved.ErrorMessage);
    }

    [Fact]
    public async Task EnrichPendingAsync_TwoPersonRecordsSharingAnIdAndAName_AreStillRefused()
    {
        // Two real people can share a name ("Sharon Alexander"): same type, so this rule never pairs them.
        var (_, _, row) = await AuthorAndPersonAsync("Shemer Kuznits", "Shemer Kuznits", "OL7630410A", authorType: "people");
        OpenLibraryAuthorProvider("OL7630410A", "people");

        await _svc.EnrichPendingAsync("chronicle.plugin.openlibrary");

        var saved = await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == row.Id);
        Assert.Equal(EnrichmentStatus.NotFound, saved.Status);
    }

    [Fact]
    public async Task EnrichPendingAsync_AnAuthorRefusedOnlyBecauseOfItsPersonRecord_IsPutBackInTheQueue()
    {
        var (_, person, row) = await AuthorAndPersonAsync("Shemer Kuznits", "Shemer Kuznits", "OL7630410A");
        row.Status = EnrichmentStatus.NotFound;
        row.ErrorMessage = $"Matched external id OL7630410A already belongs to a different item ({person.Id}, \"Shemer Kuznits\") -- likely a duplicate. Not merged.";
        await _db.SaveChangesAsync();
        OpenLibraryAuthorProvider("OL7630410A", "audiobooks");

        await _svc.EnrichPendingAsync("chronicle.plugin.openlibrary");

        Assert.Equal(EnrichmentStatus.Completed, (await _db.MediaEnrichments.AsNoTracking().SingleAsync(e => e.Id == row.Id)).Status);
    }

    [Fact]
    public async Task FindSameEntityPartnersAsync_AnAuthorFindsItsPerson_AndThePersonFindsItsAuthor()
    {
        var (author, person, _) = await AuthorAndPersonAsync("Shemer Kuznits", "Shemer Kuznits", "OL7630410A");

        var forAuthor = await MetadataEnrichmentService.FindSameEntityPartnersAsync(_db, author);
        var personWithType = await _db.MediaItems.Include(m => m.MediaType).SingleAsync(m => m.Id == person.Id);
        var forPerson = await MetadataEnrichmentService.FindSameEntityPartnersAsync(_db, personWithType);

        Assert.Equal([person.Id], forAuthor.Select(i => i.Id));
        Assert.Equal([author.Id], forPerson.Select(i => i.Id));
    }

    [Fact]
    public async Task FindSameEntityPartnersAsync_AMusicArtistWhoIsAlsoAPerson_IsLinkedToo()
    {
        // not specific to authors: any media type in the rule's group pairs with the People record of the same name
        var (author, person, _) = await AuthorAndPersonAsync("Shemer Kuznits", "Shemer Kuznits", "OL7630410A", authorType: "music");

        Assert.Equal([person.Id], (await MetadataEnrichmentService.FindSameEntityPartnersAsync(_db, author)).Select(i => i.Id));
    }

    [Fact]
    public async Task FindSameEntityPartnersAsync_ADifferentlyNamedPerson_IsNotLinked()
    {
        var (author, _, _) = await AuthorAndPersonAsync("Shemer Kuznits", "Someone Else", "OL7630410A");

        Assert.Empty(await MetadataEnrichmentService.FindSameEntityPartnersAsync(_db, author));
    }

    [Fact]
    public async Task FindSameEntityPartnersAsync_TwoSameNamedPeople_AreAmbiguousUntilASharedIdBreaksTheTie()
    {
        var (author, person, _) = await AuthorAndPersonAsync("Sharon Alexander", "Sharon Alexander", "OL1A");
        var people = await EnsurePeopleTypeAsync();
        var other = new MediaItem { Name = "Sharon Alexander", MediaTypeId = people.Id, HierarchyLevel = 0, IsStub = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(other);
        await _db.SaveChangesAsync();

        // two people, no id in common with the author: a wrong link is worse than none
        Assert.Empty(await MetadataEnrichmentService.FindSameEntityPartnersAsync(_db, author));

        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = author.Id, Source = "openlibrary", ExternalId = "OL1A" });
        await _db.SaveChangesAsync();
        Assert.Equal([person.Id], (await MetadataEnrichmentService.FindSameEntityPartnersAsync(_db, author)).Select(i => i.Id));
    }

    [Fact]
    public void IsSameEntityPair_NeedsTwoDifferentTypesOfOneGroupAtTheLevelWithTheSameName()
    {
        var groups = new List<MetadataEnrichmentService.SameEntityGroup> { new(["books", "audiobooks", "people"], 0, true) };
        MediaItem Item(string name, string type, int level = 0) => new()
        {
            Name = name, NormalizedName = name.ToLower(), NormalizedNameLoose = name.ToLower().Replace(" ", ""),
            HierarchyLevel = level, MediaType = new MediaType { Name = type },
        };
        Assert.True(MetadataEnrichmentService.IsSameEntityPair(groups, Item("Shemer Kuznits", "audiobooks"), Item("Shemer Kuznits", "people")));
        Assert.True(MetadataEnrichmentService.IsSameEntityPair(groups, Item("Shemer Kuznits", "books"), Item("shemer kuznits", "people")));
        Assert.False(MetadataEnrichmentService.IsSameEntityPair(groups, Item("Shemer Kuznits", "people"), Item("Shemer Kuznits", "people")));        // same type
        Assert.False(MetadataEnrichmentService.IsSameEntityPair(groups, Item("Shemer Kuznits", "audiobooks"), Item("Someone Else", "people")));     // names differ
        Assert.False(MetadataEnrichmentService.IsSameEntityPair(groups, Item("Shemer Kuznits", "audiobooks", 1), Item("Shemer Kuznits", "people"))); // a book, not its author
        Assert.False(MetadataEnrichmentService.IsSameEntityPair(groups, Item("Shemer Kuznits", "movies"), Item("Shemer Kuznits", "people")));       // not in the group
        Assert.True(MetadataEnrichmentService.IsSameEntityPair([new(["music", "people"], 0, false)], Item("A", "music"), Item("B", "people")));     // name not required
        Assert.False(MetadataEnrichmentService.IsSameEntityPair([], Item("Shemer Kuznits", "audiobooks"), Item("Shemer Kuznits", "people")));      // no rule, no pair
    }

    private async Task<MediaType> EnsureMediaTypeAsync(string name)
    {
        var existing = await _db.MediaTypes.FirstOrDefaultAsync(m => m.Name == name);
        if (existing is not null) return existing;
        var mt = new MediaType
        {
            Name = name, DisplayName = name, HierarchyLevels = 3,
            HierarchyLabels = "Artist,Album,Track",
            InteractionVerb = "listened", ProgressUnit = "tracks"
        };
        _db.MediaTypes.Add(mt);
        await _db.SaveChangesAsync();
        return mt;
    }

    // ── ValidateYear tests ────────────────────────────────────────────────────

    [Theory]
    [InlineData(1899, null)]       // too old
    [InlineData(1900, 1900)]       // boundary: valid
    [InlineData(2024, 2024)]       // typical
    [InlineData(null, null)]       // no year stays null
    public void ValidateYear_ReturnsExpected(int? input, int? expected)
    {
        var result = MetadataEnrichmentService.ValidateYear(input);
        result.Should().Be(expected);
    }

    [Fact]
    public void ValidateYear_FuturePlusThree_IsValid()
    {
        var farFuture = DateTime.UtcNow.Year + 3;
        MetadataEnrichmentService.ValidateYear(farFuture).Should().Be(farFuture);
    }

    [Fact]
    public void ValidateYear_FuturePlusFour_IsNull()
    {
        var tooFar = DateTime.UtcNow.Year + 4;
        MetadataEnrichmentService.ValidateYear(tooFar).Should().BeNull();
    }

    // ── BuildAltTitles tests ──────────────────────────────────────────────────

    [Fact]
    public void BuildAltTitles_YearPrefix_IsStripped()
    {
        var result = MetadataEnrichmentService.BuildAltTitles(
            name: "(2014) Remixed", filenameStem: null, preciseName: null);
        result.Should().Contain("Remixed");
        result.Should().NotContain("(2014)");
        result.Should().NotContain("2014");
    }

    [Fact]
    public void BuildAltTitles_YearSuffix_IsStripped()
    {
        var result = MetadataEnrichmentService.BuildAltTitles(
            name: "The Better Life (2000)", filenameStem: null, preciseName: null);
        result[0].Should().Be("The Better Life");
    }

    [Fact]
    public void BuildAltTitles_VersionQualifier_AddsStrippedVariant()
    {
        var result = MetadataEnrichmentService.BuildAltTitles(
            name: "Kryptonite (LP version)", filenameStem: "Kryptonite", preciseName: null);
        result.Should().Contain("Kryptonite (LP version)");
        result.Should().Contain("Kryptonite");
    }

    [Fact]
    public void BuildAltTitles_Deduplicates()
    {
        // filenameStem same as the canonical name — should not appear twice
        var result = MetadataEnrichmentService.BuildAltTitles(
            name: "Kryptonite", filenameStem: "Kryptonite", preciseName: null);
        result.Should().HaveCount(1);
    }

    [Fact]
    public void BuildAltTitles_PreciseName_PrependedFirst()
    {
        var result = MetadataEnrichmentService.BuildAltTitles(
            name: "what if", filenameStem: null, preciseName: "What If...?");
        result[0].Should().Be("What If...?");
    }

    // ── EnrichItemAsync (unified) tests ───────────────────────────────────────

    [Fact]
    public async Task EnrichItemAsync_UsesIdOverrideDirectly()
    {
        var item = await SeedRootItem("Wrong Movie", 2000);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb", null, EnrichmentStatus.Pending);

        var provider = SetupProvider("chronicle.plugin.tmdb", "movies");
        provider.Setup(p => p.GetByIdAsync("movie:999", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Blade Runner", ExternalId = "movie:999" });

        var opts = new EnrichmentOptions(EnrichmentMode.Force, IdOverride: "movie:999", Cascade: false);
        await _svc.EnrichItemAsync(item.Id, "chronicle.plugin.tmdb", opts);

        var row = await _db.MediaEnrichments
            .FirstAsync(e => e.MediaItemId == item.Id && e.PluginId == "chronicle.plugin.tmdb");
        row.ExternalId.Should().Be("movie:999");
        row.Status.Should().Be(EnrichmentStatus.Completed);
    }

    [Fact]
    public async Task EnrichItemAsync_FillGaps_SkipsCompleted()
    {
        var item = await SeedRootItem("Blade Runner", 1982);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb", "movie:78", EnrichmentStatus.Completed);

        var provider = SetupProvider("chronicle.plugin.tmdb", "movies");

        var opts = new EnrichmentOptions(EnrichmentMode.FillGaps, Cascade: false);
        await _svc.EnrichItemAsync(item.Id, "chronicle.plugin.tmdb", opts);

        provider.Verify(p => p.GetByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnrichItemAsync_Force_IgnoresStoredIdAndReSearches()
    {
        // Force mode (Refresh/Refresh All) must not just re-confirm the previously
        // stored ID — it should run a genuine fresh search so a stale/wrong match
        // (from a since-fixed scoring bug, for example) can self-correct.
        var item = await SeedRootItem("Blade Runner", 1982);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb", "movie:78", EnrichmentStatus.Completed);

        var provider = SetupProvider("chronicle.plugin.tmdb", "movies");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>
            {
                new(new MediaMetadata { Title = "Blade Runner", ExternalId = "movie:78" }, Score: 80)
            });
        provider.Setup(p => p.GetByIdAsync("movie:78", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Blade Runner", ExternalId = "movie:78" });

        var opts = new EnrichmentOptions(EnrichmentMode.Force, Cascade: false);
        await _svc.EnrichItemAsync(item.Id, "chronicle.plugin.tmdb", opts);

        provider.Verify(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()), Times.Once);
        var row = await _db.MediaEnrichments.FirstAsync(e => e.MediaItemId == item.Id);
        row.ExternalId.Should().Be("movie:78");
        row.Status.Should().Be(EnrichmentStatus.Completed);
    }

    [Fact]
    public async Task EnrichItemAsync_Force_SearchFindsNothing_KeepsExistingMatch()
    {
        // If the forced fresh search comes up empty (transient provider issue, rate
        // limit, etc.), a previously-working match must not be destroyed/downgraded
        // to NotFound — the original ID and Completed status should be preserved.
        var item = await SeedRootItem("Blade Runner", 1982);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb", "movie:78", EnrichmentStatus.Completed);

        var provider = SetupProvider("chronicle.plugin.tmdb", "movies");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>());

        var opts = new EnrichmentOptions(EnrichmentMode.Force, Cascade: false);
        await _svc.EnrichItemAsync(item.Id, "chronicle.plugin.tmdb", opts);

        var row = await _db.MediaEnrichments.FirstAsync(e => e.MediaItemId == item.Id);
        row.ExternalId.Should().Be("movie:78");
        row.Status.Should().Be(EnrichmentStatus.Completed);
    }

    [Fact]
    public async Task EnrichItemAsync_Force_SearchScoresTooLow_RefetchesDataByOriginalId()
    {
        // Regression test for a real production bug: a Force refresh on an item whose
        // fresh name search comes back empty (or every candidate scores below the match
        // threshold -- common for short/mononym names re-searched against their own,
        // already-correct, page) restored the OLD ExternalId but never re-fetched data by
        // it, so the item's Name/Overview/etc. stayed frozen at whatever they were before
        // the refresh -- confirmed live: a title-formatting fix (stripping a disambiguation
        // suffix) never took effect for this class of item no matter how many times
        // "Refresh" was clicked. A Force refresh must still pick up upstream data changes
        // for a previously-working match even when the search step can't re-confirm it.
        var item = await SeedRootItem("Blade Runner (film)", 1982);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb", "movie:78", EnrichmentStatus.Completed);

        var provider = SetupProvider("chronicle.plugin.tmdb", "movies");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>());
        provider.Setup(p => p.GetByIdAsync("movie:78", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Blade Runner", ExternalId = "movie:78" });

        var opts = new EnrichmentOptions(EnrichmentMode.Force, Cascade: false);
        await _svc.EnrichItemAsync(item.Id, "chronicle.plugin.tmdb", opts);

        // The old behavior stopped at "keep the existing ExternalId" and never called
        // GetByIdAsync at all, so the item's data (Title/Overview/etc.) stayed frozen at
        // whatever it was before the refresh no matter how many times it ran.
        provider.Verify(p => p.GetByIdAsync("movie:78", It.IsAny<CancellationToken>()), Times.Once);
        var row = await _db.MediaEnrichments.FirstAsync(e => e.MediaItemId == item.Id);
        row.ExternalId.Should().Be("movie:78");
        row.Status.Should().Be(EnrichmentStatus.Completed);
    }

    [Fact]
    public async Task EnrichPendingAsync_MatchedExternalIdOwnedByAnotherItem_RejectsRatherThanMerges()
    {
        // Regression test for a real production bug (2026-09-02, "Quinn Martin"/"Martin Quinn" --
        // a name-reordering false-positive match from a different plugin's own scoring bug, but
        // the failure mode this exercises is generic: any plugin match onto an external id
        // already owned by a DIFFERENT media item). The conflict was correctly detected and
        // logged, but only at write time -- AFTER MergeMetadata/ResolveAsync had already applied
        // the wrong title/overview to this item and committed them. The match must be rejected
        // before anything is merged, not merely have its id attachment skipped afterward.
        var owner = await SeedRootItem("Some Other Movie", 1999);
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = owner.Id, Source = "tmdb", ExternalId = "movie:78" });
        await _db.SaveChangesAsync();

        var item = await SeedRootItem("Blade Runner", 1982);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb", null, EnrichmentStatus.Pending);

        var provider = SetupProvider("chronicle.plugin.tmdb", "movies");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>
            {
                new(new MediaMetadata { Title = "Some Other Movie", ExternalId = "movie:78" }, Score: 70),
            });
        provider.Setup(p => p.GetByIdAsync("movie:78", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Some Other Movie", ExternalId = "movie:78" });

        await _svc.EnrichPendingAsync("chronicle.plugin.tmdb");

        var row = await _db.MediaEnrichments
            .FirstAsync(e => e.MediaItemId == item.Id && e.PluginId == "chronicle.plugin.tmdb");
        row.Status.Should().Be(EnrichmentStatus.NotFound);
        row.ErrorMessage.Should().Contain("already belongs to a different item");

        // The wrong title must never have been merged onto this item.
        var unchanged = await _db.MediaItems.FindAsync(item.Id);
        unchanged!.Name.Should().Be("Blade Runner");

        // Nor should this item have picked up the already-claimed external id.
        (await _db.MediaExternalIds.AnyAsync(e => e.MediaItemId == item.Id && e.Source == "tmdb"))
            .Should().BeFalse();
    }

    [Fact]
    public async Task EnrichItemAsync_Force_PreviouslyCompletedMatchNowConflicts_ClearsTheStalePluginBlobFromTheEarlierMatch()
    {
        // Regression test (2026-09-28): unlike a Pending row rejected for the first time (which
        // never had a chance to merge anything), a row that was previously Completed already has
        // this plugin's own data merged into the item's MetadataJson from that earlier match.
        // When a later pass discovers the matched id is now claimed by a different item and
        // rejects to NotFound, the OLD blob must not be left behind -- still eligible to win
        // MetadataResolutionService's resolution walk even though nothing backs it any more.
        // Confirmed live: a "Sing" (2016) item kept displaying Sing 2's Wikipedia plot summary
        // for days after Wikipedia's own row was rejected this exact way.
        var owner = await SeedRootItem("Some Other Movie", 1999);
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = owner.Id, Source = "tmdb", ExternalId = "movie:78" });
        await _db.SaveChangesAsync();

        var item = await SeedRootItem("Sing 2", 2016);
        item.MetadataJson = """{"chronicle.plugin.tmdb":{"source":"tmdb","title":"Sing 2","overview":"stale, from the earlier match"}}""";
        await _db.SaveChangesAsync();
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb", "movie:999", EnrichmentStatus.Completed);

        var provider = SetupProvider("chronicle.plugin.tmdb", "movies");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>
            {
                new(new MediaMetadata { Title = "Some Other Movie", ExternalId = "movie:78" }, Score: 70),
            });
        provider.Setup(p => p.GetByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Some Other Movie", ExternalId = "movie:78" });

        var opts = new EnrichmentOptions(EnrichmentMode.Force, Cascade: false);
        await _svc.EnrichItemAsync(item.Id, "chronicle.plugin.tmdb", opts);

        var row = await _db.MediaEnrichments.FirstAsync(e => e.MediaItemId == item.Id && e.PluginId == "chronicle.plugin.tmdb");
        row.Status.Should().Be(EnrichmentStatus.NotFound);

        var updated = await _db.MediaItems.FindAsync(item.Id);
        updated!.MetadataJson.Should().NotContain("chronicle.plugin.tmdb",
            "the stale blob from the earlier (now-invalidated) match must be cleared, not left behind");
    }

    [Fact]
    public async Task EnrichPendingAsync_MatchedExternalIdOwnedByACollectionStub_MergesInstead()
    {
        // Root-caused live (2026-09-12, "Spider-Man: Brand New Day"): a real, freshly file-
        // scanned movie correctly resolved via TMDB search to the exact same external id its
        // own collection's pre-existing stub already carried -- and was rejected right here as
        // "likely a duplicate", permanently marked NotFound. Unlike the real-conflict tests
        // above (owner is a genuine second real item), a STUB'S claim on an id is not evidence
        // of a duplicate -- it only exists because the collection's own provider data said this
        // id belongs there, which corroborates the real item's match rather than contradicting
        // it. Without this exemption, the item could never pick up its own matching id, so
        // MovieCollectionService's real-vs-stub reparenting fix (which depends on the real item
        // actually having that id) could never engage either -- the two stayed unmerged forever.
        var stubOwner = await SeedRootItem("Die Hard Collection", null);
        stubOwner.IsStub = true;
        await _db.SaveChangesAsync();
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = stubOwner.Id, Source = "tmdb", ExternalId = "movie:78" });
        await _db.SaveChangesAsync();

        var item = await SeedRootItem("Blade Runner", 1982);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb", null, EnrichmentStatus.Pending);

        var provider = SetupProvider("chronicle.plugin.tmdb", "movies");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>
            {
                new(new MediaMetadata { Title = "Blade Runner", ExternalId = "movie:78" }, Score: 70),
            });
        provider.Setup(p => p.GetByIdAsync("movie:78", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Blade Runner", ExternalId = "movie:78" });

        await _svc.EnrichPendingAsync("chronicle.plugin.tmdb");

        var row = await _db.MediaEnrichments
            .FirstAsync(e => e.MediaItemId == item.Id && e.PluginId == "chronicle.plugin.tmdb");
        row.Status.Should().Be(EnrichmentStatus.Completed);
        row.ExternalId.Should().Be("movie:78");

        (await _db.MediaExternalIds.AnyAsync(e => e.MediaItemId == item.Id && e.Source == "tmdb" && e.ExternalId == "movie:78"))
            .Should().BeTrue("the real item must actually pick up the id its collection's stub already carried");
    }

    [Fact]
    public async Task EnrichPendingAsync_MatchedExternalIdOwnedByAnotherPersonStub_RejectsRatherThanMerges()
    {
        // Root-caused live (2026-09-15, "Sharon Alexander"): every "people" item is created
        // with IsStub=true PERMANENTLY (PersonResolutionService's own stub model -- nothing
        // ever flips a person's IsStub back to false the way a movie/show stub's does once
        // resolved). The collection-stub exemption right above this test (a stub's claim isn't
        // a real conflict) was never scoped away from people, so it silently disabled the
        // entire cross-item conflict guard for the whole People catalog: two different real
        // actors both named "Sharon Alexander" (one credited on ReBoot, the other on Munich)
        // both got the identical Wikipedia page attached, because the existing owner being a
        // (permanently-true) stub always bypassed the check. Unlike a collection's parts-list
        // stub, a person stub's claim on an id is exactly as real and independent as the new
        // item's own match -- it must still count as a conflict.
        var peopleType = new MediaType
        {
            Name = "people", IsPersonType = true, DisplayName = "People", HierarchyLevels = 1,
            HierarchyLabels = "Person", InteractionVerb = "viewed", ProgressUnit = "percent",
        };
        _db.MediaTypes.Add(peopleType);
        await _db.SaveChangesAsync();

        var owner = new MediaItem
        {
            Name = "Sharon Alexander", MediaTypeId = peopleType.Id, IsStub = true,
            HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(owner);
        await _db.SaveChangesAsync();
        _db.MediaExternalIds.Add(new MediaExternalId
        {
            MediaItemId = owner.Id, Source = "wikipedia", ExternalId = "wikipedia:en:Sharon_Alexander",
        });
        await _db.SaveChangesAsync();

        var item = new MediaItem
        {
            Name = "Sharon Alexander", MediaTypeId = peopleType.Id, IsStub = true,
            HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(item);
        await _db.SaveChangesAsync();
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.wikipedia", null, EnrichmentStatus.Pending);

        var provider = SetupProvider("chronicle.plugin.wikipedia", "people");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>
            {
                new(new MediaMetadata { Title = "Sharon Alexander", ExternalId = "wikipedia:en:Sharon_Alexander" }, Score: 70),
            });
        provider.Setup(p => p.GetByIdAsync("wikipedia:en:Sharon_Alexander", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Sharon Alexander", ExternalId = "wikipedia:en:Sharon_Alexander" });

        await _svc.EnrichPendingAsync("chronicle.plugin.wikipedia");

        var row = await _db.MediaEnrichments
            .FirstAsync(e => e.MediaItemId == item.Id && e.PluginId == "chronicle.plugin.wikipedia");
        row.Status.Should().Be(EnrichmentStatus.NotFound);

        (await _db.MediaExternalIds.AnyAsync(e => e.MediaItemId == item.Id && e.Source == "wikipedia"))
            .Should().BeFalse("the second person must never pick up an id the first person's stub already claims");
    }

    [Fact]
    public async Task EnrichItemAsync_Force_FallbackRefetchIdOwnedByAnotherItem_RejectsRatherThanMerges()
    {
        // Regression test: the conflict check above must also catch a match that only
        // materializes through the Force-refresh fallback path (fresh search finds nothing,
        // so the previously-stored id is re-fetched directly by GetByIdAsync) -- not only the
        // primary search/GetByIdAsync path. An earlier version of this fix checked `result`
        // BEFORE that fallback ran, so a rejected result with a still-conflicting id sailed
        // straight through the fallback's own re-fetch-and-merge with nothing to catch it.
        var owner = await SeedRootItem("Someone Else", 2000);
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = owner.Id, Source = "tmdb", ExternalId = "movie:78" });
        await _db.SaveChangesAsync();

        var item = await SeedRootItem("Blade Runner", 1982);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb", "movie:78", EnrichmentStatus.Completed);

        var provider = SetupProvider("chronicle.plugin.tmdb", "movies");
        // Fresh search finds nothing -- triggers the "re-fetch by the previously-stored id"
        // fallback, whose id (movie:78) now belongs to a different item.
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>());
        provider.Setup(p => p.GetByIdAsync("movie:78", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Someone Else", ExternalId = "movie:78" });

        var opts = new EnrichmentOptions(EnrichmentMode.Force, Cascade: false);
        await _svc.EnrichItemAsync(item.Id, "chronicle.plugin.tmdb", opts);

        var row = await _db.MediaEnrichments.FirstAsync(e => e.MediaItemId == item.Id);
        row.Status.Should().Be(EnrichmentStatus.NotFound);
        row.ErrorMessage.Should().Contain("already belongs to a different item");

        var unchanged = await _db.MediaItems.FindAsync(item.Id);
        unchanged!.Name.Should().Be("Blade Runner");
    }

    [Fact]
    public async Task EnrichItemAsync_Force_StoredIdBelongsToWrongMediaType_DiscardsRatherThanRefetches()
    {
        // Regression test for a real production bug: a "people" item's TMDB enrichment row
        // ended up storing a "movie:N" id belonging to a completely unrelated film (mis-seeded
        // by an earlier bug, root cause unconfirmed) -- and every "Refresh" from then on kept
        // re-fetching and re-applying that FILM's title/overview/poster onto the PERSON's own
        // record, because the old validation only checked hierarchy level (root vs child), not
        // whether the entity type actually matched this item's media type. A "movie:" id must
        // never be treated as "a working match worth preserving" for a "people" item.
        var peopleType = new MediaType
        {
            Name = "people", IsPersonType = true, DisplayName = "People", HierarchyLevels = 1,
            HierarchyLabels = "Person", InteractionVerb = "viewed", ProgressUnit = "percent",
        };
        _db.MediaTypes.Add(peopleType);
        await _db.SaveChangesAsync();
        var item = new MediaItem
        {
            Name = "The Burrell Files 2", MediaTypeId = peopleType.Id,
            HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(item);
        await _db.SaveChangesAsync();
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb", "movie:1136135", EnrichmentStatus.Completed);

        var provider = SetupProvider("chronicle.plugin.tmdb", "people");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>());

        var opts = new EnrichmentOptions(EnrichmentMode.Force, Cascade: false);
        await _svc.EnrichItemAsync(item.Id, "chronicle.plugin.tmdb", opts);

        // Must never re-fetch the wrong movie's data again.
        provider.Verify(p => p.GetByIdAsync("movie:1136135", It.IsAny<CancellationToken>()), Times.Never);
        var row = await _db.MediaEnrichments.FirstAsync(e => e.MediaItemId == item.Id);
        row.ExternalId.Should().BeNullOrEmpty();
        row.Status.Should().Be(EnrichmentStatus.NotFound);
    }

    [Fact]
    public async Task EnrichItemAsync_SearchesWhenNoStoredId()
    {
        var item = await SeedRootItem("Blade Runner", 1982);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb", null, EnrichmentStatus.Pending);

        var provider = SetupProvider("chronicle.plugin.tmdb", "movies");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>
            {
                new(new MediaMetadata { Title = "Blade Runner", ExternalId = "movie:78" }, Score: 80)
            });
        provider.Setup(p => p.GetByIdAsync("movie:78", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Blade Runner", ExternalId = "movie:78" });

        var opts = new EnrichmentOptions(EnrichmentMode.FillGaps, Cascade: false);
        await _svc.EnrichItemAsync(item.Id, "chronicle.plugin.tmdb", opts);

        var row = await _db.MediaEnrichments.FirstAsync(e => e.MediaItemId == item.Id);
        row.ExternalId.Should().Be("movie:78");
        row.Status.Should().Be(EnrichmentStatus.Completed);
    }

    [Fact]
    public async Task EnrichItemAsync_SearchBelowThreshold_SetsNotFound()
    {
        var item = await SeedRootItem("Xyzzy Unmatched", null);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb", null, EnrichmentStatus.Pending);

        var provider = SetupProvider("chronicle.plugin.tmdb", "movies");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>
            {
                new(new MediaMetadata { Title = "Something Else", ExternalId = "movie:1" }, Score: 20)
            });

        var opts = new EnrichmentOptions(EnrichmentMode.FillGaps, Cascade: false);
        await _svc.EnrichItemAsync(item.Id, "chronicle.plugin.tmdb", opts);

        var row = await _db.MediaEnrichments.FirstAsync(e => e.MediaItemId == item.Id);
        row.Status.Should().Be(EnrichmentStatus.NotFound);
        row.ExternalId.Should().BeNull();
    }

    // ── New helpers ───────────────────────────────────────────────────────────

    private async Task<MediaItem> SeedRootItem(string name, int? year)
    {
        if (_mediaType == null!)
        {
            _mediaType = new MediaType
            {
                Name = "movies", DisplayName = "Movies", HierarchyLevels = 1,
                HierarchyLabels = "Movie", InteractionVerb = "watched", ProgressUnit = "movies"
            };
            _db.MediaTypes.Add(_mediaType);
            await _db.SaveChangesAsync();
        }

        var item = new MediaItem
        {
            Name = name, Year = year, MediaTypeId = _mediaType.Id,
            HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        _db.MediaItems.Add(item);
        await _db.SaveChangesAsync();
        return item;
    }

    private async Task<MediaItemEnrichment> SeedEnrichmentRow(
        int itemId, string pluginId, string? externalId, EnrichmentStatus status)
    {
        var row = new MediaItemEnrichment
        {
            MediaItemId = itemId, PluginId = pluginId,
            ExternalId = externalId, Status = status, MaxRetries = 3
        };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();
        return row;
    }

    private Mock<IMetadataProvider> SetupProvider(string pluginId, string mediaTypeName)
    {
        var mock = new Mock<IMetadataProvider>();
        mock.Setup(p => p.PluginId).Returns(pluginId);
        mock.Setup(p => p.GetSupportedMediaTypes())
            .Returns(new[] { new MediaTypeSupport { MediaTypeName = mediaTypeName } });
        _registry.Setup(r => r.GetMetadataProvider(pluginId)).Returns(mock.Object);
        _registry.Setup(r => r.GetMetadataProviderEntries())
            .Returns(new[] { (pluginId, mock.Object, (string?)null) });
        return mock;
    }

    // ── ChildNames / SubItemMetadata context-wiring tests ────────────────────

    [Fact]
    public async Task EnrichBatch_AlbumLevel_PopulatesChildNamesAndSubItemMetadata()
    {
        // Arrange: artist → album → 3 tracks
        var mt = await EnsureMediaTypeAsync("music");

        var artist = new MediaItem
        {
            Name = "3TEETH", HierarchyLevel = 0, MediaTypeId = mt.Id,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        _db.MediaItems.Add(artist);
        await _db.SaveChangesAsync();

        var album = new MediaItem
        {
            Name = "shutdown.exe", HierarchyLevel = 1, ParentId = artist.Id,
            Year = 2017, MediaTypeId = mt.Id,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        _db.MediaItems.Add(album);
        await _db.SaveChangesAsync();

        var track1 = new MediaItem
        {
            Name = "SHUTDOWN", HierarchyLevel = 2, ParentId = album.Id, MediaTypeId = mt.Id,
            MetadataJson = """{"fileScanner":{"filePaths":["E:/Music/3TEETH/shutdown.exe/01 - SHUTDOWN.mp3"],"duration":210}}""",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        var track2 = new MediaItem
        {
            Name = "VOIDSONG", HierarchyLevel = 2, ParentId = album.Id, MediaTypeId = mt.Id,
            MetadataJson = """{"fileScanner":{"filePaths":["E:/Music/3TEETH/shutdown.exe/02 - VOIDSONG.mp3"],"duration":253}}""",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        var track3 = new MediaItem
        {
            Name = "Eradication", HierarchyLevel = 2, ParentId = album.Id, MediaTypeId = mt.Id,
            MetadataJson = """{"fileScanner":{"filePaths":["E:/Music/3TEETH/shutdown.exe/03 - Eradication.mp3"],"duration":195}}""",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        _db.MediaItems.AddRange(track1, track2, track3);
        await _db.SaveChangesAsync();

        // Artist enrichment row must be Completed so the album is not blocked by
        // the TV-hierarchy guard (which waits for the parent to be enriched first).
        _db.MediaEnrichments.Add(new MediaItemEnrichment
        {
            MediaItemId = artist.Id,
            PluginId    = "chronicle.plugin.musicbrainz",
            ExternalId  = "artist:some-mbid",
            Status      = EnrichmentStatus.Completed,
            MaxRetries  = 3
        });

        // Enrichment row for the album (no external ID — triggers SearchAsync path)
        _db.MediaEnrichments.Add(new MediaItemEnrichment
        {
            MediaItemId = album.Id,
            PluginId    = "chronicle.plugin.musicbrainz",
            Status      = EnrichmentStatus.Pending,
            MaxRetries  = 3
        });
        await _db.SaveChangesAsync();

        // Capture the MediaSearchContext passed to SearchAsync
        MediaSearchContext? capturedCtx = null;
        var provider = new Mock<IMetadataProvider>();
        provider.Setup(p => p.PluginId).Returns("chronicle.plugin.musicbrainz");
        provider.Setup(p => p.GetSupportedMediaTypes())
            .Returns([new MediaTypeSupport { MediaTypeName = "music" }]);
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .Callback((MediaSearchContext ctx, CancellationToken _) => capturedCtx = ctx)
            .ReturnsAsync(new List<ScoredCandidate>());
        _registry.Setup(r => r.GetMetadataProvider("chronicle.plugin.musicbrainz"))
            .Returns(provider.Object);

        // Act
        await _svc.EnrichPendingAsync("chronicle.plugin.musicbrainz");

        // Assert: the context must carry child names and sub-item metadata for all 3 tracks
        capturedCtx.Should().NotBeNull();
        capturedCtx!.ChildNames.Should().NotBeNull();
        capturedCtx.ChildNames.Should().Contain("SHUTDOWN");
        capturedCtx.ChildNames.Should().Contain("VOIDSONG");
        capturedCtx.ChildNames.Should().Contain("Eradication");

        capturedCtx.SubItemMetadata.Should().NotBeNull();
        capturedCtx.SubItemMetadata!.Count.Should().Be(3);

        // The first child (track1, "01 - SHUTDOWN.mp3") should have ItemNumber=1, DurationSeconds=210
        var shutdownMeta = capturedCtx.SubItemMetadata.FirstOrDefault(s => s.Name == "SHUTDOWN");
        shutdownMeta.Should().NotBeNull();
        shutdownMeta!.ItemNumber.Should().Be(1);
        shutdownMeta.DurationSeconds.Should().Be(210);
    }

    // ── BuildSubItemMetadataTier1 tests ──────────────────────────────────────

    [Theory]
    [InlineData("01 - Kryptonite.mp3", 1)]
    [InlineData("1-01 - SHUTDOWN.mp3", 1)]   // disc-track: track is 01
    [InlineData("2-05 - Song.mp3", 5)]        // disc 2, track 5
    public void BuildSubItemMetadataTier1_ExtractsTrackNumber_FromFilenamePrefix(
        string fileName, int expectedTrack)
    {
        var item = new Chronicle.Core.Models.MediaItem
        {
            Name = "Track",
            MetadataJson = $"{{\"fileScanner\":{{\"filePaths\":[\"E:/Music/Album/{fileName}\"]}}}}"
        };
        var result = MetadataEnrichmentService.BuildSubItemMetadataTier1(item);
        result.ItemNumber.Should().Be(expectedTrack);
    }

    [Fact]
    public void BuildSubItemMetadataTier1_ExtractsDiscNumber_FromFolderPath()
    {
        var item = new Chronicle.Core.Models.MediaItem
        {
            Name = "Song",
            MetadataJson = """{"fileScanner":{"filePaths":["E:/Music/Artist/Album/Disc 2/01 - Song.mp3"],"folderPath":"E:/Music/Artist/Album/Disc 2"}}"""
        };
        var result = MetadataEnrichmentService.BuildSubItemMetadataTier1(item);
        result.DiscNumber.Should().Be(2);
    }

    [Fact]
    public void BuildSubItemMetadataTier1_NullMetadataJson_ReturnsNameOnly()
    {
        var item = new Chronicle.Core.Models.MediaItem { Name = "Track", MetadataJson = null };
        var result = MetadataEnrichmentService.BuildSubItemMetadataTier1(item);
        result.Name.Should().Be("Track");
        result.ItemNumber.Should().BeNull();
        result.DiscNumber.Should().BeNull();
    }

    [Fact]
    public void AddDurationTier2_AddsDuration_WhenPresentInJson()
    {
        var item = new Chronicle.Core.Models.MediaItem
        {
            Name = "Song",
            MetadataJson = """{"fileScanner":{"duration":247}}"""
        };
        var tier1  = new Chronicle.Plugins.Models.SiblingInfo("Song");
        var result = MetadataEnrichmentService.AddDurationTier2(tier1, item);
        result.DurationSeconds.Should().Be(247);
    }

    [Fact]
    public void AddDurationTier2_NoDuration_ReturnsTier1Unchanged()
    {
        var item = new Chronicle.Core.Models.MediaItem
        {
            Name = "Song",
            MetadataJson = """{"fileScanner":{}}"""
        };
        var tier1  = new Chronicle.Plugins.Models.SiblingInfo("Song");
        var result = MetadataEnrichmentService.AddDurationTier2(tier1, item);
        result.DurationSeconds.Should().BeNull();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task<(MediaItem, MediaItemEnrichment)> SeedItemWithStatus(
        string? externalId, EnrichmentStatus status,
        int retryCount = 0, int maxRetries = 3,
        string pluginId = "chronicle.plugin.musicbrainz",
        string? name = null)
    {
        if (_user == null!)
        {
            _user = new User { Username = "u", PasswordHash = "h", Email = "e@e.com" };
            _db.Users.Add(_user);
            _mediaType = new MediaType
            {
                Name = "music",
                DisplayName = "Music", HierarchyLevels = 3,
                HierarchyLabels = "Artist,Album,Track",
                InteractionVerb = "listened", ProgressUnit = "tracks"
            };
            _db.MediaTypes.Add(_mediaType);
            await _db.SaveChangesAsync();
        }

        var item = new MediaItem
        {
            Name = name ?? ("Item " + Guid.NewGuid().ToString("N")[..6]),
            MediaTypeId = _mediaType.Id,
            HierarchyLevel = 0,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        _db.MediaItems.Add(item);
        await _db.SaveChangesAsync();

        var row = new MediaItemEnrichment
        {
            MediaItemId = item.Id,
            PluginId    = pluginId,
            ExternalId  = externalId,
            Status      = status,
            RetryCount  = retryCount,
            MaxRetries  = maxRetries
        };
        _db.MediaEnrichments.Add(row);
        await _db.SaveChangesAsync();

        return (item, row);
    }

    // ── Cascade-reset when external ID changes ───────────────────────────────

    [Fact]
    public async Task EnrichPendingAsync_WhenExternalIdChanges_ResetsOtherPluginEnrichmentRows()
    {
        // Arrange – TMDB row is Pending with stored ExternalId "movie:550"
        // MusicBrainz row is Completed
        var item = await SeedRootItem("Fight Club", 1999);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb",        "movie:550", EnrichmentStatus.Pending);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.musicbrainz", null,        EnrichmentStatus.Completed);
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = item.Id, Source = "tmdb", ExternalId = "movie:550" });
        await _db.SaveChangesAsync();

        var provider = SetupProvider("chronicle.plugin.tmdb", "movies");
        // Provider returns a DIFFERENT external ID — triggers cascade reset for sibling rows
        provider.Setup(p => p.GetByIdAsync("movie:550", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Fight Club", ExternalId = "movie:999" });

        await _svc.EnrichPendingAsync("chronicle.plugin.tmdb");

        // TMDB row should be Completed with the new ID
        var tmdbRow = await _db.MediaEnrichments
            .FirstAsync(e => e.MediaItemId == item.Id && e.PluginId == "chronicle.plugin.tmdb");
        tmdbRow.Status.Should().Be(EnrichmentStatus.Completed);
        tmdbRow.ExternalId.Should().Be("movie:999");

        // MediaExternalId should be updated
        var extId = await _db.MediaExternalIds
            .FirstAsync(e => e.MediaItemId == item.Id && e.Source == "tmdb");
        extId.ExternalId.Should().Be("movie:999");

        // Sibling MusicBrainz row should be reset to Pending
        var mbRow = await _db.MediaEnrichments
            .FirstAsync(e => e.MediaItemId == item.Id && e.PluginId == "chronicle.plugin.musicbrainz");
        mbRow.Status.Should().Be(EnrichmentStatus.Pending);
        mbRow.RetryCount.Should().Be(0);
    }

    [Fact]
    public async Task EnrichPendingAsync_WhenExternalIdUnchanged_DoesNotResetSiblingRows()
    {
        var item = await SeedRootItem("Fight Club", 1999);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb",        "movie:550", EnrichmentStatus.Pending);
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.musicbrainz", null,        EnrichmentStatus.Completed);
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = item.Id, Source = "tmdb", ExternalId = "movie:550" });
        await _db.SaveChangesAsync();

        var provider = SetupProvider("chronicle.plugin.tmdb", "movies");
        // Provider returns the SAME external ID — no cascade
        provider.Setup(p => p.GetByIdAsync("movie:550", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Fight Club", ExternalId = "movie:550" });

        await _svc.EnrichPendingAsync("chronicle.plugin.tmdb");

        var mbRow = await _db.MediaEnrichments
            .FirstAsync(e => e.MediaItemId == item.Id && e.PluginId == "chronicle.plugin.musicbrainz");
        mbRow.Status.Should().Be(EnrichmentStatus.Completed);
    }

    [Fact]
    public async Task EnrichPendingAsync_TmdbPersonEnrichment_NormalizesExternalIdToTmdbPrefix()
    {
        // Regression test for a real production bug that produced 39,000+ duplicate Person
        // records: TMDB's GetByIdAsync returns "person:N" for a "people" item (the same
        // entity-type-prefix convention "movie:"/"tv:"/"collection:" use to dispatch the
        // right lookup), but every CastMember/CrewMember.ExternalPersonId this same plugin
        // writes when a person shows up in a movie/show's credits uses "tmdb:N" instead. A
        // person enriched via BOTH paths (nearly everyone, eventually) ended up with two
        // different (Source="tmdb", ExternalId=...) rows -- "person:12898" from this
        // enrichment path and "tmdb:12898" from credit-derived stub creation -- so the
        // "is this id already owned by another item" duplicate check could never match them,
        // and a second stub for the exact same real person got created every time.
        var peopleType = new MediaType
        {
            Name = "people", IsPersonType = true, DisplayName = "People", HierarchyLevels = 1,
            HierarchyLabels = "Person", InteractionVerb = "viewed", ProgressUnit = "percent",
        };
        _db.MediaTypes.Add(peopleType);
        await _db.SaveChangesAsync();
        var item = new MediaItem
        {
            Name = "Tim Allen", MediaTypeId = peopleType.Id,
            HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(item);
        await _db.SaveChangesAsync();
        await SeedEnrichmentRow(item.Id, "chronicle.plugin.tmdb", null, EnrichmentStatus.Pending);

        var provider = SetupProvider("chronicle.plugin.tmdb", "people");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>
            {
                new(new MediaMetadata { Title = "Tim Allen", ExternalId = "person:12898" }, Score: 80),
            });
        provider.Setup(p => p.GetByIdAsync("person:12898", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Tim Allen", ExternalId = "person:12898" });

        await _svc.EnrichPendingAsync("chronicle.plugin.tmdb");

        var extId = await _db.MediaExternalIds
            .FirstAsync(e => e.MediaItemId == item.Id && e.Source == "tmdb");
        extId.ExternalId.Should().Be("tmdb:12898");
    }

    [Fact]
    public async Task EnrichPendingAsync_ImdbPersonEnrichment_KeepsTheImdbPrefixOnPeopleOnly()
    {
        // Same bug class as the TMDB test above: IMDb credits carry ExternalPersonId
        // "imdb:nm…", which PersonResolutionService stores verbatim, so a person matched
        // directly by the IMDb plugin must store that same form, not the bare "nm…" every
        // other "imdb:" id is stripped to. Titles keep the bare "tt…" form other plugins share.
        var peopleType = new MediaType
        {
            Name = "people", IsPersonType = true, DisplayName = "People", HierarchyLevels = 1,
            HierarchyLabels = "Person", InteractionVerb = "viewed", ProgressUnit = "percent",
        };
        _db.MediaTypes.Add(peopleType);
        await _db.SaveChangesAsync();
        var person = new MediaItem
        {
            Name = "Keanu Reeves", MediaTypeId = peopleType.Id,
            HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(person);
        await _db.SaveChangesAsync();
        await SeedEnrichmentRow(person.Id, "chronicle.plugin.imdb", null, EnrichmentStatus.Pending);

        var provider = SetupProvider("chronicle.plugin.imdb", "people");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>
            {
                new(new MediaMetadata { Title = "Keanu Reeves", ExternalId = "imdb:nm0000206" }, Score: 100),
            });
        provider.Setup(p => p.GetByIdAsync("imdb:nm0000206", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "Keanu Reeves", ExternalId = "imdb:nm0000206" });

        await _svc.EnrichPendingAsync("chronicle.plugin.imdb");

        var extId = await _db.MediaExternalIds
            .FirstAsync(e => e.MediaItemId == person.Id && e.Source == "imdb");
        extId.ExternalId.Should().Be("imdb:nm0000206");
    }

    [Fact]
    public async Task EnrichPendingAsync_ImdbTitleEnrichment_StoresTheBareTtIdOtherPluginsShare()
    {
        var moviesType = new MediaType
        {
            Name = "movies", DisplayName = "Movies", HierarchyLevels = 1,
            InteractionVerb = "watched", ProgressUnit = "minutes",
        };
        _db.MediaTypes.Add(moviesType);
        await _db.SaveChangesAsync();
        var movie = new MediaItem
        {
            Name = "The Matrix", Year = 1999, MediaTypeId = moviesType.Id,
            HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(movie);
        await _db.SaveChangesAsync();
        await SeedEnrichmentRow(movie.Id, "chronicle.plugin.imdb", null, EnrichmentStatus.Pending);

        var provider = SetupProvider("chronicle.plugin.imdb", "movies");
        provider.Setup(p => p.SearchAsync(It.IsAny<MediaSearchContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ScoredCandidate>
            {
                new(new MediaMetadata { Title = "The Matrix", Year = 1999, ExternalId = "imdb:tt0133093" }, Score: 80),
            });
        provider.Setup(p => p.GetByIdAsync("imdb:tt0133093", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { Title = "The Matrix", Year = 1999, ExternalId = "imdb:tt0133093" });

        await _svc.EnrichPendingAsync("chronicle.plugin.imdb");

        var extId = await _db.MediaExternalIds
            .FirstAsync(e => e.MediaItemId == movie.Id && e.Source == "imdb");
        extId.ExternalId.Should().Be("tt0133093");
    }

    private static IServiceScopeFactory BuildScopeFactory(ChronicleDbContext db, IPluginRegistry registry)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton(registry);
        var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IServiceScopeFactory>();
    }

    public void Dispose() => _db.Dispose();
}
