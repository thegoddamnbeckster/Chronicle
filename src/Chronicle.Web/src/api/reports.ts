/**
 * Reports API helpers.
 *
 * Client-side helpers that derive charts from existing endpoints.
 */
import client from './client'
import { formatDate, getDisplayFormats } from '@/utils/displayFormats'
import type { ApiResponse, HistoryItem, LibraryEntry, LibraryStatus, UserStats } from '@/types'

/** Fetches up to `perPage` recent history items. */
export async function getHistoryPage(page = 1, perPage = 100): Promise<HistoryItem[]> {
  const { data } = await client.get<ApiResponse<HistoryItem[]>>('/scrobble/history', {
    params: { page, perPage },
  })
  return data.data ?? []
}

/** Fetches all library entries for a given status (or all if undefined). */
export async function getLibraryPage(status?: LibraryStatus): Promise<LibraryEntry[]> {
  const { data } = await client.get<ApiResponse<LibraryEntry[]>>('/library', {
    params: { status, perPage: 500 },
  })
  return data.data ?? []
}

export { getStats } from './stats'
export type { UserStats }

// ── Client-side aggregation helpers ───────────────────────────────────────────

/** The last `count` local calendar days, oldest first, each as a real local Date and its YYYY-MM-DD key. */
function lastDays(count: number): { key: string; date: Date }[] {
  const days: { key: string; date: Date }[] = []
  for (let i = count - 1; i >= 0; i--) {
    const d = new Date()
    d.setHours(12, 0, 0, 0)
    d.setDate(d.getDate() - i)
    days.push({ key: d.toLocaleDateString('en-CA'), date: d }) // 'YYYY-MM-DD', local day
  }
  return days
}

/** Daily counts of history items over the last `count` local days, labelled by the person's date format. */
function dailyActivity(
  history: HistoryItem[],
  count: number,
  auto: Intl.DateTimeFormatOptions,
  weekday: boolean,
): Array<{ day: string; count: number }> {
  const days = lastDays(count)
  const counts = new Map(days.map(d => [d.key, 0]))
  for (const h of history) {
    const key = new Date(h.timestamp).toLocaleDateString('en-CA')
    if (counts.has(key)) counts.set(key, counts.get(key)! + 1)
  }
  return days.map(({ key, date }) => {
    // The label is drawn from the Date itself (local day), never re-parsed from the key: "2026-12-14" parses as
    // UTC midnight, which is still the 13th west of Greenwich.
    const text = formatDate(date, { auto })
    const label = weekday && getDisplayFormats().date !== 'auto'
      ? `${date.toLocaleDateString(undefined, { weekday: 'short' })} ${text}`
      : text
    return { day: label, count: counts.get(key) ?? 0 }
  })
}

/** Builds a 7-day activity array from a list of history items. */
export function buildWeeklyActivity(
  history: HistoryItem[],
): Array<{ day: string; count: number }> {
  return dailyActivity(history, 7, { weekday: 'short', month: 'short', day: 'numeric' }, true)
}

/** Builds library status counts from a list of library entries. */
export function buildStatusBreakdown(
  entries: LibraryEntry[],
): Array<{ status: string; count: number }> {
  const counts: Record<string, number> = {}
  for (const e of entries) {
    counts[e.status] = (counts[e.status] ?? 0) + 1
  }
  return Object.entries(counts)
    .map(([status, count]) => ({ status, count }))
    .sort((a, b) => b.count - a.count)
}

/** "Show › Season" breadcrumb for an item's ancestor chain, or '' if it has none
 *  (e.g. a standalone movie or a top-level show being tracked directly). */
export function ancestorBreadcrumb(ancestors?: { id: number; name: string }[]): string {
  return ancestors && ancestors.length > 0 ? ancestors.map(a => a.name).join(' › ') : ''
}

/**
 * Collapses a history list down to one entry per media item — the most recent
 * scrobble for that item — while preserving overall recency order. A single
 * episode reports progress repeatedly as it plays (0%, 1%, 55%, ...), which is
 * exactly what the raw list is for (the activity charts above count every ping
 * on purpose), but a "recent activity" list showing every ping as its own row
 * reads as the same episode watched many times instead of once, in progress.
 */
export function dedupeHistoryByMediaItem(history: HistoryItem[]): HistoryItem[] {
  const seen = new Set<number>()
  const result: HistoryItem[] = []
  for (const h of history) {
    if (seen.has(h.mediaItemId)) continue
    seen.add(h.mediaItemId)
    result.push(h)
  }
  return result
}

/** Builds a 30-day activity array (daily counts) from history items. */
export function buildMonthlyActivity(
  history: HistoryItem[],
): Array<{ day: string; count: number }> {
  return dailyActivity(history, 30, { month: 'short', day: 'numeric' }, false)
}
