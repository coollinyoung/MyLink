using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using SIPSorcery.Net;

namespace MyLink;

// Cross-Internet WebRTC ICE + DTLS + SCTP DataChannel P2P transport (Plan D-1).
// Exchanges ephemeral SDP & trickle ICE candidates inside the already-authenticated
// MyLink relay channel and layers MyLink's own call-bound DesktopCipher on top of DTLS.
internal sealed class DesktopP2p : IDirectRoute
{
    internal static readonly string[] DefaultIceServers =
    [
        "stun:stun.cloudflare.com:3478",
        "stun:stun.l.google.com:19302",
        "stun:stun1.l.google.com:19302"
    ];

    private const int ChunkBytes = 48 * 1024;
    private const int MaxSignalBytes = 3900;
    private const int MaxCandidates = 24;
    private const ulong MaxBufferedBytes = 512 * 1024;

    private sealed record SessionMsg(int Attempt, string Key, string Sdp);
    private sealed record IceMsg(int Attempt, string Candidate, string? Mid, ushort Line);

    private readonly bool viewer;
    private readonly int attempt;
    private readonly Func<byte[], Task> sendSignal;
    private readonly string[] iceServers;
    private readonly DesktopCipher cipher;
    private readonly SemaphoreSlim writing = new(1);
    private readonly CancellationTokenSource stopped = new();
    private readonly TaskCompletionSource<bool> channelOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<SessionMsg> answerReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = true
    });
    private readonly object rxGate = new();
    private readonly MemoryStream rxBuffer = new();
    private readonly object iceGate = new();
    private readonly List<RTCIceCandidateInit> pendingRemoteIce = [];

    private RTCPeerConnection? pc;
    private RTCDataChannel? dc;
    private bool remoteDescSet;
    private int sentCandidates;
    private int receivedCandidates;
    private bool disposed;

    public bool IsP2p => true;
    public bool SupportsRetry => true;
    public bool Extended => false;
    public DesktopLan.Route Selected { get; private set; } = new(IPAddress.Any, IPAddress.Any, Routed: true, Mbps: 100);
    internal int Attempt => attempt;

    internal DesktopP2p(Guid instance, Guid id, bool viewer, int attempt, Func<byte[], Task> sendSignal, string[]? iceServers = null)
    {
        this.viewer = viewer;
        this.attempt = attempt;
        this.sendSignal = sendSignal;
        this.iceServers = iceServers ?? DefaultIceServers;
        cipher = new DesktopCipher(instance, id, viewer);
    }

    private RTCPeerConnection CreatePeerConnection()
    {
        var config = new RTCConfiguration
        {
            iceServers = iceServers.Select(u => new RTCIceServer { urls = u }).ToList()
        };
        var conn = new RTCPeerConnection(config);
        conn.onicecandidate += candidate =>
        {
            if (disposed || candidate == null) return;
            var text = candidate.candidate;
            if (string.IsNullOrWhiteSpace(text) || text.Length > 512) return;
            if (!text.StartsWith("candidate:", StringComparison.OrdinalIgnoreCase))
                text = "candidate:" + text;
            if (Interlocked.Increment(ref sentCandidates) > MaxCandidates) return;
            var payload = EncodeSignal(DesktopLan.P2pIce, new IceMsg(attempt, text, candidate.sdpMid, candidate.sdpMLineIndex));
            if (payload.Length <= MaxSignalBytes)
                _ = SafeSendSignal(payload);
        };
        conn.onconnectionstatechange += state =>
        {
            if (state is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed or RTCPeerConnectionState.disconnected)
            {
                channelOpen.TrySetResult(false);
                incoming.Writer.TryComplete();
            }
        };
        return conn;
    }

    private void AttachChannel(RTCDataChannel channel)
    {
        if (disposed || dc != null) return;
        dc = channel;
        channel.onopen += () => channelOpen.TrySetResult(true);
        channel.onclose += () =>
        {
            channelOpen.TrySetResult(false);
            incoming.Writer.TryComplete();
        };
        channel.onerror += _ =>
        {
            channelOpen.TrySetResult(false);
            incoming.Writer.TryComplete();
        };
        channel.onmessage += OnChannelMessage;
        if (channel.readyState == RTCDataChannelState.open)
            channelOpen.TrySetResult(true);
    }

    private void OnChannelMessage(RTCDataChannel channel, DataChannelPayloadProtocols protocol, byte[] data)
    {
        if (disposed || data == null || data.Length == 0) return;
        lock (rxGate)
        {
            if (disposed) return;
            rxBuffer.Write(data, 0, data.Length);
            var span = rxBuffer.GetBuffer().AsSpan(0, (int)rxBuffer.Length);
            int offset = 0;
            while (span.Length - offset >= 4)
            {
                int size = BinaryPrimitives.ReadInt32BigEndian(span.Slice(offset, 4));
                if (size <= 60 || size > DesktopVideo.Limit + 60)
                {
                    incoming.Writer.TryComplete(new InvalidDataException("Invalid P2P frame length"));
                    return;
                }
                if (span.Length - offset - 4 < size) break;
                var packet = span.Slice(offset + 4, size).ToArray();
                offset += 4 + size;
                incoming.Writer.TryWrite(packet);
            }
            if (offset > 0)
            {
                int remaining = (int)rxBuffer.Length - offset;
                if (remaining > 0)
                {
                    var buf = rxBuffer.GetBuffer();
                    Buffer.BlockCopy(buf, offset, buf, 0, remaining);
                }
                rxBuffer.SetLength(remaining);
            }
            else if (rxBuffer.Length > DesktopVideo.Limit + 128)
            {
                incoming.Writer.TryComplete(new InvalidDataException("P2P receive buffer overflow"));
            }
        }
    }

    private static string CompactSdp(string sdp)
    {
        // Strip embedded a=candidate lines when trickle ICE carries them individually,
        // keeping the SDP compact enough for the 4 KiB viewer signaling ceiling.
        var lines = sdp.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !l.StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase));
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static byte[] EncodeSignal<T>(byte marker, T value) =>
        [marker, .. JsonSerializer.SerializeToUtf8Bytes(value)];

    private async Task SafeSendSignal(byte[] payload)
    {
        if (disposed) return;
        try { await sendSignal(payload).ConfigureAwait(false); }
        catch { /* Relay error is handled by main call lifecycle */ }
    }

    internal async Task<bool> ConnectAsViewer(CancellationToken ct = default)
    {
        if (!viewer || disposed) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token, ct);
        timeout.CancelAfter(8500);
        try
        {
            pc = CreatePeerConnection();
            var channel = await pc.createDataChannel("mylink", new RTCDataChannelInit { ordered = true }).ConfigureAwait(false);
            AttachChannel(channel);
            var offer = pc.createOffer(null);
            await pc.setLocalDescription(offer).ConfigureAwait(false);

            var sdp = offer.sdp ?? "";
            var packet = EncodeSignal(DesktopLan.P2pOffer, new SessionMsg(attempt, cipher.PublicKey, sdp));
            if (packet.Length > MaxSignalBytes)
                packet = EncodeSignal(DesktopLan.P2pOffer, new SessionMsg(attempt, cipher.PublicKey, CompactSdp(sdp)));
            if (packet.Length > MaxSignalBytes) return false;
            await sendSignal(packet).ConfigureAwait(false);

            var answer = await answerReceived.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            lock (cipher) cipher.Connect(answer.Key);
            var setResult = pc.setRemoteDescription(new RTCSessionDescriptionInit
            {
                type = RTCSdpType.answer,
                sdp = answer.Sdp
            });
            if (setResult != SetDescriptionResultEnum.OK) return false;
            FlushPendingRemoteIce();

            if (!await channelOpen.Task.WaitAsync(timeout.Token).ConfigureAwait(false)) return false;
            return await ProveKeys(timeout.Token).ConfigureAwait(false);
        }
        catch { return false; }
    }

    internal async Task<bool> ConnectAsHost(byte[] offerPacket, CancellationToken ct = default)
    {
        if (viewer || disposed || offerPacket.Length is < 2 or > MaxSignalBytes || offerPacket[0] != DesktopLan.P2pOffer)
            return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token, ct);
        timeout.CancelAfter(8500);
        try
        {
            var msg = JsonSerializer.Deserialize<SessionMsg>(offerPacket.AsSpan(1));
            if (msg == null || msg.Attempt != attempt || msg.Key is not { Length: 124 } || string.IsNullOrWhiteSpace(msg.Sdp))
                return false;
            lock (cipher) cipher.Connect(msg.Key);
            pc = CreatePeerConnection();
            pc.ondatachannel += AttachChannel;

            var setResult = pc.setRemoteDescription(new RTCSessionDescriptionInit
            {
                type = RTCSdpType.offer,
                sdp = msg.Sdp
            });
            if (setResult != SetDescriptionResultEnum.OK) return false;
            FlushPendingRemoteIce();

            var answer = pc.createAnswer(null);
            await pc.setLocalDescription(answer).ConfigureAwait(false);

            var sdp = answer.sdp ?? "";
            var packet = EncodeSignal(DesktopLan.P2pAnswer, new SessionMsg(attempt, cipher.PublicKey, sdp));
            if (packet.Length > MaxSignalBytes)
                packet = EncodeSignal(DesktopLan.P2pAnswer, new SessionMsg(attempt, cipher.PublicKey, CompactSdp(sdp)));
            if (packet.Length > MaxSignalBytes) return false;
            await sendSignal(packet).ConfigureAwait(false);

            if (!await channelOpen.Task.WaitAsync(timeout.Token).ConfigureAwait(false)) return false;
            return await ProveKeys(timeout.Token).ConfigureAwait(false);
        }
        catch { return false; }
    }

    internal static int PeekAttempt(byte[] packet)
    {
        if (packet.Length is < 2 or > MaxSignalBytes) return 0;
        try
        {
            using var doc = JsonDocument.Parse(packet.AsMemory(1));
            return doc.RootElement.TryGetProperty("Attempt", out var prop) && prop.TryGetInt32(out int n) && n > 0 ? n : 0;
        }
        catch { return 0; }
    }

    internal void ReceiveAnswer(byte[] packet)
    {
        if (!viewer || disposed || packet.Length is < 2 or > MaxSignalBytes || packet[0] != DesktopLan.P2pAnswer) return;
        try
        {
            var msg = JsonSerializer.Deserialize<SessionMsg>(packet.AsSpan(1));
            if (msg != null && msg.Attempt == attempt && msg.Key is { Length: 124 } && !string.IsNullOrWhiteSpace(msg.Sdp))
                answerReceived.TrySetResult(msg);
        }
        catch { }
    }

    internal void ReceiveIce(byte[] packet)
    {
        if (disposed || packet.Length is < 2 or > MaxSignalBytes || packet[0] != DesktopLan.P2pIce) return;
        if (Interlocked.Increment(ref receivedCandidates) > MaxCandidates) return;
        try
        {
            var msg = JsonSerializer.Deserialize<IceMsg>(packet.AsSpan(1));
            if (msg == null || msg.Attempt != attempt || string.IsNullOrWhiteSpace(msg.Candidate) || msg.Candidate.Length > 512)
                return;
            var init = new RTCIceCandidateInit
            {
                candidate = msg.Candidate,
                sdpMid = msg.Mid,
                sdpMLineIndex = msg.Line
            };
            bool applyNow;
            lock (iceGate)
            {
                applyNow = remoteDescSet;
                if (!applyNow) pendingRemoteIce.Add(init);
            }
            if (applyNow) pc?.addIceCandidate(init);
        }
        catch { }
    }

    private void FlushPendingRemoteIce()
    {
        List<RTCIceCandidateInit> toApply;
        lock (iceGate)
        {
            remoteDescSet = true;
            toApply = [.. pendingRemoteIce];
            pendingRemoteIce.Clear();
        }
        foreach (var item in toApply)
        {
            try { pc?.addIceCandidate(item); }
            catch { }
        }
    }

    private async Task<bool> ProveKeys(CancellationToken ct)
    {
        if (viewer) await Write([1], ct).ConfigureAwait(false);
        var proof = await Read(1, ct).ConfigureAwait(false);
        if (proof.Length != 1 || proof[0] != (viewer ? 2 : 1)) return false;
        if (!viewer) await Write([2], ct).ConfigureAwait(false);
        return true;
    }

    public async Task Write(byte[] payload, CancellationToken ct = default)
    {
        if (disposed) throw new IOException("P2P closed");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token, ct);
        limit.CancelAfter(3000);
        await writing.WaitAsync(limit.Token).ConfigureAwait(false);
        try
        {
            var channel = dc;
            if (disposed || channel is not { readyState: RTCDataChannelState.open })
                throw new IOException("P2P channel not open");
            byte[] packet;
            lock (cipher) packet = cipher.Seal(payload);
            var frame = new byte[4 + packet.Length];
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), packet.Length);
            Buffer.BlockCopy(packet, 0, frame, 4, packet.Length);

            for (int offset = 0; offset < frame.Length; offset += ChunkBytes)
            {
                while (channel.bufferedAmount > MaxBufferedBytes)
                {
                    if (disposed || channel.readyState != RTCDataChannelState.open)
                        throw new IOException("P2P channel closed");
                    await Task.Delay(4, limit.Token).ConfigureAwait(false);
                }
                int count = Math.Min(ChunkBytes, frame.Length - offset);
                byte[] slice;
                if (offset == 0 && count == frame.Length) slice = frame;
                else
                {
                    slice = new byte[count];
                    Buffer.BlockCopy(frame, offset, slice, 0, count);
                }
                channel.send(slice);
            }
        }
        finally { writing.Release(); }
    }

    public async Task<byte[]> Read(int maximum, CancellationToken ct = default)
    {
        if (disposed) throw new IOException("P2P closed");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token, ct);
        limit.CancelAfter(4000);
        byte[] packet;
        try
        {
            packet = await incoming.Reader.ReadAsync(limit.Token).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new IOException("P2P channel closed");
        }
        if (packet.Length <= 60 || packet.Length > maximum + 60)
            throw new InvalidDataException();
        lock (cipher) return cipher.Open(packet);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stopped.Cancel();
        channelOpen.TrySetResult(false);
        answerReceived.TrySetCanceled();
        incoming.Writer.TryComplete();
        try { dc?.close(); } catch { }
        try { pc?.Close("ended"); } catch { }
        try { pc?.Dispose(); } catch { }
        lock (rxGate) rxBuffer.Dispose();
        lock (cipher) cipher.Dispose();
        stopped.Dispose();
    }
}
