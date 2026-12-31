using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace MyLink;

// Runs as LocalSystem inside the active physical console session during the
// PreLoginConsole stage. Dedicated native worker threads attach to the active
// input desktop (WinSta0\Winlogon or Default) without creating any HWND.
// Never logs keyboard input, text, or screen pixels.
internal static class ConsoleAgent
{
    private const uint DesktopMaximumAllowed = 0x02000000;
    private const uint DesktopFallbackRights = 0x00020000 | 0x0001 | 0x0002 | 0x0004 | 0x0040 | 0x0080 | 0x0100;

    internal static int Run(string pipeName)
    {
        using var cts = new CancellationTokenSource();
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var writeLock = new SemaphoreSlim(1);
        var frameRequests = new BlockingCollection<bool>(4);
        var inputQueue = new BlockingCollection<byte[]>(128);

        try
        {
            pipe.Connect(8000);
        }
        catch { return 1; }

        uint sessionId = 0;
        ProcessIdToSessionId((uint)Environment.ProcessId, out sessionId);
        string lastDesktop = "";
        int lastWidth = 0, lastHeight = 0;

        void NotifyDesktop(string desktop, int width, int height)
        {
            if (desktop == lastDesktop && width == lastWidth && height == lastHeight) return;
            lastDesktop = desktop;
            lastWidth = width;
            lastHeight = height;
            try
            {
                ServiceIpc.WriteJsonAsync(pipe, IpcKind.AgentDesktopState,
                    new AgentDesktopInfo(desktop, sessionId, width, height), writeLock, cts.Token)
                    .GetAwaiter().GetResult();
            }
            catch { cts.Cancel(); }
        }

        // Periodic desktop monitor so the service detects Winlogon -> Default even when idle.
        var monitorThread = new Thread(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    if (TryAttachInputDesktop(out var name))
                    {
                        var rect = PrimaryBounds();
                        NotifyDesktop(name, rect.Width, rect.Height);
                    }
                }
                catch { }
                cts.Token.WaitHandle.WaitOne(250);
            }
        }) { IsBackground = true, Name = "MyLink.ConsoleMonitor" };

        // Capture worker: pure thread (no HWND), switches thread desktop on demand.
        var captureThread = new Thread(() =>
        {
            DesktopDuplication? dxgi = null;
            Rectangle dxgiBounds = Rectangle.Empty;
            string dxgiDesktop = "";
            long dxgiRetryAt = 0;
            byte[]? previous = null;

            try
            {
                foreach (bool direct in frameRequests.GetConsumingEnumerable(cts.Token))
                {
                    if (cts.IsCancellationRequested) break;
                    if (!TryAttachInputDesktop(out var desktop))
                    {
                        SendFrame(pipe, writeLock, [], cts.Token);
                        continue;
                    }
                    var output = DesktopOutput.Read();
                    var area = output is { Disconnected: false } ? output.Area : PrimaryBounds();
                    if (area.Width <= 0 || area.Height <= 0)
                    {
                        SendFrame(pipe, writeLock, [], cts.Token);
                        continue;
                    }
                    NotifyDesktop(desktop, area.Width, area.Height);

                    if (desktop != dxgiDesktop || area != dxgiBounds)
                    {
                        dxgi?.Dispose();
                        dxgi = null;
                        dxgiDesktop = desktop;
                        dxgiBounds = area;
                        previous = null;
                        dxgiRetryAt = 0;
                    }

                    byte[] frame = [];
                    if (Environment.TickCount64 >= dxgiRetryAt)
                    {
                        try
                        {
                            dxgi ??= DesktopDuplication.Open(area, output?.Monitor ?? 0);
                            frame = dxgi.Read(area, direct);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            dxgi?.Dispose();
                            dxgi = null;
                            dxgiRetryAt = Environment.TickCount64 + 4000;
                        }
                    }

                    if (frame.Length == 0 && (dxgi == null || previous == null))
                    {
                        // A static Winlogon / Lock Screen can return DXGI_ERROR_WAIT_TIMEOUT on the
                        // very first frame. Always fall back to GDI so Frame #1 renders immediately.
                        frame = CaptureGdi(area, direct);
                    }

                    byte[] payload;
                    if (frame.Length == 0)
                    {
                        payload = previous != null ? [0] : [];
                    }
                    else if (previous != null && frame.AsSpan().SequenceEqual(previous))
                    {
                        payload = [0];
                    }
                    else
                    {
                        previous = frame;
                        payload = frame;
                    }
                    SendFrame(pipe, writeLock, payload, cts.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch { cts.Cancel(); }
            finally { dxgi?.Dispose(); }
        }) { IsBackground = true, Name = "MyLink.ConsoleCapture" };

        // Input worker: pure thread (no HWND), switches to active input desktop before SendInput.
        var inputThread = new Thread(() =>
        {
            var injector = new ConsoleInputInjector();
            string attachedDesktop = "";
            try
            {
                foreach (var raw in inputQueue.GetConsumingEnumerable(cts.Token))
                {
                    if (cts.IsCancellationRequested) break;
                    bool accepted = false;
                    try
                    {
                        if (TryAttachInputDesktop(out var desktop))
                        {
                            if (desktop != attachedDesktop)
                            {
                                injector.ReleaseAll();
                                attachedDesktop = desktop;
                            }
                            var input = DesktopInput.Decode(raw);
                            var output = DesktopOutput.Read();
                            var bounds = output is { Disconnected: false } ? output : FallbackOutput();
                            if (bounds != null) accepted = injector.Apply(input, bounds);
                        }
                    }
                    catch { accepted = false; }
                    try
                    {
                        ServiceIpc.WriteAsync(pipe, IpcKind.AgentInputResult, new byte[] { accepted ? (byte)1 : (byte)0 },
                            writeLock, cts.Token).GetAwaiter().GetResult();
                    }
                    catch { cts.Cancel(); break; }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                try { TryAttachInputDesktop(out _); injector.ReleaseAll(); } catch { }
            }
        }) { IsBackground = true, Name = "MyLink.ConsoleInput" };

        monitorThread.Start();
        captureThread.Start();
        inputThread.Start();

        try
        {
            while (!cts.IsCancellationRequested)
            {
                var msg = ServiceIpc.ReadAsync(pipe, cts.Token).GetAwaiter().GetResult();
                if (msg == null || msg.Value.Kind == IpcKind.AgentStop) break;
                var (kind, payload) = msg.Value;
                if (kind == IpcKind.AgentRequestFrame)
                {
                    bool direct = payload.Length > 0 && payload[0] == 1;
                    frameRequests.TryAdd(direct);
                }
                else if (kind == IpcKind.AgentInput && payload.Length > 0)
                {
                    inputQueue.TryAdd(payload);
                }
            }
        }
        catch { }
        finally
        {
            cts.Cancel();
            frameRequests.CompleteAdding();
            inputQueue.CompleteAdding();
            captureThread.Join(1500);
            inputThread.Join(1500);
            monitorThread.Join(1000);
        }
        return 0;
    }

    private static void SendFrame(Stream pipe, SemaphoreSlim writeLock, byte[] payload, CancellationToken ct)
    {
        try { ServiceIpc.WriteAsync(pipe, IpcKind.AgentFrame, payload, writeLock, ct).GetAwaiter().GetResult(); }
        catch { }
    }

    private static Rectangle PrimaryBounds()
    {
        int w = GetSystemMetrics(0); // SM_CXSCREEN
        int h = GetSystemMetrics(1); // SM_CYSCREEN
        return new Rectangle(0, 0, Math.Max(0, w), Math.Max(0, h));
    }

    private static DesktopOutput? FallbackOutput()
    {
        var area = PrimaryBounds();
        if (area.Width <= 0 || area.Height <= 0) return null;
        var desktop = new Rectangle(GetSystemMetrics(76), GetSystemMetrics(77),
            Math.Max(area.Width, GetSystemMetrics(78)), Math.Max(area.Height, GetSystemMetrics(79)));
        return new DesktopOutput(0, area, desktop, "Console");
    }

    internal static bool TryAttachInputDesktop(out string desktopName)
    {
        desktopName = "";
        nint desk = OpenInputDesktop(0, false, DesktopMaximumAllowed);
        if (desk == 0) desk = OpenInputDesktop(0, false, DesktopFallbackRights);
        if (desk == 0) return false;
        try
        {
            var sb = new StringBuilder(128);
            if (GetUserObjectInformationW(desk, 2 /* UOI_NAME */, sb, sb.Capacity * 2, out _))
                desktopName = sb.ToString();
            if (SetThreadDesktop(desk)) return true;
            // If already attached to this exact desktop, a transient ERROR_BUSY should not drop the frame.
            nint currentDesk = GetThreadDesktop(GetCurrentThreadId());
            if (currentDesk != 0 && !string.IsNullOrEmpty(desktopName))
            {
                var cur = new StringBuilder(128);
                if (GetUserObjectInformationW(currentDesk, 2, cur, cur.Capacity * 2, out _) &&
                    string.Equals(cur.ToString(), desktopName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        finally { CloseDesktop(desk); }
    }

    private static byte[] CaptureGdi(Rectangle area, bool direct)
    {
        nint screenDc = GetDC(0);
        if (screenDc == 0) return [];
        try
        {
            nint memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0) return [];
            try
            {
                nint hBmp = CreateCompatibleBitmap(screenDc, area.Width, area.Height);
                if (hBmp == 0) return [];
                try
                {
                    nint old = SelectObject(memDc, hBmp);
                    try
                    {
                        const uint SRCCOPY = 0x00CC0020;
                        const uint CAPTUREBLT = 0x40000000;
                        if (!BitBlt(memDc, 0, 0, area.Width, area.Height, screenDc, area.Left, area.Top, SRCCOPY | CAPTUREBLT) &&
                            !BitBlt(memDc, 0, 0, area.Width, area.Height, screenDc, area.Left, area.Top, SRCCOPY))
                            return [];
                    }
                    finally { SelectObject(memDc, old); }

                    using var raw = Image.FromHbitmap(hBmp);
                    using var bitmap = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb);
                    using (var g = Graphics.FromImage(bitmap))
                    {
                        g.DrawImageUnscaled(raw, 0, 0);
                    }
                    return WindowsSurface.Encode(bitmap, direct, cursorVisible: true);
                }
                finally { DeleteObject(hBmp); }
            }
            finally { DeleteDC(memDc); }
        }
        catch { return []; }
        finally { ReleaseDC(0, screenDc); }
    }

    private sealed class ConsoleInputInjector
    {
        private readonly HashSet<short> keys = [], buttons = [];

        internal bool Apply(DesktopInput input, DesktopOutput screen)
        {
            var (action, x, y, value, _) = input;
            if (action == DesktopAction.Release) return ReleaseAll();
            if (action == DesktopAction.Text)
            {
                if (string.IsNullOrEmpty(input.Text)) return true;
                var batch = new WindowsSurface.Input[input.Text.Length * 2];
                for (int i = 0; i < batch.Length; i++)
                    batch[i] = new WindowsSurface.Input
                    {
                        Type = 1,
                        Keyboard = new WindowsSurface.KeyboardInput { Scan = input.Text[i / 2], Flags = (i & 1) == 0 ? 4u : 6u }
                    };
                return SendInput((uint)batch.Length, ref batch[0], Marshal.SizeOf<WindowsSurface.Input>()) == batch.Length;
            }
            if (action is DesktopAction.KeyDown or DesktopAction.KeyUp)
            {
                bool up = action == DesktopAction.KeyUp;
                if (up && !keys.Contains(value)) return true;
                // Never attempt Ctrl+Alt+Del via SendInput; SAS is invoked via Service SendSAS(FALSE).
                if (!up && DesktopInput.SecureAttention(keys, value)) return false;
                if (!up && DesktopInput.Modifier(value) && keys.Contains(value)) return true;
                if (!SendKey(value, up)) return false;
                if (up) keys.Remove(value);
                else keys.Add(value);
                return true;
            }
            if (action == DesktopAction.Up && !buttons.Contains(value)) return true;
            var flags = action switch
            {
                DesktopAction.Down => 2u << (2 * value),
                DesktopAction.Up => 4u << (2 * value),
                DesktopAction.Wheel => 0x800u,
                _ => 0u
            };
            var point = screen.Map(x, y);
            var pos = new WindowsSurface.Input { Mouse = new WindowsSurface.MouseInput { X = point.X, Y = point.Y, Flags = 0xC001u } };
            if (action == DesktopAction.Move) return SendOne(pos);
            Span<WindowsSurface.Input> pair = stackalloc WindowsSurface.Input[2];
            pair[0] = pos;
            pair[1] = new WindowsSurface.Input
            {
                Mouse = new WindowsSurface.MouseInput { Flags = flags, Data = action == DesktopAction.Wheel ? value : 0 }
            };
            if (SendInput(2, ref pair[0], Marshal.SizeOf<WindowsSurface.Input>()) != 2) return false;
            if (action == DesktopAction.Down) buttons.Add(value);
            if (action == DesktopAction.Up) buttons.Remove(value);
            return true;
        }

        internal bool ReleaseAll()
        {
            keys.RemoveWhere(k => SendKey(k, true));
            buttons.RemoveWhere(b => SendOne(new WindowsSurface.Input
            {
                Mouse = new WindowsSurface.MouseInput { Flags = 4u << (2 * b) }
            }));
            return keys.Count == 0 && buttons.Count == 0;
        }

        private bool SendKey(short value, bool up)
        {
            ushort scan = value switch
            {
                16 or 160 => 0x2A, 161 => 0x36,
                17 or 162 or 163 => 0x1D,
                18 or 164 or 165 => 0x38,
                91 => 0x5B, 92 => 0x5C,
                _ => 0
            };
            uint release = up ? 2u : 0u;
            if (scan != 0)
                return SendOne(new WindowsSurface.Input
                {
                    Type = 1,
                    Keyboard = new WindowsSurface.KeyboardInput
                    {
                        Scan = scan,
                        Flags = 8u | release | (value is 91 or 92 or 163 or 165 ? 1u : 0u)
                    }
                });
            bool extended = value is >= 33 and <= 40 or >= 44 and <= 46 or 93 or 111 or 144;
            return SendOne(new WindowsSurface.Input
            {
                Type = 1,
                Keyboard = new WindowsSurface.KeyboardInput
                {
                    VirtualKey = (ushort)value,
                    Scan = (ushort)(MapVirtualKeyW((uint)value, 0) & 0xff),
                    Flags = release | (extended ? 1u : 0u)
                }
            });
        }

        private static bool SendOne(WindowsSurface.Input input) =>
            SendInput(1, ref input, Marshal.SizeOf<WindowsSurface.Input>()) == 1;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetThreadDesktop(uint threadId);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, StringBuilder name, int size, out int needed);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleBitmap(nint hdc, int width, int height);
    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint hgdiobj);
    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(nint dst, int x, int y, int cx, int cy, nint src, int x1, int y1, uint rop);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);
    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);
    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, ref WindowsSurface.Input input, int size);
}
