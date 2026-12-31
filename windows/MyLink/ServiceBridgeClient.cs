using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;

namespace MyLink;

// User-session IPC client connecting MainWindow to MyLinkService over \\.\pipe\MyLink.Service.v1.
internal sealed class ServiceBridgeClient : IDisposable
{
    private readonly string pipeName;
    private readonly CancellationTokenSource cts = new();
    private readonly SemaphoreSlim writeLock = new(1);
    private NamedPipeClientStream? pipe;
    private bool disposed;

    internal bool Connected => !disposed && pipe is { IsConnected: true };
    internal ServiceLiveStatus? LastStatus { get; private set; }

    internal event Action<bool>? ConnectionChanged;
    internal event Action<ServiceLiveStatus>? StatusReceived;
    internal event Action<BridgeCallBegin>? CallBegan;
    internal event Action<byte[]>? CallPacketReceived;
    internal event Action<BridgeCallEnd>? CallEnded;
    internal event Action<AssistEvent>? AssistEventReceived;
    internal event Action<byte[]>? AssistBinaryReceived;

    internal ServiceBridgeClient(string pipeName = ServiceIpc.ControlPipeName)
    {
        this.pipeName = pipeName;
    }

    internal void Start() => _ = WatchLoop(cts.Token);

    private async Task WatchLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeClientStream? client = null;
            try
            {
                client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(2500, ct).ConfigureAwait(false);
                pipe = client;
                ConnectionChanged?.Invoke(true);

                uint sessionId = 0;
                ProcessIdToSessionId((uint)Environment.ProcessId, out sessionId);
                string sid = WindowsIdentity.GetCurrent().User?.Value ?? "";
                _ = ServiceIpc.WriteJsonAsync(client, IpcKind.UiHello, new UiHelloInfo(sessionId, sid), writeLock, ct);

                while (!ct.IsCancellationRequested && client.IsConnected)
                {
                    var msg = await ServiceIpc.ReadAsync(client, ct).ConfigureAwait(false);
                    if (msg == null) break;
                    Dispatch(msg.Value.Kind, msg.Value.Payload);
                }
            }
            catch (OperationCanceledException) { client?.Dispose(); return; }
            catch { }
            finally
            {
                if (ReferenceEquals(pipe, client))
                {
                    pipe = null;
                    LastStatus = null;
                    ConnectionChanged?.Invoke(false);
                }
                client?.Dispose();
            }
            try { await Task.Delay(1500, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void Dispatch(IpcKind kind, byte[] payload)
    {
        try
        {
            switch (kind)
            {
                case IpcKind.StatusUpdate:
                    var status = ServiceIpc.ParseJson<ServiceLiveStatus>(payload);
                    LastStatus = status;
                    StatusReceived?.Invoke(status);
                    break;
                case IpcKind.CallBegin:
                    CallBegan?.Invoke(ServiceIpc.ParseJson<BridgeCallBegin>(payload));
                    break;
                case IpcKind.CallPacket:
                    CallPacketReceived?.Invoke(payload);
                    break;
                case IpcKind.CallEnd:
                    CallEnded?.Invoke(ServiceIpc.ParseJson<BridgeCallEnd>(payload));
                    break;
                case IpcKind.AssistEvent:
                    AssistEventReceived?.Invoke(ServiceIpc.ParseJson<AssistEvent>(payload));
                    break;
                case IpcKind.AssistBinary:
                    AssistBinaryReceived?.Invoke(payload);
                    break;
            }
        }
        catch { }
    }

    internal async Task SendJsonAsync<T>(IpcKind kind, T value, CancellationToken ct = default)
    {
        var current = pipe;
        if (current is not { IsConnected: true }) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, ct);
        linked.CancelAfter(4000);
        await ServiceIpc.WriteJsonAsync(current, kind, value, writeLock, linked.Token).ConfigureAwait(false);
    }

    internal async Task SendRawAsync(IpcKind kind, byte[] payload, CancellationToken ct = default)
    {
        var current = pipe;
        if (current is not { IsConnected: true }) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, ct);
        linked.CancelAfter(4000);
        await ServiceIpc.WriteAsync(current, kind, payload, writeLock, linked.Token).ConfigureAwait(false);
    }

    internal Task SyncConfigAsync(ServiceConfigUpdate update) => SendJsonAsync(IpcKind.ConfigSync, update);
    internal Task StopActiveCallAsync() => SendRawAsync(IpcKind.StopActiveCall, []);
    internal Task SendCallReadyAsync() => SendRawAsync(IpcKind.CallReady, []);
    internal Task SendCallPacketAsync(byte[] payload) => SendRawAsync(IpcKind.CallPacket, payload);
    internal Task SendCallEndAsync(Guid id, string reason) => SendJsonAsync(IpcKind.CallEnd, new BridgeCallEnd(id, reason));
    internal Task SendAssistSignalAsync(object message) =>
        SendRawAsync(IpcKind.AssistSignal, JsonSerializer.SerializeToUtf8Bytes(message));
    internal Task SendAssistBinaryAsync(byte[] packet) => SendRawAsync(IpcKind.AssistBinary, packet);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        cts.Cancel();
        pipe?.Dispose();
        pipe = null;
        cts.Dispose();
        writeLock.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
}
