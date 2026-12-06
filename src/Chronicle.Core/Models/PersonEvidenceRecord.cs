namespace Chronicle.Core.Models;

/// <summary>
/// A provider's own record of a person, fetched once because a credit could not be placed by name alone. Kept as received: it is
/// what decides whether that provider's person is one Chronicle already has.
/// </summary>
public class PersonEvidenceRecord
{
    public int      Id         { get; set; }
    public string   Source     { get; set; } = string.Empty;
    public string   ExternalId { get; set; } = string.Empty;
    /// <summary>The provider's MediaMetadata for the person, serialized.</summary>
    public string   RecordJson { get; set; } = "{}";
    /// <summary>The provider's filmography for the person (ProviderPersonCredit[]), serialized.</summary>
    public string   CreditsJson { get; set; } = "[]";
    public DateTime FetchedAt  { get; set; } = DateTime.UtcNow;
}
