using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using VitaSharp.Core;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Io;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// Content Manager over Wi-Fi: the protocol runs in the firmware (libmtp), so these tests cover what it needs from the
/// emulated console, against a scripted PC (<see cref="ScriptedContentManagerPc"/>) on 127.0.0.1. Every test runs with
/// an allow list of localhost: nothing is announced to, or opened on, the network. The console's side makes libmtp's
/// calls itself (libmtp needs the running shell).
/// </summary>
[Collection("guest")]
public sealed class ContentManagerWifiTests : IDisposable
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
        Assert.Equal("605", Ask(pairing, "REGISTER * HTTP/1.1\r\npin-code:00000000\r\n\r\n"));
        Assert.Equal("content manager: no PC; last operation REGISTER, last code 605", Line);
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
        Task console = Task.Run(() =>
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
                        Assert.Equal(9u, ReadPacket(command).Type);
                        stored = ReadPacket(command).Payload[4..];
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

    private static string ConsoleLine(Emulator emulator) => Assert.Single(
        Core.Capture.CaptureContext.Describe(emulator, "start").Split('\n').Select(line => line.TrimEnd('\r')),
        line => line.StartsWith("content manager console:", StringComparison.Ordinal));

    /// <summary>The F8 capture tells the Wi-Fi state the connection needs: the shell's, where libmtp runs, also with the
    /// application's capture.</summary>
    [Fact]
    public void TheCaptureTellsTheWifiState()
    {
        SystemServicesVsh services = _harness.Module<SystemServicesVsh>();
        Assert.Equal("content manager console: Wi-Fi on", ConsoleLine(_harness.Emu));
        Assert.Equal(0, HleHarness.Call(services, "sceWlanSetConfiguration", 0));
        Assert.Equal("content manager console: Wi-Fi off", ConsoleLine(_application));
        Assert.Equal(0, HleHarness.Call(services, "sceWlanSetConfiguration", 3));
        Assert.Equal("content manager console: Wi-Fi off (airplane mode)", ConsoleLine(_harness.Emu));
        NetConfig.Current = NetConfig.Off;
        Assert.Equal("content manager console: no network (--net=real turns it on)", ConsoleLine(_harness.Emu));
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
