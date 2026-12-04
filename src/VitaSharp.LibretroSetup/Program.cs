using VitaSharp.Core.Localization;
using VitaSharp.Desktop;
using VitaSharp.Desktop.Launcher;

namespace VitaSharp.LibretroSetup;

internal static class Program
{
    internal const string Usage = """
        VitaSharp.LibretroSetup                        open the window
        VitaSharp.LibretroSetup game <.pkg|.vpk|.zip>  unpack a game, ready to open in a libretro frontend
          --folder=<folder>                            the folder of the games (the one used last without it)
          --license=<file|zRIF>                        the licence of a .pkg
          --delete-original                            delete the .pkg, .vpk or .zip once the game is installed
        """;

    private const string FolderFileName = "libretro-games-folder.txt";

    [STAThread]
    public static int Main(string[] args)
    {
        string[] words = args.Where(static argument => !argument.StartsWith("--", StringComparison.Ordinal)).ToArray();
        var memory = new GamesFolder(Path.Combine(Path.GetDirectoryName(DataPaths.PointerPath())!, FolderFileName));
        if (words.Length == 0 && !args.Contains("--help"))
        {
            return LauncherApp.RunWindow(() => new SetupWindow(memory));
        }

        try
        {
            return Command(words, Option(args, "--folder") ?? memory.Load(), Option(args, "--license"), args.Contains("--delete-original"));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    internal static int Command(string[] words, string? folder, string? license, bool deleteOriginal)
    {
        if (words is not ["game", var package])
        {
            Console.WriteLine(Usage);
            return 2;
        }

        if (folder == null)
        {
            Console.Error.WriteLine(Loc.Get("LibretroGamesFolderNone"));
            return 1;
        }

        Console.WriteLine(new GameInstaller(folder).Install(package, license, deleteOriginal));
        return 0;
    }

    private static string? Option(string[] args, string name)
    {
        return args.FirstOrDefault(argument => argument.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];
    }
}
