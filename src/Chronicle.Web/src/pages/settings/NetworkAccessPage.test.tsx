import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import NetworkAccessPage from './NetworkAccessPage'
import { getNetworkAccess, saveNetworkAccess } from '@/api/networkAccess'

vi.mock('@/api/networkAccess', () => ({ getNetworkAccess: vi.fn(), saveNetworkAccess: vi.fn() }))

const current = { allowed: ['local'], blocked: [], proxies: [], yourAddress: '10.0.0.5', localNetworks: ['10.0.0.0/24'], disabled: false }

beforeEach(() => {
  vi.mocked(getNetworkAccess).mockResolvedValue(current)
  vi.mocked(saveNetworkAccess).mockReset()
})

describe('NetworkAccessPage', () => {
  it('saves one entry per line and explains every type', async () => {
    vi.mocked(saveNetworkAccess).mockResolvedValue({ ...current, blocked: ['10.0.0.9', '10.0.0.*'] })
    render(<NetworkAccessPage />)
    await userEvent.type(await screen.findByLabelText('Blocked'), '10.0.0.9{enter}10.0.0.*')
    await userEvent.click(screen.getByRole('button', { name: 'Save' }))
    expect(saveNetworkAccess).toHaveBeenCalledWith({ allowed: ['local'], blocked: ['10.0.0.9', '10.0.0.*'], proxies: [] })
    expect(await screen.findByText(/in force now/)).toBeTruthy()
    for (const type of ['CIDR range', 'First to last', 'Short range', 'Wildcard', 'Device name'])
      expect(screen.getByRole('cell', { name: type })).toBeTruthy()
  })

  it('shows why rules were not saved', async () => {
    vi.mocked(saveNetworkAccess).mockRejectedValue(new Error('Not saved: these rules would block your own address (10.0.0.5).'))
    render(<NetworkAccessPage />)
    await userEvent.click(await screen.findByRole('button', { name: 'Save' }))
    expect(await screen.findByText(/Not saved: these rules would block/)).toBeTruthy()
  })
})
