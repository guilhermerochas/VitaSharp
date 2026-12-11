using VitaSharp.Core;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Libretro;

/// <summary>One game of the frontend: the emulated system, from retro_load_game to retro_unload_game.</summary>
internal sealed partial class GameSession : IDisposable
{
    private readonly Emulator _emulator;
    private readonly VulkanRendererOptions _rendererOptions;
    private readonly SoundOutput _sound = new();
    private readonly FramePace _pace = new();
    private readonly CoreDevices _devices;
    private readonly SystemDialogs _dialogs;
    private readonly PictureWait _pictureWait = new();
    private readonly CoreCapture? _capture;
    private volatile bool _ended;

    /// <summary>The internal resolution the renderer was made for.</summary>
    private volatile int _resolution;

    /// <summary>The change of the renderer for another internal resolution.</summary>
    private Task _rendererChange = Task.CompletedTask;

    /// <summary>Asks the host for the 1 ms timer, and gives it back: a wait of 1 ms would take up to 15.6 ms on Windows
    /// (tests count the calls).</summary>
    internal static (Action Begin, Action End) HostTimer { get; set; } = (HostTimerResolution.Begin, HostTimerResolution.End);

    /// <summary>Boots the executable <paramref name="path"/>; throws when it does not load.</summary>
    /// <param name="fsRoot">The folder with the Vita's partitions (the installed firmware, ux0, ...).</param>
    /// <param name="shaderCache">The folder of the shader cache.</param>
    /// <param name="path">The executable, inside its application's folder.</param>
    public GameSession(string fsRoot, string shaderCache, string path)
    {
        Directory.CreateDirectory(fsRoot);
        // the guest memory is one per host process and stays after a game: the next one runs in it
        _emulator = new Emulator(new EmulatorOptions
        {
            FsRoot = fsRoot,
            SaveData = SaveFolder.Open(fsRoot, Path.GetDirectoryName(shaderCache)!),
            Memory = GuestMemory.Instance,
            Model = ConsoleIdentity.ParseModel(CoreOptions.Get(CoreOptions.Console)),
        });
        Speed = new SpeedLog(_emulator);
        _rendererOptions = new VulkanRendererOptions
        {
            ShaderCacheDir = shaderCache,
            PictureOutput = Pictures.Publish,
        };
        _dialogs = new SystemDialogs(fsRoot, () => AppUtil.SystemParamInt(2, AppUtil.SystemRegistry(_emulator)) == 0);
        _devices = new CoreDevices(_emulator.Host, Path.GetDirectoryName(Path.GetFullPath(fsRoot))!, _dialogs, _emulator.Options.Model);
        HostTimer.Begin();
        try
        {
            Log.Info(HostTimerResolution.Line());
            // the GC's configuration, and VITASHARP_GC_TRACE=1 starts the PERF gc phases trace
            foreach (string line in GcPhaseTrace.StartupLines())
            {
                Log.Info(line);
            }

            _emulator.Host.Audio = _sound;
            _emulator.Gpu.Backend = NewDisplay();
            _emulator.Fatal += (thread, failure) =>
            {
                Log.Error($"libretro: the game crashed in thread '{thread.Name}': {failure.Message}");
                End();
            };
            _emulator.ProcessExited += _ => End();
            _emulator.Vita.Power.PoweredOff += End;
            _emulator.MainThreadStarting += () =>
            {
                _pace.Start();
                _sound.StartAt(_pace.PeriodStart);
            };
            string executable = Path.GetFullPath(path);
            _emulator.LoadTitle(Path.GetDirectoryName(executable)!, Path.GetFileName(executable));
            // "Gravar tudo": F12 or the option (CoreCapture.cs), into <data>/captures as the desktop's F8
            _capture = new CoreCapture(_emulator, _rendererOptions, Path.GetDirectoryName(Path.GetFullPath(fsRoot))!);
            _devices.OptionsChanged = _capture.FollowOptions;
            _emulator.Start();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The capture of the game ("Gravar tudo").</summary>
    internal CoreCapture? Capture => _capture;

    /// <summary>The emulated console (tests).</summary>
    internal Emulator Emulator => _emulator;

    /// <summary>The player's devices: pad, touch, sensors, microphone, cameras...</summary>
    public CoreDevices Devices => _devices;

    public PictureQueue Pictures { get; } = new();

    /// <summary>This call of retro_run ended a time without calls (the frontend's menu).</summary>
    public bool FrontendWasAway => _pace.WasAway;

    /// <summary>The waits of retro_run for the picture of the period's flip.</summary>
    public PictureWait PictureWaits => _pictureWait;

    /// <summary>The log's line of how fast the game runs.</summary>
    public SpeedLog Speed { get; }

    /// <summary>The newest picture, with the system's dialog over it when one is open, and the mouse's pointer.</summary>
    public Picture LatestPicture() => _devices.Cursor.Over(_dialogs.Over(Pictures.Latest()));

    /// <summary>The game is over: it exited, crashed, or the system turned off.</summary>
    public bool Ended => _ended;

    /// <summary>Gives the guest one more vblank period of its time, and returns the sound of the one it was given last
    /// (interleaved stereo, valid until the next call).</summary>
    /// <param name="speed">How fast the guest may live it (1 = the Vita's speed).</param>
    /// <param name="readInput">Reads the player's devices, at the last moment before the guest's next period (as LRPS2
    /// does): the wait for the period's end comes before it.</param>
    public ReadOnlySpan<short> RunFrame(double speed, Action<GameSession> readInput)
    {
        if (_ended)
        {
            return default;
        }

        FollowResolution();
        long end = _pace.EndPeriod();
        ReadOnlySpan<short> sound = _sound.TakeUntil(end);

        if (_emulator.ExecRequest != null)
        {
            GuestClock.RunFreely(); // the old threads end and the new modules start, which may wait for the clock
            _emulator.PerformExec(NewDisplay);
            _dialogs.CloseAny();
        }

        readInput(this);
        _capture?.Update();
        _pace.NextPeriod(speed);
        return sound;
    }

    /// <summary>After <see cref="RunFrame"/>: waits a moment for the picture of a flip the guest made in the period that
    /// ended (<see cref="PictureWait"/>); the guest already lives its next period meanwhile.</summary>
    public void AwaitPicture()
    {
        if (!_ended)
        {
            _pictureWait.Await(Pictures, Volatile.Read(ref Display.FramesPresented), EmulationPause.IsPaused);
        }
    }

    /// <summary>The game is over: a wait for its picture ends.</summary>
    private void End()
    {
        _ended = true;
        Pictures.Stop();
    }

    public void Dispose()
    {
        try
        {
            _capture?.Dispose(); // a running recording is saved while the game is still there
            _pace.Dispose(); // the guest's threads end by themselves only while their clock goes on
            _rendererChange.Wait();
            Speed.Finish();
            _devices.TurnOff();
            _emulator.Dispose();
            _dialogs.Dispose();
            GuestClock.EndGameLag();
            _rendererOptions.ReleaseKeptDevice();
        }
        finally
        {
            HostTimer.End();
        }
    }

    /// <summary>The player chose another internal resolution: the GPU worker takes a new renderer between two scenes while the
    /// game runs on, as with the desktop's F1. One that could not be taken (a scene stayed open) is tried again.</summary>
    private void FollowResolution()
    {
        if (_resolution == RetroCore.InternalResolution || !_rendererChange.IsCompleted)
        {
            return;
        }

        _rendererChange = Task.Run(() =>
        {
            try
            {
                if (_emulator.Gpu.ReplaceBackendBetweenScenes(NewDisplay) is { } reason)
                {
                    Log.Warn($"libretro: the internal resolution did not change yet: {reason}");
                }
            }
            catch (Exception failure)
            {
                Log.Error($"libretro: the internal resolution did not change: {failure.Message}");
            }
        });
    }

    /// <summary>A state is not saved or loaded while the renderer changes. The guest's time goes on meanwhile: an open scene may
    /// wait for it.</summary>
    private void WaitForRendererChange()
    {
        while (!_rendererChange.IsCompleted)
        {
            GuestClock.SleepPastLimit(1);
        }
    }

    /// <summary>The Vulkan renderer without a window; where there is no Vulkan device it can use, the framebuffers the CPU
    /// draws are still shown.</summary>
    private IGpuBackend NewDisplay()
    {
        _resolution = RetroCore.InternalResolution;
        try
        {
            _rendererOptions.ResScale = _resolution;
            _rendererOptions.FirstPresent = Display.FramesPresented;
            return new VulkanRenderer(_rendererOptions);
        }
        catch (Exception failure)
        {
            Log.Warn($"libretro: no Vulkan renderer, so games that draw with the GPU have no picture: {failure.Message}");
            return new SoftwareDisplay(Pictures);
        }
    }
}
