using Chronicle.Core.Models;

namespace Chronicle.Services
{
    public record AddToLibraryRequest(int MediaItemId, LibraryStatus Status = LibraryStatus.PlanToWatch);
    public record UpdateLibraryRequest(LibraryStatus? Status, int? UserRating, string? Notes, bool ClearRating = false);

    public enum LibrarySortField { Name, Year, DateAdded, Rating, Status }

    /// <summary>Database-side ordering for a library page. IgnoredArticles are stripped from the front of the name when sorting by name.</summary>
    public record LibrarySort(LibrarySortField Field, bool Descending, IReadOnlyList<string>? IgnoredArticles = null);

    public record LibrarySection(int MediaTypeId, string Name, int Count);

    public record WatchState(bool AllWatched, bool AllUnwatched);

    public interface ILibraryService
    {
        Task<UserLibrary> AddAsync(int userId, AddToLibraryRequest request, CancellationToken ct = default);
        Task<IEnumerable<UserLibrary>> GetForUserAsync(int userId, LibraryStatus? status = null, int page = 1, int perPage = 20, bool rootOnly = false, bool includeMoviesInCollections = false, bool includeStubs = true, CancellationToken ct = default, int? mediaTypeId = null, LibrarySort? sort = null);

        /// <summary>One entry per media type that has library items, with how many (for the Library page's section headers).</summary>
        /// <summary>
        /// The ids of one section in the order the Library page lists it, and nothing else -- what a detail page needs
        /// to offer Previous/Next among its neighbours when it was not opened from the list. Creates no rows.
        /// </summary>
        Task<IReadOnlyList<int>> GetSectionItemIdsAsync(int userId, LibraryStatus? status, bool rootOnly, bool includeMoviesInCollections, bool includeStubs, int mediaTypeId, LibrarySort? sort, CancellationToken ct = default);

        Task<IReadOnlyList<LibrarySection>> GetSectionsAsync(int userId, LibraryStatus? status, bool rootOnly, bool includeMoviesInCollections, bool includeStubs, CancellationToken ct = default);

        Task<UserLibrary?> GetEntryAsync(int userId, int mediaItemId);

        /// <summary>
        /// Batched counterpart to GetEntryAsync for a small, known set of ids (e.g. a media
        /// detail page's own children list) -- one query instead of N, and instead of the
        /// unbounded GetForUserAsync(rootOnly:false) that used to be pressed into service for
        /// this (see MediaDetailPage's own history, 2026-09-08). Only returns rows that already
        /// exist; an id with no library entry simply doesn't appear in the result -- callers
        /// treat "not present" the same as "untracked", exactly as GetForUserAsync's LEFT JOIN
        /// default would.
        /// </summary>
        Task<IEnumerable<UserLibrary>> GetEntriesForMediaItemsAsync(int userId, IReadOnlyCollection<int> mediaItemIds, CancellationToken ct = default);
        Task<UserLibrary> UpdateAsync(int userId, int entryId, UpdateLibraryRequest request);

        /// <summary>
        /// Resets watch status (Status, StartedAt, CompletedAt, resume/last-known progress) back
        /// to never-watched for a media item and every descendant, without touching
        /// InteractionEvents -- so a watch-count derived from those survives the reset. Caller is
        /// responsible for authorizing <paramref name="applyToAllUsers"/> (Admin role + the
        /// reset_watch_progress_all_users app setting) before passing true. Returns the number of
        /// UserLibrary rows reset.
        /// </summary>
        Task<int> ResetWatchProgressAsync(int actingUserId, int mediaItemId, bool applyToAllUsers, CancellationToken ct = default);

        /// <summary>
        /// Marks a media item and every descendant watched or unwatched for one user, leaving watch history alone.
        /// Returns the number of UserLibrary rows changed.
        /// </summary>
        Task<int> SetWatchStateAsync(int userId, int mediaItemId, bool watched, CancellationToken ct = default);

        /// <summary>Whether everything beneath an item (or the item itself, if nothing is) is watched, or unwatched.</summary>
        Task<WatchState> GetWatchStateAsync(int userId, int mediaItemId, CancellationToken ct = default);

        Task RemoveAsync(int userId, int entryId);
        /// <summary>
        /// Removes all library entries for the specified user and deletes any MediaItems
        /// that are exclusive to that user (not referenced by any other user's library).
        /// Assumes hierarchical items (seasons, episodes) are not independently tracked
        /// in other users' libraries; mid-level items shared by other users are not protected.
        /// </summary>
        Task<int> ClearAllAsync(int userId, CancellationToken ct = default);

        /// <summary>
        /// Deletes ALL media items, library entries, and interaction events.
        /// Requires <paramref name="confirmationToken"/> == "RESET".
        /// Returns the count of deleted library entries.
        /// </summary>
        Task<int> NuclearResetAsync(string confirmationToken, CancellationToken ct = default);

        /// <summary>
        /// Deletes all MediaItems created by the file scanner (identified by
        /// "fileScanner" key in metadata_json) and their associated library entries.
        /// </summary>
        Task<int> ClearScannerDataAsync(CancellationToken ct = default);
    }
}
