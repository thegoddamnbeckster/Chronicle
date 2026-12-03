namespace Chronicle.Plugins;

/// <summary>
/// What Chronicle knows about the call a plugin is in the middle of. It flows with the call (and the work that call starts), so a plugin
/// can read it from anywhere inside a provider method.
/// </summary>
public static class PluginCallContext
{
    private static readonly AsyncLocal<bool> _personStarted = new();

    /// <summary>True when a person asked for this work just now (Run on a task, Refresh on an item). False for scheduled, background and
    /// resumed work. A plugin that needs somebody at the screen (a sign-in window, say) must not ask for them unless this is true.</summary>
    public static bool IsPersonStarted => _personStarted.Value;

    /// <summary>Used by Chronicle: marks everything called until disposal as asked for by a person.</summary>
    public static IDisposable BeginPersonStarted()
    {
        var prior = _personStarted.Value;
        _personStarted.Value = true;
        return new Restore(prior);
    }

    private sealed class Restore(bool prior) : IDisposable
    {
        public void Dispose() => _personStarted.Value = prior;
    }
}
