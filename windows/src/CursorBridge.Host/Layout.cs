using System.Text.Json;
using System.Text.Json.Serialization;
using CursorBridge.Protocol;

namespace CursorBridge.Host;

public enum Edge { Left, Right, Top, Bottom }

// One monitor in physical pixels
internal sealed record MonitorDesc(int Index, string Device, Native.RECT Bounds, int Dpi, bool Primary)
{
    public string Label => $"Monitor {Index}{(Primary ? " (main)" : "")}  {Bounds.Width}×{Bounds.Height}";
}

// Enumerates monitors
internal static class Monitors
{
    public static IReadOnlyList<MonitorDesc> All()
    {
        var list = new List<(IntPtr Handle, Native.MONITORINFOEX Info)>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr hdc, ref Native.RECT rect, IntPtr data) =>
        {
            var mi = new Native.MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFOEX>(), szDevice = "" };
            if (Native.GetMonitorInfoW(h, ref mi)) list.Add((h, mi));
            return true;
        }, IntPtr.Zero);

        var ordered = list.OrderBy(m => m.Info.rcMonitor.Left).ThenBy(m => m.Info.rcMonitor.Top).ToList();
        var result = new List<MonitorDesc>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var (h, mi) = ordered[i];
            var dpi = 96;
            try
            {
                if (Native.GetDpiForMonitor(h, Native.MDT_EFFECTIVE_DPI, out var dx, out _) == 0 && dx > 0) dpi = (int)dx;
            }
            catch (DllNotFoundException)
            {
            }
            catch (EntryPointNotFoundException)
            {
            }
            result.Add(new MonitorDesc(i + 1, mi.szDevice, mi.rcMonitor, dpi, (mi.dwFlags & Native.MONITORINFOF_PRIMARY) != 0));
        }
        return result;
    }

    public static bool HasNeighbour(IReadOnlyList<MonitorDesc> all, MonitorDesc m, Edge edge) => all.Any(o =>
        o != m && edge switch
        {
            Edge.Right => o.Bounds.Left == m.Bounds.Right && Overlaps(o.Bounds.Top, o.Bounds.Bottom, m.Bounds.Top, m.Bounds.Bottom),
            Edge.Left => o.Bounds.Right == m.Bounds.Left && Overlaps(o.Bounds.Top, o.Bounds.Bottom, m.Bounds.Top, m.Bounds.Bottom),
            Edge.Bottom => o.Bounds.Top == m.Bounds.Bottom && Overlaps(o.Bounds.Left, o.Bounds.Right, m.Bounds.Left, m.Bounds.Right),
            _ => o.Bounds.Bottom == m.Bounds.Top && Overlaps(o.Bounds.Left, o.Bounds.Right, m.Bounds.Left, m.Bounds.Right),
        });

    private static bool Overlaps(int a0, int a1, int b0, int b1) => a0 < b1 && b0 < a1;
}

// User arrangement saved to layout json
internal sealed class LayoutSettings
{
    [JsonPropertyName("monitor")] public string? MonitorDevice { get; set; }
    [JsonPropertyName("edge")] [JsonConverter(typeof(JsonStringEnumConverter))] public Edge Edge { get; set; } = Edge.Right;
    [JsonPropertyName("speed")] public double Speed { get; set; } = 1.0;
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("clipboard")] public bool Clipboard { get; set; } = true;
    [JsonPropertyName("usb")] public bool Usb { get; set; } = true;
    [JsonPropertyName("bluetooth")] public bool Bluetooth { get; set; } = true;
    [JsonPropertyName("direct")] public bool Direct { get; set; } = true;

    private static string PathIn(string dataDir) => Path.Combine(dataDir, "layout.json");

    public static LayoutSettings Load(string dataDir)
    {
        try
        {
            var path = PathIn(dataDir);
            if (File.Exists(path)) return JsonSerializer.Deserialize<LayoutSettings>(File.ReadAllText(path)) ?? Defaults();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return Defaults();
    }

    private static LayoutSettings Defaults()
    {
        var rightmost = Monitors.All().OrderByDescending(m => m.Bounds.Right).FirstOrDefault();
        return new LayoutSettings { MonitorDevice = rightmost?.Device, Edge = Edge.Right };
    }

    public void Save(string dataDir)
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            File.WriteAllText(PathIn(dataDir), JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    public MonitorDesc? ResolveMonitor(IReadOnlyList<MonitorDesc> all) =>
        all.FirstOrDefault(m => m.Device == MonitorDevice) ?? all.FirstOrDefault(m => m.Primary) ?? all.FirstOrDefault();
}

// Edge crossing geometry between one monitor and the phone
internal sealed class Geometry
{
    public Geometry(MonitorDesc monitor, Edge edge, int phoneWidthPx, int phoneHeightPx, int phoneDpi, double speed)
    {
        Monitor = monitor;
        Edge = edge;
        PhoneWidth = Math.Max(1, phoneWidthPx);
        PhoneHeight = Math.Max(1, phoneHeightPx);
        Gain = Math.Clamp((double)Math.Max(phoneDpi, 72) / Math.Max(monitor.Dpi, 72) * speed, 0.1, 20);
    }

    public MonitorDesc Monitor { get; }
    public Edge Edge { get; }
    public int PhoneWidth { get; }
    public int PhoneHeight { get; }
    public double Gain { get; }

    private Native.RECT M => Monitor.Bounds;

    public static Geometry? From(LayoutSettings settings, DeviceInfoMessage? phone)
    {
        if (phone == null || phone.WidthPx <= 0 || phone.HeightPx <= 0) return null;
        var monitor = settings.ResolveMonitor(Monitors.All());
        return monitor == null ? null : new Geometry(monitor, settings.Edge, phone.WidthPx, phone.HeightPx, phone.DensityDpi, settings.Speed);
    }

    public bool TryEnter(Native.POINT prev, Native.POINT cur, out double x, out double y)
    {
        x = y = 0;
        bool reached;
        switch (Edge)
        {
            case Edge.Right:
                reached = InRange(cur.Y, M.Top, M.Bottom) && prev.X >= M.Left && prev.X < M.Right - 1 && cur.X >= M.Right - 1;
                x = 0;
                y = Map(cur.Y, M.Top, M.Height, PhoneHeight);
                break;
            case Edge.Left:
                reached = InRange(cur.Y, M.Top, M.Bottom) && prev.X < M.Right && prev.X > M.Left && cur.X <= M.Left;
                x = PhoneWidth - 1;
                y = Map(cur.Y, M.Top, M.Height, PhoneHeight);
                break;
            case Edge.Bottom:
                reached = InRange(cur.X, M.Left, M.Right) && prev.Y >= M.Top && prev.Y < M.Bottom - 1 && cur.Y >= M.Bottom - 1;
                x = Map(cur.X, M.Left, M.Width, PhoneWidth);
                y = 0;
                break;
            default:
                reached = InRange(cur.X, M.Left, M.Right) && prev.Y < M.Bottom && prev.Y > M.Top && cur.Y <= M.Top;
                x = Map(cur.X, M.Left, M.Width, PhoneWidth);
                y = PhoneHeight - 1;
                break;
        }
        return reached;
    }

    public bool IsExit(double x, double y) => Edge switch
    {
        Edge.Right => x < 0,
        Edge.Left => x > PhoneWidth - 1,
        Edge.Bottom => y < 0,
        _ => y > PhoneHeight - 1,
    };

    public (double X, double Y) Clamp(double x, double y)
    {
        var maxX = PhoneWidth - 1.0;
        var maxY = PhoneHeight - 1.0;
        return Edge switch
        {
            Edge.Right => (Math.Min(x, maxX), Math.Clamp(y, 0, maxY)),
            Edge.Left => (Math.Max(x, 0), Math.Clamp(y, 0, maxY)),
            Edge.Bottom => (Math.Clamp(x, 0, maxX), Math.Min(y, maxY)),
            _ => (Math.Clamp(x, 0, maxX), Math.Max(y, 0)),
        };
    }

    public Native.POINT ReturnPoint(double x, double y) => Edge switch
    {
        Edge.Right => new Native.POINT { X = M.Right - 2, Y = Unmap(y, PhoneHeight, M.Top, M.Height) },
        Edge.Left => new Native.POINT { X = M.Left + 1, Y = Unmap(y, PhoneHeight, M.Top, M.Height) },
        Edge.Bottom => new Native.POINT { X = Unmap(x, PhoneWidth, M.Left, M.Width), Y = M.Bottom - 2 },
        _ => new Native.POINT { X = Unmap(x, PhoneWidth, M.Left, M.Width), Y = M.Top + 1 },
    };

    public Native.POINT ParkingPointNear(Native.POINT exit)
    {
        var inset = Math.Max(40, Math.Min(200, Math.Min(M.Width, M.Height) / 4));
        var x = Math.Clamp(exit.X, M.Left + inset, M.Right - 1 - inset);
        var y = Math.Clamp(exit.Y, M.Top + inset, M.Bottom - 1 - inset);
        return Edge switch
        {
            Edge.Right => new Native.POINT { X = M.Right - 1 - inset, Y = y },
            Edge.Left => new Native.POINT { X = M.Left + inset, Y = y },
            Edge.Bottom => new Native.POINT { X = x, Y = M.Bottom - 1 - inset },
            _ => new Native.POINT { X = x, Y = M.Top + inset },
        };
    }

    private static bool InRange(int v, int lo, int hiExclusive) => v >= lo && v < hiExclusive;

    private static double Map(int v, int origin, int length, int target) =>
        Math.Clamp((v - origin) / (double)Math.Max(1, length) * target, 0, target - 1);

    private static int Unmap(double v, int source, int origin, int length) =>
        Math.Clamp(origin + (int)Math.Round(v / Math.Max(1, source) * length), origin, origin + length - 1);
}
