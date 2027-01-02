import { useState } from 'react'
import type { FormEvent } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { getRedactionSettings, saveRedactionSettings } from '../../api/settings'
import { useIsAdmin } from '../../hooks/useAuth'
import { spellOutName } from '../../lib/visibleText'
import { Button } from '../ui/Button'
import { Input } from '../ui/Input'
import { EmptyState, ErrorState, Skeleton } from '../ui/States'
import { useI18n } from '../../i18n'

const REDACTION_KEY = ['redaction-settings']
const LISTED_ID = 'redaction-listed'

/** The names worth offering: what a middleware, an auth library or a form actually calls the
 *  fields nobody wants stored. One click each, and nothing is saved until Save. */
const SUGGESTIONS = [
  'password',
  'authorization',
  'cookie',
  'token',
  'secret',
  'api_key',
  'apikey',
  'credential',
]

/** The form the server compares (DeniedNames.cs): composed, and İ, which lowercases to i and U+0307,
 *  and ı are i. Composed again after that: an accent may now be next to its i. */
const fold = (name: string): string =>
  name.toLowerCase().normalize('NFC').replace(/[iı]\u0307?/g, 'i').normalize('NFC')

/** What the reader changed: a name to have on the list (true) or off it (false). */
type Edits = ReadonlyMap<string, boolean>

function applyEdits(saved: string[], edits: Edits): string[] {
  const added = [...edits.keys()].filter((name) => edits.get(name) && !saved.includes(name))
  return [...saved.filter((name) => edits.get(name) !== false), ...added]
}

/**
 * The deny-list, as a list you can read.
 *
 * Deliberately not a free-text blob: every entry here permanently destroys data on the way in,
 * so each one has to be visible as its own object, added on purpose and removable on sight.
 */
export function RedactionCard() {
  const { t } = useI18n()
  const isAdmin = useIsAdmin()
  const queryClient = useQueryClient()
  const settings = useQuery({ queryKey: REDACTION_KEY, queryFn: getRedactionSettings })
  // only the changes: a copy of the whole list would drop a name another admin added meanwhile,
  // and its values would be stored in clear
  const [edits, setEdits] = useState<Edits>(new Map())
  // a failed save may have been stored all the same: the age of the list on screen at that moment,
  // until a newer one is read
  const [unknownSince, setUnknownSince] = useState<number | null>(null)
  const [entry, setEntry] = useState('')
  const [isRefused, setIsRefused] = useState(false)

  const saved = settings.data?.properties ?? []
  const names = applyEdits(saved, edits)
  const findListed = (name: string) => names.find((listed) => fold(listed) === fold(name))
  const blocking = isRefused ? findListed(entry.trim()) : undefined
  const dirty = edits.size > 0

  const save = useMutation({
    // read again: the list on screen can be old. A change between this read and the write is still
    // overwritten; that gap is accepted, since the API takes only whole lists
    mutationFn: async (sent: Edits) =>
      saveRedactionSettings(applyEdits((await getRedactionSettings()).properties, sent)),
    onSuccess: async (stored, sent) => {
      // a read that started before the save would bring the old list back
      await queryClient.cancelQueries({ queryKey: REDACTION_KEY })
      queryClient.setQueryData(REDACTION_KEY, stored)
      // edited during the save: not saved yet
      setEdits((current) => new Map([...current].filter(([name, listed]) => sent.get(name) !== listed)))
    },
    // the save stays pending until this read is over. Not through the query, whose retries would
    // make that wait several timeouts long
    onError: async () => {
      // a read that started before the failure does not say what was stored
      await queryClient.cancelQueries({ queryKey: REDACTION_KEY })
      setUnknownSince(queryClient.getQueryState(REDACTION_KEY)?.dataUpdatedAt ?? null)
      const fresh = await getRedactionSettings().catch(() => null) // the save's own error is shown
      if (fresh) queryClient.setQueryData(REDACTION_KEY, fresh)
    },
  })

  // not during a save: a list read then can be from before it
  if (unknownSince !== null && settings.dataUpdatedAt !== unknownSince && !save.isPending) {
    setUnknownSince(null)
    setEdits(new Map([...edits].filter(([name, listed]) => saved.includes(name) !== listed)))
  }

  function edit(name: string, listed: boolean) {
    const next = new Map(edits)
    // taking an edit back leaves the name to the server again, unless a save is carrying that edit
    // or may have stored it
    const carried = (save.isPending || unknownSince !== null) && save.variables?.has(name)
    if (saved.includes(name) === listed && !carried) next.delete(name)
    else next.set(name, listed)
    setEdits(next)
  }

  function add(name: string) {
    const next = name.trim().toLowerCase().replaceAll('i\u0307', 'i')
    if (next.length === 0) return
    if (findListed(next) !== undefined) {
      setIsRefused(true)
      return
    }
    edit(next, true)
    setEntry('')
  }

  function submit(event: FormEvent) {
    event.preventDefault()
    add(entry)
  }

  if (settings.isPending) {
    return <Skeleton className="h-20 w-full" />
  }
  const failure = settings.error && (
    <ErrorState message={settings.error.message} onRetry={() => void settings.refetch()} />
  )
  if (!settings.data) return failure

  return (
    <div className="flex flex-col gap-3">
      {failure}
      <p className="max-w-3xl text-sm leading-relaxed text-fg-muted">{t.settings.redactionHint}</p>

      {names.length === 0 ? (
        <EmptyState title={t.settings.redactionNone} description={t.settings.redactionNoneHint} />
      ) : (
        <ul className="flex flex-wrap gap-1.5">
          {names.map((name) => (
            <li key={name}>
              <span className="flex items-center gap-1.5 rounded-full border border-border bg-surface-inset px-2.5 py-1 font-mono text-xs whitespace-pre-wrap text-fg">
                {/* spelled out, not dropped: without it the entry would read as the plain name,
                    which it does not match */}
                {spellOutName(name)}
                {isAdmin && (
                  <button
                    type="button"
                    onClick={() => edit(name, false)}
                    aria-label={t.settings.redactionRemove(spellOutName(name))}
                    className="text-fg-subtle transition-colors hover:text-level-error"
                  >
                    ✕
                  </button>
                )}
              </span>
            </li>
          ))}
        </ul>
      )}

      {isAdmin && (
        <>
          <form onSubmit={submit} className="flex flex-wrap gap-2">
            <Input
              value={entry}
              onChange={(event) => {
                setEntry(event.target.value)
                setIsRefused(false)
              }}
              aria-invalid={blocking !== undefined}
              aria-describedby={blocking === undefined ? undefined : LISTED_ID}
              aria-label={t.settings.redactionAddLabel}
              placeholder={t.settings.redactionPlaceholder}
              className="min-w-32 flex-1 font-mono sm:max-w-56"
            />
            <Button type="submit" variant="secondary">
              {t.common.add}
            </Button>
            <Button
              type="button"
              variant="primary"
              disabled={!dirty || save.isPending}
              onClick={() => save.mutate(edits)}
            >
              {save.isPending ? t.login.saving : t.common.save}
            </Button>
            {blocking !== undefined && (
              <p id={LISTED_ID} role="alert" className="min-w-0 self-center text-xs wrap-anywhere text-level-error">
                {t.settings.redactionListed(spellOutName(blocking))}
              </p>
            )}
          </form>

          <div className="flex flex-wrap items-center gap-1.5">
            <span className="text-xs text-fg-muted">{t.settings.redactionSuggestions}</span>
            {SUGGESTIONS.filter((name) => findListed(name) === undefined).map((name) => (
              <button
                key={name}
                type="button"
                onClick={() => add(name)}
                className="rounded-full border border-dashed border-border px-2 py-0.5 font-mono text-xs text-fg-muted transition-colors hover:border-accent/50 hover:text-fg"
              >
                + {name}
              </button>
            ))}
          </div>
        </>
      )}

      {save.error && <ErrorState message={save.error.message} />}
      {/* what it does not reach, said once, where the list is: an operator who reads this card as
          "secrets cannot be here" would stop looking at the two places it cannot clean */}
      <p className="max-w-3xl text-xs leading-relaxed text-fg-muted">{t.settings.redactionLimits}</p>
    </div>
  )
}
