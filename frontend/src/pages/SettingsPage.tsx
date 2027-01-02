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
import { HEALTH_POLL_MS, useHealth } from '../hooks/useHealth'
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
import { KeyValueList } from '../components/ui/KeyValueList'
import { SectionBlock } from '../components/ui/SectionBlock'
import { Panel } from '../components/ui/Panel'
import { EmptyState, ErrorState, Skeleton } from '../components/ui/States'
import { LdapCard } from '../components/settings/LdapCard'
import { UsersCard } from '../components/settings/UsersCard'
import { Tabs } from '../components/ui/Tabs'
import { RedactionCard } from '../components/settings/RedactionCard'
import { Input } from '../components/ui/Input'
import { Button } from '../components/ui/Button'
import { useI18n } from '../i18n'
import type { Messages } from '../i18n/en'

const ARCHIVE_SETTINGS_KEY = ['archive-settings']
const ARCHIVE_SEGMENTS_KEY = ['archive-segments']
const STORAGE_FORECAST_KEY = ['storage-forecast']

// one poll, and the 30 s a request may take (api/client.ts)
const HEALTH_MAX_AGE_MS = HEALTH_POLL_MS + 31_000

const TH_CLASS = 'pb-2 font-medium'
const TD_CLASS = 'py-2 text-fg'

/** What a 503 of /healthz says is wrong (HealthEndpoints.cs); empty when it does not say. */
function healthReason({ cause }: Error, t: Messages): string {
  const found = (cause ?? {}) as { writable?: unknown; roomForABatch?: unknown; lastWriteFailure?: unknown }
  const reasons = [
    found.writable === false && t.settings.healthNotWritable,
    found.roomForABatch === false && t.settings.healthDiskFull,
  ].filter(Boolean)
  // may be an old failure, so it is the reason only when there is no other
  if (reasons.length === 0 && found.lastWriteFailure) return t.settings.healthWriteFailed
  return reasons.join(' ')
}

function HealthCard() {
  const { t, lang } = useI18n()
  const { data: health, error, refetch, fetchStatus, failureCount, dataUpdatedAt } = useHealth(HEALTH_POLL_MS)
  // the numbers of the last answer stay, its "ok" does not: a server that is not answering would read as
  // healthy. An answer too old to come from the last poll is one from before the tab was hidden
  const isCurrent = !error && failureCount === 0 && fetchStatus !== 'paused'
    && Date.now() - dataUpdatedAt < HEALTH_MAX_AGE_MS

  return (
    <div className="flex flex-col gap-3">
      {error && <ErrorState message={healthReason(error, t) || error.message} onRetry={() => void refetch()} />}
      <KeyValueList
        items={[
          { label: t.settings.status, value: (isCurrent && health?.status) || '—' },
          { label: t.settings.events, value: health?.eventCount.toLocaleString(lang) ?? '—' },
          { label: t.settings.dbSize, value: health ? formatBytes(health.dbSizeBytes, lang) : '—' },
        ]}
      />
    </div>
  )
}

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
        <form onSubmit={handleCreate} className="mb-3 flex gap-2">
          <Input
            type="text"
            value={title}
            onChange={(event) => setTitle(event.target.value)}
            placeholder={t.settings.keyTitlePlaceholder}
            mono
            className="flex-1"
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
                <td className={TD_CLASS}>{visibleLine(key.title)}</td>
                <td className="py-2 text-xs text-fg-muted">{formatTimestamp(key.createdAt, lang)}</td>
                <td className="py-2">
                  <span className={key.isActive ? 'text-accent' : 'text-fg-muted'}>
                    {key.isActive ? t.settings.active : t.settings.revoked}
                  </span>
                </td>
                <td className="py-2 text-right">
                  {isAdmin && key.isActive && (
                    <Button variant="danger" onClick={() => handleRevoke(key.id, key.title)} disabled={revoke.isPending}>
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
    <label className="flex items-center justify-between gap-3 text-sm text-fg">
      <span>
        {label}
        {hint && <span className="ml-1 text-xs text-fg-muted">{hint}</span>}
      </span>
      <span className="flex items-center gap-2">
        <Input
          type="number"
          min={0}
          value={value}
          onChange={(event) => onChange(event.target.value)}
          disabled={disabled}
          className="w-24 text-right"
        />
        <span className="text-xs text-fg-muted">{unit}</span>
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
  if (!settings) return failure ?? <Skeleton className="h-44 max-w-md" />
  return (
    <div className="flex flex-col gap-4">
      {failure}
      <form onSubmit={handleSave} className="flex max-w-md flex-col gap-3">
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

      <dl className="grid grid-cols-3 gap-4 border-t border-border pt-3 text-sm">
        <div>
          <dt className="text-xs text-fg-muted">{t.settings.archivedDays}</dt>
          <dd className="tabular text-fg">{segments?.length ?? '—'}</dd>
        </div>
        <div>
          <dt className="text-xs text-fg-muted">{t.settings.compressedSize}</dt>
          <dd className="tabular text-fg">{segments ? formatBytes(totalSize, lang) : '—'}</dd>
        </div>
        <div>
          <dt className="text-xs text-fg-muted">{t.settings.compressionRatio}</dt>
          <dd className="tabular text-fg">{ratio ? formatFactor(ratio, lang) : '—'}</dd>
        </div>
      </dl>

      <div className="border-t border-border pt-3">
        {segments && <ArchiveSegments segments={segments} canExtract={isAdmin} />}
        {segmentList.isPending && <Skeleton className="h-5 w-2/5" />}
        {segmentList.error && (
          <ErrorState message={segmentList.error.message} onRetry={() => void segmentList.refetch()} />
        )}
      </div>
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
    <>
      <p className="mb-3 text-sm text-fg-muted">{t.settings.backupHint}</p>
      {/* `download` keeps this page open if the server refuses after all */}
      <a
        href={BACKUP_URL}
        download
        onClick={(event) => {
          event.preventDefault()
          if (!check.isPending) check.mutate()
        }}
        className="inline-block rounded-lg border border-border px-3 py-1.5 text-sm font-medium text-fg transition-colors duration-150 hover:bg-surface-hover"
      >
        {t.settings.downloadBackup}
      </a>
      {check.error && <ErrorState className="mt-3" message={check.error.message} />}
    </>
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
            <SettingsSection title={t.settings.health} index={0}>
              <HealthCard />
            </SettingsSection>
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
            <SectionBlock icon="events" title={t.send.title} index={2}>
              <Panel className="flex flex-wrap items-center justify-between gap-3 p-4">
                <p className="min-w-0 max-w-2xl text-sm leading-relaxed text-fg-muted">{t.send.lead}</p>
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
          <SettingsSection title={t.settings.archiving}>
            <ArchiveCard />
          </SettingsSection>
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
      </div>
    </div>
  )
}
