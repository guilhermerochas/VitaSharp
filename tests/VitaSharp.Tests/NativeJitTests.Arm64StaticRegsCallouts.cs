using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// What a callout costs with static registers (<see cref="Arm64Emitter.StaticRegs"/>, VITASHARP_JIT_SRA=1): which of the
/// eleven fixed guest registers the code around it stores to the state and loads back.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    private const string CoreHandlerLoop = "core handler";

    /// <summary>Loops with callouts apart from each other: the name, the words, and the most registers one iteration may
    /// store and load around them (a copy of all eleven around each callout is 11 and 11 per callout).</summary>
    private static readonly (string Name, string Words, int Stores, int Loads)[] s_calloutLoops =
    [
        // vqshl.s32 d0,d1,d2; subs r2,r2,#1; bne. The registers the block does not touch still go to the state and
        // back: what an earlier block left in them is not known here, and the call destroys x5-x15
        ("alone", "F2220411,E2522001,1AFFFFFC", 11, 11),
        // vqshl; add r5,r5,r2; vqshl; subs; bne. Between the callouts only R2 and R5 are read (loaded with the other
        // half of their pairs), and R5's new value reaches its register at the end of the block: the second callout
        // stores nothing
        ("integer between", "F2220411,E0855002,F2253414,E2522001,1AFFFFFA", 11, 13),
        // vqshl; mov r0,#1; mov r1,#2; vqshl; subs; bne. R0 and R1 are written before anything reads them
        ("overwritten", "F2220411,E3A00001,E3A01002,F2253414,E2522001,1AFFFFF9", 11, 9),
        // vqshl; mrs r6,apsr; add r5,r5,r2; mrs r7,apsr; subs; bne. MRS's handler writes a guest register, so the state is
        // the truth after it, but only what changed since the last copy is stored before it. After such a callout the
        // block leaves through an indirect exit, which no loop links: one run is one iteration
        (CoreHandlerLoop, "F2220411,E10F6000,E0855002,E10F7000,E2522001,1AFFFFF9", 12, 15),
    ];

    /// <summary>
    /// A callout stores only the guest registers written since the state last had them, and loads back only the ones
    /// something reads before the next callout, the rest at the first branch or exit; nothing around a callout copied
    /// all eleven fixed registers both ways before (11 stores + 11 loads per callout). Every loop ends with the
    /// interpreter's state, and a callout that stops the block leaves the state the code without the key leaves.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64StaticRegsCalloutKeepsOnlyWhatIsNeeded()
    {
        if (Arm64Runner.Native)
        {
            return; // counts state accesses with Unicorn hooks
        }

        EnsureGuestPages();
        using var arena = new ArenaScope();
        bool was = Arm64Emitter.StaticRegs, wasVerify = Arm64Emitter.VerifyAllocation;
        Arm64Emitter.VerifyAllocation = true;
        const int Iterations = 40;
        const int Registers = 11;
        var problems = new List<string>();
        var stopped = new Dictionary<(string, int), uint[]>();
        try
        {
            foreach (bool staticRegs in new[] { false, true })
            {
                Arm64Emitter.StaticRegs = staticRegs;
                using var sandbox = new Arm64Sandbox(countInstructions: true);
                foreach ((string name, string words, int maxStores, int maxLoads) in s_calloutLoops)
                {
                    sandbox.GuestRegisterAccesses = 0;
                    sandbox.GuestRegisterStores = 0;
                    long calloutsBefore = sandbox.Callouts;
                    bool linked = name != CoreHandlerLoop;
                    int runs = linked ? Iterations : 1, counted = linked ? Iterations - 1 : 1;
                    (double executed, int size, string diff) = linked ? MeasureLoop(sandbox, false, words, Iterations) : MeasureOnce(sandbox, words);
                    int callouts = (int)((sandbox.Callouts - calloutsBefore) / runs);
                    // without the epilogue's stores and the trampoline's loads of the run itself
                    double stores = (double)(sandbox.GuestRegisterStores - Registers) / counted;
                    double loads = (double)(sandbox.GuestRegisterAccesses - sandbox.GuestRegisterStores - Registers) / counted;
                    if (staticRegs)
                    {
                        output.WriteLine($"{name,-16} {callouts} callouts, {executed,5:F1} host instr/iteration, {size,4} words, {stores,4:F1} registers stored and {loads,4:F1} loaded per iteration");
                        if (stores > maxStores || loads > maxLoads)
                        {
                            problems.Add($"{name}: {stores:F1} stored and {loads:F1} loaded per iteration around {callouts} callouts, at most {maxStores} and {maxLoads}");
                        }
                    }
                    else
                    {
                        output.WriteLine($"{name,-16} {callouts} callouts, {executed,5:F1} host instr/iteration, {size,4} words without static registers");
                    }

                    if (diff.Length > 0)
                    {
                        problems.Add($"sra {staticRegs} {name}:{diff}");
                    }

                    CompiledBlock compiled = NativeArm64Compiler.Instance.Compile(BlockBuilder.Build(CodeBase, false), sandbox.Stubs)!;
                    for (int fail = 0; fail < callouts; fail++)
                    {
                        uint[] after = RunStoppedAtCallout(sandbox, compiled, fail);
                        if (!staticRegs)
                        {
                            stopped[(name, fail)] = after;
                        }
                        else if (!after.AsSpan().SequenceEqual(stopped[(name, fail)]))
                        {
                            problems.Add($"{name} stopped at callout {fail}: {FormatWords(after)} with static registers, {FormatWords(stopped[(name, fail)])} without");
                        }
                    }
                }
            }
        }
        finally
        {
            Arm64Emitter.StaticRegs = was;
            Arm64Emitter.VerifyAllocation = wasVerify;
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary><see cref="MeasureLoop"/> for a block no exit of which can be linked: one run, counted.</summary>
    private (double Executed, int Words, string Diff) MeasureOnce(Arm64Sandbox sandbox, string words)
    {
        Span<byte> code = GuestMemory.Span(CodeBase, 0x1000);
        code.Clear();
        GuestBytes(false, words).CopyTo(code);
        Block block = BlockBuilder.Build(CodeBase, false);
        CompiledBlock compiled = NativeArm64Compiler.Instance.Compile(block, sandbox.Stubs)!;
        CpuState* s = CpuState.Allocate();
        try
        {
            PerfState(s, false, 5);
            CpuCore.Interpret(s, block);
            Snapshot interp = Take(s, null);
            PerfState(s, false, 5);
            s->CycleAcc = 0;
            s->CheckWindow = 1L << 40;
            sandbox.Executed = 0;
            sandbox.Counting = true;
            sandbox.Run(s, compiled.NativeEntry);
            sandbox.Counting = false;
            return (sandbox.Executed, compiled.Native!.Value.Size / 4, Diff(interp, Take(s, null)));
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    /// <summary>R0-R14 in the state after the block ran until its callout number <paramref name="fail"/>, which reports a
    /// data abort (a host register the call destroyed would read as its number * 256).</summary>
    private static uint[] RunStoppedAtCallout(Arm64Sandbox sandbox, CompiledBlock compiled, int fail)
    {
        CpuState* s = CpuState.Allocate();
        try
        {
            PerfState(s, false, 5);
            for (int r = 3; r < 15; r++)
            {
                s->R[r] = 0x1234_0000u + (uint)r;
            }

            s->CycleAcc = 0;
            s->CheckWindow = 1L << 40;
            sandbox.FailCalloutAt = sandbox.Callouts + fail;
            sandbox.Run(s, compiled.NativeEntry);
            sandbox.FailCalloutAt = -1;
            uint[] after = new uint[15];
            for (int r = 0; r < 15; r++)
            {
                after[r] = s->R[r];
            }

            return after;
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    private static string FormatWords(uint[] words) => string.Join(' ', words.Select(w => w.ToString("X8")));

    /// <summary>
    /// Data aborts after callouts in the same block: the abort's exit (entered by a guard or by a host fault) stores the
    /// fixed host registers, so the ones a callout left only in the state are loaded before an instruction that can
    /// fault, also when that instruction's result is computed straight into its guest register.
    /// </summary>
    public static TheoryData<bool, string, AbortBase, int, AbortBase, int, int> CalloutAbortCases => new()
    {
        { false, "F2220411,E5901000,EAFFFFFE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, 4 },          // vqshl; ldr r1, [r0]
        { false, "F2220411,E2855001,E4901004,EAFFFFFE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, 8 }, // vqshl; add r5; ldr r1, [r0], #4
        { false, "F2220411,E3A04007,F2253414,E8A0001E,EAFFFFFE", AbortBase.DataEnd, -8, AbortBase.Mapped, 0x100, 12 }, // vqshl; mov r4; vqshl; stmia r0!, {r1-r4}
        { false, "E10F6000,E8B0001E,EAFFFFFE", AbortBase.DataEnd, -8, AbortBase.Mapped, 0x100, 4 },          // mrs r6; ldmia r0!, {r1-r4}
        { false, "F2220411,E5900000,F2253414,EAFFFFFE", AbortBase.Mapped, 0x100, AbortBase.Mapped, 0x200, -1 }, // vqshl; ldr r0, [r0] (mapped); vqshl
        { false, "F2220411,E1550005,05901000,EAFFFFFE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, 8 }, // vqshl; cmp r5, r5; ldreq r1, [r0]
        { true, "EF220411,6801,E7FE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, 4 },                  // vqshl (32-bit); ldr r1, [r0]
    };

    [Arm64SandboxTheory]
    [MemberData(nameof(CalloutAbortCases))]
    public void Arm64StaticRegsDataAbortsAfterCalloutsMatchTheInterpreter(bool thumb, string words, AbortBase r0, int r0Offset, AbortBase sp, int spOffset, int abortAt) =>
        Arm64StaticRegsDataAbortsMatchTheInterpreter(thumb, words, r0, r0Offset, sp, spOffset, abortAt);
}
