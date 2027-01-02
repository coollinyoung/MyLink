using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MyLink;

internal static partial class Program
{
    // Verifies Option 2 (v0.2.64):
    // 1. One viewer (A) simultaneously connects to two distinct hosts (B & C) in the SAME tabbed DesktopWindow.
    // 2. Both tabs stream live frames independently, tab switching updates ActivePane & Title, and duplicate dial focuses the existing tab.
    // 3. Detaching Tab C pops it out into an independent 2nd DesktopWindow without dropping either session.
    // 4. Reattaching Tab C merges it right back into DesktopWindow #1 and auto-closes DesktopWindow #2 without dropping either session.
    // 5. Closing Tab B disconnects only B while Tab C keeps streaming uninterrupted; closing Tab C closes DesktopWindow #1 cleanly.
    private static async Task MultiTab()
    {
        var dir = Directory.CreateDirectory(Path.GetFullPath($"artifacts/multitab-{Guid.NewGuid():N}")).FullName;
        var windows = new List<MainWindow>();
        var surfaceB = new FakeSurface();
        var surfaceC = new FakeSurface();
        var ipB = IPAddress.Parse("127.0.1.10");
        var ipC = IPAddress.Parse("127.0.1.11");
        int ReservePort(IPAddress ip)
        {
            using var l = new TcpListener(ip, 0);
            l.Start();
            return ((IPEndPoint)l.LocalEndpoint).Port;
        }
        int portB = ReservePort(ipB);
        int portC = ReservePort(ipC);
        string addrB = $"{ipB}:{portB}";
        string addrC = $"{ipC}:{portC}";
        string pwB = "PwB!" + Guid.NewGuid().ToString("N")[..12];
        string pwC = "PwC!" + Guid.NewGuid().ToString("N")[..12];

        async Task<MainWindow> Open(string name, IPAddress localIp, FakeSurface surface)
        {
            var view = new MainWindow(new ProfileStore(Path.Combine(dir, name)),
                _ => throw new Exception("Unexpected cloud"))
            {
                ShowActivated = false, ShowInTaskbar = false, Left = -20000, Top = -20000, Opacity = 0,
                LaunchSettings = new StartupSettings(dir, typeof(Program).Assembly.Location, dir),
                WindowStartupLocation = WindowStartupLocation.Manual, CreateSurface = () => surface,
                PasteBoard = new TestClipboard(), CreateAudio = () => surface.Audio = new TestOutput(),
                AssistUri = new Uri("ws://127.0.0.1:1/"),
                LocalNetworks = () => [new LanAddress(localIp, 24, 1000)]
            };
            view.OpeningDesktop += w =>
            {
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.ShowActivated = w.ShowInTaskbar = false;
                w.Left = w.Top = -20000;
                w.Opacity = 0;
            };
            windows.Add(view);
            view.Show();
            await view.Start();
            return view;
        }

        static void Press(ButtonBase button)
        {
            Window.GetWindow(button)?.UpdateLayout();
            Expect(button.IsVisible && button.IsEnabled, $"Not available: {button.Name} {button.IsVisible} {button.IsEnabled}");
            if (button is CheckBox check) check.IsChecked = check.IsChecked != true;
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }

        async Task SetupIpHost(MainWindow host, int port, string pw)
        {
            Press(host.FeatureButton);
            Press(host.IpFeature);
            Press(host.ReceiveIp);
            host.NewIpPassword.Password = host.RepeatIpPassword.Password = pw;
            host.IpPort.Text = port.ToString();
            Press(host.SaveIp);
            await Until(() => host.IpSetup.Visibility != Visibility.Visible && host.IpAddresses.IsVisible, "Host IP setup failed", 300);
            Press(host.CloseMenu);
        }

        try
        {
            var viewer = await Open("viewer", IPAddress.Loopback, new FakeSurface());
            var hostB = await Open("hostB", ipB, surfaceB);
            var hostC = await Open("hostC", ipC, surfaceC);

            // Enable IP on viewer and enter IP dialer
            Press(viewer.FeatureButton);
            Press(viewer.IpFeature);
            Press(viewer.CloseMenu);
            Press(viewer.IpSwitch);

            await SetupIpHost(hostB, portB, pwB);
            await SetupIpHost(hostC, portC, pwC);

            // 1. Connect A -> B
            viewer.AssistInput.Text = addrB;
            viewer.AccessPassword.Password = pwB;
            Press(viewer.DialAssist);
            await Until(() => viewer.RemoteWindow?.HasFrame == true && hostB.HostControlsAvailable && viewer.AssistDial.IsVisible,
                "Tab B did not open or unlock dialer", 400);
            Expect(viewer.RemoteWindows.Count == 1, $"Expected 1 window, got {viewer.RemoteWindows.Count}");
            var win1 = viewer.RemoteWindows[0];
            Expect(win1.Panes.Count == 1, $"Expected 1 pane, got {win1.Panes.Count}");
            var paneB = win1.Panes[0];
            Expect(paneB.PeerName == addrB && paneB.HasFrame, "Pane B missing frame or peer name");
            Console.WriteLine("PASS Tab 1 (A -> B) connected and unlocked dialer for concurrent tabs");

            // 2. While B is live, connect A -> C in the SAME tabbed window
            viewer.AssistInput.Text = addrC;
            viewer.AccessPassword.Password = pwC;
            Press(viewer.DialAssist);
            await Until(() => win1.Panes.Count == 2 && win1.Panes[1].HasFrame && hostC.HostControlsAvailable && viewer.AssistDial.IsVisible,
                "Tab C did not open inside primary tabbed DesktopWindow", 400);
            Expect(viewer.RemoteWindows.Count == 1, "Second connection opened a separate window instead of a tab");
            var paneC = win1.Panes[1];
            Expect(ReferenceEquals(win1.ActivePane, paneC), "New tab C was not selected");
            Expect(win1.Title.Contains("共 2 台"), $"Window title missing tab count: {win1.Title}");
            Expect(hostB.HostControlsAvailable && hostC.HostControlsAvailable, "Both hosts must stay live simultaneously");
            Expect(paneB.HasFrame && paneC.HasFrame, "Both panes must retain live frames");

            // Switch tabs B <-> C and verify visual tree hosts active pane
            win1.SelectPane(paneB);
            Expect(ReferenceEquals(win1.ActivePane, paneB), "SelectPane(paneB) failed");
            Expect(FindVisual<Image>(win1, i => i.Source != null) != null, "Active pane B image missing from visual tree");
            win1.SelectPane(paneC);
            Expect(ReferenceEquals(win1.ActivePane, paneC), "SelectPane(paneC) failed");

            // Duplicate dial to B must focus existing Tab B rather than adding a 3rd tab
            viewer.AssistInput.Text = addrB;
            viewer.AccessPassword.Password = pwB;
            Press(viewer.DialAssist);
            await Until(() => ReferenceEquals(win1.ActivePane, paneB), "Duplicate dial did not focus existing Tab B", 120);
            Expect(win1.Panes.Count == 2 && viewer.RemoteWindows.Count == 1, "Duplicate dial created extra tab");
            Console.WriteLine("PASS Tab 2 (A -> C) opened in same tabbed DesktopWindow, tab switching and duplicate focus work");

            // 3. Detach Tab C into an independent 2nd DesktopWindow (multi-monitor mode)
            long framesBBefore = paneB.FramesPresented;
            long framesCBefore = paneC.FramesPresented;
            paneC.RequestDetach();
            await Until(() => viewer.RemoteWindows.Count == 2, "Detach did not spawn 2nd DesktopWindow", 150);
            var win2 = viewer.RemoteWindows.Single(w => !ReferenceEquals(w, win1));
            Expect(win1.Panes.Count == 1 && ReferenceEquals(win1.ActivePane, paneB), "Primary window did not keep pane B");
            Expect(win2.Panes.Count == 1 && ReferenceEquals(win2.ActivePane, paneC), "Detached window did not receive pane C");
            Expect(ReferenceEquals(paneC.HostWindow, win2) && ReferenceEquals(paneB.HostWindow, win1), "HostWindow pointers mismatched after detach");
            // Verify BOTH windows continue streaming live frames independently
            await Until(() => paneB.FramesPresented > framesBBefore && paneC.FramesPresented > framesCBefore &&
                hostB.HostControlsAvailable && hostC.HostControlsAvailable,
                "Frames stopped streaming after detach", 250);
            Console.WriteLine("PASS Detach Tab C into independent 2nd DesktopWindow without dropping either live stream");

            // 4. Reattach Tab C back into DesktopWindow #1
            framesBBefore = paneB.FramesPresented;
            framesCBefore = paneC.FramesPresented;
            paneC.RequestReattach();
            await Until(() => viewer.RemoteWindows.Count == 1 && win1.Panes.Count == 2,
                "Reattach did not merge pane C back into primary window", 150);
            Expect(ReferenceEquals(win1.ActivePane, paneC) && ReferenceEquals(paneC.HostWindow, win1),
                "Merged pane C was not active in primary window");
            await Until(() => paneB.FramesPresented > framesBBefore && paneC.FramesPresented > framesCBefore &&
                hostB.HostControlsAvailable && hostC.HostControlsAvailable,
                "Frames stopped streaming after reattach", 250);
            Console.WriteLine("PASS Reattach Tab C merged back into primary tabbed DesktopWindow seamlessly");

            // 5. Close ONLY Tab B -> B disconnects, C stays alive and streaming!
            framesCBefore = paneC.FramesPresented;
            paneB.RequestClose();
            await Until(() => !hostB.HostControlsAvailable && win1.Panes.Count == 1,
                "Closing Tab B did not cleanly disconnect host B", 250);
            Expect(ReferenceEquals(win1.ActivePane, paneC) && hostC.HostControlsAvailable,
                "Closing Tab B disrupted Tab C");
            await Until(() => paneC.FramesPresented > framesCBefore, "Tab C stopped streaming after Tab B closed", 250);
            Console.WriteLine("PASS Independent tab close ended only B while keeping C alive and streaming");

            // 6. Close remaining Tab C -> window auto-closes cleanly
            paneC.RequestClose();
            await Until(() => viewer.RemoteWindow == null && viewer.RemoteWindows.Count == 0 && !hostC.HostControlsAvailable,
                "Closing last tab did not close DesktopWindow and host C", 250);
            Console.WriteLine("PASS Multi-tab, detach, reattach, and independent teardown verified end-to-end");
        }
        finally
        {
            foreach (var w in windows) w.Close();
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
