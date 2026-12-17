using System.Text.Json;
using System.Text.Json.Nodes;
using Chronicle.Core.Helpers;
using Chronicle.Core.Models;
using Chronicle.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Chronicle.Services;

public class MetadataResolutionService(
    AssignmentConfigCache configCache,
    FieldAliasCache fieldAliasCache,
    IServiceScopeFactory scopeFactory,
    ILogger<MetadataResolutionService> logger) : IMetadataResolutionService
{
    private const int BatchSize = 100;

    // Maps assignment config snake_case field names → the canonical camelCase key used in
    // metadata_json plugin blobs and to store the resolved value. This defines the SET of
    // canonical fields (a schema decision — adding a new one still needs a code change), not
    // which alias key names count as a match for it — that part is admin-configurable via
    // FieldAliasCache (metadata_field_aliases.config), merged in at resolve time below, so
    // e.g. "label" can also match "recordLabel" or "publisher" without editing this file.
    internal static readonly Dictionary<string, string[]> FieldMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["title"]           = ["title"],
            ["overview"]        = ["overview"],
            ["year"]            = ["year"],
            ["poster_url"]      = ["posterUrl"],
            ["backdrop_url"]    = ["backdropUrl"],
            ["runtime_minutes"] = ["runtimeMinutes"],
            ["rating"]          = ["rating"],
            ["genres"]          = ["genres"],
            ["cast"]            = ["cast"],
            ["crew"]            = ["crew"],
            ["tags"]            = ["tags"],
            // Artwork fields — populated by supplementary providers such as Fanart.tv
            ["logo_url"]        = ["logoUrl"],
            ["banner_url"]      = ["bannerUrl"],
            ["thumb_url"]       = ["thumbUrl"],
            ["clearart_url"]    = ["clearartUrl"],
            ["disc_url"]        = ["discUrl"],
            ["character_art_url"] = ["characterArtUrl"],
            // Collection grouping — any plugin that writes belongsToCollection in its blob
            // may be configured here to control which plugin's collection data takes precedence.
            ["collection"]      = ["belongsToCollection"],
            // Music-relevant fields.
            ["composer"]        = ["composer"],
            ["label"]           = ["label"],
            ["bpm"]             = ["bpm"],
            ["mood"]            = ["mood"],
            ["language"]        = ["language"],
            ["isrc"]            = ["isrc"],
            // "people"-type fields (docs/plans/2026-08-28-people-section-design.md Section 1.3).
            ["birth_date"]      = ["birthDate"],
            ["death_date"]      = ["deathDate"],
        };

    /// <summary>
    /// A top-level container (an author, an artist, a show) is named after its folder when the scanner creates it, and the next
    /// scan finds it again by that name. When a provider's title then renames it ("Iain M. Banks" -> "Iain Banks"), the folder no
    /// longer matches anything and the scan creates the author a second time, every night, however often the two are merged.
    /// So the name it had is kept as an alias, which the scanner consults when no item carries the folder's name.
    /// </summary>
    private static string WithoutYearSuffix(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name, @"\s*[\(\[]\d{4}[\)\]]\s*$", "");

    private static async Task KeepFormerNameAsync(MediaItem item, string newName, ChronicleDbContext db, CancellationToken ct)
    {
        var former = item.Name?.Trim();
        if (item.Id == 0 || item.HierarchyLevel != 0 || string.IsNullOrEmpty(former) ||
            !MergeService.NamesRequireAka(WithoutYearSuffix(newName), WithoutYearSuffix(former)))   // a year suffix or different casing is the same name
            return;
        var levels = item.MediaType?.HierarchyLevels
            ?? await db.MediaTypes.Where(t => t.Id == item.MediaTypeId).Select(t => (int?)t.HierarchyLevels).FirstOrDefaultAsync(ct) ?? 1;
        if (levels < 2) return;   // a flat item (a film) is not found again by a folder name

        var lower = former.ToLowerInvariant();
        var known = await db.MediaItemAliases.AnyAsync(a => a.MediaItemId == item.Id && a.Alias.ToLower() == lower, ct);
        if (!known)
            db.MediaItemAliases.Add(new MediaItemAlias
            {
                MediaItemId = item.Id, Alias = former, Source = "rename", CreatedAt = DateTime.UtcNow,
            });
    }

    public IReadOnlyCollection<string> GetCanonicalFields() => FieldMap.Keys;

    public async Task ResolveAsync(MediaItem item, ChronicleDbContext db, CancellationToken ct = default)
    {
        var mediaTypeName = (item.MediaType?.Name ?? string.Empty).ToLowerInvariant();

        // A collection (a movie collection, a game series) has its own order, per type: TMDB does not decide how IGDB's data is ranked, nor
        // IGDB TMDB's. Its fields follow the type's order until the collection card has set them (see CollectionAssignment).
        var priorityMap  = await CollectionAssignment.IsCollectionAsync(db, item, ct)
            ? await configCache.GetForCollectionAsync(mediaTypeName, ct)
            : await configCache.GetForTypeAsync(mediaTypeName, item.HierarchyLevel, ct);
        var extraAliases = await fieldAliasCache.GetAllAsync(ct);

        var blobs = ParsePluginBlobs(item.MetadataJson);
        blobs.Remove("_resolved"); // remove stale before recomputing
        // _overrides is a separate reserved top-level key (sibling to _resolved) and is
        // deliberately left untouched here — it round-trips through the blobs dict below.
        var overrides = blobs.TryGetValue("_overrides", out var ovEl) && ovEl.ValueKind == JsonValueKind.Object
            ? ovEl : default;

        var resolved = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        foreach (var (assignmentField, baseKeys) in FieldMap)
        {
            var canonicalKey = baseKeys[0];

            // A manually-pinned value always wins — skip the priority/fallback walk entirely.
            if (overrides.ValueKind == JsonValueKind.Object &&
                overrides.TryGetProperty(assignmentField, out var overrideEntry) &&
                overrideEntry.ValueKind == JsonValueKind.Object &&
                overrideEntry.TryGetProperty("url", out var overrideUrl) &&
                HasValue(overrideUrl))
            {
                resolved[canonicalKey] = overrideUrl;
                continue;
            }

            // "people"-type items resolve poster_url from the accumulated person_headshots
            // table instead of the normal per-plugin-blob priority walk -- headshots are
            // genuinely cross-plugin-source and accumulating (Section 1.5), not siloed per
            // plugin the way every other field/type is. An explicit pin (checked above) still
            // always wins.
            if (assignmentField == "poster_url" && MediaTypeRegistry.IsPersonType(mediaTypeName))
            {
                // Always records a decision (a real URL, or an explicit JSON null) rather than
                // simply omitting the key when there's no headshot -- confirmed live (2026-09-11)
                // that omitting it left a person's OLD, since-invalidated PosterUrl stuck forever:
                // the promotion step below only ever OVERWRITES when a value is found, it never
                // clears one, so a person whose only headshot got removed (e.g. a wrongly
                // name-matched Wikipedia photo shared with a different real person of the same
                // name) kept showing that same wrong photo no matter how many times resolution
                // re-ran afterward.
                var headshotUrl = await GetLatestHeadshotUrlAsync(db, item.Id, item.PosterUrl, ct);
                resolved[canonicalKey] = headshotUrl is not null
                    ? JsonSerializer.SerializeToElement(headshotUrl)
                    : JsonSerializer.SerializeToElement((string?)null);
                continue;
            }

            string[] jsonKeys = extraAliases.TryGetValue(assignmentField, out var extras) && extras.Count > 0
                ? [.. baseKeys, .. extras]
                : baseKeys;
            if (priorityMap.TryGetValue(assignmentField, out var plugins) && plugins.Count > 0)
            {
                // Use the configured priority order for this field.
                var found = false;
                foreach (var pluginId in plugins)
                {
                    if (!blobs.TryGetValue(pluginId, out var blob)) continue;
                    if (blob.ValueKind != JsonValueKind.Object) continue;
                    if (!TryGetBlobPropertyAny(blob, jsonKeys, out var val)) continue;
                    if (!IsUsable(canonicalKey, val)) continue;
                    resolved[canonicalKey] = val;
                    found = true;
                    break;
                }

                // Nothing on the list had a value: fall back to a plugin that is NOT on it. A saved list only holds
                // the plugins that were installed when it was saved (installing a plugin never adds it), so without
                // this a newly installed plugin's data was stored and never shown, and an item could have no poster
                // while one sat in a plugin's own data. The saved order still wins whenever it has a value.
                if (!found)
                {
                    foreach (var (pluginId, blob) in blobs)
                    {
                        if (pluginId.StartsWith('_') || plugins.Contains(pluginId, StringComparer.OrdinalIgnoreCase)) continue;
                        if (blob.ValueKind != JsonValueKind.Object) continue;
                        if (!TryGetBlobPropertyAny(blob, jsonKeys, out var val)) continue;
                        if (!IsUsable(canonicalKey, val)) continue;
                        resolved[canonicalKey] = val;
                        break;
                    }
                }
            }
            else
            {
                // Field not explicitly configured — fall back to first blob that has a value.
                foreach (var blob in blobs.Values)
                {
                    if (blob.ValueKind != JsonValueKind.Object) continue;
                    if (!TryGetBlobPropertyAny(blob, jsonKeys, out var val)) continue;
                    if (!IsUsable(canonicalKey, val)) continue;
                    resolved[canonicalKey] = val;
                    break;
                }
            }
        }

        // A death date earlier than a birth date is a logically impossible fact for one real
        // person -- confirmed live (2026-09-14): each field resolves independently by its own
        // per-provider priority, so birthDate can come from one provider (e.g. TMDB, correctly
        // matched) while deathDate comes from a DIFFERENT provider whose own search matched an
        // entirely different, same-named person (e.g. Wikipedia matching a decades-earlier
        // historical figure sharing a modern actor's exact name), with nothing checking that the
        // two facts describe the same individual. See WikipediaScoring's own life-years
        // corroboration signal for the actual root-cause prevention on the search side -- this
        // is the last-resort guard against whatever future source makes the same mistake:
        // dropping the death date is far safer than publishing an impossible record.
        var droppedInconsistentDeathDate = false;
        if (resolved.TryGetValue("birthDate", out var birthCheck) && HasValue(birthCheck) &&
            DateTime.TryParse(AsText(birthCheck), out var birthCheckVal) &&
            resolved.TryGetValue("deathDate", out var deathCheck) && HasValue(deathCheck) &&
            DateTime.TryParse(AsText(deathCheck), out var deathCheckVal) &&
            deathCheckVal < birthCheckVal)
        {
            logger.LogWarning(
                "MediaItem {Id} ({Name}): resolved deathDate {Death:yyyy-MM-dd} predates birthDate " +
                "{Birth:yyyy-MM-dd} -- dropping the death date as almost certainly a cross-provider " +
                "identity mismatch", item.Id, item.Name, deathCheckVal, birthCheckVal);
            resolved.Remove("deathDate");
            droppedInconsistentDeathDate = true;
        }

        blobs["_resolved"] = JsonSerializer.SerializeToElement(resolved);
        item.MetadataJson  = JsonSerializer.Serialize(blobs);

        // Promote first-class columns
        if (resolved.TryGetValue("posterUrl", out var poster) && HasValue(poster))
            item.PosterUrl = poster.GetString();
        else if (MediaTypeRegistry.IsPersonType(mediaTypeName) && resolved.ContainsKey("posterUrl"))
            // The people-specific branch above always records a decision (see its own doc) --
            // a present-but-valueless "posterUrl" here specifically means "no headshot exists
            // right now", so the stale old value must be cleared, not left in place. Scoped to
            // "people" only: no other media type's poster_url resolution makes this same
            // explicit-absence guarantee, so leaving their existing "just don't overwrite"
            // behavior alone avoids changing anything for movies/shows without the same
            // verification this got.
            item.PosterUrl = null;
        if (resolved.TryGetValue("overview", out var ov) && HasValue(ov) && AsText(ov) is { } overviewText)
            item.Overview = overviewText;
        if (resolved.TryGetValue("runtimeMinutes", out var rt) && AsWholeNumber(rt) is { } runtime)
            item.RuntimeMinutes = runtime;
        if (resolved.TryGetValue("birthDate", out var bd) && HasValue(bd) && DateTime.TryParse(AsText(bd), out var bdVal) && ReleaseYear.IsPlausibleBirthDate(bdVal))
            item.BirthDate = bdVal;
        if (resolved.TryGetValue("deathDate", out var dd) && HasValue(dd) && DateTime.TryParse(AsText(dd), out var ddVal) && ReleaseYear.IsPlausibleDeathDate(ddVal))
            item.DeathDate = ddVal;
        else if (droppedInconsistentDeathDate)
            // Same "must actually clear, not just skip" reasoning as posterUrl's own
            // people-branch above -- otherwise a DeathDate promoted by an earlier resolve pass
            // (before this consistency check existed, or from a since-corrected bad match)
            // stays stuck on the item column forever, even though _resolved above no longer
            // carries it.
            item.DeathDate = null;

        // title and year are promoted at level 0 (unchanged), PLUS two specific additional
        // cases confirmed live (2026-09-11) to be real, individually-titled items that the
        // original "level 0 only" rule wrongly starved of ever having a stale/wrong Name
        // corrected: a TV/anime episode (level 2 -- e.g. a real episode stuck showing
        // "Valles Marineris" from its original import despite _resolved already having the
        // corrected "Orders of Magnitude"), and a movie belonging to a collection (level 1 for
        // a movie-like type -- e.g. "Die Hard: With a Vengeance" never updated to the resolved
        // "Die Hard with a Vengeance" -- a collection member is still a real, individually-
        // titled movie, not a container/grouping row).
        // Deliberately NOT a blanket "promote above level 0 too" for every type -- audiobooks
        // (and any other multi-level type not covered by these two vocabularies) keep their
        // existing, intentional level-0-only behavior; see
        // ResolveAsync_TitleAndYearNotPromotedAboveLevelZero for a level-1 type this must NOT
        // affect.
        var isEpisode          = MediaTypeRegistry.IsShowLike(mediaTypeName)  && item.HierarchyLevel == 2;
        var isCollectionMember = MediaTypeRegistry.CanGroupIntoCollections(mediaTypeName) && item.HierarchyLevel == 1;
        if (item.HierarchyLevel == 0 || isEpisode || isCollectionMember)
        {
            if (resolved.TryGetValue("title", out var title) && AsText(title) is { } newName && !string.IsNullOrWhiteSpace(newName))
            {
                await KeepFormerNameAsync(item, newName, db, ct);
                item.Name = newName;
            }
            if (resolved.TryGetValue("year", out var yr) && yr.ValueKind == JsonValueKind.Number && ReleaseYear.IsPlausible(yr.GetInt32()))
                item.Year = yr.GetInt32();
        }

        logger.LogDebug("Resolved {Count} fields for item {Id} ({Name})", resolved.Count, item.Id, item.Name);
    }

    public async Task ResolveAllForMediaTypeAsync(string mediaTypeName, CancellationToken ct = default)
    {
        logger.LogInformation("Starting bulk _resolved recompute for media type '{Type}'", mediaTypeName);
        int lastId = 0, totalDone = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();

            var batch = await db.MediaItems
                .Include(m => m.MediaType)
                .Where(m => m.MediaType!.Name == mediaTypeName && m.Id > lastId)
                .OrderBy(m => m.Id)
                .Take(BatchSize)
                .ToListAsync(ct);

            if (batch.Count == 0) break;

            foreach (var item in batch)
            {
                try { await ResolveAsync(item, db, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { logger.LogWarning(ex, "Bulk resolve failed for item {Id}", item.Id); }
            }

            await db.SaveChangesAsync(ct);
            lastId     = batch[^1].Id;
            totalDone += batch.Count;
            logger.LogDebug("Bulk resolve: {Done} items processed for '{Type}'", totalDone, mediaTypeName);
        }

        logger.LogInformation("Bulk _resolved recompute complete: {Total} items for '{Type}'", totalDone, mediaTypeName);
    }

    /// <summary>Most-recently-discovered headshot for a person (see PersonHeadshot's own doc for
    /// why "most recent" means discovery order, not the photo's real-world date). Null if none
    /// have been recorded yet -- resolution falls through with no poster_url for this field.</summary>
    private static async Task<string?> GetLatestHeadshotUrlAsync(
        ChronicleDbContext db, int personMediaItemId, string? currentPosterUrl, CancellationToken ct)
    {
        var urls = await db.PersonHeadshots
            .Where(h => h.PersonMediaItemId == personMediaItemId && !h.IsHidden)
            .OrderByDescending(h => h.FirstSeenAt)
            .Select(h => h.Url)
            .ToListAsync(ct);
        // Wikipedia's page image for a person is sometimes their signature or a flag (an SVG), which Kodi cannot
        // draw and which is no picture of them: the newest headshot that is a real image wins. The SVGs stay
        // stored, just never chosen.
        var usable = urls.Where(u => !IsVectorImageUrl(u)).ToList();

        // "Newest wins" applies only when the photos are first added. Once the person has a photo that is still one
        // of their visible headshots, it stays: a photo discovered later must not replace it. (A photo the user
        // picked is a pin and is handled before this is reached; this keeps the unpinned choice stable too.)
        var currentKey = HeadshotImageKey.Of(currentPosterUrl);
        if (currentKey.Length > 0)
        {
            var kept = usable.FirstOrDefault(u => string.Equals(u, currentPosterUrl, StringComparison.Ordinal))
                       ?? usable.FirstOrDefault(u => HeadshotImageKey.Of(u) == currentKey);
            if (kept is not null) return kept;
        }
        return usable.FirstOrDefault();
    }

    public async Task SetOverrideAsync(MediaItem item, ChronicleDbContext db, string field, string url,
        string? sourcePluginId, string? sourceType, int? userId, CancellationToken ct = default)
    {
        if (!FieldMap.ContainsKey(field))
            throw new ArgumentException($"'{field}' is not a valid canonical field.", nameof(field));

        var root = ParseRootObject(item.MetadataJson);
        var overridesObj = GetOrCreateOverridesObject(root);
        overridesObj[field] = new JsonObject
        {
            ["url"]            = url,
            ["sourcePluginId"] = sourcePluginId,
            ["sourceType"]     = sourceType,
            ["pinnedAt"]       = DateTime.UtcNow.ToString("O"),
            ["pinnedByUserId"] = userId,
        };
        item.MetadataJson = root.ToJsonString();
        await ResolveAsync(item, db, ct);
    }

    public async Task ClearOverrideAsync(MediaItem item, ChronicleDbContext db, string field, CancellationToken ct = default)
    {
        var root = ParseRootObject(item.MetadataJson);
        if (root["_overrides"] is JsonObject overridesObj)
            overridesObj.Remove(field);
        item.MetadataJson = root.ToJsonString();
        if (field == "poster_url") RestartAutomaticPersonPhoto(item);
        await ResolveAsync(item, db, ct);
    }

    public async Task ClearItemOverridesAsync(MediaItem item, ChronicleDbContext db, CancellationToken ct = default)
    {
        var root = ParseRootObject(item.MetadataJson);
        root.Remove("_overrides");
        item.MetadataJson = root.ToJsonString();
        RestartAutomaticPersonPhoto(item);
        await ResolveAsync(item, db, ct);
    }

    /// <summary>
    /// A person's automatic photo is sticky (see GetLatestHeadshotUrlAsync), and a pinned photo is also the person's
    /// current PosterUrl, so un-pinning would otherwise leave that same photo in place as the sticky one. Clearing the
    /// current photo lets resolution start over and pick the newest visible headshot, which is what "reset" means.
    /// </summary>
    private static void RestartAutomaticPersonPhoto(MediaItem item)
    {
        if (item.MediaType?.IsPersonType == true) item.PosterUrl = null;
    }

    public Task<int> ClearOverridesForMediaTypeAsync(string mediaTypeName, Action<int, int>? onBatch = null, CancellationToken ct = default) =>
        ClearOverridesBatchedAsync(mediaTypeName, onBatch, ct);

    public Task<int> ClearAllOverridesLibraryWideAsync(Action<int, int>? onBatch = null, CancellationToken ct = default) =>
        ClearOverridesBatchedAsync(null, onBatch, ct);

    public async Task<int> ClearOverridesForSubtreeAsync(
        int rootId, Action<int, int>? onBatch = null, CancellationToken ct = default)
    {
        // Resolve the subtree first (root + every descendant), then reuse the same batched
        // clear as the other scopes. Collections are the motivating case — "reset the artwork
        // for this collection and everything in it" — but the walk is generic, so it works the
        // same for a TV show's seasons/episodes or an artist's albums/tracks.
        var ids = await CollectSubtreeIdsAsync(rootId, ct);
        logger.LogInformation("Starting bulk override clear (subtree of {RootId}, {Count} item(s))", rootId, ids.Count);
        return await ClearOverridesBatchedAsync(null, onBatch, ct, ids);
    }

    /// Breadth-first walk down ParentId, depth-capped like DescendantHelper's. Returns the root
    /// itself plus every descendant, so a collection container's own pinned art is reset too.
    private async Task<HashSet<int>> CollectSubtreeIdsAsync(int rootId, CancellationToken ct)
    {
        var all = new HashSet<int> { rootId };
        var frontier = new List<int> { rootId };

        for (var depth = 0; depth < 10 && frontier.Count > 0; depth++)
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();

            var children = await db.MediaItems
                .Where(m => m.ParentId != null && frontier.Contains(m.ParentId.Value))
                .Select(m => m.Id)
                .ToListAsync(ct);

            frontier = children.Where(all.Add).ToList();
        }

        return all;
    }

    /// Shared batched worker for both the media-type-scoped and library-wide bulk override
    /// clears — mirrors ResolveAllForMediaTypeAsync's own batch-of-100/own-DI-scope-per-batch
    /// pattern above. onBatch(processedSoFar, clearedSoFar) fires once per committed batch.
    private async Task<int> ClearOverridesBatchedAsync(
        string? mediaTypeNameFilter, Action<int, int>? onBatch, CancellationToken ct,
        IReadOnlyCollection<int>? restrictToIds = null)
    {
        var scopeLabel = restrictToIds is not null
            ? $"{restrictToIds.Count} selected item(s)"
            : mediaTypeNameFilter is null ? "library-wide" : $"media type '{mediaTypeNameFilter}'";
        logger.LogInformation("Starting bulk override clear ({Scope})", scopeLabel);
        int lastId = 0, totalProcessed = 0, totalCleared = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();

            var query = db.MediaItems.Include(m => m.MediaType).Where(m => m.Id > lastId);
            if (mediaTypeNameFilter is not null)
                query = query.Where(m => m.MediaType!.Name == mediaTypeNameFilter);
            if (restrictToIds is not null)
                query = query.Where(m => restrictToIds.Contains(m.Id));

            var batch = await query.OrderBy(m => m.Id).Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0) break;

            foreach (var item in batch)
            {
                try
                {
                    var root = ParseRootObject(item.MetadataJson);
                    if (root["_overrides"] is JsonObject ov && ov.Count > 0)
                    {
                        totalCleared++;
                        root.Remove("_overrides");
                        item.MetadataJson = root.ToJsonString();
                        RestartAutomaticPersonPhoto(item);
                        await ResolveAsync(item, db, ct);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { logger.LogWarning(ex, "Bulk override clear failed for item {Id}", item.Id); }
            }

            await db.SaveChangesAsync(ct);
            lastId          = batch[^1].Id;
            totalProcessed += batch.Count;
            onBatch?.Invoke(totalProcessed, totalCleared);
            logger.LogDebug("Bulk override clear ({Scope}): {Processed} processed, {Cleared} cleared", scopeLabel, totalProcessed, totalCleared);
        }

        logger.LogInformation("Bulk override clear complete ({Scope}): {Processed} processed, {Cleared} cleared", scopeLabel, totalProcessed, totalCleared);
        return totalCleared;
    }

    private static JsonObject ParseRootObject(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return new JsonObject();
        try { return JsonNode.Parse(metadataJson) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    private static JsonObject GetOrCreateOverridesObject(JsonObject root)
    {
        if (root["_overrides"] is JsonObject existing) return existing;
        var obj = new JsonObject();
        root["_overrides"] = obj;
        return obj;
    }

    /// Parses metadata_json into a mutable dictionary keyed by plugin ID.
    internal static Dictionary<string, JsonElement> ParsePluginBlobs(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return [];
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(metadataJson) ?? [];
        }
        catch (JsonException) { return []; }
    }

    /// A value a plugin offered for a field, fit to be the resolved one: non-empty and, for a year or a date, not obviously
    /// wrong (a typo such as year 20222, a birth date in the future). An unusable value is skipped exactly like an empty
    /// one, so the next plugin in the field's precedence supplies it.
    internal static bool IsUsable(string canonicalKey, JsonElement el)
    {
        if (!HasValue(el)) return false;
        switch (canonicalKey)
        {
            case "year":
                return el.ValueKind != JsonValueKind.Number || (el.TryGetInt32(out var y) && ReleaseYear.IsPlausible(y));
            case "birthDate":
                return el.ValueKind != JsonValueKind.String || !DateTime.TryParse(el.GetString(), out var b) || ReleaseYear.IsPlausibleBirthDate(b);
            case "deathDate":
                return el.ValueKind != JsonValueKind.String || !DateTime.TryParse(el.GetString(), out var d) || ReleaseYear.IsPlausibleDeathDate(d);
            case "posterUrl":
            case "backdropUrl":
            case "logoUrl":
            case "bannerUrl":
            case "thumbUrl":
            case "clearartUrl":
            case "discUrl":
            case "characterArtUrl":
                // A vector image (Wikipedia's The_Voice_logo.svg won the poster slot over TVmaze's and Simkl's real
                // posters, 2026-10-31) cannot be drawn by Kodi, so the show had no poster there. Not a plugin rule and
                // not a poster-only rule: an SVG is skipped in every artwork slot, for every media type, wherever it
                // comes from, and the walk moves to the next provider. The value stays in the provider's own blob.
                return el.ValueKind != JsonValueKind.String || !IsVectorImageUrl(el.GetString());
            default:
                return true;
        }
    }

    /// True for a URL whose path ends in .svg (the query string, e.g. Wikimedia's ?utm_source=..., is ignored).
    internal static bool IsVectorImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var end = url.IndexOfAny(['?', '#']);
        var path = end >= 0 ? url[..end] : url;
        return path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A value as text: a string as it is, a number as written. Null for anything else. A provider may send a date or a title as a bare number (a year), and GetString() would throw on it.</summary>
    /// <summary>A number as a whole number: an integer as it is, a fraction (a runtime of 92.5 minutes) rounded. Null for anything else,
    /// including a number too large for an int. GetInt32() throws on all of those.</summary>
    internal static int? AsWholeNumber(JsonElement el) =>
        el.ValueKind != JsonValueKind.Number ? null
        : el.TryGetInt32(out var i) ? i
        : el.TryGetDouble(out var d) && d >= int.MinValue && d <= int.MaxValue ? (int)Math.Round(d, MidpointRounding.AwayFromZero)
        : null;

    internal static string? AsText(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.GetRawText(),
        _                    => null,
    };

    /// Returns true when a JsonElement has a meaningful (non-empty) value.
    internal static bool HasValue(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null      => false,
        JsonValueKind.Undefined => false,
        JsonValueKind.String    => !string.IsNullOrWhiteSpace(el.GetString()),
        JsonValueKind.Array     => el.GetArrayLength() > 0,
        _                       => true,
    };

    /// Looks up a property in a plugin blob, falling back to the nested extendedData object.
    /// Some plugins (e.g. TMDB) store extra fields like belongsToCollection under extendedData
    /// rather than at the top level of their blob.
    internal static bool TryGetBlobProperty(JsonElement blob, string key, out JsonElement value)
    {
        if (blob.TryGetProperty(key, out value)) return true;
        if (blob.TryGetProperty("extendedData", out var ext) &&
            ext.ValueKind == JsonValueKind.Object &&
            ext.TryGetProperty(key, out value)) return true;
        value = default;
        return false;
    }

    /// Tries each alias in turn against a single blob, returning the first one present
    /// (via TryGetBlobProperty, including its extendedData fallback). Lets differently-named
    /// fields from different sources (e.g. "label" vs. "recordLabel") resolve to one canonical value.
    internal static bool TryGetBlobPropertyAny(JsonElement blob, IReadOnlyList<string> keys, out JsonElement value)
    {
        foreach (var key in keys)
        {
            if (TryGetBlobProperty(blob, key, out value)) return true;
        }
        value = default;
        return false;
    }
}
