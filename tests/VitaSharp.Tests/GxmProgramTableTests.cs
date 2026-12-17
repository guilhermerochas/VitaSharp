using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>What a draw with precomputed states reads and copies: its programs come from <see cref="GxmProgramTable{T}"/>
/// without the dictionary, and its bindings are the ones in the state's memory at this draw.</summary>
[Collection("guest")]
public sealed class GxmProgramTableTests(GuestMemoryFixture fixture)
{
    private const uint Handle = 0x8120_0040;

    private static GxmFragmentProgram Program(uint handle) => new() { Handle = handle, Info = null!, IsMaskUpdate = true };

    /// <summary>A context with guest memory of its own, no precomputed state set.</summary>
    private GxmContext Context()
    {
        uint memory = fixture.Memory.Alloc(0x1000, "context");
        GuestMemory.Fill(memory, 0, 0x1000);
        return new GxmContext { Handle = memory };
    }

    /// <summary>Another handle whose program takes the same place in the array.</summary>
    private static uint SameSlot(uint handle)
    {
        uint other = handle + 16;
        while (GxmProgramTable<GxmFragmentProgram>.SlotIndex(other) != GxmProgramTable<GxmFragmentProgram>.SlotIndex(handle))
        {
            other += 16;
        }

        return other;
    }

    /// <summary>Fails without the change: each of the lookups went through the dictionary.</summary>
    [Fact]
    public void ALiveProgramIsFoundWithoutTheDictionary()
    {
        var table = new GxmProgramTable<GxmFragmentProgram>();
        GxmFragmentProgram program = Program(Handle);
        table[Handle] = program;
        for (int draw = 0; draw < 100; draw++)
        {
            Assert.Same(program, table.GetValueOrDefault(Handle));
        }

        Assert.Equal(0, table.DictionaryLookups);
    }

    [Fact]
    public void ProgramsOfOneSlotAreBothFound()
    {
        var table = new GxmProgramTable<GxmFragmentProgram>();
        uint otherHandle = SameSlot(Handle);
        GxmFragmentProgram first = Program(Handle);
        GxmFragmentProgram second = Program(otherHandle);
        table[Handle] = first;
        table[otherHandle] = second;
        Assert.Same(first, table.GetValueOrDefault(Handle));
        Assert.Same(second, table.GetValueOrDefault(otherHandle));
        Assert.Equal(1, table.DictionaryLookups);
        Assert.True(table.TryRemove(Handle, out _)); // not the one in the array
        Assert.Null(table.GetValueOrDefault(Handle));
        Assert.Same(second, table.GetValueOrDefault(otherHandle));
    }

    /// <summary>A released program is gone at once, its handle gives the next program made there, and a save state load
    /// (Clear, then the saved programs) leaves none of the earlier ones.</summary>
    [Fact]
    public void AReleasedOrReplacedProgramIsNeverReturned()
    {
        var table = new GxmProgramTable<GxmFragmentProgram>();
        table[Handle] = Program(Handle);
        Assert.True(table.TryRemove(Handle, out _));
        Assert.Null(table.GetValueOrDefault(Handle));
        GxmFragmentProgram next = Program(Handle);
        table[Handle] = next;
        Assert.Same(next, table.GetValueOrDefault(Handle));
        GxmFragmentProgram replaced = Program(Handle);
        table[Handle] = replaced;
        Assert.Same(replaced, table.GetValueOrDefault(Handle));
        table.Clear();
        Assert.Null(table.GetValueOrDefault(Handle));
        Assert.Null(table.GetValueOrDefault(0));
    }

    /// <summary>Neighbour: sceGxmDraw without a state takes the context's bindings as they are
    /// (sceGxmDrawPrecomputed: GxmGuestBindingsTests).</summary>
    [Fact]
    public void WithoutAStateTheContextsOwnArraysAreUsed()
    {
        GxmContext context = Context();
        Gxm.ImmediateDrawState(context, out uint[] vertexBuffers, out uint[] fragmentBuffers, out GxmTextureDesc[] vertexTextures, out GxmTextureDesc[] fragmentTextures);
        Assert.Same(context.VertexUniformBuffers, vertexBuffers);
        Assert.Same(context.FragmentUniformBuffers, fragmentBuffers);
        Assert.Same(context.VertexTextures, vertexTextures);
        Assert.Same(context.FragmentTextures, fragmentTextures);
    }

    /// <summary>The state's memory is read at every draw: entries rewritten between two draws, a texture set, counts changed
    /// (the memory freed and used for another state), and what the state lacks comes from the context as it is now.</summary>
    [Fact]
    public void TheStateIsReadAtEveryDraw()
    {
        uint state = fixture.Memory.Alloc(0x20, "state");
        uint extra = fixture.Memory.Alloc(0x200, "extra");
        GuestMemory.Fill(state, 0, 0x20);
        GuestMemory.Fill(extra, 0, 0x200);
        GuestMemory.W32(state + 4, extra);
        GuestMemory.Write(state + 8, (ushort)2);
        GuestMemory.Write(state + 10, (ushort)3);
        GuestMemory.W32(state + 12, extra + 0x100);
        GuestMemory.W32(extra + 0x100, 0x1111);
        GxmContext context = Context();
        context.PrecomputedFragmentState = state;
        context.FragmentUniformBuffers[3] = 0x3333;
        context.FragmentTextures[2] = new GxmTextureDesc(7, 7, 7, 7);

        Gxm.ImmediateDrawState(context, out _, out uint[] buffers, out _, out GxmTextureDesc[] textures);
        Assert.Equal(0x1111u, buffers[0]);
        Assert.Equal(0x3333u, buffers[3]);
        Assert.Equal(new GxmTextureDesc(7, 7, 7, 7), textures[2]);

        GuestMemory.W32(extra + 0x100, 0x2222);
        GuestMemory.W32(extra + 16, 9); // the second texture's first word
        context.FragmentUniformBuffers[3] = 0x4444;
        Gxm.ImmediateDrawState(context, out _, out buffers, out _, out textures);
        Assert.Equal(0x2222u, buffers[0]);
        Assert.Equal(0x4444u, buffers[3]);
        Assert.Equal(new GxmTextureDesc(9, 0, 0, 0), textures[1]);

        GuestMemory.Write(state + 8, (ushort)200); // more than there are: cut, as before
        GuestMemory.Write(state + 10, (ushort)200);
        Gxm.ImmediateDrawState(context, out _, out buffers, out _, out textures);
        Assert.Equal(0u, buffers[3]);
        Assert.Equal(default, textures[2]);
        Assert.Equal(0x4444u, context.FragmentUniformBuffers[3]); // the context keeps its own
    }
}
