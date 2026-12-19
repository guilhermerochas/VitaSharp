using System.Globalization;
using System.Text.RegularExpressions;
using VitaSharp.Core.Capture;

namespace VitaSharp.Tests;

/// <summary>What a step of the Content Manager's real run wants.</summary>
internal enum ContentManagerGoal
{
    /// <summary>The application's first page.</summary>
    Open,

    /// <summary>A PC connected by Wi-Fi.</summary>
    Connect,

    /// <summary>The test game copied to the PC.</summary>
    CopyToThePc,

    /// <summary>The test game copied back to the console.</summary>
    CopyToTheConsole,
}

/// <summary>What to do on a screen.</summary>
/// <param name="Screen">The screen's name, for the report.</param>
/// <param name="Commands">The commands of the navigation script (NavScript); none = wait.</param>
/// <param name="Failure">Whether the application says it cannot go on.</param>
internal sealed record ContentManagerMove(string Screen, IReadOnlyList<string> Commands, bool Failure = false);

/// <summary>
/// The way through the screens of the firmware's Content Manager (NPXS10026 3.74, in English) to a PC by Wi-Fi: from the
/// text read on a screen to the touches. The texts and the places are those of the application's pages
/// (host_select_plugin.rco and resource.rco). The reader misses the small labels and the bright buttons (no "OK", "PC" or
/// highlighted button was read in the 46 screens of the first run), so a known screen is touched by position when its
/// button is not read. An unknown screen is waited for: a button is pressed there only when it is the single one read.
/// </summary>
internal sealed partial class ContentManagerScreens(string pcName, string gameTitle, string pairingCode)
{
    private const double Height = 544;

    /// <summary>The buttons at the right and at the left of the bar under the pages of the pairing and of the lists.</summary>
    private static readonly (double X, double Y) s_next = (0.912, 0.941), s_back = (0.085, 0.941), s_copy = (0.884, 0.941);

    private static readonly string[] s_buttons = ["OK", "Close", "Next", "Start", "Continue", "Yes", "No", "Cancel", "Back", "Copy", "Overwrite"];

    private IReadOnlyList<ScreenTextLine> _lines = [];
    private ContentManagerGoal? _direction;
    private bool _typed, _addDevice;
    private int _connecting, _copyTouches, _afterTheCode;

    /// <summary>Whether a page of the connection to a PC was on the screen: a search made for a PS3 proves nothing.
    /// </summary>
    public bool PcChosen { get; private set; }

    /// <summary>Whether the last screen is the application's first page.</summary>
    public bool IsOpen { get; private set; }

    [GeneratedRegex(@"Could not |Cannot (register|add|save)|not enough free space|must connect the P\w+.* to the Internet|is read only|need a memory card|[Ll]ink (this|your|a) |is currently connected to another")]
    private static partial Regex Refused();

    [GeneratedRegex(@"\((Sun|Mon|Tues|Wednes|Thurs|Fri|Satur)day\)")]
    private static partial Regex LockScreenDate();

    [GeneratedRegex(@"Please wait|^Copying|^Registering|^Updating|(Minutes|Seconds) Left|Do not power off|\d ?%$")]
    private static partial Regex Busy();

    [GeneratedRegex(@"^[\d.,]+ ?[KMG]B$")]
    private static partial Regex FileSize();

    /// <summary>The next move on the screen with this text. <paramref name="searched"/>: the console already looked for a
    /// PC.</summary>
    public ContentManagerMove Next(IReadOnlyList<ScreenTextLine> lines, ContentManagerGoal goal, bool searched)
    {
        _lines = lines;
        bool pcPage = Has("device is registered") || Has("Content Manager Assistant") || Has("The PC and this system") || Has("Connect to a PC");
        PcChosen |= pcPage;
        IsOpen = Has("Manage Content on Memory");
        if (Has("number you entered is not correct"))
        {
            _typed = false;
            return Press("the number is not correct", "cross"); // its only button
        }

        if (lines.FirstOrDefault(line => Refused().IsMatch(line.Text)) is { } refused)
        {
            return new ContentManagerMove($"refused: {refused.Text}", [], true);
        }

        if (lines.Any(line => Busy().IsMatch(line.Text)))
        {
            // at the start the application looks for the last device, and there is none: its only button ends that
            bool lastDevice = goal is ContentManagerGoal.Open or ContentManagerGoal.Connect && !PcChosen && Has("Connecting");
            return lastDevice && ++_connecting > 1 ? Press("connecting to the last device", "Cancel", (0.5, 0.817)) : Wait("busy");
        }

        _connecting = 0;
        return Dialog() ?? Number() ?? (pcPage ? OfTheConnection() : null) ?? BeforeThePc() ?? Pairing(searched) ?? Copying(goal) ?? Unknown();
    }

    private ContentManagerMove? Dialog()
    {
        if (Has("Do you want to cancel"))
        {
            return Press("cancel?", "No", (0.34, 0.817));
        }

        if (Has("Do you want to") || (Has("already") && Has("overwrit")))
        {
            return Press("question", "Yes", (0.66, 0.817));
        }

        return Has("complete.") || Has("completed.") || Has("been copied") ? Press("complete", "cross") : null; // its only button
    }

    /// <summary>The pages of the connection to a PC. "No" is on the left and has the focus: a press of the cross goes to
    /// the page that installs the PC's program by USB.</summary>
    private ContentManagerMove OfTheConnection()
    {
        if (Has("device is registered"))
        {
            return Press("registered", "Next", s_next);
        }

        if (Has("already installed on the PC"))
        {
            return Press("is the PC's program installed?", "Yes", (0.674, 0.767));
        }

        bool byCable = Has("USB cable") || Has("complete the installation") || Has("Connect with PC");
        return byCable ? Press("the PC by USB", "Back", s_back) : Press("the PC's requirements", "Next", s_next);
    }

    private ContentManagerMove? BeforeThePc()
    {
        if (_lines.Any(line => LockScreenDate().IsMatch(line.Text)))
        {
            return new ContentManagerMove("lock screen", ["swipe 0.93 0.12 0.3 0.7 30"]);
        }

        if (IsOpen)
        {
            return Press("first page", "Copy Content", (0.5, 0.72));
        }

        if (Has("Select the device to connect"))
        {
            return Touch("select the device", (0.823, 0.68)); // the PC's small label is not read
        }

        if (Has("Select the method"))
        {
            return Press("select the method", "Wi-Fi", (0.823, 0.835));
        }

        return Has("Connect to a PS") || Has("your PS3") ? Press("the PS3's requirements", "Back", s_back) : null;
    }

    private ContentManagerMove? Pairing(bool searched)
    {
        if (!Has("Register Device") && !Has("Registered Devices") && !Has("Add Device"))
        {
            return null;
        }

        if (Line(pcName) is { } pc)
        {
            return Touch("the PC in the list", (pc.CenterX, pc.CenterY));
        }

        // the list: "Add Device", then the devices found, 70 pixels each
        _addDevice = !searched || !_addDevice;
        return _addDevice ? Press("add a device", "Add Device", (0.5, 0.24)) : Touch("the first device of the list", (0.5, 0.37));
    }

    /// <summary>The page of the pairing code: the box is under the text, and the shell's keyboard, when it is open, covers
    /// the lower part of the screen with "Register".</summary>
    private ContentManagerMove? Number()
    {
        if (!Has("Enter the number") && !Has("displayed on the device"))
        {
            return null;
        }

        Func<int, (double X, double Y)>? keys = Keys();
        if (_typed)
        {
            _typed = ++_afterTheCode < 6; // the code did not go in: again
            return keys != null && _afterTheCode % 2 == 1 ? Press("the keyboard over the page", "circle") : Press("the code is typed", "Register", s_next);
        }

        if (keys == null)
        {
            ScreenTextLine last = _lines.Where(line => line.Text.Contains("Enter the number", StringComparison.OrdinalIgnoreCase)
                || line.Text.Contains("you are connecting.", StringComparison.OrdinalIgnoreCase) || line.Text.StartsWith("connecting.", StringComparison.OrdinalIgnoreCase))
                .MaxBy(line => line.CenterY) ?? _lines[0];
            return Touch("the box of the code", (0.5, Math.Clamp(last.CenterY + (82 / Height), 0.6, 0.85)));
        }

        _typed = true;
        _afterTheCode = 0;
        return new ContentManagerMove("the code", [.. pairingCode.Select(digit => Tap(keys(digit - '0')))]);
    }

    /// <summary>Where each number key is, from those that were read: a row with all of them, or rows of three. Null with
    /// too few to tell, or with one out of its place.</summary>
    private Func<int, (double X, double Y)>? Keys()
    {
        var read = new Dictionary<int, (double X, double Y)>();
        foreach (ScreenTextLine line in _lines.Where(line => line.CenterY > 0.4))
        {
            // "1 2 3" read as one line: the keys are as far apart as the line's characters
            string text = line.Text.Trim();
            string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!parts.All(part => part.Length == 1 && char.IsAsciiDigit(part[0])))
            {
                continue;
            }

            for (int i = 0; i < parts.Length; i++)
            {
                double x = line.X + (parts.Length == 1 ? line.Width / 2.0 : line.Width * (i + 0.5) / parts.Length);
                read.TryAdd(parts[i][0] - '0', (x / line.FrameWidth, line.CenterY));
            }
        }

        read.Remove(0); // its place differs between keyboards, and the code has none
        bool oneRow = read.Count > 3 && read.Values.Max(key => key.Y) - read.Values.Min(key => key.Y) < 0.04;
        if (!oneRow && (read.Keys.DistinctBy(digit => (digit - 1) / 3).Count() < 2 || read.Keys.DistinctBy(digit => (digit - 1) % 3).Count() < 2))
        {
            return null;
        }

        return oneRow ? Fit(read, digit => digit - 1, _ => 0) : Fit(read, digit => (digit - 1) % 3, digit => (digit - 1) / 3);
    }

    private static Func<int, (double X, double Y)>? Fit(Dictionary<int, (double X, double Y)> read, Func<int, int> column, Func<int, int> row)
    {
        (double Start, double Step)? x = PlacesOf([.. read.Select(key => (column(key.Key), key.Value.X))]);
        (double Start, double Step)? y = PlacesOf([.. read.Select(key => (row(key.Key), key.Value.Y))]);
        return x is { } across && y is { } down
            ? digit => (across.Start + (across.Step * column(digit)), down.Start + (down.Step * row(digit)))
            : null;

        static (double Start, double Step)? PlacesOf((int At, double Place)[] points)
        {
            (int At, double Place) first = points.MinBy(point => point.At), last = points.MaxBy(point => point.At);
            double step = last.At == first.At ? 0 : (last.Place - first.Place) / (last.At - first.At);
            double start = first.Place - (step * first.At);
            return points.All(point => Math.Abs(start + (step * point.At) - point.Place) < 0.02) ? (start, step) : null;
        }
    }

    private ContentManagerMove? Copying(ContentManagerGoal goal)
    {
        bool copying = goal is ContentManagerGoal.CopyToThePc or ContentManagerGoal.CopyToTheConsole;
        bool connected = Has("Connected Device") || Has("Backup Utility") || Has("Delete Backup Files");
        bool categories = Has("Video") && (Has("Music") || Has("Photo"));
        (ScreenTextLine Line, int Row)? kind = KindOfApplication();
        ScreenTextLine? game = Line(gameTitle);
        ScreenTextLine? size = _lines.FirstOrDefault(line => FileSize().IsMatch(line.Text.Trim()));
        bool list = game != null || Has("Select All") || Has("Clear All") || size != null;
        if (!connected && !categories && kind == null && !list)
        {
            return null;
        }

        if (!copying)
        {
            return Wait("connected");
        }

        if (connected)
        {
            // each page starts 96 pixels down, with rows of 70: the device and its header, the header, from the PC, to the PC
            _direction = goal;
            _copyTouches = 0;
            return goal == ContentManagerGoal.CopyToThePc ? Touch("this system to the PC", (0.5, 0.756)) : Touch("the PC to this system", (0.5, 0.627));
        }

        if (_direction != goal)
        {
            return Press("a page of the other direction", "circle");
        }

        if (categories)
        {
            return Press("kinds of content", "Applications", (0.3, 0.272));
        }

        if (kind is { } found && (found.Row > 0 || !list))
        {
            return Touch("kinds of application", (0.4, found.Line.CenterY - (found.Row * 80 / Height)));
        }

        // a touch on the row marks it and another one unmarks it: after two touches on "Copy" the mark was not there
        if (_copyTouches % 3 == 0 && (game ?? size) is { } row)
        {
            _copyTouches++;
            return Touch("the test game", (0.4, row.CenterY));
        }

        _copyTouches++;
        return Press("copy", "Copy", s_copy);
    }

    /// <summary>A line of the list of the kinds of application and its row: PS Vita, PSP, PlayStation, PlayStation Mobile.
    /// </summary>
    private (ScreenTextLine Line, int Row)? KindOfApplication()
    {
        string[] starts = ["PS Vita", "PSP", "PlayStation"];
        for (int row = 0; row < starts.Length; row++)
        {
            foreach (ScreenTextLine line in _lines)
            {
                string text = line.Text.Trim();
                if (text.StartsWith(starts[row], StringComparison.OrdinalIgnoreCase) && text.Length <= 20)
                {
                    return (line, text.Contains("Mobile", StringComparison.OrdinalIgnoreCase) ? 3 : row);
                }
            }
        }

        return null;
    }

    private ContentManagerMove Unknown()
    {
        ScreenTextLine[] buttons = [.. _lines.Where(line => s_buttons.Contains(line.Text.Trim(), StringComparer.OrdinalIgnoreCase))];
        bool goesOn = buttons.Length == 1 && buttons[0].Text.Trim().ToUpperInvariant() is not ("CANCEL" or "BACK" or "NO");
        return goesOn ? Touch($"unknown, with the single button {buttons[0].Text.Trim()}", (buttons[0].CenterX, buttons[0].CenterY)) : Wait("unknown");
    }

    private bool Has(string text) => Line(text) != null;

    private ScreenTextLine? Line(string text) => _lines.FirstOrDefault(line => line.Text.Contains(text, StringComparison.OrdinalIgnoreCase));

    private static ContentManagerMove Wait(string screen) => new(screen, []);

    private static ContentManagerMove Press(string screen, string button) => new(screen, [$"press {button}"]);

    private static ContentManagerMove Touch(string screen, (double X, double Y) place) => new(screen, [Tap(place)]);

    /// <summary>Touches the button where its text was read, or in its place.</summary>
    private ContentManagerMove Press(string screen, string button, (double X, double Y) place)
    {
        ScreenTextLine? read = _lines.FirstOrDefault(line => line.Text.Trim().Equals(button, StringComparison.OrdinalIgnoreCase));
        return Touch(screen, read != null ? (read.CenterX, read.CenterY) : place);
    }

    private static string Tap((double X, double Y) place) => string.Create(CultureInfo.InvariantCulture, $"tap {place.X:0.000} {place.Y:0.000}");
}
