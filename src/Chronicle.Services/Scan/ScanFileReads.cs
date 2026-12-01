namespace Chronicle.Services.Scan;

/// <summary>
/// Runs a scan's per-file disk reads, a few at a time. Each read blocks its thread, so an unlimited
/// parallel loop keeps taking thread-pool threads for as long as the disk is slow, and everything
/// else in the process (web requests included) waits behind them. The limit is shared by every scan
/// running at once.
/// </summary>
internal static class ScanFileReads
{
    public const int AtOnce = 8;

    private static readonly ParallelOptions Shared = new()
    {
        MaxDegreeOfParallelism = AtOnce,
        TaskScheduler = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, AtOnce).ConcurrentScheduler,
    };

    public static void ForEach(int count, Action<int> read) => Parallel.For(0, count, Shared, read);
}
