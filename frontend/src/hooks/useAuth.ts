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

/** The password change that is on its way, if any. Its answer carries a new session cookie, which would
 *  sign somebody back in who had signed out meanwhile.
 *  ponytail: this tab only; a sign-out in another one would need navigator.locks, which needs HTTPS */
let changeUnderWay: Promise<unknown> = Promise.resolve()

/** Not a mutation: React Query would keep both passwords in its cache as the variables of one. */
export function useChangePassword() {
  const queryClient = useQueryClient()
  return async (currentPassword: string, newPassword: string): Promise<void> => {
    try {
      const change = changePassword(currentPassword, newPassword)
      // a sign-out waits for the answer, whatever it is; the form is what reports a failure
      changeUnderWay = Promise.allSettled([change])
      await change
    } catch (error) {
      // the refusal may mean that this is another session by now, one signed in through the directory
      void queryClient.invalidateQueries({ queryKey: AUTH_KEY }, { cancelRefetch: false })
      throw error
    }
    // clears mustChangePassword, which is what the rest of the app is gated on
    await queryClient.invalidateQueries()
  }
}

export function useLogout() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: async () => {
      await changeUnderWay
      return logout()
    },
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
