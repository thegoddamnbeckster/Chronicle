namespace Chronicle.Core.Models;

/// <summary>
/// The one person a plugin's account connection belongs to (see docs/plans/2026-12-05-discogs-host-changes.md section 6). A plugin that
/// declares <c>account_settings</c> in its manifest holds a personal token; whatever it reads or writes is that person's, so the
/// administrator who saved the token is bound here. Deleting the user unbinds the plugin.
/// </summary>
public class PluginAccountOwner
{
    public int      Id       { get; set; }
    public string   PluginId { get; set; } = string.Empty;
    public int      UserId   { get; set; }
    public User?    User     { get; set; }
    public DateTime BoundAt  { get; set; }
}
