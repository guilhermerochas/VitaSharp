namespace VitaSharp.Core.Util;

/// <summary>
/// A thread-safe set of 64-bit keys: a fixed number of <see cref="HashSet{T}"/> stripes, each behind its own lock,
/// chosen by the key's hash. Unlike a <c>ConcurrentDictionary&lt;ulong, byte&gt;</c>, which allocates a node object per
/// key, the keys live in the stripes' entry arrays: adding allocates only when a stripe grows, and the arrays hold no
/// references, so the GC neither traces nor copies one object per key. The code precompilation keeps one key per
/// block it saw (Dead Space boot on the PC: 50 MB of nodes and node tables of the 875 MB allocated, objects that
/// survived to the older generations and made each young collection longer).
/// </summary>
public sealed class ConcurrentULongSet
{
    private const int StripeCount = 64; // a power of two

    private readonly HashSet<ulong>[] _stripes = new HashSet<ulong>[StripeCount];

    public ConcurrentULongSet()
    {
        for (int i = 0; i < StripeCount; i++)
        {
            _stripes[i] = new HashSet<ulong>();
        }
    }

    private HashSet<ulong> StripeOf(ulong key)
    {
        // Fibonacci hashing: neighbouring keys (block addresses) spread over the stripes
        ulong mixed = key * 0x9E3779B97F4A7C15UL;
        return _stripes[(int)(mixed >> 58)];
    }

    /// <summary>Adds <paramref name="key"/>; false when it was there already.</summary>
    public bool TryAdd(ulong key)
    {
        HashSet<ulong> stripe = StripeOf(key);
        lock (stripe)
        {
            return stripe.Add(key);
        }
    }

    public bool Contains(ulong key)
    {
        HashSet<ulong> stripe = StripeOf(key);
        lock (stripe)
        {
            return stripe.Contains(key);
        }
    }

    /// <summary>The number of keys (sums the stripes one at a time: exact only while nothing is added).</summary>
    public int Count
    {
        get
        {
            int count = 0;
            foreach (HashSet<ulong> stripe in _stripes)
            {
                lock (stripe)
                {
                    count += stripe.Count;
                }
            }

            return count;
        }
    }
}
