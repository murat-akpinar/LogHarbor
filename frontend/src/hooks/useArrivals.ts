import { useState } from 'react'
import type { TrafficRequest } from '../types'

const NONE: TrafficRequest[] = []

/**
 * The requests that were not in the list before this one.
 *
 * `scope` names what the list is a list of (application, range, live). The first list of a scope
 * is where it starts, not an arrival: choosing another application would otherwise set every
 * request it already had moving. Pass undefined while the list on screen is still the last one's.
 */
export function useArrivals(recent: TrafficRequest[] | undefined, scope: string): TrafficRequest[] {
  const [seen, setSeen] = useState<{ scope: string; recent: TrafficRequest[]; arrived: TrafficRequest[] } | null>(null)

  if (recent && (seen?.recent !== recent || seen.scope !== scope)) {
    const known = seen?.scope === scope ? new Set(seen.recent.map((request) => request.traceId)) : null
    setSeen({
      scope,
      recent,
      arrived: known ? recent.filter((request) => !known.has(request.traceId)) : NONE,
    })
  }
  return seen?.scope === scope ? seen.arrived : NONE
}
