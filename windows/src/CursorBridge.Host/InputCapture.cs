using System.Runtime.InteropServices;
using System.Threading.Channels;
using CursorBridge.Core;
using CursorBridge.Protocol;

namespace CursorBridge.Host;

// Hides and restores the system cursor
internal static class CursorHider
{
    private static readonly uint[] CursorIds =
    {
        32512, 32513, 32514, 32515, 32516, 32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651, 32671, 32672,
    };

    private static readonly object Gate = new();
    private static bool _hidden;
    private static bool _want;
    private static string? _marker;

    public static void Init(string dataDir)
    {
        _marker = Path.Combine(dataDir, "cursor-hidden.flag");
        if (File.Exists(_marker)) RestoreNow();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ForceRestore();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => ForceRestore();
    }

    public static void Request(bool hide)
    {
        lock (Gate) _want = hide;
        ThreadPool.QueueUserWorkItem(_ => Apply());
    }

    public static void HideNow()
    {
        lock (Gate)
        {
            _want = true;
            if (_hidden) return;
            HideNowCore();
            _hidden = true;
        }
    }

    public static void ForceRestore()
    {
        lock (Gate)
        {
            _want = false;
            if (_hidden) RestoreNow();
            _hidden = false;
        }
    }

    private static void Apply()
    {
        lock (Gate)
        {
            if (_want == _hidden) return;
            if (_want) HideNowCore();
            else RestoreNow();
            _hidden = _want;
        }
    }

    private static void HideNowCore()
    {
        try
        {
            if (_marker != null) File.WriteAllText(_marker, "cursor hidden by CursorBridge");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        var andPlane = new byte[32 * 32 / 8];
        Array.Fill(andPlane, (byte)0xFF);
        var xorPlane = new byte[32 * 32 / 8];
        var instance = Native.GetModuleHandleW(null);
        foreach (var id in CursorIds)
        {
            var blank = Native.CreateCursor(instance, 0, 0, 32, 32, andPlane, xorPlane);
            if (blank != IntPtr.Zero) Native.SetSystemCursor(blank, id);
        }
    }

    private static void RestoreNow()
    {
        Native.SystemParametersInfoW(Native.SPI_SETCURSORS, 0, IntPtr.Zero, 0);
        try
        {
            if (_marker != null && File.Exists(_marker)) File.Delete(_marker);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

// Captures the mouse and keyboard while the cursor is on the phone
internal sealed class InputCapture : IDisposable
{
    private const uint WmRelease = Native.WM_USER + 1;
    private const uint WmDecideClick = Native.WM_USER + 3;

    private const int ClickDecideMs = 220;

    private const double ClickSlopPx = 14;
    private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_CAPITAL = 0x14, VK_ESCAPE = 0x1B, VK_SCROLL = 0x91;
    private const int VK_LSHIFT = 0xA0, VK_RSHIFT = 0xA1, VK_LCONTROL = 0xA2, VK_RCONTROL = 0xA3, VK_LMENU = 0xA4, VK_RMENU = 0xA5;
    private const int VK_LWIN = 0x5B, VK_RWIN = 0x5C;

    private enum OutKind { Move, Hide, Reliable }

    private readonly record struct OutEvent(OutKind Kind, float X, float Y, Message? Message);

    private readonly Func<HostSession?> _session;
    private readonly Func<DirectInput?> _direct;
    private readonly Channel<OutEvent> _out = Channel.CreateUnbounded<OutEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Native.HookProc _mouseProc;
    private readonly Native.HookProc _keyProc;
    private readonly Native.WndProc _catcherProc;
    private IntPtr _catcher;
    private readonly ManualResetEventSlim _started = new();
    private Thread? _thread;
    private volatile uint _threadId;
    private IntPtr _mouseHook;
    private IntPtr _keyHook;
    private Task? _sender;
    private volatile Geometry? _geometry;
    private volatile bool _enabled = true;
    private volatile bool _captured;

    private Native.POINT _last;
    private bool _haveLast;
    private double _x;
    private double _y;
    private Native.POINT _park;
    private bool _pcLeft, _pcRight, _pcMiddle;
    private bool _phoneLeft, _phoneRight, _phoneMiddle, _phoneBack, _phoneForward;
    private long _leftAtMs;

    private bool _clickPending;
    private double _clickX;
    private double _clickY;
    private int _clickGen;
    private Timer? _clickTimer;

    private const int ReentryCooldownMs = 250;
    private bool _shiftL, _shiftR, _ctrlL, _ctrlR, _altL, _altR, _winL, _winR;
    private readonly byte[] _keyState = new byte[256];
    private readonly char[] _chars = new char[8];

    public InputCapture(Func<HostSession?> session, Func<DirectInput?>? direct = null)
    {
        _session = session;
        _direct = direct ?? (() => null);
        _mouseProc = MouseHook;
        _keyProc = KeyHook;
        _catcherProc = CatcherProc;
    }

    public bool IsCaptured => _captured;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value) Release();
        }
    }

    public Geometry? Geometry
    {
        get => _geometry;
        set
        {
            _geometry = value;
            if (value == null) Release();
        }
    }

    public string? StartError { get; private set; }

    public event Action<bool>? CaptureChanged;

    public bool Start()
    {
        _sender = Task.Run(SendLoopAsync);
        _thread = new Thread(HookThread) { IsBackground = true, Name = "cb-input-hooks", Priority = ThreadPriority.Highest };
        _thread.Start();
        _started.Wait(TimeSpan.FromSeconds(5));
        return StartError == null;
    }

    public void Release()
    {
        var id = _threadId;
        if (id != 0) Native.PostThreadMessageW(id, WmRelease, IntPtr.Zero, IntPtr.Zero);
    }

    private void HookThread()
    {
        _threadId = Native.GetCurrentThreadId();
        var module = Native.GetModuleHandleW(null);
        _mouseHook = Native.SetWindowsHookExW(Native.WH_MOUSE_LL, _mouseProc, module, 0);
        _keyHook = Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, _keyProc, module, 0);
        if (_mouseHook == IntPtr.Zero || _keyHook == IntPtr.Zero)
            StartError = $"could not install the mouse/keyboard hooks (Windows error {Marshal.GetLastWin32Error()})";
        CreateScrollCatcher(module);
        _started.Set();
        try
        {
            while (Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.hwnd == IntPtr.Zero && msg.message == WmRelease)
                {
                    if (_captured) Leave(null);
                    continue;
                }
                if (msg.hwnd == IntPtr.Zero && msg.message == WmDecideClick)
                {
                    if (_clickPending && (int)msg.wParam == _clickGen) CommitClick();
                    continue;
                }
                Native.TranslateMessage(ref msg);
                Native.DispatchMessageW(ref msg);
            }
        }
        finally
        {
            if (_captured) Leave(null);
            if (_catcher != IntPtr.Zero) Native.DestroyWindow(_catcher);
            if (_mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_mouseHook);
            if (_keyHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_keyHook);
        }
    }

    private IntPtr MouseHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0) return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        try
        {
            var info = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
            var msg = (int)wParam;
            if (_captured)
            {
                OnPhoneMouse(msg, info);
                return 1;
            }
            if (OnPcMouse(msg, info)) return 1;
        }
        catch (Exception)
        {
            if (_captured) Leave(null);
        }
        return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private bool OnPcMouse(int msg, Native.MSLLHOOKSTRUCT info)
    {
        switch (msg)
        {
            case Native.WM_LBUTTONDOWN: _pcLeft = true; break;
            case Native.WM_LBUTTONUP: _pcLeft = false; break;
            case Native.WM_RBUTTONDOWN: _pcRight = true; break;
            case Native.WM_RBUTTONUP: _pcRight = false; break;
            case Native.WM_MBUTTONDOWN: _pcMiddle = true; break;
            case Native.WM_MBUTTONUP: _pcMiddle = false; break;
            case Native.WM_MOUSEMOVE:
            {
                var g = _geometry;
                var injected = (info.flags & Native.LLMHF_INJECTED) != 0;
                var buttonsHeld = _pcLeft || _pcRight || _pcMiddle;
                var cooledDown = Environment.TickCount64 - _leftAtMs > ReentryCooldownMs;
                if (g != null && _enabled && !injected && !buttonsHeld && cooledDown && _haveLast && PhoneReady() &&
                    g.TryEnter(_last, info.pt, out var x, out var y))
                {
                    Enter(g, x, y, info.pt);
                    return true;
                }
                _last = info.pt;
                _haveLast = true;
                break;
            }
        }
        return false;
    }

    private void OnPhoneMouse(int msg, Native.MSLLHOOKSTRUCT info)
    {
        var g = _geometry;
        if (g == null)
        {
            Leave(null);
            return;
        }
        if (_clickPending && msg is not (Native.WM_MOUSEMOVE or Native.WM_LBUTTONDOWN or Native.WM_LBUTTONUP)) CommitClick();
        switch (msg)
        {
            case Native.WM_MOUSEMOVE:
            {
                var dx = info.pt.X - _park.X;
                var dy = info.pt.Y - _park.Y;
                if (dx == 0 && dy == 0) return;
                var nx = _x + dx * g.Gain;
                var ny = _y + dy * g.Gain;
                if (g.IsExit(nx, ny))
                {
                    Leave(g.ReturnPoint(nx, ny));
                    return;
                }
                (_x, _y) = g.Clamp(nx, ny);
                if (_clickPending && Math.Sqrt((_x - _clickX) * (_x - _clickX) + (_y - _clickY) * (_y - _clickY)) > ClickSlopPx)
                    CommitClick();
                _out.Writer.TryWrite(new OutEvent(OutKind.Move, (float)_x, (float)_y, null));
                return;
            }
            case Native.WM_LBUTTONDOWN:
                _phoneLeft = true;
                BeginClick();
                return;
            case Native.WM_LBUTTONUP:
                _phoneLeft = false;
                if (_clickPending) FinishClick();
                else Button(MouseButton.Left, false);
                return;
            case Native.WM_RBUTTONDOWN: _phoneRight = true; Button(MouseButton.Right, true); return;
            case Native.WM_RBUTTONUP: _phoneRight = false; Button(MouseButton.Right, false); return;
            case Native.WM_MBUTTONDOWN: _phoneMiddle = true; Button(MouseButton.Middle, true); return;
            case Native.WM_MBUTTONUP: _phoneMiddle = false; Button(MouseButton.Middle, false); return;
            case Native.WM_XBUTTONDOWN:
            case Native.WM_XBUTTONUP:
            {
                var down = msg == Native.WM_XBUTTONDOWN;
                if ((info.mouseData >> 16) == 1)
                {
                    _phoneBack = down;
                    Button(MouseButton.Back, down);
                }
                else
                {
                    _phoneForward = down;
                    Button(MouseButton.Forward, down);
                }
                return;
            }
            case Native.WM_MOUSEWHEEL:
                Send(new PointerScrollMessage(0, (short)(info.mouseData >> 16) / 120f, (float)_x, (float)_y));
                return;
            case Native.WM_MOUSEHWHEEL:
                Send(new PointerScrollMessage((short)(info.mouseData >> 16) / 120f, 0, (float)_x, (float)_y));
                return;
        }
    }

    private bool PhoneReady()
    {
        var s = _session();
        return s != null && s.IsActive && s.DeviceInfo != null;
    }

    private void Enter(Geometry g, double x, double y, Native.POINT exit)
    {
        _out.Writer.TryWrite(new OutEvent(OutKind.Move, (float)x, (float)y, null));
        _captured = true;
        _x = x;
        _y = y;
        _park = g.ParkingPointNear(exit);
        _phoneLeft = _phoneRight = _phoneMiddle = _phoneBack = _phoneForward = false;
        ResetModifiers();
        CursorHider.HideNow();
        Native.SetCursorPos(_park.X, _park.Y);
        ShowScrollCatcher();
        ThreadPool.QueueUserWorkItem(_ => CaptureChanged?.Invoke(true));
    }

    private void Leave(Native.POINT? to)
    {
        if (!_captured) return;
        if (_clickPending)
        {
            FinishClick();
            _phoneLeft = false;
        }
        _captured = false;
        if (_phoneLeft) Button(MouseButton.Left, false);
        if (_phoneRight) Button(MouseButton.Right, false);
        if (_phoneMiddle) Button(MouseButton.Middle, false);
        if (_phoneBack) Button(MouseButton.Back, false);
        if (_phoneForward) Button(MouseButton.Forward, false);
        _phoneLeft = _phoneRight = _phoneMiddle = _phoneBack = _phoneForward = false;
        _out.Writer.TryWrite(new OutEvent(OutKind.Hide, (float)_x, (float)_y, null));
        if (_catcher != IntPtr.Zero) Native.ShowWindow(_catcher, Native.SW_HIDE);
        var p = to ?? _geometry?.ReturnPoint(_x, _y) ?? _park;
        Native.SetCursorPos(p.X, p.Y);
        _leftAtMs = Environment.TickCount64;
        _last = p;
        _haveLast = true;
        _pcLeft = _pcRight = _pcMiddle = false;
        ResetModifiers();
        CursorHider.Request(false);
        ThreadPool.QueueUserWorkItem(_ => CaptureChanged?.Invoke(false));
    }

    private void Button(MouseButton b, bool down) => Send(new PointerButtonMessage(b, down, (float)_x, (float)_y));

    private void BeginClick()
    {
        _clickPending = true;
        _clickX = _x;
        _clickY = _y;
        var gen = ++_clickGen;
        _clickTimer?.Dispose();
        _clickTimer = new Timer(_ =>
        {
            var id = _threadId;
            if (id != 0) Native.PostThreadMessageW(id, WmDecideClick, (IntPtr)gen, IntPtr.Zero);
        }, null, ClickDecideMs, Timeout.Infinite);
    }

    private void CommitClick()
    {
        if (!_clickPending) return;
        _clickPending = false;
        _clickTimer?.Dispose();
        _clickTimer = null;
        Send(new PointerButtonMessage(MouseButton.Left, true, (float)_clickX, (float)_clickY));
        if (_x != _clickX || _y != _clickY) _out.Writer.TryWrite(new OutEvent(OutKind.Move, (float)_x, (float)_y, null));
    }

    private void FinishClick()
    {
        _clickPending = false;
        _clickTimer?.Dispose();
        _clickTimer = null;
        Send(new PointerButtonMessage(MouseButton.Left, true, (float)_clickX, (float)_clickY));
        Send(new PointerButtonMessage(MouseButton.Left, false, (float)_clickX, (float)_clickY));
    }

    // Invisible window that receives precision touchpad scrolling while captured
    private void CreateScrollCatcher(IntPtr module)
    {
        const string cls = "CursorBridgeScrollCatcher";
        var wc = new Native.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_catcherProc),
            hInstance = module,
            lpszClassName = cls,
        };
        Native.RegisterClassExW(ref wc);
        _catcher = Native.CreateWindowExW(
            Native.WS_EX_LAYERED | Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE,
            cls, "", Native.WS_POPUP, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, module, IntPtr.Zero);
        if (_catcher != IntPtr.Zero) Native.SetLayeredWindowAttributes(_catcher, 0, 1, Native.LWA_ALPHA);
    }

    private void ShowScrollCatcher()
    {
        if (_catcher == IntPtr.Zero) return;
        const int size = 360;
        Native.SetWindowPos(_catcher, Native.HWND_TOPMOST, _park.X - size / 2, _park.Y - size / 2, size, size,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    private IntPtr CatcherProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg is Native.WM_MOUSEWHEEL or Native.WM_MOUSEHWHEEL)
        {
            if (_captured)
            {
                if (_clickPending) CommitClick();
                var notches = (short)((long)wParam >> 16) / 120f;
                Send(msg == Native.WM_MOUSEWHEEL
                    ? new PointerScrollMessage(0, notches, (float)_x, (float)_y)
                    : new PointerScrollMessage(notches, 0, (float)_x, (float)_y));
            }
            return IntPtr.Zero;
        }
        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private IntPtr KeyHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || !_captured) return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        try
        {
            var info = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            if ((info.flags & Native.LLKHF_INJECTED) != 0) return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
            var msg = (int)wParam;
            HandleKey((int)info.vkCode, info.scanCode, msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN);
        }
        catch (Exception)
        {
        }
        return 1;
    }

    private void HandleKey(int vk, uint scan, bool down)
    {
        switch (vk)
        {
            case VK_LSHIFT: case VK_SHIFT: _shiftL = down; return;
            case VK_RSHIFT: _shiftR = down; return;
            case VK_LCONTROL: case VK_CONTROL: _ctrlL = down; return;
            case VK_RCONTROL: _ctrlR = down; return;
            case VK_LMENU: case VK_MENU: _altL = down; return;
            case VK_RMENU: _altR = down; return;
            case VK_LWIN: _winL = down; return;
            case VK_RWIN: _winR = down; return;
        }
        if (!down) return;
        if (_clickPending) CommitClick();

        var shift = _shiftL || _shiftR;
        var ctrl = _ctrlL || _ctrlR;
        var alt = _altL || _altR;
        var win = _winL || _winR;

        // Scroll Lock or Ctrl Alt Esc always returns the mouse to the PC
        if (vk == VK_SCROLL || (ctrl && alt && vk == VK_ESCAPE))
        {
            Leave(null);
            return;
        }

        var altGr = _altR && _ctrlL && !_altL && !_ctrlR;
        if (!win && ((!ctrl && !alt) || altGr))
        {
            var text = Translate(vk, scan, shift, altGr);
            if (text == null) return;
            if (text.Length > 0)
            {
                Send(new TextMessage(text));
                return;
            }
        }
        var mods = (shift ? KeyMessage.ModShift : 0) | (ctrl ? KeyMessage.ModCtrl : 0) |
                   (alt ? KeyMessage.ModAlt : 0) | (win ? KeyMessage.ModMeta : 0);
        Send(new KeyMessage(vk, mods));
    }

    private string? Translate(int vk, uint scan, bool shift, bool altGr)
    {
        Array.Clear(_keyState);
        if (shift)
        {
            _keyState[VK_SHIFT] = 0x80;
            _keyState[VK_LSHIFT] = 0x80;
        }
        if ((Native.GetKeyState(VK_CAPITAL) & 1) != 0) _keyState[VK_CAPITAL] = 0x01;
        if (altGr)
        {
            _keyState[VK_CONTROL] = 0x80;
            _keyState[VK_LCONTROL] = 0x80;
            _keyState[VK_MENU] = 0x80;
            _keyState[VK_RMENU] = 0x80;
        }
        var layout = Native.GetKeyboardLayout(Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), IntPtr.Zero));
        var n = Native.ToUnicodeEx((uint)vk, scan, _keyState, _chars, _chars.Length, 0, layout);
        if (n < 0) return null;
        if (n == 0) return "";
        for (var i = 0; i < n; i++)
        {
            if (_chars[i] < 0x20 || _chars[i] == 0x7F) return "";
        }
        return new string(_chars, 0, n);
    }

    private void ResetModifiers() => _shiftL = _shiftR = _ctrlL = _ctrlR = _altL = _altR = _winL = _winR = false;

    private void Send(Message m) => _out.Writer.TryWrite(new OutEvent(OutKind.Reliable, 0, 0, m));

    private async Task SendLoopAsync()
    {
        var reader = _out.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            OutEvent? pendingMove = null;
            while (reader.TryRead(out var e))
            {
                if (e.Kind == OutKind.Move)
                {
                    pendingMove = e;
                    continue;
                }
                if (pendingMove is { } pm)
                {
                    await DispatchAsync(pm).ConfigureAwait(false);
                    pendingMove = null;
                }
                await DispatchAsync(e).ConfigureAwait(false);
            }
            if (pendingMove is { } last) await DispatchAsync(last).ConfigureAwait(false);
        }
    }

    private async Task DispatchAsync(OutEvent e)
    {
        var s = _session();
        if (s == null || !s.IsActive) return;
        var direct = _direct();
        try
        {
            switch (e.Kind)
            {
                case OutKind.Move:
                    direct?.Move(e.X, e.Y);
                    await s.SendPointerAsync(e.X, e.Y).ConfigureAwait(false);
                    break;
                case OutKind.Hide:
                    await s.SendAsync(new PointerMoveMessage(e.X, e.Y, 0)).ConfigureAwait(false);
                    break;
                case OutKind.Reliable when e.Message != null:
                    if (direct != null && direct.TrySend(e.Message))
                    {
                        if (e.Message is KeyMessage { VirtualKey: 0x43 or 0x58, Modifiers: KeyMessage.ModCtrl })
                            await s.SendAsync(e.Message).ConfigureAwait(false);
                        break;
                    }
                    await s.SendAsync(e.Message).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
        }
    }

    public void Dispose()
    {
        var id = _threadId;
        if (id != 0) Native.PostThreadMessageW(id, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(TimeSpan.FromSeconds(2));
        _out.Writer.TryComplete();
        CursorHider.ForceRestore();
    }
}
