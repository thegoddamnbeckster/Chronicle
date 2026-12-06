import client, { ApiError } from './client'
import type { ApiResponse, MediaItem, MediaOwnership, MediaTypeOption, TitlePerson } from '@/types'

export async function getMediaTypes(): Promise<MediaTypeOption[]> {
  const { data } = await client.get<ApiResponse<MediaTypeOption[]>>('/media/types')
  return data.data ?? []
}

/** Best matches first. The first page can come back longer than `perPage`: it always holds
 * every exact title match, however many there are. */
export async function searchMedia(
  query: string, mediaTypeId?: number, page = 1, allLevels = false, perPage = 20, signal?: AbortSignal,
): Promise<MediaItem[]> {
  const { data } = await client.get<ApiResponse<MediaItem[]>>('/media/search', {
    params: { query, mediaTypeId, page, perPage, allLevels: allLevels || undefined },
    signal,
  })
  return data.data ?? []
}

export async function getMedia(id: number): Promise<MediaItem> {
  const { data } = await client.get<ApiResponse<MediaItem>>(`/media/${id}`)
  if (!data.success || !data.data) throw new Error(data.error?.message ?? 'Media not found')
  return data.data
}

export async function getMediaChildren(id: number): Promise<MediaItem[]> {
  const { data } = await client.get<ApiResponse<MediaItem[]>>(`/media/${id}/children`)
  return data.data ?? []
}

/** People credited on this title (cast/crew) -- mirror of getPersonCredits, walking the other
 * direction (title -> people rather than person -> titles). A credit still waiting for its person comes back with no id. */
export async function getMediaPeople(id: number): Promise<TitlePerson[]> {
  const { data } = await client.get<ApiResponse<TitlePerson[]>>(`/media/${id}/people`)
  return data.data ?? []
}

/** What the signed-in user has of this title on each platform (hours played, wishlisted ...); empty for anything no library import touched. */
export async function getMediaOwnership(id: number): Promise<MediaOwnership[]> {
  const { data } = await client.get<ApiResponse<MediaOwnership[]>>(`/media/${id}/ownership`)
  return data.data ?? []
}

export async function createMedia(payload: {
  mediaTypeId: number
  parentId?: number
  name: string
  year?: number
  overview?: string
  posterUrl?: string
  runtimeMinutes?: number
  hierarchyLevel?: number
  number?: number
  /** True when creating an intentional collection container (Add Collection page) so the
   *  server can tag it unambiguously even before it has any members or a real TMDB link. */
  isCollection?: boolean
}): Promise<MediaItem> {
  const { data } = await client.post<ApiResponse<MediaItem>>('/media', payload)
  if (!data.success || !data.data) throw new Error(data.error?.message ?? 'Failed to create media')
  return data.data
}

export async function deleteMedia(id: number): Promise<void> {
  await client.delete(`/media/${id}`)
}

export async function refreshMedia(id: number): Promise<MediaItem> {
  try {
    const { data } = await client.post<ApiResponse<MediaItem>>(`/media/${id}/refresh`)
    if (!data.success || !data.data) throw new Error(data.error?.message ?? 'Refresh failed')
    return data.data
  } catch (err: unknown) {
    if (err instanceof ApiError && err.statusCode === 409 && err.errorCode === 'NO_PROVIDER_CONFIGURED') {
      throw new Error('No metadata provider configured. Add an API key in Settings → Plugins.')
    }
    throw err
  }
}

export async function clearMediaExternalId(id: number, source: string): Promise<void> {
  await client.delete(`/media/${id}/external-ids/${encodeURIComponent(source)}`)
}

export async function suppressMediaMatch(id: number, source: string): Promise<void> {
  await client.post(`/media/${id}/suppress/${encodeURIComponent(source)}`)
}

export async function changeMediaType(id: number, mediaTypeId: number): Promise<void> {
  await client.post(`/media/${id}/change-type`, { mediaTypeId })
}

export async function unparentFromCollection(id: number): Promise<MediaItem> {
  const { data } = await client.post<ApiResponse<MediaItem>>(`/media/${id}/unparent`)
  if (!data.success || !data.data) throw new Error(data.error?.message ?? 'Failed to remove from collection')
  return data.data
}

export async function reparentToCollection(id: number, collectionId: number): Promise<MediaItem> {
  const { data } = await client.post<ApiResponse<MediaItem>>(`/media/${id}/reparent`, { collectionId })
  if (!data.success || !data.data) throw new Error(data.error?.message ?? 'Failed to add to collection')
  return data.data
}

/** Removes a book from its series, back to a standalone book under its author. NOT sticky --
 *  the book is fully auto-manageable by the Hardcover series reconcile pass again afterward,
 *  the same as unparentFromCollection for a movie. */
export async function unparentFromSeries(id: number): Promise<MediaItem> {
  const { data } = await client.post<ApiResponse<MediaItem>>(`/media/${id}/unparent-series`)
  if (!data.success || !data.data) throw new Error(data.error?.message ?? 'Failed to remove from series')
  return data.data
}

/** Manually places a standalone book into an existing series by the same author. */
export async function reparentToSeries(id: number, seriesId: number): Promise<MediaItem> {
  const { data } = await client.post<ApiResponse<MediaItem>>(`/media/${id}/reparent-series`, { seriesId })
  if (!data.success || !data.data) throw new Error(data.error?.message ?? 'Failed to add to series')
  return data.data
}

export interface CollectionSummary {
  id: number
  name: string
  posterUrl: string | null
  itemCount: number
  mediaTypeId: number
}

export async function getCollections(): Promise<CollectionSummary[]> {
  const { data } = await client.get<ApiResponse<CollectionSummary[]>>('/media/collections')
  return data.data ?? []
}

/**
 * Pins a manually-chosen value for one canonical field (e.g. "poster_url") on an item — it
 * wins over the plugin-priority resolution walk in every future refresh/sync until cleared.
 * Returns the fully re-resolved item so callers can update their cache without a refetch.
 */
export async function setMediaOverride(
  id: number,
  field: string,
  url: string,
  sourcePluginId?: string,
  sourceType?: string,
): Promise<MediaItem> {
  const { data } = await client.put<ApiResponse<MediaItem>>(
    `/media/${id}/overrides/${encodeURIComponent(field)}`,
    { url, sourcePluginId, sourceType },
  )
  if (!data.success || !data.data) throw new Error(data.error?.message ?? 'Failed to set override')
  return data.data
}

/** Clears one field's override on an item (idempotent). Returns the re-resolved item. */
export async function clearMediaOverride(id: number, field: string): Promise<MediaItem> {
  const { data } = await client.delete<ApiResponse<MediaItem>>(
    `/media/${id}/overrides/${encodeURIComponent(field)}`,
  )
  if (!data.success || !data.data) throw new Error(data.error?.message ?? 'Failed to clear override')
  return data.data
}

/** Clears every override on an item. Returns the re-resolved item. */
export async function clearAllMediaOverrides(id: number): Promise<MediaItem> {
  const { data } = await client.delete<ApiResponse<MediaItem>>(`/media/${id}/overrides`)
  if (!data.success || !data.data) throw new Error(data.error?.message ?? 'Failed to clear overrides')
  return data.data
}

export interface OverrideResetProgress {
  isRunning: boolean
  isComplete: boolean
  scope: string | null
  processed: number
  cleared: number
  error: string | null
}

/** Starts a background job clearing every image/field override for a media type. Admin only. */
export async function resetOverridesForMediaType(mediaTypeId: number): Promise<void> {
  await client.post(`/media/overrides/reset-media-type/${mediaTypeId}`)
}

/** Starts a background job clearing every image/field override library-wide. Admin only. */
export async function resetAllOverrides(confirmationToken: string): Promise<void> {
  await client.post('/media/overrides/reset-all', { confirmationToken })
}

/** Starts a background job clearing overrides for one item and every descendant — a
 *  collection and its members, a show and its seasons/episodes. Admin only. */
export async function resetOverridesForSubtree(id: number): Promise<void> {
  await client.post(`/media/${id}/overrides/reset-subtree`)
}

/** Polls the state of the current (or most recent) bulk override-reset job. */
export async function getOverrideResetProgress(): Promise<OverrideResetProgress> {
  const { data } = await client.get<ApiResponse<OverrideResetProgress>>('/media/overrides/reset-progress')
  if (!data.data) throw new Error('Failed to fetch reset progress')
  return data.data
}

/**
 * Refreshes metadata for a single item from a specific plugin.
 * If `input` is provided, performs a Fix Match (overrides external ID lookup).
 * If `input` is omitted/null, re-fetches using the item's existing stored external ID.
 */
export async function refreshMediaForPlugin(
  id: number,
  pluginId: string,
  input?: string,
): Promise<MediaItem> {
  try {
    const body = input !== undefined ? { input } : undefined
    const { data } = await client.post<ApiResponse<MediaItem>>(
      `/media/${id}/refresh/${encodeURIComponent(pluginId)}`,
      body,
    )
    if (!data.success || !data.data) throw new Error(data.error?.message ?? 'Refresh failed')
    return data.data
  } catch (err: unknown) {
    if (err instanceof ApiError && err.statusCode === 409 && err.errorCode === 'NO_PROVIDER_CONFIGURED') {
      throw new Error('No metadata provider configured. Add an API key in Settings → Plugins.')
    }
    throw err
  }
}

/**
 * Fetches a third-party image through the server-side poster proxy as a Blob. The proxy needs
 * the session key, which an <img src> can't send, so callers turn the Blob into an object URL.
 */
export async function fetchProxiedPoster(url: string): Promise<Blob> {
  const { data } = await client.get<Blob>('/media/poster-proxy', {
    params: { url },
    responseType: 'blob',
  })
  return data
}

export interface RelatedFile {
  id: number
  path: string
  kind: string
  sizeBytes: number | null
  discoveredAt: string
  /** Set when a later scan no longer found the file. */
  missingSince: string | null
}

/** Subtitles, artwork and extras recorded for an item by scans that had bundling on. */
export async function getRelatedFiles(mediaId: number): Promise<RelatedFile[]> {
  const { data } = await client.get<ApiResponse<RelatedFile[]>>(`/media/${mediaId}/related-files`)
  return data.data ?? []
}

export interface MediaFile {
  path: string
  /** "file" or "folder" (an album or book folder is recorded as one path). */
  type: string
  /** False when the path is no longer on disk. */
  exists: boolean
  sizeBytes: number | null
  modifiedUtc: string | null
}

/** Every file or folder the scanner recorded for the item, with whether it is still on disk. */
export async function getMediaFiles(mediaId: number): Promise<MediaFile[]> {
  const { data } = await client.get<ApiResponse<MediaFile[]>>(`/media/${mediaId}/files`)
  return data.data ?? []
}
