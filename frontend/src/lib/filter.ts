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

// how SQLite writes a number as text: 007 and 1.50 are not, so they were sent as text
const NUMBER_AS_TEXT = /^-?(0|[1-9]\d*)(\.(0|\d*[1-9]))?$/

/**
 * The same for a row of a summary. The server groups by the value's text, so the row 42 counts
 * the events that sent 42 and the ones that sent '42', and its filter has to find both.
 */
export function propertyEqualsText(property: string, text: string): string {
  const asText = propertyEquals(property, text)
  return NUMBER_AS_TEXT.test(text) ? `(${property} = ${text} or ${asText})` : asText
}

/**
 * The events of one top-exceptions row. The server's type is the first line up to its colon, or
 * all of it; the name alone with a % would bring every type that begins with it.
 * `%`/`_` inside the type still act as LIKE wildcards, and LIKE ignores case; type names
 * that differ in no more than that don't occur in practice.
 */
export function exceptionOfType(type: string): string {
  const starts = [':', '\n', '\r\n'].map((end) => `@Exception like ${quote(`${type}${end}%`)}`)
  return `(${[`@Exception = ${quote(type)}`, ...starts].join(' or ')})`
}

/** The events one row of the top errors counted: the server groups by template and level. */
export function errorGroupFilter({ template, level }: { template: string; level: Level }): string {
  return `@Level = '${level}' and @MessageTemplate = ${quote(template)}`
}
