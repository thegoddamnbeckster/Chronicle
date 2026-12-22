# Chronicle API Specification

**Version:** 1.0  
**Last Updated:** 2026-01-12  
**Author:** Chronicle Contributors with Anthropic Claude

---

## Overview

Chronicle provides a comprehensive REST API for programmatic access to all features. The API is used by:
- Web frontend
- Mobile apps
- Scrobbler clients (Kodi, Plex, etc.)
- Third-party integrations
- Automation scripts

**Base URL:** `http://localhost:8080/api/v1`

**API Documentation:** Available at `/swagger` when running Chronicle

---

## Authentication

### Session Key Authentication (Web UI)

A login returns a **session key** that Chronicle generates and keeps track of. The key is opaque
(`chr_sess_...`), carries no data, and is checked against the server's in-memory session store on
every request. See `docs/plans/2026-10-07-session-keys-design.md`.

**Login:**
```http
POST /api/v1/auth/login
Content-Type: application/json

{
  "username": "jsmith",
  "password": "secure_password"
}
```

**Response** (the key is in `token` for compatibility with existing clients):
```json
{
  "success": true,
  "data": {
    "token": "chr_sess_Zk3...",
    "user": { "id": 5, "username": "jsmith", "email": "jsmith@example.com", "isAdmin": true }
  }
}
```

**Using the key:**
```http
GET /api/v1/users/me
Authorization: Bearer chr_sess_Zk3...
```

**Rules**
- One key per login. Several logins (browsers/devices) are several independent sessions.
- **Restarting the API ends every session.** The store is memory-only; everyone signs in again.
- A session also ends on logout, when the user's password is changed or reset, when the account
  is deactivated or deleted, after an idle period (`auth.session_idle_hours`, default 24) and
  after a maximum lifetime (`auth.session_max_days`, default 30).
- The user's role and active state are read on every request, so a demotion or deactivation
  applies to the very next call.
- Polling calls send `X-Chronicle-Background: 1`; they are authenticated but do not count as
  activity, so an abandoned tab cannot keep its session alive.
- Every sign-in attempt and every rejected key is written to the log with the caller's address.

**Session endpoints** (browser session required; an API key is refused)

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/v1/auth/logout` | End the calling session |
| POST | `/api/v1/auth/logout-all` | End all of the caller's sessions |
| GET | `/api/v1/auth/sessions` | List the caller's sessions (`isCurrent` marks this one) |
| DELETE | `/api/v1/auth/sessions/{id}` | End one of the caller's sessions (404 for anyone else's) |
| GET | `/api/v1/users/{id}/sessions` | Admin: list a user's sessions |
| DELETE | `/api/v1/users/{id}/sessions` | Admin: end all of a user's sessions |

**Forgotten passwords**

| Method | Path | Notes |
|---|---|---|
| POST | `/api/v1/auth/forgot-password` | `{ identifier }` (username or email). Always `200`; `emailEnabled` says whether this server can send mail. `429` when limits are hit. |
| POST | `/api/v1/auth/reset-password` | `{ token, newPassword }` (8+ characters). `400 INVALID_RESET_CODE` for an unknown, expired or used code. Ends all of the account's sessions. |
| POST | `/api/v1/users/{id}/reset-token` | Administrator, browser session only. Returns `{ token, expiresAt, resetUrl, username }` once. |
| GET/PUT | `/api/v1/settings/email` | Administrator, browser session only. The password is write-only (`hasPassword` is returned instead). |
| POST | `/api/v1/settings/email/test` | `{ to }`. `502 EMAIL_FAILED` carries a plain-language reason. |

**Errors you may see on sign-in:** `429 TOO_MANY_ATTEMPTS` (with `Retry-After`) after repeated
failures, or too many registrations from one address. See `docs/SECURITY.md` for the limits.

### API Key Authentication (Scrobblers/Scripts)

Keys have a `scope` (`full`, `device`, `bridge`); see `docs/SECURITY.md`. Key management
(`/api/v1/tokens*`) and device-pairing approval need a browser login, not a key.

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/tokens` | List your keys (each with its `scope`) |
| POST | `/api/v1/tokens` | Create a key: `{ name, expiresAt?, scope? }` (scope defaults to `full`) |
| GET | `/api/v1/tokens/scopes` | The scopes available, with descriptions |
| PUT | `/api/v1/tokens/{id}/scope` | Change a key's scope |
| DELETE | `/api/v1/tokens/{id}` | Revoke a key |


**Create API Key:**
```http
POST /api/v1/auth/api-keys
Authorization: Bearer {session_key}
Content-Type: application/json

{
  "name": "Kodi Living Room",
  "permissions": ["scrobble", "read"],
  "expires_at": null
}
```

**Response:**
```json
{
  "id": 42,
  "token": "chr_live_a1b2c3d4e5f6g7h8i9j0",
  "name": "Kodi Living Room",
  "permissions": ["scrobble", "read"],
  "created_at": "2026-01-12T15:30:00Z",
  "expires_at": null
}
```

**Using API Key:**
```http
POST /api/v1/scrobble
X-API-Key: chr_live_a1b2c3d4e5f6g7h8i9j0
Content-Type: application/json

{...}
```

---

## Response Format

### Success Response

```json
{
  "success": true,
  "data": {
    "id": 123,
    "title": "Blade Runner"
  }
}
```

### Error Response

```json
{
  "success": false,
  "error": {
    "code": "MEDIA_NOT_FOUND",
    "message": "Media item with ID 999 not found",
    "details": {
      "media_id": 999
    }
  }
}
```

### Pagination

```json
{
  "success": true,
  "data": [...],
  "pagination": {
    "page": 2,
    "per_page": 50,
    "total_items": 247,
    "total_pages": 5,
    "has_next": true,
    "has_prev": true
  }
}
```

---

## Error Codes

| Code | HTTP Status | Description |
|------|-------------|-------------|
| `UNAUTHORIZED` | 401 | Missing or invalid authentication |
| `FORBIDDEN` | 403 | Insufficient permissions |
| `NOT_FOUND` | 404 | Resource not found |
| `VALIDATION_ERROR` | 400 | Invalid input data |
| `RATE_LIMITED` | 429 | Too many requests |
| `SERVER_ERROR` | 500 | Internal server error |
| `MEDIA_NOT_FOUND` | 404 | Media item not found |
| `USER_NOT_FOUND` | 404 | User not found |
| `DUPLICATE_ENTRY` | 409 | Resource already exists |
| `PLUGIN_ERROR` | 500 | Plugin operation failed |

---

## Core Endpoints

### Health Check

```http
GET /api/health
```

**Response:**
```json
{
  "status": "healthy",
  "version": "1.2.0",
  "uptime_seconds": 86400,
  "database": "connected",
  "plugins": {
    "loaded": 5,
    "failed": 0
  }
}
```

---

## Authentication Endpoints

### Register User

```http
POST /api/v1/auth/register
Content-Type: application/json

{
  "username": "newuser",
  "email": "user@example.com",
  "password": "secure_password"
}
```

**Response:** Same as login

### Login

See [Authentication](#authentication) section above.

### Logout

```http
POST /api/v1/auth/logout
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "message": "Logged out successfully"
}
```

### Get Current User

```http
GET /api/v1/users/me
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "id": 5,
    "username": "jsmith",
    "email": "jsmith@example.com",
    "role": "admin",
    "created_at": "2025-01-01T00:00:00Z",
    "settings": {
      "timezone": "America/Edmonton",
      "theme": "dark"
    }
  }
}
```

---

## User Management Endpoints

Two parallel surfaces over the same operations: `/users/me/*` acts on the caller, and
`/users/{id}/*` acts on anyone but requires the `Admin` role. Both return the same
`UserAccountDto` shape.

### The account shape

```json
{
  "id": 5,
  "username": "jsmith",
  "email": "jsmith@example.com",
  "firstName": "Jane",
  "lastName": "Smith",
  "handle": "@jsmith",
  "displayName": null,
  "resolvedDisplayName": "@jsmith",
  "isAdmin": true,
  "isActive": true,
  "createdAt": "2026-04-24T00:00:00Z",
  "lastLoginAt": "2026-08-07T12:00:00Z",
  "contacts": [
    { "id": 1, "kind": "email", "label": "work", "value": "jsmith@work.example",
      "isPrimary": true, "createdAt": "2026-08-07T00:00:00Z" }
  ]
}
```

`resolvedDisplayName` is computed server-side: explicit `displayName` wins, then `handle`,
then `firstName lastName`, then `username`.

`contacts[].kind` is a free-form lowercase string — `email`, `phone`, `mastodon`, `discord`,
or anything else. New contact methods need no migration and no code change. A user may hold
any number of each kind; at most one per kind can be `isPrimary`.

### Self-service

| Method | Path | Notes |
|---|---|---|
| `GET` | `/api/v1/users/me` | Slim session shape (unchanged) |
| `GET` | `/api/v1/users/me/profile` | Full account incl. contacts |
| `PUT` | `/api/v1/users/me/profile` | Full replacement — an omitted field clears it |
| `PUT` | `/api/v1/users/me/password` | Requires `currentPassword` |
| `GET`/`POST` | `/api/v1/users/me/contacts` | |
| `PUT`/`DELETE` | `/api/v1/users/me/contacts/{contactId}` | Scoped to the caller — another user's id returns 404 |

### Administration (`Admin` role required)

| Method | Path | Notes |
|---|---|---|
| `GET` | `/api/v1/users` | All accounts, each with contacts |
| `GET` | `/api/v1/users/{id}` | |
| `POST` | `/api/v1/users` | Never auto-promotes; `isAdmin` must be explicit |
| `PUT` | `/api/v1/users/{id}/profile` | |
| `PUT` | `/api/v1/users/{id}/password` | No current password; 400 on self (use the self route) |
| `PUT` | `/api/v1/users/{id}/admin` | `{ "isAdmin": true }` |
| `PUT` | `/api/v1/users/{id}/active` | Reversible suspension; 400 on self-deactivate |
| `DELETE` | `/api/v1/users/{id}` | Irreversible; 400 on self |
| `GET`/`POST` | `/api/v1/users/{id}/contacts` | |
| `PUT`/`DELETE` | `/api/v1/users/{id}/contacts/{contactId}` | |

### Guarantees

- **Last-admin lockout is impossible.** Demote, deactivate, and delete each refuse when the
  target is the only *active* admin, returning `409 LAST_ADMIN`. A deactivated admin does not
  count as a backup, since it cannot log in.
- **Self-destruction is blocked.** An admin cannot delete or deactivate their own account
  (`400 CANNOT_DELETE_SELF` / `CANNOT_DEACTIVATE_SELF`), nor reset their own password without
  the current one (`400 USE_SELF_ENDPOINT`).
- **Deactivating or deleting ends the user's sessions immediately and for good.** Their session
  keys are revoked, and the `X-API-Key` handler refuses keys belonging to a deactivated account.
  Reactivating restores the account, not the old sessions: the user signs in again.
- **Role changes take effect on the next request** — sessions read the role live; no re-login.
- **A changed or reset password ends the user's other sessions** (a self-service change keeps the
  session that made it).
- **Deleting a user never touches shared media.** `media_items` has no owner column. The
  account's own rows (library, interaction events, API tokens, lists, contacts) go with it;
  `media_item_merges.merged_by_user_id` is nulled rather than left dangling. Prefer
  deactivation when the history matters — it is fully reversible.

---

## Scrobbling Endpoints

### Scrobble Media

```http
POST /api/v1/scrobble
Authorization: Bearer {token}
Content-Type: application/json

{
  "media_type": "tv",
  "media_id": 12345,
  "progress_percent": 85.5,
  "timestamp": "2026-01-12T20:30:00Z",
  "device_name": "Kodi Living Room",
  "session_id": "session_abc123"
}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "scrobble_id": 98765,
    "marked_watched": false,
    "progress_saved": true
  }
}
```

### Get Scrobble History

```http
GET /api/v1/scrobble/history?page=1&per_page=50
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": [
    {
      "id": 98765,
      "media_type": "tv",
      "media_id": 12345,
      "media_title": "Breaking Bad - S01E01",
      "progress_percent": 100,
      "timestamp": "2026-01-12T20:30:00Z",
      "device_name": "Kodi Living Room"
    }
  ],
  "pagination": {...}
}
```

### Unidentified Playback

A scrobbler reporting that something has been playing and it cannot tell what. Nothing is added to the library;
the administrators and the key's owner are notified once per device until the notification is read.

```http
POST /api/v1/scrobble/unidentified
X-API-Key: chr_live_...

{ "deviceName": "Living room TV", "playingSeconds": 300,
  "heard": [ { "kind": "PLAYING", "secondsAgo": 300 } ] }
```

Returns `{ "notified": true }`. See "Scrobblers" in `PLUGIN_DEVELOPMENT_GUIDE.md`.

### Currently Watching

```http
GET /api/v1/scrobble/currently-watching
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": [
    {
      "user_id": 5,
      "username": "jsmith",
      "media_type": "movie",
      "media_id": 78,
      "media_title": "Blade Runner",
      "progress_percent": 32.5,
      "started_at": "2026-01-12T20:00:00Z",
      "estimated_finish": "2026-01-12T21:47:00Z"
    }
  ]
}
```

---

## Media Endpoints

### Search Media

```http
GET /api/v1/media/search?query=blade+runner&type=movie
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": [
    {
      "id": 78,
      "title": "Blade Runner",
      "year": 1982,
      "media_type": "movie",
      "poster_url": "https://image.tmdb.org/t/p/w500/...",
      "description": "A blade runner must pursue...",
      "rating": 8.1
    }
  ]
}
```

### Get Media Details

```http
GET /api/v1/media/78
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "id": 78,
    "media_type": "movie",
    "title": "Blade Runner",
    "year": 1982,
    "runtime": 117,
    "description": "A blade runner must pursue...",
    "poster_url": "https://...",
    "backdrop_url": "https://...",
    "genres": ["Sci-Fi", "Thriller"],
    "directors": ["Ridley Scott"],
    "cast": [
      {"name": "Harrison Ford", "character": "Rick Deckard"}
    ],
    "ratings": {
      "imdb": 8.1,
      "tmdb": 7.9
    },
    "external_ids": {
      "imdb": "tt0083658",
      "tmdb": 78
    },
    "versions": [
      {
        "id": 78,
        "name": "Theatrical Cut",
        "year": 1982,
        "runtime": 117
      },
      {
        "id": 79,
        "name": "Final Cut",
        "year": 2007,
        "runtime": 117
      }
    ]
  }
}
```

### Add Media to Library

```http
POST /api/v1/library
Authorization: Bearer {token}
Content-Type: application/json

{
  "media_id": 78,
  "status": "plan_to_watch",
  "private": false
}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "library_id": 456,
    "media_id": 78,
    "status": "plan_to_watch",
    "added_at": "2026-01-12T15:30:00Z"
  }
}
```

### Update Media Status

```http
PATCH /api/v1/library/456
Authorization: Bearer {token}
Content-Type: application/json

{
  "status": "watching",
  "rating": 9,
  "notes": "Amazing cinematography"
}
```

### Remove from Library

```http
DELETE /api/v1/library/456
Authorization: Bearer {token}
```

### Mark watched / unwatched

```http
POST /api/v1/library/by-media/123/watch-state
Authorization: Bearer {token}
Content-Type: application/json

{ "watched": true }
```

Applies to the item and everything under it, for the signed-in user only. Returns `{ "changed": n }`. Watch history and play
counts are left alone. `404 MEDIA_NOT_FOUND` for an unknown item, `400 NOT_TRACKABLE` for a type that is not tracked.

`GET` on the same address returns `{ "allWatched": bool, "allUnwatched": bool }`, judged by the items with nothing beneath them (the
item itself if it has none). The detail page greys out the matching button.

- `watched: true` sets `Completed` and clears resume progress; an item already finished keeps its watched date.
- `watched: false` sets `Unwatched` and stamps `UnwatchedAt`, so older watch claims (Kodi, Trakt, SIMKL) are ignored and Kodi
  clears its own mark on its next sync. A reset (`reset-watch-progress`) also restarts the play count.

---

## Artwork Override Endpoints

Pins a specific image into one of the 8 canonical artwork slots for an item. A pin beats the
normal plugin-priority resolution and survives every later refresh/merge/sync until cleared.

Valid slot names: `poster_url`, `backdrop_url`, `logo_url`, `banner_url`, `thumb_url`,
`clearart_url`, `disc_url`, `character_art_url`.

An image is not restricted to the slot its source plugin called it — any image can be pinned
to any slot, and the same image may hold several slots at once.

### Pin an image to a slot

```http
PUT /api/v1/media/450844/overrides/poster_url
Authorization: Bearer {token}
Content-Type: application/json

{
  "url": "https://assets.fanart.tv/fanart/example.jpg",
  "sourcePluginId": "chronicle.plugin.fanarttv",
  "sourceType": "poster"
}
```

Returns the full updated `MediaItemDto`, so clients can swap it straight into cache without
a refetch. Responds 400 for an unknown slot name.

### Clear one slot (revert to the automatic default)

```http
DELETE /api/v1/media/450844/overrides/poster_url
Authorization: Bearer {token}
```

### Clear every slot on one item

```http
DELETE /api/v1/media/450844/overrides
Authorization: Bearer {token}
```

### Clear an item and everything under it (collection / show / artist)

```http
POST /api/v1/media/421316/overrides/reset-subtree
Authorization: Bearer {token}          # Admin only
```

Background job — returns `202 Accepted`, or `409` if a reset is already running. Poll
reset-progress below.

### Related files and scan hints

* `GET /api/v1/media/{id}/related-files` -> `[{ id, path, kind, sizeBytes, discoveredAt, missingSince }]`. `kind` is
  `subtitle | artwork | theme | extra | booklet | other`. Recorded by scans that had related-file bundling on.
* `POST /api/v1/scan/preview-grouped` groups now carry `relatedFiles[]` and, when the files look like another media type,
  `suggestedMediaTypeId`, `suggestedMediaTypeName`, `suggestedMediaTypeReason`.
* `POST /api/v1/scan/import-groups` accepts `bundleRelatedFiles` (default `false`) and a `relatedFiles[]` per group.
* `/api/v1/media-types` (admin) returns and accepts `scanHints` (JSON string; omitted on update = unchanged, empty =
  cleared; invalid -> `400 INVALID_SCAN_HINTS`). See `docs/SCANNING.md`.

### Clear every override for one media type

```http
POST /api/v1/media/overrides/reset-media-type/2
Authorization: Bearer {token}          # Admin only
```

### Clear every override library-wide

```http
POST /api/v1/media/overrides/reset-all
Authorization: Bearer {token}          # Admin only
Content-Type: application/json

{ "confirmationToken": "RESET" }
```

### Poll bulk reset progress

```http
GET /api/v1/media/overrides/reset-progress
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "isRunning": false,
    "isComplete": true,
    "scope": "\"James Bond Collection\" and everything under it",
    "processed": 28,
    "cleared": 3,
    "error": null
  }
}
```

---

## User Library Endpoints

### Get User Library

```http
GET /api/v1/users/5/library?status=watching&page=1
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": [
    {
      "library_id": 456,
      "media": {
        "id": 78,
        "title": "Blade Runner",
        "poster_url": "https://..."
      },
      "status": "watching",
      "rating": 9,
      "progress": {
        "current": 1,
        "total": 1
      },
      "added_at": "2026-01-12T15:30:00Z",
      "updated_at": "2026-01-12T20:30:00Z"
    }
  ],
  "pagination": {...}
}
```

### Get Watch History

```http
GET /api/v1/users/5/history?page=1&per_page=50
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": [
    {
      "id": 98765,
      "media": {
        "id": 12345,
        "title": "Breaking Bad - S01E01",
        "poster_url": "https://..."
      },
      "watched_at": "2026-01-12T20:30:00Z",
      "progress_percent": 100,
      "device_name": "Kodi Living Room"
    }
  ],
  "pagination": {...}
}
```

---

## Statistics Endpoints

### Get User Statistics

```http
GET /api/v1/users/5/stats
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "total_watch_time_minutes": 125460,
    "total_episodes_watched": 1247,
    "total_movies_watched": 342,
    "total_books_read": 87,
    "average_rating": 7.8,
    "most_watched_genre": "Sci-Fi",
    "completion_rate": 0.82,
    "this_week": {
      "episodes": 15,
      "movies": 2,
      "watch_time_minutes": 1320
    },
    "this_month": {
      "episodes": 67,
      "movies": 8,
      "watch_time_minutes": 5640
    }
  }
}
```

### Get Watch Time Over Time

```http
GET /api/v1/users/5/stats/timeline?period=week&weeks=12
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "period": "week",
    "timeline": [
      {
        "week": "2026-W01",
        "minutes": 1320,
        "episodes": 15,
        "movies": 2
      },
      {
        "week": "2026-W02",
        "minutes": 960,
        "episodes": 10,
        "movies": 1
      }
    ]
  }
}
```

---

## Session Endpoints

### List Watch Sessions

```http
GET /api/v1/media/12345/sessions
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": [
    {
      "session_id": 1,
      "session_name": "First Watch",
      "status": "completed",
      "started_at": "2023-01-15T00:00:00Z",
      "completed_at": "2023-05-12T00:00:00Z",
      "episodes_watched": 79,
      "total_episodes": 79
    },
    {
      "session_id": 2,
      "session_name": "Rewatch",
      "status": "in_progress",
      "started_at": "2025-11-20T00:00:00Z",
      "completed_at": null,
      "episodes_watched": 15,
      "total_episodes": 79
    }
  ]
}
```

### Create Watch Session

```http
POST /api/v1/media/12345/sessions
Authorization: Bearer {token}
Content-Type: application/json

{
  "session_name": "Summer 2026 Rewatch"
}
```

### Mark Episode in Session

```http
POST /api/v1/sessions/2/episodes/12346
Authorization: Bearer {token}
Content-Type: application/json

{
  "watched": true,
  "watched_at": "2026-01-12T20:30:00Z"
}
```

---

## Version Endpoints

### List Media Versions

```http
GET /api/v1/media-groups/blade-runner/versions
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "group_id": "blade-runner",
    "group_name": "Blade Runner",
    "versions": [
      {
        "version_id": 78,
        "version_name": "Theatrical Cut",
        "year": 1982,
        "runtime": 117,
        "watch_count": 2,
        "is_preferred": false
      },
      {
        "version_id": 79,
        "version_name": "Final Cut",
        "year": 2007,
        "runtime": 117,
        "watch_count": 5,
        "is_preferred": true
      }
    ]
  }
}
```

### Set Preferred Version

```http
PATCH /api/v1/media/79/preferred
Authorization: Bearer {token}
Content-Type: application/json

{
  "preferred": true
}
```

---

## Group Endpoints

### Create Group

```http
POST /api/v1/groups
Authorization: Bearer {token}
Content-Type: application/json

{
  "name": "Family",
  "type": "family",
  "description": "Our family viewing"
}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "group_id": 10,
    "name": "Family",
    "type": "family",
    "created_at": "2026-01-12T15:30:00Z",
    "owner_id": 5
  }
}
```

### Add Member to Group

```http
POST /api/v1/groups/10/members
Authorization: Bearer {token}
Content-Type: application/json

{
  "user_id": 12,
  "role": "member",
  "permissions": ["view", "scrobble"]
}
```

### Get Group Activity

```http
GET /api/v1/groups/10/activity?page=1
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": [
    {
      "user_id": 12,
      "username": "jane",
      "activity_type": "watched",
      "media": {
        "id": 78,
        "title": "Blade Runner"
      },
      "timestamp": "2026-01-12T20:30:00Z"
    }
  ],
  "pagination": {...}
}
```

---

## Calendar Endpoints

### Get Upcoming Releases

```http
GET /api/v1/calendar/upcoming?days=7&media_types=tv,movie
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": [
    {
      "media_id": 12346,
      "media_type": "tv",
      "title": "Breaking Bad - S01E02",
      "air_date": "2026-01-15T00:00:00Z",
      "poster_url": "https://..."
    },
    {
      "media_id": 5678,
      "media_type": "movie",
      "title": "New Movie Release",
      "release_date": "2026-01-16T00:00:00Z",
      "poster_url": "https://..."
    }
  ]
}
```

### Get Historical Calendar

```http
GET /api/v1/calendar/history?month=2026-01
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "2026-01-01": [
      {
        "media_id": 100,
        "title": "Movie Title",
        "watched_at": "2026-01-01T20:00:00Z"
      }
    ],
    "2026-01-05": [
      {
        "media_id": 200,
        "title": "Episode Title",
        "watched_at": "2026-01-05T19:30:00Z"
      }
    ]
  }
}
```

---

## Plugin Endpoints

### List Plugins

```http
GET /api/v1/plugins
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": [
    {
      "plugin_id": 1,
      "name": "TMDB Scraper",
      "version": "2.1.0",
      "type": "metadata_provider",
      "is_enabled": true,
      "is_system": true,
      "supported_media_types": ["movie", "tv"]
    }
  ]
}
```

### Get Plugin Settings

```http
GET /api/v1/plugins/1/settings
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "plugin_id": 1,
    "settings_schema": {
      "settings": [
        {
          "key": "api_key",
          "label": "API Key",
          "type": "password",
          "required": true
        }
      ]
    },
    "current_values": {
      "api_key": "***hidden***",
      "language": "en-US"
    }
  }
}
```

### Update Plugin Settings

```http
PATCH /api/v1/plugins/1/settings
Authorization: Bearer {token}
Content-Type: application/json

{
  "api_key": "new_api_key_value",
  "language": "fr-FR"
}
```

### Enable/Disable Plugin

```http
PATCH /api/v1/plugins/1
Authorization: Bearer {token}
Content-Type: application/json

{
  "is_enabled": false
}
```

---

## Webhook Endpoints

### Create Webhook

```http
POST /api/v1/webhooks
Authorization: Bearer {token}
Content-Type: application/json

{
  "name": "Discord Notification",
  "url": "https://discord.com/api/webhooks/...",
  "events": ["scrobble", "completed_series"],
  "is_enabled": true,
  "secret": "optional_signing_secret"
}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "webhook_id": 25,
    "name": "Discord Notification",
    "url": "https://discord.com/api/webhooks/...",
    "events": ["scrobble", "completed_series"],
    "is_enabled": true,
    "created_at": "2026-01-12T15:30:00Z"
  }
}
```

### Test Webhook

```http
POST /api/v1/webhooks/25/test
Authorization: Bearer {token}
```

**Payload Sent:**
```json
{
  "event": "test",
  "timestamp": "2026-01-12T15:30:00Z",
  "data": {
    "message": "Test webhook from Chronicle"
  },
  "signature": "sha256_hmac_if_secret_configured"
}
```

---

## Import/Export Endpoints

### Export Data

```http
POST /api/v1/export
Authorization: Bearer {token}
Content-Type: application/json

{
  "format": "json",
  "include": ["library", "history", "ratings"]
}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "export_id": "exp_abc123",
    "download_url": "/api/v1/exports/exp_abc123/download",
    "expires_at": "2026-01-13T15:30:00Z"
  }
}
```

### Import Data

```http
POST /api/v1/import
Authorization: Bearer {token}
Content-Type: multipart/form-data

file: [trakt-export.csv]
source: "trakt"
```

**Response:**
```json
{
  "success": true,
  "data": {
    "import_id": "imp_xyz789",
    "status": "processing",
    "items_found": 1247,
    "items_imported": 0,
    "status_url": "/api/v1/imports/imp_xyz789"
  }
}
```

### Check Import Status

```http
GET /api/v1/imports/imp_xyz789
Authorization: Bearer {token}
```

**Response:**
```json
{
  "success": true,
  "data": {
    "import_id": "imp_xyz789",
    "status": "completed",
    "items_found": 1247,
    "items_imported": 1245,
    "items_failed": 2,
    "completed_at": "2026-01-12T15:45:00Z"
  }
}
```

---

## Admin Endpoints

### List All Users

```http
GET /api/v1/admin/users?page=1
Authorization: Bearer {admin_token}
```

**Response:**
```json
{
  "success": true,
  "data": [
    {
      "id": 5,
      "username": "jsmith",
      "email": "jsmith@example.com",
      "role": "admin",
      "created_at": "2025-01-01T00:00:00Z",
      "last_login": "2026-01-12T15:00:00Z"
    }
  ],
  "pagination": {...}
}
```

### Create User

```http
POST /api/v1/admin/users
Authorization: Bearer {admin_token}
Content-Type: application/json

{
  "username": "newuser",
  "email": "new@example.com",
  "password": "secure_password",
  "role": "user"
}
```

### Delete User

```http
DELETE /api/v1/admin/users/12
Authorization: Bearer {admin_token}
```

### Get System Settings

```http
GET /api/v1/admin/settings
Authorization: Bearer {admin_token}
```

### Update System Settings

```http
PATCH /api/v1/admin/settings
Authorization: Bearer {admin_token}
Content-Type: application/json

{
  "enable_registration": false,
  "require_email_verification": true
}
```

### View Audit Log

```http
GET /api/v1/admin/audit?page=1&event_type=failed_login
Authorization: Bearer {admin_token}
```

**Response:**
```json
{
  "success": true,
  "data": [
    {
      "id": 9876,
      "timestamp": "2026-01-12T14:25:00Z",
      "user_id": 5,
      "event_type": "failed_login",
      "ip_address": "192.168.1.100",
      "details": {
        "username": "jsmith",
        "reason": "invalid_password"
      },
      "severity": "warning"
    }
  ],
  "pagination": {...}
}
```

---

## Rate Limiting

**Headers in Response:**
```
X-RateLimit-Limit: 100
X-RateLimit-Remaining: 95
X-RateLimit-Reset: 1704729000
```

**When Limited:**
```
HTTP/1.1 429 Too Many Requests
Retry-After: 45

{
  "success": false,
  "error": {
    "code": "RATE_LIMITED",
    "message": "Rate limit exceeded",
    "retry_after": 45
  }
}
```

---

## Pagination

**Query Parameters:**
- `page` - Page number (default: 1)
- `per_page` - Items per page (default: 50, max: 100)

**Example:**
```http
GET /api/v1/library?page=2&per_page=50
```

**Response includes:**
```json
{
  "pagination": {
    "page": 2,
    "per_page": 50,
    "total_items": 247,
    "total_pages": 5,
    "has_next": true,
    "has_prev": true
  }
}
```

---

## Filtering & Sorting

**Query Parameters:**
- `filter[field]` - Filter by field value
- `sort` - Sort field (prefix with `-` for descending)

**Examples:**
```http
GET /api/v1/library?filter[status]=watching&sort=-updated_at
GET /api/v1/media/search?query=blade&filter[year]=1982&sort=rating
```

---

## Webhooks

**Event Payload:**
```json
{
  "event": "scrobble",
  "timestamp": "2026-01-12T20:30:00Z",
  "user": {
    "id": 5,
    "username": "jsmith"
  },
  "data": {
    "media_id": 12345,
    "media_title": "Breaking Bad - S01E01",
    "progress_percent": 100
  },
  "signature": "sha256=abc123..."
}
```

**Verifying Signature:**
```python
import hmac
import hashlib

secret = "webhook_secret"
payload = request.body
signature = request.headers['X-Chronicle-Signature']

expected = 'sha256=' + hmac.new(
    secret.encode(),
    payload,
    hashlib.sha256
).hexdigest()

if signature == expected:
    # Valid webhook
    pass
```

---

## Example Workflows

### Complete Scrobble Flow

```javascript
// 1. Authenticate
const loginResp = await fetch('/api/v1/auth/login', {
  method: 'POST',
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({
    username: 'jsmith',
    password: 'secure_password'
  })
});
const { token } = await loginResp.json();

// 2. Search for media
const searchResp = await fetch('/api/v1/media/search?query=blade+runner', {
  headers: { 'Authorization': `Bearer ${token}` }
});
const { data: results } = await searchResp.json();
const mediaId = results[0].id;

// 3. Add to library
await fetch('/api/v1/library', {
  method: 'POST',
  headers: {
    'Authorization': `Bearer ${token}`,
    'Content-Type': 'application/json'
  },
  body: JSON.stringify({
    media_id: mediaId,
    status: 'watching'
  })
});

// 4. Scrobble
await fetch('/api/v1/scrobble', {
  method: 'POST',
  headers: {
    'Authorization': `Bearer ${token}`,
    'Content-Type': 'application/json'
  },
  body: JSON.stringify({
    media_type: 'movie',
    media_id: mediaId,
    progress_percent: 100,
    timestamp: new Date().toISOString()
  })
});
```

---

## Client Libraries

### Official (Future)
- JavaScript/TypeScript
- Python
- Go
- C#

### Community
- Ruby
- PHP
- Java
- Rust

---

**Document Status:** Complete  
**Implementation Priority:** Phase 1 (Core endpoints), Phase 2 (Advanced features)
