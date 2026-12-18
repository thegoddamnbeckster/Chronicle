using Chronicle.Core.Models;
using Chronicle.Data;
using Microsoft.EntityFrameworkCore;

namespace Chronicle.Services.Matching;

/// <summary>
/// One play of a track, however it reaches Chronicle. A player's own scrobbler and a Last.fm or ListenBrainz import can describe
/// the same play; their times agree to a few seconds, never exactly, so the exact (user, item, timestamp) rule cannot see
/// they are one. For a type whose import shape is artist-album-track, a watched event for the SAME ITEM (same artist, album and
/// track) within a window of the incoming play's time is that play. Different albums, or different artists, are different items
/// and are never merged. Used by imports and by scrobbles that carry a timestamp, so the order of arrival does not matter.
/// </summary>
public static class SamePlayGuard
{
    public static TimeSpan Window => Tunables.Seconds(Tunables.SamePlaySeconds);

    /// <summary>True when the media type files plays as artist, album, track.</summary>
    public static bool IsTrackType(string? mediaTypeName) =>
        MediaTypeRegistry.HasImportShape(mediaTypeName, ImportShapes.ArtistAlbumTrack);

    public static async Task<bool> IsTrackItemAsync(ChronicleDbContext db, int mediaItemId, CancellationToken ct)
    {
        var typeId = await db.MediaItems.AsNoTracking().Where(m => m.Id == mediaItemId)
            .Select(m => (int?)m.MediaTypeId).FirstOrDefaultAsync(ct);
        return typeId is int t && IsTrackType(MediaTypeRegistry.FindById(t)?.Name);
    }

    /// <summary>The user's watched event for this item nearest to <paramref name="when"/> and within the window, or null.</summary>
    public static async Task<InteractionEvent?> FindAsync(
        ChronicleDbContext db, int userId, int mediaItemId, DateTime when, CancellationToken ct)
    {
        var from = when - Window;
        var to   = when + Window;
        var near = await db.InteractionEvents.AsNoTracking()
            .Where(e => e.UserId == userId && e.MediaItemId == mediaItemId && e.MarkedAsWatched
                        && e.Timestamp >= from && e.Timestamp <= to)
            .ToListAsync(ct);
        return near.OrderBy(e => Math.Abs((e.Timestamp - when).Ticks)).FirstOrDefault();
    }
}
