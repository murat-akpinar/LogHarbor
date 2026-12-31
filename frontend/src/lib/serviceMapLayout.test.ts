import { expect, it } from 'vitest'
import type { Link, ServiceMap, Stop } from './serviceMap'
import { STOP_H, STOP_W, layoutServiceMap, linkKey, pointOn } from './serviceMapLayout'

const stop = (name: string, column: number): Stop => ({ name, column, external: false, visits: [] })
const link = (from: string, to: string): Link => ({ from, to, visits: [] })

/** auth reaches redis past the column pricing stands in. */
const map: ServiceMap = {
  tooLarge: false,
  stops: [
    stop('gateway', 0), stop('auth', 1), stop('cart', 1), stop('payments', 1),
    stop('postgresql', 2), stop('pricing', 2), stop('tax', 2), stop('stripe', 2), stop('redis', 3),
  ],
  links: [
    link('gateway', 'auth'), link('gateway', 'cart'), link('gateway', 'payments'),
    link('auth', 'redis'), link('cart', 'postgresql'), link('cart', 'pricing'), link('cart', 'tax'),
    link('pricing', 'redis'), link('payments', 'stripe'),
  ],
}

it('runs no line behind a stop it does not call', () => {
  const { at, routes } = layoutServiceMap(map)

  for (const each of map.links) {
    const others = map.stops.filter((candidate) => candidate.name !== each.from && candidate.name !== each.to)
    for (let t = 0; t <= 1; t += 0.01) {
      const point = pointOn(routes.get(linkKey(each))!, t)
      const under = others.filter(({ name }) => {
        const box = at.get(name)!
        return point.x > box.x && point.x < box.x + STOP_W && Math.abs(point.y - box.y) < STOP_H / 2
      })
      expect(under.map((hit) => `${linkKey(each)} behind ${hit.name}`)).toEqual([])
    }
  }
})

it('keeps every stop inside the drawing and clear of the others', () => {
  const { at, width, height } = layoutServiceMap(map)
  const boxes = [...at.values()]

  expect(boxes).toHaveLength(9)
  for (const box of boxes) {
    expect(box.x).toBeGreaterThanOrEqual(0)
    expect(box.x + STOP_W).toBeLessThanOrEqual(width)
    expect(box.y - STOP_H / 2).toBeGreaterThanOrEqual(0)
    expect(box.y + STOP_H / 2).toBeLessThanOrEqual(height)
    const overlapping = boxes.filter((other) => other.x === box.x && Math.abs(other.y - box.y) < STOP_H)
    expect(overlapping).toHaveLength(1)
  }
})

it('starts and ends each line at the stops it joins', () => {
  const { at, routes } = layoutServiceMap(map)
  const route = routes.get(linkKey(link('auth', 'redis')))!

  expect(pointOn(route, 0)).toEqual({ x: at.get('auth')!.x + STOP_W, y: at.get('auth')!.y })
  expect(pointOn(route, 1)).toEqual(at.get('redis'))
})

it('keeps a stop apart from the lane its name imitates', () => {
  const imitator = '["a","c"]@1'
  const { at, routes } = layoutServiceMap({
    stops: [stop('a', 0), stop(imitator, 1), stop('c', 2)],
    links: [link('a', imitator), link('a', 'c')],
  })

  // the middle of a -> c is where it crosses the imitator's column
  const crossing = pointOn(routes.get(linkKey(link('a', 'c')))!, 0.5)
  expect(Math.abs(crossing.y - at.get(imitator)!.y)).toBeGreaterThan(STOP_H / 2)
})
