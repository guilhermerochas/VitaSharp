using System.Reflection;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Media;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The alpha byte of the packed RGB camera formats. On the Vita, SceCamera converts the sensor's frame to ARGB / ABGR
/// with the image format transfer unit, always passing a constant alpha of 0xFF (FW 3.74 SceCamera, the IFTU
/// conversion parameters of formats 3..5), so every pixel the game reads is opaque, with or without a picture. Without
/// a host camera the HLE filled the frame with grey 128 in all four bytes, so the alpha read 128 (TestGame
/// camera/back_abgr_alpha and front_abgr_alpha: "0 of 192").
/// </summary>
[Collection("guest")] // CameraLastRead and guest memory are shared with CameraHleTests and ArCameraReadTests
public sealed class CameraAlphaTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Width = 160;
    private const int Height = 120;
    private const int Size = Width * Height * 4;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vitasharp-cameraalpha-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        CameraLastRead.Clear();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, true);
        }
    }

    private static int Call(Camera camera, string name, params object[] args) =>
        (int)typeof(Camera).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(camera, args)!;

    /// <summary>Opens <paramref name="device"/> without a host camera, reads one frame into a buffer cleared to 0 and
    /// returns the bytes the game got.</summary>
    private byte[] ReadOneFrame(int device, int format)
    {
        GuestMemory memory = fixture.Memory;
        uint info = memory.Alloc(0x1000, "caminfo");
        uint read = memory.Alloc(0x1000, "camread");
        uint buffer = memory.Alloc(Size + 0x1000, "cambuf");
        var camera = new Camera { HostOverride = new HostServices() };
        try
        {
            GuestMemory.Fill(info, 0, 0x30);
            GuestMemory.W32(info + 0x00, 0x30);
            GuestMemory.Write<ushort>(info + 0x06, (ushort)format);
            GuestMemory.Write<ushort>(info + 0x08, 3); // 160x120
            GuestMemory.Write<ushort>(info + 0x0A, 30);
            GuestMemory.W32(info + 0x14, Size);
            GuestMemory.W32(info + 0x20, buffer); // the buffer given at open
            GuestMemory.Fill(buffer, 0, Size);
            Assert.Equal(0, Call(camera, "sceCameraOpen", device, info));
            Assert.Equal(0, Call(camera, "sceCameraStart", device));
            GuestMemory.Fill(read, 0, 0x48);
            GuestMemory.W32(read + 0x00, 0x48);
            GuestMemory.W32(read + 0x04, 0); // wait for the next frame
            Assert.Equal(0, Call(camera, "sceCameraRead", device, read));
            Assert.Equal(0u, GuestMemory.R32(read + 0x0C)); // a new frame
            byte[] pixels = GuestMemory.ReadSpan(buffer, Size).ToArray();
            Assert.Equal(0, Call(camera, "sceCameraStop", device));
            Assert.Equal(0, Call(camera, "sceCameraClose", device));
            return pixels;
        }
        finally
        {
            memory.Free(info);
            memory.Free(read);
            memory.Free(buffer);
        }
    }

    private static int OpaquePixels(byte[] pixels)
    {
        int opaque = 0;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] == 0xFF)
            {
                opaque++;
            }
        }

        return opaque;
    }

    [Theory]
    [InlineData(CameraLastRead.Back, VitaCameraFormat.Abgr)]
    [InlineData(CameraLastRead.Front, VitaCameraFormat.Abgr)]
    [InlineData(CameraLastRead.Back, VitaCameraFormat.Argb)]
    [InlineData(CameraLastRead.Front, VitaCameraFormat.Argb)]
    public void PackedRgbFramesAreOpaqueWithoutAHostCamera(int device, int format)
    {
        byte[] pixels = ReadOneFrame(device, format);

        Assert.Equal(Width * Height, OpaquePixels(pixels));
        Assert.Equal(128, pixels[0]); // the neutral grey picture itself does not change
        Assert.Equal(128, pixels[1]);
        Assert.Equal(128, pixels[2]);
    }

    [Theory]
    [InlineData(VitaCameraFormat.Abgr)]
    [InlineData(VitaCameraFormat.Argb)]
    public void EncodeWritesTheConstantAlphaWhateverTheSourceAlpha(int format)
    {
        // a host picture with a transparent pixel (an RGBA capture API that leaves alpha 0) still reaches the game opaque
        byte[] rgba = [10, 20, 30, 0, 40, 50, 60, 77];
        byte[] plane = new byte[8];

        CameraImage.Encode(rgba, 2, 1, format, true, 2, plane, default, default);

        Assert.Equal(0xFF, plane[3]);
        Assert.Equal(0xFF, plane[7]);
        byte[] colour = format == VitaCameraFormat.Abgr ? [10, 20, 30, 40, 50, 60] : [30, 20, 10, 60, 50, 40];
        Assert.Equal(colour, (byte[])[plane[0], plane[1], plane[2], plane[4], plane[5], plane[6]]);
    }

    [Fact]
    public void TheCaptureLineNamesTheFormatAndTheAlphaWritten()
    {
        CameraLastRead.Clear();
        ReadOneFrame(CameraLastRead.Back, VitaCameraFormat.Abgr);
        Directory.CreateDirectory(_folder);

        string line = Assert.Single(CameraLastRead.WritePngs(_folder));

        Assert.Contains("format=5 (ABGR)", line);
        Assert.Contains("alpha 255..255", line);
    }
}
