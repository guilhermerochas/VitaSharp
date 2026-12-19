using System.Numerics;
using System.Text;

namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// The USSE global registers: the special bank with bit 0x40 set (G0-G45), which the hardware fills per task, per
/// instance or per pixel. The numbers and names are the SGX543's (Imagination's SGX DDK, hwdefs
/// sgxusespecialbankdefs.h: EURASIA_USE_SPECIAL_BANK_*). G0-G15 are general globals the driver's own programs use; a
/// GXP fragment program reads G16 (BFCONTROL, the facing: UsseTranslator.Core) and the pixel position.
/// <para>The pixel-position values are INFERRED, not documented: the register names come from the SDK header, and the
/// layout from the one shader known to read them, Killzone Mercenary's luminance pass (fs 5BE0257525072B57), which
/// stores each pixel's four words at (TILEXY.y * 16 + G24) * stride + TILEXY.x * 16 + G23 of its buffers. So: G43
/// (TILEXY) is taken as the tile, its X in bits 0-7 and its Y in bits 8-15, in 16-pixel units, and G23 (QUADRANTX) /
/// G24 (TILEY) as the pixel's X / Y inside that 16x16 tile. Not checked on a real Vita (no test shader there; the
/// in-game result is the check). The others have no value here and read 0 (with a warning naming them).</para>
/// </summary>
public static class GlobalRegisters
{
    public const int BackFaceControl = 16;
    public const int QuadrantX = 23;
    public const int TileY = 24;
    public const int TileXY = 43;

    /// <summary>The pixel tile size of <see cref="TileXY"/> (and the range of <see cref="QuadrantX"/>/<see cref="TileY"/>).</summary>
    public const int TileSize = 16;

    /// <summary>The pixel in guest (unscaled) coordinates, from the host fragment position: above native scale several
    /// fragments have the same one, below it (0.75x) some guest pixels have no fragment.</summary>
    private const string Pixel = "uvec2(gl_FragCoord.xy / rinfo.res_multiplier)";

    private static readonly string[] s_names =
    [
        "G0", "G1", "G2", "G3", "G4", "G5", "G6", "G7", "G8", "G9", "G10", "G11", "G12", "G13", "G14", "G15",
        "BFCONTROL", "PIPENUMBER", "OUTPUTBASE", "SEQUENCENUMBER", "INSTANCEVALIDMASK", "TASKID", "SLOTNUMBER",
        "QUADRANTX", "TILEY", "INSTNRINSLOT", "MOEITERATIONNR", "TASKQUEUEDATA0", "TASKQUEUEDATA1", "TASKQUEUEDATA2",
        "TASKQUEUEDATA3", "TASKQUEUEDATA4", "TASKQUEUEDATA5", "TASKQUEUEDATA6", "TASKTYPE", "RESERVED35", "EDGEMASK0",
        "EDGEMASK1", "EDGEMASK2", "EDGEMASK3", "INSTNRINTASK", "SECCATTRSIZE", "BATCHNUMBER", "TILEXY", "G44",
        "CORENUMBER",
    ];

    /// <summary>The SGX543 name of global register <paramref name="number"/>.</summary>
    public static string Name(int number) => number >= 0 && number < s_names.Length ? s_names[number] : $"G{number}";

    /// <summary>The GLSL (uint) of a pixel-position register in a fragment program, or null for the other registers.</summary>
    public static string? PixelPositionValue(int number) => number switch
    {
        QuadrantX => $"({Pixel}.x & {TileSize - 1}u)",
        TileY => $"({Pixel}.y & {TileSize - 1}u)",
        TileXY => $"(({Pixel}.x / {TileSize}u) & 0xFFu | (({Pixel}.y / {TileSize}u) & 0xFFu) << 8)",
        _ => null,
    };

    /// <summary>The same value with its operations, or null for the other registers.</summary>
    internal static Val? PixelPosition(IShaderEmitter emitter, int number)
    {
        if (PixelPositionValue(number) is not { } glsl)
        {
            return null;
        }

        Val position = emitter.Swizzle(emitter.BuiltIn(ShaderBuiltIn.FragCoord), "xy");
        Val scale = emitter.Splat(emitter.RenderInfo(RenderInfoField.ResMultiplier), 2);
        Val pixel = emitter.Convert(emitter.Apply(ShaderOp.Divide, 'f', 2, position, scale), 'u');
        Val value = number switch
        {
            QuadrantX => InTile(0),
            TileY => InTile(1),
            _ => Apply(ShaderOp.Or, Tile(0), Apply(ShaderOp.ShiftLeft, Tile(1), Number(8))),
        };
        return value.As(glsl);

        Val Number(uint number) => emitter.Constant($"{number}u", 'u', number);
        Val Apply(ShaderOp op, Val left, Val right) => emitter.Apply(op, 'u', 1, left, right);
        Val InTile(int axis) => Apply(ShaderOp.And, emitter.Component(pixel, axis), Number(TileSize - 1));
        Val Tile(int axis) => Apply(ShaderOp.And, Apply(ShaderOp.ShiftRight, emitter.Component(pixel, axis), Number((uint)BitOperations.Log2(TileSize))), Number(0xFF));
    }

    /// <summary>Where each register of <paramref name="numbers"/> comes from in the generated shader, for the log/F8
    /// line: "G23 QUADRANTX = pixel x in the 16-pixel tile, G5 G5 = 0 (no value)".</summary>
    public static string Describe(IEnumerable<int> numbers, bool pixelPositions)
    {
        var text = new StringBuilder();
        foreach (int number in numbers)
        {
            if (text.Length > 0)
            {
                text.Append(", ");
            }

            text.Append('G').Append(number).Append(' ').Append(Name(number)).Append(" = ");
            text.Append(Source(number, pixelPositions));
        }

        return text.ToString();
    }

    /// <summary><see cref="Describe(IEnumerable{int}, bool)"/> of a generated shader, with the pixel-position option
    /// it was translated with.</summary>
    public static string Describe(GeneratedShader shader) =>
        Describe(shader.GlobalRegistersRead, (shader.OptionValues & ShaderOptions.PixelPositionRegisters) != 0);

    private static string Source(int number, bool pixelPositions)
    {
        if (number == BackFaceControl)
        {
            return "facing of the primitive";
        }

        if (!pixelPositions || PixelPositionValue(number) == null)
        {
            return "0 (no value)";
        }

        return number switch
        {
            QuadrantX => "pixel x in the 16-pixel tile",
            TileY => "pixel y in the 16-pixel tile",
            _ => "tile x | tile y << 8",
        };
    }
}
