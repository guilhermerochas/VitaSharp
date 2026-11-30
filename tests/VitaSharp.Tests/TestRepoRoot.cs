using System.Reflection;
using System.Text;

namespace VitaSharp.Tests;

/// <summary>
/// Finds the repository root for the tests that read repository files (scripts, docs, source). The test assembly may
/// be built with <c>-o</c> into a folder outside the repository (docs/agents/regras.md), where walking up from the
/// assembly folder never reaches <c>VitaSharp.sln</c>. Order: the <c>RepoRoot</c> assembly metadata written by the
/// build (VitaSharp.Tests.csproj), the <c>VITASHARP_REPO_ROOT</c> environment variable, then the walk up from the
/// assembly folder. Every candidate must contain <c>VitaSharp.sln</c>; when none does, the exception lists each attempt.
/// </summary>
internal static class TestRepoRoot
{
    internal const string EnvironmentVariable = "VITASHARP_REPO_ROOT";
    internal const string MetadataKey = "RepoRoot";
    private const string SolutionFile = "VitaSharp.sln";

    private static readonly Lazy<string> s_root = new(() => Find(
        Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == MetadataKey)?.Value,
        Environment.GetEnvironmentVariable(EnvironmentVariable),
        AppContext.BaseDirectory));

    /// <summary>The repository root of the running test assembly.</summary>
    internal static string Get()
    {
        return s_root.Value;
    }

    /// <summary>The lookup with its three inputs explicit, so a test can simulate each of them.</summary>
    internal static string Find(string? metadataRoot, string? environmentRoot, string startDirectory)
    {
        var attempts = new StringBuilder();
        string? fromMetadata = Check("assembly metadata " + MetadataKey, metadataRoot, attempts);
        if (fromMetadata != null)
        {
            return fromMetadata;
        }

        string? fromEnvironment = Check("environment variable " + EnvironmentVariable, environmentRoot, attempts);
        if (fromEnvironment != null)
        {
            return fromEnvironment;
        }

        for (var directory = new DirectoryInfo(startDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, SolutionFile)))
            {
                return directory.FullName;
            }
        }

        attempts.Append("  walk up from ").Append(startDirectory).Append(": no ").Append(SolutionFile).Append(" in any parent folder\n");
        throw new InvalidOperationException(
            SolutionFile + " not found. Tried:\n" + attempts +
            "Set " + EnvironmentVariable + " to the repository root, or build the tests from the repository (the build records its root in the assembly).");
    }

    private static string? Check(string source, string? candidate, StringBuilder attempts)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            attempts.Append("  ").Append(source).Append(": not set\n");
            return null;
        }

        string full = Path.GetFullPath(candidate);
        if (File.Exists(Path.Combine(full, SolutionFile)))
        {
            return full.Length > 1 ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
        }

        attempts.Append("  ").Append(source).Append(" = ").Append(full).Append(": no ").Append(SolutionFile).Append(" there\n");
        return null;
    }
}
