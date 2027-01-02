import type { Json } from '../JsonTree'
import { JsonTree, REDACTED } from '../JsonTree'
import { hasLiteral, propertyEquals } from '../../lib/filter'
import { isFieldName } from '../../lib/filterChips'
import { visibleText } from '../../lib/visibleText'
import { useI18n } from '../../i18n'
import { CopyButton } from './CopyButton'
import { LongText } from './LongText'

interface PropertyRowsProps {
  properties: Record<string, Json>
  onFilter?: (filter: string) => void
}

type Scalar = string | number | bigint | boolean | null

function isScalar(entry: [string, Json]): entry is [string, Scalar] {
  return entry[1] === null || typeof entry[1] !== 'object'
}

/** Flat rows for scalar properties (filter/copy per row); nested values keep the collapsible tree. */
export function PropertyRows({ properties, onFilter }: PropertyRowsProps) {
  const { t } = useI18n()
  const entries = Object.entries(properties)
  const scalars = entries.filter(isScalar)
  const nested = entries.filter((entry) => !isScalar(entry))

  return (
    <div className="flex flex-col divide-y divide-white/[0.04]">
      {scalars.map(([key, value]) => {
        const text = value === null ? 'null' : String(value)
        const name = visibleText(key)
        return (
          // the row lights up under the pointer, which is what says its two actions are there
          // at all — they stay hidden otherwise, because forty rows times two glyphs is noise
          <div
            key={key}
            className="group -mx-1 flex items-baseline gap-2 rounded-md px-1 py-1 transition-colors duration-150 hover:bg-surface-hover"
          >
            <span className="w-28 shrink-0 truncate font-mono text-xs text-fg-subtle" title={name}>
              {name}
            </span>
            {/* the server wrote this one, not the application: a reader has to be able to tell
                "the field was empty" from "this server refused to keep it" */}
            <LongText
              text={text}
              label={name}
              className={`min-w-0 flex-1 font-mono text-xs break-words ${
                text === REDACTED ? 'text-level-warning' : 'text-fg'
              }`}
            >
              {visibleText(text)}
            </LongText>
            <span className="flex shrink-0 items-center opacity-0 transition-opacity group-hover:opacity-100 focus-within:opacity-100">
              {/* nothing to filter by: every redacted row holds the same placeholder, so the
                  filter would select the redactions rather than anything about this event. Nor by a
                  name the query language cannot spell: `A = 1 or B` would become a condition */}
              {onFilter && value !== null && hasLiteral(value) && text !== REDACTED && isFieldName(key) && (
                <button
                  type="button"
                  onClick={() => onFilter(propertyEquals(key, value))}
                  aria-label={t.detail.filterBy(name)}
                  title={t.detail.filterBy(name)}
                  className="rounded px-1.5 py-0.5 text-xs text-fg-muted transition-colors hover:bg-surface-raised hover:text-accent"
                >
                  ⌕
                </button>
              )}
              <CopyButton value={text} />
            </span>
          </div>
        )
      })}
      {nested.length > 0 && (
        <div className="mt-2">
          <JsonTree value={Object.fromEntries(nested)} />
        </div>
      )}
    </div>
  )
}
