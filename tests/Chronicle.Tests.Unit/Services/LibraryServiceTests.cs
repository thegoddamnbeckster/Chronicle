using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chronicle.Tests.Unit.Services;

public class LibraryServiceTests
{
    private static ChronicleDbContext MakeDb()
    {
        var opts = new DbContextOptionsBuilder<ChronicleDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new ChronicleDbContext(opts);
    }

    // ── GetEntryAsync / GetEntriesForMediaItemsAsync ─────────────────────────────
    // Root-caused live (2026-09-08): the media detail page used to find "its own" entry by
    // fetching the entire catalog's library rows client-side (~88,500 entries, ~140MB at that
    // catalog's size) -- for all practical purposes never completing, so a completed/rated item
    // displayed as if it had never been tracked. These two methods are the targeted replacement:
    // one item, or a small known set of items, instead of everything.

    [Fact]
    public async Task GetEntryAsync_ReturnsTheEntryWithMediaItemAndTypeLoaded()
    {
        var db = MakeDb();
        var mt = new MediaType { Name = "Movies", HierarchyLevels = 1, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();
        var item = new MediaItem { Name = "Fast X", MediaTypeId = mt.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync();
        db.UserLibraries.Add(new UserLibrary
        {
            UserId = 1, MediaItemId = item.Id, Status = LibraryStatus.Completed, UserRating = 7,
            AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        var entry = await svc.GetEntryAsync(userId: 1, mediaItemId: item.Id);

        Assert.NotNull(entry);
        Assert.Equal(LibraryStatus.Completed, entry!.Status);
        Assert.Equal(7, entry.UserRating);
        Assert.NotNull(entry.MediaItem);
        Assert.Equal("Movies", entry.MediaItem!.MediaType?.Name);
    }

    [Fact]
    public async Task GetEntryAsync_NoEntryForThatUser_ReturnsNull()
    {
        var db = MakeDb();
        var mt = new MediaType { Name = "Movies", HierarchyLevels = 1, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();
        var item = new MediaItem { Name = "Untracked", MediaTypeId = mt.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync();
        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        var entry = await svc.GetEntryAsync(userId: 1, mediaItemId: item.Id);

        Assert.Null(entry);
    }

    [Fact]
    public async Task GetEntriesForMediaItemsAsync_ReturnsOnlyEntriesThatExist_ForTheRequestedIds()
    {
        var db = MakeDb();
        var mt = new MediaType { Name = "tv", HierarchyLevels = 3, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();
        var ep1 = new MediaItem { Name = "Episode 1", MediaTypeId = mt.Id, HierarchyLevel = 2, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var ep2 = new MediaItem { Name = "Episode 2", MediaTypeId = mt.Id, HierarchyLevel = 2, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var ep3 = new MediaItem { Name = "Episode 3 (untracked)", MediaTypeId = mt.Id, HierarchyLevel = 2, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.AddRange(ep1, ep2, ep3);
        await db.SaveChangesAsync();
        db.UserLibraries.AddRange(
            new UserLibrary { UserId = 1, MediaItemId = ep1.Id, Status = LibraryStatus.Watching, ResumePositionPercent = 42.5, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow },
            new UserLibrary { UserId = 1, MediaItemId = ep2.Id, Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow },
            // A different user's row for ep3 must not leak into user 1's results.
            new UserLibrary { UserId = 2, MediaItemId = ep3.Id, Status = LibraryStatus.Watching, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        var entries = (await svc.GetEntriesForMediaItemsAsync(userId: 1, [ep1.Id, ep2.Id, ep3.Id])).ToList();

        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.MediaItemId == ep1.Id && e.ResumePositionPercent == 42.5);
        Assert.Contains(entries, e => e.MediaItemId == ep2.Id && e.Status == LibraryStatus.Completed);
        Assert.DoesNotContain(entries, e => e.MediaItemId == ep3.Id);
    }

    [Fact]
    public async Task GetEntriesForMediaItemsAsync_EmptyIdList_ReturnsEmptyWithoutQuerying()
    {
        var db = MakeDb();
        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        var entries = await svc.GetEntriesForMediaItemsAsync(userId: 1, []);

        Assert.Empty(entries);
    }

    // ── ClearAllAsync ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ClearAllAsync_EmptyLibrary_ReturnsZero()
    {
        var db = MakeDb();
        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        var removed = await svc.ClearAllAsync(userId: 1);

        Assert.Equal(0, removed);
    }

    [Fact]
    public async Task ClearAllAsync_ExclusiveItems_DeletesLibraryEntriesAndMediaItems()
    {
        var db = MakeDb();

        // Arrange: media type + 2 exclusive media items for user 1
        var mt = new MediaType { Name = "Movies", HierarchyLevels = 1, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();

        var item1 = new MediaItem { Name = "A", MediaTypeId = mt.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var item2 = new MediaItem { Name = "B", MediaTypeId = mt.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.AddRange(item1, item2);
        await db.SaveChangesAsync();

        db.UserLibraries.AddRange(
            new UserLibrary { UserId = 1, MediaItemId = item1.Id, Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow },
            new UserLibrary { UserId = 1, MediaItemId = item2.Id, Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        // Act
        var removed = await svc.ClearAllAsync(userId: 1);

        // Assert
        Assert.Equal(2, removed);
        Assert.Empty(db.UserLibraries.Where(l => l.UserId == 1));
        Assert.Empty(db.MediaItems); // both items deleted because they're exclusive to user 1
    }

    [Fact]
    public async Task ClearAllAsync_SharedItem_PreservesMediaItemButRemovesLibraryEntry()
    {
        var db = MakeDb();

        var mt = new MediaType { Name = "Movies", HierarchyLevels = 1, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();

        var sharedItem = new MediaItem { Name = "Shared", MediaTypeId = mt.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(sharedItem);
        await db.SaveChangesAsync();

        // Both user 1 and user 2 have this item
        db.UserLibraries.AddRange(
            new UserLibrary { UserId = 1, MediaItemId = sharedItem.Id, Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow },
            new UserLibrary { UserId = 2, MediaItemId = sharedItem.Id, Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        // Act: user 1 clears their library
        var removed = await svc.ClearAllAsync(userId: 1);

        // Assert: user 1's library entry gone, MediaItem preserved, user 2's entry intact
        Assert.Equal(1, removed);
        Assert.Empty(db.UserLibraries.Where(l => l.UserId == 1));
        Assert.Single(db.UserLibraries.Where(l => l.UserId == 2));
        Assert.Single(db.MediaItems); // preserved because it's shared
    }

    [Fact]
    public async Task ClearAllAsync_HierarchicalItems_DeletesDescendants()
    {
        var db = MakeDb();

        var mt = new MediaType { Name = "TV", HierarchyLevels = 3, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();

        // Show → Season → Episode (all exclusive to user 1)
        var show    = new MediaItem { Name = "Show",    MediaTypeId = mt.Id, HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(show);
        await db.SaveChangesAsync();

        var season  = new MediaItem { Name = "Season 1", MediaTypeId = mt.Id, HierarchyLevel = 1, ParentId = show.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(season);
        await db.SaveChangesAsync();

        var episode = new MediaItem { Name = "Ep 1",    MediaTypeId = mt.Id, HierarchyLevel = 2, ParentId = season.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(episode);
        await db.SaveChangesAsync();

        // Library entry only on the show (root)
        db.UserLibraries.Add(new UserLibrary { UserId = 1, MediaItemId = show.Id, Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        // Act
        var removed = await svc.ClearAllAsync(userId: 1);

        // Assert: all 3 items deleted
        Assert.Equal(1, removed); // 1 library entry removed
        Assert.Empty(db.MediaItems); // show + season + episode all gone
    }

    // ── GetForUserAsync rootOnly ───────────────────────────────────────────────

    [Fact]
    public async Task GetForUserAsync_RootOnly_ReturnsOnlyRootItems()
    {
        var db = MakeDb();

        var mt = new MediaType { Name = "TV", HierarchyLevels = 3, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();

        var show    = new MediaItem { Name = "Show",     MediaTypeId = mt.Id, HierarchyLevel = 0, ParentId = null, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var season  = new MediaItem { Name = "Season 1", MediaTypeId = mt.Id, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.AddRange(show, season);
        await db.SaveChangesAsync();

        // Set up parent after save so we have show.Id
        season.ParentId = show.Id;
        await db.SaveChangesAsync();

        db.UserLibraries.AddRange(
            new UserLibrary { UserId = 1, MediaItemId = show.Id,   Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow },
            new UserLibrary { UserId = 1, MediaItemId = season.Id, Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        // Act
        var results = (await svc.GetForUserAsync(1, rootOnly: true)).ToList();

        // Assert: only the show (root) returned, not the season (child)
        Assert.Single(results);
        Assert.Equal(show.Id, results[0].MediaItemId);
    }

    // ── IsTrackable ("people" and other reference/catalog types) ────────────────

    [Fact]
    public async Task GetForUserAsync_NonTrackableMediaType_NeitherReturnedNorAutoTracked()
    {
        var db = MakeDb();

        var trackable = new MediaType { Name = "movies", HierarchyLevels = 1, IsTrackable = true, CreatedAt = DateTime.UtcNow };
        var people    = new MediaType { Name = "people", IsPersonType = true, HierarchyLevels = 1, IsTrackable = false, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.AddRange(trackable, people);
        await db.SaveChangesAsync();

        var movie  = new MediaItem { Name = "A Movie",  MediaTypeId = trackable.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var person = new MediaItem { Name = "Some Actor", MediaTypeId = people.Id,  CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.AddRange(movie, person);
        await db.SaveChangesAsync();

        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        // Act: neither item has a UserLibrary row yet -- GetForUserAsync auto-creates
        // Unwatched rows for every root item it returns.
        var results = (await svc.GetForUserAsync(1, rootOnly: true)).ToList();

        // Assert: only the trackable movie comes back, and only it got an auto-created row.
        Assert.Single(results);
        Assert.Equal(movie.Id, results[0].MediaItemId);
        Assert.False(await db.UserLibraries.AnyAsync(l => l.MediaItemId == person.Id));
    }

    // ── GetForUserAsync performance rewrite (2026-09-07) ─────────────────────────
    // Root-caused live as the actual cause of "loading is still comparatively slow": the
    // previous implementation loaded every trackable MediaItem in the whole catalog before
    // sorting/filtering/paging in memory (13.8s for ~88K items on this user's real catalog).
    // The rewrite pushes the LEFT JOIN, status filter, sort, and Skip/Take to the database and
    // only auto-creates/materializes the current page's items -- these tests lock in the two
    // behaviors that change under the hood even though the public contract doesn't.

    [Fact]
    public async Task GetForUserAsync_OnlyAutoCreatesRowsForTheCurrentPage_NotTheWholeCatalog()
    {
        var db = MakeDb();

        var mt = new MediaType { Name = "movies", HierarchyLevels = 1, IsTrackable = true, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();

        // 5 untracked items, none with a UserLibrary row yet.
        var items = Enumerable.Range(1, 5)
            .Select(i => new MediaItem { Name = $"Movie {i}", MediaTypeId = mt.Id, CreatedAt = DateTime.UtcNow.AddMinutes(-i), UpdatedAt = DateTime.UtcNow })
            .ToList();
        db.MediaItems.AddRange(items);
        await db.SaveChangesAsync();

        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        // Act: ask for just 1 item on page 1.
        var results = (await svc.GetForUserAsync(1, page: 1, perPage: 1)).ToList();

        // Assert: exactly one UserLibrary row now exists -- the previous implementation would
        // have auto-created all 5 up front regardless of perPage.
        Assert.Single(results);
        Assert.Equal(1, await db.UserLibraries.CountAsync(l => l.UserId == 1));
    }

    [Fact]
    public async Task GetForUserAsync_SortsTrackedAndUntrackedItemsTogetherByEffectiveUpdatedAt()
    {
        var db = MakeDb();

        var mt = new MediaType { Name = "movies", HierarchyLevels = 1, IsTrackable = true, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();

        var now = DateTime.UtcNow;
        // Tracked item, updated recently -- should sort first.
        var recentlyTracked = new MediaItem { Name = "Recently Tracked", MediaTypeId = mt.Id, CreatedAt = now.AddDays(-10), UpdatedAt = now };
        // Untracked item, but created very recently -- falls back to MediaItem.CreatedAt for
        // sorting (never touched, so it's neither "just updated" nor arbitrarily first).
        var recentlyAddedUntracked = new MediaItem { Name = "Recently Added, Untracked", MediaTypeId = mt.Id, CreatedAt = now.AddMinutes(-1), UpdatedAt = now };
        // Tracked item, updated long ago -- should sort last.
        var staleTracked = new MediaItem { Name = "Stale Tracked", MediaTypeId = mt.Id, CreatedAt = now.AddDays(-30), UpdatedAt = now };
        db.MediaItems.AddRange(recentlyTracked, recentlyAddedUntracked, staleTracked);
        await db.SaveChangesAsync();

        db.UserLibraries.AddRange(
            new UserLibrary { UserId = 1, MediaItemId = recentlyTracked.Id, Status = LibraryStatus.Watching, AddedAt = now.AddDays(-10), UpdatedAt = now },
            new UserLibrary { UserId = 1, MediaItemId = staleTracked.Id, Status = LibraryStatus.Completed, AddedAt = now.AddDays(-30), UpdatedAt = now.AddDays(-30) });
        await db.SaveChangesAsync();

        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        var results = (await svc.GetForUserAsync(1, perPage: 10)).ToList();

        Assert.Equal(
            new[] { recentlyTracked.Id, recentlyAddedUntracked.Id, staleTracked.Id },
            results.Select(r => r.MediaItemId));
    }

    [Fact]
    public async Task AddAsync_NonTrackableMediaType_ThrowsNotTrackableMediaException()
    {
        var db = MakeDb();

        var people = new MediaType { Name = "people", IsPersonType = true, HierarchyLevels = 1, IsTrackable = false, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(people);
        await db.SaveChangesAsync();

        var person = new MediaItem { Name = "Some Actor", MediaTypeId = people.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(person);
        await db.SaveChangesAsync();

        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        await Assert.ThrowsAsync<Chronicle.Core.Exceptions.NotTrackableMediaException>(
            () => svc.AddAsync(1, new AddToLibraryRequest(person.Id, LibraryStatus.Watching)));
    }

    // ── ResetWatchProgressAsync ───────────────────────────────────────────────

    [Fact]
    public async Task ResetWatchProgressAsync_ClearsStatusAndProgress_ButNeverTouchesInteractionEvents()
    {
        var db = MakeDb();
        var mt = new MediaType { Name = "Movies", HierarchyLevels = 1, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();
        var item = new MediaItem { Name = "Fast X", MediaTypeId = mt.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync();
        db.UserLibraries.Add(new UserLibrary
        {
            UserId = 1, MediaItemId = item.Id, Status = LibraryStatus.Completed,
            StartedAt = DateTime.UtcNow.AddDays(-3), CompletedAt = DateTime.UtcNow,
            ResumePositionPercent = 42.0, ResumeUpdatedAt = DateTime.UtcNow,
            LastKnownProgressPercent = 100.0, LastKnownProgressAt = DateTime.UtcNow,
            AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        // Two prior watch-through events -- these represent the "watch count" and must survive
        // a reset untouched, so a future rewatch keeps counting from 2, not resets to 0.
        db.InteractionEvents.Add(new InteractionEvent
        {
            UserId = 1, MediaItemId = item.Id, ProgressPercent = 100, MarkedAsWatched = true,
            Timestamp = DateTime.UtcNow.AddDays(-10), DeviceName = "test",
        });
        db.InteractionEvents.Add(new InteractionEvent
        {
            UserId = 1, MediaItemId = item.Id, ProgressPercent = 100, MarkedAsWatched = true,
            Timestamp = DateTime.UtcNow, DeviceName = "test",
        });
        await db.SaveChangesAsync();
        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        var count = await svc.ResetWatchProgressAsync(actingUserId: 1, mediaItemId: item.Id, applyToAllUsers: false);

        Assert.Equal(1, count);
        var entry = await db.UserLibraries.SingleAsync(l => l.MediaItemId == item.Id);
        Assert.Equal(LibraryStatus.Unwatched, entry.Status);
        Assert.Null(entry.StartedAt);
        Assert.Null(entry.CompletedAt);
        Assert.Null(entry.ResumePositionPercent);
        Assert.Null(entry.ResumeUpdatedAt);
        Assert.Null(entry.LastKnownProgressPercent);
        Assert.Null(entry.LastKnownProgressAt);

        Assert.Equal(2, await db.InteractionEvents.CountAsync(e => e.MediaItemId == item.Id && e.MarkedAsWatched));
    }

    [Fact]
    public async Task ResetWatchProgressAsync_CascadesToDescendants_ShowResetsItsEpisodesToo()
    {
        var db = MakeDb();
        var mt = new MediaType { Name = "tv", HierarchyLevels = 3, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();
        var show = new MediaItem { Name = "Picard", MediaTypeId = mt.Id, HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(show);
        await db.SaveChangesAsync();
        var season = new MediaItem { Name = "Season 1", MediaTypeId = mt.Id, HierarchyLevel = 1, ParentId = show.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(season);
        await db.SaveChangesAsync();
        var episode = new MediaItem { Name = "Remembrance", MediaTypeId = mt.Id, HierarchyLevel = 2, ParentId = season.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(episode);
        await db.SaveChangesAsync();
        db.UserLibraries.Add(new UserLibrary { UserId = 1, MediaItemId = episode.Id, Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        var count = await svc.ResetWatchProgressAsync(actingUserId: 1, mediaItemId: show.Id, applyToAllUsers: false);

        Assert.Equal(1, count);
        var episodeEntry = await db.UserLibraries.SingleAsync(l => l.MediaItemId == episode.Id);
        Assert.Equal(LibraryStatus.Unwatched, episodeEntry.Status);
    }

    [Fact]
    public async Task ResetWatchProgressAsync_StampsWatchResetAt_AndGivesRowlessEpisodesAnUnwatchedRowWithTheStamp()
    {
        // A Kodi device can still report an episode watched that Chronicle has no row for; without
        // a row carrying the reset stamp that stale playcount would be pulled straight back in.
        var db = MakeDb();
        var mt = new MediaType { Name = "tv", HierarchyLevels = 3, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();
        var show = new MediaItem { Name = "Stuart", MediaTypeId = mt.Id, HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(show);
        await db.SaveChangesAsync();
        var season = new MediaItem { Name = "Season 1", MediaTypeId = mt.Id, HierarchyLevel = 1, ParentId = show.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(season);
        await db.SaveChangesAsync();
        var withRow = new MediaItem { Name = "E1", MediaTypeId = mt.Id, HierarchyLevel = 2, ParentId = season.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var rowless = new MediaItem { Name = "E2", MediaTypeId = mt.Id, HierarchyLevel = 2, ParentId = season.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.AddRange(withRow, rowless);
        await db.SaveChangesAsync();
        db.UserLibraries.Add(new UserLibrary { UserId = 1, MediaItemId = withRow.Id, Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);
        var before = DateTime.Now.AddSeconds(-1); // the stamp is the server local clock, see LibraryService

        await svc.ResetWatchProgressAsync(actingUserId: 1, mediaItemId: show.Id, applyToAllUsers: false);

        var rows = await db.UserLibraries.Where(l => l.UserId == 1).ToListAsync();
        Assert.Equal(2, rows.Count); // the two episodes -- never a row invented for the show/season themselves
        Assert.All(rows, r =>
        {
            Assert.Equal(LibraryStatus.Unwatched, r.Status);
            Assert.NotNull(r.WatchResetAt);
            Assert.True(r.WatchResetAt >= before);
        });
    }

    [Fact]
    public async Task ResetWatchProgressAsync_NotApplyToAllUsers_OnlyResetsActingUsersOwnEntry()
    {
        var db = MakeDb();
        var mt = new MediaType { Name = "Movies", HierarchyLevels = 1, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();
        var item = new MediaItem { Name = "Fast X", MediaTypeId = mt.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync();
        db.UserLibraries.Add(new UserLibrary { UserId = 1, MediaItemId = item.Id, Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.UserLibraries.Add(new UserLibrary { UserId = 2, MediaItemId = item.Id, Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        var count = await svc.ResetWatchProgressAsync(actingUserId: 1, mediaItemId: item.Id, applyToAllUsers: false);

        Assert.Equal(1, count);
        Assert.Equal(LibraryStatus.Unwatched, (await db.UserLibraries.SingleAsync(l => l.UserId == 1)).Status);
        Assert.Equal(LibraryStatus.Completed, (await db.UserLibraries.SingleAsync(l => l.UserId == 2)).Status);
    }

    [Fact]
    public async Task ResetWatchProgressAsync_ApplyToAllUsers_ResetsEveryUsersEntry()
    {
        var db = MakeDb();
        var mt = new MediaType { Name = "Movies", HierarchyLevels = 1, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();
        var item = new MediaItem { Name = "Fast X", MediaTypeId = mt.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync();
        db.UserLibraries.Add(new UserLibrary { UserId = 1, MediaItemId = item.Id, Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.UserLibraries.Add(new UserLibrary { UserId = 2, MediaItemId = item.Id, Status = LibraryStatus.Completed, AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var svc = new LibraryService(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

        var count = await svc.ResetWatchProgressAsync(actingUserId: 1, mediaItemId: item.Id, applyToAllUsers: true);

        Assert.Equal(2, count);
        Assert.All(await db.UserLibraries.Where(l => l.MediaItemId == item.Id).ToListAsync(),
            l => Assert.Equal(LibraryStatus.Unwatched, l.Status));
    }

    // ── SetWatchStateAsync ────────────────────────────────────────────────────

    private static async Task<(ChronicleDbContext Db, MediaItem Show, MediaItem Season, MediaItem Episode)> MakeShowAsync()
    {
        var db = MakeDb();
        var mt = new MediaType { Name = "tv", HierarchyLevels = 3, CreatedAt = DateTime.UtcNow };
        db.MediaTypes.Add(mt);
        await db.SaveChangesAsync();
        var show = new MediaItem { Name = "Show", MediaTypeId = mt.Id };
        db.MediaItems.Add(show);
        await db.SaveChangesAsync();
        var season = new MediaItem { Name = "Season 1", MediaTypeId = mt.Id, ParentId = show.Id, HierarchyLevel = 1 };
        db.MediaItems.Add(season);
        await db.SaveChangesAsync();
        var episode = new MediaItem { Name = "Pilot", MediaTypeId = mt.Id, ParentId = season.Id, HierarchyLevel = 2 };
        db.MediaItems.Add(episode);
        await db.SaveChangesAsync();
        return (db, show, season, episode);
    }

    private static LibraryService MakeService(ChronicleDbContext db) =>
        new(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryService>.Instance);

    [Fact]
    public async Task SetWatchStateAsync_Watched_CompletesTheItemAndEverythingUnderIt_ButNothingAbove()
    {
        var (db, show, season, episode) = await MakeShowAsync();

        var changed = await MakeService(db).SetWatchStateAsync(1, season.Id, watched: true);

        Assert.Equal(2, changed);
        var rows = await db.UserLibraries.ToListAsync();
        Assert.All(rows, r => Assert.Equal(LibraryStatus.Completed, r.Status));
        Assert.All(rows, r => Assert.NotNull(r.CompletedAt));
        Assert.Equal(new[] { season.Id, episode.Id }, rows.Select(r => r.MediaItemId).Order().ToArray());
        Assert.DoesNotContain(rows, r => r.MediaItemId == show.Id);
    }

    [Fact]
    public async Task SetWatchStateAsync_Watched_KeepsTheDateOfAnItemAlreadyWatched()
    {
        var (db, _, _, episode) = await MakeShowAsync();
        var seen = new DateTime(2020, 1, 1);
        db.UserLibraries.Add(new UserLibrary { UserId = 1, MediaItemId = episode.Id, Status = LibraryStatus.Completed, CompletedAt = seen });
        await db.SaveChangesAsync();

        await MakeService(db).SetWatchStateAsync(1, episode.Id, watched: true);

        Assert.Equal(seen, (await db.UserLibraries.SingleAsync()).CompletedAt);
    }

    [Fact]
    public async Task SetWatchStateAsync_Unwatched_HoldsBackOldClaimsWithoutRestartingThePlayCount()
    {
        var (db, show, _, episode) = await MakeShowAsync();
        db.UserLibraries.Add(new UserLibrary { UserId = 1, MediaItemId = episode.Id, Status = LibraryStatus.Completed, CompletedAt = DateTime.UtcNow });
        db.UserLibraries.Add(new UserLibrary { UserId = 2, MediaItemId = episode.Id, Status = LibraryStatus.Completed });
        await db.SaveChangesAsync();

        await MakeService(db).SetWatchStateAsync(1, show.Id, watched: false);

        var mine = await db.UserLibraries.SingleAsync(l => l.UserId == 1 && l.MediaItemId == episode.Id);
        Assert.Equal(LibraryStatus.Unwatched, mine.Status);
        Assert.Null(mine.CompletedAt);
        Assert.Null(mine.WatchResetAt);
        Assert.Equal(mine.UnwatchedAt, mine.WatchClaimsCutoffAt);
        Assert.NotNull(mine.UnwatchedAt);
        Assert.Equal(LibraryStatus.Completed, (await db.UserLibraries.SingleAsync(l => l.UserId == 2)).Status);
    }

    [Fact]
    public async Task GetWatchStateAsync_IsJudgedByWhatHasNothingBeneathIt()
    {
        var (db, show, season, episode) = await MakeShowAsync();
        var svc = MakeService(db);

        Assert.Equal(new WatchState(false, true), await svc.GetWatchStateAsync(1, show.Id));

        // Only the episode is watched: the season and show have no rows of their own, and need none.
        db.UserLibraries.Add(new UserLibrary { UserId = 1, MediaItemId = episode.Id, Status = LibraryStatus.Completed });
        await db.SaveChangesAsync();

        Assert.Equal(new WatchState(true, false), await svc.GetWatchStateAsync(1, show.Id));
        Assert.Equal(new WatchState(true, false), await svc.GetWatchStateAsync(1, season.Id));
        Assert.Equal(new WatchState(true, false), await svc.GetWatchStateAsync(1, episode.Id));
        Assert.Equal(new WatchState(false, true), await svc.GetWatchStateAsync(2, show.Id));
    }
}
