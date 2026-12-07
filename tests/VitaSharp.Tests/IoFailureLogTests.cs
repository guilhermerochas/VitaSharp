using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Io;
using VitaSharp.Core.Kernel;

namespace VitaSharp.Tests;

/// <summary>
/// The F8 capture lists every IoFileMgr path call that failed since the boot (io_failures.txt): a file a game cannot
/// open on one host only (the Dead Space silence on the phone, data copied with another spelling) is then named by
/// any capture, without an I/O trace from the boot. Successful calls are not listed; repeats are counted on one line.
/// </summary>
[Collection("guest")]
public sealed class IoFailureLogTests : IDisposable
{
    private const int ORdOnly = 1;

    private readonly HleHarness _h;

    public IoFailureLogTests(GuestMemoryFixture fixture)
    {
        _h = new HleHarness(fixture, "io-failures");
        string dir = Path.Combine(_h.Root, "ux0", "data", "game");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "present.bin"), [1, 2, 3]);
    }

    public void Dispose()
    {
        _h.Dispose();
    }

    private IoFileMgr Io => _h.Module<IoFileMgr>();

    [Fact]
    public void FailedPathCallsAreListedWithPathErrorAndCount()
    {
        int okFd = 0;
        int missing1 = 0;
        int missing2 = 0;
        int noDir = 0;
        int noFile = 0;
        _h.OnGuest(_ =>
        {
            okFd = Io.sceIoOpen("ux0:data/game/present.bin", ORdOnly, 0);
            missing1 = Io.sceIoOpen("ux0:data/game/sounds/bank.snd", ORdOnly, 0);
            missing2 = Io.sceIoOpen("ux0:data/game/sounds/bank.snd", ORdOnly, 0);
            noDir = Io.sceIoDopen("ux0:data/game/music");
            noFile = Io.sceIoRemove("ux0:data/game/gone.bin");
        });

        Assert.True(okFd > 0);
        Assert.Equal(SceError.IO_ENOENT, missing1);
        Assert.Equal(SceError.IO_ENOENT, missing2);
        Assert.True(noDir < 0);
        Assert.True(noFile < 0);

        IoFailureLog log = Io.Failures;
        Assert.Equal(4, log.Total);
        string[] lines = log.Lines().ToArray();
        string[] rows = lines.Where(l => !l.StartsWith('#')).ToArray();
        Assert.Equal(3, rows.Length);
        Assert.Equal("sceIoOpen\t0x80010002\t2", string.Join('\t', rows[0].Split('\t').Take(3)));
        Assert.EndsWith("\tux0:data/game/sounds/bank.snd", rows[0]);
        Assert.StartsWith("sceIoDopen\t", rows[1]);
        Assert.EndsWith("\tux0:data/game/music", rows[1]);
        Assert.StartsWith("sceIoRemove\t", rows[2]);
        Assert.DoesNotContain(lines, l => l.Contains("present.bin", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains(_h.Root, StringComparison.OrdinalIgnoreCase)); // guest paths only
    }

    /// <summary>
    /// The PSM runtime's File.Copy from the read-only Application mount stats the source, the destination (missing),
    /// the destination folder and the source again, then gives up inside the runtime without another IO call. Only the
    /// destination failed, so the failure list alone does not show where it stopped: the latest calls do, with the
    /// last one (the source stat, 0) named, in the capture's io_failures.txt.
    /// </summary>
    [Fact]
    public void TheCaptureNamesTheLastPathCallAndItsResultEvenWhenItSucceeded()
    {
        uint stat = _h.Alloc(0x58);
        int[] results = new int[5];
        _h.OnGuest(_ =>
        {
            results[0] = Io.sceIoGetstat("ux0:data/game/present.bin", stat);
            results[1] = Io.sceIoGetstat("ux0:data/game/copy.bin", stat);
            results[2] = Io.sceIoDopen("ux0:data/game/copy.bin");
            results[3] = Io.sceIoGetstat("ux0:data/game/", stat);
            results[4] = Io.sceIoGetstat("ux0:data/game/present.bin", stat);
        });

        Assert.Equal([0, SceError.IO_ENOENT, results[2], 0, 0], results);
        Assert.True(results[2] < 0);

        string[] lines = VitaSharp.Core.Capture.SessionCapture.IoFailureLines(Io).ToArray();
        int recentHeader = Array.FindIndex(lines, l => l.StartsWith("# latest IoFileMgr path calls", StringComparison.Ordinal));
        Assert.True(recentHeader > 0, string.Join('\n', lines));
        Assert.Contains("the last 5 of 5", lines[recentHeader], StringComparison.Ordinal);
        string[] recent = lines.Skip(recentHeader + 2).ToArray();
        Assert.Equal(5, recent.Length);
        Assert.Equal(["sceIoGetstat", "0x80010002"], recent[1].Split('\t')[1..3]);
        Assert.Equal("sceIoDopen", recent[2].Split('\t')[1]);
        string[] last = recent[^1].Split('\t');
        Assert.Equal(["4", "sceIoGetstat", "0x00000000"], last[..3]);
        Assert.Equal("ux0:data/game/present.bin", last[^1]);
        Assert.DoesNotContain(lines, l => l.Contains(_h.Root, StringComparison.OrdinalIgnoreCase)); // guest paths only
    }

    /// <summary>
    /// The PSM edata library opens a protected file (psse.list), seeks to its end for the size, back to the start, and
    /// reads the 0x280-byte header; with fewer bytes or no "PSSE" version 1 header it fails with 0x808F032F without
    /// another IO call (the Unity runtime of Front Wars and Cave Squid). The capture shows the first read of each
    /// open file: where it read, what it asked and got, the file's length and its magic, so a read that started at the
    /// end (a seek that went wrong) or a file that is not what the runtime expects is visible without the game.
    /// Synthetic PSSE file and key; no title data.
    /// </summary>
    [Fact]
    public void TheCaptureShowsTheFirstReadOfEachOpenFileWithItsMagic()
    {
        string folder = Path.Combine(_h.Root, "ux0", "psm", "TEST00001", "RO", "Application");
        Directory.CreateDirectory(folder);
        byte[] psse = VitaSharp.Core.Package.PsseFile.Encrypt(new byte[0x40], new byte[16], "UP0000-TEST00001_00-0000000000000000", new byte[16]);
        File.WriteAllBytes(Path.Combine(folder, "psse.list"), psse);
        const string GuestPath = "ux0:psm/TEST00001/RO/Application/psse.list";
        uint buf = _h.Alloc(0x280);
        int[] reads = new int[3];
        _h.OnGuest(_ =>
        {
            int atEnd = Io.sceIoOpen(GuestPath, ORdOnly, 0);
            Io.sceIoLseek(atEnd, 0, 2);
            reads[0] = Io.sceIoRead(atEnd, buf, 0x280);
            Io.sceIoClose(atEnd);
            int header = Io.sceIoOpen(GuestPath, ORdOnly, 0);
            Io.sceIoLseek(header, 0, 2);
            Io.sceIoLseek(header, 0, 0);
            reads[1] = Io.sceIoRead(header, buf, 0x280);
            reads[2] = Io.sceIoRead(header, buf, 0x10);
            Io.sceIoClose(header);
        });

        Assert.Equal([0, 0x280, 0x10], reads);
        string[] firstReads = Io.Failures.RecentLines().Where(l => l.Contains("(first read)", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, firstReads.Length);
        string length = $"0x{psse.Length:X}";
        Assert.Equal("sceIoRead (first read)\t0x00000000", string.Join('\t', firstReads[0].Split('\t')[1..3]));
        Assert.EndsWith($"\t{GuestPath} at {length} asked 0x280 of {length}, starts (nothing)", firstReads[0]);
        Assert.Equal("sceIoRead (first read)\t0x00000280", string.Join('\t', firstReads[1].Split('\t')[1..3]));
        Assert.EndsWith($"\t{GuestPath} at 0x0 asked 0x280 of {length}, starts \"PSSE\", {ZeroIcvTable}", firstReads[1]);
        Assert.DoesNotContain(Io.Failures.RecentLines(), l => l.Contains(_h.Root, StringComparison.OrdinalIgnoreCase));
    }

    private const string ZeroIcvTable = "ICV table at 0x280 all zero (encrypted without ICV: the edata Read fails with 0x808F03A5)";

    /// <summary>
    /// The PSM edata library checks each block's ICV (the table at 0x280) before it decrypts it and fails the Read with
    /// 0x808F03A5 when the table was left zero (a file re-encrypted without ICV, Front Wars): the first read of a PSSE
    /// file says whether the table is zero or set, read from the host file without the key. Synthetic keys and files.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheFirstReadOfAPsseFileSaysWhetherItsIcvTableIsSet(bool withIcv)
    {
        string folder = Path.Combine(_h.Root, "ux0", "psm", "TEST00001", "RO", "Application");
        Directory.CreateDirectory(folder);
        byte[] plain = new byte[0x9000];
        byte[] contentKey = Enumerable.Range(0x10, 16).Select(i => (byte)i).ToArray();
        byte[] icvKey = Enumerable.Range(0x00, 16).Select(i => (byte)i).ToArray();
        const string Id = "UP0000-TEST00001_00-0000000000000000";
        byte[] psse = withIcv
            ? VitaSharp.Core.Package.PsseFile.Encrypt(plain, contentKey, icvKey, Id, new byte[16])
            : VitaSharp.Core.Package.PsseFile.Encrypt(plain, contentKey, Id, new byte[16]);
        File.WriteAllBytes(Path.Combine(folder, "psse.list"), psse);
        const string GuestPath = "ux0:psm/TEST00001/RO/Application/psse.list";
        uint buf = _h.Alloc(0x280);
        _h.OnGuest(_ =>
        {
            int fd = Io.sceIoOpen(GuestPath, ORdOnly, 0);
            Io.sceIoRead(fd, buf, 0x280);
            Io.sceIoClose(fd);
        });

        string firstRead = Assert.Single(Io.Failures.RecentLines(), l => l.Contains("(first read)", StringComparison.Ordinal));
        string expected = withIcv ? "ICV table at 0x280 set" : ZeroIcvTable;
        Assert.EndsWith($"\t{GuestPath} at 0x0 asked 0x280 of 0x{psse.Length:X}, starts \"PSSE\", {expected}", firstRead);
    }

    [Fact]
    public void TheLatestCallsKeepTheNewestOnesInOrderAndRenameIsRecordedWhenItSucceeds()
    {
        var log = new IoFailureLog();
        for (int i = 0; i < IoFailureLog.RecentCapacity + 3; i++)
        {
            Assert.Equal(i, log.Note("sceIoOpen", $"ux0:data/f{i}", i));
        }

        Assert.Equal(0, log.Note("sceIoRename", "ux0:data/a -> ux0:data/b", 0));
        string[] recent = log.RecentLines().Skip(2).ToArray();
        Assert.Equal(IoFailureLog.RecentCapacity, recent.Length);
        Assert.Equal("4\tsceIoOpen\t0x00000004", string.Join('\t', recent[0].Split('\t')[..3]));
        Assert.Equal("67\tsceIoRename\t0x00000000", string.Join('\t', recent[^1].Split('\t')[..3]));
        Assert.Equal(0, log.Total); // successes are not failures

        int renamed = -1;
        _h.OnGuest(_ => renamed = Io.sceIoRename("ux0:data/game/present.bin", "ux0:data/game/moved.bin"));
        Assert.Equal(0, renamed);
        string[] last = Io.Failures.RecentLines().Last().Split('\t');
        Assert.Equal(["sceIoRename", "0x00000000"], last[1..3]);
        Assert.Equal("ux0:data/game/present.bin -> ux0:data/game/moved.bin", last[^1]);
    }

    [Fact]
    public void DistinctEntriesAreBoundedAndTheRestCounted()
    {
        var log = new IoFailureLog();
        for (int i = 0; i < IoFailureLog.MaxEntries + 10; i++)
        {
            Assert.Equal(-5, log.Note("sceIoOpen", $"ux0:data/f{i}", -5));
        }

        Assert.Equal(7, log.Note("sceIoOpen", "ux0:data/ok", 7));
        Assert.Equal(IoFailureLog.MaxEntries + 10, log.Total);
        string[] lines = log.Lines().ToArray();
        Assert.Equal(IoFailureLog.MaxEntries, lines.Count(l => !l.StartsWith('#')));
        Assert.Contains("10 beyond the first", lines[0], StringComparison.Ordinal);
    }

    /// <summary>
    /// The capture lists every file opened since the boot with how far it was read ("opened N, read X of Y"): the
    /// Unity runtime of Front Wars opened its unity0:/Application/Data files and stayed on a black screen, and the
    /// latest 64 calls of io_failures.txt could not say whether each one was read to the end. Every open of a file is
    /// on one line; a read past the end counts as short; guest paths only. Synthetic files, no title data.
    /// </summary>
    [Fact]
    public void TheCaptureSaysHowFarEachOpenedFileWasRead()
    {
        string folder = Path.Combine(_h.Root, "ux0", "data", "game");
        File.WriteAllBytes(Path.Combine(folder, "level0"), new byte[0x100]);
        File.WriteAllBytes(Path.Combine(folder, "whole.bin"), new byte[0x10]);
        uint buf = _h.Alloc(0x40);
        int[] reads = new int[5];
        _h.OnGuest(_ =>
        {
            int first = Io.sceIoOpen("ux0:data/game/level0", ORdOnly, 0);
            reads[0] = Io.sceIoRead(first, buf, 0x40);
            reads[1] = Io.sceIoPread(first, buf, 0x10, 0x80);
            Io.sceIoClose(first);
            int again = Io.sceIoOpen("ux0:data/game/LEVEL0", ORdOnly, 0);
            reads[2] = Io.sceIoRead(again, buf, 0x20);
            Io.sceIoClose(again);
            int whole = Io.sceIoOpen("ux0:data/game/whole.bin", ORdOnly, 0);
            reads[3] = Io.sceIoRead(whole, buf, 0x20);
            reads[4] = Io.sceIoRead(whole, buf, 0x20);
            Io.sceIoClose(whole);
        });

        Assert.Equal([0x40, 0x10, 0x20, 0x10, 0], reads);
        string[] lines = VitaSharp.Core.Capture.SessionCapture.IoFailureLines(Io).ToArray();
        int header = Array.FindIndex(lines, l => l.StartsWith("# files opened since the boot", StringComparison.Ordinal));
        Assert.True(header > 0, string.Join('\n', lines));
        Assert.Contains("2 distinct, 1 not read to the end", lines[header], StringComparison.Ordinal);
        string[] files = lines.Skip(header + 2).TakeWhile(l => l.Length > 0).ToArray();
        Assert.Equal(
            [
                "ux0:data/game/level0: opened 2, read 144 of 256 (3 reads, 112 bytes in all, 0 short, not read to the end)",
                "ux0:data/game/whole.bin: opened 1, read 16 of 16 (2 reads, 16 bytes in all, 2 short)",
            ],
            files);
        Assert.DoesNotContain(lines, l => l.Contains(_h.Root, StringComparison.OrdinalIgnoreCase)); // guest paths only
    }

    [Fact]
    public void FilesBeyondTheLimitAreOnlyCounted()
    {
        var log = new IoFailureLog();
        for (int i = 0; i < IoFailureLog.MaxFiles + 3; i++)
        {
            log.NoteOpened($"ux0:data/f{i}", 8)?.Read(0, 8, 8);
        }

        string[] lines = log.FileLines().ToArray();
        Assert.Equal(IoFailureLog.MaxFiles, lines.Count(l => !l.StartsWith('#')));
        Assert.Contains("3 opens beyond the first", lines[0], StringComparison.Ordinal);
        Assert.Equal("ux0:data/f0: opened 1, read 8 of 8 (1 reads, 8 bytes in all, 0 short)", lines[2]);
    }
}
