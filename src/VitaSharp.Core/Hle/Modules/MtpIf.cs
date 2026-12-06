using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// SceMtpIf and SceUdcd: the USB device side of the system's MTP service (Content Manager). The shell's libmtp.suprx
/// (vs0:vsh/common, LLE) starts its MTP device on the USB interface (StartDriver, GetPort, StartPort through its
/// interface table) and its device thread then polls IsConnected and waits for a host with WaitConnect(port, 1 s) in a
/// loop. By default no cable is plugged in, as a PS Vita alone: with the port up but no host, the shell's SceMtpService
/// IPC server stays up and Content Manager shows its connection choices, and nothing is ever transferred.
/// <para>With a host (<see cref="HostServices.UsbHost"/>, <see cref="Util.EnvVars.UsbHost"/>) the cable goes in when the
/// port starts: the host is connected, WaitConnect returns at once, RecvCommand hands its commands over in the 0x24-byte
/// container libmtp 3.74 uses (+0 code, +4 session, +8 transaction, +0xC parameters, +0x20 count), and the responses,
/// data and events go back to it. Only system programs see that cable: a game's SceUdcd answers are the ones without
/// it.</para>
/// </summary>
public sealed partial class MtpIf : HleModule
{
    const int WAIT_TIMEOUT = unchecked((int)0x80028005); // SCE_KERNEL_ERROR_WAIT_TIMEOUT, what libmtp's device loop expects
    const int PortId = 1; // the USB MTP port handle libmtp keeps (any non-zero value)
    const uint HostPollUs = 10_000; // how often a wait for the host's next command looks again
    volatile bool _portStarted;

    /// <summary>The PC on the cable; null = none (the default).</summary>
    UsbMtpHost? Host => Emu.Host.UsbHost;

    [Hle] int sceMtpIfStartDriver(int type) => 0;
    [Hle] int sceMtpIfStopDriver(int type) => 0;

    /// <summary>(int type): the port handle of the interface (0 = none, which libmtp reports as "unable to hook I/F").</summary>
    [Hle] int sceMtpIfGetPort(int type) => PortId;

    /// <summary>(int port): the port is up; a host on the cable enumerates the device now.</summary>
    [Hle]
    int sceMtpIfStartPort(int port)
    {
        _portStarted = true;
        Host?.Plug();
        return 0;
    }

    [Hle]
    int sceMtpIfStopPort(int port)
    {
        _portStarted = false;
        return 0;
    }

    /// <summary>(int port): 1 once a host has enumerated the device; without a host, never.</summary>
    [Hle] int sceMtpIfIsConnected(int port) => Host is { Connected: true } ? 1 : 0;

    /// <summary>(int port, unsigned timeout_us): waits for a host; with none it times out (0 waits while the port is
    /// started); a connected host returns at once.</summary>
    [Hle]
    int sceMtpIfWaitConnect(int port, uint timeoutUs)
    {
        if (Host is { Connected: true })
        {
            return 0;
        }

        if (timeoutUs != 0)
        {
            Kernel.Wait.Sleep(timeoutUs);
            return Host is { Connected: true } ? 0 : WAIT_TIMEOUT;
        }

        while (_portStarted && Host is not { Connected: true })
        {
            Kernel.Wait.Sleep(100_000);
        }

        return Host is { Connected: true } ? 0 : WAIT_TIMEOUT;
    }

    [Hle] int sceMtpIfReset(int port) => 0;
    [Hle] int sceMtpIfChangePhase(int port, int phase) => 0;
    [Hle] int sceMtpIfCancelTransfer(int port) => 0;

    // transfers need a host: without a connection they fail
    const int NOT_CONNECTED = unchecked((int)0x80540001);

    // the host went away during a transfer (libmtp 3.74's own "disconnected": the USB thread then skips its cable check)
    const int HOST_DISCONNECTED = unchecked((int)0x80543607);

    /// <summary>(int port, SceMtpIfOperation *operation): the host's next command, waited for while it stays
    /// connected.</summary>
    [Hle]
    int sceMtpIfRecvCommand(int port, uint buf, uint size)
    {
        if (Host is not { } host)
        {
            return NOT_CONNECTED;
        }

        MtpContainer command;
        while (!host.TryTakeCommand(out command))
        {
            if (!host.Connected)
            {
                return HOST_DISCONNECTED;
            }

            Kernel.Wait.Sleep(HostPollUs);
        }

        WriteContainer(buf, command);
        return 0;
    }

    /// <summary>(int port, const SceMtpIfOperation *response): the response goes to the host.</summary>
    [Hle]
    int sceMtpIfSendResponse(int port, uint buf, uint size)
    {
        if (Host is not { } host)
        {
            return NOT_CONNECTED;
        }

        if (!host.Connected)
        {
            return HOST_DISCONNECTED;
        }

        host.Receive(ReadContainer(buf));
        return 0;
    }

    /// <summary>(int port, const void *data, unsigned size, param): the data phase to the host; the size sent.</summary>
    [Hle]
    int sceMtpIfSendDataWithParam(int port, uint buf, uint size, uint param)
    {
        if (Host is not { } host)
        {
            return NOT_CONNECTED;
        }

        if (!host.Connected)
        {
            return HOST_DISCONNECTED;
        }

        host.ReceiveData((int)size);
        return (int)size;
    }

    /// <summary>(int port, void *data, unsigned size, param): the data phase from the host; the scripted host sends
    /// none.</summary>
    [Hle]
    int sceMtpIfRecvDataWithParam(int port, uint buf, uint size, uint param)
    {
        if (Host is not { } host)
        {
            return NOT_CONNECTED;
        }

        return host.Connected ? 0 : HOST_DISCONNECTED;
    }

    /// <summary>(int port, const void *event, unsigned size): an event on the interrupt pipe.</summary>
    [Hle]
    int sceMtpIfSendEvent(int port, uint buf, uint size)
    {
        if (Host is not { } host)
        {
            return NOT_CONNECTED;
        }

        return host.Connected ? 0 : HOST_DISCONNECTED;
    }

    static void WriteContainer(uint address, MtpContainer container)
    {
        GuestMemory.Write(address, container.Code);
        GuestMemory.Write(address + 2, (ushort)0);
        GuestMemory.W32(address + 4, container.SessionId);
        GuestMemory.W32(address + 8, container.TransactionId);
        for (int i = 0; i < MtpContainer.MaxParameters; i++)
        {
            uint value = i < container.Parameters.Length ? container.Parameters[i] : 0;
            GuestMemory.W32(address + 0xC + (uint)(i * 4), value);
        }

        GuestMemory.W32(address + 0x20, (uint)container.Parameters.Length);
    }

    static MtpContainer ReadContainer(uint address)
    {
        uint count = Math.Min(GuestMemory.R32(address + 0x20), (uint)MtpContainer.MaxParameters);
        uint[] parameters = new uint[count];
        for (int i = 0; i < parameters.Length; i++)
        {
            parameters[i] = GuestMemory.R32(address + 0xC + (uint)(i * 4));
        }

        return new MtpContainer(GuestMemory.Read<ushort>(address), GuestMemory.R32(address + 4),
            GuestMemory.R32(address + 8), parameters);
    }

    // ---- SceUdcd (USB device controller): cable unplugged, controller deactivated
    const int UDCD_CABLE_DISCONNECTED = 0x10, UDCD_DEACTIVATED = 0x100;
    const int UDCD_CABLE_CONNECTED = 0x20, UDCD_ACTIVATED = 0x200;

    /// <summary>Whether the caller sees the host's cable: only system programs (the SceUdcd syscalls check the access
    /// control manager), so a game's answers never change.</summary>
    bool CableSeen => Host is { CablePlugged: true } && Emu.Access.IsSystemProgram;

    /// <summary>(SceUdcdDeviceState *state): +0 state, +4 cable, +8 connection, +0xC use_usb_charging (vitasdk udcd.h).
    /// With the host's cable, as the SceUdcd 3.74 syscall writes it: +0 the state's 0x3000 bits, +4 its activation bits
    /// (0x200 activated), +8 its cable bits (0x20 connected: libmtp's cable check), +0xC no USB charging.</summary>
    [Hle]
    int sceUdcdGetDeviceState(uint state)
    {
        if (state == 0)
        {
            return unchecked((int)0x80243002); // SCE_UDCD_ERROR_INVALID_ARGUMENT
        }

        if (CableSeen)
        {
            GuestMemory.W32(state, 0);
            GuestMemory.W32(state + 4, UDCD_ACTIVATED);
            GuestMemory.W32(state + 8, UDCD_CABLE_CONNECTED);
            GuestMemory.W32(state + 12, 0);
            return 0;
        }

        GuestMemory.W32(state, UDCD_CABLE_DISCONNECTED | UDCD_DEACTIVATED);
        GuestMemory.W32(state + 4, UDCD_CABLE_DISCONNECTED);
        GuestMemory.W32(state + 8, 0);
        GuestMemory.W32(state + 12, 0);
        return 0;
    }

    /// <summary>(SceUdcdWaitParam *param, int timeout): the state waited for (a cable, a host) never comes without a
    /// host; with the host's cable it is there.</summary>
    [Hle]
    int sceUdcdWaitState(uint param, int timeoutUs)
    {
        if (CableSeen)
        {
            return 0;
        }

        Kernel.Wait.Sleep(timeoutUs > 0 ? (uint)timeoutUs : 100_000u);
        return unchecked((int)0x80243008); // SCE_UDCD_ERROR_WAIT_TIMEOUT
    }

    /// <summary>(void): the MTP service resets the controller when it starts (bootimage SceUdcd: only the system
    /// software may, then the current driver is stopped). With the controller already deactivated there is nothing to
    /// stop.</summary>
    [Hle("sceUdcd_F1A3690B", Nid = 0xF1A3690B, Library = "SceUdcd")] int sceUdcdResetCurrent() => 0;

    [Hle] int sceUdcdRegisterCallback(uint callback, int mask) => 0;
    [Hle] int sceUdcdUnregisterCallback(uint callback) => 0;
}
