using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace VitaSharp.HostDevices;

/// <summary>HID devices on Windows: the configuration manager's list, and files that are read.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class HidWindows : IHidSystem
{
    private const int Ok = 0, BufferTooSmall = 26, Attempts = 3;
    private const int AccessDenied = 5, SharingViolation = 32;

    /// <summary>GUID_DEVINTERFACE_HID.</summary>
    private static readonly Guid s_hid = new("4d1e55b2-f16f-11cf-88cb-001111000030");

    public void List(List<HidEntry> devices)
    {
        Guid hid = s_hid;
        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            if (CM_Get_Device_Interface_List_SizeW(out uint length, &hid, null, 0) != Ok)
            {
                return;
            }

            char[] names = new char[length];
            int result;
            fixed (char* buffer = names)
            {
                result = CM_Get_Device_Interface_ListW(&hid, null, buffer, length, 0);
            }

            if (result == BufferTooSmall)
            {
                continue; // a device came between the two calls
            }

            if (result == Ok)
            {
                foreach (string path in new string(names).Split('\0', StringSplitOptions.RemoveEmptyEntries))
                {
                    devices.Add(new HidEntry(path, HidSystem.NumberAfter(path, "vid"), HidSystem.NumberAfter(path, "pid")));
                }
            }

            return;
        }
    }

    public IHidReader? Open(string path, out string error)
    {
        const uint GenericRead = 0x80000000, ShareReadWrite = 3, OpenExisting = 3, Overlapped = 0x40000000;
        SafeFileHandle file = CreateFileW(path, GenericRead, ShareReadWrite, 0, OpenExisting, Overlapped, 0);
        int code = Marshal.GetLastPInvokeError();
        if (!file.IsInvalid)
        {
            error = "";
            return new Reader(file);
        }

        file.Dispose();
        error = code is AccessDenied or SharingViolation
            ? $"another program keeps it for itself (error {code})"
            : $"Windows does not open it (error {code})";
        return null;
    }

    private sealed class Reader : IHidReader
    {
        private const int BufferSize = 1024; // more than any report
        private const int IoPending = 997;

        private readonly SafeFileHandle _file;
        private readonly ManualResetEvent _done = new(false);
        private readonly NativeOverlapped* _overlapped = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
        private readonly byte* _buffer = (byte*)NativeMemory.Alloc(BufferSize);
        private bool _isReading;

        public Reader(SafeFileHandle file)
        {
            _file = file;
            _overlapped->EventHandle = _done.SafeWaitHandle.DangerousGetHandle();
        }

        public int Read(Span<byte> report, int timeoutMs)
        {
            if (!_isReading)
            {
                _done.Reset();
                if (ReadFile(_file, _buffer, BufferSize, null, _overlapped) == 0 && Marshal.GetLastPInvokeError() != IoPending)
                {
                    return -1;
                }

                _isReading = true;
            }

            if (!_done.WaitOne(timeoutMs))
            {
                return 0; // the same read goes on in the next call
            }

            _isReading = false;
            if (GetOverlappedResult(_file, _overlapped, out uint length, 0) == 0)
            {
                return -1;
            }

            int taken = Math.Min((int)length, report.Length);
            new ReadOnlySpan<byte>(_buffer, taken).CopyTo(report);
            return taken;
        }

        public void Dispose()
        {
            if (_isReading)
            {
                // Windows writes into the buffer until the read has ended
                _ = CancelIoEx(_file, _overlapped);
                _ = GetOverlappedResult(_file, _overlapped, out _, 1);
                _isReading = false;
            }

            _file.Dispose();
            _done.Dispose();
            NativeMemory.Free(_overlapped);
            NativeMemory.Free(_buffer);
        }
    }

    [LibraryImport("cfgmgr32")]
    private static partial int CM_Get_Device_Interface_List_SizeW(out uint length, Guid* interfaceClass, char* deviceId, uint flags);

    [LibraryImport("cfgmgr32")]
    private static partial int CM_Get_Device_Interface_ListW(Guid* interfaceClass, char* deviceId, char* buffer, uint length, uint flags);

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial int ReadFile(SafeFileHandle file, byte* buffer, int length, uint* read, NativeOverlapped* overlapped);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial int GetOverlappedResult(SafeFileHandle file, NativeOverlapped* overlapped, out uint transferred, int wait);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial int CancelIoEx(SafeFileHandle file, NativeOverlapped* overlapped);
}
