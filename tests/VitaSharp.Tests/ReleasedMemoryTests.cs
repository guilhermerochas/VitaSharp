using VitaSharp.Core.Gpu;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The freed blocks the GPU's backend learns of (<see cref="ReleasedMemory"/>): a command takes the frees made before it
/// was submitted, once, in order, and nothing made later; without frees a command costs no allocation.
/// </summary>
[Collection("guest")]
public sealed class ReleasedMemoryTests(GuestMemoryFixture fixture)
{
    private const uint BlockBytes = 0x4000;

    private static SignalCommand Command(long sequence, AddressSpace? space = null) => new() { Signal = () => { }, Sequence = sequence, Space = space };

    [Fact]
    public void ACommandTakesOnlyTheFreesMadeBeforeIt()
    {
        GpuQueue queue = new();
        try
        {
            ReleasedMemory released = queue.Released;
            var taken = new ReleasedMemory.Block[4];
            long first = queue.Submit(new SignalCommand { Signal = () => { } });
            released.Add(0x1000, 0x1000, null);
            long second = queue.Submit(new SignalCommand { Signal = () => { } });
            released.Add(0x2000, 0x1000, null);

            Assert.Equal(0, released.Take(Command(first), taken));
            Assert.False(released.Due(Command(first)));
            Assert.True(released.Due(Command(second)));
            Assert.Equal(1, released.Take(Command(second), taken));
            Assert.Equal(0x1000u, taken[0].Address);
            Assert.False(released.Due(Command(second)));
            Assert.Equal(1, released.Take(Command(second + 1), taken));
            Assert.Equal(0x2000u, taken[0].Address);
            Assert.False(released.Due(Command(second + 2)));
        }
        finally
        {
            queue.Shutdown();
        }
    }

    [Fact]
    public void MoreFreesThanTheCallerTakesAtOnceStayDue()
    {
        GpuQueue queue = new();
        try
        {
            ReleasedMemory released = queue.Released;
            var taken = new ReleasedMemory.Block[2];
            for (uint block = 1; block <= 3; block++)
            {
                released.Add(block << 12, 0x1000, null);
            }

            Assert.Equal(2, released.Take(Command(1), taken));
            Assert.Equal((0x1000u, 0x2000u), (taken[0].Address, taken[1].Address));
            Assert.True(released.Due(Command(1)));
            Assert.Equal(1, released.Take(Command(1), taken));
            Assert.Equal(0x3000u, taken[0].Address);
        }
        finally
        {
            queue.Shutdown();
        }
    }

    [Fact]
    public void TheOldestFreeIsLostWhenTooManyWait()
    {
        GpuQueue queue = new();
        try
        {
            ReleasedMemory released = queue.Released;
            for (uint block = 1; block <= ReleasedMemory.Capacity + 1; block++)
            {
                released.Add(block << 12, 0x1000, null);
            }

            var taken = new ReleasedMemory.Block[ReleasedMemory.Capacity + 1];
            Assert.Equal(ReleasedMemory.Capacity, released.Take(Command(1), taken));
            Assert.Equal(0x2000u, taken[0].Address);
            Assert.Equal(1, released.Lost);
        }
        finally
        {
            queue.Shutdown();
        }
    }

    /// <summary>The guest memory records its frees, private blocks with their address space: a command of another process
    /// leaves them, and looks at them once only.</summary>
    [Fact]
    public void AFreeOfPrivateMemoryIsItsProcessesOnly()
    {
        GpuQueue queue = new();
        ReleasedMemory? before = fixture.Memory.Released;
        AddressSpace? other = null;
        try
        {
            other = fixture.Memory.CreateSpace("released");
            fixture.Memory.Released = queue.Released;
            uint shared = fixture.Memory.Alloc(0x40000, "released shared", MemoryRegion.Cdram);
            uint user = fixture.Memory.Alloc(BlockBytes, "released user", MemoryRegion.User);
            fixture.Memory.Free(shared);
            fixture.Memory.Free(user);
            Assert.Equal(2, queue.Released.Added);

            var taken = new ReleasedMemory.Block[4];
            Assert.Equal(1, queue.Released.Take(Command(1, other), taken));
            Assert.Equal((shared, 0), (taken[0].Address, taken[0].SpaceId));
            Assert.False(queue.Released.Due(Command(2, other)));
            Assert.True(queue.Released.Due(Command(2, fixture.Memory.Primary)));
            Assert.Equal(1, queue.Released.Take(Command(2, fixture.Memory.Primary), taken));
            Assert.Equal(user, taken[0].Address);
        }
        finally
        {
            fixture.Memory.Released = before;
            if (other != null)
            {
                fixture.Memory.ReleaseSpace(other);
            }

            queue.Shutdown();
        }
    }

    [Fact]
    public void AFreeAndItsTakingAllocateNothing()
    {
        GpuQueue queue = new();
        try
        {
            ReleasedMemory released = queue.Released;
            var taken = new ReleasedMemory.Block[4];
            SignalCommand command = Command(1);
            released.Add(0x1000, 0x1000, null);
            released.Take(command, taken);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (uint block = 0; block < 1000; block++)
            {
                released.Add(block << 12, 0x1000, null);
                if (released.Due(command))
                {
                    released.Take(command, taken);
                }
            }

            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        finally
        {
            queue.Shutdown();
        }
    }
}
