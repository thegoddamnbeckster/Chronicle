using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Services;
using Chronicle.Services.Matching;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chronicle.Tests.Unit.Services;

/// <summary>
/// A music player's scrobbles: a track is identified by artist, album and title together; a play below its own watched mark
/// leaves the library alone; a play another source already recorded is not recorded twice, whichever arrives first.
/// </summary>
public class MusicScrobbleTests : IDisposable
{
    private readonly ChronicleDbContext _db;
    private readonly ScrobbleService _svc;
    private static readonly DateTime Start = new(2026, 12, 18, 20, 0, 0, DateTimeKind.Utc);

    public MusicScrobbleTests()
    {
        RegistryFixtures.LoadBuiltIns();
        _db = new ChronicleDbContext(new DbContextOptionsBuilder<ChronicleDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        _svc = new ScrobbleService(_db);
        _db.Users.Add(new User { Id = 1, Username = "u", PasswordHash = "h", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        _db.MediaTypes.Add(new MediaType { Id = 3, Name = "music", DisplayName = "Music", HierarchyLevels = 3, CreatedAt = DateTime.UtcNow });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private static ScrobbleRequest Req(string artist, string album, string title, double progress = 52, double watched = 50,
        DateTime? timestamp = null, string device = "PC · MusicBee") =>
        new(null, progress, timestamp, device, null, title, null, "track", null, null, null, watched, artist, album);

    // ── identification ───────────────────────────────────────────────────────

    [Fact]
    public async Task ATrack_IsFiledUnderItsArtistAndAlbum()
    {
        var r = await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain"));

        var track = await _db.MediaItems.Include(i => i.Parent!).ThenInclude(a => a.Parent).SingleAsync(i => i.Id == r.Event.MediaItemId);
        track.HierarchyLevel.Should().Be(2);
        track.Parent!.Name.Should().Be("Play");
        track.Parent.Parent!.Name.Should().Be("Moby");
        (await _db.MediaItems.CountAsync(i => i.HierarchyLevel == 0 && i.Name == "Porcelain")).Should().Be(0);
    }

    [Fact]
    public async Task TheSameSong_OnTwoAlbumsOfOneArtist_IsTwoTracks()
    {
        var a = await _svc.ScrobbleAsync(1, Req("Pixies", "Doolittle", "Gouge Away"));
        var b = await _svc.ScrobbleAsync(1, Req("Pixies", "Doolittle (Live)", "Gouge Away"));

        a.Event.MediaItemId.Should().NotBe(b.Event.MediaItemId);
        (await _db.MediaItems.CountAsync(i => i.HierarchyLevel == 1)).Should().Be(2);
    }

    [Fact]
    public async Task TheSameAlbumAndSongNames_UnderTwoArtists_AreTwoTracks()
    {
        var a = await _svc.ScrobbleAsync(1, Req("Artist A", "Greatest Hits", "Intro"));
        var b = await _svc.ScrobbleAsync(1, Req("Artist B", "Greatest Hits", "Intro"));

        a.Event.MediaItemId.Should().NotBe(b.Event.MediaItemId);
        (await _db.MediaItems.CountAsync(i => i.HierarchyLevel == 0)).Should().Be(2);
        (await _db.MediaItems.CountAsync(i => i.HierarchyLevel == 1)).Should().Be(2);
    }

    [Fact]
    public async Task ThePlayedAgain_FindsTheSameTrack_IgnoringCase()
    {
        var a = await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain"));
        var b = await _svc.ScrobbleAsync(1, Req("MOBY", "play", "porcelain"));

        b.Event.MediaItemId.Should().Be(a.Event.MediaItemId);
        (await _db.MediaItems.CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task ATrackAlreadyImported_IsFoundNotDuplicated()
    {
        var artist = Add("Moby", 0, null); var album = Add("Play", 1, artist); var track = Add("Porcelain", 2, album);

        var r = await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain"));

        r.Event.MediaItemId.Should().Be(track.Id);
        (await _db.MediaItems.CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task AnArtistWithoutAnAlbum_IsRefused_NotFiledUnderAnyAlbum()
    {
        var artist = Add("Moby", 0, null); var album = Add("Play", 1, artist); Add("Porcelain", 2, album);

        var act = () => _svc.ScrobbleAsync(1, Req("Moby", "", "Porcelain"));

        await act.Should().ThrowAsync<ArgumentException>();
        (await _db.InteractionEvents.CountAsync()).Should().Be(0);
    }

    // ── library state: played or not ─────────────────────────────────────────

    [Fact]
    public async Task AReportBelowItsMark_LeavesTheLibraryAlone_ButIsAnEventForNowPlaying()
    {
        var r = await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain", progress: 40, watched: 100));

        r.MarkedAsWatched.Should().BeFalse();
        (await _db.UserLibraries.CountAsync()).Should().Be(0);
        (await _db.InteractionEvents.CountAsync()).Should().Be(1);
        (await _svc.GetActiveSessionsAsync(1)).Should().ContainSingle().Which.MediaItemName.Should().Be("Porcelain");
    }

    [Fact]
    public async Task AReportAtItsMark_MarksThePlay_AndCompletesTheTrack_WithNoResumePosition()
    {
        await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain", progress: 40, watched: 100));
        var r = await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain", progress: 50, watched: 50, timestamp: Start));

        r.MarkedAsWatched.Should().BeTrue();
        var lib = await _db.UserLibraries.SingleAsync();
        lib.Status.Should().Be(LibraryStatus.Completed);
        lib.ResumePositionPercent.Should().BeNull();
    }

    // ── the same play from two sources ───────────────────────────────────────

    [Fact]
    public async Task AnImportOfThePlay_AfterTheScrobbler_IsNotRecordedTwice()
    {
        var scrobbled = await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain", timestamp: Start));

        var added = await Import(scrobbled.Event.MediaItemId, Start.AddSeconds(4));

        added.Should().Be(0);
        (await _db.InteractionEvents.CountAsync(e => e.MarkedAsWatched)).Should().Be(1);
    }

    [Fact]
    public async Task TheScrobbler_AfterAnImportOfThePlay_IsNotRecordedTwice()
    {
        var artist = Add("Moby", 0, null); var album = Add("Play", 1, artist); var track = Add("Porcelain", 2, album);
        (await Import(track.Id, Start.AddSeconds(-3))).Should().Be(1);

        var r = await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain", timestamp: Start));

        r.MarkedAsWatched.Should().BeTrue();
        (await _db.InteractionEvents.CountAsync(e => e.MarkedAsWatched)).Should().Be(1);
    }

    [Theory]
    [InlineData(89, 0)]   // inside the window: the same play
    [InlineData(91, 1)]   // outside it: a different play of the same track
    public async Task ThePlayWindow_IsNinetySeconds(int secondsApart, int expectedImported)
    {
        var scrobbled = await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain", timestamp: Start));

        (await Import(scrobbled.Event.MediaItemId, Start.AddSeconds(secondsApart))).Should().Be(expectedImported);
    }

    [Fact]
    public async Task TheSameArtistAndTitle_OnAnotherAlbum_IsNotTheSamePlay()
    {
        await _svc.ScrobbleAsync(1, Req("Pixies", "Doolittle", "Gouge Away", timestamp: Start));
        var other = await _svc.ScrobbleAsync(1, Req("Pixies", "Doolittle (Live)", "Gouge Away", timestamp: Start.AddSeconds(5)));

        other.MarkedAsWatched.Should().BeTrue();
        (await _db.InteractionEvents.CountAsync(e => e.MarkedAsWatched)).Should().Be(2);
    }

    [Fact]
    public async Task ARetriedCompletion_WithTheSameTimestamp_IsOneEvent()
    {
        await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain", timestamp: Start));
        await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain", timestamp: Start));

        (await _db.InteractionEvents.CountAsync(e => e.MarkedAsWatched)).Should().Be(1);
    }

    [Fact]
    public async Task AMoviePlayedTwiceCloseTogether_IsNotMerged()
    {
        _db.MediaTypes.Add(new MediaType { Id = 1, Name = "movies", DisplayName = "Movies", CreatedAt = DateTime.UtcNow });
        var film = new MediaItem { Name = "Film", MediaTypeId = 1, HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(film);
        await _db.SaveChangesAsync();

        await _svc.ScrobbleAsync(1, new ScrobbleRequest(film.Id, 100, Start, "TV"));
        await _svc.ScrobbleAsync(1, new ScrobbleRequest(film.Id, 100, Start.AddSeconds(30), "TV"));

        (await _db.InteractionEvents.CountAsync(e => e.MarkedAsWatched)).Should().Be(2);
    }

    // ── Now Playing artwork ──────────────────────────────────────────────────

    [Fact]
    public async Task NowPlaying_ATrackShowsItsAlbumsArt_ThenItsArtists()
    {
        var artist = Add("Moby", 0, null); artist.PosterUrl = "artist.jpg";
        var album = Add("Play", 1, artist);
        var track = Add("Porcelain", 2, album);
        await _db.SaveChangesAsync();

        await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain", progress: 30, watched: 100));
        (await _svc.GetActiveSessionsAsync(1)).Single().PosterUrl.Should().Be("artist.jpg");

        album.PosterUrl = "album.jpg";
        await _db.SaveChangesAsync();
        (await _svc.GetActiveSessionsAsync(1)).Single().PosterUrl.Should().Be("album.jpg");
        track.Id.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task AStoppedDevice_LeavesNowPlayingAtOnce_AndTheNextReportBringsItBack()
    {
        await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain", progress: 30, watched: 100));
        (await _svc.GetActiveSessionsAsync(1)).Should().ContainSingle();

        Chronicle.Services.Matching.PlaybackStops.Record(1, DeviceOf("Porcelain"), DateTime.UtcNow.AddMilliseconds(5));
        (await _svc.GetActiveSessionsAsync(1)).Should().BeEmpty();

        await Task.Delay(30);
        await _svc.ScrobbleAsync(1, Req("Moby", "Play", "Porcelain", progress: 31, watched: 100));
        (await _svc.GetActiveSessionsAsync(1)).Should().ContainSingle();
    }

    private string DeviceOf(string title) =>
        _db.InteractionEvents.Include(e => e.MediaItem).First(e => e.MediaItem!.Name == title).DeviceName!;

    // ── helpers ──────────────────────────────────────────────────────────────

    private MediaItem Add(string name, int level, MediaItem? parent)
    {
        var item = new MediaItem
        {
            Name = name, MediaTypeId = 3, HierarchyLevel = level, ParentId = parent?.Id,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(item);
        _db.SaveChanges();
        return item;
    }

    private Task<int> Import(int mediaItemId, DateTime when) =>
        SyncOrchestrationService.UpsertWatchEventAsync(_db, mediaItemId, 1,
            new ImportedWatchEvent("x", new Dictionary<string, string>(), "track", "Porcelain", null,
                new DateTimeOffset(when, TimeSpan.Zero), 100, ArtistName: "Moby", AlbumName: "Play"),
            "Last.fm", default);
}
