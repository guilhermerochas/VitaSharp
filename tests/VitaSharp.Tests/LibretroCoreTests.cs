using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using VitaSharp.Core;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Io;
using VitaSharp.Core.Media;
using VitaSharp.Core.Package;
using VitaSharp.Core.RetroArch;
using VitaSharp.Core.Storage;
using VitaSharp.Core.Util;
using VitaSharp.HostDevices;
using VitaSharp.Libretro;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The libretro core driven as a frontend drives it: the exported functions are called through their C function
/// pointers, with the callbacks of a fake frontend. No frontend, firmware or game is needed.
/// </summary>
[Collection("guest")]
public sealed unsafe partial class LibretroCoreTests : IDisposable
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
    private static nint s_libretroPath;
    private static bool s_takesPixelFormat;
    private static int s_pixelFormat;
    private static uint s_heldButton;
    private static (uint Mode, float Rate)? s_throttle;
    private static int s_takenAtOnce;
    private static readonly List<uint> s_sound = [];
    private static (uint Width, uint Height, nuint Pitch, uint FirstPixel, uint LastPixel) s_picture;
    // the player's core options (RETRO_ENVIRONMENT_GET_VARIABLE): none, the frontend answers as before (unsupported)
    private static readonly Dictionary<string, nint> s_variables = [];
    private static bool s_variablesChanged;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-libretro-" + Guid.NewGuid().ToString("N"));
    private readonly nint _systemDirectory;
    private readonly Func<Action<string>, ITouchpadSource?> _startTouchpad = CoreTouchpad.StartSource;
    // no Vulkan driver is found while it lives: these tests never use the GPU of the computer
    private readonly IDisposable _noVulkan = SoftwareVulkan.Without();

    public LibretroCoreTests(GuestMemoryFixture fixture)
    {
        // the title's segment is fixed at the start of user memory: blocks other tests of the shared memory left there
        SyntheticTitle.FreeLeftoverBlocks(fixture.Memory, SyntheticTitle.GxmMemorySize);

        Directory.CreateDirectory(_root);
        _systemDirectory = Marshal.StringToCoTaskMemUTF8(_root);
        s_systemDirectory = _systemDirectory;
        CoreTouchpad.StartSource = static _ => null; // the computer's controllers are not for tests
        s_libretroPath = 0;
        s_takesPixelFormat = true;
        s_pixelFormat = -1;
        s_heldButton = uint.MaxValue;
        s_picture = default;
        s_throttle = null;
        s_takenAtOnce = int.MaxValue;
        s_sound.Clear();
        s_calls.Clear();
        s_log.Clear();
        s_messages.Clear();
        s_takesExtendedMessages = true;
        ForgetVideo();
        // the order of the API: the environment first, the other callbacks, then retro_init
        ((delegate* unmanaged[Cdecl]<nint, void>)Function("retro_set_environment"))((nint)(delegate* unmanaged[Cdecl]<uint, void*, byte>)&Environment);
        ((delegate* unmanaged[Cdecl]<nint, void>)Function("retro_set_video_refresh"))((nint)(delegate* unmanaged[Cdecl]<void*, uint, uint, nuint, void>)&VideoRefresh);
        ((delegate* unmanaged[Cdecl]<nint, void>)Function("retro_set_audio_sample_batch"))((nint)(delegate* unmanaged[Cdecl]<short*, nuint, nuint>)&AudioSampleBatch);
        ((delegate* unmanaged[Cdecl]<nint, void>)Function("retro_set_input_poll"))((nint)(delegate* unmanaged[Cdecl]<void>)&InputPoll);
        ((delegate* unmanaged[Cdecl]<nint, void>)Function("retro_set_input_state"))((nint)(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short>)&InputState);
    }

    public void Dispose()
    {
        Call("retro_deinit");
        ((delegate* unmanaged[Cdecl]<nint, void>)Function("retro_set_environment"))(0);
        CoreTouchpad.StartSource = _startTouchpad;
        _noVulkan.Dispose();
        Marshal.FreeCoTaskMem(_systemDirectory);
        TempFolder.DeleteQuietly(_root);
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
        Assert.Equal("vpk|zip|pkg|vci|psv|bin|self", Marshal.PtrToStringUTF8((nint)info.ValidExtensions));
        Assert.Equal(1, info.NeedFullPath);

        RetroSystemAvInfo avInfo;
        ((delegate* unmanaged[Cdecl]<RetroSystemAvInfo*, void>)Function("retro_get_system_av_info"))(&avInfo);
        Assert.Equal((960u, 544u), (avInfo.Geometry.BaseWidth, avInfo.Geometry.BaseHeight));
        Assert.Equal((960u, 544u), (avInfo.Geometry.MaxWidth, avInfo.Geometry.MaxHeight));
        Assert.Equal(59.94, avInfo.Timing.FramesPerSecond, 3);
        Assert.Equal(48000, avInfo.Timing.SampleRate);
    }

    /// <summary>retro_init itself gives the core's library to the FFmpeg loader: without it a core with FFmpeg inside takes the
    /// folder's, or none. Here the core is in no native library, so what was there before is gone.</summary>
    [Fact]
    public void StartingTheCoreLooksForFFmpegInsideIt()
    {
        Func<string, nint>? before = FFmpegLoader.Inside;
        Func<string, nint> another = static _ => 0;
        FFmpegLoader.Inside = another;
        try
        {
            Call("retro_init");
            Assert.NotSame(another, FFmpegLoader.Inside);
        }
        finally
        {
            FFmpegLoader.Inside = before;
        }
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
        Assert.False(LoadGame(""));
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
        Assert.False(LoadGame(""));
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
            Assert.Equal(["poll", "state", "sound", "video"], s_calls.Distinct());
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

    /// <summary>Every call of retro_run is one vblank of guest time, whatever time the host lived between two of them: the
    /// frontend's menu pauses the game.</summary>
    [Fact]
    public void EveryFrameIsOneVblankOfTheGuestsTime()
    {
        string eboot = InstallTitle();
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        long loaded = VBlank.Count;
        try
        {
            for (int frame = 1; frame <= 20; frame++)
            {
                Call("retro_run");
                Assert.Equal(loaded + frame, VBlank.WaitFor(loaded + frame));
                long stopped = GuestClock.Ticks;

                // the host lives an hour without a call
                long hour = (frame + 1L) * 3600 * Stopwatch.Frequency;
                GuestClock.HostTimestampForTest = () => Stopwatch.GetTimestamp() + hour;
                Assert.Equal(stopped, GuestClock.Ticks);
                Assert.Equal(stopped, GuestClock.WaitTicks);
                Assert.Equal(loaded + frame, VBlank.Count);
            }

            Assert.Equal(20, s_calls.Count(call => call == "video"));
        }
        finally
        {
            Call("retro_unload_game");
            GuestClock.Freeze();
            GuestClock.HostTimestampForTest = null;
            GuestClock.Thaw();
        }
    }

    /// <summary>A frontend that stays away has the guest's threads stopped; its next call goes on.</summary>
    [Fact]
    public void AFrontendThatStopsCallingPausesTheThreads()
    {
        string eboot = InstallTitle();
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        RunUntil(SyntheticTitle.Idle);
        Assert.True(SpinWait.SpinUntil(() => EmulationPause.IsPaused, TimeSpan.FromMinutes(3)));
        s_heldButton = 0;
        RunUntil(SyntheticTitle.Pressed);

        Assert.True(SpinWait.SpinUntil(() => EmulationPause.IsPaused, TimeSpan.FromMinutes(3)));
        Call("retro_unload_game");
        Assert.False(EmulationPause.IsPaused);
        Assert.Equal(1, GuestClock.Speed);
    }

    /// <summary>The game's speed is the one the frontend asks for; the rest of it (the display's rate, its calls) does not
    /// change how much guest time a frame is.</summary>
    [Theory]
    [InlineData(null, 0f, 1)]
    [InlineData(0u, 59.94f, 1)]   // RETRO_THROTTLE_NONE
    [InlineData(1u, 0f, 1)]       // FRAME_STEPPING
    [InlineData(2u, 0f, 4)]       // FAST_FORWARD without a limit
    [InlineData(2u, 179.82f, 3)]  // three times
    [InlineData(3u, 29.97f, 0.5)] // SLOW_MOTION
    [InlineData(6u, 0f, 1)]       // UNBLOCKED
    public void TheGamesSpeedIsTheFrontends(uint? mode, float rate, double speed)
    {
        string eboot = InstallTitle();
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        long loaded = VBlank.Count;
        s_throttle = mode is { } asked ? (asked, rate) : null;
        for (int frame = 0; frame < 5; frame++)
        {
            Call("retro_run");
            Assert.Equal(speed, GuestClock.Speed / 1.01, 3);
        }

        Assert.Equal(loaded + 5, VBlank.WaitFor(loaded + 5));
    }

    /// <summary>Each frame has the samples its guest time lasts at the declared rate, also when nothing plays.</summary>
    [Fact]
    public void EveryFrameHasItsSamplesAtTheDeclaredRate()
    {
        RetroSystemAvInfo avInfo;
        ((delegate* unmanaged[Cdecl]<RetroSystemAvInfo*, void>)Function("retro_get_system_av_info"))(&avInfo);
        double perFrame = avInfo.Timing.SampleRate / avInfo.Timing.FramesPerSecond;

        string eboot = InstallTitle();
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        for (int frame = 1; frame <= 30; frame++)
        {
            int before = s_sound.Count;
            Call("retro_run");
            Assert.InRange(s_sound.Count - before, Math.Floor(perFrame), Math.Ceiling(perFrame));
            Assert.InRange(s_sound.Count, frame * perFrame - 1, frame * perFrame + 1);
        }

        Assert.All(s_sound, sample => Assert.Equal(0u, sample));
    }

    /// <summary>What the game plays reaches the frontend whole: every sample once, in its order, also when the frontend
    /// takes a frame's sound in parts. (A host that runs the guest late puts silence between two grains, as a console
    /// port without a grain does; it never loses or repeats one.)</summary>
    [Theory]
    [InlineData(256u, int.MaxValue)]
    [InlineData(1024u, 300)]
    [InlineData(4096u, int.MaxValue)]
    public void TheGamesSoundArrivesWhole(uint grain, int takenAtOnce)
    {
        string eboot = Path.Combine(SyntheticTitle.InstallSound(Path.Combine(_root, "VitaSharp", "fs"), grain: grain), "eboot.bin");
        s_takenAtOnce = takenAtOnce;
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        uint expected = SyntheticTitle.FirstSample;
        int played = 0;
        var hang = Stopwatch.StartNew();
        while (played < 3 * 4096 + 48000 / 4)
        {
            Assert.True(hang.Elapsed < TimeSpan.FromMinutes(3), $"{played} samples\n{string.Join('\n', s_log)}");
            s_sound.Clear();
            Call("retro_run");
            foreach (uint sample in s_sound)
            {
                if (sample != 0)
                {
                    Assert.Equal(expected, sample);
                    expected++;
                    played++;
                }
            }
        }
    }

    /// <summary>A port of another rate is heard at the declared one.</summary>
    [Fact]
    public void APortOfAnotherRateIsConverted()
    {
        var output = new SoundOutput();
        long start = GuestClock.Ticks;
        output.StartAt(start);
        using IAudioStream stream = output.OpenStream(24000, 1, 240);
        stream.Submit(Enumerable.Repeat((short)1000, 240).ToArray());
        uint[] heard = MemoryMarshal.Cast<short, uint>(output.TakeUntil(start + 10 * Stopwatch.Frequency)).ToArray();
        Assert.All(heard.Where(sample => sample != 0), sample => Assert.Equal(0x03E8_03E8u, sample));
        Assert.InRange(heard.Count(sample => sample != 0), 478, 480);
    }

    /// <summary>Ports that play together are added, within a sample's range, each with its volume.</summary>
    [Fact]
    public void PortsAreMixed()
    {
        var output = new SoundOutput();
        GuestClock.Freeze();
        try
        {
            output.StartAt(GuestClock.Ticks);
            using IAudioStream first = output.OpenStream(48000, 2, 4), second = output.OpenStream(48000, 2, 4);
            second.Volume = 0.5f;
            first.Submit([100, -100, 30000, -30000, 5, 6, 7, 8]);
            second.Submit([40, 40, 30000, -30000, 0, 0, 0, 0]);
            short[] heard = output.TakeUntil(GuestClock.Ticks + Stopwatch.Frequency).ToArray();
            int at = Array.FindIndex(heard, sample => sample != 0);
            Assert.Equal([120, -80, short.MaxValue, short.MinValue, 5, 6, 7, 8], heard.AsSpan(at, 8).ToArray());
            Assert.DoesNotContain(heard.AsSpan(at + 8).ToArray(), sample => sample != 0);
        }
        finally
        {
            GuestClock.Thaw();
        }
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
        RunAGxmProgramWithoutVulkan();
    }

    /// <summary>A test of another class takes the software Vulkan driver meanwhile (the driver is chosen for the whole
    /// process): it waits until this one gives "no Vulkan" back, so the game still finds no Vulkan.</summary>
    [SoftwareVulkanFact]
    public void WithoutVulkanAProgramThatDrawsWithGxmRunsWithoutAPictureWhileAnotherTestTakesTheSoftwareDriver()
    {
        using var taken = new ManualResetEventSlim();
        using var giveBack = new ManualResetEventSlim();
        var other = new Thread(() =>
        {
            using IDisposable driver = SoftwareVulkan.Use();
            taken.Set();
            giveBack.Wait();
        })
        { IsBackground = true, Name = "another test" };
        other.Start();
        // the other test either has the driver now or waits for it: no time decides which
        while (!taken.IsSet && SoftwareVulkan.ChoiceWaiters == 0)
        {
            Thread.Yield();
        }

        try
        {
            RunAGxmProgramWithoutVulkan();
        }
        finally
        {
            _noVulkan.Dispose();
            taken.Wait();
            giveBack.Set();
            other.Join();
        }
    }

    private void RunAGxmProgramWithoutVulkan()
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

    /// <summary>SQLite's native library is found next to the core, which is not where the frontend's program is. (The copy
    /// has another name: .NET's own search has no way to find it. It stays loaded, so it is not in the test's own folder,
    /// which is deleted.)</summary>
    [Fact]
    public void SqliteIsFoundNextToTheCore()
    {
        const string Name = "sqlite_next_to_the_core";
        string prefix = OperatingSystem.IsWindows() ? "" : "lib";
        string extension = OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() ? ".dylib" : ".so";
        string system = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string rid = $"{system}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
        string bundled = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", $"{prefix}e_sqlite3{extension}");
        string coreFolder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "next-to-the-core")).FullName;
        string copy = Path.Combine(coreFolder, prefix + Name + extension);
        if (!File.Exists(copy))
        {
            File.Copy(bundled, copy);
        }

        s_libretroPath = Marshal.StringToCoTaskMemUTF8(Path.Combine(coreFolder, "vitasharp_libretro" + extension));
        Call("retro_init");
        Assert.Equal(Path.GetDirectoryName(Marshal.PtrToStringUTF8(s_libretroPath)), FFmpegLoader.LibraryFolder); // the movies
        FFmpegLoader.LibraryFolder = null; // the tests' own copy
        Marshal.FreeCoTaskMem(s_libretroPath);
        s_libretroPath = 0;

        nint library = CoreLibraries.Load(Name);
        Assert.True(NativeLibrary.TryGetExport(library, "sqlite3_open_v2", out _));
        Assert.Equal(0, CoreLibraries.Load("not_there"));
        // SQLite's provider asks the core: an assembly takes one resolver, and it has it
        Assert.Throws<InvalidOperationException>(() => NativeLibrary.SetDllImportResolver(
            typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly, (_, _, _) => 0));
    }

    /// <summary>A game in RetroArch's playlist opens in the core from its path there.</summary>
    [Fact]
    public void AGameOpensFromRetroArchsPlaylist()
    {
        string archive = Path.Combine(_root, "game.vpk");
        SyntheticTitle.WriteVpk(archive);
        File.WriteAllText(Path.Combine(_root, "retroarch.cfg"), $"system_directory = \"{_root}\"");
        string fsRoot = Path.Combine(_root, "VitaSharp", "fs");
        string game = VpkInstaller.Install(archive, Path.Combine(fsRoot, "ux0"), new VpkInstallOptions())[0].InstallPath;
        new RetroArchGames(RetroArchFolders.Read(_root), fsRoot).Add(InstalledContent.Read(fsRoot, FirmwareLayout.Applications, game)!);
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
        Assert.Contains("savestate = \"true\"", info);
        Assert.Contains("savestate_features = \"basic\"", info); // no rewind, runahead or netplay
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
            case RetroApi.EnvironmentGetLibretroPath:
                *(nint*)data = s_libretroPath;
                return 1;
            case RetroApi.EnvironmentSetPixelFormat:
                s_pixelFormat = *(int*)data;
                return s_takesPixelFormat ? (byte)1 : (byte)0;
            case RetroApi.EnvironmentGetThrottleState:
                if (s_throttle is not { } throttle)
                {
                    return 0;
                }

                *(RetroThrottleState*)data = new RetroThrottleState { Mode = throttle.Mode, Rate = throttle.Rate };
                return 1;
            case RetroApi.EnvironmentGetLogInterface:
                *(nint*)data = (nint)(delegate* unmanaged[Cdecl]<int, byte*, void>)&Print;
                return 1;
            case GameList.EnvironmentGetPlaylistDirectory:
                *(nint*)data = s_playlistDirectory;
                return s_playlistDirectory == 0 ? (byte)0 : (byte)1;
            case GameSearch.EnvironmentSetSupportNoGame:
                s_supportsNoGame = *(byte*)data == 1;
                return 1;
            case GameSearch.EnvironmentGetFileBrowserStartDirectory:
                *(nint*)data = s_contentDirectory;
                return 1;
            case RetroDeviceApi.EnvironmentGetVariable when s_variables.Count > 0:
                var asked = (RetroVariable*)data;
                asked->Value = (byte*)s_variables.GetValueOrDefault(Marshal.PtrToStringUTF8((nint)asked->Key)!);
                return asked->Value != null ? (byte)1 : (byte)0;
            case RetroDeviceApi.EnvironmentGetVariableUpdate when s_variables.Count > 0:
                *(byte*)data = s_variablesChanged ? (byte)1 : (byte)0;
                s_variablesChanged = false;
                return 1;
            default:
                return AnswerVideo(command, data) ?? AddMessage(command, data);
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
        s_lastPixels = (nint)data;
        if (data == null)
        {
            s_repeats++;
            return;
        }

        uint* pixels = (uint*)data;
        s_screen = s_keepsScreen ? new ReadOnlySpan<uint>(data, (int)(width * height)).ToArray() : [];
        s_picture = (width, height, pitch, pixels[0] & 0xFFFFFF, pixels[width * height - 1] & 0xFFFFFF); // the X byte has no meaning
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint AudioSampleBatch(short* samples, nuint count)
    {
        s_calls.Add("sound");
        int taken = (int)Math.Min(count, (nuint)s_takenAtOnce);
        s_sound.AddRange(new ReadOnlySpan<uint>(samples, taken));
        return (nuint)taken;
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
        if (device == RetroDeviceApi.DevicePointer && s_pointer is { } pointer)
        {
            return id switch
            {
                RetroDeviceApi.PointerX => pointer.X,
                RetroDeviceApi.PointerY => pointer.Y,
                RetroDeviceApi.PointerPressed or RetroDeviceApi.PointerCount => index == 0 ? (short)1 : (short)0,
                _ => 0,
            };
        }

        return device == RetroApi.DeviceJoypad && id == s_heldButton ? (short)1 : (short)0;
    }
}
