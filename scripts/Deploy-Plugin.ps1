<#
.SYNOPSIS
    Hot-deploys an updated plugin DLL to a running Chronicle API without restarting it.

.DESCRIPTION
    Builds the plugin project, calls POST /api/v1/plugins/{id}/unload to release the
    file lock, copies the new DLL, then calls POST /api/v1/plugins/{id}/reload.
    The API stays up throughout. Requires a valid session key or API key (pass via -Token or set
    $env:CHRONICLE_TOKEN).

.PARAMETER PluginId
    The plugin manifest ID, e.g. "chronicle.plugin.fanedit"

.PARAMETER ApiBase
    API base URL. Defaults to http://localhost:7979

.PARAMETER Token
    Session key or API key, sent as a bearer token. Falls back to $env:CHRONICLE_TOKEN.

.PARAMETER Release
    Build in Release configuration (default: Debug).

.EXAMPLE
    .\Deploy-Plugin.ps1 chronicle.plugin.fanedit
    .\Deploy-Plugin.ps1 chronicle.plugin.trakt -Release
#>
param(
    [Parameter(Mandatory)]
    [string]$PluginId,

    [string]$ApiBase = "http://localhost:7979",

    [string]$Token = $env:CHRONICLE_TOKEN,

    [switch]$Release
)

$ErrorActionPreference = "Stop"

$RepoRoot   = Split-Path $PSScriptRoot -Parent
$PluginsDir = Join-Path $RepoRoot "src\Chronicle.API\plugins"
$Config     = if ($Release) { "Release" } else { "Debug" }

# ── Map plugin ID to project ──────────────────────────────────────────────────
$PluginMap = @{
    "chronicle.plugin.fanedit"     = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.FanEdit\Chronicle.Plugin.FanEdit.csproj"
        DllName = "Chronicle.Plugin.FanEdit.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.fanedit"
    }
    "chronicle.plugin.moviesremastered" = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.MoviesRemastered\Chronicle.Plugin.MoviesRemastered.csproj"
        DllName = "Chronicle.Plugin.MoviesRemastered.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.moviesremastered"
    }
    "chronicle.plugin.trakt"       = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.Trakt\Chronicle.Plugin.Trakt.csproj"
        DllName = "Chronicle.Plugin.Trakt.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.trakt"
    }
    "chronicle.plugin.simkl"       = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.Simkl\Chronicle.Plugin.Simkl.csproj"
        DllName = "Chronicle.Plugin.Simkl.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.simkl"
    }
    "chronicle.plugin.musicbrainz" = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.MusicBrainz\Chronicle.Plugin.MusicBrainz.csproj"
        DllName = "Chronicle.Plugin.MusicBrainz.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.musicbrainz"
    }
    "chronicle.plugin.tmdb"        = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.TMDB\Chronicle.Plugin.TMDB.csproj"
        DllName = "Chronicle.Plugin.TMDB.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.tmdb"
    }
    "chronicle.plugin.hardcover"   = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.Hardcover\Chronicle.Plugin.Hardcover.csproj"
        DllName = "Chronicle.Plugin.Hardcover.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.hardcover"
    }
    "chronicle.plugin.fanarttv"    = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.FanartTV\Chronicle.Plugin.FanartTV.csproj"
        DllName = "Chronicle.Plugin.FanartTV.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.fanarttv"
    }
    "chronicle.plugin.omdb"        = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.OMDb\Chronicle.Plugin.OMDb.csproj"
        DllName = "Chronicle.Plugin.OMDb.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.omdb"
    }
    "chronicle.plugin.openlibrary" = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.OpenLibrary\Chronicle.Plugin.OpenLibrary.csproj"
        DllName = "Chronicle.Plugin.OpenLibrary.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.openlibrary"
    }
    "chronicle.plugin.googlebooks" = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.GoogleBooks\Chronicle.Plugin.GoogleBooks.csproj"
        DllName = "Chronicle.Plugin.GoogleBooks.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.googlebooks"
    }
    "chronicle.plugin.deezer"      = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.Deezer\Chronicle.Plugin.Deezer.csproj"
        DllName = "Chronicle.Plugin.Deezer.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.deezer"
    }
    "chronicle.plugin.discogs"     = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.Discogs\Chronicle.Plugin.Discogs.csproj"
        DllName = "Chronicle.Plugin.Discogs.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.discogs"
    }
    "chronicle.plugin.arr"         = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.Arr\Chronicle.Plugin.Arr.csproj"
        DllName = "Chronicle.Plugin.Arr.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.arr"
    }
    "chronicle.plugin.theaudiodb"  = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.TheAudioDB\Chronicle.Plugin.TheAudioDB.csproj"
        DllName = "Chronicle.Plugin.TheAudioDB.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.theaudiodb"
    }
    "chronicle.plugin.igdb"        = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.IGDB\Chronicle.Plugin.IGDB.csproj"
        DllName = "Chronicle.Plugin.IGDB.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.igdb"
    }
    "chronicle.plugin.steam"       = @{
        Project = Join-Path (Split-Path $RepoRoot -Parent) "Chronicle.Plugin.Steam\Chronicle.Plugin.Steam.csproj"
        DllName = "Chronicle.Plugin.Steam.dll"
        OutDir  = Join-Path $PluginsDir "chronicle.plugin.steam"
    }
}

if (-not $PluginMap.ContainsKey($PluginId)) {
    Write-Error "Unknown plugin ID '$PluginId'. Known IDs: $($PluginMap.Keys -join ', ')"
    exit 1
}

$p = $PluginMap[$PluginId]

if (-not (Test-Path $p.Project)) {
    Write-Error "Project not found: $($p.Project)"
    exit 1
}

# ── Step 1: Build ─────────────────────────────────────────────────────────────
Write-Host "Building $PluginId ($Config)..." -ForegroundColor Cyan
dotnet build $p.Project -c $Config --no-restore -v quiet
if ($LASTEXITCODE -ne 0) { Write-Error "Build failed."; exit 1 }

$srcDir = Join-Path (Split-Path $p.Project -Parent) "bin\$Config\net9.0"
$srcDll = Join-Path $srcDir $p.DllName
if (-not (Test-Path $srcDll)) { Write-Error "DLL not found at $srcDll"; exit 1 }

# ── Step 2: Unload (release file lock) ────────────────────────────────────────
if ($Token) {
    Write-Host "Unloading $PluginId from API..." -ForegroundColor Yellow
    try {
        $headers = @{ Authorization = "Bearer $Token"; "Content-Length" = "0" }
        $r = Invoke-RestMethod "$ApiBase/api/v1/plugins/$PluginId/unload" -Method Post -Headers $headers
        Write-Host "  Unloaded: $($r.data.status)" -ForegroundColor DarkYellow
        # Give the GC time to release the PluginLoadContext file lock
        Write-Host "  Waiting for GC to release file lock..." -ForegroundColor DarkGray
        Start-Sleep -Milliseconds 2000
    } catch {
        Write-Warning "Unload call failed ($($_.Exception.Message)) — will copy anyway (API may not be running)"
    }
} else {
    Write-Warning "No token supplied (-Token or `$env:CHRONICLE_TOKEN). Skipping unload — API must not be running."
}

# ── Step 3: Copy DLL + manifest + extra deps ──────────────────────────────────
Write-Host "Copying files to $($p.OutDir)..." -ForegroundColor Cyan
New-Item -ItemType Directory -Path $p.OutDir -Force | Out-Null

# A plugin with a helper program of its own ships it in a "browser" folder beside its DLL.
$srcHelper = Join-Path $srcDir "browser"
if (Test-Path $srcHelper) {
    $dstHelper = Join-Path $p.OutDir "browser"
    if (Test-Path $dstHelper) { Remove-Item $dstHelper -Recurse -Force }
    Copy-Item -Path $srcHelper -Destination $dstHelper -Recurse -Force
}

# Extra dependency DLLs (e.g. HtmlAgilityPack)
Get-ChildItem $srcDir -Filter "*.dll" | Where-Object {
    $_.Name -ne $p.DllName -and
    $_.Name -notlike "Chronicle.*" -and
    $_.Name -notlike "Microsoft.*" -and
    $_.Name -notlike "System.*"
} | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination (Join-Path $p.OutDir $_.Name) -Force
    Write-Host "  + $($_.Name)" -ForegroundColor DarkGray
}

$destDll = Join-Path $p.OutDir $p.DllName
$copied = $false
for ($attempt = 1; $attempt -le 15; $attempt++) {
    try {
        Copy-Item -Path $srcDll -Destination $destDll -Force -ErrorAction Stop
        Write-Host "  + $($p.DllName)" -ForegroundColor Green
        $copied = $true
        break
    } catch {
        if ($attempt -lt 15) {
            Write-Host "  Waiting for file lock to release (attempt $attempt/15)..." -ForegroundColor DarkGray
            Start-Sleep -Milliseconds 1000
        } else {
            throw
        }
    }
}
if (-not $copied) { exit 1 }

$srcManifest = Join-Path $srcDir "manifest.json"
if (Test-Path $srcManifest) {
    Copy-Item -Path $srcManifest -Destination (Join-Path $p.OutDir "manifest.json") -Force
    Write-Host "  + manifest.json" -ForegroundColor Green
}

# ── Step 4: Reload ────────────────────────────────────────────────────────────
if ($Token) {
    Write-Host "Reloading $PluginId in API..." -ForegroundColor Yellow
    try {
        $headers = @{ Authorization = "Bearer $Token"; "Content-Length" = "0" }
        $r = Invoke-RestMethod "$ApiBase/api/v1/plugins/$PluginId/reload" -Method Post -Headers $headers
        Write-Host "  Reloaded: $($r.data.status)" -ForegroundColor Green
    } catch {
        Write-Warning "Reload call failed: $($_.Exception.Message)"
        Write-Host "  Restart the API to pick up the new DLL." -ForegroundColor Yellow
    }
} else {
    Write-Host "Restart the API to pick up the new DLL." -ForegroundColor Yellow
}

Write-Host ""
Write-Host "Done." -ForegroundColor Green
