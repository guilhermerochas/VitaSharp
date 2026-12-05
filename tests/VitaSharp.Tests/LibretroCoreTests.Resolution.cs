using System.Runtime.InteropServices;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The size of the pictures the frontend gets (the core option of the internal resolution), and the ones it already has.</summary>
public sealed unsafe partial class LibretroCoreTests
{
    private static readonly List<string> s_geometries = [];
    private static nint s_resolution;
    private static bool s_optionsChanged;
    private static bool s_takesLargerPictures;
    private static bool? s_canRepeat;
    private static int s_repeats;
    private static bool s_keepsScreen;
    private static uint[] s_screen = [];
    private static (short X, short Y)? s_pointer;

    /// <summary>The picture is the game's times the factor, and the frontend knows its largest size before the first one.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null, 1u)]
    [InlineData("1x", 1u)]
    [InlineData("2x", 2u)]
    [InlineData("3x", 3u)]
    public void ThePictureHasTheInternalResolution(string? option, uint factor)
    {
        LoadGxm(option, out IDisposable driver);
        using IDisposable _ = driver;
        RetroGameGeometry geometry = Geometry();
        Assert.Equal((960 * factor, 544 * factor), (geometry.BaseWidth, geometry.BaseHeight));
        Assert.Equal((960 * factor, 544 * factor), (geometry.MaxWidth, geometry.MaxHeight));
        Assert.Equal(960f / 544, geometry.AspectRatio);

        s_keepsScreen = true;
        RunUntilSize(factor);
        Assert.Equal((nuint)(SyntheticTitle.Width * factor * 4), s_picture.Pitch);
        for (int i = 0; i < s_screen.Length; i++)
        {
            Assert.Equal(Xrgb(i < s_screen.Length / 2 ? SyntheticTitle.Idle : SyntheticTitle.Pressed), s_screen[i] & 0xFFFFFF);
        }

        Assert.Contains(s_log, line => line.Contains($"libretro: picture of {480 * factor}x{272 * factor}, internal resolution {factor}x", StringComparison.Ordinal));
        Assert.Empty(s_geometries);
    }

    /// <summary>The same place of the frontend's window is the same place of the game at any factor, and the pointer and a dialog are
    /// drawn there, as large.</summary>
    [SoftwareVulkanFact]
    public void TouchesPointerAndDialogsAreWhereTheyWere()
    {
        Func<bool> isShown = HostPointer.IsShown;
        HostPointer.IsShown = static () => false;
        try
        {
            (TouchPoint touch, uint[] pointer, uint[] dialog) = Look("1x", 1);
            (TouchPoint Touch, uint[] Pointer, uint[] Dialog) larger = Look("4x", 4);
            Assert.Equal((touch.X, touch.Y), (larger.Touch.X, larger.Touch.Y));
            Assert.Equal(120 * 480 + 200, Array.FindIndex(pointer, pixel => pixel == 0)); // its tip, where the game is touched
            Assert.Equal((200, 120), ((int)(touch.X * 480), (int)(touch.Y * 272)));
            Assert.Equal(482 * 1920 + 802, Array.FindIndex(larger.Pointer, pixel => pixel == 0));
            Assert.Equal((960 * 544, 1920 * 1088), (dialog.Length, larger.Dialog.Length));
            for (int i = 0; i < dialog.Length; i++)
            {
                Assert.Equal(dialog[i], larger.Dialog[i / 960 * 2 * 1920 + i % 960 * 2]);
            }
        }
        finally
        {
            HostPointer.IsShown = isShown;
        }

        (TouchPoint Touch, uint[] Pointer, uint[] Dialog) Look(string option, uint factor)
        {
            LoadGxm(option, out IDisposable driver);
            using IDisposable _ = driver;
            RunUntilSize(factor);
            s_keepsScreen = true;
            s_pointer = ((short)(200.5 / 480 * 0xFFFE - 0x7FFF), (short)(120.5 / 272 * 0xFFFE - 0x7FFF));
            Call("retro_run");
            TouchPoint touch = Assert.Single(RetroCore.Services!.Input!.GetTouches(false));
            uint[] pointer = Pixels();
            s_pointer = null;
            for (int frame = 0; frame <= PointerCursor.FramesAtRest; frame++)
            {
                Call("retro_run");
            }

            RetroCore.Services.MessageDialog!.Open(new MessageDialogRequest("?", [new("OK", 1)]), static _ => { });
            Call("retro_run");
            uint[] dialog = Pixels();
            Call("retro_unload_game");
            Call("retro_deinit");
            return (touch, pointer, dialog);
        }

        static uint[] Pixels() => Array.ConvertAll(s_screen, static pixel => pixel & 0xFFFFFF);
    }

    /// <summary>The option changes while the game runs: the frontend is told before a larger picture arrives, with its drivers started anew
    /// only when the largest size grows.</summary>
    [SoftwareVulkanFact]
    public void TheInternalResolutionChangesWhileTheGameRuns()
    {
        LoadGxm(null, out IDisposable driver);
        using IDisposable _ = driver;
        RunUntilSize(1);
        Choose("2x");
        RunUntilSize(2);
        Assert.Equal(["system 1920x1088 of 1920x1088"], s_geometries);
        Choose("1x");
        RunUntilSize(1);
        Choose("2x");
        RunUntilSize(2);
        Assert.Equal(["system 1920x1088 of 1920x1088", "picture 960x544", "picture 1920x1088"], s_geometries);
        Assert.Equal(1920u, Geometry().MaxWidth);

        Call("retro_reset"); // the frontend does not ask for the size again
        s_picture = default;
        RunUntilSize(2);

        s_takesLargerPictures = false;
        Choose("4x");
        for (int frame = 0; frame < 20; frame++)
        {
            Call("retro_run");
            Assert.True(s_picture.Width <= 960, $"{s_picture}");
        }

        Assert.Contains(s_log, line => line.Contains("4x when the game is opened again", StringComparison.Ordinal));
        Call("retro_unload_game");
        s_picture = default;
        s_geometries.Clear();
        Assert.True(LoadGame(GxmEboot()), string.Join('\n', s_log));
        Assert.Equal(3840u, Geometry().MaxWidth);
        RunUntilSize(4);
        Assert.Empty(s_geometries);
        Assert.DoesNotContain("shutdown", s_calls);
    }

    /// <summary>A state has no internal resolution: it goes on in the player's.</summary>
    [SoftwareVulkanFact]
    public void AStateIsLoadedInAnotherInternalResolution()
    {
        using var state = new StateBuffer(StateSize());
        LoadGxm("2x", out IDisposable driver);
        using IDisposable _ = driver;
        RunUntilSize(2);
        Assert.True(state.Save(), string.Join('\n', s_log));
        Choose("1x");
        Call("retro_run"); // the load comes while the renderer changes
        Assert.True(state.Load(), string.Join('\n', s_log));
        s_picture = default;
        RunUntilSize(1);
        Assert.True(state.Save(), string.Join('\n', s_log));
        Choose("2x");
        RunUntilSize(2);
        Assert.True(state.Load(), string.Join('\n', s_log));
        s_picture = default;
        RunUntilSize(2);
    }

    /// <summary>An image the frontend has is not sent again, where it says that it keeps it; a changed one always is.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public void TheSameImageIsSentOnce(bool? canRepeat)
    {
        s_canRepeat = canRepeat;
        string eboot = InstallTitle();
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        RunUntil(SyntheticTitle.Idle);
        GpuQueue gpu = RetroCore.Emulator!.Gpu;
        IGpuBackend display = gpu.Backend!;
        gpu.Backend = new StillDisplay();
        gpu.WaitIdle();
        Call("retro_run"); // the last image that was on its way
        Call("retro_run");

        s_repeats = 0;
        s_calls.Clear();
        for (int frame = 0; frame < RetroCore.MostRepeats + 1; frame++)
        {
            Call("retro_run");
        }

        // one is sent again, for a frontend that lost it
        Assert.Equal(canRepeat == true ? RetroCore.MostRepeats : 0, s_repeats);
        Assert.Equal(RetroCore.MostRepeats + 1, s_calls.Count(call => call == "video"));

        s_repeats = 0;
        RetroCore.Services!.MessageDialog!.Open(new MessageDialogRequest("?", [new("OK", 1)]), static _ => { });
        Call("retro_run");
        Assert.Equal((0, 960u), (s_repeats, s_picture.Width));
        s_heldButton = 0; // answers it
        Call("retro_run");
        Call("retro_run");
        Assert.Equal((uint)SyntheticTitle.Width, s_picture.Width);

        s_heldButton = uint.MaxValue;
        Call("retro_run");
        gpu.Backend = display;
        s_heldButton = 0;
        RunUntil(SyntheticTitle.Pressed);
    }

    private static void ForgetVideo()
    {
        s_geometries.Clear();
        s_resolution = 0;
        s_optionsChanged = false;
        s_takesLargerPictures = true;
        s_canRepeat = null;
        s_repeats = 0;
        s_keepsScreen = false;
        s_screen = [];
        s_pointer = null;
    }

    private static byte? AnswerVideo(uint command, void* data)
    {
        switch (command)
        {
            case RetroApi.EnvironmentGetCanDupe when s_canRepeat is { } canRepeat:
                *(byte*)data = canRepeat ? (byte)1 : (byte)0;
                return 1;
            case RetroApi.EnvironmentSetGeometry:
                s_geometries.Add($"picture {((RetroGameGeometry*)data)->BaseWidth}x{((RetroGameGeometry*)data)->BaseHeight}");
                return 1;
            case RetroApi.EnvironmentSetSystemAvInfo when s_takesLargerPictures:
                RetroGameGeometry geometry = ((RetroSystemAvInfo*)data)->Geometry;
                s_geometries.Add($"system {geometry.BaseWidth}x{geometry.BaseHeight} of {geometry.MaxWidth}x{geometry.MaxHeight}");
                return 1;
            case RetroDeviceApi.EnvironmentGetVariable when s_resolution != 0
                && Marshal.PtrToStringUTF8((nint)((RetroVariable*)data)->Key) == "vitasharp_internal_resolution":
                ((RetroVariable*)data)->Value = (byte*)s_resolution;
                return 1;
            case RetroDeviceApi.EnvironmentGetVariableUpdate:
                *(byte*)data = s_optionsChanged ? (byte)1 : (byte)0;
                s_optionsChanged = false;
                return 1;
            default:
                return null;
        }
    }

    private static void Choose(string resolution)
    {
        s_resolution = Marshal.StringToCoTaskMemUTF8(resolution); // a few bytes of a test: the core may keep it
        s_optionsChanged = true;
    }

    private static RetroGameGeometry Geometry()
    {
        RetroSystemAvInfo info;
        ((delegate* unmanaged[Cdecl]<RetroSystemAvInfo*, void>)Function("retro_get_system_av_info"))(&info);
        return info.Geometry;
    }

    private string GxmEboot() => Path.Combine(SyntheticTitle.InstallGxm(Path.Combine(_root, "VitaSharp", "fs")), "eboot.bin");

    private void LoadGxm(string? resolution, out IDisposable driver)
    {
        _noVulkan.Dispose();
        driver = SoftwareVulkan.Use();
        if (resolution != null)
        {
            Choose(resolution);
            s_optionsChanged = false;
        }

        string eboot = GxmEboot();
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
    }

    /// <summary>Runs frames until the GXM title's picture arrives in this internal resolution.</summary>
    private static void RunUntilSize(uint factor)
    {
        var hang = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            RunUntil(SyntheticTitle.Idle, SyntheticTitle.Pressed);
            Assert.True(hang.Elapsed < TimeSpan.FromMinutes(3), $"last picture: {s_picture}\n{string.Join('\n', s_log)}");
        }
        while ((s_picture.Width, s_picture.Height) != (SyntheticTitle.Width * factor, SyntheticTitle.Height * factor));
    }

    /// <summary>A display nothing new comes to.</summary>
    private sealed class StillDisplay : IGpuBackend
    {
        public void Execute(GpuCommand command)
        {
        }

        public void Dispose()
        {
        }
    }
}
