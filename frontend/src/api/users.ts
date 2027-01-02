import { api } from './client'
import type { User, UserRole } from '../types'

export interface CreateUserRequest {
  username: string
  password: string
  role: UserRole
}

export function getUsers(): Promise<User[]> {
  return api.get<User[]>('/api/users')
}

/** Only the list says where an account comes from; a created one is always local. */
export function createUser(request: CreateUserRequest): Promise<Omit<User, 'source'>> {
  return api.post<Omit<User, 'source'>>('/api/users', request)
}

export function deleteUser(id: number): Promise<void> {
  return api.delete<void>(`/api/users/${id}`)
}
