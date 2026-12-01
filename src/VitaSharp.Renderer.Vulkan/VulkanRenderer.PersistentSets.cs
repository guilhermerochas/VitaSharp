using Silk.NET.Vulkan;

namespace VitaSharp.Renderer.Vulkan;

public sealed unsafe partial class VulkanRenderer
{
    // Descriptor sets that live as long as the renderer (cached in fields) must not come from the per-frame pools:
    // those are reset when their frame slot is reused, which frees every set allocated from them. A cached set from
    // a frame pool is then a dangling handle: NVIDIA's driver happens to tolerate it, Mesa (lavapipe, RADV, ANV)
    // crashes inside vkCmdBindDescriptorSets / the draw.
    private DescriptorPool _persistentPool;

    private DescriptorSet AllocPersistentSet(DescriptorSetLayout layout)
    {
        if (_persistentPool.Handle == 0)
        {
            DescriptorPoolSize* sizes = stackalloc DescriptorPoolSize[3];
            sizes[0] = new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 64);
            sizes[1] = new DescriptorPoolSize(DescriptorType.InputAttachment, 32); // framebuffer-fetch sets (set 3 bindings 2 and 3)
            sizes[2] = new DescriptorPoolSize(DescriptorType.StorageImage, 16); // set 3 binding 6 with pixel interlock
            var pci = new DescriptorPoolCreateInfo { SType = StructureType.DescriptorPoolCreateInfo, MaxSets = 16, PoolSizeCount = _core.PixelInterlock ? 3u : 2u, PPoolSizes = sizes };
            _vk.CreateDescriptorPool(_dev, in pci, null, out _persistentPool).Ok("persistent descriptor pool");
        }
        var ai = new DescriptorSetAllocateInfo { SType = StructureType.DescriptorSetAllocateInfo, DescriptorPool = _persistentPool, DescriptorSetCount = 1, PSetLayouts = &layout };
        _vk.AllocateDescriptorSets(_dev, in ai, out DescriptorSet set).Ok("persistent descriptor set");
        return set;
    }

    private void DestroyPersistentSets()
    {
        if (_persistentPool.Handle != 0)
        {
            _vk.DestroyDescriptorPool(_dev, _persistentPool, null);
        }

        _persistentPool = default;
    }
}
