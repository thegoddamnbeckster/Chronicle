namespace Chronicle.Core.Models;

/// <summary>
/// Something a person should hear about without having to go looking: a scan found new items, a scheduled task
/// failed, a plugin has an update. One row per recipient, so "read" and "deleted" are each person's own.
/// </summary>
public class Notification
{
    public int Id { get; set; }
    public int UserId { get; set; }

    /// <summary>One of <see cref="NotificationKinds"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;
    public string? Body { get; set; }

    /// <summary>An in-app path such as "/settings/background-tasks", or null. Never an external address.</summary>
    public string? Link { get; set; }

    /// <summary>Lets a producer say "this is the same thing again" (for example one plugin version) so it is not announced twice.</summary>
    public string? DedupeKey { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? ReadAt { get; set; }

    public User? User { get; set; }
}

/// <summary>The kinds of notification, and what each is called when a person chooses which to receive.</summary>
public static class NotificationKinds
{
    public const string ScanImported = "scan.imported";
    public const string ScanReview = "scan.review";
    public const string TaskFailed = "task.failed";
    public const string PluginUpdate = "plugin.update";
    public const string PluginIntegrity = "plugin.integrity";
    public const string PluginMissing = "plugin.missing";
    public const string DeviceRejected = "device.rejected";
    public const string ScrobbleUnidentified = "scrobble.unidentified";

    public sealed record Info(string Kind, string Label, string Description);

    public static readonly IReadOnlyList<Info> All =
    [
        new(ScanImported, "New items from a scan", "A scheduled scan found and imported new items."),
        new(ScanReview, "Scan results to review", "A scan found files that look like a different kind of media than the folder they are in."),
        new(TaskFailed, "A background task failed", "A scheduled task (backup, scan, refresh...) stopped with an error."),
        new(PluginUpdate, "A plugin has an update", "A newer version of an installed plugin is available."),
        new(PluginIntegrity, "A plugin was blocked", "A plugin's files changed on disk without being installed or updated through Chronicle, so it was not loaded."),
        new(PluginMissing, "A plugin's files are missing", "A plugin is installed in Chronicle but its files are gone from the plugins folder, so it is not running. Remove it on the Plugins page to remove its data too."),
        new(DeviceRejected, "A Kodi add-on was turned away", "A Kodi add-on (scraper, scrobbler or rating) sent an API key Chronicle does not accept, so it is not syncing until it is reconnected."),
        new(ScrobbleUnidentified, "A player couldn't tell what was playing", "A scrobbler saw something playing for several minutes without learning its name, so nothing from it was recorded."),
    ];

    public static bool IsKnown(string? kind) => kind is not null && All.Any(i => i.Kind == kind);
}
