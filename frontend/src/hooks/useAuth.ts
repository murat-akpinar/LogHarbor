import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import type { QueryClient } from '@tanstack/react-query'
import { changePassword, getAuthStatus, login, logout } from '../api/settings'
import type { LoginMethod } from '../types'

export const AUTH_KEY = ['auth', 'status']

export function useAuthStatus() {
  return useQuery({ queryKey: AUTH_KEY, queryFn: getAuthStatus, retry: false })
}

/** Drops what an account loaded: the next one may not be allowed to see it. */
export function forgetLoaded(queryClient: QueryClient) {
  queryClient.removeQueries({ predicate: (query) => query.queryKey[0] !== AUTH_KEY[0] })
}

export function useLogin() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({
      username,
      password,
      method,
    }: {
      username: string
      password: string
      method?: LoginMethod
    }) => login(username, password, method),
    // a fresh session changes what every other query may read, so nothing loaded is kept, not even
    // until the new answer is in
    onSuccess: () => {
      forgetLoaded(queryClient)
      return queryClient.invalidateQueries()
    },
  })
}

export function useChangePassword() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ currentPassword, newPassword }: { currentPassword: string; newPassword: string }) =>
      changePassword(currentPassword, newPassword),
    // clears mustChangePassword, which is what the rest of the app is gated on
    onSuccess: () => queryClient.invalidateQueries(),
  })
}

export function useLogout() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: logout,
    onSuccess: () => queryClient.invalidateQueries(),
    // the button is a bare icon in the bar on every page: there is no line beside it to fill
    onError: (error) => window.alert(error.message),
  })
}

/** Viewers are read-only; while auth status is still loading, assume admin to avoid hiding controls that then flash back in. */
export function useIsAdmin(): boolean {
  const { data: status } = useAuthStatus()
  return !status || status.role === 'admin'
}
