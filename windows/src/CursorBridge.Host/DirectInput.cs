using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using CursorBridge.Core;
using CursorBridge.Protocol;

namespace CursorBridge.Host;

// Direct mode link to the input helper over adb
internal sealed class DirectInput : IDisposable
{
    private const string Package = "dev.cursorbridge.android";
    private const string HelperClass = "dev.cursorbridge.android.InputHelper";

    private readonly UsbForwarder _adb;
    private readonly object _writeLock = new();
    private Process? _helper;
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private string? _serial;
    private int _port;
    private int _starting;
    private long _nextAttemptMs;

    public DirectInput(UsbForwarder adb) => _adb = adb;

    public bool Enabled { get; set; } = true;

    public bool IsActive => Volatile.Read(ref _stream) != null;

    public string Status { get; private set; } = "waiting for a phone";

    public event Action<string>? UnmappedText;

    public event Action<string>? Notice;

    public event Action<string>? ClipboardText;

    public void EnsureStarted(HostSession session)
    {
        if (!Enabled || IsActive || _adb.AdbPath == null || session.DeviceInfo == null) return;
        if (Environment.TickCount64 < _nextAttemptMs) return;
        if (Interlocked.Exchange(ref _starting, 1) == 1) return;
        _ = Task.Run(() =>
        {
            try
            {
                Start(session);
            }
            finally
            {
                Interlocked.Exchange(ref _starting, 0);
            }
        });
    }

    private void Start(HostSession session)
    {
        Process? process = null;
        try
        {
            var serial = PickDevice(session);
            if (serial == null)
            {
                Fail("not available — turn on USB debugging (or Wireless debugging) on the phone", 5000);
                return;
            }
            var apk = _adb.RunAdb($"-s {serial} shell pm path {Package}")?
                .Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("package:", StringComparison.Ordinal))?["package:".Length..];
            if (string.IsNullOrEmpty(apk))
            {
                Fail("the CursorBridge app was not found on the phone through adb", 15000);
                return;
            }

            var name = "cursorbridge-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            process = Process.Start(new ProcessStartInfo(_adb.AdbPath!,
                $"-s {serial} shell CLASSPATH={apk} app_process / {HelperClass} {name}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            });
            if (process == null)
            {
                Fail("could not run adb", 15000);
                return;
            }
            var helper = process;
            var ready = Task.Run(() =>
            {
                string? line;
                while ((line = helper.StandardOutput.ReadLine()) != null)
                {
                    if (line.StartsWith("READY", StringComparison.Ordinal)) return null;
                    if (line.StartsWith("ERROR", StringComparison.Ordinal)) return line[5..].Trim();
                }
                return "the helper exited";
            });
            if (!ready.Wait(8000))
            {
                Kill(process);
                Fail("the helper did not start in time", 15000);
                return;
            }
            if (ready.Result is { } error)
            {
                Kill(process);
                Fail($"could not start on the phone ({error})", 30000);
                return;
            }

            var forwarded = _adb.RunAdb($"-s {serial} forward tcp:0 localabstract:{name}");
            if (!int.TryParse(forwarded?.Trim(), out var port))
            {
                Kill(process);
                Fail("adb could not forward the helper's socket", 15000);
                return;
            }
            var tcp = new TcpClient { NoDelay = true };
            tcp.Connect(IPAddress.Loopback, port);

            lock (_writeLock)
            {
                _helper = process;
                _tcp = tcp;
                _serial = serial;
                _port = port;
                Volatile.Write(ref _stream, tcp.GetStream());
            }
            Status = "on — the phone gets real mouse and keyboard input";
            Notice?.Invoke("Direct mode is on: the phone now receives real mouse and keyboard input.");
            _ = Task.Run(ReadLoop);
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            if (process != null) Kill(process);
            Fail($"could not start ({e.Message})", 15000);
        }
    }

    private string? PickDevice(HostSession session)
    {
        var serials = (_adb.RunAdb("devices") ?? "").Split('\n')
            .Select(l => l.Trim().Split('\t'))
            .Where(p => p.Length == 2 && p[1] == "device")
            .Select(p => p[0])
            .ToList();
        if (serials.Count <= 1) return serials.FirstOrDefault();
        var model = session.DeviceInfo?.Model ?? "";
        foreach (var serial in serials)
        {
            var m = _adb.RunAdb($"-s {serial} shell getprop ro.product.model")?.Trim();
            if (!string.IsNullOrEmpty(m) && model.Contains(m, StringComparison.OrdinalIgnoreCase)) return serial;
        }
        return null;
    }

    private void ReadLoop()
    {
        var s = Volatile.Read(ref _stream);
        if (s == null) return;
        var type = new byte[1];
        var len16 = new byte[2];
        var len32 = new byte[4];
        try
        {
            while (true)
            {
                s.ReadExactly(type);
                if (type[0] == 0x81)
                {
                    s.ReadExactly(len16);
                    var data = new byte[BinaryPrimitives.ReadUInt16BigEndian(len16)];
                    s.ReadExactly(data);
                    UnmappedText?.Invoke(Encoding.UTF8.GetString(data));
                }
                else if (type[0] == 0x82)
                {
                    s.ReadExactly(len32);
                    var length = BinaryPrimitives.ReadInt32BigEndian(len32);
                    if (length < 0 || length > ProtocolConstants.MaxClipBytes) break;
                    var data = new byte[length];
                    s.ReadExactly(data);
                    ClipboardText?.Invoke(Encoding.UTF8.GetString(data));
                }
                else
                {
                    break;
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or EndOfStreamException)
        {
        }
        if (ReferenceEquals(Volatile.Read(ref _stream), s)) Stop("Direct mode stopped (the phone or cable disconnected).");
    }

    public void Move(float x, float y)
    {
        var b = new byte[9];
        b[0] = 1;
        BinaryPrimitives.WriteSingleBigEndian(b.AsSpan(1), x);
        BinaryPrimitives.WriteSingleBigEndian(b.AsSpan(5), y);
        Write(b);
    }

    public void Button(MouseButton button, bool down, float x, float y)
    {
        var b = new byte[11];
        b[0] = 2;
        b[1] = (byte)button;
        b[2] = (byte)(down ? 1 : 0);
        BinaryPrimitives.WriteSingleBigEndian(b.AsSpan(3), x);
        BinaryPrimitives.WriteSingleBigEndian(b.AsSpan(7), y);
        Write(b);
    }

    public void Scroll(float dx, float dy, float x, float y)
    {
        var b = new byte[17];
        b[0] = 3;
        BinaryPrimitives.WriteSingleBigEndian(b.AsSpan(1), dx);
        BinaryPrimitives.WriteSingleBigEndian(b.AsSpan(5), dy);
        BinaryPrimitives.WriteSingleBigEndian(b.AsSpan(9), x);
        BinaryPrimitives.WriteSingleBigEndian(b.AsSpan(13), y);
        Write(b);
    }

    public void Key(int windowsVk, int modifiers)
    {
        var b = new byte[4];
        b[0] = 4;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(1), (ushort)windowsVk);
        b[3] = (byte)modifiers;
        Write(b);
    }

    public void Text(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        if (data.Length > 60_000) return;
        var b = new byte[3 + data.Length];
        b[0] = 5;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(1), (ushort)data.Length);
        data.CopyTo(b, 3);
        Write(b);
    }

    public bool TrySend(Message m)
    {
        if (!IsActive) return false;
        switch (m)
        {
            // Right clicks and scrolling go to the app which can see what is under the cursor
            case PointerButtonMessage { Button: MouseButton.Right }:
                return false;
            case PointerButtonMessage p:
                Button(p.Button, p.Down, p.X, p.Y);
                return true;
            case PointerScrollMessage:
                return false;
            case KeyMessage k:
                Key(k.VirtualKey, k.Modifiers);
                return true;
            case TextMessage t:
                Text(t.Text);
                return true;
            default:
                return false;
        }
    }

    private void Write(byte[] message)
    {
        var s = Volatile.Read(ref _stream);
        if (s == null) return;
        try
        {
            lock (_writeLock) s.Write(message);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Stop("Direct mode stopped (the phone or cable disconnected).");
        }
    }

    public void Stop(string? notice = null)
    {
        Process? helper;
        TcpClient? tcp;
        string? serial;
        int port;
        lock (_writeLock)
        {
            if (_stream == null && _helper == null) return;
            helper = _helper;
            tcp = _tcp;
            serial = _serial;
            port = _port;
            Volatile.Write(ref _stream, null);
            _helper = null;
            _tcp = null;
        }
        tcp?.Dispose();
        if (helper != null) Kill(helper);
        if (serial != null && port != 0) _ = Task.Run(() => _adb.RunAdb($"-s {serial} forward --remove tcp:{port}"));
        Status = "waiting for a phone";
        _nextAttemptMs = Environment.TickCount64 + 5000;
        if (notice != null) Notice?.Invoke(notice);
    }

    private void Fail(string status, int retryAfterMs)
    {
        Status = status;
        _nextAttemptMs = Environment.TickCount64 + retryAfterMs;
    }

    private static void Kill(Process p)
    {
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
        p.Dispose();
    }

    public void Dispose() => Stop();
}
