using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Cpu.Backends;

/// <summary>
/// Native x86-64 backend: guest block -> IR (<see cref="ArmFrontend"/>) -> dead-code/lazy-flag pass ->
/// x64 machine code (<see cref="X64Emitter"/>, Iced encoder) in the W^X code arena (<see cref="NativeRuntime"/>).
/// No Reflection.Emit: blocks run through an unmanaged function pointer, so the backend also works under Native AOT.
/// <para>
/// Unsupported instructions do not reject the block: they become callouts into the interpreter handler for just that
/// instruction (the guest state is flushed to <see cref="CpuState"/> first), so every block compiles and the inline
/// coverage grows op by op. A block is only rejected (null: the IL backend or the interpreter take it) when it would
/// need more spill slots than the frame provides. Watchpoints (VITASHARP_WATCH) disable the backend: generated loads
/// and stores do not call the watch hooks.
/// </para>
/// </summary>
public sealed unsafe class NativeX64Compiler : IBlockCompiler
{
    public static readonly NativeX64Compiler Instance = new();

    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static X64Emitter? t_emitter;
    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static ArmFrontend? t_frontend;
    private static readonly bool[] s_neonOp = Enumerable.Range(0, (int)Op.Count).Select(i => ((Op)i).ToString().StartsWith("Neon_", StringComparison.Ordinal)).ToArray();

    public string Name => "native";
    public bool IsSupported => RuntimeInformation.ProcessArchitecture == Architecture.X64 && !WriteWatch.Enabled;
    public string? UnsupportedReason =>
        RuntimeInformation.ProcessArchitecture != Architecture.X64 ? $"emits x86-64 code and this host is {RuntimeInformation.ProcessArchitecture}"
        : WriteWatch.Enabled ? "is off while write watchpoints are active" : null;
    public BackendStats Stats { get; } = new() { Phases = new() };

    /// <summary>A native block costs tens of microseconds to compile: worth it after a few thousand instructions.</summary>
    public long HotInstructions { get; set; } = 2_000;

    /// <summary>Debug: check IR structure rules on every block (tests turn it on).</summary>
    public static bool ValidateIr = Environment.GetEnvironmentVariable(EnvVars.NativeValidate) == "1";

    public CompiledBlock? Compile(Block b)
    {
        long t0 = Stopwatch.GetTimestamp();
        // per compile thread, reusing its IR buffers: the IR is consumed before this thread translates another block
        // data aborts found by host faults where the host allows it: fault exits instead of guards (HostFaultAborts)
        t_frontend ??= new ArmFrontend(X64Emitter.SupportsVec, tinyCheck: true, reuseIr: true) { HostFaultExits = HostFaultAborts.X64FaultExits };
        IrBlock ir = t_frontend.Translate(b);
        long t1 = Stopwatch.GetTimestamp();
        IrPasses.DeadCode(ir);
        if (ValidateIr)
        {
            IrPasses.Validate(ir);
        }

        long t2 = Stopwatch.GetTimestamp();
        NativeRuntime rt = NativeRuntime.Instance;
        int exits = 0;
        foreach (IrInst x in ir.Insts)
        {
            if (x.Op == IrOp.ExitStatic)
            {
                exits++;
                Jit.StaticExits?.Add((x.Imm, x.Imm2 != 0));
            }
        }

        nint* slots = rt.AllocateSlots(exits);
        X64Emitter x64Emitter = t_emitter ??= new X64Emitter(); // per compile thread: the Iced assembler and buffers are reused
        // Blocks dominated by NEON callouts run better in the IL backend once hot (it inlines the handlers, a callout
        // is a call plus two GC transitions): give them an execution budget after which they are recompiled there.
        nint tierUp = 0;
        if (TierUp && Jit.Chain.Contains(IlJitCompiler.Instance))
        {
            int simd = 0;
            foreach (IrInst x in ir.Insts)
            {
                if (x.Op == IrOp.Callout && s_neonOp[x.Imm])
                {
                    simd++;
                }
            }

            if (simd >= 2 && simd * 4 >= b.Insts.Length)
            {
                tierUp = (nint)rt.AllocateSlots(1);
                *(int*)tierUp = (int)Math.Clamp(IlJitCompiler.Instance.HotInstructions / Math.Max(1, b.Insts.Length), 64, int.MaxValue);
            }
        }
        if (!x64Emitter.PrepareWithSlots(ir, rt.Stubs, slots, 1, tierUp))
        {
            BackendStats.RejectReason = "register allocation out of spill slots";
            return null;
        }
        long t3 = Stopwatch.GetTimestamp();
        // encoded into the emitter's buffer through its one delegate: no closure, delegate or code array per block
        byte* code = rt.Code.Place(x64Emitter.PlaceEncoder, Jit.ReuseFreedCode);
        int size = x64Emitter.LastLength;
        long encode = x64Emitter.LastEncodeTicks;
        Interlocked.Add(ref CodeBytes, size);
        CountBlock(b.Insts.Length);
        HostFaultAborts.Register((ulong)code, x64Emitter.FaultSites);
        rt.Register((nint)code, size, b);
        if (NativeCodeMap.Enabled)
        {
            NativeCodeMap.Add((nint)code, size, b.Start, b.Thumb);
        }

        Stats.Phases!.Add(t1 - t0, t2 - t1, x64Emitter.AllocTicks, t3 - t2 - x64Emitter.AllocTicks, encode, Stopwatch.GetTimestamp() - t3 - encode);
        CompilePhases.Record(b);
        if (DumpCode)
        {
            Console.Error.WriteLine($"[native] {b}\n{ir}\n{X64Disassembler.Disassemble((nint)code, size)}");
        }

        bool unlogged = false; // callouts that may store to memory: the verifier cannot undo them
        foreach (IrInst x in ir.Insts)
        {
            if (x.Op is IrOp.StrEx or IrOp.StoreD || (x.Op == IrOp.Callout && NativeVerifier.MayStore((Op)x.Imm)))
            {
                unlogged = true;
            }
        }

        return new CompiledBlock(this, (nint)code, new NativeCodeInfo(size, exits, unlogged));
    }

    /// <summary>Recompile NEON-callout-heavy blocks with the IL backend once hot (VITASHARP_NATIVE_TIERUP=0 disables).</summary>
    public static bool TierUp = Environment.GetEnvironmentVariable(EnvVars.NativeTierup) != "0";

    /// <summary>Total generated machine code (diagnostics).</summary>
    public static long CodeBytes;

    /// <summary>Native blocks compiled and their guest instructions (both native backends; the report's average block size).</summary>
    public static long CompiledBlocks, CompiledGuestInstructions;

    /// <summary>ARM64 return stack (<see cref="Arm64Emitter.A64Opt.ReturnStack"/>): compiled call exits with a return
    /// landing and compiled returns that check the stack.</summary>
    public static long ReturnStackCalls, ReturnStackReturns;

    /// <summary>Counts one compiled block of <paramref name="guestInstructions"/> instructions (<see cref="Report"/>).</summary>
    public static void CountBlock(int guestInstructions)
    {
        Interlocked.Increment(ref CompiledBlocks);
        Interlocked.Add(ref CompiledGuestInstructions, guestInstructions);
    }

    /// <summary>One-line summary: code size, links, and the guest ops most often left to interpreter callouts.</summary>
    public static string Report()
    {
        long inl = ArmFrontend.InlineCount.Sum(), call = ArmFrontend.CalloutCount.Sum();
        IEnumerable<string> top = Enumerable.Range(0, (int)Op.Count).Where(i => ArmFrontend.CalloutCount[i] > 0)
            .OrderByDescending(i => ArmFrontend.CalloutCount[i]).Take(10)
            .Select(i => $"{(Op)i} {ArmFrontend.CalloutCount[i]}");
        long[] hits = NativeRuntime.CalloutHits;
        IEnumerable<string> hot = Enumerable.Range(0, (int)Op.Count).Where(i => hits[i] > 0).OrderByDescending(i => hits[i]).Take(10)
            .Select(i => $"{(Op)i} {hits[i] / 1000}K");
        long blocks = Math.Max(1, CompiledBlocks);
        return $"Native backend: {CodeBytes / 1024} KB code, {CompiledBlocks} blocks ({(double)CompiledGuestInstructions / blocks:F1} guest instructions, " +
               $"{CodeBytes / blocks} bytes each), return stack: {ReturnStackCalls} calls, {ReturnStackReturns} returns; {NativeRuntime.Links} links ({NativeRuntime.Unlinks} undone), {NativeRuntime.s_rewrittenWhilePublished} blocks rewritten while published, {NativeRuntime.TieredUp} blocks tiered up to IL, " +
               $"static instructions inline {inl} / callout {call} ({100.0 * inl / Math.Max(1, inl + call):F1}% inline); top callouts: {string.Join(", ", top)}; " +
               $"executed callouts {hits.Sum() / 1000}K: {string.Join(", ", hot)}; by class: {string.Join(", ", CalloutClasses.Top(40))}{NativeRuntime.HotCodeText()}{CodeStore.Text()}";
    }

    /// <summary>Debug: print IR and disassembly of every compiled block (VITASHARP_NATIVE_DUMP=1).</summary>
    public static bool DumpCode = Environment.GetEnvironmentVariable(EnvVars.NativeDump) == "1";
}

/// <summary>Size of a native block's code and its number of linkable exits. <paramref name="MoveRecord"/>: the bytes
/// at its end that say how to move it (<see cref="NativeRuntime.HotCode"/>; 0: it stays where it is).</summary>
public readonly record struct NativeCodeInfo(int Size, int Exits, bool UnloggedStores = false, bool Arm64 = false, ushort MoveRecord = 0)
{
    public string Disassemble(nint entry) => Arm64 ? Arm64Dump.Dump(entry, Size) : X64Disassembler.Disassemble(entry, Size);
}
