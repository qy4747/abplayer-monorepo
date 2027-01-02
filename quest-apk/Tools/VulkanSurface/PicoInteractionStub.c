#include <stdint.h>

/* PICO builds retain Meta Interaction SDK's C# ray/hand interactors while excluding
 * Horizon OS telemetry libraries (libISDKEngineTelemetry.so and Meta's libInteractionSdk.so).
 * Oculus.Interaction.NativeMethods.isdk_NativeComponent_Activate is the sole DllImport
 * referencing "InteractionSdk"; return IsdkSuccess (0) identically to the SDK's own
 * ISDK_NATIVE_UNSUPPORTED_PLATFORM fallback. */
__attribute__((visibility("default")))
int32_t isdk_NativeComponent_Activate(uint64_t id) {
    (void)id;
    return 0;
}
