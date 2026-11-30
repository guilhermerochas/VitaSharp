using VitaSharp.Core;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Tests;

/// <summary>
/// A save state asked for while a process is still starting (its executable loaded, the module_start of a library
/// still running, its main thread not made yet) is deferred with that reason: the start's half-done work lives on host
/// threads a state cannot hold (the start task waiting for module_start, the main thread it makes next), so a state
/// taken there brought the process back without its main thread. Before, the save only refused a process without a
/// main module or not running, and both were already set during the start. Once the process runs, the next try saves.
/// Both the first process (the shell starting) and one the shell starts are covered.
/// </summary>
[Collection("guest")]
public sealed class SaveStateDeferredWhileStartingTests
{
    private const string SpinModuleName = "VsSpinStart";

    private readonly GuestMemoryFixture _fixture;

    public SaveStateDeferredWhileStartingTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            if (fixture.Memory.FindBlock(address) is { } leftover)
            {
                fixture.Memory.Free(leftover.Address);
            }
        }
    }

    /// <summary>A library whose module_start spins until the word right after its code (in its own writable segment)
    /// is not zero; <paramref name="flagOffset"/> is that word's offset in the segment.</summary>
    private static byte[] SpinningLibrary(out uint flagOffset)
    {
        SceModuleBuilder builder = new SceModuleBuilder(SpinModuleName).CodeSegmentFlags(7);
        // ldr r0, [pc, #8] (the word at +12); cmp r0, #0; beq back to the ldr; movs r0, #0; bx lr; pad; the word
        int spin = builder.Thumb(0x4802, 0x2800, 0xD0FC, 0x2000, 0x4770, 0x0000, 0x0000, 0x0000);
        builder.StartWith(spin);
        flagOffset = (builder.AddressOf(0, spin) & ~1u) + 12;
        return builder.Build();
    }

    private static void ReleaseStart(Emulator process, uint flagOffset)
    {
        LoadedModule spinning = process.Kernel.Modules.Values.Single(m => m.Name == SpinModuleName);
        using (AddressSpace.Use(process.Space))
        {
            GuestMemory.W32(spinning.Segments[0].Address + flagOffset, 1);
        }
    }

    private static void WaitInModuleStart(Emulator process) =>
        HleHarness.Until(() => process.Kernel.Threads.Any(t => t.Name == "start:" + SpinModuleName), "the library's module_start");

    private static string NewStatePath() => Path.Combine(Path.GetTempPath(), $"vitasharp-starting-{Guid.NewGuid():N}.vss");

    /// <summary>The shell starts an application whose library's module_start has not returned: the save is deferred
    /// naming the application; once it returns and the application runs, the save is taken.</summary>
    [Fact]
    public void ASaveWhileAnApplicationIsStartingIsDeferredWithItsName()
    {
        string statePath = NewStatePath();
        try
        {
            using var harness = new HleHarness(_fixture, "starting-app");
            Emulator shell = harness.Emu;
            shell.LoadTitle(SyntheticTitle.Install(harness.Root, "VSTS00001"));
            shell.Start();
            Assert.False(shell.Starting);
            string appDir = SyntheticTitle.Install(harness.Root, "VSTS00002");
            Directory.CreateDirectory(Path.Combine(appDir, "sce_module"));
            // a library the process preloads from its own sce_module folder
            File.WriteAllBytes(Path.Combine(appDir, "sce_module", "libpvf.suprx"), SpinningLibrary(out uint flagOffset));
            using var started = new ManualResetEventSlim();
            Emulator app = shell.SpawnProcess(appDir, "eboot.bin", [], started: _ => started.Set());
            WaitInModuleStart(app);
            Assert.True(app.Starting);

            SnapshotException deferred = Assert.ThrowsAny<SnapshotException>(() => SaveStates.Save(shell, statePath, timeoutMs: 60_000));
            Assert.Contains("save state deferred", deferred.Message);
            Assert.Contains("VSTS00002", deferred.Message);
            Assert.Contains("still starting", deferred.Message);
            Assert.False(File.Exists(statePath));

            ReleaseStart(app, flagOffset);
            Assert.True(started.Wait(60_000), "the application did not start");
            HleHarness.Until(() => !app.Starting, "the end of the application's start");
            SaveStates.Save(shell, statePath, timeoutMs: 60_000);
            Assert.True(File.Exists(statePath));
            app.Stop();
            shell.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    /// <summary>The system's first process (the shell) while its own libraries start: the save is deferred too, and
    /// taken once its main thread runs.</summary>
    [Fact]
    public void ASaveWhileTheFirstProcessIsStartingIsDeferred()
    {
        string statePath = NewStatePath();
        try
        {
            using var harness = new HleHarness(_fixture, "starting-first");
            Emulator shell = harness.Emu;
            string dir = SyntheticTitle.Install(harness.Root, "VSTS00001");
            File.WriteAllBytes(Path.Combine(dir, "spin.suprx"), SpinningLibrary(out uint flagOffset));
            shell.LoadTitle(dir);
            shell.LoadModule("app0:spin.suprx");
            using var startReturned = new ManualResetEventSlim();
            var starter = new Thread(() =>
            {
                shell.Start();
                startReturned.Set();
            })
            { IsBackground = true, Name = "test: first process start" };
            starter.Start();
            WaitInModuleStart(shell);
            Assert.True(shell.Starting);

            SnapshotException deferred = Assert.ThrowsAny<SnapshotException>(() => SaveStates.Save(shell, statePath, timeoutMs: 60_000));
            Assert.Contains("save state deferred", deferred.Message);
            Assert.Contains("VSTS00001", deferred.Message);

            ReleaseStart(shell, flagOffset);
            Assert.True(startReturned.Wait(60_000), "the first process did not start");
            Assert.False(shell.Starting);
            SaveStates.Save(shell, statePath, timeoutMs: 60_000);
            Assert.True(File.Exists(statePath));
            shell.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }
}
