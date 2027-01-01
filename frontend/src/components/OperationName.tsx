import { METHOD_CLASS } from '../lib/operations'
import type { OperationOverview } from '../types'
import { visibleLine } from '../lib/visibleText'

/**
 * What one operation is called: the verb and its route, or the message template for the groups
 * that are not routes at all (jobs, probes, anything an app logged without a path).
 *
 * The verb is coloured text rather than a plate: a table column of plates is a column of boxes,
 * and the verb is already short enough to read as a word.
 */
export function OperationName({
  operation,
  className = '',
}: {
  operation: Pick<OperationOverview, 'template' | 'method' | 'route'>
  className?: string
}) {
  if (!operation.route) {
    return <span className={`truncate font-mono ${className}`}>{visibleLine(operation.template)}</span>
  }
  return (
    <span className={`flex min-w-0 items-baseline gap-2 ${className}`}>
      {operation.method && (
        <span
          className={`shrink-0 font-mono text-xs font-semibold ${
            METHOD_CLASS[operation.method.toUpperCase()] ?? 'text-fg-muted'
          }`}
        >
          {visibleLine(operation.method)}
        </span>
      )}
      <span className="truncate font-mono">{visibleLine(operation.route)}</span>
    </span>
  )
}
