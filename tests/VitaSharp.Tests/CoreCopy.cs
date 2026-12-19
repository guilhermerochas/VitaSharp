using System.Runtime.Loader;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>A second copy of VitaSharp.Core in this process, for a test that needs code nothing ran before.</summary>
internal static class CoreCopy
{
    /// <summary>The type of the copy that stands for <paramref name="type"/>, a type of VitaSharp.Core.</summary>
    public static Type TypeOf(Type type)
    {
        var context = new AssemblyLoadContext("core copy", isCollectible: false);
        return context.LoadFromAssemblyPath(typeof(Log).Assembly.Location).GetType(type.FullName!, throwOnError: true)!;
    }
}
