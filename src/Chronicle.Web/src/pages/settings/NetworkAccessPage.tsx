import { useEffect, useState, type FormEvent } from 'react'
import { getNetworkAccess, saveNetworkAccess, type NetworkAccess } from '@/api/networkAccess'
import styles from './UsersPage.module.css'
import own from './NetworkAccessPage.module.css'

/** Every kind of entry either list accepts. */
const ENTRY_TYPES: [string, string, string][] = [
  ['local', 'local', 'Every device on the same network as Chronicle. This is the default.'],
  ['private', 'private', 'Every private (home or office) address, including other subnets and VPNs.'],
  ['any', 'any   or   *', 'Every address, including the internet.'],
  ['One device', '192.168.1.25   or   2001:db8::25', 'A single IPv4 or IPv6 address.'],
  ['CIDR range', '192.168.1.0/24   or   2001:db8:1::/64', 'A network written with its prefix length.'],
  ['First to last', '192.168.1.10-192.168.1.50', 'Both ends included. IPv6 works the same way.'],
  ['Short range', '192.168.1.10-50', 'IPv4 only: the last number runs from 10 to 50.'],
  ['Wildcard', '192.168.1.*   or   192.168.*.*', 'IPv4 only: * stands for any number.'],
  ['Device name', 'dads-phone.lan', 'A name your network can look up. Re-checked while Chronicle runs.'],
]

const lines = (text: string) => text.split(/[\n,;]+/).map(s => s.trim()).filter(Boolean)

function message(err: unknown, fallback: string): string {
  return err instanceof Error && err.message ? err.message : fallback
}

export default function NetworkAccessPage() {
  const [loaded, setLoaded] = useState<NetworkAccess | null>(null)
  const [allowed, setAllowed] = useState('')
  const [blocked, setBlocked] = useState('')
  const [proxies, setProxies] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')

  function apply(s: NetworkAccess) {
    setLoaded(s)
    setAllowed(s.allowed.join('\n'))
    setBlocked(s.blocked.join('\n'))
    setProxies(s.proxies.join('\n'))
  }

  useEffect(() => {
    getNetworkAccess().then(apply).catch(err => setError(message(err, 'Could not load the access rules.')))
  }, [])

  async function handleSave(e: FormEvent) {
    e.preventDefault()
    setBusy(true); setError(''); setNotice('')
    try {
      apply(await saveNetworkAccess({ allowed: lines(allowed), blocked: lines(blocked), proxies: lines(proxies) }))
      setNotice('Saved. The new rules are in force now.')
    } catch (err) {
      setError(message(err, 'Could not save.'))
    } finally {
      setBusy(false)
    }
  }

  if (!loaded) {
    return <div className={styles.page}>{error ? <p className={styles.error}>{error}</p> : <p className={styles.loading}>Loading…</p>}</div>
  }

  const box = (id: string, label: string, help: string, value: string, set: (v: string) => void) => (
    <div className={own.field}>
      <label className={styles.label} htmlFor={id}>{label}</label>
      <span className={styles.hint}>{help}</span>
      <textarea id={id} className={own.entries} rows={5} spellCheck={false} value={value} onChange={e => set(e.target.value)} />
    </div>
  )

  return (
    <div className={styles.page}>
      <h1 className={styles.title}>Network Access</h1>
      {loaded.disabled && (
        <p className={styles.error}>These rules are switched off by the Security:NetworkAccessDisabled setting.</p>
      )}

      <div className={styles.card}>
        <h2 className={styles.cardTitle}>Who can connect</h2>
        <p className={styles.hint}>
          Your address: <strong>{loaded.yourAddress ?? 'unknown'}</strong>. Chronicle&apos;s own networks (what <code>local</code>{' '}
          means): {loaded.localNetworks.join(', ') || 'none found'}.
        </p>
        <form onSubmit={handleSave}>
          {box('na-allowed', 'Allowed', 'One entry per line. Only these can connect.', allowed, setAllowed)}
          {box('na-blocked', 'Blocked', 'One entry per line. A block beats an allow.', blocked, setBlocked)}
          {box('na-proxies', 'Trusted proxies',
            'Only if a reverse proxy (nginx, Caddy, Nginx Proxy Manager) sits in front of Chronicle: enter its address, so each visitor is judged by their own address and not the proxy’s.',
            proxies, setProxies)}
          {error && <p className={styles.error}>{error}</p>}
          {notice && <p className={styles.success}>{notice}</p>}
          <button type="submit" className={styles.createBtn} disabled={busy}>{busy ? 'Saving…' : 'Save'}</button>
        </form>
      </div>

      <div className={styles.card}>
        <h2 className={styles.cardTitle}>How to write entries</h2>
        <p className={styles.hint}>Every type works in both Allowed and Blocked (and in Trusted proxies).</p>
        <table className={own.types}>
          <thead><tr><th>Type</th><th>Write it like this</th><th>What it matches</th></tr></thead>
          <tbody>
            {ENTRY_TYPES.map(([type, example, meaning]) => (
              <tr key={type}><td>{type}</td><td><code>{example}</code></td><td>{meaning}</td></tr>
            ))}
          </tbody>
        </table>
        <ul className={own.notes}>
          <li>The computer running Chronicle can always connect, so you cannot be shut out from it.</li>
          <li>Anything not allowed is refused. Rules that would block your own address are not saved.</li>
          <li>To allow your network and one outside address: put <code>local</code> and that address under Allowed.</li>
          <li>To allow everyone except some: put <code>any</code> under Allowed and the others under Blocked.</li>
          <li>To allow only certain devices: remove <code>local</code> and list them. Give them fixed addresses in your router, because phones can change theirs.</li>
          <li>
            Locked out? Sign in on the Chronicle computer, or set the environment variable{' '}
            <code>Security__NetworkAccessDisabled=true</code> and restart Chronicle.
          </li>
        </ul>
      </div>
    </div>
  )
}
