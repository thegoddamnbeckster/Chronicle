using Chronicle.Core.Exceptions;
using Chronicle.Core.Models;
using Chronicle.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Chronicle.Services
{
    public class LibraryService : ILibraryService
    {
        private readonly ChronicleDbContext _context;
        private readonly ILogger<LibraryService> _logger;

        public LibraryService(ChronicleDbContext context, ILogger<LibraryService> logger)
        {
            _context = context;
            _logger = logger;
        }

        public async Task<UserLibrary> AddAsync(int userId, AddToLibraryRequest request, CancellationToken ct = default)
        {
            var existing = await _context.UserLibraries
                .FirstOrDefaultAsync(l => l.UserId == userId && l.MediaItemId == request.MediaItemId, ct);

            if (existing != null)
                return existing;

            var isTrackable = await _context.MediaItems
                .Where(m => m.Id == request.MediaItemId)
                .Select(m => (bool?)m.MediaType!.IsTrackable)
                .FirstOrDefaultAsync(ct);
            if (isTrackable == false)
                throw new NotTrackableMediaException(request.MediaItemId);

            var entry = new UserLibrary
            {
                UserId = userId,
                MediaItemId = request.MediaItemId,
                Status = request.Status,
                AddedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            _context.UserLibraries.Add(entry);
            await _context.SaveChangesAsync(ct);

            await _context.Entry(entry).Reference(e => e.MediaItem).LoadAsync(ct);
            if (entry.MediaItem != null)
                await _context.Entry(entry.MediaItem).Reference(m => m.MediaType).LoadAsync(ct);

            return entry;
        }

        /// <summary>
        /// The structural half of the library query (trackable, root-only, stubs), shared by the
        /// paged listing and the per-section counts so both always agree on what is "in" the library.
        /// </summary>
        private async Task<IQueryable<MediaItem>> BuildItemsQueryAsync(
            bool rootOnly, bool includeMoviesInCollections, bool includeStubs, CancellationToken ct)
        {
            // The trackable type ids are looked up first and passed as plain values. Joining to media_types made SQLite start from the
            // item side and read every root-level row (329,000 of them are people, which are roots too) one by one: ~0.3 s per count,
            // against a few milliseconds for a seek per type on the (MediaTypeId, ParentId, IsStub) index.
            var trackableTypeIds = await _context.MediaTypes.Where(t => t.IsTrackable).Select(t => t.Id).ToListAsync(ct);
            var itemsQuery = _context.MediaItems
                .Where(m => trackableTypeIds.Contains(m.MediaTypeId))
                .AsQueryable();

            if (!includeStubs)
                itemsQuery = itemsQuery.Where(m => !m.IsStub);

            if (rootOnly)
            {
                if (includeMoviesInCollections)
                {
                    // Flatten movies hierarchy: treat Level 0 and Level 1 movies as peers.
                    // - Non-movie types: root items only (ParentId == null), unchanged.
                    // - Movies at Level 1: always included (these are films inside a collection).
                    // - Movies at Level 0: included only if they have no children (standalone films).
                    //   Level 0 items WITH children are collection containers — skip them so they
                    //   don't generate spurious library rows in the flat view.
                    var moviesTypeIds = await _context.MediaTypes
                        .Where(t => t.ProviderFamily == ProviderFamilies.Movie || (t.SupportsCollections && t.HierarchyLevels == 1))
                        .Select(t => t.Id)
                        .ToListAsync(ct);

                    itemsQuery = itemsQuery.Where(m =>
                        // Non-movie root items are unchanged
                        (m.ParentId == null && !moviesTypeIds.Contains(m.MediaTypeId)) ||
                        // Movies at Level 1 (inside a collection)
                        (moviesTypeIds.Contains(m.MediaTypeId) && m.HierarchyLevel == 1) ||
                        // Standalone movies at Level 0 (not a collection container).
                        // The Any() translates to a single NOT EXISTS subquery in SQL — not
                        // a per-row round-trip — so this is one efficient query total.
                        (moviesTypeIds.Contains(m.MediaTypeId) && m.HierarchyLevel == 0 &&
                         !_context.MediaItems.Any(c => c.ParentId == m.Id)));
                }
                else
                {
                    itemsQuery = itemsQuery.Where(m => m.ParentId == null);
                }
            }

            return itemsQuery;
        }

        private sealed class LibraryRow
        {
            public MediaItem MediaItem { get; set; } = null!;
            public UserLibrary? Lib { get; set; }
        }

        private static readonly LibraryStatus[] StatusesAlphabetical =
            Enum.GetValues<LibraryStatus>().OrderBy(v => v.ToString(), StringComparer.Ordinal).ToArray();

        /// <summary>
        /// Orders the rows in the database so a page can be cut with Skip/Take. Without a sort the
        /// historic order (most recently touched first) is kept. Id is always the final tiebreaker
        /// so two requests for adjacent pages never overlap or skip a row.
        /// </summary>
        private static IQueryable<LibraryRow> ApplySort(IQueryable<LibraryRow> rows, LibrarySort? sort)
        {
            if (sort is null)
                return rows.OrderByDescending(x => x.Lib != null ? x.Lib.UpdatedAt : x.MediaItem.CreatedAt);

            var desc = sort.Descending;
            IOrderedQueryable<LibraryRow> ordered;
            switch (sort.Field)
            {
                case LibrarySortField.Year:
                    ordered = desc ? rows.OrderByDescending(x => x.MediaItem.Year ?? 0) : rows.OrderBy(x => x.MediaItem.Year ?? 0);
                    break;
                case LibrarySortField.DateAdded:
                    ordered = desc
                        ? rows.OrderByDescending(x => x.Lib != null ? x.Lib.AddedAt : x.MediaItem.CreatedAt)
                        : rows.OrderBy(x => x.Lib != null ? x.Lib.AddedAt : x.MediaItem.CreatedAt);
                    break;
                case LibrarySortField.Rating:
                    ordered = desc ? rows.OrderByDescending(x => x.Lib!.UserRating ?? 0) : rows.OrderBy(x => x.Lib!.UserRating ?? 0);
                    break;
                case LibrarySortField.Status:
                    // Status is stored as text; alphabetical by name, same as the page used to sort it.
                    var rank = StatusRankExpression();
                    ordered = desc ? rows.OrderByDescending(rank) : rows.OrderBy(rank);
                    break;
                default:
                    var key = NameKeyExpression(sort.IgnoredArticles);
                    ordered = desc ? rows.OrderByDescending(key) : rows.OrderBy(key);
                    break;
            }
            return desc ? ordered.ThenByDescending(x => x.MediaItem.Id) : ordered.ThenBy(x => x.MediaItem.Id);
        }

        private static System.Linq.Expressions.Expression<Func<LibraryRow, int>> StatusRankExpression()
        {
            var row = System.Linq.Expressions.Expression.Parameter(typeof(LibraryRow), "x");
            var lib = System.Linq.Expressions.Expression.Property(row, nameof(LibraryRow.Lib));
            var status = System.Linq.Expressions.Expression.Condition(
                System.Linq.Expressions.Expression.NotEqual(lib, System.Linq.Expressions.Expression.Constant(null, typeof(UserLibrary))),
                System.Linq.Expressions.Expression.Property(lib, nameof(UserLibrary.Status)),
                System.Linq.Expressions.Expression.Constant(LibraryStatus.Unwatched));
            System.Linq.Expressions.Expression body = System.Linq.Expressions.Expression.Constant(StatusesAlphabetical.Length);
            for (var i = StatusesAlphabetical.Length - 1; i >= 0; i--)
                body = System.Linq.Expressions.Expression.Condition(
                    System.Linq.Expressions.Expression.Equal(status, System.Linq.Expressions.Expression.Constant(StatusesAlphabetical[i])),
                    System.Linq.Expressions.Expression.Constant(i),
                    body);
            return System.Linq.Expressions.Expression.Lambda<Func<LibraryRow, int>>(body, row);
        }

        /// <summary>
        /// Lower-cased name with an optional leading article removed ("The Dark Knight" sorts under D).
        /// Built as an expression tree so it translates to a CASE in SQL and the sort stays in the database.
        /// </summary>
        private static System.Linq.Expressions.Expression<Func<LibraryRow, string>> NameKeyExpression(IReadOnlyList<string>? articles)
        {
            var ex = typeof(System.Linq.Expressions.Expression);
            var row = System.Linq.Expressions.Expression.Parameter(typeof(LibraryRow), "x");
            var item = System.Linq.Expressions.Expression.Property(row, nameof(LibraryRow.MediaItem));
            var name = System.Linq.Expressions.Expression.Property(item, nameof(MediaItem.Name));
            var lower = System.Linq.Expressions.Expression.Call(name, typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!);
            System.Linq.Expressions.Expression body = lower;
            var startsWith = typeof(string).GetMethod(nameof(string.StartsWith), new[] { typeof(string) })!;
            var substring = typeof(string).GetMethod(nameof(string.Substring), new[] { typeof(int) })!;
            foreach (var article in (articles ?? Array.Empty<string>()).Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0).Distinct().Reverse())
            {
                var prefix = article + " ";
                body = System.Linq.Expressions.Expression.Condition(
                    System.Linq.Expressions.Expression.Call(lower, startsWith, System.Linq.Expressions.Expression.Constant(prefix)),
                    System.Linq.Expressions.Expression.Call(lower, substring, System.Linq.Expressions.Expression.Constant(prefix.Length)),
                    body);
            }
            return System.Linq.Expressions.Expression.Lambda<Func<LibraryRow, string>>(body, row);
        }

        public async Task<IReadOnlyList<int>> GetSectionItemIdsAsync(
            int userId, LibraryStatus? status, bool rootOnly, bool includeMoviesInCollections, bool includeStubs,
            int mediaTypeId, LibrarySort? sort, CancellationToken ct = default)
        {
            var itemsQuery = (await BuildItemsQueryAsync(rootOnly, includeMoviesInCollections, includeStubs, ct))
                .Where(m => m.MediaTypeId == mediaTypeId);

            var joined =
                from m in itemsQuery
                join l in _context.UserLibraries.Where(ul => ul.UserId == userId)
                    on m.Id equals l.MediaItemId into libGroup
                from lib in libGroup.DefaultIfEmpty()
                select new LibraryRow { MediaItem = m, Lib = lib };

            if (status.HasValue)
                joined = joined.Where(x => (x.Lib != null ? x.Lib.Status : LibraryStatus.Unwatched) == status.Value);

            return await ApplySort(joined, sort).Select(x => x.MediaItem.Id).ToListAsync(ct);
        }

        public async Task<IReadOnlyList<LibrarySection>> GetSectionsAsync(
            int userId, LibraryStatus? status, bool rootOnly, bool includeMoviesInCollections, bool includeStubs,
            CancellationToken ct = default)
        {
            var itemsQuery = await BuildItemsQueryAsync(rootOnly, includeMoviesInCollections, includeStubs, ct);

            var joined =
                from m in itemsQuery
                join l in _context.UserLibraries.Where(ul => ul.UserId == userId)
                    on m.Id equals l.MediaItemId into libGroup
                from lib in libGroup.DefaultIfEmpty()
                select new LibraryRow { MediaItem = m, Lib = lib };

            if (status.HasValue)
                joined = joined.Where(x => (x.Lib != null ? x.Lib.Status : LibraryStatus.Unwatched) == status.Value);

            var rows = await joined
                .GroupBy(x => new { x.MediaItem.MediaTypeId, x.MediaItem.MediaType!.DisplayName })
                .Select(g => new { g.Key.MediaTypeId, g.Key.DisplayName, Count = g.Count() })
                .ToListAsync(ct);

            return rows
                .OrderBy(r => r.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(r => new LibrarySection(r.MediaTypeId, r.DisplayName, r.Count))
                .ToList();
        }

        public async Task<IEnumerable<UserLibrary>> GetForUserAsync(int userId, LibraryStatus? status = null, int page = 1, int perPage = 20, bool rootOnly = false, bool includeMoviesInCollections = false, bool includeStubs = true, CancellationToken ct = default, int? mediaTypeId = null, LibrarySort? sort = null)
        {
            // The library is a shared catalog — every user sees ALL media items.
            // user_libraries rows carry per-user tracking data (status, rating, notes).
            // We auto-create a row (Unwatched) for any item the user hasn't tracked yet
            // so that PATCH/DELETE by UserLibrary.Id continue to work normally.
            //
            // Root-caused live (2026-09-07) as the actual cause of "loading is still
            // comparatively slow": this used to load EVERY trackable MediaItem in the whole
            // catalog (with MediaType/ExternalIds eagerly included), auto-create tracking rows
            // for all of them, and only THEN sort/filter/page in application memory -- 13.8s on
            // its own for ~88K items, on every single page load, for a page that only shows 20.
            // Filtering, sorting (by UpdatedAt, via a LEFT JOIN so an untracked item's absent
            // row doesn't need to exist yet to compare against), and paging now all happen at
            // the database level; only the current page's items are ever fully materialized or
            // auto-created. Confirmed live: ~13.8s -> well under 100ms at the same catalog size.

            // 1. Structural filters (trackable, rootOnly, stubs) -- IQueryable only, no
            // .Include()/.ToListAsync() yet, so nothing here materializes more than the ids the
            // WHERE/ORDER BY/LIMIT below actually need.
            var itemsQuery = await BuildItemsQueryAsync(rootOnly, includeMoviesInCollections, includeStubs, ct);
            if (mediaTypeId.HasValue)
                itemsQuery = itemsQuery.Where(m => m.MediaTypeId == mediaTypeId.Value);

            // 2. LEFT JOIN against this user's own UserLibrary rows -- an item with no row yet
            // is treated as Unwatched (matching what auto-create below would give it) with its
            // MediaItem.CreatedAt standing in for UpdatedAt so it sorts by how long it's been in
            // the catalog rather than by the accidental moment this particular request first
            // touched it (the old code's effective behavior, since auto-create stamped
            // UpdatedAt = now at whatever moment happened to load it first — arguably less
            // correct than this, not just slower).
            var joined =
                from m in itemsQuery
                join l in _context.UserLibraries.Where(ul => ul.UserId == userId)
                    on m.Id equals l.MediaItemId into libGroup
                from lib in libGroup.DefaultIfEmpty()
                select new LibraryRow { MediaItem = m, Lib = lib };

            if (status.HasValue)
                joined = joined.Where(x => (x.Lib != null ? x.Lib.Status : LibraryStatus.Unwatched) == status.Value);

            var ordered = ApplySort(joined, sort);

            if (page < 1) page = 1;

            var pageQuery = ordered.AsQueryable();
            // perPage == 0 means "no limit"; negative values are treated as no limit too.
            if (perPage > 0)
                pageQuery = pageQuery.Skip((page - 1) * perPage).Take(perPage);

            var pageRows = await pageQuery.ToListAsync(ct);
            if (pageRows.Count == 0)
                return [];

            // 3. Auto-create tracking rows -- now bounded to at most perPage items instead of
            // the whole catalog.
            var toCreate = pageRows.Where(x => x.Lib == null).Select(x => x.MediaItem).ToList();
            var entriesByItemId = pageRows.Where(x => x.Lib != null).ToDictionary(x => x.MediaItem.Id, x => x.Lib!);
            if (toCreate.Count > 0)
            {
                foreach (var item in toCreate)
                {
                    var entry = new UserLibrary
                    {
                        UserId      = userId,
                        MediaItemId = item.Id,
                        Status      = LibraryStatus.Unwatched,
                        AddedAt     = DateTime.UtcNow,
                        UpdatedAt   = DateTime.UtcNow,
                    };
                    _context.UserLibraries.Add(entry);
                    entriesByItemId[item.Id] = entry;
                }
                try
                {
                    await _context.SaveChangesAsync(ct);
                }
                catch (DbUpdateException ex)
                {
                    // A collection container was deleted concurrently by the enrichment service
                    // (e.g. RemoveOrphanedCollectionAsync) between the page query and this save.
                    // Detach the failed entries and exclude those items from the result — the next
                    // library load will no longer see the deleted items.
                    _context.ChangeTracker.Clear();
                    foreach (var item in toCreate) entriesByItemId.Remove(item.Id);
                    _logger.LogWarning(ex,
                        "Library auto-create skipped {Count} item(s) — items deleted concurrently",
                        toCreate.Count);
                }
            }

            // 4. Only now fetch the full MediaItem graph (MediaType, ExternalIds) — for just
            // this page's items, not the whole catalog.
            var pageIds = entriesByItemId.Keys.ToList();
            var fullItemsById = await _context.MediaItems
                .Include(m => m.MediaType)
                .Include(m => m.ExternalIds)
                .Where(m => pageIds.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, ct);

            var result = new List<UserLibrary>();
            // Preserves the DB-level sort order from step 2 — dictionary enumeration order is
            // not guaranteed, so iterate pageRows (already correctly ordered) instead.
            foreach (var row in pageRows)
            {
                if (!entriesByItemId.TryGetValue(row.MediaItem.Id, out var entry)) continue; // pruned above
                if (!fullItemsById.TryGetValue(row.MediaItem.Id, out var fullItem)) continue; // deleted concurrently
                entry.MediaItem = fullItem;
                result.Add(entry);
            }

            return result;
        }

        public async Task<UserLibrary?> GetEntryAsync(int userId, int mediaItemId)
        {
            return await _context.UserLibraries
                .Include(l => l.MediaItem).ThenInclude(m => m!.MediaType)
                .Include(l => l.MediaItem).ThenInclude(m => m!.ExternalIds)
                .FirstOrDefaultAsync(l => l.UserId == userId && l.MediaItemId == mediaItemId);
        }

        public async Task<IEnumerable<UserLibrary>> GetEntriesForMediaItemsAsync(
            int userId, IReadOnlyCollection<int> mediaItemIds, CancellationToken ct = default)
        {
            if (mediaItemIds.Count == 0) return [];
            return await _context.UserLibraries
                .Include(l => l.MediaItem).ThenInclude(m => m!.MediaType)
                .Include(l => l.MediaItem).ThenInclude(m => m!.ExternalIds)
                .Where(l => l.UserId == userId && mediaItemIds.Contains(l.MediaItemId))
                .ToListAsync(ct);
        }

        public async Task<UserLibrary> UpdateAsync(int userId, int entryId, UpdateLibraryRequest request)
        {
            var entry = await _context.UserLibraries
                .FirstOrDefaultAsync(l => l.Id == entryId && l.UserId == userId)
                ?? throw new LibraryEntryNotFoundException(entryId);

            if (request.Status.HasValue)
            {
                entry.Status = request.Status.Value;

                if (request.Status == LibraryStatus.Watching && entry.StartedAt == null)
                    entry.StartedAt = DateTime.UtcNow;

                if (request.Status == LibraryStatus.Completed && entry.CompletedAt == null)
                    entry.CompletedAt = DateTime.UtcNow;
            }

            // A rating changed here is the newest word on it (a later sync of an older rating must not put it back), so it is stamped.
            if (request.ClearRating)
            {
                entry.UserRating = null;
                entry.UserRatingUpdatedAt = DateTime.UtcNow;
            }
            else if (request.UserRating.HasValue)
            {
                entry.UserRating = request.UserRating;
                entry.UserRatingUpdatedAt = DateTime.UtcNow;
            }
            if (request.Notes != null) entry.Notes = request.Notes;

            entry.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            return entry;
        }

        /// <summary>
        /// Resets watch status back to never-watched for a media item and every descendant
        /// (a show resets all its seasons/episodes too; a movie or episode has no descendants
        /// to cascade to). Only clears Status/StartedAt/CompletedAt and the two progress fields
        /// (ResumePositionPercent, LastKnownProgressPercent) -- InteractionEvents is never
        /// touched, so a "how many times watched" count derived from it (see
        /// ScrobbleService.GetWatchSummaryAsync) survives the reset and keeps growing on a
        /// future rewatch, exactly as if the item had simply never been marked watched before.
        /// Kodi picks this up on its own next sync pass (it pulls UserLibrary state live, see
        /// ScraperController) -- nothing needs to be pushed to it.
        /// <paramref name="applyToAllUsers"/> is trusted as already-authorized by the caller
        /// (Admin role + the reset_watch_progress_all_users app setting, both checked in
        /// LibraryController) -- this method itself applies no further access control.
        /// </summary>
        public async Task<int> ResetWatchProgressAsync(
            int actingUserId, int mediaItemId, bool applyToAllUsers, CancellationToken ct = default)
        {
            var treeIds = await GetAllDescendantIdsAsync([mediaItemId], ct);
            treeIds.Add(mediaItemId);

            var query = _context.UserLibraries.Where(l => treeIds.Contains(l.MediaItemId));
            if (!applyToAllUsers)
                query = query.Where(l => l.UserId == actingUserId);

            var entries = await query.ToListAsync(ct);
            var now = DateTime.UtcNow;
            // UTC, like every other server-side timestamp. Kodi's naive local lastplayed is converted
            // at the two comparison points (see WatchResetGuard), never by storing a local stamp.
            var resetStamp = now;

            // A leaf (episode/movie) with no library row can still be "watched" on a Kodi device
            // that reports it later; without a row there is nowhere to record the reset, so that
            // stale playcount would be pulled straight back in. Give each such leaf an Unwatched
            // row carrying the reset stamp. Acting user only -- an all-users reset never invents
            // rows for people who never touched the item.
            if (!applyToAllUsers)
            {
                var haveRow = entries.Select(e => e.MediaItemId).ToHashSet();
                // Only items at the DEEPEST level of their own type (episodes, movies, tracks) get a
                // row -- never a season/collection that merely happens to have no children yet.
                var leafIds = await _context.MediaItems
                    .Where(m => treeIds.Contains(m.Id) && m.HierarchyLevel >= m.MediaType!.HierarchyLevels - 1)
                    .Select(m => m.Id).ToListAsync(ct);
                foreach (var leafId in leafIds.Where(id => !haveRow.Contains(id)))
                {
                    var created = new UserLibrary
                    {
                        UserId = actingUserId, MediaItemId = leafId, Status = LibraryStatus.Unwatched,
                        AddedAt = now, UpdatedAt = now,
                    };
                    _context.UserLibraries.Add(created);
                    entries.Add(created);
                }
            }

            foreach (var entry in entries)
            {
                entry.WatchResetAt = resetStamp;
                entry.Status = LibraryStatus.Unwatched;
                entry.StartedAt = null;
                entry.CompletedAt = null;
                entry.ResumePositionPercent = null;
                entry.ResumeUpdatedAt = null;
                entry.LastKnownProgressPercent = null;
                entry.LastKnownProgressAt = null;
                entry.UpdatedAt = now;
            }

            await _context.SaveChangesAsync(ct);
            return entries.Count;
        }

        /// <summary>
        /// Marks a media item and everything under it watched (Completed) or unwatched, for one user. Watch history is
        /// left alone either way. Returns the number of rows changed.
        /// </summary>
        public async Task<int> SetWatchStateAsync(int userId, int mediaItemId, bool watched, CancellationToken ct = default)
        {
            var isTrackable = await _context.MediaItems
                .Where(m => m.Id == mediaItemId)
                .Select(m => (bool?)m.MediaType!.IsTrackable)
                .FirstOrDefaultAsync(ct);
            if (isTrackable is null) throw new MediaNotFoundException(mediaItemId);
            if (isTrackable == false) throw new NotTrackableMediaException(mediaItemId);

            var descendantIds = await GetAllDescendantIdsAsync([mediaItemId], ct);
            var treeIds = descendantIds.Append(mediaItemId).ToList();

            var entries = await _context.UserLibraries
                .Where(l => l.UserId == userId && treeIds.Contains(l.MediaItemId))
                .ToListAsync(ct);
            var now = DateTime.UtcNow;

            // Watched: every item gets a row. Unwatched: only items with nothing beneath them need one made, to hold the
            // stamp that stops a device's old play count marking them watched again.
            var needRow = treeIds.Except(entries.Select(e => e.MediaItemId)).ToList();
            if (!watched && needRow.Count > 0)
            {
                var parentIds = await _context.MediaItems
                    .Where(m => m.ParentId != null && treeIds.Contains(m.ParentId.Value))
                    .Select(m => m.ParentId!.Value).Distinct().ToListAsync(ct);
                needRow = needRow.Where(id => id == mediaItemId || !parentIds.Contains(id)).ToList();
            }
            foreach (var id in needRow)
            {
                var created = new UserLibrary
                {
                    UserId = userId, MediaItemId = id, Status = LibraryStatus.Unwatched, AddedAt = now, UpdatedAt = now,
                };
                _context.UserLibraries.Add(created);
                entries.Add(created);
            }

            var changed = 0;
            foreach (var entry in entries)
            {
                if (watched)
                {
                    // Already finished with nothing in progress: leave it, so its watched date stays the real one.
                    if (entry.Status == LibraryStatus.Completed && entry.ResumePositionPercent is null) continue;
                    entry.Status = LibraryStatus.Completed;
                    entry.StartedAt ??= now;
                    // Newer than anything a device holds, so its next sync takes Chronicle's word.
                    entry.CompletedAt = now;
                    entry.UnwatchedAt = null;
                }
                else
                {
                    entry.Status = LibraryStatus.Unwatched;
                    entry.StartedAt = null;
                    entry.CompletedAt = null;
                    entry.UnwatchedAt = now;
                }
                entry.ResumePositionPercent = null;
                entry.ResumeUpdatedAt = null;
                entry.LastKnownProgressPercent = null;
                entry.LastKnownProgressAt = null;
                entry.UpdatedAt = now;
                changed++;
            }

            await _context.SaveChangesAsync(ct);
            return changed;
        }

        public async Task<WatchState> GetWatchStateAsync(int userId, int mediaItemId, CancellationToken ct = default)
        {
            var descendantIds = await GetAllDescendantIdsAsync([mediaItemId], ct);
            // Judged by what has nothing beneath it (episodes, tracks, films), as the "N of M watched" lines are: a
            // season's own row says nothing about its episodes. An item with nothing beneath it is judged by itself.
            var parentIds = (await _context.MediaItems
                .Where(m => m.ParentId != null && descendantIds.Contains(m.ParentId.Value))
                .Select(m => m.ParentId!.Value).Distinct().ToListAsync(ct)).ToHashSet();
            var leafIds = descendantIds.Count == 0 ? [mediaItemId] : descendantIds.Where(id => !parentIds.Contains(id)).ToList();

            var statuses = await _context.UserLibraries
                .Where(l => l.UserId == userId && leafIds.Contains(l.MediaItemId))
                .Select(l => l.Status)
                .ToListAsync(ct);

            // No row means never tracked, which is unwatched.
            return new WatchState(
                AllWatched: statuses.Count(s => s == LibraryStatus.Completed) == leafIds.Count,
                AllUnwatched: statuses.All(s => s == LibraryStatus.Unwatched));
        }

        public async Task RemoveAsync(int userId, int entryId)
        {
            var entry = await _context.UserLibraries
                .FirstOrDefaultAsync(l => l.Id == entryId && l.UserId == userId)
                ?? throw new LibraryEntryNotFoundException(entryId);

            // Delete the MediaItem and its entire tree so GetForUserAsync doesn't
            // re-create a UserLibrary row for it on the next library load.
            await DeleteMediaItemTreeAsync(entry.MediaItemId);
        }

        /// <summary>
        /// Recursively deletes a media item and all its descendants, together with every
        /// related row (UserLibrary entries for all users, enrichment rows, external IDs,
        /// interaction events, and list memberships).
        /// </summary>
        private async Task DeleteMediaItemTreeAsync(int mediaItemId)
        {
            // Delete all child items depth-first so FK constraints are satisfied.
            var childIds = await _context.MediaItems
                .Where(m => m.ParentId == mediaItemId)
                .Select(m => m.Id)
                .ToListAsync();

            foreach (var childId in childIds)
                await DeleteMediaItemTreeAsync(childId);

            // Remove all rows that reference this item.
            // Use RemoveRange+SaveChanges (not ExecuteDeleteAsync) so this works with
            // both SQLite and the EF InMemory provider used in integration tests.
            _context.UserLibraries.RemoveRange(
                await _context.UserLibraries.Where(l => l.MediaItemId == mediaItemId).ToListAsync());

            _context.MediaEnrichments.RemoveRange(
                await _context.MediaEnrichments.Where(e => e.MediaItemId == mediaItemId).ToListAsync());

            _context.MediaExternalIds.RemoveRange(
                await _context.MediaExternalIds.Where(e => e.MediaItemId == mediaItemId).ToListAsync());

            _context.InteractionEvents.RemoveRange(
                await _context.InteractionEvents.Where(e => e.MediaItemId == mediaItemId).ToListAsync());

            _context.MediaListItems.RemoveRange(
                await _context.MediaListItems.Where(li => li.MediaItemId == mediaItemId).ToListAsync());

            _context.MediaItems.RemoveRange(
                await _context.MediaItems.Where(m => m.Id == mediaItemId).ToListAsync());

            await _context.SaveChangesAsync();
        }

        public async Task<int> ClearAllAsync(int userId, CancellationToken ct = default)
        {
            // Remove all library entries for this user
            var entries = await _context.UserLibraries
                .Where(e => e.UserId == userId)
                .ToListAsync(ct);

            if (entries.Count == 0) return 0;

            // Find media items that are ONLY referenced by this user (no other user's library)
            var itemIds = entries.Select(e => e.MediaItemId).ToHashSet();
            var sharedIds = (await _context.UserLibraries
                .Where(e => e.UserId != userId && itemIds.Contains(e.MediaItemId))
                .Select(e => e.MediaItemId)
                .ToListAsync(ct))
                .ToHashSet();

            var exclusiveIds = itemIds.Except(sharedIds).ToHashSet();

            // NOTE: sharedIds only captures root-level sharing (UserLibrary stores root items only for
            // hierarchical imports). Mid-level or leaf items manually added to a library are not protected.
            // This is acceptable for the current import workflow.

            // Also gather all descendants of exclusive root items
            var descendants = await GetAllDescendantIdsAsync(exclusiveIds, ct);
            var allToDelete = new HashSet<int>(exclusiveIds);
            allToDelete.UnionWith(descendants);

            // NOTE: This delete sequence has a TOCTOU race if two users run ClearAll concurrently
            // on items they share. For a single-user self-hosted deployment this is acceptable.
            _context.UserLibraries.RemoveRange(entries);
            var itemsToDelete = await _context.MediaItems
                .Where(m => allToDelete.Contains(m.Id))
                .ToListAsync(ct);
            _context.MediaItems.RemoveRange(itemsToDelete);

            await _context.SaveChangesAsync(ct);
            return entries.Count;
        }

        public async Task<int> NuclearResetAsync(string confirmationToken, CancellationToken ct = default)
        {
            if (confirmationToken != "RESET")
                throw new ArgumentException("Confirmation token must be exactly 'RESET'.");

            // Count before deletion for the return value
            var count = await _context.UserLibraries.CountAsync(ct);

            // Delete in dependency order to avoid FK violations.
            // Every table that references media_items or user_libraries must be cleared first.
            await _context.InteractionEvents.ExecuteDeleteAsync(ct);
            await _context.UserLibraries.ExecuteDeleteAsync(ct);
            await _context.MediaExternalIds.ExecuteDeleteAsync(ct);
            await _context.MediaEnrichments.ExecuteDeleteAsync(ct);
            await _context.MediaCredits.ExecuteDeleteAsync(ct);
            await _context.MediaListItems.ExecuteDeleteAsync(ct);
            await _context.MediaItems.ExecuteDeleteAsync(ct);

            return count;
        }

        public async Task<int> ClearScannerDataAsync(CancellationToken ct = default)
        {
            // Scanner items are identified by either:
            //   (a) MetadataJson IS NULL — old flat imports created before SerializeMetadata was applied
            //   (b) MetadataJson contains "fileScanner" — new hierarchical imports
            // TMDB-enriched items (MetadataJson has "tmdb" key but no "fileScanner") are intentionally
            // excluded — they have useful metadata the user may want to keep.
            // Only ROOT items are targeted; children are removed automatically via ON DELETE CASCADE.
            var scannerItemIds = await _context.MediaItems
                .Where(m => m.ParentId == null
                         && (m.MetadataJson == null || m.MetadataJson.Contains("\"fileScanner\"")))
                .Select(m => m.Id)
                .ToListAsync(ct);

            if (scannerItemIds.Count == 0) return 0;

            // Delete dependent rows first (EF bulk delete does not trigger SQLite cascades
            // via the ORM layer, so we must remove FK-referencing rows manually).
            // user_libraries and media_external_ids reference media_items; interaction_events
            // reference user_libraries. We collect child IDs too so child library entries
            // are also removed before we delete the root items (which would cascade-delete
            // the child media_items rows, potentially leaving orphan library entries
            // in databases where FK enforcement is off).
            var allDescendantIds = await GetAllDescendantIdsAsync(scannerItemIds, ct);
            var allIds = scannerItemIds.Concat(allDescendantIds).Distinct().ToList();

            await _context.InteractionEvents
                .Where(e => allIds.Contains(e.MediaItemId))
                .ExecuteDeleteAsync(ct);

            await _context.UserLibraries
                .Where(l => allIds.Contains(l.MediaItemId))
                .ExecuteDeleteAsync(ct);

            await _context.MediaExternalIds
                .Where(e => allIds.Contains(e.MediaItemId))
                .ExecuteDeleteAsync(ct);

            await _context.MediaEnrichments
                .Where(e => allIds.Contains(e.MediaItemId))
                .ExecuteDeleteAsync(ct);

            await _context.MediaCredits
                .Where(c => allIds.Contains(c.MediaItemId))
                .ExecuteDeleteAsync(ct);

            // Deleting root items cascades to child media_items automatically.
            var count = await _context.MediaItems
                .Where(m => scannerItemIds.Contains(m.Id))
                .ExecuteDeleteAsync(ct);

            return count;
        }

        /// <summary>
        /// Returns the IDs of all descendants of <paramref name="rootIds"/> (not including the root IDs themselves).
        /// Uses level-by-level IN-clause batching to avoid N+1 queries.
        /// </summary>
        private async Task<List<int>> GetAllDescendantIdsAsync(IEnumerable<int> rootIds, CancellationToken ct)
        {
            var result = new List<int>();
            var currentLevel = rootIds.ToList();

            while (currentLevel.Count > 0)
            {
                var children = await _context.MediaItems
                    .Where(m => m.ParentId != null && currentLevel.Contains(m.ParentId!.Value))
                    .Select(m => m.Id)
                    .ToListAsync(ct);

                result.AddRange(children);
                currentLevel = children;
            }

            return result;
        }
    }
}
