# Chronicle — CLAUDE.md

Self-hosted universal media tracking platform. Tracks movies, TV, music, and any custom media type through a flexible plugin architecture.

**Repo:** `thegoddamnbeckster/Chronicle`
**Status:** Active development — v0.7.0 released. Well past MVP: media/collection management,
file scanner, 12 plugins, scrobbling, sync, merge/dedup, metadata assignment, image overrides.
**Owner:** Chronicle Contributors — PowerShell/Python background, not a C# developer

---

## Tech Stack

- **Backend:** .NET 9 / ASP.NET Core / Entity Framework Core / Kestrel
- **Frontend:** React 18 + TypeScript
- **Database:** SQLite (default), PostgreSQL (production option)
- **Auth:** JWT (web/mobile) + API keys (scrobblers)
- **API:** REST, versioned at `/api/v1/`, Swagger at `/swagger`

---

## Project Structure

```
src/
├── Chronicle.Core/           # Domain models, helpers, interfaces — NO business logic
├── Chronicle.Data/           # EF Core DbContext + migrations
├── Chronicle.Services/       # Business logic, service layer
├── Chronicle.API/            # ASP.NET Core controllers, middleware
├── Chronicle.Plugins/        # Plugin interfaces (IMetadataProvider, IImportProvider, IWidgetPlugin, IThemePlugin)
└── Chronicle.Web/            # React frontend

tests/
├── Chronicle.Tests.Unit/
└── Chronicle.Tests.Integration/
```

`src/Chronicle.Plugins.TMDB/` exists on disk but is NOT in the solution — it's a vestigial
early reference implementation. The real TMDB plugin is the sibling repo described below.

### Plugins live in their own repos

Plugins are NOT part of this repo and are NOT bundled into Chronicle's releases. Each is a
sibling directory (`W:\Scripts\Chronicle.Plugin.*`) with its own GitHub repo, its own version
number, and its own releases — users download only the ones they want. As of v0.7.0: TMDB,
MusicBrainz, FileScanner, FanEdit, MoviesRemastered, Simkl, Trakt, Hardcover, FanartTV,
TheTVDB, TVMaze, Themes.Default.

Chronicle's own releases ship source/tag only, with no attached build artifacts.

`scripts/RunTestEnvironment.ps1` rebuilds every plugin from its sibling directory and deploys
the DLLs into `src/Chronicle.API/plugins/` — that's why plugin code changes need that script,
not just a `dotnet build` of the API.

---

## Architecture Rules

1. **Plugin-first** — All media type support and metadata scraping goes through plugin interfaces. Nothing hardcoded.
2. **Generic data model** — No type-specific tables. `media_types`, `media_items`, and `media_groups` use JSON metadata columns for type-specific fields.
3. **Layer separation** — Domain models/interfaces in Core. Data access in Data. Business logic in Services. HTTP concerns in API only.
4. **Async everywhere** — All I/O operations use async/await. Suffix with `Async`.
5. **Stateless plugins** — Plugins don't store state between calls. Use settings and the database.
6. **Lossless ingestion** — Chronicle stores everything it receives. Every field from every scrobbler payload, metadata provider response, and file scanner result must be persisted — nothing is silently discarded. Fields that don't map to first-class schema columns go into the item's `metadata_json` column, partitioned by source (e.g. `{"tmdb": {...}, "fileScanner": {...}}`). This guarantees that data is never lost at the point of ingestion and can be surfaced or re-processed later without a re-fetch.

---

## Key Interfaces

```csharp
// Metadata scraping — all plugins implement this
public interface IMetadataProvider
{
    string Name { get; }
    string Version { get; }
    MediaTypeSupport[] GetSupportedMediaTypes();
    PluginSettingsSchema GetSettingsSchema();
    Task<MediaMetadata> SearchAsync(string query);
    Task<MediaMetadata> GetByIdAsync(string id);
    Task<byte[]> GetImageAsync(string url);
    Task<bool> HealthCheckAsync();
}

// Dashboard widgets
public interface IWidgetPlugin
{
    string WidgetType { get; }
    string DisplayName { get; }
    List<SettingDefinition> GetSettings();
    Task<WidgetData> RenderAsync(WidgetSettings settings);
}
```

---

## Database Design (Key Tables)

- `users` — Accounts, bcrypt passwords (cost 12), JSON preferences, identity fields (first/last/handle)
- `user_contacts` — Any number of ways to reach a user; `kind` is free-form, not an enum
- `media_types` — Configurable types with hierarchy levels, interaction verbs, progress units
- `media_groups` — Groups versions of same media (e.g., Blade Runner theatrical vs Director's Cut)
- `media_items` — Individual media; hierarchical via `parent_id` (show→season→episode)
- `media_external_ids` — Cross-references to TMDB, IMDB, TVDB, MusicBrainz
- `interaction_events` — Every scrobble/watch/listen event
- `user_libraries` — User's tracked media with status (watching, completed, dropped, etc.)
- `watch_sessions` — Rewatch session grouping
- `plugins` — Installed plugins with encrypted settings JSON
- `app_settings` — Global key-value config

Migrations are EF Core code-first migrations (`src/Chronicle.Data/Migrations/*.cs`), applied
with `dotnet ef database update`. There is no hand-written SQL migration set and no
`schema_version` table — EF's own `__EFMigrationsHistory` tracks what's applied.

---

## API Patterns

**Response envelope:**
```json
{ "success": true, "data": {...}, "pagination": {...} }
{ "success": false, "error": { "code": "MEDIA_NOT_FOUND", "message": "..." } }
```

**Auth:** `Authorization: Bearer {jwt}` for web, `X-API-Key: chr_live_...` for scrobblers.

**Key endpoints:** `/api/v1/scrobble`, `/api/v1/media/search`, `/api/v1/media/{id}`, `/api/v1/users/me`, `/api/v1/auth/login`, `/api/health`

---

## C# Conventions

- Microsoft C# Coding Conventions + `.editorconfig`
- PascalCase public members, `_camelCase` private fields
- 4-space indentation
- Constructor injection for dependencies
- Custom exceptions per domain (e.g., `MediaNotFoundException`)
- Log all operations, each plugin gets its own log file

## TypeScript/React Conventions

- Functional components with hooks
- Strict TypeScript (no `any`)
- UI aesthetic matches Sonarr/Radarr

---

## Git Workflow

- **Branches:** `main` → `develop` → `feature/*`, `bugfix/*`, `hotfix/*`, `release/*`
- **Commits:** Conventional Commits — `feat(scope): message`, `fix(scope): message`
- **Merge:** Squash-and-merge for features, merge commit for releases
- **Always branch from `develop`**, merge back to `develop`, release merges to `main`

---

## Commands

**Start the dev environment with the script, not `dotnet run`:**

```powershell
.\scripts\RunTestEnvironment.ps1                # API + web + ABS bridge, each in its own window
.\scripts\RunTestEnvironment.ps1 -ApiOnly       # API only
```

It kills stale processes, rebuilds and redeploys every plugin DLL, then starts everything.
Running `dotnet run` by hand starts only the API with stale plugins — and leaves the frontend
down, which looks exactly like "I can't log in".

Ports come from `ports.json` at the repo root (the single source of truth, read by both
`vite.config.ts` and the API): **API 7979, web 8888.** The ABS bridge runs on 9877.

```bash
# Backend
cd src/Chronicle.API && dotnet restore && dotnet build
cd tests && dotnet test                                   # both suites

# Frontend
cd src/Chronicle.Web && npm install
cd src/Chronicle.Web && npm run lint
cd src/Chronicle.Web && npx tsc --noEmit                  # type-check
cd src/Chronicle.Web && npm run build

# Database (EF Core code-first)
dotnet ef database update                                 # Apply migrations
dotnet ef migrations add MigrationName                    # Create migration
```

**Build gotcha:** `dotnet build` fails with MSB3027/MSB3021 file locks while Chronicle.API is
running. Stop it first (`Get-Process Chronicle.API | Stop-Process -Force`), or just use
RunTestEnvironment.ps1, which handles the kill-build-start ordering itself.

---

## Testing Requirements

- Unit tests: 80%+ coverage target
- Integration tests for critical paths (scrobble flow, auth, plugin loading)
- Test files alongside source with `.test.ts` (frontend) or in `tests/` projects (backend)
- Never commit code without corresponding tests

---

## Artwork overrides (image pinning)

Any image Chronicle knows about can be pinned into any of the 8 canonical artwork slots
(`poster_url`, `backdrop_url`, `logo_url`, `banner_url`, `thumb_url`, `clearart_url`,
`disc_url`, `character_art_url`). Key invariants:

- Pins live in `media_items.MetadataJson` under the reserved top-level `_overrides` key —
  sibling to `_resolved`, no separate table. Any code that rewrites MetadataJson must
  preserve it.
- `MetadataResolutionService.ResolveAsync` checks `_overrides[field]` **before** the
  plugin-priority walk, so a pin wins over every provider and survives refresh, merge, sync,
  and bulk recompute — all of which funnel through ResolveAsync. It stays until cleared.
- An image's source type only decides how it's grouped for browsing, not what it can become:
  a backdrop can be pinned as a poster, and one image can hold several slots at once.
- Assignment UI lives **only** inside the full-size image viewers, never on the detail page.
- Reset is available at five scopes: one slot, one item, one item + all descendants
  (collections/shows), one media type, and library-wide.

**Collections are a special case.** A collection container can never be enriched the normal
way: `collection:` external IDs are excluded from enrichment seeding (a container id is not a
movie id), and a name-search fallback finds nothing because no provider's search endpoint
returns collections. `MovieCollectionService.EnsureCollectionStubsAsync` is the only place a
provider is asked about a collection *by id*, so it's the only place a collection can get
artwork — it stores the provider's poster/backdrop/additionalImages onto the container
(`PersistCollectionMetadataAsync`) before using the parts list. **Rebuilding the collection is
what refreshes its artwork**; "Refresh metadata" does nothing for a container. TMDB carries
dozens of alternates per collection (81 posters for Die Hard, 100 for Fast & Furious) via
`/collection/{id}/images`, deliberately requested with no `language` filter.

Partition keys in `MetadataJson` are **full plugin ids** (`chronicle.plugin.tmdb`), not short
sources (`tmdb`) — the assignment-priority map is keyed by plugin id, so a short key stores
fine and then silently resolves to nothing.

**Kodi:** movie sets have no scraper hook, so their art reaches Kodi only as files written into
the "Movie set information folder" by `collection_sync.py`. Automatic art is fill-only there
(never clobber hand-curated files), but a slot the user pinned in Chronicle overwrites —
`ScraperCollectionDto.PinnedSlots` is what tells the addon which. An overwrite is followed by
`Textures.RemoveTexture`, since Kodi only re-hashes local images about once a day.

---

## User management

Managed from **Settings → Users** (its own nav section, last within Settings): *My Profile*
for everyone, *Manage Users* for admins only. Key invariants:

- Every route exists twice — `/users/me/*` for the caller, `/users/{id}/*` gated on the
  `Admin` role. The self routes scope contact lookups by the caller's own id, so guessing
  another user's contact id returns 404 rather than editing it.
- **The last active admin cannot be demoted, deactivated, or deleted** (`409 LAST_ADMIN`).
  A deactivated admin doesn't count as a backup — it can't log in.
- An admin cannot delete or deactivate their own account, and must supply the current
  password to change their own (an admin reset for *another* user needs none).
- **Deactivate/delete cut off live sessions immediately.** JWTs are stateless with a 24-hour
  life, so `DeactivatedUserCache` (singleton, checked in `OnTokenValidated`, seeded from the
  DB at startup) blocks removed ids, and `ApiKeyAuthenticationHandler` refuses keys on
  inactive accounts. Anything that adds a new auth path must consult both.
- Display name resolves `displayName` → `handle` → `firstName lastName` → `username`.
  The API returns `resolvedDisplayName`; don't recompute it beyond a live form preview.
- `contacts[].kind` is free-form and lowercased. Never turn it into an enum — a new social
  network must not require a migration. `CONTACT_KINDS` in `api/users.ts` is a picker
  convenience only, with an "Other…" escape hatch.
- Deletion never orphans media (`media_items` has no owner). It cascades the account's own
  rows and nulls `media_item_merges.merged_by_user_id`. Deactivation is the reversible
  option and should be the default suggestion.

**Migration gotcha:** `dotnet ef database update` hangs indefinitely against the dev DB on
Windows (EF9 takes an exclusive SQLite lock — see the comment in `Program.cs`). Don't wait on
it. `Program.cs` applies pending migrations at API startup, so just run
`RunTestEnvironment.ps1`.

## People: never a second record

Every automatic path that can create a person goes through one gate (`PersonResolutionService.Gate.cs`; design
`docs/plans/2026-12-05-discogs-host-changes.md` s.8a). Key invariants:

- **A new person only when it is certain nobody is them**: no candidate under any name key (`PersonNameKeys`, table
  `person_name_keys`, kept by `ChronicleDbContext` on every name or alias change), or every candidate proven not to be.
  Otherwise the credit **waits** (`media_credits.person_media_item_id` null) and the title shows the name without a link.
- A name alone never attaches a credit's id to a person. A credit with no id links only to a single namesake.
- A provider's record counts only if it bears one of the names it was asked about under, and a person is asked for in the
  provider's own id form (`ExternalIdPolicies.AsProviderWrites`). Cross-references on a person are never written in a
  provider's title format. Dates that differ without being years apart neither link nor create.
- **Matching rests on no one plugin** (a test fails if the matching code names one): names, ids, cross-references, dates,
  photos, titles and filmographies, with evidence taken from whichever providers know either side.
- Waiting credits are retried when their title gains credits and nightly (Duplicate Maintenance), which also fetches
  provider records for them, once each (`tuning.people.records_per_run`).
- A bulk update that renames people bypasses the name keys: add the keys in the same change.

## Adding by hand

Key invariants (see `DescendantsService`, `ShowStructureService`, `FileScanService.AddFromSearchAsync`):

- **Everything beneath what is added comes with it.** `QueueDescendants` (FileScanController) runs `IDescendantsService` in the
  background after an add, for any media type whose `HierarchyLevels` > 1 (never a list of type names): providers answer
  `GetChildrenAsync` one level at a time; an episodic type goes through `ShowStructureService` (the Kodi scraper's episode guide).
  It only creates what is missing. Refreshing an item with no children does the same.
- **An item below the top of its hierarchy is filed under its ancestors.** A provider names them in `MediaMetadata.Lineage`
  (book: author, series; album: artist; track: artist, album); `FileUnderLineageAsync` finds or creates them with the scanner's
  `UpsertGroupItemAsync`. Adding a misplaced top-level item again files it. Never create a book, album or track at level 0.
- **A search for one media type returns that type's results only.** `LibraryItemResolver.BelongsInSearchOf` drops a result the
  library holds solely under another type, for every type (a TV show never shows in an Anime search; a Fan Edit never among Movies).
  Types are never merged by id or title at add time.
- **Fix Match on an id another item already owns drops the item's own link** and leaves the row NotFound. Check
  `media_external_ids` for the target id first; an "id differs from Sonarr/Lidarr" result where the arr id is already held by another
  item is a duplicate (merge it), not a wrong id. Merge moves children across without merging same-named ones, so merge duplicate
  tracks under the survivor too.
- **`GET /api/v1/scraper/arr-compare`** (admin, read-only) compares shows, films, music and books with Sonarr, Radarr, Lidarr and
  Readarr (`family=tv|movie|music|books`). Readarr entries carry no nested author and its unfiltered book list is monitored editions
  only, so the Arr plugin reads books author by author.
- Restarting the API signs every browser session out (sessions are in memory). A job of more than a few minutes belongs on the
  server (set the rows Pending and `POST /api/v1/enrichment/{pluginId}/run`), never in a browser tab.

## Removing a plugin

One process, always (`PluginService.UninstallPluginAsync` / `CompleteRemovalAsync`): a plugin is removed together with everything it
put in Chronicle, never merely hidden or disabled. Do not delete a plugin's folder or row by hand.

- It is **recorded first** (an `app_settings` marker `plugin_removal.{pluginId}`, the plugin disabled and unloaded), done in **small
  atomic steps** (chunks of rows, batches of items; no single huge transaction, because SQLite's write lock would block every other
  task), and the plugin's own record and the marker are deleted **last**. A removal cut short stays visibly "being removed" and
  `PluginHostService` finishes it at the next start. Every step removes only what is left, so running it again is harmless.
- It removes: `media_enrichment` rows, `media_external_ids`, `media_credits`, `person_headshots` and `person_provider_credits` for the
  plugin's source, its background tasks, notifications keyed by its id, its top-level key in every item's `MetadataJson` (each such
  item is re-resolved so nothing it supplied lingers in `_resolved`), its entries in `metadata_assignment.config`,
  `plugin_display_order.config` and `scheduler.task_priority_order`, any setting keyed by its id, and finally its own folder inside
  the plugins folder (a folder outside it is never deleted). It leaves the user's own data: library entries, ratings, watch history.
- An enabled plugin whose files are **missing at startup** is not purged on a guess (an unmounted drive looks the same): administrators
  get a one-time `plugin.missing` notification, and removing it on the Plugins page removes its data with it.
- Disabling a plugin is not removing it: its data stays so it can be switched back on.

## Scores on the detail page

Every score a plugin has is shown beside the status controls, in its source's own terms (`ItemScores.Collect`, `ScoresPanel`;
plan `docs/plans/2026-11-24-detail-page-scores.md`, plugin author side in `PLUGIN_DEVELOPMENT_GUIDE.md`). Key invariants:

- **Chronicle names no plugin.** Scale, `percent` vs `outOf`, and whether a star is drawn all come from the plugin's manifest
  `rating_sources`; a test fails if a score source file names one.
- **A plain `rating` shows only for a plugin that declares `rating_sources`** (a bare number of unknown scale is never shown); scores in
  `extendedData.ratings[]` carry their own scale and always show. A value above its scale is dropped, never clamped.
- **A star only where the source's own site shows one** (`single`, or `row` = one star per scale point). Check the site; do not guess.
- The same measurement from several plugins is shown once, from the plugin highest in the type's saved plugin order; the others are
  named in the tooltip. A source's required attribution sits inside its own pill.
- A rank, popularity or listener count is never reported as a score.
- **Looks are data, renderers are Chronicle's.** A manifest picks one of five looks (`plain`, `star-text`, `ring`, `icon-percent`, `badge`) and gives `thresholds`,
  `label`, `shape`, `font_family`, `logo_url`; `ItemScores` checks every value (unknown look = plain, colours plain hex only, icons and fonts from fixed
  lists), so a manifest can never put anything else into a style. State icons are drawn inline, never fetched. Logos go through
  `GET /api/v1/plugins/{id}/rating-logo` (same filtered fetch and cache as the plugin icon; the address comes only from the loaded manifest).
- **Contract scores show for every enabled plugin**, declared or not; only a bare `rating` needs `rating_sources`.

## Documentation Reference

Full specs live in `docs/` — consult before implementing any feature:

- `ARCHITECTURE.md` — System design, data flows, scalability
- `DATABASE_SCHEMA.md` — Complete table definitions with examples
- `API_SPECIFICATION.md` — All endpoints, request/response formats
- `PLUGIN_SYSTEM.md` — Plugin interfaces, examples, best practices
- `FEATURES.md` — Detailed feature requirements
- `SECURITY.md` — Auth, encryption, rate limiting
- `UI_DESIGN.md` — Interface design, Sonarr/Radarr aesthetic
- `LOGGING.md` — Logging system design
- `DEPLOYMENT.md` — Build, package, update system
- `DEVELOPMENT.md` — Full contributor guide, PR process
