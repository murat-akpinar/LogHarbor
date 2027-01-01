// @vitest-environment jsdom
import { afterEach, expect, it } from 'vitest'
import { cleanup, render } from '@testing-library/react'
import { LanguageProvider } from '../i18n'
import { EventRow } from './EventRow'

afterEach(cleanup)

function renderRow(message: string, properties: string) {
  return render(
    <LanguageProvider>
      <EventRow
        event={{
          id: 1, timestamp: '2026-07-13T10:00:00.0000000Z', level: 'Error', message,
          messageTemplate: null, properties, exception: null,
          ingestedAt: '2026-07-13T10:00:01.0000000Z', traceId: null, spanId: null,
        }}
        highlightTerms={['nimda']}
        columns={['User']}
        relativeTime={false}
        isNew={false}
        isSelected={false}
        onSelect={() => {}}
        style={{}}
      />
    </LanguageProvider>,
  ).container
}

it('shows a hostile message and column without their invisible characters', () => {
  const container = renderRow('adm\u202Enimda\u0007', '{"User":"a\\u202Eda"}')

  expect(container.innerHTML).not.toMatch(/[\p{Cc}\p{Cf}]/u)
  expect(container.textContent).toContain('admnimda')
  expect(container.querySelector('mark')?.textContent).toBe('nimda')
  expect(container.querySelector('[title="ada"]')?.textContent).toBe('ada')
})

// one truncated line, redrawn on every scroll step, of a message that may be 256 KB
it('draws only the start of a very long message and column', () => {
  const container = renderRow('m'.repeat(200_000), JSON.stringify({ User: 'u'.repeat(200_000) }))

  expect(container.innerHTML.length).toBeLessThan(10_000)
  expect(container.textContent).toContain('m'.repeat(1000))
})

it.each([
  ['9007199254740993', '9007199254740993'],
  ['{"Id":9007199254740993,"Name":"ada"}', '{"Id":9007199254740993,"Name":"ada"}'],
])('shows the column value %s with every digit', (json, shown) => {
  const container = renderRow('signed in', `{"User":${json}}`)

  expect(container.querySelector(`[title='${shown}']`)?.textContent).toBe(shown)
})
