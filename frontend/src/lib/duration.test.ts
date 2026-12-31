import { describe, expect, it } from 'vitest'
import { formatLag } from './duration'

describe('formatLag', () => {
  const u = { s: 's', m: 'm', h: 'h', d: 'd' }
  it('picks the coarsest honest unit', () => {
    expect(formatLag(0, u)).toBe('0s')
    expect(formatLag(45, u)).toBe('45s')
    expect(formatLag(180, u)).toBe('3m')
    expect(formatLag(7200, u)).toBe('2h')
    expect(formatLag(604800, u)).toBe('7d')
  })

  it('never shows negative time', () => {
    expect(formatLag(-30, u)).toBe('0s')
  })
})
