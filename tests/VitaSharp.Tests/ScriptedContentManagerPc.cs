using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace VitaSharp.Tests;

/// <summary>
/// A PC of the Content Manager's Wi-Fi protocol, scripted for the tests and on 127.0.0.1 only: it answers the console's
/// search, its pairing requests and its connection request, then opens the two PTP/IP connections the console waits for
/// and sends MTP operations. Written from the messages libmtp 3.74 sends and expects.
/// </summary>
internal sealed class ScriptedContentManagerPc : IDisposable
{
    public const string PcName = "Scripted PC", PairingCode = "12345678";

    private const int Ok = 200, WrongCode = 605;

    private readonly UdpClient _search;
    private readonly TcpListener _requests = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<string> _seen = [];
    private TcpClient? _command, _event;
    private uint _transaction;

    public ScriptedContentManagerPc()
    {
        _search = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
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
        Vanish();
        _search.Dispose();
        _requests.Stop();
        _stop.Dispose();
    }

    /// <summary>The PC goes away in the middle of whatever it was doing.</summary>
    public void Vanish()
    {
        _command?.Dispose();
        _event?.Dispose();
        _command = null;
        _event = null;
    }

    /// <summary>Opens both connections, then starts the command one and the event one: libmtp answers nothing before it
    /// has accepted the two.</summary>
    public async Task ConnectAsync(int devicePort)
    {
        _command = new TcpClient();
        await _command.ConnectAsync(IPAddress.Loopback, devicePort);
        _event = new TcpClient();
        await _event.ConnectAsync(IPAddress.Loopback, devicePort);
        await WritePacketAsync(_command, 1, new byte[16]);
        (uint type, byte[] payload) = await ReadPacketAsync(_command);
        Assert.Equal(2u, type);
        await WritePacketAsync(_event, 3, payload[..4]);
        Assert.Equal(4u, (await ReadPacketAsync(_event)).Type);
    }

    /// <summary>Runs an MTP operation: the response code and the data the console sent before it.</summary>
    public async Task<(ushort Code, byte[] Data)> OperationAsync(ushort operation, uint[] parameters, byte[]? sent = null)
    {
        uint transaction = _transaction++;
        byte[] request = new byte[10 + (parameters.Length * 4)];
        BinaryPrimitives.WriteUInt32LittleEndian(request, sent == null ? 1u : 2u);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(4), operation);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(6), transaction);
        for (int i = 0; i < parameters.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(10 + (i * 4)), parameters[i]);
        }

        await WritePacketAsync(_command!, 6, request);
        if (sent != null)
        {
            byte[] start = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(start, transaction);
            BinaryPrimitives.WriteUInt64LittleEndian(start.AsSpan(4), (ulong)sent.Length);
            await WritePacketAsync(_command!, 9, start);
            byte[] end = new byte[4 + sent.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(end, transaction);
            sent.CopyTo(end, 4);
            await WritePacketAsync(_command!, 12, end);
        }

        using var data = new MemoryStream();
        while (true)
        {
            (uint type, byte[] payload) = await ReadPacketAsync(_command!);
            if (type == 7)
            {
                return (BinaryPrimitives.ReadUInt16LittleEndian(payload), data.ToArray());
            }

            if (type is 10 or 12)
            {
                data.Write(payload.AsSpan(4));
            }
        }
    }

    public static async Task WritePacketAsync(TcpClient client, uint type, byte[] payload)
    {
        byte[] packet = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, packet.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), type);
        payload.CopyTo(packet, 8);
        await client.GetStream().WriteAsync(packet).AsTask().WaitAsync(TimeSpan.FromMinutes(2));
    }

    private static async Task<(uint Type, byte[] Payload)> ReadPacketAsync(TcpClient client)
    {
        byte[] header = new byte[8];
        await client.GetStream().ReadExactlyAsync(header).AsTask().WaitAsync(TimeSpan.FromMinutes(2));
        byte[] payload = new byte[BinaryPrimitives.ReadInt32LittleEndian(header) - 8];
        await client.GetStream().ReadExactlyAsync(payload).AsTask().WaitAsync(TimeSpan.FromMinutes(2));
        return (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)), payload);
    }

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
                    + "host-wireless-protocol-version:01000000\r\nhost-mac-address:001122334455\r\n"
                    + "host-supported-device:PS Vita, PS Vita TV\r\n\r\n\0";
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

    /// <summary>One connection of the console: it sends REGISTER on the same one as SHOWPIN, and STANDBY after CONNECT.</summary>
    private async Task AnswerConsole(TcpClient console)
    {
        using TcpClient connection = console;
        byte[] buffer = new byte[2048];
        try
        {
            int read;
            while ((read = await connection.GetStream().ReadAsync(buffer, _stop.Token)) > 0)
            {
                string request = Encoding.ASCII.GetString(buffer, 0, read);
                string verb = Note(request);
                if (verb is "STANDBY" or "REGISTERRESULT")
                {
                    continue;
                }

                int status = verb == "REGISTER" && !request.Contains($"pin-code:{PairingCode}\r\n", StringComparison.Ordinal) ? WrongCode : Ok;
                await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == Ok ? "OK" : "NG")}\r\n\r\n\0"), _stop.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException)
        {
            // the console closed the connection, or the test ended
        }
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
