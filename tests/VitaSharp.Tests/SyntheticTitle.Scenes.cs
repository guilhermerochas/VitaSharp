namespace VitaSharp.Tests;

/// <summary>
/// The variant that renders a scene into each buffer and shows it through the display queue, with the buffer's sync object
/// in both, as games do: the GPU holds a scene until the display left its buffer, and the main thread waits for the GPU.
/// The frame's number is at <see cref="FrameNumber"/>; each buffer's first pixel is <see cref="BufferColour"/>.
/// </summary>
public static partial class SyntheticTitle
{
    /// <summary>The surface of the second thread's scenes, which is never shown.</summary>
    public const uint OffscreenPixels = Base + 0x11_0000;

    public static uint BufferColour(int buffer) => 0xFF0000FF | (uint)(buffer + 1) << 12;

    /// <summary><see cref="Install"/> with the variant that renders into <paramref name="buffers"/> displayed buffers (one
    /// or two) and, with <paramref name="secondThread"/>, into another surface from a second thread and context.</summary>
    public static string InstallScenes(string fsRoot, int buffers = 2, bool secondThread = false, string titleId = "VSTS00013")
    {
        string app = Install(fsRoot, titleId);
        File.WriteAllBytes(Path.Combine(app, "eboot.bin"), ScenesElf(buffers, secondThread));
        return app;
    }

    private static byte[] ScenesElf(int buffers, bool secondThread)
    {
        const uint CodeOff = 0x1000, DataOff = 0x2000, DataEnd = 0x3000;
        const uint Pixels = Base + 0x1_0000, PixelsSize = 0x8_0000, Rings = OffscreenPixels;
        byte[] seg = new byte[DataEnd];
        uint next = DataOff;
        uint Words(params uint[] words)
        {
            uint block = Base + next;
            for (int i = 0; i < words.Length; i++)
            {
                BitConverter.TryWriteBytes(seg.AsSpan((int)next + i * 4), words[i]);
            }

            next += (uint)(words.Length * 4 + 15) & ~15u;
            return block;
        }

        Dictionary<string, uint> stubOf = ModuleInfo(seg, new()
        {
            ["sceGxmInitialize"] = s_gxmImports["sceGxmInitialize"],
            ["sceGxmCreateContext"] = s_gxmImports["sceGxmCreateContext"],
            ["sceGxmCreateRenderTarget"] = s_gxmImports["sceGxmCreateRenderTarget"],
            ["sceGxmColorSurfaceInit"] = s_gxmImports["sceGxmColorSurfaceInit"],
            ["sceGxmSyncObjectCreate"] = ("SceGxm", 0xF76B66BD, 0x6A6013E1),
            ["sceGxmBeginScene"] = s_gxmImports["sceGxmBeginScene"],
            ["sceGxmEndScene"] = s_gxmImports["sceGxmEndScene"],
            ["sceGxmFinish"] = s_gxmImports["sceGxmFinish"],
            ["sceGxmDisplayQueueAddEntry"] = ("SceGxm", 0xF76B66BD, 0xEC5C26B5),
            ["sceDisplaySetFrameBuf"] = s_gxmImports["sceDisplaySetFrameBuf"],
            ["sceDisplayWaitVblankStart"] = s_gxmImports["sceDisplayWaitVblankStart"],
            ["sceKernelCreateThread"] = ("SceLibKernel", 0xCAE9ACE6, 0xC5C11EE7),
            ["sceKernelStartThread"] = ("SceLibKernel", 0xCAE9ACE6, 0xF08DE149),
        }, CodeOff);

        uint initializeParams = Words(0, 2, Base + CodeOff + 4, 4, 0); // two pending frames, the callback, its data's size
        uint[] contextParams = [Words(0, 0, Rings, 0x1000, Rings, 0x1_0000, Rings, 0x1_0000, 0), Words(0, 0, Rings, 0x1000, Rings, 0x1_0000, Rings, 0x1_0000, 0)];
        uint targetParams = Words(0, (Height << 16) | Width, 1, 0, 0);
        uint[] context = [Words(0), Words(0)];
        uint target = Words(0), threadName = Words(0x646E6F53, 0), thread = Words(0), offscreen = Words(new uint[16]);
        uint[] pixels = [.. Enumerable.Range(0, buffers).Select(i => Pixels + (uint)i * PixelsSize)];
        uint[] sync = [.. pixels.Select(_ => Words(0))];
        uint[] surface = [.. pixels.Select(_ => Words(new uint[16]))];
        uint[] entry = [.. pixels.Select(address => Words(Words(0x18, address, Width, 0, Width, Height)))];

        var a = new ArmCode(Base + CodeOff);
        void Call(string function, params Argument[] arguments) => a.Call(stubOf[function], arguments);
        a.Branch("start", 0xE);
        a.Emit(0xE92D4010);                           // push {r4, lr}      the callback: r0 = the entry's data
        a.Emit(0xE5900000);                           // ldr r0, [r0]
        a.Emit(0xE3A01001);                           // mov r1, #1          next vblank
        a.Bl(stubOf["sceDisplaySetFrameBuf"]);
        a.Bl(stubOf["sceDisplayWaitVblankStart"]);
        a.Emit(0xE8BD8010);                           // pop {r4, pc}

        uint secondEntry = a.Here;
        a.Emit(0xE24DD020);                           // sub sp, sp, #32
        a.Label("second");
        Call("sceGxmBeginScene", At(context[1]), 0u, At(target), 0u, 0u, 0u, offscreen, 0u);
        Call("sceGxmEndScene", At(context[1]), 0u, 0u);
        Call("sceGxmFinish", At(context[1]));
        a.Bl(stubOf["sceDisplayWaitVblankStart"]);
        a.Branch("second", 0xE);

        a.Label("start");
        a.Emit(0xE24DD020);                           // sub sp, sp, #32
        Call("sceGxmInitialize", initializeParams);
        Call("sceGxmCreateContext", contextParams[0], context[0]);
        Call("sceGxmCreateRenderTarget", targetParams, target);
        for (int i = 0; i < buffers; i++)
        {
            Call("sceGxmSyncObjectCreate", sync[i]);
            Call("sceGxmColorSurfaceInit", surface[i], 0u, 0u, 0u, 0u, (uint)Width, (uint)Height, (uint)Width, pixels[i]);
            a.LdrLiteral(0, pixels[i]);
            a.LdrLiteral(1, BufferColour(i));
            a.Emit(0xE5801000);                       // str r1, [r0]
        }

        if (secondThread)
        {
            Call("sceGxmCreateContext", contextParams[1], context[1]);
            Call("sceGxmColorSurfaceInit", offscreen, 0u, 0u, 0u, 0u, (uint)Width, (uint)Height, (uint)Width, OffscreenPixels);
            Call("sceKernelCreateThread", threadName, secondEntry, 0xBFu, 0x1000u, 0u, 0u, 0u);
            a.LdrLiteral(1, thread);
            a.Emit(0xE5810000);                       // str r0, [r1]
            Call("sceKernelStartThread", At(thread), 0u, 0u);
        }

        a.Emit(0xE3A04000);                           // mov r4, #0
        a.Label("loop");
        for (int i = 0; i < buffers; i++)
        {
            a.Emit(0xE2844001);                       // add r4, r4, #1
            a.LdrLiteral(1, FrameNumber);
            a.Emit(0xE5814000);                       // str r4, [r1]
            Call("sceGxmBeginScene", At(context[0]), 0u, At(target), 0u, 0u, At(sync[i]), surface[i], 0u);
            Call("sceGxmEndScene", At(context[0]), 0u, 0u);
            Call("sceGxmDisplayQueueAddEntry", At(sync[(i + buffers - 1) % buffers]), At(sync[i]), entry[i]);
            Call("sceGxmFinish", At(context[0]));
        }

        a.Branch("loop", 0xE);
        byte[] code = a.Assemble();
        if (CodeOff + code.Length > DataOff || next > DataEnd)
        {
            throw new InvalidOperationException("the code or the data is too long");
        }

        code.CopyTo(seg, (int)CodeOff);
        return WriteElf(seg, GxmMemorySize);
    }
}
