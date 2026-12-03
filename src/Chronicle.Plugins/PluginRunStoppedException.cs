namespace Chronicle.Plugins;

/// <summary>
/// Thrown by a plugin when no further item can be worked on in this run for a reason that is not the item's: a person is needed and is not
/// there, or declined. Chronicle ends the plugin's run, leaves the items as they were (not failed, not counted as a retry) and does not
/// try again on its own. The message is shown to whoever started the work.
/// </summary>
public class PluginRunStoppedException(string pluginId, string message) : Exception(message)
{
    /// <summary>The Chronicle plugin ID (e.g. "chronicle.plugin.tmdb").</summary>
    public string PluginId { get; } = pluginId;
}
