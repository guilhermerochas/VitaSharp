using System.Runtime.InteropServices;

namespace VitaSharp.HostDevices;

/// <summary>HID devices on Linux: the kernel's hidraw files. The kernel's own driver goes on giving the controller to every
/// program. Their permission is the distribution's choice (docs/libretro-install.md has the udev rule).</summary>
internal sealed unsafe partial class HidLinux : IHidSystem
{
    private const string Folder = "/sys/class/hidraw";
    private const int NotPermitted = 1, AccessDenied = 13; // EPERM, EACCES

    public void List(List<HidEntry> devices)
    {
        if (!Directory.Exists(Folder))
        {
            return;
        }

        foreach (string device in Directory.EnumerateFileSystemEntries(Folder))
        {
            try
            {
                (ushort vendor, ushort product) = HidSystem.FromUevent(File.ReadAllText(Path.Combine(device, "device", "uevent")));
                devices.Add(new HidEntry("/dev/" + Path.GetFileName(device), vendor, product));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // it was unplugged meanwhile
            }
        }
    }

    public IHidReader? Open(string path, out string error)
    {
        const int ReadOnly = 0, NonBlocking = 0x800, CloseOnExec = 0x80000; // the same on x64 and arm64
        int file = OpenFile(path, ReadOnly | NonBlocking | CloseOnExec);
        int code = Marshal.GetLastPInvokeError();
        if (file >= 0)
        {
            error = "";
            return new Reader(file);
        }

        error = code is NotPermitted or AccessDenied
            ? "this user may not read its hidraw file (a udev rule allows it: docs/libretro-install.md)"
            : $"Linux does not open it (error {code})";
        return null;
    }

    private sealed class Reader(int file) : IHidReader
    {
        private const int Interrupted = 4, Again = 11; // EINTR, EAGAIN

        public int Read(Span<byte> report, int timeoutMs)
        {
            const short Input = 1;
            var wait = new PollFile { File = file, Events = Input };
            int ready = Poll(&wait, 1, timeoutMs);
            if (ready <= 0)
            {
                return ready == 0 || Marshal.GetLastPInvokeError() == Interrupted ? 0 : -1;
            }

            fixed (byte* buffer = report)
            {
                nint length = ReadFile(file, buffer, (nuint)report.Length);
                if (length > 0)
                {
                    return (int)length;
                }

                return length < 0 && Marshal.GetLastPInvokeError() is Interrupted or Again ? 0 : -1;
            }
        }

        public void Dispose() => _ = CloseFile(file);
    }

    /// <summary>struct pollfd.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PollFile
    {
        public int File;
        public short Events, Returned;
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenFile(string path, int flags);

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static partial int Poll(PollFile* files, nuint count, int timeoutMs);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static partial nint ReadFile(int file, byte* buffer, nuint length);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int CloseFile(int file);
}
