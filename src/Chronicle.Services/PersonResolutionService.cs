using System.Collections.Concurrent;
using Chronicle.Core.Helpers;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Services.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Chronicle.Services;

/// <summary>
/// Resolves a credit (cast/crew entry from a plugin's MediaMetadata, or a legacy Trakt import credit) onto a "people"-type
/// MediaItem. The rules for who a credit belongs to, and when a new person may be made at all, are in the gate
/// (PersonResolutionService.Gate.cs): a person is created only when it is certain nobody already here is them, and a credit
/// that cannot be placed waits with no person rather than risk a second record.
/// </summary>
public partial class PersonResolutionService(
    IPluginRegistry pluginRegistry,
    IMetadataResolutionService resolutionService,
    ILogger<PersonResolutionService> logger) : IPersonResolutionService
{
    // One lock per (people type, name key), shared by every worker: see PlaceAsync.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _personNameLocks = new();
    private static readonly TimeSpan NameLockTimeout = TimeSpan.FromSeconds(40);

    public async Task ResolveAndRecordCreditAsync(
        ChronicleDbContext db,
        int titleMediaItemId,
        string personName,
        string? externalPersonId,
        string source,
        string? profileImageUrl,
        string role,
        string? characterName,
        int? billingOrder,
        CancellationToken ct = default)
    {
        // One credit is a list of one: the same rules apply whichever way a credit arrives, including the title evidence that
        // decides whether a name match is the same person (see ResolveAndRecordCreditsAsync).
        if (string.IsNullOrWhiteSpace(personName))
            return;

        await ResolveAndRecordCreditsAsync(db, titleMediaItemId,
            [new CreditToRecord(personName, externalPersonId, profileImageUrl, role, characterName, billingOrder)], source, ct);
    }

    /// <summary>
    /// Places a title's whole credit list at once (a few set queries and one save for all new people, instead of several per
    /// credit) and adds the credit rows. A credit the gate cannot place gets a row with no person.
    /// </summary>
    public async Task ResolveAndRecordCreditsAsync(
        ChronicleDbContext db, int titleMediaItemId, IReadOnlyList<CreditToRecord> credits, string source,
        CancellationToken ct = default)
    {
        var list = credits.Where(c => !string.IsNullOrWhiteSpace(c.PersonName)).ToList();
        if (list.Count == 0) return;

        var people = await PlaceAsync(db, titleMediaItemId, list, source, ct);

        for (var i = 0; i < list.Count; i++)
        {
            var c = list[i];
            db.MediaCredits.Add(new MediaCredit
            {
                MediaItemId       = titleMediaItemId,
                PersonName        = c.PersonName,
                Role              = c.Role,
                CharacterName     = c.CharacterName,
                BillingOrder      = c.BillingOrder,
                Source            = source,
                ExternalPersonId  = c.ExternalPersonId,
                ProfileImageUrl   = c.ProfileImageUrl,
                PersonMediaItemId = people[i]?.Id,
            });
        }

        // Headshots, once per person (each call saves and re-resolves only if a photo is new).
        await RecordCreditPhotosAsync(db, list, people, source, ct);
    }

    /// <summary>
    /// Feed path 1 of Section 1.5 -- a person's own enrichment (Wikipedia's bio photo, TMDB's
    /// own /person/{id} profile picture plus its full alternate-photo gallery, ...) returning
    /// one or more photos for the person item directly. Previously unimplemented: only the
    /// "credited on someone else's title" feed path (above) ever wrote to person_headshots, so
    /// a person's own provider-returned photo never accumulated and PersonHeadshot stayed
    /// permanently empty for anyone who was only ever enriched directly (never yet credited on
    /// a scanned title). Confirmed live (2026-08-30) as a gap while wiring TMDB's own person
    /// endpoint. Accepts many URLs per call (not just the one primary poster) so a provider's
    /// full alternate gallery -- not just its single "current" pick -- becomes something the
    /// user can actually see and choose between.
    /// </summary>
    public async Task RecordOwnPortraitAsync(
        ChronicleDbContext db, MediaItem person, IEnumerable<(string Url, string? ThumbnailUrl)> photos,
        string source, CancellationToken ct = default)
    {
        var list = photos.Where(p => !string.IsNullOrWhiteSpace(p.Url))
            .GroupBy(p => p.Url).Select(g => g.First()).ToList();
        if (list.Count > 0)
            await RecordHeadshotsIfNewAsync(db, person, list, source, ct);
    }

    /// <summary>
    /// INSERT-only, never overwritten (see PersonHeadshot's own doc) -- a duplicate
    /// (person, url) pair is simply skipped rather than erroring, since re-discovering the same
    /// photo on re-enrichment is routine, not exceptional. Checks BOTH the database and this
    /// DbContext's own not-yet-saved Added entries -- e.g. a person credited under both Cast and
    /// Crew in the same enrichment result (an actor who's also Executive Producer) can have the
    /// identical url resolved twice within one batch, before the caller's single SaveChangesAsync
    /// at the end of its own loop -- a DB-only check can't see the first (still-pending) insert,
    /// so both get added and the unique index on (person_media_item_id, url) throws at save
    /// time. Confirmed live (2026-08-30): a real Force-refresh against TMDB hit exactly this.
    /// Batched: every genuinely-new url in <paramref name="urls"/> is inserted, then the whole
    /// batch is flushed and resolved ONCE -- calling SaveChangesAsync/ResolveAsync per url would
    /// mean one extra DB round-trip per alternate photo in a provider's full gallery (TMDB alone
    /// can return dozens).
    /// </summary>
    private async Task RecordHeadshotsIfNewAsync(
        ChronicleDbContext db, MediaItem person, IReadOnlyList<(string Url, string? ThumbnailUrl)> photos,
        string source, CancellationToken ct)
    {
        var anyNew = false;

        // Seen = the same PICTURE, not the same URL (HeadshotImageKey): one TMDB file arrives as h632, w500 and
        // original, and a photo the user hid must not come back under another size. The person's rows are read once
        // per call rather than once per candidate photo.
        var seenKeys = (await db.PersonHeadshots
                .Where(h => h.PersonMediaItemId == person.Id).Select(h => h.Url).ToListAsync(ct))
            .Select(HeadshotImageKey.Of).ToHashSet();
        foreach (var pending in db.ChangeTracker.Entries<PersonHeadshot>()
                     .Where(e => e.State == EntityState.Added && e.Entity.PersonMediaItemId == person.Id))
            seenKeys.Add(HeadshotImageKey.Of(pending.Entity.Url));

        foreach (var (url, thumbnailUrl) in photos)
        {
            if (!seenKeys.Add(HeadshotImageKey.Of(url)))
                continue;

            db.PersonHeadshots.Add(new PersonHeadshot
            {
                PersonMediaItemId = person.Id,
                Url               = url,
                ThumbnailUrl      = thumbnailUrl,
                Source            = source,
            });
            anyNew = true;
        }

        if (!anyNew)
            return;

        // A brand-new headshot doesn't do anything on its own -- MetadataResolutionService.
        // ResolveAsync is what actually promotes a person_headshots row onto the person's own
        // PosterUrl column (Section 1.5's special-cased poster_url resolution for "people"-type
        // items). Needs MediaType loaded -- ResolveAsync branches on item.MediaType?.Name, and
        // neither caller reliably has it populated already.
        if (person.MediaType is null)
            await db.Entry(person).Reference(p => p.MediaType).LoadAsync(ct);
        // Flush the headshot inserts first -- ResolveAsync's poster_url resolution reads
        // person_headshots back via a real query (GetLatestHeadshotUrlAsync), which (like the
        // duplicate checks above) only sees committed rows, not this same batch's still-pending
        // Add.
        await db.SaveChangesAsync(ct);
        await resolutionService.ResolveAsync(person, db, ct);
    }

    /// <summary>The gate for a person with no title: null when they cannot be placed without risking a second record.</summary>
    public async Task<MediaItem?> ResolvePersonOnlyAsync(
        ChronicleDbContext db, string personName, string? externalPersonId, string source, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(personName)) return null;
        var people = await PlaceAsync(db, null, [new CreditToRecord(personName, externalPersonId, null, "", null, null)], source, ct);
        if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct);
        return people[0];
    }

    /// <summary>
    /// Unlike every other media type, "people" has no single plugin that owns registering it --
    /// cast/crew credits come from whichever provider (TMDB, MusicBrainz, Hardcover, ...) is
    /// enriching the title being credited, so nothing in the normal plugin-media-type-sync path
    /// (PluginHostService.SyncMediaTypesFromPluginsAsync) ever creates this row. Self-heals by
    /// creating it here, the first time anyone is ever credited, instead of requiring an install
    /// step that doesn't otherwise exist. IsTrackable = false: a person is a reference/catalog
    /// entry credited on other media, never something tracked/watched on its own -- see
    /// MediaType.IsTrackable.
    /// </summary>
    private static async Task<int> GetPeopleMediaTypeIdAsync(ChronicleDbContext db, CancellationToken ct) =>
        await BuiltInMediaTypes.EnsurePersonTypeAsync(db, ct);

    private async Task SeedEnrichmentRowsAsync(ChronicleDbContext db, int personMediaItemId, CancellationToken ct, bool save = true)
    {
        var toAdd = new List<MediaItemEnrichment>();
        foreach (var (pluginId, provider, _) in pluginRegistry.GetMetadataProviderEntries())
        {
            var supported = provider.GetSupportedMediaTypes()
                .Any(t => MediaTypeRegistry.IsPersonType(t.MediaTypeName));
            if (!supported) continue;

            toAdd.Add(new MediaItemEnrichment
            {
                MediaItemId = personMediaItemId,
                PluginId    = pluginId,
                Status      = EnrichmentStatus.Pending,
                MaxRetries  = 3,
            });
        }

        if (toAdd.Count > 0)
        {
            db.MediaEnrichments.AddRange(toAdd);
            if (save) await db.SaveChangesAsync(ct);
        }
    }
}
