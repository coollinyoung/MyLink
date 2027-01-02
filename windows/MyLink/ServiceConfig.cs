using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace MyLink;

internal enum ServiceStage : byte
{
    NormalDesktop = 0,
    PreLoginConsole = 1,
    Transitioning = 2
}

internal enum SasOutcome : byte
{
    Sent = 0,
    PolicyBlocked = 1,
    Unsupported = 2,
    NotInPreLogin = 3
}

internal sealed record CloudflareTrustConfig(
    string Address,
    Guid Instance,
    string? Browser,
    string? Session,
    bool RequireCloudflareTrust);

internal sealed record ServiceConfig(
    string OwnerSid,
    string OwnerAccount,
    string InstallExe,
    string? AssistSecret,
    string? AssistNumber,
    AccessVerifier? Credential,
    bool Paused,
    string[] Blocked,
    HostPolicy Policy,
    int Failures = 0,
    long LockedUntil = 0,
    CloudflareTrustConfig? Cloudflare = null,
    string? AssistCenter = null)
{
    internal bool Locked => LockedUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal bool HasCredential => Credential != null;
}

internal sealed record ServiceAuthResult(bool Allowed, string Reason);

internal static class ServiceAuthorization
{
    // Pre-login service access is strictly fail-closed:
    // - Service must not be paused or locked out
    // - Screen sharing must be enabled
    // - Caller ID must be valid, not self, not blocked
    // - Local Trusted ID allowlist MUST contain the caller (empty list rejects all)
    // - If Cloudflare Personal Worker trust is enabled, caller ID must ALSO appear
    //   as an enrolled device in the live Personal Worker directory
    internal static ServiceAuthResult EvaluateIncoming(
        ServiceConfig config,
        string? peerId,
        bool cloudflareChecked,
        IReadOnlySet<string>? cloudflareEnrolledIds,
        long? nowUnixSeconds = null)
    {
        long now = nowUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (config.Credential == null || string.IsNullOrEmpty(config.AssistNumber))
            return new(false, "尚未設定無人值守密碼");
        if (config.Paused) return new(false, "已暫停接收");
        if (!config.Policy.Screen) return new(false, "已禁止本機畫面分享");
        if (config.LockedUntil > now) return new(false, "密碼驗證已暫時鎖定");
        if (!AssistIdentity.Valid(peerId) || peerId == config.AssistNumber) return new(false, "無效 ID");
        if (config.Blocked.Contains(peerId!)) return new(false, "已封鎖");
        if (config.Policy.Trusted.Length == 0 || !config.Policy.Trusted.Contains(peerId!))
            return new(false, "非信任 ID");
        if (config.Cloudflare is { RequireCloudflareTrust: true })
        {
            if (!cloudflareChecked || cloudflareEnrolledIds == null)
                return new(false, "無法核對 Cloudflare 信任裝置");
            if (!cloudflareEnrolledIds.Contains(peerId!))
                return new(false, "非 Cloudflare 已核准裝置");
        }
        return new(true, "OK");
    }

    // Never allow pre-login features beyond basic screen + keyboard/mouse.
    internal static HostPolicy PreLoginPolicy(HostPolicy ownerPolicy) => new(
        Screen: ownerPolicy.Screen,
        Input: ownerPolicy.Input,
        Audio: false,
        Text: false,
        Import: false,
        Export: false,
        TrustedOnly: true,
        Trusted: ownerPolicy.Trusted);

    internal static bool IsAuthorizedOwnerSession(ServiceConfig config, string? sessionUserSid) =>
        !string.IsNullOrEmpty(sessionUserSid) &&
        string.Equals(config.OwnerSid, sessionUserSid, StringComparison.OrdinalIgnoreCase);
}

internal sealed class ServiceStore(string directory, DataProtectionScope scope = DataProtectionScope.LocalMachine, bool enforceAcl = true)
{
    internal static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MyLink", "Service");

    internal static ServiceStore Default => new(DefaultDirectory);

    internal string ConfigPath => Path.Combine(directory, "service.dat");
    internal string SasBackupPath => Path.Combine(directory, "sas-prev.txt");
    internal bool Exists => File.Exists(ConfigPath);

    private readonly object gate = new();
    private ServiceConfig? cached;

    internal ServiceConfig? Read()
    {
        lock (gate)
        {
            if (!File.Exists(ConfigPath)) return cached = null;
            var info = new FileInfo(ConfigPath);
            if (info.Length is <= 0 or > 65536) throw new InvalidDataException();
            var encrypted = File.ReadAllBytes(ConfigPath);
            var plain = ProtectedData.Unprotect(encrypted, null, scope);
            try
            {
                var config = JsonSerializer.Deserialize<ServiceConfig>(plain) ?? throw new InvalidDataException();
                Validate(config);
                return cached = config;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
    }

    internal void Save(ServiceConfig config)
    {
        Validate(config);
        lock (gate)
        {
            EnsureSecureDirectory(directory, enforceAcl);
            var plain = JsonSerializer.SerializeToUtf8Bytes(config);
            var temp = ConfigPath + "." + Guid.NewGuid().ToString("N");
            try
            {
                var encrypted = ProtectedData.Protect(plain, null, scope);
                if (encrypted.Length > 65536) throw new InvalidDataException();
                File.WriteAllBytes(temp, encrypted);
                File.Move(temp, ConfigPath, overwrite: true);
                cached = config;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
                if (File.Exists(temp)) File.Delete(temp);
            }
        }
    }

    internal ServiceConfig RecordFailure()
    {
        lock (gate)
        {
            var current = cached ?? Read() ?? throw new InvalidOperationException();
            int failures = current.Failures + 1;
            var next = failures < 5
                ? current with { Failures = failures }
                : current with { Failures = 0, LockedUntil = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300 };
            cached = next;
            Save(next);
            return next;
        }
    }

    internal ServiceConfig RecordSuccess()
    {
        lock (gate)
        {
            var current = cached ?? Read() ?? throw new InvalidOperationException();
            if (current.Failures == 0 && current.LockedUntil == 0) return current;
            var next = current with { Failures = 0, LockedUntil = 0 };
            Save(next);
            return next;
        }
    }

    internal void DeleteAll()
    {
        lock (gate)
        {
            cached = null;
            if (Directory.Exists(directory))
            {
                foreach (var file in Directory.GetFiles(directory))
                {
                    try { File.Delete(file); } catch { }
                }
                try { Directory.Delete(directory, true); } catch { }
            }
        }
    }

    internal static void Validate(ServiceConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.OwnerSid) || !config.OwnerSid.StartsWith("S-1-", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid owner SID");
        if (config.AssistSecret != null && (config.AssistSecret is not { Length: 64 } || !config.AssistSecret.All(char.IsAsciiHexDigitUpper)))
            throw new InvalidDataException("Invalid Assist secret");
        if (config.AssistNumber != null && !AssistIdentity.Valid(config.AssistNumber))
            throw new InvalidDataException("Invalid Assist ID");
        if (config.Credential != null && config.Credential is not { Salt.Length: 32, Verifier.Length: 384 })
            throw new InvalidDataException("Invalid unattended credential");
        if (config.Blocked == null || config.Policy == null || config.Policy.Trusted == null)
            throw new InvalidDataException("Missing policy");
        if (config.Policy.Trusted.Length > 200 || !config.Policy.Trusted.All(AssistIdentity.Valid))
            throw new InvalidDataException("Invalid trusted list");
        if (config.Failures is < 0 or > 4 || config.LockedUntil < 0)
            throw new InvalidDataException("Invalid lockout state");
        if (config.Cloudflare is { } cf)
        {
            if (cf.Instance == Guid.Empty || string.IsNullOrWhiteSpace(cf.Address))
                throw new InvalidDataException("Invalid Cloudflare config");
            Profile.Parse(cf.Address);
        }
        if (config.AssistCenter != null &&
            (!Uri.TryCreate(config.AssistCenter, UriKind.Absolute, out var centerUri) || !AssistConnection.ValidCenter(centerUri)))
            throw new InvalidDataException("Invalid Assist center");
    }

    internal static void EnsureSecureDirectory(string path, bool enforceAcl)
    {
        Directory.CreateDirectory(path);
        if (!enforceAcl) return;
        try
        {
            var info = new DirectoryInfo(path);
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        catch (UnauthorizedAccessException)
        {
            // Non-admin callers in unit tests or staging should set enforceAcl=false.
            throw;
        }
    }

    // Export a one-time handoff file readable only by CurrentUser, Administrators, and SYSTEM.
    internal static string WriteHandoff(ServiceConfig config, string? directory = null, bool enforceAcl = true)
    {
        Validate(config);
        var dir = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyLink", "ServiceHandoff");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"handoff-{Guid.NewGuid():N}.dat");
        var plain = JsonSerializer.SerializeToUtf8Bytes(config);
        try
        {
            // Protected with LocalMachine so the elevated admin helper can decrypt it
            // immediately, while NTFS ACL restricts file access to CurrentUser + Admins + SYSTEM.
            var encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.LocalMachine);
            File.WriteAllBytes(file, encrypted);
            if (enforceAcl)
            {
                var info = new FileInfo(file);
                var security = new FileSecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                var me = WindowsIdentity.GetCurrent().User!;
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                security.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
                info.SetAccessControl(security);
            }
            return file;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static ServiceConfig ConsumeHandoff(string path)
    {
        byte[] encrypted;
        try
        {
            if (!File.Exists(path)) throw new FileNotFoundException();
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > 65536) throw new InvalidDataException();
            encrypted = File.ReadAllBytes(path);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
        var plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.LocalMachine);
        try
        {
            var config = JsonSerializer.Deserialize<ServiceConfig>(plain) ?? throw new InvalidDataException();
            Validate(config);
            return config;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
