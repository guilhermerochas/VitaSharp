using VitaSharp.Core.Firmware;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// A firmware installed while the index of the previous one is checked, on its own thread
/// (<see cref="FirmwareLibraries.Prepare"/>) or by whoever needed it: the installation waits for the check, so vs0 is not
/// swapped while its modules are read (Windows would refuse it), and the index afterwards is the new firmware's. The
/// threads meet at events; the limit only guards against a hang.
/// </summary>
[Collection("guest")] // FirmwareLibraries.CheckedForTest is one for all
public sealed class FirmwareReplacedWhileCheckedTests : IDisposable
{
    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(2);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-fwchecked-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        FirmwareLibraries.CheckedForTest = null;
        FirmwareLibraries.Forget(FsRoot);
        FirmwareInstaller.DeleteTree(_root);
    }

    private string FsRoot => Path.Combine(_root, "fs");

    private string Firmware(string name, string library, uint libraryNid)
    {
        string source = Path.Combine(_root, name);
        var builder = new SceModuleBuilder(name);
        int function = builder.ReturnConstant(0);
        builder.Export(library, libraryNid, 0x0001, (0x62000003, function));
        string path = Path.Combine(source, "vs0", "sys", "external", "shared.suprx");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, builder.Build());
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(libraryNid & 0xFF));
        return source;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheInstallationWaitsForTheCheckAndTheIndexIsTheNewOne(bool ahead)
    {
        FirmwareInstaller.ImportFrom(Firmware("old", "SceTestOld", 0x62000001), FsRoot, "test");
        string source = Firmware("new", "SceTestNew", 0x62000002);
        string module = Path.Combine(FsRoot, "vs0", "sys", "external", "shared.suprx");
        byte[] old = File.ReadAllBytes(module);
        using var checking = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        int checks = 0;
        bool oldAtTheEndOfTheCheck = false;
        FirmwareLibraries.CheckedForTest = root =>
        {
            if (!string.Equals(root, Path.GetFullPath(FsRoot), StringComparison.Ordinal) || Interlocked.Increment(ref checks) != 1)
            {
                return;
            }

            checking.Set();
            goOn.Wait(s_limit);
            oldAtTheEndOfTheCheck = old.AsSpan().SequenceEqual(File.ReadAllBytes(module));
        };
        Thread? check = ahead ? FirmwareLibraries.Prepare(FsRoot) : null;
        if (check == null)
        {
            check = new Thread(() => FirmwareLibraries.For(FsRoot));
            check.Start();
        }

        Assert.True(checking.Wait(s_limit));
        var installing = new Thread(() => FirmwareInstaller.ImportFrom(source, FsRoot, "test"));
        installing.Start();
        installing.Join(500); // without the wait it has swapped vs0 by now
        goOn.Set();
        Assert.True(installing.Join(s_limit));
        Assert.True(check.Join(s_limit));
        if (ahead)
        {
            FirmwareLibraries.Prepare(FsRoot)?.Join(s_limit); // the next game
        }

        Assert.True(oldAtTheEndOfTheCheck, "vs0 was swapped while its modules were read");
        var index = FirmwareLibraries.For(FsRoot);
        Assert.Null(index.Provider("SceTestOld"));
        Assert.NotNull(index.Provider("SceTestNew"));
    }
}
