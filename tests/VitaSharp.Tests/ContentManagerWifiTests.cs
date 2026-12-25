using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using VitaSharp.Core;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host.Mtp;
using VitaSharp.Core.Io;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// Content Manager over Wi-Fi: the protocol runs in the firmware (libmtp), so these tests cover what it needs from the
/// emulated console, against a scripted PC (<see cref="ScriptedContentManagerPc"/>) on 127.0.0.1. Every test runs with
/// an allow list of localhost: nothing is announced to, or opened on, the network. The console's side makes libmtp's
/// calls itself (libmtp needs the running shell).
/// </summary>
[Collection("guest")]
public sealed partial class ContentManagerWifiTests : IDisposable
{
    private const string LibmtpSocket = "net mtp socket";
    private const int SocketLevel = 0xFFFF, SoBroadcast = 0x20, SoReceiveTimeout = 0x1006, SoNonBlocking = 0x1100, WaitAll = 0x40;

    private static readonly NetConfig s_localOnly = new(NetMode.Real, ["localhost"]);
    private readonly HleHarness _harness;
    private readonly Emulator _application;
    private readonly NetConfig _savedConfig = NetConfig.Current;

    public ContentManagerWifiTests(GuestMemoryFixture fixture)
    {
        ContentManagerLink.Reset();
        _harness = new HleHarness(fixture, "cm-wifi");
        NetConfig.Current = s_localOnly; // after the emulator, which takes its own options' network
        uint parameters = _harness.Alloc(12);
        GuestMemory.W32(parameters, _harness.Alloc(0x4000));
        GuestMemory.W32(parameters + 4, 0x4000);
        Assert.Equal(0, CallNet("sceNetInit", parameters));
        // the harness process is the shell, where libmtp runs; a second process is the application on the display
        _harness.Emu.IsShell = true;
        ConstructorInfo constructor = typeof(Emulator).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(c => c.GetParameters().Length == 2 && c.GetParameters()[0].ParameterType == typeof(Emulator));
        _application = (Emulator)constructor.Invoke([_harness.Emu, null]);
        _application.IsSystemProgram = true;
        _harness.Emu.Vita.SetForeground(_application);
    }

    private Net NetModule => _harness.Module<Net>();

    public void Dispose()
    {
        CallNet("sceNetTerm");
        _application.Dispose();
        _harness.Dispose();
        ContentManagerLink.Reset();
        NetConfig.Current = _savedConfig;
    }

    private int CallNet(string function, params object[] arguments) => HleHarness.Call(NetModule, function, arguments);

    private static string Line => ContentManagerLink.ContextLine(realNetwork: true);

    private uint Address(IPAddress address, int port)
    {
        uint sockaddr = _harness.Alloc(16);
        GuestMemory.Write(sockaddr, (byte)16);
        GuestMemory.Write(sockaddr + 1, (byte)2);
        GuestMemory.Write(sockaddr + 2, BinaryPrimitives.ReverseEndianness((ushort)port));
        address.GetAddressBytes().CopyTo(GuestMemory.Span(sockaddr + 4, 4));
        return sockaddr;
    }

    private uint Bytes(byte[] data)
    {
        uint pointer = _harness.Alloc((uint)data.Length);
        data.CopyTo(GuestMemory.Span(pointer, data.Length));
        return pointer;
    }

    private int Send(int socket, byte[] data) => CallNet("sceNetSend", socket, Bytes(data), (uint)data.Length, 0);

    /// <summary>One receive returns at most 1 MB, so a longer payload is read in pieces until it is whole (or, without
    /// MSG_WAITALL, whatever the first one brings).</summary>
    private byte[] Receive(int socket, int length, int flags = WaitAll)
    {
        const int PieceSize = 0x40000;
        uint buffer = _harness.Alloc((uint)Math.Min(length, PieceSize));
        using var data = new MemoryStream();
        while (data.Length < length)
        {
            int received = CallNet("sceNetRecv", socket, buffer, (uint)Math.Min(length - data.Length, PieceSize), flags);
            if (received <= 0)
            {
                break;
            }

            data.Write(GuestMemory.Span(buffer, received));
            if ((flags & WaitAll) == 0)
            {
                break;
            }
        }

        return data.ToArray();
    }

    /// <summary>A request of the console to the PC and the PC's status, as libmtp exchanges them.</summary>
    private string Ask(int socket, string request)
    {
        byte[] text = Encoding.ASCII.GetBytes(request);
        Assert.Equal(text.Length, Send(socket, text));
        return Encoding.ASCII.GetString(Receive(socket, 512, flags: 0)).Split(' ')[1];
    }

    private static byte[] Packet(uint type, byte[] payload)
    {
        byte[] packet = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, packet.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), type);
        payload.CopyTo(packet, 8);
        return packet;
    }

    private (uint Type, byte[] Payload) ReadPacket(int socket)
    {
        byte[] header = Receive(socket, 8);
        Assert.Equal(8, header.Length);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header) - 8;
        return (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)), length == 0 ? [] : Receive(socket, length));
    }

    /// <summary>Accepts the PC's two connections as libmtp does: the command one, then the event one.</summary>
    private (int Command, int Event) AcceptPc(int listener)
    {
        int command = CallNet("sceNetAccept", listener, 0u, 0u);
        int events = CallNet("sceNetAccept", listener, 0u, 0u);
        Assert.Equal(1u, ReadPacket(command).Type);
        Send(command, Packet(2, [1, 0, 0, 0]));
        Assert.Equal(3u, ReadPacket(events).Type);
        Send(events, Packet(4, []));
        return (command, events);
    }

    private (int Listener, int Port) Listen()
    {
        int listener = CallNet("sceNetSocket", LibmtpSocket, 2, 1, 0);
        Assert.Equal(0, CallNet("sceNetBind", listener, Address(IPAddress.Any, 0), 16u));
        uint name = _harness.Alloc(16);
        Assert.Equal(0, CallNet("sceNetGetsockname", listener, name, _harness.Word(16)));
        // bound to every address by libmtp: with only localhost allowed no port opens on the network
        Assert.Equal([127, 0, 0, 1], GuestMemory.Span(name + 4, 4).ToArray());
        Assert.Equal(0, CallNet("sceNetListen", listener, 2));
        return (listener, BinaryPrimitives.ReverseEndianness(GuestMemory.Read<ushort>(name + 2)));
    }

    /// <summary>The state word follows the requests as the driver's does, and the registered callback hears the word, not
    /// the request. A second airplane request finds the Wi-Fi off, so ending it does not bring the Wi-Fi back.</summary>
    [Fact]
    public void TheWifiStateWordFollowsTheRequests()
    {
        const int On = 9, Flight = 2, Off = 0;
        SystemServicesVsh services = _harness.Module<SystemServicesVsh>();
        ThreadMgr threads = _harness.Module<ThreadMgr>();
        _harness.OnGuest(_ =>
        {
            int callback = HleHarness.Call(threads, "sceKernelCreateCallback", "wlan", 0u, 0x81000001u, 0u);
            Assert.Equal(0, HleHarness.Call(services, "sceWlanRegisterCallback", callback));
            Core.Kernel.Callback notified = _harness.Emu.Kernel.Objects.Get<Core.Kernel.Callback>(callback)!;
            Assert.Equal(On, HleHarness.Call(services, "sceWlanGetConfiguration"));
            foreach ((int request, int state) in new[] { (3, Flight), (2, On), (0, Off), (3, Flight), (2, Off), (1, On), (3, Flight), (3, Flight), (2, Off), (1, On) })
            {
                Assert.Equal(0, HleHarness.Call(services, "sceWlanSetConfiguration", request));
                Assert.Equal(state, HleHarness.Call(services, "sceWlanGetConfiguration"));
                Assert.Equal(state, notified.NotifyArg);
            }
        });
    }

    /// <summary>The neighbour: without the host's network the word is the last request, as it always was.</summary>
    [Fact]
    public void WithoutTheHostNetworkTheWordIsTheLastRequest()
    {
        NetConfig.Current = NetConfig.Off;
        SystemServicesVsh services = _harness.Module<SystemServicesVsh>();
        foreach (int request in new[] { 3, 2, 0, 1 })
        {
            Assert.Equal(0, HleHarness.Call(services, "sceWlanSetConfiguration", request));
            Assert.Equal(request, HleHarness.Call(services, "sceWlanGetConfiguration"));
        }
    }

    /// <summary>libnet's list of indexes and its address lookup agree with the interface records.</summary>
    [Fact]
    public void TheOtherInterfaceCallsKnowTheWirelessInterface()
    {
        uint indexes = _harness.Alloc(16), mac = _harness.Alloc(8);
        Assert.Equal(1, CallNet("NetInternalListInterfaces", indexes, 4, 0u));
        Assert.Equal(4u, GuestMemory.R32(indexes));
        Assert.Equal(0, CallNet("NetInterfaceHardwareAddress", mac, 2u));
        Assert.Equal(Core.Hle.Modules.Net.MacAddress.ToArray(), GuestMemory.Span(mac, 6).ToArray());
        NetConfig.Current = NetConfig.Off;
        Assert.Equal(0, CallNet("NetInternalListInterfaces", indexes, 4, 0u));
        Assert.Equal(0, CallNet("NetInterfaceHardwareAddress", mac, 2u));
        Assert.Equal(new byte[6], GuestMemory.Span(mac, 6).ToArray());
    }

    /// <summary>Without --net=real nothing is sent and no port opens, whatever the firmware does.</summary>
    [Fact]
    public void NothingLeavesTheConsoleByDefault()
    {
        NetConfig.Current = NetConfig.Off;
        using var pc = new ScriptedContentManagerPc();
        int search = CallNet("sceNetSocket", LibmtpSocket, 2, 2, 0);
        byte[] request = "SRCH3 * HTTP/1.1\r\n\r\n"u8.ToArray();
        Assert.True(CallNet("sceNetSendto", search, Bytes(request), (uint)request.Length, 0, Address(IPAddress.Loopback, pc.BoundSearchPort), 16u) < 0);
        int listener = CallNet("sceNetSocket", LibmtpSocket, 2, 1, 0);
        Assert.Equal(0, CallNet("sceNetBind", listener, Address(IPAddress.Any, 0), 16u));
        Assert.True(CallNet("sceNetAccept", listener, 0u, 0u) < 0);
        Assert.False(pc.Saw("SRCH3"));
        Assert.Contains("--net=real", ContentManagerLink.ContextLine(realNetwork: false));
    }

    /// <summary>With the home screen or a game on the display.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithoutASystemApplicationNoPortOpensAndNothingIsAnnounced(bool gameInFront)
    {
        using var pc = new ScriptedContentManagerPc();
        (int open, int port) = Listen();
        _application.IsSystemProgram = !gameInFront;
        _harness.Emu.Vita.SetForeground(gameInFront ? _application : _harness.Emu);
        int search = CallNet("sceNetSocket", LibmtpSocket, 2, 2, 0);
        byte[] request = "SRCH3 * HTTP/1.1\r\n\r\n"u8.ToArray();
        Assert.True(CallNet("sceNetSendto", search, Bytes(request), (uint)request.Length, 0, Address(IPAddress.Loopback, pc.BoundSearchPort), 16u) < 0);
        int stream = CallNet("sceNetSocket", LibmtpSocket, 2, 1, 0);
        Assert.True(CallNet("sceNetBind", stream, Address(IPAddress.Any, 0), 16u) < 0);
        Assert.True(CallNet("sceNetListen", stream, 2) < 0);
        Assert.True(CallNet("sceNetConnect", stream, Address(IPAddress.Loopback, pc.RequestPort), 16u) < 0);

        // the port opened from the application closes with it
        Assert.True(CallNet("sceNetAccept", open, 0u, 0u) < 0);
        using (var client = new System.Net.Sockets.TcpClient())
        {
            Assert.ThrowsAny<System.Net.Sockets.SocketException>(() => client.Connect(IPAddress.Loopback, port));
        }

        Assert.False(pc.Saw("SRCH3"));

        // the shell's other sockets are not the Content Manager's
        int other = CallNet("sceNetSocket", "other", 2, 1, 0);
        Assert.Equal(0, CallNet("sceNetBind", other, Address(IPAddress.Loopback, 0), 16u));
        Assert.Equal(0, CallNet("sceNetListen", other, 2));
        _application.IsSystemProgram = true;
        _harness.Emu.Vita.SetForeground(_application);
        Assert.Equal(0, CallNet("sceNetBind", stream, Address(IPAddress.Any, 0), 16u));
    }

    [Fact]
    public void TheSearchFindsThePcAndAWrongCodeIsRefused()
    {
        using var pc = new ScriptedContentManagerPc();
        int search = CallNet("sceNetSocket", LibmtpSocket, 2, 2, 0);
        Assert.Equal(0, CallNet("sceNetSetsockopt", search, SocketLevel, SoBroadcast, _harness.Word(1), 4u));
        Assert.Equal(0, CallNet("sceNetSetsockopt", search, SocketLevel, SoReceiveTimeout, _harness.Word(60_000_000), 4u));
        byte[] request = "SRCH3 * HTTP/1.1\r\n\r\n"u8.ToArray();
        // the whole network is addressed; only the allowed addresses get it
        Assert.Equal(request.Length, CallNet("sceNetSendto", search, Bytes(request), (uint)request.Length, 0, Address(IPAddress.Broadcast, pc.BoundSearchPort), 16u));
        Assert.StartsWith("content manager: searching, no PC answered; last operation SRCH3", Line);
        uint answer = _harness.Alloc(1024), from = _harness.Alloc(16);
        Assert.True(CallNet("sceNetRecvfrom", search, answer, 1024u, 0, from, _harness.Word(16)) > 0);
        Assert.Contains(ScriptedContentManagerPc.PcName, GuestMemory.ReadCString(answer, 1024));
        Assert.StartsWith("content manager: searching, PCs answered", Line);
        Assert.Equal(0, CallNet("sceNetSocketClose", search));

        int pairing = CallNet("sceNetSocket", LibmtpSocket, 2, 1, 0);
        Assert.Equal(0, CallNet("sceNetConnect", pairing, Address(IPAddress.Loopback, pc.RequestPort), 16u));
        Assert.Equal("200", Ask(pairing, "SHOWPIN * HTTP/1.1\r\n\r\n"));
        Assert.Equal("610", Ask(pairing, "REGISTER * HTTP/1.1\r\npin-code:00000000\r\n\r\n"));
        Assert.Equal("content manager: no PC; last operation REGISTER, last code 610", Line);
        Assert.Equal("200", Ask(pairing, $"REGISTER * HTTP/1.1\r\npin-code:{ScriptedContentManagerPc.PairingCode}\r\n\r\n"));
        Assert.DoesNotContain(ScriptedContentManagerPc.PairingCode, Line);
        Assert.DoesNotContain(ScriptedContentManagerPc.PcName, Line);
        Assert.DoesNotContain("127.0.0.1", Line);
    }

    /// <summary>A PC that is not in the allow list is turned away; the next one is accepted.</summary>
    [Fact]
    public void APeerOutsideTheAllowListIsRefused()
    {
        (int listener, int port) = Listen();
        Assert.Equal(0, CallNet("sceNetSetsockopt", listener, SocketLevel, SoNonBlocking, _harness.Word(1), 4u));
        using var stranger = new System.Net.Sockets.TcpClient();
        stranger.Connect(IPAddress.Loopback, port);
        NetConfig.Current = new NetConfig(NetMode.Real, ["192.0.2.1"]);
        Assert.Equal(Core.Hle.Modules.Net.EAGAIN, CallNet("sceNetAccept", listener, 0u, 0u));
        Assert.Equal(0, stranger.GetStream().Read(new byte[1])); // closed by the console
        NetConfig.Current = s_localOnly;
        using var pc = new System.Net.Sockets.TcpClient();
        pc.Connect(IPAddress.Loopback, port);
        Assert.True(CallNet("sceNetAccept", listener, 0u, 0u) > 0);
    }

    /// <summary>The neighbour: a game's sockets with an allow list keep their rules, whatever name they have and whatever
    /// is on the display. A player the list does not name still joins the game it hosts.</summary>
    [Fact]
    public void AGamesSocketsKeepTheirRules()
    {
        _harness.Emu.IsShell = false;
        NetConfig.Current = new NetConfig(NetMode.Real, ["192.0.2.1"]);
        int listener = CallNet("sceNetSocket", LibmtpSocket, 2, 1, 0);
        Assert.Equal(0, CallNet("sceNetBind", listener, Address(IPAddress.Loopback, 0), 16u));
        uint name = _harness.Alloc(16);
        Assert.Equal(0, CallNet("sceNetGetsockname", listener, name, _harness.Word(16)));
        Assert.Equal(0, CallNet("sceNetListen", listener, 2));
        using var player = new System.Net.Sockets.TcpClient();
        player.Connect(IPAddress.Loopback, BinaryPrimitives.ReverseEndianness(GuestMemory.Read<ushort>(name + 2)));
        Assert.True(CallNet("sceNetAccept", listener, 0u, 0u) > 0);
        Assert.Equal("content manager: no PC; last operation none, last code none", Line);
    }

    /// <summary>The log never tells an address of the user's network.</summary>
    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.7.7", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("192.0.2.1", false)]
    public void PrivateAddressesAreKnown(string address, bool isLocal)
    {
        Assert.Equal(isLocal, NetConfig.IsLocalNetwork(IPAddress.Parse(address)));
    }

    /// <summary>A session, the object list, a file from the PC and the same file back, then the PC vanishes. The file is
    /// larger than any socket buffer, so both directions go in parts.</summary>
    [Fact]
    public async Task ASessionCarriesObjectsBothWaysAndEndsWhenThePcVanishes()
    {
        const ushort OpenSession = 0x1002, GetObjectHandles = 0x1007, GetObject = 0x1009, SendObject = 0x100D, Done = 0x2001;
        byte[] file = RandomNumberGenerator.GetBytes(3 << 20);
        using var pc = new ScriptedContentManagerPc();
        (int listener, int port) = Listen();
        var console = Task.Run(() =>
        {
            (int command, int _) = AcceptPc(listener);
            byte[] stored = [];
            while (true)
            {
                byte[] header = Receive(command, 8);
                if (header.Length == 0)
                {
                    return; // the PC closed the connection
                }

                byte[] request = Receive(command, BinaryPrimitives.ReadInt32LittleEndian(header) - 8);
                ushort operation = BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(4));
                switch (operation)
                {
                    case GetObjectHandles:
                        Send(command, Packet(12, [.. request[6..10], 1, 0, 0, 0, 7, 0, 0, 0]));
                        break;
                    case SendObject:
                        stored = ReadSentData(command);
                        break;
                    case GetObject:
                        Send(command, Packet(12, [.. request[6..10], .. stored]));
                        break;
                }

                Send(command, Packet(7, [0x01, 0x20, .. request[6..10]]));
            }
        });

        await pc.ConnectAsync(port);
        Assert.Equal(Done, (await pc.OperationAsync(OpenSession, [1])).Code);
        Assert.Equal("content manager: connected; last operation MTP 0x1002, last code 0x2001", Line);
        (ushort code, byte[] handles) = await pc.OperationAsync(GetObjectHandles, [0x10001]);
        Assert.Equal(Done, code);
        Assert.Equal([1, 0, 0, 0, 7, 0, 0, 0], handles);
        Assert.Equal(Done, (await pc.OperationAsync(SendObject, [], file)).Code);
        Assert.Equal(file, (await pc.OperationAsync(GetObject, [7])).Data);
        pc.Vanish();
        await console.WaitAsync(TimeSpan.FromMinutes(2));
        Assert.StartsWith("content manager: disconnected; last operation MTP 0x1009", Line);
    }

    /// <summary>The data phase of the PC: its start, then blocks up to the one marked as the last.</summary>
    private byte[] ReadSentData(int command)
    {
        Assert.Equal(9u, ReadPacket(command).Type);
        using var data = new MemoryStream();
        uint type;
        do
        {
            (type, byte[] payload) = ReadPacket(command);
            Assert.True(type is 10 or 12, $"a packet of type {type} in the data phase");
            data.Write(payload.AsSpan(4));
        }
        while (type != 12);

        return data.ToArray();
    }

    /// <summary>The parameters of the last operation <see cref="Serve"/> answered.</summary>
    private uint[] _served = [];

    /// <summary>The console's side of one operation of the PC: the data the PC sent with it, after the console's own data
    /// and response went back.</summary>
    private byte[] Serve(int command, ushort operation, uint[] answer, byte[]? data = null)
    {
        (uint type, byte[] request) = ReadPacket(command);
        Assert.Equal(6u, type);
        Assert.Equal(operation, BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(4)));
        _served = [.. request[10..].Chunk(4).Select(value => BitConverter.ToUInt32(value))];
        byte[] transaction = request[6..10], sent = [];
        if (BinaryPrimitives.ReadUInt32LittleEndian(request) == 2)
        {
            sent = ReadSentData(command);
        }

        if (data != null)
        {
            Send(command, Packet(12, [.. transaction, .. data]));
        }

        Send(command, Packet(7, [.. BitConverter.GetBytes(ScriptedContentManagerPc.Done), .. transaction, .. answer.SelectMany(value => BitConverter.GetBytes(value))]));
        return sent;
    }

    /// <summary>Waits for the two sides; the first one that fails ends the other, so the failure told is its own.</summary>
    private static async Task BothSidesAsync(ScriptedContentManagerPc pc, Task console, Task pcSide)
    {
        try
        {
            await await Task.WhenAny(console, pcSide);
            await Task.WhenAll(console, pcSide).WaitAsync(TimeSpan.FromMinutes(5));
        }
        catch
        {
            pc.Vanish();
            await Task.WhenAny(console, Task.Delay(TimeSpan.FromSeconds(30))); // it uses this test's guest memory
            throw;
        }
    }

    /// <summary>An event as libmtp sends it: two bytes longer than its content.</summary>
    private void Notify(int events, ushort code, params uint[] parameters) =>
        Send(events, Packet(8, [.. BitConverter.GetBytes(code), 0, 0, 0, 0, .. parameters.SelectMany(value => BitConverter.GetBytes(value)), 0, 0]));

    /// <summary>The console asks for a photo, a song and a video of the PC and gives each one back. While it waits for the
    /// PC, the capture's line tells what it asked for; it never tells a file's name. The console's side is this test's,
    /// with the messages of libmtp 3.74; that library itself needs the running shell.</summary>
    [Fact]
    public async Task APhotoASongAndAVideoAreCopiedBothWays()
    {
        (MtpObject Description, byte[] Content)[] files =
        [
            Generated(MtpObject.Jpeg, "generated photo.jpg", 300_001, 960, 544),
            Generated(MtpObject.Mp3, "generated song.mp3", 700_003),
            Generated(MtpObject.Mp4, "generated v\u00EDdeo.mp4", 1_500_007, 960, 544),
        ];
        using var pc = new ScriptedContentManagerPc();
        string[] kinds = ["photo", "music", "video"];
        (int listener, int port) = Listen();
        var console = Task.Run(() =>
        {
            (int command, int events) = AcceptPc(listener);
            Serve(command, ScriptedContentManagerPc.OpenSession, []);
            for (uint i = 0; i < files.Length; i++)
            {
                uint handle = 0x100 + i;
                Notify(events, ScriptedContentManagerPc.EventImport, i + 1, i, 0);
                byte[] description = Serve(command, ScriptedContentManagerPc.SendObjectInfo, [ScriptedContentManagerPc.DefaultStorage, 0, handle]);
                byte[] content = Serve(command, ScriptedContentManagerPc.SendObject, []);
                Serve(command, ScriptedContentManagerPc.GetObjectInfo, [], description);
                Serve(command, ScriptedContentManagerPc.GetObject, [], content);
            }
        });
        await BothSidesAsync(pc, console, PcSide());
        Assert.Equal("content manager: connected; last operation MTP 0x1009, last code 0x2001, last event 0xC107; last copy: video from the console", Line);

        async Task PcSide()
        {
            await pc.ConnectAsync(port);
            Assert.Equal(ScriptedContentManagerPc.Done, (await pc.OperationAsync(ScriptedContentManagerPc.OpenSession, [1])).Code);
            for (uint i = 0; i < files.Length; i++)
            {
                (ushort code, uint[] parameters) = await pc.ReadEventAsync();
                Assert.Equal(ScriptedContentManagerPc.EventImport, code);
                Assert.Equal(new[] { i + 1, i, 0u }, parameters);
                // Until this file's own copy starts, which waits for this side, the line keeps the file before.
                Assert.EndsWith(i == 0 ? ", last event 0xC107" : $", last event 0xC107; last copy: {kinds[i - 1]} from the console", Line);
                uint handle = await pc.SendFileAsync(parameters[2], files[i].Description, files[i].Content);
                (MtpObject description, byte[] content) = await pc.ReceiveFileAsync(handle);
                Assert.Equal(files[i].Description, description);
                Assert.Equal(files[i].Content, content);
                Assert.DoesNotContain("generated", Line);
            }
        }
    }

    /// <summary>The whole conversation with QCMA 0.4.1, in its order: the connection request answered with 210, the
    /// connection back, what each side is, a photo to the console and the same one back, each request reported by its id.
    /// </summary>
    [Fact]
    public async Task ASessionInTheOrderOfQcmaCopiesAPhotoBothWays()
    {
        const uint Import = 1, Export = 2, Folder = 0x80, Handle = 0x100;
        const uint NoThumbnail = 0xA004;
        byte[] computer = RandomNumberGenerator.GetBytes(300), capabilities = RandomNumberGenerator.GetBytes(700), info = RandomNumberGenerator.GetBytes(500);
        (MtpObject description, byte[] photo) = Generated(MtpObject.Undefined, "generated photo.jpg", 200_001);
        using var pc = new ScriptedContentManagerPc();
        (int listener, int port) = Listen();
        var console = Task.Run(() =>
        {
            int request = CallNet("sceNetSocket", LibmtpSocket, 2, 1, 0);
            Assert.Equal(0, CallNet("sceNetConnect", request, Address(IPAddress.Loopback, pc.RequestPort), 16u));
            Assert.Equal("210", Ask(request, $"CONNECT * HTTP/1.1\r\ndevice-id:0011223344556677\r\ndevice-port:{port}\r\n\r\n"));
            byte[] standby = "STANDBY * HTTP/1.1\r\n\r\n"u8.ToArray();
            Assert.Equal(standby.Length, Send(request, standby));
            Assert.Equal(0, CallNet("sceNetSocketClose", request));

            (int command, int events) = AcceptPc(listener);
            Serve(command, MtpInitiator.OpenSession, []);
            Serve(command, MtpInitiator.GetVitaInfo, [], info);
            Assert.Equal(computer, Serve(command, MtpInitiator.SendInitiatorInfo, []));
            Serve(command, MtpInitiator.GetVitaCapabilityInfo, [], info);
            Assert.Equal(capabilities, Serve(command, MtpInitiator.SendPcCapabilityInfo, []));
            Serve(command, MtpInitiator.SendHostStatus, []);
            Assert.Equal([MtpInitiator.HostConnected], _served);

            Notify(events, MtpInitiator.EventImport, Import, 7, Folder);
            var received = MtpObject.FromDataset(Serve(command, MtpInitiator.SendObjectInfo, [MtpInitiator.DefaultStorage, Folder, Handle]));
            Assert.Equal([MtpInitiator.DefaultStorage, Folder], _served);
            Assert.Equal(description, received);
            byte[] content = Serve(command, MtpInitiator.SendObject, []);
            Serve(command, MtpInitiator.ReportResult, []);
            Assert.Equal([Import, MtpInitiator.Done, Handle], _served);
            Serve(command, MtpInitiator.ReportResult, []);
            Assert.Equal([Import, NoThumbnail], _served);

            Notify(events, MtpInitiator.EventExport, Export);
            Serve(command, MtpInitiator.GetTreatObject, [], [2, 0, 0, 0, 0, 0, 0, 0, .. BitConverter.GetBytes(Handle)]);
            Assert.Equal([Export], _served);
            Serve(command, MtpInitiator.GetObjectPropertyValue, [], BitConverter.GetBytes(received.Format));
            Assert.Equal([Handle, MtpInitiator.FormatProperty], _served);
            Serve(command, MtpInitiator.GetObjectPropertyValue, [], [(byte)(received.Name.Length + 1), .. Encoding.Unicode.GetBytes(received.Name + '\0')]);
            Assert.Equal([Handle, MtpInitiator.NameProperty], _served);
            Serve(command, MtpInitiator.GetObjectPropertyValue, [], BitConverter.GetBytes((ulong)received.Size));
            Assert.Equal([Handle, MtpInitiator.SizeProperty], _served);
            Serve(command, MtpInitiator.GetObject, [], content);
            Serve(command, MtpInitiator.ReportResult, []);
            Assert.Equal([Export, MtpInitiator.Done], _served);
        });
        await BothSidesAsync(pc, console, PcSide());
        Assert.Equal("content manager: connected; last operation MTP 0x9518, last code 0x2001, last event 0xC122; last copy: photo from the console", Line);

        async Task PcSide()
        {
            await pc.ConnectBackAsync();
            MtpInitiator initiator = pc.Initiator;
            await initiator.StartSessionAsync(computer, capabilities);
            (ushort code, uint[] parameters) = await pc.ReadEventAsync();
            Assert.Equal(MtpInitiator.EventImport, code);
            uint handle = await initiator.SendFileAsync(parameters[2], description, photo);
            await initiator.ReportAsync(parameters[0], MtpInitiator.Done, handle);
            await initiator.ReportAsync(parameters[0], (ushort)NoThumbnail);
            (code, parameters) = await pc.ReadEventAsync();
            Assert.Equal(MtpInitiator.EventExport, code);
            byte[] treated = (await initiator.OperationAsync(MtpInitiator.GetTreatObject, [parameters[0]])).Data;
            (MtpObject returned, byte[] content) = await initiator.ReceiveFileByPropertiesAsync(BitConverter.ToUInt32(treated, 8));
            Assert.Equal(description, returned);
            Assert.Equal(photo, content);
            await initiator.ReportAsync(parameters[0], MtpInitiator.Done);
        }
    }

    /// <summary>The PC cancels a file it is receiving: the console, which looks for the cancel between its blocks, ends the
    /// data with one empty byte and answers 0x201F (libmtp 3.74 0x8100B14C). The next copy works, and the capture tells who
    /// cancelled.</summary>
    [Fact]
    public async Task AfterThePcCancelsACopyTheNextOneWorks()
    {
        (MtpObject description, byte[] song) = Generated(MtpObject.Mp3, "generated song.mp3", 400_003);
        using var pc = new ScriptedContentManagerPc();
        (int listener, int port) = Listen();
        var console = Task.Run(() =>
        {
            (int command, int _) = AcceptPc(listener);
            (uint type, byte[] request) = ReadPacket(command);
            Assert.Equal((6u, MtpInitiator.GetObject), (type, BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(4))));
            byte[] transaction = request[6..10];
            Send(command, Packet(9, [.. transaction, .. BitConverter.GetBytes((ulong)song.Length)]));
            Send(command, Packet(10, [.. transaction, .. song[..MtpInitiator.BlockSize]]));
            (type, byte[] cancel) = ReadPacket(command);
            Assert.Equal(11u, type);
            Assert.Equal(transaction, cancel);
            Send(command, Packet(10, [.. transaction, 0]));
            Send(command, Packet(7, [.. BitConverter.GetBytes(MtpInitiator.TransactionCancelled), .. transaction]));
            Serve(command, MtpInitiator.GetObjectInfo, [], description.ToDataset());
            Serve(command, MtpInitiator.GetObject, [], song);
        });
        await BothSidesAsync(pc, console, PcSide());
        Assert.Equal("content manager: connected; last operation MTP 0x1009, last code 0x2001, last cancel by the PC (MTP 0x1009); last copy: music from the console", Line);

        async Task PcSide()
        {
            await pc.ConnectAsync(port);
            (ushort code, byte[] part) = await pc.Initiator.OperationAsync(MtpInitiator.GetObject, [7], proceed: _ => Task.FromResult(false));
            Assert.Equal(MtpInitiator.TransactionCancelled, code);
            Assert.Equal(song[..MtpInitiator.BlockSize], part);
            Assert.Equal(song, (await pc.ReceiveFileAsync(7)).Content);
        }
    }

    /// <summary>The console cancels a file it is receiving: it asks with 0xC108 and answers the copy with 0x201F (libmtp
    /// 3.74 0x8100C1C4); the PC stops sending and reports both requests. The next copy works.</summary>
    [Fact]
    public async Task AfterTheConsoleCancelsACopyTheNextOneWorks()
    {
        const uint Import = 1, Cancel = 2, Next = 3;
        (MtpObject description, byte[] song) = Generated(MtpObject.Mp3, "generated song.mp3", 400_003);
        using var pc = new ScriptedContentManagerPc();
        (int listener, int port) = Listen();
        var console = Task.Run(() =>
        {
            (int command, int events) = AcceptPc(listener);
            Notify(events, MtpInitiator.EventImport, Import, 7, 0);
            Serve(command, MtpInitiator.SendObjectInfo, [MtpInitiator.DefaultStorage, 0, 0x100]);
            (uint type, byte[] request) = ReadPacket(command);
            Assert.Equal((6u, MtpInitiator.SendObject), (type, BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(4))));
            Assert.Equal(9u, ReadPacket(command).Type);
            Assert.Equal(10u, ReadPacket(command).Type);
            Notify(events, MtpInitiator.EventCancel, Cancel, Import);
            Send(command, Packet(7, [.. BitConverter.GetBytes(MtpInitiator.TransactionCancelled), .. request[6..10]]));
            Serve(command, MtpInitiator.ReportResult, []);
            Assert.Equal([Import, MtpInitiator.GeneralError], _served);
            Serve(command, MtpInitiator.ReportResult, []);
            Assert.Equal([Cancel, MtpInitiator.Done], _served);

            Notify(events, MtpInitiator.EventImport, Next, 7, 0);
            Serve(command, MtpInitiator.SendObjectInfo, [MtpInitiator.DefaultStorage, 0, 0x101]);
            Assert.Equal(song, Serve(command, MtpInitiator.SendObject, []));
        });
        await BothSidesAsync(pc, console, PcSide());
        Assert.Equal("content manager: connected; last operation MTP 0x100D, last code 0x2001, last event 0xC107, last cancel by the console (MTP 0x100D); last copy: music to the console", Line);

        async Task PcSide()
        {
            await pc.ConnectAsync(port);
            Assert.Equal(MtpInitiator.EventImport, (await pc.ReadEventAsync()).Code);
            uint[] cancel = [];
            MtpException refused = await Assert.ThrowsAsync<MtpException>(() => pc.Initiator.SendFileAsync(0, description, song, WaitForTheCancel));
            Assert.Equal(MtpInitiator.TransactionCancelled, refused.Code);
            Assert.Equal([Cancel, Import], cancel);
            await pc.Initiator.ReportAsync(Import, MtpInitiator.GeneralError);
            await pc.Initiator.ReportAsync(Cancel, MtpInitiator.Done);
            Assert.Equal(MtpInitiator.EventImport, (await pc.ReadEventAsync()).Code);
            Assert.Equal(0x101u, await pc.SendFileAsync(0, description, song));

            async Task<bool> WaitForTheCancel(long sent)
            {
                (ushort code, uint[] parameters) = await pc.ReadEventAsync();
                Assert.Equal(MtpInitiator.EventCancel, code);
                cancel = parameters;
                return false;
            }
        }
    }

    /// <summary>The PC goes away between two blocks of a file: the console's receive ends instead of waiting, the capture
    /// tells which operation was cut, and a new connection copies the file.</summary>
    [Fact]
    public async Task AfterThePcVanishesInTheMiddleOfACopyANewConnectionWorks()
    {
        (MtpObject description, byte[] song) = Generated(MtpObject.Mp3, "generated song.mp3", 400_003);
        using var pc = new ScriptedContentManagerPc();
        (int listener, int port) = Listen();
        string lineAfterTheDrop = "";
        var console = Task.Run(() =>
        {
            (int command, int _) = AcceptPc(listener);
            Serve(command, MtpInitiator.SendObjectInfo, [MtpInitiator.DefaultStorage, 0, 0x100]);
            Assert.Equal(6u, ReadPacket(command).Type);
            Assert.Equal(9u, ReadPacket(command).Type);
            Assert.Equal(10u, ReadPacket(command).Type);
            Assert.Empty(Receive(command, 8));
            lineAfterTheDrop = Line;
            (command, _) = AcceptPc(listener);
            Serve(command, MtpInitiator.SendObjectInfo, [MtpInitiator.DefaultStorage, 0, 0x101]);
            Assert.Equal(song, Serve(command, MtpInitiator.SendObject, []));
        });
        await BothSidesAsync(pc, console, PcSide());
        Assert.Equal("content manager: disconnected in the middle of MTP 0x100D; last operation MTP 0x100D, last code 0x2001; copying music to the console", lineAfterTheDrop);
        Assert.Equal("content manager: connected; last operation MTP 0x100D, last code 0x2001; last copy: music to the console", Line);

        async Task PcSide()
        {
            await pc.ConnectAsync(port);
            await Assert.ThrowsAnyAsync<Exception>(() => pc.Initiator.SendFileAsync(0, description, song, Vanish));
            await pc.ConnectAsync(port);
            Assert.Equal(0x101u, await pc.SendFileAsync(0, description, song));

            Task<bool> Vanish(long sent)
            {
                pc.Vanish();
                return Task.FromResult(false);
            }
        }
    }

    /// <summary>A port below 1024 (the Content Manager's is 999) needs a permission on Linux. The refusal is simulated; the
    /// console's caller still gets the host's error.</summary>
    [Fact]
    public void ARefusedContentManagerPortIsExplained()
    {
        int port = 900;
        List<string> warnings = LogCapture.Warnings(() =>
        {
            port++; // each warning is logged once: a repeated run needs a port of its own
            ContentManagerLink.PortRefused(port, System.Net.Sockets.SocketError.AccessDenied);
            ContentManagerLink.PortRefused(port, System.Net.Sockets.SocketError.AccessDenied);
        });
        string warning = Assert.Single(warnings, line => line.Contains($"port {port}", StringComparison.Ordinal));
        Assert.Contains($"net.ipv4.ip_unprivileged_port_start={port}", warning);
        Assert.Contains("see the log", ConsoleLine(_harness.Emu));
        Assert.Equal(13, Core.Hle.Modules.Net.Errno(System.Net.Sockets.SocketError.AccessDenied));
    }

    /// <summary>Every event on the event connection (packet type 8) has its line in the log, with its first parameter:
    /// the console asks the PC for a list or a file with one, so an F8 capture of a PC that did not answer shows what was
    /// asked and when. Only the cancel had a line.</summary>
    [Fact]
    public void EveryEventHasItsLineInTheLog()
    {
        byte[] packet = new byte[8 + 2 + 4 + 4];
        BinaryPrimitives.WriteInt32LittleEndian(packet, packet.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(8), MtpInitiator.EventImport);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(10), 5);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(14), 7);

        List<string> lines = LogCapture.Lines(Core.Util.LogLevel.Info, () => ContentManagerLink.Packet(8, packet));

        Assert.Contains($"content manager: event 0x{MtpInitiator.EventImport:X4} (parameter 0x7)", lines);
    }

    private static (MtpObject Description, byte[] Content) Generated(ushort format, string name, int size, uint width = 0, uint height = 0) =>
        (new MtpObject(format, (uint)size, name, 0, width, height), RandomNumberGenerator.GetBytes(size));

    /// <summary>The console asks how many objects the PC has, then for one page of them.</summary>
    [Fact]
    public async Task ThePcsObjectsAreListed()
    {
        byte[] list = RandomNumberGenerator.GetBytes(600);
        using var pc = new ScriptedContentManagerPc();
        (int listener, int port) = Listen();
        var console = Task.Run(() =>
        {
            (int command, int events) = AcceptPc(listener);
            Serve(command, ScriptedContentManagerPc.OpenSession, []);
            Notify(events, ScriptedContentManagerPc.EventCount, 1, 10, 0);
            Serve(command, ScriptedContentManagerPc.SendNumOfObject, []);
            Notify(events, ScriptedContentManagerPc.EventList, 2);
            Serve(command, ScriptedContentManagerPc.GetBrowseInfo, [], new byte[0x14]);
            Assert.Equal(list, Serve(command, ScriptedContentManagerPc.SendObjectMetadata, []));
        });
        await BothSidesAsync(pc, console, PcSide());
        Assert.Equal("content manager: connected; last operation MTP 0x9515, last code 0x2001, last event 0xC105", Line);

        async Task PcSide()
        {
            await pc.ConnectAsync(port);
            await pc.OperationAsync(ScriptedContentManagerPc.OpenSession, [1]);
            (ushort code, uint[] parameters) = await pc.ReadEventAsync();
            Assert.Equal((ScriptedContentManagerPc.EventCount, 1u, 10u), (code, parameters[0], parameters[1]));
            await pc.OperationAsync(ScriptedContentManagerPc.SendNumOfObject, [parameters[0], 3]);
            (code, parameters) = await pc.ReadEventAsync();
            Assert.Equal((ScriptedContentManagerPc.EventList, 2u, 1), (code, parameters[0], parameters.Length));
            Assert.Equal(0x14, (await pc.OperationAsync(ScriptedContentManagerPc.GetBrowseInfo, [parameters[0]])).Data.Length);
            await pc.OperationAsync(ScriptedContentManagerPc.SendObjectMetadata, [parameters[0]], list);
        }
    }

    private static string ConsoleLine(Emulator emulator) => Assert.Single(
        Core.Capture.CaptureContext.Describe(emulator, "start").Split('\n').Select(line => line.TrimEnd('\r')),
        line => line.StartsWith("content manager console:", StringComparison.Ordinal));

    /// <summary>The F8 capture tells the Wi-Fi state the connection needs and where it comes from: the shell's, where
    /// libmtp runs, also with the application's capture.</summary>
    [Fact]
    public void TheCaptureTellsTheWifiState()
    {
        Assert.Equal("content manager console: Wi-Fi on; state: the default, nothing in the registry", ConsoleLine(_harness.Emu));
        Assert.Equal(0, Configure(_harness.Emu, 0));
        Assert.Equal($"content manager console: Wi-Fi off; state: request 0 of process 0x{_harness.Emu.Pid:X}", ConsoleLine(_application));
        Assert.Equal(0, Configure(_application, 3));
        Assert.Equal($"content manager console: Wi-Fi off (airplane mode); state: request 3 of process 0x{_application.Pid:X}", ConsoleLine(_harness.Emu));
        NetConfig.Current = NetConfig.Off;
        Assert.Equal("content manager console: no network (--net=real turns it on)", ConsoleLine(_harness.Emu));
    }

    private static SystemServicesVsh ServicesOf(Emulator process) => process.Hle.Modules.OfType<SystemServicesVsh>().Single();

    private static int Configure(Emulator process, int request)
    {
        using (ProcessScope.Enter(process.Pid))
        {
            return HleHarness.Call(ServicesOf(process), "sceWlanSetConfiguration", request);
        }
    }

    private static int StateOf(Emulator process) => HleHarness.Call(ServicesOf(process), "sceWlanGetConfiguration");

    /// <summary>One Wi-Fi chip, one state: airplane mode turned on in Settings is what the shell's MTP library reads, and
    /// the shell's callback hears of it (SceWlanBt 3.74 0x81000A00).</summary>
    [Fact]
    public void AirplaneModeOfOneProcessIsSeenByAnother()
    {
        const int On = 9, Flight = 2;
        _harness.OnGuest(_ =>
        {
            int callback = HleHarness.Call(_harness.Module<ThreadMgr>(), "sceKernelCreateCallback", "wlan", 0u, 0x81000001u, 0u);
            Assert.Equal(0, HleHarness.Call(ServicesOf(_harness.Emu), "sceWlanRegisterCallback", callback));
            Callback notified = _harness.Emu.Kernel.Objects.Get<Callback>(callback)!;
            Assert.Equal(0, Configure(_application, 3));
            Assert.Equal(Flight, StateOf(_harness.Emu));
            Assert.Equal((1, Flight), (notified.NotifyCount, notified.NotifyArg));
            Assert.Equal(0, Configure(_harness.Emu, 2));
            Assert.Equal(On, StateOf(_application));
            Assert.Equal((2, On), (notified.NotifyCount, notified.NotifyArg));
        });
    }

    /// <summary>The driver has two callback slots for the whole system (0x810007DC); a process that ends gives its own
    /// back.</summary>
    [Fact]
    public void TheTwoWifiCallbackSlotsAreTheSystems()
    {
        const int NoSlot = unchecked((int)0x80418005);
        ConstructorInfo constructor = typeof(Emulator).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(c => c.GetParameters().Length == 2 && c.GetParameters()[0].ParameterType == typeof(Emulator));
        using var third = (Emulator)constructor.Invoke([_harness.Emu, null]);
        Assert.Equal(0, Register(_harness.Emu));
        Assert.Equal(0, Register(_application));
        Assert.Equal(NoSlot, Register(third));
        _application.Terminate("ended by the test");
        Assert.Equal(0, Register(third));

        static int Register(Emulator process)
        {
            using (ProcessScope.Enter(process.Pid))
            {
                return HleHarness.Call(ServicesOf(process), "sceWlanRegisterCallback", 0x40010001);
            }
        }
    }

    /// <summary>The driver starts from the registry (SceWlanBt 3.74 0x81008388): the Wi-Fi switch and airplane mode of the
    /// last session hold, and ending airplane mode brings back a Wi-Fi that was on. -1: never written.</summary>
    [Theory]
    [InlineData(-1, 1, 2, 9)]
    [InlineData(1, 1, 2, 9)]
    [InlineData(0, 1, 2, 0)]
    [InlineData(0, 0, 0, 0)]
    [InlineData(1, 0, 9, 9)]
    public void TheWifiStateStartsFromTheRegistry(int wifi, int airplane, int atStart, int afterAirplane)
    {
        WriteRegistry(wifi, airplane);
        Assert.Equal(atStart, StateOf(_harness.Emu));
        Assert.Contains("; state: the registry", ConsoleLine(_harness.Emu));
        Assert.Equal(0, Configure(_harness.Emu, 2));
        Assert.Equal(afterAirplane, StateOf(_application));
    }

    /// <summary>The neighbour: without the host's network neither the registry nor another process changes the word.</summary>
    [Fact]
    public void WithoutTheHostNetworkEachProcessKeepsItsLastRequestAsBefore()
    {
        NetConfig.Current = NetConfig.Off;
        WriteRegistry(0, 1);
        Assert.Equal(0, StateOf(_harness.Emu));
        Assert.Equal(0, Configure(_application, 3));
        Assert.Equal(3, StateOf(_application));
        Assert.Equal(0, StateOf(_harness.Emu));
    }

    private void WriteRegistry(int wifi, int airplane)
    {
        var registry = Core.Firmware.Registry.For(_harness.Root);
        registry.Define("/CONFIG/NET/wifi_flag", Core.Firmware.Registry.KeyType.Int, 4);
        registry.Define("/CONFIG/SYSTEM/flight_mode", Core.Firmware.Registry.KeyType.Int, 4);
        if (wifi >= 0)
        {
            Assert.True(registry.SetInt("/CONFIG/NET", "wifi_flag", wifi));
        }

        Assert.True(registry.SetInt("/CONFIG/SYSTEM", "flight_mode", airplane));
    }

    /// <summary>The F8 capture says why a search found nobody: no program of this computer listens on the port, or one does
    /// and has not answered.</summary>
    [Fact]
    public void TheCaptureTellsWhyTheSearchFoundNobody()
    {
        using var silent = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;
        int search = CallNet("sceNetSocket", LibmtpSocket, 2, 2, 0);
        byte[] request = "SRCH3 * HTTP/1.1\r\n\r\n"u8.ToArray();
        Assert.Equal(request.Length, CallNet("sceNetSendto", search, Bytes(request), (uint)request.Length, 0, Address(IPAddress.Broadcast, port), 16u));
        Assert.EndsWith($"; search: a program of this computer listens on port {port} and has not answered", ConsoleLine(_harness.Emu));
        silent.Dispose();
        Assert.EndsWith($"; search: no program of this computer listens on port {port}", ConsoleLine(_harness.Emu));
        Assert.Equal(0, CallNet("sceNetSocketClose", search));
        Assert.DoesNotContain("; search:", ConsoleLine(_harness.Emu));
    }

    /// <summary>The PC connects to a port the console opens (999): when the host refuses it, the F8 capture says so until
    /// it opens.</summary>
    [Fact]
    public void TheCaptureTellsThatTheConsolesPortWasRefused()
    {
        using var holder = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        holder.ExclusiveAddressUse = true;
        holder.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        holder.Listen(1);
        int port = ((IPEndPoint)holder.LocalEndPoint!).Port;
        int listener = CallNet("sceNetSocket", LibmtpSocket, 2, 1, 0);
        Assert.True(CallNet("sceNetBind", listener, Address(IPAddress.Any, port), 16u) < 0);
        Assert.Contains($"; port {port} refused by this computer (", ConsoleLine(_harness.Emu));
        Assert.Equal(0, CallNet("sceNetBind", listener, Address(IPAddress.Any, 0), 16u));
        Assert.DoesNotContain("refused", ConsoleLine(_harness.Emu));
    }

    /// <summary>The search goes to the whole network and also straight to this computer: a PC program running next to the
    /// emulator is found with no network connected (libmtp keeps one entry per PC id, 0x8100A54C). With an allow list it
    /// goes to the listed addresses only. Checked without sending: a test never writes to the network.</summary>
    [Fact]
    public void TheSearchAlsoGoesToThisComputer()
    {
        MethodInfo? addresses = typeof(NetConfig).GetMethod("SearchAddresses", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.True(addresses != null, "the search only goes to the broadcast address");
        Assert.Equal("255.255.255.255 127.0.0.1", Destinations(new NetConfig(NetMode.Real)));
        Assert.Equal("127.0.0.1", Destinations(s_localOnly));
        Assert.Equal("192.0.2.1", Destinations(new NetConfig(NetMode.Real, ["192.0.2.1"])));

        string Destinations(NetConfig config) => string.Join(' ', (IEnumerable<IPAddress>)addresses!.Invoke(config, null)!);
    }

    /// <summary>A name that comes from the PC never reaches a file outside the console's own folders.</summary>
    [Theory]
    [InlineData("ux0:../../outside.txt")]
    [InlineData("ux0:video/../../../outside.txt")]
    [InlineData("ux0:..\\..\\outside.txt")]
    [InlineData("ux0:/outside.txt")]
    [InlineData("ux0:C:/outside.txt")]
    [InlineData("ux0:video/../C:\\outside.txt")]
    [InlineData("ux0://server/share/outside.txt")]
    public void NamesStayInsideTheDataFolder(string name)
    {
        var files = new Vfs(_harness.Root);
        string ux0 = Path.GetFullPath(files.Resolve("ux0:")!).TrimEnd(Path.DirectorySeparatorChar);
        foreach (bool forWrite in new[] { false, true })
        {
            if (files.Resolve(name, forWrite) is { } resolved)
            {
                Assert.StartsWith(ux0 + Path.DirectorySeparatorChar, Path.GetFullPath(resolved));
            }
        }
    }
}
