import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render, screen } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import LibrarySettingsPage from './LibrarySettingsPage'
import * as settings from '@/api/settings'
import * as users from '@/api/users'
import { useAuth } from '@/hooks/useAuth'

vi.mock('@/api/settings')
vi.mock('@/api/users')
vi.mock('@/hooks/useAuth')

function renderPage(isAdmin: boolean) {
  vi.mocked(useAuth).mockReturnValue({ user: { isAdmin } } as never)
  vi.mocked(settings.getAppSettings).mockResolvedValue({})
  vi.mocked(users.getMyPreferences).mockResolvedValue({} as never)
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={qc}>
      <MemoryRouter><LibrarySettingsPage /></MemoryRouter>
    </QueryClientProvider>,
  )
}

beforeEach(() => vi.resetAllMocks())

describe('LibrarySettingsPage', () => {
  // The server does not give an ordinary user the folder path, and refuses their save.
  it('keeps the Kodi collection folder from an ordinary user', () => {
    renderPage(false)

    expect(screen.queryByRole('heading', { name: 'Kodi Movie Collections' })).not.toBeInTheDocument()
  })

  it('shows the Kodi collection folder to an administrator', () => {
    renderPage(true)

    expect(screen.getByRole('heading', { name: 'Kodi Movie Collections' })).toBeInTheDocument()
  })
})
