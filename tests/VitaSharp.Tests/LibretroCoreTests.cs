using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.RetroArch;
using VitaSharp.Core.Storage;
using VitaSharp.Core.Util;
using VitaSharp.Libretro;
using VitaSharp.RetroArch;

namespace VitaSharp.Tests;

/// <summary>
/// The libretro core driven as a frontend drives it: the exported functions are called through their C function
/// pointers, with the callbacks of a fake frontend. No frontend, firmware or game is needed.
/// </summary>
[Collection("guest")]
public sealed unsafe class LibretroCoreTests : IDisposable
{
    /// <summary>Every RETRO_API function of libretro.h: a frontend refuses a core that misses one.</summary>
    private static readonly string[] s_functions =
    [
        "retro_api_version", "retro_cheat_reset", "retro_cheat_set", "retro_deinit", "retro_get_memory_data",
        "retro_get_memory_size", "retro_get_region", "retro_get_system_av_info", "retro_get_system_info", "retro_init",
        "retro_load_game", "retro_load_game_special", "retro_reset", "retro_run", "retro_serialize",
        "retro_serialize_size", "retro_set_audio_sample", "retro_set_audio_sample_batch",
        "retro_set_controller_port_device", "retro_set_environment", "retro_set_input_poll", "retro_set_input_state",
        "retro_set_video_refresh", "retro_unload_game", "retro_unserialize",
    ];

    // what the fake frontend was told and what it answers (the callbacks are C functions: no instance)
    private static readonly List<string> s_calls = [];
    private static readonly ConcurrentQueue<string> s_log = new(); // the emulator's threads log too
    private static nint s_systemDirectory;
    private static bool s_takesPixelFormat;
    private static int s_pixelFormat;
    private static uint s_heldButton;
    private static (uint Width, uint Height, nuint Pitch, uint FirstPixel, uint LastPixel) s_picture;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-libretro-" + Guid.NewGuid().ToString("N"));
    private readonly nint _systemDirectory;
    private readonly IDisposable _noVulkan = new NoVulkan();

    public LibretroCoreTests(GuestMemoryFixture fixture)
    {
        // the title's segment is fixed at the start of user memory: blocks other tests of the shared memory left there
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + SyntheticTitle.GxmMemorySize; address += 0x1000)
        {
            if (fixture.Memory.FindBlock(address) is { } leftover)
            {
                fixture.Memory.Free(leftover.Address);
            }
        }

        Directory.CreateDirectory(_root);
        _systemDirectory = Marshal.StringToCoTaskMemUTF8(_root);
        s_systemDirectory = _systemDirectory;
        s_takesPixelFormat = true;
        s_pixelFormat = -1;
        s_heldButton = uint.MaxValue;
        s_picture = default;
        s_calls.Clear();
        s_log.Clear();
        // the order of the API: the environment first, the other callbacks, then retro_init
        ((delegate* unmanaged[Cdecl]<nint, void>)Function("retro_set_environment"))((nint)(delegate* unmanaged[Cdecl]<uint, void*, byte>)&Environment);
        ((delegate* unmanaged[Cdecl]<nint, void>)Function("retro_set_video_refresh"))((nint)(delegate* unmanaged[Cdecl]<void*, uint, uint, nuint, void>)&VideoRefresh);
        ((delegate* unmanaged[Cdecl]<nint, void>)Function("retro_set_input_poll"))((nint)(delegate* unmanaged[Cdecl]<void>)&InputPoll);
        ((delegate* unmanaged[Cdecl]<nint, void>)Function("retro_set_input_state"))((nint)(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short>)&InputState);
    }

    public void Dispose()
    {
        Call("retro_deinit");
        ((delegate* unmanaged[Cdecl]<nint, void>)Function("retro_set_environment"))(0);
        _noVulkan.Dispose();
        Marshal.FreeCoTaskMem(_systemDirectory);
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void EveryFunctionOfTheApiIsExported()
    {
        Assert.Equal(s_functions, Exports().Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DescribesItself()
    {
        Assert.Equal(1u, ((delegate* unmanaged[Cdecl]<uint>)Function("retro_api_version"))());

        // a frontend asks this before retro_init
        RetroSystemInfo info;
        ((delegate* unmanaged[Cdecl]<RetroSystemInfo*, void>)Function("retro_get_system_info"))(&info);
        Assert.Equal("VitaSharp", Marshal.PtrToStringUTF8((nint)info.LibraryName));
        Assert.False(string.IsNullOrEmpty(Marshal.PtrToStringUTF8((nint)info.LibraryVersion)));
        Assert.Equal("bin|self", Marshal.PtrToStringUTF8((nint)info.ValidExtensions));
        Assert.Equal(1, info.NeedFullPath);

        RetroSystemAvInfo avInfo;
        ((delegate* unmanaged[Cdecl]<RetroSystemAvInfo*, void>)Function("retro_get_system_av_info"))(&avInfo);
        Assert.Equal((960u, 544u), (avInfo.Geometry.BaseWidth, avInfo.Geometry.BaseHeight));
        Assert.Equal((960u, 544u), (avInfo.Geometry.MaxWidth, avInfo.Geometry.MaxHeight));
        Assert.Equal(59.94, avInfo.Timing.FramesPerSecond, 3);
        Assert.Equal(48000, avInfo.Timing.SampleRate);
    }

    /// <summary>The sizes the C compiler gives the structures on a 64-bit host.</summary>
    [Fact]
    public void StructuresHaveTheLayoutOfTheHeader()
    {
        Assert.Equal(32, sizeof(RetroSystemInfo));
        Assert.Equal(40, sizeof(RetroSystemAvInfo));
        Assert.Equal(24, (int)Marshal.OffsetOf<RetroSystemAvInfo>(nameof(RetroSystemAvInfo.Timing)));
        Assert.Equal(32, sizeof(RetroGameInfo));
    }

    [Fact]
    public void WhatIsNotSupportedSaysSo()
    {
        Call("retro_init");
        byte data = 0;
        Assert.Equal((nuint)0, ((delegate* unmanaged[Cdecl]<nuint>)Function("retro_serialize_size"))());
        Assert.Equal(0, ((delegate* unmanaged[Cdecl]<void*, nuint, byte>)Function("retro_serialize"))(&data, 1));
        Assert.Equal(0, ((delegate* unmanaged[Cdecl]<void*, nuint, byte>)Function("retro_unserialize"))(&data, 1));
        Assert.Equal(0, ((delegate* unmanaged[Cdecl]<uint, void*, nuint, byte>)Function("retro_load_game_special"))(0, null, 0));
        Assert.True(((delegate* unmanaged[Cdecl]<uint, void*>)Function("retro_get_memory_data"))(0) == null);
        Assert.Equal((nuint)0, ((delegate* unmanaged[Cdecl]<uint, nuint>)Function("retro_get_memory_size"))(0));
        Assert.Equal(0u, ((delegate* unmanaged[Cdecl]<uint>)Function("retro_get_region"))());
        Call("retro_cheat_reset");
    }

    [Fact]
    public void AGameThatCannotLoadIsRefusedAndTheProcessGoesOn()
    {
        Call("retro_init");
        Assert.False(LoadGame(null));
        Assert.False(LoadGame(Path.Combine(_root, "missing 100% sure.bin")));
        string notAnExecutable = Path.Combine(_root, "other.bin");
        File.WriteAllText(notAnExecutable, "not an executable of the console");
        Assert.False(LoadGame(notAnExecutable));
        Assert.Contains(s_log, line => line.Contains("the game did not start", StringComparison.Ordinal));

        // the frontend may still call these
        Call("retro_run");
        Call("retro_reset");
        Call("retro_unload_game");
        Assert.DoesNotContain("shutdown", s_calls);
    }

    [Fact]
    public void WithoutASystemDirectoryOrThePixelFormatNoGameLoads()
    {
        string eboot = InstallTitle();
        Call("retro_init");
        s_systemDirectory = 0;
        Assert.False(LoadGame(eboot));
        s_systemDirectory = _systemDirectory;
        s_takesPixelFormat = false;
        Assert.False(LoadGame(eboot));
    }

    [Fact]
    public void InitAndDeinitMayRepeat()
    {
        Call("retro_deinit");
        Call("retro_init");
        Call("retro_init");
        Call("retro_deinit");
        Call("retro_deinit");
        Call("retro_init");
        Assert.False(LoadGame(null));
    }

    /// <summary>A program's frames reach the frontend, its pad reaches the program, and a second game runs after the
    /// first in the same process, as when the frontend closes one and opens another.</summary>
    [Fact]
    public void AProgramRunsFrameByFrameWithTheFrontendsPad()
    {
        string eboot = InstallTitle();
        for (int game = 0; game < 2; game++)
        {
            Call("retro_init");
            Assert.True(LoadGame(eboot), string.Join('\n', s_log));
            Assert.Equal(1, s_pixelFormat); // XRGB8888

            s_calls.Clear();
            Call("retro_run");
            Assert.Equal(["poll", "state", "video"], s_calls.Distinct());
            Assert.Single(s_calls, "video");

            RunUntil(SyntheticTitle.Idle);
            Assert.Equal(((uint)SyntheticTitle.Width, (uint)SyntheticTitle.Height), (s_picture.Width, s_picture.Height));
            Assert.Equal((nuint)SyntheticTitle.Width * 4, s_picture.Pitch);

            s_heldButton = 0; // RetroPad B: Cross
            RunUntil(SyntheticTitle.Pressed);
            s_heldButton = uint.MaxValue;
            RunUntil(SyntheticTitle.Idle);

            Call("retro_reset");
            RunUntil(SyntheticTitle.Idle);
            Call("retro_unload_game");
            Call("retro_deinit");
            s_picture = default;
        }

        Assert.DoesNotContain("shutdown", s_calls);
    }

    /// <summary>A program that draws with GXM has its picture in the frontend, also after retro_reset and as the second
    /// game of the process.</summary>
    [SoftwareVulkanFact]
    public void AProgramThatDrawsWithGxmHasItsPicture()
    {
        _noVulkan.Dispose();
        using IDisposable driver = SoftwareVulkan.Use();
        string eboot = Path.Combine(SyntheticTitle.InstallGxm(Path.Combine(_root, "VitaSharp", "fs")), "eboot.bin");
        for (int game = 0; game < 2; game++)
        {
            Call("retro_init");
            Assert.True(LoadGame(eboot), string.Join('\n', s_log));
            RunUntil(SyntheticTitle.Idle, SyntheticTitle.Pressed); // the upper half, the lower half
            Assert.Equal(((uint)SyntheticTitle.Width, (uint)SyntheticTitle.Height), (s_picture.Width, s_picture.Height));
            Assert.Equal((nuint)SyntheticTitle.Width * 4, s_picture.Pitch);

            s_picture = default;
            Call("retro_reset");
            RunUntil(SyntheticTitle.Idle, SyntheticTitle.Pressed);
            Call("retro_unload_game");
            Call("retro_deinit");
            s_picture = default;
        }

        Assert.DoesNotContain("shutdown", s_calls);
        Assert.DoesNotContain(s_log, line => line.Contains("no Vulkan renderer", StringComparison.Ordinal));
    }

    /// <summary>The Vulkan renderer also shows what the CPU draws, with the same colours as without it.</summary>
    [SoftwareVulkanFact]
    public void AProgramThatDrawsWithTheCpuHasTheSamePictureWithVulkan()
    {
        _noVulkan.Dispose();
        using IDisposable driver = SoftwareVulkan.Use();
        string eboot = InstallTitle();
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        RunUntil(SyntheticTitle.Idle);
        Assert.Equal(((uint)SyntheticTitle.Width, (uint)SyntheticTitle.Height), (s_picture.Width, s_picture.Height));
        s_heldButton = 0;
        RunUntil(SyntheticTitle.Pressed);
        Assert.DoesNotContain(s_log, line => line.Contains("no Vulkan renderer", StringComparison.Ordinal));
    }

    /// <summary>Without a Vulkan driver a game that draws with GXM still loads, runs and ends: the frontend gets frames
    /// and the log says why they are black.</summary>
    [Fact]
    public void WithoutVulkanAProgramThatDrawsWithGxmRunsWithoutAPicture()
    {
        string eboot = Path.Combine(SyntheticTitle.InstallGxm(Path.Combine(_root, "VitaSharp", "fs")), "eboot.bin");
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        for (int frame = 0; frame < 10; frame++)
        {
            Call("retro_run");
        }

        Assert.Contains(s_log, line => line.Contains("no Vulkan renderer", StringComparison.Ordinal));
        Assert.Equal(10, s_calls.Count(call => call == "video"));
        Assert.DoesNotContain("shutdown", s_calls);
    }

    /// <summary>data-root.txt in the core's folder names the data folder to use (the one of an installed VitaSharp): the
    /// game's save data folder is there. Without it nothing outside the system directory is touched.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheDataFolderIsTheCoresOwnUnlessTheUserNamesAnother(bool named)
    {
        string own = Path.Combine(_root, "VitaSharp"), other = Path.Combine(_root, "installed");
        string eboot = Path.Combine(SyntheticTitle.Install(Path.Combine(other, "fs")), "eboot.bin");
        string[] before = Directory.GetFileSystemEntries(other, "*", SearchOption.AllDirectories);
        if (named)
        {
            Directory.CreateDirectory(own);
            File.WriteAllText(Path.Combine(own, DataFolder.PointerFileName), other);
        }

        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        RunUntil(SyntheticTitle.Idle);
        Call("retro_unload_game");

        Assert.Equal(!named, Directory.Exists(Path.Combine(own, "fs")));
        if (!named)
        {
            Assert.Equal(before.Order(), Directory.GetFileSystemEntries(other, "*", SearchOption.AllDirectories).Order());
        }
    }

    /// <summary>A game installed for RetroArch opens in the core from the path in RetroArch's playlist.</summary>
    [Fact]
    public void AGameInstalledForRetroArchOpensFromItsPlaylist()
    {
        string archive = Path.Combine(_root, "game.vpk");
        SyntheticTitle.WriteVpk(archive);
        File.WriteAllText(Path.Combine(_root, "retroarch.cfg"), $"system_directory = \"{_root}\"");
        new RetroArchSetup(RetroArchFolders.Read(_root)).InstallGame(archive);
        string playlist = File.ReadAllText(Path.Combine(_root, "playlists", "Sony - PlayStation Vita.lpl"));

        Call("retro_init");
        Assert.True(LoadGame((string?)JsonNode.Parse(playlist)!["items"]![0]!["path"]), string.Join('\n', s_log));
        RunUntil(SyntheticTitle.Idle);
    }

    /// <summary>The file RetroArch reads about the core says what the core itself says.</summary>
    [Fact]
    public void TheInfoFileMatchesTheCore()
    {
        string[] info = File.ReadAllLines(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Libretro", "vitasharp_libretro.info"));
        RetroSystemInfo core;
        ((delegate* unmanaged[Cdecl]<RetroSystemInfo*, void>)Function("retro_get_system_info"))(&core);
        Assert.Contains($"corename = \"{Marshal.PtrToStringUTF8((nint)core.LibraryName)}\"", info);
        Assert.Contains($"supported_extensions = \"{Marshal.PtrToStringUTF8((nint)core.ValidExtensions)}\"", info);
        Assert.Contains("needs_fullpath = \"true\"", info);
    }

    [Theory]
    [InlineData(DisplayPixelFormat.A8B8G8R8, 0xFF2040C0u, 0xC04020u)]
    [InlineData(DisplayPixelFormat.A2B10G10R10, 0xC0000000u | (0x20u << 22) | (0x40u << 12) | (0xC0u << 2), 0xC04020u)]
    [InlineData(DisplayPixelFormat.A1B5G5R5, 0x8000u | (0x01u << 10) | (0x10u << 5) | 0x1Fu, 0xFF8408u)]
    public void PixelsBecomeXrgb8888(DisplayPixelFormat format, uint guestPixel, uint expected)
    {
        // two rows of one pixel, a pitch of two: the second pixel of each row is not shown
        var frame = new DisplayFrame(0, 2, 1, 2, format);
        byte[] memory = new byte[DisplayScanout.Bytes(frame)];
        for (int row = 0; row < 2; row++)
        {
            BitConverter.GetBytes(guestPixel).AsSpan(0, frame.BytesPerPixel).CopyTo(memory.AsSpan(row * 2 * frame.BytesPerPixel));
        }

        uint[] pixels = new uint[2];
        SoftwareDisplay.Convert(frame, memory, pixels, 1);
        Assert.Equal([expected, expected], pixels);
    }

    private string InstallTitle()
    {
        return Path.Combine(SyntheticTitle.Install(Path.Combine(_root, "VitaSharp", "fs")), "eboot.bin");
    }

    /// <summary>Runs frames until the picture has <paramref name="colour"/> in its first and last pixel. How many frames
    /// that takes depends on the host, and is not checked; the time limit only ends a run that will never get there.</summary>
    private static void RunUntil((byte R, byte G, byte B) colour)
    {
        RunUntil(colour, colour);
    }

    /// <inheritdoc cref="RunUntil(ValueTuple{byte, byte, byte})"/>
    private static void RunUntil((byte R, byte G, byte B) first, (byte R, byte G, byte B) last)
    {
        var hang = Stopwatch.StartNew();
        do
        {
            Call("retro_run");
            Assert.True(hang.Elapsed < TimeSpan.FromMinutes(3), $"last picture: {s_picture}\n{string.Join('\n', s_log)}");
        }
        while (s_picture.FirstPixel != Xrgb(first) || s_picture.LastPixel != Xrgb(last));
    }

    private static uint Xrgb((byte R, byte G, byte B) colour) => ((uint)colour.R << 16) | ((uint)colour.G << 8) | colour.B;

    private static bool LoadGame(string? path)
    {
        var loadGame = (delegate* unmanaged[Cdecl]<RetroGameInfo*, byte>)Function("retro_load_game");
        if (path == null)
        {
            return loadGame(null) != 0;
        }

        nint text = Marshal.StringToCoTaskMemUTF8(path);
        var info = new RetroGameInfo { Path = (byte*)text };
        bool loaded = loadGame(&info) != 0;
        Marshal.FreeCoTaskMem(text);
        return loaded;
    }

    private static void Call(string name)
    {
        ((delegate* unmanaged[Cdecl]<void>)Function(name))();
    }

    private static nint Function(string name) => Exports()[name].MethodHandle.GetFunctionPointer();

    private static Dictionary<string, MethodInfo> Exports()
    {
        var exports = new Dictionary<string, MethodInfo>();
        foreach (MethodInfo method in typeof(RetroExports).GetMethods(BindingFlags.Static | BindingFlags.Public))
        {
            if (method.GetCustomAttribute<UnmanagedCallersOnlyAttribute>() is { EntryPoint: { } name })
            {
                exports.Add(name, method);
            }
        }

        return exports;
    }

    /// <summary>No Vulkan driver is found while it lives: these tests never use the GPU of the computer.</summary>
    private sealed class NoVulkan : IDisposable
    {
        private readonly string? _library = System.Environment.GetEnvironmentVariable(EnvVars.VulkanLib);
        private bool _ended;

        public NoVulkan()
        {
            System.Environment.SetEnvironmentVariable(EnvVars.VulkanLib, "no-vulkan-in-this-test");
        }

        public void Dispose()
        {
            if (!_ended)
            {
                _ended = true;
                System.Environment.SetEnvironmentVariable(EnvVars.VulkanLib, _library);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Environment(uint command, void* data)
    {
        switch (command)
        {
            case RetroApi.EnvironmentShutdown:
                s_calls.Add("shutdown");
                return 1;
            case RetroApi.EnvironmentGetSystemDirectory:
                *(nint*)data = s_systemDirectory;
                return 1;
            case RetroApi.EnvironmentSetPixelFormat:
                s_pixelFormat = *(int*)data;
                return s_takesPixelFormat ? (byte)1 : (byte)0;
            case RetroApi.EnvironmentGetLogInterface:
                *(nint*)data = (nint)(delegate* unmanaged[Cdecl]<int, byte*, void>)&Print;
                return 1;
            default:
                return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Print(int level, byte* format)
    {
        s_log.Enqueue(Marshal.PtrToStringUTF8((nint)format) ?? "");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void VideoRefresh(void* data, uint width, uint height, nuint pitch)
    {
        s_calls.Add("video");
        uint* pixels = (uint*)data;
        s_picture = (width, height, pitch, pixels[0] & 0xFFFFFF, pixels[width * height - 1] & 0xFFFFFF); // the X byte has no meaning
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void InputPoll()
    {
        s_calls.Add("poll");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static short InputState(uint port, uint device, uint index, uint id)
    {
        s_calls.Add("state");
        return device == RetroApi.DeviceJoypad && id == s_heldButton ? (short)1 : (short)0;
    }
}
