import { defineConfig, createLogger, type Plugin } from 'vite'
import react from '@vitejs/plugin-react'
import path from 'path'
import { readFileSync, existsSync } from 'fs'

// Load ports from the single source of truth at the project root.
// Walk up from this file's directory until ports.json is found.
function loadPorts(): { api: number; web: number } {
  // Chronicle's own documented defaults (see CLAUDE.md and PortManager.cs's matching fallback)
  // -- these used to say 8080/3000, matching nothing else in the app or its docs.
  const defaults = { api: 7979, web: 8888 }
  let dir = path.resolve(__dirname)
  for (let i = 0; i < 6; i++) {
    const candidate = path.join(dir, 'ports.json')
    if (existsSync(candidate)) {
      try {
        return { ...defaults, ...JSON.parse(readFileSync(candidate, 'utf-8')) }
      } catch {
        break
      }
    }
    const parent = path.dirname(dir)
    if (parent === dir) break
    dir = parent
  }
  return defaults
}

const ports = loadPorts()
const webPort = process.env.PORT ? parseInt(process.env.PORT, 10) : ports.web

// Suppress ECONNREFUSED proxy noise when the API is stopped or starting up.
// On dual-stack localhost, Node throws AggregateError whose .code lives on
// errors[0] — not on the top-level object — so we recurse to find it.
const isConnRefused = (e: unknown): boolean => {
  if (!e || typeof e !== 'object') return false
  if ((e as NodeJS.ErrnoException).code === 'ECONNREFUSED') return true
  const agg = e as AggregateError
  return Array.isArray(agg.errors) && agg.errors.some(isConnRefused)
}
const logger = createLogger()
const originalError = logger.error.bind(logger)
logger.error = (msg, options) => {
  if (isConnRefused(options?.error)) return
  originalError(msg, options)
}

// The API applies the network access rules to everything it serves. This asks it about each device that requests the web
// app itself, so a refused device does not get the pages either. An API that is down refuses nobody.
const networkAccess = (): Plugin => {
  const answers = new Map<string, { refused: boolean; at: number }>()
  return {
    name: 'chronicle-network-access',
    configureServer(server) {
      server.middlewares.use(async (req, res, next) => {
        if (req.url?.startsWith('/api')) return next() // proxied, and checked by the API itself
        const chain = [req.headers['x-forwarded-for'], req.socket.remoteAddress].filter(Boolean).join(', ')
        let answer = answers.get(chain)
        if (!answer || Date.now() - answer.at > 30_000) {
          const refused = await fetch(`http://127.0.0.1:${ports.api}/api/health`, { headers: { 'x-forwarded-for': chain } })
            .then(r => r.status === 403, () => false)
          if (answers.size > 1000) answers.clear()
          answer = { refused, at: Date.now() }
          answers.set(chain, answer)
        }
        if (!answer.refused) return next()
        res.statusCode = 403
        res.end("This device's address is not allowed to connect to Chronicle.")
      })
    },
  }
}

export default defineConfig({
  customLogger: logger,
  plugins: [networkAccess(), react()],
  resolve: {
    alias: {
      '@': path.resolve(__dirname, './src'),
    },
  },
  build: {
    rollupOptions: {
      output: {
        // Splits third-party libraries into their own chunks so the app's own code isn't
        // bundled into one >500kB file with everything else -- these change far less often
        // than app code, so browsers cache them across deploys instead of re-downloading on
        // every release. Grouped by how independently each is actually used, not just by
        // package.json section: recharts is only pulled in by a handful of dashboard/report
        // pages, so keeping it out of the main chunk means most navigations never fetch it.
        manualChunks: {
          'vendor-react': ['react', 'react-dom', 'react-router-dom'],
          'vendor-charts': ['recharts'],
          'vendor-query': ['@tanstack/react-query', '@tanstack/react-virtual'],
          'vendor-dnd': ['@dnd-kit/core', '@dnd-kit/sortable', '@dnd-kit/utilities'],
        },
      },
    },
  },
  server: {
    port: webPort,
    host: true,
    strictPort: false,
    // Any device on the network may reach the dev server by any name, so Vite's Host header check is off.
    allowedHosts: true,
    proxy: {
      // Scan endpoints are long-running: enumerating a large movie folder
      // (500+ subdirectories) can easily exceed 2 minutes.  This rule must
      // come BEFORE the catch-all /api rule so Vite matches it first.
      '/api/v1/scan': {
        target: `http://localhost:${ports.api}`,
        changeOrigin: true,
        // Sends X-Forwarded-For/-Proto/-Host so the backend's own
        // ForwardedHeadersMiddleware sees this dev proxy the same way it'd see a
        // real reverse proxy -- without it, Request.Host on the backend reflects
        // its own bind address (the API's port) rather than what the browser/Kodi
        // actually connected to (the Vite port), which broke Chronicle_Scrobbler's
        // QR/verification URL.
        xfwd: true,
        timeout: 600_000,      // 10 minutes
        proxyTimeout: 600_000,
      },
      '/api': {
        target: `http://localhost:${ports.api}`,
        changeOrigin: true,
        xfwd: true,
        // Long-running requests (bulk import, metadata refresh) can take >30 s
        // on large libraries.
        timeout: 120_000,
        proxyTimeout: 120_000,
      },
    },
  },
})
