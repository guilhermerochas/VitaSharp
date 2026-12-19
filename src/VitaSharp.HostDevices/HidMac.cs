using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace VitaSharp.HostDevices;

/// <summary>HID devices on macOS (IOKit). A device is opened without kIOHIDOptionsTypeSeizeDevice, so the other programs keep it.</summary>
internal sealed unsafe partial class HidMac : IHidSystem
{
    private const string IoKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100;

    /// <summary>The path is the device's number in the I/O registry.</summary>
    public void List(List<HidEntry> devices)
    {
        // the call takes the dictionary
        if (IOServiceGetMatchingServices(0, IOServiceMatching("IOHIDDevice"), out uint iterator) != 0)
        {
            return;
        }

        uint service;
        while ((service = IOIteratorNext(iterator)) != 0)
        {
            if (IORegistryEntryGetRegistryEntryID(service, out ulong id) == 0)
            {
                devices.Add(new HidEntry(id.ToString(CultureInfo.InvariantCulture), Number(service, "VendorID"), Number(service, "ProductID")));
            }

            _ = IOObjectRelease(service);
        }

        _ = IOObjectRelease(iterator);
    }

    public IHidReader? Open(string path, out string error)
    {
        uint service = IOServiceGetMatchingService(0, IORegistryEntryIDMatching(ulong.Parse(path, CultureInfo.InvariantCulture)));
        nint device = 0;
        if (service != 0)
        {
            device = IOHIDDeviceCreate(0, service);
            _ = IOObjectRelease(service);
        }

        if (device == 0)
        {
            error = "it is gone";
            return null;
        }

        int result = IOHIDDeviceOpen(device, 0);
        if (result != 0)
        {
            CFRelease(device);
            error = $"macOS does not open it (error 0x{result:x8})";
            return null;
        }

        error = "";
        return new Reader(device);
    }

    private static ushort Number(uint service, string name)
    {
        nint key = CFStringCreateWithCString(0, name, Utf8);
        nint number = IORegistryEntryCreateCFProperty(service, key, 0, 0);
        CFRelease(key);
        if (number == 0)
        {
            return 0;
        }

        const nint Int32 = 3; // kCFNumberSInt32Type
        int value = 0;
        bool isNumber = CFGetTypeID(number) == CFNumberGetTypeID() && CFNumberGetValue(number, Int32, &value) != 0;
        CFRelease(number);
        return isNumber ? (ushort)value : (ushort)0;
    }

    /// <summary>The reports come to the run loop of the thread that opened the device, which is the one that reads.</summary>
    private sealed class Reader : IHidReader
    {
        private const int BufferSize = 1024;

        private readonly nint _device;
        private readonly nint _mode = CFStringCreateWithCString(0, "kCFRunLoopDefaultMode", Utf8);
        private readonly nint _runLoop = CFRunLoopGetCurrent();
        private readonly byte* _buffer = (byte*)NativeMemory.Alloc(BufferSize);
        private readonly byte[] _report = new byte[BufferSize];
        private GCHandle _self;
        private int _length;
        private bool _isGone;

        public Reader(nint device)
        {
            _device = device;
            _self = GCHandle.Alloc(this);
            nint context = GCHandle.ToIntPtr(_self);
            IOHIDDeviceRegisterInputReportCallback(device, _buffer, BufferSize, &Report, context);
            IOHIDDeviceRegisterRemovalCallback(device, &Removed, context);
            IOHIDDeviceScheduleWithRunLoop(device, _runLoop, _mode);
        }

        public int Read(Span<byte> report, int timeoutMs)
        {
            const int Finished = 1; // kCFRunLoopRunFinished: the run loop has no device any more
            _length = 0;
            int result = CFRunLoopRunInMode(_mode, timeoutMs / 1000.0, 1);
            if (_isGone || result == Finished)
            {
                return -1;
            }

            int taken = Math.Min(_length, report.Length);
            _report.AsSpan(0, taken).CopyTo(report);
            return taken;
        }

        public void Dispose()
        {
            IOHIDDeviceRegisterInputReportCallback(_device, _buffer, BufferSize, null, 0);
            IOHIDDeviceRegisterRemovalCallback(_device, null, 0);
            IOHIDDeviceUnscheduleFromRunLoop(_device, _runLoop, _mode);
            _ = IOHIDDeviceClose(_device, 0);
            CFRelease(_device);
            CFRelease(_mode);
            _self.Free();
            NativeMemory.Free(_buffer);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void Report(nint context, int result, nint sender, int type, uint number, byte* report, nint length)
        {
            if (result == 0 && GCHandle.FromIntPtr(context).Target is Reader reader)
            {
                // with the report's number first, as on the other systems
                reader._length = (int)Math.Min(length, BufferSize);
                new ReadOnlySpan<byte>(report, reader._length).CopyTo(reader._report);
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void Removed(nint context, int result, nint sender)
        {
            if (GCHandle.FromIntPtr(context).Target is Reader reader)
            {
                reader._isGone = true;
            }
        }
    }

    [LibraryImport(IoKit, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint IOServiceMatching(string name);

    [LibraryImport(IoKit)]
    private static partial nint IORegistryEntryIDMatching(ulong id);

    [LibraryImport(IoKit)]
    private static partial int IOServiceGetMatchingServices(uint port, nint matching, out uint iterator);

    [LibraryImport(IoKit)]
    private static partial uint IOServiceGetMatchingService(uint port, nint matching);

    [LibraryImport(IoKit)]
    private static partial uint IOIteratorNext(uint iterator);

    [LibraryImport(IoKit)]
    private static partial int IOObjectRelease(uint item);

    [LibraryImport(IoKit)]
    private static partial int IORegistryEntryGetRegistryEntryID(uint entry, out ulong id);

    [LibraryImport(IoKit)]
    private static partial nint IORegistryEntryCreateCFProperty(uint entry, nint key, nint allocator, uint options);

    [LibraryImport(IoKit)]
    private static partial nint IOHIDDeviceCreate(nint allocator, uint service);

    [LibraryImport(IoKit)]
    private static partial int IOHIDDeviceOpen(nint device, uint options);

    [LibraryImport(IoKit)]
    private static partial int IOHIDDeviceClose(nint device, uint options);

    [LibraryImport(IoKit)]
    private static partial void IOHIDDeviceScheduleWithRunLoop(nint device, nint runLoop, nint mode);

    [LibraryImport(IoKit)]
    private static partial void IOHIDDeviceUnscheduleFromRunLoop(nint device, nint runLoop, nint mode);

    [LibraryImport(IoKit)]
    private static partial void IOHIDDeviceRegisterInputReportCallback(nint device, byte* report, nint length,
        delegate* unmanaged[Cdecl]<nint, int, nint, int, uint, byte*, nint, void> callback, nint context);

    [LibraryImport(IoKit)]
    private static partial void IOHIDDeviceRegisterRemovalCallback(nint device, delegate* unmanaged[Cdecl]<nint, int, nint, void> callback, nint context);

    [LibraryImport(CoreFoundation, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint CFStringCreateWithCString(nint allocator, string text, uint encoding);

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(nint item);

    [LibraryImport(CoreFoundation)]
    private static partial nuint CFGetTypeID(nint item);

    [LibraryImport(CoreFoundation)]
    private static partial nuint CFNumberGetTypeID();

    [LibraryImport(CoreFoundation)]
    private static partial byte CFNumberGetValue(nint number, nint type, int* value);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFRunLoopGetCurrent();

    [LibraryImport(CoreFoundation)]
    private static partial int CFRunLoopRunInMode(nint mode, double seconds, byte returnAfterOne);
}
