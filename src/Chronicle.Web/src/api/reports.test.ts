import { describe, it, expect, beforeEach } from 'vitest'
import { buildWeeklyActivity, buildMonthlyActivity } from './reports'
import { setDisplayFormats } from '@/utils/displayFormats'
import type { HistoryItem } from '@/types'

const today = () => {
  const d = new Date()
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`
}

describe('activity chart labels', () => {
  beforeEach(() => setDisplayFormats({ date: 'auto', time: 'auto' }))

  it('ends on today, not the day before', () => {
    setDisplayFormats({ date: 'ymd-dash' })
    const w = buildWeeklyActivity([])
    expect(w).toHaveLength(7)
    expect(w[6].day.endsWith(today())).toBe(true)
  })

  it('follows the chosen date layout', () => {
    setDisplayFormats({ date: 'dmy-dot' })
    const m = buildMonthlyActivity([])
    expect(m).toHaveLength(30)
    expect(m[29].day).toMatch(/^\d{2}\.\d{2}\.\d{4}$/)
  })

  it('counts a scrobble on the day it happened', () => {
    const h = { timestamp: new Date().toISOString() } as HistoryItem
    expect(buildWeeklyActivity([h])[6].count).toBe(1)
  })
})
