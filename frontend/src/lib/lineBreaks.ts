// A textarea gives every line break back as \n. A filter compares exactly and events store \r\n as
// it was sent, so what the reader did not touch has to come from the text as it was.

/** The text as a textarea holds it. */
export function boxText(text: string): string {
  return text.replace(/\r\n?/g, '\n')
}

/** Where a position in boxText(text) lies in the text itself. */
export function exactIndex(text: string, boxIndex: number): number {
  let index = 0
  for (let passed = 0; passed < boxIndex; passed++) index += text.startsWith('\r\n', index) ? 2 : 1
  return index
}

/**
 * The text after an edit in the box, with the line breaks around the edit as they were. The caret
 * tells which of several equal breaks was touched: what follows it was not.
 */
export function applyEdit(text: string, edited: string, caret: number): string {
  const before = boxText(text)
  const shorter = Math.min(before.length, edited.length)
  const maxTail = Math.min(shorter, edited.length - caret)
  let tail = 0
  while (tail < maxTail && before[before.length - 1 - tail] === edited[edited.length - 1 - tail]) tail++
  let start = 0
  while (start < shorter - tail && before[start] === edited[start]) start++
  const head = text.slice(0, exactIndex(text, start))
  const rest = edited.slice(start, edited.length - tail) + text.slice(exactIndex(text, before.length - tail))
  // a lone \r followed by \n would become one break where the box shows two
  return (rest.startsWith('\n') ? head.replace(/\r$/, '\n') : head) + rest
}
