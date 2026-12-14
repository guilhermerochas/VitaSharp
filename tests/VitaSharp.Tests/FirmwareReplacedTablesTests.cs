using VitaSharp.Core.Firmware;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The other tables read once per firmware folder go with the firmware too: the kernel modules of os0:kd
/// (<see cref="FirmwareKernelImage"/>: SceNpDrm's keys, the modules a plugin hooks) when one is installed, and all of
/// them when it is removed. Synthetic modules.
/// </summary>
public sealed class FirmwareReplacedTablesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-fwtables-" + Guid.NewGuid().ToString("N"));

    public FirmwareReplacedTablesTests()
    {
        Directory.CreateDirectory(FsRoot);
    }

    public void Dispose()
    {
        FirmwareLibraries.Forget(FsRoot);
        FirmwareUserImage.Forget(FsRoot);
        FirmwareKernelImage.Forget(FsRoot);
        FirmwareInstaller.DeleteTree(_root);
    }

    private string FsRoot => Path.Combine(_root, "fs");

    /// <summary>A firmware with one kernel module and one user module, named after it.</summary>
    private string Firmware(string name)
    {
        string source = Path.Combine(_root, name);
        Write(Path.Combine(source, "os0", "kd", "module.skprx"), "Kernel" + name, 0x63000001);
        Write(Path.Combine(source, "vs0", "sys", "external", "module.suprx"), "User" + name, 0x63000002);
        return source;
    }

    private static void Write(string path, string module, uint libraryNid)
    {
        var builder = new SceModuleBuilder(module);
        int function = builder.ReturnConstant(0);
        builder.Export("SceTest" + module, libraryNid, 0x0001, (0x63000003, function));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, builder.Build());
    }

    [Fact]
    public void TheKernelModulesAreTheInstalledFirmwares()
    {
        Assert.Empty(FirmwareKernelImage.For(FsRoot).Modules); // a game that ran without a firmware

        FirmwareInstaller.ImportFrom(Firmware("Old"), FsRoot, "test");
        Assert.NotNull(FirmwareKernelImage.For(FsRoot).Named("KernelOld"));

        FirmwareInstaller.ImportFrom(Firmware("New"), FsRoot, "test");
        Assert.Null(FirmwareKernelImage.For(FsRoot).Named("KernelOld"));
        Assert.NotNull(FirmwareKernelImage.For(FsRoot).Named("KernelNew"));
    }

    [Fact]
    public void ARemovedFirmwareLeavesNoTables()
    {
        FirmwareInstaller.ImportFrom(Firmware("Old"), FsRoot, "test");
        var user = FirmwareUserImage.For(FsRoot);
        var kernel = FirmwareKernelImage.For(FsRoot);
        Assert.NotNull(user.Exporting("SceTestUserOld", 0x63000002));

        FirmwareInstaller.Uninstall(FsRoot);

        Assert.NotSame(user, FirmwareUserImage.For(FsRoot));
        Assert.NotSame(kernel, FirmwareKernelImage.For(FsRoot));
        Assert.Empty(FirmwareKernelImage.For(FsRoot).Modules);
    }
}
