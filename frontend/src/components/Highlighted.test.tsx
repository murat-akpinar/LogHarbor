// @vitest-environment jsdom
import { cleanup, render } from '@testing-library/react'
import { afterEach, expect, it } from 'vitest'
import { Highlighted } from './Highlighted'

afterEach(cleanup)

function marks(text: string, terms: string[]): (string | null)[] {
  const { container } = render(<Highlighted text={text} terms={terms} />)
  expect(container.textContent).toBe(text)
  return [...container.querySelectorAll('mark')].map((mark) => mark.textContent)
}

it('marks every match whatever its case', () => {
  expect(marks('Timeout, then a timeout (again)', ['timeout', '(again)'])).toEqual([
    'Timeout',
    'timeout',
    '(again)',
  ])
})

it('marks a term of up to 1000 characters and leaves a longer one unmarked', () => {
  const term = 'x'.repeat(1000)
  expect(marks(`start ${term} end`, [term])).toEqual([term])
  expect(marks(`start ${term}y end`, [`${term}y`, 'end'])).toEqual(['end'])
})

it('does not freeze on a long term that almost matches the largest message', () => {
  // 256 KB is the most one event may hold; the odd letter sits in the middle because the engine
  // rules out one at either end without reading the rest
  const text = 'a'.repeat(256_000)
  const started = performance.now()
  expect(marks(text, [`${'a'.repeat(16_000)}b${'a'.repeat(16_000)}`])).toEqual([])
  expect(performance.now() - started).toBeLessThan(1000)
})

it('shows the text when a term is too long for the browser to compile', () => {
  expect(marks('a message', ['a'.repeat(100_000)])).toEqual([])
})

it('marks the first 1000 matches and shows the rest of the text plain', () => {
  // a click on an event must not draw a hundred thousand elements
  const found = marks('ab'.repeat(1500), ['a'])
  expect(found).toHaveLength(1000)
  expect(new Set(found)).toEqual(new Set(['a']))
})
