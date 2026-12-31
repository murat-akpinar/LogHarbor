import type { Link, Stop } from './serviceMap'

export const STOP_W = 116
export const STOP_H = 30
const COLUMN_GAP = 84
const ROW_GAP = 18
const PAD = 14

/** For a stop: the middle of its left edge. */
export interface Point {
  x: number
  y: number
}

/** What a layout needs to know of a map, whether it shows one trace or all of them. */
interface MapShape {
  stops: Pick<Stop, 'name' | 'column'>[]
  links: Pick<Link, 'from' | 'to'>[]
}

export type Curve = [Point, Point, Point, Point]

export interface ServiceMapLayout {
  at: Map<string, Point>
  /** By linkKey: the curves a line is made of, end to end. */
  routes: Map<string, Curve[]>
  width: number
  height: number
}

export const linkKey = (link: Pick<Link, 'from' | 'to'>) => JSON.stringify([link.from, link.to])

/** A line as SVG path data. */
export function routePath(route: Curve[]): string {
  const start = route[0][0]
  return `M${start.x},${start.y} ${route.map(([, b, c, d]) => `C${b.x},${b.y} ${c.x},${c.y} ${d.x},${d.y}`).join(' ')}`
}

function curve(start: Point, end: Point): Curve {
  const bend = Math.max(COLUMN_GAP / 2, Math.abs(end.x - start.x) / 2)
  return [start, { x: start.x + bend, y: start.y }, { x: end.x - bend, y: end.y }, end]
}

/** A point along a line, 0 at the caller and 1 at the stop it called. */
export function pointOn(route: Curve[], t: number): Point {
  const along = Math.min(Math.max(t, 0), 1) * route.length
  const index = Math.min(Math.floor(along), route.length - 1)
  const [a, b, c, d] = route[index]
  const u = along - index
  const s = 1 - u
  const mix = (axis: 'x' | 'y') =>
    s ** 3 * a[axis] + 3 * s ** 2 * u * b[axis] + 3 * s * u ** 2 * c[axis] + u ** 3 * d[axis]
  return { x: mix('x'), y: mix('y') }
}

/** What stands in a column: a stop, or the gap a line passes through on its way further right. */
interface Slot {
  key: string
  height: number
  callers: string[]
}

const LANE_H = 6

/** Names come from the sender, and a lane's key starts with "[": without the prefix a stop
 *  could be named after a lane and take its place. */
const stopKey = (name: string) => `stop ${name}`

/**
 * Columns left to right in the order the request can reach them, each centred on the tallest.
 *
 * A line that skips a column is given a slot of its own there. Drawn straight across it would
 * run behind whichever stop stood in the way and read as a call to it.
 */
export function layoutServiceMap(map: MapShape): ServiceMapLayout {
  const usedColumns = [...new Set(map.stops.map((stop) => stop.column))].sort((a, b) => a - b)
  const indexOf = new Map(map.stops.map((stop) => [stop.name, usedColumns.indexOf(stop.column)]))
  const columns: Slot[][] = usedColumns.map(() => [])
  const lanesOf = new Map<string, string[]>()

  for (const stop of map.stops) {
    columns[indexOf.get(stop.name)!].push({ key: stopKey(stop.name), height: STOP_H, callers: [] })
  }
  for (const link of map.links) {
    const lanes: string[] = []
    let previous = stopKey(link.from)
    for (let column = indexOf.get(link.from)! + 1; column < indexOf.get(link.to)!; column++) {
      const key = `${linkKey(link)}@${column}`
      columns[column].push({ key, height: LANE_H, callers: [previous] })
      lanes.push(key)
      previous = key
    }
    lanesOf.set(linkKey(link), lanes)
    columns[indexOf.get(link.to)!].find((slot) => slot.key === stopKey(link.to))!.callers.push(previous)
  }

  const heightOf = (column: Slot[]) => column.reduce((sum, slot) => sum + slot.height + ROW_GAP, -ROW_GAP)
  const height = Math.max(...columns.map(heightOf)) + PAD * 2
  const placed = new Map<string, Point>()
  columns.forEach((column, index) => {
    // near what calls it: the cheapest order that keeps most lines from crossing
    const pull = (slot: Slot) => {
      const ys = slot.callers.flatMap((caller) => placed.get(caller)?.y ?? [])
      return ys.length > 0 ? ys.reduce((sum, y) => sum + y, 0) / ys.length : 0
    }
    const ordered = column.map((slot) => ({ slot, pull: pull(slot) })).sort((a, b) => a.pull - b.pull)
    let top = (height - heightOf(column)) / 2
    for (const { slot } of ordered) {
      placed.set(slot.key, { x: PAD + index * (STOP_W + COLUMN_GAP), y: top + slot.height / 2 })
      top += slot.height + ROW_GAP
    }
  })

  const rightOf = (key: string) => ({ x: placed.get(key)!.x + STOP_W, y: placed.get(key)!.y })
  const routes = new Map<string, Curve[]>()
  for (const link of map.links) {
    const route: Curve[] = []
    let start = rightOf(stopKey(link.from))
    for (const lane of lanesOf.get(linkKey(link))!) {
      const enter = placed.get(lane)!
      const leave = rightOf(lane)
      // straight through the column, so the line cannot lean into the stop above or below
      route.push(curve(start, enter), [enter, enter, leave, leave])
      start = leave
    }
    route.push(curve(start, placed.get(stopKey(link.to))!))
    routes.set(linkKey(link), route)
  }

  return {
    at: new Map(map.stops.map((stop) => [stop.name, placed.get(stopKey(stop.name))!])),
    routes,
    width: PAD * 2 + columns.length * (STOP_W + COLUMN_GAP) - COLUMN_GAP,
    height,
  }
}
