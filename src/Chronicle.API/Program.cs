using System.Globalization;
using System.Security.Claims;
using System.Text;
using Chronicle.API;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Chronicle.API.Authentication;
using Chronicle.Data;
using Chronicle.Services;
using Chronicle.Services.Database;
using Chronicle.Services.Import;
using Chronicle.Services.Plugins;
using Chronicle.Services.Reports;
using Chronicle.Services.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi.Models;
using Serilog;
using Serilog.Events;
using Serilog.Sinks.SystemConsole.Themes;

// ── Bootstrap logger (before host is built) ───────────────────────────────────
// Captures startup errors before full Serilog configuration is ready.
// NOTE: CreateLogger() rather than CreateBootstrapLogger() — using the reloadable
// bootstrap logger causes a "logger already frozen" exception when WebApplicationFactory
// reconstructs the host a second time during integration tests.
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .WriteTo.Console(theme: AnsiConsoleTheme.Code,
        outputTemplate: "{Timestamp:HH:mm:ss} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

// Culture-neutral by design: every parse, format and case change on the server must give the same answer on every machine.
// Under a Turkish or Azeri locale "I".ToLower() is "ı", which silently breaks name and username matching, and a comma-decimal
// locale breaks number parsing. Responses never depend on the host's language, so pin it before anything can run.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

var builder = WebApplication.CreateBuilder(args);

// ── Windows Service support ───────────────────────────────────────────────────
// No-op when running as a console app; activates service lifetime when started
// by the Windows Service Control Manager.
builder.Host.UseWindowsService(options => options.ServiceName = "Chronicle");

// ── Port configuration ────────────────────────────────────────────────────────
// Reads CHRONICLE_API_PORT/CHRONICLE_WEB_PORT env vars, then ports.json (searched upward
// from AppContext.BaseDirectory), then Chronicle's own defaults (7979/8888) -- see
// PortManager.LoadConfig's own doc. AppContext.BaseDirectory, not the process's working
// directory: a Windows Service's CWD defaults to System32, not the install folder (same class
// of gotcha the log path and SQLite path below already work around) -- and it still walks up
// correctly to the repo-root ports.json in dev, just from one level deeper (bin/Debug/net9.0).
// Must happen before any service or host configuration that depends on ports.
var portConfig = PortManager.LoadConfig(AppContext.BaseDirectory);
// Skip port conflict check when running under EF design-time tools (migrations, scaffolding)
// or when running integration tests (WebApplicationFactory sets environment to "Testing").

// The one-shot operator commands (database copy, password recovery, plugin trust) never listen on the port, so they
// must not fail because Chronicle itself is running there.
var isOperatorCommand = args.Any(a =>
    string.Equals(a, DatabaseCopyCommand.Flag, StringComparison.OrdinalIgnoreCase) ||
    string.Equals(a, RecoveryCommand.Flag, StringComparison.OrdinalIgnoreCase) ||
    string.Equals(a, PluginCommand.Flag, StringComparison.OrdinalIgnoreCase));
if (Environment.GetEnvironmentVariable("EF_DESIGN_TIME") != "1" &&
    !builder.Environment.IsEnvironment("Testing") && !isOperatorCommand)
    PortManager.CheckPort(portConfig.Api);
builder.WebHost.UseUrls($"http://0.0.0.0:{portConfig.Api}");
// Injectable so KodiDeviceController can refuse to register a "device" at Chronicle's own
// port -- see that controller's own doc for why (SSRF guard: an authenticated caller could
// otherwise register 127.0.0.1:<this port> as a "Kodi device" and use whatever future feature
// pushes to registered devices to attack Chronicle's own API on a schedule the attacker
// doesn't even need to trigger themselves; the guard is general-purpose).
builder.Services.AddSingleton(portConfig);

// ── Serilog ───────────────────────────────────────────────────────────────────
// Reads retention from appsettings.json ("Serilog:RetainedLogDays").
// Log path uses AppContext.BaseDirectory (next to the exe) so that logs are
// written correctly when running as a Windows service — services start with
// the working directory set to System32, not the install folder.
var retainedLogDays = builder.Configuration.GetValue<int>("Serilog:RetainedLogDays", 30);
var logDir = Path.Combine(AppContext.BaseDirectory, "logs");
var logPath = Path.Combine(logDir, "chronicle-.log");

builder.Host.UseSerilog((ctx, services, cfg) => cfg
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
    // .NET's own IHttpClientFactory logging handlers log every request (success AND failure) at
    // Information, full exception included on failure -- confirmed live (2026-09-11) this
    // produced two near-identical multi-line stack traces per call against an unreachable
    // device (originally observed via the now-removed KodiRpcClient), on top of Chronicle's
    // own one-line warning for the same
    // failure. Warning-and-up only: nothing meaningful is lost (a genuinely unexpected
    // HttpClient problem would still surface at Warning+), and this still applies to every
    // other outbound HttpClient call Chronicle makes, not just that one.
    .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
    .WriteTo.Console(
        theme: AnsiConsoleTheme.Code,
        outputTemplate: "{Timestamp:HH:mm:ss} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
    .WriteTo.File(
        path: logPath,
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: retainedLogDays,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
    .Enrich.FromLogContext());

// ── Database ──────────────────────────────────────────────────────────────────
// Provider is selected by checking (in order):
//   1. "Database:Provider" in appsettings.json  (sqlite | postgresql)
//   2. DATABASE_PROVIDER environment variable
//   3. Connection string shape — starts with "Host=" → PostgreSQL
//   4. Default → SQLite
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Data Source=chronicle.db";

var dbProvider = builder.Configuration.GetValue<string>("Database:Provider")
    ?? Environment.GetEnvironmentVariable("DATABASE_PROVIDER")
    ?? (connectionString.StartsWith("Host=", StringComparison.OrdinalIgnoreCase) ? "postgresql" : "sqlite");

if (!dbProvider.Equals("postgresql", StringComparison.OrdinalIgnoreCase))
{
    // Anchor a relative SQLite path against ContentRootPath, not whatever the process's
    // current working directory happens to be -- root-caused live (2026-09-29): a Windows
    // Service's working directory defaults to System32, not the install folder (the exact
    // same class of gotcha the log path above already works around). Left unrooted, the
    // default "Data Source=chronicle.db" would try to create/open the database inside
    // System32 instead of next to the app. A connection string with an already-absolute
    // path (or Postgres, excluded above) passes through untouched.
    var sqliteBuilder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connectionString);
    if (!Path.IsPathRooted(sqliteBuilder.DataSource))
    {
        sqliteBuilder.DataSource = Path.Combine(builder.Environment.ContentRootPath, sqliteBuilder.DataSource);
        connectionString = sqliteBuilder.ConnectionString;
    }
}

builder.Services.AddDbContext<ChronicleDbContext>((serviceProvider, options) =>
{
    if (dbProvider.Equals("postgresql", StringComparison.OrdinalIgnoreCase))
    {
        // PostgreSQL has its own migration set (column types differ from SQLite's), in its own assembly.
        options.UseNpgsql(connectionString, o => o.MigrationsAssembly(Chronicle.Data.Postgres.PostgresDesignTimeFactory.MigrationsAssembly));
    }
    else
    {
        options.UseSqlite(connectionString);
        // Apply busy_timeout on every new connection so concurrent background tasks
        // wait up to 5 s for the write lock rather than failing immediately.
        // SQLite's scratch files (sorts, index builds, VACUUM) go to a folder beside the database,
        // never %TEMP% - nothing Chronicle produces may sit in a system temp folder.
        var sqliteFile = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connectionString).DataSource;
        var sqliteTemp = string.IsNullOrWhiteSpace(sqliteFile) || sqliteFile.StartsWith(":", StringComparison.Ordinal)
            ? null
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sqliteFile))!, "temp");
        options.AddInterceptors(new SqliteBusyTimeoutInterceptor(sqliteTemp), new SlowCommandLogger(), new LongTransactionLogger());
    }

    // Tells the web UI which library items changed (provider-independent).
    options.AddInterceptors(serviceProvider.GetRequiredService<Chronicle.Services.Live.LibraryChangeInterceptor>());
});

// ── Services ──────────────────────────────────────────────────────────────────
builder.Services.AddScoped<IPasswordHasher, PasswordHasher>();
builder.Services.AddScoped<IApiTokenService, ApiTokenService>();
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<IRegistrationPolicy, RegistrationPolicy>();
builder.Services.AddScoped<IMediaRightsPolicy, MediaRightsPolicy>();
// Singleton so the scoped UserService (writer) and the JWT validation event (reader) share
// one view of which accounts are cut off. Seeded from the database at startup.
builder.Services.AddSingleton<IDeactivatedUserCache, DeactivatedUserCache>();
builder.Services.AddScoped<IMediaService, MediaService>();
builder.Services.AddScoped<ILibraryService, LibraryService>();
builder.Services.AddScoped<IScrobbleService, ScrobbleService>();
builder.Services.AddScoped<IStatsService, StatsService>();
builder.Services.AddScoped<IImportService, ImportService>();
builder.Services.AddScoped<IReportService, ReportService>();
builder.Services.AddScoped<IMediaListService, MediaListService>();
builder.Services.AddScoped<IMergeService, MergeService>();
builder.Services.AddScoped<IMovieCollectionService, MovieCollectionService>();
builder.Services.AddScoped<IBookSeriesService, BookSeriesService>();
builder.Services.AddScoped<SeriesReconcileService>();
builder.Services.AddScoped<IDeviceAuthService, DeviceAuthService>();
// ScanProgressService and ImportProgressService are singletons so the scoped
// FileScanService (writer) and the controller progress endpoints (reader) share the same state.
builder.Services.AddSingleton<ScanProgressService>();
// ImportProgressService tracks the background import-groups task (same pattern).
builder.Services.AddSingleton<ImportProgressService>();
// OverrideResetProgressService tracks the background bulk image-override-reset job (same pattern).
builder.Services.AddSingleton<OverrideResetProgressService>();
// AssignmentConfigCache caches metadata_assignment.config from DB to avoid per-write DB hits.
builder.Services.AddSingleton<AssignmentConfigCache>();
builder.Services.AddSingleton<Chronicle.Services.Security.NetworkAccessService>();
// FieldAliasCache caches metadata_field_aliases.config the same way.
builder.Services.AddSingleton<FieldAliasCache>();
builder.Services.AddScoped<Chronicle.Services.Scan.FolderSignalExtractor>();
builder.Services.AddScoped<Chronicle.Services.Scan.TagSignalExtractor>();
builder.Services.AddScoped<Chronicle.Services.Scan.IScanGroupingService,
                            Chronicle.Services.Scan.ScanGroupingService>();
builder.Services.AddScoped<IFileScanService, FileScanService>();
builder.Services.AddScoped<IScanFolderService, ScanFolderService>();
builder.Services.AddScoped<IMetadataUrlValidator, MetadataUrlValidator>();
builder.Services.AddScoped<IPersonResolutionService, PersonResolutionService>();
builder.Services.AddScoped<IMetadataEnrichmentService, MetadataEnrichmentService>();
builder.Services.AddSingleton<EnrichmentStatsCache>();
builder.Services.AddSingleton<EpisodeTopUpThrottle>();
builder.Services.AddScoped<IShowStructureService, ShowStructureService>();
builder.Services.AddScoped<IDescendantsService, DescendantsService>();
builder.Services.AddScoped<IPluginAccountService, PluginAccountService>();
builder.Services.AddScoped<IMetadataResolutionService, MetadataResolutionService>();
builder.Services.AddScoped<IMetadataContributionService, MetadataContributionService>();
builder.Services.AddSingleton<TagMismatchRematchQueue>();
builder.Services.AddScoped<ISyncOrchestrationService, SyncOrchestrationService>();
builder.Services.AddScoped<Chronicle.Services.Export.IExportService, Chronicle.Services.Export.ExportService>();
builder.Services.AddSingleton<ISyncJobTracker, SyncJobTracker>();
builder.Services.AddScoped<IPluginTaskRunner, PluginTaskRunner>();
builder.Services.AddScoped<Chronicle.Services.ProviderRecords.IProviderRecordJob, Chronicle.Services.ProviderRecords.ProviderRecordJob>();
builder.Services.AddScoped<IKodiDeviceService, KodiDeviceService>();

// ── In-memory cache (used for plugin favicon proxy caching) ───────────────────
builder.Services.AddMemoryCache();

// (Plugin icons are fetched by Helpers/SafeImageFetcher, which refuses private/loopback
// destinations; there is deliberately no general-purpose "favicon" HttpClient any more.)

// ── Named HttpClient for validating metadata-provider image URLs before persisting them ───────
// Short timeout: this runs inline on every enrichment, once per URL field (see
// MetadataUrlValidator), and must not let one slow/dead host stall a whole enrichment batch.
// How Chronicle introduces itself to the sites it calls. The project address is the one in plugins.json's default catalog URL.
const string userAgent = "Chronicle/1.0 (+https://github.com/thegoddamnbeckster/Chronicle)";

// The addresses it checks come from provider responses, so it only connects to public addresses: a provider (or a response
// tampered with in transit) must not be able to aim the server at its own network.
builder.Services.AddHttpClient("url-validation", c =>
{
    c.Timeout = TimeSpan.FromSeconds(8);
    c.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
}).ConfigurePrimaryHttpMessageHandler(() => Chronicle.API.Helpers.SafeImageFetcher.CreateGuardedHandler());

// ── Named HttpClient for GitHub API (plugin catalog downloads) ─────────────────
builder.Services.AddHttpClient("github", c =>
{
    c.Timeout = TimeSpan.FromSeconds(60);
    c.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
    c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    c.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");

    // Optional: authenticate with a GitHub token to raise the rate limit (5 000/hr vs 60/hr)
    // and allow access to repos that require authentication.
    // Configure via `dotnet user-secrets set "GitHub:Token" "<token>"` in Chronicle.API —
    // NOT appsettings.*.json. User secrets live outside the repo entirely (unlike a gitignored
    // file, there's no risk of a future `git add -f` or config restructure re-exposing it).
    var githubToken = builder.Configuration["GitHub:Token"];
    if (!string.IsNullOrWhiteSpace(githubToken))
        c.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", githubToken);
});

// ── Data Protection (plugin settings encryption) ──────────────────────────────
// Keys are persisted under ContentRootPath (project root in dev, publish dir in
// production) so they survive both restarts AND clean rebuilds. AppContext.BaseDirectory
// points to bin/Debug/net9.0/ which is wiped on rebuild, silently invalidating all
// encrypted plugin credentials.
// SetApplicationName locks the key ring to this app so keys are not accidentally
// shared with other ASP.NET Core apps on the same machine.
var keysDir = new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, "keys"));
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(keysDir)
    .SetApplicationName("Chronicle");
builder.Services.AddSingleton<IPluginSettingsProtector, PluginSettingsProtector>();

// ── Plugin system ─────────────────────────────────────────────────────────────
// PluginRegistry is a singleton — it holds the in-process AssemblyLoadContexts.
// PluginService is scoped so it can access the request-scoped DbContext.
// PluginHostService loads all enabled plugins from the database on startup.
builder.Services.AddSingleton<IPluginRegistry, PluginRegistry>();
builder.Services.AddScoped<IPluginService, PluginService>();
builder.Services.AddScoped<IPluginIntegrity, PluginIntegrity>();
builder.Services.AddHostedService<PluginHostService>();

// ── Scheduled background tasks ────────────────────────────────────────────────
// System IScheduledTask implementations are registered as singletons so the same
// instance is shared between IScheduledTask (consumed by TaskSchedulerService) and
// any additional service interfaces.

// The three duplicate passes are plain singletons; ONE scheduled task runs them all in order.
builder.Services.AddSingleton<DuplicateCleanupService>();
builder.Services.AddSingleton<DuplicateCandidateScanService>();
builder.Services.AddSingleton<DuplicatePersonAutoResolveService>();
builder.Services.AddSingleton<IScheduledTask, DuplicateMaintenanceTask>();

// The three repair passes are plain singletons; ONE scheduled task runs them all in order.
builder.Services.AddSingleton<MovieFileYearRepairService>();
builder.Services.AddSingleton<ImplausibleYearRepairService>();
builder.Services.AddSingleton<NestedMovieRepairService>();
builder.Services.AddSingleton<MisparentedChildRepairService>();
builder.Services.AddSingleton<InvertedHierarchyRepairService>();
builder.Services.AddSingleton<WrongTypeContainerRepairService>();
builder.Services.AddSingleton<AudiobookSeriesNumberRepairService>();
builder.Services.AddSingleton<SeriesSlotTwinRepairService>();
builder.Services.AddSingleton<UserMergeRestoreService>();
builder.Services.AddSingleton<StubFlagRepairService>();
builder.Services.AddSingleton<MisattachedSeriesRepairService>();
builder.Services.AddSingleton<GhostItemRepairService>();
builder.Services.AddSingleton<AlbumNameYearRepairService>();
builder.Services.AddSingleton<VectorPosterRepairService>();
builder.Services.AddSingleton<SeriesFragmentRepairService>();
builder.Services.AddSingleton<UnknownSeriesRepairService>();
builder.Services.AddSingleton<BookTitleFragmentRepairService>();
builder.Services.AddSingleton<LegacyNfoPurgeService>();
builder.Services.AddSingleton<NormalizedNameLooseBackfillService>();
builder.Services.AddSingleton<PersonNameKeyBackfillService>();
builder.Services.AddSingleton<SeriesNameFragmentRepairService>();
builder.Services.AddSingleton<PersonFullCreditsService>();
builder.Services.AddSingleton<MovieExternalIdRepairService>();
builder.Services.AddSingleton<PersonIdentitySplitService>();
builder.Services.AddSingleton<YearOverviewArticleSplitService>();
builder.Services.AddSingleton<LibraryIntegrityRepairService>();
builder.Services.AddSingleton<IScheduledTask>(
    sp => sp.GetRequiredService<LibraryIntegrityRepairService>());

builder.Services.AddSingleton<ScheduledScanService>();
builder.Services.AddSingleton<IScheduledTask>(
    sp => sp.GetRequiredService<ScheduledScanService>());

builder.Services.AddSingleton<RebuildMovieCollectionsService>();
builder.Services.AddSingleton<IScheduledTask>(
    sp => sp.GetRequiredService<RebuildMovieCollectionsService>());

builder.Services.AddSingleton<TagMismatchRematchTask>();
builder.Services.AddSingleton<IScheduledTask>(
    sp => sp.GetRequiredService<TagMismatchRematchTask>());

// Passes of the library integrity repair task, not tasks of their own.
builder.Services.AddSingleton<MissingSourceReconciliationService>();
builder.Services.AddSingleton<TitleSanitizationService>();
builder.Services.AddSingleton<AlternateNameAliasService>();

// Database backups / restore / maintenance (Settings -> Database) and their scheduled tasks.
builder.Services.AddSingleton<IDatabaseAdminService, DatabaseAdminService>();
// Live library updates (which items changed) and the notification bell.
builder.Services.AddSingleton<Chronicle.Services.Live.LibraryChangeFeed>();
builder.Services.AddSingleton<Chronicle.Services.Live.LibraryChangeInterceptor>();
builder.Services.AddScoped<Chronicle.Services.Notifications.INotificationService, Chronicle.Services.Notifications.NotificationService>();
builder.Services.AddSingleton<IAppRestart, AppRestart>();
builder.Services.AddSingleton<IScheduledTask, DatabaseBackupTask>();
builder.Services.AddSingleton<IScheduledTask, DatabaseHeavyMaintenanceTask>();

builder.Services.AddSingleton<IPluginCatalogSource, PluginCatalogSource>();
builder.Services.AddSingleton<PluginCatalogService>();

builder.Services.AddSingleton<PluginUpdateCheckService>();
builder.Services.AddSingleton<IScheduledTask>(
    sp => sp.GetRequiredService<PluginUpdateCheckService>());

builder.Services.AddSingleton<Chronicle.Services.ITaskPriorityGate, Chronicle.Services.TaskPriorityGate>();
builder.Services.AddSingleton<TaskSchedulerService>();
builder.Services.AddSingleton<ITaskSchedulerService>(
    sp => sp.GetRequiredService<TaskSchedulerService>());
builder.Services.AddHostedService(
    sp => sp.GetRequiredService<TaskSchedulerService>());

// ── Authentication — session key + API key ────────────────────────────────────
// The web UI signs in with a server-issued session key (Authorization: Bearer chr_sess_...),
// checked against an in-memory store on every request. The store is deliberately not
// persisted: restarting the API ends every session. Scrobblers/Kodi/bridges use X-API-Key.
// The default authorization policy (below) accepts either, so [Authorize] on any controller
// works with both. Design: docs/plans/2026-10-07-session-keys-design.md
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ICachedAppSettings, CachedAppSettings>();
builder.Services.AddSingleton<ISessionPolicyProvider, SessionPolicyProvider>();
builder.Services.AddSingleton<ILoginThrottle, LoginThrottle>();
builder.Services.AddScoped<IEmailSettingsStore, EmailSettingsStore>();
builder.Services.AddSingleton<IEmailSender, MailKitEmailSender>();
builder.Services.AddScoped<IPasswordResetService, PasswordResetService>();
builder.Services.AddSingleton<ResetMailDispatcher>();
builder.Services.AddSingleton(_ => AuthAuditLog.CreateDefault());
builder.Services.AddSingleton<ISessionStore, SessionStore>();
builder.Services.AddHostedService<SessionSweepService>();

// The watchdog (Settings -> Watchdog): a separate windowless helper restarts Chronicle if it stops answering; this
// service switches it on/off and records deliberate shutdowns so they are not "fixed".
builder.Services.AddSingleton(portConfig);
builder.Services.AddSingleton<WatchdogService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WatchdogService>());

builder.Services.AddAuthentication(SessionAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(
        SessionAuthenticationHandler.SchemeName, _ => { })
    .AddScheme<AuthenticationSchemeOptions, SessionCookieAuthenticationHandler>(
        SessionCookieAuthenticationHandler.SchemeName, _ => { })
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
        ApiKeyAuthenticationHandler.SchemeName, _ => { });

// Default policy accepts either Bearer JWT or X-API-Key authentication.
builder.Services.AddAuthorization(options =>
{
    // Routes only a real browser login may use (session management). Named policies, because an
    // [Authorize(AuthenticationSchemes = ...)] attribute is MERGED with the default policy and
    // would still accept an API key.
    options.AddPolicy(AuthPolicies.SessionOnly, p => p
        .AddAuthenticationSchemes(SessionAuthenticationHandler.SchemeName)
        .RequireAuthenticatedUser());
    options.AddPolicy(AuthPolicies.SessionAdmin, p => p
        .AddAuthenticationSchemes(SessionAuthenticationHandler.SchemeName)
        .RequireAuthenticatedUser()
        .RequireRole("Admin"));

    // Image routes an <img> tag loads. A tag cannot send an Authorization header, so these also
    // accept the session cookie (see SessionCookieAuthenticationHandler). Read-only GET routes only.
    options.AddPolicy(AuthPolicies.ImageRead, p => p
        .AddAuthenticationSchemes(
            SessionAuthenticationHandler.SchemeName,
            SessionCookieAuthenticationHandler.SchemeName)
        .RequireAuthenticatedUser());

    options.DefaultPolicy = new AuthorizationPolicyBuilder()
        .AddAuthenticationSchemes(
            SessionAuthenticationHandler.SchemeName,
            ApiKeyAuthenticationHandler.SchemeName)
        .RequireAuthenticatedUser()
        .AddRequirements(new ApiKeyScopeRequirement())   // a scoped API key stays inside its scope
        .Build();
});
builder.Services.AddSingleton<IAuthorizationHandler, ApiKeyScopeHandler>();

// ── Controllers + Swagger ─────────────────────────────────────────────────────
builder.Services.AddHttpContextAccessor();
builder.Services.AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new UtcDateTimeConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "Chronicle API", Version = "v1" });

    // Session key (web UI)
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "Session key from POST /api/v1/auth/login, sent as the Bearer scheme. Example: \"Bearer chr_sess_...\"",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
            },
            Array.Empty<string>()
        }
    });

    // API Key (X-API-Key header)
    c.AddSecurityDefinition("ApiKey", new OpenApiSecurityScheme
    {
        Description = "API key for scrobblers. Supply via the X-API-Key header. Example: \"chr_live_…\"",
        Name = "X-API-Key",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "ApiKey" }
            },
            Array.Empty<string>()
        }
    });
});

// ── CORS ──────────────────────────────────────────────────────────────────────
// Origin derived from ports.json — no URLs need to be manually configured.
builder.Services.AddCors(options =>
{
    options.AddPolicy("Dev", policy => policy
        .WithOrigins($"http://localhost:{portConfig.Web}")
        .AllowAnyHeader()
        .AllowAnyMethod());
});

var app = builder.Build();
ClientTimeZone.Accessor = app.Services.GetRequiredService<IHttpContextAccessor>();

// A database restore is staged by the Database settings page and completed here, before anything
// opens the database file (it is locked while the application runs).
if (!dbProvider.Equals("postgresql", StringComparison.OrdinalIgnoreCase))
{
    var liveDbFile = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connectionString).DataSource;
    if (!string.IsNullOrWhiteSpace(liveDbFile) && !liveDbFile.StartsWith(":", StringComparison.Ordinal))
        Chronicle.Services.Database.PendingRestore.ApplyIfPresent(
            Path.GetFullPath(liveDbFile), message => app.Logger.LogWarning("DATABASE {Message}", message));
}

// Operator command: copy the SQLite database into an empty PostgreSQL database, then exit (see DatabaseCopyCommand).
// Runs BEFORE the startup work below so that nothing writes to the database being copied from.
if (DatabaseCopyCommand.ParseTarget(args) is { } copyTarget)
    return await DatabaseCopyCommand.RunAsync(connectionString, copyTarget, DatabaseCopyCommand.WantsReplace(args), Console.Out);

Log.Information(
    "Database timing: SQLite busy timeout {Busy} ms, command timeout 30 s; a command over {Slow} s and a transaction over {Long} s are logged with their start time and the job that ran them",
    SqliteBusyTimeoutInterceptor.BusyTimeoutMs, SlowCommandLogger.SlowThreshold.TotalSeconds, LongTransactionLogger.LongThreshold.TotalSeconds);

// ── Migrate on startup (skip for InMemory used in tests) ─────────────────────
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
    if (db.Database.IsRelational())
    {
        // WAL mode allows concurrent reads and greatly reduces write contention —
        // multiple background tasks (enrichment, scan, library) can coexist without
        // hitting "database is locked". busy_timeout tells SQLite to retry writes
        // for up to 5 seconds before giving up rather than failing immediately.
        if (db.Database.IsSqlite())
        {
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
            db.Database.ExecuteSqlRaw("PRAGMA busy_timeout=5000;");
        }
        // EF9 acquires an exclusive SQLite lock even when there are no pending
        // migrations, which can hang on Windows. Only call Migrate() when needed.
        if (db.Database.GetPendingMigrations().Any())
            db.Database.Migrate();

        // Keep the query planner's statistics current (it only analyses what is stale or new, e.g. an index a migration just
        // created). Without statistics SQLite ignores a covering index that would answer a query from the index alone.
        if (db.Database.IsSqlite())
            db.Database.ExecuteSqlRaw("PRAGMA optimize;");

        // Provider families (anime -> tv, ...) are read from media_types by code that has no database handle.
        await Chronicle.Services.MediaTypeRegistry.RefreshAsync(db);

        // Seed the cut-off list so suspensions survive a restart. (Deleted accounts need no
        // entry here: any token they hold predates the restart, and a fresh sign-in is
        // impossible once the row is gone.)
        app.Services.GetRequiredService<IDeactivatedUserCache>()
            .Replace(db.Users.Where(u => !u.IsActive).Select(u => u.Id).ToList());

        // Backfill folderPath for items imported before it was wired up.
        var fileScanService = scope.ServiceProvider.GetRequiredService<Chronicle.Services.IFileScanService>();
        await fileScanService.BackfillFolderPathsAsync();

        // Backfill the indexed filename-lookup table for items scraped before it existed --
        // see ScraperController.SearchMovies's own doc for the ~590ms-per-search LIKE-scan
        // cost this table replaces. A no-op after the first successful run (see the method's
        // own doc).
        await fileScanService.BackfillKnownFileNamesAsync();

        // The adjustable policy numbers (Tunables) are read now so the first request already uses an administrator's values.
        await app.Services.GetRequiredService<ICachedAppSettings>().RefreshAsync();

        // One-time removal of all NFO-derived data and the retired Kodi NFO sidecar plugin --
        // must run before PluginHostService (a hosted service, started at app.Run) would
        // otherwise auto-register that plugin's folder again. No-op after the first run.
        await app.Services.GetRequiredService<LegacyNfoPurgeService>().RunOnceAsync();

        // One-time recompute of the loose name key for rows saved before it folded diacritics, so
        // "Córdova"/"Cordova" duplicates become visible to the duplicate scan. No-op after the first run.
        await app.Services.GetRequiredService<NormalizedNameLooseBackfillService>().RunOnceAsync();

        // The name keys that find everyone a credit might be, for people stored before the keys existed. Before anything can
        // record a credit; a no-op after the first run.
        await app.Services.GetRequiredService<PersonNameKeyBackfillService>().RunOnceAsync();

        // NOTE: media_enrichment seeding from external IDs (SeedEnrichmentRowsFromExternalIdsAsync)
        // deliberately does NOT run here. Its per-plugin media-type filter depends on
        // IPluginRegistry.GetMetadataProviderEntries(), but PluginHostService (an IHostedService)
        // hasn't loaded any plugins yet at this point in startup — hosted services only start
        // once app.Run() is reached, further down this file. Calling it here found the registry
        // empty every time, so the "does this plugin support this item's type?" check silently
        // passed everything through (no entry found → filter no-ops), which is exactly how
        // mismatched-type rows (e.g. audiobook items resurrected against SIMKL/TMDB from old
        // stray media_external_ids rows) kept coming back on every restart. It now runs at the
        // end of PluginHostService.StartAsync instead, once the registry is actually populated.

        // Backfill normalized_name for all existing MediaItem rows that don't have it yet.
        // Processed in batches to avoid loading the entire table into memory on first boot.
        int normalizeTotal = 0;
        while (true)
        {
            var batch = await db.MediaItems
                .Where(m => m.NormalizedName == null)
                .OrderBy(m => m.Id)
                .Take(500)
                .ToListAsync(CancellationToken.None);
            if (batch.Count == 0) break;
            foreach (var item in batch)
                item.NormalizedName = Chronicle.Core.Helpers.MediaItemNormalizer.NormalizeName(item.Name);
            await db.SaveChangesAsync(CancellationToken.None);
            normalizeTotal += batch.Count;
        }
        if (normalizeTotal > 0)
            app.Logger.LogInformation("Backfilled normalized_name for {Count} media items", normalizeTotal);
    }
    else
        db.Database.EnsureCreated();
}

// Local recovery: print a one-time password-reset code for a user and exit, without starting the web
// server. Only someone who controls this machine (and so the database file) can run it.
if (RecoveryCommand.ParseUsername(args) is { } recoveryUser)
    return await RecoveryCommand.RunAsync(app.Services, recoveryUser, Console.Out);

// Local recovery: reopen self-service sign-up (locked from Settings -> Users) and exit.
if (UnlockRegistrationCommand.IsRequested(args))
    return await UnlockRegistrationCommand.RunAsync(app.Services, Console.Out);

// Developer/operator command: trust the plugin files currently on disk, then exit.
if (PluginCommand.IsRequested(args))
    return await PluginCommand.RunAsync(app.Services, Console.Out);

// ── Middleware pipeline ───────────────────────────────────────────────────────

// Must run before anything reads Request.Scheme/Request.Host (e.g.
// DeviceAuthController.GetBaseUrl(), used to build the QR/verification URL) --
// otherwise those reflect whatever host:port the backend itself is bound to,
// not the address a reverse proxy (or the Vite dev server) actually fronted it
// with. KnownNetworks/KnownProxies are cleared because Chronicle is self-hosted
// behind whatever the user puts in front of it (nginx, Caddy, a router on a
// different device) -- there's no fixed proxy address to allowlist, same
// tradeoff self-hosted apps like Jellyfin/Sonarr make for this exact scenario.
var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost,
};
forwardedHeadersOptions.KnownNetworks.Clear();
forwardedHeadersOptions.KnownProxies.Clear();

// Security:TrustedProxies - comma/semicolon separated addresses or CIDR ranges of the reverse
// proxy in front of Chronicle (e.g. "172.18.0.0/16" for a Docker network). When set, only those
// sources may supply X-Forwarded-For/Proto/Host, so nobody else can claim an address (which the
// audit log and the login throttle both rely on). When unset the old behaviour is kept - anyone
// may - because the right range depends on how Chronicle is deployed; a warning says so.
var trustedProxies = (builder.Configuration["Security:TrustedProxies"] ?? string.Empty)
    .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
if (trustedProxies.Length > 0)
{
    foreach (var entry in trustedProxies)
    {
        if (entry.Contains('/') && System.Net.IPNetwork.TryParse(entry, out var network))
            forwardedHeadersOptions.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(network.BaseAddress, network.PrefixLength));
        else if (System.Net.IPAddress.TryParse(entry, out var proxy))
            forwardedHeadersOptions.KnownProxies.Add(proxy);
        else
            Log.Warning("Security:TrustedProxies entry '{Entry}' is not an address or CIDR range and was ignored", entry);
    }
}
else
{
    Log.Warning("Security:TrustedProxies is not set: X-Forwarded-For is trusted from ANY client, so a client can " +
                "claim any address in the audit log and dodge per-address login throttling. Set it to your reverse " +
                "proxy's address or network (for example 172.18.0.0/16 for Docker).");
}
// Before the forwarded headers: the access rules decide for themselves whose X-Forwarded-For to believe.
app.UseMiddleware<Chronicle.API.NetworkAccessMiddleware>();
app.UseForwardedHeaders(forwardedHeadersOptions);

// Catch TaskCanceledException / OperationCanceledException caused by the client
// disconnecting mid-request (e.g. navigating away, or a newer request superseding
// an in-flight one) and return 499 (client closed request) instead of letting it
// surface as an alarming unhandled-exception 500 with a full stack trace.
//
// Originally this only suppressed when ctx.RequestAborted.IsCancellationRequested
// was already true at catch time, on the theory that a "real" cancellation
// (DB/HttpClient timeout) should still propagate as a genuine 500. In practice
// that flag isn't reliably set synchronously by the time the exception unwinds
// here (observed: a plain client-side request cancellation on /api/v1/library,
// taking ~400ms -- far under the 5s SQLite busy_timeout, so not a DB timeout --
// still hit the `throw` branch and got logged as a full ERROR). Nothing else in
// this codebase sets up sub-request-level cancellation, so any
// OperationCanceledException/TaskCanceledException caught before a response has
// started is safe to treat as a benign client-side cancellation; a warning-level
// log line keeps it visible without the alarming stack trace.
app.Use(async (ctx, next) =>
{
    ClientTimeZone.Capture(ctx);   // the caller's declared time zone, read by UtcDateTimeConverter both ways
    await next(ctx);
});

// The cancellation catch below is registered AFTER the request logger (further down), not here: the logger wraps everything after it,
// so a catch placed before it never got the exception first and every disconnect was logged as a 500 with a stack trace
// (seen 2026-11-07, GET /api/v1/library/section-ids from a phone).

// Request logging must come before routing so it captures all requests.
app.UseSerilogRequestLogging(options =>
{
    // RemoteIp/UserAgent kept permanently (not a temporary diagnostic) — LAN devices
    // (Kodi add-ons especially) can have intermittent connectivity issues that are
    // otherwise invisible server-side; knowing whether a request reached Kestrel at all,
    // and from where, is worth the extra log width for every request.
    options.MessageTemplate =
        "{RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms " +
        "(RemoteIp={RemoteIp} UserAgent={UserAgent})";
    // The web UI and the monitors poll /api/health every few seconds (6,000 lines a day, nothing in them): logged only when it fails.
    options.GetLevel = (httpContext, _, ex) =>
        ex is not null || httpContext.Response.StatusCode >= 500 ? Serilog.Events.LogEventLevel.Error
        : httpContext.Request.Path.StartsWithSegments("/api/health") && httpContext.Response.StatusCode < 400 ? Serilog.Events.LogEventLevel.Verbose
        : Serilog.Events.LogEventLevel.Information;
    options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
    {
        diagnosticContext.Set("RemoteIp", httpContext.Connection.RemoteIpAddress?.ToString());
        diagnosticContext.Set("UserAgent", httpContext.Request.Headers.UserAgent.ToString());
    };
});

app.Use(async (ctx, next) =>
{
    try
    {
        await next(ctx);
    }
    catch (Exception ex) when (ex is OperationCanceledException or TaskCanceledException)
    {
        if (!ctx.Response.HasStarted)
        {
            Log.Warning("Request to {Path} was canceled (client disconnected or superseded it)", ctx.Request.Path);
            ctx.Response.StatusCode = 499; // Client Closed Request
        }
        else
        {
            throw;
        }
    }
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "Chronicle API v1"));
    app.UseCors("Dev");
}

// Browser hardening for every response: no content-type guessing, no framing (clickjacking), no referrer leaking, and
// nothing a stray base tag, object tag or form post can redirect. The CSP is deliberately limited to those directives:
// the built page carries an inline theme script, and Swagger (development only) needs its own inline scripts.
app.Use(async (ctx, next) =>
{
    ctx.Response.OnStarting(() =>
    {
        var h = ctx.Response.Headers;
        h.TryAdd("X-Content-Type-Options", "nosniff");
        h.TryAdd("X-Frame-Options", "DENY");
        h.TryAdd("Referrer-Policy", "no-referrer");
        h.TryAdd("Permissions-Policy", "camera=(), microphone=(), geolocation=(), payment=(), usb=()");
        h.TryAdd("Cross-Origin-Opener-Policy", "same-origin");
        if (!ctx.Request.Path.StartsWithSegments("/swagger"))
            h.TryAdd("Content-Security-Policy", "frame-ancestors 'none'; object-src 'none'; base-uri 'self'; form-action 'self'");
        return Task.CompletedTask;
    });
    await next(ctx);
});

app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<Chronicle.API.KodiDeviceTouchMiddleware>();

// ── Serve the built React frontend from this same origin ─────────────────────────
// Production only needs to hit one port -- in dev, Vite owns the frontend (its own dev
// server on ports.json's "web" port, proxying /api back to this process) and wwwroot simply
// doesn't exist, so UseStaticFiles/the fallback below are harmless no-ops there. This is also
// why production has no CORS policy configured above (see the Dev-only "Dev" policy): the web
// build is always same-origin with the API in every deployment (Docker, Windows Service).
app.UseStaticFiles();

app.MapControllers();

// Catch-all for React Router's client-side routes (e.g. a deep link to /media/123, which has
// no server-side route of its own) -- anything that isn't an API/Swagger path and isn't a real
// static asset falls through to index.html so the SPA's own router can take over. Scoped away
// from /api and /swagger so a genuinely wrong API path still 404s as an API error instead of
// silently returning an HTML page.
app.MapFallback(async context =>
{
    if (context.Request.Path.StartsWithSegments("/api") ||
        context.Request.Path.StartsWithSegments("/swagger"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    var indexPath = Path.Combine(app.Environment.WebRootPath ?? string.Empty, "index.html");
    if (File.Exists(indexPath))
    {
        context.Response.ContentType = "text/html";
        await context.Response.SendFileAsync(indexPath);
    }
    else
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
    }
});

app.Run();
return Environment.ExitCode;   // 0 normally; AppRestart sets a distinctive code when it asks to be restarted

// Make Program accessible to integration tests
public partial class Program { }
