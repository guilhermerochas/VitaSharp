using System.Reflection;
using System.Runtime.Loader;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>A second copy of VitaSharp.Core in this process, for a test that needs code nothing ran before. The copy has
/// its own assemblies all the way down: with the compat core shared, the copy's module initializer (CompatBindings) took
/// its log away from this core for the rest of the process.</summary>
internal static class CoreCopy
{
    /// <summary>The type of the copy that stands for <paramref name="type"/>, a type of VitaSharp.Core.</summary>
    public static Type TypeOf(Type type)
    {
        string core = typeof(Log).Assembly.Location;
        return new Context(Path.GetDirectoryName(core)!).LoadFromAssemblyPath(core).GetType(type.FullName!, throwOnError: true)!;
    }

    /// <summary>Loads again whatever is beside the core; the runtime's own assemblies are not there and stay shared.</summary>
    private sealed class Context(string folder) : AssemblyLoadContext("core copy", isCollectible: false)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string path = Path.Combine(folder, assemblyName.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }
}
