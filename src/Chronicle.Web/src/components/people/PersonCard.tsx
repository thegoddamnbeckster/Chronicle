import { useEffect, useState } from 'react'
import { Link } from 'react-router-dom'
import { PosterImage } from '@/components/PosterImage'
import { thumbnailUrl } from '@/utils/thumbnailUrl'
import { measureGround, type LogoGround } from '@/utils/logoGround'
import type { TitlePerson } from '@/types'
import styles from './PersonCard.module.css'

function formatYear(iso: string | null): string | null {
  if (!iso) return null
  // getUTCFullYear, not getFullYear -- a birth/death date is stored as midnight UTC with no
  // meaningful time-of-day, so a viewer west of UTC (e.g. "1970-01-01T00:00:00Z") would
  // otherwise see the year rolled back to 1969 (same class of bug as PersonDetailPage's
  // formatDate, fixed alongside this).
  const year = new Date(iso).getUTCFullYear()
  return Number.isNaN(year) ? null : String(year)
}

function formatDateRange(birth: string | null, death: string | null): string | null {
  const b = formatYear(birth)
  const d = formatYear(death)
  if (b && d) return `${b} – ${d}`
  if (b) return b
  if (d) return `d. ${d}`
  return null
}

/** One entry on the catalog-wide People grid (PeopleLibraryPage) -- see
 * docs/plans/2026-08-28-people-section-design.md Section 5.
 *
 * navState, when given, is carried as router location state so PersonDetailPage can build
 * the same "↑ People" / Prev / Next navigation MediaDetailPage already has for library items
 * -- per-user request (2026-08-30): "movie details have an up library button... I need that
 * same kind of thing for people. also next and previous buttons." Mirrors LibraryPage's own
 * per-section listIds/listLabel state passed to its media cards. */
export function PersonCard({
  person, navState, fullName = false,
}: {
  person: TitlePerson
  navState?: { listIds: number[]; listLabel?: string }
  /** True on MediaDetailPage's own cast/crew section, which isn't virtualized and so has no
   * fixed row height to protect -- shows the full name unclamped (per-user request: names like
   * "Jason Mantzoukas" or "Dee Bradley Baker" were getting cut off at 2 lines), the position
   * (an actor's character, else their role) and no birth/death years. False (the default) keeps the catalog-wide
   * People grid's existing 2-line clamp, since PeopleLibraryPage's virtualized row height
   * depends on it (see that page's own CARD_INFO_HEIGHT doc). */
  fullName?: boolean
}) {
  const dates = formatDateRange(person.birthDate, person.deathDate)
  // A portrait photo fills the tile. A picture that is wide or square (a company's logo) would be cropped to a slice of itself, so it is shown whole on a
  // light ground instead. Judged from the image once it has loaded; a person's photo is never that shape.
  const [roomy, setRoomy] = useState(false)
  // ...and a logo is read against a ground that suits it: the picture's own brightness is measured and a light or a dark ground chosen, so a black logo
  // is not lost on a dark tile or a white one on a light tile. Until it is measured (or if it cannot be) the light ground stays.
  const [ground, setGround] = useState<LogoGround | null>(null)
  const photo = thumbnailUrl(person.posterUrl)
  useEffect(() => {
    if (!roomy || !photo) return
    let current = true
    void measureGround(photo).then(g => { if (current) setGround(g) })
    return () => { current = false }
  }, [roomy, photo])
  const isActor = person.roles.some(r => r.toLowerCase() === 'actor')
  // On a title's own cast tile the position IS the point: an actor's is the character they play
  // (saying "Actor ... as" first is redundant), anyone else's is their role (Director, Composer).
  const position = fullName && isActor && person.characterName
    ? person.characterName
    : person.roles.join(', ')

  const tile = (
    <>
      <div
        className={`${styles.poster} ${roomy ? styles.posterContain : ''} ${roomy && ground === 'dark' ? styles.posterContainDark : ''}`}
        onLoadCapture={e => {
          const img = e.target as HTMLImageElement
          if (img.naturalWidth > 0 && img.naturalHeight > 0 && img.naturalWidth / img.naturalHeight >= 0.9) setRoomy(true)
        }}
      >
        <PosterImage posterUrl={photo} name={person.name} lazy />
        {person.deathDate && (
          <div className={styles.deceasedBar} title={`Died ${formatYear(person.deathDate)}`} />
        )}
      </div>
      <div className={styles.info}>
        <div className={fullName ? styles.nameFull : styles.name}>{person.name}</div>
        {position && <div className={fullName ? styles.positionsFull : styles.positions}>{position}</div>}
        {/* Birth/death years belong to the person, not to a title's cast tile -- shown on the
            catalog-wide People grid only. */}
        {!fullName && dates && <div className={styles.dates}>{dates}</div>}
      </div>
    </>
  )
  // No person yet (the credit is waiting to be told apart from a namesake): the same tile, with nothing to open.
  return person.id === null
    ? <div className={styles.personCard}>{tile}</div>
    : <Link to={`/people/${person.id}`} state={navState} className={styles.personCard}>{tile}</Link>
}
