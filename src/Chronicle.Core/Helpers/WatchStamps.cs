namespace Chronicle.Core.Helpers;

public static class WatchStamps
{
    /// <summary>The later of two optional instants; null when neither is set.</summary>
    public static DateTime? Latest(DateTime? a, DateTime? b) => a is null ? b : b is null || a >= b ? a : b;
}
