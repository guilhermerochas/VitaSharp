using System.Globalization;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Cpu;

/// <summary>
/// The F8 JIT block profile (<see cref="EnvVars.JitBlockProfile"/>, off by default; docs/notes/native-jit.md): for each
/// thread, the blocks a capture's sampling (<see cref="HotBlockSamples"/>) saw run most, with the ARM64 bytes of each by
/// part (<see cref="Arm64CodeParts"/>: body, guest state, marks, exits and callouts, literals; the code as the ARM64
/// backend of this build emits it, on any host), the bytes one run executes by the same parts (<see cref="Arm64BlockCost"/>'s hot
/// path), and how many of its sampled native runs returned to the dispatcher against those whose exit goes on in native
/// code; per thread, the share of the executed bytes that are state and exits. What tier 2 (function compilation with
/// registers across blocks) would remove is the state and exit parts of the hot blocks. Written into the capture
/// (<see cref="FileName"/>, the log and report.txt). Without the key nothing is counted or allocated.
/// References: Dynarmic's block profiling (yuzu: the JIT's per-block entry counts), FEX's JIT stats, Box64's
/// BOX64_DYNAREC_LOG block dumps.
/// </summary>
public static class JitBlockProfile
{
    /// <summary>The capture's file (report.txt repeats it).</summary>
    public const string FileName = "jit_blocks.txt";

    /// <summary>Blocks listed per thread by default.</summary>
    public const int DefaultTop = 20;

    /// <summary>The key is on (1, or the number of blocks per thread): the capture counts the native runs of the sampled
    /// blocks and writes the profile. Read once; tests set it.</summary>
    public static bool Enabled { get; set; } = ParseTop(Environment.GetEnvironmentVariable(EnvVars.JitBlockProfile)) > 0;

    /// <summary>Blocks listed per thread (the key's number when above 1).</summary>
    public static int Top { get; set; } = Math.Max(DefaultTop, ParseTop(Environment.GetEnvironmentVariable(EnvVars.JitBlockProfile)));

    /// <summary>0: off; 1: on, the default count; N: on, N blocks per thread.</summary>
    internal static int ParseTop(string? value) =>
        int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n > 0 ? n : 0;

    /// <summary>A block of the profile.</summary>
    private readonly record struct Row(uint Pc, bool Thumb, int Executions, int NativeRuns, int DispatcherReturns, int GuestInstructions, Arm64CodeParts Bytes, Arm64BlockCost? Run);

    /// <summary>The profile's lines for <paramref name="threads"/>, <paramref name="top"/> blocks each (the most run
    /// first); empty without <see cref="Enabled"/>.</summary>
    public static List<string> Lines(IEnumerable<(string Thread, HotBlockSamples Samples)> threads, int top)
    {
        var lines = new List<string>();
        if (!Enabled)
        {
            return lines;
        }

        CultureInfo inv = CultureInfo.InvariantCulture;
        GuestMemory? memory = GuestMemory.Instance;
        var cache = new BlockCache();
        Block? Successor(uint pc, bool thumb) => memory?.FindBlock(pc) == null ? null : cache.Get(pc, thumb);
        lines.Add($"JIT block profile ({EnvVars.JitBlockProfile}): per thread the most run blocks (executions sampled in bursts while recording), " +
                  "ARM64 bytes by part as this build's ARM64 backend emits them (the phone's code on the phone) (body / state = guest registers and spills / marks = dirty pages and cycle budget / " +
                  "exits = exit paths, link sites, branches, calls / literals), bytes one run executes by part, and native runs that returned to the dispatcher " +
                  "against those whose exit goes on in native code (linked branch or dispatch table)");
        foreach ((string thread, HotBlockSamples samples) in threads)
        {
            var counted = samples.ProfileCounts().OrderByDescending(c => c.Count).ToList();
            if (counted.Count == 0)
            {
                continue;
            }

            var rows = new List<Row>();
            foreach ((uint pc, bool thumb, int count, int nativeRuns, int dispatcherReturns) in counted.Take(top))
            {
                Arm64CodeParts parts = default;
                Arm64BlockCost? run = null;
                int guest = 0;
                if (memory?.FindBlock(pc) != null)
                {
                    Block block = cache.Get(pc, thumb);
                    guest = block.InstLength;
                    run = Arm64BlockCost.Of(block, Successor, out _, out parts);
                }

                rows.Add(new Row(pc, thumb, count, nativeRuns, dispatcherReturns, guest, parts, run));
            }

            long executions = counted.Sum(c => (long)c.Count);
            long runBytes = 0, runState = 0, runMarks = 0, runExits = 0, native = 0, toDispatcher = 0;
            long bytes = 0, state = 0, exits = 0;
            foreach (Row row in rows)
            {
                native += row.NativeRuns;
                toDispatcher += row.DispatcherReturns;
                bytes += row.Bytes.Total;
                state += row.Bytes.State;
                exits += row.Bytes.Exits;
                if (row.Run is Arm64BlockCost c)
                {
                    runBytes += 4L * row.Executions * c.Instructions;
                    runState += 4L * row.Executions * c.State;
                    runMarks += 4L * row.Executions * c.Bookkeeping;
                    runExits += 4L * row.Executions * c.Branches;
                }
            }

            double Share(long part, long all) => 100.0 * part / Math.Max(1, all);
            lines.Add(string.Create(inv, $"thread {thread}: {counted.Count} blocks sampled, {executions} executions; top {rows.Count}: executed ARM64 bytes: state {Share(runState, runBytes):F1}%, marks {Share(runMarks, runBytes):F1}%, exits/branches {Share(runExits, runBytes):F1}%, state+exits {Share(runState + runExits, runBytes):F1}%; emitted bytes: state {Share(state, bytes):F1}%, exits {Share(exits, bytes):F1}%; native runs {native}, returned to the dispatcher {toDispatcher} ({Share(toDispatcher, native):F1}%)"));
            foreach (Row row in rows)
            {
                Arm64BlockCost c = row.Run ?? default;
                int runBody = c.Instructions - c.State - c.Bookkeeping - c.Branches;
                lines.Add(string.Create(inv, $"  0x{row.Pc:X8} {(row.Thumb ? 'T' : 'A')} guest={row.GuestInstructions} executions={row.Executions} native={row.NativeRuns} dispatcher={row.DispatcherReturns} chained={row.NativeRuns - row.DispatcherReturns} bytes={row.Bytes.Total} body={row.Bytes.Body} state={row.Bytes.State} marks={row.Bytes.Marks} exits={row.Bytes.Exits} literals={row.Bytes.Literals} run-bytes={4 * c.Instructions} run-body={4 * runBody} run-state={4 * c.State} run-marks={4 * c.Bookkeeping} run-exits={4 * c.Branches}{(row.Run == null ? " (no code, or rejected by the ARM64 backend)" : "")}"));
            }
        }

        return lines.Count > 1 ? lines : [];
    }

    /// <summary>report.txt's copy of the capture's <see cref="FileName"/>; empty when the capture has none (the key was off).</summary>
    public static List<string> ReportSection(string captureFolder)
    {
        string path = Path.Combine(captureFolder, FileName);
        return File.Exists(path) ? File.ReadAllLines(path).ToList() : [];
    }
}
