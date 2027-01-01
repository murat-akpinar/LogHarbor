import { useQuery } from '@tanstack/react-query'
import { getTraceEvents } from '../api/traces'

/** The logs of a trace in one fetch, at most the newest 1000, newest first. */
export function useTraceEvents(traceId: string | null | undefined) {
  return useQuery({
    queryKey: ['trace', traceId],
    queryFn: () => getTraceEvents(traceId!),
    enabled: Boolean(traceId),
  })
}
