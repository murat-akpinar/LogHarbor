import { useEffect, useRef, useState } from 'react'
import type { FormEvent, KeyboardEvent } from 'react'
import { validateFilter } from '../api/events'
import { typedFilter } from '../lib/filterChips'
import { displayValue } from '../lib/serviceMap'
import { boxText } from '../lib/lineBreaks'
import { getSuggestContext } from '../lib/suggestContext'
import { completion, findSuggestions, stillFitting, suggestionLabel } from '../lib/suggestions'
import type { Found } from '../lib/suggestions'
import { useAuthStatus } from '../hooks/useAuth'
import { useLocalStorage } from '../hooks/useLocalStorage'
import { useI18n } from '../i18n'
import { FilterInput } from './ui/FilterInput'

const SUGGEST_DEBOUNCE_MS = 150
const HISTORY_MAX = 10
const HISTORY_KEY = 'logharbor.searchHistory'

interface SearchBarProps {
  initialText?: string
  onCommit: (filter: string) => void
  /** Empties the box once its text has gone somewhere else, ready for the next one. */
  clearOnCommit?: boolean
}

/** A box for typing filters: words to look for, or the query language, completed as it is typed. */
export function SearchBar({ initialText = '', onCommit, clearOnCommit = false }: SearchBarProps) {
  const { t } = useI18n()
  const [text, setText] = useState(initialText)
  const [error, setError] = useState<string | null>(null)
  const [isValidating, setIsValidating] = useState(false)
  const [cursor, setCursor] = useState(initialText.length)
  const [found, setFound] = useState<Found | null>(null)
  // -1 = nothing picked: Enter applies the filter until a suggestion has been reached for
  const [highlightIndex, setHighlightIndex] = useState(-1)
  // by account: a filter can hold a name the next one on this browser was not meant to see. The
  // gate takes this box down when the account changes, so the name is fixed while it is here
  const { data: account } = useAuthStatus()
  const [history, setHistory] = useLocalStorage<string[]>(`${HISTORY_KEY}.${account?.username ?? ''}`, [])
  const [isHistoryOpen, setIsHistoryOpen] = useState(false)
  const inputRef = useRef<HTMLTextAreaElement>(null)
  // the answer to a check belongs to the box that asked: opening a trace or switching to the
  // query puts another one here, and what was typed in this one is no longer wanted
  const isGone = useRef(false)
  useEffect(() => {
    // kept for every account together until 2027-01: nobody's to show any more
    localStorage.removeItem(HISTORY_KEY)
  }, [])
  useEffect(() => {
    isGone.current = false
    return () => {
      isGone.current = true
    }
  }, [])

  const context = getSuggestContext(text, cursor)
  const suggestions = stillFitting(found, context)

  // history entries were valid when saved, so committing one skips re-validation
  function commitValid(filter: string) {
    setHistory((current) => [filter, ...current.filter((entry) => entry !== filter)].slice(0, HISTORY_MAX))
    setError(null)
    setText(clearOnCommit ? '' : filter)
    // the box keeps the focus, and the list would cover the level chips that are often clicked next
    setIsHistoryOpen(false)
    onCommit(filter)
  }

  useEffect(() => {
    const asked = getSuggestContext(text, cursor)
    if (!asked) return
    let live = true // an answer about text that has since changed is not an answer
    const handle = setTimeout(() => {
      findSuggestions(asked)
        .then((next) => live && setFound(next))
        // typing goes on without them, and a server that is gone says so on Enter
        .catch(() => live && setFound(null))
    }, SUGGEST_DEBOUNCE_MS)
    return () => {
      live = false
      clearTimeout(handle)
    }
  }, [text, cursor])

  function edit(next: string, caret: number) {
    setText(next)
    setCursor(caret)
    setHighlightIndex(-1)
  }

  function closeSuggestions() {
    setFound(null)
    setHighlightIndex(-1)
  }

  function applySuggestion(value: string) {
    const input = inputRef.current
    if (!context || !input) return
    // the suggestion brings its own closing quote, so one that is already there goes
    const after = text.slice(context.mode === 'value' && context.quoted ? cursor + 1 : cursor)
    const before = text.slice(0, context.replaceFrom) + completion(context, value, after)
    const caret = before.length
    edit(before + after, caret)
    const shownCaret = boxText(before).length
    requestAnimationFrame(() => input.setSelectionRange(shownCaret, shownCaret))
  }

  function handleKeyDown(event: KeyboardEvent<HTMLTextAreaElement>) {
    if (suggestions.length === 0) return
    if (event.key === 'ArrowDown') {
      event.preventDefault()
      setHighlightIndex((index) => (index + 1) % suggestions.length)
    } else if (event.key === 'ArrowUp') {
      event.preventDefault()
      setHighlightIndex((index) => (index <= 0 ? suggestions.length : index) - 1)
    } else if (event.key === 'Enter' && highlightIndex >= 0) {
      event.preventDefault()
      applySuggestion(suggestions[highlightIndex])
    } else if (event.key === 'Escape') {
      closeSuggestions()
    }
  }

  async function handleSubmit(event: FormEvent) {
    event.preventDefault()
    const filter = typedFilter(text)
    closeSuggestions()
    if (!filter) {
      setError(null)
      if (!clearOnCommit) onCommit('')
      return
    }

    setIsValidating(true)
    try {
      const result = await validateFilter(filter)
      if (isGone.current) return
      if (result.valid) {
        commitValid(filter)
      } else {
        setError(
          result.position !== undefined
            ? t.filters.errorAtPosition(result.error ?? t.filters.invalidFilter, result.position)
            : (result.error ?? t.filters.invalidFilter),
        )
      }
    } catch {
      setError(t.filters.validateConnectionError)
    } finally {
      setIsValidating(false)
    }
  }

  return (
    <form onSubmit={handleSubmit} className="relative w-full">
      <FilterInput
        ref={inputRef}
        id="event-search"
        value={text}
        onEdit={(next, caret) => {
          edit(next, caret)
          setIsHistoryOpen(true)
        }}
        onEnter={() => inputRef.current?.form?.requestSubmit()}
        onKeyDown={handleKeyDown}
        onFocus={() => setIsHistoryOpen(true)}
        // already focused after a filter was applied: a click is how the list is asked for again
        onClick={() => setIsHistoryOpen(true)}
        onBlur={() =>
          setTimeout(() => {
            closeSuggestions()
            setIsHistoryOpen(false)
          }, 100)
        }
        placeholder={t.filters.typePlaceholder}
        aria-label={t.filters.typeFilter}
        className="w-full"
        // read-only, not disabled: disabling takes the focus away between one filter and the next
        readOnly={isValidating}
        aria-invalid={error !== null}
        aria-describedby={error ? 'event-search-error' : undefined}
        role="combobox"
        aria-expanded={suggestions.length > 0}
        aria-autocomplete="list"
      />
      {suggestions.length > 0 && (
        <ul className="absolute z-10 mt-1 max-h-48 w-full max-w-sm overflow-y-auto glass rounded-lg border border-border bg-surface-float text-sm shadow-pop">
          {suggestions.map((suggestion, index) => (
            <li key={suggestion}>
              <button
                type="button"
                // onMouseDown (not onClick) fires before the input's onBlur closes the list
                onMouseDown={(event) => {
                  event.preventDefault()
                  applySuggestion(suggestion)
                }}
                className={`block w-full truncate px-3 py-1.5 text-left font-mono ${
                  index === highlightIndex ? 'bg-surface-hover text-fg' : 'text-fg-muted hover:bg-surface-hover'
                }`}
              >
                {/* events' own text: shown clean, put in the filter as stored so that it matches */}
                {displayValue(suggestionLabel(context, suggestion))}
              </button>
            </li>
          ))}
        </ul>
      )}
      {isHistoryOpen && text.trim() === '' && history.length > 0 && (
        <ul className="absolute z-10 mt-1 max-h-48 w-full max-w-sm overflow-y-auto glass rounded-lg border border-border bg-surface-float text-sm shadow-pop">
          {history.map((entry) => (
            <li key={entry}>
              <button
                type="button"
                // onMouseDown (not onClick) fires before the input's onBlur closes the list
                onMouseDown={(event) => {
                  event.preventDefault()
                  commitValid(entry)
                }}
                className="block w-full truncate px-3 py-1.5 text-left font-mono text-fg-muted hover:bg-surface-hover"
              >
                {displayValue(entry)}
              </button>
            </li>
          ))}
        </ul>
      )}
      {error && <p id="event-search-error" role="alert" className="mt-1 text-xs wrap-anywhere text-level-error">{error}</p>}
    </form>
  )
}
