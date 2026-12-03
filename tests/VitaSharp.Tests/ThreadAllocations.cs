namespace VitaSharp.Tests;

/// <summary>The bytes the calling thread allocates in a stretch of code, for tests that ask for exactly none (or few).</summary>
internal static class ThreadAllocations
{
    /// <summary>
    /// The thread's counter before the measured code (after its warm-up); the end is a plain
    /// <see cref="GC.GetAllocatedBytesForCurrentThread"/>. A thread that gets its allocation context during a background
    /// collection has the unused rest of it (up to 8 KB) counted as allocated when that collection ends, with no
    /// allocation in between. A full collection waits for the background one and leaves the thread no context, so code
    /// that allocates nothing reads 0.
    /// </summary>
    public static long Start()
    {
        GC.Collect();
        return GC.GetAllocatedBytesForCurrentThread();
    }
}
