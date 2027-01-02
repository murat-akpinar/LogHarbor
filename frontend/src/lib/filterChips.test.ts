import { describe, expect, it } from 'vitest'
import { chipLabel, compileChips, parseChips, typedFilter, type Chip } from './filterChips'
import { en } from '../i18n/en'
import { tr } from '../i18n/tr'

const ROUND_TRIP: Chip[][] = [
  [{ kind: 'text', text: 'timeout' }],
  [{ kind: 'field', field: '@Level', op: 'is', value: 'Error' }],
  [{ kind: 'field', field: '@Level', op: 'is-not', value: 'Information' }],
  [{ kind: 'field', field: 'RequestPath', op: 'starts-with', value: '/api/' }],
  [{ kind: 'field', field: 'RequestPath', op: 'ends-with', value: '.json' }],
  [{ kind: 'field', field: 'User', op: 'contains', value: "O'Brien" }],
  [{ kind: 'field', field: 'StatusCode', op: 'gte', value: '500' }],
  [{ kind: 'field', field: 'Elapsed', op: 'lt', value: '10' }],
  [{ kind: 'field', field: 'service.name', op: 'is', value: 'gateway' }],
  [{ kind: 'field', field: 'commandText', op: 'is', value: 'SELECT 1\r\nFROM t\n\nWHERE x = 2' }],
  [{ kind: 'field', field: 'commandText', op: 'contains', value: '\nFROM' }],
  [{ kind: 'field', field: 'commandText', op: 'starts-with', value: 'SELECT\n' }],
  [{ kind: 'exists', field: 'http.route', present: true }],
  [{ kind: 'exists', field: '@Exception', present: true }],
  [{ kind: 'exists', field: '@Exception', present: false }],
  [{ kind: 'exists', field: '@TraceId', present: true }],
  [{ kind: 'exists', field: '@TraceId', present: false }],
  [{ kind: 'exists', field: '@SpanId', present: true }],
  [{ kind: 'exists', field: '@SpanId', present: false }],
  [{ kind: 'exists', field: 'OrderId', present: true }],
  [
    { kind: 'text', text: 'timeout' },
    { kind: 'field', field: '@Level', op: 'is', value: 'Error' },
  ],
]

describe('compileChips / parseChips round-trip', () => {
  for (const chips of ROUND_TRIP) {
    it(compileChips(chips) || '(empty)', () => {
      expect(parseChips(compileChips(chips))).toEqual(chips)
    })
  }
  it('empty list compiles to empty string and parses to []', () => {
    expect(compileChips([])).toBe('')
    expect(parseChips('')).toEqual([])
  })
})

describe('parseChips bails to raw (null) on anything the builder never emits', () => {
  for (const text of [
    '(A = 1 or B = 2)',
    'A = 1 or B = 2',
    'not X = 1',
    "P like '%middle%'",
    'garbage tokens here',
    // the server ends a number at the first letter, so these hold a second condition
    'A = 1or B = 2',
    'A = 1and B = 2',
    "A = 'x'or B = 2",
    'OrderId <> null', // a null test only round-trips for the nullable built-ins
  ]) {
    it(text, () => expect(parseChips(text)).toBeNull())
  }
})

// a typed filter becomes a chip, and the chip has to go on asking what was typed: 'true' and
// '42' in quotes are text, without them they are a boolean and a number
describe('a chip keeps the kind of value it was written with', () => {
  for (const text of ['IsAdmin = true', "OrderId = '42'", 'Delta > +7', "IsAdmin = 'true'", 'OrderId <> 42']) {
    it(text, () => expect(compileChips(parseChips(text)!)).toBe(text))
  }
})

describe('typedFilter', () => {
  it.each([
    ['timeout', "'timeout'"],
    ['  connection refused  ', "'connection refused'"],
    ["can't connect", "'can''t connect'"],
    ["Işık'ın siparişi", "'Işık''ın siparişi'"],
    ['not found (500)', "'not found (500)'"],
    ['user@example.com', "'user@example.com'"],
  ])('reads %s as words to look for', (typed, filter) => expect(typedFilter(typed)).toBe(filter))

  it.each([
    'StatusCode >= 500', "RequestPath like '/api/%'", "'already quoted'", 'Has(OrderId)', "(A = 1 or B = 2)", '',
  ])('leaves the query %s alone', (query) => expect(typedFilter(query)).toBe(query))
})

describe('quoting', () => {
  it('doubles an embedded quote in a text chip', () => {
    expect(compileChips([{ kind: 'text', text: "O'Brien" }])).toBe("'O''Brien'")
  })
  it('keeps a numeric value unquoted', () => {
    expect(compileChips([{ kind: 'field', field: 'N', op: 'is', value: '42' }])).toBe('N = 42')
  })
  it('quotes a non-numeric value', () => {
    expect(compileChips([{ kind: 'field', field: 'S', op: 'is', value: 'x' }])).toBe("S = 'x'")
  })
})

describe('chipLabel', () => {
  it('drops the @ and reads naturally', () => {
    expect(chipLabel({ kind: 'field', field: '@Level', op: 'is', value: 'Error' }, en.filters.ops))
      .toBe('Level is Error')
    expect(chipLabel({ kind: 'exists', field: '@Exception', present: false }, en.filters.ops))
      .toBe('Exception is not set')
    expect(chipLabel({ kind: 'text', text: 'timeout' }, en.filters.ops)).toBe('"timeout"')
  })

  // the chip is the only place the reader sees the operator again after picking it, so a
  // Turkish session that reads "Service is api" has half a sentence in the wrong language
  it('speaks the language the reader picked', () => {
    expect(chipLabel({ kind: 'field', field: 'Service', op: 'contains', value: 'api' }, tr.filters.ops))
      .toBe('Service içerir api')
    expect(chipLabel({ kind: 'exists', field: '@Exception', present: true }, tr.filters.ops))
      .toBe('Exception dolu')
  })

  // the words change, the query does not
  it('does not let the language reach the compiled filter', () => {
    const chip: Chip = { kind: 'field', field: 'Service', op: 'contains', value: 'api' }
    expect(compileChips([chip])).toBe("Service contains 'api'")
  })
})

it('does not freeze on a very long run of spaces', () => {
  const started = performance.now()
  parseChips(`A${' '.repeat(100_000)}!`)
  expect(performance.now() - started).toBeLessThan(1000)
}, 60_000)

// the server reads Unlike as one name and refuses the filter; a chip would ask about a field Un
it.each(["Unlike 'x%'", "Itcontains 'x'", "a.like 'x%'"])('does not find an operator inside a name: %s', (text) => {
  expect(parseChips(text)).toBeNull()
})

it.each(["Path like'x%'", "Path  LIKE 'x%'", "Unlike like 'x%'"])('still reads %s as a chip', (text) => {
  expect(parseChips(text)).toMatchObject([{ kind: 'field', op: 'starts-with', value: 'x' }])
})
