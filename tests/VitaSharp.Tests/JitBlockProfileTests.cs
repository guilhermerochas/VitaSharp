using System.Globalization;
using System.Reflection;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Memory;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>The F8 JIT block profile (VITASHARP_JIT_BLOCK_PROFILE, Cpu/JitBlockProfile.cs): the hottest blocks of each
/// thread with their ARM64 bytes by part and how often they leave for the dispatcher. Reached by reflection, so the
/// test compiles before the profile exists and fails by its assertions there.</summary>
[Collection("guest")]
public sealed unsafe class JitBlockProfileTests(GuestMemoryFixture fixture, ITestOutputHelper output)
{
    private const uint CodeBase = 0x0012_4000;

    private const uint Iterations = 1_000_000;

    /// <summary>Three blocks: add r3, r3, #1; b next | add r4, r4, #1; b next | subs r2, r2, #1; bne first | svc.</summary>
    private static readonly uint[] s_loop = [0xE2833001, 0xEAFFFFFF, 0xE2844001, 0xEAFFFFFF, 0xE2522001, 0x1AFFFFF9, 0xEF000000];

    private void MapCode()
    {
        if (fixture.Memory.FindBlock(CodeBase) == null)
        {
            fixture.Memory.MapFixed(CodeBase, 0x1000, "jit block profile code");
        }

        GuestMemory.Span(CodeBase, 0x1000).Clear();
        s_loop.SelectMany(BitConverter.GetBytes).ToArray().CopyTo(GuestMemory.Span(CodeBase, s_loop.Length * 4));
    }

    private static Type ProfileType()
    {
        Type? type = typeof(HotBlockSamples).Assembly.GetType("VitaSharp.Core.Cpu.JitBlockProfile");
        Assert.NotNull(type); // the profile exists
        return type;
    }

    private static void SetEnabled(bool on)
    {
        PropertyInfo? enabled = ProfileType().GetProperty("Enabled", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(enabled);
        enabled.SetValue(null, on);
    }

    private static bool GetEnabled() => (bool)ProfileType().GetProperty("Enabled", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    private static List<string> Lines(string thread, HotBlockSamples samples)
    {
        MethodInfo? lines = ProfileType().GetMethod("Lines", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(lines);
        (string, HotBlockSamples)[] threads = [(thread, samples)];
        return ((IEnumerable<string>)lines.Invoke(null, [threads, 10])!).ToList();
    }

    private static long ProfileBytes(HotBlockSamples samples)
    {
        PropertyInfo? bytes = typeof(HotBlockSamples).GetProperty("ProfileBytes", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(bytes);
        return (long)bytes.GetValue(samples)!;
    }

    /// <summary>The loop runs twice (interpreted, then compiled where the host has a backend) while a capture records.
    /// Returns the core's guest cycles and the guest registers the loop leaves.</summary>
    private static (long Cycles, uint R2, uint R3, uint R4) RunLoop(CpuCore core)
    {
        bool was = HotBlockSamples.Enabled;
        HotBlockSamples.Begin();
        try
        {
            CpuState* s = core.State;
            for (int run = 0; run < 2; run++)
            {
                s->R[2] = Iterations;
                s->R[15] = CodeBase;
                s->Cpsr = 0x10;
                Assert.Equal(ExitReason.Svc, core.Run());
                Jit.WaitIdle(TimeSpan.FromSeconds(60));
            }

            return (core.BlockCycles, s->R[2], s->R[3], s->R[4]);
        }
        finally
        {
            HotBlockSamples.Enabled = was;
        }
    }

    private static Dictionary<string, long> Fields(string row)
    {
        var fields = new Dictionary<string, long>();
        foreach (string part in row.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && long.TryParse(part.AsSpan(eq + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
            {
                fields[part[..eq]] = value;
            }
        }

        return fields;
    }

    [Fact]
    public void TheHotBlocksOfALoopAreListedWithTheirPartsAndExits()
    {
        MapCode();
        bool was = GetEnabled();
        SetEnabled(true);
        List<string> lines;
        (long Cycles, uint R2, uint R3, uint R4) on;
        bool native;
        try
        {
            using var core = new CpuCore(new BlockCache());
            on = RunLoop(core);
            native = core.NativeEntries > 0;
            lines = Lines("loop", core.HotBlocks);
        }
        finally
        {
            SetEnabled(was);
        }

        string text = string.Join('\n', lines);
        output.WriteLine(text);
        Assert.Contains("thread loop:", text, StringComparison.Ordinal);
        Assert.Contains("executed ARM64 bytes: state ", text, StringComparison.Ordinal);
        foreach (uint pc in new[] { CodeBase, CodeBase + 8, CodeBase + 16 })
        {
            string? row = lines.FirstOrDefault(l => l.TrimStart().StartsWith($"0x{pc:X8} A ", StringComparison.Ordinal));
            Assert.True(row != null, $"block 0x{pc:X8} is not listed:\n{text}");
            Dictionary<string, long> f = Fields(row);
            Assert.Equal(2, f["guest"]);
            Assert.True(f["executions"] >= HotBlockSamples.BurstBlocks / 4, row);
            // the parts add up to the bytes the ARM64 backend emits for the block
            Assert.True(f["bytes"] > 0 && f["bytes"] % 4 == 0, row);
            Assert.Equal(f["bytes"], f["body"] + f["state"] + f["marks"] + f["exits"] + f["literals"]);
            Assert.True(f["exits"] > 0, row); // every block ends in an exit
            Assert.Equal(f["run-bytes"], f["run-body"] + f["run-state"] + f["run-marks"] + f["run-exits"]);
            // a native run of the block either goes on in native code or returns to the dispatcher
            Assert.Equal(f["native"], f["dispatcher"] + f["chained"]);
            Assert.True(f["native"] <= f["executions"], row);
            if (native && pc != CodeBase + 16)
            {
                Assert.True(f["chained"] > f["dispatcher"], $"a linked block chains: {row}");
            }
        }

        // the profile does not change what the guest sees: the same registers and guest time without it
        (long Cycles, uint R2, uint R3, uint R4) off;
        using (var plain = new CpuCore(new BlockCache()))
        {
            off = RunLoop(plain);
        }

        Assert.Equal((0u, 2 * Iterations, 2 * Iterations), (on.R2, on.R3, on.R4));
        Assert.Equal(off, on);
    }

    [Fact]
    public void WithoutTheKeyNothingIsWrittenNorAllocated()
    {
        MapCode();
        bool was = GetEnabled();
        SetEnabled(false);
        try
        {
            using var core = new CpuCore(new BlockCache());
            RunLoop(core);
            Assert.NotEmpty(core.HotBlocks.Counts()); // the capture's sampling itself runs
            Assert.Equal(0, ProfileBytes(core.HotBlocks));
            Assert.Empty(Lines("loop", core.HotBlocks));
        }
        finally
        {
            SetEnabled(was);
        }
    }

    /// <summary>report.txt repeats the capture's jit_blocks.txt, and says nothing when the capture has none.</summary>
    [Fact]
    public void TheReportRepeatsTheCapturesProfile()
    {
        string folder = Directory.CreateTempSubdirectory("vitasharp-jitblocks-").FullName;
        try
        {
            Assert.Empty(JitBlockProfile.ReportSection(folder));
            string[] profile = ["JIT block profile (VITASHARP_JIT_BLOCK_PROFILE): ...", "thread render: 3 blocks sampled", "  0x81000000 T guest=6 bytes=464"];
            File.WriteAllLines(Path.Combine(folder, JitBlockProfile.FileName), profile);
            Assert.Equal(profile, JitBlockProfile.ReportSection(folder));
            Assert.Equal(0, JitBlockProfile.ParseTop(null));
            Assert.Equal(0, JitBlockProfile.ParseTop("0"));
            Assert.Equal(1, JitBlockProfile.ParseTop("1"));
            Assert.Equal(40, JitBlockProfile.ParseTop(" 40 "));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
