import { useEffect, useRef } from 'react'
import { useAuth } from '@/hooks/useAuth'
import { getMyPreferences } from '@/api/users'
import { setDisplayFormats } from '@/utils/displayFormats'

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
      .then(p => setDisplayFormats({ date: p.dateFormat, time: p.timeFormat }))
      .catch(() => { /* keep what the browser has cached */ })
  }, [user])

  return null
}
