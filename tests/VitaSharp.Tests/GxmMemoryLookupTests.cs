using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The guest state a draw reads takes the thread's address space once, not once per word. <see cref="GuestMemory.Base"/>
/// is a thread-static lookup as soon as a second address space exists (the kernel process has one in every game), and on
/// Android a lookup is four calls: measured on the render thread of a game, 23% of its instructions were lookups, most
/// of them from these methods.
/// </summary>
[Collection("guest")]
public sealed class GxmMemoryLookupTests(GuestMemoryFixture fixture)
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const uint RangeSize = 0x20000;
    private const uint VertexState = 0x1000, VertexExtra = 0x1100, FragmentState = 0x1800, FragmentExtra = 0x1900;
    private const uint Textures = 2, Buffers = 15;

    /// <summary>The address space lookups a call to <paramref name="callee"/> makes.</summary>
    private static int LookupsOf(MethodBase callee)
    {
        if (callee.DeclaringType == typeof(GuestMemory))
        {
            return callee.Name is "get_Base" or "Ptr" or "Read" or "R32" or "Span" or "ReadSpan" ? 1 : 0;
        }

        if (callee.DeclaringType == typeof(GxmTextureDesc))
        {
            return callee.Name == nameof(GxmTextureDesc.Read) ? 4 : 0;
        }

        bool precomputed = callee.Name is "get_PrecomputedVertexState" or "get_PrecomputedFragmentState";
        return callee.DeclaringType == typeof(GxmContext) && precomputed ? 1 : 0;
    }

    /// <summary>The lookups in the code of a method (each call counted once, also inside a loop).</summary>
    private static int Lookups(MethodInfo method)
    {
        byte[] il = method.GetMethodBody()!.GetILAsByteArray()!;
        int lookups = 0;
        for (int i = 0; i + 5 <= il.Length; i++)
        {
            if (il[i] is not (0x28 or 0x6F)) // call, callvirt
            {
                continue;
            }

            int token = BitConverter.ToInt32(il, i + 1);
            if ((token >> 24) is not (0x06 or 0x0A or 0x2B)) // a method, a member reference, a generic method
            {
                continue;
            }

            try
            {
                lookups += LookupsOf(method.Module.ResolveMethod(token)!);
            }
            catch (ArgumentException)
            {
                // the bytes were an operand, not a call
            }
        }

        return lookups;
    }

    [Theory]
    [InlineData(typeof(GxmContext), "SyncGuestState", 1)]
    [InlineData(typeof(GxmContext), "SyncGuestBindings", 1)]
    [InlineData(typeof(GxmContext), "CopyWords", 0)]
    [InlineData(typeof(GxmContext), "ReadStencil", 0)]
    [InlineData(typeof(Gxm), "ReadStateArrays", 0)]
    [InlineData(typeof(Gxm), "ImmediateDrawState", 1)]
    [InlineData(typeof(Gxm), "sceGxmDrawPrecomputed", 1)]
    public void ADrawLooksItsAddressSpaceUpOnce(Type type, string name, int most)
    {
        int lookups = Lookups(type.GetMethod(name, Any)!);
        Assert.True(lookups <= most, $"{name} looks the thread's address space up {lookups} times (at most {most})");
    }

    /// <summary>The counter sees the lookups it is there for (a renamed accessor would make the test above pass).</summary>
    [Fact]
    public void TheCounterSeesTheAccessors()
    {
        Assert.Equal(1, Lookups(typeof(GxmContext).GetMethod("get_PrecomputedVertexState", Any)!));
        Assert.Equal(4, Lookups(typeof(GxmTextureDesc).GetMethod(nameof(GxmTextureDesc.Read), Any)!));
    }

    /// <summary>Two processes with a context at the same address: a draw of each reads its own memory.</summary>
    [Fact]
    public void EachProcessReadsItsOwnContext()
    {
        if (!fixture.Memory.SeparateSpaces)
        {
            return; // this host has one space for all
        }

        AddressSpace second = fixture.Memory.CreateSpace("gxm lookups");
        uint start = fixture.FreeUserRange(RangeSize);
        try
        {
            Assert.Equal(start, fixture.Memory.TryAllocAt(start, RangeSize, "first"));
            Fill(start, 0x10);
            using (AddressSpace.Use(second))
            {
                Assert.Equal(start, fixture.Memory.TryAllocAt(start, RangeSize, "second", exclusive: false));
                Fill(start, 0x20);
                Check(start, 0x20);
            }

            Check(start, 0x10);
        }
        finally
        {
            using (AddressSpace.Use(second))
            {
                fixture.Memory.Free(start);
            }

            fixture.Memory.Free(start);
            fixture.Memory.ReleaseSpace(second);
        }
    }

    /// <summary>A context and its precomputed states in guest memory, every value made from <paramref name="seed"/>.</summary>
    private static void Fill(uint start, uint seed)
    {
        for (uint offset = 0; offset < GxmContext.GuestBindingsSize; offset += 4)
        {
            GuestMemory.W32(start + offset, (seed << 16) + offset);
        }

        GuestMemory.W32(start + GxmContext.VertexProgramOffset, 0);
        GuestMemory.W32(start + GxmContext.FragmentProgramOffset, 0);
        GuestMemory.W32(start + GxmContext.PrecomputedVertexStateOffset, start + VertexState);
        GuestMemory.W32(start + GxmContext.PrecomputedFragmentStateOffset, start + FragmentState);
        (uint State, uint Extra)[] states = [(VertexState, VertexExtra), (FragmentState, FragmentExtra)];
        foreach ((uint state, uint extra) in states)
        {
            GuestMemory.W32(start + state + 4, start + extra);
            GuestMemory.Write(start + state + 8, (ushort)Textures);
            GuestMemory.Write(start + state + 10, (ushort)Buffers);
            GuestMemory.W32(start + state + 12, start + extra + Textures * 16);
            for (uint offset = 0; offset < Textures * 16 + Buffers * 4; offset += 4)
            {
                GuestMemory.W32(start + extra + offset, (seed << 16) + extra + offset);
            }
        }
    }

    private static void Check(uint start, uint seed)
    {
        uint Word(uint offset) => (seed << 16) + offset;
        GxmTextureDesc Texture(uint offset) => new(Word(offset), Word(offset + 4), Word(offset + 8), Word(offset + 12));

        var context = new GxmContext { Handle = start, GuestState = true, GuestBindings = true };
        context.SyncGuestState();
        Assert.Equal(Word(GxmContext.VisFrontIndexOffset), context.VisFrontIndex);
        Assert.Equal(Word(GxmContext.VisBackIndexOffset), context.VisBackIndex);
        Assert.Equal((byte)GuestMemory.R32(start + GxmContext.FrontStencilOffset), context.State.Front.Stencil.Func);
        Assert.Equal(GuestMemory.Read<byte>(start + GxmContext.BackStencilOffset + 6), context.State.Back.Stencil.Ref);
        Assert.Equal((int)Word(GxmContext.ClipOffset + 12), context.State.ClipMaxY);
        Assert.Equal(BitConverter.UInt32BitsToSingle(Word(GxmContext.ViewportOffset + 20)), context.State.VpScaleZ);
        Assert.Equal(Word(GxmContext.StreamsOffset + 15 * 4), context.Streams[15]);
        Assert.Equal(Word(GxmContext.VertexUniformBuffersOffset), context.VertexUniformBuffers[0]);
        Assert.Equal(Word(GxmContext.VertexUniformBuffersOffset + 13 * 4), context.VertexUniformBuffers[13]);
        Assert.Equal(0u, context.VertexUniformBuffers[14]); // the default buffer is not one of the bindings
        Assert.Equal(Word(GxmContext.FragmentUniformBuffersOffset), context.FragmentUniformBuffers[0]);
        Assert.Equal(Word(GxmContext.FragmentUniformBuffersOffset + 13 * 4), context.FragmentUniformBuffers[13]);
        Assert.Equal(0u, context.FragmentUniformBuffers[14]);
        Assert.Equal(Texture(GxmContext.FragmentTexturesOffset), context.FragmentTextures[0]);
        Assert.Equal(Texture(GxmContext.FragmentTexturesOffset + 15 * 16), context.FragmentTextures[15]);

        Gxm.ImmediateDrawState(context, out uint[] vertexBuffers, out uint[] fragmentBuffers, out GxmTextureDesc[] vertexTextures, out GxmTextureDesc[] fragmentTextures);
        Assert.Equal(Word(VertexExtra + Textures * 16), vertexBuffers[0]);
        Assert.Equal(Word(VertexExtra + Textures * 16 + 14 * 4), vertexBuffers[14]);
        Assert.Equal(Word(FragmentExtra + Textures * 16 + 14 * 4), fragmentBuffers[14]);
        Assert.Equal(Texture(VertexExtra + 16), vertexTextures[1]);
        Assert.Equal(Texture(FragmentExtra), fragmentTextures[0]);
        Assert.Equal(context.FragmentTextures[2], fragmentTextures[2]); // past the state's count: the context's own
    }
}
