import { useQuery } from '@tanstack/react-query'
import { getHealth } from '../api/settings'

export const HEALTH_POLL_MS = 30_000

/**
 * What the server says about itself, including how many events it holds in total.
 *
 * Shared rather than inlined per page so the key stays one key: Settings shows the figure and
 * Events asks it a yes/no question — whether this is a first run with nothing ingested yet —
 * and two spellings of the same query would fetch it twice.
 *
 * Only Settings polls: the server counts every event for each answer. Without a first answer it waits
 * for the retry button, because asking again would take the error off the screen each time.
 */
export function useHealth(pollMs?: number) {
  return useQuery({
    queryKey: ['health'],
    queryFn: getHealth,
    refetchInterval: (query) => (pollMs && query.state.data ? pollMs : false),
  })
}
