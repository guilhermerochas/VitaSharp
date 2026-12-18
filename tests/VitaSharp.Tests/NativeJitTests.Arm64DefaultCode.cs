using System.Runtime.InteropServices;
using System.Security.Cryptography;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>The ARM64 code of the default configuration, word by word: an option that is off by default may not change it.</summary>
public sealed unsafe partial class NativeJitTests
{
    /// <summary>SHA-256 of the code <see cref="DefaultCodeHash"/> compiles, recorded at 69f0b92d6, before the guest flags
    /// in NZCV existed. A change meant for the default code records the new value here.</summary>
    private const string ExpectedDefaultCode = "08EDCE1D8A774AE31CDFB7DB16F9AB5E41F060D16439A1E03DB098C7AE126713";

    /// <summary>The same blocks where the host has no fault handler for data aborts (macOS,
    /// <see cref="HostFaultAborts.Supported"/>): the blocks whose accesses take a fault exit elsewhere carry the page checks
    /// instead. Every host can compile this code, so all of them check it.</summary>
    private const string ExpectedDefaultCodeWithGuards = "E98A7A4ADEDE3F9A9BC9CF9AAF6043F1F87FE70E0574A8F0162731891411DF86";

    /// <summary>
    /// The blocks of the code-quality table and 1500 random ARM and Thumb blocks (with guards, host fault exits, known
    /// successors and the device's and the counting runtime) compile to exactly the words they compiled to before the
    /// native-flags option existed. The code depends on the host in one thing only: whether data aborts come from host
    /// faults or from checks in the code.
    /// </summary>
    [Fact]
    public void Arm64DefaultCodeIsUnchanged()
    {
        CheckDefaultCode(HostFaultAborts.Supported, HostFaultAborts.Supported ? ExpectedDefaultCode : ExpectedDefaultCodeWithGuards);
    }

    /// <summary>The code of a host without a fault handler (macOS), compiled on every host.</summary>
    [Fact]
    public void Arm64DefaultCodeWithGuardsIsUnchanged()
    {
        CheckDefaultCode(hostFaults: false, ExpectedDefaultCodeWithGuards);
    }

    private void CheckDefaultCode(bool hostFaults, string expected)
    {
        EnsureGuestPages();
        if (!GuestMemory.TopWraps || !DirtyPages.Enabled || Arm64Emitter.Opts != Arm64Emitter.A64Opt.All)
        {
            output.WriteLine("another host configuration (base + offset accesses or dirty pages off): the recorded code is the default one's");
            return;
        }

        string hash = DefaultCodeHash(hostFaults, out int blocks, out int words);
        output.WriteLine($"{blocks} blocks, {words} words: {hash}");
        Assert.True(blocks > 1000, $"only {blocks} blocks compiled");
        Assert.Equal(expected, hash);
    }

    /// <summary>SHA-256 of the code <see cref="DefaultRuntimeCodeHash"/> emits, recorded at 60387c2f8, before the fixed guest
    /// registers and the guest flags in NZCV existed.</summary>
    private const string ExpectedDefaultRuntimeCode = "34DD64D1A900E4712FD1A983C41BC6D4772F1118EB456C6DAE578733C8B5ECD7";

    /// <summary>The code around the blocks (the trampoline with its epilogue, the dispatcher's entry) is word by word the one
    /// from before the two options too.</summary>
    [Fact]
    public void Arm64DefaultRuntimeCodeIsUnchanged()
    {
        string hash = DefaultRuntimeCodeHash();
        output.WriteLine(hash);
        Assert.Equal(ExpectedDefaultRuntimeCode, hash);
    }

    private static string DefaultRuntimeCodeHash()
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach ((bool pinned, bool counts) in new[] { (false, true), (true, true), (true, false) })
        {
            sha.AppendData(Arm64Emitter.EmitTrampoline(out int epilogue, pinned, blockCounts: counts));
            sha.AppendData(BitConverter.GetBytes(epilogue));
        }

        sha.AppendData(Arm64Emitter.EmitDispatchEntry(0x1000));
        sha.AppendData(Arm64Emitter.EmitDispatchEntry(0x1000, 0x100000));
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    /// <param name="hostFaults">The blocks with data aborts and fault exits take them (the host has the handler), else page checks.</param>
    private static string DefaultCodeHash(bool hostFaults, out int blocks, out int words, int randomBlocks = 1500)
    {
        bool wasStatic = Arm64Emitter.StaticRegs, wasFaults = HostFaultAborts.Arm64FaultExits, wasWide = NativeArm64Compiler.WideVfp, wasGrouped = Arm64Emitter.GroupFaultMarks;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var rng = new Random(20261213);
        blocks = words = 0;
        try
        {
            Arm64Emitter.StaticRegs = false;
            NativeArm64Compiler.WideVfp = false;
            Arm64Emitter.GroupFaultMarks = false;
            foreach ((string _, bool thumb, string text) in s_perfBlocks)
            {
                HashBlock(sha, GuestBytes(thumb, text), thumb, 0, hostFaults, ref blocks, ref words);
                HashBlock(sha, GuestBytes(thumb, text), thumb, 1, hostFaults, ref blocks, ref words);
            }

            for (int i = 0; i < randomBlocks; i++)
            {
                bool thumb = (i & 1) != 0;
                byte[] code = new byte[64];
                rng.NextBytes(code);
                for (int k = 3; k < code.Length && !thumb; k += 4)
                {
                    if (rng.Next(3) != 0)
                    {
                        code[k] = (byte)(code[k] & 0x0F | 0xE0); // mostly unconditional
                    }
                }

                HashBlock(sha, code, thumb, i >> 1 & 7, hostFaults, ref blocks, ref words);
            }
        }
        finally
        {
            Arm64Emitter.StaticRegs = wasStatic;
            NativeArm64Compiler.WideVfp = wasWide;
            Arm64Emitter.GroupFaultMarks = wasGrouped;
            HostFaultAborts.Arm64FaultExits = wasFaults;
        }

        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static void HashBlock(IncrementalHash sha, byte[] guest, bool thumb, int mode, bool hostFaults, ref int blocks, ref int words)
    {
        Span<byte> memory = GuestMemory.Span(CodeBase, 0x1000);
        memory.Clear();
        guest.CopyTo(memory);
        var stubs = new Arm64Emitter.Runtime
        {
            Epilogue = 0x1000,
            Callout = 0x2000,
            DispatchTable = 0x10000,
            CodeBase = 0x100000,
            PinnedCounters = true,
            NoBlockCounts = (mode & 1) == 0,
            TwoWayDispatch = true,
            PatchLinks = true,
        };
        HostFaultAborts.Arm64FaultExits = (mode & 4) != 0;
        var cache = new BlockCache();
        if ((mode & 2) != 0)
        {
            cache.ArmDataAborts();
            if (!hostFaults)
            {
                cache.UseGuardsForTests();
            }
        }

        Block block;
        IrBlock ir;
        var emitter = new Arm64Emitter();
        try
        {
            block = cache.Get(CodeBase, thumb);
            ir = NativeArm64Compiler.Lower(block, stubs, hleCallouts: true, (pc, t) => pc == block.Start && t == thumb ? block : null, out _);
            foreach (IrInst x in ir.Insts)
            {
                if (x.Op is IrOp.LdrEx or IrOp.StrEx)
                {
                    return; // the address of the exclusive generations differs per process
                }
            }

            if (!emitter.Prepare(ir, stubs, static exit => 0x20000 + exit * 16))
            {
                return;
            }
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return; // an encoding the backend leaves to the interpreter
        }

        ReadOnlySpan<byte> code = emitter.AssembleSpan();
        sha.AppendData(code);
        sha.AppendData(MemoryMarshal.AsBytes<int>(emitter.PatchSites.ToArray()));
        blocks++;
        words += code.Length / 4;
    }
}
