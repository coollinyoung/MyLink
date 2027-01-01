using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace MyLink;

internal enum ServiceInstallState
{
    NotInstalled,
    Stopped,
    Running,
    Starting,
    Stopping,
    Unknown
}

internal sealed record ConsoleSessionInfo(
    uint SessionId,
    bool HasConsole,
    bool IsLoggedIn,
    bool IsLocked,
    string? UserSid);

internal sealed record ServiceHostStatus(
    ServiceInstallState InstallState,
    bool ConfigPresent,
    bool SasAllowed,
    int SasPolicyValue);

internal static class ServiceManager
{
    internal const string ServiceName = "MyLinkService";
    internal const string ServiceDisplayName = "MyLink Personal Service";
    internal const string ServiceDescription = "提供 MyLink 登入前實體主控台無人值守連線與工作階段銜接服務。";

    internal static string ProgramFilesDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MyLink");
    internal static string LegacyServiceDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MyLink Personal");
    internal static string InstalledServiceExe => Path.Combine(ProgramFilesDir, "MyLink.exe");

    private const string SasPolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string SasPolicyValueName = "SoftwareSASGeneration";

    internal static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static (int Value, bool AllowsServices) ReadSasPolicy()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(SasPolicyKey, false);
            var raw = key?.GetValue(SasPolicyValueName);
            if (raw is int value) return (value, (value & 1) != 0);
        }
        catch { }
        return (0, false);
    }

    internal static SasOutcome SendSecureAttentionSequence()
    {
        var (_, allowed) = ReadSasPolicy();
        if (!allowed) return SasOutcome.PolicyBlocked;
        try
        {
            SendSAS(false);
            return SasOutcome.Sent;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return SasOutcome.Unsupported;
        }
        catch
        {
            return SasOutcome.Unsupported;
        }
    }

    internal static ServiceHostStatus QueryStatus(ServiceStore? store = null)
    {
        store ??= ServiceStore.Default;
        var (sasValue, sasAllowed) = ReadSasPolicy();
        var state = QueryServiceInstallState();
        bool configPresent = false;
        try { configPresent = store.Exists; } catch { }
        return new(state, configPresent, sasAllowed, sasValue);
    }

    internal static ServiceInstallState QueryServiceInstallState()
    {
        nint scm = OpenSCManagerW(null, null, 0x0001); // SC_MANAGER_CONNECT
        if (scm == 0) return ServiceInstallState.Unknown;
        try
        {
            nint svc = OpenServiceW(scm, ServiceName, 0x0004); // SERVICE_QUERY_STATUS
            if (svc == 0)
            {
                int err = Marshal.GetLastWin32Error();
                return err == 1060 ? ServiceInstallState.NotInstalled : ServiceInstallState.Unknown;
            }
            try
            {
                if (!QueryServiceStatus(svc, out var status)) return ServiceInstallState.Unknown;
                return status.CurrentState switch
                {
                    1 => ServiceInstallState.Stopped,
                    2 => ServiceInstallState.Starting,
                    3 => ServiceInstallState.Stopping,
                    4 => ServiceInstallState.Running,
                    _ => ServiceInstallState.Unknown
                };
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    internal static ConsoleSessionInfo QueryConsoleSession()
    {
        uint sid = WTSGetActiveConsoleSessionId();
        if (sid == 0xFFFFFFFF) return new(sid, false, false, true, null);

        string? userSid = null;
        bool loggedIn = false;
        if (WTSQueryUserToken(sid, out nint userToken))
        {
            try
            {
                userSid = ReadTokenUserSid(userToken);
                loggedIn = !string.IsNullOrEmpty(userSid);
            }
            finally { CloseHandle(userToken); }
        }

        // Fallback check on WTSUserName if WTSQueryUserToken isn't available (e.g. non-SYSTEM caller).
        if (!loggedIn && WTSQuerySessionInformationW(0, sid, 5 /* WTSUserName */, out nint namePtr, out int nameBytes))
        {
            try
            {
                string? userName = nameBytes > 2 ? Marshal.PtrToStringUni(namePtr) : null;
                loggedIn = !string.IsNullOrWhiteSpace(userName);
            }
            finally { WTSFreeMemory(namePtr); }
        }

        bool locked = !loggedIn;
        if (loggedIn && WTSQuerySessionInformationW(0, sid, 25 /* WTSSessionInfoEx */, out nint infoPtr, out int infoBytes))
        {
            try
            {
                // On x64 Windows, WTSINFOEXW has 4 bytes of alignment padding after DWORD Level
                // because WTSINFOEX_LEVEL1_W contains 8-byte LARGE_INTEGER fields:
                //   offset 0:  DWORD Level
                //   offset 4:  4 bytes padding
                //   offset 8:  ULONG SessionId
                //   offset 12: WTS_CONNECTSTATE_CLASS SessionState
                //   offset 16: LONG SessionFlags (0 = WTS_SESSIONSTATE_LOCK, 1 = WTS_SESSIONSTATE_UNLOCK)
                if (infoBytes >= 20)
                {
                    int level = Marshal.ReadInt32(infoPtr, 0);
                    if (level == 1)
                    {
                        int sessionFlags = Marshal.ReadInt32(infoPtr, 16);
                        locked = sessionFlags == 0;
                    }
                }
            }
            finally { WTSFreeMemory(infoPtr); }
        }

        return new(sid, true, loggedIn, locked, userSid);
    }

    internal static string? ReadTokenUserSid(nint token)
    {
        GetTokenInformation(token, 1 /* TokenUser */, 0, 0, out int needed);
        if (needed <= 0) return null;
        nint buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (!GetTokenInformation(token, 1, buffer, needed, out _)) return null;
            nint sidPtr = Marshal.ReadIntPtr(buffer);
            if (sidPtr == 0) return null;
            return new SecurityIdentifier(sidPtr).Value;
        }
        catch { return null; }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // Spawn a LocalSystem helper inside the active physical console session (Winlogon/Default).
    internal static (nint ProcessHandle, uint ProcessId) LaunchSystemConsoleAgent(
        uint sessionId, string exePath, string pipeName)
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x02000000 /* MAXIMUM_ALLOWED */, out nint selfToken))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (!DuplicateTokenEx(selfToken, 0x02000000, 0, 2 /* SecurityImpersonation */, 1 /* TokenPrimary */, out nint dupToken))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                uint targetSession = sessionId;
                if (!SetTokenInformation(dupToken, 12 /* TokenSessionId */, ref targetSession, sizeof(uint)))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                var si = new StartupInfo
                {
                    Cb = Marshal.SizeOf<StartupInfo>(),
                    Desktop = @"winsta0\winlogon",
                    Flags = 1, // STARTF_USESHOWWINDOW
                    ShowWindow = 0 // SW_HIDE
                };
                string cmdLine = $"\"{exePath}\" --console-agent \"{pipeName}\"";
                if (!CreateProcessAsUserW(dupToken, exePath, cmdLine, 0, 0, false,
                    0x08000000 /* CREATE_NO_WINDOW */, 0, Path.GetDirectoryName(exePath), ref si, out var pi))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                CloseHandle(pi.Thread);
                return (pi.Process, pi.ProcessId);
            }
            finally { CloseHandle(dupToken); }
        }
        finally { CloseHandle(selfToken); }
    }

    // Launch MyLink UI inside the unlocked owner's user session for NormalDesktop handoff.
    internal static bool LaunchUserSessionApp(uint sessionId, string exePath, string arguments)
    {
        if (!File.Exists(exePath)) return false;
        if (!WTSQueryUserToken(sessionId, out nint userToken)) return false;
        try
        {
            if (!DuplicateTokenEx(userToken, 0x02000000, 0, 2, 1, out nint primaryToken)) return false;
            try
            {
                CreateEnvironmentBlock(out nint env, primaryToken, false);
                try
                {
                    var si = new StartupInfo
                    {
                        Cb = Marshal.SizeOf<StartupInfo>(),
                        Desktop = @"winsta0\default"
                    };
                    string cmdLine = $"\"{exePath}\" {arguments}";
                    uint flags = env != 0 ? 0x00000400u /* CREATE_UNICODE_ENVIRONMENT */ : 0u;
                    if (!CreateProcessAsUserW(primaryToken, exePath, cmdLine, 0, 0, false,
                        flags, env, Path.GetDirectoryName(exePath), ref si, out var pi))
                        return false;
                    CloseHandle(pi.Thread);
                    CloseHandle(pi.Process);
                    return true;
                }
                finally { if (env != 0) DestroyEnvironmentBlock(env); }
            }
            finally { CloseHandle(primaryToken); }
        }
        finally { CloseHandle(userToken); }
    }

    internal const string LaunchUserArgument = "--show";

    // Launched by the elevated installer on completion so MyLink starts directly at normal
    // desktop-user integrity (unelevated) using the active Explorer shell token, with fallback.
    // Always passes --show and SW_SHOWNORMAL so the window opens visibly (neither minimized nor in tray).
    internal static int LaunchAsDesktopUser()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return 1;
            string? dir = Path.GetDirectoryName(exePath);
            string commandLine = $"\"{exePath}\" {LaunchUserArgument}";

            nint shellWnd = GetShellWindow();
            if (shellWnd != 0)
            {
                GetWindowThreadProcessId(shellWnd, out uint shellPid);
                if (shellPid != 0)
                {
                    nint shellProc = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, shellPid);
                    if (shellProc != 0)
                    {
                        try
                        {
                            if (OpenProcessToken(shellProc, 0x0002 | 0x0008 /* TOKEN_DUPLICATE | TOKEN_QUERY */, out nint shellToken))
                            {
                                try
                                {
                                    if (DuplicateTokenEx(shellToken, 0x02000000 /* MAXIMUM_ALLOWED */, 0,
                                        2 /* SecurityImpersonation */, 1 /* TokenPrimary */, out nint primaryToken))
                                    {
                                        try
                                        {
                                            var si = new StartupInfo
                                            {
                                                Cb = Marshal.SizeOf<StartupInfo>(),
                                                Desktop = @"winsta0\default",
                                                Flags = 0x00000001 /* STARTF_USESHOWWINDOW */,
                                                ShowWindow = 1 /* SW_SHOWNORMAL */
                                            };
                                            if (CreateProcessWithTokenW(primaryToken, 0, exePath, commandLine,
                                                0, 0, dir, ref si, out var pi))
                                            {
                                                CloseHandle(pi.Thread);
                                                CloseHandle(pi.Process);
                                                return 0;
                                            }
                                        }
                                        finally { CloseHandle(primaryToken); }
                                    }
                                }
                                finally { CloseHandle(shellToken); }
                            }
                        }
                        finally { CloseHandle(shellProc); }
                    }
                }
            }

            Process.Start(new ProcessStartInfo(exePath, LaunchUserArgument)
            {
                WorkingDirectory = dir ?? "",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Normal
            })?.Dispose();
            return 0;
        }
        catch { return 1; }
    }

    // Invoked by installer during setup. Installs/updates MyLinkService in C:\Program Files\MyLink;
    // preserves any existing ServiceConfig on upgrade and stays fail-closed until configured.
    internal static int InstallAtSetup()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            string ownerSid = id.User?.Value ?? "";
            string ownerAccount = id.Name;
            if (string.IsNullOrEmpty(ownerSid)) return 1;

            string currentExe = Environment.ProcessPath ?? InstalledServiceExe;
            bool elevated = IsAdministrator();
            ServiceConfig? existing = null;
            if (elevated)
            {
                try { existing = ServiceStore.Default.Read(); } catch { }
            }

            var assist = AssistIdentity.Default;
            string? secret = null;
            string? number = null;
            AccessVerifier? credential = null;
            bool paused = false;
            string[] blocked = [];
            HostPolicy policy = HostPolicy.Default;
            try
            {
                secret = assist.Load();
                number = assist.Number;
                credential = assist.Credential;
                paused = assist.Paused;
                blocked = assist.BlockedList;
                policy = assist.Security.Policy;
            }
            catch { }

            ServiceConfig config;
            if (existing != null && (!string.Equals(existing.OwnerSid, ownerSid, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(secret)))
            {
                // Preserve existing service owner and credentials (e.g. installer elevated under another admin account).
                config = existing with { InstallExe = currentExe };
            }
            else
            {
                bool cfEnabled = existing?.Cloudflare?.RequireCloudflareTrust ?? false;
                CloudflareTrustConfig? cf = existing?.Cloudflare;
                try
                {
                    var profile = ProfileStore.Default.Read();
                    if (profile is { Session: not null })
                        cf = new CloudflareTrustConfig(profile.Address, profile.Instance, profile.Browser, profile.Session, cfEnabled);
                }
                catch { }

                config = new ServiceConfig(
                    OwnerSid: ownerSid,
                    OwnerAccount: ownerAccount,
                    InstallExe: currentExe,
                    AssistSecret: secret,
                    AssistNumber: number,
                    Credential: credential,
                    Paused: paused,
                    Blocked: blocked,
                    Policy: policy,
                    Cloudflare: cf);
            }

            if (elevated)
            {
                InstallAndStart(config);
                return 0;
            }

            string handoff = ServiceStore.WriteHandoff(config);
            bool ok = RunElevatedAction($"--service-admin install \"{handoff}\"");
            if (!ok)
            {
                try { if (File.Exists(handoff)) File.Delete(handoff); } catch { }
                return 1;
            }
            return 0;
        }
        catch { return 1; }
    }

    // Elevated helper invoked via UAC from Settings UI or uninstaller.
    internal static int RunAdminCommand(string[] args)
    {
        try
        {
            if (args.Length < 2) return 2;
            string verb = args[1].ToLowerInvariant();
            if (verb == "install" && args.Length >= 3)
            {
                var config = ServiceStore.ConsumeHandoff(args[2]);
                InstallAndStart(config);
                return 0;
            }
            if (verb == "uninstall")
            {
                UninstallService();
                return 0;
            }
            if (verb == "enable-sas")
            {
                EnableSasPolicy(ServiceStore.Default);
                return 0;
            }
            return 2;
        }
        catch
        {
            return 1;
        }
    }

    internal static bool RunElevatedAction(string arguments)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return false;
        try
        {
            using var proc = Process.Start(new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
            if (proc == null) return false;
            proc.WaitForExit();
            return proc.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            // User declined UAC prompt.
            return false;
        }
    }

    private static void InstallAndStart(ServiceConfig config)
    {
        var store = ServiceStore.Default;
        StopExistingService();
        CopyServiceBinaries(config.InstallExe);
        store.Save(config);
        EnableSasPolicy(store);
        RegisterAndStartService();
        CleanupLegacyServiceDir();
    }

    private static void CleanupLegacyServiceDir()
    {
        if (string.Equals(Path.GetFullPath(LegacyServiceDir), Path.GetFullPath(ProgramFilesDir), StringComparison.OrdinalIgnoreCase))
            return;
        if (!Directory.Exists(LegacyServiceDir)) return;
        foreach (var name in new[] { "MyLink.exe", "MyLinkVideo.dll", "MyLinkDisplay.dll" })
        {
            string file = Path.Combine(LegacyServiceDir, name);
            if (!File.Exists(file)) continue;
            try { File.Delete(file); }
            catch { MoveFileExW(file, null, 4 /* MOVEFILE_DELAY_UNTIL_REBOOT */); }
        }
        try { Directory.Delete(LegacyServiceDir, false); }
        catch { MoveFileExW(LegacyServiceDir, null, 4); }
    }

    private static void CopyServiceBinaries(string sourceExe)
    {
        string source = File.Exists(sourceExe) ? sourceExe : (Environment.ProcessPath ?? throw new FileNotFoundException());
        string sourceDir = Path.GetDirectoryName(source)!;
        Directory.CreateDirectory(ProgramFilesDir);

        string targetExe = InstalledServiceExe;
        if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(targetExe), StringComparison.OrdinalIgnoreCase))
            AtomicCopy(source, targetExe);

        foreach (var optional in new[] { "MyLinkVideo.dll", "MyLinkDisplay.dll" })
        {
            string src = Path.Combine(sourceDir, optional);
            string dst = Path.Combine(ProgramFilesDir, optional);
            if (File.Exists(src) && !string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
                AtomicCopy(src, dst);
        }
    }

    private static void AtomicCopy(string source, string destination)
    {
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temp, true);
            for (int i = 0; i < 20; i++)
            {
                try { File.Move(temp, destination, true); return; }
                catch (IOException) when (i < 19) { Thread.Sleep(250); }
                catch (UnauthorizedAccessException) when (i < 19) { Thread.Sleep(250); }
            }
            File.Move(temp, destination, true);
        }
        finally { if (File.Exists(temp)) try { File.Delete(temp); } catch { } }
    }

    private static void EnableSasPolicy(ServiceStore store)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(SasPolicyKey, true);
            if (key == null) return;
            var current = key.GetValue(SasPolicyValueName);
            int curVal = current is int n ? n : 0;
            if ((curVal & 1) == 0)
            {
                if (!File.Exists(store.SasBackupPath))
                {
                    ServiceStore.EnsureSecureDirectory(ServiceStore.DefaultDirectory, true);
                    File.WriteAllText(store.SasBackupPath, current == null ? "none" : curVal.ToString());
                }
                key.SetValue(SasPolicyValueName, curVal | 1, RegistryValueKind.DWord);
            }
        }
        catch { /* Group Policy may lock SoftwareSASGeneration; service reports limitation cleanly. */ }
    }

    private static void RestoreSasPolicy(ServiceStore store)
    {
        try
        {
            if (!File.Exists(store.SasBackupPath)) return;
            string saved = File.ReadAllText(store.SasBackupPath).Trim();
            using var key = Registry.LocalMachine.OpenSubKey(SasPolicyKey, true);
            if (key == null) return;
            if (saved == "none") key.DeleteValue(SasPolicyValueName, false);
            else if (int.TryParse(saved, out int prev)) key.SetValue(SasPolicyValueName, prev, RegistryValueKind.DWord);
        }
        catch { }
    }

    private static void RegisterAndStartService()
    {
        nint scm = OpenSCManagerW(null, null, 0xF003F /* SC_MANAGER_ALL_ACCESS */);
        if (scm == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            string binPath = $"\"{InstalledServiceExe}\" --service";
            nint svc = OpenServiceW(scm, ServiceName, 0xF01FF /* SERVICE_ALL_ACCESS */);
            if (svc == 0)
            {
                svc = CreateServiceW(
                    scm, ServiceName, ServiceDisplayName, 0xF01FF,
                    0x10 /* SERVICE_WIN32_OWN_PROCESS */,
                    0x02 /* SERVICE_AUTO_START */,
                    0x01 /* SERVICE_ERROR_NORMAL */,
                    binPath, null, 0, null, null, null);
                if (svc == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            else
            {
                ChangeServiceConfigW(svc, 0x10, 0x02, 0x01, binPath, null, 0, null, null, null, ServiceDisplayName);
            }
            try
            {
                var desc = new ServiceDescriptionStruct { Description = ServiceDescription };
                ChangeServiceConfig2W(svc, 1 /* SERVICE_CONFIG_DESCRIPTION */, ref desc);

                if (!StartServiceW(svc, 0, 0))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != 1056 /* ERROR_SERVICE_ALREADY_RUNNING */)
                        throw new Win32Exception(err);
                }

                var deadline = Environment.TickCount64 + 12_000;
                while (Environment.TickCount64 < deadline)
                {
                    if (QueryServiceStatus(svc, out var status) && status.CurrentState == 4 /* SERVICE_RUNNING */)
                        return;
                    Thread.Sleep(200);
                }
                throw new TimeoutException("MyLinkService did not reach Running state in time.");
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static void StopExistingService()
    {
        nint scm = OpenSCManagerW(null, null, 0xF003F);
        if (scm == 0) return;
        try
        {
            nint svc = OpenServiceW(scm, ServiceName, 0xF01FF);
            if (svc == 0) return;
            try
            {
                ControlService(svc, 1 /* SERVICE_CONTROL_STOP */, out _);
                var deadline = Environment.TickCount64 + 10_000;
                while (Environment.TickCount64 < deadline)
                {
                    if (!QueryServiceStatus(svc, out var status) || status.CurrentState == 1 /* SERVICE_STOPPED */)
                        break;
                    Thread.Sleep(200);
                }
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    internal static bool ServiceBinaryNeedsUpdate()
    {
        try
        {
            var current = Environment.ProcessPath;
            if (string.IsNullOrEmpty(current) || !File.Exists(current) || !File.Exists(InstalledServiceExe))
                return false;
            if (string.Equals(Path.GetFullPath(current), Path.GetFullPath(InstalledServiceExe), StringComparison.OrdinalIgnoreCase))
                return false;
            var a = new FileInfo(current);
            var b = new FileInfo(InstalledServiceExe);
            if (a.Length != b.Length) return true;
            using var s1 = File.OpenRead(current);
            using var s2 = File.OpenRead(InstalledServiceExe);
            return !System.Security.Cryptography.SHA256.HashData(s1)
                .AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(s2));
        }
        catch { return false; }
    }

    internal static void UninstallService()
    {
        var store = ServiceStore.Default;
        nint scm = OpenSCManagerW(null, null, 0xF003F);
        if (scm != 0)
        {
            try
            {
                nint svc = OpenServiceW(scm, ServiceName, 0xF01FF);
                if (svc != 0)
                {
                    try
                    {
                        ControlService(svc, 1 /* SERVICE_CONTROL_STOP */, out _);
                        var deadline = Environment.TickCount64 + 10_000;
                        while (Environment.TickCount64 < deadline)
                        {
                            if (!QueryServiceStatus(svc, out var status) || status.CurrentState == 1) break;
                            Thread.Sleep(200);
                        }
                        DeleteService(svc);
                    }
                    finally { CloseServiceHandle(svc); }
                }
            }
            finally { CloseServiceHandle(scm); }
        }

        RestoreSasPolicy(store);
        store.DeleteAll();
        // Do not delete ProgramFilesDir (C:\Program Files\MyLink), which is the main application
        // install directory managed by Uninstall-MyLink.exe. Clean only the legacy v0.2.48 service folder.
        CleanupLegacyServiceDir();
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceDescriptionStruct
    {
        public string Description;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Cb;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, CbReserved2;
        public nint LpReserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("sas.dll", SetLastError = true)]
    private static extern void SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);

    [DllImport("kernel32.dll")]
    internal static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out nint token);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(nint server, uint sessionId, int infoClass, out nint buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint memory);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint process, uint access, out nint token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(nint token, int infoClass, nint info, int length, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(nint existing, uint desiredAccess, nint attrs, int impersonationLevel, int tokenType, out nint newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(nint token, int infoClass, ref uint value, uint length);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out nint environment, nint token, bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(nint environment);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(
        nint token, string? appName, string? cmdLine, nint procAttr, nint threadAttr, bool inheritHandles,
        uint creationFlags, nint environment, string? currentDir, ref StartupInfo startupInfo, out ProcessInformation processInfo);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenServiceW(nint scm, string name, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateServiceW(
        nint scm, string name, string displayName, uint access, uint serviceType, uint startType, uint errorControl,
        string binaryPath, string? loadOrderGroup, nint tagId, string? dependencies, string? startName, string? password);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ChangeServiceConfigW(
        nint service, uint serviceType, uint startType, uint errorControl, string binaryPath, string? loadOrderGroup,
        nint tagId, string? dependencies, string? startName, string? password, string displayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ChangeServiceConfig2W(nint service, uint infoLevel, ref ServiceDescriptionStruct info);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartServiceW(nint service, uint argCount, nint args);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(nint service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DeleteService(nint service);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(nint service, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool CloseHandle(nint handle);

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessWithTokenW(
        nint token, uint logonFlags, string? appName, string? cmdLine, uint creationFlags,
        nint environment, string? currentDir, ref StartupInfo startupInfo, out ProcessInformation processInfo);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileExW(string existing, string? next, uint flags);
}
