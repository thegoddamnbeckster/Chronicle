# Writing a Chronicle plugin, start to finish

This guide takes you from an empty folder to a plugin that is built, running in your own Chronicle, and (if you want)
published so other people can install it. It is deliberately practical. The reference material (every interface and
field) is in [`PLUGIN_SYSTEM.md`](PLUGIN_SYSTEM.md); the existing plugins (`W:\Scripts\Chronicle.Plugin.*`) are the best
worked examples. `Chronicle.Plugin.TVMaze` is the smallest complete metadata provider.

## 1. What a plugin is

A plugin is a .NET 9 class library plus a `manifest.json`, in its own folder. Chronicle loads it into an isolated load
context at start. One plugin implements one (occasionally more) of these interfaces from `Chronicle.Plugins`:

| Interface | Use it to |
|---|---|
| `IMetadataProvider` | look up titles, people, artwork and episode lists from a service (TMDB, TVMaze, MusicBrainz...) |
| `IFileScannerPlugin` | read files on disk and report what they are (the FileScanner plugin) |
| `IMediaLocator` | answer "which film, show, artist or author is this file or title?" from another application the owner runs (the Arr plugin). Read-only reference data; a miss or failure leaves Chronicle matching by name |
| `IImportProvider` | import a user's history or lists from a service (Trakt, Simkl, LastFM...) |
| `IWidgetPlugin` | add a dashboard widget |
| `IReportPlugin` | add a report |
| `IThemePlugin` | add colour themes |
| `IPluginTask` | run scheduled work (declared in the manifest's `background_tasks`) |

Something that watches a player and tells Chronicle what was watched (a **scrobbler**) is **not** a plugin: it is a separate
program that calls Chronicle's HTTP API. See [Scrobblers](#scrobblers-clients-that-report-playback) at the end.

Plugins are **stateless**: keep nothing between calls except what `Configure` gave you. Anything that must persist goes in
Chronicle's database (through the settings the plugin declares) rather than in files you write yourself.

## 2. What Chronicle will and will not load

Read this first; it explains most "why won't it install" problems.

* **A plugin must have a `manifest.json` next to its DLL**, and the `plugin_id` in it must match the id the code reports.
* **Only plugins in Chronicle's catalog install by default.** The catalog is the hosted file `plugins.json` in Chronicle's
  repository (each entry is a GitHub repo; Chronicle reads it from the address in the app setting `plugins.catalog_url`, and
  keeps the last copy it could read, then a built-in list, if that is unreachable). A plugin id that is not on it is
  refused at install and ignored when its folder is found at start, until an administrator sets the app setting
  `plugins.allow_unlisted` to `true` (`PUT /api/v1/settings/app/plugins.allow_unlisted` with `{ "value": "true" }`; there is no page for it on purpose). Use that
  switch for your own private plugins.
* **A plugin must live inside Chronicle's `plugins/` folder** (`<install folder>/plugins/<plugin id>/`). The install route
  accepts no path anywhere else.
* **Chronicle remembers a hash of the plugin's files** (every DLL in its folder plus `manifest.json`), recorded when the
  plugin is installed or updated through Chronicle. If the files on disk later differ, the plugin is **not loaded**,
  administrators get a notification, and the Plugins page shows "Blocked: files changed" with an **Approve changed files**
  button. Approve only changes you made yourself. Updating from the catalog records the new hash by itself.

When you are developing, you rebuild constantly, so you must tell Chronicle the new files are yours. Two ways:

```powershell
# Re-record every installed plugin's files as trusted, then exit (does not start the server):
cd src\Chronicle.API
dotnet run -- --accept-plugin-changes
```

`scripts\RunTestEnvironment.ps1` rebuilds all the plugins and runs exactly this for you before starting the API.
Or use **Approve changed files** on the Plugins page.

## 3. Prerequisites

* .NET 9 SDK.
* The Chronicle repository checked out next to your plugin (plugins reference `Chronicle.Plugins`):

```
W:\Scripts\
    Chronicle\                    <- the app
    Chronicle.Plugin.Example\     <- your plugin (this guide)
```

## 4. Create the project

```powershell
cd W:\Scripts
mkdir Chronicle.Plugin.Example
cd Chronicle.Plugin.Example
dotnet new classlib -n Chronicle.Plugin.Example -o . --framework net9.0
```

Replace the generated `.csproj` with:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <AssemblyName>Chronicle.Plugin.Example</AssemblyName>
    <RootNamespace>Chronicle.Plugin.Example</RootNamespace>
    <Version>1.0.0</Version>
    <Authors>You</Authors>
  </PropertyGroup>

  <ItemGroup>
    <!-- Chronicle.Plugins.dll is provided by the host at runtime: do NOT copy it to the output. -->
    <ProjectReference Include="../Chronicle/src/Chronicle.Plugins/Chronicle.Plugins.csproj"
                      Private="false" ExcludeAssets="runtime" />
  </ItemGroup>

  <ItemGroup>
    <None Update="manifest.json">
      <CopyToOutputDirectory>Always</CopyToOutputDirectory>
    </None>
  </ItemGroup>
</Project>
```

Two rules that bite people: **never** copy `Chronicle.Plugins.dll`, `Chronicle.Core.dll` or the Microsoft/System
assemblies into your plugin folder (the host supplies them; a second copy breaks type identity), and put the DLL's
**assembly name** equal to the namespace of your entry class minus the class name (the catalog derives the DLL name from it).

## 5. The manifest

`manifest.json` (next to the `.csproj`):

```json
{
  "plugin_id":   "chronicle.plugin.example",
  "name":        "Example",
  "version":     "1.0.0",
  "author":      "You",
  "description": "A tiny example metadata provider.",
  "min_chronicle_version": "0.7.0",
  "entry_type":  "Chronicle.Plugin.Example.ExampleMetadataProvider",
  "iconUrl":     "https://example.com/favicon.ico",
  "brandColorLight": "#3366CC",
  "brandColorDark":  "#6699FF",
  "fixMatchHint": "Enter an Example ID, for example 1234.",
  "supported_media_types": ["movies"],
  "background_tasks": [],
  "settings": []
}
```

* `plugin_id` is permanent; it keys the plugin's settings, enrichment rows and external ids. Use reverse-domain style.
* `entry_type` is the fully-qualified class name Chronicle instantiates.
* `version` should be bumped for every release; Chronicle shows it and the update check compares it.
* `supported_media_types` lists the media types the plugin handles; the Plugins page uses it to filter the catalog to
  "plugins that handle this type". Optional, but include it.
* `background_tasks` entries have `task_id`, `display_name`, `description`, `default_cron`, `default_enabled` (see TVMaze).

## All of the data

**The rule for every plugin: get all of the data.** Whatever the source makes available and accessible is fetched and
kept. Nothing is capped, trimmed, sampled or dropped because it is large, slow, rarely used or has no screen yet.

* **How deep.** Take the subject, everything it is made of, and everyone and everything involved in those, with all the
  metadata about each. For music: the artist or band, every album, every song on each album, and all of the people
  involved in the album. The same shape applies to any type (a show, its seasons and episodes, and the people involved).
* **Where it stops.** Do not branch from one subject to another. A person or company involved is fetched as itself (its
  own profile, pictures, ids and other metadata); their other works, and the other artists, shows or books those lead
  to, are not followed.
* **Accessible** means the source's API and the data files it publishes. A limit on one route is a reason to look for
  another.
* **Gaps are stated.** Anything that cannot be obtained, or that the source's terms restrict, is named in the design and
  told to the owner. Only the owner decides to leave something out.
* A slow or heavy fetch runs in the background (see [PLUGIN_NEW_TYPE_CHECKLIST.md](PLUGIN_NEW_TYPE_CHECKLIST.md),
  section 2, which has the checks that prove all of this).

## 6. A minimal metadata provider

`ExampleMetadataProvider.cs`:

```csharp
using Chronicle.Plugins;
using Chronicle.Plugins.Models;

namespace Chronicle.Plugin.Example;

public sealed class ExampleMetadataProvider : IMetadataProvider
{
    private string _apiKey = "";

    // ── identity (must match manifest.json) ──────────────────────────────
    public string PluginId => "chronicle.plugin.example";
    public string Name     => "Example";
    public string Version  => "1.0.0";
    public string Author   => "You";

    // ── what this plugin can do ──────────────────────────────────────────
    public MediaTypeSupport[] GetSupportedMediaTypes() =>
    [
        // MediaTypeName must match a Chronicle media type ("movies", "tv", "music"...). If it is new, DisplayName and
        // the hierarchy fields describe it and Chronicle creates it for you.
        new MediaTypeSupport { MediaTypeName = "movies", DisplayName = "Movies", HierarchyLevels = 1 },
    ];

    public PluginSettingsSchema GetSettingsSchema() => new()
    {
        Settings =
        [
            new SettingDefinition { Key = "api_key", Label = "API key", Type = SettingType.Password, Required = true },
        ],
    };

    // Called with the saved settings at load and whenever the user saves them. Do not do slow work here.
    public void Configure(IReadOnlyDictionary<string, string> settings) =>
        _apiKey = settings.TryGetValue("api_key", out var key) ? key : "";

    // ── search: return scored candidates for what Chronicle already knows ─
    public async Task<IReadOnlyList<ScoredCandidate>> SearchAsync(MediaSearchContext context, CancellationToken ct = default)
    {
        // context.Name, context.Year, context.KnownExternalIds ("imdb" -> "tt0133093") ... tell you what to look for.
        await Task.CompletedTask;
        var hit = new MediaMetadata { ExternalId = "1234", Source = PluginId, Title = context.Name, Year = context.Year };
        return [new ScoredCandidate(hit, Score: 90, ScoreReason: "exact title")];
    }

    // ── fetch the full record for one id ─────────────────────────────────
    public Task<MediaMetadata> GetByIdAsync(string externalId, CancellationToken ct = default) =>
        Task.FromResult(new MediaMetadata
        {
            ExternalId = externalId, Source = PluginId, Title = "The Example", Year = 2020,
            Overview = "A film about examples.", Genres = ["Documentary"],
            PosterUrl = "https://example.com/poster.jpg",
        });

    public Task<byte[]> GetImageAsync(string url, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<bool> HealthCheckAsync(CancellationToken ct = default) => Task.FromResult(_apiKey.Length > 0);
}
```

Things worth knowing:

* **Scores** are 0-100. Chronicle only accepts a match above its threshold, and prefers `IdentifierMatch = true` (you
  matched on a known external id) over a name match.
* **Return everything you have.** Chronicle is lossless: fields that do not map to a first-class column (`ExtendedData`,
  `AdditionalImages`, `AlternateNames`, `Cast`, `Crew`, `Tags`) are stored, not dropped. Do not trim data to be tidy.
* **Throw `PluginAuthException`** when credentials are wrong or expired; Chronicle then shows the plugin as needing
  attention instead of retrying forever.
* **What you throw decides what happens to the item.** An empty result is NotFound for good; `InvalidOperationException` is
  Skipped for good; most other exceptions, a timeout or a 5xx included, burn a retry and end Exhausted at 3; only a 429 or an
  `HttpRequestException` with no status code pauses the pass without penalty. The host's call guard also gives every call 25
  seconds and reads a timeout as "no result". Before writing any error handling, read section 6a of
  [PLUGIN_NEW_TYPE_CHECKLIST.md](PLUGIN_NEW_TYPE_CHECKLIST.md), which lays out the host's behaviour per caller.
* **Needing a person.** `PluginCallContext.IsPersonStarted` is true only for work a person has just asked for (Run on a
  task, Refresh on an item); never ask for someone at the screen otherwise. When no further item can be worked on for a
  reason that is not the item's (nobody there, or they declined), throw `PluginRunStoppedException`: the run ends, the items
  stay as they were, and the person who started it sees the message. Declare `call_timeout_seconds` in the manifest if a
  call can wait on a person.
* **Holding something open.** An instance that starts a process or keeps a file open should implement `IDisposable`: Chronicle
  disposes it when the plugin is disabled, removed or updated, before the plugin's folder is touched.
* **Respect `CancellationToken`**, and use one long-lived `HttpClient` (not one per call). Be polite to the service:
  honour its rate limits; Chronicle may call you thousands of times on a first import.
* **Log through `Microsoft.Extensions.Logging`.** Each plugin gets its own log file. Never log secrets.
* **Never hard-code anything about one person's setup** (paths, addresses, names). Take it from the settings schema.
* Episode lists and person credits are optional overrides (`GetEpisodeListAsync`, `GetPersonCreditsAsync`).
* **What is beneath an item, and where an item sits.** Whatever the user adds by hand is added with everything beneath it, and an
  item added below the top of its hierarchy is filed under its ancestors. Two optional pieces support that, both defaulting to
  "nothing", so a plugin that implements neither is unaffected (a plugin that does needs Chronicle 0.20.82 or later in its
  manifest's `min_chronicle_version`):
  * `GetChildrenAsync(externalId, hierarchyLevel)` returns the items one level beneath the item the id names, as
    `ProviderChild` (title, position, the child's own id when it can be asked about in turn, year ...): an artist's albums, an
    album's tracks, an author's series and standalone books, a series' books. Chronicle calls it again for each child that carries
    an id, so a provider only ever answers for one level. A TV show's episodes go through `GetEpisodeListAsync`, one season at a time.
  * `MediaMetadata.Lineage` lists the ancestors of the item a fetch returns, top first (`ProviderAncestor`: name and, when it has
    one, id): a book's author and, when it has one, its series; an album's artist; a track's artist and album. Leave it empty for
    a top-level item, and for a track whose album you cannot name (the artist alone would file it one level too high).

Settings types: `Text`, `Password`, `Number`, `Boolean`, `Dropdown`, `MultiSelect`, `Url`, `FilePath`, `TextArea`, and
`Notice` (a read-only callout, saved as nothing). Passwords are stored encrypted.

## Reporting scores

> **Status:** built: the score badges (value, scale, percent, star, votes, variant, attribution) and the site-style `look`, `thresholds`, `label`, `shape`, `font_family`, `text_color` and `logo_url` fields below (plan: `docs/plans/2026-11-24-detail-page-scores.md`).

If your source has a **score** (a rating a person or critic gave), Chronicle shows it on the item's detail page, in a badge that looks like your source's own. Nothing in Chronicle names your plugin: you describe your source in `manifest.json` and report the number.

**Report the number in the source's own scale**, in `extendedData.ratings[]`:

```json
"ratings": [ { "key": "imdb", "variant": null, "value": 8.2, "scale": 10, "votes": 787753, "url": "https://www.imdb.com/title/tt8579674/" } ]
```

* `key` names what is measured (`imdb`, `tmdb`, `rottentomatoes`, `metacritic`, or your own source). The same key from several plugins is shown once.
* `variant` separates two scores from one source (`critics` / `audience`; Rotten Tomatoes and Metacritic each have two). Leave it null otherwise.
* `value` and `scale` are the source's own (`4.2` of `5`, `82` of `100`). Never convert to /10 yourself, and never send a bare number from an unknown scale.
* If you only set the plain `rating` field, say its scale in the manifest (`stored_scale`).
* **A score is not a rank, popularity, play count or follower count.** Report those elsewhere (`popularity`), never as a rating.

**Declare your source in the manifest:**

```json
"rating_sources": [
  { "key": "tmdb", "display_name": "TMDB", "stored_scale": 10, "scale": 100, "display": "percent",
    "look": "ring", "logo_url": "https://...", "attribution": "optional required sentence" }
]
```

* **A plain `rating` shows only if you declare your source here** (a bare number of unknown scale is never shown); `stored_scale` is the scale you store it in, `scale` the scale your site shows, `plain_rating: true` marks which entry the plain rating belongs to (default: the first). Scores you report in `extendedData.ratings[]` carry their own scale and always show.
* `display`: `outOf` (the default, `8.2/10`) or `percent`. Use whatever your site shows; a bare `4` is never shown.
* `star`: `single` (one star) or `row` (one star per point of the scale: five or ten) **only if your site shows stars**; otherwise leave it out (no star is drawn). **Open your site and check; do not guess.**
* `look`: how the badge is drawn so it resembles your site. The host has five renderers and a manifest only picks one by name (any other word is `plain`): `plain` (default: mark, then the score), `star-text` (a star, the score in bold, the vote count under it), `ring` (a circle with a progress ring and the whole-number percent), `icon-percent` (a state icon and a percent) and `badge` (a coloured block holding the number). Open the site and copy its real widget; do not guess.
* `label`: the name your site gives the score ("User Score", "Tomatometer", "Metascore"), shown beside it.
* `thresholds`: `[{ "min": 61, "color": "#00CE7A", "track": "#204529", "icon": "fresh" }]`, tiers against the score's value as 0-100; the highest `min` not above it wins. `color` and `track` must be plain hex (`#rgb`, `#rrggbb`, `#rrggbbaa`; anything else drops the tier). `icon` is `fresh`, `rotten`, `certified`, `bucket-full` or `bucket-tipped`, drawn by Chronicle in the tier's colour (any other name is no icon). `ring` uses colour and track, `badge` the block colour, `icon-percent` colour and icon.
* `shape`: `circle` for a round `badge` (default square); `text_color`: the number's colour on a `badge` (hex).
* `font_family`: one of `Roboto`, `Source Sans 3`, `Libre Franklin`, `Nunito Sans` (open licences, bundled with Chronicle; see `THIRD_PARTY_FONTS.md`). A manifest cannot supply a font file or address, and a proprietary face is never bundled: pick the nearest open one.
* `logo_url`: your source's logo (an image or SVG on its site, or a `data:` URI), used as the badge's mark in place of the plugin icon. Chronicle fetches it, converts SVG to PNG, caches it for a day and serves it from its own address, so the browser never contacts your site; a logo that cannot be fetched falls back to the plugin icon, then to a letter. Do not declare a logo you may not use.
* `state` (on a score entry in `extendedData.ratings[]`, optional): a state the source itself reported, one of the icon names above (for Rotten Tomatoes, `certified` for a Certified Fresh score). It picks the icon in place of the tier's. Any other value is ignored.
* **A source with two scores** declares one `rating_sources` entry per `variant`; each has its own look, label and thresholds, and a variant nobody declared is drawn plain. Rotten Tomatoes and Metacritic, as their sites draw them (copy these, and report the score under the same `key` and `variant`):

```json
{ "key": "rottentomatoes", "variant": "critics",  "display_name": "Rotten Tomatoes", "scale": 100, "display": "percent", "look": "icon-percent",
  "label": "Tomatometer",   "font_family": "Libre Franklin",
  "thresholds": [ { "min": 0, "color": "#0AC855", "icon": "rotten" }, { "min": 60, "color": "#FA320A", "icon": "fresh" } ] },
{ "key": "rottentomatoes", "variant": "audience", "display_name": "Rotten Tomatoes", "scale": 100, "display": "percent", "look": "icon-percent",
  "label": "Popcornmeter",  "font_family": "Libre Franklin",
  "thresholds": [ { "min": 0, "color": "#0AC855", "icon": "bucket-tipped" }, { "min": 60, "color": "#FA320A", "icon": "bucket-full" } ] },
{ "key": "metacritic", "variant": "critics", "display_name": "Metacritic", "scale": 100, "look": "badge", "label": "Metascore", "font_family": "Nunito Sans",
  "thresholds": [ { "min": 0, "color": "#FF6874" }, { "min": 40, "color": "#FFBD3F" }, { "min": 61, "color": "#00CE7A" } ] },
{ "key": "metacritic", "variant": "users", "display_name": "Metacritic", "scale": 10, "look": "badge", "shape": "circle", "label": "User Score", "font_family": "Nunito Sans",
  "thresholds": [ { "min": 0, "color": "#FF6874" }, { "min": 50, "color": "#FFBD3F" }, { "min": 75, "color": "#00CE7A" } ] }
```

* `attribution`: a sentence the source's terms require, shown under the badges.

Everything is optional: with none of it your score still shows, in its native scale, plain, with no star.

## 7. Build and run it in your Chronicle

```powershell
cd W:\Scripts\Chronicle.Plugin.Example
dotnet build -c Release
```

Copy the output into a folder named after the plugin id inside Chronicle's plugins folder:

```powershell
$dest = "W:\Scripts\Chronicle\src\Chronicle.API\plugins\chronicle.plugin.example"
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item "bin\Release\net9.0\Chronicle.Plugin.Example.dll" $dest
Copy-Item "manifest.json" $dest
```

Only your own DLL and `manifest.json` (plus any third-party NuGet DLLs your plugin needs) go in the folder.

Then:

1. Because your plugin id is not in the catalog, switch on the app setting **`plugins.allow_unlisted`** = `true` (admin).
2. Start (or restart) Chronicle. It finds the folder, registers the plugin and loads it. Or call
   `POST /api/v1/plugins` with `{ "dllPath": "<full path to the DLL inside plugins/...>" }`.
3. Open **Plugins**, find *Example*, click **Configure**, enter the key, click **Health check**.
4. Add a movie and run **Fix match** or Refresh metadata; your `SearchAsync`/`GetByIdAsync` are called.
5. After every rebuild: copy the new files in, then run `dotnet run -- --accept-plugin-changes` from
   `src\Chronicle.API` (or press **Approve changed files**), then **Reload**.

For a plugin you will keep working on, put it in `RunTestEnvironment.ps1`'s list so it is rebuilt and deployed with the
others.

## 8. Test it

* Unit-test your parsing and scoring without the network: feed canned JSON to your client class.
* Add a test that `GetSettingsSchema()` has the keys `Configure` reads, and that `Configure` with an empty dictionary
  does not throw.
* Chronicle's `Chronicle.Tests.Unit` shows how providers are exercised (`MetadataEnrichmentServiceTests`).
* Check the plugin's log file (`src/Chronicle.API/logs`) after a real lookup. Warnings there are usually a missing
  setting or a rate limit.

## 9. Publish it so others can install it

Installing from the catalog works from **GitHub releases**:

1. Put the plugin in its own public repo (for example `you/Chronicle.Plugin.Example`) with `manifest.json` at the root.
2. Build, then zip the contents of the output folder (the DLL, `manifest.json`, and any dependencies, no `Chronicle.*`
   host assemblies) into **one `.zip`**.
3. Create a GitHub release whose tag is the version (`v1.0.0`) and attach exactly that one zip.
4. Add the plugin to `plugins.json` at the root of Chronicle's repository and open a pull request:
   `{ "plugin_id": "chronicle.plugin.example", "github_repo": "you/Chronicle.Plugin.Example", "tags": ["movies", "metadata"] }`.
   No Chronicle release is needed: once the file is merged, every Chronicle picks the plugin up within about fifteen minutes
   (or at once with **Refresh** in the catalog panel). The catalog entry is resolved live from your latest release and the
   `manifest.json` at that tag, so you do not re-submit for each release: publish a new release and Chronicle's update check
   offers it.
5. Keep the manifest `version` equal to the release tag; the update check compares them.

The catalog file is the allowlist that keeps unknown plugins from being installed, which is why it is reviewed through a pull request.
If you only want the plugin for yourself, skip steps 3-5 and use `plugins.allow_unlisted`.

## 10. Checklist before you call it done

- [ ] `plugin_id` identical in `manifest.json` and in code; `entry_type` correct; version bumped
- [ ] If the source has a score: reported in its own scale with `rating_sources` declared (see "Reporting scores"); a rank or popularity is never reported as a rating
- [ ] Only your DLL, `manifest.json` and third-party dependencies in the folder (no `Chronicle.*`, `Microsoft.*`, `System.*`)
- [ ] `Configure` tolerates missing settings; `HealthCheckAsync` returns false (not an exception) when unconfigured
- [ ] All of the data is fetched and kept (see "All of the data"): every field, the whole hierarchy, everyone involved; anything not obtainable is named in the design
- [ ] No secrets in logs; no hard-coded paths, hosts or names
- [ ] Rate limits respected; `CancellationToken` honoured
- [ ] Tested with `--accept-plugin-changes` after the last rebuild, then loaded, configured and health-checked in the UI
- [ ] README says what it does, what it needs (account/API key), and how to install it
- [ ] Every declared field (`SupportedFields`, `LevelFields`) is one of the host's canonical names, and a test proves it (see PLUGIN_AUTHORING.md, "Making your data show")
- [ ] Every image is returned, typed (`AdditionalImage.Type`), and `PosterUrl` is filled whenever any picture exists
- [ ] The README tells the administrator to add the plugin to the Metadata Assignment lists, and says where it sits by default
- [ ] A rate-limited or slow plugin is `EnrichOnly`, the interactive search gets 4 seconds
- [ ] Works with no other plugin installed: ids from other sources are optional, kind-checked, and a test runs with none
- [ ] Nothing placed under `ExtendedData.ids` unless a plugin accepts that exact form for that kind of item

## Scrobblers: clients that report playback

A scrobbler runs next to the player (a Kodi add-on, a TV app) and uses only the HTTP API. Nothing is installed in
Chronicle. Every reply is the usual envelope, `{ success, data, error: { code, message }, pagination }`.

### Pairing

A scrobbler never keeps a password. It ends up with its own API key, sent as `X-API-Key`.

1. `POST /api/v1/auth/device` with `{ "deviceName": "..." }` (100 characters at most) returns `code`, `displayCode` and
   `verificationUrl`.
2. The user approves it in a browser (QR code or the address). A device that cannot send anyone to a browser can instead
   ask for the user name and password, call `POST /api/v1/auth/login`, approve its own code with
   `POST /api/v1/auth/device/{code}/approve` (the session token as `Bearer`; an API key is refused), and end that session
   with `POST /api/v1/auth/logout` whether or not approval worked.
3. `GET /api/v1/auth/device/{code}/poll` until `status` is `approved`. The `apiKey` comes **once**: store it, in the
   platform's secure store if there is one, before doing anything else.
4. Check it with `GET /api/v1/users/me`.

Pairing is limited per address (by default 10 starts an hour and 20 unknown codes per 15 minutes). On 429 honour
`Retry-After`.

Offer the QR code first: `GET /api/v1/auth/device/{code}/qr` is a PNG of the `verificationUrl`. Show it with the code,
the address and the time left (`expiresInSeconds`), and say plainly when the device is connected.

### The server address

* Use the address as typed. Do not add the API port to it: Chronicle is often behind an ordinary web address or on its
  web port (8888), where port 7979 is not reachable.
* `verificationUrl` is built from the address the client used. Pair through one that serves the web page: the API port
  on its own answers the API, but `/a/{code}` there is a 404.
* `GET /api/health` (no key) answers `{ "status", "timestamp" }` and is enough to tell whether an address is Chronicle.
  A TV client can try a few conventional local names and spare the user any typing.
* On a TV, do not rely on the system keyboard: it may be handed to a phone remote app. Draw your own for any fallback
  typing, and make the focused key obvious.

### Reporting

`POST /api/v1/scrobble`:

```json
{ "title": "Show name", "mediaType": "episode", "season": 3, "episode": 1, "episodeTitle": "Name",
  "progressPercent": 29.1, "deviceName": "Living room TV" }
```

* For an episode, `title` is the **show**; season, episode and the episode's name go in their own fields. For a film,
  `mediaType` is `movie`, with `year` if you know it. Send `externalIds` if the player has them.
* **An item Chronicle cannot match is created.** A wrong or half-read title leaves junk in the library, so send nothing
  when you are not sure what is playing, or how far through it is.
* **Each scrobbler has its own "watched" setting.** Offer it in the client and send it as `watchedPercent` (1 to 100)
  on every report, queued ones included. Chronicle marks the item watched when `progressPercent` reaches it. A report
  without `watchedPercent` is judged by the server's "Counts as watched at" value (`tuning.scrobble.watched_percent`,
  80 unless changed). Current defaults: Kodi 80, Netflix 90, Audiobookshelf 98.
* **Pace**, as the Kodi scrobbler does: every 30 seconds while playing, sooner on a jump of 5%, never closer than 15
  seconds, a last report when playback ends or is left, nothing while it stays paused (one report of
  where it was paused is fine, and the Netflix TV app sends it). When playback resumes part-way, do not send an opening
  report.
* "Now playing" is inferred from recent events: a report is the start and the pings keep it alive. There is no start call.
  To end it sooner than the activity window, send `POST /api/v1/scrobble/stopped` `{"deviceName": "..."}` when playback stops or
  pauses (the device's entry disappears at once; its next scrobble brings it back). It is optional: a scrobbler that sends nothing
  simply fades out after the window.
* **Music.** For a track send `mediaType` `track`, `title` (the track), `artistName` and `albumName`: artist, album and title
  together identify it, filed under Artist > Album as an import files it, so the same song on two albums, or the same album
  name under two artists, are different items. An artist without an album is refused (422 `ALBUM_REQUIRED`): send nothing
  rather than guess the album. Music keeps no resume position and no in-progress state: a report below its `watchedPercent` is
  only a "now playing" event, and only a report at or above it counts as a play. A play that another source (a Last.fm or
  ListenBrainz import, another scrobbler) already recorded within `tuning.play.same_play_seconds` (90) for the same item is not
  recorded twice, whichever arrives first, so stamp the completion with the time the play **started** (what Last.fm and
  ListenBrainz use) and send it once.
* `deviceName` is what the Now playing card and history show. A client that reports one app on a device adds it to the
  name (`Living room TV · Netflix`).

### When you cannot tell what is playing

Silence looks like nothing being watched. If playback has plainly been running for several minutes and the client still
has no title it may send, `POST /api/v1/scrobble/unidentified` once for that fault:

```json
{ "deviceName": "Living room TV · Netflix", "playingSeconds": 300,
  "heard": [ { "kind": "LOADING", "secondsAgo": 305 }, { "kind": "PLAYING", "secondsAgo": 301 } ] }
```

* `heard` (100 at most) is what the client received, as short kind names (letters, digits, `_`), never text from the player.
* Nothing is added to the library. The report is written to Chronicle's log; nobody is notified (`{ "notified": false }`
  always, kept so existing clients keep working).
* Send nothing more until you have identified something again. Show nothing on the player and interrupt nothing.
* An older Chronicle answers 404: drop it.

### Queued and replayed reports

* A live report has **no `timestamp`**; Chronicle uses its own clock.
* A report sent later carries the time it happened, in UTC. Work it out from the `Date` header of a Chronicle reply minus
  the time that has passed: device clocks are often wrong.
* Keep that timestamp the same on every retry. Chronicle treats the same user, item and timestamp as one event.
* Never give two different items the same timestamp: Chronicle takes that as a bulk import gone wrong and does not mark
  the item watched. A timestamp at or before the user's reset of an item is ignored.
* 401: stop, keep the queue, tell the user the device is no longer registered. 429: wait. Other 4xx except 408: drop that
  report. 5xx or no answer: back off and retry. Cap the queue, and drop in-between progress before a completion.

### Before you trust a player

* Record what the real player gives you (positions, states, titles) and replay those recordings through your code.
  Recordings are someone's viewing history: keep them out of Git.
* A position can be left over from the previous item, read zero, then jump to the resume point. It can also reset to zero
  as the user leaves. Reporting any of those moves the user's progress wrongly.
* A "loading" signal does not always mean a new item: some players raise it during a seek.
* Do not write titles or secrets to logs.

## Holding more records than one item can carry (`IProviderRecordSource`)

Optional, beside `IMetadataProvider`. A provider whose subject has far more records than an item holds (every pressing of an album, each
label) returns them on `MediaMetadata.Records` (kept whole, as the provider sent them) and names the ones it did not read on
`MediaMetadata.RecordRefs`. Neither reaches the item's own metadata. Chronicle stores records in `provider_records` (a version is kept only
when the content changed), fetches the referenced ones in the background job `fetch-referenced-records` (declare it under
`background_tasks`; the job starts itself when records are queued) and asks the plugin to `ComposeAsync` a group (usually an album) from what
is held. What a composition returns is stored as a contribution and merged into the item on every refresh, so it is never lost.

- `FetchRecordAsync` throws `KeyNotFoundException` when a record is gone, `PluginAuthException` when the credential is refused, and an
  exception with `Data["RetryAfter"]` (a `TimeSpan`) to ask for a pause. A 403 is answered with `Unavailable(NotPermitted)`.
- Keep what changes on its own (counts, prices, ratings) in a record apart from what does not, or every fetch makes a new version.
- Composing runs with whatever is held; `IHeldRecords.Missing` lists what is not. Leave out whatever needs everything (a combined score).
- `RecordRef.SkipForPeople` drops a reference for a person item that shares the provider's id.
- Items listed beneath another (an artist's albums) come back as `RecordFetch.Children`; Chronicle creates them under library artists only.
- Removing the plugin removes its records and groups with everything else it put in Chronicle.

## A connection that belongs to one person (`account_settings`)

A plugin whose token is one person's (a personal access token for their collection) lists those setting keys in its manifest:
`"account_settings": ["personal_token"]`. The administrator who saves one (or presses "This is my account", `POST /api/v1/plugins/{id}/account-owner`)
becomes the owner (`plugin_account_owners`); clearing every one unbinds. From then on every import, sync and export for the plugin runs for
the owner only (a scheduled run is the owner's; another user is refused with 403; a plugin nobody connected, or whose owner is deactivated, is
refused with 409), and other administrators see the values masked (`********`; saving the mask back changes nothing). A plugin that
declares none behaves as before. This keeps other users out of someone's account; it is not protection from an administrator, who controls
the database and can replace the token.

## Importing a library with a hierarchy (copies of an album)

`ImportedLibraryEntry` has init members for a library whose items sit in a hierarchy: `OwnershipKey` (set means "this entry is one copy or wish
of the item `ExternalId` names"; `release:R#instance`, `release:R#want`), `Level`, `Lineage` (ancestors, top first, by name and id), `UserRating`
(1 to 10; give it on one copy of an album, the most recently added rated one, or two copies will fight over it), and `Details` (notes, condition,
folder, fields, as JSON). `ImportCapabilities.LibraryIsComplete` says the library is returned whole every time.

- Two copies of one album are one item and two ownership rows. What is particular to a copy lives only in its row: the shared item gets
  title, year, ids and its place in the hierarchy, and its metadata comes from enrichment.
- An id already on an item is never replaced (a Fix Match or merge survives the next import); an item that already holds the id is taken
  wherever it sits; a name match is used only when exactly one candidate beneath the same parent holds no different id from the source.
- A copy ends a wish for the same item; a rating is written only while the user's rating is still the one the importer wrote.
- A complete library marks copies it no longer returns (`NotReportedSince`), never deletes; an empty or much shorter result marks nothing
  until the same shortfall comes twice.
- `ImportedAccountInfo.Sections` (name and JSON) is where a plugin with `account_settings` keeps its account: `plugin_account_records`, a new
  row only when a section changes, readable only by the bound user (`GET /api/v1/plugins/{id}/account`), never in the shared settings table.

