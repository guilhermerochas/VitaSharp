namespace VitaSharp.Tests;

/// <summary>
/// The variant that shows its frames through the GXM display queue, as games do: the queue's callback sets the
/// framebuffer and waits for it to be on screen, so one of its threads is inside a callback nearly all the time. The frame's
/// number is at <see cref="FrameNumber"/> and, as the colour, in the first pixel.
/// </summary>
public static partial class SyntheticTitle
{
    /// <summary>Where the variant has the number of the frame it makes.</summary>
    public const uint FrameNumber = Base + 0x800;

    /// <summary><see cref="Install"/> with the variant that uses the display queue.</summary>
    public static string InstallDisplayQueue(string fsRoot, string titleId = "VSTS00003")
    {
        string app = Install(fsRoot, titleId);
        File.WriteAllBytes(Path.Combine(app, "eboot.bin"), DisplayQueueElf());
        return app;
    }

    private static byte[] DisplayQueueElf()
    {
        const uint CodeOff = 0x300, InitializeParams = Base + 0x820, Syncs = Base + 0x840, Entries = Base + 0x850, FrameBuffers = Base + 0x860;
        const uint Pixels = Base + 0x1_0000, PixelsSize = 0x8_0000;
        byte[] seg = new byte[0x900];
        void Words(uint address, params uint[] words)
        {
            for (int i = 0; i < words.Length; i++)
            {
                BitConverter.TryWriteBytes(seg.AsSpan((int)(address - Base) + i * 4), words[i]);
            }
        }

        Dictionary<string, uint> stubOf = ModuleInfo(seg, new()
        {
            ["sceGxmInitialize"] = s_gxmImports["sceGxmInitialize"],
            ["sceGxmSyncObjectCreate"] = ("SceGxm", 0xF76B66BD, 0x6A6013E1),
            ["sceGxmDisplayQueueAddEntry"] = ("SceGxm", 0xF76B66BD, 0xEC5C26B5),
            ["sceDisplaySetFrameBuf"] = s_gxmImports["sceDisplaySetFrameBuf"],
            ["sceDisplayWaitSetFrameBuf"] = ("SceDisplay", 0x5ED8F994, 0x9423560C),
        }, CodeOff);

        // the callback first: r0 = the entry's data, the address of a SceDisplayFrameBuf
        var a = new ArmCode(Base + CodeOff);
        a.Branch("start", 0xE);
        a.Emit(0xE92D4010);                           // push {r4, lr}
        a.Emit(0xE5900000);                           // ldr r0, [r0]
        a.Emit(0xE3A01001);                           // mov r1, #1          next vblank
        a.Bl(stubOf["sceDisplaySetFrameBuf"]);
        a.Bl(stubOf["sceDisplayWaitSetFrameBuf"]);
        a.Emit(0xE8BD8010);                           // pop {r4, pc}
        a.Label("start");
        a.LdrLiteral(0, InitializeParams);
        a.Bl(stubOf["sceGxmInitialize"]);
        for (uint i = 0; i < 2; i++)
        {
            a.LdrLiteral(0, Syncs + i * 4);
            a.Bl(stubOf["sceGxmSyncObjectCreate"]);
        }

        a.Emit(0xE3A04000);                           // mov r4, #0
        a.Label("loop");
        a.Emit(0xE2844001);                           // add r4, r4, #1
        a.LdrLiteral(1, FrameNumber);
        a.Emit(0xE5814000);                           // str r4, [r1]
        a.Emit(0xE38434FF);                           // orr r3, r4, #0xFF000000
        a.Emit(0xE3140001);                           // tst r4, #1          the second framebuffer in odd frames
        a.LdrLiteral(2, Pixels);
        a.LdrLiteral(2, Pixels + PixelsSize, cond: 0x1);
        a.Emit(0xE5823000);                           // str r3, [r2]
        a.LdrLiteral(0, Syncs + 4);
        a.LdrLiteral(0, Syncs, cond: 0x1);
        a.Emit(0xE5900000);                           // ldr r0, [r0]        the buffer on screen
        a.LdrLiteral(1, Syncs);
        a.LdrLiteral(1, Syncs + 4, cond: 0x1);
        a.Emit(0xE5911000);                           // ldr r1, [r1]        the new one
        a.LdrLiteral(2, Entries);
        a.LdrLiteral(2, Entries + 4, cond: 0x1);
        a.Bl(stubOf["sceGxmDisplayQueueAddEntry"]);
        a.Branch("loop", 0xE);
        a.Assemble().CopyTo(seg, (int)CodeOff);

        Words(InitializeParams, 0, 2, Base + CodeOff + 4, 4, 0); // two pending frames, the callback, its data's size
        Words(Entries, FrameBuffers, FrameBuffers + 0x20);
        Words(FrameBuffers, 0x18, Pixels, Width, 0, Width, Height);
        Words(FrameBuffers + 0x20, 0x18, Pixels + PixelsSize, Width, 0, Width, Height);
        return WriteElf(seg, GxmMemorySize);
    }
}
