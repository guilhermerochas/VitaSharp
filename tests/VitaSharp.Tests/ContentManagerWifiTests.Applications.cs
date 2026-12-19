using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using VitaSharp.Core.Host.Mtp;

namespace VitaSharp.Tests;

/// <summary>Applications with their saves between the console and the PC: whole folders, in the order QCMA 0.4.1 works
/// (<see cref="ContentManagerAttendant"/>). The console's side is scripted over the emulated sockets, and every file is
/// random bytes made here.</summary>
public sealed partial class ContentManagerWifiTests
{
    private const string TitleId = "TEST00001";

    /// <summary>An application as the Content Manager keeps it on the PC: the application, its licence and its save, each
    /// in a folder. One file is empty, one is exactly two blocks, others are larger than one.</summary>
    private static uint AddApplication(ContentManagerStorage storage)
    {
        uint application = storage.Add(0, TitleId);
        uint program = storage.Add(application, "app");
        storage.Add(program, "program.bin", RandomNumberGenerator.GetBytes((3 * MtpInitiator.BlockSize) + 17));
        uint data = storage.Add(program, "data");
        uint levels = storage.Add(data, "levels");
        storage.Add(levels, "level.bin", RandomNumberGenerator.GetBytes(2 * MtpInitiator.BlockSize));
        storage.Add(data, "empty.bin", []);
        storage.Add(storage.Add(application, "license"), "license.bin", RandomNumberGenerator.GetBytes(512));
        storage.Add(storage.Add(application, "savedata"), "save.bin", RandomNumberGenerator.GetBytes(MtpInitiator.BlockSize + 1));
        return application;
    }

    /// <summary>What the console tells the PC to copy to it (GetTreatObject): the PC's folder and the console's object.</summary>
    private static byte[] Treat(uint folder, uint handle)
    {
        byte[] treat = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(treat, folder);
        BinaryPrimitives.WriteUInt32LittleEndian(treat.AsSpan(8), handle);
        return treat;
    }

    /// <summary>Which part of a list the console wants (GetBrowseInfo).</summary>
    private static byte[] Browse(uint folder, uint first, uint count)
    {
        byte[] browse = new byte[0x14];
        BinaryPrimitives.WriteUInt32LittleEndian(browse, folder);
        BinaryPrimitives.WriteUInt32LittleEndian(browse.AsSpan(8), first);
        BinaryPrimitives.WriteUInt32LittleEndian(browse.AsSpan(12), count);
        return browse;
    }

    /// <summary>What happened to one request of the console: the result the PC reported and the value with it, what the PC
    /// sent in the operation before, or the code the console refused an operation with.</summary>
    private sealed record Outcome(uint Result, uint Value, byte[] Sent, ushort Refused);

    /// <summary>The console answers the PC's operations on its memory card until the PC reports a request, or until the
    /// console itself refuses an object it has no room for.</summary>
    /// <param name="asked">What the console gives the PC when asked about the request.</param>
    /// <param name="cancelWith">Not 0: the console cancels the request with this one after the first block of a file.</param>
    private Outcome ServeRequest(int command, int events, uint request, ContentManagerStorage storage, byte[]? asked = null, uint cancelWith = 0)
    {
        byte[] told = [];
        uint created = 0;
        while (true)
        {
            (uint type, byte[] packet) = ReadPacket(command);
            Assert.Equal(6u, type);
            ushort operation = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(4));
            byte[] transaction = packet[6..10];
            uint[] parameters = [.. packet[10..].Chunk(4).Select(value => BitConverter.ToUInt32(value))];
            bool dataFollows = BinaryPrimitives.ReadUInt32LittleEndian(packet) == 2;
            if (cancelWith != 0 && operation is MtpInitiator.SendObject or MtpInitiator.GetObject)
            {
                CancelAfterOneBlock(command, events, operation, transaction, parameters, storage, request, cancelWith);
                cancelWith = 0;
                continue;
            }

            byte[] sent = dataFollows ? ReadSentData(command) : [];
            switch (operation)
            {
                case MtpInitiator.ReportResult:
                    Respond(command, transaction);
                    Assert.Equal(request, parameters[0]);
                    return new Outcome(parameters[1], parameters.Length > 2 ? parameters[2] : 0, told, 0);
                case MtpInitiator.SendNumOfObject:
                    Assert.Equal(request, parameters[0]);
                    told = BitConverter.GetBytes(parameters[1]);
                    Respond(command, transaction);
                    break;
                case MtpInitiator.SendObjectInfo:
                    MtpObject description = MtpObject.FromDataset(sent);
                    if (description.Size > storage.Free)
                    {
                        Respond(command, transaction, MtpInitiator.StoreFull);
                        return new Outcome(0, 0, told, MtpInitiator.StoreFull);
                    }

                    storage.Free -= description.Size;
                    created = storage.Add(parameters[1], description.Name, description.Format == MtpObject.Folder ? null : []);
                    Respond(command, transaction, MtpInitiator.Done, MtpInitiator.DefaultStorage, parameters[1], created);
                    break;
                case MtpInitiator.SendObject:
                    storage.SetContent(created, sent);
                    Respond(command, transaction);
                    break;
                case MtpInitiator.GetObjectHandles:
                    GiveData(command, transaction, storage.Handles(parameters[2]));
                    break;
                case MtpInitiator.GetObjectPropertyValue:
                    GiveData(command, transaction, storage.Property(parameters[0], parameters[1]));
                    break;
                case MtpInitiator.GetObject:
                    GiveData(command, transaction, storage.Content(parameters[0]));
                    break;
                case MtpInitiator.GetPartialObject:
                    GiveData(command, transaction, [.. storage.Content(parameters[0]).Skip((int)parameters[1]).Take((int)parameters[2])]);
                    break;
                default:
                    Assert.Equal(request, parameters[0]);
                    if (dataFollows)
                    {
                        told = sent;
                        Respond(command, transaction);
                    }
                    else
                    {
                        Assert.NotNull(asked);
                        GiveData(command, transaction, asked);
                    }

                    break;
            }
        }
    }

    /// <summary>libmtp's cancel by the user: 0xC108 on the event connection and 0x201F as the copy's answer.</summary>
    private void CancelAfterOneBlock(int command, int events, ushort operation, byte[] transaction, uint[] parameters, ContentManagerStorage storage, uint request, uint cancel)
    {
        if (operation == MtpInitiator.SendObject)
        {
            Assert.Equal(9u, ReadPacket(command).Type);
            Assert.Equal(10u, ReadPacket(command).Type);
        }
        else
        {
            byte[] content = storage.Content(parameters[0]);
            Send(command, Packet(9, [.. transaction, .. BitConverter.GetBytes((ulong)content.Length)]));
            Send(command, Packet(10, [.. transaction, .. content[..MtpInitiator.BlockSize]]));
        }

        Notify(events, MtpInitiator.EventCancel, cancel, request);
        Respond(command, transaction, MtpInitiator.TransactionCancelled);
    }

    private void Respond(int command, byte[] transaction, ushort code = MtpInitiator.Done, params uint[] values) =>
        Send(command, Packet(7, [.. BitConverter.GetBytes(code), .. transaction, .. values.SelectMany(value => BitConverter.GetBytes(value))]));

    /// <summary>The console's data phase, in blocks, then its answer.</summary>
    private void GiveData(int command, byte[] transaction, byte[] data)
    {
        Send(command, Packet(9, [.. transaction, .. BitConverter.GetBytes((ulong)data.Length)]));
        int position = 0;
        while (data.Length - position > MtpInitiator.BlockSize)
        {
            Send(command, Packet(10, [.. transaction, .. data[position..(position + MtpInitiator.BlockSize)]]));
            position += MtpInitiator.BlockSize;
        }

        Send(command, Packet(12, [.. transaction, .. data[position..]]));
        Respond(command, transaction);
    }

    /// <summary>The numbers the PC gave the objects of a list.</summary>
    private static uint[] Listed(byte[] list)
    {
        Assert.Equal(list.Length - 4, BinaryPrimitives.ReadInt32LittleEndian(list));
        Assert.Equal(0, list[^1]);
        XElement objects = XDocument.Parse(Encoding.UTF8.GetString(list, 4, list.Length - 5)).Root!;
        return [.. objects.Elements().Select(item => uint.Parse(item.Attribute("ohfi")!.Value, System.Globalization.CultureInfo.InvariantCulture))];
    }

    /// <summary>The PC's folder of a test, removed at its end.</summary>
    private static async Task WithPcFolderAsync(Func<string, Task> test)
    {
        string folder = Path.Combine(Path.GetTempPath(), "vitasharp-cm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            await test(folder);
        }
        finally
        {
            TempFolder.DeleteQuietly(folder);
        }
    }

    /// <summary>Connects a PC whose attendant answers a number of requests, and runs the console's side against it.</summary>
    private async Task WithAttendantAsync(int requests, Func<MtpInitiator, ContentManagerAttendant> attendant, Action<int, int> consoleSide)
    {
        using var pc = new ScriptedContentManagerPc();
        (int listener, int port) = Listen();
        Task console = Task.Run(() =>
        {
            (int command, int events) = AcceptPc(listener);
            consoleSide(command, events);
        });
        await BothSidesAsync(pc, console, PcSide());

        async Task PcSide()
        {
            await pc.ConnectAsync(port);
            await attendant(pc.Initiator).ServeAsync(requests);
        }
    }

    /// <summary>An application with subfolders, an empty file, files of more than one block and its save goes to the PC,
    /// is listed there and comes back to another memory card, byte by byte.</summary>
    [Fact]
    public Task AnApplicationWithItsSaveGoesToThePcAndComesBack() => WithPcFolderAsync(async folder =>
    {
        var original = new ContentManagerStorage();
        var restored = new ContentManagerStorage();
        uint application = AddApplication(original);
        await WithAttendantAsync(5, initiator => new ContentManagerAttendant(initiator, new ContentManagerLibrary(folder)), (command, events) =>
        {
            Notify(events, MtpInitiator.EventStorageSize, 1, ContentManagerLibrary.Applications);
            Outcome outcome = ServeRequest(command, events, 1, original);
            Assert.Equal(MtpInitiator.Done, outcome.Result);
            Assert.Equal(64UL << 30, BinaryPrimitives.ReadUInt64LittleEndian(outcome.Sent.AsSpan(8)));

            Notify(events, MtpInitiator.EventExport, 2);
            Assert.Equal(MtpInitiator.Done, ServeRequest(command, events, 2, original, Treat(ContentManagerLibrary.Applications, application)).Result);
            Assert.Equal(original.Tree(), ContentManagerStorage.Tree(Path.Combine(folder, "APP")));

            Notify(events, MtpInitiator.EventCount, 3, ContentManagerLibrary.Applications);
            Assert.Equal(1u, BitConverter.ToUInt32(ServeRequest(command, events, 3, restored).Sent));
            Notify(events, MtpInitiator.EventList, 4);
            uint number = Assert.Single(Listed(ServeRequest(command, events, 4, restored, Browse(ContentManagerLibrary.Applications, 0, 10)).Sent));

            Notify(events, MtpInitiator.EventImport, 5, number, 0);
            Assert.Equal(MtpInitiator.Done, ServeRequest(command, events, 5, restored).Result);
            Assert.Equal(ContentManagerAttendant.InvalidData, ServeRequest(command, events, 5, restored).Result); // the place of a thumbnail
        });
        Assert.Equal(original.Tree(), restored.Tree());
        Assert.EndsWith("last event 0xC107; last copy: application save to the console", Line);
    });

    /// <summary>A second copy of the same application replaces the first on the PC: a file it no longer has is gone.</summary>
    [Fact]
    public Task AnOlderCopyOnThePcIsReplaced() => WithPcFolderAsync(async folder =>
    {
        string older = Path.Combine(folder, "APP", TitleId, "app");
        Directory.CreateDirectory(older);
        await File.WriteAllTextAsync(Path.Combine(older, "old.bin"), "old");
        var storage = new ContentManagerStorage();
        uint application = AddApplication(storage);
        await WithAttendantAsync(1, initiator => new ContentManagerAttendant(initiator, new ContentManagerLibrary(folder)), (command, events) =>
        {
            Notify(events, MtpInitiator.EventExport, 1);
            Assert.Equal(MtpInitiator.Done, ServeRequest(command, events, 1, storage, Treat(ContentManagerLibrary.Applications, application)).Result);
        });
        Assert.Equal(storage.Tree(), ContentManagerStorage.Tree(Path.Combine(folder, "APP")));
    });

    /// <summary>The PC tells its free space before a copy (the console decides by it), and a memory card with no room
    /// refuses the object: the PC reports nothing, as QCMA, and the next request works.</summary>
    [Fact]
    public Task WithoutRoomOnEitherSideTheNextRequestStillWorks() => WithPcFolderAsync(async folder =>
    {
        const ulong PcSpace = 1000;
        string application = Path.Combine(folder, "APP", TitleId);
        Directory.CreateDirectory(application);
        await File.WriteAllBytesAsync(Path.Combine(application, "program.bin"), RandomNumberGenerator.GetBytes(50_000));
        var storage = new ContentManagerStorage { Free = 49_999 };
        ContentManagerAttendant? pc = null;
        await WithAttendantAsync(4, initiator => pc = new ContentManagerAttendant(initiator, new ContentManagerLibrary(folder)) { FreeSpace = PcSpace }, (command, events) =>
        {
            Notify(events, MtpInitiator.EventStorageSize, 1, ContentManagerLibrary.Applications);
            Assert.Equal(PcSpace, BinaryPrimitives.ReadUInt64LittleEndian(ServeRequest(command, events, 1, storage).Sent.AsSpan(8)));
            Notify(events, MtpInitiator.EventList, 2);
            uint number = Assert.Single(Listed(ServeRequest(command, events, 2, storage, Browse(ContentManagerLibrary.Applications, 0, 10)).Sent));

            Notify(events, MtpInitiator.EventImport, 3, number, 0);
            Assert.Equal(MtpInitiator.StoreFull, ServeRequest(command, events, 3, storage).Refused);

            storage = new ContentManagerStorage { Free = 50_000 };
            Notify(events, MtpInitiator.EventImport, 4, number, 0);
            Assert.Equal(MtpInitiator.Done, ServeRequest(command, events, 4, storage).Result);
            ServeRequest(command, events, 4, storage);
        });
        Assert.Equal(MtpInitiator.StoreFull, pc!.Refused);
        Assert.Equal(ContentManagerStorage.Tree(Path.Combine(folder, "APP")), storage.Tree());
    });

    /// <summary>The user cancels on the console in the middle of an application going to the PC: both requests are reported,
    /// the cut file is not kept, the capture tells what was being copied, and the same copy then works.</summary>
    [Fact]
    public Task AnApplicationToThePcCancelledInTheMiddleCanBeCopiedAgain() => WithPcFolderAsync(async folder =>
    {
        var storage = new ContentManagerStorage();
        uint application = AddApplication(storage);
        string lineAfterTheCancel = "";
        await WithAttendantAsync(3, initiator => new ContentManagerAttendant(initiator, new ContentManagerLibrary(folder)), (command, events) =>
        {
            byte[] treat = Treat(ContentManagerLibrary.Applications, application);
            Notify(events, MtpInitiator.EventExport, 1);
            Assert.Equal(MtpInitiator.GeneralError, ServeRequest(command, events, 1, storage, treat, cancelWith: 2).Result);
            lineAfterTheCancel = Line;
            Assert.Equal(MtpInitiator.Done, ServeRequest(command, events, 2, storage).Result);
            Assert.DoesNotContain(ContentManagerStorage.Tree(folder).Values, content => content != "folder");

            Notify(events, MtpInitiator.EventExport, 3);
            Assert.Equal(MtpInitiator.Done, ServeRequest(command, events, 3, storage, treat).Result);
        });
        Assert.Equal(storage.Tree(), ContentManagerStorage.Tree(Path.Combine(folder, "APP")));
        Assert.EndsWith("last cancel by the console (MTP 0x1009); last copy: application from the console", lineAfterTheCancel);
    });

    /// <summary>The same for an application coming from the PC, which stops sending when the cancel arrives.</summary>
    [Fact]
    public Task AnApplicationFromThePcCancelledInTheMiddleCanBeCopiedAgain() => WithPcFolderAsync(async folder =>
    {
        string application = Path.Combine(folder, "APP", TitleId, "app");
        Directory.CreateDirectory(application);
        await File.WriteAllBytesAsync(Path.Combine(application, "program.bin"), RandomNumberGenerator.GetBytes(400_003));
        var storage = new ContentManagerStorage();
        bool firstCopy = true;
        await WithAttendantAsync(4, initiator => new ContentManagerAttendant(initiator, new ContentManagerLibrary(folder)) { BetweenBlocks = WaitForTheCancel }, (command, events) =>
        {
            Notify(events, MtpInitiator.EventList, 1);
            uint number = Assert.Single(Listed(ServeRequest(command, events, 1, storage, Browse(ContentManagerLibrary.Applications, 0, 10)).Sent));
            Notify(events, MtpInitiator.EventImport, 2, number, 0);
            Assert.Equal(MtpInitiator.GeneralError, ServeRequest(command, events, 2, storage, cancelWith: 3).Result);
            Assert.Equal(MtpInitiator.Done, ServeRequest(command, events, 3, storage).Result);

            storage = new ContentManagerStorage();
            Notify(events, MtpInitiator.EventImport, 4, number, 0);
            Assert.Equal(MtpInitiator.Done, ServeRequest(command, events, 4, storage).Result);
            ServeRequest(command, events, 4, storage);
        });
        Assert.Equal(ContentManagerStorage.Tree(Path.Combine(folder, "APP")), storage.Tree());

        Task WaitForTheCancel(Task cancel)
        {
            if (!firstCopy)
            {
                return Task.CompletedTask;
            }

            firstCopy = false;
            return cancel;
        }
    });
}
