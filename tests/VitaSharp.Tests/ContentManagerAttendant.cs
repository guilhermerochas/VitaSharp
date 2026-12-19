using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.Mtp;

namespace VitaSharp.Tests;

/// <summary>
/// What the scripted PC does with each request of the console, on a test's own folder: the operations, their order and
/// the results QCMA 0.4.1 gives, for lists, whole folders each way, parts of files, deletes and cancels. Where it differs:
/// a file whose copy to the PC was cancelled is not kept and the request reported as failed (QCMA keeps the part it got),
/// and what comes from the internet is refused.
/// </summary>
internal sealed class ContentManagerAttendant(MtpInitiator initiator, ContentManagerLibrary library)
{
    public const ushort InvalidContext = 0xA001, InvalidObject = 0xA003, InvalidData = 0xA004, NotExistingObject = 0xA00A, FailedOperation = 0xA01F,
        SameObject = 0xA022, DifferentObject = 0xA023;

    private const uint CreateFolder = 1, Rename = 3, CreateFile = 4;

    private readonly Channel<MtpContainer> _requests = Channel.CreateUnbounded<MtpContainer>();
    private readonly Dictionary<uint, TaskCompletionSource> _cancels = [];
    private Task? _listening;

    /// <summary>The free space the PC tells the console.</summary>
    public ulong FreeSpace { get; init; } = 64UL << 30;

    /// <summary>Awaited after each block of a copy, with its request's cancel: a test stops the copy here until the
    /// console's cancel arrives.</summary>
    public Func<Task, Task>? BetweenBlocks { get; init; }

    /// <summary>The code of the last copy the console refused (0 = none); QCMA reports nothing for it.</summary>
    public ushort Refused { get; private set; }

    /// <summary>Told each request once it was answered.</summary>
    public Action<ushort>? Answered { get; init; }

    /// <summary>Answers the next requests, as many as asked for; fewer when the console ends the session.</summary>
    public async Task ServeAsync(int requests)
    {
        _listening ??= Task.Run(ListenAsync);
        for (int i = 0; i < requests; i++)
        {
            MtpContainer request = await _requests.Reader.ReadAsync();
            if (request.Code == MtpInitiator.EventTerminate)
            {
                return;
            }

            await AnswerAsync(request);
            Answered?.Invoke(request.Code);
        }
    }

    /// <summary>The console's requests arrive at any time, a cancel in the middle of the copy it ends.</summary>
    private async Task ListenAsync()
    {
        try
        {
            while (true)
            {
                MtpContainer request = await initiator.ReceiveEventAsync();
                if (request.Code == MtpInitiator.EventCancel)
                {
                    CancelOf(request.Parameters[1]).TrySetResult();
                }

                _requests.Writer.TryWrite(request);
            }
        }
        catch (Exception e)
        {
            _requests.Writer.TryComplete(e); // the connection ended: ServeAsync tells it
        }
    }

    private TaskCompletionSource CancelOf(uint request)
    {
        lock (_cancels)
        {
            if (!_cancels.TryGetValue(request, out TaskCompletionSource? cancel))
            {
                cancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _cancels[request] = cancel;
            }

            return cancel;
        }
    }

    private Func<long, Task<bool>> UntilCancelled(uint request)
    {
        Task cancel = CancelOf(request).Task;
        return async _ =>
        {
            if (BetweenBlocks != null)
            {
                await BetweenBlocks(cancel);
            }

            return !cancel.IsCompleted;
        };
    }

    private Task AnswerAsync(MtpContainer request)
    {
        uint id = request.Parameters[0];
        uint value = request.Parameters.Length > 1 ? request.Parameters[1] : 0;
        return request.Code switch
        {
            MtpInitiator.EventCount => CountAsync(id, value),
            MtpInitiator.EventList => ListAsync(id),
            MtpInitiator.EventMetadataItem => DescribeItemAsync(id),
            MtpInitiator.EventObjectStatus => DescribeNamedAsync(id),
            MtpInitiator.EventImport => SendTreeAsync(id, value, request.Parameters[2]),
            MtpInitiator.EventExport => ReceiveTreeAsync(id),
            MtpInitiator.EventStorageSize => TellSpaceAsync(id, value),
            MtpInitiator.EventDelete => DeleteAsync(id, value),
            MtpInitiator.EventSettings => ReadSettingsAsync(id),
            MtpInitiator.EventOperate => OperateAsync(id),
            MtpInitiator.EventReadPart => SendPartAsync(id),
            MtpInitiator.EventWritePart => ReceivePartAsync(id),
            MtpInitiator.EventExists => CompareAsync(id, value),
            MtpInitiator.EventCopyConfirmation => ConfirmCopyAsync(id),
            MtpInitiator.EventCancel => initiator.ReportAsync(id, MtpInitiator.Done),
            _ => initiator.ReportAsync(id, InvalidData), // thumbnails, and what QCMA takes from the internet
        };
    }

    private async Task CountAsync(uint id, uint folder)
    {
        string? path = library.PathOf(folder);
        await initiator.SendCountAsync(id, path == null ? 0 : (uint)ContentManagerLibrary.Children(path).Length);
        await initiator.ReportAsync(id, MtpInitiator.Done);
    }

    private async Task ListAsync(uint id)
    {
        byte[] asked = await initiator.AskAsync(MtpInitiator.GetBrowseInfo, id);
        string? folder = library.PathOf(Word(asked, 0));
        int first = (int)Word(asked, 8), count = (int)Word(asked, 12);
        string[] children = folder == null ? [] : ContentManagerLibrary.Children(folder);
        await initiator.TellAsync(MtpInitiator.SendObjectMetadata, id, library.Describe(children.Skip(first).Take(count)));
        await initiator.ReportAsync(id, MtpInitiator.Done);
    }

    private async Task DescribeItemAsync(uint id)
    {
        string? path = library.PathOf(Word(await initiator.AskAsync(MtpInitiator.GetMetadataItem, id), 0));
        if (path == null)
        {
            await initiator.ReportAsync(id, InvalidObject);
            return;
        }

        await initiator.TellAsync(MtpInitiator.SendObjectMetadata, id, library.Describe([path]));
        await initiator.ReportAsync(id, MtpInitiator.Done);
    }

    /// <summary>The console names an object of a folder: its description when the PC has it.</summary>
    private async Task DescribeNamedAsync(uint id)
    {
        byte[] asked = await initiator.AskAsync(MtpInitiator.SendObjectStatus, id);
        string? folder = library.PathOf(Word(asked, 0));
        string? path = folder == null ? null : ChildOf(folder, Text(asked, 8, (int)Word(asked, 4)));
        if (path != null && Path.Exists(path))
        {
            await initiator.TellAsync(MtpInitiator.SendObjectMetadata, id, library.Describe([path]));
        }

        await initiator.ReportAsync(id, MtpInitiator.Done);
    }

    private async Task TellSpaceAsync(uint id, uint folder)
    {
        string? path = library.PathOf(folder);
        if (path == null)
        {
            await initiator.ReportAsync(id, InvalidObject);
            return;
        }

        Directory.CreateDirectory(path);
        byte[] space = new byte[25]; // the size VitaMTP sends
        BinaryPrimitives.WriteUInt64LittleEndian(space, 1UL << 40);
        BinaryPrimitives.WriteUInt64LittleEndian(space.AsSpan(8), FreeSpace);
        space.AsSpan(20).Fill(0xFF);
        await initiator.TellAsync(MtpInitiator.SendStorageSize, id, space);
        await initiator.ReportAsync(id, MtpInitiator.Done);
    }

    private async Task DeleteAsync(uint id, uint number)
    {
        string? path = library.PathOf(number);
        if (path == null)
        {
            await initiator.ReportAsync(id, InvalidObject);
            return;
        }

        ContentManagerLibrary.Delete(path);
        await initiator.ReportAsync(id, MtpInitiator.Done);
    }

    private async Task ReadSettingsAsync(uint id)
    {
        await initiator.AskAsync(MtpInitiator.GetSettingInfo, id); // the account, which QCMA names the folder of each kind by
        await initiator.ReportAsync(id, MtpInitiator.Done);
    }

    private async Task OperateAsync(uint id)
    {
        byte[] asked = await initiator.AskAsync(MtpInitiator.OperateObject, id);
        uint command = Word(asked, 0);
        string? target = library.PathOf(Word(asked, 4));
        if (target == null)
        {
            await initiator.ReportAsync(id, NotExistingObject);
            return;
        }

        string? path = ChildOf(command == Rename ? Path.GetDirectoryName(target)! : target, Text(asked, 16, (int)Word(asked, 12)));
        bool taken = path != null && command != CreateFile && Path.Exists(path); // a file is made again, empty
        if (path == null || taken || command is not (CreateFolder or CreateFile or Rename))
        {
            await initiator.ReportAsync(id, FailedOperation);
            return;
        }

        switch (command)
        {
            case CreateFolder:
                Directory.CreateDirectory(path);
                break;
            case CreateFile:
                await File.WriteAllBytesAsync(path, []);
                break;
            case Rename:
                Directory.Move(target, path); // a file too
                library.Renamed(target, path);
                break;
        }

        await initiator.ReportAsync(id, MtpInitiator.Done, library.NumberOf(path));
    }

    private async Task SendPartAsync(uint id)
    {
        byte[] asked = await initiator.AskAsync(MtpInitiator.SendPartOfObjectInfo, id);
        string? path = library.PathOf(Word(asked, 0));
        if (path == null || !File.Exists(path))
        {
            await initiator.ReportAsync(id, path == null ? InvalidContext : NotExistingObject);
            return;
        }

        // only the part is read: a backup is asked for in thousands of them
        long offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(asked.AsSpan(4)), size = (long)BinaryPrimitives.ReadUInt64LittleEndian(asked.AsSpan(12));
        await using FileStream file = new(path, FileMode.Open, FileAccess.Read);
        byte[] part = new byte[Math.Clamp(file.Length - offset, 0, size)];
        file.Position = offset;
        await file.ReadExactlyAsync(part);
        await initiator.TellAsync(MtpInitiator.SendPartOfObject, id, [.. BitConverter.GetBytes((ulong)part.Length), .. part]);
        await initiator.ReportAsync(id, MtpInitiator.Done);
    }

    private async Task ReceivePartAsync(uint id)
    {
        const int HeaderSize = 20; // the object, the offset and the size
        byte[] part = await initiator.AskAsync(MtpInitiator.GetPartOfObject, id);
        string? path = library.PathOf(Word(part, 0));
        if (path == null)
        {
            await initiator.ReportAsync(id, InvalidObject);
            return;
        }

        await using (FileStream file = new(path, FileMode.OpenOrCreate, FileAccess.Write))
        {
            file.Position = (long)BinaryPrimitives.ReadUInt64LittleEndian(part.AsSpan(4));
            await file.WriteAsync(part.AsMemory(HeaderSize));
        }

        await initiator.ReportAsync(id, MtpInitiator.Done);
    }

    /// <summary>Whether the PC has an object of the console's, by its name, as QCMA compares them.</summary>
    private async Task CompareAsync(uint id, uint handle)
    {
        await initiator.GetSizeAsync(handle);
        string name = await initiator.GetNameAsync(handle);
        await initiator.GetStartAsync(handle, 0x400);
        string applications = library.PathOf(ContentManagerLibrary.Applications)!;
        string? same = ContentManagerLibrary.Children(applications).FirstOrDefault(path => Path.GetFileName(path) == name);
        if (same == null)
        {
            await initiator.ReportAsync(id, DifferentObject);
        }
        else
        {
            await initiator.ReportAsync(id, SameObject, library.NumberOf(same));
        }

        await initiator.ReportAsync(id, MtpInitiator.Done);
    }

    private async Task ConfirmCopyAsync(uint id)
    {
        byte[] asked = await initiator.AskAsync(MtpInitiator.GetCopyConfirmation, id);
        var numbers = new List<uint>();
        for (int i = 0; i < Word(asked, 0); i++)
        {
            numbers.Add(Word(asked, 4 + (i * 4)));
        }

        // one folder is told as its files
        if (numbers.Count == 1 && library.PathOf(numbers[0]) is { } folder && Directory.Exists(folder))
        {
            numbers = [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(library.NumberOf)];
        }

        ulong total = 0;
        foreach (uint item in numbers)
        {
            if (library.PathOf(item) is not { } path || !Path.Exists(path))
            {
                await initiator.ReportAsync(id, InvalidObject);
                return;
            }

            total += (ulong)ContentManagerLibrary.SizeOf(path);
        }

        byte[] answer = [.. BitConverter.GetBytes(total), .. BitConverter.GetBytes((uint)numbers.Count), .. numbers.SelectMany(number => BitConverter.GetBytes(number))];
        await initiator.TellAsync(MtpInitiator.SendCopyConfirmation, id, answer);
        await initiator.ReportAsync(id, MtpInitiator.Done);
    }

    /// <summary>A file, or a folder with everything in it, to a folder of the console.</summary>
    private async Task SendTreeAsync(uint id, uint number, uint parent)
    {
        string? path = library.PathOf(number);
        if (path == null || !Path.Exists(path))
        {
            await initiator.ReportAsync(id, InvalidObject);
            return;
        }

        try
        {
            uint handle = await SendAsync(path, parent, UntilCancelled(id));
            await initiator.ReportAsync(id, MtpInitiator.Done, handle);
            await initiator.ReportAsync(id, InvalidData); // QCMA's place for a thumbnail
        }
        catch (MtpException e) when (e.Code == MtpInitiator.TransactionCancelled)
        {
            await initiator.ReportAsync(id, MtpInitiator.GeneralError);
        }
        catch (MtpException e)
        {
            Refused = e.Code;
        }
    }

    private async Task<uint> SendAsync(string path, uint parent, Func<long, Task<bool>> proceed)
    {
        string name = Path.GetFileName(path);
        if (!Directory.Exists(path))
        {
            byte[] content = await File.ReadAllBytesAsync(path);
            return await initiator.SendFileAsync(parent, new MtpObject(MtpObject.Undefined, (uint)content.Length, name), content, proceed);
        }

        uint handle = await initiator.SendFolderAsync(parent, name);
        foreach (string child in ContentManagerLibrary.Children(path))
        {
            await SendAsync(child, handle, proceed);
        }

        return handle;
    }

    /// <summary>An object of the console, with everything in it, to a folder of the PC.</summary>
    private async Task ReceiveTreeAsync(uint id)
    {
        byte[] treated = await initiator.AskAsync(MtpInitiator.GetTreatObject, id);
        string? folder = library.PathOf(Word(treated, 0));
        if (folder == null)
        {
            await initiator.ReportAsync(id, InvalidObject);
            return;
        }

        try
        {
            Directory.CreateDirectory(folder);
            await ReceiveAsync(folder, Word(treated, 8));
            await initiator.ReportAsync(id, MtpInitiator.Done);
        }
        catch (MtpException)
        {
            await initiator.ReportAsync(id, MtpInitiator.GeneralError);
        }
    }

    private async Task ReceiveAsync(string folder, uint handle)
    {
        ushort format = await initiator.GetFormatAsync(handle);
        string path = ChildOf(folder, await initiator.GetNameAsync(handle)) ?? throw new IOException("the console gave an object a name that is a path");
        if (format == MtpObject.Folder)
        {
            uint[] children = await initiator.GetHandlesAsync(handle);
            ContentManagerLibrary.Delete(path); // an older copy goes first
            Directory.CreateDirectory(path);
            foreach (uint child in children)
            {
                await ReceiveAsync(path, child);
            }

            return;
        }

        await initiator.GetSizeAsync(handle);
        ContentManagerLibrary.Delete(path);
        byte[] content = await initiator.GetContentAsync(handle); // a cancel of the console is its answer
        await File.WriteAllBytesAsync(path, content);
    }

    /// <summary>An entry of a folder by the name the console gave; null for a name that would leave the folder.</summary>
    private static string? ChildOf(string folder, string name) =>
        name.Length == 0 || name is "." or ".." || name.AsSpan().ContainsAny('/', '\\', ':') ? null : Path.Combine(folder, name);

    private static uint Word(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));

    private static string Text(byte[] data, int offset, int length) => Encoding.UTF8.GetString(data, offset, length).TrimEnd('\0');
}
