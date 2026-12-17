using System.Runtime.CompilerServices;

namespace VitaSharp.Tests;

/// <summary><see cref="ThreadAllocations"/>: what the runtime allocates by itself the first time is not counted, anything
/// the measured code allocates is.</summary>
public sealed class ThreadAllocationsTests
{
    private static readonly Type[] s_newTargets = [typeof(IAsyncDisposable), typeof(IFormatProvider), typeof(IServiceProvider), typeof(Exception)];

    [Fact]
    public void ChecksOfNewTypesAfterTheStartAllocateNothing()
    {
        Type[] sources = [.. typeof(object).Assembly.GetTypes().Where(type => !type.IsGenericTypeDefinition).Take(1024)];
        _ = CountAssignable(sources.AsSpan(0, 1));
        long before = ThreadAllocations.Start();
        int assignable = CountAssignable(sources);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.True(assignable > 0);
    }

    [Fact]
    public void TheFirstWaitThatBlocksAThreadAfterTheStartAllocatesNothing()
    {
        long allocated = -1;
        var thread = new Thread(() =>
        {
            object gate = new();
            long before = ThreadAllocations.Start();
            lock (gate)
            {
                Monitor.Wait(gate, 1);
            }

            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        });
        thread.Start();
        thread.Join();
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void TheSmallestObjectIsCounted()
    {
        long before = ThreadAllocations.Start();
        object allocatedHere = Allocate();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(3 * IntPtr.Size, allocated);
        GC.KeepAlive(allocatedHere);
    }

    /// <summary>The rest of an allocation context, counted because of a collection, is measured again; the same number with
    /// no collection meanwhile is an allocation.</summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 8072)]
    public void OnlyAMeasureWithACollectionInItIsRepeated(bool collect, long expected)
    {
        int measures = 0;
        long allocated = ThreadAllocations.OfAnotherThread(() =>
        {
            if (collect)
            {
                GC.Collect();
            }

            return measures++ == 0 ? 8072 : 0;
        });
        Assert.Equal(expected, allocated);
        Assert.Equal(collect ? 2 : 1, measures);
    }

    /// <summary>Code that allocates is never excused, with a collection in every measure or in none.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAllocationIsCountedWithAndWithoutACollection(bool collect)
    {
        long allocated = ThreadAllocations.OfAnotherThread(() =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            GC.KeepAlive(Allocate());
            if (collect)
            {
                GC.Collect();
            }

            return GC.GetAllocatedBytesForCurrentThread() - before;
        });
        Assert.True(allocated >= 3 * IntPtr.Size, $"{allocated} bytes");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object Allocate() => new();

    private static int CountAssignable(ReadOnlySpan<Type> sources)
    {
        int count = 0;
        foreach (Type target in s_newTargets)
        {
            foreach (Type source in sources)
            {
                count += target.IsAssignableFrom(source) ? 1 : 0;
            }
        }

        return count;
    }
}
