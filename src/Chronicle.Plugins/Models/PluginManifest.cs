using System.Text.Json.Serialization;

namespace Chronicle.Plugins.Models;

/// <summary>
/// Describes a plugin. Loaded from <c>manifest.json</c> alongside the plugin DLL.
/// Plugin authors must ship a <c>manifest.json</c> next to their DLL.
/// </summary>
public class PluginManifest
{
    /// <summary>Unique reverse-domain identifier, e.g. "chronicle.plugin.tmdb".</summary>
    [JsonPropertyName("plugin_id")]
    public string PluginId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>Minimum Chronicle version required to run this plugin.</summary>
    [JsonPropertyName("min_chronicle_version")]
    public string MinChronicleVersion { get; set; } = "1.0.0";

    /// <summary>
    /// How many seconds Chronicle lets ONE call into this plugin run before it gives up on it. Optional; absent or 25 or less means
    /// the host's default of 25 seconds. For a source that must be asked many times, at a pace its service allows, to describe one item
    /// completely (MusicBrainz: one request a second, a thousand release groups behind one artist), so that the complete answer can
    /// finish instead of being cut off and lost. Capped at 24 hours. A host older than this field ignores it (and keeps 25 seconds).
    /// </summary>
    /// <summary>Keys of this plugin's settings that tie it to ONE person's account at the service (a personal access token). A plugin
    /// that declares any belongs to the administrator who saved them: only that person's library is read or written with it, and other
    /// administrators see the values masked. Optional; absent means the plugin holds no personal account.</summary>
    [JsonPropertyName("account_settings")]
    public List<string>? AccountSettings { get; set; }

    [JsonPropertyName("call_timeout_seconds")]
    public int? CallTimeoutSeconds { get; set; }

    /// <summary>
    /// Names of the media types this plugin handles (for example "movies", "tv", "music"), so the plugin catalog can be
    /// filtered to "plugins for this type". Optional; a plugin without it is listed under the tags it was catalogued with.
    /// </summary>
    [JsonPropertyName("supported_media_types")]
    public List<string>? SupportedMediaTypes { get; set; }

    /// <summary>
    /// Fully-qualified type name of the class implementing one of the plugin interfaces.
    /// e.g. "Chronicle.Plugins.TMDB.TMDBMetadataProvider"
    /// </summary>
    [JsonPropertyName("entry_type")]
    public string EntryType { get; set; } = string.Empty;

    /// <summary>
    /// URL of the plugin's icon (typically the favicon of the service's website).
    /// Chronicle's UI displays this icon on the Plugins page. Optional.
    /// Example: "https://trakt.tv/favicon.ico"
    /// </summary>
    [JsonPropertyName("iconUrl")]
    public string? IconUrl { get; set; }

    /// <summary>
    /// Hex accent colour for Chronicle's light-mode UI (e.g. "#BA478F").
    /// Used as the task card border and tinted background on the Background Tasks page.
    /// Falls back to Chronicle's default accent if absent.
    /// </summary>
    [JsonPropertyName("brandColorLight")]
    public string? BrandColorLight { get; set; }

    /// <summary>
    /// Hex accent colour for Chronicle's dark-mode UI (e.g. "#CF6BAA").
    /// Provide a colour that is visible on a dark background.
    /// Falls back to Chronicle's default accent if absent.
    /// </summary>
    [JsonPropertyName("brandColorDark")]
    public string? BrandColorDark { get; set; }

    /// <summary>
    /// Short hint shown in the Fix Match panel explaining what the user should enter.
    /// Example: "Enter a TMDB ID (e.g. 550), typed ID (movie:550 · tv:1396), or URL"
    /// Optional — falls back to "Enter an ID or URL to search {Name}" if absent.
    /// </summary>
    [JsonPropertyName("fixMatchHint")]
    public string? FixMatchHint { get; set; }

    /// <summary>
    /// How to turn this plugin's stored external id into the web page it resolved to, so a person can open it and look.
    /// Rules are tried in order; the first whose <see cref="PluginSourceUrlRule.Match"/> regex matches the id wins, and its
    /// <see cref="PluginSourceUrlRule.Url"/> has $0 (whole id) and $1..$n (capture groups) substituted. Optional; with none,
    /// the card simply has no link. Example: { "match": "^movie:(\d+)", "url": "https://www.themoviedb.org/movie/$1" }.
    /// </summary>
    [JsonPropertyName("sourceUrls")]
    public List<PluginSourceUrlRule>? SourceUrls { get; set; }

    /// <summary>
    /// The scores this plugin's source has and how that source presents them, so the detail page can show each in the source's
    /// own terms (IMDb "8.2/10", TMDB "80%"). Optional. A plugin that sets only the plain <c>rating</c> field shows no score unless
    /// it declares a source here, because a bare number of unknown scale is never shown. See docs/PLUGIN_DEVELOPMENT_GUIDE.md.
    /// </summary>
    [JsonPropertyName("rating_sources")]
    public List<PluginRatingSource>? RatingSources { get; set; }

    /// <summary>
    /// Background tasks this plugin wants Chronicle to schedule.
    /// Omit entirely if the plugin has no scheduled work.
    /// </summary>
    [JsonPropertyName("background_tasks")]
    public List<PluginTaskManifest>? BackgroundTasks { get; set; }

    /// <summary>
    /// How many enrichment items MetadataEnrichmentService.EnrichPendingAsync may process
    /// concurrently for this plugin, each on its own DB scope. Defaults to 1 (today's
    /// existing strictly-sequential behaviour) -- a plugin only needs to raise this if it has
    /// no rate limiter of its own AND its upstream API can genuinely take concurrent requests
    /// (e.g. TMDB, which has no self-imposed throttle at all). Raising this for a plugin that
    /// already enforces its own request-interval limiter (e.g. Wikipedia's WikipediaRateLimiter,
    /// a single shared gate) buys nothing -- every concurrent worker just queues up behind that
    /// same gate, so such plugins should leave this at the default rather than set it. Per-user
    /// request (2026-08-30): "is it possible to have multiple instances or threads working
    /// against each one?" -- yes, but only worth it where the plugin itself declares it's safe.
    /// </summary>
    [JsonPropertyName("max_enrichment_concurrency")]
    public int MaxEnrichmentConcurrency { get; set; } = 1;
}

/// <summary>One id-pattern to web-address rule of a plugin manifest's <c>sourceUrls</c>.</summary>
public class PluginSourceUrlRule
{
    /// <summary>Regular expression tested against the stored external id.</summary>
    [JsonPropertyName("match")]
    public string Match { get; set; } = string.Empty;

    /// <summary>Address template; $0 is the whole id, $1..$n are the regex's capture groups.</summary>
    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;
}

/// <summary>One score a plugin's source has, and how its own site presents it (manifest <c>rating_sources</c>).</summary>
public class PluginRatingSource
{
    /// <summary>What is measured: "imdb", "tmdb", "metacritic"... The same key from several plugins is one measurement.</summary>
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    /// <summary>Second score from the same source ("critics" / "audience"); absent for a source with one score.</summary>
    [JsonPropertyName("variant")]
    public string? Variant { get; set; }

    /// <summary>Name shown for the source; defaults to the key.</summary>
    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }

    /// <summary>True when the plugin's plain <c>rating</c> field is this source's score (default: the first entry is).</summary>
    [JsonPropertyName("plain_rating")]
    public bool PlainRating { get; set; }

    /// <summary>The scale the plugin <i>stores</i> its plain <c>rating</c> in (default 10).</summary>
    [JsonPropertyName("stored_scale")]
    public double StoredScale { get; set; } = 10;

    /// <summary>The scale the source's own site shows (default 10).</summary>
    [JsonPropertyName("scale")]
    public double Scale { get; set; } = 10;

    /// <summary>"outOf" (default, 8.2/10) or "percent" (80%).</summary>
    [JsonPropertyName("display")]
    public string Display { get; set; } = "outOf";

    /// <summary>Name of the field in the plugin's <c>extendedData</c> holding the number of ratings behind the plain <c>rating</c>
    /// (for example "ratings_count"); lets the page show a vote count for data already stored. Optional.</summary>
    [JsonPropertyName("votes_field")]
    public string? VotesField { get; set; }

    /// <summary>"single" or "row" only when the source's own site shows stars; absent means no star.</summary>
    [JsonPropertyName("star")]
    public string? Star { get; set; }

    /// <summary>A sentence the source's terms require near its scores.</summary>
    [JsonPropertyName("attribution")]
    public string? Attribution { get; set; }

    /// <summary>How the source's own site draws the score: "plain" (default), "star-text", "ring", "icon-percent" or "badge". Any other
    /// value is treated as plain. The host owns the renderers; a manifest only picks one.</summary>
    [JsonPropertyName("look")]
    public string? Look { get; set; }

    /// <summary>The name the source's site gives this score ("Tomatometer", "Metascore"); shown beside it. Optional.</summary>
    [JsonPropertyName("label")]
    public string? Label { get; set; }

    /// <summary>"square" (default) or "circle" for a <c>badge</c> look.</summary>
    [JsonPropertyName("shape")]
    public string? Shape { get; set; }

    /// <summary>One of the open-licence faces the host knows ("Roboto", "Source Sans 3", "Libre Franklin", "Nunito Sans"); anything else is ignored.
    /// A manifest cannot supply a font file or address.</summary>
    [JsonPropertyName("font_family")]
    public string? FontFamily { get; set; }

    /// <summary>Text colour on a <c>badge</c> (a CSS hex colour); optional.</summary>
    [JsonPropertyName("text_color")]
    public string? TextColor { get; set; }

    /// <summary>The source's own logo (an SVG or raster image on its site, or a data: URI). The host fetches and caches it; the browser never does.</summary>
    [JsonPropertyName("logo_url")]
    public string? LogoUrl { get; set; }

    /// <summary>Colour (and state icon) chosen by the score's normalized value 0-100: the entry with the highest <c>min</c> not above it wins.</summary>
    [JsonPropertyName("thresholds")]
    public List<PluginScoreThreshold>? Thresholds { get; set; }
}

/// <summary>One tier of a source's colour scale: from <c>Min</c> (against the normalized 0-100 value) upward.</summary>
public class PluginScoreThreshold
{
    [JsonPropertyName("min")]
    public double Min { get; set; }

    /// <summary>A CSS hex colour (#rgb, #rrggbb or #rrggbbaa); anything else drops the tier.</summary>
    [JsonPropertyName("color")]
    public string? Color { get; set; }

    /// <summary>The unfilled part of a <c>ring</c>, a hex colour; optional.</summary>
    [JsonPropertyName("track")]
    public string? Track { get; set; }

    /// <summary>A state icon the host draws: "fresh", "rotten", "certified", "bucket-full", "bucket-tipped"; anything else is no icon.</summary>
    [JsonPropertyName("icon")]
    public string? Icon { get; set; }
}
