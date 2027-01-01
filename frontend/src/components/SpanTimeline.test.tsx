// @vitest-environment jsdom
import { afterEach, expect, it } from 'vitest'
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { LanguageProvider } from '../i18n'
import { SpanTimeline } from './SpanTimeline'

afterEach(cleanup)

it('zooms a long trace without adding elements to every row', () => {
  const rows = Array.from({ length: 200 }, (_, index) => ({
    key: `s${index}`,
    label: `op-${index}`,
    bar: { startMs: 0, endMs: 1000, error: false },
    dots: [],
    duration: '1000 ms',
  }))
  render(
    <LanguageProvider>
      <SpanTimeline startMs={0} endMs={1000} rows={rows} />
    </LanguageProvider>,
  )
  const count = () => screen.getByTestId('span-timeline').querySelectorAll('*').length

  const before = count()
  fireEvent.click(screen.getByRole('button', { name: /zoom in/i }))
  fireEvent.click(screen.getByRole('button', { name: /zoom in/i }))
  fireEvent.click(screen.getByRole('button', { name: /zoom in/i }))

  // the axis did get finer, so the zoom is not simply doing nothing
  expect(screen.getByText('50.0ms')).toBeDefined()
  // a label and a gridline per new tick; one gridline per row would be thousands
  expect(count() - before).toBeLessThan(100)
})

it('pins the axis, the names and the durations on an opaque surface', () => {
  render(
    <LanguageProvider>
      <SpanTimeline
        startMs={0}
        endMs={1000}
        rows={[{ key: 's', label: 'op', bar: { startMs: 0, endMs: 1000, error: false }, dots: [], duration: '1000 ms' }]}
      />
    </LanguageProvider>,
  )
  const pinned = [...screen.getByTestId('span-timeline').querySelectorAll('.sticky')]
  // the axis and its two corners, a name, a duration
  expect(pinned).toHaveLength(5)

  // bars scroll under these, and surface-read is the only token without transparency
  for (const element of pinned) {
    expect(element.className).toMatch(/(^| )bg-surface-read( |$)/)
  }
})

it('keeps the first and last axis label inside the track, where the pinned corners cannot cut them', () => {
  render(
    <LanguageProvider>
      <SpanTimeline startMs={0} endMs={1000} rows={[]} />
    </LanguageProvider>,
  )
  expect(screen.getByText('0.00ms').style.transform).toBe('translateX(-0%)')
  expect(screen.getByText('400ms').style.transform).toBe('translateX(-40%)')
  expect(screen.getByText('1000ms').style.transform).toBe('translateX(-100%)')
})
