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

    /// <summary>A system backup made on the PC.</summary>
    BackUp,

    /// <summary>The backup of the PC deleted by the console.</summary>
    DeleteBackup,

    /// <summary>The backup found in the list of the PC's and restored.</summary>
    RestoreBackup,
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

    /// <summary>The keys under the numbers of the shell's keyboard: the one that erases and the one that ends.</summary>
    private static readonly (double X, double Y) s_erase = (0.745, 0.934), s_enter = (0.908, 0.934);

    private static readonly string[] s_buttons = ["OK", "Close", "Next", "Start", "Continue", "Yes", "No", "Cancel", "Back", "Copy", "Overwrite"];

    private IReadOnlyList<ScreenTextLine> _lines = [];
    private ContentManagerGoal? _direction;
    private bool _typed, _addDevice;
    private int _connecting, _copyTouches, _afterTheCode, _backupTouches, _scrolls;

    /// <summary>Whether a page of the connection to a PC was on the screen: a search made for a PS3 proves nothing.
    /// </summary>
    public bool PcChosen { get; private set; }

    /// <summary>Whether the last screen is the application's first page.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>Whether the last screen is the list of the PC's backups to restore, with one in it.</summary>
    public bool BackupListed { get; private set; }

    /// <summary>Whether the application said that the restoration ended. A console then restarts.</summary>
    public bool Restored { get; private set; }

    [GeneratedRegex(@"Could not |Cannot (register|add|save(?! any more backup))|not enough free space|must connect the P\w+.* to the Internet|is read only|need a memory card|[Ll]ink (this|your|a) |is currently connected to another")]
    private static partial Regex Refused();

    [GeneratedRegex(@"\((Sun|Mon|Tues|Wednes|Thurs|Fri|Satur)day\)")]
    private static partial Regex LockScreenDate();

    [GeneratedRegex(@"Please wait|^Copying|^Registering|^Updating|^Backing up|^Restoring|(Minutes|Seconds) Left|Do not power off|\d ?%$")]
    private static partial Regex Busy();

    [GeneratedRegex(@"^[\d.,]+ ?[KMG]B$")]
    private static partial Regex FileSize();

    /// <summary>A backup's row: its name ("202612192317-01": the list to restore has only that and the date), or its size. The reader of the screen may put a space between the digits.</summary>
    [GeneratedRegex(@"^(\d ?){12}-\d|\d ?[KMG]B\b")]
    private static partial Regex BackupRow();

    /// <summary>The next move on the screen with this text. <paramref name="searched"/>: the console already looked for a
    /// PC.</summary>
    public ContentManagerMove Next(IReadOnlyList<ScreenTextLine> lines, ContentManagerGoal goal, bool searched)
    {
        _lines = lines;
        bool pcPage = Has("device is registered") || Has("Content Manager Assistant") || Has("The PC and this system") || Has("Connect to a PC");
        PcChosen |= pcPage;
        IsOpen = Has("Manage Content on Memory");
        BackupListed = Has("Choose the backup file") && lines.Any(line => BackupRow().IsMatch(line.Text));
        Restored |= Has("Restoration complete") || Has("system was restored from the backup") || Has("This system will restart");
        if (Has("number you entered is not correct"))
        {
            _typed = false;
            return Press("the number is not correct", "cross"); // its only button
        }

        if (lines.FirstOrDefault(line => Refused().IsMatch(line.Text)) is { } refused)
        {
            return new ContentManagerMove($"refused: {refused.Text}", [], true);
        }

        // the question before a restoration also says not to power off
        if (!Has("Do you want to") && lines.Any(line => Busy().IsMatch(line.Text)))
        {
            // at the start the application looks for the last device, and there is none: its only button ends that
            bool lastDevice = goal is ContentManagerGoal.Open or ContentManagerGoal.Connect && !PcChosen && Has("Connecting");
            return lastDevice && ++_connecting > 1 ? Press("connecting to the last device", "Cancel", (0.5, 0.817)) : Wait("busy");
        }

        _connecting = 0;
        return Dialog() ?? Number() ?? (pcPage ? OfTheConnection() : null) ?? BeforeThePc() ?? Pairing(searched) ?? Backup(goal) ?? Copying(goal) ?? Unknown();
    }

    private ContentManagerMove? Dialog()
    {
        if (Has("Do you want to cancel"))
        {
            return Press("cancel?", "No", (0.34, 0.817));
        }

        if (Has("back up the data saved"))
        {
            return null; // a page with a name to type and not a question: its button is at the bottom (Backup)
        }

        if (Has("overwrite this application"))
        {
            return Press("overwrite the application?", "Overwrite", (0.733, 0.716)); // over "Do Not Copy", which has the place of the other questions' yes
        }

        if (Has("restore the backup file?") && !Has("Yes"))
        {
            return Touch("restore?", s_copy); // a page: "Restore" is its title too
        }

        if (Has("Do you want to") || (Has("already") && Has("overwrit")))
        {
            return Press("question", "Yes", (0.66, 0.817));
        }

        if (Has("content items will be copied to") || Has("selected backup files will be deleted") || Has("There is trophy information") || Has("Trophy information cannot be backed up"))
        {
            return Press("notice", "OK", (0.66, 0.817));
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

        // the open keyboard moves the text to the top of the screen; the reader does not see its keys of one number
        bool keyboard = _lines.Any(line => line.Text.Contains("Enter the number", StringComparison.OrdinalIgnoreCase) && line.CenterY < 0.3);
        Func<int, (double X, double Y)>? keys = keyboard ? ScreenNumberKeys.OfTheShell : ScreenNumberKeys.Find(_lines);
        if (!_typed && _lines.Any(line => line.Text.Replace(" ", "", StringComparison.Ordinal) == pairingCode))
        {
            _typed = true; // --ime-text answered the keyboard
            _afterTheCode = 0;
        }

        _typed = _typed && !_lines.Any(line => IsAnotherCode(line.Text)); // a key was lost: the box and the keyboard again
        if (_typed)
        {
            _typed = ++_afterTheCode < 6; // the code did not go in: again
            if (keyboard)
            {
                return Touch("the keyboard with the code", s_enter);
            }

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
        bool written = keyboard && _lines.Any(line => line.Text.Length > 0 && line.Text.All(letter => char.IsAsciiDigit(letter) || letter == ' '));
        IEnumerable<string> erase = Enumerable.Repeat(Tap(s_erase), written ? pairingCode.Length : 0);
        return new ContentManagerMove("the code", [.. erase, .. pairingCode.Select(digit => Tap(keys(digit - '0')))]);
    }

    /// <summary>A number in the box that is not the code. The reader may take the box's cursor for one more digit.</summary>
    private bool IsAnotherCode(string text)
    {
        string number = text.Replace(" ", "", StringComparison.Ordinal);
        return number.Length > pairingCode.Length / 2 && number.All(char.IsAsciiDigit)
            && number != pairingCode && number[..^1] != pairingCode;
    }

    /// <summary>The Backup Utility: its three rows are the last ones of the connected device's page, under the screen until
    /// the page is scrolled.</summary>
    private ContentManagerMove? Backup(ContentManagerGoal goal)
    {
        if (goal is not (ContentManagerGoal.BackUp or ContentManagerGoal.DeleteBackup or ContentManagerGoal.RestoreBackup))
        {
            return null;
        }

        // the keyboard of the page's name covers its button
        if (Has("Free Space on Device") && !Has("back up the data saved"))
        {
            return Press("the keyboard over the backup's page", "circle");
        }

        if (Has("Backs up the data saved") || Has("back up the data saved"))
        {
            return goal == ContentManagerGoal.BackUp ? Touch("back up", s_copy) : Press("back up, not wanted now", "circle");
        }

        if (Has("There are no backup files"))
        {
            return Press("no backups", "circle");
        }

        ScreenTextLine? row = _lines.FirstOrDefault(line => BackupRow().IsMatch(line.Text));
        if (Has("Choose the backup file"))
        {
            if (goal != ContentManagerGoal.RestoreBackup)
            {
                return Press("the backups to restore, not wanted now", "circle");
            }

            // the touch marks the row, and only then the button at the bottom goes on
            if (row != null && _backupTouches++ % 3 == 0)
            {
                return Touch("the backup to restore", (0.4, row.CenterY));
            }

            return row == null ? Wait("the backups to restore") : Press("restore the backup", "Next", s_copy);
        }

        // the row of this name and not the title of its page
        ScreenTextLine? lastRow = _lines.FirstOrDefault(line => line.CenterY > 0.2 && line.Text.Contains("Delete Backup Files", StringComparison.OrdinalIgnoreCase));
        if (lastRow != null || Has("Connected Device") || Has("Backup Utility"))
        {
            _backupTouches = 0;
            if (lastRow == null && ++_scrolls % 2 == 1)
            {
                return new ContentManagerMove("connected, at the top", ["swipe 0.5 0.8 0.5 0.2 30"]);
            }

            int rowsAbove = goal switch
            {
                ContentManagerGoal.BackUp => 2,
                ContentManagerGoal.RestoreBackup => 1,
                _ => 0,
            };
            double last = lastRow?.CenterY ?? (477 / Height); // its place at the end of the page
            return Touch("the Backup Utility", (0.5, last - (rowsAbove * 70 / Height)));
        }

        if (row != null || Has("Delete Backup Files"))
        {
            if (goal != ContentManagerGoal.DeleteBackup)
            {
                return Press("the backups to delete, not wanted now", "circle");
            }

            // as with the games: the box is marked once, as another touch unmarks it
            if (row != null && _backupTouches++ % 3 == 0)
            {
                return Touch("the backup to delete", (0.065, row.CenterY));
            }

            return row == null ? Wait("the backups to delete") : Press("delete the backup", "Delete", s_copy);
        }

        return Has("Video") && (Has("Music") || Has("Photo")) ? Press("kinds of content, not wanted now", "circle") : null;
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
