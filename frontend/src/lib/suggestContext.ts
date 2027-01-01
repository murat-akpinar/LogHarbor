const KEYWORD = '(?!(?:and|or|not|like|contains)\\b)'
const FIELD = String.raw`@?[A-Za-z_][A-Za-z0-9_.]*`

// property = 'value...  /  property <> 'value...  /  property like 'value...
const QUOTED_VALUE = new RegExp(`(${FIELD})\\s*(?:=|<>|like|contains)\\s*'([^']*)$`, 'i')
// property = value...: the quotes come with the suggestion
const BARE_VALUE = new RegExp(`(${FIELD})\\s*(?:=|<>)\\s*([^'\\s()]*)$`, 'i')
const OPERATOR = new RegExp(`(?:^|[\\s(])${KEYWORD}(${FIELD})\\s+([<>=]*|[a-z]*)$`, 'i')
// start of input, after "(", or after whitespace: a name being typed
const PROPERTY = new RegExp(`(?:^|[\\s(])(${FIELD}|@)$`)
const NEXT_PROPERTY = /(?:^|[\s(])(?:and|or|not)\s+$/i

export type SuggestContext =
  | { mode: 'value'; property: string; prefix: string; replaceFrom: number; quoted: boolean }
  | { mode: 'operator'; prefix: string; replaceFrom: number }
  | { mode: 'property'; prefix: string; replaceFrom: number }

/** What the word at the cursor is a part of, and so what could finish it. */
export function getSuggestContext(text: string, cursor: number): SuggestContext | null {
  const before = text.slice(0, cursor)
  const from = (prefix: string) => ({ prefix, replaceFrom: before.length - prefix.length })

  // '' inside a text counts twice, so an odd number means the cursor is in an open one. There only
  // that text can be finished: anything else would close it, and run an event's value as a query
  if (before.split("'").length % 2 === 0) {
    const quoted = QUOTED_VALUE.exec(before)
    return quoted && { mode: 'value', property: quoted[1], ...from(quoted[2]), quoted: true }
  }

  const bare = BARE_VALUE.exec(before)
  if (bare) return { mode: 'value', property: bare[1], ...from(bare[2]), quoted: false }

  if (NEXT_PROPERTY.test(before)) return { mode: 'property', ...from('') }

  const operator = OPERATOR.exec(before)
  if (operator) return { mode: 'operator', ...from(operator[2]) }

  const property = PROPERTY.exec(before)
  return property && { mode: 'property', ...from(property[1]) }
}
