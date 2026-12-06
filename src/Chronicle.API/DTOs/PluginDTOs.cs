using System.ComponentModel.DataAnnotations;

namespace Chronicle.API.DTOs;

public record PluginDto(
    int Id,
    string PluginId,
    string Name,
    string Version,
    string Author,
    string? Description,
    bool IsEnabled,
    DateTime InstalledAt,
    DateTime UpdatedAt,
    /// <summary>
    /// Favicon/icon URL from the plugin's manifest.json.
    /// Null when the plugin is not currently loaded or has no iconUrl set.
    /// </summary>
    string? IconUrl = null,
    /// <summary>
    /// Short hint shown in the Fix Match panel. From manifest fixMatchHint.
    /// Null when the plugin has no fixMatchHint in its manifest.
    /// </summary>
    string? FixMatchHint = null,
    /// <summary>
    /// Media type names this plugin can enrich (e.g. ["TV", "Movies"]).
    /// Empty list means the plugin is not loaded or has no providers.
    /// </summary>
    IReadOnlyList<string>? SupportedMediaTypes = null,
    /// <summary>
    /// Newer version found by the last scheduled update check (PluginUpdateCheckService),
    /// or null when none is available. Drives the "Update available" badge.
    /// </summary>
    string? LatestVersionAvailable = null,
    DateTime? UpdateCheckedAt = null,
    /// <summary>First 12 characters of the hash of the plugin's files (what Chronicle will accept on load).</summary>
    string? FilesHash = null,
    string? PreviousFilesHash = null,
    DateTime? FilesChangedAt = null,
    /// <summary>Set when the plugin was not loaded because its files changed without Chronicle being told.</summary>
    DateTime? IntegrityBlockedAt = null,
    /// <summary>
    /// The plugin's id-pattern to source-page rules (manifest sourceUrls); lets the web UI link each result to the page it
    /// resolved to. Null when the plugin is not loaded or declares none.
    /// </summary>
    IReadOnlyList<PluginSourceUrlDto>? SourceUrls = null,
    /// <summary>Setting keys the plugin ties to one person's account (manifest account_settings). Null or empty when it holds no personal account.</summary>
    IReadOnlyList<string>? AccountSettings = null
);

public record PluginSourceUrlDto(string Match, string Url);

public record InstallPluginRequest(
    [Required] string DllPath
);

public record UpdatePluginSettingsRequest(
    [Required] Dictionary<string, string> Settings
);

/// <param name="Healthy">Whether the plugin passed its health check.</param>
/// <param name="FailureReason">Human-readable reason the check failed. Null when healthy.</param>
/// <param name="IsCritical">
/// True = unexpected failure (red badge). False = configuration/auth issue (yellow badge).
/// </param>
public record PluginHealthDto(bool? Healthy, string? FailureReason = null, bool IsCritical = true);

// PluginCatalogEntry moved to Chronicle.Core.Models (2026-09-04) so the Services-layer
// scheduled update-check task can share the same catalog data as this API's own
// catalog/install endpoints -- see Chronicle.Services.Plugins.PluginCatalog.

/// <summary>Where the plugin catalog list is read from and whether that worked.</summary>
public record CatalogSourceDto(string Source, bool UsingFallback, DateTime FetchedAtUtc, string? Error, int PluginCount);
