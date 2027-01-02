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

/** visibleLine for text that wraps, or whose whole is kept elsewhere: "…" says there is more of it. */
export function visibleStart(text: string): string {
  return text.length > MAX_LINE ? `${visibleLine(text)}…` : visibleLine(text)
}

/** Why a request failed, as it is safe to show. The server or a proxy in between wrote it, and JSON
 * of a proxy's own may hold anything there; empty when it is not text or has nothing to see. */
export function visibleReason(reason: unknown): string {
  if (typeof reason !== 'string') return ''
  const line = visibleLine(reason).trim()
  return line && reason.length > MAX_LINE ? `${line}…` : line
}

/** The same characters spelled out (U+202E as \u202e), for the raw view that shows what arrived. */
export function escapeInvisible(text: string): string {
  return text.replace(INVISIBLE, spellOut)
}

const spellOut = (char: string): string =>
  char.split('').map((unit) => `\\u${unit.charCodeAt(0).toString(16).padStart(4, '0')}`).join('')

// what DisplayName.SpellOutUnseen on the server covers. Too wide for log text, where an emoji holds
// U+FE0F and a no-break space is ordinary
const UNSEEN_IN_NAME = /(?! )[\p{Cc}\p{Cf}\p{Zl}\p{Zp}\p{Zs}\p{Default_Ignorable_Code_Point}\u2800]/gu

/** A name that has to match exactly, with everything spelled out that would make it read as another. */
export function spellOutName(name: string): string {
  return name.replace(UNSEEN_IN_NAME, spellOut)
}
