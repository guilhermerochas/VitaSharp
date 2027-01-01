using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu.Backends;

namespace VitaSharp.Core.Cpu.Native;

/// <summary>
/// What a guest block costs in the ARM64 backend, on any host: the block is compiled as on the phone (the budget-only
/// counters, patched exits) and the ARM64 instructions of its hot path are counted by kind, without running them. The
/// hot path goes from the entry to the linked exit with every guard passing: conditional branches fall through (the
/// backend puts its slow paths out of line; a conditional guest instruction counts as executed).
/// </summary>
/// <param name="GuestInstructions">Guest instructions of the block.</param>
/// <param name="GuestCycles">Guest cycles the block is charged.</param>
/// <param name="GuestMemory">Loads and stores of guest memory.</param>
/// <param name="State">Loads and stores of the guest registers and flags kept in memory, and of spilled values.</param>
/// <param name="Bookkeeping">The cycle budget and the dirty-page marks of the stores.</param>
/// <param name="Branches">Branches and compare-and-branches, the exit included.</param>
/// <param name="Simd">VFP and NEON operations (their loads and stores are in the memory columns).</param>
/// <param name="Other">Integer operations, constants and system instructions.</param>
/// <param name="Callouts">Calls to the interpreter or to HLE functions, whose own cost is not in the count.</param>
public readonly record struct Arm64BlockCost(int GuestInstructions, long GuestCycles, int GuestMemory, int State, int Bookkeeping, int Branches, int Simd, int Other, int Callouts)
{
    private const int StateRegister = 19, StackRegister = 31, DirtyTableRegister = 26, BudgetRegister = 28;

    /// <summary>ARM64 instructions of one execution.</summary>
    public int Instructions => GuestMemory + State + Bookkeeping + Branches + Simd + Other;

    /// <summary>The runtime of an ARM64 device. The addresses only end up in literals: the code never runs.</summary>
    private static Arm64Emitter.Runtime Device => new()
    {
        Epilogue = 0x1000,
        Callout = 0x2000,
        DispatchTable = 0x10000,
        CodeBase = 0x100000,
        PinnedCounters = (Arm64Emitter.Opts & Arm64Emitter.A64Opt.PinnedCounters) != 0,
        NoBlockCounts = true,
        TwoWayDispatch = true,
        PatchLinks = (Arm64Emitter.Opts & Arm64Emitter.A64Opt.PatchLinks) != 0,
        StaticRegs = Arm64Emitter.StaticRegs, // the code the device runs (with the pinned counters)
        NativeFlags = Arm64Emitter.NativeFlags,
    };

    /// <summary>The cost of <paramref name="b"/>, null when the backend rejects it. <paramref name="successors"/> finds
    /// the blocks its exits lead to, as for <see cref="NativeArm64Compiler"/>.</summary>
    public static Arm64BlockCost? Of(Block b, Func<uint, bool, Block?>? successors = null) => Of(b, successors, out _);

    /// <summary><see cref="Of(Block, Func{uint, bool, Block?}?)"/>, with the plain stores of the whole block and the
    /// dirty-page marks they make on the way through.</summary>
    public static Arm64BlockCost? Of(Block b, Func<uint, bool, Block?>? successors, out (int Stores, int Marks) marking) =>
        Of(b, successors, out marking, out _);

    /// <summary><see cref="Of(Block, Func{uint, bool, Block?}?, out ValueTuple{int, int})"/>, with the bytes of the whole
    /// emitted block by part (<see cref="Arm64CodeParts"/>; default when the backend rejects it).</summary>
    public static unsafe Arm64BlockCost? Of(Block b, Func<uint, bool, Block?>? successors, out (int Stores, int Marks) marking, out Arm64CodeParts parts)
    {
        marking = default;
        parts = default;
        Arm64Emitter.Runtime stubs = Device;
        IrBlock ir = NativeArm64Compiler.Lower(b, stubs, hleCallouts: true, successors ?? (static (_, _) => null), out _);
        var emitter = new Arm64Emitter();
        if (!emitter.Prepare(ir, stubs, static exit => 0x20000 + exit * 16))
        {
            return null;
        }

        marking = (emitter.GuestStores, emitter.PageMarks);
        ReadOnlySpan<uint> code = MemoryMarshal.Cast<byte, uint>(emitter.AssembleSpan());
        var exits = new HashSet<int>();
        foreach (int site in emitter.PatchSites)
        {
            if (site >= 0)
            {
                exits.Add((site & ~Arm64Emitter.SiteKindMask) / 4);
            }
        }

        int codeWords = emitter.CodeBytes / 4;
        int hotWords = emitter.HotBytes > 0 ? emitter.HotBytes / 4 : codeWords;
        parts = Parts(code, codeWords, hotWords, exits);
        return Count(code, exits, b.InstLength, b.Cycles);
    }

    /// <summary>The bytes of an emitted block by part: each instruction word by what it does (<see cref="Arm64CodeParts"/>),
    /// the literal pool after <paramref name="codeWords"/>; from <paramref name="hotWords"/> on, the out-of-line exit
    /// paths (entered by a branch only).</summary>
    internal static Arm64CodeParts Parts(ReadOnlySpan<uint> code, int codeWords, int hotWords, HashSet<int> exits)
    {
        int body = 0, state = 0, marks = 0, exitWords = 0;
        for (int at = 0; at < codeWords && at < code.Length; at++)
        {
            uint word = code[at];
            int baseRegister = (int)(word >> 5) & 31;
            bool literal = (word & 0x3B000000) == 0x18000000;
            bool access = !literal && (word & 0x0A000000) == 0x08000000;
            if (access && baseRegister is StateRegister or StackRegister)
            {
                state++;
            }
            else if ((access && baseRegister == DirtyTableRegister) || ((word & 31) == BudgetRegister && baseRegister == BudgetRegister))
            {
                marks++;
            }
            else if (at >= hotWords || exits.Contains(at) || (word & 0xFC000000) == 0x14000000 || (word & 0xFE000000) == 0xD6000000)
            {
                exitWords++; // out-of-line exit paths, link sites, branches, calls and returns
            }
            else
            {
                body++;
            }
        }

        return new Arm64CodeParts(4 * body, 4 * state, 4 * marks, 4 * exitWords, Math.Max(0, 4 * (code.Length - codeWords)));
    }

    private static Arm64BlockCost Count(ReadOnlySpan<uint> code, HashSet<int> exits, int guestInstructions, long guestCycles)
    {
        var path = new Arm64BlockCost(guestInstructions, guestCycles, 0, 0, 0, 0, 0, 0, 0);
        // the last branch that skips ahead: where the path goes on when what it skips turns out to be a wait loop
        (int Target, Arm64BlockCost Path) skip = (0, path);
        int at = 0;
        while (at < code.Length)
        {
            uint word = code[at];
            if (exits.Contains(at))
            {
                return path with { Branches = path.Branches + 1 }; // linked: a direct branch to the next block
            }

            if ((word & 0xFC000000) == 0x14000000)
            {
                int target = at + ((int)(word << 6) >> 6);
                if (target > at)
                {
                    path = path with { Branches = path.Branches + 1 };
                    at = target;
                    continue;
                }

                if (skip.Target <= at)
                {
                    return path;
                }

                (at, path) = skip; // a spin (LDREX against a store in flight): not waited for
                continue;
            }

            path = Add(path, word);
            if ((word & 0xFE000000) == 0xD6000000 && !IsCall(word))
            {
                return path; // BR, RET
            }

            int ahead = SkipOffset(word);
            if (ahead > 0)
            {
                skip = (at + ahead, path);
            }

            at++;
        }

        return path;
    }

    private static bool IsCall(uint word) => (word & 0xFFFFFC1F) == 0xD63F0000;

    /// <summary>How many instructions a conditional branch jumps (B.cond, CBZ, CBNZ, TBZ, TBNZ), 0 for any other.</summary>
    private static int SkipOffset(uint word)
    {
        if ((word & 0x7E000000) == 0x36000000)
        {
            return (int)(word << 13) >> 18;
        }

        return (word & 0x7E000000) == 0x34000000 || (word & 0xFF000010) == 0x54000000 ? (int)(word << 8) >> 13 : 0;
    }

    /// <summary><paramref name="path"/> with one more instruction, by kind.</summary>
    private static Arm64BlockCost Add(Arm64BlockCost path, uint word)
    {
        int baseRegister = (int)(word >> 5) & 31;
        if ((word & 0xFE000000) == 0xD6000000)
        {
            return path with { Branches = path.Branches + 1, Callouts = path.Callouts + (IsCall(word) ? 1 : 0) };
        }

        if (SkipOffset(word) != 0)
        {
            return path with { Branches = path.Branches + 1 };
        }

        if ((word & 0x3B000000) == 0x18000000)
        {
            return path with { Other = path.Other + 1 }; // a constant from the literal pool
        }

        if ((word & 0x0A000000) == 0x08000000)
        {
            return baseRegister switch
            {
                StateRegister or StackRegister => path with { State = path.State + 1 },
                DirtyTableRegister => path with { Bookkeeping = path.Bookkeeping + 1 },
                _ => path with { GuestMemory = path.GuestMemory + 1 },
            };
        }

        if ((word & 0x0E000000) == 0x0E000000)
        {
            return path with { Simd = path.Simd + 1 };
        }

        return (word & 31) == BudgetRegister && baseRegister == BudgetRegister
            ? path with { Bookkeeping = path.Bookkeeping + 1 }
            : path with { Other = path.Other + 1 };
    }
}

/// <summary>The bytes of a block's whole ARM64 code by part (the F8 JIT block profile, <see cref="JitBlockProfile"/>), by
/// the kind of each instruction word: they add up to the bytes the backend emits.</summary>
/// <param name="Body">The block's own work: guest memory accesses, integer, VFP/NEON, conditional branches, constants.</param>
/// <param name="State">Loads and stores of the guest registers and flags kept in the state (x19), and of spills (sp).</param>
/// <param name="Marks">The dirty-page marks of the stores (x26) and the cycle budget (x28).</param>
/// <param name="Exits">Exits and callouts: the out-of-line exit paths and tails, link sites, unconditional branches, calls
/// and returns.</param>
/// <param name="Literals">The literal pool after the code (constants, exit and callout addresses).</param>
public readonly record struct Arm64CodeParts(int Body, int State, int Marks, int Exits, int Literals)
{
    /// <summary>All the bytes of the block.</summary>
    public int Total => Body + State + Marks + Exits + Literals;
}
