import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render, waitFor } from '@testing-library/react'
import { setDisplayFormats, getDisplayFormats } from '@/utils/displayFormats'

const getMyPreferences = vi.fn()
const updateMyPreferences = vi.fn().mockResolvedValue(undefined)
vi.mock('@/api/users', () => ({
  getMyPreferences: (...a: unknown[]) => getMyPreferences(...a),
  updateMyPreferences: (...a: unknown[]) => updateMyPreferences(...a),
}))
vi.mock('@/hooks/useAuth', () => ({ useAuth: () => ({ user: { id: 1 } }) }))

import { FormatAccountSync } from './FormatAccountSync'

describe('FormatAccountSync', () => {
  beforeEach(() => { vi.clearAllMocks(); setDisplayFormats({ date: 'auto', time: 'auto' }) })

  it('keeps the browser choice and sends it up when the account has none', async () => {
    setDisplayFormats({ date: 'ymd-dash', time: '24h' })
    getMyPreferences.mockResolvedValue({ dateFormat: null, timeFormat: null })
    render(<FormatAccountSync />)
    await waitFor(() => expect(updateMyPreferences).toHaveBeenCalledWith({ dateFormat: 'ymd-dash', timeFormat: '24h' }))
    expect(getDisplayFormats()).toEqual({ date: 'ymd-dash', time: '24h' })
  })

  it("takes the account's choice when it has one", async () => {
    setDisplayFormats({ date: 'ymd-dash', time: '24h' })
    getMyPreferences.mockResolvedValue({ dateFormat: 'dmy-dot', timeFormat: '12h' })
    render(<FormatAccountSync />)
    await waitFor(() => expect(getDisplayFormats()).toEqual({ date: 'dmy-dot', time: '12h' }))
    expect(updateMyPreferences).not.toHaveBeenCalled()
  })
})
