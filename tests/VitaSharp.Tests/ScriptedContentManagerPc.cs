using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.Mtp;

namespace VitaSharp.Tests;

/// <summary>
/// A PC of the Content Manager's Wi-Fi protocol, scripted for the tests and on 127.0.0.1 only: it answers the console's
/// search, its pairing requests and its connection request, then opens the two PTP/IP connections the console waits for
/// and sends MTP operations. Written from the messages libmtp 3.74 sends and expects, with the answers and the order of
/// QCMA 0.4.1, the program most people use.
/// </summary>
internal sealed class ScriptedContentManagerPc : IDisposable
{
    public const string PcName = "Scripted PC", PairingCode = "12345678";

    /// <summary>The capability the PC sends when the session opens, QCMA's: the game formats (Vita, PSP and PlayStation
    /// games, PSP saves, PSM) and the system backup (QCMA's "systemUpdate" function comes with the PC's answers to the
    /// update requests). libmtp 3.74 reads elements "function" with a "type", "format" with a "contentType" and
    /// "option" with a "type" (FUN_81018bfa, FUN_810188f4).</summary>
    public const string Capability = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><capabilityInfo version=\"1.0\">"
        + "<function type=\"game\"><format contentType=\"vitaApp\"/><format contentType=\"PSPGame\"/>"
        + "<format contentType=\"PSPSaveData\"/><format contentType=\"PSGame\"/><format contentType=\"PSMApp\"/></function>"
        + "<function type=\"backup\"><option type=\"systemBackup\"/></function></capabilityInfo>";

    public const ushort OpenSession = MtpInitiator.OpenSession, GetObjectInfo = MtpInitiator.GetObjectInfo, GetObject = MtpInitiator.GetObject,
        SendObjectInfo = MtpInitiator.SendObjectInfo, SendObject = MtpInitiator.SendObject, SendNumOfObject = MtpInitiator.SendNumOfObject,
        GetBrowseInfo = MtpInitiator.GetBrowseInfo, SendObjectMetadata = MtpInitiator.SendObjectMetadata, Done = MtpInitiator.Done;
    public const ushort EventCount = MtpInitiator.EventCount, EventList = MtpInitiator.EventList, EventImport = MtpInitiator.EventImport;
    public const uint DefaultStorage = MtpInitiator.DefaultStorage;

    /// <summary>The status of each answer: a request done, a console accepted, and a code that is wrong or was never asked
    /// for (libmtp 3.74 reads 610 as "invalid pin"; 605 is its "not registered", an answer to CONNECT).</summary>
    private const int Ok = 200, Accepted = 210, WrongCode = 610;

    private readonly UdpClient _search;
    private readonly TcpListener _requests;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<string> _seen = [];
    private readonly Channel<int> _standby = Channel.CreateUnbounded<int>();
    private MtpInitiator? _initiator;

    /// <param name="port">The port of the searches and of the requests; 0 = any free one, for each.</param>
    public ScriptedContentManagerPc(int port = 0)
    {
        _search = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
        _requests = new TcpListener(IPAddress.Loopback, port);
        _requests.Start();
        _ = Task.Run(AnswerSearches);
        _ = Task.Run(AnswerRequests);
    }

    public int BoundSearchPort => ((IPEndPoint)_search.Client.LocalEndPoint!).Port;

    public int RequestPort => ((IPEndPoint)_requests.LocalEndpoint).Port;

    /// <summary>Whether the console made a request ("SRCH3", "SHOWPIN", "REGISTER", "CONNECT", "STANDBY").</summary>
    public bool Saw(string verb)
    {
        lock (_seen)
        {
            return _seen.Contains(verb);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _standby.Writer.TryComplete();
        Vanish();
        _search.Dispose();
        _requests.Stop();
        _stop.Dispose();
    }

    /// <summary>The PC's MTP side, once connected.</summary>
    public MtpInitiator Initiator => _initiator ?? throw new IOException("the scripted PC is not connected");

    /// <summary>The PC goes away in the middle of whatever it was doing.</summary>
    public void Vanish() => _initiator?.Drop();

    /// <summary>Opens the two connections the console waits for.</summary>
    public async Task ConnectAsync(int devicePort)
    {
        var transport = new PtpIpTransport();
        _initiator = new MtpInitiator(transport); // before the connection: Vanish ends it too
        await transport.ConnectAsync(devicePort);
    }

    /// <summary>Connects back as the pairing ends: once the console sent STANDBY and closed its connection, to the port it
    /// gave in CONNECT. QCMA waits a second more; the console must not need it. A console that left and chose the PC again
    /// is connected to again, as QCMA does.</summary>
    public async Task ConnectBackAsync(TimeSpan? limit = null)
    {
        await ConnectAsync(await _standby.Reader.ReadAsync().AsTask().WaitAsync(limit ?? TimeSpan.FromMinutes(2)));
    }

    /// <summary>The next thing the console asks for: its code and its parameters.</summary>
    public async Task<(ushort Code, uint[] Parameters)> ReadEventAsync()
    {
        MtpContainer request = await Initiator.ReceiveEventAsync();
        return (request.Code, request.Parameters);
    }

    /// <summary>Answers the console's request for a file of the PC (0xC107: context, the PC's object, the console's
    /// folder). Returns the handle the console gave the copy.</summary>
    public Task<uint> SendFileAsync(uint folder, MtpObject file, byte[] content) => Initiator.SendFileAsync(folder, file, content);

    /// <summary>Copies a file of the console to the PC.</summary>
    public Task<(MtpObject File, byte[] Content)> ReceiveFileAsync(uint handle) => Initiator.ReceiveFileAsync(handle);

    /// <summary>Runs an MTP operation: the response code and the data the console sent before it.</summary>
    public Task<(ushort Code, byte[] Data)> OperationAsync(ushort operation, uint[] parameters, byte[]? sent = null) =>
        Initiator.OperationAsync(operation, parameters, sent);

    private async Task AnswerSearches()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                UdpReceiveResult search = await _search.ReceiveAsync(_stop.Token);
                Note(Encoding.ASCII.GetString(search.Buffer));
                string answer = "HTTP/1.1 200 OK\r\nhost-id:00112233-4455-6677-8899-aabbccddeeff\r\nhost-type:win\r\n"
                    + $"host-name:{PcName}\r\nhost-mtp-protocol-version:01900010\r\nhost-request-port:{RequestPort}\r\n"
                    + "host-wireless-protocol-version:01000000\r\nhost-supported-device:PS Vita, PS Vita TV\r\n\0";
                await _search.SendAsync(Encoding.ASCII.GetBytes(answer), search.RemoteEndPoint, _stop.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // the test ended
        }
    }

    private async Task AnswerRequests()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient console = await _requests.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(() => AnswerConsole(console));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // the test ended
        }
    }

    /// <summary>One connection of the console: it sends REGISTER on the same one as SHOWPIN, and STANDBY after CONNECT.
    /// </summary>
    private async Task AnswerConsole(TcpClient console)
    {
        using TcpClient connection = console;
        byte[] buffer = new byte[2048];
        bool codeShown = false, standby = false;
        int devicePort = 0;
        try
        {
            int read;
            while ((read = await connection.GetStream().ReadAsync(buffer, _stop.Token)) > 0)
            {
                string request = Encoding.ASCII.GetString(buffer, 0, read);
                string verb = Note(request);
                int status = Ok;
                switch (verb)
                {
                    case "SHOWPIN":
                        codeShown = true;
                        break;
                    case "REGISTER":
                        status = codeShown && request.Contains($"pin-code:{PairingCode}\r\n", StringComparison.Ordinal) ? Ok : WrongCode;
                        break;
                    case "CONNECT":
                        devicePort = DevicePort(request);
                        status = Accepted;
                        break;
                    case "STANDBY":
                        standby = true;
                        continue;
                    default:
                        continue; // REGISTERRESULT, REGISTERCANCEL: no answer
                }

                await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == WrongCode ? "NG" : "OK")}\r\n\0"), _stop.Token);
            }

            if (standby)
            {
                _standby.Writer.TryWrite(devicePort);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException)
        {
            // the console closed the connection, or the test ended
        }
    }

    private static int DevicePort(string request)
    {
        const string Field = "device-port:";
        int start = request.IndexOf(Field, StringComparison.Ordinal) + Field.Length;
        int end = request.IndexOf('\r', start);
        return int.Parse(request.AsSpan(start, end - start), System.Globalization.CultureInfo.InvariantCulture);
    }

    private string Note(string request)
    {
        string verb = request.Split(' ')[0];
        lock (_seen)
        {
            _seen.Add(verb);
        }

        return verb;
    }
}
