// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { LanguageProvider } from '../i18n'
import { suggest, validateFilter } from '../api/events'
import { FilterBar } from './FilterBar'

vi.mock('../api/events', () => ({
  suggest: vi.fn(),
  validateFilter: vi.fn(),
}))

let username = 'murat'
vi.mock('../hooks/useAuth', () => ({ useAuthStatus: () => ({ data: { username } }) }))

beforeEach(() => {
  username = 'murat'
  localStorage.setItem('logharbor-lang', 'en')
  vi.mocked(suggest).mockResolvedValue({ suggestions: [] })
  vi.mocked(validateFilter).mockResolvedValue({ valid: true })
})

afterEach(() => {
  cleanup()
  localStorage.clear()
  // resetAllMocks, not clearAllMocks: clear wipes recorded calls but leaves an
  // implementation an earlier test installed, which then answers every test after it
  // (found 2026-08-01 by running the suite with --sequence.shuffle)
  vi.resetAllMocks()
})

function openEditor() {
  render(
    <LanguageProvider>
      <FilterBar onCommit={() => {}} />
    </LanguageProvider>,
  )
  fireEvent.click(screen.getByText('+ Add filter'))
  expect(screen.getByText('Span id')).toBeDefined()
}

// clicking the trigger a second time works, but nobody aims for it: the way out of a menu is
// clicking away from it
it('closes the filter menu when the pointer goes down outside it', () => {
  openEditor()

  fireEvent.pointerDown(document.body)

  expect(screen.queryByText('Span id')).toBeNull()
})

it('stays open while the pointer is inside it', () => {
  openEditor()

  fireEvent.pointerDown(screen.getByText('Span id'))

  expect(screen.getByText('Span id')).toBeDefined()
})

it('closes on Escape', () => {
  openEditor()

  fireEvent.keyDown(document, { key: 'Escape' })

  expect(screen.queryByText('Span id')).toBeNull()
})

function bar(initialText = '') {
  const onCommit = vi.fn()
  render(
    <LanguageProvider>
      <FilterBar initialText={initialText} onCommit={onCommit} />
    </LanguageProvider>,
  )
  return onCommit
}

const box = () => screen.getByRole<HTMLTextAreaElement>('combobox', { name: 'Type a filter' })
const type = (text: string) => fireEvent.change(box(), { target: { value: text } })
const enter = () => fireEvent.submit(box().closest('form')!)

it('turns what is typed into a chip beside the ones already there', async () => {
  const onCommit = bar("@Level = 'Error'")

  type('StatusCode >= 500')
  enter()

  expect(await screen.findByText('StatusCode ≥ 500')).toBeDefined()
  expect(screen.getByText('Level is Error')).toBeDefined()
  expect(onCommit).toHaveBeenLastCalledWith("@Level = 'Error' and StatusCode >= 500")
  expect(box().value).toBe('')
})

// the list hangs over the level chips, so one that opens by itself takes the click meant for them
it('keeps the last searches closed after a filter is applied, until the box is used again', async () => {
  const onCommit = bar()
  fireEvent.focus(box())
  type('StatusCode = 500')
  enter()
  await waitFor(() => expect(onCommit).toHaveBeenCalledWith('StatusCode = 500'))

  const lastSearch = () => screen.queryByRole('button', { name: 'StatusCode = 500' })
  expect(lastSearch()).toBeNull()

  fireEvent.click(box())
  expect(lastSearch()).not.toBeNull()
})

it('offers the last searches again once typed text is removed', async () => {
  const onCommit = bar()
  fireEvent.focus(box())
  type('StatusCode = 500')
  enter()
  await waitFor(() => expect(onCommit).toHaveBeenCalled())

  type('x')
  type('')

  expect(screen.queryByRole('button', { name: 'StatusCode = 500' })).not.toBeNull()
})

it('looks for plain words in the message', async () => {
  const onCommit = bar()

  type('timeout')
  enter()

  expect(await screen.findByText('"timeout"')).toBeDefined()
  expect(onCommit).toHaveBeenLastCalledWith("'timeout'")
})

it('keeps a query chips cannot show as text, with the chips in front of it', async () => {
  const onCommit = bar("@Level = 'Error'")

  type('A = 1 or B = 2')
  enter()

  const query = "@Level = 'Error' and (A = 1 or B = 2)"
  await waitFor(() => expect(onCommit).toHaveBeenLastCalledWith(query))
  expect(box().value).toBe(query)
})

it('says what is wrong and keeps the text', async () => {
  vi.mocked(validateFilter).mockResolvedValue({ valid: false, error: 'expected a value', position: 13 })
  const onCommit = bar()

  type('StatusCode >=')
  enter()

  expect(await screen.findByText('expected a value (position 13)')).toBeDefined()
  expect(box().value).toBe('StatusCode >=')
  expect(onCommit).not.toHaveBeenCalled()
})

it('does not bring back a chip removed while the text was being checked', async () => {
  let answer: (result: { valid: boolean }) => void = () => {}
  vi.mocked(validateFilter).mockReturnValue(new Promise((resolve) => { answer = resolve }))
  const onCommit = bar("@Level = 'Error'")

  type('timeout')
  enter()
  fireEvent.click(screen.getByRole('button', { name: 'Remove filter' }))
  await act(async () => answer({ valid: true }))

  expect(onCommit).toHaveBeenLastCalledWith("'timeout'")
  expect(screen.queryByText('Level is Error')).toBeNull()
})

const options = () => screen.queryAllByRole('listitem').map((item) => item.textContent)

it('suggests the field, then the operator, then the value', async () => {
  vi.mocked(suggest).mockImplementation(async ({ property }) => ({ suggestions: property ? [] : ['LevelId'] }))
  bar()

  type('lev')
  await waitFor(() => expect(options()).toEqual(['@Level', 'LevelId']))
  fireEvent.keyDown(box(), { key: 'ArrowDown' })
  fireEvent.keyDown(box(), { key: 'Enter' })
  expect(box().value).toBe('@Level ')

  await waitFor(() => expect(options()).toContain('='))
  fireEvent.mouseDown(screen.getByText('='))
  expect(box().value).toBe('@Level = ')

  await waitFor(() => expect(options()).toContain('Error'))
  fireEvent.mouseDown(screen.getByText('Error'))
  expect(box().value).toBe("@Level = 'Error'")
})

it('writes a suggested number as a number', async () => {
  vi.mocked(suggest).mockResolvedValue({ suggestions: ['500'] })
  bar()

  type('StatusCode = 5')
  fireEvent.mouseDown(await screen.findByText('500'))

  expect(suggest).toHaveBeenLastCalledWith({ property: 'StatusCode', prefix: '5' })
  expect(box().value).toBe('StatusCode = 500')
})

it('writes a suggested number sent as text in quotes, and tells the two apart', async () => {
  vi.mocked(suggest).mockResolvedValue({ suggestions: ['42', "'42'"] })
  bar()

  type('UserId = 4')
  await waitFor(() => expect(options()).toEqual(['42', "'42'"]))
  fireEvent.mouseDown(screen.getByText("'42'"))

  expect(box().value).toBe("UserId = '42'")
})

it('offers a value once where the quotes are already typed', async () => {
  vi.mocked(suggest).mockResolvedValue({ suggestions: ['42', "'42'", "'4''s'"] })
  bar()

  type("UserId contains '4")
  await waitFor(() => expect(options()).toEqual(["'42'", "4's"]))
  fireEvent.mouseDown(screen.getByText("4's"))

  expect(box().value).toBe("UserId contains '4''s'")
})

it.each(['=', '<>'])('takes the typed quote away when a number is picked after %s', async (operator) => {
  vi.mocked(suggest).mockResolvedValue({ suggestions: ['42', "'42'", "'4''s'"] })
  bar()

  // nothing is hidden as already typed: the number still needs its quote gone
  type(`UserId ${operator} '42`)
  await waitFor(() => expect(options()).toEqual(['42']))
  type(`UserId ${operator} '4`)
  await waitFor(() => expect(options()).toEqual(['42', "'42'", "4's"]))
  fireEvent.mouseDown(screen.getByText('42'))

  expect(box().value).toBe(`UserId ${operator} 42`)
})

it('keeps the typed quote when a text is picked', async () => {
  vi.mocked(suggest).mockResolvedValue({ suggestions: ['42', "'42'"] })
  bar()

  type("A = 'x' and UserId = '4")
  fireEvent.mouseDown(await screen.findByText("'42'"))

  expect(box().value).toBe("A = 'x' and UserId = '42'")
})

it.each([
  ['42', 'UserId = 42 and B = 1'],
  ["'42'", "UserId = '42' and B = 1"],
])('replaces a closing quote that is already there when %s is picked', async (picked, filter) => {
  vi.mocked(suggest).mockResolvedValue({ suggestions: ['42', "'42'"] })
  bar()

  const caret = "UserId = '4".length
  fireEvent.change(box(), { target: { value: "UserId = '4' and B = 1", selectionStart: caret, selectionEnd: caret } })
  fireEvent.mouseDown(await screen.findByText(picked))

  expect(box().value).toBe(filter)
})

// a quote added there would close at the value's own, and its text would be read as a condition
it('opens no quote for a text operator when a value already follows', async () => {
  bar()

  const value = "Name c ' or @Message <> ' and B = '"
  fireEvent.change(box(), { target: { value, selectionStart: 6, selectionEnd: 6 } })
  fireEvent.mouseDown(await screen.findByText('contains'))

  expect(box().value).toBe("Name contains  ' or @Message <> ' and B = '")
})

it.each(["UserId = '42'", 'IsAdmin = true'])('keeps the kind of value when the chip %s is edited', (filter) => {
  const onCommit = bar(filter)

  fireEvent.click(screen.getByRole('button', { name: / is / }))
  fireEvent.click(screen.getByRole('button', { name: 'is not' }))
  fireEvent.click(screen.getByRole('button', { name: 'Add' }))

  expect(onCommit).toHaveBeenLastCalledWith(filter.replace('=', '<>'))
})

it('shows a suggested value without characters that reorder text, and filters by the value as stored', async () => {
  vi.mocked(suggest).mockResolvedValue({ suggestions: ["'adm\u202Enimda\u0007'"] })
  const onCommit = bar()

  type('User = adm')
  await waitFor(() => expect(options()).toEqual(['admnimda']))
  fireEvent.mouseDown(screen.getByText('admnimda'))
  expect(box().value).toBe("User = 'adm\u202Enimda\u0007'")

  enter()
  await waitFor(() => expect(onCommit).toHaveBeenLastCalledWith("User = 'adm\u202Enimda\u0007'"))
  expect(screen.getByRole('button', { name: 'User is admnimda' })).toBeDefined()
  // the box is empty again, so it offers what was typed before
  act(() => box().focus())
  await waitFor(() => expect(options()).toEqual(["User = 'admnimda'"]))
})

it('shows a long value whole on its chip', () => {
  const value = 'x'.repeat(300)
  bar(`User = '${value}'`)

  expect(screen.getByRole('button', { name: `User is ${value}` })).toBeDefined()
})

// "Open in Events" brings a whole statement here, and its sender chose the length
it('cuts a very long value on its chip, and filters by the whole of it', () => {
  const filter = `commandText = '${'x'.repeat(200_000)}'`
  const onCommit = bar(`${filter} and @Level = 'Error'`)

  const chip = screen.getByRole('button', { name: /^commandText is x+$/ })
  expect(chip.textContent!.length).toBe(1000)
  expect(chip.title).toBe(chip.textContent)

  fireEvent.click(screen.getAllByRole('button', { name: 'Remove filter' })[1])
  expect(onCommit.mock.lastCall![0] === filter).toBe(true)
})

// "Open in Events" brings a statement as it was written, over several lines. \r\n and \n are both
// stored as sent, and the filter compares exactly
const STATEMENT = 'SELECT Id\r\nFROM Orders\nWHERE Id = 1'

it('shows a value of several lines as a chip on one line', () => {
  bar(`commandText = '${STATEMENT}'`)

  expect(screen.getByRole('button', { name: 'commandText is SELECT Id FROM Orders WHERE Id = 1' })).toBeDefined()
})

it('keeps the line breaks of a query when another part of it is edited', async () => {
  const onCommit = bar(`commandText = '${STATEMENT}'`)
  fireEvent.click(screen.getByText('Edit as query'))

  const shown = box().value
  expect(shown).toBe("commandText = 'SELECT Id\nFROM Orders\nWHERE Id = 1'")
  type(shown.replace('Id = 1', 'Id = 2'))
  enter()

  await waitFor(() =>
    expect(onCommit).toHaveBeenLastCalledWith("commandText = 'SELECT Id\r\nFROM Orders\nWHERE Id = 2'"))
})

it('keeps the line breaks of a value when it is edited in the chip editor', () => {
  const onCommit = bar(`commandText = '${STATEMENT}'`)
  fireEvent.click(screen.getByRole('button', { name: /^commandText is/ }))

  const value = screen.getByPlaceholderText<HTMLTextAreaElement>('value…')
  fireEvent.change(value, { target: { value: value.value.replace('Id = 1', 'Id = 2') } })
  fireEvent.keyDown(value, { key: 'Enter' })

  expect(onCommit).toHaveBeenLastCalledWith("commandText = 'SELECT Id\r\nFROM Orders\nWHERE Id = 2'")
})

it('keeps the line breaks of a message text when it is edited in the chip editor', () => {
  const onCommit = bar("'first\r\nsecond'")
  fireEvent.click(screen.getByRole('button', { name: '"first second"' }))

  const text = screen.getByDisplayValue<HTMLTextAreaElement>(/first/)
  fireEvent.change(text, { target: { value: `${text.value}s` } })
  fireEvent.keyDown(text, { key: 'Enter' })

  expect(onCommit).toHaveBeenLastCalledWith("'first\r\nseconds'")
})

// a raw string in the sender's code often starts and ends its statement with a line break
it.each(['\r\nSELECT 1\r\n', 'SELECT 1 '])('keeps the space around the value %j when only the operator changes', (value) => {
  const onCommit = bar(`commandText = '${value}'`)
  fireEvent.click(screen.getByRole('button', { name: /^commandText is/ }))
  fireEvent.click(screen.getByText('is not'))
  fireEvent.click(screen.getByText('Add'))

  expect(onCommit).toHaveBeenLastCalledWith(`commandText <> '${value}'`)
})

it('keeps the space around a message text that is applied again', () => {
  const onCommit = bar("'\nfirst '")
  fireEvent.click(screen.getByRole('button', { name: /first/ }))
  fireEvent.click(screen.getByText('Add'))

  expect(onCommit).toHaveBeenLastCalledWith("'\nfirst '")
})

it('drops the space copied along with a trace id', () => {
  const onCommit = bar()
  fireEvent.click(screen.getByText('+ Add filter'))
  fireEvent.click(screen.getByText('Trace id'))
  fireEvent.change(screen.getByPlaceholderText('value…'), { target: { value: ' 0af7651916cd43dd8448eb211c80319c\n' } })
  fireEvent.click(screen.getByText('Add'))

  expect(onCommit).toHaveBeenLastCalledWith("@TraceId = '0af7651916cd43dd8448eb211c80319c'")
})

it('lists an earlier filter of several lines with its words apart', async () => {
  bar()
  type("X = 'a\nb'")
  enter()
  await screen.findByRole('button', { name: 'X is a b' })
  act(() => box().focus())

  await waitFor(() => expect(options()).toEqual(["X = 'a b'"]))
})

it('applies the filter on Enter, and starts a line on Shift+Enter', async () => {
  const onCommit = bar()
  type("User = 'a'")

  // not prevented: the browser puts the line break in
  expect(fireEvent.keyDown(box(), { key: 'Enter', shiftKey: true })).toBe(true)
  // Enter that only confirms what an input method is composing
  expect(fireEvent.keyDown(box(), { key: 'Enter', isComposing: true })).toBe(true)
  expect(validateFilter).not.toHaveBeenCalled()

  expect(fireEvent.keyDown(box(), { key: 'Enter' })).toBe(false)
  await waitFor(() => expect(onCommit).toHaveBeenLastCalledWith("User = 'a'"))
})

it('completes at the caret when \\r\\n stands before it', async () => {
  vi.mocked(suggest).mockResolvedValue({ suggestions: ["'murat'"] })
  const onCommit = bar("(A = 'x\r\ny' or B = 2)")

  type("(A = 'x\ny' or B = 2) and User = mur")
  await waitFor(() => expect(options()).toEqual(['murat']))
  fireEvent.mouseDown(screen.getByText('murat'))
  enter()

  await waitFor(() =>
    expect(onCommit).toHaveBeenLastCalledWith("(A = 'x\r\ny' or B = 2) and User = 'murat'"))
})

it('leaves Enter to the filter until a suggestion is picked', async () => {
  vi.mocked(suggest).mockResolvedValue({ suggestions: ['TimeoutMs'] })
  const onCommit = bar()

  type('timeout')
  await screen.findByText('TimeoutMs')
  fireEvent.keyDown(box(), { key: 'Enter' })

  await waitFor(() => expect(onCommit).toHaveBeenLastCalledWith("'timeout'"))
})

it('suggests only names the query language can read', async () => {
  vi.mocked(suggest).mockResolvedValue({ suggestions: ['Status = 1 or Has(X)', 'http-status', 'or', 'StatusCode'] })
  bar()

  type('Sta')
  await waitFor(() => expect(options()).toEqual(['StatusCode']))
  cleanup()

  openEditor()
  expect(await screen.findByText('StatusCode')).toBeDefined()
  expect(screen.queryByText('Status = 1 or Has(X)')).toBeNull()
  expect(screen.queryByText('http-status')).toBeNull()
})

it('takes suggestions away once the text has moved on to another word', async () => {
  vi.mocked(suggest).mockResolvedValue({ suggestions: ["'anna'", "'arif'"] })
  bar()
  type('User = a')
  await waitFor(() => expect(options()).toEqual(['anna', 'arif']))

  type('User = an')
  expect(options()).toEqual(['anna'])

  type('User = an ')
  expect(options()).toEqual([])
})

it.each(['Edit as query', 'remount'])('drops an answer that comes after the box is gone: %s', async (way) => {
  let answer: (result: { valid: boolean }) => void = () => {}
  vi.mocked(validateFilter).mockReturnValue(new Promise((resolve) => { answer = resolve }))
  const onCommit = bar("@Level = 'Error'")

  type('timeout')
  enter()
  if (way === 'remount') cleanup()
  else fireEvent.click(screen.getByText(way))
  await act(async () => answer({ valid: true }))

  expect(onCommit).not.toHaveBeenCalled()
})

// one browser, two accounts: a filter can hold a name or an id the next one was not meant to see
it('offers an account its own last searches, not those of another', async () => {
  const typed = "UserId = 'u-42'"
  const open = () => {
    bar()
    fireEvent.focus(screen.getByLabelText('Type a filter'))
  }
  open()
  fireEvent.change(screen.getByLabelText('Type a filter'), { target: { value: typed } })
  fireEvent.submit(screen.getByLabelText('Type a filter').closest('form')!)
  await waitFor(() => expect(JSON.stringify(localStorage)).toContain('u-42'))
  cleanup()

  username = 'admin'
  open()
  expect(screen.queryByText(typed)).toBeNull()
  cleanup()

  username = 'murat'
  open()
  expect(screen.getByText(typed)).toBeDefined()
})

// what every account shared before is no longer anyone's
it('drops the searches kept before they belonged to an account', () => {
  localStorage.setItem('logharbor.searchHistory', JSON.stringify(["UserId = 'old'"]))
  bar()
  fireEvent.focus(screen.getByLabelText('Type a filter'))

  expect(screen.queryByText("UserId = 'old'")).toBeNull()
  expect(localStorage.getItem('logharbor.searchHistory')).toBeNull()
})
