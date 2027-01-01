import { describe, expect, it } from 'vitest'
import { getSuggestContext } from './suggestContext'

const at = (text: string) => getSuggestContext(text, text.length)

describe('getSuggestContext', () => {
  it('offers fields for a name being typed, built-in ones included', () => {
    expect(at('Stat')).toEqual({ mode: 'property', prefix: 'Stat', replaceFrom: 0 })
    expect(at('@Le')).toEqual({ mode: 'property', prefix: '@Le', replaceFrom: 0 })
    expect(at('@')).toEqual({ mode: 'property', prefix: '@', replaceFrom: 0 })
    expect(at('service.na')).toEqual({ mode: 'property', prefix: 'service.na', replaceFrom: 0 })
    expect(at('A = 1 and Us')).toEqual({ mode: 'property', prefix: 'Us', replaceFrom: 10 })
    expect(at('A = 1 and ')).toEqual({ mode: 'property', prefix: '', replaceFrom: 10 })
  })

  it('offers operators after a field', () => {
    expect(at('StatusCode ')).toEqual({ mode: 'operator', prefix: '', replaceFrom: 11 })
    expect(at('StatusCode >')).toEqual({ mode: 'operator', prefix: '>', replaceFrom: 11 })
    expect(at('service.name con')).toEqual({ mode: 'operator', prefix: 'con', replaceFrom: 13 })
  })

  it('offers values after an operator, with or without the quote', () => {
    expect(at("service.name = 'ga")).toEqual(
      { mode: 'value', property: 'service.name', prefix: 'ga', replaceFrom: 15, quoted: true, textOnly: false })
    expect(at('@Level = Er')).toEqual({ mode: 'value', property: '@Level', prefix: 'Er', replaceFrom: 9, quoted: false })
    expect(at('@Level = ')).toEqual({ mode: 'value', property: '@Level', prefix: '', replaceFrom: 9, quoted: false })
    expect(at("Path contains '/a b")).toEqual(
      { mode: 'value', property: 'Path', prefix: '/a b', replaceFrom: 14, quoted: true, textOnly: true })
  })

  // a suggestion put there would close the string, and an event's own text would be read as a condition
  it.each(["'foo UserId = ", "'foo UserId = an", "'foo UserId ", "'foo Use", "'a and ", "A = 'it''s B = "])(
    'offers nothing inside a quoted text: %s', (text) => expect(at(text)).toBeNull())

  // the rest of the text would be left outside the quotes: 42 before a 2 makes 422, and the tail of
  // an event's value would be read as a condition
  it.each([
    ["UserId = '4", '2'],
    ["UserId = '4", "2'"],
    ["UserId = '4", " or @Message <> ' and B = '"],
    ["UserId = '4", "''s'"],
  ])('offers nothing in the middle of a quoted text: %s|%s', (before, after) => {
    expect(getSuggestContext(before + after, before.length)).toBeNull()
  })

  it('offers values right before the closing quote', () => {
    expect(getSuggestContext("UserId = '4' and B = 1", 11)).toEqual(
      { mode: 'value', property: 'UserId', prefix: '4', replaceFrom: 9, quoted: true, textOnly: false })
  })

  it('offers nothing right after a quote that closes a text', () => {
    expect(at("'foo UserId = '")).toBeNull()
  })

  it('goes on after a quoted text that is closed', () => {
    expect(at("A = 'it''s' and B = ")).toEqual({ mode: 'value', property: 'B', prefix: '', replaceFrom: 20, quoted: false })
  })

  it('offers nothing where nothing fits', () => {
    expect(at('')).toBeNull()
    expect(at("A = 'x'")).toBeNull()
    expect(at('Elapsed > 5')).toBeNull()
  })

  // an event's value can be this long, and this runs on every key
  it.each([
    ['one word', 'a'.repeat(100_000)],
    ['a closed value', `P = '${'a'.repeat(100_000)}'`],
    ['an open text', `'${'a'.repeat(100_000)}`],
    ['comparisons without a space', `${'A='.repeat(50_000)}(`],
  ])('does not freeze on a very long filter: %s', (_, text) => {
    const started = performance.now()
    at(text)
    expect(performance.now() - started).toBeLessThan(1000)
  }, 60_000)

  // the same start-of-name check that keeps a long word fast
  it.each(['1UserId = ', '1UserId=an', "1UserId = 'an", '.UserId = '])(
    'does not take the end of a word for a field: %s', (text) => expect(at(text)).toBeNull())

  it('still completes a long filter the server would accept', () => {
    expect(at(`P = '${'a'.repeat(9_000)}' and Us`)).toEqual({ mode: 'property', prefix: 'Us', replaceFrom: 9_011 })
  })

  it('offers nothing in a filter longer than the server accepts', () => {
    expect(at(`P = '${'a'.repeat(10_000)}' and Us`)).toBeNull()
  })
})
