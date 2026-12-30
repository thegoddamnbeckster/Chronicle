import { createContext, useEffect, useRef, useState, type RefObject, Suspense } from 'react'
import { Outlet, NavLink, useLocation } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import { useAuth } from '@/hooks/useAuth'
import { getScanStatus } from '@/api/scan'
import { getDiagnostics } from '@/api/diagnostics'
import { useScrollRestoration } from '@/hooks/useScrollRestoration'
import NavGroup from './NavGroup'
import ActivityPanel from './ActivityPanel'
import AppFooter from './AppFooter'
import GlobalSearch from './GlobalSearch'
import NowPlayingBanner from './NowPlayingBanner'
import NotificationBell from './NotificationBell'
import { useLiveUpdates } from '@/hooks/useLiveUpdates'
import { useDisplayFormats } from '@/utils/displayFormats'
import styles from './Layout.module.css'

/** The app shell's own scrollable content region (the <main> below) -- exposed so a page
 * that needs to virtualize a long list (e.g. PeopleLibraryPage) can scroll/measure against
 * the REAL scroll container instead of creating its own nested one, which would silently
 * break useScrollRestoration's existing scroll-position memory for this element. */
export const MainScrollContext = createContext<RefObject<HTMLElement | null>>({ current: null })

export default function Layout() {
  // Pages draw dates through utils/displayFormats at render time. A change of layout (the account's saved choice
  // arriving after first paint, or a pick on Preferences) must redraw the page that is already open.
  const formats = useDisplayFormats()
  const { user, logout } = useAuth()
  const [version, setVersion] = useState<string | undefined>()
  const [mobileNavOpen, setMobileNavOpen] = useState(false)
  const mainRef = useRef<HTMLElement>(null)
  const location = useLocation()
  useScrollRestoration(mainRef)
  // Keeps open pages current and the bell's count fresh; only polls while the tab is visible.
  useLiveUpdates(!!user)

  useEffect(() => {
    getDiagnostics()
      .then(d => setVersion(`${d.version} · ${d.commitHash} · ${d.branch}`))
      .catch(() => {})
  }, [])

  // Auto-hide the mobile nav drawer whenever the route changes
  useEffect(() => {
    setMobileNavOpen(false)
  }, [location.pathname])

  const { data: scanStatus } = useQuery({
    queryKey: ['scan-status'],
    queryFn: getScanStatus,
    staleTime: 60_000,
  })

  // RequireAuth guarantees user is non-null before Layout mounts
  if (!user) return null

  const settingsLink = (to: string, label: string) => (
    <NavLink to={to} className={({ isActive }) => isActive ? styles.activeLink : styles.link}>
      {label}
    </NavLink>
  )

  return (
    <div className={styles.shell}>
      <header className={styles.header}>
        <button
          type="button"
          className={styles.menuToggle}
          onClick={() => setMobileNavOpen(open => !open)}
          aria-label="Toggle navigation menu"
          aria-expanded={mobileNavOpen}
        >
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round">
            <line x1="3" y1="6" x2="21" y2="6" />
            <line x1="3" y1="12" x2="21" y2="12" />
            <line x1="3" y1="18" x2="21" y2="18" />
          </svg>
        </button>
        <span className={styles.logo}>Chronicle</span>
        <GlobalSearch />
        <div className={styles.headerRight}>
          <NotificationBell />
          <span className={styles.username}>{user.username}</span>
          <button className={styles.logoutBtn} onClick={logout}>Logout</button>
        </div>
      </header>

      <div
        className={`${styles.overlay} ${mobileNavOpen ? styles.overlayVisible : ''}`}
        onClick={() => setMobileNavOpen(false)}
        aria-hidden="true"
      />

      <nav className={`${styles.sidebar} ${mobileNavOpen ? styles.sidebarOpen : ''}`}>
        {/* Standalone */}
        <NavLink to="/" end className={({ isActive }) => isActive ? styles.activeLink : styles.link}>
          Dashboard
        </NavLink>

        {/* Media group — default open */}
        <NavGroup label="Media" storageKey="nav_group_media" defaultOpen={true}>
          <NavLink to="/history" className={({ isActive }) => isActive ? styles.activeLink : styles.link}>
            History
          </NavLink>
          <NavGroup label="Library" storageKey="nav_group_library" defaultOpen={true}>
            <NavLink to="/library" className={({ isActive }) => isActive ? styles.activeLink : styles.link}>
              Library
            </NavLink>
            <NavLink to="/people" className={({ isActive }) => isActive ? styles.activeLink : styles.link}>
              People
            </NavLink>
            <NavGroup label="Add" storageKey="nav_group_add" defaultOpen={false}>
              {/* Media and Person both route to AddMediaPage's own type-selector (it already
                  lists every media_types row, "people" included) -- the query string just
                  pins which one is preselected. isActive is checked against location.search
                  too, since NavLink's default match ignores it and both links share the same
                  pathname. */}
              <NavLink
                to="/media/add"
                className={() => (location.pathname === '/media/add' && !location.search) ? styles.activeLink : styles.link}
              >
                Media
              </NavLink>
              <NavLink
                to="/media/add?type=people"
                className={() => (location.pathname === '/media/add' && location.search === '?type=people') ? styles.activeLink : styles.link}
              >
                Person
              </NavLink>
              <NavLink to="/media/add-collection" className={({ isActive }) => isActive ? styles.activeLink : styles.link}>
                Collection
              </NavLink>
            </NavGroup>
            {user.isAdmin && scanStatus?.available && (
              <NavLink to="/scan" className={({ isActive }) => isActive ? styles.activeLink : styles.link}>
                File Scan
              </NavLink>
            )}
            <NavLink to="/import" className={({ isActive }) => isActive ? styles.activeLink : styles.link}>
              Import
            </NavLink>
            <NavLink to="/lists" className={({ isActive }) => isActive ? styles.activeLink : styles.link}>
              Lists
            </NavLink>
          </NavGroup>
        </NavGroup>

        {/* Settings: what is used often sits at the top; the rest is grouped by purpose and folded away.
            Every list below is alphabetical. A fold opens by itself when the page you are on is inside it. */}
        <NavGroup label="Settings" storageKey="nav_group_settings_v2" defaultOpen={true}>
          {settingsLink('/settings/background-tasks', 'Background Tasks')}
          {settingsLink('/settings/duplicates', 'Duplicates')}
          {settingsLink('/settings/library', 'Library')}
          {settingsLink('/plugins', 'Plugins')}

          <NavGroup label="Account" storageKey="nav_group_settings_account" defaultOpen={false}
                    containsPaths={['/settings/api-keys', '/settings/users', '/settings/profile', '/preferences']}>
            {settingsLink('/settings/api-keys', 'API Keys')}
            {user.isAdmin && settingsLink('/settings/users', 'Manage Users')}
            {settingsLink('/settings/profile', 'My Profile')}
            {settingsLink('/preferences', 'Preferences')}
          </NavGroup>

          <NavGroup label="Metadata" storageKey="nav_group_settings_metadata" defaultOpen={false}
                    containsPaths={['/settings/field-aliases', '/settings/media-types', '/settings/metadata-assignment']}>
            {settingsLink('/settings/field-aliases', 'Field Aliases')}
            {user.isAdmin && settingsLink('/settings/media-types', 'Media Types')}
            {settingsLink('/settings/metadata-assignment', 'Metadata Assignment')}
          </NavGroup>

          <NavGroup label="System" storageKey="nav_group_settings_system" defaultOpen={false}
                    containsPaths={['/settings/database', '/settings/email', '/settings/network-access', '/settings/service', '/settings/tuning', '/settings/watchdog']}>
            {user.isAdmin && settingsLink('/settings/database', 'Database')}
            {user.isAdmin && settingsLink('/settings/email', 'Email')}
            {user.isAdmin && settingsLink('/settings/network-access', 'Network Access')}
            {settingsLink('/settings/service', 'Service')}
            {user.isAdmin && settingsLink('/settings/tuning', 'Tuning')}
            {user.isAdmin && settingsLink('/settings/watchdog', 'Watchdog')}
          </NavGroup>
        </NavGroup>

        {/* Standalone at bottom */}
        <NavLink to="/reports" className={({ isActive }) => isActive ? styles.activeLink : styles.link}>
          Reports
        </NavLink>

        <ActivityPanel />
      </nav>

      <MainScrollContext.Provider value={mainRef}>
        <main ref={mainRef} className={styles.content}>
          <NowPlayingBanner />
          <Suspense fallback={null}>
            <Outlet key={`${formats.date}|${formats.time}`} />
          </Suspense>
        </main>
      </MainScrollContext.Provider>

      <div className={styles.footer}>
        <AppFooter
          showDiagnostics={user?.showDiagnostics ?? false}
          version={version}
        />
      </div>
    </div>
  )
}
