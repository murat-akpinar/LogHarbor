// Control and direction characters can hide text or turn the text around them, and whoever holds an
// ingestion key writes everything a log shows. Line breaks and tabs stay: messages and stack traces
// are laid out with them. displayName in serviceMap.ts is the one-line version, for names.
const INVISIBLE = /(?![\n\r\t])[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/gu

/** Log text as it is safe to show. Only for the screen: a filter or a copy needs the exact value. */
export function visibleText(text: string): string {
  return text.replace(INVISIBLE, '')
}

// wider than any screen shows of one line
export const MAX_LINE = 1000

/** visibleText for a truncated single line: a message may be 256 KB, and a list redraws on scroll. */
export function visibleLine(text: string): string {
  return visibleText(text.slice(0, MAX_LINE))
}

/** The same characters spelled out (U+202E as \u202e), for the raw view that shows what arrived. */
export function escapeInvisible(text: string): string {
  return text.replace(INVISIBLE, (char) =>
    char.split('').map((unit) => `\\u${unit.charCodeAt(0).toString(16).padStart(4, '0')}`).join(''),
  )
}
