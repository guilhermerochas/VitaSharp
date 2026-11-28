using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Decoder = VitaSharp.Core.Cpu.Decoder;

namespace VitaSharp.Tests;

/// <summary>
/// <see cref="Arm64Emitter.A64Opt.BaseOffset"/>: guest accesses through one base register at constant offsets share one
/// host pointer. The address semantics must stay the interpreter's: values, memory, dirty marks and write-back of the
/// base, for every access size, LDRD/STRD, LDM/STM, VLDR/VSTR S and D, negative and unaligned offsets, conditional
/// accesses and bases redefined between accesses.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    /// <summary>
    /// Random ARM blocks of loads and stores through r0, r8 and sp at offsets up to 4095 (both signs, some unaligned, some
    /// with write-back, some conditional), with the base sometimes moved by an ADD between accesses, against the
    /// interpreter with <see cref="Arm64Emitter.A64Opt.BaseOffset"/> and <see cref="Arm64Emitter.A64Opt.GroupMarks"/> on
    /// and off. Some blocks put r0 in the top pages of the address space and r8 in the bottom ones (offsets that wrap
    /// below 0 stay 32-bit: only an address that crosses 4 GiB upwards, which the Vita's top page makes a data abort for
    /// user code, is left out). Every page a store wrote must be marked dirty (or follow a marked one), and the shared
    /// pointer must shorten many blocks and lengthen few (a longer live range can cost a spill).
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData(600, 7101)]
    public void Arm64BaseOffsetMatchesInterpreter(int iterations, int seed)
    {
        EnsureGuestPages();
        using var arena = new ArenaScope();
        using IArm64Runner sb = Arm64Runner.Create();
        if (int.TryParse(Environment.GetEnvironmentVariable(EnvVars.FuzzIter), out int itOverride))
        {
            iterations = itOverride;
        }

        var rng = new Random(seed);
        Arm64Emitter.A64Opt old = Arm64Emitter.Opts;
        CpuState* s = CpuState.Allocate();
        var failures = new List<string>();
        int shorter = 0, longer = 0, compared = 0;
        try
        {
            for (int it = 0; it < iterations && failures.Count < 4; it++)
            {
                bool edges = rng.Next(5) == 0; // r0 near the top of the address space, r8 near 0
                uint[] words = RandomAccessBlock(rng, edges);
                words.SelectMany(BitConverter.GetBytes).ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
                Block b = BlockBuilder.Build(CodeBase, false);
                var st = new RandomState(rng);
                NeonState(rng, st);
                st.Regs[0] = edges ? 0xFFFFE800 + (uint)rng.Next(0x100) * 4 : DataBase + 0x2000 - (uint)rng.Next(0x200) * 4;
                st.Regs[8] = edges ? (uint)rng.Next(0x200) * 4 : DataBase + 0x5000 - (uint)rng.Next(0x200) * 4;
                st.Regs[13] = DataBase + 0xA000 + (uint)rng.Next(0x100) * 4;
                st.Fpscr = 0x0300_0000;
                st.Apply(s, false);
                byte[] before = GuestMemory.Span(DataBase, (int)DataSize).ToArray();
                Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
                byte[] edgesInterp = EdgePages();
                int[] size = new int[4];
                for (int mode = 0; mode < 4; mode++)
                {
                    bool fold = (mode & 1) != 0, group = (mode & 2) != 0;
                    Arm64Emitter.A64Opt o = old & ~(Arm64Emitter.A64Opt.BaseOffset | Arm64Emitter.A64Opt.GroupMarks);
                    Arm64Emitter.Opts = o | (fold ? Arm64Emitter.A64Opt.BaseOffset : 0) | (group ? Arm64Emitter.A64Opt.GroupMarks : 0);
                    CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                    size[mode] = ((NativeCodeInfo)cb.Tag!).Size;
                    st.Apply(s, false);
                    uint p0 = DataBase >> DirtyPages.PageShift, pages = DataSize >> DirtyPages.PageShift;
                    for (uint p = 0; p <= pages; p++)
                    {
                        DirtyPages.Table[p0 + p] = 0;
                    }

                    Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb.NativeEntry)));
                    compared++;
                    string diff = Diff(interp, native);
                    if (!EdgePages().AsSpan().SequenceEqual(edgesInterp))
                    {
                        diff += " memory of the top or bottom pages differs";
                    }

                    if (diff.Length == 0 && interp.Error == null)
                    {
                        for (int i = 0; i < before.Length; i++)
                        {
                            uint page = (DataBase + (uint)i) >> DirtyPages.PageShift;
                            if (interp.Mem[i] != before[i] && DirtyPages.Table[page] == 0 && DirtyPages.Table[page - 1] == 0)
                            {
                                diff = $" page {page:X} written, not marked";
                                break;
                            }
                        }
                    }

                    if (diff.Length > 0)
                    {
                        failures.Add($"fold {fold} group {group}:{diff}\n{DescribeArm64(b, cb)}");
                    }
                }

                // fold on against off, each with and without grouped marks
                for (int group = 0; group < 4; group += 2)
                {
                    if (size[group + 1] < size[group])
                    {
                        shorter++;
                    }

                    if (size[group + 1] > size[group])
                    {
                        longer++;
                    }
                }
            }
        }
        finally
        {
            Arm64Emitter.Opts = old;
            CpuState.Free(s);
        }
        output.WriteLine($"compared {compared} runs; the shared pointer shortened {shorter} blocks, lengthened {longer}");
        foreach (string f in failures)
        {
            output.WriteLine(f);
        }

        Assert.True(failures.Count == 0, failures.FirstOrDefault());
        Assert.True(shorter > iterations / 4 && longer * 4 < shorter, $"{shorter} blocks shorter, {longer} longer");
    }

    /// <summary>The bottom and top 8 KB of the guest address space (where the edge blocks' accesses and wrapped
    /// addresses land; <see cref="RandomState.Apply"/> clears them).</summary>
    private static byte[] EdgePages()
    {
        return [.. GuestMemory.Span(0, 0x2000), .. GuestMemory.Span(0xFFFFE000, 0x2000)];
    }

    /// <summary>
    /// 3-12 accesses through r0, r8 or sp (r1-r7 data, r2/r3 for LDRD/STRD), then <c>b .</c>. With
    /// <paramref name="edges"/> the offsets stay within 2 KB and r8 (near 0) only takes single accesses, so that no address
    /// crosses 4 GiB upwards (see <see cref="Arm64BaseOffsetMatchesInterpreter"/>).
    /// </summary>
    private static uint[] RandomAccessBlock(Random rng, bool edges)
    {
        var words = new List<uint>();
        int n = rng.Next(3, 13);
        for (int k = 0; k < n; k++)
        {
            uint rn = rng.Next(3) switch
            {
                0 => 0u,
                1 => 8u,
                _ => 13u,
            };
            bool single = edges && rn == 8;
            uint rt = 1 + (uint)rng.Next(7);
            uint limit = edges ? 0x800u : 0x1000u;
            uint imm12 = rng.Next(3) switch
            {
                0 => (uint)rng.Next(64) & ~3u,
                1 => (uint)rng.Next((int)limit) & ~3u,
                _ => (uint)rng.Next((int)limit), // unaligned: LDUR below 256, an add above
            };
            uint imm8 = (uint)rng.Next(256);
            uint up = rng.Next(4) == 0 ? 0u : 1u << 23;
            uint writeBack = rng.Next(6) == 0 ? 1u << 21 : 0u;
            uint cond = rng.Next(6) == 0 ? (uint)rng.Next(14) << 28 : 0xE0000000u;
            uint hiLo = (imm8 & 0xF0) << 4 | (imm8 & 0xF);
            uint word = rng.Next(single ? 8 : 13) switch
            {
                0 => 0x05100000u | up | writeBack | rn << 16 | rt << 12 | imm12,          // LDR rt, [rn, #+-imm12]{!}
                1 => 0x05000000u | up | writeBack | rn << 16 | rt << 12 | imm12,          // STR
                2 => 0x05500000u | up | writeBack | rn << 16 | rt << 12 | imm12,          // LDRB
                3 => 0x05400000u | up | writeBack | rn << 16 | rt << 12 | imm12,          // STRB
                4 => 0x015000B0u | up | writeBack | rn << 16 | rt << 12 | hiLo,           // LDRH rt, [rn, #+-imm8]{!}
                5 => 0x014000B0u | up | writeBack | rn << 16 | rt << 12 | hiLo,           // STRH
                6 => 0x015000D0u | up | writeBack | rn << 16 | rt << 12 | hiLo,           // LDRSB
                7 => 0x015000F0u | up | writeBack | rn << 16 | rt << 12 | hiLo,           // LDRSH
                8 => 0x014000D0u | up | writeBack | rn << 16 | 2u << 12 | (hiLo & ~7u),   // LDRD r2, r3, [rn, #+-imm8]{!}
                9 => 0x014000F0u | up | writeBack | rn << 16 | 2u << 12 | (hiLo & ~7u),   // STRD r2, r3
                10 => (rng.Next(4) switch
                {
                    0 => 0x08900000u,                                                     // LDMIA rn{!}, {list}
                    1 => 0x08800000u,                                                     // STMIA
                    2 => 0x09100000u,                                                     // LDMDB
                    _ => 0x09000000u,                                                     // STMDB
                }) | writeBack | rn << 16 | (uint)rng.Next(1, 0x100) & 0xFE,
                11 => 0x0D100A00u | up | rn << 16 | (uint)rng.Next(16) << 12 | (uint)rng.Next(2) << 22 | imm8 & (edges ? 0x7Fu : 0xFFu), // VLDR/VSTR S
                _ => 0x0D000B00u | up | (uint)rng.Next(2) << 20 | rn << 16 | (uint)rng.Next(8) << 12 | imm8 & (edges ? 0x7Fu : 0xFFu),   // VLDR/VSTR D
            };
            if ((word & 0x0F000000) == 0x0D000000 && rng.Next(2) == 0)
            {
                word &= ~(1u << 20); // VSTR S
            }

            word |= cond;
            DecodedInst d = Decoder.DecodeArm(word, CodeBase);
            if (d.EndsBlock || CpuFuzzTests.IsUnpredictable(d, false))
            {
                k--;
                continue;
            }

            words.Add(word);
            if (rng.Next(6) == 0)
            {
                words.Add(0xE2800000u | rn << 16 | rn << 12 | (uint)rng.Next(64) * 4); // add rn, rn, #imm: a new base
            }
        }

        words.Add(0xEAFFFFFE);
        return [.. words];
    }
}
