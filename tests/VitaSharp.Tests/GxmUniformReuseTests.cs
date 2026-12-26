using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The reuse of uniform blocks (Gxm.UniformReuse): a draw whose uniform block is the one of its stage's previous draw reads that
/// block, without split slots too (the layout of a driver that cannot bind them): one copy instead of one per draw.
/// What a draw reads must always be what its own copy would have held, so the neighbours are here: a buffer rewritten
/// between two draw calls, another buffer or another default buffer in between, a scene still open, the next scene, two
/// contexts' scenes in turn, a chunk of the arena that ends between the draws and one recycled after them, and the
/// switch off.
/// </summary>
[Collection("guest")]
public sealed class GxmUniformReuseTests(GuestMemoryFixture fx)
{
    private const int PaletteBytes = 16 * 1024;
    private const int DefaultBytes = 64;
    private const int BlockBytes = PaletteBytes + DefaultBytes;
    private const int Draws = 20;

    private static readonly GxpProgram s_program = new(new byte[0xC0], 0x81000000u);

    private readonly GxmProgramInfo _info = Info([new(0, 0, PaletteBytes, Split: 0) { CompactOffset = -1 }, new(14, PaletteBytes, DefaultBytes) { CompactOffset = 0 }], BlockBytes);
    private Gxm.DefaultBuffer _lastDefault;

    private static GxmProgramInfo Info(List<UniformBufferSlot> slots, int bytes) => new()
    {
        Address = 0x81000000u,
        Program = s_program,
        UniformSlots = slots,
        UniformBytes = bytes,
        TexturesUsed = 0,
        CubeSamplers = 0,
    };

    /// <summary>A draw as sceGxmDraw leaves it: its slice rented, the default buffer copied, the palette left for later.</summary>
    private DrawCommand Draw(SceneGate scene, uint palette, uint defaultBuffer, GxmProgramInfo? info = null, bool fragment = false)
    {
        info ??= _info;
        GxmProgramInfo empty = Info([], 0);
        var draw = new DrawCommand
        {
            VertexProgram = new GxmVertexProgram { Handle = 0x1234, Info = fragment ? empty : info, Attributes = [], Streams = [] },
            FragmentProgram = new GxmFragmentProgram { Handle = 0x5678, Info = fragment ? info : empty },
            UniformsLate = true,
            Scene = scene,
        };
        uint[] addrs = fragment ? draw.FragmentUniformAddrs : draw.VertexUniformAddrs;
        addrs[0] = palette;
        addrs[14] = defaultBuffer;
        using (UniformArena.Access())
        {
            draw.UniformChunk = UniformArena.Rent(info.DataBytes, out int offset, clear: false);
            draw.VertexUniformsOffset = draw.FragmentUniformsOffset = offset;
            draw.VertexUniformsLength = fragment ? 0 : info.DataBytes;
            draw.FragmentUniformsLength = fragment ? info.DataBytes : 0;
            Span<byte> data = fragment ? draw.FragmentUniformSpan : draw.VertexUniformSpan;
            data.Fill(0xCD); // an earlier slice's bytes
            UniformBufferSlot last = info.UniformSlots[^1];
            if (defaultBuffer != 0)
            {
                GuestMemory.ReadSpan(defaultBuffer, DefaultBytes).CopyTo(data[last.DataOffset..]);
            }
        }

        if (Gxm.UbReuse)
        {
            long content = Gxm.DefaultContent(info, addrs, ref _lastDefault);
            draw.VertexDefaultContent = fragment ? 0 : content;
            draw.FragmentDefaultContent = fragment ? content : 0;
        }

        return draw;
    }

    private uint Buffer(uint seed, int bytes = PaletteBytes)
    {
        uint address = fx.Memory.Alloc(0x8000, "ubreuse");
        Fill(address, seed, bytes);
        return address;
    }

    private static void Fill(uint address, uint seed, int bytes = PaletteBytes)
    {
        for (uint i = 0; i < bytes; i += 4)
        {
            GuestMemory.W32(address + i, (seed << 24) + i);
        }
    }

    /// <summary>The whole block a draw of <paramref name="palette"/> and <paramref name="defaultBuffer"/> reads now.</summary>
    private static byte[] Block(uint palette, uint defaultBuffer) =>
        [.. GuestMemory.ReadSpan(palette, PaletteBytes), .. GuestMemory.ReadSpan(defaultBuffer, DefaultBytes)];

    private static void Run(Action body, bool reuse = true)
    {
        bool savedSplit = ShaderGenerator.SplitUniformSlots, savedReuse = Gxm.UbReuse;
        ShaderGenerator.SplitUniformSlots = false;
        Gxm.UbReuse = reuse;
        try
        {
            body();
        }
        finally
        {
            ShaderGenerator.SplitUniformSlots = savedSplit;
            Gxm.UbReuse = savedReuse;
        }
    }

    private static void Release(params List<DrawCommand> draws)
    {
        foreach (DrawCommand draw in draws)
        {
            draw.ReleaseUniforms();
        }
    }

    private static long Copied(Action copies)
    {
        long before = Gxm.UniformBytesCopied;
        copies();
        return Gxm.UniformBytesCopied - before;
    }

    private static SceneGate EndedScene()
    {
        var scene = new SceneGate();
        scene.End();
        return scene;
    }

    /// <summary>Failed before: 327680 bytes copied, 16 KB per draw.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HeldSceneDrawsOfOneBlockMakeOneCopy(bool fragment)
    {
        Run(() =>
        {
            uint palette = Buffer(0x11), defaults = Buffer(0x12);
            var scene = new SceneGate();
            List<DrawCommand> draws = [.. Enumerable.Range(0, Draws).Select(_ => Draw(scene, palette, defaults, fragment: fragment))];
            GuestMemory.W32(palette + 0x100, 0xA5A5A5A5); // written after the draw calls, before the kick: every draw sees it
            byte[] expected = Block(palette, defaults);
            long copied = Copied(() => Gxm.CopyHeldUniforms(draws));
            GuestMemory.W32(palette + 0x100, 0x5A5A5A5A); // the next frame's
            Assert.Equal(PaletteBytes, copied);
            foreach (DrawCommand draw in draws)
            {
                Assert.False(draw.UniformsLate);
                Assert.Equal(expected, (fragment ? draw.FragmentUniformSpan : draw.VertexUniformSpan).ToArray());
            }

            Release(draws);
        });
    }

    [Fact]
    public void WorkerMakesOneCopyPerBlockOfAnEndedScene()
    {
        Run(() =>
        {
            uint palette = Buffer(0x21), defaults = Buffer(0x22);
            SceneGate scene = EndedScene();
            byte[] expected = Block(palette, defaults);
            long copied = Copied(() =>
            {
                for (int i = 0; i < Draws; i++)
                {
                    DrawCommand draw = Draw(scene, palette, defaults);
                    Gxm.CopyLateUniforms(draw);
                    Assert.Equal(expected, draw.VertexUniformSpan.ToArray());
                    draw.ReleaseUniforms(); // executed: only the cache keeps the block
                }
            });
            Assert.Equal(PaletteBytes, copied);
        });
    }

    [Fact]
    public void SwitchOffEveryDrawCopiesItsOwnBlock()
    {
        Run(() =>
        {
            uint palette = Buffer(0x31), defaults = Buffer(0x32);
            SceneGate scene = EndedScene();
            List<DrawCommand> draws = [.. Enumerable.Range(0, Draws).Select(_ => Draw(scene, palette, defaults))];
            Assert.Equal((long)Draws * PaletteBytes, Copied(() => Gxm.CopyHeldUniforms(draws)));
            Assert.All(draws, draw => Assert.Null(draw.ReusedVertexBlock));
            Release(draws);
        }, reuse: false);
    }

    /// <summary>The scene is still open (the gate gave up waiting): the game may write the buffer between two copies.</summary>
    [Fact]
    public void BufferRewrittenBetweenTwoCopiesOfAnOpenSceneIsCopiedAgain()
    {
        Run(() =>
        {
            uint palette = Buffer(0x41), defaults = Buffer(0x42);
            var scene = new SceneGate();
            DrawCommand first = Draw(scene, palette, defaults), second = Draw(scene, palette, defaults);
            byte[] before = Block(palette, defaults);
            Gxm.CopyLateUniforms(first);
            Fill(palette, 0x43);
            byte[] after = Block(palette, defaults);
            Gxm.CopyLateUniforms(second);
            Assert.Equal(before, first.VertexUniformSpan.ToArray());
            Assert.Equal(after, second.VertexUniformSpan.ToArray());
            Release(first, second);
        });
    }

    /// <summary>The default buffer is read at the draw call: the same palette with another default buffer, or the same
    /// address rewritten in between (a ring that came round to its start), is another block.</summary>
    [Fact]
    public void DefaultBufferRewrittenBetweenTwoDrawsKeepsEachDrawsBytes()
    {
        Run(() =>
        {
            uint palette = Buffer(0x51), ring = Buffer(0x52);
            var scene = new SceneGate();
            byte[] one = Block(palette, ring);
            DrawCommand first = Draw(scene, palette, ring);
            GuestMemory.W32(ring + DefaultBytes - 4, 0x1234567);
            byte[] two = Block(palette, ring);
            DrawCommand second = Draw(scene, palette, ring), third = Draw(scene, palette, ring);
            Fill(ring + 0x1000, 0x52);
            DrawCommand fourth = Draw(scene, palette, ring + 0x1000); // the first bytes again, elsewhere in the ring
            Gxm.CopyHeldUniforms([first, second, third, fourth]);
            Assert.Equal(one, first.VertexUniformSpan.ToArray());
            Assert.Equal(two, second.VertexUniformSpan.ToArray());
            Assert.Equal(two, third.VertexUniformSpan.ToArray());
            Assert.Equal(one, fourth.VertexUniformSpan.ToArray());
            Release(first, second, third, fourth);
        });
    }

    [Fact]
    public void AnotherPaletteOrProgramInBetweenKeepsEachDrawsBytes()
    {
        Run(() =>
        {
            uint palette = Buffer(0x61), other = Buffer(0x62), defaults = Buffer(0x63);
            GxmProgramInfo second = Info([.. _info.UniformSlots], BlockBytes);
            var scene = new SceneGate();
            List<DrawCommand> draws =
            [
                Draw(scene, palette, defaults), Draw(scene, other, defaults), Draw(scene, palette, defaults), Draw(scene, palette, defaults, second),
            ];
            Assert.Equal(4L * PaletteBytes, Copied(() => Gxm.CopyHeldUniforms(draws)));
            uint[] palettes = [palette, other, palette, palette];
            for (int i = 0; i < draws.Count; i++)
            {
                Assert.Equal(Block(palettes[i], defaults), draws[i].VertexUniformSpan.ToArray());
            }

            Release(draws);
        });
    }

    /// <summary>A palette cut short by the next bound buffer: the default buffer's place alone changes how much is
    /// copied, so equal addresses are not enough.</summary>
    [Fact]
    public void CopyCutAtTheNextBufferIsNotTheWholePalette()
    {
        Run(() =>
        {
            uint palette = Buffer(0x71), apart = Buffer(0x72, DefaultBytes);
            uint inside = palette + 0x1000;
            GuestMemory.ReadSpan(inside, DefaultBytes).ToArray().CopyTo(GuestMemory.Span(apart, DefaultBytes)); // same default bytes
            var scene = new SceneGate();
            DrawCommand whole = Draw(scene, palette, apart), cut = Draw(scene, palette, inside), cutAgain = Draw(scene, palette, inside);
            Gxm.CopyHeldUniforms([whole, cut, cutAgain]);
            Assert.Equal(Block(palette, apart), whole.VertexUniformSpan.ToArray());
            byte[] expected = Block(palette, inside);
            Array.Clear(expected, 0x1000, PaletteBytes - 0x1000);
            Assert.Equal(expected, cut.VertexUniformSpan.ToArray());
            Assert.Equal(expected, cutAgain.VertexUniformSpan.ToArray());
            Release(whole, cut, cutAgain);
        });
    }

    /// <summary>The next frame binds the same buffer with new contents; and two contexts' scenes executed in turn.</summary>
    [Fact]
    public void AnotherSceneNeverReadsTheLastScenesBlock()
    {
        Run(() =>
        {
            uint palette = Buffer(0x81), defaults = Buffer(0x82);
            SceneGate[] scenes = [EndedScene(), EndedScene()];
            for (uint i = 0; i < 6; i++)
            {
                Fill(palette, 0x83 + i);
                DrawCommand draw = Draw(scenes[i & 1], palette, defaults);
                Gxm.CopyLateUniforms(draw);
                Assert.Equal(Block(palette, defaults), draw.VertexUniformSpan.ToArray());
                draw.ReleaseUniforms();
            }
        });
    }

    /// <summary>A save state loaded in the middle of a scene, and one loaded after a scene's end: the guest memory goes
    /// back to the saved bytes under the same addresses. The draws copied afterwards read the loaded bytes, not a block
    /// copied before the load.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MemoryOfALoadedStateIsCopiedAgain(bool sceneEnded)
    {
        Run(() =>
        {
            uint palette = Buffer(0x71), defaults = Buffer(0x72);
            byte[] saved = Block(palette, defaults);
            byte[] savedPalette = GuestMemory.ReadSpan(palette, PaletteBytes).ToArray();
            byte[] savedDefaults = GuestMemory.ReadSpan(defaults, DefaultBytes).ToArray();
            Fill(palette, 0x73);
            Fill(defaults, 0x74, DefaultBytes);
            byte[] played = Block(palette, defaults);
            SceneGate scene = sceneEnded ? EndedScene() : new SceneGate();
            DrawCommand before = Draw(scene, palette, defaults);
            Gxm.CopyLateUniforms(before);

            savedPalette.CopyTo(GuestMemory.Span(palette, PaletteBytes));
            savedDefaults.CopyTo(GuestMemory.Span(defaults, DefaultBytes));
            SceneGate after = sceneEnded ? EndedScene() : scene;
            DrawCommand first = Draw(after, palette, defaults), second = Draw(after, palette, defaults);
            after.End();
            Gxm.CopyLateUniforms(first);
            Gxm.CopyLateUniforms(second);

            Assert.Equal(played, before.VertexUniformSpan.ToArray());
            Assert.Equal(saved, first.VertexUniformSpan.ToArray());
            Assert.Equal(saved, second.VertexUniformSpan.ToArray());
            Release(before, first, second);
        });
    }

    /// <summary>More draws than a 1 MB chunk holds, then many more chunks after the first draws ran: the block read
    /// again lies in an earlier chunk, which must not be handed out while a draw (or the next one) reads it.</summary>
    [Fact]
    public void BlockOutlivesTheArenaChunksThatFollowIt()
    {
        Run(() =>
        {
            uint palette = Buffer(0x91), defaults = Buffer(0x92);
            SceneGate scene = EndedScene();
            byte[] expected = Block(palette, defaults);
            for (int i = 0; i < 400; i++)
            {
                DrawCommand draw = Draw(scene, palette, defaults); // fills its own slice with 0xCD
                Gxm.CopyLateUniforms(draw);
                Assert.True(expected.AsSpan().SequenceEqual(draw.VertexUniformSpan), $"draw {i}");
                draw.ReleaseUniforms();
            }

            long chunks = UniformArena.NewManagedChunks;
            for (int frame = 0; frame < 200; frame++)
            {
                SceneGate next = EndedScene();
                for (int i = 0; i < 100; i++)
                {
                    DrawCommand draw = Draw(next, palette, defaults);
                    Gxm.CopyLateUniforms(draw);
                    draw.ReleaseUniforms();
                }
            }

            Assert.InRange(UniformArena.NewManagedChunks - chunks, 0, 4); // every chunk went back
        });
    }

    /// <summary>A header the renderer writes into the block for each draw (a mapped slot), and a small block.</summary>
    [Fact]
    public void MappedHeadersAndSmallBlocksAreNeverShared()
    {
        Run(() =>
        {
            uint palette = Buffer(0xA1), defaults = Buffer(0xA2);
            GxmProgramInfo mapped = Info([new(0, 0, PaletteBytes), new(1, PaletteBytes, 16, Mapped: true), new(14, PaletteBytes + 16, DefaultBytes)], BlockBytes + 16);
            GxmProgramInfo small = Info([new(0, 0, 256), new(14, 256, DefaultBytes)], 256 + DefaultBytes);
            var scene = new SceneGate();
            List<DrawCommand> draws = [Draw(scene, palette, defaults, mapped), Draw(scene, palette, defaults, mapped), Draw(scene, palette, defaults, small), Draw(scene, palette, defaults, small)];
            Gxm.CopyHeldUniforms(draws);
            Assert.All(draws, draw => Assert.Null(draw.ReusedVertexBlock));
            Release(draws);
        });
    }

    /// <summary>The comparison itself allocates nothing once warm, and a pooled draw starts without a reused block.</summary>
    [Fact]
    public void ReuseAllocatesNothingAndResetForgetsIt()
    {
        Run(() =>
        {
            uint palette = Buffer(0xB1), defaults = Buffer(0xB2);
            SceneGate scene = EndedScene();
            DrawCommand first = Draw(scene, palette, defaults), second = Draw(scene, palette, defaults);
            Gxm.CopyLateUniforms(first);
            uint[] addrs = second.VertexUniformAddrs;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                Gxm.DefaultContent(_info, addrs, ref _lastDefault);
            }

            Gxm.CopyLateUniforms(second);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.NotNull(second.ReusedVertexBlock);
            Release(first, second);
            second.Reset();
            Assert.Null(second.ReusedVertexBlock);
            Assert.Equal(0, second.VertexDefaultContent);
        });
    }

    /// <summary>The report's counters (DrawCopyStats): bytes copied and reused, by the thread that did it.</summary>
    [Fact]
    public void CountersSplitTheCopiesByThread()
    {
        Run(() =>
        {
            uint palette = Buffer(0xC1), defaults = Buffer(0xC2);
            long held = DrawCopyStats.Copied[DrawCopyStats.HeldKick], worker = DrawCopyStats.Copied[DrawCopyStats.Worker], reused = DrawCopyStats.Reused[DrawCopyStats.HeldKick];
            DrawCommand first = Draw(new SceneGate(), palette, defaults), second = Draw(first.Scene!, palette, defaults), third = Draw(EndedScene(), palette, defaults);
            Gxm.CopyHeldUniforms([first, second]);
            Gxm.CopyLateUniforms(third);
            Assert.Equal(PaletteBytes, DrawCopyStats.Copied[DrawCopyStats.HeldKick] - held);
            Assert.Equal(BlockBytes, DrawCopyStats.Reused[DrawCopyStats.HeldKick] - reused);
            Assert.Equal(PaletteBytes, DrawCopyStats.Copied[DrawCopyStats.Worker] - worker);
            Release(first, second, third);
        });
    }

    /// <summary>Two split buffers, a palette in the block and the default buffer: Killzone's skinned vertex programs.</summary>
    private static GxmProgramInfo SplitInfo() => Info(
        [
            new(0, 0, PaletteBytes, Split: 0) { CompactOffset = -1 },
            new(1, PaletteBytes, PaletteBytes, Split: 1) { CompactOffset = -1 },
            new(2, 2 * PaletteBytes, PaletteBytes) { CompactOffset = 0 },
            new(14, 3 * PaletteBytes, DefaultBytes) { CompactOffset = PaletteBytes },
        ], 3 * PaletteBytes + DefaultBytes);

    private DrawCommand SplitDraw(SceneGate scene, GxmProgramInfo info, uint instance, uint view, uint palette, uint defaults, bool fragment = false)
    {
        DrawCommand draw = Draw(scene, instance, defaults, info, fragment);
        uint[] addrs = fragment ? draw.FragmentUniformAddrs : draw.VertexUniformAddrs;
        addrs[1] = view;
        addrs[2] = palette;
        return draw;
    }

    /// <summary>Two draws of one scene with the same program, palette and default buffer, but each with its own instance
    /// buffer in a split slot (two detail levels of one model): the second draw reads the first one's block and still
    /// needs the bytes of its split slots, which lie outside the block. Failed before: the second draw's split slots were
    /// left without data, so its vertices all fell on one point.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReusedBlockKeepsEachDrawsSplitSlots(bool fragment, bool worker)
    {
        Run(() =>
        {
            ShaderGenerator.SplitUniformSlots = true;
            GxmProgramInfo info = SplitInfo();
            uint firstInstance = Buffer(0xD1), secondInstance = Buffer(0xD2), view = Buffer(0xD3), palette = Buffer(0xD4), defaults = Buffer(0xD5);
            SceneGate scene = worker ? EndedScene() : new SceneGate();
            uint[] instances = [firstInstance, secondInstance];
            List<DrawCommand> draws = [];
            foreach (uint instance in instances)
            {
                draws.Add(SplitDraw(scene, info, instance, view, palette, defaults, fragment));
            }

            if (worker)
            {
                draws.ForEach(Gxm.CopyLateUniforms);
            }
            else
            {
                Gxm.CopyHeldUniforms(draws);
            }

            Assert.NotNull(fragment ? draws[1].ReusedFragmentBlock : draws[1].ReusedVertexBlock);
            int stage = fragment ? 2 : 0;
            for (int i = 0; i < draws.Count; i++)
            {
                Assert.Equal(Block(palette, defaults), (fragment ? draws[i].FragmentUniformSpan : draws[i].VertexUniformSpan).ToArray());
                Assert.Equal(GuestMemory.ReadSpan(instances[i], PaletteBytes).ToArray(), draws[i].SplitSpan(stage).ToArray());
                Assert.Equal(GuestMemory.ReadSpan(view, PaletteBytes).ToArray(), draws[i].SplitSpan(stage + 1).ToArray());
            }

            Release(draws);
        });
    }

    /// <summary>The gain stays: two draws that bind the same buffers make one copy of each, split or not.</summary>
    [Fact]
    public void EqualSplitSlotsOfAnEndedSceneAreOneCopy()
    {
        Run(() =>
        {
            ShaderGenerator.SplitUniformSlots = true;
            GxmProgramInfo info = SplitInfo();
            uint instance = Buffer(0xE1), view = Buffer(0xE2), palette = Buffer(0xE3), defaults = Buffer(0xE4);
            SceneGate scene = EndedScene();
            List<DrawCommand> draws = [.. Enumerable.Range(0, Draws).Select(_ => SplitDraw(scene, info, instance, view, palette, defaults))];
            Assert.Equal(3L * PaletteBytes, Copied(() => draws.ForEach(Gxm.CopyLateUniforms)));
            foreach (DrawCommand draw in draws)
            {
                Assert.Same(draws[0].SplitChunks[0], draw.SplitChunks[0]);
                Assert.Equal(draws[0].SplitOffsets[0], draw.SplitOffsets[0]);
                Assert.Equal(GuestMemory.ReadSpan(instance, PaletteBytes).ToArray(), draw.SplitSpan(0).ToArray());
            }

            Release(draws);
        });
    }

    /// <summary>Only the block changes (another palette): its bytes are copied, the split slots stay shared.</summary>
    [Fact]
    public void AnotherPaletteWithEqualSplitSlotsCopiesOnlyThePalette()
    {
        Run(() =>
        {
            ShaderGenerator.SplitUniformSlots = true;
            GxmProgramInfo info = SplitInfo();
            uint instance = Buffer(0xE5), view = Buffer(0xE6), palette = Buffer(0xE7), other = Buffer(0xE8), defaults = Buffer(0xE9);
            SceneGate scene = EndedScene();
            DrawCommand first = SplitDraw(scene, info, instance, view, palette, defaults), second = SplitDraw(scene, info, instance, view, other, defaults);
            Gxm.CopyLateUniforms(first);
            Assert.Equal(PaletteBytes, Copied(() => Gxm.CopyLateUniforms(second)));
            Assert.Null(second.ReusedVertexBlock);
            Assert.Equal(Block(other, defaults), second.VertexUniformSpan.ToArray());
            Assert.Same(first.SplitChunks[0], second.SplitChunks[0]);
            Release(first, second);
        });
    }

    /// <summary>A split slot without a buffer reads zeros, also when the draw reuses the block.</summary>
    [Fact]
    public void SplitSlotWithoutABufferReadsZeros()
    {
        Run(() =>
        {
            ShaderGenerator.SplitUniformSlots = true;
            GxmProgramInfo info = SplitInfo();
            uint instance = Buffer(0xEA), view = Buffer(0xEB), palette = Buffer(0xEC), defaults = Buffer(0xED);
            SceneGate scene = EndedScene();
            DrawCommand first = SplitDraw(scene, info, instance, view, palette, defaults), second = SplitDraw(scene, info, 0, view, palette, defaults);
            Gxm.CopyLateUniforms(first);
            Gxm.CopyLateUniforms(second);
            Assert.NotNull(second.ReusedVertexBlock);
            Assert.Equal(new byte[PaletteBytes], second.SplitSpan(0).ToArray());
            Release(first, second);
        });
    }

    /// <summary>A scene still open shares nothing: a split buffer rewritten between two copies is copied again.</summary>
    [Fact]
    public void SplitSlotOfAnOpenSceneIsCopiedForEachDraw()
    {
        Run(() =>
        {
            ShaderGenerator.SplitUniformSlots = true;
            GxmProgramInfo info = SplitInfo();
            uint instance = Buffer(0xEE), view = Buffer(0xEF), palette = Buffer(0xF1), defaults = Buffer(0xF2);
            var scene = new SceneGate();
            DrawCommand first = SplitDraw(scene, info, instance, view, palette, defaults), second = SplitDraw(scene, info, instance, view, palette, defaults);
            byte[] before = GuestMemory.ReadSpan(instance, PaletteBytes).ToArray();
            Gxm.CopyLateUniforms(first);
            Fill(instance, 0xF3);
            Gxm.CopyLateUniforms(second);
            Assert.Equal(before, first.SplitSpan(0).ToArray());
            Assert.Equal(GuestMemory.ReadSpan(instance, PaletteBytes).ToArray(), second.SplitSpan(0).ToArray());
            Release(first, second);
        });
    }

    /// <summary>F8 / last.log: a draw whose split slot was left without data is counted, a complete one is not.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReportCountsDrawsWithoutTheirSplitSlots(bool fragment)
    {
        Run(() =>
        {
            ShaderGenerator.SplitUniformSlots = true;
            uint instance = Buffer(0xF4), view = Buffer(0xF5), palette = Buffer(0xF6), defaults = Buffer(0xF7);
            DrawCommand draw = SplitDraw(EndedScene(), SplitInfo(), instance, view, palette, defaults, fragment);
            long before = DrawCopyStats.MissingSplits;
            DrawCopyStats.CountMissingSplits(draw); // nothing copied yet
            Assert.Equal(before + 1, DrawCopyStats.MissingSplits);
            Gxm.CopyLateUniforms(draw);
            Assert.Equal(before + 1, DrawCopyStats.MissingSplits);
            Assert.EndsWith($"left without data since the start: {before + 1} (0 expected)", DrawCopyStats.Line(0), StringComparison.Ordinal);
            Release(draw);
        });
    }

    [Fact]
    public void ReuseIsOnOnEverySystem()
    {
        Assert.True(Gxm.UbReuse);
    }
}
