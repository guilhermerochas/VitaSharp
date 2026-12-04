namespace VitaSharp.Core.Compat.Kernel;

/// <summary>The error codes the compat kernel answers (the names and values of the open PSPSDK's pspkerror.h).</summary>
public static class CompatKernelError
{
    public const uint Ok = 0;
    public const uint Error = 0x80020001;
    public const uint IllegalArgument = 0x800200D2;
    public const uint IllegalAddress = 0x800200D3;
    public const uint IllegalMemoryBlockType = 0x800200D8;
    public const uint MemoryBlockAllocationFailed = 0x800200D9;
    public const uint IllegalAlignment = 0x800200E4;
    public const uint UnknownUid = 0x800200CB;
    public const uint IllegalObject = 0x8002012D;
    public const uint UnknownModule = 0x8002012E;
    public const uint LibraryNotYetLinked = 0x8002013A;
    public const uint IllegalLibrary = 0x8002013D;
    public const uint UnsupportedPrxType = 0x80020148;
    public const uint NoMemory = 0x80020190;
    public const uint IllegalPriority = 0x80020193;
    public const uint IllegalStackSize = 0x80020194;
    public const uint IllegalThreadId = 0x80020197;
    public const uint UnknownThreadId = 0x80020198;
    public const uint Dormant = 0x800201A2;
    public const uint NotDormant = 0x800201A4;
    public const uint WaitTimeout = 0x800201A8;
    public const uint BadFileDescriptor = 0x80020323;

    /// <summary>An error code is a negative number in the caller's register.</summary>
    public static bool IsError(uint result)
    {
        return (int)result < 0;
    }
}
