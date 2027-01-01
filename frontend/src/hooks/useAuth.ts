import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { changePassword, getAuthStatus, login, logout } from '../api/settings'
import type { LoginMethod } from '../types'

export const AUTH_KEY = ['auth', 'status']

export function useAuthStatus() {
  return useQuery({ queryKey: AUTH_KEY, queryFn: getAuthStatus, retry: false })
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
    // a fresh session changes what every other query may read. What the last account loaded is
    // dropped, not refreshed: this one may not be allowed to see it even until the answer is in
    onSuccess: () => {
      queryClient.removeQueries({ predicate: (query) => query.queryKey[0] !== AUTH_KEY[0] })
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
  })
}

/** Viewers are read-only; while auth status is still loading, assume admin to avoid hiding controls that then flash back in. */
export function useIsAdmin(): boolean {
  const { data: status } = useAuthStatus()
  return !status || status.role === 'admin'
}
