using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Every GXM texture format in every memory layout (linear, swizzled, tiled, linear strided, cube) sampled by a draw on
/// the software Vulkan device, then the same frames recorded as a GPU dump and replayed on a fresh renderer
/// (<see cref="GpuDumpPlayer"/>, what <c>replay-gpu --compare</c> runs): the replay presents the same pixels.
/// </summary>
[Collection("guest")]
public sealed class RendererTextureTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;

    private static readonly TexBase[] s_formats = Enum.GetValues<TexBase>();

    /// <summary>The GXM side of the workload, on whatever backend the emulator's GPU queue has.</summary>
    internal sealed class Workload
    {
        private readonly HleHarness _h;
        private readonly Gxm _g;
        public uint Ctx, Rt, Color, Data, Vp, Fp, FpCube, FpFetch, Verts, Idx, IdxPair;
        /// <summary>The cube textures among <see cref="Textures"/>: drawn with <see cref="FpCube"/>, whose unit 3 is a samplerCube.</summary>
        public readonly HashSet<uint> CubeTextures = [];
        public readonly List<uint> Textures = [];
        /// <summary>The format of each of <see cref="Textures"/>.</summary>
        public readonly List<TexBase> TextureFormats = [];
        private readonly uint _patcher, _fetchId, _vertexGxp;
        private readonly uint _vertexId, _fragmentId, _attribute, _stream;

        public Workload(HleHarness h, ushort multisample = 0, uint colorFormat = 0, uint scaleMode = 0, uint registerSize = 0)
        {
            _h = h;
            _g = h.Module<Gxm>();
            uint ip = h.Alloc(0x14), o = h.Word(0);
            GuestMemory.W32(ip + 4, 2);
            Assert.Equal(0, Call(_g, "sceGxmInitialize", ip));
            uint cp = h.Alloc(0x24);
            GuestMemory.W32(cp + 8, h.Alloc(0x1000));
            GuestMemory.W32(cp + 12, 0x1000);
            GuestMemory.W32(cp + 16, h.Alloc(0x10000));
            GuestMemory.W32(cp + 20, 0x10000);
            GuestMemory.W32(cp + 24, h.Alloc(0x10000));
            GuestMemory.W32(cp + 28, 0x10000);
            Assert.Equal(0, Call(_g, "sceGxmCreateContext", cp, new Ptr<uint>(o)));
            Ctx = GuestMemory.R32(o);
            uint rp = h.Alloc(0x14);
            GuestMemory.Write(rp + 4, (ushort)W);
            GuestMemory.Write(rp + 6, (ushort)H);
            GuestMemory.Write(rp + 8, (ushort)1);
            GuestMemory.Write(rp + 10, multisample);
            Assert.Equal(0, Call(_g, "sceGxmCreateRenderTarget", rp, new Ptr<uint>(o)));
            Rt = GuestMemory.R32(o);
            Data = h.Alloc(W * H * 8); // room for 64-bit colour formats
            Color = h.Alloc(0x40);
            Assert.Equal(0, Call(_g, "sceGxmColorSurfaceInit", Color, colorFormat, 0u, scaleMode, registerSize, (uint)W, (uint)H, (uint)W, Data));

            uint pp = h.Alloc(0x40);
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherCreate", pp, new Ptr<uint>(o)));
            uint patcher = GuestMemory.R32(o), vid = h.Word(0), fid = h.Word(0), cid = h.Word(0);
            Call(_g, "sceGxmShaderPatcherRegisterProgram", patcher, VertexProgram(h), new Ptr<uint>(vid));
            Call(_g, "sceGxmShaderPatcherRegisterProgram", patcher, SamplingFragmentProgram(h), new Ptr<uint>(fid));
            Call(_g, "sceGxmShaderPatcherRegisterProgram", patcher, SamplingFragmentProgram(h, cube: true), new Ptr<uint>(cid));
            uint bid = h.Word(0), fb = h.Word(0);
            Call(_g, "sceGxmShaderPatcherRegisterProgram", patcher, SamplingFragmentProgram(h, fragColor: true), new Ptr<uint>(bid));
            uint attr = h.Alloc(8), stream = h.Alloc(4), vp = h.Word(0), fp = h.Word(0), fc = h.Word(0);
            GuestMemory.Write(attr + 4, (byte)9); // F32
            GuestMemory.Write(attr + 5, (byte)4); // x, y, z, w
            GuestMemory.Write(stream, (ushort)16);
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherCreateVertexProgram", patcher, GuestMemory.R32(vid), attr, 1u, stream, 1u, new Ptr<uint>(vp)));
            // the vertex program argument is the SceGxmProgram the fragment program is made for (not the vertex program object)
            uint vertexGxp = GuestMemory.R32(GuestMemory.R32(vid));
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherCreateFragmentProgram", patcher, GuestMemory.R32(fid), 0u, 0u, 0u, vertexGxp, new Ptr<uint>(fp)));
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherCreateFragmentProgram", patcher, GuestMemory.R32(cid), 0u, 0u, 0u, vertexGxp, new Ptr<uint>(fc)));
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherCreateFragmentProgram", patcher, GuestMemory.R32(bid), 0u, 0u, 0u, vertexGxp, new Ptr<uint>(fb)));
            (_patcher, _fetchId, _vertexGxp) = (patcher, GuestMemory.R32(bid), vertexGxp);
            (_vertexId, _fragmentId, _attribute, _stream) = (GuestMemory.R32(vid), GuestMemory.R32(fid), attr, stream);
            Vp = GuestMemory.R32(vp);
            Fp = GuestMemory.R32(fp);
            FpCube = GuestMemory.R32(fc);
            FpFetch = GuestMemory.R32(fb);
            Verts = h.Alloc(48);
            Idx = h.Alloc(8);
            float[] v = [-1, -1, 0.5f, 1, 3, -1, 0.5f, 1, -1, 3, 0.5f, 1]; // a triangle over the whole surface
            for (int i = 0; i < v.Length; i++)
            {
                GuestMemory.Write(Verts + (uint)i * 4, v[i]);
            }

            GuestMemory.Write(Idx + 2, (ushort)1);
            GuestMemory.Write(Idx + 4, (ushort)2);
            // the triangle twice: a small programmable-blending draw of two pieces (VulkanRenderer.SingleFetch.cs)
            IdxPair = h.Alloc(12);
            for (uint i = 0; i < 6; i++)
            {
                GuestMemory.Write(IdxPair + i * 2, (ushort)(i % 3));
            }

            // one texture per format and layout over the same pseudo-random texels (and a palette)
            uint texels = h.Alloc(W * H * 16 * 6), palette = h.Alloc(256 * 4 + 64) + 63 & ~63u;
            var rng = new Random(7);
            for (uint i = 0; i < W * H * 16 * 6; i += 4)
            {
                GuestMemory.W32(texels + i, (uint)rng.Next());
            }

            for (uint i = 0; i < 256; i++)
            {
                GuestMemory.W32(palette + i * 4, 0xFF000000u | (i * 0x010203u));
            }

            foreach (TexBase f in s_formats)
            {
                foreach (string init in new[] { "sceGxmTextureInitLinear", "sceGxmTextureInitSwizzled", "sceGxmTextureInitTiled", "sceGxmTextureInitCube", "strided" })
                {
                    uint t = h.Alloc(16);
                    int r = init == "strided"
                        ? Call(_g, "sceGxmTextureInitLinearStrided", t, texels, (uint)f, (uint)W, (uint)H, (uint)W * 8)
                        : Call(_g, init, t, texels, (uint)f, (uint)W, (uint)H, 1u);
                    if (r != 0)
                    {
                        continue;
                    }

                    if (f is TexBase.P4 or TexBase.P8)
                    {
                        Call(_g, "sceGxmTextureSetPalette", t, palette);
                    }

                    Call(_g, "sceGxmTextureSetMinFilter", t, 1u);
                    Call(_g, "sceGxmTextureSetMagFilter", t, 1u);
                    Textures.Add(t);
                    TextureFormats.Add(f);
                    if (init == "sceGxmTextureInitCube")
                    {
                        CubeTextures.Add(t);
                    }
                }
            }
        }

        /// <summary>One scene per group of textures, each drawn once, and a present after each scene.</summary>
        /// <param name="finish">false: returns once everything is submitted, without waiting for the GPU (sceGxmFinish)</param>
        /// <param name="present">false: the scenes only</param>
        public int Run(int group, bool finish = true, bool present = true)
        {
            int frames = 0;
            for (int start = 0; start < Textures.Count; start += group)
            {
                Assert.Equal(0, Call(_g, "sceGxmBeginScene", Ctx, 0u, Rt, 0u, 0u, 0u, Color, 0u));
                Invoke(_g, "sceGxmSetVertexProgram", Ctx, Vp);
                Invoke(_g, "sceGxmSetFragmentProgram", Ctx, Fp);
                Invoke(_g, "sceGxmSetFrontDepthFunc", Ctx, 0x00E00000u); // ALWAYS
                Invoke(_g, "sceGxmSetCullMode", Ctx, 0u);
                Assert.Equal(0, Call(_g, "sceGxmSetVertexStream", Ctx, 0u, Verts));
                foreach (uint t in Textures.Skip(start).Take(group))
                {
                    Invoke(_g, "sceGxmSetFragmentProgram", Ctx, CubeTextures.Contains(t) ? FpCube : Fp);
                    Assert.Equal(0, Call(_g, "sceGxmSetFragmentTexture", Ctx, 3u, t));
                    Assert.Equal(0, Call(_g, "sceGxmDraw", Ctx, 0u, 0u, Idx, 3u));
                }
                Assert.Equal(0, Call(_g, "sceGxmEndScene", Ctx, 0u, 0u));
                if (present)
                {
                    _h.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
                }

                frames++;
            }
            if (finish)
            {
                Assert.Equal(0, Call(_g, "sceGxmFinish", Ctx));
            }

            return frames;
        }

        /// <summary>Releases <see cref="Vp"/> and <see cref="Fp"/> to their last reference and creates them again, as a game
        /// does with the programs of a level part it streams out and in. Writes the new handles to
        /// <paramref name="result"/> (two words), so a cycle allocates no guest memory of the test's own.</summary>
        public void RecreatePrograms(uint result)
        {
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherReleaseVertexProgram", _patcher, Vp));
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherReleaseFragmentProgram", _patcher, Fp));
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherCreateVertexProgram", _patcher, _vertexId, _attribute, 1u, _stream, 1u, new Ptr<uint>(result)));
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherCreateFragmentProgram", _patcher, _fragmentId, 0u, 0u, 0u, _vertexGxp, new Ptr<uint>(result + 4)));
            Vp = GuestMemory.R32(result);
            Fp = GuestMemory.R32(result + 4);
        }

        /// <summary>One scene with a programmable-blending draw (<see cref="FpFetch"/> reads the surface colour), drawn
        /// as two triangles: on a one-sample scene it renders in a fetch pass (VulkanRenderer.SingleFetch.cs).</summary>
        /// <param name="fragmentEnabled">false: the draw runs with the fragment program disabled (colour mask 0)</param>
        public void RunFetch(bool fragmentEnabled = true)
        {
            Assert.Equal(0, Call(_g, "sceGxmBeginScene", Ctx, 0u, Rt, 0u, 0u, 0u, Color, 0u));
            Invoke(_g, "sceGxmSetVertexProgram", Ctx, Vp);
            Invoke(_g, "sceGxmSetFragmentProgram", Ctx, FpFetch);
            Invoke(_g, "sceGxmSetFrontFragmentProgramEnable", Ctx, fragmentEnabled ? 0u : 0x00200000u); // SCE_GXM_FRAGMENT_PROGRAM_DISABLED
            Invoke(_g, "sceGxmSetFrontDepthFunc", Ctx, 0x00E00000u); // ALWAYS
            Invoke(_g, "sceGxmSetCullMode", Ctx, 0u);
            Assert.Equal(0, Call(_g, "sceGxmSetVertexStream", Ctx, 0u, Verts));
            Assert.Equal(0, Call(_g, "sceGxmSetFragmentTexture", Ctx, 3u, Textures[0]));
            Assert.Equal(0, Call(_g, "sceGxmDraw", Ctx, 0u, 0u, IdxPair, 6u));
            Assert.Equal(0, Call(_g, "sceGxmEndScene", Ctx, 0u, 0u));
            _h.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
            Assert.Equal(0, Call(_g, "sceGxmFinish", Ctx));
        }

        /// <summary>Creates another fragment program object of the programmable-blending program (as a game creating
        /// its programs while it loads), with the output register format <paramref name="outputFormat"/>.</summary>
        public uint CreateFetchProgram(uint outputFormat)
        {
            uint fp = _h.Word(0);
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherCreateFragmentProgram", _patcher, _fetchId, outputFormat, 0u, 0u, _vertexGxp, new Ptr<uint>(fp)));
            return GuestMemory.R32(fp);
        }

        /// <summary>Registers and creates a texture-sampling fragment program declaring an <paramref name="output"/> x
        /// <paramref name="components"/> output: with an integer type its draws write raw bits through the surface's
        /// integer view (as a G-buffer pass packing its words).</summary>
        public uint CreateRawProgram(ParamType output, byte components)
        {
            uint id = _h.Word(0), fp = _h.Word(0);
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherRegisterProgram", _patcher, Copy(_h, SamplingFragmentGxp(output: output, outputComponents: components)), new Ptr<uint>(id)));
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherCreateFragmentProgram", _patcher, GuestMemory.R32(id), 0u, 0u, 0u, _vertexGxp, new Ptr<uint>(fp)));
            return GuestMemory.R32(fp);
        }

        /// <summary>Registers <paramref name="gxp"/> and creates a fragment program object of it with the output
        /// register format <paramref name="outputFormat"/> (SceGxmOutputRegisterFormat; 0 = the declared output).</summary>
        /// <param name="blendInfo">a SceGxmBlendInfo word for the program (its colour mask in the low byte), or none</param>
        public uint CreateFragmentProgram(byte[] gxp, uint outputFormat, uint? blendInfo = null)
        {
            uint id = _h.Word(0), fp = _h.Word(0), info = blendInfo is { } b ? _h.Word(b) : 0u;
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherRegisterProgram", _patcher, Copy(_h, gxp), new Ptr<uint>(id)));
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherCreateFragmentProgram", _patcher, GuestMemory.R32(id), outputFormat, 0u, info, _vertexGxp, new Ptr<uint>(fp)));
            return GuestMemory.R32(fp);
        }

        /// <summary>Creates a vertex program object from <paramref name="gxp"/> with one attribute in attribute register 0 (the
        /// workload's by default: F32x4, 16 bytes a vertex).</summary>
        public uint CreateVertexProgram(byte[] gxp, byte format = 9, byte components = 4, ushort offset = 0, ushort stride = 16)
        {
            uint id = _h.Word(0), vertexProgram = _h.Word(0), attribute = _h.Alloc(8), stream = _h.Alloc(4);
            GuestMemory.Write(attribute + 2, offset);
            GuestMemory.Write(attribute + 4, format);
            GuestMemory.Write(attribute + 5, components);
            GuestMemory.Write(stream, stride);
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherRegisterProgram", _patcher, Copy(_h, gxp), new Ptr<uint>(id)));
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherCreateVertexProgram", _patcher, GuestMemory.R32(id), attribute, 1u, stream, 1u, new Ptr<uint>(vertexProgram)));
            return GuestMemory.R32(vertexProgram);
        }

        /// <summary>A vertex program object of <paramref name="gxp"/> with F32x4 attributes in one stream: each at its byte
        /// offset in the vertex, bound to its register index.</summary>
        public uint CreateVertexProgram(byte[] gxp, (ushort Offset, ushort RegIndex)[] attributes, ushort stride)
        {
            uint id = _h.Word(0), vertexProgram = _h.Word(0), attribute = _h.Alloc((uint)attributes.Length * 8), stream = _h.Alloc(4);
            for (int i = 0; i < attributes.Length; i++)
            {
                uint entry = attribute + (uint)i * 8;
                GuestMemory.Write(entry + 2, attributes[i].Offset);
                GuestMemory.Write(entry + 4, (byte)9); // F32
                GuestMemory.Write(entry + 5, (byte)4);
                GuestMemory.Write(entry + 6, attributes[i].RegIndex);
            }

            GuestMemory.Write(stream, stride);
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherRegisterProgram", _patcher, Copy(_h, gxp), new Ptr<uint>(id)));
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherCreateVertexProgram", _patcher, GuestMemory.R32(id), attribute, (uint)attributes.Length, stream, 1u,
                new Ptr<uint>(vertexProgram)));
            return GuestMemory.R32(vertexProgram);
        }

        /// <summary>Creates another fragment program object of the texture-sampling program with the blend info word
        /// <paramref name="blendInfo"/> (SceGxmBlendInfo: mask, colour/alpha functions, colour/alpha factors).</summary>
        public uint CreateBlendedProgram(uint blendInfo)
        {
            uint id = _h.Word(0), fp = _h.Word(0), info = _h.Word(blendInfo);
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherRegisterProgram", _patcher, Copy(_h, SamplingFragmentGxp()), new Ptr<uint>(id)));
            Assert.Equal(0, Call(_g, "sceGxmShaderPatcherCreateFragmentProgram", _patcher, GuestMemory.R32(id), 0u, 0u, info, _vertexGxp, new Ptr<uint>(fp)));
            return GuestMemory.R32(fp);
        }

        /// <summary>One scene drawing the whole surface once with <paramref name="fragmentProgram"/> and
        /// <paramref name="texture"/> on unit 3, and a present.</summary>
        public void RunWith(uint fragmentProgram, uint texture)
        {
            Assert.Equal(0, Call(_g, "sceGxmBeginScene", Ctx, 0u, Rt, 0u, 0u, 0u, Color, 0u));
            Invoke(_g, "sceGxmSetVertexProgram", Ctx, Vp);
            Invoke(_g, "sceGxmSetFragmentProgram", Ctx, fragmentProgram);
            Invoke(_g, "sceGxmSetFrontDepthFunc", Ctx, 0x00E00000u); // ALWAYS
            Invoke(_g, "sceGxmSetCullMode", Ctx, 0u);
            Assert.Equal(0, Call(_g, "sceGxmSetVertexStream", Ctx, 0u, Verts));
            Assert.Equal(0, Call(_g, "sceGxmSetFragmentTexture", Ctx, 3u, texture));
            Assert.Equal(0, Call(_g, "sceGxmDraw", Ctx, 0u, 0u, Idx, 3u));
            Assert.Equal(0, Call(_g, "sceGxmEndScene", Ctx, 0u, 0u));
            _h.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
            Assert.Equal(0, Call(_g, "sceGxmFinish", Ctx));
        }

        public void Terminate() => Call(_g, "sceGxmTerminate");
    }

    /// <summary>The vertex program's code: o0-o3 (position) and o4-o7 (texture coordinate 0) = pa0-pa3, the vertex.</summary>
    internal static readonly ulong[] s_vertexCode = [UsseEncoding.MovF32OutputFromPa(0, 0), UsseEncoding.MovF32OutputFromPa(4, 0)];

    /// <summary>The vertex program's GXP: position and texture coordinate 0 (four components) out, <see cref="s_vertexCode"/>.</summary>
    internal static byte[] VertexGxp()
    {
        byte[] d = new byte[0x100 + s_vertexCode.Length * 8];
        void W32(int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        W32(0, 0x00505847);
        W32(8, (uint)d.Length);
        W32(0x2C, 0x60 - 0x2C);     // varyings at 0x60
        W32(0x60 + 20, 7);          // vertex outputs 2: texture coordinate 0, four components
        // one parameter: the attribute "pos", F32x4 in pa0 (the patcher binds attribute register 0 to it)
        W32(0x24, 1);
        W32(0x28, 0x80 - 0x28);     // parameters at 0x80
        W32(0x80, 0x90 - 0x80);     // its name at 0x90
        d[0x84] = 0;                // attribute, F32
        d[0x85] = 4;                // four components, container 0
        W32(0x88, 1);               // array size
        W32(0x8C, 0);               // resource index: pa0
        "pos"u8.CopyTo(d.AsSpan(0x90));
        W32(0x3C, (uint)s_vertexCode.Length);
        W32(0x40, 0x100 - 0x40);    // primary program
        for (int i = 0; i < s_vertexCode.Length; i++)
        {
            W32(0x100 + i * 8, (uint)s_vertexCode[i]);
            W32(0x104 + i * 8, (uint)(s_vertexCode[i] >> 32));
        }
        return d;
    }

    /// <summary>A fragment program without code: its only input is a non-dependent texture read of texture coordinate 0
    /// through unit 3 (a fragment varying descriptor, as stripped programs have), stored as F32 in pa0-pa3, and its
    /// output is pa0-pa3 as F32x4: the draw shows the texture.</summary>
    /// <param name="unit">the texture unit of the read (3 by default)</param>
    /// <param name="fragColor">the program also reads the surface colour (programmable blending)</param>
    /// <param name="output">the declared output type (an integer type: raw bits through the surface's integer view)</param>
    /// <param name="outputComponents">the declared output components</param>
    internal static byte[] SamplingFragmentGxp(bool cube = false, bool fragColor = false, ParamType output = ParamType.F32, byte outputComponents = 4, uint unit = 3)
    {
        byte[] d = new byte[0x200];
        void W32(int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        W32(0, 0x00505847);
        W32(8, (uint)d.Length);
        W32(0x14, GxpProgram.FlagFragment | (fragColor ? GxpProgram.FlagFragColorUsed : 0));
        W32(0x2C, 0x100 - 0x2C);    // varyings at 0x100
        d[0x100 + 10] = (byte)output;
        d[0x100 + 11] = outputComponents; // output: F32x4 from pa0 by default
        d[0x100 + 12] = 1;          // one varying descriptor
        W32(0x110, 0x20);           // descriptors at 0x130
        W32(0x130, 0xF000);         // no attribute input, texture coordinate 0
        W32(0x134, unit);           // texture unit 3 by default
        W32(0x138, 3 << 6);         // four registers
        W32(0x13C, 3 << 4);         // stored as F32
        if (cube)
        {
            // one parameter: a samplerCube on unit 3 (a cube texture is read through a cube sampler)
            W32(0x24, 1);
            W32(0x28, 0x60 - 0x28); // parameters at 0x60
            W32(0x60, 0x70 - 0x60); // its name at 0x70
            d[0x64] = 2;            // sampler
            d[0x67] = 1 << 4;       // cube
            W32(0x6C, unit);        // unit 3 by default
            "env"u8.CopyTo(d.AsSpan(0x70));
        }
        return d;
    }

    private static uint Copy(HleHarness h, byte[] gxp)
    {
        uint p = h.Alloc((uint)gxp.Length);
        gxp.CopyTo(GuestMemory.Span(p, gxp.Length));
        return p;
    }

    internal static uint VertexProgram(HleHarness h) => Copy(h, VertexGxp());

    internal static uint SamplingFragmentProgram(HleHarness h, bool cube = false, bool fragColor = false) => Copy(h, SamplingFragmentGxp(cube, fragColor));

    private static VulkanRenderer NewRenderer(string frames) => new(new VulkanRendererOptions
    {
        VSync = false,
        AsyncShaders = false,
        AsyncPipelines = false,
        DumpFramesDir = frames,
        DumpEvery = 1,
    });

    [SoftwareVulkanFact]
    public void EveryTextureFormatAndLayoutSamplesAndTheDumpReplaysTheSame()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "vktex");
        string live = Path.Combine(h.Root, "live"), replay = Path.Combine(h.Root, "replay"), dump = Path.Combine(h.Root, "tex.vsgd");
        Directory.CreateDirectory(live);
        Directory.CreateDirectory(replay);
        var w = new Workload(h);
        Assert.True(w.Textures.Count > s_formats.Length * 3, $"only {w.Textures.Count} textures were accepted");

        VulkanRenderer renderer = NewRenderer(live);
        int frames;
        try
        {
            h.Emu.Gpu.Backend = renderer;
            // a first frame before the recording: the recorder starts at the next present
            w.Run(w.Textures.Count);
            var done = new ManualResetEventSlim();
            var rec = GpuDumpRecorder.Start(new GpuDumpOptions { Path = dump, Queue = h.Emu.Gpu, MaxFrames = 0, Header = new GpuDumpHeader { ["title-id"] = "PCSA00000" }, Finished = _ => done.Set() });
            Assert.NotNull(rec);
            // the recording starts at this present: every scene after it is in the dump
            h.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(w.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
            frames = w.Run(24);
            rec!.Stop();
            h.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(w.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
            h.Emu.Gpu.WaitIdle();
            Assert.True(done.Wait(30_000), "the dump was not finished");
            w.Terminate();
        }
        finally
        {
            h.Emu.Gpu.WaitIdle();
            h.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
        Assert.True(frames > 5);
        Assert.True(new FileInfo(dump).Length > 0);

        // the replay, on a fresh renderer and an empty guest memory: the same frames come out
        VulkanRenderer second = NewRenderer(replay);
        GpuDumpPlayStats stats;
        try
        {
            using var reader = new GpuDumpReader(dump);
            Assert.Equal("PCSA00000", reader.Header["title-id"]);
            stats = GpuDumpPlayer.Play(reader, second);
            second.Execute(new FinishCommand());
        }
        finally
        {
            second.Dispose();
        }
        Assert.True(stats.Draws >= w.Textures.Count, $"{stats.Draws} draws replayed of {w.Textures.Count}");
        Assert.True(stats.Frames >= frames);
        string[] liveFrames = Directory.GetFiles(live, "*.png").Order().ToArray();
        string[] replayFrames = Directory.GetFiles(replay, "*.png").Order().ToArray();
        Assert.NotEmpty(replayFrames);
        Assert.NotEmpty(liveFrames);
        // replay-gpu --compare: every replayed frame is one the game showed, pixel for pixel
        static string Hash(string f) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)));
        var shown = liveFrames.Select(Hash).ToHashSet();
        Assert.All(replayFrames, f => Assert.Contains(Hash(f), shown));

        // the front-end's replay-gpu on the dump: its statistics and a recompressed copy (a full replay needs a guest
        // memory of its own, one per process: GpuDumpPlayer above is the same replay in this process)
        Assert.Equal(0, VitaSharp.Desktop.ReplayGpu.Run(dump, ["--info"]));
        string small = Path.Combine(h.Root, "small.vsgd");
        Assert.Equal(0, VitaSharp.Desktop.ReplayGpu.Run(dump, [$"--recompress={small}", "--quality=1"]));
        using (var re = new GpuDumpReader(small))
        {
            int draws = 0;
            while (re.Next())
            {
                if (re.Kind == GpuDumpRecord.Draw)
                {
                    draws++;
                }
            }

            Assert.Equal(stats.Draws, draws); // the same commands, compressed again
        }
    }
}
