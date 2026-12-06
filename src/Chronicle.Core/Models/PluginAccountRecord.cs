namespace Chronicle.Core.Models;

/// <summary>
/// One part of a person's account at a service (profile, folders, lists, ...), as the plugin reported it, kept for the bound user only. A new row
/// is written only when the part changed; the newest row per (plugin, user, section) is the current one.
/// </summary>
public class PluginAccountRecord
{
    public int      Id          { get; set; }
    public string   PluginId    { get; set; } = string.Empty;
    public int      UserId      { get; set; }
    public User?    User        { get; set; }
    public string   Section     { get; set; } = string.Empty;
    /// <summary>gzip of the section's JSON.</summary>
    public byte[]   Content     { get; set; } = [];
    public string   ContentHash { get; set; } = string.Empty;
    public DateTime FetchedAt   { get; set; }
}
