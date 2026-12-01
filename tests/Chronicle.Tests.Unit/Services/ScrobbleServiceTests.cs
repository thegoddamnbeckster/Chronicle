using Chronicle.Core.Exceptions;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Services;
using Chronicle.Services.Plugins;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace Chronicle.Tests.Unit.Services
{
    public class ScrobbleServiceTests : IDisposable
    {
        private readonly ChronicleDbContext _context;
        private readonly ScrobbleService _service;

        public ScrobbleServiceTests()
        {
            RegistryFixtures.LoadBuiltIns();
            var options = new DbContextOptionsBuilder<ChronicleDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;

            _context = new ChronicleDbContext(options);
            _service = new ScrobbleService(_context);

            // Seed required data (EF 9 InMemory validates FK constraints)
            _context.Users.Add(new User
            {
                Id = 1, Username = "testuser", PasswordHash = "hash",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            _context.MediaTypes.Add(new MediaType
            {
                Id = 1, Name = "tv", DisplayName = "TV Shows", Aliases = "tv_show,tv_episode,show,episode",
                CreatedAt = DateTime.UtcNow
            });
            _context.MediaItems.Add(new MediaItem
            {
                Id = 1, MediaTypeId = 1, Name = "Test Episode",
                RuntimeMinutes = 45, HierarchyLevel = 2,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            _context.SaveChanges();
        }

        [Fact]
        public async Task ScrobbleAsync_ValidRequest_CreatesEvent()
        {
            var result = await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 50.0, null, "Kodi"));

            result.Should().NotBeNull();
            result.Event.UserId.Should().Be(1);
            result.Event.MediaItemId.Should().Be(1);
            result.Event.ProgressPercent.Should().Be(50.0);
        }

        [Fact]
        public async Task ScrobbleAsync_ProgressOver80_MarksAsWatched()
        {
            var result = await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 85.0, null, null));

            result.MarkedAsWatched.Should().BeTrue();
            result.Event.MarkedAsWatched.Should().BeTrue();
        }

        [Fact]
        public async Task ScrobbleAsync_ProgressUnder80_NotMarkedAsWatched()
        {
            var result = await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 79.9, null, null));

            result.MarkedAsWatched.Should().BeFalse();
        }

        [Theory]
        [InlineData(85.0, 90.0, false)]   // below the client's setting, although past the server's 80
        [InlineData(90.0, 90.0, true)]    // reaching it counts
        [InlineData(97.9, 98.0, false)]
        [InlineData(60.0, 50.0, true)]    // a client may also count earlier than the server does
        public async Task ScrobbleAsync_ClientSendsWatchedPercent_ItDecides(double progress, double own, bool watched)
        {
            var result = await _service.ScrobbleAsync(1,
                new ScrobbleRequest(1, progress, null, "Netflix", WatchedPercent: own));

            result.MarkedAsWatched.Should().Be(watched);
            result.Event.MarkedAsWatched.Should().Be(watched);
        }

        [Fact]
        public async Task ScrobbleAsync_BelowClientWatchedPercent_KeepsResumePosition()
        {
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 85.0, null, "Netflix", WatchedPercent: 90));

            var entry = await _context.UserLibraries.SingleAsync(l => l.UserId == 1 && l.MediaItemId == 1);
            entry.Status.Should().Be(LibraryStatus.Watching);
            entry.ResumePositionPercent.Should().Be(85.0);
        }

        [Fact]
        public async Task ScrobbleAsync_NoClientWatchedPercent_UsesServerSetting()
        {
            Tunables.LoadForCurrentContext([new(Tunables.WatchedPercent.Key, "95")]);

            var withoutOwn = await _service.ScrobbleAsync(1,
                new ScrobbleRequest(1, 90.0, DateTime.UtcNow.AddMinutes(-2), "Other"));
            var withOwn = await _service.ScrobbleAsync(1,
                new ScrobbleRequest(1, 90.0, DateTime.UtcNow, "Netflix", WatchedPercent: 90));

            withoutOwn.MarkedAsWatched.Should().BeFalse();
            withOwn.MarkedAsWatched.Should().BeTrue();
        }

        // ScrobbleAsync_CrossingWatchedThreshold_PushesToKodi and
        // ScrobbleAsync_OrdinaryProgressUpdate_DoesNotPushToKodi, which used to live here, tested
        // the NFO-push-on-watch behavior -- removed 2026-09-13 along with NfoPushService/
        // INfoPushService and the rest of the server-side NFO generation system.

        [Fact]
        public async Task ScrobbleAsync_CrossShowSameTimestamp_RejectsSecondMarkedAsWatched()
        {
            // Confirmed live (2026-09-21): a single claimed watch instant covering episodes of
            // 4 completely unrelated shows -- no real single Kodi action (mark episode/season/
            // show watched) can ever span more than one show at the exact same instant.
            var show1 = new MediaItem { Id = 501, MediaTypeId = 1, Name = "Show One", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var show2 = new MediaItem { Id = 502, MediaTypeId = 1, Name = "Show Two", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epA = new MediaItem { Id = 503, MediaTypeId = 1, Name = "Episode A", ParentId = 501, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epB = new MediaItem { Id = 504, MediaTypeId = 1, Name = "Episode B", ParentId = 502, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _context.MediaItems.AddRange(show1, show2, epA, epB);
            await _context.SaveChangesAsync();

            var timestamp = DateTime.UtcNow;
            var device = "Chronicle Scraper (reconciled from local Kodi playback)";
            var first = await _service.ScrobbleAsync(1, new ScrobbleRequest(503, 100.0, timestamp, device));
            first.MarkedAsWatched.Should().BeTrue("the first item in a batch has nothing to compare against yet");

            var second = await _service.ScrobbleAsync(1, new ScrobbleRequest(504, 100.0, timestamp, device));
            second.MarkedAsWatched.Should().BeFalse(
                "two different shows both claiming to be watched at the exact same instant is impossible for a real single Kodi action");
            second.Event.MarkedAsWatched.Should().BeFalse("the stored event must reflect the rejected claim, not the raw progress percent");

            var libB = await _context.UserLibraries.SingleAsync(l => l.MediaItemId == 504);
            libB.Status.Should().Be(LibraryStatus.Unwatched,
                "a poisoned event must not even bump status to Watching -- none of its claimed data can be trusted");
            libB.LastKnownProgressPercent.Should().BeNull("the fabricated 100% must never reach the item's progress display");
        }

        [Fact]
        public async Task ScrobbleAsync_CrossShowSameTimestamp_SubThresholdProgressCollidingWithWatchedSibling_AlsoRejected()
        {
            // Regression test for a live bug (2026-09-22): the guard used to only run when THIS
            // event's own markedAsWatched was already true, so a sub-threshold progress claim
            // (Chronicle_Scraper's push_resume) sharing an impossible cross-show timestamp with
            // a genuinely-watched sibling from another show sailed straight through untouched --
            // e.g. some of the 17 School Spirits episodes hit this exact shape. The guard is now
            // checked regardless of this event's own markedAsWatched value.
            var show1 = new MediaItem { Id = 521, MediaTypeId = 1, Name = "Show One", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var show2 = new MediaItem { Id = 522, MediaTypeId = 1, Name = "Show Two", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epA = new MediaItem { Id = 523, MediaTypeId = 1, Name = "Episode A", ParentId = 521, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epB = new MediaItem { Id = 524, MediaTypeId = 1, Name = "Episode B", ParentId = 522, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _context.MediaItems.AddRange(show1, show2, epA, epB);
            await _context.SaveChangesAsync();

            var timestamp = DateTime.UtcNow;
            var device = "Chronicle Scraper (reconciled from local Kodi playback)";
            // epA crosses the watched threshold first -- nothing to compare against yet, so it
            // goes through as a genuine "watched" claim, same as any first-in-batch event.
            await _service.ScrobbleAsync(1, new ScrobbleRequest(523, 100.0, timestamp, device));
            // epB claims only 55% -- never crosses the watched threshold on its own -- but
            // shares the exact same impossible cross-show timestamp as epA's watched claim.
            var second = await _service.ScrobbleAsync(1, new ScrobbleRequest(524, 55.0, timestamp, device));

            second.Event.ProgressPercent.Should().Be(55.0, "the event itself still records what was claimed, for audit purposes");
            var libB = await _context.UserLibraries.SingleAsync(l => l.MediaItemId == 524);
            libB.Status.Should().Be(LibraryStatus.Unwatched, "a poisoned progress-only event must not bump status to Watching either");
            libB.LastKnownProgressPercent.Should().BeNull();
            libB.ResumePositionPercent.Should().BeNull();
        }

        [Fact]
        public async Task ScrobbleAsync_CrossShowPoisoned_ExistingLibraryRowLeftCompletelyUntouched()
        {
            // The other shape: an item that ALREADY has real history (e.g. genuinely
            // Completed from a real earlier watch) must come through a poisoned event with
            // that real state fully intact -- not reset, not bumped, not touched at all.
            var show1 = new MediaItem { Id = 531, MediaTypeId = 1, Name = "Show One", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var show2 = new MediaItem { Id = 532, MediaTypeId = 1, Name = "Show Two", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epA = new MediaItem { Id = 533, MediaTypeId = 1, Name = "Episode A", ParentId = 531, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epB = new MediaItem { Id = 534, MediaTypeId = 1, Name = "Episode B", ParentId = 532, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _context.MediaItems.AddRange(show1, show2, epA, epB);

            var realWatchTime = DateTime.UtcNow.AddDays(-10);
            _context.UserLibraries.Add(new UserLibrary
            {
                UserId = 1, MediaItemId = 534, Status = LibraryStatus.Completed, CompletedAt = realWatchTime,
                LastKnownProgressPercent = 100, AddedAt = realWatchTime, UpdatedAt = realWatchTime,
            });
            await _context.SaveChangesAsync();

            var timestamp = DateTime.UtcNow;
            var device = "Chronicle Scraper (reconciled from local Kodi playback)";
            await _service.ScrobbleAsync(1, new ScrobbleRequest(533, 100.0, timestamp, device));
            await _service.ScrobbleAsync(1, new ScrobbleRequest(534, 100.0, timestamp, device));

            var libB = await _context.UserLibraries.SingleAsync(l => l.MediaItemId == 534);
            libB.Status.Should().Be(LibraryStatus.Completed);
            libB.CompletedAt.Should().Be(realWatchTime, "a poisoned event must not overwrite a real prior completion timestamp");
            libB.UpdatedAt.Should().Be(realWatchTime, "nothing about this row may change from a poisoned event, including UpdatedAt");
        }

        [Fact]
        public async Task ScrobbleAsync_SameShowSameTimestamp_StillMarksAsWatched()
        {
            // A legitimate "mark whole season/show as watched" click in Kodi touches many
            // episodes of the SAME show at the same instant -- the cross-show guard must not
            // block this.
            var show = new MediaItem { Id = 511, MediaTypeId = 1, Name = "Show", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epA = new MediaItem { Id = 512, MediaTypeId = 1, Name = "Episode A", ParentId = 511, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epB = new MediaItem { Id = 513, MediaTypeId = 1, Name = "Episode B", ParentId = 511, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _context.MediaItems.AddRange(show, epA, epB);
            await _context.SaveChangesAsync();

            var timestamp = DateTime.UtcNow;
            await _service.ScrobbleAsync(1, new ScrobbleRequest(512, 100.0, timestamp, "Kodi"));
            var second = await _service.ScrobbleAsync(1, new ScrobbleRequest(513, 100.0, timestamp, "Kodi"));

            second.MarkedAsWatched.Should().BeTrue();
        }

        [Fact]
        public async Task ScrobbleAsync_InvalidMediaId_Throws()
        {
            await FluentActions.Invoking(() => _service.ScrobbleAsync(1, new ScrobbleRequest(999, 50.0, null, null)))
                .Should().ThrowAsync<MediaNotFoundException>();
        }

        [Fact]
        public async Task ScrobbleAsync_WatchedScrobble_CreatesLibraryEntry()
        {
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 90.0, null, null));

            var libraryEntry = _context.UserLibraries
                .FirstOrDefault(l => l.UserId == 1 && l.MediaItemId == 1);

            // A scrobble at/above WatchedThreshold marks the item Completed outright, not
            // "Watching" -- confirmed live 2026-08-24 that the previous behavior (asserted
            // here until now) left watched-threshold scrobbles stuck as Watching/Unwatched
            // forever, since nothing ever transitioned a library entry to Completed.
            libraryEntry.Should().NotBeNull();
            libraryEntry!.Status.Should().Be(LibraryStatus.Completed);
            libraryEntry.CompletedAt.Should().NotBeNull();
            libraryEntry.ResumePositionPercent.Should().BeNull();
        }

        [Fact]
        public async Task ScrobbleAsync_WatchedScrobbleAt96Percent_KeepsTheActualPercentForDisplay()
        {
            // Per-user correction (2026-09-09): "I used 100 percent as an example. you need to
            // use the actual progress. so if the person stops watching something at 96 percent,
            // you show 96 percent and since it's past the completed threshold, that counts as a
            // complete watch." ResumePositionPercent is still correctly cleared (nothing left
            // to resume), but LastKnownProgressPercent must carry the real 96 forward for
            // display purposes -- not fall back to a flat 100%.
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 96.0, null, null));

            var libraryEntry = _context.UserLibraries.First(l => l.UserId == 1 && l.MediaItemId == 1);

            libraryEntry.Status.Should().Be(LibraryStatus.Completed);
            libraryEntry.ResumePositionPercent.Should().BeNull();
            libraryEntry.LastKnownProgressPercent.Should().Be(96.0);
        }

        [Fact]
        public async Task ScrobbleAsync_OutOfOrderScrobble_DoesNotBackfillStaleLastKnownProgress()
        {
            // Code-review catch (2026-09-09): LastKnownProgressAt is a brand-new column -- a
            // row that already had a newer ResumeUpdatedAt from before this field existed has
            // LastKnownProgressAt null, which must NOT be treated as "accept any incoming
            // value regardless of its own timestamp." An out-of-order/replayed scrobble here is
            // older than the ResumePositionPercent we already trust more.
            var newerTimestamp = DateTime.UtcNow;
            _context.UserLibraries.Add(new UserLibrary
            {
                UserId = 1, MediaItemId = 1, Status = LibraryStatus.Watching,
                ResumePositionPercent = 80.0, ResumeUpdatedAt = newerTimestamp,
                LastKnownProgressPercent = null, LastKnownProgressAt = null,
                AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await _context.SaveChangesAsync();

            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 10.0, newerTimestamp.AddHours(-1), null));

            var libraryEntry = _context.UserLibraries.First(l => l.UserId == 1 && l.MediaItemId == 1);
            libraryEntry.ResumePositionPercent.Should().Be(80.0, "the out-of-order scrobble must not clobber the newer resume position");
            libraryEntry.LastKnownProgressPercent.Should().BeNull("a stale scrobble must not backfill a value that disagrees with the newer resume data");
        }

        [Fact]
        public async Task ScrobbleAsync_BackfillsLastKnownProgress_ForARowThatPredatesTheField()
        {
            // Mirror of SyncOrchestrationServiceTests.
            // UpsertPlaybackProgressAsync_BackfillsLastKnownProgress_ForARowThatPredatesTheField --
            // same duplicated snapshot logic (now shared via ProgressTimestampHelper), so both
            // write paths need this half of the guard tested, not just the rejection half above.
            // A row with an OLD ResumeUpdatedAt and null LastKnownProgressAt must still accept a
            // genuinely newer scrobble.
            var oldTimestamp = DateTime.UtcNow.AddDays(-30);
            _context.UserLibraries.Add(new UserLibrary
            {
                UserId = 1, MediaItemId = 1, Status = LibraryStatus.Watching,
                ResumePositionPercent = 20.0, ResumeUpdatedAt = oldTimestamp,
                LastKnownProgressPercent = null, LastKnownProgressAt = null,
                AddedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await _context.SaveChangesAsync();

            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 55.0, DateTime.UtcNow, null));

            var libraryEntry = _context.UserLibraries.First(l => l.UserId == 1 && l.MediaItemId == 1);
            libraryEntry.LastKnownProgressPercent.Should().Be(55.0);
        }

        [Fact]
        public async Task ScrobbleAsync_SameUserItemTimestampTwice_ReturnsPreExistingEventWithoutDuplicating()
        {
            var timestamp = DateTime.UtcNow;

            var first = await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 50.0, timestamp, "Kodi"));
            var second = await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 50.0, timestamp, "Kodi"));

            second.Event.Id.Should().Be(first.Event.Id);
            _context.InteractionEvents.Count(e => e.UserId == 1 && e.MediaItemId == 1 && e.Timestamp == timestamp)
                .Should().Be(1);
        }

        [Fact]
        public async Task GetHistoryAsync_ReturnsEventsInDescendingOrder()
        {
            var past = DateTime.UtcNow.AddHours(-1);
            var now = DateTime.UtcNow;

            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 50.0, past, null));
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 90.0, now, null));

            var history = (await _service.GetHistoryAsync(1)).ToList();

            history.Should().HaveCount(2);
            history[0].Timestamp.Should().BeAfter(history[1].Timestamp);
        }

        [Fact]
        public async Task ScrobbleAsync_NoMediaItemId_MatchesExistingItemByExternalId()
        {
            _context.MediaExternalIds.Add(new MediaExternalId
            {
                MediaItemId = 1, Source = "imdb", ExternalId = "tt1234567"
            });
            await _context.SaveChangesAsync();

            var request = new ScrobbleRequest(
                MediaItemId: null, ProgressPercent: 50.0, Timestamp: null, DeviceName: "Kodi",
                ExternalIds: new Dictionary<string, string> { ["imdb"] = "tt1234567" });

            var result = await _service.ScrobbleAsync(1, request);

            result.Event.MediaItemId.Should().Be(1);
            _context.MediaItems.Count().Should().Be(1); // no stub created — matched existing
        }

        [Fact]
        public async Task ScrobbleAsync_NoMediaItemId_NoMatch_CreatesStubItem()
        {
            var request = new ScrobbleRequest(
                MediaItemId: null, ProgressPercent: 10.0, Timestamp: null, DeviceName: "Kodi",
                ExternalIds: new Dictionary<string, string> { ["imdb"] = "tt9999999" },
                Title: "Brand New Movie", Year: 2026, MediaType: "movie");

            var result = await _service.ScrobbleAsync(1, request);

            result.Event.MediaItemId.Should().NotBe(1); // a new stub, not the seeded item
            var stub = await _context.MediaItems.FindAsync(result.Event.MediaItemId);
            stub!.Name.Should().Be("Brand New Movie");
            stub.Year.Should().Be(2026);

            var storedId = await _context.MediaExternalIds.FirstOrDefaultAsync(
                x => x.MediaItemId == stub.Id && x.Source == "imdb");
            storedId.Should().NotBeNull();
            storedId!.ExternalId.Should().Be("tt9999999");
        }

        [Fact]
        public async Task ScrobbleAsync_NoMediaItemId_TitleMatchesAcrossTypes_ScopesMatchToRequestedMediaType()
        {
            // Seed a movie sharing the exact name of the TV item already seeded in the
            // constructor ("Test Episode", MediaTypeId 1/"tv") — the title fallback must not
            // cross media types just because the names happen to collide.
            _context.MediaTypes.Add(new MediaType
            {
                Id = 2, Name = "movies", DisplayName = "Movies", Aliases = "movie,film", CreatedAt = DateTime.UtcNow
            });
            _context.MediaItems.Add(new MediaItem
            {
                Id = 2, MediaTypeId = 2, Name = "Test Episode", Year = 2020,
                HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            await _context.SaveChangesAsync();

            var request = new ScrobbleRequest(
                MediaItemId: null, ProgressPercent: 50.0, Timestamp: null, DeviceName: "Kodi",
                Title: "Test Episode", MediaType: "movie");

            var result = await _service.ScrobbleAsync(1, request);

            result.Event.MediaItemId.Should().Be(2); // the movie, not the TV item with the same name
        }

        [Fact]
        public async Task ScrobbleAsync_NoMediaItemId_NoTitleNoMatch_ThrowsArgumentException()
        {
            var request = new ScrobbleRequest(
                MediaItemId: null, ProgressPercent: 10.0, Timestamp: null, DeviceName: "Kodi");

            await FluentActions.Invoking(() => _service.ScrobbleAsync(1, request))
                .Should().ThrowAsync<ArgumentException>();
        }

        [Fact]
        public async Task ScrobbleAsync_UnidentifiedEpisodeTitleWithNoSeasonEpisode_NestsUnderExistingShow()
        {
            // Root-caused live (2026-09-12): a Kodi scrobble for a file it hasn't identified as a
            // library episode yet has no season/episode fields at all and reports its own raw
            // playback label -- typically the bare filename -- as "title". Before this fix, that
            // created a permanent, un-nested root item named literally that whole raw string
            // instead of landing on the real, already-existing episode.
            _context.MediaItems.Add(new MediaItem
            {
                Id = 10, MediaTypeId = 1, Name = "Stuart Fails to Save the Universe",
                HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            _context.MediaItems.Add(new MediaItem
            {
                Id = 11, MediaTypeId = 1, Name = "Season 1", ParentId = 10, Number = 1,
                HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            _context.MediaItems.Add(new MediaItem
            {
                Id = 12, MediaTypeId = 1, Name = "Spoiler: We're as Confused as You Are",
                ParentId = 11, Number = 8, HierarchyLevel = 2,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await _context.SaveChangesAsync();
            var itemCountBefore = await _context.MediaItems.CountAsync();

            var request = new ScrobbleRequest(
                MediaItemId: null, ProgressPercent: 10.0, Timestamp: null, DeviceName: "Kodi",
                Title: "Stuart Fails to Save the Universe - S01E08 - Spoiler - We're as Confused as You Are");

            var result = await _service.ScrobbleAsync(1, request);

            result.Event.MediaItemId.Should().Be(12); // the real, already-nested episode
            (await _context.MediaItems.CountAsync()).Should().Be(itemCountBefore); // no new item created
        }

        [Fact]
        public async Task ScrobbleAsync_UnidentifiedEpisodeTitleWithNoExistingShow_CreatesShowAndNestsEpisode()
        {
            var request = new ScrobbleRequest(
                MediaItemId: null, ProgressPercent: 10.0, Timestamp: null, DeviceName: "Kodi",
                Title: "Brand New Show - S02E03 - The Episode Title");

            var result = await _service.ScrobbleAsync(1, request);

            var episode = await _context.MediaItems.FindAsync(result.Event.MediaItemId);
            episode!.HierarchyLevel.Should().Be(2);
            episode.Name.Should().Be("The Episode Title");
            episode.Number.Should().Be(3);

            var season = await _context.MediaItems.FindAsync(episode.ParentId);
            season!.Number.Should().Be(2);

            var show = await _context.MediaItems.FindAsync(season.ParentId);
            show!.Name.Should().Be("Brand New Show"); // clean show title, not the raw scrobble string
            show.HierarchyLevel.Should().Be(0);
        }

        [Fact]
        public async Task ScrobbleAsync_ExplicitSeasonEpisodeProvided_TitleIsNeverReparsed()
        {
            // Sanity check on the same fix: a caller that DOES know its own season/episode must
            // never have that overridden by embedded-episode-info parsing, even if its title text
            // happens to also contain an SxxEyy-shaped substring.
            _context.MediaItems.Add(new MediaItem
            {
                Id = 20, MediaTypeId = 1, Name = "Show With S02E05 In Its Own Title",
                HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await _context.SaveChangesAsync();

            var request = new ScrobbleRequest(
                MediaItemId: null, ProgressPercent: 10.0, Timestamp: null, DeviceName: "Kodi",
                Title: "Show With S02E05 In Its Own Title", Season: 1, Episode: 1);

            var result = await _service.ScrobbleAsync(1, request);

            var episode = await _context.MediaItems.FindAsync(result.Event.MediaItemId);
            episode!.ParentId.Should().NotBeNull();
            var season = await _context.MediaItems.FindAsync(episode.ParentId);
            season!.Number.Should().Be(1); // the caller's own Season, not a re-parsed "2"
        }

        [Fact]
        public async Task GetWatchSummaryAsync_NoEvents_ReturnsZeroCountAndNullTimestamp()
        {
            var (lastWatchedAt, count) = await _service.GetWatchSummaryAsync(1, 1);

            count.Should().Be(0);
            lastWatchedAt.Should().BeNull();
        }

        [Fact]
        public async Task GetWatchSummaryAsync_CountsOnlyMarkedAsWatchedEvents_ForThatItem()
        {
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 90.0, DateTime.UtcNow.AddDays(-2), null)); // watched
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 30.0, DateTime.UtcNow.AddDays(-1), null)); // not watched
            var latest = DateTime.UtcNow;
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 95.0, latest, null));                      // watched

            var (lastWatchedAt, count) = await _service.GetWatchSummaryAsync(1, 1);

            count.Should().Be(2);
            lastWatchedAt.Should().BeCloseTo(latest, TimeSpan.FromSeconds(1));
        }

        [Fact]
        public async Task ScrobbleAsync_BelowWatchedThreshold_SetsResumePosition()
        {
            var when = DateTime.UtcNow;
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 42.0, when, "Kodi"));

            var entry = await _context.UserLibraries.FirstAsync(l => l.UserId == 1 && l.MediaItemId == 1);
            entry.ResumePositionPercent.Should().Be(42.0);
            entry.ResumeUpdatedAt.Should().Be(when);
        }

        [Fact]
        public async Task ScrobbleAsync_LowProgress_StillCreatesLibraryEntryAsWatching()
        {
            // Unlike the old watched-threshold-only upsert, ANY scrobble should create/
            // update the library entry now -- resume position has to be tracked from the
            // very first progress update, not just once an item is finished.
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 5.0, null, "Kodi"));

            var entry = await _context.UserLibraries.FirstOrDefaultAsync(l => l.UserId == 1 && l.MediaItemId == 1);
            entry.Should().NotBeNull();
            entry!.Status.Should().Be(LibraryStatus.Watching);
        }

        [Fact]
        public async Task ScrobbleAsync_CrossesWatchedThreshold_ClearsResumePosition()
        {
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 60.0, DateTime.UtcNow.AddMinutes(-5), "Kodi"));
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 95.0, DateTime.UtcNow, "Kodi"));

            var entry = await _context.UserLibraries.FirstAsync(l => l.UserId == 1 && l.MediaItemId == 1);
            entry.ResumePositionPercent.Should().BeNull();
            entry.ResumeUpdatedAt.Should().BeNull();
        }

        [Fact]
        public async Task GetResumeStateAsync_KnownItemWithResumePosition_ReturnsIt()
        {
            var when = DateTime.UtcNow;
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 33.0, when, "Kodi"));

            var state = await _service.GetResumeStateAsync(1, new ResumeLookupRequest(1));

            state.Should().NotBeNull();
            state!.MediaItemId.Should().Be(1);
            state.ResumePositionPercent.Should().Be(33.0);
            state.ResumeUpdatedAt.Should().Be(when);
        }

        [Fact]
        public async Task GetResumeStateAsync_ItemNeverScrobbled_ReturnsNull()
        {
            var state = await _service.GetResumeStateAsync(1, new ResumeLookupRequest(1));

            state.Should().BeNull();
        }

        [Fact]
        public async Task GetResumeStateAsync_FullyWatchedItem_ReturnsNull()
        {
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 90.0, null, "Kodi"));

            var state = await _service.GetResumeStateAsync(1, new ResumeLookupRequest(1));

            state.Should().BeNull();
        }

        [Fact]
        public async Task GetResumeStateAsync_UnresolvableItem_ReturnsNullAndCreatesNoStub()
        {
            var before = await _context.MediaItems.CountAsync();

            var state = await _service.GetResumeStateAsync(1, new ResumeLookupRequest(
                MediaItemId: null, Title: "Something Chronicle Has Never Heard Of", Year: 2026, MediaType: "movie"));

            state.Should().BeNull();
            (await _context.MediaItems.CountAsync()).Should().Be(before); // never creates a stub
        }

        [Fact]
        public async Task GetResumeStateAsync_ResolvesByExternalId_LikeScrobbleDoes()
        {
            _context.MediaExternalIds.Add(new MediaExternalId
            {
                MediaItemId = 1, Source = "imdb", ExternalId = "tt1234567"
            });
            await _context.SaveChangesAsync();
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 20.0, null, "Kodi"));

            var state = await _service.GetResumeStateAsync(1, new ResumeLookupRequest(
                MediaItemId: null, ExternalIds: new Dictionary<string, string> { ["imdb"] = "tt1234567" }));

            state.Should().NotBeNull();
            state!.MediaItemId.Should().Be(1);
        }

        // ── RateAsync ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task RateAsync_KnownItem_SetsUserRating()
        {
            var result = await _service.RateAsync(1, new RateRequest(1, 8));

            result.MediaItemId.Should().Be(1);
            result.Rating.Should().Be(8);

            var entry = await _context.UserLibraries.FirstAsync(l => l.UserId == 1 && l.MediaItemId == 1);
            entry.UserRating.Should().Be(8);
        }

        [Fact]
        public async Task RateAsync_NoExistingLibraryEntry_CreatesOneAsCompleted()
        {
            // Rating something implies it was watched -- even if this user's own device
            // never itself scrobbled it (e.g. a different device did the scrobbling).
            await _service.RateAsync(1, new RateRequest(1, 9));

            var entry = await _context.UserLibraries.FirstOrDefaultAsync(l => l.UserId == 1 && l.MediaItemId == 1);
            entry.Should().NotBeNull();
            entry!.Status.Should().Be(LibraryStatus.Completed);
            entry.UserRating.Should().Be(9);
        }

        [Fact]
        public async Task RateAsync_ExistingLibraryEntry_OverwritesRatingWithoutChangingStatus()
        {
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 40.0, null, "Kodi")); // -> Watching, unfinished

            await _service.RateAsync(1, new RateRequest(1, 7));

            var entry = await _context.UserLibraries.FirstAsync(l => l.UserId == 1 && l.MediaItemId == 1);
            entry.UserRating.Should().Be(7);
            entry.Status.Should().Be(LibraryStatus.Watching); // rating alone doesn't force it to Completed

            await _service.RateAsync(1, new RateRequest(1, 3)); // rate again -- overwrites, not additive
            entry.UserRating.Should().Be(3);
        }

        [Fact]
        public async Task RateAsync_ZeroRemovesTheRating_KeepsTheEntry_AndStampsIt()
        {
            await _service.RateAsync(1, new RateRequest(1, 8));

            var result = await _service.RateAsync(1, new RateRequest(1, 0));

            result.Rating.Should().Be(0);
            var entry = await _context.UserLibraries.AsNoTracking().FirstAsync(l => l.UserId == 1 && l.MediaItemId == 1);
            entry.UserRating.Should().BeNull();
            entry.Status.Should().Be(LibraryStatus.Completed, "taking the rating off does not take the item's status with it");
            entry.UserRatingUpdatedAt.Should().NotBeNull("an older provider rating must not put it back");
        }

        [Fact]
        public async Task RateAsync_ZeroForAnItemTheCallerHasNoEntryFor_CreatesNothing()
        {
            var result = await _service.RateAsync(1, new RateRequest(1, 0));

            result.Rating.Should().Be(0);
            (await _context.UserLibraries.AnyAsync(l => l.UserId == 1 && l.MediaItemId == 1)).Should().BeFalse();
        }

        [Theory]
        [InlineData(11)]
        [InlineData(-1)]
        public async Task RateAsync_RatingOutsideZeroToTen_ThrowsArgumentException(int rating)
        {
            await FluentActions.Invoking(() => _service.RateAsync(1, new RateRequest(1, rating)))
                .Should().ThrowAsync<ArgumentException>();
        }

        [Fact]
        public async Task RateAsync_UnknownMediaItemId_Throws()
        {
            await FluentActions.Invoking(() => _service.RateAsync(1, new RateRequest(999, 5)))
                .Should().ThrowAsync<MediaNotFoundException>();
        }

        [Fact]
        public async Task RateAsync_ResolvesByExternalId_LikeScrobbleDoes()
        {
            _context.MediaExternalIds.Add(new MediaExternalId
            {
                MediaItemId = 1, Source = "imdb", ExternalId = "tt1234567"
            });
            await _context.SaveChangesAsync();

            var result = await _service.RateAsync(1, new RateRequest(
                MediaItemId: null, Rating: 6,
                ExternalIds: new Dictionary<string, string> { ["imdb"] = "tt1234567" }));

            result.MediaItemId.Should().Be(1);
        }

        [Fact]
        public async Task RateAsync_UnresolvableTitle_ThrowsAndCreatesNoStub()
        {
            var before = await _context.MediaItems.CountAsync();

            await FluentActions.Invoking(() => _service.RateAsync(1, new RateRequest(
                    MediaItemId: null, Rating: 5,
                    Title: "Something Chronicle Has Never Heard Of", Year: 2026, MediaType: "movie")))
                .Should().ThrowAsync<MediaNotFoundException>();

            (await _context.MediaItems.CountAsync()).Should().Be(before); // never creates a stub
        }

        [Fact]
        public async Task RateAsync_StampsUserRatingUpdatedAt()
        {
            // So a later Trakt/Simkl sync's own most-recent-wins guard
            // (SyncOrchestrationService.UpsertRatingAsync) can tell a live rating apart
            // from a stale provider one instead of always losing to it (a missing stored
            // timestamp always loses in that guard).
            var before = DateTime.UtcNow;
            await _service.RateAsync(1, new RateRequest(1, 8));
            var after = DateTime.UtcNow;

            var entry = await _context.UserLibraries.FirstAsync(l => l.UserId == 1 && l.MediaItemId == 1);
            entry.UserRatingUpdatedAt.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
        }

        // ── GetActiveSessionsAsync ──────────────────────────────────────────────

        [Fact]
        public async Task GetActiveSessionsAsync_RecentScrobble_IsReturned()
        {
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 30.0, DateTime.UtcNow, "Kodi Living Room"));

            var active = await _service.GetActiveSessionsAsync(1);

            active.Should().ContainSingle();
            active[0].MediaItemId.Should().Be(1);
            active[0].DeviceName.Should().Be("Kodi Living Room");
            active[0].ProgressPercent.Should().Be(30.0);
        }

        [Fact]
        public async Task GetActiveSessionsAsync_RecentSyncImport_IsNotShownAsPlayingOnTheService()
        {
            // Regression (2026-10-30): a watch on Vision showed as "Now playing on Simkl" because
            // the Simkl sync wrote a fresh event whose device name is the provider's.
            var provider = new Mock<IImportProvider>();
            provider.SetupGet(p => p.Name).Returns("Simkl");
            var plugins = new Mock<IPluginRegistry>();
            plugins.Setup(r => r.GetImportProviders()).Returns(new[] { provider.Object });
            var service = new ScrobbleService(_context, plugins.Object);

            await service.ScrobbleAsync(1, new ScrobbleRequest(1, 100.0, DateTime.UtcNow, "Simkl"));
            await service.ScrobbleAsync(1, new ScrobbleRequest(1, 76.0, DateTime.UtcNow, "Vision"));

            var active = await service.GetActiveSessionsAsync(1);

            active.Should().ContainSingle().Which.DeviceName.Should().Be("Vision");
        }

        [Fact]
        public async Task GetActiveSessionsAsync_AKodiReconciliationEvent_IsHistory_NotLivePlayback()
        {
            // Regression (2026-11-07): "The War Below" stayed on the Now Playing banner for minutes after it ended, as "Now playing
            // on Chronicle Scraper (reconciled from local Kodi playback)": the Scraper's reconcile pass records a watched event
            // under that device name, which is what Kodi already played, not something playing now.
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 100.0, DateTime.UtcNow, ScrobbleService.ReconciliationDeviceName));

            (await _service.GetActiveSessionsAsync(1)).Should().BeEmpty();

            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 5.0, DateTime.UtcNow, "Kodi downstairs"));
            (await _service.GetActiveSessionsAsync(1)).Should().ContainSingle().Which.DeviceName.Should().Be("Kodi downstairs");
        }

        [Fact]
        public async Task GetActiveSessionsAsync_ScrobbleOlderThanWindow_IsNotReturned()
        {
            // The service's staleness window is 90s — 5 minutes is unambiguously stale
            // regardless of the exact constant, so this doesn't need to know its value.
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 30.0, DateTime.UtcNow.AddMinutes(-5), "Kodi"));

            var active = await _service.GetActiveSessionsAsync(1);

            active.Should().BeEmpty();
        }

        [Fact]
        public async Task GetActiveSessionsAsync_RecentAndMarkedWatched_IsStillReturned()
        {
            // Regression test (2026-08-29): "when I get close to the end of the episode,
            // the banner disappears. it needs to stay up until the video has been turned
            // off." Kodi keeps playing (and scrobbling) well past the 80% watched
            // threshold, all the way to the actual end -- MarkedAsWatched must not hide an
            // otherwise-recent, still-live session.
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 85.0, DateTime.UtcNow, "Kodi"));

            var active = await _service.GetActiveSessionsAsync(1);

            active.Should().ContainSingle();
            active[0].ProgressPercent.Should().Be(85.0);
        }

        [Fact]
        public async Task GetActiveSessionsAsync_ComputesElapsedMinutesFromRuntime()
        {
            // Seeded item 1 has RuntimeMinutes = 45; 40% of 45 = 18.
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 40.0, DateTime.UtcNow, "Kodi"));

            var active = await _service.GetActiveSessionsAsync(1);

            active[0].ElapsedMinutes.Should().Be(18);
            active[0].RuntimeMinutes.Should().Be(45);
        }

        [Fact]
        public async Task GetActiveSessionsAsync_UnknownRuntime_ElapsedMinutesIsNullNotZero()
        {
            _context.MediaItems.Add(new MediaItem
            {
                Id = 2, MediaTypeId = 1, Name = "No Runtime Item",
                RuntimeMinutes = null, HierarchyLevel = 0,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            await _context.SaveChangesAsync();

            await _service.ScrobbleAsync(1, new ScrobbleRequest(2, 40.0, DateTime.UtcNow, "Kodi"));

            var active = await _service.GetActiveSessionsAsync(1);

            active[0].ElapsedMinutes.Should().BeNull();
            active[0].ProgressPercent.Should().Be(40.0); // still present even without a runtime
        }

        [Fact]
        public async Task GetActiveSessionsAsync_TwoDevices_ReturnsOnePerDevice()
        {
            _context.MediaItems.Add(new MediaItem
            {
                Id = 2, MediaTypeId = 1, Name = "Second Item", RuntimeMinutes = 30,
                HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            await _context.SaveChangesAsync();

            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 20.0, DateTime.UtcNow, "Kodi Living Room"));
            await _service.ScrobbleAsync(1, new ScrobbleRequest(2, 60.0, DateTime.UtcNow, "Kodi Bedroom"));

            var active = await _service.GetActiveSessionsAsync(1);

            active.Should().HaveCount(2);
            active.Select(a => a.DeviceName).Should().BeEquivalentTo(["Kodi Living Room", "Kodi Bedroom"]);
        }

        [Fact]
        public async Task GetActiveSessionsAsync_SameDeviceMultiplePings_ReturnsOnlyTheLatest()
        {
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 10.0, DateTime.UtcNow.AddSeconds(-30), "Kodi"));
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 15.0, DateTime.UtcNow, "Kodi"));

            var active = await _service.GetActiveSessionsAsync(1);

            active.Should().ContainSingle();
            active[0].ProgressPercent.Should().Be(15.0); // the more recent ping wins, not the first
        }

        [Fact]
        public async Task GetActiveSessionsAsync_DoesNotLeakOtherUsersSessions()
        {
            _context.Users.Add(new User
            {
                Id = 2, Username = "otheruser", PasswordHash = "hash",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            await _context.SaveChangesAsync();

            await _service.ScrobbleAsync(2, new ScrobbleRequest(1, 20.0, DateTime.UtcNow, "Kodi"));

            var active = await _service.GetActiveSessionsAsync(1);

            active.Should().BeEmpty();
        }

        // ── GetActiveSessionsAsync: episode season/episode numbers + poster roll-up ──

        private async Task<(MediaItem show, MediaItem season, MediaItem episode)> SeedEpisodeHierarchyAsync(
            string? showPoster, string? seasonPoster, string? episodePoster)
        {
            var show = new MediaItem
            {
                Id = 10, MediaTypeId = 1, Name = "Rick and Morty", Year = 2013, PosterUrl = showPoster,
                HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            var season = new MediaItem
            {
                Id = 11, MediaTypeId = 1, Name = "Season 3", Number = 3, ParentId = 10, PosterUrl = seasonPoster,
                HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            var episode = new MediaItem
            {
                Id = 12, MediaTypeId = 1, Name = "Vindicators 3", Number = 4, ParentId = 11, PosterUrl = episodePoster,
                RuntimeMinutes = 22, HierarchyLevel = 2, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            _context.MediaItems.AddRange(show, season, episode);
            await _context.SaveChangesAsync();
            return (show, season, episode);
        }

        [Fact]
        public async Task GetActiveSessionsAsync_Episode_ReturnsSeasonAndEpisodeNumbers()
        {
            await SeedEpisodeHierarchyAsync(showPoster: null, seasonPoster: null, episodePoster: null);
            await _service.ScrobbleAsync(1, new ScrobbleRequest(12, 30.0, DateTime.UtcNow, "Kodi"));

            var active = await _service.GetActiveSessionsAsync(1);

            active.Should().ContainSingle();
            active[0].Season.Should().Be(3);
            active[0].Episode.Should().Be(4);
        }

        [Fact]
        public async Task GetActiveSessionsAsync_Movie_SeasonAndEpisodeAreNull()
        {
            // Seeded item 1 is a plain HierarchyLevel-2 "episode"-shaped item with no
            // parent -- exercises the movie/no-hierarchy path, where Season/Episode must
            // stay null rather than resolving a nonexistent parent chain.
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 30.0, DateTime.UtcNow, "Kodi"));

            var active = await _service.GetActiveSessionsAsync(1);

            active[0].Season.Should().BeNull();
            active[0].Episode.Should().BeNull();
        }

        [Fact]
        public async Task GetActiveSessionsAsync_EpisodeHasOwnPoster_UsesIt()
        {
            await SeedEpisodeHierarchyAsync(showPoster: "show.jpg", seasonPoster: "season.jpg", episodePoster: "episode.jpg");
            await _service.ScrobbleAsync(1, new ScrobbleRequest(12, 30.0, DateTime.UtcNow, "Kodi"));

            var active = await _service.GetActiveSessionsAsync(1);

            active[0].PosterUrl.Should().Be("episode.jpg");
        }

        [Fact]
        public async Task GetActiveSessionsAsync_EpisodeHasNoPoster_RollsUpToSeason()
        {
            // Per-user request (2026-08-29): "if the episode doesn't have a poster, roll
            // up to the season."
            await SeedEpisodeHierarchyAsync(showPoster: "show.jpg", seasonPoster: "season.jpg", episodePoster: null);
            await _service.ScrobbleAsync(1, new ScrobbleRequest(12, 30.0, DateTime.UtcNow, "Kodi"));

            var active = await _service.GetActiveSessionsAsync(1);

            active[0].PosterUrl.Should().Be("season.jpg");
        }

        [Fact]
        public async Task GetActiveSessionsAsync_EpisodeAndSeasonHaveNoPoster_RollsUpToShow()
        {
            // "no season poster, roll up to the show."
            await SeedEpisodeHierarchyAsync(showPoster: "show.jpg", seasonPoster: null, episodePoster: null);
            await _service.ScrobbleAsync(1, new ScrobbleRequest(12, 30.0, DateTime.UtcNow, "Kodi"));

            var active = await _service.GetActiveSessionsAsync(1);

            active[0].PosterUrl.Should().Be("show.jpg");
        }

        [Fact]
        public async Task GetActiveSessionsAsync_NoPosterAnywhereInHierarchy_IsNull()
        {
            await SeedEpisodeHierarchyAsync(showPoster: null, seasonPoster: null, episodePoster: null);
            await _service.ScrobbleAsync(1, new ScrobbleRequest(12, 30.0, DateTime.UtcNow, "Kodi"));

            var active = await _service.GetActiveSessionsAsync(1);

            active[0].PosterUrl.Should().BeNull();
        }

        // ── CleanupCrossShowCorruptionAsync: repairs history predating the live guard ──

        [Fact]
        public async Task CleanupCrossShowCorruptionAsync_DryRun_ReportsWithoutChangingAnything()
        {
            var show1 = new MediaItem { Id = 601, MediaTypeId = 1, Name = "Show One", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var show2 = new MediaItem { Id = 602, MediaTypeId = 1, Name = "Show Two", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epA = new MediaItem { Id = 603, MediaTypeId = 1, Name = "Episode A", ParentId = 601, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epB = new MediaItem { Id = 604, MediaTypeId = 1, Name = "Episode B", ParentId = 602, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _context.MediaItems.AddRange(show1, show2, epA, epB);

            var timestamp = DateTime.UtcNow;
            // Inserted directly, bypassing ScrobbleAsync's own live guard -- simulates
            // corruption recorded BEFORE that guard existed, which is exactly what this
            // cleanup pass exists to repair.
            _context.InteractionEvents.AddRange(
                new InteractionEvent { UserId = 1, MediaItemId = 603, Timestamp = timestamp, ProgressPercent = 100, MarkedAsWatched = true, CreatedAt = timestamp },
                new InteractionEvent { UserId = 1, MediaItemId = 604, Timestamp = timestamp, ProgressPercent = 100, MarkedAsWatched = true, CreatedAt = timestamp });
            await _context.SaveChangesAsync();

            var result = await _service.CleanupCrossShowCorruptionAsync(dryRun: true);

            result.DryRun.Should().BeTrue();
            result.PoisonedEventCount.Should().Be(2);
            result.AffectedUserCount.Should().Be(1);
            result.AffectedMediaItemCount.Should().Be(2);
            (await _context.InteractionEvents.CountAsync()).Should().Be(2, "a dry run must not delete anything");
        }

        [Fact]
        public async Task CleanupCrossShowCorruptionAsync_DeletesPoisonedEventsAndResetsLibraryToUnwatched()
        {
            var show1 = new MediaItem { Id = 611, MediaTypeId = 1, Name = "Show One", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var show2 = new MediaItem { Id = 612, MediaTypeId = 1, Name = "Show Two", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epA = new MediaItem { Id = 613, MediaTypeId = 1, Name = "Episode A", ParentId = 611, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epB = new MediaItem { Id = 614, MediaTypeId = 1, Name = "Episode B", ParentId = 612, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _context.MediaItems.AddRange(show1, show2, epA, epB);

            var timestamp = DateTime.UtcNow;
            _context.InteractionEvents.AddRange(
                new InteractionEvent { UserId = 1, MediaItemId = 613, Timestamp = timestamp, ProgressPercent = 100, MarkedAsWatched = true, CreatedAt = timestamp },
                new InteractionEvent { UserId = 1, MediaItemId = 614, Timestamp = timestamp, ProgressPercent = 100, MarkedAsWatched = true, CreatedAt = timestamp });
            // The corrupted UserLibrary state that resulted from those two fabricated events --
            // this is what the manual School Spirits/Spider-Noir cleanup reset by hand.
            _context.UserLibraries.AddRange(
                new UserLibrary { UserId = 1, MediaItemId = 613, Status = LibraryStatus.Completed, CompletedAt = timestamp, AddedAt = timestamp, UpdatedAt = timestamp },
                new UserLibrary { UserId = 1, MediaItemId = 614, Status = LibraryStatus.Completed, CompletedAt = timestamp, AddedAt = timestamp, UpdatedAt = timestamp });
            await _context.SaveChangesAsync();

            var result = await _service.CleanupCrossShowCorruptionAsync(dryRun: false);

            result.DryRun.Should().BeFalse();
            result.PoisonedEventCount.Should().Be(2);
            (await _context.InteractionEvents.CountAsync()).Should().Be(0, "both fabricated events must be deleted");

            var libA = await _context.UserLibraries.SingleAsync(l => l.MediaItemId == 613);
            libA.Status.Should().Be(LibraryStatus.Unwatched);
            libA.CompletedAt.Should().BeNull();

            var libB = await _context.UserLibraries.SingleAsync(l => l.MediaItemId == 614);
            libB.Status.Should().Be(LibraryStatus.Unwatched);
            libB.CompletedAt.Should().BeNull();
        }

        [Fact]
        public async Task CleanupCrossShowCorruptionAsync_KeepsGenuineEventAfterRemovingThePoisonedOne()
        {
            // Mirrors the real Spider-Noir fix: one item has a genuine, earlier, non-watched
            // scrobble alongside the later fabricated cross-show "watched" one. Deleting only
            // the poisoned event must leave the genuine progress intact via a replay, not wipe
            // the item back to a blank slate.
            var show1 = new MediaItem { Id = 621, MediaTypeId = 1, Name = "Show One", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var show2 = new MediaItem { Id = 622, MediaTypeId = 1, Name = "Show Two", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epA = new MediaItem { Id = 623, MediaTypeId = 1, Name = "Episode A", ParentId = 621, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epB = new MediaItem { Id = 624, MediaTypeId = 1, Name = "Episode B", ParentId = 622, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _context.MediaItems.AddRange(show1, show2, epA, epB);

            var genuineTime = DateTime.UtcNow.AddDays(-30);
            var poisonedTime = DateTime.UtcNow;
            _context.InteractionEvents.AddRange(
                new InteractionEvent { UserId = 1, MediaItemId = 623, Timestamp = genuineTime, ProgressPercent = 43.79, MarkedAsWatched = false, CreatedAt = genuineTime },
                new InteractionEvent { UserId = 1, MediaItemId = 623, Timestamp = poisonedTime, ProgressPercent = 100, MarkedAsWatched = true, CreatedAt = poisonedTime },
                new InteractionEvent { UserId = 1, MediaItemId = 624, Timestamp = poisonedTime, ProgressPercent = 100, MarkedAsWatched = true, CreatedAt = poisonedTime });
            await _context.SaveChangesAsync();

            var result = await _service.CleanupCrossShowCorruptionAsync(dryRun: false);

            result.PoisonedEventCount.Should().Be(2, "only the two same-instant cross-show events are poisoned, not the earlier genuine one");
            (await _context.InteractionEvents.CountAsync(e => e.MediaItemId == 623)).Should().Be(1, "the genuine earlier event must survive");

            var libA = await _context.UserLibraries.SingleAsync(l => l.MediaItemId == 623);
            libA.Status.Should().Be(LibraryStatus.Watching, "the surviving genuine 43.79% event should leave this item Watching, not Unwatched or falsely Completed");
            libA.LastKnownProgressPercent.Should().Be(43.79);
        }

        [Fact]
        public async Task CleanupCrossShowCorruptionAsync_ItemWithMultipleSurvivingEvents_ReplaysAllWithoutDuplicateRowError()
        {
            // Regression test for a live bug (2026-09-22): replaying more than one surviving
            // event for the same item without saving after each one let UpsertLibraryStateAsync
            // re-query the database, still find no row (the real one was still unsaved), and
            // create a second one -- a UNIQUE constraint violation on (UserId, MediaItemId) as
            // soon as anything triggered a flush. This item has THREE surviving events after
            // its poisoned one is removed, specifically to catch that regression.
            var show1 = new MediaItem { Id = 641, MediaTypeId = 1, Name = "Show One", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var show2 = new MediaItem { Id = 642, MediaTypeId = 1, Name = "Show Two", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epA = new MediaItem { Id = 643, MediaTypeId = 1, Name = "Episode A", ParentId = 641, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epB = new MediaItem { Id = 644, MediaTypeId = 1, Name = "Episode B", ParentId = 642, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _context.MediaItems.AddRange(show1, show2, epA, epB);

            var t0 = DateTime.UtcNow.AddDays(-3);
            var t1 = DateTime.UtcNow.AddDays(-2);
            var t2 = DateTime.UtcNow.AddDays(-1);
            var poisonedTime = DateTime.UtcNow;
            _context.InteractionEvents.AddRange(
                new InteractionEvent { UserId = 1, MediaItemId = 643, Timestamp = t0, ProgressPercent = 10, MarkedAsWatched = false, CreatedAt = t0 },
                new InteractionEvent { UserId = 1, MediaItemId = 643, Timestamp = t1, ProgressPercent = 55, MarkedAsWatched = false, CreatedAt = t1 },
                new InteractionEvent { UserId = 1, MediaItemId = 643, Timestamp = t2, ProgressPercent = 90, MarkedAsWatched = true, CreatedAt = t2 },
                new InteractionEvent { UserId = 1, MediaItemId = 643, Timestamp = poisonedTime, ProgressPercent = 100, MarkedAsWatched = true, CreatedAt = poisonedTime },
                new InteractionEvent { UserId = 1, MediaItemId = 644, Timestamp = poisonedTime, ProgressPercent = 100, MarkedAsWatched = true, CreatedAt = poisonedTime });
            await _context.SaveChangesAsync();

            var act = () => _service.CleanupCrossShowCorruptionAsync(dryRun: false);
            await act.Should().NotThrowAsync();

            (await _context.InteractionEvents.CountAsync(e => e.MediaItemId == 643)).Should().Be(3, "the three genuine, non-colliding events must survive");
            var lib = await _context.UserLibraries.SingleAsync(l => l.MediaItemId == 643);
            lib.Status.Should().Be(LibraryStatus.Completed, "the surviving t2 event already crossed the watched threshold");
            lib.LastKnownProgressPercent.Should().Be(90);
        }

        [Fact]
        public async Task CleanupCrossShowCorruptionAsync_ReconciliationSourcedSubThresholdGroup_AlsoDeleted()
        {
            // Regression test for a live bug (2026-09-22): 17 School Spirits episodes were all
            // pushed by the Kodi reconciliation device with ProgressPercent=100 and
            // MarkedAsWatched=0 sharing one identical timestamp -- none of them individually
            // crossing the watched threshold once the live guard had already downgraded them --
            // so the original MarkedAsWatched=true-only detection here never touched them.
            var show1 = new MediaItem { Id = 661, MediaTypeId = 1, Name = "Show One", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var show2 = new MediaItem { Id = 662, MediaTypeId = 1, Name = "Show Two", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epA = new MediaItem { Id = 663, MediaTypeId = 1, Name = "Episode A", ParentId = 661, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epB = new MediaItem { Id = 664, MediaTypeId = 1, Name = "Episode B", ParentId = 662, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _context.MediaItems.AddRange(show1, show2, epA, epB);

            var timestamp = DateTime.UtcNow;
            const string device = "Chronicle Scraper (reconciled from local Kodi playback)";
            _context.InteractionEvents.AddRange(
                new InteractionEvent { UserId = 1, MediaItemId = 663, Timestamp = timestamp, ProgressPercent = 100, MarkedAsWatched = false, DeviceName = device, CreatedAt = timestamp },
                new InteractionEvent { UserId = 1, MediaItemId = 664, Timestamp = timestamp, ProgressPercent = 100, MarkedAsWatched = false, DeviceName = device, CreatedAt = timestamp });
            _context.UserLibraries.AddRange(
                new UserLibrary { UserId = 1, MediaItemId = 663, Status = LibraryStatus.Watching, LastKnownProgressPercent = 100, AddedAt = timestamp, UpdatedAt = timestamp },
                new UserLibrary { UserId = 1, MediaItemId = 664, Status = LibraryStatus.Watching, LastKnownProgressPercent = 100, AddedAt = timestamp, UpdatedAt = timestamp });
            await _context.SaveChangesAsync();

            var result = await _service.CleanupCrossShowCorruptionAsync(dryRun: false);

            result.PoisonedEventCount.Should().Be(2);
            (await _context.InteractionEvents.CountAsync()).Should().Be(0);
            var libA = await _context.UserLibraries.SingleAsync(l => l.MediaItemId == 663);
            libA.Status.Should().Be(LibraryStatus.Unwatched);
            libA.LastKnownProgressPercent.Should().BeNull();
        }

        [Fact]
        public async Task CleanupCrossShowCorruptionAsync_NonReconciliationSubThresholdGroup_LeftAlone()
        {
            // The narrower rule still governs everything else: two ordinary devices legitimately
            // scrobbling sub-threshold progress for two different shows at a coincidentally
            // identical timestamp, with no watched=true claim anywhere in the group, must not
            // be treated as corruption.
            var show1 = new MediaItem { Id = 671, MediaTypeId = 1, Name = "Show One", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var show2 = new MediaItem { Id = 672, MediaTypeId = 1, Name = "Show Two", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epA = new MediaItem { Id = 673, MediaTypeId = 1, Name = "Episode A", ParentId = 671, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epB = new MediaItem { Id = 674, MediaTypeId = 1, Name = "Episode B", ParentId = 672, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _context.MediaItems.AddRange(show1, show2, epA, epB);

            var timestamp = DateTime.UtcNow;
            _context.InteractionEvents.AddRange(
                new InteractionEvent { UserId = 1, MediaItemId = 673, Timestamp = timestamp, ProgressPercent = 40, MarkedAsWatched = false, DeviceName = "Kodi Living Room", CreatedAt = timestamp },
                new InteractionEvent { UserId = 1, MediaItemId = 674, Timestamp = timestamp, ProgressPercent = 25, MarkedAsWatched = false, DeviceName = "Kodi Bedroom", CreatedAt = timestamp });
            await _context.SaveChangesAsync();

            var result = await _service.CleanupCrossShowCorruptionAsync(dryRun: false);

            result.PoisonedEventCount.Should().Be(0);
            (await _context.InteractionEvents.CountAsync()).Should().Be(2);
        }

        [Fact]
        public async Task RepairOrphanedUserLibrariesAsync_RebuildsRowForItemWithEventsButNoLibraryRow()
        {
            var item = new MediaItem { Id = 651, MediaTypeId = 1, Name = "Orphaned Item", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _context.MediaItems.Add(item);
            var timestamp = DateTime.UtcNow;
            _context.InteractionEvents.Add(new InteractionEvent
            {
                UserId = 1, MediaItemId = 651, Timestamp = timestamp, ProgressPercent = 85, MarkedAsWatched = true, CreatedAt = timestamp,
            });
            // Deliberately no matching UserLibrary row -- simulates the state an interrupted
            // admin repair pass can leave behind.
            await _context.SaveChangesAsync();

            var repaired = await _service.RepairOrphanedUserLibrariesAsync();

            repaired.Should().Be(1);
            var lib = await _context.UserLibraries.SingleAsync(l => l.MediaItemId == 651);
            lib.Status.Should().Be(LibraryStatus.Completed);
        }

        [Fact]
        public async Task RepairOrphanedUserLibrariesAsync_NoOrphans_ReturnsZeroAndChangesNothing()
        {
            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 50.0, null, null));

            var repaired = await _service.RepairOrphanedUserLibrariesAsync();

            repaired.Should().Be(0);
        }

        [Fact]
        public async Task CleanupCrossShowCorruptionAsync_SameShowSharedTimestamp_NeverTouched()
        {
            // A legitimate "mark whole season as watched" batch -- must never be treated as
            // corruption just because it shares a timestamp across multiple items.
            var show = new MediaItem { Id = 631, MediaTypeId = 1, Name = "Show", HierarchyLevel = 0, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epA = new MediaItem { Id = 632, MediaTypeId = 1, Name = "Episode A", ParentId = 631, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var epB = new MediaItem { Id = 633, MediaTypeId = 1, Name = "Episode B", ParentId = 631, HierarchyLevel = 1, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            _context.MediaItems.AddRange(show, epA, epB);

            var timestamp = DateTime.UtcNow;
            _context.InteractionEvents.AddRange(
                new InteractionEvent { UserId = 1, MediaItemId = 632, Timestamp = timestamp, ProgressPercent = 100, MarkedAsWatched = true, CreatedAt = timestamp },
                new InteractionEvent { UserId = 1, MediaItemId = 633, Timestamp = timestamp, ProgressPercent = 100, MarkedAsWatched = true, CreatedAt = timestamp });
            await _context.SaveChangesAsync();

            var result = await _service.CleanupCrossShowCorruptionAsync(dryRun: false);

            result.PoisonedEventCount.Should().Be(0);
            (await _context.InteractionEvents.CountAsync()).Should().Be(2);
        }

        [Fact]
        public async Task ScrobbleAsync_WatchClaimDatedBeforeTheUsersReset_IsIgnoredEntirely()
        {
            // A Kodi device still carrying the old playcount re-reports it with its own old lastplayed;
            // the user reset the episode after that, so the claim must change nothing (or a reset can
            // never stick -- it used to undo itself within minutes).
            var resetAt = new DateTime(2026, 9, 25, 9, 0, 0, DateTimeKind.Utc);
            _context.UserLibraries.Add(new UserLibrary
            {
                UserId = 1, MediaItemId = 1, Status = LibraryStatus.Unwatched, WatchResetAt = resetAt,
                AddedAt = resetAt, UpdatedAt = resetAt,
            });
            await _context.SaveChangesAsync();

            var result = await _service.ScrobbleAsync(1, new ScrobbleRequest(
                1, 100.0, new DateTime(2026, 9, 19, 17, 10, 40), ScrobbleService.ReconciliationDeviceName));

            result.MarkedAsWatched.Should().BeFalse();
            (await _context.InteractionEvents.CountAsync()).Should().Be(0);
            (await _context.UserLibraries.SingleAsync()).Status.Should().Be(LibraryStatus.Unwatched);
        }

        [Fact]
        public async Task ScrobbleAsync_WatchClaimAfterTheReset_IsAGenuineRewatch()
        {
            var resetAt = new DateTime(2026, 9, 25, 9, 0, 0, DateTimeKind.Utc);
            _context.UserLibraries.Add(new UserLibrary
            {
                UserId = 1, MediaItemId = 1, Status = LibraryStatus.Unwatched, WatchResetAt = resetAt,
                AddedAt = resetAt, UpdatedAt = resetAt,
            });
            await _context.SaveChangesAsync();

            var result = await _service.ScrobbleAsync(1, new ScrobbleRequest(
                1, 100.0, new DateTime(2026, 9, 26, 20, 0, 0), "Kodi"));

            result.MarkedAsWatched.Should().BeTrue();
            (await _context.InteractionEvents.CountAsync()).Should().Be(1);
            (await _context.UserLibraries.SingleAsync()).Status.Should().Be(LibraryStatus.Completed);
        }

        [Fact]
        public async Task ScrobbleAsync_FinishOlderThanTheStoredPosition_KeepsTheRewatchPosition()
        {
            // Finished earlier, then a rewatch on another device left a position at 75.86%. A device
            // reporting its own older finish must not erase that position.
            var finished = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
            var resumed  = new DateTime(2026, 11, 23, 18, 57, 35, DateTimeKind.Utc);
            _context.UserLibraries.Add(new UserLibrary
            {
                UserId = 1, MediaItemId = 1, Status = LibraryStatus.Completed, CompletedAt = finished,
                ResumePositionPercent = 75.86, ResumeUpdatedAt = resumed, AddedAt = finished, UpdatedAt = resumed,
            });
            await _context.SaveChangesAsync();

            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 100.0, new DateTime(2026, 11, 10, 20, 0, 0, DateTimeKind.Utc), "Kodi"));

            var entry = await _context.UserLibraries.SingleAsync();
            entry.ResumePositionPercent.Should().Be(75.86);
            entry.ResumeUpdatedAt.Should().Be(resumed);
        }

        [Fact]
        public async Task ScrobbleAsync_FinishNewerThanTheStoredPosition_ClearsIt()
        {
            var resumed = new DateTime(2026, 11, 23, 18, 0, 0, DateTimeKind.Utc);
            _context.UserLibraries.Add(new UserLibrary
            {
                UserId = 1, MediaItemId = 1, Status = LibraryStatus.Watching,
                ResumePositionPercent = 75.86, ResumeUpdatedAt = resumed, AddedAt = resumed, UpdatedAt = resumed,
            });
            await _context.SaveChangesAsync();

            await _service.ScrobbleAsync(1, new ScrobbleRequest(1, 100.0, new DateTime(2026, 11, 23, 19, 30, 0, DateTimeKind.Utc), "Kodi"));

            var entry = await _context.UserLibraries.SingleAsync();
            entry.Status.Should().Be(LibraryStatus.Completed);
            entry.ResumePositionPercent.Should().BeNull();
            entry.ResumeUpdatedAt.Should().BeNull();
        }

        public void Dispose() => _context.Dispose();
    }
}
