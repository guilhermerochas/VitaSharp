using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;
using VitaSharp.Core.Input;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

public sealed unsafe partial class VulkanRenderer
{
    private SwapchainKHR _swapchain;
    private Image[] _swapImages = [];
    /// <summary>Render-done semaphores, one per swapchain image index (kept across swapchain recreation).</summary>
    private readonly List<Silk.NET.Vulkan.Semaphore> _swapDone = new();
    private Extent2D _swapExtent;
    private Format _swapFormat;
    private bool _swapchainDirty, _swapchainZeroLogged;
    /// <summary>The swapchain's preTransform is not the surface's currentTransform (on purpose: IDENTITY on a rotated
    /// Android display). Android then returns VK_SUBOPTIMAL_KHR from every acquire and present; recreating the
    /// swapchain would not change that, so SUBOPTIMAL is ignored (OUT_OF_DATE and resizes still recreate it).</summary>
    private bool _suboptimalExpected;

    private const string FirstSwapchain = "the renderer's first";
    private const string WindowChanged = "the window changed";
    private const string NewSurface = "a new surface";
    private const string StaleSize = "the surface's size was not the window's yet";
    private const string SuboptimalResult = "SUBOPTIMAL";
    private const string OutOfDateResult = "OUT_OF_DATE";

    /// <summary>Why the next swapchain is due; of two reasons at once, the last one.</summary>
    private volatile string _swapchainReason = FirstSwapchain;
    private int _swapchainsMade;
    private string? _swapchainLine;

    /// <summary>For context.txt and report.txt of a capture: a swapchain is made with the GPU idle, so many of them are
    /// hitches, and the reason says whose.</summary>
    public string? SwapchainLine => Volatile.Read(ref _swapchainLine);

    /// <summary>A new swapchain before the next frame. Any thread.</summary>
    private void RequestSwapchain(string reason)
    {
        _swapchainReason = reason;
        Volatile.Write(ref _swapchainDirty, true);
    }

    /// <summary>What the surface is now: the only place that asks the driver.</summary>
    private Result ReadSurfaceCapabilities(out SurfaceCapabilitiesKHR capabilities)
    {
        Result result = _core.SurfaceExt!.GetPhysicalDeviceSurfaceCapabilities(_core.Physical, _core.Surface, out capabilities);
        if (_options.SurfaceCapabilitiesForTests is { } change)
        {
            capabilities = change(capabilities);
        }

        return result;
    }

    /// <summary>A swapchain for the surface as it is now; false while there is none to make (0x0: minimized). A
    /// <see cref="NotifyResized"/> from the window's thread meanwhile asks for the next one: the flag is cleared before
    /// the surface is read, never after, or that resize would be lost. A swapchain that failed is still due.</summary>
    private bool CreateSwapchain()
    {
        // a full fence: the surface is not read before the flag is seen cleared
        Interlocked.Exchange(ref _swapchainDirty, false);
        try
        {
            return CreateSwapchainCore();
        }
        catch
        {
            _swapchainDirty = true;
            throw;
        }
    }

    private bool CreateSwapchainCore()
    {
        string reason = _swapchainReason;
        KhrSurface khrSurface = _core.SurfaceExt!;
        KhrSwapchain khrSwapchain = _core.SwapchainExt!;
        ReadSurfaceCapabilities(out SurfaceCapabilitiesKHR caps);
        uint fc = 0;
        khrSurface.GetPhysicalDeviceSurfaceFormats(_core.Physical, _core.Surface, ref fc, null);
        var formats = new SurfaceFormatKHR[fc];
        fixed (SurfaceFormatKHR* p = formats)
        {
            khrSurface.GetPhysicalDeviceSurfaceFormats(_core.Physical, _core.Surface, ref fc, p);
        }

        SurfaceFormatKHR chosen = formats.FirstOrDefault(f => f.Format == Format.B8G8R8A8Unorm, formats[0]);
        if (formats.Any(f => f.Format == Format.R8G8B8A8Unorm) && !formats.Any(f => f.Format == Format.B8G8R8A8Unorm))
        {
            chosen = formats.First(f => f.Format == Format.R8G8B8A8Unorm);
        }

        uint pc = 0;
        khrSurface.GetPhysicalDeviceSurfacePresentModes(_core.Physical, _core.Surface, ref pc, null);
        var modes = new PresentModeKHR[pc];
        fixed (PresentModeKHR* p = modes)
        {
            khrSurface.GetPhysicalDeviceSurfacePresentModes(_core.Physical, _core.Surface, ref pc, p);
        }

        // VulkanRenderer.PresentTiming.cs
        PresentModeKHR mode = ChoosePresentMode(_options.VSync, OperatingSystem.IsAndroid() && LowLatency.Asked.Images, modes);

        (int w, int h) = _options.Surface!.FramebufferSize;
        Extent2D surfaceExtent = caps.CurrentExtent.Width != uint.MaxValue ? caps.CurrentExtent
            : new Extent2D((uint)Math.Clamp(w, (int)caps.MinImageExtent.Width, (int)caps.MaxImageExtent.Width),
                           (uint)Math.Clamp(h, (int)caps.MinImageExtent.Height, (int)caps.MaxImageExtent.Height));
        // Android reports the display's rotation as currentTransform (ROTATE_90 for a landscape app on a portrait
        // phone). By default the swapchain asks for IDENTITY in the window's orientation and the compositor rotates;
        // with VITASHARP_PRESENT_PREROTATE the renderer does (VulkanRenderer.PresentRotation.cs). Desktop surfaces are
        // always IDENTITY: nothing changes there.
        PresentOrientation orientation = PresentRotationMath.Choose(caps.CurrentTransform, caps.SupportedTransforms, surfaceExtent, w, h, _presentPrerotate);
        Extent2D extent = orientation.Image;
        _suboptimalExpected = orientation.SuboptimalExpected;
        if (extent.Width == 0 || extent.Height == 0)
        {
            if (!_swapchainZeroLogged)
            {
                _swapchainZeroLogged = true;
                Log.Info("Swapchain: the surface is 0x0 (minimized): no presentation until it has a size again");
            }

            _swapchainDirty = true;
            return false;
        }

        _swapchainZeroLogged = false;
        // Android: 3 images (triple buffering under FIFO) unless the driver needs more; minImageCount + 1 there gave 4
        // on drivers that report 3, one more frame of latency for nothing. The desktop is unchanged.
        uint count = OperatingSystem.IsAndroid() ? Math.Max(caps.MinImageCount, 3) : Math.Max(caps.MinImageCount + 1, 3);
        if (caps.MaxImageCount > 0)
        {
            count = Math.Min(count, caps.MaxImageCount);
        }

        SwapchainKHR old = _swapchain;
        var ci = new SwapchainCreateInfoKHR
        {
            SType = StructureType.SwapchainCreateInfoKhr,
            Surface = _core.Surface,
            MinImageCount = count,
            ImageFormat = chosen.Format,
            ImageColorSpace = chosen.ColorSpace,
            ImageExtent = extent,
            ImageArrayLayers = 1,
            ImageUsage = ImageUsageFlags.TransferDstBit | ImageUsageFlags.ColorAttachmentBit,
            ImageSharingMode = SharingMode.Exclusive,
            PreTransform = orientation.PreTransform,
            // opaque everywhere on desktop; Android surfaces typically only offer INHERIT
            CompositeAlpha = (caps.SupportedCompositeAlpha & CompositeAlphaFlagsKHR.OpaqueBitKhr) != 0 ? CompositeAlphaFlagsKHR.OpaqueBitKhr
                : (caps.SupportedCompositeAlpha & CompositeAlphaFlagsKHR.InheritBitKhr) != 0 ? CompositeAlphaFlagsKHR.InheritBitKhr
                : (CompositeAlphaFlagsKHR)((uint)caps.SupportedCompositeAlpha & (uint)-(int)caps.SupportedCompositeAlpha),
            PresentMode = mode,
            Clipped = true,
            OldSwapchain = old,
        };
        khrSwapchain.CreateSwapchain(_dev, in ci, null, out _swapchain).Ok("vkCreateSwapchainKHR");
        if (old.Handle != 0)
        {
            DestroyRotatedFramebuffers();
            khrSwapchain.DestroySwapchain(_dev, old, null);
        }

        uint ic = 0;
        khrSwapchain.GetSwapchainImages(_dev, _swapchain, ref ic, null);
        _swapImages = new Image[ic];
        fixed (Image* p = _swapImages)
        {
            khrSwapchain.GetSwapchainImages(_dev, _swapchain, ref ic, p);
        }
        // the semaphore a frame signals for its present belongs to the swapchain image, not to the frame in flight:
        // per frame, a frame signalled it again while the presentation of an earlier image could still be waiting on it
        // (validation: "may still be in use by VkSwapchainKHR")
        var sci = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo };
        while (_swapDone.Count < ic)
        {
            _vk.CreateSemaphore(_dev, in sci, null, out Silk.NET.Vulkan.Semaphore s).Ok("vkCreateSemaphore");
            _swapDone.Add(s);
        }
        _swapExtent = orientation.Window;
        _swapImageExtent = orientation.Image;
        _swapRotation = orientation.Rotation;
        _swapSurfaceTransform = caps.CurrentTransform;
        _swapFormat = chosen.Format;
        string presentation = DescribePresentation(orientation, caps.CurrentTransform);
        Volatile.Write(ref _presentationLine, presentation);
        Volatile.Write(ref _presentTurn, DescribeTurn(orientation.Rotation, caps.CurrentTransform));
        InputLatency.ImagesInEffect = $"{mode} x{ic}";
        _swapchainsMade++;
        Volatile.Write(ref _swapchainLine, $"{_swapchainsMade} made, the last one: {reason}");
        Log.Info($"Swapchain {extent.Width}x{extent.Height} {chosen.Format} {mode} ({ic} images): {presentation}; {reason}");
        if ((uint)w != caps.CurrentExtent.Width || (uint)h != caps.CurrentExtent.Height)
        {
            CheckSurfaceSize(caps.CurrentExtent);
        }

        return true;
    }

    /// <summary>
    /// The surface did not have the window's size when it was read. Android's keeps the size of the last present or
    /// connection, so right after a resize it may still be the old one; making the swapchain connected again, and the
    /// surface knows the new size now. No SUBOPTIMAL comes for a size (AOSP libvulkan swapchain.cpp), so nothing else
    /// would ask again. A surface that merely counts in another way (the panel's orientation) says the same as before.
    /// </summary>
    private void CheckSurfaceSize(Extent2D used)
    {
        Result result = ReadSurfaceCapabilities(out SurfaceCapabilitiesKHR capabilities);
        Extent2D now = capabilities.CurrentExtent;
        if (result == Result.Success && (now.Width != used.Width || now.Height != used.Height))
        {
            RequestSwapchain(StaleSize);
        }
    }

    /// <summary>The window changed: a new swapchain before the next frame. Any thread.</summary>
    public void NotifyResized() => RequestSwapchain(WindowChanged);

    private readonly object _presentLock = new();

    /// <summary>
    /// The window surface went away while the renderer lives on (Android: SurfaceView.surfaceDestroyed when the
    /// activity goes to the background). Waits for the GPU, then destroys the swapchain and the VkSurfaceKHR; frames
    /// keep being rendered and submitted, without presenting, until <see cref="AttachSurface"/>. Call it from the thread
    /// that owns the window, before the native window is released.
    /// </summary>
    public void DetachSurface()
    {
        lock (_presentLock)
        {
            if (_core.SurfaceExt == null)
            {
                return;
            }

            DrainPresent();
            _core.WaitIdle();
            DestroySwapchain();
            _core.ReplaceSurface(null);
            Log.Info("Presentation surface detached");
        }
    }

    /// <summary>A new window surface (Android: surfaceCreated after a <see cref="DetachSurface"/>): creates its
    /// VkSurfaceKHR and a swapchain for it. The renderer must have been created with a surface (instance extensions).</summary>
    public void AttachSurface(IPresentationSurface surface)
    {
        lock (_presentLock)
        {
            if (_core.SurfaceExt == null)
            {
                throw new InvalidOperationException("the renderer was created without a presentation surface");
            }

            DrainPresent();
            _core.WaitIdle();
            DestroySwapchain();
            _core.ReplaceSurface(surface);
            _options.Surface = surface;
            _swapchainReason = NewSurface;
            CreateSwapchain();
            Log.Info("Presentation surface attached");
        }
    }

    private bool AcquireSwapchain(out uint index)
    {
        index = 0;
        DrainPresent(); // the swapchain is not used by the present thread and this acquire at once
        if (_swapchainDirty)
        {
            DrainPresent();
            _core.WaitIdle();
            // resized again meanwhile: this frame is still shown, and the next one gets the new size
            if (!CreateSwapchain())
            {
                return false;
            }
        }
        Result r = _core.SwapchainExt!.AcquireNextImage(_dev, _swapchain, 1_000_000_000, F.Acquire, default, ref index);
        if (_options.SwapchainResultForTests is { } change)
        {
            r = change(r);
        }

        NoteSwapchainResult("vkAcquireNextImageKHR", r);
        if (r is Result.ErrorOutOfDateKhr)
        {
            RequestSwapchain(OutOfDateResult);
            return false;
        }
        if (r is not (Result.Success or Result.SuboptimalKhr))
        {
            return false;
        }

        if (r == Result.SuboptimalKhr && SuboptimalNeedsNewSwapchain())
        {
            RequestSwapchain(SuboptimalResult);
        }

        return true;
    }

    private void BlitToSwapchain(RenderTarget src, uint w, uint h, uint index)
    {
        Image dst = _swapImages[index];
        (ImageLayout layout, PipelineStageFlags stage, AccessFlags access) = RecordWindowImage(src, w, h, dst, index);
        Barrier(dst, layout, ImageLayout.PresentSrcKhr, ImageAspectFlags.ColorBit,
            stage, PipelineStageFlags.BottomOfPipeBit, access, 0);
    }

    /// <summary>The frame and the overlays into the window's image <paramref name="dst"/>; returns how the image was left
    /// (its layout and its last writes).</summary>
    private (ImageLayout Layout, PipelineStageFlags Stage, AccessFlags Access) RecordWindowImage(RenderTarget src, uint w, uint h, Image dst, uint index)
    {
        if (_swapRotation != PresentRotation.None)
        {
            DrawRotatedFrame(src, w, h, dst, index); // VulkanRenderer.PresentRotation.cs
            if (!AnyOverlayShown)
            {
                if (_sideTex.Handle != 0)
                {
                    DestroySideTexture();
                }

                return (ImageLayout.ColorAttachmentOptimal, PipelineStageFlags.ColorAttachmentOutputBit, AccessFlags.ColorAttachmentWriteBit);
            }

            Barrier(dst, ImageLayout.ColorAttachmentOptimal, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
                PipelineStageFlags.ColorAttachmentOutputBit, PipelineStageFlags.TransferBit, AccessFlags.ColorAttachmentWriteBit, AccessFlags.TransferWriteBit);
            DrawOverlay(dst);
            return (ImageLayout.TransferDstOptimal, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit);
        }

        Barrier(dst, ImageLayout.Undefined, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, 0, AccessFlags.TransferWriteBit);
        var clear = new ClearColorValue(0, 0, 0, 1);
        var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
        _vk.CmdClearColorImage(Cmd, dst, ImageLayout.TransferDstOptimal, in clear, 1, in range);
        Barrier(dst, ImageLayout.TransferDstOptimal, ImageLayout.TransferDstOptimal, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);

        w = Math.Min(w, src.Width);
        h = Math.Min(h, src.Height);
        // letterbox, keep aspect ratio
        float scale = Math.Min((float)_swapExtent.Width / w, (float)_swapExtent.Height / h);
        int dw = (int)(w * scale), dh = (int)(h * scale);
        int dx = ((int)_swapExtent.Width - dw) / 2, dy = ((int)_swapExtent.Height - dh) / 2;
        var blit = new ImageBlit
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
        };
        blit.SrcOffsets[0] = new Offset3D(0, 0, 0);
        // a target at a lower internal resolution is scaled up from its image (VulkanRenderer.ResScale.cs)
        if (src.Scale != 1f)
        {
            w = Math.Min(ScaleDim(w, src.Scale), src.ImgW);
            h = Math.Min(ScaleDim(h, src.Scale), src.ImgH);
        }
        blit.SrcOffsets[1] = new Offset3D((int)w, (int)h, 1);
        blit.DstOffsets[0] = new Offset3D(dx, dy, 0);
        blit.DstOffsets[1] = new Offset3D(dx + dw, dy + dh, 1);
        _vk.CmdBlitImage(Cmd, src.Image, ImageLayout.General, dst, ImageLayout.TransferDstOptimal, 1, in blit, Filter.Linear);
        // later renderings and copies into the surface come after this read (write-after-read: an execution dependency;
        // synchronization validation on the Mali-G57 caught the next frames' render passes storing into it unordered)
        Barrier(src.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit, 0, 0);
        DrawOverlay(dst);
        return (ImageLayout.TransferDstOptimal, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit);
    }

    private void PresentSwapchain(uint index, Silk.NET.Vulkan.Semaphore wait)
    {
        long inputReadUs = _presentCmd?.InputReadUs ?? 0;
        // VulkanRenderer.PresentThread.cs
        if (_presentMode == PresentMode.Queue && _core.TryGetPresentQueue(out Queue queue, out object queueLock))
        {
            _presentsOnOwnQueue++;
            Volatile.Write(ref _presentPath, "queue (a queue of its own)");
            QueuePresentAsync(queue, queueLock, index, wait, inputReadUs);
        }
        else if (_presentMode == PresentMode.Thread)
        {
            Volatile.Write(ref _presentPath, "thread (the renderer's queue)");
            QueuePresentAsync(_core.Queue, _queueLock, index, wait, inputReadUs);
        }
        else
        {
            if (_presentMode == PresentMode.Queue)
            {
                _presentsWithNoQueueToSpare++;
            }

            Volatile.Write(ref _presentPath, _presentMode == PresentMode.Queue ? "worker (no queue to spare)" : "worker");
            PresentNow(_core.Queue, _queueLock, _swapchain, index, wait, inputReadUs);
        }
    }

    /// <summary>vkQueuePresentKHR (the GPU worker, or the present thread with VITASHARP_PRESENT_THREAD). The lock is the
    /// queue's external synchronization.</summary>
    private void PresentNow(Queue queue, object queueLock, SwapchainKHR swapchainKHR, uint index, Silk.NET.Vulkan.Semaphore wait, long inputReadUs)
    {
        var pi = new PresentInfoKHR
        {
            SType = StructureType.PresentInfoKhr,
            WaitSemaphoreCount = 1,
            PWaitSemaphores = &wait,
            SwapchainCount = 1,
            PSwapchains = &swapchainKHR,
            PImageIndices = &index,
        };
        long presentUs = InputLatency.NowUs;
        InputLatency.Presented(inputReadUs, presentUs);
        bool followed = FollowsPresent(inputReadUs, presentUs, out uint followedId);
        var presentTime = new PresentTimeGOOGLE { PresentID = followedId };
        var presentTimes = new PresentTimesInfoGOOGLE { SType = StructureType.PresentTimesInfoGoogle, SwapchainCount = 1, PTimes = &presentTime };
        if (followed)
        {
            pi.PNext = &presentTimes;
        }

        Result r;
        lock (queueLock)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            PresentCallForTests?.Invoke();
            if (queue.Handle == _core.Queue.Handle)
            {
                // the renderer's queue, whatever the caller locked: its submits hold _queueLock
                lock (_queueLock)
                {
                    r = _core.SwapchainExt!.QueuePresent(queue, in pi);
                }
            }
            else
            {
                r = _core.SwapchainExt!.QueuePresent(queue, in pi);
            }

            NotePresentCall(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        }

        if (followed && r is Result.Success or Result.SuboptimalKhr)
        {
            ReadPresentTimes(swapchainKHR, followedId);
        }

        if (_options.SwapchainResultForTests is { } change)
        {
            r = change(r);
        }

        NoteSwapchainResult("vkQueuePresentKHR", r);
        if (r == Result.ErrorOutOfDateKhr)
        {
            RequestSwapchain(OutOfDateResult);
        }
        else if (r == Result.SuboptimalKhr && SuboptimalNeedsNewSwapchain())
        {
            RequestSwapchain(SuboptimalResult);
        }
    }

    private Result _lastAcquireResult, _lastPresentResult;

    /// <summary>Logs an acquire / present result when it differs from the previous one of that call (minimizing,
    /// restoring and losing fullscreen show up in the log once, not every frame).</summary>
    private void NoteSwapchainResult(string call, Result r)
    {
        ref Result last = ref call == "vkQueuePresentKHR" ? ref _lastPresentResult : ref _lastAcquireResult;
        if (r == last)
        {
            return;
        }

        last = r;
        Log.Info($"Swapchain: {call} -> {r}");
    }

    private void DestroySwapchain()
    {
        DestroyRotatedFramebuffers();
        Volatile.Write(ref _presentationLine, null);
        Volatile.Write(ref _presentTurn, null);
        if (_swapchain.Handle != 0)
        {
            _core.SwapchainExt!.DestroySwapchain(_dev, _swapchain, null);
        }

        _swapchain = default;
    }
}
