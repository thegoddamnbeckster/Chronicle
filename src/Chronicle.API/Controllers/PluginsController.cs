using System.IO.Compression;
using System.Text.Json;
using Chronicle.API.DTOs;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using Chronicle.Services;
using Chronicle.Services.Plugins;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using Svg.Skia;

namespace Chronicle.API.Controllers;

[ApiController]
[Route("api/v1/plugins")]
[Authorize]
public class PluginsController : ControllerBase
{
    private readonly IPluginService                _pluginService;
    private readonly IPluginRegistry               _registry;
    private readonly IPluginSettingsProtector      _protector;
    private readonly IHttpClientFactory            _httpClientFactory;
    private readonly PluginCatalogService          _catalogService;
    private readonly IPluginCatalogSource          _catalogSource;
    private readonly IMemoryCache                  _cache;
    private readonly IWebHostEnvironment           _environment;
    private readonly ILogger<PluginsController>    _logger;

    // ── Icon proxy constants ───────────────────────────────────────────────────

    /// <summary>Maximum permitted favicon file size (100 KB).</summary>
    private const int MaxIconBytes = 100 * 1024;

    /// <summary>Icon fetch rules: https only, 100 KB, and SVG allowed in addition to the raster set
    /// (it is rasterised to PNG below, so a browser never receives markup).</summary>
    private static readonly Helpers.SafeImageFetcher.FetchOptions IconFetchOptions = new(
        MaxIconBytes, HttpsOnly: true,
        ExtraContentTypes: ["image/svg+xml", "image/x-icon", "image/vnd.microsoft.icon"]);

    /// <summary>Maximum edge length (px) when rasterising an SVG favicon.</summary>
    private const int SvgRenderSize = 64;

    /// <summary>How long to cache a fetched favicon before re-fetching.</summary>
    private static readonly TimeSpan IconCacheDuration = TimeSpan.FromHours(24);

    /// <summary>How long a failed image fetch is remembered before the source is tried again.</summary>
    private static readonly TimeSpan FailedFetchCacheDuration = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Magic byte signatures for permitted raster image formats.
    /// Used as a second validation layer after the Content-Type check.
    /// </summary>
    private static readonly (byte[] Magic, string Name)[] ImageMagicBytes =
    [
        ([ 0xFF, 0xD8, 0xFF ],              "JPEG"),
        ([ 0x89, 0x50, 0x4E, 0x47 ],       "PNG"),   // PNG
        ([ 0x47, 0x49, 0x46, 0x38 ],       "GIF"),   // GIF8
        ([ 0x00, 0x00, 0x01, 0x00 ],       "ICO"),   // ICO
        ([ 0x52, 0x49, 0x46, 0x46 ],       "WEBP"),  // RIFF (WebP)
    ];

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IPluginAccountService _accounts;

    /// <summary>What another administrator sees in place of a personal account setting; saving it back changes nothing.</summary>
    internal const string AccountMask = "********";

    private int? CurrentUserId => int.TryParse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var uid) ? uid : null;

    public PluginsController(
        IPluginService pluginService,
        IPluginRegistry registry,
        IPluginSettingsProtector protector,
        IHttpClientFactory httpClientFactory,
        PluginCatalogService catalogService,
        IPluginCatalogSource catalogSource,
        IMemoryCache cache,
        IWebHostEnvironment environment,
        ILogger<PluginsController> logger,
        IServiceScopeFactory scopeFactory,
        IPluginAccountService accounts)
    {
        _accounts          = accounts;
        _pluginService     = pluginService;
        _registry          = registry;
        _protector         = protector;
        _httpClientFactory = httpClientFactory;
        _catalogService    = catalogService;
        _catalogSource     = catalogSource;
        _cache             = cache;
        _environment       = environment;
        _logger            = logger;
        _scopeFactory      = scopeFactory;
    }

    // ── GET /api/v1/plugins/auth-failures ────────────────────────────────────

    /// <summary>
    /// Returns the enabled plugins that have at least one enrichment row in the
    /// <see cref="EnrichmentStatus.AuthFailed"/> state, with what the plugin said about its latest failure.
    /// Used by the frontend to surface a sign-in alert with a link to Settings → Plugins. A disabled plugin
    /// cannot sign in or retry, so it raises no alert.
    /// </summary>
    [HttpGet("auth-failures")]
    public async Task<IActionResult> GetAuthFailures(CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        await using var db    = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();

        // One existence probe per installed plugin, each an index seek on (PluginId, Status). The old "distinct plugin ids of all
        // AuthFailed rows" had to walk the whole 1.5M-row index (~0.55 s per call, and the page asks every few seconds).
        var allPlugins = await _pluginService.GetAllPluginsAsync();
        var results = new List<object>();
        foreach (var plugin in allPlugins)
        {
            if (!plugin.IsEnabled)
                continue;
            var latest = await db.MediaEnrichments
                .Where(e => e.PluginId == plugin.PluginId && e.Status == EnrichmentStatus.AuthFailed)
                .OrderByDescending(e => e.LastAttemptedAt)
                .Select(e => new { e.ErrorMessage })
                .FirstOrDefaultAsync(ct);
            if (latest is null)
                continue;
            results.Add(new { pluginId = plugin.PluginId, pluginName = plugin.Name ?? plugin.PluginId, dbId = (int?)plugin.Id, message = latest.ErrorMessage });
        }

        return Ok(new { success = true, data = results });
    }

    // ── GET /api/v1/plugins ───────────────────────────────────────────────────

    /// <summary>Lists all installed plugins.</summary>
    [HttpGet]
    public async Task<IActionResult> GetPlugins()
    {
        var plugins = await _pluginService.GetAllPluginsAsync();
        var dtos = plugins.Select(ToDto).ToList();
        return Ok(ApiResponse<List<PluginDto>>.Ok(dtos));
    }

    // ── GET /api/v1/plugins/{id} ──────────────────────────────────────────────

    /// <summary>Gets a single installed plugin by its database id.</summary>
    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetPlugin(int id)
    {
        var plugin = await _pluginService.GetPluginAsync(id);
        if (plugin is null)
            return NotFound(ApiResponse<PluginDto>.Fail("PLUGIN_NOT_FOUND", "Plugin not found."));
        return Ok(ApiResponse<PluginDto>.Ok(ToDto(plugin)));
    }

    // ── GET /api/v1/plugins/{id}/icon ─────────────────────────────────────────

    /// <summary>
    /// Secure favicon proxy: fetches, converts if necessary, validates, caches,
    /// and serves the plugin's icon from the URL declared in its manifest.json.
    ///
    /// Security measures:
    ///   1. The icon URL comes ONLY from the plugin's manifest (not user input).
    ///   2. SVG is accepted but converted to PNG server-side before caching —
    ///      the browser never receives raw SVG (which can embed JavaScript).
    ///   3. Raster images are validated against magic bytes to confirm the binary
    ///      matches its declared Content-Type.
    ///   4. File size is capped at 100 KB (raw download).
    ///   5. Result is cached for 24 h — the browser never contacts the external site.
    ///   6. Only HTTPS URLs are accepted (enforced via Uri.Scheme check).
    ///      Exception: data: URIs are allowed — they contain no external dependency.
    /// </summary>
    // Favicons are not sensitive — allow unauthenticated access so <img> tags work.
    [HttpGet("{id:int}/icon")]
    [Authorize(Policy = Chronicle.API.Authentication.AuthPolicies.ImageRead)] // <img> tag: session header or session cookie
    public async Task<IActionResult> GetPluginIcon(int id, CancellationToken ct)
    {
        // Resolve iconUrl from the in-memory registry (not user-supplied input)
        var loaded = _registry.GetLoadedPlugins().FirstOrDefault(lp => lp.DbId == id);
        var iconUrl = loaded?.Manifest.IconUrl;

        if (string.IsNullOrWhiteSpace(iconUrl))
            return NotFound();

        return await ServeImageAsync($"plugin_icon:{id}", iconUrl, ct);
    }

    // ── GET /api/v1/plugins/{id}/rating-logo ──────────────────────────────────

    /// <summary>
    /// The logo a plugin's manifest declares for one of its score sources (<c>rating_sources[].logo_url</c>), served through the same
    /// filtered fetch, SVG-to-PNG conversion and cache as the plugin icon, so the browser never contacts the source's site and a
    /// blocked or offline source cannot break the page. The address comes only from the loaded manifest, never from the request.
    /// </summary>
    [HttpGet("{id:int}/rating-logo")]
    [Authorize(Policy = Chronicle.API.Authentication.AuthPolicies.ImageRead)]
    public async Task<IActionResult> GetRatingLogo(int id, [FromQuery] string key, [FromQuery] string? variant, CancellationToken ct)
    {
        var sources = _registry.GetLoadedPlugins().FirstOrDefault(lp => lp.DbId == id)?.Manifest.RatingSources;
        var source = sources?.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase)
                                               && string.Equals(s.Variant ?? "", variant ?? "", StringComparison.OrdinalIgnoreCase))
                  ?? sources?.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(s.Variant));
        if (string.IsNullOrWhiteSpace(source?.LogoUrl)) return NotFound();
        return await ServeImageAsync($"rating_logo:{id}:{key}:{variant}", source.LogoUrl, ct);
    }

    /// <summary>Fetches (or decodes), validates, converts if SVG, caches and serves one remote or data: image; see <see cref="GetPluginIcon"/>.</summary>
    private async Task<IActionResult> ServeImageAsync(string cachePrefix, string iconUrl, CancellationToken ct)
    {
        // data: URIs are self-contained — decode and serve without any external fetch.
        if (iconUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return ServeDataUri(cachePrefix, iconUrl);

        // https only (the fetcher also enforces this, including across redirects)
        if (!Uri.TryCreate(iconUrl, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }

        var cacheKey = $"{cachePrefix}:{iconUrl}";

        // Return cached bytes if available
        if (_cache.TryGetValue(cacheKey, out (byte[] Data, string ContentType) cached))
            return File(cached.Data, cached.ContentType);

        // A source that refused or could not be reached is not asked again for a few minutes: without this every page view that shows
        // the image would repeat the outbound request and wait for it.
        var failKey = cacheKey + ":failed";
        if (_cache.TryGetValue(failKey, out _)) return NotFound();

        // Fetch through the shared filtered fetcher: it refuses private, loopback and cloud-metadata
        // destinations (also on redirects and after DNS), non-image content and oversize bodies. The
        // URL comes from a plugin manifest, which is vetted, but a compromised or careless manifest
        // must not be able to aim the server at its own network.
        byte[] rawBytes;
        string rawContentType;
        var fetched = await Helpers.SafeImageFetcher.Default.FetchAsync(iconUrl, ct, IconFetchOptions);
        switch (fetched.Status)
        {
            case Helpers.SafeImageFetcher.FetchStatus.Ok:
                rawBytes = fetched.Bytes!;
                rawContentType = fetched.ContentType!;
                break;
            case Helpers.SafeImageFetcher.FetchStatus.UnsupportedType:
                _cache.Set(failKey, true, FailedFetchCacheDuration);
                return StatusCode(415, ApiResponse<object>.Fail(
                    "INVALID_ICON_TYPE", "Remote server returned an unsupported content type for the plugin icon."));
            case Helpers.SafeImageFetcher.FetchStatus.TooLarge:
                _cache.Set(failKey, true, FailedFetchCacheDuration);
                return StatusCode(502, ApiResponse<object>.Fail(
                    "ICON_TOO_LARGE", $"Plugin icon exceeds the {MaxIconBytes / 1024} KB limit."));
            default:
                _cache.Set(failKey, true, FailedFetchCacheDuration);
                return NotFound();
        }

        // If SVG: rasterise to PNG so the browser never receives executable markup.
        // The converted PNG is what gets cached and returned.
        byte[] bytes;
        string contentType;

        if (rawContentType.StartsWith("image/svg", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                bytes       = RasteriseSvgToPng(rawBytes, SvgRenderSize);
                contentType = "image/png";
            }
            catch (Exception)
            {
                return StatusCode(502, ApiResponse<object>.Fail(
                    "ICON_CONVERT_FAILED",
                    "SVG icon could not be rasterised to PNG."));
            }
        }
        else
        {
            bytes       = rawBytes;
            contentType = rawContentType;

            // Validate magic bytes — rejects raster files that lie about their Content-Type
            if (!HasValidImageMagic(bytes))
            {
                return StatusCode(415, ApiResponse<object>.Fail(
                    "INVALID_ICON_CONTENT",
                    "Plugin icon binary does not match any permitted image format."));
            }
        }

        // Cache and return
        _cache.Set(cacheKey, (bytes, contentType),
            new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = IconCacheDuration });

        return File(bytes, contentType);
    }

    /// <summary>
    /// Decodes a <c>data:</c> URI and serves the embedded bytes, rasterising SVG to PNG.
    /// Format: <c>data:[&lt;mediatype&gt;][;base64],&lt;data&gt;</c>
    /// </summary>
    private IActionResult ServeDataUri(string cachePrefix, string dataUri)
    {
        var cacheKey = $"{cachePrefix}:data";
        if (_cache.TryGetValue(cacheKey, out (byte[] Data, string ContentType) cached))
            return File(cached.Data, cached.ContentType);

        var commaIdx = dataUri.IndexOf(',');
        if (commaIdx < 0) return NotFound();

        var header  = dataUri[5..commaIdx];  // everything between "data:" and ","
        var payload = dataUri[(commaIdx + 1)..];

        string mediaType;
        byte[] rawBytes;

        if (header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
        {
            mediaType = header[..^7];  // strip ";base64"
            try   { rawBytes = Convert.FromBase64String(payload); }
            catch { return NotFound(); }
        }
        else
        {
            mediaType = header;
            rawBytes  = System.Text.Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload));
        }

        byte[] bytes;
        string contentType;

        if (mediaType.StartsWith("image/svg", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                bytes       = RasteriseSvgToPng(rawBytes, SvgRenderSize);
                contentType = "image/png";
            }
            catch { return StatusCode(502); }
        }
        else
        {
            if (!HasValidImageMagic(rawBytes)) return StatusCode(415);
            bytes       = rawBytes;
            contentType = mediaType;
        }

        _cache.Set(cacheKey, (bytes, contentType),
            new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = IconCacheDuration });

        return File(bytes, contentType);
    }

    /// <summary>
    /// Rasterises an SVG document to a PNG byte array.
    /// The output is scaled to fit within <paramref name="maxEdgePx"/> × <paramref name="maxEdgePx"/>
    /// while preserving the aspect ratio.  Falls back to that square size when the SVG
    /// declares zero or negative dimensions.
    /// </summary>
    private static byte[] RasteriseSvgToPng(byte[] svgBytes, int maxEdgePx)
    {
        using var stream = new MemoryStream(svgBytes);
        using var svg    = new SKSvg();

        var picture = svg.Load(stream)
            ?? throw new InvalidOperationException("SVG could not be parsed.");

        var src    = picture.CullRect;
        var srcW   = src.Width  > 0 ? src.Width  : maxEdgePx;
        var srcH   = src.Height > 0 ? src.Height : maxEdgePx;

        // Scale down if either dimension exceeds maxEdgePx; never scale up.
        var scale  = Math.Min(1f, maxEdgePx / Math.Max(srcW, srcH));
        var dstW   = Math.Max(1, (int)(srcW * scale));
        var dstH   = Math.Max(1, (int)(srcH * scale));

        using var surface = SKSurface.Create(new SKImageInfo(dstW, dstH));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        if (Math.Abs(scale - 1f) > 0.0001f)
            canvas.Scale(scale, scale);

        canvas.DrawPicture(picture);
        canvas.Flush();

        using var image = surface.Snapshot();
        using var data  = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    // ── POST /api/v1/plugins ──────────────────────────────────────────────────

    /// <summary>
    /// Installs a plugin from a DLL path on the server's filesystem.
    /// Admin only.
    /// </summary>
    [HttpPost]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> InstallPlugin([FromBody] InstallPluginRequest request)
    {
        try
        {
            var plugin = await _pluginService.InstallPluginAsync(request.DllPath);
            return Ok(ApiResponse<PluginDto>.Ok(ToDto(plugin)));
        }
        catch (PluginNotAllowedException ex)
        {
            _logger.LogWarning("PLUGIN install refused for {DllPath}: {Reason}", request.DllPath, ex.Message);
            return StatusCode(403, ApiResponse<PluginDto>.Fail("PLUGIN_NOT_ALLOWED", ex.Message));
        }
        catch (FileNotFoundException ex)
        {
            return BadRequest(ApiResponse<PluginDto>.Fail("DLL_NOT_FOUND", ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(ApiResponse<PluginDto>.Fail("ALREADY_INSTALLED", ex.Message));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error installing plugin from {DllPath}", request.DllPath);
            return StatusCode(500, ApiResponse<PluginDto>.Fail("INSTALL_FAILED", ex.Message));
        }
    }

    // ── GET /api/v1/plugins/{id}/settings ─────────────────────────────────────

    /// <summary>Returns the current saved settings for a plugin (Admin only).</summary>
    [HttpGet("{id:int}/settings")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetSettings(int id)
    {
        var plugin = await _pluginService.GetPluginAsync(id);
        if (plugin is null)
            return NotFound(ApiResponse<object>.Fail("PLUGIN_NOT_FOUND", "Plugin not found."));

        var plainJson = _protector.Unprotect(plugin.SettingsJson);
        var settings = JsonSerializer.Deserialize<Dictionary<string, string>>(plainJson) ?? new();

        // A personal account's token is its owner's: another administrator sees that it is set, never the value.
        var accountKeys = _accounts.AccountSettingsOf(plugin.PluginId);
        if (accountKeys.Count > 0 && await _accounts.GetOwnerIdAsync(plugin.PluginId) != CurrentUserId)
            foreach (var key in accountKeys.Where(k => settings.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v)))
                settings[key] = AccountMask;

        return Ok(ApiResponse<object>.Ok(settings));
    }

    // ── PUT /api/v1/plugins/{id}/settings ─────────────────────────────────────

    /// <summary>Updates the settings for a plugin.</summary>
    [HttpPut("{id:int}/settings")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> UpdateSettings(int id, [FromBody] UpdatePluginSettingsRequest request)
    {
        try
        {
            var plugin = await _pluginService.GetPluginAsync(id);
            var settings = request.Settings;
            var accountKeys = plugin is null ? [] : _accounts.AccountSettingsOf(plugin.PluginId);
            var savedByOwner = false;
            if (plugin is not null && accountKeys.Count > 0)
            {
                // The mask means "unchanged": put back what is stored. Anything else submitted for an account setting is the caller
                // saving it, and the caller is then who the account belongs to.
                var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(_protector.Unprotect(plugin.SettingsJson)) ?? new();
                settings = new Dictionary<string, string>(settings);
                foreach (var key in accountKeys.Where(settings.ContainsKey))
                {
                    if (settings[key] == AccountMask) settings[key] = stored.GetValueOrDefault(key, string.Empty);
                    else savedByOwner |= !string.IsNullOrEmpty(settings[key]);
                }
            }

            await _pluginService.UpdateSettingsAsync(id, settings);

            if (plugin is not null && accountKeys.Count > 0)
            {
                var anySet = accountKeys.Any(k => settings.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v));
                if (!anySet) await _accounts.UnbindAsync(plugin.PluginId);
                else if (savedByOwner && CurrentUserId is { } me) await _accounts.BindAsync(plugin.PluginId, me);
            }
            return Ok(ApiResponse<object>.Ok(new { }));
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(ApiResponse<object>.Fail("PLUGIN_NOT_FOUND", ex.Message));
        }
    }

    // ── GET /api/v1/plugins/{id}/account ──────────────────────────────────────

    /// <summary>The account a plugin holds for its owner (profile, folders, lists ...), each section as last reported. Only the bound user may read it:
    /// to anyone else, an administrator included, the plugin simply has no account.</summary>
    [HttpGet("{id:int}/account")]
    public async Task<IActionResult> GetAccount(int id, CancellationToken ct)
    {
        var plugin = await _pluginService.GetPluginAsync(id);
        if (plugin is null || CurrentUserId is not { } me || await _accounts.GetOwnerIdAsync(plugin.PluginId, ct) != me)
            return NotFound(ApiResponse<object>.Fail("ACCOUNT_NOT_FOUND", "This plugin has no account for you."));

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
        var rows = await db.PluginAccountRecords.AsNoTracking().Where(r => r.PluginId == plugin.PluginId && r.UserId == me).ToListAsync(ct);
        var sections = rows.GroupBy(r => r.Section).Select(g => g.OrderByDescending(r => r.FetchedAt).ThenByDescending(r => r.Id).First())
            .OrderBy(r => r.Section)
            .Select(r =>
            {
                JsonElement? content = null;
                try { using var doc = JsonDocument.Parse(Chronicle.Services.ProviderRecords.ProviderRecordStore.Decompress(r.Content)); content = doc.RootElement.Clone(); }
                catch (JsonException) { }
                return new { section = r.Section, fetchedAt = r.FetchedAt, content };
            }).ToList();
        return Ok(ApiResponse<object>.Ok(new { sections }));
    }

    // ── GET /api/v1/plugins/{id}/account-owner ───────────────────────────────

    /// <summary>Whose account a plugin is connected as: nobody, the caller, or another user (named, so an administrator knows whom to ask).</summary>
    [HttpGet("{id:int}/account-owner")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetAccountOwner(int id, CancellationToken ct)
    {
        var plugin = await _pluginService.GetPluginAsync(id);
        if (plugin is null) return NotFound(ApiResponse<object>.Fail("PLUGIN_NOT_FOUND", "Plugin not found."));
        var ownerId = await _accounts.GetOwnerIdAsync(plugin.PluginId, ct);
        string? name = null;
        if (ownerId is { } oid)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
            name = await db.Users.AsNoTracking().Where(u => u.Id == oid).Select(u => u.Username).FirstOrDefaultAsync(ct);
        }
        return Ok(ApiResponse<object>.Ok(new { declared = _accounts.AccountSettingsOf(plugin.PluginId).Count > 0, ownerUserId = ownerId, ownerName = name, isMe = ownerId is not null && ownerId == CurrentUserId }));
    }

    // ── POST /api/v1/plugins/{id}/account-owner ───────────────────────────────

    /// <summary>"This is my account": binds a plugin whose account setting is already saved to the caller (Admin only).</summary>
    [HttpPost("{id:int}/account-owner")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ClaimAccount(int id)
    {
        var plugin = await _pluginService.GetPluginAsync(id);
        if (plugin is null)
            return NotFound(ApiResponse<object>.Fail("PLUGIN_NOT_FOUND", "Plugin not found."));
        var accountKeys = _accounts.AccountSettingsOf(plugin.PluginId);
        if (accountKeys.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("NO_ACCOUNT", "This plugin does not hold a personal account."));
        var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(_protector.Unprotect(plugin.SettingsJson)) ?? new();
        if (!accountKeys.Any(k => stored.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v)))
            return BadRequest(ApiResponse<object>.Fail("ACCOUNT_NOT_SET", "Enter and save the account's token first."));
        if (CurrentUserId is not { } me) return Unauthorized();
        await _accounts.BindAsync(plugin.PluginId, me);
        return Ok(ApiResponse<object>.Ok(new { }));
    }

    // ── POST /api/v1/plugins/{id}/enable ──────────────────────────────────────

    /// <summary>Enables an installed plugin.</summary>
    [HttpPost("{id:int}/enable")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> EnablePlugin(int id)
    {
        try
        {
            await _pluginService.EnablePluginAsync(id);
            return Ok(ApiResponse<object>.Ok(new { }));
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(ApiResponse<object>.Fail("PLUGIN_NOT_FOUND", ex.Message));
        }
    }

    // ── POST /api/v1/plugins/{id}/disable ─────────────────────────────────────

    /// <summary>Disables a plugin (unloads from memory, keeps database record).</summary>
    [HttpPost("{id:int}/disable")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DisablePlugin(int id)
    {
        try
        {
            await _pluginService.DisablePluginAsync(id);
            return Ok(ApiResponse<object>.Ok(new { }));
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(ApiResponse<object>.Fail("PLUGIN_NOT_FOUND", ex.Message));
        }
    }

    // ── POST /api/v1/plugins/{pluginId}/unload ────────────────────────────────

    /// <summary>
    /// Unloads the plugin assembly from memory, releasing the file lock on its DLL.
    /// Does NOT change the enabled/disabled state in the database.
    /// Call this before overwriting the DLL on disk during a hot deploy, then call /reload.
    /// </summary>
    [HttpPost("{pluginId}/unload")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> UnloadPlugin(string pluginId)
    {
        var wasLoaded = await _pluginService.UnloadFromRegistryAsync(pluginId);
        var status = wasLoaded ? "unloaded" : "already_unloaded";
        return Ok(ApiResponse<object>.Ok(new { pluginId, status }));
    }

    // ── POST /api/v1/plugins/{pluginId}/reload ────────────────────────────────

    /// <summary>
    /// Reloads the plugin from its DLL path on disk without restarting the API.
    /// Safe to call after /unload once the new DLL has been copied into place.
    /// </summary>
    [HttpPost("{pluginId}/reload")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ReloadPlugin(string pluginId, CancellationToken ct)
    {
        try
        {
            await _pluginService.ReloadPluginAsync(pluginId, ct);
            return Ok(ApiResponse<object>.Ok(new { pluginId, status = "reloaded" }));
        }
        catch (PluginNotAllowedException ex)
        {
            return StatusCode(409, ApiResponse<object>.Fail("PLUGIN_INTEGRITY", ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ApiResponse<object>.Fail("RELOAD_FAILED", ex.Message));
        }
        catch (FileNotFoundException ex)
        {
            return NotFound(ApiResponse<object>.Fail("DLL_NOT_FOUND", ex.Message));
        }
    }

    // ── POST /api/v1/plugins/{pluginId}/accept-files ──────────────────────────

    /// <summary>
    /// Approves the plugin's files as they are on disk now (the administrator made the change, e.g. a hand-copied
    /// build) and loads the plugin if it was blocked.
    /// </summary>
    [HttpPost("{pluginId}/accept-files")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> AcceptFiles(string pluginId, CancellationToken ct)
    {
        try
        {
            await _pluginService.AcceptCurrentFilesAsync(pluginId, ct);
            var plugin = (await _pluginService.GetAllPluginsAsync()).First(p => p.PluginId == pluginId);
            _logger.LogWarning("PLUGIN files of {PluginId} approved by an administrator", pluginId);
            if (plugin.IsEnabled)
            {
                await _pluginService.UnloadFromRegistryAsync(pluginId);
                await _pluginService.ReloadPluginAsync(pluginId, ct);
            }
            return Ok(ApiResponse<PluginDto>.Ok(ToDto(plugin)));
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(ApiResponse<object>.Fail("NOT_FOUND", ex.Message));
        }
        catch (FileNotFoundException ex)
        {
            return NotFound(ApiResponse<object>.Fail("DLL_NOT_FOUND", ex.Message));
        }
    }

    // ── DELETE /api/v1/plugins/{id} ───────────────────────────────────────────

    /// <summary>Uninstalls a plugin (removes database record, unloads from memory).</summary>
    [HttpDelete("{id:int}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> UninstallPlugin(int id)
    {
        try
        {
            await _pluginService.UninstallPluginAsync(id);
            return Ok(ApiResponse<object>.Ok(new { }));
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(ApiResponse<object>.Fail("PLUGIN_NOT_FOUND", ex.Message));
        }
    }

    // ── GET /api/v1/plugins/{id}/health ───────────────────────────────────────

    /// <summary>
    /// Runs the plugin's health check and returns the result.
    /// Includes an optional FailureReason and IsCritical severity so the UI can render
    /// a yellow badge for config issues and a red badge for unexpected failures.
    /// </summary>
    [HttpGet("{id:int}/health")]
    public async Task<IActionResult> HealthCheck(int id)
    {
        var result = await _pluginService.HealthCheckAsync(id);
        if (result is null)
            return NotFound(ApiResponse<PluginHealthDto>.Fail("PLUGIN_NOT_LOADED", "Plugin not found or not loaded."));
        return Ok(ApiResponse<PluginHealthDto>.Ok(
            new PluginHealthDto(result.Healthy, result.FailureReason, result.IsCritical)));
    }

    // ── GET /api/v1/plugins/{id}/settings-schema ──────────────────────────────

    /// <summary>Returns the settings schema for the specified plugin.</summary>
    [HttpGet("{id:int}/settings-schema")]
    public async Task<IActionResult> GetSettingsSchema(int id)
    {
        var plugin = await _pluginService.GetPluginAsync(id);
        if (plugin is null)
            return NotFound(ApiResponse<object>.Fail("PLUGIN_NOT_FOUND", "Plugin not found."));

        var loaded = _registry.GetLoadedPlugins().FirstOrDefault(lp => lp.DbId == id);
        if (loaded is null)
            return NotFound(ApiResponse<object>.Fail("PLUGIN_NOT_LOADED", "Plugin is not currently loaded."));

        // Merge settings schemas from all provider types in the plugin DLL.
        // A plugin like Trakt has both IMetadataProvider (client_id only) and
        // IImportProvider (client_id + client_secret), so we must union them.
        var merged = new Dictionary<string, SettingDefinition>(StringComparer.OrdinalIgnoreCase);
        void MergeSchema(PluginSettingsSchema s)
        {
            foreach (var def in s.Settings)
                merged.TryAdd(def.Key, def);
        }

        foreach (var p in loaded.MetadataProviders)  try { MergeSchema(p.GetSettingsSchema()); } catch (Exception ex) { _logger.LogWarning(ex, "GetSettingsSchema failed for metadata provider in plugin {PluginId}", id); }
        foreach (var p in loaded.FileScannerPlugins) try { MergeSchema(p.GetSettingsSchema()); } catch (Exception ex) { _logger.LogWarning(ex, "GetSettingsSchema failed for file scanner in plugin {PluginId}", id); }
        foreach (var p in loaded.MediaLocators)      try { MergeSchema(p.GetSettingsSchema()); } catch (Exception ex) { _logger.LogWarning(ex, "GetSettingsSchema failed for media locator in plugin {PluginId}", id); }
        foreach (var p in loaded.ImportProviders)    try { MergeSchema(p.GetSettingsSchema()); } catch (Exception ex) { _logger.LogWarning(ex, "GetSettingsSchema failed for import provider in plugin {PluginId}", id); }

        if (merged.Count > 0)
            return Ok(ApiResponse<object>.Ok(new PluginSettingsSchema { Settings = [.. merged.Values] }));

        return Ok(ApiResponse<object>.Ok(new { settings = Array.Empty<object>() }));
    }

    // ── GET /api/v1/plugins/{id}/search ───────────────────────────────────────

    /// <summary>
    /// Searches for media metadata via the specified plugin's IMetadataProvider.
    /// Returns a list of matching results from the upstream source (e.g. TMDB).
    /// </summary>
    [HttpGet("{id:int}/search")]
    public async Task<IActionResult> SearchMetadata(
        int id,
        [FromQuery] string query,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return BadRequest(ApiResponse<object>.Fail("QUERY_REQUIRED", "A search query is required."));

        var loaded = _registry.GetLoadedPlugins().FirstOrDefault(lp => lp.DbId == id);
        if (loaded is null)
            return NotFound(ApiResponse<object>.Fail("PLUGIN_NOT_LOADED", "Plugin not found or not loaded."));

        if (loaded.MetadataProviders.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("NOT_METADATA_PROVIDER", "This plugin does not provide metadata search."));

        try
        {
            using var person = PluginCallContext.BeginPersonStarted();
            var result = await ProviderCallGuard.CallAsync(
                t => loaded.MetadataProviders[0].SearchAsync(new MediaSearchContext(query), t),
                loaded.Manifest.PluginId, "SearchAsync", (IReadOnlyList<ScoredCandidate>)[],
                msg => _logger.LogWarning("{Msg}", msg), msg => _logger.LogError("{Msg}", msg), ct);
            return Ok(ApiResponse<object>.Ok(result));
        }
        catch (PluginRunStoppedException ex)
        {
            return Conflict(ApiResponse<object>.Fail("PLUGIN_RUN_STOPPED", ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ApiResponse<object>.Fail("PLUGIN_NOT_CONFIGURED", ex.Message));
        }
    }

    // ── GET /api/v1/plugins/{id}/metadata?externalId=... ──────────────────────

    /// <summary>
    /// Fetches full metadata for a specific item by its external ID.
    /// The ID format is plugin-specific (e.g. "movie:550" or "tv:1399" for TMDB), and may
    /// also be a full provider URL (e.g. a TMDB movie/tv/collection page link).
    /// Taken as a query parameter rather than a route segment because values like a full
    /// URL contain '/' and '?' themselves -- ASP.NET Core route segments don't decode an
    /// encoded slash back to '/' by default, so a URL passed as {externalId} in the path
    /// arrives at the provider mangled (e.g. "https:%2F%2F...") and fails to parse.
    /// </summary>
    [HttpGet("{id:int}/metadata")]
    public async Task<IActionResult> GetMetadata(
        int id,
        [FromQuery] string externalId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(externalId))
            return BadRequest(ApiResponse<object>.Fail("EXTERNAL_ID_REQUIRED", "externalId is required."));

        var loaded = _registry.GetLoadedPlugins().FirstOrDefault(lp => lp.DbId == id);
        if (loaded is null)
            return NotFound(ApiResponse<object>.Fail("PLUGIN_NOT_LOADED", "Plugin not found or not loaded."));

        if (loaded.MetadataProviders.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("NOT_METADATA_PROVIDER", "This plugin does not provide metadata lookup."));

        try
        {
            using var person = PluginCallContext.BeginPersonStarted();
            var result = await ProviderCallGuard.CallAsync<MediaMetadata?>(
                async t => (MediaMetadata?)await loaded.MetadataProviders[0].GetByIdAsync(externalId, t),
                loaded.Manifest.PluginId, "GetByIdAsync", null,
                msg => _logger.LogWarning("{Msg}", msg), msg => _logger.LogError("{Msg}", msg), ct);
            if (result is null)
                return StatusCode(504, ApiResponse<object>.Fail("UPSTREAM_TIMEOUT", "The plugin did not respond in time."));
            return Ok(ApiResponse<object>.Ok(result));
        }
        catch (PluginRunStoppedException ex)
        {
            return Conflict(ApiResponse<object>.Fail("PLUGIN_RUN_STOPPED", ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ApiResponse<object>.Fail("PLUGIN_NOT_CONFIGURED", ex.Message));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ApiResponse<object>.Fail("INVALID_ID", ex.Message));
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(502, ApiResponse<object>.Fail("UPSTREAM_ERROR", ex.Message));
        }
    }

    // ── Plugin catalog ─────────────────────────────────────────────────────────
    // Resolved live from GitHub by PluginCatalogService (2026-09-04) instead of a static
    // list baked into Chronicle's own code -- see PluginCatalogSeed's own doc for why.

    // ── GET /api/v1/plugins/catalog ───────────────────────────────────────────

    /// <summary>Lists all plugins available in the Chronicle plugin catalog.</summary>
    [HttpGet("catalog")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetCatalog([FromQuery] string? mediaType, CancellationToken ct)
    {
        var installed = await _pluginService.GetAllPluginsAsync();
        var installedIds = installed.Select(p => p.PluginId).ToHashSet();

        var entries = (await _catalogService.GetCatalogAsync(ct))
            .Select(e => e with { IsInstalled = installedIds.Contains(e.PluginId) })
            .ToList();

        // ?mediaType=anime keeps only the plugins that handle that type, or the family of providers that also serves it.
        if (!string.IsNullOrWhiteSpace(mediaType))
        {
            var family = MediaTypeRegistry.Family(mediaType);
            entries = entries.Where(e => PluginCatalogFilter.Handles(e, mediaType, family)).ToList();
        }

        return Ok(ApiResponse<List<PluginCatalogEntry>>.Ok(entries));
    }

    // ── GET/POST /api/v1/plugins/catalog/source ───────────────────────────────

    /// <summary>Where the catalog list comes from, and whether the hosted file could be read.</summary>
    [HttpGet("catalog/source")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetCatalogSource(CancellationToken ct)
    {
        var listing = await _catalogSource.GetAsync(ct);
        return Ok(ApiResponse<CatalogSourceDto>.Ok(new CatalogSourceDto(
            listing.Source, listing.UsingFallback, listing.FetchedAtUtc, listing.Error, listing.Seeds.Count)));
    }

    /// <summary>Re-reads the hosted catalog file now instead of waiting for the cache to expire.</summary>
    [HttpPost("catalog/refresh")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> RefreshCatalogSource(CancellationToken ct)
    {
        _catalogSource.Refresh();
        return await GetCatalogSource(ct);
    }

    // ── POST /api/v1/plugins/catalog/{pluginId}/install ───────────────────────

    /// <summary>
    /// Downloads and installs a plugin from the Chronicle plugin catalog.
    /// Fetches the latest GitHub release, extracts the ZIP, and installs the DLL.
    /// </summary>
    [HttpPost("catalog/{pluginId}/install")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> InstallFromCatalog(string pluginId, CancellationToken ct)
    {
        var entry = await _catalogService.ResolveAsync(pluginId, ct);
        if (entry is null)
            return NotFound(ApiResponse<object>.Fail("CATALOG_ENTRY_NOT_FOUND",
                $"No installable release found for plugin '{pluginId}'."));

        var (dllPath, error) = await DownloadAndExtractCatalogAssetAsync(entry, ct);
        if (error is not null) return error;

        try
        {
            var plugin = await _pluginService.InstallPluginAsync(dllPath!, ct, catalogPluginId: pluginId);
            return Ok(ApiResponse<PluginDto>.Ok(ToDto(plugin)));
        }
        catch (PluginNotAllowedException ex)
        {
            _logger.LogWarning("PLUGIN catalog install of {PluginId} refused: {Reason}", pluginId, ex.Message);
            return StatusCode(403, ApiResponse<PluginDto>.Fail("PLUGIN_NOT_ALLOWED", ex.Message));
        }
        catch (FileNotFoundException ex)
        {
            return BadRequest(ApiResponse<PluginDto>.Fail("DLL_NOT_FOUND", ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(ApiResponse<PluginDto>.Fail("ALREADY_INSTALLED", ex.Message));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error installing catalog plugin {PluginId}", pluginId);
            return StatusCode(500, ApiResponse<PluginDto>.Fail("INSTALL_FAILED", ex.Message));
        }
    }

    // ── POST /api/v1/plugins/catalog/{pluginId}/update ────────────────────────

    /// <summary>
    /// Downloads the latest GitHub release for an ALREADY-installed plugin and reloads it
    /// in place -- the explicit "install on approval" half of the scheduled update check
    /// (PluginUpdateCheckService only ever flags LatestVersionAvailable, never installs
    /// anything itself). Per-user request (2026-09-04).
    /// </summary>
    [HttpPost("catalog/{pluginId}/update")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> UpdateFromCatalog(string pluginId, CancellationToken ct)
    {
        var entry = await _catalogService.ResolveAsync(pluginId, ct);
        if (entry is null)
            return NotFound(ApiResponse<object>.Fail("CATALOG_ENTRY_NOT_FOUND",
                $"No installable release found for plugin '{pluginId}'."));

        var existing = await _pluginService.GetAllPluginsAsync();
        var plugin = existing.FirstOrDefault(p => p.PluginId == pluginId);
        if (plugin is null)
            return NotFound(ApiResponse<object>.Fail("NOT_INSTALLED",
                $"Plugin '{pluginId}' is not installed -- use install, not update."));

        // Release the currently-loaded assembly before the download/extract step below
        // writes into the plugin's own install directory. Same pattern the standalone
        // /unload endpoint documents for hot deploys.
        await _pluginService.UnloadFromRegistryAsync(pluginId);

        var (dllPath, error) = await DownloadAndExtractCatalogAssetAsync(entry, ct);
        if (error is not null)
        {
            // The plugin was unloaded above; a failed download must not leave it switched off until the next restart.
            try { await _pluginService.ReloadPluginAsync(pluginId, CancellationToken.None); }
            catch (Exception reloadEx)
            {
                _logger.LogError(reloadEx, "Failed to reload plugin {PluginId} after a failed update download", pluginId);
            }
            return error;
        }

        try
        {
            // DownloadAndExtractCatalogAssetAsync extracts straight into the plugin's own
            // install directory, so dllPath is normally plugin.DllPath itself already --
            // copying a file onto itself throws a Windows sharing-violation IOException
            // ("used by another process"), which is what every prior attempt at this
            // endpoint actually failed on (confirmed via the stack trace landing on this
            // Copy call, not on the extraction). Only copy when the release's DLL landed
            // somewhere else, e.g. nested in a subfolder inside the archive.
            if (!string.Equals(Path.GetFullPath(dllPath!), Path.GetFullPath(plugin.DllPath), StringComparison.OrdinalIgnoreCase))
                System.IO.File.Copy(dllPath!, plugin.DllPath, overwrite: true);

            // The files were just downloaded from the catalog by Chronicle itself, so they are the new trusted ones
            // (the old hash is kept so the change is visible on the Plugins page).
            await _pluginService.AcceptCurrentFilesAsync(pluginId, ct);
            await _pluginService.ReloadPluginAsync(pluginId, ct);
            var updated = await _pluginService.MarkUpdatedAsync(pluginId, ct);

            _logger.LogInformation("Updated plugin {PluginId} to version {Version}", pluginId, updated.Version);
            return Ok(ApiResponse<PluginDto>.Ok(ToDto(updated)));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error updating catalog plugin {PluginId}", pluginId);

            // Best-effort: bring the old DLL back into memory so a failed update doesn't
            // leave the plugin dark until the next full restart.
            try { await _pluginService.ReloadPluginAsync(pluginId, ct); }
            catch (Exception reloadEx)
            {
                _logger.LogError(reloadEx, "Failed to reload plugin {PluginId} after a failed update", pluginId);
            }

            return StatusCode(500, ApiResponse<PluginDto>.Fail("UPDATE_FAILED", ex.Message));
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Shared download+extract step behind both InstallFromCatalog and UpdateFromCatalog:
    /// resolves the latest GitHub release's matching asset, downloads it, and extracts it
    /// to {ContentRoot}/plugins/{pluginId}/. Returns the extracted DLL's path, or an
    /// IActionResult describing what went wrong (caller returns it as-is).
    ///
    /// No SHA-256 pinning here (removed 2026-09-04, per-user request "it all needs to come
    /// from Github"): entry.AssetName itself now comes from a live GitHub lookup moments
    /// earlier (PluginCatalogService), not a hash Chronicle's own code pre-computed and
    /// baked in for one specific release -- pinning a hash against the very same live fetch
    /// it was just derived from adds no real integrity guarantee, only staleness risk (see
    /// the MusicBrainz/Hardcover/Wikipedia catalog drift this replaced). GitHub's TLS is the
    /// trust boundary now, same as npm/apt trust their registry's transport absent a
    /// separately-sourced lockfile hash.
    /// </summary>
    private async Task<(string? DllPath, IActionResult? Error)> DownloadAndExtractCatalogAssetAsync(
        PluginCatalogEntry entry, CancellationToken ct)
    {
        if (CatalogEntryGuard.Check(entry) is { } problem)
        {
            _logger.LogWarning("Refusing catalog entry {PluginId}: {Problem}", entry.PluginId, problem);
            return (null, StatusCode(400, ApiResponse<object>.Fail("INVALID_CATALOG_ENTRY", $"The catalog entry is not usable: {problem}.")));
        }

        // Resolve download URL from the latest GitHub release
        string downloadUrl;
        try
        {
            var github = _httpClientFactory.CreateClient("github");
            var apiUrl = $"https://api.github.com/repos/{entry.GithubRepo}/releases/latest";
            using var releaseResponse = await github.GetAsync(apiUrl, ct);

            if (!releaseResponse.IsSuccessStatusCode)
                return (null, StatusCode(502, ApiResponse<object>.Fail("GITHUB_ERROR",
                    $"GitHub returned HTTP {(int)releaseResponse.StatusCode} for the releases API.")));

            await using var releaseStream = await releaseResponse.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(releaseStream, cancellationToken: ct);

            downloadUrl = string.Empty;
            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() == entry.AssetName)
                {
                    // Use the API asset URL (not browser_download_url). When downloaded
                    // with Accept: application/octet-stream the GitHub API redirects to a
                    // presigned storage URL, which works even for repos that require auth.
                    downloadUrl = asset.GetProperty("url").GetString() ?? string.Empty;
                    break;
                }
            }

            if (string.IsNullOrEmpty(downloadUrl))
                return (null, StatusCode(502, ApiResponse<object>.Fail("ASSET_NOT_FOUND",
                    $"Asset '{entry.AssetName}' not found in the latest release.")));
            if (!CatalogEntryGuard.IsGitHubApiUrl(downloadUrl))
                return (null, StatusCode(502, ApiResponse<object>.Fail("ASSET_URL_REJECTED",
                    "The release lists a download address outside api.github.com; refusing to fetch it.")));
        }
        catch (OperationCanceledException) { return (null, StatusCode(504)); }
        catch (HttpRequestException)
        {
            return (null, StatusCode(502, ApiResponse<object>.Fail("GITHUB_UNREACHABLE",
                "Could not contact GitHub. Check the server's internet connection.")));
        }

        // Download the ZIP archive
        // Must request Accept: application/octet-stream so the GitHub API redirects to
        // the actual binary rather than returning the asset metadata JSON.
        byte[] zipBytes;
        try
        {
            var github = _httpClientFactory.CreateClient("github");
            using var req = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
            req.Headers.Accept.ParseAdd("application/octet-stream");
            using var resp = await github.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                return (null, StatusCode(502, ApiResponse<object>.Fail("DOWNLOAD_FAILED",
                    $"Failed to download the plugin archive (HTTP {(int)resp.StatusCode}).")));
            if (resp.Content.Headers.ContentLength > CatalogEntryGuard.MaxArchiveBytes)
                return (null, StatusCode(502, ApiResponse<object>.Fail("DOWNLOAD_TOO_LARGE",
                    "The plugin archive is larger than Chronicle will download.")));
            // Read with a running cap: a response without Content-Length must not be buffered whole before the size is checked.
            await using var body = await resp.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > CatalogEntryGuard.MaxArchiveBytes)
                    return (null, StatusCode(502, ApiResponse<object>.Fail("DOWNLOAD_TOO_LARGE",
                        "The plugin archive is larger than Chronicle will download.")));
                buffer.Write(chunk, 0, read);
            }
            zipBytes = buffer.ToArray();
        }
        catch (OperationCanceledException) { return (null, StatusCode(504)); }
        catch (HttpRequestException)
        {
            return (null, StatusCode(502, ApiResponse<object>.Fail("DOWNLOAD_FAILED",
                "Failed to download the plugin archive from GitHub.")));
        }

        // Extract to {ContentRoot}/plugins/{pluginId}/
        var pluginDir = Path.Combine(_environment.ContentRootPath, "plugins", entry.PluginId);
        Directory.CreateDirectory(pluginDir);

        // The DLL is located from the archive itself, not by searching the folder: extraction overwrites in place, so a
        // copy left by an earlier release at a different depth would otherwise be found and loaded instead of the new one.
        string? dllEntryPath;
        try
        {
            using var zipStream = new MemoryStream(zipBytes);
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);

            // The download limit is on the compressed size; a tiny archive can unpack to gigabytes (a zip bomb).
            if (CatalogEntryGuard.ArchiveTooLarge(archive.Entries.Select(e => e.Length)))
                return (null, StatusCode(502, ApiResponse<object>.Fail("ARCHIVE_TOO_LARGE",
                    "The plugin archive unpacks to more than Chronicle will extract.")));

            dllEntryPath = archive.Entries
                .Where(e => string.Equals(e.Name, entry.DllName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName.Count(c => c is '/' or '\\'))   // the shallowest copy, as the old search preferred
                .Select(e => e.FullName)
                .FirstOrDefault();

            archive.ExtractToDirectory(pluginDir, overwriteFiles: true);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not extract the catalog archive for {PluginId}", entry.PluginId);
            return (null, StatusCode(502, ApiResponse<object>.Fail("EXTRACT_FAILED",
                $"The plugin archive could not be extracted: {ex.Message}")));
        }

        if (dllEntryPath is null)
            return (null, StatusCode(502, ApiResponse<object>.Fail("DLL_NOT_FOUND",
                $"'{entry.DllName}' was not found in the archive.")));

        var dllPath = Path.GetFullPath(Path.Combine(pluginDir, dllEntryPath));
        if (!System.IO.File.Exists(dllPath))
            return (null, StatusCode(502, ApiResponse<object>.Fail("DLL_NOT_FOUND",
                $"'{entry.DllName}' was not found after extracting the archive.")));

        return (dllPath, null);
    }

    private PluginDto ToDto(Chronicle.Core.Models.Plugin p)
    {
        // Look up the loaded plugin so we can include the iconUrl from its manifest.
        // Disabled / unloaded plugins will have IconUrl = null.
        var loaded = _registry.GetLoadedPlugins()
            .FirstOrDefault(lp => lp.DbId == p.Id);

        // The iconUrl in the DTO now points to Chronicle's own proxy endpoint,
        // not the raw external URL — this keeps the browser off external sites.
        var iconUrl = loaded?.Manifest.IconUrl is not null
            ? $"/api/v1/plugins/{p.Id}/icon"
            : null;

        var fixMatchHint = loaded?.Manifest.FixMatchHint ?? p.FixMatchHint;

        var supportedMediaTypes = loaded?.MetadataProviders
            .SelectMany(mp => mp.GetSupportedMediaTypes())
            .Select(t => t.MediaTypeName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];

        return new(p.Id, p.PluginId, p.Name, p.Version, p.Author, p.Description,
            p.IsEnabled, p.InstalledAt, p.UpdatedAt, iconUrl, fixMatchHint, supportedMediaTypes,
            p.LatestVersionAvailable, p.UpdateCheckedAt,
            p.FilesSha256?[..12], p.PreviousFilesSha256?[..12], p.FilesChangedAt, p.IntegrityBlockedAt,
            loaded?.Manifest.SourceUrls?.Select(r => new PluginSourceUrlDto(r.Match, r.Url)).ToList(),
            loaded?.Manifest.AccountSettings);
    }

    /// <summary>
    /// Returns true if the first bytes of <paramref name="data"/> match any
    /// known safe raster image format's magic number.
    /// </summary>
    private static bool HasValidImageMagic(byte[] data)
    {
        if (data.Length < 4) return false;

        foreach (var (magic, _) in ImageMagicBytes)
        {
            if (data.Length < magic.Length) continue;

            var match = true;
            for (var i = 0; i < magic.Length; i++)
            {
                if (data[i] != magic[i]) { match = false; break; }
            }
            if (match) return true;
        }

        return false;
    }
}
