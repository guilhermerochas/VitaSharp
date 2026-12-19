using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// The GLSL the translator writes, guarded byte for byte while its text output moves behind <c>IShaderEmitter</c>: one
/// hash per group of synthetic programs, so a failure names the instruction group that changed. The groups are the
/// programs of <see cref="ShaderFuzzTests"/> by opcode, longer programs of several instructions (a value read after it
/// was written), the cases of <see cref="ShaderGeneratorVersionTests"/> and all of them again under the device options
/// that change the text. <see cref="ShaderGeneratorVersionTests"/> asks for a version bump when the GLSL changes; this
/// test says where.
/// </summary>
[Collection("guest")]
public sealed class ShaderGlslSnapshotTests
{
    private static readonly Dictionary<string, string> s_recorded = new(StringComparer.Ordinal)
    {
        ["opcode 00"] = "C50BEE9210214C1A",
        ["opcode 01"] = "5679CF14E78F1873",
        ["opcode 02"] = "B21A775D8516A370",
        ["opcode 03"] = "A693DBB1D343435A",
        ["opcode 04"] = "EB3D724DAD819C5D",
        ["opcode 05"] = "D6B270A5D9560828",
        ["opcode 06"] = "B988EBEAA8292B94",
        ["opcode 07"] = "EDAB0E1EEB794557",
        ["opcode 08"] = "80CD897D54D49A88",
        ["opcode 09"] = "93C46EE6450C97FB",
        ["opcode 10"] = "7332EB8D817CDFDC",
        ["opcode 11"] = "65D92CE9EC0C380F",
        ["opcode 12"] = "9CE7096640A637EF",
        ["opcode 13"] = "8D5D577078A08F20",
        ["opcode 14"] = "36B150FD29E6AAE6",
        ["opcode 15"] = "EE08A6F99821DAC6",
        ["opcode 16"] = "1B6806CB0CEED0D2",
        ["opcode 17"] = "FEBCE85615536036",
        ["opcode 18"] = "CE6CBEA2F4DF94BD",
        ["opcode 19"] = "8013C270D06A4F78",
        ["opcode 20"] = "8F40DA22C348AF28",
        ["opcode 21"] = "5C2ADF33998C65D0",
        ["opcode 22"] = "C799D8C9F5CAE5F6",
        ["opcode 23"] = "B335C97AC4E98EAD",
        ["opcode 24"] = "E5FD5A8CEFF779B6",
        ["opcode 25"] = "AA5F00DE2D755F98",
        ["opcode 26"] = "65BA2A71A8AF15C8",
        ["opcode 27"] = "44E3D3A2D00C269E",
        ["opcode 28"] = "B0BF7D56E89C7B66",
        ["opcode 29"] = "D9B5A258309D89AD",
        ["opcode 30"] = "37D2AF8EDA5D79DD",
        ["opcode 31"] = "DA9FE85FE095ED1D",
        ["memory and index registers"] = "45A25528C2070BF5",
        ["memory and index registers, phone options"] = "5EA3928A18F9C226",
        ["memory and index registers, switch helpers"] = "F5ED3DC3FB32166C",
        ["phone options"] = "13BE352B8258F40E",
        ["pixel reads and colour outputs"] = "2E8FBE1C73E5D685",
        ["program inputs"] = "6B74200BFA380978",
        ["program inputs options"] = "4F69E1CB5EAB47AC",
        ["sequences"] = "02EFA812234A6E88",
        ["switch helpers"] = "289CD94E20526170",
        ["texture reads"] = "AB5A6D28C45631A3",
        ["version cases"] = "1D15F418A1DED0C0",
    };

    internal static GxpProgram CodeProgram(ulong[] code, bool fragment)
    {
        byte[] data = new byte[0x100 + code.Length * 8];
        if (fragment)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x14), GxpProgram.FlagFragment);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x3C), (uint)code.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x40), 0x100 - 0x40);
        for (int i = 0; i < code.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x100 + i * 8), code[i]);
        }

        return new GxpProgram(data, 0x81000000);
    }

    /// <summary>Programs of eight random instructions without predicates (the predicate field, bits 56-58, is 0).</summary>
    private static IEnumerable<(string Group, GxpProgram Program, ShaderHints Hints)> Sequences()
    {
        var random = new Random(20261217);
        for (int n = 0; n < 200; n++)
        {
            ulong[] code = new ulong[8];
            for (int i = 0; i < code.Length; i++)
            {
                ulong low = (ulong)(uint)random.Next() | ((ulong)(uint)random.Next(1 << 24) << 32);
                code[i] = ((ulong)random.Next(1, 18) << 59) | low;
            }

            yield return ("sequences", CodeProgram(code, fragment: (n & 1) != 0), new ShaderHints([], [], 0, false, 0));
        }
    }

    private static IEnumerable<(string Group, GxpProgram Program, ShaderHints Hints)> Programs()
    {
        foreach ((string _, ulong word, bool fragment, string? _, Exception? _) in ShaderFuzzTests.Programs())
        {
            ulong[] code = fragment ? [word] : [word, 0x6081000460600003, 0x50C9000A20200180];
            yield return ($"opcode {word >> 59:D2}", CodeProgram(code, fragment), new ShaderHints([], [], 0, false, 0));
        }

        foreach ((string Group, GxpProgram Program, ShaderHints Hints) sequence in Sequences())
        {
            yield return sequence;
        }

        foreach ((GxpProgram program, ShaderHints hints) in TextureReadPrograms.All())
        {
            yield return ("texture reads", program, hints);
        }

        foreach (PixelAccessPrograms.PixelCase pixel in PixelAccessPrograms.Cases())
        {
            yield return ("pixel reads and colour outputs", new GxpProgram(pixel.Gxp, 0x81000000), pixel.Hints);
        }

        foreach ((string _, GxpProgram program, ShaderHints hints) in ShaderGeneratorVersionTests.Cases())
        {
            yield return ("version cases", program, hints);
        }

        foreach (SpirvDirectParityTests.VertexAttribute attribute in SpirvDirectParityTests.s_drawnAttributes.Concat(SpirvDirectParityTests.AllAttributes()))
        {
            yield return ("program inputs", new GxpProgram(attribute.Program(), 0x81000000), attribute.Hints());
        }

        foreach (byte[] fragment in new[] { SpirvDirectParityTests.PointerFragmentGxp(), SpirvDirectParityTests.PointCoordinateGxp() })
        {
            yield return ("program inputs", new GxpProgram(fragment, 0x81000000), new ShaderHints([], [], 0, false, 0));
        }
    }

    private static string Translate(GxpProgram program, ShaderHints hints, in ShaderGenerator.DeviceOptions options)
    {
        try
        {
            GeneratedShader shader = ShaderGenerator.Generate(program, hints, options);
            return shader.Glsl.ReplaceLineEndings("\n") + string.Join('|', shader.Warnings) + $"|{shader.OptionsRead:X}";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return "throws " + e.GetType().Name;
        }
    }

    private static Dictionary<string, string> Hashes()
    {
        ShaderGenerator.DeviceOptions plain = new(true, false, ShaderGenerator.FarPlaneClip.ClipDistance, true, true, false, false, false, false);
        ShaderGenerator.DeviceOptions switches = plain with { LowerDynamicIndexing = true, FarPlane = ShaderGenerator.FarPlaneClip.Discard };
        ShaderGenerator.DeviceOptions phone = new(false, false, ShaderGenerator.FarPlaneClip.Hardware, false, false, true, true, true, true);
        var hashes = new Dictionary<string, XxHash64>(StringComparer.Ordinal);
        void Add(string group, string text)
        {
            if (!hashes.TryGetValue(group, out XxHash64? hash))
            {
                hash = new XxHash64();
                hashes.Add(group, hash);
            }

            hash.Append(Encoding.UTF8.GetBytes(text));
        }

        foreach ((string group, GxpProgram program, ShaderHints hints) in Programs())
        {
            Add(group, Translate(program, hints, plain));
            if (group is not ("texture reads" or "pixel reads and colour outputs" or "program inputs")) // recorded after these: their hashes stay
            {
                Add("switch helpers", Translate(program, hints, switches));
                Add("phone options", Translate(program, hints, phone));
            }
            else if (group == "program inputs")
            {
                Add("program inputs options", Translate(program, hints, switches));
                Add("program inputs options", Translate(program, hints, phone));
            }
            else if (group != "texture reads")
            {
                Add(group, Translate(program, hints, switches));
                Add(group, Translate(program, hints, phone));
            }
        }

        // the programs of SpirvDirectParityTests' memory loads, stores and index registers, in groups of their own
        foreach (byte[] gxp in SpirvDirectParityTests.s_memoryPrograms.Values)
        {
            GxpProgram program = new(gxp, 0x81000000);
            ShaderHints hints = new([], [], 0, false, 0);
            Add("memory and index registers", Translate(program, hints, plain));
            Add("memory and index registers, switch helpers", Translate(program, hints, switches));
            Add("memory and index registers, phone options", Translate(program, hints, phone));
        }

        return hashes.ToDictionary(e => e.Key, e => e.Value.GetCurrentHashAsUInt64().ToString("X16"));
    }

    [Fact]
    public void TheGlslOfEverySyntheticProgramIsUnchanged()
    {
        Assert.False(ShaderGenerator.DebugOverridesActive, "VITASHARP_DEBUG_FS / debug overrides change the GLSL: run without them");
        Dictionary<string, string> hashes = Hashes();
        string[] changed = [.. hashes.Where(e => s_recorded.GetValueOrDefault(e.Key) != e.Value).Select(e => $"        [\"{e.Key}\"] = \"{e.Value}\",")];
        Assert.True(changed.Length == 0 && hashes.Count == s_recorded.Count, "the GLSL of these groups changed:\n" + string.Join('\n', changed));
    }
}
