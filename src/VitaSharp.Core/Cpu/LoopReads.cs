using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Cpu;

/// <summary>
/// The guest words a thread stuck in a busy loop reads most: for <see cref="SampleBlocks"/> blocks its core runs in the
/// interpreter (through <see cref="CpuCore.BlockHook"/>; the other threads keep their backends) and every guest load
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

    /// <summary>One read address of a sample and how many times the loop read it.</summary>
    public readonly record struct Word(uint Address, int Count);

    /// <summary>A sample runs: the interpreter's loads call <see cref="Hit"/>.</summary>
    internal static volatile bool s_active;

    private static readonly object s_gate = new();
    private static readonly Dictionary<uint, int> s_counts = [];
    private static nint s_target;
    private static int s_blocksLeft;
    private static Action<Word[]>? s_done;

    /// <summary>Starts a sample of the thread whose state is <paramref name="target"/>; <paramref name="done"/> gets the
    /// most read words when it ends (on the target's host thread, or in <see cref="Stop"/>). False when a sample or
    /// another block hook (lockstep) already runs.</summary>
    public static bool Start(CpuState* target, Action<Word[]> done, int blocks = SampleBlocks)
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
            s_active = true;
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
            }
        }
    }

    private static void Finish()
    {
        Action<Word[]>? done;
        Word[] words;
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
            }

            var all = new List<Word>(s_counts.Count);
            foreach (KeyValuePair<uint, int> pair in s_counts)
            {
                all.Add(new Word(pair.Key, pair.Value));
            }

            all.Sort((x, y) => x.Count != y.Count ? y.Count.CompareTo(x.Count) : x.Address.CompareTo(y.Address));
            words = all.Count > Top ? all.GetRange(0, Top).ToArray() : all.ToArray();
            done = s_done;
            s_done = null;
            s_target = 0;
            s_counts.Clear();
        }

        done?.Invoke(words);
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
}
