using VitaSharp.Core.Localization;
using VitaSharp.Core.RetroArch;
using VitaSharp.Desktop;
using VitaSharp.Desktop.Launcher;

namespace VitaSharp.LibretroSetup;

internal static class Program
{
    internal const string Usage = """
        VitaSharp.LibretroSetup                          open the window
        VitaSharp.LibretroSetup core                     install the VitaSharp core
        VitaSharp.LibretroSetup firmware <PSVUPDAT.PUP>  install the firmware
        VitaSharp.LibretroSetup game <.pkg|.vpk|.zip>    install a game, and put it in the frontend's list if it has one
          --frontend=<folder>        the libretro frontend's folder (looked for in the usual places without it)
          --cores-folder=<folder>    its cores folder and
          --system-folder=<folder>   its system folder: both, for a command, when its settings cannot be read
          --core=<folder>            where the core to install is (next to this program without it)
          --license=<file|zRIF>      the licence of a .pkg
        """;

    [STAThread]
    public static int Main(string[] args)
    {
        string? frontend = Option(args, "--frontend");
        string? cores = Option(args, "--cores-folder"), system = Option(args, "--system-folder");
        string? core = Option(args, "--core");
        string[] words = args.Where(static argument => !argument.StartsWith("--", StringComparison.Ordinal)).ToArray();
        RetroArchSearch search = RetroArchLists.OfThisComputer();
        var memory = new FrontendMemory(search.ChosenFile is { } chosen ? Path.Combine(Path.GetDirectoryName(chosen)!, FrontendMemory.FileName) : null);
        core ??= FrontendSetup.FindCore();
        if (words.Length == 0 && !args.Contains("--help"))
        {
            return LauncherApp.RunWindow(() => new SetupWindow(frontend, core, search, memory));
        }

        try
        {
            if (cores == null && system == null && frontend == null && memory.Load() is { } kept)
            {
                (frontend, cores, system) = kept;
            }

            RetroArchFolders? folders = cores != null && system != null ? FrontendSetup.Named(frontend ?? cores, cores, system)
                : (frontend ?? search.All().FirstOrDefault()) is { } found ? RetroArchFolders.Read(found) : null;
            return Command(words, folders, core, Option(args, "--license"));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    internal static int Command(string[] words, RetroArchFolders? folders, string? core, string? license)
    {
        if (words is not (["core"] or ["firmware" or "game", _]))
        {
            Console.WriteLine(Usage);
            return 2;
        }

        var setup = new FrontendSetup(folders ?? throw new SetupException(Loc.Get("LibretroNotFound")));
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
