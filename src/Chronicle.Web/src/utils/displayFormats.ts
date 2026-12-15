import { useSyncExternalStore } from 'react'

/**
 * How Chronicle writes dates and times. One setting for each, kept per account (Preferences) and cached in
 * localStorage so a page draws correctly before sign-in resolves. The keys are the same ones the server accepts
 * (Chronicle.Core/Models/DisplayFormats.cs). "auto" is the browser's own locale, as before the setting existed.
 */

export type DateFormatKey =
  | 'auto' | 'ymd-dash' | 'ymd-slash' | 'dmy-slash' | 'mdy-slash' | 'dmy-dash' | 'mdy-dash' | 'dmy-dot'
  | 'd-mon-y' | 'mon-d-y' | 'd-month-y' | 'month-d-y'

export type TimeFormatKey = 'auto' | '12h' | '12h-pad' | '12h-sec' | '12h-pad-sec' | '24h' | '24h-sec'

export const DATE_FORMATS: { key: DateFormatKey; label: string }[] = [
  { key: 'auto',      label: 'Browser default' },
  { key: 'ymd-dash',  label: 'yyyy-mm-dd' },
  { key: 'ymd-slash', label: 'yyyy/mm/dd' },
  { key: 'dmy-slash', label: 'dd/mm/yyyy' },
  { key: 'mdy-slash', label: 'mm/dd/yyyy' },
  { key: 'dmy-dash',  label: 'dd-mm-yyyy' },
  { key: 'mdy-dash',  label: 'mm-dd-yyyy' },
  { key: 'dmy-dot',   label: 'dd.mm.yyyy' },
  { key: 'd-mon-y',   label: 'd Mon yyyy' },
  { key: 'mon-d-y',   label: 'Mon d, yyyy' },
  { key: 'd-month-y', label: 'd Month yyyy' },
  { key: 'month-d-y', label: 'Month d, yyyy' },
]

export const TIME_FORMATS: { key: TimeFormatKey; label: string }[] = [
  { key: 'auto',        label: 'Browser default' },
  { key: '12h',         label: 'h:mm AM/PM' },
  { key: '12h-pad',     label: 'hh:mm AM/PM' },
  { key: '12h-sec',     label: 'h:mm:ss AM/PM' },
  { key: '12h-pad-sec', label: 'hh:mm:ss AM/PM' },
  { key: '24h',         label: 'HH:mm (24-hour)' },
  { key: '24h-sec',     label: 'HH:mm:ss (24-hour)' },
]

const DATE_KEYS = new Set<string>(DATE_FORMATS.map(f => f.key))
const TIME_KEYS = new Set<string>(TIME_FORMATS.map(f => f.key))

const MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December']

// ── The current choice ────────────────────────────────────────────────────────

const DATE_STORAGE = 'chronicle.dateFormat'
const TIME_STORAGE = 'chronicle.timeFormat'

interface Choice { date: DateFormatKey; time: TimeFormatKey }

function read<T extends string>(storageKey: string, valid: Set<string>): T {
  try {
    const v = localStorage.getItem(storageKey)
    if (v && valid.has(v)) return v as T
  } catch { /* storage unavailable: browser default */ }
  return 'auto' as T
}

let choice: Choice = { date: read<DateFormatKey>(DATE_STORAGE, DATE_KEYS), time: read<TimeFormatKey>(TIME_STORAGE, TIME_KEYS) }
const listeners = new Set<() => void>()

export function getDisplayFormats(): Choice { return choice }

/** Sets either or both layouts. A key the app does not know is ignored. */
export function setDisplayFormats(next: { date?: string | null; time?: string | null }) {
  const date = next.date && DATE_KEYS.has(next.date) ? (next.date as DateFormatKey) : choice.date
  const time = next.time && TIME_KEYS.has(next.time) ? (next.time as TimeFormatKey) : choice.time
  if (date === choice.date && time === choice.time) return
  choice = { date, time }
  try {
    localStorage.setItem(DATE_STORAGE, date)
    localStorage.setItem(TIME_STORAGE, time)
  } catch { /* the choice still applies for this visit */ }
  listeners.forEach(l => l())
}

/** The current choice, redrawing the component when it changes. */
export function useDisplayFormats(): Choice {
  return useSyncExternalStore(
    cb => { listeners.add(cb); return () => { listeners.delete(cb) } },
    getDisplayFormats,
  )
}

// ── Whether the last save reached the account ────────────────────────────────

// Kept here, not in the Preferences page: a change of layout remounts the open page, which would discard the note.
let saveFailed = false
const saveListeners = new Set<() => void>()

export function setFormatSaveFailed(value: boolean) {
  if (saveFailed === value) return
  saveFailed = value
  saveListeners.forEach(l => l())
}

/** True while the most recent layout choice has not been accepted by the account. */
export function useFormatSaveFailed(): boolean {
  return useSyncExternalStore(
    cb => { saveListeners.add(cb); return () => { saveListeners.delete(cb) } },
    () => saveFailed,
  )
}

// ── Drawing ───────────────────────────────────────────────────────────────────

const two = (n: number) => String(n).padStart(2, '0')

interface Parts { y: number; m: number; d: number; h: number; min: number; s: number }

function partsOf(date: Date, utc: boolean): Parts {
  return utc
    ? { y: date.getUTCFullYear(), m: date.getUTCMonth() + 1, d: date.getUTCDate(), h: date.getUTCHours(), min: date.getUTCMinutes(), s: date.getUTCSeconds() }
    : { y: date.getFullYear(), m: date.getMonth() + 1, d: date.getDate(), h: date.getHours(), min: date.getMinutes(), s: date.getSeconds() }
}

/** A date in the given layout. Pure: the layout is a parameter, so it can be tested and previewed. */
export function formatDateAs(date: Date, key: DateFormatKey, utc = false, auto?: Intl.DateTimeFormatOptions): string {
  const p = partsOf(date, utc)
  const month = MONTHS[p.m - 1]
  switch (key) {
    case 'ymd-dash':  return `${p.y}-${two(p.m)}-${two(p.d)}`
    case 'ymd-slash': return `${p.y}/${two(p.m)}/${two(p.d)}`
    case 'dmy-slash': return `${two(p.d)}/${two(p.m)}/${p.y}`
    case 'mdy-slash': return `${two(p.m)}/${two(p.d)}/${p.y}`
    case 'dmy-dash':  return `${two(p.d)}-${two(p.m)}-${p.y}`
    case 'mdy-dash':  return `${two(p.m)}-${two(p.d)}-${p.y}`
    case 'dmy-dot':   return `${two(p.d)}.${two(p.m)}.${p.y}`
    case 'd-mon-y':   return `${p.d} ${month.slice(0, 3)} ${p.y}`
    case 'mon-d-y':   return `${month.slice(0, 3)} ${p.d}, ${p.y}`
    case 'd-month-y': return `${p.d} ${month} ${p.y}`
    case 'month-d-y': return `${month} ${p.d}, ${p.y}`
    default:
      return date.toLocaleDateString(undefined, utc ? { ...auto, timeZone: 'UTC' } : auto)
  }
}

/** A time of day in the given layout. */
export function formatTimeAs(date: Date, key: TimeFormatKey, utc = false): string {
  const p = partsOf(date, utc)
  const h12 = p.h % 12 === 0 ? 12 : p.h % 12
  const ampm = p.h < 12 ? 'AM' : 'PM'
  switch (key) {
    case '12h':         return `${h12}:${two(p.min)} ${ampm}`
    case '12h-pad':     return `${two(h12)}:${two(p.min)} ${ampm}`
    case '12h-sec':     return `${h12}:${two(p.min)}:${two(p.s)} ${ampm}`
    case '12h-pad-sec': return `${two(h12)}:${two(p.min)}:${two(p.s)} ${ampm}`
    case '24h':         return `${two(p.h)}:${two(p.min)}`
    case '24h-sec':     return `${two(p.h)}:${two(p.min)}:${two(p.s)}`
    default:
      return date.toLocaleTimeString(undefined, utc ? { timeZone: 'UTC' } : undefined)
  }
}

function toDate(value: string | number | Date | null | undefined): Date | null {
  if (value === null || value === undefined || value === '') return null
  const d = value instanceof Date ? value : new Date(value)
  return Number.isNaN(d.getTime()) ? null : d
}

/** A date by the person's choice; the text is returned unchanged when it is not a date, and '' for nothing. */
export function formatDate(
  value: string | number | Date | null | undefined,
  opts: { utc?: boolean; auto?: Intl.DateTimeFormatOptions } = {},
): string {
  const d = toDate(value)
  if (!d) return typeof value === 'string' ? value : ''
  return formatDateAs(d, choice.date, opts.utc, opts.auto)
}

/** A time of day by the person's choice. */
export function formatTime(value: string | number | Date | null | undefined): string {
  const d = toDate(value)
  if (!d) return typeof value === 'string' ? value : ''
  return formatTimeAs(d, choice.time)
}

/** A date and time by the person's choices, e.g. "2026-12-13 09:13:05 PM". */
export function formatDateTime(
  value: string | number | Date | null | undefined,
  opts: { auto?: Intl.DateTimeFormatOptions } = {},
): string {
  const d = toDate(value)
  if (!d) return typeof value === 'string' ? value : ''
  // Both left at the browser default: exactly what each page showed before the setting existed.
  if (choice.date === 'auto' && choice.time === 'auto') return d.toLocaleString(undefined, opts.auto)
  return `${formatDateAs(d, choice.date)} ${formatTimeAs(d, choice.time)}`
}
