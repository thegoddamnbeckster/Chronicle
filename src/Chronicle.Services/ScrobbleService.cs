using Chronicle.Core.Exceptions;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Services.Matching;
using Chronicle.Services.Plugins;
using Microsoft.EntityFrameworkCore;

namespace Chronicle.Services
{
    public class ScrobbleService : IScrobbleService
    {
        private static double WatchedThreshold => Tunables.Value(Tunables.WatchedPercent);
        private readonly ChronicleDbContext _context;

        private readonly IPluginRegistry? _plugins;

        public ScrobbleService(ChronicleDbContext context, IPluginRegistry? plugins = null)
        {
            _context = context;
            _plugins = plugins;
        }

        public async Task<ScrobbleResult> ScrobbleAsync(int userId, ScrobbleRequest request, CancellationToken ct = default)
        {
            var mediaItemId = request.MediaItemId
                ?? (await FindOrCreateMediaItemAsync(request, ct)).Id;
            var isTrack = await SamePlayGuard.IsTrackItemAsync(_context, mediaItemId, ct);

            var mediaItemExists = await _context.MediaItems.AnyAsync(m => m.Id == mediaItemId, ct);
            if (!mediaItemExists)
                throw new MediaNotFoundException(mediaItemId);

            // Each scrobbler has its own "watched" setting and sends it with the report; one that
            // sends none is judged by the server-wide value.
            var markedAsWatched = request.ProgressPercent >= (request.WatchedPercent ?? WatchedThreshold);
            var timestamp = request.Timestamp ?? DateTime.UtcNow;

            // Confirmed live (2026-09-21): a client-side reconciliation feature (Chronicle_
            // Scraper's "reconcile from local Kodi playback") imports whatever a Kodi device's
            // own local library says is watched, on the theory that Kodi's own state is a real
            // signal worth trusting. It isn't always -- confirmed one single claimed watch
            // instant covering 106 episodes across 4 completely unrelated shows (Kodi's own
            // playcount/lastplayed apparently shared across them from some local library
            // artifact, not real per-episode playback). No genuine single Kodi action (marking
            // an episode, season, or whole show watched) can ever span more than one show or
            // movie at the exact same instant, so that shape is definitive proof the claimed
            // timestamp isn't a real, distinct watch event.
            //
            // Checked regardless of markedAsWatched (confirmed live 2026-09-22: the same
            // reconciliation feature also fires push_resume with a poisoned shared timestamp
            // for items that never cross the watched threshold at all -- e.g. 17 different
            // School Spirits episodes all claiming ProgressPercent=100 at one identical
            // instant, which used to sail straight through since this check only ran when
            // markedAsWatched was already true). A poisoned event still gets recorded for
            // audit purposes (evt below), but must not move this item's derived state at
            // all -- not just its watched flag, but its status/progress too, since none of
            // it can be trusted once the timestamp itself is proven fabricated.
            // A watch claim dated at or before the user's own explicit reset of this item is a
            // pre-reset echo (e.g. a Kodi device still carrying the old playcount) -- record
            // nothing and change nothing, or the reset could never stick. Only claims that carry
            // their own timestamp can be pre-reset; a live scrobble ("now") is always newer.
            if (request.Timestamp is { } claimedAt)
            {
                var stamps = await _context.UserLibraries.AsNoTracking()
                    .Where(l => l.UserId == userId && l.MediaItemId == mediaItemId)
                    .Select(l => new { l.WatchResetAt, l.UnwatchedAt }).FirstOrDefaultAsync(ct);
                var resetAt = Chronicle.Core.Helpers.WatchStamps.Latest(stamps?.WatchResetAt, stamps?.UnwatchedAt);
                if (WatchResetGuard.IsAtOrBeforeReset(claimedAt, request.DeviceName, resetAt))
                    return new ScrobbleResult(new InteractionEvent
                    {
                        UserId = userId, MediaItemId = mediaItemId, Timestamp = claimedAt,
                        ProgressPercent = request.ProgressPercent, DeviceName = request.DeviceName,
                        MarkedAsWatched = false, CreatedAt = DateTime.UtcNow,
                    }, false);
            }

            // A track another source already recorded as this same play (see SamePlayGuard) is not recorded twice.
            if (isTrack && markedAsWatched && request.Timestamp is { } playedAt
                && await SamePlayGuard.FindAsync(_context, userId, mediaItemId, playedAt, ct) is { } samePlay)
                return new ScrobbleResult(samePlay, true);

            var isCrossShowPoisoned = await IsCrossShowPoisonedTimestampAsync(userId, mediaItemId, timestamp, ct);
            if (isCrossShowPoisoned)
                markedAsWatched = false;

            // Every scrobble (not just watched-threshold crossings) upserts the library
            // entry -- resume position needs to be current after every progress update,
            // not just once an item is finished. See UpsertLibraryStateAsync. A poisoned
            // event is the one exception: it still gets recorded as an InteractionEvent
            // below, but the `poisoned` flag tells UpsertLibraryStateAsync to leave every
            // existing field alone (or, for a brand-new row, add it with no inferred
            // status/progress) -- nothing about this item's derived state may move as a
            // result of a timestamp already proven fabricated.
            // Music is only ever played or not: a track report below its own watched mark leaves the library alone (no row, no
            // status, no resume position), and is kept as an event only because the Now Playing card reads events.
            var entry = isTrack && !markedAsWatched
                ? null
                : await UpsertLibraryStateAsync(
                    userId, mediaItemId, isCrossShowPoisoned ? null : request.ProgressPercent, markedAsWatched, timestamp, ct,
                    poisoned: isCrossShowPoisoned);

            // Idempotency guard, checked up front: Kodi's periodic reconciliation pass
            // resends every library item's state on every tick using Kodi's own lastplayed
            // timestamp (not "now"), so the same (user, item, timestamp) triple is expected
            // to repeat constantly for items that haven't changed. Relying solely on the
            // unique-constraint catch below for this routine case meant SaveChangesAsync
            // threw thousands of times a day, and EF Core logs a full [ERR] stack trace for
            // every failed save at its own diagnostics layer before our catch ever runs.
            // Checking first avoids that log spam for the expected case; the catch stays as
            // a fallback for the genuine concurrent-request race.
            var preExisting = await _context.InteractionEvents.AsNoTracking()
                .FirstOrDefaultAsync(e => e.UserId == userId
                                       && e.MediaItemId == mediaItemId
                                       && e.Timestamp == timestamp, ct);
            if (preExisting != null)
                return new ScrobbleResult(preExisting, markedAsWatched);

            var evt = new InteractionEvent
            {
                UserId          = userId,
                MediaItemId     = mediaItemId,
                Timestamp       = timestamp,
                ProgressPercent = request.ProgressPercent,
                DeviceName      = request.DeviceName,
                MarkedAsWatched = markedAsWatched,
                CreatedAt       = DateTime.UtcNow
            };

            _context.InteractionEvents.Add(evt);

            try
            {
                await _context.SaveChangesAsync(ct);
                return new ScrobbleResult(evt, markedAsWatched);
            }
            catch (DbUpdateException ex) when (entry is not null && IsUniqueConstraintViolation(ex, "user_libraries"))
            {
                // Two concurrent first-time scrobbles for the same (user, item) both found
                // no existing row and both tried to insert, tripping the unique index. The
                // whole SaveChangesAsync failed atomically, so evt's insert didn't land
                // either -- detach only the losing UserLibrary insert (not the whole change
                // set, which would also discard the still-valid evt add), reload the row the
                // other request just committed, and retry as an update against it.
                _context.Entry(entry).State = EntityState.Detached;
                entry = await UpsertLibraryStateAsync(
                    userId, mediaItemId, isCrossShowPoisoned ? null : request.ProgressPercent, markedAsWatched, timestamp, ct,
                    poisoned: isCrossShowPoisoned);
                await _context.SaveChangesAsync(ct);
                return new ScrobbleResult(evt, markedAsWatched);
            }
            catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex, "interaction_events"))
            {
                // Genuine race: two concurrent requests both passed the pre-check above
                // before either had committed. Detach only the failed event insert -- the
                // UserLibrary upsert above is still a valid, unrelated change and must
                // survive this retry -- then return the row the other request just committed.
                _context.Entry(evt).State = EntityState.Detached;
                await _context.SaveChangesAsync(ct);
                var existing = await _context.InteractionEvents.AsNoTracking()
                    .FirstAsync(e => e.UserId == userId
                                  && e.MediaItemId == mediaItemId
                                  && e.Timestamp == timestamp, ct);
                return new ScrobbleResult(existing, markedAsWatched);
            }
        }

        /// <summary>
        /// If the caller couldn't tell us Season/Episode itself (see
        /// MediaItemMatcher.TryParseEmbeddedEpisodeInfo's own doc for exactly when/why that
        /// happens), try to recover them from Title before doing anything else -- otherwise every
        /// step downstream (the show lookup, and stub creation if that fails) works off a raw
        /// "Show - S01E08 - Episode Title" string instead of the actual show title. A caller that
        /// already knows its own Season/Episode is never second-guessed here, MediaType is only
        /// filled in when the caller left it blank, and an explicit EpisodeTitle the caller DID
        /// provide always wins over whatever this recovers from Title.
        /// </summary>
        private static ScrobbleRequest ApplyEmbeddedEpisodeInfoIfNeeded(ScrobbleRequest request)
        {
            if (request.Season.HasValue || request.Episode.HasValue || request.Title is null)
                return request;

            var parsed = MediaItemMatcher.TryParseEmbeddedEpisodeInfo(request.Title);
            if (parsed is not { } info)
                return request;

            return request with
            {
                Title        = info.ShowTitle,
                Season       = info.Season,
                Episode      = info.Episode,
                EpisodeTitle = request.EpisodeTitle ?? info.EpisodeTitle,
                MediaType    = request.MediaType ?? MediaTypeRegistry.FamilyDefault(ProviderFamilies.Tv)?.Name,
            };
        }

        /// <summary>
        /// Resolves a <see cref="ScrobbleRequest"/> that arrived without a Chronicle
        /// MediaItemId (e.g. from the Kodi addon scrobbling an item Chronicle has never
        /// seen before) — matches by external ID first, then title+year scoped to media
        /// type, then creates a stub item. The type resolution and title/year matching
        /// themselves live in <see cref="MediaItemMatcher"/>, shared with
        /// <c>ImportService.FindOrCreateMediaItemAsync</c> and
        /// <c>SyncOrchestrationService.MatchOrCreateAsync</c> — those three used to each
        /// carry their own copy, which had drifted out of sync (see MediaItemMatcher's own
        /// docs for the bug that caused).
        /// </summary>
        private async Task<MediaItem> FindOrCreateMediaItemAsync(ScrobbleRequest request, CancellationToken ct)
        {
            // Music: artist, album and title together identify the track, filed exactly as an import files it.
            if (!string.IsNullOrWhiteSpace(request.ArtistName)
                && SamePlayGuard.IsTrackType(MediaItemMatcher.NormalizeMediaTypeName(request.MediaType ?? "track")))
            {
                if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.AlbumName))
                    throw new ArgumentException("A track is identified by artist, album and title; all three are required.");
                return (await MusicItemResolver.ResolveAsync(_context, _plugins, request.MediaType ?? "track",
                    request.ArtistName, request.AlbumName, request.Title, null, null, request.ExternalIds, ct)).item;
            }

            request = ApplyEmbeddedEpisodeInfoIfNeeded(request);
            var externalIds = request.ExternalIds ?? new Dictionary<string, string>();
            var found = await TryFindMediaItemAsync(request.Title, request.Year, request.MediaType, externalIds, ct);
            if (found != null)
            {
                await StoreExternalIdsAsync(found.Id, externalIds, ct);
                return await ResolveEpisodeIfRequestedAsync(found, request, ct);
            }

            if (string.IsNullOrWhiteSpace(request.Title))
                throw new ArgumentException(
                    "Scrobble request has no MediaItemId and no Title to create a stub item from.");

            var stubTypeId = await MediaItemMatcher.ResolveMediaTypeIdForStubAsync(_context, request.MediaType, ct);
            var stub = new MediaItem
            {
                MediaTypeId    = stubTypeId,
                Name           = request.Title,
                Year           = request.Year,
                HierarchyLevel = 0,
                CreatedAt      = DateTime.UtcNow,
                UpdatedAt      = DateTime.UtcNow,
            };
            _context.MediaItems.Add(stub);
            await _context.SaveChangesAsync(ct);   // need the id before adding external IDs

            await StoreExternalIdsAsync(stub.Id, externalIds, ct);
            await _context.SaveChangesAsync(ct);

            return await ResolveEpisodeIfRequestedAsync(stub, request, ct);
        }

        /// <summary>
        /// Once the SHOW item is resolved/created (Title/Year/ExternalIds always identify
        /// the show, never the episode), steps one level further down into the actual
        /// episode when the request carries Season/Episode -- creating the season/episode
        /// items if they don't exist yet. Without this, every scrobble for a show landed
        /// on the show item itself and Chronicle had no way to know or display which
        /// episode was actually watched (see ScrobbleRequest.Season's own doc).
        /// </summary>
        private async Task<MediaItem> ResolveEpisodeIfRequestedAsync(
            MediaItem show, ScrobbleRequest request, CancellationToken ct) =>
            request.Season.HasValue && request.Episode.HasValue
                ? await MediaItemMatcher.FindOrCreateEpisodeAsync(
                    _context, show, request.Season.Value, request.Episode.Value, request.EpisodeTitle, ct)
                : show;

        /// <summary>
        /// The "find" half of FindOrCreateMediaItemAsync, split out so
        /// GetResumeStateAsync can look an item up WITHOUT ever creating a stub --
        /// checking "is there a resume position for this?" must never itself create a
        /// media item for something Chronicle has never actually seen. Same external-ID-
        /// then-type-scoped-title/year matching either caller uses; returns null on no
        /// match instead of falling through to stub creation.
        /// </summary>
        private async Task<MediaItem?> TryFindMediaItemAsync(
            string? title, int? year, string? mediaType,
            IReadOnlyDictionary<string, string> externalIds, CancellationToken ct)
        {
            foreach (var (source, extId) in externalIds)
            {
                if (await MediaItemMatcher.FindByIdOfSameKindAsync(_context, source, extId, mediaType, ct) is { } match)
                    return match;
            }

            if (string.IsNullOrWhiteSpace(title))
                return null;

            // Only attempts a title+year match when a media type can be confidently
            // resolved -- an omitted/unrecognized MediaType returns null rather than
            // matching unscoped (which would risk the exact cross-type collision this
            // scoping exists to prevent; see MediaItemMatcher docs).
            var matchTypeId = await MediaItemMatcher.TryResolveMediaTypeIdForMatchAsync(_context, mediaType, ct);
            if (!matchTypeId.HasValue)
                return null;

            return await MediaItemMatcher.FindByTitleYearAsync(_context, title, year, matchTypeId.Value, ct);
        }

        /// <summary>
        /// The cross-device "resume where I left off" lookup: resolves the item the same
        /// way a scrobble would (external ID, then type-scoped title/year -- never
        /// creates a stub, see TryFindMediaItemAsync), then returns its stored resume
        /// position if it has one. Null covers both "never seen this item" and "seen it,
        /// nothing to resume" identically -- a client checking whether to seek on
        /// playback start only ever needs to know "is there a position to resume from",
        /// not why not.
        /// </summary>
        public async Task<ResumeState?> GetResumeStateAsync(int userId, ResumeLookupRequest request, CancellationToken ct = default)
        {
            int mediaItemId;
            if (request.MediaItemId.HasValue)
            {
                // No need to fetch the MediaItem itself just to confirm it exists --
                // UserLibrary.MediaItemId is a real FK, so a row can only exist for a
                // media item that does; a nonexistent id falls through to the same
                // "entry == null -> null" result the MediaItems lookup would have given.
                mediaItemId = request.MediaItemId.Value;
            }
            else
            {
                var mediaItem = await TryFindMediaItemAsync(
                    request.Title, request.Year, request.MediaType, request.ExternalIds ?? new Dictionary<string, string>(), ct);
                if (mediaItem == null)
                    return null;

                // Same show->episode step FindOrCreateMediaItemAsync takes for a scrobble --
                // needed so a resume check lands on the same item id a scrobble for the same
                // episode would (the show's own UserLibrary row won't carry the episode's
                // resume position once scrobbles start resolving onto the episode instead of
                // the show). Read-only: an episode that doesn't exist yet just means nothing
                // to resume, not a reason to create one.
                if (request.Season.HasValue && request.Episode.HasValue)
                {
                    var episode = await MediaItemMatcher.FindEpisodeAsync(
                        _context, mediaItem.Id, request.Season.Value, request.Episode.Value, ct);
                    if (episode == null)
                        return null;
                    mediaItem = episode;
                }

                mediaItemId = mediaItem.Id;
            }

            var entry = await _context.UserLibraries.AsNoTracking()
                .FirstOrDefaultAsync(l => l.UserId == userId && l.MediaItemId == mediaItemId, ct);
            if (entry?.ResumePositionPercent is not double percent)
                return null;

            return new ResumeState(mediaItemId, percent, entry.ResumeUpdatedAt);
        }

        /// <summary>
        /// Sets (1-10) or removes (0) the caller's UserRating for an item, resolving it the same way
        /// GetResumeStateAsync does (MediaItemId when known, else external-id/title/year
        /// match -- never a stub creation, since a rating is expected to arrive after the
        /// item was already scrobbled at least once). Creates the UserLibrary row if one
        /// doesn't exist yet (e.g. a rating submitted for an item scrobbled by a different
        /// device that never itself created a library entry here) so the rating has
        /// somewhere to live, same as UpsertLibraryStateAsync does for scrobbles.
        /// </summary>
        public async Task<RateResult> RateAsync(int userId, RateRequest request, CancellationToken ct = default)
        {
            if (request.Rating is < 0 or > 10)
                throw new ArgumentException("Rating must be between 1 and 10, or 0 to remove it.");

            int mediaItemId;
            if (request.MediaItemId.HasValue)
            {
                mediaItemId = request.MediaItemId.Value;
                var exists = await _context.MediaItems.AnyAsync(m => m.Id == mediaItemId, ct);
                if (!exists)
                    throw new MediaNotFoundException(mediaItemId);
            }
            else
            {
                var item = await TryFindMediaItemAsync(
                    request.Title, request.Year, request.MediaType,
                    request.ExternalIds ?? new Dictionary<string, string>(), ct);
                if (item is null)
                    throw new MediaNotFoundException(request.Title ?? "(untitled)");
                mediaItemId = item.Id;
            }

            var entry = await _context.UserLibraries
                .FirstOrDefaultAsync(l => l.UserId == userId && l.MediaItemId == mediaItemId, ct);

            // Removing a rating from an item the caller has no entry for: nothing to remove, and no entry to make for it.
            if (entry is null && request.Rating == 0)
                return new RateResult(mediaItemId, 0);

            if (entry is null)
            {
                entry = new UserLibrary
                {
                    UserId      = userId,
                    MediaItemId = mediaItemId,
                    // A rating implies the item was watched -- there's no scrobble history
                    // for it under this user yet (that's the only way this branch is
                    // reached), so mark it Completed rather than leaving it Unwatched with
                    // a rating attached, which the library view would show inconsistently.
                    Status      = LibraryStatus.Completed,
                    AddedAt     = DateTime.UtcNow,
                    UpdatedAt   = DateTime.UtcNow,
                    StartedAt   = DateTime.UtcNow,
                    CompletedAt = DateTime.UtcNow,
                };
                _context.UserLibraries.Add(entry);
            }

            // Stamped so a later Trakt/Simkl sync's own "most recent wins" guard
            // (SyncOrchestrationService.UpsertRatingAsync) correctly treats a rating set
            // live, right now, as newer than a provider rating from before it -- previously
            // left null here, which meant a stale provider re-sync could silently overwrite
            // a fresh live rating (a missing stored timestamp always loses in that guard).
            entry.UserRating          = request.Rating == 0 ? null : request.Rating;   // 0 = remove, as Kodi says it
            entry.UserRatingUpdatedAt = DateTime.UtcNow;
            entry.UpdatedAt           = DateTime.UtcNow;
            await _context.SaveChangesAsync(ct);

            return new RateResult(mediaItemId, request.Rating);
        }

        /// <summary>
        /// Read-only counterpart to RateAsync -- same resolution (MediaItemId when known,
        /// else external-id/title/year match, never a stub), just returns the current
        /// UserRating instead of setting one. Returns null only when the item itself can't
        /// be resolved; a resolved item the caller has never rated returns a CurrentRating
        /// with Rating == null, so callers can tell "no such item" apart from "no rating yet".
        /// </summary>
        public async Task<CurrentRating?> GetCurrentRatingAsync(int userId, RatingLookupRequest request, CancellationToken ct = default)
        {
            int mediaItemId;
            if (request.MediaItemId.HasValue)
            {
                mediaItemId = request.MediaItemId.Value;
            }
            else
            {
                var item = await TryFindMediaItemAsync(
                    request.Title, request.Year, request.MediaType,
                    request.ExternalIds ?? new Dictionary<string, string>(), ct);
                if (item is null)
                    return null;
                mediaItemId = item.Id;
            }

            var entry = await _context.UserLibraries.AsNoTracking()
                .FirstOrDefaultAsync(l => l.UserId == userId && l.MediaItemId == mediaItemId, ct);

            return new CurrentRating(mediaItemId, entry?.UserRating);
        }

        /// <summary>
        /// The scrobble protocol has no explicit "playback started/stopped" signal — every
        /// call is just a periodic percent-progress ping (see InteractionEvent's fields; there
        /// is no EventType/IsPlaying anywhere in this model). "Actively playing right now" is
        /// therefore inferred purely from recency: a session counts as live if its most recent
        /// event for a given device is within ActiveSessionWindow. This isn't an arbitrary
        /// guess — every real scrobbler client (Kodi, Audiobookshelf) defaults to a 30-second
        /// poll interval while playing, and the Kodi client specifically stops sending updates
        /// entirely while paused (onPlayBackPaused) — so the event stream itself already goes
        /// quiet within moments of a pause/stop, and a window a few multiples of that default
        /// interval is the correct margin against jitter/a slower-than-default configured
        /// interval, not a magic number.
        /// </summary>
        private static TimeSpan ActiveSessionWindow => Tunables.Seconds(Tunables.ActiveSessionSeconds);

        public async Task<IReadOnlyList<ActiveSession>> GetActiveSessionsAsync(int userId, CancellationToken ct = default)
        {
            var cutoff = DateTime.UtcNow - ActiveSessionWindow;

            // Small result set by construction (a handful of devices, each with at most a
            // couple of events inside a 90-second window at a 30-second default poll rate) —
            // safe to reduce to "latest per device" in memory rather than push a group-by-then-
            // first-per-group query through the EF/SQLite translator.
            var recentEvents = await _context.InteractionEvents
                .Where(e => e.UserId == userId && e.Timestamp >= cutoff)
                .Include(e => e.MediaItem)
                .OrderByDescending(e => e.Timestamp)
                .ToListAsync(ct);

            // Per-user report (2026-08-29): "when I get close to the end of the episode,
            // the banner disappears. it needs to stay up until the video has been turned
            // off." This used to also filter out MarkedAsWatched events, on the assumption
            // that crossing the watched threshold (80% by default) meant playback was
            // done -- wrong: Kodi keeps playing (and scrobbling) well past that threshold,
            // all the way to the actual end of the episode/credits. Recency alone (the
            // ActiveSessionWindow cutoff above) is the correct signal for "still actually
            // playing" -- MarkedAsWatched is a separate, library-status concern that
            // shouldn't hide a session that's still live.
            // Reported 2026-10-30: a Vision playback showed as "Now playing on Simkl". A sync
            // import records each watch as an event whose DeviceName is the import provider's
            // name and whose timestamp is recent, so it looked exactly like live playback. Those
            // are history the service reported, not something playing on a device right now.
            var importSources = (_plugins?.GetImportProviders() ?? [])
                .Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var latestPerDevice = recentEvents
                .Where(e => e.MediaItem != null)
                .Where(e => e.DeviceName is null || !importSources.Contains(e.DeviceName))
                // Reported 2026-11-07: the Scraper's reconcile pass records what Kodi already played (a watched event, or a resume
                // position) under its own device name; that is history, and left in, a film that ended minutes ago stayed "playing".
                .Where(e => e.DeviceName is null || !e.DeviceName.Contains(ReconciliationDeviceName, StringComparison.OrdinalIgnoreCase))
                .GroupBy(e => e.DeviceName ?? "Unknown Device")
                .Select(g => g.First()) // already ordered desc by Timestamp above
                // A device that said it stopped (and has not played since) is not playing, whatever its last event's age.
                .Where(e => !PlaybackStops.IsStoppedSince(userId, e.DeviceName ?? "Unknown Device", e.CreatedAt))
                .ToList();

            // Per-user request (2026-08-28): show the caller's OWN rating for whatever's
            // playing right on the Now Playing banner, not just on the media detail page.
            // Batched (not per-session) since latestPerDevice is already small by
            // construction (a handful of devices at most) -- one extra round trip for
            // the whole banner, not one per device.
            var activeItemIds = latestPerDevice.Select(e => e.MediaItemId).Distinct().ToList();
            var ratingsByItem = await _context.UserLibraries
                .Where(l => l.UserId == userId && activeItemIds.Contains(l.MediaItemId))
                .Select(l => new { l.MediaItemId, l.UserRating })
                .ToDictionaryAsync(l => l.MediaItemId, l => l.UserRating, ct);

            // Season/episode numbers + poster roll-up for the Now Playing banner, per-user
            // request (2026-08-29): the banner should show "S03E04" alongside the episode's
            // own name, and when the episode itself has no poster (common -- episode stills
            // are the last thing to get scraped), fall back to the season's poster, then the
            // show's, rather than showing a blank/generic image for something that clearly
            // has real artwork available one or two levels up.
            var seasonIds = latestPerDevice
                .Where(e => e.MediaItem!.HierarchyLevel == 2 && e.MediaItem.ParentId.HasValue)
                .Select(e => e.MediaItem!.ParentId!.Value)
                .Distinct().ToList();
            var seasonsById = await _context.MediaItems
                .Where(m => seasonIds.Contains(m.Id))
                .Select(m => new { m.Id, m.Number, m.ParentId, m.PosterUrl })
                .ToDictionaryAsync(m => m.Id, ct);
            var showIds = seasonsById.Values
                .Where(s => s.ParentId.HasValue)
                .Select(s => s.ParentId!.Value)
                .Distinct().ToList();
            var showsById = await _context.MediaItems
                .Where(m => showIds.Contains(m.Id))
                .Select(m => new { m.Id, m.PosterUrl })
                .ToDictionaryAsync(m => m.Id, ct);

            // A track has no artwork of its own: the card shows its album's, then its artist's.
            var trackIds = latestPerDevice.Where(e => e.MediaItem!.HierarchyLevel == 2 && e.MediaItem.ParentId.HasValue
                    && SamePlayGuard.IsTrackType(MediaTypeRegistry.FindById(e.MediaItem.MediaTypeId)?.Name))
                .Select(e => e.MediaItemId).ToHashSet();
            var albumIds = latestPerDevice.Where(e => trackIds.Contains(e.MediaItemId)).Select(e => e.MediaItem!.ParentId!.Value).Distinct().ToList();
            var albumsById = await _context.MediaItems.Where(m => albumIds.Contains(m.Id))
                .Select(m => new { m.Id, m.ParentId, m.PosterUrl }).ToDictionaryAsync(m => m.Id, ct);
            var artistIds = albumsById.Values.Where(a => a.ParentId.HasValue).Select(a => a.ParentId!.Value).Distinct().ToList();
            var artistsById = await _context.MediaItems.Where(m => artistIds.Contains(m.Id))
                .Select(m => new { m.Id, m.PosterUrl }).ToDictionaryAsync(m => m.Id, ct);

            return latestPerDevice.Select(e =>
            {
                var runtimeMinutes = e.MediaItem!.RuntimeMinutes;
                var progress = e.ProgressPercent ?? 0;
                int? elapsedMinutes = runtimeMinutes is int rt
                    ? (int)Math.Round(rt * progress / 100.0)
                    : null;

                int? season = null, episode = null;
                var posterUrl = e.MediaItem.PosterUrl;
                if (posterUrl is null && trackIds.Contains(e.MediaItemId)
                    && albumsById.TryGetValue(e.MediaItem.ParentId!.Value, out var albumRow))
                {
                    posterUrl = albumRow.PosterUrl;
                    if (posterUrl is null && albumRow.ParentId.HasValue && artistsById.TryGetValue(albumRow.ParentId.Value, out var artistRow))
                        posterUrl = artistRow.PosterUrl;
                }
                if (e.MediaItem.HierarchyLevel == 2 && e.MediaItem.ParentId.HasValue
                    && seasonsById.TryGetValue(e.MediaItem.ParentId.Value, out var seasonRow))
                {
                    episode = e.MediaItem.Number;
                    season  = seasonRow.Number;

                    posterUrl ??= seasonRow.PosterUrl;
                    if (posterUrl is null && seasonRow.ParentId.HasValue
                        && showsById.TryGetValue(seasonRow.ParentId.Value, out var showRow))
                        posterUrl = showRow.PosterUrl;
                }

                return new ActiveSession(
                    e.MediaItemId,
                    e.MediaItem.Name,
                    posterUrl,
                    progress,
                    elapsedMinutes,
                    runtimeMinutes,
                    e.DeviceName,
                    e.Timestamp,
                    ratingsByItem.GetValueOrDefault(e.MediaItemId),
                    season,
                    episode);
            }).ToList();
        }

        private async Task StoreExternalIdsAsync(
            int mediaItemId, IReadOnlyDictionary<string, string> ids, CancellationToken ct)
        {
            foreach (var (source, extId) in ids)
            {
                var normalizedSource = source.ToLowerInvariant();
                var exists = await _context.MediaExternalIds.AnyAsync(
                    x => x.MediaItemId == mediaItemId && x.Source == normalizedSource, ct);
                if (!exists)
                    _context.MediaExternalIds.Add(new MediaExternalId
                    {
                        MediaItemId = mediaItemId,
                        Source      = normalizedSource,
                        ExternalId  = extId,
                    });
            }
        }

        // A continuous playback session sends a fresh scrobble progress-tick roughly every
        // 30s (Chronicle_Scrobbler's own poll interval) -- a gap bigger than this starts a
        // new "watch session" for history-display purposes. Long enough to survive a pause
        // or a quick interruption, short enough that a genuinely separate rewatch days (or
        // even hours) later still gets counted as its own session.
        private static double HistorySessionGapSeconds => Tunables.Value(Tunables.HistorySessionGapSeconds);

        // Bounded recent-event window scanned before session-collapsing -- see
        // GetHistoryAsync's own doc comment for why this isn't the user's entire history.
        private const int HistoryScanWindow = 2000;

        /// <summary>
        /// Per-user confirmed report (2026-08-29): a single ~20-minute episode showed as
        /// a dozen near-duplicate history rows (36%, 34%, 32%, 30%, 27%, 25%, 11%, ...) --
        /// one per raw progress-tick interaction_event -- instead of the one entry a
        /// "history" view should show for one sitting. interaction_events itself stays a
        /// fine-grained log on purpose (the dashboard's own activity chart plots every
        /// individual scrobble), so the collapsing happens here, not at write time:
        /// consecutive same-item events are grouped into sessions (a gap over
        /// HistorySessionGapSeconds starts a new one), and only each session's LATEST
        /// event -- highest progress, most representative timestamp -- is returned.
        ///
        /// Scans a bounded recent window (HistoryScanWindow raw events) rather than this
        /// user's entire history before collapsing: loading literally every event a user
        /// has ever generated, on every page load, doesn't scale as that count only ever
        /// grows (23,579 rows for one user after a few weeks, confirmed directly). The
        /// tradeoff is that pagination far enough back can undercount how many session
        /// rows actually exist that deep in history -- acceptable since the common case
        /// (viewing recent history) is exactly right, and nothing here discards a single
        /// raw interaction_event, only which ones GetHistoryAsync itself surfaces.
        /// </summary>
        public async Task<IEnumerable<InteractionEvent>> GetHistoryAsync(
            int userId, int page = 1, int perPage = 20, int? mediaItemId = null)
        {
            if (page < 1) page = 1;
            if (perPage < 1) perPage = 20;

            var query = _context.InteractionEvents
                .Include(e => e.MediaItem)
                    .ThenInclude(m => m!.MediaType)
                .Where(e => e.UserId == userId);

            if (mediaItemId.HasValue)
                query = query.Where(e => e.MediaItemId == mediaItemId.Value);

            var raw = await query
                .OrderByDescending(e => e.Timestamp)
                .Take(HistoryScanWindow)
                .ToListAsync();

            var sessions = new List<InteractionEvent>();
            foreach (var group in raw.GroupBy(e => e.MediaItemId))
            {
                InteractionEvent? sessionLatest = null;
                DateTime lastTimestamp = default;
                foreach (var evt in group.OrderByDescending(e => e.Timestamp))
                {
                    if (sessionLatest is null ||
                        (lastTimestamp - evt.Timestamp).TotalSeconds > HistorySessionGapSeconds)
                    {
                        if (sessionLatest is not null)
                            sessions.Add(sessionLatest);
                        sessionLatest = evt;
                    }
                    lastTimestamp = evt.Timestamp;
                }
                if (sessionLatest is not null)
                    sessions.Add(sessionLatest);
            }

            return sessions
                .OrderByDescending(e => e.Timestamp)
                .Skip((page - 1) * perPage)
                .Take(perPage)
                .ToList();
        }

        public async Task<(DateTime? LastWatchedAt, int WatchedCount)> GetWatchSummaryAsync(
            int userId, int mediaItemId, CancellationToken ct = default)
        {
            var watched = _context.InteractionEvents
                .Where(e => e.UserId == userId && e.MediaItemId == mediaItemId && e.MarkedAsWatched);

            var count = await watched.CountAsync(ct);
            if (count == 0)
                return (null, 0);

            var lastWatchedAt = await watched.MaxAsync(e => e.Timestamp, ct);
            return (lastWatchedAt, count);
        }

        /// <summary>
        /// Runs on every scrobble, not just watched-threshold crossings -- unlike the
        /// old UpdateLibraryStatusAsync this replaces, resume position needs to be
        /// current after every progress update, and an item the user only ever gets
        /// partway through should still show as "Watching", not stay absent from their
        /// library entirely until (if ever) they finish it. Returns the tracked entry so
        /// callers can detach it and retry precisely on a unique-constraint conflict
        /// without discarding unrelated pending changes (see ScrobbleAsync).
        /// </summary>
        private async Task<UserLibrary> UpsertLibraryStateAsync(
            int userId, int mediaItemId, double? progressPercent, bool markedAsWatched,
            DateTime timestamp, CancellationToken ct, bool poisoned = false)
        {
            var entry = await _context.UserLibraries
                .FirstOrDefaultAsync(l => l.UserId == userId && l.MediaItemId == mediaItemId, ct);

            if (entry == null)
            {
                entry = new UserLibrary
                {
                    UserId      = userId,
                    MediaItemId = mediaItemId,
                    // A poisoned event (see ScrobbleAsync's own doc) proves nothing about this
                    // item -- not even the baseline "something happened" inference an ordinary
                    // first-ever scrobble gets, since the claimed timestamp itself is fabricated.
                    Status      = poisoned ? LibraryStatus.Unwatched : markedAsWatched ? LibraryStatus.Completed : LibraryStatus.Watching,
                    AddedAt     = DateTime.UtcNow,
                    UpdatedAt   = DateTime.UtcNow,
                    StartedAt   = poisoned ? null : DateTime.UtcNow,
                    CompletedAt = markedAsWatched ? timestamp : null, // markedAsWatched is already forced false whenever poisoned
                };
                _context.UserLibraries.Add(entry);
            }
            else if (!poisoned)
            {
                // A scrobble crossing the watched threshold is a strong, unambiguous signal
                // regardless of whatever status the entry was already in (including a stale
                // "Watching" left behind by a version of this method that never made this
                // transition at all -- confirmed live 2026-08-24: entries scrobbled past
                // WatchedThreshold stayed "Unwatched" forever, since only the PlanToWatch->
                // Watching transition below existed and nothing ever set Completed).
                if (markedAsWatched)
                {
                    entry.Status      = LibraryStatus.Completed;
                    entry.CompletedAt = timestamp;
                    entry.StartedAt ??= DateTime.UtcNow;
                }
                else if (entry.Status is LibraryStatus.PlanToWatch or LibraryStatus.Unwatched)
                {
                    entry.Status    = LibraryStatus.Watching;
                    entry.StartedAt ??= DateTime.UtcNow;
                }

                // Refreshed on every real progress update, not just a status transition --
                // an actively-watched item should always read as recently active (Continue
                // Watching sorts on this), not go stale the moment its first scrobble lands.
                entry.UpdatedAt = DateTime.UtcNow;
            }
            // poisoned && entry != null: falls through untouched -- an existing row's status,
            // dates, and UpdatedAt must all stay exactly as they were.

            if (poisoned)
                return entry; // progressPercent is always null for a poisoned call, so every
                               // block below would no-op anyway -- returning early makes that
                               // guarantee explicit rather than incidental.

            // Snapshot BEFORE either field below gets mutated -- LastKnownProgressPercent's own
            // ordering guard (further down) needs to compare against whichever of the two
            // fields held the most recent progress information as of THIS call's start, not
            // just its own column. LastKnownProgressAt is a brand-new column (2026-09-09): every
            // pre-existing row has it null even though ResumeUpdatedAt may already reflect a
            // genuinely newer progress event, and without this an out-of-order/replayed scrobble
            // could still slip into LastKnownProgressPercent as if it were fresh, disagreeing
            // with a newer ResumePositionPercent recorded moments earlier for the same item.
            var priorResumeUpdatedAt = entry.ResumeUpdatedAt;
            var priorMostRecentProgressAt = ProgressTimestampHelper.Latest(priorResumeUpdatedAt, entry.LastKnownProgressAt);

            // Cleared once watched -- an item you just finished has nothing left to
            // "resume", and leaving a stale percent behind would make a later rewatch
            // start with a bogus seek-ahead on whatever device picks it up next.
            if (markedAsWatched)
            {
                // Only a finish at least as recent as the stored position clears it. A late or replayed
                // finish older than a position recorded since (a rewatch in progress on another device)
                // must not erase it: every device syncs whichever status is most recent.
                if (priorResumeUpdatedAt is not DateTime storedAt || timestamp >= storedAt)
                {
                    entry.ResumePositionPercent = null;
                    entry.ResumeUpdatedAt       = null;
                }
            }
            // A resume position is only ever overwritten by a scrobble at least as recent
            // as the one that set it -- otherwise a delayed/out-of-order scrobble (an
            // offline queue replay, a backfill import) with an older explicit Timestamp
            // could clobber a genuinely newer position with stale data.
            else if (progressPercent.HasValue
                     && (priorResumeUpdatedAt is not DateTime existing || timestamp >= existing))
            {
                entry.ResumePositionPercent = progressPercent.Value;
                entry.ResumeUpdatedAt       = timestamp;
            }

            // Unlike ResumePositionPercent above, this is NEVER cleared on completion -- see
            // LastKnownProgressPercent's own doc. Same out-of-order protection, but compared
            // against priorMostRecentProgressAt (see its own doc above), not just this field's
            // own (possibly-never-yet-populated) timestamp.
            if (progressPercent.HasValue
                && (priorMostRecentProgressAt is not DateTime existingKnown || timestamp >= existingKnown))
            {
                entry.LastKnownProgressPercent = progressPercent.Value;
                entry.LastKnownProgressAt      = timestamp;
            }

            return entry;
        }

        private static bool IsUniqueConstraintViolation(DbUpdateException ex, string table) =>
            ex.InnerException?.Message.Contains("UNIQUE constraint failed",
                StringComparison.OrdinalIgnoreCase) == true
            && ex.InnerException.Message.Contains(table, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// True when some OTHER item, under a DIFFERENT root show/movie than
        /// <paramref name="mediaItemId"/>'s own, already has a MarkedAsWatched event for this
        /// same user at this exact same timestamp. See the "Confirmed live" comment at this
        /// method's call site for what this catches and why it's a reliable signal. Only
        /// checks against events already recorded, so within one batch of many poisoned
        /// scrobbles arriving close together, the very first to be processed (before any
        /// sibling from a different show has landed yet) can still slip through -- acceptable:
        /// this is defense-in-depth against future corruption, not the only safeguard, and
        /// catching all-but-possibly-one of a multi-item batch is still a large improvement.
        /// </summary>
        private async Task<bool> IsCrossShowPoisonedTimestampAsync(
            int userId, int mediaItemId, DateTime timestamp, CancellationToken ct)
        {
            var otherItemIds = await _context.InteractionEvents
                .Where(e => e.UserId == userId && e.MarkedAsWatched
                         && e.Timestamp == timestamp && e.MediaItemId != mediaItemId)
                .Select(e => e.MediaItemId)
                .Distinct()
                .ToListAsync(ct);
            if (otherItemIds.Count == 0) return false;

            var thisRootId = await GetRootMediaItemIdAsync(mediaItemId, ct);
            foreach (var otherId in otherItemIds)
                if (await GetRootMediaItemIdAsync(otherId, ct) != thisRootId)
                    return true;
            return false;
        }

        /// <summary>
        /// Walks ParentId to the root (a show/collection/artist, or the item itself when it's
        /// already flat) -- same bounded-with-visited-guard shape as
        /// MediaController.BuildAncestorsAsync, so a corrupt/cyclical ParentId chain can never
        /// hang this on a hot scrobble-write path.
        /// </summary>
        private async Task<int> GetRootMediaItemIdAsync(int mediaItemId, CancellationToken ct)
        {
            var currentId = mediaItemId;
            var visited = new HashSet<int>();
            var guard = 0;
            while (visited.Add(currentId) && guard++ < 10)
            {
                var parentId = await _context.MediaItems
                    .Where(m => m.Id == currentId)
                    .Select(m => m.ParentId)
                    .FirstOrDefaultAsync(ct);
                if (parentId is null) break;
                currentId = parentId.Value;
            }
            return currentId;
        }

        /// <summary>
        /// DeviceName Chronicle_Scraper's periodic Kodi reconciliation pass sends on every
        /// push_resume/push_watched call -- see CleanupCrossShowCorruptionAsync's own doc for
        /// why events from this specific source get a broader poisoning check than everything
        /// else.
        /// </summary>
        public const string ReconciliationDeviceName = "Chronicle Scraper (reconciled from local Kodi playback)";

        public async Task<CrossShowCorruptionCleanupResult> CleanupCrossShowCorruptionAsync(bool dryRun, CancellationToken ct = default)
        {
            // Loads every event, not just MarkedAsWatched ones -- confirmed live 2026-09-22:
            // the reconciliation pass ALSO poisons sub-threshold progress-only pushes (e.g. 17
            // School Spirits episodes all claiming ProgressPercent=100 at one identical Kodi
            // lastplayed instant, none of them individually crossing the watched threshold
            // after the live guard downgraded them). See the per-group check below for how a
            // MarkedAsWatched=false group still qualifies as poisoned.
            var allEvents = await _context.InteractionEvents
                .Select(e => new { e.Id, e.UserId, e.MediaItemId, e.Timestamp, e.MarkedAsWatched, e.DeviceName })
                .ToListAsync(ct);

            // Root id cache shared across the whole pass -- an item referenced by many
            // events/groups only ever has its ParentId chain walked once.
            var rootCache = new Dictionary<int, int>();
            async Task<int> RootOfAsync(int mediaItemId)
            {
                if (rootCache.TryGetValue(mediaItemId, out var cached)) return cached;
                var root = await GetRootMediaItemIdAsync(mediaItemId, ct);
                rootCache[mediaItemId] = root;
                return root;
            }

            var poisonedEventIds = new HashSet<int>();
            var affectedItems = new HashSet<(int UserId, int MediaItemId)>();

            foreach (var group in allEvents.GroupBy(e => (e.UserId, e.Timestamp)))
            {
                var distinctItemIds = group.Select(e => e.MediaItemId).Distinct().ToList();
                if (distinctItemIds.Count < 2) continue;

                var roots = new HashSet<int>();
                foreach (var itemId in distinctItemIds)
                    roots.Add(await RootOfAsync(itemId));
                if (roots.Count < 2) continue; // same show legitimately sharing a timestamp -- not poisoned

                // A cross-root collision is trustworthy proof of fabrication when EITHER at
                // least one event in the group claims MarkedAsWatched=true (the original,
                // narrower signal -- no single real action marks two different shows watched
                // at once), OR every event in the group came from the reconciliation device.
                // The latter is safe to treat just as strictly even below the watched
                // threshold: that source is a periodic BATCH import of Kodi's own local
                // lastplayed/playcount state, never live per-second playback, so a shared
                // to-the-second timestamp across different shows is impossible there too --
                // unlike two real devices genuinely watching different shows at once, which
                // is exactly the case the watched-only rule exists to avoid falsely catching
                // for ordinary live scrobbles.
                var hasWatchedSibling = group.Any(e => e.MarkedAsWatched);
                var allFromReconciliation = group.All(e =>
                    e.DeviceName != null && e.DeviceName.Contains(ReconciliationDeviceName));
                if (!hasWatchedSibling && !allFromReconciliation) continue;

                foreach (var e in group)
                {
                    poisonedEventIds.Add(e.Id);
                    affectedItems.Add((e.UserId, e.MediaItemId));
                }
            }

            if (dryRun || poisonedEventIds.Count == 0)
            {
                return new CrossShowCorruptionCleanupResult(
                    DryRun: dryRun,
                    PoisonedEventCount: poisonedEventIds.Count,
                    AffectedUserCount: affectedItems.Select(a => a.UserId).Distinct().Count(),
                    AffectedMediaItemCount: affectedItems.Count);
            }

            var poisonedRows = await _context.InteractionEvents
                .Where(e => poisonedEventIds.Contains(e.Id))
                .ToListAsync(ct);
            _context.InteractionEvents.RemoveRange(poisonedRows);
            await _context.SaveChangesAsync(ct);

            // Rebuild each affected item's UserLibrary row from scratch, by replaying its own
            // surviving event history (in order) through the exact same upsert logic a live
            // scrobble uses -- the result is identical to what it would be had the poisoned
            // events never landed, rather than a guess at what "should" be there.
            foreach (var (userId, mediaItemId) in affectedItems)
                await RebuildUserLibraryFromHistoryAsync(userId, mediaItemId, ct);

            return new CrossShowCorruptionCleanupResult(
                DryRun: false,
                PoisonedEventCount: poisonedEventIds.Count,
                AffectedUserCount: affectedItems.Select(a => a.UserId).Distinct().Count(),
                AffectedMediaItemCount: affectedItems.Count);
        }

        /// <summary>
        /// Repairs any (UserId, MediaItemId) pair that has interaction_events but no
        /// UserLibrary row at all -- an invariant UpsertLibraryStateAsync normally guarantees
        /// (every scrobble upserts one), so a pair violating it only ever means a previous
        /// admin repair pass was interrupted (see git history, 2026-09-22) before it could
        /// rebuild that pair's row. Safe to call any time; a library with no such orphans
        /// affects nothing.
        /// </summary>
        public async Task<int> RepairOrphanedUserLibrariesAsync(CancellationToken ct = default)
        {
            var orphaned = await _context.InteractionEvents
                .Where(e => !_context.UserLibraries.Any(l => l.UserId == e.UserId && l.MediaItemId == e.MediaItemId))
                .Select(e => new { e.UserId, e.MediaItemId })
                .Distinct()
                .ToListAsync(ct);

            foreach (var pair in orphaned)
                await RebuildUserLibraryFromHistoryAsync(pair.UserId, pair.MediaItemId, ct);

            return orphaned.Count;
        }

        /// <summary>
        /// Rebuilds a single (userId, mediaItemId)'s UserLibrary row from scratch, by deleting
        /// whatever row is there now and replaying every one of that pair's InteractionEvents
        /// (in timestamp order) through the same UpsertLibraryStateAsync logic a live scrobble
        /// uses. Saves after every single step (the removal, and each replayed event) --
        /// UpsertLibraryStateAsync looks up the current row by querying the database, not the
        /// change tracker, so an unsaved change from the immediately-prior step would
        /// otherwise be invisible to it and get re-created as a duplicate (root cause of the
        /// UNIQUE constraint failure hit live 2026-09-22 when this saved only once per pair
        /// instead of once per step).
        /// </summary>
        private async Task RebuildUserLibraryFromHistoryAsync(int userId, int mediaItemId, CancellationToken ct)
        {
            var existing = await _context.UserLibraries
                .FirstOrDefaultAsync(l => l.UserId == userId && l.MediaItemId == mediaItemId, ct);

            var resetAt = existing?.WatchClaimsCutoffAt;
            var (watchResetAt, unwatchedAt) = (existing?.WatchResetAt, existing?.UnwatchedAt);
            var remaining = (await _context.InteractionEvents
                .Where(e => e.UserId == userId && e.MediaItemId == mediaItemId)
                .OrderBy(e => e.Timestamp)
                .ToListAsync(ct))
                .Where(e => !WatchResetGuard.IsAtOrBeforeReset(e.Timestamp, e.DeviceName, resetAt))
                .ToList();

            if (remaining.Count == 0)
            {
                // Nothing genuine ever happened for this item -- reset in place rather than
                // remove library membership entirely, matching the manual precedent (School
                // Spirits/Spider-Noir cleanup, 2026-09-06).
                if (existing != null)
                {
                    existing.Status = LibraryStatus.Unwatched;
                    existing.StartedAt = null;
                    existing.CompletedAt = null;
                    existing.ResumePositionPercent = null;
                    existing.ResumeUpdatedAt = null;
                    existing.LastKnownProgressPercent = null;
                    existing.LastKnownProgressAt = null;
                    existing.UpdatedAt = DateTime.UtcNow;
                    await _context.SaveChangesAsync(ct);
                }
                return;
            }

            if (existing != null)
            {
                _context.UserLibraries.Remove(existing);
                await _context.SaveChangesAsync(ct);
            }

            foreach (var e in remaining)
            {
                await UpsertLibraryStateAsync(userId, mediaItemId, e.ProgressPercent, e.MarkedAsWatched, e.Timestamp, ct);
                await _context.SaveChangesAsync(ct);
            }

            // The row was rebuilt from scratch above -- carry the reset and unwatch stamps over or the
            // next echo from before them would be accepted again.
            if (resetAt.HasValue)
            {
                var rebuilt = await _context.UserLibraries
                    .FirstOrDefaultAsync(l => l.UserId == userId && l.MediaItemId == mediaItemId, ct);
                if (rebuilt != null)
                {
                    rebuilt.WatchResetAt = watchResetAt;
                    rebuilt.UnwatchedAt = unwatchedAt;
                    await _context.SaveChangesAsync(ct);
                }
            }
        }
    }
}
