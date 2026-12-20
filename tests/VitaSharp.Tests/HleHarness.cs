using System.Reflection;
using VitaSharp.Core;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// A full interpreter-backed <see cref="Emulator"/> (no game loaded) for HLE module tests, with helpers to call module
/// functions by name (they are mostly private: the binder reaches them through [Hle]) and to run code on guest threads,
/// which the kernel calls need (the calling thread, blocking waits, the emulated cores).
/// </summary>
public sealed class HleHarness : IDisposable
{
    private readonly GuestMemoryFixture _fixture;
    private readonly string _tag;
    private readonly List<GuestThread> _threads = [];
    private readonly GuestMemoryScope _memoryScope;
    public string Root { get; }

    /// <summary>The local PSN services' folder of this console (<see cref="EmulatorOptions.NpRoot"/>): the default one is
    /// next to <see cref="Root"/>, so every test of the machine would share it.</summary>
    public string NpRoot { get; }

    public Emulator Emu { get; }

    public HleHarness(GuestMemoryFixture fixture, string tag, bool? kernelPlugins = null, string cpuBackend = "interp", Core.Hle.ConsoleModel model = Core.Hle.ConsoleModel.Handheld, string? codeCacheDir = null)
    {
        _fixture = fixture;
        _tag = tag;
        _memoryScope = new GuestMemoryScope(fixture.Memory);
        Root = Path.Combine(Path.GetTempPath(), $"vitasharp-{tag}-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        NpRoot = Root + "-np";
        Emu = new Emulator(new EmulatorOptions { FsRoot = Root, NpRoot = NpRoot, Memory = fixture.Memory, EnableJit = cpuBackend != "interp", CpuBackend = cpuBackend, KernelPlugins = kernelPlugins, KernelPluginsDir = Path.Combine(Root, "kernel_plugins"), Model = model, CodeCacheDir = codeCacheDir });
    }

    /// <summary>
    /// The page of <paramref name="address"/> as no test ever used it: unmapped and holding zeros. Guest memory is one per
    /// process and host writes to unmapped pages stay there (the JIT tests write page 0), so a test that expects an
    /// unmapped page to read zeros calls this first.
    /// </summary>
    public static unsafe void ResetUnmappedPage(uint address)
    {
        GuestMemory.TolerateFault(GuestMemory.Base, address); // accessible to the host, also where host faults find the aborts
        GuestMemory.Span(address & ~(GuestMemory.PageSize - 1), (int)GuestMemory.PageSize).Clear();
        GuestMemory.MappedTable(GuestMemory.Base)[address >> 12] = 0;
    }

    /// <summary>The kernel modules of <paramref name="emu"/>'s system: the kernel process's (every kernel module lives
    /// there once), or the emulator's own before the first kernel module loads.</summary>
    public static System.Collections.Concurrent.ConcurrentDictionary<int, Core.Loader.LoadedModule> KernelModules(Emulator emu) => (emu.Vita.KernelProcess ?? emu).Kernel.Modules;

    /// <summary>The linker of <paramref name="emu"/>'s kernel (the kernel process's): the kernel modules' own imports.</summary>
    public static Core.Loader.Linker KernelLinker(Emulator emu) => (emu.Vita.KernelProcess ?? emu).Linker;

    public void Dispose()
    {
        foreach (GuestThread t in _threads)
        {
            t.Core.StopRequested = true;
            t.WaitForExit(5000);
        }
        try
        {
            Emu.Dispose();
        }
        finally
        {
            // the scope ends also when the end threw: an open scope is process-wide (GuestMemoryScope.s_open), and while
            // one stays open no later harness gives its memory back (CI 06/12/2026: after one Dispose threw, the
            // EmulatorLifetimeTests found their blocks still there)
            _memoryScope.End(Emu);
        }

        TempFolder.DeleteQuietly(Root);
        if (Directory.Exists(NpRoot))
        {
            TempFolder.DeleteQuietly(NpRoot);
        }
    }

    public T Module<T>() => Emu.Hle.Modules.OfType<T>().Single();

    public static object? Invoke(object module, string name, params object?[] args)
    {
        const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        // the C# method, or the method exporting the name as an alias ([Hle("sceKernelWaitSemaCB")] on sceKernelWaitSema)
        MethodInfo m = module.GetType().GetMethod(name, All)
            ?? module.GetType().GetMethods(All).SingleOrDefault(x => x.GetCustomAttributes<VitaSharp.Core.Hle.HleAttribute>().Any(a => a.Name == name))
            ?? throw new MissingMethodException(module.GetType().Name, name);
        try
        {
            return m.Invoke(module, args);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    public static int Call(object module, string name, params object?[] args) => Convert.ToInt32(Invoke(module, name, args));

    public uint Alloc(uint size)
    {
        uint p = _fixture.Memory.Alloc(size, _tag);
        GuestMemory.Fill(p, 0, size);
        return p;
    }

    public uint Str(string s)
    {
        uint p = Alloc((uint)System.Text.Encoding.UTF8.GetByteCount(s) + 1);
        GuestMemory.WriteCString(p, s);
        return p;
    }

    /// <summary>A guest word holding <paramref name="v"/> (timeouts, in/out counts).</summary>
    public uint Word(uint v)
    {
        uint p = Alloc(8);
        GuestMemory.W32(p, v);
        return p;
    }

    /// <summary>Starts <paramref name="body"/> on a new guest thread; <see cref="Join"/> waits for it and rethrows.</summary>
    public GuestRun Start(Action<GuestThread> body, string name = "hle-test", int priority = 0x10000100, int affinity = 0x70000)
    {
        var run = new GuestRun();
        GuestThread t = Emu.Kernel.CreateThread(name, 0, priority, 0x10000, 0, affinity);
        run.Thread = t;
        t.HostBody = th =>
        {
            try
            {
                body(th);
            }
            catch (GuestThreadExitException)
            {
                throw;
            }
            catch (Exception e)
            {
                run.Failure = e;
            }
        };
        _threads.Add(t);
        Assert.Equal(0, t.Start(0, 0));
        return run;
    }

    /// <summary>Waits for <paramref name="run"/> to end. The limit only guards against a hang (2 min, as <see cref="Until"/>):
    /// a thread that must end is waited for, never timed on the host's clock.</summary>
    public void Join(GuestRun run, int timeoutMs = 120_000)
    {
        Assert.True(run.Thread.WaitForExit(timeoutMs), $"guest thread '{run.Thread.Name}' did not finish");
        if (run.Failure != null)
        {
            throw new Xunit.Sdk.XunitException(run.Failure.ToString());
        }
    }

    /// <summary>Runs <paramref name="body"/> on a guest thread and waits for it.</summary>
    public void OnGuest(Action<GuestThread> body, string name = "hle-test")
    {
        GuestRun r = Start(body, name);
        Join(r);
    }

    /// <summary>Polls until <paramref name="cond"/> holds (another guest thread reaching a wait). The limit only guards
    /// against a hang (2 min): 10 s failed a recording start on a loaded machine (SessionCaptureFlowTests, full suite
    /// with every core busy), and a test never depends on how fast the host is.</summary>
    public static void Until(Func<bool> cond, string what)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > 120_000)
            {
                throw new Xunit.Sdk.XunitException($"timed out waiting for {what}");
            }

            Thread.Sleep(1);
        }
    }

    /// <summary>The thread's timed wait has blocked: its limit is armed and it gave its emulated core away, so the call
    /// went through the scheduler. An armed limit alone is not that: between arming and blocking the host can hold the
    /// thread, and a clock moved there makes the wait end without blocking.</summary>
    public static bool Blocked(GuestThread thread) => thread.WaitLimitUs >= 0 && !Volatile.Read(ref thread.HasCore);

    /// <summary>Polls until <paramref name="run"/>'s timed wait has blocked (<see cref="Blocked"/>) or its body failed.</summary>
    public static void UntilBlocked(GuestRun run, string what)
    {
        Until(() => Blocked(run.Thread) || run.Failure != null, what);
    }

    public sealed class GuestRun
    {
        public GuestThread Thread = null!;
        public Exception? Failure;
        public int Result;
    }
}
