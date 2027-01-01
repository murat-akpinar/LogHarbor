import { expect, it } from 'vitest'
import { applyEdit, boxText, exactIndex } from './lineBreaks'

it('shows every kind of line break as the one a textarea has', () => {
  expect(boxText('a\r\nb\nc\rd')).toBe('a\nb\nc\nd')
})

it('finds a place in the text from its place in the box', () => {
  expect(exactIndex('a\r\nb\nc', 1)).toBe(1)
  expect(exactIndex('a\r\nb\nc', 2)).toBe(3)
  expect(exactIndex('a\r\nb\nc', 5)).toBe(6)
})

// caret: where the browser leaves it after the edit, counted in the box
it.each([
  ['a letter typed between two breaks', 'a\r\nb\rc', 'a\nbx\nc', 4, 'a\r\nbx\rc'],
  ['a line break added at the end', 'a\r\nb', 'a\nb\n', 4, 'a\r\nb\n'],
  ['a line break added before another', 'a\r\nb', 'a\n\nb', 2, 'a\n\r\nb'],
  ['a line break added after another', 'a\r\nb', 'a\n\nb', 3, 'a\r\n\nb'],
  ['a line break added after a lone return', 'a\rb', 'a\n\nb', 3, 'a\n\nb'],
  ['a line break removed', 'a\r\nb\r\nc', 'ab\nc', 1, 'ab\r\nc'],
  ['the first of two breaks removed', 'a\r\n\nb', 'a\nb', 1, 'a\nb'],
  ['the second of two breaks removed', 'a\r\n\nb', 'a\nb', 2, 'a\r\nb'],
  ['everything replaced', 'a\r\nb', 'x', 1, 'x'],
  ['emptied', 'a\r\nb', '', 0, ''],
  ['typed into nothing', '', 'a\nb', 3, 'a\nb'],
  ['left as it was', 'a\r\nb', 'a\nb', 3, 'a\r\nb'],
])('keeps the other line breaks: %s', (_, text, edited, caret, expected) => {
  expect(applyEdit(text, edited, caret)).toBe(expected)
})
