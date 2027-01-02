import { useCallback, useRef, useState } from 'react'
import { chipLabel, compileChips, parseChips, type Chip } from '../lib/filterChips'
import { displayValue } from '../lib/serviceMap'
import { MAX_LINE } from '../lib/visibleText'
import { useDismiss } from '../hooks/useDismiss'
import { useI18n } from '../i18n'
import { FilterEditor } from './FilterEditor'
import { SearchBar } from './SearchBar'
import { Button } from './ui/Button'

interface FilterBarProps {
  initialText?: string
  onCommit: (filter: string) => void
}

export function FilterBar({ initialText = '', onCommit }: FilterBarProps) {
  const { t } = useI18n()
  // a value picked from the suggestions is an event's own text, of any length; the chip keeps it exact
  const shownLabel = (chip: Chip) => displayValue(chipLabel(chip, t.filters.ops), MAX_LINE)
  const parsed = parseChips(initialText)
  const [chips, setChips] = useState<Chip[]>(parsed ?? [])
  // typed text is checked by the server first, and chips can change while it is
  const latestChips = useRef(chips)
  // non-null => raw mode (a filter too complex for chips); null => chip mode
  const [raw, setRaw] = useState<string | null>(parsed ? null : initialText)
  // null => closed; { index:null } => adding; { index:n } => editing chip n
  const [editing, setEditing] = useState<{ index: number | null } | null>(null)
  // the editor opens next to the button but can be opened from a chip, so the whole bar is the
  // "inside": clicking another chip should move the editor, not close it and reopen it
  const barRef = useRef<HTMLDivElement>(null)
  const closeEditor = useCallback(() => setEditing(null), [])
  useDismiss(editing !== null, barRef, closeEditor)

  function commit(next: Chip[]) {
    latestChips.current = next
    setChips(next)
    onCommit(compileChips(next))
  }

  function addTyped(filter: string) {
    const current = latestChips.current
    const typed = parseChips(filter)
    if (typed) {
      commit([...current, ...typed])
      return
    }
    const query = current.length > 0 ? `${compileChips(current)} and (${filter})` : filter
    setEditing(null)
    setRaw(query)
    onCommit(query)
  }

  function upsert(chip: Chip) {
    if (editing && editing.index !== null) {
      const next = chips.slice()
      next[editing.index] = chip
      commit(next)
    } else {
      commit([...chips, chip])
    }
    setEditing(null)
  }

  if (raw !== null) {
    return (
      <div>
        <SearchBar
          initialText={raw}
          onCommit={(text) => {
            const back = parseChips(text)
            if (back) {
              setRaw(null)
              commit(back)
            } else {
              setRaw(text)
              onCommit(text)
            }
          }}
        />
        <button
          type="button"
          className="mt-1 text-xs text-fg-muted underline hover:text-fg"
          onClick={() => {
            commit([])
            setRaw(null)
          }}
        >
          {t.filters.clearAndUseFilters}
        </button>
      </div>
    )
  }

  return (
    <div ref={barRef} className="flex flex-wrap items-center gap-2">
      {chips.map((chip, index) => (
        <span
          key={index}
          className="inline-flex max-w-full items-center gap-1 rounded-lg border border-border-strong bg-surface-raised py-1 pr-1 pl-2 text-xs"
        >
          <button
            type="button"
            className="min-w-0 truncate font-mono text-fg hover:text-accent"
            title={shownLabel(chip)}
            onClick={() => setEditing({ index })}
          >
            {shownLabel(chip)}
          </button>
          <button
            type="button"
            aria-label={t.filters.removeFilter}
            className="rounded px-1 text-fg-muted hover:text-fg"
            onClick={() => commit(chips.filter((_, i) => i !== index))}
          >
            ✕
          </button>
        </span>
      ))}
      <div className="relative">
        <Button variant="secondary" onClick={() => setEditing((current) => (current ? null : { index: null }))}>
          {t.filters.addFilter}
        </Button>
        {editing && (
          <FilterEditor
            initial={editing.index !== null ? chips[editing.index] : undefined}
            onSubmit={upsert}
            onCancel={() => setEditing(null)}
          />
        )}
      </div>
      <div className="min-w-0 grow basis-56">
        <SearchBar onCommit={addTyped} clearOnCommit />
      </div>
      {chips.length > 0 && (
        <button
          type="button"
          className="text-xs text-fg-muted underline hover:text-fg"
          onClick={() => setRaw(compileChips(chips))}
        >
          {t.filters.editAsQuery}
        </button>
      )}
    </div>
  )
}
