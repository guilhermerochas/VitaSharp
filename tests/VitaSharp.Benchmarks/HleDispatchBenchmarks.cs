using BenchmarkDotNet.Attributes;
using VitaSharp.Core;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Benchmarks;

/// <summary>
/// The guest thread's HLE dispatch end to end: a guest loop makes 4,096 calls to a host HLE function that only sets its
/// result, on a real guest thread (interpreter). <see cref="InCore"/>: the call runs inside <see cref="Cpu.CpuCore.Run"/>
/// (the <c>ISvcHandler</c> path every game takes), else every SVC leaves the core and goes through the thread's turn
/// loop (<c>RunUntilTrap</c>) and its dispatcher, as when the core has no handler. Measures the dispatcher and the turn
/// loop around the HLE body, not the body.
/// </summary>
public class HleDispatchBenchmarks
{
    private const int Calls = 4096;

    [Params(true, false)] public bool InCore = true;

    private GuestMemory? _memory;
    private Emulator? _emu;
    private string _root = "";
    private GuestThread? _thread;
    private uint _loop;
    private uint _result;
    private bool _stop;
    private long _oldRate;
    private readonly SemaphoreSlim _go = new(0);
    private readonly SemaphoreSlim _done = new(0);

    [GlobalSetup]
    public void Setup()
    {
        _oldRate = CpuCore.InstructionsPerSecond;
        CpuCore.InstructionsPerSecond = 0; // unpaced: the guest clock's pacing would sleep and hide the dispatch
        _memory = new GuestMemory();
        _root = Path.Combine(Path.GetTempPath(), "vitasharp-bench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _emu = new Emulator(new EmulatorOptions { FsRoot = _root, Memory = _memory, EnableJit = false, CpuBackend = "interp" });
        uint function = _emu.Hle.RegisterHostFunction("bench:dispatch", context => context.Return(1u));
        _loop = _memory.Alloc(0x40, "bench hle loop");
        GuestMemory.W32(_loop + 0x00, 0xE3A04000); // mov r4, #0
        GuestMemory.W32(_loop + 0x04, 0xE1A0500E); // mov r5, lr
        GuestMemory.W32(_loop + 0x08, 0xEB000004); // loop: bl stub (0x20)
        GuestMemory.W32(_loop + 0x0C, 0xE2844001); // add r4, r4, #1
        GuestMemory.W32(_loop + 0x10, 0xE3540A01); // cmp r4, #0x1000
        GuestMemory.W32(_loop + 0x14, 0xBAFFFFFB); // blt loop
        GuestMemory.W32(_loop + 0x18, 0xE12FFF15); // bx r5
        Core.Loader.Linker.WriteHleStub(_loop + 0x20, function, 0);
        _emu.Code.Invalidate(_loop, 0x40);
        _thread = _emu.Kernel.CreateThread("bench-hle", 0, 0x10000100, 0x10000, 0, 0x70000);
        _thread.HostBody = Body;
        if (_thread.Start(0, 0) != 0)
        {
            throw new InvalidOperationException("the guest thread did not start");
        }
    }

    private void Body(GuestThread thread)
    {
        while (true)
        {
            _go.Wait();
            if (_stop)
            {
                return;
            }

            thread.Core.SvcHandler = InCore ? thread : null;
            _result = thread.CallGuest(_loop);
            _done.Release();
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _stop = true;
        _go.Release();
        _thread?.WaitForExit(5000);
        _emu?.Dispose();
        _memory?.Dispose();
        CpuCore.InstructionsPerSecond = _oldRate;
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Benchmark(OperationsPerInvoke = Calls)]
    public uint HleCall()
    {
        _go.Release();
        _done.Wait();
        return _result;
    }
}
