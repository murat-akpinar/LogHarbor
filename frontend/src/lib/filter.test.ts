import { expect, it } from 'vitest'
import { errorGroupFilter, exceptionOfType } from './filter'

// the row counts one level; the template alone also opened the successful requests it logs
it('opens the events an error row counted', () => {
  expect(errorGroupFilter({ template: "It's {Path}", level: 'Fatal' })).toBe(
    "@Level = 'Fatal' and @MessageTemplate = 'It''s {Path}'",
  )
})

// the server's type is the first line up to its colon, so Foo is neither FooBar nor "Foo Baz"
it('finds the exceptions of one type and not of the types its name begins', () => {
  expect(exceptionOfType('Foo')).toBe(
    "(@Exception = 'Foo' or @Exception like 'Foo:%' or @Exception like 'Foo\n%' or @Exception like 'Foo\r\n%')",
  )
})
