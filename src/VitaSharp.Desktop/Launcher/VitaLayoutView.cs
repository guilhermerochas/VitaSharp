using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using System.Globalization;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;

namespace VitaSharp.Desktop.Launcher;

/// <summary>Which face of the console the picture shows.</summary>
public enum VitaLayoutSide
{
    Front, Back
}

/// <summary>
/// Live drawing of a PS Vita (PCH-2000), front or back, with its top edge above it: vector shapes measured on photos
/// of the real console (millimetres, no artwork). Pressed buttons light up, each stick's cap follows the analog
/// position with its deadzone ring, and touches show as dots on the screen and on the rear pad. Every control of the
/// handheld has a clickable region (<see cref="HitTest"/>); a click raises <see cref="ControlClicked"/>.
/// </summary>
public sealed class VitaLayoutView : Control
{
    // ------------------------------------------------------------------ measurements (mm, the console seen from the front)

    const double BodyWidth = 183.6, BodyHeight = 85.1;
    /// <summary>The top edge, seen from above, drawn above the body at the same scale.</summary>
    const double TopEdgeY = -23, TopEdgeThickness = 15;
    /// <summary>The same margin on the four sides of the drawing (both faces have the same outline).</summary>
    const double FrameMargin = 4.8;
    /// <summary>The whole drawing: the top edge's labels down to the bottom of the body, with the margin.</summary>
    static readonly Rect DesignArea = new(-FrameMargin, TopEdgeY - 6.5 - FrameMargin, BodyWidth + 2 * FrameMargin,
        BodyHeight - (TopEdgeY - 6.5) + 2 * FrameMargin);

    /// <summary>The outline's left edge x by y, from the top to the middle (symmetric left / right and top / bottom).</summary>
    static readonly (double Y, double X)[] Profile =
    [
        (0, 33), (2, 23), (4.3, 17.5), (6.9, 13.6), (10.4, 10.6), (13, 8.5), (15.6, 6.5), (18.3, 4.9), (20.9, 3.5),
        (23.5, 2.4), (26.1, 1.5), (28.7, 0.9), (31.3, 0.5), (33.9, 0.3), (36.5, 0.1), (39.1, 0), (42.55, 0),
    ];

    static readonly Rect ScreenPanel = new(29.3, 0.6, 124.6, 83.4);
    static readonly Rect Screen = new(36.2, 7.4, 111.1, 62.4);
    static readonly Point DpadCenter = new(18.0, 27.1);
    const double DpadArmHalfWidth = 3.25, DpadArmInner = 0.9, DpadArmOuter = 10.25;
    static readonly Point FaceCenter = new(166.4, 26.2);
    const double FaceOffset = 7.8, FaceRadius = 3.9;
    static readonly Point LeftStick = new(20.9, 47.3), RightStick = new(162.4, 47.3);
    const double StickWell = 7.6, StickCap = 6.2, StickClick = 2.6, StickTravel = 2.2;
    static readonly Point PsButton = new(18.0, 64.9), SelectButton = new(159.5, 64.9), StartButton = new(169.3, 64.9);
    const double PsRadius = 3.9, SmallRadius = 3.65;
    static readonly Point FrontCamera = new(157.2, 14.5);

    /// <summary>The front's shoulder band along the top corner, outer edge then inner edge (left side).</summary>
    static readonly Point[] FrontShoulder =
    [
        new(34, 0), new(33, 0), new(23, 2), new(17.5, 4.3), new(13.6, 6.9), new(10.6, 10.4), new(8.5, 13),
        new(10.6, 13.4), new(12.8, 10.6), new(16.2, 7.9), new(20.5, 5.7), new(26.5, 4.0), new(34, 3.4),
    ];

    /// <summary>The back's shoulder band, tapering at both ends (left side of the back view: the R button).</summary>
    static readonly Point[] RearShoulder =
    [
        new(36, 0), new(33, 0), new(23, 2), new(17.5, 4.3), new(13.6, 6.9), new(10.6, 10.4), new(8.5, 13),
        new(10.2, 14), new(12.6, 10.9), new(16.2, 8.0), new(20.6, 5.8), new(26, 3.6), new(31.5, 1.6),
    ];

    /// <summary>The rear touch pad: the whole rear panel, finger grips included (back view coordinates).</summary>
    static readonly Rect RearPad = new(12.7, 7.4, 170.9 - 12.7, 61.8 - 7.4);
    const double RearPadCornerX = 20, RearPadCornerY = 16.6;
    static readonly Point LeftGrip = new(31.7, 33.9), RightGrip = new(151.9, 33.9);
    const double GripHalfWidth = 14.6, GripHalfHeight = 20.6, GripExponent = 2.5;

    /// <summary>Top edge, seen from the front: L and R, POWER, the game card slot and the volume buttons.</summary>
    static readonly (double From, double To) TopLeftShoulder = (8, 33), TopRightShoulder = (150.6, 175.6);
    const double PowerX = 55, VolumeDownX = 131.5, VolumeUpX = 141, TopButtonRadius = 2.25;

    // ------------------------------------------------------------------ colours (black console)

    static readonly IBrush BodyFill = Gradient("#2A2C31", "#1D1F23", "#141518");
    static readonly IBrush TopFill = Gradient("#141518", "#2A2C31", "#141518");
    static readonly IBrush Rim = Solid("#4A4D55");
    static readonly IBrush PanelFill = Gradient("#121316", "#0C0D0F");
    static readonly IBrush PanelEdge = Solid("#33363D");
    static readonly IBrush ScreenFill = Gradient("#10141C", "#07090D", "#0B0E14");
    static readonly IBrush ButtonFill = Gradient("#45484F", "#202227", "#121316");
    static readonly IBrush ButtonEdge = Solid("#0A0A0C");
    static readonly IBrush Symbol = Solid("#C2C6CE");
    static readonly IBrush Well = Solid("#0C0D0F");
    static readonly IBrush CapFill = Gradient("#4A4D55", "#24262B", "#141518");
    static readonly IBrush StickWellFill = Solid("#08090A");
    static readonly IBrush ShoulderFill = Gradient("#3A3D44", "#202227");
    static readonly IBrush Hole = Solid("#08090A");
    static readonly IBrush Notch = Solid("#0D0E10");
    static readonly IBrush Frame = Solid("#191B1F");
    static readonly IBrush Grip = Solid("#25272C");
    static readonly IBrush Dots = Solid("#2C2F35");
    static readonly IBrush LabelEdge = Solid("#2A2D33");
    static readonly IBrush CameraRing = Solid("#1A1C20");
    static readonly IBrush CapRing = Solid("#2E3036");
    static readonly IBrush Lens = Gradient("#3B5A8C", "#0B1322", "#000000");
    static readonly IBrush Shadow = Solid("#66000000");
    static readonly IBrush Muted = Solid("#9AA4B2");
    static readonly IBrush Faint = Solid("#6B7584");
    static readonly IBrush Pressed = Solid("#3D7BFF");
    static readonly IBrush Listening = Solid("#F2B45A");
    static readonly IBrush Selected = Solid("#6E9BFF");
    static readonly IBrush TouchDot = Solid("#E0FF6B81");
    static readonly IBrush TouchGlow = Solid("#40FF6B81");
    static readonly IBrush DeadzoneFill = Solid("#22F2B45A");
    static readonly IBrush DeadzoneEdge = Solid("#88F2B45A");
    static readonly IBrush TapMark = Solid("#B0F2B45A");
    static readonly Typeface Font = new(FontFamily.Default);
    static readonly Typeface BoldFont = new(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);

    static IBrush Solid(string color) => new SolidColorBrush(Color.Parse(color));

    static IBrush Gradient(params string[] colors)
    {
        var stops = new GradientStops();
        for (int i = 0; i < colors.Length; i++)
        {
            stops.Add(new GradientStop(Color.Parse(colors[i]), colors.Length == 1 ? 0 : (double)i / (colors.Length - 1)));
        }

        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = stops,
        };
    }

    // ------------------------------------------------------------------ state

    MappedInput _state = MappedInput.Neutral;
    (float X, float Y) _rawL, _rawR;
    float _dzL, _dzR;
    VitaControl? _selected, _listening;
    bool _blink;
    VitaLayoutSide _side;
    bool _psTv;
    /// <summary>Shapes built on the first frame (a geometry needs the platform, the hit test does not).</summary>
    Geometry? _body, _rearPadShape, _rearDots;

    /// <summary>Raised on a click: the control, whether the right button was used, and for the touch areas the
    /// normalised position clicked (the rear pad's in the front's orientation, as the profile stores it).</summary>
    public event Action<VitaControl, bool, Point>? ControlClicked;

    public VitaLayoutView()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    /// <summary>Updates the live state: mapped output, stick positions before the deadzone and the deadzones.</summary>
    public void SetState(in MappedInput state, (float X, float Y) rawLeft, (float X, float Y) rawRight, float deadzoneLeft, float deadzoneRight)
    {
        _state = state;
        _rawL = rawLeft;
        _rawR = rawRight;
        _dzL = deadzoneLeft;
        _dzR = deadzoneRight;
        InvalidateVisual();
    }

    public VitaControl? SelectedControl
    {
        get => _selected;
        set
        {
            _selected = value;
            InvalidateVisual();
        }
    }

    public VitaControl? ListeningControl
    {
        get => _listening;
        set
        {
            _listening = value;
            InvalidateVisual();
        }
    }

    /// <summary>The face shown.</summary>
    public VitaLayoutSide Side
    {
        get => _side;
        set
        {
            _side = value;
            InvalidateVisual();
        }
    }

    /// <summary>PS TV model: the stick clicks (L3 / R3) are the sticks' centres; the touch areas and the top edge,
    /// which a PS TV does not have, are dimmed.</summary>
    public bool PsTvModel
    {
        get => _psTv;
        set
        {
            _psTv = value;
            InvalidateVisual();
        }
    }

    public void Blink()
    {
        _blink = !_blink;
        if (_listening != null)
        {
            InvalidateVisual();
        }
    }

    /// <summary>Where the TouchFront / TouchBack controls touch (normalised), null when the control is unbound.</summary>
    public Point? TapPointFront { get; set; }
    public Point? TapPointBack { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width;
        double height = width * DesignArea.Height / DesignArea.Width;
        if (!double.IsInfinity(availableSize.Height) && height > availableSize.Height)
        {
            height = availableSize.Height;
            width = height * DesignArea.Width / DesignArea.Height;
        }

        return new Size(width, height);
    }

    (double Scale, double OffsetX, double OffsetY) Fit()
    {
        double scale = Math.Min(Bounds.Width / DesignArea.Width, Bounds.Height / DesignArea.Height);
        double offsetX = (Bounds.Width - DesignArea.Width * scale) / 2 - DesignArea.X * scale;
        double offsetY = (Bounds.Height - DesignArea.Height * scale) / 2 - DesignArea.Y * scale;
        return (scale, offsetX, offsetY);
    }

    // ------------------------------------------------------------------ drawing

    public override void Render(DrawingContext ctx)
    {
        var (scale, offsetX, offsetY) = Fit();
        if (scale <= 0)
        {
            return;
        }

        _body ??= SmoothClosed(OutlinePoints());
        using var transform = ctx.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offsetX, offsetY));
        bool back = _side == VitaLayoutSide.Back;
        using (_psTv ? ctx.PushOpacity(0.42) : default(DrawingContext.PushedState?))
        {
            DrawTopEdge(ctx, back);
        }

        using (ctx.PushTransform(Matrix.CreateTranslation(0, 1.6)))
        {
            ctx.DrawGeometry(Shadow, null, _body);
        }

        ctx.DrawGeometry(BodyFill, new Pen(Rim, 0.3), _body);
        if (back)
        {
            DrawBack(ctx);
        }
        else
        {
            DrawFront(ctx);
        }
    }

    IBrush? Outline(VitaControl c) => _listening == c ? (_blink ? Listening : Brushes.White) : _selected == c ? Selected : null;

    /// <summary>The pen of a control's edge: the selection / recording colour, else the dark rim.</summary>
    Pen EdgePen(VitaControl c, bool down)
    {
        IBrush? outline = Outline(c);
        return outline != null ? new Pen(outline, 0.7) : new Pen(down ? Pressed : ButtonEdge, 0.2);
    }

    bool IsDown(VitaControl c)
    {
        VitaButtons bit = VitaControls.Button(c);
        return bit != 0 && (_state.State.Buttons & bit) != 0;
    }

    void DrawTopEdge(DrawingContext ctx, bool back)
    {
        double y0 = TopEdgeY;
        ctx.DrawRectangle(TopFill, new Pen(Rim, 0.25), new RoundedRect(new Rect(0, y0, BodyWidth, TopEdgeThickness), TopEdgeThickness / 2));
        // the game card slot and the volume buttons' recess (decoration)
        ctx.DrawRectangle(Well, null, new RoundedRect(MirroredRect(98, 122, y0 + 4, 7, back), 1.2));
        ctx.DrawRectangle(Well, null, new RoundedRect(MirroredRect(124, 148.5, y0 + 3.5, 8, back), 4));
        foreach (var (control, range, label) in new[] { (VitaControl.L, TopLeftShoulder, "L"), (VitaControl.R, TopRightShoulder, "R") })
        {
            bool down = IsDown(control);
            Rect pill = MirroredRect(range.From, range.To, y0 + 3, 9, back);
            ctx.DrawRectangle(down ? Pressed : ShoulderFill, EdgePen(control, down), new RoundedRect(pill, 4.5));
            Label(ctx, label, pill.Center, 3.6, down ? Brushes.White : Symbol, bold: true);
        }

        foreach (var (control, x, label) in TopButtons())
        {
            bool down = IsDown(control);
            var center = new Point(Mirror(x, back), y0 + TopEdgeThickness / 2);
            ctx.DrawEllipse(Well, null, center, TopButtonRadius + 0.35, TopButtonRadius + 0.35);
            ctx.DrawEllipse(down ? Pressed : ButtonFill, EdgePen(control, down), center, TopButtonRadius, TopButtonRadius);
            Label(ctx, label, new Point(center.X, y0 - 2.6), 2.4, Outline(control) ?? Muted, bold: true);
        }
    }

    static (VitaControl Control, double X, string Label)[] TopButtons() =>
    [
        (VitaControl.Power, PowerX, "POWER"),
        (VitaControl.VolumeDown, VolumeDownX, "VOL \u2212"),
        (VitaControl.VolumeUp, VolumeUpX, "VOL +"),
    ];

    void DrawFront(DrawingContext ctx)
    {
        DrawShoulder(ctx, VitaControl.L, FrontShoulder, right: false);
        DrawShoulder(ctx, VitaControl.R, FrontShoulder, right: true);
        DrawFrontNotches(ctx);
        ctx.DrawRectangle(PanelFill, new Pen(PanelEdge, 0.3), new RoundedRect(ScreenPanel, 4));

        // the touch screen
        using (_psTv ? ctx.PushOpacity(0.42) : default(DrawingContext.PushedState?))
        {
            IBrush? screenOutline = Outline(VitaControl.TouchFront);
            ctx.DrawRectangle(ScreenFill, new Pen(screenOutline ?? (_state.FrontCount > 0 ? Pressed : Brushes.Black), screenOutline != null ? 0.7 : 0.3), new RoundedRect(Screen, 0.4));
            Label(ctx, Core.Localization.Loc.Get("LayoutFrontScreen"), new Point(Screen.Center.X, Screen.Center.Y), 3.2, Faint, bold: false);
            if (TapPointFront is { } tap)
            {
                DrawTapPoint(ctx, Screen, tap, mirrored: false);
            }

            for (int i = 0; i < _state.FrontCount; i++)
            {
                DrawTouch(ctx, Screen, _state.Front[i].X, _state.Front[i].Y, mirrored: false);
            }
        }

        ctx.DrawEllipse(CameraRing, null, FrontCamera, 3.25, 3.25);
        ctx.DrawEllipse(Lens, null, FrontCamera, 1.5, 1.5);
        DrawDpad(ctx);
        DrawFaces(ctx);
        DrawStick(ctx, true);
        DrawStick(ctx, false);
        DrawSpeaker(ctx, new Point(6.7, 49.3));
        DrawSpeaker(ctx, new Point(176.6, 49.0));
        DrawRoundButton(ctx, VitaControl.PS, PsButton, PsRadius);
        Label(ctx, "PS", PsButton, 2.6, IsDown(VitaControl.PS) ? Brushes.White : Symbol, bold: true);
        DrawRoundButton(ctx, VitaControl.Select, SelectButton, SmallRadius);
        Label(ctx, "SELECT", SelectButton, 1.5, IsDown(VitaControl.Select) ? Brushes.White : Symbol, bold: true);
        DrawRoundButton(ctx, VitaControl.Start, StartButton, SmallRadius);
        Label(ctx, "START", StartButton, 1.5, IsDown(VitaControl.Start) ? Brushes.White : Symbol, bold: true);
    }

    void DrawBack(DrawingContext ctx)
    {
        DrawShoulder(ctx, VitaControl.R, RearShoulder, right: false);
        DrawShoulder(ctx, VitaControl.L, RearShoulder, right: true);
        _rearPadShape ??= RoundRect(RearPad, RearPadCornerX, RearPadCornerY);
        _rearDots ??= DotGrid(RearPad, 1.8, 0.18);

        // the touch pad: the whole panel, the grips are relief on it
        using (_psTv ? ctx.PushOpacity(0.42) : default(DrawingContext.PushedState?))
        {
            IBrush? padOutline = Outline(VitaControl.TouchBack);
            ctx.DrawGeometry(Frame, new Pen(padOutline ?? (_state.BackCount > 0 ? Pressed : PanelEdge), padOutline != null ? 0.7 : 0.25), _rearPadShape);
            using (ctx.PushGeometryClip(_rearPadShape))
            {
                ctx.DrawGeometry(Dots, null, _rearDots);
            }

            ctx.DrawRectangle(null, new Pen(LabelEdge, 0.25), new RoundedRect(new Rect(48.1, 51.0, 132.3 - 48.1, 58.9 - 51.0), 1.5));
            foreach (Point grip in new[] { LeftGrip, RightGrip })
            {
                ctx.DrawGeometry(Grip, new Pen(PanelEdge, 0.28), Polygon(Superellipse(grip)));
            }

            Label(ctx, Core.Localization.Loc.Get("LayoutRearPad"), new Point(BodyWidth / 2, 33), 3.2, Faint, bold: false);
            if (TapPointBack is { } tap)
            {
                DrawTapPoint(ctx, RearPad, tap, mirrored: true);
            }

            for (int i = 0; i < _state.BackCount; i++)
            {
                DrawTouch(ctx, RearPad, _state.Back[i].X, _state.Back[i].Y, mirrored: true);
            }
        }

        // the rear camera, the screws, the notches, the memory card cover and the microphone
        ctx.DrawRectangle(CameraRing, null, new RoundedRect(new Rect(86.2, 0.2, 97.9 - 86.2, 5.6 - 0.2), 2.7));
        ctx.DrawEllipse(Lens, null, new Point(92.1, 2.9), 1.4, 1.4);
        foreach (Point screw in new Point[] { new(10.8, 14.5), new(6.8, 58.4), new(BodyWidth - 10.8, 14.5), new(BodyWidth - 6.8, 58.4) })
        {
            ctx.DrawEllipse(Hole, new Pen(PanelEdge, 0.2), screw, 1.05, 1.05);
        }

        Point[] notchOuter = [new(10.2, 68.6), new(14.2, 67.7), new(19.4, 68.9), new(24.2, 71.8), new(26.8, 75.4), new(26.1, 78.7), new(22.6, 79.2), new(17.2, 77.4), new(12.6, 74.4), new(10.2, 71.2)];
        Point[] notchSlot = [new(13.4, 72.4), new(17.6, 72.6), new(22.0, 74.6), new(24.8, 77.2), new(22.4, 77.6), new(17.8, 75.8)];
        using (ctx.PushGeometryClip(_body!))
        {
            foreach (bool right in new[] { false, true })
            {
                ctx.DrawGeometry(Notch, new Pen(PanelEdge, 0.2), SmoothClosed(MirrorPoints(notchOuter, right)));
                ctx.DrawGeometry(Hole, null, SmoothClosed(MirrorPoints(notchSlot, right)));
            }
        }

        ctx.DrawRectangle(null, new Pen(PanelEdge, 0.28), new RoundedRect(new Rect(33.8, 70.2, 50.2 - 33.8, 80.2 - 70.2), 0.8));
        ctx.DrawRectangle(Hole, null, new RoundedRect(new Rect(35.2, 78.5, 13.6, 0.8), 0.4));
        ctx.DrawRectangle(Hole, null, new RoundedRect(new Rect(77, 73, 1, 2), 0.4));
    }

    void DrawShoulder(DrawingContext ctx, VitaControl control, Point[] shape, bool right)
    {
        bool down = IsDown(control);
        using (ctx.PushGeometryClip(_body!))
        {
            ctx.DrawGeometry(down ? Pressed : ShoulderFill, EdgePen(control, down), SmoothOpen(MirrorPoints(shape, right)));
        }
    }

    void DrawFrontNotches(DrawingContext ctx)
    {
        using (ctx.PushGeometryClip(_body!))
        {
            foreach (bool right in new[] { false, true })
            {
                double x = right ? BodyWidth - 20.2 : 20.2;
                using (ctx.PushTransform(Matrix.CreateRotation((right ? -28 : 28) * Math.PI / 180) * Matrix.CreateTranslation(x, 78)))
                {
                    ctx.DrawEllipse(Notch, null, default, 5.6, 2.2);
                }
            }
        }
    }

    void DrawRoundButton(DrawingContext ctx, VitaControl control, Point center, double radius)
    {
        bool down = IsDown(control);
        ctx.DrawEllipse(Well, null, center, radius + 0.35, radius + 0.35);
        ctx.DrawEllipse(down ? Pressed : ButtonFill, EdgePen(control, down), center, radius, radius);
    }

    void DrawDpad(DrawingContext ctx)
    {
        ctx.DrawEllipse(Well, null, DpadCenter, 1.6, 1.6);
        foreach (var (control, degrees) in new[] { (VitaControl.Up, 0), (VitaControl.Right, 90), (VitaControl.Down, 180), (VitaControl.Left, 270) })
        {
            bool down = IsDown(control);
            using (ctx.PushTransform(Matrix.CreateRotation(degrees * Math.PI / 180) * Matrix.CreateTranslation(DpadCenter.X, DpadCenter.Y)))
            {
                // a 6.5 mm arm with a pointed inner end (the cross is 20.5 mm)
                var arm = new StreamGeometry();
                using (StreamGeometryContext g = arm.Open())
                {
                    g.BeginFigure(new Point(-DpadArmHalfWidth, -9.1), true);
                    g.QuadraticBezierTo(new Point(-DpadArmHalfWidth, -DpadArmOuter), new Point(-2.1, -DpadArmOuter));
                    g.LineTo(new Point(2.1, -DpadArmOuter));
                    g.QuadraticBezierTo(new Point(DpadArmHalfWidth, -DpadArmOuter), new Point(DpadArmHalfWidth, -9.1));
                    g.LineTo(new Point(DpadArmHalfWidth, -3.1));
                    g.LineTo(new Point(0, -DpadArmInner));
                    g.LineTo(new Point(-DpadArmHalfWidth, -3.1));
                    g.EndFigure(true);
                }

                ctx.DrawGeometry(down ? Pressed : ButtonFill, EdgePen(control, down), arm);
                var arrow = new StreamGeometry();
                using (StreamGeometryContext g = arrow.Open())
                {
                    g.BeginFigure(new Point(0, -8.1), false);
                    g.LineTo(new Point(1.15, -6.3));
                    g.LineTo(new Point(-1.15, -6.3));
                    g.EndFigure(true);
                }

                ctx.DrawGeometry(null, new Pen(down ? Brushes.White : Symbol, 0.3), arrow);
            }
        }
    }

    void DrawFaces(DrawingContext ctx)
    {
        foreach (VitaControl control in new[] { VitaControl.Triangle, VitaControl.Circle, VitaControl.Cross, VitaControl.Square })
        {
            Point p = FacePosition(control);
            DrawRoundButton(ctx, control, p, FaceRadius);
            var pen = new Pen(IsDown(control) ? Brushes.White : Symbol, 0.42) { LineJoin = PenLineJoin.Round, LineCap = PenLineCap.Round };
            switch (control)
            {
                case VitaControl.Triangle:
                {
                    var triangle = new StreamGeometry();
                    using (StreamGeometryContext g = triangle.Open())
                    {
                        g.BeginFigure(new Point(p.X, p.Y - 1.7), false);
                        g.LineTo(new Point(p.X + 1.6, p.Y + 1.1));
                        g.LineTo(new Point(p.X - 1.6, p.Y + 1.1));
                        g.EndFigure(true);
                    }

                    ctx.DrawGeometry(null, pen, triangle);
                    break;
                }
                case VitaControl.Circle:
                    ctx.DrawEllipse(null, pen, p, 1.55, 1.55);
                    break;
                case VitaControl.Cross:
                    ctx.DrawLine(pen, new Point(p.X - 1.4, p.Y - 1.4), new Point(p.X + 1.4, p.Y + 1.4));
                    ctx.DrawLine(pen, new Point(p.X + 1.4, p.Y - 1.4), new Point(p.X - 1.4, p.Y + 1.4));
                    break;
                default:
                    ctx.DrawRectangle(null, pen, new RoundedRect(new Rect(p.X - 1.35, p.Y - 1.35, 2.7, 2.7), 0.2));
                    break;
            }
        }
    }

    void DrawStick(DrawingContext ctx, bool left)
    {
        Point center = left ? LeftStick : RightStick;
        VitaControl first = left ? VitaControl.LStickUp : VitaControl.RStickUp;
        VitaControl click = left ? VitaControl.L3 : VitaControl.R3;
        float x = left ? _state.Lx : _state.Rx;
        float y = left ? _state.Ly : _state.Ry;
        (float X, float Y) raw = left ? _rawL : _rawR;
        float deadzone = left ? _dzL : _dzR;
        bool clicked = IsDown(click);
        byte valueX = left ? _state.State.Lx : _state.State.Rx;
        byte valueY = left ? _state.State.Ly : _state.State.Ry;

        ctx.DrawEllipse(StickWellFill, null, center, StickWell, StickWell);
        var knob = new Point(center.X + x * StickTravel, center.Y + y * StickTravel);
        bool moved = x != 0 || y != 0;
        ctx.DrawEllipse(clicked ? Pressed : CapFill, new Pen(ButtonEdge, 0.2), knob, StickCap, StickCap);
        ctx.DrawEllipse(null, new Pen(CapRing, 0.44), knob, 4.4, 4.4);

        // the four directions: a quarter of the cap each, lit while pressed, outlined while chosen
        for (VitaControl direction = first; direction <= first + 3; direction++)
        {
            double angle = DirectionAngle(direction - first);
            bool lit = DirectionValue(direction - first, x, y) > 0;
            IBrush? outline = Outline(direction);
            if (lit || outline != null)
            {
                ctx.DrawGeometry(null, new Pen(outline ?? Pressed, 0.9) { LineCap = PenLineCap.Round }, Arc(knob, StickCap - 0.45, angle - 40, angle + 40));
            }

            Point tip = Polar(knob, 5.6, angle);
            Point baseLeft = Polar(knob, 4.9, angle - 7);
            Point baseRight = Polar(knob, 4.9, angle + 7);
            ctx.DrawGeometry(lit ? Brushes.White : Symbol, null, Polygon([tip, baseLeft, baseRight]));
        }

        // deadzone and the raw position (before the deadzone)
        if (deadzone > 0)
        {
            double radius = Math.Max(0.4, deadzone * StickTravel);
            ctx.DrawEllipse(DeadzoneFill, new Pen(DeadzoneEdge, 0.2) { DashStyle = new DashStyle([3, 3], 0) }, center, radius, radius);
        }

        var rawPoint = new Point(center.X + Math.Clamp(raw.X, -1, 1) * StickTravel, center.Y + Math.Clamp(raw.Y, -1, 1) * StickTravel);
        ctx.DrawEllipse(null, new Pen(Listening, 0.3), rawPoint, 0.9, 0.9);
        if (moved)
        {
            ctx.DrawLine(new Pen(Pressed, 0.4), center, knob);
        }

        if (_psTv)
        {
            IBrush? clickOutline = Outline(click);
            ctx.DrawEllipse(clicked ? Pressed : CapFill, clickOutline != null ? new Pen(clickOutline, 0.7) : new Pen(ButtonEdge, 0.2), knob, StickClick, StickClick);
            Label(ctx, left ? "L3" : "R3", knob, 2.0, Symbol, bold: true);
        }

        // the Vita's byte values under the stick
        Label(ctx, valueX.ToString(CultureInfo.InvariantCulture) + ", " + valueY.ToString(CultureInfo.InvariantCulture),
            new Point(center.X, center.Y + StickWell + 1.6), 1.9, Faint, bold: false);
    }

    /// <summary>Screen angle (degrees, 0 = right, clockwise) of a stick direction: up, down, left, right.</summary>
    static double DirectionAngle(int direction) => direction switch
    {
        0 => -90,
        1 => 90,
        2 => 180,
        _ => 0,
    };

    static float DirectionValue(int direction, float x, float y) => direction switch
    {
        0 => -y,
        1 => y,
        2 => -x,
        _ => x,
    };

    static void DrawSpeaker(DrawingContext ctx, Point center)
    {
        foreach (var (dx, dy) in new[] { (-1.1, -2.0), (1.1, -2.0), (-2.2, 0.0), (0.0, 0.0), (2.2, 0.0), (-1.1, 2.0), (1.1, 2.0) })
        {
            ctx.DrawEllipse(Hole, null, new Point(center.X + dx, center.Y + dy), 0.55, 0.55);
        }
    }

    static void DrawTapPoint(DrawingContext ctx, Rect area, Point normalised, bool mirrored)
    {
        Point p = AreaPoint(area, normalised.X, normalised.Y, mirrored);
        var pen = new Pen(TapMark, 0.3) { DashStyle = new DashStyle([3, 2], 0) };
        ctx.DrawEllipse(null, pen, p, 2.2, 2.2);
        ctx.DrawLine(pen, new Point(p.X - 3.2, p.Y), new Point(p.X + 3.2, p.Y));
        ctx.DrawLine(pen, new Point(p.X, p.Y - 3.2), new Point(p.X, p.Y + 3.2));
    }

    static void DrawTouch(DrawingContext ctx, Rect area, float x, float y, bool mirrored)
    {
        Point p = AreaPoint(area, x, y, mirrored);
        ctx.DrawEllipse(TouchGlow, null, p, 3.6, 3.6);
        ctx.DrawEllipse(TouchDot, new Pen(Brushes.White, 0.3), p, 1.6, 1.6);
    }

    /// <summary>A normalised touch position inside an area; the rear pad is seen from the back, so its x runs the other way.</summary>
    static Point AreaPoint(Rect area, double x, double y, bool mirrored)
        => new(area.X + (mirrored ? 1 - x : x) * area.Width, area.Y + y * area.Height);

    static void Label(DrawingContext ctx, string text, Point center, double size, IBrush brush, bool bold)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold ? BoldFont : Font, size, brush);
        ctx.DrawText(formatted, new Point(center.X - formatted.Width / 2, center.Y - formatted.Height / 2));
    }

    // ------------------------------------------------------------------ shapes

    static double Mirror(double x, bool back) => back ? BodyWidth - x : x;

    static Rect MirroredRect(double from, double to, double y, double height, bool back)
    {
        double left = Math.Min(Mirror(from, back), Mirror(to, back));
        return new Rect(left, y, Math.Abs(to - from), height);
    }

    static Point[] MirrorPoints(Point[] points, bool right)
    {
        var result = new Point[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            result[i] = right ? new Point(BodyWidth - points[i].X, points[i].Y) : points[i];
        }

        return result;
    }

    /// <summary>The body's outline: the measured left edge top to bottom, then the right edge bottom to top.</summary>
    static Point[] OutlinePoints()
    {
        var left = new List<Point>();
        foreach (var (y, x) in Profile)
        {
            left.Add(new Point(x, y));
        }

        for (int i = Profile.Length - 2; i >= 0; i--)
        {
            left.Add(new Point(Profile[i].X, BodyHeight - Profile[i].Y));
        }

        var all = new List<Point>(left);
        for (int i = left.Count - 1; i >= 0; i--)
        {
            all.Add(new Point(BodyWidth - left[i].X, left[i].Y));
        }

        return all.ToArray();
    }

    /// <summary>A smooth closed curve through the points (Catmull-Rom as cubic Bezier curves).</summary>
    static StreamGeometry SmoothClosed(Point[] points)
    {
        var geometry = new StreamGeometry();
        int n = points.Length;
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(points[0], true);
            for (int i = 0; i < n; i++)
            {
                Point p0 = points[(i - 1 + n) % n], p1 = points[i], p2 = points[(i + 1) % n], p3 = points[(i + 2) % n];
                g.CubicBezierTo(new Point(p1.X + (p2.X - p0.X) / 6, p1.Y + (p2.Y - p0.Y) / 6),
                    new Point(p2.X - (p3.X - p1.X) / 6, p2.Y - (p3.Y - p1.Y) / 6), p2);
            }

            g.EndFigure(true);
        }

        return geometry;
    }

    /// <summary>A smooth curve through the points, closed by a straight line back to the first one.</summary>
    static StreamGeometry SmoothOpen(Point[] points)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(points[0], true);
            for (int i = 0; i < points.Length - 1; i++)
            {
                Point p0 = points[Math.Max(0, i - 1)], p1 = points[i], p2 = points[i + 1], p3 = points[Math.Min(points.Length - 1, i + 2)];
                g.CubicBezierTo(new Point(p1.X + (p2.X - p0.X) / 6, p1.Y + (p2.Y - p0.Y) / 6),
                    new Point(p2.X - (p3.X - p1.X) / 6, p2.Y - (p3.Y - p1.Y) / 6), p2);
            }

            g.EndFigure(true);
        }

        return geometry;
    }

    static StreamGeometry Polygon(Point[] points)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(points[0], true);
            for (int i = 1; i < points.Length; i++)
            {
                g.LineTo(points[i]);
            }

            g.EndFigure(true);
        }

        return geometry;
    }

    /// <summary>A rectangle with elliptic corners (the rear panel's corners are wider than tall).</summary>
    static StreamGeometry RoundRect(Rect r, double cornerX, double cornerY)
    {
        var geometry = new StreamGeometry();
        var radius = new Size(cornerX, cornerY);
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(new Point(r.X + cornerX, r.Y), true);
            g.LineTo(new Point(r.Right - cornerX, r.Y));
            g.ArcTo(new Point(r.Right, r.Y + cornerY), radius, 0, false, SweepDirection.Clockwise);
            g.LineTo(new Point(r.Right, r.Bottom - cornerY));
            g.ArcTo(new Point(r.Right - cornerX, r.Bottom), radius, 0, false, SweepDirection.Clockwise);
            g.LineTo(new Point(r.X + cornerX, r.Bottom));
            g.ArcTo(new Point(r.X, r.Bottom - cornerY), radius, 0, false, SweepDirection.Clockwise);
            g.LineTo(new Point(r.X, r.Y + cornerY));
            g.ArcTo(new Point(r.X + cornerX, r.Y), radius, 0, false, SweepDirection.Clockwise);
            g.EndFigure(true);
        }

        return geometry;
    }

    /// <summary>The rear panel's dot texture, as one geometry (drawn once per frame, not dot by dot).</summary>
    static StreamGeometry DotGrid(Rect area, double step, double radius)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext g = geometry.Open())
        {
            for (double y = area.Y + step / 2; y < area.Bottom; y += step)
            {
                for (double x = area.X + step / 2; x < area.Right; x += step)
                {
                    g.BeginFigure(new Point(x + radius, y), true);
                    g.ArcTo(new Point(x - radius, y), new Size(radius, radius), 0, false, SweepDirection.Clockwise);
                    g.ArcTo(new Point(x + radius, y), new Size(radius, radius), 0, false, SweepDirection.Clockwise);
                    g.EndFigure(true);
                }
            }
        }

        return geometry;
    }

    static StreamGeometry Arc(Point center, double radius, double fromDegrees, double toDegrees)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(Polar(center, radius, fromDegrees), false);
            g.ArcTo(Polar(center, radius, toDegrees), new Size(radius, radius), 0, false, SweepDirection.Clockwise);
            g.EndFigure(false);
        }

        return geometry;
    }

    static Point Polar(Point center, double radius, double degrees)
    {
        double radians = degrees * Math.PI / 180;
        return new Point(center.X + radius * Math.Cos(radians), center.Y + radius * Math.Sin(radians));
    }

    /// <summary>A finger grip on the back: a superellipse (n = 2.5) measured on the photo.</summary>
    static Point[] Superellipse(Point center)
    {
        var points = new Point[72];
        for (int i = 0; i < points.Length; i++)
        {
            double t = i * 2 * Math.PI / points.Length;
            double c = Math.Cos(t), s = Math.Sin(t);
            points[i] = new Point(center.X + GripHalfWidth * Math.Sign(c) * Math.Pow(Math.Abs(c), 2 / GripExponent),
                center.Y + GripHalfHeight * Math.Sign(s) * Math.Pow(Math.Abs(s), 2 / GripExponent));
        }

        return points;
    }

    static Point FacePosition(VitaControl c) => c switch
    {
        VitaControl.Triangle => new(FaceCenter.X, FaceCenter.Y - FaceOffset),
        VitaControl.Circle => new(FaceCenter.X + FaceOffset, FaceCenter.Y),
        VitaControl.Cross => new(FaceCenter.X, FaceCenter.Y + FaceOffset),
        _ => new(FaceCenter.X - FaceOffset, FaceCenter.Y),
    };

    // ------------------------------------------------------------------ hit testing (pure geometry, no platform)

    /// <summary>The control under a point of a face (design units = millimetres), with the normalised position for
    /// the touch areas (the rear pad's in the front's orientation, as the profile's touch point always was).</summary>
    public static (VitaControl Control, Point Normalised)? HitTest(Point p, VitaLayoutSide side, bool psTv)
    {
        bool back = side == VitaLayoutSide.Back;
        if (TopEdgeHit(p, back) is { } top)
        {
            return (top, default);
        }

        return back ? BackHit(p) : FrontHit(p, psTv);
    }

    static VitaControl? TopEdgeHit(Point p, bool back)
    {
        if (MirroredRect(TopLeftShoulder.From, TopLeftShoulder.To, TopEdgeY + 3, 9, back).Inflate(0.8).Contains(p))
        {
            return VitaControl.L;
        }

        if (MirroredRect(TopRightShoulder.From, TopRightShoulder.To, TopEdgeY + 3, 9, back).Inflate(0.8).Contains(p))
        {
            return VitaControl.R;
        }

        foreach (var (control, x, _) in TopButtons())
        {
            var area = new Rect(Mirror(x, back) - 4, TopEdgeY - 6.5, 8, TopEdgeThickness + 6.5);
            if (area.Contains(p))
            {
                return control;
            }
        }

        return null;
    }

    static (VitaControl, Point)? FrontHit(Point p, bool psTv)
    {
        foreach (VitaControl face in new[] { VitaControl.Triangle, VitaControl.Circle, VitaControl.Cross, VitaControl.Square })
        {
            if (InCircle(p, FacePosition(face), FaceRadius + 0.4))
            {
                return (face, default);
            }
        }

        double dx = p.X - DpadCenter.X, dy = p.Y - DpadCenter.Y;
        double along = Math.Max(Math.Abs(dx), Math.Abs(dy)), across = Math.Min(Math.Abs(dx), Math.Abs(dy));
        if (across <= DpadArmHalfWidth + 0.4 && along >= DpadArmInner && along <= DpadArmOuter + 0.4)
        {
            VitaControl arm = Math.Abs(dx) > Math.Abs(dy) ? (dx < 0 ? VitaControl.Left : VitaControl.Right) : (dy < 0 ? VitaControl.Up : VitaControl.Down);
            return (arm, default);
        }

        foreach (bool left in new[] { true, false })
        {
            Point center = left ? LeftStick : RightStick;
            if (!InCircle(p, center, StickWell))
            {
                continue;
            }

            if (psTv && InCircle(p, center, StickClick))
            {
                return (left ? VitaControl.L3 : VitaControl.R3, default);
            }

            // a quarter of the cap per direction
            double angle = Math.Atan2(p.Y - center.Y, p.X - center.X) * 180 / Math.PI;
            int direction = angle >= -135 && angle < -45 ? 0 : angle >= 45 && angle < 135 ? 1 : Math.Abs(angle) >= 135 ? 2 : 3;
            return ((left ? VitaControl.LStickUp : VitaControl.RStickUp) + direction, default);
        }

        if (InCircle(p, PsButton, PsRadius + 0.4))
        {
            return (VitaControl.PS, default);
        }

        if (InCircle(p, SelectButton, SmallRadius + 0.3))
        {
            return (VitaControl.Select, default);
        }

        if (InCircle(p, StartButton, SmallRadius + 0.3))
        {
            return (VitaControl.Start, default);
        }

        if (InPolygon(p, FrontShoulder) && InBody(p))
        {
            return (VitaControl.L, default);
        }

        if (InPolygon(p, MirrorPoints(FrontShoulder, true)) && InBody(p))
        {
            return (VitaControl.R, default);
        }

        if (Screen.Contains(p))
        {
            return (VitaControl.TouchFront, new Point((p.X - Screen.X) / Screen.Width, (p.Y - Screen.Y) / Screen.Height));
        }

        return null;
    }

    static (VitaControl, Point)? BackHit(Point p)
    {
        if (InPolygon(p, RearShoulder) && InBody(p))
        {
            return (VitaControl.R, default);
        }

        if (InPolygon(p, MirrorPoints(RearShoulder, true)) && InBody(p))
        {
            return (VitaControl.L, default);
        }

        if (InRoundRect(p, RearPad, RearPadCornerX, RearPadCornerY))
        {
            // seen from the back: the view's left is the console's right
            return (VitaControl.TouchBack, new Point(1 - (p.X - RearPad.X) / RearPad.Width, (p.Y - RearPad.Y) / RearPad.Height));
        }

        return null;
    }

    static bool InCircle(Point p, Point c, double r) => (p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y) <= r * r;

    static bool InPolygon(Point p, Point[] polygon)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
        {
            Point a = polygon[i], b = polygon[j];
            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    static readonly Point[] s_outline = OutlinePoints();

    static bool InBody(Point p) => InPolygon(p, s_outline);

    static bool InRoundRect(Point p, Rect r, double cornerX, double cornerY)
    {
        if (!r.Contains(p))
        {
            return false;
        }

        double cx = Math.Clamp(p.X, r.X + cornerX, r.Right - cornerX);
        double cy = Math.Clamp(p.Y, r.Y + cornerY, r.Bottom - cornerY);
        double nx = (p.X - cx) / cornerX, ny = (p.Y - cy) / cornerY;
        return nx * nx + ny * ny <= 1;
    }

    /// <summary>A point inside the control's clickable region on that face (design units), null when the face has
    /// none (the picture and the list choose the same controls from it).</summary>
    public static Point? RegionCenter(VitaControl c, VitaLayoutSide side, bool psTv)
    {
        bool back = side == VitaLayoutSide.Back;
        switch (c)
        {
            case VitaControl.L:
                return MirroredRect(TopLeftShoulder.From, TopLeftShoulder.To, TopEdgeY + 3, 9, back).Center;
            case VitaControl.R:
                return MirroredRect(TopRightShoulder.From, TopRightShoulder.To, TopEdgeY + 3, 9, back).Center;
            case VitaControl.Power or VitaControl.VolumeUp or VitaControl.VolumeDown:
                foreach (var (control, x, _) in TopButtons())
                {
                    if (control == c)
                    {
                        return new Point(Mirror(x, back), TopEdgeY + TopEdgeThickness / 2);
                    }
                }

                return null;
            case VitaControl.TouchBack:
                return back ? new Point(RearPad.Center.X, RearPad.Center.Y) : null;
        }

        if (back)
        {
            return null;
        }

        switch (c)
        {
            case VitaControl.Triangle or VitaControl.Circle or VitaControl.Cross or VitaControl.Square:
                return FacePosition(c);
            case VitaControl.Up or VitaControl.Down or VitaControl.Left or VitaControl.Right:
            {
                double angle = DirectionAngle(c - VitaControl.Up);
                return Polar(DpadCenter, 6, angle);
            }
            case >= VitaControl.LStickUp and <= VitaControl.LStickRight:
                return Polar(LeftStick, 4.8, DirectionAngle(c - VitaControl.LStickUp));
            case >= VitaControl.RStickUp and <= VitaControl.RStickRight:
                return Polar(RightStick, 4.8, DirectionAngle(c - VitaControl.RStickUp));
            case VitaControl.L3:
                return psTv ? LeftStick : null;
            case VitaControl.R3:
                return psTv ? RightStick : null;
            case VitaControl.PS:
                return PsButton;
            case VitaControl.Select:
                return SelectButton;
            case VitaControl.Start:
                return StartButton;
            case VitaControl.TouchFront:
                return Screen.Center;
            default:
                return null;
        }
    }

    /// <summary>The middle of a finger grip on the back view (design units); the grips lie on the touch pad.</summary>
    public static Point RearGripCenter(bool left) => left ? LeftGrip : RightGrip;

    /// <summary>The face a control is drawn on, null when it is not drawn (PS TV extras, motion, hotkeys); the top
    /// edge and the shoulders are on both (null too: the face shown stays).</summary>
    public static VitaLayoutSide? FaceOf(VitaControl c, bool psTv)
    {
        bool front = RegionCenter(c, VitaLayoutSide.Front, psTv) != null;
        bool back = RegionCenter(c, VitaLayoutSide.Back, psTv) != null;
        return front && !back ? VitaLayoutSide.Front : back && !front ? VitaLayoutSide.Back : null;
    }

    /// <summary>A click at a point of the picture (design units), as the pointer would.</summary>
    public void ClickAt(Point design, bool right = false)
    {
        if (HitTest(design, _side, _psTv) is { } h)
        {
            ControlClicked?.Invoke(h.Control, right, h.Normalised);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var (scale, offsetX, offsetY) = Fit();
        if (scale <= 0)
        {
            return;
        }

        Point position = e.GetPosition(this);
        var design = new Point((position.X - offsetX) / scale, (position.Y - offsetY) / scale);
        if (HitTest(design, _side, _psTv) is not { } hit)
        {
            return;
        }

        bool right = e.GetCurrentPoint(this).Properties.IsRightButtonPressed;
        ControlClicked?.Invoke(hit.Control, right, hit.Normalised);
        e.Handled = true;
    }
}
