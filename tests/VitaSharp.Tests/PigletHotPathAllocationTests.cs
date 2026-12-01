using System.Reflection;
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
}
