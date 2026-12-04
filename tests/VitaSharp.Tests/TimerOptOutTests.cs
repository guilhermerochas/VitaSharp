using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The Windows 11 timer setting of the process, with a fake process: it is set while a game needs it and put back as
/// it was, because the process may be a libretro frontend's.</summary>
public sealed class TimerOptOutTests
{
    private const uint Flag = HostTimerResolution.IgnoreTimerResolution;

    private (uint Control, uint State) _process;
    private int _writes;
    private int _error;

    [Theory]
    [InlineData(0u, 0u)]           // the system decides
    [InlineData(Flag, 0u)]         // the frontend had already asked for it
    [InlineData(Flag, Flag)]       // the frontend asked for the opposite
    [InlineData(1u, 1u)]           // another setting of the frontend (EcoQoS)
    [InlineData(1u | Flag, 1u | Flag)]
    public void TheProcessGetsItsSettingBack(uint control, uint state)
    {
        _process = (control, state);
        TimerOptOut optOut = Create();
        for (int game = 0; game < 2; game++)
        {
            Assert.Equal(0, optOut.Begin());
            Assert.Equal((control | Flag, state & ~Flag), _process);
            optOut.End();
            Assert.Equal((control, state), _process);
        }
    }

    [Fact]
    public void OnlyTheLastEndPutsItBack()
    {
        TimerOptOut optOut = Create();
        optOut.Begin();
        optOut.Begin();
        optOut.End();
        Assert.Equal((Flag, 0u), _process);
        optOut.End();
        Assert.Equal((0u, 0u), _process);
    }

    [Fact]
    public void WhatTheFrontendChangesMeanwhileStays()
    {
        TimerOptOut optOut = Create();
        optOut.Begin();
        _process = (_process.Control | 1, _process.State | 1);
        optOut.End();
        Assert.Equal((1u, 1u), _process);
    }

    /// <summary>Windows 10 does not know the setting: there is nothing to put back.</summary>
    [Fact]
    public void ARefusedSettingIsNotPutBack()
    {
        _error = 87;
        TimerOptOut optOut = Create();
        Assert.Equal(87, optOut.Begin());
        optOut.End();
        Assert.Equal(1, _writes);
    }

    [Fact]
    public void AnEndWithoutABeginDoesNothing()
    {
        TimerOptOut optOut = Create();
        optOut.End();
        Assert.Equal(0, _writes);
        optOut.Begin();
        Assert.Equal((Flag, 0u), _process);
    }

    private TimerOptOut Create() => new(() => _process, (control, state) =>
    {
        _writes++;
        if (_error == 0)
        {
            _process = (control, state);
        }

        return _error;
    });
}
