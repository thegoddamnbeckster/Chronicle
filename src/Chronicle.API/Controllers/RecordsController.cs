using System.Security.Claims;
using System.Text.Json;
using Chronicle.API.DTOs;
using Chronicle.Core.Helpers;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Services.ProviderRecords;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Chronicle.API.Controllers;

/// <summary>
/// The records a provider plugin holds about an item (every pressing of an album, its labels, ...), kept as the provider sent them.
/// A record obtained with one person's credential is shown to that person only. Records whose kind begins with "_" are Chronicle's own
/// working copies and are never listed.
/// </summary>
[ApiController]
[Authorize]
public class RecordsController(ChronicleDbContext db) : ControllerBase
{
    private int? CurrentUserId => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public sealed record RecordRow(int Id, string PluginId, string Key, string Kind, string? Title, string? Url, string State,
        DateTime? FetchedAt, DateTime? GoneAt, DateTime? DelistedAt, JsonElement? Summary);

    public sealed record RecordPage(IReadOnlyList<RecordRow> Items, int Total, int Page, int PageSize);

    [HttpGet("api/v1/media/{id:int}/records")]
    public async Task<IActionResult> ForItem(int id, [FromQuery] string? plugin, [FromQuery] string? kind, [FromQuery] string? q,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50, CancellationToken ct = default)
    {
        pageSize = Math.Clamp(pageSize, 1, 200);
        page = Math.Max(1, page);

        var ids = await db.MediaExternalIds.AsNoTracking().Where(e => e.MediaItemId == id).Select(e => new { e.Source, e.ExternalId }).ToListAsync(ct);
        if (ids.Count == 0 && !await db.MediaItems.AnyAsync(m => m.Id == id, ct))
            return NotFound(ApiResponse<object>.Fail("MEDIA_NOT_FOUND", "No such item."));
        var keys = ids.Select(i => i.ExternalId).ToList();
        if (keys.Count == 0) return Ok(ApiResponse<RecordPage>.Ok(new RecordPage([], 0, page, pageSize)));

        var user = CurrentUserId;
        var shared = await db.ProviderRecordGroups.AsNoTracking().Where(g => g.SubjectKey != null && keys.Contains(g.SubjectKey) && g.SharedKeysJson != null)
            .Select(g => new { g.PluginId, g.SharedKeysJson }).ToListAsync(ct);
        var sharedKeys = shared.SelectMany(g => JsonSerializer.Deserialize<List<string>>(g.SharedKeysJson!) ?? []).Distinct().ToList();

        var query = db.ProviderRecords.AsNoTracking()
            .Where(r => !r.Kind.StartsWith("_") && (r.OwnerUserId == null || r.OwnerUserId == user)
                        && ((r.SubjectKey != null && keys.Contains(r.SubjectKey)) || sharedKeys.Contains(r.Key)));
        if (!string.IsNullOrWhiteSpace(plugin)) query = query.Where(r => r.PluginId == plugin);
        if (!string.IsNullOrWhiteSpace(kind)) query = query.Where(r => r.Kind == kind);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(r => (r.SearchText != null && r.SearchText.Contains(term)) || (r.Title != null && r.Title.Contains(term)) || r.Key.Contains(term));
        }

        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(r => r.Kind).ThenBy(r => r.Title).ThenBy(r => r.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return Ok(ApiResponse<RecordPage>.Ok(new RecordPage(rows.Select(ToRow).ToList(), total, page, pageSize)));
    }

    [HttpGet("api/v1/records/{id:int}")]
    public async Task<IActionResult> Get(int id, CancellationToken ct)
    {
        var row = await VisibleAsync(id, ct);
        if (row is null) return NotFound(ApiResponse<object>.Fail("RECORD_NOT_FOUND", "No such record."));
        var store = new ProviderRecordStore(db);
        var content = await store.ReadLatestAsync(id, ct);
        var versions = await db.ProviderRecordVersions.AsNoTracking().Where(v => v.RecordId == id)
            .OrderByDescending(v => v.FetchedAt).Select(v => new { v.Id, v.FetchedAt, v.ContentHash }).ToListAsync(ct);
        return Ok(ApiResponse<object>.Ok(new { record = ToRow(row), content = ParseOrNull(content), versions }));
    }

    [HttpGet("api/v1/records/{id:int}/versions/{versionId:int}")]
    public async Task<IActionResult> GetVersion(int id, int versionId, CancellationToken ct)
    {
        if (await VisibleAsync(id, ct) is null) return NotFound(ApiResponse<object>.Fail("RECORD_NOT_FOUND", "No such record."));
        var version = await db.ProviderRecordVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId && v.RecordId == id, ct);
        if (version is null) return NotFound(ApiResponse<object>.Fail("VERSION_NOT_FOUND", "No such version."));
        return Ok(ApiResponse<object>.Ok(new { id = version.Id, fetchedAt = version.FetchedAt, content = ParseOrNull(ProviderRecordStore.Decompress(version.Content)) }));
    }

    public sealed record StateCount(string PluginId, string State, int Count);

    /// <summary>What each plugin's record job holds, for the Enrichment page.</summary>
    [HttpGet("api/v1/records/summary")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Summary(CancellationToken ct)
    {
        var records = await db.ProviderRecords.AsNoTracking().Where(r => !r.Kind.StartsWith("_"))
            .GroupBy(r => new { r.PluginId, r.State }).Select(g => new StateCount(g.Key.PluginId, g.Key.State, g.Count())).ToListAsync(ct);
        var groups = await db.ProviderRecordGroups.AsNoTracking()
            .GroupBy(g => new { g.PluginId, g.State }).Select(g => new StateCount(g.Key.PluginId, g.Key.State, g.Count())).ToListAsync(ct);
        var failedGroups = await db.ProviderRecordGroups.AsNoTracking().Where(g => g.State == ProviderGroupState.Failed)
            .OrderBy(g => g.Id).Take(50).Select(g => new { g.PluginId, g.GroupKey, g.LastError }).ToListAsync(ct);
        return Ok(ApiResponse<object>.Ok(new { records, groups, failedGroups }));
    }

    [HttpPost("api/v1/records/{pluginId}/retry-failed")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> RetryFailed(string pluginId, CancellationToken ct) =>
        Ok(ApiResponse<object>.Ok(new { requeued = await new ProviderRecordStore(db).RetryFailedAsync(pluginId, ct) }));

    private async Task<ProviderRecord?> VisibleAsync(int id, CancellationToken ct)
    {
        var user = CurrentUserId;
        return await db.ProviderRecords.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == id && !r.Kind.StartsWith("_") && (r.OwnerUserId == null || r.OwnerUserId == user), ct);
    }

    private static RecordRow ToRow(ProviderRecord r) =>
        new(r.Id, r.PluginId, r.Key, r.Kind, r.Title, r.Url, r.State, r.FetchedAt, r.GoneAt, r.DelistedAt, ParseOrNull(r.SummaryJson));

    private static JsonElement? ParseOrNull(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { using var doc = JsonDocument.Parse(json); return doc.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }
}
