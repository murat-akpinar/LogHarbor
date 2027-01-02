import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { createUser, deleteUser, getUsers } from '../api/users'
import type { CreateUserRequest } from '../api/users'
import type { User } from '../types'

const USERS_KEY = ['users']

export function useUsers() {
  return useQuery({ queryKey: USERS_KEY, queryFn: getUsers })
}

/** Puts a change the server has made into the list, then reads the list again. Were it only read
 * again, a read that failed would leave the old list, as if the change had failed. */
function useListChange() {
  const queryClient = useQueryClient()
  return async (change: (users: User[]) => User[]) => {
    await queryClient.cancelQueries({ queryKey: USERS_KEY })
    queryClient.setQueryData<User[]>(USERS_KEY, (users) => users && change(users))
    // not awaited: the change is done, and retries would hold the form for seconds
    void queryClient.invalidateQueries({ queryKey: USERS_KEY })
  }
}

export function useCreateUser() {
  const changeList = useListChange()
  return useMutation({
    mutationFn: (request: CreateUserRequest) => createUser(request),
    onSuccess: (created) => changeList((users) => [...users, { ...created, source: 'local' }]),
  })
}

export function useDeleteUser() {
  const changeList = useListChange()
  return useMutation({
    mutationFn: (id: number) => deleteUser(id),
    onSuccess: (_, id) => changeList((users) => users.filter((user) => user.id !== id)),
  })
}
