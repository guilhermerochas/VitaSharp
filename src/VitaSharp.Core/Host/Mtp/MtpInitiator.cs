using System.Buffers.Binary;
using System.Text;

namespace VitaSharp.Core.Host.Mtp;

/// <summary>An operation the console refused.</summary>
internal sealed class MtpException(ushort operation, ushort code) : IOException($"MTP operation 0x{operation:X4} answered 0x{code:X4}")
{
    public ushort Code { get; } = code;
}

/// <summary>
/// The PC's side of MTP as a Content Manager program of the PC runs it, over any transport: the operations with their
/// transactions and data phases, the order of a session's first operations, a file copied each way, the report that ends
/// each request of the console, and the cancel of a copy by either side.
/// </summary>
internal sealed class MtpInitiator(IMtpTransport transport) : IDisposable
{
    // MTP's own operations
    public const ushort OpenSession = 0x1002, GetObjectInfo = 0x1008, GetObject = 0x1009, SendObjectInfo = 0x100C, SendObject = 0x100D,
        GetObjectPropertyValue = 0x9803;

    // the Content Manager's
    public const ushort GetVitaInfo = 0x9511, SendNumOfObject = 0x9513, GetBrowseInfo = 0x9514, SendObjectMetadata = 0x9515, ReportResult = 0x9518,
        SendInitiatorInfo = 0x951C, SendHostStatus = 0x952A, GetTreatObject = 0x9534, GetVitaCapabilityInfo = 0x953B, SendPcCapabilityInfo = 0x953C;

    // the console asking the PC for something; the first parameter is the id a report answers
    public const ushort EventCount = 0xC104, EventList = 0xC105, EventImport = 0xC107, EventCancel = 0xC108, EventExport = 0xC122;

    public const ushort Done = 0x2001, GeneralError = 0x2002, TransactionCancelled = 0x201F;

    /// <summary>Properties of an object: its format (16 bits), its size (64 bits) and its file name.</summary>
    public const ushort FormatProperty = 0xDC02, SizeProperty = 0xDC04, NameProperty = 0xDC07;

    public const uint DefaultStorage = 0x10001, HostConnected = 0;

    /// <summary>The block a file is sent in, as the PC programs send it over PTP/IP.</summary>
    public const int BlockSize = 32756;

    private uint _transaction;

    /// <summary>The last operation's response.</summary>
    public MtpContainer Response { get; private set; } = new(0, 0, 0, []);

    public void Dispose() => transport.Dispose();

    /// <summary>The PC goes away without a word.</summary>
    public void Drop() => transport.Drop();

    /// <summary>Runs an operation: the response code and the data the console sent before it.</summary>
    /// <param name="sent">The PC's data phase; null = none.</param>
    /// <param name="proceed">Asked after each block of either data phase, with the bytes so far; false stops the copy. The
    /// PC's own blocks just end (the console cancelled and answers by itself); for the console's, the PC sends the
    /// cancel. The response is then <see cref="TransactionCancelled"/>.</param>
    public async Task<(ushort Code, byte[] Data)> OperationAsync(ushort operation, uint[] parameters, byte[]? sent = null, Func<long, Task<bool>>? proceed = null)
    {
        uint transaction = _transaction++;
        await transport.SendCommandAsync(new MtpContainer(operation, 0, transaction, parameters), sent != null);
        if (sent != null)
        {
            await SendDataAsync(transaction, sent, proceed);
        }

        bool cancelled = false;
        using var data = new MemoryStream();
        while (true)
        {
            MtpReply reply = await transport.ReceiveAsync();
            if (reply.Response is { } response)
            {
                Response = response;
                return (response.Code, data.ToArray());
            }

            if (cancelled)
            {
                continue; // what the console had already sent
            }

            data.Write(reply.Data);
            if (proceed != null && !await proceed(data.Length))
            {
                cancelled = true;
                await transport.CancelAsync(transaction);
            }
        }
    }

    /// <summary>A session's first operations, in the order QCMA 0.4.1 runs them: the session, what each side is, what
    /// each can copy, and that the PC is ready.</summary>
    public async Task StartSessionAsync(byte[] computer, byte[] capabilities)
    {
        await DoAsync(OpenSession, [1]);
        await DoAsync(GetVitaInfo, []);
        await DoAsync(SendInitiatorInfo, [], computer);
        await DoAsync(GetVitaCapabilityInfo, []);
        await DoAsync(SendPcCapabilityInfo, [], capabilities);
        await DoAsync(SendHostStatus, [HostConnected]);
    }

    /// <summary>The next thing the console asks for.</summary>
    public Task<MtpContainer> ReceiveEventAsync() => transport.ReceiveEventAsync();

    /// <summary>Ends a request of the console: its id, how it went and, for a copy, the new object.</summary>
    public Task ReportAsync(uint request, ushort result, params uint[] values) => DoAsync(ReportResult, [request, result, .. values]);

    /// <summary>Copies a file of the PC to a folder of the console: its description, then its content. Returns the handle
    /// the console gave the copy.</summary>
    public async Task<uint> SendFileAsync(uint folder, MtpObject file, byte[] content, Func<long, Task<bool>>? proceed = null)
    {
        await DoAsync(SendObjectInfo, [DefaultStorage, folder], file.ToDataset());
        uint handle = Response.Parameters[2]; // storage, parent, handle
        await DoAsync(SendObject, [], content, proceed);
        return handle;
    }

    /// <summary>Copies a file of the console to the PC: its description, then its content.</summary>
    public async Task<(MtpObject File, byte[] Content)> ReceiveFileAsync(uint handle)
    {
        byte[] dataset = await DoAsync(GetObjectInfo, [handle]);
        byte[] content = await DoAsync(GetObject, [handle]);
        return (MtpObject.FromDataset(dataset), content);
    }

    /// <summary>The same copy as QCMA 0.4.1 makes it: the format, the name and the size one by one, then the content.</summary>
    public async Task<(MtpObject File, byte[] Content)> ReceiveFileByPropertiesAsync(uint handle)
    {
        ushort format = BinaryPrimitives.ReadUInt16LittleEndian(await DoAsync(GetObjectPropertyValue, [handle, FormatProperty]));
        byte[] name = await DoAsync(GetObjectPropertyValue, [handle, NameProperty]);
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(await DoAsync(GetObjectPropertyValue, [handle, SizeProperty]));
        byte[] content = await DoAsync(GetObject, [handle]);
        int characters = Math.Max(0, name[0] - 1);
        return (new MtpObject(format, (uint)size, Encoding.Unicode.GetString(name, 1, characters * 2)), content);
    }

    private async Task<byte[]> DoAsync(ushort operation, uint[] parameters, byte[]? sent = null, Func<long, Task<bool>>? proceed = null)
    {
        (ushort code, byte[] data) = await OperationAsync(operation, parameters, sent, proceed);
        if (code != Done)
        {
            throw new MtpException(operation, code);
        }

        return data;
    }

    private async Task SendDataAsync(uint transaction, byte[] data, Func<long, Task<bool>>? proceed)
    {
        await transport.StartDataAsync(transaction, (ulong)data.Length);
        int position = 0;
        bool last;
        do
        {
            int size = Math.Min(BlockSize, data.Length - position);
            last = position + size == data.Length;
            await transport.SendBlockAsync(transaction, data.AsMemory(position, size), last);
            position += size;
            if (proceed != null && !await proceed(position))
            {
                return;
            }
        }
        while (!last);
    }
}
