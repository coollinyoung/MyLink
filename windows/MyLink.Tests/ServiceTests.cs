using System.Drawing;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using MyLink;

internal static partial class Program
{
    private sealed class FakeConsoleAgent(uint sessionId, byte[] jpegFrame) : IConsoleAgentBridge
    {
        public uint SessionId => sessionId;
        public string LastDesktop { get; set; } = "Winlogon";
        public readonly List<DesktopInput> Inputs = [];
        public int Captures;
        public bool Disposed;

        public Task<byte[]> CaptureFrameAsync(bool direct, CancellationToken ct)
        {
            Captures++;
            return Task.FromResult(jpegFrame);
        }

        public Task<bool> SendInputAsync(byte[] rawInput, CancellationToken ct)
        {
            Inputs.Add(DesktopInput.Decode(rawInput));
            return Task.FromResult(true);
        }

        public void Dispose() => Disposed = true;
    }

    // Minimal loopback AssistHub relay speaking the exact worker/assist.ts v1 protocol via TcpListener + WebSocket.CreateFromStream.
    private sealed class LoopbackAssistHub : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener listener;
        private readonly Dictionary<string, WebSocket> sockets = new();
        private readonly Dictionary<string, string> secretToNumber = new();
        private readonly Dictionary<string, (string Peer, Guid Id, Guid Ticket, bool Active)> routes = new();
        private readonly object gate = new();
        private readonly CancellationTokenSource cts = new();
        private int nextNumber = 500_000_001;
        public Uri Uri { get; }

        public LoopbackAssistHub()
        {
            listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Uri = new Uri($"ws://127.0.0.1:{port}/v1/live");
            _ = AcceptLoop();
        }

        private async Task AcceptLoop()
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var tcp = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                    _ = UpgradeAndHandle(tcp);
                }
                catch { if (cts.IsCancellationRequested) return; }
            }
        }

        private async Task UpgradeAndHandle(System.Net.Sockets.TcpClient tcp)
        {
            using (tcp)
            {
                try
                {
                    var stream = tcp.GetStream();
                    var headerBytes = new MemoryStream();
                    var b = new byte[1];
                    while (headerBytes.Length < 8192)
                    {
                        int n = await stream.ReadAsync(b, cts.Token).ConfigureAwait(false);
                        if (n == 0) return;
                        headerBytes.WriteByte(b[0]);
                        var arr = headerBytes.ToArray();
                        if (arr.Length >= 4 && arr[^4] == '\r' && arr[^3] == '\n' && arr[^2] == '\r' && arr[^1] == '\n') break;
                    }
                    string reqText = Encoding.ASCII.GetString(headerBytes.ToArray());
                    string auth = "", wsKey = "";
                    foreach (var line in reqText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                            auth = line["Authorization:".Length..].Trim();
                        else if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                            wsKey = line["Sec-WebSocket-Key:".Length..].Trim();
                    }
                    if (string.IsNullOrEmpty(wsKey)) return;
                    string accept = Convert.ToBase64String(SHA1.HashData(
                        Encoding.ASCII.GetBytes(wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                    string response = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response), cts.Token).ConfigureAwait(false);
                    using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
                    await HandleClient(auth, ws).ConfigureAwait(false);
                }
                catch { }
            }
        }

        private static Task SendJson(WebSocket ws, object obj) =>
            ws.State == WebSocketState.Open
                ? ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(obj), WebSocketMessageType.Text, true, CancellationToken.None)
                : Task.CompletedTask;

        private async Task HandleClient(string auth, WebSocket ws)
        {
            string number;
            lock (gate)
            {
                if (!secretToNumber.TryGetValue(auth, out number!))
                    secretToNumber[auth] = number = (nextNumber++).ToString();
                if (sockets.TryGetValue(number, out var old) && old.State == WebSocketState.Open)
                    _ = old.CloseAsync(WebSocketCloseStatus.NormalClosure, "reconnected", CancellationToken.None);
                sockets[number] = ws;
            }
            await SendJson(ws, new { type = "hello", number, access = true }).ConfigureAwait(false);

            var buf = new byte[262144];
            try
            {
                while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await ws.ReceiveAsync(buf, cts.Token).ConfigureAwait(false);
                        if (res.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buf, 0, res.Count);
                    } while (!res.EndOfMessage);

                    var raw = ms.ToArray();
                    if (res.MessageType == WebSocketMessageType.Binary)
                    {
                        WebSocket? peerWs = null;
                        lock (gate)
                        {
                            if (routes.TryGetValue(number, out var r) && r.Active)
                                sockets.TryGetValue(r.Peer, out peerWs);
                        }
                        if (peerWs?.State == WebSocketState.Open)
                            await peerWs.SendAsync(raw, WebSocketMessageType.Binary, true, CancellationToken.None).ConfigureAwait(false);
                        continue;
                    }

                    if (raw.AsSpan().SequenceEqual("ping"u8))
                    {
                        await ws.SendAsync("pong"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
                        continue;
                    }

                    var doc = JsonDocument.Parse(raw).RootElement;
                    string type = doc.GetProperty("type").GetString()!;
                    Guid id = doc.GetProperty("id").GetGuid();

                    if (type is "request" or "access")
                    {
                        string peer = doc.GetProperty("peer").GetString()!;
                        string key = doc.GetProperty("key").GetString()!;
                        WebSocket? target;
                        Guid ticket = Guid.NewGuid();
                        lock (gate)
                        {
                            if (!sockets.TryGetValue(peer, out target) || routes.ContainsKey(peer))
                            {
                                target = null;
                            }
                            else
                            {
                                routes[number] = (peer, id, ticket, false);
                                routes[peer] = (number, id, ticket, false);
                            }
                        }
                        if (target == null) await SendJson(ws, new { type = "unavailable", id }).ConfigureAwait(false);
                        else await SendJson(target, new { type = type == "access" ? "accessOffer" : "offer", id, peer = number, key, ticket }).ConfigureAwait(false);
                    }
                    else if (type is "challenge" or "proof")
                    {
                        WebSocket? target = null;
                        lock (gate) { if (routes.TryGetValue(number, out var r)) sockets.TryGetValue(r.Peer, out target); }
                        if (target != null)
                        {
                            if (type == "challenge")
                                await SendJson(target, new { type, id, exchange = doc.GetProperty("exchange").GetString(), salt = doc.GetProperty("salt").GetString() }).ConfigureAwait(false);
                            else
                                await SendJson(target, new { type, id, exchange = doc.GetProperty("exchange").GetString(), proof = doc.GetProperty("proof").GetString() }).ConfigureAwait(false);
                        }
                    }
                    else if (type is "grant" or "accept")
                    {
                        WebSocket? target = null;
                        string peer = "";
                        lock (gate)
                        {
                            if (routes.TryGetValue(number, out var r))
                            {
                                peer = r.Peer;
                                routes[number] = r with { Active = true };
                                if (routes.TryGetValue(peer, out var pr)) routes[peer] = pr with { Active = true };
                                sockets.TryGetValue(peer, out target);
                            }
                        }
                        string readyType = type == "grant" ? "accessReady" : "ready";
                        bool control = doc.GetProperty("control").GetBoolean();
                        string key = doc.GetProperty("key").GetString()!;
                        string? proof = doc.TryGetProperty("proof", out var p) ? p.GetString() : null;
                        await SendJson(ws, new { type = readyType, id, peer, control }).ConfigureAwait(false);
                        if (target != null)
                            await SendJson(target, new { type = readyType, id, peer = number, key, control, proof }).ConfigureAwait(false);
                    }
                    else if (type == "end")
                    {
                        WebSocket? target = null;
                        lock (gate)
                        {
                            if (routes.TryGetValue(number, out var r))
                            {
                                routes.Remove(number);
                                routes.Remove(r.Peer);
                                sockets.TryGetValue(r.Peer, out target);
                            }
                        }
                        if (target != null) await SendJson(target, new { type = "ended", id }).ConfigureAwait(false);
                    }
                }
            }
            catch { }
            finally
            {
                lock (gate)
                {
                    if (sockets.TryGetValue(number, out var cur) && ReferenceEquals(cur, ws)) sockets.Remove(number);
                    if (routes.TryGetValue(number, out var r))
                    {
                        routes.Remove(number);
                        routes.Remove(r.Peer);
                    }
                }
                ws.Dispose();
            }
        }

        public void Dispose()
        {
            cts.Cancel();
            listener.Stop();
            cts.Dispose();
        }
    }

    private static async Task ServiceTests()
    {
        var dir = Path.GetFullPath($"artifacts/service-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // 1. ServiceStore DPAPI persistence, lockout persistence, and handoff consumption
            const string ownerSid = "S-1-5-21-100-200-300-1001";
            const string hostId = "500000001";
            const string trustedViewerId = "500000002";
            const string untrustedViewerId = "500000003";
            string hostSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            const string password = "TestPassword!2027";
            var verifier = AssistPassword.Create(hostId, password);

            var store = new ServiceStore(Path.Combine(dir, "svc"), DataProtectionScope.CurrentUser, enforceAcl: false);
            var basePolicy = new HostPolicy(true, true, true, true, true, true, true, [trustedViewerId]);
            var initial = new ServiceConfig(ownerSid, "TEST\\Owner", typeof(Program).Assembly.Location,
                hostSecret, hostId, verifier, Paused: false, Blocked: [], Policy: basePolicy);
            store.Save(initial);

            var loaded = store.Read()!;
            Expect(loaded.AssistNumber == hostId && loaded.AssistSecret == hostSecret && loaded.OwnerSid == ownerSid,
                "ServiceStore roundtrip mismatch");
            Expect(ServiceManager.ProgramFilesDir.EndsWith(@"\MyLink", StringComparison.OrdinalIgnoreCase),
                "Service install dir must be Program Files\\MyLink: " + ServiceManager.ProgramFilesDir);
            Expect(ServiceManager.InstalledServiceExe.EndsWith(@"\MyLink\MyLink.exe", StringComparison.OrdinalIgnoreCase),
                "Service exe must be Program Files\\MyLink\\MyLink.exe: " + ServiceManager.InstalledServiceExe);

            // Test handoff write & one-time consume deletion
            string handoffPath = ServiceStore.WriteHandoff(initial, Path.Combine(dir, "handoff"), enforceAcl: false);
            Expect(File.Exists(handoffPath), "Handoff file missing");
            var consumed = ServiceStore.ConsumeHandoff(handoffPath);
            Expect(!File.Exists(handoffPath) && consumed.AssistNumber == hostId, "Handoff was not deleted on consume");

            // Test 5-strike failure lockout persists across reload
            for (int i = 0; i < 4; i++) Expect(!store.RecordFailure().Locked, "Locked too early");
            Expect(store.RecordFailure().Locked, "Not locked after 5 failures");
            Expect(store.Read()!.Locked, "Lockout did not persist");
            Expect(!store.RecordSuccess().Locked, "Success did not clear lockout");

            // 2. ServiceAuthorization fail-closed matrix (T05)
            Expect(ServiceAuthorization.EvaluateIncoming(loaded, trustedViewerId, false, null).Allowed,
                "Trusted ID should be allowed when Cloudflare trust not required");
            Expect(!ServiceAuthorization.EvaluateIncoming(loaded, untrustedViewerId, false, null).Allowed,
                "Untrusted ID must be rejected");
            Expect(!ServiceAuthorization.EvaluateIncoming(loaded with { Policy = basePolicy with { Trusted = [] } },
                trustedViewerId, false, null).Allowed, "Empty trusted list must fail closed");
            Expect(!ServiceAuthorization.EvaluateIncoming(loaded with { Blocked = [trustedViewerId] },
                trustedViewerId, false, null).Allowed, "Blocked ID must override Trusted list");
            Expect(!ServiceAuthorization.EvaluateIncoming(loaded with { Paused = true },
                trustedViewerId, false, null).Allowed, "Paused service must reject");
            Expect(!ServiceAuthorization.EvaluateIncoming(loaded with { Policy = basePolicy with { Screen = false } },
                trustedViewerId, false, null).Allowed, "Screen=false must reject");

            var cfConfig = new CloudflareTrustConfig("https://mylink-test.example.workers.dev", Guid.NewGuid(), "b", "s", true);
            var withCf = loaded with { Cloudflare = cfConfig };
            Expect(!ServiceAuthorization.EvaluateIncoming(withCf, trustedViewerId, false, null).Allowed,
                "Unchecked Cloudflare trust must fail closed");
            Expect(!ServiceAuthorization.EvaluateIncoming(withCf, trustedViewerId, true, new HashSet<string> { "999888777" }).Allowed,
                "Peer missing from Cloudflare enrolled devices must be rejected");
            Expect(ServiceAuthorization.EvaluateIncoming(withCf, trustedViewerId, true, new HashSet<string> { trustedViewerId }).Allowed,
                "Peer present in BOTH local Trusted and Cloudflare enrolled devices must be allowed");

            var prePolicy = ServiceAuthorization.PreLoginPolicy(basePolicy);
            Expect(prePolicy.Screen && prePolicy.Input && !prePolicy.Audio && !prePolicy.Text && !prePolicy.Import && !prePolicy.Export,
                "PreLoginPolicy leaked non-login capabilities");
            Expect(ServiceAuthorization.IsAuthorizedOwnerSession(loaded, ownerSid) &&
                !ServiceAuthorization.IsAuthorizedOwnerSession(loaded, "S-1-5-21-999-999-999-1002"),
                "Owner SID check failed");

            // Standby service config (installed at setup before unattended password is set) must save/load cleanly and fail closed.
            var standby = initial with { Credential = null };
            store.Save(standby);
            Expect(!ServiceAuthorization.EvaluateIncoming(store.Read()!, trustedViewerId, false, null).Allowed,
                "Standby service without credential must reject access");
            store.Save(initial);

            // Offline management card with remembered unattended password must be connectable; without it must remain disabled.
            var offlineDev = new Device(Guid.NewGuid(), "coollin-evox2", "desktop", 0, Online: false, Owner: false, AssistId: hostId);
            var cardNoPwd = new MainWindow.DeviceCard(offlineDev, local: false, owner: true, synced: true, pending: null, nickname: null, hasSavedPassword: false);
            var cardWithPwd = new MainWindow.DeviceCard(offlineDev, local: false, owner: true, synced: true, pending: null, nickname: null, hasSavedPassword: true);
            Expect(!cardNoPwd.CanConnect && cardNoPwd.Marker == "", "Offline card without saved password must not be connectable");
            Expect(cardWithPwd.CanConnect && cardWithPwd.Marker == "已記密碼", "Offline card with saved password must be connectable");
            cardWithPwd.Update(offlineDev, true, null, null, savedPassword: false);
            Expect(!cardWithPwd.CanConnect && cardWithPwd.Marker == "", "Forgetting password must disable offline management card");

            Console.WriteLine("PASS ServiceStore DPAPI, lockout persistence, handoff deletion, and fail-closed authorization matrix");

            // 3. End-to-End Loopback Test: PreLogin -> SAS -> Windows Login -> Seamless NormalDesktop Handoff -> Lock Teardown
            using var hub = new LoopbackAssistHub();
            byte[] preLoginJpeg;
            using (var bmp = new Bitmap(640, 360))
            {
                using (var g = Graphics.FromImage(bmp)) g.Clear(Color.DarkSlateBlue);
                preLoginJpeg = WindowsSurface.Encode(bmp, direct: false);
            }

            // Pre-register the host secret so we know the exact 9-digit ID assigned by loopback hub.
            string realHostId;
            using (var reg = new AssistConnection())
            {
                var mem = AssistIdentity.FromService(hostSecret, "500000001");
                // Register directly with a temporary identity to get hub-assigned number.
                var tmpId = new AssistIdentity(Path.Combine(dir, "host-reg.dat"));
                hostSecret = tmpId.Load();
                await reg.Register(hub.Uri, tmpId, CancellationToken.None);
                realHostId = tmpId.Number!;
            }

            // Prepare Viewer A identity first so we can put A's real ID into B's Trusted list!
            var viewerId = new AssistIdentity(Path.Combine(dir, "viewer.dat"));
            using (var vreg = new AssistConnection())
                await vreg.Register(hub.Uri, viewerId, CancellationToken.None);
            string realViewerId = viewerId.Number!;

            var realVerifier = AssistPassword.Create(realHostId, password);
            var realPolicy = new HostPolicy(true, true, true, true, true, true, true, [realViewerId]);
            var svcConfig = new ServiceConfig(ownerSid, "TEST\\Owner", typeof(Program).Assembly.Location,
                hostSecret, realHostId, realVerifier, Paused: false, Blocked: [], Policy: realPolicy);
            store.Save(svcConfig);

            var consoleState = new ConsoleSessionInfo(1, HasConsole: true, IsLoggedIn: false, IsLocked: true, UserSid: null);
            FakeConsoleAgent? activeAgent = null;
            int sasCalls = 0;
            SasOutcome nextSas = SasOutcome.Sent;
            string testPipe = $"MyLink.TestSvc.{Guid.NewGuid():N}";
            bool userUiLaunched = false;

            using var engine = new ServiceHostEngine(
                store, hub.Uri, testPipe,
                queryConsole: () => consoleState,
                startAgent: (sid, ct) =>
                {
                    activeAgent = new FakeConsoleAgent(sid, preLoginJpeg);
                    return Task.FromResult<IConsoleAgentBridge>(activeAgent);
                },
                launchUserUi: (sid, exe, args) => { userUiLaunched = true; return true; },
                sendSas: () => { sasCalls++; return nextSas; },
                verifyClientSid: false);
            engine.Start();

            // Open Viewer A window
            var viewerSurface = new FakeSurface();
            var viewer = new MainWindow(new ProfileStore(Path.Combine(dir, "viewer.profile")),
                _ => throw new InvalidOperationException())
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000, Opacity = 0,
                CreateSurface = () => viewerSurface,
                LaunchSettings = new StartupSettings(dir, typeof(Program).Assembly.Location, dir),
                QuickIdentity = viewerId,
                PasteBoard = new TestClipboard(),
                AssistUri = hub.Uri,
                LocalNetworks = () => []
            };
            viewer.OpeningDesktop += w =>
            {
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.ShowActivated = w.ShowInTaskbar = false;
                w.Left = w.Top = -20000;
                w.Opacity = 0;
            };

            MainWindow? hostUi = null;
            try
            {
                viewer.Show();
                await viewer.Start(quickStart: true);
                await Until(() => viewer.DialAssist.IsEnabled, "Viewer A did not connect to loopback AssistHub", 200);
                // Give service a moment to register on loopback AssistHub
                await Task.Delay(300);

                // T02/T03: Viewer A connects with B's ID + Unattended Password while B is at Pre-Login Lock Screen!
                viewer.AssistInput.Text = realHostId;
                viewer.UseAccess.IsChecked = true;
                viewer.UseAccess.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                viewer.AccessPassword.Password = password;
                await Click(viewer, viewer.DialAssist);

                try
                {
                    await Until(() => viewer.RemoteWindow?.HasFrame == true, "PreLogin frame timeout", 160);
                }
                catch
                {
                    throw new TimeoutException($"Viewer A did not receive PreLogin frame. Info='{viewer.AssistInfo.Text}', RemoteWindow={(viewer.RemoteWindow != null)}, HasFrame={viewer.RemoteWindow?.HasFrame}, Stage={viewer.RemoteWindow?.CurrentServiceStage}, AgentCaptures={activeAgent?.Captures}");
                }
                var desktopWin = viewer.RemoteWindow!;
                Expect(desktopWin.CurrentServiceStage == ServiceStage.PreLoginConsole, "Viewer not in PreLoginConsole stage");
                Expect(desktopWin.SendSasButton.Visibility == Visibility.Visible, "Send Ctrl+Alt+Del button not visible in PreLogin");
                Expect(!desktopWin.Speaker.IsEnabled && !desktopWin.Listening, "Audio must be disabled during PreLogin");
                Expect(activeAgent != null && activeAgent.Captures > 0, "ConsoleAgent did not capture pre-login frame");

                // T04: Click "Send Ctrl+Alt+Del" button on Viewer A toolbar
                desktopWin.SendSasButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                await Until(() => sasCalls == 1, "Service did not receive SendSAS request", 120);
                nextSas = SasOutcome.PolicyBlocked;
                desktopWin.SendSasButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                await Until(() => sasCalls == 2, "Second SendSAS did not arrive", 120);

                // Send Enter key input to ConsoleAgent during PreLogin
                var enterDown = new DesktopInput(DesktopAction.KeyDown, Value: 13);
                desktopWin.UpdateLayout();
                var screenImg = FindVisual<System.Windows.Controls.Image>(desktopWin, i => i.Source != null)!;
                screenImg.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
                screenImg.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(screenImg)!, 0, System.Windows.Input.Key.Enter) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                await Until(() => activeAgent!.Inputs.Any(i => i.Action == DesktopAction.KeyDown && i.Value == 13),
                    "Enter key not forwarded to ConsoleAgent", 120);

                Console.WriteLine("PASS T02/T04 simulated: Pre-Login frame stream, restricted capabilities, SendSAS, and keyboard input");

                // T03 (Server 2025 fresh-boot scenario): Windows authenticates & unlocks BEFORE Host B UI is running!
                // ConsoleAgent MUST stay alive & streaming while launchUserUi starts Host B UI, then hand off atomically.
                long framesAtUnlock = desktopWin.FramesPresented;
                activeAgent!.LastDesktop = "Default";
                consoleState = new ConsoleSessionInfo(1, HasConsole: true, IsLoggedIn: true, IsLocked: false, UserSid: ownerSid);
                engine.OnSessionChange(5 /* WTS_SESSION_LOGON */, 1);
                engine.OnSessionChange(8 /* WTS_SESSION_UNLOCK */, 1);

                // Verify service tried to launch user UI while keeping ConsoleAgent streaming live frames without disconnecting!
                await Until(() => userUiLaunched, "Service did not invoke launchUserUi after logon", 160);
                await Until(() => desktopWin.FramesPresented > framesAtUnlock, "ConsoleAgent stopped streaming while waiting for Host UI", 160);
                Expect(!activeAgent.Disposed, "ConsoleAgent was disposed prematurely before Host UI attached!");
                Expect(ReferenceEquals(viewer.RemoteWindow, desktopWin), "Viewer disconnected while waiting for Host UI!");

                // Now start Host B UI (simulating delayed Server 2025 logon startup) on the same pipe -> atomic handoff!
                var hostSurface = new FakeSurface();
                hostUi = new MainWindow(new ProfileStore(Path.Combine(dir, "host.profile")),
                    _ => throw new InvalidOperationException())
                {
                    ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000, Top = -20000, Opacity = 0,
                    CreateSurface = () => hostSurface,
                    LaunchSettings = new StartupSettings(dir, typeof(Program).Assembly.Location, dir),
                    QuickIdentity = new AssistIdentity(Path.Combine(dir, "host-ui.dat")),
                    PasteBoard = new TestClipboard(),
                    AssistUri = hub.Uri,
                    ServicePipeOverride = testPipe,
                    LocalNetworks = () => []
                };
                long framesBeforeHandoff = desktopWin.FramesPresented;
                hostUi.Show();
                await hostUi.Start(quickStart: true);
                await Until(() => hostUi.ServiceBridgeConnected, "Host UI did not connect to Service IPC pipe", 200);

                try
                {
                    await Until(() => desktopWin.CurrentServiceStage == ServiceStage.NormalDesktop, "handoff timeout", 160);
                }
                catch
                {
                    throw new TimeoutException($"Handoff failed: ViewerStage={desktopWin.CurrentServiceStage}, ViewerWin={(viewer.RemoteWindow != null)}, HostBridge={hostUi.ServiceBridgeConnected}, HostControls={hostUi.HostControlsAvailable}, AgentDisposed={activeAgent.Disposed}, UserUiLaunched={userUiLaunched}");
                }
                Expect(ReferenceEquals(viewer.RemoteWindow, desktopWin), "Viewer opened a new window instead of reusing the same window!");
                Expect(desktopWin.SendSasButton.Visibility == Visibility.Collapsed, "SendSAS button did not hide after login");
                Expect(activeAgent.Disposed, "Pre-login ConsoleAgent was not disposed after handoff");
                Expect(hostUi.HostControlsAvailable, "Host sharing controls / tray indicator missing after handoff");
                await Until(() => desktopWin.FramesPresented >= framesBeforeHandoff + 3, "Host user-session surface did not deliver sustained normal desktop frames", 200);
                Expect(ReferenceEquals(viewer.RemoteWindow, desktopWin), "Viewer disconnected shortly after NormalDesktop handoff!");

                Console.WriteLine("PASS T03 simulated: Seamless Pre-Login -> NormalDesktop handoff in same window (userUiLaunched=" + userUiLaunched + ")");

                // T05: Simulate Windows Lock event -> immediate teardown of NormalDesktop control!
                consoleState = new ConsoleSessionInfo(1, HasConsole: true, IsLoggedIn: true, IsLocked: true, UserSid: ownerSid);
                engine.OnSessionChange(7 /* WTS_SESSION_LOCK */, 1);
                await Until(() => viewer.RemoteWindow == null && !hostUi.HostControlsAvailable,
                    "Lock event did not immediately terminate NormalDesktop session", 200);

                Console.WriteLine("PASS T05 simulated: Immediate NormalDesktop revocation on Windows Lock");

                // Scenario 4: Connect when B is ALREADY logged in & unlocked (fromPreLogin = false)!
                consoleState = new ConsoleSessionInfo(1, HasConsole: true, IsLoggedIn: true, IsLocked: false, UserSid: ownerSid);
                viewer.AssistInput.Text = realHostId;
                viewer.UseAccess.IsChecked = true;
                viewer.AccessPassword.Password = password;
                await Click(viewer, viewer.DialAssist);
                try
                {
                    await Until(() => viewer.RemoteWindow?.HasFrame == true && hostUi.HostControlsAvailable, "Unlocked service-bridge frame timeout", 200);
                }
                catch
                {
                    throw new TimeoutException($"Unlocked service-bridge failed: Info='{viewer.AssistInfo.Text}', RemoteWin={(viewer.RemoteWindow != null)}, HasFrame={viewer.RemoteWindow?.HasFrame}, Stage={viewer.RemoteWindow?.CurrentServiceStage}, HostControls={hostUi.HostControlsAvailable}");
                }
                viewer.RemoteWindow!.Close();
                await Until(() => viewer.RemoteWindow == null && !hostUi.HostControlsAvailable, "Unlocked session did not close cleanly", 160);
                Console.WriteLine("PASS Unlocked-host direct service-bridge connection (fromPreLogin=false)");
            }
            finally
            {
                hostUi?.Close();
                viewer.Close();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void ThemeTests(string? previewDir)
    {
        var dir = Directory.CreateTempSubdirectory("MyLink-Theme-");
        string themeFile = Path.Combine(dir.FullName, "theme");
        var store = new ProfileStore(Path.Combine(dir.FullName, "profile"));
        var v = new MainWindow(store, _ => throw new Exception("Unexpected service"))
        {
            Width = 1040, Height = 720,
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -21000, Top = -21000, Opacity = 0,
            ThemePathOverride = themeFile,
            LocalNetworks = () => []
        };
        try
        {
            var identity = v.QuickIdentity;
            identity.Features.Save(new(true, true, null));
            v.Show();
            v.StartHome(null);
            v.WelcomePage.Visibility = Visibility.Collapsed;
            v.AddressPage.Visibility = Visibility.Collapsed;
            v.DevicesPage.Visibility = Visibility.Visible;
            v.PersonalPages.Visibility = Visibility.Visible;
            v.Summary.Text = "3 台在線  /  共 4 台";
            v.Status.Text = "即時同步";
            v.Dot.Fill = System.Windows.Media.Brushes.SeaGreen;
            v.Rows.ItemsSource = new MainWindow.DeviceCard[]
            {
                new(new Device(Guid.NewGuid(), "coollin-mini", "desktop", 50000, true, true, AssistId: "566310743", DesktopEnrolled: true), true, true, true, null, null),
                new(new Device(Guid.NewGuid(), "coollin-7950", "desktop", 50000, true, false, AssistId: "376517972", DesktopEnrolled: true), false, true, true, null, null),
                new(new Device(Guid.NewGuid(), "coollin-9950", "laptop", 50000, true, false, AssistId: "961904675", DesktopEnrolled: true), false, true, true, null, null),
                new(new Device(Guid.NewGuid(), "coollin-evox2", "desktop", 0, false, false, AssistId: "978967948", DesktopEnrolled: true), false, true, true, null, null, hasSavedPassword: true),
            };
            void PrepSample()
            {
                v.AllCards.Content = "全部  4";
                v.MyAssistId.Text = "566 310 743";
                v.AssistState.Text = "●  ID 已連線";
                v.AssistState.Foreground = (System.Windows.Media.Brush)v.Resources["SideOnline"];
                v.AccessState.Text = "無人值守　已開啟";
                v.DisableAccess.Visibility = Visibility.Visible;
            }
            PrepSample();
            v.UpdateLayout();

            void SaveShot(string fileName)
            {
                if (string.IsNullOrEmpty(previewDir)) return;
                PrepSample();
                Directory.CreateDirectory(previewDir);
                v.Opacity = 1;
                v.UpdateLayout();
                var visual = (FrameworkElement)v.Content;
                visual.Measure(new System.Windows.Size(1040, 720));
                visual.Arrange(new System.Windows.Rect(0, 0, 1040, 720));
                visual.UpdateLayout();
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(1040, 720, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bmp.Render(visual);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using var fs = File.Create(Path.Combine(previewDir, fileName));
                enc.Save(fs);
                v.Opacity = 0;
            }

            Expect(v.CurrentTheme.Id == "navy", "Default theme should be navy");
            SaveShot("real-wpf-theme-1-navy.png");

            SafetyClick(v.FeatureButton);
            v.UpdateLayout();
            SaveShot("real-wpf-settings-theme-switcher.png");

            SafetyClick(v.ThemeMistButton);
            Expect(v.CurrentTheme.Id == "mist" && AppTheme.LoadSavedId(themeFile) == "mist", "Mist theme did not persist");
            SafetyClick(v.CloseMenu);
            SaveShot("real-wpf-theme-2-mist.png");

            SafetyClick(v.FeatureButton);
            SafetyClick(v.ThemeMidnightButton);
            Expect(v.CurrentTheme.Id == "midnight" && AppTheme.LoadSavedId(themeFile) == "midnight", "Midnight theme did not persist");
            SaveShot("real-wpf-settings-midnight.png");
            SafetyClick(v.CloseMenu);
            SaveShot("real-wpf-theme-3-midnight.png");

            SafetyClick(v.FeatureButton);
            SafetyClick(v.ThemeForestButton);
            Expect(v.CurrentTheme.Id == "forest" && AppTheme.LoadSavedId(themeFile) == "forest", "Forest theme did not persist");
            SafetyClick(v.CloseMenu);
            SaveShot("real-wpf-theme-4-forest.png");

            // Verify persistence reload in a fresh MainWindow instance
            var reloaded = new MainWindow(store, _ => throw new Exception("Unexpected service"))
            {
                ThemePathOverride = themeFile,
                LocalNetworks = () => []
            };
            try
            {
                reloaded.InitializeTheme();
                Expect(reloaded.CurrentTheme.Id == "forest", "Reloaded window did not restore saved theme");
            }
            finally { reloaded.Close(); }
            Console.WriteLine("PASS 4 switchable themes (navy, mist, midnight, forest) and local persistence");
        }
        finally
        {
            v.Close();
            try { dir.Delete(true); } catch { }
        }
    }
}
