using System.Text.Json.Serialization;
using Chronicle.Plugins.Models;

namespace Chronicle.Plugins;

/// <summary>
/// Optional. A metadata provider whose subject has far more records than one item can hold (every pressing of an album, each label,
/// each credited person) implements this beside <see cref="IMetadataProvider"/>. Chronicle keeps what it returns in its record
/// store, fetches the ones a call only referenced in the background job <c>fetch-referenced-records</c>, and asks the plugin to
/// compose what it holds into the album's own metadata. Plugins that do not implement it are unaffected.
/// </summary>
public interface IProviderRecordSource
{
    /// <summary>Fetches one record this plugin referenced. Throws <see cref="KeyNotFoundException"/> when it no longer exists,
    /// <see cref="PluginAuthException"/> when the credential is refused, and an exception carrying <c>Data["RetryAfter"]</c> (a
    /// <see cref="TimeSpan"/>) to ask for a pause. It never sleeps past the call's deadline: it throws instead.</summary>
    Task<RecordFetch> FetchRecordAsync(RecordRef reference, CancellationToken ct);

    /// <summary>Works out what a group of held records adds to the items it describes. Runs with whatever is held;
    /// <see cref="IHeldRecords.Missing"/> says what is absent, and the plugin leaves out whatever needs everything.</summary>
    Task<RecordComposition> ComposeAsync(string groupKey, IHeldRecords held, CancellationToken ct);
}

/// <summary>What Chronicle holds, as the plugin is allowed to read it.</summary>
public interface IHeldRecords
{
    /// <summary>One held record by key, or null when it is not held.</summary>
    Task<HeldRecord?> GetAsync(string key, CancellationToken ct);

    /// <summary>Every held record of a kind about one subject (an album's pressings, for example).</summary>
    IAsyncEnumerable<HeldRecord> BySubjectAsync(string subjectKey, string kind, CancellationToken ct);

    /// <summary>Members of the group that are not held.</summary>
    IReadOnlyList<string> Missing { get; }
}

/// <summary>A record as held: the provider's own JSON, untouched.</summary>
public record HeldRecord(string Key, string Kind, string RawJson)
{
    public string? SubjectKey { get; init; }
    public DateTime FetchedAt { get; init; }
}

/// <summary>A record to fetch. <see cref="Priority"/>: lower runs first.</summary>
public record RecordRef(string Key, string Kind)
{
    /// <summary>The id of the item this record is about (a pressing's album), null for a record shared by many.</summary>
    public string? SubjectKey { get; init; }
    /// <summary>The group (usually the album) that cannot be composed until this record is held or given up on.</summary>
    public string? GroupKey { get; init; }
    public int Priority { get; init; } = 3;
    /// <summary>How long a held copy stays current; null means never refetched on its own.</summary>
    public TimeSpan? RefreshAfter { get; init; }
    /// <summary>True for a record that is only worth holding for a library item, never for a person who shares the provider's id
    /// (an artist's list of releases means nothing for a credited musician with no albums here). Chronicle drops it for a person.</summary>
    public bool SkipForPeople { get; init; }
}

/// <summary>One record as the provider sent it. <see cref="RawJson"/> is kept whole.</summary>
public record ProviderRecord(string Key, string Kind, string RawJson)
{
    public string? SubjectKey { get; init; }
    public string? Title { get; init; }
    public string? Url { get; init; }
    /// <summary>Text the record table can be searched on.</summary>
    public string? SearchText { get; init; }
    /// <summary>A few labelled values shown in the record table without opening the record.</summary>
    public IReadOnlyList<RecordDetail> Summary { get; init; } = [];
    /// <summary>Keys of other records this one names (labels, people, ...), for the record to link to.</summary>
    public IReadOnlyList<string> References { get; init; } = [];
}

public record RecordDetail(string Label, string Value);

/// <summary>Why a record could not be had now.</summary>
public record RecordUnavailable(bool NotPermitted, DateTime? RetryAt, string Reason);

public record RecordFetch(IReadOnlyList<ProviderRecord> Records)
{
    /// <summary>More records this one leads to; queued unless already held and current.</summary>
    public IReadOnlyList<RecordRef> Further { get; init; } = [];
    /// <summary>Items listed beneath other items (an artist's albums), created by Chronicle if missing.</summary>
    public IReadOnlyList<ListedChild> Children { get; init; } = [];
    public RecordUnavailable? Unavailable { get; init; }
}

/// <summary>An item the provider lists beneath another: <see cref="ParentKey"/> is the provider's id of the parent.</summary>
public record ListedChild(string ParentKey, ProviderChild Child);

/// <summary>What a group adds to one item. <see cref="Key"/> is the provider's id of the item.</summary>
public record ItemContribution(string Key, MediaMetadata Partial)
{
    public ListedChild? CreateIfMissing { get; init; }
}

public record RecordComposition(IReadOnlyList<ItemContribution> Items)
{
    /// <summary>Records the composition itself makes (kept like any other record).</summary>
    public IReadOnlyList<ProviderRecord> Derived { get; init; } = [];
    /// <summary>Shared records (labels, companies) the group's album is shown with.</summary>
    public IReadOnlyList<string> SharedKeys { get; init; } = [];
    /// <summary>Keys the provider no longer lists; their records are marked delisted, not deleted.</summary>
    public IReadOnlyList<string> NoLongerListed { get; init; } = [];
}
