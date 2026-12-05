using VitaSharp.Core.Host;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>
/// The mouse's pointer over the picture, exactly where a click touches the game's screen: RetroArch hides the system's one in full
/// screen. It is there while the mouse moves or its button is held, and goes shortly after.
/// </summary>
internal sealed unsafe class PointerCursor
{
    /// <summary>It goes after two seconds at rest.</summary>
    internal const int FramesAtRest = 120;

    /// <summary>The first touches are in the log, with their place.</summary>
    private const int LoggedTouches = 10;

    /// <summary>X: its edge, o: its inside. Its first pixel is the place.</summary>
    private static readonly string[] s_arrow =
    [
        "X",
        "XX",
        "XoX",
        "XooX",
        "XoooX",
        "XooooX",
        "XoooooX",
        "XooooooX",
        "XoooooooX",
        "XooooooooX",
        "XoooooXXXXX",
        "XooXooX",
        "XoX XooX",
        "XX  XooX",
        "X    XooX",
        "     XooX",
        "      XX",
    ];

    private (int X, int Y)? _at;
    private TouchPoint _place;
    private bool _isHeld;
    private int _framesLeft;
    private int _touches;
    private Picture? _picture;

    /// <summary>The player's option.</summary>
    public bool IsOn { get; set; } = CoreOptions.Get(CoreOptions.Pointer) != "off";

    /// <summary>Follows the frontend's pointer: once per retro_run, after the touches (<see cref="RetroTouch"/>).</summary>
    /// <param name="isStick">The mouse moves a stick: a pointer would run over the picture while the player aims.</param>
    public void Read(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input, bool isStick)
    {
        bool wasHeld = _isHeld;
        _isHeld = input(0, RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerPressed) != 0;
        (int X, int Y) at = (input(0, RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerX), input(0, RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerY));
        (int X, int Y) before = _at ?? at;
        if (input(0, RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerIsOffscreen) != 0)
        {
            _framesLeft = 0;
            return;
        }

        _at = at;
        _framesLeft = isStick ? 0 : at != before || _isHeld ? FramesAtRest : Math.Max(_framesLeft - 1, 0);
        _place = RetroTouch.Point(input, 0);
        if (_isHeld && !wasHeld && _touches < LoggedTouches)
        {
            _touches++;
            Log.Info($"libretro: input: touch at {Pixel(_place.X, Picture.MaxWidth)}, {Pixel(_place.Y, Picture.MaxHeight)} of 960x544 "
                + $"(frontend's pointer {at.X}, {at.Y}; {HostPointer.Place()})");
        }
    }

    /// <summary>The picture with the pointer over it, when there is one to show.</summary>
    public Picture Over(Picture picture)
    {
        if (!IsOn || _framesLeft == 0 || HostPointer.IsShown())
        {
            return picture;
        }

        _picture ??= new Picture(); // the game's may be shown again, without the pointer
        Span<uint> pixels = _picture.Resize((uint)picture.Width, (uint)picture.Height, Picture.MaxScale);
        new ReadOnlySpan<uint>(picture.Pixels, pixels.Length).CopyTo(pixels);
        (int left, int top) = (Pixel(_place.X, picture.Width), Pixel(_place.Y, picture.Height));
        int scale = Math.Max(1, (picture.Width + Picture.MaxWidth / 2) / Picture.MaxWidth); // as large on the screen at any internal resolution
        for (int y = 0; y < s_arrow.Length * scale && top + y < picture.Height; y++)
        {
            string row = s_arrow[y / scale];
            for (int x = 0; x < row.Length * scale && left + x < picture.Width; x++)
            {
                char part = row[x / scale];
                if (part != ' ')
                {
                    pixels[(top + y) * picture.Width + left + x] = part == 'X' ? 0 : _isHeld ? DialogCanvas.Accent : DialogCanvas.White;
                }
            }
        }

        return _picture;
    }

    private static int Pixel(float place, int size) => Math.Min((int)(place * size), size - 1);
}
