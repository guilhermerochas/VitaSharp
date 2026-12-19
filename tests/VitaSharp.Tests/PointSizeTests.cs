using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// Point sprites above native resolution: a vertex program that writes the point size scales it by the internal
/// resolution (rinfo.res_multiplier) in its ScaledPointSize variant, which has a cache key of its own; every other
/// program keeps its shader and its key (no shader cache is invalidated).
/// </summary>
[Collection("guest")]
public class PointSizeTests
{
    // the vertex program of MaliDeviceTests, with the varyings block moved to 0xA0 so its vertex outputs can be set
    private static GxpProgram Program(bool pointSize)
    {
        ulong[] code = [0x6081000460600003, 0x50C9000A20200180];
        byte[] d = new byte[0x100 + code.Length * 8];
        void W32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        W32(0x2C, 0xA0 - 0x2C); // varyings offset (relative to the field)
        if (pointSize)
        {
            W32(0xA0 + 16, 0x100); // vertex outputs 1: point size
        }

        W32(0x3C, (uint)code.Length);
        W32(0x40, 0x100 - 0x40);
        for (int i = 0; i < code.Length; i++)
        {
            W32(0x100 + i * 8, (uint)code[i]);
            W32(0x104 + i * 8, (uint)(code[i] >> 32));
        }
        return new GxpProgram(d, 0x81000000);
    }

    /// <summary>What the vertex shader writes to its point size.</summary>
    private static string[] PointSizes(GxpProgram p, bool scaled) =>
        SpirvModules.Read(p, new ShaderHints([], [], 0x00000000, ScaledPointSize: scaled)).ValuesOf(nameof(ShaderBuiltIn.PointSize));

    [Fact]
    public void PointSizeFollowsTheInternalResolution()
    {
        GxpProgram p = Program(pointSize: true);
        Assert.True(p.WritesPointSize);
        // the variant without the hint (recipes recorded before it) still translates as before
        string size = Assert.Single(PointSizes(p, scaled: false));
        Assert.StartsWith("o[", size, StringComparison.Ordinal);
        Assert.Equal([$"FMul({size}, rinfo[{(int)RenderInfoField.ResMultiplier}])"], PointSizes(p, scaled: true));
    }

    [Fact]
    public void ProgramsWithoutPointSizeAreUnchanged()
    {
        GxpProgram p = Program(pointSize: false);
        Assert.False(p.WritesPointSize);
        Assert.Empty(PointSizes(p, scaled: false));
        Assert.Empty(PointSizes(p, scaled: true));
    }
}
