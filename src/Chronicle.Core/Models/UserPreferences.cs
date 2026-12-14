namespace Chronicle.Core.Models;

public class UserPreferences
{
    public bool? ShowDiagnostics { get; set; }
    public bool? DefaultFoldsOpen { get; set; }
    /// <summary>
    /// When true (default), stub MediaItems for movies missing from owned collections are visible
    /// in the user's library so they can track what to watch next.
    /// When false, stubs are hidden from all library views.
    /// </summary>
    public bool? CreateCollectionStubs { get; set; }
    /// <summary>When true (default), the "Now Playing" banner shows active playback sessions
    /// at the top of the main content area. When false, it never renders.</summary>
    public bool? ShowNowPlayingBanner { get; set; }
    /// <summary>Whether a person page shows every credit the person has ever had, including titles not in
    /// the library (default false). The person page's own toggle only overrides this for the page being
    /// viewed; changing this preference changes every person page.</summary>
    public bool? ShowAllCredits { get; set; }
    /// <summary>
    /// Per-fold open/closed state. Keys: "media.{id}.{pluginId}", "backgroundTasks.{pluginId}".
    /// Values: true = open, false = closed.
    /// </summary>
    public Dictionary<string, bool>? Folds { get; set; }
    /// <summary>
    /// Active theme storage key ("{pluginId}:{themeKey}"), synced across every device the
    /// user signs into. The browser also caches the resolved value in localStorage for
    /// instant zero-flash rendering and as the fallback on pages with no signed-in user
    /// (login, device-auth) -- this is the source of truth once a user IS signed in.
    /// </summary>
    public string? Theme { get; set; }

    /// <summary>Notification kinds (see NotificationKinds) this person does not want. Null/empty = receive everything.</summary>
    public string[]? MutedNotificationKinds { get; set; }

    /// <summary>How dates are written (a <see cref="DisplayFormats.DateKeys"/> key). Null or "auto" = the browser's own locale.</summary>
    public string? DateFormat { get; set; }

    /// <summary>How times of day are written (a <see cref="DisplayFormats.TimeKeys"/> key). Null or "auto" = the browser's own locale.</summary>
    public string? TimeFormat { get; set; }
}
