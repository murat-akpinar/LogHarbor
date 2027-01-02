// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { LanguageProvider } from '../i18n'
import { suggest } from '../api/events'
import { compileChips } from '../lib/filterChips'
import { FilterEditor } from './FilterEditor'

vi.mock('../api/events', () => ({
  suggest: vi.fn(async () => ({ suggestions: [] })),
}))

/** Field names first (step 1 asks with no `property`), then that field's values, as literals. */
function suggestFields(fields: string[], values: string[]) {
  vi.mocked(suggest).mockImplementation(async ({ property }: { property?: string }) => ({
    suggestions: property ? values : fields,
  }))
}

const TRACE = '0af7651916cd43dd8448eb211c80319c'

afterEach(() => {
  cleanup()
  localStorage.clear()
  // resetAllMocks, not clearAllMocks: clear wipes recorded calls but leaves an
  // implementation an earlier test installed, which then answers every test after it
  // (found 2026-08-01 by running the suite with --sequence.shuffle)
  vi.resetAllMocks()
})

function renderEditor(onSubmit: (chip: unknown) => void = () => {}) {
  localStorage.setItem('logharbor-lang', 'en')
  render(
    <LanguageProvider>
      <FilterEditor onSubmit={onSubmit} onCancel={() => {}} />
    </LanguageProvider>,
  )
}

it('offers the trace and span id fields and builds an exact-match chip', () => {
  const onSubmit = vi.fn()
  renderEditor(onSubmit)

  expect(screen.getByText('Span id')).toBeDefined()
  fireEvent.click(screen.getByText('Trace id'))

  // ids are exact-match only: no contains/like/comparison operators
  expect(screen.getByText('is')).toBeDefined()
  expect(screen.getByText('is not')).toBeDefined()
  expect(screen.queryByText('contains')).toBeNull()

  fireEvent.change(screen.getByPlaceholderText('value…'), { target: { value: TRACE } })
  fireEvent.click(screen.getByText('Add'))
  expect(onSubmit).toHaveBeenCalledWith({ kind: 'field', field: '@TraceId', op: 'is', value: TRACE })
})

// the value box used to hand its suggestions to a native <datalist>, which the browser draws
// in its own chrome: a white system list on a dark glass card, and nothing the app can style
it('draws value suggestions itself, as buttons on the card', async () => {
  suggestFields(['ChartName'], ["'revenue-chart'", "'latency-chart'"])
  renderEditor()
  fireEvent.change(screen.getByPlaceholderText('Field…'), { target: { value: 'Chart' } })
  fireEvent.click(await screen.findByText('ChartName'))

  const option = await screen.findByRole('button', { name: 'revenue-chart' })
  expect(document.querySelector('datalist')).toBeNull()

  fireEvent.mouseDown(option)
  expect((screen.getByPlaceholderText('value…') as HTMLInputElement).value).toBe('revenue-chart')
})

it('shows a value without characters that reorder text, and picks it as stored', async () => {
  suggestFields(['ChartName'], ["'rev\u202Eenue\u0007'"])
  renderEditor()
  fireEvent.click(await screen.findByText('ChartName'))

  fireEvent.mouseDown(await screen.findByRole('button', { name: 'revenue' }))
  expect((screen.getByPlaceholderText('value…') as HTMLInputElement).value).toBe('rev\u202Eenue\u0007')
})

// a sender chooses the name, and everybody who adds a filter is offered it
it('shortens a very long field name, and filters by the whole of it', async () => {
  const name = 'x'.repeat(200_000)
  const onSubmit = vi.fn()
  suggestFields([name], [])
  renderEditor(onSubmit)

  const option = await waitFor(() => screen.getByText(/^x+$/))
  expect(option.textContent!.length).toBe(100)

  fireEvent.click(option)
  expect(screen.getByText(/^x+$/).textContent!.length).toBe(100)

  fireEvent.change(screen.getByPlaceholderText('value…'), { target: { value: 'a' } })
  fireEvent.click(screen.getByText('Add'))
  expect(onSubmit.mock.lastCall![0].field === name).toBe(true)
})

it('walks the value suggestions with the arrow keys, and only then takes Enter', async () => {
  const onSubmit = vi.fn()
  suggestFields(['ChartName'], ["'revenue-chart'", "'latency-chart'"])
  renderEditor(onSubmit)
  fireEvent.change(screen.getByPlaceholderText('Field…'), { target: { value: 'Chart' } })
  fireEvent.click(await screen.findByText('ChartName'))
  const input = await screen.findByPlaceholderText('value…')
  await screen.findByRole('button', { name: 'latency-chart' })

  // nothing reached for yet: Enter still means "add the chip", as it always has
  fireEvent.change(input, { target: { value: 'typed-by-hand' } })
  fireEvent.keyDown(input, { key: 'Enter' })
  expect(onSubmit).toHaveBeenCalledWith({
    kind: 'field', field: 'ChartName', op: 'is', value: 'typed-by-hand',
  })

  onSubmit.mockClear()
  fireEvent.keyDown(input, { key: 'ArrowDown' })
  fireEvent.keyDown(input, { key: 'ArrowDown' })
  fireEvent.keyDown(input, { key: 'Enter' })
  expect(onSubmit).not.toHaveBeenCalled()
  await waitFor(() => expect((input as HTMLInputElement).value).toBe('latency-chart'))
})

it('filters by a number sent as text as text, until the value is typed over', async () => {
  const onSubmit = vi.fn()
  suggestFields(['UserId'], ['42', "'42'"])
  renderEditor(onSubmit)
  fireEvent.click(await screen.findByText('UserId'))
  const input = await screen.findByPlaceholderText('value…')

  fireEvent.mouseDown(await screen.findByRole('button', { name: "'42'" }))
  expect((input as HTMLInputElement).value).toBe('42')
  fireEvent.click(screen.getByText('Add'))
  expect(compileChips([onSubmit.mock.lastCall![0]])).toBe("UserId = '42'")

  fireEvent.mouseDown(await screen.findByRole('button', { name: '42' }))
  fireEvent.click(screen.getByText('Add'))
  expect(compileChips([onSubmit.mock.lastCall![0]])).toBe('UserId = 42')

  fireEvent.mouseDown(await screen.findByRole('button', { name: "'42'" }))
  fireEvent.change(input, { target: { value: '43' } })
  fireEvent.click(screen.getByText('Add'))
  expect(compileChips([onSubmit.mock.lastCall![0]])).toBe('UserId = 43')
})

// most rows have no trace, so "which of these came from a traced request" is the
// question people actually ask of the field — the same one @Exception answers
it.each(['Trace id', 'Span id'])('offers is set / is not set on %s', (label) => {
  const onSubmit = vi.fn()
  renderEditor(onSubmit)
  fireEvent.click(screen.getByText(label))

  fireEvent.click(screen.getByText('is not set'))
  expect(onSubmit).toHaveBeenCalledWith({
    kind: 'exists',
    field: label === 'Trace id' ? '@TraceId' : '@SpanId',
    present: false,
  })

  fireEvent.click(screen.getByText('is set'))
  expect(onSubmit).toHaveBeenLastCalledWith({
    kind: 'exists',
    field: label === 'Trace id' ? '@TraceId' : '@SpanId',
    present: true,
  })
})

const NOT_LOADED = 'Suggestions could not be loaded.'

it('drops old field names and says so when new ones cannot be loaded, until they can', async () => {
  suggestFields(['ChartName'], [])
  renderEditor()
  await screen.findByText('ChartName')
  const type = (text: string) => fireEvent.change(screen.getByPlaceholderText('Field…'), { target: { value: text } })

  vi.mocked(suggest).mockRejectedValue(new Error('The server could not be reached.'))
  type('Ord')
  expect(await screen.findByText(NOT_LOADED)).toBeDefined()
  expect(screen.queryByText('ChartName')).toBeNull()

  suggestFields(['OrderId'], [])
  type('Orde')
  expect(await screen.findByText('OrderId')).toBeDefined()
  expect(screen.queryByText(NOT_LOADED)).toBeNull()
})

it('drops old values and says so when new ones cannot be loaded, and still takes a typed one', async () => {
  const onSubmit = vi.fn()
  suggestFields(['ChartName'], ["'revenue-chart'"])
  renderEditor(onSubmit)
  fireEvent.click(await screen.findByText('ChartName'))
  await screen.findByRole('button', { name: 'revenue-chart' })

  vi.mocked(suggest).mockRejectedValue(new Error('The server could not be reached.'))
  fireEvent.change(screen.getByPlaceholderText('value…'), { target: { value: 'sales' } })
  expect(await screen.findByText(NOT_LOADED)).toBeDefined()
  expect(screen.queryByRole('button', { name: 'revenue-chart' })).toBeNull()

  fireEvent.click(screen.getByText('Add'))
  expect(onSubmit).toHaveBeenCalledWith({ kind: 'field', field: 'ChartName', op: 'is', value: 'sales' })
})

it('does not offer the values of one field under another while its own are on their way', async () => {
  vi.mocked(suggest).mockImplementation(async ({ property }: { property?: string }) => {
    if (property === 'Second') return new Promise(() => {})
    return { suggestions: property ? ["'of-first'"] : ['First', 'Second'] }
  })
  renderEditor()
  fireEvent.click(await screen.findByText('First'))
  await screen.findByRole('button', { name: 'of-first' })

  fireEvent.click(screen.getByRole('button', { name: 'Back' }))
  fireEvent.click(await screen.findByText('Second'))
  expect(screen.queryByRole('button', { name: 'of-first' })).toBeNull()
})
