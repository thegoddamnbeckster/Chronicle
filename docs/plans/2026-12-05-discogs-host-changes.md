# Discogs plugin: detailed host-change designs

2026-12-05, fourth revision (after independent review, section 12, and the owner's people rule for all plugins, section 8a). Companion to
[`2026-12-04-discogs-plugin-design.md`](2026-12-04-discogs-plugin-design.md) ("the plugin design").
Covers H-3, H-4, H-5, H-8, H-9, H-10, H-14, H-16 and H-17. Written from the host source as it stands on 2026-12-05.
Status: **designed, not built. Changes since the review have not themselves been reviewed.** No decision is open.

Rules held throughout: no new service (the one long job is a plugin task in the existing scheduler); Chronicle names no
plugin; plugins built against the current contracts keep loading and behaving as now (new interfaces and `init` members
only); every schema change gets a migration in both `Chronicle.Data` and `Chronicle.Data.Postgres`.

## 1. H-5: provider record store

### Tables

| Table | Columns | Use |
|---|---|---|
| `provider_records` | `PluginId`, `Key` (unique together), `Kind` (free text), `SubjectKey`, `OwnerUserId`, `State` (`Queued`, `Held`, `Failed`, `Gone`, `NotPermitted`), `Priority`, `DueAt`, `Attempts`, `LastError`, `RefreshAfterSeconds`, `Title`, `Url`, `SummaryJson`, `SearchText`, `ReferencesJson`, `RequestedAt`, `FetchedAt`, `ConfirmedAt`, `GoneAt`, `DelistedAt` | one row per record asked for or held; also the queue |
| `provider_record_versions` | `RecordId` (cascade), `Content` (gzip JSON), `ContentHash`, `FetchedAt` | history |
| `provider_record_groups` | `PluginId`, `GroupKey` (unique together), `SubjectKey`, `State` (`Waiting`, `Dirty`, `Composed`, `Failed`), `Attempts`, `LastError`, `SharedKeysJson`, `ComposedAt` | what still has to be worked out |
| `provider_record_group_members` | `GroupId`, `RecordId` | a record shared by two groups belongs to both |
| `provider_item_layers` | `PluginId`, `MediaItemId` (unique together, cascade), `Base`, `Contribution` (gzip), `ChosenPressingKey` | the metadata call's result and the job's additions (section 2) |
| `provider_key_aliases` | `PluginId`, `MergedKey`, `SurvivorKey` | ids that merged items had, kept outside the merge log's cascade |

`SubjectKey` is the id of the item a record is about (a pressing's album); null for shared records (labels, companies).
`OwnerUserId` is set for a record obtained with one person's token that reflects their account (price suggestions):
only that user sees it.

Indexes: `(PluginId, State, Priority, DueAt)`, `(PluginId, SubjectKey, Kind)`, `(PluginId, State)` on groups,
`(RecordId)` on members, `(RecordId, FetchedAt)` on versions, `(PluginId, SurvivorKey)` on aliases.

### Rules

- A new version only when the hash of the canonical JSON differs; otherwise `ConfirmedAt` moves.
- Constantly changing figures (have, want, rating, number for sale, lowest price) are a separate `release-figures`
  record beside the rest of the response.
- Nothing is deleted when the provider stops returning it: `GoneAt`, or `DelistedAt` when a composition names it in
  `NoLongerListed`; `DelistedAt` clears if it is listed again.
- Records are tied to items **by id**: an item shows those whose `SubjectKey` is one of its external ids or an id aliased
  to one of them. A merge writes the aliases; an unmerge removes them. Deleting an item keeps the records.
- Labels, companies and other shared records are shown on an album through its group's `SharedKeysJson`.
- Account data never goes here: lists, profile and selling records belong to section 5.

### Size

Four saved sample releases compress with gzip from 51, 58, 14 and 9.9 KB to 9.8, 9.5, 2.4 and 1.9 KB. The plugin
design's 1.5 to 9 GB of pressings is then **roughly 0.3 to 1.8 GB** before indexes, people and labels: an extrapolation.
Records are in the main database, so backup, restore and the PostgreSQL copy include them, and every nightly backup (a
whole-database `VACUUM INTO` and zip) grows. Before release, a run on a copy of the database measures size, backup time
and disk needed; the settings page states the retention count's disk cost.

### API and page

`GET /api/v1/media/{id}/records?kind=&q=&page=`, `GET /api/v1/records/{id}`, `GET /api/v1/records/{id}/versions/{v}`.
Signed-in users, except records with an owner. One fold per plugin on the item page: a paged, searchable table per kind;
a row opens the record in `JsonTree` with link, attribution (H-6) and gone or delisted marks.

### Removal

`CompleteRemovalAsync` removes, in chunks: records (versions and members cascade), groups, layers, aliases, account
records and the account owner row (section 6), and clears the raw and detail columns of the plugin's ownership rows.

## 2. H-8: referenced records and the long job

### Contract (new, optional, in `Chronicle.Plugins`)

```csharp
public interface IProviderRecordSource
{
    Task<RecordFetch> FetchRecordAsync(RecordRef reference, CancellationToken ct);
    Task<RecordComposition> ComposeAsync(string groupKey, IHeldRecords held, CancellationToken ct);
}
public interface IHeldRecords
{
    Task<HeldRecord?> GetAsync(string key, CancellationToken ct);
    IAsyncEnumerable<HeldRecord> BySubjectAsync(string subjectKey, string kind, CancellationToken ct);
    IReadOnlyList<string> Missing { get; }                       // members of the group not held
}
public record RecordRef(string Key, string Kind)
{ public string? SubjectKey { get; init; } public string? GroupKey { get; init; }
  public int Priority { get; init; } public TimeSpan? RefreshAfter { get; init; } }
public record ProviderRecord(string Key, string Kind, string RawJson)
{ public string? SubjectKey { get; init; } public string? Title { get; init; } public string? Url { get; init; }
  public bool AccountOnly { get; init; }
  public IReadOnlyList<RecordDetail> Summary { get; init; } = []; public IReadOnlyList<string> References { get; init; } = []; }
public record RecordFetch(IReadOnlyList<ProviderRecord> Records)
{ public IReadOnlyList<RecordRef> Further { get; init; } = [];
  public IReadOnlyList<ListedChild> Children { get; init; } = [];
  public RecordUnavailable? Unavailable { get; init; } }         // NotPermitted, or Deferred until a time, with a reason
public record ListedChild(string ParentKey, ProviderChild Child);
public record ItemContribution(string Key, MediaMetadata Partial)
{ public ListedChild? CreateIfMissing { get; init; } public bool IsAlternate { get; init; } }
public record RecordComposition(IReadOnlyList<ItemContribution> Items)
{ public IReadOnlyList<ProviderRecord> Derived { get; init; } = [];
  public IReadOnlyList<string> SharedKeys { get; init; } = []; public IReadOnlyList<string> NoLongerListed { get; init; } = []; }
```

`MediaMetadata` gains `Records` and `RecordRefs`; `PluginCallContext.HeldRecords` (null when unset) lets a plugin read
what is held before asking again, and a person's Refresh bypasses it.

### One place that stores a provider result

Every caller of `GetByIdAsync` that stores its result (the enrichment queue, Refresh, Fix Match, add by hand, the job's
reapply) goes through one function. It saves `Records` and queues `RecordRefs`, then **removes both** before anything is
written to item metadata (`MergeMetadata` already nulls `Results` the same way). `GET /plugins/{id}/metadata` strips
them too. It stores the stripped result as the item's `Base` layer, overlays the `Contribution` layer (single values
replace, lists unite, `extendedData` keys replace), and sends that through the normal merge, credit and resolution path.
Layers are per item, so a music artist and the person sharing an id never overwrite each other. A merge drops the loser's
layers and marks the group `Dirty`.

**Pressing-labelled track values are not kept in item metadata.** They go into `Derived` records (`track-variants`,
subject the track), shown by the records fold. Item metadata holds the album's own values, so item pages and cleanup
passes do not grow with the number of pressings.

### People

A contribution's `Partial` carries `cast` and `crew`: the union over the album's held pressings (and per track), one
entry per person, role and character. They go through the normal credit path, which is how people who appear on only one
pressing are reached; whether one is new is decided by section 8a. `GET /media/{id}/people` and the people section become paged. A **library artist** is a top-level
music item that has a file somewhere beneath it, was added by a person, or has an album in the owner's collection or
wantlist; only library artists have their albums listed and fetched.

### The job

A well-known task id, `fetch-referenced-records`, handled by `PluginTaskRunner`, added to `IsResumable` and to the early
retry that `fetch-missing-metadata` has. Declared in the manifest, started when references are queued and it is not
running, and scheduled daily. All state is in the tables.

1. At the start: re-queue `Held` rows whose refresh period has passed, and deferred rows that are due.
2. Compose every `Dirty` group (so a restart or a failed compose is picked up).
3. Take due `Queued` rows, lowest `Priority` first; call `FetchRecordAsync` through `ProviderCallGuard`.
4. One short transaction per record: save, queue `Further` (not if inside its refresh period), add group members, create
   listed children (section 3), mark affected groups `Dirty` once they have no `Queued` member.
5. `TaskGate.CheckpointAsync` between records.
6. Before reporting completion, look for queued rows or dirty groups again.

Priority: 0 asked for by a person; 1 albums of library artists; 2 pressings of albums with files; 3 other pressings;
4 people, labels, companies; 5 price suggestions.

| Outcome | Job does |
|---|---|
| `PluginAuthException` | ends the run as failed; rows stay queued |
| `PluginRunStoppedException` | ends the run, as the enrichment queue does |
| `KeyNotFoundException` | row `Gone`; never touches an item's id or enrichment state |
| `Unavailable`: not permitted | row `NotPermitted`; does not hold up its group |
| `Unavailable`: deferred (price suggestions without seller settings) | row re-queued for that time; the plugin defers the rest without calling; one notice; does not hold up its group |
| exception carrying `Data["RetryAfter"]`, no response, guard timeout (the guard's fallback is a sentinel the job recognises) | pause, with the enrichment queue's rules, moved into a class both use. **A plugin never sleeps past the deadline; it throws** |
| any other error | attempt counted; `Failed` after 3; the run carries on |

**Composing never waits for a perfect set.** A group composes when no member is `Queued`, with whatever is held;
`Missing` tells the plugin what is absent, and it leaves out what needs everything (the combined score needs every
pressing). `ComposeAsync` runs under the guard; a throw or timeout leaves the group `Dirty`, `Failed` after 3, and shown.

### Stopping, and what is shown

Disabling or removing a plugin first cancels its running tasks and waits for them. This is new: a manually triggered task
runs today with no cancellation token, so the scheduler keeps one per running task. The Enrichment page shows queued,
held, failed, gone and not-permitted counts and failed groups, with "Retry failed".

## 3. H-9: ids before names

A new `ExternalIdPolicy.DistinctIdsAreDistinctItems` (off by default), and a `ComparisonKind` on each `ExternalIdShape`:
`discogs:master:` and `discogs:release:` are one kind (album), every `discogs:track:` id another, `discogs:artist:` a
third. `ExternalIdComparison.Conflicts` uses the declared kind, so the cleanup passes agree. (Today it reads the text
before the first colon, which makes every `discogs:` id one kind.)

For a source that sets the flag, a find-or-create that is given an id:

1. takes an item **of that type and level** already holding the id, wherever it sits;
2. otherwise takes name candidates as today, less any holding a different id of the same kind;
3. when a provider lists several children of one name under a parent, lets the year decide if it singles one out, and
   otherwise lets none take an existing item;
4. otherwise creates.

**Lineage gets its own find-or-create.** Today `FileUnderLineageAsync` calls the scanner's `UpsertGroupItemAsync` with
an empty file list and no folder: on an existing item that overwrites `fileScanner.filePaths` and `folderPath` and clears
the known file names, and a new ancestor gets an empty `fileScanner` block, which "Clear scanner data" treats as scanned.
The new method takes an id and never touches `fileScanner`, `IsStub` or known names. Add by hand and the importer use it.

Also covered: `DescendantsService.WalkAsync` (its child create moves to one method the job shares), add by hand's
title-and-year fallback (`AddFromSearchAsync`), and the importer, whose id lookups become scoped by type and level.

**Cleanup must not undo an ambiguity.** `DuplicateCleanupService` passes 3 and 4 skip a same-name group whose members
hold two or more different ids of one kind from a flagged source, so the deliberately unlinked item is not merged into
whichever ranks first. It stays for a person to settle in the duplicate tools.

## 4. H-3: importing a library with a hierarchy

`ImportedLibraryEntry` gains `init` members: `OwnershipKey` (null keeps today's behaviour), `Level`, `Lineage`,
`UserRating` (1 to 10) and `Details`. `ExternalId` is the album's id; `OwnershipKey` is `release:R#instance` or
`release:R#want`. `ImportCapabilities` gains `LibraryIsComplete`.

`user_game_ownership` gains `ItemExternalId`, `DetailsJson`, `ImportedRating`, `NotReportedSince`, `WishEndedAt`.

`GameLibraryImporter` is extended:

- **Nothing about a copy goes on the shared item.** For a plugin with account settings, a created item gets its title,
  year, ids and lineage only. The raw record, notes, condition, folder and rating live only in the ownership row. (Today
  `CreateAsync` puts the raw record in item metadata, which every user can read.) Metadata comes from enrichment.
- Candidates are found under the parent that lineage resolves, at the entry's level; a new item gets that parent and
  level.
- **It never replaces an item's id.** `GraftAsync` writes only when the item has no id from the source, or holds an older
  spelling of the same one, and no other item owns it. A Fix Match or merge therefore survives the next import.
- A deletion is remembered by `ItemExternalId`. When a person adds that album again, its ownership rows are reattached.
- A wish whose album gains a copy gets `WishEndedAt`; the copy row inherits the wish row's `ImportStatusApplied`, so the
  status can move if it is still what the importer wrote.
- Rating, from the most recently added rated copy, doubled: written when the user has no rating and none was ever
  imported, or the user's rating equals `ImportedRating`. A rating the user changed or cleared is left alone.
- With a complete library, rows not returned get `NotReportedSince`; a returning row loses it. An empty result when rows
  exist, or one missing more than a fifth of them, marks nothing and is reported; the same result on the next run is
  accepted. Nothing is deleted.

## 5. H-4: ownership panel and account page

- `GET /api/v1/media/{id}/ownership` additionally returns details, source id and `NotReportedSince`. One row per copy or
  wish, keyed by source id (today the page keys by source and platform, which collides with two copies), shown whether or
  not there is a library entry. Wording follows the media type; no playtime line when there is none.
- `ImportedAccountInfo` gains `Sections` (name, raw JSON): profile, folders, field definitions, collection value, lists
  with entries, inventory, submissions, contributions.
- `plugin_account_records` (`PluginId`, `UserId` cascade, `Section`, `Content` gzip, `ContentHash`, `FetchedAt`): a new
  row only when a section changes.
- **For a plugin with account settings, `StoreAccountInfoAsync` is not called**, so nothing is written to
  `app_settings`, and any `account_info.{pluginId}` key is deleted.
- `GET /api/v1/plugins/{id}/account`: only the bound user.

## 6. H-10: a connection that belongs to one person

- A manifest declares `account_settings` (`["personal_token"]`). `plugin_account_owners` (`PluginId` unique, `UserId`
  cascade, `BoundAt`). An administrator who saves such a setting, changed or not, or presses "This is my account",
  becomes the owner; clearing it unbinds. In 1.0 only an administrator can connect.
- `ResolveImportUserAsync(pluginId, requestedUserId)` is used by every path that calls an import or export provider
  (`SyncOrchestrationService`, `ImportService`, `ExportService`). No account settings: as today. Bound plugin: no owner,
  refused with how to connect; another requester, 403; a scheduled run, the owner. Deactivated owner refused; deleted,
  unbound.
- `/api/v1/import` sign-in start and poll, which write tokens into plugin settings, require the administrator role, and
  for a bound plugin the owner. The health check's message names no account.
- To other administrators, `GET /plugins/{id}/settings` returns account settings masked; saving the mask changes nothing.
- **What "owner-only" does not cover:** an administrator controls backups, restore and the database, and can replace
  the token. This keeps other users out; it is not protection from an administrator. The settings notice says so.
- `/api/v1/sync` is administrator-only in the working tree (another session's change, not committed).

## 7. H-14: albums and tracks without files

- `GET /media/{id}/children` computes, with the leaf counts it already walks, how many leaves have a file, using the
  stored-text test of `LibraryChildFlags`. `hasPhysicalFile` and `hasMetadataOnly` then consider the subtree.
- Child cards of every type: dimmed with "Missing" when nothing is on disk; "7 of 12 on disk" when some is. The parent
  page shows the same line.
- `media_items.IsAlternate` marks a track seen only on other pressings. It is never cleared; the rule is "alternate
  **and** without a file": such tracks are listed apart ("Tracks on other pressings") and left out of both numbers and of
  watched totals. With a file it counts like any track.
- The scanner's number match (`UpsertGroupItemAsync`) ignores alternates, and requires the name too when several
  file-less tracks under the album share a number (vinyl sides). A name match may still attach a file to an alternate.
- Merge: the result is alternate only if both were; the merge log records the loser's value for unmerge.
- The parent page, `GetDescendantMetaAsync` and cleanup passes 3 and 4 read the file and id facts they need as database
  projections instead of loading every descendant's metadata.

## 8. H-16: one artist, one record, linked by id

- One record per artist follows from unique `(PluginId, Key)` and the held-record read.
- `ExternalIdPolicy.SameIdSameEntity` (off by default): the source gives one real entity one id whatever item type holds
  it.
- `FindSameEntityPartnersAsync` first looks for exactly one item of the group's other kind (person against non-person)
  holding the same such id; otherwise today's name rule, less candidates holding a different id of that source.
- The caller passes how the id was obtained (identifier: credit, lineage, listed child, Fix Match; or name search) to
  **both** `FindExternalIdOwnerConflictAsync` and `UpsertExternalIdForEnrichmentAsync`; the second today skips any id
  another item owns, so without this nothing would link. Identifier: shared id allowed between a person and a non-person
  of one group. Name search: names must still be equal.
- Nothing is merged; two items of one type sharing an id remain a conflict.

## 8a. H-17: never a second record for a person (all plugins)

**Built 2026-12-05.** Differences from the text below: records are fetched by a pass of the nightly Duplicate Maintenance
task (not the job of section 2), for both sides of a waiting credit, from whichever provider knows them; the existing
automatic resolver is unchanged; naming a waiting credit by hand (`provider_person_decisions`) and showing matches when
adding a person by hand are not built. A same-named credit in a different role on a title waits.

**Owner rule, 2026-12-05, for every plugin:** a credit joins the person already in Chronicle; a new person is created
only when it is certain none of the existing ones is them. Make **very** sure. And nothing may depend on the owner
working through a list: the duplicates page is not visited.

Measured on the development database (2026-12-05): 346,110 people; 12,302 names held by more than one (28,204 people);
**5,833 pairs of people already open in the duplicates list**; 7,662 people with a music credit. Today a credit carrying
an id that meets an unproven name **creates another person** (`ResolveAndRecordCreditsAsync`).

This is not tied to Discogs and can be built before it.

### One gate

Every automatic path that can create a person goes through one method of `PersonResolutionService`: credit resolution
(single, batch, the plugin host's backfill), person-only resolution, and `PersonIdentitySplitService` (which looks for
an existing person for the article it is splitting off before making one). A person adding a person by hand is shown
the matches first. Unmerge, the user's own action, is unchanged.

### Candidates: cast the net wide

A candidate is any person who shares an id or link with the credit, or whose name or alias matches any name known for
the credit (credit text, the provider record's name, variations and real name) under any of these keys: as today's
normalized and loose forms (diacritics, spacing, punctuation); generational suffix and "(2)" removed; middle names and
initials removed; two-part names reversed. Keys are stored in `person_name_keys` (`PersonItemId`, `Key`, indexed),
filled once for existing people and kept on every name or alias change. A wide key only **prevents creation**; it never
links by itself.

### Evidence, gathered by Chronicle

When a name alone cannot decide, the credit waits and Chronicle gets more: it fetches that provider's own record for the
person (once, through the job of section 2, which therefore also runs for providers without a record store), and where
the provider offers a filmography (`GetPersonCreditsAsync`; not Discogs) compares it too.

| Proof it is the candidate | Proof it is not |
|---|---|
| the same id, or a link or cross-reference id between the two records | full birth dates, or birth years further apart than the existing year-conflict gap, that disagree |
| a credit on the same title, album or track; for music, on the same artist's albums or a related group | a **different** id from the same provider, and none of the proofs in the left column, after the provider's record has been compared |
| matching birth or death date; the same photograph; the same character on the same title; filmography overlap | |

### Outcome

| Candidates | Result |
|---|---|
| none under any key | create; record every name as an alias |
| every one proven not to be them | create; record each such pair as dismissed, so none reaches the duplicates list |
| exactly one proven to be them, none other proven | link; record the id and names |
| anything else | **no person created, none linked.** The credit waits |

A credit with no id and exactly one candidate under the exact or loose name links to them, as today; with several it
waits instead of taking the lowest id.

### Waiting credits

The title shows the name as plain text. Nothing to review is required: no list, no notification. Chronicle re-tries a
waiting credit when evidence arrives (a new credit on that title, another id or link, a fetched record, a merge).
Someone looking at the title may, if they wish, click the name and say who it is or that it is someone new; the answer
is kept in `provider_person_decisions` (`Source`, `ExternalPersonId` or name key, `PersonItemId` or none).

### Safety

- Checks run under name locks covering every key. Today a lock timeout proceeds and "may create a duplicate"; the credit
  waits instead.
- `reprocess-orphaned-credits` and the credit backfill leave waiting credits to this gate.
- Duplicates that evidence later proves are merged by the existing automatic resolver, which uses the same table of
  proofs, so one definition serves both.

### Limits, stated

- **Zero duplicates cannot be promised.** One person known by two unrelated names (a stage name, another script), with
  no alias, link, id or shared title between them, cannot be recognised by any rule.
- **Waiting credits have no person page.** How many there will be is unmeasured; a replay of existing credits on a copy
  of the database reports it before release. Existing duplicate names make more credits wait.
- The 5,833 open pairs are not changed by this rule, which only prevents new ones.

## 9. Order of building and tests

| Step | Work | Proven by |
|---|---|---|
| 1 | H-9 | add by hand under a scanned artist leaves its scanner data untouched; same-name different-id cases for lineage, add by hand, descendants, import; cleanup leaves an ambiguity alone; unflagged sources unchanged |
| 2 | H-5 | versioning; merge, unmerge, delete and re-add keep records; owned records hidden; removal; both migrations; PostgreSQL copy |
| 3 | H-8 | restart between last record and compose; every outcome; a shared record in two groups; refresh keeps a composition; no `Records` in item metadata; removal mid-run; moved pause rules pass existing tests |
| 4 | H-16, H-17 | linked by id with differing names, in both arrival orders; name-search collision still refused; every row of the people outcome and proof tables; every creating path through the gate; no new duplicate candidate from a creation; lock timeout; replay on a copy reporting created, linked and waiting |
| 5 | H-10, H-4, H-3 | a second user and a second administrator see nothing of a copy or account; nothing in `app_settings`; wish to copy; cleared rating; short result; Fix Match survives import; game import tests unchanged |
| 6 | H-14 | none, some and all files; alternates with and without files; vinyl numbering; verified in the app |

H-1, H-2, H-6 and H-11 to H-13 are specified in the plugin design's table. Not measured: how many people, albums and
tracks the fetch will create. Step 3 measures it on a copy before any run on the real library.

## 10. Decision (owner, 2026-12-05)

**Account data is not encrypted in the database.** Restores and moves keep working. Accepted: anyone who can read the
database file or a backup can read the Discogs name, e-mail address and collection notes. Chronicle had already stopped
encrypting plugin settings, because lost keys made them unreadable (`PluginSettingsProtector.cs`).

## 11. Decisions on created items and people (owner, 2026-12-05)

- **Items Discogs creates are queued for all plugins**, as any new item is.
- **No duplicate people:** section 8a.

- **The people rule applies to all plugins** (owner). No decision is open.

## 12. Independent review, 2026-12-05

A separate agent reviewed both documents against the source: 4 blockers, 13 major, 4 minor. Checked here in code before
accepting: raw copy records reaching item metadata; the account write to `app_settings`; lineage overwriting scanner
data; the importer replacing ids; the title fallback of add by hand; cleanup pass 4 merging an id-less twin; the id
write that skips owned ids; `MergeMetadata` serializing the whole result; the open import sign-in routes.

| Findings | Answered in |
|---|---|
| 1 copy records visible to all; 2 profile in `app_settings` | s.4, s.5, s.6 |
| 3 lineage destroys scanner data (also true of add by hand today) | s.3 |
| 4 groups lost or blocked | s.1, s.2 |
| 5 import replaces ids; 9 album within artist; 10 wish, rating, removals | s.4 |
| 6 id kinds and paths; 7 cleanup merges the ambiguity | s.3 |
| 8 scanner and alternates | s.7 |
| 11 link by id could not work | s.8 |
| 12 no safe storage path; 13 timeouts; 14 job lifecycle | s.2 |
| 15 people and growth | s.2, s.9, s.11 |
| 16 scale | s.1, s.2, s.7 |
| 17 token-derived data and actions | s.1, s.6 |
| 18 upgrade binding | s.6 |
| 19 unmet promises; 20 deletion gaps; 21 panel and descendants | s.1, s.4, s.5; below |

A pasted release id (plugin design s.7) is kept as `ChosenPressingKey` on the album's layer. For artists the plugin
returns no `GetChildrenAsync` results; the job's listed children are the one route, so another music plugin answering
first cannot hide Discogs albums.
