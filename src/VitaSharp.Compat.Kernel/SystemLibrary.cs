namespace VitaSharp.Core.Compat.Kernel;

/// <summary>The first functions of the standard I/O and program libraries: writing to the standard output and leaving
/// the title.</summary>
internal static class SystemLibrary
{
    private const uint StandardInput = 0;
    private const uint StandardOutput = 1;
    private const uint StandardError = 2;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler("StdioForUser", "sceKernelStdin", _ => StandardInput);
        linker.AddHandler("StdioForUser", "sceKernelStdout", _ => StandardOutput);
        linker.AddHandler("StdioForUser", "sceKernelStderr", _ => StandardError);
        linker.AddHandler("IoFileMgrForUser", "sceIoWrite", Write);
        linker.AddHandler("LoadExecForUser", "sceKernelExitGame", ExitGame);
    }

    /// <summary>(file, data, size)</summary>
    private static uint Write(CompatKernel kernel)
    {
        uint address = kernel.Argument(1);
        uint size = kernel.Argument(2);
        if (kernel.Argument(0) is not StandardOutput and not StandardError)
        {
            return CompatKernelError.BadFileDescriptor;
        }

        if (!CompatKernelMemory.IsUser(address, size))
        {
            return CompatKernelError.IllegalAddress;
        }

        byte[] data = new byte[size];
        kernel.Memory.Read(address, data);
        kernel.StandardOutput.Write(data);
        return size;
    }

    private static uint ExitGame(CompatKernel kernel)
    {
        kernel.Exit();
        return CompatKernelError.Ok;
    }
}
