#include "IUnityGraphics.h"
#include "IUnityGraphicsVulkan.h"
#include "VulkanFrames.h"
#include <jni.h>
#include <algorithm>
#include <cassert>
#include <cstdio>
#include <cstring>
#include <map>
#include <set>
#include <string>

extern "C" UnityRenderingEventAndData GetUpdateTextureFunction();
extern "C" int GetSurfaceEventBase();
extern "C" int TryTakeSurfaceFrame(FrameView*);
extern "C" jboolean Java_com_abplayer_xr_PlayerAPI_SendHardwareBufferToNative(JNIEnv*, jobject, jobject, jint);
extern "C" jlong Java_com_abplayer_xr_PlayerAPI_BindHardwareBufferToOesTexture(JNIEnv*, jclass, jobject, jint);
extern "C" void Java_com_abplayer_xr_PlayerAPI_DestroyHardwareBufferEglImage(JNIEnv*, jclass, jlong);

template<typename T> static T handle(uintptr_t value) { return reinterpret_cast<T>(value); }
static unsigned nextHandle = 100;
static std::set<VkImage> images;
static std::map<VkDeviceMemory, AHardwareBuffer*> memories;
static std::map<VkImage, bool> acquired;
static std::set<int> returned;
static enum { None, Query, Format, Create, Allocate, Bind } failure;
static int imports, acquires, releases, idleWaits;
constexpr unsigned family = 4;

VkResult VKAPI_CALL vkCreateImage(VkDevice, const VkImageCreateInfo* ci, const VkAllocationCallbacks*, VkImage* out) {
    assert(ci->format == VK_FORMAT_R8G8B8A8_UNORM && ci->usage == VK_IMAGE_USAGE_SAMPLED_BIT);
    auto* ext = static_cast<const VkExternalMemoryImageCreateInfo*>(ci->pNext);
    assert(ext->handleTypes == VK_EXTERNAL_MEMORY_HANDLE_TYPE_ANDROID_HARDWARE_BUFFER_BIT_ANDROID);
    if (failure == Create) return VK_ERROR_OUT_OF_DEVICE_MEMORY;
    *out = handle<VkImage>(++nextHandle);
    images.insert(*out);
    return VK_SUCCESS;
}
VkResult VKAPI_CALL vkAllocateMemory(VkDevice, const VkMemoryAllocateInfo* ci, const VkAllocationCallbacks*, VkDeviceMemory* out) {
    auto* ded = static_cast<const VkMemoryDedicatedAllocateInfo*>(ci->pNext);
    auto* imp = static_cast<const VkImportAndroidHardwareBufferInfoANDROID*>(ded->pNext);
    assert(ded->sType == VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO && images.count(ded->image));
    assert(imp->sType == VK_STRUCTURE_TYPE_IMPORT_ANDROID_HARDWARE_BUFFER_INFO_ANDROID && imp->buffer);
    assert(ci->memoryTypeIndex == 7 && ci->allocationSize == 65536);
    if (failure == Allocate) return VK_ERROR_OUT_OF_DEVICE_MEMORY;
    *out = handle<VkDeviceMemory>(++nextHandle);
    memories[*out] = imp->buffer;
    AHardwareBuffer_acquire(imp->buffer);
    ++imports;
    return VK_SUCCESS;
}
VkResult VKAPI_CALL vkBindImageMemory(VkDevice, VkImage image, VkDeviceMemory m, VkDeviceSize offset) {
    assert(images.count(image) && memories.count(m) && !offset);
    return failure == Bind ? VK_ERROR_INVALID_EXTERNAL_HANDLE : VK_SUCCESS;
}
void VKAPI_CALL vkDestroyImage(VkDevice, VkImage image, const VkAllocationCallbacks*) {
    assert(images.erase(image) && !acquired[image]);
}
void VKAPI_CALL vkFreeMemory(VkDevice, VkDeviceMemory memory, const VkAllocationCallbacks*) {
    AHardwareBuffer_release(memories.at(memory));
    memories.erase(memory);
}
void VKAPI_CALL vkCmdPipelineBarrier(VkCommandBuffer, VkPipelineStageFlags, VkPipelineStageFlags, VkDependencyFlags,
    uint32_t, const VkMemoryBarrier*, uint32_t, const VkBufferMemoryBarrier*, uint32_t n, const VkImageMemoryBarrier* b) {
    assert(n == 1 && images.count(b->image));
    if (b->srcQueueFamilyIndex == VK_QUEUE_FAMILY_FOREIGN_EXT) {
        assert(!acquired[b->image] && b->oldLayout == VK_IMAGE_LAYOUT_GENERAL && b->dstQueueFamilyIndex == family);
        assert(b->newLayout == VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL && (b->dstAccessMask & VK_ACCESS_SHADER_READ_BIT));
        ++acquires;
        acquired[b->image] = true;
    } else {
        assert(acquired[b->image] && b->srcQueueFamilyIndex == family && b->dstQueueFamilyIndex == VK_QUEUE_FAMILY_FOREIGN_EXT);
        assert(b->oldLayout == VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL && b->newLayout == VK_IMAGE_LAYOUT_GENERAL);
        ++releases;
        acquired[b->image] = false;
    }
}
VkResult VKAPI_CALL vkCreateCommandPool(VkDevice, const VkCommandPoolCreateInfo* ci, const VkAllocationCallbacks*, VkCommandPool* out) {
    assert(ci->queueFamilyIndex == family); *out = handle<VkCommandPool>(1); return VK_SUCCESS;
}
VkResult VKAPI_CALL vkAllocateCommandBuffers(VkDevice, const VkCommandBufferAllocateInfo*, VkCommandBuffer* out) {
    *out = handle<VkCommandBuffer>(1); return VK_SUCCESS;
}
VkResult VKAPI_CALL vkBeginCommandBuffer(VkCommandBuffer, const VkCommandBufferBeginInfo*) { return VK_SUCCESS; }
VkResult VKAPI_CALL vkEndCommandBuffer(VkCommandBuffer) { return VK_SUCCESS; }
VkResult VKAPI_CALL vkQueueSubmit(VkQueue, uint32_t count, const VkSubmitInfo*, VkFence) { assert(count == 1); return VK_SUCCESS; }
VkResult VKAPI_CALL vkQueueWaitIdle(VkQueue) { ++idleWaits; return VK_SUCCESS; }
void VKAPI_CALL vkDestroyCommandPool(VkDevice, VkCommandPool, const VkAllocationCallbacks*) {}
static VkResult VKAPI_CALL properties(VkDevice, const AHardwareBuffer*, VkAndroidHardwareBufferPropertiesANDROID* p) {
    static_cast<VkAndroidHardwareBufferFormatPropertiesANDROID*>(p->pNext)->format =
        failure == Format ? VK_FORMAT_UNDEFINED : VK_FORMAT_R8G8B8A8_UNORM;
    p->memoryTypeBits = 1 << 7;
    p->allocationSize = 65536;
    return failure == Query ? VK_ERROR_INVALID_EXTERNAL_HANDLE : VK_SUCCESS;
}

static void* deviceCookie = handle<void*>(27);
static bool advertise = true, extensionEnabled = false, recording = true, liveDevice = false;
static VkResult VKAPI_CALL makeDevice(VkPhysicalDevice, const VkDeviceCreateInfo* ci, const VkAllocationCallbacks*, VkDevice* out) {
    assert(ci->pNext == deviceCookie && std::strcmp(ci->ppEnabledExtensionNames[0], "XR-existing") == 0);
    std::set<std::string> names(ci->ppEnabledExtensionNames, ci->ppEnabledExtensionNames + ci->enabledExtensionCount);
    assert(names.size() == ci->enabledExtensionCount);
    extensionEnabled = names.count(VK_ANDROID_EXTERNAL_MEMORY_ANDROID_HARDWARE_BUFFER_EXTENSION_NAME) &&
                       names.count(VK_EXT_QUEUE_FAMILY_FOREIGN_EXTENSION_NAME);
    assert(extensionEnabled == advertise);
    *out = handle<VkDevice>(1);
    return VK_SUCCESS;
}
static VkResult VKAPI_CALL extensions(VkPhysicalDevice, const char*, uint32_t* count, VkExtensionProperties* exts) {
    *count = advertise ? 2 : 0;
    if (exts && advertise) {
        std::strcpy(exts[0].extensionName, VK_ANDROID_EXTERNAL_MEMORY_ANDROID_HARDWARE_BUFFER_EXTENSION_NAME);
        std::strcpy(exts[1].extensionName, VK_EXT_QUEUE_FAMILY_FOREIGN_EXTENSION_NAME);
    }
    return VK_SUCCESS;
}
static PFN_vkVoidFunction VKAPI_CALL deviceProc(VkDevice, const char* name) {
    assert(std::strcmp(name, "vkGetAndroidHardwareBufferPropertiesANDROID") == 0);
    return extensionEnabled ? reinterpret_cast<PFN_vkVoidFunction>(properties) : nullptr;
}
static PFN_vkVoidFunction VKAPI_CALL instanceProc(VkInstance, const char* name) {
    if (!std::strcmp(name, "vkCreateDevice")) return reinterpret_cast<PFN_vkVoidFunction>(makeDevice);
    if (!std::strcmp(name, "vkEnumerateDeviceExtensionProperties")) return reinterpret_cast<PFN_vkVoidFunction>(extensions);
    if (!std::strcmp(name, "vkGetDeviceProcAddr")) return reinterpret_cast<PFN_vkVoidFunction>(deviceProc);
    return nullptr;
}
static UnityVulkanInitCallback hook;
static IUnityGraphicsDeviceEventCallback onDevice;
static UnityVulkanRecordingState state{};
static JNIEnv env;
static JavaVM vm;
static void setup() {
    static JNINativeInterface jni{};
    static JNIInvokeInterface invoke{};
    env.functions = &jni;
    vm.functions = &invoke;
    jni.GetObjectClass = [](JNIEnv*, jobject) { return handle<jclass>(1); };
    jni.GetStaticMethodID = [](JNIEnv*, jclass, const char* name, const char* sig) {
        assert(std::strcmp(name, "releaseSpecificResource") == 0 && std::strcmp(sig, "(I)V") == 0);
        return handle<jmethodID>(1);
    };
    jni.GetJavaVM = [](JNIEnv*, JavaVM** out) { *out = &vm; return JNI_OK; };
    jni.NewGlobalRef = [](JNIEnv*, jobject object) { return object; };
    jni.DeleteLocalRef = [](JNIEnv*, jobject) {};
    jni.CallStaticVoidMethodV = [](JNIEnv*, jclass, jmethodID, va_list args) { assert(returned.insert(va_arg(args,int)).second); };
    jni.ExceptionCheck = [](JNIEnv*) -> jboolean { return JNI_FALSE; };
    invoke.GetEnv = [](JavaVM*, void** out, jint) { *out = &env; return JNI_OK; };
    static IUnityGraphics gfx{};
    static IUnityGraphicsVulkanV2 vk{};
    IUnityInterfaces interfaces{};
    interfaces.GetInterface = [](UnityInterfaceGUID id) -> IUnityInterface* {
        return id == GetUnityInterfaceGUID<IUnityGraphics>() ? static_cast<IUnityInterface*>(&gfx) : &vk;
    };
    gfx.ReserveEventIDRange = [](int count) { assert(count == 2); return 42; };
    gfx.GetRenderer = [] { return liveDevice ? kUnityGfxRendererVulkan : kUnityGfxRendererNull; };
    gfx.RegisterDeviceEventCallback = [](IUnityGraphicsDeviceEventCallback cb) { onDevice = cb; };
    gfx.UnregisterDeviceEventCallback = [](IUnityGraphicsDeviceEventCallback cb) { assert(onDevice == cb); };
    vk.AddInterceptInitialization = [](UnityVulkanInitCallback cb, void*, int32_t) { hook = cb; return true; };
    vk.RemoveInterceptInitialization = [](UnityVulkanInitCallback cb) { return hook == cb; };
    vk.Instance = [] { UnityVulkanInstance i{}; i.device=handle<VkDevice>(1); i.graphicsQueue=handle<VkQueue>(1);
                        i.queueFamilyIndex=family; i.getInstanceProcAddr=instanceProc; return i; };
    vk.ConfigureEvent = [](int id, const UnityVulkanPluginEventConfig* c) {
        assert(c->renderPassPrecondition == kUnityVulkanRenderPass_EnsureOutside);
        assert((id == 42 && c->graphicsQueueAccess == kUnityVulkanGraphicsQueueAccess_DontCare) ||
               (id == 43 && c->graphicsQueueAccess == kUnityVulkanGraphicsQueueAccess_Allow));
    };
    vk.CommandRecordingState = [](UnityVulkanRecordingState* out, UnityVulkanGraphicsQueueAccess) { *out = state; return recording; };
    UnityPluginLoad(&interfaces);
    auto proc = hook(instanceProc, nullptr);
    auto create = reinterpret_cast<PFN_vkCreateDevice>(proc(handle<VkInstance>(1), "vkCreateDevice"));
    const char* existing[] = {"XR-existing", VK_EXT_QUEUE_FAMILY_FOREIGN_EXTENSION_NAME};
    VkDeviceCreateInfo ci{VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, deviceCookie};
    ci.enabledExtensionCount=2; ci.ppEnabledExtensionNames=existing;
    VkDevice d;
    advertise = false; assert(create(nullptr,&ci,nullptr,&d) == VK_SUCCESS);
    advertise = true; assert(create(nullptr,&ci,nullptr,&d) == VK_SUCCESS);
    liveDevice = true;
    onDevice(kUnityGfxDeviceEventInitialize);
    state.commandBuffer = handle<VkCommandBuffer>(1);
}

int main() {
    setup();
    AHardwareBuffer buffers[4];
    for (auto& b : buffers) b = {{1280, 360, 1, 1, AHARDWAREBUFFER_USAGE_GPU_SAMPLED_IMAGE}, 1};
    auto submit = [&](int index, int id) {
        return Java_com_abplayer_xr_PlayerAPI_SendHardwareBufferToNative(&env,handle<jobject>(1),
                    reinterpret_cast<jobject>(&buffers[index]),id);
    };
    auto tick = [](uint64_t frame, uint64_t safe, int retire = 0) {
        state.currentFrameNumber=frame; state.safeFrameNumber=safe;
        GetUpdateTextureFunction()(GetSurfaceEventBase(), handle<void*>(retire));
    };
    FrameView frame;
    assert(TryTakeSurfaceFrame(&frame) == 0);
    assert(submit(0,1) && !submit(1,2));
    assert(TryTakeSurfaceFrame(&frame) == -1);
    tick(1,0);
    assert(TryTakeSurfaceFrame(&frame) && frame.id == 1 && frame.width == 1280 && frame.height == 360);
    VkImage* firstImage = frame.texture;
    assert(images.count(*firstImage) && !TryTakeSurfaceFrame(&frame));
    recording=false; tick(2,0,1);
    recording=true; tick(3,2);
    assert(returned.empty());
    assert(TryTakeSurfaceFrame(&frame) == -1);
    tick(4,3);
    assert(TryTakeSurfaceFrame(&frame) == 0);
    assert(returned == std::set<int>{1});
    assert(submit(0,2)); tick(5,4);
    assert(TryTakeSurfaceFrame(&frame) && frame.texture == firstImage && frame.id == 2 && imports == 1);
    int previous=2;
    for (int i=3; i<=602; ++i) {
        assert(submit((i-2)%4,i));
        tick(i+3,i+2,previous);
        assert(TryTakeSurfaceFrame(&frame) && frame.id == i);
        previous=i;
    }
    assert(imports == 4 && idleWaits == 0);
    assert(submit(2,603)); tick(606,605,previous); // published but not taken
    assert(submit(3,604));                         // pending on scene destruction
    GetUpdateTextureFunction()(GetSurfaceEventBase()+1,nullptr);
    assert(!TryTakeSurfaceFrame(&frame) && returned.size() == 604 && images.empty() && memories.empty());
    assert(acquires == releases && idleWaits == 1);
    int id = 605;
    for (auto error : {Query,Format,Create,Allocate,Bind}) {
        failure=error; assert(submit(0,id)); tick(id+5,id+4);
        assert(!TryTakeSurfaceFrame(&frame) && returned.count(id++) && images.empty() && memories.empty());
    }
    failure=None;
    assert(submit(0,id)); tick(620,619); assert(TryTakeSurfaceFrame(&frame));
    onDevice(kUnityGfxDeviceEventShutdown);
    assert(returned.count(id) && !submit(1,id+1));
    onDevice(kUnityGfxDeviceEventInitialize);
    assert(submit(0,++id)); tick(1,0); assert(TryTakeSurfaceFrame(&frame));
    onDevice(kUnityGfxDeviceEventShutdown);
    UnityPluginUnload();
    assert(Java_com_abplayer_xr_PlayerAPI_BindHardwareBufferToOesTexture(&env, nullptr, nullptr, 1) == 0);
    assert(Java_com_abplayer_xr_PlayerAPI_BindHardwareBufferToOesTexture(&env, nullptr, reinterpret_cast<jobject>(&buffers[0]), 0) == 0);
    jlong eglImg = Java_com_abplayer_xr_PlayerAPI_BindHardwareBufferToOesTexture(
        &env, nullptr, reinterpret_cast<jobject>(&buffers[0]), 7);
    assert(eglImg != 0 && buffers[0].references == 2);
    Java_com_abplayer_xr_PlayerAPI_DestroyHardwareBufferEglImage(&env, nullptr, eglImg);
    for (auto& b : buffers) assert(b.references == 1);
    assert(acquires == releases && returned.size() == static_cast<size_t>(id));
    std::printf("PASS %zu leases, 600 frame rotations, 4 cached imports, 5 failure paths, scene drain and device restart\n", returned.size());
}
