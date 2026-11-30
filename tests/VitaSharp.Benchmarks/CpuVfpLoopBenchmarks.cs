using BenchmarkDotNet.Attributes;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;

namespace VitaSharp.Benchmarks;

/// <summary>
/// Scalar VFP code in the native backend through the dispatcher (<see cref="CpuCore.Run"/>, blocks compiled and linked
/// in setup): a 4,096-iteration loop in the Vita's FPSCR mode whose body is 8 dependent single-precision ops in one
/// block ("inline"), or 4 ops in a function called per iteration ("call": a block exit and entry around each group).
/// Measures what the VFP fast paths cost per op, MXCSR handling included.
/// </summary>
public unsafe class CpuVfpLoopBenchmarks
{
    private static uint VfpS(uint baseOp, int d, int n, int m) =>
        baseOp | (uint)(d & 1) << 22 | (uint)(n >> 1) << 16 | (uint)(d >> 1) << 12 | (uint)(n & 1) << 7 | (uint)(m & 1) << 5 | (uint)(m >> 1);

    private static uint Vadd(int d, int n, int m) => VfpS(0xEE300A00, d, n, m);
    private static uint Vsub(int d, int n, int m) => VfpS(0xEE300A40, d, n, m);
    private static uint Vmul(int d, int n, int m) => VfpS(0xEE200A00, d, n, m);
    private static uint Vmla(int d, int n, int m) => VfpS(0xEE000A00, d, n, m);

    private static uint[] InlineLoop() =>
    [
        0xE3A01000,      // 00 mov r1, #0
        Vadd(2, 0, 1),   // 04 loop: 8 dependent ops on s0 = 1.0, s1 = 0.5 (s0/s1 never written)
        Vmul(3, 2, 0),
        Vadd(4, 3, 1),
        Vmla(5, 2, 3),
        Vsub(6, 4, 5),
        Vmul(7, 6, 1),
        Vadd(8, 7, 1),
        Vmul(9, 8, 0),
        0xE2811001,      // 24 add r1, r1, #1
        0xE3510A01,      // 28 cmp r1, #0x1000
        0xBAFFFFF4,      // 2C blt loop (0x04)
        0xEF000042,      // 30 svc #0x42
        0xEAFFFFFE,      // 34 b .
    ];

    private static uint[] CallLoop() =>
    [
        0xE3A01000,      // 00 mov r1, #0
        0xEB000004,      // 04 loop: bl func (0x1C)
        0xE2811001,      // 08 add r1, r1, #1
        0xE3510A01,      // 0C cmp r1, #0x1000
        0xBAFFFFFB,      // 10 blt loop (0x04)
        0xEF000042,      // 14 svc #0x42
        0xEAFFFFFE,      // 18 b .
        Vadd(2, 0, 1),   // 1C func
        Vmul(3, 2, 0),
        Vadd(4, 3, 1),
        Vmla(5, 2, 3),
        0xE12FFF1E,      // bx lr
    ];

    [Params("inline", "call")] public string Body = "inline";

    private GuestMemory? _memory;
    private CpuCore? _core;
    private long _oldRate;

    [GlobalSetup]
    public void Setup()
    {
        _memory = GuestCode.Map();
        GuestCode.Write(GuestCode.CodeBase, Body == "call" ? CallLoop() : InlineLoop());
        _oldRate = CpuCore.InstructionsPerSecond;
        CpuCore.InstructionsPerSecond = 0;
        NativeX64Compiler.Instance.HotInstructions = 1;
        Jit.Enabled = true;
        if (!Jit.Select("native"))
        {
            throw new InvalidOperationException("the native backend is not supported here");
        }

        _core = new CpuCore(new BlockCache());
        for (int i = 0; i < 8; i++)
        {
            RunLoop();
            Jit.WaitIdle(TimeSpan.FromSeconds(60));
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _core?.Dispose();
        _memory?.Dispose();
        CpuCore.InstructionsPerSecond = _oldRate;
    }

    [Benchmark]
    public uint RunLoop()
    {
        CpuState* s = _core!.State;
        s->R[15] = GuestCode.CodeBase;
        s->Thumb = 0;
        s->R[13] = GuestCode.DataBase + 0xF000;
        s->Fpscr = 0x0300_0000; // the Vita's mode: DN + FZ, round to nearest
        ((uint*)s->D)[0] = 0x3F800000;
        ((uint*)s->D)[1] = 0x3F000000;
        if (_core.Run() != ExitReason.Svc)
        {
            throw new InvalidOperationException("the loop did not reach its svc");
        }

        return ((uint*)s->D)[9];
    }
}
