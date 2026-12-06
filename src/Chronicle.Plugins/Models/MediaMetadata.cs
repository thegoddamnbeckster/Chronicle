using System.Text.Json;
using System.Text.Json.Serialization;

namespace Chronicle.Plugins.Models;

/// <summary>
/// The enriched metadata returned by a metadata provider after a search or id lookup.
/// All fields are optional — providers populate only what they support.
/// </summary>
public class MediaMetadata
{
    // ── Identity ──────────────────────────────────────────────────────────────

    /// <summary>External ID in the provider's own namespace (e.g. TMDB id "550").</summary>
    public string ExternalId { get; set; } = string.Empty;

    /// <summary>Source identifier matching the provider (e.g. "tmdb", "musicbrainz").</summary>
    public string Source { get; set; } = string.Empty;

    // ── Core fields ───────────────────────────────────────────────────────────

    public string Title { get; set; } = string.Empty;
    public string? Overview { get; set; }
    public int? Year { get; set; }
    /// <summary>
    /// The web page this result is, when the provider can say so directly (a slug-based address no id pattern can rebuild).
    /// The UI offers it as "open on the provider's site"; absent, a rule in the plugin's manifest may build one from the id.
    /// </summary>
    public string? SourceUrl { get; set; }
    public string? PosterUrl { get; set; }
    public string? BackdropUrl { get; set; }
    public int? RuntimeMinutes { get; set; }

    // ── Artwork fields (supplementary providers e.g. Fanart.tv) ──────────────

    /// <summary>Transparent PNG logo (HD: ~800×310, SD: ~400×155).</summary>
    public string? LogoUrl { get; set; }
    /// <summary>Wide banner image (~1000×185).</summary>
    public string? BannerUrl { get; set; }
    /// <summary>Landscape thumb / still (~1000×562).</summary>
    public string? ThumbUrl { get; set; }
    /// <summary>Transparent character/person art PNG.</summary>
    public string? ClearartUrl { get; set; }
    /// <summary>Circular disc / CD art image (~1000×1000).</summary>
    public string? DiscUrl { get; set; }
    /// <summary>Character art PNG (TV shows, ~512×512).</summary>
    public string? CharacterArtUrl { get; set; }

    // ── Extended fields stored in MetadataJson ────────────────────────────────

    public List<string> Genres { get; set; } = [];
    public List<CastMember> Cast { get; set; } = [];
    /// <summary>Every non-actor credit the provider supplies (director, writer, producer,
    /// executive producer, composer, etc.) -- not just directors. Job is null when the
    /// provider doesn't break its credits down by title.</summary>
    public List<CrewMember> Crew { get; set; } = [];
    public double? Rating { get; set; }

    /// <summary>Community/folksonomy tags beyond the curated Genres list (e.g. MusicBrainz tags).</summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// Alternate names for this item — pen names, name variants, alias titles.
    /// Populated primarily for author-level items (e.g. "K. J. Parker" → "Tom Holt").
    /// Stored in metadata_json; the enrichment service uses these as additional search
    /// terms when attempting to find a match for items that share this name.
    /// </summary>
    public List<string> AlternateNames { get; set; } = [];

    /// <summary>
    /// All images returned by the provider beyond the primary PosterUrl/BackdropUrl
    /// (e.g. back cover, booklet, CD tray, episode stills).
    /// </summary>
    public List<AdditionalImage> AdditionalImages { get; set; } = [];

    /// <summary>
    /// Provider-specific structured data that doesn't map to any generic field above
    /// (e.g. track listings, label info, composer credits, ISRCs).
    /// Stored as a raw JSON element to preserve fidelity without boxing overhead.
    /// Null when the provider has nothing extra to store.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ExtendedData { get; set; }

    // ── Place in the hierarchy ────────────────────────────────────────────────

    /// <summary>
    /// The items this one sits beneath, top first: a book's author and, when it has one, its series; an album's artist; a track's
    /// artist and album. Empty for a top-level item (an artist, an author, a show, a film) and for a provider that does not know.
    /// Chronicle files an item added by hand under these, so a book never lands without its author. The item's own level is the
    /// number of entries here.
    /// </summary>
    public List<ProviderAncestor> Lineage { get; set; } = [];

    // ── Records (only for a provider that implements IProviderRecordSource) ────

    /// <summary>Records this call fetched that belong in Chronicle's record store, not in item metadata. Chronicle saves them and
    /// removes them before the result is stored; they are never part of an item's metadata.</summary>
    [JsonIgnore]
    public List<ProviderRecord>? Records { get; set; }

    /// <summary>Further records this call only learned the keys of; Chronicle queues them for the background fetch.</summary>
    [JsonIgnore]
    public List<RecordRef>? RecordRefs { get; set; }

    // ── Search-mode fields (populated when returning a list of results) ────────

    /// <summary>Multiple results returned from a search query. Null when serializing a single item to avoid circular references.</summary>
    public List<MediaMetadata>? Results { get; set; } = [];

    /// <summary>Total number of results available (for pagination display).</summary>
    public int TotalResults { get; set; }
}

/// <summary>An actor credit: the performer's real name and, when the provider supplies it, the
/// character/role they played. Role is null for providers that don't carry that data (e.g. band
/// members from MusicBrainz). ExternalPersonId/ProfileImageUrl are optional trailing fields (see
/// docs/plans/2026-08-28-people-section-design.md Section 2) -- existing positional-record
/// construction in every plugin still compiles unchanged; only plugins updated to thread through
/// a provider's own person id/photo (e.g. TMDB's cast.id/profile_path) populate them.
/// ExternalPersonId convention: "{source}:{id}", e.g. "tmdb:287" -- what
/// PersonResolutionService keys dedup on.</summary>
public record CastMember(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("role")] string? Role = null,
    [property: JsonPropertyName("externalPersonId")] string? ExternalPersonId = null,
    [property: JsonPropertyName("profileImageUrl")] string? ProfileImageUrl = null);

/// <summary>A non-actor credit: the person's real name and, when the provider breaks
/// credits down by title, their job (Director, Writer, Producer, Executive Producer,
/// Composer, etc.). Job is null when the provider only supplies a flat name list.
/// ExternalPersonId/ProfileImageUrl -- see CastMember's own doc for the same fields.</summary>
public record CrewMember(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("job")]  string? Job = null,
    [property: JsonPropertyName("externalPersonId")] string? ExternalPersonId = null,
    [property: JsonPropertyName("profileImageUrl")] string? ProfileImageUrl = null);

/// <summary>
/// One episode as returned by <see cref="IMetadataProvider.GetEpisodeListAsync"/> --
/// deliberately minimal (just enough to build a local Episode item and match it against
/// a file Kodi found by season/episode number), not the full <see cref="MediaMetadata"/>
/// shape a per-episode <c>GetByIdAsync</c> call would return.
/// </summary>
public record ProviderEpisodeSummary(
    int EpisodeNumber,
    string Title,
    string? Overview = null,
    string? StillUrl = null,
    string? AirDate = null);

/// <summary>One level of a <see cref="MediaMetadata.Lineage"/>: the provider's own name for it and, when it has one, its id.</summary>
public record ProviderAncestor(string Name, string? ExternalId = null);

/// <summary>
/// One item beneath another, as returned by <see cref="IMetadataProvider.GetChildrenAsync"/>. <c>Number</c> is its position
/// (episode, track, season or series number); <c>ExternalId</c> is the provider's id for the child when it can be asked
/// about in turn (an album's id, a series' id), null for a leaf such as a track.
/// </summary>
public record ProviderChild(
    string Title,
    int? Number = null,
    string? ExternalId = null,
    int? Year = null,
    string? Overview = null,
    string? PosterUrl = null,
    int? RuntimeMinutes = null,
    double? SeriesPosition = null);

/// <summary>
/// One title a person is credited on, as reported by a provider's own filmography (see
/// <see cref="IMetadataProvider.GetPersonCreditsAsync"/>). <c>ExternalId</c> is the provider's id for
/// the title in the same form the provider uses on titles (e.g. "movie:603"), so it can be matched to
/// a title already in the library. <c>Role</c> is "Actor" for acting, else the crew job.
/// </summary>
public record ProviderPersonCredit(
    string Source,
    string ExternalId,
    string MediaType,
    string Title,
    int? Year,
    string? PosterUrl,
    string Role,
    string? CharacterName = null);

/// <summary>A single additional image from a metadata provider (back cover, booklet, still, etc.).</summary>
public class AdditionalImage
{
    /// <summary>Full-resolution image URL.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Image type label as reported by the provider (e.g. "Front", "Back", "Booklet",
    /// "Medium", "Spine", "Obi", "Tray", "Watermark", "Raw/Unedited").
    /// </summary>
    public string? Type { get; set; }

    /// <summary>Thumbnail URL (typically ~500 px) for fast preview rendering.</summary>
    public string? ThumbnailUrl { get; set; }
}
