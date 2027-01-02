import { useMutation, useQuery } from '@tanstack/react-query'
import { createUser, deleteUser, getUsers } from '../api/users'
import type { CreateUserRequest } from '../api/users'
import type { User } from '../types'
import { useListChange } from './useListChange'

const USERS_KEY = ['users']

export function useUsers() {
  return useQuery({ queryKey: USERS_KEY, queryFn: getUsers })
}

export function useCreateUser() {
  const onMutate = useListChange<User>(USERS_KEY)
  return useMutation({
    mutationFn: (request: CreateUserRequest) => createUser(request),
    onMutate,
    onSuccess: (created, _, changeList) => changeList((users) => [...users, { ...created, source: 'local' }]),
  })
}

export function useDeleteUser() {
  const onMutate = useListChange<User>(USERS_KEY)
  return useMutation({
    mutationFn: (id: number) => deleteUser(id),
    onMutate,
    onSuccess: (_, id, changeList) => changeList((users) => users.filter((user) => user.id !== id)),
  })
}
