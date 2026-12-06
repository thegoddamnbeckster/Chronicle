using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Services;
using Chronicle.Services.Plugins;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Chronicle.Tests.Unit.Services;

/// <summary>A library with a hierarchy: an album held in several copies beneath its artist (docs/plans/2026-12-05-discogs-host-changes.md section 4).</summary>
public class LibraryCopiesTests : IDisposable
{
    private const string Plugin = "chronicle.plugin.discogs";
    private readonly ChronicleDbContext _db;
    private readonly GameLibraryImporter _imp;

    public LibraryCopiesTests()
    {
        RegistryFixtures.LoadBuiltIns();
        _db = new ChronicleDbContext(new DbContextOptionsBuilder<ChronicleDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        _db.MediaTypes.Add(new MediaType { Id = 60, Name = "music", DisplayName = "Music", HierarchyLevels = 3, CreatedAt = DateTime.UtcNow });
        _db.Users.Add(new User { Id = 1, Username = "u", Email = "u@x", PasswordHash = "x" });
        _db.SaveChanges();
        var registry = new Mock<IPluginRegistry>();
        registry.Setup(r => r.GetMetadataProviderEntries()).Returns([]);
        _imp = new GameLibraryImporter(registry.Object, Mock.Of<IMetadataResolutionService>(), NullLogger.Instance);
    }

    public void Dispose() => _db.Dispose();

    private static ImportedLibraryEntry Copy(string release, string key, string album = "The Better Life", string artist = "3 Doors Down", long artistId = 166483,
        bool wish = false, int? rating = null, string master = "89116") => new(
        ExternalId: $"discogs:master:{master}", AdditionalIds: new Dictionary<string, string>(), MediaType: "music", Title: album, Year: 2000,
        Platform: "Vinyl", StoreSource: "discogs", PlaytimeMinutes: null, LastPlayedAt: null, AcquiredAt: null, OwnedViaSubscription: false,
        IsWishlist: wish, RawJson: "{\"notes\":\"signed\"}")
    {
        OwnershipKey = key, Level = 1, UserRating = rating, Details = "{\"condition\":\"VG+\"}",
        Lineage = [new ImportedLineage(artist, $"discogs:artist:{artistId}")],
    };

    private Task<GameLibraryResult> Run(bool complete, params ImportedLibraryEntry[] e) => _imp.ImportAsync(_db, Plugin, "Discogs", 1, e, default, complete);

    [Fact]
    public async Task TwoCopiesOfOneAlbum_AreOneItemBeneathItsArtist_AndTwoOwnershipRows()
    {
        await Run(false, Copy("1", "release:1#10"), Copy("2", "release:2#11"));

        var albums = _db.MediaItems.Where(m => m.HierarchyLevel == 1).ToList();
        albums.Should().ContainSingle();
        var artist = _db.MediaItems.Single(m => m.HierarchyLevel == 0);
        artist.Name.Should().Be("3 Doors Down");
        albums[0].ParentId.Should().Be(artist.Id);
        _db.UserGameOwnerships.Select(o => o.SourceId).Should().BeEquivalentTo("release:1#10", "release:2#11");
        _db.UserGameOwnerships.Should().OnlyContain(o => o.MediaItemId == albums[0].Id && o.DetailsJson != null);
        _db.MediaExternalIds.Count(e => e.ExternalId == "discogs:master:89116").Should().Be(1);
    }

    [Fact]
    public async Task TheSharedItem_NeverCarriesTheCopysRecord()
    {
        await Run(false, Copy("1", "release:1#10"));
        _db.MediaItems.Where(m => m.HierarchyLevel == 1).Select(m => m.MetadataJson).Single().Should().BeNull();
    }

    [Fact]
    public async Task AnAlbumAlreadyHeldUnderItsId_IsTakenWhereverItSits_AndItsIdIsNeverReplaced()
    {
        var artist = new MediaItem { Name = "Someone Else Entirely", MediaTypeId = 60, HierarchyLevel = 0, NormalizedName = "x", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(artist); _db.SaveChanges();
        var album = new MediaItem { Name = "Better Life", MediaTypeId = 60, HierarchyLevel = 1, ParentId = artist.Id, NormalizedName = "better life", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(album); _db.SaveChanges();
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = album.Id, Source = "discogs", ExternalId = "discogs:master:89116" });
        _db.SaveChanges();

        await Run(false, Copy("1", "release:1#10"));

        _db.MediaItems.Count(m => m.HierarchyLevel == 1).Should().Be(1);
        _db.UserGameOwnerships.Single().MediaItemId.Should().Be(album.Id);

        // A different id from the same source on an item that matches by name is a different album: a second item is made, the id is not replaced.
        await Run(false, Copy("9", "release:9#12", album: "Better Life", master: "555"));
        _db.MediaItems.Count(m => m.HierarchyLevel == 1).Should().Be(2);
        _db.MediaExternalIds.Single(e => e.MediaItemId == album.Id && e.Source == "discogs").ExternalId.Should().Be("discogs:master:89116");
    }

    [Fact]
    public async Task ACopyEndsTheWishForTheSameAlbum()
    {
        await Run(false, Copy("1", "release:1#want", wish: true));
        await Run(false, Copy("1", "release:1#10"));

        var wish = _db.UserGameOwnerships.Single(o => o.IsWishlist);
        wish.WishEndedAt.Should().NotBeNull();
        _db.UserGameOwnerships.Single(o => !o.IsWishlist).WishEndedAt.Should().BeNull();
    }

    [Fact]
    public async Task ARating_IsWrittenOnce_AndAChangedRatingIsLeftAlone()
    {
        await Run(false, Copy("1", "release:1#10", rating: 8));
        var lib = _db.UserLibraries.Single();
        lib.UserRating.Should().Be(8);

        lib.UserRating = 3; _db.SaveChanges();     // the user changed it
        await Run(false, Copy("1", "release:1#10", rating: 8));
        _db.UserLibraries.Single().UserRating.Should().Be(3);
    }

    [Fact]
    public async Task ADeletedAlbum_IsNotRecreated_AndACopyNoLongerReported_IsMarkedNotDeleted()
    {
        await Run(true, Copy("1", "release:1#10"), Copy("2", "release:2#11"), Copy("3", "release:3#12"), Copy("4", "release:4#13"), Copy("5", "release:5#14"), Copy("6", "release:6#15"));
        await Run(true, Copy("1", "release:1#10"), Copy("2", "release:2#11"), Copy("3", "release:3#12"), Copy("4", "release:4#13"), Copy("5", "release:5#14"));

        _db.UserGameOwnerships.Single(o => o.SourceId == "release:6#15").NotReportedSince.Should().NotBeNull();
        _db.UserGameOwnerships.Count().Should().Be(6);

        // It returns: the mark goes.
        await Run(true, Copy("1", "release:1#10"), Copy("2", "release:2#11"), Copy("3", "release:3#12"), Copy("4", "release:4#13"), Copy("5", "release:5#14"), Copy("6", "release:6#15"));
        _db.UserGameOwnerships.Single(o => o.SourceId == "release:6#15").NotReportedSince.Should().BeNull();

        // The user deletes the album: its rows become tombstones and an import does not recreate it.
        var itemId = _db.UserGameOwnerships.First().MediaItemId!.Value;
        foreach (var o in _db.UserGameOwnerships.Where(o => o.MediaItemId == itemId)) o.MediaItemId = null;
        _db.SaveChanges();
        var again = await Run(true, Copy("1", "release:1#10"));
        again.Skipped.Should().Be(1);
    }

    [Fact]
    public async Task ALibrarySuspiciouslyShort_MarksNothing_UntilItHappensTwice()
    {
        var all = Enumerable.Range(1, 10).Select(i => Copy($"{i}", $"release:{i}#{i}", album: $"A{i}", master: $"{i}")).ToArray();
        await Run(true, all);
        var first = await Run(true, all.Take(5).ToArray());
        first.Notes.Should().ContainSingle();
        _db.UserGameOwnerships.Should().OnlyContain(o => o.NotReportedSince == null);

        await Run(true, all.Take(5).ToArray());     // the same shortfall again is accepted
        _db.UserGameOwnerships.Count(o => o.NotReportedSince != null).Should().Be(5);
    }
}
