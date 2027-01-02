import type { ReactNode } from 'react'
import { visibleText } from '../lib/visibleText'

function escapeRegExp(value: string): string {
  return value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
}

// the search tries a term again at every letter of the text, so a long one that nearly matches a large
// message freezes the tab, and a very long one does not compile as a pattern at all
const MAX_TERM = 1000
// each mark is an element, and a short term can match a large message a hundred thousand times
const MAX_MARKS = 1000

interface HighlightedProps {
  text: string
  terms: string[]
  /** Lower it where one event draws many texts: the count is per text. */
  maxMarks?: number
}

/** Wraps term matches in <mark>, built from React text nodes (never innerHTML) since log content is untrusted. */
export function Highlighted({ text: raw, terms, maxMarks = MAX_MARKS }: HighlightedProps): ReactNode {
  const text = visibleText(raw)
  const nonEmptyTerms = terms
    .filter((term) => term.length <= MAX_TERM)
    .map(visibleText)
    .filter((term) => term.length > 0)
  if (nonEmptyTerms.length === 0) {
    return text
  }
  const pattern = new RegExp(`(${nonEmptyTerms.map(escapeRegExp).join('|')})`, 'gi')
  // the one capture group puts every match at an odd index
  const parts = text.split(pattern)
  const marked = parts.slice(0, maxMarks * 2).map((part, index) =>
    index % 2 === 1 ? (
      <mark key={index} className="rounded-[3px] bg-accent/25 px-0.5 text-fg">
        {part}
      </mark>
    ) : (
      part
    ),
  )
  return [...marked, parts.slice(maxMarks * 2).join('')]
}
