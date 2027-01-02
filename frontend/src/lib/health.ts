import type { Health } from '../types'

const numberIn = (value: unknown) => (typeof value === 'number' ? value : undefined)
const booleanIn = (value: unknown) => (typeof value === 'boolean' ? value : undefined)

/**
 * The health answer in a body of /healthz, null when it is none. A proxy in between may answer with
 * JSON of its own: a status that is not text would crash the page, and text in place of a figure would
 * reach it uncleaned.
 */
export function readHealth(body: unknown): Health | null {
  const found = (body ?? {}) as Record<keyof Health, unknown>
  if (typeof found.status !== 'string') return null
  const failedAt = found.lastWriteFailure
  return {
    status: found.status,
    eventCount: numberIn(found.eventCount),
    dbSizeBytes: numberIn(found.dbSizeBytes),
    freeDiskBytes: numberIn(found.freeDiskBytes),
    writable: booleanIn(found.writable),
    roomForABatch: booleanIn(found.roomForABatch),
    lastWriteFailure: typeof failedAt === 'string' && !Number.isNaN(Date.parse(failedAt)) ? failedAt : null,
  }
}
