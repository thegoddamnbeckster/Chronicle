import { describe, it, expect, vi, beforeEach } from 'vitest'
import { fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import BackgroundTasksPage from './BackgroundTasksPage'
import * as tasksApi from '@/api/backgroundTasks'
import * as enrichmentApi from '@/api/enrichment'
import * as scanApi from '@/api/scan'

vi.mock('@/api/backgroundTasks')
vi.mock('@/api/enrichment')
vi.mock('@/api/scan')

const STATS: enrichmentApi.EnrichmentStats = {
  pluginId: 'chronicle.plugin.openlibrary', pluginName: 'Open Library',
  pending: 15, completed: 4420, failed: 0, exhausted: 0, notFound: 3953, skipped: 0,
}

function task(over: Partial<tasksApi.BackgroundTask>): tasksApi.BackgroundTask {
  return {
    taskId: 'chronicle.plugin.openlibrary:fetch-missing-metadata', displayName: 'Fetch Missing Book Metadata', description: '',
    cronExpression: '30 5 * * *', isEnabled: true, isRunning: false, lastRunAt: null, lastRunSucceeded: null, lastErrorMessage: null,
    nextRunAt: null, pluginId: 'chronicle.plugin.openlibrary', pluginName: 'Open Library', pluginIconUrl: null,
    brandColorLight: null, brandColorDark: null, schedulable: true, isRunnable: false, runConfirmation: null, ...over,
  }
}

beforeEach(() => {
  vi.mocked(tasksApi.getBackgroundTasks).mockResolvedValue([])
  vi.mocked(scanApi.getImportProgress).mockResolvedValue(null as never)
})

function renderPage() {
  return render(<MemoryRouter><BackgroundTasksPage /></MemoryRouter>)
}

describe('BackgroundTasksPage -- a plugin blocked for unapproved file changes', () => {
  it('stays in the enrichment table and says why, in place of its counts and buttons', async () => {
    vi.mocked(enrichmentApi.getEnrichmentStats).mockResolvedValue([{ ...STATS, integrityBlockedAt: '2026-10-13T15:17:50Z' }])
    renderPage()

    expect(await screen.findByText('Open Library')).toBeInTheDocument()
    expect(screen.getByText(/Blocked due to unapproved file changes/)).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Plugins page' })).toHaveAttribute('href', '/plugins')
    expect(screen.queryByRole('button', { name: 'Reset All' })).not.toBeInTheDocument()
    expect(screen.queryByText('4,420')).not.toBeInTheDocument()
  })

  it('a loaded plugin shows its counts and buttons as before', async () => {
    vi.mocked(enrichmentApi.getEnrichmentStats).mockResolvedValue([STATS])
    renderPage()

    expect(await screen.findByText('4,420')).toBeInTheDocument()
    expect(screen.queryByText(/Blocked due to unapproved file changes/)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Reset All' })).toBeInTheDocument()
  })

  it('marks the plugin\'s group in the scheduled tasks list', async () => {
    vi.mocked(enrichmentApi.getEnrichmentStats).mockResolvedValue([])
    vi.mocked(tasksApi.getBackgroundTasks).mockResolvedValue([task({ pluginIntegrityBlockedAt: '2026-10-13T15:17:50Z' })])
    renderPage()

    expect(await screen.findByText(/Blocked due to unapproved file changes/)).toBeInTheDocument()
  })

  it('does not mark an unblocked plugin\'s group', async () => {
    vi.mocked(enrichmentApi.getEnrichmentStats).mockResolvedValue([])
    vi.mocked(tasksApi.getBackgroundTasks).mockResolvedValue([task({})])
    renderPage()

    expect(await screen.findByText('Open Library')).toBeInTheDocument()
    expect(screen.queryByText(/Blocked due to unapproved file changes/)).not.toBeInTheDocument()
  })
})

describe('BackgroundTasksPage -- enrichment started outside the scheduled task', () => {
  const FETCH_TASK = { lastRunSucceeded: true, lastRunAt: '2026-10-15T05:30:00Z' }

  it('shows Running when the server reports a pass in flight, even though the task last succeeded', async () => {
    vi.mocked(enrichmentApi.getEnrichmentStats).mockResolvedValue([{ ...STATS, isRunning: true }])
    vi.mocked(tasksApi.getBackgroundTasks).mockResolvedValue([task(FETCH_TASK)])
    renderPage()

    await screen.findByText('4,420')
    expect(screen.getAllByText('Running').length).toBeGreaterThan(0)
    expect(screen.queryByText('Success')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Running…' })).toBeDisabled()
  })

  it('shows the last run result of the task when nothing is running', async () => {
    vi.mocked(enrichmentApi.getEnrichmentStats).mockResolvedValue([{ ...STATS, isRunning: false }])
    vi.mocked(tasksApi.getBackgroundTasks).mockResolvedValue([task(FETCH_TASK)])
    renderPage()

    await screen.findByText('4,420')
    expect(screen.getAllByText('Success').length).toBeGreaterThan(0)
  })

  it('a manual task queued behind a higher-priority job says Waiting, not Running', async () => {
    vi.mocked(enrichmentApi.getEnrichmentStats).mockResolvedValue([])
    vi.mocked(tasksApi.getBackgroundTasks).mockResolvedValue([task({
      taskId: 'chronicle.plugin.steam:import-all', displayName: 'Import Everything from Steam', pluginId: 'chronicle.plugin.steam',
      pluginName: 'Steam', cronExpression: '', isEnabled: false, schedulable: false, isRunnable: true, isRunning: true,
      waitingFor: 'Fetch Missing Music Metadata',
    })])
    renderPage()

    // the plugin's group starts folded
    const group = (await screen.findAllByText('Steam')).map(e => e.closest('button')).filter((b): b is HTMLButtonElement => !!b).pop()!
    fireEvent.click(group)
    expect(await screen.findByRole('button', { name: 'Waiting…' })).toBeDisabled()
    expect(screen.queryByRole('button', { name: 'Running…' })).not.toBeInTheDocument()
    expect(screen.getByText(/Paused until Fetch Missing Music Metadata is done/)).toBeInTheDocument()
  })
})

describe('BackgroundTasksPage -- tasks paused by a higher-priority job', () => {
  const paused = () => [
    task({ isRunning: true, waitingFor: 'Scheduled File Scan' }),
    task({
      taskId: 'chronicle.plugin.simkl:delta-sync', displayName: 'Delta Sync', pluginId: 'chronicle.plugin.simkl', pluginName: 'Simkl',
      isRunning: true, waitingFor: 'Scheduled File Scan',
    }),
  ]

  it('says at the top of the page what is running and which tasks wait for it, with nothing unfolded', async () => {
    vi.mocked(enrichmentApi.getEnrichmentStats).mockResolvedValue([])
    vi.mocked(tasksApi.getBackgroundTasks).mockResolvedValue(paused())
    renderPage()

    const notice = await screen.findByRole('status')
    expect(notice).toHaveTextContent('Scheduled File Scan is running')
    expect(notice).toHaveTextContent('2 tasks are paused until it finishes')
    expect(notice).toHaveTextContent('Open Library: Fetch Missing Book Metadata')
    expect(notice).toHaveTextContent('Simkl: Delta Sync')
  })

  it('names what a plugin waits for in the table, and marks its folded group', async () => {
    vi.mocked(enrichmentApi.getEnrichmentStats).mockResolvedValue([STATS])
    vi.mocked(tasksApi.getBackgroundTasks).mockResolvedValue(paused().slice(0, 1))
    renderPage()

    const message = await screen.findByText(/Paused until Scheduled File Scan finishes/)
    // on its own line under the row's values, not squeezed in beside the buttons
    const own = message.closest('tr')!
    expect(own.querySelector('button')).toBeNull()
    expect(own.previousElementSibling).toHaveTextContent('4,420')
    expect(screen.getByRole('button', { name: /Open Library\s*Paused/ })).toBeInTheDocument()
  })

  it('says nothing when no task is waiting', async () => {
    vi.mocked(enrichmentApi.getEnrichmentStats).mockResolvedValue([])
    vi.mocked(tasksApi.getBackgroundTasks).mockResolvedValue([task({ isRunning: true })])
    renderPage()

    await screen.findByText('Open Library')
    expect(screen.queryByRole('status')).not.toBeInTheDocument()
  })
})
