using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace VitaSharp.Tests;

/// <summary>
/// The interface language (<see cref="VitaSharp.Core.Localization.Loc"/>) is one per process, as the app's setting is:
/// a test that switches it runs in a collection that never runs beside other tests (DisableParallelization: "language",
/// <see cref="LauncherCollection"/>). Switching it is <c>Loc.SetLanguage</c>, a <see cref="LanguageScope"/> (it puts the
/// language back when disposed) and building the launcher's <c>MainWindow</c>, which applies its settings' language.
/// RunnerStartFailureTests switched it outside the collection, so a test in the collection beside it put Portuguese
/// back between its report and its expected text ("PCSB00123 could not be started" against "Não foi possível iniciar
/// PCSB00123", depending on the order the tests ran in); the launcher tests (a MainWindow each, in a collection that
/// ran beside the rest) did the same to KernelPluginBootOrderTests' expected and caught licence messages.
/// </summary>
public sealed class LanguageCollectionTests
{
    private static readonly Regex s_switchesLanguage = new(
        @"new\s+(LanguageScope|MainWindow)\s*\(|\b(LanguageScope|MainWindow)\s+\w+\s*=\s*(_\w+\s*=\s*)?new\s*\(|Loc\.SetLanguage\s*\(", RegexOptions.Compiled);
    private static readonly Regex s_collection = new(@"\[Collection\((""(?<name>[^""]+)""|(?<type>\w+)\.Name)\)\]", RegexOptions.Compiled);

    /// <summary>The collections that never run beside other tests: [CollectionDefinition(..., DisableParallelization = true)].</summary>
    private static Dictionary<string, string> NonParallelCollections()
    {
        var names = new Dictionary<string, string>();
        foreach (Type type in typeof(LanguageCollectionTests).Assembly.GetTypes())
        {
            foreach (CustomAttributeData attribute in type.CustomAttributes)
            {
                if (attribute.AttributeType != typeof(CollectionDefinitionAttribute) || attribute.ConstructorArguments.Count != 1)
                {
                    continue;
                }

                bool alone = attribute.NamedArguments.Any(a => a.MemberName == nameof(CollectionDefinitionAttribute.DisableParallelization) && a.TypedValue.Value is true);
                if (alone && attribute.ConstructorArguments[0].Value is string name)
                {
                    names[name] = type.Name;
                }
            }
        }

        return names;
    }

    [Fact]
    public void The_language_and_launcher_collections_never_run_beside_other_tests()
    {
        Dictionary<string, string> alone = NonParallelCollections();
        Assert.Contains("language", alone.Keys);
        Assert.Contains(LauncherCollection.Name, alone.Keys);
    }

    private static string TestsFolder([CallerFilePath] string source = "")
    {
        return Path.GetDirectoryName(source) ?? "";
    }

    [Fact]
    public void Every_test_class_that_switches_the_language_runs_in_a_collection_that_never_runs_beside_others()
    {
        string folder = TestsFolder();
        Assert.True(File.Exists(Path.Combine(folder, "LanguageScope.cs")), $"the tests' sources are not at {folder}");
        Dictionary<string, string> alone = NonParallelCollections();
        var outside = new List<string>();
        foreach (string file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
        {
            string name = Path.GetFileName(file);
            if (name == "LanguageScope.cs" || name == nameof(LanguageCollectionTests) + ".cs")
            {
                continue;
            }

            string text = File.ReadAllText(file);
            if (s_switchesLanguage.IsMatch(text) && !InNonParallelCollection(text, alone))
            {
                outside.Add(Path.GetRelativePath(folder, file));
            }
        }

        Assert.True(outside.Count == 0, "switch the interface language outside a collection that never runs beside other tests (" + string.Join(", ", alone.Keys) + "): " + string.Join(", ", outside));
    }

    /// <summary>Whether every test class of <paramref name="text"/> is in one of the <paramref name="alone"/> collections.</summary>
    private static bool InNonParallelCollection(string text, Dictionary<string, string> alone)
    {
        MatchCollection collections = s_collection.Matches(text);
        if (collections.Count == 0)
        {
            return false;
        }

        foreach (Match collection in collections)
        {
            bool known = collection.Groups["name"].Success
                ? alone.ContainsKey(collection.Groups["name"].Value)
                : alone.ContainsValue(collection.Groups["type"].Value);
            if (!known)
            {
                return false;
            }
        }

        return true;
    }
}
