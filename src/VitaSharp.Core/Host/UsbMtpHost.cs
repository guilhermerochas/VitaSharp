using System.Collections.Concurrent;

namespace VitaSharp.Core.Host;

/// <summary>An MTP operation or response as libmtp passes it to SceMtpIf (0x24 bytes, libmtp 3.74's
/// mtpUtilSetMtpResponse and its network responder's request reader): +0 the 16-bit code, +4 the session id, +8 the
/// transaction id, +0xC up to five parameters, +0x20 how many of them are used.</summary>
public readonly record struct MtpContainer(ushort Code, uint SessionId, uint TransactionId, uint[] Parameters)
{
    /// <summary>The size of the container in guest memory.</summary>
    public const uint Size = 0x24;

    /// <summary>At most five parameters fit.</summary>
    public const int MaxParameters = 5;
}

/// <summary>
/// The PC at the other end of the USB cable, as the system's MTP service (Content Manager over USB) sees it through
/// SceMtpIf and SceUdcd. Off by default (no host: the Vita alone, cable unplugged); <see cref="Util.EnvVars.UsbHost"/>
/// plugs one in. The host enumerates the device when its MTP port starts and sends commands in order, as a PC's MTP
/// initiator does (GetDeviceInfo, then OpenSession); the responses and data the Vita sends back are kept, and the session
/// is open once an OpenSession is answered OK. Only the transport is emulated: nothing here talks to a real PC.
/// </summary>
public sealed class UsbMtpHost
{
    /// <summary>MTP's GetDeviceInfo operation.</summary>
    public const ushort GetDeviceInfo = 0x1001;

    /// <summary>MTP's OpenSession operation (parameter 1: the session id).</summary>
    public const ushort OpenSession = 0x1002;

    /// <summary>MTP's CloseSession operation.</summary>
    public const ushort CloseSession = 0x1003;

    /// <summary>MTP's "OK" response code.</summary>
    public const ushort ResponseOk = 0x2001;

    private readonly ConcurrentQueue<MtpContainer> _commands = new();
    private readonly ConcurrentQueue<MtpContainer> _responses = new();
    private readonly List<MtpContainer> _sent = [];
    private readonly Lock _lock = new();
    private uint _nextTransaction;
    private int _commandsDelivered;
    private int _responsesReceived;
    private long _dataBytesReceived;

    /// <summary>Whether the cable is plugged in (the device side sees a cable and is activated).</summary>
    public bool CablePlugged { get; private set; }

    /// <summary>Whether the host has enumerated the MTP device (SceMtpIf's IsConnected).</summary>
    public bool Connected { get; private set; }

    /// <summary>The open MTP session's id; 0 = no session.</summary>
    public uint SessionId { get; private set; }

    /// <summary>Commands the device has taken (sceMtpIfRecvCommand).</summary>
    public int CommandsDelivered => Volatile.Read(ref _commandsDelivered);

    /// <summary>Responses the device has sent (sceMtpIfSendResponse).</summary>
    public int ResponsesReceived => Volatile.Read(ref _responsesReceived);

    /// <summary>Bytes of data-phase payload the device has sent.</summary>
    public long DataBytesReceived => Interlocked.Read(ref _dataBytesReceived);

    /// <summary>A host that plugs in when the device's MTP port starts and opens a session (GetDeviceInfo, then
    /// OpenSession 1), the way a PC's MTP initiator starts.</summary>
    public static UsbMtpHost SessionOpener()
    {
        var host = new UsbMtpHost();
        host.Queue(GetDeviceInfo);
        host.Queue(OpenSession, 1);
        return host;
    }

    /// <summary>The host from <see cref="Util.EnvVars.UsbHost"/>: "mtp" = <see cref="SessionOpener"/>; unset or anything
    /// else = none.</summary>
    public static UsbMtpHost? FromEnvironment(string variable)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        if (string.Equals(value?.Trim(), "mtp", StringComparison.OrdinalIgnoreCase))
        {
            return SessionOpener();
        }

        return null;
    }

    /// <summary>The cable goes in and the host enumerates the device.</summary>
    public void Plug()
    {
        CablePlugged = true;
        Connected = true;
    }

    /// <summary>The cable comes out: the session ends with it.</summary>
    public void Unplug()
    {
        Connected = false;
        CablePlugged = false;
        SessionId = 0;
    }

    /// <summary>Queues a command with the next transaction id (the session's, or 0 before OpenSession).</summary>
    public void Queue(ushort code, params uint[] parameters)
    {
        if (parameters.Length > MtpContainer.MaxParameters)
        {
            throw new ArgumentOutOfRangeException(nameof(parameters), "an MTP container holds at most five parameters");
        }

        uint transaction;
        lock (_lock)
        {
            transaction = _nextTransaction;
            _nextTransaction++;
        }

        uint session = code == OpenSession ? 0 : SessionId;
        _commands.Enqueue(new MtpContainer(code, session, transaction, parameters));
    }

    /// <summary>The next command for the device; false = none waiting.</summary>
    public bool TryTakeCommand(out MtpContainer command)
    {
        if (!Connected || !_commands.TryDequeue(out command))
        {
            command = default;
            return false;
        }

        lock (_lock)
        {
            _sent.Add(command);
        }

        Interlocked.Increment(ref _commandsDelivered);
        return true;
    }

    /// <summary>The device answers: an OK to OpenSession opens the session, an OK to CloseSession closes it.</summary>
    public void Receive(MtpContainer response)
    {
        _responses.Enqueue(response);
        Interlocked.Increment(ref _responsesReceived);
        MtpContainer? request = null;
        lock (_lock)
        {
            int index = _sent.FindIndex(sent => sent.TransactionId == response.TransactionId);
            if (index >= 0)
            {
                request = _sent[index];
                _sent.RemoveAt(index);
            }
        }

        if (request is not { } answered || response.Code != ResponseOk)
        {
            return;
        }

        if (answered.Code == OpenSession && answered.Parameters.Length > 0)
        {
            SessionId = answered.Parameters[0];
        }
        else if (answered.Code == CloseSession)
        {
            SessionId = 0;
        }
    }

    /// <summary>The device sends data-phase payload.</summary>
    public void ReceiveData(int bytes)
    {
        Interlocked.Add(ref _dataBytesReceived, bytes);
    }

    /// <summary>The responses received so far, oldest first (taken).</summary>
    public bool TryTakeResponse(out MtpContainer response) => _responses.TryDequeue(out response);

    /// <summary>The F8 capture's line for the USB port (Capture/CaptureContext.cs): cable, host, MTP session.</summary>
    public static string CaptureLine(UsbMtpHost? host)
    {
        if (host == null)
        {
            return "usb: cable unplugged, host none, mtp session closed (no USB host emulated: VITASHARP_USB_HOST unset)";
        }

        string cable = host.CablePlugged ? "plugged" : "unplugged";
        string connection = host.Connected ? "mtp (connected)" : "mtp (waiting for the device's port)";
        string session = host.SessionId != 0 ? $"open (id {host.SessionId})" : "closed";
        return $"usb: cable {cable}, host {connection}, mtp session {session}, commands {host.CommandsDelivered}, " +
               $"responses {host.ResponsesReceived}, data {host.DataBytesReceived} bytes";
    }
}
