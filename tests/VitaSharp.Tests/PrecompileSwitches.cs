using VitaSharp.Core.Cpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The idle savings and the game's blocks first (on the phone only) during a test.</summary>
internal sealed class PrecompileSwitches : IDisposable
{
    private readonly bool _savings = IdleSavings.Enabled;
    private readonly bool _gameFirst = CodeCache.GameFirst;

    public PrecompileSwitches(bool on)
    {
        IdleSavings.Enabled = on;
        CodeCache.GameFirst = on;
    }

    public void Dispose()
    {
        IdleSavings.Enabled = _savings;
        CodeCache.GameFirst = _gameFirst;
    }
}
