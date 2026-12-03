import { render, screen, fireEvent, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import * as pluginsApi from '@/api/plugins'
import { AuthFailureProvider, DISMISSED_KEY } from '@/context/AuthFailureContext'
import AuthFailureBanner from './AuthFailureBanner'

vi.mock('@/api/plugins', () => ({ getAuthFailures: vi.fn(), listPlugins: vi.fn() }))

const failure = { pluginId: 'p.one', pluginName: 'One', dbId: 1, message: 'The site wants a human check.' }

function show() {
  return render(
    <MemoryRouter>
      <AuthFailureProvider><AuthFailureBanner /></AuthFailureProvider>
    </MemoryRouter>,
  )
}

describe('AuthFailureBanner', () => {
  beforeEach(() => {
    localStorage.clear()
    localStorage.setItem('chronicle_token', 't')
    vi.mocked(pluginsApi.getAuthFailures).mockReset().mockResolvedValue([failure])
  })

  it('says what the plugin reported', async () => {
    show()
    expect(await screen.findByText('The site wants a human check.')).toBeInTheDocument()
  })

  it('stays dismissed after the page is loaded again', async () => {
    const first = show()
    fireEvent.click(await screen.findByRole('button', { name: 'Dismiss' }))
    first.unmount()

    show()
    await waitFor(() => expect(pluginsApi.getAuthFailures).toHaveBeenCalledTimes(2))
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('forgets a dismissal once the failure has cleared', async () => {
    localStorage.setItem(DISMISSED_KEY, JSON.stringify(['p.one']))
    vi.mocked(pluginsApi.getAuthFailures).mockResolvedValue([])
    show()
    await waitFor(() => expect(localStorage.getItem(DISMISSED_KEY)).toBe('[]'))
  })
})
