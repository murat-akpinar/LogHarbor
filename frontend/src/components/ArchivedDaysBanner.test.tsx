// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import type { SegmentStatus } from '../types'
import { ArchivedDaysBanner } from './ArchivedDaysBanner'

const WORKING = 'Extracting…'
const FAILED = /^Extraction failed/

/** What the server would say of each day, by day. */
let statuses: Record<string, SegmentStatus>
let posts: number
let onPost: () => Response | undefined

beforeEach(() => {
  vi.useFakeTimers()
  localStorage.setItem('logharbor-lang', 'en')
  posts = 0
  onPost = () => undefined
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (init?.method === 'POST') {
      posts++
      const refused = onPost()
      if (refused) return refused
    }
    const range = init?.method === 'POST'
      ? (JSON.parse(String(init.body)) as { from: string; to: string })
      : Object.fromEntries(new URL(url, 'http://x').searchParams) as { from: string; to: string }
    const segments = Object.entries(statuses)
      .filter(([day]) => day >= range.from.slice(0, 10) && day <= range.to.slice(0, 10))
      .map(([day, status]) => ({ day, status }))
    return Response.json({ segments })
  }))
})

afterEach(() => {
  cleanup()
  localStorage.clear()
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

const pass = (seconds: number) => act(() => vi.advanceTimersByTimeAsync(seconds * 1000))

function renderBanner(days: string[]) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const invalidate = vi.spyOn(client, 'invalidateQueries')
  const page = (shown: string[]) => (
    <QueryClientProvider client={client}>
      <LanguageProvider><ArchivedDaysBanner days={shown} /></LanguageProvider>
    </QueryClientProvider>
  )
  const { rerender } = render(page(days))
  return { invalidate, show: (shown: string[]) => rerender(page(shown)) }
}

const button = () => screen.queryByRole('button', { name: 'Extract them' })

async function press() {
  fireEvent.click(button()!)
  await pass(0.1)
}

it('reads the events again once the days are extracted', async () => {
  statuses = { '2026-12-26': 'cold' }
  const { invalidate } = renderBanner(['2026-12-26'])
  await pass(0.1)
  onPost = () => { statuses = { '2026-12-26': 'hydrating' }; return undefined }
  await press()
  expect(screen.queryByText(WORKING)).not.toBeNull()
  expect(invalidate).not.toHaveBeenCalled()

  statuses = { '2026-12-26': 'hydrated' }
  await pass(3)
  expect(invalidate).toHaveBeenCalled()
  expect(screen.queryByText(FAILED)).toBeNull()
})

// the server returns a day it could not extract to cold
it('says that the extraction failed and offers it again', async () => {
  statuses = { '2026-12-26': 'cold' }
  renderBanner(['2026-12-26'])
  await pass(0.1)
  onPost = () => { statuses = { '2026-12-26': 'hydrating' }; return undefined }
  await press()

  statuses = { '2026-12-26': 'cold' }
  await pass(3)
  expect(screen.queryByText(FAILED)).not.toBeNull()
  expect(screen.queryByText(WORKING)).toBeNull()

  await press()
  expect(posts).toBe(2)
  expect(screen.queryByText(WORKING)).not.toBeNull()
  expect(screen.queryByText(FAILED)).toBeNull()
})

it('keeps following an extraction that takes longer than five minutes', async () => {
  statuses = { '2026-12-26': 'cold' }
  const { invalidate } = renderBanner(['2026-12-26'])
  await pass(0.1)
  onPost = () => { statuses = { '2026-12-26': 'hydrating' }; return undefined }
  await press()
  await pass(400)
  expect(screen.queryByText(WORKING)).not.toBeNull()
  expect(invalidate).not.toHaveBeenCalled()

  statuses = { '2026-12-26': 'hydrated' }
  await pass(3)
  expect(invalidate).toHaveBeenCalled()
})

it.each<[string, SegmentStatus]>([['succeeded', 'hydrated'], ['failed', 'cold']])(
  'says nothing about another day after an extraction that %s',
  async (_, outcome) => {
    statuses = { '2026-12-24': 'cold', '2026-12-27': 'cold' }
    const { show } = renderBanner(['2026-12-27'])
    await pass(0.1)
    onPost = () => { statuses['2026-12-27'] = 'hydrating'; return undefined }
    await press()
    statuses['2026-12-27'] = outcome
    await pass(3)

    show(['2026-12-24'])
    await pass(0.1)
    expect(screen.queryByText(WORKING)).toBeNull()
    expect(screen.queryByText(FAILED)).toBeNull()
    expect(button()).not.toBeNull()
  },
)

it('says why an extraction could not be started', async () => {
  statuses = { '2026-12-26': 'cold' }
  renderBanner(['2026-12-26'])
  await pass(0.1)
  onPost = () => Response.json({ detail: 'The queue is closed.' }, { status: 500 })
  await press()
  expect(screen.queryByText('Extraction could not be started.')).not.toBeNull()
  expect(screen.queryByText('The queue is closed.')).not.toBeNull()
  expect(button()).not.toBeNull()
})
