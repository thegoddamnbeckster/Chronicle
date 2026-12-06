# Chronicle.Plugin.Discogs

**Plugin ID:** `chronicle.plugin.discogs`
**Version:** 1.2.0 ([the design](../plans/2026-12-04-discogs-plugin-design.md); needs Chronicle 0.20.108)
**Repo:** `thegoddamnbeckster/Chronicle.Plugin.Discogs`
**Media types:** `music` (artist / album / track), `people` (artist, by id only)
**Auth:** Discogs application key and secret, or a personal access token. The owner enters them on the plugin's settings page; nothing asks for them anywhere else and nothing writes them to a file.
**API:** `https://api.discogs.com`, 60 requests a minute (the client paces under it; a 429 is a pause, never "not found").

## What 1.0 does

- Search, fetch by id, fix match (discogs.com addresses, `master:N`, `release:N`, `artist:N`), artwork, and an artist's children, on the current host contracts.
- Ids: `discogs:artist:N`, `discogs:master:N`, `discogs:release:N`, `discogs:track:master|release:N:key`; declared to the host as an `IExternalIdPolicyProvider` (an album's tracks embed their parent id).
- An artist's own albums only: masters and the first release of any title with no master; appearances, remixes and later pressings of a listed title are not albums.
- Everything returned is kept in `MetadataJson` under `chronicle.plugin.discogs`.

## What 1.1 adds (the record store)

- Every pressing of an album is kept whole as a record (`provider_records`: its tracklist, credits, formats, labels, companies, identifiers, notes, images), fetched by the background task **Fetch Discogs Pressings and Labels** under Discogs' limit. What changes by itself (community have/want, rating, the number for sale) is a separate figures record, so a pressing does not get a new version at every fetch.
- Each label and company is a record of its own, shared by every album that names it.
- The album gains what all its pressings have: every credited person, genres, styles, formats, countries, identifiers, a table of the pressings, and a **combined score** (every pressing's rating weighted by its votes, only when every pressing's figures are held).
- An artist's whole list of releases is one record; the albums in it that are the artist's own are created beneath library artists.

## What 1.2 adds (the owner's account)

- A **personal access token** ties the plugin to one person (`account_settings`): the administrator who saves it owns the connection; other administrators see it masked.
- **Sync Discogs Collection** imports every copy in the collection (each with its folder, notes, custom fields and rating; two copies of an album are one album and two copies), the wantlist, and the account (profile, folders, fields, collection value, lists, inventory, submissions, contributions) kept whole for that person. A copy Discogs no longer returns is marked, never deleted. Never orders or messages.

## Not built

Write-back to Discogs (rating, adding to the collection or wantlist): the export contract is built around movie and TV ids and writing to someone's real account cannot be tried without them; it is held for review. Also: the records table on the item page, cancelling a running task when a plugin is disabled, a second Discogs-wide listing of variants of one track, key aliases for merges, and host changes H-14 (albums and tracks without files), H-16 (one artist, one record by id), H-1/H-2, H-13. The design document is the plan for them.
