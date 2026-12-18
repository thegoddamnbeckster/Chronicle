using System.Security.Claims;
using Chronicle.API.DTOs;
using Chronicle.API.Helpers;
using Chronicle.Core.Exceptions;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Services;
using Chronicle.Services.Matching;
using Chronicle.Services.Notifications;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Chronicle.API.Controllers
{
    [ApiController]
    [Route("api/v1/scrobble")]
    [Authorize]
    public class ScrobbleController : ControllerBase
    {
        private readonly IScrobbleService _scrobbleService;
        private readonly ChronicleDbContext _context;

        public ScrobbleController(IScrobbleService scrobbleService, ChronicleDbContext context)
        {
            _scrobbleService = scrobbleService;
            _context         = context;
        }

        /// <summary>
        /// A scrobbler has watched something play for a while without learning what it is, so it
        /// has nothing it may scrobble. Everything it sent is logged; nobody is notified.
        /// </summary>
        [HttpPost("unidentified")]
        public IActionResult Unidentified([FromBody] UnidentifiedPlaybackDto request)
        {
            var userId = GetUserId();
            var device = new string(request.DeviceName.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (device.Length == 0)
                return BadRequest(ApiResponse<UnidentifiedPlaybackResponseDto>.Fail("DEVICE_REQUIRED", "Supply deviceName."));

            // Oldest first, as it happened.
            var heard = (request.Heard ?? []).OrderByDescending(h => h.SecondsAgo).ToList();
            var trail = heard.Count == 0 ? "nothing" : string.Join(", ", heard.Select(h => $"{h.Kind} {h.SecondsAgo}s ago"));
            Serilog.Log.Warning("Unidentified playback on {Device} (user {UserId}): playing {PlayingSeconds}s; signals received: {Signals}",
                device, userId, request.PlayingSeconds, trail);

            // Log only: nothing needs doing while it is being watched, so nobody is notified.
            return Ok(ApiResponse<UnidentifiedPlaybackResponseDto>.Ok(new UnidentifiedPlaybackResponseDto(false)));
        }

        /// <summary>
        /// The device stopped or paused: its Now Playing entry goes at once. A later scrobble from the same device brings it back.
        /// </summary>
        [HttpPost("stopped")]
        public IActionResult Stopped([FromBody] PlaybackStoppedDto request)
        {
            var device = new string(request.DeviceName.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (device.Length == 0)
                return BadRequest(ApiResponse<object>.Fail("DEVICE_REQUIRED", "Supply deviceName."));
            PlaybackStops.Record(GetUserId(), device, DateTime.UtcNow);
            return Ok(ApiResponse<object>.Ok(new { stopped = true }));
        }

        [HttpPost]
        public async Task<IActionResult> Scrobble([FromBody] ScrobbleRequestDto request)
        {
            if (request.MediaItemId is null && string.IsNullOrWhiteSpace(request.Title))
                return BadRequest(ApiResponse<ScrobbleResponseDto>.Fail(
                    "MEDIA_ITEM_REQUIRED", "Supply either mediaItemId or title (+ optional externalIds/year)."));

            // A track is identified by artist, album and title together. A player that knows the artist but not the album must
            // send nothing: filing it under "any album" would fuse different albums that share a song name.
            if (!string.IsNullOrWhiteSpace(request.ArtistName) && string.IsNullOrWhiteSpace(request.AlbumName))
                return UnprocessableEntity(ApiResponse<ScrobbleResponseDto>.Fail(
                    "ALBUM_REQUIRED", "A track is identified by artist, album and title; supply albumName."));

            var userId = GetUserId();
            try
            {
                var result = await _scrobbleService.ScrobbleAsync(userId, new ScrobbleRequest(
                    request.MediaItemId,
                    request.ProgressPercent,
                    request.Timestamp,
                    request.DeviceName,
                    request.ExternalIds,
                    request.Title,
                    request.Year,
                    request.MediaType,
                    request.Season,
                    request.Episode,
                    request.EpisodeTitle,
                    request.WatchedPercent,
                    request.ArtistName,
                    request.AlbumName
                ), HttpContext.RequestAborted);

                return Ok(ApiResponse<ScrobbleResponseDto>.Ok(new ScrobbleResponseDto(
                    result.Event.Id,
                    result.Event.MediaItemId,
                    result.Event.ProgressPercent,
                    result.Event.Timestamp,
                    result.Event.MarkedAsWatched,
                    result.Event.DeviceName
                )));
            }
            catch (MediaNotFoundException ex)
            {
                return NotFound(ApiResponse<ScrobbleResponseDto>.Fail("MEDIA_NOT_FOUND", ex.Message));
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ApiResponse<ScrobbleResponseDto>.Fail("MEDIA_ITEM_REQUIRED", ex.Message));
            }
            catch (MusicTypeNotFoundException ex)
            {
                return UnprocessableEntity(ApiResponse<ScrobbleResponseDto>.Fail("MUSIC_TYPE_NOT_FOUND", ex.Message));
            }
        }

        [HttpGet("history")]
        public async Task<IActionResult> GetHistory(
            [FromQuery] int page = 1,
            [FromQuery] int perPage = 20,
            [FromQuery] int? mediaItemId = null,
            CancellationToken ct = default)
        {
            var userId = GetUserId();
            var events = await _scrobbleService.GetHistoryAsync(userId, page, perPage, mediaItemId);

            // Ancestor context (e.g. "Show, Season" for an episode) — a scanned TV episode's
            // own name is often a generic code like "S28E11", meaningless without knowing
            // which show/season it's from.
            var ancestorsByItem = await AncestorHelper.BuildAncestorsBatchAsync(
                _context, events.Select(e => e.MediaItemId), ct);

            var dtos = events.Select(e =>
            {
                ancestorsByItem.TryGetValue(e.MediaItemId, out var ancestors);
                return new HistoryItemDto(
                    e.Id,
                    e.MediaItemId,
                    e.MediaItem?.Name ?? string.Empty,
                    e.ProgressPercent,
                    e.Timestamp,
                    e.MarkedAsWatched,
                    e.DeviceName,
                    Ancestors: ancestors is { Count: > 0 } ? ancestors : null,
                    IsApproximateTimestamp: e.IsApproximateTimestamp,
                    MediaTypeId: e.MediaItem?.MediaTypeId
                );
            }).ToList();

            return Ok(ApiResponse<List<HistoryItemDto>>.Ok(dtos, new PaginationInfo(page, perPage, null)));
        }

        /// <summary>
        /// Watch-count summary for one item — used by sync clients (e.g. the Kodi addon)
        /// to reconcile play count/last-played against another system's own count
        /// without paging through the full scrobble history.
        /// </summary>
        [HttpGet("summary/{mediaItemId:int}")]
        public async Task<IActionResult> GetWatchSummary(int mediaItemId)
        {
            var userId = GetUserId();
            var (lastWatchedAt, watchedCount) = await _scrobbleService.GetWatchSummaryAsync(userId, mediaItemId);
            return Ok(ApiResponse<WatchSummaryDto>.Ok(new WatchSummaryDto(lastWatchedAt, watchedCount)));
        }

        /// <summary>
        /// The cross-device "resume where I left off" check — a scrobble client calls
        /// this on playback start, before it has any local resume bookmark of its own
        /// (e.g. the very first time this device plays this item), to pick up wherever
        /// a *different* device last left off. POST (not GET) since ExternalIds is a
        /// dictionary body, same as scrobbling itself. success:true with data:null (not
        /// 404) when the item can't be resolved or has nothing to resume — this is a
        /// routine "no" a client checks on every playback start, not an error.
        /// </summary>
        [HttpPost("resume")]
        public async Task<IActionResult> GetResumeState([FromBody] ResumeLookupRequestDto request)
        {
            var userId = GetUserId();
            var state = await _scrobbleService.GetResumeStateAsync(userId, new ResumeLookupRequest(
                request.MediaItemId,
                request.ExternalIds,
                request.Title,
                request.Year,
                request.MediaType,
                request.Season,
                request.Episode
            ), HttpContext.RequestAborted);

            if (state is null)
                return Ok(ApiResponse<ResumeStateDto>.Ok(null!));

            return Ok(ApiResponse<ResumeStateDto>.Ok(new ResumeStateDto(
                state.MediaItemId, state.ResumePositionPercent, state.ResumeUpdatedAt)));
        }

        /// <summary>
        /// Sets/overwrites the caller's rating (1-10) for an item -- the same UserRating
        /// field the web UI's "Your Rating" dropdown edits. Used by the rating add-on's
        /// SIMKL-style post-playback prompt: the item is identified the same way a
        /// scrobble/resume-check would be (MediaItemId if known, else ExternalIds/Title/
        /// Year/MediaType), never creating a stub media item if it can't be resolved --
        /// a rating is expected to arrive for something already scrobbled at least once.
        /// </summary>
        [HttpPost("rating")]
        public async Task<IActionResult> Rate([FromBody] RateRequestDto request)
        {
            if (request.MediaItemId is null && string.IsNullOrWhiteSpace(request.Title))
                return BadRequest(ApiResponse<RateResponseDto>.Fail(
                    "MEDIA_ITEM_REQUIRED", "Supply either mediaItemId or title (+ optional externalIds/year)."));

            var userId = GetUserId();
            try
            {
                var result = await _scrobbleService.RateAsync(userId, new RateRequest(
                    request.MediaItemId,
                    request.Rating,
                    request.ExternalIds,
                    request.Title,
                    request.Year,
                    request.MediaType
                ), HttpContext.RequestAborted);

                return Ok(ApiResponse<RateResponseDto>.Ok(
                    new RateResponseDto(result.MediaItemId, result.Rating)));
            }
            catch (MediaNotFoundException ex)
            {
                return NotFound(ApiResponse<RateResponseDto>.Fail("MEDIA_NOT_FOUND", ex.Message));
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ApiResponse<RateResponseDto>.Fail("INVALID_RATING", ex.Message));
            }
        }

        /// <summary>
        /// Read-only counterpart to POST rating — the rating add-on's post-playback prompt
        /// calls this before showing its star dialog so it can pre-fill whatever rating is
        /// already on file, the same way SIMKL's own Kodi rating tool does. POST (not GET)
        /// for the same reason as /resume: ExternalIds is a dictionary body. success:true
        /// with data:null when the item can't be resolved at all (routine "no", not an
        /// error) — a resolved item with no rating yet still returns 200 with Rating: null,
        /// which the caller distinguishes from "no such item" by MediaItemId being present.
        /// </summary>
        [HttpPost("rating/lookup")]
        public async Task<IActionResult> GetCurrentRating([FromBody] RatingLookupRequestDto request)
        {
            var userId = GetUserId();
            var current = await _scrobbleService.GetCurrentRatingAsync(userId, new RatingLookupRequest(
                request.MediaItemId,
                request.ExternalIds,
                request.Title,
                request.Year,
                request.MediaType
            ), HttpContext.RequestAborted);

            if (current is null)
                return Ok(ApiResponse<RatingLookupResponseDto>.Ok(null!));

            return Ok(ApiResponse<RatingLookupResponseDto>.Ok(
                new RatingLookupResponseDto(current.MediaItemId, current.Rating)));
        }

        /// <summary>
        /// One entry per device the caller currently has actively playing — powers the
        /// "Now Playing" banner. Polled by the frontend on a short interval; see
        /// ScrobbleService.GetActiveSessionsAsync for how "actively playing" is inferred
        /// (there's no explicit start/stop signal in the scrobble protocol to key off).
        /// </summary>
        [HttpGet("active")]
        public async Task<IActionResult> GetActiveSessions(CancellationToken ct)
        {
            var userId = GetUserId();
            var sessions = await _scrobbleService.GetActiveSessionsAsync(userId, ct);

            var ancestorsByItem = await AncestorHelper.BuildAncestorsBatchAsync(
                _context, sessions.Select(s => s.MediaItemId), ct);

            var dtos = sessions.Select(s =>
            {
                ancestorsByItem.TryGetValue(s.MediaItemId, out var ancestors);
                return new ActiveSessionDto(
                    s.MediaItemId,
                    s.MediaItemName,
                    s.PosterUrl,
                    s.ProgressPercent,
                    s.ElapsedMinutes,
                    s.RuntimeMinutes,
                    s.DeviceName,
                    s.LastUpdatedAt,
                    Ancestors: ancestors is { Count: > 0 } ? ancestors : null,
                    UserRating: s.UserRating,
                    Season: s.Season,
                    Episode: s.Episode
                );
            }).ToList();

            return Ok(ApiResponse<List<ActiveSessionDto>>.Ok(dtos));
        }

        /// <summary>
        /// Admin-only data-repair pass for historical cross-show timestamp corruption -- see
        /// IScrobbleService.CleanupCrossShowCorruptionAsync's own doc. dryRun=true (the
        /// default) reports what would be affected without changing anything; pass
        /// dryRun=false to actually delete the poisoned events and rebuild affected
        /// UserLibrary rows.
        /// </summary>
        [HttpPost("admin/cleanup-cross-show-corruption")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> CleanupCrossShowCorruption([FromQuery] bool dryRun = true, CancellationToken ct = default)
        {
            var result = await _scrobbleService.CleanupCrossShowCorruptionAsync(dryRun, ct);
            return Ok(ApiResponse<CrossShowCorruptionCleanupResult>.Ok(result));
        }

        /// <summary>
        /// Repairs any (UserId, MediaItemId) pair left with interaction_events but no
        /// UserLibrary row -- see IScrobbleService.RepairOrphanedUserLibrariesAsync's own doc.
        /// </summary>
        [HttpPost("admin/repair-orphaned-libraries")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> RepairOrphanedLibraries(CancellationToken ct)
        {
            var count = await _scrobbleService.RepairOrphanedUserLibrariesAsync(ct);
            return Ok(ApiResponse<object>.Ok(new { repaired = count }));
        }

        private int GetUserId() =>
            int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    }
}
