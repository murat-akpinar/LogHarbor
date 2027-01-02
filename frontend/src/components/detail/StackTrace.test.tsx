// @vitest-environment jsdom
import { afterEach, expect, it } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import { LanguageProvider } from '../../i18n'
import { StackTrace } from './StackTrace'

afterEach(() => {
  cleanup()
  localStorage.clear()
})

function draw(text: string, highlightTerms: string[] = []) {
  return render(
    <LanguageProvider>
      <StackTrace text={text} highlightTerms={highlightTerms} />
    </LanguageProvider>,
  ).container
}

const nodeFrames = (count: number) =>
  ['Error: boom', ...Array.from({ length: count }, (_, i) => `at /app/f${i}.js:1:1`)].join('\n')

it('draws the first 1000 frames and says how many lines are only in the raw trace', () => {
  const container = draw(nodeFrames(1500))

  expect(container.querySelectorAll('li')).toHaveLength(1000)
  expect(screen.getByText('500 more lines, only in the raw trace')).toBeTruthy()
  // the totals and the raw trace still cover all of it
  expect(screen.getByText(/1,500 frames/)).toBeTruthy()
  expect(container.querySelector('pre')?.textContent).toContain('/app/f1499.js:1:1')
})

it('counts the source lines under a frame, so one frame cannot carry the whole event', () => {
  const source = Array.from({ length: 1500 }, (_, i) => `    line ${i}`)
  const container = draw(['File "/app/a.py", line 1, in f', ...source].join('\n'))

  // the frame itself is the first of the 1000
  expect(container.querySelectorAll('li > div.text-fg-muted')).toHaveLength(999)
  expect(screen.getByText('501 more lines, only in the raw trace')).toBeTruthy()
})

it('says nothing about more lines when every one is drawn', () => {
  const container = draw(nodeFrames(1000))

  expect(container.querySelectorAll('li')).toHaveLength(1000)
  expect(screen.queryByText(/more line/)).toBeNull()
})

it('marks the first 10 matches of each source line, so a short term cannot draw a hundred thousand', () => {
  const source = Array.from({ length: 3 }, () => `    ${'e'.repeat(300)}`)
  const container = draw(['File "/app/a.py", line 1, in f', ...source].join('\n'), ['e'])

  const lines = [...container.querySelectorAll('li > div.text-fg-muted')]
  expect(lines.map((line) => line.querySelectorAll('mark').length)).toEqual([10, 10, 10])
  expect(lines[0].textContent).toBe('e'.repeat(300))
})

it.each([
  ['read as frames', nodeFrames(40)],
  ['no reader knows', Array.from({ length: 40 }, (_, i) => `line ${i}`).join('\n')],
])('scrolls a long trace that is %s in a box the keyboard can reach', (_, text) => {
  draw(text)

  const box = screen.getByRole('group', { name: 'Exception' })
  expect(box.tabIndex).toBe(0)
  expect(box.className).toContain('max-h-72')
})

it('gives a short trace no box and no tab stop', () => {
  const container = draw(nodeFrames(3))

  expect(container.querySelector('[tabindex]')).toBeNull()
})
