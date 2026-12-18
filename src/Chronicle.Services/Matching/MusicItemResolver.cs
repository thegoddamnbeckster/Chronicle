using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Services.Plugins;
using Microsoft.EntityFrameworkCore;

namespace Chronicle.Services.Matching;

/// <summary>
/// Finds or creates the Artist → Album → Track chain for one play of a piece of music. One copy, used by sync imports
/// (<c>SyncOrchestrationService</c>) and by scrobblers (<c>ScrobbleService</c>), so every route files a play on the same item.
///
/// Names must match EXACTLY (case-insensitively, ignoring surrounding whitespace) at every level, and each level is looked up
/// under its parent: the same song on two albums is two tracks, and the same album title under two artists is two albums. No
/// year-prefix, parenthetical or punctuation folding. The one looser path is an identifier: an id the play carries matches its
/// track directly. A play that matches nothing becomes a new stub. The importing plugin's own ExternalId is NOT grafted onto an
/// existing item: a play carries a name-built id that would overwrite the richer id the metadata plugin already stored for it.
/// </summary>
/// <summary>The media type a music play names does not exist (a mistyped or removed type).</summary>
public sealed class MusicTypeNotFoundException(string typeName)
    : InvalidOperationException($"Media type '{typeName}' not found in database.");

public static class MusicItemResolver
{
    public const string UnknownAlbumName = "Unknown Album";

    /// <param name="ownSource">The importing plugin's id source, or null for a caller (a scrobbler) that has none.</param>
    /// <param name="ownExternalId">That plugin's id for this play, matched against <paramref name="ownSource"/>.</param>
    /// <param name="albumName">Null or blank: the track is looked for under any of the artist's albums, else filed under
    /// "Unknown Album". A caller that knows the album must pass it.</param>
    public static async Task<(MediaItem item, bool isNew)> ResolveAsync(
        ChronicleDbContext db, IPluginRegistry? registry, string mediaType, string artistName, string? albumName, string title,
        string? ownSource, string? ownExternalId, IReadOnlyDictionary<string, string>? additionalIds, CancellationToken ct)
    {
        var musicTypeName = MediaItemMatcher.NormalizeMediaTypeName(mediaType);
        var type = await db.MediaTypes.FirstOrDefaultAsync(t => t.Name == musicTypeName, ct)
            ?? throw new MusicTypeNotFoundException(musicTypeName);

        // Track shortcuts: an id match needs no artist/album at all.
        if (ownSource is not null && ownExternalId is not null)
        {
            var byOwn = await db.MediaExternalIds
                .Where(e => e.Source == ownSource && e.ExternalId == ownExternalId)
                .Select(e => e.MediaItemId).FirstOrDefaultAsync(ct);
            if (byOwn != 0 && await db.MediaItems.FindAsync([byOwn], ct) is { } ownItem)
                return (ownItem, false);
        }

        foreach (var (src, extId) in additionalIds ?? new Dictionary<string, string>())
        {
            var byAdditional = await db.MediaExternalIds
                .Where(e => e.Source == src && e.ExternalId == extId)
                .Select(e => e.MediaItemId).FirstOrDefaultAsync(ct);
            if (byAdditional != 0 && await db.MediaItems.FindAsync([byAdditional], ct) is { } found)
                return (found, false);
        }

        // Level 0: Artist
        var artist = artistName.Trim();
        var artistItem = await FindAsync(db, type.Id, 0, null, artist, ct)
            ?? await CreateAsync(db, registry, type.Id, 0, null, artist, ct);

        // A play with no album: the track may already sit under one of the artist's real albums, so look there
        // before an "Unknown Album" is created for it.
        var hasAlbum = !string.IsNullOrWhiteSpace(albumName);
        if (!hasAlbum && await FindTrackUnderArtistAsync(db, type.Id, artistItem.Id, title, ct) is { } underArtist)
            return (underArtist, false);

        // Level 1: Album
        var album = hasAlbum ? albumName!.Trim() : UnknownAlbumName;
        var albumItem = await FindAsync(db, type.Id, 1, artistItem.Id, album, ct)
            ?? await CreateAsync(db, registry, type.Id, 1, artistItem.Id, album, ct);

        // Level 2: Track
        var track = await FindAsync(db, type.Id, 2, albumItem.Id, title, ct);
        if (track is not null) return (track, false);

        var stub = await CreateAsync(db, registry, type.Id, 2, albumItem.Id, title.Trim(), ct);
        foreach (var (s, v) in additionalIds ?? new Dictionary<string, string>())
            db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = stub.Id, Source = s, ExternalId = v });
        await db.SaveChangesAsync(ct);
        return (stub, true);
    }

    private static async Task<MediaItem?> FindAsync(
        ChronicleDbContext db, int mediaTypeId, int level, int? parentId, string name, CancellationToken ct)
    {
        var lower = name.Trim().ToLowerInvariant();
        return await db.MediaItems
            .FirstOrDefaultAsync(i => i.MediaTypeId == mediaTypeId && i.HierarchyLevel == level
                && i.ParentId == parentId && i.Name.ToLower() == lower, ct);
    }

    private static async Task<MediaItem?> FindTrackUnderArtistAsync(
        ChronicleDbContext db, int mediaTypeId, int artistId, string title, CancellationToken ct)
    {
        var lower = title.Trim().ToLowerInvariant();
        return await db.MediaItems
            .FirstOrDefaultAsync(i => i.MediaTypeId == mediaTypeId && i.HierarchyLevel == 2
                && i.Name.ToLower() == lower
                && db.MediaItems.Any(al => al.Id == i.ParentId && al.ParentId == artistId && al.HierarchyLevel == 1), ct);
    }

    private static async Task<MediaItem> CreateAsync(
        ChronicleDbContext db, IPluginRegistry? registry, int mediaTypeId, int level, int? parentId, string name, CancellationToken ct)
    {
        var item = new MediaItem
        {
            Name = name, MediaTypeId = mediaTypeId, HierarchyLevel = level, ParentId = parentId,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync(ct);

        // Pending enrichment rows for every metadata plugin that handles this type.
        var typeName = MediaTypeRegistry.FindById(mediaTypeId)?.Name ?? string.Empty;
        foreach (var (mpPluginId, mp, _) in registry?.GetMetadataProviderEntries() ?? [])
        {
            if (!mp.GetSupportedMediaTypes().Any(t => MediaTypeRegistry.ProviderDeclaresType(t.MediaTypeName, typeName)))
                continue;
            db.MediaEnrichments.Add(new MediaItemEnrichment
            {
                MediaItemId = item.Id, PluginId = mpPluginId,
                Status = EnrichmentStatus.Pending, MaxRetries = 3,
            });
        }
        await db.SaveChangesAsync(ct);
        return item;
    }
}
