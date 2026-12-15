import { useEffect, useRef } from 'react'
import { useAuth } from '@/hooks/useAuth'
import { getMyPreferences, updateMyPreferences } from '@/api/users'
import { getDisplayFormats, setDisplayFormats } from '@/utils/displayFormats'

/**
 * Applies the account's saved date and time layouts once per sign-in, so the choice follows the person to every
 * device (the browser only caches it for the first paint). The Preferences page saves changes itself.
 */
export function FormatAccountSync() {
  const { user } = useAuth()
  const pulledFor = useRef<number | null>(null)

  useEffect(() => {
    if (!user) { pulledFor.current = null; return }
    if (pulledFor.current === user.id) return
    pulledFor.current = user.id
    void getMyPreferences()
      .then(p => {
        setDisplayFormats({ date: p.dateFormat, time: p.timeFormat })
        // A layout the account never received (a save that did not reach the server) is sent now, rather than
        // being lost to the account's empty value.
        const mine = getDisplayFormats()
        const unsent: { dateFormat?: string; timeFormat?: string } = {}
        if (!p.dateFormat && mine.date !== 'auto') unsent.dateFormat = mine.date
        if (!p.timeFormat && mine.time !== 'auto') unsent.timeFormat = mine.time
        if (unsent.dateFormat || unsent.timeFormat) void updateMyPreferences(unsent).catch(() => { /* next sign-in retries */ })
      })
      .catch(() => { /* keep what the browser has cached */ })
  }, [user])

  return null
}
