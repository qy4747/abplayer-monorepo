#pragma once
#include <cstdint>
// Host double for the four NDK calls exercised by the producer and import path.
struct AHardwareBuffer_Desc { uint32_t width, height, layers, format; uint64_t usage; };
constexpr uint32_t AHARDWAREBUFFER_FORMAT_R8G8B8A8_UNORM = 1u;
constexpr uint32_t AHARDWAREBUFFER_FORMAT_R16G16B16A16_FLOAT = 0x16u;
constexpr uint32_t AHARDWAREBUFFER_FORMAT_R10G10B10A2_UNORM = 0x2bu;
constexpr uint64_t AHARDWAREBUFFER_USAGE_GPU_SAMPLED_IMAGE = 1u << 8;
struct AHardwareBuffer { AHardwareBuffer_Desc desc; int references = 1; };
inline void AHardwareBuffer_describe(AHardwareBuffer* b, AHardwareBuffer_Desc* d) { *d = b->desc; }
inline void AHardwareBuffer_acquire(AHardwareBuffer* b) { ++b->references; }
inline void AHardwareBuffer_release(AHardwareBuffer* b) { --b->references; }
