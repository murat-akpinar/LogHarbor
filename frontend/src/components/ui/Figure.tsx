import type { ReactNode } from 'react'
import { Panel } from './Panel'
import { Skeleton } from './States'

/**
 * One figure of a section, in a well of its own. Goes inside a `<dl>`. StatTile is the plate for
 * figures that stand on the canvas; inside a section its frame would be a second one.
 */
export function Figure({
  label,
  value,
  isPending = false,
  className = '',
  valueClassName = 'text-fg',
}: {
  label: string
  value: ReactNode
  /** Holds the value's place with a bar: a dash says there is no answer, not that one is coming. */
  isPending?: boolean
  className?: string
  valueClassName?: string
}) {
  return (
    <Panel className={`px-4 py-3 ${className}`}>
      <dt className="text-xs text-fg-muted">{label}</dt>
      <dd className={`tabular mt-1 flex h-8 items-center text-2xl font-semibold ${valueClassName}`}>
        {isPending ? <Skeleton className="h-6 w-24" /> : value}
      </dd>
    </Panel>
  )
}
