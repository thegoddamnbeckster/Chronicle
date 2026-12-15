import { describe, it, expect, beforeEach } from 'vitest'
import {
  DATE_FORMATS, TIME_FORMATS, formatDate, formatDateAs, formatDateTime, formatTime, formatTimeAs, setDisplayFormats,
} from './displayFormats'

// 2026-12-13 21:13:05 local time (9:13:05 PM)
const evening = new Date(2026, 11, 13, 21, 13, 5)
const midnight = new Date(2026, 0, 3, 0, 7, 9)
const noon = new Date(2026, 0, 3, 12, 7, 9)

beforeEach(() => { localStorage.clear(); setDisplayFormats({ date: 'auto', time: 'auto' }) })

describe('date layouts', () => {
  it.each([
    ['ymd-dash', '2026-12-13'], ['ymd-slash', '2026/12/13'], ['dmy-slash', '13/12/2026'], ['mdy-slash', '12/13/2026'],
    ['dmy-dash', '13-12-2026'], ['mdy-dash', '12-13-2026'], ['dmy-dot', '13.12.2026'],
    ['d-mon-y', '13 Dec 2026'], ['mon-d-y', 'Dec 13, 2026'], ['d-month-y', '13 December 2026'], ['month-d-y', 'December 13, 2026'],
  ] as const)('%s draws %s', (key, text) => expect(formatDateAs(evening, key)).toBe(text))

  it('pads single-digit days and months in numeric layouts but not in named ones', () => {
    expect(formatDateAs(midnight, 'ymd-dash')).toBe('2026-01-03')
    expect(formatDateAs(midnight, 'd-mon-y')).toBe('3 Jan 2026')
  })

  it('draws a calendar date in UTC without sliding a day for a viewer west of UTC', () => {
    expect(formatDateAs(new Date('1973-04-03T00:00:00Z'), 'ymd-dash', true)).toBe('1973-04-03')
  })

  it('has a layout for every key the server accepts', () => {
    expect(DATE_FORMATS.map(f => f.key)).toEqual(['auto', 'ymd-dash', 'ymd-slash', 'dmy-slash', 'mdy-slash', 'dmy-dash', 'mdy-dash', 'dmy-dot', 'd-mon-y', 'mon-d-y', 'd-month-y', 'month-d-y'])
  })
})

describe('time layouts', () => {
  it.each([
    ['12h', '9:13 PM'], ['12h-pad', '09:13 PM'], ['12h-sec', '9:13:05 PM'], ['12h-pad-sec', '09:13:05 PM'],
    ['24h', '21:13'], ['24h-sec', '21:13:05'],
  ] as const)('%s draws %s', (key, text) => expect(formatTimeAs(evening, key)).toBe(text))

  it('writes midnight as 12 AM and noon as 12 PM', () => {
    expect(formatTimeAs(midnight, '12h')).toBe('12:07 AM')
    expect(formatTimeAs(noon, '12h-pad-sec')).toBe('12:07:09 PM')
    expect(formatTimeAs(midnight, '24h')).toBe('00:07')
  })

  it('has a layout for every key the server accepts', () => {
    expect(TIME_FORMATS.map(f => f.key)).toEqual(['auto', '12h', '12h-pad', '12h-sec', '12h-pad-sec', '24h', '24h-sec'])
  })
})

describe('the saved choice', () => {
  it('draws a date and time by the two settings, each on its own', () => {
    setDisplayFormats({ date: 'ymd-dash', time: '12h-pad-sec' })
    expect(formatDateTime(evening)).toBe('2026-12-13 09:13:05 PM')
    setDisplayFormats({ time: '24h' })
    expect(formatDateTime(evening)).toBe('2026-12-13 21:13')
    expect(formatDate(evening)).toBe('2026-12-13')
    expect(formatTime(evening)).toBe('21:13')
  })

  it('keeps a page\'s own browser-default style while both are on "auto"', () => {
    expect(formatDateTime(evening, { auto: { dateStyle: 'short', timeStyle: 'short' } }))
      .toBe(evening.toLocaleString(undefined, { dateStyle: 'short', timeStyle: 'short' }))
  })

  it('remembers the choice in the browser and ignores a key it does not know', () => {
    setDisplayFormats({ date: 'dmy-dot', time: 'nonsense' })
    expect(localStorage.getItem('chronicle.dateFormat')).toBe('dmy-dot')
    expect(localStorage.getItem('chronicle.timeFormat')).toBe('auto')
  })

  it('returns text that is not a date unchanged, and nothing for nothing', () => {
    expect(formatDateTime('not a date')).toBe('not a date')
    expect(formatDate(null)).toBe('')
  })
})

describe('save-failed flag', () => {
  it('is shared state, so a remounted page still sees it', async () => {
    const { setFormatSaveFailed, useFormatSaveFailed } = await import('./displayFormats')
    const { renderHook, act } = await import('@testing-library/react')
    const first = renderHook(() => useFormatSaveFailed())
    act(() => setFormatSaveFailed(true))
    first.unmount()
    const second = renderHook(() => useFormatSaveFailed())
    expect(second.result.current).toBe(true)
    act(() => setFormatSaveFailed(false))
    expect(second.result.current).toBe(false)
  })
})
