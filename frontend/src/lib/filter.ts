import type { Level } from '../types'

/**
 * Level chips are quick toggles appended to the filter; active signals are AND-ed in
 * the same way (docs/frontend.md).
 */
export function combineFilter(
  searchText: string,
  activeLevels: ReadonlySet<Level>,
  activeSignalFilters: string[] = [],
): string | undefined {
  const parts: string[] = []
  const trimmed = searchText.trim()
  if (trimmed) parts.push(`(${trimmed})`)
  if (activeLevels.size > 0) {
    const clause = [...activeLevels].map((level) => `@Level = '${level}'`).join(' or ')
    parts.push(activeLevels.size > 1 ? `(${clause})` : clause)
  }
  for (const signalFilter of activeSignalFilters) {
    parts.push(`(${signalFilter})`)
  }
  return parts.length > 0 ? parts.join(' and ') : undefined
}

/** Quotes a value as a filter string literal (embedded quotes doubled). */
export function quote(value: string): string {
  return `'${value.replaceAll("'", "''")}'`
}

/**
 * Equality clause for a value read from an event. SQLite never equates 1 with 'true' or 42 with
 * '42', so the literal keeps the type the value was sent with.
 */
export function propertyEquals(property: string, value: string | number | bigint | boolean): string {
  return `${property} = ${typeof value === 'string' ? quote(value) : bareLiteral(value)}`
}

/** False for a number too large for JSON.parse: it arrives as Infinity, and the query language
 *  would read that word as the name of a property. */
export function hasLiteral(value: string | number | bigint | boolean): boolean {
  return typeof value !== 'number' || Number.isFinite(value)
}

// the query language has no exponent, so 1e-7 is written out as 0.0000001
function bareLiteral(value: number | bigint | boolean): string {
  const text = String(value)
  return typeof value === 'number' && text.includes('e')
    ? value.toLocaleString('en-US', { useGrouping: false, maximumSignificantDigits: 17 })
    : text
}

/** The same for a value the server sent as text, whose type is lost: what looks like a number is
 *  compared as one. */
export function propertyEqualsText(property: string, text: string): string {
  return /^-?\d+(\.\d+)?$/.test(text) ? `${property} = ${text}` : propertyEquals(property, text)
}

/**
 * Matches events whose exception text starts with a top-exceptions group type.
 * `%`/`_` inside the type would act as LIKE wildcards; exception type names
 * don't contain them in practice.
 */
export function exceptionStartsWith(type: string): string {
  return `@Exception like ${quote(`${type}%`)}`
}
