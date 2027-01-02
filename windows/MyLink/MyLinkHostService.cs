using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace MyLink;

// Session 0 Windows Service entry point using native Win32 SCM APIs so we receive
// SERVICE_CONTROL_SESSIONCHANGE notifications directly without extra packages.
internal static class MyLinkHostService
{
    private delegate void ServiceMainDelegate(uint argc, nint argv);
    private delegate uint HandlerExDelegate(uint control, uint eventType, nint eventData, nint context);

    private static nint statusHandle;
    private static ServiceHostEngine? engine;
    private static readonly ManualResetEventSlim stopEvent = new(false);
    // Keep delegates rooted for the lifetime of the service process.
    private static ServiceMainDelegate? mainDelegate;
    private static HandlerExDelegate? handlerDelegate;

    internal static int Run()
    {
        mainDelegate = ServiceMain;
        var table = new ServiceTableEntry[]
        {
            new() { Name = ServiceManager.ServiceName, Proc = Marshal.GetFunctionPointerForDelegate(mainDelegate) },
            new() { Name = null, Proc = 0 }
        };
        return StartServiceCtrlDispatcherW(table) ? 0 : 1;
    }

    private static void ServiceMain(uint argc, nint argv)
    {
        handlerDelegate = ControlHandler;
        statusHandle = RegisterServiceCtrlHandlerExW(ServiceManager.ServiceName, handlerDelegate, 0);
        if (statusHandle == 0) return;

        ReportStatus(2 /* SERVICE_START_PENDING */, 0, 5000);
        try
        {
            engine = new ServiceHostEngine(ServiceStore.Default, AssistConnection.Center);
            engine.Start();
            ReportStatus(4 /* SERVICE_RUNNING */, 0, 0);
            stopEvent.Wait();
        }
        catch
        {
            ReportStatus(1 /* SERVICE_STOPPED */, 1, 0);
            return;
        }
        finally
        {
            ReportStatus(3 /* SERVICE_STOP_PENDING */, 0, 5000);
            try { engine?.Dispose(); } catch { }
            engine = null;
            ReportStatus(1 /* SERVICE_STOPPED */, 0, 0);
        }
    }

    private static uint ControlHandler(uint control, uint eventType, nint eventData, nint context)
    {
        switch (control)
        {
            case 1: // SERVICE_CONTROL_STOP
            case 5: // SERVICE_CONTROL_SHUTDOWN
                ReportStatus(3 /* SERVICE_STOP_PENDING */, 0, 5000);
                stopEvent.Set();
                return 0;
            case 4: // SERVICE_CONTROL_INTERROGATE
                return 0;
            case 14: // SERVICE_CONTROL_SESSIONCHANGE
                uint sessionId = eventData != 0 ? (uint)Marshal.ReadInt32(eventData, 4) : 0;
                engine?.OnSessionChange(eventType, sessionId);
                return 0;
            default:
                return 120; // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    private static void ReportStatus(uint state, uint exitCode, uint waitHint)
    {
        if (statusHandle == 0) return;
        var status = new ServiceManager.ServiceStatus
        {
            ServiceType = 0x10,
            CurrentState = state,
            ControlsAccepted = state == 4 ? (0x01u | 0x04u | 0x80u) : 0u, // STOP | SHUTDOWN | SESSIONCHANGE
            Win32ExitCode = exitCode,
            WaitHint = waitHint
        };
        SetServiceStatus(statusHandle, ref status);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceTableEntry
    {
        public string? Name;
        public nint Proc;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceCtrlDispatcherW(ServiceTableEntry[] table);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint RegisterServiceCtrlHandlerExW(string serviceName, HandlerExDelegate handler, nint context);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(nint handle, ref ServiceManager.ServiceStatus status);
}

internal interface IConsoleAgentBridge : IDisposable
{
    uint SessionId { get; }
    string LastDesktop { get; }
    Task<byte[]> CaptureFrameAsync(bool direct, CancellationToken ct);
    Task<bool> SendInputAsync(byte[] rawInput, CancellationToken ct);
}

internal sealed class ProcessConsoleAgentBridge : IConsoleAgentBridge
{
    public uint SessionId { get; }
    public string LastDesktop { get; private set; } = "";
    private readonly NamedPipeServerStream pipe;
    private readonly SemaphoreSlim writeLock = new(1);
    private readonly SemaphoreSlim frameLock = new(1);
    private readonly SemaphoreSlim inputLock = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly nint processHandle;
    private readonly uint processId;
    private TaskCompletionSource<byte[]>? pendingFrame;
    private TaskCompletionSource<bool>? pendingInput;
    private bool disposed;

    private ProcessConsoleAgentBridge(uint sessionId, NamedPipeServerStream pipe, nint processHandle, uint processId)
    {
        SessionId = sessionId;
        this.pipe = pipe;
        this.processHandle = processHandle;
        this.processId = processId;
        _ = ReadLoop();
    }

    internal static async Task<ProcessConsoleAgentBridge> StartAsync(uint sessionId, string exePath, CancellationToken ct)
    {
        string pipeName = $"MyLink.Agent.{Guid.NewGuid():N}";
        var server = ServiceIpc.CreateSystemOnlyServer(pipeName, 1);
        nint proc = 0;
        try
        {
            var waitTask = server.WaitForConnectionAsync(ct);
            var (handle, pid) = ServiceManager.LaunchSystemConsoleAgent(sessionId, exePath, pipeName);
            proc = handle;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(8000);
            await waitTask.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (!ServiceIpc.TryGetClientProcess(server, out uint clientPid, out _) || clientPid != pid)
                throw new UnauthorizedAccessException("Unexpected console agent PID");
            return new ProcessConsoleAgentBridge(sessionId, server, proc, pid);
        }
        catch
        {
            server.Dispose();
            if (proc != 0)
            {
                TerminateProcess(proc, 1);
                ServiceManager.CloseHandle(proc);
            }
            throw;
        }
    }

    private async Task ReadLoop()
    {
        try
        {
            while (!lifetime.IsCancellationRequested && pipe.IsConnected)
            {
                var msg = await ServiceIpc.ReadAsync(pipe, lifetime.Token).ConfigureAwait(false);
                if (msg == null) break;
                var (kind, payload) = msg.Value;
                if (kind == IpcKind.AgentDesktopState)
                {
                    var info = ServiceIpc.ParseJson<AgentDesktopInfo>(payload);
                    LastDesktop = info.Desktop;
                }
                else if (kind == IpcKind.AgentFrame)
                {
                    Interlocked.Exchange(ref pendingFrame, null)?.TrySetResult(payload);
                }
                else if (kind == IpcKind.AgentInputResult)
                {
                    bool ok = payload.Length > 0 && payload[0] == 1;
                    Interlocked.Exchange(ref pendingInput, null)?.TrySetResult(ok);
                }
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref pendingFrame, null)?.TrySetResult([]);
            Interlocked.Exchange(ref pendingInput, null)?.TrySetResult(false);
        }
    }

    public async Task<byte[]> CaptureFrameAsync(bool direct, CancellationToken ct)
    {
        if (disposed || !pipe.IsConnected) return [];
        await frameLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingFrame = tcs;
            await ServiceIpc.WriteAsync(pipe, IpcKind.AgentRequestFrame, new byte[] { direct ? (byte)1 : (byte)0 },
                writeLock, ct).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            limit.CancelAfter(4000);
            return await tcs.Task.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch { return []; }
        finally { pendingFrame = null; frameLock.Release(); }
    }

    public async Task<bool> SendInputAsync(byte[] rawInput, CancellationToken ct)
    {
        if (disposed || !pipe.IsConnected) return false;
        await inputLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingInput = tcs;
            await ServiceIpc.WriteAsync(pipe, IpcKind.AgentInput, rawInput, writeLock, ct).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            limit.CancelAfter(2000);
            return await tcs.Task.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch { return false; }
        finally { pendingInput = null; inputLock.Release(); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            if (pipe.IsConnected)
                ServiceIpc.WriteAsync(pipe, IpcKind.AgentStop, ReadOnlyMemory<byte>.Empty, writeLock, CancellationToken.None)
                    .Wait(300);
        }
        catch { }
        lifetime.Cancel();
        pipe.Dispose();
        if (processHandle != 0)
        {
            try
            {
                if (WaitForSingleObject(processHandle, 1200) != 0) TerminateProcess(processHandle, 0);
            }
            catch { }
            ServiceManager.CloseHandle(processHandle);
        }
        lifetime.Dispose();
        writeLock.Dispose();
        frameLock.Dispose();
        inputLock.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(nint process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
}

internal sealed class ServiceHostEngine : IDisposable
{
    private sealed class PendingAuth(Guid id, string peer, Guid ticket, string key, AccessVerifier credential)
    {
        internal readonly Guid Id = id;
        internal readonly string Peer = peer;
        internal readonly Guid Ticket = ticket;
        internal readonly string Key = key;
        internal readonly AccessVerifier Credential = credential;
        internal readonly long Created = Environment.TickCount64;
        internal AssistPassword.Host? HostAuth;
        internal DesktopCipher? Cipher;
        internal bool Approved;
    }

    private sealed class ActiveSession(Guid id, string peer, DesktopCipher cipher, HostPolicy ownerPolicy) : IDisposable
    {
        internal readonly Guid Id = id;
        internal readonly string Peer = peer;
        internal readonly DesktopCipher Cipher = cipher;
        internal readonly HostPolicy OwnerPolicy = ownerPolicy;
        internal ServiceStage Stage = ServiceStage.PreLoginConsole;
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly SemaphoreSlim AgentLock = new(1);
        internal IConsoleAgentBridge? Agent;
        internal bool Modern, Diagnostics, KeyboardOptions, PolicySent;
        internal int PendingFrameCredits;
        internal readonly Queue<byte[]> HeldFrames = new();
        internal long LastInputAt = Environment.TickCount64;
        internal long StartedAt = Environment.TickCount64;
        internal long LastCaptureAt;
        internal long LastLeaseAt;
        internal uint TargetConsoleSession = 0xFFFFFFFF;
        internal TaskCompletionSource<bool>? BridgeReady;
        internal bool SendingFrame;
        internal bool HandoffStarted;
        internal bool FromPreLoginHandoff;
        internal NamedPipeServerStream? AttachedPipe;
        internal readonly SemaphoreSlim PumpGate = new(1);

        public void Dispose()
        {
            Lifetime.Cancel();
            Agent?.Dispose();
            Agent = null;
            AgentLock.Dispose();
            PumpGate.Dispose();
            Cipher.Dispose();
            Lifetime.Dispose();
        }
    }

    private readonly ServiceStore store;
    private readonly Uri assistUri;
    private readonly string controlPipeName;
    private readonly Func<ConsoleSessionInfo> queryConsole;
    private readonly Func<uint, CancellationToken, Task<IConsoleAgentBridge>> startAgent;
    private readonly Func<uint, string, string, bool> launchUserUi;
    private readonly Func<SasOutcome> sendSas;
    private readonly Func<CloudflareTrustConfig, CancellationToken, Task<(bool Ok, HashSet<string>? Ids, string Note)>> checkCloudflare;
    private readonly bool verifyClientSid;

    private readonly CancellationTokenSource cts = new();
    private readonly object stateGate = new();
    private ServiceConfig config = null!;
    private AssistConnection? assist;
    private bool assistOnline;
    private string? assistColo;
    private int assistMaxBytes = 262144;
    private string? activeAssistCenter;

    private NamedPipeServerStream? uiPipe;
    private SemaphoreSlim? uiWriteLock;
    private uint uiSessionId = 0xFFFFFFFF;
    private readonly HashSet<Guid> uiProxyCallIds = [];
    private bool uiHasProxyCall => uiProxyCallIds.Count > 0;

    private PendingAuth? pendingAuth;
    private ActiveSession? activeCall;

    private bool cfTrustOk;
    private string cfTrustNote = "未綁定個人服務（僅本機信任清單）";
    private HashSet<string>? cfEnrolledIds;
    private long cfCheckedAt;
    private string lastConsoleDesktop = "";
    private string lastEvent = "";

    // Zero-secret operational trace (never logs passwords, keys, tokens, keystrokes, or screen content).
    private void RecordEvent(string text)
    {
        lastEvent = $"{DateTime.Now:HH:mm:ss} {text}";
        try
        {
            if (verifyClientSid)
            {
                string logPath = Path.Combine(ServiceStore.DefaultDirectory, "diag.log");
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 65536)
                    File.WriteAllText(logPath, "");
                File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}");
            }
        }
        catch { }
    }

    internal ServiceHostEngine(
        ServiceStore store,
        Uri assistUri,
        string controlPipeName = ServiceIpc.ControlPipeName,
        Func<ConsoleSessionInfo>? queryConsole = null,
        Func<uint, CancellationToken, Task<IConsoleAgentBridge>>? startAgent = null,
        Func<uint, string, string, bool>? launchUserUi = null,
        Func<SasOutcome>? sendSas = null,
        Func<CloudflareTrustConfig, CancellationToken, Task<(bool Ok, HashSet<string>? Ids, string Note)>>? checkCloudflare = null,
        bool verifyClientSid = true)
    {
        this.store = store;
        this.assistUri = assistUri;
        this.controlPipeName = controlPipeName;
        this.queryConsole = queryConsole ?? ServiceManager.QueryConsoleSession;
        this.startAgent = startAgent ?? (async (sid, ct) =>
            (IConsoleAgentBridge)await ProcessConsoleAgentBridge.StartAsync(sid, ServiceManager.InstalledServiceExe, ct).ConfigureAwait(false));
        this.launchUserUi = launchUserUi ?? ServiceManager.LaunchUserSessionApp;
        this.sendSas = sendSas ?? ServiceManager.SendSecureAttentionSequence;
        this.checkCloudflare = checkCloudflare ?? DefaultCheckCloudflareAsync;
        this.verifyClientSid = verifyClientSid;
    }

    internal void Start()
    {
        config = store.Read() ?? throw new InvalidOperationException("Missing service configuration.");
        _ = RunAssistLoop(cts.Token);
        _ = RunUiPipeLoop(cts.Token);
        _ = RunWatchdogLoop(cts.Token);
    }

    private static async Task<(bool Ok, HashSet<string>? Ids, string Note)> DefaultCheckCloudflareAsync(
        CloudflareTrustConfig cf, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrEmpty(cf.Session))
                return (false, null, "個人服務尚未登入或已過期，請在 MyLink 重新登入。");
            var uri = Profile.Parse(cf.Address);
            var svc = new PersonalService(uri);
            var profile = new Profile(uri.GetLeftPart(UriPartial.Authority), cf.Instance, cf.Browser, cf.Session);
            var state = await svc.Me(profile, ct).ConfigureAwait(false);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in state.Devices)
            {
                if (d.DesktopEnrolled && AssistIdentity.Valid(d.AssistId))
                    ids.Add(d.AssistId!);
            }
            return (true, ids, $"已核對 Cloudflare 個人服務（{ids.Count} 台已核准裝置）");
        }
        catch (ClientError ex) when (ex.Status == 401)
        {
            return (false, null, "Cloudflare 個人服務登入已到期（7 日），請在 B 電腦重新登入。");
        }
        catch
        {
            return (false, null, "無法連線至 Cloudflare 個人服務以核對信任裝置。");
        }
    }

    private async Task EnsureCloudflareFreshAsync(bool force, CancellationToken ct)
    {
        var cf = config.Cloudflare;
        if (cf == null || !cf.RequireCloudflareTrust)
        {
            cfTrustOk = true;
            cfEnrolledIds = null;
            cfTrustNote = "僅使用本機已信任 ID 白名單";
            return;
        }
        if (!force && Environment.TickCount64 - cfCheckedAt < 60_000 && cfTrustOk) return;
        var (ok, ids, note) = await checkCloudflare(cf, ct).ConfigureAwait(false);
        cfTrustOk = ok;
        cfEnrolledIds = ids;
        cfTrustNote = note;
        cfCheckedAt = Environment.TickCount64;
        await PushStatusToUiAsync().ConfigureAwait(false);
    }

    private Uri ResolveAssistUri()
    {
        lock (stateGate)
        {
            if (!string.IsNullOrEmpty(config?.AssistCenter) &&
                Uri.TryCreate(config.AssistCenter, UriKind.Absolute, out var custom) &&
                AssistConnection.ValidCenter(custom))
                return custom;
        }
        return assistUri;
    }

    private async Task RunAssistLoop(CancellationToken ct)
    {
        int delay = 2;
        while (!ct.IsCancellationRequested)
        {
            if (string.IsNullOrEmpty(config.AssistSecret))
            {
                await Task.Delay(1500, ct).ConfigureAwait(false);
                continue;
            }
            var targetUri = ResolveAssistUri();
            using var link = new AssistConnection();
            assist = link;
            try
            {
                var identity = AssistIdentity.FromService(config.AssistSecret, config.AssistNumber, activeAssistCenter ?? config.AssistCenter);
                await link.Run(targetUri, identity, () =>
                {
                    if (ct.IsCancellationRequested || assist != link) return;
                    bool changed = false;
                    lock (stateGate)
                    {
                        if (identity.Number != null && config.AssistNumber != identity.Number)
                        {
                            config = config with
                            {
                                AssistNumber = identity.Number,
                                Credential = link.NumberRebound ? null : config.Credential,
                                Failures = link.NumberRebound ? 0 : config.Failures,
                                LockedUntil = link.NumberRebound ? 0 : config.LockedUntil
                            };
                            store.Save(config);
                            changed = true;
                        }
                    }
                    activeAssistCenter = targetUri.AbsoluteUri;
                    assistColo = link.Colo;
                    assistMaxBytes = link.MaxBytes;
                    assistOnline = true;
                    delay = 2;
                    if (changed) RecordEvent($"assist center rebound ({targetUri.Host})");
                    _ = EnsureCloudflareFreshAsync(true, ct);
                    _ = PushStatusToUiAsync();
                }, msg =>
                {
                    if (assist == link && !ct.IsCancellationRequested)
                        _ = HandleAssistEventAsync(link, msg);
                }, packet =>
                {
                    if (assist == link && !ct.IsCancellationRequested)
                        HandleAssistBinarySync(packet);
                }).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                link.Dispose();
                if (assist == link)
                {
                    assist = null;
                    assistOnline = false;
                    EndPendingAuth(notify: false);
                    await EndActiveCallAsync("ID 中心連線中斷", notifyHub: false).ConfigureAwait(false);
                    lock (stateGate) uiProxyCallIds.Clear();
                    await PushStatusToUiAsync().ConfigureAwait(false);
                }
            }
            if (ct.IsCancellationRequested) return;
            try { await Task.Delay(TimeSpan.FromSeconds(delay + Random.Shared.NextDouble()), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            delay = Math.Min(delay * 2, 60);
        }
    }

    private async Task RunUiPipeLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = verifyClientSid
                    ? ServiceIpc.CreateOwnerServer(controlPipeName, config.OwnerSid, 2)
                    : new NamedPipeServerStream(controlPipeName, PipeDirection.InOut, 2,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                uint clientSession = 0xFFFFFFFF;
                if (verifyClientSid)
                {
                    if (!ServiceIpc.TryGetClientProcess(server, out uint pid, out clientSession))
                    {
                        server.Dispose();
                        continue;
                    }
                    string? clientSid = ServiceIpc.TryGetProcessUserSid(pid);
                    if (!ServiceAuthorization.IsAuthorizedOwnerSession(config, clientSid))
                    {
                        server.Dispose();
                        continue;
                    }
                }
                else
                {
                    ServiceIpc.TryGetClientProcess(server, out _, out clientSession);
                }

                var writeLock = new SemaphoreSlim(1);
                NamedPipeServerStream? oldPipe;
                lock (stateGate)
                {
                    oldPipe = uiPipe;
                    uiPipe = server;
                    uiWriteLock = writeLock;
                    uiSessionId = clientSession;
                }
                oldPipe?.Dispose();

                _ = PushStatusToUiAsync();
                _ = TryAttachActiveCallToUiAsync();

                try
                {
                    while (!ct.IsCancellationRequested && server.IsConnected)
                    {
                        var msg = await ServiceIpc.ReadAsync(server, ct).ConfigureAwait(false);
                        if (msg == null) break;
                        await HandleUiMessageAsync(server, writeLock, msg.Value.Kind, msg.Value.Payload).ConfigureAwait(false);
                    }
                }
                catch { }
                finally
                {
                    bool wasCurrent;
                    lock (stateGate)
                    {
                        wasCurrent = ReferenceEquals(uiPipe, server);
                        if (wasCurrent)
                        {
                            uiPipe = null;
                            uiWriteLock = null;
                            uiSessionId = 0xFFFFFFFF;
                        }
                    }
                    if (wasCurrent)
                    {
                        Guid[] proxyIds;
                        lock (stateGate)
                        {
                            proxyIds = [.. uiProxyCallIds];
                            uiProxyCallIds.Clear();
                        }
                        foreach (var proxyId in proxyIds)
                            _ = SendAssistAsync(new { type = "end", id = proxyId });
                        if (activeCall is { Stage: ServiceStage.NormalDesktop })
                            await EndActiveCallAsync("本機 MyLink 介面已關閉", notifyHub: true).ConfigureAwait(false);
                    }
                    server.Dispose();
                    writeLock.Dispose();
                }
            }
            catch (OperationCanceledException) { server?.Dispose(); return; }
            catch { server?.Dispose(); await Task.Delay(500, ct).ConfigureAwait(false); }
        }
    }

    private async Task HandleUiMessageAsync(NamedPipeServerStream server, SemaphoreSlim writeLock, IpcKind kind, byte[] payload)
    {
        switch (kind)
        {
            case IpcKind.UiHello:
                var hello = ServiceIpc.ParseJson<UiHelloInfo>(payload);
                if (!verifyClientSid && hello.SessionId != 0)
                {
                    lock (stateGate) { if (ReferenceEquals(uiPipe, server)) uiSessionId = hello.SessionId; }
                }
                await PushStatusToUiAsync().ConfigureAwait(false);
                await TryAttachActiveCallToUiAsync().ConfigureAwait(false);
                break;

            case IpcKind.ConfigSync:
                var update = ServiceIpc.ParseJson<ServiceConfigUpdate>(payload);
                ApplyConfigSync(update);
                await PushStatusToUiAsync().ConfigureAwait(false);
                break;

            case IpcKind.StopActiveCall:
                await EndActiveCallAsync("被控端已停止控制", notifyHub: true).ConfigureAwait(false);
                break;

            case IpcKind.CallReady:
                if (activeCall is { } readyCall && (readyCall.Stage == ServiceStage.Transitioning || readyCall.HandoffStarted))
                    readyCall.BridgeReady?.TrySetResult(true);
                break;

            case IpcKind.CallPacket:
                if (activeCall is { Stage: ServiceStage.NormalDesktop } normal)
                {
                    await SendCallPacketAsync(normal, payload).ConfigureAwait(false);
                }
                break;

            case IpcKind.CallEnd:
                var endInfo = ServiceIpc.ParseJson<BridgeCallEnd>(payload);
                if (activeCall?.Id == endInfo.Id)
                    await EndActiveCallAsync(endInfo.Reason, notifyHub: true).ConfigureAwait(false);
                break;

            case IpcKind.AssistSignal:
                // Only proxy outgoing/manual signals when service is NOT running a service-owned call.
                if (activeCall != null || pendingAuth != null) break;
                var doc = JsonDocument.Parse(payload);
                string? type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
                Guid id = doc.RootElement.TryGetProperty("id", out var idEl) && idEl.TryGetGuid(out var g) ? g : Guid.Empty;
                lock (stateGate)
                {
                    if (type is "request" or "access" && id != Guid.Empty) uiProxyCallIds.Add(id);
                    else if (type == "end") uiProxyCallIds.Remove(id);
                }
                if (assist is { Connected: true } conn)
                    await conn.Send(payload, false).ConfigureAwait(false);
                break;

            case IpcKind.AssistBinary:
                if (activeCall != null || !uiHasProxyCall) break;
                if (assist is { Connected: true } link)
                    await link.Send(payload, true).ConfigureAwait(false);
                break;
        }
    }

    private void ApplyConfigSync(ServiceConfigUpdate update)
    {
        ServiceConfig next;
        bool secretChanged;
        bool centerChanged;
        lock (stateGate)
        {
            secretChanged = update.AssistSecret != null && update.AssistSecret != config.AssistSecret;
            string? nextCenter = update.ClearAssistCenter ? null : (update.AssistCenter ?? config.AssistCenter);
            centerChanged = !string.Equals(config.AssistCenter, nextCenter, StringComparison.OrdinalIgnoreCase);
            next = config with
            {
                AssistSecret = update.AssistSecret ?? config.AssistSecret,
                AssistNumber = update.AssistNumber ?? config.AssistNumber,
                AssistCenter = nextCenter,
                Paused = update.Paused ?? config.Paused,
                Policy = update.Policy ?? config.Policy,
                Blocked = update.Blocked ?? config.Blocked,
                Credential = update.ClearCredential ? null : (update.Credential ?? config.Credential),
                Cloudflare = update.ClearCloudflare ? null : (update.Cloudflare ?? config.Cloudflare)
            };
            // If credential changed, reset failure counters.
            if (update.Credential != null) next = next with { Failures = 0, LockedUntil = 0 };
            config = next;
            store.Save(next);
            cfCheckedAt = 0;
        }
        if (secretChanged || centerChanged) assist?.Dispose();

        // Immediate revocation check against any active session or pending auth!
        if (activeCall is { } active)
        {
            if (update.ClearCredential || next.Paused || !next.Policy.Screen ||
                next.Blocked.Contains(active.Peer) || !next.Policy.Trusted.Contains(active.Peer))
            {
                _ = EndActiveCallAsync("授權或信任設定已撤銷", notifyHub: true);
            }
        }
        if (pendingAuth is { } auth)
        {
            if (update.ClearCredential || next.Paused || !next.Policy.Screen ||
                next.Blocked.Contains(auth.Peer) || !next.Policy.Trusted.Contains(auth.Peer))
            {
                EndPendingAuth(notify: true);
            }
        }
    }

    internal void OnSessionChange(uint eventType, uint sessionId)
    {
        // WTS_CONSOLE_DISCONNECT = 2, WTS_REMOTE_CONNECT = 3, WTS_SESSION_LOGOFF = 6, WTS_SESSION_LOCK = 7
        if (eventType is 2 or 3 or 6 or 7)
        {
            if (activeCall is { Stage: ServiceStage.NormalDesktop })
            {
                // Immediately revoke NormalDesktop privileges on lock/logoff/user-switch.
                _ = EndActiveCallAsync("Windows 已鎖定、登出或切換使用者", notifyHub: true);
            }
            return;
        }

        // WTS_CONSOLE_CONNECT = 1, WTS_SESSION_LOGON = 5, WTS_SESSION_UNLOCK = 8
        if (eventType is 1 or 5 or 8)
        {
            _ = EvaluatePreLoginTransitionAsync();
        }
    }

    private async Task RunWatchdogLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(450, ct).ConfigureAwait(false);
                if (pendingAuth is { } p && Environment.TickCount64 - p.Created >= 45_000)
                    EndPendingAuth(notify: true);

                if (activeCall is { } active)
                {
                    if (active.Stage == ServiceStage.PreLoginConsole)
                    {
                        // Pre-login session expires after 10 minutes of no input.
                        if (Environment.TickCount64 - active.LastInputAt > 10 * 60_000)
                        {
                            await EndActiveCallAsync("登入前畫面逾時", notifyHub: true).ConfigureAwait(false);
                            continue;
                        }
                        // Keep Viewer's 10s Activity clock alive during slow Windows logon / display transitions.
                        long now = Environment.TickCount64;
                        if (active.Modern && now - active.LastCaptureAt > 1500 && now - active.LastLeaseAt > 1200)
                        {
                            active.LastLeaseAt = now;
                            await SendCallPacketAsync(active, [DesktopLan.Lease]).ConfigureAwait(false);
                        }
                        await EvaluatePreLoginTransitionAsync().ConfigureAwait(false);
                    }
                    else if (active.Stage == ServiceStage.Transitioning)
                    {
                        // Keep A's 10s Activity clock alive while user desktop starts (only after Hello).
                        long now = Environment.TickCount64;
                        if (active.Modern && now - active.LastLeaseAt > 1200)
                        {
                            active.LastLeaseAt = now;
                            await SendCallPacketAsync(active, [DesktopLan.Lease]).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { return; }
            catch { }
        }
    }

    private async Task HandleAssistEventAsync(AssistConnection link, AssistEvent msg)
    {
        if (msg.Id == Guid.Empty) return;

        // 1. Incoming unattended access request (service-owned!)
        if (msg.Type == "accessOffer")
        {
            if (activeCall != null || pendingAuth != null || uiHasProxyCall || msg.Key == null || msg.Ticket == null)
            {
                RecordEvent($"accessOffer rejected: busy (active={activeCall != null}, pending={pendingAuth != null}, uiProxy={uiHasProxyCall})");
                await SendAssistAsync(new { type = "end", id = msg.Id }).ConfigureAwait(false);
                await PushStatusToUiAsync().ConfigureAwait(false);
                return;
            }
            await EnsureCloudflareFreshAsync(force: true, cts.Token).ConfigureAwait(false);
            var eval = ServiceAuthorization.EvaluateIncoming(config, msg.Peer, cfTrustOk, cfEnrolledIds);
            if (!eval.Allowed)
            {
                RecordEvent($"accessOffer denied: {eval.Reason}");
                await SendAssistAsync(new { type = "end", id = msg.Id }).ConfigureAwait(false);
                await PushStatusToUiAsync().ConfigureAwait(false);
                return;
            }
            if (config.Credential == null)
            {
                RecordEvent("accessOffer denied: 尚未設定無人值守密碼");
                await SendAssistAsync(new { type = "end", id = msg.Id }).ConfigureAwait(false);
                await PushStatusToUiAsync().ConfigureAwait(false);
                return;
            }
            RecordEvent("accessOffer accepted, sending SRP challenge");
            var req = new PendingAuth(msg.Id, msg.Peer!, msg.Ticket.Value, msg.Key, config.Credential);
            try
            {
                req.HostAuth = new AssistPassword.Host(config.Credential);
                pendingAuth = req;
                await SendAssistAsync(new
                {
                    type = "challenge",
                    id = req.Id,
                    ticket = req.Ticket,
                    exchange = req.HostAuth.Exchange,
                    salt = Convert.ToBase64String(config.Credential.Salt)
                }).ConfigureAwait(false);
            }
            catch
            {
                EndPendingAuth(notify: true);
            }
            return;
        }

        // 2. Incoming manual offer: NEVER allowed pre-login! Only forward if unlocked owner UI is connected & idle.
        if (msg.Type == "offer")
        {
            var console = queryConsole();
            bool unlockedOwnerUi = uiPipe is { IsConnected: true } &&
                console.HasConsole && console.IsLoggedIn && !console.IsLocked &&
                ServiceAuthorization.IsAuthorizedOwnerSession(config, console.UserSid) &&
                activeCall == null && pendingAuth == null && !uiHasProxyCall;
            if (!unlockedOwnerUi)
            {
                await SendAssistAsync(new { type = "end", id = msg.Id }).ConfigureAwait(false);
                return;
            }
            lock (stateGate) uiProxyCallIds.Add(msg.Id);
            await ForwardEventToUiAsync(msg).ConfigureAwait(false);
            return;
        }

        // 3. SRP proof for our pending service auth
        if (msg.Type == "proof" && pendingAuth is { } auth && auth.Id == msg.Id && auth.HostAuth is { } host)
        {
            auth.HostAuth = null;
            try
            {
                var (proof, key) = await Task.Run(() => host.Verify(msg.Exchange, msg.Proof)).ConfigureAwait(false);
                if (pendingAuth != auth || Environment.TickCount64 - auth.Created >= 45_000)
                {
                    CryptographicOperations.ZeroMemory(key);
                    return;
                }
                // Re-check authorization after async SRP verification.
                var recheck = ServiceAuthorization.EvaluateIncoming(config, auth.Peer, cfTrustOk, cfEnrolledIds);
                if (!recheck.Allowed)
                {
                    CryptographicOperations.ZeroMemory(key);
                    EndPendingAuth(notify: true);
                    return;
                }
                auth.Cipher = new DesktopCipher(AssistConnection.Protocol, auth.Id, false);
                auth.Cipher.ConnectPassword(auth.Key, key, config.AssistNumber!, auth.Peer);
                config = store.RecordSuccess();
                auth.Approved = true;
                await SendAssistAsync(new
                {
                    type = "grant",
                    id = auth.Id,
                    ticket = auth.Ticket,
                    key = auth.Cipher.PublicKey,
                    control = true,
                    proof
                }).ConfigureAwait(false);
            }
            catch
            {
                RecordEvent("SRP verification failed");
                config = store.RecordFailure();
                EndPendingAuth(notify: true);
                await PushStatusToUiAsync().ConfigureAwait(false);
            }
            return;
        }

        // 4. accessReady for our service-owned call
        if (msg.Type == "accessReady" && pendingAuth is { Approved: true } ready && ready.Id == msg.Id)
        {
            if (activeCall != null || ready.Cipher == null || msg.Peer != ready.Peer || msg.Control != true)
            {
                EndPendingAuth(notify: true);
                return;
            }
            var cipher = ready.Cipher;
            ready.Cipher = null;
            pendingAuth = null;
            await BeginAuthenticatedSessionAsync(ready.Id, ready.Peer, cipher).ConfigureAwait(false);
            return;
        }

        // 5. End / expired / idle / unavailable
        if (msg.Type is "ended" or "expired" or "idle" or "unavailable")
        {
            if (pendingAuth?.Id == msg.Id)
            {
                EndPendingAuth(notify: false);
                return;
            }
            if (activeCall?.Id == msg.Id)
            {
                await EndActiveCallAsync(msg.Type == "idle" ? "閒置逾時" : "對方已結束連線", notifyHub: false).ConfigureAwait(false);
                return;
            }
            lock (stateGate) uiProxyCallIds.Remove(msg.Id);
            await ForwardEventToUiAsync(msg).ConfigureAwait(false);
            return;
        }

        // 6. Forward everything else (outgoing viewer challenge/ready/etc.) to owner UI
        if (uiHasProxyCall)
            await ForwardEventToUiAsync(msg).ConfigureAwait(false);
    }

    private async Task BeginAuthenticatedSessionAsync(Guid id, string peer, DesktopCipher cipher)
    {
        var session = new ActiveSession(id, peer, cipher, config.Policy);
        activeCall = session;
        var console = queryConsole();
        session.TargetConsoleSession = console.SessionId;

        bool alreadyUnlockedOwner = console.HasConsole && console.IsLoggedIn && !console.IsLocked &&
            ServiceAuthorization.IsAuthorizedOwnerSession(config, console.UserSid);
        RecordEvent($"auth_ready sid={console.SessionId} hasConsole={console.HasConsole} loggedIn={console.IsLoggedIn} locked={console.IsLocked} ownerMatch={ServiceAuthorization.IsAuthorizedOwnerSession(config, console.UserSid)} uiSid={uiSessionId}");

        if (alreadyUnlockedOwner)
        {
            session.Stage = ServiceStage.Transitioning;
            await PushStatusToUiAsync().ConfigureAwait(false);
            _ = HandoffToNormalDesktopAsync(session, console.SessionId, fromPreLogin: false);
        }
        else
        {
            session.Stage = ServiceStage.PreLoginConsole;
            await PushStatusToUiAsync().ConfigureAwait(false);
            await EnsureConsoleAgentAsync(session, console.SessionId).ConfigureAwait(false);
        }
    }

    private async Task EnsureConsoleAgentAsync(ActiveSession session, uint consoleSessionId)
    {
        if (consoleSessionId == 0xFFFFFFFF) return;
        await session.AgentLock.WaitAsync(session.Lifetime.Token).ConfigureAwait(false);
        try
        {
            if (activeCall != session || session.Stage != ServiceStage.PreLoginConsole) return;
            if (session.Agent != null && session.Agent.SessionId == consoleSessionId) return;
            session.Agent?.Dispose();
            session.Agent = null;
            session.Agent = await startAgent(consoleSessionId, session.Lifetime.Token).ConfigureAwait(false);
            session.TargetConsoleSession = consoleSessionId;
            RecordEvent($"console_agent started in sid={consoleSessionId}");
        }
        catch (Exception ex)
        {
            RecordEvent($"console_agent start failed (sid={consoleSessionId}): {ex.GetType().Name}: {ex.Message}");
            _ = PushStatusToUiAsync();
        }
        finally { session.AgentLock.Release(); }
    }

    private void HandleAssistBinarySync(byte[] packet)
    {
        if (activeCall is { } session)
        {
            byte[] plain;
            try
            {
                lock (session.Cipher) plain = session.Cipher.Open(packet);
            }
            catch
            {
                _ = EndActiveCallAsync("解密失敗", notifyHub: true);
                return;
            }
            _ = HandleSessionPacketAsync(session, plain);
            return;
        }

        if (uiHasProxyCall && uiPipe is { IsConnected: true } pipe && uiWriteLock is { } wl)
        {
            _ = ServiceIpc.WriteAsync(pipe, IpcKind.AssistBinary, packet, wl, cts.Token);
        }
    }

    private async Task HandleSessionPacketAsync(ActiveSession session, byte[] data)
    {
        if (activeCall != session) return;

        // Once in NormalDesktop, forward every decrypted packet directly to owner's MainWindow!
        if (session.Stage == ServiceStage.NormalDesktop)
        {
            if (uiPipe is { IsConnected: true } pipe && uiWriteLock is { } wl)
            {
                try { await ServiceIpc.WriteAsync(pipe, IpcKind.CallPacket, data, wl, session.Lifetime.Token).ConfigureAwait(false); }
                catch { await EndActiveCallAsync("使用者工作階段代理中斷", notifyHub: true).ConfigureAwait(false); }
            }
            return;
        }

        // During Transitioning: hold frame requests, ignore non-frame inputs/probes.
        if (session.Stage == ServiceStage.Transitioning)
        {
            if (data.Length == 7 && data[0] == (byte)DesktopAction.Frame)
                session.HeldFrames.Enqueue(data);
            return;
        }

        // Stage == PreLoginConsole (strictly restricted!)
        if (data is [DesktopLan.Lease]) return;

        // Explicit SAS request from viewer toolbar button!
        if (data is [DesktopLan.SendSas])
        {
            session.LastInputAt = Environment.TickCount64;
            var outcome = sendSas();
            await SendCallPacketAsync(session, [DesktopLan.SasResult, (byte)outcome]).ConfigureAwait(false);
            return;
        }

        // Ignore LAN direct / clipboard / sound / capture / player messages during PreLogin!
        if (data.Length > 0 && data[0] is >= 0xC0)
        {
            if (data[0] == DesktopLan.Invite && session.Diagnostics)
                await SendCallPacketAsync(session, [DesktopLan.RouteReport, (byte)RouteStatus.DifferentNetwork]).ConfigureAwait(false);
            return;
        }

        DesktopInput input;
        try { input = DesktopInput.Decode(data); }
        catch { return; }

        if (input.Action != DesktopAction.Frame)
        {
            if (!session.OwnerPolicy.Input) return;
            session.LastInputAt = Environment.TickCount64;
            bool accepted = session.Agent != null &&
                await session.Agent.SendInputAsync(data, session.Lifetime.Token).ConfigureAwait(false);
            if (session.Diagnostics)
            {
                InputStatus? status = !accepted ? InputStatus.Failed : input == DesktopInput.Reset ? InputStatus.Reset :
                    input.Action switch
                    {
                        DesktopAction.Down or DesktopAction.Wheel => InputStatus.Mouse,
                        DesktopAction.KeyDown or DesktopAction.Text => InputStatus.Keyboard,
                        _ => null
                    };
                if (status is { } s)
                    await SendCallPacketAsync(session, [DesktopLan.InputReport, (byte)s]).ConfigureAwait(false);
            }
            return;
        }

        // Frame request or capability probe during PreLoginConsole
        if (input == DesktopInput.Negotiate && !session.Modern)
        {
            session.Modern = true;
            await SendCallPacketAsync(session, [DesktopLan.Hello]).ConfigureAwait(false);
            await SendCallPacketAsync(session, [DesktopLan.StageStatus, (byte)ServiceStage.PreLoginConsole]).ConfigureAwait(false);
            session.PendingFrameCredits++;
            _ = PumpPreLoginFramesAsync(session);
            return;
        }

        if (session.Modern && !session.Diagnostics && input == DesktopInput.Diagnostics)
        {
            session.Diagnostics = true;
            await SendCallPacketAsync(session, [DesktopLan.InputReport, (byte)InputStatus.Ready]).ConfigureAwait(false);
        }
        if (session.Modern && !session.KeyboardOptions && input == DesktopInput.KeyboardOptions)
        {
            session.KeyboardOptions = true;
            await SendCallPacketAsync(session, [DesktopLan.KeyboardReady]).ConfigureAwait(false);
        }
        if (session.Modern && !session.PolicySent && input == new DesktopInput(DesktopAction.Frame, 0x4D4C, 19))
        {
            session.PolicySent = true;
            var prePolicy = ServiceAuthorization.PreLoginPolicy(session.OwnerPolicy);
            await SendCallPacketAsync(session, [0xCB, prePolicy.Flags]).ConfigureAwait(false);
        }
        // Notice: ALL Sound, Clipboard/Paste/Tree/List/Batch, VideoPlayer, and RelayVideo probes are
        // intentionally NOT acknowledged during PreLoginConsole so those features remain strictly disabled!

        session.PendingFrameCredits++;
        _ = PumpPreLoginFramesAsync(session);
    }

    private async Task PumpPreLoginFramesAsync(ActiveSession session)
    {
        if (session.SendingFrame) return;
        session.SendingFrame = true;
        try
        {
            while (activeCall == session && session.Stage == ServiceStage.PreLoginConsole && session.PendingFrameCredits > 0)
            {
                long gap = 65 - (Environment.TickCount64 - session.LastCaptureAt);
                if (gap > 0) await Task.Delay((int)gap, session.Lifetime.Token).ConfigureAwait(false);
                if (activeCall != session || session.Stage != ServiceStage.PreLoginConsole) return;

                var console = queryConsole();
                if (console.HasConsole && (session.Agent == null || session.Agent.SessionId != console.SessionId))
                    await EnsureConsoleAgentAsync(session, console.SessionId).ConfigureAwait(false);

                await session.PumpGate.WaitAsync(session.Lifetime.Token).ConfigureAwait(false);
                try
                {
                    if (activeCall != session || session.Stage != ServiceStage.PreLoginConsole) return;
                    byte[] frame = session.Agent != null
                        ? await session.Agent.CaptureFrameAsync(false, session.Lifetime.Token).ConfigureAwait(false)
                        : [];

                    if (activeCall != session || session.Stage != ServiceStage.PreLoginConsole) return;
                    if (session.Agent != null && !string.IsNullOrEmpty(session.Agent.LastDesktop))
                        lastConsoleDesktop = session.Agent.LastDesktop;

                    if (frame.Length == 0)
                    {
                        // Brief pause outside PumpGate handled after release
                    }
                    else
                    {
                        session.LastCaptureAt = Environment.TickCount64;
                        session.PendingFrameCredits--;
                        await SendCallPacketAsync(session, frame).ConfigureAwait(false);
                        continue;
                    }
                }
                finally { session.PumpGate.Release(); }

                await Task.Delay(120, session.Lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally { session.SendingFrame = false; }
    }

    private async Task EvaluatePreLoginTransitionAsync()
    {
        if (activeCall is not { Stage: ServiceStage.PreLoginConsole } session) return;
        var console = queryConsole();
        if (!console.HasConsole) return;

        // If console session ID changed while still locked/Winlogon, re-target ConsoleAgent.
        if (session.Agent != null && session.Agent.SessionId != console.SessionId && (!console.IsLoggedIn || console.IsLocked))
        {
            await EnsureConsoleAgentAsync(session, console.SessionId).ConfigureAwait(false);
            return;
        }

        string agentDesktop = session.Agent?.LastDesktop ?? "";
        bool unlocked = console.IsLoggedIn && !console.IsLocked &&
            (string.IsNullOrEmpty(agentDesktop) || agentDesktop.Equals("Default", StringComparison.OrdinalIgnoreCase));

        if (!unlocked) return;

        // Windows authentication succeeded and unlocked the physical console!
        // Verify the logged-in user matches the authorized owner SID.
        if (!ServiceAuthorization.IsAuthorizedOwnerSession(config, console.UserSid))
        {
            await EndActiveCallAsync("非授權使用者登入實體主控台，已停止分享", notifyHub: true).ConfigureAwait(false);
            return;
        }

        // Start background handoff once while keeping ConsoleAgent streaming live video & input
        // so Windows Server 2025 logon/shell initialization NEVER freezes or drops the viewer!
        bool shouldStart = false;
        lock (stateGate)
        {
            if (activeCall == session && session.Stage == ServiceStage.PreLoginConsole && !session.HandoffStarted)
            {
                session.HandoffStarted = true;
                session.FromPreLoginHandoff = true;
                session.TargetConsoleSession = console.SessionId;
                session.BridgeReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                session.AttachedPipe = null;
                shouldStart = true;
            }
        }
        if (shouldStart)
            _ = HandoffToNormalDesktopAsync(session, console.SessionId, fromPreLogin: true);
    }

    private async Task HandoffToNormalDesktopAsync(ActiveSession session, uint consoleSessionId, bool fromPreLogin)
    {
        if (!fromPreLogin)
        {
            lock (stateGate)
            {
                if (activeCall != session || session.Stage == ServiceStage.NormalDesktop) return;
                session.Stage = ServiceStage.Transitioning;
                session.HandoffStarted = true;
                session.FromPreLoginHandoff = false;
                session.TargetConsoleSession = consoleSessionId;
                session.BridgeReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                session.AttachedPipe = null;
            }
        }

        RecordEvent($"handoff_start fromPreLogin={fromPreLogin} sid={consoleSessionId}");
        long lastLaunchAt = 0;
        long deadline = Environment.TickCount64 + (fromPreLogin ? 60_000 : 30_000);

        while (activeCall == session && session.Stage != ServiceStage.NormalDesktop && Environment.TickCount64 < deadline)
        {
            // Re-check console state during pre-login background handoff.
            if (fromPreLogin)
            {
                var console = queryConsole();
                if (!console.HasConsole || !console.IsLoggedIn || console.IsLocked)
                {
                    // User locked screen again before handoff completed; keep PreLoginConsole running cleanly.
                    lock (stateGate)
                    {
                        if (activeCall == session && session.Stage == ServiceStage.PreLoginConsole)
                        {
                            session.HandoffStarted = false;
                            session.AttachedPipe = null;
                        }
                    }
                    RecordEvent("handoff_paused console locked again");
                    return;
                }
                if (!ServiceAuthorization.IsAuthorizedOwnerSession(config, console.UserSid))
                {
                    await EndActiveCallAsync("非授權使用者登入實體主控台，已停止分享", notifyHub: true).ConfigureAwait(false);
                    return;
                }
                if (console.SessionId != consoleSessionId)
                {
                    consoleSessionId = console.SessionId;
                    lock (stateGate) { session.TargetConsoleSession = consoleSessionId; session.AttachedPipe = null; }
                }
            }

            if (await TryAttachActiveCallToUiAsync().ConfigureAwait(false))
            {
                try
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token);
                    wait.CancelAfter(5000);
                    if (await session.BridgeReady!.Task.WaitAsync(wait.Token).ConfigureAwait(false))
                    {
                        if (activeCall != session) return;

                        if (fromPreLogin)
                        {
                            // Atomic RustDesk-style swap: stop ConsoleAgent cleanly AFTER MainWindow is 100% ready!
                            await session.PumpGate.WaitAsync(session.Lifetime.Token).ConfigureAwait(false);
                            try
                            {
                                if (activeCall != session) return;
                                session.Stage = ServiceStage.NormalDesktop;
                                session.Agent?.Dispose();
                                session.Agent = null;
                                session.HeldFrames.Clear();
                                session.PendingFrameCredits = 0;
                                // Send StageStatus(NormalDesktop) strictly after the last ConsoleAgent frame.
                                // Viewer clears its pre-login request queue and sends 1 fresh frame request.
                                await SendCallPacketAsync(session, [DesktopLan.StageStatus, (byte)ServiceStage.NormalDesktop]).ConfigureAwait(false);
                            }
                            finally { session.PumpGate.Release(); }
                            RecordEvent("handoff_complete fromPreLogin=true");
                            await PushStatusToUiAsync().ConfigureAwait(false);
                            return;
                        }
                        else
                        {
                            session.Stage = ServiceStage.NormalDesktop;
                            RecordEvent("handoff_complete fromPreLogin=false");
                            await PushStatusToUiAsync().ConfigureAwait(false);
                            // Flush at most 1 held frame (typically DesktopInput.Negotiate) so MainWindow's
                            // initial credit limit (=1) is never overflowed.
                            if (uiPipe is { IsConnected: true } pipe && uiWriteLock is { } wl)
                            {
                                if (session.HeldFrames.Count > 0)
                                {
                                    var first = session.HeldFrames.Dequeue();
                                    session.HeldFrames.Clear();
                                    await ServiceIpc.WriteAsync(pipe, IpcKind.CallPacket, first, wl, session.Lifetime.Token).ConfigureAwait(false);
                                }
                                else if (session.PendingFrameCredits > 0)
                                {
                                    session.PendingFrameCredits = 0;
                                    await ServiceIpc.WriteAsync(pipe, IpcKind.CallPacket, DesktopInput.Next, wl, session.Lifetime.Token).ConfigureAwait(false);
                                }
                            }
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) when (!session.Lifetime.IsCancellationRequested)
                {
                    // MainWindow didn't reply CallReady within 5s (e.g. display still settling); retry attach.
                    lock (stateGate)
                    {
                        session.AttachedPipe = null;
                        session.BridgeReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                    RecordEvent("handoff_retry callReady timeout");
                }
                catch { break; }
            }

            long now = Environment.TickCount64;
            if (now - lastLaunchAt >= 3500)
            {
                lastLaunchAt = now;
                string exe = File.Exists(ServiceManager.InstalledServiceExe)
                    ? ServiceManager.InstalledServiceExe
                    : config.InstallExe;
                bool ok = launchUserUi(consoleSessionId, exe, "--service-ui");
                RecordEvent($"handoff_launch_ui sid={consoleSessionId} ok={ok}");
            }
            try { await Task.Delay(350, session.Lifetime.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }

        if (activeCall == session && session.Stage != ServiceStage.NormalDesktop)
        {
            if (fromPreLogin)
            {
                // Keep ConsoleAgent alive in restricted pre-login mode rather than dropping a verified owner;
                // allow watchdog to retry handoff cleanly on subsequent checks.
                lock (stateGate)
                {
                    session.HandoffStarted = false;
                    session.AttachedPipe = null;
                }
                RecordEvent("handoff_deferred will retry while ConsoleAgent stays active");
            }
            else
            {
                await EndActiveCallAsync("無法銜接使用者桌面工作階段，已安全結束連線", notifyHub: true).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> TryAttachActiveCallToUiAsync()
    {
        ActiveSession? session;
        NamedPipeServerStream? pipe;
        SemaphoreSlim? wl;
        uint sessionOfUi;
        bool alreadySent;
        bool fromPreLogin;
        lock (stateGate)
        {
            session = activeCall;
            pipe = uiPipe;
            wl = uiWriteLock;
            sessionOfUi = uiSessionId;
            if (session == null || pipe is not { IsConnected: true } || wl == null)
                return false;
            bool waitingForAttach = session.Stage == ServiceStage.Transitioning ||
                (session.Stage == ServiceStage.PreLoginConsole && session.HandoffStarted);
            if (!waitingForAttach) return false;
            if (verifyClientSid && session.TargetConsoleSession != 0xFFFFFFFF && sessionOfUi != session.TargetConsoleSession)
                return false;
            alreadySent = ReferenceEquals(session.AttachedPipe, pipe);
            fromPreLogin = session.FromPreLoginHandoff;
            if (!alreadySent) session.AttachedPipe = pipe;
        }
        if (alreadySent) return true;

        try
        {
            var begin = new BridgeCallBegin(
                session.Id, session.Peer, PasswordAccess: true, ViewOnly: !config.Policy.Input,
                FromPreLogin: fromPreLogin, PolicyFlags: config.Policy.Flags,
                PendingFrames: 0);
            RecordEvent($"handoff_attach_sent sid={sessionOfUi} fromPreLogin={fromPreLogin}");
            await ServiceIpc.WriteJsonAsync(pipe, IpcKind.CallBegin, begin, wl, session.Lifetime.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            lock (stateGate) { if (ReferenceEquals(session.AttachedPipe, pipe)) session.AttachedPipe = null; }
            return false;
        }
    }

    private async Task SendCallPacketAsync(ActiveSession session, byte[] payload)
    {
        if (activeCall != session || assist is not { Connected: true } conn) return;
        try
        {
            byte[] sealedPacket;
            lock (session.Cipher) sealedPacket = session.Cipher.Seal(payload);
            await conn.Send(sealedPacket, true).ConfigureAwait(false);
        }
        catch
        {
            await EndActiveCallAsync("傳送資料失敗", notifyHub: false).ConfigureAwait(false);
        }
    }

    private async Task SendAssistAsync(object message)
    {
        var link = assist;
        if (link is not { Connected: true }) return;
        try { await link.Signal(message).ConfigureAwait(false); }
        catch { link.Dispose(); }
    }

    private async Task ForwardEventToUiAsync(AssistEvent msg)
    {
        NamedPipeServerStream? pipe;
        SemaphoreSlim? wl;
        lock (stateGate) { pipe = uiPipe; wl = uiWriteLock; }
        if (pipe is not { IsConnected: true } || wl == null) return;
        try { await ServiceIpc.WriteJsonAsync(pipe, IpcKind.AssistEvent, msg, wl, cts.Token).ConfigureAwait(false); }
        catch { }
    }

    private async Task PushStatusToUiAsync()
    {
        NamedPipeServerStream? pipe;
        SemaphoreSlim? wl;
        lock (stateGate) { pipe = uiPipe; wl = uiWriteLock; }
        if (pipe is not { IsConnected: true } || wl == null) return;
        var (_, sasAllowed) = ServiceManager.ReadSasPolicy();
        var status = new ServiceLiveStatus(
            Online: assistOnline,
            Number: config.AssistNumber,
            Paused: config.Paused,
            Locked: config.Locked,
            PreLoginActive: activeCall?.Stage is ServiceStage.PreLoginConsole or ServiceStage.Transitioning,
            NormalActive: activeCall?.Stage == ServiceStage.NormalDesktop,
            ActivePeer: activeCall?.Peer,
            CloudflareTrustRequired: config.Cloudflare?.RequireCloudflareTrust == true,
            CloudflareTrustOk: cfTrustOk,
            CloudflareTrustNote: cfTrustNote,
            SasAllowed: sasAllowed,
            ConsoleDesktop: lastConsoleDesktop,
            LastEvent: lastEvent,
            Colo: assistColo,
            MaxBytes: assistMaxBytes,
            AssistCenter: activeAssistCenter ?? config.AssistCenter ?? assistUri.AbsoluteUri);
        try { await ServiceIpc.WriteJsonAsync(pipe, IpcKind.StatusUpdate, status, wl, cts.Token).ConfigureAwait(false); }
        catch { }
    }

    private void EndPendingAuth(bool notify)
    {
        var req = Interlocked.Exchange(ref pendingAuth, null);
        if (req == null) return;
        req.Cipher?.Dispose();
        if (notify) _ = SendAssistAsync(new { type = "end", id = req.Id });
    }

    private async Task EndActiveCallAsync(string reason, bool notifyHub)
    {
        var session = Interlocked.Exchange(ref activeCall, null);
        if (session == null) return;
        session.Dispose();
        if (notifyHub) await SendAssistAsync(new { type = "end", id = session.Id }).ConfigureAwait(false);

        NamedPipeServerStream? pipe;
        SemaphoreSlim? wl;
        lock (stateGate) { pipe = uiPipe; wl = uiWriteLock; }
        if (pipe is { IsConnected: true } && wl != null)
        {
            try { await ServiceIpc.WriteJsonAsync(pipe, IpcKind.CallEnd, new BridgeCallEnd(session.Id, reason), wl, cts.Token).ConfigureAwait(false); }
            catch { }
        }
        await PushStatusToUiAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        cts.Cancel();
        EndPendingAuth(notify: false);
        var session = Interlocked.Exchange(ref activeCall, null);
        session?.Dispose();
        assist?.Dispose();
        lock (stateGate) { uiPipe?.Dispose(); uiPipe = null; }
        cts.Dispose();
    }
}
