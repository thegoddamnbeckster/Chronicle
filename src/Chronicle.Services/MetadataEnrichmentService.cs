using System.Diagnostics;
using System.Text.Json;
using Chronicle.Core.Exceptions;
using PluginAuthException = Chronicle.Plugins.PluginAuthException;
using Chronicle.Core.Helpers;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using Chronicle.Services.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Chronicle.Services;

public class MetadataEnrichmentService(
    IServiceScopeFactory scopeFactory,
    IMetadataResolutionService resolutionService,
    IMovieCollectionService movieCollectionService,
    IMetadataUrlValidator urlValidator,
    IPersonResolutionService personResolutionService,
    ILogger<MetadataEnrichmentService> logger,
    EnrichmentStatsCache? statsCache = null,
    Func<TimeSpan, CancellationToken, Task>? pauseDelay = null) : IMetadataEnrichmentService
{
    // How a queue waits for a provider that stopped answering. A test hands in one that returns at once.
    private readonly Func<TimeSpan, CancellationToken, Task> _pauseDelay = pauseDelay ?? ((d, t) => Task.Delay(d, t));

    /// <summary>An item sent to the back of the queue this many times in one run is left for the next run instead.</summary>
    private const int MaxDeferrals = 3;

    /// <summary>This many different items paused in a row, with nothing answered in between: it is the connection, not an item.</summary>
    private const int ItemsThatMeanTheConnection = 3;

    /// <summary>
    /// What one run of a plugin's pending queue remembers: the items it has moved past for good (left Pending for the next run), the
    /// items it sent to the back of the queue, which items have paused since the provider last answered, and how long it has been
    /// waiting for a provider that was silent.
    /// </summary>
    private sealed class PassState
    {
        private readonly object _lock = new();
        private readonly HashSet<int> _skipped = [];
        private readonly HashSet<int> _deferred = [];
        private readonly Dictionary<int, int> _deferrals = [];
        private readonly Dictionary<int, DateTime> _holdUntil = [];
        private readonly HashSet<int> _pausedRows = [];
        private bool _answeredSincePromote;
        public TimeSpan OutageWaited;
        public TimeSpan QuotaWaited;     // waits the provider itself asked for, since it last answered
        public TimeSpan LastWait;        // the wait WaitForRecoveryAsync just took
        public int Waits;

        public bool IsSkipped(int rowId) { lock (_lock) return _skipped.Contains(rowId); }
        public void Skip(int rowId) { lock (_lock) { _skipped.Add(rowId); _deferred.Remove(rowId); } }
        public int[] SkippedSnapshot() { lock (_lock) return [.. _skipped]; }
        public int[] DeferredSnapshot() { lock (_lock) return [.. _deferred]; }
        public bool HasDeferred { get { lock (_lock) return _deferred.Count > 0; } }
        public bool AnsweredSincePromote { get { lock (_lock) return _answeredSincePromote; } }

        /// <summary>This item paused. Returns how many different items have paused since the provider last answered anything.</summary>
        public int AddPausedRow(int rowId) { lock (_lock) { _pausedRows.Add(rowId); return _pausedRows.Count; } }
        public int PausedRowCount { get { lock (_lock) return _pausedRows.Count; } }

        /// <summary>
        /// Sends the item to the back of the queue; the third time in one run it is left for the next run instead. When the provider said
        /// how long to wait, the item is not tried again before that.
        /// </summary>
        public void Defer(int rowId, TimeSpan? hold = null)
        {
            lock (_lock)
            {
                var n = _deferrals[rowId] = _deferrals.GetValueOrDefault(rowId) + 1;
                if (n >= MaxDeferrals) { _skipped.Add(rowId); _deferred.Remove(rowId); _holdUntil.Remove(rowId); return; }
                _deferred.Add(rowId);
                if (hold is { } h) _holdUntil[rowId] = DateTime.UtcNow + h; else _holdUntil.Remove(rowId);
            }
        }

        /// <summary>How long until the first of the items at the back of the queue may be tried again (zero when one already may).</summary>
        public TimeSpan EarliestRelease()
        {
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                var soonest = TimeSpan.Zero;
                var any = false;
                foreach (var id in _deferred)
                {
                    var left = _holdUntil.TryGetValue(id, out var until) ? until - now : TimeSpan.Zero;
                    if (left < TimeSpan.Zero) left = TimeSpan.Zero;
                    if (!any || left < soonest) { soonest = left; any = true; }
                }
                return soonest;
            }
        }

        /// <summary>
        /// The rest of the queue is done and the queue has waited <paramref name="waited"/>: the items at the back whose hold has ended come
        /// round again; the others stay at the back until theirs does.
        /// </summary>
        public void PromoteDeferred(TimeSpan waited)
        {
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                foreach (var id in _deferred.ToArray())
                {
                    var left = _holdUntil.TryGetValue(id, out var until) ? until - now : TimeSpan.Zero;
                    if (left <= waited + TimeSpan.FromSeconds(1)) { _deferred.Remove(id); _holdUntil.Remove(id); }
                }
                _answeredSincePromote = false;
            }
        }

        /// <summary>The provider answered something: it is up, and the outage clock restarts.</summary>
        public void NoteSuccess()
        {
            lock (_lock)
            {
                _pausedRows.Clear();
                _answeredSincePromote = true;
                OutageWaited = TimeSpan.Zero;
                QuotaWaited = TimeSpan.Zero;
                Waits = 0;
            }
        }
    }

    /// <summary>The wait the next pause would cost: a minute, then doubling, no single wait over fifteen minutes.</summary>
    private static TimeSpan NextBackoff(PassState st)
    {
        var first = Tunables.Seconds(Tunables.EnrichmentPauseWaitSeconds);
        var longest = Tunables.Minutes(Tunables.EnrichmentPauseWaitMaxMinutes);
        return TimeSpan.FromTicks(Math.Min((long)(first.Ticks * Math.Pow(2, Math.Min(st.Waits, 20))), longest.Ticks));
    }

    /// <summary>The longest time a provider asked us to wait (<c>Data["RetryAfter"]</c> on its exception: a TimeSpan or seconds), if it said.</summary>
    private static TimeSpan? RetryAfterOf(Exception ex)
    {
        if (!ex.Data.Contains("RetryAfter")) return null;
        return ex.Data["RetryAfter"] switch
        {
            TimeSpan t when t > TimeSpan.Zero => t,
            int n when n > 0 => TimeSpan.FromSeconds(n),
            long n when n > 0 => TimeSpan.FromSeconds(n),
            double n when n > 0 => TimeSpan.FromSeconds(n),
            _ => null,
        };
    }

    /// <summary>The longest a provider's own "try again after" is believed: past this the plain backoff and the outage allowance take over.</summary>
    private static readonly TimeSpan LongestRetryAfter = TimeSpan.FromHours(26);

    /// <summary>
    /// A provider that says how long to wait (a daily request allowance that has run out, a rate limit) is not down, it is out of requests.
    /// Those waits are taken in full and do not count toward the outage allowance; the run carries on the moment the provider is ready.
    /// Only a provider that has refused every request for this long, without one answer in between, ends the run (a revoked key, say).
    /// </summary>
    private static readonly TimeSpan QuotaPauseAllowance = TimeSpan.FromDays(7);

    /// <summary>
    /// The queue never stops because a provider did: it waits (a minute, then doubling, no single wait over fifteen minutes, or as long as
    /// the provider itself asked for) and carries on from where it was. A run can take days and that is fine; it ends when nothing is
    /// pending. A provider that is silent without saying why ends the run only after the whole outage allowance (twelve hours without
    /// one answer) and the schedule starts the next one, so nothing is lost; a provider that said how long it needs (its daily quota
    /// is used up) is waited for the whole time instead, however long, and never counts as an outage. Returns false when the
    /// relevant allowance is used up.
    /// </summary>
    private async Task<bool> WaitForRecoveryAsync(string pluginId, string why, PassState st, CancellationToken ct, TimeSpan? retryAfter = null)
    {
        var allowance = Tunables.Hours(Tunables.EnrichmentOutageHours);
        var providerAsked = retryAfter is { } a && a > TimeSpan.Zero;
        st.LastWait = TimeSpan.Zero;

        if (providerAsked ? st.QuotaWaited >= QuotaPauseAllowance : st.OutageWaited >= allowance)
        {
            logger.LogWarning(
                "EnrichPendingAsync: ending this run for plugin {PluginId} after waiting {Waited} without an answer ({Why}); the next scheduled run carries on with what is still pending",
                pluginId, providerAsked ? st.QuotaWaited : st.OutageWaited, why);
            return false;
        }

        var wait = NextBackoff(st);
        if (retryAfter is { } asked && asked > wait) wait = asked > LongestRetryAfter ? LongestRetryAfter : asked;   // never less than the provider asked
        if (providerAsked) st.QuotaWaited += wait;
        else { st.Waits++; st.OutageWaited += wait; }
        st.LastWait = wait;

        if (providerAsked)
            logger.LogInformation(
                "EnrichPendingAsync: plugin {PluginId} is out of requests ({Why}); pausing {Wait} until the provider is ready, then carrying on with the queue",
                pluginId, why, wait);
        else
            logger.LogInformation(
                "EnrichPendingAsync: plugin {PluginId} is held up ({Why}); waiting {Wait}, then carrying on with the queue (waited {Waited} so far; this run gives up only after {Allowance})",
                pluginId, why, wait, st.OutageWaited, allowance);
        await _pauseDelay(wait, ct);
        return true;
    }

    private enum PauseAction { RetryInPlace, SpinToEnd, EndRun }

    /// <summary>
    /// One item was held up (rate limit, no response). Three different items in a row with no answer in between mean the connection:
    /// the queue waits as long as it takes and probes again, one request per wait, not one per item. Otherwise it is this item: a
    /// short wait in place once; a second pause, or any wait longer than a few minutes (including a provider's own long "try again
    /// after"), sends the item to the back of the queue and carries on with the rest rather than sitting on it.
    /// </summary>
    private async Task<PauseAction> OnPauseAsync(string pluginId, int rowId, int pausesThisVisit, TimeSpan? retryAfter, PassState st, CancellationToken ct)
    {
        var rows = st.AddPausedRow(rowId);
        if (rows >= ItemsThatMeanTheConnection)
            return await WaitForRecoveryAsync(pluginId, "the provider is rate-limited or unreachable", st, ct, retryAfter)
                ? PauseAction.RetryInPlace : PauseAction.EndRun;

        var needed = retryAfter is { } asked && asked > NextBackoff(st) ? asked : NextBackoff(st);
        if (pausesThisVisit >= 2 || needed > Tunables.Minutes(Tunables.EnrichmentInPlaceWaitMinutes))
        {
            logger.LogInformation(
                "EnrichPendingAsync: plugin {PluginId} item row {RowId} is held up (wait would be {Wait}); sending it to the back of the queue and carrying on",
                pluginId, rowId, needed);
            st.Defer(rowId, retryAfter);
            return PauseAction.SpinToEnd;
        }

        return await WaitForRecoveryAsync(pluginId, "the provider is rate-limited or unreachable", st, ct, retryAfter)
            ? PauseAction.RetryInPlace : PauseAction.EndRun;
    }

    private static TimeSpan RetryWindow => Tunables.Hours(Tunables.EnrichmentRetryHours);
    private static readonly System.Text.Json.JsonSerializerOptions CaseInsensitiveOptions = new() { PropertyNameCaseInsensitive = true };

    // Camelcase options used when serialising MediaMetadata objects into metadata_json plugin
    // blobs.  MetadataResolutionService.FieldMap and MediaController._resolved reads all use
    // camelCase keys ("posterUrl", "title", …); using default options would produce PascalCase
    // ("PosterUrl") which TryGetProperty cannot find (case-sensitive).
    internal static readonly JsonSerializerOptions MetadataBlobOptions =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // Per-plugin semaphore: prevents two concurrent batch runs for the same plugin
    // (e.g. scheduled task + manual Run Now firing simultaneously).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim>
        _pluginLocks = new(StringComparer.OrdinalIgnoreCase);

    // ── Unified entry points ───────────────────────────────────────────────────

    public async Task EnrichItemAsync(
        int mediaItemId, string pluginId,
        EnrichmentOptions options, CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db       = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
        var registry = scope.ServiceProvider.GetRequiredService<IPluginRegistry>();

        var item = await db.MediaItems
            .Include(m => m.MediaType)
            .Include(m => m.Parent)
            .FirstOrDefaultAsync(m => m.Id == mediaItemId, ct);
        if (item is null) return;

        var provider = registry.GetMetadataProvider(pluginId);
        if (provider is null) return;

        var allProviders = registry.GetMetadataProviderEntries()
            .Select(e => (e.PluginId, (IMetadataProvider)e.Provider))
            .ToList();
        // Cross-ref seeding and SaveChangesAsync already happen inside EnrichItemCoreAsync.
        await EnrichItemCoreAsync(db, provider, pluginId, item, options, ct, allProviders);
    }

    public async Task EnrichItemAsync(
        int mediaItemId, EnrichmentOptions options, CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db       = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
        var registry = scope.ServiceProvider.GetRequiredService<IPluginRegistry>();

        var item = await db.MediaItems
            .Include(m => m.MediaType)
            .Include(m => m.Parent)
            .FirstOrDefaultAsync(m => m.Id == mediaItemId, ct);
        if (item is null) return;

        var allProviders = registry.GetMetadataProviderEntries()
            .Select(e => (e.PluginId, (IMetadataProvider)e.Provider))
            .ToList();
        var mediaTypeName = MediaTypeRegistry.ProviderName(item.MediaType?.Name ?? string.Empty);

        PluginRunStoppedException? stopped = null;
        foreach (var (pluginId, provider, _) in registry.GetMetadataProviderEntries())
        {
            ct.ThrowIfCancellationRequested();
            var supported = provider.GetSupportedMediaTypes()
                .Any(t => string.Equals(
                    MediaTypeRegistry.ProviderName(t.MediaTypeName), mediaTypeName,
                    StringComparison.OrdinalIgnoreCase));
            if (!supported) continue;

            try
            {
                // Cross-ref seeding and SaveChangesAsync already happen inside EnrichItemCoreAsync.
                await EnrichItemCoreAsync(db, provider, pluginId, item, options, ct, allProviders);
            }
            catch (OperationCanceledException) { throw; }
            catch (PluginRunStoppedException ex)
            {
                logger.LogInformation("EnrichItemAsync all-plugins: plugin {P} stopped at item {Id}: {Message}", pluginId, mediaItemId, ex.Message);
                stopped ??= ex;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "EnrichItemAsync all-plugins: plugin {P} failed for item {Id}", pluginId, mediaItemId);
            }
        }
        // A person who asked for this hears why part of it did not happen, once the other plugins have had their turn.
        if (stopped is not null && PluginCallContext.IsPersonStarted) throw stopped;
    }

    public async Task<IReadOnlyList<EnrichmentRecord>> GetEnrichmentRecordsAsync(
        int mediaItemId, CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db       = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
        var registry = scope.ServiceProvider.GetRequiredService<IPluginRegistry>();

        var rows = await db.MediaEnrichments
            .Where(e => e.MediaItemId == mediaItemId)
            .ToListAsync(ct);

        // Drop rows for a plugin that isn't currently loaded -- a row this old just means the
        // plugin was installed at some point in the past and later removed. Its DLL is gone, so
        // there's no branding/icon for it and nothing "Refresh" could ever call, but the row
        // itself was never cleaned up (uninstalling a plugin doesn't touch media_enrichment).
        // Without this filter the media detail page rendered a permanent, unrefreshable card
        // for it forever, showing whatever error it last failed with (e.g. "not configured")
        // as if that were live, current state. Confirmed live (2026-09-11): a "TheTVDB" card
        // kept appearing on every show despite that plugin not being installed in this
        // environment at all.
        return rows
            .Where(r => registry.GetMetadataProvider(r.PluginId) is not null)
            .Select(r => new EnrichmentRecord(
                r.PluginId, r.ExternalId, r.Status,
                r.LastCompletedAt, r.ErrorMessage, r.DiagnosticsJson))
            .ToList();
    }

    /// <summary>True while EnrichPendingAsync holds this plugin's lock, whichever caller started the pass.</summary>
    private bool IsEnrichmentRunning(string pluginId) =>
        _pluginLocks.TryGetValue(pluginId, out var sem) && sem.CurrentCount == 0;

    /// <summary>True when the exception (or one inside it) is SQLite saying the database is locked or busy.</summary>
    /// <summary>True when the media item no longer exists (checked after a failed save, on a fresh query).</summary>
    private static async Task<bool> ItemVanishedAsync(ChronicleDbContext db, int mediaItemId, CancellationToken ct) =>
        !await db.MediaItems.AsNoTracking().AnyAsync(m => m.Id == mediaItemId, ct);

    internal static bool IsDatabaseBusy(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is Microsoft.Data.Sqlite.SqliteException sqlite && sqlite.SqliteErrorCode is 5 or 6) return true;
            if (e.InnerException is null) break;
        }
        return false;
    }

    /// <summary>Forgets the changes a failed save left pending, so the next item's save does not try them again.</summary>
    private static void DiscardPendingChanges(ChronicleDbContext db)
    {
        foreach (var entry in db.ChangeTracker.Entries()
                     .Where(e => e.State is Microsoft.EntityFrameworkCore.EntityState.Added
                                 or Microsoft.EntityFrameworkCore.EntityState.Modified
                                 or Microsoft.EntityFrameworkCore.EntityState.Deleted)
                     .ToList())
            entry.State = Microsoft.EntityFrameworkCore.EntityState.Detached;
    }

    /// <summary>
    /// Runs one item again in its own context after the database was busy, waiting a little longer each time for
    /// the other writer to finish. Returns false if it was still busy after every try.
    /// </summary>
    private async Task<bool> RetryItemWhenDatabaseFreesAsync(
        string pluginId, IMetadataProvider provider, int enrichmentRowId,
        IReadOnlyList<(string PluginId, IMetadataProvider Provider)> allProviders, CancellationToken ct)
    {
        foreach (var wait in new[] { 5, 15, 45 })
        {
            await Task.Delay(TimeSpan.FromSeconds(wait), ct);
            try
            {
                await using var itemScope = scopeFactory.CreateAsyncScope();
                var itemDb = itemScope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
                var fresh = await itemDb.MediaEnrichments
                    .Include(x => x.MediaItem).ThenInclude(m => m!.MediaType)
                    .Include(x => x.MediaItem).ThenInclude(m => m!.Parent).ThenInclude(p => p!.Parent)
                    .FirstOrDefaultAsync(x => x.Id == enrichmentRowId, ct);
                if (fresh?.MediaItem is null) return true;                       // gone meanwhile: nothing to retry
                await EnrichItemCoreAsync(itemDb, provider, pluginId, fresh,
                    new EnrichmentOptions(EnrichmentMode.FillGaps, Cascade: false), ct, allProviders);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && IsDatabaseBusy(ex))
            {
                logger.LogWarning("EnrichPendingAsync: database still busy retrying enrichment row {RowId} for {PluginId}", enrichmentRowId, pluginId);
            }
        }
        return false;
    }

    // ── Background / batch operations ─────────────────────────────────────────
    public async Task EnrichPendingAsync(string pluginId, CancellationToken ct = default)
    {
        // Acquire the per-plugin lock. If another run is already in progress for this plugin,
        // skip immediately rather than queueing a duplicate batch.
        var sem = _pluginLocks.GetOrAdd(pluginId, _ => new SemaphoreSlim(1, 1));
        if (!await sem.WaitAsync(0, ct))
        {
            logger.LogDebug("EnrichPendingAsync skipped for {PluginId} — run already in progress", pluginId);
            return;
        }
        try
        {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
        var registry = scope.ServiceProvider.GetRequiredService<IPluginRegistry>();

        var provider = registry.GetMetadataProvider(pluginId);
        if (provider is null)
        {
            logger.LogWarning("Plugin {PluginId} not found in registry", pluginId);
            return;
        }

        // Plugin-declared, not hardcoded: only a plugin that says (via its own manifest.json)
        // it has no rate limiter of its own and can genuinely take concurrent requests gets
        // more than 1 -- see PluginManifest.MaxEnrichmentConcurrency's own doc for why a
        // plugin with a self-imposed limiter (e.g. Wikipedia) gains nothing from this.
        var itemConcurrency = ResolveItemConcurrency(
            (registry.GetLoadedPlugins() ?? []).Select(p => p.Manifest), pluginId);

        // Build a snapshot of all providers so stub creation can seed enrichment rows for every plugin.
        var allProviders = (registry.GetMetadataProviderEntries() ?? [])
            .Select(e => (e.PluginId, (IMetadataProvider)e.Provider))
            .ToList()
            .AsReadOnly();

        // Expand declared media types to all raw DB name variants so the filter can be
        // pushed into SQL. NormalizeMediaTypeName maps "movies"→"movie" and lowercases;
        // we invert that here so that a plugin declaring "movie" also matches the DB value
        // "movies" (and vice versa) without loading rows into memory to filter them.
        var supportedRawTypes = provider.GetSupportedMediaTypes()
            .SelectMany(t => MediaTypeRegistry.DatabaseNamesFor(t.MediaTypeName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Mark any Pending items whose media type this plugin doesn't support as Skipped
        // BEFORE the main loop below ever runs. These rows are permanently excluded by the
        // main loop's own WHERE clause (never eligible, no matter how many passes run), so
        // if this ran only after the loop (as it used to), the loop's own "no eligible rows
        // in this batch but Pending rows remain" retry-forever guard (below) would spin
        // indefinitely — anyRemainingPending stays true forever for a plugin with any
        // permanently-unsupported Pending rows (e.g. audiobooks queued against a movie/TV-only
        // provider), since those rows can never become eligible and the cleanup that would
        // clear them out was unreachable code after a loop that never exits.
        await MarkUnsupportedPendingAsSkippedAsync(db, pluginId, supportedRawTypes, ct);
        await RemoveCollectionContainersPendingAsync(db, pluginId, ct);
        await RemoveHierarchyUnsupportedPendingAsync(db, pluginId, provider, ct);
        await RemoveOrphanedRowsAsync(db, pluginId, ct);
        await RequeueSameWorkConflictsAsync(db, pluginId, ct);

        // Episodes this plugin enriched before it kept the air date go back into the same queue, so
        // this one pass refreshes them along with everything else that is missing.
        var requeued = await StaleEpisodeEnrichment.RequeueAsync(db, pluginId, ct);
        if (requeued > 0)
            logger.LogInformation(
                "EnrichPendingAsync: re-queued {Count} episode(s) for {PluginId} that were enriched before air dates were kept",
                requeued, pluginId);

        var cutoff = DateTime.UtcNow - RetryWindow;

        // Loop until no more eligible items remain.
        // Required for hierarchical content: pass 1 resolves shows, pass 2 seasons, pass 3 episodes.
        // The blocked-parent set is re-fetched on every pass so newly-completed parents unblock
        // their children in the next pass without waiting for a separate ID-list query per row.
        int passNumber = 0;
        int idleRetries = 0;
        var st = new PassState();
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            // Items this run has moved past (left Pending for the next run) are neither queried again nor allowed to hold their children
            // back. Items sent to the back of the queue are not queried until everything else has had its turn.
            var skippedIds = st.SkippedSnapshot();
            var notYetIds = skippedIds.Concat(st.DeferredSnapshot()).ToArray();

            // Pre-fetch the set of item IDs whose enrichment row is still Pending (not yet
            // attempted this run). Child items whose parent is in this set are deferred —
            // the parent gets processed first, then the child on the very next pass.
            //
            // We deliberately only block on Pending parents, NOT on Failed ones. Once a parent
            // has been attempted — even if it failed — its children are eligible immediately.
            // This means the entire hierarchy drains in a single run: level-0 items are tried
            // first (they have no parent and are always eligible), and as each level resolves
            // (Completed, Failed, NotFound, Exhausted), the next level unlocks. Children of
            // failed parents still get their own shot at matching via title/name search.
            //
            // The old behaviour (block on Failed-within-retryWindow too) caused tracks under
            // a failed album to sit blocked for 24 h per retry cycle, taking multiple daily
            // runs to fully drain a large music library.
            var blockedParentIds = (await db.MediaEnrichments
                .Where(e => e.PluginId == pluginId &&
                            e.Status == EnrichmentStatus.Pending && !skippedIds.Contains(e.Id))
                .Select(e => e.MediaItemId)
                .ToListAsync(ct))
                .ToHashSet();

            var rows = await db.MediaEnrichments
                .Include(x => x.MediaItem)
                    .ThenInclude(m => m!.MediaType)
                .Include(x => x.MediaItem)
                    .ThenInclude(m => m!.Parent)
                        .ThenInclude(p => p!.Parent)
                .Where(x => x.PluginId == pluginId && !notYetIds.Contains(x.Id) &&
                            (x.Status == EnrichmentStatus.Pending ||
                             (x.Status == EnrichmentStatus.Failed &&
                              (x.LastAttemptedAt == null || x.LastAttemptedAt < cutoff))) &&
                            // Restrict to supported media types in SQL.
                            (supportedRawTypes.Count == 0 ||
                             (x.MediaItem!.MediaType != null &&
                              supportedRawTypes.Contains(x.MediaItem!.MediaType!.Name))) &&
                            // A collection container can never be enriched the normal way (see
                            // RemoveCollectionContainersPendingAsync's own doc) -- checked
                            // here too, not just in that pre/post sweep, because a NEW collection
                            // can be created mid-run (EnsureCollectionStubsAsync, called from
                            // this same per-item loop for an unrelated movie) and seed a fresh
                            // Pending row that the sweep above already ran past this pass.
                            !db.MediaExternalIds.Any(e => e.MediaItemId == x.MediaItemId &&
                                                           e.ExternalId.StartsWith("collection:")) &&
                            // Same exclusion, second arm: a movie-shaped item with real children
                            // but no "collection:" id yet -- see GetCollectionContainerIdsForExclusionAsync's
                            // own doc for why the id-only check above misses these. Re-evaluated
                            // every pass (not precomputed) for the same reason as the arm above.
                            // HierarchyLevels == 1 (a FLAT type, e.g. movies) narrows this to a
                            // genuine collection container -- root-caused live (2026-09-28):
                            // "audiobooks" also carries SupportsCollections (for its own SERIES
                            // grouping) but is a 3-level Author->Series->Book type, so its level-0
                            // AUTHOR item was being caught by this same rule and never got its own
                            // Hardcover bio/photo enrichment just for having series children.
                            !(x.MediaItem!.HierarchyLevel == 0 &&
                              x.MediaItem!.MediaType != null && x.MediaItem!.MediaType!.SupportsCollections &&
                              x.MediaItem!.MediaType!.HierarchyLevels == 1 &&
                              db.MediaItems.Any(c => c.ParentId == x.MediaItemId)))
                .OrderBy(x => x.MediaItem!.HierarchyLevel)
                .Take(500)
                .ToListAsync(ct);

            // Defer children whose parent hasn't been attempted yet (still Pending).
            // Root items (ParentId == null) are always eligible.
            // Items whose parent has NO enrichment row at all are also eligible — the
            // parent simply doesn't need enrichment from this plugin.
            // Items whose parent was attempted but failed are also eligible — they get
            // their own shot rather than waiting for multiple daily retry cycles.
            rows = rows
                .Where(x => x.MediaItem!.ParentId == null ||
                             !blockedParentIds.Contains(x.MediaItem!.ParentId.Value))
                .ToList();

            if (rows.Count == 0)
            {
                // Re-verify there are genuinely no more Pending rows for this plugin before
                // exiting. Guards against a concurrent operation (file scanner, inbound sync,
                // or MovieCollectionService creating a new collection container) adding Pending
                // rows after the last pass's query but before it finished processing.
                // With blockedParentIds containing only Pending items and ordering by
                // HierarchyLevel, level-0 items (no parent) are always eligible — so the only
                // way rows.Count can be 0 here is if there truly are no Pending items left, or
                // if new rows were added concurrently right as the last pass completed.
                // If any Pending rows remain, do one more pass to catch them.
                // The rest of the queue is done: the items sent to the back come round again. If nothing at all was answered since they were
                // sent back it is the connection, so wait before the next go (one wait, then a go, not a go per item).
                if (st.HasDeferred)
                {
                    // Wait for what the provider asked for (an item's hold), and, if nothing at all was answered meanwhile, for the connection.
                    var hold = st.EarliestRelease();
                    var waited = TimeSpan.Zero;
                    if (hold > TimeSpan.Zero || !st.AnsweredSincePromote)
                    {
                        if (!await WaitForRecoveryAsync(pluginId, "the items left are being held up", st, ct, hold > TimeSpan.Zero ? hold : null))
                            break;
                        waited = st.LastWait;
                    }
                    st.PromoteDeferred(waited);
                    continue;
                }

                var anyRemainingPending = await db.MediaEnrichments
                    .AnyAsync(x => x.PluginId == pluginId &&
                                   x.Status == EnrichmentStatus.Pending && !skippedIds.Contains(x.Id), ct);
                if (!anyRemainingPending) break; // Truly done.

                // Pending rows exist yet nothing is eligible. A concurrent insert settles within a pass or two; if it
                // does not, these rows can never be picked up by this loop (root-caused live 2026-10-14: three Pending
                // rows whose media items had been deleted kept IMDb "Running" for over a day, one pass after another,
                // doing nothing). Stop and let the next run look again rather than spin.
                if (++idleRetries > 3)
                {
                    logger.LogWarning(
                        "EnrichPendingAsync: stopping for plugin {PluginId} -- Pending rows remain but none is eligible to run",
                        pluginId);
                    break;
                }
                // else: there are Pending rows — at least one more pass is warranted.
                // Increment passNumber so log output shows we're re-entering.
                passNumber++;
                logger.LogDebug(
                    "EnrichPendingAsync pass {Pass}: no eligible rows in this batch but Pending rows remain — " +
                    "retrying for newly-added or unblocked items for plugin {PluginId}",
                    passNumber, pluginId);
                continue;
            }

            passNumber++;
            idleRetries = 0;
            logger.LogInformation(
                "EnrichPendingAsync pass {Pass}: enriching {Count} items for plugin {PluginId} " +
                "(concurrency {Concurrency})",
                passNumber, rows.Count, pluginId, itemConcurrency);

            // Set when this run has to end: the provider stayed silent for the whole outage allowance, or the database stayed busy that long.
            // A pause alone no longer ends a run: the queue waits and carries on (WaitForRecoveryAsync).
            bool providerUnavailable = false;
            bool databaseBusy = false;

            if (itemConcurrency <= 1)
            {
                // Unchanged from before this feature existed -- every plugin that doesn't
                // declare max_enrichment_concurrency in its manifest still runs exactly this
                // strictly-sequential path, sharing the outer db/ChangeTracker as always.
                var consecutiveBusy = 0;
                foreach (var row in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    // Safe point: a higher-ranked job that cannot share the database (the backup, duplicate cleanup...)
                    // makes this one wait here, between items, until it is done. See TaskPriorityGate.
                    await TaskGate.CheckpointAsync(ct);
                    if (st.IsSkipped(row.Id)) continue;

                    var pauses = 0;
                    var again = true;
                    while (again)
                    {
                        again = false;   // one go at the item, unless the provider asks the queue to wait and try it again
                        try
                        {
                            // Cascade: false -- this loop already walks the full hierarchy itself via
                            // its own parent-then-child ordered passes, so recursing into cascade too
                            // would process every child twice.
                            await EnrichItemCoreAsync(db, provider, pluginId, row,
                                new EnrichmentOptions(EnrichmentMode.FillGaps, Cascade: false), ct, allProviders);
                            consecutiveBusy = 0;
                            st.NoteSuccess();
                        }
                        catch (ProviderUnavailableException held)
                        {
                            // The provider is rate-limited or unreachable. The queue does NOT stop: a short wait for one item, the back of the
                            // queue for an item held up longer, a patient wait only when the whole connection is down (OnPauseAsync).
                            switch (await OnPauseAsync(pluginId, row.Id, ++pauses, held.RetryAfter, st, ct))
                            {
                                case PauseAction.RetryInPlace: again = true; break;
                                case PauseAction.EndRun: providerUnavailable = true; break;
                                // SpinToEnd: on to the next item
                            }
                        }
                        catch (DbUpdateException ex) when (!IsDatabaseBusy(ex))
                        {
                            // The item may have been merged into another or deleted while this run held it in memory (the duplicate cleanup runs
                            // ahead of the plugin tasks, and this one paused behind it): then there is nothing to save for it, and on to the next.
                            DiscardPendingChanges(db);
                            if (await ItemVanishedAsync(db, row.MediaItemId, ct))
                                logger.LogInformation(
                                    "EnrichPendingAsync: item {ItemId} no longer exists (merged or deleted meanwhile); skipped for plugin {PluginId}",
                                    row.MediaItemId, pluginId);
                            else
                            {
                                // Some other failed save. That is this item's problem, not the queue's: it is left for the next run and the run goes on
                                // (this used to end the plugin's whole run).
                                logger.LogError(ex,
                                    "EnrichPendingAsync: saving item {ItemId} failed for plugin {PluginId}; moving on to the next item",
                                    row.MediaItemId, pluginId);
                                st.Skip(row.Id);
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException && IsDatabaseBusy(ex))
                        {
                            // SQLite has one writer at a time and gave up waiting for it (the nightly tasks all start
                            // together). That says nothing about this item, and used to end the plugin's whole pass --
                            // MusicBrainz and TheAudioDB showed "Failed" nightly with tens of thousands still pending.
                            // The failed save is thrown away (a failed SaveChanges leaves its changes pending, and the
                            // next item's save would try them again), the item is retried once the other writer has had
                            // time to finish; a database that stays busy makes the queue wait and carry on.
                            DiscardPendingChanges(db);
                            if (await RetryItemWhenDatabaseFreesAsync(pluginId, provider, row.Id, allProviders, ct))
                            {
                                consecutiveBusy = 0;
                                st.NoteSuccess();
                            }
                            else if (++consecutiveBusy >= 3)
                            {
                                if (await WaitForRecoveryAsync(pluginId, "the database stayed busy", st, ct)) consecutiveBusy = 0;
                                else databaseBusy = true;
                            }
                        }
                        catch (PluginRunStoppedException) { throw; }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // Nothing one item does may stop the queue. Whatever this was, it is the item's problem: log it, throw away what it
                            // left half-done, leave it for the next run and go on to the next item.
                            DiscardPendingChanges(db);
                            logger.LogError(ex,
                                "EnrichPendingAsync: item {ItemId} failed unexpectedly for plugin {PluginId}; moving on to the next item",
                                row.MediaItemId, pluginId);
                            st.Skip(row.Id);
                        }
                    }
                    if (providerUnavailable || databaseBusy) break;
                }
            }
            else
            {
                // EF Core's DbContext is not thread-safe, so each concurrent worker gets its
                // own scope/DbContext (and re-fetches its own row through it -- `row` as loaded
                // above is tracked by the OUTER db, not safe to hand to a different context)
                // rather than sharing the outer `db` used for this pass's own queries.
                var gate = new SemaphoreSlim(itemConcurrency);
                var providerPaused = false;
                var succeededInPass = false;
                TimeSpan? providerAsked = null;     // the longest "try again after" any worker was given this pass
                var pauseLock = new object();
                var tasks = rows.Select(async row =>
                {
                    await gate.WaitAsync(ct);
                    try
                    {
                        if (st.IsSkipped(row.Id)) return;
                        await TaskGate.CheckpointAsync(ct);
                        await using var itemScope = scopeFactory.CreateAsyncScope();
                        var itemDb = itemScope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
                        var freshRow = await itemDb.MediaEnrichments
                            .Include(x => x.MediaItem)
                                .ThenInclude(m => m!.MediaType)
                            .Include(x => x.MediaItem)
                                .ThenInclude(m => m!.Parent)
                                    .ThenInclude(p => p!.Parent)
                            .FirstOrDefaultAsync(x => x.Id == row.Id, ct);
                        // Row (or its MediaItem) could have been deleted/merged concurrently
                        // between the outer query above and this re-fetch -- skip, not an error.
                        if (freshRow?.MediaItem is null) return;

                        await EnrichItemCoreAsync(itemDb, provider, pluginId, freshRow,
                            new EnrichmentOptions(EnrichmentMode.FillGaps, Cascade: false), ct, allProviders);
                        succeededInPass = true;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (PluginRunStoppedException) { throw; }
                    catch (ProviderUnavailableException held)
                    {
                        // Benign race if more than one concurrent worker hits this in the same instant: they agree on the outcome.
                        // The item goes to the back of the queue; whether it is the item or the connection is decided after the pass.
                        providerPaused = true;
                        st.AddPausedRow(row.Id);
                        st.Defer(row.Id, held.RetryAfter);
                        if (held.RetryAfter is { } asked)
                            lock (pauseLock) providerAsked = providerAsked is { } soFar && soFar >= asked ? soFar : asked;   // the longest ask
                    }
                    catch (Exception ex)
                    {
                        // Matches EnrichItemCoreLockedAsync's own per-item failure handling --
                        // one item's exception must not take down the other in-flight workers
                        // or the rest of this run: it is left for the next run and the queue goes on.
                        logger.LogWarning(ex,
                            "EnrichPendingAsync (concurrent): item {ItemId} failed for plugin {PluginId}; moving on to the next item",
                            row.MediaItemId, pluginId);
                        st.Skip(row.Id);
                    }
                    finally
                    {
                        gate.Release();
                    }
                });
                await Task.WhenAll(tasks);

                if (succeededInPass) st.NoteSuccess();
                else if (providerPaused && st.PausedRowCount >= ItemsThatMeanTheConnection &&
                         !await WaitForRecoveryAsync(pluginId, "the provider is rate-limited or unreachable", st, ct, providerAsked))
                    providerUnavailable = true;
            }

            // All items in this pass have been saved. Clear the change tracker so that
            // the next pass's ToListAsync starts with a clean slate — otherwise tracked
            // entities accumulate across passes (and across all items in each pass),
            // causing SaveChangesAsync to scan an ever-growing set of tracked objects.
            // For a 38k-item music library processed in 3 passes this would otherwise
            // hold ~114k entities in memory by the time the last pass completes.
            db.ChangeTracker.Clear();

            if (databaseBusy) break;

            if (providerUnavailable)
            {
                // The provider stayed silent for the whole outage allowance (WaitForRecoveryAsync has already said so). The next scheduled
                // run for this plugin picks these rows back up; nothing was marked Failed/Exhausted, so nothing was lost.
                logger.LogInformation(
                    "EnrichPendingAsync: ending this run for plugin {PluginId} — the provider never came back within the allowance",
                    pluginId);
                break;
            }
        }

        // ── Post-run diagnostics and cleanup ─────────────────────────────────────

        // Safety net: catch any item whose media type changed (e.g. via Change Type) to
        // something this plugin doesn't support while this run was in progress. The real
        // guard against the infinite-loop case is the identical call before the main loop.
        await MarkUnsupportedPendingAsSkippedAsync(db, pluginId, supportedRawTypes, ct);
        await RemoveCollectionContainersPendingAsync(db, pluginId, ct);
        await RemoveHierarchyUnsupportedPendingAsync(db, pluginId, provider, ct);

        // 2. Diagnostic summary — log how many items are still Pending after the run
        //    and break them down by reason so the cause is visible in logs.
        var stillPending = await db.MediaEnrichments
            .Where(x => x.PluginId == pluginId && x.Status == EnrichmentStatus.Pending)
            .CountAsync(ct);

        if (stillPending > 0)
        {
            // Parent still unresolved (Pending or Failed within the retry window) — expected,
            // those items will become eligible once the parent is retried.
            var parentBlocked = await db.MediaEnrichments
                .Where(x => x.PluginId == pluginId &&
                            x.Status == EnrichmentStatus.Pending &&
                            x.MediaItem!.ParentId != null &&
                            db.MediaEnrichments.Any(p =>
                                p.MediaItemId == x.MediaItem!.ParentId &&
                                p.PluginId == pluginId &&
                                p.Status != EnrichmentStatus.Completed &&
                                p.Status != EnrichmentStatus.NotFound  &&
                                p.Status != EnrichmentStatus.Exhausted &&
                                p.Status != EnrichmentStatus.Skipped))
                .CountAsync(ct);

            logger.LogInformation(
                "EnrichPendingAsync complete for {PluginId}: {Passes} pass(es), " +
                "{StillPending} items still Pending " +
                "({ParentBlocked} waiting for parent to resolve, {Other} other — check enrichment drill-down)",
                pluginId, passNumber, stillPending, parentBlocked, stillPending - parentBlocked);
        }
        else if (passNumber > 0)
        {
            logger.LogInformation(
                "EnrichPendingAsync complete for {PluginId}: {Passes} pass(es), all items resolved",
                pluginId, passNumber);
        }
        else
        {
            logger.LogDebug("EnrichPendingAsync: no eligible items for plugin {PluginId}", pluginId);
        }
        } // end try
        catch (PluginRunStoppedException ex) when (!PluginCallContext.IsPersonStarted)
        {
            // Nobody asked for this run, so there is nobody to tell: the items stay pending.
            logger.LogInformation("EnrichPendingAsync for {PluginId} ended by the plugin: {Message}", pluginId, ex.Message);
        }
        finally { sem.Release(); }
    }

    public async Task ResyncAllForPluginAsync(string pluginId, CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();

        await using var registryScope = scopeFactory.CreateAsyncScope();
        var registry = registryScope.ServiceProvider.GetRequiredService<IPluginRegistry>();
        var provider = registry.GetMetadataProvider(pluginId);
        var supportedTypes = provider?.GetSupportedMediaTypes()
            .Select(t => MediaTypeRegistry.ProviderName(t.MediaTypeName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var libraryItemIds = await db.UserLibraries
            .Select(ul => ul.MediaItemId)
            .Distinct()
            .ToListAsync(ct);

        var rootItems = await db.MediaItems
            .Include(m => m.MediaType)
            .Where(m => libraryItemIds.Contains(m.Id) && m.HierarchyLevel == 0)
            .ToListAsync(ct);

        var rootIds = supportedTypes is { Count: > 0 }
            ? rootItems
                .Where(m => supportedTypes.Contains(MediaTypeRegistry.ProviderName(m.MediaType?.Name ?? string.Empty)))
                .Select(m => m.Id)
                .ToList()
            : rootItems.Select(m => m.Id).ToList();

        logger.LogInformation(
            "ResyncAllForPlugin {PluginId}: force-refreshing {Count} root items",
            pluginId, rootIds.Count);

        // The same rule as the pending queue: a problem item is moved past, a provider that stops answering is waited for, and a resync
        // never starts over from the first item because one call failed (it used to end at the first pause).
        var st = new PassState();
        var queue = new Queue<int>(rootIds);
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var id = queue.Dequeue();
            var pauses = 0;
            var again = true;
            while (again)
            {
                again = false;
                try
                {
                    await EnrichItemAsync(id, pluginId, new EnrichmentOptions(EnrichmentMode.Force, Cascade: true), ct);
                    st.NoteSuccess();
                }
                catch (ProviderUnavailableException held)
                {
                    switch (await OnPauseAsync(pluginId, id, ++pauses, held.RetryAfter, st, ct))
                    {
                        case PauseAction.RetryInPlace: again = true; break;
                        case PauseAction.EndRun: return;
                        case PauseAction.SpinToEnd:
                            // Back of the queue; the third time it is left for the next resync.
                            if (!st.IsSkipped(id)) queue.Enqueue(id);
                            else logger.LogWarning("ResyncAllForPlugin {PluginId}: item {ItemId} kept being held up; left for the next resync", pluginId, id);
                            break;
                    }
                }
                catch (PluginRunStoppedException ex) when (!PluginCallContext.IsPersonStarted)
                {
                    logger.LogInformation("ResyncAllForPlugin {PluginId} ended by the plugin: {Message}", pluginId, ex.Message);
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not PluginRunStoppedException)
                {
                    logger.LogError(ex, "ResyncAllForPlugin {PluginId}: item {ItemId} failed; moving on to the next item", pluginId, id);
                }
            }
        }
    }

    public async Task EnrichAllAsync(CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<IPluginRegistry>();
        var pluginIds = registry.GetMetadataProviderEntries().Select(e => e.PluginId).ToList();
        PluginRunStoppedException? stopped = null;
        foreach (var id in pluginIds)
        {
            ct.ThrowIfCancellationRequested();
            try { await EnrichPendingAsync(id, ct); }
            catch (PluginRunStoppedException ex) { stopped ??= ex; }   // one plugin's run ending says nothing about the others
        }
        if (stopped is not null) throw stopped;
    }

    public async Task SeedEnrichmentRowsFromExternalIdsAsync(CancellationToken ct = default)
    {
        await using var svc = scopeFactory.CreateAsyncScope();
        var db = svc.ServiceProvider.GetRequiredService<ChronicleDbContext>();

        // Build a short-suffix → canonical-plugin-id map from installed plugins.
        // Handles both old short-form sources ("musicbrainz") and new full-form
        // ("chronicle.plugin.musicbrainz") that may appear in media_external_ids.Source.
        var installedPluginIds = await db.Plugins
            .Where(p => p.IsEnabled)
            .Select(p => p.PluginId)
            .ToListAsync(ct);

        var shortToFull = installedPluginIds
            .GroupBy(pid => PluginIdHelper.ToSource(pid), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        string CanonicalPluginId(string source)
        {
            // Already a full canonical ID (present in installed list verbatim)
            if (installedPluginIds.Contains(source, StringComparer.OrdinalIgnoreCase))
                return source;
            // Try mapping short suffix → full ID
            var suffix = PluginIdHelper.ToSource(source);
            return shortToFull.GetValueOrDefault(suffix, source);
        }

        // ── Startup cleanup: remove Skipped rows for unsupported media types ─────────────
        // These accumulate when enrichment runs against an item whose type the plugin doesn't
        // support. The enrichment service writes the exact message below when it skips; we
        // use that as a reliable discriminator so this cleanup doesn't depend on the plugin
        // registry being fully loaded yet (plugins load asynchronously after startup seeding).
        var staleSkipped = await db.MediaEnrichments
            .Where(me => me.Status == EnrichmentStatus.Skipped
                      && me.ErrorMessage != null
                      && me.ErrorMessage.Contains("is not supported by plugin"))
            .ToListAsync(ct);
        if (staleSkipped.Count > 0)
        {
            db.MediaEnrichments.RemoveRange(staleSkipped);
            await db.SaveChangesAsync(ct);
            logger.LogInformation(
                "SeedEnrichmentRows: pruned {Count} Skipped rows for unsupported media types",
                staleSkipped.Count);
        }

        // NOTE: there used to be a second cleanup pass here that deleted enrichment rows for
        // "import provider" plugins (SIMKL, Trakt) whenever an item had no external ID from
        // that plugin yet, on the premise that "those plugins can only enrich items they
        // already know about." That premise is false for any import provider that ALSO
        // implements IMetadataProvider with a real SearchAsync (Trakt and SIMKL both do — they
        // search by title against their own catalogs, exactly like TMDB) — Phase 3 below
        // already has the single correct rule for exactly this ("combined plugins get
        // title-search enrichment same as any metadata provider"). Having both meant every
        // restart deleted a batch of rows here and Phase 3 immediately recreated the identical
        // batch — pure wasted work, re-litigating the same decision in two places that
        // disagreed. Phase 3's inclusion rule is now the only place that decision is made.
        var pluginRegistry = svc.ServiceProvider
            .GetRequiredService<Chronicle.Services.Plugins.IPluginRegistry>();

        // Build plugin → supported media type names map for Phase 1 type filtering.
        // This prevents creating enrichment rows for items whose type the plugin doesn't
        // support (e.g. TMDB rows for music items that happen to have a stale tmdb ExternalId).
        var pluginSupportedTypes = pluginRegistry
            .GetMetadataProviderEntries()
            .ToDictionary(
                e => e.PluginId,
                e => e.Provider.GetSupportedMediaTypes()
                         .Select(t => MediaTypeRegistry.ProviderName(t.MediaTypeName))
                         .ToHashSet(StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);

        // Every existing (item, plugin) pair, for deduplication -- as compact numeric keys, streamed. This used to materialise all
        // 1.5M rows into a list of anonymous objects and then a hash set of (int, lower-cased string) tuples: ~150 MB and a
        // string per row, on every startup.
        var enrichmentSet = await LoadEnrichmentKeysAsync(db, ct);

        // Candidates: external IDs mapped to canonical plugin IDs, deduplicated.
        // Filter to known plugin sources in SQL to avoid loading the entire table.
        var knownSources = shortToFull.Keys.ToList();
        var candidates = (await db.Set<MediaExternalId>()
            .Where(mei => mei.ExternalId != "__suppress__" && knownSources.Contains(mei.Source))
            .ToListAsync(ct))
            .Select(mei => (MediaItemId: mei.MediaItemId,
                            PluginId:    CanonicalPluginId(mei.Source),
                            ExternalId:  mei.ExternalId))
            // Skip collection-container ExternalIds — those are metadata about a container,
            // not an identifier for a media item to enrich. Enriching containers as movies
            // causes wrong title matches and bad re-parenting of real movies into unrelated containers.
            .Where(c => !c.ExternalId.StartsWith("collection:", StringComparison.OrdinalIgnoreCase))
            .Where(c => !enrichmentSet.Contains(c.MediaItemId, c.PluginId))
            .GroupBy(c => (c.MediaItemId, c.PluginId))   // dedup same item+plugin
            .Select(g => g.First())
            .ToList();

        if (candidates.Count == 0) return;

        // Load MetadataJson and media type names for all affected items, chunked to stay
        // under SQLite's SQLITE_LIMIT_VARIABLE_NUMBER=999 limit.
        var itemIds = candidates.Select(c => c.MediaItemId).Distinct().ToList();
        var metadataByItem  = new Dictionary<int, string?>(itemIds.Count);
        var mediaTypeByItem = new Dictionary<int, string>(itemIds.Count);
        var levelByItem     = new Dictionary<int, int>(itemIds.Count);
        foreach (var chunk in itemIds.Chunk(500))
        {
            var chunkData = await db.MediaItems
                .Include(mi => mi.MediaType)
                .Where(mi => chunk.Contains(mi.Id))
                .Select(mi => new { mi.Id, mi.MetadataJson, TypeName = mi.MediaType!.Name, mi.HierarchyLevel })
                .ToListAsync(ct);
            foreach (var row in chunkData)
            {
                metadataByItem[row.Id]  = row.MetadataJson;
                mediaTypeByItem[row.Id] = row.TypeName;
                levelByItem[row.Id]     = row.HierarchyLevel;
            }
        }

        // For each candidate: Completed if plugin data is intact in MetadataJson,
        // Pending if data is absent (wiped by re-scan) so it re-enriches automatically.
        // Skip candidates whose item type is not supported by the plugin — this prevents
        // stale ExternalIds (e.g. a tmdb source on a music item) from creating useless rows.
        // The same exclusions Phase 3b prunes by (and Phase 3 honours): a collection container, or a hierarchy level the plugin
        // declares empty, never has a queued row. Phase 1 did not know them, so every restart it created ~11,000 Pending rows
        // that Phase 3b deleted again a minute later -- 22,000 writes into a 1.5M-row table, with the write lock held.
        var collectionContainerIdsForSeed = await GetCollectionContainerIdsForExclusionAsync(db, ct);
        // TryAdd, not ToDictionary: a plugin may carry more than one provider under its one id, and a duplicate key must not stop startup.
        var emptyLevelsByPlugin = new Dictionary<string, Dictionary<string, HashSet<int>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in pluginRegistry.GetMetadataProviderEntries())
            emptyLevelsByPlugin.TryAdd(entry.PluginId, BuildEmptyLevelsByRawType(entry.Provider));

        int completedCount = 0, pendingCount = 0;
        var toAdd = new List<MediaItemEnrichment>(candidates.Count);
        foreach (var (mediaItemId, pluginId, externalId) in candidates)
        {
            // Fail closed, not open: only proceed on positive proof the plugin supports this
            // item's type. If the plugin isn't currently registered (declares zero types —
            // e.g. this ran before the plugin registry finished loading) or the item's type
            // can't be resolved, skip rather than assume it's fine — the previous "only skip
            // on positive proof of MISmatch" version silently let every candidate through
            // whenever the registry lookup failed for any reason, which is exactly how stale
            // media_external_ids rows (e.g. a music track's stray SIMKL ID) kept resurrecting
            // mismatched-type enrichment rows on every restart.
            if (!pluginSupportedTypes.TryGetValue(pluginId, out var supportedForPlugin)
                || supportedForPlugin.Count == 0)
                continue;
            if (!mediaTypeByItem.TryGetValue(mediaItemId, out var itemType))
                continue;
            if (!supportedForPlugin.Contains(MediaTypeRegistry.ProviderName(itemType)))
                continue;   // plugin doesn't support this item's type — skip

            var json   = metadataByItem.GetValueOrDefault(mediaItemId);
            var status = HasPluginDataInJson(json, pluginId)
                ? EnrichmentStatus.Completed
                : EnrichmentStatus.Pending;

            // Only a would-be Pending row is subject to the exclusions (Phase 3b prunes only Pending ones).
            if (status == EnrichmentStatus.Pending)
            {
                if (collectionContainerIdsForSeed.Contains(mediaItemId)) continue;
                if (emptyLevelsByPlugin.TryGetValue(pluginId, out var emptyLevels)
                    && emptyLevels.TryGetValue(itemType, out var emptyAtLevels)
                    && levelByItem.TryGetValue(mediaItemId, out var level)
                    && emptyAtLevels.Contains(level))
                    continue;
            }

            if (status == EnrichmentStatus.Completed) completedCount++;
            else                                       pendingCount++;

            toAdd.Add(new MediaItemEnrichment
            {
                MediaItemId = mediaItemId,
                PluginId    = pluginId,
                ExternalId  = externalId,
                Status      = status,
                RetryCount  = 0,
                MaxRetries  = 3,
            });
        }

        if (toAdd.Count > 0)
        {
            db.MediaEnrichments.AddRange(toAdd);
            await db.SaveChangesAsync(ct);
            logger.LogInformation(
                "SeedEnrichmentRows: created {Completed} Completed + {Pending} Pending rows from media_external_ids",
                completedCount, pendingCount);
        }

        // ── Phase 2: reset "stuck" rows ───────────────────────────────────────
        // Completed or Exhausted rows where MetadataJson has no plugin data are
        // broken — either they were seeded incorrectly or data was wiped and the
        // row was never cleared. Reset them to Pending so they re-enrich on the
        // next background pass.
        //
        // NotFound is intentionally EXCLUDED: it is a valid terminal state meaning
        // "the provider was reached but returned no matching result".  Resetting
        // NotFound rows here would create an infinite loop — the provider would
        // return NotFound again, the startup reset would fire again, ad infinitum.
        // Users can manually reset NotFound rows from the Enrichment drill-down page.
        // Paged and projected: this used to load EVERY Completed/Exhausted row (686,000) together with its media item and the
        // item's whole MetadataJson (avg 10 KB, ~4 GB of text, doubled as UTF-16) into the change tracker at once, on every
        // startup. A page at a time, only the id, plugin and JSON, nothing tracked; only the ids to reset are kept.
        var resetIds = new List<int>();
        var lastEnrichmentId = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await db.MediaEnrichments.AsNoTracking()
                .Where(me => me.Id > lastEnrichmentId &&
                             (me.Status == EnrichmentStatus.Completed || me.Status == EnrichmentStatus.Exhausted))
                .OrderBy(me => me.Id)
                .Take(1000)
                .Select(me => new { me.Id, me.PluginId, Json = me.MediaItem != null ? me.MediaItem.MetadataJson : null })
                .ToListAsync(ct);
            if (page.Count == 0) break;
            lastEnrichmentId = page[^1].Id;
            resetIds.AddRange(page.Where(r => !HasPluginDataInJson(r.Json, r.PluginId)).Select(r => r.Id));
        }

        int resetCount = 0;
        foreach (var chunk in resetIds.Chunk(500))
        {
            var rows = await db.MediaEnrichments.Where(me => chunk.Contains(me.Id)).ToListAsync(ct);
            foreach (var row in rows)
            {
                row.Status       = EnrichmentStatus.Pending;
                row.RetryCount   = 0;
                row.ErrorMessage = null;
                resetCount++;
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        if (resetCount > 0)
        {
            logger.LogInformation(
                "SeedEnrichmentRows: reset {Count} Completed/Exhausted rows with no plugin data to Pending",
                resetCount);
        }

        // ── Phase 3: seed missing enrichment rows for supported types ─────────────
        // When a new plugin is installed (or a plugin adds support for a new media type),
        // existing items of that type have no enrichment row for the plugin.
        // This pass creates Pending rows so the background enrichment service picks them up.
        // Critically, this also fixes fan edit items that had their enrichment rows deleted
        // by ChangeTypeAsync before the row-seeding fix was in place.
        //
        // Only plugins registered as IMetadataProvider (from GetMetadataProviderEntries) are
        // included here. Import-only plugins (Trakt, SIMKL) implement IImportProvider with
        // enrichment hooks but do NOT appear in GetMetadataProviderEntries, so they are
        // naturally excluded. A combined plugin (e.g. Hardcover) that implements both
        // IImportProvider and IMetadataProvider IS included — it can enrich any item by
        // title search, just like a pure metadata provider.
        var pluginEntries = pluginRegistry.GetMetadataProviderEntries().ToList();

        if (pluginEntries.Count > 0)
        {
            // Load items with their media type names
            var allItems = await db.MediaItems
                .Include(m => m.MediaType)
                .Where(m => m.MediaType != null)
                .Select(m => new { m.Id, TypeName = m.MediaType!.Name, m.HierarchyLevel })
                .ToListAsync(ct);

            var itemTypeMap = allItems.ToDictionary(i => i.Id, i => i.TypeName);
            var itemLevelMap = allItems.ToDictionary(i => i.Id, i => i.HierarchyLevel);

            // Same two exclusions RemoveHierarchyUnsupportedPendingAsync/
            // RemoveCollectionContainersPendingAsync apply inside EnrichPendingAsync's own pass
            // -- needed here too because this method runs on every API startup (PluginHostService),
            // and used to recreate exactly the rows those two methods had just removed, undoing
            // that fix every single restart instead of once.
            var collectionContainerIds = collectionContainerIdsForSeed;

            // ── Phase 3b: prune Pending rows for unsupported type/plugin pairs ─────
            // Pending rows for types a plugin doesn't support will always be Skipped
            // when the enrichment service picks them up — delete them proactively now
            // that we have the full plugin registry loaded. This catches rows seeded
            // by old code before the type-filter was enforced. Also prunes rows for a
            // collection container or a hierarchy level the plugin declared empty --
            // same rows EnrichPendingAsync's own cleanup removes, caught here too so a
            // backlog Phase 3 previously recreated doesn't have to wait for that plugin's
            // next enrichment pass to be cleaned up.
            int phase3bDeletedTotal = 0;
            foreach (var (pluginId, provider, _) in pluginEntries)
            {
                var supportedTypes = provider.GetSupportedMediaTypes()
                    .Select(t => MediaTypeRegistry.ProviderName(t.MediaTypeName))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var emptyLevelsByRawType = BuildEmptyLevelsByRawType(provider);

                var pendingForPlugin = await db.MediaEnrichments
                    .Where(me => me.PluginId == pluginId && me.Status == EnrichmentStatus.Pending)
                    .ToListAsync(ct);

                var toDelete = pendingForPlugin
                    .Where(me =>
                    {
                        if (!itemTypeMap.TryGetValue(me.MediaItemId, out var typeName)) return false;
                        if (!supportedTypes.Contains(MediaTypeRegistry.ProviderName(typeName))) return true;
                        if (collectionContainerIds.Contains(me.MediaItemId)) return true;
                        return emptyLevelsByRawType.TryGetValue(typeName, out var emptyLevels)
                               && itemLevelMap.TryGetValue(me.MediaItemId, out var level)
                               && emptyLevels.Contains(level);
                    })
                    .ToList();

                if (toDelete.Count > 0)
                {
                    db.MediaEnrichments.RemoveRange(toDelete);
                    phase3bDeletedTotal += toDelete.Count;
                }
            }
            if (phase3bDeletedTotal > 0)
            {
                await db.SaveChangesAsync(ct);
                logger.LogInformation(
                    "SeedEnrichmentRows Phase 3b: pruned {Count} stale Pending rows (unsupported media " +
                    "type, collection container, or plugin-declared-empty hierarchy level)",
                    phase3bDeletedTotal);
            }

            // Existing enrichment rows (as a set for O(1) lookup) — re-read after pruning
            var existingRows = await LoadEnrichmentKeysAsync(db, ct);

            var phase3ToAdd = new List<MediaItemEnrichment>();
            foreach (var (pluginId, provider, _) in pluginEntries)
            {
                var supportedTypes = provider.GetSupportedMediaTypes()
                    .Select(t => MediaTypeRegistry.ProviderName(t.MediaTypeName))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var emptyLevelsByRawType = BuildEmptyLevelsByRawType(provider);

                // Whether the plugin supports a type is decided once per type, not once per item (this loop is plugins x items:
                // ~20 x 800,000 iterations, each used to normalise the type name and lower-case the plugin id into new strings).
                var supportsType = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in allItems)
                {
                    if (!supportsType.TryGetValue(item.TypeName, out var supported))
                        supportsType[item.TypeName] = supported = supportedTypes.Contains(MediaTypeRegistry.ProviderName(item.TypeName));
                    if (!supported)
                        continue;
                    if (collectionContainerIds.Contains(item.Id))
                        continue;
                    if (emptyLevelsByRawType.TryGetValue(item.TypeName, out var emptyLevels)
                        && emptyLevels.Contains(item.HierarchyLevel))
                        continue;
                    if (existingRows.Contains(item.Id, pluginId))
                        continue;

                    phase3ToAdd.Add(new MediaItemEnrichment
                    {
                        MediaItemId = item.Id,
                        PluginId    = pluginId,
                        Status      = EnrichmentStatus.Pending,
                        MaxRetries  = 3,
                    });
                    existingRows.Add(item.Id, pluginId); // prevent dups within this pass
                }
            }

            if (phase3ToAdd.Count > 0)
            {
                db.MediaEnrichments.AddRange(phase3ToAdd);
                await db.SaveChangesAsync(ct);
                logger.LogInformation(
                    "SeedEnrichmentRows Phase 3: created {Count} missing Pending rows for newly-supported items",
                    phase3ToAdd.Count);
            }
        }
    }

    /// <summary>
    /// Returns true if <paramref name="json"/> contains a top-level property for the given plugin.
    /// Checks both the full plugin ID (e.g. "chronicle.plugin.musicbrainz") and the short suffix
    /// ("musicbrainz") to handle data written by older code versions.
    /// </summary>
    internal static bool HasPluginDataInJson(string? json, string pluginId)
    {
        if (string.IsNullOrEmpty(json)) return false;
        // Also the short-form key written by older code (e.g. "musicbrainz").
        var shortId = pluginId.Contains('.') ? PluginIdHelper.ToSource(pluginId) : null;
        try
        {
            // Reads the top-level property names only and skips every value unread, instead of building a JsonDocument of the
            // whole blob (avg 10 KB, up to 480 KB) just to ask whether one key exists: this runs for ~686,000 rows at startup.
            var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(json));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            var found = false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals(pluginId) || (shortId is not null && reader.ValueTextEquals(shortId))) found = true;
                reader.Read();          // to the value
                reader.Skip();          // past it, whole
            }
            // The whole document must be valid, as when it was parsed in full: a truncated or garbled blob has no usable
            // plugin data whatever keys it happens to start with. Nothing may follow the closing brace either.
            return found && reader.TokenType == JsonTokenType.EndObject && !reader.Read();
        }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// Every (item, plugin) pair that already has an enrichment row, as one 64-bit number each (the item id and a small index
    /// for the plugin id, compared case-insensitively) streamed from the database. A 1.5M-row table becomes ~12 MB of keys
    /// instead of 1.5M tuples each holding its own lower-cased copy of the plugin id.
    /// </summary>
    internal sealed class EnrichmentKeySet
    {
        private readonly Dictionary<string, int> _plugins = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<long> _keys = [];

        private long KeyOf(int mediaItemId, string pluginId)
        {
            if (!_plugins.TryGetValue(pluginId, out var index))
                _plugins[pluginId] = index = _plugins.Count;
            return ((long)mediaItemId << 16) | (uint)index;
        }

        public bool Add(int mediaItemId, string pluginId) => _keys.Add(KeyOf(mediaItemId, pluginId));
        public bool Contains(int mediaItemId, string pluginId) => _keys.Contains(KeyOf(mediaItemId, pluginId));
        public int Count => _keys.Count;
    }

    private static async Task<EnrichmentKeySet> LoadEnrichmentKeysAsync(ChronicleDbContext db, CancellationToken ct)
    {
        var keys = new EnrichmentKeySet();
        await foreach (var row in db.MediaEnrichments.AsNoTracking()
                           .Select(me => new { me.MediaItemId, me.PluginId })
                           .AsAsyncEnumerable().WithCancellation(ct))
            keys.Add(row.MediaItemId, row.PluginId);
        return keys;
    }

    public async Task ResetAsync(string pluginId, ResetScope scope, int? mediaItemId = null, CancellationToken ct = default)
    {
        await using var svc = scopeFactory.CreateAsyncScope();
        var db = svc.ServiceProvider.GetRequiredService<ChronicleDbContext>();

        IQueryable<MediaItemEnrichment> query = db.MediaEnrichments
            .Where(x => x.PluginId == pluginId);

        query = scope switch
        {
            ResetScope.Single       => query.Where(x => x.MediaItemId == mediaItemId),
            ResetScope.AllFailed    => query.Where(x => x.Status == EnrichmentStatus.Failed),
            ResetScope.AllExhausted => query.Where(x => x.Status == EnrichmentStatus.Exhausted),
            ResetScope.AllNotFound  => query.Where(x => x.Status == EnrichmentStatus.NotFound),
            ResetScope.AllSkipped   => query.Where(x => x.Status == EnrichmentStatus.Skipped),
            ResetScope.AllAuthFailed => query.Where(x => x.Status == EnrichmentStatus.AuthFailed),
            ResetScope.AllForPlugin => query.Where(x => x.Status != EnrichmentStatus.Skipped),
            _                       => query
        };

        // One UPDATE statement on a real database: a plugin's whole queue is hundreds of thousands of rows, which used to be loaded
        // into the change tracker one entity at a time.
        if (db.Database.IsRelational())
        {
            await query.ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, EnrichmentStatus.Pending)
                .SetProperty(x => x.RetryCount, 0)
                .SetProperty(x => x.ErrorMessage, (string?)null)
                .SetProperty(x => x.LastAttemptedAt, (DateTime?)null), ct);
            statsCache?.Invalidate();
            return;
        }

        // Load entities and update in memory to stay compatible with the EF InMemory provider
        // (which does not support ExecuteUpdateAsync bulk operations).
        var rows = await query.ToListAsync(ct);
        foreach (var row in rows)
        {
            row.Status          = EnrichmentStatus.Pending;
            row.RetryCount      = 0;
            row.ErrorMessage    = null;
            row.LastAttemptedAt = null;
        }
        await db.SaveChangesAsync(ct);
        statsCache?.Invalidate();
    }

    /// <inheritdoc />
    public async Task ApplyContributionAsync(int mediaItemId, string pluginId, MediaMetadata partial, CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
        var item = await db.MediaItems.Include(i => i.MediaType).FirstOrDefaultAsync(i => i.Id == mediaItemId, ct);
        if (item is null) return;

        var existing = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(item.MetadataJson ?? "{}") ?? [];
        var current = existing.TryGetValue(pluginId, out var blob) && blob.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<MediaMetadata>(blob.GetRawText(), MetadataBlobOptions) ?? new MediaMetadata()
            : new MediaMetadata();
        if (string.IsNullOrEmpty(current.ExternalId)) current.ExternalId = partial.ExternalId;
        if (string.IsNullOrEmpty(current.Source)) current.Source = partial.Source;
        if (string.IsNullOrEmpty(current.Title)) current.Title = item.Name ?? partial.Title;

        var merged = Chronicle.Services.ProviderRecords.ContributionMerge.Overlay(current, partial);
        MergeMetadata(item, pluginId, merged);
        await resolutionService.ResolveAsync(item, db, ct);
        await ResolveCreditsAsync(db, item, pluginId, merged, ct);
        await db.SaveChangesAsync(ct);
    }

    public async Task SkipAsync(int mediaItemId, string pluginId, CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();

        var row = await db.MediaEnrichments
            .FirstOrDefaultAsync(x => x.MediaItemId == mediaItemId && x.PluginId == pluginId, ct);
        if (row is not null)
        {
            row.Status = EnrichmentStatus.Skipped;
            await db.SaveChangesAsync(ct);
            statsCache?.Invalidate();
        }
    }

    public async Task<IReadOnlyList<EnrichmentStats>> GetStatsAsync(CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db       = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
        var registry = scope.ServiceProvider.GetRequiredService<IPluginRegistry>();

        // Only show plugins that are actually registered as metadata providers.
        // Plugins like the file scanner are enabled but have no metadata provider,
        // so they must not appear in the enrichment stats table.
        var metadataPluginIds = registry.GetMetadataProviderEntries()
            .Select(e => e.PluginId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // A plugin blocked for unapproved file changes is not loaded, so it is not a registered provider -- and used to
        // vanish from this table without a word. It is listed (with its reason) when it has enrichment history, which is
        // what tells a metadata plugin apart from one that never enriched anything (the file scanner).
        var candidatePlugins = await db.Plugins
            .Where(p => p.IsEnabled && (metadataPluginIds.Contains(p.PluginId) || p.IntegrityBlockedAt != null))
            .ToListAsync(ct);

        // Enrichment counts grouped by plugin ID -- a walk of the whole table, so shared for a few seconds between callers.
        async Task<IReadOnlyList<EnrichmentCounts>> CountAsync()
        {
            await using var countScope = scopeFactory.CreateAsyncScope();
            var countDb = countScope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
            return await countDb.MediaEnrichments
                .GroupBy(x => x.PluginId)
                .Select(g => new EnrichmentCounts(
                    g.Key,
                    g.Count(x => x.Status == EnrichmentStatus.Pending),
                    g.Count(x => x.Status == EnrichmentStatus.Completed),
                    g.Count(x => x.Status == EnrichmentStatus.Failed),
                    g.Count(x => x.Status == EnrichmentStatus.Exhausted),
                    g.Count(x => x.Status == EnrichmentStatus.NotFound),
                    g.Count(x => x.Status == EnrichmentStatus.Skipped),
                    g.Count(x => x.Status == EnrichmentStatus.AuthFailed)))
                .ToListAsync(CancellationToken.None);
        }
        var rows = statsCache is null ? await CountAsync() : await statsCache.GetAsync(CountAsync);

        var rowLookup = rows.ToDictionary(r => r.PluginId, StringComparer.OrdinalIgnoreCase);

        // Alphabetical by name, so the table reads the same however the database happens to hand the rows back (it used to be
        // install order on SQLite, which nothing guaranteed on PostgreSQL).
        var metadataPlugins = candidatePlugins
            .Where(p => metadataPluginIds.Contains(p.PluginId) || rowLookup.ContainsKey(p.PluginId))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.PluginId, StringComparer.Ordinal)
            .ToList();

        // Return one entry per installed metadata plugin, defaulting to zeros
        return metadataPlugins
            .Select(p =>
            {
                rowLookup.TryGetValue(p.PluginId, out var r);
                return new EnrichmentStats(
                    p.PluginId,
                    p.Name,
                    r?.Pending    ?? 0,
                    r?.Completed  ?? 0,
                    r?.Failed     ?? 0,
                    r?.Exhausted  ?? 0,
                    r?.NotFound   ?? 0,
                    r?.Skipped    ?? 0,
                    r?.AuthFailed ?? 0,
                    p.IntegrityBlockedAt,
                    IsEnrichmentRunning(p.PluginId));
            })
            .ToList();
    }

    public async Task<PagedEnrichmentItems> GetItemsAsync(
        string pluginId, string? status, int page, int pageSize, string? search,
        CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();

        // Joined with explicit LEFT JOIN query syntax rather than through the
        // MediaItem/MediaType/Parent navigation properties (whether via Include/ThenInclude or a
        // Select projection accessing them). Root-caused live (2026-09-15):
        // MediaItemEnrichment.MediaItemId is a non-nullable `int`, so EF Core's relationship
        // discovery marks MediaItemEnrichment.MediaItem as a REQUIRED navigation at the model
        // level -- and for a required navigation, EF's query translator proves any
        // `x.MediaItem != null` check redundant (a required FK "can never" point at a missing
        // row) and optimizes it away, still emitting an INNER JOIN no matter how the query is
        // written. That silently dropped orphaned enrichment rows (a MediaItem deleted without
        // this row cascading away) from the result entirely, even though `total` below -- a
        // plain COUNT(*), never touched by any join -- correctly still counted them. Showed up
        // live as "Pending (3)" with only 2 items ever rendering. Explicit join syntax builds
        // the join keys from plain range variables instead of navigation-property metadata, so
        // this "required navigation" optimization can't apply -- each hop is a genuine LEFT
        // JOIN, PK-to-PK so none of them can fan out and duplicate rows.
        var joined =
            from x in db.MediaEnrichments
            where x.PluginId == pluginId
            join m in db.MediaItems on x.MediaItemId equals m.Id into mGroup
            from m in mGroup.DefaultIfEmpty()
            join mt in db.MediaTypes on m.MediaTypeId equals mt.Id into mtGroup
            from mt in mtGroup.DefaultIfEmpty()
            join p in db.MediaItems on m.ParentId equals p.Id into pGroup
            from p in pGroup.DefaultIfEmpty()
            join gp in db.MediaItems on p.ParentId equals gp.Id into gpGroup
            from gp in gpGroup.DefaultIfEmpty()
            select new { x, m, mt, p, gp };

        EnrichmentStatus? parsedStatus = !string.IsNullOrEmpty(status) &&
            Enum.TryParse<EnrichmentStatus>(status, ignoreCase: true, out var s) ? s : null;
        if (parsedStatus is { } ps)
            joined = joined.Where(r => r.x.Status == ps);

        if (!string.IsNullOrEmpty(search))
        {
            // Folded to lower case on both sides so PostgreSQL (whose LIKE is case-sensitive) behaves like SQLite.
            var pattern = $"%{MediaService.FoldCase(search, db.Database.IsNpgsql())}%";
            joined = joined.Where(r =>
                // Title
                (r.m != null && EF.Functions.Like(r.m.Name.ToLower(), pattern)) ||
                // MetadataJson blob — covers author, series, file paths stored by the scanner
                (r.m != null && r.m.MetadataJson != null &&
                 EF.Functions.Like(r.m.MetadataJson.ToLower(), pattern)) ||
                // Stored external ID (e.g. "release-group:xxxx")
                (r.x.ExternalId != null && EF.Functions.Like(r.x.ExternalId.ToLower(), pattern)) ||
                // Parent name (artist for music, show for TV)
                (r.p != null && EF.Functions.Like(r.p.Name.ToLower(), pattern)));
        }

        // Counted from the plain (unjoined) MediaEnrichments query whenever possible -- `search`
        // is the only filter that needs the join chain (it matches against MediaItem/Parent
        // fields), so the common case (no search box in use) counts against MediaEnrichments
        // alone instead of paying for all four LEFT JOINs just to produce an integer.
        var total = string.IsNullOrEmpty(search)
            ? await db.MediaEnrichments
                .Where(x => x.PluginId == pluginId)
                .Where(x => parsedStatus == null || x.Status == parsedStatus)
                .CountAsync(ct)
            : await joined.CountAsync(ct);

        var rows = await joined
            // A bare column reference (not a null-coalescing/ternary expression) so this can
            // still use the index on MediaItems.Name -- SQLite's default ORDER BY places NULLs
            // (orphaned rows, no matching MediaItem) first, same position the old ?? "" fallback
            // put them in.
            .OrderBy(r => r.m.Name)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(r => new
            {
                r.x.Id,
                r.x.MediaItemId,
                Name            = r.m != null ? r.m.Name : null,
                Year            = r.m != null ? r.m.Year : null,
                MediaTypeDisplayName = r.mt != null ? r.mt.DisplayName : null,
                HierarchyLevel  = r.m != null ? r.m.HierarchyLevel : (int?)null,
                PosterUrl       = r.m != null ? r.m.PosterUrl : null,
                MetadataJson    = r.m != null ? r.m.MetadataJson : null,
                ParentName      = r.p != null ? r.p.Name : null,
                GrandparentName = r.gp != null ? r.gp.Name : null,
                r.x.ExternalId,
                r.x.Status,
                r.x.ErrorMessage,
                r.x.RetryCount,
                r.x.MaxRetries,
                r.x.LastAttemptedAt,
                r.x.DiagnosticsJson,
            })
            .ToListAsync(ct);

        var items = rows.Select(row =>
        {
            string? scannerJson = null;
            if (row.MetadataJson is { } mj)
            {
                try
                {
                    using var doc = JsonDocument.Parse(mj);
                    if (doc.RootElement.TryGetProperty("fileScanner", out var fs))
                        scannerJson = fs.GetRawText();
                }
                catch { /* ignore */ }
            }

            return new EnrichmentItemResult(
                row.Id,
                row.MediaItemId,
                row.Name ?? "(unknown)",
                row.Year,
                row.MediaTypeDisplayName ?? "Unknown",
                row.HierarchyLevel ?? 0,
                row.PosterUrl,
                row.ExternalId,
                row.Status,
                row.ErrorMessage,
                row.RetryCount,
                row.MaxRetries,
                row.LastAttemptedAt,
                row.DiagnosticsJson,
                scannerJson,
                row.ParentName,
                row.GrandparentName);
        }).ToList();

        return new PagedEnrichmentItems(items, total, page, pageSize);
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    /// <summary>
    /// How many enrichment items EnrichPendingAsync may process concurrently for this plugin
    /// -- see PluginManifest.MaxEnrichmentConcurrency's own doc. Always >= 1. Takes plain
    /// manifests (not LoadedPlugin, which needs a real assembly path to construct) so this is
    /// directly unit-testable without standing up a whole plugin load.
    /// </summary>
    internal static int ResolveItemConcurrency(IEnumerable<PluginManifest> manifests, string pluginId) =>
        Math.Max(1, manifests
            .FirstOrDefault(m => string.Equals(m.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
            ?.MaxEnrichmentConcurrency ?? 1);

    // Per-(item, plugin) lock: prevents a batch pass and a single-item refresh/Fix-Match
    // from racing on the exact same enrichment row. The per-plugin semaphore above only
    // stops two batch runs from overlapping; it does nothing for a single-item call that
    // happens to touch an item the batch pass is also mid-way through. Whichever finished
    // last used to silently win the DB write with no coordination at all — this serializes
    // any two callers touching the same (item, plugin) pair instead of letting them race.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int MediaItemId, string PluginId), SemaphoreSlim>
        _itemPluginLocks = new();

    private static int DefaultConfidenceThreshold => Tunables.Int(Tunables.ConfidenceThreshold);

    // How long a caller will wait to acquire the per-(item, plugin) lock below before giving up.
    // Must be longer than ProviderCallGuard.DefaultTimeout (the lock is held for the duration of
    // one provider call) with headroom for the rest of EnrichItemCoreLockedAsync's own DB work.
    private static readonly TimeSpan ItemLockHeadroom = TimeSpan.FromSeconds(15);

    /// <summary>The lock wait for one plugin: its own call deadline (25 s unless its manifest declares a longer one) plus headroom.</summary>
    private static TimeSpan ItemLockTimeout(string pluginId) => ProviderCallGuard.TimeoutFor(pluginId) + ItemLockHeadroom;

    /// <summary>
    /// Enriches a single (item, plugin) enrichment row. This is the one canonical
    /// implementation used by every caller — the batch pass (<see cref="EnrichPendingAsync"/>),
    /// single-item refresh/Fix-Match (<see cref="EnrichItemAsync(int,string,EnrichmentOptions,CancellationToken)"/>),
    /// and cascade-to-children (<see cref="CascadeToChildrenAsync"/>) all funnel through here.
    /// <paramref name="row"/>.MediaItem must already be populated by the caller.
    /// </summary>
    private async Task<MediaMetadata?> EnrichItemCoreAsync(
        ChronicleDbContext db, IMetadataProvider provider, string pluginId,
        MediaItemEnrichment row, EnrichmentOptions options, CancellationToken ct,
        IReadOnlyList<(string PluginId, IMetadataProvider Provider)>? allProviders = null)
    {
        var lockKey = (row.MediaItemId, pluginId);
        var itemSem = _itemPluginLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        // Bounded wait, not WaitAsync(ct) alone: ProviderCallGuard.DefaultTimeout guarantees
        // whoever is CURRENTLY holding this lock releases it within ~25s, but ct itself is frequently
        // CancellationToken.None from fire-and-forget callers (EnrichPendingAsync's batch loop,
        // the enrichment controller's Task.Run) and would otherwise never expire on its own —
        // this is the second half of making sure nothing waiting on a plugin can hang forever.
        var lockWait = ItemLockTimeout(pluginId);
        var acquired = await itemSem.WaitAsync(lockWait, ct);
        if (!acquired)
        {
            logger.LogError(
                "Couldn't acquire enrichment lock for item {ItemId} plugin {PluginId} within {TimeoutS}s " +
                "— another enrichment for this exact (item, plugin) pair is still running or stuck; skipping this attempt",
                row.MediaItemId, pluginId, lockWait.TotalSeconds);
            return null;
        }
        try
        {
            return await EnrichItemCoreLockedAsync(db, provider, pluginId, row, options, ct, allProviders);
        }
        finally
        {
            itemSem.Release();
        }
    }

    /// <summary>How long a locator is given for one item: it is an application on the owner's network, and enrichment must not wait on it.</summary>
    private static readonly TimeSpan LocatorTimeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Asks the configured media locators (see <see cref="IMediaLocator.LocateItemAsync"/>) which item this is. Every id they report is
    /// kept on the item as a hint (a source the item already has, or an id another item already holds, is left alone); the one under
    /// this provider's own source, if any, is returned for the caller to fetch directly. Never throws.
    /// </summary>
    private async Task<string?> TryLocatedIdAsync(
        ChronicleDbContext db, string pluginId, MediaItemEnrichment row, string mediaTypeName, CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var locators = scope.ServiceProvider.GetRequiredService<IPluginRegistry>().GetMediaLocators();
            var item = row.MediaItem!;
            var query = new LocatorQuery(item.Name, ValidateYear(item.Year))
            {
                MediaTypeName = mediaTypeName,
                ParentName = item.Parent?.Name,
                HierarchyLevel = item.HierarchyLevel,
            };

            LocatedMedia? found = null;
            foreach (var locator in locators)
            {
                if (!locator.SupportedMediaTypes.Any(t => MediaTypeRegistry.ProviderName(t) == MediaTypeRegistry.ProviderName(mediaTypeName)))
                    continue;
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(LocatorTimeout);
                    found = await locator.LocateItemAsync(query, cts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Enrichment: {Locator} did not answer in time for item {ItemId} \"{Name}\"; searching by name instead", locator.Name, item.Id, item.Name);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Enrichment: {Locator} failed for item {ItemId} \"{Name}\"; searching by name instead", locator.Name, item.Id, item.Name);
                }
                if (found is not null) break;
            }
            if (found is null || found.ExternalIds.Count == 0) return null;

            logger.LogInformation("Enrichment: item {ItemId} \"{Name}\" identified by a media locator: {Reason} [{Ids}]",
                item.Id, item.Name, found.Reason ?? "match", string.Join(", ", found.ExternalIds.Select(kv => $"{kv.Key}={kv.Value}")));

            var held = await db.MediaExternalIds.Where(e => e.MediaItemId == item.Id).Select(e => e.Source).ToListAsync(ct);
            var added = false;
            foreach (var (source, externalId) in found.ExternalIds)
            {
                var src = source.ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(externalId) || held.Contains(src)) continue;
                if (await db.MediaExternalIds.AnyAsync(e => e.Source == src && e.ExternalId == externalId, ct)) continue;   // one id, one item
                db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = item.Id, Source = src, ExternalId = externalId });
                added = true;
            }
            if (added)
            {
                try { await db.SaveChangesAsync(ct); }
                catch (DbUpdateException ex)
                {
                    // A hint is never worth failing the enrichment for: another run may have stored the same id first.
                    logger.LogWarning(ex, "Enrichment: could not keep the ids a media locator reported for item {ItemId}", item.Id);
                    foreach (var e in db.ChangeTracker.Entries<MediaExternalId>().Where(e => e.State == EntityState.Added).ToList())
                        e.State = EntityState.Detached;
                }
            }

            var ownSource = PluginIdHelper.ToSource(pluginId);
            return found.ExternalIds.FirstOrDefault(kv => string.Equals(kv.Key, ownSource, StringComparison.OrdinalIgnoreCase)).Value is { Length: > 0 } own ? own : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Enrichment: asking the media locators about item {ItemId} failed; searching by name instead", row.MediaItemId);
            return null;
        }
    }

    private async Task<MediaMetadata?> EnrichItemCoreLockedAsync(
        ChronicleDbContext db, IMetadataProvider provider, string pluginId,
        MediaItemEnrichment row, EnrichmentOptions options, CancellationToken ct,
        IReadOnlyList<(string PluginId, IMetadataProvider Provider)>? allProviders)
    {
        var item = row.MediaItem!;
        MediaMetadata? completedMeta = null;
        var manualFixPreviousId = row.ExternalId;   // what the row held before a manual Fix Match changes it

        // FillGaps skip — background/batch behaviour. Single-item callers pass Force to
        // always re-fetch (Refresh button); Fix Match always supplies an IdOverride, which
        // bypasses this regardless of mode. The batch pass's own row-selection query already
        // excludes Completed rows, so this is a no-op from that caller — kept here so the
        // check applies uniformly no matter which caller reaches this method.
        if (options.Mode == EnrichmentMode.FillGaps
            && row.Status == EnrichmentStatus.Completed
            && options.IdOverride is null)
        {
            if (options.Cascade)
                await CascadeToChildrenAsync(db, provider, pluginId, item, options, ct, allProviders);
            return null;
        }

        // Put back if the plugin ends its run here: a forced refresh drops the stored id before it asks the plugin anything.
        var before = (row.Status, row.ExternalId, row.ErrorMessage, row.LastAttemptedAt, row.LastCompletedAt);
        row.LastAttemptedAt = DateTime.UtcNow;
        string searchQuery = string.Empty;
        List<ScoredCandidate> rawCandidates = [];
        // Which gate turned the top candidate away, so the diagnostics can say so instead of blaming the threshold.
        string? gateRejection = null;

        // Captured before anything below can touch row.Status: every "reject to NotFound"
        // branch this method can reach -- an empty re-search, a provider 404, or an id already
        // owned by a different item -- needs to know whether THIS row previously had a real,
        // merged match, not just whatever forceRefreshHadMatch narrowly covers (it excludes Fix
        // Match's own IdOverride, and a stored id the provider's declared shapes reject). See
        // RejectToNotFoundAsync's own doc for the bug this closes.
        var hadPriorMatch = row.Status == EnrichmentStatus.Completed;

        try
        {
            MediaMetadata? result = null;
            string? resolvedId = null;

            // ── Step 0: Fix Match override ─────────────────────────────────────────
            // User-supplied external ID bypasses scoring entirely. A bare show-level ID
            // (e.g. "tv:63197") entered for a season/episode item must be promoted to a
            // compound ID using the item's position in the hierarchy — otherwise
            // GetByIdAsync returns show-level data applied to a season/episode.
            if (options.IdOverride is not null)
            {
                resolvedId = options.IdOverride.Trim();

                // A person fixing a match by hand is the best evidence there is of what the automatic matching got wrong, so
                // it is recorded: in the log (grep MANUAL FIX MATCH) with everything needed to see why the search missed, and
                // in the row's diagnostics (manualFix) until the next automatic enrichment of the row rewrites them (the log line is the permanent record).
                logger.LogInformation(
                    "MANUAL FIX MATCH: item {ItemId} \"{Name}\" (type {Type}, level {Level}, year {Year}, parent \"{Parent}\", grandparent \"{Grandparent}\") " +
                    "plugin {PluginId} {PreviousId} -> {NewId} (the automatic search had status {PreviousStatus})",
                    item.Id, item.Name, item.MediaType?.Name, item.HierarchyLevel, item.Year, item.Parent?.Name, item.Parent?.Parent?.Name,
                    row.PluginId, row.ExternalId ?? "(none)", resolvedId, row.Status);

                // A bare top-level id entered for a season/episode item is promoted to that item's own id, using the
                // provider's declared id templates and the item's position in the hierarchy.
                if (item.ParentId is not null && !resolvedId.Contains('/'))
                {
                    var ownerSource = PluginIdHelper.ToSource(pluginId);
                    if (item.HierarchyLevel >= 2 && item.Parent is not null)
                    {
                        int? seasonNum = item.Parent.Number;
                        if (seasonNum is null && item.Parent.Name is { } pn && DigitParsingHelper.TryParseLeadingNumber(pn, out var parsedSeasonNum))
                            seasonNum = parsedSeasonNum;
                        int? epNum = item.Number;
                        if (epNum is null && item.Name is { } en && DigitParsingHelper.TryParseLeadingNumber(en, out var parsedEpNum))
                            epNum = parsedEpNum;
                        if (ExternalIdPolicies.DeriveChildId(ownerSource, resolvedId, 2, epNum, seasonNum) is { } episodeId)
                        {
                            resolvedId = episodeId;
                            logger.LogInformation(
                                "Fix Match: promoted bare top-level ID to episode ID {Id} for item {ItemId}",
                                resolvedId, item.Id);
                        }
                    }
                    else if (item.HierarchyLevel == 1)
                    {
                        int? seasonNum = item.Number;
                        if (seasonNum is null && item.Name is { } sn && DigitParsingHelper.TryParseLeadingNumber(sn, out var parsedSeasonNum))
                            seasonNum = parsedSeasonNum;
                        if (ExternalIdPolicies.DeriveChildId(ownerSource, resolvedId, 1, seasonNum, null) is { } seasonId)
                        {
                            resolvedId = seasonId;
                            logger.LogInformation(
                                "Fix Match: promoted bare top-level ID to season ID {Id} for item {ItemId}",
                                resolvedId, item.Id);
                        }
                    }
                }

                result = await ProviderCallGuard.CallAsync<MediaMetadata?>(
                    async t => (MediaMetadata?)await provider.GetByIdAsync(resolvedId, t), provider.PluginId, "GetByIdAsync", null, msg => logger.LogWarning("{Msg}", msg), msg => logger.LogError("{Msg}", msg), ct);
            }

            // Force mode (user-triggered Refresh / Refresh All): don't trust a previously
            // stored ID at face value — clear it so Steps 2-5 below run a genuine fresh
            // derivation/search instead of just re-confirming the same ID. This lets a
            // stale or wrong match (e.g. from a scoring bug that has since been fixed)
            // self-correct on refresh instead of being reused forever. If the fresh
            // attempt below finds nothing, the original ID/Completed status is restored
            // in the not-found branch rather than downgrading a working match to NotFound.
            var forceRefreshOriginalId = options.Mode == EnrichmentMode.Force ? row.ExternalId : null;
            // A stored id only counts as "a working match worth preserving" if it's actually
            // type-valid for this item (the provider's declared id shapes, ExternalIdPolicies.Assess) -- otherwise Force mode's
            // own "keep/re-fetch the previous match on search failure" safety net would just
            // keep re-fetching and re-applying the SAME wrong data forever, since Step 1 below
            // never gets a chance to run and discard it (it only inspects row.ExternalId, which
            // this block would otherwise have already cleared).
            var forceRefreshOriginalIdTypeValid = row.MediaItem?.ParentId is not null || ExternalIdPolicies.Assess(
                PluginIdHelper.ToSource(pluginId), forceRefreshOriginalId, 0, MediaTypeRegistry.Family(row.MediaItem?.MediaType?.Name), null).Valid;
            var forceRefreshHadMatch = options.Mode == EnrichmentMode.Force
                && options.IdOverride is null
                && row.Status == EnrichmentStatus.Completed
                && !string.IsNullOrEmpty(row.ExternalId)
                && forceRefreshOriginalIdTypeValid;
            if (forceRefreshHadMatch)
                row.ExternalId = null;

            // ── Step 1: Validate any stored ExternalId ────────────────────────────
            // Clear IDs whose entity type doesn't match the item's hierarchy level.
            // This handles previously-wrong enrichments (e.g. a bare "tv:63197" stored
            // on an episode item from an earlier name-search that matched the wrong show).
            // After clearing, Step 2 will derive the correct ID from the show hierarchy.
            // Skipped when Step 0 already resolved an explicit Fix Match override, or
            // when Force mode just cleared the ID above to force a fresh derivation/search.
            if (options.IdOverride is null && !string.IsNullOrEmpty(row.ExternalId) && row.MediaItem is not null)
            {
                // Whether the stored id can sit on this item is the provider's own declared knowledge (ExternalIdPolicy.IdShapes):
                // which shapes of id it issues, at what depth of the hierarchy and for which kind of item. An id of no declared
                // shape (a plugin that declared none, or an id of a kind it did not describe) is trusted as it is -- it was seeded
                // by the plugin's own logic. Checking depth alone let a stale id from a COMPLETELY different kind of item pass
                // (confirmed live: a "people" item also carried a film's id, and that film's title and poster were promoted onto
                // the person), hence the item's type family is part of the question.
                var ownerSource = PluginIdHelper.ToSource(pluginId);
                var itemFamily = MediaTypeRegistry.Family(row.MediaItem.MediaType?.Name);
                int depth = 0;
                string? parentFamily = null;
                // The hierarchy is only looked up for a provider that declared id shapes to judge it by.
                if (row.MediaItem.ParentId != null && ExternalIdPolicies.Find(ownerSource) is { IdShapes.Length: > 0 })
                {
                    var parent = await db.MediaItems
                        .AsNoTracking()
                        .FirstOrDefaultAsync(m => m.Id == row.MediaItem.ParentId, ct);
                    depth = parent?.ParentId == null ? 1 : 2;
                    if (parent is not null)
                        parentFamily = MediaTypeRegistry.Family(await db.MediaTypes.AsNoTracking()
                            .Where(t => t.Id == parent.MediaTypeId).Select(t => t.Name).FirstOrDefaultAsync(ct));
                }
                var assessment = ExternalIdPolicies.Assess(ownerSource, row.ExternalId, depth, itemFamily, parentFamily);
                bool idIsValid = assessment.Valid;

                // For hierarchical items, verify the stored ID's top-level portion matches the parent's. Catches a child
                // enriched against the wrong show (episodes matched to one show while the parent season belongs to another).
                //
                // Only meaningful for providers whose child ids are built by appending to the parent's id string
                // ("tv:157239/season:1" under "tv:157239"); the shape says so (EmbedsParentId). Plugins with flat, independent
                // id namespaces per entity type (e.g. Hardcover: book ids and series ids are unrelated integer sequences) would
                // fail this comparison for every valid id -- confirmed real bug: a correctly-matched Hardcover book was
                // discarded and re-derived on every refresh because its id shares no prefix with its series'.
                if (idIsValid && assessment.EmbedsParentId
                    && row.MediaItem.HierarchyLevel > 0 && row.MediaItem.ParentId is not null)
                {
                    var parentRow = await db.MediaEnrichments
                        .FirstOrDefaultAsync(e => e.MediaItemId == row.MediaItem.ParentId && e.PluginId == pluginId, ct);
                    if (parentRow?.ExternalId is not null)
                    {
                        var storedBase = row.ExternalId.Split('/')[0];
                        var parentBase = parentRow.ExternalId.Split('/')[0];
                        if (!string.Equals(storedBase, parentBase, StringComparison.OrdinalIgnoreCase))
                        {
                            logger.LogInformation(
                                "Stored ExternalId {StoredId} for item {ItemId} is inconsistent with parent ({ParentId}); re-deriving",
                                row.ExternalId, row.MediaItemId, parentRow.ExternalId);
                            idIsValid = false;
                        }
                    }
                }

                if (idIsValid)
                {
                    try
                    {
                        result = await ProviderCallGuard.CallAsync<MediaMetadata?>(
                            async t => (MediaMetadata?)await provider.GetByIdAsync(row.ExternalId, t), provider.PluginId, "GetByIdAsync", null, msg => logger.LogWarning("{Msg}", msg), msg => logger.LogError("{Msg}", msg), ct);
                    }
                    catch (ArgumentException ex)
                    {
                        // Malformed or unsupported ExternalId format — clear it so SearchAsync
                        // can find the correct ID on the next attempt.
                        logger.LogWarning(
                            "Clearing malformed ExternalId {ExternalId} for item {ItemId}: {Error}",
                            row.ExternalId, row.MediaItemId, ex.Message);
                        row.ExternalId = null;
                    }
                    catch (KeyNotFoundException ex)
                    {
                        // Clear it and fall through to a real search -- exactly like the
                        // ArgumentException case above, not the terminal-NotFound treatment this
                        // used to get (wrapping into ProviderNotFoundException so the outer catch
                        // aborted the whole attempt). Root-caused live (2026-09-09, per-user
                        // report): Band of Brothers/Better Call Saul/Breaking Bad -- three
                        // unmistakably real, famous shows -- each had a cross-ref-seeded
                        // row.ExternalId ("imdb:tt0185906" etc., cascaded here automatically once
                        // another plugin matched first, not something the user typed) that SIMKL's
                        // own /search/id endpoint simply didn't have cross-referenced, even though
                        // a plain title search finds all three immediately. The stored id being
                        // unresolvable said nothing about whether the show exists on SIMKL, only
                        // that THIS SPECIFIC cross-reference was missing from SIMKL's own index --
                        // yet it was permanently blocking every one of these items from ever
                        // reaching a real text search, silently, unless a human intervened with
                        // Fix Match. A stored id a provider doesn't recognize deserves the exact
                        // same benefit of the doubt as a malformed one.
                        logger.LogWarning(
                            "Clearing unresolvable ExternalId {ExternalId} for item {ItemId} (plugin {Plugin} " +
                            "returned no match) -- falling through to a real search: {Error}",
                            row.ExternalId, row.MediaItemId, pluginId, ex.Message);
                        row.ExternalId = null;
                    }
                }
                else
                {
                    logger.LogWarning(
                        "Discarding stale ExternalId {ExternalId} for item {ItemId} — " +
                        "entity type does not match hierarchy level; will re-derive.",
                        row.ExternalId, row.MediaItemId);
                    row.ExternalId = null;
                }
            }

            // ── Step 2: TV season/episode hierarchy derivation ────────────────────
            // Runs when there is no valid stored ExternalId (either originally absent
            // or just cleared above).  Constructs the correct TMDB ID from the parent
            // show's enrichment rather than searching by name, which is unreliable.
            //
            // Season:  tv:{showId}/season:{N}
            // Episode: tv:{showId}/season:{S}/episode:{E}
            //   Always use the SHOW's (grandparent's) ExternalId for the bare showId —
            //   the season's ExternalId ("tv:67198/season:5") cannot be split naively.
            bool hierarchyDerivedId = false;
            if (result is null && string.IsNullOrEmpty(row.ExternalId) && row.MediaItem?.ParentId is not null)
            {
                var parentId = row.MediaItem.ParentId;

                var parentItem = await db.MediaItems
                    .AsNoTracking()
                    .FirstOrDefaultAsync(m => m.Id == parentId, ct);

                // Use the item's Number field; fallback: parse from the name ("Season 01" → 1)
                int? itemNumber = row.MediaItem.Number;
                if (itemNumber is null && row.MediaItem.Name is { } nm && DigitParsingHelper.TryParseLeadingNumber(nm, out var parsedItemNumber))
                    itemNumber = parsedItemNumber;

                if (parentItem?.ParentId is not null)
                {
                    // ── Episode level: parent=season, grandparent=show ──────────────
                    var showEnrichment = await db.MediaEnrichments
                        .FirstOrDefaultAsync(
                            e => e.MediaItemId == parentItem.ParentId && e.PluginId == row.PluginId,
                            ct);

                    var ownerSource = PluginIdHelper.ToSource(pluginId);
                    if (showEnrichment?.ExternalId is { } showExternalId)
                    {
                        int? seasonNumber = parentItem.Number;
                        if (seasonNumber is null && parentItem.Name is { } pnm && DigitParsingHelper.TryParseLeadingNumber(pnm, out var parsedSeasonNumber))
                            seasonNumber = parsedSeasonNumber;
                        if (ExternalIdPolicies.DeriveChildId(ownerSource, showExternalId, 2, itemNumber, seasonNumber) is { } episodeId)
                        {
                            row.ExternalId = episodeId;
                            hierarchyDerivedId = true;
                            logger.LogInformation(
                                "Hierarchy lookup (level 2): item={ItemId} → {ExternalId}",
                                row.MediaItemId, row.ExternalId);
                        }
                    }
                    // else: top-level item not enriched, or this provider declares no child ids — fall through to name search
                }
                else
                {
                    // ── Season level: parent=show ───────────────────────────────────
                    var showEnrichment = await db.MediaEnrichments
                        .FirstOrDefaultAsync(
                            e => e.MediaItemId == parentId && e.PluginId == row.PluginId,
                            ct);

                    if (showEnrichment?.ExternalId is { } showExternalId &&
                        ExternalIdPolicies.DeriveChildId(PluginIdHelper.ToSource(pluginId), showExternalId, 1, itemNumber, null) is { } seasonId)
                    {
                        row.ExternalId = seasonId;
                        hierarchyDerivedId = true;
                        logger.LogInformation(
                            "Hierarchy lookup (level 1): item={ItemId} → {ExternalId}",
                            row.MediaItemId, row.ExternalId);
                    }
                    // else: parent not enriched, or this provider declares no child ids — fall through to name search
                }

                // If we derived an ID, call the provider now
                if (hierarchyDerivedId && !string.IsNullOrEmpty(row.ExternalId))
                    result = await ProviderCallGuard.CallAsync<MediaMetadata?>(
                        async t => (MediaMetadata?)await provider.GetByIdAsync(row.ExternalId, t), provider.PluginId, "GetByIdAsync", null, msg => logger.LogWarning("{Msg}", msg), msg => logger.LogError("{Msg}", msg), ct);
            }

            if (result is null && row.ExternalId is null && row.MediaItem is not null)
            {
                var supportedTypes = provider.GetSupportedMediaTypes()
                    .Select(t => t.MediaTypeName)
                    .ToList();

                var mediaTypeName = await db.MediaTypes
                    .Where(t => t.Id == row.MediaItem.MediaTypeId)
                    .Select(t => t.Name)
                    .FirstOrDefaultAsync(ct);

                var typeIsSupported = mediaTypeName is not null &&
                    supportedTypes.Any(t => MediaTypeRegistry.ProviderName(t) == MediaTypeRegistry.ProviderName(mediaTypeName));

                // Unconditional, not Debug — this is the exact decision that determines whether
                // SearchAsync gets called for this (item, plugin) pair. Logged every time so
                // "why did plugin X get called for an item of type Y" never has to be guessed
                // at from ProviderCallGuard's timeout/error message alone, which carries no
                // item context. Kept at Information for supported items (expected, high-volume);
                // logged at Warning when unsupported since a match here means a Pending row
                // exists for a plugin that shouldn't have been queued for this item's type.
                //
                // DELIBERATELY PERMANENT — added 2026-08-02 to eliminate exactly this class of
                // guesswork after a live "why is Simkl being called for a music item" investigation
                // that static code reading alone couldn't resolve. Not a temporary debugging aid:
                // do not remove, downgrade to Debug, or cut for being "noisy" without the user's
                // explicit go-ahead. High per-item volume is the cost of never having to speculate
                // about provider dispatch again — that trade was made on purpose, keep it.
                if (typeIsSupported)
                    logger.LogInformation(
                        "EnrichPendingAsync: item {ItemId} \"{Name}\" (type={Type}) -> searching {Plugin} " +
                        "(declares: {SupportedTypes})",
                        row.MediaItemId, row.MediaItem.Name, mediaTypeName, provider.PluginId,
                        string.Join(", ", supportedTypes));
                else
                    logger.LogWarning(
                        "EnrichPendingAsync: item {ItemId} \"{Name}\" (type={Type}) has a Pending row for " +
                        "{Plugin}, which does NOT declare support for this type (declares: {SupportedTypes}) " +
                        "-- skipping search, but the row's mere existence means something upstream queued " +
                        "a mismatched (item, plugin) pair and should be investigated",
                        row.MediaItemId, row.MediaItem.Name, mediaTypeName ?? "(unresolved)", provider.PluginId,
                        string.Join(", ", supportedTypes));

                // An application the owner runs (Lidarr for music, Readarr for books) may know exactly which item this is. Ask it
                // BEFORE searching by name, and when it names this provider's own id, fetch that directly instead of guessing from the
                // name. Anything it reports is also kept on the item as a hint other providers can read. No answer, no locator, a slow
                // or failing one, or an id the provider cannot fetch, all fall through to the name search below, exactly as before.
                if (typeIsSupported && mediaTypeName is not null)
                {
                    var locatedId = await TryLocatedIdAsync(db, pluginId, row, mediaTypeName, ct);
                    if (locatedId is not null)
                    {
                        row.ExternalId = locatedId;
                        result = await ProviderCallGuard.CallAsync<MediaMetadata?>(
                            async t => (MediaMetadata?)await provider.GetByIdAsync(locatedId, t), provider.PluginId, "GetByIdAsync", null,
                            msg => logger.LogWarning("{Msg}", msg), msg => logger.LogError("{Msg}", msg), ct);
                        if (result is null)
                            row.ExternalId = null;
                    }
                }

                if (typeIsSupported && result is null)
                {
                    searchQuery = row.MediaItem.Name;

                    // For leaf-level items (tracks, episodes), include sibling names so
                    // plugins can use multi-track fingerprinting to pin down the exact release.
                    IReadOnlyList<string>? siblingNames = null;
                    IReadOnlyList<string>? childNames = null;
                    IReadOnlyList<SiblingInfo>? subItemMetadata = null;

                    if (row.MediaItem.HierarchyLevel == 2 && row.MediaItem.ParentId is not null)
                    {
                        // Leaf: fetch siblings for both SiblingNames and SubItemMetadata
                        var siblingItems = await db.MediaItems
                            .Where(m => m.ParentId == row.MediaItem.ParentId
                                     && m.Id       != row.MediaItem.Id)
                            .OrderBy(m => m.Number).ThenBy(m => m.Id)
                            .Take(50)
                            .ToListAsync(ct);
                        if (siblingItems.Count > 0)
                        {
                            siblingNames = siblingItems.Take(8).Select(m => m.Name).ToList().AsReadOnly();
                            subItemMetadata = siblingItems
                                .Select(s => AddDurationTier2(BuildSubItemMetadataTier1(s), s))
                                .ToList()
                                .AsReadOnly();
                        }
                    }
                    else if (row.MediaItem.HierarchyLevel <= 1)
                    {
                        // Parent: fetch children — shared between ChildNames and SubItemMetadata
                        var childItems = await db.MediaItems
                            .Where(m => m.ParentId == row.MediaItem.Id)
                            .OrderBy(m => m.Number).ThenBy(m => m.Id)
                            .Take(200)
                            .ToListAsync(ct);
                        if (childItems.Count > 0)
                        {
                            childNames = childItems.Select(m => m.Name).ToList().AsReadOnly();
                            subItemMetadata = childItems
                                .Select(c => AddDurationTier2(BuildSubItemMetadataTier1(c), c))
                                .ToList()
                                .AsReadOnly();
                        }
                    }

                    var filenameStem = ExtractFilenameStem(row.MediaItem);

                    // For flat media types like audiobooks the item has no hierarchy parent,
                    // so ParentName would be null. Pull the stored author from MetadataJson
                    // (written by the file scanner) so plugins can use it as an artist hint.
                    string? parentNameOverride    = null;
                    string? folderDerivedAltTitle = null;
                    if (row.MediaItem.HierarchyLevel == 0
                        && !string.IsNullOrWhiteSpace(row.MediaItem.MetadataJson))
                    {
                        try
                        {
                            using var doc = System.Text.Json.JsonDocument.Parse(row.MediaItem.MetadataJson);
                            if (doc.RootElement.TryGetProperty("fileScanner", out var fs))
                            {
                                // Explicit author written by the scanner (preferred)
                                if (fs.TryGetProperty("author", out var authorEl))
                                    parentNameOverride = authorEl.GetString();

                                if (MediaTypeRegistry.UsesScanStrategy(mediaTypeName, ScanStrategies.Audiobook)
                                    && fs.TryGetProperty("filePath", out var fpEl))
                                {
                                    var bookFolder = fpEl.GetString();
                                    if (!string.IsNullOrEmpty(bookFolder))
                                    {
                                        // Fallback author: derive from parent directory of book folder.
                                        // Items imported before the scanner wrote the author field explicitly
                                        // still have the folder path, so GetFileName(GetDirectoryName()) = author.
                                        if (parentNameOverride is null)
                                        {
                                            var parentDir = System.IO.Path.GetDirectoryName(bookFolder);
                                            if (!string.IsNullOrEmpty(parentDir))
                                                parentNameOverride = System.IO.Path.GetFileName(parentDir);
                                        }

                                        // Short folder-derived title: AudioAlbum tags often contain a
                                        // publisher subtitle ("Short Title: Series Name, Book N") that
                                        // MusicBrainz does not index.  The folder stores just the short
                                        // title after "(YYYY) - ", so prefer it as the primary search term.
                                        var folderName = System.IO.Path.GetFileName(bookFolder);
                                        var yearMatch = AudiobookFolderTitleRe.Match(folderName);
                                        if (yearMatch.Success)
                                            folderDerivedAltTitle = yearMatch.Groups[1].Value.Trim();
                                    }
                                }
                            }
                        }
                        catch { /* malformed JSON — leave null */ }
                    }

                    var fileScannedParent = parentNameOverride ?? row.MediaItem.Parent?.Name;
                    // For root items, pull any alternate names stored by a previous enrichment
                    // pass (e.g. Hardcover pen names) so we try all known name variants.
                    var storedAltNames = row.MediaItem.HierarchyLevel == 0
                        ? ExtractStoredAlternateNames(row.MediaItem.MetadataJson)
                        : null;

                    // Populate KnownExternalIds so artwork-only providers (e.g. Fanart.tv) can
                    // cross-reference TMDB / TVDB / MusicBrainz IDs without a text-search round-trip.
                    // Use GroupBy + First to safely handle rare duplicate-source rows that can arise
                    // after repeated merge/unmerge cycles (e.g. two "imdb" entries on one item).
                    var knownExternalIds = (await db.MediaExternalIds
                        .Where(e => e.MediaItemId == row.MediaItemId)
                        .ToListAsync(ct))
                        .GroupBy(e => e.Source.ToLowerInvariant())
                        .ToDictionary(g => g.Key, g => g.First().ExternalId);

                    // For child items (albums, seasons), also include parent external IDs prefixed
                    // with "parent_" so providers can cross-reference the parent's IDs.
                    // E.g. Fanart.tv needs the artist MBID (on the parent) to fetch album art.
                    if (row.MediaItem.ParentId is not null)
                    {
                        var parentIds = await db.MediaExternalIds
                            .Where(e => e.MediaItemId == row.MediaItem.ParentId)
                            .ToListAsync(ct);
                        foreach (var pid in parentIds)
                        {
                            var key = $"parent_{pid.Source.ToLowerInvariant()}";
                            knownExternalIds.TryAdd(key, pid.ExternalId);
                        }
                    }

                    var searchCtx = new MediaSearchContext(
                            Name:             row.MediaItem.Name,
                            Year:             ValidateYear(row.MediaItem.Year),
                            ParentName:       fileScannedParent,
                            GrandparentName:  row.MediaItem.Parent?.Parent?.Name,
                            ItemNumber:       row.MediaItem.Number,
                            HierarchyLevel:   row.MediaItem.HierarchyLevel,
                            FilenameStem:     filenameStem,
                            SiblingNames:     siblingNames,
                            AltTitles:        BuildAltTitles(
                                                  row.MediaItem.Name,
                                                  filenameStem,
                                                  folderDerivedAltTitle,
                                                  storedAltNames),
                            ChildNames:       childNames,
                            SubItemMetadata:  subItemMetadata,
                            MediaTypeName:    mediaTypeName,
                            KnownExternalIds: knownExternalIds.Count > 0 ? knownExternalIds : null,
                            KnownBirthYear:   MediaTypeRegistry.IsPersonType(mediaTypeName)
                                                  ? ExtractKnownBirthYear(row.MediaItem.MetadataJson)
                                                  : null,
                            KnownCreditTitles: MediaTypeRegistry.IsPersonType(mediaTypeName)
                                                  ? await LoadCreditedTitlesAsync(db, row.MediaItemId, ct)
                                                  : null,
                            KnownCreditExternalIds: MediaTypeRegistry.IsPersonType(mediaTypeName)
                                                  ? await LoadCreditedExternalIdsAsync(
                                                        db, row.MediaItemId, PluginIdHelper.ToSource(provider.PluginId), ct)
                                                  : null,
                            // This is the one call site whose Name/HierarchyLevel/ParentName/
                            // ChildNames above are all read directly off a real MediaItem row --
                            // see MediaSearchContext.IsRealHierarchyPosition's own doc.
                            IsRealHierarchyPosition: true);

                    searchQuery = DescribeSearch(searchCtx);

                    logger.LogDebug(
                        "Searching {Plugin} for item {ItemId} \"{Name}\" " +
                        "(level={Level}, year={Year}, parent={Parent})",
                        provider.PluginId, row.MediaItemId, row.MediaItem.Name,
                        searchCtx.HierarchyLevel, searchCtx.Year, searchCtx.ParentName ?? "(none)");

                    var searchResults = await ProviderCallGuard.CallAsync(
                        t => provider.SearchAsync(searchCtx, t), provider.PluginId, "SearchAsync",
                        (IReadOnlyList<ScoredCandidate>)[], msg => logger.LogWarning("{Msg}", msg), msg => logger.LogError("{Msg}", msg), ct);

                    // Capture candidates for diagnostics BEFORE GetByIdAsync might overwrite result.
                    // Keep the whole ScoredCandidate (not just .Metadata) so the diagnostics view
                    // below can show the plugin's own real Score/ScoreReason -- the actual numbers
                    // the confidence gate acted on -- instead of an independently re-derived score
                    // that has no relationship to what actually happened.
                    rawCandidates = searchResults.Take(5).ToList();

                    var topCandidate = searchResults.OrderByDescending(c => c.Score).FirstOrDefault();
                    if (topCandidate is not null)
                        logger.LogDebug(
                            "Search returned {Count} candidates for item {ItemId} \"{Name}\" " +
                            "— top: \"{TopTitle}\" ({TopId}) score={Score} reasons={Reasons}",
                            searchResults.Count, row.MediaItemId, row.MediaItem.Name,
                            topCandidate.Metadata.Title, topCandidate.Metadata.ExternalId,
                            topCandidate.Score, topCandidate.ScoreReason);
                    else
                        logger.LogDebug(
                            "Search returned 0 candidates for item {ItemId} \"{Name}\" (plugin={Plugin})",
                            row.MediaItemId, row.MediaItem.Name, provider.PluginId);

                    // Confidence gate: reject low-scoring matches outright rather than accepting
                    // whatever scored highest — a near-zero-score candidate is not a real match.
                    if (topCandidate is not null && topCandidate.Score < DefaultConfidenceThreshold)
                    {
                        logger.LogInformation(
                            "Enrichment rejected for item {ItemId} '{ItemName}': top candidate '{Title}' " +
                            "scored {Score} (below threshold {Threshold}) — leaving as NotFound.",
                            row.MediaItemId, row.MediaItem.Name, topCandidate.Metadata.Title,
                            topCandidate.Score, DefaultConfidenceThreshold);
                        gateRejection = $"The best candidate (\"{topCandidate.Metadata.Title}\") scored {topCandidate.Score}, " +
                                        $"below the confidence threshold of {DefaultConfidenceThreshold}.";
                        topCandidate = null;
                    }

                    // For file-scanner-created root items, require the matched title to cover at
                    // least 60% of the item's name tokens. Prevents fan-edit stubs whose names
                    // include a subtitle (e.g. "Alien - Darksteel Cut") from being silently
                    // identified as the canonical movie ("Alien") just because the first word
                    // matches. Sync-created items are exempt — their Name is already canonical.
                    // A candidate found through an identifier the item already holds is confirmed by that id, so the
                    // name check does not apply to it (see ScoredCandidate.IdentifierMatch).
                    if (topCandidate is not null
                        && !topCandidate.IdentifierMatch
                        && row.MediaItem.HierarchyLevel == 0
                        && IsFileScannerItem(row.MediaItem)
                        && !IsCandidateNameAcceptable(row.MediaItem.Name, topCandidate.Metadata))
                    {
                        gateRejection = $"The best candidate (\"{topCandidate.Metadata.Title}\") scored {topCandidate.Score}, " +
                                        "but its name has too little in common with this item's name (the word overlap is under 60%).";
                        logger.LogInformation(
                            "Enrichment skipped for item {ItemId} '{ItemName}': matched title '{MatchedTitle}' " +
                            "has insufficient token overlap with item name — leaving as NotFound. " +
                            "Use Fix Match to assign the correct identity manually.",
                            row.MediaItemId, row.MediaItem.Name, topCandidate.Metadata.Title);
                        topCandidate = null;
                    }

                    result = topCandidate?.Metadata;

                    // SearchAsync returns only search-index fields (no cover art).
                    // If we got a match, fetch the full entity so that PosterUrl
                    // and all other extended fields (genres, overview, etc.) are populated.
                    if (result is not null && !string.IsNullOrEmpty(result.ExternalId))
                    {
                        try
                        {
                            var fullResult = await ProviderCallGuard.CallAsync<MediaMetadata?>(
                                async t => (MediaMetadata?)await provider.GetByIdAsync(result.ExternalId, t), provider.PluginId, "GetByIdAsync", null, msg => logger.LogWarning("{Msg}", msg), msg => logger.LogError("{Msg}", msg), ct);
                            if (fullResult is not null && !string.IsNullOrEmpty(fullResult.ExternalId))
                                result = fullResult;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            // Log without stack trace — GetByIdAsync failures are usually transient
                            // network issues (timeouts, provider outages). The search result is still
                            // usable for identification; we'll get full metadata on the next refresh.
                            logger.LogWarning(
                                "Follow-up GetByIdAsync failed for ExternalId={ExternalId} ({ErrorType}: {ErrorMessage}); keeping search result",
                                result.ExternalId, ex.GetType().Name, ex.Message);
                        }
                    }
                }
            }

            if (result is null || string.IsNullOrEmpty(result.ExternalId))
            {
                if (forceRefreshHadMatch && !string.IsNullOrEmpty(forceRefreshOriginalId))
                {
                    // Fresh re-derivation/re-search found nothing that met the match
                    // threshold -- common for short/mononym names where every candidate
                    // title only partially overlaps (e.g. a one-word stage name scoring
                    // just under the cutoff against its own, already-correct, Wikipedia
                    // page). Don't downgrade a previously-working match to NotFound, but
                    // don't leave the item's data stale either -- re-fetch by the known-good
                    // id directly so a Refresh still picks up upstream data/formatting
                    // changes (confirmed live: a disambiguation-suffix-stripping fix never
                    // took effect for exactly this class of item until this direct re-fetch
                    // was added) even when the search step can't re-confirm the match itself.
                    logger.LogInformation(
                        "Force refresh found no new match for item {ItemId} (plugin={Plugin}); " +
                        "re-fetching previously-working match {ExternalId} directly",
                        row.MediaItemId, provider.PluginId, forceRefreshOriginalId);
                    try
                    {
                        result = await ProviderCallGuard.CallAsync<MediaMetadata?>(
                            async t => (MediaMetadata?)await provider.GetByIdAsync(forceRefreshOriginalId, t), provider.PluginId, "GetByIdAsync", null, msg => logger.LogWarning("{Msg}", msg), msg => logger.LogError("{Msg}", msg), ct);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        logger.LogWarning(
                            "Re-fetch of previously-working match {ExternalId} failed for item {ItemId}: {ErrorMessage}",
                            forceRefreshOriginalId, row.MediaItemId, ex.Message);
                    }

                    // Whether or not the re-fetch produced fresh data, keep the known-good id
                    // on the row rather than leaving it cleared -- the success block below
                    // overwrites this with result.ExternalId when the re-fetch did succeed.
                    // IsNullOrEmpty, not a bare null-coalesce (caught in code review 2026-09-03):
                    // a provider returning a non-null MediaMetadata with an EMPTY ExternalId
                    // (rather than throwing or returning null) would otherwise silently wipe the
                    // known-good id with "" instead of falling back to it -- `??` only triggers
                    // on null, not on an empty-but-non-null string.
                    row.ExternalId = !string.IsNullOrEmpty(result?.ExternalId) ? result!.ExternalId : forceRefreshOriginalId;
                }
                else
                {
                    logger.LogInformation(
                        "Enrichment not found: plugin={Plugin} item={ItemId} name={Name} query={Query} totalResults={Total}",
                        provider.PluginId, row.MediaItemId, row.MediaItem?.Name ?? "?",
                        searchQuery, result?.TotalResults ?? 0);
                    await RejectToNotFoundAsync(db, row, hadPriorMatch, errorMessage: null, ct);
                }
            }

            // Checked HERE -- right at the merge gate, after the force-refresh fallback above has
            // had its own chance to reassign `result` -- not earlier in the method. An earlier
            // attempt at this same check ran before the fallback block and was provably bypassed
            // by it: a rejected result with forceRefreshHadMatch=true falls into the fallback,
            // which re-fetches forceRefreshOriginalId (the SAME id that just conflicted) via
            // GetByIdAsync and reassigns `result` again, with nothing downstream re-checking it.
            // Placing the check at the single point every path converges on before merging closes
            // that gap. See FindExternalIdOwnerConflictAsync's own doc comment for why this needs
            // to run before MergeMetadata/ResolveAsync at all, not only at write time.
            MediaItem? conflictOwner = result is not null && !string.IsNullOrEmpty(result.ExternalId)
                ? await FindExternalIdOwnerConflictAsync(db, row.MediaItemId, result.ExternalId, ct, row.PluginId)
                : null;

            // A stub's claim on an external id is not a reason to reject a REAL item's own
            // independent match to that same id -- a stub only exists because a collection's
            // own provider-supplied parts list said this exact id belongs here, which is
            // corroborating evidence for a real item's match, not a conflict. Root-caused live
            // (2026-09-12): a freshly file-scanned real movie correctly resolved to the same
            // TMDB id as its collection's pre-existing stub, but was rejected right here as
            // "likely a duplicate" and permanently marked NotFound -- so it could never pick up
            // the id its own collection's stub already had, leaving the two permanently
            // unmerged. That's exactly the scenario MovieCollectionService's own real-vs-stub
            // reparenting logic exists to resolve, except that logic can never run for an item
            // that never gets its own matching external id in the first place. Treated as "no
            // conflict" (not merely logged and allowed through) so every branch below --
            // including the "conflictOwner is already known to be null here" skipConflictCheck
            // comment further down -- stays accurate without needing its own stub-awareness.
            //
            // Scoped to a NON-"people" owner (2026-09-15): every "people" item is created with
            // IsStub=true permanently (PersonResolutionService.ResolvePersonOnlyAsync's own stub
            // model -- nothing anywhere ever flips a person's IsStub back to false, unlike a
            // movie/show stub, which really does mean "not yet resolved"). Applying this bypass
            // to a people-type owner made the whole cross-item conflict guard silently inert for
            // the entire People catalog -- confirmed live: "Sharon Alexander" (two different
            // real actors' own TMDB records, credited on ReBoot and Munich respectively) both
            // got the identical Wikipedia page attached, because the "owner is just a stub, not
            // a real conflict" exemption fired for a person stub too. A person stub's claim on
            // an id is exactly as real and independent as the new item's own match -- it is
            // never provider-supplied corroborating evidence for ANOTHER person the way a
            // collection's parts-list stub is for a movie, so it must still count as a conflict.
            MediaItem? bypassedStub = null;
            if (conflictOwner is { IsStub: true } &&
                conflictOwner.MediaType?.IsPersonType != true)
            {
                bypassedStub = conflictOwner;
                conflictOwner = null;
            }

            if (conflictOwner is not null)
            {
                // Applies to every path that can reach this point, including Fix Match's manual
                // IdOverride (Step 0 above) -- an explicit user override still isn't safe to merge
                // when the chosen id is already claimed by a different item; silently attaching
                // this item's whole identity (title/overview/photo) to that id while skipping only
                // the media_external_ids write (the old write-time-only behavior) left the item
                // "Completed" with data that didn't actually belong to it and no external id to
                // show why. Rejecting the match outright and reporting why (rather than leaving
                // the reason to a server-log line the user never sees) is the safer, clearer
                // failure mode for both the automatic and manual-override paths.
                logger.LogWarning(
                    "Enrichment match rejected for item {ItemId} '{ItemName}' (plugin={Plugin}): " +
                    "matched external id {ExternalId} is already owned by media item {OtherId} " +
                    "('{OtherName}') -- likely a duplicate. Leaving unmatched instead of merging.",
                    row.MediaItemId, row.MediaItem?.Name, row.PluginId, result!.ExternalId,
                    conflictOwner.Id, conflictOwner.Name);
                await RejectToNotFoundAsync(db, row, hadPriorMatch,
                    $"Matched external id {result.ExternalId} already belongs to a different item " +
                    $"({conflictOwner.Id}, \"{conflictOwner.Name}\") -- likely a duplicate. Not merged.", ct);
            }
            else if (result is not null && !string.IsNullOrEmpty(result.ExternalId))
            {
                row.ExternalId      = result.ExternalId;
                row.Status          = EnrichmentStatus.Completed;
                row.LastCompletedAt = DateTime.UtcNow;
                row.ErrorMessage    = null;
                row.RetryCount      = 0;
                // Every plugin's raw result flows through here regardless of which provider
                // produced it, so this is the one place a bad URL (dead CDN domain, wrong
                // subdomain, stale/malformed link) can be caught before it's persisted and
                // shown to the user as if it were good data.
                await urlValidator.ValidateAndCleanAsync(result, ct);
                // A provider that describes its subject with far more records than an item can hold hands them over here: they are
                // saved (or queued for the background fetch) and removed, so none reaches item metadata. What the provider's own
                // record group already added to this item (its composition) is laid over the fresh result so a refresh keeps it.
                var recordStore = new Chronicle.Services.ProviderRecords.ProviderRecordStore(db);
                if (await recordStore.SaveFromResultAsync(row.PluginId, result, ct, row.MediaItem!.MediaType?.IsPersonType == true) > 0)
                {
                    // Records were queued: the one job that fetches them starts now unless it is running (a plugin without that task
                    // declared answers NotFound, which is fine).
                    using var schedulerScope = scopeFactory.CreateScope();
                    var scheduler = schedulerScope.ServiceProvider.GetService<ITaskSchedulerService>();
                    if (scheduler is not null)
                        _ = scheduler.TriggerNowAsync($"{row.PluginId}:fetch-referenced-records", CancellationToken.None);
                }
                result = await recordStore.OverlayStoredContributionAsync(row.PluginId, result, ct);
                MergeMetadata(row.MediaItem!, row.PluginId, result);
                await resolutionService.ResolveAsync(row.MediaItem!, db, ct);
                await ResolveCreditsAsync(db, row.MediaItem!, row.PluginId, result, ct);
                if (row.MediaItem!.MediaType?.IsPersonType == true)
                {
                    // Both the single "current" pick (PosterUrl) and every "poster"-tagged
                    // alternate in the provider's own gallery (TMDB's AdditionalImages) count as
                    // accumulated headshots -- otherwise only ever one photo per source ever
                    // reaches person_headshots, defeating the point of a picker.
                    var photos = new List<(string Url, string? ThumbnailUrl)>();
                    if (result.PosterUrl is not null) photos.Add((result.PosterUrl, null));
                    photos.AddRange(result.AdditionalImages
                        .Where(i => i.Type == "poster")
                        .Select(i => (i.Url, (string?)i.ThumbnailUrl)));
                    await personResolutionService.RecordOwnPortraitAsync(
                        db, row.MediaItem!, photos, PluginIdHelper.ToSource(row.PluginId), ct);

                    // Catch a mixed-up person the moment the evidence exists instead of at the next
                    // nightly run: a freshly fetched provider partition (typically TMDB's, which
                    // carries a birth date) may now prove an earlier name-searched Wikipedia article
                    // belongs to a different person. Skipped for Wikipedia's own row (its search
                    // already hard-rejects a known conflicting birth year) and when the splitter
                    // isn't registered (unit tests construct this service directly).
                    if (!row.PluginId.EndsWith(".wikipedia", StringComparison.OrdinalIgnoreCase))
                    {
                        await using var splitScope = scopeFactory.CreateAsyncScope();
                        var splitter = splitScope.ServiceProvider.GetService<PersonIdentitySplitService>();
                        if (splitter is not null)
                            await splitter.CheckAndSplitAsync(db, resolutionService, row.MediaItem!, ct);
                    }
                }
                // Keep media_external_ids in sync with the enrichment result so that
                // Fix Match (which calls this path with an IdOverride) actually persists
                // the new TMDB ID — not just the enrichment tracking row. skipConflictCheck: true
                // because conflictOwner is already known to be null here -- re-running the same
                // query UpsertExternalIdForEnrichmentAsync would otherwise do is redundant work
                // on every successful match, not just the rare conflicting one.
                // A provider's placeholder for the very book this item has just been matched to, in the same series, is the same
                // book: it goes now, not at the next weekly series check, so the series never shows both.
                if (bypassedStub is not null) await AbsorbSeriesPlaceholderAsync(db, row.MediaItemId, bypassedStub.Id, ct);
                await UpsertExternalIdForEnrichmentAsync(db, row.MediaItemId, result.ExternalId, ct, row.PluginId,
                    skipConflictCheck: true);
                // Cascade cross-ref IDs from this enrichment result to any other installed plugin
                // that declares it can accept that ID format. This ensures, for example, that a
                // successful TMDB enrichment seeds SIMKL and Trakt rows with the TMDB ID so they
                // can look up directly rather than falling back to a text search.
                await SeedCrossRefEnrichmentRowsAsync(db, row.MediaItemId, result, row.PluginId,
                    row.MediaItem!.MediaType?.Name, allProviders, ct);
                await RecordAlternateNamesAsync(db, row.MediaItem!, result.AlternateNames, row.PluginId, ct);
                // If this is a TMDB movie enrichment, ensure collection parent exists and re-parent if needed.
                // Stubs are skipped — they're placeholders and must not trigger further collection creation.
                //
                // A collection intentionally created via the Add Collection page -- or already
                // linked to a real TMDB collection -- must never be treated as a plain movie for
                // re-parenting purposes, even while it still has zero members. Without this, a
                // brand-new empty collection whose OWN Fix Match/TMDB match happens to resolve to
                // a movie that itself belongs to some unrelated TMDB collection (exactly what
                // happened when "Metallica: S&M Collection" matched a single movie ID) would get
                // silently reparented UNDER that unrelated collection by EnsureCollectionParentAsync
                // below, destroying it as its own container. Mirrors the frontend's
                // isKnownCollection check (MediaDetailPage.tsx) on the backend, and is the same
                // container check merge eligibility and scraper candidate matching now share.
                var isKnownCollection = !row.MediaItem!.IsStub &&
                    await movieCollectionService.IsCollectionContainerAsync(db, row.MediaItemId, ct);

                // Load MediaType navigation if not already present (needed by EnsureCollectionParentAsync).
                if (!row.MediaItem!.IsStub && !isKnownCollection)
                {
                    if (row.MediaItem!.MediaType is null)
                        await db.Entry(row.MediaItem).Reference(m => m.MediaType).LoadAsync(ct);
                    await movieCollectionService.EnsureCollectionParentAsync(db, row.MediaItem!, row.PluginId, ct);
                }

                // After re-parenting under a collection, create stub entries for missing collection movies.
                // Reload the collection ExternalIds (set by EnsureCollectionParentAsync) so the stub
                // lookup can find the right collection:{id}.
                if (!row.MediaItem!.IsStub && row.MediaItem!.ParentId.HasValue)
                {
                    var collectionItem = await db.MediaItems
                        .Include(m => m.ExternalIds)
                        .Include(m => m.MediaType)
                        .FirstOrDefaultAsync(m => m.Id == row.MediaItem.ParentId!.Value, ct);
                    if (collectionItem is not null)
                        await movieCollectionService.EnsureCollectionStubsAsync(db, collectionItem, provider, ct, allProviders);
                }

                logger.LogInformation(
                    "Enrichment matched: plugin={Plugin} item={ItemId} \"{Name}\" (level={Level}) → {ExternalId} \"{MatchedTitle}\"",
                    provider.PluginId, row.MediaItemId, row.MediaItem?.Name ?? "?",
                    row.MediaItem?.HierarchyLevel ?? -1, result.ExternalId, result.Title);

                completedMeta = result;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (PluginRunStoppedException ex)
        {
            // Not this item's doing: leave it exactly as it was and let the run end.
            logger.LogInformation("Enrichment stopped by plugin {PluginId} at item {ItemId}: {Message}",
                row.PluginId, row.MediaItemId, ex.Message);
            if (row.LastCompletedAt == before.LastCompletedAt)   // nothing was matched before the stop
                (row.Status, row.ExternalId, row.ErrorMessage) = (before.Status, before.ExternalId, before.ErrorMessage);
            row.LastAttemptedAt = before.LastAttemptedAt;
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (PluginAuthException ex)
        {
            // Authentication failure — terminal immediately, no retries.
            // The user must fix the plugin's credentials before enrichment can proceed.
            logger.LogWarning(
                "Plugin auth failure for item {ItemId} plugin {PluginId}: {ErrorMessage}",
                row.MediaItemId, row.PluginId, ex.Message);
            row.Status       = EnrichmentStatus.AuthFailed;
            row.ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            // A 404 from the provider means "this item definitively does not exist upstream" —
            // treat as NotFound rather than a transient error so retries are not wasted.
            // Example: TMDB seasons/episodes that are not yet in TMDB's database return 404.
            // A KeyNotFoundException from a STORED (cross-ref-seeded) id no longer reaches this
            // catch at all -- Step 1 above now clears it and falls through to a real search
            // instead of treating "this one cross-reference is missing" as "this item doesn't
            // exist" (see that catch block's own doc for the live case that proved those aren't
            // the same thing).
            if (ex is HttpRequestException httpEx &&
                httpEx.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                logger.LogInformation(
                    "Enrichment not found: plugin={Plugin} item={ItemId} \"{Name}\" — provider returned 404",
                    row.PluginId, row.MediaItemId, row.MediaItem?.Name ?? "?");
                await RejectToNotFoundAsync(db, row, hadPriorMatch, ex.Message, ct);
            }
            else if (ex is InvalidOperationException)
            {
                // Plugin threw "not configured" or similar setup failure — retrying won't help.
                // Mark as Skipped so the batch doesn't keep retrying a misconfigured plugin.
                logger.LogInformation(
                    "Enrichment skipped for item {ItemId} plugin {PluginId}: {ErrorMessage}",
                    row.MediaItemId, row.PluginId, ex.Message);
                row.Status       = EnrichmentStatus.Skipped;
                row.ErrorMessage = ex.Message;
            }
            else if (ex is HttpRequestException rateLimitEx &&
                     rateLimitEx.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                // The provider itself is rate-limited right now -- this item did nothing wrong,
                // so don't touch Status/RetryCount (a rate-limit hit must never count toward
                // MaxRetries -- three of these in a row would otherwise push a perfectly fine
                // item to Exhausted forever, purely from bad timing). Reset LastAttemptedAt so
                // this row is immediately eligible again once the provider's cooldown clears,
                // rather than waiting out RetryWindow like a real failure would.
                // Rethrown (not swallowed here, unlike every branch above) specifically so
                // EnrichPendingAsync's batch loop can catch ProviderUnavailableException and
                // stop calling this plugin for the rest of the pass -- otherwise every other
                // queued item behind this one in the same 429 window would hit this exact
                // branch too, one doomed call at a time, for no benefit.
                logger.LogInformation(
                    "Enrichment paused for plugin {PluginId}: rate-limited ({ErrorMessage}) -- " +
                    "item {ItemId} left as Pending, stopping this pass",
                    row.PluginId, ex.Message, row.MediaItemId);
                row.LastAttemptedAt = null;
                throw new ProviderUnavailableException(row.PluginId, ex.Message, RetryAfterOf(ex));
            }
            else if (ex is HttpRequestException networkEx && networkEx.StatusCode is null)
            {
                // No HTTP response was ever received -- StatusCode is only populated from an
                // actual response, so null here means the request failed at the transport level:
                // DNS resolution ("No such host is known"), connection refused, TLS handshake
                // failure, etc. Confirmed live (2026-09-04): a brief DNS outage right around a
                // server restart failed TMDB, TVMaze, and Wikipedia enrichment simultaneously for
                // the same newly-scanned episode, each with an unrelated host but the identical
                // "No such host is known" error -- proof it was the machine's own resolver, not
                // three providers coincidentally going down at once.
                //
                // Per-user request (2026-09-04): "if there is network trouble, I would rather
                // that the pending items stay pending so we don't lose the ability to scan them."
                // Handled exactly like the 429 branch above and for the same reason -- this is
                // not the item's fault or even necessarily this plugin's fault, so it must not
                // burn RetryCount toward Exhausted, and there is no point grinding through the
                // rest of this pass's items one identical connection failure at a time.
                logger.LogInformation(
                    "Enrichment paused for plugin {PluginId}: network error reaching provider " +
                    "({ErrorMessage}) -- item {ItemId} left as Pending, stopping this pass",
                    row.PluginId, ex.Message, row.MediaItemId);
                row.LastAttemptedAt = null;
                throw new ProviderUnavailableException(row.PluginId, ex.Message, RetryAfterOf(ex));
            }
            else
            {
                // Include stack trace only for unexpected errors; HTTP/timeout errors are self-describing.
                // Note: HttpClient timeout throws TaskCanceledException with its own internal token —
                // that is NOT an external cancellation and must be caught here so the batch continues.
                var isExpected = ex is HttpRequestException or TaskCanceledException or TimeoutException
                                                            or OperationCanceledException;
                if (isExpected)
                    logger.LogWarning(
                        "Enrichment failed for item {ItemId} plugin {PluginId}: {ErrorType}: {ErrorMessage}",
                        row.MediaItemId, row.PluginId, ex.GetType().Name, ex.Message);
                else
                    logger.LogWarning(ex, "Enrichment failed for item {ItemId} plugin {PluginId}",
                        row.MediaItemId, row.PluginId);
                row.RetryCount++;
                row.ErrorMessage = ex.Message;
                row.Status = row.RetryCount >= row.MaxRetries
                    ? EnrichmentStatus.Exhausted
                    : EnrichmentStatus.Failed;
            }
        }

        // ── Capture diagnostics ────────────────────────────────────────────────
        try
        {
            var candidates = rawCandidates
                .Select(c => new EnrichCandidate(
                    c.Metadata.Title, c.Metadata.Year, c.Metadata.ExternalId, c.Score, c.ScoreReason))
                .OrderByDescending(c => c.TotalScore)
                .ToList();

            var failureReason = row.Status switch
            {
                // A matched-but-rejected-as-a-duplicate result (see the conflictOwner branch
                // above) already carries its own specific, accurate row.ErrorMessage -- checked
                // first so it isn't shadowed by the generic candidate-count messages below, which
                // would otherwise claim "no candidates met the threshold" (false: one did, and
                // "Use Fix Match" is actively bad advice here since Fix Match hits the identical
                // rejection) or "no results returned" (also false: the provider returned a real
                // result) for a case that is neither.
                EnrichmentStatus.NotFound when !string.IsNullOrEmpty(row.ErrorMessage) => row.ErrorMessage,
                // "No results" is only true when the provider genuinely returned nothing --
                // rawCandidates.Count > 0 means candidates DID come back but were rejected by
                // the confidence gate or title-overlap check further up. Reporting both cases
                // with the same "no results" text was actively misleading: the candidate list
                // shown right below this message could contain the correct match.
                EnrichmentStatus.NotFound when gateRejection is not null =>
                    gateRejection + " Use Fix Match to pick one manually if it's correct.",
                EnrichmentStatus.NotFound when rawCandidates.Count > 0 =>
                    $"{rawCandidates.Count} candidate(s) were returned but none met the confidence " +
                    "threshold to be auto-selected. Use Fix Match to pick one manually if it's correct.",
                EnrichmentStatus.NotFound  => "No results returned by the provider for this search query.",
                EnrichmentStatus.Failed    => row.ErrorMessage ?? "Provider call threw an exception.",
                EnrichmentStatus.Exhausted => "Maximum retries reached with no successful match.",
                EnrichmentStatus.Completed when options.IdOverride is not null => "Matched by a manual Fix Match.",
                EnrichmentStatus.Completed => "Matched successfully.",
                _ => string.Empty
            };

            var diag = new EnrichDiagnostics(
                searchQuery,
                rawCandidates.Count,
                DefaultConfidenceThreshold,
                failureReason,
                candidates,
                ReadScannerSignals(row.MediaItem),
                options.IdOverride is null ? null : new ManualFixInfo(
                    DateTime.UtcNow, options.IdOverride.Trim(), manualFixPreviousId, row.MediaItem?.Name, row.MediaItem?.Year,
                    row.MediaItem?.Parent?.Name, row.MediaItem?.Parent?.Parent?.Name, row.MediaItem?.MediaType?.Name, row.MediaItem?.HierarchyLevel));

            row.DiagnosticsJson = JsonSerializer.Serialize(diag,
                MetadataBlobOptions);
        }
        catch (Exception diagEx)
        {
            logger.LogWarning(diagEx,
                "Failed to build enrichment diagnostics for item {ItemId}", row.MediaItemId);
        }

        await db.SaveChangesAsync(ct);

        // Single-item callers (Refresh, Fix Match, Resync All) default Cascade to true.
        // The batch pass (EnrichPendingAsync) passes Cascade: false — it already walks the
        // full hierarchy itself via its own parent-then-child ordered loop, so recursing here
        // too would process every child twice.
        if (options.Cascade)
            await CascadeToChildrenAsync(db, provider, pluginId, row.MediaItem!, options, ct, allProviders);

        return completedMeta;
    }

    /// <summary>
    /// Sets a row to NotFound and, when <paramref name="hadPriorMatch"/> is true, clears this
    /// plugin's own MetadataJson blob and re-resolves the item -- so a match this call is
    /// invalidating can never keep contributing its old title/overview/poster via
    /// MetadataResolutionService's priority walk once nothing backs it any more. Also drops the
    /// item's own MediaExternalIds row for this plugin's source, so it stops claiming an id that
    /// (in the conflict-rejection case) FindExternalIdOwnerConflictAsync may have just proven
    /// belongs to a different item -- left in place, that stale row could trip the same conflict
    /// check again on a future pass.
    ///
    /// Centralizes the fix for the three ways EnrichItemCoreLockedAsync can reject a row to
    /// NotFound (an empty re-search, a provider 404, or an id already owned by a different item).
    /// Code review (2026-09-28) caught the first version of this fix only covering the third one
    /// inline -- a previously-Completed row reaching either of the other two through Fix Match's
    /// own IdOverride (excluded from forceRefreshHadMatch's own check) or a stored id that fails
    /// the stored-id shape check hit the exact same stale-blob bug, just through a different door.
    /// See hadPriorMatch's own call-site doc for why it, not forceRefreshHadMatch, is the right
    /// signal for "did this row actually have a real match to invalidate."
    /// </summary>
    private async Task RejectToNotFoundAsync(
        ChronicleDbContext db, MediaItemEnrichment row, bool hadPriorMatch, string? errorMessage, CancellationToken ct)
    {
        row.Status       = EnrichmentStatus.NotFound;
        row.ErrorMessage = errorMessage;
        if (!hadPriorMatch || row.MediaItem is null) return;

        row.MediaItem.MetadataJson = PluginIdHelper.RemoveProviderBlob(
            row.MediaItem.MetadataJson, row.PluginId, out var blobRemoved);

        var staleExternalIds = await db.MediaExternalIds
            .Where(e => e.MediaItemId == row.MediaItemId && e.Source == PluginIdHelper.ToSource(row.PluginId))
            .ToListAsync(ct);
        if (staleExternalIds.Count > 0)
            db.MediaExternalIds.RemoveRange(staleExternalIds);

        if (blobRemoved || staleExternalIds.Count > 0)
            await resolutionService.ResolveAsync(row.MediaItem, db, ct);
    }

    /// <summary>
    /// Thrown only by EnrichItemCoreLockedAsync's own 429/network-error branches to signal "this
    /// plugin is unreachable right now (rate-limited or a connectivity failure), stop calling it
    /// for the rest of this pass" -- caught exclusively by EnrichPendingAsync's batch loops,
    /// which break out of the current pass without treating it as a per-item failure. See those
    /// branches' own doc for why neither case may count toward an item's RetryCount.
    /// </summary>
    private sealed class ProviderUnavailableException : Exception
    {
        public string PluginId { get; }
        /// <summary>How long the provider itself asked us to wait, when it said (<c>Data["RetryAfter"]</c> on the plugin's exception).</summary>
        public TimeSpan? RetryAfter { get; }
        public ProviderUnavailableException(string pluginId, string message, TimeSpan? retryAfter = null) : base(message)
        {
            PluginId = pluginId;
            RetryAfter = retryAfter;
        }
    }

    private static EnrichScannerSignals? ReadScannerSignals(MediaItem? item)
    {
        if (item?.MetadataJson is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(item.MetadataJson);
            if (!doc.RootElement.TryGetProperty("fileScanner", out var fs)) return null;
            string? folder = fs.TryGetProperty("folderPath", out var fp) ? fp.GetString() : null;
            bool hasPoster = fs.TryGetProperty("localPosterPath", out var lp)
                             && lp.ValueKind == JsonValueKind.String
                             && !string.IsNullOrEmpty(lp.GetString());
            return new EnrichScannerSignals(folder, hasPoster, null);
        }
        catch { return null; }
    }

    /// <summary>
    /// Marks Pending rows for <paramref name="pluginId"/> as Skipped when their MediaItem's
    /// type isn't in <paramref name="supportedRawTypes"/>. These rows are permanently excluded
    /// by <see cref="EnrichPendingAsync"/>'s own per-pass WHERE clause and can never become
    /// eligible, so leaving them Pending means they'd sit there forever as noise (or worse,
    /// keep the batch loop's "Pending rows remain, do another pass" guard spinning forever —
    /// see the call site before that loop for why this must run first, not just after).
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex ConflictOwnerRe =
        new(@"already belongs to a different item \((\d+),", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The id of the item named in a "... already belongs to a different item (id, "name") ..." rejection message,
    /// or null when the message is not one. Lets the item page say which item already has the match.</summary>
    public static int? ParseConflictOwnerId(string? errorMessage)
    {
        if (string.IsNullOrEmpty(errorMessage)) return null;
        var m = ConflictOwnerRe.Match(errorMessage);
        return m.Success && int.TryParse(m.Groups[1].Value, out var id) ? id : null;
    }

    /// <summary>Plugins whose refused rows have all been looked at and none qualified: nothing new can qualify until the next start,
    /// because the same rule no longer refuses such rows.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _requeueScanDone = new();

    /// <summary>
    /// Puts back in the queue the rows that were refused because another item held the same provider id, when that
    /// other item turns out to be the same work in another format (a book and its audiobook, see
    /// <see cref="IsSameWorkTypePair"/>) or the same recording on another album (see <see cref="SharedIdScope"/>). They were marked
    /// not found for good under the old rule; a genuine duplicate is left refused, so nothing is re-searched on every run.
    /// </summary>
    private async Task RequeueSameWorkConflictsAsync(ChronicleDbContext db, string pluginId, CancellationToken ct)
    {
        if (_requeueScanDone.ContainsKey(pluginId)) return;
        var groups = await LoadSameWorkTypeGroupsAsync(db, ct);
        var scopes = await LoadSharedIdScopesAsync(db, ct);
        var entityGroups = await LoadSameEntityGroupsAsync(db, ct);
        var names = groups.SelectMany(g => g).Concat(scopes.Select(sc => sc.MediaType))
            .Concat(entityGroups.SelectMany(g => g.MediaTypes)).Select(n => n.ToLower()).Distinct().ToList();
        if (names.Count == 0) { _requeueScanDone[pluginId] = true; return; }

        // A bounded number per run: a large library can hold tens of thousands of these (every track that also sits on a
        // greatest hits), and each run takes the next batch. Rows that do not qualify (a genuine duplicate) are skipped by
        // paging on the id, so they never starve the ones behind them.
        const int PerRun = 2000;
        var requeued = 0;
        var lastId = 0;
        var exhausted = false;

        while (requeued < PerRun)
        {
            var rows = await db.MediaEnrichments
                .Include(e => e.MediaItem).ThenInclude(m => m!.MediaType)
                .Include(e => e.MediaItem).ThenInclude(m => m!.Parent).ThenInclude(p => p!.Parent)
                .Where(e => e.Id > lastId && e.PluginId == pluginId && e.Status == EnrichmentStatus.NotFound &&
                            e.ErrorMessage != null && e.ErrorMessage.Contains("already belongs to a different item") &&
                            e.MediaItem != null && e.MediaItem.MediaType != null &&
                            names.Contains(e.MediaItem.MediaType.Name.ToLower()))
                .OrderBy(e => e.Id)
                .Take(2000)
                .ToListAsync(ct);
            if (rows.Count == 0) { exhausted = true; break; }
            lastId = rows[^1].Id;

            var ownerIds = rows
                .Select(r => ConflictOwnerRe.Match(r.ErrorMessage!))
                .Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value)).Distinct().ToList();
            var owners = (await db.MediaItems.AsNoTracking().Include(m => m.MediaType)
                .Include(m => m.Parent).ThenInclude(p => p!.Parent)
                .Where(m => ownerIds.Contains(m.Id)).ToListAsync(ct)).ToDictionary(o => o.Id);

            foreach (var row in rows)
            {
                var m = ConflictOwnerRe.Match(row.ErrorMessage!);
                if (!m.Success || !owners.TryGetValue(int.Parse(m.Groups[1].Value), out var owner)) continue;
                var item = row.MediaItem!;
                if (!(IsSameWorkTypePair(groups, item.MediaType!.Name, owner.MediaType?.Name) || IsSharedIdPair(scopes, item, owner)
                      || IsSameEntityPair(entityGroups, item, owner))) continue;
                row.Status = EnrichmentStatus.Pending;
                row.ErrorMessage = null;
                row.RetryCount = 0;
                requeued++;
            }
            await db.SaveChangesAsync(ct);
            // Detach what was just looked at so a large pass does not hold every row in memory.
            db.ChangeTracker.Clear();
        }

        if (requeued > 0)
            logger.LogInformation(
                "EnrichPendingAsync: re-queued {Count} row(s) for plugin {PluginId} that were refused only because the same work or recording is on another item",
                requeued, pluginId);
        if (exhausted && requeued == 0) _requeueScanDone[pluginId] = true;
    }

    /// <summary>
    /// Deletes this plugin's enrichment rows whose media item no longer exists, whatever their status. The table's
    /// foreign key cascades on delete, but a row can still outlive its item (SQLite enforces foreign keys per
    /// connection, and some delete paths run without it). A Pending orphan is never eligible -- it has no item to
    /// enrich -- and kept the batch loop retrying forever; the others are only noise in the plugin's counts.
    /// </summary>
    private async Task RemoveOrphanedRowsAsync(ChronicleDbContext db, string pluginId, CancellationToken ct)
    {
        var orphans = await db.MediaEnrichments
            .Where(e => e.PluginId == pluginId && !db.MediaItems.Any(m => m.Id == e.MediaItemId))
            .ToListAsync(ct);
        if (orphans.Count == 0) return;

        db.MediaEnrichments.RemoveRange(orphans);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("EnrichPendingAsync: removed {Count} enrichment row(s) for plugin {PluginId} whose media item no longer exists", orphans.Count, pluginId);
    }

    /// <summary>
    /// REMOVES (not merely marks Skipped) every row -- ANY status, not just Pending -- for a
    /// KNOWN COLLECTION CONTAINER (see GetCollectionContainerIdsForExclusionAsync for the two
    /// ways an item qualifies), for every plugin uniformly. All statuses, not just Pending, since
    /// 2026-09-09: a row that already reached NotFound/Failed/Exhausted before this sweep last
    /// ran (or before an item was recognized as a container at all) used to sit there forever --
    /// this sweep only ever pruned Pending rows, so nothing retroactively cleaned an existing
    /// backlog. "A collection container can never
    /// be enriched the normal way" (Chronicle/CLAUDE.md) was previously only true BY ACCIDENT for
    /// TMDB/FanartTV -- their own id-format checks happen to reject a "collection:" prefixed
    /// reference, so their generic per-item search never matched anything. Nothing stopped a
    /// plugin with no such prefix check (Wikipedia) from running its normal name-based search
    /// against a collection anyway, matching whatever real article scores best -- almost always
    /// the FIRST individual work in the franchise, not the collection itself. Confirmed live
    /// (2026-09-05): "The Fast and the Furious" collection (real TMDB identity "The Fast and
    /// the Furious Collection", via the dedicated MovieCollectionService.EnsureCollectionStubsAsync
    /// path, completely independent of this generic loop) had its own displayed Name overwritten
    /// with Wikipedia's title for the 2001 film alone, "The Fast and the Furious (2001 film)" --
    /// wrong twice over: the raw disambiguator, and the wrong article entirely for a container
    /// representing 11+ films. No plugin's real collection data flows through this generic
    /// per-item loop (TMDB's own genuine collection title/art arrives via EnsureCollectionStubsAsync
    /// instead), so excluding collections here loses nothing.
    ///
    /// Originally just set Status = Skipped -- per-user correction (2026-09-08), made about a
    /// different but structurally identical case (SIMKL season/episode rows) and applied here for
    /// the same reason: "if they're not meant for [this plugin], they should not be in the
    /// [plugin's] queue... REMOVE them. Not skip them." A row for a (plugin, item) pair that can
    /// NEVER become eligible, for a structural reason that has nothing to do with this plugin's
    /// own capability (a collection container isn't a real per-item search target for ANY
    /// plugin), has nothing worth keeping a historical record of. Deleted outright instead,
    /// mirroring the existing staleSkipped prune in SeedEnrichmentRowsFromExternalIdsAsync.
    /// </summary>
    private async Task RemoveCollectionContainersPendingAsync(
        ChronicleDbContext db, string pluginId, CancellationToken ct)
    {
        var collectionItemIds = await GetCollectionContainerIdsForExclusionAsync(db, ct);
        if (collectionItemIds.Count == 0) return;

        await ClearMatchesThatCannotDescribeACollectionAsync(db, pluginId, collectionItemIds, ct);

        // ANY status, not just Pending/tagged-Skipped -- confirmed live (2026-09-09, per-user
        // report on "Black Sheep collection"): a row that reached NotFound (or Failed/Exhausted)
        // BEFORE this item was recognized as a container -- e.g. before GetCollectionContainer
        // IdsForExclusionAsync's own children-based arm existed, or simply before this sweep's
        // most recent run -- sat there forever, since only Pending rows were ever swept. Once an
        // item is a confirmed container, no status it can be in is worth keeping: no provider
        // will ever match a container's own made-up title, regardless of what a stale row says.
        var toRemove = await db.MediaEnrichments
            .Where(x => x.PluginId == pluginId && collectionItemIds.Contains(x.MediaItemId))
            .ToListAsync(ct);
        if (toRemove.Count == 0) return;

        db.MediaEnrichments.RemoveRange(toRemove);
        await db.SaveChangesAsync(ct);
        logger.LogInformation(
            "EnrichPendingAsync: removed {Count} items from the queue for {PluginId} -- known collection containers",
            toRemove.Count, pluginId);
        db.ChangeTracker.Clear();
    }

    /// <summary>
    /// Sources with no notion of a collection at all: whatever they hold for a collection-level item is a single title that the item's
    /// name happened to match, never the collection. (IMDb lists films, series, episodes and games, but has no "Battlestar Galactica
    /// game collection".) Providers that do have collections (TMDB, IGDB) are not listed: their collection data is real.
    /// </summary>
    private static readonly HashSet<string> SourcesWithNoCollections = new(StringComparer.OrdinalIgnoreCase) { "imdb" };

    /// <summary>
    /// A series container is often named exactly like the series' first game ("Battlestar Galactica", "Armored Core", "Baldur's Gate"),
    /// so before the sweep above existed a provider matched the CONTAINER to that single title. The sweep removed such a container's
    /// queue rows but left the match itself behind, so the collection-level page kept showing a single game's entry (found 2026-11-07:
    /// IMDb's video game on the Battlestar Galactica collection). For a source that cannot describe a collection, the match is
    /// cleared exactly as Clear Match does: its external id, its stored data, the id its row remembers; then the item is re-resolved
    /// from what remains.
    /// </summary>
    private async Task ClearMatchesThatCannotDescribeACollectionAsync(
        ChronicleDbContext db, string pluginId, HashSet<int> collectionItemIds, CancellationToken ct)
    {
        var source = PluginIdHelper.ToSource(pluginId);
        if (!SourcesWithNoCollections.Contains(source)) return;

        var ids = collectionItemIds.ToList();
        var items = await db.MediaItems
            .Include(m => m.ExternalIds)
            .Where(m => ids.Contains(m.Id)
                        && (m.ExternalIds.Any(e => e.Source == source)
                            || (m.MetadataJson != null && m.MetadataJson.Contains(pluginId))))
            .ToListAsync(ct);

        foreach (var item in items)
        {
            var staleIds = item.ExternalIds.Where(e => string.Equals(e.Source, source, StringComparison.OrdinalIgnoreCase)).ToList();
            item.MetadataJson = PluginIdHelper.RemoveProviderBlob(item.MetadataJson, pluginId, out var blobRemoved);
            if (staleIds.Count == 0 && !blobRemoved) continue;

            db.MediaExternalIds.RemoveRange(staleIds);
            var rows = await db.MediaEnrichments
                .Where(e => e.MediaItemId == item.Id && e.PluginId == pluginId && e.ExternalId != null)
                .ToListAsync(ct);
            foreach (var row in rows) row.ExternalId = null;

            item.UpdatedAt = DateTime.UtcNow;
            await resolutionService.ResolveAsync(item, db, ct);
            await db.SaveChangesAsync(ct);
            logger.LogInformation(
                "EnrichPendingAsync: cleared the {Source} match ({Ids}) from collection-level item {ItemId} \"{Name}\" -- {Source} has no collections, so it was a single title the name matched",
                source, string.Join(", ", staleIds.Select(e => e.ExternalId)), item.Id, item.Name, source);
        }
    }

    /// <summary>
    /// Media item ids that are collection containers for enrichment-exclusion purposes.
    /// Two ways an item qualifies:
    ///   1. It already has a "collection:" external id (a real TMDB collection match, set by
    ///      MovieCollectionService.EnsureCollectionParentAsync/EnsureCollectionStubsAsync) --
    ///      the check this method's callers used exclusively before.
    ///   2. It's a movie-shaped item (MediaType.SupportsCollections AND HierarchyLevels == 1 --
    ///      "movies", "anime_movies", "fanedits") sitting at the top level with at least one real
    ///      child, but with NO "collection:" id yet -- e.g. created via file-scanner import as a
    ///      parent+children structure without ever going through a TMDB collection match.
    ///      Root-caused live (2026-09-09): "Mobile Suit Gundam: The Origin Collection" has 6 real
    ///      child films but zero external ids, so arm 1 alone never caught it -- it sat in
    ///      chronicle.plugin.simkl/tmdb/fanarttv's queues forever, permanently NotFound, since no
    ///      provider can ever match a container's own made-up title. Deliberately gated on
    ///      SupportsCollections, not just "has children": a TV/anime show's children are seasons,
    ///      not collection members, and must keep going through the normal per-item search.
    ///      HierarchyLevels == 1 further narrows this to a type whose level-0 item genuinely has
    ///      no identity of its own -- "audiobooks" also carries SupportsCollections (for its own
    ///      SERIES-level grouping) but is a 3-level Author->Series->Book type, so without this a
    ///      real author (a real person Hardcover can look up on its own) was wrongly excluded from
    ///      its own enrichment for the "crime" of having series children (root-caused live
    ///      2026-09-28: Isaac Asimov had zero Hardcover enrichment despite the plugin supporting
    ///      author lookups, while every one of his series and books enriched normally).
    /// </summary>
    private static async Task<HashSet<int>> GetCollectionContainerIdsForExclusionAsync(
        ChronicleDbContext db, CancellationToken ct)
    {
        var byExternalId = await db.MediaExternalIds
            .Where(e => e.ExternalId.StartsWith("collection:"))
            .Select(e => e.MediaItemId)
            .ToListAsync(ct);

        var byUnlinkedChildren = await db.MediaItems
            .Where(m => m.HierarchyLevel == 0
                     && m.MediaType != null && m.MediaType.SupportsCollections && m.MediaType.HierarchyLevels == 1
                     && db.MediaItems.Any(c => c.ParentId == m.Id))
            .Select(m => m.Id)
            .ToListAsync(ct);

        var result = new HashSet<int>(byExternalId);
        result.UnionWith(byUnlinkedChildren);
        return result;
    }

    private async Task MarkUnsupportedPendingAsSkippedAsync(
        ChronicleDbContext db, string pluginId, HashSet<string> supportedRawTypes, CancellationToken ct)
    {
        if (supportedRawTypes.Count == 0) return;

        var unsupportedPending = await db.MediaEnrichments
            .Include(x => x.MediaItem).ThenInclude(m => m!.MediaType)
            .Where(x => x.PluginId == pluginId &&
                        x.Status == EnrichmentStatus.Pending &&
                        (x.MediaItem!.MediaType == null ||
                         !supportedRawTypes.Contains(x.MediaItem!.MediaType!.Name)))
            .ToListAsync(ct);

        if (unsupportedPending.Count == 0) return;

        foreach (var row in unsupportedPending)
        {
            row.Status       = EnrichmentStatus.Skipped;
            row.ErrorMessage = $"Media type '{row.MediaItem?.MediaType?.Name ?? "unknown"}' " +
                               $"is not supported by plugin '{pluginId}'.";
        }
        await db.SaveChangesAsync(ct);
        logger.LogInformation(
            "EnrichPendingAsync: marked {Count} items as Skipped for {PluginId} — " +
            "media type not supported by this plugin",
            unsupportedPending.Count, pluginId);
        db.ChangeTracker.Clear();
    }

    /// <summary>
    /// REMOVES (not merely marks Skipped) Pending rows -- and any already-Skipped row a
    /// previous build of this method stamped with its own "does not support searching at
    /// hierarchy level" message, swept up here too so nothing from that now-obsolete state
    /// lingers -- when the
    /// plugin has explicitly declared it has nothing to offer at that row's own hierarchy level:
    /// <see cref="MediaTypeSupport.LevelFields"/> present for that level but with an EMPTY field
    /// list, distinct from the key being absent entirely (which just means "derive a default
    /// field set instead," per that property's own doc). No plugin is named here — this reads
    /// purely from each plugin's own declared capabilities, per this project's own
    /// "no hardcoding" convention (a mapping like "SIMKL can't search seasons" belongs in
    /// SIMKL's own manifest/code, not baked into core).
    ///
    /// Root-caused live (2026-09-08): Chronicle.Plugin.Simkl has no standalone season/episode
    /// search (SIMKL's API only supports whole movies/shows), so it already returns an
    /// immediate, free, zero-API-call empty result for those rows -- but they still sat Pending
    /// forever, occupying real slots in every future EnrichPendingAsync pass. A run that hit its
    /// own rate-limit backstop (see SimklClient's EnterQuotaCooldown) partway through a pass
    /// threw ProviderUnavailableException, which the batch loop above correctly treats as "stop
    /// calling this plugin for the rest of THIS pass" -- but that abandoned thousands of
    /// season/episode rows later in the same pass that would have resolved for free and were
    /// never actually blocked by the rate limit at all, making the whole backlog look far slower
    /// than it actually is.
    ///
    /// Originally just set Status = Skipped -- per-user correction the same day, once 23,638
    /// rows landed in that state: "if they're not meant for SIMKL, they should not be in the
    /// SIMKL queue... REMOVE them. Not skip them." (The same correction was then applied to
    /// RemoveCollectionContainersPendingAsync too, for the identical reason -- a row that can
    /// never become eligible has nothing worth keeping a historical record of.) A row for a
    /// (plugin, item) pair that can NEVER become eligible, for a structural reason the plugin
    /// itself declares (not an administrative choice like "this media type isn't configured
    /// right now"), is deleted outright instead, mirroring the existing staleSkipped prune in
    /// SeedEnrichmentRowsFromExternalIdsAsync (same idea: rows that should never have existed
    /// get removed, not archived) -- and re-run on every EnrichPendingAsync pass so a row some
    /// other seeding path recreates never survives past the next pass either, without needing to
    /// audit every one of those call sites individually.
    /// </summary>
    /// <summary>
    /// Raw-DB-type-name -> hierarchy levels a plugin has explicitly declared it has nothing to
    /// offer at (an empty <see cref="MediaTypeSupport.LevelFields"/> list for that level).
    /// Shared by <see cref="RemoveHierarchyUnsupportedPendingAsync"/> (cleans up rows already
    /// seeded) and Phase 3 of <see cref="SeedEnrichmentRowsFromExternalIdsAsync"/> (must not
    /// re-seed them in the first place) -- these used to only agree by coincidence, and Phase 3
    /// (which runs on every API startup, per PluginHostService) recreated every hierarchy-level
    /// row this method had just removed on the previous run, undoing the fix on every restart.
    /// Root-caused live (2026-09-08): the chronicle.plugin.simkl queue was reported back up to
    /// 29,656 pending items -- almost entirely season/episode rows and collection containers --
    /// within a single restart, because Phase 3 had no idea LevelFields existed at all.
    /// </summary>
    private static Dictionary<string, HashSet<int>> BuildEmptyLevelsByRawType(IMetadataProvider provider)
    {
        var unsupportedLevelsByRawType = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in provider.GetSupportedMediaTypes())
        {
            if (type.LevelFields is null) continue;
            var emptyLevels = type.LevelFields
                .Where(kv => kv.Value.Count == 0)
                .Select(kv => kv.Key)
                .ToHashSet();
            if (emptyLevels.Count == 0) continue;
            foreach (var rawType in MediaTypeRegistry.DatabaseNamesFor(type.MediaTypeName))
                unsupportedLevelsByRawType[rawType] = emptyLevels;
        }
        return unsupportedLevelsByRawType;
    }

    private async Task RemoveHierarchyUnsupportedPendingAsync(
        ChronicleDbContext db, string pluginId, IMetadataProvider provider, CancellationToken ct)
    {
        var unsupportedLevelsByRawType = BuildEmptyLevelsByRawType(provider);
        if (unsupportedLevelsByRawType.Count == 0) return;

        var relevantRawTypes = unsupportedLevelsByRawType.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = await db.MediaEnrichments
            .Include(x => x.MediaItem).ThenInclude(m => m!.MediaType)
            .Where(x => x.PluginId == pluginId &&
                        (x.Status == EnrichmentStatus.Pending ||
                         (x.Status == EnrichmentStatus.Skipped && x.ErrorMessage != null &&
                          x.ErrorMessage.Contains("does not support searching at hierarchy level"))) &&
                        x.MediaItem!.MediaType != null &&
                        relevantRawTypes.Contains(x.MediaItem!.MediaType!.Name))
            .ToListAsync(ct);

        var toRemove = candidates
            .Where(x => x.Status == EnrichmentStatus.Skipped
                        || (unsupportedLevelsByRawType.TryGetValue(x.MediaItem!.MediaType!.Name, out var levels)
                            && levels.Contains(x.MediaItem!.HierarchyLevel)))
            .ToList();
        if (toRemove.Count == 0) return;

        db.MediaEnrichments.RemoveRange(toRemove);
        await db.SaveChangesAsync(ct);
        logger.LogInformation(
            "EnrichPendingAsync: removed {Count} items from the queue for {PluginId} -- " +
            "plugin declared no support at this hierarchy level",
            toRemove.Count, pluginId);
        db.ChangeTracker.Clear();
    }

    /// <summary>What the search was for, as shown in the enrichment diagnostics and log: the item's name with the
    /// names above it ("Load" / parent "Metallica"), which is all the providers are given to work from.</summary>
    private static string DescribeSearch(MediaSearchContext ctx)
    {
        var path = new[] { ctx.GrandparentName, ctx.ParentName }.Where(n => !string.IsNullOrWhiteSpace(n));
        var above = string.Join(" / ", path);
        return above.Length == 0 ? ctx.Name : $"{ctx.Name} (under {above})";
    }

    /// <summary>
    /// Strips a leading "(YYYY) " year prefix from a name before building MusicBrainz queries.
    /// File scanners often prepend the year (e.g. "(2008) 3 Doors Down") for sort order, but
    /// MusicBrainz stores the canonical title without it.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex YearPrefixRe =
        new(@"^\(\d{4}\)\s*", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string StripYearPrefix(string name) =>
        YearPrefixRe.Replace(name, string.Empty);

    private static readonly System.Text.RegularExpressions.Regex YearSuffixRe =
        new(@"\s*\(\d{4}\)\s*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string StripYearSuffix(string name) =>
        YearSuffixRe.Replace(name, string.Empty);

    /// <summary>
    /// Returns the year if it falls within the plausible media release range
    /// (1900 to current year + 3). Returns null for values outside that range
    /// so plugins do not waste a search attempt on a garbage year.
    /// </summary>
    internal static int? ValidateYear(int? year)
    {
        if (year is null) return null;
        var maxYear = DateTime.UtcNow.Year + 3;
        return year >= 1900 && year <= maxYear ? year : null;
    }

    private static readonly System.Text.RegularExpressions.Regex VersionQualifierEnrichRe =
        new(@"\s*\([^)]+\)\s*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Builds an ordered, deduplicated list of title forms to try in each search stage.
    /// Order: PreciseName (if any) → year-stripped canonical name → filenameStem (if different) →
    /// version-qualifier-stripped form → any stored alternate names (pen names, name variants).
    /// </summary>
    internal static IReadOnlyList<string> BuildAltTitles(
        string name, string? filenameStem, string? preciseName,
        IEnumerable<string>? alternateNames = null)
    {
        var seen    = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>();

        void Add(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return;
            var trimmed = s.Trim();
            if (seen.Add(trimmed)) results.Add(trimmed);
        }

        // 1. Precise name (folder-derived title, when available) first
        Add(preciseName);

        // 2. Year-stripped canonical name (strip both prefix and suffix patterns)
        var stripped = StripYearPrefix(StripYearSuffix(name)).Trim();
        Add(string.IsNullOrWhiteSpace(stripped) ? name : stripped);

        // 3. Filename stem (often cleaner than the tag title)
        Add(filenameStem);

        // 4. Version-qualifier-stripped form (e.g. "Kryptonite" from "Kryptonite (LP version)")
        //    Apply to the year-stripped form (results[0] after preciseName, or results[0] overall)
        var baseForStripping = results.Count > 0
            ? results[preciseName != null ? Math.Min(1, results.Count - 1) : 0]
            : name;
        var noQualifier = VersionQualifierEnrichRe.Replace(baseForStripping, string.Empty).Trim();
        Add(noQualifier);

        // 5. Stored alternate names (pen names, name variants from previous enrichment)
        if (alternateNames is not null)
            foreach (var n in alternateNames)
                Add(n);

        return results.AsReadOnly();
    }

    /// <summary>
    /// Scans every already-saved provider partition in <c>metadata_json</c> for a birthDate and
    /// returns its year -- the "people" search disambiguation hint (see
    /// MediaSearchContext.KnownBirthYear's own doc). Deliberately scans every plugin partition
    /// rather than reading _resolved: _resolved only reflects whatever ResolveAsync last
    /// computed, which can lag behind a provider that already saved its own birthDate earlier in
    /// THIS SAME enrichment pass (see EnrichItemAsync's own per-provider SaveChangesAsync) --
    /// scanning the raw partitions directly picks that up immediately. Reuses
    /// MetadataResolutionService.TryGetBlobProperty so a birthDate nested under a partition's own
    /// extendedData (e.g. TMDB's) is found the same way normal field resolution finds it, not a
    /// second, potentially-drifting copy of that lookup rule. Returns the first plausible year
    /// found; a genuine conflict between providers isn't resolved here since this is only a
    /// corroboration hint, not the source of truth.
    /// </summary>
    /// <summary>Distinct titles this person is credited on, for MediaSearchContext.KnownCreditTitles.
    /// Capped -- the Wikipedia check only needs a handful of names to corroborate against.</summary>
    private static async Task<IReadOnlyList<string>?> LoadCreditedTitlesAsync(
        ChronicleDbContext db, int personMediaItemId, CancellationToken ct)
    {
        var titles = await db.MediaCredits
            .Where(c => c.PersonMediaItemId == personMediaItemId)
            .Select(c => c.MediaItem!.Name)
            .Distinct().OrderBy(n => n).Take(40).ToListAsync(ct);
        return titles.Count > 0 ? titles : null;
    }

    /// <summary>
    /// The ids, in <paramref name="source"/>'s id space, of the titles this person is credited on. The credited
    /// titles' own external ids under that source (the credits come from other providers, but the titles
    /// themselves usually carry this provider's id too).
    /// </summary>
    private static async Task<IReadOnlyList<string>?> LoadCreditedExternalIdsAsync(
        ChronicleDbContext db, int personMediaItemId, string source, CancellationToken ct)
    {
        var ids = await db.MediaCredits
            .Where(c => c.PersonMediaItemId == personMediaItemId)
            .Join(db.MediaExternalIds.Where(e => e.Source == source),
                  c => c.MediaItemId, e => e.MediaItemId, (c, e) => e.ExternalId)
            .Distinct().OrderBy(id => id).Take(60).ToListAsync(ct);
        return ids.Count > 0 ? ids : null;
    }

    private static int? ExtractKnownBirthYear(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(metadataJson);
            foreach (var plugin in doc.RootElement.EnumerateObject())
            {
                if (plugin.Name is "_resolved" or "_overrides") continue;
                if (plugin.Value.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                if (MetadataResolutionService.TryGetBlobProperty(plugin.Value, "birthDate", out var bdEl) &&
                    bdEl.ValueKind == System.Text.Json.JsonValueKind.String &&
                    DateTime.TryParse(bdEl.GetString(), out var bdVal))
                    return bdVal.Year;
            }
            return null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Reads all <c>alternateNames</c> arrays stored in any plugin's section of
    /// <c>metadata_json</c>.  Used to surface pen names and name variants as additional
    /// search terms when re-enriching author items.
    /// </summary>
    private static IReadOnlyList<string>? ExtractStoredAlternateNames(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return null;
        try
        {
            using var doc   = System.Text.Json.JsonDocument.Parse(metadataJson);
            var       names = new List<string>();
            foreach (var plugin in doc.RootElement.EnumerateObject())
            {
                if (plugin.Value.TryGetProperty("alternateNames", out var altEl)
                    && altEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var el in altEl.EnumerateArray())
                    {
                        var s = el.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                            names.Add(s.Trim());
                    }
                }
            }
            return names.Count > 0 ? names.AsReadOnly() : null;
        }
        catch { return null; }
    }

    // Leading track-number prefix: "01 - ", "02. ", "3 ", "1-01 - " etc.
    private static readonly System.Text.RegularExpressions.Regex TrackNumPrefixRe =
        new(@"^\d{1,2}(?:-\d{1,2})?[\s\-._]+",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Derives a clean search-friendly title from the first file path stored in the item's
    /// fileScanner metadata.  Returns null when no file path is available or when the
    /// resulting stem is not meaningfully different from <paramref name="item"/>.Name.
    /// </summary>
    private static string? ExtractFilenameStem(Chronicle.Core.Models.MediaItem item)
    {
        if (string.IsNullOrEmpty(item.MetadataJson)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(item.MetadataJson);
            if (!doc.RootElement.TryGetProperty("fileScanner", out var fs)) return null;

            string? filePath = null;
            if (fs.TryGetProperty("filePaths", out var fps) &&
                fps.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                filePath = fps.EnumerateArray().FirstOrDefault().GetString();
            }
            if (filePath is null && fs.TryGetProperty("filePath", out var fp))
                filePath = fp.GetString();
            if (filePath is null) return null;

            var stem = System.IO.Path.GetFileNameWithoutExtension(filePath);
            // Strip leading track numbers: "01 - Duck and Run" → "Duck and Run"
            stem = TrackNumPrefixRe.Replace(stem, string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(stem)) return null;

            // Only return when meaningfully different from the item name (case-insensitive).
            return string.Equals(stem, item.Name, StringComparison.OrdinalIgnoreCase)
                ? null : stem;
        }
        catch { return null; }
    }

    // Matches plain track prefix ("01 - Song") or disc-track prefix ("1-01 - Song").
    // Captures the last numeric group before the separator so disc-track gives the
    // track number (01), not the disc number (1).
    // Distinct from TrackNumPrefixRe which has no capture group and is used by ExtractFilenameStem.
    private static readonly System.Text.RegularExpressions.Regex TrackPrefixRe =
        new(@"^(?:\d{1,2}-)?(\d{1,3})[\s\-\.]+",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    // Disc/CD folder pattern — e.g. "Disc 1", "disk2", "CD 3"
    private static readonly System.Text.RegularExpressions.Regex DiscFolderRe =
        new(@"\b(?:disc|disk|cd)\s*(\d+)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase |
            System.Text.RegularExpressions.RegexOptions.Compiled);

    // Audiobook folder title: captures the title segment that follows "(YYYY) - ".
    // e.g. "Dungeon Crawler Carl - 2 - (2021) - Carl's Doomsday Scenario" → "Carl's Doomsday Scenario"
    // Used to prefer the short folder title over an AudioAlbum tag with a publisher subtitle.
    private static readonly System.Text.RegularExpressions.Regex AudiobookFolderTitleRe =
        new(@"\(\d{4}\)\s*-\s*(.+)$",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Tier 1: extract what we can from filename and folder path alone — no file I/O beyond
    /// what the file scanner has already stored in MetadataJson.
    /// </summary>
    internal static SiblingInfo BuildSubItemMetadataTier1(Chronicle.Core.Models.MediaItem item)
    {
        string? filePath   = null;
        string? folderPath = null;

        if (!string.IsNullOrEmpty(item.MetadataJson))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(item.MetadataJson);
                if (doc.RootElement.TryGetProperty("fileScanner", out var fs))
                {
                    if (fs.TryGetProperty("filePaths", out var fps) && fps.GetArrayLength() > 0)
                        filePath = fps[0].GetString();
                    if (fs.TryGetProperty("folderPath", out var fp))
                        folderPath = fp.GetString();
                }
            }
            catch { /* corrupt JSON — ignore */ }
        }

        int? trackNumber = null;
        int? discNumber  = null;

        if (filePath is not null)
        {
            var fileName = System.IO.Path.GetFileNameWithoutExtension(filePath);
            var tm = TrackPrefixRe.Match(fileName);
            if (tm.Success && int.TryParse(tm.Groups[1].Value, out var tn))
                trackNumber = tn;
        }

        if (folderPath is not null)
        {
            var dm = DiscFolderRe.Match(folderPath);
            if (dm.Success && int.TryParse(dm.Groups[1].Value, out var dn))
                discNumber = dn;
        }

        return new SiblingInfo(
            Name:       item.Name,
            ItemNumber: trackNumber,
            DiscNumber: discNumber);
    }

    /// <summary>
    /// Tier 2: add duration (in seconds) from fileScanner metadata already stored in
    /// MetadataJson. No additional file I/O — the duration was captured during the scan.
    /// </summary>
    internal static SiblingInfo AddDurationTier2(SiblingInfo tier1, Chronicle.Core.Models.MediaItem item)
    {
        if (string.IsNullOrEmpty(item.MetadataJson)) return tier1;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(item.MetadataJson);
            if (doc.RootElement.TryGetProperty("fileScanner", out var fs) &&
                fs.TryGetProperty("duration", out var dur) &&
                dur.TryGetInt32(out var seconds))
            {
                return tier1 with { DurationSeconds = seconds };
            }
        }
        catch { }
        return tier1;
    }

    // ── Diagnostics DTOs (serialised to DiagnosticsJson) ─────────────────────

    private sealed record EnrichDiagnostics(
        string SearchQuery,
        int CandidatesReturned,
        int Threshold,
        string FailureReason,
        List<EnrichCandidate> TopCandidates,
        EnrichScannerSignals? ScannerSignals,
        ManualFixInfo? ManualFix = null);

    /// <summary>What a person's manual Fix Match was, kept in the row's diagnostics so the cases the automatic search missed can be studied.</summary>
    private sealed record ManualFixInfo(
        DateTime At,
        string Input,
        string? PreviousExternalId,
        string? LibraryName,
        int? LibraryYear,
        string? ParentName,
        string? GrandparentName,
        string? MediaType,
        int? Level);

    private sealed record EnrichCandidate(
        string? Title,
        int? Year,
        string? ExternalId,
        int TotalScore,
        string? ScoreReason);

    private sealed record EnrichScannerSignals(
        string? FolderPath,
        bool HasLocalPoster,
        double? ConfidenceScore);

    private static void MergeMetadata(MediaItem item, string pluginId, MediaMetadata result)
    {
        var existing = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            item.MetadataJson ?? "{}") ?? [];

        // Remove any short-ID alias key (e.g. "tmdb") that old code may have written.
        var shortId = pluginId.Contains('.') ? PluginIdHelper.ToSource(pluginId) : null;
        if (shortId is not null) existing.Remove(shortId);

        // Clear the Results/TotalResults fields before serializing — they are search-result
        // list data used by the UI and must not be persisted (they also create a circular
        // reference when the best result points back into its own Results list).
        var savedResults = result.Results;
        var savedTotal   = result.TotalResults;
        // A provider's impossible year (a typo such as 20222) is no year: it must not reach the stored result or win the resolved year.
        var savedYear = result.Year;
        result.Year = ReleaseYear.OrNull(result.Year);
        result.Results      = null;
        result.TotalResults = 0;
        try
        {
            existing[pluginId] = JsonSerializer.SerializeToElement(result, MetadataBlobOptions);
            item.MetadataJson  = JsonSerializer.Serialize(existing);
        }
        finally
        {
            result.Results      = savedResults;
            result.TotalResults = savedTotal;
            result.Year         = savedYear;
        }

        // NOTE: PosterUrl is NOT set directly here — ResolveAsync() is called immediately
        // after MergeMetadata and promotes it according to the priority assignment config.
        // The one exception: child items (level > 0) that previously had a poster from a wrong match must have it cleared when
        // the new enrichment returns no poster, otherwise the stale image persists. ResolveAsync won't clear it because the
        // blob will simply have no posterUrl; it re-promotes a poster from whatever other provider data (or pin) remains.
        if (string.IsNullOrEmpty(result.PosterUrl) && item.HierarchyLevel > 0)
            item.PosterUrl = null;

        item.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Walks a fresh enrichment result's Cast/Crew and resolves each entry onto a real
    /// "people"-type MediaItem via PersonResolutionService, giving media_credits a queryable,
    /// person-linked representation of the same information the flat cast/crew metadata_json
    /// keys already render generically today (additive, not a replacement -- see
    /// docs/plans/2026-08-28-people-section-design.md Section 2). No-op when the result has no
    /// credits, or when the item itself is a "people"-type item (a person's own Wikipedia bio
    /// has no Cast/Crew, but this guard is explicit rather than assumed).
    ///
    /// Clears any existing rows for (item, source) first, then re-adds one per credit -- same
    /// delete-and-reinsert-per-(item, source) pattern
    /// SyncOrchestrationService.FetchAndStoreCreditsAsync already uses for Trakt-sourced credits,
    /// so a title's credit list from a given source is always a clean replacement, never an
    /// accumulating duplicate set across repeated enrichment runs.
    /// </summary>
    private async Task ResolveCreditsAsync(
        ChronicleDbContext db, MediaItem item, string pluginId, MediaMetadata result, CancellationToken ct)
    {
        if (result.Cast.Count == 0 && result.Crew.Count == 0)
            return;
        if (item.MediaType?.IsPersonType == true)
            return;

        var source = PluginIdHelper.ToSource(pluginId);
        var old = db.MediaCredits.Where(c => c.MediaItemId == item.Id && c.Source == source);
        db.MediaCredits.RemoveRange(old);

        // Only a performance type's Cast entries are actors playing a character -- see
        // CreditRoleHelper's own doc for the live bug this guards against (Ernest Cline's own
        // "Author" credit on his own books showing up as an "Actor" whose character was
        // literally named "Author"). Every other type's CastMember.Role IS the real
        // contribution (Hardcover: "Author"/"Illustrator"/...) and belongs directly in
        // MediaCredit.Role with no character name at all -- same shape as a Crew entry's Job.
        var castIsActing = MediaTypeRegistry.CastAreActors(item.MediaType?.Name);
        var billingOrder = 0;
        var credits = new List<CreditToRecord>(result.Cast.Count + result.Crew.Count);
        foreach (var cast in result.Cast)
            credits.Add(new CreditToRecord(
                cast.Name, cast.ExternalPersonId, cast.ProfileImageUrl,
                Role: castIsActing ? "Actor" : (cast.Role ?? "Cast"),
                CharacterName: castIsActing ? cast.Role : null,
                BillingOrder: billingOrder++));
        foreach (var crew in result.Crew)
            credits.Add(new CreditToRecord(
                crew.Name, crew.ExternalPersonId, crew.ProfileImageUrl,
                Role: crew.Job ?? "Crew", CharacterName: null, BillingOrder: null));

        // One batch per title: a few queries and one save for all new people, instead of
        // several queries and two saves per credit (see ResolveAndRecordCreditsAsync).
        await personResolutionService.ResolveAndRecordCreditsAsync(db, item.Id, credits, source, ct);

        await db.SaveChangesAsync(ct);

        // These credits are new evidence about the title: another provider's credit that was waiting may now be placeable.
        await personResolutionService.RetryWaitingCreditsAsync(db, [item.Id], ct);
    }

    // ── EnrichItemCoreAsync (item overload — thin wrapper) ─────────────────────
    //
    // Loads or creates the row for (item, pluginId), then delegates to the canonical
    // row-based EnrichItemCoreAsync above, which every caller (batch, single-item,
    // cascade) ultimately funnels through. PluginAuthException is deliberately NOT
    // rethrown by the row-based overload (a batch pass must keep processing the rest
    // of its items after one auth failure) — this wrapper re-derives it from the row's
    // final status instead, so the single-item callers below still get to propagate
    // PLUGIN_AUTH_FAILED to their controller the same way they did before.
    private async Task<MediaMetadata?> EnrichItemCoreAsync(
        ChronicleDbContext db,
        IMetadataProvider provider,
        string pluginId,
        MediaItem item,
        EnrichmentOptions options,
        CancellationToken ct,
        IReadOnlyList<(string PluginId, IMetadataProvider Provider)>? allProviders = null)
    {
        var row = await db.MediaEnrichments
            .FirstOrDefaultAsync(e => e.MediaItemId == item.Id && e.PluginId == pluginId, ct);
        if (row is null)
        {
            row = new MediaItemEnrichment
                { MediaItemId = item.Id, PluginId = pluginId, MaxRetries = 3 };
            db.MediaEnrichments.Add(row);
        }
        row.MediaItem = item;

        var completedMeta = await EnrichItemCoreAsync(db, provider, pluginId, row, options, ct, allProviders);

        if (row.Status == EnrichmentStatus.AuthFailed)
            throw new PluginAuthException(pluginId, row.ErrorMessage ?? "Plugin authentication failed.");

        return completedMeta;
    }

    private async Task CascadeToChildrenAsync(
        ChronicleDbContext db, IMetadataProvider provider, string pluginId,
        MediaItem parent, EnrichmentOptions options, CancellationToken ct,
        IReadOnlyList<(string PluginId, IMetadataProvider Provider)>? allProviders = null)
    {
        var children = await db.MediaItems
            .Include(m => m.MediaType)
            .Include(m => m.Parent)
            .Where(m => m.ParentId == parent.Id)
            // SeriesPosition-first fallback to Number -- same rule as MediaService.GetChildrenAsync's
            // own ordering (see its comment); code review (2026-09-29) caught this cascade order
            // having drifted from that one in the same diff that introduced SeriesPosition.
            .OrderBy(m => m.SeriesPosition ?? (double?)m.Number).ThenBy(m => m.Name)
            .ToListAsync(ct);

        foreach (var child in children)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                // Cross-ref seeding and SaveChangesAsync already happen inside
                // EnrichItemCoreAsync itself — nothing further needed here.
                await EnrichItemCoreAsync(db, provider, pluginId, child,
                    options with { IdOverride = null }, ct, allProviders);
            }
            catch (OperationCanceledException) { return; }
            catch (PluginRunStoppedException) { throw; }
            catch (PluginAuthException ex)
            {
                logger.LogWarning(ex, "Cascade: auth failure enriching child {Id} '{Name}'",
                    child.Id, child.Name);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Cascade: failed enriching child {Id} '{Name}'",
                    child.Id, child.Name);
            }
        }
    }

    /// <summary>
    /// Returns true if the item's MetadataJson indicates it was created by the file scanner
    /// (as opposed to a sync-created or manually-added stub).
    /// </summary>
    private static bool IsFileScannerItem(MediaItem item) =>
        item.MetadataJson is not null && item.MetadataJson.Contains("\"fileScanner\"");

    // Compiled regex for trailing year used by IsTitleMatchAcceptable.
    private static readonly System.Text.RegularExpressions.Regex _trailingYearRe =
        new(@"\s*[\(\[]\d{4}[\)\]]\s*$",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Returns true if <paramref name="matchedTitle"/> covers enough of <paramref name="itemName"/>
    /// that the match is trustworthy. Uses token-level Jaccard similarity (≥ 0.60) after stripping
    /// trailing year suffixes and normalising punctuation.
    ///
    /// This catches fan-edit stubs like "Alien - Darksteel Cut (2023)" being incorrectly identified
    /// as "Alien" (1979): the item has three meaningful tokens [alien, darksteel, cut] while the
    /// matched title has only one [alien], giving Jaccard = 1/3 ≈ 0.33 → rejected.
    /// </summary>
    internal static bool IsTitleMatchAcceptable(string itemName, string? matchedTitle)
    {
        if (string.IsNullOrWhiteSpace(matchedTitle)) return false;

        // Strip trailing year/bracket: "Alien - Darksteel Cut (2023)" → "Alien - Darksteel Cut"
        var normItem  = NormalizeForOverlap(_trailingYearRe.Replace(itemName, "").Trim());
        var normTitle = NormalizeForOverlap(_trailingYearRe.Replace(matchedTitle, "").Trim());

        if (normItem == normTitle) return true;   // exact match after normalisation

        // Same letters, different word breaks ("Stopmotion" / "Stop-Motion", "Mar.IA" / "Maria").
        if (normItem.Replace(" ", "") == normTitle.Replace(" ", "")) return true;

        // Token Jaccard similarity
        var itemTokens  = normItem .Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var titleTokens = normTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

        var intersection = itemTokens.Count(t => titleTokens.Contains(t));
        var union        = itemTokens.Count + titleTokens.Count - intersection;

        if (union == 0) return true;
        return (double)intersection / union >= 0.60;
    }

    /// <summary>
    /// True when the candidate's title, or any other name it is known by (an original or regional title the
    /// provider matched through), covers the item's name. A film catalogued as "Saltwater" that the file
    /// scanner named by its other title "Atomic Shark" is the same film; comparing only the primary title
    /// turned the provider's own exact alternate-title match away.
    /// </summary>
    internal static bool IsCandidateNameAcceptable(string itemName, MediaMetadata candidate) =>
        IsTitleMatchAcceptable(itemName, candidate.Title)
        || candidate.AlternateNames.Any(n => IsTitleMatchAcceptable(itemName, n));

    /// <summary>
    /// Lower-cases, folds diacritics, turns every non-letter/digit into a space, and drops a leading article, so
    /// "Cowboys vs. Dinosaurs" and "Cowboys vs Dinosaurs", "Mārama" and "Marama", "The Flu" and "Flu" compare equal.
    /// </summary>
    private static string NormalizeForOverlap(string s)
    {
        // Apostrophes are dropped, not turned into a break: "Rick's" is "ricks", not "rick s".
        var folded = new string(s.Normalize(System.Text.NormalizationForm.FormD)
            .Where(ch => ch != '\'' && ch != '\u2019')
            .Where(ch => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark)
            .Select(ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ')
            .ToArray());
        folded = System.Text.RegularExpressions.Regex.Replace(folded, @"\s+", " ").Trim();
        foreach (var article in new[] { "the ", "a ", "an " })
            if (folded.StartsWith(article, StringComparison.Ordinal) && folded.Length > article.Length)
            { folded = folded[article.Length..]; break; }
        return folded;
    }

    /// <summary>
    /// Seeds enrichment rows for any installed plugin that declares it accepts a cross-ref
    /// ID present in <paramref name="result"/>.ExtendedData. Called after every successful
    /// enrichment so that, e.g., a TMDB result automatically seeds SIMKL and Trakt rows
    /// with the known TMDB ID — allowing those plugins to look up directly rather than
    /// falling back to a text search.
    ///
    /// Only inserts rows where none already exist (Pending/Completed/etc.) — never resets
    /// an already-started row.
    /// </summary>
    private async Task SeedCrossRefEnrichmentRowsAsync(
        ChronicleDbContext db,
        int mediaItemId,
        Chronicle.Plugins.Models.MediaMetadata result,
        string sourcePluginId,
        string? mediaTypeName,
        IReadOnlyList<(string PluginId, IMetadataProvider Provider)>? allProviders,
        CancellationToken ct)
    {
        if (allProviders is null || allProviders.Count == 0) return;

        var fromSource = PluginIdHelper.ToSource(sourcePluginId);
        var crossRefs  = CrossRefHelper.ExtractCrossRefIds(result, fromSource, mediaTypeName);
        if (crossRefs.Count == 0) return;

        // Only seed plugins that actually support this item's media type (or its parent hint).
        var normalizedType = mediaTypeName is not null ? MediaTypeRegistry.ProviderName(mediaTypeName) : null;
        // Parent-type hint: anime → tv, fanedits → movie (mirrors FileScanService.ToMediaTypeHint).
        // anime_movies is checked first — it contains "anime" as a substring but is flat (like
        // movies), not TV-hierarchical, so it must not fall through to the anime → tv case.
        var typeHint = MediaTypeRegistry.Family(mediaTypeName);

        // Track which plugins have already been seeded in this call to prevent duplicate EF
        // Add() calls when multiple cross-ref entries (e.g. tmdb: and imdb:) both match the
        // same candidate plugin — the AnyAsync check would pass for both before either saves.
        var seededThisCall = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (xSource, xId) in crossRefs)
        {
            foreach (var (candidatePluginId, candidateProvider) in allProviders)
            {
                if (candidatePluginId == sourcePluginId) continue;
                if (seededThisCall.Contains(candidatePluginId)) continue;

                // Skip plugins that don't support this media type.
                if (normalizedType is not null)
                {
                    var supported = candidateProvider.GetSupportedMediaTypes()
                        .Any(t =>
                        {
                            var n = MediaTypeRegistry.ProviderName(t.MediaTypeName);
                            return n == normalizedType || n == typeHint;
                        });
                    if (!supported) continue;
                }

                var isOwner        = string.Equals(PluginIdHelper.ToSource(candidatePluginId), xSource, StringComparison.OrdinalIgnoreCase);
                var acceptsCrossRef = !isOwner && candidateProvider
                    .GetAcceptedCrossRefPrefixes(typeHint)
                    .Any(prefix => xId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

                if (!isOwner && !acceptsCrossRef) continue;

                var alreadyExists = await db.MediaEnrichments
                    .AnyAsync(r => r.MediaItemId == mediaItemId && r.PluginId == candidatePluginId, ct);
                if (alreadyExists) continue;

                db.MediaEnrichments.Add(new Chronicle.Core.Models.MediaItemEnrichment
                {
                    MediaItemId = mediaItemId,
                    PluginId    = candidatePluginId,
                    ExternalId  = xId,
                    Status      = Chronicle.Core.Models.EnrichmentStatus.Pending,
                });
                // Also write the external ID row so KnownExternalIds and stage-2 sync matching
                // see the seeded ID immediately, before the enrichment row is processed.
                await UpsertExternalIdForEnrichmentAsync(db, mediaItemId, xId, ct, candidatePluginId);
                seededThisCall.Add(candidatePluginId);

                logger.LogInformation(
                    "CrossRef seed: plugin={Plugin} item={ItemId} ← {Source}={ExternalId} (from {SourcePlugin})",
                    candidatePluginId, mediaItemId, xSource, xId, sourcePluginId);
            }
        }
    }

    /// <summary>
    /// Derives the (source, externalId) pair a given raw plugin external id upserts under --
    /// shared by <see cref="FindExternalIdOwnerConflictAsync"/> and
    /// <see cref="UpsertExternalIdForEnrichmentAsync"/> so the two can never drift apart and
    /// disagree about what a given raw id normalizes to (which would silently defeat the
    /// conflict check one of them is there to enforce).
    /// </summary>
    private static (string Source, string ExtId) DeriveExternalIdSourceAndId(string rawExternalId, string pluginId)
    {
        // Each plugin writes to its own row in media_external_ids: the source is the last segment of the calling plugin's
        // id. A provider can declare (ExternalIdPolicy) that its ids are shared across plugins under a prefix (one row per
        // item however many plugins report it) and that some of its entity prefixes are stored in another form; both are
        // persisted-data conventions that must match what every other code path writes, so they are declared once, by the
        // provider, and applied here and in the conflict check alike -- the two can never disagree about what an id is.
        var (source, extId) = ExternalIdPolicies.Normalize(rawExternalId, PluginIdHelper.ToSource(pluginId))!.Value;
        return (source, extId);
    }

    /// <summary>
    /// True (and returns the owner) when <paramref name="rawExternalId"/> already belongs to a
    /// DIFFERENT media item than <paramref name="mediaItemId"/> -- meant to be called BEFORE any
    /// metadata from this match is merged onto the item, not only at write time.
    /// UpsertExternalIdForEnrichmentAsync below already detects this same collision, but only
    /// at the point it writes the external-id row, which every caller invokes AFTER
    /// MergeMetadata/ResolveAsync have already applied the (wrong) matched fields to the item --
    /// its own SaveChangesAsync then commits those fields regardless, since by design it must
    /// flush whatever the caller staged earlier on the same DbContext. Confirmed live
    /// (2026-09-02, "Quinn Martin"/"Martin Quinn"): the collision was logged correctly and the
    /// external id correctly withheld, but the wrong bio/photo/name had already been merged and
    /// saved by the time that happened. Calling this FIRST lets the caller skip the merge
    /// entirely instead of only skipping the id attachment after the damage is done.
    /// </summary>
    private async Task<MediaItem?> FindExternalIdOwnerConflictAsync(
        ChronicleDbContext db, int mediaItemId, string rawExternalId, CancellationToken ct,
        string excludePluginId)
    {
        var (source, extId) = DeriveExternalIdSourceAndId(rawExternalId, excludePluginId);
        // .Include(...).ThenInclude(MediaType) -- the caller's IsStub bypass below now also
        // needs to know the owner's media TYPE (see that check's own doc for why), which a bare
        // Select(e => e.MediaItem) never materializes; Include must run before Select changes
        // the query's shape away from MediaExternalId, not after.
        var owners = await db.MediaExternalIds
            .Include(e => e.MediaItem!).ThenInclude(m => m.MediaType)
            .Include(e => e.MediaItem!).ThenInclude(m => m.Parent).ThenInclude(p => p!.Parent)
            .Where(e => e.Source == source && e.ExternalId == extId && e.MediaItemId != mediaItemId)
            .Select(e => e.MediaItem)
            .ToListAsync(ct);
        if (owners.Count == 0) return null;

        // Two things legitimately share a provider id (see SharedIdScope and IsSameWorkTypePair): a book and its audiobook
        // (the same work in two formats, two media types), and the same recording on several albums (one music track
        // item per release, all of them that recording). Treating either as a duplicate left the second item "not found"
        // for that provider for good.
        var item = await db.MediaItems.AsNoTracking().Include(m => m.MediaType)
            .Include(m => m.Parent).ThenInclude(p => p!.Parent).FirstOrDefaultAsync(m => m.Id == mediaItemId, ct);
        if (item?.MediaType is null) return owners[0];
        var sameWork = await LoadSameWorkTypeGroupsAsync(db, ct);
        var scopes = await LoadSharedIdScopesAsync(db, ct);
        var sameEntity = await LoadSameEntityGroupsAsync(db, ct);
        return owners.FirstOrDefault(o => o is null ||
            !(IsSameWorkTypePair(sameWork, item.MediaType.Name, o.MediaType?.Name) || IsSharedIdPair(scopes, item, o)
              || IsSameEntityPair(sameEntity, item, o)));
    }

    /// <summary>The most alternate names kept from one provider for one item (a provider listing hundreds is not describing a pen name).</summary>
    private const int MaxAlternateNames = 20;

    /// <summary>
    /// A provider that knows other names for an author or artist (pen names, spellings: Hardcover's <c>alternate_names</c>)
    /// is describing the same one, so those names become aliases of the item. The scanner consults aliases before it creates
    /// anything, so a folder named after a pen name finds the author it belongs to instead of starting a second one. Only for a
    /// top-level container (an author, an artist, a show): an alternate title of a book is not a name to find a folder by, and a
    /// person record is matched by credits and ids, where a shared alias would risk joining two different people. Aliases already there
    /// (a merge's, a rename's, a person's own) are never touched, and nothing here removes one.
    /// </summary>
    /// <summary>
    /// A container type (author, artist, show) takes aliases, and so does a one-level type whose items are standalone works that people look
    /// for by title and that group into series (games: <c>SupportsCollections</c>). A one-level type with neither (a book) does not: an
    /// alternate title of a book is not a name to find a folder by.
    /// </summary>
    internal static bool TypeTakesAliases(Chronicle.Core.Models.MediaType? type) =>
        type is not null && (type.HierarchyLevels >= 2 || type.SupportsCollections);

    internal static async Task RecordAlternateNamesAsync(
        ChronicleDbContext db, MediaItem item, IEnumerable<string>? alternateNames, string pluginId, CancellationToken ct)
    {
        if (alternateNames is null || item.HierarchyLevel != 0) return;
        if (!TypeTakesAliases(item.MediaType)) return;

        var candidates = alternateNames.Select(n => n?.Trim() ?? "")
            .Where(n => n.Length is >= 2 and <= 200 && MergeService.NamesRequireAka(n, item.Name))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxAlternateNames).ToList();
        if (candidates.Count == 0) return;

        var have = (await db.MediaItemAliases.Where(a => a.MediaItemId == item.Id).Select(a => a.Alias).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var source = $"plugin:{PluginIdHelper.ToSource(pluginId)}";
        foreach (var name in candidates.Where(n => !have.Contains(n)))
            db.MediaItemAliases.Add(new MediaItemAlias { MediaItemId = item.Id, Alias = name, Source = source, CreatedAt = DateTime.UtcNow });
    }

    /// <summary>
    /// Removes <paramref name="placeholderId"/>, a provider's placeholder for a book, when it sits in the same series and type as
    /// <paramref name="itemId"/>, which has just been matched to the same provider id: they are one book. Left alone when the
    /// placeholder holds a file, or anything the user did with it (see <see cref="SeriesSlotTwins.AdoptAsync"/>).
    /// A movie collection's placeholder is reconciled by the collection service, not here.
    /// </summary>
    private async Task AbsorbSeriesPlaceholderAsync(ChronicleDbContext db, int itemId, int placeholderId, CancellationToken ct)
    {
        var real = await db.MediaItems.Include(m => m.ExternalIds).Include(m => m.MediaType)
            .FirstOrDefaultAsync(m => m.Id == itemId, ct);
        var stub = await db.MediaItems.Include(m => m.ExternalIds).FirstOrDefaultAsync(m => m.Id == placeholderId, ct);
        if (real is null || stub is null || real.ParentId is null || real.ParentId != stub.ParentId ||
            real.MediaTypeId != stub.MediaTypeId || real.HierarchyLevel != stub.HierarchyLevel ||
            real.MediaType is not { HierarchyLevels: >= 3 } ||
            SeriesSlotTwins.IsPlaceholder(real) || !SeriesSlotTwins.IsPlaceholder(stub))
            return;
        // not queueEnrichment: the match being processed is the enrichment; resetting it would send the row round again
        await SeriesSlotTwins.AdoptAsync(db, real, [stub], [], logger, ct, queueEnrichment: false);
    }

    /// <summary>app_settings key: JSON array of arrays of media type names that hold the same work in different
    /// formats. Seeded by the database migration that introduced it; empty (no type pairs) when unset.</summary>
    internal const string SameWorkTypesSettingKey = "enrichment.same_work_media_types";

    private static async Task<List<string[]>> LoadSameWorkTypeGroupsAsync(ChronicleDbContext db, CancellationToken ct)
    {
        var raw = await db.AppSettings.AsNoTracking().Where(a => a.Key == SameWorkTypesSettingKey)
            .Select(a => a.Value).FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try { return System.Text.Json.JsonSerializer.Deserialize<List<string[]>>(raw) ?? []; }
        catch (System.Text.Json.JsonException) { return []; }
    }

    internal static bool IsSameWorkTypePair(IEnumerable<string[]> groups, string? a, string? b) =>
        a is not null && b is not null && !string.Equals(a, b, StringComparison.OrdinalIgnoreCase) &&
        groups.Any(g => g.Contains(a, StringComparer.OrdinalIgnoreCase) && g.Contains(b, StringComparer.OrdinalIgnoreCase));

    /// <summary>app_settings key: JSON array of {"mediaType","level","requireSameName","requireSameArtist"}. Items of that media type
    /// at that level may share a provider id with another such item (and so each be matched), when -- if requireSameName -- they have
    /// the same name and -- if requireSameArtist -- the same artist (the top of their hierarchy; "Various Artists" matches any, a
    /// compilation's tracks being the real artists' recordings). Without the artist check two unrelated songs of one title would be
    /// given one name-matched article. Seeded by the database migration that introduced it with music tracks (a recording is one thing
    /// that appears on many releases, and the library holds one track item per release); none when unset.</summary>
    internal const string SharedIdScopesSettingKey = "enrichment.shared_id_scopes";

    internal sealed record SharedIdScope(string MediaType, int Level, bool RequireSameName = true, bool RequireSameArtist = true);

    private static async Task<List<SharedIdScope>> LoadSharedIdScopesAsync(ChronicleDbContext db, CancellationToken ct)
    {
        var raw = await db.AppSettings.AsNoTracking().Where(a => a.Key == SharedIdScopesSettingKey)
            .Select(a => a.Value).FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<SharedIdScope>>(raw,
                CaseInsensitiveOptions) ?? [];
        }
        catch (System.Text.Json.JsonException) { return []; }
    }

    internal static bool IsSharedIdPair(IEnumerable<SharedIdScope> scopes, MediaItem a, MediaItem b)
    {
        var type = a.MediaType?.Name;
        if (type is null || !string.Equals(type, b.MediaType?.Name, StringComparison.OrdinalIgnoreCase)) return false;
        if (a.HierarchyLevel != b.HierarchyLevel) return false;
        foreach (var scope in scopes)
        {
            if (!string.Equals(scope.MediaType, type, StringComparison.OrdinalIgnoreCase) || scope.Level != a.HierarchyLevel) continue;
            if (scope.RequireSameName)
            {
                var na = a.NormalizedNameLoose ?? a.NormalizedName;
                var nb = b.NormalizedNameLoose ?? b.NormalizedName;
                if (string.IsNullOrEmpty(na) || na != nb) continue;
            }
            if (scope.RequireSameArtist && !SameArtist(a, b)) continue;
            return true;
        }
        return false;
    }

    /// <summary>app_settings key: JSON array of {"mediaTypes":[...],"level":0,"requireSameName":true}. Items of two DIFFERENT media
    /// types in one group, at that hierarchy level, are the same real-world entity held in two places -- an author in a book or
    /// audiobook library and that author's record in the People catalog -- so they legitimately carry the same provider ids and
    /// neither is a duplicate of the other (when requireSameName, only if their names match). Two items of the SAME type are never
    /// paired by this rule: two people sharing a name stay a conflict. Seeded by the migration that introduced it; none when unset.</summary>
    internal const string SameEntityTypesSettingKey = "enrichment.same_entity_media_types";

    internal sealed record SameEntityGroup(string[] MediaTypes, int Level = 0, bool RequireSameName = true);

    private static async Task<List<SameEntityGroup>> LoadSameEntityGroupsAsync(ChronicleDbContext db, CancellationToken ct)
    {
        var raw = await db.AppSettings.AsNoTracking().Where(a => a.Key == SameEntityTypesSettingKey)
            .Select(a => a.Value).FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<SameEntityGroup>>(raw, CaseInsensitiveOptions) ?? [];
        }
        catch (System.Text.Json.JsonException) { return []; }
    }

    internal static bool IsSameEntityPair(IEnumerable<SameEntityGroup> groups, MediaItem a, MediaItem b) =>
        IsSameEntityPair(groups, a.MediaType?.Name, a.HierarchyLevel, a.NormalizedNameLoose ?? a.NormalizedName,
            b.MediaType?.Name, b.HierarchyLevel, b.NormalizedNameLoose ?? b.NormalizedName);

    private static bool IsSameEntityPair(IEnumerable<SameEntityGroup> groups,
        string? typeA, int levelA, string? nameA, string? typeB, int levelB, string? nameB)
    {
        if (typeA is null || typeB is null || string.Equals(typeA, typeB, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var group in groups)
        {
            if (levelA != group.Level || levelB != group.Level) continue;
            if (!group.MediaTypes.Contains(typeA, StringComparer.OrdinalIgnoreCase) ||
                !group.MediaTypes.Contains(typeB, StringComparer.OrdinalIgnoreCase)) continue;
            if (group.RequireSameName && (string.IsNullOrEmpty(nameA) || nameA != nameB)) continue;
            return true;
        }
        return false;
    }

    /// <summary>
    /// The other record(s) holding the SAME real-world entity as <paramref name="item"/>, by the same-entity rule: for an author
    /// (book/audiobook library) its People record, for a People record its author(s). Lets the UI show one combined page for
    /// the pair. Several same-named candidates are narrowed to the one sharing a provider id; if that still leaves more than one
    /// the link is ambiguous and nothing is returned (a wrong link is worse than none). Never merges or alters data.
    /// </summary>
    public static async Task<List<MediaItem>> FindSameEntityPartnersAsync(ChronicleDbContext db, MediaItem item, CancellationToken ct = default)
    {
        var groups = await LoadSameEntityGroupsAsync(db, ct);
        if (groups.Count == 0) return [];

        // Only an item whose type and level are in a group can have a partner: answer nothing at once for everything else (a
        // TV episode, a track, a film), before any candidate query -- this runs on every media item page.
        var typeInfo = item.MediaType is { } loaded
            ? new { loaded.Name, loaded.IsPersonType }
            : await db.MediaTypes.AsNoTracking().Where(t => t.Id == item.MediaTypeId)
                .Select(t => new { t.Name, t.IsPersonType }).FirstOrDefaultAsync(ct);
        if (typeInfo is null) return [];
        if (!groups.Any(g => g.Level == item.HierarchyLevel && g.MediaTypes.Contains(typeInfo.Name, StringComparer.OrdinalIgnoreCase)))
            return [];

        var loose = item.NormalizedNameLoose ?? item.NormalizedName;
        if (string.IsNullOrEmpty(loose)) return [];

        var candidates = (await db.MediaItems.AsNoTracking().Include(m => m.MediaType)
                .Where(m => m.Id != item.Id && m.HierarchyLevel == item.HierarchyLevel
                            && (m.NormalizedNameLoose == loose || (m.NormalizedNameLoose == null && m.NormalizedName == loose)))
                .ToListAsync(ct))
            .Where(m => IsSameEntityPair(groups, typeInfo.Name, item.HierarchyLevel, loose,
                m.MediaType?.Name, m.HierarchyLevel, m.NormalizedNameLoose ?? m.NormalizedName))
            .ToList();
        if (candidates.Count == 0) return [];

        var personSide = typeInfo.IsPersonType;
        var counterparts = candidates.Where(c => (c.MediaType?.IsPersonType ?? false) != personSide).ToList();
        if (counterparts.Count == 0) return [];

        async Task<HashSet<(string, string)>> IdsAsync(IEnumerable<int> ids) =>
            (await db.MediaExternalIds.AsNoTracking().Where(e => ids.Contains(e.MediaItemId))
                .Select(e => new { e.Source, e.ExternalId }).ToListAsync(ct))
            .Select(e => (e.Source, e.ExternalId)).ToHashSet();

        if (!personSide)
        {
            // An author has one person: pick it, using shared ids to break a tie between same-named people.
            if (counterparts.Count == 1) return counterparts;
            var mine = await IdsAsync([item.Id]);
            var shared = new List<MediaItem>();
            foreach (var c in counterparts)
                if ((await IdsAsync([c.Id])).Overlaps(mine)) shared.Add(c);
            return shared.Count == 1 ? shared : [];
        }

        // A person has every author whose own best partner is this person.
        var result = new List<MediaItem>();
        foreach (var author in counterparts)
        {
            var back = await FindSameEntityPartnersAsync(db, author, ct);
            if (back.Count == 1 && back[0].Id == item.Id) result.Add(author);
        }
        return result;
    }

    /// <summary>The top of each item's hierarchy (loaded with the item) has the same name, or either is "Various Artists". Unknown is not the same.</summary>
    private static bool SameArtist(MediaItem a, MediaItem b)
    {
        static string? Root(MediaItem m)
        {
            var top = m;
            while (top.Parent is not null) top = top.Parent;
            return ReferenceEquals(top, m) ? null : top.NormalizedNameLoose ?? top.NormalizedName;
        }
        var ra = Root(a);
        var rb = Root(b);
        if (string.IsNullOrEmpty(ra) || string.IsNullOrEmpty(rb)) return false;
        return ra == rb || ra == "variousartists" || rb == "variousartists";
    }

    /// <summary>
    /// Upserts a <see cref="MediaExternalId"/> row so the <c>media_external_ids</c> table
    /// always reflects the current enrichment match.  Unlike the insert-if-missing helper
    /// in FileScanService, this replaces an existing row for the same source because Fix
    /// Match can legitimately change an item from one TMDB entry to another.
    /// </summary>
    /// <param name="skipConflictCheck">
    /// Pass true when the caller already ran <see cref="FindExternalIdOwnerConflictAsync"/> on
    /// this exact (mediaItemId, rawExternalId, excludePluginId) and confirmed no conflict --
    /// EnrichPendingAsync's own merge gate does this immediately before calling here, so
    /// re-running the identical query would just repeat a DB round trip whose answer is already
    /// known, on every successful match. Defaults to false so <see cref="SeedCrossRefEnrichmentRowsAsync"/>
    /// -- the only caller that does NOT pre-check (it upserts a cascaded cross-ref id for a
    /// DIFFERENT plugin than the one that just matched, never having gone through the early
    /// gate for that id) -- keeps its own real protection.
    /// </param>
    private async Task UpsertExternalIdForEnrichmentAsync(
        ChronicleDbContext db, int mediaItemId, string rawExternalId, CancellationToken ct,
        string excludePluginId, bool skipConflictCheck = false)
    {
        var (source, extId) = DeriveExternalIdSourceAndId(rawExternalId, excludePluginId);

        // An id the provider declared unusable (ExternalIdPolicy.RefusedIdPattern: ids it cannot parse, or that duplicate its
        // canonical form) is never stored; the canonical id is written by the plugin itself.
        if (ExternalIdPolicies.IsRefused(source, extId))
        {
            logger.LogWarning(
                "Refused to store unusable {Source} id {ExternalId} on media item {MediaItemId}",
                source, extId, mediaItemId);
            // Still flush -- the caller may have staged unrelated changes on this same context
            // and relies on this method's SaveChangesAsync as the commit point (see the
            // already-owned branch below).
            await db.SaveChangesAsync(ct);
            return;
        }

        // Root-caused a real duplicate (2026-08-30, "Dogma" / "Dogma (film)"): two MediaItems
        // ended up carrying the identical (source, externalId) pair because nothing checked
        // whether another item already owned it before writing. If one does, this item is
        // (almost certainly) a duplicate of that one -- don't silently attach the same
        // identity to both, which is exactly what let the pair sit unflagged. Skip the write
        // and log loudly enough to find rather than deciding FOR the user whether to merge or
        // delete.
        if (!skipConflictCheck)
        {
            var ownedByOther = await db.MediaExternalIds
                .Include(e => e.MediaItem)
                .Where(e => e.Source == source && e.ExternalId == extId && e.MediaItemId != mediaItemId)
                .FirstOrDefaultAsync(ct);
            if (ownedByOther is not null)
            {
                logger.LogWarning(
                    "Skipped attaching external id {Source}:{ExternalId} to media item {MediaItemId} -- " +
                    "already owned by media item {OtherMediaItemId} ({OtherName}). Likely duplicate.",
                    source, extId, mediaItemId, ownedByOther.MediaItemId, ownedByOther.MediaItem?.Name);
                // Still flush -- the caller may have already staged unrelated changes on `item`
                // (Name/Year/Overview/etc.) on this same db context before calling here, expecting
                // this method's own SaveChangesAsync to be the commit point.
                await db.SaveChangesAsync(ct);
                return;
            }
        }

        var existing = await db.MediaExternalIds
            .FirstOrDefaultAsync(e => e.MediaItemId == mediaItemId && e.Source == source, ct);

        bool idChanged = false;

        if (existing is null)
        {
            db.MediaExternalIds.Add(new MediaExternalId
            {
                MediaItemId = mediaItemId,
                Source      = source,
                ExternalId  = extId,
            });
        }
        else if (existing.ExternalId != extId)
        {
            existing.ExternalId = extId;
            idChanged = true;
        }

        // When the canonical ID changes, invalidate sibling plugins so they
        // re-enrich against the corrected identity. Exclude the plugin that just
        // supplied the new ID — its row is updated by the caller after this returns.
        if (idChanged)
        {
            var query = db.MediaEnrichments.Where(e => e.MediaItemId == mediaItemId);
            query = query.Where(e => e.PluginId != excludePluginId);

            var rows = await query.ToListAsync(ct);
            foreach (var row in rows)
            {
                row.Status     = EnrichmentStatus.Pending;
                row.RetryCount = 0;
                row.ExternalId = null;
            }
        }

        await db.SaveChangesAsync(ct);
    }
}
