using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The NULL arguments of libsystemgesture (FW 3.74). sceSystemGestureGetPrimitiveTouchEvents (NID 0xC750D3DA) checks
/// the initialised flag first, then answers 0x80890001 for a NULL buffer, a capacity of 0 or a NULL count pointer
/// without writing the count. sceSystemGestureUpdateTouchRecognizerRectangle (NID 0xA9DB29F6) answers 0x80890001 for a
/// NULL recognizer or a NULL rectangle before it looks at the recognizer's created flag, and leaves the rectangle as it
/// was. The valid calls next to them keep answering 0.
/// </summary>
[Collection("guest")]
public sealed class SystemGestureNullArgumentTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int INVALID_ARG = unchecked((int)0x80890001);
    private const int NOT_INITIALIZED = unchecked((int)0x80890003);
    private const uint Untouched = 0xFFFF;

    private readonly HleHarness _harness = new(fixture, "gesturenull");

    private SystemGesture SystemGesture => _harness.Module<SystemGesture>();

    public void Dispose() => _harness.Dispose();

    /// <summary>One primitive update with a front sample of one contact, so there is one primitive event.</summary>
    private void OneContact()
    {
        uint front = _harness.Alloc(16 + 8 * 16);
        GuestMemory.Fill(front, 0, 16 + 8 * 16);
        GuestMemory.Write(front, 1_000_000_000_000ul);
        GuestMemory.W32(front + 12, 1);
        GuestMemory.Write(front + 16, (byte)5);
        GuestMemory.Write(front + 17, (byte)64);
        GuestMemory.Write(front + 18, (ushort)900);
        GuestMemory.Write(front + 20, (ushort)500);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureUpdatePrimitiveTouchRecognizer", front, 0u));
    }

    private uint Recognizer(uint rect)
    {
        uint rec = _harness.Alloc(307 * 8);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureCreateTouchRecognizer", rec, 2u, 0u, rect, 0u));
        return rec;
    }

    private uint Rect(short x, short y, short w, short h)
    {
        uint rect = _harness.Alloc(8);
        GuestMemory.Write(rect, x);
        GuestMemory.Write(rect + 2, y);
        GuestMemory.Write(rect + 4, w);
        GuestMemory.Write(rect + 6, h);
        return rect;
    }

    [Fact]
    public void PrimitiveEventsWithANullBufferAreABadArgumentAndLeaveTheCount()
    {
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        OneContact();
        uint count = _harness.Word(Untouched);
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEvents", 0u, 4u, new Ptr<uint>(count)));
        Assert.Equal(Untouched, GuestMemory.R32(count));
    }

    [Fact]
    public void PrimitiveEventsWithACapacityOfZeroAreABadArgumentAndLeaveTheCount()
    {
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        OneContact();
        uint buffer = _harness.Alloc(96 * 4);
        uint count = _harness.Word(Untouched);
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEvents", buffer, 0u, new Ptr<uint>(count)));
        Assert.Equal(Untouched, GuestMemory.R32(count));
    }

    [Fact]
    public void PrimitiveEventsWithANullCountAreABadArgument()
    {
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        OneContact();
        uint buffer = _harness.Alloc(96 * 4);
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEvents", buffer, 4u, new Ptr<uint>(0)));
    }

    [Fact]
    public void PrimitiveEventsCheckTheInitialisedFlagBeforeTheArguments()
    {
        uint count = _harness.Word(Untouched);
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEvents", 0u, 0u, new Ptr<uint>(count)));
        Assert.Equal(Untouched, GuestMemory.R32(count));
    }

    /// <summary>The neighbour that must not change: a valid buffer, capacity and count answer 0 with the events.</summary>
    [Fact]
    public void PrimitiveEventsWithAValidBufferStillAnswerTheEvents()
    {
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        OneContact();
        uint buffer = _harness.Alloc(96 * 4);
        uint count = _harness.Word(Untouched);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEvents", buffer, 4u, new Ptr<uint>(count)));
        Assert.Equal(1u, GuestMemory.R32(count));
        Assert.Equal(1u, GuestMemory.R32(buffer)); // BEGIN
        Assert.Equal((ushort)5, GuestMemory.Read<ushort>(buffer + 4));

        // a capacity of 1 still copies one event
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEvents", buffer, 1u, new Ptr<uint>(count)));
        Assert.Equal(1u, GuestMemory.R32(count));
    }

    [Fact]
    public void ANullRectangleIsABadArgumentAndKeepsTheRectangle()
    {
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        uint rec = Recognizer(Rect(10, 20, 300, 400));
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureUpdateTouchRecognizerRectangle", rec, 0u));
        uint info = _harness.Alloc(280);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetTouchRecognizerInformation", rec, info));
        Assert.Equal((short)10, GuestMemory.Read<short>(info + 8));
        Assert.Equal((short)300, GuestMemory.Read<short>(info + 12));
        Assert.Equal((short)400, GuestMemory.Read<short>(info + 14));
    }

    [Fact]
    public void ANullRectangleIsCheckedBeforeTheCreatedFlag()
    {
        uint unknown = _harness.Alloc(307 * 8);
        GuestMemory.Fill(unknown, 0, 307 * 8);
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureUpdateTouchRecognizerRectangle", unknown, 0u));
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureUpdateTouchRecognizerRectangle", 0u, Rect(0, 0, 10, 10)));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureUpdateTouchRecognizerRectangle", unknown, Rect(0, 0, 10, 10)));
    }

    /// <summary>The neighbour that must not change: a valid rectangle replaces the recognizer's area.</summary>
    [Fact]
    public void AValidRectangleStillReplacesTheArea()
    {
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        uint rec = Recognizer(Rect(10, 20, 300, 400));
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureUpdateTouchRecognizerRectangle", rec, Rect(1, 2, 50, 60)));
        uint info = _harness.Alloc(280);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetTouchRecognizerInformation", rec, info));
        Assert.Equal((short)1, GuestMemory.Read<short>(info + 8));
        Assert.Equal((short)50, GuestMemory.Read<short>(info + 12));
        Assert.Equal((short)60, GuestMemory.Read<short>(info + 14));
    }
}
