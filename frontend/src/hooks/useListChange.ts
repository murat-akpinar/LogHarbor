import { useQueryClient } from '@tanstack/react-query'
import type { QueryClient } from '@tanstack/react-query'

/** Called when a request starts; says later whether its answer may still go into the cache. A change
 * of account drops every cached entry (forgetLoaded), and the entry of the next account is a new one:
 * the answer can hold what that account may not see. */
export function watchEntry(queryClient: QueryClient, queryKey: string[]): () => boolean {
  const find = () => queryClient.getQueryCache().find({ queryKey })
  const entry = find()
  return () => entry !== undefined && find() === entry
}

/** Returns what to call when the request starts (onMutate). That returns what puts the change the
 * server has made into the cached list, then reads the list again. Were it only read again, a read
 * that failed would leave the old list, as if the change had failed. */
export function useListChange<T>(queryKey: string[]) {
  const queryClient = useQueryClient()
  return () => {
    const isSameEntry = watchEntry(queryClient, queryKey)
    return async (change: (list: T[]) => T[]): Promise<void> => {
      await queryClient.cancelQueries({ queryKey })
      if (isSameEntry()) queryClient.setQueryData<T[]>(queryKey, (list) => list && change(list))
      // not awaited: the change is done, and retries would hold the form for seconds
      void queryClient.invalidateQueries({ queryKey })
    }
  }
}

/** The list with a created or changed item in it, by title as the server sorts it. */
export function withSaved<T extends { id: number; title: string }>(list: T[], saved: T): T[] {
  return [...list.filter(({ id }) => id !== saved.id), saved].sort((a, b) => (a.title < b.title ? -1 : 1))
}
