using Chronicle.Core.Models;
using Chronicle.Data;
using Microsoft.EntityFrameworkCore;

namespace Chronicle.Services.Plugins;

/// <summary>Why an import for a plugin was refused, or who it is for.</summary>
public sealed record ImportUserResolution(int? UserId, string? ErrorCode, string? Message)
{
    public bool Allowed => UserId is not null;
}

/// <summary>
/// Who a plugin's account connection belongs to (docs/plans/2026-12-05-discogs-host-changes.md section 6). A plugin whose manifest declares
/// <c>account_settings</c> holds one person's token: it is bound to the administrator who saved it, and only that person's library is read
/// or written through it. A plugin that declares none behaves as it always has.
/// </summary>
public interface IPluginAccountService
{
    /// <summary>The setting keys the plugin ties to one account; empty when it declares none.</summary>
    IReadOnlyList<string> AccountSettingsOf(string pluginId);

    Task<int?> GetOwnerIdAsync(string pluginId, CancellationToken ct = default);

    /// <summary>Binds the plugin to this user, replacing any earlier owner.</summary>
    Task BindAsync(string pluginId, int userId, CancellationToken ct = default);

    Task UnbindAsync(string pluginId, CancellationToken ct = default);

    /// <summary>Who an import or sync for this plugin is for. A plugin with no account settings: the requester, or the first user when none
    /// is given (a scheduled run), as before. A bound plugin: the owner only; a request from anyone else is refused, and a plugin
    /// nobody has connected is refused with how to connect it.</summary>
    Task<ImportUserResolution> ResolveImportUserAsync(string pluginId, int? requestedUserId, CancellationToken ct = default);
}

public sealed class PluginAccountService(ChronicleDbContext db, IPluginRegistry registry) : IPluginAccountService
{
    public IReadOnlyList<string> AccountSettingsOf(string pluginId) =>
        registry.GetManifest(pluginId)?.AccountSettings?.Where(k => !string.IsNullOrWhiteSpace(k)).ToList() ?? [];

    public Task<int?> GetOwnerIdAsync(string pluginId, CancellationToken ct = default) =>
        db.PluginAccountOwners.AsNoTracking().Where(o => o.PluginId == pluginId).Select(o => (int?)o.UserId).FirstOrDefaultAsync(ct);

    public async Task BindAsync(string pluginId, int userId, CancellationToken ct = default)
    {
        var owner = await db.PluginAccountOwners.FirstOrDefaultAsync(o => o.PluginId == pluginId, ct);
        if (owner is null) db.PluginAccountOwners.Add(new PluginAccountOwner { PluginId = pluginId, UserId = userId, BoundAt = DateTime.UtcNow });
        else if (owner.UserId != userId) { owner.UserId = userId; owner.BoundAt = DateTime.UtcNow; }
        await db.SaveChangesAsync(ct);
    }

    public async Task UnbindAsync(string pluginId, CancellationToken ct = default)
    {
        var owner = await db.PluginAccountOwners.FirstOrDefaultAsync(o => o.PluginId == pluginId, ct);
        if (owner is null) return;
        db.PluginAccountOwners.Remove(owner);
        await db.SaveChangesAsync(ct);
    }

    public async Task<ImportUserResolution> ResolveImportUserAsync(string pluginId, int? requestedUserId, CancellationToken ct = default)
    {
        if (AccountSettingsOf(pluginId).Count == 0)
        {
            var user = requestedUserId ?? await db.Users.OrderBy(u => u.Id).Select(u => (int?)u.Id).FirstOrDefaultAsync(ct);
            return new ImportUserResolution(user, user is null ? "NO_USERS" : null, user is null ? "There are no users yet." : null);
        }

        var ownerId = await GetOwnerIdAsync(pluginId, ct);
        if (ownerId is null)
            return new ImportUserResolution(null, "ACCOUNT_NOT_CONNECTED",
                "Nobody has connected this plugin's account yet. An administrator connects theirs in the plugin's settings (enter the token, save, or press \"This is my account\").");
        if (requestedUserId is { } requested && requested != ownerId)
            return new ImportUserResolution(null, "NOT_ACCOUNT_OWNER", "This plugin's account belongs to another user; only they can import with it.");

        var active = await db.Users.AsNoTracking().Where(u => u.Id == ownerId).Select(u => (bool?)u.IsActive).FirstOrDefaultAsync(ct);
        if (active is null) return new ImportUserResolution(null, "ACCOUNT_NOT_CONNECTED", "The account's owner no longer exists; connect it again.");
        if (active == false) return new ImportUserResolution(null, "OWNER_DEACTIVATED", "The account's owner is deactivated.");
        return new ImportUserResolution(ownerId, null, null);
    }
}
