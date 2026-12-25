using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using VitaSharp.Core.Host.Mtp;

namespace VitaSharp.Tests;

/// <summary>
/// The Content Manager's Backup Utility against the PC: the requests backup_restore.suprx 3.74 makes to keep a backup
/// (a folder "tmp", its files written in parts, and the rename to the backup's name when all is there), to find and read
/// it back for a restore, and to delete it. The content is random bytes made here.
/// </summary>
public sealed partial class ContentManagerWifiTests
{
    private const uint CreateFolder = 1, Rename = 3, CreateFile = 4;
    private const string BackupName = "20261219-1200-00";

    /// <summary>The block the backup's files go in, as the module sends them.</summary>
    private const int BackupBlock = 0x8000;

    /// <summary>The console's side of one connection: each request has the next number.</summary>
    private sealed class BackupConsole(ContentManagerWifiTests test, int command, int events)
    {
        private readonly ContentManagerStorage _storage = new();
        private uint _request;

        public Outcome Request(ushort code, byte[]? asked, params uint[] values)
        {
            uint request = ++_request;
            test.Notify(events, code, [request, .. values]);
            return test.ServeRequest(command, events, request, _storage, asked);
        }

        public uint Operate(uint operation, uint target, string name)
        {
            byte[] text = Encoding.UTF8.GetBytes(name + '\0');
            Outcome outcome = Request(MtpInitiator.EventOperate, [.. Words(operation, target, 0, (uint)text.Length), .. text]);
            Assert.Equal(MtpInitiator.Done, outcome.Result);
            return outcome.Value;
        }

        public void Write(uint file, byte[] content)
        {
            for (int offset = 0; offset < content.Length; offset += BackupBlock)
            {
                byte[] part = content[offset..Math.Min(content.Length, offset + BackupBlock)];
                Assert.Equal(MtpInitiator.Done, Request(MtpInitiator.EventWritePart, [.. Part(file, offset, part.Length), .. part]).Result);
            }
        }

        public byte[] Read(uint file, int length)
        {
            using var content = new MemoryStream();
            while (content.Length < length)
            {
                Outcome outcome = Request(MtpInitiator.EventReadPart, Part(file, content.Length, BackupBlock));
                Assert.Equal(MtpInitiator.Done, outcome.Result);
                int size = (int)BinaryPrimitives.ReadUInt64LittleEndian(outcome.Sent);
                Assert.Equal(Math.Min(BackupBlock, length - (int)content.Length), size);
                content.Write(outcome.Sent, sizeof(ulong), size);
            }

            return content.ToArray();
        }

        /// <summary>The numbers of what a folder of the PC has: how many, then the list.</summary>
        public uint[] List(uint folder)
        {
            uint count = BitConverter.ToUInt32(Request(MtpInitiator.EventCount, null, folder).Sent);
            uint[] numbers = Listed(Request(MtpInitiator.EventList, Browse(folder, 0, 100)).Sent);
            Assert.Equal((int)count, numbers.Length);
            return numbers;
        }

        public void Delete(uint number) => Assert.Equal(MtpInitiator.Done, Request(MtpInitiator.EventDelete, null, number).Result);

        public void End() => test.Notify(events, MtpInitiator.EventTerminate, 0);

        private static byte[] Words(params uint[] words) => [.. words.SelectMany(word => BitConverter.GetBytes(word))];

        private static byte[] Part(uint file, long offset, int size) =>
            [.. BitConverter.GetBytes(file), .. BitConverter.GetBytes((ulong)offset), .. BitConverter.GetBytes((ulong)size)];
    }

    private Task WithBackupConsoleAsync(string folder, Action<BackupConsole> consoleSide) =>
        WithAttendantAsync(int.MaxValue, initiator => new ContentManagerAttendant(initiator, new ContentManagerLibrary(folder)), (command, events) =>
        {
            var console = new BackupConsole(this, command, events);
            consoleSide(console);
            console.End();
        });

    private static Dictionary<string, byte[]> BackupFiles() => new()
    {
        [BackupName + ".psvimg"] = RandomNumberGenerator.GetBytes((BackupBlock * 3) + 0x410),
        [BackupName + ".psvmd"] = RandomNumberGenerator.GetBytes(0x210),
        [BackupName + ".psvinf"] = RandomNumberGenerator.GetBytes(0x100),
    };

    /// <summary>Makes a backup as the module does: the space, "tmp", each file, and the name at the end. Returns the
    /// numbers the PC gave the files.</summary>
    private static Dictionary<string, uint> MakeBackup(BackupConsole console, Dictionary<string, byte[]> files)
    {
        Assert.True(BinaryPrimitives.ReadUInt64LittleEndian(console.Request(MtpInitiator.EventStorageSize, null, ContentManagerLibrary.SystemBackups).Sent.AsSpan(8)) > 0);
        uint folder = console.Operate(CreateFolder, ContentManagerLibrary.SystemBackups, "tmp");
        var numbers = new Dictionary<string, uint>();
        foreach ((string name, byte[] content) in files)
        {
            numbers[name] = console.Operate(CreateFile, folder, name);
            console.Write(numbers[name], content);
        }

        Assert.Equal(folder, console.Operate(Rename, folder, BackupName));
        return numbers;
    }

    /// <summary>The files of the backup arrive whole under its name, each keeps its number through the rename, and a later
    /// connection finds them and reads the same bytes.</summary>
    [Fact]
    public Task ABackupGoesToThePcAndIsReadBackForARestore() => WithPcFolderAsync(async folder =>
    {
        Dictionary<string, byte[]> files = BackupFiles();
        string lineOfTheBackup = "";
        await WithBackupConsoleAsync(folder, console =>
        {
            Dictionary<string, uint> numbers = MakeBackup(console, files);
            lineOfTheBackup = Line;
            foreach ((string name, uint number) in numbers)
            {
                Assert.Equal(files[name], console.Read(number, files[name].Length));
            }
        });
        Assert.EndsWith("; last copy: system backup from the console", lineOfTheBackup);
        var expected = new SortedDictionary<string, string>(StringComparer.Ordinal) { [BackupName] = "folder" };
        foreach ((string name, byte[] content) in files)
        {
            expected[$"{BackupName}/{name}"] = Convert.ToHexString(content);
        }

        Assert.Equal(expected, ContentManagerStorage.Tree(Path.Combine(folder, "SYSTEM")));

        string lineOfTheRestore = "";
        await WithBackupConsoleAsync(folder, console =>
        {
            uint[] children = console.List(Assert.Single(console.List(ContentManagerLibrary.SystemBackups)));
            string[] names = [.. files.Keys.Order(StringComparer.Ordinal)];
            Assert.Equal(names.Length, children.Length);
            for (int i = 0; i < names.Length; i++)
            {
                Assert.Equal(files[names[i]], console.Read(children[i], files[names[i]].Length));
            }

            lineOfTheRestore = Line;
        });
        Assert.EndsWith("; last copy: system backup to the console", lineOfTheRestore);
    });

    /// <summary>The capture tells which file of a backup went last and which part of it, each way: a backup or a restore
    /// that stops in the middle says where (the object's number, never its name).</summary>
    [Fact]
    public Task TheCaptureTellsTheLastPartOfABackupFile() => WithPcFolderAsync(async folder =>
    {
        byte[] content = RandomNumberGenerator.GetBytes((BackupBlock * 2) + 0x10);
        string written = "", read = "";
        uint number = 0;
        await WithBackupConsoleAsync(folder, console =>
        {
            Assert.True(BinaryPrimitives.ReadUInt64LittleEndian(console.Request(MtpInitiator.EventStorageSize, null, ContentManagerLibrary.SystemBackups).Sent.AsSpan(8)) > 0);
            uint temporary = console.Operate(CreateFolder, ContentManagerLibrary.SystemBackups, "tmp");
            number = console.Operate(CreateFile, temporary, BackupName + ".psvmd");
            console.Write(number, content);
            written = Line;
            Assert.Equal(content, console.Read(number, content.Length));
            read = Line;
        });
        Assert.EndsWith($"; last part: object 0x{number:X}, 0x10 bytes at 0x10000; last copy: system backup from the console", written);
        Assert.EndsWith($"; last part: object 0x{number:X}, 0x8000 bytes at 0x10000; last copy: system backup to the console", read);
    });

    /// <summary>A backup is deleted file by file and then its folder; another one stays.</summary>
    [Fact]
    public Task ADeletedBackupIsGoneAndTheOtherStays() => WithPcFolderAsync(async folder =>
    {
        string other = Path.Combine(folder, "SYSTEM", "20261218-0900-00");
        Directory.CreateDirectory(other);
        await File.WriteAllTextAsync(Path.Combine(other, "20261218-0900-00.psvimg"), "other");
        await WithBackupConsoleAsync(folder, console =>
        {
            MakeBackup(console, BackupFiles());
            uint[] backups = console.List(ContentManagerLibrary.SystemBackups);
            Assert.Equal(2, backups.Length);
            uint[] children = console.List(backups[1]); // in the order of the names
            Assert.Equal(3, children.Length);
            foreach (uint child in children)
            {
                console.Delete(child);
            }

            console.Delete(backups[1]);
            Assert.Equal(backups[0], Assert.Single(console.List(ContentManagerLibrary.SystemBackups)));
        });
        string[] kept = [.. ContentManagerStorage.Tree(Path.Combine(folder, "SYSTEM")).Keys];
        Assert.Equal(new[] { "20261218-0900-00", "20261218-0900-00/20261218-0900-00.psvimg" }, kept);
    });

    /// <summary>As with QCMA, a folder that is already there is not made again: the console deletes the "tmp" an
    /// interrupted backup left before it makes its own.</summary>
    [Fact]
    public Task TheRestOfAnInterruptedBackupIsDeletedBeforeTheNextOne() => WithPcFolderAsync(async folder =>
    {
        string left = Path.Combine(folder, "SYSTEM", "tmp");
        Directory.CreateDirectory(left);
        await File.WriteAllTextAsync(Path.Combine(left, "half.psvimg"), "half");
        await WithBackupConsoleAsync(folder, console =>
        {
            byte[] text = Encoding.UTF8.GetBytes("tmp\0");
            byte[] make = [.. BitConverter.GetBytes(CreateFolder), .. BitConverter.GetBytes(ContentManagerLibrary.SystemBackups), .. new byte[4], .. BitConverter.GetBytes((uint)text.Length), .. text];
            Assert.Equal(ContentManagerAttendant.FailedOperation, console.Request(MtpInitiator.EventOperate, make).Result);
            console.Delete(Assert.Single(console.List(ContentManagerLibrary.SystemBackups)));
            MakeBackup(console, BackupFiles());
        });
        Assert.Equal(BackupName, Path.GetFileName(Assert.Single(Directory.GetDirectories(Path.Combine(folder, "SYSTEM")))));
    });
}
