import { useState } from 'react'
import type { FormEvent } from 'react'
import { useCreateUser, useDeleteUser, useUsers } from '../../hooks/useUsers'
import { formatTimestamp } from '../../lib/dates'
import type { UserRole } from '../../types'
import { Input } from '../ui/Input'
import { Select } from '../ui/Select'
import { Button } from '../ui/Button'
import { ErrorState } from '../ui/States'
import { useI18n } from '../../i18n'
import { displayName } from '../../lib/serviceMap'
import { visibleLine } from '../../lib/visibleText'

const TH_CLASS = 'pb-2 font-medium max-lg:pr-2'
const TD_CLASS = 'py-2 text-fg max-lg:pr-2'

const ROLES: UserRole[] = ['viewer', 'admin']

export function UsersCard() {
  const { t, lang } = useI18n()
  const { data: users, isLoading, error, refetch } = useUsers()
  const createUser = useCreateUser()
  const deleteUser = useDeleteUser()
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [role, setRole] = useState<UserRole>('viewer')
  const [formError, setFormError] = useState<string | null>(null)

  async function handleCreate(event: FormEvent) {
    event.preventDefault()
    setFormError(null)
    try {
      await createUser.mutateAsync({ username: username.trim(), password, role })
      setUsername('')
      setPassword('')
      setRole('viewer')
    } catch (createError) {
      setFormError(createError instanceof Error ? createError.message : t.settings.couldNotCreateUser)
    }
  }

  function handleDelete(id: number, name: string) {
    if (window.confirm(t.settings.deleteUserConfirm(displayName(name)))) deleteUser.mutate(id)
  }

  return (
    <div>
      {/* above the form: under it, it would read as the answer to what was just submitted */}
      {error && <ErrorState className="mb-3" message={error.message} onRetry={() => void refetch()} />}
      <form onSubmit={handleCreate} className="mb-4 flex flex-wrap gap-2">
        <Input
          type="text"
          value={username}
          onChange={(event) => setUsername(event.target.value)}
          aria-label={t.settings.username}
          placeholder={t.settings.username}
          className="max-sm:w-full"
        />
        <Input
          type="password"
          value={password}
          onChange={(event) => setPassword(event.target.value)}
          aria-label={t.settings.password}
          placeholder={t.settings.password}
          className="max-sm:w-full"
        />
        <Select aria-label={t.settings.role} value={role} onChange={(event) => setRole(event.target.value as UserRole)}>
          {ROLES.map((option) => (
            <option key={option} value={option}>
              {option}
            </option>
          ))}
        </Select>
        <Button type="submit" variant="primary" disabled={createUser.isPending}>
          {t.settings.createUser}
        </Button>
      </form>

      {formError && <p className="mb-3 text-xs wrap-anywhere text-level-error">{formError}</p>}

      {isLoading && <p className="text-sm text-fg-muted">{t.common.loading}</p>}
      {users && users.length === 0 && <p className="text-sm text-fg-muted">{t.settings.noUsers}</p>}

      {users && users.length > 0 && (
        <table className="w-full text-sm">
          <thead>
            <tr className="border-b border-border text-left text-xs text-fg-muted">
              <th className={TH_CLASS}>{t.settings.username}</th>
              <th className={TH_CLASS}>{t.settings.role}</th>
              <th className={TH_CLASS}>{t.settings.colLastLogin}</th>
              <th className={TH_CLASS}>{t.settings.colCreated}</th>
              <th />
            </tr>
          </thead>
          <tbody>
            {users.map((user) => (
              <tr key={`${user.source}:${user.username}`} className="border-b border-border last:border-b-0">
                <td className={TD_CLASS}>
                  <span className="flex min-w-20 items-center gap-2 wrap-anywhere">
                    {visibleLine(user.username)}
                    {user.source === 'ldap' && (
                      <span
                        title={t.settings.directoryRowHint}
                        className="rounded border border-accent/30 bg-accent/12 px-1.5 py-0.5 text-[0.625rem] font-medium tracking-wide text-accent"
                      >
                        {t.settings.directoryBadge}
                      </span>
                    )}
                  </span>
                </td>
                <td className="py-2 text-fg-muted max-lg:pr-2">{user.role}</td>
                <td className="py-2 text-xs text-fg-muted max-lg:pr-2">
                  {user.lastLoginAt ? formatTimestamp(user.lastLoginAt, lang) : t.settings.neverSignedIn}
                </td>
                <td className="py-2 text-xs text-fg-muted max-lg:pr-2">{formatTimestamp(user.createdAt, lang)}</td>
                <td className="h-12 text-right">
                  {/* a directory row is a record of a sign-in, not an account: there is nothing
                      here to revoke, and deleting it would only forget when they last came in */}
                  {user.id !== null && (
                    <Button
                      variant="danger"
                      onClick={() => handleDelete(user.id!, user.username)}
                      disabled={deleteUser.isPending}
                      className="-mr-3"
                    >
                      {t.common.delete}
                    </Button>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {deleteUser.error && <p className="mt-2 text-xs wrap-anywhere text-level-error">{deleteUser.error.message}</p>}
    </div>
  )
}

/** One titled area inside a tab, in the app's plate-and-well language: the tab already says
 *  which part of settings this is, so the heading only has to name the area itself. */
