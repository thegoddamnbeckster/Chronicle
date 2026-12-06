using System.Reflection;
using System.Text.Json;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using Serilog;

namespace Chronicle.Services.Plugins;

/// <summary>
/// Thread-safe in-process plugin registry.
/// Loads plugin assemblies into isolated <see cref="PluginLoadContext"/> instances
/// and exposes discovered <see cref="IMetadataProvider"/> and <see cref="IWidgetPlugin"/>
/// instances to the rest of the application.
/// </summary>
public sealed class PluginRegistry : IPluginRegistry, IDisposable
{
    private readonly ILogger _log = Log.ForContext<PluginRegistry>();
    private readonly Dictionary<int, LoadedPlugin> _plugins = [];
    private readonly object _lock = new();
    // Global load gate: serialises all LoadPluginAsync calls so that two concurrent
    // reloads (e.g. scheduled + manual /reload) don't race on the _plugins dictionary.
    // Intentionally global rather than per-plugin — startup loads ~7 plugins sequentially
    // (each takes < 1 s) so the throughput cost is negligible vs. added lock complexity.
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    /// <inheritdoc/>
    public IReadOnlyList<IMetadataProvider> GetMetadataProviders()
    {
        lock (_lock)
            return _plugins.Values.SelectMany(p => p.MetadataProviders).ToList();
    }

    /// <inheritdoc/>
    public IReadOnlyList<(string PluginId, IMetadataProvider Provider, string? IconUrl)> GetMetadataProviderEntries()
    {
        lock (_lock)
            return _plugins.Values
                .SelectMany(p => p.MetadataProviders.Select(m => (p.Manifest.PluginId, m, p.Manifest.IconUrl)))
                .ToList();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Matches against the <b>manifest</b> plugin ID stored in <see cref="LoadedPlugin.Manifest"/>,
    /// not the DLL's <see cref="IMetadataProvider.PluginId"/> property. This means a pre-built plugin
    /// whose DLL returns a legacy ID (e.g. "tmdb") is still found when called with the canonical
    /// manifest ID (e.g. "chronicle.plugin.tmdb").
    /// </remarks>
    public IMetadataProvider? GetMetadataProvider(string pluginId)
    {
        lock (_lock)
            return _plugins.Values
                .Where(p => string.Equals(p.Manifest.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
                .SelectMany(p => p.MetadataProviders)
                .FirstOrDefault();
    }

    /// <inheritdoc/>
    public PluginManifest? GetManifest(string pluginId)
    {
        lock (_lock)
            return _plugins.Values.FirstOrDefault(p => string.Equals(p.Manifest.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))?.Manifest;
    }

    /// <inheritdoc/>
    public IReadOnlyList<IWidgetPlugin> GetWidgetPlugins()
    {
        lock (_lock)
            return _plugins.Values.SelectMany(p => p.WidgetPlugins).ToList();
    }

    /// <inheritdoc/>
    public IReadOnlyList<IImportProvider> GetImportProviders()
    {
        lock (_lock)
            return _plugins.Values.SelectMany(p => p.ImportProviders).ToList();
    }

    /// <inheritdoc/>
    public IImportProvider? GetImportProvider(string pluginId)
    {
        lock (_lock)
            return _plugins.Values
                .Where(p => string.Equals(p.Manifest.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
                .SelectMany(p => p.ImportProviders)
                .FirstOrDefault();
    }

    /// <inheritdoc/>
    public IReadOnlyList<IReportPlugin> GetReportPlugins()
    {
        lock (_lock)
            return _plugins.Values.SelectMany(p => p.ReportPlugins).ToList();
    }

    /// <inheritdoc/>
    public IReadOnlyList<IMediaLocator> GetMediaLocators()
    {
        lock (_lock)
            return _plugins.Values.SelectMany(p => p.MediaLocators).ToList();
    }

    /// <inheritdoc/>
    public IReadOnlyList<IFileScannerPlugin> GetFileScannerPlugins()
    {
        lock (_lock)
            return _plugins.Values.SelectMany(p => p.FileScannerPlugins).ToList();
    }

    /// <inheritdoc/>
    public IReadOnlyList<IThemePlugin> GetThemePlugins()
    {
        lock (_lock)
            return _plugins.Values.SelectMany(p => p.ThemePlugins).ToList();
    }

    /// <inheritdoc/>
    public IReadOnlyList<LoadedPlugin> GetLoadedPlugins()
    {
        lock (_lock)
            return _plugins.Values.ToList();
    }

    /// <inheritdoc/>
    public IReadOnlyList<IPluginTask> GetPluginTasks()
    {
        lock (_lock)
            return _plugins.Values.SelectMany(p => p.PluginTasks).ToList();
    }

    /// <inheritdoc/>
    public IPluginTask? GetPluginTask(string pluginId, string taskId)
    {
        lock (_lock)
            return _plugins.Values
                .Where(p => string.Equals(p.Manifest.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
                .SelectMany(p => p.PluginTasks)
                .FirstOrDefault(t => string.Equals(t.TaskId, taskId, StringComparison.OrdinalIgnoreCase));
    }

    /// <inheritdoc/>
    public async Task<LoadedPlugin> LoadPluginAsync(
        int dbId,
        string dllPath,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken ct = default)
    {
        await _loadGate.WaitAsync(ct);
        try
        {
            return await LoadPluginCoreAsync(dbId, dllPath, settings, ct);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private async Task<LoadedPlugin> LoadPluginCoreAsync(
        int dbId,
        string dllPath,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken ct)
    {
        _log.Information("Loading plugin from {DllPath} (db id {DbId})", dllPath, dbId);

        // Read manifest.json from the same directory
        var manifestPath = Path.Combine(Path.GetDirectoryName(dllPath)!, "manifest.json");
        PluginManifest manifest;
        if (File.Exists(manifestPath))
        {
            var json = await File.ReadAllTextAsync(manifestPath, ct);
            manifest = JsonSerializer.Deserialize<PluginManifest>(json)
                ?? throw new InvalidOperationException($"Could not deserialise manifest at {manifestPath}");
        }
        else
        {
            // Synthesise a minimal manifest from the file name if no manifest.json exists
            var baseName = Path.GetFileNameWithoutExtension(dllPath);
            manifest = new PluginManifest
            {
                PluginId = baseName.ToLowerInvariant(),
                Name = baseName,
                Version = "0.0.0",
                Author = "Unknown"
            };
            _log.Warning("No manifest.json found alongside {DllPath} — using defaults", dllPath);
        }
        // A plugin that must make many paced requests to describe one item declares a longer deadline for a call (null clears it).
        ProviderCallGuard.SetPluginTimeout(manifest.PluginId, manifest.CallTimeoutSeconds);
        if (manifest.CallTimeoutSeconds is > 25)
            _log.Information("Plugin {PluginId} declares a call deadline of {Seconds} s (the default is 25 s)", manifest.PluginId, ProviderCallGuard.TimeoutFor(manifest.PluginId).TotalSeconds);

        // Load the DLL bytes into memory so no file handle is held by the ALC.
        // This allows the DLL to be overwritten on disk while the plugin is running,
        // which is what makes hot-deploy possible on Windows without a GC wait.
        var loadContext = new PluginLoadContext(dllPath);
        try
        {
        var dllBytes    = await File.ReadAllBytesAsync(dllPath, ct);
        Assembly assembly;
        using (var ms = new MemoryStream(dllBytes))
            assembly = loadContext.LoadFromStream(ms);

        var providers       = DiscoverAndInstantiate<IMetadataProvider>(assembly, _log);
        var widgets         = DiscoverAndInstantiate<IWidgetPlugin>(assembly, _log);
        var importProviders = DiscoverAndInstantiate<IImportProvider>(assembly, _log);
        var reportPlugins   = DiscoverAndInstantiate<IReportPlugin>(assembly, _log);
        var fileScanners    = DiscoverAndInstantiate<IFileScannerPlugin>(assembly, _log);
        var themePlugins    = DiscoverAndInstantiate<IThemePlugin>(assembly, _log);
        var pluginTasks     = DiscoverAndInstantiate<IPluginTask>(assembly, _log);
        var mediaLocators   = DiscoverAndInstantiate<IMediaLocator>(assembly, _log);

        // A stream-loaded assembly reports an empty Assembly.Location, so a plugin has no
        // way to find its own directory on disk. Hand it one explicitly: a "data" folder next
        // to its DLL/manifest.json, stable across reloads and redeploys (nothing else here
        // ever deletes it), injected into every instance's settings under the reserved
        // IPluginTask.DataDirectorySettingsKey so a custom task and its sibling provider(s)
        // can agree on one path without either hard-coding it.
        var dataDirectory = Path.Combine(Path.GetDirectoryName(dllPath)!, "data");
        try { Directory.CreateDirectory(dataDirectory); }
        catch (Exception ex) { _log.Warning(ex, "Failed to create plugin data directory {Dir}", dataDirectory); }

        var settingsWithDataDir = new Dictionary<string, string>(settings)
        {
            [IPluginTask.DataDirectorySettingsKey] = dataDirectory,
        };

        // Configure all providers with the supplied settings
        foreach (var provider in providers)
        {
            try
            {
                provider.Configure(settingsWithDataDir);
                _log.Information("Configured metadata provider {PluginId}", provider.PluginId);
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Failed to configure metadata provider {PluginId}", provider.PluginId);
            }
        }

        foreach (var ip in importProviders)
        {
            try
            {
                ip.Configure(settingsWithDataDir);
                _log.Information("Configured import provider {PluginId}", ip.PluginId);
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Failed to configure import provider {PluginId}", ip.PluginId);
            }
        }

        foreach (var fs in fileScanners)
        {
            try
            {
                fs.Configure(settingsWithDataDir);
                _log.Information("Configured file scanner {PluginId}", fs.PluginId);
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Failed to configure file scanner {PluginId}", fs.PluginId);
            }
        }

        foreach (var ml in mediaLocators)
        {
            try
            {
                ml.Configure(settingsWithDataDir);
                _log.Information("Configured media locator {PluginId}", ml.PluginId);
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Failed to configure media locator {PluginId}", ml.PluginId);
            }
        }

        foreach (var task in pluginTasks)
        {
            try
            {
                task.Configure(settingsWithDataDir);
                _log.Information("Configured plugin task {TaskId}", task.TaskId);
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Failed to configure plugin task {TaskId}", task.TaskId);
            }
        }

        var loaded = new LoadedPlugin(loadContext, dbId, manifest, providers, widgets,
            importProviders, reportPlugins, fileScanners, themePlugins, pluginTasks, mediaLocators);

        LoadedPlugin? evicted;
        lock (_lock)
        {
            _plugins.TryGetValue(dbId, out evicted);
            _plugins[dbId] = loaded;
        }
        RefreshExternalIdPolicies();
        // Dispose outside the lock: Unload() doesn't need synchronization and
        // holding _lock would block all registry reads during teardown.
        if (evicted is not null)
        {
            evicted.Dispose();
            _log.Information("Replaced existing loaded plugin for db id {DbId}", dbId);
        }

        _log.Information(
            "Plugin loaded: {Name} v{Version} — {Providers} metadata, {Widgets} widget(s), {Import} import, {Reports} report(s), {Scanners} scanner(s), {Themes} theme(s), {Tasks} custom task(s)",
            manifest.Name, manifest.Version, providers.Count, widgets.Count,
            importProviders.Count, reportPlugins.Count, fileScanners.Count, themePlugins.Count, pluginTasks.Count);

        return loaded;
        } // end try
        catch
        {
            // If anything goes wrong after creating the PluginLoadContext, unload it
            // so the isolated ALC is not leaked in memory.
            loadContext.Unload();
            throw;
        }
    }

    /// <inheritdoc/>
    public void UnloadPlugin(int dbId)
    {
        LoadedPlugin? plugin;
        lock (_lock)
        {
            if (!_plugins.Remove(dbId, out plugin))
                return;
        }
        // Dispose outside the lock: Unload() doesn't need synchronization and
        // holding _lock would block all registry reads during teardown.
        plugin.ReleaseInstances(ex => _log.Warning(ex, "A part of the plugin with db id {DbId} did not let go cleanly", dbId));
        plugin.Dispose();
        RefreshExternalIdPolicies();
        _log.Information("Plugin unloaded (db id {DbId})", dbId);
    }

    /// <summary>Rebuilds the external-id policies Chronicle consults from what the loaded providers declare.</summary>
    private void RefreshExternalIdPolicies()
    {
        List<(string PluginId, IMetadataProvider Provider)> providers;
        lock (_lock)
            providers = _plugins.Values
                .SelectMany(p => p.MetadataProviders.Select(m => (PluginId: p.Manifest.PluginId, Provider: m))).ToList();

        var policies = new List<ExternalIdPolicy>();
        foreach (var (pluginId, provider) in providers.Where(x => x.Provider is IExternalIdPolicyProvider))
        {
            try
            {
                var policy = ((IExternalIdPolicyProvider)provider).GetExternalIdPolicy();
                policy.PluginId = pluginId;
                policies.Add(policy);
            }
            catch (Exception ex) { _log.Warning(ex, "A plugin's external id policy could not be read; it is ignored"); }
        }
        ExternalIdPolicies.Load(policies);
        _log.Information("External id policies declared by loaded plugins: {Sources}", policies.Select(p => p.Source).OrderBy(x => x).ToArray());
    }

    public void Dispose()
    {
        List<LoadedPlugin> snapshot;
        lock (_lock)
        {
            snapshot = [.._plugins.Values];
            _plugins.Clear();
        }
        foreach (var p in snapshot)
            p.Dispose();
        _loadGate.Dispose();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static List<T> DiscoverAndInstantiate<T>(Assembly assembly, ILogger log)
        where T : class
    {
        Type[] exportedTypes;
        try
        {
            exportedTypes = assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            // Surface each loader exception individually so the root cause is visible in logs.
            foreach (var loaderEx in ex.LoaderExceptions.Where(e => e is not null))
                log.Error(loaderEx, "Type-load failure in {Assembly}", assembly.FullName);
            exportedTypes = ex.Types.Where(t => t is not null).ToArray()!;
        }

        var results = new List<T>();
        foreach (var type in exportedTypes)
        {
            if (!typeof(T).IsAssignableFrom(type) || type.IsAbstract || type.IsInterface)
                continue;

            try
            {
                var instance = (T)Activator.CreateInstance(type)!;
                results.Add(instance);
                log.Debug("Instantiated {Type} as {Interface}", type.FullName, typeof(T).Name);
            }
            catch (Exception ex)
            {
                log.Error(ex, "Failed to instantiate {Type}", type.FullName);
            }
        }
        return results;
    }
}
