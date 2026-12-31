import { expect, it } from 'vitest'
import type { SpanRecord } from '../types'
import { buildServiceMap, slowestStep, stateAt } from './serviceMap'
import { buildSpanWaterfall } from './trace'

const T0 = Date.parse('2026-07-18T10:00:00.000Z')

function span(
  spanId: string, parentSpanId: string | null, service: string | null,
  start: number, duration: number, more: Partial<SpanRecord> = {},
): SpanRecord {
  return {
    traceId: 't', spanId, parentSpanId, service, name: spanId, kind: 'server',
    startTimestamp: new Date(T0 + start).toISOString(), durationMs: duration,
    statusCode: 'unset', statusMessage: null, attributes: null, ...more,
  }
}

const rowsOf = (...spans: SpanRecord[]) => buildSpanWaterfall(spans, [])!.rows
const client = (attributes: object) => ({ kind: 'client', attributes: JSON.stringify(attributes) })

it('turns calls between services into stops and links', () => {
  const map = buildServiceMap(rowsOf(
    span('root', null, 'gateway', 0, 100),
    span('inner', 'root', 'gateway', 5, 10),
    span('load', 'root', 'cart', 20, 50, { statusCode: 'error' }),
  ))

  expect(map.stops.map((stop) => [stop.name, stop.column])).toEqual([['gateway', 0], ['cart', 1]])
  // a call inside one service is not a journey anywhere
  expect(map.links.map((link) => [link.from, link.to])).toEqual([['gateway', 'cart']])
  expect(map.links[0].visits).toEqual([{ startMs: T0 + 20, endMs: T0 + 70, error: true }])
})

it.each([
  [{ 'db.system.name': 'postgresql' }, 'postgresql'],
  [{ 'db.system': 'redis' }, 'redis'],
  [{ 'peer.service': 'stripe', 'db.system': 'redis' }, 'stripe'],
  [{ 'messaging.system': 'kafka' }, 'kafka'],
])('names what a client call went to from its attributes: %o', (attributes, name) => {
  const map = buildServiceMap(rowsOf(
    span('root', null, 'cart', 0, 100),
    span('query', 'root', 'cart', 10, 20, client(attributes)),
  ))

  expect(map.stops.find((stop) => stop.name === name)).toMatchObject({ external: true, column: 1 })
  expect(map.links.map((link) => [link.from, link.to])).toEqual([['cart', name]])
})

it('prefers the service that answered over the name the caller used for it', () => {
  const map = buildServiceMap(rowsOf(
    span('root', null, 'gateway', 0, 100),
    span('call', 'root', 'gateway', 10, 50, client({ 'peer.service': 'auth-alias' })),
    span('verify', 'call', 'auth', 15, 40),
  ))

  expect(map.stops.map((stop) => stop.name)).toEqual(['gateway', 'auth'])
})

it('puts a shared stop after everything that calls it', () => {
  const map = buildServiceMap(rowsOf(
    span('root', null, 'gateway', 0, 100),
    span('a', 'root', 'auth', 5, 10),
    span('a1', 'a', 'auth', 6, 5, client({ 'db.system': 'redis' })),
    span('c', 'root', 'cart', 20, 60),
    span('p', 'c', 'pricing', 25, 30),
    span('p1', 'p', 'pricing', 30, 10, client({ 'db.system': 'redis' })),
  ))

  expect(map.stops.find((stop) => stop.name === 'redis')?.column).toBe(3)
})

it('keeps the entry first when a service calls back into it', () => {
  const map = buildServiceMap(rowsOf(
    span('root', null, 'a', 0, 100),
    span('b', 'root', 'b', 10, 50),
    span('back', 'b', 'a', 20, 10),
  ))

  expect(map.stops.map((stop) => [stop.name, stop.column])).toEqual([['a', 0], ['b', 1]])
  expect(map.links).toHaveLength(2)
})

it.each(['not json', '[]', 'null', '{"peer.service":7}'])('survives attributes it cannot read: %s', (attributes) => {
  const map = buildServiceMap(rowsOf(span('root', null, null, 0, 10, { kind: 'client', attributes })))
  expect(map.stops).toHaveLength(1)
  expect(map.links).toEqual([])
})

it('finds the step that spent the most time on its own work, not the one that waited longest', () => {
  const slowest = slowestStep(rowsOf(
    span('root', null, 'gateway', 0, 100),
    // overlapping children cover 5..95 once, not twice
    span('one', 'root', 'cart', 5, 60),
    span('two', 'root', 'tax', 45, 50),
  ))

  expect(slowest?.span.spanId).toBe('one')
  expect(slowest?.ownMs).toBe(60)
})

it('counts only the part of a child that ran inside its parent', () => {
  const slowest = slowestStep(rowsOf(
    span('root', null, 'gateway', 0, 100),
    span('async', 'root', 'mailer', 90, 40),
  ))

  expect(slowest?.span.spanId).toBe('root')
  expect(slowest?.ownMs).toBe(90)
})

it('says whether a stop is still ahead, being visited or behind', () => {
  const visits = [{ startMs: 10, endMs: 20, error: false }, { startMs: 40, endMs: 50, error: false }]
  expect(stateAt(visits, 5)).toBe('ahead')
  expect(stateAt(visits, 15)).toBe('visiting')
  expect(stateAt(visits, 30)).toBe('behind')
  expect(stateAt(visits, 45)).toBe('visiting')
  // no playhead: the whole journey is shown as made
  expect(stateAt(visits, null)).toBe('behind')
})

it('gives up on a trace too large to draw instead of drawing it', () => {
  const chain = (length: number) => rowsOf(...Array.from({ length }, (_, index) =>
    span(`s${index}`, index === 0 ? null : `s${index - 1}`, `service-${index}`, index, 1000)))

  expect(buildServiceMap(chain(40)).tooLarge).toBe(false)
  expect(buildServiceMap(chain(41))).toEqual({ stops: [], links: [], tooLarge: true })
  // few services, but more steps than a replay can redraw every frame
  const flat = Array.from({ length: 501 }, (_, index) => span(`f${index}`, index === 0 ? null : 'f0', 'one', 0, 10))
  expect(buildServiceMap(rowsOf(...flat)).tooLarge).toBe(true)
})

it('strips what could rearrange the text around a name and cuts one that never ends', () => {
  const map = buildServiceMap(rowsOf(
    span('root', null, 'gate\u202Eway\u0007\n', 0, 100),
    span('call', 'root', 'gate\u202Eway\u0007\n', 5, 10, client({ 'peer.service': 'x'.repeat(200_000) })),
  ))

  expect(map.stops[0].name).toBe('gateway')
  expect(map.stops[1].name).toHaveLength(100)
})

it('does not take the time of a span that names itself as parent away from it', () => {
  const slowest = slowestStep(rowsOf(
    span('loop', 'loop', 'gateway', 0, 100),
    span('child', 'loop', 'cart', 10, 20),
  ))!

  expect([slowest.span.spanId, slowest.ownMs]).toEqual(['loop', 80])
})
