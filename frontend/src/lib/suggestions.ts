import { suggest } from '../api/events'
import { quote } from './filter'
import { NUMERIC, isFieldName } from './filterChips'
import { LEVELS } from './levels'
import type { SuggestContext } from './suggestContext'

// the server suggests from what events carry, which leaves out what every event has
const BUILTINS = ['@Level', '@Message', '@Timestamp', '@Exception', '@MessageTemplate', '@TraceId', '@SpanId']
const OPERATORS = ['=', '<>', '>', '>=', '<', '<=', 'like', 'contains']

const startingWith = (candidates: string[], prefix: string) =>
  candidates.filter((candidate) => candidate.toLowerCase().startsWith(prefix.toLowerCase()))

async function candidatesFor(context: SuggestContext): Promise<string[]> {
  const { mode, prefix } = context
  if (mode === 'operator') return startingWith(OPERATORS, prefix)
  if (mode === 'property') {
    // "lev" finds @Level: nobody has to know which names take the @
    const builtins = startingWith(BUILTINS, prefix.startsWith('@') ? prefix : `@${prefix}`)
    if (prefix.startsWith('@')) return builtins
    return [...builtins, ...(await suggest({ prefix })).suggestions.filter(isFieldName)]
  }
  if (context.property.toLowerCase() === '@level') return startingWith(LEVELS, prefix)
  if (context.property.startsWith('@')) return []
  return (await suggest({ property: context.property, prefix })).suggestions
}

/** What was found for one word of the text. */
export interface Found {
  context: SuggestContext
  candidates: string[]
}

export async function findSuggestions(context: SuggestContext): Promise<Found> {
  return { context, candidates: await candidatesFor(context) }
}

const wordOf = (context: SuggestContext) => JSON.stringify({ ...context, prefix: '' })

/** The ones that still fit what is typed now. None once the cursor is at another word: a value
 *  put where an operator belongs would go in without its quotes. */
export function stillFitting(found: Found | null, now: SuggestContext | null): string[] {
  if (!found || !now || wordOf(found.context) !== wordOf(now)) return []
  const plain = (word: string) => (now.mode === 'property' ? word.replace(/^@/, '') : word).toLowerCase()
  return found.candidates.filter(
    (candidate) => candidate !== now.prefix && plain(candidate).startsWith(plain(now.prefix)))
}

/** A suggestion as it goes into the text, ready for whatever comes after it. */
export function completion(context: SuggestContext, suggestion: string): string {
  if (context.mode === 'property') return `${suggestion} `
  if (context.mode === 'operator') return /[a-z]/.test(suggestion) ? `${suggestion} '` : `${suggestion} `
  if (context.quoted) return quote(suggestion).slice(1)
  return NUMERIC.test(suggestion) ? suggestion : quote(suggestion)
}
