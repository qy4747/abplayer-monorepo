#pragma once

#include <stdint.h>

#if defined(_WIN32)
  #if defined(ABP_DEPTH_EXPORTS)
    #define ABP_API __declspec(dllexport)
  #else
    #define ABP_API __declspec(dllimport)
  #endif
#else
  #define ABP_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct AbpDepthEngine AbpDepthEngine;

enum AbpDepthState {
    ABP_DEPTH_STATE_INITIALIZING = 0,
    ABP_DEPTH_STATE_READY = 1,
    ABP_DEPTH_STATE_ERROR = 2,
    ABP_DEPTH_STATE_SHUTDOWN = 3
};

typedef struct AbpDepthResultMeta {
    int64_t frame_seq;
    int64_t media_pts_ms;
    int32_t generation;
    int32_t width;
    int32_t height;
    int32_t scene_cut;
    float inference_ms;
    float raw_min;
    float raw_max;
    float confidence;
} AbpDepthResultMeta;

typedef struct AbpDepthEngineInfo {
    int32_t state;
    int32_t input_width;
    int32_t input_height;
    int32_t output_width;
    int32_t output_height;
    int32_t using_gpu;
    int32_t fully_gpu_accelerated;
    float init_ms;
    int32_t completed_frames;
} AbpDepthEngineInfo;

// Creates an asynchronous background-thread LiteRT 2.4.1 depth engine from a model file path.
// Initialization (including OpenCL program compile / cache load) happens on the worker thread so
// the caller's 90 Hz XR render thread never stalls.
ABP_API AbpDepthEngine* abp_depth_create_async(
    const char* model_path,
    const char* runtime_lib_dir,
    const char* cache_dir,
    const char* cache_key,
    int32_t use_gpu,
    int32_t gpu_priority_low,
    int32_t kernel_batch_size);

// Creates an engine from an Android uncompressed asset file descriptor (fd is duplicated internally).
ABP_API AbpDepthEngine* abp_depth_create_from_fd_async(
    int32_t fd,
    int64_t offset,
    int64_t length,
    const char* runtime_lib_dir,
    const char* cache_dir,
    const char* cache_key,
    int32_t use_gpu,
    int32_t gpu_priority_low,
    int32_t kernel_batch_size);

// Stops the worker thread cleanly and releases all LiteRT / GPU resources.
ABP_API void abp_depth_destroy(AbpDepthEngine* engine);

// Non-blocking status query. Copies backend/error text if buffers are provided.
ABP_API int32_t abp_depth_get_info(
    AbpDepthEngine* engine,
    AbpDepthEngineInfo* out_info,
    char* backend_buf,
    int32_t backend_cap,
    char* err_buf,
    int32_t err_cap);

// Non-blocking submit of an RGBA8 frame (width * height * 4 bytes) into the latest-frame mailbox.
// flip_y != 0 flips Unity bottom-up readback rows into upright top-down model input and flips output back.
// Returns 1 if accepted, 0 if engine is not ready or invalid size.
ABP_API int32_t abp_depth_submit_rgba(
    AbpDepthEngine* engine,
    const uint8_t* rgba,
    int32_t width,
    int32_t height,
    int64_t frame_seq,
    int64_t media_pts_ms,
    int32_t generation,
    int32_t flip_y);

// Resets temporal normalization / discards pending frames (call on seek or session switch).
ABP_API void abp_depth_reset_temporal(AbpDepthEngine* engine, int32_t new_generation);

// Updates runtime adaptive contrast [0.0, 1.0] (default 0.50: balanced p5..p95 range EMA).
// Thread-safe and non-blocking; takes effect on the next completed inference frame.
ABP_API void abp_depth_set_adaptive_contrast(AbpDepthEngine* engine, float adaptive_contrast);

// Non-blocking poll for the latest completed depth map (normalized [0, 1] encoded as uint16 R16 [0..65535]).
// out_r16 must hold at least width * height uint16_t elements (out_cap_elements >= width * height).
// Returns 1 if a new frame was copied, 0 if no new output is available yet, <0 on buffer-too-small.
ABP_API int32_t abp_depth_try_acquire_r16(
    AbpDepthEngine* engine,
    uint16_t* out_r16,
    int32_t out_cap_elements,
    AbpDepthResultMeta* out_meta);

// Non-blocking poll for the latest completed depth map encoded as IEEE-754 binary16 (GL_HALF_FLOAT)
// in [0.0, 1.0] for zero-conversion upload into GL_R16F on Android GLES 3.0.
// Returns 1 if a new frame was copied, 0 if no new output is available yet, <0 on buffer-too-small.
ABP_API int32_t abp_depth_try_acquire_fp16(
    AbpDepthEngine* engine,
    uint16_t* out_fp16,
    int32_t out_cap_elements,
    AbpDepthResultMeta* out_meta);

// Isolated synchronous single-frame diagnostic test (creates & destroys a temporary LiteRT instance so
// it never disturbs any active playback engine). Returns 1 if healthy, 0 on failure.
ABP_API int32_t abp_depth_run_selftest(
    const char* model_path,
    int32_t fd,
    int64_t offset,
    int64_t length,
    const char* runtime_lib_dir,
    const char* cache_dir,
    const char* cache_key,
    int32_t use_gpu,
    char* summary_buf,
    int32_t summary_cap);

#ifdef __cplusplus
}
#endif
