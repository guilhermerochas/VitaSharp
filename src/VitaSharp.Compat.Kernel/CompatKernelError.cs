namespace VitaSharp.Core.Compat.Kernel;

/// <summary>The error codes the compat kernel answers (the names and values of the open PSPSDK's pspkerror.h).</summary>
public static class CompatKernelError
{
    public const uint Ok = 0;
    public const uint BadArgument = 0x80000004;
    public const uint NotSupported = 0x80000004;
    public const uint Already = 0x80000020;
    public const uint Busy = 0x80000021;
    public const uint OutOfMemory = 0x80000022;
    public const uint PrivilegeRequired = 0x80000023;
    public const uint InvalidId = 0x80000100;
    public const uint InvalidIndex = 0x80000102;
    public const uint InvalidPointer = 0x80000103;
    public const uint InvalidSize = 0x80000104;
    public const uint InvalidMode = 0x80000107;
    public const uint InvalidFormat = 0x80000108;
    public const uint InvalidValue = 0x800001FE;
    public const uint AccessError = 0x8000020D;
    public const uint FileNotFound = 0x80010002;
    public const uint InvalidArgument = 0x80010016;
    public const uint Error = 0x80020001;
    public const uint IllegalContext = 0x80020064;
    public const uint IllegalInterrupt = 0x80020065;
    public const uint InterruptsDisabled = 0x80020066;
    public const uint FoundHandler = 0x80020067;
    public const uint HandlerNotFound = 0x80020068;
    public const uint IllegalPermission = 0x800200D1;
    public const uint IllegalArgument = 0x800200D2;
    public const uint IllegalAddress = 0x800200D3;
    public const uint IllegalMemoryBlockType = 0x800200D8;
    public const uint MemoryBlockAllocationFailed = 0x800200D9;
    public const uint IllegalAlignment = 0x800200E4;
    public const uint UnknownUid = 0x800200CB;
    public const uint IllegalObject = 0x8002012D;
    public const uint UnknownModule = 0x8002012E;
    public const uint FileError = 0x80020130;
    public const uint NotStarted = 0x80020134;
    public const uint AlreadyStopped = 0x80020135;
    public const uint CannotStop = 0x80020136;
    public const uint NotRemovable = 0x80020138;
    public const uint LibraryNotYetLinked = 0x8002013A;
    public const uint IllegalLibrary = 0x8002013D;
    public const uint UnsupportedPrxType = 0x80020148;
    public const uint NoMemory = 0x80020190;
    public const uint IllegalAttributes = 0x80020191;
    public const uint IllegalPriority = 0x80020193;
    public const uint IllegalStackSize = 0x80020194;
    public const uint IllegalMode = 0x80020195;
    public const uint IllegalThreadId = 0x80020197;
    public const uint UnknownThreadId = 0x80020198;
    public const uint UnknownSemaphoreId = 0x80020199;
    public const uint UnknownEventFlagId = 0x8002019A;
    public const uint UnknownMessageBoxId = 0x8002019B;
    public const uint UnknownVariablePoolId = 0x8002019C;
    public const uint UnknownFixedPoolId = 0x8002019D;
    public const uint UnknownMessagePipeId = 0x8002019E;
    public const uint UnknownAlarmId = 0x8002019F;
    public const uint UnknownCallbackId = 0x800201A1;
    public const uint Dormant = 0x800201A2;
    public const uint NotDormant = 0x800201A4;
    public const uint CannotWait = 0x800201A7;
    public const uint WaitTimeout = 0x800201A8;
    public const uint WaitCancelled = 0x800201A9;
    public const uint SemaphoreZero = 0x800201AD;
    public const uint SemaphoreOverflow = 0x800201AE;
    public const uint EventFlagCondition = 0x800201AF;
    public const uint EventFlagMultipleWait = 0x800201B0;
    public const uint EventFlagIllegalPattern = 0x800201B1;
    public const uint NoMessage = 0x800201B2;
    public const uint MessagePipeFull = 0x800201B3;
    public const uint MessagePipeEmpty = 0x800201B4;
    public const uint WaitDeleted = 0x800201B5;
    public const uint IllegalMemoryBlock = 0x800201B6;
    public const uint IllegalMemorySize = 0x800201B7;
    public const uint IllegalSize = 0x800201BC;
    public const uint IllegalCount = 0x800201BD;
    public const uint UnknownTimerId = 0x800201BE;
    public const uint IllegalTimerId = 0x800201BF;
    public const uint UnknownMutexId = 0x800201C3;
    public const uint MutexLocked = 0x800201C4;
    public const uint MutexNotLocked = 0x800201C5;
    public const uint MutexLockOverflow = 0x800201C6;
    public const uint MutexUnlockUnderflow = 0x800201C7;
    public const uint MutexAlreadyLocked = 0x800201C8;
    public const uint DuplicateMessage = 0x800201C9;
    public const uint UnknownLightMutexId = 0x800201CA;
    public const uint TooManyFiles = 0x80020320;
    public const uint NoDevice = 0x80020321;
    public const uint BadFileDescriptor = 0x80020323;
    public const uint InvalidSeek = 0x80020324;
    public const uint NoCurrentDirectory = 0x8002032C;
    public const uint NameTooLong = 0x8002032D;

    /// <summary>An error code is a negative number in the caller's register.</summary>
    public static bool IsError(uint result)
    {
        return (int)result < 0;
    }
}
