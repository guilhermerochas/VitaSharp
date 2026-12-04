namespace VitaSharp.Core.Compat.Kernel;

/// <summary>LoadExecForUser: leaving the title.</summary>
internal static class SystemLibrary
{
    public static void Register(CompatLinker linker)
    {
        linker.AddHandler("LoadExecForUser", "sceKernelExitGame", ExitGame);
    }

    private static uint ExitGame(CompatKernel kernel)
    {
        kernel.Exit();
        return CompatKernelError.Ok;
    }
}
