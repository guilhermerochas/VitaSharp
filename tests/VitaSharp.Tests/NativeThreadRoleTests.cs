using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Performance;

namespace VitaSharp.Tests;

/// <summary>
/// The role of a host thread whose id an ended thread had (<see cref="NativeThread.Roles"/>). The system gives ids again,
/// and the phone's placement goes by the role: a shader worker with a guest thread's id was placed as a guest thread.
/// One thread that registers twice stands for the two of them: the id is the same for certain. In the "guest"
/// collection: <see cref="NativeThread.Registered"/> is process-wide.
/// </summary>
[Collection("guest")]
public sealed class NativeThreadRoleTests
{
    private static void OnOwnThread(Action<int> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            int id = NativeThread.CurrentId();
            try
            {
                body(id);
            }
            catch (Exception e)
            {
                failure = e;
            }
            finally
            {
                NativeThread.Names.TryRemove(id, out _);
                NativeThread.Roles.TryRemove(id, out _);
            }
        });
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }

    private static ThreadKind KindOf(int id)
    {
        NativeThread.Roles.TryGetValue(id, out NativeThread.Role role);
        return ThreadPlacementPlanner.Classify(role, NativeThread.Names[id]);
    }

    [Theory]
    [InlineData(NativeThread.Role.Guest)]
    [InlineData(NativeThread.Role.Gpu)]
    [InlineData(NativeThread.Role.Background)]
    [InlineData(NativeThread.Role.Gc)]
    public void AThreadWithAnEndedOnesIdDoesNotHaveItsRole(NativeThread.Role ended)
    {
        OnOwnThread(id =>
        {
            NativeThread.Register("role-ended", ended);
            NativeThread.Unregister("role-ended");
            NativeThread.Register("Shader worker");
            Assert.Equal(ThreadKind.ShaderWorker, KindOf(id));
        });
    }

    /// <summary>A thread that ended without saying so (the JIT workers) leaves its name too.</summary>
    [Fact]
    public void NorWhenTheEndedOneLeftItsName()
    {
        OnOwnThread(id =>
        {
            NativeThread.Register("JIT worker", NativeThread.Role.JitWorker);
            NativeThread.Register("Window");
            Assert.Equal(ThreadKind.Other, KindOf(id));
        });
    }

    /// <summary>A thread registered with a role has that one, whatever the id was before.</summary>
    [Fact]
    public void ARoleGivenIsTheOneKept()
    {
        OnOwnThread(id =>
        {
            NativeThread.Register("Shader worker");
            Assert.Equal(ThreadKind.ShaderWorker, KindOf(id));
            NativeThread.Register("role-guest", NativeThread.Role.Guest);
            Assert.Equal(ThreadKind.Guest, KindOf(id));
            NativeThread.Register("role-gpu", NativeThread.Role.Gpu);
            Assert.Equal(ThreadKind.Gpu, KindOf(id));
        });
    }

    /// <summary>Whoever is told of a new thread already finds its name and role.</summary>
    [Fact]
    public void TheListenerFindsTheNewNameAndRole()
    {
        Action<int, NativeThread.Role>? saved = NativeThread.Registered;
        try
        {
            OnOwnThread(id =>
            {
                ThreadKind kind = ThreadKind.Other;
                NativeThread.Registered = (tid, _) =>
                {
                    if (tid == id)
                    {
                        kind = KindOf(tid);
                    }
                };
                NativeThread.Register("role-listener", NativeThread.Role.Guest);
                Assert.Equal(ThreadKind.Guest, kind);
            });
        }
        finally
        {
            NativeThread.Registered = saved;
        }
    }
}
