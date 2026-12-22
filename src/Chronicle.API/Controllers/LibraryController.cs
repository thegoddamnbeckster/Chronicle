using System.Security.Claims;
using System.Text.Json;
using Chronicle.API.DTOs;
using Chronicle.API.Helpers;
using Chronicle.Core.Exceptions;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Chronicle.API.Controllers
{
    [ApiController]
    [Route("api/v1/library")]
    [Authorize]
    public class LibraryController : ControllerBase
    {
        private readonly ILibraryService _libraryService;
        private readonly ChronicleDbContext _context;
        private readonly IUserService _userService;
        private readonly IMovieCollectionService _movieCollectionService;

        // Matches auto-generated placeholder episode names like "S01E01" or "S01E339" --
        // scanners/sync fall back to these when no real per-episode title is known.
        private static readonly System.Text.RegularExpressions.Regex GenericEpisodeCodeRegex =
            new(@"^S\d{1,3}E\d{1,4}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase
                | System.Text.RegularExpressions.RegexOptions.Compiled);

        private readonly Chronicle.Services.Live.LibraryChangeFeed _changeFeed;
        private readonly ILogger<LibraryController> _log;

        public LibraryController(ILibraryService libraryService, ChronicleDbContext context, IUserService userService,
            IMovieCollectionService movieCollectionService, Chronicle.Services.Live.LibraryChangeFeed changeFeed,
            ILogger<LibraryController> log)
        {
            _changeFeed = changeFeed;
            _log = log;
            _libraryService = libraryService;
            _context = context;
            _userService = userService;
            _movieCollectionService = movieCollectionService;
        }

        [HttpPost]
        public async Task<IActionResult> Add([FromBody] AddToLibraryRequestDto request, CancellationToken ct)
        {
            var userId = GetUserId();
            if (!Enum.TryParse<LibraryStatus>(request.Status, out var status))
                return BadRequest(ApiResponse<LibraryEntryDto>.Fail("INVALID_STATUS", $"Unknown status '{request.Status}'."));

            try
            {
                var entry = await _libraryService.AddAsync(userId, new AddToLibraryRequest(request.MediaItemId, status), ct);
                var fallbackPoster = await GetFallbackPosterIfNeededAsync(entry.MediaItem, ct);
                return Ok(ApiResponse<LibraryEntryDto>.Ok(ToDto(entry, fallbackPosterUrl: fallbackPoster)));
            }
            catch (NotTrackableMediaException ex)
            {
                return BadRequest(ApiResponse<LibraryEntryDto>.Fail("NOT_TRACKABLE", ex.Message));
            }
        }

        /// <summary>
        /// Which media types have library items and how many each -- all the Library page needs
        /// to draw its section headers before it asks for any one section's first page.
        /// </summary>
        /// <summary>
        /// Ordered ids of one Library section (same filters and sort as the page itself) -- lets a detail page that was
        /// not opened from the list still offer Previous/Next among its neighbours.
        /// </summary>
        [HttpGet("section-ids")]
        public async Task<IActionResult> GetSectionIds(
            [FromQuery] int mediaTypeId,
            [FromQuery] string? status,
            [FromQuery] bool includeMoviesInCollections = false,
            [FromQuery] string? sortBy = null,
            [FromQuery] string? sortDir = null,
            [FromQuery] string? ignoreArticles = null,
            CancellationToken ct = default)
        {
            LibraryStatus? parsedStatus = null;
            if (!string.IsNullOrEmpty(status))
            {
                if (!Enum.TryParse<LibraryStatus>(status, out var st))
                    return BadRequest(ApiResponse<List<int>>.Fail("INVALID_STATUS", $"Unknown status '{status}'."));
                parsedStatus = st;
            }
            LibrarySort? sort = null;
            if (!string.IsNullOrEmpty(sortBy))
            {
                if (!Enum.TryParse<LibrarySortField>(sortBy, ignoreCase: true, out var field))
                    return BadRequest(ApiResponse<List<int>>.Fail("INVALID_SORT", $"Unknown sort '{sortBy}'."));
                var articles = string.IsNullOrWhiteSpace(ignoreArticles)
                    ? null
                    : ignoreArticles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                sort = new LibrarySort(field, string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase), articles);
            }

            var userId = GetUserId();
            var prefs = await _userService.GetPreferencesAsync(userId);
            var ids = await _libraryService.GetSectionItemIdsAsync(
                userId, parsedStatus, rootOnly: true, includeMoviesInCollections, prefs.CreateCollectionStubs ?? true,
                mediaTypeId, sort, ct);
            return Ok(ApiResponse<List<int>>.Ok(ids.ToList()));
        }

        [HttpGet("sections")]
        public async Task<IActionResult> GetSections(
            [FromQuery] string? status,
            [FromQuery] bool rootOnly = true,
            [FromQuery] bool includeMoviesInCollections = false,
            CancellationToken ct = default)
        {
            LibraryStatus? parsedStatus = null;
            if (!string.IsNullOrEmpty(status))
            {
                if (!Enum.TryParse<LibraryStatus>(status, out var s))
                    return BadRequest(ApiResponse<List<LibrarySection>>.Fail("INVALID_STATUS", $"Unknown status '{status}'."));
                parsedStatus = s;
            }

            var prefs = await _userService.GetPreferencesAsync(GetUserId());
            var sections = await _libraryService.GetSectionsAsync(
                GetUserId(), parsedStatus, rootOnly, includeMoviesInCollections, prefs.CreateCollectionStubs ?? true, ct);
            return Ok(ApiResponse<List<LibrarySection>>.Ok(sections.ToList()));
        }

        [HttpGet]
        public async Task<IActionResult> GetLibrary(
            [FromQuery] string? status,
            [FromQuery] int page = 1,
            [FromQuery] int perPage = 20,
            [FromQuery] bool rootOnly = false,
            [FromQuery] bool includeMoviesInCollections = false,
            [FromQuery] int? mediaTypeId = null,
            [FromQuery] string? sortBy = null,
            [FromQuery] string? sortDir = null,
            [FromQuery] string? ignoreArticles = null,
            CancellationToken ct = default)
        {
            var userId = GetUserId();
            LibraryStatus? parsedStatus = null;
            LibrarySort? sort = null;

            if (!string.IsNullOrEmpty(sortBy))
            {
                if (!Enum.TryParse<LibrarySortField>(sortBy, ignoreCase: true, out var field))
                    return BadRequest(ApiResponse<List<LibraryEntryDto>>.Fail("INVALID_SORT", $"Unknown sort '{sortBy}'."));
                var articles = string.IsNullOrWhiteSpace(ignoreArticles)
                    ? null
                    : ignoreArticles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                sort = new LibrarySort(field, string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase), articles);
            }

            if (!string.IsNullOrEmpty(status))
            {
                if (!Enum.TryParse<LibraryStatus>(status, out var s))
                    return BadRequest(ApiResponse<List<LibraryEntryDto>>.Fail("INVALID_STATUS", $"Unknown status '{status}'."));
                parsedStatus = s;
            }

            var prefs = await _userService.GetPreferencesAsync(userId);
            var includeStubs = prefs.CreateCollectionStubs ?? true;

            var phase = System.Diagnostics.Stopwatch.StartNew();
            var phases = new List<string>();
            long totalMs = 0;
            void Mark(string name)
            {
                var ms = phase.ElapsedMilliseconds;
                totalMs += ms;
                phases.Add($"{name} {ms}ms");
                phase.Restart();
            }
            var entries = await _libraryService.GetForUserAsync(userId, parsedStatus, page, perPage, rootOnly, includeMoviesInCollections, includeStubs, ct, mediaTypeId, sort);

            // Batch-fetch descendant MetadataJson for all root items in two queries
            // (direct children + grandchildren) to avoid N+1 when computing physical-file flags.
            var rootIds = entries
                .Where(e => e.MediaItem != null)
                .Select(e => e.MediaItem!.Id)
                .ToList();

            Mark("page");
            // Per root: has it any children, and does any leaf under it have a file. Answered without reading the descendants'
            // metadata (a page of 24 music artists meant ~58 MB of blobs pulled out of the database and parsed, seconds per page).
            var childFlags = await LibraryChildFlags.LoadAsync(_context, rootIds, ct);
            Mark("childFlags");

            // For an entry tracked above the leaf level (e.g. a TV season, not a specific
            // episode — the common case for "Watching" status), find the most recently
            // scrobbled descendant episode so the UI can show "Show › Season › Episode"
            // instead of just the season's bare name, which by itself tells the user nothing.
            //
            // HierarchyLevel > 0 excludes the root of the tree on purpose. The root is the
            // item's own identity (a Show, a Movie Collection, an Author) and its name is
            // never uninformative the way an intermediate "Season 07" is -- substituting it
            // away replaced "Vernor Vinge" with whichever book he last finished, while the
            // ancestor breadcrumb (computed from that substitute book's own parent chain)
            // still correctly said "Vernor Vinge" above it. Confirmed bug, 2026-08-25.
            var nonLeafRootIds = entries
                .Where(e => e.MediaItem != null &&
                            e.MediaItem.HierarchyLevel > 0 &&
                            e.MediaItem.HierarchyLevel < (e.MediaItem.MediaType?.HierarchyLevels ?? 1) - 1)
                .Select(e => e.MediaItem!.Id)
                .ToList();

            var displayIdByRoot = rootIds.ToDictionary(id => id, id => id);
            var displayNameByRoot = new Dictionary<int, string>();

            if (nonLeafRootIds.Count > 0)
            {
                var descendants = await DescendantHelper.BuildDescendantsBatchAsync(_context, nonLeafRootIds, ct);
                var allDescendantIds = descendants.DescendantIdsByRoot.Values.SelectMany(x => x).Distinct().ToList();

                if (allDescendantIds.Count > 0)
                {
                    // A descendant can belong to more than one tracked root at once — e.g. the
                    // user has both a show AND one of its own seasons marked "Watching", so an
                    // episode of that season is a descendant of both roots. Group (not a flat
                    // dictionary) so that's handled instead of throwing on the duplicate key.
                    var rootsByDescendant = descendants.DescendantIdsByRoot
                        .SelectMany(kv => kv.Value.Select(id => new { DescendantId = id, RootId = kv.Key }))
                        .ToLookup(x => x.DescendantId, x => x.RootId);

                    var recentEvents = await _context.InteractionEvents
                        .Where(ev => ev.UserId == userId && allDescendantIds.Contains(ev.MediaItemId))
                        .Select(ev => new { ev.MediaItemId, ev.Timestamp })
                        .ToListAsync(ct);

                    var bestTimestampByRoot = new Dictionary<int, DateTime>();
                    foreach (var ev in recentEvents)
                    {
                        if (!descendants.NameById.TryGetValue(ev.MediaItemId, out var name)) continue;

                        // Skip generic auto-numbered names ("S01E01", "S01E339") -- these carry
                        // no information a bare episode/season entry doesn't already have, and
                        // substituting one meaningless label for another (the tracked root's own
                        // name, e.g. "One Piece", is already meaningful) just replaces a clear
                        // show name with a confusing raw code. Only substitute when the
                        // descendant has a real title (e.g. "Children Of The Comet").
                        if (GenericEpisodeCodeRegex.IsMatch(name)) continue;

                        foreach (var rootId in rootsByDescendant[ev.MediaItemId])
                        {
                            if (bestTimestampByRoot.TryGetValue(rootId, out var best) && ev.Timestamp <= best)
                                continue;
                            bestTimestampByRoot[rootId] = ev.Timestamp;
                            displayIdByRoot[rootId] = ev.MediaItemId;
                            displayNameByRoot[rootId] = name;
                        }
                    }
                }
            }

            Mark("descendants+events");
            // Ancestor context (e.g. "Show" for a season-level entry, "Show, Season" for an
            // episode) — without this, entries like a season being tracked as "Watching" show
            // only its own bare name ("Season 07") with no indication of which show it's from.
            // Batched against the DISPLAY id (the substitute episode when one was found above,
            // otherwise the tracked item itself) so the breadcrumb matches whatever name is shown.
            var ancestorsByItem = await AncestorHelper.BuildAncestorsBatchAsync(
                _context, displayIdByRoot.Values, ct);

            Mark("ancestors");
            // Collection containers with no poster of their own need a fallback -- same rule as
            // the collection detail page and Kodi's set-art fallback
            // (IMovieCollectionService.GetFallbackPosterAsync). Computed here, once per
            // posterless container on this page rather than inside ToDto, so entries that don't
            // need it (the overwhelming majority) cost nothing extra.
            var fallbackPosterByRoot = new Dictionary<int, string?>();
            foreach (var e in entries)
            {
                if (e.MediaItem is null || e.MediaItem.HierarchyLevel != 0) continue;
                if (!string.IsNullOrEmpty(e.MediaItem.PosterUrl)) continue;
                if (!MediaTypeRegistry.CanGroupIntoCollections(e.MediaItem.MediaType?.Name)) continue;
                if (!childFlags.TryGetValue(e.MediaItem.Id, out var flags) || !flags.HasChildren) continue;
                fallbackPosterByRoot[e.MediaItem.Id] =
                    await _movieCollectionService.GetFallbackPosterAsync(_context, e.MediaItem.Id, ct);
            }

            Mark("fallbackPosters");
            var dtos = entries.Select(e =>
            {
                var childrenHaveFile = false;
                var hasChildren = false;
                List<AncestorDto>? ancestors = null;
                string? displayName = null;
                string? fallbackPosterUrl = null;
                if (e.MediaItem != null)
                {
                    if (childFlags.TryGetValue(e.MediaItem.Id, out var flags)) { childrenHaveFile = flags.ChildrenHaveFile; hasChildren = flags.HasChildren; }
                    var displayId = displayIdByRoot.GetValueOrDefault(e.MediaItem.Id, e.MediaItem.Id);
                    ancestorsByItem.TryGetValue(displayId, out ancestors);
                    displayNameByRoot.TryGetValue(e.MediaItem.Id, out displayName);
                    fallbackPosterByRoot.TryGetValue(e.MediaItem.Id, out fallbackPosterUrl);
                }
                return ToDto(e, childrenHaveFile, hasChildren, ancestors, displayName, fallbackPosterUrl);
            }).ToList();

            Mark("dto");
            if (totalMs > 1000)
                _log.LogInformation("Slow library page ({Rows} rows, perPage {PerPage}, type {Type}): {Phases}", dtos.Count, perPage, mediaTypeId, string.Join(", ", phases));
            return Ok(ApiResponse<List<LibraryEntryDto>>.Ok(dtos, new PaginationInfo(page, perPage, null)));
        }

        /// <summary>
        /// Single-item counterpart to the bulk GET above -- for a page that only needs one
        /// item's own library entry (e.g. the media detail page), not the whole catalog.
        /// Root-caused live (2026-09-08): the detail page was calling the bulk endpoint with no
        /// paging/filters at all, which returns literally every trackable item's library row
        /// (~88,500 entries, ~140MB of JSON at this catalog's size) just to find the one entry
        /// matching the current item -- for all practical purposes never completing, so a
        /// completed/rated item like "Fast X" displayed as if it had never been tracked. Returns
        /// {success:true, data:null} (not 404) when the item isn't tracked yet -- that's a normal,
        /// expected state here, not an error; the frontend already renders "+ Add to Library" for it.
        /// </summary>
        [HttpGet("by-media/{mediaItemId:int}")]
        public async Task<IActionResult> GetByMediaItem(int mediaItemId, CancellationToken ct)
        {
            var userId = GetUserId();
            var entry = await _libraryService.GetEntryAsync(userId, mediaItemId);
            if (entry is null)
                return Ok(ApiResponse<LibraryEntryDto?>.Ok(null));

            var fallbackPoster = await GetFallbackPosterIfNeededAsync(entry.MediaItem, ct);
            var dto = ToDto(entry, fallbackPosterUrl: fallbackPoster);

            // Watches since the last reset only -- a reset starts the count over (history is kept).
            var reset = entry.WatchResetAt;
            var playCount = await _context.InteractionEvents.CountAsync(
                e => e.UserId == userId && e.MediaItemId == mediaItemId && e.MarkedAsWatched &&
                     (reset == null || e.Timestamp > reset), ct);
            return Ok(ApiResponse<LibraryEntryDto?>.Ok(dto with { PlayCount = playCount }));
        }

        /// <summary>
        /// Batched counterpart to GetByMediaItem, for a small known set of ids (e.g. a media
        /// detail page's own children -- episodes within a season) that each need their own
        /// progress/status without pulling in the whole catalog to find them.
        /// </summary>
        [HttpGet("by-media")]
        public async Task<IActionResult> GetByMediaItems([FromQuery] string ids, CancellationToken ct)
        {
            var userId = GetUserId();
            var mediaItemIds = ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => int.TryParse(s, out var id) ? id : (int?)null)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .Distinct()
                .ToList();

            var entries = await _libraryService.GetEntriesForMediaItemsAsync(userId, mediaItemIds, ct);
            var dtos = entries.Select(e => ToDto(e)).ToList();
            return Ok(ApiResponse<List<LibraryEntryDto>>.Ok(dtos));
        }

        [HttpPatch("{id:int}")]
        public async Task<IActionResult> Update(int id, [FromBody] UpdateLibraryRequestDto request, CancellationToken ct)
        {
            var userId = GetUserId();
            LibraryStatus? parsedStatus = null;

            if (!string.IsNullOrEmpty(request.Status))
            {
                if (!Enum.TryParse<LibraryStatus>(request.Status, out var s))
                    return BadRequest(ApiResponse<LibraryEntryDto>.Fail("INVALID_STATUS", $"Unknown status '{request.Status}'."));
                parsedStatus = s;
            }

            try
            {
                var entry = await _libraryService.UpdateAsync(userId, id, new UpdateLibraryRequest(parsedStatus, request.UserRating, request.Notes, request.ClearRating));

                var fallbackPoster = await GetFallbackPosterIfNeededAsync(entry.MediaItem, ct);
                return Ok(ApiResponse<LibraryEntryDto>.Ok(ToDto(entry, fallbackPosterUrl: fallbackPoster)));
            }
            catch (LibraryEntryNotFoundException ex)
            {
                return NotFound(ApiResponse<LibraryEntryDto>.Fail("ENTRY_NOT_FOUND", ex.Message));
            }
        }

        /// <summary>
        /// Resets watch status back to never-watched for a media item and every descendant
        /// (a show resets all its seasons/episodes), preserving watch-count history since only
        /// UserLibrary is touched -- InteractionEvents is never cleared. Self-scoped by default,
        /// available to any authenticated user (same as changing your own status/rating);
        /// ApplyToAllUsers additionally requires the Admin role AND the
        /// reset_watch_progress_all_users app setting to be enabled, since it resets every
        /// user's watch status for the item, not just the caller's own.
        /// </summary>
        [HttpPost("by-media/{mediaItemId:int}/reset-watch-progress")]
        public async Task<IActionResult> ResetWatchProgress(
            int mediaItemId, [FromBody] ResetWatchProgressRequestDto? request, CancellationToken ct)
        {
            var userId = GetUserId();
            var applyToAllUsers = request?.ApplyToAllUsers ?? false;

            if (applyToAllUsers)
            {
                if (!User.IsInRole("Admin"))
                    return Forbid();

                var setting = await _context.AppSettings.FindAsync(["reset_watch_progress_all_users"], ct);
                var allowed = setting is not null && bool.TryParse(setting.Value, out var enabled) && enabled;
                if (!allowed)
                    return BadRequest(ApiResponse<object>.Fail(
                        "ALL_USERS_RESET_DISABLED",
                        "Resetting watch progress for all users is disabled. Enable it in Settings first."));
            }

            var count = await _libraryService.ResetWatchProgressAsync(userId, mediaItemId, applyToAllUsers, ct);
            return Ok(ApiResponse<object>.Ok(new { reset = count }));
        }

        /// <summary>Whether the signed-in user has watched, or not watched, everything beneath an item.</summary>
        [HttpGet("by-media/{mediaItemId:int}/watch-state")]
        public async Task<IActionResult> GetWatchState(int mediaItemId, CancellationToken ct) =>
            Ok(ApiResponse<WatchState>.Ok(await _libraryService.GetWatchStateAsync(GetUserId(), mediaItemId, ct)));

        /// <summary>Marks an item and everything under it watched or unwatched, for the signed-in user only.</summary>
        [HttpPost("by-media/{mediaItemId:int}/watch-state")]
        public async Task<IActionResult> SetWatchState(
            int mediaItemId, [FromBody] SetWatchStateRequestDto request, CancellationToken ct)
        {
            try
            {
                var count = await _libraryService.SetWatchStateAsync(GetUserId(), mediaItemId, request.Watched, ct);
                return Ok(ApiResponse<object>.Ok(new { changed = count }));
            }
            catch (MediaNotFoundException ex)
            {
                return NotFound(ApiResponse<object>.Fail("MEDIA_NOT_FOUND", ex.Message));
            }
            catch (NotTrackableMediaException ex)
            {
                return BadRequest(ApiResponse<object>.Fail("NOT_TRACKABLE", ex.Message));
            }
        }

        [HttpDelete("{id:int}")]
        public async Task<IActionResult> Remove(int id)
        {
            var userId = GetUserId();
            try
            {
                await _libraryService.RemoveAsync(userId, id);
                return NoContent();
            }
            catch (LibraryEntryNotFoundException ex)
            {
                return NotFound(ApiResponse<object>.Fail("ENTRY_NOT_FOUND", ex.Message));
            }
        }

        [HttpDelete("all")]
        public async Task<IActionResult> ClearAll(CancellationToken ct)
        {
            var userId = GetUserId();
            var removed = await _libraryService.ClearAllAsync(userId, ct);
            return Ok(ApiResponse<object>.Ok(new { removedItems = removed }));
        }

        [HttpPost("reset")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> NuclearReset(
            [FromBody] NuclearResetRequestDto request,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(request.ConfirmationToken))
                return BadRequest(ApiResponse<object>.Fail(
                    "MISSING_TOKEN", "Confirmation token is required."));

            try
            {
                var count = await _libraryService.NuclearResetAsync(request.ConfirmationToken, ct);
                _changeFeed.MarkAllChanged();   // bulk deletes bypass change tracking
                return Ok(ApiResponse<object>.Ok(new { deleted = count }));
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ApiResponse<object>.Fail("INVALID_TOKEN", ex.Message));
            }
        }

        [HttpPost("clear-scanner-data")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ClearScannerData(CancellationToken ct)
        {
            var count = await _libraryService.ClearScannerDataAsync(ct);
            _changeFeed.MarkAllChanged();   // bulk deletes bypass change tracking
            return Ok(ApiResponse<object>.Ok(new { deleted = count }));
        }

        private int GetUserId() =>
            int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

        /// <summary>
        /// Returns true when the given MetadataJson contains a fileScanner entry with at least
        /// one non-null file path.  Mirrors the same helper in MediaController.
        /// </summary>
        private static bool IsMovieLikeTypeName(string? name) => Chronicle.Services.MediaTypeRegistry.IsMovieLike(name);

        /// <summary>
        /// Single-item counterpart to GetLibrary's batched fallback-poster lookup, for the
        /// Add/Update actions that return one freshly-changed LibraryEntryDto rather than a
        /// page of them. Null unless <paramref name="item"/> is genuinely a posterless
        /// collection container -- same rule as everywhere else a collection's poster can be
        /// shown (IMovieCollectionService.GetFallbackPosterAsync).
        /// </summary>
        private async Task<string?> GetFallbackPosterIfNeededAsync(MediaItem? item, CancellationToken ct)
        {
            if (item is null || item.HierarchyLevel != 0) return null;
            if (!string.IsNullOrEmpty(item.PosterUrl)) return null;
            if (!MediaTypeRegistry.CanGroupIntoCollections(item.MediaType?.Name)) return null;
            var hasChildren = await _context.MediaItems.AnyAsync(m => m.ParentId == item.Id, ct);
            if (!hasChildren) return null;
            return await _movieCollectionService.GetFallbackPosterAsync(_context, item.Id, ct);
        }

        private static double? ExtractResolvedRating(string? metadataJson)
        {
            if (string.IsNullOrEmpty(metadataJson)) return null;
            try
            {
                using var doc = JsonDocument.Parse(metadataJson);
                if (doc.RootElement.TryGetProperty("_resolved", out var r) &&
                    r.TryGetProperty("rating", out var ratingEl) &&
                    ratingEl.ValueKind == JsonValueKind.Number)
                    return ratingEl.GetDouble();
            }
            catch { /* ignore */ }
            return null;
        }

        // Delegates to the single canonical reader (Chronicle.Services.Scan.FileIdentityJson) --
        // this used to be its own hand-rolled copy (noted as "mirrors the same helper in
        // MediaController", which had already drifted from a THIRD copy in ScraperController),
        // and it never checked scraperResolvedFile, so an item Kodi had confirmed a real file
        // for -- but that Chronicle's own scanner never touched -- showed as "Missing" here
        // regardless. It also carried a dead "fileScanner.filePath" (singular) fallback that no
        // writer anywhere in the codebase has ever produced -- FileIdentityJson never checked it
        // either, and dropping it here changes nothing reachable.
        private static bool HasFileScannerData(string? metadataJson) =>
            Chronicle.Services.Scan.FileIdentityJson.HasKnownFile(metadataJson);

        // displayName, when set, overrides the item's own Name with a more specific
        // recently-watched descendant episode's name (e.g. "Children Of The Comet" instead
        // of "Season 01" for a season tracked as Watching) — see the caller in GetLibrary.
        private static LibraryEntryDto ToDto(
            UserLibrary e,
            bool childrenHaveFile = false,
            bool hasChildren = false,
            List<AncestorDto>? ancestors = null,
            string? displayName = null,
            // Precomputed by the caller (IMovieCollectionService.GetFallbackPosterAsync) only
            // for entries that are actually posterless collection containers -- keeps ToDto
            // itself synchronous rather than threading a DbContext/service call through every
            // entry on the page. Same rule everywhere a collection's poster can be shown: the
            // Kodi scraper's set-art fallback and the collection detail page use the identical
            // shared method.
            string? fallbackPosterUrl = null)
        {
            MediaItemDto? mediaDto = null;
            if (e.MediaItem != null)
            {
                // Compute physical-file indicators using the same leaf-level logic as MediaController.
                bool hasOwnFile = HasFileScannerData(e.MediaItem.MetadataJson);

                bool hasPhysicalFile = hasOwnFile || childrenHaveFile;
                // Per-user correction (2026-08-30): "MISSING" now means no physical file
                // anywhere in the item's subtree, not "some part of it is incomplete" -- see
                // MediaController's own ToDto for the full reasoning (same logic here).
                bool hasMetadataOnly = !hasPhysicalFile;

                mediaDto = new MediaItemDto(
                    e.MediaItem.Id, e.MediaItem.MediaTypeId,
                    e.MediaItem.MediaType?.DisplayName ?? string.Empty,
                    e.MediaItem.ParentId, displayName ?? e.MediaItem.Name, e.MediaItem.Year,
                    e.MediaItem.Overview, e.MediaItem.PosterUrl ?? fallbackPosterUrl, e.MediaItem.RuntimeMinutes,
                    e.MediaItem.HierarchyLevel, e.MediaItem.Number,
                    e.MediaItem.CreatedAt, e.MediaItem.UpdatedAt,
                    e.MediaItem.ExternalIds.Select(x => new ExternalIdDto(x.Source, x.ExternalId)).ToList(),
                    HasPhysicalFile: hasPhysicalFile,
                    HasMetadataOnly: hasMetadataOnly,
                    ResolvedMetadata: new ResolvedMetadataDto(
                        Title: null, Overview: null, Year: null,
                        PosterUrl: null, BackdropUrl: null, RuntimeMinutes: null,
                        Rating: ExtractResolvedRating(e.MediaItem.MetadataJson),
                        Genres: null, Cast: null, Crew: null, Tags: null),
                    // Confirmed real bug (2026-08-30, per-user report "Chronicle isn't sending
                    // ratings to Kodi's my ratings"): this field was never set here, unlike
                    // MediaController's own ToDto. Chronicle_Scrobbler's whole Kodi rating/art/
                    // playcount sync (both the long-standing manual "Sync Watch History &
                    // Ratings Now" action and today's new silent background pass) branches on
                    // exactly this field to decide movie vs. TV-show vs. episode -- with it
                    // always null, every branch always failed its type check and silently did
                    // nothing, for every item, since this endpoint (GET /api/v1/library, which
                    // is what that whole sync reads) has existed.
                    MediaTypeInternalName: e.MediaItem.MediaType?.Name,
                    IsCollectionContainer: e.MediaItem.HierarchyLevel == 0
                        && (e.MediaItem.MediaType?.SupportsCollections ?? false)
                        && hasChildren,
                    IsStub: e.MediaItem.IsStub,
                    Ancestors: ancestors is { Count: > 0 } ? ancestors : null,
                    SeriesPosition: e.MediaItem.SeriesPosition);
            }

            var userRatingSource = e.UserRating.HasValue
                ? MediaController.ExtractUserRatingSource(e.MediaItem?.MetadataJson, e.UserRating.Value)
                : null;

            return new LibraryEntryDto(
                e.Id, e.UserId, mediaDto!, e.Status.ToString(),
                e.UserRating, userRatingSource, e.Notes, e.AddedAt, e.UpdatedAt,
                e.StartedAt, e.CompletedAt, e.ResumePositionPercent, e.ResumeUpdatedAt,
                e.LastKnownProgressPercent);
        }
    }
}
