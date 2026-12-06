namespace Chronicle.Core.Models;

/// <summary>States of a <see cref="ProviderRecord"/> row, which is both a held record and a place in the fetch queue.</summary>
public static class ProviderRecordState
{
    public const string Queued = "Queued";
    public const string Held = "Held";
    public const string Failed = "Failed";
    public const string Gone = "Gone";
    public const string NotPermitted = "NotPermitted";
}

/// <summary>
/// One record a provider plugin described, kept as received (see docs/plans/2026-12-05-discogs-host-changes.md section 1). A row is
/// created when a record is asked for and holds its content once fetched. Nothing is deleted when the provider stops returning it:
/// <see cref="GoneAt"/> or <see cref="DelistedAt"/> is set instead.
/// </summary>
public class ProviderRecord
{
    public int      Id                  { get; set; }
    public string   PluginId            { get; set; } = string.Empty;
    /// <summary>The provider's own key for the record; unique with <see cref="PluginId"/>.</summary>
    public string   Key                 { get; set; } = string.Empty;
    /// <summary>Free text, the provider's name for the kind of record ("release", "label", ...).</summary>
    public string   Kind                { get; set; } = string.Empty;
    /// <summary>The provider's id of the item this record is about (a pressing's album); null for a record shared by many.</summary>
    public string?  SubjectKey          { get; set; }
    /// <summary>Set for a record obtained with one person's credential that reflects their account; only that user may see it.</summary>
    public int?     OwnerUserId         { get; set; }
    public string   State               { get; set; } = ProviderRecordState.Queued;
    /// <summary>Lower runs first: 0 asked for by a person, 1 albums of library artists, 2 pressings of albums with files, 3 other pressings, 4 people and labels, 5 other.</summary>
    public int      Priority            { get; set; } = 3;
    public DateTime DueAt               { get; set; } = DateTime.UtcNow;
    public int      Attempts            { get; set; }
    public string?  LastError           { get; set; }
    public int?     RefreshAfterSeconds { get; set; }
    public string?  GroupKey            { get; set; }
    public string?  Title               { get; set; }
    public string?  Url                 { get; set; }
    public string?  SummaryJson         { get; set; }
    public string?  SearchText          { get; set; }
    public string?  ReferencesJson      { get; set; }
    public DateTime RequestedAt         { get; set; } = DateTime.UtcNow;
    public DateTime? FetchedAt          { get; set; }
    public DateTime? ConfirmedAt        { get; set; }
    public DateTime? GoneAt             { get; set; }
    public DateTime? DelistedAt         { get; set; }

    public ICollection<ProviderRecordVersion> Versions { get; set; } = [];
}

/// <summary>One saved content of a record. A new row only when the hash of the canonical JSON differs.</summary>
public class ProviderRecordVersion
{
    public int      Id          { get; set; }
    public int      RecordId    { get; set; }
    public ProviderRecord? Record { get; set; }
    /// <summary>The record's JSON, gzip-compressed.</summary>
    public byte[]   Content     { get; set; } = [];
    public string   ContentHash { get; set; } = string.Empty;
    public DateTime FetchedAt   { get; set; } = DateTime.UtcNow;
}

/// <summary>What still has to be worked out for a set of records (usually one album and its pressings).</summary>
public class ProviderRecordGroup
{
    public int      Id            { get; set; }
    public string   PluginId      { get; set; } = string.Empty;
    public string   GroupKey      { get; set; } = string.Empty;
    public string?  SubjectKey    { get; set; }
    /// <summary>Waiting (members still queued), Dirty (to compose), Composed, Failed.</summary>
    public string   State         { get; set; } = ProviderGroupState.Waiting;
    public int      Attempts      { get; set; }
    public string?  LastError     { get; set; }
    /// <summary>Keys of shared records (labels, companies) the group's album is shown with.</summary>
    public string?  SharedKeysJson { get; set; }
    public DateTime? ComposedAt   { get; set; }

    public ICollection<ProviderRecordGroupMember> Members { get; set; } = [];
}

public static class ProviderGroupState
{
    public const string Waiting = "Waiting";
    public const string Dirty = "Dirty";
    public const string Composed = "Composed";
    public const string Failed = "Failed";
}

/// <summary>A record belongs to every group that names it, so a record shared by two groups is in both.</summary>
public class ProviderRecordGroupMember
{
    public int GroupId  { get; set; }
    public ProviderRecordGroup? Group { get; set; }
    public int RecordId { get; set; }
    public ProviderRecord? Record { get; set; }
}
