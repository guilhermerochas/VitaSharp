using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The "PERF boot phases" line logged at the first frame (<see cref="BootPhases"/>, in the log and the F8 capture):
/// where the time from the launch went by kind of work, so a slow boot is read from the capture alone. The numbers are
/// those of the PSM title measured on 03/12 (frequency 1,000,000 ticks per second).
/// </summary>
public sealed class BootPhasesTests
{
    private const long Frequency = 1_000_000;

    private static string Line()
    {
        long[] ledger = new long[(int)FrameLedger.Cat.Count];
        ledger[(int)FrameLedger.Cat.JitCompile] = 600_000;
        ledger[(int)FrameLedger.Cat.GuestGpuWait] = 40_000;
        (string, long, long, long)[] files =
        [
            ("app0:/dll/mscorlib.dll", 2_684_354, 2_000, 48),
            ("app0:/dll/System.dll", 1_027_604, 1_000, 19),
        ];
        BootPhases.GuestThreadTime[] threads =
        [
            new("ScePsmMain", 4_530_000, 0, 140_000, 1_200_000_000, 5_800_000_000),
            new("scePssThread", 260_000, 0, 0, 60_000_000, 80_000_000),
        ];
        BootPhases.HleCharge[] charges =
        [
            new("sceKernelSignalSema", 211_724, 2_540_688_000),
            new("sceKernelWaitSema", 211_724, 2_540_688_000),
            new("sceKernelDelayThread", 23_107, 277_284_000),
            new("sceKernelGetThreadId", 5, 100),
        ];
        KeyValuePair<string, long>[] written =
        [
            new("savedata0:shadercache/7A57.vpx", 1_603),
            new("savedata0:shadercache/7A57.fpx", 3_859),
        ];
        return BootPhases.Format(27_380_000, ledger, files, 1_250_000, threads, charges, 37.3, 333_000_000, Frequency, written);
    }

    [Fact]
    public void TheLineSplitsTheBootByKindOfWork()
    {
        string line = Line();
        Assert.StartsWith("PERF boot phases (launch to the first frame 27.38 s, process CPU 37.3 s): ", line);
        // the emulated CPU the guest is paced to: its own code and what the HLE calls charged
        Assert.Contains("emulated CPU (333 MHz) 1.26 G cycles of guest code (3.78 s) + 5.88 G charged by HLE calls (17.66 s)", line);
        // the HLE functions that charged the most first
        Assert.Contains("most charged by sceKernelSignalSema 211724 calls 2541 M (7.63 s), sceKernelWaitSema 211724 calls 2541 M (7.63 s), sceKernelDelayThread 23107 calls 277 M (0.83 s)", line);
        // the host: generated code, the ARM compilation on the guest threads and in the background
        Assert.Contains("host: guest generated code 4.79 s", line);
        Assert.Contains("ARM code compiled on the guest threads 0.14 s, in the background 0.60 s", line);
        Assert.Contains("busiest threads ScePsmMain 4.53/0.00/0.14 s, scePssThread 0.26/0.00/0.00 s", line);
        // the files: bytes, reads, host time and the storage model's wait, the largest first
        Assert.Contains("file reads 3.5 MB in 67 reads, 2 files, host 3 ms, storage model wait 1.25 s", line);
        Assert.Contains("largest app0:/dll/mscorlib.dll 2.56 MB 48 reads 2 ms, app0:/dll/System.dll 0.98 MB 19 reads 1 ms", line);
        // what a first boot leaves for the next ones (the title's own caches), the largest first
        Assert.Contains("; files written 2 (5.3 KB), largest savedata0:shadercache/7A57.fpx 3.8 KB, savedata0:shadercache/7A57.vpx 1.6 KB; shaders on", line);
        Assert.Contains("guest waits on the GPU 0.04 s", line);
    }

    [Fact]
    public void AnUnpacedRunSaysSo()
    {
        string line = BootPhases.Format(1_000_000, new long[(int)FrameLedger.Cat.Count], [], 0, [], [], 1, 0, Frequency);
        Assert.Contains("emulated CPU (unpaced) 0.00 G cycles of guest code (0.00 s)", line);
    }
}

/// <summary>The line in the F8 capture: a recording starts long after the first frame, so its context.txt carries the
/// line the log had.</summary>
[Collection("guest")]
public sealed class BootPhasesCaptureTests(GuestMemoryFixture fixture)
{
    [Fact]
    public void TheFilesTheTitleWritesBeforeItsFirstFrameAreInTheLine()
    {
        using var harness = new HleHarness(fixture, "bootwrites");
        IoFileMgr io = harness.Module<IoFileMgr>();
        BootPhases.Begin();
        harness.OnGuest(_ =>
        {
            int fd = io.sceIoOpen("ux0:data/cache.bin", 0x602, 0x1FF); // SCE_O_WRONLY | CREAT | TRUNC
            Assert.True(fd > 0, $"0x{fd:X8}");
            Assert.Equal(5, io.sceIoWrite(fd, harness.Str("abcde"), 5));
            Assert.Equal(5, io.sceIoPwrite(fd, harness.Str("fghij"), 5, 5));
            Assert.Equal(0, io.sceIoClose(fd));
        });
        string? line = BootPhases.TakeLine([], []);
        Assert.NotNull(line);
        Assert.Contains("files written 1 (0.0 KB), largest ux0:data/cache.bin", line);
    }

    [Fact]
    public void TheSaveDataFilesWrittenThroughAppUtilAreInTheLineToo()
    {
        using var harness = new HleHarness(fixture, "bootsaves");
        string save = Path.Combine(harness.Root, "savedata");
        Directory.CreateDirectory(save);
        harness.Emu.Vfs.Mount("savedata0", save);
        uint file = harness.Alloc(64); // SceAppUtilSaveDataFile: path, buffer, size
        GuestMemory.Fill(file, 0, 64);
        GuestMemory.W32(file, harness.Str("shadercache/7A57.vpx"));
        GuestMemory.W32(file + 4, harness.Alloc(2048));
        GuestMemory.W32(file + 8, 2048);
        BootPhases.Begin();
        harness.Module<AppUtil>().SaveFiles(file, 1);
        string? line = BootPhases.TakeLine([], []);
        Assert.NotNull(line);
        Assert.Contains("files written 1 (2.0 KB), largest shadercache/7A57.vpx 2.0 KB", line);
    }

    [Fact]
    public void TheCapturesContextCarriesTheSessionsLine()
    {
        using var harness = new HleHarness(fixture, "bootphases");
        BootPhases.Begin();
        Assert.DoesNotContain("PERF boot phases", CaptureContext.Describe(harness.Emu, "start"));
        string? line = BootPhases.TakeLine([], []);
        Assert.NotNull(line);
        Assert.Contains(line, CaptureContext.Describe(harness.Emu, "start"));
        Assert.Null(BootPhases.TakeLine([], [])); // one line per session
    }
}
