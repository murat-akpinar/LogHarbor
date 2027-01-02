import { useEffect, useState } from 'react'
import { suggest } from '../api/events'
import { LEVELS } from '../lib/levels'
import { displayName, displayValue } from '../lib/serviceMap'
import {
  ID_OPS, LEVEL_OPS, STRING_OPS, isFieldName, literalLabel, literalText, nullableBuiltin, quoteScalar,
  type Chip, type FieldOp,
} from '../lib/filterChips'
import { useI18n } from '../i18n'
import { Button } from './ui/Button'
import { FilterInput } from './ui/FilterInput'
import { Input } from './ui/Input'

const POPOVER =
  'absolute left-0 top-full z-20 mt-1 w-72 glass rounded-card border border-border bg-surface-float p-2 text-sm shadow-pop'
const ROW =
  'block w-full rounded-lg px-2 py-1.5 text-left text-fg-muted transition-colors duration-150 hover:bg-surface-hover hover:text-fg'

interface FilterEditorProps {
  initial?: Chip
  onSubmit: (chip: Chip) => void
  onCancel: () => void
}

export function FilterEditor({ initial, onSubmit, onCancel }: FilterEditorProps) {
  const { t } = useI18n()
  const builtins: { field: string; label: string }[] = [
    { field: 'Message', label: t.filters.messageText },
    { field: '@Level', label: t.filters.level },
    { field: '@Exception', label: t.filters.exception },
    { field: '@TraceId', label: t.filters.traceId },
    { field: '@SpanId', label: t.filters.spanId },
  ]
  const [field, setField] = useState<string | null>(initial ? initialField(initial) : null)
  const [fieldQuery, setFieldQuery] = useState('')
  const [fieldNames, setFieldNames] = useState<string[]>([])
  const [op, setOp] = useState<FieldOp>(initial && initial.kind === 'field' ? initial.op : 'is')
  const [value, setValue] = useState(
    initial && initial.kind === 'field' ? initial.value : initial && initial.kind === 'text' ? initial.text : '',
  )
  // how the value was written where it came from ('42' is not 42); gone once it is typed over
  const [literal, setLiteral] = useState(initial?.kind === 'field' ? initial.literal : undefined)
  const [values, setValues] = useState<string[]>([])
  // whose suggestions could not be loaded: the values of this field, or null for the field names
  const [failedFor, setFailedFor] = useState<string | null | undefined>(undefined)
  // -1 = nothing picked, which is not SearchBar's default and is deliberate: Enter in this box
  // already means "add the chip", so a suggestion has to be reached for before it can steal it
  const [valueHighlight, setValueHighlight] = useState(-1)
  const [valueListHidden, setValueListHidden] = useState(false)

  const structured = field !== null && !isBuiltin(field)

  useEffect(() => {
    if (field !== null) return
    let live = true
    suggest({ prefix: fieldQuery })
      .then((r) => {
        if (!live) return
        setFieldNames(r.suggestions.filter(isFieldName))
        setFailedFor(undefined)
      })
      .catch(() => {
        if (!live) return
        setFieldNames([])
        setFailedFor(null)
      })
    return () => {
      live = false
    }
  }, [field, fieldQuery])

  useEffect(() => {
    if (!structured || field === null) return
    let live = true
    suggest({ property: field, prefix: value })
      .then((r) => {
        if (!live) return
        setValues(r.suggestions)
        setFailedFor(undefined)
      })
      .catch(() => {
        if (!live) return
        setValues([])
        setFailedFor(field)
      })
    return () => {
      live = false
    }
  }, [structured, field, value])

  // a suggestion identical to what is already typed is not a suggestion, and dropping it is
  // what lets Enter mean "add the chip" again once the value is complete
  const valueSuggestions = valueListHidden ? [] : values.filter((candidate) => candidate !== (literal ?? quoteScalar(value)))

  // STEP 1 — choose the field
  if (field === null) {
    const q = fieldQuery.toLowerCase()
    return (
      <div className={POPOVER}>
        <Input
          autoFocus
          mono
          placeholder={t.filters.fieldPlaceholder}
          value={fieldQuery}
          onChange={(e) => setFieldQuery(e.target.value)}
          className="mb-2 w-full"
        />
        {builtins.filter((b) => b.label.toLowerCase().includes(q)).map((b) => (
          <button key={b.field} type="button" className={ROW} onClick={() => setField(b.field)}>
            {b.label}
          </button>
        ))}
        {fieldNames.map((name) => (
          <button key={name} type="button" className={`${ROW} truncate font-mono`} onClick={() => setField(name)}>
            {displayName(name)}
          </button>
        ))}
        {failedFor === null && <NotLoaded />}
        <Footer onCancel={onCancel} />
      </div>
    )
  }

  // Message → plain full-text chip
  if (field === 'Message') {
    const submit = () => value.trim() && onSubmit({ kind: 'text', text: value })
    return (
      <div className={POPOVER}>
        <Header label={t.filters.messageContains} onBack={() => setField(null)} />
        <FilterInput
          autoFocus
          placeholder={t.filters.textPlaceholder}
          value={value}
          onEdit={setValue}
          onEnter={submit}
          className="mb-2 w-full"
        />
        <Actions onCancel={onCancel} onSubmit={submit} disabled={!value.trim()} />
      </div>
    )
  }

  // Exception → is set / is not set
  if (field === '@Exception') {
    return (
      <div className={POPOVER}>
        <Header label={t.filters.exception} onBack={() => setField(null)} />
        <button
          type="button"
          className={ROW}
          onClick={() => onSubmit({ kind: 'exists', field: '@Exception', present: true })}
        >
          {t.filters.ops.isSet}
        </button>
        <button
          type="button"
          className={ROW}
          onClick={() => onSubmit({ kind: 'exists', field: '@Exception', present: false })}
        >
          {t.filters.ops.isNotSet}
        </button>
        <Footer onCancel={onCancel} />
      </div>
    )
  }

  const ops =
    field === '@Level' ? LEVEL_OPS : field === '@TraceId' || field === '@SpanId' ? ID_OPS : STRING_OPS
  // a stored value can start or end with a space or a line break, and the filter compares exactly;
  // an id never does, so there they came along with the copy
  const exact = ops === ID_OPS ? value.trim() : value
  const submitField = () =>
    value.trim() && onSubmit({ kind: 'field', field, op, value: exact, ...(literal && { literal }) })
  const pick = (candidate: string) => {
    setValue(literalText(candidate))
    setLiteral(candidate)
    setValueHighlight(-1)
  }
  // trace/span ids are empty on most rows, so "is set" is as useful here as it is on @Exception —
  // but they still take a value, so the two buttons join the operator row instead of replacing it
  const nullable = nullableBuiltin(field) !== null

  // @Level and structured properties → operator + value
  return (
    <div className={POPOVER}>
      <Header
        label={field === '@Level' ? t.filters.level : field}
        onBack={() => {
          setField(null)
          setLiteral(undefined)
          setValues([]) // they would stand under the next field until its own arrive
        }}
      />
      <div className="mb-2 flex flex-wrap gap-1">
        {ops.map((candidate) => (
          <button
            key={candidate}
            type="button"
            onClick={() => setOp(candidate)}
            className={`rounded-lg px-2 py-1 text-xs transition-colors duration-150 ${
              op === candidate
                ? 'border border-accent/30 bg-accent/15 text-accent'
                : 'text-fg-muted hover:bg-surface-hover'
            }`}
          >
            {t.filters.ops[candidate]}
          </button>
        ))}
        {(structured || nullable) && (
          <button
            type="button"
            className="rounded-lg px-2 py-1 text-xs text-fg-muted hover:bg-surface-hover"
            onClick={() => onSubmit({ kind: 'exists', field, present: true })}
          >
            {t.filters.ops.isSet}
          </button>
        )}
        {nullable && (
          <button
            type="button"
            className="rounded-lg px-2 py-1 text-xs text-fg-muted hover:bg-surface-hover"
            onClick={() => onSubmit({ kind: 'exists', field, present: false })}
          >
            {t.filters.ops.isNotSet}
          </button>
        )}
      </div>
      {field === '@Level' ? (
        <div className="mb-2 flex flex-wrap gap-1">
          {LEVELS.map((level) => (
            <button
              key={level}
              type="button"
              onClick={() => onSubmit({ kind: 'field', field, op, value: level })}
              className="rounded-lg border border-border-strong px-2 py-1 text-xs text-fg hover:bg-surface-hover"
            >
              {level}
            </button>
          ))}
        </div>
      ) : (
        <>
          <FilterInput
            autoFocus
            placeholder={t.filters.valuePlaceholder}
            value={value}
            onEdit={(next) => {
              setValue(next)
              setLiteral(undefined)
              setValueHighlight(-1)
              setValueListHidden(false)
            }}
            onKeyDown={(e) => {
              if (e.key === 'ArrowDown' && valueSuggestions.length > 0) {
                e.preventDefault()
                setValueHighlight((index) => (index + 1) % valueSuggestions.length)
              } else if (e.key === 'ArrowUp' && valueSuggestions.length > 0) {
                e.preventDefault()
                setValueHighlight((index) => (index <= 0 ? valueSuggestions.length : index) - 1)
              } else if (e.key === 'Escape' && valueSuggestions.length > 0) {
                // the list, not the whole editor: closing both would lose the typed value
                e.preventDefault()
                setValueListHidden(true)
              } else if (e.key === 'Enter' && valueSuggestions[valueHighlight] !== undefined) {
                e.preventDefault()
                pick(valueSuggestions[valueHighlight])
              }
            }}
            onEnter={submitField}
            className="mb-1 w-full"
            role="combobox"
            aria-expanded={valueSuggestions.length > 0}
            aria-autocomplete="list"
          />
          {/* was a <datalist>, which the browser draws in its own chrome — a white system
              list on a dark glass card. Same shape as SearchBar's suggestions instead, and
              inline rather than floating, so it reads as one card with the field list in
              step 1 rather than a second popover over the first. */}
          {valueSuggestions.length > 0 && (
            <ul className="mb-1 max-h-40 overflow-y-auto rounded-lg border border-border bg-surface-inset">
              {valueSuggestions.map((candidate, index) => (
                <li key={candidate}>
                  <button
                    type="button"
                    // onMouseDown, not onClick: the input's blur would otherwise close first
                    onMouseDown={(event) => {
                      event.preventDefault()
                      pick(candidate)
                    }}
                    className={`block w-full truncate px-2 py-1 text-left font-mono text-xs transition-colors duration-150 ${
                      index === valueHighlight
                        ? 'bg-surface-hover text-fg'
                        : 'text-fg-muted hover:bg-surface-hover hover:text-fg'
                    }`}
                  >
                    {/* shown clean, picked as stored so that it matches */}
                    {displayValue(literalLabel(candidate))}
                  </button>
                </li>
              ))}
            </ul>
          )}
          {failedFor === field && <NotLoaded />}
          <Actions onCancel={onCancel} onSubmit={submitField} disabled={!value.trim()} />
        </>
      )}
    </div>
  )
}

function isBuiltin(field: string): boolean {
  return (
    field === 'Message' || field === '@Level' || field === '@Exception' ||
    field === '@TraceId' || field === '@SpanId'
  )
}

function initialField(chip: Chip): string {
  if (chip.kind === 'text') return 'Message'
  return chip.field
}

function Header({ label, onBack }: { label: string; onBack: () => void }) {
  const { t } = useI18n()
  return (
    <div className="mb-2 flex items-center gap-2">
      <button type="button" onClick={onBack} className="text-fg-muted hover:text-fg" aria-label={t.common.back}>
        ←
      </button>
      <span className="truncate font-mono text-xs text-fg">{displayName(label)}</span>
    </div>
  )
}

function NotLoaded() {
  const { t } = useI18n()
  return (
    <p role="status" className="px-2 py-1 text-xs text-level-error">
      {t.filters.suggestionsNotLoaded}
    </p>
  )
}

function Footer({ onCancel }: { onCancel: () => void }) {
  const { t } = useI18n()
  return (
    <div className="mt-1 flex justify-end border-t border-border pt-1">
      <Button variant="ghost" onClick={onCancel}>
        {t.common.cancel}
      </Button>
    </div>
  )
}

function Actions({ onCancel, onSubmit, disabled }: { onCancel: () => void; onSubmit: () => void; disabled: boolean }) {
  const { t } = useI18n()
  return (
    <div className="mt-1 flex justify-end gap-1">
      <Button variant="ghost" onClick={onCancel}>
        {t.common.cancel}
      </Button>
      <Button variant="primary" onClick={onSubmit} disabled={disabled}>
        {t.common.add}
      </Button>
    </div>
  )
}
