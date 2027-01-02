#include "VulkanFrames.h"
#include <android/log.h>
#include <algorithm>

static bool checked(VkResult result, const char* operation) {
    if (result == VK_SUCCESS) return true;
    __android_log_print(ANDROID_LOG_ERROR, "ABPlayerVulkan", "%s failed (%d)", operation, int(result));
    return false;
}

VulkanFrames::VulkanFrames(VkDevice device, uint32_t family, PFN_vkGetAndroidHardwareBufferPropertiesANDROID properties,
                           ReturnImage returnImage)
    : device(device), family(family), properties(properties), returnImage(returnImage) {}

static bool isSupportedAhbFormat(VkFormat fmt) {
    return fmt == VK_FORMAT_R8G8B8A8_UNORM ||
           fmt == VK_FORMAT_A2B10G10R10_UNORM_PACK32 ||
           fmt == VK_FORMAT_R16G16B16A16_SFLOAT;
}

bool VulkanFrames::import(Slot& slot, AHardwareBuffer* buffer) {
    AHardwareBuffer_Desc desc{};
    AHardwareBuffer_describe(buffer, &desc);
    VkAndroidHardwareBufferFormatPropertiesANDROID format{VK_STRUCTURE_TYPE_ANDROID_HARDWARE_BUFFER_FORMAT_PROPERTIES_ANDROID};
    VkAndroidHardwareBufferPropertiesANDROID props{VK_STRUCTURE_TYPE_ANDROID_HARDWARE_BUFFER_PROPERTIES_ANDROID, &format};
    if (!checked(properties(device, buffer, &props), "query hardware buffer")) return false;
    if (!isSupportedAhbFormat(format.format) || !desc.width || !desc.height || desc.layers != 1 ||
        !(desc.usage & AHARDWAREBUFFER_USAGE_GPU_SAMPLED_IMAGE) || !props.memoryTypeBits || !props.allocationSize) {
        __android_log_print(ANDROID_LOG_ERROR, "ABPlayerVulkan", "Invalid RGBA/HDR hardware buffer (format %d, %ux%ux%u)",
                            int(format.format), desc.width, desc.height, desc.layers);
        return false;
    }
    VkExternalMemoryImageCreateInfo external{VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO};
    external.handleTypes = VK_EXTERNAL_MEMORY_HANDLE_TYPE_ANDROID_HARDWARE_BUFFER_BIT_ANDROID;
    VkImageCreateInfo image{VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, &external};
    image.imageType = VK_IMAGE_TYPE_2D;
    image.format = format.format;
    image.extent = {desc.width, desc.height, 1};
    image.mipLevels = image.arrayLayers = 1;
    image.samples = VK_SAMPLE_COUNT_1_BIT;
    image.tiling = VK_IMAGE_TILING_OPTIMAL;
    image.usage = VK_IMAGE_USAGE_SAMPLED_BIT;
    image.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
    image.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    VkImage created;
    if (!checked(vkCreateImage(device, &image, nullptr, &created), "create image")) return false;
    slot.image = created;

    VkImportAndroidHardwareBufferInfoANDROID ahb{VK_STRUCTURE_TYPE_IMPORT_ANDROID_HARDWARE_BUFFER_INFO_ANDROID};
    ahb.buffer = buffer;
    VkMemoryDedicatedAllocateInfo dedicated{VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO, &ahb};
    dedicated.image = slot.image;
    VkMemoryAllocateInfo alloc{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, &dedicated};
    alloc.allocationSize = props.allocationSize;
    while (!(props.memoryTypeBits & (1u << alloc.memoryTypeIndex))) ++alloc.memoryTypeIndex;
    VkDeviceMemory imported;
    if (!checked(vkAllocateMemory(device, &alloc, nullptr, &imported), "import memory")) return false;
    slot.memory = imported;
    if (!checked(vkBindImageMemory(device, slot.image, slot.memory, 0), "bind image")) return false;
    slot.buffer = buffer;
    slot.format = format.format;
    slot.ahbFormat = desc.format;
    slot.width = static_cast<int32_t>(desc.width);
    slot.height = static_cast<int32_t>(desc.height);
    return true;
}

void VulkanFrames::barrier(VkCommandBuffer commands, const Slot& slot, bool acquire) {
    // Non-Vulkan producers hand off populated AHB images in GENERAL. UNDEFINED
    // here would discard the video even though it was valid at acquisition.
    VkImageMemoryBarrier b{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
    b.srcAccessMask = acquire ? 0 : VK_ACCESS_SHADER_READ_BIT;
    b.dstAccessMask = acquire ? VK_ACCESS_SHADER_READ_BIT : 0;
    b.oldLayout = acquire ? VK_IMAGE_LAYOUT_GENERAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    b.newLayout = acquire ? VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_GENERAL;
    b.srcQueueFamilyIndex = acquire ? VK_QUEUE_FAMILY_FOREIGN_EXT : family;
    b.dstQueueFamilyIndex = acquire ? family : VK_QUEUE_FAMILY_FOREIGN_EXT;
    b.image = slot.image;
    b.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    vkCmdPipelineBarrier(commands, acquire ? VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT : VK_PIPELINE_STAGE_ALL_COMMANDS_BIT,
                         acquire ? VK_PIPELINE_STAGE_ALL_COMMANDS_BIT : VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT,
                         0, 0, nullptr, 0, nullptr, 1, &b);
}

FrameView VulkanFrames::acquire(VkCommandBuffer commands, AHardwareBuffer* buffer, int32_t id) {
    auto slot = std::find_if(slots.begin(), slots.end(), [buffer](const Slot& s) { return s.buffer == buffer; });
    if (slot == slots.end()) {
        // New readers (for example after resolution switches between 1280x360 lighting
        // and 1280x720 on-device 3D RGB) bring different buffers. Evict idle imports
        // promptly when switching dimensions or at capacity so large 720p AHBs do not linger.
        AHardwareBuffer_Desc incoming{};
        AHardwareBuffer_describe(buffer, &incoming);
        const int32_t inW = static_cast<int32_t>(incoming.width);
        const int32_t inH = static_cast<int32_t>(incoming.height);
        for (auto it = slots.begin(); it != slots.end(); ) {
            if (it->id == 0 && (it->width != inW || it->height != inH || it->ahbFormat != incoming.format)) {
                destroy(*it);
                it = slots.erase(it);
            } else {
                ++it;
            }
        }
        if (slots.size() >= 10) {
            auto idle = std::find_if(slots.begin(), slots.end(), [](const Slot& s) { return s.id == 0; });
            if (idle != slots.end()) { destroy(*idle); slots.erase(idle); }
        }
        slots.emplace_back();
        slot = std::prev(slots.end());
        if (!import(*slot, buffer)) {
            destroy(*slot);
            slots.erase(slot);
            return {};
        }
    }
    if (slot->id != 0) return {};
    slot->id = id;
    barrier(commands, *slot, true);
    return {&slot->image, slot->width, slot->height, id};
}

void VulkanFrames::retire(VkCommandBuffer commands, int32_t id, uint64_t frame) {
    if (!id) return;
    for (auto& slot : slots) {
        if (slot.id != id || slot.retiring) continue;
        barrier(commands, slot, false);
        slot.retiring = true;
        slot.lastFrame = frame;
        return;
    }
}

bool VulkanFrames::collect(uint64_t safeFrame) {
    bool waiting = false;
    for (auto& slot : slots) {
        if (!slot.retiring) continue;
        if (slot.lastFrame > safeFrame) { waiting = true; continue; }
        const int32_t id = slot.id;
        slot.id = 0;
        slot.retiring = false;
        returnImage(id);
    }
    return waiting;
}

void VulkanFrames::destroy(Slot& slot) {
    if (slot.image) vkDestroyImage(device, slot.image, nullptr);
    if (slot.memory) vkFreeMemory(device, slot.memory, nullptr);
}

void VulkanFrames::drain(VkQueue queue) {
    if (slots.empty()) return;
    // Unity flushes its command buffers before this queue-access event. A scene
    // can disappear before another render tick, so finish outstanding returns here.
    VkCommandPool pool = VK_NULL_HANDLE;
    const bool owned = std::any_of(slots.begin(), slots.end(), [](const Slot& s) { return s.id && !s.retiring; });
    if (owned) {
        VkCommandPoolCreateInfo poolInfo{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
        poolInfo.queueFamilyIndex = family;
        if (checked(vkCreateCommandPool(device, &poolInfo, nullptr, &pool), "create drain pool")) {
            VkCommandBufferAllocateInfo alloc{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
            alloc.commandPool = pool;
            alloc.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
            alloc.commandBufferCount = 1;
            VkCommandBuffer cmd;
            VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
            begin.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
            if (checked(vkAllocateCommandBuffers(device, &alloc, &cmd), "allocate drain command") &&
                checked(vkBeginCommandBuffer(cmd, &begin), "begin drain")) {
                for (const auto& slot : slots) if (slot.id && !slot.retiring) barrier(cmd, slot, false);
                VkSubmitInfo submit{VK_STRUCTURE_TYPE_SUBMIT_INFO};
                submit.commandBufferCount = 1;
                submit.pCommandBuffers = &cmd;
                if (checked(vkEndCommandBuffer(cmd), "end drain"))
                    checked(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE), "submit drain");
            }
        }
    }
    checked(vkQueueWaitIdle(queue), "drain queue");
    if (pool) vkDestroyCommandPool(device, pool, nullptr);
    for (auto& slot : slots) {
        destroy(slot);
        if (slot.id) returnImage(slot.id);
    }
    slots.clear();
}
