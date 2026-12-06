using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Services;
using Chronicle.Services.Plugins;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Win32;
using System.ComponentModel.DataAnnotations;
using System.ServiceProcess;
using System.Text.Json;

namespace Chronicle.API.Controllers;

[ApiController]
[Route("api/v1/settings")]
[Authorize]
public class SettingsController : ControllerBase
{
    private const string ServiceName = "Chronicle";

    private readonly ChronicleDbContext          _db;
    private readonly IPluginRegistry             _pluginRegistry;
    private readonly AssignmentConfigCache       _assignmentCache;
    private readonly FieldAliasCache             _fieldAliasCache;
    private readonly IMetadataResolutionService  _resolutionService;
    private readonly ILogger<SettingsController> _logger;

    public SettingsController(
        ChronicleDbContext db,
        IPluginRegistry pluginRegistry,
        AssignmentConfigCache assignmentCache,
        FieldAliasCache fieldAliasCache,
        IMetadataResolutionService resolutionService,
        ILogger<SettingsController> logger)
    {
        _db                = db;
        _pluginRegistry    = pluginRegistry;
        _assignmentCache   = assignmentCache;
        _fieldAliasCache   = fieldAliasCache;
        _resolutionService = resolutionService;
        _logger            = logger;
    }

    // ── App settings (key/value store) ───────────────────────────────────────

    /// <summary>
    /// The only keys a signed-in user who is not an administrator is given. The store also holds platform account details
    /// (account_info.*), server paths and internal state, so a key is withheld unless a page for ordinary users needs it:
    /// add one here only if its value is safe for every user to read.
    /// </summary>
    private static readonly string[] SettingsEveryUserMayRead = ["import_batch_size", "reset_watch_progress_all_users"];

    /// <summary>Returns app settings as a key/value dictionary: all of them to an administrator, the harmless ones to anyone else.</summary>
    [HttpGet("app")]
    public async Task<IActionResult> GetAppSettings()
    {
        // email.* (mail server details, including the password) is managed only through /settings/email by administrators.
        var query = _db.AppSettings.Where(s => !s.Key.StartsWith("email."));
        if (!User.IsInRole("Admin"))
            query = query.Where(s => SettingsEveryUserMayRead.Contains(s.Key));
        var settings = await query.ToListAsync();
        var dict = settings.ToDictionary(s => s.Key, s => s.Value);
        return Ok(dict);
    }

    /// <summary>Creates or updates a single app setting. Admin only.</summary>
    [HttpPut("app/{key}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> PutAppSetting(string key, [FromBody] AppSettingUpdateRequest body)
    {
        if (key.StartsWith("email.", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "Mail settings are managed on Settings -> Email." });

        var setting = await _db.AppSettings.FindAsync(key);
        if (setting is null)
            _db.AppSettings.Add(new AppSetting { Key = key, Value = body.Value });
        else
            setting.Value = body.Value;

        await _db.SaveChangesAsync();
        return NoContent();
    }

    // ── Tunables (policy numbers with defaults; see Chronicle.Services.Tunables) ──────────────

    /// <summary>Every adjustable number with its default, its allowed range and its current value.</summary>
    [HttpGet("tunables")]
    public async Task<IActionResult> GetTunables()
    {
        var stored = await _db.AppSettings.AsNoTracking()
            .Where(s => s.Key.StartsWith(Tunables.Prefix)).ToDictionaryAsync(s => s.Key, s => s.Value);
        var rows = Tunables.All.Select(d => new
        {
            key = d.Key, group = d.Group, label = d.Label, description = d.Description, unit = d.Unit,
            @default = d.Default, min = d.Min, max = d.Max,
            value = stored.TryGetValue(d.Key, out var text) && Tunables.TryParse(d, text, out var v) ? v : d.Default,
            isCustom = stored.TryGetValue(d.Key, out var t2) && Tunables.TryParse(d, t2, out _),
        });
        return Ok(rows);
    }

    /// <summary>Sets one adjustable number. A null value puts the default back. Admin only.</summary>
    [HttpPut("tunables/{key}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> PutTunable(string key, [FromBody] TunableUpdateRequest body)
    {
        var def = Tunables.Find(key);
        if (def is null) return NotFound(new { error = "No such setting." });
        if (body.Value is { } v && (double.IsNaN(v) || v < def.Min || v > def.Max))
            return BadRequest(new { error = $"{def.Label} must be between {def.Min} and {def.Max} {def.Unit}." });

        var row = await _db.AppSettings.FindAsync(key);
        if (body.Value is null)
        {
            if (row is not null) _db.AppSettings.Remove(row);
        }
        else
        {
            var text = body.Value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (row is null) _db.AppSettings.Add(new AppSetting { Key = key, Value = text });
            else row.Value = text;
        }
        await _db.SaveChangesAsync();

        Tunables.Load(await _db.AppSettings.AsNoTracking().Where(s => s.Key.StartsWith(Tunables.Prefix)).ToDictionaryAsync(s => s.Key, s => s.Value));
        return NoContent();
    }

    /// <summary>
    /// Returns the current Windows service status for Chronicle.
    /// When running in development (service not installed) returns isInstalled: false.
    /// </summary>
    [HttpGet("service")]
    public IActionResult GetServiceStatus()
    {
        if (!OperatingSystem.IsWindows())
            return Ok(new ServiceStatusDto(false, "NotAvailable", "N/A", "N/A", null));

        try
        {
            using var sc = new ServiceController(ServiceName);

            // Reading Status will throw InvalidOperationException if not installed.
            var status = sc.Status.ToString();
            var startType = sc.StartType.ToString();
            var account = GetServiceAccount(ServiceName);
            var uptime = sc.Status == ServiceControllerStatus.Running
                ? GetServiceUptime(ServiceName)
                : null;

            return Ok(new ServiceStatusDto(true, status, startType, account, uptime));
        }
        catch (InvalidOperationException)
        {
            return Ok(new ServiceStatusDto(false, "NotInstalled", "N/A", "N/A", null));
        }
    }

    /// <summary>
    /// Generates the PowerShell command to change the service account.
    /// Chronicle cannot change its own account at runtime (Windows restriction),
    /// so the UI shows the command for the user to run as admin.
    /// </summary>
    [HttpGet("service/change-account-command")]
    public IActionResult GetChangeAccountCommand([FromQuery] string accountType, [FromQuery] string? username)
    {
        var cmd = accountType switch
        {
            "LocalService"    => $"sc.exe config {ServiceName} obj= \"NT AUTHORITY\\LocalService\" password= \"\"",
            "NetworkService"  => $"sc.exe config {ServiceName} obj= \"NT AUTHORITY\\NetworkService\" password= \"\"",
            "LocalSystem"     => $"sc.exe config {ServiceName} obj= LocalSystem password= \"\"",
            "Custom"          => username is null
                                    ? null
                                    : $"sc.exe config {ServiceName} obj= \"{username}\" password= \"YOUR_PASSWORD_HERE\"",
            _ => null
        };

        if (cmd is null)
            return BadRequest(new { error = "Invalid account type or missing username." });

        return Ok(new { command = cmd });
    }

    // ── Metadata assignment ───────────────────────────────────────────────────

    /// <summary>Returns current metadata assignment config, available plugins, and assignable fields per media type.</summary>
    [HttpGet("metadata-assignment")]
    public async Task<IActionResult> GetMetadataAssignment()
    {
        var setting = await _db.AppSettings.FindAsync("metadata_assignment.config");
        Dictionary<string, Dictionary<string, string[]>> assignments;

        if (setting?.Value is not null)
            assignments = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string[]>>>(setting.Value)
                          ?? new();
        else
            assignments = new();

        var assignableFields = await BuildAssignableFieldsAsync();

        // Drop any stored entry that's no longer valid: an unknown media type entirely (e.g. its
        // owning plugin was uninstalled) or a field no longer assignable within an otherwise-
        // valid media type (e.g. a canonical field renamed/removed after being saved — confirmed
        // cause of a real bug: "directors" was renamed to "crew", but old saved config for
        // "tv"/"movies" still had a "directors" entry). Filtering here, on read, means the
        // frontend's `assignments` state never contains stale data — and since every save round-
        // trips that state back to PutMetadataAssignment, staleness naturally stops being
        // persisted too, without a separate data migration. This also protects against any
        // future field/type rename causing the same class of bug, not just this one field.
        assignments = assignments
            .Where(kv => assignableFields.ContainsKey(kv.Key))
            .ToDictionary(
                kv => kv.Key,
                kv =>
                {
                    var allowed = assignableFields[kv.Key];
                    return kv.Value
                        .Where(f => allowed.Contains(f.Key, StringComparer.OrdinalIgnoreCase))
                        .ToDictionary(f => f.Key, f => f.Value, StringComparer.OrdinalIgnoreCase);
                });

        // A collection card nobody has saved yet starts from the type's own order, which is what the resolver uses for it until then.
        assignments = CollectionAssignment.SeedFromTypeOrder(assignments, assignableFields);

        // Load DB plugin records to map PluginId → DB id for the proxy URL.
        var dbPlugins  = await _db.Plugins.ToListAsync();
        var allEntries = _pluginRegistry.GetMetadataProviderEntries().ToList();

        // Build per-field plugin lists first — computed before availablePlugins so we can
        // use it to filter which plugins appear in the Display Order row.
        //
        // For each (mediaTypeKey, field), which plugins actually declare support for that field
        // via their SupportedFields / LevelFields?  A plugin with no SupportedFields declaration
        // for a type is treated as supporting every field (generic / legacy provider).  A plugin
        // that explicitly lists SupportedFields is held to that list.
        // Shape: mediaTypeKey → fieldName → pluginId[]
        var fieldPlugins = assignableFields.Keys.ToDictionary(
            assignmentKey => assignmentKey,
            assignmentKey =>
            {
                var dot          = assignmentKey.IndexOf('.');
                var rawTypeName  = dot < 0 ? assignmentKey : assignmentKey[..dot];
                var baseTypeName = MediaTypeRegistry.ProviderName(rawTypeName);
                var level        = dot < 0 ? 0 : (int.TryParse(assignmentKey[(dot + 1)..], out var li) ? li : 0);

                // Providers of the type's family are offered too (Trakt supports "tv", so it appears for "anime").
                var parentTypeName = MediaTypeRegistry.Family(rawTypeName);
                var isCollectionKey = CollectionAssignment.IsKey(assignmentKey);   // "game.collection": only sources that describe collections

                return assignableFields[assignmentKey].ToDictionary(
                    field => field,
                    field => allEntries
                        .Where(e =>
                        {
                            // Find the matching MediaTypeSupport for this plugin + media type.
                            var support = e.Provider.GetSupportedMediaTypes()
                                .FirstOrDefault(s =>
                                {
                                    var tn = MediaTypeRegistry.ProviderName(s.MediaTypeName);
                                    return string.Equals(tn, baseTypeName, StringComparison.OrdinalIgnoreCase)
                                        || (parentTypeName != null && string.Equals(tn, parentTypeName, StringComparison.OrdinalIgnoreCase));
                                });

                            if (support == null) return false;
                            if (isCollectionKey && !CollectionAssignment.CanDescribeCollections(support)) return false;

                            // If the plugin declares no SupportedFields at all, treat it as
                            // supporting every field (generic / legacy provider).
                            var rootFields = support.SupportedFields;
                            if (rootFields == null || rootFields.Count == 0) return true;

                            // For sub-levels: if the plugin opted into per-level declarations
                            // (LevelFields is non-null), a missing entry means "no fields at this
                            // level" — do NOT fall back to root fields, or artwork-only plugins
                            // (e.g. Fanart.tv with LevelFields only for seasons) would incorrectly
                            // appear for episode/track levels.  Only fall back to root when the
                            // plugin has no LevelFields dict at all (legacy/generic provider).
                            IEnumerable<string> effectiveFields;
                            if (level > 0)
                            {
                                effectiveFields = support.LevelFields != null
                                    ? (support.LevelFields.GetValueOrDefault(level) ?? (IEnumerable<string>)[])
                                    : rootFields;
                            }
                            else
                            {
                                effectiveFields = rootFields;
                            }

                            return effectiveFields.Contains(field, StringComparer.OrdinalIgnoreCase);
                        })
                        .Select(e => e.PluginId)
                        .ToList());
            });

        // Build per-type plugin lists for the Display Order row.
        // A plugin only appears here if it contributes to at least one assignable field at this
        // specific level — this prevents artwork-only plugins (e.g. Fanart.tv) from cluttering
        // the display order for levels where every field is text-only (e.g. TV/anime episodes).
        var availablePlugins = assignableFields.Keys.ToDictionary(
            assignmentKey => assignmentKey,
            assignmentKey =>
            {
                // Collect the set of plugin IDs that appear in at least one field at this level.
                var pluginsWithAnyField = fieldPlugins[assignmentKey]
                    .Values
                    .SelectMany(ids => ids)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                return allEntries
                    .Where(e => pluginsWithAnyField.Contains(e.PluginId))
                    .Select(e =>
                    {
                        var dbPlugin = dbPlugins.FirstOrDefault(p =>
                            string.Equals(p.PluginId, e.PluginId, StringComparison.OrdinalIgnoreCase));
                        var iconUrl = dbPlugin != null && e.IconUrl != null
                            ? $"/api/v1/plugins/{dbPlugin.Id}/icon"
                            : (string?)null;
                        return new { pluginId = e.PluginId, name = e.Provider.Name, iconUrl };
                    })
                    .ToList<object>();
            });

        // Build display name map from DB MediaType rows.
        // Flat keys: use the DB type's DisplayName.
        // Compound keys: "<TypeDisplay> <LevelLabel>s", e.g. "TV Seasons", "Music Albums".
        var dbMediaTypes = await _db.Set<Chronicle.Core.Models.MediaType>().ToListAsync();
        var mediaTypeDisplayNames = assignableFields.Keys.ToDictionary(
            k => k,
            k =>
            {
                if (CollectionAssignment.IsKey(k))
                {
                    var typeName = CollectionAssignment.TypeOf(k);
                    return CollectionAssignment.DisplayName(
                        dbMediaTypes.FirstOrDefault(t => string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase))?.DisplayName
                        ?? (typeName.Length > 0 ? char.ToUpper(typeName[0]) + typeName[1..] : typeName));
                }

                var dot = k.IndexOf('.');
                if (dot < 0)
                {
                    return dbMediaTypes
                        .FirstOrDefault(t => string.Equals(t.Name, k, StringComparison.OrdinalIgnoreCase))
                        ?.DisplayName
                        ?? (k.Length > 0 ? char.ToUpper(k[0]) + k[1..] : k);
                }

                var baseName    = k[..dot];
                var levelIdx    = int.TryParse(k[(dot + 1)..], out var li) ? li : 0;
                var dbType      = dbMediaTypes.FirstOrDefault(t =>
                    string.Equals(t.Name, baseName, StringComparison.OrdinalIgnoreCase));
                var labels      = dbType?.HierarchyLabels?.Split(',') ?? [];
                var baseDisplay = dbType?.DisplayName ?? char.ToUpper(baseName[0]) + baseName[1..];
                var levelLabel  = levelIdx < labels.Length ? labels[levelIdx].Trim() : $"Level {levelIdx}";
                // Avoid double-s on words that are already plural (e.g. "Series" → "Series", not "Seriess")
                var plural = levelLabel.EndsWith('s') ? levelLabel : levelLabel + "s";
                return $"{baseDisplay} {plural}";
            });

        // Load plugin display order (stored separately so it can be changed without
        // touching field assignments).
        var displayOrderSetting = await _db.AppSettings.FindAsync("plugin_display_order.config");
        var displayOrder = displayOrderSetting?.Value is not null
            ? JsonSerializer.Deserialize<Dictionary<string, string[]>>(displayOrderSetting.Value)
              ?? new Dictionary<string, string[]>()
            : new Dictionary<string, string[]>();

        return Ok(new
        {
            success = true,
            data = new
            {
                assignments,
                assignableFields,
                availablePlugins,
                mediaTypeDisplayNames,
                displayOrder,
                fieldPlugins,
            },
        });
    }

    /// <summary>Saves metadata assignment config to the app_settings table. Admin only.</summary>
    [HttpPut("metadata-assignment")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> PutMetadataAssignment([FromBody] MetadataAssignmentRequest request)
    {
        if (request.Assignments is null)
            return BadRequest(new { success = false, error = new { message = "assignments required" } });

        var assignableFields = await BuildAssignableFieldsAsync();

        // Deliberately strict — MetadataAssignment_Put_RejectsBadFieldName (SettingsTests.cs)
        // exists specifically to pin this behavior. A tempting-looking alternative (silently
        // drop unassignable fields instead of rejecting) was tried and reverted here: it directly
        // contradicts that existing, intentional test. It's also unnecessary — the real bug (a
        // stale field surviving in stored config after a canonical-field rename, e.g.
        // "directors" → "crew") is fixed at the read side in GetMetadataAssignment above, which
        // filters stale fields out of what the frontend ever sees. Since every save round-trips
        // that same (now-clean) state, this endpoint never encounters the stale field again after
        // one legitimate save — no separate data migration needed, and "reject a genuine typo"
        // stays intact.
        foreach (var (mediaType, fields) in request.Assignments)
        {
            if (!assignableFields.TryGetValue(mediaType, out var allowedFields))
                return BadRequest(new { success = false, error = new { message = $"Unknown media type: {mediaType}" } });

            foreach (var field in fields.Keys)
            {
                if (!allowedFields.Contains(field))
                    return BadRequest(new { success = false, error = new { message = $"Field '{field}' is not assignable for media type '{mediaType}'" } });
            }
        }

        var json = JsonSerializer.Serialize(request.Assignments);
        var existing = await _db.AppSettings.FindAsync("metadata_assignment.config");

        if (existing is null)
            _db.AppSettings.Add(new AppSetting { Key = "metadata_assignment.config", Value = json });
        else
            existing.Value = json;

        await _db.SaveChangesAsync();

        // Invalidate the in-memory cache so the next enrichment picks up the new config immediately.
        _assignmentCache.Invalidate();

        // Determine which base media types are affected and trigger a background bulk recompute.
        // This re-walks all stored plugin data — no network calls, just a JSON re-pass.
        var changedTypes = request.Assignments.Keys
            .Select(k => k.Contains('.') ? k[..k.LastIndexOf('.')] : k)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        _ = Task.Run(async () =>
        {
            foreach (var mediaType in changedTypes)
            {
                try   { await _resolutionService.ResolveAllForMediaTypeAsync(mediaType); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Background _resolved recompute failed for media type '{Type}'", mediaType);
                }
            }
        }, CancellationToken.None);

        return Ok(new { success = true });
    }

    // ── Field-name aliasing ─────────────────────────────────────────────────
    // Extra alias JSON key names per canonical resolution field (e.g. "label" also
    // matching "recordLabel"/"publisher" in some plugin's blob) — admin-configurable so
    // plugin-naming differences can be corrected without a code change. The canonical field
    // SET itself (MetadataResolutionService.FieldMap.Keys) stays code-defined; this only
    // supplies additional alias names layered on top at resolve time.

    /// <summary>Returns the current extra-alias config plus the full set of canonical fields it can apply to.</summary>
    [HttpGet("field-aliases")]
    public async Task<IActionResult> GetFieldAliases(CancellationToken ct)
    {
        var aliases = await _fieldAliasCache.GetAllAsync(ct);
        var canonicalFields = _resolutionService.GetCanonicalFields().ToList();

        return Ok(new
        {
            success = true,
            data = new { aliases, canonicalFields },
        });
    }

    /// <summary>Saves the extra-alias config. Admin only.</summary>
    [HttpPut("field-aliases")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> PutFieldAliases([FromBody] FieldAliasesRequest request)
    {
        if (request.Aliases is null)
            return BadRequest(new { success = false, error = new { message = "aliases required" } });

        var canonicalFields = _resolutionService.GetCanonicalFields();
        var cleaned = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (field, values) in request.Aliases)
        {
            if (!canonicalFields.Contains(field))
                return BadRequest(new { success = false, error = new { message = $"Unknown canonical field: {field}" } });

            var deduped = (values ?? [])
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (deduped.Count > 0)
                cleaned[field] = deduped;
        }

        var json = JsonSerializer.Serialize(cleaned);
        var existing = await _db.AppSettings.FindAsync("metadata_field_aliases.config");

        if (existing is null)
            _db.AppSettings.Add(new AppSetting { Key = "metadata_field_aliases.config", Value = json });
        else
            existing.Value = json;

        await _db.SaveChangesAsync();

        // Invalidate so the next resolve picks up the new config immediately.
        _fieldAliasCache.Invalidate();

        // Fetch the active type list now, while the request's DbContext is still guaranteed
        // alive — the background loop below only calls ResolveAllForMediaTypeAsync, which
        // re-scopes its own DbContext internally, so it stays safe to run after this request
        // has already responded (see PutMetadataAssignment above for the same pattern). The
        // controller's own _db must not be touched inside that Task.Run, though — its scope
        // is disposed as soon as the response is sent.
        var activeTypeNames = await _db.MediaTypes
            .Where(t => t.IsActive)
            .Select(t => t.Name)
            .ToListAsync();

        // Aliases are global (not per media type) — an alias change can affect any type, so
        // recompute _resolved across every active type in the background.
        _ = Task.Run(async () =>
        {
            foreach (var mediaType in activeTypeNames)
            {
                try   { await _resolutionService.ResolveAllForMediaTypeAsync(mediaType); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Background _resolved recompute failed for media type '{Type}' after field-alias change", mediaType);
                }
            }
        }, CancellationToken.None);

        return Ok(new { success = true });
    }

    // ── Manual resolved-metadata recompute ──────────────────────────────────────
    // Standalone trigger for the same ResolveAllForMediaTypeAsync the two actions above already
    // fire as a side effect of an assignment/alias config save -- added alongside the
    // 2026-09-11 title/year promotion fix (MetadataResolutionService.ResolveAsync) so an
    // already-affected item (an episode or collection movie carrying a stale Name from before
    // that fix) can be corrected without needing to touch an unrelated config just to trigger a
    // recompute. Same admin gating and fire-and-forget background shape as those two.

    public record RecomputeResolvedMetadataRequest(string MediaType);

    /// <summary>POST /api/v1/settings/metadata/recompute -- re-runs ResolveAsync for every
    /// MediaItem of the given DB media type name (e.g. "tv", "movies"), regardless of
    /// hierarchy level. No network calls; just re-derives _resolved (and now-promotable
    /// first-class columns like Name/Year) from already-stored plugin data.</summary>
    [HttpPost("metadata/recompute")]
    [Authorize(Roles = "Admin")]
    public IActionResult RecomputeResolvedMetadata([FromBody] RecomputeResolvedMetadataRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.MediaType))
            return BadRequest(new { error = "mediaType is required." });

        var mediaType = request.MediaType;
        _ = Task.Run(async () =>
        {
            try   { await _resolutionService.ResolveAllForMediaTypeAsync(mediaType); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Manual _resolved recompute failed for media type '{Type}'", mediaType);
            }
        }, CancellationToken.None);

        return Ok(new { started = true });
    }

    // ── Plugin display order ──────────────────────────────────────────────────

    /// <summary>
    /// Returns the saved plugin display order per media type.
    /// Keys are DB media type names ("movies", "audiobooks", …); values are ordered plugin-ID arrays.
    /// </summary>
    [HttpGet("plugin-display-order")]
    public async Task<IActionResult> GetPluginDisplayOrder()
    {
        var setting = await _db.AppSettings.FindAsync("plugin_display_order.config");
        if (setting?.Value is null)
            return Ok(new Dictionary<string, string[]>());

        var order = JsonSerializer.Deserialize<Dictionary<string, string[]>>(setting.Value)
                    ?? new Dictionary<string, string[]>();
        return Ok(order);
    }

    /// <summary>Saves plugin display order per media type. Admin only.</summary>
    [HttpPut("plugin-display-order")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> PutPluginDisplayOrder(
        [FromBody] Dictionary<string, string[]> order)
    {
        var json     = JsonSerializer.Serialize(order);
        var existing = await _db.AppSettings.FindAsync("plugin_display_order.config");

        if (existing is null)
            _db.AppSettings.Add(new AppSetting { Key = "plugin_display_order.config", Value = json });
        else
            existing.Value = json;

        await _db.SaveChangesAsync();
        return NoContent();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds the assignable-fields dictionary dynamically from the DB's active media types
    /// and the fields declared by all loaded metadata providers.
    ///
    /// Keys follow "{dbTypeName}" for root levels and "{dbTypeName}.{levelIndex}" for
    /// sub-levels of hierarchical types (TV seasons = "tv.1", music albums = "music.1", …).
    /// Values are the union of <see cref="MediaTypeSupport.SupportedFields"/> /
    /// <see cref="MediaTypeSupport.LevelFields"/> across all plugins, plus "tags" which is
    /// always assignable.  If no plugin declares fields for a level, sensible defaults are used.
    /// </summary>
    private async Task<Dictionary<string, string[]>> BuildAssignableFieldsAsync()
    {
        var dbTypes = await _db.Set<Chronicle.Core.Models.MediaType>()
            .Where(t => t.IsActive)
            .OrderBy(t => t.DisplayName)
            .ToListAsync();

        var allEntries = _pluginRegistry.GetMetadataProviderEntries().ToList();

        var result = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        foreach (var dbType in dbTypes)
        {
            var dbNorm = MediaTypeRegistry.ProviderName(dbType.Name);

            // Collect all MediaTypeSupport entries from plugins that match this DB type.
            var matchingSupport = allEntries
                .SelectMany(e => e.Provider.GetSupportedMediaTypes()
                    .Where(s => string.Equals(
                        MediaTypeRegistry.ProviderName(s.MediaTypeName), dbNorm,
                        StringComparison.OrdinalIgnoreCase)))
                .ToList();

            // Root level (level 0) fields.
            var rootFields = matchingSupport
                .SelectMany(s => s.SupportedFields)
                .Append("tags")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(f => f)
                .ToArray();

            result[dbType.Name] = rootFields.Length > 1
                ? rootFields
                : DefaultFieldsForLevel(0);

            // Sub-level keys for hierarchical types (tv.1, tv.2, music.1, …).
            for (var level = 1; level < dbType.HierarchyLevels; level++)
            {
                var levelKey = $"{dbType.Name}.{level}";
                var capturedLevel = level;

                var levelFields = matchingSupport
                    .SelectMany(s => s.LevelFields?.GetValueOrDefault(capturedLevel) ?? [])
                    .Append("tags")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(f => f)
                    .ToArray();

                result[levelKey] = levelFields.Length > 1
                    ? levelFields
                    : DefaultFieldsForLevel(level);
            }

            // A flat type that groups its items into collections (movies, anime movies, fan edits, games) gets a card of its own for the
            // data of the COLLECTIONS: a movie collection and a game series come from different sources, and no source's order may
            // decide another's (see CollectionAssignment).
            if (CollectionAssignment.AppliesTo(dbType))
                result[CollectionAssignment.KeyFor(dbType.Name)] = CollectionAssignment.FieldsFor(matchingSupport);
        }

        return result;
    }

    private static string[] DefaultFieldsForLevel(int level) => level switch
    {
        0 => ["backdrop_url", "cast", "crew", "genres", "overview", "poster_url", "rating", "runtime_minutes", "tags", "title", "year"],
        1 => ["backdrop_url", "overview", "poster_url", "tags", "title", "year"],
        _ => ["overview", "runtime_minutes", "tags", "title", "year"],
    };

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string GetServiceAccount(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\{serviceName}");
            return key?.GetValue("ObjectName") as string ?? "Unknown";
        }
        catch
        {
            return "Unknown";
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? GetServiceUptime(string serviceName)
    {
        try
        {
            var processes = System.Diagnostics.Process.GetProcessesByName("Chronicle.API");
            if (processes.Length == 0) return null;
            var elapsed = DateTime.UtcNow - processes[0].StartTime.ToUniversalTime();
            return FormatUptime(elapsed);
        }
        catch
        {
            return null;
        }
    }

    private static string FormatUptime(TimeSpan ts)
    {
        if (ts.TotalDays >= 1)
            return $"{(int)ts.TotalDays}d {ts.Hours}h {ts.Minutes}m";
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours}h {ts.Minutes}m";
        return $"{ts.Minutes}m {ts.Seconds}s";
    }
}

public record AppSettingUpdateRequest([Required] string Value);

public record TunableUpdateRequest(double? Value);

public record MetadataAssignmentRequest(
    [Required] Dictionary<string, Dictionary<string, string[]>>? Assignments
);

public record FieldAliasesRequest(
    [Required] Dictionary<string, List<string>>? Aliases
);

public record ServiceStatusDto(
    bool IsInstalled,
    string Status,
    string StartType,
    string Account,
    string? Uptime
);
