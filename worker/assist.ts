import { DurableObject } from "cloudflare:workers"
import { RELAY_MAX_BYTES } from "./relay"

// Separate namespace and credential from Personal. No directory/list or public
// lookup endpoint. Only the host can grant a manual or password session.
interface Env {
  HUB?: DurableObjectNamespace<AssistHub>
  ASSIST?: DurableObjectNamespace<AssistHub>
  CONNECT_LIMIT?: RateLimit
  ASK_LIMIT?: RateLimit
  AUTH_LIMIT?: RateLimit
}
const code = /^[1-9][0-9]{8}$/
const guid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/
const publicKey = /^[a-zA-Z0-9+/]{122}==$/
const idle = 30 * 60_000
const MAX_VIEWER_ROUTES = 8
const enc = new TextEncoder()
const dec = new TextDecoder()
type FastAssistRoute = {
  peer: WebSocket
  idBytes: Uint8Array
  maxBytes: number
  expires: number
}
function matchPrefix(raw: ArrayBuffer, expected: Uint8Array): boolean {
  if (raw.byteLength < expected.byteLength) return false
  const head = new Uint8Array(raw, 0, expected.byteLength)
  for (let i = 0; i < expected.byteLength; i++) {
    if (head[i] !== expected[i]) return false
  }
  return true
}
type Route = {
  id: string
  ticket: string
  peer: string
  viewer: boolean
  active: boolean
  expires: number
  auth?: "offered" | "challenged" | "answered" | "granted"
}
type Link = {
  number: string
  connected: number
  access?: boolean
  lastOffer?: number
  asking?: string
  route?: Route
  routes?: Route[]
  draining?: { id: string; until: number }
}
const state = (ws: WebSocket): Link => ws.deserializeAttachment()
function routesOf(link: Link): Route[] {
  if (link.routes) return link.routes
  return link.route ? [link.route] : []
}
function saveRoutes(ws: WebSocket, link: Link, list: Route[]) {
  delete link.route
  if (list.length > 0) link.routes = list
  else delete link.routes
  ws.serializeAttachment(link)
}
function send(ws: WebSocket, data: object) {
  if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(data))
}
const reject = (status: number) => new Response(null, { status })
export default {
  async fetch(req, env) {
    const url = new URL(req.url)
    if (url.protocol !== "https:" && url.hostname !== "127.0.0.1") return reject(403)
    if (req.method !== "GET" || url.search) return reject(400)
    if (url.pathname === "/health") return Response.json({ service: "MyLink Assist", protocol: 1 })
    if (url.pathname !== "/v1/live" || req.headers.get("Upgrade")?.toLowerCase() !== "websocket")
      return reject(404)
    // Only native clients. Never forward cookies, browser origins, or the
    // installation secret into the durable object, URLs, attachments or logs.
    const bearer = req.headers.get("Authorization")
    if (
      req.headers.has("Origin") ||
      req.headers.has("Cookie") ||
      !bearer ||
      !/^Bearer [0-9A-F]{64}$/.test(bearer)
    )
      return reject(403)
    const limiter = env.CONNECT_LIMIT ?? env.AUTH_LIMIT
    if (limiter && !(await limiter.limit({ key: req.headers.get("CF-Connecting-IP") ?? "local" })).success)
      return reject(429)
    const hash = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(bearer))
    const headers = new Headers(req.headers)
    headers.delete("Authorization")
    headers.set(
      "X-Installation",
      [...new Uint8Array(hash)].map((b) => b.toString(16).padStart(2, "0")).join(""),
    )
    const colo = (req as Request & { cf?: { colo?: string } }).cf?.colo
    if (colo) headers.set("X-MyLink-Colo", colo)
    const ns = env.HUB ?? env.ASSIST!
    return ns.get(ns.idFromName("school-v1"), { locationHint: "apac" }).fetch(new Request(req, { headers }))
  },
} satisfies ExportedHandler<Env>

export class AssistHub extends DurableObject<Env> {
  private sql = this.ctx.storage.sql
  private fast = new Map<WebSocket, Map<string, FastAssistRoute>>()
  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env)
    this.sql.exec("CREATE TABLE IF NOT EXISTS devices (token TEXT PRIMARY KEY, number TEXT NOT NULL UNIQUE)")
    this.sql.exec("CREATE TABLE IF NOT EXISTS quota (id INTEGER PRIMARY KEY, day INTEGER, issued INTEGER)")
    this.ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair("ping", "pong"))
  }

  private number(token: string) {
    const existing = this.sql
      .exec<{ number: string }>("SELECT number FROM devices WHERE token=?", token)
      .toArray()[0]
    if (existing) return existing.number
    // Leave capacity for existing clients even during a registration burst.
    const day = Math.floor(Date.now() / 86_400_000)
    const count =
      this.sql.exec<{ issued: number }>("SELECT issued FROM quota WHERE id=1 AND day=?", day).toArray()[0]
        ?.issued ?? 0
    if (count >= 2000) return
    for (let i = 0; i < 20; i++) {
      const value = crypto.getRandomValues(new Uint32Array(1))[0]
      if (value >= 3_600_000_000) continue
      const number = String(100_000_000 + (value % 900_000_000))
      if (!this.sql.exec("INSERT OR IGNORE INTO devices VALUES(?,?)", token, number).rowsWritten) continue
      this.sql.exec("INSERT OR REPLACE INTO quota VALUES(1,?,?)", day, count + 1)
      return number
    }
  }
  fetch(req: Request) {
    const token = req.headers.get("X-Installation") ?? ""
    if (!/^[0-9a-f]{64}$/.test(token)) return reject(403)
    const number = this.ctx.storage.transactionSync(() => this.number(token))
    if (!number) return reject(429)
    const old = this.find(number)
    if (old) {
      this.end(old)
      old.close(4001, "reconnected")
    }
    const [client, ws] = Object.values(new WebSocketPair())
    this.ctx.acceptWebSocket(ws, [number])
    const access = req.headers.get("X-MyLink-Access") === "srp1"
    const colo = req.headers.get("X-MyLink-Colo") ?? ""
    ws.serializeAttachment({ number, connected: Date.now(), access })
    send(ws, { type: "hello", number, access, ...(colo ? { colo } : {}), maxBytes: RELAY_MAX_BYTES })
    return new Response(null, { status: 101, webSocket: client })
  }
  private find(number: string) {
    return this.ctx.getWebSockets(number).find((w) => w.readyState === WebSocket.OPEN)
  }
  private peer(me: Link, route: Route) {
    const ws = this.find(route.peer)
    if (!ws) return
    const match = routesOf(state(ws)).find(
      (r) =>
        r.peer === me.number &&
        r.ticket === route.ticket &&
        r.id === route.id &&
        r.viewer !== route.viewer &&
        r.auth === route.auth &&
        r.active === route.active,
    )
    return match ? ws : undefined
  }
  private dropFast(ws: WebSocket, id?: string) {
    if (!id) {
      this.fast.delete(ws)
      return
    }
    const map = this.fast.get(ws)
    if (!map) return
    map.delete(id)
    if (map.size === 0) this.fast.delete(ws)
  }
  private end(ws: WebSocket, type = "ended", sessionId?: string) {
    const me = state(ws)
    if (!me) {
      if (!sessionId) this.fast.delete(ws)
      return
    }
    const current = routesOf(me)
    if (current.length === 0) {
      if (!sessionId) this.fast.delete(ws)
      return
    }
    const toStop = sessionId ? current.filter((r) => r.id === sessionId) : current
    if (toStop.length === 0) return
    const remaining = sessionId ? current.filter((r) => r.id !== sessionId) : []
    for (const route of toStop) {
      const cached = this.fast.get(ws)?.get(route.id)
      this.dropFast(ws, route.id)
      const peer = cached?.peer ?? this.peer(me, route)
      if (route.active) me.draining = { id: route.id, until: Date.now() + 10000 }
      if (peer) {
        this.dropFast(peer, route.id)
        if (peer.readyState === WebSocket.OPEN) {
          const other = state(peer)
          if (route.active) other.draining = me.draining
          saveRoutes(peer, other, routesOf(other).filter((r) => r.id !== route.id))
          send(peer, { type, id: route.id })
        }
      }
      send(ws, { type, id: route.id })
    }
    if (ws.readyState === WebSocket.OPEN) saveRoutes(ws, me, remaining)
  }
  private expire(ws: WebSocket) {
    const now = Date.now()
    for (const route of routesOf(state(ws))) {
      if (now >= route.expires) this.end(ws, route.active ? "idle" : "expired", route.id)
    }
  }
  private invalid(ws: WebSocket) {
    this.end(ws)
    ws.close(1008, "invalid message")
  }
  private cachePair(ws: WebSocket, peer: WebSocket, id: string, wsIsViewer: boolean, expires: number) {
    const idBytes = enc.encode(id)
    let m1 = this.fast.get(ws)
    if (!m1) this.fast.set(ws, (m1 = new Map()))
    m1.set(id, { peer, idBytes, maxBytes: wsIsViewer ? 4096 : RELAY_MAX_BYTES, expires })
    let m2 = this.fast.get(peer)
    if (!m2) this.fast.set(peer, (m2 = new Map()))
    m2.set(id, { peer: ws, idBytes, maxBytes: wsIsViewer ? RELAY_MAX_BYTES : 4096, expires })
  }
  async webSocketMessage(ws: WebSocket, raw: string | ArrayBuffer) {
    if (ws.readyState !== WebSocket.OPEN) return
    if (typeof raw !== "string") {
      const map = this.fast.get(ws)
      if (map && map.size > 0) {
        let hit: FastAssistRoute | undefined
        let sid: string | undefined
        if (map.size === 1) {
          const first = map.entries().next().value as [string, FastAssistRoute]
          if (matchPrefix(raw, first[1].idBytes)) {
            sid = first[0]
            hit = first[1]
          }
        } else if (raw.byteLength >= 36) {
          sid = dec.decode(new Uint8Array(raw, 0, 36))
          hit = map.get(sid)
        }
        if (hit && sid) {
          if (Date.now() >= hit.expires) return this.expire(ws)
          if (raw.byteLength < 61 || raw.byteLength > hit.maxBytes) return this.invalid(ws)
          if (hit.peer.readyState !== WebSocket.OPEN) return this.end(ws, "ended", sid)
          hit.peer.send(raw)
          return
        }
      }
      this.expire(ws)
      const me = state(ws)
      if (raw.byteLength < 61 || raw.byteLength > RELAY_MAX_BYTES) return this.invalid(ws)
      const session = dec.decode(new Uint8Array(raw, 0, 36))
      if (me.draining?.id === session && Date.now() < me.draining.until) return
      const r = routesOf(me).find((x) => x.id === session && x.active)
      if (!r || (r.viewer && raw.byteLength > 4096)) return this.invalid(ws)
      const peer = this.peer(me, r)
      if (!peer) return this.end(ws, "ended", session)
      this.cachePair(ws, peer, r.id, r.viewer, r.expires)
      peer.send(raw)
      return
    }
    this.expire(ws)
    const me = state(ws)
    const myRoutes = routesOf(me)
    if (raw.length > 1024) return this.invalid(ws)
    let data
    try {
      data = JSON.parse(raw)
    } catch {
      return this.invalid(ws)
    }
    if (!data || typeof data.id !== "string" || !guid.test(data.id)) return this.invalid(ws)
    const { id, type, peer, key } = data
    const r = myRoutes.find((x) => x.id === id)
    if (type === "end") {
      if (me.asking === id) {
        delete me.asking
        ws.serializeAttachment(me)
      }
      if (r) this.end(ws, "ended", id)
      return
    }
    if (type === "activity") {
      if (
        !r ||
        r.viewer ||
        !r.active ||
        !Number.isInteger(data.ageMs) ||
        data.ageMs < 0 ||
        data.ageMs > 30000
      )
        return
      const other = this.peer(me, r)
      if (!other) return this.end(ws, "ended", id)
      const link = state(other)
      const otherRoutes = routesOf(link)
      const otherRoute = otherRoutes.find((x) => x.id === id)
      if (!otherRoute) return this.end(ws, "ended", id)
      const next = Date.now() - data.ageMs + idle
      if (next > r.expires) {
        otherRoute.expires = r.expires = next
        saveRoutes(other, link, otherRoutes)
        saveRoutes(ws, me, myRoutes)
        const f1 = this.fast.get(ws)?.get(id)
        if (f1) f1.expires = next
        const f2 = this.fast.get(other)?.get(id)
        if (f2) f2.expires = next
      }
      return
    }
    // Relay only one SRP challenge and one response. No verifier, password,
    // evidence or public value is retained in durable storage or attachments.
    const evidence = (s: unknown) => typeof s === "string" && /^[A-Za-z0-9+/]{43}=$/.test(s)
    if (type === "challenge" || type === "proof") {
      if (!r || r.active) return
      const challenge = type === "challenge"
      if (
        typeof data.exchange !== "string" ||
        !/^[A-Za-z0-9+/]{512}$/.test(data.exchange) ||
        (challenge
          ? r.viewer || r.auth !== "offered" || !evidence(data.salt) || data.ticket !== r.ticket
          : !r.viewer || r.auth !== "challenged" || !evidence(data.proof))
      )
        return this.invalid(ws)
      const other = this.peer(me, r)
      if (!other) return this.end(ws, "ended", id)
      const link = state(other)
      const otherRoutes = routesOf(link)
      const otherRoute = otherRoutes.find((x) => x.id === id)
      if (!otherRoute) return this.end(ws, "ended", id)
      otherRoute.auth = r.auth = challenge ? "challenged" : "answered"
      saveRoutes(ws, me, myRoutes)
      saveRoutes(other, link, otherRoutes)
      send(
        other,
        challenge
          ? { type, id, exchange: data.exchange, salt: data.salt }
          : { type, id, exchange: data.exchange, proof: data.proof },
      )
      return
    }
    if (typeof key !== "string" || !publicKey.test(key)) return this.invalid(ws)
    if (type === "request" || type === "access") {
      const password = type === "access"
      const refuse = () => send(ws, { type: "unavailable", id })
      if (
        myRoutes.some((x) => !x.viewer || x.peer === peer || x.id === id) ||
        myRoutes.length >= MAX_VIEWER_ROUTES ||
        me.asking ||
        typeof peer !== "string" ||
        !code.test(peer) ||
        peer === me.number
      )
        return refuse()
      me.asking = id
      ws.serializeAttachment(me)
      const askLimiter = this.env.ASK_LIMIT ?? this.env.AUTH_LIMIT
      const allowed = askLimiter
        ? await askLimiter.limit({ key: "ask:" + me.number }).then(
            (result) => result.success,
            () => false,
          )
        : true
      // A cancel or reconnect may have run during rate limiting. Re-read both
      // endpoints before reserving either one.
      if (ws.readyState !== WebSocket.OPEN || state(ws).asking !== id) return
      const refreshedMe = state(ws)
      delete refreshedMe.asking
      ws.serializeAttachment(refreshedMe)
      if (!allowed) return refuse()
      const other = this.find(peer)
      if (!other) return refuse()
      this.expire(other)
      const dest = state(other)
      const now = Date.now()
      const last = this.ctx.getWebSocketAutoResponseTimestamp(other)?.getTime() ?? dest.connected
      const sourceRoutes = routesOf(refreshedMe)
      if (
        dest.asking ||
        routesOf(dest).length > 0 ||
        sourceRoutes.some((x) => !x.viewer || x.peer === peer || x.id === id) ||
        sourceRoutes.length >= MAX_VIEWER_ROUTES ||
        (password && (!refreshedMe.access || !dest.access)) ||
        now - last > 135000 ||
        now - (dest.lastOffer ?? 0) < 3500 ||
        [refreshedMe, dest].some((link) => link.draining && link.draining.id === id && link.draining.until > now)
      )
        return refuse()
      const base = {
        id,
        ticket: crypto.randomUUID(),
        active: false,
        expires: now + 45000,
        auth: password ? ("offered" as const) : undefined,
      }
      saveRoutes(ws, refreshedMe, [...sourceRoutes, { ...base, viewer: true, peer }])
      dest.lastOffer = now
      saveRoutes(other, dest, [{ ...base, viewer: false, peer: refreshedMe.number }])
      send(other, { type: password ? "accessOffer" : "offer", id, peer: refreshedMe.number, key, ticket: base.ticket })
      return
    }
    if (
      !r ||
      r.viewer ||
      r.active ||
      r.ticket !== data.ticket ||
      (r.auth
        ? type !== "grant" || r.auth !== "answered" || !evidence(data.proof) || data.control !== true
        : type !== "accept" || typeof data.control !== "boolean")
    )
      return this.invalid(ws)
    const other = this.peer(me, r)
    if (!other) return this.end(ws, "ended", id)
    const link = state(other)
    const otherRoutes = routesOf(link)
    const otherRoute = otherRoutes.find((x) => x.id === id)
    if (!otherRoute) return this.end(ws, "ended", id)
    const ready = r.auth ? "accessReady" : "ready"
    if (r.auth) otherRoute.auth = r.auth = "granted"
    r.active = otherRoute.active = true
    r.expires = otherRoute.expires = Date.now() + idle
    saveRoutes(ws, me, myRoutes)
    saveRoutes(other, link, otherRoutes)
    this.cachePair(ws, other, id, false, r.expires)
    send(ws, { type: ready, id, peer: r.peer, control: data.control })
    send(other, {
      type: ready,
      id,
      peer: me.number,
      key,
      control: data.control,
      proof: r.auth ? data.proof : undefined,
    })
  }
  webSocketClose(ws: WebSocket, code: number) {
    this.end(ws)
    if (ws.readyState === WebSocket.CLOSING && code !== 1006) ws.close(1000)
  }
  webSocketError(ws: WebSocket) {
    this.end(ws)
  }
}
