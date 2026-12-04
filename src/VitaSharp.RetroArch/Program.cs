using VitaSharp.Core.Localization;
using VitaSharp.Core.RetroArch;
using VitaSharp.Desktop;
using VitaSharp.Desktop.Launcher;

namespace VitaSharp.RetroArch;

internal static class Program
{
    private const string Usage = """
        VitaSharp.RetroArch                          open the window
        VitaSharp.RetroArch core                     install the VitaSharp core
        VitaSharp.RetroArch firmware <PSVUPDAT.PUP>  install the firmware
        VitaSharp.RetroArch game <.pkg|.vpk|.zip>    install a game and put it in RetroArch's list
          --retroarch=<folder>     RetroArch's folder (looked for in the usual places without it)
          --core=<folder>          where the core is (next to this program without it)
          --license=<file|zRIF>    the licence of a .pkg
        """;

    [STAThread]
    public static int Main(string[] args)
    {
        string? retroArch = Option(args, "--retroarch");
        string? core = Option(args, "--core");
        string[] words = args.Where(static argument => !argument.StartsWith("--", StringComparison.Ordinal)).ToArray();
        RetroArchSearch search = RetroArchLists.OfThisComputer();
        retroArch ??= search.All().FirstOrDefault();
        core ??= RetroArchSetup.FindCore();
        if (words.Length == 0 && !args.Contains("--help"))
        {
            return LauncherApp.RunWindow(() => new SetupWindow(retroArch, core, search));
        }

        try
        {
            return Command(words, retroArch, core, Option(args, "--license"));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    internal static int Command(string[] words, string? retroArch, string? core, string? license)
    {
        if (words is not (["core"] or ["firmware" or "game", _]))
        {
            Console.WriteLine(Usage);
            return 2;
        }

        var setup = new RetroArchSetup(RetroArchFolders.Read(retroArch ?? throw new SetupException(Loc.Get("RaNotFound"))));
        switch (words[0])
        {
            case "core":
                setup.InstallCore(core ?? AppContext.BaseDirectory);
                break;
            case "firmware":
                Console.WriteLine(setup.InstallFirmware(words[1]));
                break;
            default:
                Console.WriteLine(setup.InstallGame(words[1], license));
                break;
        }

        return 0;
    }

    private static string? Option(string[] args, string name)
    {
        return args.FirstOrDefault(argument => argument.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];
    }
}
