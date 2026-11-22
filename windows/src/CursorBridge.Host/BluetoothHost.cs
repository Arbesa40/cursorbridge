using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using CursorBridge.Core;

namespace CursorBridge.Host;

// Bluetooth RFCOMM listener published through SDP
internal sealed class BluetoothHost : IDisposable
{
    public static readonly Guid ServiceId = new("a7f3c1e2-5b84-4d1f-9c6e-3e2b9d0f4a15");

    private IntPtr _listener = Bt.InvalidSocket;
    private Thread? _acceptThread;
    private readonly List<IntPtr> _allocations = new();
    private Bt.WSAQUERYSET _query;
    private bool _registered;
    private volatile bool _stopping;

    public string Status { get; private set; } = "off";

    public bool IsRunning => _listener != Bt.InvalidSocket && !_stopping;

    public bool Start(HostServer server, Action<string> log)
    {
        if (IsRunning) return true;
        _stopping = false;
        try
        {
            var data = new byte[512];
            Bt.WSAStartup(0x0202, data);
            var s = Bt.socket(Bt.AF_BTH, Bt.SOCK_STREAM, Bt.BTHPROTO_RFCOMM);
            if (s == Bt.InvalidSocket)
            {
                var err = Bt.WSAGetLastError();
                Status = err is 10047 or 10050 or 10044 ? "no Bluetooth adapter found (or Bluetooth is off)" : $"unavailable (error {err})";
                return false;
            }
            var addr = Bt.SockAddr(0, Guid.Empty, Bt.BT_PORT_ANY);
            if (Bt.bind(s, addr, addr.Length) != 0 || Bt.listen(s, 2) != 0)
            {
                Status = $"could not listen (error {Bt.WSAGetLastError()}). Is Bluetooth turned on?";
                Bt.closesocket(s);
                return false;
            }
            var local = new byte[Bt.SockAddrLength];
            var len = local.Length;
            Bt.getsockname(s, local, ref len);
            var channel = (int)BinaryPrimitives.ReadUInt32LittleEndian(local.AsSpan(26));
            _listener = s;
            if (!Register(channel))
            {
                Status = $"listening on channel {channel}, but the service could not be published (error {Bt.WSAGetLastError()})";
            }
            else
            {
                Status = $"ready (RFCOMM channel {channel})";
            }
            _acceptThread = new Thread(() => AcceptLoop(server, log)) { IsBackground = true, Name = "cb-bluetooth" };
            _acceptThread.Start();
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            Status = "unavailable on this PC";
            return false;
        }
    }

    private void AcceptLoop(HostServer server, Action<string> log)
    {
        while (!_stopping)
        {
            var remote = new byte[Bt.SockAddrLength];
            var len = remote.Length;
            var client = Bt.accept(_listener, remote, ref len);
            if (client == Bt.InvalidSocket)
            {
                if (_stopping) return;
                Thread.Sleep(200);
                continue;
            }
            var address = BinaryPrimitives.ReadUInt64LittleEndian(remote.AsSpan(2));
            var stream = new RfcommStream(client);
            log($"Bluetooth connection from {address:X12}");
            _ = server.ServeExternalAsync(stream, new NamedEndPoint($"bluetooth:{address:X12}"), "Bluetooth", stream);
        }
    }

    private bool Register(int channel)
    {
        var sockaddr = Bt.SockAddr(0, Guid.Empty, (uint)channel);
        var local = Alloc(sockaddr.Length);
        Marshal.Copy(sockaddr, 0, local, sockaddr.Length);
        var remote = Alloc(sockaddr.Length);
        Marshal.Copy(Bt.SockAddr(0, Guid.Empty, 0), 0, remote, sockaddr.Length);

        var csaddr = new Bt.CSADDR_INFO
        {
            LocalAddr = new Bt.SOCKET_ADDRESS { lpSockaddr = local, iSockaddrLength = sockaddr.Length },
            RemoteAddr = new Bt.SOCKET_ADDRESS { lpSockaddr = remote, iSockaddrLength = sockaddr.Length },
            iSocketType = Bt.SOCK_STREAM,
            iProtocol = Bt.BTHPROTO_RFCOMM,
        };
        var csaddrMem = Alloc(Marshal.SizeOf<Bt.CSADDR_INFO>());
        Marshal.StructureToPtr(csaddr, csaddrMem, false);

        var guidMem = Alloc(16);
        Marshal.Copy(ServiceId.ToByteArray(), 0, guidMem, 16);

        _query = new Bt.WSAQUERYSET
        {
            dwSize = Marshal.SizeOf<Bt.WSAQUERYSET>(),
            lpszServiceInstanceName = "CursorBridge",
            lpszComment = "CursorBridge mouse, keyboard and clipboard sharing",
            lpServiceClassId = guidMem,
            dwNameSpace = Bt.NS_BTH,
            dwNumberOfCsAddrs = 1,
            lpcsaBuffer = csaddrMem,
        };
        _registered = Bt.WSASetServiceW(ref _query, Bt.RNRSERVICE_REGISTER, 0) == 0;
        return _registered;
    }

    private IntPtr Alloc(int size)
    {
        var p = Marshal.AllocHGlobal(size);
        _allocations.Add(p);
        return p;
    }

    public void Dispose()
    {
        _stopping = true;
        if (_registered)
        {
            Bt.WSASetServiceW(ref _query, Bt.RNRSERVICE_DELETE, 0);
            _registered = false;
        }
        if (_listener != Bt.InvalidSocket)
        {
            Bt.closesocket(_listener);
            _listener = Bt.InvalidSocket;
        }
        _acceptThread?.Join(TimeSpan.FromSeconds(1));
        foreach (var p in _allocations) Marshal.FreeHGlobal(p);
        _allocations.Clear();
        Status = "off";
    }
}

internal sealed class NamedEndPoint(string name) : EndPoint
{
    public override string ToString() => name;
}

internal sealed class RfcommStream(IntPtr socket) : Stream
{
    private IntPtr _socket = socket;
    private readonly object _closeLock = new();

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0) return 0;
        var target = offset == 0 ? buffer : new byte[count];
        var n = Bt.recv(_socket, target, count, 0);
        if (n < 0) throw new IOException($"Bluetooth read failed (error {Bt.WSAGetLastError()})");
        if (!ReferenceEquals(target, buffer)) Buffer.BlockCopy(target, 0, buffer, offset, n);
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        Task.Run(() => Read(buffer, offset, count), CancellationToken.None).WaitAsync(ct);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var tmp = new byte[buffer.Length];
        var n = await ReadAsync(tmp, 0, tmp.Length, ct).ConfigureAwait(false);
        tmp.AsSpan(0, n).CopyTo(buffer.Span);
        return n;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        var data = offset == 0 && count == buffer.Length ? buffer : buffer.AsSpan(offset, count).ToArray();
        var sent = 0;
        while (sent < data.Length)
        {
            var chunk = sent == 0 ? data : data.AsSpan(sent).ToArray();
            var n = Bt.send(_socket, chunk, chunk.Length, 0);
            if (n <= 0) throw new IOException($"Bluetooth write failed (error {Bt.WSAGetLastError()})");
            sent += n;
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        Write(buffer, offset, count);
        return Task.CompletedTask;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        var data = buffer.ToArray();
        Write(data, 0, data.Length);
        return ValueTask.CompletedTask;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        lock (_closeLock)
        {
            if (_socket != Bt.InvalidSocket)
            {
                Bt.closesocket(_socket);
                _socket = Bt.InvalidSocket;
            }
        }
        base.Dispose(disposing);
    }
}

// Winsock Bluetooth declarations
internal static class Bt
{
    public const int AF_BTH = 32;
    public const int SOCK_STREAM = 1;
    public const int BTHPROTO_RFCOMM = 3;
    public const uint BT_PORT_ANY = 0xFFFFFFFF;
    public const int NS_BTH = 16;
    public const int RNRSERVICE_REGISTER = 0;
    public const int RNRSERVICE_DELETE = 2;
    public const int SockAddrLength = 30;
    public static readonly IntPtr InvalidSocket = new(-1);

    public static byte[] SockAddr(ulong address, Guid service, uint port)
    {
        var b = new byte[SockAddrLength];
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0), AF_BTH);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(2), address);
        service.ToByteArray().CopyTo(b, 10);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(26), port);
        return b;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SOCKET_ADDRESS
    {
        public IntPtr lpSockaddr;
        public int iSockaddrLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CSADDR_INFO
    {
        public SOCKET_ADDRESS LocalAddr;
        public SOCKET_ADDRESS RemoteAddr;
        public int iSocketType;
        public int iProtocol;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WSAQUERYSET
    {
        public int dwSize;
        public string? lpszServiceInstanceName;
        public IntPtr lpServiceClassId;
        public IntPtr lpVersion;
        public string? lpszComment;
        public int dwNameSpace;
        public IntPtr lpNSProviderId;
        public string? lpszContext;
        public int dwNumberOfProtocols;
        public IntPtr lpafpProtocols;
        public string? lpszQueryString;
        public int dwNumberOfCsAddrs;
        public IntPtr lpcsaBuffer;
        public int dwOutputFlags;
        public IntPtr lpBlob;
    }

    [DllImport("ws2_32.dll")]
    public static extern int WSAStartup(ushort wVersionRequested, byte[] lpWSAData);

    [DllImport("ws2_32.dll")]
    public static extern int WSAGetLastError();

    [DllImport("ws2_32.dll", SetLastError = true)]
    public static extern IntPtr socket(int af, int type, int protocol);

    [DllImport("ws2_32.dll", SetLastError = true)]
    public static extern int bind(IntPtr s, byte[] name, int namelen);

    [DllImport("ws2_32.dll", SetLastError = true)]
    public static extern int listen(IntPtr s, int backlog);

    [DllImport("ws2_32.dll", SetLastError = true)]
    public static extern IntPtr accept(IntPtr s, byte[] addr, ref int addrlen);

    [DllImport("ws2_32.dll", SetLastError = true)]
    public static extern int getsockname(IntPtr s, byte[] name, ref int namelen);

    [DllImport("ws2_32.dll", SetLastError = true)]
    public static extern int recv(IntPtr s, byte[] buf, int len, int flags);

    [DllImport("ws2_32.dll", SetLastError = true)]
    public static extern int send(IntPtr s, byte[] buf, int len, int flags);

    [DllImport("ws2_32.dll")]
    public static extern int closesocket(IntPtr s);

    [DllImport("ws2_32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int WSASetServiceW(ref WSAQUERYSET lpqsRegInfo, int essoperation, int dwControlFlags);
}
