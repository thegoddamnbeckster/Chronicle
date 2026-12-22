import { ScoresPanel } from '@/components/ScoresPanel'
import { useState, useEffect, useRef, useMemo } from 'react'
import { createPortal } from 'react-dom'
import { useParams, useNavigate, Link, useLocation } from 'react-router-dom'
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import { useCanDeleteMedia } from '@/hooks/useCanDeleteMedia'
import { getMedia, getMediaChildren, getMediaOwnership, getMediaPeople, refreshMedia, deleteMedia, changeMediaType, unparentFromCollection, reparentToCollection, unparentFromSeries, reparentToSeries, getCollections, clearAllMediaOverrides, setMediaOverride, clearMediaOverride, resetOverridesForSubtree, searchMedia } from '@/api/media'
import { getMediaTypes } from '@/api/media'
import { childrenLabel as childrenLabelFor, markLabels, statusLabel } from '@/utils/typeWording'
import { getLibraryEntryForMedia, getLibraryEntriesForMediaIds, getLibrarySectionIds, addToLibrary, updateLibraryEntry, resetWatchProgress, setWatchState, getWatchState } from '@/api/library'
import { posterProgressPercent } from '@/utils/posterProgress'
import { ownershipSummary, ownershipTitle } from '@/utils/ownership'
import { sortChildItems } from '@/utils/childOrder'
import { loadPrefs } from '@/utils/libraryPrefs'
import { loadSortSettings } from '@/utils/sortSettings'
import { listPlugins } from '@/api/plugins'
import { getPluginDisplayOrder, getAppSettings } from '@/api/settings'
import { useAuth } from '@/hooks/useAuth'
import type { LibraryStatus, LibraryEntry } from '@/types'
import { PluginMetadataBox } from '@/components/PluginMetadataBox'
import { PluginFold } from '@/components/PluginFold'
import CollectionMetadataBox from '@/components/CollectionMetadataBox'
import { AdditionalImagesCard } from '@/components/AdditionalImagesCard'
import { SlotGalleryModal } from '@/components/SlotGalleryModal'
import { ImageSlotControls } from '@/components/ImageSlotControls'
import { extractImages, buildSlotLookup, type ImageEntry, type CanonicalSlot, type SlottedImageEntry } from '@/utils/imageExtractor'
import styles from './MediaDetailPage.module.css'
import { IconHdd } from '@/components/FileStatusIcons'
import { PosterImage } from '@/components/PosterImage'
import { FanartImage } from '@/components/FanartImage'
import { ArtTypeTag } from '@/components/ArtTypeTag'
import MergeModal, { type MergeItem } from '@/components/MergeModal'
import { unmergeItem } from '@/api/duplicates'
import { PersonCard } from '@/components/people/PersonCard'
import RelatedFilesBox from '@/components/RelatedFilesBox'
import MediaFilesList from '@/components/MediaFilesList'
import { formatDate, formatDateTime } from '@/utils/displayFormats'

const STATUS_OPTIONS: LibraryStatus[] = [
  'Unwatched', 'PlanToWatch', 'Watching', 'Completed', 'Dropped', 'OnHold', 'Rewatching',
]

/** On-screen/on-record talent -- per-user request (2026-08-30): "only actors, band members
 * or narrators go on top. the remaining cast, crew, whatever go below." A person with any of
 * these roles on this title (alongside possibly others, e.g. an actor who also wrote) lands in
 * the top group; everyone else (director, composer, gaffer, ...) goes in the group below. */
// 'developer' is a game's cast: its type's cast heading is "Developers", so they go in that top group, not under Crew.
const ON_SCREEN_ROLES = new Set(['actor', 'narrator', 'musician', 'vocals', 'playback singer', 'developer'])
const isOnScreenRole = (roles: string[]) => roles.some(r => ON_SCREEN_ROLES.has(r.toLowerCase()))

/**
 * Formats a child's series position for display, preferring the precise (possibly fractional)
 * seriesPosition over the floored `number` -- see MediaItem.seriesPosition's own doc for why
 * two different books can otherwise both show "#1". JS's own number-to-string conversion
 * already drops a trailing ".0" for a whole number (1.0 -> "1"), so no extra formatting is
 * needed to keep the common case looking exactly like it always has.
 */
function formatChildPosition(number: number | null, seriesPosition: number | null | undefined): string | null {
  const value = seriesPosition ?? number
  return value == null ? null : String(value)
}

const LIGHTBOX_SKIP = new Set(['title', 'externalid', 'source', 'totalresults', 'total_results'])

/** `embeddedId`: render this record inside another page (a person's combined page shows its author record this way): no
 *  top navigation and no redirect to the person -- the host page supplies both. The record shows the poster of its own sources. */
export default function MediaDetailPage({ embeddedId }: { embeddedId?: number } = {}) {
  const { id } = useParams<{ id: string }>()
  const embedded = embeddedId != null
  const mediaId = embeddedId ?? Number(id)
  const navigate = useNavigate()
  const location = useLocation()
  const qc = useQueryClient()
  const { user } = useAuth()
  const isAdmin = user?.isAdmin ?? false

  // An embedded record is drawn inside another page: that page's router state (its own Prev/Next list) is not this record's.
  const navState = embedded ? null : (location.state as { listIds?: number[]; listLabel?: string } | null) ?? null

  // Persist navigation state so breadcrumb / up-button navigation (which carries no state) can restore it.
  // Wrapped in try/catch: large libraries can exceed the sessionStorage quota and would otherwise crash.
  useEffect(() => {
    if (navState?.listIds?.length) {
      try {
        sessionStorage.setItem(`chronicle.listNav.${mediaId}`, JSON.stringify(navState))
      } catch {
        // Quota exceeded — silently skip. Prev/Next nav won't persist across a hard refresh,
        // but navigation within the session (where location.state is in memory) still works.
      }
    }
  }, [mediaId, navState])

  // Fall back to sessionStorage when arriving via breadcrumb or direct URL (no location.state)
  const rememberedNavState = (() => {
    if (navState?.listIds?.length) return navState
    try {
      const stored = sessionStorage.getItem(`chronicle.listNav.${mediaId}`)
      return stored ? JSON.parse(stored) as { listIds: number[]; listLabel?: string } : null
    } catch { return null }
  })()

  const { data: item, isLoading, error } = useQuery({
    queryKey: ['media', mediaId],
    queryFn: () => getMedia(mediaId),
    enabled: !isNaN(mediaId),
  })

  // An author who is also a person (same name, same shared ids) lives on one combined page: the person's. The
  // redirect REPLACES this history entry, so Back returns to wherever the user came from instead of bouncing
  // between the two URLs; "Manage library record" on that page links here with ?raw=1 to reach the raw record.
  const linkedPerson = item?.linkedItems?.find(l => l.isPerson)
  const rawRecord = new URLSearchParams(location.search).get('raw') === '1'
  useEffect(() => {
    if (linkedPerson && !rawRecord && !embedded) navigate(`/people/${linkedPerson.itemId}`, { replace: true, state: location.state })
  }, [linkedPerson, rawRecord, embedded, navigate, location.state])

  // What the user has of this title on each platform (Steam hours, a wishlist entry ...). Empty for most items.
  const { data: ownership = [] } = useQuery({
    queryKey: ['media', mediaId, 'ownership'],
    queryFn: async () => (await getMediaOwnership(mediaId)) ?? [],
    enabled: !isNaN(mediaId),
  })

  const { data: children = [] } = useQuery({
    queryKey: ['media', mediaId, 'children'],
    queryFn: () => getMediaChildren(mediaId),
    enabled: !isNaN(mediaId),
  })

  // Per-child progress (episode/season poster bars below) -- batched to just this item's own
  // children, not the whole catalog. See getLibraryEntryForMedia's own doc for why the old
  // approach (fetching every trackable item's library row) doesn't scale.
  const childIdsForLibrary = children.map(c => c.id)
  const { data: childLibraryEntries = [] } = useQuery({
    queryKey: ['library', 'children', mediaId, childIdsForLibrary],
    queryFn: () => getLibraryEntriesForMediaIds(childIdsForLibrary),
    enabled: childIdsForLibrary.length > 0,
  })

  const { data: peopleInvolved = [] } = useQuery({
    queryKey: ['media', mediaId, 'people'],
    queryFn: () => getMediaPeople(mediaId),
    enabled: !isNaN(mediaId),
  })
  const onScreenPeople = peopleInvolved.filter(p => isOnScreenRole(p.roles))
  const otherPeople = peopleInvolved.filter(p => !isOnScreenRole(p.roles))

  // Get the user's library entry for this item (if any)
  const { data: libraryEntry = null } = useQuery({
    queryKey: ['library', 'media', mediaId],
    queryFn: () => getLibraryEntryForMedia(mediaId),
    enabled: !isNaN(mediaId),
  })

  const addMut = useMutation({
    mutationFn: (status: LibraryStatus) => addToLibrary(mediaId, status),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['library'] }),
  })

  const updateMut = useMutation({
    mutationFn: ({ status, rating, clearRating }: { status?: LibraryStatus; rating?: number; clearRating?: boolean }) =>
      updateLibraryEntry(libraryEntry!.id, { status, userRating: rating, clearRating }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['library'] }),
  })

  // ── Reset Watch Progress ─────────────────────────────────────────────────
  // Available to any user for their own entry (same as changing your own status/rating);
  // resetting every user's entry additionally requires Admin + the
  // reset_watch_progress_all_users app setting, checked server-side too -- see
  // LibraryController.ResetWatchProgress.
  // Only admins can ever see/use the all-users checkbox this gates, so only fetch for them --
  // every other viewer of this page (the common case) skips the request entirely.
  const { data: appSettings } = useQuery({
    queryKey: ['appSettings'],
    queryFn: getAppSettings,
    enabled: isAdmin,
  })
  const resetAllUsersEnabled = appSettings?.['reset_watch_progress_all_users'] === 'true'
  const [resetProgressConfirm, setResetProgressConfirm] = useState(false)
  const [resetProgressAllUsers, setResetProgressAllUsers] = useState(false)
  const resetProgressMut = useMutation({
    mutationFn: () => resetWatchProgress(mediaId, resetProgressAllUsers),
    onSuccess: () => {
      setResetProgressConfirm(false)
      setResetProgressAllUsers(false)
      qc.invalidateQueries({ queryKey: ['library'] })
    },
  })

  // ── Mark as watched / unwatched ──────────────────────────────────────────
  // This item and everything under it, for the signed-in user. An item with children asks first.
  const [watchStateConfirm, setWatchStateConfirm] = useState<boolean | null>(null)
  // Under the 'library' key, so a status change, reset or mark on this page re-reads it.
  const { data: watchState } = useQuery({
    queryKey: ['library', 'watch-state', mediaId],
    queryFn: async () => (await getWatchState(mediaId)) ?? null,
    enabled: !isNaN(mediaId),
  })
  const watchStateMut = useMutation({
    mutationFn: (watched: boolean) => setWatchState(mediaId, watched),
    onSuccess: () => {
      setWatchStateConfirm(null)
      qc.invalidateQueries({ queryKey: ['library'] })
      // The "N of M watched" line on child cards, here and on the parent's page, comes with the media itself.
      qc.invalidateQueries({ queryKey: ['media'] })
    },
  })
  const { reset: resetWatchStateMut } = watchStateMut
  useEffect(() => {
    resetWatchStateMut()
    setWatchStateConfirm(null)
  }, [mediaId, resetWatchStateMut])

  const refreshMut = useMutation({
    mutationFn: () => refreshMedia(mediaId),
    onSuccess: (updated) => {
      qc.setQueryData(['media', mediaId], updated)
      qc.invalidateQueries({ queryKey: ['library'] })
      qc.invalidateQueries({ queryKey: ['media', mediaId, 'children'] })
    },
  })

  // React Router reuses this component instance across navigations — reset stale
  // mutation state so the Refresh All button isn't stuck as "Refreshing all…"
  // on a newly-loaded item when the previous item's mutation was still in-flight.
  const { reset: resetRefreshMut } = refreshMut
  useEffect(() => { resetRefreshMut() }, [mediaId, resetRefreshMut])

  // Fetch installed plugins to get iconUrl + fixMatchHint for each plugin box
  const { data: plugins = [] } = useQuery({
    queryKey: ['plugins'],
    queryFn: listPlugins,
    staleTime: 5 * 60 * 1000,
  })

  // Fetch the saved plugin display order (controls which box appears first/last)
  const { data: pluginDisplayOrder = {} } = useQuery({
    queryKey: ['plugin-display-order'],
    queryFn: getPluginDisplayOrder,
    staleTime: 60 * 1000,
  })

  const [deleteConfirm, setDeleteConfirm] = useState(false)
  const canDelete = useCanDeleteMedia()

  const deleteMut = useMutation({
    mutationFn: () => deleteMedia(mediaId),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['library'] })
      // The parent's page reuses this component instance, so the confirm strip would otherwise
      // still be open there.
      setDeleteConfirm(false)
      // Go up one level -- the parent (season -> show, track -> album) -- and only land on the
      // Library when the deleted item was itself a top-level one. replace: the deleted item's own
      // page must not stay in history for Back to return to.
      const parentId = item?.parentId ?? null
      if (parentId != null) {
        qc.invalidateQueries({ queryKey: ['media', parentId] })
        navigate(`/media/${parentId}`, { replace: true })
      } else {
        navigate('/library', { replace: true })
      }
    },
  })

  const unparentMut = useMutation({
    mutationFn: () => unparentFromCollection(mediaId),
    onSuccess: (updated) => {
      qc.setQueryData(['media', mediaId], updated)
      qc.invalidateQueries({ queryKey: ['library'] })
      // Refetch every collection grid (this item's old parent, and this item's own page
      // in compact mode) so the removed item disappears immediately instead of only after
      // a manual reload — matches ['collection', <id>] for whichever collection is mounted.
      qc.invalidateQueries({ queryKey: ['collection'] })
    },
  })

  // ── Add to Collection / Remove from Collection (this item AS the collection root) ──
  // Lives here (not inside CollectionMetadataBox) because a brand-new, still-empty
  // collection has no children yet, and GetCollection 404s until it has at least one --
  // these controls have to work before that's true, so they're driven by getMediaChildren
  // (already fetched above as `children`) rather than the collection endpoint.
  const [addToCollectionOpen, setAddToCollectionOpen] = useState(false)
  const [addToCollectionQuery, setAddToCollectionQuery] = useState('')
  const [removeFromCollectionOpen, setRemoveFromCollectionOpen] = useState(false)

  const { data: addToCollectionResults = [] } = useQuery({
    queryKey: ['addToCollectionSearch', addToCollectionQuery],
    queryFn: async () => {
      if (!addToCollectionQuery.trim()) return []
      return searchMedia(addToCollectionQuery)
    },
    enabled: addToCollectionQuery.trim().length >= 2,
  })

  const reparentMut = useMutation({
    mutationFn: (movieId: number) => reparentToCollection(movieId, mediaId),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['media', mediaId, 'children'] })
      qc.invalidateQueries({ queryKey: ['collection', mediaId] })
      qc.invalidateQueries({ queryKey: ['library'] })
      setAddToCollectionOpen(false)
      setAddToCollectionQuery('')
    },
  })

  // ── Join an Existing Collection (this item is a standalone movie, not yet a collection) ──
  // The inverse of the block above: here `mediaId` (this page's item) is the thing being
  // moved, and the user picks the destination collection. Deliberately a SEPARATE control
  // from "Add to Collection" rather than making that one bidirectional based on context --
  // reparentToCollection(id, collectionId) always means "move id under collectionId", so
  // the two flows just need to pass mediaId in different argument positions. Confirmed via
  // chronicle-20260802.log: using the OTHER control from a childless movie's own page passed
  // the picked collection as `id` and this movie as `collectionId`, reparenting the real
  // collection AS A CHILD of the movie instead of the movie into the collection -- exactly
  // backwards. That control is now gated on children.length > 0 (see below) so it can't be
  // misused this way again; this one is gated on children.length === 0 and does the reparent
  // in the correct direction from the start.
  const [joinCollectionOpen, setJoinCollectionOpen] = useState(false)
  const [joinCollectionQuery, setJoinCollectionQuery] = useState('')

  const { data: allCollections = [] } = useQuery({
    queryKey: ['collections', 'all'],
    queryFn: getCollections,
    enabled: joinCollectionOpen,
  })

  const joinCollectionMut = useMutation({
    mutationFn: (collectionId: number) => reparentToCollection(mediaId, collectionId),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['media', mediaId] })
      qc.invalidateQueries({ queryKey: ['media', mediaId, 'children'] })
      qc.invalidateQueries({ queryKey: ['library'] })
      qc.invalidateQueries({ queryKey: ['collections'] })
      setJoinCollectionOpen(false)
      setJoinCollectionQuery('')
    },
  })

  const removeChildMut = useMutation({
    mutationFn: (childId: number) => unparentFromCollection(childId),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['media', mediaId, 'children'] })
      qc.invalidateQueries({ queryKey: ['collection', mediaId] })
      qc.invalidateQueries({ queryKey: ['library'] })
    },
  })

  // ── Add to Series / Remove from Series (books/audiobooks) ──────────────────────────
  // Mirrors the movie-collection flows above exactly, scoped to the Author->Series->Book
  // hierarchy instead of a flat collection type. Removing is NOT sticky -- see
  // unparentFromSeries's own doc -- the book becomes fully auto-manageable again afterward,
  // same as a movie leaving a collection.
  const [joinSeriesOpen, setJoinSeriesOpen] = useState(false)

  const { data: authorSeriesOptions = [] } = useQuery({
    queryKey: ['media', item?.parentId, 'children'],
    queryFn: () => getMediaChildren(item!.parentId!),
    // Not gated on isBookHierarchyType here -- that check isn't computed until after item is
    // narrowed below, but joinSeriesOpen can only become true from the "Add to a Series" button,
    // which itself only renders when isBookHierarchyType is already true.
    enabled: joinSeriesOpen && item?.parentId != null,
  })
  const seriesOptions = authorSeriesOptions.filter(c => c.id !== mediaId)

  const unparentSeriesMut = useMutation({
    mutationFn: () => unparentFromSeries(mediaId),
    onSuccess: (updated) => {
      qc.setQueryData(['media', mediaId], updated)
      qc.invalidateQueries({ queryKey: ['media', item?.parentId, 'children'] })
      qc.invalidateQueries({ queryKey: ['library'] })
    },
  })

  const joinSeriesMut = useMutation({
    mutationFn: (seriesId: number) => reparentToSeries(mediaId, seriesId),
    onSuccess: (updated) => {
      qc.setQueryData(['media', mediaId], updated)
      qc.invalidateQueries({ queryKey: ['media', item?.parentId, 'children'] })
      qc.invalidateQueries({ queryKey: ['library'] })
      setJoinSeriesOpen(false)
    },
  })

  // ── Merge with… ──────────────────────────────────────────────────────────
  const [mergeSearchOpen, setMergeSearchOpen] = useState(false)
  const [mergeSearchQuery, setMergeSearchQuery] = useState('')
  const [mergeTarget, setMergeTarget] = useState<MergeItem | null>(null)

  const { data: mergeSearchResults = [] } = useQuery({
    queryKey: ['mergeSearch', mergeSearchQuery],
    queryFn: async () => {
      if (!mergeSearchQuery.trim()) return []
      return searchMedia(mergeSearchQuery)
    },
    enabled: mergeSearchQuery.trim().length >= 2,
  })

  const unmergeMut = useMutation({
    mutationFn: ({ mergeId }: { mergeId: number }) => unmergeItem(Number(id), mergeId),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['media', mediaId] })
      qc.invalidateQueries({ queryKey: ['library'] })
    },
  })

  // ── Unmerge panel ────────────────────────────────────────────────────────
  const [unmergeOpen, setUnmergeOpen] = useState(false)
  const [unmergeAllPending, setUnmergeAllPending] = useState(false)

  const handleUnmergeAll = async () => {
    if (!item?.mergeHistory?.length) return
    if (!window.confirm(`Unmerge all ${item.mergeHistory.length} merged items? Each will be recreated as a stub.`)) return
    setUnmergeAllPending(true)
    try {
      for (const merge of item.mergeHistory) {
        await unmergeItem(mediaId, merge.mergeId)
      }
      await qc.invalidateQueries({ queryKey: ['media', mediaId] })
      await qc.invalidateQueries({ queryKey: ['library'] })
      setUnmergeOpen(false)
    } finally {
      setUnmergeAllPending(false)
    }
  }

  // ── Change Type ──────────────────────────────────────────────────────────
  const [changeTypeOpen, setChangeTypeOpen] = useState(false)
  const [changeTypeError, setChangeTypeError] = useState<string | null>(null)
  // After a type change the item moves to a different section of the library.
  // We capture the hash of an adjacent library entry *before* the mutation so
  // the "↑ Library" link can scroll to a nearby item rather than jumping to the
  // top of the page (which loses the user's place entirely).
  const [postChangeAnchor, setPostChangeAnchor] = useState<string | null>(null)

  // Always enabled -- isFlatCollectionType (below) depends on this to gate the
  // Add/Remove-to-Collection buttons, which must be visible on first page load,
  // not just after the user has opened the Change Type panel at least once.
  const { data: mediaTypes = [] } = useQuery({
    queryKey: ['media-types'],
    queryFn: getMediaTypes,
    staleTime: 5 * 60 * 1000,
  })

  // The on-screen group's heading ("Band Members", "Narrators", ...) comes from the media type's own setting.
  const castLabel = mediaTypes.find(t => t.id === item?.mediaTypeId)?.castHeading || 'Cast'

  // Previous/Next follows the list the page was opened from. When it was not opened from one (reached by "up", a
  // breadcrumb, a search, a new tab) the list is worked out instead, so the buttons are always there: an item below
  // the top level takes its parent's children, in the order the grid shows them; a top-level item takes its Library
  // section, in the order and with the filters the Library page currently uses.
  const needsOwnList = !rememberedNavState?.listIds?.length && !!item
  const { data: siblings = [] } = useQuery({
    queryKey: ['media', item?.parentId, 'children'],
    queryFn: () => getMediaChildren(item!.parentId!),
    enabled: needsOwnList && item?.parentId != null,
  })
  const libraryPrefs = useMemo(() => loadPrefs(), [])
  const librarySort = useMemo(() => loadSortSettings(), [])
  const articles = librarySort.ignoreArticles ? librarySort.ignoredArticles : undefined
  const { data: sectionIds = [] } = useQuery({
    queryKey: ['library', 'section-ids', item?.mediaTypeId, libraryPrefs.statusFilter ?? null,
      libraryPrefs.groupMoviesIntoCollections, libraryPrefs.sortBy, libraryPrefs.sortDir, articles ?? null],
    queryFn: () => getLibrarySectionIds({
      mediaTypeId: item!.mediaTypeId,
      status: libraryPrefs.statusFilter,
      includeMoviesInCollections: !libraryPrefs.groupMoviesIntoCollections,
      sortBy: libraryPrefs.sortBy,
      sortDir: libraryPrefs.sortDir,
      ignoreArticles: articles,
    }),
    enabled: needsOwnList && item != null && item.parentId == null,
    staleTime: 5 * 60 * 1000,
  })
  const ownNavState = (() => {
    if (!needsOwnList || !item) return null
    const type = mediaTypes.find(t => t.id === item.mediaTypeId)
    if (item.parentId != null) {
      const ids = sortChildItems(siblings, type?.hierarchyLevels === 1).map(c => c.id)
      return ids.length > 1 ? { listIds: ids, listLabel: childrenLabelFor(type, Math.max(0, (item.ancestors?.length ?? 1) - 1)) } : null
    }
    return sectionIds.length > 1 ? { listIds: sectionIds, listLabel: type?.displayName ?? item.mediaTypeName } : null
  })()
  const effectiveNavState = rememberedNavState ?? ownNavState
  const listIds = effectiveNavState?.listIds ?? []
  const currentIndex = listIds.indexOf(mediaId)
  const prevId = currentIndex > 0 ? listIds[currentIndex - 1] : null
  const nextId = currentIndex < listIds.length - 1 ? listIds[currentIndex + 1] : null

  const changeTypeMut = useMutation({
    mutationFn: (targetTypeId: number) => changeMediaType(mediaId, targetTypeId),
    onMutate: () => {
      // Snapshot the adjacent item using whatever the Library page has already cached (best
      // effort, partial key match) -- not worth an extra full-catalog fetch here just for a
      // "scroll to a nearby item" nicety. If nothing's cached (e.g. this page was opened
      // directly, never via the Library page), the anchor is simply omitted -- "↑ Library"
      // then lands at the top of the page instead of a specific item, same as before this
      // feature existed.
      const [cached] = qc.getQueriesData<LibraryEntry[]>({ queryKey: ['library', 'all'] })
      const library = cached?.[1] ?? []
      const idx = library.findIndex(e => e.mediaItem.id === mediaId)
      if (idx !== -1) {
        const adjacent = library[idx - 1] ?? library[idx + 1]
        setPostChangeAnchor(adjacent ? `media-${adjacent.mediaItem.id}` : null)
      } else {
        setPostChangeAnchor(null)
      }
    },
    onSuccess: () => {
      setChangeTypeOpen(false)
      setChangeTypeError(null)
      qc.invalidateQueries({ queryKey: ['media', mediaId] })
      qc.invalidateQueries({ queryKey: ['library'] })
    },
    onError: (err: unknown) => {
      setChangeTypeError(err instanceof Error ? err.message : String(err))
    },
  })

  // ── Page-level unified lightbox ──────────────────────────────────────────
  // useState/useRef/useEffect must be before early returns (Rules of Hooks)
  const [lightboxIdx, setLightboxIdx] = useState<number | null>(null)
  const allImagesLenRef = useRef(0)

  // ── Additional Images: type-scoped gallery modal + promote/reset mutations ──
  const [gallerySlot, setGallerySlot] = useState<{
    slot: CanonicalSlot; slotLabel: string; images: SlottedImageEntry[]; startIndex: number
  } | null>(null)

  // Which slot has a set/clear request in flight, so only that chip shows a busy state.
  const [pendingSlot, setPendingSlot] = useState<CanonicalSlot | null>(null)

  // Shared by both full-size viewers (the type-scoped gallery and the page-level lightbox).
  // The gallery deliberately stays OPEN after assigning, so several slots can be given the
  // same image in one visit and a mistaken pin can be undone on the spot.
  const overrideSetMut = useMutation({
    mutationFn: (p: { slot: CanonicalSlot; url: string; pluginId?: string; sourceType?: string }) => {
      setPendingSlot(p.slot)
      return setMediaOverride(mediaId, p.slot, p.url, p.pluginId, p.sourceType)
    },
    onSuccess: (updated) => { qc.setQueryData(['media', mediaId], updated) },
    onSettled: () => setPendingSlot(null),
  })

  const overrideClearMut = useMutation({
    mutationFn: (slot: CanonicalSlot) => {
      setPendingSlot(slot)
      return clearMediaOverride(mediaId, slot)
    },
    onSuccess: (updated) => { qc.setQueryData(['media', mediaId], updated) },
    onSettled: () => setPendingSlot(null),
  })

  const clearAllOverridesMut = useMutation({
    mutationFn: () => clearAllMediaOverrides(mediaId),
    onSuccess: (updated) => { qc.setQueryData(['media', mediaId], updated) },
  })

  // Collection/show/artist-level reset. Runs as a background job (the subtree can be large),
  // so unlike the per-item reset there's no updated item to write straight back into the cache.
  const resetSubtreeMut = useMutation({
    mutationFn: () => resetOverridesForSubtree(mediaId),
    onSuccess: () => { qc.invalidateQueries({ queryKey: ['media', mediaId] }) },
  })

  useEffect(() => {
    if (lightboxIdx === null) return
    const len = allImagesLenRef.current
    const handler = (e: KeyboardEvent) => {
      if (e.key === 'Escape') setLightboxIdx(null)
      if (e.key === 'ArrowRight') setLightboxIdx(i => (i !== null && i < len - 1 ? i + 1 : i))
      if (e.key === 'ArrowLeft') setLightboxIdx(i => (i !== null && i > 0 ? i - 1 : i))
    }
    window.addEventListener('keydown', handler)
    return () => window.removeEventListener('keydown', handler)
  }, [lightboxIdx])

  if (isLoading) return <div className={styles.page}><p className={styles.loading}>Loading…</p></div>
  if (error || !item) {
    return (
      <div className={styles.page}>
        <p className={styles.error}>Media not found.</p>
        <button className={styles.backBtn} onClick={() => navigate(-1)}>← Back</button>
      </div>
    )
  }

  // Compute full ordered image list: poster first, then each plugin's images in order
  const allImages: ImageEntry[] = [
    ...(item.posterUrl ? [{ url: item.posterUrl, label: 'Poster' }] : []),
    ...Object.values(item.pluginMetadata ?? {}).flatMap(meta =>
      extractImages(meta as Record<string, unknown>, LIGHTBOX_SKIP)
    ),
  ]
  allImagesLenRef.current = allImages.length

  // url -> {slot, pluginId} so the page-level lightbox (which mixes every image type) can
  // record provenance when pinning. Assignment itself is never restricted to the looked-up
  // slot — ImageSlotControls offers all of them.
  const slotLookup = buildSlotLookup(item.pluginMetadata)

  // Per-plugin start offsets so PluginMetadataBox can pass the correct global index
  const pluginImageOffsets = new Map<string, number>()
  let imgOffset = item.posterUrl ? 1 : 0
  for (const [pluginId, meta] of Object.entries(item.pluginMetadata ?? {})) {
    pluginImageOffsets.set(pluginId, imgOffset)
    imgOffset += extractImages(meta as Record<string, unknown>, LIGHTBOX_SKIP).length
  }

  // Logo/banner/thumb/disc/character art: read from resolvedMetadata first (the
  // override-aware, priority-resolved value — this is what makes promoting one of these
  // slots in the Additional Images card actually change what renders here), falling back
  // to a raw per-plugin scan for items that haven't been through MetadataResolution yet.
  // Previously these bypassed resolvedMetadata entirely and read the Fanart.tv blob
  // directly, which meant an override on these fields would have no visible effect.
  const rawArtScan = (key: string): string | null =>
    item.pluginMetadata
      ? ((Object.values(item.pluginMetadata)
          .map(m => (m as Record<string, unknown>)?.[key])
          .find(u => typeof u === 'string' && u) as string | undefined) ?? null)
      : null
  const fanartLogo      = item.resolvedMetadata?.logoUrl        ?? rawArtScan('logoUrl')
  const fanartBanner    = item.resolvedMetadata?.bannerUrl      ?? rawArtScan('bannerUrl')
  const fanartThumb     = item.resolvedMetadata?.thumbUrl       ?? rawArtScan('thumbUrl')
  const fanartDisc      = item.resolvedMetadata?.discUrl        ?? rawArtScan('discUrl')
  const fanartCharacter = item.resolvedMetadata?.characterArtUrl ?? rawArtScan('characterArtUrl')

  // Backdrop: resolved metadata respects the assignment-priority config; fall back to
  // raw per-plugin scan for items that haven't been through MetadataResolution yet.
  const backdropUrl = item.resolvedMetadata?.backdropUrl
    ?? (item.pluginMetadata
      ? (Object.values(item.pluginMetadata)
          .map(m => (m as Record<string, unknown>)?.backdropUrl)
          .find(u => typeof u === 'string' && u) as string | undefined)
      : undefined)
  const hasBackdrop = Boolean(backdropUrl)

  // Collections apply to flat (non-hierarchical) media types — a type with a natural multi-level
  // hierarchy (TV Show/Season/Episode, Music Artist/Album/Track, or "anime" itself) already uses
  // ParentId/HierarchyLevel for its own structure, so grouping its Level-0 items into an ad-hoc
  // "collection" would conflict with that. Standalone anime films live on the flat anime_movies
  // type instead. Mirrors the backend's HierarchyLevels == 1 check.
  const currentMediaType = mediaTypes.find(t => t.id === item.mediaTypeId)
  const isFlatCollectionType = currentMediaType?.hierarchyLevels === 1

  // Author -> Series -> Book types (audiobooks, books): a level-1 item is either a series
  // container (has book children) or a standalone book by that author (no children) -- the
  // same "no backend flag either way" approximation isFlatCollectionType's own sibling controls
  // above live with for a brand-new collection, see isKnownCollection's own comment.
  const isBookHierarchyType = (currentMediaType?.hierarchyLevels ?? 0) >= 3

  // children.length alone can't tell a brand-new, still-empty collection apart from a genuine
  // standalone movie -- both are HierarchyLevel 0 / no parent / no children. A collection tagged
  // with its TMDB collection ID (via the Add Collection page's "TMDB Collection URL" lookup) is
  // unambiguous even at zero children, so treat that as a known collection too. Without this, a
  // freshly created empty collection showed "Add to a Collection" (join another collection) --
  // the wrong direction -- instead of "Add to Collection" (add movies into this one).
  const isKnownCollection = children.length > 0
    || item.externalIds.some(e => e.externalId?.toLowerCase().startsWith('collection:'))
  // A collection container isn't watched or rated as a whole, only the movies inside it.
  const showWatchControls = !(item.hierarchyLevel === 0 && item.parentId == null && isFlatCollectionType && isKnownCollection)

  const joinCollectionResults = allCollections
    .filter(c => c.mediaTypeId === item.mediaTypeId
      && c.id !== mediaId
      && c.name.toLowerCase().includes(joinCollectionQuery.trim().toLowerCase()))
    .slice(0, 8)

  // Extract narrators from cast entries across all plugin metadata.
  // Cast entries are {name, role} objects (see CastMemberDto) -- Hardcover tags
  // narrators with role "Narrator".
  const narrators: string[] = []
  const isAudiobookType = item.mediaTypeScanStrategy === 'audiobook'
  if (isAudiobookType) {
    for (const meta of Object.values(item.pluginMetadata ?? {})) {
      const cast = (meta as Record<string, unknown>)?.cast
      if (Array.isArray(cast)) {
        const found = cast
          .filter((c: unknown): c is { name: string; role?: string } =>
            typeof c === 'object' && c !== null && 'name' in c && (c as { role?: string }).role === 'Narrator')
          .map(c => c.name)
        if (found.length > 0) { narrators.push(...found); break }
      }
    }
  }

  return (
    <div className={`${styles.page}${embedded ? ` ${styles.pageEmbedded}` : ''}`}>
      <div className={`${styles.backdropSection}${hasBackdrop ? ` ${styles.backdropActive}` : ''}${embedded ? ` ${styles.backdropEmbedded}` : ''}`}>
        {hasBackdrop && (
          <div
            className={styles.backdropImg}
            style={{ backgroundImage: `url("${backdropUrl}")` }}
            aria-hidden
          />
        )}
        {hasBackdrop && <ArtTypeTag label="Backdrop" />}
        <div className={`${styles.backdropContent}${hasBackdrop ? ` ${styles.backdropContentActive}` : ''}`}>
      {!embedded && (
      <div className={`${styles.topNav}${hasBackdrop ? ` ${styles.topNavBoxed}` : ''}`}>
        <button className={styles.backBtn} onClick={() => navigate(-1)}>← Back</button>
        {(item.ancestors && item.ancestors.length > 0) ? (
          <>
            <nav className={styles.breadcrumb}>
              <Link to={`/library#media-${item.ancestors![0].id}`} className={styles.breadcrumbLink}>Library</Link>
              {item.ancestors.map(a => (
                <span key={a.id} className={styles.breadcrumbItem}>
                  <span className={styles.breadcrumbSep}>›</span>
                  <Link to={`/media/${a.id}`} className={styles.breadcrumbLink}>{a.name}</Link>
                </span>
              ))}
            </nav>
            {(() => {
              const parent = item.ancestors![item.ancestors!.length - 1]
              return (
                <Link to={`/media/${parent.id}`} className={styles.upBtn}>
                  ↑ {parent.name}
                </Link>
              )
            })()}
          </>
        ) : (
          <Link
            to={changeTypeMut.isSuccess
                  ? (postChangeAnchor ? `/library#${postChangeAnchor}` : '/library')
                  : `/library#media-${mediaId}`}
            className={styles.upBtn}
          >↑ Library</Link>
        )}
        {/* Always shown, never hidden: an item with nothing to step to (alone in its collection) gets both buttons disabled. */}
        <div className={styles.listNav}>
          {prevId != null ? (
            <Link to={`/media/${prevId}`} state={effectiveNavState} className={styles.navBtn}>‹ Prev</Link>
          ) : (
            <span className={`${styles.navBtn} ${styles.navBtnDisabled}`}>‹ Prev</span>
          )}
          {/* Always rendered (empty with no list) so Prev and Next keep their distance apart. */}
          <span className={styles.navPos}>
            {listIds.length > 0 && (
              <>
                {effectiveNavState?.listLabel && <span className={styles.navLabel}>{effectiveNavState.listLabel} · </span>}
                {currentIndex + 1} / {listIds.length}
              </>
            )}
          </span>
          {nextId != null ? (
            <Link to={`/media/${nextId}`} state={effectiveNavState} className={styles.navBtn}>Next ›</Link>
          ) : (
            <span className={`${styles.navBtn} ${styles.navBtnDisabled}`}>Next ›</span>
          )}
        </div>
      </div>
      )}

      {fanartBanner && (
        <FanartImage
          src={fanartBanner}
          wrapperClassName={styles.fanartBannerWrap}
          imgClassName={styles.fanartBanner}
          minHeight={60}
          artLabel="Banner"
        />
      )}

      <div className={styles.hero}>
        <div className={styles.posterWrap}>
          <PosterImage
            posterUrl={item.posterUrl}
            name={item.name}
            imgClassName={styles.posterClickable}
            onClick={() => setLightboxIdx(0)}
            progressPercent={posterProgressPercent(libraryEntry?.status, libraryEntry?.resumePositionPercent, libraryEntry?.lastKnownProgressPercent)}
            artLabel="Poster"
          />
          {fanartCharacter && (
            <FanartImage
              src={fanartCharacter}
              wrapperClassName={styles.fanartCharacterWrap}
              imgClassName={styles.fanartCharacter}
              minHeight={120}
              artLabel="Character art"
            />
          )}
        </div>

        <div className={`${styles.meta}${hasBackdrop ? ` ${styles.metaBoxed}` : ''}`}>
          {fanartLogo && (
            <FanartImage
              src={fanartLogo}
              alt={item.name}
              wrapperClassName={styles.fanartLogoWrap}
              imgClassName={styles.fanartLogo}
              minHeight={80}
              artLabel="Logo"
            />
          )}
          <h1 className={styles.title}>{item.name}</h1>
          {item.aliases && item.aliases.length > 0 && (
            <p className={styles.aliases}>Also known as: {item.aliases.join(', ')}</p>
          )}
          {narrators.length > 0 && (
            <p className={styles.narratorLine}>Narrated by {narrators.join(', ')}</p>
          )}

          <div className={styles.deleteArea}>
            {/* Global refresh — always shown so all media types can trigger enrichment */}
            <button
              className={styles.changeTypeBtn}
              onClick={() => refreshMut.mutate()}
              disabled={refreshMut.isPending}
            >
              {refreshMut.isPending ? 'Refreshing all…' : '↻ Refresh All'}
            </button>
            {isAdmin && item.parentId == null && (
              <button
                className={styles.changeTypeBtn}
                onClick={() => { setChangeTypeOpen(true); setChangeTypeError(null) }}
              >
                Change Type
              </button>
            )}
            {isAdmin && item.parentId != null && item.ancestors && item.ancestors.length > 0 && (
              <Link
                to={`/media/${item.ancestors[0].id}`}
                className={styles.changeTypeBtn}
                title="To change type, go to the collection root"
                style={{ textDecoration: 'none', textAlign: 'center' }}
              >
                Change Type (at root)
              </Link>
            )}
            {isAdmin && item.hierarchyLevel === 1 && item.parentId != null && isFlatCollectionType && (
              <button
                className={styles.changeTypeBtn}
                onClick={() => unparentMut.mutate()}
                disabled={unparentMut.isPending}
                title="Remove this item from its collection so you can change its type or manage it independently"
              >
                {unparentMut.isPending ? 'Removing…' : 'Remove from Collection'}
              </button>
            )}
            {/* Both actions below reparent the SEARCH RESULT to become a child of THIS page's
                item (see reparentMut: reparentToCollection(movieId, mediaId)) -- correct only
                when this page's item is already an established (or intentionally created)
                collection. Gated on isKnownCollection, not just hierarchyLevel/parentId,
                because a brand-new standalone movie is ALSO hierarchyLevel 0 / parentId null /
                isFlatCollectionType; showing this control there let a user "add" a real
                collection into a plain movie, inverting the hierarchy (the movie became the
                root, the collection its child) -- confirmed via chronicle-20260802.log around
                20:26:05 (POST /media/{collectionId}/reparent against a childless movie's page).
                A standalone item now gets its OWN correctly-directed control below ("Add to a
                Collection") instead of reusing this one. "Remove from Collection" (removing a
                current member) additionally requires children.length > 0 -- there's nothing to
                remove from a collection that has no members yet. */}
            {isAdmin && item.hierarchyLevel === 0 && item.parentId == null && isFlatCollectionType && isKnownCollection && (
              <>
                <button
                  className={styles.changeTypeBtn}
                  onClick={() => { setAddToCollectionOpen(o => !o); setRemoveFromCollectionOpen(false) }}
                  title="Add an existing standalone item of the same media type into this collection"
                >
                  {addToCollectionOpen ? 'Cancel' : 'Add to Collection'}
                </button>
                {children.length > 0 && (
                  <button
                    className={styles.changeTypeBtn}
                    onClick={() => { setRemoveFromCollectionOpen(o => !o); setAddToCollectionOpen(false) }}
                    title="Remove one of this collection's current items"
                  >
                    {removeFromCollectionOpen ? 'Cancel' : 'Remove from Collection'}
                  </button>
                )}
              </>
            )}
            {/* Inverse of the block above: this page's item is a standalone movie (not a known
                collection), so the action is "move ME under an existing collection" --
                joinCollectionMut reparents mediaId (this item) under the picked collectionId,
                the direction that was previously inverted (see comment above). */}
            {isAdmin && item.hierarchyLevel === 0 && item.parentId == null && isFlatCollectionType && !isKnownCollection && (
              <button
                className={styles.changeTypeBtn}
                onClick={() => setJoinCollectionOpen(o => !o)}
                title="Add this item into an existing collection"
              >
                {joinCollectionOpen ? 'Cancel' : 'Add to a Collection'}
              </button>
            )}
            {isAdmin && isBookHierarchyType && item.hierarchyLevel === 2 && item.parentId != null && (
              <button
                className={styles.changeTypeBtn}
                onClick={() => unparentSeriesMut.mutate()}
                disabled={unparentSeriesMut.isPending}
                title="Remove this book from its series, back to a standalone book by its author"
              >
                {unparentSeriesMut.isPending ? 'Removing…' : 'Remove from Series'}
              </button>
            )}
            {isAdmin && isBookHierarchyType && item.hierarchyLevel === 1 && item.parentId != null && children.length === 0 && (
              <button
                className={styles.changeTypeBtn}
                onClick={() => setJoinSeriesOpen(o => !o)}
                title="Add this book into an existing series by the same author"
              >
                {joinSeriesOpen ? 'Cancel' : 'Add to a Series'}
              </button>
            )}
            {isAdmin && (
              <button
                className={styles.changeTypeBtn}
                onClick={() => setMergeSearchOpen(o => !o)}
              >
                {mergeSearchOpen ? 'Cancel Merge' : 'Merge with…'}
              </button>
            )}
            {isAdmin && item.mergeHistory && item.mergeHistory.length > 0 && (
              <button
                className={styles.changeTypeBtn}
                onClick={() => setUnmergeOpen(o => !o)}
              >
                {unmergeOpen ? 'Cancel' : `Unmerge… (${item.mergeHistory.length})`}
              </button>
            )}
            {(() => {
              const labels = markLabels(currentMediaType?.interactionVerb)
              const ask = (watched: boolean) =>
                children.length > 0 ? setWatchStateConfirm(watched) : watchStateMut.mutate(watched)
              const scope = children.length > 0 ? ' and everything under it' : ''
              return watchStateConfirm === null ? (
                <>
                  <button className={styles.changeTypeBtn} disabled={watchStateMut.isPending || watchState?.allWatched}
                    onClick={() => ask(true)} title={`${labels.done}: this item${scope}`}>
                    {labels.done}
                  </button>
                  <button className={styles.changeTypeBtn} disabled={watchStateMut.isPending || watchState?.allUnwatched}
                    onClick={() => ask(false)} title={`${labels.undone}: this item${scope}. Play counts are kept.`}>
                    {labels.undone}
                  </button>
                </>
              ) : (
                <div className={styles.confirmStrip}>
                  <span className={styles.confirmStripText}>
                    {watchStateConfirm ? labels.done : labels.undone}: <strong>{item.name}</strong> and everything under it?
                  </span>
                  <button className={styles.confirmStripCancel} onClick={() => setWatchStateConfirm(null)}>
                    Cancel
                  </button>
                  <button className={styles.confirmStripOk} disabled={watchStateMut.isPending}
                    onClick={() => watchStateMut.mutate(watchStateConfirm)}>
                    {watchStateMut.isPending ? 'Saving…' : 'Confirm'}
                  </button>
                </div>
              )
            })()}
            {watchStateMut.isError && (
              <span className={styles.refreshError}>{`Update failed: ${(watchStateMut.error as Error).message}`}</span>
            )}
            {/* A show/season usually has no library entry of its own -- only its episodes do --
                so children alone must be enough to offer the reset (it cascades to them). */}
            {/* A game has no watch progress to reset: its state is the status chosen and the hours the platform reports. */}
            {(libraryEntry || children.length > 0) && !resetProgressConfirm && currentMediaType?.interactionVerb?.toLowerCase() !== 'played' && (
              <button
                className={styles.changeTypeBtn}
                onClick={() => setResetProgressConfirm(true)}
                title="Reset watched status and resume position back to never-watched, for this item and everything under it (season, show). Kodi devices clear their own watched marks on their next sync. History is kept."
              >
                Reset Watch Progress
              </button>
            )}
            {resetProgressConfirm && (
              <div className={styles.confirmStrip}>
                <span className={styles.confirmStripText}>
                  Reset watch progress for <strong>{item.name}</strong>?
                  {children.length > 0 ? ' This resets everything underneath it too. ' : ' '}
                  Watched status and resume position are cleared; watch count is kept.
                </span>
                {isAdmin && resetAllUsersEnabled && (
                  <label className={styles.confirmStripCheckboxLabel}>
                    <input
                      type="checkbox"
                      checked={resetProgressAllUsers}
                      onChange={(e) => setResetProgressAllUsers(e.target.checked)}
                    />
                    Apply to all users
                  </label>
                )}
                <button
                  className={styles.confirmStripCancel}
                  onClick={() => { setResetProgressConfirm(false); setResetProgressAllUsers(false) }}
                >
                  Cancel
                </button>
                <button
                  className={styles.confirmStripOk}
                  onClick={() => resetProgressMut.mutate()}
                  disabled={resetProgressMut.isPending}
                >
                  {resetProgressMut.isPending ? 'Resetting…' : 'Reset'}
                </button>
              </div>
            )}
            {!canDelete ? null : !deleteConfirm ? (
              <button className={styles.deleteBtn} onClick={() => setDeleteConfirm(true)}>
                Delete
              </button>
            ) : (
              <div className={styles.deleteConfirmStrip}>
                <span className={styles.deleteConfirmText}>
                  Delete <strong>{item.name}</strong>? This cannot be undone.
                </span>
                <button className={styles.deleteConfirmCancel} onClick={() => setDeleteConfirm(false)}>
                  Cancel
                </button>
                <button
                  className={styles.deleteConfirmOk}
                  onClick={() => deleteMut.mutate()}
                  disabled={deleteMut.isPending}
                >
                  {deleteMut.isPending ? 'Deleting…' : 'Delete'}
                </button>
              </div>
            )}
          </div>

          {/* Unmerge panel */}
          {unmergeOpen && item.mergeHistory && item.mergeHistory.length > 0 && (
            <div className={styles.unmergePanel}>
              <div className={styles.unmergePanelHeader}>
                <p className={styles.unmergePanelTitle}>Select a merge to undo:</p>
                <button
                  className={styles.unmergeAllBtn}
                  disabled={unmergeAllPending || unmergeMut.isPending}
                  onClick={handleUnmergeAll}
                >
                  {unmergeAllPending ? 'Unmerging…' : `Unmerge All (${item.mergeHistory.length})`}
                </button>
              </div>
              {item.mergeHistory.map(merge => (
                <div key={merge.mergeId} className={styles.unmergePanelRow}>
                  <span className={styles.unmergePanelName}>{merge.loserName}</span>
                  <span className={styles.unmergePanelDate}>
                    merged {formatDate(merge.mergedAt)}
                  </span>
                  <button
                    className={styles.unmergePanelBtn}
                    disabled={unmergeMut.isPending}
                    onClick={() => {
                      if (window.confirm(
                        `Unmerge "${merge.loserName}"? It will be recreated as a stub and queued for re-enrichment.`
                      )) {
                        unmergeMut.mutate({ mergeId: merge.mergeId })
                        setUnmergeOpen(false)
                      }
                    }}
                  >
                    Unmerge
                  </button>
                </div>
              ))}
            </div>
          )}

          {/* Change Type modal — rendered via portal so it escapes the backdrop's CSS variable overrides */}
          {changeTypeOpen && createPortal(
            <div className={styles.changeTypeOverlay} onClick={() => setChangeTypeOpen(false)}>
              <div className={styles.changeTypeModal} onClick={e => e.stopPropagation()}>
                <h3 className={styles.changeTypeTitle}>Change Media Type</h3>
                <p className={styles.changeTypeWarning}>
                  This will reset all metadata, enrichment status, and external IDs for this item.
                  This cannot be undone.
                </p>
                <div className={styles.changeTypeList}>
                  {mediaTypes
                    .filter(t => t.id !== item.mediaTypeId)
                    .map(t => (
                      <button
                        key={t.id}
                        className={styles.changeTypeOption}
                        onClick={() => {
                          setChangeTypeError(null)
                          changeTypeMut.mutate(t.id)
                        }}
                        disabled={changeTypeMut.isPending}
                      >
                        {t.displayName}
                      </button>
                    ))
                  }
                </div>
                {changeTypeError && (
                  <p className={styles.changeTypeError}>{changeTypeError}</p>
                )}
                <div className={styles.changeTypeActions}>
                  <button
                    className={styles.deleteConfirmCancel}
                    onClick={() => setChangeTypeOpen(false)}
                    disabled={changeTypeMut.isPending}
                  >
                    Cancel
                  </button>
                </div>
              </div>
            </div>,
            document.body
          )}

          {mergeSearchOpen && (
            <div className={styles.mergeSearch}>
              <input
                className={styles.mergeSearchInput}
                type="text"
                placeholder="Search for item to merge with…"
                value={mergeSearchQuery}
                onChange={e => setMergeSearchQuery(e.target.value)}
                autoFocus
              />
              {mergeSearchResults.length > 0 && (
                <div className={styles.mergeSearchResults}>
                  {mergeSearchResults.filter(r => r.id !== mediaId).slice(0, 8).map(result => (
                    <button
                      key={result.id}
                      className={styles.mergeSearchResult}
                      onClick={() => {
                        setMergeTarget({
                          id: result.id,
                          name: result.name,
                          posterUrl: result.posterUrl,
                          mediaTypeName: result.mediaTypeName,
                          year: result.year,
                          runtimeMinutes: result.runtimeMinutes,
                          overview: result.overview,
                          filePath: result.fileScannerMeta?.filePath ?? null,
                          externalIds: result.externalIds,
                          ancestors: result.ancestors?.map(a => a.name),
                        })
                        setMergeSearchOpen(false)
                        setMergeSearchQuery('')
                      }}
                    >
                      {result.posterUrl && (
                        <img src={result.posterUrl} alt="" className={styles.mergeResultPoster} />
                      )}
                      <span className={styles.mergeResultText}>
                        <span className={styles.mergeResultName}>{result.name}{result.year ? ` (${result.year})` : ''}</span>
                        {result.mediaTypeName && <span className={styles.mergeResultType}>{result.mediaTypeName}</span>}
                      </span>
                    </button>
                  ))}
                </div>
              )}
            </div>
          )}

          {addToCollectionOpen && (
            <div className={styles.mergeSearch}>
              <input
                className={styles.mergeSearchInput}
                type="text"
                placeholder="Search standalone movies to add…"
                value={addToCollectionQuery}
                onChange={e => setAddToCollectionQuery(e.target.value)}
                autoFocus
              />
              {reparentMut.isError && (
                <p className={styles.changeTypeError}>
                  {reparentMut.error instanceof Error ? reparentMut.error.message : 'Failed to add to collection.'}
                </p>
              )}
              {addToCollectionResults.length > 0 && (
                <div className={styles.mergeSearchResults}>
                  {addToCollectionResults
                    .filter(r => r.id !== mediaId && r.parentId == null && r.mediaTypeId === item.mediaTypeId)
                    .slice(0, 8)
                    .map(result => (
                      <button
                        key={result.id}
                        className={styles.mergeSearchResult}
                        onClick={() => reparentMut.mutate(result.id)}
                        disabled={reparentMut.isPending}
                      >
                        {result.posterUrl && (
                          <img src={result.posterUrl} alt="" className={styles.mergeResultPoster} />
                        )}
                        <span className={styles.mergeResultText}>
                          <span className={styles.mergeResultName}>{result.name}{result.year ? ` (${result.year})` : ''}</span>
                        </span>
                      </button>
                    ))}
                </div>
              )}
            </div>
          )}

          {joinCollectionOpen && (
            <div className={styles.mergeSearch}>
              <input
                className={styles.mergeSearchInput}
                type="text"
                placeholder="Search collections to add this into…"
                value={joinCollectionQuery}
                onChange={e => setJoinCollectionQuery(e.target.value)}
                autoFocus
              />
              {joinCollectionMut.isError && (
                <p className={styles.changeTypeError}>
                  {joinCollectionMut.error instanceof Error ? joinCollectionMut.error.message : 'Failed to add to collection.'}
                </p>
              )}
              {joinCollectionResults.length > 0 && (
                <div className={styles.mergeSearchResults}>
                  {joinCollectionResults.map(result => (
                    <button
                      key={result.id}
                      className={styles.mergeSearchResult}
                      onClick={() => joinCollectionMut.mutate(result.id)}
                      disabled={joinCollectionMut.isPending}
                    >
                      {result.posterUrl && (
                        <img src={result.posterUrl} alt="" className={styles.mergeResultPoster} />
                      )}
                      <span className={styles.mergeResultText}>
                        <span className={styles.mergeResultName}>{result.name}</span>
                        <span className={styles.mergeResultType}>{result.itemCount} item{result.itemCount === 1 ? '' : 's'}</span>
                      </span>
                    </button>
                  ))}
                </div>
              )}
            </div>
          )}

          {joinSeriesOpen && (
            <div className={styles.mergeSearch}>
              {joinSeriesMut.isError && (
                <p className={styles.changeTypeError}>
                  {joinSeriesMut.error instanceof Error ? joinSeriesMut.error.message : 'Failed to add to series.'}
                </p>
              )}
              {seriesOptions.length === 0 ? (
                <p className={styles.removeFromCollectionEmpty}>This author has no other series to add it to.</p>
              ) : (
                <div className={styles.mergeSearchResults}>
                  {seriesOptions.map(series => (
                    <button
                      key={series.id}
                      className={styles.mergeSearchResult}
                      onClick={() => joinSeriesMut.mutate(series.id)}
                      disabled={joinSeriesMut.isPending}
                    >
                      {series.posterUrl && (
                        <img src={series.posterUrl} alt="" className={styles.mergeResultPoster} />
                      )}
                      <span className={styles.mergeResultText}>
                        <span className={styles.mergeResultName}>{series.name}</span>
                      </span>
                    </button>
                  ))}
                </div>
              )}
            </div>
          )}

          {removeFromCollectionOpen && (
            <div className={styles.removeFromCollectionPanel}>
              {children.length === 0 ? (
                <p className={styles.removeFromCollectionEmpty}>This collection has no movies yet.</p>
              ) : (
                children.map(child => (
                  <div key={child.id} className={styles.removeFromCollectionRow}>
                    {child.posterUrl && (
                      <img src={child.posterUrl} alt="" className={styles.mergeResultPoster} />
                    )}
                    <span className={styles.mergeResultText}>
                      <span className={styles.mergeResultName}>{child.name}{child.year ? ` (${child.year})` : ''}</span>
                    </span>
                    <button
                      className={styles.changeTypeBtn}
                      onClick={() => removeChildMut.mutate(child.id)}
                      disabled={removeChildMut.isPending}
                    >
                      {removeChildMut.isPending ? 'Removing…' : 'Remove'}
                    </button>
                  </div>
                ))
              )}
            </div>
          )}

          <div className={styles.metaRow}>
            {item.year && <span className={styles.chip}>{item.year}</span>}
            <span className={styles.chip}>{item.mediaTypeName}</span>
            {item.runtimeMinutes != null && item.runtimeMinutes > 0 && (
              <span className={styles.chip}>{item.runtimeMinutes} min</span>
            )}
            {item.hasPhysicalFile && (
              <div className={styles.fileIndicator}>
                <span className={styles.fileIcon} title="Has physical file on disk"><IconHdd /></span>
              </div>
            )}
          </div>

          {(item.overview || fanartThumb || fanartDisc) && (
            <div className={styles.descriptionRow}>
              {fanartThumb && (
                <FanartImage
                  src={fanartThumb}
                  wrapperClassName={styles.fanartThumbWrap}
                  imgClassName={styles.fanartThumb}
                  minHeight={150}
                  artLabel="Thumb"
                />
              )}
              {item.overview && <p className={styles.overview}>{item.overview}</p>}
              {fanartDisc && (
                <FanartImage
                  src={fanartDisc}
                  wrapperClassName={styles.fanartDiscWrap}
                  imgClassName={styles.fanartDisc}
                  minHeight={110}
                  artLabel="Disc"
                />
              )}
            </div>
          )}

          {/* Global refresh strip — always shown so all media types can trigger enrichment */}
          <div className={styles.refreshStrip}>
            {/* Every button lives in this one row; the status/rating controls sit below it. */}
            <div className={styles.stripButtons}>
            {item.overrides && Object.keys(item.overrides).length > 0 && (
              <button
                className={styles.refreshBtn}
                onClick={() => clearAllOverridesMut.mutate()}
                disabled={clearAllOverridesMut.isPending}
                title="Un-pin every manually-chosen image on this item, reverting all to the normal resolution"
              >
                {clearAllOverridesMut.isPending ? 'Resetting…' : '↺ Reset All Image Overrides'}
              </button>
            )}
            {/* Subtree reset — a collection/show/artist can hold pinned art on its members as
                well as on itself, and those aren't reachable from this page's own reset. */}
            {children.length > 0 && (
              <button
                className={styles.refreshBtn}
                onClick={() => resetSubtreeMut.mutate()}
                disabled={resetSubtreeMut.isPending}
                title="Un-pin every manually-chosen image on this item AND everything inside it, reverting all to the normal resolution"
              >
                {resetSubtreeMut.isPending ? 'Resetting…' : '↺ Reset Image Overrides (incl. contents)'}
              </button>
            )}
            {showWatchControls && !libraryEntry && (
              <>
                <button className={styles.primaryBtn} onClick={() => addMut.mutate('Watching')} disabled={addMut.isPending}>
                  + Add to Library
                </button>
                <button className={styles.secondaryBtn} onClick={() => addMut.mutate('PlanToWatch')} disabled={addMut.isPending}>
                  {statusLabel('PlanToWatch', currentMediaType?.interactionVerb)}
                </button>
              </>
            )}
            </div>
            {/* Watch controls live on the refresh strip (per-user request): status, rating, how many
                times it has been watched, and how far along it is. Hidden for a collection container
                itself -- a collection isn't watched or rated as a whole, only the movies inside it. */}
            <div className={styles.statusAndScores}>
            {showWatchControls && libraryEntry && (
                <div className={styles.stripLibrary}>
                  <label className={styles.stripLabel}>Status</label>
                  <select
                    className={styles.stripSelect}
                    value={libraryEntry.status}
                    onChange={e => updateMut.mutate({ status: e.target.value as LibraryStatus })}
                  >
                    {STATUS_OPTIONS.map(st => (
                      <option key={st} value={st}>{statusLabel(st, currentMediaType?.interactionVerb)}</option>
                    ))}
                  </select>
                  <label className={styles.stripLabel}>Rating</label>
                  <select
                    className={styles.stripSelect}
                    value={libraryEntry.userRating ?? ''}
                    onChange={e =>
                      updateMut.mutate(e.target.value ? { rating: Number(e.target.value) } : { clearRating: true })
                    }
                  >
                    <option value="">Not rated</option>
                    {[...Array(10)].map((_, i) => (
                      <option key={i + 1} value={i + 1}>{i + 1}</option>
                    ))}
                  </select>
                  {libraryEntry.playCount != null && (
                    <span className={styles.stripStat} title="Times watched since the last reset">
                      Plays <strong>{libraryEntry.playCount}</strong>
                    </span>
                  )}
                  {(() => {
                    const pct = posterProgressPercent(
                      libraryEntry.status, libraryEntry.resumePositionPercent, libraryEntry.lastKnownProgressPercent)
                    return pct != null && pct > 0 ? (
                      <span className={styles.stripStat} title="How far along it is">
                        Progress <strong>{Math.round(pct)}%</strong>
                      </span>
                    ) : null
                  })()}
                  {ownership.map(o => (
                    <span key={`${o.source}:${o.platform}:${o.sourceId ?? ''}`} className={styles.stripStat}
                      title={ownershipTitle(o)}>
                      <strong>{ownershipSummary(o)}</strong>
                    </span>
                  ))}
                </div>
            )}
            <ScoresPanel scores={item.ratings} />
            </div>
            {refreshMut.isError && (
              <span className={styles.refreshError}>
                {`Refresh failed: ${(refreshMut.error as Error).message}`}
              </span>
            )}
            {clearAllOverridesMut.isError && (
              <span className={styles.refreshError}>
                {`Reset failed: ${(clearAllOverridesMut.error as Error).message}`}
              </span>
            )}
            {resetSubtreeMut.isError && (
              <span className={styles.refreshError}>
                {`Reset failed: ${(resetSubtreeMut.error as Error).message}`}
              </span>
            )}
            {resetSubtreeMut.isSuccess && (
              <span className={styles.refreshNote}>
                Reset started — refresh the page in a moment to see the result.
              </span>
            )}
          </div>

          {/* Collection membership box — collections now work for any flat (non-hierarchical)
              media type, not just movies/fanedits/anime. compact=true on individual items: just
              show "Part of X" header, no card grid. On collection containers (Level 0) the full
              grid is shown. */}
          {isFlatCollectionType && (
            <CollectionMetadataBox mediaItemId={mediaId} compact={item.hierarchyLevel === 1} />
          )}

          {onScreenPeople.length > 0 && (
            <PluginFold foldKey={`media.${mediaId}.cast`} label={castLabel} defaultOpen>
              <div className={styles.peopleRow}>
                {onScreenPeople.map(person => (
                  <PersonCard key={person.id ?? `waiting:${person.name}`} person={person} fullName />
                ))}
              </div>
            </PluginFold>
          )}

      {/* Children (seasons, episodes, tracks, etc.) — sorted by number, then filename.
          Flat-type collections are sorted by year ascending (oldest first).
          For flat-type collections the CollectionMetadataBox already shows the children — skip. */}
      {children.length > 0 && (() => {
        const isMovieCollection = isFlatCollectionType && item.hierarchyLevel === 0

        if (isMovieCollection) return null

        const sortedChildren = sortChildItems(children, isMovieCollection)
        const childrenLabel = childrenLabelFor(currentMediaType, item.ancestors?.length ?? 0)
        // A list that mixes items holding children with items that don't (an author's series beside their
        // standalone books) gets a badge on the ones that hold some, named after this level ("Series"), the way
        // a movie collection says "Collection". Where every item holds children (a show's seasons) it says nothing.
        const holdsChildren = children.filter(c => (c.childCount ?? 0) > 0).length
        const levelName = currentMediaType?.hierarchyLabels?.[(item.ancestors?.length ?? 0) + 1]
        const containerBadge = holdsChildren > 0 && holdsChildren < children.length ? levelName ?? null : null
        const childIds = sortedChildren.map(c => c.id)
        return (
        <PluginFold
          foldKey={`media.${mediaId}.children`}
          label={`${childrenLabel} (${sortedChildren.length})`}
          defaultOpen={item.mediaTypeScanStrategy === 'audiobook'}
        >
          <div className={styles.childGrid}>
            {sortedChildren.map(child => (
              <Link
                key={child.id}
                to={`/media/${child.id}`}
                state={{ listIds: childIds, listLabel: childrenLabel }}
                className={styles.childCard}
              >
                {(() => {
                  const enriched = child.enrichmentStatuses != null &&
                    Object.values(child.enrichmentStatuses).some(s => s === 'Completed')
                  const childEntry = childLibraryEntries.find(e => e.mediaItem.id === child.id)
                  // A season has no progress of its own: its bar and its "N of M watched" line come from the episodes
                  // beneath it. Anything else (an episode, a movie) keeps its own entry's progress.
                  const leafCount = child.leafCount ?? 0
                  const watchedLeaves = child.watchedLeafCount ?? 0
                  const childProgress = leafCount > 0
                    ? (watchedLeaves > 0 ? Math.round((watchedLeaves / leafCount) * 100) : null)
                    : posterProgressPercent(childEntry?.status, childEntry?.resumePositionPercent, childEntry?.lastKnownProgressPercent)
                  const childPosition = formatChildPosition(child.number, child.seriesPosition)
                  return (
                    <>
                      <div className={styles.childPosterWrap}>
                        <PosterImage
                          posterUrl={child.posterUrl}
                          name={child.name}
                          imgClassName={styles.childPoster}
                          placeholderContent={enriched
                            ? <span className={styles.childNoArt}>No art</span>
                            : (childPosition ?? child.name.charAt(0))}
                          progressPercent={childProgress}
                        />
                        {containerBadge && (child.childCount ?? 0) > 0 && (
                          <div className={styles.childBadge}>{containerBadge}</div>
                        )}
                      </div>
                      <div className={styles.childName}>{child.name}</div>
                      {(childPosition != null || child.year) && (
                        <div className={styles.childYear}>
                          {childPosition != null && `#${childPosition}`}
                          {childPosition != null && child.year ? ' · ' : ''}
                          {child.year}
                        </div>
                      )}
                      {leafCount > 0 && (
                        <div className={styles.childWatched} data-testid="child-watched">
                          {watchedLeaves} of {leafCount} {(currentMediaType?.interactionVerb ?? 'watched').toLowerCase()}
                        </div>
                      )}
                    </>
                  )
                })()}
              </Link>
            ))}
          </div>
        </PluginFold>
        )
      })()}


          {/* Per-plugin metadata boxes — one box per plugin that has data OR has been attempted.
              This ensures Fix Match is always available, even for NotFound / failed items.
              Boxes are sorted by the Display Order configured on the Metadata Assignment page. */}
          {(() => {
            const rawPluginIds = new Set([
              ...Object.keys(item.pluginMetadata ?? {}),
              ...Object.keys(item.enrichmentStatuses ?? {}),
            ])
            // Sort by the saved display order for this media type.
            // Plugins not in the order list appear at the end (stable insertion order).
            const mediaTypeKey = (item.mediaTypeInternalName ?? item.mediaTypeName ?? '').toLowerCase()
            const orderedIds   = pluginDisplayOrder[mediaTypeKey] ?? []
            const pluginIds    = [
              ...orderedIds.filter(id => rawPluginIds.has(id)),
              ...Array.from(rawPluginIds).filter(id => !orderedIds.includes(id)),
            ]
            return pluginIds.map(pluginId => {
              const plugin = plugins.find(p => p.pluginId === pluginId)
              // Skip plugins that are installed but currently disabled -- per-user request
              // (2026-08-30, bug report): "if a plugin is removed, I expect it to be gone from
              // all of the possible locations" (confirmed case: a disabled plugin, e.g. Trakt,
              // still rendering its box here). Historical pluginMetadata/enrichmentStatuses
              // rows are deliberately kept forever on disable/uninstall (so a re-enable/
              // reinstall doesn't redo the work), but that's a reason to keep the DATA, not a
              // reason to keep rendering a box for a plugin that isn't currently active.
              // NOTE: `!plugin` (id not found in the registry at all) is deliberately NOT
              // filtered here -- pluginIds like "scraperResolvedFile" are legitimate non-plugin
              // metadata source tags (written by the Kodi scraper, never registered as a plugin)
              // and must keep showing; there's no reliable way from here to tell those apart
              // from an actually-uninstalled plugin's leftover id.
              if (plugin && !plugin.isEnabled) return null
              // Skip plugins that don't support this item's media type.
              // This prevents e.g. a TMDB "No match" box from appearing on Music items.
              // Use mediaTypeInternalName (canonical DB name like "tv") for comparison since
              // mediaTypeName is the display name ("TV Shows") which won't match plugin declarations.
              if (plugin?.supportedMediaTypes?.length) {
                const itemType = (item.mediaTypeInternalName ?? item.mediaTypeName).toLowerCase()
                const supported = plugin.supportedMediaTypes.some(t => t.toLowerCase() === itemType)
                if (!supported) return null
              }
              const metadata = item.pluginMetadata?.[pluginId]
              const enrichStatus = item.enrichmentStatuses?.[pluginId]
              return (
                <PluginFold
                  key={`${mediaId}-${pluginId}`}
                  foldKey={`media.${mediaId}.${pluginId}`}
                  label={plugin?.name ?? pluginId}
                  iconUrl={plugin?.iconUrl}
                >
                  <PluginMetadataBox
                    mediaId={mediaId}
                    pluginId={pluginId}
                    pluginName={plugin?.name ?? pluginId}
                    iconUrl={plugin?.iconUrl}
                    fixMatchHint={plugin?.fixMatchHint}
                    sourceUrls={plugin?.sourceUrls}
                    metadata={metadata}
                    enrichmentStatus={enrichStatus}
                    enrichmentConflict={item.enrichmentConflicts?.[pluginId]}
                    externalIds={item.externalIds ?? []}
                    refreshLogs={item.refreshLogs}
                    onImageClick={setLightboxIdx}
                    imageStartIndex={pluginImageOffsets.get(pluginId) ?? 0}
                  />
                </PluginFold>
              )
            })
          })()}

          {/* Crew -- per-user request (2026-08-30): "crew section needs to be at the bottom,
              above the list of images." Cast (onScreenPeople) stays up top per the section's
              original placement ("above the thumbnail and below the pills"); crew moves all
              the way down here, directly above Additional Images. */}
          {otherPeople.length > 0 && (
            <PluginFold foldKey={`media.${mediaId}.crew`} label="Crew">
              <div className={styles.peopleRow}>
                {otherPeople.map(person => (
                  <PersonCard key={person.id ?? `waiting:${person.name}`} person={person} fullName />
                ))}
              </div>
            </PluginFold>
          )}

          <RelatedFilesBox mediaId={mediaId} />

          {/* Additional Images — every image available across all plugins for this item,
              grouped by the artwork type its source plugin reported. Browse-only: clicking a
              thumbnail opens it full size, which is the only place artwork can be assigned. */}
          <PluginFold foldKey={`media.${mediaId}.additionalImages`} label="Additional Images" defaultOpen={false}>
            <AdditionalImagesCard
              item={item}
              onOpenGallery={(slot, slotLabel, images, startIndex) =>
                setGallerySlot({ slot, slotLabel, images, startIndex })
              }
            />
          </PluginFold>

          {/* File Scanner box — show whenever the item came from the scanner, OR
              whenever hasPhysicalFile says a file is tracked on disk. hasPhysicalFile
              is the authoritative flag; fileScannerMeta can theoretically lag behind it
              (e.g. not yet loaded), so a physical file must never be hidden just
              because fileScannerMeta itself is sparse. */}
          {(item.hasPhysicalFile ||
            (item.fileScannerMeta &&
              (item.fileScannerMeta.filePath ||
                item.fileScannerMeta.localPosterPath ||
                item.fileScannerMeta.importedAt))) && (
            <div className={styles.scannerBox}>
              <div className={styles.scannerHeader}>File Scanner</div>
              <div className={styles.tmdbGrid}>
                {(item.fileScannerMeta?.filePath || item.hasPhysicalFile) && (
                  <div className={styles.tmdbRow}>
                    <span className={styles.tmdbLabel}>Files</span>
                    <span className={styles.scannerPath}>
                      <MediaFilesList mediaId={mediaId} fallbackPath={item.fileScannerMeta?.filePath ?? null} />
                    </span>
                  </div>
                )}
                {/* No own path recorded (neither a file nor a folder). This is not a loading
                    state -- fileScannerMeta and hasPhysicalFile are returned together in the
                    same API response, so there is nothing left to arrive later. hasPhysicalFile
                    can still be true here: it rolls up from descendants (e.g. an Author grouped
                    purely from tag metadata, with no folder of its own -- her books each have
                    their own real path, she doesn't). State that plainly instead of implying a
                    pending load that will never resolve. */}
                {!item.fileScannerMeta?.filePath && (
                  <div className={styles.tmdbRow}>
                    <span className={styles.tmdbLabel}>File</span>
                    <span className={styles.scannerPath} style={{ color: 'var(--text-muted)' }}>
                      No file on disk for this item.
                    </span>
                  </div>
                )}
                {!item.fileScannerMeta?.filePath && item.fileScannerMeta?.importedAt && (
                  <div className={styles.tmdbRow}>
                    <span className={styles.tmdbLabel}>Imported</span>
                    <span className={styles.scannerPath}>
                      {formatDateTime(item.fileScannerMeta.importedAt)}
                    </span>
                  </div>
                )}
                {item.fileScannerMeta?.localPosterPath && (
                  <div className={styles.tmdbRow}>
                    <span className={styles.tmdbLabel}>Poster</span>
                    <div className={styles.scannerPosterWrap}>
                      <img
                        src={`/api/v1/media/${item.id}/local-poster`}
                        alt="Local poster"
                        className={styles.scannerPosterThumb}
                      />
                      <span className={styles.scannerPath}>{item.fileScannerMeta.localPosterPath}</span>
                    </div>
                  </div>
                )}
              </div>
            </div>
          )}

        </div>
      </div>
        </div>{/* backdropContent */}
      </div>{/* backdropSection */}

      {/* ── Additional Images: type-scoped gallery/promote modal ──────────── */}
      {gallerySlot && (
        <SlotGalleryModal
          slotLabel={gallerySlot.slotLabel}
          images={gallerySlot.images}
          startIndex={gallerySlot.startIndex}
          onClose={() => setGallerySlot(null)}
          overrides={item.overrides}
          onSet={(slot, img) => overrideSetMut.mutate({
            slot, url: img.url, pluginId: img.pluginId, sourceType: img.slot,
          })}
          onClear={(slot) => overrideClearMut.mutate(slot)}
          pendingSlot={pendingSlot}
        />
      )}

      {/* ── Page-level unified image lightbox ─────────────────────── */}
      {lightboxIdx !== null && (
        <div
          className={styles.lightboxOverlay}
          onClick={() => setLightboxIdx(null)}
          role="dialog"
          aria-modal="true"
          aria-label={allImages[lightboxIdx]?.label ?? 'Image'}
        >
          <button
            className={styles.lightboxClose}
            onClick={() => setLightboxIdx(null)}
            type="button"
            aria-label="Close"
          >
            ✕
          </button>
          {lightboxIdx > 0 && (
            <button
              className={`${styles.lightboxNav} ${styles.lightboxNavPrev}`}
              onClick={e => { e.stopPropagation(); setLightboxIdx(lightboxIdx - 1) }}
              type="button"
              aria-label="Previous image"
            >
              ‹
            </button>
          )}
          <img
            className={styles.lightboxImg}
            src={allImages[lightboxIdx]?.url}
            alt={allImages[lightboxIdx]?.label}
            onClick={e => e.stopPropagation()}
          />
          <div className={styles.lightboxCaption}>
            {allImages[lightboxIdx]?.label}
            {allImages.length > 1 && (
              <span className={styles.lightboxCounter}> {lightboxIdx + 1} / {allImages.length}</span>
            )}
          </div>
          {allImages[lightboxIdx]?.url && (
            <ImageSlotControls
              imageUrl={allImages[lightboxIdx]!.url}
              overrides={item.overrides}
              onSet={slot => overrideSetMut.mutate({
                slot,
                url: allImages[lightboxIdx]!.url,
                pluginId: slotLookup.get(allImages[lightboxIdx]!.url)?.pluginId,
                sourceType: slotLookup.get(allImages[lightboxIdx]!.url)?.slot,
              })}
              onClear={slot => overrideClearMut.mutate(slot)}
              pendingSlot={pendingSlot}
            />
          )}
          {lightboxIdx < allImages.length - 1 && (
            <button
              className={`${styles.lightboxNav} ${styles.lightboxNavNext}`}
              onClick={e => { e.stopPropagation(); setLightboxIdx(lightboxIdx + 1) }}
              type="button"
              aria-label="Next image"
            >
              ›
            </button>
          )}
        </div>
      )}

      {mergeTarget && item && (
        <MergeModal
          itemA={{
            id: item.id,
            name: item.name,
            posterUrl: item.posterUrl,
            mediaTypeName: item.mediaTypeName,
            year: item.year,
            runtimeMinutes: item.runtimeMinutes,
            overview: item.overview,
            filePath: item.fileScannerMeta?.filePath ?? null,
            externalIds: item.externalIds,
            ancestors: item.ancestors?.map(a => a.name),
          }}
          itemB={mergeTarget}
          onClose={() => setMergeTarget(null)}
          onMerged={(winnerId) => {
            setMergeTarget(null)
            qc.invalidateQueries({ queryKey: ['media', String(winnerId)] })
            navigate(`/media/${winnerId}`, { replace: true })
          }}
        />
      )}
    </div>
  )
}
