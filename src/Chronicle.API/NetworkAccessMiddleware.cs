using System.Collections.Concurrent;
using System.Net;
using Chronicle.Services.Security;
using Serilog;

namespace Chronicle.API;

/// <summary>
/// Refuses addresses the network access rules do not allow. It runs before forwarded headers are applied, because it
/// decides for itself which X-Forwarded-For entries to believe. <c>Security:NetworkAccessDisabled=true</c> turns it off
/// for an administrator who has locked themselves out.
/// </summary>
public sealed class NetworkAccessMiddleware(RequestDelegate next, NetworkAccessService access, IConfiguration configuration)
{
    private readonly bool _disabled = configuration.GetValue<bool>("Security:NetworkAccessDisabled");
    private readonly ConcurrentDictionary<IPAddress, DateTime> _logged = new();

    public async Task InvokeAsync(HttpContext context)
    {
        // Only an in-process call has no peer address.
        if (!_disabled && context.Connection.RemoteIpAddress is { } peer)
        {
            var rules = await access.GetRulesAsync(context.RequestAborted);
            var forwardedFor = context.Request.Headers["X-Forwarded-For"].ToString();
            var client = rules.ClientAddress(peer, forwardedFor);
            if (!rules.IsAllowed(client))
            {
                LogRefusal(client);
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    success = false,
                    error = new
                    {
                        code = "NETWORK_NOT_ALLOWED",
                        message = $"This device's address ({client}) is not allowed to connect to Chronicle.",
                    },
                });
                return;
            }
        }
        // Kept as it arrived: the forwarded-headers step rewrites both.
        context.Items[CallerKey] = (context.Connection.RemoteIpAddress, context.Request.Headers["X-Forwarded-For"].ToString());
        await next(context);
    }

    /// <summary>The connection's peer address and X-Forwarded-For header, before anything rewrote them.</summary>
    public const string CallerKey = "NetworkAccess.Caller";

    private void LogRefusal(IPAddress client)
    {
        var now = DateTime.UtcNow;
        if (_logged.TryGetValue(client, out var last) && now - last < TimeSpan.FromMinutes(10)) return;
        if (_logged.Count > 1000) _logged.Clear();
        _logged[client] = now;
        Log.Warning("Network access: refused a connection from {Address}", client);
    }
}
