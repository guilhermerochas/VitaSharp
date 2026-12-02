using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using VitaSharp.Core.Compat.Allegrex;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Compat;

/// <summary>
/// What the core gives the compat core (VitaSharp.Compat, which cannot reference the core) when the core loads:
/// <list type="bullet">
/// <item>the log (<see cref="CompatLog"/>): its warnings go to <see cref="Log"/>, once-only keys included;</item>
/// <item>the layouts of its [GenerateSnapshot] types: that assembly's generated module initializer registers them with
/// <see cref="SnapshotLayouts"/>, but a module initializer only runs once something touches its assembly, so the core
/// runs it here: a state's layouts are checked against this build's (<see cref="SnapshotLayouts.Incompatibility"/>)
/// before anything else may have used the compat core.</item>
/// </list>
/// </summary>
internal static class CompatBindings
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "The core binds its own referenced assembly before any code of it runs, as the snapshot generator's registration does")]
    internal static void Bind()
    {
        CompatLog.Sink = new LogSink();
        RuntimeHelpers.RunModuleConstructor(typeof(AllegrexCore).Module.ModuleHandle);
    }

    private sealed class LogSink : ICompatLogSink
    {
        public void Warn(string message)
        {
            Log.Warn(message);
        }

        public bool FirstTime(string key)
        {
            return Log.TryAddOnce(key);
        }
    }
}
