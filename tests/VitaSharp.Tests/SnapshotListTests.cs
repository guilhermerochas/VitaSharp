using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// <see cref="SnapshotList{T}"/>, the processes a process started: a process that ends removes itself on its own host
/// task (Emulator.Release) while the system's stop walks a copy of the list (Emulator.Stop). A plain list copied during
/// a removal gave a copy with a null entry, and the stop dereferenced it (CI 06/12/2026, macOS: NullReferenceException
/// in Emulator.Stop from PluginHookProcessTests.Dispose, right after a test ended an application).
/// </summary>
public sealed class SnapshotListTests
{
    private const int Rounds = 200_000;

    [Fact]
    public void ACopyTakenWhileAnotherThreadAddsAndRemovesHasNoNullEntry()
    {
        var list = new SnapshotList<object>();
        object[] kept = [new object(), new object(), new object()];
        foreach (object item in kept)
        {
            list.Add(item);
        }

        using var start = new Barrier(2);
        int writerDone = 0;
        Exception? writerFailure = null;
        var writer = new Thread(() =>
        {
            try
            {
                start.SignalAndWait();
                for (int round = 0; round < Rounds; round++)
                {
                    // the first entry goes (the others shift down, the last slot is cleared) and comes back at the end
                    object first = kept[round % kept.Length];
                    list.Remove(first);
                    list.Add(first);
                }
            }
            catch (Exception e)
            {
                writerFailure = e;
            }
            finally
            {
                Volatile.Write(ref writerDone, 1);
            }
        });
        writer.Start();
        start.SignalAndWait();

        int copies = 0;
        int nullCopies = 0;
        Exception? readerFailure = null;
        while (Volatile.Read(ref writerDone) == 0 || copies == 0)
        {
            try
            {
                object[] copy = list.Snapshot();
                if (Array.IndexOf(copy, null) >= 0)
                {
                    nullCopies++;
                }
            }
            catch (Exception e)
            {
                readerFailure ??= e;
            }

            copies++;
        }

        writer.Join();
        Assert.Null(writerFailure);
        Assert.Null(readerFailure);
        Assert.Equal(0, nullCopies);
        Assert.Equal(kept.Length, list.Snapshot().Length);
    }

    [Fact]
    public void RemoveSaysWhetherTheItemWasThereAndTheCopyKeepsTheOrder()
    {
        var list = new SnapshotList<string>();
        list.Add("shell");
        list.Add("app");
        list.Add("service");

        Assert.True(list.Remove("app"));
        Assert.False(list.Remove("app"));
        Assert.Equal(["shell", "service"], list.Snapshot());
    }
}
