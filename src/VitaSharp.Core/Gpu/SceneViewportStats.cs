using System.Globalization;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// The width the game renders its main scene at (PERF scene viewport line: periodic report and F8 context.txt). A
/// dynamic-resolution game (Killzone Mercenary) keeps its 960x544 colour surface and narrows the viewport of the
/// scene's draws (sceGxmSetViewport's x scale), stretching the result when it composes the frame: the line tells the
/// game's own choice of resolution from the emulator's internal resolution.
/// Fed by the GPU worker in command order (<see cref="Observe"/>); read by the report thread (<see cref="Report"/>).
/// The main scene of a presented frame is the scene with the most draws since the previous present; its viewport
/// width is the width most of its draws use (2 x |VpScaleX|).
/// </summary>
public sealed class SceneViewportStats
{
    /// <summary>Distinct viewport widths counted per scene; more than these in one scene are not counted.</summary>
    private const int WidthSlots = 4;

    /// <summary>Frames kept per report window (a 10 s window at 60 fps; more are not counted).</summary>
    private const int WindowFrames = 1024;

    private readonly int[] _widths = new int[WidthSlots];
    private readonly int[] _widthDraws = new int[WidthSlots];
    private int _widthCount;
    private int _sceneDraws;
    private uint _sceneAddress, _sceneWidth, _sceneHeight;
    private bool _inScene;

    private int _mainDraws = -1;
    private uint _mainAddress, _mainWidth, _mainHeight;
    private int _mainViewportWidth;

    private readonly object _windowLock = new();
    private readonly int[] _windowViewportWidths = new int[WindowFrames];
    private int _windowFrames;
    private int _windowBelow;
    private uint _windowAddress, _windowWidth, _windowHeight;

    /// <summary>One executed GPU command, on the worker, in command order.</summary>
    public void Observe(GpuCommand command)
    {
        switch (command)
        {
            case DrawCommand draw:
                if (_inScene)
                {
                    CountDraw(in draw.State);
                }

                break;
            case BeginSceneCommand begin:
                _inScene = true;
                _sceneAddress = begin.Color?.Data ?? 0;
                _sceneWidth = begin.Width;
                _sceneHeight = begin.Height;
                _sceneDraws = 0;
                _widthCount = 0;
                break;
            case EndSceneCommand:
                EndScene();
                break;
            case PresentCommand:
                EndFrame();
                break;
        }
    }

    private void CountDraw(in DrawState state)
    {
        _sceneDraws++;
        if (!state.ViewportEnabled)
        {
            return;
        }

        int width = (int)MathF.Round(2 * MathF.Abs(state.VpScaleX));
        for (int i = 0; i < _widthCount; i++)
        {
            if (_widths[i] == width)
            {
                _widthDraws[i]++;
                return;
            }
        }

        if (_widthCount < WidthSlots)
        {
            _widths[_widthCount] = width;
            _widthDraws[_widthCount] = 1;
            _widthCount++;
        }
    }

    private void EndScene()
    {
        if (!_inScene)
        {
            return;
        }

        _inScene = false;
        if (_sceneDraws <= _mainDraws || _widthCount == 0)
        {
            return;
        }

        int best = 0;
        for (int i = 1; i < _widthCount; i++)
        {
            if (_widthDraws[i] > _widthDraws[best])
            {
                best = i;
            }
        }

        _mainDraws = _sceneDraws;
        _mainAddress = _sceneAddress;
        _mainWidth = _sceneWidth;
        _mainHeight = _sceneHeight;
        _mainViewportWidth = _widths[best];
    }

    private void EndFrame()
    {
        if (_mainDraws < 0)
        {
            return;
        }

        lock (_windowLock)
        {
            if (_windowFrames < WindowFrames)
            {
                _windowViewportWidths[_windowFrames] = _mainViewportWidth;
                _windowFrames++;
                if (_mainViewportWidth < _mainWidth)
                {
                    _windowBelow++;
                }

                _windowAddress = _mainAddress;
                _windowWidth = _mainWidth;
                _windowHeight = _mainHeight;
            }
        }

        _mainDraws = -1;
    }

    /// <summary>The window's line (null without a presented frame with draws) and the start of a new window.</summary>
    public string? Report()
    {
        int[] widths;
        int frames, below;
        uint address, width, height;
        lock (_windowLock)
        {
            frames = _windowFrames;
            if (frames == 0)
            {
                return null;
            }

            widths = _windowViewportWidths[..frames];
            below = _windowBelow;
            address = _windowAddress;
            width = _windowWidth;
            height = _windowHeight;
            _windowFrames = 0;
            _windowBelow = 0;
        }

        Array.Sort(widths);
        return string.Create(CultureInfo.InvariantCulture,
            $"PERF scene viewport: main scene (most draws) 0x{address:X8} {width}x{height}: viewport width min {widths[0]}, median {widths[frames / 2]}, max {widths[frames - 1]} over {frames} frames; {below} frames below the surface width (the game's own resolution, before the internal resolution scale)");
    }
}
