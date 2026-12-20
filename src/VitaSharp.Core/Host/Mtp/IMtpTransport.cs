namespace VitaSharp.Core.Host.Mtp;

/// <summary>What the device sends back during an operation: a block of its data phase, or the response that ends it.</summary>
internal readonly record struct MtpReply(byte[] Data, MtpContainer? Response);

/// <summary>
/// How a PC's MTP initiator (<see cref="MtpInitiator"/>) reaches the console: PTP/IP over two TCP connections (Wi-Fi) or
/// the USB cable (SceMtpIf). Only the framing differs; the operations, their order and their data are the initiator's.
/// </summary>
internal interface IMtpTransport : IDisposable
{
    /// <summary>Sends an operation; <paramref name="dataFollows"/>: the PC sends the data phase.</summary>
    Task SendCommandAsync(MtpContainer command, bool dataFollows);

    /// <summary>Announces the data phase the PC sends and its size.</summary>
    Task StartDataAsync(uint transaction, ulong size);

    /// <summary>Sends one block of it.</summary>
    Task SendBlockAsync(uint transaction, ReadOnlyMemory<byte> block, bool last);

    /// <summary>The device's next block or response.</summary>
    Task<MtpReply> ReceiveAsync();

    /// <summary>The next thing the device asks the PC for (the Content Manager's 0xC104 to 0xC126).</summary>
    Task<MtpContainer> ReceiveEventAsync();

    /// <summary>The PC gives up an operation in progress: the device answers it with
    /// <see cref="MtpInitiator.TransactionCancelled"/>.</summary>
    Task CancelAsync(uint transaction);

    /// <summary>The PC goes away in the middle of whatever it was doing (the network falls, the cable comes out).</summary>
    void Drop();
}
