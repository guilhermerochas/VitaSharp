using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Capture;

/// <summary>
/// The ARM64 cost of the blocks an F8 capture says are hot (<c>vitasharp-perf arm64-blocks</c>, docs/notes/cpu-phases.md):
/// the blocks and their executions come from hot_blocks.tsv, the code from state_start.vss. Nothing is written into the
/// capture. A capture from before hot_blocks.tsv only says how often the code after each HLE call ran (hle_calls.tsv's
/// return addresses), so its table holds those blocks and says so.
/// </summary>
public static class CaptureBlockCosts
{
    /// <summary>A block of the capture: how often it ran and what it costs (null: no code, or rejected by the backend).</summary>
    public sealed record Row(string Thread, uint Address, bool Thumb, long Executions, Arm64BlockCost? Cost, string Code = "")
    {
        /// <summary>ARM64 instructions all its executions take.</summary>
        public long Total => Executions * (Cost?.Instructions ?? 0);
    }

    /// <summary>The table of a capture folder or zip. <paramref name="top"/>: the rows shown.</summary>
    public static string Report(string capture, GuestMemory memory, int top)
    {
        using ZipArchive? zip = File.Exists(capture) ? ZipFile.OpenRead(capture) : null;
        Stream? Open(string name)
        {
            if (zip != null)
            {
                return zip.Entries.FirstOrDefault(e => e.Name == name)?.Open();
            }

            string path = Path.Combine(capture, name);
            return File.Exists(path) ? File.OpenRead(path) : null;
        }

        List<(string Thread, uint Address, bool Thumb, long Executions)> blocks;
        bool sampled;
        using (Stream? samples = Open(HotBlockSamples.FileName))
        {
            sampled = samples != null;
            if (samples != null)
            {
                blocks = ReadSamples(samples);
            }
            else
            {
                using Stream calls = Open(HleCallTrace.FileName) ?? throw new InvalidDataException($"the capture has neither {HotBlockSamples.FileName} nor {HleCallTrace.FileName}");
                blocks = ReadCallReturns(calls);
            }
        }

        // the most run ones: the rest cannot reach the top of the table
        blocks = blocks.OrderByDescending(b => b.Executions).Take(Math.Max(500, top)).ToList();
        using (Stream state = Open("state_start.vss") ?? throw new InvalidDataException("the capture has no state_start.vss (the game's code)"))
        {
            SaveStates.LoadMemoryAt(state, memory, blocks.Select(b => b.Address).ToHashSet());
        }

        var text = new StringBuilder();
        text.AppendLine(sampled
            ? "Hot blocks of the capture (sampled executions), by the ARM64 instructions they take:"
            : $"The capture has no {HotBlockSamples.FileName} (an older build): only the blocks HLE calls return to, by the ARM64 instructions they take. The hot loops are NOT here.");
        text.Append(Format(Measure(blocks, memory), top));
        return text.ToString();
    }

    /// <summary>hot_blocks.tsv's rows.</summary>
    public static List<(string Thread, uint Address, bool Thumb, long Executions)> ReadSamples(Stream samples)
    {
        var blocks = new List<(string, uint, bool, long)>();
        using var reader = new StreamReader(samples);
        while (reader.ReadLine() is { } line)
        {
            string[] f = line.Split('\t');
            if (!line.StartsWith('#') && f.Length >= 4)
            {
                blocks.Add((f[0], Hex(f[1]), f[2] == "T", long.Parse(f[3], CultureInfo.InvariantCulture)));
            }
        }

        return blocks;
    }

    /// <summary>The blocks HLE calls returned to, from hle_calls.tsv (its last column), with the calls that returned.</summary>
    public static List<(string Thread, uint Address, bool Thumb, long Executions)> ReadCallReturns(Stream calls)
    {
        var counts = new Dictionary<(string Thread, uint Return), long>();
        using var reader = new StreamReader(calls);
        while (reader.ReadLine() is { } line)
        {
            string[] f = line.Split('\t');
            if (!line.StartsWith('#') && f.Length >= 10 && f[8] != "-" && f[9].StartsWith("0x", StringComparison.Ordinal))
            {
                ref long n = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, (f[1], Hex(f[9])), out _);
                n++;
            }
        }

        return counts.Select(c => (c.Key.Thread, c.Key.Return & ~1u, (c.Key.Return & 1) != 0, c.Value)).ToList();
    }

    /// <summary>Guest instructions of a block named in its row.</summary>
    private const int ShownInstructions = 6;

    private static uint Hex(string value) => uint.Parse(value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    /// <summary>The cost of every block whose code <paramref name="memory"/> holds, the most expensive first.</summary>
    public static List<Row> Measure(IEnumerable<(string Thread, uint Address, bool Thumb, long Executions)> blocks, GuestMemory memory)
    {
        var cache = new BlockCache();
        Block? Successor(uint pc, bool thumb) => memory.FindBlock(pc) == null ? null : cache.Get(pc, thumb);
        Row Cost((string Thread, uint Address, bool Thumb, long Executions) hot)
        {
            if (memory.FindBlock(hot.Address) == null)
            {
                return new Row(hot.Thread, hot.Address, hot.Thumb, hot.Executions, null);
            }

            Block block = cache.Get(hot.Address, hot.Thumb);
            return new Row(hot.Thread, hot.Address, hot.Thumb, hot.Executions, Arm64BlockCost.Of(block, Successor), string.Join(' ', block.Insts.Take(ShownInstructions).Select(i => i.Op)));
        }

        return blocks.Select(Cost)
            .OrderByDescending(r => r.Total).ThenByDescending(r => r.Executions).ToList();
    }

    /// <summary>The table of <paramref name="rows"/>.</summary>
    public static string Format(List<Row> rows, int top)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        double all = Math.Max(1, rows.Sum(r => r.Total));
        var text = new StringBuilder();
        text.AppendLine("share  block       thread                executions  guest: instr cycles  ARM64: instr  /cycle  guestmem  state  bookkeeping  branch  vfp/neon  other  callouts  guest code");
        foreach (Row row in rows.Where(r => r.Cost != null).Take(top))
        {
            Arm64BlockCost c = row.Cost!.Value;
            text.AppendLine(string.Create(inv, $"{100 * row.Total / all,4:F1}%  {row.Address:X8} {(row.Thumb ? 'T' : 'A')}  {row.Thread,-20}  {row.Executions,10}  {c.GuestInstructions,12} {c.GuestCycles,6}  {c.Instructions,12}  {(double)c.Instructions / Math.Max(1, c.GuestCycles),6:F2}  {c.GuestMemory,8}  {c.State,5}  {c.Bookkeeping,11}  {c.Branches,6}  {c.Simd,8}  {c.Other,5}  {c.Callouts,8}  {row.Code}"));
        }

        int missing = rows.Count(r => r.Cost == null);
        long cycles = rows.Sum(r => r.Executions * (r.Cost?.GuestCycles ?? 0));
        text.AppendLine(string.Create(inv, $"{rows.Count - missing} blocks measured ({all / Math.Max(1, cycles):F2} ARM64 instructions per guest cycle over all of them), {missing} without code in the state or rejected by the backend."));
        return text.ToString();
    }
}
