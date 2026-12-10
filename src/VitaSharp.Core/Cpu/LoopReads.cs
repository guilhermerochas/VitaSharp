using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Cpu;

/// <summary>
/// The guest words a thread stuck in a busy loop reads most: for <see cref="SampleBlocks"/> blocks its core runs in the
/// interpreter (through <see cref="CpuCore.BlockHook"/> for that thread only, <see cref="CpuCore.BlockHookTarget"/>:
/// the other threads keep their native code) and every guest load
/// (LDR/LDRH/LDRB/LDRD, LDREX) of that thread is counted by address. The F8 hang cause then lists the most read
/// addresses with their values at report time: the word the loop polls (a completion flag, a handle, a queue head)
/// shows up without knowing anything about the game (Metal Gear Solid 3 at the logo: main polls sceFiosOpIsDone, which
/// reads op+0x6C of an operation nobody completes). Off (one static flag test per interpreted load) unless a sample runs.
/// </summary>
public static unsafe class LoopReads
{
    /// <summary>Blocks of the sampled thread run in the interpreter for one sample.</summary>
    public const int SampleBlocks = 20_000;

    /// <summary>Addresses kept from a sample, most read first.</summary>
    public const int Top = 8;

    /// <summary>Addresses outside the thread's own range kept from a sample (<see cref="Sample.Outside"/>): more than
    /// <see cref="Top"/>, as the code around a timed wait reads each of its words only a few times a frame.</summary>
    public const int OutsideTop = 16;

    /// <summary>One read address of a sample and how many times the loop read it.</summary>
    public readonly record struct Word(uint Address, int Count);

    /// <summary>A sample's result: the most read words, the most read words outside the thread's own range (its
    /// stack; empty when no range was given) and the percent of all reads inside that range (-1 when nothing was
    /// read).</summary>
    public readonly record struct Sample(Word[] Words, Word[] Outside, int OwnPercent);

    /// <summary>A sample runs: the interpreter's loads call <see cref="Hit"/>.</summary>
    internal static volatile bool s_active;

    private static readonly object s_gate = new();
    private static readonly Dictionary<uint, int> s_counts = [];
    private static nint s_target;
    private static int s_blocksLeft;
    private static Action<Sample>? s_done;
    private static uint s_ownStart;
    private static uint s_ownSize;
    private static long s_reads;
    private static long s_ownReads;

    /// <summary>Starts a sample of the thread whose state is <paramref name="target"/>; <paramref name="done"/> gets the
    /// most read words when it ends (on the target's host thread, or in <see cref="Stop"/>). False when a sample or
    /// another block hook (lockstep) already runs.</summary>
    public static bool Start(CpuState* target, Action<Word[]> done, int blocks = SampleBlocks)
    {
        return Start(target, sample => done(sample.Words), blocks, 0, 0);
    }

    /// <summary>As <see cref="Start(CpuState*, Action{Word[]}, int)"/>, and also counts how many of the loop's reads
    /// fall in the thread's own range [<paramref name="ownStart"/>, +<paramref name="ownSize"/>) (its stack):
    /// <paramref name="done"/> gets that share and the most read words outside the range: a loop that spends its
    /// time in a timed wait on its own stack (a frame pacing spin polling the clock and the pad) still shows the
    /// words the code around the wait polls, read a few times a frame.</summary>
    public static bool Start(CpuState* target, Action<Sample> done, int blocks, uint ownStart, uint ownSize)
    {
        lock (s_gate)
        {
            if (s_active || CpuCore.BlockHook != null)
            {
                return false;
            }

            s_counts.Clear();
            s_target = (nint)target;
            s_blocksLeft = blocks;
            s_done = done;
            s_ownStart = ownStart;
            s_ownSize = ownSize;
            s_reads = 0;
            s_ownReads = 0;
            s_active = true;
            Volatile.Write(ref CpuCore.BlockHookTarget, (nint)target); // only this thread leaves its native code
            CpuCore.BlockHook = Hook;
            return true;
        }
    }

    /// <summary>Ends the running sample now (if any) and hands its words to the callback.</summary>
    public static void Stop()
    {
        Finish();
    }

    private static bool Hook(CpuCore core, CpuState* s, Block b)
    {
        if ((nint)s != s_target)
        {
            return false;
        }

        CpuCore.Interpret(s, b);
        if (--s_blocksLeft <= 0)
        {
            Finish();
        }

        return true;
    }

    /// <summary>A load of <paramref name="address"/> by the thread of <paramref name="s"/> (only while
    /// <see cref="s_active"/>).</summary>
    internal static void Hit(CpuState* s, uint address)
    {
        if ((nint)s != s_target)
        {
            return;
        }

        lock (s_gate)
        {
            if (s_active)
            {
                s_counts[address] = s_counts.GetValueOrDefault(address) + 1;
                s_reads++;
                if (address - s_ownStart < s_ownSize)
                {
                    s_ownReads++;
                }
            }
        }
    }

    private static void Finish()
    {
        Action<Sample>? done;
        Word[] words;
        Word[] outside;
        int ownPercent;
        lock (s_gate)
        {
            if (!s_active)
            {
                return;
            }

            s_active = false;
            if (CpuCore.BlockHook == Hook)
            {
                CpuCore.BlockHook = null;
                Volatile.Write(ref CpuCore.BlockHookTarget, 0);
            }

            var all = new List<Word>(s_counts.Count);
            foreach (KeyValuePair<uint, int> pair in s_counts)
            {
                all.Add(new Word(pair.Key, pair.Value));
            }

            all.Sort((x, y) => x.Count != y.Count ? y.Count.CompareTo(x.Count) : x.Address.CompareTo(y.Address));
            words = all.Count > Top ? all.GetRange(0, Top).ToArray() : all.ToArray();
            var others = new List<Word>();
            if (s_ownSize != 0)
            {
                foreach (Word word in all)
                {
                    if (word.Address - s_ownStart >= s_ownSize)
                    {
                        others.Add(word);
                        if (others.Count == OutsideTop)
                        {
                            break;
                        }
                    }
                }
            }

            outside = others.ToArray();
            ownPercent = s_reads == 0 ? -1 : (int)(s_ownReads * 100 / s_reads);
            done = s_done;
            s_done = null;
            s_target = 0;
            s_counts.Clear();
        }

        done?.Invoke(new Sample(words, outside, ownPercent));
    }

    /// <summary>"0x81020010=0x00000000 x312, 0x8102006C=0x00000001 x156": each word with its value now (read with
    /// <paramref name="read"/>, null when unmapped) and its read count.</summary>
    public static string Describe(IReadOnlyList<Word> words, Func<uint, uint?> read)
    {
        var sb = new StringBuilder();
        foreach (Word word in words)
        {
            if (sb.Length > 0)
            {
                sb.Append(", ");
            }

            sb.Append(CultureInfo.InvariantCulture, $"0x{word.Address:X8}=");
            uint? value = read(word.Address & ~3u);
            if (value is { } v)
            {
                sb.Append(CultureInfo.InvariantCulture, $"0x{v:X8}");
            }
            else
            {
                sb.Append("unmapped");
            }

            sb.Append(CultureInfo.InvariantCulture, $" x{word.Count}");
        }

        return sb.ToString();
    }

    /// <summary>Bytes of guest memory shown before a most-read word (<see cref="DescribeAround"/>): a polled flag tends to
    /// sit near the end of the record that holds it (an operation's "done" word at +0x6C, its state at +0x68).</summary>
    public const uint AroundBefore = 0x70;

    /// <summary>Bytes shown from the most-read word on (<see cref="DescribeAround"/>).</summary>
    public const uint AroundAfter = 0x10;

    /// <summary>"; around 0x8102006C: 0x81020000: 00000001 00000000 ...": the words around each of the first
    /// <paramref name="count"/> most-read words that is not inside an earlier window (from <see cref="AroundBefore"/>
    /// bytes before to <see cref="AroundAfter"/> bytes after, values now, "--------" when unmapped): the record the loop
    /// polls (its state, links and owner) without knowing its layout.</summary>
    public static string DescribeAround(IReadOnlyList<Word> words, Func<uint, uint?> read, int count = 2)
    {
        var sb = new StringBuilder();
        Span<uint> starts = stackalloc uint[Math.Max(count, 1)];
        int shown = 0;
        for (int i = 0; i < words.Count && shown < count; i++)
        {
            uint word = words[i].Address & ~3u;
            bool inside = false;
            for (int j = 0; j < shown; j++)
            {
                if (word - starts[j] < AroundBefore + AroundAfter)
                {
                    inside = true;
                }
            }

            if (inside)
            {
                continue;
            }

            uint start = word - AroundBefore;
            starts[shown++] = start;
            sb.Append(CultureInfo.InvariantCulture, $"; around 0x{word:X8}: 0x{start:X8}:");
            for (uint offset = 0; offset < AroundBefore + AroundAfter; offset += 4)
            {
                uint? value = read(start + offset);
                if (value is { } v)
                {
                    sb.Append(CultureInfo.InvariantCulture, $" {v:X8}");
                }
                else
                {
                    sb.Append(" --------");
                }
            }
        }

        return sb.ToString();
    }
}
