import { useState, useEffect, useCallback, useRef } from 'react'
import { Link } from 'react-router-dom'
import AdvancedToggle from '@/components/ui/AdvancedToggle'
import {
  getBackgroundTasks,
  updateBackgroundTask,
  moveBackgroundTask,
  runBackgroundTask,
  type BackgroundTask,
} from '@/api/backgroundTasks'
import {
  getEnrichmentStats,
  resetEnrichment,
  runEnrichment,
  type EnrichmentStats,
} from '@/api/enrichment'
import { getImportProgress, type ImportProgressState } from '@/api/scan'
import { getRecordsSummary, retryFailedRecords, type RecordsSummary } from '@/api/records'
import {
  cronToParams,
  paramsToCron,
  describeSchedule,
  validateParams,
  DEFAULT_PARAMS,
  type Frequency,
  type ScheduleParams,
} from '@/utils/cronBuilder'
import { ApiError } from '@/api/client'
import styles from './BackgroundTasksPage.module.css'
import { formatDateTime } from '@/utils/displayFormats'

// ── Helpers ─────────────────────────────────────────────────────────────────

/** Format a UTC ISO string as a local datetime string. */
function fmtLocal(iso: string | null): string {
  if (!iso) return 'Never'
  return formatDateTime(iso, { auto: { dateStyle: 'medium', timeStyle: 'short' } })
}

/** Format a UTC ISO string as a relative string (e.g. "2 hours ago"). */
function fmtRelative(iso: string | null): string {
  if (!iso) return 'Never'
  const diffMs = Date.now() - new Date(iso).getTime()
  const diffSec = Math.round(diffMs / 1000)
  if (Math.abs(diffSec) < 60) return 'Just now'
  const diffMin = Math.round(diffSec / 60)
  if (Math.abs(diffMin) < 60) return `${Math.abs(diffMin)}m ${diffMs > 0 ? 'ago' : 'from now'}`
  const diffHr = Math.round(diffMin / 60)
  if (Math.abs(diffHr) < 24) return `${Math.abs(diffHr)}h ${diffMs > 0 ? 'ago' : 'from now'}`
  const diffDay = Math.round(diffHr / 24)
  return `${Math.abs(diffDay)}d ${diffMs > 0 ? 'ago' : 'from now'}`
}

function statusBadge(task: BackgroundTask) {
  // Started but held back by a higher-priority task that cannot share the database.
  if (task.waitingFor) return { cls: styles.paused, label: 'Paused' }
  if (task.isRunning) return { cls: styles.running, label: 'Running' }
  if (task.lastRunSucceeded === null) return { cls: styles.idle, label: 'Idle' }
  if (task.lastRunSucceeded) return { cls: styles.success, label: 'Success' }
  return { cls: styles.failed, label: 'Failed' }
}

const DOW_LABELS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat']


// ── Scan import progress banner ───────────────────────────────────────────
// Shown while the scheduled scan is actively importing groups. Polls
// GET /scan/import-progress every second so the user can see live updates
// without needing to navigate to the Scan page.

interface ScanProgressBannerProps {
  progress: ImportProgressState | null
}

function ScanProgressBanner({ progress }: ScanProgressBannerProps) {
  if (!progress?.isRunning) return null

  const pct = progress.total > 0 ? Math.round((progress.processed / progress.total) * 100) : 0
  const hasCount = progress.total > 0
  const detail = progress.currentItemName ?? progress.statusMessage

  return (
    <div className={styles.scanProgressBanner}>
      <div className={styles.scanProgressHeader}>
        <span className={styles.progressSpinnerInline} />
        <span className={styles.scanProgressTitle}>
          {hasCount
            ? <>
                {progress.processed.toLocaleString()} of {progress.total.toLocaleString()} files
                {detail && <span className={styles.scanProgressCurrent}> — {detail}</span>}
              </>
            : (progress.statusMessage ?? 'File Scanner running…')
          }
        </span>
        {hasCount && <span className={styles.scanProgressPct}>{pct}%</span>}
      </div>
      {hasCount && (
        <div className={styles.scanProgressTrack}>
          <div className={styles.scanProgressFill} style={{ width: `${pct}%` }} />
        </div>
      )}
    </div>
  )
}

// ── Enrichment status section ─────────────────────────────────────────────

interface EnrichmentSectionProps {
  /** True when any enrichment background task is actively running. */
  enrichmentRunning: boolean
  /** The scheduled_scan background task, if present. */
  scanTask: BackgroundTask | undefined
  /** Whether the scan task is currently marked running (optimistic). */
  scanIsRunning: boolean
  /** Live scan progress from GET /scan/import-progress (null when not running). */
  scanProgress: ImportProgressState | null
  /** Callback to trigger a Run Now on the scan task. */
  onRunScan: () => Promise<void>
  /** Callback to trigger enrichment for a specific plugin via the task scheduler. */
  onRunPlugin: (pluginId: string) => void
  /** Set of plugin IDs whose enrichment task is currently running (optimistic). */
  runningPluginIds: Set<string>
  /** Each plugin's scheduled fetch-missing-metadata task, for the same status badge the task cards show. */
  pluginFetchTasks: Map<string, BackgroundTask>
}

function EnrichmentSection({ enrichmentRunning, scanTask, scanIsRunning, scanProgress, onRunScan, onRunPlugin, runningPluginIds, pluginFetchTasks }: EnrichmentSectionProps) {
  const [stats, setStats] = useState<EnrichmentStats[]>([])
  const [loading, setLoading] = useState(true)
  const [refreshing, setRefreshing] = useState(false)

  const load = useCallback(async () => {
    try {
      const data = await getEnrichmentStats()
      setStats(data)
    } catch {
      // silently ignore — section will show empty
    } finally {
      setLoading(false)
    }
  }, [])

  useEffect(() => { load() }, [load])

  // Poll at 2s while enrichment is actively running so numbers update in near
  // real-time; fall back to 10s when idle to keep API traffic low.
  useEffect(() => {
    const interval = enrichmentRunning ? 2_000 : 10_000
    const id = setInterval(load, interval)
    return () => clearInterval(id)
  }, [load, enrichmentRunning])

  // When enrichment transitions from running → idle, fire one immediate refresh
  // so the final pending→completed counts are captured before polling slows to 10s.
  const prevRunningRef = useRef(enrichmentRunning)
  useEffect(() => {
    if (prevRunningRef.current && !enrichmentRunning) load()
    prevRunningRef.current = enrichmentRunning
  }, [enrichmentRunning, load])

  async function handleRefresh() {
    setRefreshing(true)
    await load()
    setRefreshing(false)
  }

  async function handleReset(pluginId: string, scope: 'exhausted' | 'all') {
    try {
      await resetEnrichment(pluginId, scope)
      await load()
    } catch {
      // ignore
    }
  }

return (
    <div className={styles.enrichmentSection}>
      <div className={styles.sectionHeader}>
        <h2 className={styles.sectionTitle}>Enrichment Status</h2>
        <button
          className={styles.refreshBtn}
          onClick={handleRefresh}
          disabled={refreshing}
          title="Refresh enrichment stats"
        >
          {refreshing ? '↻ Refreshing…' : '↻ Refresh'}
        </button>
      </div>
      {loading ? (
        <p className={styles.loading}>Loading enrichment stats…</p>
      ) : stats.length === 0 ? (
        <p className={styles.enrichmentEmpty}>No metadata plugins installed. Install a plugin in Settings → Plugins to enable enrichment.</p>
      ) : (
        <div className={styles.card}>
          <div className={styles.enrichTableWrap}>
          <table className={styles.enrichTable}>
            <thead>
              <tr>
                <th className={styles.enrichTh}>Plugin</th>
                <th className={`${styles.enrichTh} ${styles.enrichThNum}`}>Pending</th>
                <th className={`${styles.enrichTh} ${styles.enrichThNum}`}>Completed</th>
                <th className={`${styles.enrichTh} ${styles.enrichThNum}`}>Failed</th>
                <th className={`${styles.enrichTh} ${styles.enrichThNum}`}>Exhausted</th>
                <th className={`${styles.enrichTh} ${styles.enrichThNum}`}>Not Found</th>
                <th className={`${styles.enrichTh} ${styles.enrichThNum}`}>Skipped</th>
                <th className={styles.enrichTh}>Actions</th>
              </tr>
            </thead>
            <tbody>
              {scanTask && (
                <tr key="__scan" className={styles.enrichRow}>
                  <td className={styles.enrichTd}>File Scanner</td>
                  {/* Pending = files remaining */}
                  <td className={`${styles.enrichTd} ${styles.enrichTdNum}`}>
                    {scanProgress
                      ? <span style={{ color: 'var(--accent)', fontWeight: 600 }}>{Math.max(0, scanProgress.total - scanProgress.processed).toLocaleString()}</span>
                      : <span style={{ color: 'var(--text-muted)' }}>—</span>}
                  </td>
                  {/* Completed = files processed / total */}
                  <td className={`${styles.enrichTd} ${styles.enrichTdNum}`}>
                    {scanProgress
                      ? <span style={{ color: 'var(--accent)', fontWeight: 600 }}>
                          {scanProgress.processed.toLocaleString()}
                          <span style={{ color: 'var(--text-muted)', fontWeight: 400 }}> / {scanProgress.total.toLocaleString()}</span>
                        </span>
                      : <span style={{ color: 'var(--text-muted)' }}>—</span>}
                  </td>
                  {/* Remaining columns merged — show folder/item context while scanning.
                      max-width:0 + overflow:hidden stops long paths from wrapping and
                      growing the row height (standard table-cell truncation trick). */}
                  <td colSpan={4} className={`${styles.enrichTd} ${styles.enrichTdClip}`} style={{ color: 'var(--text-muted)', fontStyle: 'italic', fontSize: '0.82rem' }}>
                    {scanProgress
                      ? scanProgress.currentItemName
                        ? <>{scanProgress.statusMessage && <span style={{ opacity: 0.6 }}>{scanProgress.statusMessage} — </span>}{scanProgress.currentItemName}</>
                        : (scanProgress.statusMessage ?? null)
                      : null}
                  </td>
                  <td className={`${styles.enrichTd} ${styles.enrichActions}`}>
                    {(() => {
                      const { cls, label } = scanIsRunning ? { cls: styles.running, label: 'Running' } : statusBadge(scanTask)
                      const failed = !scanIsRunning && scanTask.lastRunSucceeded === false
                      return (
                        <span
                          className={`${styles.badge} ${cls}`}
                          title={failed && scanTask.lastErrorMessage ? scanTask.lastErrorMessage : scanTask.lastRunAt ? `Last run ${fmtLocal(scanTask.lastRunAt)}` : undefined}
                        >
                          {label}
                        </span>
                      )
                    })()}
                    <button
                      className={styles.runBtn}
                      onClick={onRunScan}
                      disabled={scanIsRunning}
                      title={`Runs the scheduled task: ${scanTask.displayName}`}
                    >
                      {scanIsRunning ? 'Running…' : 'Run Now'}
                    </button>
                  </td>
                </tr>
              )}
              {stats.map(s => s.integrityBlockedAt ? (
                // Not loaded: the plugin's files changed without approval. Said in place of the counts and buttons,
                // as the Plugins page does, so it cannot be mistaken for a plugin with nothing to do.
                <tr key={s.pluginId} className={styles.enrichRow}>
                  <td className={styles.enrichTd}>{s.pluginName}</td>
                  <td colSpan={7} className={styles.enrichTd} style={{ color: 'var(--error, #f87171)', fontWeight: 600 }}>
                    Blocked due to unapproved file changes
                    <span style={{ color: 'var(--text-muted)', fontWeight: 400 }}>
                      {' '}— it will not run until an administrator approves them on the{' '}
                      <Link to="/plugins" style={{ color: 'var(--accent)' }}>Plugins page</Link>.
                    </span>
                  </td>
                </tr>
              ) : (
                <tr key={s.pluginId} className={styles.enrichRow}>
                  <td className={styles.enrichTd}>{s.pluginName}</td>
                  {(
                    [
                      ['pending',   'Pending'],
                      ['completed', 'Completed'],
                      ['failed',    'Failed'],
                      ['exhausted', 'Exhausted'],
                      ['notFound',  'NotFound'],
                      ['skipped',   'Skipped'],
                    ] as [keyof typeof s, string][]
                  ).map(([field, statusParam]) => {
                    const count = s[field] as number
                    return (
                      <td key={field} className={`${styles.enrichTd} ${styles.enrichTdNum}`}>
                        {count > 0 ? (
                          <Link
                            to={`/settings/enrichment/${encodeURIComponent(s.pluginId)}?status=${statusParam}`}
                            style={{ color: 'var(--accent)', textDecoration: 'none', fontWeight: 600 }}
                          >
                            {count.toLocaleString()}
                          </Link>
                        ) : (
                          <span style={{ color: 'var(--text-muted)' }}>0</span>
                        )}
                      </td>
                    )
                  })}
                  <td className={`${styles.enrichTd} ${styles.enrichActions}`}>
                    {(() => {
                      const t = pluginFetchTasks.get(s.pluginId)
                      if (!t) return null
                      const running = runningPluginIds.has(s.pluginId) && !t.waitingFor
                      const { cls, label } = running ? { cls: styles.running, label: 'Running' } : statusBadge(t)
                      const failed = !running && t.lastRunSucceeded === false
                      return (
                        <span
                          className={`${styles.badge} ${cls}`}
                          title={failed && t.lastErrorMessage ? t.lastErrorMessage : t.lastRunAt ? `Last run ${fmtLocal(t.lastRunAt)}` : undefined}
                        >
                          {label}
                        </span>
                      )
                    })()}
                    <button
                      className={styles.runBtn}
                      onClick={() => onRunPlugin(s.pluginId)}
                      disabled={runningPluginIds.has(s.pluginId)}
                      title={pluginFetchTasks.get(s.pluginId)
                        ? `Runs the scheduled task: ${pluginFetchTasks.get(s.pluginId)!.displayName}`
                        : 'Runs enrichment for this plugin'}
                    >
                      {runningPluginIds.has(s.pluginId) ? 'Running…' : 'Run Now'}
                    </button>
                    <button
                      className={styles.editBtn}
                      onClick={() => handleReset(s.pluginId, 'exhausted')}
                      title="Reset items marked as exhausted so they will be retried"
                    >
                      Reset Exhausted
                    </button>
                    <button
                      className={styles.editBtn}
                      onClick={() => handleReset(s.pluginId, 'all')}
                      title="Reset all enrichment state for this plugin"
                    >
                      Reset All
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
          </div>
          <RecordsSection />
        </div>
      )}
    </div>
  )
}

// ── Provider records ─────────────────────────────────────────────────────────

const RECORD_STATES = ['Queued', 'Held', 'Failed', 'Gone', 'NotPermitted'] as const

const RECORD_STATE_HELP: Record<(typeof RECORD_STATES)[number], string> = {
  Queued: 'Not cached yet; waiting to be fetched from the source.',
  Held: 'Cached. Fetched and stored; fetched again only when its refresh period passes.',
  Failed: 'The last fetch failed (the source was unreachable or refused). Retry failed puts them back in the queue.',
  Gone: 'The source no longer has this record. The cached copy is kept.',
  NotPermitted: 'The source would not allow this record to be fetched.',
}

/** What each plugin's record job holds: every pressing, label and list a plugin keeps whole, by state, with a way to put the failed ones back. */
function RecordsSection() {
  const [summary, setSummary] = useState<RecordsSummary | null>(null)
  const [busy, setBusy] = useState<string | null>(null)

  const load = useCallback(async () => {
    try { setSummary(await getRecordsSummary()) } catch { /* not an administrator, or nothing yet: the section stays out of the way */ }
  }, [])
  useEffect(() => {
    load()
    const id = setInterval(load, 15_000)
    return () => clearInterval(id)
  }, [load])

  const plugins = Array.from(new Set((summary?.records ?? []).map(r => r.pluginId))).sort()
  if (!summary || plugins.length === 0) return null
  const count = (pluginId: string, state: string) => summary.records.find(r => r.pluginId === pluginId && r.state === state)?.count ?? 0

  async function retry(pluginId: string) {
    setBusy(pluginId)
    try { await retryFailedRecords(pluginId); await load() } finally { setBusy(null) }
  }

  return (
    <div data-testid="records-section" style={{ marginTop: '1.25rem', paddingTop: '1rem', borderTop: '1px solid var(--border)' }}>
      <h3 style={{ margin: '0 0 0.25rem', fontSize: '0.95rem' }}>Provider Records (cache)</h3>
      <p style={{ margin: '0 0 0.75rem', fontSize: '0.8rem', color: 'var(--text-muted)', lineHeight: 1.45 }}>
        A cache of the records some plugins fetch from their source (for example every release, label or list), so Chronicle can build
        titles from them without asking the source again. Records are fetched in the background, one at a time; each row counts one
        plugin's cache by state. Hover a heading for what it means. Nothing is removed when a source stops returning a record.
      </p>
      <div className={styles.enrichTableWrap}>
        <table className={styles.enrichTable}>
          <thead>
            <tr>
              <th className={styles.enrichTh}>Plugin</th>
              {RECORD_STATES.map(st => <th key={st} className={`${styles.enrichTh} ${styles.enrichThNum}`} title={RECORD_STATE_HELP[st]}>{st === 'NotPermitted' ? 'Not permitted' : st}</th>)}
              <th className={styles.enrichTh} title="Sets of records that could not be combined into a title, with the reason on hover. Retry failed tries them again.">Groups failed</th>
              <th className={styles.enrichTh} />
            </tr>
          </thead>
          <tbody>
            {plugins.map(p => {
              const failedGroups = summary.failedGroups.filter(g => g.pluginId === p)
              return (
                <tr key={p} className={styles.enrichRow}>
                  <td className={styles.enrichTd}>{p.replace('chronicle.plugin.', '')}</td>
                  {RECORD_STATES.map(st => <td key={st} className={`${styles.enrichTd} ${styles.enrichTdNum}`}>{count(p, st).toLocaleString()}</td>)}
                  <td className={`${styles.enrichTd} ${styles.enrichTdNum}`} title={failedGroups.map(g => `${g.groupKey}: ${g.lastError ?? ''}`).join('\n')}>{failedGroups.length}</td>
                  <td className={`${styles.enrichTd} ${styles.enrichActions}`}>
                    <button className={styles.editBtn} onClick={() => retry(p)} disabled={busy === p || (count(p, 'Failed') === 0 && failedGroups.length === 0)}
                      title="Put this plugin's failed records back in the queue">Retry failed</button>
                  </td>
                </tr>
              )
            })}
          </tbody>
        </table>
      </div>
    </div>
  )
}

// ── Schedule editor ──────────────────────────────────────────────────────────

interface ScheduleEditorProps {
  taskId: string
  initialCron: string
  isEnabled: boolean
  onSave: (taskId: string, cron: string, enabled: boolean) => Promise<void>
  onCancel: () => void
}

function ScheduleEditor({ taskId, initialCron, isEnabled, onSave, onCancel }: ScheduleEditorProps) {
  const [params, setParams] = useState<ScheduleParams>(
    () => cronToParams(initialCron) ?? DEFAULT_PARAMS,
  )
  const [rawCron, setRawCron] = useState(initialCron)
  const [useRaw, setUseRaw]   = useState(cronToParams(initialCron) === null)
  const [enabled, setEnabled] = useState(isEnabled)
  const [saving, setSaving]   = useState(false)
  const [saveError, setSaveError] = useState<string | null>(null)

  function updateParams(next: Partial<ScheduleParams>) {
    const merged = { ...params, ...next }
    setParams(merged)
    setRawCron(paramsToCron(merged))
  }

  function handleRawChange(val: string) {
    setRawCron(val)
    const parsed = cronToParams(val)
    if (parsed) setParams(parsed)
  }

  function validateRaw(): { ok: boolean; msg: string } {
    const parts = rawCron.trim().split(/\s+/)
    if (parts.length !== 5) {
      return {
        ok: false,
        msg: "This isn't a valid cron expression. A cron expression has five fields: minute, hour, day-of-month, month, day-of-week. Example: 0 */4 * * * (every 4 hours).",
      }
    }
    return { ok: true, msg: '' }
  }

  const paramError = validateParams(params)
  const rawValidation = validateRaw()
  const canSave = useRaw ? rawValidation.ok : paramError === null

  async function handleSave() {
    if (!canSave) return
    setSaving(true)
    setSaveError(null)
    try {
      await onSave(taskId, useRaw ? rawCron.trim() : paramsToCron(params), enabled)
    } catch (err) {
      if (err instanceof ApiError) setSaveError(err.message)
      else setSaveError('An unexpected error occurred. Please try again.')
    } finally {
      setSaving(false)
    }
  }

  const freq = params.frequency

  return (
    <div className={styles.scheduleEditor}>
      <h3 className={styles.editorTitle}>Edit Schedule</h3>

      {/* Enable toggle */}
      <div className={styles.formRow}>
        <span className={styles.label}>Enabled</span>
        <button
          role="switch"
          aria-checked={enabled}
          className={`${styles.toggle} ${enabled ? styles.toggleOn : ''}`}
          onClick={() => setEnabled(!enabled)}
        >
          <span className={styles.toggleThumb} />
        </button>
      </div>

      {/* Frequency */}
      <div className={styles.formRow}>
        <span className={styles.label}>Frequency</span>
        <select
          className={styles.select}
          value={freq}
          onChange={e => updateParams({ frequency: e.target.value as Frequency })}
        >
          <option value="minutes">Minutes</option>
          <option value="hours">Hours</option>
          <option value="daily">Daily</option>
          <option value="weekly">Weekly</option>
          <option value="monthly">Monthly</option>
        </select>
      </div>

      {/* Interval (minutes / hours) */}
      {(freq === 'minutes' || freq === 'hours') && (
        <div className={styles.formRow}>
          <span className={styles.label}>Every</span>
          <input
            type="number"
            className={styles.numberInput}
            min={1}
            max={freq === 'minutes' ? 59 : 23}
            value={params.interval}
            onChange={e => updateParams({ interval: parseInt(e.target.value) || 1 })}
          />
          <span className={styles.label}>{freq}</span>
        </div>
      )}

      {/* Time of day */}
      {(freq === 'daily' || freq === 'weekly' || freq === 'monthly') && (
        <div className={styles.formRow}>
          <span className={styles.label}>At</span>
          <input
            type="time"
            className={styles.timeInput}
            value={`${String(params.timeHour).padStart(2, '0')}:${String(params.timeMinute).padStart(2, '0')}`}
            onChange={e => {
              const [h, m] = e.target.value.split(':').map(Number)
              updateParams({ timeHour: h, timeMinute: m })
            }}
          />
        </div>
      )}

      {/* Day of week */}
      {freq === 'weekly' && (
        <div className={styles.dowRow}>
          {DOW_LABELS.map((label, i) => (
            <button
              key={i}
              className={`${styles.dowBtn} ${params.daysOfWeek.includes(i) ? styles.dowBtnActive : ''}`}
              onClick={() => {
                const next = params.daysOfWeek.includes(i)
                  ? params.daysOfWeek.filter(d => d !== i)
                  : [...params.daysOfWeek, i].sort()
                updateParams({ daysOfWeek: next })
              }}
            >
              {label}
            </button>
          ))}
        </div>
      )}

      {/* Day of month */}
      {freq === 'monthly' && (
        <div className={styles.formRow}>
          <span className={styles.label}>On day</span>
          <input
            type="number"
            className={styles.numberInput}
            min={1}
            max={31}
            value={params.dayOfMonth}
            onChange={e => updateParams({ dayOfMonth: parseInt(e.target.value) || 1 })}
          />
          <span className={styles.label}>of the month</span>
        </div>
      )}

      {!useRaw && paramError && <p className={styles.fieldError}>{paramError}</p>}
      {!useRaw && !paramError && <p className={styles.preview}>{describeSchedule(params)}</p>}

      {/* Advanced: raw cron */}
      <AdvancedToggle label="Advanced: edit cron expression directly">
        <div className={styles.formRow}>
          <input
            type="text"
            className={styles.cronInput}
            value={rawCron}
            onChange={e => { setUseRaw(true); handleRawChange(e.target.value) }}
            onFocus={() => setUseRaw(true)}
            placeholder="0 */4 * * *"
            spellCheck={false}
          />
        </div>
        {useRaw && (
          <p className={`${styles.cronPreview} ${rawValidation.ok ? styles.cronOk : styles.cronErr}`}>
            {rawValidation.ok ? 'Cron expression looks valid.' : rawValidation.msg}
          </p>
        )}
      </AdvancedToggle>

      {saveError && <p className={styles.saveError}>{saveError}</p>}

      <div className={styles.editorButtons}>
        <button className={styles.saveBtn} onClick={handleSave} disabled={saving || !canSave}>
          {saving ? 'Saving…' : 'Save'}
        </button>
        <button className={styles.cancelBtn} onClick={onCancel}>Cancel</button>
      </div>
    </div>
  )
}

// ── TaskCard ─────────────────────────────────────────────────────────────────

interface TaskCardProps {
  task: BackgroundTask
  isRunning: boolean
  isEditing: boolean
  onRunNow: () => void
  onEdit: () => void
  onSave: (taskId: string, cron: string, enabled: boolean) => Promise<void>
  onCancelEdit: () => void
  onToggle: () => void
  onMove: (direction: 'up' | 'down') => void
}

function TaskCard({ task, isRunning, isEditing, onRunNow, onEdit, onSave, onCancelEdit, onToggle, onMove }: TaskCardProps) {
  const { cls, label } = statusBadge(task)
  const brandColor = task.brandColorDark ?? undefined
  const [confirmPending, setConfirmPending] = useState(false)

  return (
    <div
      className={`${styles.card} ${task.pluginId ? styles.cardPlugin : ''}`}
      style={brandColor ? { '--plugin-brand-color': brandColor } as React.CSSProperties : undefined}
    >
      <div className={styles.cardHeader}>
        <div className={styles.cardTitleGroup}>
          <div className={styles.cardTitleText}>
            <h2 className={styles.taskName}>{task.displayName}</h2>
            <p className={styles.taskDesc}>{task.description}</p>
          </div>
        </div>
        <div className={styles.cardActions}>
          <span className={`${styles.badge} ${cls}`}>{label}</span>
          {task.isRunnable && (
            <button
              role="switch"
              aria-checked={task.isEnabled}
              className={`${styles.toggle} ${task.isEnabled ? styles.toggleOn : ''}`}
              onClick={onToggle}
              title={task.isEnabled ? 'Disable task' : 'Enable task'}
            >
              <span className={styles.toggleThumb} />
            </button>
          )}
          {task.isRunnable && (
            <button
              className={styles.runBtn}
              onClick={() => task.runConfirmation ? setConfirmPending(true) : onRunNow()}
              disabled={isRunning}
            >
              {isRunning ? (task.waitingFor ? 'Waiting…' : 'Running…') : 'Run Now'}
            </button>
          )}
          {task.schedulable && (
            <button
              className={styles.editBtn}
              onClick={onEdit}
            >
              {isEditing ? 'Close' : 'Schedule'}
            </button>
          )}
        </div>
      </div>

      {task.lastRunSucceeded === false && task.lastErrorMessage && !isRunning && (
        <p className={styles.errorText}>{task.lastErrorMessage}</p>
      )}

      {task.waitingFor && (
        <p className={styles.taskDesc}>Paused until {task.waitingFor} is done: it has a higher priority and the two cannot share the database.</p>
      )}

      <div className={styles.metaGrid}>
        <div className={styles.metaRow}>
          <span className={styles.metaLabel}>Last Run</span>
          <span
            className={styles.metaValue}
            title={task.lastRunAt ? fmtLocal(task.lastRunAt) : undefined}
          >
            {fmtRelative(task.lastRunAt)}
          </span>
        </div>
        <div className={styles.metaRow}>
          <span className={styles.metaLabel}>Next Run</span>
          <span
            className={styles.metaValue}
            title={task.nextRunAt ? fmtLocal(task.nextRunAt) : undefined}
          >
            {task.isEnabled ? fmtRelative(task.nextRunAt) : 'Disabled'}
          </span>
        </div>
        {task.priority != null && task.priority > 0 && (
          <div className={styles.metaRow}>
            <span className={styles.metaLabel}>Priority</span>
            <span className={styles.metaValue}>
              <span className={styles.priorityControls}>
                <span title={task.exclusive ? 'A heavy database job: it conflicts with every other task, so of any two the higher priority runs and the other waits.' : 'Runs alongside other light tasks; waits only for a higher-priority heavy job.'}>
                  #{task.priority}{task.exclusive ? ' · heavy' : ''}
                </span>
                <button className={styles.priorityBtn} onClick={() => onMove('up')} aria-label={`Raise priority of ${task.displayName}`}>▲</button>
                <button className={styles.priorityBtn} onClick={() => onMove('down')} aria-label={`Lower priority of ${task.displayName}`}>▼</button>
              </span>
            </span>
          </div>
        )}
        <div className={styles.metaRow}>
          <span className={styles.metaLabel}>Schedule</span>
          <span className={styles.metaValue} style={{ fontFamily: 'monospace', fontSize: '0.82rem' }}>
            {task.cronExpression}
          </span>
        </div>
      </div>

      {isEditing && task.schedulable && (
        <ScheduleEditor
          taskId={task.taskId}
          initialCron={task.cronExpression}
          isEnabled={task.isEnabled}
          onSave={onSave}
          onCancel={onCancelEdit}
        />
      )}

      {confirmPending && task.runConfirmation && (
        <div className={styles.confirmOverlay}>
          <div className={styles.confirmModal}>
            <h3 className={styles.confirmTitle}>{task.runConfirmation.title}</h3>
            <p className={styles.confirmBody}>{task.runConfirmation.message}</p>
            <div className={styles.confirmActions}>
              <button className={styles.editBtn} onClick={() => setConfirmPending(false)}>
                Cancel
              </button>
              <button
                className={styles.runBtn}
                onClick={() => { setConfirmPending(false); onRunNow() }}
              >
                Run Now
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}

// ── PluginTaskGroup ──────────────────────────────────────────────────────────

interface PluginTaskGroupProps {
  foldKey: string
  pluginName: string
  iconUrl: string | null | undefined
  /** The plugin's files changed without approval, so it was not loaded. */
  blocked?: boolean
  children: React.ReactNode
}

function PluginTaskGroup({ foldKey, pluginName, iconUrl, blocked, children }: PluginTaskGroupProps) {
  const storageKey = `chronicle_fold_${foldKey}`
  const [isOpen, setIsOpen] = useState<boolean>(() => {
    // Default: closed. Persist in localStorage.
    const saved = localStorage.getItem(storageKey)
    return saved === null ? false : saved === 'true'
  })

  function toggle() {
    const next = !isOpen
    setIsOpen(next)
    localStorage.setItem(storageKey, String(next))
  }

  return (
    <div className={styles.pluginGroup}>
      <button className={styles.pluginGroupHeader} onClick={toggle} aria-expanded={isOpen}>
        {iconUrl && <img src={iconUrl} alt="" className={styles.pluginGroupIcon} onError={e => { e.currentTarget.style.display = 'none' }} />}
        <span className={styles.pluginGroupName}>{pluginName}</span>
        {blocked && (
          <span style={{ color: 'var(--error, #f87171)', fontWeight: 600, fontSize: '0.8rem', marginLeft: '0.75rem' }}>
            Blocked due to unapproved file changes
          </span>
        )}
        <span className={`${styles.pluginGroupChevron} ${isOpen ? styles.pluginGroupChevronOpen : ''}`}>›</span>
      </button>
      {isOpen && <div className={styles.pluginGroupBody}>{children}</div>}
    </div>
  )
}

// ── Enrichment card (rendered inside each plugin task group) ─────────────────

function EnrichmentCard({
  stats,
  isRunning,
  onRunNow,
  brandColor,
}: {
  stats: EnrichmentStats
  isRunning: boolean
  onRunNow: () => void
  brandColor?: string
}) {
  const counts: [string, number, string][] = [
    ['Pending',   stats.pending,   'var(--accent)'],
    ['Completed', stats.completed, 'var(--text-muted)'],
    ['Not Found', stats.notFound,  'var(--text-muted)'],
    ['Failed',    stats.failed,    stats.failed > 0 ? 'var(--error, #f87171)' : 'var(--text-muted)'],
    ['Skipped',   stats.skipped,   'var(--text-muted)'],
  ].filter(([, n]) => (n as number) > 0) as [string, number, string][]

  return (
    <div
      className={`${styles.card} ${brandColor ? styles.cardPlugin : styles.cardEnrichment}`}
      style={brandColor ? { '--plugin-brand-color': brandColor } as React.CSSProperties : undefined}
    >
      <div className={styles.cardHeader}>
        <div className={styles.cardTitleGroup}>
          <div className={styles.cardTitleText}>
            <h2 className={styles.taskName}>Fetch Missing Metadata</h2>
            <p className={styles.taskDesc}>
              Fetches metadata from this provider for library items that haven't been enriched yet.
            </p>
          </div>
        </div>
        <div className={styles.cardActions}>
          <button className={styles.runBtn} onClick={onRunNow} disabled={isRunning}>
            {isRunning ? 'Running…' : 'Run Now'}
          </button>
        </div>
      </div>
      {counts.length > 0 && (
        <div className={styles.metaGrid}>
          <div className={styles.metaRow} style={{ display: 'flex', gap: '1.5rem', flexWrap: 'wrap' }}>
            {counts.map(([label, n, color]) => (
              <span key={label} style={{ display: 'flex', flexDirection: 'column' }}>
                <span className={styles.metaLabel}>{label}</span>
                <span className={styles.metaValue} style={{ color, fontWeight: 600 }}>{n.toLocaleString()}</span>
              </span>
            ))}
          </div>
        </div>
      )}
    </div>
  )
}

// ── Main page ────────────────────────────────────────────────────────────────

export default function BackgroundTasksPage() {
  const [tasks, setTasks]     = useState<BackgroundTask[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError]     = useState<string | null>(null)
  const [editingId, setEditingId]   = useState<string | null>(null)
  const [runningIds, setRunningIds]                     = useState<Set<string>>(new Set())
  const [runningEnrichmentIds, setRunningEnrichmentIds] = useState<Set<string>>(new Set())
  const [enrichmentStats, setEnrichmentStats]           = useState<EnrichmentStats[]>([])
  const [tasksExpanded, setTasksExpanded] = useState(true)
  const [scanProgress, setScanProgress] = useState<ImportProgressState | null>(null)

  const load = useCallback(async () => {
    try {
      const data = await getBackgroundTasks()
      setTasks(data)
      // Clean up stale optimistic runningIds entries: once the backend confirms
      // a task is known but not running, the optimistic flag is no longer needed.
      setRunningIds(prev => {
        if (prev.size === 0) return prev
        const backendRunning = new Set(data.filter(t => t.isRunning).map(t => t.taskId))
        const knownIds = new Set(data.map(t => t.taskId))
        const next = new Set(prev)
        for (const id of prev) {
          if (knownIds.has(id) && !backendRunning.has(id)) next.delete(id)
        }
        return next.size === prev.size ? prev : next
      })
      setError(null)
    } catch {
      setError('Could not reach the Chronicle API. Check that the service is running.')
    } finally {
      setLoading(false)
    }
  }, [])

  useEffect(() => { load() }, [load])
  useEffect(() => { getEnrichmentStats().then(setEnrichmentStats).catch(() => {}) }, [])

  // While any plugin is enriching, keep its counts and Running badge current.
  const anyEnrichmentRunning = enrichmentStats.some(s => s.isRunning)
  useEffect(() => {
    if (!anyEnrichmentRunning) return
    const id = setInterval(() => { getEnrichmentStats().then(setEnrichmentStats).catch(() => {}) }, 5000)
    return () => clearInterval(id)
  }, [anyEnrichmentRunning])

  // Poll every 3s while any task is running
  useEffect(() => {
    const anyRunning = tasks.some(t => t.isRunning || runningIds.has(t.taskId))
    if (!anyRunning) return
    const id = setInterval(load, 3000)
    return () => clearInterval(id)
  }, [tasks, runningIds, load])

  async function handleRunNow(taskId: string) {
    setRunningIds(prev => new Set(prev).add(taskId))
    try {
      await runBackgroundTask(taskId)
      // Don't call load() immediately — the task scheduler is async and the task
      // won't show as running yet. The polling interval (every 3s while runningIds
      // is non-empty) picks up the real state. load() will clean up runningIds
      // once the backend confirms the task has started or finished.
    } catch (err) {
      // On failure clear the optimistic state immediately and refresh.
      setRunningIds(prev => { const s = new Set(prev); s.delete(taskId); return s })
      if (err instanceof ApiError) {
        if (err.statusCode === 409) await load()
        else alert(err.message)
      }
    }
  }

  async function handleRunEnrichment(pluginId: string) {
    setRunningEnrichmentIds(prev => new Set(prev).add(pluginId))
    try {
      await runEnrichment(pluginId)
      // Endpoint is fire-and-forget — keep "Running…" visible for 3 s so the
      // user gets clear feedback that the task was triggered.
      setTimeout(() => {
        setRunningEnrichmentIds(prev => { const s = new Set(prev); s.delete(pluginId); return s })
        getEnrichmentStats().then(setEnrichmentStats).catch(() => {})
      }, 3_000)
    } catch (err) {
      setRunningEnrichmentIds(prev => { const s = new Set(prev); s.delete(pluginId); return s })
      if (err instanceof Error) alert(err.message)
    }
  }

  async function handleSave(taskId: string, cron: string, isEnabled: boolean) {
    await updateBackgroundTask(taskId, { cronExpression: cron, isEnabled })
    setEditingId(null)
    await load()
  }

  // Derived state — computed before early returns so hooks below are always called.
  const scanIsRunning = tasks.some(t => t.taskId === 'scheduled_scan' && (t.isRunning || runningIds.has(t.taskId)))
  // Enrichment is running if any per-plugin call is in-flight (optimistic)
  // or the scheduled fetch-missing-metadata task is running.
  const enrichmentRunning =
    runningEnrichmentIds.size > 0 ||
    tasks.some(t => t.taskId.endsWith('fetch-missing-metadata') && (t.isRunning || runningIds.has(t.taskId)))

  // Each plugin's own scheduled fetch-missing-metadata task, keyed by plugin id.
  const pluginFetchTasks = new Map<string, BackgroundTask>()
  for (const t of tasks) {
    if (t.pluginId && t.taskId.endsWith(':fetch-missing-metadata')) pluginFetchTasks.set(t.pluginId, t)
  }

  // Plugin IDs whose enrichment is actively running: the scheduled task's real state
  // (backend flag or optimistic click), or a direct enrichment call for plugins with no such task.
  const runningPluginIds = new Set(runningEnrichmentIds)
  for (const [pluginId, t] of pluginFetchTasks) {
    if (t.isRunning || runningIds.has(t.taskId)) runningPluginIds.add(pluginId)
  }
  // ...or a pass the server itself reports in flight. Passes also start at the end of a scan or a sync, and from
  // the enrichment loop's own retries; none of those go through the scheduled task, so its badge alone said
  // "Success" while a queue of tens of thousands was visibly draining.
  for (const s of enrichmentStats) {
    if (s.isRunning) runningPluginIds.add(s.pluginId)
  }

  // Run Now goes through the task scheduler whenever the plugin has a fetch task, so it behaves
  // exactly like that task's own Run Now (running state until finished, failure surfaced).
  function handleRunPlugin(pluginId: string) {
    const t = pluginFetchTasks.get(pluginId)
    if (t) void handleRunNow(t.taskId)
    else void handleRunEnrichment(pluginId)
  }

  // Poll scan import progress every second while a scan is running.
  // Cleared when the scan stops so counts reset to — rather than showing stale data.
  useEffect(() => {
    if (!scanIsRunning) {
      setScanProgress(null)
      return
    }
    let cancelled = false
    async function poll() {
      try {
        const p = await getImportProgress()
        if (!cancelled) setScanProgress(p)
      } catch { /* ignore transient errors */ }
    }
    poll()
    const id = setInterval(poll, 1000)
    return () => { cancelled = true; clearInterval(id) }
  }, [scanIsRunning])

  if (loading) return <div className={styles.page}><p className={styles.loading}>Loading background tasks…</p></div>
  if (error)   return <div className={styles.page}><p className={styles.errorMsg}>{error}</p></div>

  return (
    <div className={styles.page}>
      <h1 className={styles.title}>Background Tasks</h1>

      {/* ── Enrichment Status — always at the top ────────────────────── */}
      <EnrichmentSection
        enrichmentRunning={enrichmentRunning}
        scanTask={tasks.find(t => t.taskId === 'scheduled_scan')}
        scanIsRunning={scanIsRunning}
        scanProgress={scanProgress}
        onRunScan={() => handleRunNow('scheduled_scan')}
        onRunPlugin={handleRunPlugin}
        runningPluginIds={runningPluginIds}
        pluginFetchTasks={pluginFetchTasks}
      />

      {/* ── Scan progress banner — shown while a scan is running ─────── */}
      <ScanProgressBanner progress={scanProgress} />

      {/* ── Task list — collapsible ──────────────────────────────────── */}
      <div className={styles.tasksFold}>
        <button
          className={styles.tasksFoldHeader}
          onClick={() => setTasksExpanded(v => !v)}
          aria-expanded={tasksExpanded}
        >
          <span className={styles.tasksFoldTitle}>Scheduled Tasks</span>
          <span className={`${styles.tasksFoldChevron} ${tasksExpanded ? styles.tasksFoldChevronOpen : ''}`}>
            ›
          </span>
        </button>

        {tasksExpanded && (
          <div className={styles.tasksFoldBody}>
            {(() => {
              // Build ordered groups: system first, then plugins alphabetically
              const groups = new Map<string | null, typeof tasks>()
              for (const task of tasks) {
                const key = task.pluginId ?? null
                if (!groups.has(key)) groups.set(key, [])
                groups.get(key)!.push(task)
              }

              // Sort: system (null) first, then alphabetically by plugin name
              // By the name shown, not the id: Hardcover's id ("hardcover") has no "chronicle.plugin." prefix and sorted last.
              const nameOf = (id: string, list: typeof tasks) => list[0].pluginName ?? id
              const sortedEntries = Array.from(groups.entries()).sort(([a, ta], [b, tb]) => {
                if (a === null) return -1
                if (b === null) return 1
                return nameOf(a, ta).localeCompare(nameOf(b, tb), undefined, { sensitivity: 'base' })
              })

              return sortedEntries.map(([pluginId, groupTasks]) => {
                const pluginName = pluginId === null ? 'System' : (groupTasks[0].pluginName ?? pluginId)
                const iconUrl = groupTasks[0].pluginIconUrl
                const foldKey = `backgroundTasks.${pluginId ?? 'system'}`

                // Only show the enrichment card when the plugin doesn't already
                // have a manifest-defined "fetch-missing-metadata" task — those
                // plugins (e.g. FanEdit, MusicBrainz) already surface enrichment
                // as a proper scheduled task card above.
                const hasOwnFetchTask = groupTasks.some(t =>
                  t.taskId.endsWith(':fetch-missing-metadata'))
                const enrichStat = pluginId !== null && !hasOwnFetchTask
                  ? enrichmentStats.find(s => s.pluginId === pluginId)
                  : undefined

                return (
                  <PluginTaskGroup
                    key={foldKey}
                    foldKey={foldKey}
                    pluginName={pluginName}
                    iconUrl={iconUrl}
                    blocked={groupTasks.some(t => !!t.pluginIntegrityBlockedAt)}
                  >
                    {groupTasks.map(task => (
                      <TaskCard
                        key={task.taskId}
                        task={task}
                        isRunning={task.isRunning || runningIds.has(task.taskId)}
                        isEditing={editingId === task.taskId}
                        onRunNow={() => handleRunNow(task.taskId)}
                        onEdit={() => setEditingId(editingId === task.taskId ? null : task.taskId)}
                        onSave={handleSave}
                        onCancelEdit={() => setEditingId(null)}
                        onToggle={() => updateBackgroundTask(task.taskId, { isEnabled: !task.isEnabled }).then(load)}
                        onMove={direction => { void moveBackgroundTask(task.taskId, direction).then(load) }}
                      />
                    ))}
                    {enrichStat && (
                      <EnrichmentCard
                        stats={enrichStat}
                        isRunning={runningEnrichmentIds.has(pluginId!)}
                        onRunNow={() => handleRunEnrichment(pluginId!)}
                        brandColor={groupTasks[0]?.brandColorDark ?? undefined}
                      />
                    )}
                  </PluginTaskGroup>
                )
              })
            })()}
          </div>
        )}
      </div>
    </div>
  )
}
