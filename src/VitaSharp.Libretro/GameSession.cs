using VitaSharp.Core;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Libretro;

/// <summary>One game of the frontend: the emulated system, from retro_load_game to retro_unload_game.</summary>
internal sealed class GameSession : IDisposable
{
    private readonly Emulator _emulator;
    private readonly VulkanRendererOptions _rendererOptions;
    private long _vblank;
    private volatile bool _ended;

    /// <summary>Boots the executable <paramref name="path"/>; throws when it does not load.</summary>
    /// <param name="fsRoot">The folder with the Vita's partitions (the installed firmware, ux0, ...).</param>
    /// <param name="shaderCache">The folder of the shader cache.</param>
    /// <param name="path">The executable, inside its application's folder.</param>
    public GameSession(string fsRoot, string shaderCache, string path)
    {
        Directory.CreateDirectory(fsRoot);
        // the guest memory is one per host process and stays after a game: the next one runs in it
        _emulator = new Emulator(new EmulatorOptions { FsRoot = fsRoot, Memory = GuestMemory.Instance });
        _rendererOptions = new VulkanRendererOptions
        {
            ShaderCacheDir = shaderCache,
            PictureOutput = Pictures.Publish,
        };
        try
        {
            _emulator.Host.Input = Pad;
            _emulator.Gpu.Backend = NewDisplay();
            _emulator.Fatal += (thread, failure) =>
            {
                Log.Error($"libretro: the game crashed in thread '{thread.Name}': {failure.Message}");
                _ended = true;
            };
            _emulator.ProcessExited += _ => _ended = true;
            _emulator.Vita.Power.PoweredOff += () => _ended = true;
            string executable = Path.GetFullPath(path);
            _emulator.LoadTitle(Path.GetDirectoryName(executable)!, Path.GetFileName(executable));
            _emulator.Start();
            _vblank = VBlank.Count;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public RetroPad Pad { get; } = new();

    public PictureQueue Pictures { get; } = new();

    /// <summary>The game is over: it exited, crashed, or the system turned off.</summary>
    public bool Ended => _ended;

    /// <summary>Lets the guest live until the vblank after the last call's (returns at once when it already
    /// passed).</summary>
    public void RunFrame()
    {
        if (_ended)
        {
            return;
        }

        if (_emulator.ExecRequest != null)
        {
            _emulator.PerformExec(NewDisplay);
        }

        _vblank = VBlank.WaitFor(_vblank + 1);
    }

    public void Dispose()
    {
        _emulator.Dispose();
        _rendererOptions.ReleaseKeptDevice();
    }

    /// <summary>The Vulkan renderer without a window; where there is no Vulkan device it can use, the framebuffers the CPU
    /// draws are still shown.</summary>
    private IGpuBackend NewDisplay()
    {
        try
        {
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
