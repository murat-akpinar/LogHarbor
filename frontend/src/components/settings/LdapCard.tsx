import { useId, useState } from 'react'
import type { FormEvent } from 'react'
import { hashKey, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { fieldErrors } from '../../api/client'
import { getLdapSettings, saveLdapSettings, testLdap } from '../../api/settings'
import { useI18n } from '../../i18n'
import { useIsAdmin } from '../../hooks/useAuth'
import { watchEntry } from '../../hooks/useListChange'
import type { LdapSettings } from '../../types'
import { Button } from '../ui/Button'
import { Input } from '../ui/Input'
import { Select } from '../ui/Select'
import { ErrorState, Skeleton } from '../ui/States'
import { LdapCertificate } from './LdapCertificate'
import { LdapTestOutcome } from './LdapTestOutcome'

const LDAP_SETTINGS_KEY = ['settings', 'ldap']
const HOST_HINT_ID = 'ldap-host-hint'
const SPARES_HINT_ID = 'ldap-spares-hint'

/** What the server calls the three server fields when it refuses one. */
const HOST_FIELDS = ['host', 'spareHosts[0]', 'spareHosts[1]']

const hostsOf = ({ host, spareHosts }: LdapSettings): string[] => [host, spareHosts[0] ?? '', spareHosts[1] ?? '']

/** Ports that go with each choice, so switching the mode does not leave the wrong one behind. */
const DEFAULT_PORT: Record<LdapSettings['security'], number> = {
  ldaps: 636,
  starttls: 389,
  none: 389,
}

function Field({
  label,
  hint,
  value,
  onChange,
  disabled,
  placeholder,
  type = 'text',
  describedBy,
  error,
}: {
  label: string
  hint?: string
  value: string
  onChange: (value: string) => void
  disabled: boolean
  placeholder?: string
  type?: string
  describedBy?: string
  error?: string
}) {
  const errorId = useId()
  return (
    <div>
      <label className="block">
        <span className="mb-1 block text-xs font-medium text-fg-muted">
          {label}
          {hint && <span className="ml-1 font-normal text-fg-subtle">{hint}</span>}
        </span>
        <Input
          type={type}
          value={value}
          placeholder={placeholder}
          onChange={(event) => onChange(event.target.value)}
          disabled={disabled}
          aria-describedby={[describedBy, error && errorId].filter(Boolean).join(' ') || undefined}
          aria-invalid={error ? true : undefined}
          className="w-full aria-invalid:border-level-error"
        />
      </label>
      {error && <p id={errorId} className="mt-1 text-xs wrap-anywhere text-level-error">{error}</p>}
    </div>
  )
}

function Toggle({
  label,
  hint,
  checked,
  onChange,
  disabled,
}: {
  label: string
  hint?: string
  checked: boolean
  onChange: (value: boolean) => void
  disabled: boolean
}) {
  return (
    <label className="flex items-start gap-2 text-sm text-fg">
      <input
        type="checkbox"
        checked={checked}
        onChange={(event) => onChange(event.target.checked)}
        disabled={disabled}
        className="mt-0.5 accent-accent"
      />
      <span>
        {label}
        {hint && <span className="block text-xs text-fg-muted">{hint}</span>}
      </span>
    </label>
  )
}

/** The edits a save did not include: made, or made again, after it was sent. */
function editedSince(sent: LdapSettings, draft: Partial<LdapSettings>): Partial<LdapSettings> {
  return Object.fromEntries(
    Object.entries(draft).filter(([key, value]) => value !== sent[key as keyof LdapSettings]),
  )
}

/**
 * Directory sign-in configuration, and the button that says whether it works. The test button is
 * the point of the card: a wrong base DN, a group spelled differently in this domain or an
 * untrusted certificate are invisible until someone tries to sign in, and then they are a 401
 * with no reason attached.
 */
export function LdapCard() {
  const { t } = useI18n()
  const isAdmin = useIsAdmin()
  const queryClient = useQueryClient()
  const { data: settings, error, refetch } = useQuery({ queryKey: LDAP_SETTINGS_KEY, queryFn: getLdapSettings })
  // only the edited fields: a read in the background keeps them, and a save, which sends every
  // field, does not bring back old values of the others
  const [draft, setDraft] = useState<Partial<LdapSettings>>({})
  const form = settings && { ...settings, ...draft }
  const dirty = Object.keys(draft).length > 0
  const [certificateFile, setCertificateFile] = useState<File | null>(null)
  // counts uploads and deletions: a Test without a chosen file used what was stored before them
  const [storedVersion, setStoredVersion] = useState(0)
  const [probeUser, setProbeUser] = useState('')
  const [probePassword, setProbePassword] = useState('')

  const save = useMutation({
    mutationFn: saveLdapSettings,
    onMutate: () => watchEntry(queryClient, LDAP_SETTINGS_KEY),
    onSuccess: async (saved, sent, isSameEntry) => {
      // a read that started before the save would bring the old values back
      await queryClient.cancelQueries({ queryKey: LDAP_SETTINGS_KEY })
      // the answer, not another read: if that one failed, the save would look as if it had too
      const isShown = isSameEntry()
      if (isShown) queryClient.setQueryData(LDAP_SETTINGS_KEY, saved)
      setDraft((current) => editedSince(sent, current))
      // enabling it turns authentication on for the whole server, which auth status reports.
      // Not awaited: the save is done
      void queryClient.invalidateQueries({
        predicate: (query) => !isShown || query.queryHash !== hashKey(LDAP_SETTINGS_KEY),
      })
    },
  })

  const insecure = form?.security === 'none'

  // settings by value: saving reloads them as a new object without changing what was tested
  const probeInputs = [probeUser, probePassword, JSON.stringify(form), certificateFile, storedVersion]
  const probe = useMutation({
    mutationFn: (_inputs: typeof probeInputs) =>
      testLdap(probeUser, probePassword, form!, insecure ? null : certificateFile),
  })
  // an answer, late ones included, is shown only next to the inputs it was given for
  const probeIsCurrent = probeInputs.every((input, index) => input === probe.variables?.[index])
  const probing = probe.isPending && probeIsCurrent

  // gone once one of the three is edited: a name may be refused only because of another
  const saveErrors = form && save.variables && String(hostsOf(save.variables)) === String(hostsOf(form))
    ? fieldErrors(save.error) : {}
  const hostErrors = { ...saveErrors, ...(probeIsCurrent ? fieldErrors(probe.error) : {}) }

  /** Beside the button that was pressed; the server fields, which may be off screen, say their own. */
  function summaryOf(error: Error): string {
    const others = Object.entries(fieldErrors(error)).filter(([field]) => !HOST_FIELDS.includes(field))
    const aboutHosts = Object.keys(fieldErrors(error)).length > others.length
    return aboutHosts
      ? [t.settings.ldapCheckServers, ...new Set(others.map(([, reason]) => reason))].join(' ')
      : error.message
  }

  function edit(changes: Partial<LdapSettings>) {
    setDraft((current) => ({ ...current, ...changes }))
  }

  function set<K extends keyof LdapSettings>(key: K, value: LdapSettings[K]) {
    edit({ [key]: value })
  }

  function handleSave(event: FormEvent) {
    event.preventDefault()
    if (form) save.mutate(form)
  }

  const failure = error && <ErrorState message={error.message} onRetry={() => void refetch()} />
  if (!form) {
    return failure ?? <Skeleton className="h-168" />
  }

  const locked = !isAdmin
  const hosts = hostsOf(form)

  function setSpare(index: number, value: string) {
    set('spareHosts', hosts.slice(1).map((host, at) => (at === index ? value : host)))
  }

  return (
    <div className={isAdmin ? 'grid grid-cols-1 items-start gap-x-10 gap-y-4 xl:grid-cols-[3fr_2fr]' : ''}>
      {failure && <div className="col-span-full">{failure}</div>}
      <form onSubmit={handleSave} className="flex min-w-0 flex-col gap-3">
        <Toggle
          label={t.settings.ldapEnable}
          hint={t.settings.ldapEnableHint}
          checked={form.enabled}
          onChange={(value) => set('enabled', value)}
          disabled={locked}
        />

        <div className="grid gap-3 sm:grid-cols-[1fr_8rem]">
          <div>
            <Field
              label={t.settings.ldapHost}
              value={form.host}
              onChange={(value) => set('host', value)}
              disabled={locked}
              placeholder="dc01.corp.example"
              describedBy={insecure ? undefined : HOST_HINT_ID}
              error={hostErrors.host}
            />
            {!insecure && (
              <p id={HOST_HINT_ID} className="mt-1 text-xs text-fg-muted">
                {t.settings.ldapHostHint}
              </p>
            )}
          </div>
          <Field
            label={t.settings.ldapPort}
            type="number"
            value={String(form.port)}
            onChange={(value) => set('port', Number(value))}
            disabled={locked}
          />
        </div>

        <div>
          <div className="grid gap-3 sm:grid-cols-2">
            {[t.settings.ldapSecondHost, t.settings.ldapThirdHost].map((label, index) => (
              <Field
                key={label}
                label={label}
                hint={t.settings.ldapSpareOptional}
                value={hosts[index + 1]}
                onChange={(value) => setSpare(index, value)}
                disabled={locked}
                placeholder={`dc0${index + 2}.corp.example`}
                describedBy={SPARES_HINT_ID}
                error={hostErrors[HOST_FIELDS[index + 1]]}
              />
            ))}
          </div>
          <p id={SPARES_HINT_ID} className="mt-1 text-xs text-fg-muted">
            {t.settings.ldapSparesHint}
            {!insecure && ` ${t.settings.ldapSparesCertificateHint}`}
          </p>
        </div>

        <label className="block">
          <span className="mb-1 block text-xs font-medium text-fg-muted">{t.settings.ldapSecurity}</span>
          <Select
            value={form.security}
            disabled={locked}
            onChange={(event) => {
              const security = event.target.value as LdapSettings['security']
              edit({ security, port: DEFAULT_PORT[security] })
            }}
            className="w-full"
          >
            <option value="ldaps">{t.settings.ldapSecurityLdaps}</option>
            <option value="starttls">{t.settings.ldapSecurityStartTls}</option>
            <option value="none">{t.settings.ldapSecurityNone}</option>
          </Select>
        </label>
        {insecure && <p className="text-xs text-level-warning">{t.settings.ldapInsecureWarning}</p>}

        <Field
          label={t.settings.ldapBaseDn}
          value={form.baseDn}
          onChange={(value) => set('baseDn', value)}
          disabled={locked}
          placeholder="dc=corp,dc=example"
        />
        <Field
          label={t.settings.ldapUpnSuffix}
          hint={t.settings.ldapUpnSuffixHint}
          value={form.upnSuffix}
          onChange={(value) => set('upnSuffix', value)}
          disabled={locked}
          placeholder="corp.example"
        />
        <Field
          label={t.settings.ldapUserDnPattern}
          hint={t.settings.ldapUserDnPatternHint}
          value={form.userDnPattern}
          onChange={(value) => set('userDnPattern', value)}
          disabled={locked}
          placeholder="uid={0},ou=users,dc=corp,dc=example"
        />

        <div className="grid gap-3 sm:grid-cols-2">
          <Field
            label={t.settings.ldapAdminGroup}
            value={form.adminGroup}
            onChange={(value) => set('adminGroup', value)}
            disabled={locked}
          />
          <Field
            label={t.settings.ldapViewerGroup}
            value={form.viewerGroup}
            onChange={(value) => set('viewerGroup', value)}
            disabled={locked}
          />
        </div>

        <Toggle
          label={t.settings.ldapNestedGroups}
          hint={t.settings.ldapNestedGroupsHint}
          checked={form.nestedGroups}
          onChange={(value) => set('nestedGroups', value)}
          disabled={locked}
        />
        <Toggle
          label={t.settings.ldapAllowInvalidCertificate}
          hint={t.settings.ldapAllowInvalidCertificateHint}
          checked={form.allowInvalidCertificate}
          onChange={(value) => set('allowInvalidCertificate', value)}
          disabled={locked || insecure}
        />

        <p className="text-xs wrap-anywhere text-fg-muted">
          {form.enabled
            ? t.settings.ldapSummary(
                hosts.filter((host, index) => index === 0 || host.trim()).map((host) => `${host}:${form.port}`).join(', '),
                form.adminGroup, form.viewerGroup)
            : t.settings.ldapSummaryDisabled}
        </p>

        {isAdmin && (
          <div className="flex items-center gap-3">
            <Button type="submit" variant="primary" disabled={save.isPending} className="self-start">
              {t.settings.ldapSave}
            </Button>
            {save.isSuccess && !dirty && <span className="text-xs text-accent">{t.settings.saved}</span>}
          </div>
        )}
        {save.error && <p className="text-xs wrap-anywhere text-level-error">{summaryOf(save.error)}</p>}
      </form>

      {isAdmin && (
        <div className="flex min-w-0 flex-col gap-4 max-xl:border-t max-xl:border-border max-xl:pt-3">
          <LdapCertificate
            file={certificateFile}
            onFileChange={setCertificateFile}
            onStoredChange={() => setStoredVersion((version) => version + 1)}
            disabled={insecure}
          />

          <div className="border-t border-border pt-3">
            <p className="text-sm font-medium text-fg">{t.settings.ldapTestTitle}</p>
            <p className="mt-1 mb-3 text-xs text-fg-muted">{t.settings.ldapTestHint}</p>
            <div className="grid gap-3 sm:grid-cols-2">
              <Field
                label={t.settings.ldapTestUsername}
                value={probeUser}
                onChange={setProbeUser}
                disabled={false}
              />
              <Field
                label={t.settings.ldapTestPassword}
                type="password"
                value={probePassword}
                onChange={setProbePassword}
                disabled={false}
              />
            </div>
            <Button
              type="button"
              onClick={() => probe.mutate(probeInputs)}
              disabled={probing || probeUser.length === 0 || probePassword.length === 0}
              className="mt-3 self-start"
            >
              {probing ? t.settings.ldapTesting : t.settings.ldapTest}
            </Button>

            {probeIsCurrent && probe.error && <p className="mt-3 text-xs wrap-anywhere text-level-error">{summaryOf(probe.error)}</p>}
            {probeIsCurrent && probe.data && <LdapTestOutcome result={probe.data} insecure={insecure} />}
          </div>
        </div>
      )}
    </div>
  )
}
