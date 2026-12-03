namespace VitaSharp.Tests;

/// <summary>The bytes the calling thread allocates in a stretch of code, for tests that ask for exactly none (or few).</summary>
internal static class ThreadAllocations
{
    /// <summary>Types and interfaces whose pairs fill the runtime's cast cache (<see cref="FillTheCastCache"/>).</summary>
    private static readonly Type[] s_castSources = [.. typeof(object).Assembly.GetTypes().Where(type => !type.IsGenericTypeDefinition).Take(1024)];
    private static readonly Type[] s_castTargets =
    [
        typeof(IDisposable), typeof(IComparable), typeof(IFormattable), typeof(System.Collections.IList),
        typeof(System.Collections.IEnumerable), typeof(IConvertible), typeof(ICloneable), typeof(Delegate),
    ];

    /// <summary>
    /// The thread's counter before the measured code (after its warm-up); the end is a plain
    /// <see cref="GC.GetAllocatedBytesForCurrentThread"/>. A thread that gets its allocation context during a background
    /// collection has the unused rest of it (up to 8 KB) counted as allocated when that collection ends, with no
    /// allocation in between. A full collection waits for the background one and leaves the thread no context, so code
    /// that allocates nothing reads 0. What the runtime itself allocates on the calling thread the first time (the cast
    /// cache, the thread's first blocking wait) is done before the read.
    /// </summary>
    public static long Start()
    {
        FillTheCastCache();
        BlockOnce();
        GC.Collect();
        return GC.GetAllocatedBytesForCurrentThread();
    }

    /// <summary>
    /// The runtime keeps the results of type checks in one table for the process and doubles it (6192 bytes, 12336...) on
    /// the thread whose check finds it full, which may be the measured one: it checks types when it compiles a method too.
    /// More pairs than the largest table holds leave it at that size, where it replaces entries and allocates nothing.
    /// </summary>
    private static void FillTheCastCache()
    {
        foreach (Type target in s_castTargets)
        {
            foreach (Type source in s_castSources)
            {
                _ = target.IsAssignableFrom(source);
            }
        }
    }

    /// <summary>The first wait that blocks a thread makes the runtime's wait objects for that thread.</summary>
    private static void BlockOnce()
    {
        object gate = new();
        lock (gate)
        {
            Monitor.Wait(gate, 1);
        }
    }
}
