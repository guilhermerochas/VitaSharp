using System.Buffers.Binary;
using System.Text;

namespace VitaSharp.Tests;

/// <summary>
/// The variant that opens one of the system's dialogs as it starts and goes on drawing frames: <see cref="Idle"/> while the
/// dialog is open, then the answer it got as the frame's colour.
/// </summary>
public static partial class SyntheticTitle
{
    /// <summary>The dialogs the variant can open.</summary>
    public enum Dialog
    {
        /// <summary>sceMsgDialog with the buttons of its own type.</summary>
        Message,

        /// <summary>sceMsgDialog with a progress bar, which the title closes after some frames.</summary>
        Progress,

        /// <summary>A message of the save data dialog.</summary>
        SaveData,

        /// <summary>sceImeDialog; the first two letters typed are in the colour.</summary>
        Text,
    }

    /// <summary>How many frames the title shows its progress bar.</summary>
    public const uint ProgressFrames = 20;

    private static readonly Dictionary<string, (string Library, uint LibraryNid, uint Nid)> s_dialogImports = new()
    {
        ["sceMsgDialogInit"] = ("SceCommonDialog", 0xC81AC6D0, 0x755FF270),
        ["sceMsgDialogGetStatus"] = ("SceCommonDialog", 0xC81AC6D0, 0x4107019E),
        ["sceMsgDialogGetResult"] = ("SceCommonDialog", 0xC81AC6D0, 0xBB3BFC89),
        ["sceMsgDialogClose"] = ("SceCommonDialog", 0xC81AC6D0, 0xC296D396),
        ["sceMsgDialogProgressBarSetValue"] = ("SceCommonDialog", 0xC81AC6D0, 0x9CDA5E0D),
        ["sceSaveDataDialogInit"] = ("SceCommonDialog", 0xC81AC6D0, 0xBF5248FA),
        ["sceSaveDataDialogGetSubStatus"] = ("SceCommonDialog", 0xC81AC6D0, 0xBA0542CA),
        ["sceSaveDataDialogGetResult"] = ("SceCommonDialog", 0xC81AC6D0, 0xB2FF576E),
        ["sceImeDialogInit"] = ("SceCommonDialog", 0xC81AC6D0, 0x1E7043BF),
        ["sceImeDialogGetStatus"] = ("SceCommonDialog", 0xC81AC6D0, 0xCF0431FD),
        ["sceImeDialogGetResult"] = ("SceCommonDialog", 0xC81AC6D0, 0x2EB3D046),
        ["sceDisplaySetFrameBuf"] = ("SceDisplayUser", 0x4FAACD11, 0x7A410B64),
        ["sceDisplayWaitVblankStart"] = ("SceDisplay", 0x5ED8F994, 0x5795E898),
    };

    /// <summary>The frame's colour after a message: the dialog's result and the button it returned.</summary>
    public static (byte R, byte G, byte B) Answer(uint result, uint button) => ((byte)button, (byte)result, 0xA0);

    /// <summary>The frame's colour after a text: the button it returned, and its first two letters.</summary>
    public static (byte R, byte G, byte B) Answer(uint button, string text) => ((byte)text[0], (byte)button, (byte)(text[1] ^ 0xA0));

    /// <summary><see cref="Install"/> with the variant that opens <paramref name="dialog"/>.</summary>
    /// <param name="buttons">SceMsgDialogButtonType, or the save data dialog's.</param>
    public static string InstallDialog(string fsRoot, Dialog dialog, uint buttons = 0)
    {
        string app = Install(fsRoot);
        File.WriteAllBytes(Path.Combine(app, "eboot.bin"), DialogElf(dialog, buttons));
        return app;
    }

    private static byte[] DialogElf(Dialog dialog, uint buttons)
    {
        const uint CodeOff = 0x600, DataOff = 0x800, SegmentSize = 0x1000, Frame = Base + 0x1000;
        const uint Param = Base + DataOff, Inner = Param + 0x100, Text = Param + 0x200, Labels = Param + 0x280, Typed = Param + 0x300, Result = Param + 0x400,
            FrameBuffer = Param + 0x500;
        byte[] seg = new byte[SegmentSize];
        void W32(uint address, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(seg.AsSpan((int)(address - Base)), value);
        Dictionary<string, uint> stubOf = ModuleInfo(seg, s_dialogImports, CodeOff);

        Encoding.UTF8.GetBytes("Continue from the last save?").CopyTo(seg, (int)(Text - Base));
        string family = dialog switch
        {
            Dialog.SaveData => "sceSaveDataDialog",
            Dialog.Text => "sceImeDialog",
            _ => "sceMsgDialog",
        };
        switch (dialog)
        {
            case Dialog.Message:
                W32(Param + 0x50, 1); // a message of the game
                W32(Param + 0x54, Inner);
                W32(Inner, buttons);
                W32(Inner + 4, Text);
                W32(Inner + 8, Labels); // the three buttons of type 5: label, size
                for (uint i = 0; i < 3; i++)
                {
                    W32(Labels + i * 8, Labels + 0x20 + i * 0x10);
                    Encoding.UTF8.GetBytes($"Choice {i + 1}").CopyTo(seg, (int)(Labels - Base + 0x20 + i * 0x10));
                }

                break;
            case Dialog.Progress:
                W32(Param + 0x50, 4);
                W32(Param + 0x60, Inner);
                W32(Inner + 0x2C, Text);
                break;
            case Dialog.SaveData:
                W32(Param + 0x50, 3); // a message of the game
                W32(Param + 0x60, Inner);
                W32(Inner, buttons);
                W32(Inner + 4, Text);
                break;
            case Dialog.Text:
                W32(Param + 0x2C, 8); // the longest text
                W32(Param + 0x34, Typed);
                break;
        }

        W32(FrameBuffer, 0x18);
        W32(FrameBuffer + 4, Frame);
        W32(FrameBuffer + 8, Width);
        W32(FrameBuffer + 16, Width);
        W32(FrameBuffer + 20, Height);

        var a = new ArmCode(Base + CodeOff);
        a.LdrLiteral(0, Param);
        a.Bl(stubOf[$"{family}Init"]);
        a.LdrLiteral(4, Abgr(Idle));                 // r4: the colour
        a.LdrLiteral(5, ProgressFrames);             // r5: frames until the title closes the dialog
        if (dialog == Dialog.Progress)
        {
            a.Emit(0xE3A00000);                      // mov r0, #0
            a.Emit(0xE3A01032);                      // mov r1, #50
            a.Bl(stubOf["sceMsgDialogProgressBarSetValue"]);
        }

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
        if (dialog == Dialog.Progress)
        {
            a.Emit(0xE2555001);                      // subs r5, r5, #1
            a.Branch("status", 0x1);                 // bne status
            a.Bl(stubOf["sceMsgDialogClose"]);
            a.Label("status");
        }

        a.Bl(stubOf[dialog == Dialog.SaveData ? "sceSaveDataDialogGetSubStatus" : $"{family}GetStatus"]);
        a.Emit(0xE3500002);                          // cmp r0, #2          finished
        a.Branch("loop", 0x1);                       // bne loop
        a.LdrLiteral(0, Result);
        a.Bl(stubOf[$"{family}GetResult"]);
        a.LdrLiteral(0, Result);
        a.Emit(0xE5901004);                          // ldr r1, [r0, #4]    the result (a text: the button)
        a.LdrLiteral(4, 0xFFA00000);
        a.Emit(0xE1844401);                          // orr r4, r4, r1, lsl #8
        if (dialog == Dialog.Text)
        {
            a.LdrLiteral(0, Typed);
            a.Emit(0xE5901000);                      // ldr r1, [r0]        two UTF-16 letters
            a.Emit(0xE0244001);                      // eor r4, r4, r1
        }
        else
        {
            a.Emit(0xE5901008);                      // ldr r1, [r0, #8]    the button
            a.Emit(0xE1844001);                      // orr r4, r4, r1
        }

        a.Branch("loop", 0xE);
        byte[] code = a.Assemble();
        if (CodeOff + code.Length > DataOff)
        {
            throw new InvalidOperationException("code too long");
        }

        code.CopyTo(seg, (int)CodeOff);
        return WriteElf(seg, Frame - Base + Width * Height * 4);
    }
}
