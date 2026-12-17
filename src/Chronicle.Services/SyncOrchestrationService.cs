using System.Text.Json;
using Chronicle.Core.Helpers;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Services.Matching;
using Chronicle.Services.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Chronicle.Services;

public class SyncOrchestrationService : ISyncOrchestrationService
{
    private const string SyncStateKeyPrefix = "sync_state.";

    private readonly IServiceScopeFactory         _scopeFactory;
    private readonly IPluginRegistry              _registry;
    private readonly IMetadataResolutionService   _resolution;
    private readonly ILogger<SyncOrchestrationService> _log;
    private readonly IHostApplicationLifetime     _lifetime;

    public SyncOrchestrationService(
        IServiceScopeFactory scopeFactory,
        IPluginRegistry registry,
        IMetadataResolutionService resolution,
        ILogger<SyncOrchestrationService> log,
        IHostApplicationLifetime lifetime)
    {
        _scopeFactory = scopeFactory;
        _registry     = registry;
        _resolution   = resolution;
        _log          = log;
        _lifetime     = lifetime;
    }

    // Fires EnrichPendingAsync for every registered metadata provider in the background
    // so newly synced stubs are enriched without waiting for the next cron tick.
    private void TriggerEnrichmentInBackground()
    {
        var pluginIds = _registry.GetMetadataProviderEntries()
            .Select(e => e.PluginId)
            .ToList();

        foreach (var mpPluginId in pluginIds)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    var svc = scope.ServiceProvider.GetRequiredService<IMetadataEnrichmentService>();
                    await svc.EnrichPendingAsync(mpPluginId, _lifetime.ApplicationStopping);
                }
                catch (OperationCanceledException)
                {
                    // Normal shutdown — not an error.
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Background enrichment after sync failed for plugin {PluginId}", mpPluginId);
                }
            });
        }
    }

    public async Task<SyncSummary> SyncAsync(
        string pluginId, bool fullSync = false, int? userId = null, CancellationToken ct = default)
    {
        var provider = _registry.GetImportProvider(pluginId)
            ?? throw new InvalidOperationException($"Plugin '{pluginId}' has no IImportProvider.");

        if (!await provider.IsAuthenticatedAsync(ct))
            throw new InvalidOperationException($"Plugin '{pluginId}' is not authenticated.");

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();

        // Resolve the user who will own the library entries.
        // If the caller didn't supply one (e.g. background task), fall back to the first user.
        // A plugin tied to one person's account (manifest account_settings) syncs for that person only; others as before.
        var resolution = await scope.ServiceProvider.GetRequiredService<IPluginAccountService>().ResolveImportUserAsync(pluginId, userId, ct);
        if (!resolution.Allowed && resolution.ErrorCode != "NO_USERS")
            throw new InvalidOperationException(resolution.Message);
        int? resolvedUserId = resolution.UserId;
        if (resolvedUserId is null)
        {
            _log.LogWarning("SyncAsync: no users in DB yet — skipping library entry updates for {PluginId}", pluginId);
            resolvedUserId = 0;   // sentinel; library upserts will be skipped
        }

        var syncKey = $"{SyncStateKeyPrefix}{pluginId}.last_synced_at";
        DateTimeOffset? since = null;

        if (!fullSync)
        {
            var raw = await db.AppSettings.FindAsync([syncKey], ct);
            if (raw is not null && DateTimeOffset.TryParse(raw.Value, out var parsed))
                since = parsed;
        }

        _log.LogInformation("Starting {Mode} sync for {PluginId} (since={Since})",
            fullSync ? "full" : "delta", pluginId, since);

        // Recorded before asking, not after: whatever is watched while this sync runs is newer than this moment, so the next delta
        // sync still asks for it. Stamping the finish time skipped it for good.
        var syncStartedAt = DateTimeOffset.UtcNow;
        var historyTask   = provider.GetWatchHistoryAsync(since, ct);
        var ratingsTask   = provider.GetRatingsAsync(ct);
        var watchlistTask = provider.GetWatchlistAsync(ct);
        var progressTask  = provider.GetPlaybackProgressAsync(ct);
        await Task.WhenAll(historyTask, ratingsTask, watchlistTask, progressTask);

        var history   = await historyTask;
        var ratings   = await ratingsTask;
        var watchlist = await watchlistTask;
        var progress  = await progressTask;

        int itemsMatched = 0, stubsCreated = 0, watchEventsAdded = 0, creditsAdded = 0, progressUpdated = 0;
        var errors = new List<string>();

        foreach (var evt in history)
        {
            try
            {
                var (item, isNew) = await MatchOrCreateAsync(db, evt, pluginId, ct);
                if (isNew) stubsCreated++; else itemsMatched++;
                if (resolvedUserId > 0)
                    watchEventsAdded += await UpsertWatchEventAsync(db, item.Id, resolvedUserId.Value, evt, provider.Name, ct);

                // Library status belongs on the root show, not on individual episodes.
                var libraryItemId = item.ParentId.HasValue
                    ? await GetRootItemIdAsync(db, item, ct)
                    : item.Id;
                if (resolvedUserId > 0)
                    await UpsertLibraryStatusAsync(db, libraryItemId, resolvedUserId.Value, evt, ct);

                // Credits on new root-level items only (episodes don't expose per-episode credits).
                if (isNew && !item.ParentId.HasValue)
                    creditsAdded += await FetchAndStoreCreditsAsync(db, item.Id, evt.ExternalId, evt.MediaType, pluginId, provider, ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Sync error for item {ExternalId}", evt.ExternalId);
                errors.Add($"{evt.ExternalId}: {ex.Message}");
            }
        }

        foreach (var rating in ratings)
        {
            try
            {
                if (resolvedUserId > 0)
                    await UpsertRatingAsync(db, rating, pluginId, resolvedUserId.Value, ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Sync error processing rating {ExternalId}", rating.ExternalId);
                errors.Add($"rating {rating.ExternalId}: {ex.Message}");
            }
        }

        foreach (var entry in watchlist)
        {
            try
            {
                if (resolvedUserId > 0)
                    await UpsertWatchlistStatusAsync(db, entry, pluginId, resolvedUserId.Value, ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Sync error processing watchlist entry {ExternalId}", entry.ExternalId);
                errors.Add($"watchlist {entry.ExternalId}: {ex.Message}");
            }
        }

        foreach (var p in progress)
        {
            try
            {
                if (resolvedUserId > 0 && await UpsertPlaybackProgressAsync(db, p, pluginId, resolvedUserId.Value, ct))
                    progressUpdated++;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Sync error processing playback progress {ExternalId}", p.ExternalId);
                errors.Add($"progress {p.ExternalId}: {ex.Message}");
            }
        }

        // What the user HAS (owned, wishlisted), as opposed to what they played. Filed by GameLibraryImporter; a library
        // pull failing is reported but does not undo the history, ratings and watchlist handled above.
        Exception? libraryFailure = null;
        if (resolvedUserId > 0 && provider.GetCapabilities().SupportsLibrary)
        {
            try
            {
                var entries = await provider.GetLibraryAsync(ct);
                var lib = await new GameLibraryImporter(_registry, _resolution, _log)
                    .ImportAsync(db, pluginId, provider.Name, resolvedUserId.Value, entries, ct, provider.GetCapabilities().LibraryIsComplete);
                foreach (var note in lib.Notes) _log.LogWarning("Library import for {PluginId}: {Note}", pluginId, note);
                itemsMatched += lib.Matched; stubsCreated += lib.Created; watchEventsAdded += lib.Events;
                errors.AddRange(lib.Errors);
                var acct = await provider.GetAccountInfoAsync(ct);
                if (acct is not null)
                {
                    // A personal account belongs to its owner: kept for them alone, never in the shared settings table.
                    if (scope.ServiceProvider.GetRequiredService<IPluginAccountService>().AccountSettingsOf(pluginId).Count > 0)
                        await GameLibraryImporter.StoreAccountSectionsAsync(db, pluginId, resolvedUserId.Value, acct, ct);
                    else
                        await GameLibraryImporter.StoreAccountInfoAsync(db, pluginId, acct, ct);
                }
                _log.LogInformation("Library import for {PluginId}: {Entries} entries, {Created} new, {Matched} matched, {Skipped} skipped (removed by the user), {Errors} errors",
                    pluginId, entries.Count, lib.Created, lib.Matched, lib.Skipped, lib.Errors.Count);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Library import failed for {PluginId}", pluginId);
                errors.Add($"library: {ex.Message}");
                libraryFailure = ex;   // the import did not do what it was asked: the task must say so, not report success
            }
        }

        // Persist last-synced timestamp
        var setting = await db.AppSettings.FindAsync([syncKey], ct);
        if (setting is null)
            db.AppSettings.Add(new AppSetting { Key = syncKey, Value = syncStartedAt.ToString("O") });
        else
            setting.Value = syncStartedAt.ToString("O");
        await db.SaveChangesAsync(ct);

        // A show that has no seasons yet (added by hand, or whose first pull found nothing) gets its full history here:
        // the delta above only sees episodes watched after the last run. Never allowed to fail the sync.
        if (!fullSync && provider.GetCapabilities() is { SupportsHistory: true, SupportsShowHistory: true })
        {
            try { await BackfillChildlessShowsAsync(provider, resolvedUserId > 0 ? resolvedUserId : null, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.LogWarning(ex, "Backfill of shows without seasons failed for {PluginId}", pluginId); }
        }

        _log.LogInformation(
            "Sync complete for {PluginId}: {Matched} matched, {Created} stubs, {Events} events, {Credits} credits, {Progress} progress updates, {Errors} errors",
            pluginId, itemsMatched, stubsCreated, watchEventsAdded, creditsAdded, progressUpdated, errors.Count);

        if (stubsCreated > 0)
            TriggerEnrichmentInBackground();

        // A library that could not be read is a failed import. Without this a wrong account or a rejected key left the task showing
        // "completed successfully" with nothing imported and the reason only in the log. The rest of the sync (history, ratings, matched items)
        // has already been saved above; the exception makes the task's last run say what went wrong.
        if (libraryFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(libraryFailure).Throw();

        // Push what the service is missing back to it (Chronicle -> Trakt/Simkl). Automatic, after every import;
        // a plugin that cannot export, or has it switched off, is simply skipped. Never allowed to fail the import.
        try
        {
            var export = scope.ServiceProvider.GetService<Export.IExportService>();
            if (export is not null)
                await export.ExportAsync(pluginId, resolvedUserId > 0 ? resolvedUserId : null, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Export after the {PluginId} import failed", pluginId);
        }

        return new SyncSummary(itemsMatched, stubsCreated, watchEventsAdded, creditsAdded, errors, progressUpdated);
    }

    // -- Single-show history ------------------------------------------------------------------------------------------

    private const string ShowHistoryCheckedKeyPrefix = "sync_state.show_history_checked.";
    private const int    BackfillShowsPerRun         = 15;
    private static readonly TimeSpan NewShowRecheck  = TimeSpan.FromHours(12);   // shows added in the last two weeks
    private static readonly TimeSpan OldShowRecheck  = TimeSpan.FromDays(7);

    public async Task<SyncSummary> SyncShowAsync(int mediaItemId, int? userId = null, CancellationToken ct = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
        var providers = _registry.GetImportProviders()
            .Where(p => p.GetCapabilities() is { SupportsHistory: true, SupportsShowHistory: true }).ToList();
        return await SyncShowCoreAsync(db, mediaItemId, userId, providers, ct);
    }

    private async Task<SyncSummary> SyncShowCoreAsync(
        ChronicleDbContext db, int mediaItemId, int? userId,
        IReadOnlyList<IImportProvider> providers, CancellationToken ct)
    {
        var errors = new List<string>();
        int matched = 0, created = 0, events = 0;
        var empty = new SyncSummary(0, 0, 0, 0, errors);

        var show = await db.MediaItems.AsNoTracking()
            .Include(i => i.MediaType)
            .FirstOrDefaultAsync(i => i.Id == mediaItemId, ct);
        if (show is null || show.ParentId.HasValue || show.HierarchyLevel != 0 || show.MediaType is null
            || !MediaTypeRegistry.HasImportShape(show.MediaType.Name, ImportShapes.Episodic))
            return empty;

        var knownIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in await db.MediaExternalIds.AsNoTracking().Where(x => x.MediaItemId == mediaItemId).ToListAsync(ct))
            knownIds.TryAdd(e.Source, e.ExternalId);
        if (knownIds.Count == 0) return empty;

        var resolvedUserId = userId
            ?? await db.Users.OrderBy(u => u.Id).Select(u => (int?)u.Id).FirstOrDefaultAsync(ct)
            ?? 0;

        var asked = false;
        foreach (var provider in providers)
        {
            try
            {
                if (!await provider.IsAuthenticatedAsync(ct)) continue;
                var history = await provider.GetShowWatchHistoryAsync(knownIds, ct);
                asked = true;

                foreach (var evt in history)
                {
                    try
                    {
                        var (item, isNew) = await MatchOrCreateAsync(db, evt, provider.PluginId, ct);
                        if (isNew) created++; else matched++;
                        if (resolvedUserId > 0)
                        {
                            events += await UpsertWatchEventAsync(db, item.Id, resolvedUserId, evt, provider.Name, ct);
                            var libraryItemId = item.ParentId.HasValue ? await GetRootItemIdAsync(db, item, ct) : item.Id;
                            await UpsertLibraryStatusAsync(db, libraryItemId, resolvedUserId, evt, ct);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning(ex, "Show history error for item {ItemId}, event {ExternalId}", mediaItemId, evt.ExternalId);
                        errors.Add($"{evt.ExternalId}: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Show history pull from {PluginId} failed for item {ItemId}", provider.PluginId, mediaItemId);
                errors.Add($"{provider.PluginId}: {ex.Message}");
            }
        }

        // Remember that this show was looked at, so a show the services do not have is not asked about every 15 minutes.
        if (asked)
        {
            var key = ShowHistoryCheckedKeyPrefix + mediaItemId;
            var setting = await db.AppSettings.FindAsync([key], ct);
            if (setting is null) db.AppSettings.Add(new AppSetting { Key = key, Value = DateTimeOffset.UtcNow.ToString("O") });
            else setting.Value = DateTimeOffset.UtcNow.ToString("O");
            await db.SaveChangesAsync(ct);
        }

        _log.LogInformation(
            "Show history for item {ItemId} \"{Name}\": {Matched} matched, {Created} created, {Events} watch events, {Errors} errors",
            mediaItemId, show.Name, matched, created, events, errors.Count);

        if (created > 0) TriggerEnrichmentInBackground();
        return new SyncSummary(matched, created, events, 0, errors);
    }

    /// <summary>
    /// Gives every episodic root item that has no seasons yet its full history from <paramref name="provider"/>, a few per run.
    /// A show is asked about again after 12 hours (added in the last two weeks) or 7 days, whatever the answer was.
    /// </summary>
    private async Task BackfillChildlessShowsAsync(IImportProvider provider, int? userId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();

        var episodicTypeIds = (await db.MediaTypes.AsNoTracking().Select(t => new { t.Id, t.Name }).ToListAsync(ct))
            .Where(t => MediaTypeRegistry.HasImportShape(t.Name, ImportShapes.Episodic))
            .Select(t => t.Id).ToList();
        if (episodicTypeIds.Count == 0) return;

        var candidates = await db.MediaItems.AsNoTracking()
            .Where(m => m.ParentId == null && m.HierarchyLevel == 0 && episodicTypeIds.Contains(m.MediaTypeId)
                        && !db.MediaItems.Any(k => k.ParentId == m.Id))
            .OrderByDescending(m => m.CreatedAt)
            .Select(m => new { m.Id, m.CreatedAt })
            .Take(200)
            .ToListAsync(ct);
        if (candidates.Count == 0) return;

        var keys = candidates.Select(c => ShowHistoryCheckedKeyPrefix + c.Id).ToList();
        var checkedAt = await db.AppSettings.AsNoTracking()
            .Where(s => keys.Contains(s.Key))
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);

        var now = DateTimeOffset.UtcNow;
        var due = candidates.Where(c =>
        {
            if (!checkedAt.TryGetValue(ShowHistoryCheckedKeyPrefix + c.Id, out var raw)
                || !DateTimeOffset.TryParse(raw, out var last)) return true;
            var recheck = now - new DateTimeOffset(DateTime.SpecifyKind(c.CreatedAt, DateTimeKind.Utc)) < TimeSpan.FromDays(14)
                ? NewShowRecheck : OldShowRecheck;
            return now - last >= recheck;
        }).Take(BackfillShowsPerRun).ToList();
        if (due.Count == 0) return;

        _log.LogInformation("Backfilling history for {Count} show(s) without seasons from {PluginId}", due.Count, provider.PluginId);
        foreach (var c in due)
            await SyncShowCoreAsync(db, c.Id, userId, [provider], ct);
    }

    // ── Item matching ─────────────────────────────────────────────────────────

    internal async Task<(MediaItem item, bool isNew)> MatchOrCreateAsync(
        ChronicleDbContext db,
        ImportedWatchEvent evt,
        string pluginId,
        CancellationToken ct)
    {
        // Which hierarchy builder a play goes to is a property of the media type it belongs to (MediaType.ImportShape), not of
        // the type's name: episodic types build show/season/episode, author types author/series/book, artist types
        // artist/album/track.
        var mappedType = MediaItemMatcher.NormalizeMediaTypeName(evt.MediaType);
        if (MediaTypeRegistry.HasImportShape(mappedType, ImportShapes.Episodic)
            && evt.SeasonNumber.HasValue && evt.EpisodeNumber.HasValue)
            return await MatchOrCreateEpisodeAsync(db, evt, pluginId, ct);

        if (MediaTypeRegistry.HasImportShape(mappedType, ImportShapes.AuthorSeriesWork) && evt.AuthorName is not null)
            return await MatchOrCreateBookAsync(db, evt, pluginId, ct);

        if (MediaTypeRegistry.HasImportShape(mappedType, ImportShapes.ArtistAlbumTrack) && !string.IsNullOrWhiteSpace(evt.ArtistName))
            return await MatchOrCreateMusicAsync(db, evt, pluginId, ct);

        // 1. Own provider ExternalId match
        var byOwn = await db.MediaExternalIds
            .Where(e => e.Source == SourceFromPluginId(pluginId) && e.ExternalId == evt.ExternalId)
            .Select(e => e.MediaItemId)
            .FirstOrDefaultAsync(ct);
        if (byOwn != 0)
            return (await db.MediaItems.FindAsync([byOwn], ct)
                ?? throw new InvalidOperationException($"MediaItem {byOwn} missing"), false);

        // 2. AdditionalIds match
        foreach (var (source, extId) in evt.AdditionalIds)
        {
            var byAdditional = (await MediaItemMatcher.FindByIdOfSameKindAsync(db, source, extId, evt.MediaType, ct))?.Id ?? 0;
            if (byAdditional != 0)
            {
                // Graft the syncing plugin's own ExternalId so Stage 1 finds this item on the next sync.
                await GraftExternalIdAsync(db, byAdditional, pluginId, evt.ExternalId, ct);
                return (await db.MediaItems.FindAsync([byAdditional], ct)
                    ?? throw new InvalidOperationException($"MediaItem {byAdditional} missing"), false);
            }
        }

        // 3. Title + year fuzzy match — see MediaItemMatcher.FindByTitleYearAsync for the
        //    "Title"/"Title (Year)"/colon-dash-variant matching and the media-type scoping
        //    that keeps a TV show from matching a movie stub sharing the same title/year
        //    (e.g. "Star Wars: The Clone Wars (2008)" exists as both).
        if (evt.Title is not null && evt.Year.HasValue)
        {
            var mediaTypeId = await MediaItemMatcher.TryResolveMediaTypeIdForMatchAsync(db, evt.MediaType, ct);
            if (mediaTypeId.HasValue)
            {
                var byTitle = await MediaItemMatcher.FindByTitleYearAsync(db, evt.Title, evt.Year, mediaTypeId.Value, ct);
                if (byTitle is not null)
                {
                    await GraftExternalIdAsync(db, byTitle.Id, pluginId, evt.ExternalId, ct);
                    return (byTitle, false);
                }
            }
        }

        // 4. Fetch richer metadata from the provider and re-check cross-refs (Stage 4a)
        //    before creating a stub — catches the case where the item exists under a
        //    TMDB/IMDB/TVDB id that wasn't in the original watch event AdditionalIds.
        var provider = _registry.GetImportProvider(pluginId);
        ImportedItemMetadata? stageMeta = null;
        if (provider is not null)
        {
            try { stageMeta = await provider.GetItemMetadataAsync(evt.ExternalId, evt.MediaType, ct); }
            catch (Exception ex) { _log.LogWarning(ex, "GetItemMetadataAsync (Stage 4a) failed for {Id}", evt.ExternalId); }
        }
        if (stageMeta?.AdditionalIds is not null)
        {
            foreach (var (source, extId) in stageMeta.AdditionalIds)
            {
                var byMeta = (await MediaItemMatcher.FindByIdOfSameKindAsync(db, source, extId, evt.MediaType, ct))?.Id ?? 0;
                if (byMeta != 0)
                {
                    var found = await db.MediaItems.FindAsync([byMeta], ct)
                        ?? throw new InvalidOperationException($"MediaItem {byMeta} missing");
                    await GraftExternalIdAsync(db, found.Id, pluginId, evt.ExternalId, ct);
                    return (found, false);
                }
            }
        }

        // 4b. Create stub with the metadata already fetched
        return (await CreateStubAsync(db, evt, pluginId, stageMeta, ct), true);
    }

    private async Task<MediaItem> CreateStubAsync(
        ChronicleDbContext db,
        ImportedWatchEvent evt,
        string pluginId,
        ImportedItemMetadata? meta,
        CancellationToken ct)
    {
        var mediaTypeName = MediaItemMatcher.NormalizeMediaTypeName(evt.MediaType);
        var mediaType = await db.MediaTypes
            .FirstOrDefaultAsync(t => t.Name == mediaTypeName, ct)
            ?? throw new InvalidOperationException($"Media type '{mediaTypeName}' not found in database.");

        var stubTitle = meta?.Title ?? evt.Title ?? "Unknown";
        var stubYear  = meta?.Year  ?? evt.Year;

        // ── Race-condition guard ───────────────────────────────────────────────
        // Multiple concurrent enrichment/sync workers can reach Stage 4b
        // simultaneously (e.g. two watch events for the same film in one sync pass,
        // or a sync and an enrichment background task running in parallel). Each
        // worker passes Stages 1-3 without finding the item because the other's
        // INSERT hasn't committed yet. Do one final title+year lookup inside this
        // method before inserting so at most one stub is created.
        var normalizedTitle = MediaItemNormalizer.NormalizeName(stubTitle);
        // A stub is a root item: its twin is one too (a flat type such as movies also counts a collection member), never an episode or track.
        var rootCeiling = mediaType.HierarchyLevels > 1 ? 0 : 1;
        if (!string.IsNullOrEmpty(normalizedTitle))
        {
            var existing = await db.MediaItems
                .FirstOrDefaultAsync(m => m.MediaTypeId == mediaType.Id
                                       && m.HierarchyLevel <= rootCeiling
                                       && m.Year == stubYear
                                       && m.NormalizedName == normalizedTitle, ct);
            if (existing is not null)
            {
                // Another worker beat us to it — graft our ExternalId and return.
                await GraftExternalIdAsync(db, existing.Id, pluginId, evt.ExternalId, ct);
                return existing;
            }

            // Retry with a trailing disambiguator parenthetical stripped (e.g. "Dogma (film)"
            // -> "Dogma") -- a metadata source's own title can carry one even though the
            // already-catalogued row doesn't, which would otherwise create a duplicate stub
            // instead of matching it. See MediaItemNormalizer.StripTrailingParenthetical.
            var deparenthesized = MediaItemNormalizer.StripTrailingParenthetical(stubTitle);
            if (deparenthesized.Length > 0 && deparenthesized != stubTitle)
            {
                var deparenNormalized = MediaItemNormalizer.NormalizeName(deparenthesized);
                if (!string.IsNullOrEmpty(deparenNormalized) && deparenNormalized != normalizedTitle)
                {
                    existing = await db.MediaItems
                        .FirstOrDefaultAsync(m => m.MediaTypeId == mediaType.Id
                                               && m.HierarchyLevel <= rootCeiling
                                               && m.Year == stubYear
                                               && m.NormalizedName == deparenNormalized, ct);
                    if (existing is not null)
                    {
                        await GraftExternalIdAsync(db, existing.Id, pluginId, evt.ExternalId, ct);
                        return existing;
                    }
                }
            }
        }

        var item = new MediaItem
        {
            Name           = stubTitle,
            Year           = stubYear,
            MediaTypeId    = mediaType.Id,
            HierarchyLevel = 0,
            NormalizedName = normalizedTitle,
            CreatedAt      = DateTime.UtcNow,
            UpdatedAt      = DateTime.UtcNow,
        };

        // Write the provider's metadata directly into metadata_json so the plugin
        // metadata box is populated immediately after sync without waiting for a
        // separate enrichment run. Set MediaType on the entity so ResolveAsync has
        // the type context it needs to apply the priority assignment config.
        item.MediaType = mediaType;
        if (meta is not null)
        {
            MergeImportedMetadata(item, pluginId, meta);
            await _resolution.ResolveAsync(item, db, ct);
        }

        db.MediaItems.Add(item);
        await db.SaveChangesAsync(ct);

        // Store all known external IDs
        var allIds = new Dictionary<string, string>(evt.AdditionalIds)
        {
            [SourceFromPluginId(pluginId)] = evt.ExternalId
        };
        if (meta?.AdditionalIds is not null)
            foreach (var (s, v) in meta.AdditionalIds)
                allIds.TryAdd(s, v);

        foreach (var (source, extId) in allIds)
            db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = item.Id, Source = source, ExternalId = extId });

        // Seed enrichment rows for all loaded metadata plugins that support this media type.
        // For the syncing plugin itself: if we already have metadata from GetItemMetadataAsync,
        // seed as Completed so the enrichment runner doesn't redundantly re-fetch it.
        foreach (var (mpPluginId, mp, _) in _registry.GetMetadataProviderEntries())
        {
            var supported = mp.GetSupportedMediaTypes()
                .Any(t => string.Equals(t.MediaTypeName, mediaTypeName, StringComparison.OrdinalIgnoreCase));
            if (!supported) continue;

            var exists = await db.MediaEnrichments
                .AnyAsync(e => e.MediaItemId == item.Id && e.PluginId == mpPluginId, ct);
            if (exists) continue;

            allIds.TryGetValue(SourceFromPluginId(mpPluginId), out var knownId);
            var alreadyEnriched = meta is not null &&
                string.Equals(mpPluginId, pluginId, StringComparison.OrdinalIgnoreCase);
            db.MediaEnrichments.Add(new MediaItemEnrichment
            {
                MediaItemId     = item.Id,
                PluginId        = mpPluginId,
                Status          = alreadyEnriched ? EnrichmentStatus.Completed : EnrichmentStatus.Pending,
                LastCompletedAt = alreadyEnriched ? DateTime.UtcNow : null,
                MaxRetries      = 3,
                ExternalId      = knownId,
            });
        }

        await db.SaveChangesAsync(ct);
        return item;
    }

    // ── TV episode hierarchy ──────────────────────────────────────────────────

    private async Task<(MediaItem episode, bool isNew)> MatchOrCreateEpisodeAsync(
        ChronicleDbContext db, ImportedWatchEvent evt, string pluginId, CancellationToken ct)
    {
        var source = SourceFromPluginId(pluginId);

        // 1. Find existing episode by its synthetic ExternalId.
        var byId = await db.MediaExternalIds
            .Where(e => e.Source == source && e.ExternalId == evt.ExternalId)
            .Select(e => e.MediaItemId)
            .FirstOrDefaultAsync(ct);
        if (byId != 0)
            return (await db.MediaItems.FindAsync([byId], ct)
                   ?? throw new InvalidOperationException($"MediaItem {byId} disappeared during sync lookup."), false);

        // 2. Find or create the parent show using show-level data.
        var showEvt = evt with
        {
            ExternalId    = evt.ShowExternalId ?? evt.ExternalId,
            // The show is filed under the type the episode's own type stands for (tv_episode -> tv, anime_episode -> anime).
            MediaType     = MediaItemMatcher.NormalizeMediaTypeName(evt.MediaType),
            Title         = evt.ShowTitle ?? evt.Title,
            SeasonNumber  = null,
            EpisodeNumber = null,
            ShowExternalId = null,
            ShowTitle     = null,
        };
        var (show, _) = await MatchOrCreateAsync(db, showEvt, pluginId, ct);

        // 3. Find or create the Season node.
        var season = await db.MediaItems.FirstOrDefaultAsync(
            i => i.ParentId == show.Id && i.HierarchyLevel == 1 && i.Number == evt.SeasonNumber, ct);
        if (season is null)
        {
            season = new MediaItem
            {
                Name           = $"Season {evt.SeasonNumber}",
                MediaTypeId    = show.MediaTypeId,
                ParentId       = show.Id,
                HierarchyLevel = 1,
                Number         = evt.SeasonNumber,
                CreatedAt      = DateTime.UtcNow,
                UpdatedAt      = DateTime.UtcNow,
            };
            db.MediaItems.Add(season);
            await db.SaveChangesAsync(ct);
        }

        // 4. Find or create the Episode node.
        var episode = await db.MediaItems.FirstOrDefaultAsync(
            i => i.ParentId == season.Id && i.HierarchyLevel == 2 && i.Number == evt.EpisodeNumber, ct);
        if (episode is not null)
            return (episode, false);

        episode = new MediaItem
        {
            Name           = evt.Title ?? $"S{evt.SeasonNumber:D2}E{evt.EpisodeNumber:D2}",
            Year           = evt.Year,
            MediaTypeId    = show.MediaTypeId,
            ParentId       = season.Id,
            HierarchyLevel = 2,
            Number         = evt.EpisodeNumber,
            CreatedAt      = DateTime.UtcNow,
            UpdatedAt      = DateTime.UtcNow,
        };
        db.MediaItems.Add(episode);
        await db.SaveChangesAsync(ct);

        db.MediaExternalIds.Add(new MediaExternalId
        {
            MediaItemId = episode.Id,
            Source      = source,
            ExternalId  = evt.ExternalId,
        });
        await db.SaveChangesAsync(ct);

        return (episode, true);
    }

    // ── Book/audiobook hierarchy ──────────────────────────────────────────────

    private async Task<(MediaItem item, bool isNew)> MatchOrCreateBookAsync(
        ChronicleDbContext db, ImportedWatchEvent evt, string pluginId, CancellationToken ct)
    {
        var mediaTypeName = MediaItemMatcher.NormalizeMediaTypeName(evt.MediaType);
        var mediaType = await db.MediaTypes
            .FirstOrDefaultAsync(t => t.Name == mediaTypeName, ct)
            ?? throw new InvalidOperationException($"Media type '{mediaTypeName}' not found in database.");

        // ── Level 0: Author ───────────────────────────────────────────────────
        var authorName = evt.AuthorName ?? "Unknown";
        var authorNameLower = authorName.ToLowerInvariant();
        var author = await db.MediaItems
            .FirstOrDefaultAsync(i => i.MediaTypeId == mediaType.Id
                && i.HierarchyLevel == 0
                && i.Name.ToLower() == authorNameLower
                && i.ParentId == null, ct);

        // Still no match -- try a loose, whitespace-insensitive comparison before creating a
        // new author. Root-caused a real duplicate (2026-08-31): "James S. A. Corey" vs "James
        // S.A. Corey" are the same author, spaced differently around their initials, and even
        // the case-insensitive exact check above treats them as different names.
        if (author is null)
        {
            var looseTarget = MediaItemNormalizer.NormalizeNameLoose(authorName);
            if (!string.IsNullOrEmpty(looseTarget))
            {
                var rootAuthors = await db.MediaItems
                    .Where(i => i.MediaTypeId == mediaType.Id && i.HierarchyLevel == 0 && i.ParentId == null)
                    .ToListAsync(ct);
                author = rootAuthors.FirstOrDefault(
                    i => MediaItemNormalizer.NormalizeNameLoose(i.Name) == looseTarget);
            }
        }
        if (author is null)
        {
            author = new MediaItem
            {
                Name           = authorName,
                MediaTypeId    = mediaType.Id,
                HierarchyLevel = 0,
                CreatedAt      = DateTime.UtcNow,
                UpdatedAt      = DateTime.UtcNow,
            };
            db.MediaItems.Add(author);
            await db.SaveChangesAsync(ct);
        }

        // Some import sources (confirmed live 2026-09-27, Hardcover) give no SeriesName but fold the book's
        // series position into the title itself ("He Who Fights with Monsters #4"): treated as a standalone
        // title, that minted a brand-new duplicate of the already-scanned series book on every sync. The
        // same split the file scanner uses for an embedded series tag applies here.
        var seriesName = evt.SeriesName;
        var bookNumber = (int?)null;
        var bookTitle  = evt.Title;
        if (seriesName is null && bookTitle is not null)
        {
            var (splitName, splitNumber) = FileScanService.SplitSeriesTag(bookTitle);
            if (splitNumber.HasValue) (seriesName, bookNumber, bookTitle) = (splitName, splitNumber, splitName);
        }

        // ── Level 1: Series (optional) ────────────────────────────────────────
        MediaItem? seriesItem = null;
        if (seriesName is not null)
        {
            var seriesNameLower = seriesName.ToLowerInvariant();
            seriesItem = await db.MediaItems
                .FirstOrDefaultAsync(i => i.ParentId == author.Id
                    && i.HierarchyLevel == 1
                    && i.Name.ToLower() == seriesNameLower, ct);
            if (seriesItem is null)
            {
                seriesItem = new MediaItem
                {
                    Name           = seriesName,
                    MediaTypeId    = mediaType.Id,
                    HierarchyLevel = 1,
                    ParentId       = author.Id,
                    CreatedAt      = DateTime.UtcNow,
                    UpdatedAt      = DateTime.UtcNow,
                };
                db.MediaItems.Add(seriesItem);
                await db.SaveChangesAsync(ct);
            }
        }

        // ── Level 2 (or 1 if standalone): Book ───────────────────────────────
        var bookParentId = seriesItem?.Id ?? author.Id;
        var bookLevel    = seriesItem is not null ? 2 : 1;

        // Stage 1: own ExternalId
        var source = SourceFromPluginId(pluginId);
        var byOwn  = await db.MediaExternalIds
            .Where(e => e.Source == source && e.ExternalId == evt.ExternalId)
            .Select(e => e.MediaItemId)
            .FirstOrDefaultAsync(ct);
        if (byOwn != 0)
            return (await db.MediaItems.FindAsync([byOwn], ct)
                   ?? throw new InvalidOperationException($"MediaItem {byOwn} disappeared during sync lookup."), false);

        // Stage 2: AdditionalIds
        foreach (var (src, extId) in evt.AdditionalIds)
        {
            var byAdditional = await db.MediaExternalIds
                .Where(e => e.Source == src && e.ExternalId == extId)
                .Select(e => e.MediaItemId)
                .FirstOrDefaultAsync(ct);
            if (byAdditional != 0)
            {
                await GraftExternalIdAsync(db, byAdditional, pluginId, evt.ExternalId, ct);
                return (await db.MediaItems.FindAsync([byAdditional], ct)
                       ?? throw new InvalidOperationException($"MediaItem {byAdditional} disappeared during sync lookup."), false);
            }
        }

        // Stage 3: book position under the resolved series -- the file scanner already numbers a series'
        // books (see FileScanService), so an import source that only carries the position (no year, an
        // approximate/different title) still lands on the SAME book instead of minting a duplicate.
        if (bookNumber.HasValue)
        {
            var byNumber = await db.MediaItems
                .FirstOrDefaultAsync(i => i.ParentId == bookParentId && i.Number == bookNumber, ct);
            if (byNumber is not null)
            {
                await GraftExternalIdAsync(db, byNumber.Id, pluginId, evt.ExternalId, ct);
                return (byNumber, false);
            }
        }

        // Stage 4: title + year under the resolved parent
        if (bookTitle is not null && evt.Year.HasValue)
        {
            var byTitle = await db.MediaItems
                .FirstOrDefaultAsync(i => i.ParentId == bookParentId
                    && i.Year == evt.Year
                    && i.Name == bookTitle, ct);
            if (byTitle is not null)
            {
                await GraftExternalIdAsync(db, byTitle.Id, pluginId, evt.ExternalId, ct);
                return (byTitle, false);
            }
        }

        // Stage 5: create stub
        var stubTitle = bookTitle ?? "Unknown";
        var stub = new MediaItem
        {
            Name           = evt.Year.HasValue ? $"{stubTitle} ({evt.Year})" : stubTitle,
            Year           = evt.Year,
            Number         = bookNumber,
            MediaTypeId    = mediaType.Id,
            HierarchyLevel = bookLevel,
            ParentId       = bookParentId,
            CreatedAt      = DateTime.UtcNow,
            UpdatedAt      = DateTime.UtcNow,
        };
        db.MediaItems.Add(stub);
        await db.SaveChangesAsync(ct);

        db.MediaExternalIds.Add(new MediaExternalId
        {
            MediaItemId = stub.Id,
            Source      = source,
            ExternalId  = evt.ExternalId,
        });
        foreach (var (s, v) in evt.AdditionalIds)
            db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = stub.Id, Source = s, ExternalId = v });

        // Seed enrichment rows for all metadata plugins supporting this media type
        foreach (var (mpPluginId, mp, _) in _registry.GetMetadataProviderEntries())
        {
            var supported = mp.GetSupportedMediaTypes()
                .Any(t => string.Equals(t.MediaTypeName, mediaTypeName, StringComparison.OrdinalIgnoreCase));
            if (!supported) continue;
            var exists = await db.MediaEnrichments
                .AnyAsync(e => e.MediaItemId == stub.Id && e.PluginId == mpPluginId, ct);
            if (exists) continue;
            db.MediaEnrichments.Add(new MediaItemEnrichment
            {
                MediaItemId = stub.Id,
                PluginId    = mpPluginId,
                Status      = EnrichmentStatus.Pending,
                MaxRetries  = 3,
            });
        }
        await db.SaveChangesAsync(ct);

        return (stub, true);
    }

    // ── Music hierarchy ───────────────────────────────────────────────────────

    internal const string UnknownAlbumName = "Unknown Album";

    /// <summary>
    /// Finds or creates the Artist → Album → Track chain for one imported play.
    ///
    /// Names must match EXACTLY (case-insensitively, ignoring surrounding whitespace) at every level; no
    /// year-prefix, parenthetical or punctuation folding. The one looser path is an identifier: a MusicBrainz
    /// recording id carried by the play matches its track directly. A play that matches nothing becomes a new
    /// stub. The importing plugin's own ExternalId is NOT grafted onto an existing item: a play carries a
    /// name-built id that would overwrite the richer id the metadata plugin already stored for it.
    /// </summary>
    private async Task<(MediaItem item, bool isNew)> MatchOrCreateMusicAsync(
        ChronicleDbContext db, ImportedWatchEvent evt, string pluginId, CancellationToken ct)
    {
        var musicTypeName = MediaItemMatcher.NormalizeMediaTypeName(evt.MediaType);
        var mediaType = await db.MediaTypes.FirstOrDefaultAsync(t => t.Name == musicTypeName, ct)
            ?? throw new InvalidOperationException($"Media type '{musicTypeName}' not found in database.");
        var source = SourceFromPluginId(pluginId);

        // Track shortcuts: an id match needs no artist/album at all.
        var byOwn = await db.MediaExternalIds
            .Where(e => e.Source == source && e.ExternalId == evt.ExternalId)
            .Select(e => e.MediaItemId).FirstOrDefaultAsync(ct);
        if (byOwn != 0 && await db.MediaItems.FindAsync([byOwn], ct) is { } ownItem)
            return (ownItem, false);

        foreach (var (src, extId) in evt.AdditionalIds)
        {
            var byAdditional = await db.MediaExternalIds
                .Where(e => e.Source == src && e.ExternalId == extId)
                .Select(e => e.MediaItemId).FirstOrDefaultAsync(ct);
            if (byAdditional != 0 && await db.MediaItems.FindAsync([byAdditional], ct) is { } found)
                return (found, false);
        }

        // Level 0: Artist
        var artistName = evt.ArtistName!.Trim();
        var artist = await FindMusicItemAsync(db, mediaType.Id, 0, null, artistName, ct)
            ?? await CreateMusicItemAsync(db, mediaType.Id, 0, null, artistName, ct);

        // A play with no album: the track may already sit under one of the artist's real albums, so look there
        // before an "Unknown Album" is created for it.
        var hasAlbum = !string.IsNullOrWhiteSpace(evt.AlbumName);
        if (!hasAlbum && await FindTrackUnderArtistAsync(db, mediaType.Id, artist.Id, evt.Title, ct) is { } underArtist)
            return (underArtist, false);

        // Level 1: Album
        var albumName = hasAlbum ? evt.AlbumName!.Trim() : UnknownAlbumName;
        var album = await FindMusicItemAsync(db, mediaType.Id, 1, artist.Id, albumName, ct)
            ?? await CreateMusicItemAsync(db, mediaType.Id, 1, artist.Id, albumName, ct);

        // Level 2: Track
        var track = await FindMusicItemAsync(db, mediaType.Id, 2, album.Id, evt.Title, ct);
        if (track is not null) return (track, false);

        var stub = await CreateMusicItemAsync(db, mediaType.Id, 2, album.Id, evt.Title.Trim(), ct);
        foreach (var (s, v) in evt.AdditionalIds)
            db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = stub.Id, Source = s, ExternalId = v });
        await db.SaveChangesAsync(ct);
        return (stub, true);
    }

    private static async Task<MediaItem?> FindMusicItemAsync(
        ChronicleDbContext db, int mediaTypeId, int level, int? parentId, string name, CancellationToken ct)
    {
        var lower = name.Trim().ToLowerInvariant();
        return await db.MediaItems
            .FirstOrDefaultAsync(i => i.MediaTypeId == mediaTypeId && i.HierarchyLevel == level
                && i.ParentId == parentId && i.Name.ToLower() == lower, ct);
    }

    private static async Task<MediaItem?> FindTrackUnderArtistAsync(
        ChronicleDbContext db, int mediaTypeId, int artistId, string title, CancellationToken ct)
    {
        var lower = title.Trim().ToLowerInvariant();
        return await db.MediaItems
            .FirstOrDefaultAsync(i => i.MediaTypeId == mediaTypeId && i.HierarchyLevel == 2
                && i.Name.ToLower() == lower
                && db.MediaItems.Any(al => al.Id == i.ParentId && al.ParentId == artistId && al.HierarchyLevel == 1), ct);
    }

    private async Task<MediaItem> CreateMusicItemAsync(
        ChronicleDbContext db, int mediaTypeId, int level, int? parentId, string name, CancellationToken ct)
    {
        var item = new MediaItem
        {
            Name = name, MediaTypeId = mediaTypeId, HierarchyLevel = level, ParentId = parentId,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync(ct);

        // Pending enrichment rows for every metadata plugin that handles this type.
        var typeName = MediaTypeRegistry.FindById(mediaTypeId)?.Name ?? string.Empty;
        foreach (var (mpPluginId, mp, _) in _registry.GetMetadataProviderEntries())
        {
            if (!mp.GetSupportedMediaTypes().Any(t => MediaTypeRegistry.ProviderDeclaresType(t.MediaTypeName, typeName)))
                continue;
            db.MediaEnrichments.Add(new MediaItemEnrichment
            {
                MediaItemId = item.Id, PluginId = mpPluginId,
                Status = EnrichmentStatus.Pending, MaxRetries = 3,
            });
        }
        await db.SaveChangesAsync(ct);
        return item;
    }

    private static async Task<int> GetRootItemIdAsync(
        ChronicleDbContext db, MediaItem item, CancellationToken ct)
    {
        var current = item;
        while (current.ParentId.HasValue)
        {
            current = await db.MediaItems.FindAsync([current.ParentId.Value], ct)
                ?? throw new InvalidOperationException($"Parent {current.ParentId} not found");
        }
        return current.Id;
    }

    // ── Watch event ───────────────────────────────────────────────────────────

    private static async Task<int> UpsertWatchEventAsync(
        ChronicleDbContext db, int mediaItemId, int userId, ImportedWatchEvent evt, string sourceName, CancellationToken ct)
    {
        var ts = evt.WatchedAt.UtcDateTime;

        // A watch dated at or before the user's own reset of this item is history they explicitly
        // cleared -- re-importing it (a periodic Trakt/SIMKL sync) would resurrect it.
        var resetAt = await db.UserLibraries.AsNoTracking()
            .Where(l => l.UserId == userId && l.MediaItemId == mediaItemId)
            .Select(l => l.WatchResetAt).FirstOrDefaultAsync(ct);
        if (WatchResetGuard.IsAtOrBeforeReset(ts, null, resetAt)) return 0;

        // Approximate timestamps (source gave no real per-item time, so we fell back to
        // "now") are a fresh value on every sync run and can never match by exact equality.
        // Treat "any event already recorded for this item" as the dedup key instead, or a
        // daily sync would insert a new fake "just watched" event forever.
        var exists = evt.WatchedAtIsApproximate
            ? await db.InteractionEvents
                .AnyAsync(e => e.UserId == userId && e.MediaItemId == mediaItemId, ct)
            : await db.InteractionEvents
                .AnyAsync(e => e.UserId == userId && e.MediaItemId == mediaItemId && e.Timestamp == ts, ct);
        if (exists) return 0;

        db.InteractionEvents.Add(new InteractionEvent
        {
            UserId          = userId,
            MediaItemId     = mediaItemId,
            Timestamp       = ts,
            ProgressPercent = evt.ProgressPercent ?? 100,
            DeviceName      = sourceName,
            MarkedAsWatched = true,
            CreatedAt       = DateTime.UtcNow,
            IsApproximateTimestamp = evt.WatchedAtIsApproximate,
        });
        await db.SaveChangesAsync(ct);
        return 1;
    }

    // ── Library status ────────────────────────────────────────────────────────

    private static async Task UpsertLibraryStatusAsync(
        ChronicleDbContext db, int mediaItemId, int userId, ImportedWatchEvent evt, CancellationToken ct)
    {
        var entry = await db.UserLibraries
            .FirstOrDefaultAsync(l => l.UserId == userId && l.MediaItemId == mediaItemId, ct);

        // An episode of a show is something you are partway through; anything else is done when played.
        var newStatus = MediaTypeRegistry.HasImportShape(MediaItemMatcher.NormalizeMediaTypeName(evt.MediaType), ImportShapes.Episodic)
            ? LibraryStatus.Watching
            : LibraryStatus.Completed;

        if (entry is null)
        {
            db.UserLibraries.Add(new UserLibrary
            {
                UserId      = userId,
                MediaItemId = mediaItemId,
                Status      = newStatus,
                AddedAt     = DateTime.UtcNow,
                UpdatedAt   = DateTime.UtcNow,
                CompletedAt = newStatus == LibraryStatus.Completed ? DateTime.UtcNow : null,
            });
            await db.SaveChangesAsync(ct);
        }
        else if (entry.Status is LibraryStatus.PlanToWatch or LibraryStatus.Unwatched)
        {
            entry.Status      = newStatus;
            entry.CompletedAt ??= newStatus == LibraryStatus.Completed ? DateTime.UtcNow : null;
            await db.SaveChangesAsync(ct);
        }
    }

    private static async Task UpsertWatchlistStatusAsync(
        ChronicleDbContext db, ImportedWatchlistEntry entry, string pluginId, int userId, CancellationToken ct)
    {
        var source = SourceFromPluginId(pluginId);
        var mediaItemId = await db.MediaExternalIds
            .Where(e => e.Source == source && e.ExternalId == entry.ExternalId)
            .Select(e => e.MediaItemId)
            .FirstOrDefaultAsync(ct);
        if (mediaItemId == 0) return;

        var lib = await db.UserLibraries
            .FirstOrDefaultAsync(l => l.UserId == userId && l.MediaItemId == mediaItemId, ct);
        if (lib is null)
        {
            db.UserLibraries.Add(new UserLibrary
            {
                UserId      = userId,
                MediaItemId = mediaItemId,
                Status      = LibraryStatus.PlanToWatch,
                AddedAt     = DateTime.UtcNow,
                UpdatedAt   = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);
        }
    }

    internal static async Task UpsertRatingAsync(
        ChronicleDbContext db, ImportedRating rating, string pluginId, int userId, CancellationToken ct)
    {
        var source = SourceFromPluginId(pluginId);
        var mediaItemId = await db.MediaExternalIds
            .Where(e => e.Source == source && e.ExternalId == rating.ExternalId)
            .Select(e => e.MediaItemId)
            .FirstOrDefaultAsync(ct);

        // Fall back to AdditionalIds (TMDB/IMDB/TVDB/etc, carried on every ImportedRating --
        // see e.g. SimklImportProvider.GetRatingsAsync's own BuildIds call) the same way
        // MatchOrCreateItemAsync's own Stage 2 already does for watch events. Confirmed real
        // gap (2026-09-04, per-user report "SIMKL ratings aren't trickling down"): a rating
        // was previously dropped SILENTLY whenever the item wasn't matched to this exact
        // provider's own ExternalId -- which happens whenever the item was originally
        // identified through a different plugin (e.g. TMDB enrichment matched it, but SIMKL's
        // own identification never separately ran or failed) even though the two providers'
        // shared TMDB/IMDB id proves it's unambiguously the same title. Unlike watch events,
        // this deliberately does NOT fall through to a title/year fuzzy match or create a
        // stub -- a bare rating with no other evidence isn't reason enough to add a new
        // catalog item, only to attach to one that demonstrably already exists.
        if (mediaItemId == 0)
        {
            foreach (var (addlSource, addlId) in rating.AdditionalIds)
            {
                mediaItemId = await db.MediaExternalIds
                    .Where(e => e.Source == addlSource && e.ExternalId == addlId)
                    .Select(e => e.MediaItemId)
                    .FirstOrDefaultAsync(ct);
                if (mediaItemId != 0)
                {
                    // Graft this provider's own ExternalId so Stage 1 finds this item directly
                    // on the next sync, same as the watch-event matcher already does.
                    await GraftExternalIdAsync(db, mediaItemId, pluginId, rating.ExternalId, ct);
                    break;
                }
            }
        }

        if (mediaItemId == 0) return;

        var lib = await db.UserLibraries
            .FirstOrDefaultAsync(l => l.UserId == userId && l.MediaItemId == mediaItemId, ct);
        if (lib is null)
        {
            // Confirmed real bug (2026-08-30): a rating for an item that's matched in Chronicle's
            // catalog but has no UserLibrary row yet (e.g. rated directly on Trakt/Simkl without
            // ever syncing a watch event for it, or synced before this item was auto-tracked) was
            // silently dropped -- same "create if missing" pattern UpsertWatchEventAsync and
            // UpsertWatchlistStatusAsync already use, just missing here. A rating is itself strong
            // evidence the item was watched, so the new row defaults to Completed rather than the
            // Unwatched a plain auto-track would use.
            lib = new UserLibrary
            {
                UserId      = userId,
                MediaItemId = mediaItemId,
                Status      = LibraryStatus.Completed,
                AddedAt     = DateTime.UtcNow,
                UpdatedAt   = DateTime.UtcNow,
                CompletedAt = DateTime.UtcNow,
            };
            db.UserLibraries.Add(lib);
        }

        // Per-user request (2026-08-30): "the most recent status wins" -- a rating already
        // present with a NEWER timestamp than this sync's own (e.g. rated more recently on
        // Chronicle's web UI, or pushed from Kodi via Chronicle_Rating) must not be clobbered
        // by a stale value from this pass. A rating with no recorded timestamp yet (predates
        // this column, or came from a source with no real timestamp -- see Simkl's own
        // GetRatingsAsync doc) is treated as unconditionally old so a real incoming timestamp
        // always wins.
        if (lib.UserRatingUpdatedAt is { } existingRatedAt && rating.RatedAt.UtcDateTime <= existingRatedAt)
            return;

        lib.UserRating          = rating.Rating;
        lib.UserRatingUpdatedAt = rating.RatedAt.UtcDateTime;

        // Same "a rating is itself strong evidence the item was watched" reasoning the
        // brand-new-row branch above already applies -- previously only honored when this
        // upsert happened to CREATE the row. An item auto-tracked earlier for some other
        // reason (e.g. a plain library-status sync with no rating yet) kept an existing
        // Unwatched/PlanToWatch row forever, even after a real rating arrived, which is what
        // made "I rated this on Simkl" look like it hadn't synced at all in Chronicle's UI.
        // Never downgrades a more specific in-progress state (Watching/Dropped) the user or
        // Kodi has already set.
        if (lib.Status is LibraryStatus.Unwatched or LibraryStatus.PlanToWatch)
        {
            lib.Status      = LibraryStatus.Completed;
            lib.CompletedAt ??= DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Feed path for ImportedPlaybackProgress (Trakt's GET /sync/playback/{movies,episodes} --
    /// see that record's own doc for why Simkl never supplies any). Same "most recent wins"
    /// rule as UpsertRatingAsync, compared against ResumeUpdatedAt -- this device's own live
    /// scrobbles (ScrobbleService) and another sync source both write that same field, so a
    /// stale Trakt sync must never overwrite a genuinely more recent position. Returns true
    /// when the position was actually applied (for the caller's own summary count), false when
    /// skipped (no match, or a newer position already on file).
    /// </summary>
    internal static async Task<bool> UpsertPlaybackProgressAsync(
        ChronicleDbContext db, ImportedPlaybackProgress progress, string pluginId, int userId, CancellationToken ct)
    {
        var source = SourceFromPluginId(pluginId);
        var mediaItemId = await db.MediaExternalIds
            .Where(e => e.Source == source && e.ExternalId == progress.ExternalId)
            .Select(e => e.MediaItemId)
            .FirstOrDefaultAsync(ct);
        if (mediaItemId == 0) return false;

        // Progress belongs on the episode/movie item itself (unlike library STATUS, which
        // belongs on the root show) -- Kodi's own resume field is per-episode, and so is
        // Chronicle's own ResumePositionPercent (see ScrobbleService).
        var lib = await db.UserLibraries
            .FirstOrDefaultAsync(l => l.UserId == userId && l.MediaItemId == mediaItemId, ct);
        if (lib is null)
        {
            lib = new UserLibrary
            {
                UserId      = userId,
                MediaItemId = mediaItemId,
                Status      = LibraryStatus.Watching,
                AddedAt     = DateTime.UtcNow,
                UpdatedAt   = DateTime.UtcNow,
                StartedAt   = DateTime.UtcNow,
            };
            db.UserLibraries.Add(lib);
        }
        else if (lib.Status is LibraryStatus.Unwatched or LibraryStatus.PlanToWatch)
        {
            // Don't downgrade Completed/Dropped/OnHold/Rewatching -- an in-progress position
            // from a sync source doesn't necessarily mean they're watching it again right now.
            lib.Status = LibraryStatus.Watching;
        }

        // Snapshot BEFORE either field below gets mutated -- see ScrobbleService.
        // UpsertLibraryStateAsync's identical snapshot for the full reasoning: LastKnownProgressAt
        // is a brand-new column (2026-09-09), so every pre-existing row has it null even though
        // ResumeUpdatedAt may already reflect a genuinely newer progress event. Without comparing
        // against BOTH, an out-of-order/duplicate sync tick could slip into LastKnownProgressPercent
        // as if it were fresh, disagreeing with a newer ResumePositionPercent recorded moments
        // earlier for the same item.
        var priorResumeUpdatedAt = lib.ResumeUpdatedAt;
        var priorMostRecentProgressAt = ProgressTimestampHelper.Latest(priorResumeUpdatedAt, lib.LastKnownProgressAt);

        // Each field is guarded against staleness independently -- NOT one gating the other --
        // since they can genuinely diverge. Code-review catch (2026-09-09): an earlier version
        // had the ResumePositionPercent staleness check `return false` before ever reaching the
        // LastKnownProgressPercent block, so a row with an already-populated ResumeUpdatedAt but
        // a null LastKnownProgressAt could have LastKnownProgressPercent permanently skipped by a
        // Trakt sync tick that's merely a duplicate/non-newer report against the OLD field, even
        // though it would have been newer than the (nonexistent) old value of the NEW field.
        var resumeIsNewer = priorResumeUpdatedAt is not DateTime existingResumeAt
            || progress.UpdatedAt.UtcDateTime > existingResumeAt;
        if (resumeIsNewer)
        {
            lib.ResumePositionPercent = progress.ProgressPercent;
            lib.ResumeUpdatedAt       = progress.UpdatedAt.UtcDateTime;
        }

        // Unlike ResumePositionPercent above, this is never cleared on completion -- see
        // UserLibrary.LastKnownProgressPercent's own doc and ScrobbleService.UpsertLibraryStateAsync's
        // identical write for a live Kodi scrobble. Without this, an item whose only progress
        // signal ever came from Trakt's playback sync (never scrobbled directly) would still
        // fall back to a flat 100% once marked Completed, instead of the real percent Trakt
        // last reported -- same bug, different ingestion path. Compared against
        // priorMostRecentProgressAt (see its own doc above), not just this field's own
        // (possibly-never-yet-populated) timestamp. Strict '>', matching resumeIsNewer right
        // above (not ScrobbleService's own '>=' -- code-review catch, 2026-09-09: a repeat sync
        // tick reporting the exact same UpdatedAt as already stored is a duplicate/no-op, not a
        // genuinely newer report, and treating it as "newer" made this method return true and
        // inflate the caller's progressUpdated count for nothing having actually changed).
        var knownProgressIsNewer = priorMostRecentProgressAt is not DateTime existingKnownAt
            || progress.UpdatedAt.UtcDateTime > existingKnownAt;
        if (knownProgressIsNewer)
        {
            lib.LastKnownProgressPercent = progress.ProgressPercent;
            lib.LastKnownProgressAt      = progress.UpdatedAt.UtcDateTime;
        }

        if (!resumeIsNewer && !knownProgressIsNewer)
            return false;

        lib.UpdatedAt             = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    // ── Credits ───────────────────────────────────────────────────────────────

    private async Task<int> FetchAndStoreCreditsAsync(
        ChronicleDbContext db, int mediaItemId, string externalId,
        string mediaType, string pluginId, IImportProvider provider, CancellationToken ct)
    {
        List<ImportedCredit> credits;
        try { credits = await provider.GetCreditsAsync(externalId, mediaType, ct); }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "GetCreditsAsync failed for {Id}", externalId);
            return 0;
        }

        if (credits.Count == 0) return 0;

        var source = SourceFromPluginId(pluginId);
        var old = db.MediaCredits.Where(c => c.MediaItemId == mediaItemId && c.Source == source);
        db.MediaCredits.RemoveRange(old);

        foreach (var credit in credits)
        {
            db.MediaCredits.Add(new MediaCredit
            {
                MediaItemId      = mediaItemId,
                PersonName       = credit.PersonName,
                Role             = credit.Role,
                CharacterName    = credit.CharacterName,
                BillingOrder     = credit.BillingOrder,
                Source           = source,
                ExternalPersonId = credit.ExternalPersonId,
            });
        }

        await db.SaveChangesAsync(ct);
        return credits.Count;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string SourceFromPluginId(string pluginId) =>
        PluginIdHelper.ToSource(pluginId);

    private static void MergeImportedMetadata(MediaItem item, string pluginId, ImportedItemMetadata meta)
    {
        var existing = string.IsNullOrEmpty(item.MetadataJson)
            ? new Dictionary<string, JsonElement>()
            : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(item.MetadataJson) ?? [];

        // Field names must match MetadataResolutionService.FieldMap so that ResolveAsync
        // can promote values from this blob to item first-class columns (PosterUrl, Overview…).
        // MetadataBlobOptions enforces camelCase so any future addition to this object that
        // accidentally uses PascalCase (e.g. PosterUrl instead of posterUrl) is still correct.
        existing[pluginId] = JsonSerializer.SerializeToElement(new
        {
            title          = meta.Title,
            year           = meta.Year,
            overview       = meta.Overview,
            posterUrl      = meta.PosterUrl,
            backdropUrl    = meta.FanartUrl,
            runtimeMinutes = meta.RuntimeMinutes,
            ids            = meta.AdditionalIds,
        }, MetadataEnrichmentService.MetadataBlobOptions);

        item.MetadataJson = JsonSerializer.Serialize(existing);

        // Direct assignment as a fallback for items whose plugin is not yet configured
        // in the metadata assignment priority map — ensures the poster is visible even
        // before the user visits Settings → Metadata Assignment.
        // ResolveAsync (called after this) will override with the priority-map winner
        // if a higher-priority plugin also has a poster.
        if (!string.IsNullOrEmpty(meta.PosterUrl))
            item.PosterUrl = meta.PosterUrl;
    }

    private static async Task GraftExternalIdAsync(
        ChronicleDbContext db, int mediaItemId, string pluginId, string externalId, CancellationToken ct)
    {
        var source   = SourceFromPluginId(pluginId);
        var existing = await db.MediaExternalIds
            .FirstOrDefaultAsync(e => e.MediaItemId == mediaItemId && e.Source == source, ct);

        if (existing is null)
        {
            db.MediaExternalIds.Add(new MediaExternalId
                { MediaItemId = mediaItemId, Source = source, ExternalId = externalId });
            await db.SaveChangesAsync(ct);
        }
        else if (existing.ExternalId != externalId)
        {
            // Stale ID from a previous sync run — update to the current one.
            existing.ExternalId = externalId;
            await db.SaveChangesAsync(ct);
        }
        // else: already correct — no-op
    }
}
