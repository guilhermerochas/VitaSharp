using System.Diagnostics;
using System.Globalization;
using System.Text;
using VitaSharp.Core.Loader;

namespace VitaSharp.Core.Cpu;

/// <summary>Why <see cref="CodePrecompiler"/> translated a block before it ran.</summary>
internal enum AheadOrigin : byte
{
    /// <summary>The boot work: an earlier session ran it (the code cache's list).</summary>
    StartListed,

    /// <summary>The boot work of a module with no list: reached from its entry points.</summary>
    StartNew,

    /// <summary>Near a block the game reached, and in the list.</summary>
    NextListed,

    /// <summary>Right after a block of the list, and not in the list itself: no session that took that way was recorded.
    /// What <see cref="CodePrecompiler.ListedOnly"/> leaves out.</summary>
    NextPastList,

    /// <summary>Near a block that is not in the list either: code no session was recorded in.</summary>
    NextNew,

    /// <summary>The game reached the block itself before it had code: not a guess.</summary>
    Reached,

    Count,
}

/// <summary>
/// What became of the code translated ahead, by module and by why it was translated (<see cref="AheadOrigin"/>): the
/// "PERF ahead" lines of the log and of the F8 capture. Since the program started, with the blocks given up since, which
/// a count of the cache's blocks misses. The game's threads only add to fixed counters (<see cref="Ran"/>): no lock and
/// nothing allocated.
/// </summary>
internal static class AheadCounts
{
    /// <summary>The modules counted apart; the others, and code outside every module, count together in the first one.</summary>
    internal const int MaxModules = 128;

    /// <summary>The modules with a line of their own; the rest share one.</summary>
    private const int ShownModules = 8;

    private const int Origins = (int)AheadOrigin.Count;

    private enum Field
    {
        Translated,
        Ran,
        GivenUp,
        Ticks,
        Bytes,
        RanBytes,
        Count,
    }

    private const int Fields = (int)Field.Count;

    private static readonly Lock s_lock = new();
    private static readonly Dictionary<(string Name, ulong Hash), int> s_modules = [];
    private static readonly string[] s_names = new string[MaxModules];
    private static readonly long[] s_counts = new long[MaxModules * Origins * Fields];
    private static readonly long[] s_cut = new long[MaxModules];
    private static readonly long[] s_cutRan = new long[MaxModules];

    /// <summary>The counters of a module: the same ones when it is loaded again.</summary>
    internal static int ModuleOf(string name, ulong imageHash)
    {
        lock (s_lock)
        {
            if (s_modules.TryGetValue((name, imageHash), out int known))
            {
                return known;
            }

            int module = s_modules.Count + 1;
            if (module >= MaxModules)
            {
                return 0;
            }

            s_modules.Add((name, imageHash), module);
            s_names[module] = name;
            return module;
        }
    }

    /// <summary>What <see cref="Block.AheadGroup"/> holds for a block of <paramref name="module"/>; never 0, which is a
    /// block that is not counted.</summary>
    internal static ushort GroupOf(int module, AheadOrigin origin) => (ushort)((module * Origins) + (int)origin + 1);

    internal static void Translated(Block block, long ticks, int bytes)
    {
        if (block.AheadGroup != 0)
        {
            Add(block, Field.Ticks, ticks);
            Add(block, Field.Bytes, bytes);
            Add(block, Field.Translated, 1);
        }
    }

    /// <summary>The game reached the block for the first time (its own thread).</summary>
    internal static void Ran(Block block, int bytes)
    {
        if (block.AheadGroup != 0)
        {
            Add(block, Field.RanBytes, bytes);
            Add(block, Field.Ran, 1);
        }
    }

    /// <summary>The block's code was given back before it ran.</summary>
    internal static void GivenUp(Block block)
    {
        if (block.AheadGroup != 0)
        {
            Add(block, Field.GivenUp, 1);
        }
    }

    /// <summary><see cref="CodePrecompiler.ListedOnly"/> left a block out.</summary>
    internal static void Cut(int module) => Interlocked.Increment(ref s_cut[module]);

    /// <summary>The game reached a block that was left out.</summary>
    internal static void CutRan(int module) => Interlocked.Increment(ref s_cutRan[module]);

    private static void Add(Block block, Field field, long value) =>
        Interlocked.Add(ref s_counts[((block.AheadGroup - 1) * Fields) + (int)field], value);

    /// <summary>The counters of a module now (tests).</summary>
    internal static (long Translated, long Ran, long GivenUp) Read(int module, AheadOrigin origin) =>
        (Sum([module], origin, Field.Translated), Sum([module], origin, Field.Ran), Sum([module], origin, Field.GivenUp));

    /// <summary>The blocks left out of a module, and how many of them ran afterwards (tests).</summary>
    internal static (long Cut, long Ran) ReadCut(int module) => (Volatile.Read(ref s_cut[module]), Volatile.Read(ref s_cutRan[module]));

    private static long Sum(ReadOnlySpan<int> modules, AheadOrigin origin, Field field)
    {
        long sum = 0;
        foreach (int module in modules)
        {
            sum += Volatile.Read(ref s_counts[(((module * Origins) + (int)origin) * Fields) + (int)field]);
        }

        return sum;
    }

    private static long Weight(int module)
    {
        long weight = Volatile.Read(ref s_cut[module]);
        for (AheadOrigin origin = 0; origin < AheadOrigin.Count; origin++)
        {
            weight += Sum([module], origin, Field.Translated);
        }

        return weight;
    }

    /// <summary>The "PERF ahead" lines: all modules together, then the ones with the most blocks, then the others.</summary>
    public static IEnumerable<string> Lines()
    {
        int count;
        lock (s_lock)
        {
            count = s_modules.Count + 1;
        }

        int[] all = [.. Enumerable.Range(0, count).Where(module => Weight(module) > 0).OrderByDescending(Weight)];
        yield return $"PERF ahead, all {all.Length} modules since the program started, only what the list has after code of the list "
            + $"{(CodePrecompiler.ListedOnly ? "on" : "off")} (blocks translated/ran/given up, ms, MB, MB that ran): {Describe(all)}";
        foreach (int module in all.Take(ShownModules))
        {
            yield return $"PERF ahead, {(module == 0 ? "outside the modules" : s_names[module])}: {Describe([module])}";
        }

        if (all.Length > ShownModules)
        {
            yield return $"PERF ahead, the other {all.Length - ShownModules}: {Describe(all[ShownModules..])}";
        }
    }

    private static string Describe(int[] modules)
    {
        const double Mb = 1024 * 1024;
        var text = new StringBuilder();
        for (AheadOrigin origin = 0; origin < AheadOrigin.Count; origin++)
        {
            long translated = Sum(modules, origin, Field.Translated);
            if (translated == 0)
            {
                continue;
            }

            double ms = Sum(modules, origin, Field.Ticks) * 1000.0 / Stopwatch.Frequency;
            text.Append(CultureInfo.InvariantCulture,
                $"{NameOf(origin)} {translated}/{Sum(modules, origin, Field.Ran)}/{Sum(modules, origin, Field.GivenUp)}, {ms:F0} ms, "
                + $"{Sum(modules, origin, Field.Bytes) / Mb:F1} MB, {Sum(modules, origin, Field.RanBytes) / Mb:F1} MB; ");
        }

        long cut = 0;
        long cutRan = 0;
        foreach (int module in modules)
        {
            cut += Volatile.Read(ref s_cut[module]);
            cutRan += Volatile.Read(ref s_cutRan[module]);
        }

        return text.Append(CultureInfo.InvariantCulture, $"left out {cut}, {cutRan} of them ran later").ToString();
    }

    private static string NameOf(AheadOrigin origin) => origin switch
    {
        AheadOrigin.StartListed => "start, in the list",
        AheadOrigin.StartNew => "start, no list",
        AheadOrigin.NextListed => "next, in the list",
        AheadOrigin.NextPastList => "next, past the list",
        AheadOrigin.NextNew => "next, new code",
        _ => "reached first",
    };
}

/// <summary>Which module's counters (<see cref="AheadCounts"/>) the code of one process belongs to, by address.</summary>
internal sealed class AheadModules
{
    private readonly Lock _lock = new();
    private (uint Start, uint End, int Module)[] _ranges = []; // copied on write

    /// <summary>A module was loaded: it takes its addresses from one that was there before.</summary>
    internal void Add(LoadedModule module)
    {
        int counters = AheadCounts.ModuleOf(module.DisplayName, module.ImageHash);
        lock (_lock)
        {
            List<(uint Start, uint End, int Module)> ranges = [.. _ranges];
            foreach (SegmentInfo segment in module.Segments.Values)
            {
                uint start = segment.Address;
                uint end = segment.Address + segment.Size;
                ranges.RemoveAll(range => range.Start < end && start < range.End);
                ranges.Add((start, end, counters));
            }

            Volatile.Write(ref _ranges, [.. ranges]);
        }
    }

    /// <summary>The counters of the code at <paramref name="pc"/>; 0: outside the modules.</summary>
    internal int Of(uint pc)
    {
        foreach ((uint start, uint end, int module) in Volatile.Read(ref _ranges))
        {
            if (pc >= start && pc < end)
            {
                return module;
            }
        }

        return 0;
    }
}
