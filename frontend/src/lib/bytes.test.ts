import { expect, it } from 'vitest'
import { formatBytes } from './bytes'

it('writes a size in the reader’s language', () => {
  expect(formatBytes(1536, 'en')).toBe('1.5 KB')
  expect(formatBytes(1536, 'tr')).toBe('1,5 KB')
  expect(formatBytes(2048, 'tr')).toBe('2,0 KB')
  expect(formatBytes(512, 'tr')).toBe('512 B')
})
