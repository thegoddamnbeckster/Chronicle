# Discogs plugin (`Chronicle.Plugin.Discogs`): design

2026-12-04, fourteenth revision (independent reviews, section 19; probes, section 4). Status: **phase 1 (the metadata plugin, 1.0.0) is built; the rest is designed, not built.** The G1 design gate is NOT passed (section 17); phase 1 uses only the current host contracts.
Written against [`PLUGIN_DEVELOPMENT_GUIDE.md`](../PLUGIN_DEVELOPMENT_GUIDE.md) ("Guide n") and the
[`PLUGIN_NEW_TYPE_CHECKLIST.md`](../PLUGIN_NEW_TYPE_CHECKLIST.md) it sends the reader to; the run record is section 18.
Replaces the February sketch in [`PLUGIN_DISCOGS.md`](../plugins/PLUGIN_DISCOGS.md).

## 1. Purpose and scope

**Owner decision 2026-12-04: nothing is left out.** One release, 1.0, covers:

- metadata for `music` (Artist, Album, Track) and `people`;
- every pressing of every album, in full;
- every credited person, label and company, resolved to its own record;
- the owner's collection (every copy), wantlist, ratings, notes, custom fields, folders and collection value;
- the owner's profile, lists, marketplace inventory, submissions and contributions (**not** orders or messages: excluded by the owner, they are buying and selling correspondence, not music);
- community ratings and marketplace statistics and price suggestions.

**How far references are followed (decision 5, taken by the owner 2026-12-04):** the artist or band, each of its
albums (every pressing), each song on each album, and all of the people involved in the album, with all the metadata
surrounding each (the labels and companies on a pressing included, as their own records). **No branching from one artist
to another, and no release lists** (owner): the lists of releases belonging to credited people, band members, labels and
companies are not fetched or kept. A library artist's own list is read only to find its albums (Main role) and is not
kept as a list; appearances on other artists' albums are not recorded from it. A master's list of pressings is part of
the album and is kept. An album from the collection or wantlist makes its artist a library artist; a compilation is
fetched as an album, with its songs and people, without following the artists on it.

**Artists already in Chronicle are linked, not fetched twice** (owner): a credit naming a Discogs artist whose record is
already held (as a library artist or as a person) uses that one record, and the credit links to the existing entry
(section 7a, H-16).

**Writing back to Discogs (decision 6, taken by the owner):** only what exists on the file system is synced to Discogs
(section 9a). Chronicle already has an outbound contract (`IExportProvider`); earlier revisions said it had none.

**Stands alone:** with no other plugin installed it matches by name (section 7).

**The rule (owner, 2026-12-04):** this is a lossless plugin. Whatever Discogs makes available and accessible is
fetched and kept. "Accessible" means its API and any data files it publishes for download; web pages are not scraped,
so anything only a page shows (as far as known: individual marketplace listings for a release, the highest asking price,
reviews) is not obtained. A limit met on one route is a reason to look for another, and a gap that remains is listed in
this document, never left silent. The reported storage and six-hour display limits are not followed (decision 1, section 3).

## 2. Terms

`discogs.com` refused automated fetches, so the official page has not been read directly. The following comes from other
developers quoting or paraphrasing the API Terms of Use dated 2025-05-27
([sillon 43](https://github.com/asuteau/sillon/issues/43), [ohara 273](https://github.com/Automaat/ohara/issues/273),
[fbc2 229](https://github.com/eratosthene/fbc2/issues/229), [Discogs-MCP 69](https://github.com/WOIII-me/Discogs-MCP/pull/69)):

| Rule | Kind of evidence | Design answer |
|---|---|---|
| "Data provided by Discogs" directly next to the data, linking to the discogs.com page that holds it, without `nofollow` | quoted | Shown with every Discogs box, score and imported copy (host work H-6) |
| "This application uses Discogs' API but is not affiliated with, sponsored or endorsed by Discogs." and "'Discogs' is a trademark of Zink Media, LLC." | quoted | Settings notice, README, plugin box |
| Content not stored "longer than is necessary to provide a service" | quoted fragment | Section 3 |
| Content more than six hours older than Discogs' copy not displayed | paraphrase, several pages agree | Section 3 |
| Images and marketplace data are restricted data; titles, notes, dates, format, track lists, barcodes and identifiers are CC0 | paraphrase and quoted fragment | Marked per field in the plugin's record |
| Collection, wantlist and usernames are restricted data | secondary ([tidycrates](https://mcanzi.de/tidycrates/)) | The owner's own token, own server, shared with nobody |
| Commercial use generally permitted; not to drive traffic away from Discogs | quoted fragments | No change |

**Looked into again 2026-12-04:** a developer quotes the "API Use and Restrictions" section, item 5, with "six (6)
hours older" for display and "longer than is necessary" for storage
([vibe-my-spotify 17](https://github.com/JoaoVictorDaijo/vibe-my-spotify/issues/17)). Nothing found exempts a private,
self-hosted application. The official page
(<https://support.discogs.com/hc/en-us/articles/360009334593-API-Terms-of-Use>) was not read.

## 3. Keeping and showing data (decision 1, taken by the owner 2026-12-04)

**Everything is stored privately and kept, and shown at any age. The reported "longer than is necessary" storage limit
and six-hour display limit are not followed.** The owner decided this knowing the evidence in section 2.

**Risk accepted:** Discogs could revoke the application key or token, or act against the account. Anyone else who
installs the plugin uses their own credentials and carries the same risk, so the README says this plainly.

Attribution, the links and the notices of section 2 are still shown. Fetch dates are kept. No freshness gate and no
refresh on view are built (H-7 is dropped).

Chronicle replaces a plugin's whole partition and its credits on each fetch, so "never discarded" needs work: every raw
response goes into the provider record store (H-5), which keeps earlier versions and marks what Discogs has stopped
returning instead of removing it.

## 4. What was measured

First probe, 2026-12-04 (`tools/probe/probe.ps1` in the plugin repo, run by the owner), consumer key and secret, one sample
of each:

| Call | Result |
|---|---|
| `masters/89116` | 200, 20 KB: year, genres, styles, 11 tracks with positions, durations, per-track credits, 12 images, 10 videos, `main_release`; no community score |
| `masters/89116/versions` | 200: 55 pressings, 3 pages of 25 |
| `releases/22253038` | 200, 51 KB (a box set): formats, labels, 19 companies, barcode and matrix identifiers, 38 distinct credited ids, 42 images, community have/want, rating 4.8 from 991 |
| `artists/166483` | 200: profile, 8 members, 5 links, 5 images |
| `artists/166483/releases` | 200: 1000 items, 40 pages of 25; whether 1000 is a ceiling is unknown (D7) |
| `database/search` | 200: 2 results, expected master first |
| collection, wantlist (key and secret only) | 403 "authenticate as the owner" |
| rate limit header | 60 a minute; 25 without credentials, where all five calls tried got 401 |
| first image of master, release, artist | HEAD 200 with no credentials |

**Second probe**, 2026-12-04 (`tools/probe/probe2.ps1`; GET and HEAD only), run without and then with a personal token.

| Question | Result |
|---|---|
| wrong secret; wrong token | 401 JSON with a plain message; no rate headers |
| missing release, master, artist | 404 JSON with a message |
| page size | `per_page=500` on artist releases answers 100 a page; 55 versions fit one page of 100 |
| artist-releases ceiling | again exactly 1000 for 3 Doors Down; a ceiling is likely, not proven. A label reported 291 |
| artist roles (that artist's first 100) | 63 Main, 21 TrackAppearance, 16 Appearance; 71 releases, 29 masters |
| "Various" (artist 194) | credited on a release, but `artists/194/releases` is 404 "Artist not found" |
| labels and companies | both are `labels/{id}`; a company record can be very thin (no images, no profile) |
| credited person | `realname`, `profile`, `namevariations`, `groups`, `urls`, `images` |
| vinyl release | positions A1, B1, C1 ...; 13 KB. No heading, index or sub-track entry in any sample |
| release with no master | 200, `master_id` absent or empty; 10 KB. 5 of 50 compilation search results had no master |
| barcode search | finds the sampled release and other pressings carrying the barcode |
| `releases/{id}/rating` | the same figure the release record already carries |
| `releases/{id}/stats` | only `is_offensive`, also in the release record (two releases) |
| `marketplace/stats/{id}` | number for sale, lowest price with currency, blocked flag; the release record carries all three, the price without a currency field |
| search sample: 30 library albums with a known master | expected master in the first 10 for 30, first for 26. The 4 others were second, behind a result of the same artist and album title (Aerosmith, Prince, The Commitments, Limp Bizkit) |
| rate limit | a quick burst was refused with 429 at its 20th request, after about 40 other calls in the preceding minute or so: consistent with 60 a moving minute (19th on the second run). No `Retry-After` |
| image address saved about an hour earlier | 200, with and without a referrer; `Cache-Control` one year. No CORS header on a request without an `Origin` |
| monthly data dumps, bucket listing | 403: the listing is closed. Whether the files can be fetched another way is not known |

**Account calls, with the token** (field names only were saved for these):

| Call | Result |
|---|---|
| identity, profile | 200. Profile fields include name, email, location, home page, profile text, currency, buyer and seller ratings, counts |
| folders | 200: id, name, count |
| field definitions | 200: id, name, type, options, position, public |
| collection value | 200: minimum, median, maximum |
| collection, wantlist, lists, inventory, orders, submissions, contributions, exports | 200 with paging, **all empty on this account** |
| another username's collection value | 404 "User does not exist", so a refusal with a valid token is still unseen |
| wrong token | 401 |

**Score, from the owner's screenshot** of a master release page (`master/594358`): a Statistics box with "Avg Rating
4.27 / 5", "Ratings 181", Have and Want, as plain text with no star. The API's master record has no rating field. **Third probe** (`tools/probe/probe3.ps1`, run
2026-12-04): the ratings of all 14 pressings of that master, weighted by their vote counts, give exactly 4.27 from 181,
and their have and want counts add to exactly 2870 and 314. The main release alone is 4.33 from 55. So the master page
combines every pressing (confirmed on this one master).

**Second probe rerun, 2026-12-05**, after the owner added sample entries (field names only; the probe reads the first
entry of each list):

| Call | Result |
|---|---|
| collection (1 entry), and that release's instances | `id`, `instance_id`, `folder_id`, `date_added`, `rating`, and `basic_information` (title, year, `master_id`, artists with `anv`, `join`, `role`, formats with `name`, `qty`, `descriptions`, labels with `catno`, genres, styles, cover). **No `notes` on this entry**, so condition and custom field values have not been seen |
| wantlist (13 entries) | `id`, `date_added`, `rating`, `notes` (text), `resource_url`, the same `basic_information` |
| own rating of a release | `username`, `release_id`, `rating` |
| price suggestions | **404 "You must fill out your seller settings first."** A 404 that does not mean the release is missing |
| lists, inventory, submissions, contributions, exports | 200, still empty |
| quick burst | refused with 429 at the 20th request again |

Still unmeasured: condition and custom field values on a collection entry; a list and its entries; an inventory listing,
submission and contribution; price suggestions on an account with seller settings; a 403 with a valid token; a release
page's rating; image expiry over longer than an hour; an HTML block page.

## 5. Project, manifest, packaging (Guide 3, 4, 5, 9)

.NET 9 class library replacing the scaffold; `Chronicle.Plugins` referenced `Private="false" ExcludeAssets="runtime"`.
One class implements `IMetadataProvider` and `IImportProvider`.

```json
{
  "plugin_id": "chronicle.plugin.discogs",
  "name": "Discogs",
  "version": "1.0.0",
  "author": "thegoddamnbeckster",
  "description": "Music from Discogs: every pressing, credits, labels and artwork, and your own collection, wantlist and lists. Needs a free Discogs application key and secret; your collection also needs a personal token. This application uses Discogs' API but is not affiliated with, sponsored or endorsed by Discogs.",
  "entry_type": "Chronicle.Plugin.Discogs.DiscogsProvider",
  "min_chronicle_version": "the release that carries section 12 (a plugin using its new contracts will not load on an earlier host)",
  "supported_media_types": ["music", "people"],
  "fixMatchHint": "A Discogs address, or master:89116, release:22253038, artist:166483.",
  "iconUrl": "https://cdn.simpleicons.org/discogs/808080",
  "brandColorLight": "#333333",
  "brandColorDark": "#bdbdbd",
  "rating_sources": [ { "key": "discogs", "display_name": "Discogs", "stored_scale": 5, "scale": 5, "display": "outOf", "attribution": "Data provided by Discogs" } ],
  "background_tasks": [ "fetch missing metadata", "re-sync", "fetch referenced records", "import library" ],
  "settings": []
}
```

The icon address answered 200 (SVG) on 2026-12-04; legibility is looked at in the app. Contrast, computed: `#333333` on
`#e8e8e8` 10.3:1; `#bdbdbd` on the default themes' dark cards and surfaces 5.4 to 7.6:1. `Version` is read from the
assembly. The `background_tasks` line is shorthand; entries take the form TVMaze uses, and "fetch referenced records" is H-8's job.
No `call_timeout_seconds`: no single call is long (section 8a).

Release: public repo, CI, LICENSE, tag equal to manifest version, one zip, `plugins.json` entry (tags `music`,
`metadata`, `import`) pushed to `main` before the dev app loads it (E12); embedded copy, `RunTestEnvironment.ps1`,
`Deploy-Plugin.ps1`, `docs/plugins/PLUGIN_DISCOGS.md`, `PLUGIN_CATALOGUE.md`, `BACKLOG.md`, compliance record.

## 6. Settings and credentials (Guide 6)

| Key | Label | Type | Required | Help text |
|---|---|---|---|---|
| `about` | Before you start | Notice | | Needs a free Discogs application. A personal token also imports your collection. Includes the non-affiliation and trademark sentences. |
| `consumer_key` | Consumer Key | Password | yes | On discogs.com: Settings, Developers, create an application, copy "Consumer Key" (about 20 letters). Not your user name or e-mail. |
| `consumer_secret` | Consumer Secret | Password | yes | The "Consumer Secret" beside it. Not the request, authorize or access token addresses. |
| `personal_token` | Personal access token | Password | no | Same Developers page, generate a token and copy it. Leave empty to skip your collection, wantlist and lists. Not the key or secret. |

The token button's wording is still to be confirmed on the owner's screen. No format is enforced; white space is
trimmed. A rejected credential costs one call: `PluginAuthException` and a latch keyed on a hash of the credentials,
15 minutes, cleared by `Configure`. A bad token stops the import, not metadata. Health check: false when unconfigured,
else one read that says "signed in as ..." or why not. Secrets are never logged or put in a URL.
`User-Agent: Chronicle.Plugin.Discogs/<version>`. Device auth is not used (`RequiresDeviceAuth = false`);
`IsAuthenticatedAsync` is true when the token answers `oauth/identity`. The probe key and secret appeared in a chat
screenshot and should be replaced.

## 7. Ids and matching

| Level | Stored id | Accepted in Fix Match |
|---|---|---|
| Artist, person | `discogs:artist:166483` | prefixed, `artist:N`, bare `N`, address |
| Album | `discogs:master:N`, or `discogs:release:N` with no master | prefixed, `master:N`, `release:N`, address; bare means master |
| Track | `discogs:track:master:N:<key>` (or `release:N`); key is the position, or `i<index>` when missing, with `#2` on a repeat | the same |

An `ExternalIdPolicy` (`IdShapes` by depth and kind, every shape with `EmbedsParentId = false`, or the host throws album
and track ids away for not matching the parent's) fixes the stored form and discards a wrong-kind id, with a test. A person and a
music artist of the same name may share an artist id: the dev database's `enrichment.same_entity_media_types` already
groups `music` and `people` at level 0 with the same name.

**Names never override ids.** Different artists and albums share names. Every find-or-create (import, lineage,
descendants) looks by Discogs id first, scoped to type and level, and refuses a name match whose candidate holds a
different Discogs id (H-9). Automatic matching that finds two candidates matches neither.

The search sample means automatic matching by name will often meet two candidates of one name: year and track list
decide, and otherwise it matches neither. Search titles arrive as "Artist (n) - Title".

Resolution: (1) a known id of the right kind, score 100, `IdentifierMatch`; (2) an album within the `parent_discogs`
artist's releases; (3) name search with artist and year, **exact or absent** automatically, track list compared when two
remain; (4) interactive search lists similar titles, masters first. A pasted release id of a master resolves to the album
and marks that pressing. Discogs' "(2)" suffix is removed for display and name comparison only (ids still tell the artists apart), kept raw.
Credits use the artist's canonical name; the written form (`anv`) is kept as credited-as data and, with
`namevariations`, offered as `AlternateNames`. Tracks are found in the album's list by position, then title and duration.

**Tracks that differ between pressings.** The job reads every pressing's track list. A pressing's track that matches an
album track (title, then duration) adds its credits, duration, written position and other fields to that track, each
labelled with the pressing; differing values are kept side by side, none overwritten. A track no album track matches
becomes an extra track under the album, keyed to the pressing it was first seen on and marked with every pressing that
carries it. Sub-tracks and headings are kept in the same way. A file or library track that matches nothing is left as it
is. This depends on H-8, H-9 and H-11.
Undo: `DELETE /media/{id}/external-ids/chronicle.plugin.discogs`.

`Lineage`: album gives artist; track gives artist and album. `GetChildrenAsync`: artist gives masters and masterless
releases with role Main (appearances and remixes are other artists' albums and are not followed; `GetPersonCreditsAsync`
is not implemented, since it would be a release list); album gives its tracks (host 0.20.82 or later). Interactive search answers
within **2.5 seconds** (the host's actual limit) with lean candidates; person-started calls (Add Media, Refresh, Fix
Match) return the core record only; the rest is the background job's (section 8a).

### 7a. One record per artist

Discogs uses one id for an artist whether it fronts an album or is credited on someone else's. The record store keys it
`discogs:artist:N`, and the background job never requests a record it already holds within its refresh period. A music
artist item and a people item holding that id are linked by the id (the host's same-entity rule today pairs them by
name: H-16 adds the shared id, and an id match wins over a name). A credit on an album links to the existing entry.

## 8. Metadata: every record and where it goes

| Source | Fetched by | Destination |
|---|---|---|
| master | the metadata call | album fields; raw record |
| main release | the metadata call | album fields |
| every versions page | the job | provider record store |
| album score, combined from all pressings | the job, once all are held | album `rating` and `extendedData.ratings[]` (s.10) |
| every pressing in full | the job | one stored record each: formats, labels, catalogue numbers, companies, series, identifiers, country, dates, notes, track list, credits, images, videos, community rating, have/want, data quality, status |
| marketplace figures | in the release record | with the pressing |
| price suggestions (token and seller settings on Discogs) | the job | with the pressing; without seller settings, see s.13 |
| artist | the metadata call | artist fields; members, links, name variations |
| artist releases, every page (library artists only) | the job | read to find the artist's albums; each Main release or master is fetched in full; the list itself is not kept. Possibly cut off at 1000 (s.4). Never asked for "Various" (id 194), whose 404 must not clear an id or mark anything NotFound |
| label and company records (not their release lists) | the job | stored once, shared by every item naming them |
| credited person (artist record) | the job, then people enrichment | `people` item |
| track list entry, `extraartists` | the metadata call for the album | track fields |
| every pressing's track list | the job | pressing-labelled values on matching tracks; extra tracks (s.7) |

### 8a. Why a background job, not one long call

One call cannot hold this: an album's pressings and people alone run past any deadline, the guard's timeout is recorded as
NotFound, and memory is lost at a restart. So a metadata call returns the master, main release or artist record under
the plugin's own 20 s deadline, and **H-8** adds an optional contract: the plugin returns records plus further
references; the host queues them, saves each as it arrives, resumes after a restart, and applies the pacing and pause
rules of E13. Records from the job that carry cast or crew create person records the same way item credits do, so people
who appear only on one pressing are resolved too.

| Level | Declared fields | From |
|---|---|---|
| Artist | `title`, `overview`, `poster_url` | name, profile (markup to text, raw kept), primary image |
| Album | `title`, `overview`, `year`, `poster_url`, `genres`, `tags`, `label`, `cast`, `crew`, `rating` | master and main release (`rating`: s.10); styles are `tags` |
| Track | `title`, `runtime_minutes`, `cast`, `crew` | track list; heading and index entries kept raw |
| People | `title`, `overview`, `poster_url` | artist record |

Credits carry `ExternalPersonId` `discogs:artist:N` and the person's picture. `people` is declared exactly as Wikidata
declares it (one level, verb `viewed`, unit `percent`, no display name). `music` is declared as Deezer declares it
("Music", 3 levels, Artist / Album / Track, `listened`), `DefaultPriority` 40; `people` 40. Barcodes go under
`external_ids`; nothing under `ExtendedData.ids`. Every image is returned, `primary` as `poster`, others `secondary`
(listed under Posters, re-pinnable). `GetImageAsync` throws `NotSupportedException`. Nothing is capped; lists are read
until a short page and a failed later page fails that fetch. The host's own caps are lifted by H-11.

`EnrichOnly = false`, a stated departure from the guide: a search is one call and goes ahead of queued work; if it cannot
be shown to answer within 2.5 seconds during a queue run it ships `true`.

## 9. Collection and account import

`GetCapabilities`: `SupportsLibrary`. History and playback progress are empty (Discogs records no plays). Ratings and
wantlist travel in the library entry, not `GetRatingsAsync` or `GetWatchlistAsync`, because those run before the library
import and cannot place a new album under its artist.

| Discogs | Chronicle |
|---|---|
| each copy in the collection (instance) | one ownership row on the **album** item, keyed `release:R#instance` |
| two copies of one pressing, or two pressings of one album | separate rows, one album |
| folder, notes, custom fields, media and sleeve condition, date added, pressing | row details and raw record; date added is `AcquiredAt` |
| wantlist entry | `IsWishlist` row keyed `release:R#want`, its note and rating kept on the row (the rating is not applied to the album); status Plan to listen only on a new row |
| a wanted record then bought | the wish row is marked ended (date); status moves to not started only if it is still what the importer wrote |
| a copy or wish Discogs stops reporting | row kept, marked "no longer reported" with the date, shown as such |
| the owner's rating of each copy (0 is none) | kept on the copy's row. Album rating: the most recently added rated copy, doubled to Chronicle's 10. Written only when that Discogs value differs from the one last imported **and** the user's rating is either never set or still equals what was imported; a rating the user cleared or changed is left alone; never marks anything listened |
| artist | first credited artist is the parent ("Various" is an artist); others are credits |
| profile, folders, field definitions, collection value, lists with their entries, inventory, submissions, contributions | account record (H-4) |

**One owner.** A token belongs to one person, but today any signed-in user can start a sync and receive its results, and
scheduled runs go to the first user. The connection is bound to the Chronicle user who set it up and every other user is
refused (H-10). Account data (the profile holds a name and e-mail address) goes in a per-user table only its owner can read, never
`app_settings`, and not encrypted (decision 10). Orders and messages are never requested. Removing the plugin removes its ownership rows' raw records, account data and provider
records; library entries and ratings stay.
A list is not ownership, so listing something creates no copy. Albums made by the import are queued for enrichment.

Host contract rules: re-running changes nothing without cause; a removed copy is never deleted, and a drop is reported;
a deleted album leaves its rows as tombstones and is remembered by its **album** id, so a new copy, pressing or wish
does not recreate it; a failing entry makes the task report failure (today per-entry errors are only collected: H-12); the sync path has no
pause for a 429, so the plugin waits out rate limits inside the import. One limiter serves both halves.

## 9a. Writing back to Discogs (wanted, lower priority: built after 1.0)

| Rule | Detail |
|---|---|
| What is sent | albums that **have files on disk**: added to the owner's collection; the owner's rating of such an album with it |
| What is never sent | anything without files (unowned albums, wishes, listening plans) |
| Never removes | nothing is deleted or changed on Discogs that Chronicle did not add; files going missing removes nothing |
| No duplicates | the collection is read in full first; an album with any pressing already there is not added again |
| Which pressing (decision 8) | Discogs collects pressings, not albums. Added automatically **only when verified**: the tags (release id, barcode, catalogue number) leave exactly one pressing and its record agrees on artist, title and track list. A barcode alone is often shared (7 results in probe 2) |
| Picking by hand | the user can pick the pressing for any album; **never required**. An unverified, unpicked album is simply not sent, with no failure and no nagging |
| Albums with only some tracks on disk (decision 9) | not sent automatically; the user may pick one by hand |
| Switches | off until enabled; preview-only mode shows what would be sent |

Host work H-15: `IExportProvider` today carries watches, ratings and list statuses for films and episodes only
(`ExportItemRef` kinds, `ExportKeys.Sources`, `ExportService` gathering). It needs an owned-item batch. The write calls
have not been probed (they change the account, so they are tried only with the owner's agreement).

## 9b. Albums without files

Albums of a library artist that have no files become items, and must look it. Today the library grid dims such a card
and badges it "Missing" (`hasMetadataOnly`), and a movie collection says "Not in your library"; the child cards on a
detail page (an artist's albums, an album's tracks) show nothing. H-14: child cards and track rows use the same dimming
and "Missing" badge, for every media type, and a parent with only some files says how many ("7 of 12 on disk").

## 10. Scores

`extendedData.ratings[]`: `{ "key": "discogs", "value": 4.27, "scale": 5, "votes": 181, "url": ... }`, plus the plain
`rating`; nothing over 5. Drawn plain ("4.27 / 5"), no star, as the master page shows it (s.4). Chronicle rounds a score
to one decimal (`utils/scores.ts`): host work H-13. A logo is set only from the site.

- **Album with a master:** the average of every pressing's rating weighted by its votes, with the votes summed, which
  is what the master page shows (s.4). The figures are in the pressing records, so it costs no request. The job (H-8)
  writes it to the album **only once every pressing of that master is held**; a partial sum, or the main release's own
  figure, would show a number Discogs does not. Until then the album has no Discogs score. Recomputed when pressings are
  fetched again. No votes anywhere means no score.
- **Album that is a release with no master:** that release's own rating.
- **Each pressing** keeps its own rating in its record.
- Have and want (summed the same way) are kept as popularity, never a score.

## 11. Pace, time and size

Pace 55 a minute from the measured 60, reading the remaining-count header; interactive requests go first; one `HttpClient`,
8 s per request. Estimates from **one sample album**, indicative only:

| Work | Requests | Time at 55 a minute |
|---|---|---|
| 2,757 linked albums: master, versions, main release | about 8,300 | 2.5 hours |
| every pressing in full (55 on the sample) | about 150,000 | about 2 days |
| price suggestions per pressing (only with seller settings) | about 150,000 | about 2 days |
| people, labels, companies involved | unknown | days or more |
| albums of library artists that are not yet in the library | unknown, not measured | extra |
| 1,895 unlinked albums | search, then as above | extra |
| one pass, before people and labels | over 300,000 with price suggestions, over 150,000 without | **about 4 days, or 2 without** |

No separate rating or statistics request is made: the release record carries both (s.4).

Size: 150,000 pressings at 10 to 58 KB each (three sampled releases) is **roughly 1.5 to 9 GB**. That cannot live inside item
metadata, which is read whole; hence H-5. The monthly data dumps could replace most catalogue requests if they can be fetched (the listing is closed, s.4); they hold no account data.

## 12. Host and other-plugin work

| # | Work | Why |
|---|---|---|
| H-1 | MusicBrainz publishes `ids.discogs` as `master:N`, `artist:N` or `release:N` (the host adds `discogs:`): the master when there is exactly one, else the release when there is exactly one, else nothing; every link stays in `externalUrls` | 2,757 of 4,652 albums and 250 of 253 artists hold links, at `...musicbrainz.extendedData.externalUrls[].url` (16 albums and 38 artists hold several: none published) |
| H-2 | Cross-reference seeding also fills a Pending row that has no id, after the owner-conflict check; a one-off script, run before the first queue run, does the same from stored links, resets NotFound rows it can now fill, and lists (does not change) matched rows that disagree | A new plugin's rows are seeded without ids and seeding skips existing rows |
| H-3 | `ImportedLibraryEntry` gains init members (older constructors kept): ownership key, lineage, level, user rating, detail lines. The library importer places entries by the type's import shape, reusing the existing music find-or-create; it matches albums within their artist; the album's external id stays the master while each copy has its own key; details column added | `GameLibraryImporter` creates only top-level items, keys ownership on the item's id and would overwrite the master id with a release id |
| H-4 | Account record page, owner-only storage for it, ownership panel showing format, folder, condition, notes, wording for music | Today the endpoint sends no detail lines |
| H-5 | A generic store for a provider's records (pressings, labels, companies), with earlier versions and "no longer returned" marks, shown and searchable from the item, removed with the plugin, covered by merge and backup | Size (section 11); no entity type for labels |
| H-6 | Attribution line with a per-record link beside plugin boxes, scores and copies, declared in the manifest | Section 2 |
| H-7 | **Dropped** (decision 1) | |
| H-8 | Referenced-record contract and a persisted, resumable job | Section 8a |
| H-9 | Id before name in import, lineage and descendants; a different id refuses a name match | Section 7 |
| H-10 | A plugin connection bound to one user; per-user, owner-only account table; plugin removal covers it | Section 9 |
| H-11 | Lift host caps: 20,000 items per added root (`DescendantsService`), 20 aliases per provider, aliases below level 0 | Nothing left out |
| H-12 | The library import task reports failure when entries failed | Section 9 |
| H-13 | A score source may declare how many decimals it shows (two for Discogs) | `utils/scores.ts` rounds to one today |
| H-14 | "Missing" marking on child cards and track rows, with partial counts | Section 9b |
| H-15 | Export of owned items, with an optional pressing picker (after 1.0) | Section 9a |
| H-16 | One stored record per provider artist; link artist and person by shared id | Section 7a |
| H-17 | Strict person matching for **all plugins**: never a second record for a person; unsure credits wait, with no list to work through | Owner rule (host changes, s.8a) |

H-1 also needs a check that no other installed plugin misreads the entry. H-3, H-4, H-5, H-8 to H-10, H-14 and H-16 are designed in
[`2026-12-05-discogs-host-changes.md`](2026-12-05-discogs-host-changes.md). Each item gets tests; no new service.

People (owner rule, 2026-12-05): a credit joins the person already in Chronicle; a new one is created only when no
existing person can be them; otherwise the credit waits, shown as a name, while Chronicle gathers evidence. This holds
for every plugin (H-17).

## 13. Errors, per the host's contract (checklist 6a)

| Event | Plugin does | Host result |
|---|---|---|
| rejected key | `PluginAuthException`, latch | AuthFailed; owner resets from the Enrichment page |
| rejected token | import fails with the reason; metadata continues | task shows the error |
| 403 on one record or account call | recorded as not permitted; 401 is the bad credential (measured), 403 was seen only without owner sign-in | not latched |
| 404 on a stored id | `KeyNotFoundException` | id cleared, fresh search |
| 404 "fill out your seller settings" on price suggestions | not an error and not a missing record: returned as deferred, the rest are deferred without calling, one notice says why | nothing marked gone; stated gap |
| empty 200 search | empty list | NotFound |
| 400 or unexpected body | `HttpRequestException`, no status | pause |
| 429 (no `Retry-After` seen) | throw with `ex.Data["RetryAfter"]` of 60 s; never sleeps past a call's deadline (only the import, which has no host pause, waits) | queue or job waits or moves on |
| 5xx, timeout, own deadline | pause form, no own retry of what the guard retries | no retry spent |
| per-call deadline | 20 s inside a metadata call, 2 s inside interactive search | never reaches the guard |
| HTML where JSON expected | stop, hold every caller, never try to pass | pause |
| one record failing 3 times while others succeed | `InvalidDataException` | toward Exhausted |
| interactive search failure | log, empty | nothing shown |

Messages are readable and carry no secret. Parsers tolerate missing properties. A long fetch remembers what it has read.

## 14. Development loop and tests (Guide 2, 7, 8, 10)

Build in Release, copy DLL and manifest to `src/Chronicle.API/plugins/chronicle.plugin.discogs/`, run
`.\scripts\RunTestEnvironment.ps1`. Before the catalogue entry is on `main`, a private run needs `plugins.allow_unlisted`.

Tests: mappers against recorded responses with personal data removed; declared equals filled; id forms; exact matching
collisions; paging; settings schema; each row of section 13; a secret absent from a failing call's exception and log;
two copies of one pressing; rating rules; tombstones; runs with no other plugin; version equals manifest. Live tests behind
`DISCOGS_LIVE=1`.

| Guide 10 item | Section | Guide 10 item | Section |
|---|---|---|---|
| Id, entry type, version | 5 | Canonical fields with a test | 8, 14 |
| Score in own scale | 10 | Images typed, `PosterUrl` filled | 8 |
| Only own files shipped | 5 | README, Metadata Assignment note | 5, 8 |
| `Configure` tolerant, health false | 6 | `EnrichOnly` | 8 (departure) |
| Everything returned | 8, 9 | Works alone, ids kind-checked | 1, 7 |
| No secrets or hard-coded setup | 6, 14 | Nothing misleading in `ids` | 8 |
| Rate limits, cancellation | 11, 13 | Loaded and checked in the UI | 14, 15 |

## 15. Build order

1. Done 2026-12-05: sample entries and probe 2 rerun (s.4). A note and condition on a collection entry, and a list,
   are still to be seen.
2. Independent review of this design and the host change designs.
3. Host work for 1.0 (H-1 to H-14 less H-7, and H-16), with tests.
4. Plugin with tests; independent review of the code.
5. Release, catalogue entry, install, id repair script, queue run and import, verification pass in the app.
6. Later release: writing back to Discogs (s.9a, H-15), designed in detail and its write calls probed first.

## 16. Decisions

| # | Question | State |
|---|---|---|
| 1 | Six-hour and storage rules | **taken 2026-12-04: not followed**; store privately, show at any age (s.3) |
| 2 | Every pressing in full | **taken 2026-12-04: yes** |
| 3 | Every person, label and company | **taken 2026-12-04: yes** (nothing left out) |
| 4 | Collection and account data (orders and messages excluded, decision 7) | **taken 2026-12-04: in 1.0** |
| 5 | How far to follow references | **taken 2026-12-04:** artist, albums, songs, people on each album, all their metadata; no branching to other artists (s.1) |
| 6 | Writing back to Discogs | **taken 2026-12-04:** only what exists on the file system; lower priority, after 1.0 (s.9a) |
| 7 | Orders and messages | **taken 2026-12-04: not collected** |
| 8 | Which pressing to add to the Discogs collection | **taken 2026-12-04:** only if verified; picking is optional (s.9a) |
| 9 | Whether a partly present album is sent | **taken 2026-12-04:** not automatically (s.9a) |
| 10 | Whether account data is encrypted in the database | **taken 2026-12-05: no**; owner-only access (host changes, s.10) |
| 11 | Whether items Discogs creates are also queued for other plugins | **taken 2026-12-05: yes, all plugins** |
| 12 | Duplicate people | **taken 2026-12-05:** match existing people; create only when certain (host changes, s.8a) |
| 13 | Whether that strict rule also covers other plugins' credits | **taken 2026-12-05: yes, all plugins** (host changes, s.8a) |

## 17. Why G1 is not passed

Condition and custom field values, lists, inventory, submissions and contributions not yet seen; no decision open; the revision answering the second
independent review (2026-12-05) has not itself been reviewed. Rows marked Open below have not been re-marked against those designs, and G1 needs none left.

## 18. Run record (checklist section 12)

| ID | Status | Where / why |
|---|---|---|
| S1 | Open | s.4: catalogue, account, collection, wantlist and own rating measured; the rest need data on the account |
| S3 | Open | s.4: rate, page size measured; artist-releases ceiling and refusal with a valid token not |
| S2 | Designed | s.2, s.4 label what is unverified |
| S4 | Open | catalogue, profile, collection and wantlist fields measured (s.4); condition, lists and selling records not; field-by-field table still to write |
| S5 | Designed | s.2, s.3: owner told, risk accepted 2026-12-04 |
| D2, D3, D9 | Designed | s.8, s.13 |
| D1, D6, D10 | Open | rest on H-5, H-8, H-11; depth set in s.1 |
| D4, D5 | Open | rest on H-5, H-10 |
| D7 | Open | s.4: likely ceiling of 1000 artist releases; to try: both sort orders and artist search, merged |
| D8 | Open | s.4: labels and companies resolve; largest-record field check still to do |
| I1 to I4, I7 | Designed | s.7, s.8 |
| I5, I6 | Open | rest on H-9 |
| M1 | Designed | only addresses carried by the record; the host checks each before storing |
| M3, M5 | Designed | s.8 |
| M2 | Designed | s.4, s.8: https, answered with a referrer; `GetImageAsync` refuses. Long-term expiry is looked at in the app |
| M4 | N/A | no logo supplied as item art |
| C1 to C4, C7 | Designed | s.6, s.13 |
| C5 | Open | 401 measured; a 403 with a valid token not yet |
| C6 | N/A | no expiring token |
| H1 to H5 | Open | s.9 states behaviour; H-3, H-4, H-10 need design |
| H6 | N/A | Discogs series are label series on a pressing, not collections of albums; kept with the pressing |
| H7 | Designed | s.9 |
| E1 to E3, E6, E7, E9 | Designed | s.13 |
| E4, E5, E13 | Open | rest on H-8 |
| E8 | N/A | the API takes no field list |
| E10 | Designed | s.4: 30 searches, one burst; s.7, s.11 |
| E11 | Open | design reviewed once (s.19); again after H designs and on the code |
| E12 | Designed | s.5 |
| T1, T2, T3 | Designed | s.8, s.14 |
| T4 | N/A | no collection containers for music |
| P1, P3 to P12, P14, P15 | Designed | verified in app at s.15 step 5 |
| P2 | Designed | s.8, s.14: declared equals filled, People included; person posters come from credit pictures |
| P3b | N/A | no collections |
| P13 | Open | H-4 |
| SA | Designed | s.1, s.7 |
| K1, K3 to K5, K7 to K12, K14 | Designed | s.5, s.6, s.11, s.13, s.14 |
| K2 | Designed | s.5: needs the new host; a load on the previous build is expected to fail and is recorded |
| K6 | Designed | s.5 |
| K13 | Open | replaced by H-8 |
| Q1 to Q10, Q12, Q13 | Designed | s.7; typed queries at step 5 |
| Q11 | N/A | games only |
| B1 to B6 | Designed | s.5; looked at in app |
| X1 to X8, X10 | Designed | s.6; s.14 adds a save, restart, save test |
| X9 | N/A | the one switch is whether a token is entered, stated in its help |

| PK, VP | Designed | s.5, s.15 |

## 19. Independent review, 2026-12-04

A separate agent reviewed the second revision against the host source: 4 blockers, 14 major, 2 minor. Spot-checked here:
`GET /settings/app` returns every non-`email.` setting to any signed-in user; any signed-in user can start a sync; the
interactive search limit is 2.5 s; `EmbedsParentId` defaults to true; the 20,000 item cap.

| Findings | Where answered |
|---|---|
| 1 full fetch has nowhere to run | s.8a, H-8 |
| 2 same names collapse | s.7, H-9 |
| 3 account data reaches the wrong users | s.9, H-10 |
| 4 six-hour window unworkable | s.3 rewritten, decision 1 reopened |
| 5 data replaced on each fetch | s.3, H-5 |
| 6 ids discarded; track keys | s.7 |
| 7 user-facing calls | s.7, s.8a |
| 8, 9, 10 wish and sale lifecycle, tombstones, ratings | s.9 |
| 11, 12, 13 pressing-only people, host caps, person duplicates | s.7, s.8a, s.12 |
| 14 id publishing | H-1, H-2 |
| 15, 16, 17 probe 2 failures, personal data, missing calls | probe2.ps1 revised |
| 18 run record overstated | s.18 re-marked |
| 19, 20 import errors, time table | s.9, H-12, s.11 |

Second review, 2026-12-05, of this design and the host change designs: 4 blockers, 13 major, 4 minor. Findings and
answers are in the host change designs, section 12. Where the two documents differ on host behaviour, that one holds.
