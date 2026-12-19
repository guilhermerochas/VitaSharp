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
    public const ushort OpenSession = 0x1002, GetObjectHandles = 0x1007, GetObjectInfo = 0x1008, GetObject = 0x1009, SendObjectInfo = 0x100C,
        SendObject = 0x100D, GetPartialObject = 0x101B, GetObjectPropertyValue = 0x9803;

    // the Content Manager's
    public const ushort GetVitaInfo = 0x9511, SendNumOfObject = 0x9513, GetBrowseInfo = 0x9514, SendObjectMetadata = 0x9515, ReportResult = 0x9518,
        SendInitiatorInfo = 0x951C, GetSettingInfo = 0x9524, SendObjectStatus = 0x9528, SendHostStatus = 0x952A, SendPartOfObjectInfo = 0x952B,
        SendPartOfObject = 0x952C, OperateObject = 0x952E, GetPartOfObject = 0x952F, SendStorageSize = 0x9533, GetTreatObject = 0x9534,
        SendCopyConfirmation = 0x9535, GetMetadataItem = 0x9536, GetCopyConfirmation = 0x9537, GetVitaCapabilityInfo = 0x953B,
        SendPcCapabilityInfo = 0x953C;

    // the console asking the PC for something; the first parameter is the id a report answers
    public const ushort EventCount = 0xC104, EventList = 0xC105, EventImport = 0xC107, EventCancel = 0xC108, EventObjectStatus = 0xC10F,
        EventThumbnail = 0xC110, EventDelete = 0xC111, EventSettings = 0xC112, EventReadPart = 0xC115, EventOperate = 0xC117, EventWritePart = 0xC118,
        EventStorageSize = 0xC119, EventExists = 0xC120, EventExport = 0xC122, EventCopyConfirmation = 0xC123, EventMetadataItem = 0xC124,
        EventTerminate = 0xC126;

    public const ushort Done = 0x2001, GeneralError = 0x2002, TransactionCancelled = 0x201F, StoreFull = 0x200C;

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

    /// <summary>Makes a folder in a folder of the console. Returns its handle.</summary>
    public async Task<uint> SendFolderAsync(uint folder, string name)
    {
        await DoAsync(SendObjectInfo, [DefaultStorage, folder], new MtpObject(MtpObject.Folder, 0, name).ToDataset());
        return Response.Parameters[2];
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
        ushort format = await GetFormatAsync(handle);
        string name = await GetNameAsync(handle);
        ulong size = await GetSizeAsync(handle);
        byte[] content = await GetContentAsync(handle);
        return (new MtpObject(format, (uint)size, name), content);
    }

    public async Task<ushort> GetFormatAsync(uint handle) =>
        BinaryPrimitives.ReadUInt16LittleEndian(await DoAsync(GetObjectPropertyValue, [handle, FormatProperty]));

    /// <summary>An MTP string is its length in characters (its end included), then UTF-16.</summary>
    public async Task<string> GetNameAsync(uint handle)
    {
        byte[] name = await DoAsync(GetObjectPropertyValue, [handle, NameProperty]);
        return Encoding.Unicode.GetString(name, 1, Math.Max(0, name[0] - 1) * 2);
    }

    public async Task<ulong> GetSizeAsync(uint handle) =>
        BinaryPrimitives.ReadUInt64LittleEndian(await DoAsync(GetObjectPropertyValue, [handle, SizeProperty]));

    /// <summary>The handles of what a folder of the console has.</summary>
    public async Task<uint[]> GetHandlesAsync(uint folder)
    {
        byte[] data = await DoAsync(GetObjectHandles, [DefaultStorage, 0, folder]);
        uint[] handles = new uint[BinaryPrimitives.ReadUInt32LittleEndian(data)];
        for (int i = 0; i < handles.Length; i++)
        {
            handles[i] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4 + (i * 4)));
        }

        return handles;
    }

    public Task<byte[]> GetContentAsync(uint handle) => DoAsync(GetObject, [handle]);

    /// <summary>An operation of one request of the console that gives the PC data about it.</summary>
    public Task<byte[]> AskAsync(ushort operation, uint request) => DoAsync(operation, [request]);

    /// <summary>An operation of one request of the console that gives the console the PC's data.</summary>
    public Task TellAsync(ushort operation, uint request, byte[] data) => DoAsync(operation, [request], data);

    /// <summary>How many objects a folder of the PC has.</summary>
    public Task SendCountAsync(uint request, uint count) => DoAsync(SendNumOfObject, [request, count]);

    /// <summary>The first bytes of a file of the console.</summary>
    public Task<byte[]> GetStartAsync(uint handle, uint size) => DoAsync(GetPartialObject, [handle, 0, size]);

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
