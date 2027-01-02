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
}
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/
const key = /^[A-Za-z0-9+/]{122}==$/
const enc = new TextEncoder()
const state = (ws: WebSocket): DesktopLink => ws.deserializeAttachment()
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
  private fast = new Map<WebSocket, FastRoute>()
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

  private other(link: DesktopLink) {
    const route = link.route!
    return this.sockets(route.peer).find((ws) => {
      const peer = state(ws)
      return this.compatible(link, peer) && peer.route?.id === route.id &&
        peer.route.peer === link.id && peer.route.viewer !== route.viewer
    })
  }

  stop(ws: WebSocket, reason = "ended") {
    const cached = this.fast.get(ws)
    if (cached) {
      this.fast.delete(ws)
      this.fast.delete(cached.peer)
    }
    const link = state(ws)
    if (!link.route) return
    const id = link.route.id
    const other = this.other(link)
    if (other) {
      this.fast.delete(other)
      const peer = state(other)
      delete peer.route
      other.serializeAttachment(peer)
      send(other, reason, id)
    }
    if (ws.readyState === WebSocket.OPEN) {
      delete link.route
      ws.serializeAttachment(link)
      send(ws, reason, id)
    }
  }

  expire(ws: WebSocket, now: number) {
    const route = state(ws).route
    if (!route) return
    if (route.until <= now) this.stop(ws, "expired")
    else if (route.idleUntil !== undefined && route.idleUntil <= now) this.stop(ws, "idle")
  }

  async message(ws: WebSocket, raw: string | ArrayBuffer, now = Date.now()) {
    // Hot path: forward active binary desktop frames using in-memory peer cache
    // without JSON attachment deserialization or TextDecoder allocation.
    if (typeof raw !== "string") {
      const hit = this.fast.get(ws)
      if (hit) {
        if (hit.until <= now || (hit.idleUntil !== undefined && hit.idleUntil <= now))
          return this.expire(ws, now)
        if (raw.byteLength < 61 || raw.byteLength > hit.maxBytes) return this.stop(ws)
        if (!matchPrefix(raw, hit.idBytes)) return
        if (hit.peer.readyState !== WebSocket.OPEN) return this.stop(ws)
        hit.peer.send(raw)
        return
      }
      this.expire(ws, now)
      const me = state(ws)
      if (!this.eligible(me) || me.expires <= now || ws.readyState !== WebSocket.OPEN)
        return ws.close(4001, "desktop unavailable")
      const route = me.route
      if (!route?.active) return
      const maxBytes = route.viewer ? 4096 : RELAY_MAX_BYTES
      if (raw.byteLength < 61 || raw.byteLength > maxBytes) return this.stop(ws)
      const idBytes = enc.encode(route.id)
      if (!matchPrefix(raw, idBytes)) return
      const peer = this.other(me)
      if (!peer || !state(peer).route?.active) return this.stop(ws)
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
    if (type === "end" && me.route?.id === id) return this.stop(ws)
    // Only the sharing device can attest to applied input or playback.
    // Neither encrypted frames, direct-route leases nor viewer requests count.
    if (type === "activity") {
      const route = me.route
      const age = msg.ageMs
      if (!route?.active || route.viewer || route.id !== id || !route.idleMinutes ||
          !Number.isInteger(age) || age < 0 || age > 30_000) return
      const deadline = now - age + route.idleMinutes * 60_000
      if (deadline <= (route.idleUntil ?? 0)) return
      const other = this.other(me)
      if (!other) return this.stop(ws)
      const peerLink = state(other)
      if (!peerLink.route?.active) return this.stop(ws)
      route.idleUntil = peerLink.route.idleUntil = deadline
      ws.serializeAttachment(me)
      other.serializeAttachment(peerLink)
      const f1 = this.fast.get(ws)
      if (f1) f1.idleUntil = deadline
      const f2 = this.fast.get(other)
      if (f2) f2.idleUntil = deadline
      return
    }
    if (typeof msg.key !== "string" || !key.test(msg.key)) return send(ws, "unavailable", id)
    if (type === "request") {
      if (typeof peer !== "string" || !uuid.test(peer) || peer === me.id ||
          now - (me.lastRequest ?? 0) < 3000) return send(ws, "unavailable", id)
      me.lastRequest = now
      ws.serializeAttachment(me)
      const source = this.sockets(me.id)
      const targets = this.sockets(peer)
      for (const s of [...source, ...targets]) this.expire(s, now)
      const target = targets.find((s) => {
        const p = state(s)
        return this.compatible(me, p) && p.expires > now
      })
      if (!target || [...source, ...targets].some((s) => !!state(s).route))
        return send(ws, "unavailable", id)
      const receiver = state(target)
      const until = Math.min(now + 45000, me.expires, receiver.expires)
      me.route = { id, peer, viewer: true, active: false, until }
      receiver.route = { id, peer: me.id, viewer: false, active: false, until }
      ws.serializeAttachment(me)
      target.serializeAttachment(receiver)
      send(target, "offer", id, { peer: me.id, key: msg.key })
      return
    }
    if (type !== "accept" || !me.route || me.route.id !== id || me.route.viewer || me.route.active)
      return send(ws, "unavailable", id)
    const target = this.other(me)
    if (!target) return this.stop(ws)
    const viewer = state(target)
    // Older hosts cannot identify activity. Preserve their previous time limit.
    const { idleMinutes } = msg
    if (idleMinutes !== undefined &&
        (!Number.isInteger(idleMinutes) || idleMinutes < 0 || idleMinutes > 1440))
      return this.stop(ws, "unavailable")
    const until = Math.min(me.expires, viewer.expires, idleMinutes === undefined ? now + 30 * 60_000 : Infinity)
    const limits = { active: true, until, idleMinutes, idleUntil: idleMinutes ? now + idleMinutes * 60_000 : undefined }
    me.route = { ...me.route, ...limits }
    viewer.route = { ...viewer.route!, ...limits }
    ws.serializeAttachment(me)
    target.serializeAttachment(viewer)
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
    this.fast.set(ws, { peer, idBytes, maxBytes: wsIsViewer ? 4096 : RELAY_MAX_BYTES, until, idleUntil })
    this.fast.set(peer, { peer: ws, idBytes, maxBytes: wsIsViewer ? RELAY_MAX_BYTES : 4096, until, idleUntil })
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
