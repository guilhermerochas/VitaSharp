namespace VitaSharp.LibretroSetup;

/// <summary>The folders the person gave for a frontend whose settings cannot be read, kept for the next time.</summary>
/// <param name="file">Null keeps nothing.</param>
internal sealed class FrontendMemory(string? file)
{
    public const string FileName = "libretro-frontend.txt";

    /// <summary>The frontend's folder, its cores folder and its system folder; null when there is none.</summary>
    public (string Frontend, string Cores, string System)? Load()
    {
        return file != null && File.Exists(file) && File.ReadAllLines(file) is [var frontend, var cores, var system]
            && Directory.Exists(cores) && Directory.Exists(system) ? (frontend, cores, system) : null;
    }

    public void Save(string frontend, string cores, string system)
    {
        if (file != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllLines(file, [frontend, cores, system]);
        }
    }

    public void Forget()
    {
        if (File.Exists(file))
        {
            File.Delete(file);
        }
    }
}
