using VitaSharp.Core.Compat.Kernel;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.AllegrexAsm;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>A title on the reimplemented kernel draws with the CPU: its picture on the Vita's screen, and the pad moves it.</summary>
public sealed partial class PspKernelSourceTests
{
    private const int Width = 480;
    private const int Height = 272;
    private const int S0 = 16;
    private const int S1 = 17;
    private const int S2 = 18;
    private const int S3 = 19;
    private const uint White = 0xFFFFFFFF;
    private const string Display = "sceDisplay";
    private const string Controller = "sceCtrl";

    /// <summary>ScePspemu's framebuffer block: its id and address.</summary>
    private (int Block, uint Address) AllocateScreen()
    {
        using (ProcessScope.Enter(_harness.Emu))
        {
            uint basePointer = _harness.Alloc(4);
            int block = Call(_harness.Module<SysmemKernel>(), "ksceKernelAllocMemBlock", _harness.Str("ScePspemuFrameBuffer"), 0x0C20D060u, 0x88000u, 0u);
            Assert.Equal(0, Call(_harness.Module<SysmemKernel>(), "ksceKernelGetMemBlockBase", block, basePointer));
            return (block, GuestMemory.R32(basePointer));
        }
    }

    /// <summary>Waits until the whole screen is the picture <paramref name="pixel"/> (x, y) says; else the first pixel that is
    /// not.</summary>
    private void WaitForPicture(uint address, Func<int, int, uint> pixel)
    {
        string wrong = "";
        bool shown = Compat.Runner!.WaitUntil(
            () =>
            {
                for (int y = 0; y < Height; y++)
                {
                    for (int x = 0; x < Width; x++)
                    {
                        uint actual = GuestMemory.R32(address + (uint)((y * 0x800) + (x * 4)));
                        if (actual != pixel(x, y))
                        {
                            wrong = $"({x}, {y}) is 0x{actual:X8}, not 0x{pixel(x, y):X8}";
                            return false;
                        }
                    }
                }

                return true;
            },
            5_000_000,
            () => false);
        Assert.True(shown, $"{wrong}; {string.Join('\n', Compat.DiagnosticLines())}");
    }

    private static uint Expand(int value, int bits)
    {
        return (uint)((value << (8 - bits)) | (value >> ((2 * bits) - 8)));
    }

    /// <summary>A 16-bit pixel's colour on the screen: red lowest, then green, blue and alpha.</summary>
    private static uint Colour(int pixel, uint format)
    {
        return format switch
        {
            0 => Expand(pixel & 31, 5) | (Expand((pixel >> 5) & 63, 6) << 8) | (Expand(pixel >> 11, 5) << 16) | 0xFF000000,
            1 => Expand(pixel & 31, 5) | (Expand((pixel >> 5) & 31, 5) << 8) | (Expand((pixel >> 10) & 31, 5) << 16) | (pixel >> 15 != 0 ? 0xFF000000 : 0),
            _ => Expand(pixel & 15, 4) | (Expand((pixel >> 4) & 15, 4) << 8) | (Expand((pixel >> 8) & 15, 4) << 16) | (Expand(pixel >> 12, 4) << 24),
        };
    }

    /// <summary>Every pixel is its own number; the title shows the picture from the next frame on and sleeps for good.</summary>
    [Theory]
    [InlineData(0u, 512)]
    [InlineData(1u, 576)]
    [InlineData(2u, 1024)]
    [InlineData(3u, 512)]
    [InlineData(3u, 576)]
    public void ATitlesPictureIsOnTheScreen(uint format, int stride)
    {
        (int block, uint address) = AllocateScreen();
        int pixelSize = format == 3 ? 4 : 2;
        uint store = format == 3 ? Sw(T1, T0, 0) : IType(0x29, T1, T0, 0);
        CompatPrxBuilder program = new CompatPrxBuilder("picture").Set(T0, 0x44000000).Set(T1, 0).Set(T2, (uint)(stride * Height));
        program.Code(store, Addiu(T1, T1, 1), Bne(T1, T2, -3), Addiu(T0, T0, pixelSize));
        program.Set(A0, 0x44000000).Set(A1, (uint)stride).Set(A2, format).Set(A3, 1).Call(Display, "sceDisplaySetFrameBuf");
        program.Call("ThreadManForUser", "sceKernelSleepThread");
        _harness.OnGuest(_ =>
        {
            StartTitle(program.Build(), block);

            WaitForPicture(address, (x, y) => format == 3 ? (uint)((y * stride) + x) : Colour((ushort)((y * stride) + x), format));

            Assert.Equal(0, Call(Compat, "sceCompatStop"));
        });
    }

    /// <summary>A homebrew with two framebuffers: the background is the buttons, a white point is where the stick is.</summary>
    [Fact]
    public void ATitleAnswersThePadOnTheScreen()
    {
        (int block, uint address) = AllocateScreen();
        CompatPrxBuilder program = new CompatPrxBuilder("homebrew").Set(A0, 0).Set(A1, Width).Set(A2, Height).Call(Display, "sceDisplaySetMode");
        program.Set(A0, 1).Call(Controller, "sceCtrlSetSamplingMode").Set(S0, 0x44000000).Set(S1, 0x44088000);
        uint frame = program.Size;
        program.Address(A0, "pad").Set(A1, 1).Call(Controller, "sceCtrlReadBufferPositive");

        // the background, then the point at left x, left y
        program.Address(T0, "pad").Code(Lw(S2, T0, 4), Lw(S3, T0, 8), Addu(T0, S0, Zero)).Set(T1, 512 * Height);
        program.Code(Sw(S2, T0, 0), Addiu(T1, T1, -1), Bne(T1, Zero, -3), Addiu(T0, T0, 4));
        program.Code(IType(0x0C, T0, S3, 0xFF), RType(0, T0, 0, T0, 2), RType(2, T1, 0, S3, 8), IType(0x0C, T1, T1, 0xFF), RType(0, T1, 0, T1, 11));
        program.Code(Addu(T0, T0, T1), Addu(T0, T0, S0), Addiu(T1, Zero, -1), Sw(T1, T0, 0));
        program.Code(Addu(A0, S0, Zero)).Set(A1, 512).Set(A2, 3).Set(A3, 1).Call(Display, "sceDisplaySetFrameBuf").Call(Display, "sceDisplayWaitVblankStart");
        program.Code(Addu(T0, S0, Zero), Addu(S0, S1, Zero), Addu(S1, T0, Zero));
        program.Code(Beq(Zero, Zero, ((int)frame - (int)program.Size - 4) / 4), Nop).Data("pad", new byte[16]);
        _harness.OnGuest(_ =>
        {
            StartTitle(program.Build(), block);
            WaitForPicture(address, (x, y) => (x, y) == (128, 128) ? White : 0);

            uint pad = _harness.Alloc(12);
            foreach ((uint buttons, int left, int top) in new[] { (0x4000u, 200, 20), (0x4020u, 0, 255), (0u, 255, 0) })
            {
                GuestMemory.W32(pad, GuestMemory.R32(pad) + 1);
                GuestMemory.W32(pad + 4, buttons);
                GuestMemory.W32(pad + 8, (uint)(left | (top << 8)) | 0x80800000);
                Assert.Equal(0, Call(Compat, "sceCompatWriteSharedCtrl", pad));
                WaitForPicture(address, (x, y) => (x, y) == (left, top) ? White : buttons);
            }

            // and the block is what the Vita's display shows
            Assert.Equal(0, Call(Compat, "sceCompatSetDisplayConfig", 0, 1u));
            uint shown = _harness.Alloc(0x1C);
            GuestMemory.W32(shown, 0x1C);
            Assert.Equal(0, Call(_harness.Module<Display>(), "sceDisplayGetFrameBuf", shown, 0u));
            Assert.Equal((address, 512u, 480u, 272u), (GuestMemory.R32(shown + 4), GuestMemory.R32(shown + 8), GuestMemory.R32(shown + 16), GuestMemory.R32(shown + 20)));
            Assert.Equal(0, Call(Compat, "sceCompatStop"));
        });
    }
}
