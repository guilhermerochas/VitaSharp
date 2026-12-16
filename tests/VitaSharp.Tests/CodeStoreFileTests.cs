using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;

namespace VitaSharp.Tests;

/// <summary>
/// The file of translated code (<see cref="CodeStoreFile"/>): it gives back what was written, and a file that was cut, has
/// any byte changed, was not finished, or is another build's, processor's, module's or set of options' gives nothing that
/// was not written for this one. Runs on every host: no code is executed.
/// </summary>
public sealed class CodeStoreFileTests : IDisposable
{
    private static readonly CodeStoreKey s_key = new(0x1111, 0x2222, 0x3333);
    private const ulong Module = 0x4444;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vitasharp-codestore-" + Guid.NewGuid().ToString("N"));

    private string StorePath => Path.Combine(_directory, "module" + CodeStoreFile.Extension);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static byte[] Record(int seed)
    {
        byte[] record = new byte[40 + (seed * 12)];
        new Random(seed).NextBytes(record);
        return record;
    }

    private void Write(int blocks = 3)
    {
        using var writer = new CodeStoreFile.Writer(_directory, s_key, Module);
        for (int i = blocks; i > 0; i--) // the index is sorted whatever the order
        {
            writer.Add((ulong)i * 16, Record(i));
        }

        writer.Commit(StorePath);
    }

    private static CodeStoreFileState StateOf(string path, CodeStoreKey key, ulong module)
    {
        CodeStoreFile.Open(path, key, module, out CodeStoreFileState state)?.Dispose();
        return state;
    }

    [Fact]
    public void AFileGivesBackWhatWasWritten()
    {
        Write();
        using CodeStoreFile file = CodeStoreFile.Open(StorePath, s_key, Module, out CodeStoreFileState state)!;
        Assert.Equal((CodeStoreFileState.Valid, 3), (state, file.Count));
        byte[] buffer = [];
        for (int i = 1; i <= 3; i++)
        {
            Assert.Equal(CodeStoreRead.Found, file.Read((ulong)i * 16, ref buffer, out int length));
            Assert.Equal(Record(i), buffer.AsSpan(0, length).ToArray());
            Assert.Equal(length, file.LengthOf((ulong)i * 16));
        }

        Assert.Equal(CodeStoreRead.Missing, file.Read(17, ref buffer, out _));
        Assert.Equal(file.Length, new FileInfo(StorePath).Length);
    }

    [Fact]
    public void AnotherBuildProcessorOptionsOrModuleIsRefused()
    {
        Write();
        Assert.Equal(CodeStoreFileState.Build, StateOf(StorePath, s_key with { Build = 1 }, Module));
        Assert.Equal(CodeStoreFileState.Processor, StateOf(StorePath, s_key with { Processor = 1 }, Module));
        Assert.Equal(CodeStoreFileState.Options, StateOf(StorePath, s_key with { Options = 1 }, Module));
        Assert.Equal(CodeStoreFileState.Module, StateOf(StorePath, s_key, Module + 1));
        Assert.Equal(CodeStoreFileState.Missing, StateOf(StorePath + "x", s_key, Module));
    }

    /// <summary>Cut at every length, the file is refused whole.</summary>
    [Fact]
    public void ACutFileIsRefused()
    {
        Write();
        byte[] whole = File.ReadAllBytes(StorePath);
        for (int length = 0; length < whole.Length; length++)
        {
            File.WriteAllBytes(StorePath, whole[..length]);
            Assert.True(StateOf(StorePath, s_key, Module) != CodeStoreFileState.Valid, $"used when cut to {length} bytes");
        }

        File.WriteAllBytes(StorePath, [.. whole, 0]);
        Assert.Equal(CodeStoreFileState.Damaged, StateOf(StorePath, s_key, Module));
    }

    /// <summary>Any one byte changed: the file is refused, or the block that has the byte; what is given is what was written.</summary>
    [Fact]
    public void AChangedByteIsNeverGiven()
    {
        Write();
        byte[] whole = File.ReadAllBytes(StorePath);
        int refusedBlocks = 0;
        for (int at = 0; at < whole.Length; at++)
        {
            byte[] changed = [.. whole];
            changed[at] ^= 0x10;
            File.WriteAllBytes(StorePath, changed);
            using CodeStoreFile? file = CodeStoreFile.Open(StorePath, s_key, Module, out _);
            if (file == null)
            {
                continue;
            }

            int found = 0;
            byte[] buffer = [];
            for (int i = 1; i <= 3; i++)
            {
                if (file.Read((ulong)i * 16, ref buffer, out int length) == CodeStoreRead.Found)
                {
                    Assert.Equal(Record(i), buffer.AsSpan(0, length).ToArray());
                    found++;
                }
            }

            Assert.Equal(2, found);
            refusedBlocks++;
        }

        Assert.Equal(Record(1).Length + Record(2).Length + Record(3).Length, refusedBlocks);
    }

    /// <summary>The app was killed while it wrote: the file that was there stays, and what was being written is no store even
    /// under the store's name.</summary>
    [Fact]
    public void AFileThatWasNotFinishedIsNotAStore()
    {
        Write();
        byte[] before = File.ReadAllBytes(StorePath);
        string halfway = Path.Combine(_directory, "halfway");
        using (var writer = new CodeStoreFile.Writer(_directory, s_key, Module))
        {
            for (int i = 0; i < 20_000; i++) // more than the stream's buffer: part of it is on the disk
            {
                writer.Add((ulong)i, Record(3));
            }

            using FileStream source = new(writer.TemporaryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using FileStream copy = new(halfway, FileMode.Create);
            source.CopyTo(copy);
        }

        Assert.True(new FileInfo(halfway).Length > 100_000);
        Assert.NotEqual(CodeStoreFileState.Valid, StateOf(halfway, s_key, Module));
        Assert.Equal(before, File.ReadAllBytes(StorePath));
        Assert.Empty(Directory.GetFiles(_directory, "*" + CodeStoreFile.TemporaryExtension));
    }

    /// <summary>A file on a full disk: what is buffered cannot be written, not even when it is closed.</summary>
    private sealed class FullDiskStream(string path) : FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                throw new IOException("No space left on device");
            }
        }
    }

    /// <summary>A save that fails on a full disk leaves nothing there: every save would leave one more file.</summary>
    [Fact]
    public void AFullDiskLeavesNoTemporaryFile()
    {
        using (var writer = new CodeStoreFile.Writer(_directory, s_key, Module, static path => new FullDiskStream(path)))
        {
            writer.Add(16, Record(1));
        }

        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public void TheFolderKeepsTheFilesUsedLast()
    {
        Directory.CreateDirectory(_directory);
        string[] paths = new string[4];
        for (int i = 0; i < paths.Length; i++)
        {
            paths[i] = Path.Combine(_directory, $"{i}{CodeStoreFile.Extension}");
            File.WriteAllBytes(paths[i], new byte[100]);
            File.SetLastWriteTimeUtc(paths[i], new DateTime(2026, 1, 1 + i, 0, 0, 0, DateTimeKind.Utc));
        }

        CodeStore.LimitFolder(_directory, 250, keep: paths[0]);
        Assert.Equal([true, false, false, true], paths.Select(File.Exists));
    }

    /// <summary>A block translated while a save waits for the disk is in the next save, not in this one: its chunk is not
    /// written yet, and a block the disk does not give back is not kept again in the session.</summary>
    [Fact]
    public void ABlockKeptDuringASnapshotIsInTheNextOne()
    {
        using var journal = new CodeStoreJournal(_directory, 2_000_000);
        Assert.True(journal.Add(1, Record(1)));
        int writes = 0;
        journal.ChunkBeforeWrite = () =>
        {
            if (Interlocked.Increment(ref writes) == 1)
            {
                journal.Add(2, Record(2)); // on the writer's thread: enters when the snapshot waits for this chunk
            }
        };
        byte[] buffer = [];
        Dictionary<ulong, CodeStoreJournal.Entry> first = new(journal.Snapshot());
        Assert.Equal([1UL], first.Keys);
        Assert.True(journal.Read(first[1], ref buffer));
        Dictionary<ulong, CodeStoreJournal.Entry> second = new(journal.Snapshot());
        Assert.Equal([1UL, 2UL], second.Keys.Order());
        Assert.True(journal.Read(second[2], ref buffer));
        Assert.Equal(Record(2), buffer.AsSpan(0, second[2].Length).ToArray());
    }

    /// <summary>The journal gives back the last record of each block, over several chunks, and takes no more than its limit.</summary>
    [Fact]
    public void TheJournalGivesBackTheLastRecordOfABlock()
    {
        byte[] big = new byte[200_000];
        new Random(5).NextBytes(big);
        using var journal = new CodeStoreJournal(_directory, 2_000_000);
        Assert.True(journal.Add(1, Record(1)));
        for (ulong key = 2; key < 8; key++)
        {
            Assert.True(journal.Add(key, big));
        }

        Assert.True(journal.Add(1, Record(2)));
        Dictionary<ulong, CodeStoreJournal.Entry> entries = new(journal.Snapshot());
        Assert.Equal(7, entries.Count);
        byte[] buffer = [];
        Assert.True(journal.Read(entries[1], ref buffer));
        Assert.Equal(Record(2), buffer.AsSpan(0, entries[1].Length).ToArray());
        Assert.True(journal.Read(entries[7], ref buffer));
        Assert.Equal(big, buffer.AsSpan(0, entries[7].Length).ToArray());

        KeyValuePair<ulong, CodeStoreJournal.Entry>[] written = journal.Snapshot();
        journal.Add(7, Record(3)); // translated again after the snapshot: stays
        journal.Forget(written);
        Assert.Equal([7UL], journal.Snapshot().Select(entry => entry.Key));
        while (journal.Add(9, big))
        {
        }

        Assert.True(journal.Snapshot().Max(entry => entry.Value.Offset + entry.Value.Length) <= 2_000_000);
    }

    [Fact]
    public void ABlockComesBackFromItsRecordAndACutRecordDoesNot()
    {
        var code = new StoredCode
        {
            Start = 0x8100_0000,
            End = 0x8100_0010,
            Thumb = true,
            Mode = 2,
            Instructions = 5,
            Fingerprint = 0x1234_5678_9ABC_DEF0,
            UnloggedStores = true,
            HotBytes = 32,
            InstructionBytes = 48,
        };
        code.SetCode(Record(4)[..64]);
        code.Exits.AddRange([0x8100_0011, 0x8100_0020]);
        code.PatchSites.AddRange([-1, 13]);
        code.Relocations.Add(new CodeRelocation(56, RelocationKind.Slot, 3));
        code.FaultSites.Add((4, 12, 40));
        code.Dependencies.Add(new CodeDependency(0x8100_0010, 0x8100_0018, true, 77));
        byte[] record = new byte[code.RecordBytes];
        code.Write(record);

        var read = new StoredCode();
        Assert.True(read.Read(record));
        Assert.Equal((code.Start, code.End, true, (byte)2, 5, code.Fingerprint, true), (read.Start, read.End, read.Thumb, read.Mode, read.Instructions, read.Fingerprint, read.UnloggedStores));
        Assert.Equal((32, 48), (read.HotBytes, read.InstructionBytes));
        Assert.Equal(code.Code.ToArray(), read.Code.ToArray());
        Assert.Equal(code.Exits, read.Exits);
        Assert.Equal(code.PatchSites, read.PatchSites);
        Assert.Equal(code.Relocations, read.Relocations);
        Assert.Equal(code.FaultSites, read.FaultSites);
        Assert.Equal(code.Dependencies, read.Dependencies);
        for (int length = 0; length < record.Length; length++)
        {
            Assert.False(read.Read(record.AsSpan(0, length)), $"read from {length} bytes");
        }

        code.PatchSites[1] = 48; // outside the instructions
        code.Write(record);
        Assert.False(read.Read(record));
    }
}
