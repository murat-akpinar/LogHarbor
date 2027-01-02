// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render, screen, within } from '@testing-library/react'
import { LanguageProvider } from '../i18n'
import { EventDetail } from './EventDetail'
import type { Event } from '../types'
import { en } from '../i18n/en'
import { tr } from '../i18n/tr'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  localStorage.clear()
})

const base: Event = {
  id: 1,
  timestamp: '2026-07-13T10:00:00.0000000Z',
  level: 'Error',
  message: 'boom',
  messageTemplate: null,
  properties: null,
  exception: null,
  ingestedAt: '2026-07-13T10:00:01.0000000Z',
  traceId: null,
  spanId: null,
}

interface Handlers {
  onViewTrace?: (traceId: string) => void
  onFilter?: (filter: string) => void
  onLookAround?: (from: string, to: string) => void
}

function renderDetail(event: Event, handlers: Handlers = {}) {
  localStorage.setItem('logharbor-lang', 'en')
  render(
    <LanguageProvider>
      <EventDetail event={event} highlightTerms={[]} onClose={() => {}} {...handlers} />
    </LanguageProvider>,
  )
}

it('hides the trace section when the event has no trace id', () => {
  renderDetail(base)
  expect(screen.queryByText('View trace')).toBeNull()
})

it('shows the trace id and requests the trace filter on click', () => {
  const onViewTrace = vi.fn()
  renderDetail({ ...base, traceId: '0af7651916cd43dd8448eb211c80319c', spanId: 'b7ad6b7169203331' }, { onViewTrace })

  // the raw JSON dump also contains the id, so target the trace section's span by its title
  expect(screen.getByTitle('0af7651916cd43dd8448eb211c80319c')).toBeDefined()
  screen.getByText('View trace').click()
  expect(onViewTrace).toHaveBeenCalledWith('0af7651916cd43dd8448eb211c80319c')
})

it('shows a relative timestamp carrying the absolute one as its title', () => {
  renderDetail(base)
  const stamp = screen.getByTestId('detail-timestamp')
  expect(stamp.textContent).toMatch(/ago|year|month|day/)
  expect(stamp.getAttribute('title')).toContain('2026')
})

it('turns identity properties into chips that filter on click', () => {
  const onFilter = vi.fn()
  renderDetail({ ...base, properties: '{"Service":"checkout","StatusCode":500,"Path":"/api/orders"}' }, { onFilter })

  screen.getByRole('button', { name: 'Service: checkout' }).click()
  expect(onFilter).toHaveBeenCalledWith("Service = 'checkout'")

  // numbers must not be quoted or the SQLite comparison never matches
  screen.getByRole('button', { name: 'StatusCode: 500' }).click()
  expect(onFilter).toHaveBeenCalledWith('StatusCode = 500')
})

it('offers a filter action per scalar property', () => {
  const onFilter = vi.fn()
  renderDetail({ ...base, properties: '{"OrderId":42,"Tag":"beta"}' }, { onFilter })

  screen.getByRole('button', { name: 'Filter by Tag' }).click()
  expect(onFilter).toHaveBeenCalledWith("Tag = 'beta'")
})

// SQLite never equates 1 with 'true' or 42 with '42', so the filter has to carry the value's own
// type; an exponent is spelled out because the query language has no way to write one
it.each([
  ['true', 'UserId = true'],
  ['false', 'UserId = false'],
  ['42', 'UserId = 42'],
  ['-1.5', 'UserId = -1.5'],
  ['1e-7', 'UserId = 0.0000001'],
  ['1e21', 'UserId = 1000000000000000000000'],
  ['"true"', "UserId = 'true'"],
  ['"42"', "UserId = '42'"],
  ['""', "UserId = ''"],
])('filters by %s as the type it was sent with', (json, filter) => {
  const onFilter = vi.fn()
  renderDetail({ ...base, properties: `{"UserId":${json}}` }, { onFilter })

  screen.getByRole('button', { name: /^UserId:/ }).click()
  screen.getByRole('button', { name: 'Filter by UserId' }).click()
  expect(onFilter.mock.calls).toEqual([[filter], [filter]])
})

// a double holds no odd integer above 2^53, so JSON.parse turns this id into somebody else's
it.each(['9007199254740993', '-9007199254740993', '9223372036854775807', '18446744073709551615'])(
  'shows, copies and filters by the integer %s with every digit',
  (digits) => {
    const onFilter = vi.fn()
    const writeText = vi.fn().mockResolvedValue(undefined)
    vi.stubGlobal('navigator', { clipboard: { writeText } })
    renderDetail({ ...base, properties: `{"UserId":${digits},"Order":{"Ids":[${digits}]}}` }, { onFilter })

    screen.getByRole('button', { name: `UserId: ${digits}` }).click()
    const filterButton = screen.getByRole('button', { name: 'Filter by UserId' })
    filterButton.click()
    expect(onFilter.mock.calls).toEqual([[`UserId = ${digits}`], [`UserId = ${digits}`]])

    within(filterButton.parentElement!).getByRole('button', { name: /copy/i }).click()
    expect(writeText).toHaveBeenCalledWith(digits)

    // the chip, the row and the nested value
    expect(screen.getAllByText(digits)).toHaveLength(3)
  },
)

// JSON.parse reads 1e400 as Infinity, which in a filter is the name of a property the sender may
// have added as well
it.each(['1e400', '-1e400'])('offers no filter for %s, which has no literal', (json) => {
  const onFilter = vi.fn()
  renderDetail({ ...base, properties: `{"UserId":${json}}` }, { onFilter })

  screen.getByRole('button', { name: /^UserId:/ }).click()
  expect(onFilter).not.toHaveBeenCalled()
  expect(screen.queryByRole('button', { name: 'Filter by UserId' })).toBeNull()
})

// whoever holds an ingestion key names the properties; `A = 1 or B` in a filter is a second
// condition, and a name the query language cannot spell only ever gives an error
it('offers no filter action for a property the query language cannot name', () => {
  const unnameable = ['A = 1 or B', 'Order-Id', 'null', 'OR', '@Level', '1st', '']
  const onFilter = vi.fn()
  renderDetail({
    ...base,
    properties: JSON.stringify({ ...Object.fromEntries(unnameable.map((name) => [name, 'x'])), 'http.route': '/cart' }),
  }, { onFilter })

  const offered = screen.getAllByRole('button', { name: /^Filter by/ })
  expect(offered.map((button) => button.getAttribute('aria-label'))).toEqual(['Filter by http.route'])
  offered[0].click()
  expect(onFilter).toHaveBeenCalledWith("http.route = '/cart'")
  // the property itself is still there to read
  expect(screen.getByTitle('A = 1 or B')).toBeDefined()
})

const DOTNET_TRACE = `System.NullReferenceException: boom
   at Api.Orders.OrderService.Ship() in /src/Api/OrderService.cs:line 88
   at Microsoft.AspNetCore.Mvc.Infrastructure.ControllerActionInvoker.Next()
   at Microsoft.AspNetCore.Routing.EndpointMiddleware.Invoke()
   at Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocol.ProcessRequests()`

it('surfaces the frame of the exception that belongs to the application', () => {
  renderDetail({ ...base, exception: DOTNET_TRACE })

  expect(screen.getByText('4 frames, 1 in your code')).toBeDefined()
  expect(screen.getByText('…/Api/OrderService.cs')).toBeDefined()
  expect(screen.getByText(':88')).toBeDefined()
  // the three Microsoft frames are one collapsed row, not three lines to scan past
  expect(screen.getByText('3 frames elsewhere')).toBeDefined()
  // and what actually arrived is still reachable
  expect(screen.getByText('Raw trace')).toBeDefined()
})

// a trace no runtime reader recognises is shown exactly as it arrived, with the old path:line
// pill above it — half-parsing it would be worse than not parsing it
it('prints an unrecognised trace as it arrived', () => {
  renderDetail({ ...base, exception: 'something broke at /src/Api/OrderService.cs:88 somehow' })

  expect(screen.getByText('/src/Api/OrderService.cs:88')).toBeDefined()
  expect(screen.queryByText('Raw trace')).toBeNull()
})

it('asks for the surrounding minutes of this event', () => {
  const onLookAround = vi.fn()
  renderDetail(base, { onLookAround })

  screen.getByRole('button', { name: 'Events around this' }).click()
  const [from, to] = onLookAround.mock.calls[0]
  // a two-minute window on each side of 10:00:00
  expect(from).toBe('2026-07-13T09:58:00.000Z')
  expect(to).toBe('2026-07-13T10:02:00.000Z')
})

// the server wrote this value, the application did not: "the field was empty" and "we refused
// to keep it" are different facts, and a plain quoted string tells the wrong one
it('marks a redacted value instead of showing it as an ordinary string', () => {
  renderDetail({ ...base, properties: '{"Password":"[redacted]","User":"ada"}' })

  const marker = screen.getByText('[redacted]')
  expect(marker.className).toContain('text-level-warning')
  // an ordinary value draws as itself, in the ordinary colour
  expect(screen.getByText('ada').className).toContain('text-fg')
  // and there is nothing to filter by: every redacted row holds the same placeholder
  expect(screen.queryByLabelText('Filter by Password')).toBeNull()
})

// whoever holds an ingestion key chooses the length; the property row below holds the whole value
it('cuts a very long value on an identity chip, and filters by the whole of it', () => {
  const onFilter = vi.fn()
  const value = 'x'.repeat(200_000)
  renderDetail({ ...base, properties: JSON.stringify({ UserId: value }) }, { onFilter })

  const chip = screen.getByRole('button', { name: /^UserId: x+/ })
  expect(chip.textContent).toBe(`UserId: ${'x'.repeat(1000)}…`)
  expect(chip.getAttribute('aria-label')).toBe(chip.textContent)

  chip.click()
  expect(onFilter.mock.lastCall![0] === `UserId = '${value}'`).toBe(true)
})

it('marks a redacted identity chip and offers no filter for it', () => {
  const onFilter = vi.fn()
  renderDetail({ ...base, properties: '{"UserId":"[redacted]","Service":"checkout"}' }, { onFilter })

  const chip = screen.getByRole('button', { name: 'UserId: [redacted]' })
  chip.click()
  expect(onFilter).not.toHaveBeenCalled()
  expect(chip.getAttribute('title')).toBeNull()
  expect(chip.lastElementChild!.className).toContain('text-level-warning')

  // the chip beside it still filters
  screen.getByRole('button', { name: 'Service: checkout' }).click()
  expect(onFilter).toHaveBeenCalledWith("Service = 'checkout'")
})

it('keeps the raw JSON collapsed until asked for', () => {
  renderDetail(base)
  const details = screen.getByText('Raw JSON').closest('details')
  expect(details).not.toBeNull()
  expect((details as HTMLDetailsElement).open).toBe(false)
})

// whoever holds an ingestion key writes all of this; U+202E turns the text after it around
it('shows a hostile event without its invisible characters, and filters by the exact value', () => {
  const onFilter = vi.fn()
  renderDetail({
    ...base,
    message: 'line one\nadm\u202Enimda\u0007',
    exception: 'Boom: b\u202Ead\n   at A.B\u202E() in C:\\src\\Or\u202Eder.cs:line 42',
    properties: JSON.stringify({ Service: 'che\u202Eckout', 'Us\u202Eer': 'a\u202Eda', Nested: { 'k\u202Eey': 'v\u202Eal' } }),
  }, { onFilter })

  expect(document.body.textContent).not.toMatch(/(?!\n)[\p{Cc}\p{Cf}]/u)
  expect(document.body.innerHTML).not.toMatch(/(?!\n)[\p{Cc}\p{Cf}]/u)
  // a line break is part of the message, not a trick
  expect(document.body.textContent).toContain('line one\nadmnimda')
  // the raw JSON is there to be checked against what arrived, so it names the character
  expect([...document.querySelectorAll('pre')].at(-1)!.textContent).toContain('adm\\u202enimda\\u0007')

  screen.getByRole('button', { name: 'Service: checkout' }).click()
  expect(onFilter).toHaveBeenCalledWith("Service = 'che\u202Eckout'")
})

it.each([
  ['{"StatusCode":402}', 'Payment required'],
  ['{"StatusCode":"503"}', 'Service unavailable'],
])('says what a failing status code means: %s', (properties, meaning) => {
  renderDetail({ ...base, properties })
  expect(screen.getByText(meaning)).toBeDefined()
})

it.each(['{"StatusCode":200}', '{"StatusCode":477}', '{"StatusCode":"toString"}', '{"StatusCode":"[redacted]"}'])(
  'adds no meaning to a status code that did not fail or is not known: %s',
  (properties) => {
    renderDetail({ ...base, properties })
    const chip = screen.getByRole('button', { name: /^StatusCode: / })
    expect(chip.parentElement!.textContent).toBe(chip.textContent)
  },
)

it('explains the same status codes in both languages', () => {
  expect(Object.keys(tr.detail.statusMeaning)).toEqual(Object.keys(en.detail.statusMeaning))
})

// a scroll box only a mouse can scroll hides its end from everyone else
it('makes a long message and long values boxes the keyboard can reach, with nothing cut', () => {
  const message = `start ${'word '.repeat(300)}end`
  const value = 'v'.repeat(2000)
  const nested = 'n'.repeat(2000)
  const lines = Array.from({ length: 40 }, (_, line) => `L${line}`).join('\n')
  renderDetail({ ...base, message, properties: JSON.stringify({ Body: value, Script: lines, Request: { Payload: nested } }) })

  const box = (name: string) => screen.getByRole('group', { name, hidden: true })
  expect(box('Message').tabIndex).toBe(0)
  expect(box('Message').textContent).toBe(message)
  expect(box('Body').tabIndex).toBe(0)
  expect(box('Body').textContent).toBe(value)
  expect(box('Script').tabIndex).toBe(0)
  expect(box('Payload').tabIndex).toBe(0)
  expect(box('Payload').textContent).toBe(`"${nested}"`)
})

it('adds no tab stop for a text that fits', () => {
  renderDetail({ ...base, properties: '{"Service":"api","Request":{"Payload":"x"}}' })

  expect(document.querySelectorAll('[tabindex]')).toHaveLength(0)
})

it('gives the whole of a nested name in its title', () => {
  const leaf = 'leaf'.repeat(50)
  const branch = 'branch'.repeat(50)
  renderDetail({ ...base, properties: JSON.stringify({ Request: { [leaf]: 1, [branch]: { a: 1 } } }) })

  expect(screen.getByTitle(leaf).textContent).toBe(leaf)
  expect(screen.getByTitle(branch).textContent).toBe(branch)
})
