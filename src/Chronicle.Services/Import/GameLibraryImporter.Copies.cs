using System.Text.Json;
using Chronicle.Core.Helpers;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Services.Matching;
using Chronicle.Services.ProviderRecords;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Chronicle.Services;

/// <summary>
/// A library with a hierarchy (docs/plans/2026-12-05-discogs-host-changes.md section 4): an entry that carries an
/// <see cref="ImportedLibraryEntry.OwnershipKey"/> is one copy (or one wish) of an item, such as an album beneath its artist. What is particular
/// to the copy lives only in its ownership row. The shared item gets its title, year, ids and place in the hierarchy, nothing else: its metadata
/// comes from enrichment. An id already on an item is never replaced, so a Fix Match or a merge survives the next import.
/// </summary>
public sealed partial class GameLibraryImporter
{
    private async Task<One> ImportCopyAsync(
        ChronicleDbContext db, string pluginId, string providerName, int userId, ImportedLibraryEntry entry, CancellationToken ct)
    {
        var source = entry.StoreSource;
        var sourceId = entry.OwnershipKey!;
        var now = DateTime.UtcNow;

        var own = await db.UserGameOwnerships.FirstOrDefaultAsync(o => o.UserId == userId && o.Source == source && o.SourceId == sourceId, ct);
        if (own is not null && own.MediaItemId is null) return new One(true, false, 0, false);        // the user's own deletion

        MediaItem? item = own?.MediaItemId is int existingId ? await db.MediaItems.FindAsync([existingId], ct) : null;
        if (own is not null && item is null) return new One(true, false, 0, false);

        var created = false;
        if (item is null)
        {
            // The album may already be known to another row of this user's (a second copy, or the wish) or be one the user deleted.
            var sibling = await db.UserGameOwnerships.AsNoTracking()
                .Where(o => o.UserId == userId && o.Source == source && o.ItemExternalId == entry.ExternalId).ToListAsync(ct);
            if (sibling.Any(o => o.MediaItemId is null)) return new One(true, false, 0, false);
            if (sibling.FirstOrDefault(o => o.MediaItemId is not null)?.MediaItemId is int siblingItem)
                item = await db.MediaItems.FindAsync([siblingItem], ct);
        }
        if (item is null)
        {
            var type = await db.MediaTypes.FirstOrDefaultAsync(t => t.Name == MediaItemMatcher.NormalizeMediaTypeName(entry.MediaType), ct)
                ?? throw new InvalidOperationException($"Media type '{entry.MediaType}' not found in database.");
            var parentId = await ResolveParentAsync(db, type, pluginId, entry, ct);
            item = await FindCopyItemAsync(db, type, pluginId, entry, parentId, ct);
            if (item is null)
            {
                item = await CreateCopyItemAsync(db, type, pluginId, entry, parentId, ct);
                created = true;
            }
        }
        await GraftOnlyAsync(db, item.Id, pluginId, entry.ExternalId, ct);

        var acquired = entry.AcquiredAt is { } aq && aq.UtcDateTime > DateTime.UnixEpoch ? aq.UtcDateTime : (DateTime?)null;
        var isNewRow = own is null;
        if (own is null)
        {
            own = new UserGameOwnership { UserId = userId, Source = source, SourceId = sourceId, FirstSeenAt = now };
            db.UserGameOwnerships.Add(own);
        }
        own.MediaItemId = item.Id;
        own.ItemExternalId = entry.ExternalId;
        own.Platform = string.IsNullOrWhiteSpace(entry.Platform) ? source : entry.Platform;
        own.PlaytimeMinutes = null;
        own.AcquiredAt = acquired ?? own.AcquiredAt;
        own.OwnedViaSubscription = false;
        own.IsWishlist = entry.IsWishlist;
        own.TagsJson = entry.Tags is { Count: > 0 } ? JsonSerializer.Serialize(entry.Tags) : null;
        own.RawJson = entry.RawJson;
        own.DetailsJson = entry.Details;
        own.NotReportedSince = null;
        own.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        await EndWishesAsync(db, userId, source, item.Id, own, isNewRow, now, ct);
        await RecordAliasesAsync(db, item, entry, pluginId, ct);

        var statusSet = false;
        if (!(own.IsWishlist && own.WishEndedAt is not null))
            statusSet = await ApplyStatusAsync(db, userId, item.Id, own, entry, null, now, ct);
        await ApplyRatingAsync(db, userId, item.Id, own, entry, now, ct);
        return new One(false, created, 0, statusSet);
    }

    /// <summary>A copy of an album ends the wish for it; the copy inherits the wish's status stamp so the status can still move.</summary>
    private static async Task EndWishesAsync(ChronicleDbContext db, int userId, string source, int itemId, UserGameOwnership own, bool isNewRow, DateTime now, CancellationToken ct)
    {
        var others = await db.UserGameOwnerships
            .Where(o => o.UserId == userId && o.Source == source && o.MediaItemId == itemId && o.Id != own.Id).ToListAsync(ct);
        if (!own.IsWishlist)
        {
            foreach (var wish in others.Where(o => o.IsWishlist && o.WishEndedAt is null))
            {
                wish.WishEndedAt = now;
                if (isNewRow && own.ImportStatusApplied is null) own.ImportStatusApplied = wish.ImportStatusApplied;
            }
        }
        else if (others.Any(o => !o.IsWishlist))
        {
            own.WishEndedAt ??= now;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The user's rating, from the platform: written when the user has none and none was ever imported, or the user's rating is
    /// still the one this importer wrote. A rating the user changed or cleared is left alone.</summary>
    private static async Task ApplyRatingAsync(ChronicleDbContext db, int userId, int itemId, UserGameOwnership own, ImportedLibraryEntry entry, DateTime now, CancellationToken ct)
    {
        if (entry.UserRating is not { } rating || entry.IsWishlist || rating is < 1 or > 10) return;
        var lib = await db.UserLibraries.FirstOrDefaultAsync(l => l.UserId == userId && l.MediaItemId == itemId, ct);
        if (lib is null) return;
        var mayWrite = (lib.UserRating is null && own.ImportedRating is null) || (lib.UserRating is not null && lib.UserRating == own.ImportedRating);
        if (!mayWrite) return;
        if (lib.UserRating != rating) { lib.UserRating = rating; lib.UserRatingUpdatedAt = now; lib.UpdatedAt = now; }
        own.ImportedRating = rating;
        await db.SaveChangesAsync(ct);
    }

    // ── where the item sits ──────────────────────────────────────────────────

    /// <summary>Finds or creates each ancestor the entry names, top first, and returns the one directly above the item (null at the top).</summary>
    private async Task<int?> ResolveParentAsync(ChronicleDbContext db, MediaType type, string pluginId, ImportedLibraryEntry entry, CancellationToken ct)
    {
        if (entry.Level <= 0 || entry.Lineage is not { Count: > 0 } lineage) return null;
        var source = PluginIdHelper.ToSource(pluginId);
        int? parentId = null;
        for (var level = 0; level < entry.Level && level < lineage.Count; level++)
        {
            var step = lineage[level];
            if (string.IsNullOrWhiteSpace(step.Name)) continue;
            var found = await FindAncestorAsync(db, type, source, step, level, parentId, ct);
            if (found is null)
            {
                found = new MediaItem
                {
                    Name = step.Name.Trim(), MediaTypeId = type.Id, MediaType = type, HierarchyLevel = level, ParentId = parentId,
                    NormalizedName = MediaItemNormalizer.NormalizeName(step.Name),
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
                db.MediaItems.Add(found);
                await db.SaveChangesAsync(ct);
                if (!string.IsNullOrWhiteSpace(step.ExternalId))
                    db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = found.Id, Source = source, ExternalId = step.ExternalId });
                await SeedEnrichmentAsync(db, found, type, new Dictionary<string, string>
                    { [source] = step.ExternalId ?? string.Empty }.Where(p => p.Value.Length > 0).ToDictionary(p => p.Key, p => p.Value), ct);
                await db.SaveChangesAsync(ct);
            }
            parentId = found.Id;
        }
        return parentId;
    }

    private static async Task<MediaItem?> FindAncestorAsync(ChronicleDbContext db, MediaType type, string source, ImportedLineage step, int level, int? parentId, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(step.ExternalId))
        {
            var byId = await db.MediaExternalIds.Where(e => e.Source == source && e.ExternalId == step.ExternalId)
                .Select(e => e.MediaItemId).ToListAsync(ct);
            foreach (var id in byId)
            {
                var m = await db.MediaItems.FirstOrDefaultAsync(x => x.Id == id && x.MediaTypeId == type.Id && x.HierarchyLevel == level, ct);
                if (m is not null) return m;
            }
        }
        var norm = MediaItemNormalizer.NormalizeName(step.Name);
        var candidates = await db.MediaItems.Where(m => m.MediaTypeId == type.Id && m.HierarchyLevel == level && m.ParentId == parentId && m.NormalizedName == norm)
            .OrderBy(m => m.Id).ToListAsync(ct);
        foreach (var c in candidates)
        {
            // One that holds a different id of this source is a different artist of the same name.
            var theirs = await db.MediaExternalIds.Where(e => e.MediaItemId == c.Id && e.Source == source).Select(e => e.ExternalId).ToListAsync(ct);
            if (theirs.Count == 0 || string.IsNullOrWhiteSpace(step.ExternalId) || theirs.Contains(step.ExternalId)) return c;
        }
        return null;
    }

    private async Task<MediaItem?> FindCopyItemAsync(ChronicleDbContext db, MediaType type, string pluginId, ImportedLibraryEntry entry, int? parentId, CancellationToken ct)
    {
        var source = PluginIdHelper.ToSource(pluginId);
        // 1. An item of this type and level that already holds the id, wherever it sits.
        var holders = await db.MediaExternalIds.Where(e => e.Source == source && e.ExternalId == entry.ExternalId).Select(e => e.MediaItemId).ToListAsync(ct);
        foreach (var id in holders)
        {
            var m = await db.MediaItems.FirstOrDefaultAsync(x => x.Id == id && x.MediaTypeId == type.Id && x.HierarchyLevel == entry.Level, ct);
            if (m is not null) return m;
        }
        // 2. A cross-reference the platform gives.
        foreach (var (src, extId) in entry.AdditionalIds)
        {
            var ids = await db.MediaExternalIds.Where(e => e.Source == src && e.ExternalId == extId).Select(e => e.MediaItemId).ToListAsync(ct);
            foreach (var id in ids)
            {
                var m = await db.MediaItems.FirstOrDefaultAsync(x => x.Id == id && x.MediaTypeId == type.Id && x.HierarchyLevel == entry.Level, ct);
                if (m is not null) return m;
            }
        }
        // 3. By name beneath the same parent, only when exactly one, and only one that holds no different id from this source.
        var norm = MediaItemNormalizer.NormalizeName(entry.Title);
        if (string.IsNullOrEmpty(norm)) return null;
        var candidates = await db.MediaItems.Where(m => m.MediaTypeId == type.Id && m.HierarchyLevel == entry.Level && m.ParentId == parentId
                && m.NormalizedName == norm && (entry.Year == null || m.Year == null || m.Year == entry.Year)).Take(5).ToListAsync(ct);
        var free = new List<MediaItem>();
        foreach (var c in candidates)
            if (!await db.MediaExternalIds.AnyAsync(e => e.MediaItemId == c.Id && e.Source == source && e.ExternalId != entry.ExternalId, ct)) free.Add(c);
        return free.Count == 1 ? free[0] : null;
    }

    private async Task<MediaItem> CreateCopyItemAsync(ChronicleDbContext db, MediaType type, string pluginId, ImportedLibraryEntry entry, int? parentId, CancellationToken ct)
    {
        var item = new MediaItem
        {
            Name = entry.Title, Year = entry.Year, MediaTypeId = type.Id, MediaType = type, HierarchyLevel = entry.Level, ParentId = parentId,
            NormalizedName = MediaItemNormalizer.NormalizeName(entry.Title), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync(ct);

        var source = PluginIdHelper.ToSource(pluginId);
        var allIds = new Dictionary<string, string>(entry.AdditionalIds) { [source] = entry.ExternalId };
        foreach (var (s, v) in allIds)
            if (!await db.MediaExternalIds.AnyAsync(e => e.Source == s && e.ExternalId == v, ct))   // never one id on two items
                db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = item.Id, Source = s, ExternalId = v });
        await SeedEnrichmentAsync(db, item, type, allIds, ct);
        await db.SaveChangesAsync(ct);
        return item;
    }

    private async Task SeedEnrichmentAsync(ChronicleDbContext db, MediaItem item, MediaType type, IReadOnlyDictionary<string, string> allIds, CancellationToken ct)
    {
        foreach (var (mpId, mp, _) in _registry.GetMetadataProviderEntries())
        {
            if (!mp.GetSupportedMediaTypes().Any(t => string.Equals(t.MediaTypeName, type.Name, StringComparison.OrdinalIgnoreCase))) continue;
            if (await db.MediaEnrichments.AnyAsync(e => e.MediaItemId == item.Id && e.PluginId == mpId, ct)) continue;
            allIds.TryGetValue(PluginIdHelper.ToSource(mpId), out var knownId);
            db.MediaEnrichments.Add(new MediaItemEnrichment { MediaItemId = item.Id, PluginId = mpId, Status = EnrichmentStatus.Pending, MaxRetries = 3, ExternalId = knownId });
        }
    }

    /// <summary>Writes the platform's id on the item only when the item has none from that source and no other item owns the id: it never replaces one.</summary>
    private static async Task GraftOnlyAsync(ChronicleDbContext db, int itemId, string pluginId, string externalId, CancellationToken ct)
    {
        var source = PluginIdHelper.ToSource(pluginId);
        if (await db.MediaExternalIds.AnyAsync(e => e.MediaItemId == itemId && e.Source == source, ct)) return;
        if (await db.MediaExternalIds.AnyAsync(e => e.Source == source && e.ExternalId == externalId, ct)) return;
        db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = itemId, Source = source, ExternalId = externalId });
        await db.SaveChangesAsync(ct);
    }

    // ── what the library no longer returns ───────────────────────────────────

    /// <summary>
    /// With a complete library, a copy or wish the platform no longer returns is marked (never deleted); one that returns loses the mark. An empty
    /// result while rows exist, or one missing more than a fifth of them, marks nothing and is reported; the same shortfall on the next run is accepted.
    /// </summary>
    private async Task<IReadOnlyList<string>> MarkNotReportedAsync(ChronicleDbContext db, string pluginId, int userId, IReadOnlyList<ImportedLibraryEntry> entries, CancellationToken ct)
    {
        var copies = entries.Where(e => e.OwnershipKey is not null).ToList();
        var sources = copies.Select(e => e.StoreSource).Distinct().ToList();
        if (sources.Count == 0 && entries.Count > 0) return [];
        var seen = copies.Select(e => (e.StoreSource, e.OwnershipKey!)).ToHashSet();
        var sourceFilter = sources.Count > 0 ? sources : [PluginIdHelper.ToSource(pluginId)];
        var rows = await db.UserGameOwnerships.Where(o => o.UserId == userId && sourceFilter.Contains(o.Source) && o.ItemExternalId != null).ToListAsync(ct);
        if (rows.Count == 0) return [];

        var missing = rows.Where(r => !seen.Contains((r.Source, r.SourceId))).ToList();
        var key = $"library_import.short.{pluginId}.{userId}";
        var marker = await db.AppSettings.FindAsync([key], ct);
        var suspect = copies.Count == 0 || missing.Count * 5 > rows.Count;
        if (suspect && marker?.Value != missing.Count.ToString())
        {
            if (marker is null) db.AppSettings.Add(new AppSetting { Key = key, Value = missing.Count.ToString() }); else marker.Value = missing.Count.ToString();
            await db.SaveChangesAsync(ct);
            _log.LogWarning("{PluginId}: the library came back with {Missing} of {Rows} known copies missing; nothing was marked. The same result next time is accepted.", pluginId, missing.Count, rows.Count);
            return [$"The library returned {copies.Count} entries but {missing.Count} of the {rows.Count} known copies were missing; nothing was marked. If the same happens next time it will be accepted."];
        }
        if (marker is not null) db.AppSettings.Remove(marker);

        var now = DateTime.UtcNow;
        foreach (var row in missing) row.NotReportedSince ??= now;
        await db.SaveChangesAsync(ct);
        return [];
    }

    // ── the account, kept for the bound user only ────────────────────────────

    /// <summary>Stores each section of the account as a gzip record for this user, a new row only when a section changed.</summary>
    public static async Task StoreAccountSectionsAsync(ChronicleDbContext db, string pluginId, int userId, ImportedAccountInfo info, CancellationToken ct)
    {
        var sections = info.Sections is { Count: > 0 } s ? s.ToList() : [new ImportedAccountSection("account", info.RawJson)];
        foreach (var section in sections)
        {
            var hash = ProviderRecordStore.HashOf(section.RawJson);
            var latest = await db.PluginAccountRecords.AsNoTracking()
                .Where(r => r.PluginId == pluginId && r.UserId == userId && r.Section == section.Name)
                .OrderByDescending(r => r.FetchedAt).ThenByDescending(r => r.Id).FirstOrDefaultAsync(ct);
            if (latest?.ContentHash == hash) continue;
            db.PluginAccountRecords.Add(new PluginAccountRecord
            {
                PluginId = pluginId, UserId = userId, Section = section.Name, ContentHash = hash,
                Content = ProviderRecordStore.Compress(section.RawJson), FetchedAt = DateTime.UtcNow,
            });
        }
        // Nothing of an account-bound plugin's account sits in the shared settings table.
        var legacy = await db.AppSettings.FindAsync([$"account_info.{pluginId}"], ct);
        if (legacy is not null) db.AppSettings.Remove(legacy);
        await db.SaveChangesAsync(ct);
    }
}
