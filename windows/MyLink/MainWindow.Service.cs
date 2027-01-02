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
            if (ServiceBridgeConnected && CanAssist && FindCallFromPacket(packet, quick: true) is { Ready: true } active)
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
            if (assistLoop != null && (!HasAnyCall || hostCall?.ServiceBridge == true))
                StopAssistService(keepServiceCall: true);
            try { QuickIdentity.Load(); } catch { }
        }
        else
        {
            serviceLiveStatus = null;
            if (hostCall is { ServiceBridge: true } bridgeHost)
                EndDesktop(bridgeHost, notify: false, message: "系統服務連線已中斷，遠端桌面已結束。", outcome: LostLink);
            foreach (var v in viewerCalls.Where(c => c.Quick).ToArray())
                EndDesktop(v, notify: false, message: "系統服務連線已中斷，遠端桌面已結束。", outcome: LostLink);
            if (idEnabled && assistLoop == null)
                StartAssistService();
        }
        RefreshAssist();
    }

    private void OnServiceStatusReceived(ServiceLiveStatus status)
    {
        serviceLiveStatus = status;
        Uri? centerUri = !string.IsNullOrWhiteSpace(status.AssistCenter) &&
            Uri.TryCreate(status.AssistCenter, UriKind.Absolute, out var parsed)
            ? parsed : null;
        if (status.Number != null)
        {
            bool needsBind = QuickIdentity.Number == null ||
                (centerUri != null && !string.Equals(QuickIdentity.Center ?? AssistConnection.Center.AbsoluteUri,
                    centerUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase));
            if (needsBind)
            {
                try
                {
                    QuickIdentity.Load();
                    bool rebound = QuickIdentity.Bind(status.Number, centerUri);
                    if (rebound)
                        AssistInfo.Text = UsingPrivateAssist
                            ? "已切換至個人雲專屬亞太 ID 中心並取得新裝置 ID；如需無人值守請重新設定密碼。"
                            : "已切回預設 ID 中心並取得裝置 ID；如需無人值守請重新設定密碼。";
                    if (target != null && service != null && synced)
                        _ = service.ReportDeviceNumber(target, status.Number);
                }
                catch { }
            }
        }
        else
        {
            try
            {
                QuickIdentity.Load();
                if (QuickIdentity.Number != null) SyncServiceConfig();
            }
            catch { }
        }
        RefreshAssist();
    }

    private void OnServiceCallBegan(BridgeCallBegin begin)
    {
        if (hostCall is { ServiceBridge: true } existing && existing.Id == begin.Id)
        {
            _ = serviceBridge?.SendCallReadyAsync();
            return;
        }
        if (HasAnyCall) EndDesktop(notify: false);
        if (!Policy.Screen)
        {
            _ = serviceBridge?.SendCallEndAsync(begin.Id, Denied);
            return;
        }
        var peer = new Device(Guid.NewGuid(), AssistIdentity.Format(begin.Peer), "desktop", 0, true, false);
        Call? started = null;
        try
        {
            started = StartDesktop(begin.Id, peer, viewer: false,
                assistCipher: new DesktopCipher(AssistConnection.Protocol, begin.Id, false),
                viewOnly: begin.ViewOnly || !Policy.Input,
                password: begin.PasswordAccess,
                serviceBridge: true);
            started.Modern = begin.FromPreLogin;
            started.Pipeline = begin.FromPreLogin;
            RefreshSharing();
            ReadyDesktop(started, 30);
            AssistInfo.Text = $"{peer.Name}  ·  服務模式無人值守連線中。";
            _ = serviceBridge?.SendCallReadyAsync();
        }
        catch
        {
            if (started != null) EndDesktop(started, notify: false);
            // If handing off from an active pre-login ConsoleAgent, do NOT terminate the session;
            // let the service keep ConsoleAgent streaming and retry handoff once the desktop settles.
            if (!begin.FromPreLogin)
                _ = serviceBridge?.SendCallEndAsync(begin.Id, "無法建立使用者桌面工作階段");
        }
    }

    private void OnServiceCallPacket(byte[] packet)
    {
        if (hostCall is { ServiceBridge: true, Ready: true } current)
        {
            try { ReceiveRelay(current, packet); }
            catch { EndDesktop(current, message: "無法處理遠端指令，已停止連線。"); }
        }
    }

    private void OnServiceCallEnded(BridgeCallEnd ended)
    {
        if (hostCall is { ServiceBridge: true } current && current.Id == ended.Id)
            EndDesktop(current, notify: false, message: ended.Reason, outcome: NormalEnd);
    }

    internal void SyncServiceConfig(bool clearCredential = false, bool syncCenter = false)
    {
        if (!ServiceBridgeConnected || serviceBridge == null) return;
        try
        {
            string secret = QuickIdentity.Load();
            string? center = null;
            bool clearCenter = false;
            if (syncCenter)
            {
                var desired = ActiveAssistUri();
                if (desired == AssistConnection.Center) clearCenter = true;
                else center = desired.AbsoluteUri;
            }
            else if (UsingPrivateAssist)
            {
                center = service.PrivateAssistUri.AbsoluteUri;
            }
            var update = new ServiceConfigUpdate(
                Paused: QuickIdentity.Paused,
                Policy: Policy,
                Blocked: QuickIdentity.BlockedList,
                Credential: QuickIdentity.Credential,
                ClearCredential: clearCredential,
                Cloudflare: null,
                ClearCloudflare: false,
                AssistSecret: secret,
                AssistNumber: QuickIdentity.Number,
                AssistCenter: center,
                ClearAssistCenter: clearCenter);
            _ = serviceBridge.SyncConfigAsync(update);
        }
        catch { }
    }
}
