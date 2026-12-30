using VitaSharp.Core;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// F8 / crash log: every guest thread keeps its last HLE calls (function, r0-r3, lr, result) in every mode, not only in
/// debug mode, so a thread that crashes before any recording (Geten no Hana's 'main', 2 s after boot) still shows what
/// it called in the crash log and in the capture's thread list (threads_*.txt).
/// </summary>
[Collection("guest")]
public sealed class HleRecentCallsTests(GuestMemoryFixture fixture)
{
    [Fact]
    public void ThreadsKeepTheirLastHleCallsOutsideDebugMode()
    {
        Assert.False(DebugMode.Enabled);
        string root = Path.Combine(Path.GetTempPath(), "vitasharp-hlering-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var emu = new Emulator(new EmulatorOptions { FsRoot = root, Memory = fixture.Memory, EnableJit = false, CpuBackend = "interp" });
            NidInfo info = NidDatabase.LookupName("sceNgsRackGetRequiredMemorySize").First();
            uint stub = emu.Memory.Alloc(0x100, "hle ring test stub");
            Linker.WriteHleStub(stub, emu.Hle.GetHleFunctionIndex(info.Nid, 0, info.Library), info.Nid);
            emu.Code.Invalidate(0, uint.MaxValue);
            Exception? failure = null;
            GuestThread thread = emu.Kernel.CreateThread("hle-ring", 0, 0x10000100, 0x10000, 0, 0x70000);
            thread.HostBody = t =>
            {
                try
                {
                    t.CallGuest(stub, 0x1234, 0x5678, 0x9ABC);
                }
                catch (Exception e)
                {
                    failure = e;
                }
            };
            thread.Start(0, 0);
            Assert.True(thread.WaitForExit(60_000), "test thread did not finish");
            Assert.Null(failure);
            string call = Assert.Single(thread.RecentHleCalls());
            Assert.Contains("sceNgsRackGetRequiredMemorySize(0x1234, 0x5678, 0x9ABC, 0x", call);
            Assert.EndsWith("= 0x804A000C", call); // invalid system handle
            emu.Kernel.DeleteThread(thread);
        }
        finally
        {
            TempFolder.DeleteIgnoringIoErrors(root);
        }
    }
}
