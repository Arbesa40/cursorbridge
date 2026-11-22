using CursorBridge.Core;
using CursorBridge.Protocol;

namespace CursorBridge.Host;

// Application logic shared by the desktop and console interfaces
internal sealed class HostApp : IAsyncDisposable
{
    private TestPattern? _pattern;
    private readonly Timer _directTimer;

    public HostApp()
    {
        DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CursorBridge");
        Directory.CreateDirectory(DataDir);
        CursorHider.Init(DataDir);
        Layout = LayoutSettings.Load(DataDir);
        Identity = HostIdentity.LoadOrCreate(DataDir);
        Store = new PairedDeviceStore(DataDir);
        Server = new HostServer(Identity, Store);
        Capture = new InputCapture(() => Server.ActiveSession, () => Direct is { IsActive: true } d ? d : null) { Enabled = Layout.Enabled };
        Clipboard = new ClipboardSync(() => Server.ActiveSession) { Enabled = Layout.Clipboard };
        Usb = new UsbForwarder { Enabled = Layout.Usb };
        Direct = new DirectInput(Usb) { Enabled = Layout.Direct };
        Bluetooth = new BluetoothHost();

        Server.Log += m => Log?.Invoke(m);
        Server.PairingRequested += r => PairingRequested?.Invoke(r);
        Server.SessionStarted += OnSessionStarted;
        Server.SessionEnded += OnSessionEnded;
        Capture.CaptureChanged += on => CaptureChanged?.Invoke(on);
        Clipboard.Notice += m => Notice?.Invoke(m);
        Usb.Notice += m => Notice?.Invoke(m);
        Direct.Notice += m => Notice?.Invoke(m);
        Direct.UnmappedText += t => _ = Server.ActiveSession?.SendAsync(new TextMessage(t));
        Direct.ClipboardText += t => Clipboard.ApplyFromPhone(ClipKind.Text, System.Text.Encoding.UTF8.GetBytes(t));
        _directTimer = new Timer(_ => TryDirect(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public string DataDir { get; }
    public LayoutSettings Layout { get; }
    public HostIdentity Identity { get; }
    public PairedDeviceStore Store { get; }
    public HostServer Server { get; }
    public InputCapture Capture { get; }
    public ClipboardSync Clipboard { get; }
    public UsbForwarder Usb { get; }
    public BluetoothHost Bluetooth { get; }
    public DirectInput Direct { get; }

    public string MouseMode => Direct.IsActive ? "Direct — real mouse and keyboard" : $"Basic (simulated touch) — Direct mode: {(Layout.Direct ? Direct.Status : "off")}";
    public List<string> Warnings { get; } = new();
    public bool TestPatternRunning => _pattern != null;

    public event Action<string>? Log;
    public event Action<string>? Notice;
    public event Action<PairingRequest>? PairingRequested;
    public event Action<HostSession>? SessionStarted;
    public event Action<HostSession, string>? SessionEnded;
    public event Action<bool>? CaptureChanged;

    public string? Start()
    {
        try
        {
            Server.Start();
        }
        catch (System.Net.Sockets.SocketException e)
        {
            return $"Could not open the network ports ({e.SocketErrorCode}). Another CursorBridge host is probably already running.";
        }
        if (!Capture.Start()) Warnings.Add($"Mouse sharing is unavailable: {Capture.StartError}.");
        if (!Clipboard.Start()) Warnings.Add($"Clipboard sharing is unavailable: {Clipboard.StartError}.");
        Usb.Start();
        _directTimer.Change(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
        if (Layout.Bluetooth) Bluetooth.Start(Server, m => Log?.Invoke(m));
        return null;
    }

    private void OnSessionStarted(HostSession s)
    {
        s.DeviceInfoChanged += (_, d) =>
        {
            UpdateGeometry(d);
            TryDirect();
        };
        s.ClipboardReceived += (_, kind, data) => Clipboard.ApplyFromPhone(kind, data);
        if (s.DeviceInfo != null) UpdateGeometry(s.DeviceInfo);
        if (_pattern != null) _pattern.Session = s;
        SessionStarted?.Invoke(s);
    }

    private void OnSessionEnded(HostSession s, string reason)
    {
        if (_pattern != null) _pattern.Session = null;
        if (Server.ActiveSession == null || ReferenceEquals(Server.ActiveSession, s)) Direct.Stop();
        if (Server.ActiveSession == null || ReferenceEquals(Server.ActiveSession, s)) Capture.Geometry = null;
        SessionEnded?.Invoke(s, reason);
    }

    public void UpdateGeometry(DeviceInfoMessage? phone = null) =>
        Capture.Geometry = Geometry.From(Layout, phone ?? Server.ActiveSession?.DeviceInfo);

    public void SaveLayout()
    {
        Layout.Save(DataDir);
        UpdateGeometry();
    }

    public void SetMouseSharing(bool on)
    {
        Capture.Enabled = on;
        Layout.Enabled = on;
        Layout.Save(DataDir);
    }

    public void SetClipboardSharing(bool on)
    {
        Clipboard.Enabled = on;
        Layout.Clipboard = on;
        Layout.Save(DataDir);
    }

    public void SetUsb(bool on)
    {
        Usb.Enabled = on;
        Layout.Usb = on;
        Layout.Save(DataDir);
    }

    public void SetDirect(bool on)
    {
        Direct.Enabled = on;
        Layout.Direct = on;
        Layout.Save(DataDir);
        if (!on) Direct.Stop();
        else TryDirect();
    }

    private void TryDirect()
    {
        var s = Server.ActiveSession;
        if (s != null && s.IsActive) Direct.EnsureStarted(s);
    }

    public void SetBluetooth(bool on)
    {
        if (on) Bluetooth.Start(Server, m => Log?.Invoke(m));
        else Bluetooth.Dispose();
        Layout.Bluetooth = on;
        Layout.Save(DataDir);
    }

    public bool ToggleTestPattern()
    {
        if (_pattern != null)
        {
            _pattern.Dispose();
            _pattern = null;
            return false;
        }
        _pattern = new TestPattern { Session = Server.ActiveSession };
        return true;
    }

    public void Forget(PairedDevice device)
    {
        Store.Remove(device.DeviceId);
        var active = Server.ActiveSession;
        if (active != null && active.DeviceId.AsSpan().SequenceEqual(device.DeviceId)) _ = active.EndAsync(ByeReason.Shutdown);
    }

    public void ForgetAll()
    {
        Store.Clear();
        var active = Server.ActiveSession;
        if (active != null) _ = active.EndAsync(ByeReason.Shutdown);
    }

    public async ValueTask DisposeAsync()
    {
        _pattern?.Dispose();
        await _directTimer.DisposeAsync().ConfigureAwait(false);
        Direct.Dispose();
        Capture.Dispose();
        Clipboard.Dispose();
        Usb.Dispose();
        Bluetooth.Dispose();
        await Server.DisposeAsync().ConfigureAwait(false);
        CursorHider.ForceRestore();
    }
}
