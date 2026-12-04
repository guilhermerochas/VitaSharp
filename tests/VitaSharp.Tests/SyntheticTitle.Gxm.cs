using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Gxm;

namespace VitaSharp.Tests;

/// <summary>
/// The variant that draws with GXM: it sets libgxm up as a game does (context, render target, shader patcher) and every
/// frame renders a scene into one of two surfaces, in turn: the whole surface in <see cref="Idle"/>, then its lower half
/// in <see cref="Pressed"/>. Nothing is written into the framebuffers with the CPU, so only a renderer gives it a picture.
/// </summary>
public static partial class SyntheticTitle
{
    /// <summary>Memory of the variant, from <see cref="Base"/>.</summary>
    public const uint GxmMemorySize = 0x14_0000;

    /// <summary><see cref="Install"/> with the variant that draws with GXM.</summary>
    public static string InstallGxm(string fsRoot, string titleId = "VSTS00002")
    {
        string app = Install(fsRoot, titleId);
        File.WriteAllBytes(Path.Combine(app, "eboot.bin"), GxmElf());
        return app;
    }

    /// <summary>The functions it imports: the library, its NID, the function's NID.</summary>
    private static readonly Dictionary<string, (string Library, uint LibraryNid, uint Nid)> s_gxmImports = new()
    {
        ["sceGxmInitialize"] = ("SceGxm", 0xF76B66BD, 0xB0F1E4EC),
        ["sceGxmCreateContext"] = ("SceGxm", 0xF76B66BD, 0xE84CE5B4),
        ["sceGxmCreateRenderTarget"] = ("SceGxm", 0xF76B66BD, 0x207AF96B),
        ["sceGxmColorSurfaceInit"] = ("SceGxm", 0xF76B66BD, 0xED0F6E25),
        ["sceGxmTextureInitLinear"] = ("SceGxm", 0xF76B66BD, 0x4811AECB),
        ["sceGxmShaderPatcherCreate"] = ("SceGxm", 0xF76B66BD, 0x05032658),
        ["sceGxmShaderPatcherRegisterProgram"] = ("SceGxm", 0xF76B66BD, 0x2B528462),
        ["sceGxmShaderPatcherCreateVertexProgram"] = ("SceGxm", 0xF76B66BD, 0xB7BBA6D5),
        ["sceGxmShaderPatcherCreateFragmentProgram"] = ("SceGxm", 0xF76B66BD, 0x4ED2E49D),
        ["sceGxmBeginScene"] = ("SceGxm", 0xF76B66BD, 0x8734FF4E),
        ["sceGxmSetVertexProgram"] = ("SceGxm", 0xF76B66BD, 0x31FF8ABD),
        ["sceGxmSetFragmentProgram"] = ("SceGxm", 0xF76B66BD, 0xAD2F48D9),
        ["sceGxmSetFrontDepthFunc"] = ("SceGxm", 0xF76B66BD, 0x14BD831F),
        ["sceGxmSetCullMode"] = ("SceGxm", 0xF76B66BD, 0xE1CA72AE),
        ["sceGxmSetVertexStream"] = ("SceGxm", 0xF76B66BD, 0x895DF2E9),
        ["sceGxmSetFragmentTexture"] = ("SceGxm", 0xF76B66BD, 0x29C34DF5),
        ["sceGxmDraw"] = ("SceGxm", 0xF76B66BD, 0xBC059AFC),
        ["sceGxmEndScene"] = ("SceGxm", 0xF76B66BD, 0xFE300E2F),
        ["sceGxmFinish"] = ("SceGxm", 0xF76B66BD, 0x0733D8AE),
        ["sceDisplaySetFrameBuf"] = ("SceDisplayUser", 0x4FAACD11, 0x7A410B64),
        ["sceDisplayWaitVblankStart"] = ("SceDisplay", 0x5ED8F994, 0x5795E898),
    };

    /// <summary>An argument of a call: a value, or the word the title has at an address (a handle it was given).</summary>
    private readonly record struct Argument(uint Value, bool Loaded)
    {
        public static implicit operator Argument(uint value) => new(value, false);
    }

    private static Argument At(uint address) => new(address, true);

    /// <summary>Writes the module_info of a program whose code starts at <paramref name="codeOff"/> (ARM) and its import
    /// tables behind it: one entry, name, NID, stub address and stub per function. Returns the stubs' addresses.</summary>
    private static Dictionary<string, uint> ModuleInfo(byte[] seg, Dictionary<string, (string Library, uint LibraryNid, uint Nid)> functions, uint codeOff)
    {
        const uint ImportsOff = 0x60;
        void W32(uint off, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(seg.AsSpan((int)off), v);
        void W16(uint off, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(seg.AsSpan((int)off), v);

        uint count = (uint)functions.Count, names = ImportsOff + count * 0x34, tables = names + count * 16, stubs = tables + count * 8;
        var stubOf = new Dictionary<string, uint>();
        uint index = 0;
        foreach ((string function, (string library, uint libraryNid, uint nid)) in functions)
        {
            uint entry = ImportsOff + index * 0x34, name = names + index * 16, table = tables + index * 8, stub = stubs + index * 16;
            Encoding.ASCII.GetBytes(library).CopyTo(seg, (int)name);
            W16(entry, 0x34);
            W16(entry + 2, 1);
            W16(entry + 6, 1);
            W32(entry + 0x10, libraryNid);
            W32(entry + 0x14, Base + name);
            W32(entry + 0x1C, Base + table);
            W32(entry + 0x20, Base + table + 4);
            W32(table, nid);
            W32(table + 4, Base + stub);
            stubOf.Add(function, Base + stub);
            index++;
        }

        if (stubs + count * 16 > codeOff)
        {
            throw new InvalidOperationException("import tables overlap");
        }

        Encoding.ASCII.GetBytes("VitaSharpSynthetic").CopyTo(seg, 4);
        W16(2, 0x0101);
        W32(0x2C, ImportsOff);
        W32(0x30, ImportsOff + count * 0x34);
        W32(0x44, codeOff); // module_start
        W32(0x48, 0xFFFFFFFF);
        return stubOf;
    }

    /// <summary>The executable that draws with GXM.</summary>
    private static byte[] GxmElf()
    {
        // module_info and the import tables, the code, the data; the framebuffers and the context's rings are past the file
        const uint CodeOff = 0x1000, DataOff = 0x2000, DataEnd = 0x4000;
        const uint Surfaces = 0x1_0000, SurfaceSize = 0x8_0000, Rings = Surfaces + 2 * SurfaceSize;
        byte[] seg = new byte[DataEnd];
        void W32(uint off, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(seg.AsSpan((int)off), v);

        Dictionary<string, uint> stubOf = ModuleInfo(seg, s_gxmImports, CodeOff);

        // the data, one block after another; the addresses are the guest's
        uint next = DataOff;
        uint Data(uint size)
        {
            uint block = Base + next;
            next += (size + 15) & ~15u;
            return block;
        }

        uint Words(params uint[] words)
        {
            uint block = Data((uint)words.Length * 4);
            for (int i = 0; i < words.Length; i++)
            {
                W32(block - Base + (uint)i * 4, words[i]);
            }

            return block;
        }

        uint Bytes(byte[] bytes)
        {
            uint block = Data((uint)bytes.Length);
            bytes.CopyTo(seg, (int)(block - Base));
            return block;
        }

        uint Vertices(params float[] xy)
        {
            uint[] words = new uint[xy.Length * 2];
            for (int i = 0; i < xy.Length / 2; i++)
            {
                words[i * 4] = BitConverter.SingleToUInt32Bits(xy[i * 2]);
                words[i * 4 + 1] = BitConverter.SingleToUInt32Bits(xy[i * 2 + 1]);
                words[i * 4 + 2] = BitConverter.SingleToUInt32Bits(0.5f);
                words[i * 4 + 3] = BitConverter.SingleToUInt32Bits(1f);
            }

            return Words(words);
        }

        uint[] Texels((byte R, byte G, byte B) colour) => [.. Enumerable.Repeat(Abgr(colour), 64)];

        uint initializeParams = Words(0, 2, 0, 0, 0);
        uint contextParams = Words(0, 0, Base + Rings, 0x1000, Base + Rings + 0x1_0000, 0x1_0000, Base + Rings + 0x2_0000, 0x1_0000, 0);
        uint targetParams = Words(0, (Height << 16) | Width, 1, 0, 0); // width, height, one scene, no multisampling
        uint patcherParams = Data(0x40);
        uint vertexGxp = Bytes(RendererTextureTests.VertexGxp()), fragmentGxp = Bytes(RendererTextureTests.SamplingFragmentGxp());
        uint attribute = Words(0, 9 | (4 << 8)), stream = Words(16); // F32, four components; 16 bytes a vertex
        uint wholeVertices = Vertices(-1, -1, 3, -1, -1, 3), lowerVertices = Vertices(-1, -1, 1, -1, -1, 0, 1, 0);
        uint wholeIndices = Words(0 | (1 << 16), 2), lowerIndices = Words(0 | (1 << 16), 2 | (2 << 16), 1 | (3 << 16));
        uint wholeTexels = Words(Texels(Idle)), lowerTexels = Words(Texels(Pressed));
        uint wholeTexture = Data(16), lowerTexture = Data(16);
        uint context = Data(4), target = Data(4), patcher = Data(4), vertexId = Data(4), fragmentId = Data(4);
        uint vertexProgram = Data(4), fragmentProgram = Data(4);
        uint[] surface = [Data(0x40), Data(0x40)];
        uint[] pixels = [Base + Surfaces, Base + Surfaces + SurfaceSize];
        uint[] frameBuffer = [Words(0x18, pixels[0], Width, 0, Width, Height), Words(0x18, pixels[1], Width, 0, Width, Height)];
        if (next > DataEnd)
        {
            throw new InvalidOperationException("data too long");
        }

        var a = new ArmCode(Base + CodeOff);
        void Call(string function, params Argument[] arguments)
        {
            // the fifth argument on goes on the stack; r0-r3 last, r12 is the scratch register
            for (int i = arguments.Length - 1; i >= 0; i--)
            {
                int register = i < 4 ? i : 12;
                a.LdrLiteral(register, arguments[i].Value);
                if (arguments[i].Loaded)
                {
                    a.Emit(0xE5900000 | (uint)register << 16 | (uint)register << 12); // ldr register, [register]
                }

                if (i >= 4)
                {
                    a.Emit(0xE58DC000 | (uint)(i - 4) * 4);                           // str r12, [sp, #n]
                }
            }

            a.Bl(stubOf[function]);
        }

        a.Emit(0xE24DD020); // sub sp, sp, #32
        Call("sceGxmInitialize", initializeParams);
        Call("sceGxmCreateContext", contextParams, context);
        Call("sceGxmCreateRenderTarget", targetParams, target);
        Call("sceGxmShaderPatcherCreate", patcherParams, patcher);
        Call("sceGxmShaderPatcherRegisterProgram", At(patcher), vertexGxp, vertexId);
        Call("sceGxmShaderPatcherRegisterProgram", At(patcher), fragmentGxp, fragmentId);
        Call("sceGxmShaderPatcherCreateVertexProgram", At(patcher), At(vertexId), attribute, 1u, stream, 1u, vertexProgram);
        Call("sceGxmShaderPatcherCreateFragmentProgram", At(patcher), At(fragmentId), 0u, 0u, 0u, vertexGxp, fragmentProgram);
        Call("sceGxmTextureInitLinear", wholeTexture, wholeTexels, (uint)TexBase.U8U8U8U8, 8u, 8u, 1u);
        Call("sceGxmTextureInitLinear", lowerTexture, lowerTexels, (uint)TexBase.U8U8U8U8, 8u, 8u, 1u);
        for (int i = 0; i < 2; i++)
        {
            Call("sceGxmColorSurfaceInit", surface[i], 0u, 0u, 0u, 0u, (uint)Width, (uint)Height, (uint)Width, pixels[i]);
        }

        a.Label("loop");
        for (int i = 0; i < 2; i++)
        {
            Call("sceGxmBeginScene", At(context), 0u, At(target), 0u, 0u, 0u, surface[i], 0u);
            Call("sceGxmSetVertexProgram", At(context), At(vertexProgram));
            Call("sceGxmSetFragmentProgram", At(context), At(fragmentProgram));
            Call("sceGxmSetFrontDepthFunc", At(context), 0x00E00000u); // ALWAYS
            Call("sceGxmSetCullMode", At(context), 0u);
            Call("sceGxmSetVertexStream", At(context), 0u, wholeVertices);
            Call("sceGxmSetFragmentTexture", At(context), 3u, wholeTexture);
            Call("sceGxmDraw", At(context), 0u, 0u, wholeIndices, 3u);
            Call("sceGxmSetVertexStream", At(context), 0u, lowerVertices);
            Call("sceGxmSetFragmentTexture", At(context), 3u, lowerTexture);
            Call("sceGxmDraw", At(context), 0u, 0u, lowerIndices, 6u);
            Call("sceGxmEndScene", At(context), 0u, 0u);
            Call("sceGxmFinish", At(context));
            Call("sceDisplaySetFrameBuf", frameBuffer[i], 1u);
            Call("sceDisplayWaitVblankStart");
        }

        a.Branch("loop", 0xE);
        byte[] code = a.Assemble();
        if (CodeOff + code.Length > DataOff)
        {
            throw new InvalidOperationException("code too long");
        }

        code.CopyTo(seg, (int)CodeOff);
        return WriteElf(seg, GxmMemorySize);
    }
}
