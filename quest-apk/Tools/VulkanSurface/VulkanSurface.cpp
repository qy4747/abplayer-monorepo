#include "IUnityGraphics.h"
#include "IUnityGraphicsVulkan.h"
#include "VulkanFrames.h"
#include <android/hardware_buffer_jni.h>
#include <android/log.h>
#ifdef __ANDROID__
#include <EGL/egl.h>
#include <EGL/eglext.h>
#include <GLES2/gl2.h>
#include <GLES2/gl2ext.h>
#endif
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <utility>
#include <vector>

namespace {
IUnityGraphics* graphics;
IUnityGraphicsVulkanV2* unity;
UnityVulkanInstance context{};
std::unique_ptr<VulkanFrames> frames;
int eventBase;
std::vector<int32_t> retirements;
std::atomic<bool> waitingForGpu{false};

// Preserve the rest of Unity/OpenXR's device creation chain. These extensions
// run on the project's Vulkan 1.1+ device; their other dependencies are core.
PFN_vkGetInstanceProcAddr nextProc;
PFN_vkCreateDevice nextCreate;
PFN_vkEnumerateDeviceExtensionProperties enumerateExtensions;

VKAPI_ATTR VkResult VKAPI_CALL createDevice(VkPhysicalDevice physical, const VkDeviceCreateInfo* original,
                                             const VkAllocationCallbacks* allocator, VkDevice* device) {
    const char* required[] = {VK_ANDROID_EXTERNAL_MEMORY_ANDROID_HARDWARE_BUFFER_EXTENSION_NAME,
                              VK_EXT_QUEUE_FAMILY_FOREIGN_EXTENSION_NAME};
    std::vector<const char*> names;
    for (uint32_t i = 0; i < original->enabledExtensionCount; ++i) names.push_back(original->ppEnabledExtensionNames[i]);
    uint32_t count = 0;
    if (!enumerateExtensions || enumerateExtensions(physical, nullptr, &count, nullptr) != VK_SUCCESS)
        return nextCreate(physical, original, allocator, device);
    std::vector<VkExtensionProperties> supported(count);
    if (enumerateExtensions(physical, nullptr, &count, supported.data()) != VK_SUCCESS)
        return nextCreate(physical, original, allocator, device);
    for (const char* name : required) {
        if (std::any_of(names.begin(), names.end(), [name](const char* ext) { return std::strcmp(ext, name) == 0; })) continue;
        if (std::none_of(supported.begin(), supported.end(), [name](const auto& ext) { return std::strcmp(ext.extensionName, name) == 0; })) {
            __android_log_print(ANDROID_LOG_ERROR, "ABPlayerVulkan", "Missing device extension %s", name);
            return nextCreate(physical, original, allocator, device);
        }
        names.push_back(name);
    }
    VkDeviceCreateInfo info = *original;
    info.enabledExtensionCount = static_cast<uint32_t>(names.size());
    info.ppEnabledExtensionNames = names.data();
    return nextCreate(physical, &info, allocator, device);
}

VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL getProc(VkInstance instance, const char* name) {
    auto original = nextProc(instance, name);
    if (!original || std::strcmp(name, "vkCreateDevice") != 0) return original;
    nextCreate = reinterpret_cast<PFN_vkCreateDevice>(original);
    enumerateExtensions = reinterpret_cast<PFN_vkEnumerateDeviceExtensionProperties>(
        nextProc(instance, "vkEnumerateDeviceExtensionProperties"));
    return reinterpret_cast<PFN_vkVoidFunction>(createDevice);
}

PFN_vkGetInstanceProcAddr UNITY_INTERFACE_API intercept(PFN_vkGetInstanceProcAddr next, void*) {
    nextProc = next;
    return getProc;
}

struct Pending { AHardwareBuffer* buffer = nullptr; int32_t id = 0; bool scene = false; };
std::mutex mailbox;
bool accepting = false;
// Two scene frames can arrive between Unity render events. Keep them in
// producer order. Only one image may be published to Unity at a time.
Pending pending, following;
FrameView published;
JavaVM* vm;
jclass playerClass;
jmethodID releaseMethod;
jmethodID importFailedMethod;

// The Java producer keeps ImageReader, Image and HardwareBuffer alive by id
// until this callback. Closing just the NDK reference cannot return an Image.
void callPlayerStaticInt(jmethodID method, int32_t id) {
    if (!vm || !playerClass || !method) return;
    JNIEnv* env = nullptr;
    const auto status = vm->GetEnv(reinterpret_cast<void**>(&env), JNI_VERSION_1_6);
    if (status == JNI_EDETACHED) {
        if (vm->AttachCurrentThread(&env, nullptr) != JNI_OK) return;
    } else if (status != JNI_OK) return;
    env->CallStaticVoidMethod(playerClass, method, static_cast<jint>(id));
    if (env->ExceptionCheck()) { env->ExceptionDescribe(); env->ExceptionClear(); }
    if (status == JNI_EDETACHED) vm->DetachCurrentThread();
}

void returnImage(int32_t id) {
    callPlayerStaticInt(releaseMethod, id);
}

void notifyImportFailed(int32_t id) {
    callPlayerStaticInt(importFailedMethod, id);
}

void drain(bool closingDevice) {
    Pending unused[2];
    {
        std::lock_guard<std::mutex> guard(mailbox);
        if (closingDevice) accepting = false;
        unused[0] = std::exchange(pending, {});
        unused[1] = std::exchange(following, {});
        published = {};
    }
    for (auto& frame : unused) {
        if (!frame.buffer) continue;
        AHardwareBuffer_release(frame.buffer);
        returnImage(frame.id);
    }
    if (frames) frames->drain(context.graphicsQueue);
    retirements.clear();
    waitingForGpu = false;
}

void UNITY_INTERFACE_API deviceEvent(UnityGfxDeviceEventType type) {
    if (type == kUnityGfxDeviceEventShutdown || type == kUnityGfxDeviceEventBeforeReset) {
        drain(true);
        frames.reset();
        context = {};
        return;
    }
    if ((type != kUnityGfxDeviceEventInitialize && type != kUnityGfxDeviceEventAfterReset) ||
        frames || !unity || graphics->GetRenderer() != kUnityGfxRendererVulkan) return;
    context = unity->Instance();
    if (!context.device) return;
    auto getDeviceProc = reinterpret_cast<PFN_vkGetDeviceProcAddr>(context.getInstanceProcAddr(context.instance, "vkGetDeviceProcAddr"));
    if (!getDeviceProc) return;
    auto properties = reinterpret_cast<PFN_vkGetAndroidHardwareBufferPropertiesANDROID>(
        getDeviceProc(context.device, "vkGetAndroidHardwareBufferPropertiesANDROID"));
    if (!properties) {
        __android_log_print(ANDROID_LOG_ERROR, "ABPlayerVulkan", "Unity device did not enable the AHB import extension");
        return;
    }
    UnityVulkanPluginEventConfig tick{kUnityVulkanRenderPass_EnsureOutside, kUnityVulkanGraphicsQueueAccess_DontCare,
                                     kUnityVulkanEventConfigFlag_EnsurePreviousFrameSubmission};
    unity->ConfigureEvent(eventBase, &tick);
    UnityVulkanPluginEventConfig final{kUnityVulkanRenderPass_EnsureOutside, kUnityVulkanGraphicsQueueAccess_Allow,
        kUnityVulkanEventConfigFlag_FlushCommandBuffers | kUnityVulkanEventConfigFlag_SyncWorkerThreads};
    unity->ConfigureEvent(eventBase + 1, &final);
    frames = std::make_unique<VulkanFrames>(context.device, context.queueFamilyIndex, properties, returnImage);
    std::lock_guard<std::mutex> guard(mailbox);
    accepting = true;
}

void UNITY_INTERFACE_API render(int event, void* data) {
    if (!frames) return;
    if (event == eventBase + 1) { drain(false); return; }
    if (event != eventBase) return;
    if (data) {
        retirements.push_back(static_cast<int32_t>(reinterpret_cast<intptr_t>(data)));
        waitingForGpu = true;
    }
    UnityVulkanRecordingState state{};
    if (!unity->CommandRecordingState(&state, kUnityVulkanGraphicsQueueAccess_DontCare) || !state.commandBuffer) return;
    for (auto id : retirements) frames->retire(state.commandBuffer, id, state.currentFrameNumber);
    retirements.clear();
    waitingForGpu = frames->collect(state.safeFrameNumber);

    Pending input;
    {
        std::lock_guard<std::mutex> guard(mailbox);
        if (published.texture || !pending.buffer) return;
        input = pending;
        pending = std::exchange(following, {});
    }
    auto view = frames->acquire(state.commandBuffer, input.buffer, input.id);
    AHardwareBuffer_release(input.buffer);
    if (!view.texture) { notifyImportFailed(input.id); returnImage(input.id); return; }
    std::lock_guard<std::mutex> guard(mailbox);
    published = view;
}
} // namespace

extern "C" void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginLoad(IUnityInterfaces* interfaces) {
    graphics = interfaces->Get<IUnityGraphics>();
    unity = interfaces->Get<IUnityGraphicsVulkanV2>();
    eventBase = graphics->ReserveEventIDRange(2);
    if (unity) unity->AddInterceptInitialization(intercept, nullptr, 0);
    graphics->RegisterDeviceEventCallback(deviceEvent);
    deviceEvent(kUnityGfxDeviceEventInitialize);
}

extern "C" void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginUnload() {
    graphics->UnregisterDeviceEventCallback(deviceEvent);
    if (unity) unity->RemoveInterceptInitialization(intercept);
}

extern "C" UnityRenderingEventAndData UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API GetUpdateTextureFunction() { return render; }
extern "C" int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API GetSurfaceEventBase() { return eventBase; }

extern "C" int UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API TryTakeSurfaceFrame(FrameView* view) {
    if (!view) return 0;
    std::lock_guard<std::mutex> guard(mailbox);
    *view = std::exchange(published, {});
    // An idle discovery page needs no render event or Vulkan render-pass break.
    if (view->texture) return 1;
    return pending.buffer || waitingForGpu ? -1 : 0;
}

extern "C" JNIEXPORT jboolean JNICALL Java_com_abplayer_xr_PlayerAPI_SendHardwareBufferToNative(
    JNIEnv* env, jobject player, jobject hardwareBuffer, jint id, jboolean scene) {
    if (!hardwareBuffer || !id) return JNI_FALSE;
    auto* buffer = AHardwareBuffer_fromHardwareBuffer(env, hardwareBuffer);
    if (!buffer) return JNI_FALSE;
    std::lock_guard<std::mutex> guard(mailbox);
    if (!accepting || (pending.buffer && (!scene || !pending.scene || following.buffer || published.texture)))
        return JNI_FALSE;
    if (!playerClass) {
        auto local = env->GetObjectClass(player);
        if (!local) return JNI_FALSE;
        releaseMethod = env->GetStaticMethodID(local, "releaseSpecificResource", "(I)V");
        importFailedMethod = env->GetStaticMethodID(local, "onNativeImportFailed", "(I)V");
        if (env->ExceptionCheck()) env->ExceptionClear();
        if (releaseMethod && env->GetJavaVM(&vm) == JNI_OK)
            playerClass = static_cast<jclass>(env->NewGlobalRef(local));
        env->DeleteLocalRef(local);
        if (!playerClass) return JNI_FALSE;
    }
    AHardwareBuffer_acquire(buffer);
    auto& slot = pending.buffer ? following : pending;
    slot = {buffer, id, scene == JNI_TRUE};
    return JNI_TRUE;
}

extern "C" JNIEXPORT void JNICALL JNI_OnUnload(JavaVM* unloading, void*) {
    JNIEnv* env = nullptr;
    if (playerClass && unloading->GetEnv(reinterpret_cast<void**>(&env), JNI_VERSION_1_6) == JNI_OK) {
        env->DeleteGlobalRef(playerClass);
        playerClass = nullptr;
    }
}

#ifdef __ANDROID__
namespace {
std::once_flag eglOesOnce;
PFNEGLGETNATIVECLIENTBUFFERANDROIDPROC pfnGetNativeClientBuffer = nullptr;
PFNEGLCREATEIMAGEKHRPROC pfnCreateImageKHR = nullptr;
PFNEGLDESTROYIMAGEKHRPROC pfnDestroyImageKHR = nullptr;
PFNGLEGLIMAGETARGETTEXTURE2DOESPROC pfnImageTargetTexture2DOES = nullptr;

void initEglOesProcs() {
    std::call_once(eglOesOnce, [] {
        pfnGetNativeClientBuffer = reinterpret_cast<PFNEGLGETNATIVECLIENTBUFFERANDROIDPROC>(
            eglGetProcAddress("eglGetNativeClientBufferANDROID"));
        pfnCreateImageKHR = reinterpret_cast<PFNEGLCREATEIMAGEKHRPROC>(
            eglGetProcAddress("eglCreateImageKHR"));
        pfnDestroyImageKHR = reinterpret_cast<PFNEGLDESTROYIMAGEKHRPROC>(
            eglGetProcAddress("eglDestroyImageKHR"));
        pfnImageTargetTexture2DOES = reinterpret_cast<PFNGLEGLIMAGETARGETTEXTURE2DOESPROC>(
            eglGetProcAddress("glEGLImageTargetTexture2DOES"));
    });
}
} // namespace
#endif

extern "C" JNIEXPORT jlong JNICALL Java_com_abplayer_xr_PlayerAPI_BindHardwareBufferToOesTexture(
    JNIEnv* env, jclass, jobject hardwareBuffer, jint oesTexId) {
    if (!hardwareBuffer || oesTexId <= 0) return 0;
    auto* buffer = AHardwareBuffer_fromHardwareBuffer(env, hardwareBuffer);
    if (!buffer) return 0;
#ifdef __ANDROID__
    initEglOesProcs();
    if (!pfnGetNativeClientBuffer || !pfnCreateImageKHR || !pfnDestroyImageKHR || !pfnImageTargetTexture2DOES) {
        return 0;
    }
    EGLDisplay dpy = eglGetCurrentDisplay();
    if (dpy == EGL_NO_DISPLAY) return 0;
    EGLClientBuffer clientBuf = pfnGetNativeClientBuffer(buffer);
    if (!clientBuf) return 0;
    while (glGetError() != GL_NO_ERROR) {}
    const EGLint attrs[] = {EGL_IMAGE_PRESERVED_KHR, EGL_TRUE, EGL_NONE};
    EGLImageKHR image = pfnCreateImageKHR(dpy, EGL_NO_CONTEXT, EGL_NATIVE_BUFFER_ANDROID, clientBuf, attrs);
    if (image == EGL_NO_IMAGE_KHR) return 0;
    glBindTexture(GL_TEXTURE_EXTERNAL_OES, static_cast<GLuint>(oesTexId));
    pfnImageTargetTexture2DOES(GL_TEXTURE_EXTERNAL_OES, static_cast<GLeglImageOES>(image));
    if (glGetError() != GL_NO_ERROR) {
        pfnDestroyImageKHR(dpy, image);
        return 0;
    }
    return static_cast<jlong>(reinterpret_cast<uintptr_t>(image));
#else
    AHardwareBuffer_Desc desc{};
    AHardwareBuffer_describe(buffer, &desc);
    if (desc.width == 0 || desc.height == 0) return 0;
    AHardwareBuffer_acquire(buffer);
    return static_cast<jlong>(reinterpret_cast<uintptr_t>(buffer));
#endif
}

extern "C" JNIEXPORT void JNICALL Java_com_abplayer_xr_PlayerAPI_DestroyHardwareBufferEglImage(
    JNIEnv*, jclass, jlong imageHandle) {
    if (imageHandle == 0) return;
#ifdef __ANDROID__
    initEglOesProcs();
    EGLDisplay dpy = eglGetCurrentDisplay();
    if (dpy != EGL_NO_DISPLAY && pfnDestroyImageKHR) {
        pfnDestroyImageKHR(dpy, reinterpret_cast<EGLImageKHR>(static_cast<uintptr_t>(imageHandle)));
    }
#else
    auto* buffer = reinterpret_cast<AHardwareBuffer*>(static_cast<uintptr_t>(imageHandle));
    AHardwareBuffer_release(buffer);
#endif
}

#ifdef __ANDROID__
namespace {
bool hasEglExtensionToken(const char* extList, const char* token) {
    if (!extList || !token || !*token) return false;
    const size_t len = std::strlen(token);
    const char* p = extList;
    while (*p) {
        while (*p == ' ') ++p;
        const char* start = p;
        while (*p && *p != ' ') ++p;
        if (static_cast<size_t>(p - start) == len && std::memcmp(start, token, len) == 0) {
            return true;
        }
    }
    return false;
}
} // namespace
#endif

extern "C" JNIEXPORT jboolean JNICALL Java_com_abplayer_xr_PlayerAPI_CreateNoConfigEglContext(
    JNIEnv*, jclass, jlong displayHandle, jlong pbufferHandle, jint clientVersion) {
    if (displayHandle == 0 || pbufferHandle == 0 || clientVersion < 2) return JNI_FALSE;
#ifdef __ANDROID__
    EGLDisplay dpy = reinterpret_cast<EGLDisplay>(static_cast<uintptr_t>(displayHandle));
    EGLSurface surf = reinterpret_cast<EGLSurface>(static_cast<uintptr_t>(pbufferHandle));
    if (dpy == EGL_NO_DISPLAY || surf == EGL_NO_SURFACE) return JNI_FALSE;
    const char* exts = eglQueryString(dpy, EGL_EXTENSIONS);
    if (!hasEglExtensionToken(exts, "EGL_KHR_no_config_context")) return JNI_FALSE;
    const EGLint attrs[] = {EGL_CONTEXT_CLIENT_VERSION, static_cast<EGLint>(clientVersion), EGL_NONE};
    EGLContext ctx = eglCreateContext(dpy, static_cast<EGLConfig>(nullptr), EGL_NO_CONTEXT, attrs);
    if (ctx == EGL_NO_CONTEXT) return JNI_FALSE;
    if (!eglMakeCurrent(dpy, surf, surf, ctx)) {
        eglDestroyContext(dpy, ctx);
        return JNI_FALSE;
    }
    return JNI_TRUE;
#else
    (void)displayHandle;
    (void)pbufferHandle;
    (void)clientVersion;
    return JNI_FALSE;
#endif
}

extern "C" JNIEXPORT void JNICALL Java_com_abplayer_xr_PlayerAPI_DestroyCurrentEglContext(
    JNIEnv*, jclass, jlong displayHandle) {
    if (displayHandle == 0) return;
#ifdef __ANDROID__
    EGLDisplay dpy = reinterpret_cast<EGLDisplay>(static_cast<uintptr_t>(displayHandle));
    if (dpy == EGL_NO_DISPLAY) return;
    EGLContext ctx = eglGetCurrentContext();
    eglMakeCurrent(dpy, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
    if (ctx != EGL_NO_CONTEXT) {
        eglDestroyContext(dpy, ctx);
    }
#else
    (void)displayHandle;
#endif
}
