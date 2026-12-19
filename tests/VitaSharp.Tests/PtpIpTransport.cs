using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.Mtp;

namespace VitaSharp.Tests;

/// <summary>MTP over PTP/IP, from the PC: the command and the event connections to the console, on 127.0.0.1 only.</summary>
internal sealed class PtpIpTransport : IMtpTransport
{
    private const uint InitCommand = 1, InitCommandAnswer = 2, InitEvent = 3, InitEventAnswer = 4, Command = 6, Response = 7, Event = 8, StartData = 9,
        Data = 10, Cancel = 11, LastData = 12;

    private readonly TcpClient _command = new(), _event = new();

    /// <summary>Opens both connections, then starts the command one and the event one: libmtp answers nothing before it
    /// has accepted the two.</summary>
    public async Task ConnectAsync(int devicePort)
    {
        await _command.ConnectAsync(IPAddress.Loopback, devicePort);
        await _event.ConnectAsync(IPAddress.Loopback, devicePort);
        await WriteAsync(_command, InitCommand, new byte[16]);
        (uint type, byte[] payload) = await ReadAsync(_command);
        Assert.Equal(InitCommandAnswer, type);
        await WriteAsync(_event, InitEvent, payload[..4]);
        Assert.Equal(InitEventAnswer, (await ReadAsync(_event)).Type);
    }

    public void Dispose() => Drop();

    public void Drop()
    {
        _command.Dispose();
        _event.Dispose();
    }

    public Task SendCommandAsync(MtpContainer command, bool dataFollows)
    {
        byte[] request = new byte[10 + (command.Parameters.Length * 4)];
        BinaryPrimitives.WriteUInt32LittleEndian(request, dataFollows ? 2u : 1u);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(4), command.Code);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(6), command.TransactionId);
        for (int i = 0; i < command.Parameters.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(10 + (i * 4)), command.Parameters[i]);
        }

        return WriteAsync(_command, Command, request);
    }

    public Task StartDataAsync(uint transaction, ulong size)
    {
        byte[] start = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(start, transaction);
        BinaryPrimitives.WriteUInt64LittleEndian(start.AsSpan(4), size);
        return WriteAsync(_command, StartData, start);
    }

    public Task SendBlockAsync(uint transaction, ReadOnlyMemory<byte> block, bool last)
    {
        byte[] payload = new byte[4 + block.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, transaction);
        block.CopyTo(payload.AsMemory(4));
        return WriteAsync(_command, last ? LastData : Data, payload);
    }

    public async Task<MtpReply> ReceiveAsync()
    {
        while (true)
        {
            (uint type, byte[] payload) = await ReadAsync(_command);
            switch (type)
            {
                case Response:
                    return new MtpReply([], Container(payload));
                case Data:
                case LastData:
                    return new MtpReply(payload[4..], null);
            }
        }
    }

    /// <summary>libmtp's event packets are two bytes longer than their content (28 bytes with three parameters).</summary>
    public async Task<MtpContainer> ReceiveEventAsync()
    {
        (uint type, byte[] payload) = await ReadAsync(_event);
        Assert.Equal(Event, type);
        return Container(payload);
    }

    public Task CancelAsync(uint transaction)
    {
        byte[] payload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, transaction);
        return WriteAsync(_command, Cancel, payload);
    }

    /// <summary>A response or an event: its code, its transaction and its 32-bit parameters; a shorter tail is not one.</summary>
    private static MtpContainer Container(byte[] payload)
    {
        uint[] parameters = new uint[(payload.Length - 6) / 4];
        for (int i = 0; i < parameters.Length; i++)
        {
            parameters[i] = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(6 + (i * 4)));
        }

        return new MtpContainer(BinaryPrimitives.ReadUInt16LittleEndian(payload), 0, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(2)), parameters);
    }

    private static async Task WriteAsync(TcpClient client, uint type, byte[] payload)
    {
        byte[] packet = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, packet.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), type);
        payload.CopyTo(packet, 8);
        await client.GetStream().WriteAsync(packet).AsTask().WaitAsync(TimeSpan.FromMinutes(2));
    }

    private static async Task<(uint Type, byte[] Payload)> ReadAsync(TcpClient client)
    {
        byte[] header = new byte[8];
        await client.GetStream().ReadExactlyAsync(header).AsTask().WaitAsync(TimeSpan.FromMinutes(2));
        byte[] payload = new byte[BinaryPrimitives.ReadInt32LittleEndian(header) - 8];
        await client.GetStream().ReadExactlyAsync(payload).AsTask().WaitAsync(TimeSpan.FromMinutes(2));
        return (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)), payload);
    }
}
