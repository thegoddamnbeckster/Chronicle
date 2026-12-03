import { createContext, useCallback, useContext, useEffect, useRef, useState } from 'react'
import { getAuthFailures, listPlugins, type PluginAuthFailure } from '@/api/plugins'
import { subscribeToAuthFailures } from '@/api/client'

interface AuthFailureContextValue {
  failures: PluginAuthFailure[]
  addFailure: (f: PluginAuthFailure) => void
  dismiss: (pluginId: string) => void
}

const AuthFailureContext = createContext<AuthFailureContextValue>({
  failures: [],
  addFailure: () => {},
  dismiss: () => {},
})

export function useAuthFailures() {
  return useContext(AuthFailureContext)
}

/** Where dismissals are kept, so a dismissed alert does not come back on every page load or in the next visit. */
export const DISMISSED_KEY = 'chronicle_dismissed_auth_failures'

function readDismissed(): Set<string> {
  try {
    const parsed: unknown = JSON.parse(localStorage.getItem(DISMISSED_KEY) ?? '[]')
    return new Set(Array.isArray(parsed) ? parsed.filter((x): x is string => typeof x === 'string') : [])
  } catch {
    return new Set()
  }
}

function writeDismissed(ids: Set<string>) {
  try {
    localStorage.setItem(DISMISSED_KEY, JSON.stringify([...ids]))
  } catch {
    // storage unavailable: the dismissal then lasts for this page only
  }
}

/** Polls /plugins/auth-failures on mount and every 60 s */
export function AuthFailureProvider({ children }: { children: React.ReactNode }) {
  const [failures, setFailures] = useState<PluginAuthFailure[]>([])
  // Plugins whose alert the user dismissed. Kept until the server stops reporting that plugin's failure.
  const dismissed = useRef<Set<string>>(readDismissed())

  const mergeFailures = useCallback((incoming: PluginAuthFailure[]) => {
    setFailures(prev => {
      const next = [...prev]
      for (const f of incoming) {
        if (dismissed.current.has(f.pluginId)) continue
        if (!next.some(x => x.pluginId === f.pluginId)) {
          next.push(f)
        }
      }
      return next
    })
  }, [])

  const addFailure = useCallback((f: PluginAuthFailure) => {
    if (dismissed.current.has(f.pluginId)) return
    setFailures(prev =>
      prev.some(x => x.pluginId === f.pluginId) ? prev : [...prev, f],
    )
  }, [])

  const dismiss = useCallback((pluginId: string) => {
    dismissed.current.add(pluginId)
    writeDismissed(dismissed.current)
    setFailures(prev => prev.filter(f => f.pluginId !== pluginId))
  }, [])

  // Subscribe to real-time auth failures emitted by the API interceptor
  useEffect(() => {
    // We need to resolve plugin names; fetch them lazily once
    let pluginCache: Awaited<ReturnType<typeof listPlugins>> | null = null
    const fetchPlugins = async () => {
      if (!pluginCache) {
        try { pluginCache = await listPlugins() } catch { pluginCache = [] }
      }
      return pluginCache
    }

    const unsub = subscribeToAuthFailures(async (pluginId, message) => {
      if (dismissed.current.has(pluginId)) return
      const plugins = await fetchPlugins()
      const match = plugins.find(p => p.pluginId === pluginId)
      addFailure({
        pluginId,
        pluginName: match?.name ?? pluginId,
        dbId: match?.id ?? null,
        message,
      })
    })
    return unsub
  }, [addFailure])

  // Initial fetch + polling every 60 s
  useEffect(() => {
    const token = localStorage.getItem('chronicle_token')
    if (!token) return

    const poll = async () => {
      try {
        const data = await getAuthFailures()
        // A failure that has cleared forgets its dismissal, so the next one is announced again.
        const failing = new Set(data.map(f => f.pluginId))
        const cleared = [...dismissed.current].filter(id => !failing.has(id))
        if (cleared.length > 0) {
          cleared.forEach(id => dismissed.current.delete(id))
          writeDismissed(dismissed.current)
        }
        setFailures(prev => prev.filter(f => failing.has(f.pluginId)))
        mergeFailures(data)
      } catch {
        // silently ignore — auth check is best-effort
      }
    }

    poll()
    const id = window.setInterval(poll, 60_000)
    return () => window.clearInterval(id)
  }, [mergeFailures])

  return (
    <AuthFailureContext.Provider value={{ failures, addFailure, dismiss }}>
      {children}
    </AuthFailureContext.Provider>
  )
}
