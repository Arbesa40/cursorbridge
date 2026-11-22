using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CursorBridge.Core;
using CursorBridge.Protocol;

namespace CursorBridge.Host;

// Keeps the Windows clipboard in sync with the phone
internal sealed class ClipboardSync : IDisposable
{
    private const uint WmApply = Native.WM_USER + 2;
    private const string WindowClass = "CursorBridgeClipboardWindow";

    private readonly Func<HostSession?> _session;
    private readonly ConcurrentQueue<(ClipKind Kind, byte[] Data)> _incoming = new();
    private readonly object _hashLock = new();
    private readonly ManualResetEventSlim _started = new();
    private readonly Native.WndProc _wndProc;
    private Thread? _thread;
    private volatile uint _threadId;
    private IntPtr _hwnd;
    private uint _pngFormat;
    private uint _ownSequence;
    private byte[]? _lastHash;

    public ClipboardSync(Func<HostSession?> session)
    {
        _session = session;
        _wndProc = WindowProc;
    }

    public volatile bool Enabled = true;

    public event Action<string>? Notice;

    public string? StartError { get; private set; }

    public bool Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "cb-clipboard" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _started.Wait(TimeSpan.FromSeconds(5));
        return StartError == null;
    }

    public void ApplyFromPhone(ClipKind kind, byte[] data)
    {
        if (!Enabled) return;
        _incoming.Enqueue((kind, data));
        var id = _threadId;
        if (id != 0) Native.PostThreadMessageW(id, WmApply, IntPtr.Zero, IntPtr.Zero);
    }

    private void Run()
    {
        _threadId = Native.GetCurrentThreadId();
        _pngFormat = Native.RegisterClipboardFormatW("PNG");
        var instance = Native.GetModuleHandleW(null);
        var wc = new Native.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = instance,
            lpszClassName = WindowClass,
        };
        Native.RegisterClassExW(ref wc);
        _hwnd = Native.CreateWindowExW(0, WindowClass, "CursorBridge clipboard", 0, 0, 0, 0, 0,
            Native.HWND_MESSAGE, IntPtr.Zero, instance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero || !Native.AddClipboardFormatListener(_hwnd))
            StartError = $"could not watch the clipboard (Windows error {Marshal.GetLastWin32Error()})";
        _started.Set();
        if (StartError != null) return;
        try
        {
            while (Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.hwnd == IntPtr.Zero && msg.message == WmApply)
                {
                    while (_incoming.TryDequeue(out var item)) WriteToClipboard(item.Kind, item.Data);
                    continue;
                }
                Native.TranslateMessage(ref msg);
                Native.DispatchMessageW(ref msg);
            }
        }
        finally
        {
            Native.RemoveClipboardFormatListener(_hwnd);
            Native.DestroyWindow(_hwnd);
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == Native.WM_CLIPBOARDUPDATE)
        {
            try
            {
                OnClipboardChanged();
            }
            catch (Exception e)
            {
                Notice?.Invoke($"Could not read the clipboard ({e.Message}).");
            }
            return IntPtr.Zero;
        }
        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void OnClipboardChanged()
    {
        if (!Enabled || Native.GetClipboardSequenceNumber() == _ownSequence) return;
        var session = _session();
        if (session == null || !session.IsActive) return;
        var read = ReadClipboard();
        if (read is not { } clip || clip.Data.Length == 0) return;
        if (clip.Data.Length > ProtocolConstants.MaxClipBytes)
        {
            Notice?.Invoke("Clipboard is larger than 16 MB, not sent to the phone.");
            return;
        }
        if (!Remember(clip.Data)) return;
        var label = Describe(clip.Kind, clip.Data);
        _ = Task.Run(async () =>
        {
            try
            {
                await session.SendClipboardAsync(clip.Kind, clip.Data).ConfigureAwait(false);
                Notice?.Invoke($"Clipboard → phone: {label}");
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
            {
            }
        });
    }

    private (ClipKind Kind, byte[] Data)? ReadClipboard()
    {
        if (!OpenWithRetry()) return null;
        try
        {
            if (Native.IsClipboardFormatAvailable(Native.CF_UNICODETEXT))
            {
                var bytes = ReadGlobal(Native.GetClipboardData(Native.CF_UNICODETEXT));
                if (bytes == null) return null;
                var text = Encoding.Unicode.GetString(bytes);
                var nul = text.IndexOf('\0');
                if (nul >= 0) text = text[..nul];
                return (ClipKind.Text, Encoding.UTF8.GetBytes(text));
            }
            if (_pngFormat != 0 && Native.IsClipboardFormatAvailable(_pngFormat))
            {
                var png = ReadGlobal(Native.GetClipboardData(_pngFormat));
                if (png != null) return (ClipKind.Png, png);
            }
            if (Native.IsClipboardFormatAvailable(Native.CF_DIB))
            {
                var dib = ReadGlobal(Native.GetClipboardData(Native.CF_DIB));
                var png = dib == null ? null : Png.FromDib(dib);
                if (png != null) return (ClipKind.Png, png);
            }
            return null;
        }
        finally
        {
            Native.CloseClipboard();
        }
    }

    private void WriteToClipboard(ClipKind kind, byte[] data)
    {
        if (!Remember(data)) return;
        if (!OpenWithRetry())
        {
            Notice?.Invoke("Another app is holding the clipboard; the phone's clipboard was not applied.");
            return;
        }
        var ok = false;
        try
        {
            Native.EmptyClipboard();
            if (kind == ClipKind.Text)
            {
                var text = Encoding.UTF8.GetString(data).Replace("\r\n", "\n").Replace("\n", "\r\n");
                ok = SetGlobal(Native.CF_UNICODETEXT, Encoding.Unicode.GetBytes(text + "\0"));
            }
            else
            {
                ok = _pngFormat != 0 && SetGlobal(_pngFormat, data);
                var dib = Png.ToDib(data);
                if (dib != null) ok |= SetGlobal(Native.CF_DIB, dib);
            }
        }
        finally
        {
            Native.CloseClipboard();
            _ownSequence = Native.GetClipboardSequenceNumber();
        }
        if (ok) Notice?.Invoke($"Phone → clipboard: {Describe(kind, data)}");
    }

    private bool Remember(byte[] data)
    {
        var hash = SHA256.HashData(data);
        lock (_hashLock)
        {
            if (_lastHash != null && CryptographicOperations.FixedTimeEquals(_lastHash, hash)) return false;
            _lastHash = hash;
            return true;
        }
    }

    private bool OpenWithRetry()
    {
        for (var i = 0; i < 10; i++)
        {
            if (Native.OpenClipboard(_hwnd)) return true;
            Thread.Sleep(20);
        }
        return false;
    }

    private static byte[]? ReadGlobal(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return null;
        var size = (long)(ulong)Native.GlobalSize(handle);
        if (size <= 0 || size > ProtocolConstants.MaxClipBytes * 2L) return null;
        var p = Native.GlobalLock(handle);
        if (p == IntPtr.Zero) return null;
        try
        {
            var bytes = new byte[size];
            Marshal.Copy(p, bytes, 0, (int)size);
            return bytes;
        }
        finally
        {
            Native.GlobalUnlock(handle);
        }
    }

    private static bool SetGlobal(uint format, byte[] bytes)
    {
        var h = Native.GlobalAlloc(Native.GMEM_MOVEABLE, (UIntPtr)(uint)bytes.Length);
        if (h == IntPtr.Zero) return false;
        var p = Native.GlobalLock(h);
        if (p == IntPtr.Zero)
        {
            Native.GlobalFree(h);
            return false;
        }
        Marshal.Copy(bytes, 0, p, bytes.Length);
        Native.GlobalUnlock(h);
        if (Native.SetClipboardData(format, h) != IntPtr.Zero) return true;
        Native.GlobalFree(h);
        return false;
    }

    private static string Describe(ClipKind kind, byte[] data) => kind == ClipKind.Text
        ? $"text, {Encoding.UTF8.GetString(data).Length:N0} characters"
        : $"image, {data.Length / 1024.0:N0} KB";

    public void Dispose()
    {
        var id = _threadId;
        if (id != 0) Native.PostThreadMessageW(id, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(TimeSpan.FromSeconds(2));
    }
}
