import { useState } from 'react'
import type { FormEvent } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  getArchiveSegments,
  getArchiveSettings,
  getStorageForecast,
  saveArchiveSettings,
} from '../api/archive'
import { BACKUP_URL, checkBackup, getApiKeys, revokeApiKey } from '../api/settings'
import { API_KEYS_KEY, useCreateApiKey } from '../hooks/useApiKeys'
import { useListChange } from '../hooks/useListChange'
import { useAuthStatus, useIsAdmin, useLogout } from '../hooks/useAuth'
import {
  archiveLossQuestion,
  BYTES_PER_MB,
  ceilingMb,
  MIN_CEILING_BYTES,
  describeArchiveTimeline,
  describeStorageForecast,
} from '../lib/archive'
import { formatBytes } from '../lib/bytes'
import { formatTimestamp } from '../lib/dates'
import { formatFactor } from '../lib/duration'
import { displayName } from '../lib/serviceMap'
import { visibleLine } from '../lib/visibleText'
import type { ApiKey, ArchiveSettings, CreatedApiKey } from '../types'
import { ArchiveSegments } from '../components/ArchiveSegments'
import { PasswordForm } from '../components/PasswordForm'
import { Figure } from '../components/ui/Figure'
import { SectionBlock } from '../components/ui/SectionBlock'
import { Panel } from '../components/ui/Panel'
import { EmptyState, ErrorState, Skeleton } from '../components/ui/States'
import { HealthCard } from '../components/settings/HealthCard'
import { LdapCard } from '../components/settings/LdapCard'
import { UsersCard } from '../components/settings/UsersCard'
import { Tabs } from '../components/ui/Tabs'
import { RedactionCard } from '../components/settings/RedactionCard'
import { Input } from '../components/ui/Input'
import { Button } from '../components/ui/Button'
import { useI18n } from '../i18n'

const ARCHIVE_SETTINGS_KEY = ['archive-settings']
const ARCHIVE_SEGMENTS_KEY = ['archive-segments']
const STORAGE_FORECAST_KEY = ['storage-forecast']

const TH_CLASS = 'pb-2 pr-3 font-medium'
const TD_CLASS = 'py-2 pr-3'

function ApiKeysCard() {
  const { t, lang } = useI18n()
  const isAdmin = useIsAdmin()
  const onMutate = useListChange<ApiKey>(API_KEYS_KEY)
  const { data: keys, isLoading, error, refetch } = useQuery({ queryKey: API_KEYS_KEY, queryFn: getApiKeys })
  const [title, setTitle] = useState('')
  const [createdKey, setCreatedKey] = useState<CreatedApiKey | null>(null)

  const create = useCreateApiKey((created) => {
    setCreatedKey(created)
    setTitle('')
  })
  const revoke = useMutation({
    mutationFn: (id: number) => revokeApiKey(id),
    onMutate,
    onSuccess: (_, id, changeKeys) =>
      changeKeys((list) => list.map((key) => (key.id === id ? { ...key, isActive: false } : key))),
  })

  function handleCreate(event: FormEvent) {
    event.preventDefault()
    // the title is only a label for telling keys apart later, so an empty one still creates a key
    const fallback = `key-${new Date().toISOString().slice(0, 16).replace('T', ' ')}`
    create.mutate(title.trim() || fallback)
  }

  function handleRevoke(id: number, keyTitle: string) {
    if (window.confirm(t.settings.revokeConfirm(displayName(keyTitle)))) revoke.mutate(id)
  }

  return (
    <div>
      {isAdmin && (
        <form onSubmit={handleCreate} className="mb-4 flex max-w-3xl flex-wrap gap-2">
          <Input
            type="text"
            value={title}
            onChange={(event) => setTitle(event.target.value)}
            aria-label={t.settings.keyTitleLabel}
            placeholder={t.settings.keyTitlePlaceholder}
            mono
            className="min-w-56 flex-1"
          />
          <Button type="submit" variant="primary" disabled={create.isPending}>
            {t.settings.createKey}
          </Button>
        </form>
      )}

      {create.error && <p className="mb-3 text-xs wrap-anywhere text-level-error">{create.error.message}</p>}
      {revoke.error && <p className="mb-3 text-xs wrap-anywhere text-level-error">{revoke.error.message}</p>}

      {/* a warning tone, not an info tone: this is the one screen in the app where walking away
          without reading loses data for good */}
      {createdKey && (
        <div className="mb-3 rounded-lg border border-level-warning/25 bg-level-warning/10 p-3">
          <p className="mb-1 text-xs text-fg">{t.settings.copyTokenNotice}</p>
          <code className="block break-all font-mono text-xs text-fg">{createdKey.token}</code>
          <Button
            variant="ghost"
            onClick={() => {
              setCreatedKey(null)
              create.reset()
            }}
            className="mt-2"
          >
            {t.common.dismiss}
          </Button>
        </div>
      )}

      {isLoading && (
        <div className="space-y-3">
          <Skeleton className="h-5 w-1/2" />
          <Skeleton className="h-5 w-1/3" />
        </div>
      )}
      {error && <ErrorState message={error.message} onRetry={() => refetch()} />}
      {keys && keys.length === 0 && <EmptyState icon="settings" title={t.settings.noKeys} />}

      {keys && keys.length > 0 && (
        <table className="w-full text-sm">
          <thead>
            <tr className="border-b border-border text-left text-xs text-fg-muted">
              <th className={TH_CLASS}>{t.settings.colTitle}</th>
              <th className={TH_CLASS}>{t.settings.colCreated}</th>
              <th className={TH_CLASS}>{t.settings.colStatus}</th>
              <th />
            </tr>
          </thead>
          <tbody>
            {keys.map((key) => (
              <tr key={key.id} className="border-b border-border last:border-b-0">
                <td className={`${TD_CLASS} min-w-28 wrap-anywhere ${key.isActive ? 'text-fg' : 'text-fg-muted'}`}>
                  {visibleLine(key.title)}
                </td>
                <td className={`${TD_CLASS} text-xs text-fg-muted`}>{formatTimestamp(key.createdAt, lang)}</td>
                <td className={`${TD_CLASS} ${key.isActive ? 'text-fg' : 'text-fg-muted'}`}>
                  {key.isActive ? t.settings.active : t.settings.revoked}
                </td>
                {/* as tall as a row with the button; the text of the button ends where the lines do */}
                <td className="h-12 text-right">
                  {isAdmin && key.isActive && (
                    <Button
                      variant="danger"
                      onClick={() => handleRevoke(key.id, key.title)}
                      disabled={revoke.isPending}
                      className="-mr-3 whitespace-nowrap"
                    >
                      {t.settings.revoke}
                    </Button>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </div>
  )
}

interface ArchiveFormState {
  compressAfterDays: string
  hydrationKeepDays: string
  retentionDays: string
  /** Megabytes in the form; the API speaks bytes. "0" or "" disables the ceiling. */
  maxDatabaseMb: string
}

function toForm(settings: ArchiveSettings): ArchiveFormState {
  return {
    compressAfterDays: String(settings.compressAfterDays),
    hydrationKeepDays: String(settings.hydrationKeepDays),
    retentionDays: String(settings.retentionDays),
    maxDatabaseMb: String(ceilingMb(settings)),
  }
}

/** The stored settings with the edited fields put over them. */
function withEdits(stored: ArchiveSettings, edits: Partial<ArchiveFormState>): ArchiveSettings {
  const form = { ...toForm(stored), ...edits }
  return {
    compressAfterDays: Number(form.compressAfterDays),
    hydrationKeepDays: Number(form.hydrationKeepDays),
    retentionDays: Number(form.retentionDays),
    // the form shows whole megabytes; an untouched ceiling goes back as it was stored, unless the
    // server would refuse it: then what the form shows is sent
    maxDatabaseBytes: form.maxDatabaseMb === String(ceilingMb(stored))
      && stored.maxDatabaseBytes >= MIN_CEILING_BYTES
      ? stored.maxDatabaseBytes
      : Number(form.maxDatabaseMb) * BYTES_PER_MB,
  }
}

function ArchiveField({
  label,
  hint,
  unit,
  value,
  onChange,
  disabled,
}: {
  label: string
  hint?: string
  unit: string
  value: string
  onChange: (value: string) => void
  disabled: boolean
}) {
  return (
    <label className="flex items-start justify-between gap-4 text-sm text-fg">
      {/* the padding puts the first line level with the text in the field */}
      <span className="min-w-0 pt-2.25">
        {label}
        {hint && <span className="mt-0.5 block text-xs text-fg-muted">{hint}</span>}
      </span>
      <span className="flex shrink-0 items-center gap-2">
        <Input
          type="number"
          min={0}
          value={value}
          onChange={(event) => onChange(event.target.value)}
          disabled={disabled}
          className="w-24 text-right"
        />
        <span className="w-7 text-xs text-fg-muted">{unit}</span>
      </span>
    </label>
  )
}

function ArchiveCard() {
  const { t, lang } = useI18n()
  const isAdmin = useIsAdmin()
  const queryClient = useQueryClient()
  const { data: settings, error, refetch } = useQuery({ queryKey: ARCHIVE_SETTINGS_KEY, queryFn: getArchiveSettings })
  const segmentList = useQuery({ queryKey: ARCHIVE_SEGMENTS_KEY, queryFn: getArchiveSegments })
  const storageForecast = useQuery({ queryKey: STORAGE_FORECAST_KEY, queryFn: getStorageForecast })
  const segments = segmentList.data
  const forecast = storageForecast.data
  // only the edited fields: a save must not bring back old values of the others
  const [edits, setEdits] = useState<Partial<ArchiveFormState>>({})
  const form = settings && { ...toForm(settings), ...edits }

  const save = useMutation({
    /** Resolves to what the server stored: null is a refused confirmation. */
    mutationFn: async (sent: Partial<ArchiveFormState>): Promise<ArchiveSettings | null> => {
      let confirmed: string | null = null
      for (;;) {
        // read again: the values on screen can be old, and the one that deletes may be someone
        // else's. Once more after an answer: they can change while the question is open
        const stored = await getArchiveSettings()
        const next = withEdits(stored, sent)
        const question = archiveLossQuestion(stored, next, t.settings.archiveLoss)
        if (question === null || question === confirmed) return saveArchiveSettings(next)
        if (!window.confirm(question)) return null
        confirmed = question
      }
    },
    // a refusal keeps what was typed, so only a save drops the edits
    onSuccess: async (saved, sent) => {
      if (!saved) return
      // a read that started before the save would bring the old values back
      await queryClient.cancelQueries({ queryKey: ARCHIVE_SETTINGS_KEY })
      // the answer, not another read: if that one failed, the save would look as if it had too
      queryClient.setQueryData(ARCHIVE_SETTINGS_KEY, saved)
      // edited during the save: not saved yet
      setEdits((current) => Object.fromEntries(
        Object.entries(current).filter(([key, value]) => value !== sent[key as keyof ArchiveFormState]),
      ))
      // dropped, not only read again: it counts down to the old ceiling. Not awaited: the save is done
      void queryClient.resetQueries({ queryKey: STORAGE_FORECAST_KEY })
    },
  })

  function handleSave(event: FormEvent) {
    event.preventDefault()
    save.mutate(edits)
  }

  const totalSize = (segments ?? []).reduce((sum, segment) => sum + segment.sizeBytes, 0)
  const totalUncompressed = (segments ?? []).reduce((sum, segment) => sum + segment.uncompressedBytes, 0)
  const ratio = totalSize > 0 ? totalUncompressed / totalSize : undefined
  const timeline = form ? describeArchiveTimeline(form, t.settings.timeline) : null
  const trend = forecast ? describeStorageForecast(forecast, t.settings.forecast, lang) : null

  const failure = error && <ErrorState message={error.message} onRetry={() => void refetch()} />
  return (
    <div className="grid grid-cols-1 items-start gap-4 xl:grid-cols-2">
      <SettingsSection title={t.settings.archiving} index={0}>
        {failure && <div className={settings && 'mb-4'}>{failure}</div>}
        {!settings && !failure && <Skeleton className="h-88" />}
        {settings && (
          <form onSubmit={handleSave} className="flex flex-col gap-3">
            <ArchiveField
              label={t.settings.compressAfter}
              hint={t.settings.compressHint}
              unit={t.settings.days}
              value={form?.compressAfterDays ?? ''}
              onChange={(value) => setEdits((current) => ({ ...current, compressAfterDays: value }))}
              disabled={!isAdmin}
            />
            <ArchiveField
              label={t.settings.keepExtracted}
              unit={t.settings.days}
              value={form?.hydrationKeepDays ?? ''}
              onChange={(value) => setEdits((current) => ({ ...current, hydrationKeepDays: value }))}
              disabled={!isAdmin}
            />
            <ArchiveField
              label={t.settings.deleteArchives}
              unit={t.settings.days}
              value={form?.retentionDays ?? ''}
              onChange={(value) => setEdits((current) => ({ ...current, retentionDays: value }))}
              disabled={!isAdmin}
            />
            <ArchiveField
              label={t.settings.maxDatabase}
              hint={t.settings.maxDatabaseHint}
              unit={t.settings.megabytes}
              value={form?.maxDatabaseMb ?? ''}
              onChange={(value) => setEdits((current) => ({ ...current, maxDatabaseMb: value }))}
              disabled={!isAdmin}
            />
            {timeline && (
              <p className={`text-xs ${timeline.warning ? 'text-level-warning' : 'text-fg-muted'}`}>
                {timeline.text}
              </p>
            )}
            {storageForecast.isPending && <Skeleton className="h-4 w-3/5" />}
            {storageForecast.error && (
              <ErrorState
                message={t.settings.forecastFailed(storageForecast.error.message)}
                onRetry={() => void storageForecast.refetch()}
              />
            )}
            {trend && (
              <p className={`text-xs ${trend.warning ? 'text-level-warning' : 'text-fg-muted'}`}>
                {trend.text}
              </p>
            )}
            {isAdmin && (
              <div className="flex items-center gap-3">
                <Button type="submit" variant="primary" disabled={save.isPending} className="self-start">
                  {t.settings.saveArchive}
                </Button>
                {save.data && Object.keys(edits).length === 0 && <span className="text-xs text-accent">{t.settings.saved}</span>}
              </div>
            )}
            {save.error && <p className="text-xs wrap-anywhere text-level-error">{save.error.message}</p>}
          </form>
        )}
      </SettingsSection>

      <SectionBlock
        title={t.settings.archivedDays}
        meta={segments?.length.toLocaleString(lang) ?? '—'}
        index={1}
      >
        <dl className="mb-2 grid grid-cols-2 gap-2">
          <Figure
            label={t.settings.compressedSize}
            isPending={segmentList.isPending}
            value={segments ? formatBytes(totalSize, lang) : '—'}
          />
          <Figure
            label={t.settings.compressionRatio}
            isPending={segmentList.isPending}
            value={ratio ? formatFactor(ratio, lang) : '—'}
          />
        </dl>
        <Panel className="flex flex-col gap-3 p-4">
          {segmentList.error && (
            <ErrorState message={segmentList.error.message} onRetry={() => void segmentList.refetch()} />
          )}
          {segments && <ArchiveSegments segments={segments} canExtract={isAdmin} />}
          {segmentList.isPending && <Skeleton className="h-5 w-2/5" />}
        </Panel>
      </SectionBlock>
    </div>
  )
}

function startDownload() {
  const link = document.createElement('a')
  link.href = BACKUP_URL
  link.download = ''
  link.click()
}

/** The browser saves the backup by itself, because it can be many GB, but it does not say why the
 * server refused one. So the page asks first whether one can start. */
function BackupCard() {
  const { t } = useI18n()
  const check = useMutation({ mutationFn: checkBackup, onSuccess: startDownload })

  return (
    <div className="flex flex-wrap items-center justify-between gap-3">
      <p className="min-w-0 max-w-3xl text-sm leading-relaxed text-fg-muted">{t.settings.backupHint}</p>
      {/* `download` keeps this page open if the server refuses after all */}
      <a
        href={BACKUP_URL}
        download
        onClick={(event) => {
          event.preventDefault()
          if (!check.isPending) check.mutate()
        }}
        className="shrink-0 rounded-lg border border-border-strong bg-surface px-3 py-1.5 text-sm font-medium text-fg transition-colors duration-150 hover:bg-surface-hover focus-visible:ring-2 focus-visible:ring-accent/40 focus-visible:outline-none"
      >
        {t.settings.downloadBackup}
      </a>
      {check.error && <ErrorState className="w-full" message={check.error.message} />}
    </div>
  )
}

function SettingsSection({
  title,
  index,
  children,
}: {
  title: string
  index?: number
  children: React.ReactNode
}) {
  return (
    <SectionBlock title={title} index={index}>
      <Panel className="p-4">{children}</Panel>
    </SectionBlock>
  )
}

const TAB_PARAM = 'tab'

export function SettingsPage() {
  const { t } = useI18n()
  const { data: authStatus } = useAuthStatus()
  const isAdmin = useIsAdmin()
  const logoutMutation = useLogout()
  const [searchParams, setSearchParams] = useSearchParams()

  // access holds the two admin-only cards, so a viewer is never offered the tab at all
  const tabs = [
    { id: 'server', label: t.settings.tabServer },
    { id: 'ingestion', label: t.settings.tabIngestion },
    { id: 'storage', label: t.settings.tabStorage },
    ...(isAdmin ? [{ id: 'access', label: t.settings.tabAccess }] : []),
    ...(authStatus?.authRequired && authStatus.authenticated
      ? [{ id: 'account', label: t.settings.tabAccount }]
      : []),
  ]
  // a link to a tab this account cannot open falls back to the first one rather than 404ing
  const requested = searchParams.get(TAB_PARAM) ?? ''
  const active = tabs.some((tab) => tab.id === requested) ? requested : tabs[0].id

  return (
    <div className="flex h-full flex-col gap-4 overflow-y-auto p-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-lg font-semibold text-fg">{t.settings.title}</h1>
        {authStatus?.authRequired && (
          <div className="flex items-center gap-3">
            <span className="text-xs text-fg-muted">
              {t.settings.signedInAs(displayName(authStatus.username ?? ''), authStatus.role ?? '')}
            </span>
            <Button variant="secondary" onClick={() => logoutMutation.mutate()}>
              {t.settings.signOut}
            </Button>
          </div>
        )}
      </div>

      <Tabs
        name="settings"
        tabs={tabs}
        active={active}
        // replace, not push: flipping through tabs should not fill the back button
        onChange={(id) => setSearchParams({ [TAB_PARAM]: id }, { replace: true })}
      />

      <div
        role="tabpanel"
        id={`settings-panel-${active}`}
        aria-labelledby={`settings-tab-${active}`}
        className="flex flex-col gap-4"
      >
        {active === 'server' && (
          <>
            <SectionBlock title={t.settings.health} index={0}>
              <HealthCard />
            </SectionBlock>
            {isAdmin && (
              <SettingsSection title={t.settings.backup} index={1}>
                <BackupCard />
              </SettingsSection>
            )}
          </>
        )}

        {active === 'ingestion' && (
          <>
            <SettingsSection title={t.settings.apiKeys} index={0}>
              <ApiKeysCard />
            </SettingsSection>
            <SettingsSection title={t.settings.redaction} index={1}>
              <RedactionCard />
            </SettingsSection>
            {/* one click from the key, which is where somebody realises they need the snippet */}
            <SectionBlock title={t.send.title} index={2}>
              <Panel className="flex flex-wrap items-center justify-between gap-3 p-4">
                <p className="min-w-0 max-w-3xl text-sm leading-relaxed text-fg-muted">{t.settings.sendHint}</p>
                <Link
                  to="/send"
                  className="shrink-0 rounded-lg border border-accent/40 bg-accent/10 px-3 py-1.5 text-sm font-medium text-accent transition-all duration-200 hover:bg-accent/20"
                >
                  {t.send.title} →
                </Link>
              </Panel>
            </SectionBlock>
          </>
        )}

        {active === 'storage' && (
          <ArchiveCard />
        )}

        {active === 'access' && isAdmin && (
          <>
            <SettingsSection title={t.settings.users} index={0}>
              <UsersCard />
            </SettingsSection>
            <SettingsSection title={t.settings.ldapTitle} index={1}>
              <LdapCard />
            </SettingsSection>
          </>
        )}

        {active === 'account' && (
          <SettingsSection title={t.settings.password} index={0}>
            {authStatus?.source === 'local' && (
              <div className="max-w-sm">
                <PasswordForm submitLabel={t.settings.changePassword} />
              </div>
            )}
            {authStatus?.source === 'ldap' && (
              <p className="text-sm text-fg-muted">{t.settings.passwordInDirectory}</p>
            )}
          </SettingsSection>
        )}
      </div>
    </div>
  )
}
