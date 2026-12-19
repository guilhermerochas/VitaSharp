using System.Runtime.CompilerServices;
using VitaSharp.Core.Compat;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>A second copy of the core (<see cref="CoreCopy"/>) must not touch this one: its module initializer binds the
/// compat core's log to its own <see cref="Log"/>, and with a compat core shared by both every later warning of it, in
/// any test of the process, went to the copy's log (on the console, but never in <see cref="LogCapture"/>).</summary>
public class CoreCopyTests
{
    [Fact]
    public void TheCompatCoresLogStaysWithThisCore()
    {
        ICompatLogSink? before = CompatLog.Sink;
        try
        {
            Type log = CoreCopy.TypeOf(typeof(Log));
            RuntimeHelpers.RunModuleConstructor(log.Module.ModuleHandle);

            Assert.NotEqual(typeof(Log), log);
            Assert.Same(before, CompatLog.Sink);
            Assert.Contains("after the copy", LogCapture.Warnings(() => CompatLog.Warn("after the copy")));
        }
        finally
        {
            CompatLog.Sink = before;
        }
    }

    /// <summary>The order that failed in the full suite, forced: the test that loads the copy, then the one that reads
    /// a warning of the compat kernel.</summary>
    [Fact]
    public void TheUnknownNidsWarningIsCapturedAfterTheLedgersCopyOfTheCore()
    {
        ICompatLogSink? before = CompatLog.Sink;
        try
        {
            using (var ledger = new NativeCrashRecordTests())
            {
                ledger.PrepareCompilesEverythingTheHandlerRunsWhenTheRingGoesRound();
            }

            new CompatKernelTests().AnUnknownNidAnswersTheConsolesError();
        }
        finally
        {
            CompatLog.Sink = before;
        }
    }
}
