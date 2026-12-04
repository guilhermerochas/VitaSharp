using System.Buffers.Binary;

namespace VitaSharp.Tests;

/// <summary>
/// The variant that opens the keyboard on its own screen (SceIme) as it starts and goes on drawing frames: <see cref="Idle"/>
/// until the player presses the keyboard's enter or close key, then the answer (<see cref="Answer(uint, string)"/>) with the event
/// it was told (4 = close, 5 = enter) and the first two letters of its text. Its filter refuses the letter x, and a first letter c puts the caret before it.
/// </summary>
public static partial class SyntheticTitle
{
    private static readonly Dictionary<string, (string Library, uint LibraryNid, uint Nid)> s_keyboardImports = new()
    {
        ["sceImeOpen"] = ("SceIme", 0, 0x0E050613),
        ["sceImeUpdate"] = ("SceIme", 0, 0x71D6898A),
        ["sceImeSetCaret"] = ("SceIme", 0, 0xD8342D2A),
        ["sceImeClose"] = ("SceIme", 0, 0x889A8421),
        ["sceDisplaySetFrameBuf"] = s_dialogImports["sceDisplaySetFrameBuf"],
        ["sceDisplayWaitVblankStart"] = s_dialogImports["sceDisplayWaitVblankStart"],
    };

    /// <summary><see cref="Install"/> with the variant that opens the keyboard.</summary>
    public static string InstallKeyboard(string fsRoot)
    {
        string app = Install(fsRoot);
        File.WriteAllBytes(Path.Combine(app, "eboot.bin"), KeyboardElf());
        return app;
    }

    private static byte[] KeyboardElf()
    {
        const uint CodeOff = 0x600, FilterOff = 0x740, HandlerOff = 0x780, DataOff = 0x800, SegmentSize = 0x1000, Frame = Base + 0x1000;
        const uint Param = Base + DataOff, Typed = Param + 0x300, Result = Param + 0x400, FrameBuffer = Param + 0x500;
        byte[] seg = new byte[SegmentSize];
        void W32(uint address, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(seg.AsSpan((int)(address - Base)), value);
        Dictionary<string, uint> stubOf = ModuleInfo(seg, s_keyboardImports, CodeOff);

        W32(Param + 0x1C, Param + 0x100); // its work memory
        W32(Param + 0x24, Base + HandlerOff);
        W32(Param + 0x28, Base + FilterOff);
        W32(Param + 0x30, 8); // the longest text
        W32(Param + 0x34, Typed);
        W32(FrameBuffer, 0x18);
        W32(FrameBuffer + 4, Frame);
        W32(FrameBuffer + 8, Width);
        W32(FrameBuffer + 16, Width);
        W32(FrameBuffer + 20, Height);

        var a = new ArmCode(Base + CodeOff);
        a.LdrLiteral(0, Param);
        a.Bl(stubOf["sceImeOpen"]);
        a.LdrLiteral(4, Abgr(Idle));                 // r4: the colour
        a.Label("loop");
        a.LdrLiteral(1, Frame);
        a.LdrLiteral(2, Width * Height);
        a.Label("fill");
        a.Emit(0xE4814004);                          // str r4, [r1], #4
        a.Emit(0xE2522001);                          // subs r2, r2, #1
        a.Branch("fill", 0x1);                       // bne fill
        a.LdrLiteral(0, FrameBuffer);
        a.Emit(0xE3A01001);                          // mov r1, #1
        a.Bl(stubOf["sceDisplaySetFrameBuf"]);
        a.Bl(stubOf["sceDisplayWaitVblankStart"]);
        a.Bl(stubOf["sceImeUpdate"]);
        a.LdrLiteral(0, Result);
        a.Emit(0xE5901000);                          // ldr r1, [r0]        the event that ended it
        a.Emit(0xE3510000);                          // cmp r1, #0
        a.Branch("loop", 0x0);                       // beq loop
        a.LdrLiteral(4, 0xFFA00000);
        a.Emit(0xE1844401);                          // orr r4, r4, r1, lsl #8
        a.LdrLiteral(0, Typed);
        a.Emit(0xE5901000);                          // ldr r1, [r0]        two UTF-16 letters
        a.Emit(0xE0244001);                          // eor r4, r4, r1
        a.Branch("loop", 0xE);
        Place(a, CodeOff, FilterOff);

        a = new ArmCode(Base + FilterOff);           // filter(output, outputLength, typed, typedLength)
        a.Emit(0xE1D230B0);                          // ldrh r3, [r2]
        a.Emit(0xE3530078);                          // cmp r3, #'x'
        a.Emit(0x13A00000);                          // movne r0, #0        as it was typed
        a.Emit(0x112FFF1E);                          // bxne lr
        a.Emit(0xE3A03000);                          // mov r3, #0
        a.Emit(0xE5813000);                          // str r3, [r1]
        a.Emit(0xE3A00001);                          // mov r0, #1          the output, which is empty
        a.Emit(0xE12FFF1E);                          // bx lr
        Place(a, FilterOff, HandlerOff);

        a = new ArmCode(Base + HandlerOff);          // handler(arg, event)
        a.Emit(0xE92D4010);                          // push {r4, lr}
        a.Emit(0xE5912000);                          // ldr r2, [r1]        the event's id
        a.Emit(0xE3520001);                          // cmp r2, #1
        a.Branch("answer", 0x1);                     // bne answer
        a.Emit(0xE5913010);                          // ldr r3, [r1, #16]   the text
        a.Emit(0xE1D330B0);                          // ldrh r3, [r3]
        a.Emit(0xE3530063);                          // cmp r3, #'c'
        a.Branch("return", 0x1);                     // bne return
        a.Emit(0xE591300C);                          // ldr r3, [r1, #12]   the caret
        a.Emit(0xE3530001);                          // cmp r3, #1
        a.Branch("return", 0x1);                     // bne return
        a.LdrLiteral(0, Param + 0x200);              // a SceImeCaret with the index 0
        a.Bl(stubOf["sceImeSetCaret"]);
        a.Branch("return", 0xE);
        a.Label("answer");
        a.Emit(0xE3520004);                          // cmp r2, #4
        a.Branch("return", 0xB);                     // blt return
        a.LdrLiteral(0, Result);
        a.Emit(0xE5802000);                          // str r2, [r0]
        a.Bl(stubOf["sceImeClose"]);
        a.Label("return");
        a.Emit(0xE8BD8010);                          // pop {r4, pc}
        Place(a, HandlerOff, DataOff);
        return WriteElf(seg, Frame - Base + Width * Height * 4);

        void Place(ArmCode part, uint offset, uint end)
        {
            byte[] code = part.Assemble();
            if (offset + code.Length > end)
            {
                throw new InvalidOperationException("code too long");
            }

            code.CopyTo(seg, (int)offset);
        }
    }
}
