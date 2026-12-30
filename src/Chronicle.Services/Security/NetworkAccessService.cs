using System.Net;
using System.Text.Json;
using Chronicle.Core.Models;
using Chronicle.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace Chronicle.Services.Security;

/// <summary>Loads and saves the network access rules. They are compiled once and refreshed every 30 seconds, so a changed
/// network or host name is picked up without a restart.</summary>
public sealed class NetworkAccessService(IServiceScopeFactory scopes)
{
    public const string SettingKey = "network_access.config";
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly bool InContainer = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (NetworkAccessRules Rules, DateTime At)? _cached;

    public async Task<NetworkAccessRules> GetRulesAsync(CancellationToken ct = default)
    {
        if (_cached is { } fresh && DateTime.UtcNow - fresh.At < Lifetime) return fresh.Rules;
        await _gate.WaitAsync(ct);
        try
        {
            if (_cached is { } again && DateTime.UtcNow - again.At < Lifetime) return again.Rules;
            NetworkAccessRules rules;
            try
            {
                rules = await CompileAsync(await GetConfigAsync(ct), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A busy or unreadable database must not open or close the door: keep what was in force.
                Log.Warning(ex, "Network access rules could not be loaded; keeping the previous ones");
                rules = _cached?.Rules ?? await CompileAsync(NetworkAccessConfig.Default(InContainer), ct);
            }
            _cached = (rules, DateTime.UtcNow);
            return rules;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<NetworkAccessConfig> GetConfigAsync(CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
        var value = await db.AppSettings.AsNoTracking().Where(s => s.Key == SettingKey).Select(s => s.Value).FirstOrDefaultAsync(ct);
        return value is null ? NetworkAccessConfig.Default(InContainer)
            : JsonSerializer.Deserialize<NetworkAccessConfig>(value, Json) ?? NetworkAccessConfig.Default(InContainer);
    }

    public async Task SaveAsync(NetworkAccessConfig config, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
        var row = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == SettingKey, ct);
        if (row is null) db.AppSettings.Add(row = new AppSetting { Key = SettingKey });
        row.Value = JsonSerializer.Serialize(config, Json);
        await db.SaveChangesAsync(ct);
        _cached = null;
    }

    public static async Task<NetworkAccessRules> CompileAsync(NetworkAccessConfig config, CancellationToken ct = default)
    {
        // Host names are looked up first, so matching a request never waits on the network.
        var names = config.Allowed.Concat(config.Blocked).Concat(config.Proxies)
            .Select(e => e.Trim()).Where(e => e.Any(char.IsLetter) && !e.Contains(':') && !e.Contains('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var addresses = new Dictionary<string, IReadOnlyList<IPAddress>>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names.Where(n => n.ToLowerInvariant() is not ("any" or "local" or "private")))
        {
            try
            {
                addresses[name] = await Dns.GetHostAddressesAsync(name, ct).WaitAsync(TimeSpan.FromSeconds(3), ct);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or TimeoutException or ArgumentException)
            {
                Log.Warning("Network access: the name {Name} could not be looked up, so it matches nothing for now", name);
            }
        }
        var (networks, own) = NetworkAccessRules.ThisComputer();
        return NetworkAccessRules.Compile(config, networks, own, n => addresses.GetValueOrDefault(n) ?? []);
    }
}
