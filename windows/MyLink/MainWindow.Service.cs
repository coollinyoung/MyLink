using System.Security.Principal;
using System.Windows;

namespace MyLink;

public partial class MainWindow
{
    internal string? ServicePipeOverride { get; init; }
    private ServiceBridgeClient? serviceBridge;
    private bool serviceBridgeConnected;
    private ServiceLiveStatus? serviceLiveStatus;

    internal bool ServiceBridgeConnected => serviceBridgeConnected && serviceBridge?.Connected == true;
    internal bool ServiceAssistOnline => ServiceBridgeConnected && serviceLiveStatus?.Online == true;

    private void StartServiceBridge()
    {
        if (serviceBridge != null) return;
        if (!registerNumber && string.IsNullOrEmpty(ServicePipeOverride)) return;
        var pipeName = string.IsNullOrEmpty(ServicePipeOverride) ? ServiceIpc.ControlPipeName : ServicePipeOverride;
        var bridge = serviceBridge = new ServiceBridgeClient(pipeName);
        bridge.ConnectionChanged += connected => Dispatcher.InvokeAsync(() => OnServiceBridgeConnectionChanged(connected));
        bridge.StatusReceived += status => Dispatcher.InvokeAsync(() => OnServiceStatusReceived(status));
        bridge.CallBegan += begin => Dispatcher.InvokeAsync(() => OnServiceCallBegan(begin));
        bridge.CallPacketReceived += packet => Dispatcher.InvokeAsync(() => OnServiceCallPacket(packet));
        bridge.CallEnded += ended => Dispatcher.InvokeAsync(() => OnServiceCallEnded(ended));
        bridge.AssistEventReceived += ev => Dispatcher.InvokeAsync(() =>
        {
            if (ServiceBridgeConnected) AssistMessage(ev);
        });
        bridge.AssistBinaryReceived += packet => Dispatcher.InvokeAsync(() =>
        {
            if (ServiceBridgeConnected && call is { Quick: true, Ready: true, ServiceBridge: false } active && CanAssist)
                ReceiveRelay(active, active.Cipher.Open(packet));
        });
        bridge.Start();
    }

    private void DisposeServiceBridge()
    {
        serviceBridge?.Dispose();
        serviceBridge = null;
        serviceBridgeConnected = false;
        serviceLiveStatus = null;
    }

    private void OnServiceBridgeConnectionChanged(bool connected)
    {
        serviceBridgeConnected = connected;
        if (connected)
        {
            // Service owns the single AssistHub WebSocket; stop any local duplicate socket.
            if (assistLoop != null && (call == null || call.ServiceBridge))
                StopAssistService(keepServiceCall: true);
            try { QuickIdentity.Load(); } catch { }
        }
        else
        {
            serviceLiveStatus = null;
            if (call is { ServiceBridge: true })
                EndDesktop(notify: false, message: "系統服務連線已中斷，遠端桌面已結束。", outcome: LostLink);
            if (idEnabled && assistLoop == null)
                StartAssistService();
        }
        RefreshAssist();
        RefreshServiceSettingsUi();
    }

    private void OnServiceStatusReceived(ServiceLiveStatus status)
    {
        serviceLiveStatus = status;
        if (status.Number != null && QuickIdentity.Number == null)
        {
            try { QuickIdentity.Load(); QuickIdentity.Bind(status.Number); } catch { }
        }
        else if (status.Number == null)
        {
            try
            {
                QuickIdentity.Load();
                if (QuickIdentity.Number != null) SyncServiceConfig();
            }
            catch { }
        }
        RefreshAssist();
        RefreshServiceSettingsUi();
    }

    private void OnServiceCallBegan(BridgeCallBegin begin)
    {
        if (call is { ServiceBridge: true } existing && existing.Id == begin.Id)
        {
            _ = serviceBridge?.SendCallReadyAsync();
            return;
        }
        if (call != null) EndDesktop(notify: false);
        if (!Policy.Screen)
        {
            _ = serviceBridge?.SendCallEndAsync(begin.Id, Denied);
            return;
        }
        var peer = new Device(Guid.NewGuid(), AssistIdentity.Format(begin.Peer), "desktop", 0, true, false);
        try
        {
            var current = StartDesktop(begin.Id, peer, viewer: false,
                assistCipher: new DesktopCipher(AssistConnection.Protocol, begin.Id, false),
                viewOnly: begin.ViewOnly || !Policy.Input,
                password: begin.PasswordAccess,
                serviceBridge: true);
            current.Modern = begin.FromPreLogin;
            current.Pipeline = begin.FromPreLogin;
            RefreshSharing();
            ReadyDesktop(current, 30);
            AssistInfo.Text = $"{peer.Name}  ·  服務模式無人值守連線中。";
            _ = serviceBridge?.SendCallReadyAsync();
        }
        catch
        {
            EndDesktop(notify: false);
            // If handing off from an active pre-login ConsoleAgent, do NOT terminate the session;
            // let the service keep ConsoleAgent streaming and retry handoff once the desktop settles.
            if (!begin.FromPreLogin)
                _ = serviceBridge?.SendCallEndAsync(begin.Id, "無法建立使用者桌面工作階段");
        }
    }

    private void OnServiceCallPacket(byte[] packet)
    {
        if (call is { ServiceBridge: true, Ready: true } current)
        {
            try { ReceiveRelay(current, packet); }
            catch { EndDesktop(message: "無法處理遠端指令，已停止連線。"); }
        }
    }

    private void OnServiceCallEnded(BridgeCallEnd ended)
    {
        if (call is { ServiceBridge: true } current && current.Id == ended.Id)
            EndDesktop(notify: false, message: ended.Reason, outcome: NormalEnd);
    }

    internal void SyncServiceConfig(bool clearCredential = false)
    {
        if (!ServiceBridgeConnected || serviceBridge == null) return;
        try
        {
            string secret = QuickIdentity.Load();
            CloudflareTrustConfig? cf = BuildCloudflareTrustConfig();
            var update = new ServiceConfigUpdate(
                Paused: QuickIdentity.Paused,
                Policy: Policy,
                Blocked: QuickIdentity.BlockedList,
                Credential: QuickIdentity.Credential,
                ClearCredential: clearCredential,
                Cloudflare: cf,
                ClearCloudflare: cf == null,
                AssistSecret: secret,
                AssistNumber: QuickIdentity.Number);
            _ = serviceBridge.SyncConfigAsync(update);
        }
        catch { }
    }

    private CloudflareTrustConfig? BuildCloudflareTrustConfig()
    {
        bool wantCloudflare = ServiceCloudflareTrust?.IsChecked == true;
        var profile = target ?? saved;
        if (!wantCloudflare || profile == null || string.IsNullOrEmpty(profile.Session)) return null;
        return new CloudflareTrustConfig(profile.Address, profile.Instance, profile.Browser, profile.Session, true);
    }

    private void RefreshServiceSettingsUi(string? notice = null)
    {
        if (ServiceStateText == null) return;
        var host = ServiceManager.QueryStatus();
        bool installed = host.InstallState != ServiceInstallState.NotInstalled;
        bool running = host.InstallState == ServiceInstallState.Running;
        bool connected = ServiceBridgeConnected;
        var live = serviceLiveStatus;

        ServiceStateText.Text = host.InstallState switch
        {
            ServiceInstallState.NotInstalled => "服務狀態：未啟用（預設關閉，不提供登入前存取）",
            ServiceInstallState.Running when connected && live?.Online == true =>
                live.PreLoginActive ? "服務狀態：執行中 · 登入前主控台連線中" :
                live.NormalActive ? "服務狀態：執行中 · 一般桌面連線中" :
                live.Paused ? "服務狀態：執行中 · 已暫停接收" :
                live.Locked ? "服務狀態：執行中 · 密碼驗證暫時鎖定" :
                "服務狀態：執行中 · 原 ID 已在線待命",
            ServiceInstallState.Running => "服務狀態：執行中 · 等待 ID 中心連線",
            ServiceInstallState.Stopped => "服務狀態：已安裝但已停止",
            ServiceInstallState.Starting => "服務狀態：正在啟動…",
            ServiceInstallState.Stopping => "服務狀態：正在停止…",
            _ => "服務狀態：無法查詢（請確認系統權限）"
        };

        string sasNote = host.SasAllowed
            ? "Ctrl+Alt+Del (SAS)：已允許服務傳送"
            : "Ctrl+Alt+Del (SAS)：未啟用（啟用服務時會設定 SoftwareSASGeneration）";
        bool binaryOutdated = installed && ServiceManager.ServiceBinaryNeedsUpdate();
        string trustNote = live != null
            ? $"信任清單：{Policy.Trusted.Length} 筆 · {live.CloudflareTrustNote}"
            : $"信任清單：{Policy.Trusted.Length} 筆（啟用登入前存取至少須加入 1 個已信任 ID）";
        string eventNote = live != null && !string.IsNullOrEmpty(live.LastEvent)
            ? $"\n最近事件：{live.LastEvent}"
            : "";
        ServiceDetailText.Text = $"{trustNote}\n{sasNote}{eventNote}";

        bool free = call == null && invitation == null && ipDial == null && !busy && !savingIp;
        bool hasPersonal = (target ?? saved)?.Session != null;
        ServiceCloudflareTrust.IsEnabled = free && hasPersonal;
        if (!hasPersonal && ServiceCloudflareTrust.IsChecked == true) ServiceCloudflareTrust.IsChecked = false;

        EnableServiceButton.Visibility = VisibleIf(!installed);
        EnableServiceButton.IsEnabled = free;
        UpdateServiceButton.Visibility = VisibleIf(installed);
        UpdateServiceButton.Content = binaryOutdated ? "更新服務程式並同步（需管理員）" : "同步設定至服務";
        UpdateServiceButton.IsEnabled = free && (running || binaryOutdated);
        DisableServiceButton.Visibility = VisibleIf(installed);
        DisableServiceButton.IsEnabled = !busy && !savingIp;

        if (notice != null) ServiceNotice.Text = notice;
        else if (binaryOutdated) ServiceNotice.Text = "偵測到系統服務程式與目前版本不同，請按「更新服務程式並同步」以套用最新修正。";
        else if (!installed) ServiceNotice.Text = "";
        ServiceNotice.Visibility = VisibleIf(ServiceNotice.Text.Length > 0);
    }

    private async void EnableServiceClick(object sender, RoutedEventArgs e)
    {
        if (call != null || invitation != null || ipDial != null || busy)
        {
            RefreshServiceSettingsUi("請先結束目前的遠端連線再啟用服務模式。");
            return;
        }
        try { QuickIdentity.Load(); }
        catch
        {
            RefreshServiceSettingsUi("無法讀取本機 ID 設定。");
            return;
        }
        if (!idEnabled || QuickIdentity.Number == null)
        {
            RefreshServiceSettingsUi("請先開啟 ID 連線並等待取得九位數 ID。");
            return;
        }
        if (QuickIdentity.Credential == null)
        {
            RefreshServiceSettingsUi("請先在首頁設定「無人值守密碼」，才能啟用登入前服務模式。");
            return;
        }
        if (!Policy.Screen || !Policy.Input)
        {
            RefreshServiceSettingsUi("請先在「安全性 → 分享權限」開啟觀看畫面與鍵鼠操作。");
            return;
        }
        if (Policy.Trusted.Length == 0)
        {
            RefreshServiceSettingsUi("為保護登入前主控台安全，請先到「安全性 → 已信任裝置」至少加入 1 個信任 ID（例如家用 A 電腦 ID）。");
            return;
        }

        // Force local TrustedOnly on for pre-login safety if not already enabled.
        if (!Policy.TrustedOnly)
        {
            try { Security.Save(Policy with { TrustedOnly = true }); }
            catch
            {
                RefreshServiceSettingsUi("無法更新信任清單設定。");
                return;
            }
        }

        using var id = WindowsIdentity.GetCurrent();
        string ownerSid = id.User?.Value ?? "";
        string ownerAccount = id.Name;
        if (string.IsNullOrEmpty(ownerSid))
        {
            RefreshServiceSettingsUi("無法取得目前 Windows 帳戶 SID。");
            return;
        }

        var config = new ServiceConfig(
            OwnerSid: ownerSid,
            OwnerAccount: ownerAccount,
            InstallExe: Environment.ProcessPath ?? ServiceManager.InstalledServiceExe,
            AssistSecret: QuickIdentity.Load(),
            AssistNumber: QuickIdentity.Number,
            Credential: QuickIdentity.Credential,
            Paused: QuickIdentity.Paused,
            Blocked: QuickIdentity.BlockedList,
            Policy: Policy,
            Cloudflare: BuildCloudflareTrustConfig());

        string handoff;
        try { handoff = ServiceStore.WriteHandoff(config); }
        catch
        {
            RefreshServiceSettingsUi("無法建立服務設定移轉檔，請確認本機權限。");
            return;
        }

        RefreshServiceSettingsUi("正在請求系統管理員授權並安裝 MyLink 系統服務…");
        EnableServiceButton.IsEnabled = false;
        // Release local AssistHub socket first so the service won't immediately kick it.
        StopAssistService();

        bool ok = await Task.Run(() => ServiceManager.RunElevatedAction($"--service-admin install \"{handoff}\""));
        if (!ok)
        {
            try { if (System.IO.File.Exists(handoff)) System.IO.File.Delete(handoff); } catch { }
            if (idEnabled && !ServiceBridgeConnected) StartAssistService();
            RefreshServiceSettingsUi("未完成服務安裝（可能取消了 UAC 授權或權限不足）。原有一般模式未受影響。");
            return;
        }

        StartServiceBridge();
        RefreshServiceSettingsUi("已啟用 MyLink 系統服務！重開機停在 Windows 登入畫面時，將自動以原 ID 待命。");
    }

    private void UpdateServiceClick(object sender, RoutedEventArgs e)
    {
        if (ServiceManager.ServiceBinaryNeedsUpdate())
        {
            EnableServiceClick(sender, e);
            return;
        }
        if (!ServiceBridgeConnected)
        {
            RefreshServiceSettingsUi("尚未連上本機 MyLink 系統服務，請稍候再試。");
            return;
        }
        SyncServiceConfig();
        RefreshServiceSettingsUi("已將最新信任名單、密碼與分享權限同步至系統服務。");
    }

    private async void DisableServiceClick(object sender, RoutedEventArgs e)
    {
        if (!ConfirmAction("確定要停用並移除 MyLink 系統服務？\n移除後重開機將不再提供登入前連線，但會保留您原有的 ID、密碼、別名、最愛與個人服務配對。"))
            return;

        RefreshServiceSettingsUi("正在請求系統管理員授權以停用並移除服務…");
        if (ServiceBridgeConnected && serviceBridge != null)
        {
            try { await serviceBridge.StopActiveCallAsync(); } catch { }
        }
        bool ok = await Task.Run(() => ServiceManager.RunElevatedAction("--service-admin uninstall"));
        if (!ok)
        {
            RefreshServiceSettingsUi("未完成服務移除（可能取消了 UAC 授權）。");
            return;
        }
        if (idEnabled && !ServiceBridgeConnected && assistLoop == null)
            StartAssistService();
        RefreshServiceSettingsUi("已停用並完整移除 MyLink 系統服務，已切回一般使用者模式。");
    }

    private void ServiceCloudflareTrustClick(object sender, RoutedEventArgs e)
    {
        if (ServiceBridgeConnected) SyncServiceConfig();
        RefreshServiceSettingsUi();
    }
}
