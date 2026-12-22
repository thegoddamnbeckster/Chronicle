using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Chronicle.Core.Models;

namespace Chronicle.API.DTOs
{
    public record CreateMediaItemRequest(
        [Required] int MediaTypeId,
        int? ParentId,
        [Required, MaxLength(500)] string Name,
        int? Year,
        string? Overview,
        string? PosterUrl,
        int? RuntimeMinutes,
        int HierarchyLevel = 0,
        int? Number = null,
        /// <summary>
        /// True when this item is being created as an intentional collection container (via
        /// the "Add Collection" page) rather than a standalone item. A brand-new collection has
        /// zero children, which is otherwise indistinguishable from a standalone item -- this
        /// flag tags it unambiguously so the UI can offer the right "add a movie to me" action
        /// immediately, before any TMDB link (which may not even resolve to a real TMDB
        /// collection ID) or first member is added.
        /// </summary>
        bool IsCollection = false
    );

    public record UpdateMediaItemRequest(
        string? Name,
        int? Year,
        string? Overview,
        string? PosterUrl,
        int? RuntimeMinutes
    );

    public record ChangeMediaTypeRequest([Required] int MediaTypeId);

    public record ReparentRequest([Required] int CollectionId);

    public record ReparentToSeriesRequest([Required] int SeriesId);

    /// <summary>Lightweight listing row for the "Add Collection" management page.</summary>
    public record CollectionSummaryDto(int Id, string Name, string? PosterUrl, int ItemCount, int MediaTypeId);

    /// <summary>
    /// Body for POST /api/v1/media/{id}/metadata/{source} — lets an authenticated external
    /// caller (any app, not just a specific integration) contribute metadata fields Chronicle
    /// doesn't already have for an item, following Chronicle's lossless-ingestion principle.
    /// </summary>
    public record ContributeMetadataRequest(
        [Required] JsonElement Metadata,
        FileIdentityDto? File = null
    );

    /// <summary>Technical/identity snapshot of the file backing a media item, if any.</summary>
    public record FileIdentityDto(
        long? SizeBytes,
        DateTime? ModifiedUtc,
        int? BitrateKbps,
        int? SampleRateHz,
        int? DurationSeconds,
        string? FileType
    );

    public record ContributeMetadataResponseDto(
        bool FingerprintChanged,
        bool TagMismatchDetected,
        bool RematchQueued
    );

    public record ExternalIdDto(string Source, string ExternalId);

    /// <summary>Local file data discovered by the File Scanner plugin.</summary>
    public record FileScannerMetaDto(
        string? FilePath,
        string? LocalPosterPath,
        DateTime? ImportedAt = null,
        /// <summary>Size+modified-time fingerprint (see FileIdentityJson) — changes when the underlying file changes.</summary>
        string? Fingerprint = null,
        long? FileSizeBytes = null,
        DateTime? FileModifiedUtc = null,
        int? BitrateKbps = null,
        int? SampleRateHz = null,
        int? DurationSeconds = null,
        string? FileType = null
    );

    public record RefreshLogDto(
        string ProviderName,
        DateTime RefreshedAt,
        bool Succeeded,
        string? ErrorMessage
    );

    public record AncestorDto(int Id, string Name);

    public record MediaItemDto(
        int Id,
        int MediaTypeId,
        string MediaTypeName,
        int? ParentId,
        string Name,
        int? Year,
        string? Overview,
        string? PosterUrl,
        int? RuntimeMinutes,
        int HierarchyLevel,
        int? Number,
        DateTime CreatedAt,
        DateTime UpdatedAt,
        List<ExternalIdDto> ExternalIds,
        FileScannerMetaDto? FileScannerMeta = null,
        /// <summary>
        /// All plugin metadata keyed by full plugin ID (e.g. "chronicle.plugin.tmdb",
        /// "chronicle.plugin.musicbrainz"). Values are raw JSON so any plugin's data
        /// passes through without the API needing to know the shape of each plugin's metadata.
        /// </summary>
        Dictionary<string, JsonElement>? PluginMetadata = null,
        List<RefreshLogDto>? RefreshLogs = null,
        List<AncestorDto>? Ancestors = null,
        /// <summary>
        /// Enrichment attempt status per plugin, keyed by plugin ID.
        /// Present even when PluginMetadata has no entry for that plugin (e.g. NotFound).
        /// Values: "Pending", "Completed", "NotFound", "Failed", "Exhausted".
        /// </summary>
        Dictionary<string, string>? EnrichmentStatuses = null,
        /// <summary>
        /// The canonical internal name of the media type (e.g. "tv", "movies", "music").
        /// Used for plugin compatibility checks. Distinct from <see cref="MediaTypeName"/>
        /// which carries the user-facing display name (e.g. "TV Shows").
        /// </summary>
        string? MediaTypeInternalName = null,
        /// <summary>How the file scanner groups this item's type ("audiobook" = one book per folder); the screens that treat such
        /// types differently read this rather than recognising the type's name.</summary>
        string? MediaTypeScanStrategy = null,
        /// <summary>
        /// True when this item or any of its descendants has an associated physical file
        /// (i.e. the fileScanner metadata key contains a non-empty filePaths array or a filePath string).
        /// </summary>
        bool HasPhysicalFile = false,
        /// <summary>
        /// True when this item or any leaf in its subtree lacks a physical file.
        /// Covers two cases: (1) purely metadata-only — no descendant has a file;
        /// (2) mixed state — at least one leaf has a file and at least one does not.
        /// Both cases indicate incomplete file coverage and warrant the cloud icon.
        /// </summary>
        bool HasMetadataOnly = false,
        /// <summary>
        /// Authoritative merged metadata resolved from the assignment config.
        /// Null when no enrichment has run or no assignment config exists for this media type.
        /// </summary>
        ResolvedMetadataDto? ResolvedMetadata = null,
        List<string>? Aliases = null,
        List<MergeHistoryDto>? MergeHistory = null,
        /// <summary>
        /// True when this is a Level 0 movies item that acts as a collection container
        /// (has at least one child movie). Used to distinguish collections from standalone movies.
        /// </summary>
        bool IsCollectionContainer = false,
        /// <summary>
        /// True when this movie was auto-created as a collection stub — i.e. it belongs to a
        /// collection but the user doesn't yet own it. Stubs are visible by default but can be
        /// hidden via the user's CreateCollectionStubs preference.
        /// </summary>
        bool IsStub = false,
        /// <summary>
        /// Manually-pinned artwork/field overrides, keyed by canonical field name (e.g.
        /// "poster_url") — the same vocabulary as IMetadataResolutionService.GetCanonicalFields().
        /// A pinned field always wins over the normal plugin-priority resolution walk until
        /// explicitly cleared. Absent/empty when nothing is pinned on this item.
        /// </summary>
        Dictionary<string, MediaOverrideDto>? Overrides = null,
        /// <summary>Promoted canonical fields for MediaTypeName == "people" -- null for every
        /// other media type. See MediaItem.BirthDate's own doc.</summary>
        DateTime? BirthDate = null,
        DateTime? DeathDate = null,
        /// <summary>
        /// Precise (possibly fractional) position within a book series -- see
        /// MediaItem.SeriesPosition's own doc. Null for every item other than a book placed in a
        /// series with a known Hardcover position.
        /// </summary>
        double? SeriesPosition = null,
        /// <summary>
        /// How many items sit directly under this one. Set only when listing an item's children, so the
        /// page can tell a series that holds books from a standalone book in the same list.
        /// </summary>
        int? ChildCount = null,
        /// <summary>
        /// Set only when listing an item's children, and only on a child that holds others (a season): how many leaf items
        /// (episodes, tracks) sit anywhere beneath it, and how many of those the signed-in user has finished. Lets the page
        /// show a season's watched progress without fetching every episode.
        /// </summary>
        int? LeafCount = null,
        int? WatchedLeafCount = null,
        /// <summary>
        /// For a plugin whose match was refused because a DIFFERENT item in Chronicle already holds that provider id
        /// (a genuine duplicate), keyed by full plugin ID: which item it is. Lets the page say "already in Chronicle as
        /// ..." with a link, instead of only reporting that nothing matched. Absent when no match was refused that way.
        /// </summary>
        Dictionary<string, EnrichmentConflictDto>? EnrichmentConflicts = null,
        /// <summary>
        /// The other record(s) holding the same real-world entity: an author's People record, or a person's author record(s)
        /// in the book/audiobook libraries. The page shows them together as one. Null when there is no unambiguous partner.
        /// </summary>
        List<LinkedItemDto>? LinkedItems = null,
        /// <summary>
        /// Every score the enabled plugins hold for this item, each in its source's own scale and style (detail endpoints only).
        /// Null when no plugin has one. See Chronicle.Services.Scores.ItemScores.
        /// </summary>
        List<ItemScoreDto>? Ratings = null
    );

    /// <summary>One score on an item's page: the source's own value and scale, how its site presents it, and who reported it.</summary>
    public record ItemScoreDto(
        string Key, string? Variant, string DisplayName, double Value, double Scale, string Display, string? Star,
        double Normalized, int? Votes, string? Url, string Source, string PluginId, string? Attribution, IReadOnlyList<string> AlsoFrom,
        string Look = "plain", string? Label = null, string? Shape = null, string? FontFamily = null, string? TextColor = null,
        IReadOnlyList<ScoreTierDto>? Tiers = null, string? LogoUrl = null, string? State = null, int? AverageOf = null);

    /// <summary>One tier of a source's colour scale (see ItemScoreDto.Tiers).</summary>
    public record ScoreTierDto(double Min, string Color, string? Track, string? Icon);

    /// <summary>A record that is the same real-world entity as the item it is attached to. See MediaItemDto.LinkedItems.</summary>
    public record LinkedItemDto(int ItemId, string Name, string MediaTypeName, bool IsPerson);

    /// <summary>The item that already holds a provider id a match was refused for. See MediaItemDto.EnrichmentConflicts.</summary>
    public record EnrichmentConflictDto(int ItemId, string ItemName, string MediaTypeName);

    /// <summary>One manually-pinned field override on a media item. See MediaItemDto.Overrides.</summary>
    public record MediaOverrideDto(
        string    Url,
        string?   SourcePluginId,
        string?   SourceType,
        DateTime  PinnedAt,
        int?      PinnedByUserId
    );

    /// <summary>Body for PUT /api/v1/media/{id}/overrides/{field}.</summary>
    public record SetMediaOverrideRequest(
        [Required] string Url,
        string? SourcePluginId = null,
        string? SourceType = null
    );

    /// <summary>One platform's hold on a title for the signed-in user. PlaytimeMinutes null = the platform does not say; 0 = owned, never started.</summary>
    public record MediaOwnershipDto(
        string Source, string Platform, int? PlaytimeMinutes, DateTime? LastPlayedAt, DateTime? AcquiredAt,
        bool OwnedViaSubscription, bool IsWishlist, List<string> Tags)
    {
        /// <summary>The platform's own id for this copy or wish ("release:R#instance"); with a copy, what tells two copies of one title apart.</summary>
        public string SourceId { get; init; } = "";
        /// <summary>What is particular to this copy (notes, condition, folder, fields), exactly as the platform gave it; null when none.</summary>
        public System.Text.Json.JsonElement? Details { get; init; }
        public DateTime? NotReportedSince { get; init; }
        public DateTime? WishEndedAt { get; init; }
    }

    public record MergeRequestDto(int TargetId, int WinnerId);

    public record DismissDuplicateDto(int ItemAId, int ItemBId);

    public record MergeHistoryDto(
        int      MergeId,
        int      LoserOriginalId,
        string   LoserName,
        DateTime MergedAt,
        int?     MergedByUserId
    );

    public record AddToLibraryRequestDto(
        [Required] int MediaItemId,
        string Status = "PlanToWatch"
    );

    public record UpdateLibraryRequestDto(
        string? Status,
        int? UserRating,
        string? Notes,
        /// <summary>True removes the rating. Needed because leaving <c>UserRating</c> out means "leave it as it is".</summary>
        bool ClearRating = false
    );

    public record ResetWatchProgressRequestDto(bool ApplyToAllUsers = false);

    public record SetWatchStateRequestDto(bool Watched);

    /// <summary>A media type as offered in pickers and used to word the interface for it (the action verb and the
    /// names of its hierarchy levels come from the type, never from its name).</summary>
    public record MediaTypeDto(int Id, string Name, string DisplayName, int HierarchyLevels,
        string InteractionVerb = "watched", string[]? HierarchyLabels = null, bool SupportsCollections = false,
        string? CastHeading = null, bool IsDefaultType = false, bool IsPersonType = false, string? ScanStrategy = null);

    /// <summary>Optional body for POST /api/v1/media/{id}/refresh/{pluginId}.</summary>
    public record PluginRefreshRequestDto(string? Input = null);

    public record LibraryEntryDto(
        int Id,
        int UserId,
        MediaItemDto MediaItem,
        string Status,
        int? UserRating,
        string? UserRatingSource,
        string? Notes,
        DateTime AddedAt,
        DateTime UpdatedAt,
        DateTime? StartedAt,
        DateTime? CompletedAt,
        double? ResumePositionPercent = null,
        /// <summary>
        /// When ResumePositionPercent was last set -- exposed so a client (Chronicle_Scrobbler's
        /// silent sync) can compare against its own device's local playback clock (Kodi's
        /// lastplayed) to decide which side of a resume-position conflict is actually newer,
        /// instead of blindly pushing one direction. Per-user request (2026-08-30): "if
        /// Chronicle's last watched status is older than Kodi's... Kodi should win... if
        /// Chronicle's data is more current than Kodi's, Chronicle's data should sync into Kodi."
        /// </summary>
        DateTime? ResumeUpdatedAt = null,
        /// <summary>
        /// The most recent scrobble's own progress percent, kept even after the item is marked
        /// Completed (unlike ResumePositionPercent, which is cleared then) -- purely
        /// informational, e.g. a poster's progress bar showing the actual percent someone
        /// stopped at (96%) rather than always reading 100% for anything Completed. Null only
        /// when the item has never been scrobbled at all.
        /// </summary>
        double? LastKnownProgressPercent = null,
        /// <summary>Times the caller has watched this item since its last reset. Only filled by the
        /// single-item by-media lookup (a count per row would be an N+1 on list endpoints).</summary>
        int? PlayCount = null
    );

    public record NuclearResetRequestDto(string ConfirmationToken);

    /// <summary>
    /// Authoritative merged metadata resolved by walking each field's plugin priority list.
    /// The first non-empty value from the highest-priority plugin wins for each field.
    /// Fields absent here mean no plugin provided a value.
    /// Intended for external applications consuming Chronicle as a metadata source.
    /// </summary>
    public record ResolvedMetadataDto(
        string?        Title,
        string?        Overview,
        int?           Year,
        string?        PosterUrl,
        string?        BackdropUrl,
        int?           RuntimeMinutes,
        double?        Rating,
        List<string>?  Genres,
        List<CastMemberDto>? Cast,
        List<CrewMemberDto>? Crew,
        List<string>?  Tags,
        // Music-relevant fields — see MetadataResolutionService.FieldMap's aliased entries.
        string?        Composer = null,
        string?        Label = null,
        double?        Bpm = null,
        string?        Mood = null,
        string?        Language = null,
        string?        Isrc = null,
        // Supplementary artwork fields (e.g. from Fanart.tv) — already computed by
        // MetadataResolutionService.FieldMap but not previously exposed here. Added
        // for external art-sync consumers (e.g. Chronicle_Scrobbler's Chronicle -> Kodi
        // art push) that want more than just poster/backdrop.
        string?        LogoUrl = null,
        string?        BannerUrl = null,
        string?        ClearartUrl = null,
        string?        DiscUrl = null,
        string?        CharacterArtUrl = null,
        string?        ThumbUrl = null
    );
}
