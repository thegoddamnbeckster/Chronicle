using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using Microsoft.EntityFrameworkCore;
using Row = Chronicle.Core.Models.ProviderRecord;
using Rec = Chronicle.Plugins.ProviderRecord;

namespace Chronicle.Services.ProviderRecords;

/// <summary>
/// Holds what a provider plugin described (see docs/plans/2026-12-05-discogs-host-changes.md section 1): saves a record as received,
/// keeps a new version only when its content changed, remembers what still has to be fetched, and which groups of records are waiting
/// to be composed. Nothing is deleted when a provider stops returning a record.
/// </summary>
public sealed class ProviderRecordStore(ChronicleDbContext db)
{
    // ── saving what a call returned ──────────────────────────────────────────

    /// <summary>
    /// The one place a provider result is taken apart: its <see cref="MediaMetadata.Records"/> are saved, its
    /// <see cref="MediaMetadata.RecordRefs"/> queued, and both are removed so nothing of them reaches item metadata.
    /// </summary>
    public async Task<int> SaveFromResultAsync(string pluginId, MediaMetadata result, CancellationToken ct, bool itemIsPerson = false)
    {
        var records = result.Records;
        var refs = result.RecordRefs;
        result.Records = null;
        result.RecordRefs = null;
        if (itemIsPerson && refs is not null) refs = refs.Where(r => !r.SkipForPeople).ToList();
        if (records is { Count: > 0 })
            foreach (var record in records)
                await UpsertHeldAsync(pluginId, record, ownerUserId: null, ct).ConfigureAwait(false);
        var queued = 0;
        if (refs is { Count: > 0 })
            queued = await QueueAsync(pluginId, refs, ct).ConfigureAwait(false);
        if (records is { Count: > 0 } || refs is { Count: > 0 })
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return queued;
    }

    /// <summary>Saves a record as received. Returns true when its content is new (a new version was kept).</summary>
    public async Task<bool> UpsertHeldAsync(string pluginId, Rec record, int? ownerUserId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        // Looked for among the unsaved rows too: one result can name a record twice, and a second row for the same key breaks the
        // unique index, which loses the whole item's save.
        var row = db.ProviderRecords.Local.FirstOrDefault(r => r.PluginId == pluginId && r.Key == record.Key)
            ?? await db.ProviderRecords.FirstOrDefaultAsync(r => r.PluginId == pluginId && r.Key == record.Key, ct).ConfigureAwait(false);
        if (row is null)
        {
            row = new Row { PluginId = pluginId, Key = record.Key, RequestedAt = now };
            db.ProviderRecords.Add(row);
        }

        row.Kind = record.Kind;
        row.SubjectKey = record.SubjectKey ?? row.SubjectKey;
        row.OwnerUserId = ownerUserId ?? row.OwnerUserId;
        row.Title = record.Title;
        row.Url = record.Url;
        row.SearchText = record.SearchText ?? record.Title;
        row.SummaryJson = record.Summary.Count == 0 ? null : JsonSerializer.Serialize(record.Summary);
        row.ReferencesJson = record.References.Count == 0 ? null : JsonSerializer.Serialize(record.References);
        row.State = ProviderRecordState.Held;
        row.Attempts = 0;
        row.LastError = null;
        row.GoneAt = null;
        row.FetchedAt = now;

        var hash = HashOf(record.RawJson);
        var latest = row.Versions.LastOrDefault(v => db.Entry(v).State == EntityState.Added)?.ContentHash;
        if (latest is null && db.Entry(row).State != EntityState.Added)
            latest = await db.ProviderRecordVersions.Where(v => v.RecordId == row.Id)
                .OrderByDescending(v => v.FetchedAt).ThenByDescending(v => v.Id).Select(v => v.ContentHash).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (latest == hash)
        {
            row.ConfirmedAt = now;
            return false;
        }

        row.ConfirmedAt = now;
        row.Versions.Add(new ProviderRecordVersion { Content = Compress(record.RawJson), ContentHash = hash, FetchedAt = now });
        return true;
    }

    // ── the queue ────────────────────────────────────────────────────────────

    /// <summary>Queues records for the background fetch. A record already held and still current, or already queued, is not queued again.</summary>
    public async Task<int> QueueAsync(string pluginId, IEnumerable<RecordRef> refs, CancellationToken ct)
    {
        var wanted = refs.GroupBy(r => r.Key, StringComparer.Ordinal).Select(g => g.OrderBy(r => r.Priority).First()).ToList();
        if (wanted.Count == 0) return 0;

        var keys = wanted.Select(r => r.Key).ToList();
        var existing = (await db.ProviderRecords.Where(r => r.PluginId == pluginId && keys.Contains(r.Key)).ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(r => r.Key, StringComparer.Ordinal);
        foreach (var unsaved in db.ProviderRecords.Local.Where(r => r.PluginId == pluginId && keys.Contains(r.Key)))
            existing.TryAdd(unsaved.Key, unsaved);
        var now = DateTime.UtcNow;
        var queued = 0;

        foreach (var reference in wanted)
        {
            existing.TryGetValue(reference.Key, out var row);
            if (row is null)
            {
                row = new Row
                {
                    PluginId = pluginId, Key = reference.Key, Kind = reference.Kind, SubjectKey = reference.SubjectKey,
                    GroupKey = reference.GroupKey, Priority = reference.Priority, State = ProviderRecordState.Queued,
                    DueAt = now, RequestedAt = now, RefreshAfterSeconds = reference.RefreshAfter is { } r ? (int)Math.Min(r.TotalSeconds, int.MaxValue) : null,
                };
                db.ProviderRecords.Add(row);
                existing[reference.Key] = row;
                queued++;
            }
            else
            {
                row.SubjectKey ??= reference.SubjectKey;
                row.GroupKey ??= reference.GroupKey;
                if (reference.RefreshAfter is { } refresh) row.RefreshAfterSeconds = (int)Math.Min(refresh.TotalSeconds, int.MaxValue);
                switch (row.State)
                {
                    case ProviderRecordState.Queued:
                        row.Priority = Math.Min(row.Priority, reference.Priority);
                        break;
                    case ProviderRecordState.Held when IsDue(row, now):
                        row.State = ProviderRecordState.Queued;
                        row.DueAt = now;
                        row.Priority = Math.Min(row.Priority, reference.Priority);
                        queued++;
                        break;
                    // Failed, Gone and NotPermitted are only retried on purpose ("Retry failed"), never by being named again.
                }
            }

            if (reference.GroupKey is { Length: > 0 } groupKey)
                await EnsureMemberAsync(pluginId, groupKey, reference.SubjectKey, row, ct).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return queued;
    }

    private static bool IsDue(Row row, DateTime now) =>
        row.RefreshAfterSeconds is { } secs && row.FetchedAt is { } fetched && fetched.AddSeconds(secs) <= now;

    private async Task EnsureMemberAsync(string pluginId, string groupKey, string? subjectKey, Row record, CancellationToken ct)
    {
        var group = db.ProviderRecordGroups.Local.FirstOrDefault(g => g.PluginId == pluginId && g.GroupKey == groupKey)
            ?? await db.ProviderRecordGroups.FirstOrDefaultAsync(g => g.PluginId == pluginId && g.GroupKey == groupKey, ct).ConfigureAwait(false);
        if (group is null)
        {
            group = new ProviderRecordGroup { PluginId = pluginId, GroupKey = groupKey, SubjectKey = subjectKey, State = ProviderGroupState.Waiting };
            db.ProviderRecordGroups.Add(group);
        }
        else if (group.State == ProviderGroupState.Composed || group.State == ProviderGroupState.Dirty)
        {
            group.State = ProviderGroupState.Waiting;
        }

        var already = record.Id != 0
            ? await db.ProviderRecordGroupMembers.AnyAsync(m => m.GroupId == group.Id && m.RecordId == record.Id, ct).ConfigureAwait(false)
            : group.Members.Any(m => m.Record == record);
        if (!already && !group.Members.Any(m => m.Record == record))
            group.Members.Add(new ProviderRecordGroupMember { Group = group, Record = record });
    }

    /// <summary>Takes the next queued record that is due, lowest priority number first, or null when none is.</summary>
    public async Task<Row?> NextDueAsync(string pluginId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return await db.ProviderRecords
            .Where(r => r.PluginId == pluginId && r.State == ProviderRecordState.Queued && r.DueAt <= now)
            .OrderBy(r => r.Priority).ThenBy(r => r.DueAt).ThenBy(r => r.Id)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <summary>True when something is still queued (even if not due yet), so a run does not end with work left.</summary>
    public Task<bool> AnyQueuedAsync(string pluginId, CancellationToken ct) =>
        db.ProviderRecords.AnyAsync(r => r.PluginId == pluginId && r.State == ProviderRecordState.Queued, ct);

    /// <summary>Held records whose refresh period has passed go back to the queue.</summary>
    public async Task<int> RequeueStaleAsync(string pluginId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var stale = (await db.ProviderRecords
                .Where(r => r.PluginId == pluginId && r.State == ProviderRecordState.Held && r.RefreshAfterSeconds != null && r.FetchedAt != null)
                .ToListAsync(ct).ConfigureAwait(false))
            .Where(r => IsDue(r, now)).ToList();
        foreach (var r in stale) { r.State = ProviderRecordState.Queued; r.DueAt = now; }
        if (stale.Count > 0) await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return stale.Count;
    }

    /// <summary>Failed, gone and not-permitted rows go back to the queue ("Retry failed").</summary>
    public async Task<int> RetryFailedAsync(string pluginId, CancellationToken ct)
    {
        var rows = await db.ProviderRecords
            .Where(r => r.PluginId == pluginId && (r.State == ProviderRecordState.Failed))
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var r in rows) { r.State = ProviderRecordState.Queued; r.Attempts = 0; r.LastError = null; r.DueAt = DateTime.UtcNow; }
        var groups = await db.ProviderRecordGroups.Where(g => g.PluginId == pluginId && g.State == ProviderGroupState.Failed).ToListAsync(ct).ConfigureAwait(false);
        foreach (var g in groups) { g.State = ProviderGroupState.Dirty; g.Attempts = 0; g.LastError = null; }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return rows.Count + groups.Count;
    }

    // ── groups ───────────────────────────────────────────────────────────────

    /// <summary>After a record changed: every group it belongs to with no queued member is ready to compose.</summary>
    public async Task MarkGroupsDirtyAsync(int recordId, CancellationToken ct)
    {
        var groups = await db.ProviderRecordGroupMembers.Where(m => m.RecordId == recordId).Select(m => m.Group!).ToListAsync(ct).ConfigureAwait(false);
        foreach (var group in groups)
        {
            var queuedMembers = await db.ProviderRecordGroupMembers
                .AnyAsync(m => m.GroupId == group.Id && m.Record!.State == ProviderRecordState.Queued, ct).ConfigureAwait(false);
            if (!queuedMembers && group.State != ProviderGroupState.Failed) group.State = ProviderGroupState.Dirty;
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Groups that are ready to compose; also those that have no queued member left but were never marked.</summary>
    public async Task<List<ProviderRecordGroup>> DirtyGroupsAsync(string pluginId, CancellationToken ct)
    {
        var waiting = await db.ProviderRecordGroups.Where(g => g.PluginId == pluginId && g.State == ProviderGroupState.Waiting).ToListAsync(ct).ConfigureAwait(false);
        foreach (var group in waiting)
        {
            var queuedMembers = await db.ProviderRecordGroupMembers
                .AnyAsync(m => m.GroupId == group.Id && m.Record!.State == ProviderRecordState.Queued, ct).ConfigureAwait(false);
            if (!queuedMembers) group.State = ProviderGroupState.Dirty;
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return await db.ProviderRecordGroups.Where(g => g.PluginId == pluginId && g.State == ProviderGroupState.Dirty).OrderBy(g => g.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    // ── contributions ────────────────────────────────────────────────────────

    public const string ContributionKind = "_contribution";

    public static string ContributionKey(string itemKey) => "contribution:" + itemKey;

    /// <summary>Keeps what a group added to one item, so a fresh result for the item can be given it again.</summary>
    public async Task SaveContributionAsync(string pluginId, string itemKey, MediaMetadata partial, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(partial, ContributionMerge.Options);
        await UpsertHeldAsync(pluginId, new Rec(ContributionKey(itemKey), ContributionKind, json) { SubjectKey = itemKey, Title = partial.Title }, null, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The result with the item's stored contribution laid over it; the result itself when there is none.</summary>
    public async Task<MediaMetadata> OverlayStoredContributionAsync(string pluginId, MediaMetadata result, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(result.ExternalId)) return result;
        var key = ContributionKey(result.ExternalId);
        var row = await db.ProviderRecords.AsNoTracking().FirstOrDefaultAsync(r => r.PluginId == pluginId && r.Key == key && r.State == ProviderRecordState.Held, ct).ConfigureAwait(false);
        if (row is null) return result;
        var json = await ReadLatestAsync(row.Id, ct).ConfigureAwait(false);
        if (json is null) return result;
        var partial = JsonSerializer.Deserialize<MediaMetadata>(json, ContributionMerge.Options);
        return partial is null ? result : ContributionMerge.Overlay(result, partial);
    }

    // ── reading ──────────────────────────────────────────────────────────────

    public async Task<string?> ReadLatestAsync(int recordId, CancellationToken ct)
    {
        var content = await db.ProviderRecordVersions.Where(v => v.RecordId == recordId)
            .OrderByDescending(v => v.FetchedAt).ThenByDescending(v => v.Id).Select(v => v.Content).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return content is null ? null : Decompress(content);
    }

    // ── content ──────────────────────────────────────────────────────────────

    /// <summary>The hash of a record's canonical JSON: the same content in any key order is the same hash.</summary>
    public static string HashOf(string rawJson)
    {
        string canonical;
        try { using var doc = JsonDocument.Parse(rawJson); canonical = Canonical(doc.RootElement); }
        catch (JsonException) { canonical = rawJson; }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string Canonical(JsonElement e)
    {
        var sb = new StringBuilder();
        Write(e, sb);
        return sb.ToString();
    }

    private static void Write(JsonElement e, StringBuilder sb)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                var first = true;
                foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(JsonSerializer.Serialize(p.Name)).Append(':');
                    Write(p.Value, sb);
                }
                sb.Append('}');
                break;
            case JsonValueKind.Array:
                sb.Append('[');
                var i = 0;
                foreach (var item in e.EnumerateArray())
                {
                    if (i++ > 0) sb.Append(',');
                    Write(item, sb);
                }
                sb.Append(']');
                break;
            default:
                sb.Append(e.GetRawText());
                break;
        }
    }

    public static byte[] Compress(string text)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            gzip.Write(bytes, 0, bytes.Length);
        }
        return output.ToArray();
    }

    public static string Decompress(byte[] content)
    {
        using var input = new MemoryStream(content);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
