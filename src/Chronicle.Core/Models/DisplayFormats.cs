namespace Chronicle.Core.Models;

/// <summary>
/// The date and time layouts a person can choose for what Chronicle shows (Preferences). The server keeps only the
/// key; the web app draws the layout (<c>utils/displayFormats.ts</c> holds the same keys and must stay in step).
/// "auto" follows the browser's own locale, which is what Chronicle did before the setting existed.
/// </summary>
public static class DisplayFormats
{
    public const string Auto = "auto";

    /// <summary>yyyy-mm-dd, yyyy/mm/dd, dd/mm/yyyy, mm/dd/yyyy, dd-mm-yyyy, mm-dd-yyyy, dd.mm.yyyy, 13 Dec 2026, Dec 13, 2026, 13 December 2026, December 13, 2026.</summary>
    public static readonly string[] DateKeys =
    [
        Auto, "ymd-dash", "ymd-slash", "dmy-slash", "mdy-slash", "dmy-dash", "mdy-dash", "dmy-dot",
        "d-mon-y", "mon-d-y", "d-month-y", "month-d-y",
    ];

    /// <summary>9:13 PM, 09:13 PM, 9:13:05 PM, 09:13:05 PM, 21:13, 21:13:05.</summary>
    public static readonly string[] TimeKeys = [Auto, "12h", "12h-pad", "12h-sec", "12h-pad-sec", "24h", "24h-sec"];

    public static bool IsDateKey(string? key) => key is not null && DateKeys.Contains(key, StringComparer.Ordinal);
    public static bool IsTimeKey(string? key) => key is not null && TimeKeys.Contains(key, StringComparer.Ordinal);
}
