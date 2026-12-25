using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle;

/// <summary>
/// What the firmware's Content Manager connection over Wi-Fi is doing, read from the bytes that pass through its
/// sockets: the protocol itself runs in libmtp (vs0:vsh/common/libmtp.suprx), on the emulated network. The steps are
/// text requests answered with a status code (SRCH3 looks for PCs, SHOWPIN and REGISTER pair, CONNECT and STANDBY
/// start the link), then the PC opens two PTP/IP connections to the console and sends MTP operations.
/// For the log and the F8 capture only: never an address, a device or PC name, an id or a pairing code.
/// </summary>
internal static class ContentManagerLink
{
    /// <summary>The name libmtp gives each of its sockets. A comparison by name because it is fixed by the firmware and is
    /// the only thing that tells them from the shell's other sockets (the Remote Play server's also listen).</summary>
    private const string SocketName = "net mtp socket";

    /// <summary>The PTP/IP packet types whose operation, response or event code is kept.</summary>
    private const uint CommandRequest = 6, CommandResponse = 7, InitCommandRequest = 1, Event = 8, Data = 10, Cancel = 11, LastData = 12;

    /// <summary>The event the console cancels one of its own requests with.</summary>
    private const ushort CancelTaskEvent = 0xC108;

    private const int FirstUnprivilegedPort = 1024;

    private enum LinkState
    {
        None,
        Searching,
        Connected,
        Disconnected,
    }

    private static readonly object s_lock = new();
    private static readonly ConditionalWeakTable<Socket, Tap> s_taps = new();
    private static LinkState s_state;
    private static int s_answers;
    private static string s_operation = "none";
    private static string s_code = "none";
    private static string? s_event;
    private static string? s_cancel;
    private static readonly ContentManagerCopy s_copy = new();
    private static string? s_cutOperation;
    private static bool s_answered = true;
    private static int s_searchPort;
    private static string? s_refusedPort;

    /// <summary>Whether a socket of the shell is one of libmtp's.</summary>
    public static bool Owns(string socketName) => socketName == SocketName;

    /// <summary>Whether the application on the display is one of the system software's (run from vs0:), as the Content
    /// Manager is: neither a game nor the home screen.</summary>
    public static bool SystemApplicationInFront(VitaSystem vita) => vita.Foreground is { IsShell: false, IsSystemProgram: true };

    /// <summary>context.txt's line: the connection's state, the last operation, the last code and, once there was one, the
    /// last event, the last cancel (by whom, and of which operation) and what is copied (its kind). A connection lost before an operation was
    /// answered says which one. The console asks the PC for a list or a file with an event (0xC105, 0xC107...), and the PC
    /// answers with operations: an event with nothing after it is a PC that did not answer.</summary>
    public static string ContextLine(bool realNetwork)
    {
        lock (s_lock)
        {
            string state = s_state switch
            {
                LinkState.Searching => s_answers == 0 ? "searching, no PC answered" : "searching, PCs answered",
                LinkState.Connected => "connected",
                LinkState.Disconnected => s_cutOperation == null ? "disconnected" : $"disconnected in the middle of {s_cutOperation}",
                _ => realNetwork ? "no PC" : "no PC (the network is off: --net=real turns it on)",
            };
            return $"content manager: {state}; last operation {s_operation}, last code {s_code}{(s_event == null ? "" : $", last event {s_event}")}{s_cancel}{s_copy.Describe()}";
        }
    }

    /// <summary>Back to "no PC" (a new session, or a test).</summary>
    public static void Reset()
    {
        lock (s_lock)
        {
            s_state = LinkState.None;
            s_answers = 0;
            s_operation = "none";
            s_code = "none";
            s_event = null;
            s_cancel = null;
            s_cutOperation = null;
            s_answered = true;
            s_copy.Reset();
            s_searchPort = 0;
            s_refusedPort = null;
        }
    }

    /// <summary>The console looked for PCs on <paramref name="port"/>.</summary>
    public static void Searched(int port)
    {
        lock (s_lock)
        {
            s_searchPort = port;
        }
    }

    /// <summary>The host refused the port the console opens for the PC's two connections.</summary>
    public static void PortRefused(int port, SocketError error)
    {
        lock (s_lock)
        {
            s_refusedPort = $"; port {port} refused by this computer ({error}: in use, reserved or not permitted; see the log)";
        }

        string advice = error == SocketError.AccessDenied && port < FirstUnprivilegedPort
            ? $". On Linux a port below {FirstUnprivilegedPort} needs a permission: sudo sysctl net.ipv4.ip_unprivileged_port_start={port}. On Windows another program holds it, or the system reserves it"
            : "";
        Log.WarnOnce($"content-manager-port-{port}-{error}", $"content manager: this computer refused port {port} ({error}): no PC can connect to the console{advice}");
    }

    /// <summary>A port of the console opened.</summary>
    public static void PortOpened()
    {
        lock (s_lock)
        {
            s_refusedPort = null;
        }
    }

    /// <summary>What keeps a PC from connecting, for the F8 capture ("" when nothing is known): a search nobody has answered
    /// yet, with whether a program of this computer listens on its port (only the port is compared, nothing else is
    /// told), and a refused port.</summary>
    public static string Problems()
    {
        int port;
        string? refused;
        lock (s_lock)
        {
            port = s_state == LinkState.Searching && s_answers == 0 ? s_searchPort : 0;
            refused = s_refusedPort;
        }

        return (port == 0 ? "" : "; search: " + DescribeListener(port)) + refused;
    }

    private static string DescribeListener(int port)
    {
        try
        {
            foreach (IPEndPoint listener in IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners())
            {
                if (listener.Port == port)
                {
                    return $"a program of this computer listens on port {port} and has not answered";
                }
            }

            return $"no program of this computer listens on port {port}";
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or IOException)
        {
            return $"nobody answered on port {port}";
        }
    }

    /// <summary>The PC opened a connection to the console's PTP/IP port.</summary>
    public static void Accepted(Socket socket)
    {
        s_taps.GetOrCreateValue(socket).PtpIp = true;
    }

    /// <summary>Bytes the console sends.</summary>
    public static void Sent(Socket socket, ReadOnlySpan<byte> data)
    {
        Tap tap = s_taps.GetOrCreateValue(socket);
        lock (s_lock)
        {
            if (tap.PtpIp)
            {
                tap.Outgoing.Feed(data, Packet);
                return;
            }

            int space = data.IndexOf((byte)' ');
            if (space is < 1 or > 16)
            {
                return;
            }

            s_operation = Encoding.ASCII.GetString(data[..space]);
            if (socket.SocketType == SocketType.Dgram)
            {
                Enter(LinkState.Searching);
            }
        }
    }

    /// <summary>Bytes the console received.</summary>
    public static void Received(Socket socket, ReadOnlySpan<byte> data)
    {
        Tap tap = s_taps.GetOrCreateValue(socket);
        lock (s_lock)
        {
            if (tap.PtpIp)
            {
                tap.Incoming.Feed(data, Packet);
                return;
            }

            ReadOnlySpan<byte> protocol = "HTTP/1.1 "u8;
            if (!data.StartsWith(protocol) || data.Length < protocol.Length + 3
                || !int.TryParse(data.Slice(protocol.Length, 3), NumberStyles.None, CultureInfo.InvariantCulture, out int status))
            {
                return;
            }

            s_code = status.ToString(CultureInfo.InvariantCulture);
            if (socket.SocketType == SocketType.Dgram)
            {
                s_answers++;
                return;
            }

            Log.Info($"content manager: {s_operation} answered {s_code}");
        }
    }

    /// <summary>One of libmtp's sockets closed, here or at the PC.</summary>
    public static void Closed(Socket socket)
    {
        if (!s_taps.TryGetValue(socket, out Tap? tap))
        {
            return;
        }

        lock (s_lock)
        {
            if (tap.Closed)
            {
                return;
            }

            tap.Closed = true;
            if (tap.PtpIp && s_state == LinkState.Connected)
            {
                s_cutOperation = s_answered ? null : s_operation;
                Enter(LinkState.Disconnected);
            }
            else if (socket.SocketType == SocketType.Dgram && s_state == LinkState.Searching)
            {
                Enter(LinkState.None);
            }
        }
    }

    /// <summary>A packet that went through whole. <paramref name="start"/>: its first bytes, header included (at most
    /// <see cref="PacketReader.KeptSize"/>).</summary>
    internal static void Packet(uint type, ReadOnlySpan<byte> start)
    {
        // a request has the data phase before its code; then both have the transaction and the parameters
        int codeOffset = type == CommandRequest ? HeaderSize + 4 : HeaderSize;
        ushort code = start.Length >= codeOffset + 2 ? BinaryPrimitives.ReadUInt16LittleEndian(start[codeOffset..]) : (ushort)0;
        int parameters = codeOffset + 6;
        switch (type)
        {
            case InitCommandRequest:
                s_cancel = null;
                s_cutOperation = null;
                s_answered = true;
                s_copy.Reset();
                Enter(LinkState.Connected);
                break;
            case CommandRequest:
                s_operation = $"MTP 0x{code:X4}";
                s_answered = false;
                s_copy.Request(code, Parameter(start, parameters), Parameter(start, parameters + 4), Parameter(start, parameters + 8));
                break;
            case Data or LastData:
                s_copy.Data(start[Math.Min(start.Length, HeaderSize + 4)..]);
                break;
            case CommandResponse:
                s_code = $"0x{code:X4}";
                s_answered = true;
                s_copy.Response(Parameter(start, parameters + 8));
                break;
            case Event:
                s_event = $"0x{code:X4}";
                // the console asks the PC for a list or a file with an event: the log tells each one, as F8 shows it
                Log.Info($"content manager: event 0x{code:X4} (parameter 0x{Parameter(start, parameters):X})");
                s_copy.Event(code, Parameter(start, parameters + 4));
                if (code == CancelTaskEvent)
                {
                    s_cancel = $", last cancel by the console ({s_operation})";
                    Log.Info($"content manager: the console cancelled {s_operation}");
                }

                break;
            case Cancel:
                s_cancel = $", last cancel by the PC ({s_operation})";
                Log.Info($"content manager: the PC cancelled {s_operation}");
                break;
        }
    }

    /// <summary>A 32-bit parameter of a packet; 0 when it has none there.</summary>
    private static uint Parameter(ReadOnlySpan<byte> start, int offset) =>
        start.Length >= offset + 4 ? BinaryPrimitives.ReadUInt32LittleEndian(start[offset..]) : 0;

    private static void Enter(LinkState state)
    {
        if (s_state == state)
        {
            return;
        }

        s_state = state;
        Log.Info(state == LinkState.None ? "content manager: search ended" : $"content manager: {state.ToString().ToLowerInvariant()}");
    }

    private sealed class Tap
    {
        public readonly PacketReader Incoming = new(), Outgoing = new();
        public bool PtpIp, Closed;
    }

    private const int HeaderSize = 8;

    private delegate void PacketHandler(uint type, ReadOnlySpan<byte> start);

    /// <summary>Follows a PTP/IP stream cut anywhere: each packet is its length (header included), its type and its
    /// content, of which only the start is kept.</summary>
    private sealed class PacketReader
    {
        /// <summary>Enough for a file's description with a short name and for the handles of a folder of 120 entries.</summary>
        public const int KeptSize = 512;

        private readonly byte[] _start = new byte[KeptSize];
        private uint _read;

        public void Feed(ReadOnlySpan<byte> data, PacketHandler packet)
        {
            while (data.Length > 0)
            {
                if (_read < HeaderSize)
                {
                    _start[_read++] = data[0];
                    data = data[1..];
                    if (_read < HeaderSize)
                    {
                        continue;
                    }
                }

                uint length = Math.Max(BinaryPrimitives.ReadUInt32LittleEndian(_start), HeaderSize);
                int taken = (int)Math.Min(length - _read, (uint)data.Length);
                int kept = Math.Min(taken, Math.Max(0, KeptSize - (int)Math.Min(_read, KeptSize)));
                data[..kept].CopyTo(_start.AsSpan((int)Math.Min(_read, KeptSize)));
                _read += (uint)taken;
                data = data[taken..];
                if (_read < length)
                {
                    continue;
                }

                uint type = BinaryPrimitives.ReadUInt32LittleEndian(_start.AsSpan(4));
                packet(type, _start.AsSpan(0, (int)Math.Min(length, KeptSize)));
                _read = 0;
            }
        }
    }
}
