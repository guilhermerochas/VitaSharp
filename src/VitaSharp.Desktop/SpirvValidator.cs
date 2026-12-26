using System.Diagnostics;

namespace VitaSharp.Desktop;

/// <summary>spirv-val (SPIRV-Tools, in the Vulkan SDK), where it is installed: the shader tools check the modules with it.</summary>
internal static class SpirvValidator
{
    /// <summary>The installed spirv-val, from VULKAN_SDK or the PATH, or null.</summary>
    public static string? Find() => Find(Environment.GetEnvironmentVariable("VULKAN_SDK") ?? "", Environment.GetEnvironmentVariable("PATH") ?? "");

    internal static string? Find(string sdk, string path)
    {
        string name = OperatingSystem.IsWindows() ? "spirv-val.exe" : "spirv-val";
        IEnumerable<string> folders = path.Split(Path.PathSeparator);
        if (sdk.Length > 0)
        {
            folders = folders.Prepend(Path.Combine(sdk, "bin"));
        }

        return folders.Where(folder => folder.Length > 0).Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists);
    }

    /// <summary>The check of a module with the installed spirv-val (null: valid, else its first error), or null without one.</summary>
    public static Func<byte[], string?>? Check()
    {
        string? validator = Find();
        return validator == null ? null : module => Validate(validator, module);
    }

    /// <summary>The tools' line about it.</summary>
    public static string Describe(bool found) =>
        found ? "spirv-val: checked the modules" : "spirv-val: not in VULKAN_SDK or on the PATH, the modules were not checked";

    internal static string? Validate(string validator, byte[] module)
    {
        string file = Path.Combine(Path.GetTempPath(), "vitasharp-module-" + Guid.NewGuid().ToString("N") + ".spv");
        File.WriteAllBytes(file, module);
        try
        {
            var start = new ProcessStartInfo(validator, ["--target-env", "vulkan1.0", file])
            {
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using Process process = Process.Start(start)!;
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 ? null : $"spirv-val: {error.Split('\n')[0].TrimEnd('\r')} (exit code {process.ExitCode})";
        }
        finally
        {
            File.Delete(file);
        }
    }
}
