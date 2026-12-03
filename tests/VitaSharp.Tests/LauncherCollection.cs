namespace VitaSharp.Tests;

/// <summary>
/// The launcher's own window and pages (Avalonia's headless platform, one per process). A <c>MainWindow</c> applies its
/// settings' interface language as it is built (<c>Loc.SetLanguage</c>, process-wide, as in the app) and its culture to
/// every new thread (<c>CultureInfo.DefaultThreadCurrentCulture</c>), so these tests never run beside other tests: a
/// launcher test running beside KernelPluginBootOrderTests switched the language between that test's expected message
/// and the message of the exception it caught. The "language" collection (<see cref="LanguageCollection"/>) is the other
/// collection that never runs beside the rest (<see cref="LanguageCollectionTests"/> checks both).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LauncherCollection
{
    public const string Name = "launcher";
}
