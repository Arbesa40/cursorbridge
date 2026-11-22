using System.Diagnostics;

namespace CursorBridge.Host;

// Sets up adb reverse forwarding for USB connections
internal sealed class UsbForwarder : IDisposable
{
    private readonly HashSet<string> _forwarded = new();
    private Timer? _timer;
    private string? _adb;

    public string? AdbPath => _adb;
    private int _busy;

    public bool Enabled { get; set; } = true;

    public string Status { get; private set; } = "off";

    public event Action<string>? Notice;

    public void Start()
    {
        _adb ??= FindAdb();
        if (_adb == null)
        {
            Status = "adb not found — install Android platform-tools to use USB";
            return;
        }
        Status = "waiting for a phone with USB debugging";
        _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));
    }

    private void Poll()
    {
        if (!Enabled || _adb == null || Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            var output = Run("devices") ?? "";
            var serials = output.Split('\n')
                .Select(l => l.Trim().Split('\t'))
                .Where(p => p.Length == 2 && p[1] == "device")
                .Select(p => p[0])
                .ToHashSet();
            _forwarded.IntersectWith(serials);
            foreach (var serial in serials.Where(s => !_forwarded.Contains(s)))
            {
                var result = Run($"-s {serial} reverse tcp:48651 tcp:48651");
                if (result != null)
                {
                    _forwarded.Add(serial);
                    Notice?.Invoke("USB phone detected — in the phone app, choose Connect over USB.");
                }
            }
            Status = _forwarded.Count == 0 ? "waiting for a phone with USB debugging" : $"ready for {_forwarded.Count} USB phone(s)";
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    public string? RunAdb(string args, int timeoutMs = 5000) => Run(args, timeoutMs);

    private string? Run(string args, int timeoutMs = 5000)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(_adb!, args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p == null) return null;
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try
                {
                    p.Kill();
                }
                catch (InvalidOperationException)
                {
                }
                return null;
            }
            return p.ExitCode == 0 ? output.Result : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    private static string? FindAdb()
    {
        var candidates = new List<string>();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(local, "Android", "Sdk", "platform-tools", "adb.exe"));
        foreach (var env in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var root = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrEmpty(root)) candidates.Add(Path.Combine(root, "platform-tools", "adb.exe"));
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!string.IsNullOrWhiteSpace(dir)) candidates.Add(Path.Combine(dir.Trim(), "adb.exe"));
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    public void Dispose() => _timer?.Dispose();
}
