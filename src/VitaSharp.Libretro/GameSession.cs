using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>One game of the frontend: the emulated system, from retro_load_game to retro_unload_game.</summary>
internal sealed class GameSession : IDisposable
{
    private readonly Emulator _emulator;
    private long _vblank;
    private volatile bool _ended;

    /// <summary>Boots the executable <paramref name="path"/>; throws when it does not load.</summary>
    /// <param name="fsRoot">The folder with the Vita's partitions (the installed firmware, ux0, ...).</param>
    /// <param name="path">The executable, inside its application's folder.</param>
    public GameSession(string fsRoot, string path)
    {
        Directory.CreateDirectory(fsRoot);
        // the guest memory is one per host process and stays after a game: the next one runs in it
        _emulator = new Emulator(new EmulatorOptions { FsRoot = fsRoot, Memory = GuestMemory.Instance });
        try
        {
            _emulator.Host.Input = Pad;
            _emulator.Gpu.Backend = new SoftwareDisplay(Pictures);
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
            _emulator.Dispose();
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
            _emulator.PerformExec(() => new SoftwareDisplay(Pictures));
        }

        _vblank = VBlank.WaitFor(_vblank + 1);
    }

    public void Dispose()
    {
        _emulator.Dispose();
    }
}
