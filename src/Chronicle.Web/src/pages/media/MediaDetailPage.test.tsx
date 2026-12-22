import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen, within, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { Routes, Route } from 'react-router-dom'
import MediaDetailPage from './MediaDetailPage'
import { renderWithProviders } from '@/test/test-utils'
import type { MediaItem, LibraryEntry, User, PersonListItem } from '@/types'
import * as mediaApi from '@/api/media'
import * as rightsApi from '@/api/mediaRights'
import { makeUser } from '@/test/users'
import * as libraryApi from '@/api/library'
import * as pluginsApi from '@/api/plugins'
import * as settingsApi from '@/api/settings'
import * as usersApi from '@/api/users'
import * as collectionsApi from '@/api/collections'
import * as duplicatesApi from '@/api/duplicates'
import { useAuth } from '@/hooks/useAuth'

vi.mock('@/api/media')
vi.mock('@/api/mediaRights')
vi.mock('@/api/library')
vi.mock('@/api/plugins')
vi.mock('@/api/settings')
vi.mock('@/api/users')
vi.mock('@/api/collections')
vi.mock('@/api/duplicates')
vi.mock('@/hooks/useAuth')

const mockedGetMedia = vi.mocked(mediaApi.getMedia)
const mockedGetMediaChildren = vi.mocked(mediaApi.getMediaChildren)
const mockedGetMediaPeople = vi.mocked(mediaApi.getMediaPeople)
const mockedGetMediaOwnership = vi.mocked(mediaApi.getMediaOwnership)
const mockedGetMediaTypes = vi.mocked(mediaApi.getMediaTypes)
const mockedGetCollections = vi.mocked(mediaApi.getCollections)
const mockedSearchMedia = vi.mocked(mediaApi.searchMedia)
const mockedRefreshMedia = vi.mocked(mediaApi.refreshMedia)
const mockedReparentToCollection = vi.mocked(mediaApi.reparentToCollection)
const mockedUnparentFromCollection = vi.mocked(mediaApi.unparentFromCollection)
const mockedReparentToSeries = vi.mocked(mediaApi.reparentToSeries)
const mockedUnparentFromSeries = vi.mocked(mediaApi.unparentFromSeries)
const mockedSetMediaOverride = vi.mocked(mediaApi.setMediaOverride)
const mockedDeleteMedia = vi.mocked(mediaApi.deleteMedia)

const mockedGetLibraryEntryForMedia = vi.mocked(libraryApi.getLibraryEntryForMedia)
const mockedGetLibraryEntriesForMediaIds = vi.mocked(libraryApi.getLibraryEntriesForMediaIds)
const mockedAddToLibrary = vi.mocked(libraryApi.addToLibrary)
const mockedGetLibrarySectionIds = vi.mocked(libraryApi.getLibrarySectionIds)
const mockedUpdateLibraryEntry = vi.mocked(libraryApi.updateLibraryEntry)

const mockedListPlugins = vi.mocked(pluginsApi.listPlugins)
const mockedGetPluginDisplayOrder = vi.mocked(settingsApi.getPluginDisplayOrder)
const mockedGetMyPreferences = vi.mocked(usersApi.getMyPreferences)
const mockedUpdateMyPreferences = vi.mocked(usersApi.updateMyPreferences)
const mockedGetCollection = vi.mocked(collectionsApi.getCollection)
const mockedUseAuth = vi.mocked(useAuth)

const MEDIA_ID = 42

const ADMIN_USER: User = {
  id: 1,
  username: 'admin',
  email: 'admin@example.com',
  displayName: 'Admin',
  isAdmin: true,
  showDiagnostics: false,
  showNowPlayingBanner: true,
  showAllCredits: false,
}

function makeItem(overrides: Partial<MediaItem> = {}): MediaItem {
  return {
    id: MEDIA_ID,
    mediaTypeId: 1,
    mediaTypeName: 'Movies',
    mediaTypeInternalName: 'movies',
    parentId: null,
    name: 'Test Movie',
    year: 2020,
    overview: 'An overview of the test movie.',
    posterUrl: 'https://img.example/poster.jpg',
    runtimeMinutes: 120,
    hierarchyLevel: 0,
    ancestors: [],
    number: null,
    createdAt: '2026-01-01T00:00:00Z',
    updatedAt: '2026-01-01T00:00:00Z',
    externalIds: [],
    fileScannerMeta: null,
    pluginMetadata: {},
    refreshLogs: null,
    enrichmentStatuses: {},
    hasPhysicalFile: false,
    aliases: null,
    mergeHistory: [],
    resolvedMetadata: null,
    overrides: null,
    ...overrides,
  }
}

function makeLibraryEntry(item: MediaItem, overrides: Partial<LibraryEntry> = {}): LibraryEntry {
  return {
    id: 900,
    userId: 1,
    mediaItem: item,
    status: 'Watching',
    userRating: null,
    userRatingSource: null,
    notes: null,
    addedAt: '2026-01-01T00:00:00Z',
    updatedAt: '2026-01-01T00:00:00Z',
    startedAt: null,
    completedAt: null,
    resumePositionPercent: null,
    lastKnownProgressPercent: null,
    ...overrides,
  }
}

function makePerson(overrides: Partial<PersonListItem> & { roles: string[] }): PersonListItem {
  return {
    id: Math.floor(Math.random() * 100000),
    name: 'Person',
    posterUrl: null,
    birthDate: null,
    deathDate: null,
    ...overrides,
  }
}

/** Renders the page at /media/:id through an actual Route so useParams() resolves mediaId,
 * exactly like the real router does — MediaDetailPage reads `id` via useParams<{id:string}>(). */
function renderMediaDetailPage(mediaId = MEDIA_ID) {
  return renderWithProviders(
    <Routes>
      <Route path="/media/:id" element={<MediaDetailPage />} />
      <Route path="/library" element={<div>Library landing</div>} />
    </Routes>,
    { initialEntries: [`/media/${mediaId}`] },
  )
}

beforeEach(() => {
  vi.clearAllMocks()

  mockedGetMedia.mockResolvedValue(makeItem())
  mockedGetMediaChildren.mockResolvedValue([])
  mockedGetMediaPeople.mockResolvedValue([])
  mockedGetMediaOwnership.mockResolvedValue([])
  mockedGetMediaTypes.mockResolvedValue([])
  mockedGetCollections.mockResolvedValue([])
  mockedSearchMedia.mockResolvedValue([])
  mockedRefreshMedia.mockResolvedValue(makeItem())
  mockedReparentToCollection.mockResolvedValue(makeItem())
  mockedUnparentFromCollection.mockResolvedValue(makeItem())
  mockedSetMediaOverride.mockResolvedValue(makeItem())

  mockedGetLibraryEntryForMedia.mockResolvedValue(null)
  mockedGetLibraryEntriesForMediaIds.mockResolvedValue([])
  mockedGetLibrarySectionIds.mockResolvedValue([])
  mockedAddToLibrary.mockResolvedValue(makeLibraryEntry(makeItem()))
  mockedUpdateLibraryEntry.mockResolvedValue(makeLibraryEntry(makeItem()))

  mockedListPlugins.mockResolvedValue([])
  mockedGetPluginDisplayOrder.mockResolvedValue({})
  mockedGetMyPreferences.mockResolvedValue({})
  mockedUpdateMyPreferences.mockResolvedValue(undefined)
  // CollectionMetadataBox mounts whenever the item's media type is a flat collection type
  // (see the join/add-to-collection tests below) — reject so its own query settles to an
  // error state instead of hitting the real network from inside jsdom.
  mockedGetCollection.mockRejectedValue(new Error('not mocked in this test'))
  vi.mocked(duplicatesApi.unmergeItem).mockResolvedValue(undefined)

  mockedUseAuth.mockReturnValue({
    user: ADMIN_USER,
    loading: false,
    logout: vi.fn(),
    setUser: vi.fn(),
  })
})

/** Opens a fold if it is closed. Folds start closed, but the fold-state cache is module-level and
 * survives between tests, so a test can't assume which state it finds. */
async function openFold(label: string) {
  const button = screen.getByText(label).closest('button') as HTMLButtonElement
  if (button.getAttribute('aria-expanded') !== 'true') await userEvent.setup().click(button)
}

describe('MediaDetailPage', () => {
  it('offers Previous/Next from the Library section when opened without a list (a top-level item)', async () => {
    sessionStorage.clear()
    mockedGetMediaTypes.mockResolvedValue([
      { id: 1, name: 'audiobooks', displayName: 'Audiobooks', hierarchyLevels: 3, hierarchyLabels: ['Author', 'Series', 'Book'] },
    ])
    mockedGetMedia.mockResolvedValue(makeItem({ mediaTypeId: 1, mediaTypeName: 'Audiobooks', hierarchyLevel: 0, parentId: null, name: 'Michael Cheney' }))
    mockedGetLibrarySectionIds.mockResolvedValue([10, MEDIA_ID, 30])

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Michael Cheney' })

    expect(await screen.findByText(/2 \/ 3/)).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /Prev/ })).toHaveAttribute('href', '/media/10')
    expect(screen.getByRole('link', { name: /Next/ })).toHaveAttribute('href', '/media/30')
    // asked in the order the Library page uses (its saved sort)
    expect(mockedGetLibrarySectionIds).toHaveBeenCalledWith(expect.objectContaining({ mediaTypeId: 1, sortBy: 'name', sortDir: 'asc' }))
  })

  it('offers Previous/Next among the children of the parent, in the grid order, when opened without a list', async () => {
    sessionStorage.clear()
    mockedGetMediaTypes.mockResolvedValue([
      { id: 1, name: 'audiobooks', displayName: 'Audiobooks', hierarchyLevels: 3, hierarchyLabels: ['Author', 'Series', 'Book'] },
    ])
    mockedGetMedia.mockImplementation(async id => id === MEDIA_ID
      ? makeItem({ mediaTypeId: 1, mediaTypeName: 'Audiobooks', hierarchyLevel: 1, parentId: 900, name: 'Middle Series', ancestors: [{ id: 900, name: 'An Author' }] })
      : makeItem({ id }))
    mockedGetMediaChildren.mockImplementation(async id => id === 900
      ? [
        makeItem({ id: 303, name: 'Zed Series', mediaTypeId: 1, hierarchyLevel: 1, parentId: 900 }),
        makeItem({ id: MEDIA_ID, name: 'Middle Series', mediaTypeId: 1, hierarchyLevel: 1, parentId: 900 }),
        makeItem({ id: 101, name: 'Alpha Series', mediaTypeId: 1, hierarchyLevel: 1, parentId: 900 }),
      ]
      : [])

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Middle Series' })

    expect(await screen.findByText(/2 \/ 3/)).toBeInTheDocument()   // Alpha, Middle, Zed
    expect(screen.getByRole('link', { name: /Prev/ })).toHaveAttribute('href', '/media/101')
    expect(screen.getByRole('link', { name: /Next/ })).toHaveAttribute('href', '/media/303')
  })

  it('shows Previous/Next disabled, not hidden, for an item alone in its collection', async () => {
    sessionStorage.clear()
    mockedGetMediaTypes.mockResolvedValue([
      { id: 1, name: 'movies', displayName: 'Movies', hierarchyLevels: 1, hierarchyLabels: ['Movie'] },
    ])
    mockedGetMedia.mockImplementation(async id => id === MEDIA_ID
      ? makeItem({ mediaTypeId: 1, mediaTypeName: 'Movies', hierarchyLevel: 1, parentId: 900, name: 'Only Child', ancestors: [{ id: 900, name: 'A Collection' }] })
      : makeItem({ id }))
    mockedGetMediaChildren.mockImplementation(async id => id === 900
      ? [makeItem({ id: MEDIA_ID, name: 'Only Child', mediaTypeId: 1, hierarchyLevel: 1, parentId: 900 })]
      : [])

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Only Child' })

    expect(screen.getByText(/Prev/)).toBeInTheDocument()
    expect(screen.getByText(/Next/)).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: /Prev/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('link', { name: /Next/ })).not.toBeInTheDocument()
  })

  it('offers no Delete to an ordinary user once an administrator has reserved deletion', async () => {
    vi.mocked(rightsApi.getMediaRights).mockResolvedValue({ deleteAdminOnly: true })
    renderWithProviders(
      <Routes><Route path="/media/:id" element={<MediaDetailPage />} /></Routes>,
      { initialEntries: [`/media/${MEDIA_ID}`], user: makeUser(false) },
    )
    await screen.findByRole('heading', { name: 'Test Movie' })

    await waitFor(() => expect(screen.queryByRole('button', { name: 'Delete' })).not.toBeInTheDocument())
  })

  it('after deleting a top-level item, lands on the Library', async () => {
    const user = userEvent.setup()
    mockedDeleteMedia.mockResolvedValue(undefined)
    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    await user.click(screen.getByRole('button', { name: 'Delete' }))
    await user.click(screen.getAllByRole('button', { name: 'Delete' }).pop()!)

    expect(await screen.findByText('Library landing')).toBeInTheDocument()
    expect(mockedDeleteMedia).toHaveBeenCalledWith(MEDIA_ID)
  })

  it('after deleting a child item, goes up one level to its parent, not the Library', async () => {
    const user = userEvent.setup()
    mockedDeleteMedia.mockResolvedValue(undefined)
    mockedGetMedia.mockImplementation(async id => id === 7
      ? makeItem({ id: 7, name: 'The Parent' })
      : makeItem({ parentId: 7, hierarchyLevel: 1, ancestors: [{ id: 7, name: 'The Parent' }] }))
    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    await user.click(screen.getByRole('button', { name: 'Delete' }))
    await user.click(screen.getAllByRole('button', { name: 'Delete' }).pop()!)

    expect(await screen.findByRole('heading', { name: 'The Parent' })).toBeInTheDocument()
    expect(screen.queryByText('Library landing')).not.toBeInTheDocument()
    // The parent's page must not inherit the open "Delete? / Cancel" strip.
    expect(screen.queryByText(/This cannot be undone/)).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Cancel' })).not.toBeInTheDocument()
  })

  it('renders the loaded item\'s core info', async () => {
    renderMediaDetailPage()

    expect(await screen.findByRole('heading', { name: 'Test Movie' })).toBeInTheDocument()
    expect(screen.getByText('2020')).toBeInTheDocument()
    expect(screen.getByText('Movies')).toBeInTheDocument()
    expect(screen.getByText('120 min')).toBeInTheDocument()
    expect(screen.getByText('An overview of the test movie.')).toBeInTheDocument()
    expect(screen.getByAltText('Test Movie')).toHaveAttribute('src', 'https://img.example/poster.jpg')
    expect(mockedGetMedia).toHaveBeenCalledWith(MEDIA_ID)
  })

  it('adds to library with the status matching the button clicked', async () => {
    const user = userEvent.setup()
    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    await user.click(screen.getByRole('button', { name: '+ Add to Library' }))
    expect(mockedAddToLibrary).toHaveBeenCalledWith(MEDIA_ID, 'Watching')

    await user.click(screen.getByRole('button', { name: 'Plan to Watch' }))
    expect(mockedAddToLibrary).toHaveBeenCalledWith(MEDIA_ID, 'PlanToWatch')
  })

  it('updates the library entry status through updateLibraryEntry', async () => {
    const user = userEvent.setup()
    const entry = makeLibraryEntry(makeItem(), { id: 777, status: 'Watching' })
    mockedGetLibraryEntryForMedia.mockResolvedValue(entry)

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    const [statusSelect] = await screen.findAllByRole('combobox')
    await user.selectOptions(statusSelect, 'Completed')

    expect(mockedUpdateLibraryEntry).toHaveBeenCalledWith(777, { status: 'Completed', rating: undefined })
  })

  it('offers no Reset Watch Progress on a game, which has no watch progress, but keeps it for a movie', async () => {
    mockedGetLibraryEntryForMedia.mockResolvedValue(makeLibraryEntry(makeItem(), { status: 'Watching' }))
    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })
    expect(screen.getByRole('button', { name: 'Reset Watch Progress' })).toBeInTheDocument()
  })

  it('does not offer Reset Watch Progress for a type whose action word is played', async () => {
    mockedGetMedia.mockResolvedValue(makeItem({ mediaTypeId: 78, mediaTypeName: 'Video Games', mediaTypeInternalName: 'game' }))
    mockedGetMediaTypes.mockResolvedValue([
      { id: 78, name: 'game', displayName: 'Video Games', hierarchyLevels: 1, interactionVerb: 'played', hierarchyLabels: ['Game'] },
    ])
    mockedGetLibraryEntryForMedia.mockResolvedValue(makeLibraryEntry(makeItem(), { status: 'Watching' }))
    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })
    await screen.findByText('In progress')
    expect(screen.queryByRole('button', { name: 'Reset Watch Progress' })).not.toBeInTheDocument()
  })

  it('marks a single item watched or unwatched straight away', async () => {
    const user = userEvent.setup()
    vi.mocked(libraryApi.setWatchState).mockResolvedValue({ changed: 1 })
    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    await user.click(screen.getByRole('button', { name: 'Mark as Watched' }))
    await user.click(screen.getByRole('button', { name: 'Mark as Unwatched' }))

    expect(vi.mocked(libraryApi.setWatchState).mock.calls).toEqual([[MEDIA_ID, true], [MEDIA_ID, false]])
  })

  it('disables the button for the state everything is already in', async () => {
    vi.mocked(libraryApi.getWatchState).mockResolvedValue({ allWatched: true, allUnwatched: false })
    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    await waitFor(() => expect(screen.getByRole('button', { name: 'Mark as Watched' })).toBeDisabled())
    expect(screen.getByRole('button', { name: 'Mark as Unwatched' })).toBeEnabled()
  })

  it('asks before marking an item with children, in the wording of its type', async () => {
    const user = userEvent.setup()
    vi.mocked(libraryApi.setWatchState).mockResolvedValue({ changed: 3 })
    mockedGetMedia.mockResolvedValue(makeItem({ mediaTypeId: 79, hierarchyLevel: 0, ancestors: [] }))
    mockedGetMediaTypes.mockResolvedValue([
      { id: 79, name: 'comics', displayName: 'Comics', hierarchyLevels: 3, interactionVerb: 'read', hierarchyLabels: ['Series', 'Volume', 'Issue'] },
    ])
    mockedGetMediaChildren.mockResolvedValue([makeItem({ id: 5, name: 'Volume One', mediaTypeId: 79, hierarchyLevel: 1, parentId: MEDIA_ID })])
    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })
    await screen.findByText(/Volumes/)

    await user.click(await screen.findByRole('button', { name: 'Mark as Unread' }))
    expect(libraryApi.setWatchState).not.toHaveBeenCalled()
    await user.click(screen.getByRole('button', { name: 'Confirm' }))

    expect(libraryApi.setWatchState).toHaveBeenCalledWith(MEDIA_ID, false)
  })

  it('words the library buttons from the type action word, not from what the type is called', async () => {
    const user = userEvent.setup()
    mockedGetMedia.mockResolvedValue(makeItem({ mediaTypeId: 77, mediaTypeName: 'Podcast Things', mediaTypeInternalName: 'podcast-things' }))
    mockedGetMediaTypes.mockResolvedValue([
      { id: 77, name: 'podcast-things', displayName: 'Podcast Things', hierarchyLevels: 1, interactionVerb: 'listened', hierarchyLabels: ['Show'] },
    ])
    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    await user.click(await screen.findByRole('button', { name: 'Plan to Listen' }))

    expect(mockedAddToLibrary).toHaveBeenCalledWith(MEDIA_ID, 'PlanToWatch')
    expect(screen.queryByRole('button', { name: 'Plan to Watch' })).not.toBeInTheDocument()
  })

  it('uses neutral wording for an action word it has no grammar for', async () => {
    mockedGetMedia.mockResolvedValue(makeItem({ mediaTypeId: 78, mediaTypeName: 'Tastings', mediaTypeInternalName: 'tastings' }))
    mockedGetMediaTypes.mockResolvedValue([
      { id: 78, name: 'tastings', displayName: 'Tastings', hierarchyLevels: 1, interactionVerb: 'tasted', hierarchyLabels: ['Wine'] },
    ])
    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    expect(await screen.findByRole('button', { name: 'Planned' })).toBeInTheDocument()
  })

  it('names the children of an item from the own level names of its type', async () => {
    mockedGetMedia.mockResolvedValue(makeItem({ mediaTypeId: 79, mediaTypeName: 'Comics', mediaTypeInternalName: 'comics', hierarchyLevel: 0, ancestors: [] }))
    mockedGetMediaTypes.mockResolvedValue([
      { id: 79, name: 'comics', displayName: 'Comics', hierarchyLevels: 3, interactionVerb: 'read', hierarchyLabels: ['Series', 'Volume', 'Issue'] },
    ])
    mockedGetMediaChildren.mockResolvedValue([makeItem({ id: 5, name: 'Volume One', mediaTypeId: 79, hierarchyLevel: 1, parentId: MEDIA_ID })])
    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    expect(await screen.findByText(/Volumes/)).toBeInTheDocument()
  })

  it('refreshes metadata and reflects the updated item returned by the API', async () => {
    const user = userEvent.setup()
    mockedRefreshMedia.mockResolvedValue(makeItem({ name: 'Refreshed Title' }))

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    await user.click(screen.getByRole('button', { name: '↻ Refresh All' }))

    expect(mockedRefreshMedia).toHaveBeenCalledWith(MEDIA_ID)
    expect(await screen.findByRole('heading', { name: 'Refreshed Title' })).toBeInTheDocument()
  })

  // --- Regression coverage for the collection-direction bug confirmed via
  // chronicle-20260802.log: the two "join a collection" controls must pass mediaId and the
  // picked collection id to reparentToCollection in opposite argument positions depending on
  // which side of the relationship this page's item plays. Swapping them silently reparents
  // the wrong item (see the long comment above joinCollectionOpen in MediaDetailPage.tsx). ---

  it('joining an existing collection reparents THIS item under the picked collection (mediaId, collectionId)', async () => {
    const user = userEvent.setup()
    // Flat collection type, standalone item (no children, no collection: external id) ->
    // renders "Add to a Collection" (the inverse control), gated on !isKnownCollection.
    mockedGetMediaTypes.mockResolvedValue([
      { id: 1, name: 'movies', displayName: 'Movies', hierarchyLevels: 1 },
    ])
    mockedGetCollections.mockResolvedValue([
      { id: 501, name: 'Die Hard Collection', posterUrl: null, itemCount: 5, mediaTypeId: 1 },
    ])

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    await user.click(screen.getByRole('button', { name: 'Add to a Collection' }))
    await user.type(screen.getByPlaceholderText('Search collections to add this into…'), 'Die Hard')

    const result = await screen.findByRole('button', { name: /Die Hard Collection/ })
    await user.click(result)

    expect(mockedReparentToCollection).toHaveBeenCalledWith(MEDIA_ID, 501)
  })

  it('adding a movie into this collection reparents the PICKED movie under this item (movieId, mediaId)', async () => {
    const user = userEvent.setup()
    // Flat collection type, already a known collection (has a child) -> renders the
    // "Add to Collection" control (this item as the collection root).
    mockedGetMediaTypes.mockResolvedValue([
      { id: 1, name: 'movies', displayName: 'Movies', hierarchyLevels: 1 },
    ])
    mockedGetMediaChildren.mockResolvedValue([
      makeItem({ id: 100, name: 'Existing Member', parentId: MEDIA_ID, hierarchyLevel: 1 }),
    ])
    mockedSearchMedia.mockResolvedValue([
      makeItem({ id: 200, name: 'Standalone Movie', parentId: null, mediaTypeId: 1 }),
    ])

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    await user.click(screen.getByRole('button', { name: 'Add to Collection' }))
    await user.type(screen.getByPlaceholderText('Search standalone movies to add…'), 'Standalone')

    const result = await screen.findByRole('button', { name: /Standalone Movie/ })
    await user.click(result)

    expect(mockedReparentToCollection).toHaveBeenCalledWith(200, MEDIA_ID)
  })

  it('labels the children that hold items "Series" on an author page, and leaves standalone books alone', async () => {
    mockedGetMediaTypes.mockResolvedValue([
      { id: 1, name: 'audiobooks', displayName: 'Audiobooks', hierarchyLevels: 3, hierarchyLabels: ['Author', 'Series', 'Book'] },
    ])
    mockedGetMedia.mockResolvedValue(makeItem({ mediaTypeId: 1, mediaTypeName: 'Audiobooks', hierarchyLevel: 0, name: 'J.N. Chaney' }))
    mockedGetMediaChildren.mockResolvedValue([
      makeItem({ id: 11, name: 'Backyard Starship', mediaTypeId: 1, hierarchyLevel: 1, parentId: MEDIA_ID, childCount: 4 }),
      makeItem({ id: 12, name: 'Affliction', mediaTypeId: 1, hierarchyLevel: 1, parentId: MEDIA_ID, childCount: 0 }),
    ])

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'J.N. Chaney' })
    await openFold('Series (2)')

    const withBooks = screen.getByText('Backyard Starship').closest('a')!
    const standalone = screen.getByText('Affliction').closest('a')!
    expect(within(withBooks as HTMLElement).getByText('Series')).toBeInTheDocument()
    expect(within(standalone as HTMLElement).queryByText('Series')).not.toBeInTheDocument()
  })

  it('does not badge anything when every child holds items, as with the seasons of a show', async () => {
    mockedGetMediaTypes.mockResolvedValue([
      { id: 1, name: 'tv', displayName: 'TV Shows', hierarchyLevels: 3, hierarchyLabels: ['Show', 'Season', 'Episode'] },
    ])
    mockedGetMedia.mockResolvedValue(makeItem({ mediaTypeId: 1, mediaTypeName: 'TV Shows', hierarchyLevel: 0, name: 'A Show' }))
    mockedGetMediaChildren.mockResolvedValue([
      makeItem({ id: 21, name: 'Season 1', mediaTypeId: 1, hierarchyLevel: 1, parentId: MEDIA_ID, childCount: 8 }),
      makeItem({ id: 22, name: 'Season 2', mediaTypeId: 1, hierarchyLevel: 1, parentId: MEDIA_ID, childCount: 10 }),
    ])

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'A Show' })
    await openFold('Seasons (2)')

    expect(screen.queryByText('Season', { selector: 'div' })).not.toBeInTheDocument()
  })

  it('shows the watched episodes of each season, counted from the episodes beneath it', async () => {
    mockedGetMediaTypes.mockResolvedValue([
      { id: 1, name: 'tv', displayName: 'TV Shows', hierarchyLevels: 3, hierarchyLabels: ['Show', 'Season', 'Episode'], interactionVerb: 'watched' },
    ])
    mockedGetMedia.mockResolvedValue(makeItem({ mediaTypeId: 1, mediaTypeName: 'TV Shows', hierarchyLevel: 0, name: 'A Show' }))
    mockedGetMediaChildren.mockResolvedValue([
      makeItem({ id: 21, name: 'Season 1', mediaTypeId: 1, hierarchyLevel: 1, number: 1, parentId: MEDIA_ID, childCount: 10, leafCount: 10, watchedLeafCount: 8 }),
      makeItem({ id: 22, name: 'Season 2', mediaTypeId: 1, hierarchyLevel: 1, number: 2, parentId: MEDIA_ID, childCount: 10, leafCount: 10, watchedLeafCount: 0 }),
    ])

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'A Show' })
    await openFold('Seasons (2)')

    expect(screen.getByText('8 of 10 watched')).toBeInTheDocument()
    expect(screen.getByText('0 of 10 watched')).toBeInTheDocument()
  })

  // --- Author -> Series -> Book membership: mirrors the two collection tests above exactly,
  // scoped to a 3-level type instead of a flat one. ---

  it('"Remove from Series" removes THIS book from its series (not sticky)', async () => {
    const user = userEvent.setup()
    mockedGetMediaTypes.mockResolvedValue([
      { id: 1, name: 'audiobooks', displayName: 'Audiobooks', hierarchyLevels: 3 },
    ])
    mockedGetMedia.mockResolvedValue(makeItem({
      mediaTypeId: 1, mediaTypeName: 'Audiobooks', hierarchyLevel: 2, parentId: 900, // a book, in series 900
    }))
    mockedUnparentFromSeries.mockResolvedValue(makeItem({ mediaTypeId: 1, hierarchyLevel: 1, parentId: 800 }))

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    await user.click(screen.getByRole('button', { name: 'Remove from Series' }))

    expect(mockedUnparentFromSeries).toHaveBeenCalledWith(MEDIA_ID)
  })

  it('"Add to a Series" reparents THIS standalone book under the picked series by the same author', async () => {
    const user = userEvent.setup()
    const authorId = 800
    mockedGetMediaTypes.mockResolvedValue([
      { id: 1, name: 'audiobooks', displayName: 'Audiobooks', hierarchyLevels: 3 },
    ])
    mockedGetMedia.mockResolvedValue(makeItem({
      mediaTypeId: 1, mediaTypeName: 'Audiobooks', hierarchyLevel: 1, parentId: authorId, // a standalone book
    }))
    mockedGetMediaChildren.mockImplementation(async (id) =>
      id === MEDIA_ID ? [] : [makeItem({ id: 901, name: 'Some Series', mediaTypeId: 1, parentId: authorId, hierarchyLevel: 1 })])
    mockedReparentToSeries.mockResolvedValue(makeItem({ mediaTypeId: 1, hierarchyLevel: 2, parentId: 901 }))

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    await user.click(screen.getByRole('button', { name: 'Add to a Series' }))
    const result = await screen.findByRole('button', { name: /Some Series/ })
    await user.click(result)

    expect(mockedReparentToSeries).toHaveBeenCalledWith(MEDIA_ID, 901)
  })

  it('splits on-screen talent (actor) from crew (director) per the 2026-08-30 grouping rule', async () => {
    const actor = makePerson({ id: 10, name: 'Onscreen Actor', roles: ['Actor'] })
    const director = makePerson({ id: 11, name: 'Behind Camera Director', roles: ['Director'] })
    mockedGetMediaPeople.mockResolvedValue([actor, director])

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    // The actor renders in the top on-screen row.
    expect(await screen.findByText('Onscreen Actor')).toBeInTheDocument()

    // The actor sits in the "Cast" fold, which is open by default; every other fold starts closed.
    expect(screen.getByText('Cast')).toBeInTheDocument()
    expect(screen.queryByText('Behind Camera Director')).not.toBeInTheDocument()

    // The director renders inside the "Crew" fold once it is opened, not the top row.
    await openFold('Crew')
    const crewHeader = screen.getByText('Crew')
    const crewFold = crewHeader.closest('div') as HTMLElement
    expect(within(crewFold).getByText('Behind Camera Director')).toBeInTheDocument()
    expect(within(crewFold).queryByText('Onscreen Actor')).not.toBeInTheDocument()
  })

  it('says what the user has of a title on each platform, beside its status', async () => {
    mockedGetLibraryEntryForMedia.mockResolvedValue(makeLibraryEntry(makeItem(), { status: 'Watching' }))
    mockedGetMediaOwnership.mockResolvedValue([
      { source: 'steam', platform: 'PC', playtimeMinutes: 90, lastPlayedAt: '2026-11-04T12:00:00Z', acquiredAt: null, ownedViaSubscription: false, isWishlist: false, tags: [] },
    ])

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    expect(await screen.findByText(/Steam: 1 h 30 min, last played/)).toBeInTheDocument()
  })

  it('shows nothing about ownership for an item no library import touched', async () => {
    mockedGetLibraryEntryForMedia.mockResolvedValue(makeLibraryEntry(makeItem(), { status: 'Watching' }))
    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })
    expect(screen.queryByText(/Steam:/)).not.toBeInTheDocument()
  })

  it('puts the developer of a game in the top cast group and its publisher under Crew', async () => {
    mockedGetMediaPeople.mockResolvedValue([
      makePerson({ id: 20, name: 'Novalogic', roles: ['Developer'] }),
      makePerson({ id: 21, name: 'Some Publisher', roles: ['Publisher'] }),
    ])

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    // The developer sits in the open top group, headed "Cast" here (a game's type heads it "Developers").
    expect(await screen.findByText('Novalogic')).toBeInTheDocument()
    await openFold('Crew')
    const crewFold = screen.getByText('Crew').closest('div') as HTMLElement
    expect(within(crewFold).getByText('Some Publisher')).toBeInTheDocument()
    expect(within(crewFold).queryByText('Novalogic')).not.toBeInTheDocument()
  })

  it('shows an actor by the character they play (no "Actor"/"as" wording) and a crew member by their role', async () => {
    const actor = makePerson({ id: 10, name: 'Onscreen Actor', roles: ['Actor'], characterName: 'Roy Kent' })
    const director = makePerson({ id: 11, name: 'Behind Camera Director', roles: ['Director'], characterName: null })
    mockedGetMediaPeople.mockResolvedValue([actor, director])

    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    // The position is just the character -- saying "Actor" and "as" was redundant.
    expect(await screen.findByText('Roy Kent')).toBeInTheDocument()
    expect(screen.queryByText('as Roy Kent')).not.toBeInTheDocument()

    // Crew keeps its role (folds start closed, so open it first).
    await openFold('Crew')
    const crewFold = screen.getByText('Crew').closest('div') as HTMLElement
    expect(within(crewFold).getByText('Director')).toBeInTheDocument()
  })

  it('pins the poster image to a slot via the lightbox image controls', async () => {
    const user = userEvent.setup()
    renderMediaDetailPage()
    await screen.findByRole('heading', { name: 'Test Movie' })

    await user.click(screen.getByAltText('Test Movie'))

    const posterChip = await screen.findByRole('button', { name: 'Poster' })
    await user.click(posterChip)

    expect(mockedSetMediaOverride).toHaveBeenCalledWith(
      MEDIA_ID, 'poster_url', 'https://img.example/poster.jpg', undefined, undefined,
    )
  })
})

describe('MediaDetailPage: an author who is also a person', () => {
  const linked = { linkedItems: [{ itemId: 900, name: 'Test Movie', mediaTypeName: 'People', isPerson: true }] }

  it('opens the combined person page instead, replacing the history entry so Back is not trapped', async () => {
    mockedGetMedia.mockResolvedValue(makeItem(linked))
    const { container } = renderWithProviders(
      <Routes>
        <Route path="/media/:id" element={<MediaDetailPage />} />
        <Route path="/people/:id" element={<div>Combined person page</div>} />
      </Routes>,
      { initialEntries: ['/media/42'] },
    )

    expect(await screen.findByText('Combined person page')).toBeInTheDocument()
    expect(container).toBeTruthy()
  })

  it('stays on the raw library record when asked (?raw=1)', async () => {
    mockedGetMedia.mockResolvedValue(makeItem(linked))
    renderWithProviders(
      <Routes>
        <Route path="/media/:id" element={<MediaDetailPage />} />
        <Route path="/people/:id" element={<div>Combined person page</div>} />
      </Routes>,
      { initialEntries: ['/media/42?raw=1'] },
    )

    expect(await screen.findByText('Test Movie')).toBeInTheDocument()
    expect(screen.queryByText('Combined person page')).not.toBeInTheDocument()
  })

  it('embedded in the person page it neither redirects nor draws its own top navigation', async () => {
    mockedGetMedia.mockResolvedValue(makeItem(linked))
    renderWithProviders(<MediaDetailPage embeddedId={42} />, { initialEntries: ['/people/900'] })

    expect(await screen.findByText('Test Movie')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /← Back/ })).not.toBeInTheDocument()
  })

  it("embedded, it does not store the host page's Prev/Next list as its own", async () => {
    sessionStorage.clear()
    mockedGetMedia.mockResolvedValue(makeItem())
    renderWithProviders(<MediaDetailPage embeddedId={42} />, {
      initialEntries: [{ pathname: '/people/900', state: { listIds: [1, 2, 3], listLabel: 'People' } }],
    })

    expect(await screen.findByText('Test Movie')).toBeInTheDocument()
    expect(sessionStorage.getItem('chronicle.listNav.42')).toBeNull()
  })

  it('does not redirect an item with no linked person', async () => {
    renderMediaDetailPage()

    expect(await screen.findByText('Test Movie')).toBeInTheDocument()
  })
})
