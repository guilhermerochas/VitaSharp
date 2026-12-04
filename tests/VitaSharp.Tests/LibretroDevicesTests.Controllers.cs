using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The frontend's controllers as the console's: one on a handheld, up to four on a PS TV. What the game sees is
/// asked of its own SceCtrl.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    private const uint DeviceNone = 0, SetInputDescriptors = 11, SetControllerInfo = 35;
    private const byte Unpaired = 0, Physical = 1, Virtual = 2, DualShock3 = 4;

    /// <summary>The controllers of ports 1 to 3 (port 0's is <see cref="s_input"/>).</summary>
    private static readonly Dictionary<(uint Port, uint Device, uint Index, uint Id), short> s_otherPads = [];
    private static readonly Dictionary<(uint Port, uint Device, uint Index, uint Id), string> s_buttonNames = [];
    private static int s_portsDeclared;

    [Fact]
    public void AHandheldHasOnlyTheFirstController()
    {
        LoadWithPads(null);
        Hold(0, RetroPadButton.B);
        Hold(0, RetroPadButton.L3);
        Hold(1, RetroPadButton.A);
        Call("retro_run");
        Assert.Equal([Physical, Physical, Unpaired, Unpaired, Unpaired], Ports());
        Assert.Equal([VitaButtons.Cross, VitaButtons.Cross], [Buttons(0), Buttons(1)]);
        SetVibration(1, 0x20, 0x40);
        Call("retro_run");
        Assert.Empty(s_calls);
    }

    [Fact]
    public void OneControllerOnAPsTvIsOnPortOne()
    {
        LoadWithPads("pstv");
        Call("retro_run");
        Assert.Equal([Virtual, DualShock3, Unpaired, Unpaired, Unpaired], Ports());
        Hold(0, RetroPadButton.B);
        Hold(0, RetroPadButton.L3);
        Call("retro_run");
        Assert.Equal(VitaButtons.Cross | VitaButtons.L3, Buttons(1));
        Assert.Equal(VitaButtons.Cross | VitaButtons.L3, Buttons(0));
        Assert.Equal(VitaButtons.None, Buttons(2));
    }

    /// <summary>Buttons, sticks and vibration of each port; port 0 has them all together, as on the desktop.</summary>
    [Fact]
    public void FourControllersOnAPsTvHaveAPortEach()
    {
        LoadWithPads("pstv");
        Hold(0, RetroPadButton.B);
        Hold(1, RetroPadButton.A);
        Hold(2, RetroPadButton.Y);
        Hold(3, RetroPadButton.X);
        s_otherPads[(2, RetroApi.DeviceAnalog, RetroApi.AnalogLeft, RetroApi.AnalogX)] = 32767;
        Call("retro_run");
        Assert.Equal([Virtual, DualShock3, DualShock3, DualShock3, DualShock3], Ports());
        Assert.Equal([VitaButtons.Cross, VitaButtons.Circle, VitaButtons.Square, VitaButtons.Triangle],
            [Buttons(1), Buttons(2), Buttons(3), Buttons(4)]);
        Assert.Equal(VitaButtons.Cross | VitaButtons.Circle | VitaButtons.Square | VitaButtons.Triangle, Buttons(0));
        Assert.Equal([255, 128, 128, 255, 128], [LeftX(0), LeftX(1), LeftX(2), LeftX(3), LeftX(4)]);

        SetVibration(3, 0x10, 0xFF);
        Call("retro_run");
        Assert.Equal(["rumble 2 0 65535", "rumble 2 1 4112"], s_calls);
    }

    /// <summary>L2 and R2 are a PS TV's, with how far they are where the frontend says it. Fingers on the rear panel have R2.</summary>
    [Fact]
    public void ThePsTvsControllersHaveL2AndR2()
    {
        LoadWithPads("pstv");
        Hold(0, RetroPadButton.L2);
        Hold(0, RetroPadButton.R2);
        s_input[(RetroApi.DeviceAnalog, RetroApi.AnalogButton, (uint)RetroPadButton.L2)] = 0x4000;
        Hold(1, RetroPadButton.R2); // joins with it
        Call("retro_run");
        Assert.Equal((L2 | R2, 128, 255), Triggers(1));
        Assert.Equal((R2, 0, 255), Triggers(2));
        Assert.Equal((L2 | R2, 0, 0), Triggers(0));

        s_input[(RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerPressed)] = 1;
        Call("retro_run");
        Assert.Equal((L2, 128, 0), Triggers(1));
        Assert.Equal((R2, 0, 255), Triggers(2));
        Assert.Single(RetroCore.Emulator!.Host.Input!.GetTouches(true));
    }

    [Fact]
    public void TheHandheldHasNoL2AndR2()
    {
        LoadWithPads(null);
        Hold(0, RetroPadButton.L2);
        Hold(0, RetroPadButton.R2);
        Hold(0, RetroPadButton.L);
        Call("retro_run");
        Assert.Equal((VitaButtons.L1, 0, 0), Triggers(0));
    }

    /// <summary>The bits of L2 and R2 in the "2" functions.</summary>
    private const VitaButtons L2 = (VitaButtons)0x100, R2 = (VitaButtons)0x200;

    private static (VitaButtons Buttons, int L2, int R2) Triggers(int port)
    {
        byte[] data = Ask(32, buffer => Assert.Equal(1, HleHarness.Call(Controls(), "sceCtrlPeekBufferPositive2", port, buffer, 1u)));
        return ((VitaButtons)BitConverter.ToUInt32(data, 8), data[20], data[21]);
    }

    [Fact]
    public void AnEmptyPortStaysEmptyBetweenTwoControllers()
    {
        LoadWithPads("pstv");
        Hold(2, RetroPadButton.Y);
        Call("retro_run");
        Assert.Equal([Virtual, DualShock3, Unpaired, DualShock3, Unpaired], Ports());
        Assert.Equal([VitaButtons.None, VitaButtons.Square], [Buttons(2), Buttons(3)]);
    }

    /// <summary>A frontend plugs a controller in every port, there or not: one is the console's from its first button on
    /// (a real one is turned on with a button too) until the frontend takes it out.</summary>
    [Fact]
    public void AControllerComesAndGoesWhileTheGameRuns()
    {
        LoadWithPads("pstv");
        for (uint port = 0; port < 4; port++)
        {
            Plug(port, RetroApi.DeviceJoypad);
        }

        Call("retro_run");
        Assert.Equal([Virtual, DualShock3, Unpaired, Unpaired, Unpaired], Ports());

        Hold(1, RetroPadButton.A);
        Call("retro_run");
        s_otherPads.Clear();
        Call("retro_run");
        Plug(1, RetroApi.DeviceJoypad); // RetroArch tells every port again when one changes
        Assert.Equal([Virtual, DualShock3, DualShock3, Unpaired, Unpaired], Ports());

        Call("retro_reset"); // the console restarts, the controllers stay on
        Call("retro_run");
        Assert.Equal([Virtual, DualShock3, DualShock3, Unpaired, Unpaired], Ports());

        Hold(1, RetroPadButton.A);
        Plug(1, DeviceNone);
        Call("retro_run");
        Assert.Equal([Virtual, DualShock3, Unpaired, Unpaired, Unpaired], Ports());
        Assert.Equal([VitaButtons.None, VitaButtons.None], [Buttons(0), Buttons(2)]);

        Plug(1, RetroApi.DeviceJoypad);
        Call("retro_run");
        Assert.Equal([Virtual, DualShock3, DualShock3, Unpaired, Unpaired], Ports());
        Assert.Equal(VitaButtons.Circle, Buttons(2));
        Plug(7, RetroApi.DeviceJoypad); // a port the console does not have
    }

    /// <summary>Any controller answers a dialog, and the game gets nothing of any of them meanwhile.</summary>
    [Fact]
    public void ADialogHasEveryControllerOfAPsTv()
    {
        Option("vitasharp_console", "pstv");
        LoadDialog(SyntheticTitle.Dialog.Message, 1); // YES and NO
        UsePads();
        s_otherPads[(1, RetroApi.DeviceAnalog, RetroApi.AnalogLeft, RetroApi.AnalogY)] = -32768;
        Hold(1, RetroPadButton.Start);
        Call("retro_run");
        Assert.Equal([VitaButtons.None, VitaButtons.None], [Buttons(0), Buttons(2)]);
        Assert.Equal(128, LeftX(2));
        s_otherPads.Clear();
        Call("retro_run");

        Hold(1, RetroPadButton.A); // cancels: NO
        Call("retro_run");
        Call("retro_run");
        Assert.Equal(VitaButtons.None, Buttons(2)); // the press was the dialog's
        RunUntilShown(SyntheticTitle.Answer(0, 2));
    }

    /// <summary>The names of the buttons, and the four ports, in the frontend's menu.</summary>
    [Fact]
    public void TheFrontendKnowsTheButtonsOfTheFourPorts()
    {
        s_portsDeclared = 0;
        s_buttonNames.Clear();
        Set("retro_set_environment", (nint)(delegate* unmanaged[Cdecl]<uint, void*, byte>)&EnvironmentWithPorts);
        Call("retro_init");
        Assert.Equal(4, s_portsDeclared);
        for (uint port = 0; port < 4; port++)
        {
            Assert.Equal("Cross", s_buttonNames[(port, RetroApi.DeviceJoypad, 0, (uint)RetroPadButton.B)]);
            Assert.Equal("L3 (PS TV)", s_buttonNames[(port, RetroApi.DeviceJoypad, 0, (uint)RetroPadButton.L3)]);
            Assert.Equal("L2 (PS TV)", s_buttonNames[(port, RetroApi.DeviceJoypad, 0, (uint)RetroPadButton.L2)]);
            Assert.StartsWith("R2 (PS TV)", s_buttonNames[(port, RetroApi.DeviceJoypad, 0, (uint)RetroPadButton.R2)]);
            Assert.Equal("Right stick Y", s_buttonNames[(port, RetroApi.DeviceAnalog, RetroApi.AnalogRight, RetroApi.AnalogY)]);
        }

        Assert.Contains("input_descriptors = \"true\"", File.ReadAllLines(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Libretro", "vitasharp_libretro.info")));
        Assert.Contains("vitasharp_console=Console (next start); vita|pstv", s_declared);
    }

    private void LoadWithPads(string? console)
    {
        if (console != null)
        {
            Option("vitasharp_console", console);
        }

        UsePads();
        Load();
        HleHarness.Call(Controls(), "sceCtrlSetSamplingMode", 2u);
    }

    private static void UsePads()
    {
        s_otherPads.Clear();
        Set("retro_set_input_state", (nint)(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short>)&PadsState);
    }

    private static void Hold(uint port, RetroPadButton button)
    {
        if (port == 0)
        {
            s_input[(RetroApi.DeviceJoypad, 0, (uint)button)] = 1;
        }
        else
        {
            s_otherPads[(port, RetroApi.DeviceJoypad, 0, (uint)button)] = 1;
        }
    }

    private static void Plug(uint port, uint device)
    {
        ((delegate* unmanaged[Cdecl]<uint, uint, void>)Function("retro_set_controller_port_device"))(port, device);
    }

    private static Ctrl Controls() => RetroCore.Emulator!.Hle.Modules.OfType<Ctrl>().Single();

    private static byte[] Ports()
    {
        return Ask(5, info => Assert.Equal(0, HleHarness.Call(Controls(), "sceCtrlGetControllerPortInfo", info)));
    }

    private static VitaButtons Buttons(int port)
    {
        // the "2" functions give L3 and R3 too
        byte[] data = Ask(32, buffer => Assert.Equal(1, HleHarness.Call(Controls(), "sceCtrlPeekBufferPositive2", port, buffer, 1u)));
        return (VitaButtons)BitConverter.ToUInt32(data, 8);
    }

    private static int LeftX(int port)
    {
        return Ask(32, buffer => Assert.Equal(1, HleHarness.Call(Controls(), "sceCtrlPeekBufferPositive", port, buffer, 1u)))[12];
    }

    private static void SetVibration(int port, byte small, byte large)
    {
        Ask(8, state =>
        {
            GuestMemory.Write(state, small);
            GuestMemory.Write(state + 1, large);
            Assert.Equal(0, HleHarness.Call(Controls(), "sceCtrlSetActuator", port, state));
        });
    }

    private static byte[] Ask(uint size, Action<uint> question)
    {
        GuestMemory memory = GuestMemory.Instance!;
        uint buffer = memory.Alloc(size, "libretro-pads");
        try
        {
            question(buffer);
            return GuestMemory.Span(buffer, (int)size).ToArray();
        }
        finally
        {
            memory.Free(buffer);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static short PadsState(uint port, uint device, uint index, uint id)
    {
        return port == 0 ? s_input.GetValueOrDefault((device, index, id)) : s_otherPads.GetValueOrDefault((port, device, index, id));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte EnvironmentWithPorts(uint command, void* data)
    {
        switch (command)
        {
            case SetControllerInfo: // struct retro_controller_info: types, num_types
                for (nint* info = (nint*)data; info[0] != 0; info += 2)
                {
                    s_portsDeclared++;
                }

                return 1;
            case SetInputDescriptors: // struct retro_input_descriptor: port, device, index, id, description
                for (uint* descriptor = (uint*)data; *(nint*)(descriptor + 4) != 0; descriptor += 4 + sizeof(nint) / sizeof(uint))
                {
                    s_buttonNames[(descriptor[0], descriptor[1], descriptor[2], descriptor[3])] = Marshal.PtrToStringUTF8(*(nint*)(descriptor + 4))!;
                }

                return 1;
            default:
                delegate* unmanaged[Cdecl]<uint, void*, byte> rest = &Environment;
                return rest(command, data);
        }
    }
}
