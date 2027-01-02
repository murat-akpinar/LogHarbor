import { readHealth } from '../lib/health'
import { api, messages } from './client'
import type {
  ApiKey,
  AuthStatus,
  CreatedApiKey,
  Health,
  LdapCertificate,
  LdapSettings,
  LdapTestResult,
  LoginMethod,
  RedactionSettings,
  UserRole,
} from '../types'

export function getApiKeys(): Promise<ApiKey[]> {
  return api.get<ApiKey[]>('/api/apikeys')
}

export function createApiKey(title: string): Promise<CreatedApiKey> {
  return api.post<CreatedApiKey>('/api/apikeys', { title })
}

export function revokeApiKey(id: number): Promise<void> {
  return api.delete<void>(`/api/apikeys/${id}`)
}

export const BACKUP_URL = '/api/admin/backup'

/** Fails with the reason when the server could not make a backup now. */
export function checkBackup(): Promise<unknown> {
  return api.get(`${BACKUP_URL}/check`)
}

export function getRedactionSettings(): Promise<RedactionSettings> {
  return api.get<RedactionSettings>('/api/settings/redaction')
}

export function saveRedactionSettings(properties: string[]): Promise<RedactionSettings> {
  return api.put<RedactionSettings>('/api/settings/redaction', { properties })
}

export async function getHealth(): Promise<Health> {
  const health = readHealth(await api.get<unknown>('/healthz'))
  if (!health) throw new Error(messages().unreadableAnswer)
  return health
}

export function getAuthStatus(): Promise<AuthStatus> {
  return api.get<AuthStatus>('/api/auth/status')
}

export function login(
  username: string,
  password: string,
  method: LoginMethod = 'standard',
): Promise<{ authenticated: boolean; username: string; role: UserRole; mustChangePassword: boolean }> {
  return api.post('/api/auth/login', { username, password, method })
}

export function getLdapSettings(): Promise<LdapSettings> {
  return api.get<LdapSettings>('/api/settings/ldap')
}

export function saveLdapSettings(settings: LdapSettings): Promise<LdapSettings> {
  return api.put<LdapSettings>('/api/settings/ldap', settings)
}

export function getLdapCertificates(): Promise<{ certificates: LdapCertificate[] }> {
  return api.get('/api/settings/ldap/certificate')
}

export function uploadLdapCertificate(file: File): Promise<{ certificates: LdapCertificate[] }> {
  return api.putFile('/api/settings/ldap/certificate', file)
}

export function deleteLdapCertificate(): Promise<void> {
  return api.delete<void>('/api/settings/ldap/certificate')
}

async function toBase64(file: File): Promise<string> {
  const bytes = new Uint8Array(await file.arrayBuffer())
  return btoa(Array.from(bytes, (byte) => String.fromCharCode(byte)).join(''))
}

/**
 * Asks the directory what it would say about these credentials, without creating a session.
 * Sends the settings on screen rather than the saved ones, so the button can be pressed while
 * still filling the card in. `certificate` is a CA certificate file that is not uploaded yet;
 * without one the server uses the one it has stored.
 */
export async function testLdap(
  username: string,
  password: string,
  settings: LdapSettings,
  certificate: File | null,
): Promise<LdapTestResult> {
  return api.post<LdapTestResult>('/api/settings/ldap/test', {
    username,
    password,
    settings,
    certificate: certificate ? await toBase64(certificate) : undefined,
  })
}

export function logout(): Promise<void> {
  return api.post<void>('/api/auth/logout', {})
}

export function changePassword(currentPassword: string, newPassword: string): Promise<void> {
  return api.post<void>('/api/auth/password', { currentPassword, newPassword })
}
