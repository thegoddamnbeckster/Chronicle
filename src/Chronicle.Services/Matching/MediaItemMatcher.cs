using System.Text.RegularExpressions;
using Chronicle.Core.Helpers;
using Chronicle.Core.Models;
using Chronicle.Data;
using Microsoft.EntityFrameworkCore;

namespace Chronicle.Services.Matching;

/// <summary>
/// Single implementation of "resolve a plugin's free-text media type string to a
/// Chronicle MediaTypeId, then find an existing MediaItem by title+year scoped to that
/// type" — used by <see cref="ScrobbleService"/>, <see cref="Import.ImportService"/>, and
/// <see cref="SyncOrchestrationService"/>, which each previously carried their own copy of
/// this logic. Two of those three copies independently normalized "movie"/"film" to the
/// string "movie" (singular) — but the actual seeded <c>MediaTypes.Name</c> row is "movies"
/// (see ChronicleDbContext's seed data), so that lookup never matched and silently fell
/// back to "the first active type" (id 1, "tv") on every single call. Consolidating to one
/// alias table fixes that at the root instead of needing the same fix applied three times.
/// </summary>
public static class MediaItemMatcher
{
    /// <summary>
    /// Normalizes a plugin/import's free-text media type string to the internal media type name it stands for: a type's own
    /// name, or one of the aliases listed on a type ("film" for movies, "tv_episode" for TV - edited on the Media Types page).
    /// Anything not recognized is passed through unchanged (lowercased), so a custom type an administrator added is still
    /// matchable by its own name.
    /// </summary>
    public static string NormalizeMediaTypeName(string mediaType) => MediaTypeRegistry.Canonical(mediaType);

    /// <summary>
    /// Resolves a MediaTypeId strictly for use as a MATCH filter — returns null when the
    /// type can't be confidently resolved (blank input, or a name with no active row),
    /// rather than substituting an arbitrary type. Never widen this to "fall back to some
    /// other type": that substitution is exactly what let a scrobble/import with an
    /// unrecognized or omitted media type silently match — or fail to match — the wrong
    /// item's type. A null return means the caller must skip the title/year match entirely
    /// and go straight to stub creation — never fall back to an unscoped match, which would
    /// reintroduce the exact cross-type collision this exists to prevent (see
    /// FindByTitleYearAsync, which requires a real mediaTypeId for the same reason).
    /// </summary>
    /// <summary>
    /// The item holding <paramref name="source"/>/<paramref name="externalId"/> that is the same kind of thing as
    /// <paramref name="mediaType"/>: a movie never matches a show, or a show a movie. Some providers send ids as bare numbers in a
    /// numbering movies and shows share (TheTVDB's, Trakt's own), so one number can name a film and an unrelated series. Kinds
    /// are compared by shape, not type, so a TV play still finds a show filed under Anime. With no media type named, any holder
    /// matches, as before. Source is compared lowercased, as every writer stores it.
    /// </summary>
    public static async Task<MediaItem?> FindByIdOfSameKindAsync(
        ChronicleDbContext db, string source, string externalId, string? mediaType, CancellationToken ct)
    {
        var normalizedSource = source.ToLowerInvariant();
        var holders = (await db.MediaExternalIds
            .Include(x => x.MediaItem!).ThenInclude(i => i.MediaType)
            .Where(x => x.Source == normalizedSource && x.ExternalId == externalId)
            .ToListAsync(ct))
            .Where(x => x.MediaItem != null).Select(x => x.MediaItem!).ToList();
        if (string.IsNullOrWhiteSpace(mediaType)) return holders.FirstOrDefault();

        var episodic = MediaTypeRegistry.HasImportShape(NormalizeMediaTypeName(mediaType), ImportShapes.Episodic);
        return holders.FirstOrDefault(i => i.MediaType is null
            || MediaTypeRegistry.HasImportShape(i.MediaType.Name, ImportShapes.Episodic) == episodic);
    }

    public static async Task<int?> TryResolveMediaTypeIdForMatchAsync(
        ChronicleDbContext db, string? mediaType, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
            return null;

        return await ResolveTypeIdPreferringLiteralAsync(db, mediaType, ct);
    }

    /// <summary>
    /// Resolves a MediaTypeId for STUB CREATION — unlike the match resolver above, this
    /// must always return a real id (a MediaItem can't be created without one), so it falls
    /// back to the first configured active type when the requested one doesn't exist, and
    /// defaults an omitted mediaType to the type flagged as the default (the original
    /// scrobble-side default when a client sends no type at all). Only call this once a match attempt
    /// (TryResolveMediaTypeIdForMatchAsync + FindByTitleYearAsync) has already come back
    /// empty — using this fallback id as a match filter is the bug this type exists to fix.
    /// </summary>
    public static async Task<int> ResolveMediaTypeIdForStubAsync(
        ChronicleDbContext db, string? mediaType, CancellationToken ct)
    {
        var input = string.IsNullOrWhiteSpace(mediaType) ? MediaTypeRegistry.DefaultType?.Name : mediaType;

        var resolved = string.IsNullOrWhiteSpace(input) ? null : await ResolveTypeIdPreferringLiteralAsync(db, input, ct);
        if (resolved.HasValue) return resolved.Value;

        var fallback = await db.MediaTypes
            .Where(t => t.IsActive)
            .OrderBy(t => t.Id)
            .FirstOrDefaultAsync(ct);

        return fallback?.Id
            ?? throw new InvalidOperationException(
                "No active media types found in the database. Create at least one media type first.");
    }

    /// <summary>
    /// Resolves a MediaTypeId by name, checking the raw (lowercased) input against the DB
    /// BEFORE applying the built-in alias table above. A user-defined custom MediaType always
    /// wins over an alias — e.g. if a user creates a type literally named "episode" (a real,
    /// intentional use of Architecture Rule 1's "nothing hardcoded"), scrobbles/imports tagged
    /// "episode" must resolve to THAT type, not get silently redirected to the seeded "tv" row
    /// by the "episode" -> "tv" alias, which exists only to cover Kodi's own untyped item
    /// string when no such custom type exists.
    /// </summary>
    private static async Task<int?> ResolveTypeIdPreferringLiteralAsync(
        ChronicleDbContext db, string mediaType, CancellationToken ct)
    {
        var raw = mediaType.ToLowerInvariant();

        var literal = await db.MediaTypes
            .Where(t => t.Name == raw && t.IsActive)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync(ct);
        if (literal.HasValue)
            return literal;

        // Not a type's own name: the type that lists it as an alias ("film", "tv_episode"), read from the table so a
        // change made on the Media Types page applies at once.
        var padded = "," + raw + ",";
        return await db.MediaTypes
            .Where(t => t.IsActive && t.Aliases != null && ("," + t.Aliases + ",").Contains(padded))
            .OrderBy(t => t.Id)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Finds an existing MediaItem by title (+ dash/colon variants, so file-scanner names
    /// like "A - B" match canonical titles like "A: B") and year, scoped to mediaTypeId.
    /// Deliberately requires a real, resolved mediaTypeId rather than accepting null and
    /// falling back to an unscoped match — an unscoped title+year match is exactly the
    /// cross-type collision bug this matcher exists to prevent (a movie silently landing on
    /// a same-named/same-year TV item or vice versa). When
    /// <see cref="TryResolveMediaTypeIdForMatchAsync"/> returns null, skip calling this
    /// entirely and go straight to stub creation instead of guessing.
    /// </summary>
    public static async Task<MediaItem?> FindByTitleYearAsync(
        ChronicleDbContext db, string title, int? year, int mediaTypeId, CancellationToken ct)
    {
        var dashTitle     = title.Replace(": ", " - ");
        var colonTitle    = title.Replace(" - ", ": ");
        var nameWithYear  = year.HasValue ? $"{title} ({year.Value})" : null;
        var dashWithYear  = year.HasValue ? $"{dashTitle} ({year.Value})" : null;
        var colonWithYear = year.HasValue ? $"{colonTitle} ({year.Value})" : null;

        // A trailing disambiguator parenthetical (e.g. "Dogma (film)") on the incoming title
        // with none on the already-catalogued row would otherwise miss every variant above and
        // fall through to stub creation instead of matching. Null (not the unchanged title)
        // when there's nothing to strip, so it can't duplicate the plain `title` check above it.
        // Same technique as FileScanService.FindByTitleAsync's own deparenthesized retry.
        var deparenthesizedRaw = MediaItemNormalizer.StripTrailingParenthetical(title);
        var deparenthesized    = deparenthesizedRaw.Length > 0 && deparenthesizedRaw != title
            ? deparenthesizedRaw : null;

        // Excludes collection containers from candidates -- confirmed live (2026-08-29,
        // "Robot Jox Collection"): a sync event whose own title happens to exactly match
        // one of Chronicle's own movie-set container names (Simkl tracks "collections" as
        // their own trackable entity, distinct from individual movies) matched straight
        // onto the CONTAINER itself here, silently setting a watch status on something
        // that was never actually watched -- confirmed via zero backing interaction_events
        // and a shared bulk-insert timestamp with 634 other rows from the same sync run
        // (1272 total across every historical sync, once discovered). A container is never
        // a valid match target for a scrobble/import/sync event, which always represents a
        // real, individual watchable item -- ScraperController.SearchMovies already
        // excludes containers from ITS OWN candidate pool for the identical reason; this
        // matcher never had the same protection.
        //
        // Deliberately NOT using IMovieCollectionService.GetCollectionContainerIdsAsync's
        // full "has children OR collection:-prefixed external id" definition here: THAT
        // check is only ever run against a movie-scoped candidate pool (where "has
        // children" is unambiguous -- a real movie never naturally has any), but this
        // matcher runs across every media type, including TV shows and music artists,
        // which have season/album children as completely normal structure, not a sign of
        // being a synthetic container. Excluding "has children" here would have wrongly
        // excluded every legitimate TV show from ever being matched again -- exactly the
        // opposite of tonight's earlier "Rick and Morty" fix. Confirmed "Robot Jox
        // Collection" itself carries the "collection:487727" external id, so that signal
        // alone is enough without needing the type-ambiguous children check at all.
        // Root-level items only (a flat type such as movies also counts a collection member). Unscoped by level, the title of a show
        // matched an EPISODE of the same name, and the season the scrobble then needed was created UNDER that episode.
        var levels = await db.MediaTypes.Where(t => t.Id == mediaTypeId).Select(t => (int?)t.HierarchyLevels).FirstOrDefaultAsync(ct);
        var rootCeiling = levels is > 1 ? 0 : 1;

        var exact = await db.MediaItems.FirstOrDefaultAsync(m =>
            m.MediaTypeId == mediaTypeId &&
            m.HierarchyLevel <= rootCeiling &&
            (!year.HasValue || m.Year == year) &&
            (m.Name == title      || m.Name == nameWithYear  ||
             m.Name == dashTitle  || m.Name == dashWithYear  ||
             m.Name == colonTitle || m.Name == colonWithYear ||
             m.Name == deparenthesized) &&
            !db.MediaExternalIds.Any(e => e.MediaItemId == m.Id && e.ExternalId.StartsWith("collection:")),
            ct);
        if (exact is not null || !year.HasValue) return exact;

        // No item of exactly that year. Two sources routinely give the same film's year a year apart (a festival
        // premiere and the general release; a December release counted in the next year), and an exact-year-only
        // match then mints a duplicate item for every such film. When exactly ONE same-titled item sits within a
        // year of it, that is the same film. Two or more in range is genuinely ambiguous (a remake a year later)
        // and still matches nothing.
        int before = year.Value - 1, after = year.Value + 1;
        var nameBefore = $"{title} ({before})";
        var nameAfter  = $"{title} ({after})";
        var near = await db.MediaItems
            .Where(m => m.MediaTypeId == mediaTypeId && m.HierarchyLevel <= rootCeiling && (m.Year == before || m.Year == after) &&
                (m.Name == title      || m.Name == dashTitle  || m.Name == colonTitle ||
                 m.Name == deparenthesized ||
                 m.Name == nameBefore || m.Name == nameAfter) &&
                !db.MediaExternalIds.Any(e => e.MediaItemId == m.Id && e.ExternalId.StartsWith("collection:")))
            .Take(2)
            .ToListAsync(ct);
        return near.Count == 1 ? near[0] : null;
    }

    // ── Recovering season/episode embedded in an unidentified scrobble's raw title ──

    // Same core "SxxEyy" token FolderSignalExtractor._episodeRegex already matches in a scanned
    // filename -- kept as a separate regex here (rather than sharing that field directly) because
    // this one is anchored to split a full "Show - S01E08 - Episode Title" string into pieces,
    // which is a different job than just detecting the token's presence anywhere in a name.
    private static readonly Regex _embeddedEpisodeInfo = new(
        @"^(?<show>.+?)\s+-\s+[Ss](?<season>\d{1,2})[Ee](?<episode>\d{1,3})(?:\s+-\s+(?<episodeTitle>.+))?$",
        RegexOptions.Compiled);

    /// <summary>
    /// Recovers (show title, season, episode, episode title) from a raw "Show - S01E08 - Episode
    /// Title" string -- the Sonarr/Radarr-style filename convention -- or null if it doesn't match.
    /// Null episodeTitle when the string ends right after the SxxEyy token (no trailing title).
    ///
    /// Exists for the one caller that has no other way to learn season/episode at all: a scrobble
    /// for a file Kodi hasn't identified as a library episode yet reports mediaType outside
    /// "episode" and Season/Episode both come back null (see Chronicle_Scrobbler's media_info.py --
    /// those fields are only ever populated when Kodi's own Player.GetItem already says "episode").
    /// All Kodi has left to offer at that point is whatever raw label it's showing for the file,
    /// which for an as-yet-unscraped item is typically the bare filename. Root-caused live
    /// (2026-09-12): scrobbling "Stuart Fails to Save the Universe" S01E08 while in that state
    /// created a permanent, un-nested root MediaItem literally named the whole raw string --
    /// invisible to every metadata provider's search (the query itself is unparseable garbage)
    /// and to Kodi's own future poster/art lookups for it. Recovering the real show/season/episode
    /// from the title text itself, the same convention FolderSignalExtractor already parses out of
    /// scanned filenames, lets the scrobble land on the real show and the real episode instead --
    /// exactly as if the client had reported it properly in the first place.
    /// </summary>
    public static (string ShowTitle, int Season, int Episode, string? EpisodeTitle)? TryParseEmbeddedEpisodeInfo(
        string title)
    {
        var m = _embeddedEpisodeInfo.Match(title);
        if (!m.Success) return null;
        if (!int.TryParse(m.Groups["season"].Value, out var season)) return null;
        if (!int.TryParse(m.Groups["episode"].Value, out var episode)) return null;

        var showTitle = m.Groups["show"].Value.Trim();
        if (showTitle.Length == 0) return null;

        var episodeTitle = m.Groups["episodeTitle"].Success
            ? m.Groups["episodeTitle"].Value.Trim()
            : null;
        return (showTitle, season, episode, episodeTitle is { Length: 0 } ? null : episodeTitle);
    }

    // ── Episode hierarchy resolution ─────────────────────────────────────────

    /// <summary>
    /// Read-only lookup of an existing episode within a show's own season/episode
    /// hierarchy — never creates anything, matching the "resume never creates a stub"
    /// rule ScrobbleService.GetResumeStateAsync already follows for the show-level
    /// lookup this composes with. Null when the season, or the episode within it,
    /// doesn't exist yet.
    /// </summary>
    public static async Task<MediaItem?> FindEpisodeAsync(
        ChronicleDbContext db, int showId, int season, int episode, CancellationToken ct)
    {
        var seasonItem = await db.MediaItems.FirstOrDefaultAsync(
            i => i.ParentId == showId && i.HierarchyLevel == 1 && i.Number == season, ct);
        if (seasonItem is null) return null;

        return await db.MediaItems.FirstOrDefaultAsync(
            i => i.ParentId == seasonItem.Id && i.HierarchyLevel == 2 && i.Number == episode, ct);
    }

    /// <summary>
    /// Per-user report (2026-08-29): "you're missing the episode name" -- a scrobble's
    /// title/year/externalIds resolve onto the SHOW (Chronicle_Scrobbler always sends
    /// the show's own title for an episode, per its own media_info.py docstring, since
    /// Chronicle's scrobble contract used to have no fields for season/episode at all),
    /// so the show itself was always what got scrobbled -- correct for external-id/
    /// title matching purposes, but it meant every episode watch showed as just "Rick
    /// and Morty" everywhere (Now Playing, History), with no episode identity at all,
    /// even though Chronicle already has the real, fully-scraped episode sitting right
    /// there in its own hierarchy under that same show.
    ///
    /// Called AFTER the show itself is resolved (by the caller, via the existing
    /// title/year/externalIds matcher above) -- this only handles the season/episode
    /// step, reusing FindEpisodeAsync's own lookup first so an already-scraped episode
    /// (with its own real title, from a TMDB/TVDB import) is always preferred over
    /// creating a new stub. episodeTitle is otherwise the FALLBACK name only, used
    /// when no existing episode is found -- never overwrites a real title an existing
    /// episode already has. The one exception: an existing episode whose own Name is
    /// STILL that same generic "S03E04"-style placeholder (e.g. synced in from Simkl,
    /// which doesn't always carry a per-episode title, before enrichment ever ran) gets
    /// upgraded to episodeTitle when one is supplied -- Kodi's local library scan
    /// already has the real title, and there's no reason to keep showing a code once a
    /// caller hands us something better. Confirmed live (2026-08-29): a Rick and Morty
    /// S03E04 item synced this way sat with Name="S03E04" for weeks despite TMDB/TVMaze
    /// enrichment already having found "Vindicators 3: The Return of Worldender" --
    /// enrichment writes into MetadataJson/resolved metadata only, never back into the
    /// raw Name column that ActiveSessionDto/HistoryItemDto read directly.
    /// </summary>
    public static async Task<MediaItem> FindOrCreateEpisodeAsync(
        ChronicleDbContext db, MediaItem show, int season, int episode, string? episodeTitle, CancellationToken ct)
    {
        var existing = await FindEpisodeAsync(db, show.Id, season, episode, ct);
        if (existing is not null)
        {
            if (!string.IsNullOrWhiteSpace(episodeTitle)
                && existing.Name == $"S{season:D2}E{episode:D2}"
                && episodeTitle != existing.Name)
            {
                existing.Name      = episodeTitle;
                existing.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            return existing;
        }

        var seasonItem = await db.MediaItems.FirstOrDefaultAsync(
            i => i.ParentId == show.Id && i.HierarchyLevel == 1 && i.Number == season, ct);
        if (seasonItem is null)
        {
            seasonItem = new MediaItem
            {
                Name           = $"Season {season}",
                MediaTypeId    = show.MediaTypeId,
                ParentId       = show.Id,
                HierarchyLevel = 1,
                Number         = season,
                CreatedAt      = DateTime.UtcNow,
                UpdatedAt      = DateTime.UtcNow,
            };
            db.MediaItems.Add(seasonItem);
            await db.SaveChangesAsync(ct);
        }

        var episodeItem = new MediaItem
        {
            Name           = string.IsNullOrWhiteSpace(episodeTitle)
                ? $"S{season:D2}E{episode:D2}"
                : episodeTitle,
            MediaTypeId    = show.MediaTypeId,
            ParentId       = seasonItem.Id,
            HierarchyLevel = 2,
            Number         = episode,
            CreatedAt      = DateTime.UtcNow,
            UpdatedAt      = DateTime.UtcNow,
        };
        db.MediaItems.Add(episodeItem);
        await db.SaveChangesAsync(ct);
        return episodeItem;
    }
}
