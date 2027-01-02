import { useMutation } from '@tanstack/react-query'
import { createApiKey } from '../api/settings'
import type { ApiKey, CreatedApiKey } from '../types'
import { useListChange } from './useListChange'

export const API_KEYS_KEY = ['apikeys']

/** `onCreated` gets the token, which the server gives only this once. */
export function useCreateApiKey(onCreated: (created: CreatedApiKey) => void) {
  const onMutate = useListChange<ApiKey>(API_KEYS_KEY)
  return useMutation({
    mutationFn: (title: string) => createApiKey(title),
    onMutate,
    // the answer holds the token: gone with the page that shows it, not minutes later
    gcTime: 0,
    onSuccess: (created, _, changeKeys) => {
      onCreated(created)
      // field by field: the answer also holds the token, which must not stay in the cache
      const key = { id: created.id, title: created.title, createdAt: created.createdAt, isActive: true }
      return changeKeys((list) => [...list.filter(({ id }) => id !== key.id), key])
    },
  })
}
