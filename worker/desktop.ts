import { RELAY_MAX_BYTES } from "./relay"

// A desktop session binds two specific, already authenticated Windows sockets.
// Keep only routing metadata in the hibernation attachment. No screen or input
// data is written to the registry, nor is it broadcast to directory subscribers.
type Route = {
  id: string; peer: string; viewer: boolean; active: boolean
  until: number // Offer, legacy session or authentication deadline. Never extended.
  idleMinutes?: number
  idleUntil?: number
}
type FastRoute = {
  peer: WebSocket
  idBytes: Uint8Array
  maxBytes: number
  until: number
  idleUntil?: number
}
export type DesktopLink = {
  id: string
  space: string
  expires: number
  sessionHash?: string
  deviceControl?: boolean
  desktop?: boolean
  account?: string
  lastRequest?: number
  route?: Route
  routes?: Route[]
}
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/
const key = /^[A-Za-z0-9+/]{122}==$/
const MAX_VIEWER_ROUTES = 8
const enc = new TextEncoder()
const dec = new TextDecoder()
const state = (ws: WebSocket): DesktopLink => ws.deserializeAttachment()
function routesOf(link: DesktopLink): Route[] {
  if (link.routes) return link.routes
  return link.route ? [link.route] : []
}
function saveRoutes(ws: WebSocket, link: DesktopLink, list: Route[]) {
  delete link.route
  if (list.length > 0) link.routes = list
  else delete link.routes
  ws.serializeAttachment(link)
}
function send(ws: WebSocket, type: string, id: string, extra = {}) {
  if (ws.readyState === WebSocket.OPEN) ws.send("desk:" + JSON.stringify({ type, id, ...extra }))
}
function matchPrefix(raw: ArrayBuffer, expected: Uint8Array): boolean {
  if (raw.byteLength < expected.byteLength) return false
  const head = new Uint8Array(raw, 0, expected.byteLength)
  for (let i = 0; i < expected.byteLength; i++) {
    if (head[i] !== expected[i]) return false
  }
  return true
}
function randomHex32(): string {
  return [...crypto.getRandomValues(new Uint8Array(32))].map((b) => b.toString(16).padStart(2, "0")).join("")
}

export type RelayInit = (id: string, viewerToken: string, hostToken: string, expires: number) => Promise<boolean>

export class DesktopRelay {
  private fast = new Map<WebSocket, Map<string, FastRoute>>()
  constructor(private ctx: DurableObjectState, private account?: string, private initRelay?: RelayInit) {}

  private sockets(id: string) {
    return this.ctx.getWebSockets("d:" + id).filter((w) => w.readyState === WebSocket.OPEN)
  }

  private eligible(link: DesktopLink) {
    return !!link.sessionHash && !!this.account && link.account === this.account &&
      (link.deviceControl || link.desktop)
  }

  private compatible(a: DesktopLink, b: DesktopLink) {
    // Keep the older email-only clients isolated from device-based offers.
    return a.space === b.space && !!a.deviceControl === !!b.deviceControl &&
      this.eligible(a) && this.eligible(b)
  }

  private other(link: DesktopLink, route: Route) {
    return this.sockets(route.peer).find((ws) => {
      const peer = state(ws)
      return this.compatible(link, peer) && routesOf(peer).some((r) =>
        r.id === route.id && r.peer === link.id && r.viewer !== route.viewer)
    })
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

  stop(ws: WebSocket, reason = "ended", sessionId?: string) {
    const link = state(ws)
    const current = routesOf(link)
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
      const other = cached?.peer ?? this.other(link, route)
      if (other) {
        this.dropFast(other, route.id)
        if (other.readyState === WebSocket.OPEN) {
          const peer = state(other)
          saveRoutes(other, peer, routesOf(peer).filter((r) => r.id !== route.id))
          send(other, reason, route.id)
        }
      }
      if (ws.readyState === WebSocket.OPEN) send(ws, reason, route.id)
    }
    if (ws.readyState === WebSocket.OPEN) saveRoutes(ws, link, remaining)
  }

  expire(ws: WebSocket, now: number) {
    const list = routesOf(state(ws))
    for (const route of list) {
      if (route.until <= now) this.stop(ws, "expired", route.id)
      else if (route.idleUntil !== undefined && route.idleUntil <= now) this.stop(ws, "idle", route.id)
    }
  }

  async message(ws: WebSocket, raw: string | ArrayBuffer, now = Date.now()) {
    // Hot path: forward active binary desktop frames using in-memory peer cache
    // without JSON attachment deserialization. Supports both single-route and
    // multi-tab viewer multiplexing by 36-byte session GUID prefix.
    if (typeof raw !== "string") {
      const map = this.fast.get(ws)
      if (map && map.size > 0) {
        let hit: FastRoute | undefined
        let sid: string | undefined
        if (map.size === 1) {
          const first = map.entries().next().value as [string, FastRoute]
          if (matchPrefix(raw, first[1].idBytes)) {
            sid = first[0]
            hit = first[1]
          }
        } else if (raw.byteLength >= 36) {
          sid = dec.decode(new Uint8Array(raw, 0, 36))
          hit = map.get(sid)
        }
        if (hit && sid) {
          if (hit.until <= now || (hit.idleUntil !== undefined && hit.idleUntil <= now))
            return this.expire(ws, now)
          if (raw.byteLength < 61 || raw.byteLength > hit.maxBytes) return this.stop(ws, "ended", sid)
          if (hit.peer.readyState !== WebSocket.OPEN) return this.stop(ws, "ended", sid)
          hit.peer.send(raw)
          return
        }
      }
      this.expire(ws, now)
      const me = state(ws)
      if (!this.eligible(me) || me.expires <= now || ws.readyState !== WebSocket.OPEN)
        return ws.close(4001, "desktop unavailable")
      if (raw.byteLength < 61) return
      const sid = dec.decode(new Uint8Array(raw, 0, 36))
      const route = routesOf(me).find((r) => r.id === sid && r.active)
      if (!route) return
      const maxBytes = route.viewer ? 4096 : RELAY_MAX_BYTES
      if (raw.byteLength > maxBytes) return this.stop(ws, "ended", sid)
      const peer = this.other(me, route)
      if (!peer || !routesOf(state(peer)).some((r) => r.id === sid && r.active))
        return this.stop(ws, "ended", sid)
      this.cachePair(ws, peer, route.id, route.viewer, route.until, route.idleUntil)
      peer.send(raw)
      return
    }
    this.expire(ws, now)
    const me = state(ws)
    if (!this.eligible(me) || me.expires <= now || ws.readyState !== WebSocket.OPEN)
      return ws.close(4001, "desktop unavailable")
    if (raw.length > 512) return ws.close(1008, "invalid signal")
    let msg
    try {
      msg = JSON.parse(raw.slice(5))
    } catch {
      return ws.close(1008, "invalid signal")
    }
    if (typeof msg?.id !== "string" || !uuid.test(msg.id)) return ws.close(1008, "bad id")
    const { id, peer, type } = msg
    const myRoutes = routesOf(me)
    const matched = myRoutes.find((r) => r.id === id)
    if (type === "end" && matched) return this.stop(ws, "ended", id)
    // Only the sharing device can attest to applied input or playback.
    // Neither encrypted frames, direct-route leases nor viewer requests count.
    if (type === "activity") {
      const age = msg.ageMs
      if (!matched?.active || matched.viewer || !matched.idleMinutes ||
          !Number.isInteger(age) || age < 0 || age > 30_000) return
      const deadline = now - age + matched.idleMinutes * 60_000
      if (deadline <= (matched.idleUntil ?? 0)) return
      const other = this.other(me, matched)
      if (!other) return this.stop(ws, "ended", id)
      const peerLink = state(other)
      const peerRoutes = routesOf(peerLink)
      const peerRoute = peerRoutes.find((r) => r.id === id && r.active)
      if (!peerRoute) return this.stop(ws, "ended", id)
      matched.idleUntil = peerRoute.idleUntil = deadline
      saveRoutes(ws, me, myRoutes)
      saveRoutes(other, peerLink, peerRoutes)
      const f1 = this.fast.get(ws)?.get(id)
      if (f1) f1.idleUntil = deadline
      const f2 = this.fast.get(other)?.get(id)
      if (f2) f2.idleUntil = deadline
      return
    }
    if (typeof msg.key !== "string" || !key.test(msg.key)) return send(ws, "unavailable", id)
    if (type === "request") {
      if (typeof peer !== "string" || !uuid.test(peer) || peer === me.id ||
          now - (me.lastRequest ?? 0) < 1000) return send(ws, "unavailable", id)
      me.lastRequest = now
      ws.serializeAttachment(me)
      const source = this.sockets(me.id)
      const targets = this.sockets(peer)
      for (const s of [...source, ...targets]) this.expire(s, now)
      const target = targets.find((s) => {
        const p = state(s)
        return this.compatible(me, p) && p.expires > now
      })
      const sourceRoutes = source.flatMap((s) => routesOf(state(s)))
      const sourceBusy = sourceRoutes.some((r) => !r.viewer || r.peer === peer || r.id === id) ||
        sourceRoutes.length >= MAX_VIEWER_ROUTES
      const targetBusy = targets.some((s) => routesOf(state(s)).length > 0)
      if (!target || sourceBusy || targetBusy)
        return send(ws, "unavailable", id)
      const receiver = state(target)
      const until = Math.min(now + 45000, me.expires, receiver.expires)
      const refreshedMe = state(ws)
      saveRoutes(ws, refreshedMe, [...routesOf(refreshedMe), { id, peer, viewer: true, active: false, until }])
      saveRoutes(target, receiver, [{ id, peer: me.id, viewer: false, active: false, until }])
      send(target, "offer", id, { peer: me.id, key: msg.key })
      return
    }
    if (type !== "accept" || !matched || matched.viewer || matched.active)
      return send(ws, "unavailable", id)
    const target = this.other(me, matched)
    if (!target) return this.stop(ws, "ended", id)
    const viewer = state(target)
    const viewerRoutes = routesOf(viewer)
    const viewerRoute = viewerRoutes.find((r) => r.id === id && r.viewer && !r.active)
    if (!viewerRoute) return this.stop(ws, "ended", id)
    // Older hosts cannot identify activity. Preserve their previous time limit.
    const { idleMinutes } = msg
    if (idleMinutes !== undefined &&
        (!Number.isInteger(idleMinutes) || idleMinutes < 0 || idleMinutes > 1440))
      return this.stop(ws, "unavailable", id)
    const until = Math.min(me.expires, viewer.expires, idleMinutes === undefined ? now + 30 * 60_000 : Infinity)
    const limits = { active: true, until, idleMinutes, idleUntil: idleMinutes ? now + idleMinutes * 60_000 : undefined }
    Object.assign(matched, limits)
    Object.assign(viewerRoute, limits)
    saveRoutes(ws, me, myRoutes)
    saveRoutes(target, viewer, viewerRoutes)
    this.cachePair(ws, target, id, false, until, limits.idleUntil)
    let viewerToken: string | undefined
    let hostToken: string | undefined
    if (this.initRelay) {
      const vt = randomHex32()
      const ht = randomHex32()
      const relayExpiry = Math.min(until, now + 12 * 60 * 60_000)
      try {
        if (await this.initRelay(id, vt, ht, relayExpiry)) {
          viewerToken = vt
          hostToken = ht
        }
      } catch {
        // Fall back seamlessly to primary /api/live relay.
      }
    }
    send(target, "ready", id, { peer: me.id, key: msg.key, idleMinutes, ...(viewerToken ? { relayToken: viewerToken } : {}) })
    send(ws, "ready", id, { peer: viewer.id, idleMinutes, ...(hostToken ? { relayToken: hostToken } : {}) })
  }

  private cachePair(ws: WebSocket, peer: WebSocket, id: string, wsIsViewer: boolean, until: number, idleUntil?: number) {
    const idBytes = enc.encode(id)
    let m1 = this.fast.get(ws)
    if (!m1) this.fast.set(ws, (m1 = new Map()))
    m1.set(id, { peer, idBytes, maxBytes: wsIsViewer ? 4096 : RELAY_MAX_BYTES, until, idleUntil })
    let m2 = this.fast.get(peer)
    if (!m2) this.fast.set(peer, (m2 = new Map()))
    m2.set(id, { peer: ws, idBytes, maxBytes: wsIsViewer ? RELAY_MAX_BYTES : 4096, until, idleUntil })
  }
}

// An existing deployment may have sessions from before sign-in provenance was
// recorded. The deployer can attest a list of already verified device IDs.
// Only the sessions that predate that attestation are eligible. No HTTP route
// accepts an attestation, and the authorization cannot survive session rotation.
export function upgradeDesktopSessions(
  sql: SqlStorage, instance: string, account: string, approval: string, now = Date.now(),
) {
  const [service, stamp, ...devices] = approval.split(",")
  const cutoff = Number(stamp)
  if (service !== instance || !Number.isSafeInteger(cutoff) || now < cutoff || now - cutoff > 600_000 ||
      !devices.length || devices.length > 64 || devices.some(id => !uuid.test(id))) return
  for (const id of devices) {
    sql.exec(
      `INSERT OR IGNORE INTO desktop_sessions(device,session,account)
       SELECT id,session,? FROM devices WHERE id=? AND session IS NOT NULL AND expires>? AND expires<=?`,
      account, id, now, cutoff + 7 * 86_400_000,
    )
  }
}
