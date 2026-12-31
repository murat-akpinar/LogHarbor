// A shop that answers one request every few seconds from a real redis and a real postgres, and
// reports each to LogHarbor as a trace and a log line. No packages: both protocols are spoken
// by hand, just enough for one command.
import net from 'node:net'
import { randomBytes } from 'node:crypto'

const { LOGHARBOR_URL, LOGHARBOR_API_KEY, EVERY_MS = '5000' } = process.env
const TIMEOUT_MS = 2000

/** Sends `bytes`, and resolves with what came back once `isDone` says it is all there. */
function exchange(host, port, bytes, isDone) {
  return new Promise((resolve, reject) => {
    const socket = net.connect({ host, port })
    let got = Buffer.alloc(0)
    const end = (settle, value) => {
      clearTimeout(timer)
      socket.destroy()
      settle(value)
    }
    // covers the name lookup too, which a socket timeout does not
    const timer = setTimeout(() => end(reject, new Error(`${host}:${port} did not answer in ${TIMEOUT_MS} ms`)), TIMEOUT_MS)
    socket.on('connect', () => socket.write(bytes))
    socket.on('data', (chunk) => {
      got = Buffer.concat([got, chunk])
      if (isDone(got)) end(resolve, got)
    })
    socket.on('error', (error) => end(reject, error))
    socket.on('close', () => end(reject, new Error(`${host}:${port} closed the connection`)))
  })
}

async function readCache() {
  const reply = await exchange('redis', 6379, 'INCR visits\r\n', (got) => got.includes('\r\n'))
  if (reply[0] !== 0x3a) throw new Error(`redis: ${reply.toString().trim()}`)
}

const int32 = (value) => {
  const bytes = Buffer.alloc(4)
  bytes.writeInt32BE(value)
  return bytes
}

async function readDatabase() {
  const who = Buffer.from('user\0postgres\0\0')
  const sql = Buffer.from('SELECT count(*) FROM generate_series(1, 50000)\0')
  const hello = Buffer.concat([int32(who.length + 8), int32(196608), who])
  const query = Buffer.concat([Buffer.from('Q'), int32(sql.length + 4), sql])
  // ready for a query comes twice: after the greeting, and after the answer
  const messages = (got) => {
    const types = []
    for (let at = 0; at + 5 <= got.length; at += 1 + got.readInt32BE(at + 1)) {
      if (at + 1 + got.readInt32BE(at + 1) > got.length) break
      types.push(String.fromCharCode(got[at]))
    }
    return types
  }
  const reply = await exchange('db', 5432, Buffer.concat([hello, query]), (got) => {
    const types = messages(got)
    return types.includes('E') || types.filter((type) => type === 'Z').length === 2
  })
  if (messages(reply).includes('E')) {
    throw new Error(`postgres: ${/\0M([^\0]+)/.exec(reply.toString())?.[1] ?? 'error'}`)
  }
}

async function send(path, type, body) {
  const response = await fetch(LOGHARBOR_URL + path, {
    method: 'POST',
    headers: { 'Content-Type': type, 'X-LogHarbor-ApiKey': LOGHARBOR_API_KEY },
    body,
    signal: AbortSignal.timeout(10_000),
  })
  if (!response.ok) throw new Error(`${path}: HTTP ${response.status}`)
}

const text = (key, value) => ({ key, value: { stringValue: value } })
const nanos = (ms) => String(BigInt(Math.round(ms * 1000)) * 1000n)

async function answerRequest() {
  const traceId = randomBytes(16).toString('hex')
  const rootId = randomBytes(8).toString('hex')
  const spans = []
  const logs = []
  const now = () => performance.timeOrigin + performance.now()

  const log = (level, template, fields) => logs.push({
    '@t': new Date(now()).toISOString(), '@l': level, '@mt': template, '@tr': traceId, '@sp': rootId,
    Source: 'outage-app', Service: 'shop', ...fields,
  })
  const span = (spanId, parentSpanId, name, kind, start, error, attributes = []) => spans.push({
    traceId, spanId, parentSpanId, name, kind, attributes,
    startTimeUnixNano: nanos(start), endTimeUnixNano: nanos(now()),
    status: error ? { code: 2, message: error.message || error.code } : {},
  })
  async function call(peer, name, work) {
    const start = now()
    const error = await work().then(() => null, (failure) => failure)
    span(randomBytes(8).toString('hex'), rootId, name, 3, start, error, [text('peer.service', peer)])
    return error
  }

  const start = now()
  const cache = await call('shop-redis', 'INCR visits', readCache)
  // a shop works without its cache, only slower; without its database it does not
  if (cache) log('Warning', 'Cache {Peer} is down, going on without it: {Reason}', { Peer: 'shop-redis', Reason: cache.message || cache.code })
  const database = await call('shop-db', 'SELECT products', readDatabase)
  span(rootId, '', 'GET /products', 2, start, database)
  const fields = { Method: 'GET', Path: '/products', Elapsed: Math.round(now() - start), StatusCode: database ? 500 : 200 }
  if (database) log('Error', 'Request {Method} {Path} failed, {Peer} is down', { ...fields, Peer: 'shop-db', '@x': database.stack })
  else log('Information', 'Handled {Method} {Path} in {Elapsed} ms', fields)

  console.log(new Date().toISOString(), fields.StatusCode, `redis=${cache?.message ?? 'ok'}`, `db=${database?.message ?? 'ok'}`)
  // spans first, so a log line never points at a trace that is not there
  await send('/v1/traces', 'application/json', JSON.stringify({ resourceSpans: [
    { resource: { attributes: [text('service.name', 'shop'), text('service.namespace', 'outage-test')] }, scopeSpans: [{ spans }] },
  ] }))
  await send('/api/events/raw?clef', 'application/vnd.serilog.clef', logs.map((entry) => JSON.stringify(entry)).join('\n'))
}

for (;;) {
  await answerRequest().catch((error) => console.error('not reported:', error.message))
  await new Promise((resolve) => setTimeout(resolve, Number(EVERY_MS)))
}
