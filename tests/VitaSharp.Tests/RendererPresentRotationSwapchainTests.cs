using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The swapchain of a turned display from its creation to its end (VulkanRenderer.Swapchain.cs): created, acquired,
/// drawn, presented, replaced, detached and handed over, with and without VITASHARP_PRESENT_PREROTATE, from each place the
/// presents are made. The software driver has no turned display: the test changes what it says of the surface
/// (<see cref="VulkanRendererOptions.SurfaceCapabilitiesForTests"/>). SwiftShader and lavapipe do not look at
/// preTransform and take images of any size on a surface without a window, so everything from vkCreateSwapchainKHR on is
/// the driver's own; only the panel that would show the images turned is missing. What the images hold is compared pixel
/// by pixel in <see cref="RendererPresentRotationTests"/>, through the same recording.
/// </summary>
[Collection("guest")]
public sealed class RendererPresentRotationSwapchainTests(GuestMemoryFixture fixture)
{
    private const SurfaceTransformFlagsKHR Identity = SurfaceTransformFlagsKHR.IdentityBitKhr;
    private const SurfaceTransformFlagsKHR Rotate90 = SurfaceTransformFlagsKHR.Rotate90BitKhr;
    private const SurfaceTransformFlagsKHR Rotate180 = SurfaceTransformFlagsKHR.Rotate180BitKhr;
    private const SurfaceTransformFlagsKHR Rotate270 = SurfaceTransformFlagsKHR.Rotate270BitKhr;

    /// <summary>[Theory] skipped as <see cref="SoftwareVulkanHeadlessFactAttribute"/>.</summary>
    public sealed class HeadlessTheoryAttribute : TheoryAttribute
    {
        public HeadlessTheoryAttribute()
        {
            if ((SoftwareVulkan.SkipReason ?? ShadercAvailability.SkipReason ?? SoftwareVulkan.HeadlessSurfaceSkipReason) is { } reason)
            {
                Skip = reason;
            }
        }
    }

    /// <summary>[Fact] skipped as <see cref="RendererValidationTests.ValidationFactAttribute"/> and without a surface
    /// that needs no window.</summary>
    public sealed class HeadlessValidationFactAttribute : FactAttribute
    {
        public HeadlessValidationFactAttribute()
        {
            if ((new RendererValidationTests.ValidationFactAttribute().Skip ?? SoftwareVulkan.HeadlessSurfaceSkipReason) is { } reason)
            {
                Skip = reason;
            }
        }
    }

    /// <summary>A surface without a window that says it is on a phone's display: turned, of a given size, and with
    /// VK_SUBOPTIMAL_KHR as the answer to every acquire and present when asked to.</summary>
    private sealed unsafe class PhoneSurface(SurfaceTransformFlagsKHR transform) : IPresentationSurface
    {
        private int _swapchains;
        private int _reads;

        public SurfaceTransformFlagsKHR Transform { get; set; } = transform;

        public int Width { get; set; } = 960;

        public int Height { get; set; } = 544;

        public volatile bool Suboptimal;

        /// <summary>Once it has a swapchain, the surface gives its size in the panel's orientation.</summary>
        public bool TurnsExtent { get; set; }

        /// <summary>The surface gives the size it had when the last swapchain was made, as Android's does: the window's
        /// size is kept from the last vkQueuePresentKHR or connection (Surface.cpp, mDefaultWidth), and a new one is
        /// known only after the next. The front end's own size is always the new one.</summary>
        public bool KeepsExtent { get; set; }

        /// <summary>The answers to the next acquires and presents, in order, before <see cref="Suboptimal"/>'s.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<Result> Answers { get; } = new();

        private Extent2D _known;

        /// <summary>Runs once, right after the renderer was told what the surface is.</summary>
        public Action? AfterNextRead { get; set; }

        /// <summary>How often a swapchain was made (or tried, at 0x0): the renderer asks the front end's size once for
        /// each, and nowhere else.</summary>
        public int Swapchains => Volatile.Read(ref _swapchains);

        /// <summary>How often the renderer asked for the capabilities, for a swapchain or after a SUBOPTIMAL.</summary>
        public int Reads => Volatile.Read(ref _reads);

        public string[] RequiredInstanceExtensions => [ExtHeadlessSurface.ExtensionName, "VK_KHR_surface"];

        public (int Width, int Height) FramebufferSize
        {
            get
            {
                Interlocked.Increment(ref _swapchains);
                _known = new Extent2D((uint)Width, (uint)Height);
                return (Width, Height);
            }
        }

        public SurfaceKHR CreateSurface(Instance instance) => throw new NotSupportedException("needs the renderer's entry points");

        public SurfaceKHR CreateSurface(Vk vk, Instance instance)
        {
            if (!vk.TryGetInstanceExtension(instance, out ExtHeadlessSurface headless))
            {
                throw new NotSupportedException("VK_EXT_headless_surface is not available");
            }

            var info = new HeadlessSurfaceCreateInfoEXT { SType = StructureType.HeadlessSurfaceCreateInfoExt };
            SurfaceKHR surface;
            headless.CreateHeadlessSurface(instance, &info, null, &surface).Ok("vkCreateHeadlessSurfaceEXT");
            return surface;
        }

        public SurfaceCapabilitiesKHR Change(SurfaceCapabilitiesKHR capabilities)
        {
            Interlocked.Increment(ref _reads);
            capabilities.CurrentTransform = Transform;
            capabilities.SupportedTransforms = Identity | Rotate90 | Rotate180 | Rotate270;
            // the window's orientation, as Android's
            Extent2D extent = KeepsExtent && _known.Width != 0 ? _known : new Extent2D((uint)Width, (uint)Height);
            bool sideways = Transform is Rotate90 or Rotate270;
            capabilities.CurrentExtent = TurnsExtent && sideways && Swapchains > 0 ? new Extent2D(extent.Height, extent.Width) : extent;
            Action? after = AfterNextRead;
            AfterNextRead = null;
            after?.Invoke();
            return capabilities;
        }

        public Result Change(Result result)
        {
            if (Answers.TryDequeue(out Result answer))
            {
                return answer;
            }

            return result == Result.Success && Suboptimal ? Result.SuboptimalKhr : result;
        }
    }

    /// <summary>A renderer presenting the texture workload to a <see cref="PhoneSurface"/>. The driver is the test's
    /// choice (<see cref="SoftwareVulkan.Use"/>).</summary>
    private sealed class Session : IDisposable
    {
        private readonly HleHarness _harness;
        private readonly VulkanRendererOptions _options;
        private readonly RendererTextureTests.Workload _workload;
        private readonly string _presentThread;
        private readonly bool _prerotate;
        private int _presents;

        public Session(GuestMemoryFixture fixture, PhoneSurface surface, string presentThread, bool prerotate, bool validation = false)
        {
            Surface = surface;
            _presentThread = presentThread;
            _prerotate = prerotate;
            _options = new VulkanRendererOptions
            {
                Surface = surface,
                VSync = false,
                Validation = validation,
                SurfaceCapabilitiesForTests = capabilities => Surface.Change(capabilities),
                SwapchainResultForTests = result => Surface.Change(result),
            };
            _harness = new HleHarness(fixture, "vkturnedswapchain");
            try
            {
                _workload = new RendererTextureTests.Workload(_harness, multisample: 0);
                Renderer = Create();
                _harness.Emu.Gpu.Backend = Renderer;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>The window's surface now (the one <see cref="Attach"/> gave, if any).</summary>
        public PhoneSurface Surface { get; private set; }

        public VulkanRenderer Renderer { get; private set; }

        /// <summary>The calls of vkQueuePresentKHR so far.</summary>
        public int Presents => Volatile.Read(ref _presents);

        private VulkanRenderer Create()
        {
            string? savedThread = Environment.GetEnvironmentVariable(EnvVars.PresentThread);
            string? savedPrerotate = Environment.GetEnvironmentVariable(EnvVars.PresentPrerotate);
            Environment.SetEnvironmentVariable(EnvVars.PresentThread, _presentThread);
            Environment.SetEnvironmentVariable(EnvVars.PresentPrerotate, _prerotate ? "1" : null);
            try
            {
                var renderer = new VulkanRenderer(_options);
                if (_presentThread == "queue")
                {
                    // the software drivers have one queue: the renderer's stands for the presents' own
                    renderer.CoreForTests.SetPresentQueueForTests(renderer.CoreForTests.Queue);
                }

                renderer.PresentCallForTests = () => Interlocked.Increment(ref _presents);
                return renderer;
            }
            finally
            {
                Environment.SetEnvironmentVariable(EnvVars.PresentThread, savedThread);
                Environment.SetEnvironmentVariable(EnvVars.PresentPrerotate, savedPrerotate);
            }
        }

        /// <summary>Draws and flips <paramref name="count"/> frames; with <paramref name="presented"/> each one reaches
        /// vkQueuePresentKHR once, otherwise none does.</summary>
        public void Frames(int count, bool presented = true)
        {
            int expected = Presents + (presented ? count : 0);
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(1, _workload.Run(_workload.Textures.Count));
            }

            _harness.Emu.Gpu.WaitIdle();
            // the last present may still be with the present thread; the limit only ends a test that failed
            SpinWait.SpinUntil(() => Presents >= expected, TimeSpan.FromSeconds(30));
            Assert.Equal(expected, Presents);
        }

        /// <summary>An F8 capture's context.txt now.</summary>
        public string Context()
        {
            return VitaSharp.Core.Capture.CaptureContext.Describe(_harness.Emu, "stop").Replace("\r\n", "\n");
        }

        public void Detach()
        {
            _harness.Emu.Gpu.WaitIdle();
            Renderer.DetachSurface();
        }

        public void Attach(PhoneSurface surface)
        {
            Surface = surface;
            Renderer.AttachSurface(surface);
        }

        /// <summary>A state load: the next renderer takes the device, the surface and the swapchain.</summary>
        public void Replace()
        {
            GpuQueue gpu = _harness.Emu.Gpu;
            gpu.ReplaceBackend(Create, sameTitle: true);
            Renderer = Assert.IsType<VulkanRenderer>(gpu.Backend);
            Assert.True(Renderer.DeviceKept);
        }

        public void Dispose()
        {
            GpuQueue gpu = _harness.Emu.Gpu;
            gpu.WaitIdle();
            gpu.Backend?.Dispose();
            gpu.Backend = null;
            _options.ReleaseKeptDevice();
            _harness.Dispose();
        }
    }

    private static string Line(int width, int height, SurfaceTransformFlagsKHR transform)
    {
        (int imageWidth, int imageHeight, int turn) = transform switch
        {
            Rotate90 => (height, width, 90),
            Rotate180 => (width, height, 180),
            _ => (height, width, 270),
        };
        return $"{imageWidth}x{imageHeight} images, window {width}x{height}, preTransform {transform}, surface {transform}: turned {turn} degrees by the renderer";
    }

    /// <summary>
    /// A phone held on its side with the key: every frame is presented, once, through all a window goes through, and a
    /// swapchain is made exactly when the surface changed. Android answers SUBOPTIMAL when the display turned by half a turn (the
    /// window keeps its size, so no resize comes): that makes one swapchain; the same answer with the same turn makes none.
    /// </summary>
    [HeadlessTheory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("queue")]
    public void ATurnedDisplayIsPresentedToThroughTheWindowsWholeLife(string presentThread)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        WholeLife(presentThread, validation: false);
    }

    private void WholeLife(string presentThread, bool validation)
    {
        var first = new PhoneSurface(Rotate90);
        using var session = new Session(fixture, first, presentThread, prerotate: true, validation);
        Assert.Equal(Line(960, 544, Rotate90), session.Renderer.PresentationLine);
        session.Frames(5); // more than the swapchain's images
        Assert.Equal(1, first.Swapchains);

        first.Width = 1280;
        first.Height = 720;
        session.Renderer.NotifyResized();
        session.Frames(4);
        Assert.Equal(Line(1280, 720, Rotate90), session.Renderer.PresentationLine);
        Assert.Equal(2, first.Swapchains);

        first.Transform = Rotate270;
        first.Suboptimal = true;
        session.Frames(5);
        Assert.Equal(Line(1280, 720, Rotate270), session.Renderer.PresentationLine);
        Assert.Equal(3, first.Swapchains);

        session.Detach();
        Assert.Null(session.Renderer.PresentationLine);
        session.Frames(2, presented: false);

        var second = new PhoneSurface(Rotate180);
        session.Attach(second);
        session.Frames(4);
        Assert.Equal(Line(960, 544, Rotate180), session.Renderer.PresentationLine);
        Assert.Equal((3, 1), (first.Swapchains, second.Swapchains));

        second.Transform = Rotate90;
        session.Replace();
        session.Frames(4);
        Assert.Equal(Line(960, 544, Rotate90), session.Renderer.PresentationLine);
        Assert.Equal(2, second.Swapchains);
        Assert.Equal(presentThread == "queue", session.Renderer.PresentsOnOwnQueue > 0);
        Assert.Equal(0, session.Renderer.PresentsWithNoQueueToSpare);
    }

    /// <summary>
    /// Neighbour: a surface that gives its size in the panel's orientation from the first swapchain on. AOSP's does not
    /// (the swapchain's size goes to mReqWidth, currentExtent comes from mDefaultWidth), and the specification leaves it
    /// open: the window and the images are the same through a resize, a SUBOPTIMAL of a half turn without a resize, and an
    /// OUT_OF_DATE from the acquire (that frame is not shown) and from the present (it was).
    /// </summary>
    [HeadlessTheory]
    [InlineData(Rotate90, Rotate270)]
    [InlineData(Rotate270, Rotate90)]
    public void AnExtentInThePanelsOrientationIsNotTurnedTwice(SurfaceTransformFlagsKHR transform, SurfaceTransformFlagsKHR opposite)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var surface = new PhoneSurface(transform) { TurnsExtent = true };
        using var session = new Session(fixture, surface, "", prerotate: true);
        session.Frames(4);
        Assert.Equal(Line(960, 544, transform), session.Renderer.PresentationLine);

        surface.Width = 1280;
        surface.Height = 720;
        session.Renderer.NotifyResized();
        session.Frames(4);
        Assert.Equal(Line(1280, 720, transform), session.Renderer.PresentationLine);
        Assert.Equal(2, surface.Swapchains);

        surface.Transform = opposite;
        surface.Suboptimal = true;
        session.Frames(5);
        Assert.Equal(Line(1280, 720, opposite), session.Renderer.PresentationLine);
        Assert.Equal(3, surface.Swapchains);

        surface.Suboptimal = false;
        surface.Answers.Enqueue(Result.ErrorOutOfDateKhr);
        session.Frames(1, presented: false);
        session.Frames(3);
        Assert.Equal(Line(1280, 720, opposite), session.Renderer.PresentationLine);
        Assert.Equal(4, surface.Swapchains);

        surface.Answers.Enqueue(Result.Success); // the acquire
        surface.Answers.Enqueue(Result.ErrorOutOfDateKhr); // the present
        session.Frames(4);
        Assert.Equal(Line(1280, 720, opposite), session.Renderer.PresentationLine);
        Assert.Equal(5, surface.Swapchains);
    }

    /// <summary>Neighbour: the same surface without the key: images of the window's size, OUT_OF_DATE included.</summary>
    [HeadlessTheory]
    [InlineData(Rotate90)]
    [InlineData(Rotate270)]
    public void WithoutTheKeyAnExtentInThePanelsOrientationIsTheWindows(SurfaceTransformFlagsKHR transform)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var surface = new PhoneSurface(transform) { TurnsExtent = true };
        using var session = new Session(fixture, surface, "", prerotate: false);
        session.Frames(2);
        surface.Answers.Enqueue(Result.ErrorOutOfDateKhr);
        session.Frames(1, presented: false);
        session.Frames(3);
        Assert.Equal($"960x544 images, window 960x544, preTransform {Identity}, surface {transform}: the compositor rotates", session.Renderer.PresentationLine);
        Assert.Equal(2, surface.Swapchains);
    }

    /// <summary>
    /// Fails without the fix: the surface's buffers were made smaller (VITASHARP_ANDROID_SURFACE_SIZE=game on a 2400x1080
    /// view) and no frame was presented between that and the new swapchain. The surface still gave the old size, Android
    /// answers SUBOPTIMAL to a turn only and never to a size, and the swapchain kept the old size until the next resize.
    /// </summary>
    [HeadlessTheory]
    [InlineData(false, Identity)]
    [InlineData(false, Rotate90)]
    [InlineData(true, Rotate90)]
    [InlineData(true, Rotate270)]
    public void ASizeTheSurfaceDidNotKnowYetIsReadAgain(bool prerotate, SurfaceTransformFlagsKHR transform)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var surface = new PhoneSurface(transform) { KeepsExtent = true, Width = 2400, Height = 1080 };
        using var session = new Session(fixture, surface, "", prerotate);
        session.Frames(2);
        Assert.Contains("window 2400x1080,", session.Renderer.PresentationLine);

        surface.Width = 1209;
        surface.Height = 544;
        session.Renderer.NotifyResized();
        session.Frames(5);

        Assert.Contains("window 1209x544,", session.Renderer.PresentationLine);
        Assert.Contains(prerotate ? "544x1209 images," : "1209x544 images,", session.Renderer.PresentationLine);
        Assert.Equal(3, surface.Swapchains); // the first one, the one of the old size, the right one
    }

    /// <summary>Fails without the fix: context.txt of an F8 capture had no count of the swapchains and not why the last one
    /// was made.</summary>
    [SoftwareVulkanHeadlessFact]
    public void ACaptureSaysHowManySwapchainsWereMadeAndWhy()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var surface = new PhoneSurface(Rotate90);
        using var session = new Session(fixture, surface, "", prerotate: true);
        session.Frames(3);
        Assert.Contains("\ngpu: swapchain 1 made, the last one: the renderer's first\n", session.Context());

        surface.Width = 1280;
        surface.Height = 720;
        session.Renderer.NotifyResized();
        session.Frames(2);
        Assert.Contains("\ngpu: swapchain 2 made, the last one: the window changed\n", session.Context());

        surface.Transform = Rotate270;
        surface.Suboptimal = true;
        session.Frames(3);
        surface.Suboptimal = false;
        Assert.Contains("\ngpu: swapchain 3 made, the last one: SUBOPTIMAL\n", session.Context());

        surface.Answers.Enqueue(Result.ErrorOutOfDateKhr);
        session.Frames(1, presented: false);
        session.Frames(2);
        Assert.Contains("\ngpu: swapchain 4 made, the last one: OUT_OF_DATE\n", session.Context());

        session.Detach();
        session.Attach(new PhoneSurface(Rotate90));
        session.Frames(2);
        Assert.Contains("\ngpu: swapchain 5 made, the last one: a new surface\n", session.Context());
    }

    /// <summary>Fails without the fix: the PERF measure keys line had no word on who turns the picture.</summary>
    [HeadlessTheory]
    [InlineData(true, Rotate90, "on, 90 degrees")]
    [InlineData(true, Rotate270, "on, 270 degrees")]
    [InlineData(true, Identity, "off: the display is not turned")]
    [InlineData(false, Rotate90, "off")]
    public void TheKeysLineSaysWhatTheRendererTurns(bool prerotate, SurfaceTransformFlagsKHR transform, string state)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var session = new Session(fixture, new PhoneSurface(transform), "", prerotate);
        session.Frames(1);
        Assert.Contains($", {EnvVars.PresentPrerotate} {state}, {EnvVars.MeasureGeometryOnce} off, ", session.Context());
    }

    /// <summary>Without the key the compositor turns the picture, as before: IDENTITY, images of the window's size, and
    /// the SUBOPTIMAL that Android then answers all the time is ignored without asking anything.</summary>
    [HeadlessTheory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("queue")]
    public void WithoutTheKeyTheCompositorTurnsThePicture(string presentThread)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var surface = new PhoneSurface(Rotate90) { Suboptimal = true };
        using var session = new Session(fixture, surface, presentThread, prerotate: false);
        session.Frames(5);
        Assert.Equal($"960x544 images, window 960x544, preTransform {Identity}, surface {Rotate90}: the compositor rotates", session.Renderer.PresentationLine);
        Assert.Equal((1, 1), (surface.Swapchains, surface.Reads));

        // turned by half a turn: still the compositor's
        surface.Transform = Rotate270;
        session.Renderer.NotifyResized();
        session.Frames(3);
        Assert.Equal($"960x544 images, window 960x544, preTransform {Identity}, surface {Rotate270}: the compositor rotates", session.Renderer.PresentationLine);
        Assert.Equal((2, 2), (surface.Swapchains, surface.Reads));
    }

    /// <summary>A surface that is not turned (a desktop window, a phone upright) is the same with the key and without.
    /// There a SUBOPTIMAL always asks for a new swapchain, as before.</summary>
    [HeadlessTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASurfaceThatIsNotTurnedIsTheSameWithTheKey(bool prerotate)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var surface = new PhoneSurface(Identity);
        using var session = new Session(fixture, surface, "", prerotate);
        session.Frames(4);
        Assert.Equal($"960x544 images, window 960x544, preTransform {Identity}, surface {Identity}", session.Renderer.PresentationLine);
        Assert.Equal(1, surface.Swapchains);

        surface.Suboptimal = true;
        session.Frames(1);
        surface.Suboptimal = false;
        session.Frames(3);
        Assert.Equal(2, surface.Swapchains);
    }

    /// <summary>
    /// The window's thread resizes while the renderer makes the swapchain of the resize before: what it read is old
    /// already. The frame is presented all the same, the next one gets the last size, and then no more swapchains are
    /// made. With the flag cleared after the surface was read, the window kept the size in between until the next resize.
    /// </summary>
    [HeadlessTheory]
    [InlineData(false, Identity)]
    [InlineData(false, Rotate90)]
    [InlineData(true, Rotate90)]
    public void AResizeWhileTheSwapchainIsMadeIsNotLost(bool prerotate, SurfaceTransformFlagsKHR transform)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var surface = new PhoneSurface(transform);
        using var session = new Session(fixture, surface, "", prerotate);
        session.Frames(2);
        surface.Width = 1280;
        surface.Height = 720;
        surface.AfterNextRead = () =>
        {
            surface.Width = 1600;
            surface.Height = 900;
            session.Renderer.NotifyResized();
        };
        session.Renderer.NotifyResized();

        session.Frames(1);
        Assert.Contains("window 1280x720,", session.Renderer.PresentationLine);
        session.Frames(1);
        Assert.Contains("window 1600x900,", session.Renderer.PresentationLine);
        session.Frames(4);
        Assert.Equal(3, surface.Swapchains);
    }

    /// <summary>The flag stays up while there is no swapchain to make: a window restored from 0x0 is presented to again
    /// without another resize.</summary>
    [HeadlessTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMinimizedWindowIsPresentedToAgainOnceItHasASize(bool prerotate)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var surface = new PhoneSurface(Rotate90);
        using var session = new Session(fixture, surface, "", prerotate);
        session.Frames(2);
        surface.Width = 0;
        surface.Height = 0;
        session.Renderer.NotifyResized();
        session.Frames(3, presented: false);

        surface.Width = 1280;
        surface.Height = 720;
        session.Frames(3);
        Assert.Contains("window 1280x720,", session.Renderer.PresentationLine);
        Assert.Equal(5, surface.Swapchains); // the first one, one try per frame at 0x0, the restored one
    }

    /// <summary>A swapchain that could not be made is tried again at the next frame.</summary>
    [SoftwareVulkanHeadlessFact]
    public void ASwapchainThatFailedIsStillDue()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var surface = new PhoneSurface(Rotate90);
        using var session = new Session(fixture, surface, "", prerotate: true);
        session.Frames(2);
        surface.Width = 1280;
        surface.Height = 720;
        surface.AfterNextRead = () => throw new InvalidOperationException("the surface is gone for a moment");
        session.Renderer.NotifyResized();
        session.Frames(1, presented: false);
        session.Frames(3);
        Assert.Equal(Line(1280, 720, Rotate90), session.Renderer.PresentationLine);
        Assert.Equal(2, surface.Swapchains);
    }

    /// <summary>
    /// The same life under the validation layer with synchronization validation: views, framebuffers and layouts of the
    /// swapchain's own images, and the acquire and present semaphores around the turned pass. The layer compares
    /// preTransform with what the driver itself supports (IDENTITY only), so that one error is expected: it also proves
    /// that the layer saw the turned swapchain and that its errors reach this test.
    /// </summary>
    [HeadlessValidationFact]
    [Trait("Category", "Slow")]
    public void TheTurnedSwapchainRunsWithoutOtherValidationErrors()
    {
        string[] errors = RendererValidationTests.ErrorsUnderTheLayer(() =>
        {
            foreach (string presentThread in new[] { "", "1", "queue" })
            {
                WholeLife(presentThread, validation: true);
            }
        });

        Assert.Contains(errors, l => l.Contains("preTransform"));
        string[] others = errors.Where(l => !l.Contains("preTransform")).ToArray();
        Assert.True(others.Length == 0, $"{others.Length} validation errors:\n" + string.Join("\n", others.Take(30)));
    }
}
