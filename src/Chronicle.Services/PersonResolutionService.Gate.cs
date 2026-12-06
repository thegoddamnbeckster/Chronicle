using System.Globalization;
using System.Text.Json;
using Chronicle.Core.Helpers;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Chronicle.Services;

/// <summary>
/// The one gate. Nothing here belongs to any one plugin: the rules read only what every provider shares (names, ids,
/// cross-references, dates, photos, titles, filmographies), evidence is taken from whichever installed providers know either
/// side, and with no provider able to say anything a doubtful credit simply waits. Every automatic path that can create a person comes through <see cref="PlaceAsync"/>.
///
/// <list type="bullet">
/// <item>Candidates: anyone holding the credit's id, anyone sharing any <see cref="PersonNameKeys"/> key with a name known for
/// the credit, and anyone the title's other credits point at.</item>
/// <item>Nobody under any key: a new person.</item>
/// <item>Exactly one candidate proven to be them: that person.</item>
/// <item>Every candidate proven not to be them: a new person, each pair dismissed so it never reaches the duplicates list.</item>
/// <item>A credit with no id and exactly one candidate under the name itself: that person.</item>
/// <item>Anything else: no person is created and none linked. The credit waits and is tried again when there is more to go on.</item>
/// </list>
/// </summary>
public partial class PersonResolutionService
{
    private enum Verdict { Proven, Disproven, Unknown }

    private sealed record TitleCredit(int PersonId, string Name, string Role, string? Character, string Source);

    private sealed class Candidate(MediaItem person)
    {
        public MediaItem Person { get; } = person;
        /// <summary>The person's name and aliases, as loose keys.</summary>
        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);
        /// <summary>Every wide key of those names.</summary>
        public HashSet<string> Keys { get; } = new(StringComparer.Ordinal);
        public List<(string Source, string Id)> Ids { get; } = [];
        public HashSet<string> Photos { get; } = new(StringComparer.Ordinal);
        /// <summary>Ids the person's records point at elsewhere: the cross-references any provider stored on them.</summary>
        public HashSet<(string Source, string Id)> Refs { get; } = new(RefComparer.Instance);
        /// <summary>What providers' own records of this person say (fetched while a credit was waiting on them).</summary>
        public List<Evidence> Records { get; } = [];

        public void AddName(string name)
        {
            var loose = MediaItemNormalizer.NormalizeNameLoose(name);
            if (loose.Length > 0) Names.Add(loose);
            Keys.UnionWith(PersonNameKeys.For(name));
        }
    }

    /// <summary>What a provider's own record of a person says, in the form it is compared in.</summary>
    private sealed record Evidence(
        List<string> Names, DateOnly? Born, DateOnly? Died, int? BornYear, HashSet<string> Photos, List<ProviderPersonCredit> Films,
        HashSet<(string Source, string Id)> Refs);

    /// <summary>Cross-references compare without regard to case, but keep it: the database lookup by id does not fold case.</summary>
    private sealed class RefComparer : IEqualityComparer<(string Source, string Id)>
    {
        public static readonly RefComparer Instance = new();
        public bool Equals((string Source, string Id) a, (string Source, string Id) b) =>
            string.Equals(a.Source, b.Source, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Source, string Id) r) => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(r.Source), StringComparer.OrdinalIgnoreCase.GetHashCode(r.Id));
    }

    private static string? ExtIdOf(CreditToRecord c) => string.IsNullOrWhiteSpace(c.ExternalPersonId) ? null : c.ExternalPersonId;

    /// <summary>
    /// Finds or creates the person for each credit, saving new people, ids and aliases; null where the credit has to wait. Name
    /// locks cover every key of every name that might create someone, so two workers cannot each create the same person.
    /// <paramref name="titleMediaItemId"/> is null when there is no title to take evidence from.
    /// </summary>
    private async Task<MediaItem?[]> PlaceAsync(
        ChronicleDbContext db, int? titleMediaItemId, IReadOnlyList<CreditToRecord> list, string source, CancellationToken ct)
    {
        var peopleTypeId = await GetPeopleMediaTypeIdAsync(db, ct);
        var people = new MediaItem?[list.Count];
        var extIds = list.Select(ExtIdOf).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

        var evidence = await LoadEvidenceAsync(db, source, extIds, ct);
        var keys = list.Select(c =>
        {
            var set = new HashSet<string>(PersonNameKeys.For(c.PersonName), StringComparer.Ordinal);
            if (ExtIdOf(c) is { } x && evidence.TryGetValue(x, out var e))
                foreach (var n in e.Names) set.UnionWith(PersonNameKeys.For(n));
            return set;
        }).ToList();

        var known = await PeopleByIdAsync(db, source, peopleTypeId, extIds, ct);
        var lockKeys = list.Select((c, i) => (Id: ExtIdOf(c), i))
            .Where(x => x.Id is null || !known.ContainsKey(x.Id))
            .SelectMany(x => keys[x.i])
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        var held = new List<SemaphoreSlim>();
        var missed = new HashSet<string>(StringComparer.Ordinal);
        var created = new List<MediaItem>();
        var dismissals = new List<(MediaItem New, MediaItem Other)>();
        try
        {
            // Taken in sorted order, so two lists cannot deadlock; one shared deadline, so a long list cannot wait for hours.
            var deadline = DateTime.UtcNow + NameLockTimeout;
            foreach (var key in lockKeys)
            {
                var sem = _personNameLocks.GetOrAdd($"{peopleTypeId}|{key}", _ => new SemaphoreSlim(1, 1));
                var left = deadline - DateTime.UtcNow;
                if (await sem.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, ct)) held.Add(sem);
                else missed.Add(key);
            }
            if (missed.Count > 0)
                logger.LogWarning("PersonResolutionService: {Count} name lock(s) not free in {Seconds}s; those credits wait",
                    missed.Count, NameLockTimeout.TotalSeconds);

            // Read again under the locks: another worker may just have saved these people.
            known = await PeopleByIdAsync(db, source, peopleTypeId, extIds, ct);

            var byKey = await FindByKeysAsync(db, peopleTypeId, list, keys, ct);

            // What is already credited on this title: by other providers, and by this one before (rows being re-recorded).
            var credited = titleMediaItemId is { } tid
                ? await (from k in db.MediaCredits.AsNoTracking()
                         where k.MediaItemId == tid && k.PersonMediaItemId != null
                         select new TitleCredit(k.PersonMediaItemId!.Value, k.PersonName, k.Role, k.CharacterName, k.Source ?? ""))
                    .ToListAsync(ct)
                : [];
            var onTitle = credited.Where(t => t.Source != source).ToList();
            var before = credited.Where(t => t.Source == source).ToList();

            // Whoever holds an id a credit's own record points at, under whatever name.
            var linked = await LinkedPeopleAsync(db, evidence, ct);

            var candidates = await LoadCandidatesAsync(db, peopleTypeId,
                byKey.Values.SelectMany(v => v).Concat(onTitle.Select(t => t.PersonId)).Concat(linked.Values.SelectMany(v => v))
                    .Distinct().ToList(), ct);
            var tree = await TitleTree.LoadAsync(db, titleMediaItemId, candidates, ct);

            var newOnes = new List<Candidate>();
            var byExtId = new Dictionary<string, Candidate>(StringComparer.Ordinal);
            foreach (var (extId, person) in known)
                byExtId[extId] = candidates.TryGetValue(person.Id, out var existing) ? existing : new Candidate(person);

            for (var i = 0; i < list.Count; i++)
            {
                var c = list[i];
                var extId = ExtIdOf(c);
                if (extId is not null && byExtId.TryGetValue(extId, out var byId))
                {
                    people[i] = byId.Person;
                    continue;
                }

                var loose = MediaItemNormalizer.NormalizeNameLoose(c.PersonName);
                if (loose.Length == 0 || keys[i].Overlaps(missed)) continue;

                var ids = keys[i].SelectMany(k => byKey.TryGetValue(k, out var s) ? s : Enumerable.Empty<int>()).ToHashSet();
                foreach (var t in onTitle)
                    if (SameCredit(c, t, out _)) ids.Add(t.PersonId);
                if (extId is not null && linked.TryGetValue(extId, out var pointedAt)) ids.UnionWith(pointedAt);
                var mine = new List<Candidate>();
                foreach (var id in ids.Order())
                    if (candidates.TryGetValue(id, out var found)) mine.Add(found);
                mine.AddRange(newOnes.Where(n => n.Keys.Overlaps(keys[i])));

                var e = extId is not null ? evidence.GetValueOrDefault(extId) : null;
                var judged = mine.Select(m => (Candidate: m, Verdict: Judge(c, extId, loose, e, source, m, onTitle, before, tree))).ToList();
                var proven = judged.Where(j => j.Verdict == Verdict.Proven).Select(j => j.Candidate).ToList();

                Candidate? chosen = null;
                var create = mine.Count == 0;
                if (proven.Count == 1) chosen = proven[0];
                else if (proven.Count == 0 && mine.Count > 0)
                {
                    var named = judged.Where(j => j.Verdict != Verdict.Disproven && j.Candidate.Names.Contains(loose))
                        .Select(j => j.Candidate).ToList();
                    if (extId is null && named.Count == 1) chosen = named[0];
                    else create = judged.All(j => j.Verdict == Verdict.Disproven);
                }

                if (create)
                {
                    var person = new MediaItem
                    {
                        MediaTypeId    = peopleTypeId,
                        Name           = c.PersonName,
                        NormalizedName = MediaItemNormalizer.NormalizeName(c.PersonName),
                        HierarchyLevel = 0,
                        IsStub         = true,
                        CreatedAt      = DateTime.UtcNow,
                        UpdatedAt      = DateTime.UtcNow,
                    };
                    db.MediaItems.Add(person);
                    created.Add(person);
                    dismissals.AddRange(mine.Select(m => (person, m.Person)));
                    chosen = new Candidate(person);
                    chosen.AddName(c.PersonName);
                    newOnes.Add(chosen);
                }
                if (chosen is null) continue;

                // Record the id and every name this credit brought.
                if (extId is not null)
                {
                    if (!chosen.Ids.Contains((source, extId)))
                    {
                        db.MediaExternalIds.Add(new MediaExternalId { MediaItem = chosen.Person, Source = source, ExternalId = extId });
                        chosen.Ids.Add((source, extId));
                    }
                    byExtId[extId] = chosen;
                }
                foreach (var name in new[] { c.PersonName }.Concat(e?.Names ?? []))
                {
                    var key = MediaItemNormalizer.NormalizeNameLoose(name);
                    if (key.Length == 0 || chosen.Names.Contains(key) ||
                        key == MediaItemNormalizer.NormalizeNameLoose(chosen.Person.Name)) continue;
                    db.MediaItemAliases.Add(new MediaItemAlias
                        { MediaItem = chosen.Person, Alias = name.Trim(), Source = $"credit:{source}", CreatedAt = DateTime.UtcNow });
                    chosen.AddName(name);
                }
                if (!string.IsNullOrWhiteSpace(c.ProfileImageUrl)) chosen.Photos.Add(HeadshotImageKey.Of(c.ProfileImageUrl));
                people[i] = chosen.Person;
            }

            // A credit that waited, whose id a later credit in the same list placed.
            for (var i = 0; i < list.Count; i++)
                if (people[i] is null && ExtIdOf(list[i]) is { } x && byExtId.TryGetValue(x, out var later))
                    people[i] = later.Person;

            // One save for every new person (with ids and aliases), still under the locks.
            if (db.ChangeTracker.HasChanges())
                await db.SaveChangesAsync(ct);
            if (dismissals.Count > 0)
            {
                foreach (var (a, b) in dismissals.Select(d => (Math.Min(d.New.Id, d.Other.Id), Math.Max(d.New.Id, d.Other.Id))).Distinct())
                    db.MediaItemDuplicateDismissals.Add(new MediaItemDuplicateDismissal { ItemAId = a, ItemBId = b, DismissedAt = DateTime.UtcNow });
                await db.SaveChangesAsync(ct);
            }
        }
        finally
        {
            foreach (var sem in held) sem.Release();
        }

        // Enrichment rows for the new people (added here, saved with the caller's credit rows).
        foreach (var person in created)
        {
            await SeedEnrichmentRowsAsync(db, person.Id, ct, save: false);
            logger.LogInformation(
                "PersonResolutionService: created new person stub {PersonId} \"{Name}\" (first credited via {Source})",
                person.Id, person.Name, source);
        }
        return people;
    }

    /// <summary>The same role, and the rule the cast list uses (<see cref="CastCollapser.SameOnTitle"/>).</summary>
    private static bool SameCredit(CreditToRecord c, TitleCredit t, out bool sameCharacter)
    {
        var mine = CastCollapser.NormalizedCharacters([(c.Role, c.CharacterName)]);
        var theirs = CastCollapser.NormalizedCharacters([(t.Role, t.Character)]);
        sameCharacter = mine.Overlaps(theirs);
        return string.Equals(t.Role, c.Role, StringComparison.OrdinalIgnoreCase)
            && CastCollapser.SameOnTitle(c.PersonName, mine, new HashSet<string>(), t.Name, theirs, new HashSet<string> { t.Source.ToLowerInvariant() });
    }

    private static Verdict Judge(
        CreditToRecord c, string? extId, string loose, Evidence? e, string source, Candidate m,
        List<TitleCredit> onTitle, List<TitleCredit> before, TitleTree tree)
    {
        var person = m.Person;
        var born = person.BirthDate is { } pb ? DateOnly.FromDateTime(pb) : (DateOnly?)null;
        var died = person.DeathDate is { } pd ? DateOnly.FromDateTime(pd) : (DateOnly?)null;

        born ??= m.Records.Select(r => r.Born).FirstOrDefault(d => d is not null);
        died ??= m.Records.Select(r => r.Died).FirstOrDefault(d => d is not null);

        // Dates first: two people who share everything else but were born years apart are two people.
        var gap = Tunables.Int(Tunables.YearConflictGap);
        bool YearsApart(DateOnly? a, DateOnly? b) => a is { } x && b is { } y && Math.Abs(x.Year - y.Year) >= gap;
        if (e is not null)
        {
            if (YearsApart(e.Born, born) || YearsApart(e.Died, died)) return Verdict.Disproven;
            if (e.Born is null && e.BornYear is { } y && born is { } b && Math.Abs(b.Year - y) >= gap)
                return Verdict.Disproven;
        }

        // A cross-reference between the two records, stored by any provider on either side.
        if (extId is not null && m.Refs.Contains((source, extId))) return Verdict.Proven;
        if (e is not null && m.Ids.Any(x => e.Refs.Contains((x.Source, x.Id)))) return Verdict.Proven;

        // Dates that differ, but not by years: one source is wrong or these are two people. Only a cross-reference settles it.
        if (e is not null && ((e.Born is not null && born is not null && e.Born != born) ||
                              (e.Died is not null && died is not null && e.Died != died)))
            return Verdict.Unknown;

        var otherId = extId is not null &&
            (m.Ids.Any(x => x.Source == source && x.Id != extId) ||
             m.Refs.Any(x => string.Equals(x.Source, source, StringComparison.OrdinalIgnoreCase)));

        if (person.Id != 0)
        {
            foreach (var t in onTitle)
                if (t.PersonId == person.Id && SameCredit(c, t, out var sameCharacter) && (!otherId || sameCharacter))
                    return Verdict.Proven;
        }
        else if (!otherId && m.Names.Contains(loose)) return Verdict.Proven;   // created from this same list, so on this title

        // This provider's earlier credit of this name in this role on this title was theirs.
        if (!otherId && person.Id != 0 && before.Any(t => t.PersonId == person.Id &&
                string.Equals(t.Role, c.Role, StringComparison.OrdinalIgnoreCase) &&
                MediaItemNormalizer.NormalizeNameLoose(t.Name) == loose))
            return Verdict.Proven;

        if (!string.IsNullOrWhiteSpace(c.ProfileImageUrl) && m.Photos.Contains(HeadshotImageKey.Of(c.ProfileImageUrl))) return Verdict.Proven;
        if (!otherId && m.Names.Contains(loose) && tree.Shares(person.Id, c.Role)) return Verdict.Proven;
        // Another provider's filmography of this very person lists this very title in this role.
        if (!otherId && tree.ListsThisTitle(person.Id, c.Role)) return Verdict.Proven;

        if (e is not null)
        {
            if (e.Born is not null && e.Born == born) return Verdict.Proven;
            if (e.Died is not null && e.Died == died) return Verdict.Proven;
            if (m.Photos.Overlaps(e.Photos)) return Verdict.Proven;
            if (tree.SharesFilm(person.Id, e.Films)) return Verdict.Proven;
            // This provider calls them somebody else, and nothing in its own record says otherwise.
            if (otherId) return Verdict.Disproven;
        }
        return Verdict.Unknown;
    }

    /// <summary>
    /// The two proofs that need other titles: the same role under the same top item (an artist's other albums, a show's other
    /// episodes), and a provider's filmography meeting what a person is already credited on.
    /// </summary>
    private sealed class TitleTree
    {
        private readonly HashSet<(int Person, string Role)> _sameTree = [];
        private readonly HashSet<(int Person, string Source, string Id, string Role)> _films = [];
        private readonly HashSet<(int Person, string Role)> _listsTitle = [];

        private static string Fold(string s) => s.Trim().ToLowerInvariant();

        public bool Shares(int personId, string role) => _sameTree.Contains((personId, Fold(role)));

        public bool SharesFilm(int personId, List<ProviderPersonCredit> films) =>
            films.Any(f => _films.Contains((personId, Fold(f.Source), Fold(f.ExternalId), Fold(f.Role))));

        public bool ListsThisTitle(int personId, string role) => _listsTitle.Contains((personId, Fold(role)));

        public static async Task<TitleTree> LoadAsync(
            ChronicleDbContext db, int? titleId, Dictionary<int, Candidate> candidates, CancellationToken ct)
        {
            var tree = new TitleTree();
            if (candidates.Count == 0) return tree;

            var titleIds = titleId is null ? [] : (await db.MediaExternalIds.AsNoTracking().Where(x => x.MediaItemId == titleId)
                    .Select(x => new { x.Source, x.ExternalId }).ToListAsync(ct))
                .Select(x => (Fold(x.Source), Fold(x.ExternalId))).ToHashSet();
            // A filmography is a provider's own list; an ordinary credit here never counts as one.
            void Filmography(int person, string filmSource, string filmId, string role)
            {
                var film = (person, Fold(filmSource), Fold(filmId), Fold(role));
                tree._films.Add(film);
                if (titleIds.Contains((film.Item2, film.Item3))) tree._listsTitle.Add((person, film.Item4));
            }

            var credits = new List<(int Person, int Item, string Role)>();
            foreach (var chunk in candidates.Keys.Chunk(500))
                credits.AddRange((await db.MediaCredits.AsNoTracking()
                        .Where(k => k.PersonMediaItemId != null && chunk.Contains(k.PersonMediaItemId.Value))
                        .Select(k => new { Person = k.PersonMediaItemId!.Value, k.MediaItemId, k.Role }).ToListAsync(ct))
                    .Select(k => (k.Person, k.MediaItemId, Fold(k.Role))));

            var itemIds = credits.Select(k => k.Item).Distinct().ToList();
            var externals = new List<(int Item, string Source, string Id)>();
            foreach (var chunk in itemIds.Chunk(500))
                externals.AddRange((await db.MediaExternalIds.AsNoTracking().Where(x => chunk.Contains(x.MediaItemId))
                        .Select(x => new { x.MediaItemId, x.Source, x.ExternalId }).ToListAsync(ct))
                    .Select(x => (x.MediaItemId, Fold(x.Source), Fold(x.ExternalId))));
            var byItem = externals.ToLookup(x => x.Item);
            foreach (var k in credits)
                foreach (var x in byItem[k.Item])
                    tree._films.Add((k.Person, x.Source, x.Id, k.Role));
            foreach (var chunk in candidates.Keys.Chunk(500))
                foreach (var f in await db.PersonProviderCredits.AsNoTracking().Where(f => chunk.Contains(f.PersonMediaItemId))
                             .Select(f => new { f.PersonMediaItemId, f.Source, f.ExternalId, f.Role }).ToListAsync(ct))
                    Filmography(f.PersonMediaItemId, f.Source, f.ExternalId, f.Role);
            foreach (var (personId, candidate) in candidates)
                foreach (var f in candidate.Records.SelectMany(r => r.Films))
                    Filmography(personId, f.Source, f.ExternalId, f.Role);

            // Under the same top item, for a type that really is a hierarchy (not one whose parents are collections).
            if (titleId is null) return tree;
            var title = await db.MediaItems.AsNoTracking().Where(m => m.Id == titleId)
                .Select(m => new { m.Id, m.MediaType!.HierarchyLevels, m.MediaType.SupportsCollections }).FirstOrDefaultAsync(ct);
            if (title is null || title.HierarchyLevels < 2 || title.SupportsCollections) return tree;

            var parent = new Dictionary<int, int?>();
            var frontier = itemIds.Append(title.Id).Distinct().ToList();
            while (frontier.Count > 0)
            {
                foreach (var chunk in frontier.Chunk(500))
                    foreach (var m in await db.MediaItems.AsNoTracking().Where(m => chunk.Contains(m.Id))
                                 .Select(m => new { m.Id, m.ParentId }).ToListAsync(ct))
                        parent[m.Id] = m.ParentId;
                frontier = frontier.Select(id => parent.GetValueOrDefault(id)).OfType<int>()
                    .Where(id => !parent.ContainsKey(id)).Distinct().ToList();
            }
            int Root(int id)
            {
                for (var depth = 0; depth < 10 && parent.GetValueOrDefault(id) is { } up; depth++) id = up;
                return id;
            }
            var mine = Root(title.Id);
            foreach (var k in credits)
                if (Root(k.Item) == mine) tree._sameTree.Add((k.Person, k.Role));
            return tree;
        }
    }

    private static async Task<Dictionary<string, MediaItem>> PeopleByIdAsync(
        ChronicleDbContext db, string source, int peopleTypeId, List<string> extIds, CancellationToken ct)
    {
        var found = new Dictionary<string, MediaItem>(StringComparer.Ordinal);
        foreach (var chunk in extIds.Chunk(500))
        {
            var rows = await db.MediaExternalIds
                .Where(x => x.Source == source && chunk.Contains(x.ExternalId)
                            && x.MediaItem != null && x.MediaItem.MediaTypeId == peopleTypeId)
                .OrderBy(x => x.MediaItemId)
                .Select(x => new { x.ExternalId, Person = x.MediaItem! })
                .ToListAsync(ct);
            foreach (var r in rows) found.TryAdd(r.ExternalId, r.Person);
        }
        // Added to this context and not yet saved.
        foreach (var e in db.ChangeTracker.Entries<MediaExternalId>()
                     .Where(e => e.State == EntityState.Added && e.Entity.Source == source && e.Entity.MediaItem is not null))
            if (extIds.Contains(e.Entity.ExternalId) && e.Entity.MediaItem!.MediaTypeId == peopleTypeId)
                found.TryAdd(e.Entity.ExternalId, e.Entity.MediaItem);
        return found;
    }

    /// <summary>
    /// Who is filed under each key. The stored name columns are read as well as the key table: they find a person whose keys were
    /// never written (a name changed by a bulk update). Ids by name first and the type checked here: asking for whole people
    /// filtered by type AND name made SQLite walk the type index on the live library.
    /// </summary>
    private static async Task<Dictionary<string, HashSet<int>>> FindByKeysAsync(
        ChronicleDbContext db, int peopleTypeId, IReadOnlyList<CreditToRecord> list, List<HashSet<string>> keys, CancellationToken ct)
    {
        var byKey = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        void Found(string key, int id) => (byKey.TryGetValue(key, out var s) ? s : byKey[key] = []).Add(id);

        var allKeys = keys.SelectMany(k => k).Distinct(StringComparer.Ordinal).ToList();
        foreach (var chunk in allKeys.Chunk(500))
        {
            foreach (var row in await db.PersonNameKeys.AsNoTracking().Where(k => chunk.Contains(k.Key))
                         .Select(k => new { k.Key, k.PersonItemId }).ToListAsync(ct))
                Found(row.Key, row.PersonItemId);
            foreach (var m in await db.MediaItems.Where(m => chunk.Contains(m.NormalizedNameLoose!))
                         .Select(m => new { m.Id, m.NormalizedNameLoose, m.MediaTypeId }).ToListAsync(ct))
                if (m.MediaTypeId == peopleTypeId) Found(m.NormalizedNameLoose!, m.Id);
        }
        var norms = list.Select(c => MediaItemNormalizer.NormalizeName(c.PersonName)).Where(n => n.Length > 0).Distinct().ToList();
        foreach (var chunk in norms.Chunk(500))
            foreach (var m in await db.MediaItems.Where(m => chunk.Contains(m.NormalizedName!))
                         .Select(m => new { m.Id, m.Name, m.MediaTypeId }).ToListAsync(ct))
                if (m.MediaTypeId == peopleTypeId) Found(MediaItemNormalizer.NormalizeNameLoose(m.Name), m.Id);
        return byKey;
    }

    private static async Task<Dictionary<int, Candidate>> LoadCandidatesAsync(
        ChronicleDbContext db, int peopleTypeId, List<int> ids, CancellationToken ct)
    {
        var result = new Dictionary<int, Candidate>();
        foreach (var chunk in ids.Chunk(500))
            foreach (var m in await db.MediaItems.Where(m => chunk.Contains(m.Id)).ToListAsync(ct))
                if (m.MediaTypeId == peopleTypeId)
                {
                    var candidate = result[m.Id] = new Candidate(m);
                    candidate.AddName(m.Name);
                }
        foreach (var chunk in result.Keys.Chunk(500))
        {
            foreach (var a in await db.MediaItemAliases.AsNoTracking().Where(a => chunk.Contains(a.MediaItemId))
                         .Select(a => new { a.MediaItemId, a.Alias }).ToListAsync(ct))
                result[a.MediaItemId].AddName(a.Alias);
            foreach (var x in await db.MediaExternalIds.AsNoTracking().Where(x => chunk.Contains(x.MediaItemId))
                         .Select(x => new { x.MediaItemId, x.Source, x.ExternalId }).ToListAsync(ct))
                result[x.MediaItemId].Ids.Add((x.Source, x.ExternalId));
            // A photo recorded under a source whose ids come from a name search proves only that both met the same search.
            foreach (var h in await db.PersonHeadshots.AsNoTracking().Where(h => chunk.Contains(h.PersonMediaItemId) && !h.IsHidden)
                         .Select(h => new { h.PersonMediaItemId, h.Url, h.Source }).ToListAsync(ct))
                if (!ExternalIdPolicies.IsNameDerived(h.Source))
                    result[h.PersonMediaItemId].Photos.Add(HeadshotImageKey.Of(h.Url));
        }
        foreach (var e in db.ChangeTracker.Entries<MediaExternalId>().Where(e => e.State == EntityState.Added))
            if (result.TryGetValue(e.Entity.MediaItemId, out var c))
                c.Ids.Add((e.Entity.Source, e.Entity.ExternalId));

        // What providers have said about each of them: the cross-references in their stored metadata, and any record of theirs
        // already fetched. A record behind an id that came from a name search says nothing about who this is.
        var theirs = result.Values.SelectMany(c => c.Ids).Where(x => !ExternalIdPolicies.IsNameDerived(x.Source)).ToList();
        var records = new Dictionary<(string, string), Evidence>();
        foreach (var bySource in theirs.GroupBy(x => x.Source))
            foreach (var (id, e) in await LoadEvidenceAsync(db, bySource.Key, bySource.Select(x => x.Id).Distinct().ToList(), ct))
                records[(bySource.Key, id)] = e;
        foreach (var c in result.Values)
        {
            foreach (var x in c.Ids)
                if (records.TryGetValue((x.Source, x.Id), out var e))
                {
                    c.Records.Add(e);
                    c.Refs.UnionWith(e.Refs);
                }
            c.Refs.UnionWith(StoredCrossRefs(c.Person.MetadataJson));
        }
        return result;
    }

    private static IEnumerable<(string, string)> StoredCrossRefs(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) yield break;
        Dictionary<string, JsonElement>? blobs;
        try { blobs = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(metadataJson); }
        catch (JsonException) { yield break; }
        foreach (var (pluginId, blob) in blobs ?? [])
        {
            if (pluginId.StartsWith('_') || blob.ValueKind != JsonValueKind.Object) continue;
            var source = PluginIdHelper.ToSource(pluginId);
            if (ExternalIdPolicies.IsNameDerived(source)) continue;
            foreach (var p in blob.EnumerateObject())
                if (string.Equals(p.Name, "extendedData", StringComparison.OrdinalIgnoreCase))
                    foreach (var r in CrossRefHelper.ExtractPersonCrossRefIds(new MediaMetadata { ExtendedData = p.Value }, source))
                        yield return r;
        }
    }

    private static async Task<Dictionary<string, List<int>>> LinkedPeopleAsync(
        ChronicleDbContext db, Dictionary<string, Evidence> evidence, CancellationToken ct)
    {
        var result = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var (extId, e) in evidence)
            foreach (var (refSource, refId) in e.Refs)
            {
                var holders = await db.MediaExternalIds.AsNoTracking()
                    .Where(x => x.Source == refSource && x.ExternalId == refId)
                    .Select(x => x.MediaItemId).ToListAsync(ct);
                if (holders.Count > 0)
                    (result.TryGetValue(extId, out var l) ? l : result[extId] = []).AddRange(holders);
            }
        return result;
    }

    private static async Task<Dictionary<string, Evidence>> LoadEvidenceAsync(
        ChronicleDbContext db, string source, List<string> extIds, CancellationToken ct)
    {
        var result = new Dictionary<string, Evidence>(StringComparer.Ordinal);
        foreach (var chunk in extIds.Chunk(500))
            foreach (var row in await db.PersonEvidenceRecords.AsNoTracking()
                         .Where(r => r.Source == source && chunk.Contains(r.ExternalId)).ToListAsync(ct))
                if (ReadEvidence(row) is { } e)
                    result[row.ExternalId] = e;
        return result;
    }

    /// <summary>Null when the provider had nothing to say: an empty record has not been compared with anyone.</summary>
    private static Evidence? ReadEvidence(PersonEvidenceRecord row)
    {
        MediaMetadata? record;
        List<ProviderPersonCredit> films;
        try
        {
            record = JsonSerializer.Deserialize<MediaMetadata>(row.RecordJson);
            films = JsonSerializer.Deserialize<List<ProviderPersonCredit>>(row.CreditsJson) ?? [];
        }
        catch (JsonException) { return null; }
        if (record is null || string.IsNullOrWhiteSpace(record.Title)) return null;

        string? Extended(string name)
        {
            if (record.ExtendedData is not { ValueKind: JsonValueKind.Object } data) return null;
            foreach (var p in data.EnumerateObject())
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return p.Value.GetString();
            return null;
        }
        static DateOnly? Date(string? s) =>
            s is { Length: >= 8 } && DateOnly.TryParse(s.Length > 10 ? s[..10] : s, CultureInfo.InvariantCulture, out var d) ? d : null;

        var born = Extended("birthDate");
        var year = born is { Length: >= 4 } && int.TryParse(born[..4], out var y) ? y : (int?)null;
        var photos = new[] { record.PosterUrl }
            .Concat(record.AdditionalImages.Where(a => string.Equals(a.Type, "poster", StringComparison.OrdinalIgnoreCase)).Select(a => (string?)a.Url))
            .Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => HeadshotImageKey.Of(u!)).ToHashSet(StringComparer.Ordinal);
        if (ExternalIdPolicies.IsNameDerived(row.Source)) photos.Clear();
        var refs = CrossRefHelper.ExtractPersonCrossRefIds(record, row.Source).ToHashSet(RefComparer.Instance);
        return new Evidence([record.Title, .. record.AlternateNames], Date(born), Date(Extended("deathDate")), year, photos, films, refs);
    }

    // ── Other creating paths ─────────────────────────────────────────────────

    /// <summary>
    /// Everyone else who could be the person called <paramref name="name"/>, for a path that would otherwise make a record of
    /// its own (splitting a wrongly attached article off a person). The same candidates a credit would have.
    /// </summary>
    internal static async Task<List<MediaItem>> NamesakesAsync(
        ChronicleDbContext db, int peopleTypeId, string name, int excludeId, CancellationToken ct)
    {
        var keys = new HashSet<string>(PersonNameKeys.For(name), StringComparer.Ordinal);
        var byKey = await FindByKeysAsync(db, peopleTypeId, [new CreditToRecord(name, null, null, "", null, null)], [keys], ct);
        var ids = byKey.Where(k => keys.Contains(k.Key)).SelectMany(k => k.Value).Where(id => id != excludeId).Distinct().ToList();
        var people = new List<MediaItem>();
        foreach (var chunk in ids.Chunk(500))
            people.AddRange(await db.MediaItems.Where(m => chunk.Contains(m.Id) && m.MediaTypeId == peopleTypeId).ToListAsync(ct));
        return people;
    }

    // ── Waiting credits ──────────────────────────────────────────────────────

    public async Task<int> RetryWaitingCreditsAsync(ChronicleDbContext db, IReadOnlyCollection<int>? titleIds, CancellationToken ct = default)
    {
        var titles = titleIds?.ToList() ?? await db.MediaCredits.Where(c => c.PersonMediaItemId == null && c.PersonName != "")
            .Select(c => c.MediaItemId).Distinct().OrderBy(id => id).ToListAsync(ct);

        var linked = 0;
        foreach (var titleId in titles)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var rows = await db.MediaCredits.Where(c => c.MediaItemId == titleId && c.PersonMediaItemId == null && c.PersonName != "")
                    .OrderBy(c => c.Id).ToListAsync(ct);
                foreach (var group in rows.GroupBy(c => c.Source))
                {
                    var batch = group.ToList();
                    var list = batch.Select(r => new CreditToRecord(
                        r.PersonName, r.ExternalPersonId, r.ProfileImageUrl, r.Role, r.CharacterName, r.BillingOrder)).ToList();
                    var people = await PlaceAsync(db, titleId, list, group.Key, ct);
                    for (var i = 0; i < batch.Count; i++)
                        if (people[i] is { } person) batch[i].PersonMediaItemId = person.Id;
                    await db.SaveChangesAsync(ct);
                    linked += people.Count(p => p is not null);
                    await RecordCreditPhotosAsync(db, list, people, group.Key, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One title that cannot be saved (another worker re-recording it, say) must not end the pass, nor leave
                // half-made rows in the context for the next save.
                logger.LogWarning(ex, "PersonResolutionService: waiting credits of title {TitleId} not retried this time", titleId);
                foreach (var entry in db.ChangeTracker.Entries()
                             .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList())
                    entry.State = EntityState.Detached;
            }
            // A pass over the whole library must not keep every row it has ever read.
            if (titleIds is null) db.ChangeTracker.Clear();
        }
        return linked;
    }

    /// <summary>Both sides of every waiting credit: its own provider's record, and the records any provider has of the people it
    /// might be. Whichever installed provider can say something does. Each comes with the keys of the names it is wanted under.</summary>
    private async Task<Dictionary<(string Source, string ExternalId), HashSet<string>>> WantedRecordsAsync(
        ChronicleDbContext db, CancellationToken ct)
    {
        var waiting = await db.MediaCredits.AsNoTracking().Where(c => c.PersonMediaItemId == null && c.PersonName != "")
            .Select(c => new { c.PersonName, c.Source, c.ExternalPersonId }).Distinct().ToListAsync(ct);
        var wanted = new Dictionary<(string Source, string ExternalId), HashSet<string>>();
        void Want(string source, string id, IEnumerable<string> keys) =>
            (wanted.TryGetValue((source, id), out var set) ? set : wanted[(source, id)] = new(StringComparer.Ordinal)).UnionWith(keys);
        foreach (var c in waiting.Where(c => !string.IsNullOrEmpty(c.ExternalPersonId)))
            Want(c.Source, c.ExternalPersonId!, PersonNameKeys.For(c.PersonName));

        var candidates = new HashSet<int>();
        foreach (var chunk in waiting.SelectMany(c => PersonNameKeys.For(c.PersonName)).Distinct().Chunk(500))
            candidates.UnionWith(await db.PersonNameKeys.AsNoTracking().Where(k => chunk.Contains(k.Key))
                .Select(k => k.PersonItemId).ToListAsync(ct));
        foreach (var chunk in candidates.Chunk(500))
        {
            var keysOf = (await db.PersonNameKeys.AsNoTracking().Where(k => chunk.Contains(k.PersonItemId))
                    .Select(k => new { k.PersonItemId, k.Key }).ToListAsync(ct))
                .ToLookup(k => k.PersonItemId, k => k.Key);
            foreach (var x in await db.MediaExternalIds.AsNoTracking().Where(x => chunk.Contains(x.MediaItemId))
                         .Select(x => new { x.MediaItemId, x.Source, x.ExternalId }).ToListAsync(ct))
                if (!ExternalIdPolicies.IsNameDerived(x.Source))
                    Want(x.Source, x.ExternalId, keysOf[x.MediaItemId]);
        }

        foreach (var r in await db.PersonEvidenceRecords.AsNoTracking().Select(r => new { r.Source, r.ExternalId }).ToListAsync(ct))
            wanted.Remove((r.Source, r.ExternalId));
        return wanted;
    }

    public async Task<int> GatherEvidenceAsync(ChronicleDbContext db, int maxRecords, CancellationToken ct = default)
    {
        var wanted = await WantedRecordsAsync(db, ct);
        if (wanted.Count == 0) return 0;

        var providers = pluginRegistry.GetMetadataProviderEntries()
            .Where(p => p.Provider.GetSupportedMediaTypes().Any(t => MediaTypeRegistry.IsPersonType(t.MediaTypeName)))
            .GroupBy(p => PluginIdHelper.ToSource(p.PluginId), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Provider, StringComparer.OrdinalIgnoreCase);

        var fetched = 0;
        var failures = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // Shuffled, so ids a provider keeps failing on cannot stand in front of everyone else every night.
        foreach (var (want, names) in wanted.OrderBy(_ => Random.Shared.Next()))
        {
            ct.ThrowIfCancellationRequested();
            if (fetched >= maxRecords) break;
            if (!providers.TryGetValue(want.Source, out var provider) || failures.GetValueOrDefault(want.Source) >= 3) continue;
            try
            {
                var asked = ExternalIdPolicies.AsProviderWrites(want.Source, want.ExternalId);
                var record = await provider.GetByIdAsync(asked, ct);
                // A provider whose person ids look like its title ids can answer with a film or a book. A record that bears
                // none of the names this id is known under is not taken for the person.
                if (!string.IsNullOrWhiteSpace(record.Title) &&
                    !record.AlternateNames.Prepend(record.Title).Any(n => PersonNameKeys.For(n).Any(names.Contains)))
                {
                    failures[want.Source] = failures.GetValueOrDefault(want.Source) + 1;
                    logger.LogWarning("PersonResolutionService: {Source} answered for person {Id} with \"{Title}\", which is none of their names; ignored",
                        want.Source, want.ExternalId, record.Title);
                    continue;
                }
                var films = await provider.GetPersonCreditsAsync(asked, ct);
                db.PersonEvidenceRecords.Add(new PersonEvidenceRecord
                {
                    Source      = want.Source,
                    ExternalId  = want.ExternalId,
                    RecordJson  = JsonSerializer.Serialize(record),
                    CreditsJson = JsonSerializer.Serialize(films),
                });
                await db.SaveChangesAsync(ct);
                failures[want.Source] = 0;
                fetched++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // Three in a row means the provider is not answering (or is out of requests): leave it for the next run.
                failures[want.Source] = failures.GetValueOrDefault(want.Source) + 1;
                logger.LogWarning(ex, "PersonResolutionService: could not fetch {Source} person {Id}", want.Source, want.ExternalId);
            }
        }
        return fetched;
    }

    private async Task RecordCreditPhotosAsync(
        ChronicleDbContext db, IReadOnlyList<CreditToRecord> list, MediaItem?[] people, string source, CancellationToken ct)
    {
        foreach (var group in list.Select((c, i) => (c.ProfileImageUrl, Person: people[i]))
                     .Where(x => x.Person is not null && !string.IsNullOrWhiteSpace(x.ProfileImageUrl))
                     .GroupBy(x => x.Person!.Id))
        {
            var urls = group.Select(x => (x.ProfileImageUrl!, (string?)null)).Distinct().ToList();
            await RecordHeadshotsIfNewAsync(db, group.First().Person!, urls, source, ct);
        }
    }
}
