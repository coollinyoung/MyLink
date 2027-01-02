import { DurableObject } from "cloudflare:workers"

export const RELAY_MAX_BYTES = 900 * 1024

type RoomConfig = {
  id: string
  viewerToken: string
  hostToken: string
  expires: number
}

type FastPeer = {
  peer: WebSocket
  idBytes: Uint8Array
  maxBytes: number
  expires: number
}

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/
const hex64 = /^[0-9a-f]{64}$/
const enc = new TextEncoder()

function sameBytes(a: Uint8Array, b: Uint8Array): boolean {
  if (a.byteLength !== b.byteLength) return false
  let diff = 0
  for (let i = 0; i < a.byteLength; i++) diff |= a[i] ^ b[i]
  return diff === 0
}

function matchSessionPrefix(raw: ArrayBuffer, expected: Uint8Array): boolean {
  if (raw.byteLength < expected.byteLength) return false
  const head = new Uint8Array(raw, 0, expected.byteLength)
  for (let i = 0; i < expected.byteLength; i++) {
    if (head[i] !== expected[i]) return false
  }
  return true
}

// Dedicated, per-session APAC Durable Object for high-throughput desktop frames
// and low-latency input. Keeps zero SQLite state on the hot path and forwards
// binary payloads via an in-memory WebSocket map without per-frame JSON decoding.
export class RelayRoom extends DurableObject<unknown> {
  private config: RoomConfig | null = null
  private idBytes: Uint8Array | null = null
  private viewer: WebSocket | null = null
  private host: WebSocket | null = null
  private paired = false
  private fast = new Map<WebSocket, FastPeer>()

  constructor(ctx: DurableObjectState, env: unknown) {
    super(ctx, env)
    this.ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair("ping", "pong"))
  }

  private async loadConfig(): Promise<RoomConfig | null> {
    if (this.config) return this.config
    const stored = await this.ctx.storage.get<RoomConfig>("cfg")
    if (stored) {
      this.config = stored
      this.idBytes = enc.encode(stored.id)
    }
    return this.config
  }

  private bindPair() {
    this.fast.clear()
    if (!this.config || !this.idBytes) return
    if (this.viewer?.readyState === WebSocket.OPEN && this.host?.readyState === WebSocket.OPEN) {
      this.fast.set(this.viewer, {
        peer: this.host,
        idBytes: this.idBytes,
        maxBytes: 4096,
        expires: this.config.expires,
      })
      this.fast.set(this.host, {
        peer: this.viewer,
        idBytes: this.idBytes,
        maxBytes: RELAY_MAX_BYTES,
        expires: this.config.expires,
      })
      if (!this.paired) {
        this.paired = true
        this.viewer.send("ready")
        this.host.send("ready")
      }
    }
  }

  private rebuildFromHibernation() {
    if (!this.config || !this.idBytes) return
    if (this.viewer && this.host) return
    for (const ws of this.ctx.getWebSockets()) {
      if (ws.readyState !== WebSocket.OPEN) continue
      const att = ws.deserializeAttachment() as { role?: "v" | "h" } | null
      if (att?.role === "v") this.viewer = ws
      else if (att?.role === "h") this.host = ws
    }
    this.bindPair()
  }

  async fetch(request: Request): Promise<Response> {
    const url = new URL(request.url)
    if (request.method === "POST" && url.pathname === "/init") {
      const body = (await request.json()) as Partial<RoomConfig>
      if (
        typeof body.id !== "string" ||
        !uuid.test(body.id) ||
        typeof body.viewerToken !== "string" ||
        !hex64.test(body.viewerToken) ||
        typeof body.hostToken !== "string" ||
        !hex64.test(body.hostToken) ||
        typeof body.expires !== "number"
      )
        return new Response(null, { status: 400 })
      const cfg: RoomConfig = {
        id: body.id,
        viewerToken: body.viewerToken,
        hostToken: body.hostToken,
        expires: body.expires,
      }
      this.config = cfg
      this.idBytes = enc.encode(cfg.id)
      await this.ctx.storage.put("cfg", cfg)
      return Response.json({ ok: true })
    }

    if (request.headers.get("Upgrade")?.toLowerCase() !== "websocket")
      return new Response(null, { status: 426 })

    const cfg = await this.loadConfig()
    if (!cfg || Date.now() >= cfg.expires) return new Response(null, { status: 403 })

    const role = url.searchParams.get("role")
    const token = request.headers.get("X-MyLink-Relay") ?? ""
    if ((role !== "v" && role !== "h") || !hex64.test(token))
      return new Response(null, { status: 403 })

    const expected = role === "v" ? cfg.viewerToken : cfg.hostToken
    if (!sameBytes(enc.encode(token), enc.encode(expected)))
      return new Response(null, { status: 403 })

    const existing = role === "v" ? this.viewer : this.host
    if (existing && existing.readyState === WebSocket.OPEN) {
      try {
        existing.close(4001, "replaced")
      } catch {
        // ignore
      }
    }

    const { 0: client, 1: server } = new WebSocketPair()
    this.ctx.acceptWebSocket(server, [role])
    server.serializeAttachment({ role })
    if (role === "v") this.viewer = server
    else this.host = server
    this.bindPair()
    return new Response(null, { status: 101, webSocket: client })
  }

  async webSocketMessage(ws: WebSocket, raw: string | ArrayBuffer) {
    if (typeof raw === "string") {
      if (raw === "ping" && ws.readyState === WebSocket.OPEN) ws.send("pong")
      return
    }
    let entry = this.fast.get(ws)
    if (!entry) {
      await this.loadConfig()
      this.rebuildFromHibernation()
      entry = this.fast.get(ws)
      if (!entry) return
    }
    if (Date.now() >= entry.expires) {
      this.shutdown()
      return
    }
    if (raw.byteLength < 61 || raw.byteLength > entry.maxBytes) {
      this.shutdown()
      return
    }
    if (!matchSessionPrefix(raw, entry.idBytes)) return
    if (entry.peer.readyState === WebSocket.OPEN) {
      entry.peer.send(raw)
    } else {
      this.shutdown()
    }
  }

  webSocketClose(ws: WebSocket) {
    this.cleanup(ws)
  }

  webSocketError(ws: WebSocket) {
    this.cleanup(ws)
  }

  private cleanup(ws: WebSocket) {
    if (this.viewer === ws) this.viewer = null
    if (this.host === ws) this.host = null
    this.fast.clear()
    this.shutdown()
  }

  private shutdown() {
    this.fast.clear()
    this.paired = false
    for (const sock of [this.viewer, this.host]) {
      if (sock && sock.readyState === WebSocket.OPEN) {
        try {
          sock.close(1000, "ended")
        } catch {
          // ignore
        }
      }
    }
    this.viewer = null
    this.host = null
  }
}
