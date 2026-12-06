import client, { BACKGROUND_REQUEST } from './client'

export interface PluginDto {
  id: number
  pluginId: string
  name: string
  version: string
  author: string
  description: string | null
  isEnabled: boolean
  installedAt: string
  updatedAt: string
  /** Favicon URL from the plugin's manifest.json. Null when plugin is not loaded. */
  iconUrl: string | null
  /** User-facing hint shown in the Fix Match input. Comes from the plugin manifest. */
  fixMatchHint: string | null
  /** How this plugin's stored id maps to the web page it resolved to (manifest sourceUrls). Null when not loaded or none declared. */
  sourceUrls?: { match: string; url: string }[] | null
  /** Media type names this plugin can enrich (e.g. ["TV", "Movies"]). Empty when not loaded. */
  supportedMediaTypes: string[] | null
  /** Newer version found by the last scheduled update check. Null when up to date. */
  latestVersionAvailable: string | null
  updateCheckedAt: string | null
  /** Short form of the hash of the plugin's files. */
  filesHash?: string | null
  /** The hash before the last change, so a replaced file set is visible. */
  previousFilesHash?: string | null
  filesChangedAt?: string | null
  /** Set when the plugin was NOT loaded because its files changed without Chronicle being told. */
  integrityBlockedAt?: string | null
  /** Setting keys tied to one person's account (manifest account_settings); empty or absent when the plugin holds no personal account. */
  accountSettings?: string[] | null
}

export async function listPlugins(): Promise<PluginDto[]> {
  const res = await client.get<{ data: PluginDto[] }>('/plugins')
  return res.data.data
}

export async function installPlugin(dllPath: string): Promise<PluginDto> {
  const res = await client.post<{ data: PluginDto }>('/plugins', { dllPath })
  return res.data.data
}

export async function enablePlugin(id: number): Promise<void> {
  await client.post(`/plugins/${id}/enable`)
}

export async function disablePlugin(id: number): Promise<void> {
  await client.post(`/plugins/${id}/disable`)
}

export async function uninstallPlugin(id: number): Promise<void> {
  await client.delete(`/plugins/${id}`)
}

export interface PluginHealthResult {
  healthy: boolean | null
  /** Human-readable reason the check failed. Null when healthy. */
  failureReason: string | null
  /** true = unexpected failure (red badge). false = config/auth issue (yellow badge). */
  isCritical: boolean
}

export async function healthCheckPlugin(id: number): Promise<PluginHealthResult> {
  const res = await client.get<{ data: PluginHealthResult }>(`/plugins/${id}/health`)
  return res.data.data
}

export async function updatePluginSettings(
  id: number,
  settings: Record<string, string>,
): Promise<void> {
  await client.put(`/plugins/${id}/settings`, { settings })
}

// SettingType enum values as serialised by the .NET API (integer, not string):
// Text=0, Password=1, Number=2, Boolean=3, Dropdown=4, MultiSelect=5, Url=6, FilePath=7, TextArea=8,
// Notice=9 (a read-only callout, not an input -- holds no value)
export const SettingType = {
  Text: 0,
  Password: 1,
  Number: 2,
  Boolean: 3,
  Dropdown: 4,
  MultiSelect: 5,
  Url: 6,
  FilePath: 7,
  TextArea: 8,
  Notice: 9,
} as const

export type SettingTypeValue = (typeof SettingType)[keyof typeof SettingType]

export interface SettingDefinition {
  key: string
  label: string
  type: SettingTypeValue
  required: boolean
  description?: string
  defaultValue?: string
}

export interface PluginSettingsSchema {
  settings: SettingDefinition[]
}

/** Whose account a plugin is connected as. */
export interface PluginAccountOwner { declared: boolean; ownerUserId: number | null; ownerName: string | null; isMe: boolean }

export async function getPluginAccountOwner(id: number): Promise<PluginAccountOwner> {
  const res = await client.get<{ data: PluginAccountOwner }>(`/plugins/${id}/account-owner`)
  return res.data.data
}

/** "This is my account": binds a plugin whose token is already saved to the signed-in administrator. */
export async function claimPluginAccount(id: number): Promise<void> {
  await client.post(`/plugins/${id}/account-owner`)
}

export async function getPluginSettings(id: number): Promise<Record<string, string>> {
  const res = await client.get<{ data: Record<string, string> }>(`/plugins/${id}/settings`)
  return res.data.data
}

export async function getPluginSettingsSchema(id: number): Promise<PluginSettingsSchema> {
  const res = await client.get<{ data: PluginSettingsSchema }>(`/plugins/${id}/settings-schema`)
  return res.data.data
}

export interface PluginCatalogEntry {
  pluginId: string
  name: string
  description: string
  author: string
  iconUrl: string | null
  githubRepo: string
  assetName: string
  dllName: string
  tags: string[]
  isInstalled: boolean
  version: string
  /** Media types the plugin handles; absent means unknown. */
  supportedMediaTypes?: string[] | null
}

export interface CatalogSource {
  /** Where the list was read from: an address, "last successful copy of ...", or "built-in". */
  source: string
  /** True when the hosted file could not be read and an older copy or the built-in list is in use. */
  usingFallback: boolean
  fetchedAtUtc: string
  error: string | null
  pluginCount: number
}

export async function getCatalogSource(): Promise<CatalogSource> {
  const res = await client.get<{ data: CatalogSource }>('/plugins/catalog/source')
  return res.data.data
}

/** Reads the hosted catalog file again now. */
export async function refreshCatalogSource(): Promise<CatalogSource> {
  const res = await client.post<{ data: CatalogSource }>('/plugins/catalog/refresh')
  return res.data.data
}

/** The plugin catalog, optionally only the plugins that handle one media type (by its internal name). */
export async function listCatalog(mediaType?: string): Promise<PluginCatalogEntry[]> {
  const res = await client.get<{ data: PluginCatalogEntry[] }>('/plugins/catalog', { params: mediaType ? { mediaType } : undefined })
  return res.data.data
}

export async function installFromCatalog(pluginId: string): Promise<PluginDto> {
  const res = await client.post<{ data: PluginDto }>(`/plugins/catalog/${pluginId}/install`)
  return res.data.data
}

/** Approves the plugin's files as they are on disk now (and loads the plugin if it was blocked). */
export async function acceptPluginFiles(pluginId: string): Promise<PluginDto> {
  const res = await client.post<{ data: PluginDto }>(`/plugins/${pluginId}/accept-files`)
  return res.data.data
}

/** Downloads and installs the latest GitHub release over an already-installed plugin. */
export async function updatePluginFromCatalog(pluginId: string): Promise<PluginDto> {
  const res = await client.post<{ data: PluginDto }>(`/plugins/catalog/${pluginId}/update`)
  return res.data.data
}

export interface PluginAuthFailure {
  pluginId: string
  pluginName: string
  dbId: number | null
  /** What the plugin said about its latest failure, when it said anything. */
  message?: string | null
}

export async function getAuthFailures(): Promise<PluginAuthFailure[]> {
  const res = await client.get<{ data: PluginAuthFailure[] }>('/plugins/auth-failures', BACKGROUND_REQUEST)
  return res.data.data
}

export interface MetadataPreview {
  externalId: string
  title: string
  overview: string | null
  posterUrl: string | null
}

/**
 * Looks up metadata for an ID or URL against a specific plugin (by DB id) without
 * attaching it to any media item — used to preview/prefill a form (e.g. pasting a TMDB
 * collection URL before creating the collection) ahead of the real Fix Match/create call.
 */
export async function previewPluginMetadata(pluginDbId: number, idOrUrl: string): Promise<MetadataPreview> {
  const res = await client.get<{ data: MetadataPreview }>(`/plugins/${pluginDbId}/metadata`, {
    params: { externalId: idOrUrl },
  })
  return res.data.data
}
