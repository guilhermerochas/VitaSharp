using System.Text;
using System.Text.RegularExpressions;

namespace VitaSharp.Core.Gxm.Shader;

/// <summary>Information the shader translation depends on besides the program itself (part of the cache key).</summary>
/// <param name="FetchInputAttachment">programmable blending reads the colour attachment as a multisampled input
/// attachment (set 3 binding 2) instead of a copy of the target</param>
/// <param name="OutputRegisterFormat">the SceGxmOutputRegisterFormat the fragment program was created with
/// (sceGxmShaderPatcherCreateFragmentProgram), set for native-colour programs only (0 = DECLARED or not native
/// colour): the layout of the colour the program leaves in its output registers (see ShaderGenerator.OutputType)</param>
/// <param name="TileWord1">the scene keeps the second output register word of its pixels in an auxiliary R32_UINT
/// attachment (see <see cref="TileWord1Use"/>): the shader starts with o[0].y = that word (set 3 binding 3 input
/// attachment with <see cref="FetchInputAttachment"/>, else a copy: binding 4, binding 5 in multisampled scenes) and,
/// when it writes the word, outputs it at location 1</param>
/// <param name="FetchInputSingleSample">with <see cref="FetchInputAttachment"/>: the attachment is single-sampled (a
/// one-sample scene whose programmable-blending draw renders in a render pass, VulkanRenderer.SingleFetch.cs), read
/// as a plain subpassInput</param>
/// <param name="VaryingMask">vertex shaders: the varying locations (bits 1-13) the draw's fragment program reads
/// (<see cref="ShaderGenerator.FragmentVaryingMask"/>); only those are declared and written. 0 = all of them</param>
/// <param name="ScaledPointSize">vertex programs that write the point size (<see cref="GxpProgram.WritesPointSize"/>):
/// gl_PointSize is multiplied by the internal resolution (rinfo.res_multiplier), so point sprites keep their size on
/// screen above native. Its own key bit: only these programs get new cache entries (the shader caches of every other
/// program stay valid)</param>
/// <param name="FloatBitsOutput">fragment programs with a float colour on a surface of 32-bit float channels (F32,
/// F32F32): the colour goes out as its bits through the surface's integer view (<c>floatBitsToUint</c>,
/// <see cref="GeneratedShader.RawColorBits"/> 32), so a draw joins a rendering that raw-bit programs keep open on that
/// view instead of ending it (ShaderGenerator.FloatBitsOutputPossible)</param>
/// <param name="TexcoordRemap">vertex shaders: the texture coordinate remap of the draw's fragment program
/// (<see cref="GxmFragmentProgram.TexcoordRemap"/>, sceGxmShaderPatcherCreateFragmentProgramForGles), packed by
/// <see cref="GxmTexcoordRemap"/>: varying location 4 + i gets the program's TEXCOORD[remap[i]], which fragment
/// TEXCOORDi reads. 0 = the identity (its own key bit only when set: every other key is unchanged)</param>
/// <param name="FetchInterlock">fragment programs that read the framebuffer colour in a one-sample scene on a GPU with
/// pixel interlock and no rasterization-order access (VulkanRenderer.Interlock.cs): the colour is an RGBA8 storage image
/// (set 3 binding <see cref="ShaderGenerator.InterlockColorBinding"/>) loaded and stored inside a
/// <c>beginInvocationInterlockARB</c>/<c>endInvocationInterlockARB</c> critical section (pixel_interlock_ordered), so
/// overlapping primitives of one draw each blend over what the earlier ones wrote, in primitive order; the program
/// writes no colour attachment</param>
/// <param name="PositionRange">vertex shaders of the draws an F8 capture measures (VulkanRenderer.ClipStats.cs):
/// after <c>gl_Position</c>, the clip-space z, w and z/w of every vertex are folded with atomicMin/atomicMax into the
/// <see cref="ShaderGenerator.PositionRangeWords"/> words of the storage buffer at set 0 binding
/// <see cref="ShaderGenerator.PositionRangeBinding"/> (<see cref="PositionRangeBuffer"/> decodes them). Only on a device
/// with vertex stores (<see cref="ShaderGenerator.VertexStores"/>); its own key bit, so every other shader (and its
/// GLSL) is unchanged</param>
/// <param name="FragmentClip">both shaders of a draw whose vertex program writes user clip planes, on a device without
/// shaderClipDistance: the planes as varyings (<see cref="ShaderGenerator.FragmentClipPlanes"/>), and the far plane
/// (<see cref="ShaderGenerator.FragmentClipFar"/>) where the pipeline clamps depth. The vertex shader passes each
/// distance, the fragment shader discards where one is negative (Mesa's nir_lower_clip does the same). 0 =
/// none: the key and the GLSL of every other shader are unchanged</param>
/// <param name="InterlockSrgb"><see cref="FetchInterlock"/> on a surface with gamma (sRGB): the storage image is the
/// surface's UNORM view, so the shader decodes the loaded colour to linear and encodes the stored one (the conversions
/// an sRGB attachment and input attachment make); its own key bit</param>
/// <param name="InterlockSamples"><see cref="FetchInterlock"/> in a multisampled scene: the storage image is the
/// multisampled image (image2DMS), the shader runs per sample (gl_SampleID) and the critical section is per sample
/// (sample_interlock_ordered); its own key bit</param>
public sealed record ShaderHints(uint[] TextureFormats, (uint RegIndex, int ComponentCount, byte Format)[] Attributes, uint ColorFormat,
    bool FetchInputAttachment = false, uint OutputRegisterFormat = 0, bool TileWord1 = false, bool FetchInputSingleSample = false,
    uint VaryingMask = 0, bool ScaledPointSize = false, bool FloatBitsOutput = false, ulong TexcoordRemap = 0, bool FetchInterlock = false,
    bool PositionRange = false, uint FragmentClip = 0, bool InterlockSrgb = false, bool InterlockSamples = false)
{
    /// <summary>Mixed into the key, then <see cref="FragmentClip"/>, when it is set (other keys are unchanged).</summary>
    public const uint FragmentClipKey = 0x46434C50;
    /// <summary>Mixed into the key of <see cref="InterlockSamples"/> variants (other keys are unchanged).</summary>
    public const uint InterlockSamplesKey = 0x494C4D53;
    /// <summary>Mixed into the key of <see cref="InterlockSrgb"/> variants (other keys are unchanged).</summary>
    public const uint InterlockSrgbKey = 0x494C5347;
    /// <summary>Mixed into the key of <see cref="FetchInterlock"/> variants (other keys are unchanged).</summary>
    public const uint FetchInterlockKey = 0x46494C4B;
    /// <summary>Mixed into the key of <see cref="PositionRange"/> variants (other keys are unchanged).</summary>
    public const uint PositionRangeKey = 0x505A5752;
    /// <summary>Mixed into the key, then the two words of <see cref="TexcoordRemap"/>, when it is set (other keys are unchanged).</summary>
    public const uint TexcoordRemapKey = 0x54435250;
    /// <summary>Mixed into the key of <see cref="FloatBitsOutput"/> variants (other keys are unchanged).</summary>
    public const uint FloatBitsKey = 0x46425431;
    /// <summary>Mixed into the key of <see cref="ScaledPointSize"/> variants (other keys are unchanged).</summary>
    public const uint ScaledPointSizeKey = 0x50535A31;
    /// <summary>Mixed into the key, then <see cref="VaryingMask"/>, when the mask is set (other keys are unchanged).</summary>
    public const uint VaryingMaskKey = 0x56415259;
    /// <summary>Mixed into the key of <see cref="FetchInputAttachment"/> variants (other keys are unchanged).</summary>
    public const uint FetchInputKey = 0x46494E50;
    /// <summary>Mixed into the key of <see cref="FetchInputSingleSample"/> variants (other keys are unchanged).</summary>
    public const uint FetchInputSingleKey = 0x46495331;
    /// <summary>Mixed (xor the format) into the key when <see cref="OutputRegisterFormat"/> is set; the keys of all
    /// other shaders are unchanged.</summary>
    public const uint OutputFormatKey = 0x4F524600;
    /// <summary>Mixed into the key of <see cref="TileWord1"/> variants (other keys are unchanged).</summary>
    public const uint TileWord1Key = 0x54573100;

    /// <summary>The <see cref="OutputRegisterFormat"/> hint of a fragment program created with this output register
    /// format: the format for a native-colour program, else 0.</summary>
    public static uint NativeOutputFormat(GxpProgram program, uint outputFormat) => program.IsNativeColor ? outputFormat : 0;

    /// <summary>Allocation-free FNV-1a key; <see cref="KeyOf"/> computes the same value straight from draw state.</summary>
    public ulong Key()
    {
        ulong h = Fnv.Offset;
        foreach (uint t in TextureFormats)
        {
            h = Fnv.Mix(h, t);
        }

        foreach ((uint RegIndex, int ComponentCount, byte Format) a in Attributes)
        {
            h = Fnv.Mix(h, a.RegIndex);
            h = Fnv.Mix(h, (uint)a.ComponentCount);
            h = Fnv.Mix(h, a.Format);
        }
        h = Fnv.Mix(h, ColorFormat);
        if (OutputRegisterFormat != 0)
        {
            h = Fnv.Mix(h, OutputFormatKey ^ OutputRegisterFormat);
        }

        if (FetchInputAttachment)
        {
            h = Fnv.Mix(h, FetchInputKey);
        }

        if (FetchInputSingleSample)
        {
            h = Fnv.Mix(h, FetchInputSingleKey);
        }

        if (TileWord1)
        {
            h = Fnv.Mix(h, TileWord1Key);
        }

        if (ScaledPointSize)
        {
            h = Fnv.Mix(h, ScaledPointSizeKey);
        }

        if (FloatBitsOutput)
        {
            h = Fnv.Mix(h, FloatBitsKey);
        }

        if (FetchInterlock)
        {
            h = Fnv.Mix(h, FetchInterlockKey);
        }

        if (PositionRange)
        {
            h = Fnv.Mix(h, PositionRangeKey);
        }

        if (InterlockSrgb)
        {
            h = Fnv.Mix(h, InterlockSrgbKey);
        }

        if (InterlockSamples)
        {
            h = Fnv.Mix(h, InterlockSamplesKey);
        }

        h = MixFragmentClip(MixTexcoordRemap(h, TexcoordRemap), FragmentClip);
        return VaryingMask != 0 ? Fnv.Mix(Fnv.Mix(h, VaryingMaskKey), VaryingMask) : h;
    }

    /// <summary>Mixed into every <see cref="CanonicalKey"/> (never equal to a <see cref="Key"/> by construction of the inputs).</summary>
    public const uint CanonicalKeySalt = 0x43414E4F;

    /// <summary>
    /// What the generator reads of a texture format: the component type and count of the sampled value
    /// (<see cref="GxmFormats.TextureComponentType"/>, <see cref="GxmFormats.TextureComponentCount"/>) and the
    /// <see cref="ShaderGenerator.RtReinterpretBits"/>; the rest (block compression, palette, YUV, swizzle order, gamma)
    /// is the sampler's and the texture upload's business. Two formats with the same class translate to the same shader:
    /// U8U8U8U8, BC1-3, ETC1, PVRTC and P8 all sample as four unsigned bytes.
    /// </summary>
    public static uint CanonicalTextureFormat(uint format) =>
        0x80000000u | (uint)GxmFormats.TextureComponentType(format) << 16 | (uint)GxmFormats.TextureComponentCount(format) << 12
        | (format & ShaderGenerator.RtReinterpretBits);

    /// <summary>What the generator reads of a colour surface format: the base format bits (0xF1800000, the output type,
    /// the raw-bit views, the stored components), whether its swizzle is not the default (raw output bits) and, for a
    /// one-component base, the component its SWIZZLE1 bit stores (<see cref="GxmColorSurface.StoredComponent"/>: the
    /// shader moves green or alpha into red, so <c>S16_G</c> (SWIZZLE1 G) and the same base with swizzle 2 translate
    /// differently). The stored component goes into the low bits, which no base format uses.</summary>
    public static uint CanonicalColorFormat(uint format) =>
        (format & 0xF1800000) | (((format >> 20) & 3) != 0 ? 0x00100000u : 0) | (uint)GxmColorSurface.StoredComponent(format);

    /// <summary>
    /// The key of the shader these hints translate to: <see cref="Key"/> with each texture and the colour format
    /// reduced to what the generator reads of them (<see cref="CanonicalTextureFormat"/>,
    /// <see cref="CanonicalColorFormat"/>). Hints with the same canonical key give the same shader, so a module
    /// translated with predicted hints serves a draw whose exact formats differ (VulkanRenderer.ProgramLoad.cs).
    /// </summary>
    public ulong CanonicalKey()
    {
        ulong h = Fnv.Mix(Fnv.Offset, CanonicalKeySalt);
        foreach (uint t in TextureFormats)
        {
            h = Fnv.Mix(h, CanonicalTextureFormat(t));
        }

        foreach ((uint RegIndex, int ComponentCount, byte Format) a in Attributes)
        {
            h = Fnv.Mix(h, a.RegIndex);
            h = Fnv.Mix(h, (uint)a.ComponentCount);
            h = Fnv.Mix(h, a.Format);
        }

        h = Fnv.Mix(h, CanonicalColorFormat(ColorFormat));
        h = Fnv.Mix(h, OutputRegisterFormat);
        uint flags = (FetchInputAttachment ? 1u : 0) | (FetchInputSingleSample ? 2u : 0) | (TileWord1 ? 4u : 0) | (ScaledPointSize ? 8u : 0)
            | (FloatBitsOutput ? 16u : 0) | (FetchInterlock ? 32u : 0) | (InterlockSrgb ? 64u : 0) | (InterlockSamples ? 128u : 0);
        h = Fnv.Mix(h, flags);
        h = Fnv.Mix(h, VaryingMask);
        return MixFragmentClip(MixTexcoordRemap(h, TexcoordRemap), FragmentClip);
    }

    /// <summary>Mixes <paramref name="fragmentClip"/> into a key the way <see cref="Key"/> does (nothing for 0).</summary>
    public static ulong MixFragmentClip(ulong h, uint fragmentClip)
    {
        return fragmentClip == 0 ? h : Fnv.Mix(Fnv.Mix(h, FragmentClipKey), fragmentClip);
    }

    /// <summary>Mixes <paramref name="texcoordRemap"/> into a key the way <see cref="Key"/> does (nothing for the identity).</summary>
    public static ulong MixTexcoordRemap(ulong h, ulong texcoordRemap)
    {
        if (texcoordRemap == 0)
        {
            return h;
        }

        return Fnv.Mix(Fnv.Mix(Fnv.Mix(h, TexcoordRemapKey), (uint)texcoordRemap), (uint)(texcoordRemap >> 32));
    }

    public static class Fnv
    {
        public const ulong Offset = 14695981039346656037, Prime = 1099511628211;
        public static ulong Mix(ulong h, uint v) => (h ^ v) * Prime;
    }
}

/// <summary>A vertex shader input: <see cref="RegIndex"/> is the SceGxmVertexAttribute regIndex it is fed from.</summary>
/// <param name="RawSize">1/2 = register-format attribute fetched as raw U8/U16 integers (0 = normal fetch)</param>
/// <param name="RawComponents">total raw components (may span several locations)</param>
public sealed record VertexInputInfo(uint RegIndex, int Location, char Kind, int Components, int LocationCount, int RawSize = 0, int RawComponents = 0);

/// <summary>Placement of a guest uniform buffer inside the per-stage storage buffer.</summary>
/// <remarks>
/// A <see cref="Mapped"/> slot is too large to copy per draw (games point such buffers at whole render targets and
/// read pixels with memory loads). It occupies one 16-byte header in the uniform data whose first word the renderer
/// fills with <see cref="ShaderGenerator.MappedFlag"/> | offset of the data in the stage's mapped-memory buffer.
/// A slot with <see cref="Split"/> 0 or 1 (a large bound buffer: bone palettes and other arrays) is read from a binding
/// of its own when <see cref="ShaderGenerator.SplitUniformSlots"/> is on, so draws that bind the same buffer can share
/// one copy of it; its bytes in the uniform data are then not read.
/// </remarks>
public sealed record UniformBufferSlot(uint GuestIndex, int ByteOffset, int ByteSize, bool Mapped = false, int DeclaredBytes = 0, int Split = -1)
{
    /// <summary>Offset in the uniform data without the split slots (<see cref="ShaderGenerator.SplitUniformSlots"/>).</summary>
    public int CompactOffset { get; init; }
    /// <summary>Read from a binding of its own (split slots on).</summary>
    public bool IsSplit => Split >= 0 && ShaderGenerator.SplitUniformSlotsUntracked;
    /// <summary>Offset of the slot in the per-draw uniform data as the shaders read it (meaningless when <see cref="IsSplit"/>).</summary>
    /// <remarks>Without a split slot in the layout <see cref="CompactOffset"/> equals <see cref="ByteOffset"/>, so the
    /// option is read untracked here (<see cref="ShaderGenerator.Generate"/> notes it for layouts with a split slot).</remarks>
    public int DataOffset => ShaderGenerator.SplitUniformSlotsUntracked ? CompactOffset : ByteOffset;
}

public sealed class GeneratedShader
{
    /// <summary>Attributes were declared from the draw's vertex format (the program has no attribute parameters).</summary>
    public bool AttributeFallback { get; set; }
    public required string Glsl { get; init; }
    public required bool IsVertex { get; init; }
    public List<VertexInputInfo> VertexInputs { get; } = new();
    public List<UniformBufferSlot> UniformBuffers { get; } = new();
    public int UniformBytes { get; set; }
    /// <summary>Texture units read (binding = unit).</summary>
    public List<(uint Unit, bool IsCube)> Textures { get; } = new();
    public bool UsesFragColor { get; set; }
    /// <summary>Vertex programs: where each component of the output position (x, y, z, w) comes from when it is statically
    /// known (<see cref="UsseTranslator.PositionSources"/>). Not kept by the packed shader cache: read it through
    /// <see cref="ShaderGenerator.PositionSources"/>.</summary>
    public ValueSource?[]? PositionSources { get; set; }
    /// <summary>Vertex programs: the byte offset, in the draw's vertex uniform data, of each secondary-attribute word the
    /// program loads from a uniform buffer (the words <see cref="PositionSources"/> can name). Not kept by the packed
    /// shader cache either.</summary>
    public Dictionary<int, int> UniformWordOffsets { get; } = new();
    public bool WritesDepth { get; set; }
    /// <summary>Vertex shaders: the shader folds its output positions into the position range buffer
    /// (<see cref="ShaderHints.PositionRange"/> on a device with vertex stores).</summary>
    public bool MeasuresPositionRange { get; set; }
    /// <summary>
    /// Non-zero when the fragment program writes raw register bits (see <see cref="ShaderGenerator.RawOutputBits"/>):
    /// the colour output is a uvec4 of unsigned components of this many bits, laid out like the surface's own
    /// components, and must be rendered through an integer view of the surface so no float conversion touches it.
    /// </summary>
    public int RawColorBits { get; set; }
    /// <summary>How the program uses the second word of its 64-bit output register beyond a one-word colour (see
    /// <see cref="TileWord1Use"/>). In a <see cref="ShaderHints.TileWord1"/> variant, <see cref="TileWord1Use.Writes"/>
    /// also means the shader outputs the word at location 1.</summary>
    public TileWord1Use TileWord1 { get; set; }
    /// <summary>
    /// The framebuffer fetch reads the pixel's raw words (<see cref="ShaderGenerator.NativeRawOutputWords"/>, or U32
    /// output words on a half-float surface): the single-sampled copy of the surface at set 3 binding 0 is an
    /// unsigned-integer image (usampler2D; 32-bit words, or 16-bit halves packed two per word), so the words come back
    /// bit-exact instead of through a float view.
    /// </summary>
    public bool FetchesRawWords { get; set; }
    /// <summary>The fragment shader reads and writes the colour as a storage image in a pixel-interlock critical
    /// section (<see cref="ShaderHints.FetchInterlock"/>): it has no colour output.</summary>
    public bool InterlockColor { get; set; }
    /// <summary>An <see cref="InterlockColor"/> shader with <c>early_fragment_tests</c>: the depth/stencil tests run
    /// before it, so a fragment that fails them stores no colour (the program neither discards nor writes its depth).</summary>
    public bool InterlockEarlyTests { get; set; }
    /// <summary>A fragment shader that stores to memory with <c>early_fragment_tests</c>: a fragment that fails the
    /// depth/stencil tests stores nothing (the F8 draw lines: tests=).</summary>
    public bool TestsEarly { get; set; }
    public HashSet<string> Warnings { get; set; } = new();
    /// <summary>The warnings that name an instruction the translator does not implement (a subset of <see cref="Warnings"/>).</summary>
    public HashSet<string> UnsupportedInstructions { get; } = new();
    /// <summary>The global registers the program reads (<see cref="GlobalRegisters"/>), by number.</summary>
    public SortedSet<int> GlobalRegistersRead { get; } = new();
    /// <summary>The program stores to memory through a mapped slot: its mapped-memory buffer is writable, and the
    /// renderer keeps what it wrote (vertex streams read later in the frame come from there).</summary>
    public bool WritesMemory { get; set; }
    /// <summary>The <see cref="ShaderOptions"/> fields the translation read: the only process-wide options this
    /// shader's GLSL can depend on (a shader cache keys it by their values, <see cref="OptionValues"/>).</summary>
    public ulong OptionsRead { get; set; }
    /// <summary>The values of <see cref="OptionsRead"/> when the shader was generated (fields of the option word).</summary>
    public ulong OptionValues { get; set; }
    /// <summary>The shader's SPIR-V written by the translator (<see cref="ShaderGenerator.Generate(GxpProgram, ShaderHints, in ShaderGenerator.DeviceOptions, bool)"/>), or null: the
    /// GLSL has to be compiled.</summary>
    public byte[]? Spirv { get; init; }
    /// <summary>When the SPIR-V was asked for, everything in the shader that still needs the GLSL compiler ("a + b").</summary>
    public string? NoModuleReason { get; init; }
    /// <summary>Time spent writing <see cref="Spirv"/>, in stopwatch ticks.</summary>
    public long SpirvTicks { get; init; }
}

/// <summary>
/// The PS Vita's tile buffer keeps each pixel's output registers for the whole scene: sceGxmColorSurfaceInit takes the
/// output register size (SCE_GXM_OUTPUT_REGISTER_SIZE_32BIT/64BIT) independently of the colour format, and with 64-bit
/// registers on a 32-bit surface only the first word is stored to memory at the end of the tile. A native-colour
/// program whose colour is one packed word (UCHAR4/CHAR4 output register format) can keep data in the second word,
/// which later programs of the scene find again in o0.y (the register is read and written in place). Tearaway keeps a
/// half there in its papercraft programs and multiplies its shadow volumes by it.
/// </summary>
[Flags]
public enum TileWord1Use : byte
{
    None = 0,
    /// <summary>The colour is one word and the program writes the second one (scratch kept in the tile).</summary>
    Writes = 1,
    /// <summary>The program reads the current pixel's registers (fragment colour fetch) with a one-word colour.</summary>
    Reads = 2,
}

/// <summary>
/// Builds complete Vulkan GLSL for a GXP program. Descriptor layout:
/// set 0 binding 0 = vertex uniform SSBO, binding 1 = fragment uniform SSBO;
/// set 1 = vertex textures (binding = texture unit); set 2 = fragment textures; set 3 = framebuffer fetch (binding 0 =
/// single-sampled copy of the target, 1 = multisampled copy, 2 = multisampled colour input attachment; 3, 4, 5 = the
/// tile word: input attachment, single-sampled copy, multisampled copy).
/// The render state lives in a push-constant block shared by both stages.
/// </summary>
public static class ShaderGenerator
{
    public const int DefaultUniformHostIndex = 0;

    /// <summary>Set 3 binding of the surface as a storage image in <see cref="ShaderHints.FetchInterlock"/> shaders.</summary>
    public const int InterlockColorBinding = 6;

    /// <summary>The storage image format of an interlock shader's surface (<see cref="ShaderHints.FetchInterlock"/>):
    /// rgba8 for U8U8U8U8 (the renderer's R8G8B8A8_UNORM image, or its UNORM view with surface gamma), rgba16f for
    /// F16F16F16F16, and its unsigned view rgba16ui when the program reads and writes the halves unconverted
    /// (<paramref name="rawHalves"/>). Formats a device needs shaderStorageImageExtendedFormats for (rg16f, rg32f...)
    /// are not used: those surfaces keep the fetch pass.</summary>
    public static PixelImageFormat InterlockImageFormat(uint colorFormat, bool rawHalves) => (colorFormat & 0xF1800000) switch
    {
        0x01000000 => rawHalves ? PixelImageFormat.Rgba16Uint : PixelImageFormat.Rgba16Float,
        _ => PixelImageFormat.Rgba8,
    };

    /// <summary>GLSL's name of <see cref="InterlockImageFormat"/>.</summary>
    public static string InterlockStorageFormat(uint colorFormat, bool rawHalves) => PixelImage.GlslFormat(InterlockImageFormat(colorFormat, rawHalves));

    /// <summary>The storage image of an interlock shader.</summary>
    private static PixelImage InterlockImage(ShaderHints hints, GeneratedShader result) =>
        PixelImage.Storage(InterlockImageFormat(hints.ColorFormat, result.FetchesRawWords), hints.InterlockSamples);

    /// <summary>sRGB decode/encode of an <see cref="ShaderHints.InterlockSrgb"/> shader (the IEC 61966-2-1 curves the
    /// attachment applies; alpha is linear).</summary>
    private const string InterlockSrgbHelpers = """
        vec4 interlockSrgbToLinear(vec4 c)
        {
            vec3 lo = c.rgb / 12.92;
            vec3 hi = pow((c.rgb + 0.055) / 1.055, vec3(2.4));
            return vec4(mix(hi, lo, lessThanEqual(c.rgb, vec3(0.04045))), c.a);
        }
        vec4 interlockLinearToSrgb(vec4 c)
        {
            vec3 l = clamp(c.rgb, 0.0, 1.0);
            vec3 lo = l * 12.92;
            vec3 hi = 1.055 * pow(l, vec3(1.0 / 2.4)) - 0.055;
            return vec4(mix(hi, lo, lessThanEqual(l, vec3(0.0031308))), c.a);
        }
        """;

    /// <summary>interlockSrgbToLinear of <see cref="InterlockSrgbHelpers"/>.</summary>
    private static Val SrgbToLinear(UsseTranslator translator, Val colour)
    {
        IShaderEmitter emitter = translator.Emitter;
        Val encoded = emitter.Swizzle(colour, "xyz");
        Val low = emitter.Apply(ShaderOp.Divide, 'f', 3, encoded, translator.SplatLiteral(12.92f, 3));
        Val shifted = emitter.Apply(ShaderOp.Add, 'f', 3, encoded, translator.SplatLiteral(0.055f, 3));
        Val scaled = emitter.Apply(ShaderOp.Divide, 'f', 3, shifted, translator.SplatLiteral(1.055f, 3));
        Val high = emitter.Apply(ShaderOp.Power, 'f', 3, scaled, translator.SplatLiteral(2.4f, 3));
        Val isLow = emitter.Apply(ShaderOp.LessOrEqual, 'b', 3, encoded, translator.SplatLiteral(0.04045f, 3));
        return WithAlpha(emitter, emitter.Apply(ShaderOp.Select, 'f', 3, isLow, low, high), colour).As($"interlockSrgbToLinear({colour})");
    }

    /// <summary>interlockLinearToSrgb of <see cref="InterlockSrgbHelpers"/>.</summary>
    private static Val LinearToSrgb(UsseTranslator translator, Val colour)
    {
        IShaderEmitter emitter = translator.Emitter;
        Val linear = emitter.Apply(ShaderOp.Clamp, 'f', 3, emitter.Swizzle(colour, "xyz"), translator.SplatLiteral(0f, 3), translator.SplatLiteral(1f, 3));
        Val low = emitter.Apply(ShaderOp.Multiply, 'f', 3, linear, translator.SplatLiteral(12.92f, 3));
        Val power = emitter.Apply(ShaderOp.Power, 'f', 3, linear, translator.SplatLiteral((float)(1.0 / 2.4), 3));
        Val scaled = emitter.Apply(ShaderOp.Multiply, 'f', 3, translator.SplatLiteral(1.055f, 3), power);
        Val high = emitter.Apply(ShaderOp.Subtract, 'f', 3, scaled, translator.SplatLiteral(0.055f, 3));
        Val isLow = emitter.Apply(ShaderOp.LessOrEqual, 'b', 3, linear, translator.SplatLiteral(0.0031308f, 3));
        return WithAlpha(emitter, emitter.Apply(ShaderOp.Select, 'f', 3, isLow, low, high), colour).As($"interlockLinearToSrgb({colour})");
    }

    /// <summary>The three components of <paramref name="rgb"/> and the alpha of <paramref name="colour"/>.</summary>
    private static Val WithAlpha(IShaderEmitter emitter, Val rgb, Val colour) =>
        emitter.Compose([emitter.Component(rgb, 0), emitter.Component(rgb, 1), emitter.Component(rgb, 2), emitter.Component(colour, 3)], 'f');

    /// <summary>Set 0 binding of the position range buffer of <see cref="ShaderHints.PositionRange"/> vertex shaders
    /// (after the split uniform slots 5-8), its words per draw (min/max of z, of w and of z/w, as
    /// <see cref="PositionRangeBuffer.OrderedBits"/>) and its draw slots: the draw's slot is its push-constant draw id
    /// (rinfo.draw_id), slots at or above the last share it.</summary>
    public const int PositionRangeBinding = 9, PositionRangeWords = 6, PositionRangeSlots = 4096;

    /// <summary>
    /// Version of the translator output. Persistent shader caches are keyed by it: bump it whenever a change to the
    /// USSE translation or to this generator alters the GLSL (or its metadata) produced for an existing program.
    /// </summary>
    public const int GeneratorVersion = 45;

    /// <summary>Clip distances the generated vertex shaders may write (index 0 the far plane, 1-7 the GXM user clip
    /// planes 0-6): the Vulkan minimum of maxClipDistances.</summary>
    private const int MaxClipDistances = 8;

    /// <summary>The gl_ClipDistance elements a generated vertex shader writes: <see cref="Written"/> bit k = element k
    /// is written (0 the far plane, k = plane k - 1), <see cref="Filled"/> the ones written 1.0 because the program
    /// does not output that plane below its highest one (a gap), <see cref="Size"/> the array's size (highest + 1; 0
    /// without clip distances).</summary>
    public readonly record struct ClipDistanceLayout(byte Written, byte Filled, int Size);

    /// <summary>
    /// The clip distances written for a vertex program's user clip planes (vo1 bits 0-7, plane 0 = bit 0) under a far
    /// plane mode: none unless the far plane is a clip distance; then element 0, one per plane that has an element
    /// (plane 7 has none) and 1.0 in each element below the highest plane that the program does not output. A program
    /// without planes, or with planes 0..n without a gap, writes only its own elements.
    /// </summary>
    public static ClipDistanceLayout ClipDistances(uint userClipPlanes, FarPlaneClip farPlane)
    {
        if (farPlane != FarPlaneClip.ClipDistance)
        {
            return default;
        }

        uint planes = userClipPlanes & ((1u << (MaxClipDistances - 1)) - 1);
        int highestPlane = planes == 0 ? -1 : 31 - System.Numerics.BitOperations.LeadingZeroCount(planes);
        uint belowHighest = highestPlane < 0 ? 0u : (1u << (highestPlane + 1)) - 1;
        uint filled = belowHighest & ~planes;
        return new ClipDistanceLayout((byte)(1u | (belowHighest << 1)), (byte)(filled << 1), highestPlane + 2);
    }

    /// <summary>Varying locations of the clip distances of <see cref="ShaderHints.FragmentClip"/> shaders, four to a
    /// location: the two the program varyings (1-13) and the far plane (14) leave free below 16, the number of vec4
    /// every device has (maxVertexOutputComponents and maxFragmentInputComponents are at least 64).</summary>
    private static readonly int[] s_clipVaryingLocations = [15, 0];

    /// <summary>
    /// The <see cref="ShaderHints.FragmentClip"/> of a vertex program's user clip planes (vo1 bits 0-7): one bit per
    /// plane, packed from bit 0. A gap needs no varying: the planes the program does not output clip nothing, so planes
    /// 0 and 2 and planes 1 and 2 share the fragment shader that tests two distances.
    /// </summary>
    public static uint FragmentClipPlanes(uint userClipPlanes)
    {
        return (1u << System.Numerics.BitOperations.PopCount(userClipPlanes & 0xFF)) - 1;
    }

    /// <summary>Bit of <see cref="ShaderHints.FragmentClip"/>: the far plane too (w - z at location 14). For the fragment
    /// programs that write their own depth (<see cref="GxpProgram.WritesFragmentDepth"/>): their pipeline clamps depth,
    /// so the hardware no longer clips it.</summary>
    public const uint FragmentClipFar = 0x100;

    private static int ClipPlaneCount(uint fragmentClip) => System.Numerics.BitOperations.PopCount(fragmentClip & 0xFF);

    /// <summary>The varying component that carries clip distance <paramref name="index"/> of a
    /// <see cref="ShaderHints.FragmentClip"/> shader.</summary>
    private static Val ClipVarying(IShaderEmitter emitter, int index, bool vertex)
    {
        string name = $"v_ClipPlanes{index / 4}";
        int location = s_clipVaryingLocations[index / 4];
        return emitter.Component(vertex ? emitter.Output(name, location) : emitter.Input(name, location, 'f', 4, centroid: false), index % 4);
    }

    /// <summary>Declares the clip distance varyings (whole vec4: both stages declare the same).</summary>
    private static void DeclareClipVaryings(StringBuilder decl, uint fragmentClip, bool vertex)
    {
        int count = ClipPlaneCount(fragmentClip);
        for (int i = 0; i * 4 < count; i++)
        {
            decl.AppendLine($"layout(location = {s_clipVaryingLocations[i]}) {(vertex ? "out" : "in")} vec4 v_ClipPlanes{i};");
        }
    }

    /// <summary>
    /// Test-only: VITASHARP_GENERATOR_VERSION_SALT=N (1-999) makes every version-keyed cache (shader pack, loose .spv
    /// files) behave as if <see cref="GeneratorVersion"/> had been bumped N times and every GLSL had changed, without
    /// changing the generated code. Used to measure the first session after an emulator update.
    /// </summary>
    public static readonly int VersionSalt = int.TryParse(Environment.GetEnvironmentVariable(ShaderEnvVars.GeneratorVersionSalt), out int s) && s is > 0 and < 1000 ? s : 0;

    /// <summary>The version persistent caches are keyed by (<see cref="GeneratorVersion"/> + <see cref="VersionSalt"/>).</summary>
    public static int CacheVersion => GeneratorVersion + VersionSalt;

    /// <summary>
    /// Programmable blending in a multisampled scene reads the sample the invocation shades (gl_SampleID, which makes
    /// such shaders run per sample, like GXM's NATIVECOLOR_MSAA programs). Set to false by a renderer whose device
    /// lacks sampleRateShading: the shaders then read sample 0. Part of the cache key of the shaders that read it
    /// (<see cref="ShaderOptions"/>).
    /// </summary>
    public static bool PerSampleFramebufferFetch
    {
        get
        {
            ShaderOptions.NoteRead(ShaderOptions.PerSampleFramebufferFetch);
            return s_threadScoped ? s_threadOptions.PerSampleFramebufferFetch : s_perSampleFramebufferFetch;
        }
        set => s_perSampleFramebufferFetch = value;
    }

    private static bool s_perSampleFramebufferFetch = true;

    /// <summary>The generator options a renderer picks from its device and switches (the fields listed here). Each
    /// renderer keeps its own and passes them to <see cref="Generate(GxpProgram, ShaderHints, in DeviceOptions)"/>,
    /// so two renderers (tests with different device profiles, a replaced renderer) never see each other's options.
    /// The static properties of the same names are the process defaults, used by a generation without options (tools,
    /// tests); <see cref="SplitUniformSlots"/> is also the uniform layout the GXM HLE packs, which the renderer
    /// publishes.</summary>
    public readonly record struct DeviceOptions(bool PerSampleFramebufferFetch, bool LowerDynamicIndexing, FarPlaneClip FarPlane, bool VertexStores,
        bool FragmentStores, bool RelaxHalfPrecision, bool UncheckedUniformLoads, bool VectorLoads, bool SplitUniformSlots);

    /// <summary>The options a <see cref="Generate(GxpProgram, ShaderHints, in DeviceOptions)"/> call on this thread
    /// translates with (<see cref="s_threadScoped"/>): every option property reads them instead of the process defaults.</summary>
    [ThreadStatic]
    private static DeviceOptions s_threadOptions;

    [ThreadStatic]
    private static bool s_threadScoped;

    /// <summary>Generations with options running now, on any thread: with none, <see cref="s_threadScoped"/> is false on
    /// every thread and the options a draw reads need no lookup.</summary>
    private static int s_scopedGenerations;

    private static bool ThreadScoped => s_scopedGenerations != 0 && s_threadScoped;

    /// <summary>The options a generation on this thread reads now: the scoped ones inside a generation with options,
    /// else the process defaults (not a read).</summary>
    public static DeviceOptions CaptureDeviceOptions() => s_threadScoped ? s_threadOptions : ProcessDefaults();

    private static DeviceOptions ProcessDefaults() => new(s_perSampleFramebufferFetch, s_lowerDynamicIndexing, s_farPlane, s_vertexStores, s_fragmentStores,
        s_relaxHalfPrecision, s_uncheckedUniformLoads, s_vectorLoads, s_splitUniformSlots);

    public static void RestoreDeviceOptions(in DeviceOptions options)
    {
        PerSampleFramebufferFetch = options.PerSampleFramebufferFetch;
        LowerDynamicIndexing = options.LowerDynamicIndexing;
        FarPlane = options.FarPlane;
        VertexStores = options.VertexStores;
        FragmentStores = options.FragmentStores;
        RelaxHalfPrecision = options.RelaxHalfPrecision;
        UncheckedUniformLoads = options.UncheckedUniformLoads;
        VectorLoads = options.VectorLoads;
        SplitUniformSlots = options.SplitUniformSlots;
    }

    /// <summary>
    /// Set in a fragment texture's <see cref="ShaderHints.TextureFormats"/> entry (bits a GXM texture format never
    /// uses) when the texture reinterprets a render target with a larger texel (Resistance's 720x408 F16x4 G-buffer read
    /// as one 1440x408 U8x4 texture) while the scene or the target is above native resolution. Bits 0-3 hold the
    /// target's scale k (1 = the alias is native size), bits 4-7 the texels per target pixel r. The sampler then reads
    /// through <see cref="RtFetchHelper"/>. Only such draws get new keys; every other shader keeps its key.
    /// </summary>
    public const uint RtReinterpretFlag = 0x800, RtReinterpretBits = 0xFFF;

    /// <summary>The <see cref="RtReinterpretFlag"/> bits for a target at scale <paramref name="k"/> read with
    /// <paramref name="ratio"/> texels per pixel.</summary>
    public static uint RtReinterpretHint(int k, int ratio) => RtReinterpretFlag | (uint)Math.Clamp(ratio, 1, 15) << 4 | (uint)Math.Clamp(k, 1, 15);

    /// <summary>
    /// GLSL that samples a reinterpreted render target above native the way nearest sampling does at native resolution.
    /// A game computes the texel of such a pass for native pixels: Resistance offsets its uv by half a U8x4 texel so it
    /// lands on the centre of the first half of each F16x4 pixel. Upscaled, the same uv lands on texel edges (2x) or on
    /// the other half (3x, 4x), and the bytes decode as another value. Like PCSX2's sample_depth (texelFetch of the
    /// native texel, times the scale factor), the helper computes the native texel the hardware would read for the
    /// native pixel this fragment belongs to (the uv moved back to that pixel's centre with the screen-space
    /// derivatives), then reads that texel's copy in the scaled alias at the fragment's sub-pixel position.
    /// </summary>
    internal static string RtFetchHelper(string name, string sampler, uint hint)
    {
        int k = (int)Math.Max(1, hint & 0xF), r = (int)Math.Max(1, (hint >> 4) & 0xF);
        var sb = new StringBuilder();
        sb.AppendLine($"vec4 {name}(vec2 uv) {{");
        sb.AppendLine($"    ivec2 sz = textureSize({sampler}, 0);");
        sb.AppendLine($"    vec2 nsz = vec2(sz / {k});");
        sb.AppendLine("    vec2 p = uv * nsz;");
        sb.AppendLine("    float m = rinfo.res_multiplier;");
        // the fragment's offset from the centre of its native pixel, in native screen pixels
        sb.AppendLine("    vec2 d = fract(gl_FragCoord.xy / m) - 0.5;");
        sb.AppendLine("    vec2 pc = p - (dFdx(p) * d.x + dFdy(p) * d.y) * m;");
        sb.AppendLine("    ivec2 t = clamp(ivec2(floor(pc)), ivec2(0), ivec2(nsz) - 1);");
        if (k == 1)
        {
            sb.AppendLine("    return texelFetch(" + sampler + ", t, 0);");
        }
        else
        {
            // which of the k x k copies of the native pixel: the fragment's position inside it
            sb.AppendLine($"    vec2 ds = (p - pc) / vec2({r}.0, 1.0);");
            sb.AppendLine($"    ivec2 sub = clamp(ivec2(floor((ds + 0.5) * {k}.0)), ivec2(0), ivec2({k - 1}));");
            sb.AppendLine($"    ivec2 a = ivec2((t.x / {r} * {k} + sub.x) * {r} + t.x % {r}, t.y * {k} + sub.y);");
            sb.AppendLine($"    return texelFetch({sampler}, clamp(a, ivec2(0), sz - 1), 0);");
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>
    /// Driver quirk (GpuQuirk.DynamicIndexLowering, Qualcomm's proprietary driver): words of the register banks
    /// read or written at a dynamic index (USSE indexed operands) go through switch helpers instead of a dynamic
    /// vector component index (bank[i >> 2][i & 3], OpVectorExtractDynamic / OpVectorInsertDynamic in SPIR-V),
    /// the lowering Dolphin uses for Adreno's broken dynamic indexing. Off by default: shaders without indexed
    /// operands, and every shader when off, are generated byte for byte as before. Part of the cache key of the
    /// shaders that read it (those with indexed operands).
    /// </summary>
    public static bool LowerDynamicIndexing
    {
        get
        {
            ShaderOptions.NoteRead(ShaderOptions.LowerDynamicIndexing);
            return s_threadScoped ? s_threadOptions.LowerDynamicIndexing : s_lowerDynamicIndexing;
        }
        set => s_lowerDynamicIndexing = value;
    }

    private static bool s_lowerDynamicIndexing;

    /// <summary>What a fragment program reads from global register G16 (the primitive's facing, see UsseTranslator.Core).</summary>
    public enum FaceRegisterMode
    {
        Front, FrontAlways, Back, Zero
    }

    /// <summary>The value of G16 (default Front): non-zero on front faces of draws that cull (GXM cull CW/CCW), 0 in
    /// draws without culling. Zero Time Dilemma (cull CW) negates the normal of its two-sided lighting when it is zero:
    /// with front faces set the characters' shading matches a real Vita, with 0 every face was lit as a back face.
    /// Tearaway's paper (cull none) picks its second set of colours when it is zero: the sun's rays get the Vita's dark
    /// torn edges with 0 and a green outline with the facing. Debug: VITASHARP_G16=front-always (the
    /// facing in every draw)|zero|back. Part of the cache key of the fragment shaders that read G16.</summary>
    public static FaceRegisterMode FaceRegister
    {
        get
        {
            ShaderOptions.NoteRead(ShaderOptions.FaceRegister);
            return s_faceRegister;
        }
    }

    private static readonly FaceRegisterMode s_faceRegister = Environment.GetEnvironmentVariable(ShaderEnvVars.G16) switch
    {
        "front-always" => FaceRegisterMode.FrontAlways,
        "zero" => FaceRegisterMode.Zero,
        "back" => FaceRegisterMode.Back,
        _ => FaceRegisterMode.Front,
    };

    /// <summary>A fragment program reads the pixel position from the global registers G23/G24/G43 (default on,
    /// <see cref="GlobalRegisters"/>); VITASHARP_GLOBAL_PIXEL=0 reads them as 0, as before (A/B). Part of the cache key
    /// of the fragment shaders that read them only.</summary>
    public static bool PixelPositionRegisters
    {
        get
        {
            ShaderOptions.NoteRead(ShaderOptions.PixelPositionRegisters);
            return s_pixelPositionRegisters;
        }
        // tests: the VITASHARP_GLOBAL_PIXEL=0 translation without a new process
        internal set => s_pixelPositionRegisters = value;
    }

    private static bool s_pixelPositionRegisters = Environment.GetEnvironmentVariable(ShaderEnvVars.GlobalPixel) != "0";

    /// <summary>A fragment program that stores to memory runs after the depth and stencil tests, as on the Vita (default
    /// on); VITASHARP_STORE_EARLY_TESTS=0 leaves the tests after it, as before (A/B).
    /// Part of the cache key of the storing fragment shaders only.</summary>
    public static bool EarlyTestsWithStores
    {
        get
        {
            ShaderOptions.NoteRead(ShaderOptions.EarlyTestsWithStores);
            return s_earlyTestsWithStores;
        }
    }

    private static readonly bool s_earlyTestsWithStores = Environment.GetEnvironmentVariable(ShaderEnvVars.StoreEarlyTests) != "0";

    /// <summary>How the GXM far plane (z &lt;= w after the depth transform) is clipped. The near plane is clipped by the
    /// hardware (the renderer no longer enables depth clamp: VkCore.DepthClamp), so the far clip here is redundant with
    /// it on the desktop; the GLSL is kept as it was (shader caches).</summary>
    public enum FarPlaneClip
    {
        /// <summary>gl_ClipDistance[0] = w - z (the renderer enables depth clamp, which turns off the hardware's far clip).</summary>
        ClipDistance,
        /// <summary>No shaderClipDistance (Mali), depth clamp on: w - z is passed as a varying (location 14) and the
        /// fragment shader discards where it is negative (GpuQuirk.FarPlaneDiscard).</summary>
        Discard,
        /// <summary>No shaderClipDistance: the hardware clips the far plane (and the near plane) itself. The draws whose
        /// pipeline clamps depth (programs that write their own depth) carry <see cref="FragmentClipFar"/> in their
        /// <see cref="ShaderHints.FragmentClip"/>.</summary>
        Hardware,
    }

    /// <summary>The far-plane clip of the generated shaders. Every mode except <see cref="FarPlaneClip.ClipDistance"/>
    /// (the default; its GLSL is byte-identical to before) changes the shaders and is part of the shader cache key.</summary>
    public static FarPlaneClip FarPlane
    {
        get
        {
            ShaderOptions.NoteRead(ShaderOptions.FarPlane);
            return s_threadScoped ? s_threadOptions.FarPlane : s_farPlane;
        }
        set => s_farPlane = value;
    }

    private static FarPlaneClip s_farPlane = FarPlaneClip.ClipDistance;

    /// <summary>
    /// The device lets vertex (vertexPipelineStoresAndAtomics) / fragment (fragmentStoresAndAtomics) shaders write
    /// storage buffers. Programs that store to memory through a mapped slot's pointer (USSE VLDST stores) then write
    /// the renderer's mirror of guest memory (<see cref="GeneratedShader.WritesMemory"/>); without it the stores are
    /// dropped with a warning. Programs without stores are generated the same either way. Part of the cache key of the
    /// programs that store.
    /// </summary>
    public static bool VertexStores
    {
        get
        {
            ShaderOptions.NoteRead(ShaderOptions.VertexStores);
            return s_threadScoped ? s_threadOptions.VertexStores : s_vertexStores;
        }
        set => s_vertexStores = value;
    }

    /// <summary>See <see cref="VertexStores"/>.</summary>
    public static bool FragmentStores
    {
        get
        {
            ShaderOptions.NoteRead(ShaderOptions.FragmentStores);
            return s_threadScoped ? s_threadOptions.FragmentStores : s_fragmentStores;
        }
        set => s_fragmentStores = value;
    }

    private static bool s_vertexStores = true, s_fragmentStores = true;

    public static bool MemoryStores(bool vertex) => vertex ? VertexStores : FragmentStores;

    /// <summary>VITASHARP_SHADER_FP16=half (A/B, set by the renderer): what the GXP holds in half registers is declared
    /// mediump (RelaxedPrecision, as Vita3K decorates F16/U8 values), so Mali/Adreno run it at 16 bits. Part of the
    /// cache key of the shaders with half values.</summary>
    public static bool RelaxHalfPrecision
    {
        get
        {
            ShaderOptions.NoteRead(ShaderOptions.RelaxHalfPrecision);
            return s_threadScoped ? s_threadOptions.RelaxHalfPrecision : s_relaxHalfPrecision;
        }
        set => s_relaxHalfPrecision = value;
    }

    private static bool s_relaxHalfPrecision;

    /// <summary>VITASHARP_UNIFORM_UNCHECKED (default on, 0 = off; set by the renderer): the constant-address uniform loads of copied
    /// slots read the storage buffer directly instead of through fetchMemory's bounds check (they are always in range).
    /// Mali bench of the Killzone frame with every check removed: -6 ms. Part of the cache key of the shaders with such
    /// loads.</summary>
    public static bool UncheckedUniformLoads
    {
        get
        {
            ShaderOptions.NoteRead(ShaderOptions.UncheckedUniformLoads);
            return s_threadScoped ? s_threadOptions.UncheckedUniformLoads : s_uncheckedUniformLoads;
        }
        set => s_uncheckedUniformLoads = value;
    }

    private static bool s_uncheckedUniformLoads;

    /// <summary>VITASHARP_SHADER_VEC4_LOADS (A/B, default off; set by the renderer): memory loads of four or more words
    /// read four words with one 128-bit load (<c>fetch4</c>) where the address is 16-byte aligned and the four words
    /// are in range, else word by word as before (same values either way). Killzone's skinning vertex programs read
    /// their bone matrices as 4-word loads: malioc (Mali-G57) 41 -> 14 load/store cycles on the position shader, 57 -> 30
    /// on the varying one, on the aligned path. Part of the cache key of the shaders with such loads.</summary>
    public static bool VectorLoads
    {
        get
        {
            ShaderOptions.NoteRead(ShaderOptions.VectorLoads);
            return s_threadScoped ? s_threadOptions.VectorLoads : s_vectorLoads;
        }
        set => s_vectorLoads = value;
    }

    private static bool s_vectorLoads;

    /// <summary>VITASHARP_UB_SHARE (default on where the device allows it; 0 = off; set by the renderer): the slots with
    /// <see cref="UniformBufferSlot.Split"/> are read from bindings of their own (<see cref="SplitBinding"/>), the
    /// address flag <see cref="SplitFlag"/>(k) routing memory loads there. Part of the cache key of the programs with a
    /// slot to split (<see cref="UniformBufferSlot.Split"/>): the GLSL of the others is the same either way, so the
    /// slot properties read it untracked (<see cref="SplitUniformSlotsUntracked"/>) and <see cref="Generate"/> notes
    /// the read only for a layout with such a slot. The renderer also reads it for its descriptor layout (pipeline
    /// state, not shader state).</summary>
    public static bool SplitUniformSlots
    {
        get
        {
            ShaderOptions.NoteRead(ShaderOptions.SplitUniformSlots);
            return ThreadScoped ? s_threadOptions.SplitUniformSlots : s_splitUniformSlots;
        }
        set => s_splitUniformSlots = value;
    }

    /// <summary><see cref="SplitUniformSlots"/> without recording a read (only where the GLSL cannot depend on it).</summary>
    internal static bool SplitUniformSlotsUntracked => ThreadScoped ? s_threadOptions.SplitUniformSlots : s_splitUniformSlots;

    private static bool s_splitUniformSlots;
    /// <summary>Bound buffers at least this large get a split binding (two per stage at most).</summary>
    public const int SplitSlotMinBytes = 4096;
    public const int SplitSlotsPerStage = 2;
    /// <summary>Set-0 binding of split slot <paramref name="k"/> of a stage (5/6 vertex, 7/8 fragment).</summary>
    public static int SplitBinding(bool vertex, int k) => (vertex ? 5 : 7) + k;
    public static uint SplitFlag(int k) => 0x10000000u << k;

    /// <summary>mediump on the values the GXP holds in half registers: the temporaries the translator unpacks them into,
    /// the varyings the GXP loads as F16 (every use a copy into such a temporary) and a half/8-bit colour output.
    /// Used by the generator with <see cref="RelaxHalfPrecision"/> and by the Mali cost what-if.</summary>
    /// <summary>False when <see cref="RelaxHalf"/> cannot change <paramref name="glsl"/> (no unpacked halves, no
    /// half/8-bit colour output): such a shader does not depend on <see cref="RelaxHalfPrecision"/>.</summary>
    internal static bool MayRelaxHalf(string glsl) =>
        glsl.Contains("unpackHalf2x16", StringComparison.Ordinal) || Regex.IsMatch(glsl, @"^// gxp .* out (F16|U8|C10)", RegexOptions.Multiline);

    public static string RelaxHalf(string glsl)
    {
        string s = Regex.Replace(glsl, @"(^|[\s;{(])(vec[234]|float) (\w+) = unpackHalf2x16", "$1mediump $2 $3 = unpackHalf2x16", RegexOptions.Multiline);
        s = Regex.Replace(s, @"(^|[\s;{(])(vec[234]|float) (\w+) = (vec[234])\(unpackHalf2x16", "$1mediump $2 $3 = $4(unpackHalf2x16", RegexOptions.Multiline);
        var halfTemps = Regex.Matches(s, @"mediump vec2 (\w+) = unpackHalf2x16").Select(m => m.Groups[1].Value).ToHashSet();
        foreach (Match match in Regex.Matches(s, @"^(layout\([^)]*\) (?:centroid |flat |noperspective )*)in (vec[234]|float) (\w+);", RegexOptions.Multiline).Cast<Match>().ToList())
        {
            string name = match.Groups[3].Value;
            int uses = Regex.Matches(s, $@"(?<![\w.]){Regex.Escape(name)}\b").Count - 1;
            int copies = Regex.Matches(s, $@"(\w+)\.[xy] = {Regex.Escape(name)}\.[xyzw];").Count(c => halfTemps.Contains(c.Groups[1].Value));
            if (uses > 0 && copies == uses)
            {
                s = s.Replace(match.Value, $"{match.Groups[1].Value}in mediump {match.Groups[2].Value} {name};");
            }
        }
        if (Regex.IsMatch(s, @"^// gxp .* out (F16|U8|C10)", RegexOptions.Multiline))
        {
            s = s.Replace("layout(location = 0) out vec4 out_color;", "layout(location = 0) out mediump vec4 out_color;");
        }

        return s;
    }


    /// <summary>Read/write helpers of the dynamically indexed banks (<see cref="LowerDynamicIndexing"/>).</summary>
    private static string DynHelpers(IEnumerable<Bank> banks)
    {
        var sb = new StringBuilder();
        foreach (string b in banks.Select(ShaderEmitterText.BankName).Order(StringComparer.Ordinal))
        {
            sb.AppendLine($"float dynR_{b}(int w) {{ vec4 v = {b}[w >> 2]; switch (w & 3) {{ case 0: return v.x; case 1: return v.y; case 2: return v.z; default: return v.w; }} }}");
            sb.AppendLine($"void dynW_{b}(int w, float x) {{ int i = w >> 2; switch (w & 3) {{ case 0: {b}[i].x = x; break; case 1: {b}[i].y = x; break; case 2: {b}[i].z = x; break; default: {b}[i].w = x; break; }} }}");
        }
        return sb.ToString();
    }

    /// <summary>
    /// A debug environment variable (VITASHARP_DEBUG_TEX0, VITASHARP_DEBUG_NAN=draws) changes the generated code: the
    /// output must not be read from or written to persistent shader caches.
    /// </summary>
    public static bool DebugOverridesActive => s_debugTex0 || s_debugId || s_debugHash || NanDraws || ProgramInput.UnboundedUbsActive;

    private const string PushConstants = """
layout(push_constant) uniform RenderInfo {
    float viewport_flag;
    float screen_width;
    float screen_height;
    float z_offset;
    float z_scale;
    float res_multiplier;
    float draw_id;
    float fb_samples;
    float face_cull;
} rinfo;
""";

    private const string Helpers = """
vec3 unpackC10(float f) {
    int v = floatBitsToInt(f);
    return vec3(ivec3(bitfieldExtract(v, 0, 10), bitfieldExtract(v, 10, 10), bitfieldExtract(v, 20, 10))) / 255.0;
}
float packC10(vec3 c) {
    ivec3 i = ivec3(round(clamp(c, vec3(-2.0), vec3(2.0)) * 255.0));
    uint r = (uint(i.x) & 0x3FFu) | ((uint(i.y) & 0x3FFu) << 10) | ((uint(i.z) & 0x3FFu) << 20);
    return uintBitsToFloat(r);
}
""";

    private static int HostIndex(uint guestIndex) => guestIndex < 14 ? (int)guestIndex + 1 : DefaultUniformHostIndex;

    /// <summary>Where each guest uniform buffer lives inside the stage's storage buffer (independent of hints).</summary>
    /// <summary>Uniform buffers larger than this are read in place (see <see cref="UniformBufferSlot.Mapped"/>).</summary>
    public const int MappedSlotThreshold = 64 * 1024;
    /// <summary>Address bit that routes a memory load to the mapped-memory buffer instead of the uniform data.</summary>
    public const uint MappedFlag = 0x40000000;

    public static (List<UniformBufferSlot> Slots, int Bytes) UniformLayout(GxpProgram program) => UniformLayout(ProgramInput.From(program));

    /// <summary>
    /// The bytes the program can read of each of its uniform slots (parallel to <paramref name="slots"/>), or null when
    /// it can read all of them. A program without a memory load instruction (VLDST) reads only the words the hardware
    /// preloads into its secondary attributes (<see cref="UniformBufferDesc.RegBlockSize"/>); the rest of a slot sized
    /// for out-of-range array indices (<see cref="UniformBufferDesc.EndsWithArray"/>) is unreachable. With any load, the
    /// address may be computed at run time, so every slot counts as read whole. A mapped slot's header is kept.
    /// </summary>
    public static int[]? ReadableSlotBytes(GxpProgram program, List<UniformBufferSlot> slots)
    {
        if (slots.Count == 0 || LoadsMemory(program, program.SecondaryProgramStart, program.SecondaryInstrCount)
            || LoadsMemory(program, program.PrimaryProgramStart, (int)program.PrimaryInstrCount))
        {
            return null;
        }

        int[] readable = new int[slots.Count];
        ProgramInput input = ProgramInput.From(program);
        for (int i = 0; i < slots.Count; i++)
        {
            UniformBufferSlot slot = slots[i];
            if (slot.Mapped)
            {
                readable[i] = slot.ByteSize;
                continue;
            }

            foreach (UniformBufferDesc uniformBufferDesc in input.UniformBuffers)
            {
                if (uniformBufferDesc.Index == slot.GuestIndex)
                {
                    long preloaded = Math.Min((long)uniformBufferDesc.RegBlockSize * 4, slot.ByteSize);
                    readable[i] = Math.Max(readable[i], (int)preloaded);
                }
            }
        }

        return readable;
    }

    private static bool LoadsMemory(GxpProgram program, int start, int count)
    {
        if (count < 0 || start < 0 || (long)start + (long)count * 8 > program.Data.Length)
        {
            return true; // not a real program (ReadCode): nothing is known of what it reads
        }

        for (int i = 0; i < count; i++)
        {
            if (UsseDecoder.Decode(program.ReadInstruction(start, i)).Op == UsseOp.VLDST)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Bytes of the per-draw uniform data of a stage with these slots, without the split slots when
    /// <see cref="SplitUniformSlots"/> (else the whole layout).</summary>
    public static int DataBytes(List<UniformBufferSlot> slots)
    {
        int n = 0;
        foreach (UniformBufferSlot uniformBufferSlot in slots)
        {
            if (!uniformBufferSlot.IsSplit)
            {
                n = Math.Max(n, uniformBufferSlot.DataOffset + uniformBufferSlot.ByteSize);
            }
        }

        return n;
    }

    /// <summary>A slot is read in place: the only memory a store of the program can land in (the rest of the uniform data is a
    /// per-draw copy).</summary>
    internal static bool HasMappedSlot(List<UniformBufferSlot> slots) => slots.Exists(slot => slot.Mapped);

    private static (List<UniformBufferSlot> Slots, int Bytes) UniformLayout(ProgramInput input)
    {
        var sizes = new SortedDictionary<int, (uint Size, uint Guest)>();
        foreach (UniformBufferDesc uniformBufferDesc in input.UniformBuffers)
        {
            if (uniformBufferDesc.Index >= 15)
            {
                continue;
            }

            sizes[HostIndex(uniformBufferDesc.Index)] = ((uniformBufferDesc.Size + 3) / 4, uniformBufferDesc.Index);
        }
        var slots = new List<UniformBufferSlot>();
        int lastBase = 0, splits = 0, compact = 0;
        foreach ((int _, (uint sz, uint guest)) in sizes)
        {
            long bytes = (long)sz * 16;
            if (bytes > MappedSlotThreshold)
            {
                slots.Add(new UniformBufferSlot(guest, lastBase, 16, true, (int)Math.Min(bytes, int.MaxValue)) { CompactOffset = compact });
                lastBase += 16;
                compact += 16;
                continue;
            }
            int split = guest < 14 && bytes >= SplitSlotMinBytes && splits < SplitSlotsPerStage ? splits++ : -1;
            slots.Add(new UniformBufferSlot(guest, lastBase, (int)bytes, Split: split) { CompactOffset = split >= 0 ? -1 : compact });
            lastBase += (int)bytes;
            if (split < 0)
            {
                compact += (int)bytes;
            }
        }
        return (slots, lastBase);
    }

    /// <summary>
    /// <c>vec4 fetch4(int addr)</c>: the four words <c>fetchMemory</c> reads at addr, addr + 4, addr + 8 and addr + 12.
    /// A 16-byte aligned address whose four words lie inside one binding reads them behind one bounds test from that
    /// binding's own uint array (one block per binding: a second uvec4 block on the same set and binding aliases it,
    /// and MoltenVK refuses that in vkCreateGraphicsPipelines); any other address goes word by word through
    /// fetchMemory, so the values are the same in both cases. The bindings are tested in fetchMemory's order (split
    /// slots, the mapped memory, the uniform data). A program that stores to the mapped memory reads it word by word;
    /// a flagged address never passes the uniform data's bounds test.
    /// </summary>
    internal static string VectorFetch(bool vertex, bool hasUb, bool mappedView, IReadOnlyList<UniformBufferSlot> splitSlots)
    {
        var text = new StringBuilder();
        const string Fallback = "return vec4(fetchMemory(addr), fetchMemory(addr + 4), fetchMemory(addr + 8), fetchMemory(addr + 12));";
        if (!hasUb)
        {
            text.AppendLine("vec4 fetch4(int addr) { " + Fallback + " }");
            return text.ToString();
        }

        var body = new StringBuilder("if ((addr & 15) == 0) { ");
        foreach (UniformBufferSlot slot in splitSlots)
        {
            body.Append($"if ((addr & 0x{SplitFlag(slot.Split):X}) != 0) {{ uint j = uint(addr & 0x{SplitFlag(0) - 1:X}) >> 4; " +
                        $"if (j < {slot.ByteSize / 16}u) {{ {QuadRead($"us{slot.Split}", "j")} }} }} else ");
        }

        if (mappedView)
        {
            body.Append($"if ((addr & 0x{MappedFlag:X}) != 0) {{ uint j = uint(addr & 0x{MappedFlag - 1:X}) >> 4; " +
                        $"if (j < (uint(mem.length()) >> 2)) {{ {QuadRead("mem", "j")} }} }} else ");
        }

        body.Append($"{{ uint i = uint(addr) >> 4; if (i < (uint(ub.length()) >> 2)) {{ {QuadRead("ub", "i")} }} }} }} ");
        text.AppendLine("vec4 fetch4(int addr) { " + body + Fallback + " }");
        return text.ToString();
    }

    /// <summary>The return of the four words of quad <paramref name="quad"/> of the uint array <paramref name="array"/>.</summary>
    private static string QuadRead(string array, string quad) =>
        $"uint w = {quad} << 2; return uintBitsToFloat(uvec4({array}[w], {array}[w + 1u], {array}[w + 2u], {array}[w + 3u]));";

    /// <summary>The values of every <see cref="ShaderOptions"/> field a generation on this thread reads now
    /// (<see cref="CaptureDeviceOptions"/>), as one option word (not a read).</summary>
    public static ulong CurrentOptionWord() => OptionWord(CaptureDeviceOptions());

    /// <summary>The option word of a generation with <paramref name="options"/> (the shader cache key fields).</summary>
    public static ulong OptionWord(in DeviceOptions options) =>
        (options.PerSampleFramebufferFetch ? ShaderOptions.PerSampleFramebufferFetch : 0)
        | (options.LowerDynamicIndexing ? ShaderOptions.LowerDynamicIndexing : 0)
        | (ulong)options.FarPlane << 2
        | (options.VertexStores ? ShaderOptions.VertexStores : 0)
        | (options.FragmentStores ? ShaderOptions.FragmentStores : 0)
        | (options.RelaxHalfPrecision ? ShaderOptions.RelaxHalfPrecision : 0)
        | (options.UncheckedUniformLoads ? ShaderOptions.UncheckedUniformLoads : 0)
        | (options.SplitUniformSlots ? ShaderOptions.SplitUniformSlots : 0)
        | (options.VectorLoads ? ShaderOptions.VectorLoads : 0)
        | (ulong)s_faceRegister << 10
        | (s_pixelPositionRegisters ? ShaderOptions.PixelPositionRegisters : 0)
        | (s_earlyTestsWithStores ? ShaderOptions.EarlyTestsWithStores : 0);

    /// <summary>GLSL and metadata of a program translated with the process default options, with the options its
    /// translation read (<see cref="GeneratedShader.OptionsRead"/>). Thread-safe: the reads are recorded per thread.</summary>
    /// <summary>
    /// Where each component of a vertex program's output position comes from (x, y, z, w), or null when the program is
    /// not a vertex program or no component is known. Translates the program once more with default hints (the
    /// position does not depend on them); callers cache the answer per program.
    /// </summary>
    public static ValueSource?[]? PositionSources(GxpProgram program) => PositionSources(program, out _);

    /// <summary>The same, with the byte offset in the draw's vertex uniform data of each uniform word the sources name
    /// (<see cref="GeneratedShader.UniformWordOffsets"/>).</summary>
    public static ValueSource?[]? PositionSources(GxpProgram program, out IReadOnlyDictionary<int, int> uniformWordOffsets)
    {
        uniformWordOffsets = new Dictionary<int, int>();
        if (!program.IsVertex)
        {
            return null;
        }

        GeneratedShader shader = GenerateGlsl(program, new ShaderHints([], [], 0x00000000, false, 0), spirvDirect: false);
        uniformWordOffsets = shader.UniformWordOffsets;
        return shader.PositionSources;
    }

    public static GeneratedShader Generate(GxpProgram program, ShaderHints hints) => GenerateTracked(program, hints, spirvDirect: false);

    private static GeneratedShader GenerateTracked(GxpProgram program, ShaderHints hints, bool spirvDirect)
    {
        ShaderOptions.BeginTracking();
        GeneratedShader shader;
        ulong read;
        try
        {
            shader = GenerateGlsl(program, hints, spirvDirect);
        }
        finally
        {
            read = ShaderOptions.EndTracking(); // also when the translation throws
        }

        shader.OptionsRead = read;
        shader.OptionValues = CurrentOptionWord() & shader.OptionsRead;
        return shader;
    }

    /// <summary><see cref="Generate(GxpProgram, ShaderHints)"/> with a renderer's own options instead of the process
    /// defaults: they hold for this thread for the whole translation and nothing process-wide changes.</summary>
    /// <param name="spirvDirect">also write the shader's SPIR-V from the translation (<see cref="GeneratedShader.Spirv"/>),
    /// without a GLSL compiler, when everything in it is covered. The GLSL does not depend on it, so it is no device
    /// option: the shader pack tells the two paths apart by the compiler part of its key.</param>
    public static GeneratedShader Generate(GxpProgram program, ShaderHints hints, in DeviceOptions options, bool spirvDirect = false)
    {
        bool outerScoped = s_threadScoped;
        DeviceOptions outerOptions = s_threadOptions;
        s_threadOptions = options;
        Interlocked.Increment(ref s_scopedGenerations);
        s_threadScoped = true;
        try
        {
            return GenerateTracked(program, hints, spirvDirect);
        }
        finally
        {
            s_threadOptions = outerOptions;
            s_threadScoped = outerScoped;
            Interlocked.Decrement(ref s_scopedGenerations);
        }
    }

    /// <summary>
    /// A vertex program's SA words <paramref name="start"/>.. copied from the draw's uniform data at
    /// <paramref name="dataOffset"/>.. (not a guest-mapped buffer): the translator follows them into the output position
    /// and the renderer reads them from the draw (<see cref="GeneratedShader.UniformWordOffsets"/>).
    /// </summary>
    private static void MarkUniformWords(UsseTranslator translator, GeneratedShader result, bool fromDrawData, int start, int count, int dataOffset)
    {
        if (!fromDrawData)
        {
            return;
        }

        for (int k = 0; k < count; k++)
        {
            translator.SetUniformWord(start + k);
            result.UniformWordOffsets[start + k] = dataOffset + k * 4;
        }
    }

    private static GeneratedShader GenerateGlsl(GxpProgram program, ShaderHints hints, bool spirvDirect)
    {
        bool vertex = program.IsVertex;
        var input = ProgramInput.From(program);
        SpirvEmitter? direct = spirvDirect ? new SpirvEmitter { Vertex = vertex } : null;
        var t = new UsseTranslator(program, direct) { FixesInvalidReads = spirvDirect };
        var result = new GeneratedShader { Glsl = "", IsVertex = vertex };
        var decl = new StringBuilder();
        string stagePrefix = vertex ? "vtex" : "ftex";
        int texSet = vertex ? 1 : 2;

        // ---- uniform buffers packed into one SSBO
        (List<UniformBufferSlot>? slots, int lastBase) = UniformLayout(input);
        var bufferBase = slots.ToDictionary(s => HostIndex(s.GuestIndex), s => (Base: s.DataOffset, Guest: s.GuestIndex, s.Mapped, Split: s.IsSplit ? s.Split : -1, Size: s.ByteSize));
        var splitSlots = slots.Where(s => s.IsSplit).ToList();
        if (slots.Exists(s => s.Split >= 0))
        {
            // only a layout with a slot to split reads differently with the option (UniformBufferSlot.DataOffset)
            ShaderOptions.NoteRead(ShaderOptions.SplitUniformSlots);
        }

        result.UniformBuffers.AddRange(slots);
        int fullBytes = lastBase;
        if (SplitUniformSlotsUntracked)
        {
            lastBase = DataBytes(slots);
        }

        result.UniformBytes = lastBase;
        bool hasUb = fullBytes > 0;
        bool hasMapped = HasMappedSlot(slots); // (a mapped slot has its header in the uniform data: hasUb too)
        direct?.UseMemory(vertex, hasUb, hasMapped, splitSlots);
        if (hasUb)
        {
            decl.AppendLine($"layout(std430, set = 0, binding = {(vertex ? 0 : 1)}) readonly restrict buffer UniformData {{ uint ub[]; }};");
            // split slots: their own bindings, bound to the slot's bytes (the renderer binds exactly the slot's size, so the
            // bound is that constant). Not length(): on Intel's Windows driver 31.0.101.4502 it gave 64 in the vertex
            // stage for a 4096-word slot, and Killzone: Mercenary's weapon read zeros and was not drawn
            var split = new StringBuilder();
            foreach (UniformBufferSlot? uniformBufferSlot in splitSlots)
            {
                decl.AppendLine($"layout(std430, set = 0, binding = {SplitBinding(vertex, uniformBufferSlot.Split)}) readonly restrict buffer SplitData{uniformBufferSlot.Split} {{ uint us{uniformBufferSlot.Split}[]; }};");
                split.Append($"if ((addr & 0x{SplitFlag(uniformBufferSlot.Split):X}) != 0) {{ uint j = uint(addr & 0x{SplitFlag(0) - 1:X}) >> 2; return j < {uniformBufferSlot.ByteSize / 4}u ? uintBitsToFloat(us{uniformBufferSlot.Split}[j]) : 0.0; }} ");
            }
            if (hasMapped)
            {
                decl.AppendLine($"layout(std430, set = 0, binding = {(vertex ? 2 : 3)}) readonly restrict buffer MappedData {{ uint mem[]; }};");
                decl.AppendLine($"float fetchMemory(int addr) {{ {split}if ((addr & 0x{MappedFlag:X}) != 0) {{ uint j = uint(addr & 0x{MappedFlag - 1:X}) >> 2; " +
                                "return j < uint(mem.length()) ? uintBitsToFloat(mem[j]) : 0.0; } " +
                                "uint i = uint(addr) >> 2; return i < uint(ub.length()) ? uintBitsToFloat(ub[i]) : 0.0; }");
            }
            else
            {
                decl.AppendLine($"float fetchMemory(int addr) {{ {split}uint i = uint(addr) >> 2; return i < uint(ub.length()) ? uintBitsToFloat(ub[i]) : 0.0; }}");
            }
        }
        else
        {
            decl.AppendLine("float fetchMemory(int addr) { return 0.0; }");
        }

        // ---- samplers
        var samplerVars = new Dictionary<uint, UsseTranslator.SamplerUse>();
        uint unnamedCubes = spirvDirect ? program.UnnamedCubeSamplers : 0;
        UsseTranslator.SamplerUse SamplerFor(uint unit, bool cube)
        {
            if (samplerVars.TryGetValue(unit, out UsseTranslator.SamplerUse? s))
            {
                return s;
            }

            uint fmt = unit < hints.TextureFormats.Length ? hints.TextureFormats[unit] : 0x0C000000;
            bool readsTarget = !vertex && (fmt & RtReinterpretFlag) != 0; // of a 2D surface
            cube |= !readsTarget && unit < GxpProgram.TextureUnits && (unnamedCubes >> (int)unit & 1) != 0;
            bool reinterpreted = readsTarget && !cube;
            s = new UsseTranslator.SamplerUse($"{stagePrefix}{unit}", unit, cube, GxmFormats.TextureComponentType(fmt), GxmFormats.TextureComponentCount(fmt), reinterpreted);
            samplerVars[unit] = s;
            if (reinterpreted)
            {
                t.ReinterpretHints[unit] = fmt & RtReinterpretBits;
            }

            result.Textures.Add((unit, cube));
            return s;
        }
        foreach (SamplerDesc samplerDesc in input.Samplers)
        {
            SamplerFor(samplerDesc.Index, samplerDesc.IsCube);
        }

        // the critical section spans the whole program (begin/end once each, at the top level of main): from the
        // colour load to its store, every overlapping fragment of an earlier primitive has finished
        result.InterlockColor = !vertex && program.IsFragColorUsed && hints.FetchInterlock;
        if (result.InterlockColor)
        {
            t.Emitter.BeginPixelInterlock();
        }

        if (program.ThreadBufferCount > 0)
        {
            uint n = Math.Max(1, program.ThreadBufferCount / (4 * 4 * 4));
            t.Emitter.Comment($"thread buffer ({n} floats)");
            decl.AppendLine($"float thread_buffer[{n}];");
            direct?.UseThreadBuffer((int)n);
        }

        // ---- copy register-resident uniform blocks into SA
        t.Emitter.Context = "uniform buffers";
        UniformWord[] CopiedWords(int address, int first, int count, bool inRange)
        {
            // where fetchMemory(address + 4 * j) reads
            var words = new UniformWord[count];
            for (int k = 0; k < count; k++)
            {
                int at = address + (first + k) * 4;
                int split = splitSlots.FindIndex(slot => (at & SplitFlag(slot.Split)) != 0);
                words[k] = split >= 0 ? new UniformWord(SplitBinding(vertex, splitSlots[split].Split), (at & ((int)SplitFlag(0) - 1)) >> 2, false, (at & ((int)SplitFlag(0) - 1)) >> 2 >= splitSlots[split].ByteSize / 4)
                    : hasMapped && (at & MappedFlag) != 0 ? new UniformWord(vertex ? 2 : 3, (int)((at & (MappedFlag - 1)) >> 2), true, false)
                    : new UniformWord(vertex ? 0 : 1, at >> 2, !inRange, false);
            }

            return words;
        }

        foreach (UniformBufferDesc uniformBufferDesc in input.UniformBuffers)
        {
            if (uniformBufferDesc.Index >= 15 || uniformBufferDesc.RegBlockSize == 0)
            {
                continue;
            }

            int host = HostIndex(uniformBufferDesc.Index);
            if (!bufferBase.TryGetValue(host, out (int Base, uint Guest, bool Mapped, int Split, int Size) bb))
            {
                continue;
            }

            int count = (int)Math.Min(uniformBufferDesc.RegBlockSize, UsseTranslator.RegSaCount - uniformBufferDesc.RegStartOffset);
            if (count <= 0)
            {
                continue;
            }

            int start = (int)uniformBufferDesc.RegStartOffset;
            t.MaxSa = Math.Max(t.MaxSa, (start + count + 3) >> 2);
            // one statement per word: the loop's dynamic sa index kept the whole array in memory on Mali (stack
            // spills per fragment); constant indices let the compiler keep the words in registers and drop the unused
            // ones. Uncharted's gameplay lighting pass: 25 -> 15 ms on the Mali-G57 (bench, three programs).
            if (bb.Split >= 0)
            {
                // a split slot's words come from its own binding (bound to the slot's size: in range up to there)
                long splitBase = SplitFlag(bb.Split);
                bool uncheckedSplit = count * 4 <= bb.Size && UncheckedUniformLoads;
                for (int k = 0; k < count; k += 4)
                {
                    string copy = string.Join(" ", Enumerable.Range(k, Math.Min(4, count - k)).Select(j => $"sa[{(start + j) >> 2}].{"xyzw"[(start + j) & 3]} = " +
                        (uncheckedSplit ? $"uintBitsToFloat(us{bb.Split}[{j}]);" : $"fetchMemory({splitBase + j * 4});")));
                    t.Emitter.CopyUniforms(copy, start + k, CopiedWords((int)splitBase, k, Math.Min(4, count - k), uncheckedSplit));
                }
            }
            else
            {
                // the words of a copied slot are always inside the per-draw uniform data (UniformBytes long, the
                // renderer binds exactly that much): read without fetchMemory's bounds check (UncheckedUniformLoads)
                bool unchecked_ = !bb.Mapped && bb.Base + count * 4 <= lastBase && UncheckedUniformLoads;
                for (int k = 0; k < count; k += 4)
                {
                    string copy = string.Join(" ", Enumerable.Range(k, Math.Min(4, count - k)).Select(j => $"sa[{(start + j) >> 2}].{"xyzw"[(start + j) & 3]} = " +
                        (unchecked_ ? $"uintBitsToFloat(ub[{(bb.Base + j * 4) >> 2}]);" : $"fetchMemory({bb.Base + j * 4});")));
                    t.Emitter.CopyUniforms(copy, start + k, CopiedWords(bb.Base, k, Math.Min(4, count - k), unchecked_));
                }

                MarkUniformWords(t, result, vertex && !bb.Mapped, start, count, bb.Base);
            }
        }

        // ---- program inputs
        t.Emitter.Context = "program inputs";
        int inAllocated = 0;
        var literals = new List<(uint Offset, float Value)>();
        foreach (ProgramInputItem programInputItem in input.Inputs)
        {
            switch (programInputItem.Source)
            {
                case LiteralInputSource l:
                    literals.Add((programInputItem.Offset, l.Data));
                    break;
                case UniformBufferInputSource u:
                    if (u.Index == ProgramInput.TextureBuffer)
                    {
                        t.TextureBufferSaOffset = (int)programInputItem.Offset;
                        t.TextureBufferBase = (int)u.Base;
                    }
                    else if (u.Index == ProgramInput.LiteralBuffer)
                    {
                        t.LiteralBufferSaOffset = (int)programInputItem.Offset;
                        t.LiteralBufferBase = (int)u.Base;
                    }
                    else if (u.Index == ProgramInput.ThreadBuffer)
                    {
                        t.ThreadBufferSaOffset = (int)programInputItem.Offset;
                        t.ThreadBufferBase = (int)u.Base;
                    }
                    else
                    {
                        int host = HostIndex(u.Index);
                        bool found = bufferBase.TryGetValue(host, out (int Base, uint Guest, bool Mapped, int Split, int Size) bb);
                        var reg = Operand.Make(3);
                        reg.Bank = Bank.SecAttr;
                        reg.Num = (int)programInputItem.Offset;
                        reg.Type = DataType.Int32;
                        if (found && bb.Mapped)
                        {
                            // runtime base (flag | offset in the mapped-memory buffer) written into the slot header by the renderer
                            Val pointer = t.Emitter.BufferWord($"ub[{bb.Base / 4}]", vertex ? 0 : 1, bb.Base / 4);
                            t.Store(reg, t.Emitter.Apply(ShaderOp.Add, 'i', 1, t.Emitter.Convert(pointer, 'i'), Number(t.Emitter, 'i', (int)u.Base)), 1);
                        }
                        else if (found && bb.Split >= 0)
                        {
                            // a split slot: its own binding, selected by the address flag
                            long baseAddr = SplitFlag(bb.Split) + u.Base;
                            t.Store(reg, t.Emitter.Constant(baseAddr.ToString(), 'i', (uint)baseAddr, isName: baseAddr >= 0), 1);
                            t.ConstantPointerWords.Add(reg.Num);
                        }
                        else
                        {
                            int baseAddr = (found ? bb.Base : 0) + (int)u.Base;
                            t.Store(reg, t.Emitter.Constant(baseAddr.ToString(), 'i', (uint)baseAddr, isName: baseAddr >= 0), 1);
                            t.ConstantPointerWords.Add(reg.Num);
                        }
                    }
                    break;
                case DependentSamplerInputSource ds:
                {
                    UsseTranslator.SamplerUse s = SamplerFor(ds.Index, input.Samplers.FirstOrDefault(x => x.Index == ds.Index)?.IsCube ?? false);
                    t.Samplers[(int)programInputItem.Offset] = s;
                    break;
                }
                case AttributeInputSource a when vertex:
                {
                    var reg = Operand.Make(3);
                    reg.Bank = Bank.PrimAttr;
                    reg.Num = (int)programInputItem.Offset;
                    reg.Type = programInputItem.Type;
                    if (a.Semantic == 15 || a.Semantic == 16)
                    {
                        reg.Type = DataType.UInt32;
                        t.Store(reg, t.Emitter.Convert(t.Emitter.BuiltIn(a.Semantic == 15 ? ShaderBuiltIn.VertexIndex : ShaderBuiltIn.InstanceIndex), 'u'), 1);
                        break;
                    }
                    int location = inAllocated / 4;
                    int n = (int)(programInputItem.ArraySize * programInputItem.ComponentCount);
                    if (a.RegFormat)
                    {
                        // register-format attribute: the hardware copies the raw stream bytes into the PA registers
                        // (one byte / half per component, packed), whatever the stream's declared format
                        int ts = GxpProgram.TypeSize(programInputItem.Type);
                        int comps = programInputItem.Type == DataType.C10 ? (n * 10 + 7) / 8 : Math.Max(n, 1);
                        if (ts >= 4)
                        {
                            EmitUntypedAttribute(t, decl, result, reg, a.Index, location, comps, 4);
                        }
                        else
                        {
                            EmitRawAttribute(t, decl, result, reg, a.Index, location, comps, ts);
                        }

                        inAllocated += (comps + 3) / 4 * 4;
                        break;
                    }
                    (uint RegIndex, int ComponentCount, byte Format) hint = hints.Attributes.FirstOrDefault(h => h.RegIndex == programInputItem.Offset);
                    if (hint.Format == AttributeFormatUntyped && hint.ComponentCount > 0)
                    {
                        EmitUntypedAttribute(t, decl, result, reg, a.Index, location, hint.ComponentCount);
                        inAllocated += (hint.ComponentCount + 3) / 4 * 4;
                        break;
                    }
                    if ((hint.Format & ByteFetchFlag) != 0 && hint.ComponentCount > 0)
                    {
                        int k = EmitByteFetchAttribute(t, decl, result, reg, a.Index, location, n, (byte)(hint.Format & ~ByteFetchFlag), hint.ComponentCount);
                        inAllocated += k * 4;
                        break;
                    }
                    EmitAttribute(t, decl, result, reg, a.Index, location, n, hintCount: hint.ComponentCount);
                    inAllocated += (n + 3) / 4 * 4;
                    break;
                }
            }
        }

        if (vertex && inAllocated == 0 && program.PrimaryRegCount != 0)
        {
            result.AttributeFallback = true;
            for (int i = 0; i < hints.Attributes.Length; i++)
            {
                (uint regIndex, int cc, byte _) = hints.Attributes[i];
                var reg = Operand.Make(3);
                reg.Bank = Bank.PrimAttr;
                reg.Num = (int)regIndex;
                reg.Type = DataType.F32;
                int arr = Math.Max(1, (cc + 3) >> 2);
                EmitAttribute(t, decl, result, reg, regIndex, i, arr * 4, forceArray: arr > 1);
            }
        }

        foreach ((uint off, float val) in literals)
        {
            var reg = Operand.Make(3);
            reg.Bank = Bank.SecAttr;
            reg.Num = (int)off;
            reg.Type = DataType.F32;
            t.Store(reg, t.Literal(val), 1);
        }

        if (!vertex)
        {
            EmitFragmentInputs(program, hints, t, decl, result, SamplerFor);
        }

        // ---- the programs: secondary (sample-rate) phase first, then primary
        // a vertex program's outputs start at zero; a fragment program's output registers are not cleared: they may
        // hold the word an earlier program of the scene left in the tile (TileWord1), loaded before this point
        if (vertex)
        {
            t.Emitter.ClearBank(Bank.Output);
        }
        // Temporaries start at zero: programs write parts of a register (a 16-bit VBW into the low half) and read the
        // whole word back; an uninitialised GLSL local made those upper bits undefined (driver-dependent garbage that
        // changed every frame: Tearaway's skinned meshes indexed bone matrices far out of range).
        t.Emitter.ClearBank(Bank.Temp);
        t.Emitter.ClearBank(Bank.FpInternal);
        t.Emitter.ClearIndexRegisters();
        if (program.SecondaryInstrCount > 0)
        {
            t.TranslateProgram(ReadCode(program, program.SecondaryProgramStart, program.SecondaryInstrCount), true);
        }

        if (program.PrimaryInstrCount > 0)
        {
            t.TranslateProgram(ReadCode(program, program.PrimaryProgramStart, (int)program.PrimaryInstrCount), false);
        }

        t.Emitter.Context = vertex ? "vertex outputs" : "colour output";
        if (vertex)
        {
            result.MeasuresPositionRange = EmitVertexFinalize(program, t, decl, hints.VaryingMask, hints.ScaledPointSize, hints.TexcoordRemap,
                hints.PositionRange, hints.FragmentClip);
            result.PositionSources = t.PositionSources;
        }
        else
        {
            if (hints.FragmentClip != 0)
            {
                Val clipped = EmitFragmentClip(hints.FragmentClip, t, decl);
                direct?.DropStoresWhere(clipped);
            }

            EmitFragmentFinalize(program, hints, t, decl, result);
        }

        if (!vertex && FarPlane == FarPlaneClip.Discard)
        {
            // the far-plane clip without gl_ClipDistance, after everything else: texture derivatives stay in uniform
            // control flow, the fragment's outputs are dropped with it
            decl.AppendLine("layout(location = 14) in float v_FarClip;");
            t.Emitter.Context = "far plane discard";
            t.Emitter.Discard(Outside(t, FarClipInput(t.Emitter)));
        }

        if (result.InterlockColor)
        {
            t.Emitter.Context = "colour output";
            Val colour = result.RawColorBits != 0 ? t.Emitter.Global("out_raw", 'u', 4)
                : hints.InterlockSrgb ? LinearToSrgb(t, t.Emitter.Global("out_color", 'f', 4))
                : t.Emitter.Global("out_color", 'f', 4);
            t.Emitter.EndPixelInterlock(InterlockImage(hints, result), colour);
        }

        result.WritesDepth = t.UsesFragDepth;
        // a clipped fragment must not have written its depth: the tests stay after the shader, as with the program's own discard
        bool clipsFragments = !vertex && hints.FragmentClip != 0;
        result.InterlockEarlyTests = result.InterlockColor && !t.UsesFragDepth && !t.UsesDiscard && !clipsFragments && FarPlane != FarPlaneClip.Discard;
        if (t.WritesMemory)
        {
            // stores land in the mapped-memory buffer only (the uniform data is a per-draw copy); without a mapped slot
            // the program has no pointer the renderer can keep, so its stores do nothing
            if (hasMapped)
            {
                decl.Replace("readonly restrict buffer MappedData", "restrict buffer MappedData");
                // the program runs for the fragments the user clip planes cut, until the discard: they store nothing
                string inside = clipsFragments ? "if (clippedFragment()) return; " : "";
                decl.AppendLine($"void storeMemory(int addr, float v) {{ {inside}if ((addr & 0x{MappedFlag:X}) != 0) {{ uint j = uint(addr & 0x{MappedFlag - 1:X}) >> 2; " +
                                "if (j < uint(mem.length())) mem[j] = floatBitsToUint(v); } }");
                // 16- and 8-bit stores (VLDST INT16/INT8) replace their bytes of the little-endian word and keep the
                // others, which another invocation may be storing at the same time (two atomics, no read-modify-write)
                foreach ((int bits, string name, uint lane) in new[] { (16, "storeMemory16", 2u), (8, "storeMemory8", 3u) })
                {
                    uint valueMask = (1u << bits) - 1;
                    decl.AppendLine($"void {name}(int addr, int v) {{ {inside}if ((addr & 0x{MappedFlag:X}) != 0) {{ uint b = uint(addr & 0x{MappedFlag - 1:X}); uint j = b >> 2; " +
                                    $"if (j < uint(mem.length())) {{ uint sh = (b & {lane}u) * 8u; atomicAnd(mem[j], ~(0x{valueMask:X}u << sh)); " +
                                    $"atomicOr(mem[j], (uint(v) & 0x{valueMask:X}u) << sh); }} }} }}");
                }
                result.WritesMemory = true;
            }
            else
            {
                decl.AppendLine("void storeMemory(int addr, float v) { }");
                decl.AppendLine("void storeMemory16(int addr, int v) { }");
                decl.AppendLine("void storeMemory8(int addr, int v) { }");
                result.Warnings.Add("buffer store without a mapped uniform buffer (dropped)");
            }
        }

        if (t.UsesVectorLoads)
        {
            decl.Append(VectorFetch(vertex, hasUb, hasMapped && !result.WritesMemory, splitSlots));
        }

        // ---- assemble
        var sb = new StringBuilder();
        sb.AppendLine("#version 450");
        if (result.InterlockColor)
        {
            sb.AppendLine("#extension GL_ARB_fragment_shader_interlock : require");
            // (per sample in a multisampled scene: each sample invocation reads and writes its own sample in order)
            sb.AppendLine(hints.InterlockSamples ? "layout(sample_interlock_ordered) in;" : "layout(pixel_interlock_ordered) in;");
            // The colour is an image store, a side effect: without early fragment tests Vulkan runs the depth/stencil
            // tests after the shader, and a fragment that fails them has still stored its colour (the depth test only
            // held back the depth write). On the Vita the hidden-surface removal tests every fragment before its program
            // runs, so an occluded fragment never blends: Persona 4 Golden's Velvet Room clouds (depth LESS, no write,
            // drawn after the car's walls) showed over the walls on both sides instead of only through the windows.
            // A program that discards or writes its depth keeps the late tests (an early depth write would land for
            // fragments it kills); those still blend where occluded (no case seen).
            if (result.InterlockEarlyTests)
            {
                sb.AppendLine("layout(early_fragment_tests) in;");
            }
        }

        if (!vertex && result.WritesMemory)
        {
            // A store is a side effect: without early_fragment_tests Vulkan tests depth and stencil after the shader, and
            // a fragment that fails has already stored. A program that discards or writes its depth keeps the late tests
            // (an early depth write would land for the fragments it kills).
            // The option is read for every storing program: its bit tells a cached record of this rule from an older one.
            bool early = EarlyTestsWithStores && !result.WritesDepth && !t.UsesDiscard && !clipsFragments && FarPlane != FarPlaneClip.Discard;
            result.TestsEarly = early || result.InterlockEarlyTests;
            if (early && !result.InterlockEarlyTests)
            {
                sb.AppendLine("layout(early_fragment_tests) in;");
            }
        }

        sb.AppendLine($"// gxp {program.Hash:X16} ({(vertex ? "vertex" : "fragment")}) vo1 0x{program.VertexOutputs1:X8} vo2 0x{program.VertexOutputs2:X8}" +
                      (vertex ? "" : $" out {program.OutputParamType}x{program.OutputCompCount} start {program.FragmentOutputStart} surface 0x{hints.ColorFormat:X8} flags 0x{program.Flags:X8}" +
                                (hints.OutputRegisterFormat != 0 ? $" outreg {hints.OutputRegisterFormat}" : "")));
        if (result.UniformBuffers.Count > 0)
        {
            sb.AppendLine("// ub " + string.Join(" ", result.UniformBuffers.Select(s => $"[{s.GuestIndex}]@{s.ByteOffset}+{s.ByteSize}{(s.Mapped ? "M" : "")}")));
        }

        sb.AppendLine(PushConstants);
        foreach (UsseTranslator.SamplerUse s in samplerVars.Values)
        {
            sb.AppendLine($"layout(set = {texSet}, binding = {s.Index}) uniform {(s.IsCube ? "samplerCube" : "sampler2D")} {s.GlslName};");
        }

        foreach (UsseTranslator.SamplerUse s in samplerVars.Values)
        {
            if (s.Reinterpreted)
            {
                sb.Append(RtFetchHelper(s.RtFetchName, s.GlslName, hints.TextureFormats[s.Index]));
            }
        }

        sb.Append(decl);
        // every register an instruction names with a constant index is in its array (a GLSL constant index past the
        // array does not compile: the whole draw was lost); a dynamic index (Track(255)) covers 64 registers
        int Size(int max, int min) => Math.Max(max + 1, min);
        // the primary attributes start at zero: the fixed-function loads (varyings, non-dependent texture reads) fill
        // only the components their format has, and the program may read the rest of the registers they were given
        // (a one-component U8 texture read into four F32 registers, output as F32x4). A GLSL private variable
        // without an initializer is undefined: most drivers hand out zeros, MoltenVK (SPIRV-Cross to Metal) whatever
        // the GPU registers held, which came out as random NaN/huge colours on the macOS CI.
        int paSize = Size(t.MaxPa, 8);
        sb.AppendLine($"vec4 pa[{paSize}] = vec4[{paSize}]({string.Join(", ", Enumerable.Repeat("vec4(0.0)", paSize))});");
        // Secondary attributes start at zero too. On the console an SA register holds only what the program's
        // containers (register-resident uniform buffers), literals and secondary program load into it; programs also
        // read registers none of them fills (whatever an earlier task left there; past the program's
        // SecondaryRegCount they are not even allocated to it) and overwrite the result. Undefined in GLSL as well,
        // NVIDIA's compiler let that garbage reach unrelated results: the Amazing Spider-Man pause menu's skinned glass
        // shards (vertex program 5B4A21A875593F98: containers fill sa[0-21], its secondary program sa[22].xzw, 92 SA
        // words allocated; it reads sa[22].y and sa[23]) landed somewhere else on every run and their depth hid the
        // menu text in some frames. Zero is the deterministic choice (Vita3K leaves its SA bank undefined as well).
        int saSize = Size(t.MaxSa, 8);
        sb.AppendLine($"vec4 sa[{saSize}] = vec4[{saSize}]({string.Join(", ", Enumerable.Repeat("vec4(0.0)", saSize))});");
        int tempSize = Size(t.MaxTemp, 8), outSize = Size(t.MaxOut, vertex ? 16 : 8), internalSize = Size(t.MaxFi, 8);
        sb.AppendLine($"vec4 r[{tempSize}];");
        sb.AppendLine($"vec4 o[{outSize}];");
        sb.AppendLine($"vec4 fi[{internalSize}];");
        sb.AppendLine("bool p[4] = bool[4](false, false, false, false);");
        sb.AppendLine("int idx[2];");
        if (t.DynBanks.Count > 0)
        {
            sb.Append(DynHelpers(t.DynBanks));
        }

        sb.AppendLine(Helpers);
        sb.AppendLine("void main() {");
        sb.Append(t.Body);
        sb.AppendLine("}");
        foreach (string w in t.Warnings)
        {
            result.Warnings.Add(w);
        }

        foreach (string w in direct?.LeftOut ?? [])
        {
            result.Warnings.Add(w);
        }

        foreach (string w in t.UnsupportedInstructions)
        {
            result.UnsupportedInstructions.Add(w);
        }

        result.GlobalRegistersRead.UnionWith(t.GlobalRegistersRead);

        string glsl = sb.ToString();
        // RelaxHalf only changes shaders with half values (unpacked halves, a half/8-bit colour output)
        if (MayRelaxHalf(glsl) && RelaxHalfPrecision)
        {
            glsl = RelaxHalf(glsl);
            direct?.NotCovered("half precision");
        }

        direct?.EarlyTests = result.InterlockEarlyTests || result.TestsEarly;
        long spirvStart = System.Diagnostics.Stopwatch.GetTimestamp();
        byte[]? spirv = direct?.Build(vertex, new Dictionary<Bank, int>
        {
            [Bank.PrimAttr] = paSize,
            [Bank.SecAttr] = saSize,
            [Bank.Temp] = tempSize,
            [Bank.Output] = outSize,
            [Bank.FpInternal] = internalSize,
        }, result.TestsEarly);
        long spirvTicks = spirv == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp() - spirvStart;

        return new GeneratedShader
        {
            Glsl = glsl,
            Spirv = spirv,
            NoModuleReason = direct?.Unsupported,
            SpirvTicks = spirvTicks,
            IsVertex = vertex,
            UniformBytes = result.UniformBytes,
            UsesFragColor = result.UsesFragColor,
            WritesDepth = result.WritesDepth,
            RawColorBits = result.RawColorBits,
            TileWord1 = result.TileWord1,
            FetchesRawWords = result.FetchesRawWords,
            InterlockColor = result.InterlockColor,
            InterlockEarlyTests = result.InterlockEarlyTests,
            TestsEarly = result.TestsEarly,
            Warnings = result.Warnings,
            WritesMemory = result.WritesMemory,
            PositionSources = result.PositionSources,
            MeasuresPositionRange = result.MeasuresPositionRange,
        }.CopyLists(result);
    }

    private static GeneratedShader CopyLists(this GeneratedShader dst, GeneratedShader src)
    {
        dst.VertexInputs.AddRange(src.VertexInputs);
        dst.UniformBuffers.AddRange(src.UniformBuffers);
        dst.Textures.AddRange(src.Textures);
        dst.UnsupportedInstructions.UnionWith(src.UnsupportedInstructions);
        dst.GlobalRegistersRead.UnionWith(src.GlobalRegistersRead);
        foreach (KeyValuePair<int, int> uniformWord in src.UniformWordOffsets)
        {
            dst.UniformWordOffsets[uniformWord.Key] = uniformWord.Value;
        }

        return dst;
    }

    private static ulong[] ReadCode(GxpProgram gxpProgram, int start, int count)
    {
        // a block that is not a real program (a GXP magic inside other data) can claim millions of instructions: every
        // instruction has to lie inside the program's bytes, as on the GPU, which only runs what was uploaded
        if (count < 0 || start < 0 || (long)start + (long)count * 8 > gxpProgram.Data.Length)
        {
            throw new InvalidDataException($"GXP program: {count} instructions at 0x{(uint)start:X} lie outside the 0x{gxpProgram.Data.Length:X}-byte program");
        }

        ulong[] code = new ulong[Math.Max(0, count)];
        for (int i = 0; i < code.Length; i++)
        {
            code[i] = gxpProgram.ReadInstruction(start, i);
        }

        return code;
    }

    private const byte AttributeFormatUntyped = 10; // SCE_GXM_ATTRIBUTE_FORMAT_UNTYPED

    /// <summary>
    /// UNTYPED attributes are copied into the parameter's registers as raw 32-bit words without conversion; the
    /// program then reads them with its own type (packed u8/s8/f16 ...). They are fetched as R32_UINT words.
    /// </summary>
    private static void EmitUntypedAttribute(UsseTranslator usseTranslator, StringBuilder decl, GeneratedShader result, Operand reg, uint regIndex, int location, int words, int rawSize = 0)
    {
        Operand raw = reg;
        raw.Type = DataType.UInt32;
        string name = $"in_attr{location}";
        int k = (words + 3) / 4;
        if (k == 1)
        {
            decl.AppendLine($"layout(location = {location}) in {(words == 1 ? "uint" : $"uvec{words}")} {name};");
            usseTranslator.Store(raw, usseTranslator.Emitter.Input(name, location, 'u', words, centroid: false), (1 << words) - 1);
        }
        else
        {
            decl.AppendLine($"layout(location = {location}) in uvec4 {name}[{k}];");
            for (int i = 0; i < k; i++)
            {
                usseTranslator.Store(raw, AttributeVector(usseTranslator.Emitter, name, location, 'u', i), 0b1111, i * 4);
            }
        }
        result.VertexInputs.Add(new VertexInputInfo(regIndex, location, 'u', Math.Min(words, 4), k, rawSize, rawSize > 0 ? words : 0));
    }

    /// <summary>Element <paramref name="index"/> of an attribute declared as an array of four-component vectors: each is the
    /// input of its own location.</summary>
    private static Val AttributeVector(IShaderEmitter emitter, string name, int location, char kind, int index) =>
        emitter.Input($"{name}[{index}]", location + index, kind, 4, centroid: false);

    /// <summary>Component <paramref name="index"/> of an attribute fetched as <paramref name="count"/> unsigned integers (more
    /// than four: an array of vectors).</summary>
    private static Val AttributeInteger(IShaderEmitter emitter, string name, int location, int count, int index) => emitter.Component(
        count <= 4 ? emitter.Input(name, location, 'u', count, centroid: false) : AttributeVector(emitter, name, location, 'u', index / 4), index % 4);

    /// <summary><paramref name="value"/> in the kind (f/i/u) of an attribute.</summary>
    private static Val Number(IShaderEmitter emitter, char kind, int value) => kind switch
    {
        'f' => emitter.Constant($"{value}.0", 'f', BitConverter.SingleToUInt32Bits(value)),
        'i' => emitter.Constant($"{value}", 'i', (uint)value),
        _ => emitter.Constant($"{value}u", 'u', (uint)value),
    };

    /// <summary>Unsigned integers side by side in one word, the first in the low <paramref name="bits"/>.</summary>
    private static Val Packed(IShaderEmitter emitter, IReadOnlyList<Val> parts, int bits)
    {
        Val packed = parts[0];
        string text = packed.E;
        for (int i = 1; i < parts.Count; i++)
        {
            Val shifted = emitter.Apply(ShaderOp.ShiftLeft, 'u', 1, parts[i], Number(emitter, 'i', i * bits));
            packed = emitter.Apply(ShaderOp.Or, 'u', 1, packed, shifted);
            text += $" | {shifted}";
        }

        return packed.As($"({text})");
    }

    /// <summary>Raw 8/16-bit register-format attribute: fetched as unsigned integers and packed into 32-bit PA registers.</summary>
    private static void EmitRawAttribute(UsseTranslator usseTranslator, StringBuilder decl, GeneratedShader result, Operand reg, uint regIndex, int location, int comps, int typeSize)
    {
        Operand raw = reg;
        raw.Type = DataType.UInt32;
        string name = $"in_attr{location}";
        int k = (comps + 3) / 4;
        if (k == 1)
        {
            decl.AppendLine($"layout(location = {location}) in {(comps == 1 ? "uint" : $"uvec{comps}")} {name};");
        }
        else
        {
            decl.AppendLine($"layout(location = {location}) in uvec4 {name}[{k}];");
        }

        IShaderEmitter emitter = usseTranslator.Emitter;
        int perWord = 4 / typeSize, bits = typeSize * 8;
        uint mask = typeSize == 1 ? 0xFFu : 0xFFFFu;
        int words = (comps + perWord - 1) / perWord;
        for (int w = 0; w < words; w++)
        {
            var parts = new List<Val>();
            for (int j = w * perWord; j < Math.Min(comps, (w + 1) * perWord); j++)
            {
                parts.Add(emitter.Apply(ShaderOp.And, 'u', 1, AttributeInteger(emitter, name, location, comps, j), emitter.Constant($"0x{mask:X}u", 'u', mask)));
            }
            usseTranslator.Store(raw, Packed(emitter, parts, bits), 1, w);
        }
        result.VertexInputs.Add(new VertexInputInfo(regIndex, location, 'u', Math.Min(comps, 4), k, typeSize, comps));
    }

    /// <summary>Set in a vertex hint's attribute format (bit 7; GXM formats are 0-10) when the attribute's address is not
    /// a multiple of its component size: it is fetched as bytes (<see cref="EmitByteFetchAttribute"/>).</summary>
    public const byte ByteFetchFlag = 0x80;

    /// <summary>Bytes per component of a GXM attribute format (U8/S8 and their normalised forms 1, 16-bit 2, F32 and
    /// untyped 4).</summary>
    public static int AttributeComponentBytes(byte gxmFormat) => (gxmFormat & 0x7F) switch
    {
        0 or 1 or 4 or 5 => 1,
        2 or 3 or 6 or 7 or 8 => 2,
        _ => 4,
    };

    /// <summary>Whether an attribute's address can be a non-multiple of its component size (its offset or its stream's
    /// stride), which Vulkan does not allow for vertex attribute formats.</summary>
    public static bool AttributeMisaligned(byte gxmFormat, int offset, int stride)
    {
        int cs = AttributeComponentBytes(gxmFormat);
        return cs > 1 && (offset % cs != 0 || stride % cs != 0);
    }

    /// <summary>
    /// A misaligned attribute (<see cref="ByteFetchFlag"/>). Vulkan requires a vertex attribute's address to be a multiple
    /// of its component size; GXM does not. God of War's character streams have a 19-byte stride with F16 attributes at
    /// offsets 3 and 11: NVIDIA read them anyway, Mali-G57 returned garbage (yellow, purple and blue patches on Kratos and
    /// the enemies). The attribute's bytes are fetched as R8 unsigned integers (no alignment needed, no copy) and each
    /// component is rebuilt with the conversion the hardware applies (F16, U16/S16 scaled or normalised, F32, untyped
    /// words); components the stream lacks read as 0, the fourth as 1. Aligned attributes keep their shaders. Returns
    /// the input locations used.
    /// </summary>
    private static int EmitByteFetchAttribute(UsseTranslator usseTranslator, StringBuilder decl, GeneratedShader result, Operand reg, uint regIndex, int location,
        int n, byte fmt, int count)
    {
        int cs = AttributeComponentBytes(fmt);
        count = Math.Clamp(count, 1, 4);
        int bytes = count * cs, k = (bytes + 3) / 4;
        string name = $"in_attr{location}";
        if (k == 1)
        {
            decl.AppendLine($"layout(location = {location}) in {(bytes == 1 ? "uint" : $"uvec{bytes}")} {name};");
        }
        else
        {
            decl.AppendLine($"layout(location = {location}) in uvec4 {name}[{k}];");
        }

        IShaderEmitter emitter = usseTranslator.Emitter;
        Val Bits(int c) => Packed(emitter, [.. Enumerable.Range(cs * c, cs).Select(i => AttributeInteger(emitter, name, location, bytes, i))], 8);
        char kind = GxpProgram.IsSigned(reg.Type) ? 'i' : GxpProgram.IsUnsigned(reg.Type) ? 'u' : 'f';
        if (fmt == AttributeFormatUntyped)
        {
            kind = 'u';
        }

        int dst = Math.Clamp(n, 1, 4);
        var comps = new List<Val>();
        for (int c = 0; c < dst; c++)
        {
            comps.Add(c < count ? AttributeValue(usseTranslator, Bits(c), kind, fmt) : Number(emitter, kind, c == 3 ? 1 : 0));
        }

        usseTranslator.Store(reg, emitter.Compose(comps, kind), (1 << dst) - 1);
        result.VertexInputs.Add(new VertexInputInfo(regIndex, location, 'u', Math.Min(bytes, 4), k, 1, bytes));
        return k;
    }

    /// <summary>One component of an attribute from its bits (<paramref name="bits"/>, unsigned), as the hardware converts format
    /// <paramref name="fmt"/> to a register of <paramref name="kind"/>.</summary>
    private static Val AttributeValue(UsseTranslator usseTranslator, Val bits, char kind, byte fmt)
    {
        IShaderEmitter emitter = usseTranslator.Emitter;
        Val sixteen = Number(emitter, 'i', 16);
        Val high = emitter.Convert(emitter.Apply(ShaderOp.ShiftLeft, 'u', 1, bits, sixteen), 'i').As($"int({bits} << 16)");
        Val signed = emitter.Apply(ShaderOp.ShiftRight, 'i', 1, high, sixteen);
        if (kind == 'i' && fmt is 3 or 7)
        {
            return signed;
        }

        if (kind != 'f' && fmt is 9 or 10 || kind == 'u' && fmt is 2 or 6)
        {
            return kind == 'u' ? bits : emitter.Convert(bits, 'i');
        }

        Val value = fmt switch
        {
            8 => emitter.Component(emitter.Apply(ShaderOp.UnpackHalf, 'f', 2, bits), 0).As($"unpackHalf2x16({bits}).x"),
            2 => emitter.Convert(bits, 'f'),
            3 => emitter.Convert(signed, 'f'),
            6 => emitter.Apply(ShaderOp.Divide, 'f', 1, emitter.Convert(bits, 'f'), usseTranslator.Literal(65535f)),
            7 => emitter.Apply(ShaderOp.Max, 'f', 1,
                emitter.Apply(ShaderOp.Divide, 'f', 1, emitter.Convert(signed, 'f'), usseTranslator.Literal(32767f)).As($"float({signed}) / 32767.0"), usseTranslator.Literal(-1f)),
            _ => emitter.Apply(ShaderOp.UintBitsToFloat, 'f', 1, bits),
        };
        return kind == 'f' ? value : emitter.Convert(value, kind);
    }

    private static void EmitAttribute(UsseTranslator usseTranslator, StringBuilder decl, GeneratedShader result, Operand reg, uint regIndex, int location, int n, bool forceArray = false, int hintCount = 0)
    {
        char kind = GxpProgram.IsSigned(reg.Type) ? 'i' : GxpProgram.IsUnsigned(reg.Type) ? 'u' : 'f';
        string vecT = kind switch
        {
            'i' => "ivec",
            'u' => "uvec",
            _ => "vec"
        };
        string scalarT = kind switch
        {
            'i' => "int",
            'u' => "uint",
            _ => "float"
        };
        string name = $"in_attr{location}";
        if (n <= 4 && !forceArray)
        {
            n = Math.Max(n, 1);
            decl.AppendLine($"layout(location = {location}) in {(n == 1 ? scalarT : vecT + n)} {name};");
            Val value = usseTranslator.Emitter.Input(name, location, kind, n, centroid: false);
            // 3-component 8/16-bit vertex formats may be fetched as 4 components: the 4th must read as 1
            if (n == 4 && hintCount == 3)
            {
                IShaderEmitter emitter = usseTranslator.Emitter;
                Val one = Number(emitter, kind, 1);
                value = emitter.Compose([emitter.Component(value, 0), emitter.Component(value, 1), emitter.Component(value, 2), one], kind)
                    .As($"{vecT}4({name}.xyz, {one})");
            }

            usseTranslator.Store(reg, value, (1 << n) - 1);
            result.VertexInputs.Add(new VertexInputInfo(regIndex, location, kind, n, 1));
        }
        else
        {
            int k = (n + 3) / 4;
            decl.AppendLine($"layout(location = {location}) in {vecT}4 {name}[{k}];");
            int stride = 4 * GxpProgram.TypeSize(reg.Type) / 4;
            for (int i = 0; i < k; i++)
            {
                usseTranslator.Store(reg, AttributeVector(usseTranslator.Emitter, name, location, kind, i), 0b1111, i * Math.Max(stride, 1));
            }

            result.VertexInputs.Add(new VertexInputInfo(regIndex, location, kind, 4, k));
        }
    }

    // ------------------------------------------------------------------ fragment inputs (create_fragment_inputs)

    private static void EmitFragmentInputs(GxpProgram program, ShaderHints hints, UsseTranslator usseTranslator, StringBuilder decl, GeneratedShader result,
        Func<uint, bool, UsseTranslator.SamplerUse> samplerFor)
    {
        var declared = new HashSet<int>();
        // Varyings are interpolated at the centroid of the covered samples. In a multisampled scene a fragment that
        // covers only some samples of its pixel is otherwise shaded at the pixel centre, which can lie outside the
        // primitive: the varyings are then extrapolated past the values the vertex shader produced. Killzone
        // Mercenary's lit scene programs map a per-vertex gloss (TEXCOORD3.w) to a specular exponent; extrapolated, it
        // turned negative, exp2(-|N.H| * exponent) overflowed F16 and an occasional edge fragment stored Inf/NaN into
        // the HDR target, which the luminance downsample spread to auto exposure and the post effects. The GXP
        // descriptors of those programs request centroid sampling (attribute_info bit 0x10, "_CENTROID" in Vita3K's
        // translator; full-screen post programs leave it clear), but the bit only accompanies texture coordinate
        // reads, so every varying is centroid: identical to centre sampling at 1x and in supersampled scenes, and
        // ignored by programs that run per sample (gl_SampleID), which are interpolated at the sample position.
        string Varying(int loc, string name)
        {
            if (declared.Add(loc))
            {
                decl.AppendLine($"layout(location = {loc}) centroid in vec4 {name};");
            }

            return name;
        }

        uint paOffset = 0;
        string?[] coords = new string?[11];
        var queries = new List<(UsseTranslator.SamplerUse S, int CoordIndex, int ProdPos, uint Dest, DataType Store)>();

        foreach (GxpAttributeDescriptor gxpAttributeDescriptor in program.FragmentAttributeDescriptors())
        {
            if ((gxpAttributeDescriptor.AttributeInfo & 0x4000F000) != 0xF000)
            {
                uint inputId = gxpAttributeDescriptor.AttributeInfo & 0x4000F000;
                DataType dtype = DataType.UInt8;
                uint inputType = gxpAttributeDescriptor.AttributeInfo & 0x30100000;
                bool isColor = inputId is 0xA000 or 0xB000;
                if (inputType == 0x20000000)
                {
                    dtype = DataType.F16;
                }
                else if (inputType == 0x10000000)
                {
                    // C10 ("fixed", Vita3K create_fragment_inputs): four 10-bit components over two registers, rgb
                    // in the first, alpha in the second. Front Wars' sprite programs read their iterated colour so
                    // (VPCK C10 from pa0..pa1, SOP2M with C10 operands); stored as four bytes in pa0, alpha was 0.
                    dtype = DataType.C10;
                }
                else if (inputType == 0x100000)
                {
                    if (isColor)
                    {
                        dtype = DataType.F32;
                    }
                }
                else if (!isColor)
                {
                    dtype = DataType.F32;
                }

                int numComp = (int)((gxpAttributeDescriptor.AttributeInfo >> 22) & 3) + 1;
                IShaderEmitter emitter = usseTranslator.Emitter;
                Val v;
                if ((inputId & 0x40000000) != 0)
                {
                    v = PointCoordinate(usseTranslator);
                }
                else if (inputId == 0xD000)
                {
                    Val scale = emitter.RenderInfo(RenderInfoField.ResMultiplier), one = usseTranslator.Literal(1f);
                    v = emitter.Apply(ShaderOp.Divide, 'f', 4, emitter.BuiltIn(ShaderBuiltIn.FragCoord), emitter.Compose([scale, scale, one, one], 'f'));
                }
                else
                {
                    (string name, int loc) = inputId switch
                    {
                        0xC000 => ("v_Fog", 3),
                        0xA000 => ("v_Color0", 1),
                        0xB000 => ("v_Color1", 2),
                        _ => ($"v_TexCoord{inputId / 0x1000}", 4 + (int)(inputId / 0x1000)),
                    };
                    v = emitter.Input(Varying(loc, name), loc, 'f', 4, centroid: true);
                    if (inputId <= 0x9000)
                    {
                        coords[inputId / 0x1000] = name;
                    }
                }
                var reg = Operand.Make(3);
                reg.Bank = Bank.PrimAttr;
                reg.Num = (int)paOffset;
                reg.Type = dtype;
                Val stored = v;
                if (numComp < 4)
                {
                    stored = emitter.Compose([.. Enumerable.Range(0, numComp).Select(k => emitter.Component(v, k))], 'f').As($"{Paren(v.E)}.{"xyzw"[..numComp]}", v.IsName);
                }

                if (GxpProgram.IsInteger(dtype))
                {
                    stored = usseTranslator.ToInt(stored, dtype, true);
                }

                usseTranslator.Store(reg, stored, (1 << numComp) - 1);
                paOffset += ((gxpAttributeDescriptor.Size >> 4) & 3) + 1;
            }

            uint texCoordIndex = gxpAttributeDescriptor.AttributeInfo & 0x40F;
            if (texCoordIndex != 0xF)
            {
                if (texCoordIndex == 0x400)
                {
                    texCoordIndex = 10;
                }

                uint unit = gxpAttributeDescriptor.ResourceIndex;
                GxpParameter? param = program.Parameters.FirstOrDefault(p => p.ResourceIndex == unit && p.Category == ParamCategory.Sampler);
                bool cube = param?.IsSamplerCube ?? false;
                UsseTranslator.SamplerUse s = samplerFor(unit, cube);
                DataType storeType = ((gxpAttributeDescriptor.ComponentInfo >> 4) & 3) switch
                {
                    0 => DataType.Unk,
                    2 => DataType.F16,
                    3 => DataType.F32,
                    _ => DataType.F16
                };
                uint swz = gxpAttributeDescriptor.AttributeInfo & 0x300;
                int prod = swz == 0x300 ? 2 : swz == 0x200 ? 3 : -1;
                if (cube)
                {
                    prod = -1;
                }

                queries.Add((s, (int)texCoordIndex, swz != 0x100 ? prod : -1, paOffset, storeType));
                paOffset += ((gxpAttributeDescriptor.Size >> 6) & 3) + 1;
            }
        }

        foreach ((UsseTranslator.SamplerUse S, int CoordIndex, int ProdPos, uint Dest, DataType Store) q in queries)
        {
            IShaderEmitter emitter = usseTranslator.Emitter;
            emitter.Context = "texture read";
            Val coord;
            if (q.CoordIndex == 10)
            {
                coord = PointCoordinate(usseTranslator);
            }
            else
            {
                int location = 4 + q.CoordIndex;
                coord = emitter.Input(coords[q.CoordIndex] ?? Varying(location, $"v_TexCoord{q.CoordIndex}"), location, 'f', 4, centroid: true);
            }

            Val val;
            if (q.S.IsCube)
            {
                val = emitter.Sample(ShaderOp.Sample, q.S, 0, emitter.Swizzle(coord, "xyz"));
            }
            else if (q.S.Reinterpreted)
            {
                Val uv = emitter.Swizzle(coord, "xy");
                if (q.ProdPos >= 0)
                {
                    Val divisor = emitter.Component(coord, q.ProdPos);
                    uv = emitter.Apply(ShaderOp.Divide, 'f', 2, uv, emitter.Splat(divisor, 2)).As($"{uv} / {coord}.{"xyzw"[q.ProdPos]}");
                }

                val = usseTranslator.ReinterpretedTexel(q.S, uv);
            }
            else if (q.ProdPos >= 0)
            {
                char divisor = "xyzw"[q.ProdPos];
                val = emitter.Sample(ShaderOp.SampleProjected, q.S, 0, emitter.Swizzle(coord, $"xy{divisor}").As($"vec3({coord}.xy, {coord}.{divisor})"));
            }
            else
            {
                val = emitter.Sample(ShaderOp.Sample, q.S, 0, emitter.Swizzle(coord, "xy"));
            }

            DataType type = q.Store == DataType.Unk ? q.S.ComponentType : q.Store;
            var reg = Operand.Make(3);
            reg.Bank = Bank.PrimAttr;
            reg.Num = (int)q.Dest;
            reg.Type = type;
            if (GxpProgram.IsInteger(type))
            {
                val = usseTranslator.ToInt(val, type, true);
            }

            int cc = Math.Clamp(q.S.ComponentCount, 1, 4);
            usseTranslator.Store(reg, cc == 4 ? val : emitter.Swizzle(val, "xyzw"[..cc]).As($"({val}).{"xyzw"[..cc]}"), (1 << cc) - 1);
        }

        usseTranslator.Emitter.Context = "framebuffer fetch";
        if (program.IsFragColorUsed)
        {
            result.UsesFragColor = true;
            var target = Operand.Make(3);
            target.Bank = Bank.Output;
            target.Num = 0;
            target.Type = FetchType(program, hints);
            IShaderEmitter emitter = usseTranslator.Emitter;
            int rawFetchWords = NativeRawOutputWords(program, hints);
            int halfFetchWords = 0;
            if (rawFetchWords == 0)
            {
                halfFetchWords = RawOutputBits(program, hints.ColorFormat) == 16 ? program.OutputCompCount : HalfSurfaceFetchWords(program, hints);
            }
            Val src;
            if (result.InterlockColor)
            {
                // one-sample scene on a GPU with pixel interlock: the surface is a storage image read (and, at the
                // end of main, written) inside the critical section, in primitive order (ShaderHints.FetchInterlock).
                // The image format follows the surface (InterlockStorageFormat): RGBA8 (with surface gamma: its UNORM
                // view, converted here), F16F16F16F16 as floats, or its 16-bit unsigned view for a program that
                // reads and writes the halves unconverted (HalfSurfaceFetchWords)
                result.FetchesRawWords = halfFetchWords != 0;
                Val pixel = ReadPixel(emitter, decl, InterlockImage(hints, result));
                if (halfFetchWords != 0)
                {
                    decl.AppendLine(HalfWordsHelper);
                    src = HalfWords(emitter, pixel).As($"lastFragHalfWords({pixel})");
                }
                else if (hints.InterlockSrgb)
                {
                    decl.AppendLine(InterlockSrgbHelpers);
                    src = SrgbToLinear(usseTranslator, pixel);
                }
                else
                {
                    src = pixel;
                }
            }
            else if (hints.FetchInputAttachment && hints.FetchInputSingleSample && (rawFetchWords != 0 || halfFetchWords != 0))
            {
                // one-sample scene, a program that reads the surface's words unconverted (see the copies below), the
                // draw rendered in a render pass on the surface's unsigned-integer view: that view is the input
                // attachment, so the words come back exact AND in primitive order (pieces with barriers between them)
                result.FetchesRawWords = true;
                Val attachment = ReadPixel(emitter, decl, PixelImage.InputWords);
                if (rawFetchWords != 0)
                {
                    src = emitter.Apply(ShaderOp.UintBitsToFloat, 'f', 4, attachment);
                }
                else
                {
                    decl.AppendLine(HalfWordsHelper);
                    src = HalfWords(emitter, attachment).As($"lastFragHalfWords({attachment})");
                }
            }
            else if (hints.FetchInputAttachment && hints.FetchInputSingleSample)
            {
                // one-sample scene, the draw rendered in a render pass: the colour attachment is the input attachment
                src = ReadPixel(emitter, decl, PixelImage.Input);
            }
            else if (hints.FetchInputAttachment)
            {
                // multisampled scene rendered in a render pass: the colour attachment itself is the input attachment
                // (subpass self-dependency), read per sample
                src = ReadPixel(emitter, decl, PixelImage.InputSamples);
            }
            else if (rawFetchWords != 0)
            {
                // the surface keeps the register words unconverted: the single-sampled copy is read as unsigned words
                // (an integer image), never as 32-bit floats. Packed bytes form denormal and NaN float patterns (an
                // RGBA8 albedo word with alpha 0 is a denormal), and a float texel fetch may flush or canonicalise
                // them: Assassin's Creed III Liberation's ground decals (fs E75AC07A68CC79A1) wrote those altered
                // words back where their alpha test kept the pixel, as blue/green noise. Binding 1 (real MSAA,
                // rinfo.fb_samples > 1) is the multisampled copy in the same integer format: through a float view a
                // signalling NaN came back quiet (7F800001 -> 7FC00001)
                result.FetchesRawWords = true;
                Val words = emitter.Apply(ShaderOp.UintBitsToFloat, 'f', 4, ReadPixel(emitter, decl, PixelImage.CopyWords));
                Val sampleWords = emitter.Apply(ShaderOp.UintBitsToFloat, 'f', 4, ReadPixel(emitter, decl, PixelImage.CopySampleWords));
                src = emitter.Choose(Multisampled(emitter), sampleWords, words);
            }
            else if (halfFetchWords != 0)
            {
                // U32 output words on a half-float surface (RawOutputBits 16): the program stored its register words
                // as the surface's halves unconverted, so it reads them back the same way. The single-sampled copy is
                // the surface's 16-bit unsigned view, packed two halves per word; through the float copy, halves that
                // packed bytes form as NaNs (any byte pair with a high byte of 0x7C-0x7F or 0xFC-0xFF, e.g. alpha
                // 0xFF) were canonicalised and the low byte lost. Call of Duty: Black Ops Declassified's bullet-hole
                // decals (fs 0FB56AA17769C0EA) blend into the F16F16F16F16 G-buffer this way and showed as blue-purple
                // squares. The same for a program whose output register is exactly the size of the half-float pixel
                // (HalfSurfaceFetchWords). Binding 1 (real MSAA, rinfo.fb_samples > 1) is the multisampled copy in
                // the same 16-bit unsigned format (packHalf2x16 of a float copy canonicalised the NaN halves too)
                result.FetchesRawWords = true;
                Val halves = ReadPixel(emitter, decl, PixelImage.CopyWords), samples = ReadPixel(emitter, decl, PixelImage.CopySampleWords);
                decl.AppendLine(HalfWordsHelper);
                src = emitter.Choose(Multisampled(emitter), HalfWords(emitter, samples).As($"lastFragHalfWords({samples})"), HalfWords(emitter, halves).As($"lastFragHalfWords({halves})"));
            }
            else
            {
                // binding 0: single-sampled copy of the target; binding 1: multisampled copy (scenes rendered with
                // real MSAA, rinfo.fb_samples > 1), read per sample
                Val copy = ReadPixel(emitter, decl, PixelImage.Copy);
                src = emitter.Choose(Multisampled(emitter), ReadPixel(emitter, decl, PixelImage.CopySamples), copy);
            }
            // a surface that keeps the register words unconverted (NativeRawOutputWords) gives them back as they are:
            // its 32-bit float channels are the words' bits (Assassin's Creed III Liberation blends its packed G-buffer
            // bytes with SOP2 on the fetched words)
            int fetchMask = 0b1111;
            if (rawFetchWords != 0)
            {
                target.Type = DataType.F32;
                fetchMask = (1 << rawFetchWords) - 1;
            }
            else if (halfFetchWords != 0)
            {
                target.Type = DataType.F32;
                fetchMask = (1 << halfFetchWords) - 1;
            }
            else if (!GxpProgram.IsFloat(target.Type))
            {
                src = usseTranslator.ToInt(src, target.Type, true);
            }

            usseTranslator.Store(target, src, fetchMask);
            if (program.IsNativeColor && target.Type is DataType.UInt8 or DataType.Int8)
            {
                result.TileWord1 |= TileWord1Use.Reads;
            }
        }

        if (hints.TileWord1)
        {
            // the second word of the pixel's output register, kept by the scene's auxiliary attachment (TileWord1Use)
            IShaderEmitter emitter = usseTranslator.Emitter;
            Val FirstComponent(Val read) => emitter.Component(read, 0).As($"{read}.x");
            Val word;
            if (hints.FetchInputAttachment)
            {
                word = FirstComponent(ReadPixel(emitter, decl, PixelImage.TileWordInput));
            }
            else
            {
                // a copy of the attachment: binding 4 one-sample (also supersampled scenes), binding 5 the samples of
                // a multisampled scene (VITASHARP_MSAA_FETCH=copy, rinfo.fb_samples > 1), read per sample
                Val copy = FirstComponent(ReadPixel(emitter, decl, PixelImage.TileWordCopy));
                word = emitter.Choose(Multisampled(emitter), FirstComponent(ReadPixel(emitter, decl, PixelImage.TileWordCopySamples)), copy);
            }

            emitter.Assign(emitter.Word(Bank.Output, 1), emitter.Apply(ShaderOp.UintBitsToFloat, 'f', 1, word));
        }
    }

    /// <summary>The fragment's place in its point, as a texture coordinate.</summary>
    private static Val PointCoordinate(UsseTranslator translator)
    {
        IShaderEmitter emitter = translator.Emitter;
        Val point = emitter.BuiltIn(ShaderBuiltIn.PointCoord);
        return emitter.Compose([emitter.Component(point, 0), emitter.Component(point, 1), translator.Literal(0f), translator.Literal(1f)], 'f')
            .As("vec4(gl_PointCoord, 0.0, 1.0)");
    }

    /// <summary>Declares an image of the fragment's pixel and reads it, per sample when it is multisampled.</summary>
    private static Val ReadPixel(IShaderEmitter emitter, StringBuilder decl, PixelImage image)
    {
        decl.AppendLine(image.Declaration);
        // (a storage image is also written: always the sample of the invocation)
        bool perSample = image.Multisampled && (PerSampleFramebufferFetch || image.Access == PixelImageAccess.Storage);
        return emitter.ReadPixel(image, perSample ? emitter.BuiltIn(ShaderBuiltIn.SampleId) : emitter.Constant("0", 'i', 0));
    }

    /// <summary>The scene has real MSAA: its copies are multisampled.</summary>
    private static Val Multisampled(IShaderEmitter emitter) =>
        emitter.Apply(ShaderOp.Greater, 'b', 1, emitter.RenderInfo(RenderInfoField.FbSamples), emitter.Constant("1.5", 'f', BitConverter.SingleToUInt32Bits(1.5f)));

    /// <summary>The GLSL of <see cref="HalfWords"/>.</summary>
    private const string HalfWordsHelper = """
        vec4 lastFragHalfWords(uvec4 halves)
        {
            return uintBitsToFloat(uvec4(halves.x | (halves.y << 16), halves.z | (halves.w << 16), 0u, 0u));
        }
        """;

    /// <summary>The two words the four halves of a surface fill, as floats.</summary>
    private static Val HalfWords(IShaderEmitter emitter, Val halves)
    {
        Val Pair(int first)
        {
            Val high = emitter.Apply(ShaderOp.ShiftLeft, 'u', 1, emitter.Component(halves, first + 1), emitter.Constant("16", 'i', 16));
            return emitter.Apply(ShaderOp.Or, 'u', 1, emitter.Component(halves, first), high);
        }

        Val zero = emitter.Constant("0u", 'u', 0);
        return emitter.Apply(ShaderOp.UintBitsToFloat, 'f', 4, emitter.Compose([Pair(0), Pair(2), zero, zero], 'u'));
    }

    private static string Paren(string e) => e.StartsWith('(') || e.All(c => char.IsLetterOrDigit(c) || c == '_') ? e : $"({e})";

    /// <summary>
    /// Type of the framebuffer-fetch preload of o0: the output register layout (<see cref="OutputType"/>), except for
    /// native-colour programs that read the colour in their declared type (<see cref="GxpProgram.IsFragColorDeclared"/>).
    /// Tearaway's pause cross-fade (fs FBCBF73FF511C077) and intro camera sky (fs CED46C72A7EE1040) blend the pixel with
    /// F16 instructions; preloaded as packed UCHAR4 bytes, the halves were garbage (purple world without green, black
    /// sky with saturated blue/magenta shards).
    /// </summary>
    internal static DataType FetchType(GxpProgram program, ShaderHints hints)
    {
        if (program.IsNativeColor && program.IsFragColorDeclared)
        {
            return OutputType(program, hints with
            {
                OutputRegisterFormat = 0
            });
        }

        return OutputType(program, hints);
    }

    /// <summary>
    /// Type of the colour in the fragment program's output registers: the framebuffer-fetch preload of o0, and the
    /// colour read at the end of the program unless <see cref="FinalOutputType"/> knows better. For a native-colour
    /// program created with an explicit output register format (SceGxmOutputRegisterFormat of
    /// sceGxmShaderPatcherCreateFragmentProgram) the registers are in that layout, whatever the declared type: Tearaway
    /// declares half4 outputs, creates its programs with UCHAR4, reads the framebuffer colour as packed bytes and
    /// packs its colour itself (VPCK F16 -> U8 into o0). Read as F16x4, the packed bytes became garbage halves (an
    /// almost black menu with dark green tones; Vita3K shows the same).
    /// </summary>
    internal static DataType OutputType(GxpProgram program, ShaderHints hints)
    {
        DataType type = GxpProgram.StoreType(program.OutputParamType);
        if (program.IsNativeColor)
        {
            // a program that declares a packed byte colour keeps bytes in o0 whatever wider register format it was
            // created with: LittleBigPlanet creates its native-colour UI programs (declared uchar4) with HALF4, and
            // their blend code (VPCK F16 -> U8, SOP2 on the framebuffer colour) reads and writes packed bytes. Read as
            // halves the framebuffer colour became garbage: posterised purple/green panels over the planet view and
            // the level-complete scoreboard, which bakes that image as its background.
            bool declaredBytes = type is DataType.UInt8 or DataType.Int8;
            switch (hints.OutputRegisterFormat)
            {
                case 1:
                    return DataType.UInt8;        // UCHAR4
                case 2:
                    return DataType.Int8;         // CHAR4
                case 3:
                    return DataType.UInt16;       // USHORT2
                case 4:
                    return DataType.Int16;        // SHORT2
                case 5:
                case 6:
                    return declaredBytes ? type : DataType.F16;  // HALF4, HALF2
                case 7:
                case 8:
                    return declaredBytes ? type : DataType.F32;  // FLOAT2, FLOAT
            }
        }
        // U32/S32 outputs are raw bits: the surface stores the output registers unconverted, so read them in the
        // surface's own component layout. Resistance: Burning Skies packs two RGBA8 G-buffer words (VPCK) into a
        // 64-bit F16F16F16F16 target and samples it back as a 1440-wide U8U8U8U8 texture; reading the registers as
        // four F32 values instead stored four converted floats (garbage halves, red/cyan world).
        if (type is DataType.Int32 or DataType.UInt32)
        {
            uint fmt = hints.ColorFormat & 0xF1800000;
            if (fmt == 0x01000000)
            {
                return DataType.F16;        // F16F16F16F16
            }
        }
        if (type is DataType.Int32 or DataType.UInt32 or DataType.Unk)
        {
            type = DataType.F32;
        }
        // F32F32 colour surfaces with more than 2 components pack lower precision data
        if ((hints.ColorFormat & 0xF1800000) == 0x11000000 && program.OutputCompCount > 2 && type == DataType.F16)
        {
            type = DataType.F32;
        }

        return type;
    }

    /// <summary>
    /// Type the colour is read from the output registers with at the end of the program. On the hardware a scene's
    /// tile buffer keeps the raw output registers of every pixel (two 32-bit words: an F16x4 colour, or whatever a
    /// native-colour program left there) and converts them to the surface format only when the tile is stored, so
    /// programmable blending can keep intermediate data in it. The host renders straight into the surface, so the
    /// colour of a native-colour program created with an explicit output register format is read with the type of
    /// the program's last write to o0 (followed through bit-copy moves): packed bytes (VPCK to U8) are stored as the
    /// surface's bytes and read back exactly by the next fragment-colour fetch; real F16/F32 colour is converted.
    /// Tearaway packs RGBA8 into o0 in its blend passes and converts it back to half4 (VPCK U8 -> F16) in the final
    /// full-screen pass. Without a known U8/F16/F32 write the output register format decides (<see cref="OutputType"/>).
    /// </summary>
    private static DataType FinalOutputType(GxpProgram program, ShaderHints hints, UsseTranslator usseTranslator)
    {
        DataType fallback = OutputType(program, hints);
        if (!program.IsNativeColor || hints.OutputRegisterFormat == 0)
        {
            return fallback;
        }

        return usseTranslator.WordType(Bank.Output, 0) switch
        {
            DataType.UInt8 or DataType.O8 => DataType.UInt8,
            DataType.Int8 => DataType.Int8,
            DataType.F16 => DataType.F16,
            DataType.F32 => DataType.F32,
            _ => fallback,
        };
    }

    private static void EmitFragmentFinalize(GxpProgram program, ShaderHints hints, UsseTranslator usseTranslator, StringBuilder decl, GeneratedShader result)
    {
        var color = Operand.Make(0);
        color.Bank = program.IsNativeColor ? Bank.Output : Bank.PrimAttr;
        color.Num = 0;
        color.Type = FinalOutputType(program, hints, usseTranslator);
        int regOff = 0;
        // the colour is read from the primary attributes starting at the program's fragment output register. Vita3K
        // applies the offset to F16 outputs only; Resistance's window/lamp G-buffer programs write their two packed
        // U32 words to PA2/PA3 (output start 2), and reading PA0/PA1 stored the unpacked normal's halves as albedo
        // (saturated red/orange windows, red fringes along building edges)
        if (!program.IsNativeColor && GxpProgram.StoreType(program.OutputParamType) is DataType.F16 or DataType.UInt32 or DataType.Int32)
        {
            regOff = program.FragmentOutputStart;
        }

        IShaderEmitter emitter = usseTranslator.Emitter;
        int rawBits = RawOutputBits(program, hints.ColorFormat);
        int rawWords = program.OutputCompCount;
        int nativeWords = NativeRawOutputWords(program, hints);
        if (rawBits == 0 && nativeWords != 0)
        {
            rawBits = 32;
            rawWords = nativeWords;
        }

        int packedHalfWords = rawBits == 0 ? NativePackedHalfSurfaceWords(program, hints, usseTranslator) : 0;
        if (packedHalfWords != 0)
        {
            rawBits = 16;
            rawWords = packedHalfWords;
        }
        // the program read the pixel's halves into its registers unconverted (HalfSurfaceFetchWords): it stores them
        // back the same way
        int halfSurfaceWords = rawBits == 0 && result.FetchesRawWords ? HalfSurfaceFetchWords(program, hints) : 0;
        if (halfSurfaceWords != 0)
        {
            rawBits = 16;
            rawWords = halfSurfaceWords;
        }
        // a float colour stored as its bits through the integer view of a 32-bit float surface (ShaderHints.FloatBitsOutput)
        Val stored = default; // the colour (floatBits)
        bool floatBits = rawBits == 0 && hints.FloatBitsOutput && !result.UsesFragColor && FloatBitsOutputPossible(hints.ColorFormat);
        if (rawBits != 0)
        {
            // raw register bits: written through an integer view of the surface (exact bits, no float conversion)
            result.RawColorBits = rawBits;
            var words = Operand.Make(0);
            words.Bank = color.Bank;
            words.Num = 0;
            words.Type = DataType.UInt32;
            int count = rawWords;
            Val w = usseTranslator.Load(words, (1 << count) - 1, regOff);
            // (an interlock shader stores it to the storage image at the end of main: no colour output)
            decl.AppendLine(result.InterlockColor ? "uvec4 out_raw;" : "layout(location = 0) out uvec4 out_raw;");
            decl.AppendLine("vec4 out_color;"); // debug overrides below assign it (re-packed as halves into out_raw)
            Val zeroWord = emitter.Constant("0u", 'u', 0);
            Val padded = emitter.Compose([.. Enumerable.Range(0, 4).Select(i => i < count ? emitter.Component(w, i) : zeroWord)], 'u');
            Val wordsValue = emitter.Declare(padded.As($"uvec4({w.E}{string.Concat(Enumerable.Repeat(", 0u", 4 - count))})"), "raw_words");
            Val rawOutput = result.InterlockColor ? emitter.Global("out_raw", 'u', 4) : emitter.Output("out_raw", 0, 'u');
            emitter.Assign(rawOutput, rawBits switch
            {
                32 => wordsValue,
                16 => RawParts(emitter, wordsValue, 16).As("uvec4(raw_words.x & 0xFFFFu, raw_words.x >> 16, raw_words.y & 0xFFFFu, raw_words.y >> 16)"),
                _ => RawParts(emitter, wordsValue, 8).As("uvec4(raw_words.x & 0xFFu, (raw_words.x >> 8) & 0xFFu, (raw_words.x >> 16) & 0xFFu, raw_words.x >> 24)"),
            });
            emitter.GlslOnly("out_color = vec4(0.0);");
        }
        else
        {
            Val v = usseTranslator.Load(color, 0xF, regOff);
            if (!GxpProgram.IsFloat(color.Type))
            {
                v = usseTranslator.ToFloat(v, color.Type, true);
            }

            if (floatBits)
            {
                result.RawColorBits = 32;
                decl.AppendLine("layout(location = 0) out uvec4 out_raw;");
                decl.AppendLine("vec4 out_color;"); // stored as its bits at the end (after the debug overrides)
            }
            else if (result.InterlockColor)
            {
                decl.AppendLine("vec4 out_color;"); // stored to the storage image at the end of main (critical section)
            }
            else
            {
                decl.AppendLine("layout(location = 0) out vec4 out_color;");
            }

            // the colour: the output, the variable the storage image store reads at the end of main (InterlockColor), or
            // a variable whose bits are the output (floatBits)
            Val current = v;
            void Store(Val colour)
            {
                if (floatBits)
                {
                    emitter.GlslOnly($"out_color = {colour.E};");
                }
                else if (result.InterlockColor)
                {
                    emitter.Assign(emitter.Global("out_color", 'f', 4), colour);
                }
                else
                {
                    emitter.Assign(emitter.Output("out_color", 0), colour);
                }

                current = colour;
                stored = colour;
            }

            Store(v);
            // a one-component surface that stores green or alpha (U8_A, F16_G...): the host's one-channel image keeps
            // red, so the stored component goes there (alpha stays for the blend factors; GxmColorSurface)
            int storedComponent = GxmColorSurface.StoredComponent(hints.ColorFormat);
            if (storedComponent != GxmColorSurface.Red)
            {
                char c = GxmColorSurface.ComponentLetter(storedComponent);
                Val component = emitter.Component(current, storedComponent);
                Store(emitter.Compose([component, component, component, emitter.Component(current, 3)], 'f').As($"vec4(out_color.{c}{c}{c}, out_color.a)"));
            }
            // a one-word colour with the second output register word written: scratch the tile keeps (TileWord1Use)
            if (program.IsNativeColor && hints.OutputRegisterFormat != 0 && color.Type is DataType.UInt8 or DataType.Int8 && usseTranslator.WordType(Bank.Output, 1) != null)
            {
                result.TileWord1 |= TileWord1Use.Writes;
                if (hints.TileWord1)
                {
                    decl.AppendLine("layout(location = 1) out uint out_tile_word1;");
                    emitter.Assign(emitter.Output("out_tile_word1", 1, 'u', 1), emitter.Apply(ShaderOp.FloatBitsToUint, 'u', 1, emitter.Word(Bank.Output, 1)));
                }
            }
            // U2F10F10F10 surfaces are rendered into a host F16x4 image, which also stores what the guest format
            // cannot: unsigned 10-bit floats hold no negative values. Killzone's 240x136 luminance target (auto
            // exposure) regularly received a few slightly negative pixels. The alpha is not clamped: within a scene
            // the tile buffer keeps the F16 output register, so programmable blending reads back what was written
            // (Silent Hill: Book of Memories keeps each pixel's view depth in the light buffer's alpha and every
            // light reconstructs the position from it; clamped to 1, the lights, the flashlight included, lit nothing).
            if ((hints.ColorFormat & 0xF1800000) == 0x41000000)
            {
                Val zero = usseTranslator.Literal(0f);
                Val[] clamped = [.. Enumerable.Range(0, 3).Select(i => emitter.Apply(ShaderOp.Max, 'f', 1, emitter.Component(current, i), zero))];
                Store(emitter.Compose([.. clamped, emitter.Component(current, 3)], 'f').As("vec4(max(out_color.rgb, vec3(0.0)), out_color.a)"));
            }
        }
        emitter.Context = "debug output";
        Val shown = rawBits == 0 ? stored : usseTranslator.SplatLiteral(0f, 4);
        Val? replaced = DebugColour(program, usseTranslator, result, shown);
        if (replaced is { } colourShown)
        {
            shown = emitter.Declare(colourShown, "debug_color");
            if (rawBits != 0)
            {
                // a raw-output program: stored as the surface's halves, bytes or floats
                Val raw = result.InterlockColor ? emitter.Global("out_raw", 'u', 4) : emitter.Output("out_raw", 0, 'u');
                emitter.Assign(raw, DebugRawColour(usseTranslator, shown, rawBits));
            }
            else if (floatBits)
            {
                stored = shown;
                emitter.GlslOnly("out_color = debug_color;");
            }
            else
            {
                emitter.Assign(result.InterlockColor ? emitter.Global("out_color", 'f', 4) : emitter.Output("out_color", 0), shown);
            }
        }

        // VITASHARP_DEBUG_NAN=draws: count the fragments whose colour output has a NaN/Inf component, per draw
        // (rinfo.draw_id), in the renderer's per-frame buffer (VulkanRenderer.NanCheck.cs). Raw-bit outputs carry
        // packed data, not colours, unless a debug colour above replaced them.
        if (NanDraws && (rawBits == 0 || replaced != null))
        {
            EmitNanDrawCheck(decl, usseTranslator, hints.ColorFormat, shown);
        }

        if (floatBits)
        {
            emitter.Assign(emitter.Output("out_raw", 0, 'u'), emitter.Apply(ShaderOp.FloatBitsToUint, 'u', 4, stored).As("floatBitsToUint(out_color)"));
        }
    }

    /// <summary>The colour VITASHARP_DEBUG_TEX0 shows in place of the program's, or null. 1, uv, alpha and lod show the first
    /// texture at the first coordinate, past the program's own math (a texture or coordinate problem against a lighting or fog
    /// one); hash shows which fragment program wrote the pixel (the low 3 bytes of its hash as RGB) and id which draw, 4 bits per
    /// channel (R low, G mid, B high), so it survives packed float targets.</summary>
    private static Val? DebugColour(GxpProgram program, UsseTranslator usseTranslator, GeneratedShader result, Val colour)
    {
        IShaderEmitter emitter = usseTranslator.Emitter;
        Val one = usseTranslator.Literal(1f);
        if (s_debugHash)
        {
            return emitter.Compose([.. Enumerable.Range(0, 3).Select(i => usseTranslator.Literal((byte)(program.Hash >> (8 * i)) / 255f)), one], 'f');
        }

        if (s_debugId)
        {
            Val draw = emitter.Convert(emitter.RenderInfo(RenderInfoField.DrawId), 'u');
            Val Digit(int shift)
            {
                Val shifted = shift == 0 ? draw : emitter.Apply(ShaderOp.ShiftRight, 'u', 1, draw, usseTranslator.Literal(shift));
                Val digit = emitter.Apply(ShaderOp.And, 'u', 1, shifted, Number(emitter, 'u', 15));
                return emitter.Apply(ShaderOp.Divide, 'f', 1, emitter.Convert(digit, 'f'), usseTranslator.Literal(15f));
            }

            return emitter.Compose([Digit(0), Digit(4), Digit(8), one], 'f');
        }

        return s_debugTex0 && ReadsFirstCoordinate(program) && result.Textures.Contains((0u, false)) ? DebugTexture(usseTranslator, colour) : null;
    }

    /// <summary>The fragment program has the first texture coordinate as an input, its own or of a texture read before it runs.</summary>
    private static bool ReadsFirstCoordinate(GxpProgram program)
    {
        return program.FragmentAttributeDescriptors().Any(input => (input.AttributeInfo & 0x4000F000) == 0 || (input.AttributeInfo & 0x40F) == 0);
    }

    private static Val DebugTexture(UsseTranslator usseTranslator, Val colour)
    {
        IShaderEmitter emitter = usseTranslator.Emitter;
        var sampler = new UsseTranslator.SamplerUse("ftex0", 0, false, DataType.F32, 4);
        Val coordinate = emitter.Input("v_TexCoord0", 4, 'f', 4, centroid: true);
        Val x = emitter.Component(coordinate, 0), y = emitter.Component(coordinate, 1);
        Val one = usseTranslator.Literal(1f), alpha = emitter.Component(colour, 3);
        if (s_debugUv)
        {
            Val tile = emitter.Apply(ShaderOp.Multiply, 'f', 1, x, usseTranslator.Literal(0.0625f));
            return emitter.Compose([.. new[] { x, y, tile }.Select(value => emitter.Apply(ShaderOp.Fract, 'f', 1, value)), alpha], 'f');
        }

        Val uv = emitter.Compose([x, y], 'f');
        if (s_debugLod)
        {
            Val width = emitter.Convert(emitter.Component(emitter.Sample(ShaderOp.QuerySize, sampler, 0, usseTranslator.Literal(0)), 0), 'f');
            Val Change(Val value) => emitter.Apply(ShaderOp.Add, 'f', 1, emitter.Apply(ShaderOp.Abs, 'f', 1, emitter.Apply(ShaderOp.DerivativeX, 'f', 1, value)),
                emitter.Apply(ShaderOp.Abs, 'f', 1, emitter.Apply(ShaderOp.DerivativeY, 'f', 1, value)));
            Val Level(Val level) => emitter.Apply(ShaderOp.Clamp, 'f', 1, emitter.Apply(ShaderOp.Add, 'f', 1,
                emitter.Apply(ShaderOp.Divide, 'f', 1, level, usseTranslator.Literal(16f)), usseTranslator.Literal(0.5f)), usseTranslator.Literal(0f), one);
            Val largest = emitter.Apply(ShaderOp.Max, 'f', 1, Change(x), Change(y));
            Val own = emitter.Apply(ShaderOp.Log2, 'f', 1, emitter.Apply(ShaderOp.Multiply, 'f', 1, largest, width));
            Val driver = emitter.Component(emitter.Sample(ShaderOp.QueryLod, sampler, 0, uv), 1);
            return emitter.Compose([Level(driver), Level(own), emitter.Apply(ShaderOp.Divide, 'f', 1, width, usseTranslator.Literal(1024f)), one], 'f');
        }

        Val texel = emitter.Declare(emitter.Sample(ShaderOp.Sample, sampler, 0, uv), "debug_texel");
        if (s_debugAlpha)
        {
            Val shown = emitter.Component(texel, 3);
            return emitter.Compose([shown, shown, shown, one], 'f');
        }

        return emitter.Compose([.. Enumerable.Range(0, 3).Select(i => emitter.Component(texel, i)), alpha], 'f');
    }

    /// <summary>A colour as the unsigned components of <paramref name="bits"/> bits a raw output stores: floats, halves or bytes.</summary>
    private static Val DebugRawColour(UsseTranslator usseTranslator, Val colour, int bits)
    {
        IShaderEmitter emitter = usseTranslator.Emitter;
        if (bits == 32)
        {
            return emitter.Apply(ShaderOp.FloatBitsToUint, 'u', 4, colour);
        }

        if (bits == 16)
        {
            Val Halves(int first) => emitter.Apply(ShaderOp.PackHalf, 'u', 1, emitter.Compose([emitter.Component(colour, first), emitter.Component(colour, first + 1)], 'f'));
            return RawParts(emitter, emitter.Declare(emitter.Compose([Halves(0), Halves(2)], 'u'), "debug_halves"), 16);
        }

        Val bytes = emitter.Apply(ShaderOp.QuantizeNormalized, 'f', 4, colour, usseTranslator.SplatLiteral(0f, 4), usseTranslator.SplatLiteral(1f, 4), usseTranslator.SplatLiteral(255f, 4));
        return emitter.Convert(bytes, 'u');
    }

    /// <summary>The <paramref name="bits"/>-bit parts of the first words of <paramref name="words"/>, the low part first.</summary>
    private static Val RawParts(IShaderEmitter emitter, Val words, int bits)
    {
        uint mask = (1u << bits) - 1;
        var parts = new List<Val>();
        for (int i = 0; i < 4; i++)
        {
            Val word = emitter.Component(words, i * bits / 32);
            int shift = i * bits % 32;
            Val shifted = shift == 0 ? word : emitter.Apply(ShaderOp.ShiftRight, 'u', 1, word, emitter.Constant($"{shift}", 'i', (uint)shift));
            parts.Add(shift + bits == 32 ? shifted : emitter.Apply(ShaderOp.And, 'u', 1, shifted, emitter.Constant($"0x{mask:X}u", 'u', mask)));
        }

        return emitter.Compose(parts, 'u');
    }

    /// <summary>
    /// Bits per unsigned component of a fragment program's raw colour output, or 0 when its output is converted.
    /// A U32/S32 output parameter means the program wrote the registers' raw contents (e.g. VPCK-packed RGBA8 words);
    /// when those registers exactly fill one pixel of the colour surface the hardware stores them unconverted.
    /// Resistance: Burning Skies packs two RGBA8 G-buffer words into a 64-bit F16F16F16F16 surface and samples them
    /// back as U8U8U8U8: written as halves through a float attachment, packed bytes that form half NaNs/denormals
    /// (alpha 0xFF, normal components near 0x80) were canonicalised or flushed by the host GPU. The renderer writes
    /// such outputs through an integer view with components of this size (the surface's own component layout).
    /// Surfaces with a component swizzle or a host layout that differs from the guest are left to the float path.
    /// </summary>
    /// <summary>
    /// The colour surface has 32-bit float channels (F32, F32F32): a float colour written to its float view is stored
    /// as the shader's 32-bit values, the same words its integer view receives from <c>floatBitsToUint</c>. On the Vita
    /// the output register words go to the surface unconverted, so the integer view is the exact form of the store
    /// (a float attachment may flush denormals; Vulkan leaves that to the implementation).
    /// </summary>
    public static bool FloatBitsOutputPossible(uint colorFormat) => (colorFormat & 0xF1800000) is 0x11000000 or 0x10800000;

    /// <summary>
    /// Words (1 or 2) of the output register that a native-colour program created with an explicit output register
    /// format stores unconverted, or 0. A surface of 32-bit float channels (F32, F32F32) whose pixel is exactly the
    /// size of the register format receives the register words as they are: there is no conversion from halves or
    /// packed bytes to 32-bit floats, the tile store copies the register bits. Assassin's Creed III Liberation creates
    /// its G-buffer programs (declared half4) with HALF4 on a 704x576 F32F32 surface, packs RGBA8 albedo into o0.x and
    /// the S8 normal into o0.y, and samples the surface back as U8U8U8U8 at +0 and S8S8S8S8 at +4. Read as the bytes of
    /// o0.x into the float view, the albedo became two floats and the normal was lost (saturated cyan/yellow noise over
    /// the whole scene). Other surfaces and register sizes keep the converted colour.
    /// </summary>
    public static int NativeRawOutputWords(GxpProgram program, ShaderHints hints)
    {
        if (!program.IsNativeColor || hints.OutputRegisterFormat == 0 || !FloatBitsOutputPossible(hints.ColorFormat))
        {
            return 0;
        }

        int surfaceWords = (hints.ColorFormat & 0xF1800000) == 0x11000000 ? 2 : 1;
        int registerWords = hints.OutputRegisterFormat switch
        {
            5 or 7 => 2,                     // HALF4, FLOAT2: 64 bits
            1 or 2 or 3 or 4 or 6 or 8 => 1, // UCHAR4, CHAR4, USHORT2, SHORT2, HALF2, FLOAT: 32 bits
            _ => 0,
        };
        return registerWords == surfaceWords ? surfaceWords : 0;
    }

    /// <summary>
    /// Words (1 or 2) of the output register that a native-colour program stores unconverted into a half-float surface
    /// (F16F16F16F16, F16F16) because it left packed integer data in o0, or 0. The program was created with an explicit
    /// output register format exactly the size of the pixel (HALF4/FLOAT2 on the 64-bit surface, a 32-bit format on
    /// F16F16), so the tile store copies the register bits: there is no conversion between the register and a surface
    /// of the same layout. HELLDIVERS creates its G-buffer programs (declared half4) with HALF4 on a 960x544
    /// F16F16F16F16 surface, packs the RGBA8 albedo into o0.x and the S8 normal into o0.y, and samples the surface back
    /// as U8U8U8U8 at +0 and S8S8S8S8 at +4. Read as the bytes of o0.x into the float view, the albedo became four
    /// halves and the normal was lost (green, saturated ships and planet on the title screen). A real half colour in
    /// o0 keeps the converted path (and fixed-function blending); swizzled surfaces are left to it too.
    /// </summary>
    private static int NativePackedHalfSurfaceWords(GxpProgram program, ShaderHints hints, UsseTranslator usseTranslator)
    {
        if (!program.IsNativeColor || hints.OutputRegisterFormat == 0 || ((hints.ColorFormat >> 20) & 3) != 0)
        {
            return 0;
        }

        int surfaceWords = (hints.ColorFormat & 0xF1800000) switch
        {
            0x01000000 => 2, // F16F16F16F16
            0x00800000 => 1, // F16F16
            _ => 0,
        };
        int registerWords = hints.OutputRegisterFormat switch
        {
            5 or 7 => 2,                     // HALF4, FLOAT2: 64 bits
            1 or 2 or 3 or 4 or 6 or 8 => 1, // UCHAR4, CHAR4, USHORT2, SHORT2, HALF2, FLOAT: 32 bits
            _ => 0,
        };
        if (surfaceWords == 0 || registerWords != surfaceWords)
        {
            return 0;
        }

        bool packed = usseTranslator.WordType(Bank.Output, 0) is DataType.UInt8 or DataType.Int8 or DataType.O8
            or DataType.UInt16 or DataType.Int16 or DataType.UInt32 or DataType.Int32;
        return packed ? surfaceWords : 0;
    }

    /// <summary>
    /// Words (1 or 2) of the output register that a native-colour program reading the pixel (fragment colour used)
    /// gets from a half-float surface (F16F16F16F16, F16F16) unconverted and stores back the same way, or 0. On the
    /// Vita the register and the pixel have the same layout when the register format (the one the program was created
    /// with, or the declared half4 / half2) is exactly the size of the pixel: the tile buffer hands the pixel's bits to
    /// the registers and the tile store copies them back, so a program that leaves them alone keeps every half, NaN
    /// payloads, signs and infinities included. Read through a float copy and written as converted halves, +Inf came
    /// back 7FFF (SwiftShader), NaN signs and payloads 7FFF (SwiftShader and the NVIDIA driver), and UCHAR4 words on
    /// F16F16 FF000000 (RendererFetchRoundTripTests). Not for the interlock and multisampled input-attachment variants
    /// (the renderer reads a raw program's pixel there through a copy) nor for swizzled surfaces; the one-sample
    /// input-attachment variant reads the words through the surface's unsigned view (the fetch pass's pieces).
    /// </summary>
    private static int HalfSurfaceFetchWords(GxpProgram program, ShaderHints hints)
    {
        if (!program.IsNativeColor || !program.IsFragColorUsed || (hints.FetchInputAttachment && !hints.FetchInputSingleSample)
            || ((hints.ColorFormat >> 20) & 3) != 0)
        {
            return 0;
        }

        int surfaceWords = (hints.ColorFormat & 0xF1800000) switch
        {
            0x01000000 => 2, // F16F16F16F16
            0x00800000 => 1, // F16F16
            _ => 0,
        };
        int registerWords = hints.OutputRegisterFormat switch
        {
            5 or 7 => 2,                     // HALF4, FLOAT2: 64 bits
            1 or 2 or 3 or 4 or 6 or 8 => 1, // UCHAR4, CHAR4, USHORT2, SHORT2, HALF2, FLOAT: 32 bits
            0 when GxpProgram.StoreType(program.OutputParamType) == DataType.F16 => program.OutputCompCount switch
            {
                4 => 2,                      // declared half4
                2 => 1,                      // declared half2
                _ => 0,
            },
            _ => 0,
        };
        return surfaceWords != 0 && registerWords == surfaceWords ? surfaceWords : 0;
    }

    public static int RawOutputBits(GxpProgram program, uint colorFormat)
    {
        DataType type = GxpProgram.StoreType(program.OutputParamType);
        if (type is not (DataType.Int32 or DataType.UInt32))
        {
            return 0;
        }

        if (((colorFormat >> 20) & 3) != 0 && (colorFormat & 0xF1800000) is 0x00000000 or 0x01000000)
        {
            return 0; // swizzled
        }

        (int bits, int bytes) = (colorFormat & 0xF1800000) switch
        {
            0x01000000 => (16, 8), // F16F16F16F16
            0x00800000 => (16, 4), // F16F16
            0x11000000 => (32, 8), // F32F32
            0x10800000 => (32, 4), // F32
            0x00000000 => (8, 4),  // U8U8U8U8
            _ => (0, 0),
        };
        return bits != 0 && program.OutputCompCount * 4 == bytes ? bits : 0;
    }

    private static readonly bool s_debugTex0 = Environment.GetEnvironmentVariable(ShaderEnvVars.DebugTex0) is "1" or "uv" or "alpha" or "lod";
    private static readonly bool s_debugHash = Environment.GetEnvironmentVariable(ShaderEnvVars.DebugTex0) == "hash";
    private static readonly bool s_debugLod = Environment.GetEnvironmentVariable(ShaderEnvVars.DebugTex0) == "lod";
    private static readonly bool s_debugAlpha = Environment.GetEnvironmentVariable(ShaderEnvVars.DebugTex0) == "alpha";
    private static readonly bool s_debugUv = Environment.GetEnvironmentVariable(ShaderEnvVars.DebugTex0) == "uv";
    private static readonly bool s_debugId = Environment.GetEnvironmentVariable(ShaderEnvVars.DebugTex0) == "id";

    /// <summary>Some generated shader reads the push constants' draw number (VITASHARP_DEBUG_TEX0=id, VITASHARP_DEBUG_NAN=draws);
    /// otherwise the renderer leaves it 0, so equal push constants are not pushed again.</summary>
    public static bool ReadsDrawId => s_debugId || NanDraws;

    /// <summary>
    /// VITASHARP_DEBUG_NAN=draws (debug, chosen at launch): every generated fragment shader checks its colour output
    /// and records NaN/Inf fragments per draw id in a storage buffer (set 0, <see cref="NanDrawBinding"/>). The output
    /// itself is unchanged, but the module differs, so it counts as a debug override (persistent caches bypassed).
    /// </summary>
    public static readonly bool NanDraws = string.Equals(Environment.GetEnvironmentVariable(ShaderEnvVars.DebugNan), "draws", StringComparison.OrdinalIgnoreCase);
    /// <summary>Set 0 binding of the NaN draw buffer, and its entries (4 uints per draw id: fragments, flags 1 = NaN
    /// 2 = Inf, 0xFFFFFFFF - first pixel (y &lt;&lt; 16 | x), unused); draw ids at or above the last slot share it.</summary>
    public const int NanDrawBinding = 4, NanDrawSlots = 4096;

    private static void EmitNanDrawCheck(StringBuilder decl, UsseTranslator usseTranslator, uint colorFormat, Val value)
    {
        // only the components the colour surface stores (an F32F32 target ignores .zw, F11F11F10 has no alpha)
        int stored = (colorFormat & 0xF1800000) switch
        {
            0x80800000 or 0x90800000 or 0x40800000 or 0x20800000 or 0xF0000000 or 0x10800000 => 1,
            0xB0800000 or 0xC0800000 or 0x50800000 or 0x30800000 or 0x00800000 or 0x11000000 => 2,
            0x30000000 or 0x21000000 or 0x31000000 => 3,
            _ => 4,
        };
        decl.AppendLine($"layout(std430, set = 0, binding = {NanDrawBinding}) buffer NanDrawHits {{ uint nan_hits[]; }} nanh;");
        IShaderEmitter emitter = usseTranslator.Emitter;
        Val Constant(int bits) => Number(emitter, 'u', bits);
        Val colour = emitter.Declare(value, "nan_out");
        // the bits without the sign tell the kinds apart: past infinity's are the NaNs, and finite values sort as their bits
        Val[] magnitudes =
        [
            .. Enumerable.Range(0, stored).Select(i => emitter.Declare(
                emitter.Apply(ShaderOp.And, 'u', 1, emitter.Apply(ShaderOp.FloatBitsToUint, 'u', 1, emitter.Component(colour, i)), Constant(0x7FFFFFFF)), $"nan_bits{i}")),
        ];
        Val Either(Val first, Val second) => emitter.Apply(ShaderOp.Or, 'b', 1, first, second);
        Val Any(ShaderOp comparison, int bits) => magnitudes.Select(magnitude => emitter.Apply(comparison, 'b', 1, magnitude, Constant(bits))).Aggregate(Either);
        const int Infinity = 0x7F800000;
        Val nan = emitter.Declare(Any(ShaderOp.Greater, Infinity), "nan_any");
        Val infinite = emitter.Declare(Any(ShaderOp.Equal, Infinity), "nan_inf");
        Val notFinite = Either(nan, infinite);
        // 16-bit and packed float surfaces also flag huge finite values (>= 65000, the scan's threshold): a value
        // past the F16 range is stored as Inf or clamped to 65504 depending on the host GPU
        bool f32 = (colorFormat & 0xF1800000) is 0x10800000 or 0x11000000;
        Val Flag(Val condition, int flag) => emitter.Apply(ShaderOp.Select, 'u', 1, condition, Constant(flag), Constant(0));
        Val flags = emitter.Apply(ShaderOp.Or, 'u', 1, Flag(nan, 1), Flag(infinite, 2));
        Val reported = notFinite;
        if (!f32)
        {
            Val large = Any(ShaderOp.GreaterOrEqual, BitConverter.SingleToInt32Bits(65000f));
            Val huge = emitter.Declare(emitter.Apply(ShaderOp.And, 'b', 1, emitter.Apply(ShaderOp.Not, 'b', 1, notFinite), large), "nan_huge");
            flags = emitter.Apply(ShaderOp.Or, 'u', 1, flags, Flag(huge, 4));
            reported = Either(notFinite, huge);
        }

        emitter.If(reported);
        Val draw = emitter.Apply(ShaderOp.Min, 'u', 1, emitter.Convert(emitter.RenderInfo(RenderInfoField.DrawId), 'u'), Constant(NanDrawSlots - 1));
        Val slot = emitter.Declare(emitter.Apply(ShaderOp.Multiply, 'u', 1, draw, Constant(4)), "nan_slot");
        Val scale = emitter.Apply(ShaderOp.Max, 'f', 1, emitter.RenderInfo(RenderInfoField.ResMultiplier), usseTranslator.Literal(1f));
        Val Pixel(int axis)
        {
            Val position = emitter.Apply(ShaderOp.Divide, 'f', 1, emitter.Component(emitter.BuiltIn(ShaderBuiltIn.FragCoord), axis), scale);
            return emitter.Apply(ShaderOp.Min, 'u', 1, emitter.Convert(position, 'u'), Constant(0xFFFF));
        }

        // the first pixel in reading order: the highest complement of y << 16 | x
        Val pixel = emitter.Apply(ShaderOp.Or, 'u', 1, emitter.Apply(ShaderOp.ShiftLeft, 'u', 1, Pixel(1), usseTranslator.Literal(16)), Pixel(0));
        Val Word(int word) => word == 0 ? slot : emitter.Apply(ShaderOp.Add, 'u', 1, slot, Constant(word));
        emitter.UpdateWord("nanh.nan_hits", NanDrawBinding, Word(0), Constant(1), WordUpdate.Add);
        emitter.UpdateWord("nanh.nan_hits", NanDrawBinding, Word(1), flags, WordUpdate.Or);
        emitter.UpdateWord("nanh.nan_hits", NanDrawBinding, Word(2), emitter.Apply(ShaderOp.Complement, 'u', 1, pixel), WordUpdate.Highest);
        emitter.EndIf();
    }

    /// <summary><see cref="ShaderHints.FragmentClip"/>: the fragment is dropped where a clip distance is negative.
    /// After the program, so the derivatives of its texture reads stay in uniform control flow, and before
    /// the colour leaves (an interlock shader stores it itself).</summary>
    /// <returns>whether the fragment is cut</returns>
    private static Val EmitFragmentClip(uint fragmentClip, UsseTranslator usseTranslator, StringBuilder decl)
    {
        DeclareClipVaryings(decl, fragmentClip, vertex: false);
        IShaderEmitter emitter = usseTranslator.Emitter;
        IEnumerable<Val> distances = Enumerable.Range(0, ClipPlaneCount(fragmentClip))
            .Select(i => ClipVarying(emitter, i, vertex: false));
        if ((fragmentClip & FragmentClipFar) != 0)
        {
            decl.AppendLine("layout(location = 14) in float v_FarClip;");
            distances = distances.Prepend(FarClipInput(emitter));
        }

        Val[] outside = [.. distances.Select(distance => Outside(usseTranslator, distance))];
        decl.AppendLine($"bool clippedFragment() {{ return {string.Join(" || ", outside)}; }}");
        emitter.Context = "clip plane discard";
        Val clipped = outside.Aggregate((first, second) => emitter.Apply(ShaderOp.Or, 'b', 1, first, second)).As("clippedFragment()");
        emitter.Discard(clipped);
        return clipped;
    }

    private static Val FarClipInput(IShaderEmitter emitter) => emitter.Input("v_FarClip", 14, 'f', 1, centroid: false);

    private static Val Outside(UsseTranslator usseTranslator, Val clipDistance) =>
        usseTranslator.Emitter.Apply(ShaderOp.Less, 'b', 1, clipDistance, usseTranslator.Literal(0f));

    // ------------------------------------------------------------------ vertex outputs

    private static int CopyCount(byte info) => ((info & 1) != 0 ? 2 : 0) + ((info & 2) != 0 ? 1 : 0) + ((info & 4) != 0 ? 1 : 0);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GxpProgram, System.Runtime.CompilerServices.StrongBox<uint>> s_varyingMasks = new();

    /// <summary>
    /// The varying locations (bit n = location n, 1-13: colour 0/1, fog, texture coordinates 0-9) a fragment program
    /// declares as inputs: the ones <see cref="EmitFragmentInputs"/> reads (its input descriptors and the coordinates
    /// of its non-dependent texture reads). 0 when it reads something outside 1-13 (the vertex shader then declares
    /// everything, as without a mask).
    /// </summary>
    public static uint FragmentVaryingMask(GxpProgram program) => s_varyingMasks.GetValue(program, p =>
    {
        uint mask = 0;
        bool other = false;
        foreach (GxpAttributeDescriptor gxpAttributeDescriptor in p.FragmentAttributeDescriptors())
        {
            uint id = gxpAttributeDescriptor.AttributeInfo & 0x4000F000;
            if (id != 0xF000 && (id & 0x40000000) == 0 && id != 0xD000)
            {
                int loc = id switch
                {
                    0xC000 => 3,
                    0xA000 => 1,
                    0xB000 => 2,
                    _ => 4 + (int)(id / 0x1000)
                };
                if (loc is >= 1 and <= 13)
                {
                    mask |= 1u << loc;
                }
                else
                {
                    other = true;
                }
            }
            uint tc = gxpAttributeDescriptor.AttributeInfo & 0x40F;
            if (tc != 0xF && tc != 0x400)
            {
                if (tc <= 9)
                {
                    mask |= 1u << (4 + (int)tc);
                }
                else
                {
                    other = true;
                }
            }
        }
        // (bit 0 marks "computed": a program without varyings still gets a non-zero mask)
        return new System.Runtime.CompilerServices.StrongBox<uint>(other ? 0 : mask | 1);
    }).Value;

    /// <param name="texcoordRemap"><see cref="ShaderHints.TexcoordRemap"/>: with a remap, the program's TEXCOORDj goes to
    /// every location 4 + i whose entry i is j (none, one or several), instead of location 4 + j</param>
    /// <param name="positionRange"><see cref="ShaderHints.PositionRange"/></param>
    /// <param name="fragmentClip"><see cref="ShaderHints.FragmentClip"/></param>
    /// <returns>The shader folds its positions into the position range buffer.</returns>
    private static bool EmitVertexFinalize(GxpProgram program, UsseTranslator usseTranslator, StringBuilder decl, uint varyingMask, bool scaledPointSize,
        ulong texcoordRemap, bool positionRange, uint fragmentClip)
    {
        IShaderEmitter emitter = usseTranslator.Emitter;
        // read only for the hint, so every other shader reads the same options as before (and keeps its cache key)
        bool measuresPositionRange = positionRange && VertexStores;
        bool Declared(int loc) => varyingMask == 0 || (varyingMask & (1u << loc)) != 0;
        int outputs = program.VertexOutputs(out byte[]? coordInfos);
        var list = new List<(int Flag, string Name, int Count, int Loc)>
        {
            (GxpProgram.OutPosition, "gl_Position", 4, -1),
            (GxpProgram.OutColor0, "v_Color0", 4, 1),
            (GxpProgram.OutColor1, "v_Color1", 4, 2),
            (GxpProgram.OutFog, "v_Fog", 2, 3),
        };
        for (int i = 0; i < 10; i++)
        {
            list.Add((GxpProgram.OutTexcoord0 << i, $"v_TexCoord{i}", CopyCount(coordInfos[i]), 4 + i));
        }

        list.Add((GxpProgram.OutPsize, "gl_PointSize", 1, -2));

        // declare every varying location so any fragment program links (with a mask: the ones the draw's fragment
        // program reads; the others would only cost the vertex shader stores and, on tilers, memory per vertex)
        for (int loc = 1; loc <= 13; loc++)
        {
            if (!Declared(loc))
            {
                continue;
            }

            string name = loc switch
            {
                1 => "v_Color0",
                2 => "v_Color1",
                3 => "v_Fog",
                _ => $"v_TexCoord{loc - 4}"
            };
            decl.AppendLine($"layout(location = {loc}) out vec4 {name};");
        }
        bool passesFarPlane = FarPlane == FarPlaneClip.Discard || (fragmentClip & FragmentClipFar) != 0;
        Val farClip = emitter.Output("v_FarClip", 14, count: 1);
        if (passesFarPlane)
        {
            decl.AppendLine("layout(location = 14) out float v_FarClip;");
            emitter.Assign(farClip, usseTranslator.Literal(0f));
        }
        uint written = 0; // the varyings with a value, by location
        int num = 0;
        foreach ((int flag, string? name, int count, int loc) in list)
        {
            if ((outputs & flag) == 0)
            {
                continue;
            }

            var o = Operand.Make(0);
            o.Bank = Bank.Output;
            o.Num = num;
            o.Type = DataType.F32;
            if (flag == GxpProgram.OutPosition)
            {
                Val pos = usseTranslator.Load(o, 0xF);
                usseTranslator.PositionSources = pos.Sources;
                Val clip = emitter.Declare(pos, "vpos");
                Val position = emitter.BuiltIn(ShaderBuiltIn.Position);
                Val positionZ = emitter.Component(position, 2), positionW = emitter.Component(position, 3);
                Val zero = usseTranslator.Literal(0f), one = usseTranslator.Literal(1f), two = usseTranslator.Literal(2f), minusOne = usseTranslator.Literal(-1f);
                emitter.If(emitter.Apply(ShaderOp.Less, 'b', 1, emitter.RenderInfo(RenderInfoField.ViewportFlag), usseTranslator.Literal(0.5f)));
                Val scaleX = emitter.Apply(ShaderOp.Divide, 'f', 1, two, emitter.RenderInfo(RenderInfoField.ScreenWidth));
                Val scaleY = emitter.Apply(ShaderOp.Divide, 'f', 1, two, emitter.RenderInfo(RenderInfoField.ScreenHeight));
                Val fromPixels = emitter.Apply(ShaderOp.MultiplyAdd, 'f', 4, clip, emitter.Compose([scaleX, scaleY, one, one], 'f'), emitter.Compose([minusOne, minusOne, zero, zero], 'f'));
                emitter.Assign(position, fromPixels.As("vpos * vec4(2.0 / rinfo.screen_width, 2.0 / rinfo.screen_height, 1.0, 1.0) + vec4(-1.0, -1.0, 0.0, 0.0)"));
                emitter.Assign(positionZ, positionW);
                emitter.Else();
                // screen z = z / w * z_scale + z_offset, kept affine in clip space (multiplied back by w). GXM does
                // not clip at the near plane: depth below 0 is clamped, which must happen per fragment (the
                // renderer enables depth clamp). Clamping per vertex, as before, bent the depth interpolated across
                // a triangle with a vertex in front of the near plane (a wall next to the camera then lost the depth
                // test against the geometry behind it). Depth clamp also disables the far-plane clip, so that one
                // is done with a clip distance (z <= w).
                emitter.Assign(position, clip);
                Val scaled = emitter.Apply(ShaderOp.Multiply, 'f', 1, emitter.Component(clip, 2), emitter.RenderInfo(RenderInfoField.ZScale));
                Val offset = emitter.Apply(ShaderOp.Multiply, 'f', 1, emitter.RenderInfo(RenderInfoField.ZOffset), emitter.Component(clip, 3));
                emitter.Assign(positionZ, emitter.Apply(ShaderOp.Add, 'f', 1, scaled, offset).As("vpos.z * rinfo.z_scale + rinfo.z_offset * vpos.w"));
                emitter.EndIf();
                Val farDistance = emitter.Apply(ShaderOp.Subtract, 'f', 1, positionW, positionZ).As("gl_Position.w - gl_Position.z");
                if (FarPlane == FarPlaneClip.ClipDistance)
                {
                    emitter.Assign(emitter.ClipDistance(0), farDistance);
                }
                else if (passesFarPlane)
                {
                    emitter.Assign(farClip, farDistance);
                }

                if (measuresPositionRange)
                {
                    EmitPositionRange(usseTranslator, decl);
                }
            }
            else if (flag == GxpProgram.OutPsize)
            {
                // GXM point sizes are in guest pixels: at an internal resolution above (or below) native the sprite
                // covers res_multiplier times as many attachment pixels (Vita3K scales gl_PointSize the same way)
                Val size = usseTranslator.Load(o, 1);
                if (scaledPointSize)
                {
                    size = emitter.Apply(ShaderOp.Multiply, 'f', 1, size, emitter.RenderInfo(RenderInfoField.ResMultiplier)).As($"{size} * rinfo.res_multiplier");
                }

                emitter.Assign(emitter.BuiltIn(ShaderBuiltIn.PointSize), size);
            }
            else if (texcoordRemap != 0 && loc >= 4)
            {
                int source = loc - 4;
                Val? value = null;
                for (int target = 0; target < GxmTexcoordRemap.Length; target++)
                {
                    if (GxmTexcoordRemap.Source(texcoordRemap, target) != source || !Declared(4 + target))
                    {
                        continue;
                    }

                    value ??= usseTranslator.Load(o, 0xF);
                    emitter.Assign(emitter.Output($"v_TexCoord{target}", 4 + target), value.Value);
                    written |= 1u << (4 + target);
                }
            }
            else if (Declared(loc))
            {
                emitter.Assign(emitter.Output(name, loc), usseTranslator.Load(o, 0xF));
                written |= 1u << loc;
            }
            num += count;
        }
        // user clip planes (vo1 bits 0-7, one component each after the point size): the program writes the plane
        // distances and the GPU clips where one is negative. Ninja Gaiden Sigma 2 Plus cuts the pieces of its health
        // bar to the current life with them; unclipped, the bar's red part ran across the whole screen. They follow
        // the far plane's clip distance (index 0) where that one is used; without shaderClipDistance they go to the draw's
        // fragment shader as varyings, which discards where one is negative (ShaderHints.FragmentClip).
        // Vulkan clips on every element of gl_ClipDistance, whose size is the highest index written: a plane the
        // program does not output below its highest one (a gap, e.g. only plane 3) is no plane at all on the Vita,
        // so its element is written 1.0 (inside) instead of being left undefined (which clipped whole draws).
        if (FarPlane == FarPlaneClip.ClipDistance)
        {
            ClipDistanceLayout layout = ClipDistances((uint)(outputs >> 15) & 0xFF, FarPlaneClip.ClipDistance);
            for (int i = 0; i < 8; i++)
            {
                if ((outputs & (1 << (15 + i))) == 0)
                {
                    if ((layout.Filled & (1 << (i + 1))) != 0)
                    {
                        emitter.Assign(emitter.ClipDistance(i + 1), usseTranslator.Literal(1f));
                    }

                    continue;
                }

                var o = Operand.Make(0);
                o.Bank = Bank.Output;
                o.Num = num;
                o.Type = DataType.F32;
                if (i + 1 < MaxClipDistances)
                {
                    emitter.Assign(emitter.ClipDistance(i + 1), usseTranslator.Load(o, 1));
                }

                num++;
            }
        }
        else if (fragmentClip != 0)
        {
            DeclareClipVaryings(decl, fragmentClip, vertex: true);
            int planeCount = System.Numerics.BitOperations.PopCount((uint)(outputs >> 15) & 0xFF);
            int varyingCount = ClipPlaneCount(fragmentClip);
            for (int i = 0; i < (varyingCount + 3) / 4 * 4; i++)
            {
                var o = Operand.Make(0);
                o.Bank = Bank.Output;
                o.Num = num + i;
                o.Type = DataType.F32;
                emitter.Assign(ClipVarying(emitter, i, vertex: true), i < planeCount ? usseTranslator.Load(o, 1) : usseTranslator.Literal(0f));
            }
        }

        for (int loc = 1; loc <= 13; loc++)
        {
            string name = loc switch
            {
                1 => "v_Color0",
                2 => "v_Color1",
                3 => "v_Fog",
                _ => $"v_TexCoord{loc - 4}"
            };
            if (Declared(loc) && (written & (1u << loc)) == 0)
            {
                emitter.Assign(emitter.Output(name, loc), usseTranslator.SplatLiteral(0f, 4));
            }
        }

        return measuresPositionRange;
    }

    /// <summary>
    /// <see cref="ShaderHints.PositionRange"/>: folds the clip-space z, w and z/w the rasterizer clips with (after the
    /// depth transform) into the position range buffer, as unsigned atomicMin/atomicMax of their
    /// <see cref="PositionRangeBuffer.OrderedBits"/> (the same function in GLSL). Nothing else of the shader changes.
    /// </summary>
    private static void EmitPositionRange(UsseTranslator usseTranslator, StringBuilder decl)
    {
        decl.AppendLine($"layout(std430, set = 0, binding = {PositionRangeBinding}) restrict buffer PositionRange {{ uint pos_range[]; }} posr;");
        decl.AppendLine("uint posr_order(float v) { uint b = floatBitsToUint(v); return (b & 0x80000000u) != 0u ? ~b : b | 0x80000000u; }");
        // the draw's slot of the frame's buffer is its push-constant draw id (VulkanRenderer.ClipZw.cs)
        IShaderEmitter emitter = usseTranslator.Emitter;
        Val Number(uint value) => ShaderGenerator.Number(emitter, 'u', (int)value);
        Val draw = emitter.Apply(ShaderOp.Min, 'u', 1, emitter.Convert(emitter.RenderInfo(RenderInfoField.DrawId), 'u'), Number(PositionRangeSlots - 1));
        Val first = emitter.Apply(ShaderOp.Multiply, 'u', 1, draw, Number(PositionRangeWords));
        Val slot = emitter.Declare(first.As($"min(uint(rinfo.draw_id), {PositionRangeSlots - 1}u) * {PositionRangeWords}u"), "posr_slot");
        Val position = emitter.BuiltIn(ShaderBuiltIn.Position);
        Val z = emitter.Component(position, 2), w = emitter.Component(position, 3);
        Val[] values = [z, w, emitter.Apply(ShaderOp.Divide, 'f', 1, z, w).As("gl_Position.z / gl_Position.w")];
        for (int i = 0; i < values.Length; i++)
        {
            Val ordered = OrderedBits(emitter, values[i]);
            for (int word = i * 2; word <= i * 2 + 1; word++)
            {
                Val index = emitter.Apply(ShaderOp.Add, 'u', 1, slot, Number((uint)word)).As($"posr_slot + {word}u");
                emitter.UpdateWord("posr.pos_range", PositionRangeBinding, index, ordered, word % 2 != 0 ? WordUpdate.Highest : WordUpdate.Lowest);
            }
        }
    }

    /// <summary><see cref="PositionRangeBuffer.OrderedBits"/> (the GLSL's posr_order).</summary>
    private static Val OrderedBits(IShaderEmitter emitter, Val value)
    {
        Val bits = emitter.Apply(ShaderOp.FloatBitsToUint, 'u', 1, value);
        Val sign = emitter.Constant("0x80000000u", 'u', 0x80000000);
        Val negative = emitter.Apply(ShaderOp.NotEqual, 'b', 1, emitter.Apply(ShaderOp.And, 'u', 1, bits, sign), emitter.Constant("0u", 'u', 0));
        Val ordered = emitter.Apply(ShaderOp.Select, 'u', 1, negative, emitter.Apply(ShaderOp.Complement, 'u', 1, bits), emitter.Apply(ShaderOp.Or, 'u', 1, bits, sign));
        return ordered.As($"posr_order({value})");
    }
}
