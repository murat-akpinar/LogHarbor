const COMPARISON_OPERATORS = new Set(['=', '<>', '<', '<=', '>', '>=', 'like'])
const LONGEST_OPERATOR = 4
const SEPARATOR = /[\s()]/

/** The word that ends before `index`, cut once it is longer than any operator: read whole for every
 * text, the time grows with the square of the filter, and a link can carry one that freezes the tab. */
function wordBefore(filter: string, index: number): string {
  let end = index
  while (end > 0 && SEPARATOR.test(filter[end - 1])) end--
  let start = end
  while (start > 0 && end - start <= LONGEST_OPERATOR && !SEPARATOR.test(filter[start - 1])) start--
  return filter.slice(start, end)
}

/**
 * Extracts quoted string literals from a filter expression that represent free-text
 * or `contains` terms (docs/frontend.md search term highlight). A literal used on
 * either side of =, <>, <, <=, >, >= or `like` is a structured comparison value, not
 * text to highlight, so it's excluded. This is a heuristic over the raw filter text,
 * not a full parse — good enough for client-side highlighting.
 */
export function extractHighlightTerms(filter: string): string[] {
  const terms: string[] = []
  const stringLiteral = /'((?:[^']|'')*)'/g
  let match: RegExpExecArray | null
  while ((match = stringLiteral.exec(filter)) !== null) {
    if (!COMPARISON_OPERATORS.has(wordBefore(filter, match.index).toLowerCase())) {
      terms.push(match[1].replace(/''/g, "'"))
    }
  }
  return terms
}
