using Chronicle.Core.Models;
using Chronicle.Data;

namespace Chronicle.Services;

public interface IPersonResolutionService
{
    /// <summary>
    /// Records one credit: finds the person it belongs to (or creates one, only when nobody here can be them), records any
    /// newly supplied id and photo, and adds the media_credits row. When the person cannot be told apart from someone already
    /// here the row is added with no person and waits. Does NOT delete existing rows for (titleMediaItemId, source); a caller
    /// re-recording a title's credits clears those first, once.
    /// </summary>
    Task ResolveAndRecordCreditAsync(
        ChronicleDbContext db,
        int titleMediaItemId,
        string personName,
        string? externalPersonId,
        string source,
        string? profileImageUrl,
        string role,
        string? characterName,
        int? billingOrder,
        CancellationToken ct = default);

    /// <summary>
    /// <see cref="ResolveAndRecordCreditAsync"/> for a whole credit list at once: the same
    /// algorithm and rules, but people are looked up in a few queries and new person stubs are
    /// created in one save, instead of several queries and two saves per credit. Use it when
    /// recording a title's full cast and crew. Same caller contract: clear the title's existing
    /// rows for <paramref name="source"/> first; the credit rows themselves are added but not saved.
    /// </summary>
    Task ResolveAndRecordCreditsAsync(
        ChronicleDbContext db,
        int titleMediaItemId,
        IReadOnlyList<CreditToRecord> credits,
        string source,
        CancellationToken ct = default);

    /// <summary>
    /// The person for a name (and id) with no credit row involved, by the same rules; null when they cannot be placed.
    /// </summary>
    Task<MediaItem?> ResolvePersonOnlyAsync(
        ChronicleDbContext db, string personName, string? externalPersonId, string source,
        CancellationToken ct = default);

    /// <summary>
    /// Tries waiting credits again, for the given titles or (null) all of them. Returns how many found their person. A full
    /// pass clears the context's change tracker as it goes.
    /// </summary>
    Task<int> RetryWaitingCreditsAsync(ChronicleDbContext db, IReadOnlyCollection<int>? titleIds, CancellationToken ct = default);

    /// <summary>
    /// Fetches, once each, the provider's own record of people whose credits are waiting, up to <paramref name="maxRecords"/>.
    /// Returns how many were fetched.
    /// </summary>
    Task<int> GatherEvidenceAsync(ChronicleDbContext db, int maxRecords, CancellationToken ct = default);

    /// <summary>
    /// Feed path 1 of the design doc's Section 1.5: a person's own enrichment (Wikipedia's bio
    /// photo, TMDB's own /person/{id} profile picture plus its full alternate-photo gallery,
    /// ...) returning one or more photos for the person item directly, as opposed to a photo
    /// arriving via someone else's credit list. No-op if <paramref name="photos"/> is empty
    /// (blank/null URLs are filtered out).
    /// </summary>
    Task RecordOwnPortraitAsync(
        ChronicleDbContext db, MediaItem person, IEnumerable<(string Url, string? ThumbnailUrl)> photos,
        string source, CancellationToken ct = default);
}

/// <summary>One credit for <see cref="IPersonResolutionService.ResolveAndRecordCreditsAsync"/>.</summary>
public sealed record CreditToRecord(
    string PersonName,
    string? ExternalPersonId,
    string? ProfileImageUrl,
    string Role,
    string? CharacterName,
    int? BillingOrder);
