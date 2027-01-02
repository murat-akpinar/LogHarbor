import { useId, useState } from 'react'
import type { ComponentPropsWithoutRef, FormEvent } from 'react'
import { RateLimitedError, UnauthorizedError } from '../api/client'
import { useChangePassword } from '../hooks/useAuth'
import { useI18n } from '../i18n'
import type { Messages } from '../i18n/en'
import { Button } from './ui/Button'
import { Field } from './ui/Field'

/** AuthEndpoints.MinPasswordLength. The server checks it too; here it is known in the reader's language. */
const MIN_PASSWORD_LENGTH = 8

type PasswordField = 'current' | 'new' | 'confirm'

/** Without a field it is about the attempt, not about something typed. */
interface Problem {
  field?: PasswordField
  message: string
}

function findProblem(values: Record<PasswordField, string>, t: Messages['login']): Problem | null {
  if (!values.current) return { field: 'current', message: t.currentPasswordWrong }
  if (values.new.length < MIN_PASSWORD_LENGTH) {
    return { field: 'new', message: t.passwordTooShort(MIN_PASSWORD_LENGTH) }
  }
  if (values.new === values.current) return { field: 'new', message: t.passwordUnchanged }
  if (values.new !== values.confirm) return { field: 'confirm', message: t.passwordMismatch }
  return null
}

function explainFailure(error: unknown, t: Messages['login']): Problem {
  // a session that is gone answers 401 too, and then the login gate takes this form away
  if (error instanceof UnauthorizedError) return { field: 'current', message: t.currentPasswordWrong }
  if (error instanceof RateLimitedError) return { message: t.tooManyAttempts }
  return { message: error instanceof Error ? error.message : t.passwordChangeFailed }
}

const EMPTY: Record<PasswordField, string> = { current: '', new: '', confirm: '' }

/** Changes the password of the signed-in local account: behind the login gate while the seeded
 *  one is still set, and in Settings. What is typed lives in this component and goes with it. */
export function PasswordForm({ submitLabel, autoFocus = false }: { submitLabel: string; autoFocus?: boolean }) {
  const { t } = useI18n()
  const changePassword = useChangePassword()
  const problemId = useId()
  const [values, setValues] = useState(EMPTY)
  const [phase, setPhase] = useState<'typing' | 'saving' | 'saved'>('typing')
  const [problem, setProblem] = useState<Problem | null>(null)

  async function handleSubmit(event: FormEvent) {
    event.preventDefault()
    if (phase === 'saving') return
    const found = findProblem(values, t.login)
    setProblem(found)
    setPhase(found ? 'typing' : 'saving')
    if (found) return
    try {
      await changePassword(values.current, values.new)
      setValues(EMPTY)
      setPhase('saved')
    } catch (error) {
      setProblem(explainFailure(error, t.login))
      setPhase('typing')
    }
  }

  const fieldProps = (field: PasswordField): Omit<ComponentPropsWithoutRef<typeof Field>, 'label'> => ({
    type: 'password',
    value: values[field],
    onChange: (event) => setValues((current) => ({ ...current, [field]: event.target.value })),
    autoComplete: field === 'current' ? 'current-password' : 'new-password',
    'aria-invalid': problem?.field === field,
    'aria-describedby': problem?.field === field ? problemId : undefined,
  })

  return (
    <form onSubmit={handleSubmit}>
      <Field label={t.login.currentPassword} autoFocus={autoFocus} {...fieldProps('current')} />
      <Field label={t.login.newPassword} {...fieldProps('new')} />
      <Field label={t.login.confirmNewPassword} {...fieldProps('confirm')} />
      <Button type="submit" variant="primary" disabled={phase === 'saving'} className="mt-1 w-full py-2">
        {phase === 'saving' ? t.login.saving : submitLabel}
      </Button>
      {problem && (
        <p id={problemId} role="alert" className="mt-3 text-xs wrap-anywhere text-level-error">{problem.message}</p>
      )}
      {/* always there: a screen reader announces a change inside a status, not a status that appears */}
      <p role="status" className={phase === 'saved' ? 'mt-3 text-xs text-fg' : undefined}>
        {phase === 'saved' && t.login.passwordChanged}
      </p>
    </form>
  )
}
