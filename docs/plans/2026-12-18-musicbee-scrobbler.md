# MusicBee scrobbler: design

Status: design revised 2026-12-18 after the owner's rulings (section 12; the played rule is Last.fm's) and reviewed twice (sections 11 and 13); not yet built. Follows `PLUGIN_DEVELOPMENT_GUIDE.md` ("Scrobblers: clients that report
playback"): a scrobbler is **not** a Chronicle plugin; it is a separate program that talks to the HTTP API with its own
API key. This one lives inside the player, as a MusicBee plugin, and is named after the convention
`Chronicle.Service.Scrobbler.<target>`: repository `Chronicle.Service.Scrobbler.MusicBee`, deliverable `mb_ChronicleScrobbler.dll`.

## 1. Goals

1. **Live.** Whatever MusicBee plays shows on the Now Playing card within a few seconds, like Kodi and Netflix, and
   disappears about 90 seconds after playback stops.
2. **History.** Each finished play (Last.fm's rule: half the track or 4 minutes, whichever is first) is one watched event on the right Artist > Album > Track item. The
   item is identified by **artist, album and track together**: the same song on two albums, or the same album and song names
   under two artists, are different items.
3. **One play, one event, whatever its route.** MusicBee already submits to Last.fm (and may to ListenBrainz); Chronicle
   imports from those, and from other scrobblers. A play that arrives by two routes must be recorded once, in either order.
4. **Never invent junk.** Nothing is sent when the player cannot say what is playing (streams, untagged files, skipped tracks).
5. **Never lose a play.** Chronicle down, restarting or unreachable: finished plays are queued and replayed.

Non-goals (v1): ratings and loved tracks sync, MusicBrainz ids (MusicBee exposes no MBID tag field in its API; a custom
tag mapping can come later), podcasts and audiobooks (Audiobookshelf has its own scrobbler), writing anything to MusicBee.

## 2. What MusicBee gives us (read from the compiled API, MusicBee 3.7, interface revision in `mb_SyncLinks.dll`)

* A plugin is a .NET Framework class library named `mb_*.dll`, loaded from `C:\Program Files (x86)\MusicBee\Plugins` or
  `%APPDATA%\MusicBee\Plugins` (the second needs no administrator rights; `mb_TagTools.dll` and `mb_SyncLinks.dll` already live
  there). MusicBee is 32-bit, .NET Framework 4.8.
* Entry points on class `MusicBeePlugin.Plugin`: `Initialise(IntPtr apiInterfacePtr)` returning `PluginInfo`,
  `Configure(IntPtr panelHandle)`, `SaveSettings()`, `Close(PluginCloseReason)`, `Uninstall()`,
  `ReceiveNotification(string sourceFileUrl, NotificationType type)`.
* `MusicBeeApiInterface` is a sequential struct of an `Int16 InterfaceVersion`, an `Int16 ApiRevision` and then delegate
  fields in a fixed order. Field order is the contract, so the struct is declared up to the last field used
  (`NowPlaying_GetFileTag`, index 43); fields not used are declared as `IntPtr`, which has the same size as a delegate.
  The order was read by reflection from the installed binary, not typed from memory.
* Used members: `Setting_GetPersistentStoragePath`, `Player_GetPosition` (ms), `Player_GetPlayState`
  (`Loading=1, Playing=3, Paused=6, Stopped=7`), `Player_GetScrobbleEnabled`, `NowPlaying_GetFileUrl`,
  `NowPlaying_GetDuration` (ms), `NowPlaying_GetFileTag` with `MetaDataType` `Artist=32, AlbumArtist=31, Album=30,
  TrackTitle=65`, `MB_Trace`.
* Notifications used: `TrackChanging=16` (sent while the old track is still current, so its position is still readable),
  `TrackChanged=1`, `PlayStateChanged=2`, `ShutdownStarted=17`, `PluginStartup=0` (`ReceiveNotificationFlags.PlayerEvents`).
* Threading: callbacks arrive on MusicBee's UI thread. The player is read **only** on that thread (a WinForms timer made in
  `Initialise`); network and disk work happen on one background worker.
* MusicBee must be restarted to load or replace the plugin.

## 3. Layout

```
Chronicle.Service.Scrobbler.MusicBee\            (own repo, own version, own GitHub releases; sibling of the other scrobblers)
  src\Chronicle.MusicBee.Core\                   net48 class library: everything testable, no MusicBee types
      Json.cs            JavaScriptSerializer wrapper (in the framework; no extra DLLs next to the plugin)
      ChronicleClient.cs HttpClient, X-API-Key, envelope parsing, pairing calls, Date-header clock check
      PlaybackTracker.cs the state machine: (observation, now) -> reports
      ReportQueue.cs     durable queue of finished plays
      Sender.cs          one worker thread: live reports + queue replay + backoff
      Settings.cs        JSON file in MusicBee's persistent storage; API key protected with DPAPI (current user)
  src\mb_ChronicleScrobbler\                     net48: the MusicBee shell
      Plugin.cs, MusicBeeApi.cs, PlayerPort.cs (reads MusicBee), ConfigPanel.cs (WinForms)
  tests\Chronicle.MusicBee.Tests\                net48 xunit: tracker replays, queue, client against a fake handler
```

The Core library references nothing from MusicBee. `IPlayer` (state, position, duration, tags, file url, scrobble-enabled)
and `IClock` are the seams; the shell implements `IPlayer` over the API struct, tests implement it with recordings.

## 4. What is reported, and when

### Identification (guide: "send nothing when you are not sure")

A track is reportable only if all hold: it is a file (not a stream: `Duration > 0`), duration at least 30 s, **Artist** (falling
back to AlbumArtist), **Album** and **TrackTitle** are all non-empty, and `Player_GetScrobbleEnabled` is true (the user's own
"scrobbling off" switch in MusicBee is honoured as private listening). **A track with no album tag is not reported**: without
all three names Chronicle could not tell which item it is, and it would have to guess an album. The artist sent is the **track**
artist tag, the same string MusicBee hands Last.fm and ListenBrainz, so every source names the same artist item. The three
names are sent exactly as tagged (trimmed only); Chronicle compares them case-insensitively and nothing looser (no year
prefix, bracket or punctuation folding).

### Pacing (guide: Pacing, adapted for short tracks)

* The player is read **every second** (UI-thread timer; two cheap calls). The tracker keeps the last position it saw.
* **First live report ("track started") after 3 seconds of actual playing** (accumulated play time, not position; setting 1 to
  120; it was 20 s in the first design and was lowered at the owner's request so the Now Playing card follows the music). A
  track skipped before that sends nothing, so skipping through an album creates no events and no stubs: this is the junk guard.
* Then a **live report every 30 s** while playing. Position jumps (seeks) get no special treatment: progress is not what this
  scrobbler is about.
* **"Track ended" (stop) report** instead of a last progress report: when a track that had been announced finishes, is skipped,
  is paused, or playback stops or MusicBee closes, the plugin calls `POST /api/v1/scrobble/stopped` with the device name only.
  Chronicle drops that device from Now Playing at once (section 15). Playing again sends a live report on the next tick.
* A new play of the same file (repeat-one, or the position falling back to under 10 % after having passed 50 %) is a new play.

### The two kinds of report

| Report | `timestamp` | `watchedPercent` | `progressPercent` | Purpose |
|---|---|---|---|---|
| **Live** (every 30 s) | none (Chronicle's clock) | `100` | position %, never above 99.9 | Now Playing card only, never marks watched |
| **Completion** (once per play) | the moment the play **started**, UTC, millisecond precision | the track's Last.fm mark (below) | the larger of the position % and that mark, so never below it | the history event |

Why: Chronicle counts every report at or above `watchedPercent` as a watched event, so reporting past the mark on every tick
would count one play several times. Live reports carry `watchedPercent: 100` and a progress below it, so they are never
watched; exactly one completion report per play marks it.

**Played means Last.fm's rule** (the owner's ruling, section 12), the rule MusicBee itself applies when it scrobbles to Last.fm
(Last.fm's published scrobbling rule: a track longer than 30 seconds, played for half its length or 4 minutes, whichever comes
first): the track is at least 30 s long, and the **time actually played** (accumulated while the state is Playing, so a seek
forward or a pause does not count) reaches `min(duration / 2, 240 s)`. The mark sent to Chronicle is
`watchedPercent = clamp(min(50, 240000 / durationMs * 100), 1, 100)`, a percentage because that is what the API takes.
The completion report is made the first second the accumulated play time reaches the mark. Its `progressPercent` is the larger of
the position % and the mark, so the server can never read it as below its own mark (a seek past the middle still reports a
position that is a real one; a play that crossed the mark by listening has a position at or above it). The end of the track
plays no part: the mark is reached before it, so no reading at the end is needed. A track skipped before its mark is not a
play, exactly as Last.fm treats it, so the two routes agree on which plays exist.

Progress is otherwise not stored or relied on: Chronicle keeps no resume position and no in-progress status for a track
(S3), and the plugin sends a position only so the Now Playing card can show a bar.

**The completion timestamp is the play's start.** That is what MusicBee gives Last.fm and ListenBrainz, from the same clock,
so the same play reaches Chronicle by every route with timestamps within seconds of each other (section 6 uses this).
The timestamp is the player's own UTC clock. The guide warns that device clocks can be wrong; here the other sources use
the same clock, so agreeing with them matters more. Chronicle's `Date` header is compared on every reply and a skew over
2 minutes is shown in the settings panel and logged once (duplicate detection cannot work past that).

The completion report is also retried with the **same** timestamp, so it is idempotent (guide: queued reports).

### Payload

```json
{ "title": "Track title", "mediaType": "track", "artistName": "Artist", "albumName": "Album",
  "progressPercent": 52.1, "watchedPercent": 50, "timestamp": "2026-12-18T20:31:07.412Z",
  "deviceName": "DESKTOP-ABC · MusicBee" }
```

`deviceName` follows the guide's `device · app` form; the machine name is the default and editable. No titles or secrets go to
the plugin's log (guide), only counts, statuses and error classes.

## 5. Connecting to Chronicle

* **Server address**: as typed, no port added (guide).
* **Pairing** (guide: Pairing): `POST /api/v1/auth/device` with the device name, show the `displayCode`, the
  `verificationUrl` (button "Open in browser") and the QR PNG from `/auth/device/{code}/qr`, poll `/poll` until approved,
  store the `apiKey` at once (DPAPI-protected), check with `GET /api/v1/users/me`. 429 honours `Retry-After`. The plugin
  never asks for a password.
* **Replies**: 401 stops everything, keeps the queue and says "this device is no longer registered" in the panel. 429 waits
  `Retry-After`. Other 4xx except 408: that report is dropped. 5xx or no answer: backoff 30 s doubling to 10 minutes, queue.
* **Queue**: completion reports only (a live report is worthless later), a JSON file beside the settings, written
  atomically, capped at 2000 (oldest dropped), replayed oldest first, one at a time, in the background.
* **Panel** (Configure): server address, device name, pair / disconnect, "Report to Chronicle" on/off, first-report delay, a
  status line (connected as, queued plays, last error class, clock skew), and Test.

## 6. Making it agree with every other source (server side, Chronicle repository)

Reading the existing code showed the generic scrobble path cannot do this as it stands:

| # | Finding | Change |
|---|---|---|
| S1 | `/scrobble` matches by title/year and **creates a level-0 stub**; a track at level 0 is forbidden ("Adding by hand" invariants) and imports file tracks under Artist > Album through `SyncOrchestrationService.MatchOrCreateMusicAsync` (private). | Accept `artistName` and `albumName` on `/scrobble`. For a media type whose import shape is `artist-album-track`, resolve through the **same** code: extract `MatchOrCreateMusicAsync` and its helpers into `Matching/MusicItemResolver` (reuse, one copy) and call it from both. A track is found only under **the same artist and the same album** (levels 0, 1, 2, each parent-scoped, names equal case-insensitively), so the same song on two albums, or the same album title under two artists, resolve to different items, as they already do for imports. A track already imported from Last.fm or ListenBrainz is found, not duplicated. A scrobble with an artist but **no album** is refused (422 `ALBUM_REQUIRED`) instead of using the import path's "find it under any of the artist's albums" shortcut, which is right for a source that does not know the album and wrong for a player that does. |
| S2 | Imports dedupe on the exact `(user, item, timestamp)`; two sources never agree to the second. | A **same-play guard** (`Matching/SamePlayGuard`): for artist-album-track types, an incoming watched event is the same play if the user has a watched event for **the same item** (so the same artist, album and track) within **±90 s** (`tuning.play.same_play_seconds`, 10 to 600). Used by `SyncOrchestrationService.UpsertWatchEventAsync` (imports) and by the completion report in `ScrobbleService` (any report that carries a timestamp). The existing event is kept; nothing is added. Order does not matter. Limited to music because a film or episode cannot be played twice within 90 s of its own start. It deliberately does **not** match "same artist and title, another album": that is a different track. |
| S3 | Every scrobble sets a **resume position** and a **Watching status** on the item; a song played to 70 %, or one skipped after 25 s, would be "resumable" and "in progress" forever. | For a type whose import shape is `artist-album-track`, a report **below its own watched mark** changes no library state at all (no row created, no status, no resume position, no progress). It is still stored as an event, which is what the Now Playing card reads. A report at or above the mark behaves as today (the track becomes Completed). |
| S4 | The Now Playing card shows the item's own poster and the minutes; a track has neither poster nor ancestors. | In `GetActiveSessionsAsync`, a level-2 item of a track-shaped type falls back to its album's poster, then the artist's; the session carries artist and album as `Ancestors` (the field exists on `ActiveSessionDto`). Minutes already work for tracks that have a runtime. |

Why ±90 s is safe for the same play: start-time stamping makes true duplicates differ by seconds (clock rounding; a source
that stamps submission rather than start differs by the submit delay, still well under 90 s). Two different plays of one track
cannot start less than a track length apart, and a track under 90 s played twice in a row is the accepted exception (one of
the two is merged).

**The honest limit of identification by names.** Chronicle's music hierarchy files an album under the **track's** artist (as the
Last.fm and ListenBrainz imports do), so a compilation whose tracks credit different artists becomes one album per artist, and
an album spelled differently by two sources (a "Deluxe Edition" suffix on one side) is two albums. MusicBee sends Last.fm and
ListenBrainz the same tag strings it sends here, so plays from MusicBee agree across routes; plays from some other player under
other spellings would not merge, by design: guessing is how different albums get fused.

## 7. Tests

* **Core, replayed**: synthetic recordings (JSON, no listening history) fed to the tracker: normal play, skip before 20 s,
  pause and resume, seek, repeat-one, track change mid-track, stream, scrobbling switched off, MusicBee closing mid-track,
  a position left over from the previous track, a "loading" state during a seek, a track with no album tag, a track that ends
  a 31-second track (mark at 15.5 s), a 10-minute track (mark at 4 minutes, not 5), a seek past the half that did not play it
  (does not complete), played-then-paused time adding up (completes). Asserts exactly which reports, in order,
  and that no live report can ever reach its own `watchedPercent`.
* **Core, parts**: queue (atomic write, cap, order, survives restart), sender backoff and status handling, client (envelope
  parsing, 401/429/5xx/timeouts, pairing) over a fake handler, JSON round trip, DPAPI round trip.
* **Server**: unit tests for `MusicItemResolver` (existing import behaviour unchanged; same song on two albums = two items;
  same album title under two artists = two albums; no album = refused), `SamePlayGuard` (both orders, 89 s vs 91 s, repeated
  short track, **same artist and title on another album is not a duplicate**), library state untouched by a below-mark track
  report and Completed by a mark-reaching one, active session roll-up; the integration test that posts a music scrobble then
  replays the same play from an import path.
* **Live**: install into `%APPDATA%\MusicBee\Plugins`, restart MusicBee with the owner, watch the card and the history, then
  run a ListenBrainz or Last.fm import of the same play and confirm one event.

## 8. Packaging and release

The new repository ships a zip containing `mb_ChronicleScrobbler.dll` and its README (no other DLL: JSON, HTTP and DPAPI are all
in the framework). Versioned from 1.0.0, tagged releases, as the other scrobblers. Chronicle itself gets one patch release for
S1 to S4.

## 9. Order of work

1. Server S1 to S4 with tests (Chronicle repository, own release).
2. Core library with tests.
3. MusicBee shell and panel.
4. Live check with the owner (needs a MusicBee restart), then release.

## 10. Risks

* The struct layout is exact; a wrong field order would crash MusicBee. Mitigated by reading it from the shipped binary, and
  by checking `InterfaceVersion`/`ApiRevision` on start and refusing to run on an older revision than the one read.
* Every exception in the shell is caught and logged; a failing plugin must never take MusicBee down.
* MusicBee callbacks on the UI thread must return quickly: no network or disk there.

## 11. Design review (done before any code)

Reviewed against the code and the guide. Findings and what changed:

1. **Resume position on tracks (bug in the first draft).** Live reports set `ResumePositionPercent` on every scrobble; a track
   would show as resumable. Added S3.
2. **Now Playing needs more than events.** The first draft assumed the card "just works". The card keeps a device while it has
   an event inside the window, but a track has no poster and no ancestors. Added S4, and live reports every 30 s (window 90 s).
3. **Play counted five times.** Reports past `watchedPercent` are each watched events; the first draft reported progress every
   30 s. Changed to the live/completion split with live reports kept below their own `watchedPercent`.
4. **Backdating vs Now Playing.** A completion stamped at the play's start is older than the 90 s window, so it can never
   look "live"; that is intended (live reports carry the card), and noted so nobody "fixes" it.
5. **Cross-source matching needs timestamps that agree.** The first draft sent the completion with Chronicle's clock; that
   would differ from Last.fm's by minutes. Changed to the play's start from the player's clock, plus S2's window. The
   tolerance is a tunable, not a constant.
6. ~~Different album, same song: S2 also matches same artist + title.~~ **Reversed by the owner's ruling (section 12):** the
   same song on another album is a different track. S2 matches the same item only.
7. **Stubs from skipping.** Chronicle creates what it cannot match. Added the 20 s accumulated-play gate.
8. **Private listening.** MusicBee has its own "scrobbling off"; honoured.
9. **Poison check.** `IsCrossShowPoisonedTimestampAsync` treats one timestamp shared by several items as bogus. Start times
   have millisecond precision and a player starts one track at a time, so they cannot collide; queued replays keep their own.
10. **Dependencies.** `System.Text.Json` on .NET Framework would need extra DLLs that MusicBee may not resolve from the plugin
    folder. Switched to the in-box `JavaScriptSerializer` and kept everything else in the framework.
11. **Install path.** `Program Files (x86)` needs elevation; `%APPDATA%\MusicBee\Plugins` does not and is already used.
12. **Unknown music type on the server** would throw 500 from the resolver. S1 returns a clean 422 `MUSIC_TYPE_NOT_FOUND`, which
    the client drops (4xx) instead of retrying forever.
13. **Not solved, stated:** a track shorter than 90 s played twice in a row records one play; a player clock off by more than
    2 minutes defeats cross-source merging (shown in the panel).

## 12. Owner's rulings (2026-12-18), and where each landed

1. **Played means 95 % of the track.** *Withdrawn by the owner later the same day, after checking how Last.fm decides:* the rule
   is now Last.fm's (half the track or 4 minutes, whichever is first, track over 30 s), so MusicBee's submissions to Last.fm
   and Chronicle's scrobbler agree on which plays exist. Section 4 describes the current rule; sections 13.4, 13.8 and 13.9
   were rewritten to match.
2. **Artist, album and track identify a track, all three.** Same artist and same song on different albums are different;
   different artists with the same album and song names are different. Sections 4 (all three names required, no album = no
   report), S1 (parent-scoped matching at all three levels, no "find it under any album" shortcut, 422 `ALBUM_REQUIRED`) and S2
   (same item only, never "same title"). Tests listed in section 7.
3. **No resume points, no progress tracking; only played or not.** S3: below the watched mark a track report changes no library
   state. Progress is sent only to draw the Now Playing bar.

## 13. Second design review (after the rulings)

Checked against the code, not from memory.

1. **Identification really is three-level in the existing resolver.** `FindMusicItemAsync` is called with the level, the
   parent id and the lower-cased name for artist, then album (under that artist), then track (under that album). Two artists with
   one album name get two albums; one artist's two albums with one song name get two tracks. Nothing to add but the tests.
2. **The no-album shortcut was the one place it was not true.** `FindTrackUnderArtistAsync` takes any of the artist's albums when a
   play has no album. Right for an import whose source has no album, wrong here. The scrobbler never sends an album-less track
   and the server refuses one (S1), so the shortcut cannot fire for this client.
3. **Playing a track from an unrecorded album** creates artist, album and track stubs (as imports do). Acceptable: that is the
   same lossless-ingestion behaviour, and the 20 s gate keeps skipped tracks out.
4. **No end-of-track reading is needed.** The mark (at most half the track, at most 4 minutes) is reached before the end, so a
   track that ends between two reads loses nothing. What is needed is that the play time is counted from the state, not the
   position (a seek or a pause must not add or remove time); the tracker accumulates one second per tick spent Playing and
   caps a single tick's contribution so a stalled UI thread cannot invent time. Tests cover both.
5. **Library junk from unplayed tracks (new).** Dropping only the resume position would still leave a library row marked
   Watching for a track played for 25 s. S3 therefore covers status and the row itself, not just the resume position.
6. **Live reports still help one derivation.** `WatchDeriver` re-arms a repeat watch from an in-between event at or below 25 %;
   live reports (always below their mark) supply it, so a track replayed within 30 minutes still counts as a second play.
7. **The poison check was verified.** It flags one timestamp shared by watched events of items with different roots. Start
   times have millisecond precision and a player starts one track at a time, so a clash cannot occur; an import at second
   resolution cannot hit one by chance in any realistic library.
8. **The mark is validated by the server.** `watchedPercent` allows 1 to 100; the Last.fm mark is at most 50 and at least 1 for any
   track under about 6.7 hours. The completion progress is never below the mark (test), so JSON rounding cannot put it under it.
9. **Settings that can break the contract are clamped**: the first live report delay 1 to 120 s; there is no setting for the
   played rule, which is Last.fm's by design, so a typed 0 cannot mark every report watched.
10. **Still not solved, stated in section 6 and 13.12:** compilations split by track artist; a source that spells an album
    differently is a different album; a track under 90 s played twice in a row merges; a player clock off by over 2 minutes
    defeats cross-source merging.
11. **No new service, no recurring job, no schema change.** Two small server code paths, one extracted helper, one tunable.
    Nothing is repaired in bulk and nothing runs on a schedule. A one-off repair is not needed: no track-level data exists from
    this client yet.
12. **Open question for the owner, not blocking the build:** whether Chronicle should ever merge albums by evidence (a MusicBrainz
    id from tags, Last.fm's album mapping). It is outside this scrobbler and would be a change to the matching rules for every
    music source.

## 14. Build notes (learned while making it work)

Facts found by running the plugin in MusicBee 3.7 (interface 43.58), recorded so the next plugin does not rediscover them.

1. **Read the host's table with `Marshal.PtrToStructure` into a mirrored struct, never `GetDelegateForFunctionPointer`.** MusicBee's
   entries are its own managed delegates; `GetDelegateForFunctionPointer` hands back MusicBee's original delegate, which cannot be cast
   to the plugin's type (`InvalidCastException` at start). The struct has typed delegate fields for the calls used and `IntPtr` for the
   rest, in the shipped order. Declare the delegates without marshalling attributes, exactly as MusicBee's own template does.
2. **`Initialise` runs on a thread with no message loop**, so a WinForms `Timer` created there never fires (the only readings seen were
   the ones driven by `ReceiveNotification`). The plugin uses a `System.Threading.Timer` and hands each reading to
   `Application.OpenForms[0].BeginInvoke`, one at a time (an overlapping tick is skipped, never queued).
3. **A new plugin is not enabled by copying the DLL.** MusicBee lists enabled plugins in `MusicBee3Settings.ini` (`<SystemPlugin>`
   entries); the user ticks it in Preferences → Plugins. MusicBee rewrites the ini on exit, so any edit is made while it is closed.
4. **Log from the first line of `Initialise`** (to the temp folder until MusicBee's storage path is known): a failure before the log
   exists is otherwise invisible. The log holds states and counts only, never titles, names or keys.
5. **Pairing order.** The panel must copy the typed address into the settings *before* handing over the new key, because storing the key
   starts the sender and the sender needs the address.
6. The address is used as typed, `http://` added when no scheme is given; a host that answers only on http (`chronicle.internal`) fails
   if the user types `https://`.

## 15. Changes after the first live run

1. **Track started and track ended notifications (owner's request).** The card should follow the music, not lag a 90 s window.
   *Started* is the first live report after 3 s of real play. *Ended* is a new server call, `POST /api/v1/scrobble/stopped`
   `{deviceName}`, sent when an announced track finishes, is skipped, is paused, or playback stops. It is kept in memory only
   (`PlaybackStops`): `GetActiveSessionsAsync` hides a device whose stop is not older than its newest event, and any later report
   brings it back. No schema, no job. Optional for other scrobblers; documented in the plugin development guide.
2. A skip before 3 s sends nothing at all (nothing was announced, so nothing needs ending).
3. **Links on the Now Playing card.** Artist, album and track each link to their own page (the card's ancestors plus the item);
   the title link is stretched over the card so a click elsewhere still opens the item. Links cannot nest, so the card is a
   `div`. The same component serves every scrobbler, so Kodi and Netflix get the same links (show and season there).
4. The saved delay in an existing settings file is not re-defaulted: an install made before this change keeps its 20 s until
   the setting is changed.
5. **Live result.** Verified in MusicBee 3.7 against a running Chronicle: live reports every 30 s, a completed play recorded as one
   watched event stamped with its start, the track filed under its existing artist and album, track end followed by the next
   track's start within 3 s. A track resumed near its end by MusicBee never reaches the mark, by design (time played counts, not position).
6. **Other scrobblers.** Kodi (v2.6.7) now sends the stopped call on pause, stop, end and error, and a forced update on resume.
   The Netflix Android TV scrobbler has not been changed: it needs a JDK and the Android SDK to build, neither present on the
   development PC. Until then its card fades after the activity window as before.
7. **An artist's summary comes from the priority list, not from what exists.** The `music` overview order starts with MusicBrainz, whose
   artist "overview" is a one-line descriptor ("Group · US · Active from 2010"); it wins over the Wikipedia, TheAudioDB or Discogs
   biographies that are stored. A different order is a configuration choice (Settings → Metadata assignment), not a defect.
