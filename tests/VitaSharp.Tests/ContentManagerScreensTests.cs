using VitaSharp.Core.Capture;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The navigation of the Content Manager's real run without the emulator: each screen is the text the reader gave, or
/// would give, with its place. The first ones are from the saved screens of the run of 19/12/2026, with what the reader
/// missed missing; the ones after the PC's requirements have the texts and the places of the application's own pages.
/// </summary>
public sealed class ContentManagerScreensTests
{
    private const string Game = "VitaSharp Test", Pc = "Scripted PC", Code = "12345678";

    private static readonly (string, double, double) s_back = ("Back", 0.085, 0.940), s_enter = ("Enter the number that is displayed on the device you are connecting.", 0.45, 0.60);

    private readonly ContentManagerScreens _way = new(Pc, Game, Code);

    private ContentManagerMove Next(ContentManagerGoal goal, bool searched, params (string Text, double X, double Y)[] screen) =>
        _way.Next([.. screen.Select(line => Line(line.Text, line.X, line.Y))], goal, searched);

    private string Move(ContentManagerGoal goal, params (string Text, double X, double Y)[] screen) => string.Join('\n', Next(goal, true, screen).Commands);

    private static ScreenTextLine Line(string text, double x, double y) =>
        new(text, (int)Math.Round(x * 960) - 10, (int)Math.Round(y * 544) - 10, 20, 20) { FrameWidth = 960, FrameHeight = 544 };

    /// <summary>The question of the run of 19/12/2026 23:38: its buttons are one over the other, with "Do Not Copy" below.</summary>
    [Fact]
    public void AnApplicationTheConsoleHasIsOverwritten()
    {
        (string, double, double)[] question = [(Game, 0.31, 0.178), ("Do you want to overwrite this application and all of its", 0.465, 0.479), ("related data?", 0.2, 0.553), ("Do Not Copy", 0.732, 0.846)];
        AssertTap(0.733, 0.716, Move(ContentManagerGoal.CopyToTheConsole, question));
        AssertTap(0.73, 0.72, Move(ContentManagerGoal.CopyToTheConsole, [.. question, ("Overwrite", 0.73, 0.72)]));
    }

    /// <summary>The list of the run of 19/12/2026 23:18: the row has the backup's name and its date, and no size. In the run
    /// of 20/12/2026 0:06 the name was read with a space.</summary>
    [Theory]
    [InlineData("202612192317-01")]
    [InlineData("20261 2200004-01")]
    public void TheListToRestoreHasNoSizes(string name)
    {
        (string, double, double)[] list = [("11:18", 0.872, 0.029), ("Restore", 0.5, 0.117), ("Choose the backup file to restore.", 0.32, 0.248), ("2026/1 2/1 9", 0.766, 0.355),
            (name, 0.303, 0.378), ("11:18 PM", 0.778, 0.402), ("Cancel", 0.116, 0.941)];
        AssertTap(0.4, 0.378, Move(ContentManagerGoal.RestoreBackup, list));
        Assert.True(_way.BackupListed);
        Assert.Equal("tap 0.884 0.941", Move(ContentManagerGoal.RestoreBackup, list));
        Assert.Equal("press circle", Move(ContentManagerGoal.DeleteBackup, list));
    }

    /// <summary>The Content Manager asks the PC for a copied application's name with a path: without an answer the list says
    /// "Corrupt File" and the application cannot be marked.</summary>
    [Fact]
    public void ThePcFindsAnObjectByItsPathAndNothingOutsideTheFolder()
    {
        string root = Path.Combine(Path.GetTempPath(), "vitasharp-library-" + Guid.NewGuid().ToString("N"));
        string description = Path.Combine(root, "APP", "TEST00001", "sce_sys", "param.sfo");
        Directory.CreateDirectory(Path.GetDirectoryName(description)!);
        try
        {
            File.WriteAllText(description, "sfo");
            File.WriteAllText(Path.Combine(root, "outside"), "x");
            var library = new ContentManagerLibrary(root);
            const uint applications = ContentManagerLibrary.Applications;

            Assert.Equal(description, library.Find(applications, "TEST00001/sce_sys/param.sfo"));
            Assert.Equal(Path.Combine(root, "APP", "TEST00001"), library.Find(applications, "TEST00001"));
            Assert.Null(library.Find(applications, "TEST00001/sce_sys/icon0.png"));
            Assert.Null(library.Find(0x7FFF, "TEST00001"));
            Assert.All(["", "../outside", "TEST00001/../../outside", "/outside", "..\\outside", "C:/outside"],
                name => Assert.Null(library.Find(applications, name)));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void TheWayToTheFirstPageWaitsAndOpensTheLock()
    {
        Assert.Empty(Move(ContentManagerGoal.Open));
        Assert.Empty(Move(ContentManagerGoal.Open, ("Updating database...", 0.449, 0.318), ("Do not power off the system.", 0.499, 0.392)));
        Assert.StartsWith("swipe", Move(ContentManagerGoal.Open, ("7:00", 0.872, 0.029), ("December 19 (Saturday)", 0.260, 0.691)), StringComparison.Ordinal);
        Assert.False(_way.IsOpen);
        Assert.Equal("tap 0.381 0.642", Move(ContentManagerGoal.Connect, ("Manage Content on Memory Card", 0.527, 0.256), ("Copy Content", 0.381, 0.642)));
        Assert.True(_way.IsOpen);
    }

    [Fact]
    public void ThePcIsTakenWhenItsLabelIsNotRead()
    {
        Assert.Equal("tap 0.823 0.680", Move(ContentManagerGoal.Connect,
            ("7:00", 0.872, 0.029), ("Select the device to connect to.", 0.282, 0.300), ("PSY S stem", 0.822, 0.545), ("Online Storage", 0.823, 0.917)));
        Assert.Equal("tap 0.823 0.835", Move(ContentManagerGoal.Connect, ("Select the method for connecting to the", 0.334, 0.304), ("USB Cable", 0.822, 0.669)));
    }

    [Fact]
    public void ThePs3sPageIsLeftAndProvesNothing()
    {
        Assert.Equal("tap 0.085 0.941", Move(ContentManagerGoal.Connect, ("Connect to a PS3TM System", 0.499, 0.125),
            ("The PS3TM system and this system must be connected to the", 0.464, 0.539), ("Back", 0.085, 0.941)));
        Assert.False(_way.PcChosen);
    }

    [Fact]
    public void OnlyTheSecondLookEndsTheConnectionToTheLastDevice()
    {
        (string, double, double)[] screen = [("Connecting...", 0.499, 0.412), ("Please wait.", 0.489, 0.481), ("Cancel", 0.498, 0.817)];
        Assert.Empty(Move(ContentManagerGoal.Connect, screen));
        Assert.StartsWith("tap ", Move(ContentManagerGoal.Connect, screen), StringComparison.Ordinal);
        Assert.NotEmpty(Move(ContentManagerGoal.Connect, ("Connect to a PC", 0.5, 0.125), s_back));
        Assert.True(_way.PcChosen);
        Assert.Empty(Move(ContentManagerGoal.Connect, screen));
        Assert.Empty(Move(ContentManagerGoal.Connect, screen)); // the PC's own connection is not cancelled
    }

    [Fact]
    public void ThePcsPagesAreAnsweredWithTheirButtonsUnread()
    {
        Assert.Equal("tap 0.674 0.767", Move(ContentManagerGoal.Connect, ("Connect to a PC", 0.5, 0.125),
            ("Is Content Manager Assistant already installed on the PC you want", 0.47, 0.26), ("No", 0.326, 0.767), s_back)); // a press of the cross takes "No"
        Assert.Equal("tap 0.912 0.941", Move(ContentManagerGoal.Connect, ("Connect to a PC", 0.5, 0.125),
            ("The PC and this system must be connected to the same local network.", 0.45, 0.3), s_back));
        Assert.Equal("tap 0.912 0.941", Move(ContentManagerGoal.Connect, ("The device is registered.", 0.5, 0.5)));
    }

    [Fact]
    public void ThePcIsTakenFromTheListByNameOrByItsRow()
    {
        (string, double, double) title = ("Register Device", 0.500, 0.125), add = ("Add Device", 0.233, 0.239);
        Assert.Empty(Move(ContentManagerGoal.Connect, title, add, ("Please wait...", 0.499, 0.501)));
        Assert.Equal("tap 0.233 0.239", Assert.Single(Next(ContentManagerGoal.Connect, false, title, add).Commands));
        Assert.Equal("tap 0.500 0.370", Move(ContentManagerGoal.Connect, title, add));
        Assert.StartsWith("tap 0.233 ", Move(ContentManagerGoal.Connect, title, add), StringComparison.Ordinal);
        Assert.Equal("tap 0.250 0.369", Move(ContentManagerGoal.Connect, title, add, (Pc, 0.25, 0.369)));
    }

    [Fact]
    public void TheCodeIsTypedOnKeysThatWereNotAllRead()
    {
        Assert.Equal("tap 0.500 0.750", Move(ContentManagerGoal.Connect, ("Connect to a PC", 0.5, 0.125), s_enter)); // its box, under the text
        string[] taps = [.. Next(ContentManagerGoal.Connect, true, s_enter, ("1", 0.4, 0.6), ("5", 0.5, 0.7), ("9", 0.6, 0.8)).Commands];
        Assert.Equal(Code.Length, taps.Length);
        AssertTap(0.4, 0.6, taps[0]);
        AssertTap(0.6, 0.6, taps[2]);
        AssertTap(0.4, 0.7, taps[3]);
        AssertTap(0.5, 0.8, taps[7]);
        Assert.Equal("press circle", Move(ContentManagerGoal.Connect, s_enter, ("1", 0.4, 0.6), ("5", 0.5, 0.7)));
        Assert.Equal("tap 0.912 0.941", Move(ContentManagerGoal.Connect, s_enter));
    }

    [Fact]
    public void TheCodeIsTypedOnARowOfKeysAndNotOnAGuess()
    {
        string[] taps = [.. Next(ContentManagerGoal.Connect, true, s_enter, ("1", 0.1, 0.7), ("2", 0.2, 0.7), ("5", 0.5, 0.7), ("8", 0.8, 0.7)).Commands];
        AssertTap(0.3, 0.7, taps[2]);
        AssertTap(0.7, 0.7, taps[6]);

        var other = new ContentManagerScreens(Pc, Game, Code);
        ScreenTextLine enter = Line(s_enter.Item1, s_enter.Item2, s_enter.Item3);
        Assert.Single(other.Next([enter, Line("1", 0.4, 0.6), Line("2", 0.5, 0.6), Line("3", 0.6, 0.6)], ContentManagerGoal.Connect, true).Commands);
        Assert.Single(other.Next([enter, Line("1", 0.4, 0.6), Line("5", 0.5, 0.7), Line("9", 0.9, 0.8)], ContentManagerGoal.Connect, true).Commands);
    }

    /// <summary>A slow computer lost the touch on a key: "Register" stays off, and the code is typed again.</summary>
    [Fact]
    public void ACodeWithoutOneOfItsKeysIsTypedAgain()
    {
        (string, double, double) top = ("Enter the number that is displayed on the device you are", 0.444, 0.143);
        Assert.Equal(Code.Length, Next(ContentManagerGoal.Connect, true, top).Commands.Count);
        Assert.Equal("tap 0.908 0.934", Move(ContentManagerGoal.Connect, top, (Code + "1", 0.5, 0.351))); // its cursor was read as a digit

        Assert.Equal("the box of the code", Next(ContentManagerGoal.Connect, true, s_enter, ("1234678", 0.5, 0.806)).Screen);
        Assert.Equal(Code.Length * 2, Next(ContentManagerGoal.Connect, true, top, ("1234678", 0.5, 0.351)).Commands.Count);
        Assert.Equal("tap 0.908 0.934", Move(ContentManagerGoal.Connect, top, (Code, 0.5, 0.351)));
        AssertTap(0.912, 0.941, Move(ContentManagerGoal.Connect, s_enter, (Code, 0.5, 0.806), ("Register", 0.912, 0.941)));
    }

    /// <summary>The open keyboard of the shell, as the reader of the screen gives it: the text at the top and no key.</summary>
    [Fact]
    public void TheCodeIsTypedOnTheShellsKeyboardWithNoKeyRead()
    {
        (string, double, double) top = ("Enter the number that is displayed on the device you are", 0.444, 0.143), rest = ("connecting.", 0.145, 0.202);
        string[] taps = [.. Next(ContentManagerGoal.Connect, true, top, rest).Commands];
        Assert.Equal(Code.Length, taps.Length);
        AssertTap(0.173, 0.613, taps[0]);
        AssertTap(0.827, 0.613, taps[2]);
        AssertTap(0.5, 0.827, taps[7]);
        Assert.Equal("tap 0.908 0.934", Move(ContentManagerGoal.Connect, top, rest, (Code, 0.5, 0.351)));
        AssertTap(0.912, 0.941, Move(ContentManagerGoal.Connect, s_enter, ("Register", 0.912, 0.941)));

        // another number is in the box: it is erased first
        var other = new ContentManagerScreens(Pc, Game, Code);
        string[] again = [.. other.Next([Line(top.Item1, top.Item2, top.Item3), Line("22222222", 0.5, 0.351)], ContentManagerGoal.Connect, true).Commands];
        Assert.Equal(Code.Length * 2, again.Length);
        AssertTap(0.745, 0.934, again[0]);
        AssertTap(0.745, 0.934, again[7]);
        AssertTap(0.173, 0.613, again[8]);
    }

    private static void AssertTap(double x, double y, string command)
    {
        string[] parts = command.Split(' ');
        Assert.Equal("tap", parts[0]);
        Assert.InRange(double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture), x - 0.005, x + 0.005);
        Assert.InRange(double.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture), y - 0.005, y + 0.005);
    }

    /// <summary>The question over the list of games, as the reader gave it in a real run: its "OK" is not read, and the
    /// buttons of the list behind it are.</summary>
    [Fact]
    public void TheCopyIsConfirmedWithItsButtonUnread()
    {
        (string, double, double)[] question = [("The selected content items will be copied to the", 0.5, 0.404), ("Cancel", 0.316, 0.818), ("Cancel", 0.116, 0.941),
            ("Clear All", 0.428, 0.941), ("Copy", 0.884, 0.941), ("Delete", 0.66, 0.941)];

        Assert.Equal("tap 0.660 0.817", Move(ContentManagerGoal.CopyToThePc, question));
        Assert.Equal("tap 0.660 0.817", Move(ContentManagerGoal.CopyToTheConsole, question));
    }

    [Fact]
    public void TheCopyMarksTheGameOnceAndGoesBackForTheOtherDirection()
    {
        (string, double, double)[] connected = [("Connected Device", 0.2, 0.24), (Pc, 0.4, 0.37), ("Copy Content", 0.2, 0.5), ("Backup Utility", 0.2, 0.885)];
        (string, double, double)[] kinds = [("Applications", 0.35, 0.272), ("Video", 0.3, 0.463), ("Photo", 0.3, 0.84)];
        (string, double, double)[] applications = [("PSPTM/Other", 0.3, 0.4)];
        (string, double, double)[] games = [("PS Vita", 0.5, 0.125), (Game, 0.3, 0.3), ("12.3 MB", 0.8, 0.3)];

        Assert.Equal("tap 0.500 0.756", Move(ContentManagerGoal.CopyToThePc, connected));
        Assert.Equal("tap 0.350 0.272", Move(ContentManagerGoal.CopyToThePc, kinds));
        Assert.StartsWith("tap 0.400 0.25", Move(ContentManagerGoal.CopyToThePc, applications), StringComparison.Ordinal); // the row over PSP
        Assert.StartsWith("tap 0.400 0.3", Move(ContentManagerGoal.CopyToThePc, games), StringComparison.Ordinal);
        Assert.Equal("tap 0.884 0.941", Move(ContentManagerGoal.CopyToThePc, games)); // not the game again: that unmarks it

        Assert.Equal("press circle", Move(ContentManagerGoal.CopyToTheConsole, games));
        Assert.Equal("press circle", Move(ContentManagerGoal.CopyToTheConsole, kinds));
        Assert.Equal("tap 0.500 0.627", Move(ContentManagerGoal.CopyToTheConsole, connected));
        Assert.Equal("tap 0.350 0.272", Move(ContentManagerGoal.CopyToTheConsole, kinds));
        Assert.StartsWith("tap 0.400 0.3", Move(ContentManagerGoal.CopyToTheConsole, games), StringComparison.Ordinal);
    }

    /// <summary>The texts and the places of the application's pages (resource.rco): not yet seen in a run.</summary>
    [Fact]
    public void TheBackupUtilityIsUnderTheScreenUntilItIsScrolled()
    {
        (string, double, double)[] top = [("Connected Device", 0.2, 0.24), (Pc, 0.4, 0.37), ("Copy Content", 0.2, 0.5), ("Backup Utility", 0.2, 0.885)];
        (string, double, double)[] end = [("Backup Utility", 0.2, 0.5), ("Back Up", 0.2, 0.619), ("Restore", 0.2, 0.748), ("Delete Backup Files", 0.25, 0.877)];
        Assert.StartsWith("swipe", Move(ContentManagerGoal.BackUp, top), StringComparison.Ordinal);
        AssertTap(0.5, 0.619, Move(ContentManagerGoal.BackUp, end));
        AssertTap(0.5, 0.748, Move(ContentManagerGoal.RestoreBackup, end));
        AssertTap(0.5, 0.877, Move(ContentManagerGoal.DeleteBackup, end));
        AssertTap(0.5, 0.748, Move(ContentManagerGoal.RestoreBackup, ("Backup Utility", 0.2, 0.5))); // scrolled, and the rows not read
    }

    [Fact]
    public void ABackupIsMadeAndItsEndIsAccepted()
    {
        (string, double, double) page = ("Backs up the data saved on the memory card and in the system storage of this", 0.5, 0.3);
        Assert.Equal("tap 0.884 0.941", Move(ContentManagerGoal.BackUp, page));
        Assert.Equal("tap 0.660 0.817", Move(ContentManagerGoal.BackUp, ("Do you want to back up the data to the connected device?", 0.5, 0.4)));
        Assert.Equal("tap 0.660 0.817", Move(ContentManagerGoal.BackUp, ("Trophy information cannot be backed up.", 0.5, 0.4)));
        (string, double, double)[] wrapped = [("There is trophy information that has not been saved on the", 0.5, 0.3), ("server. Trophy information cannot be", 0.5, 0.36), ("backed up.", 0.3, 0.42)];
        Assert.Equal("tap 0.660 0.817", Move(ContentManagerGoal.BackUp, wrapped));
        Assert.Empty(Move(ContentManagerGoal.BackUp, ("Backing up...", 0.5, 0.3), ("Do not power off the system or remove the memory card", 0.5, 0.4)));
        ContentManagerMove full = Next(ContentManagerGoal.BackUp, true, ("Cannot save any more backup files.", 0.5, 0.3), ("Do you want to continue?", 0.5, 0.5));
        Assert.False(full.Failure);
        Assert.Equal("tap 0.660 0.817", Assert.Single(full.Commands));
        Assert.Equal("press cross", Move(ContentManagerGoal.BackUp, ("Backup complete.", 0.5, 0.4)));
        Assert.True(Next(ContentManagerGoal.BackUp, true, ("Could not back up the data.", 0.5, 0.4)).Failure);
        Assert.Equal("press circle", Move(ContentManagerGoal.DeleteBackup, page));
    }

    /// <summary>The page of a real run: it asks "Do you want to back up the data saved ..." and has a name to type where a
    /// question has its button. The touch there opened the keyboard, over and over.</summary>
    [Fact]
    public void TheBackupsPageIsNotAQuestion()
    {
        (string, double, double)[] page = [("Back Up", 0.5, 0.117), ("Do you want to back up the data saved on the memory card", 0.494, 0.25), ("and in the system storage of this system to the connected", 0.48, 0.32),
            ("File Size", 0.15, 0.607), ("95 GB", 0.556, 0.607), ("Free Space on Device", 0.24, 0.707), ("64 GB", 0.556, 0.707), ("Name", 0.13, 0.805), ("202612192139-01", 0.65, 0.805)];
        (string, double, double)[] typing = [("Back Up", 0.5, 0.117), ("64 GB", 0.556, 0.288), ("Free Space on Device", 0.24, 0.288), ("Name", 0.13, 0.386), ("202612192139-011", 0.65, 0.386), ("Space", 0.5, 0.934)];
        AssertTap(0.884, 0.941, Move(ContentManagerGoal.BackUp, page));
        Assert.Equal("press circle", Move(ContentManagerGoal.BackUp, typing));
        Assert.Equal("press circle", Move(ContentManagerGoal.DeleteBackup, page));
    }

    [Fact]
    public void ABackupIsMarkedOnceAndDeleted()
    {
        (string, double, double)[] list = [("Delete Backup Files", 0.5, 0.125), ("12/19/2026 8:00 PM", 0.3, 0.3), ("12.3 MB", 0.8, 0.3)];
        AssertTap(0.065, 0.3, Move(ContentManagerGoal.DeleteBackup, list));
        Assert.Equal("tap 0.884 0.941", Move(ContentManagerGoal.DeleteBackup, list));
        Assert.Equal("tap 0.660 0.817", Move(ContentManagerGoal.DeleteBackup, ("The selected backup files will be deleted.", 0.5, 0.4)));
        Assert.Equal("press circle", Move(ContentManagerGoal.RestoreBackup, list));
        Assert.Equal("press circle", Move(ContentManagerGoal.RestoreBackup, ("There are no backup files.", 0.5, 0.5)));
    }

    /// <summary>The question has the words of the page of the restoration ("Do not power off"), which is waited for.</summary>
    [Fact]
    public void ABackupIsRestoredToTheEnd()
    {
        (string, double, double)[] list = [("Choose the backup file to restore.", 0.5, 0.2), ("12/19/2026 8:00 PM", 0.3, 0.35), ("12.3 MB", 0.8, 0.35)];
        Assert.Empty(Move(ContentManagerGoal.RestoreBackup, list[0]));
        Assert.False(_way.BackupListed);
        AssertTap(0.4, 0.35, Move(ContentManagerGoal.RestoreBackup, list));
        Assert.Equal("tap 0.884 0.941", Move(ContentManagerGoal.RestoreBackup, list));
        Assert.True(_way.BackupListed);
        (string, double, double)[] page = [("Restore", 0.5, 0.117), ("Do you want to restore the backup file?", 0.34, 0.264), ("storage of this system will be formatted, and all data such as", 0.48, 0.40),
            ("After you start restoring, you cannot go back. Do not power off", 0.5, 0.613), ("Cancel", 0.116, 0.941), ("Restore", 0.884, 0.941)];
        Assert.Equal("tap 0.884 0.941", Move(ContentManagerGoal.RestoreBackup, page));
        Assert.Empty(Move(ContentManagerGoal.RestoreBackup, ("Restoring...", 0.5, 0.3), ("Do not power off the system, or remove the memory card", 0.5, 0.4)));
        Assert.False(_way.Restored);
        Assert.Equal("press cross", Move(ContentManagerGoal.RestoreBackup, ("Restoration complete.", 0.5, 0.4)));
        Assert.True(_way.Restored);
        Assert.True(Next(ContentManagerGoal.RestoreBackup, true, ("Could not restore the backup file.", 0.5, 0.4)).Failure);
    }

    [Fact]
    public void AnUnknownScreenIsWaitedForUnlessItHasASingleButton()
    {
        Assert.Empty(Move(ContentManagerGoal.Connect, ("Something new", 0.5, 0.5)));
        Assert.Empty(Move(ContentManagerGoal.Connect, ("Something new", 0.5, 0.5), ("Yes", 0.65, 0.8), ("No", 0.35, 0.8)));
        Assert.Empty(Move(ContentManagerGoal.Connect, ("Something new", 0.5, 0.5), s_back));
        Assert.StartsWith("tap 0.500 ", Move(ContentManagerGoal.Connect, ("Something new", 0.5, 0.5), ("OK", 0.5, 0.8)), StringComparison.Ordinal);
    }

    [Fact]
    public void ARefusalEndsTheStepWithItsText()
    {
        ContentManagerMove refused = Next(ContentManagerGoal.Connect, true, ("Could not connect to the PC.", 0.5, 0.4), ("OK", 0.5, 0.8));
        Assert.True(refused.Failure);
        Assert.Contains("Could not connect to the PC.", refused.Screen, StringComparison.Ordinal);
        Assert.Empty(refused.Commands);

        ContentManagerMove wrong = Next(ContentManagerGoal.Connect, true, ("The number you entered is not correct.", 0.5, 0.4));
        Assert.False(wrong.Failure);
        Assert.Equal("press cross", Assert.Single(wrong.Commands));
    }

    /// <summary>The same on the pictures of an earlier run (its output folder in VITASHARP_TEST_CONTENT_MANAGER_RUN): no
    /// picture of the firmware is in the repository. Prints the move for each one.</summary>
    [ContentManagerShotsFact]
    [Trait("Category", "Slow")]
    public void TheSavedScreensOfARunAreAllKnown()
    {
        var unknown = new List<string>();
        foreach (string picture in Directory.GetFiles(ContentManagerShotsFactAttribute.Shots!, "*.png").Order(StringComparer.Ordinal))
        {
            (byte[] pixels, int width, int height, _) = ScreenText.LoadFrame(picture);
            ScreenTextResult text = ScreenText.Recognize(pixels, width, height, "en");
            Assert.True(text.Ok, $"the text of the screen cannot be read: {text.Unavailable}");
            ContentManagerMove move = _way.Next(text.Lines, ContentManagerGoal.Connect, true);
            string result = $"{Path.GetFileName(picture)}: {move.Screen} -> {string.Join(", ", move.Commands)}";
            Console.WriteLine(result);
            if (move.Screen == "unknown" && text.Lines.Count > 0)
            {
                unknown.Add(result);
            }
        }

        Assert.Empty(unknown);
    }
}

/// <summary>[Fact] on the pictures of an earlier real run: skipped unless the folder of
/// VITASHARP_TEST_CONTENT_MANAGER_RUN has them.</summary>
public sealed class ContentManagerShotsFactAttribute : FactAttribute
{
    public ContentManagerShotsFactAttribute()
    {
        if (!Directory.Exists(Shots))
        {
            Skip = $"no pictures: set {EnvVars.TestContentManagerRun} to the output folder of an earlier run and run only this test";
        }
    }

    internal static string? Shots =>
        Environment.GetEnvironmentVariable(EnvVars.TestContentManagerRun) is { Length: > 0 } output ? Path.Combine(Path.GetFullPath(output), "shots") : null;
}
