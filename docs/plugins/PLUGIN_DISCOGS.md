# Chronicle.Plugin.Discogs

**Plugin ID:** `chronicle.plugin.discogs`
**Version:** 1.0.0 (phase 1 of [the design](../plans/2026-12-04-discogs-plugin-design.md))
**Repo:** `thegoddamnbeckster/Chronicle.Plugin.Discogs`
**Media types:** `music` (artist / album / track), `people` (artist, by id only)
**Auth:** Discogs application key and secret, or a personal access token. The owner enters them on the plugin's settings page; nothing asks for them anywhere else and nothing writes them to a file.
**API:** `https://api.discogs.com`, 60 requests a minute (the client paces under it; a 429 is a pause, never "not found").

## What 1.0 does

- Search, fetch by id, fix match (discogs.com addresses, `master:N`, `release:N`, `artist:N`), artwork, and an artist's children, on the current host contracts.
- Ids: `discogs:artist:N`, `discogs:master:N`, `discogs:release:N`, `discogs:track:master|release:N:key`; declared to the host as an `IExternalIdPolicyProvider` (an album's tracks embed their parent id).
- An artist's own albums only: masters and the first release of any title with no master; appearances, remixes and later pressings of a listed title are not albums.
- Everything returned is kept in `MetadataJson` under `chronicle.plugin.discogs`.

## Not in 1.0 (still to build)

The record store and long job (every pressing in full; labels and companies as records; the combined album score), the collection / wantlist / account import (needs host changes H-3, H-4, H-10), H-9, H-16, H-14, H-1/H-2, H-13, and write-back. The design document is the plan for all of these.
