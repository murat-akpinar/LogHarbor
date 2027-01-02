export type FieldOp =
  | 'is' | 'is-not' | 'contains' | 'starts-with' | 'ends-with'
  | 'gt' | 'lt' | 'gte' | 'lte'

export type Chip =
  | { kind: 'text'; text: string }
  /** `literal` is the value as it was written, kept when `value` alone would be written another
   *  way: true is not 'true', and '42' is not 42. */
  | { kind: 'field'; field: string; op: FieldOp; value: string; literal?: string }
  | { kind: 'exists'; field: string; present: boolean }

/**
 * How an operator is written on screen, in the reader's language.
 *
 * Passed in rather than imported: this module compiles and parses filter text and must not
 * depend on which language the UI happens to be in — the same chip has to compile to the same
 * query either way. i18n owns the words (t.filters.ops); only the display takes them.
 */
export interface OpLabels extends Record<FieldOp, string> {
  isSet: string
  isNotSet: string
}

export const LEVEL_OPS: FieldOp[] = ['is', 'is-not']
// trace/span ids are opaque tokens: exact match is the only operation that makes sense
export const ID_OPS: FieldOp[] = ['is', 'is-not']
// built-in columns that are empty on most rows: "is set" is a null test on the column, not Has()
export const NULLABLE_BUILTINS = ['@Exception', '@TraceId', '@SpanId']
export const STRING_OPS: FieldOp[] = ['is', 'is-not', 'contains', 'starts-with', 'ends-with', 'gt', 'lt', 'gte', 'lte']

export const NUMERIC = /^-?\d+(\.\d+)?$/

// single-quote wrap with the query language's '' escaping
function sq(value: string): string {
  return `'${value.replace(/'/g, "''")}'`
}

// = / <> / comparisons keep a numeric literal raw so numeric properties compare as numbers
export function quoteScalar(value: string): string {
  return NUMERIC.test(value) ? value : sq(value)
}

/** The value a literal stands for: O'Brien for 'O''Brien'. */
export function literalText(literal: string): string {
  return readValue(literal)?.value ?? literal
}

/** A literal as a list shows it: without its quotes, unless they tell the text '42' from 42. */
export function literalLabel(literal: string): string {
  const text = literalText(literal)
  return NUMERIC.test(text) ? literal : text
}

function short(field: string): string {
  return field.startsWith('@') ? field.slice(1) : field
}

// the canonical spelling of a nullable built-in, or null when the field isn't one
export function nullableBuiltin(field: string): string | null {
  return NULLABLE_BUILTINS.find((f) => f.toLowerCase() === field.toLowerCase()) ?? null
}

export function compileChips(chips: Chip[]): string {
  return chips.map(compileChip).join(' and ')
}

function compileChip(chip: Chip): string {
  if (chip.kind === 'text') return sq(chip.text)
  if (chip.kind === 'exists') {
    const builtin = nullableBuiltin(chip.field)
    if (builtin) return `${builtin} ${chip.present ? '<>' : '='} null`
    // present:false for a structured field would need `not Has(...)`, which the editor does not offer
    return `Has(${chip.field})`
  }
  const { field, op, value } = chip
  const scalar = chip.literal ?? quoteScalar(value)
  switch (op) {
    case 'is': return `${field} = ${scalar}`
    case 'is-not': return `${field} <> ${scalar}`
    case 'contains': return `${field} contains ${sq(value)}`
    // ponytail: starts/ends-with build the % for the user; a literal % in value is not escaped
    //           (values come from suggestions in practice) — note, don't gold-plate.
    case 'starts-with': return `${field} like ${sq(value + '%')}`
    case 'ends-with': return `${field} like ${sq('%' + value)}`
    case 'gt': return `${field} > ${scalar}`
    case 'lt': return `${field} < ${scalar}`
    case 'gte': return `${field} >= ${scalar}`
    case 'lte': return `${field} <= ${scalar}`
  }
}

// what only a query has: a comparison, a quoted string, Has(...)
const QUERY_SIGN = /[<>=]|(?<![\p{L}\p{N}])'|\bHas\s*\(/iu

/** What was typed, as a filter: words on their own are text to look for in the message. */
export function typedFilter(text: string): string {
  const trimmed = text.trim()
  return trimmed === '' || QUERY_SIGN.test(trimmed) ? trimmed : sq(trimmed)
}

export function chipLabel(chip: Chip, labels: OpLabels): string {
  if (chip.kind === 'text') return `"${chip.text}"`
  if (chip.kind === 'exists') return `${short(chip.field)} ${chip.present ? labels.isSet : labels.isNotSet}`
  return `${short(chip.field)} ${labels[chip.op]} ${chip.value}`
}

// --- parsing: the strict inverse of compileChips; anything else returns null (raw mode) ---

const IDENT = '@?[A-Za-z_][A-Za-z0-9_.]*'
const FIELD_NAME = /^[A-Za-z_][A-Za-z0-9_.]*$/
const KEYWORDS = ['and', 'or', 'not', 'like', 'contains', 'null', 'true', 'false']

/** Whether the query language can name this property. An event may call one anything, and
 *  `A = 1 or B` written into a filter as a name would be read as the condition it spells. */
export function isFieldName(name: string): boolean {
  return FIELD_NAME.test(name) && !KEYWORDS.includes(name.toLowerCase())
}

// exactly one value. The server ends a number at the first letter, so `1or B = 2` is a value and
// a second condition, and inside a chip that `or` would undo the chips before it
const ONE_SCALAR = new RegExp(`^(?:'(?:[^']|'')*'|[+-]?\\d[\\d.]*|${IDENT})$`)

const PLACEHOLDER = '\0'

export function parseChips(text: string): Chip[] | null {
  const trimmed = text.trim()
  if (!trimmed) return []
  const parts = splitTopLevelAnd(trimmed)
  if (!parts) return null
  const chips: Chip[] = []
  for (const part of parts) {
    const chip = parsePart(part.trim())
    if (!chip) return null
    chips.push(chip)
  }
  return chips
}

// mask quoted literals and Has(...) calls, then reject grouping/OR/leading-NOT, then split on ` and `
function splitTopLevelAnd(text: string): string[] | null {
  const masked: string[] = []
  const hide = (m: string) => {
    masked.push(m)
    return `${PLACEHOLDER}${masked.length - 1}${PLACEHOLDER}`
  }
  let s = text.replace(/'(?:[^']|'')*'/g, hide)
  s = s.replace(new RegExp(`Has\\(\\s*${IDENT}\\s*\\)`, 'gi'), hide)
  if (s.includes('(') || s.includes(')')) return null
  if (/\bor\b/i.test(s)) return null
  if (/^\s*not\b/i.test(s)) return null
  const unmask = (p: string) =>
    p.replace(new RegExp(`${PLACEHOLDER}(\\d+)${PLACEHOLDER}`, 'g'), (_, i) => masked[Number(i)])
  // from the first space of a run only: trying each one freezes the tab on a very long run
  return s.split(/(?<!\s)\s+and\s+/i).map(unmask)
}

function parsePart(part: string): Chip | null {
  const fts = /^'((?:[^']|'')*)'$/.exec(part)
  if (fts) return { kind: 'text', text: fts[1].replace(/''/g, "'") }

  const nul = new RegExp(`^(${IDENT})\\s*(<>|=)\\s*null$`, 'i').exec(part)
  if (nul) {
    const field = nullableBuiltin(nul[1])
    // a null test on anything else is not a chip the builder can round-trip
    return field ? { kind: 'exists', field, present: nul[2] === '<>' } : null
  }

  const has = new RegExp(`^Has\\(\\s*(${IDENT})\\s*\\)$`, 'i').exec(part)
  if (has) return { kind: 'exists', field: has[1], present: true }

  // a word is an operator only where a name has ended: Unlike is not a field Un
  const cmp = new RegExp(`^(${IDENT})\\s*(<>|<=|>=|=|<|>|(?<![A-Za-z0-9_.])(?:like|contains))\\s*([\\s\\S]+)$`, 'i').exec(part)
  if (cmp) {
    const field = cmp[1]
    const token = cmp[2].toLowerCase()
    const parsed = reverseOp(token, cmp[3].trim())
    if (!parsed) return null
    const chip: Chip = { kind: 'field', field, op: parsed.op, value: parsed.value }
    const literal = cmp[3].trim()
    const isScalar = token !== 'like' && token !== 'contains'
    if (isScalar && !ONE_SCALAR.test(literal)) return null
    return isScalar && quoteScalar(parsed.value) !== literal ? { ...chip, literal } : chip
  }
  return null
}

// bare token or quoted string -> its logical value; returns null for `null` (only valid via @Exception path)
function readValue(raw: string): { value: string; quoted: boolean } | null {
  const q = /^'((?:[^']|'')*)'$/.exec(raw)
  if (q) return { value: q[1].replace(/''/g, "'"), quoted: true }
  if (raw.toLowerCase() === 'null') return null
  return { value: raw, quoted: false }
}

function reverseOp(token: string, raw: string): { op: FieldOp; value: string } | null {
  const v = readValue(raw)
  if (!v) return null
  switch (token) {
    case '=': return { op: 'is', value: v.value }
    case '<>': return { op: 'is-not', value: v.value }
    case '>': return { op: 'gt', value: v.value }
    case '<': return { op: 'lt', value: v.value }
    case '>=': return { op: 'gte', value: v.value }
    case '<=': return { op: 'lte', value: v.value }
    case 'contains':
      return v.quoted ? { op: 'contains', value: v.value } : null
    case 'like': {
      if (!v.quoted) return null
      const p = v.value
      const startsPct = p.startsWith('%')
      const endsPct = p.endsWith('%')
      if (endsPct && !startsPct) return { op: 'starts-with', value: p.slice(0, -1) }
      if (startsPct && !endsPct) return { op: 'ends-with', value: p.slice(1) }
      return null // a %middle% or bare pattern is not representable as a chip
    }
  }
  return null
}
