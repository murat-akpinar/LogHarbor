import { useSignals } from '../hooks/useSignals'
import { useI18n } from '../i18n'
import { ErrorState, Skeleton } from './ui/States'
import { visibleLine, visibleText } from '../lib/visibleText'

interface SignalTogglesProps {
  activeSignalIds: ReadonlySet<number>
  onToggle: (id: number) => void
}

export function SignalToggles({ activeSignalIds, onToggle }: SignalTogglesProps) {
  const { t } = useI18n()
  const { data: signals, error, isPending, refetch } = useSignals()

  // no chips means no saved signals, so a list that is late or failed has to say so
  if (isPending) return <Skeleton className="h-6 w-24" />
  if (!error && !signals?.length) return null

  return (
    <div className="flex flex-wrap items-center gap-2">
      {/* the level chips to the left are the six fixed levels; everything from here on is
          the user's own saved filters, and the rule makes that boundary visible */}
      <span aria-hidden className="select-none text-fg-subtle">
        |
      </span>
      {signals?.map((signal) => {
        const isActive = activeSignalIds.has(signal.id)
        return (
          <button
            key={signal.id}
            type="button"
            onClick={() => onToggle(signal.id)}
            title={visibleText(signal.filter)}
            className={`rounded-full px-3 py-1 text-xs font-medium transition-colors duration-150 ${
              isActive
                ? 'border border-accent/30 bg-accent/15 text-accent'
                : 'text-fg-muted hover:bg-surface-hover'
            }`}
          >
            {visibleLine(signal.title)}
          </button>
        )
      })}
      {error && (
        <>
          <span className="text-xs text-fg-subtle">{t.signals.title}</span>
          <ErrorState className="min-w-0 flex-1" message={error.message} onRetry={() => void refetch()} />
        </>
      )}
    </div>
  )
}
