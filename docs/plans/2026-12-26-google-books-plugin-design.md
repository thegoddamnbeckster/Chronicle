# Google Books plugin (`Chronicle.Plugin.GoogleBooks`): design

2026-12-26. Governed by `docs/PLUGIN_DEVELOPMENT_GUIDE.md` and `docs/PLUGIN_NEW_TYPE_CHECKLIST.md` (run record in section 8).

## 1. Purpose

A third source for books and audiobooks beside Hardcover and Open Library. A sample of 100 books and 100 audiobooks that lack a
summary or cover (title and author match) filled 53% / 40% of missing summaries and 56% / 40% of missing covers.

## 2. Terms (read 2026-12-26) and the conflict the owner accepted

The Books API terms bind the Google APIs Terms of Service. Section 5(e) forbids building databases or permanent copies of API
content and keeping cached copies longer than the cache header permits. The API's JSON answers carry **no** cache header; cover
images say `private, max-age=86400`. Chronicle stores what it fetches, so this plugin does not meet that clause; Google may revoke
the key. The owner was told on 2026-12-26 before any code and the build went ahead. Branding asks for "Powered by Google" and a
link to each book's Google page: the link is `sourceUrls`; the attribution is the score source's `attribution` and the README.
Branding also asks that Google results not be altered or mixed with other sources; Chronicle merges sources by design.

## 3. Measured (real calls, fixtures in the plugin's tests)

* Search `volumes?q=intitle:".." inauthor:".."`. Asking for 40 returned at most 20. `totalItems` is unreliable.
* A search result lacks `publisher` and full categories; `volumes/{id}` has them and, for many books, images up to 1840 x 2757
  (`small`, `medium`, `large`, `extraLarge`). Some editions have thumbnails only.
* No such volume answers **503 `backendFailed`**, not 404. A bad key answers 400 `API_KEY_INVALID`.
* `seriesInfo` is rare and carries no series name. No author records exist.
* The free quota is per day (1,000 requests by default), reset at midnight Pacific time.

## 4. Behaviour

* Types `books` and `audiobooks`, declared as Open Library declares them. Level 0 (author) is declared empty: no rows, no requests.
  Level 1 is looked up only as a standalone book (no children). Priority 30 (after Hardcover 10, Open Library 20).
* External id `googlebooks:<volumeId>`; also accepted bare, as a books.google URL, or `isbn:` / a bare ISBN.
* Automatic matching needs an equal title (whole or main title) **and** the author. Anything looser stays under the gate of 50.
  Different volume numbers or conflicting subtitles in a series stay under the gate. Interactive search lists the rest.
* Among matching editions the one in the preferred language with the most data (summary, cover, ratings, ISBN, pages) wins.
  Its full record is fetched; every matching edition's search record is kept in `extendedData.editions`, and the winner's record
  is kept whole in `extendedData.raw`.
* Search pages are read until a page holds no matching edition.
* Errors: bad or missing key `PluginAuthException` with a 15 minute latch keyed by the key; daily quota a 429 pause carrying
  `RetryAfter` to midnight Pacific and no further requests until then; per-second limit, 5xx, timeout, HTML answer a pause; a
  volume that fails three times while other requests succeed `InvalidDataException` so it ends Exhausted.
* Settings: API key (password, required), preferred language.

## 5. Gaps (stated, not closed)

* Editions other than the winner keep only what the search returned (a full fetch of each would multiply quota use).
* Authors, publishers: Google gives names only. Series: no name. No narrator or runtime.
* At 1,000 requests a day, about 8,000 books and audiobooks take about two weeks.

## 6. Host contract

Built against the host of 2026-12-26 (`main`). No new contract member is used. `min_chronicle_version` 0.7.0.

## 7. Reuse

Title and name comparison (`TextRules`, the scoring in `Matchers`) and the cache are taken from the Open Library plugin and
narrowed to exact matching; the project layout, CI and tests follow it.

## 8. Run record

Statuses: D designed, B built (test or code), V verified in the running app, O owner action, N/A (reason). Updated 2026-12-26 after the build; see section 9.

| ID | Status | Where / evidence |
|---|---|---|
| S1 | B | section 3; fixtures |
| S2 | N/A | official documented API |
| S3 | B | section 3 |
| S4 | B | section 4, raw kept |
| S5 | D | section 2, told to owner |
| D1 D2 D3 | B | sections 4 |
| D4 | B | provider only; deletes nothing |
| D5 | N/A | no account |
| D6 D7 | B | section 4 paging; section 3 |
| D8 D9 | B | section 4 errors; ids are not used as references |
| D10 | B | section 5 gaps |
| I1 I2 I3 I4 I5 I6 | B | section 4 |
| I7 | N/A | host's existing unlink |
| M1 M2 M5 | B | image addresses come from the record, https |
| M3 | B | `cover` |
| M4 | N/A | no logos |
| C1 C2 C3 | B | section 4 settings |
| C4 C7 | B | section 4 errors |
| C5 | B | 403 per-item refusal vs key reasons |
| C6 | N/A | no tokens |
| H1-H6 | N/A | no import half |
| H7 | B | one shared quota hold and pace |
| E1-E7 E9 | B | section 4 errors |
| E8 | N/A | no field selection is sent |
| E10 | D | sample in section 1 |
| E11 | O | not done: an independent review needs the owner's say-so |
| E12 | D | `plugins.json` entry |
| E13 | B | `RetryAfter` set |
| T1 | B | copied from Open Library |
| T2 T3 | D | restart at deploy; priority 30, no collections |
| T4 | B | level 0 empty, series never looked up |
| P1-P3 P5-P8 P11 P12 P14 P15 | D | generic host pages; to be looked at after deploy |
| P3b | N/A | no collection data |
| P4 P10 | D | existing types |
| P9 P13 | N/A | no new type or ownership |
| SA | B | no dependency on another plugin |
| K1-K14 | B | as Open Library; doc page and catalogue line |
| Q1-Q3 Q6 Q7 Q9 | B | section 4 |
| Q4 Q5 | B | year and isbn carried |
| Q8 Q10 Q12 Q13 | D | to be run live |
| Q11 | N/A | not a game |
| B1 B2 B4 B5 B6 | B | manifest |
| B3 | N/A | host gap, not the plugin's |
| X1-X8 X10 | B | settings and tests |
| X9 | N/A | no behaviour switches |
| PK | D | release per checklist section 10 |
| VP | O | needs a signed-in browser |

## 9. Results, 2026-12-26

* 50 tests pass. The host loads the plugin alone on an empty database ("Plugin loaded: Google Books v1.0.0").
* Live, 30 books and 30 audiobooks that lacked a summary or cover: matched 17 and 17 before the matching was tightened, fewer
  after. The run found wrong matches (a four-novel collection taken as one novel; "Vol. 2" taken as an unrelated title;
  "Saga, Vol. 3" taken as chapter nine); each has a test that failed before the fix. Collections sharing a name
  ("Sherlock Holmes, Vol. 2") stay ambiguous.
* The first build paced at 4 requests a second and was rate limited by Google; it is now 1 a second.
* Typed searches: Dune, dune messiah, Leviathan Wakes, the hobbit, Atomic Habits, Oathbringer, Mistborn, Project Hail Mary,
  A Game of Thrones, goblet of fire, Red Rising and an ISBN each returned the book first, except "A Game of Thrones" (graphic
  novels came first; fixed, tested, not rerun live) and "goblet of fire" (a partial title, listed low). 0.7 to 1.2 s.
* The Google Books page for Dune showed no rating or stars, so the score is drawn plain.
* Not verified: any screen in the running app (P rows, VP).

## 10. 1.0.1, 2026-12-29

* A series was searched as a book: the host sends a series' child names, not a child count. "Laundry Files" matched a
  role-playing book. Series with books under them are now skipped; matches already made stay until Fix Match.
* "Bellwether: (1996) - Bellwether" found the book and scored it 40, the label and year read as a subtitle. The title
  is now taken from after the year. Both have tests that failed first. Not rerun live (the day's quota was used).
