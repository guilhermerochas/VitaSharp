using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// SceMtpIf and SceUdcd, the USB device side of the system's MTP service (Content Manager over USB), as libmtp 3.74's
/// USB thread drives them (study only): sceUdcdWaitState, then sceMtpIfWaitConnect, then RecvCommand / SendResponse
/// pairs with the 0x24-byte operation container (+0 code, +4 session, +8 transaction, +0xC parameters, +0x20 count),
/// and sceUdcdGetDeviceState's cable bits at +8 (0x20 = connected). Without a host everything is as on a PS Vita
/// alone; with the scripted host the session opens through the same calls; a game never sees the cable.
/// </summary>
[Collection("guest")]
public sealed class MtpIfTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int WaitTimeout = unchecked((int)0x80028005);
    private const int NotConnected = unchecked((int)0x80540001);
    private const int UdcdWaitTimeout = unchecked((int)0x80243008);

    private readonly HleHarness _harness = new(fixture, "mtpif");

    public void Dispose() => _harness.Dispose();

    private MtpIf Port => _harness.Module<MtpIf>();

    private void RunAsSystemProgram()
    {
        byte[] capability = new byte[ProgramAccess.CapabilitySize];
        capability[0] = 0x40;
        _harness.Emu.Access = new ProgramAccess(0x2800000000000025UL, capability, false);
        Assert.True(_harness.Emu.Access.IsSystemProgram);
    }

    private void RunAsGame()
    {
        _harness.Emu.Access = new ProgramAccess(0x2100000000000001UL, new byte[ProgramAccess.CapabilitySize], false);
        Assert.False(_harness.Emu.Access.IsSystemProgram);
    }

    private (uint State, uint Activation, uint Cable, uint Charging) DeviceState()
    {
        uint state = _harness.Alloc(0x18);
        Assert.Equal(0, Call(Port, "sceUdcdGetDeviceState", state));
        return (GuestMemory.R32(state), GuestMemory.R32(state + 4), GuestMemory.R32(state + 8),
            GuestMemory.R32(state + 12));
    }

    private static MtpContainer ReadContainer(uint address)
    {
        uint count = GuestMemory.R32(address + 0x20);
        uint[] parameters = new uint[Math.Min(count, (uint)MtpContainer.MaxParameters)];
        for (int i = 0; i < parameters.Length; i++)
        {
            parameters[i] = GuestMemory.R32(address + 0xC + (uint)(i * 4));
        }

        return new MtpContainer(GuestMemory.Read<ushort>(address), GuestMemory.R32(address + 4), GuestMemory.R32(address + 8),
            parameters);
    }

    /// <summary>What libmtp's mtpUtilSetMtpResponse writes: the code, the request's session and transaction, no
    /// parameters.</summary>
    private static void WriteResponse(uint address, ushort code, MtpContainer request)
    {
        GuestMemory.Write(address, code);
        GuestMemory.W32(address + 4, request.SessionId);
        GuestMemory.W32(address + 8, request.TransactionId);
        GuestMemory.W32(address + 0x20, 0);
    }

    [Fact]
    public void AScriptedUsbHostOpensASessionThroughTheMtpPort()
    {
        RunAsSystemProgram();
        var host = UsbMtpHost.SessionOpener();
        _harness.Emu.Host.UsbHost = host;
        Assert.Equal(0, Call(Port, "sceMtpIfStartDriver", 1));
        int port = Call(Port, "sceMtpIfGetPort", 1);
        Assert.NotEqual(0, port);
        Assert.Equal(0, Call(Port, "sceMtpIfStartPort", port));

        // the cable: activated (+4 0x200) and connected (+8 0x20), what libmtp's cable check reads
        (uint _, uint activation, uint cable, uint _) = DeviceState();
        Assert.Equal(0x200u, activation);
        Assert.Equal(0x20u, cable & 0x30);
        uint waitParam = _harness.Alloc(0x18);
        GuestMemory.W32(waitParam + 4, 0x200);
        Assert.Equal(0, Call(Port, "sceUdcdWaitState", waitParam, 1_000_000));
        Assert.Equal(1, Call(Port, "sceMtpIfIsConnected", port));
        Assert.Equal(0, Call(Port, "sceMtpIfWaitConnect", port, 1_000_000u));

        uint request = _harness.Alloc(MtpContainer.Size);
        uint response = _harness.Alloc(MtpContainer.Size);
        Assert.Equal(0, Call(Port, "sceMtpIfRecvCommand", port, request, MtpContainer.Size));
        MtpContainer deviceInfo = ReadContainer(request);
        Assert.Equal(UsbMtpHost.GetDeviceInfo, deviceInfo.Code);
        WriteResponse(response, UsbMtpHost.ResponseOk, deviceInfo);
        Assert.Equal(0, Call(Port, "sceMtpIfSendResponse", port, response, MtpContainer.Size));

        Assert.Equal(0, Call(Port, "sceMtpIfRecvCommand", port, request, MtpContainer.Size));
        MtpContainer openSession = ReadContainer(request);
        Assert.Equal(UsbMtpHost.OpenSession, openSession.Code);
        Assert.Equal(new uint[] { 1 }, openSession.Parameters);
        Assert.NotEqual(deviceInfo.TransactionId, openSession.TransactionId);
        WriteResponse(response, UsbMtpHost.ResponseOk, openSession);
        Assert.Equal(0, Call(Port, "sceMtpIfSendResponse", port, response, MtpContainer.Size));

        Assert.Equal(1u, host.SessionId);
        Assert.Equal(2, host.CommandsDelivered);
        Assert.Equal(2, host.ResponsesReceived);
        Assert.True(host.TryTakeResponse(out MtpContainer first));
        Assert.Equal(UsbMtpHost.ResponseOk, first.Code);
        Assert.Equal(deviceInfo.TransactionId, first.TransactionId);
        const string Line = "usb: cable plugged, host mtp (connected), mtp session open (id 1), commands 2, responses 2, data 0 bytes";
        Assert.Equal(Line, UsbMtpHost.CaptureLine(host));
        Assert.Contains(Line, CaptureContext.Describe(_harness.Emu, "stop"));
    }

    [Fact]
    public void WithoutAHostThePortAnswersAsAVitaAlone()
    {
        RunAsSystemProgram();
        Assert.Null(_harness.Emu.Host.UsbHost);
        int port = Call(Port, "sceMtpIfGetPort", 1);
        Assert.Equal(0, Call(Port, "sceMtpIfStartPort", port));
        Assert.Equal(0, Call(Port, "sceMtpIfIsConnected", port));
        Assert.Equal(WaitTimeout, Call(Port, "sceMtpIfWaitConnect", port, 1u));
        uint buffer = _harness.Alloc(MtpContainer.Size);
        Assert.Equal(NotConnected, Call(Port, "sceMtpIfRecvCommand", port, buffer, MtpContainer.Size));
        Assert.Equal(NotConnected, Call(Port, "sceMtpIfSendResponse", port, buffer, MtpContainer.Size));
        Assert.Equal(NotConnected, Call(Port, "sceMtpIfSendDataWithParam", port, buffer, 4u, 0u));
        Assert.Equal(NotConnected, Call(Port, "sceMtpIfRecvDataWithParam", port, buffer, 4u, 0u));
        Assert.Equal(NotConnected, Call(Port, "sceMtpIfSendEvent", port, buffer, 4u));
        Assert.Equal((0x110u, 0x10u, 0u, 0u), DeviceState());
        Assert.Equal(UdcdWaitTimeout, Call(Port, "sceUdcdWaitState", _harness.Alloc(0x18), 1));
        Assert.Equal(0, Call(Port, "sceMtpIfStopPort", port));
        Assert.StartsWith("usb: cable unplugged, host none, mtp session closed", UsbMtpHost.CaptureLine(null));
        Assert.Contains("usb: cable unplugged, host none, mtp session closed", CaptureContext.Describe(_harness.Emu, "stop"));
    }

    [Fact]
    public void AGameNeverSeesTheHostsCable()
    {
        var host = UsbMtpHost.SessionOpener();
        _harness.Emu.Host.UsbHost = host;
        RunAsSystemProgram();
        Assert.Equal(0, Call(Port, "sceMtpIfStartPort", Call(Port, "sceMtpIfGetPort", 1)));
        Assert.True(host.CablePlugged);
        RunAsGame();
        Assert.Equal((0x110u, 0x10u, 0u, 0u), DeviceState());
        Assert.Equal(UdcdWaitTimeout, Call(Port, "sceUdcdWaitState", _harness.Alloc(0x18), 1));
    }

    [Fact]
    public void UnpluggingEndsTheSessionAndTheTransfers()
    {
        RunAsSystemProgram();
        var host = UsbMtpHost.SessionOpener();
        _harness.Emu.Host.UsbHost = host;
        int port = Call(Port, "sceMtpIfGetPort", 1);
        Assert.Equal(0, Call(Port, "sceMtpIfStartPort", port));
        uint request = _harness.Alloc(MtpContainer.Size);
        Assert.Equal(0, Call(Port, "sceMtpIfRecvCommand", port, request, MtpContainer.Size));
        host.Unplug();
        Assert.Equal(0, Call(Port, "sceMtpIfIsConnected", port));
        Assert.Equal(unchecked((int)0x80543607), Call(Port, "sceMtpIfRecvCommand", port, request, MtpContainer.Size));
        Assert.Equal(0u, host.SessionId);
        Assert.StartsWith("usb: cable unplugged, host mtp (waiting", UsbMtpHost.CaptureLine(host));
    }

    [Fact]
    public void TheHostOnlyComesFromTheVariable()
    {
        Assert.Null(UsbMtpHost.FromEnvironment("VITASHARP_TEST_USB_HOST_UNSET"));
        Environment.SetEnvironmentVariable("VITASHARP_TEST_USB_HOST_SET", "mtp");
        try
        {
            var host = UsbMtpHost.FromEnvironment("VITASHARP_TEST_USB_HOST_SET");
            Assert.NotNull(host);
            Assert.False(host.CablePlugged);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VITASHARP_TEST_USB_HOST_SET", null);
        }
    }
    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("off")]
    [InlineData("none")]
    [InlineData("mtpx")]
    public void AnyOtherValueOfTheVariableLeavesTheCableUnplugged(string value)
    {
        const string Variable = "VITASHARP_TEST_USB_HOST_OTHER";
        Environment.SetEnvironmentVariable(Variable, value);
        try
        {
            Assert.Null(UsbMtpHost.FromEnvironment(Variable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, null);
        }
    }

    [Fact]
    public void WithoutTheUsbHostVariableNothingChangesForTheSystemNorForAGame()
    {
        Assert.Equal("VITASHARP_USB_HOST", VitaSharp.Core.Util.EnvVars.UsbHost);
        if (Environment.GetEnvironmentVariable(VitaSharp.Core.Util.EnvVars.UsbHost) is null)
        {
            Assert.Null(new HostServices().UsbHost);
        }

        Assert.Null(_harness.Emu.Host.UsbHost);
        RunAsSystemProgram();
        int port = Call(Port, "sceMtpIfGetPort", 1);
        RunAsGame();
        Assert.Equal((0x110u, 0x10u, 0u, 0u), DeviceState());
        Assert.Equal(UdcdWaitTimeout, Call(Port, "sceUdcdWaitState", _harness.Alloc(0x18), 1));
        Assert.Equal(0, Call(Port, "sceMtpIfIsConnected", port));
        RunAsSystemProgram();
        Assert.Equal((0x110u, 0x10u, 0u, 0u), DeviceState());
        Assert.Equal(0, Call(Port, "sceMtpIfIsConnected", port));
        Assert.Null(_harness.Emu.Host.UsbHost);
    }
}
