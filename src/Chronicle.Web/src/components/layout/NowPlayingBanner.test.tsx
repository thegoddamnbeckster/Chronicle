import { describe, it, expect, vi } from 'vitest'
import { render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import NowPlayingBanner from './NowPlayingBanner'
import * as scrobble from '@/api/scrobble'

vi.mock('@/api/scrobble')
vi.mock('@/hooks/useAuth', () => ({ useAuth: () => ({ user: { showNowPlayingBanner: true } }) }))

const session = {
  mediaItemId: 30, mediaItemName: 'Porcelain', posterUrl: null, progressPercent: 40, elapsedMinutes: 2, runtimeMinutes: 5,
  deviceName: 'PC · MusicBee', lastUpdatedAt: new Date().toISOString(),
  ancestors: [{ id: 10, name: 'Moby' }, { id: 20, name: 'Play' }],
}

describe('NowPlayingBanner links', () => {
  it('links the artist, the album and the track to their own pages', async () => {
    vi.mocked(scrobble.getActiveSessions).mockResolvedValue([session])
    render(
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter><NowPlayingBanner /></MemoryRouter>
      </QueryClientProvider>,
    )

    expect((await screen.findByRole('link', { name: 'Moby' })).getAttribute('href')).toBe('/media/10')
    expect(screen.getByRole('link', { name: 'Play' }).getAttribute('href')).toBe('/media/20')
    expect(screen.getByRole('link', { name: 'Porcelain' }).getAttribute('href')).toBe('/media/30')
  })
})
