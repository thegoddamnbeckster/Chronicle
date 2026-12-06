using System.Net;
using System.Text.Json;
using Chronicle.Core.Helpers;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using Chronicle.Services.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Row = Chronicle.Core.Models.ProviderRecord;

namespace Chronicle.Services.ProviderRecords;

/// <summary>The background job <c>fetch-referenced-records</c>: fetches what a provider's calls only referenced, then composes each group of
/// records into the items it describes. All state is in the record tables, so a run cut short is picked up by the next.</summary>
public interface IProviderRecordJob
{
    Task RunAsync(string pluginId, CancellationToken ct);
}

public sealed class ProviderRecordJob(
    IServiceScopeFactory scopeFactory,
    IPluginRegistry registry,
    ILogger<ProviderRecordJob> log,
    Func<TimeSpan, CancellationToken, Task>? pauseDelay = null) : IProviderRecordJob
{
    public const string TaskId = "fetch-referenced-records";

    /// <summary>A record is tried this many times before it is marked Failed.</summary>
    internal const int MaxAttempts = 3;
    /// <summary>This many pauses in a row, with nothing answered in between, ends the run (the provider is unreachable).</summary>
    internal const int PausesThatEndTheRun = 5;
    internal static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(5);

    private static readonly RecordFetch TimedOut = new([]);   // the guard's fallback: the call did not finish in its time

    private readonly Func<TimeSpan, CancellationToken, Task> _pause = pauseDelay ?? ((d, t) => Task.Delay(d, t));

    public async Task RunAsync(string pluginId, CancellationToken ct)
    {
        if (registry.GetMetadataProvider(pluginId) is not IProviderRecordSource source)
        {
            log.LogWarning("{PluginId} does not hold records; nothing to fetch", pluginId);
            return;
        }

        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var store = new ProviderRecordStore(scope.ServiceProvider.GetRequiredService<ChronicleDbContext>());
            await store.RequeueStaleAsync(pluginId, ct);
        }

        var composedThisRun = new HashSet<string>(StringComparer.Ordinal);
        var pauses = 0;
        var fetched = 0;
        await ComposeDirtyAsync(pluginId, source, composedThisRun, ct);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await TaskGate.CheckpointAsync(ct);

            var outcome = await FetchNextAsync(pluginId, source, ct);
            switch (outcome.Kind)
            {
                case Step.Fetched:
                    fetched++;
                    pauses = 0;
                    continue;
                case Step.Paused:
                    if (++pauses >= PausesThatEndTheRun)
                    {
                        log.LogWarning("{PluginId} paused {Count} times in a row with nothing answered; ending this run and leaving the rest queued", pluginId, pauses);
                        return;
                    }
                    await _pause(Min(outcome.Wait, LongestPause), ct);
                    continue;
                case Step.Waiting:
                    await _pause(Min(outcome.Wait, LongestPause), ct);
                    continue;
                case Step.Empty:
                    // Nothing due. Compose what is ready; that may reveal nothing new, so look once more before reporting completion.
                    var composed = await ComposeDirtyAsync(pluginId, source, composedThisRun, ct);
                    if (composed > 0) continue;
                    await using (var scope = scopeFactory.CreateAsyncScope())
                    {
                        var store = new ProviderRecordStore(scope.ServiceProvider.GetRequiredService<ChronicleDbContext>());
                        if (await store.AnyQueuedAsync(pluginId, ct)) continue;
                    }
                    log.LogInformation("{PluginId} record job finished: {Count} record(s) fetched this run", pluginId, fetched);
                    return;
            }
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private enum Step { Fetched, Paused, Waiting, Empty }
    private readonly record struct Outcome(Step Kind, TimeSpan Wait = default);

    // ── one record ───────────────────────────────────────────────────────────

    private async Task<Outcome> FetchNextAsync(string pluginId, IProviderRecordSource source, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
        var store = new ProviderRecordStore(db);

        var row = await store.NextDueAsync(pluginId, ct);
        if (row is null)
        {
            // Rows put off until a later time (a deferred record): wait for the nearest rather than ending with work left.
            var next = await db.ProviderRecords.Where(r => r.PluginId == pluginId && r.State == ProviderRecordState.Queued)
                .OrderBy(r => r.DueAt).Select(r => (DateTime?)r.DueAt).FirstOrDefaultAsync(ct);
            return next is { } due && due > DateTime.UtcNow ? new Outcome(Step.Waiting, due - DateTime.UtcNow) : new Outcome(Step.Empty);
        }

        var reference = new RecordRef(row.Key, row.Kind)
        {
            SubjectKey = row.SubjectKey, GroupKey = row.GroupKey, Priority = row.Priority,
            RefreshAfter = row.RefreshAfterSeconds is { } s ? TimeSpan.FromSeconds(s) : null,
        };

        RecordFetch fetch;
        try
        {
            fetch = await ProviderCallGuard.CallAsync(
                t => source.FetchRecordAsync(reference, t), pluginId, "FetchRecordAsync", TimedOut,
                m => log.LogWarning("{Message}", m), m => log.LogError("{Message}", m), ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (PluginAuthException) { throw; }          // the run ends as failed; the rows stay queued
        catch (PluginRunStoppedException) { throw; }    // as the enrichment queue does
        catch (KeyNotFoundException)
        {
            row.State = ProviderRecordState.Gone;
            row.GoneAt = DateTime.UtcNow;
            row.LastError = null;
            await db.SaveChangesAsync(ct);
            await store.MarkGroupsDirtyAsync(row.Id, ct);
            return new Outcome(Step.Fetched);
        }
        catch (Exception ex) when (PauseFor(ex) is { } wait)
        {
            row.DueAt = DateTime.UtcNow + wait;
            row.LastError = ex.Message;
            await db.SaveChangesAsync(ct);
            return new Outcome(Step.Paused, wait);
        }
        catch (Exception ex)
        {
            await CountFailureAsync(db, store, row, ex.Message, ct);
            return new Outcome(Step.Fetched);
        }

        if (ReferenceEquals(fetch, TimedOut))
        {
            var wait = TimeSpan.FromSeconds(30);
            row.DueAt = DateTime.UtcNow + wait;
            row.LastError = "The provider did not answer in time.";
            await db.SaveChangesAsync(ct);
            return new Outcome(Step.Paused, wait);
        }

        if (fetch.Unavailable is { } unavailable)
        {
            if (unavailable.NotPermitted)
            {
                row.State = ProviderRecordState.NotPermitted;
                row.LastError = unavailable.Reason;
            }
            else
            {
                row.DueAt = unavailable.RetryAt ?? DateTime.UtcNow.AddHours(1);
                row.LastError = unavailable.Reason;
            }
            await db.SaveChangesAsync(ct);
            await store.MarkGroupsDirtyAsync(row.Id, ct);     // neither holds up its group
            return new Outcome(Step.Fetched);
        }

        var savedKeys = new List<string>();
        foreach (var record in fetch.Records)
        {
            await store.UpsertHeldAsync(pluginId, record, ownerUserId: null, ct);
            savedKeys.Add(record.Key);
        }
        if (!savedKeys.Contains(row.Key))
        {
            // The provider returned nothing for the record that was asked for.
            row.State = ProviderRecordState.Gone;
            row.GoneAt = DateTime.UtcNow;
        }
        if (fetch.Further.Count > 0) await store.QueueAsync(pluginId, fetch.Further, ct);
        await db.SaveChangesAsync(ct);

        foreach (var key in savedKeys.Append(row.Key).Distinct())
        {
            var id = await db.ProviderRecords.Where(r => r.PluginId == pluginId && r.Key == key).Select(r => (int?)r.Id).FirstOrDefaultAsync(ct);
            if (id is not null) await store.MarkGroupsDirtyAsync(id.Value, ct);
        }

        if (fetch.Children.Count > 0)
        {
            var descendants = scope.ServiceProvider.GetRequiredService<IDescendantsService>();
            foreach (var byParent in fetch.Children.GroupBy(c => c.ParentKey))
                await descendants.EnsureListedChildrenAsync(pluginId, byParent.Key, byParent.Select(c => c.Child).ToList(), ct);
        }
        return new Outcome(Step.Fetched);
    }

    private async Task CountFailureAsync(ChronicleDbContext db, ProviderRecordStore store, Row row, string message, CancellationToken ct)
    {
        row.Attempts++;
        row.LastError = message;
        if (row.Attempts >= MaxAttempts)
        {
            row.State = ProviderRecordState.Failed;
            log.LogWarning("Record {Key} failed {Attempts} times and is set aside: {Message}", row.Key, row.Attempts, message);
        }
        else
        {
            row.DueAt = DateTime.UtcNow.AddMinutes(row.Attempts);
        }
        await db.SaveChangesAsync(ct);
        if (row.State == ProviderRecordState.Failed) await store.MarkGroupsDirtyAsync(row.Id, ct);
    }

    /// <summary>How long to pause for an error that means "not now" (rate limit, server trouble, no response); null for any other.</summary>
    internal static TimeSpan? PauseFor(Exception ex)
    {
        if (ex.Data["RetryAfter"] is TimeSpan retry && retry > TimeSpan.Zero) return retry;
        if (ex is HttpRequestException http)
        {
            return http.StatusCode switch
            {
                null => TimeSpan.FromSeconds(30),
                HttpStatusCode.TooManyRequests => TimeSpan.FromSeconds(60),
                HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout => TimeSpan.FromSeconds(30),
                _ => null,
            };
        }
        return null;
    }

    // ── composing ────────────────────────────────────────────────────────────

    private async Task<int> ComposeDirtyAsync(string pluginId, IProviderRecordSource source, HashSet<string> done, CancellationToken ct)
    {
        List<int> ids;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var store = new ProviderRecordStore(scope.ServiceProvider.GetRequiredService<ChronicleDbContext>());
            ids = (await store.DirtyGroupsAsync(pluginId, ct)).Select(g => g.Id).ToList();
        }

        var composed = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            await TaskGate.CheckpointAsync(ct);
            if (await ComposeOneAsync(pluginId, source, id, done, ct)) composed++;
        }
        return composed;
    }

    private async Task<bool> ComposeOneAsync(string pluginId, IProviderRecordSource source, int groupId, HashSet<string> done, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
        var store = new ProviderRecordStore(db);
        var group = await db.ProviderRecordGroups.FirstOrDefaultAsync(g => g.Id == groupId, ct);
        if (group is null || group.State != ProviderGroupState.Dirty) return false;
        if (!done.Add($"{group.GroupKey}#{group.Attempts}")) return false;   // tried already in this run

        var missing = await db.ProviderRecordGroupMembers.Where(m => m.GroupId == groupId && m.Record!.State != ProviderRecordState.Held)
            .Select(m => m.Record!.Key).ToListAsync(ct);
        var held = new HeldRecords(db, store, pluginId, missing);

        RecordComposition? composition;
        try
        {
            composition = await ProviderCallGuard.CallAsync<RecordComposition?>(
                async t => await source.ComposeAsync(group.GroupKey, held, t), pluginId, "ComposeAsync", null,
                m => log.LogWarning("{Message}", m), m => log.LogError("{Message}", m), ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not PluginAuthException and not PluginRunStoppedException)
        {
            await GroupFailedAsync(db, group, ex.Message, ct);
            return false;
        }
        if (composition is null)
        {
            await GroupFailedAsync(db, group, "The provider did not finish composing in time.", ct);
            return false;
        }

        foreach (var derived in composition.Derived)
            await store.UpsertHeldAsync(pluginId, derived, ownerUserId: null, ct);

        // Delisted marks follow the composition: named ones are marked, members no longer named have the mark cleared.
        var members = await db.ProviderRecordGroupMembers.Where(m => m.GroupId == groupId).Select(m => m.Record!).ToListAsync(ct);
        var delisted = composition.NoLongerListed.ToHashSet(StringComparer.Ordinal);
        foreach (var member in members)
        {
            if (delisted.Contains(member.Key)) member.DelistedAt ??= DateTime.UtcNow;
            else member.DelistedAt = null;
        }
        group.SharedKeysJson = composition.SharedKeys.Count == 0 ? null : JsonSerializer.Serialize(composition.SharedKeys);
        group.State = ProviderGroupState.Composed;
        group.ComposedAt = DateTime.UtcNow;
        group.Attempts = 0;
        group.LastError = null;
        await db.SaveChangesAsync(ct);

        var enrichment = scope.ServiceProvider.GetRequiredService<IMetadataEnrichmentService>();
        var descendants = scope.ServiceProvider.GetRequiredService<IDescendantsService>();
        var source2 = PluginIdHelper.ToSource(pluginId);
        foreach (var contribution in composition.Items)
        {
            await store.SaveContributionAsync(pluginId, contribution.Key, contribution.Partial, ct);
            var itemId = await FindItemAsync(db, source2, contribution.Key, ct);
            if (itemId is null && contribution.CreateIfMissing is { } listed)
            {
                await descendants.EnsureListedChildrenAsync(pluginId, listed.ParentKey, [listed.Child], ct);
                itemId = await FindItemAsync(db, source2, contribution.Key, ct);
            }
            if (itemId is not null)
                await enrichment.ApplyContributionAsync(itemId.Value, pluginId, contribution.Partial, ct);
        }
        return true;
    }

    private static Task<int?> FindItemAsync(ChronicleDbContext db, string source, string key, CancellationToken ct) =>
        db.MediaExternalIds.AsNoTracking().Where(e => e.Source == source && e.ExternalId == key)
            .Select(e => (int?)e.MediaItemId).FirstOrDefaultAsync(ct);

    private async Task GroupFailedAsync(ChronicleDbContext db, ProviderRecordGroup group, string message, CancellationToken ct)
    {
        group.Attempts++;
        group.LastError = message;
        if (group.Attempts >= MaxAttempts) group.State = ProviderGroupState.Failed;
        log.LogWarning("Composing group {Group} failed ({Attempts}): {Message}", group.GroupKey, group.Attempts, message);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>What a plugin may read while composing: held records only, never the queue's rows.</summary>
    private sealed class HeldRecords(ChronicleDbContext db, ProviderRecordStore store, string pluginId, IReadOnlyList<string> missing) : IHeldRecords
    {
        public IReadOnlyList<string> Missing { get; } = missing;

        public async Task<HeldRecord?> GetAsync(string key, CancellationToken ct)
        {
            var row = await db.ProviderRecords.AsNoTracking()
                .FirstOrDefaultAsync(r => r.PluginId == pluginId && r.Key == key && r.State == ProviderRecordState.Held && r.OwnerUserId == null, ct);
            return row is null ? null : await ToHeldAsync(row, ct);
        }

        public async IAsyncEnumerable<HeldRecord> BySubjectAsync(string subjectKey, string kind,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var rows = await db.ProviderRecords.AsNoTracking()
                .Where(r => r.PluginId == pluginId && r.SubjectKey == subjectKey && r.Kind == kind && r.State == ProviderRecordState.Held && r.OwnerUserId == null)
                .OrderBy(r => r.Id).ToListAsync(ct);
            foreach (var row in rows)
            {
                var held = await ToHeldAsync(row, ct);
                if (held is not null) yield return held;
            }
        }

        private async Task<HeldRecord?> ToHeldAsync(Row row, CancellationToken ct)
        {
            var json = await store.ReadLatestAsync(row.Id, ct);
            return json is null ? null : new HeldRecord(row.Key, row.Kind, json) { SubjectKey = row.SubjectKey, FetchedAt = row.FetchedAt ?? default };
        }
    }
}
