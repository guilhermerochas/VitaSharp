using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The page dirty tracker behind the texture cache: every way of writing guest memory (HLE accessors, interpreted and
/// natively compiled CPU stores, exclusive stores) must mark the written page, read-only access must not, and the
/// sweep must report a page as written for one extra sweep (stores still in flight while it was cleared) and the
/// following page too (stores that cross a page end).
/// </summary>
[Collection("guest")]
public sealed unsafe class DirtyPagesTests(GuestMemoryFixture fixture)
{
    private const uint CodeBase = 0x0010_0000, DataBase = 0x0020_0000, DataSize = 0x10000;

    private void EnsureGuestPages()
    {
        if (fixture.Memory.FindBlock(CodeBase) == null)
        {
            fixture.Memory.MapFixed(CodeBase, 0x1000, "fuzz code");
        }

        if (fixture.Memory.FindBlock(DataBase) == null)
        {
            fixture.Memory.MapFixed(DataBase, DataSize, "fuzz data");
        }
    }

    /// <summary>Sweeps twice with no writes in between: a stamp nothing earlier counts against.</summary>
    private static uint FreshStamp()
    {
        DirtyPages.Sweep();
        DirtyPages.Sweep();
        return DirtyPages.Epoch;
    }

    private static bool Written(uint addr, uint len, uint stamp) => DirtyPages.WrittenSince(addr, len, stamp);

    [Fact]
    public void HleWritesMarkPagesAndReadsDoNot()
    {
        Assert.True(DirtyPages.Enabled);
        EnsureGuestPages();
        uint stamp = FreshStamp();
        GuestMemory.Write<uint>(DataBase + 0x1010, 5);
        _ = GuestMemory.ReadSpan(DataBase + 0x3000, 0x1000)[0];
        _ = GuestMemory.Read<uint>(DataBase + 0x4000);
        GuestMemory.Span(DataBase + 0x6000, 16)[0] = 1;
        new Ptr<uint>(DataBase + 0x8004).Value = 7;
        GuestMemory.Fill(DataBase + 0xA000, 0xFF, 0x1001); // two pages
        DirtyPages.Sweep();
        Assert.True(Written(DataBase + 0x1000, 0x1000, stamp));
        Assert.False(Written(DataBase + 0x3000, 0x1000, stamp));
        Assert.False(Written(DataBase + 0x4000, 4, stamp));
        Assert.True(Written(DataBase + 0x6000, 4, stamp));
        Assert.True(Written(DataBase + 0x8000, 4, stamp));
        Assert.True(Written(DataBase + 0xB000, 1, stamp));
        Assert.False(Written(DataBase + 0xD000, 0x3000, stamp));
    }

    [Fact]
    public void SweepGraceAndPageCrossing()
    {
        EnsureGuestPages();
        uint stamp = FreshStamp();
        GuestMemory.Write<ushort>(DataBase + 0x2FFF, 0xABCD); // crosses into the next page
        uint e = DirtyPages.Sweep();
        Assert.True(Written(DataBase + 0x2000, 1, stamp));
        Assert.True(Written(DataBase + 0x3000, 1, stamp)); // the next page gets the same version
        Assert.False(Written(DataBase + 0x4000, 1, stamp));
        // validated right after that sweep: still counts as written once (the store may have been in flight)
        Assert.True(Written(DataBase + 0x2000, 1, e));
        uint later = DirtyPages.Sweep();
        Assert.False(Written(DataBase + 0x2000, 1, later));
    }

    /// <summary>
    /// A writer that folds the range it just wrote (the renderer's writebacks, fila 0++g): its pages get an epoch of
    /// their own (and the page after, as a sweep does), their marks are cleared, the marks of other pages stay. A write
    /// after the fold marks the page again and gets a newer version even when swept at once.
    /// </summary>
    [Fact]
    public void FoldRangeGivesTheNextSweepsVersionAndLeavesTheRest()
    {
        EnsureGuestPages();
        uint stamp = FreshStamp();
        uint epoch = DirtyPages.Epoch;
        GuestMemory.Fill(DataBase + 0x2000, 0x11, 0x2000); // the "writeback": pages 2-3
        GuestMemory.Write<uint>(DataBase + 0x7000, 1);     // another page, marked by someone else
        uint version = DirtyPages.FoldRange(GuestMemory.Base, DataBase + 0x2000, 0x2000);
        Assert.Equal(epoch + 1, version);
        Assert.Equal(version, DirtyPages.Epoch);
        Assert.False(DirtyPages.MarkedNow(DataBase + 0x2000, 0x2000));
        Assert.True(DirtyPages.MarkedNow(DataBase + 0x7000, 4));
        Assert.True(Written(DataBase + 0x2000, 0x2000, stamp));
        Assert.True(Written(DataBase + 0x4000, 1, stamp)); // the page after, as a sweep does
        Assert.False(Written(DataBase + 0x2000, 0x2000, version + 1));
        GuestMemory.Write<uint>(DataBase + 0x3000, 2); // a later write in the folded range
        Assert.True(DirtyPages.MarkedNow(DataBase + 0x3000, 4));
        Assert.False(DirtyPages.MarkedNow(DataBase + 0x2000, 4));
        uint next = DirtyPages.Sweep(); // at once, as the guest's sweep at a scene's end
        Assert.Equal(version + 1, next);
        Assert.True(Written(DataBase + 0x3000, 4, version + 1)); // the later write is newer than the fold
        Assert.False(Written(DataBase + 0x2000, 4, version + 1));
        Assert.True(Written(DataBase + 0x7000, 4, next));
    }

    public static TheoryData<string, uint, int, int> Stores => new()
    {
        // ARM words; r1 = target, r2/r3 = values; the target page must be marked, the probe page must not
        { "E5812008,E12FFF1E", 0x5000, 0x5000, 0x7000 },          // str r2,[r1,#8]; bx lr
        { "E5C12000,E12FFF1E", 0x5003, 0x5000, 0x7000 },          // strb r2,[r1]
        { "E1C120B0,E12FFF1E", 0x6002, 0x6000, 0x8000 },          // strh r2,[r1]
        { "ED810B00,E12FFF1E", 0x9000, 0x9000, 0xB000 },          // vstr d0,[r1] (64-bit store)
        { "E8810006,E12FFF1E", 0xC000, 0xC000, 0xE000 },          // stm r1,{r1,r2}
        { "E1910F9F,E1812F93,E12FFF1E", 0xD000, 0xD000, 0xF000 }, // ldrex r0,[r1]; strex r2,r3,[r1]
    };

    [Theory]
    [MemberData(nameof(Stores))]
    public void CpuStoresMarkPages(string words, uint target, int page, int probe)
    {
        EnsureGuestPages();
        var bytes = new List<byte>();
        foreach (string w in words.Split(','))
        {
            bytes.AddRange(BitConverter.GetBytes(Convert.ToUInt32(w, 16)));
        }

        bytes.ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
        Block b = BlockBuilder.Build(CodeBase, false);
        bool native = NativeX64Compiler.Instance.IsSupported;
        foreach (bool useNative in native ? new[] { false, true } : [false])
        {
            CpuState* s = CpuState.Allocate();
            try
            {
                s->R[1] = DataBase + target;
                s->R[2] = 0x1234;
                s->R[3] = 0x5678;
                s->R[14] = CodeBase + 0x800;
                uint stamp = FreshStamp();
                if (useNative)
                {
                    CompiledBlock cb = NativeX64Compiler.Instance.Compile(b)!;
                    s->CycleAcc = 0;
                    s->CheckWindow = 0;
                    s->LinkBreak = 1;
                    s->NBlocks = 0;
                    s->NInstr = 0;
                    NativeRuntime.Instance.Run(s, cb.NativeEntry);
                    if (s->CalloutFault != 0)
                    {
                        NativeRuntime.ThrowPendingFault(s);
                    }
                }
                else
                {
                    CpuCore.Interpret(s, b);
                }

                DirtyPages.Sweep();
                Assert.True(Written(DataBase + (uint)page, 0x1000, stamp), $"{(useNative ? "native" : "interpreter")}: page not marked");
                Assert.False(Written(DataBase + (uint)probe, 0x1000, stamp), $"{(useNative ? "native" : "interpreter")}: unrelated page marked");
            }
            finally
            {
                CpuState.Free(s);
            }
        }
    }
}
