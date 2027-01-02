#pragma once

#include <android/hardware_buffer.h>
#include <vulkan/vulkan.h>
#include <cstdint>
#include <list>

// Shared with the blittable NativeFrame in MyVulkanSurfacePlugin.
struct FrameView {
    VkImage* texture = nullptr;
    int32_t width = 0;
    int32_t height = 0;
    int32_t id = 0;
};

// Render-thread only. A slot owns an imported image for as long as its
// BufferQueue allocation is cached. An id owns ONE acquisition of that slot.
class VulkanFrames {
public:
    using ReturnImage = void (*)(int32_t);
    VulkanFrames(VkDevice device, uint32_t family, PFN_vkGetAndroidHardwareBufferPropertiesANDROID properties,
                 ReturnImage returnImage);
    FrameView acquire(VkCommandBuffer commands, AHardwareBuffer* buffer, int32_t id);
    void retire(VkCommandBuffer commands, int32_t id, uint64_t frame);
    bool collect(uint64_t safeFrame);
    void drain(VkQueue queue);

private:
    struct Slot {
        AHardwareBuffer* buffer = nullptr; // Kept alive by the imported VkDeviceMemory.
        VkDeviceMemory memory = VK_NULL_HANDLE;
        VkImage image = VK_NULL_HANDLE;
        VkFormat format = VK_FORMAT_UNDEFINED;
        uint32_t ahbFormat = 0;
        int32_t width = 0, height = 0, id = 0;
        bool retiring = false;
        uint64_t lastFrame = 0;
    };
    bool import(Slot& slot, AHardwareBuffer* buffer);
    void barrier(VkCommandBuffer commands, const Slot& slot, bool acquire);
    void destroy(Slot& slot);
    VkDevice device;
    uint32_t family;
    PFN_vkGetAndroidHardwareBufferPropertiesANDROID properties;
    ReturnImage returnImage;
    std::list<Slot> slots; // Stable VkImage* addresses for Unity.
};
