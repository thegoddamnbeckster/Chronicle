using System.Collections.Concurrent;

namespace Chronicle.Services.Matching
{
    /// <summary>
    /// "Playback stopped on this device" as scrobblers report it (<c>POST /scrobble/stopped</c>). Now Playing is inferred from
    /// recent events, so a device that says it stopped hides its own entry at once instead of after the activity window.
    /// Kept in memory only: a stop matters for a minute or two, and losing it at a restart merely shows the entry for the
    /// rest of the window.
    /// </summary>
    public static class PlaybackStops
    {
        private static readonly ConcurrentDictionary<(int UserId, string Device), DateTime> Stops = new();

        public static void Record(int userId, string device, DateTime whenUtc)
        {
            Stops[(userId, device.ToLowerInvariant())] = whenUtc;
            if (Stops.Count > 500)
                foreach (var old in Stops.Where(s => whenUtc - s.Value > TimeSpan.FromHours(1)).Select(s => s.Key).ToList())
                    Stops.TryRemove(old, out _);
        }

        /// <summary>True when the device reported a stop after the given event (a later event means it is playing again).</summary>
        public static bool IsStoppedSince(int userId, string device, DateTime eventUtc) =>
            Stops.TryGetValue((userId, device.ToLowerInvariant()), out var at) && at >= eventUtc;
    }
}
