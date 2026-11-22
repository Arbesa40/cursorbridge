using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using CursorBridge.Core;
using CursorBridge.Protocol;

namespace CursorBridge.Host;

// Startup and the console interface
internal static class Program
{
    private static PairingRequest? _pendingPairing;
    private static HostApp _app = null!;
    private static bool _verbose;
    private static string _dataDir = "";
    private static LayoutSettings _layout = new();
    private static InputCapture? _capture;
    private static ClipboardSync? _clipboard;
    private static bool _shownCaptureHint;

    [STAThread]
    private static int Main(string[] args)
    {
        if (!args.Contains("--console")) return DesktopUi.Run(args.Contains("--minimized"));
        Native.AllocConsole();
        return RunConsoleAsync(args).GetAwaiter().GetResult();
    }

    private static async Task<int> RunConsoleAsync(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        _verbose = args.Contains("--verbose") || args.Contains("-v");
        try
        {
            Native.SetProcessDpiAwarenessContext(Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }
        catch (EntryPointNotFoundException)
        {
        }

        await using var app = new HostApp();
        _app = app;
        _dataDir = app.DataDir;
        _layout = app.Layout;
        _capture = app.Capture;
        _clipboard = app.Clipboard;
        var server = app.Server;
        var store = app.Store;
        app.Log += OnServerLog;
        app.PairingRequested += OnPairingRequested;
        app.SessionStarted += OnSessionStarted;
        app.SessionEnded += OnSessionEnded;
        app.CaptureChanged += OnCaptureChanged;
        app.Notice += msg => Ui.Dim("  " + msg);

        var error = app.Start();
        if (error != null)
        {
            Ui.Error(error);
            Console.ReadLine();
            return 1;
        }
        foreach (var w in app.Warnings) Ui.Warn(w);

        PrintWelcome(server);
        using var quit = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            quit.Cancel();
        };
        using var titleTimer = new Timer(_ => UpdateTitle(server), null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        _ = Task.Run(() => CommandLoop(server, store, quit));
        try
        {
            await Task.Delay(Timeout.Infinite, quit.Token);
        }
        catch (OperationCanceledException)
        {
        }
        Ui.Dim("Shutting down…");
        return 0;
    }

    private static void OnServerLog(string msg)
    {
        if (_verbose)
        {
            Ui.Dim($"  {DateTime.Now:HH:mm:ss}  {msg}");
            return;
        }
        if (msg.Contains("handshake aborted", StringComparison.Ordinal))
            Ui.Warn("A phone tried to connect but the connection was not completed. (Type log for details.)");
        else if (msg.Contains("too many pending", StringComparison.Ordinal))
            Ui.Warn("Too many connection attempts at once; some were dropped.");
        else if (msg.Contains("another phone took the slot", StringComparison.Ordinal))
            Ui.Warn("A second phone tried to connect while one is already connected.");
        else if (msg.Contains("failed", StringComparison.OrdinalIgnoreCase))
            Ui.Warn(msg);
    }

    private static void OnPairingRequested(PairingRequest request)
    {
        _pendingPairing = request;
        Ui.Box(ConsoleColor.Yellow,
            $"New phone wants to pair: {request.DeviceName}",
            "",
            $"    Code on this PC:   {request.FormattedSas}",
            "",
            "Check that the phone shows exactly the same code.",
            "Type  y  to pair, or  n  to refuse.  (Expires in 2 minutes)");
        Ui.Prompt();
        _ = request.Decision.ContinueWith(_ =>
        {
            if (ReferenceEquals(_pendingPairing, request)) _pendingPairing = null;
        }, TaskScheduler.Default);
    }

    private static void OnSessionStarted(HostSession s)
    {
        s.DeviceInfoChanged += (_, d) =>
        {
            if (_verbose) Ui.Dim($"  {s.DeviceName} screen: {d.WidthPx}×{d.HeightPx} px, {Rotation(d)}, {d.DensityDpi} dpi");
        };

        Ui.Line();
        Ui.Ok(s.NewlyPaired ? $"Paired and connected: {s.DeviceName} (via {s.Transport})" : $"Connected: {s.DeviceName} (via {s.Transport})");
        if (s.NewlyPaired)
            Ui.Hint("Next time it reconnects automatically — no code needed.");
        Ui.Hint(MouseHint());
        Ui.Prompt();
    }

    private static void OnSessionEnded(HostSession s, string reason)
    {
        Ui.Line();
        Ui.Warn($"Disconnected: {s.DeviceName}" + (_verbose ? $" ({reason})" : ""));
        Ui.Hint("The phone reconnects by itself when it is back on the network.");
        Ui.Prompt();
    }

    private static void UpdateGeometry(DeviceInfoMessage? phone) => _app.UpdateGeometry(phone);

    private static void OnCaptureChanged(bool onPhone)
    {
        if (!onPhone || _shownCaptureHint) return;
        _shownCaptureHint = true;
        Ui.Line();
        Ui.Ok("The mouse and keyboard are now controlling the phone.");
        Ui.Hint("Move back across the edge to return. Stuck? Press Scroll Lock or Ctrl+Alt+Esc.");
        Ui.Prompt();
    }

    private static string MouseHint()
    {
        if (_capture == null || !_capture.Enabled) return "Mouse sharing is off. Type  mouse on  to turn it on.";
        var monitor = _layout.ResolveMonitor(Monitors.All());
        var where = monitor == null ? "" : $" of Monitor {monitor.Index}";
        return $"Move the mouse off the {_layout.Edge.ToString().ToLowerInvariant()} edge{where} to use the phone.  (Type  layout  to change.)";
    }

    private static void CommandLoop(HostServer server, PairedDeviceStore store, CancellationTokenSource quit)
    {
        while (!quit.IsCancellationRequested)
        {
            Ui.Prompt();
            var line = Console.ReadLine();
            if (line == null)
            {
                quit.Cancel();
                return;
            }
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            var cmd = parts[0].ToLowerInvariant();
            var arg = parts.Length > 1 ? parts[1].ToLowerInvariant() : null;

            var pending = _pendingPairing;
            if (pending is { IsPending: true } && cmd is "y" or "yes" or "n" or "no")
            {
                if (cmd.StartsWith('y'))
                {
                    pending.Accept();
                    Ui.Info($"Accepted on this PC. Waiting for {pending.DeviceName} to confirm…");
                }
                else
                {
                    pending.Reject();
                    Ui.Info("Pairing refused.");
                }
                continue;
            }
            if (cmd is "y" or "yes" or "n" or "no")
            {
                Ui.Info("There is no pairing request waiting.");
                continue;
            }

            switch (cmd)
            {
                case "s":
                case "status":
                    PrintStatus(server);
                    break;
                case "t":
                case "test":
                case "pattern":
                    TogglePattern(server);
                    break;
                case "p":
                case "phones":
                case "devices":
                    PrintPhones(server, store);
                    break;
                case "f":
                case "forget":
                    Forget(server, store, arg);
                    break;
                case "pairing":
                    SetPairing(server, arg);
                    break;
                case "m":
                case "mouse":
                    SetMouse(server, arg);
                    break;
                case "layout":
                case "y":
                    PrintLayout(server);
                    break;
                case "edge":
                    SetEdge(server, arg);
                    break;
                case "monitor":
                    SetMonitor(server, arg);
                    break;
                case "speed":
                    SetSpeed(server, arg);
                    break;
                case "clip":
                case "clipboard":
                    SetClipboard(arg);
                    break;
                case "l":
                case "log":
                    _verbose = !_verbose;
                    Ui.Info(_verbose ? "Detailed log ON — protocol events are shown as they happen." : "Detailed log OFF.");
                    break;
                case "c":
                case "cls":
                case "clear":
                    Console.Clear();
                    PrintWelcome(server);
                    break;
                case "h":
                case "help":
                case "?":
                    PrintHelp();
                    break;
                case "q":
                case "quit":
                case "exit":
                    quit.Cancel();
                    return;
                default:
                    Ui.Warn($"Unknown command \"{parts[0]}\". Type  h  for the list of commands.");
                    break;
            }
        }
    }

    private static void PrintPhones(HostServer server, PairedDeviceStore store)
    {
        var all = store.All();
        Ui.Heading("Paired phones");
        if (all.Count == 0)
        {
            Ui.Info("None yet. Open CursorBridge on the phone and tap this PC to pair.");
            return;
        }
        var active = server.ActiveSession;
        for (var i = 0; i < all.Count; i++)
        {
            var d = all[i];
            var connected = active != null && active.DeviceId.AsSpan().SequenceEqual(d.DeviceId);
            Ui.Line($"  {i + 1}. {d.DeviceName}{(connected ? "   ● connected" : "")}");
            Ui.Hint($"paired {Ui.Ago(d.PairedAt)} · id {d.DeviceIdHex[..8]}");
        }
        Ui.Hint("");
        Ui.Hint("To remove one, type  forget <number>,  e.g.  forget 1");
    }

    private static void Forget(HostServer server, PairedDeviceStore store, string? which)
    {
        var all = store.All();
        if (all.Count == 0)
        {
            Ui.Info("There are no paired phones to forget.");
            return;
        }
        if (which == null)
        {
            PrintPhones(server, store);
            return;
        }
        var active = server.ActiveSession;
        if (which == "all")
        {
            if (!Ui.Confirm($"Forget all {all.Count} phone(s)? Each will need to pair again with a code.")) return;
            store.Clear();
            if (active != null) _ = active.EndAsync(ByeReason.Shutdown);
            Ui.Ok("Forgot all phones.");
            return;
        }
        if (!int.TryParse(which, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < 1 || n > all.Count)
        {
            Ui.Warn($"There is no phone number {which}. Type  p  to see the list.");
            return;
        }
        var device = all[n - 1];
        if (!Ui.Confirm($"Forget {device.DeviceName}? It will need to pair again with a code.")) return;
        store.Remove(device.DeviceId);
        if (active != null && active.DeviceId.AsSpan().SequenceEqual(device.DeviceId)) _ = active.EndAsync(ByeReason.Shutdown);
        Ui.Ok($"Forgot {device.DeviceName}.");
    }

    private static void SetPairing(HostServer server, string? arg)
    {
        bool allow;
        switch (arg)
        {
            case null: allow = !server.Options.AllowPairing; break;
            case "on" or "allow" or "yes": allow = true; break;
            case "off" or "block" or "no": allow = false; break;
            default:
                Ui.Warn("Use  pairing on  or  pairing off.");
                return;
        }
        server.Options.AllowPairing = allow;
        Ui.Ok(allow
            ? "New phones can pair with this PC."
            : "New phones are blocked. Phones that are already paired still connect.");
    }

    private static void SetMouse(HostServer server, string? arg)
    {
        if (_capture == null) return;
        bool on;
        switch (arg)
        {
            case null: on = !_capture.Enabled; break;
            case "on" or "yes": on = true; break;
            case "off" or "no": on = false; break;
            default:
                Ui.Warn("Use  mouse on  or  mouse off.");
                return;
        }
        _capture.Enabled = on;
        _layout.Enabled = on;
        _layout.Save(_dataDir);
        Ui.Ok(on ? "Mouse sharing is on." : "Mouse sharing is off — the mouse stays on this PC.");
        if (on) Ui.Hint(MouseHint());
    }

    private static void SetEdge(HostServer server, string? arg)
    {
        Edge? edge = arg switch
        {
            "left" or "l" => Edge.Left,
            "right" or "r" => Edge.Right,
            "top" or "up" or "t" => Edge.Top,
            "bottom" or "down" or "b" => Edge.Bottom,
            _ => null,
        };
        if (edge is not { } e)
        {
            Ui.Warn("Use  edge left,  edge right,  edge top  or  edge bottom.");
            return;
        }
        _layout.Edge = e;
        ApplyLayout(server);
    }

    private static void SetMonitor(HostServer server, string? arg)
    {
        var all = Monitors.All();
        if (!int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < 1 || n > all.Count)
        {
            Ui.Warn($"Use  monitor <number>,  from 1 to {all.Count}. Type  layout  to see them.");
            return;
        }
        _layout.MonitorDevice = all[n - 1].Device;
        ApplyLayout(server);
    }

    private static void SetSpeed(HostServer server, string? arg)
    {
        if (!double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0.25 || v > 4)
        {
            Ui.Warn("Use  speed <0.25–4>.  1 = same physical speed as on the PC, 2 = twice as fast.");
            return;
        }
        _layout.Speed = v;
        ApplyLayout(server);
    }

    private static void SetClipboard(string? arg)
    {
        if (_clipboard == null) return;
        _app.SetClipboardSharing(arg switch
        {
            "on" or "yes" => true,
            "off" or "no" => false,
            _ => !_clipboard.Enabled,
        });
        Ui.Ok(_clipboard.Enabled ? "Clipboard sharing is on." : "Clipboard sharing is off.");
    }

    private static void ApplyLayout(HostServer server)
    {
        _layout.Save(_dataDir);
        UpdateGeometry(server.ActiveSession?.DeviceInfo);
        PrintLayout(server);
    }

    private static void PrintLayout(HostServer server)
    {
        var all = Monitors.All();
        var chosen = _layout.ResolveMonitor(all);
        Ui.Heading("Layout");
        foreach (var m in all)
        {
            var mark = m == chosen ? "  ◄ phone is attached here" : "";
            Ui.Line($"  {m.Label}  ·  {m.Dpi * 100 / 96}% scale{mark}");
        }
        if (chosen == null)
        {
            Ui.Warn("No monitors found.");
            return;
        }
        Ui.Line();
        foreach (var line in Diagram(chosen.Index, _layout.Edge)) Ui.Line("    " + line);
        Ui.Line();
        Ui.Rows(
            ("Phone side", $"{_layout.Edge.ToString().ToLowerInvariant()} edge of Monitor {chosen.Index}"),
            ("Speed", $"{_layout.Speed:0.##}×"),
            ("Mouse sharing", _capture?.Enabled == true ? "on" : "off"));
        if (Monitors.HasNeighbour(all, chosen, _layout.Edge))
            Ui.Warn("Another monitor touches that edge. The cursor will go to the phone instead of that monitor.");
        Ui.Hint("Change with:  edge left|right|top|bottom  ·  monitor <n>  ·  speed <0.25–4>  ·  mouse on|off");
    }

    private static string[] Diagram(int monitor, Edge edge)
    {
        var mon = $"Monitor {monitor}";
        return edge switch
        {
            Edge.Right => new[] { "┌────────────┐┌───┐", $"│ {mon,-10} ││ ▯ │", "└────────────┘└───┘", "                phone" },
            Edge.Left => new[] { "┌───┐┌────────────┐", $"│ ▯ ││ {mon,-10} │", "└───┘└────────────┘", "phone" },
            Edge.Top => new[] { "     ┌───┐  phone", "     │ ▯ │", "┌────────────┐", $"│ {mon,-10} │", "└────────────┘" },
            _ => new[] { "┌────────────┐", $"│ {mon,-10} │", "└────────────┘", "     ┌───┐", "     │ ▯ │  phone", "     └───┘" },
        };
    }

    private static void TogglePattern(HostServer server)
    {
        if (!_app.ToggleTestPattern())
        {
            Ui.Ok("Test cursor stopped.");
            return;
        }
        if (server.ActiveSession == null)
            Ui.Ok("Test cursor armed — it starts as soon as a phone connects.");
        else
            Ui.Ok($"Test cursor running: the phone should show a dot circling smoothly ({TestPattern.RateHz} updates/s). Type  t  again to stop.");
    }

    private static void PrintWelcome(HostServer server)
    {
        Ui.Line();
        Ui.Accent("  CursorBridge  ·  PC host");
        Ui.Dim("  Share this PC's mouse, keyboard and clipboard with your phone");

        PrintStatus(server);

        Ui.Heading("Getting started");
        if (server.Store.All().Count == 0)
        {
            Ui.Line("  1. Open CursorBridge on your phone (same Wi-Fi as this PC).");
            Ui.Line("  2. Tap this PC in the list — it appears as \"" + server.Identity.HostName + "\".");
            Ui.Line("  3. Compare the 6-digit code on both screens, then type  y  here.");
            Ui.Line();
            Ui.Hint("Phone can't find this PC?  Run  allow-firewall.bat  as administrator once,");
            Ui.Hint("or type one of the addresses above into the phone.");
        }
        else
        {
            Ui.Line("  Your paired phone connects automatically when CursorBridge is open on it.");
            Ui.Line("  " + MouseHint());
        }
        Ui.Hint("Over USB:  adb reverse tcp:48651 tcp:48651  then connect the phone to 127.0.0.1");
        PrintHelp();
    }

    private static void PrintStatus(HostServer server)
    {
        Ui.Heading("Status");
        var s = server.ActiveSession;
        var addresses = Ui.LocalAddresses();
        var addrText = addresses.Count == 0 ? "no network connection" : string.Join(",  ", addresses);

        if (s == null)
        {
            Ui.Rows(
                ("Phone", "not connected — waiting…"),
                ("This PC", $"{server.Identity.HostName}  ({addrText})"),
                ("New pairings", server.Options.AllowPairing ? "allowed" : "blocked  (type  pairing on  to allow)"),
                ("Test cursor", _app.TestPatternRunning ? "armed" : "off"),
                ("USB", _app.Layout.Usb ? _app.Usb.Status : "off"),
                ("Bluetooth", _app.Layout.Bluetooth ? _app.Bluetooth.Status : "off"));
            return;
        }

        var d = s.DeviceInfo;
        var transport = s.PointerTransport == PointerTransport.Udp
            ? "fast (UDP)"
            : "reliable (TCP) — normal over USB; on Wi-Fi, check the firewall allows UDP 48652";
        var rows = new List<(string, string)>
        {
            ("Phone", $"● {s.DeviceName}  connected via {s.Transport}"),
            ("Latency", Ui.RttQuality(s.RttMillis)),
            ("Cursor link", transport),
        };
        if (d != null) rows.Add(("Phone screen", $"{d.WidthPx}×{d.HeightPx} px, {Rotation(d)}, {d.DensityDpi} dpi"));
        rows.Add(("Mouse", _capture == null ? "unavailable"
            : !_capture.Enabled ? "sharing off  (type  mouse on)"
            : _capture.IsCaptured ? "● on the phone"
            : _capture.Geometry == null ? "waiting for the phone's screen size…"
            : $"crosses at the {_layout.Edge.ToString().ToLowerInvariant()} edge"));
        rows.Add(("Mouse mode", _app.MouseMode));
        rows.Add(("Clipboard", _clipboard?.Enabled == true ? "shared both ways" : "off"));
        rows.Add(("This PC", $"{server.Identity.HostName}  ({addrText})"));
        rows.Add(("Test cursor", _app.TestPatternRunning ? $"running · {s.PointerMessagesSent:N0} updates sent" : "off  (type  t  to start)"));
        if (_verbose) rows.Add(("Session", $"{s.SessionId:x8} from {s.RemoteEndPoint.Describe()}"));
        Ui.Rows(rows.ToArray());
    }

    private static void PrintHelp()
    {
        Ui.Heading("Commands");
        Ui.Rows(
            ("s  status", "connection, latency and addresses"),
            ("y  layout", "where the phone sits; change with edge / monitor / speed"),
            ("m  mouse on|off", "share the mouse and keyboard with the phone"),
            ("   clip on|off", "share the clipboard"),
            ("t  test", "start/stop a moving test cursor on the phone"),
            ("p  phones", "list paired phones"),
            ("f  forget <n|all>", "un-pair a phone"),
            ("   pairing on|off", "allow or block new phones"),
            ("l  log", "show/hide detailed protocol log"),
            ("c  clear", "clear the screen"),
            ("q  quit", "stop the host"));
    }

    private static void UpdateTitle(HostServer server)
    {
        var s = server.ActiveSession;
        if (_pendingPairing is { IsPending: true } p)
            Ui.Title($"CursorBridge — pairing request from {p.DeviceName}");
        else if (_capture?.IsCaptured == true)
            Ui.Title("CursorBridge — mouse on the phone (Scroll Lock to return)");
        else if (s == null)
            Ui.Title("CursorBridge — waiting for phone");
        else
            Ui.Title($"CursorBridge — {s.DeviceName} · {(s.RttMillis > 0 ? $"{s.RttMillis:0} ms" : "connecting")}");
    }

    private static string Rotation(DeviceInfoMessage d) =>
        ((int)d.Rotation % 2 == 0 ? "portrait" : "landscape") + ((int)d.Rotation >= 2 ? " (flipped)" : "");
}

// Test circle sent to the phone for diagnostics
internal sealed class TestPattern : IDisposable
{
    public const int RateHz = 125;

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public volatile HostSession? Session;

    public TestPattern()
    {
        timeBeginPeriod(1);
        _loop = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000.0 / RateHz));
        var clock = Stopwatch.StartNew();
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                var s = Session;
                var d = s?.DeviceInfo;
                if (s == null || d == null) continue;
                var t = clock.Elapsed.TotalSeconds;
                var r = 0.35 * Math.Min(d.WidthPx, d.HeightPx);
                var x = (float)(d.WidthPx / 2.0 + r * Math.Cos(t * 2 * Math.PI / 3));
                var y = (float)(d.HeightPx / 2.0 + r * Math.Sin(t * 2 * Math.PI / 3));
                try
                {
                    await s.SendPointerAsync(x, y).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
        }
        timeEndPeriod(1);
        _cts.Dispose();
    }
}
