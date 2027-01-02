using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace MyLink;

internal enum IpcKind : byte
{
    // Service <-> ConsoleAgent
    AgentDesktopState = 1,
    AgentRequestFrame = 2,
    AgentFrame = 3,
    AgentInput = 4,
    AgentInputResult = 5,
    AgentStop = 6,

    // Service <-> Owner User GUI (MyLink.Service.v1)
    StatusUpdate = 20,
    ConfigSync = 21,
    StopActiveCall = 22,
    CallBegin = 23,
    CallReady = 24,
    CallPacket = 25,
    CallEnd = 26,
    AssistSignal = 27,
    AssistBinary = 28,
    AssistEvent = 29,
    UiHello = 30
}

internal sealed record AgentDesktopInfo(string Desktop, uint SessionId, int Width, int Height);

internal sealed record ServiceLiveStatus(
    bool Online,
    string? Number,
    bool Paused,
    bool Locked,
    bool PreLoginActive,
    bool NormalActive,
    string? ActivePeer,
    bool CloudflareTrustRequired,
    bool CloudflareTrustOk,
    string CloudflareTrustNote,
    bool SasAllowed,
    string ConsoleDesktop,
    string LastEvent = "",
    string? Colo = null,
    int MaxBytes = 0,
    string? AssistCenter = null);

internal sealed record ServiceConfigUpdate(
    bool? Paused = null,
    HostPolicy? Policy = null,
    string[]? Blocked = null,
    AccessVerifier? Credential = null,
    bool ClearCredential = false,
    CloudflareTrustConfig? Cloudflare = null,
    bool ClearCloudflare = false,
    string? AssistSecret = null,
    string? AssistNumber = null,
    string? AssistCenter = null,
    bool ClearAssistCenter = false);

internal sealed record BridgeCallBegin(
    Guid Id,
    string Peer,
    bool PasswordAccess,
    bool ViewOnly,
    bool FromPreLogin,
    byte PolicyFlags,
    int PendingFrames);

internal sealed record BridgeCallEnd(Guid Id, string Reason);

internal sealed record UiHelloInfo(uint SessionId, string UserSid);

internal static class ServiceIpc
{
    internal const string ControlPipeName = "MyLink.Service.v1";
    internal const int MaxPayload = 4 * 1024 * 1024;

    internal static NamedPipeServerStream CreateSystemOnlyServer(string pipeName, int maxInstances = 1)
    {
        var security = new PipeSecurity();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(
            pipeName, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 65536, 65536, security);
    }

    internal static NamedPipeServerStream CreateOwnerServer(string pipeName, string ownerSid, int maxInstances = 2)
    {
        var security = new PipeSecurity();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var owner = new SecurityIdentifier(ownerSid);
        security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(admins, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(
            pipeName, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 65536, 65536, security);
    }

    internal static async Task WriteAsync(Stream stream, IpcKind kind, ReadOnlyMemory<byte> payload,
        SemaphoreSlim writeLock, CancellationToken ct)
    {
        if (payload.Length > MaxPayload) throw new InvalidDataException();
        var header = new byte[5];
        header[0] = (byte)kind;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);
        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Write header + payload in one kernel write; never call FlushAsync on a
            // Windows NamedPipeStream because FlushFileBuffers blocks until the peer reads!
            if (payload.Length == 0)
            {
                await stream.WriteAsync(header, ct).ConfigureAwait(false);
            }
            else
            {
                var frame = new byte[5 + payload.Length];
                header.CopyTo(frame, 0);
                payload.CopyTo(frame.AsMemory(5));
                await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            }
        }
        finally { writeLock.Release(); }
    }

    internal static Task WriteJsonAsync<T>(Stream stream, IpcKind kind, T value,
        SemaphoreSlim writeLock, CancellationToken ct) =>
        WriteAsync(stream, kind, JsonSerializer.SerializeToUtf8Bytes(value), writeLock, ct);

    internal static async Task<(IpcKind Kind, byte[] Payload)?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[5];
        int read = 0;
        while (read < 5)
        {
            int n = await stream.ReadAsync(header.AsMemory(read, 5 - read), ct).ConfigureAwait(false);
            if (n == 0) return null;
            read += n;
        }
        var kind = (IpcKind)header[0];
        int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        if (length is < 0 or > MaxPayload) throw new InvalidDataException();
        var payload = length == 0 ? [] : new byte[length];
        if (length > 0) await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return (kind, payload);
    }

    internal static T ParseJson<T>(byte[] payload) =>
        JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidDataException();

    internal static bool TryGetClientProcess(NamedPipeServerStream pipe, out uint pid, out uint sessionId)
    {
        pid = 0;
        sessionId = 0;
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out pid)) return false;
        return ProcessIdToSessionId(pid, out sessionId);
    }

    internal static string? TryGetProcessUserSid(uint pid)
    {
        nint proc = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (proc == 0) return null;
        try
        {
            if (!OpenProcessToken(proc, 0x0008, out nint token)) return null; // TOKEN_QUERY
            try { return ServiceManager.ReadTokenUserSid(token); }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(proc); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(nint pipe, out uint clientProcessId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);
}
