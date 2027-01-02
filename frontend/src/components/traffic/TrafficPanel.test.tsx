// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter, useLocation } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../../i18n'
import { TimeRangeProvider } from '../../hooks/TimeRangeProvider'
import { getServices, getTraffic } from '../../api/stats'
import { ServicesPage } from '../../pages/ServicesPage'
import type { Traffic, TrafficRequest } from '../../types'

vi.mock('../../api/stats', () => ({
  getTraffic: vi.fn(),
  getServices: vi.fn(async () => ({ services: [] })),
  getServiceStatus: vi.fn(async () => ({ services: [] })),
  getHistogram: vi.fn(async () => ({ buckets: [] })),
}))

const request = (traceId: string, failed = false): TrafficRequest => ({
  traceId, start: '2026-07-24T00:05:00.0000000Z', name: 'POST /checkout', service: 'gateway',
  durationMs: 293, failed, hops: [
    { from: 'gateway', to: 'payments', failed: false }, { from: 'payments', to: 'stripe', failed },
  ],
})

const traffic = (over: Partial<Traffic> = {}): Traffic => ({
  from: '2026-07-24T00:00:00.0000000Z', to: '2026-07-24T00:10:00.0000000Z', truncated: false,
  projects: [''],
  applications: ['gateway', 'payments'],
  requests: { total: 40, failed: 1, p95Ms: 387 },
  buckets: [{ start: '2026-07-24T00:00:00.0000000Z', total: 40, failed: 1, p95Ms: 387 }],
  stops: [
    { name: 'gateway', external: false, column: 0, calls: 40, failed: 0, recovered: false },
    { name: 'payments', external: false, column: 1, calls: 40, failed: 0, recovered: false },
    { name: 'stripe', external: true, column: 2, calls: 10, failed: 3, recovered: false },
  ],
  links: [
    { from: 'gateway', to: 'payments', calls: 40, failed: 0, recovered: false },
    { from: 'payments', to: 'stripe', calls: 10, failed: 3, recovered: false },
  ],
  mapTooLarge: false,
  recent: [request('aa')],
  ...over,
})

beforeEach(() => {
  localStorage.setItem('logharbor-lang', 'en')
  vi.mocked(getTraffic).mockResolvedValue(traffic())
})

afterEach(() => {
  cleanup()
  localStorage.clear()
  vi.useRealTimers()
  vi.resetAllMocks()
})

const FIXED = { from: '2026-07-24T00:00:00.000Z', to: '2026-07-24T00:10:00.000Z' }

function Address() {
  const { pathname, search } = useLocation()
  return <span data-testid="address">{decodeURIComponent(`${pathname}${search}`)}</span>
}

function renderPage(url: string, initialRange?: typeof FIXED) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <QueryClientProvider client={client}>
      <LanguageProvider>
        <TimeRangeProvider initialRange={initialRange}>
          <MemoryRouter initialEntries={[url]}>
            <ServicesPage />
            <Address />
          </MemoryRouter>
        </TimeRangeProvider>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

const open = (url = '/services?tab=traffic') => renderPage(url, FIXED)

/** A window that follows now and refreshes every ten seconds. */
function live() {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  return renderPage('/services?tab=traffic')
}

it('opens with the Services page, above what the logs say about each service', async () => {
  open('/services')

  const map = await screen.findByRole('group', { name: 'Traffic map' })
  const services = screen.getByRole('heading', { name: /Application services/ })
  expect(map.compareDocumentPosition(services) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  expect(screen.queryByRole('tab')).toBeNull()
})

it('still shows the services table when no application sends traces', async () => {
  vi.mocked(getTraffic).mockResolvedValue(traffic({ requests: { total: 0, failed: 0, p95Ms: null }, recent: [] }))
  vi.mocked(getServices).mockResolvedValue({ services: [{ service: 'nightly-job', total: 12, errorCount: 0, p95ElapsedMs: null }] })
  open('/services')

  expect(await screen.findByText('nightly-job')).toBeDefined()
})

it('shows the rate, the failed share and the p95', async () => {
  open()

  // 40 requests in ten minutes, one of them failed
  expect(await screen.findByText('4')).toBeDefined()
  expect(screen.getByText('2.5%')).toBeDefined()
  expect(screen.getByText('387 ms')).toBeDefined()
})

it('draws busy calls thicker and failed ones in red', async () => {
  const { container } = open()
  await screen.findByRole('group', { name: 'Traffic map' })

  const line = (link: string) => container.querySelector(`[data-link="${link}"]`)!
  expect(line('gateway payments').getAttribute('stroke-width')).toBe('6')
  expect(line('payments stripe').getAttribute('stroke-width')).toBe('2.625')
  expect(line('gateway payments').getAttribute('data-failed')).toBe('false')
  expect(line('payments stripe').getAttribute('stroke')).toBe('var(--color-level-error)')
  const label = screen.getByRole('button', { name: 'stripe: 10 calls, 3 failed' }).querySelector('text')!
  expect(label.textContent).toBe('✕ stripe')
  expect(label.querySelector('tspan')!.getAttribute('fill')).toBe('var(--color-level-error)')
  // nothing failed here, so there is nothing to mark
  expect(screen.getByRole('button', { name: /^gateway:/ }).querySelector('text')!.textContent).toBe('gateway')
})

it('shows what failed earlier and works again in its own colour, with a mark and words', async () => {
  const { stops, links } = traffic()
  vi.mocked(getTraffic).mockResolvedValue(traffic({
    stops: stops.map((stop) => ({ ...stop, recovered: stop.name === 'stripe' })),
    links: links.map((link) => ({ ...link, recovered: link.to === 'stripe' })),
  }))
  const { container } = open()

  const box = await screen.findByRole('button', { name: 'stripe: 10 calls, 3 failed, working again' })
  expect(box.querySelector('text')!.textContent).toBe('✓ stripe')
  expect(box.querySelector('tspan')!.getAttribute('fill')).toBe('var(--color-accent)')
  expect(box.querySelector('rect')!.getAttribute('stroke')).not.toBe('var(--color-level-error)')
  const line = container.querySelector('[data-link="payments stripe"]')!
  expect(line.getAttribute('stroke')).not.toBe('var(--color-level-error)')
  expect(line.getAttribute('data-failed')).toBe('false')
  expect(line.textContent).toBe('payments → stripe: 10 calls, 3 failed, working again')
})

it('chooses an application from its box, by mouse or keyboard, and lets it go again', async () => {
  open()
  fireEvent.click(await screen.findByRole('button', { name: /^payments:/ }))

  await waitFor(() => expect(getTraffic).toHaveBeenLastCalledWith(expect.objectContaining({ stop: 'payments' })))
  expect(screen.getByTestId('address').textContent).toBe('/services?tab=traffic&app=payments')
  expect(screen.getByRole<HTMLSelectElement>('combobox').value).toBe('payments')

  fireEvent.keyDown(await screen.findByRole('button', { name: /^payments:/ }), { key: 'Enter' })
  expect(screen.getByTestId('address').textContent).toBe('/services?tab=traffic')
})

it('keeps showing a choice that is not in the list of applications', async () => {
  open('/services?tab=traffic&app=stripe')

  await screen.findByRole('group', { name: 'Traffic map' })
  expect(getTraffic).toHaveBeenCalledWith(expect.objectContaining({ stop: 'stripe' }))
  expect(screen.getByRole<HTMLSelectElement>('combobox').value).toBe('stripe')
})

it('links each request to its trace', async () => {
  vi.mocked(getTraffic).mockResolvedValue(traffic({ recent: [request('aa'), request('bb', true)] }))
  open()

  const links = await screen.findAllByRole('link', { name: /POST \/checkout/ })
  expect(new URLSearchParams(links[0].getAttribute('href')!.split('?')[1]).get('filter')).toBe("@TraceId = 'aa'")
  expect(links[0].textContent).not.toContain('✕')
  // beside the duration, which every width shows
  expect(links[1].querySelector('[data-failed]')!.textContent).toBe('✕ failed 293 ms')
})

it('says when the figures cover less than the range', async () => {
  vi.mocked(getTraffic).mockResolvedValue(traffic({ truncated: true }))
  open()

  expect((await screen.findByRole('status')).textContent).toMatch(/^Too many requests for this range/)
})

it('asks for an application when the map would be too large', async () => {
  vi.mocked(getTraffic).mockResolvedValue(traffic({ mapTooLarge: true, stops: [], links: [] }))
  open()

  expect(await screen.findByText('Too many services for one map. Choose an application.')).toBeDefined()
  expect(screen.getByText('387 ms')).toBeDefined()
})

it('tells nothing-there from failed', async () => {
  vi.mocked(getTraffic).mockResolvedValue(
    traffic({ requests: { total: 0, failed: 0, p95Ms: null }, stops: [], links: [], recent: [], applications: [] }))
  open()
  expect(await screen.findByText('No traced requests in the selected range.')).toBeDefined()
  cleanup()

  vi.mocked(getTraffic).mockRejectedValue(new Error('the database is locked'))
  open()
  expect((await screen.findByRole('alert')).textContent).toContain('the database is locked')
  expect(screen.queryByText('No traced requests in the selected range.')).toBeNull()
})

const moving = (container: HTMLElement) =>
  [...container.querySelectorAll('[data-arrival]')].map((dot) => dot.getAttribute('data-arrival'))

const refresh = () => act(async () => { await vi.advanceTimersByTimeAsync(10_000) })

it('moves only the requests that arrive while it is open', async () => {
  const { container } = live()
  await screen.findByRole('group', { name: 'Traffic map' })
  expect(moving(container)).toEqual([])

  vi.mocked(getTraffic).mockResolvedValue(traffic({ recent: [request('bb'), request('aa')] }))
  await refresh()

  // one dot per hop
  await waitFor(() => expect(moving(container)).toEqual(['bb', 'bb']))
})

it('stops the dot short, in red, only on the call that failed', async () => {
  const { container } = live()
  await screen.findByRole('group', { name: 'Traffic map' })

  // the request as a whole failed in one and recovered in the other: the dots look the same
  const recovered = { ...request('cc', true), failed: false }
  vi.mocked(getTraffic).mockResolvedValue(traffic({ recent: [request('bb', true), recovered, request('aa')] }))
  await refresh()

  await waitFor(() => expect(moving(container)).toEqual(['bb', 'bb', 'cc', 'cc']))
  const dots = [...container.querySelectorAll('[data-arrival]')]
  expect(dots.map((dot) => [dot.getAttribute('fill'), dot.classList.contains('traffic-dot-failed')])).toEqual([
    ['var(--color-fg)', false],
    ['var(--color-level-error)', true],
    ['var(--color-fg)', false],
    ['var(--color-level-error)', true],
  ])
})

it('does not set requests moving when another application is chosen or Live is switched off', async () => {
  const { container } = live()
  await screen.findByRole('group', { name: 'Traffic map' })

  vi.mocked(getTraffic).mockResolvedValue(traffic({ recent: [request('bb'), request('cc')] }))
  fireEvent.click(screen.getByRole('button', { name: /^payments:/ }))
  await waitFor(() => expect(getTraffic).toHaveBeenLastCalledWith(expect.objectContaining({ stop: 'payments' })))
  await act(async () => { await vi.advanceTimersByTimeAsync(100) })
  expect(moving(container)).toEqual([])

  vi.mocked(getTraffic).mockResolvedValue(traffic({ recent: [request('dd'), request('bb')] }))
  await refresh()
  await waitFor(() => expect(moving(container)).toEqual(['dd', 'dd']))

  fireEvent.click(screen.getByRole('button', { name: /live/i }))
  await waitFor(() => expect(moving(container)).toEqual([]))
})

it('says what the colours and lines of the map mean', async () => {
  open()

  const legend = await screen.findByRole('list', { name: 'What the map shows' })
  expect([...legend.children].map((item) => item.textContent)).toEqual([
    '✕ Red: calls are failing now',
    '✓ Green: failed earlier in this range, works again',
    'Other colours: tell applications apart',
    'Thicker line: more calls',
    'Dashed box: sends no traces itself (e.g. a database)',
    'Moving dot: a request that just arrived; red and stopping short where a call failed',
  ])
})

it('explains no map when there is none', async () => {
  vi.mocked(getTraffic).mockResolvedValue(traffic({ mapTooLarge: true, stops: [], links: [] }))
  open()

  await screen.findByText('Too many services for one map. Choose an application.')
  expect(screen.queryByRole('list', { name: 'What the map shows' })).toBeNull()
})

const select = (name: string) => screen.getByRole<HTMLSelectElement>('combobox', { name })
const labels = (name: string) => [...select(name).options].map((option) => option.textContent)
const address = () => screen.getByTestId('address').textContent

it('chooses a project before the application, and lets the application of another one go', async () => {
  vi.mocked(getTraffic).mockResolvedValue(traffic({ projects: ['', 'hr', 'shop'] }))
  open('/services?tab=traffic&app=payments')

  await waitFor(() => expect(labels('Project')).toEqual(['All projects', 'hr', 'shop', 'No project']))
  fireEvent.change(select('Project'), { target: { selectedIndex: 2 } })

  expect(address()).toBe('/services?tab=traffic&project=shop')
  await waitFor(() => expect(getTraffic).toHaveBeenLastCalledWith(
    expect.objectContaining({ project: 'shop', stop: undefined })))

  fireEvent.change(select('Application'), { target: { value: 'gateway' } })
  expect(address()).toBe('/services?tab=traffic&project=shop&app=gateway')
  expect(select('Project').selectedOptions[0].textContent).toBe('shop')
})

it('tells the applications without a project from all of them', async () => {
  vi.mocked(getTraffic).mockResolvedValue(traffic({ projects: ['', 'shop'] }))
  open()

  await waitFor(() => expect(labels('Project')).toEqual(['All projects', 'shop', 'No project']))
  expect(getTraffic).toHaveBeenLastCalledWith(expect.objectContaining({ project: undefined }))

  fireEvent.change(select('Project'), { target: { selectedIndex: 2 } })
  expect(address()).toBe('/services?tab=traffic&project=')
  await waitFor(() => expect(getTraffic).toHaveBeenLastCalledWith(expect.objectContaining({ project: '' })))

  fireEvent.change(select('Project'), { target: { selectedIndex: 0 } })
  expect(address()).toBe('/services?tab=traffic')
})

it('keeps the list of projects, and the focus on it, while another choice is on its way', async () => {
  vi.mocked(getTraffic).mockResolvedValue(traffic({ projects: ['', 'shop'] }))
  open('/services?project=shop')
  await screen.findByRole('group', { name: 'Traffic map' })
  const list = select('Project')
  list.focus()

  vi.mocked(getTraffic).mockReturnValue(new Promise(() => {}))
  fireEvent.change(list, { target: { selectedIndex: 0 } })
  await waitFor(() => expect(screen.queryByRole('group', { name: 'Traffic map' })).toBeNull())
  expect(document.activeElement).toBe(list)
  expect(labels('Project')).toEqual(['All projects', 'shop', 'No project'])
})

const box = (name: string | RegExp) => screen.queryByRole('button', { name })
/** Opens the page on its answer, then chooses payments; the answer to that is on its way. */
async function chooseBox() {
  await screen.findByRole('group', { name: 'Traffic map' })
  box(/^payments:/)!.focus()
  let reply!: (answer: Traffic) => void
  vi.mocked(getTraffic).mockReturnValue(new Promise((resolve) => { reply = resolve }))
  fireEvent.keyDown(document.activeElement!, { key: 'Enter' })
  await waitFor(() => expect(getTraffic).toHaveBeenLastCalledWith(expect.objectContaining({ stop: 'payments' })))
  return reply
}

// The server draws the map from the requests of the chosen box only, so its counts are figures too.
it('keeps the focus on the chosen box, and no figures of the last choice, while the answer is on its way', async () => {
  const { container } = open('/services')
  const reply = await chooseBox()

  const chosen = box('payments')
  expect(chosen).not.toBeNull()
  expect(document.activeElement).toBe(chosen)
  expect(chosen!.getAttribute('aria-pressed')).toBe('true')
  expect(labels('Application')).toEqual(['All applications', 'gateway', 'payments'])
  expect(screen.queryByText('387 ms')).toBeNull()
  expect(screen.queryByRole('link', { name: /POST \/checkout/ })).toBeNull()
  expect(box(/calls/)).toBeNull()
  expect(container.querySelector('svg [data-failed="true"]')).toBeNull()
  expect(container.querySelector('[data-skeleton] [role="group"]')).not.toBeNull()

  await act(async () => reply(traffic({ requests: { total: 10, failed: 3, p95Ms: 512 } })))
  expect(await screen.findByText('512 ms')).toBeDefined()
  expect(document.activeElement).toBe(box(/^payments: 40 calls/))
})

it.each<[string, () => void]>([
  ['project', () => fireEvent.change(select('Project'), { target: { selectedIndex: 1 } })],
  ['range', () => {
    fireEvent.click(screen.getByTitle('Time range'))
    fireEvent.click(screen.getByRole('button', { name: 'Last 6 hours' }))
  }],
])('does not keep the map for another %s', async (_, change) => {
  vi.mocked(getTraffic).mockResolvedValue(traffic({ projects: ['', 'shop'] }))
  open('/services')
  await screen.findByRole('group', { name: 'Traffic map' })
  vi.mocked(getTraffic).mockReturnValue(new Promise(() => {}))
  change()
  await waitFor(() => expect(screen.queryByRole('group', { name: 'Traffic map' })).toBeNull())
})

it('takes the map away when the request for the chosen box fails', async () => {
  open('/services')
  await screen.findByRole('group', { name: 'Traffic map' })
  vi.mocked(getTraffic).mockRejectedValue(new Error('the database is locked'))
  fireEvent.click(box(/^payments:/)!)
  expect((await screen.findByRole('alert')).textContent).toContain('the database is locked')
  expect(screen.queryByRole('group', { name: 'Traffic map' })).toBeNull()
})

it('offers no projects while nothing names one, but keeps showing one that has gone quiet', async () => {
  open()
  await screen.findByRole('group', { name: 'Traffic map' })
  expect(screen.queryByRole('combobox', { name: 'Project' })).toBeNull()
  cleanup()

  open('/services?tab=traffic&project=shop')
  await screen.findByRole('group', { name: 'Traffic map' })
  expect(select('Project').selectedOptions[0].textContent).toBe('shop')
})

it('does not set requests moving when another project is chosen', async () => {
  vi.mocked(getTraffic).mockResolvedValue(traffic({ projects: ['hr', 'shop'] }))
  const { container } = live()
  await waitFor(() => expect(labels('Project')).toEqual(['All projects', 'hr', 'shop']))

  vi.mocked(getTraffic).mockResolvedValue(traffic({ projects: ['hr', 'shop'], recent: [request('bb'), request('cc')] }))
  fireEvent.change(select('Project'), { target: { selectedIndex: 1 } })
  await waitFor(() => expect(getTraffic).toHaveBeenLastCalledWith(expect.objectContaining({ project: 'hr' })))
  await act(async () => { await vi.advanceTimersByTimeAsync(100) })
  expect(moving(container)).toEqual([])
})
