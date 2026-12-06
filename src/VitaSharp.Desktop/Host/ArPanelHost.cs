using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Util;

namespace VitaSharp.Desktop.Host;

/// <summary>
/// The "Ambiente AR virtual" panel of the game window: the panel key (Tab by default) opens and closes it on the right of
/// the window, over the running game, also with "Ativar cartas VR" off (its first row is the switch that turns the option
/// on and off for this game while it runs); while it is open it is redrawn (at most 15 times a second) whenever the table or
/// the Vita moved, and the left button inside it acts on the panel (<see cref="ArPanel"/>), never on the game.
/// </summary>
public sealed class ArPanelHost : IDisposable
{
    private const int RefreshMs = 66;

    private readonly ArCardsSwitch _switch;
    private ArPanel? _panelOrNull;
    private bool _shownEnabled;
    private bool _shownTouchOnly;
    private readonly Action<byte[]?, int, int> _show;
    private readonly Func<(int Width, int Height)> _framebuffer;
    private readonly Func<string> _keyLabel;
    private readonly Timer _timer;
    private readonly object _lock = new();
    private bool _open;
    private long _shownVersion = -1;
    private float _scale = 1f;
    private int _width, _height;
    private bool _pressed;

    /// <param name="show">sets (or clears, null) the side overlay: BGRA bytes, width, height</param>
    /// <param name="framebuffer">the window's framebuffer size (the overlay's coordinate space)</param>
    /// <param name="keyLabel">the panel key's name for the hint ("Tab")</param>
    public ArPanelHost(ArCardsSwitch cardsSwitch, Action<byte[]?, int, int> show, Func<(int Width, int Height)> framebuffer, Func<string> keyLabel)
    {
        _switch = cardsSwitch;
        _show = show;
        _framebuffer = framebuffer;
        _keyLabel = keyLabel;
        _timer = new Timer(_ => Refresh(force: false), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>The panel, made on the first opening (that is when the environment is first needed).</summary>
    private ArPanel Panel => _panelOrNull ??= new ArPanel(_switch.Environment, _switch);

    public bool IsOpen
    {
        get
        {
            lock (_lock)
            {
                return _open;
            }
        }
    }

    public void Toggle()
    {
        lock (_lock)
        {
            _open = !_open;
            _pressed = false;
            Panel.PointerUp();
            if (!_open)
            {
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
                _show(null, 0, 0);
                Log.Info("AR cards: panel closed");
                return;
            }

            _timer.Change(RefreshMs, RefreshMs);
            Log.Info("AR cards: panel open (" + Panel.Environment.Describe() + ")");
        }

        Refresh(force: true);
    }

    /// <summary>Redraws the panel when it is open and something changed (or <paramref name="force"/>).</summary>
    public void Refresh(bool force)
    {
        lock (_lock)
        {
            if (!_open)
            {
                return;
            }

            long version = Panel.Environment.Version;
            (int _, int fbHeight) = _framebuffer();
            float scale = ArPanelOverlay.Scale(fbHeight);
            bool enabled = _switch.Enabled;
            bool touchOnly = _switch.TouchOnly;
            if (!force && version == _shownVersion && scale == _scale && enabled == _shownEnabled && touchOnly == _shownTouchOnly)
            {
                return;
            }

            if (ArPanelOverlay.Render(Panel.Environment, scale, _keyLabel(), _switch) is { } image)
            {
                _show(image.Bgra, image.Width, image.Height);
                _width = image.Width;
                _height = image.Height;
                _scale = scale;
                _shownVersion = version;
                _shownEnabled = enabled;
                _shownTouchOnly = touchOnly;
            }
        }
    }

    /// <summary>The panel point of framebuffer pixel (x, y), or null outside the open panel.</summary>
    private (float X, float Y)? PanelPoint(int x, int y)
    {
        if (!_open || _width == 0)
        {
            return null;
        }

        (int fbWidth, int fbHeight) = _framebuffer();
        (int ox, int oy) = VitaSharp.Renderer.Vulkan.VulkanRenderer.SideOverlayOrigin(_width, _height, fbWidth, fbHeight);
        if (x < ox || y < oy || x >= ox + _width || y >= oy + _height)
        {
            return null;
        }

        return ((x - ox) / _scale, (y - oy) / _scale);
    }

    /// <summary>A mouse button went down at framebuffer pixel (x, y): true when the panel takes it (the game must not
    /// see it).</summary>
    public bool MouseDown(int x, int y, bool left)
    {
        lock (_lock)
        {
            if (PanelPoint(x, y) is not { } point)
            {
                return false;
            }

            // "Cliques e toques so para o jogo": a click on an empty spot of the panel (no switch, button or card
            // there) touches the game under it; with the option off the whole panel keeps the click, as before
            if (_switch.TouchOnly && ArPanel.HitTest(point.X, point.Y).Item == ArPanelItem.None)
            {
                return false;
            }

            if (left)
            {
                Panel.PointerDown(point.X, point.Y);
                _pressed = true;
            }
        }

        Refresh(force: true);
        return true;
    }

    /// <summary>The mouse moved: a card being dragged in the panel follows it. True while the panel holds the button.</summary>
    public bool MouseMove(int x, int y)
    {
        lock (_lock)
        {
            if (!_pressed)
            {
                return false;
            }

            (int fbWidth, int fbHeight) = _framebuffer();
            (int ox, int oy) = VitaSharp.Renderer.Vulkan.VulkanRenderer.SideOverlayOrigin(_width, _height, fbWidth, fbHeight);
            Panel.PointerMove((x - ox) / _scale, (y - oy) / _scale);
            return true;
        }
    }

    /// <summary>The left button went up: true when the panel had it.</summary>
    public bool MouseUp()
    {
        lock (_lock)
        {
            if (!_pressed)
            {
                return false;
            }

            _pressed = false;
            Panel.PointerUp();
            return true;
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
    }
}
