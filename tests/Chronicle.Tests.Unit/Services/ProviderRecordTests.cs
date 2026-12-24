using System.Text.Json;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using Chronicle.Services;
using Chronicle.Services.Plugins;
using Chronicle.Services.ProviderRecords;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Row = Chronicle.Core.Models.ProviderRecord;
using Rec = Chronicle.Plugins.ProviderRecord;

namespace Chronicle.Tests.Unit.Services;

public class ProviderRecordStoreTests
{
    private const string P = "chronicle.plugin.test";

    private static ChronicleDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ChronicleDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static Rec MakeRec(string key, string json, string kind = "release", string? subject = "album:1") =>
        new(key, kind, json) { SubjectKey = subject, Title = key };

    [Fact]
    public async Task AResultNamingOneRecordTwice_SavesOneRow()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);
        var result = new MediaMetadata
        {
            Records = [MakeRec("r1", """{"a":1}"""), MakeRec("r1", """{"a":1}""")],
            RecordRefs = [new RecordRef("r1", "release") { GroupKey = "g1" }],
        };

        await store.SaveFromResultAsync(P, result, default);

        (await db.ProviderRecords.CountAsync()).Should().Be(1);
        (await db.ProviderRecordVersions.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ANewRecord_IsHeld_WithOneVersion()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);

        (await store.UpsertHeldAsync(P, MakeRec("r1", """{"a":1}"""), null, default)).Should().BeTrue();
        await db.SaveChangesAsync();

        var row = await db.ProviderRecords.SingleAsync();
        row.State.Should().Be(ProviderRecordState.Held);
        (await db.ProviderRecordVersions.CountAsync()).Should().Be(1);
        (await store.ReadLatestAsync(row.Id, default)).Should().Be("""{"a":1}""");
    }

    [Fact]
    public async Task TheSameContentInAnyKeyOrder_IsNotANewVersion_ButIsConfirmed()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);
        await store.UpsertHeldAsync(P, MakeRec("r1", """{"a":1,"b":{"x":1,"y":2}}"""), null, default);
        await db.SaveChangesAsync();
        var first = (await db.ProviderRecords.SingleAsync()).ConfirmedAt;
        await Task.Delay(5);

        (await store.UpsertHeldAsync(P, MakeRec("r1", """{"b":{"y":2,"x":1},"a":1}"""), null, default)).Should().BeFalse();
        await db.SaveChangesAsync();

        (await db.ProviderRecordVersions.CountAsync()).Should().Be(1);
        (await db.ProviderRecords.SingleAsync()).ConfirmedAt.Should().BeAfter(first!.Value);
    }

    [Fact]
    public async Task ChangedContent_KeepsTheOldVersionToo()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);
        await store.UpsertHeldAsync(P, MakeRec("r1", """{"a":1}"""), null, default);
        await db.SaveChangesAsync();
        await store.UpsertHeldAsync(P, MakeRec("r1", """{"a":2}"""), null, default);
        await db.SaveChangesAsync();

        (await db.ProviderRecordVersions.CountAsync()).Should().Be(2);
        var row = await db.ProviderRecords.SingleAsync();
        (await store.ReadLatestAsync(row.Id, default)).Should().Be("""{"a":2}""");
    }

    [Fact]
    public async Task ARecordTheProviderStopsReturning_IsNeverDeleted()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);
        await store.UpsertHeldAsync(P, MakeRec("r1", "{}"), null, default);
        await db.SaveChangesAsync();
        var row = await db.ProviderRecords.SingleAsync();
        row.State = ProviderRecordState.Gone;
        row.GoneAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        (await db.ProviderRecords.CountAsync()).Should().Be(1);
        (await db.ProviderRecordVersions.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Queueing_SkipsWhatIsHeldAndCurrent_AndRequeuesWhatHasGoneStale()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);
        await store.UpsertHeldAsync(P, MakeRec("fresh", "{}"), null, default);
        await store.UpsertHeldAsync(P, MakeRec("stale", "{}"), null, default);
        await db.SaveChangesAsync();
        var stale = await db.ProviderRecords.SingleAsync(r => r.Key == "stale");
        stale.FetchedAt = DateTime.UtcNow.AddDays(-2);
        await db.SaveChangesAsync();

        var queued = await store.QueueAsync(P, [
            new RecordRef("fresh", "release") { RefreshAfter = TimeSpan.FromDays(1) },
            new RecordRef("stale", "release") { RefreshAfter = TimeSpan.FromDays(1) },
            new RecordRef("new", "release")], default);

        queued.Should().Be(2);
        (await db.ProviderRecords.SingleAsync(r => r.Key == "fresh")).State.Should().Be(ProviderRecordState.Held);
        (await db.ProviderRecords.SingleAsync(r => r.Key == "stale")).State.Should().Be(ProviderRecordState.Queued);
        (await db.ProviderRecords.SingleAsync(r => r.Key == "new")).State.Should().Be(ProviderRecordState.Queued);
    }

    [Fact]
    public async Task Queueing_NeverRetriesAFailedRecordByNamingItAgain()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);
        await store.QueueAsync(P, [new RecordRef("r", "release")], default);
        var row = await db.ProviderRecords.SingleAsync();
        row.State = ProviderRecordState.Failed;
        await db.SaveChangesAsync();

        (await store.QueueAsync(P, [new RecordRef("r", "release")], default)).Should().Be(0);
        (await db.ProviderRecords.SingleAsync()).State.Should().Be(ProviderRecordState.Failed);
    }

    [Fact]
    public async Task Queueing_TwiceKeepsTheLowerPriorityNumber()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);
        await store.QueueAsync(P, [new RecordRef("r", "release") { Priority = 3 }], default);
        await store.QueueAsync(P, [new RecordRef("r", "release") { Priority = 0 }], default);
        (await db.ProviderRecords.SingleAsync()).Priority.Should().Be(0);
    }

    [Fact]
    public async Task AGroup_WaitsWhileAMemberIsQueued_AndIsReadyOnceNoneIs()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);
        await store.QueueAsync(P, [
            new RecordRef("a", "release") { GroupKey = "g1", SubjectKey = "album:1" },
            new RecordRef("b", "release") { GroupKey = "g1", SubjectKey = "album:1" }], default);

        (await store.DirtyGroupsAsync(P, default)).Should().BeEmpty();

        var a = await db.ProviderRecords.SingleAsync(r => r.Key == "a");
        a.State = ProviderRecordState.Held;
        await db.SaveChangesAsync();
        await store.MarkGroupsDirtyAsync(a.Id, default);
        (await store.DirtyGroupsAsync(P, default)).Should().BeEmpty();   // b is still queued

        var b = await db.ProviderRecords.SingleAsync(r => r.Key == "b");
        b.State = ProviderRecordState.Gone;     // given up on: does not hold the group up
        await db.SaveChangesAsync();
        await store.MarkGroupsDirtyAsync(b.Id, default);
        (await store.DirtyGroupsAsync(P, default)).Should().ContainSingle(g => g.GroupKey == "g1");
    }

    [Fact]
    public async Task ARecordShared_BelongsToBothGroups()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);
        await store.QueueAsync(P, [new RecordRef("label", "label") { GroupKey = "g1" }], default);
        await store.QueueAsync(P, [new RecordRef("label", "label") { GroupKey = "g2" }], default);

        (await db.ProviderRecordGroups.CountAsync()).Should().Be(2);
        (await db.ProviderRecordGroupMembers.CountAsync()).Should().Be(2);
        (await db.ProviderRecords.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ASavedResult_GivesUpItsRecordsAndReferences_SoNoneReachesItemMetadata()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);
        var result = new MediaMetadata
        {
            ExternalId = "album:1", Title = "T",
            Records = [MakeRec("r1", """{"a":1}""")],
            RecordRefs = [new RecordRef("r2", "release")],
        };

        var queued = await store.SaveFromResultAsync(P, result, default);

        queued.Should().Be(1);
        result.Records.Should().BeNull();
        result.RecordRefs.Should().BeNull();
        JsonSerializer.Serialize(result).Should().NotContain("r1").And.NotContain("r2");
        (await db.ProviderRecords.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task ARecordNotForPeople_IsDropped_ForAPerson_ButQueuedForAnythingElse()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);
        MediaMetadata Result() => new() { ExternalId = "a:1", RecordRefs = [new RecordRef("list", "x") { SkipForPeople = true }, new RecordRef("other", "x")] };

        await store.SaveFromResultAsync(P, Result(), default, itemIsPerson: true);
        db.ProviderRecords.Select(r => r.Key).Should().BeEquivalentTo(["other"]);

        await store.SaveFromResultAsync(P, Result(), default, itemIsPerson: false);
        db.ProviderRecords.Select(r => r.Key).Should().BeEquivalentTo(["other", "list"]);
    }

    [Fact]
    public async Task AStoredContribution_IsLaidOverAFreshResult()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);
        await store.SaveContributionAsync(P, "album:1", new MediaMetadata
        {
            ExternalId = "album:1", Overview = "From the pressings",
            Genres = ["Rock"], Cast = [new CastMember("Someone", "Guitar", "x:1")],
        }, default);

        var fresh = new MediaMetadata { ExternalId = "album:1", Title = "Album", Genres = ["Pop"], Cast = [new CastMember("Main Artist", "Main")] };
        var merged = await store.OverlayStoredContributionAsync(P, fresh, default);

        merged.Title.Should().Be("Album");
        merged.Overview.Should().Be("From the pressings");
        merged.Genres.Should().BeEquivalentTo(["Pop", "Rock"]);
        merged.Cast.Select(c => c.Name).Should().BeEquivalentTo(["Main Artist", "Someone"]);
        fresh.Genres.Should().BeEquivalentTo(["Pop"]);    // the call's own result is not changed in place
    }

    [Fact]
    public async Task ResultWithNoStoredContribution_IsReturnedAsIs()
    {
        using var db = NewDb();
        var store = new ProviderRecordStore(db);
        var fresh = new MediaMetadata { ExternalId = "album:1", Title = "Album" };
        (await store.OverlayStoredContributionAsync(P, fresh, default)).Should().BeSameAs(fresh);
    }

    [Fact]
    public void Merging_UnitesListsOncePerPersonAndRole_AndReplacesExtendedKeys()
    {
        var baseline = new MediaMetadata
        {
            ExternalId = "x", Title = "T", Cast = [new CastMember("A", "Guitar", "d:1")],
            ExtendedData = JsonDocument.Parse("""{"keep":1,"replace":1}""").RootElement.Clone(),
        };
        var partial = new MediaMetadata
        {
            Cast = [new CastMember("A", "Guitar", "d:1"), new CastMember("A", "Bass", "d:1")],
            ExtendedData = JsonDocument.Parse("""{"replace":2,"added":3}""").RootElement.Clone(),
        };

        var merged = ContributionMerge.Overlay(baseline, partial);

        merged.Cast.Should().HaveCount(2);
        merged.ExtendedData!.Value.GetProperty("keep").GetInt32().Should().Be(1);
        merged.ExtendedData!.Value.GetProperty("replace").GetInt32().Should().Be(2);
        merged.ExtendedData!.Value.GetProperty("added").GetInt32().Should().Be(3);
    }
}

public class ProviderRecordJobTests
{
    private const string P = "chronicle.plugin.test";

    /// <summary>A provider that serves records from a script, and records what it was asked.</summary>
    private sealed class FakeSource : IMetadataProvider, IProviderRecordSource
    {
        public Func<RecordRef, RecordFetch> Fetch { get; set; } = r => new RecordFetch([new Rec(r.Key, r.Kind, "{}") { SubjectKey = r.SubjectKey }]);
        public Func<string, IHeldRecords, RecordComposition> Compose { get; set; } = (_, _) => new RecordComposition([]);
        public List<string> Fetched { get; } = [];
        public List<(string Group, IReadOnlyList<string> Missing)> Composed { get; } = [];

        public Task<RecordFetch> FetchRecordAsync(RecordRef reference, CancellationToken ct)
        {
            Fetched.Add(reference.Key);
            return Task.FromResult(Fetch(reference));
        }

        public Task<RecordComposition> ComposeAsync(string groupKey, IHeldRecords held, CancellationToken ct)
        {
            Composed.Add((groupKey, held.Missing));
            return Task.FromResult(Compose(groupKey, held));
        }

        public string PluginId => P;
        public string Name => "Test";
        public string Version => "1";
        public string Author => "t";
        public MediaTypeSupport[] GetSupportedMediaTypes() => [];
        public PluginSettingsSchema GetSettingsSchema() => new();
        public void Configure(IReadOnlyDictionary<string, string> settings) { }
        public Task<IReadOnlyList<ScoredCandidate>> SearchAsync(MediaSearchContext context, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ScoredCandidate>>([]);
        public Task<MediaMetadata> GetByIdAsync(string externalId, CancellationToken ct = default) => Task.FromResult(new MediaMetadata());
        public Task<byte[]> GetImageAsync(string url, CancellationToken ct = default) => Task.FromResult(Array.Empty<byte>());
        public Task<bool> HealthCheckAsync(CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class Rig
    {
        public ChronicleDbContext Db { get; }
        public FakeSource Source { get; } = new();
        public Mock<IMetadataEnrichmentService> Enrichment { get; } = new();
        public Mock<IDescendantsService> Descendants { get; } = new();
        public List<TimeSpan> Pauses { get; } = [];
        public ProviderRecordJob Job { get; }

        public Rig()
        {
            Db = new ChronicleDbContext(new DbContextOptionsBuilder<ChronicleDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var registry = new Mock<IPluginRegistry>();
            registry.Setup(r => r.GetMetadataProvider(P)).Returns(Source);
            var sp = new ServiceCollection().AddSingleton(Db).AddSingleton(Enrichment.Object).AddSingleton(Descendants.Object).BuildServiceProvider();
            Job = new ProviderRecordJob(sp.GetRequiredService<IServiceScopeFactory>(), registry.Object, NullLogger<ProviderRecordJob>.Instance,
                async (d, _) =>
                {
                    // Time passes during a pause: everything put off is due when the run looks again.
                    Pauses.Add(d);
                    foreach (var r in Db.ProviderRecords.Where(r => r.State == ProviderRecordState.Queued)) r.DueAt = DateTime.UtcNow.AddSeconds(-1);
                    await Db.SaveChangesAsync();
                });
        }

        public Task QueueAsync(params RecordRef[] refs) => new ProviderRecordStore(Db).QueueAsync(P, refs, default);
        public Row Row(string key) => Db.ProviderRecords.Single(r => r.Key == key);
    }

    [Fact]
    public async Task TheLowestPriorityNumber_IsFetchedFirst_AndWhatIsFetchedIsHeld()
    {
        var rig = new Rig();
        await rig.QueueAsync(new RecordRef("late", "r") { Priority = 5 }, new RecordRef("first", "r") { Priority = 0 }, new RecordRef("mid", "r") { Priority = 3 });

        await rig.Job.RunAsync(P, default);

        rig.Source.Fetched.Should().Equal("first", "mid", "late");
        rig.Db.ProviderRecords.Should().OnlyContain(r => r.State == ProviderRecordState.Held);
    }

    [Fact]
    public async Task FurtherRecords_AreQueuedAndFetchedInTheSameRun()
    {
        var rig = new Rig();
        rig.Source.Fetch = r => r.Key == "top"
            ? new RecordFetch([new Rec("top", "r", "{}")]) { Further = [new RecordRef("child", "r")] }
            : new RecordFetch([new Rec(r.Key, r.Kind, "{}")]);
        await rig.QueueAsync(new RecordRef("top", "r"));

        await rig.Job.RunAsync(P, default);

        rig.Source.Fetched.Should().Equal("top", "child");
    }

    [Fact]
    public async Task AGroup_IsComposed_WhenItsRecordsAreHeld_AndTheContributionIsAppliedToTheItem()
    {
        var rig = new Rig();
        rig.Db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = 7, Source = "test", ExternalId = "album:1" });
        await rig.Db.SaveChangesAsync();
        rig.Source.Compose = (_, held) => new RecordComposition([new ItemContribution("album:1", new MediaMetadata { Overview = "Composed" })])
            { SharedKeys = ["label:1"] };
        await rig.QueueAsync(
            new RecordRef("p1", "release") { GroupKey = "album:1", SubjectKey = "album:1" },
            new RecordRef("p2", "release") { GroupKey = "album:1", SubjectKey = "album:1" });

        await rig.Job.RunAsync(P, default);

        rig.Source.Composed.Should().ContainSingle().Which.Missing.Should().BeEmpty();
        rig.Enrichment.Verify(e => e.ApplyContributionAsync(7, P, It.Is<MediaMetadata>(m => m.Overview == "Composed"), It.IsAny<CancellationToken>()), Times.Once);
        var group = rig.Db.ProviderRecordGroups.Single();
        group.State.Should().Be(ProviderGroupState.Composed);
        group.SharedKeysJson.Should().Contain("label:1");
        rig.Db.ProviderRecords.Should().Contain(r => r.Kind == ProviderRecordStore.ContributionKind && r.SubjectKey == "album:1");
    }

    [Fact]
    public async Task AGroup_IsComposedFromWhatIsHeld_WhenAMemberIsGone_AndTheComposerIsToldWhatIsMissing()
    {
        var rig = new Rig();
        rig.Source.Fetch = r => r.Key == "gone" ? throw new KeyNotFoundException() : new RecordFetch([new Rec(r.Key, r.Kind, "{}")]);
        await rig.QueueAsync(
            new RecordRef("ok", "release") { GroupKey = "g" }, new RecordRef("gone", "release") { GroupKey = "g" });

        await rig.Job.RunAsync(P, default);

        rig.Row("gone").State.Should().Be(ProviderRecordState.Gone);
        rig.Row("gone").GoneAt.Should().NotBeNull();
        rig.Source.Composed.Should().ContainSingle().Which.Missing.Should().Equal("gone");
        rig.Db.ProviderRecordGroups.Single().State.Should().Be(ProviderGroupState.Composed);
    }

    [Fact]
    public async Task ANotPermittedRecord_IsSetAside_AndDoesNotHoldUpItsGroup()
    {
        var rig = new Rig();
        rig.Source.Fetch = r => r.Key == "secret"
            ? new RecordFetch([]) { Unavailable = new RecordUnavailable(true, null, "not yours") }
            : new RecordFetch([new Rec(r.Key, r.Kind, "{}")]);
        await rig.QueueAsync(new RecordRef("a", "r") { GroupKey = "g" }, new RecordRef("secret", "r") { GroupKey = "g" });

        await rig.Job.RunAsync(P, default);

        rig.Row("secret").State.Should().Be(ProviderRecordState.NotPermitted);
        rig.Db.ProviderRecordGroups.Single().State.Should().Be(ProviderGroupState.Composed);
    }

    [Fact]
    public async Task ADeferredRecord_WaitsForItsTime_ThenIsFetched()
    {
        var rig = new Rig();
        var calls = 0;
        rig.Source.Fetch = r =>
        {
            calls++;
            return calls == 1
                ? new RecordFetch([]) { Unavailable = new RecordUnavailable(false, DateTime.UtcNow.AddMinutes(2), "settings missing") }
                : new RecordFetch([new Rec(r.Key, r.Kind, "{}")]);
        };
        await rig.QueueAsync(new RecordRef("later", "r"));

        await rig.Job.RunAsync(P, default);

        calls.Should().Be(2);
        rig.Row("later").State.Should().Be(ProviderRecordState.Held);
        rig.Pauses.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ARateLimit_PausesTheRun_ForTheWaitTheProviderAsksFor_ThenCarriesOn()
    {
        var rig = new Rig();
        var calls = 0;
        rig.Source.Fetch = r =>
        {
            if (calls++ == 0)
                throw new InvalidOperationException("slow down") { Data = { ["RetryAfter"] = TimeSpan.FromSeconds(42) } };
            return new RecordFetch([new Rec(r.Key, r.Kind, "{}")]);
        };
        await rig.QueueAsync(new RecordRef("r", "r"));
        await rig.Job.RunAsync(P, default);

        rig.Pauses.Should().Contain(TimeSpan.FromSeconds(42));
        rig.Row("r").State.Should().Be(ProviderRecordState.Held);
    }

    [Fact]
    public async Task ARecordThatKeepsFailing_IsFailedAfterThreeTries_AndTheRunCarriesOn()
    {
        var rig = new Rig();
        rig.Source.Fetch = r => r.Key == "bad" ? throw new InvalidOperationException("boom") : new RecordFetch([new Rec(r.Key, r.Kind, "{}")]);
        await rig.QueueAsync(new RecordRef("bad", "r") { Priority = 0 }, new RecordRef("good", "r") { Priority = 1 });
        await rig.Job.RunAsync(P, default);

        rig.Row("bad").State.Should().Be(ProviderRecordState.Failed);
        rig.Row("bad").Attempts.Should().Be(3);
        rig.Row("bad").LastError.Should().Contain("boom");
        rig.Row("good").State.Should().Be(ProviderRecordState.Held);
    }

    [Fact]
    public async Task ARefusedCredential_EndsTheRun_AndLeavesTheRowsQueued()
    {
        var rig = new Rig();
        rig.Source.Fetch = _ => throw new PluginAuthException(P, "no");
        await rig.QueueAsync(new RecordRef("a", "r"), new RecordRef("b", "r"));

        var act = () => rig.Job.RunAsync(P, default);

        await act.Should().ThrowAsync<PluginAuthException>();
        rig.Db.ProviderRecords.Should().OnlyContain(r => r.State == ProviderRecordState.Queued);
        rig.Source.Fetched.Should().HaveCount(1);
    }

    [Fact]
    public async Task ADirtyGroupLeftByAnEarlierRun_IsComposedAtTheStart()
    {
        var rig = new Rig();
        rig.Db.ProviderRecordGroups.Add(new ProviderRecordGroup { PluginId = P, GroupKey = "left-over", State = ProviderGroupState.Dirty });
        await rig.Db.SaveChangesAsync();

        await rig.Job.RunAsync(P, default);

        rig.Source.Composed.Should().ContainSingle(c => c.Group == "left-over");
        rig.Db.ProviderRecordGroups.Single().State.Should().Be(ProviderGroupState.Composed);
    }

    [Fact]
    public async Task AComposerThatKeepsThrowing_LeavesTheGroupFailed_AfterThreeTries_AndShowsTheError()
    {
        var rig = new Rig();
        rig.Source.Compose = (_, _) => throw new InvalidOperationException("cannot compose");
        rig.Db.ProviderRecordGroups.Add(new ProviderRecordGroup { PluginId = P, GroupKey = "g", State = ProviderGroupState.Dirty });
        await rig.Db.SaveChangesAsync();

        for (var i = 0; i < 3; i++) await rig.Job.RunAsync(P, default);

        var group = rig.Db.ProviderRecordGroups.Single();
        group.State.Should().Be(ProviderGroupState.Failed);
        group.LastError.Should().Contain("cannot compose");
    }

    [Fact]
    public async Task ListedChildren_AreHandedToTheDescendantsService_ByParent()
    {
        var rig = new Rig();
        rig.Source.Fetch = r => new RecordFetch([new Rec(r.Key, r.Kind, "{}")])
        {
            Children = [new ListedChild("artist:1", new ProviderChild("Album A", ExternalId: "master:1")), new ListedChild("artist:1", new ProviderChild("Album B", ExternalId: "master:2"))],
        };
        await rig.QueueAsync(new RecordRef("artist-releases", "r"));

        await rig.Job.RunAsync(P, default);

        rig.Descendants.Verify(d => d.EnsureListedChildrenAsync(P, "artist:1",
            It.Is<IReadOnlyList<ProviderChild>>(c => c.Count == 2), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task APluginWithoutRecords_IsLeftAlone()
    {
        var registry = new Mock<IPluginRegistry>();
        registry.Setup(r => r.GetMetadataProvider(P)).Returns(Mock.Of<IMetadataProvider>());
        var sp = new ServiceCollection().BuildServiceProvider();
        var job = new ProviderRecordJob(sp.GetRequiredService<IServiceScopeFactory>(), registry.Object, NullLogger<ProviderRecordJob>.Instance);

        await job.RunAsync(P, default);   // returns without touching the database
    }

    [Theory]
    [InlineData(429, 60)]
    [InlineData(503, 30)]
    public void ServerTroubleIsAPause(int status, int seconds) =>
        ProviderRecordJob.PauseFor(new HttpRequestException("x", null, (System.Net.HttpStatusCode)status)).Should().Be(TimeSpan.FromSeconds(seconds));

    [Fact]
    public void ARealRefusal_IsNotAPause() =>
        ProviderRecordJob.PauseFor(new HttpRequestException("x", null, System.Net.HttpStatusCode.Forbidden)).Should().BeNull();
}
