// not in TypeScript's own library yet
declare global {
  interface JSON {
    rawJSON?(text: string): unknown
  }
}

const INTEGER = /^-?\d+$/

/**
 * JSON.parse for a sender's data: an integer a double would round arrives as a bigint, because an
 * id that is off by one names somebody else. A browser that does not hand over the source text
 * still rounds it.
 */
export function parseJson(text: string): unknown {
  return JSON.parse(text, (_key, value: unknown, context?: { source?: string }) => {
    const source = context?.source
    // an integer too large even for a double stays Infinity, which has no filter (hasLiteral)
    return typeof value === 'number' && Number.isFinite(value) && !Number.isSafeInteger(value) &&
      source !== undefined && INTEGER.test(source)
      ? BigInt(source)
      : value
  })
}

/** JSON.stringify for what parseJson returned: on its own it throws on a bigint. */
export function stringifyJson(value: unknown): string {
  return JSON.stringify(value, (_key, item: unknown) =>
    typeof item === 'bigint' ? (JSON.rawJSON?.(String(item)) ?? String(item)) : item,
  )
}
