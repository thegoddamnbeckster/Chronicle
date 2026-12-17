using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Chronicle.Core.Exceptions;
using Chronicle.Core.Helpers;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Services.Plugins;
using Microsoft.EntityFrameworkCore;

namespace Chronicle.Services
{
    public class MediaService : IMediaService
    {
        // Strips leading "The ", "A ", "An " (case-insensitive) for sort-name generation.
        private static readonly Regex _articlePrefixRe =
            new(@"^(?:The|A|An)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly ChronicleDbContext _context;
        private readonly IPluginRegistry    _pluginRegistry;

        public MediaService(ChronicleDbContext context, IPluginRegistry pluginRegistry)
        {
            _context        = context;
            _pluginRegistry = pluginRegistry;
        }

        public async Task<MediaItem> CreateAsync(CreateMediaRequest request, CancellationToken ct = default)
        {
            var item = new MediaItem
            {
                MediaTypeId    = request.MediaTypeId,
                ParentId       = request.ParentId,
                Name           = request.Name,
                SortName       = _articlePrefixRe.Replace(request.Name, string.Empty),
                NormalizedName = MediaItemNormalizer.NormalizeName(request.Name),
                Year           = request.Year,
                Overview       = request.Overview,
                PosterUrl      = request.PosterUrl,
                RuntimeMinutes = request.RuntimeMinutes,
                HierarchyLevel = request.HierarchyLevel,
                Number         = request.Number,
                CreatedAt      = DateTime.UtcNow,
                UpdatedAt      = DateTime.UtcNow
            };

            _context.MediaItems.Add(item);
            await _context.SaveChangesAsync(ct);

            // Tag intentionally-created collections with a "collection:" marker external ID
            // immediately, regardless of children count or whatever TMDB link (if any) gets
            // attached afterward -- a brand-new collection has zero children just like a
            // standalone item, and a TMDB lookup can resolve to a plain movie ID rather than a
            // real TMDB collection ID (some box sets aren't modelled as a formal TMDB
            // collection). Source "chronicle" (not "tmdb"/etc.) keeps this distinct from a real
            // provider match; the UI only checks that the ExternalId value starts with
            // "collection:", not the source.
            if (request.IsCollection)
            {
                _context.MediaExternalIds.Add(new MediaExternalId
                {
                    MediaItemId = item.Id,
                    Source      = "chronicle",
                    ExternalId  = $"collection:{item.Id}"
                });
                await _context.SaveChangesAsync(ct);
            }

            await _context.Entry(item).Reference(i => i.MediaType).LoadAsync(ct);
            await _context.Entry(item).Collection(i => i.ExternalIds).LoadAsync(ct);

            return item;
        }

        public async Task<MediaItem?> GetByIdAsync(int id, CancellationToken ct = default)
        {
            return await _context.MediaItems
                .Include(m => m.MediaType)
                .Include(m => m.ExternalIds)
                .Include(m => m.Aliases)
                .Include(m => m.MergesAsWinner)
                .FirstOrDefaultAsync(m => m.Id == id, ct);
        }

        /// <summary>Lower-cases a search term the way the database's own lower() will: every letter on PostgreSQL, only A-Z on SQLite.</summary>
        internal static string FoldCase(string term, bool unicode) =>
            unicode ? term.ToLowerInvariant() : string.Create(term.Length, term, (span, t) =>
            {
                for (var i = 0; i < t.Length; i++) span[i] = t[i] is >= 'A' and <= 'Z' ? (char)(t[i] + 32) : t[i];
            });

        public async Task<IEnumerable<MediaItem>> SearchAsync(string query, int? mediaTypeId = null, int page = 1, int perPage = 20, bool allLevels = false, CancellationToken ct = default)
        {
            // Filtered and ordered on the bare table, then only the page's rows are loaded in full (type and ids included). The sort
            // used to carry every matching row's whole record: a common word such as "the" matched 6,500 items of ~5 KB each.
            var q = _context.MediaItems.AsQueryable();

            if (!allLevels)
                q = q.Where(m => m.HierarchyLevel == 0);

            if (mediaTypeId.HasValue)
                q = q.Where(m => m.MediaTypeId == mediaTypeId.Value);

            if (page < 1) page = 1;

            if (string.IsNullOrWhiteSpace(query))
                return await LoadInOrderAsync(await q
                    .OrderBy(m => m.Name).ThenBy(m => m.Id)
                    .Skip((page - 1) * perPage)
                    .Take(perPage)
                    .Select(m => m.Id)
                    .ToListAsync(ct), ct);

            // Best matches first. Results are capped at a page, so the order decides what's
            // found at all: root-caused live (2026-10-02), "invincible" matched 215 items and
            // the TV show and the film titled exactly that never made the 20 shown, because
            // results came back in insertion order behind dozens of tracks and comic issues
            // (the old OrderBy(SortName) did nothing: SortName is never set).
            //   0  the whole title (or an alias) is the query, ignoring case
            //   1  the title starts with the query
            //   2  the query starts a word in the title
            //   3  anywhere else in the title or an alias
            // then top-level items before seasons/albums before episodes/tracks, then A-Z.
            // LIKE folds ASCII case only (SQLite), so the exact tiers are ASCII-case-insensitive.
            // SQLite's LIKE ignores ASCII case by itself; PostgreSQL's does not. Comparing lower(name) to a lowered pattern
            // gives both the same answer, folding exactly the characters each database's own lower() folds.
            var term     = FoldCase(query.Trim(), _context.Database.IsNpgsql());
            var exact    = EscapeLike(term);
            var contains = $"%{exact}%";
            var prefix   = $"{exact}%";
            var wordStart = $"% {exact}%";

            // The stored NormalizedName drops punctuation, symbols (the (R) and (TM) a store puts inside a title), diacritics' case and spacing,
            // so a title typed without them still finds the item: "dishonored death of the outsider" finds "Dishonored(R): Death of the Outsider(TM)".
            // Skipped when the query has nothing left after normalising (all punctuation).
            var nq       = MediaItemNormalizer.NormalizeName(query);
            var hasNorm  = nq.Length > 0;
            var nExact   = EscapeLike(nq);
            var nContains = $"%{nExact}%";
            var nPrefix  = $"{nExact}%";
            var nWord    = $"% {nExact}%";

            q = q.Where(m =>
                EF.Functions.Like(m.Name.ToLower(), contains, LikeEscape) ||
                m.Aliases.Any(a => EF.Functions.Like(a.Alias.ToLower(), contains, LikeEscape)) ||
                (hasNorm && EF.Functions.Like(m.NormalizedName, nContains, LikeEscape)));

            // Every exact match is always shown: when there are more of them than a page holds,
            // the first page grows to fit them all (per-user request, 2026-10-02: 11 exact
            // matches with room for 10 shows 11). Later pages continue right after it.
            var exactCount = await q.CountAsync(m =>
                EF.Functions.Like(m.Name.ToLower(), exact, LikeEscape) ||
                m.Aliases.Any(a => EF.Functions.Like(a.Alias.ToLower(), exact, LikeEscape)) ||
                (hasNorm && EF.Functions.Like(m.NormalizedName, nExact, LikeEscape)), ct);
            var firstPage = Math.Max(perPage, exactCount);
            var skip = page == 1 ? 0 : firstPage + (page - 2) * perPage;
            var take = page == 1 ? firstPage : perPage;

            var pageIds = await q
                .OrderBy(m =>
                    EF.Functions.Like(m.Name.ToLower(), exact, LikeEscape) ||
                    m.Aliases.Any(a => EF.Functions.Like(a.Alias.ToLower(), exact, LikeEscape)) ||
                    (hasNorm && EF.Functions.Like(m.NormalizedName, nExact, LikeEscape)) ? 0
                    : EF.Functions.Like(m.Name.ToLower(), prefix, LikeEscape) ||
                      (hasNorm && EF.Functions.Like(m.NormalizedName, nPrefix, LikeEscape)) ? 1
                    : EF.Functions.Like(m.Name.ToLower(), wordStart, LikeEscape) ||
                      (hasNorm && EF.Functions.Like(m.NormalizedName, nWord, LikeEscape)) ? 2
                    : 3)
                .ThenBy(m => m.HierarchyLevel)
                .ThenBy(m => m.Name.ToLower())
                .ThenBy(m => m.Id)
                .Skip(skip)
                .Take(take)
                .Select(m => m.Id)
                .ToListAsync(ct);
            return await LoadInOrderAsync(pageIds, ct);
        }

        /// <summary>The items with these ids, with their media type and external ids, in the order of <paramref name="ids"/>.</summary>
        private async Task<List<MediaItem>> LoadInOrderAsync(List<int> ids, CancellationToken ct)
        {
            if (ids.Count == 0) return [];
            var byId = await _context.MediaItems
                .Include(m => m.MediaType)
                .Include(m => m.ExternalIds)
                .Where(m => ids.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, ct);
            return ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        }

        private const string LikeEscape = "\\";

        /// <summary>Makes user text match literally inside a LIKE pattern: % and _ in a title
        /// ("100% Wolf", "Fast_Track") are characters to find, not wildcards.</summary>
        private static string EscapeLike(string text) =>
            text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

        public async Task<IEnumerable<MediaItem>> GetChildrenAsync(int parentId, CancellationToken ct = default)
        {
            return await _context.MediaItems
                .Where(m => m.ParentId == parentId)
                // SeriesPosition (set only for book-series children) is the precise, possibly
                // fractional ordinal; Number is the floor of it and the only ordinal every other
                // media type has, so it's the right fallback when SeriesPosition is null.
                .OrderBy(m => m.SeriesPosition ?? (double?)m.Number)
                .ThenBy(m => m.Name)
                .ToListAsync(ct);
        }

        public async Task<MediaItem> UpdateAsync(int id, UpdateMediaRequest request, CancellationToken ct = default)
        {
            var item = await _context.MediaItems.FindAsync([id], ct)
                ?? throw new MediaNotFoundException(id);

            if (request.Name != null) item.Name = request.Name;
            if (request.Year.HasValue) item.Year = request.Year;
            if (request.Overview != null) item.Overview = request.Overview;
            if (request.PosterUrl != null) item.PosterUrl = request.PosterUrl;
            if (request.RuntimeMinutes.HasValue) item.RuntimeMinutes = request.RuntimeMinutes;

            item.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(ct);

            return item;
        }

        public async Task DeleteAsync(int id, CancellationToken ct = default)
        {
            var item = await _context.MediaItems.FindAsync([id], ct)
                ?? throw new MediaNotFoundException(id);

            _context.MediaItems.Remove(item);
            await _context.SaveChangesAsync(ct);
        }

        public async Task ChangeTypeAsync(int id, int targetMediaTypeId, CancellationToken ct = default)
        {
            var item = await _context.MediaItems.FindAsync([id], ct)
                ?? throw new MediaNotFoundException(id);

            if (item.HierarchyLevel != 0)
                throw new InvalidOperationException(
                    $"Only root items can have their media type changed. " +
                    $"Item {id} is a child item (parentId={item.ParentId}). " +
                    $"Change the type of the root item instead.");

            var targetType = await _context.Set<MediaType>().FindAsync([targetMediaTypeId], ct)
                ?? throw new InvalidOperationException($"Media type {targetMediaTypeId} not found.");
            var sourceType = await _context.Set<MediaType>().FindAsync([item.MediaTypeId], ct);

            // BFS collect all descendant IDs
            var allIds = new List<int> { id };
            var queue = new Queue<int>();
            int maxDepth = 0;
            queue.Enqueue(id);
            while (queue.Count > 0)
            {
                var parentId = queue.Dequeue();
                var children = await _context.MediaItems
                    .Where(m => m.ParentId == parentId)
                    .Select(m => new { m.Id, m.HierarchyLevel })
                    .ToListAsync(ct);
                foreach (var c in children)
                {
                    allIds.Add(c.Id);
                    queue.Enqueue(c.Id);
                    if (c.HierarchyLevel > maxDepth) maxDepth = c.HierarchyLevel;
                }
            }

            var actualDepth = maxDepth + 1;

            // A collection (root + members) under a flat type is a structural exception, not
            // part of that type's declared hierarchy -- Movies/Fan Edits/Anime Movies all
            // declare HierarchyLevels == 1, yet a collection under any of them is genuinely
            // 2 levels deep (root + members). That's not a real multi-level hierarchy the way
            // TV (Show/Season/Episode) or the "anime" type is, so it shouldn't be measured
            // against actualDepth the same way: moving a whole collection between two flat
            // types (e.g. Movies -> Anime Movies) is always structurally valid regardless of
            // member count, since the target supports the exact same root+members shape.
            // Only a genuinely multi-level source (HierarchyLevels > 1, e.g. a real TV show
            // tree) still needs the real depth check against the target.
            var isFlatToFlatCollectionMove = sourceType?.HierarchyLevels == 1 && targetType.HierarchyLevels == 1;
            if (!isFlatToFlatCollectionMove && targetType.HierarchyLevels < actualDepth)
                throw new InvalidOperationException(
                    $"Target type '{targetType.DisplayName}' supports {targetType.HierarchyLevels} level(s), " +
                    $"but this item tree has {actualDepth} level(s). Types are incompatible.");

            var items = await _context.MediaItems.Where(m => allIds.Contains(m.Id)).ToListAsync(ct);
            foreach (var i in items)
            {
                i.MediaTypeId  = targetMediaTypeId;
                // Preserve the fileScanner section — it describes the physical file on disk,
                // not the content type, so it should survive a type change — and the user's
                // artwork pins (_overrides), which stay until the user clears them.
                i.MetadataJson = PreserveTypeIndependentJson(i.MetadataJson);
                i.UpdatedAt    = DateTime.UtcNow;
            }

            var externalIds = await _context.MediaExternalIds.Where(e => allIds.Contains(e.MediaItemId)).ToListAsync(ct);
            _context.MediaExternalIds.RemoveRange(externalIds);

            var enrichments = await _context.MediaEnrichments.Where(e => allIds.Contains(e.MediaItemId)).ToListAsync(ct);
            _context.MediaEnrichments.RemoveRange(enrichments);

            // Create new Pending enrichment rows for each installed metadata plugin that
            // supports the new media type.  This ensures the enrichment stats table shows
            // the correct pending count immediately and that background tasks pick up the
            // items on the next run — without requiring the user to manually refresh each item.
            var newTypeName = targetType.Name;
            var toAdd       = new List<MediaItemEnrichment>();
            foreach (var (pluginId, provider, _) in _pluginRegistry.GetMetadataProviderEntries())
            {
                var supported = provider.GetSupportedMediaTypes()
                    .Any(t => string.Equals(
                        MediaTypeRegistry.ProviderName(t.MediaTypeName),
                        MediaTypeRegistry.ProviderName(newTypeName),
                        StringComparison.OrdinalIgnoreCase));
                if (!supported) continue;

                foreach (var itemId in allIds)
                {
                    toAdd.Add(new MediaItemEnrichment
                    {
                        MediaItemId = itemId,
                        PluginId    = pluginId,
                        Status      = EnrichmentStatus.Pending,
                        MaxRetries  = 3,
                    });
                }
            }
            if (toAdd.Count > 0)
                _context.MediaEnrichments.AddRange(toAdd);

            await _context.SaveChangesAsync(ct);
        }

        /// <summary>Top-level MetadataJson keys that do not depend on the media type and survive a type change.</summary>
        private static readonly string[] TypeIndependentKeys = ["fileScanner", "_overrides"];

        /// <summary>
        /// Strips all plugin metadata from a MetadataJson blob while keeping the
        /// <c>fileScanner</c> section (the physical file on disk) and the user's
        /// <c>_overrides</c> artwork pins intact — neither depends on the media type.
        /// Returns <c>null</c> if there is nothing to preserve.
        /// </summary>
        private static string? PreserveTypeIndependentJson(string? metadataJson)
        {
            if (string.IsNullOrWhiteSpace(metadataJson))
                return null;

            try
            {
                if (JsonNode.Parse(metadataJson) is not JsonObject root) return null;

                var preserved = new JsonObject();
                foreach (var key in TypeIndependentKeys)
                    if (root[key] is { } node)
                        preserved[key] = node.DeepClone();

                return preserved.Count == 0 ? null : preserved.ToJsonString();
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
