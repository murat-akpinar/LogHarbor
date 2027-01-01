import { expect, it } from 'vitest'
import type { OperationOverview } from '../types'
import { operationFilter } from './operations'

function op(overrides: Partial<OperationOverview>): OperationOverview {
  return {
    template: 'GET /articles',
    total: 10,
    errorCount: 0,
    p95ElapsedMs: 100,
    method: 'GET',
    route: '/articles',
    folded: false,
    ...overrides,
  }
}

// the whole point of grouping by route: one message template covers every route the app serves,
// so a template filter would open all of them instead of the row that was clicked
it('filters a route row by the properties it was grouped on', () => {
  expect(operationFilter(op({}))).toBe("Path = '/articles' and Method = 'GET'")
})

it('asks for no verb when the events did not carry one, or GET and POST of the route come along', () => {
  expect(operationFilter(op({ method: null }))).toBe(
    "Path = '/articles' and Method = null and StatusCode >= 400",
  )
})

it('falls back to the template for a group that is not a route', () => {
  expect(operationFilter(op({ template: 'Processed job {JobId}', method: null, route: null }))).toBe(
    "@MessageTemplate = 'Processed job {JobId}'",
  )
})

it('uses the property names the page is configured with', () => {
  expect(operationFilter(op({ method: 'PUT', route: '/cart' }), 'RequestPath', 'RequestMethod')).toBe(
    "RequestPath = '/cart' and RequestMethod = 'PUT'",
  )
})

// the server put the {id} there; no event carries that text, so "=" would open an empty page.
// % runs across slashes, so /api/orders/7/items has to be kept out by its depth
it('matches the pattern when the server folded ids out of the path', () => {
  expect(operationFilter(op({ route: '/api/orders/{id}', folded: true }))).toBe(
    "Path like '/api/orders/%' and not Path like '%/%/%/%/%' and Method = 'GET'",
  )
})

it('replaces every placeholder in a folded path', () => {
  expect(operationFilter(op({ route: '/api/carts/{id}/items/{id}', method: 'DELETE', folded: true }))).toBe(
    "Path like '/api/carts/%/items/%' and not Path like '%/%/%/%/%/%/%' and Method = 'DELETE'",
  )
})
