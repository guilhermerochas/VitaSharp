using System.Net;
using System.Text;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Two emulator instances in one process on the ad hoc medium (UDP on loopback): as on FW 3.74, the game opens the
/// network check dialog in a PSP ad hoc mode with a group name: one instance creates the group (its IBSS, SSID from the
/// ad hoc id and the name), the other joins it once its beacon is heard; then each sees the other in
/// sceNetAdhocctlGetPeerList and PDP datagrams go both ways (sender MAC and port, data; a small buffer gets
/// NOT_ENOUGH_SPACE and the size). Before, the dialog canceled and nothing ever arrived. PTP over the same medium: a
/// connect (sent before the peer listens) is accepted, the stream goes both ways in order with the window of the
/// peer's buffer, a flush waits for the acknowledgement, the poll reports ACCEPT/CONNECT/RECV/SEND/DISCONNECT and a
/// close reaches the peer as DISCONNECTED; before, a connect never found the other side.
/// </summary>
[Collection("guest")]
public sealed class AdhocLanTests : IDisposable
{
    private const int NotEnoughSpace = unchecked((int)0x80410706), WouldBlock = unchecked((int)0x80410709),
        Disconnected = unchecked((int)0x8041070C);
    private const int PollSend = 0x1, PollRecv = 0x2, PollConnect = 0x4, PollAccept = 0x8, PollDisconnect = 0x800;
    private const ushort PtpPort = 0x30A;
    private const int ModePspAdhocCreate = 6, ModePspAdhocJoin = 7;
    private const ushort Port = 0x309;

    private readonly HleHarness _creator;
    private readonly HleHarness _joiner;
    private readonly UdpAdhocMedium _creatorMedium = new(AdhocMedium.RandomMac(), "creator", port: 0, multicast: false);
    private readonly UdpAdhocMedium _joinerMedium;

    /// <summary>The joiner's own socket (what it sends from): a test can make it lose datagrams.</summary>
    private readonly LossyLink _joinerLink = new(SocketAdhocLink.Own(multicast: false));

    /// <summary>An <see cref="IAdhocLink"/> that sends through a host socket but drops the datagrams
    /// <see cref="Drop"/> picks (a frame lost on the air).</summary>
    private sealed class LossyLink(IAdhocLink inner) : IAdhocLink
    {
        public volatile Func<byte[], bool>? Drop;
        public int Dropped;

        public int LocalPort => inner.LocalPort;

        public ValueTask<AdhocDatagram> ReceiveAsync(Memory<byte> buffer, CancellationToken cancel)
        {
            return inner.ReceiveAsync(buffer, cancel);
        }

        public void SendTo(byte[] datagram, IPEndPoint target)
        {
            if (Drop?.Invoke(datagram) == true)
            {
                Interlocked.Increment(ref Dropped);
                return;
            }

            inner.SendTo(datagram, target);
        }

        public void Dispose()
        {
            inner.Dispose();
        }
    }

    /// <summary>Whether <paramref name="datagram"/> carries a PTP data frame (kind 3 of pspnet_adhoc's EtherType).</summary>
    private static bool IsPtpData(byte[] datagram)
    {
        return AdhocWire.TryParse(datagram, out AdhocWire.Parsed packet) && !packet.IsBeacon
            && packet.EtherType == NetAdhoc.PspAdhocEtherType && packet.Payload.Length > 0 && packet.Payload[0] == 3;
    }

    public AdhocLanTests(GuestMemoryFixture fixture)
    {
        _joinerMedium = new UdpAdhocMedium(AdhocMedium.RandomMac(), "joiner", SocketAdhocLink.Listening(0, multicast: false),
            _joinerLink, group: null);
        _creator = new HleHarness(fixture, "adhoc-creator");
        _joiner = new HleHarness(fixture, "adhoc-joiner");
        _creatorMedium.AddStation(new IPEndPoint(IPAddress.Loopback, _joinerMedium.LocalPort));
        _joinerMedium.AddStation(new IPEndPoint(IPAddress.Loopback, _creatorMedium.LocalPort));
        _creator.Emu.Host.Adhoc = _creatorMedium;
        _joiner.Emu.Host.Adhoc = _joinerMedium;
    }

    public void Dispose()
    {
        _creator.Dispose();
        _joiner.Dispose();
        _creatorMedium.Dispose();
        _joinerMedium.Dispose();
    }

    /// <summary>sceNetInit, sceNetAdhocInit and sceNetAdhocctlInit with a product id (as a PSP game does).</summary>
    private static void StartAdhoc(HleHarness h)
    {
        uint param = h.Alloc(12);
        GuestMemory.W32(param, h.Alloc(0x4000));
        GuestMemory.W32(param + 4, 0x4000);
        Assert.Equal(0, Call(h.Module<Net>(), "sceNetInit", param));
        Assert.Equal(0, Call(h.Module<NetAdhoc>(), "sceNetAdhocInit"));
        uint id = h.Alloc(16);
        GuestMemory.W32(id, 0); // product id
        Encoding.ASCII.GetBytes("ULUS00000").CopyTo(GuestMemory.Span(id + 4, 9));
        Assert.Equal(0, Call(h.Module<NetAdhoc>(), "sceNetAdhocctlInit", id));
    }

    /// <summary>Runs the network check dialog in <paramref name="mode"/> for the group and returns its result.</summary>
    private static int CheckDialog(HleHarness h, int mode, string group)
    {
        CommonDialog dialogs = h.Module<CommonDialog>();
        uint param = h.Alloc(0xE0);
        GuestMemory.W32(param + 0x50, (uint)mode);
        GuestMemory.W32(param + 0x64, h.Str(group));
        GuestMemory.W32(param + 0x68, 10_000_000);
        Assert.Equal(0, Call(dialogs, "sceNetCheckDialogInit", param));
        Until(() => Call(dialogs, "sceNetCheckDialogGetStatus") == 2, "the network check dialog finishes");
        uint result = h.Alloc(0x84);
        Assert.Equal(0, Call(dialogs, "sceNetCheckDialogGetResult", result));
        Assert.Equal(0, Call(dialogs, "sceNetCheckDialogTerm"));
        return (int)GuestMemory.R32(result);
    }

    private static int CreatePdp(HleHarness h)
    {
        uint own = h.Alloc(8);
        h.Emu.Host.Adhoc!.Mac.CopyTo(GuestMemory.Span(own, 6));
        int id = Call(h.Module<NetAdhoc>(), "sceNetAdhocPdpCreate", own, (uint)Port, 0x2000u, 0);
        Assert.True(id > 0);
        return id;
    }

    private static int Send(HleHarness h, int socket, byte[] destination, byte[] data)
    {
        uint to = h.Alloc(8);
        destination.CopyTo(GuestMemory.Span(to, 6));
        uint buffer = h.Alloc((uint)data.Length);
        data.CopyTo(GuestMemory.Span(buffer, data.Length));
        return Call(h.Module<NetAdhoc>(), "sceNetAdhocPdpSend", socket, to, (uint)Port, buffer, data.Length, 0u, 0);
    }

    [Fact]
    public void TwoInstancesMakeAGroupAndExchangeDatagrams()
    {
        StartAdhoc(_creator);
        StartAdhoc(_joiner);
        Assert.Equal(0, CheckDialog(_creator, ModePspAdhocCreate, "GROUP1"));
        Assert.Equal(0, CheckDialog(_joiner, ModePspAdhocJoin, "GROUP1"));
        Assert.Equal(_creatorMedium.Bssid, _joinerMedium.Bssid);

        // each one sees the other in the group
        NetAdhoc creatorAdhoc = _creator.Module<NetAdhoc>();
        uint list = _creator.Alloc(0x98 * 4);
        uint length = _creator.Word(0x98 * 4);
        Until(() =>
        {
            GuestMemory.W32(length, 0x98 * 4);
            return Call(creatorAdhoc, "sceNetAdhocctlGetPeerList", new Ptr<int>(length), list) == 0 && GuestMemory.R32(length) == 0x98;
        }, "the creator lists the joiner");
        Assert.Equal("joiner", GuestMemory.ReadCString(list + 4, 128));
        Assert.Equal(_joinerMedium.Mac, GuestMemory.ReadSpan(list + 0x84, 6).ToArray());
        uint parameter = _joiner.Alloc(0x94);
        Assert.Equal(0, Call(_joiner.Module<NetAdhoc>(), "sceNetAdhocctlGetParameter", parameter));
        Assert.Equal("GROUP1", GuestMemory.ReadCString(parameter + 4, 8));
        Assert.Equal(_creatorMedium.Bssid, GuestMemory.ReadSpan(parameter + 0x8C, 6).ToArray());

        int creatorSocket = CreatePdp(_creator);
        int joinerSocket = CreatePdp(_joiner);
        byte[] hello = Encoding.ASCII.GetBytes("hello joiner");
        Assert.Equal(hello.Length, Send(_creator, creatorSocket, _joinerMedium.Mac, hello));

        // a blocking receive on the joiner gets it: sender MAC and port, data; a small buffer first gets the size
        uint from = _joiner.Alloc(8), fromPort = _joiner.Alloc(4), buffer = _joiner.Alloc(64), size = _joiner.Word(4);
        NetAdhoc joinerAdhoc = _joiner.Module<NetAdhoc>();
        _joiner.OnGuest(_ =>
        {
            Assert.Equal(NotEnoughSpace, Call(joinerAdhoc, "sceNetAdhocPdpRecv", joinerSocket, from, fromPort, buffer,
                new Ptr<int>(size), 10_000_000u, 0));
            Assert.Equal((uint)hello.Length, GuestMemory.R32(size));
            Assert.Equal(0, Call(joinerAdhoc, "sceNetAdhocPdpRecv", joinerSocket, from, fromPort, buffer, new Ptr<int>(size), 10_000_000u, 0));
        });
        Assert.Equal((uint)hello.Length, GuestMemory.R32(size));
        Assert.Equal("hello joiner", Encoding.ASCII.GetString(GuestMemory.ReadSpan(buffer, hello.Length)));
        Assert.Equal(_creatorMedium.Mac, GuestMemory.ReadSpan(from, 6).ToArray());
        Assert.Equal(Port, GuestMemory.Read<ushort>(fromPort));

        // and back, to everyone in the group
        Assert.Equal(3, Send(_joiner, joinerSocket, AdhocMedium.Broadcast, [1, 2, 3]));
        uint back = _creator.Alloc(64), backSize = _creator.Word(64), backFrom = _creator.Alloc(8), backPort = _creator.Alloc(4);
        _creator.OnGuest(_ => Assert.Equal(0, Call(creatorAdhoc, "sceNetAdhocPdpRecv", creatorSocket, backFrom, backPort, back,
            new Ptr<int>(backSize), 10_000_000u, 0)));
        Assert.Equal(3u, GuestMemory.R32(backSize));
        Assert.Equal([1, 2, 3], GuestMemory.ReadSpan(back, 3).ToArray());
        Assert.Equal(_joinerMedium.Mac, GuestMemory.ReadSpan(backFrom, 6).ToArray());
    }

    /// <summary>Joining a group nobody made: the dialog gives up after its timeout and the user "cancels".</summary>
    [Fact]
    public void JoiningAGroupNobodyMadeIsCanceled()
    {
        StartAdhoc(_joiner);
        CommonDialog dialogs = _joiner.Module<CommonDialog>();
        uint param = _joiner.Alloc(0xE0);
        GuestMemory.W32(param + 0x50, ModePspAdhocJoin);
        GuestMemory.W32(param + 0x64, _joiner.Str("NOBODY"));
        GuestMemory.W32(param + 0x68, 400_000);
        Assert.Equal(0, Call(dialogs, "sceNetCheckDialogInit", param));
        Until(() => Call(dialogs, "sceNetCheckDialogGetStatus") == 2, "the dialog gives up");
        uint result = _joiner.Alloc(0x84);
        Assert.Equal(0, Call(dialogs, "sceNetCheckDialogGetResult", result));
        Assert.Equal(1u, GuestMemory.R32(result)); // user canceled
        Assert.Null(_joinerMedium.Ssid);

        // a JOIN without a group name is the dialog's PSP ad hoc parameter error
        Assert.Equal(0, Call(dialogs, "sceNetCheckDialogTerm"));
        GuestMemory.W32(param + 0x64, 0);
        Assert.Equal(unchecked((int)0x80100C07), Call(dialogs, "sceNetCheckDialogInit", param));
    }

    /// <summary>Both instances in the same group (the dialog's CREATE and JOIN).</summary>
    private void MakeGroup()
    {
        StartAdhoc(_creator);
        StartAdhoc(_joiner);
        Assert.Equal(0, CheckDialog(_creator, ModePspAdhocCreate, "PTPGRP"));
        Assert.Equal(0, CheckDialog(_joiner, ModePspAdhocJoin, "PTPGRP"));
    }

    private static uint OwnMac(HleHarness h)
    {
        uint own = h.Alloc(8);
        h.Emu.Host.Adhoc!.Mac.CopyTo(GuestMemory.Span(own, 6));
        return own;
    }

    private static int Listen(HleHarness h, uint bufferSize)
    {
        int id = Call(h.Module<NetAdhoc>(), "sceNetAdhocPtpListen", OwnMac(h), (uint)PtpPort, bufferSize, 50_000u, 10, 4, 0);
        Assert.True(id > 0, $"listen gave 0x{id:X8}");
        return id;
    }

    private static int Open(HleHarness h, byte[] peer, uint bufferSize)
    {
        uint own = h.Alloc(8);
        uint to = h.Alloc(8);
        peer.CopyTo(GuestMemory.Span(to, 6));
        int id = Call(h.Module<NetAdhoc>(), "sceNetAdhocPtpOpen", own, 0u, to, (uint)PtpPort, bufferSize, 50_000u, 10, 0);
        Assert.True(id > 0, $"open gave 0x{id:X8}");
        return id;
    }

    /// <summary>sceNetAdhocPollSocket on one socket for <paramref name="events"/>, non-blocking; its revents (0: none).</summary>
    private static int PollNow(HleHarness h, int socket, int events)
    {
        uint entry = h.Alloc(12);
        GuestMemory.W32(entry, (uint)socket);
        GuestMemory.W32(entry + 4, (uint)events);
        int ready = Call(h.Module<NetAdhoc>(), "sceNetAdhocPollSocket", entry, 1, 0u, 1);
        Assert.True(ready == 1 || ready == WouldBlock, $"poll gave 0x{ready:X8}");
        return ready == 1 ? (int)GuestMemory.R32(entry + 8) : 0;
    }

    private static (int Result, int Length) SendPtp(HleHarness h, int socket, byte[] data, int flag)
    {
        uint buffer = h.Alloc((uint)data.Length);
        data.CopyTo(GuestMemory.Span(buffer, data.Length));
        uint length = h.Word((uint)data.Length);
        int result = Call(h.Module<NetAdhoc>(), "sceNetAdhocPtpSend", socket, buffer, new Ptr<int>(length), 0u, flag);
        return (result, (int)GuestMemory.R32(length));
    }

    /// <summary>A blocking sceNetAdhocPtpRecv of up to <paramref name="max"/> bytes on a guest thread.</summary>
    private static (int Result, byte[] Data) RecvPtp(HleHarness h, int socket, int max)
    {
        uint buffer = h.Alloc((uint)max);
        uint length = h.Word((uint)max);
        int result = 0;
        h.OnGuest(_ => result = Call(h.Module<NetAdhoc>(), "sceNetAdhocPtpRecv", socket, buffer, new Ptr<int>(length), 10_000_000u, 0));
        return (result, result == 0 ? GuestMemory.ReadSpan(buffer, (int)GuestMemory.R32(length)).ToArray() : []);
    }

    [Fact]
    public void PtpConnectsAndStreamsBothWays()
    {
        MakeGroup();
        NetAdhoc creatorAdhoc = _creator.Module<NetAdhoc>();
        NetAdhoc joinerAdhoc = _joiner.Module<NetAdhoc>();

        // the joiner connects before the creator listens: the SYN is resent until the listener hears it
        int client = Open(_joiner, _creatorMedium.Mac, 0x1000);
        int connected = -1;
        HleHarness.GuestRun connecting = _joiner.Start(_ => connected = Call(joinerAdhoc, "sceNetAdhocPtpConnect", client, 10_000_000u, 0));
        int listener = Listen(_creator, 8);
        Until(() => PollNow(_creator, listener, PollAccept) == PollAccept, "the listener hears the connect");
        uint peer = _creator.Alloc(8);
        uint peerPort = _creator.Word(0);
        int server = 0;
        _creator.OnGuest(_ => server = Call(creatorAdhoc, "sceNetAdhocPtpAccept", listener, peer, peerPort, 10_000_000u, 0));
        Assert.True(server > 0 && server != listener, $"accept gave 0x{server:X8}");
        Assert.Equal(_joinerMedium.Mac, GuestMemory.ReadSpan(peer, 6).ToArray());
        _joiner.Join(connecting);
        Assert.Equal(0, connected);
        Assert.Equal(PollConnect, PollNow(_joiner, client, PollConnect));

        // the stream in order; the server's 8-byte buffer is the client's window
        (int result, int sent) = SendPtp(_joiner, client, Encoding.ASCII.GetBytes("hello, server"), 1);
        Assert.Equal(0, result);
        Assert.Equal(8, sent);
        Assert.Equal((WouldBlock, 13), SendPtp(_joiner, client, Encoding.ASCII.GetBytes("hello, server"), 1));
        _joiner.OnGuest(_ => Assert.Equal(0, Call(joinerAdhoc, "sceNetAdhocPtpFlush", client, 10_000_000u, 0)));
        (int first, byte[] head) = RecvPtp(_creator, server, 3);
        Assert.Equal(0, first);
        Assert.Equal("hel", Encoding.ASCII.GetString(head));
        Until(() => PollNow(_joiner, client, PollSend) == PollSend, "the read frees window");
        Assert.Equal((0, 3), SendPtp(_joiner, client, Encoding.ASCII.GetBytes("ser"), 0));
        _joiner.OnGuest(_ => Assert.Equal(0, Call(joinerAdhoc, "sceNetAdhocPtpFlush", client, 10_000_000u, 0))); // all of it arrived
        Assert.Equal("lo, sser", Encoding.ASCII.GetString(RecvPtp(_creator, server, 64).Data));

        // and back
        Assert.Equal((0, 4), SendPtp(_creator, server, [9, 8, 7, 6], 0));
        Until(() => PollNow(_joiner, client, PollRecv) == PollRecv, "the client has data");
        Assert.Equal([9, 8, 7, 6], RecvPtp(_joiner, client, 64).Data);

        // the statistics: connected (4), the peer and its port
        uint stat = _joiner.Alloc(0x24 * 4);
        uint size = _joiner.Word(0x24 * 4);
        Assert.Equal(0, Call(joinerAdhoc, "sceNetAdhocGetPtpStat", new Ptr<int>(size), stat));
        Assert.Equal(4u, GuestMemory.R32(stat + 0x20));
        Assert.Equal(_creatorMedium.Mac, GuestMemory.ReadSpan(stat + 0xE, 6).ToArray());
        Assert.Equal(PtpPort, GuestMemory.Read<ushort>(stat + 0x16));

        // the F8 line: the medium, the group, the sockets and frames, no address or nickname
        string line = NetAdhoc.ContextLine(_joiner.Emu);
        Assert.Contains($"UDP port {_joinerMedium.LocalPort}", line);
        Assert.Contains("group 'PTPGRP'", line);
        Assert.Contains("1 in the group", line);
        Assert.Contains("PTP sockets 1 (1 connected", line);
        Assert.DoesNotContain("127.0.0.1", line);
        Assert.DoesNotContain("creator", line);

        // the server closes: the client drains, then DISCONNECTED
        Assert.Equal((0, 2), SendPtp(_creator, server, [1, 2], 0));
        Assert.Equal(0, Call(creatorAdhoc, "sceNetAdhocPtpClose", server, 0));
        Until(() => (PollNow(_joiner, client, PollDisconnect) & PollDisconnect) != 0, "the client hears the close");
        Assert.Equal([1, 2], RecvPtp(_joiner, client, 64).Data);
        Assert.Equal(Disconnected, RecvPtp(_joiner, client, 64).Result);
        Assert.Equal(Disconnected, SendPtp(_joiner, client, [1], 0).Result);
    }

    /// <summary>The joiner connects to the creator's listener (rexmt_int 50 ms, rexmt_cnt 10); the connected sockets.</summary>
    private (int Client, int Server) ConnectPtp(uint serverBuffer)
    {
        MakeGroup();
        NetAdhoc creatorAdhoc = _creator.Module<NetAdhoc>();
        NetAdhoc joinerAdhoc = _joiner.Module<NetAdhoc>();
        int listener = Listen(_creator, serverBuffer);
        int client = Open(_joiner, _creatorMedium.Mac, 0x1000);
        int connected = -1;
        HleHarness.GuestRun connecting = _joiner.Start(_ => connected = Call(joinerAdhoc, "sceNetAdhocPtpConnect", client, 10_000_000u, 0));
        Until(() => PollNow(_creator, listener, PollAccept) == PollAccept, "the listener hears the connect");
        int server = 0;
        _creator.OnGuest(_ => server = Call(creatorAdhoc, "sceNetAdhocPtpAccept", listener, 0u, 0u, 10_000_000u, 0));
        Assert.True(server > 0, $"accept gave 0x{server:X8}");
        _joiner.Join(connecting);
        Assert.Equal(0, connected);
        return (client, server);
    }

    /// <summary>
    /// A data frame lost on the air (pspnet_adhoc's PTP is a TCP-like stream: the unacknowledged bytes stay in the send
    /// buffer and go again every rexmt_int, up to rexmt_cnt times): 3000 bytes are three frames, the first one is lost,
    /// the receiver drops the two after it (out of order); once rexmt_int passes the sender resends from the oldest
    /// unacknowledged byte, the receiver reads the 3000 bytes in order and the sender's flush ends. Before, nothing was
    /// ever resent: the stream stopped there, the receive and the flush timed out. The F8 line shows the bytes without
    /// acknowledgement, the frames resent and the tries per connection.
    /// </summary>
    [Fact]
    public void PtpLostDataFrameIsResentAndTheStreamCompletes()
    {
        (int client, int server) = ConnectPtp(0x2000);
        NetAdhoc creatorAdhoc = _creator.Module<NetAdhoc>();
        NetAdhoc joinerAdhoc = _joiner.Module<NetAdhoc>();
        long clock = 1_000_000;
        joinerAdhoc.PtpClockUs = () => Interlocked.Read(ref clock);
        int toLose = 1;
        _joinerLink.Drop = datagram => IsPtpData(datagram) && Interlocked.Decrement(ref toLose) >= 0;

        byte[] data = new byte[3000];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i * 7 + i / 256);
        }

        long received = Interlocked.Read(ref creatorAdhoc.PtpFramesReceived);
        Assert.Equal((0, 3000), SendPtp(_joiner, client, data, 1));
        Assert.Equal(1, _joinerLink.Dropped);
        Until(() => Interlocked.Read(ref creatorAdhoc.PtpFramesReceived) >= received + 2, "the two later frames arrive");
        Assert.Equal(0, PollNow(_creator, server, PollRecv)); // out of order: nothing to read

        // rexmt_int passes: everything from the lost frame goes again
        Interlocked.Add(ref clock, 60_000);
        joinerAdhoc.RetransmitPtp();
        var stream = new List<byte>();
        while (stream.Count < data.Length)
        {
            (int result, byte[] part) = RecvPtp(_creator, server, 4096);
            Assert.Equal(0, result);
            stream.AddRange(part);
        }

        Assert.Equal(data, stream.ToArray());
        _joiner.OnGuest(_ => Assert.Equal(0, Call(joinerAdhoc, "sceNetAdhocPtpFlush", client, 10_000_000u, 0)));
        Assert.Contains($"PTP connection {client}: unacked 0 bytes, resent 3 frames, retries 0/10", NetAdhoc.ContextLine(_joiner.Emu));
    }

    /// <summary>Nothing lost: no frame goes twice, however long the connection idles after the acknowledgement.</summary>
    [Fact]
    public void PtpWithoutLossResendsNothing()
    {
        (int client, int server) = ConnectPtp(0x2000);
        NetAdhoc joinerAdhoc = _joiner.Module<NetAdhoc>();
        long clock = 1_000_000;
        joinerAdhoc.PtpClockUs = () => Interlocked.Read(ref clock);
        byte[] data = new byte[3000];
        Assert.Equal((0, 3000), SendPtp(_joiner, client, data, 1));
        _joiner.OnGuest(_ => Assert.Equal(0, Call(joinerAdhoc, "sceNetAdhocPtpFlush", client, 10_000_000u, 0)));
        long sent = Interlocked.Read(ref joinerAdhoc.PtpFramesSent);
        for (int i = 0; i < 20; i++)
        {
            Interlocked.Add(ref clock, 60_000);
            joinerAdhoc.RetransmitPtp();
        }

        Assert.Equal(sent, Interlocked.Read(ref joinerAdhoc.PtpFramesSent));
        Assert.Equal(3000, RecvPtp(_creator, server, 4096).Data.Length);
    }

    /// <summary>The peer never acknowledges: after rexmt_cnt resends the connection drops, and a send, a flush and a
    /// receive give DISCONNECTED instead of waiting forever.</summary>
    [Fact]
    public void PtpDataNeverAcknowledgedDropsTheConnectionAfterRexmtCnt()
    {
        (int client, _) = ConnectPtp(0x2000);
        NetAdhoc joinerAdhoc = _joiner.Module<NetAdhoc>();
        long clock = 1_000_000;
        joinerAdhoc.PtpClockUs = () => Interlocked.Read(ref clock);
        _joinerLink.Drop = IsPtpData;
        Assert.Equal((0, 100), SendPtp(_joiner, client, new byte[100], 1));
        for (int i = 0; i < 10; i++)
        {
            Interlocked.Add(ref clock, 60_000);
            joinerAdhoc.RetransmitPtp();
        }

        Assert.Equal(11, _joinerLink.Dropped); // the send and ten resends
        Assert.Contains($"PTP connection {client}: unacked 100 bytes, resent 10 frames, retries 10/10", NetAdhoc.ContextLine(_joiner.Emu));
        Assert.Equal(WouldBlock, Call(joinerAdhoc, "sceNetAdhocPtpFlush", client, 0u, 1)); // still trying

        Interlocked.Add(ref clock, 60_000);
        joinerAdhoc.RetransmitPtp();
        Assert.Equal(11, _joinerLink.Dropped);
        Assert.Equal(Disconnected, Call(joinerAdhoc, "sceNetAdhocPtpFlush", client, 0u, 1));
        Assert.Equal(Disconnected, SendPtp(_joiner, client, [1], 0).Result);
        Assert.Equal(Disconnected, RecvPtp(_joiner, client, 64).Result);
    }

    /// <summary>With ad hoc off a connect finds nobody: WOULD_BLOCK non-blocking, no CONNECT event, the line says off.</summary>
    [Fact]
    public void PtpWithoutMediumFindsNobody()
    {
        _joiner.Emu.Host.Adhoc = null;
        StartAdhoc(_joiner);
        int client = Open(_joiner, _creatorMedium.Mac, 0x1000);
        Assert.Equal(WouldBlock, Call(_joiner.Module<NetAdhoc>(), "sceNetAdhocPtpConnect", client, 0u, 1));
        Assert.Equal(0, PollNow(_joiner, client, PollConnect));
        Assert.StartsWith("adhoc: off", NetAdhoc.ContextLine(_joiner.Emu));
    }
}
