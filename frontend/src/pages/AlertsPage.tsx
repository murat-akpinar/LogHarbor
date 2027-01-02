import { useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import type { AlertRule } from '../types'
import { getAlerts } from '../api/alerts'
import type { AlertRequest } from '../api/alerts'
import { useAcknowledgeAlert, useAlerts, useCreateAlert, useDeleteAlert, useUpdateAlert } from '../hooks/useAlerts'
import { useSignals } from '../hooks/useSignals'
import { useIsAdmin } from '../hooks/useAuth'
import { formatTimestamp } from '../lib/dates'
import { ACKNOWLEDGE_DURATIONS } from '../lib/alertDurations'
import { isAcknowledged } from '../lib/alerts'
import { AlertForm } from '../components/AlertForm'
import { SignalsTab } from '../components/SignalsTab'
import { SectionBlock } from '../components/ui/SectionBlock'
import { Panel } from '../components/ui/Panel'
import { EmptyState, ErrorState, Skeleton } from '../components/ui/States'
import { Button } from '../components/ui/Button'
import { Tabs } from '../components/ui/Tabs'
import { useI18n } from '../i18n'
import { displayName } from '../lib/serviceMap'
import { visibleLine, visibleStart, visibleText } from '../lib/visibleText'

function toRequest(alert: AlertRule): AlertRequest {
  return {
    title: alert.title,
    signalId: alert.signalId,
    filter: alert.filter,
    thresholdCount: alert.thresholdCount,
    windowMinutes: alert.windowMinutes,
    webhookUrl: alert.webhookUrl,
    payloadFormat: alert.payloadFormat,
    isEnabled: alert.isEnabled,
    condition: alert.condition,
  }
}

function AlertRow({ alert, watching, isAdmin }: { alert: AlertRule; watching: string; isAdmin: boolean }) {
  const { t, lang } = useI18n()
  const [isEditing, setIsEditing] = useState(false)
  const updateAlert = useUpdateAlert()
  const deleteAlert = useDeleteAlert()
  const acknowledge = useAcknowledgeAlert()
  // an acknowledgement in the past is none: the server stops honouring it at that instant and
  // the row must not go on claiming a silence that has run out
  const silencedUntil = isAcknowledged(alert) ? alert.acknowledgedUntil : null
  const summary =
    alert.condition === 'silence'
      ? t.alerts.summarySilence(watching, alert.windowMinutes)
      : t.alerts.summary(watching, alert.thresholdCount, alert.windowMinutes)
  const webhook = visibleLine(alert.webhookUrl)

  function handleDelete() {
    if (window.confirm(t.alerts.deleteConfirm(displayName(alert.title)))) deleteAlert.mutate(alert.id)
  }

  if (isEditing) {
    return (
      <div className="border-b border-border p-3 last:border-b-0">
        <AlertForm
          initial={toRequest(alert)}
          reread={async () => {
            const current = (await getAlerts()).find(({ id }) => id === alert.id)
            return current && toRequest(current)
          }}
          submitLabel={t.common.save}
          onCancel={() => setIsEditing(false)}
          onSubmit={async (request) => {
            await updateAlert.mutateAsync({ id: alert.id, request })
            setIsEditing(false)
          }}
        />
      </div>
    )
  }

  return (
    <div className="border-b border-border p-3 text-sm last:border-b-0">
      {/* on a narrow screen the controls take a line of their own, or they leave the rule no room */}
      <div className="flex flex-wrap items-center justify-between gap-3 sm:flex-nowrap">
        <div className="min-w-0 wrap-anywhere max-sm:w-full">
          <span className="font-medium text-fg">{visibleLine(alert.title)}</span>
          <span className={`ml-2 text-xs ${alert.isEnabled ? 'text-accent' : 'text-fg-muted'}`}>
            {alert.isEnabled ? t.alerts.enabled : t.alerts.disabled}
          </span>
          <div className="mt-0.5 truncate text-xs text-fg-muted" title={`${summary} ${webhook}`}>
            {summary} <span className="font-mono">{webhook}</span>
          </div>
          {alert.lastTriggeredAt && (
            <div className="mt-0.5 text-xs text-fg-muted">{t.alerts.lastFired(formatTimestamp(alert.lastTriggeredAt, lang))}</div>
          )}
          {silencedUntil && (
            <div className="mt-1 inline-flex items-center gap-1 rounded bg-level-warning/12 px-1.5 py-0.5 text-xs text-level-warning">
              {t.alerts.acknowledgedUntil(formatTimestamp(silencedUntil, lang))}
              {alert.acknowledgedBy && <span>{t.alerts.acknowledgedBy(visibleText(alert.acknowledgedBy))}</span>}
            </div>
          )}
          {alert.lastError && <div className="mt-0.5 text-xs text-level-error">{visibleStart(alert.lastError)}</div>}
        </div>
        {isAdmin && (
          <div className="flex flex-wrap items-center gap-2 sm:shrink-0">
            {/* silencing is not disabling: the rule keeps its schedule and starts paging again
                by itself, which is what makes it safe to reach for at 3am */}
            {silencedUntil ? (
              <Button
                variant="secondary"
                title={t.alerts.resumeHint}
                disabled={acknowledge.isPending}
                onClick={() => acknowledge.mutate({ id: alert.id, minutes: null })}
              >
                {t.alerts.resume}
              </Button>
            ) : (
              <span className="flex items-center gap-1 rounded-lg border border-border px-1.5 py-0.5">
                <span className="text-xs text-fg-subtle">{t.alerts.acknowledge}</span>
                {ACKNOWLEDGE_DURATIONS.map(({ minutes, label }) => (
                  <button
                    key={minutes}
                    type="button"
                    // the visible label is a duration; the name a screen reader reads has to be
                    // the whole action, and it is what a test can hold the button by
                    aria-label={t.alerts.acknowledgeFor(label)}
                    title={t.alerts.acknowledgeFor(label)}
                    disabled={acknowledge.isPending}
                    onClick={() => acknowledge.mutate({ id: alert.id, minutes })}
                    className="rounded px-1.5 py-0.5 font-mono text-xs text-fg-muted transition-colors hover:bg-surface-hover hover:text-fg disabled:opacity-50"
                  >
                    {label}
                  </button>
                ))}
              </span>
            )}
            <Button variant="ghost" onClick={() => setIsEditing(true)}>
              {t.common.edit}
            </Button>
            <Button variant="danger" onClick={handleDelete} disabled={deleteAlert.isPending}>
              {t.common.delete}
            </Button>
          </div>
        )}
      </div>
      {deleteAlert.error && <p className="mt-1 text-xs wrap-anywhere text-level-error">{deleteAlert.error.message}</p>}
      {acknowledge.error && <p className="mt-1 text-xs wrap-anywhere text-level-error">{acknowledge.error.message}</p>}
    </div>
  )
}

function RulesTab() {
  const { t } = useI18n()
  const { data: alerts, isLoading, error, refetch } = useAlerts()
  const { data: signals, error: signalsError, isPending: signalsPending, refetch: refetchSignals } = useSignals()
  const createAlert = useCreateAlert()
  const isAdmin = useIsAdmin()

  // what the row calls the thing being watched: the signal's name where there is one, the rule's
  // own filter text otherwise — the same fallback the webhook message uses
  const watching = (alert: AlertRule) =>
    alert.signalId === null
      ? (alert.filter ?? '')
      : (signals?.find((signal) => signal.id === alert.signalId)?.title ?? `#${alert.signalId}`)

  return (
    <div className="flex flex-col gap-4">
      <p className="max-w-3xl text-xs leading-relaxed text-fg-muted">{t.alerts.description}</p>

      {/* said once for the page: the rows lose the names of their signals, the forms the choice of one */}
      {signalsPending && <div data-signals-pending><Skeleton className="h-6 w-24" /></div>}
      {signalsError && (
        <ErrorState message={`${t.signals.title}: ${signalsError.message}`} onRetry={() => void refetchSignals()} />
      )}

      {isAdmin && (
        <SectionBlock icon="alerts" title={t.alerts.newRule} index={0}>
          <Panel className="p-4">
            <AlertForm submitLabel={t.common.create} onSubmit={(request) => createAlert.mutateAsync(request)} />
          </Panel>
        </SectionBlock>
      )}

      {/* headerless: the tab already names the one list on it */}
      <SectionBlock index={1}>
        <Panel className="overflow-hidden">
          {isLoading && (
            <div className="space-y-3 p-4">
              <Skeleton className="h-5 w-2/5" />
              <Skeleton className="h-5 w-1/3" />
              <Skeleton className="h-5 w-1/2" />
            </div>
          )}
          {error && <ErrorState className="m-3" message={error.message} onRetry={() => refetch()} />}
          {alerts && alerts.length === 0 && <EmptyState icon="alerts" title={t.alerts.noAlerts} />}
          {alerts?.map((alert) => (
            <AlertRow key={alert.id} alert={alert} watching={visibleLine(watching(alert))} isAdmin={isAdmin} />
          ))}
        </Panel>
      </SectionBlock>
    </div>
  )
}

const TAB_PARAM = 'tab'
const SIGNALS = 'signals'

export function AlertsPage() {
  const { t } = useI18n()
  const [searchParams, setSearchParams] = useSearchParams()
  const active = searchParams.get(TAB_PARAM) === SIGNALS ? SIGNALS : 'rules'

  return (
    <div className="flex h-full flex-col gap-4 overflow-y-auto p-4">
      <h1 className="text-lg font-semibold text-fg">{t.alerts.title}</h1>

      <Tabs
        name="alerts"
        tabs={[
          { id: 'rules', label: t.alerts.title },
          { id: SIGNALS, label: t.signals.title },
        ]}
        active={active}
        // replace, not push: flipping through tabs should not fill the back button
        onChange={(id) => setSearchParams({ [TAB_PARAM]: id }, { replace: true })}
      />

      <div role="tabpanel" id={`alerts-panel-${active}`} aria-labelledby={`alerts-tab-${active}`}>
        {active === SIGNALS ? <SignalsTab /> : <RulesTab />}
      </div>
    </div>
  )
}
