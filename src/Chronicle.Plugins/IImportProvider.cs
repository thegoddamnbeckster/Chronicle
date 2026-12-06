using Chronicle.Plugins.Models;

namespace Chronicle.Plugins;

// ── Auth flow types ───────────────────────────────────────────────────────────

/// <summary>
/// Returned when the device/PIN auth flow is started.
/// Show <see cref="UserCode"/> and <see cref="VerificationUrl"/> to the user.
/// Then poll <see cref="IImportProvider.PollAuthAsync"/> every
/// <see cref="PollingIntervalSeconds"/> until status changes.
/// </summary>
public record DeviceAuthStart(
    string UserCode,
    string VerificationUrl,
    int    ExpiresInSeconds,
    int    PollingIntervalSeconds,
    /// <summary>
    /// Internal code supplied to PollAuthAsync — may differ from UserCode
    /// (Trakt uses a separate device_code; Simkl reuses the UserCode/PIN).
    /// </summary>
    string PollCode
);

public enum DeviceAuthStatus { Pending, Authorized, Expired, Denied }

/// <summary>Result of a single polling attempt.</summary>
public record DeviceAuthPollResult(
    DeviceAuthStatus Status,
    /// <summary>
    /// Populated when Status == Authorized.
    /// Chronicle will call PluginService.UpdateSettingsAsync with these key-value pairs
    /// so that access_token / refresh_token etc. are persisted and the live plugin
    /// instance is reconfigured via Configure().
    /// </summary>
    IReadOnlyDictionary<string, string>? NewSettings = null,
    string? ErrorMessage = null
);

// ── Import result types ───────────────────────────────────────────────────────

public record ImportCapabilities(
    bool SupportsHistory,
    bool SupportsRatings,
    bool SupportsWatchlist,
    /// <summary>
    /// True if the provider requires the device/PIN OAuth flow (Trakt, Simkl).
    /// False for providers that authenticate via a username or API key only (Letterboxd).
    /// </summary>
    bool RequiresDeviceAuth = true
)
{
    /// <summary>True when the provider implements <see cref="IImportProvider.GetLibraryAsync"/>: what the user has, not what they played.
    /// An init property, not a constructor parameter: adding a parameter would change the constructor signature and break every plugin
    /// already compiled against the four-argument form.</summary>
    public bool SupportsLibrary { get; init; }

    /// <summary>True when the provider implements <see cref="IImportProvider.GetShowWatchHistoryAsync"/>. The host only asks
    /// (and only records that a show was looked at) when this is set: the interface default returns an empty list, which
    /// must not be mistaken for "the service has nothing on this show". An init property for the same reason as
    /// <see cref="SupportsLibrary"/>.</summary>
    public bool SupportsShowHistory { get; init; }

    /// <summary>True when <see cref="IImportProvider.GetLibraryAsync"/> returns the whole library every time, so an entry it no longer
    /// returns can be noticed (marked, never deleted). Off for a provider that may return part of it.</summary>
    public bool LibraryIsComplete { get; init; }
}

/// <summary>A single watch event imported from the tracking service.</summary>
public record ImportedWatchEvent(
    /// <summary>
    /// Source-namespaced ID, e.g. "trakt:12345", "tmdb:67890".
    /// For tv_episode events use a synthetic key like "simkl:{show_id}:s{S}e{E}".
    /// </summary>
    string ExternalId,
    /// <summary>Additional IDs the service provides (tmdb, imdb, tvdb …).</summary>
    IReadOnlyDictionary<string, string> AdditionalIds,
    /// <summary>"movie" | "tv_episode" | "tv"</summary>
    string MediaType,
    /// <summary>Episode title (or "S01E05") for tv_episode; full title otherwise.</summary>
    string Title,
    int? Year,
    DateTimeOffset WatchedAt,
    double? ProgressPercent,
    /// <summary>
    /// True when <see cref="WatchedAt"/> is not a real timestamp from the source service
    /// but a fallback (e.g. "now", because the source only reports bulk-completed status
    /// with no per-item history). Approximate timestamps differ on every sync run, which
    /// defeats exact-timestamp dedup — consumers must dedupe these by (user, item) instead.
    /// </summary>
    bool WatchedAtIsApproximate = false,
    // ── TV episode hierarchy fields (null for non-episode events) ─────────────
    /// <summary>Source-namespaced ID of the parent show, e.g. "simkl:12345".</summary>
    string? ShowExternalId = null,
    /// <summary>Show title — used to find/create the parent show stub.</summary>
    string? ShowTitle = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null,
    // ── Book/audiobook parent context ────────────────────────────────────────
    /// <summary>Author name — used to find/create the Level-0 Author parent stub.</summary>
    string? AuthorName     = null,
    /// <summary>Series name — used to find/create the Level-1 Series parent stub. Null = standalone book.</summary>
    string? SeriesName     = null,
    /// <summary>Numeric position within the series (e.g. 1.0, 2.5).</summary>
    double? SeriesPosition = null,
    // ── Music parent context (media type "music": Artist -> Album -> Track) ──
    /// <summary>Artist name -- used to find/create the Level-0 Artist parent. Set on every music event;
    /// its presence is what routes the event to the music hierarchy builder.</summary>
    string? ArtistName = null,
    /// <summary>Album name -- used to find/create the Level-1 Album parent. Null/blank = the source did not
    /// say which album the track was played from.</summary>
    string? AlbumName  = null
);

/// <summary>
/// A snapshot of in-progress (not yet finished) playback position, as opposed to
/// ImportedWatchEvent which represents a completed watch. Fed by services that expose a real
/// resume/playback-progress API (Trakt's GET /sync/playback/{movies,episodes}) -- NOT every
/// service has one: Simkl's own sync API has no fractional-progress concept at all, only a
/// per-episode watched/not-watched boolean and a whole-item status, so its IImportProvider
/// implementation simply never returns any of these (the interface default below already
/// covers that -- see GetPlaybackProgressAsync's own doc).
/// </summary>
public record ImportedPlaybackProgress(
    /// <summary>Source-namespaced ID, e.g. "trakt:movie:12345" or "trakt:episode:67890".</summary>
    string ExternalId,
    IReadOnlyDictionary<string, string> AdditionalIds,
    /// <summary>"movie" | "tv_episode"</summary>
    string MediaType,
    string Title,
    int? Year,
    /// <summary>0-100.</summary>
    double ProgressPercent,
    /// <summary>When the service last recorded this position -- the "most recent wins" clock
    /// SyncOrchestrationService.UpsertPlaybackProgressAsync compares against whatever's already
    /// stored (this device's own scrobbles, another sync source) before overwriting.</summary>
    DateTimeOffset UpdatedAt,
    // ── TV episode hierarchy fields (null for movies) ──────────────────────────
    string? ShowExternalId = null,
    string? ShowTitle = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null
);

public record ImportedRating(
    string ExternalId,
    IReadOnlyDictionary<string, string> AdditionalIds,
    string MediaType,
    string Title,
    int? Year,
    /// <summary>Service rating on a 1–10 scale.</summary>
    int Rating,
    DateTimeOffset RatedAt,
    string? AuthorName     = null,
    string? SeriesName     = null,
    double? SeriesPosition = null
);

public record ImportedWatchlistEntry(
    string ExternalId,
    IReadOnlyDictionary<string, string> AdditionalIds,
    string MediaType,
    string Title,
    int? Year,
    DateTimeOffset AddedAt,
    string? AuthorName     = null,
    string? SeriesName     = null,
    double? SeriesPosition = null
);

// ── Optional enrichment types ────────────────────────────────────────────────

public record ImportedCredit(
    string  PersonName,
    string  Role,              // "Director" | "Writer" | "Actor" | "Composer" | "Producer" …
    string? CharacterName,     // actors only
    int?    BillingOrder,      // 1 = top-billed
    string? ExternalPersonId   // source-specific person ID for future dedup
);

public record ImportedItemMetadata(
    string  Title,
    int?    Year,
    string? Overview,
    string? PosterUrl,
    int?    RuntimeMinutes,
    IReadOnlyDictionary<string, string> AdditionalIds,
    string? FanartUrl = null
);

// ── The interface ─────────────────────────────────────────────────────────────

/// <summary>
/// A plugin that authenticates with an external tracking service (Trakt, Simkl, …)
/// and imports the user's watch history, ratings, and watchlist into Chronicle.
/// </summary>
public interface IImportProvider
{
    string PluginId    { get; }
    string Name        { get; }
    string Version     { get; }
    string Author      { get; }
    string Description { get; }

    PluginSettingsSchema GetSettingsSchema();

    /// <summary>
    /// Applies stored settings (including any OAuth tokens) to this provider.
    /// Called on startup and again after each UpdateSettingsAsync call.
    /// </summary>
    void Configure(IReadOnlyDictionary<string, string> settings);

    // ── Auth ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Starts the device/PIN authorization flow.
    /// Returns the code the user must enter at the provider's website.
    /// </summary>
    Task<DeviceAuthStart> StartAuthAsync(CancellationToken ct = default);

    /// <summary>
    /// Checks whether the user has completed authorization yet.
    /// Chronicle polls this until <see cref="DeviceAuthStatus"/> is no longer Pending.
    /// On Authorized, Chronicle persists <see cref="DeviceAuthPollResult.NewSettings"/>
    /// and calls Configure() again with the merged settings.
    /// </summary>
    Task<DeviceAuthPollResult> PollAuthAsync(string pollCode, CancellationToken ct = default);

    /// <summary>
    /// Returns true if a valid, non-expired access token is currently configured.
    /// </summary>
    Task<bool> IsAuthenticatedAsync(CancellationToken ct = default);

    // ── Import ────────────────────────────────────────────────────────────────

    ImportCapabilities GetCapabilities();

    /// <summary>
    /// Returns the user's watch history.
    /// <paramref name="since"/> limits results to events after that timestamp.
    /// Implementations must respect the service's rate limits.
    /// </summary>
    Task<List<ImportedWatchEvent>> GetWatchHistoryAsync(
        DateTimeOffset? since = null,
        CancellationToken ct = default);

    /// <summary>Returns all ratings the user has submitted to the service.</summary>
    Task<List<ImportedRating>> GetRatingsAsync(CancellationToken ct = default);

    /// <summary>Returns the user's watchlist (items they plan to watch).</summary>
    Task<List<ImportedWatchlistEntry>> GetWatchlistAsync(CancellationToken ct = default);

    /// <summary>
    /// Returns the user's current in-progress (not yet finished) playback positions --
    /// distinct from GetWatchHistoryAsync, which only ever reports completed watches.
    /// Default: empty list. Not every service has a fractional-progress concept to report --
    /// see ImportedPlaybackProgress's own doc for why Simkl's implementation never overrides
    /// this. Trakt does (GET /sync/playback/{movies,episodes}).
    /// </summary>
    Task<List<ImportedPlaybackProgress>> GetPlaybackProgressAsync(CancellationToken ct = default)
        => Task.FromResult(new List<ImportedPlaybackProgress>());

    /// <summary>
    /// Returns every title the user has on the platform (owned, wishlisted, subscribed), with whatever the platform
    /// says about playtime, last played and acquisition. Default: empty (a watch-history provider has no library).
    /// Always a full pull: a library has no "since", and an unchanged row costs nothing on import. An empty result is
    /// never read as "the user removed everything"; the host never deletes because a title is absent.
    /// </summary>
    Task<List<ImportedLibraryEntry>> GetLibraryAsync(CancellationToken ct = default)
        => Task.FromResult(new List<ImportedLibraryEntry>());

    /// <summary>
    /// Returns the full watch history of ONE show, however long ago it was watched, for a show Chronicle already has.
    /// <paramref name="knownIds"/> is every external id the host holds for the show, keyed by source ("simkl", "tmdb", "imdb",
    /// "tvdb", ...) with the value exactly as stored; the provider matches the show in the user's own list by any of them and
    /// returns an empty list when it is not there (or when the service has no per-show data). Unlike
    /// <see cref="GetWatchHistoryAsync"/> there is no "since": the periodic sync only reports episodes watched after its last
    /// run, so a show added afterwards would never receive the episodes watched before it. Default: empty.
    /// </summary>
    Task<List<ImportedWatchEvent>> GetShowWatchHistoryAsync(
        IReadOnlyDictionary<string, string> knownIds,
        CancellationToken ct = default)
        => Task.FromResult(new List<ImportedWatchEvent>());

    /// <summary>Account-level facts (level, badges ...) kept whole beside the library. Default: none.</summary>
    Task<ImportedAccountInfo?> GetAccountInfoAsync(CancellationToken ct = default)
        => Task.FromResult<ImportedAccountInfo?>(null);

    Task<bool> HealthCheckAsync(CancellationToken ct = default);

    // ── Optional enrichment hooks ─────────────────────────────────────────────

    /// <summary>
    /// Returns cast and crew for a specific item the provider knows about.
    /// Called after stub creation to populate media_credits.
    /// Default: empty list (no credits data available from this provider).
    /// </summary>
    Task<List<ImportedCredit>> GetCreditsAsync(
        string externalId,
        string mediaType,
        CancellationToken ct = default)
        => Task.FromResult(new List<ImportedCredit>());

    /// <summary>
    /// Returns full item metadata used to create a stub MediaItem when Chronicle
    /// doesn't already know about this item.
    /// Default: null — stub will be created with title/year from the watch event only.
    /// </summary>
    Task<ImportedItemMetadata?> GetItemMetadataAsync(
        string externalId,
        string mediaType,
        CancellationToken ct = default)
        => Task.FromResult<ImportedItemMetadata?>(null);

    /// <summary>
    /// Returns updated OAuth settings (e.g. refreshed tokens) if the provider silently
    /// refreshed its access token since the last Configure() call.
    /// Chronicle calls this after each sync/import operation and persists any returned
    /// settings via MergeSettingsAsync so refreshed tokens survive the next restart.
    /// Default: null — no refresh occurred.
    /// </summary>
    IReadOnlyDictionary<string, string>? GetRefreshedSettings() => null;
}
