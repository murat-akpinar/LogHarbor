// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import { LanguageProvider } from '../../i18n'
import { EmptyState, ErrorState, HeldSpace, TableSkeletonBody } from './States'

afterEach(() => {
  cleanup()
  localStorage.clear()
  vi.restoreAllMocks()
})

function renderInEnglish(node: React.ReactNode) {
  localStorage.setItem('logharbor-lang', 'en')
  render(<LanguageProvider>{node}</LanguageProvider>)
}

// a failed panel used to print its message and stay dead until the reader guessed to reload
it('offers a way to retry a failed request', () => {
  const retry = vi.fn()
  renderInEnglish(<ErrorState message="Database is locked" onRetry={retry} />)

  expect(screen.getByRole('alert').textContent).toContain('Database is locked')
  screen.getByRole('button', { name: 'Try again' }).click()
  expect(retry).toHaveBeenCalledTimes(1)
})

it('offers no button where there is nothing to retry', () => {
  renderInEnglish(<ErrorState message="Database is locked" />)

  expect(screen.queryByRole('button')).toBeNull()
})

it('says what is empty and why', () => {
  renderInEnglish(<EmptyState title="No queries" description="Nothing here logged a SQL statement." />)

  expect(screen.getByText('No queries')).toBeDefined()
  expect(screen.getByText('Nothing here logged a SQL statement.')).toBeDefined()
})

it('draws the skeleton in the shape of the table it stands in', () => {
  render(
    <table>
      <TableSkeletonBody columns={4} rows={3} />
    </table>,
  )

  expect(document.querySelectorAll('[data-skeleton] tr')).toHaveLength(3)
  expect(document.querySelectorAll('[data-skeleton] td')).toHaveLength(12)
  // one animated element per table, not one per cell: test/perf-check counts these
  expect(document.querySelectorAll('.animate-pulse')).toHaveLength(1)
})

// jsdom lays nothing out, so the height is given
function withHeight(height: number) {
  vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockReturnValue({ height } as DOMRect)
}
const space = (isWaiting: boolean, children?: React.ReactNode) => (
  <HeldSpace isWaiting={isWaiting}>{children}</HeldSpace>
)

it('keeps the space of the last answer until the next one is there', () => {
  withHeight(240)
  const { container, rerender } = render(space(false, 'three rows'))
  const held = container.firstElementChild as HTMLElement
  expect(held.style.height).toBe('')

  rerender(space(true, 'loading'))
  expect(held.style.height).toBe('240px')
  expect(held.textContent).toBe('loading')

  withHeight(90) // another change while waiting still stands for the same answer
  rerender(space(true, 'loading'))
  expect(held.style.height).toBe('240px')

  rerender(space(false, 'one row'))
  expect(held.style.height).toBe('')
  rerender(space(true, 'loading'))
  expect(held.style.height).toBe('90px')
})

it('puts a placeholder where a section that may not come back was, and none where there was none', () => {
  withHeight(150)
  const { container, rerender } = render(space(false, 'findings'))
  rerender(space(true))
  expect(container.querySelector('[data-skeleton]')).not.toBeNull()
  expect(container.textContent).toBe('')
  cleanup()

  withHeight(0)
  const first = render(space(true))
  first.rerender(space(true))
  expect(first.container.querySelector('[data-skeleton]')).toBeNull()
})
