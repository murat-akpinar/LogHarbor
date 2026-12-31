import { describe, expect, it } from 'vitest'
import { exceptionLocation } from './exceptionLocation'

describe('exceptionLocation', () => {
  it.each([
    ['.NET', 'Boom: x\n   at A.B() in C:\\src\\Order.cs:line 42\n   at C.D() in C:\\src\\Run.cs:line 7', 'C:\\src\\Order.cs:42'],
    ['Python', 'Traceback:\n  File "/app/orders.py", line 12, in ship', '/app/orders.py:12'],
    ['Node', 'TypeError: x\n    at ship (/app/src/orders.js:10:15)', '/app/src/orders.js:10'],
    ['PHP', 'ErrorException: x in /var/www/index.blade.php:38\n#0 /var/www/Handler.php(255): f()', '/var/www/index.blade.php:38'],
  ])('reads the first frame of a %s trace', (_, text, expected) => {
    expect(exceptionLocation(text)).toBe(expected)
  })

  it('returns null when no frame carries a file', () => {
    expect(exceptionLocation('System.Net.SocketException: boom\n   at Api.Dial()')).toBeNull()
  })

  // the sender of a log writes this text; 256 KB is the default event limit
  describe.each([
    ['one line', 256 * 1024],
    ['lines of 1000 characters', 1000],
  ])('crafted text in %s', (_, lineLength) => {
    it.each([' in x', 'File "x', '(x', 'x.a', '1'])('is parsed quickly when it repeats %j', (repeated) => {
      const line = repeated.repeat(Math.floor(lineLength / repeated.length))
      const text = Array.from({ length: Math.floor((256 * 1024) / lineLength) }, () => line).join('\n')
      const started = performance.now()

      expect(exceptionLocation(text)).toBeNull()

      expect(performance.now() - started).toBeLessThan(2000)
    })
  })
})
