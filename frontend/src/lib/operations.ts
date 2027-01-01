import type { OperationOverview } from '../types'
import { quote } from './filter'
import { STATUS_PROPERTY } from './status'

/** What the server groups routes by unless a page overrides it. Serilog's ASP.NET middleware
 *  writes RequestPath/RequestMethod and OTel writes http.route, so this is only a default. */
export const ROUTE_PROPERTY = 'Path'
export const METHOD_PROPERTY = 'Method'

/** What the server writes where it folded an id out of a path (backend RoutePath.Placeholder). */
const PLACEHOLDER = '{id}'

/**
 * The filter that selects exactly the events a row was aggregated from.
 *
 * A route group was not grouped by message template — one template covers every route the app
 * serves — so filtering by the template would open all of them. Template groups (jobs, probes)
 * still filter by template, because that is what identified them.
 *
 * A folded row is the one case where the row's own text does not appear in any event: the server
 * put the {id} placeholders there to reunite /api/orders/41973 with /api/orders/8, so the filter
 * has to match the shape instead. `%` and `_` elsewhere in such a path would act as wildcards —
 * the query language's `like` has no escape — which can only widen the match, never narrow it.
 * `%` also runs across slashes, so /api/orders/7/items is kept out by its depth. A sibling such as
 * /api/orders/new still comes along: the language cannot tell it from an id.
 */
export function operationFilter(
  operation: OperationOverview,
  routeProperty = ROUTE_PROPERTY,
  methodProperty = METHOD_PROPERTY,
): string {
  // falsy, not null: a response from a server older than route grouping carries neither field
  if (!operation.route) {
    return `@MessageTemplate = ${quote(operation.template)}`
  }
  const clauses = [
    operation.folded
      ? `${routeProperty} like ${quote(operation.route.replaceAll(PLACEHOLDER, '%'))}` +
        ` and not ${routeProperty} like ${quote(deeperThan(operation.route))}`
      : `${routeProperty} = ${quote(operation.route)}`,
  ]
  // null and not Has(): a verb sent as null was counted here too, and Has() calls that present
  clauses.push(`${methodProperty} = ${operation.method == null ? 'null' : quote(operation.method)}`)
  // without a verb only a failure is the route's traffic; the server leaves the rest to its template
  if (operation.method == null) clauses.push(`${STATUS_PROPERTY} >= 400`)
  return clauses.join(' and ')
}

/** Matches any path with more slashes than this one. */
const deeperThan = (route: string) => '%/'.repeat(route.split('/').length) + '%'

/**
 * The verb decides the colour, so a write standing out among reads is visible before reading a
 * single path.
 *
 * One palette, one meaning per hue, everywhere in the app: blue reads, green creates, amber
 * changes, red destroys or fails. These are the level hues, which is what keeps a method chip
 * and a warning bar speaking the same language and both themes' contrast floor holding.
 *
 * Deliberately not extended to the volume charts. Most events are not requests at all, and a
 * red bar that might mean DELETE would stop meaning trouble — which is the one thing a chart
 * colour here is for.
 */
export const METHOD_CLASS: Record<string, string> = {
  GET: 'text-level-information',
  HEAD: 'text-level-information',
  OPTIONS: 'text-fg-muted',
  POST: 'text-accent',
  PUT: 'text-level-warning',
  PATCH: 'text-level-warning',
  DELETE: 'text-level-error',
}
