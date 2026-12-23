using VitaSharp.Core.Package;

namespace VitaSharp.Core.Kernel;

/// <summary>The claim the system's programs have on the shell's database (<see cref="ShellDatabaseSession"/>).</summary>
public sealed partial class VitaSystem
{
    private readonly object _shellDatabaseGate = new();
    private ShellDatabaseSession? _shellDatabase;

    /// <summary>The shell's database in this session, null while no system program started.</summary>
    internal ShellDatabaseSession? ShellDatabase => Volatile.Read(ref _shellDatabase);

    /// <summary>A system program starts: the database is this system's until it ends (once per system).</summary>
    internal ShellDatabaseSession UseShellDatabase(string fsRoot)
    {
        lock (_shellDatabaseGate)
        {
            return _shellDatabase ??= new ShellDatabaseSession(fsRoot);
        }
    }

    /// <summary>The system ended. <paramref name="idle"/>: none of its threads runs any more, so nothing else writes the
    /// database and the list of themes can be updated.</summary>
    internal void EndShellDatabase(bool idle)
    {
        lock (_shellDatabaseGate)
        {
            if (_shellDatabase is not { } session)
            {
                return;
            }

            if (idle)
            {
                session.ShellEnded();
            }

            session.Dispose();
        }
    }
}
