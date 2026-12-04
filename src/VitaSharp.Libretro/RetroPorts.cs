using System.Runtime.InteropServices;

namespace VitaSharp.Libretro;

/// <summary>
/// The four controller ports, on the frontend's thread. libretro does not say whether a controller is there: RetroArch
/// plugs one in every port. So a controller is the console's from its first button on, as a real one is turned on with a
/// button, until the frontend takes it out of its port. The first port always has one.
/// </summary>
internal static unsafe class RetroPorts
{
    public const int Count = 4;

    private static readonly bool[] s_empty = new bool[Count];
    private static readonly bool[] s_on = new bool[Count];

    // the frontend keeps the pointers: these live as long as the library
    private static readonly RetroControllerInfo* s_controllers = BuildControllers();
    private static readonly RetroInputDescriptor* s_descriptors = BuildDescriptors();

    /// <summary>Puts the ports and the names of their buttons in the frontend's menu.</summary>
    public static void Declare()
    {
        if (RetroCore.Environment != null)
        {
            RetroCore.Environment(RetroDeviceApi.EnvironmentSetControllerInfo, s_controllers);
            RetroCore.Environment(RetroDeviceApi.EnvironmentSetInputDescriptors, s_descriptors);
        }
    }

    /// <summary>The frontend plugged <paramref name="device"/> in a port, or took out what was there.</summary>
    public static void Plug(uint port, uint device)
    {
        if (port is > 0 and < Count)
        {
            s_empty[port] = device == RetroDeviceApi.DeviceNone;
            s_on[port] &= !s_empty[port];
        }
    }

    /// <summary>Every port as before the frontend said anything.</summary>
    public static void Forget()
    {
        Array.Clear(s_empty);
        Array.Clear(s_on);
    }

    /// <summary>Whether the port has a controller that is on.</summary>
    /// <param name="port">1 to 3 (the second controller is in port 1).</param>
    /// <param name="pressed">A button of it is held: that turns it on.</param>
    public static bool IsOn(int port, bool pressed)
    {
        s_on[port] |= pressed && !s_empty[port];
        return s_on[port];
    }

    private static RetroControllerInfo* BuildControllers()
    {
        var type = (RetroControllerDescription*)NativeMemory.Alloc((nuint)sizeof(RetroControllerDescription));
        *type = new RetroControllerDescription { Name = Text("Controller"), Id = RetroApi.DeviceJoypad };
        var ports = (RetroControllerInfo*)NativeMemory.AllocZeroed(Count + 1, (nuint)sizeof(RetroControllerInfo));
        for (int port = 0; port < Count; port++)
        {
            ports[port] = new RetroControllerInfo { Types = type, TypeCount = 1 };
        }

        return ports;
    }

    private static RetroInputDescriptor* BuildDescriptors()
    {
        (uint Device, uint Index, uint Id, string Name)[] controls =
        [
            Button(RetroPadButton.B, "Cross"),
            Button(RetroPadButton.A, "Circle"),
            Button(RetroPadButton.Y, "Square"),
            Button(RetroPadButton.X, "Triangle"),
            Button(RetroPadButton.Up, "Up"),
            Button(RetroPadButton.Down, "Down"),
            Button(RetroPadButton.Left, "Left"),
            Button(RetroPadButton.Right, "Right"),
            Button(RetroPadButton.L, "L"),
            Button(RetroPadButton.R, "R"),
            Button(RetroPadButton.L3, "L3 (PS TV)"),
            Button(RetroPadButton.R3, "R3 (PS TV)"),
            Button(RetroPadButton.L2, "L2 (PS TV)"),
            Button(RetroPadButton.Select, "Select"),
            Button(RetroPadButton.Start, "Start"),
            (RetroApi.DeviceAnalog, RetroApi.AnalogLeft, RetroApi.AnalogX, "Left stick X"),
            (RetroApi.DeviceAnalog, RetroApi.AnalogLeft, RetroApi.AnalogY, "Left stick Y"),
            (RetroApi.DeviceAnalog, RetroApi.AnalogRight, RetroApi.AnalogX, "Right stick X"),
            (RetroApi.DeviceAnalog, RetroApi.AnalogRight, RetroApi.AnalogY, "Right stick Y"),
        ];
        // R2, and the end of the list
        var descriptors = (RetroInputDescriptor*)NativeMemory.AllocZeroed((nuint)((controls.Length + 1) * Count + 1), (nuint)sizeof(RetroInputDescriptor));
        RetroInputDescriptor* next = descriptors;
        foreach ((uint device, uint index, uint id, string name) in controls)
        {
            byte* text = Text(name);
            for (uint port = 0; port < Count; port++)
            {
                *next++ = new RetroInputDescriptor { Port = port, Device = device, Index = index, Id = id, Description = text };
            }
        }

        byte* r2 = Text("R2 (PS TV)");
        byte* firstR2 = Text("R2 (PS TV), touch the rear panel (hold)");
        for (uint port = 0; port < Count; port++)
        {
            *next++ = new RetroInputDescriptor
            {
                Port = port,
                Device = RetroApi.DeviceJoypad,
                Id = (uint)RetroPadButton.R2,
                Description = port == 0 ? firstR2 : r2,
            };
        }

        return descriptors;
    }

    private static (uint Device, uint Index, uint Id, string Name) Button(RetroPadButton button, string name)
    {
        return (RetroApi.DeviceJoypad, 0, (uint)button, name);
    }

    private static byte* Text(string text) => (byte*)Marshal.StringToCoTaskMemUTF8(text);
}
