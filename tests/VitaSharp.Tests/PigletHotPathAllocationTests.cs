using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// libScePiglet calls a GLES2 game makes for every draw allocate nothing: glUniform* (a params array and a closure per
/// call) and the blend state of each draw (LINQ over the blend colour and a new array of the factors). The calls go
/// through delegates bound to the HLE methods, so the test measures only them.
/// </summary>
[Collection("guest")]
public sealed class PigletHotPathAllocationTests(GuestMemoryFixture fx)
{
    private const int Calls = 200;
    private const uint GlFloatVec2 = 0x8B50, GlFloatVec4 = 0x8B52, GlSampler2D = 0x8B5E;
    private const uint GlNoError = 0, GlInvalidValue = 0x501, GlInvalidOperation = 0x502;

    private static T Bind<T>(Piglet piglet, string name)
        where T : Delegate =>
        typeof(Piglet).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.CreateDelegate<T>(piglet);

    /// <summary>A linked program with a vec2, a sampler and a vec4[4] (locations 0, 1 << 16, 2 << 16), current in the
    /// calling thread's context: the uniform setters need no shader compiler.</summary>
    private static (PgContext Context, PgProgram Program) CurrentProgram(PigletHarness h)
    {
        h.MakeCurrentPbuffer(16, 16);
        PgContext context = h.Piglet.CurrentContext!;
        var program = new PgProgram(0x7000) { Linked = true };
        program.Uniforms.Add(new PgUniform("uOffset", GlFloatVec2, 1, 2));
        program.Uniforms.Add(new PgUniform("uTex", GlSampler2D, 1, 1));
        program.Uniforms.Add(new PgUniform("uTint", GlFloatVec4, 4, 4));
        context.Program = program;
        return (context, program);
    }

    [Fact]
    public void UniformSettersAllocateNothingAndKeepTheGlContract()
    {
        using var h = new PigletHarness(fx, false);
        h.Run(() =>
        {
            (PgContext context, PgProgram program) = CurrentProgram(h);
            Action<int, float, float> uniform2f = Bind<Action<int, float, float>>(h.Piglet, "glUniform2f");
            Action<int, int> uniform1i = Bind<Action<int, int>>(h.Piglet, "glUniform1i");
            Action<int, float> uniform1f = Bind<Action<int, float>>(h.Piglet, "glUniform1f");
            Action<int, int, uint> uniform4fv = Bind<Action<int, int, uint>>(h.Piglet, "glUniform4fv");
            Action<int, int, uint> uniform1iv = Bind<Action<int, int, uint>>(h.Piglet, "glUniform1iv");
            uint values = h.Floats(1, 2, 3, 4, 5, 6, 7, 8);
            uint units = h.Ints(5);

            uniform2f(0, 0.25f, 0.5f);
            Assert.Equal([0.25f, 0.5f], program.Uniforms[0].Values);
            uniform1i(1 << 16, 3);
            Assert.Equal(3f, program.Uniforms[1].Values[0]);
            uniform1iv(1 << 16, 1, units);
            Assert.Equal(5f, program.Uniforms[1].Values[0]);
            // element 2 of uTint: two vec4 from there, the rest of the array untouched
            uniform4fv((2 << 16) | 2, 2, values);
            Assert.Equal([0f, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8], program.Uniforms[2].Values);
            Assert.Equal(GlNoError, context.Error);
            uniform1i(1 << 16, 99); // no such texture unit
            Assert.Equal(GlInvalidValue, context.Error);
            context.Error = GlNoError;
            uniform1f(1 << 16, 1f); // samplers take glUniform1i
            Assert.Equal(GlInvalidOperation, context.Error);
            context.Error = GlNoError;
            uniform1f(-1, 1f); // location -1 is ignored
            Assert.Equal(GlNoError, context.Error);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Calls; i++)
            {
                uniform2f(0, i, 1);
                uniform1i(1 << 16, i & 7);
                uniform4fv(2 << 16, 4, values);
                uniform1iv(1 << 16, 1, units);
            }

            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        });
    }

    [Fact]
    public void TheBlendStateOfADrawAllocatesNothing()
    {
        using var h = new PigletHarness(fx, false);
        h.Run(() =>
        {
            h.MakeCurrentPbuffer(16, 16);
            PgContext context = h.Piglet.CurrentContext!;
            Func<PgContext, bool[], bool, uint> blendInfo = Bind<Func<PgContext, bool[], bool, uint>>(h.Piglet, "BlendInfo");
            // a blend colour that is not white, without and with a constant factor (the warning path)
            context.BlendColor[0] = 0.5f;
            context.BlendSrcRgb = 0x302; // SRC_ALPHA
            context.BlendDstRgb = 0x303; // ONE_MINUS_SRC_ALPHA
            uint info = blendInfo(context, context.ColorMask, true);
            Assert.NotEqual(0u, info);
            Assert.Equal(0xFu, (uint)GuestMemory.Read<byte>(info)); // all channels
            Assert.Equal((byte)(4 | (5 << 4)), GuestMemory.Read<byte>(info + 2));
            context.BlendDstAlpha = 0x8002; // CONSTANT_COLOR
            blendInfo(context, context.ColorMask, true);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Calls; i++)
            {
                context.BlendDstAlpha = (i & 1) == 0 ? 0x8002u : 0u;
                blendInfo(context, context.ColorMask, true);
            }

            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        });
    }

    private const string DrawVs = "void main(float2 aPos : POSITION, float4 aColor : COLOR, uniform float4 uOffset,\n" +
        " out float4 oPos : POSITION, out float4 oColor : COLOR) { oPos = float4(aPos + uOffset.xy, 0.0f, 1.0f); oColor = aColor; }";
    private const string DrawFs = "float4 main(float4 vColor : COLOR, uniform float4 uTint) : COLOR { return vColor * uTint; }";

    /// <summary>The GXM work Piglet makes for each draw allocates nothing once the programs exist: the target it
    /// compares with the open scene's, the raster state (both stencil faces compared), the vertex and fragment programs
    /// it asks the shader patcher for again on every draw, the default uniform buffers and sceGxmDraw. Draws of
    /// glDrawArrays, glDrawElements and a line strip from client arrays, with the uniforms and the blend state changing
    /// between draws, into the pbuffer and then into a framebuffer object with a depth renderbuffer and the stencil test.
    /// Beginning and ending a scene (the commands sent to the GPU) is per scene, outside the measured draws.</summary>
    [PigletCompilerFact]
    public void TheGxmWorkOfADrawAllocatesNothing()
    {
        using var h = new PigletHarness(fx, true);
        h.Run(() =>
        {
            h.MakeCurrentPbuffer(64, 64);
            PgContext context = h.Piglet.CurrentContext!;
            uint program = h.Program(DrawVs, DrawFs, out string log);
            Assert.True(program != 0, log);
            h.Call("glUseProgram", program);
            int offset = h.I("glGetUniformLocation", program, "uOffset");
            int tint = h.I("glGetUniformLocation", program, "uTint");
            uint positions = h.Floats(-1, -1, 1, -1, -1, 1, 1, 1);
            uint colors = h.Ints(-1, -1, -1, -1);
            uint indices = h.Mem(12);
            ushort[] quad = [0, 1, 2, 2, 1, 3];
            for (int i = 0; i < quad.Length; i++)
            {
                GuestMemory.Write(indices + (uint)i * 2, quad[i]);
            }

            h.Call("glEnableVertexAttribArray", 0u);
            h.Call("glVertexAttribPointer", 0u, 2, 0x1406u, false, 0, positions); // FLOAT
            h.Call("glEnableVertexAttribArray", 1u);
            h.Call("glVertexAttribPointer", 1u, 4, 0x1401u, true, 0, colors); // UNSIGNED_BYTE
            Action<uint, int, int> drawArrays = Bind<Action<uint, int, int>>(h.Piglet, "glDrawArrays");
            Action<uint, int, uint, uint> drawElements = Bind<Action<uint, int, uint, uint>>(h.Piglet, "glDrawElements");
            Action<int, float, float, float, float> uniform4f = Bind<Action<int, float, float, float, float>>(h.Piglet, "glUniform4f");
            Action<uint> enable = Bind<Action<uint>>(h.Piglet, "glEnable");
            Action<uint> disable = Bind<Action<uint>>(h.Piglet, "glDisable");
            Action finish = Bind<Action>(h.Piglet, "glFinish");
            const uint Triangles = 4, TriangleStrip = 5, LineStrip = 3, UnsignedShort = 0x1403, Blend = 0xBE2;

            void Draws(int i)
            {
                uniform4f(offset, i & 1, 0, 0, 0);
                uniform4f(tint, 1, 1, 1, 1);
                drawArrays(TriangleStrip, 0, 4);
                enable(Blend);
                uniform4f(tint, 0.5f, 1, 1, 1);
                drawElements(Triangles, 6, UnsignedShort, indices);
                drawArrays(LineStrip, 0, 4);
                disable(Blend);
                drawArrays(Triangles, 1, 3);
            }

            // The arena is process-wide: what other tests left (or dropped, as Attach does) decides whether the draws of the
            // window find a free chunk or open a new 1 MiB one. Renting past a few chunks and releasing every slice leaves
            // free chunks on its stack, so the measured draws only recycle (what a game's earlier frames did).
            static void PrimeUniformArena()
            {
                const int Slice = UniformArena.ChunkSize / 4;
                var rented = new List<UniformChunk>();
                for (int i = 0; i < 16; i++)
                {
                    rented.Add(UniformArena.Rent(Slice, out _, clear: false));
                }

                foreach (UniformChunk chunk in rented)
                {
                    UniformArena.Release(chunk);
                }
            }

            long MeasuredDraws()
            {
                // a bigger scene first: it creates the programs and the patcher's cache entries, and the GPU queue's draw
                // commands, which go back to its pool once the GPU worker ran them (a game's earlier frames do the same; the
                // margin covers the last ones the worker is still putting back when glFinish returns)
                for (int i = 0; i < 2 * Calls; i++)
                {
                    Draws(i);
                }

                Assert.Equal(GlNoError, context.Error);
                finish();
                Draws(0);
                PrimeUniformArena();
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < Calls; i++)
                {
                    Draws(i);
                }

                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(GlNoError, context.Error);
                finish();
                return allocated;
            }

            Assert.Equal(0, MeasuredDraws());

            // a framebuffer object: colour texture, depth renderbuffer, depth and stencil tests on
            uint names = h.Mem(16);
            h.Call("glGenTextures", 1, names);
            uint colorTexture = GuestMemory.R32(names);
            h.Call("glBindTexture", 0xDE1u, colorTexture); // TEXTURE_2D
            h.Call("glTexImage2D", 0xDE1u, 0, 0x1908, 32, 32, 0, 0x1908u, 0x1401u, 0u); // RGBA, UNSIGNED_BYTE
            h.Call("glGenRenderbuffers", 1, names);
            uint depth = GuestMemory.R32(names);
            h.Call("glBindRenderbuffer", 0x8D41u, depth); // RENDERBUFFER
            h.Call("glRenderbufferStorage", 0x8D41u, 0x88F0u, 32, 32); // DEPTH24_STENCIL8
            h.Call("glGenFramebuffers", 1, names);
            h.Call("glBindFramebuffer", 0x8D40u, GuestMemory.R32(names)); // FRAMEBUFFER
            h.Call("glFramebufferTexture2D", 0x8D40u, 0x8CE0u, 0xDE1u, colorTexture, 0); // COLOR_ATTACHMENT0
            h.Call("glFramebufferRenderbuffer", 0x8D40u, 0x8D00u, 0x8D41u, depth); // DEPTH_ATTACHMENT
            h.Call("glFramebufferRenderbuffer", 0x8D40u, 0x8D20u, 0x8D41u, depth); // STENCIL_ATTACHMENT
            Assert.Equal(0x8CD5u, h.U("glCheckFramebufferStatus", 0x8D40u)); // FRAMEBUFFER_COMPLETE
            h.Call("glViewport", 0, 0, 32, 32);
            h.Call("glEnable", 0xB71u); // DEPTH_TEST
            h.Call("glEnable", 0xB90u); // STENCIL_TEST
            h.Call("glStencilFuncSeparate", 0x405u, 0x207u, 1, 0xFFu); // BACK, ALWAYS: the faces differ (two-sided)
            Assert.Equal(GlNoError, context.Error);
            Assert.Equal(0, MeasuredDraws());
        });
    }
}
