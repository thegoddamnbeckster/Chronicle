using Chronicle.API.DTOs;
using Chronicle.Services.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Chronicle.API.Controllers;

[ApiController]
[Route("api/v1/settings/network-access")]
[Authorize(Roles = "Admin")]
public class NetworkAccessController(NetworkAccessService access, IConfiguration configuration) : ControllerBase
{
    private const int MaxEntries = 500;

    public sealed record NetworkAccessInput(List<string>? Allowed, List<string>? Blocked, List<string>? Proxies);

    public sealed record NetworkAccessDto(IReadOnlyList<string> Allowed, IReadOnlyList<string> Blocked, IReadOnlyList<string> Proxies,
        string? YourAddress, IReadOnlyList<string> LocalNetworks, bool Disabled);

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct) =>
        Ok(ApiResponse<NetworkAccessDto>.Ok(await DescribeAsync(await access.GetConfigAsync(ct), ct)));

    [HttpPut]
    public async Task<IActionResult> Put([FromBody] NetworkAccessInput input, CancellationToken ct)
    {
        static List<string> Clean(List<string>? entries) => (entries ?? [])
            .Select(e => (e ?? "").Trim()).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var config = new NetworkAccessConfig(Clean(input.Allowed), Clean(input.Blocked), Clean(input.Proxies));
        var all = config.Allowed.Concat(config.Blocked).Concat(config.Proxies).ToList();
        if (all.Count > MaxEntries || all.Any(e => e.Length > 253))
            return BadRequest(ApiResponse<object>.Fail("INVALID_ENTRY", $"At most {MaxEntries} entries of 253 characters each."));
        if (all.Select(NetworkAccessRules.Problem).FirstOrDefault(p => p is not null) is { } problem)
            return BadRequest(ApiResponse<object>.Fail("INVALID_ENTRY", problem));

        var rules = await NetworkAccessService.CompileAsync(config, ct);
        if (Caller(rules) is { } you && !rules.IsAllowed(you))
            return BadRequest(ApiResponse<object>.Fail("WOULD_LOCK_OUT", $"Not saved: these rules would block your own address ({you})."));

        await access.SaveAsync(config, ct);
        return Ok(ApiResponse<NetworkAccessDto>.Ok(await DescribeAsync(config, ct)));
    }

    private async Task<NetworkAccessDto> DescribeAsync(NetworkAccessConfig config, CancellationToken ct)
    {
        var (networks, _) = NetworkAccessRules.ThisComputer();
        return new NetworkAccessDto(config.Allowed, config.Blocked, config.Proxies, Caller(await access.GetRulesAsync(ct))?.ToString(),
            networks.Select(n => n.ToString()).ToList(), configuration.GetValue<bool>("Security:NetworkAccessDisabled"));
    }

    /// <summary>The caller's address as these rules see it, from the connection as it arrived.</summary>
    private System.Net.IPAddress? Caller(NetworkAccessRules rules) =>
        HttpContext.Items[NetworkAccessMiddleware.CallerKey] is (System.Net.IPAddress peer, string forwardedFor)
            ? rules.ClientAddress(peer, forwardedFor)
            : null;
}
