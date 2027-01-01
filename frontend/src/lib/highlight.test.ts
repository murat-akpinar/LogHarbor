import { expect, it } from 'vitest'
import { extractHighlightTerms } from './highlight'

it.each([
  ["'timeout'", ['timeout']],
  ["@Message contains 'time out'", ['time out']],
  ["Service = 'api' and 'it''s'", ["it's"]],
  ["Service <> 'api' or @Message LIKE '%x%'", []],
  ["Service = ('api')", []],
  ["Service='api'", ['api']],
  ["('a' and 'b')", ['a', 'b']],
  ["dislike 'x'", ['x']],
])('%s marks %j', (filter, terms) => {
  expect(extractHighlightTerms(filter)).toEqual(terms)
})

// the page reads the filter of a link before the server can refuse it
it.each([
  ['many words before many texts', 'a '.repeat(25_000) + "'' ".repeat(16_000)],
  ['one word without an end', "x'a'".repeat(25_000)],
  ['one text that never closes', "'" + "a''".repeat(33_000)],
])('does not freeze on %s', (_, filter) => {
  const started = performance.now()
  extractHighlightTerms(filter)
  expect(performance.now() - started).toBeLessThan(500)
}, 60_000)
