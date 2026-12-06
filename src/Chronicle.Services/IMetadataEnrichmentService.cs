using Chronicle.Core.Models;

namespace Chronicle.Services;

public enum ResetScope { Single, AllFailed, AllExhausted, AllNotFound, AllSkipped, AllAuthFailed, AllForPlugin }

public enum EnrichmentMode
{
    /// <summary>Skip items already Completed — background task behaviour.</summary>
    FillGaps,
    /// <summary>Always re-fetch — user-triggered refresh behaviour.</summary>
    Force
}

public record EnrichmentOptions(
    EnrichmentMode Mode,
    /// <summary>Fix Match: user-supplied external ID. Bypasses scoring entirely.</summary>
    string?        IdOverride = null,
    /// <summary>When true, recurse into direct children after enriching self.</summary>
    bool           Cascade    = true
);

public interface IMetadataEnrichmentService
{
    // ── Main entry points — all callers use one of these ─────────────────────

    /// <summary>Enrich one item for one plugin, then optionally cascade to children.</summary>
    Task EnrichItemAsync(int mediaItemId, string pluginId,
                         EnrichmentOptions options, CancellationToken ct = default);

    /// <summary>Enrich one item across ALL applicable plugins (e.g. "Refresh All").</summary>
    Task EnrichItemAsync(int mediaItemId,
                         EnrichmentOptions options, CancellationToken ct = default);

    /// <summary>
    /// Lays what a provider's record group adds to an item (see <c>IProviderRecordSource.ComposeAsync</c>) over the item's stored result
    /// for that plugin, then resolves fields and credits as an ordinary enrichment does.
    /// </summary>
    Task ApplyContributionAsync(int mediaItemId, string pluginId, Chronicle.Plugins.Models.MediaMetadata partial, CancellationToken ct = default);

    /// <summary>Returns the enrichment row per plugin for a given item.</summary>
    Task<IReadOnlyList<EnrichmentRecord>> GetEnrichmentRecordsAsync(
        int mediaItemId, CancellationToken ct = default);

    // ── Background / batch operations ─────────────────────────────────────────

    /// <summary>Run enrichment for all pending/retryable items for a specific plugin.</summary>
    Task EnrichPendingAsync(string pluginId, CancellationToken ct = default);

    /// <summary>Force-refresh all library root items for a specific plugin (cascade=true).
    /// Replaces the old MetadataRefreshService.RefreshForPluginAsync.</summary>
    Task ResyncAllForPluginAsync(string pluginId, CancellationToken ct = default);

    /// <summary>Run enrichment for all registered plugins.</summary>
    Task EnrichAllAsync(CancellationToken ct = default);

    /// <summary>Reset enrichment status rows.</summary>
    Task ResetAsync(string pluginId, ResetScope scope, int? mediaItemId = null, CancellationToken ct = default);

    /// <summary>Mark a specific item as skipped for a plugin.</summary>
    Task SkipAsync(int mediaItemId, string pluginId, CancellationToken ct = default);

    /// <summary>
    /// One-time data migration: creates <c>media_enrichment</c> rows (Status=Completed)
    /// for every library item that has a <c>media_external_ids</c> entry but no existing
    /// enrichment row. Safe to call on every startup — items already having rows are skipped.
    /// Repairs the gap left by dropping the old enrichment tables without migrating data.
    /// </summary>
    Task SeedEnrichmentRowsFromExternalIdsAsync(CancellationToken ct = default);

    /// <summary>Get enrichment statistics per plugin.</summary>
    Task<IReadOnlyList<EnrichmentStats>> GetStatsAsync(CancellationToken ct = default);

    /// <summary>Get paginated enrichment items for a plugin, with optional status/search filters.</summary>
    Task<PagedEnrichmentItems> GetItemsAsync(
        string pluginId,
        string? status,
        int page,
        int pageSize,
        string? search,
        CancellationToken ct);
}

public record EnrichmentRecord(
    string           PluginId,
    string?          ExternalId,
    EnrichmentStatus Status,
    DateTime?        LastCompletedAt,
    string?          ErrorMessage,
    string?          DiagnosticsJson
);

public record EnrichmentStats(
    string PluginId,
    string PluginName,
    int Pending,
    int Completed,
    int Failed,
    int Exhausted,
    int NotFound,
    int Skipped,
    int AuthFailed = 0,
    // Set when the plugin's files changed on disk without approval, so it was not loaded and cannot enrich anything
    // until an administrator approves them (Plugins page). The counts above are then only what it did earlier.
    DateTime? IntegrityBlockedAt = null,
    // True while an enrichment pass for this plugin is in flight, whoever started it (its scheduled task, the
    // end of a scan or sync, the Run button). The scheduled task reports only the passes it started itself.
    bool IsRunning = false
);
