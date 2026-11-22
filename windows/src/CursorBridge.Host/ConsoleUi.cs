using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace CursorBridge.Host;

// Console output helpers
internal static class Ui
{
    private static readonly object Lock = new();

    public static void Line(string text = "") => Write(text, null);
    public static void Dim(string text) => Write(text, ConsoleColor.DarkGray);
    public static void Ok(string text) => Write("  ✓ " + text, ConsoleColor.Green);
    public static void Warn(string text) => Write("  ! " + text, ConsoleColor.Yellow);
    public static void Error(string text) => Write("  ✗ " + text, ConsoleColor.Red);
    public static void Info(string text) => Write("  • " + text, null);
    public static void Accent(string text) => Write(text, ConsoleColor.Cyan);
    public static void Hint(string text) => Write("    " + text, ConsoleColor.DarkGray);

    public static void Heading(string text)
    {
        lock (Lock)
        {
            Console.WriteLine();
            WriteColored(text, ConsoleColor.Cyan);
            WriteColored(new string('─', Math.Max(text.Length, 8)), ConsoleColor.DarkCyan);
        }
    }

    public static void Rows(params (string Label, string Value)[] rows)
    {
        var width = rows.Max(r => r.Label.Length) + 2;
        lock (Lock)
        {
            foreach (var (label, value) in rows)
            {
                var old = Console.ForegroundColor;
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.Write("  " + label.PadRight(width));
                Console.ForegroundColor = old;
                Console.WriteLine(value);
            }
        }
    }

    public static void Box(ConsoleColor color, params string[] lines)
    {
        var width = Math.Max(lines.Max(l => l.Length) + 4, 44);
        lock (Lock)
        {
            Console.WriteLine();
            WriteColored("  ┌" + new string('─', width) + "┐", color);
            foreach (var l in lines) WriteColored("  │  " + l.PadRight(width - 2) + "│", color);
            WriteColored("  └" + new string('─', width) + "┘", color);
        }
    }

    public static void Prompt()
    {
        lock (Lock)
        {
            var old = Console.ForegroundColor;
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.Write("> ");
            Console.ForegroundColor = old;
        }
    }

    public static bool Confirm(string question)
    {
        lock (Lock)
        {
            var old = Console.ForegroundColor;
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.Write($"  {question} [y/N] ");
            Console.ForegroundColor = old;
        }
        var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
        return answer is "y" or "yes";
    }

    public static void Title(string text)
    {
        try
        {
            Console.Title = text;
        }
        catch (IOException)
        {
        }
    }

    private static void Write(string text, ConsoleColor? color)
    {
        lock (Lock)
        {
            if (color is { } c) WriteColored(text, c);
            else Console.WriteLine(text);
        }
    }

    private static void WriteColored(string text, ConsoleColor color)
    {
        var old = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.WriteLine(text);
        Console.ForegroundColor = old;
    }

    public static IReadOnlyList<string> LocalAddresses()
    {
        try
        {
            var up = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                            && n.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel)
                .ToList();
            var physical = up.Where(n => !IsVirtual(n)).ToList();
            return Ipv4(physical.Count > 0 ? physical : up);
        }
        catch (NetworkInformationException)
        {
            return Array.Empty<string>();
        }
    }

    private static bool IsVirtual(NetworkInterface n)
    {
        var text = (n.Name + " " + n.Description).ToLowerInvariant();
        return text.Contains("vethernet") || text.Contains("hyper-v") || text.Contains("virtual") || text.Contains("vmware") ||
               text.Contains("wsl") || text.Contains("vpn") || text.Contains("tap-") || text.Contains("wireguard");
    }

    private static List<string> Ipv4(IEnumerable<NetworkInterface> adapters) => adapters
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
        .Select(a => a.Address.ToString())
        .Where(a => !a.StartsWith("169.254.", StringComparison.Ordinal))
        .Distinct()
        .ToList();

    public static string Ago(DateTimeOffset when)
    {
        var d = DateTimeOffset.Now - when;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours} h ago";
        if (d.TotalDays < 30) return $"{(int)d.TotalDays} days ago";
        return when.LocalDateTime.ToString("d MMM yyyy");
    }

    public static string RttQuality(double ms) => ms switch
    {
        <= 0 => "measuring…",
        < 10 => $"{ms:0.0} ms (excellent)",
        < 25 => $"{ms:0.0} ms (good)",
        < 60 => $"{ms:0.0} ms (fair — try 5 GHz Wi-Fi or USB)",
        _ => $"{ms:0.0} ms (poor — try 5 GHz Wi-Fi or USB)",
    };
}
