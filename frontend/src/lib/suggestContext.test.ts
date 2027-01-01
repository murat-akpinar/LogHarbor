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
      { mode: 'value', property: 'service.name', prefix: 'ga', replaceFrom: 16, quoted: true })
    expect(at('@Level = Er')).toEqual({ mode: 'value', property: '@Level', prefix: 'Er', replaceFrom: 9, quoted: false })
    expect(at('@Level = ')).toEqual({ mode: 'value', property: '@Level', prefix: '', replaceFrom: 9, quoted: false })
    expect(at("Path contains '/a b")).toEqual(
      { mode: 'value', property: 'Path', prefix: '/a b', replaceFrom: 15, quoted: true })
  })

  // a suggestion put there would close the string, and an event's own text would be read as a condition
  it.each(["'foo UserId = ", "'foo UserId = an", "'foo UserId ", "'foo Use", "'a and ", "A = 'it''s B = "])(
    'offers nothing inside a quoted text: %s', (text) => expect(at(text)).toBeNull())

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
})
