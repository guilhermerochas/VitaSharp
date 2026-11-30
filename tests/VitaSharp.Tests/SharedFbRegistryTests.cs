using VitaSharp.Core.Hle.Modules;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The shared framebuffer registry (<see cref="SharedFb.Registry"/>): the lookups the shell's per-frame calls make
/// (by index, by uid, by client) answer as before and allocate nothing per call.
/// </summary>
public sealed class SharedFbRegistryTests
{
    private static SharedFb.SharedFbObject Fb(int index, int uid, int creator, bool compositor, params int[] clients)
    {
        var fb = new SharedFb.SharedFbObject { Index = index, Uid = uid, CreatorPid = creator, Base1 = 0x1000, Base2 = 0x2000, Compositor = compositor };
        fb.Clients.AddRange(clients);
        return fb;
    }

    [Fact]
    public void LookupsFindTheFramebufferOfTheIndexUidAndClient()
    {
        var registry = new SharedFb.Registry();
        SharedFb.SharedFbObject plain = Fb(0, 0x101, 3, false, 7);
        SharedFb.SharedFbObject composited = Fb(1, 0x102, 5, true, 7, 9);
        registry.Set(plain);
        registry.Set(composited);

        Assert.Same(plain, registry.ByIndex(0));
        Assert.Same(composited, registry.ByIndex(1));
        Assert.Null(registry.ByIndex(2));
        Assert.Same(composited, registry.ByUid(0x102));
        Assert.Null(registry.ByUid(0x103));
        // any framebuffer the client opened, the first one first
        Assert.Same(plain, registry.WithClient(7, compositorOnly: false));
        // only the shell's compositing ones, and only those of one creator
        Assert.Same(composited, registry.WithClient(7, compositorOnly: true));
        Assert.Same(composited, registry.WithClient(9, compositorOnly: true, creatorPid: 5));
        Assert.Null(registry.WithClient(9, compositorOnly: true, creatorPid: 3));
        Assert.Null(registry.WithClient(11, compositorOnly: false));
        // a framebuffer set again at its index replaces the old one
        SharedFb.SharedFbObject replaced = Fb(1, 0x104, 5, true, 11);
        registry.Set(replaced);
        Assert.Null(registry.ByUid(0x102));
        Assert.Same(replaced, registry.WithClient(11, compositorOnly: true, creatorPid: 5));
    }

    [Fact]
    public void LookupsAllocateNothingPerCall()
    {
        var registry = new SharedFb.Registry();
        registry.Set(Fb(0, 0x101, 3, false, 7));
        registry.Set(Fb(1, 0x102, 5, true, 7, 9));
        int uid = 0x102;
        Assert.NotNull(registry.ByUid(uid));
        Assert.NotNull(registry.ByIndex(1));
        Assert.NotNull(registry.WithClient(9, compositorOnly: true, creatorPid: 5));

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            registry.ByUid(uid);
            registry.ByIndex(1);
            registry.WithClient(9, compositorOnly: true, creatorPid: 5);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
