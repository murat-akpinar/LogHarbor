/**
 * What to save when the API takes only whole objects: `current`, as the server holds it now, with
 * the fields the reader edited taken from `request`. Sending all of `request` would undo what
 * someone else changed since the form was opened. Without a `current` (a new object, or one deleted
 * meanwhile, which the server then refuses) it is `request` itself.
 */
export function applyEdits<T extends object>(request: T, edits: Partial<T>, current: T = request): T {
  const merged = { ...current }
  for (const key of Object.keys(edits) as (keyof T)[]) merged[key] = request[key]
  return merged
}
