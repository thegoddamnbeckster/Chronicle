using System.Globalization;

namespace Chronicle.Services;

/// <summary>One adjustable number: where it lives (<c>app_settings</c> key), what it means, what it is unless an administrator says otherwise.</summary>
public sealed record TunableDefinition(
    string Key, string Group, string Label, string Description, double Default, double Min, double Max, string Unit);

/// <summary>
/// The numbers that are policy rather than engineering: how much of a film counts as watched, how long a failed lookup rests,
/// how far two years must differ to be called a contradiction. They used to be constants buried in the services that used
/// them. Each is declared once here with its default, can be changed from Settings (stored in <c>app_settings</c> as
/// <c>tuning.*</c>) and takes effect within about a minute, with no rebuild. A missing, unreadable or out-of-range stored
/// value is ignored in favour of the default, so a typo can never switch a rule off.
/// </summary>
public static class Tunables
{
    public const string Prefix = "tuning.";

    public static readonly TunableDefinition WatchedPercent = new(
        "tuning.scrobble.watched_percent", "Playback tracking", "Counts as watched at",
        "A play that reaches this much of the item is marked watched; less than this is saved as a resume position. A scrobbler that sends its own setting is judged by that instead.",
        80, 1, 100, "%");

    public static readonly TunableDefinition ActiveSessionSeconds = new(
        "tuning.scrobble.active_session_seconds", "Playback tracking", "Now-playing window",
        "A device that reported progress this recently is shown as still playing.", 90, 10, 3600, "seconds");

    public static readonly TunableDefinition HistorySessionGapSeconds = new(
        "tuning.scrobble.history_session_gap_seconds", "Playback tracking", "Watch session gap",
        "Plays of one item further apart than this are separate viewings in the history.", 1800, 60, 86400, "seconds");

    public static readonly TunableDefinition SamePlaySeconds = new(
        "tuning.play.same_play_seconds", "Playback tracking", "Same music play within",
        "A play of a track that another source already recorded (a player's scrobbler and a Last.fm or ListenBrainz import) is one play when their times are this close and the artist, album and track are the same.",
        90, 10, 600, "seconds");

    public static readonly TunableDefinition EnrichmentRetryHours = new(
        "tuning.enrichment.retry_hours", "Metadata", "Retry a failed lookup after",
        "How long a provider lookup that failed or found nothing rests before it is tried again.", 24, 1, 720, "hours");

    public static readonly TunableDefinition EnrichmentPauseWaitSeconds = new(
        "tuning.enrichment.pause_wait_seconds", "Metadata", "First wait when a provider stops answering",
        "When a provider is rate-limited or unreachable the queue waits this long and carries on; each further wait doubles, up to the longest wait below.",
        60, 1, 3600, "seconds");

    public static readonly TunableDefinition EnrichmentPauseWaitMaxMinutes = new(
        "tuning.enrichment.pause_wait_max_minutes", "Metadata", "Longest single wait",
        "No single wait for a provider that stopped answering is longer than this.", 15, 1, 240, "minutes");

    public static readonly TunableDefinition EnrichmentInPlaceWaitMinutes = new(
        "tuning.enrichment.in_place_wait_minutes", "Metadata", "Longest wait for one item before it goes to the back of the queue",
        "When only one item is being held up and the wait would be longer than this, the queue does not sit and wait: it sends that item to the back of the queue and carries on with the rest.",
        3, 1, 60, "minutes");

    public static readonly TunableDefinition EnrichmentOutageHours = new(
        "tuning.enrichment.outage_hours", "Metadata", "Give up a run after a provider has been silent for",
        "The queue keeps waiting for a provider that stopped answering and carries on when it returns. Only after this long without a single answer does the run end; " +
        "the schedule then starts the next one and nothing is lost.", 12, 1, 720, "hours");

    public static readonly TunableDefinition ConfidenceThreshold = new(
        "tuning.enrichment.confidence_threshold", "Metadata", "Minimum match confidence",
        "A best search candidate scoring below this is not accepted automatically.", 50, 1, 100, "points");

    public static readonly TunableDefinition FullCreditsDays = new(
        "tuning.people.full_credits_days", "Metadata", "Refresh a person's full credits after",
        "A person's complete filmography is kept this long before it is fetched again.", 7, 1, 365, "days");

    public static readonly TunableDefinition PeopleRecordsPerRun = new(
        "tuning.people.records_per_run", "Metadata", "Person records fetched each night for waiting credits",
        "A credit that could belong to more than one person waits until there is evidence. Each night this many provider records of such people are fetched, once each.",
        500, 0, 20000, "records");

    public static readonly TunableDefinition YearConflictGap = new(
        "tuning.repair.year_conflict_gap", "Repairs", "Years apart that count as a contradiction",
        "Two years for the same thing (a file name against the confirmed release year, a provider's birth year against the trusted one) differing by this many years or more are treated as a real conflict.",
        2, 1, 50, "years");

    public static readonly TunableDefinition SeriesRecheckDays = new(
        "tuning.series.series_recheck_days", "Series", "Re-check a series after",
        "A matched series is compared with its provider again this many days after the last check.", 7, 1, 365, "days");

    public static readonly TunableDefinition SeriesChecksPerRun = new(
        "tuning.series.series_checks_per_run", "Series", "Series checked per run",
        "At most this many series are re-checked in one pass, which spreads a provider's request quota over the day.", 150, 1, 5000, "series");

    public static readonly TunableDefinition SeriesFailureRetryDays = new(
        "tuning.series.series_failure_retry_days", "Series", "Retry a failed series check after",
        "A series whose check failed rests this long before it is tried again.", 1, 1, 30, "days");

    public static readonly TunableDefinition SeriesFailuresToStop = new(
        "tuning.series.series_failures_to_stop", "Series", "Failures that end a run",
        "A series pass that fails this many times in a row stops, assuming the provider is unavailable.", 3, 1, 100, "failures");

    public static readonly TunableDefinition FetchMissingRetryMinutes = new(
        "tuning.tasks.fetch_missing_retry_minutes", "Tasks", "Rerun interrupted metadata fetch after",
        "A metadata fetch that stopped with work left over is started again after this long.", 15, 1, 1440, "minutes");

    public static readonly TunableDefinition ImageCheckValidHours = new(
        "tuning.images.valid_hours", "Images", "Trust a working image address for",
        "An image address that loaded is not checked again for this long.", 12, 1, 720, "hours");

    public static readonly TunableDefinition ImageCheckInvalidMinutes = new(
        "tuning.images.invalid_minutes", "Images", "Re-check a broken image address after",
        "An image address that failed to load is checked again after this long.", 30, 1, 1440, "minutes");

    public static readonly TunableDefinition DeviceScanActiveMinutes = new(
        "tuning.devices.scan_active_minutes", "Connected devices", "Device scan lifetime",
        "A library scan a connected device reported stays marked as running this long without a further report.", 3, 1, 120, "minutes");

    public static readonly TunableDefinition TypeMismatchMajorityPercent = new(
        "tuning.scan.mismatch_majority_percent", "Scanning", "Folder looks like another type at",
        "A folder is flagged as the wrong media type when at least this share of its files look like that other type.", 60, 10, 100, "%");

    public static readonly TunableDefinition TypeMismatchMinorityPercent = new(
        "tuning.scan.mismatch_minority_percent", "Scanning", "…and looks like its own type below",
        "…and no more than this share of its files look like the type it is filed as.", 20, 0, 90, "%");

    public static readonly IReadOnlyList<TunableDefinition> All =
    [
        WatchedPercent, ActiveSessionSeconds, HistorySessionGapSeconds, SamePlaySeconds,
        EnrichmentRetryHours, EnrichmentPauseWaitSeconds, EnrichmentPauseWaitMaxMinutes, EnrichmentInPlaceWaitMinutes, EnrichmentOutageHours, ConfidenceThreshold, FullCreditsDays,
        YearConflictGap, PeopleRecordsPerRun, SeriesRecheckDays, SeriesChecksPerRun, SeriesFailureRetryDays, SeriesFailuresToStop,
        FetchMissingRetryMinutes, ImageCheckValidHours, ImageCheckInvalidMinutes, DeviceScanActiveMinutes,
        TypeMismatchMajorityPercent, TypeMismatchMinorityPercent,
    ];

    private static volatile IReadOnlyDictionary<string, string> _overrides = new Dictionary<string, string>();

    // Tests run in parallel; one can give its own flow of execution its own values without touching the others.
    private static readonly AsyncLocal<IReadOnlyDictionary<string, string>?> _scoped = new();

    private static IReadOnlyDictionary<string, string> Parse(IEnumerable<KeyValuePair<string, string>> rows) =>
        rows.Where(r => r.Key.StartsWith(Prefix, StringComparison.Ordinal))
            .GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.Last().Value);

    /// <summary>Replaces the stored values (every <c>tuning.*</c> row of <c>app_settings</c>).</summary>
    public static void Load(IEnumerable<KeyValuePair<string, string>> rows) => _overrides = Parse(rows);

    /// <summary>Replaces the stored values for the current flow of execution only (tests).</summary>
    public static void LoadForCurrentContext(IEnumerable<KeyValuePair<string, string>> rows) => _scoped.Value = Parse(rows);

    /// <summary>The stored value when it is a number inside the allowed range; otherwise the default.</summary>
    public static double Value(TunableDefinition d) =>
        (_scoped.Value ?? _overrides).TryGetValue(d.Key, out var text) && TryParse(d, text, out var v) ? v : d.Default;

    public static int Int(TunableDefinition d) => (int)Math.Round(Value(d));

    public static TimeSpan Seconds(TunableDefinition d) => TimeSpan.FromSeconds(Value(d));
    public static TimeSpan Minutes(TunableDefinition d) => TimeSpan.FromMinutes(Value(d));
    public static TimeSpan Hours(TunableDefinition d) => TimeSpan.FromHours(Value(d));
    public static TimeSpan Days(TunableDefinition d) => TimeSpan.FromDays(Value(d));

    /// <summary>The share as a fraction (60 -> 0.6).</summary>
    public static double Fraction(TunableDefinition d) => Value(d) / 100.0;

    public static bool TryParse(TunableDefinition d, string? text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
        && !double.IsNaN(value) && value >= d.Min && value <= d.Max;

    public static TunableDefinition? Find(string key) =>
        All.FirstOrDefault(d => string.Equals(d.Key, key, StringComparison.Ordinal));
}
