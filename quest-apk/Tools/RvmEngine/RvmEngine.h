#pragma once

#include <stddef.h>
#include <stdint.h>

#if defined(ABP_RVM_STATIC)
  #define ABP_RVM_API
#elif defined(_WIN32)
  #if defined(ABP_RVM_EXPORTS)
    #define ABP_RVM_API __declspec(dllexport)
  #else
    #define ABP_RVM_API __declspec(dllimport)
  #endif
#else
  #define ABP_RVM_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct AbpRvmEngine AbpRvmEngine;

enum AbpRvmEngineState {
    ABP_RVM_STATE_INITIALIZING = 0,
    ABP_RVM_STATE_READY = 1,
    ABP_RVM_STATE_ERROR = 2,
    ABP_RVM_STATE_SHUTDOWN = 3
};

typedef struct AbpRvmEngineInfo {
    int32_t state;
    int32_t input_width;
    int32_t input_height;
    int32_t output_width;
    int32_t output_height;
    int32_t using_gpu;
    int32_t recurrent_count;
    int32_t completed_frames;
    float init_ms;
} AbpRvmEngineInfo;

typedef struct AbpRvmResultMeta {
    int64_t frame_seq;
    int64_t media_pts_ms;
    int32_t generation;
    int32_t width;
    int32_t height;
    int32_t recurrent_reset;
    float inference_ms;
    float mean_alpha;
    float fg_coverage;
} AbpRvmResultMeta;

ABP_RVM_API AbpRvmEngine* abp_rvm_create_async(
    const char* model_path,
    const char* runtime_lib_dir,
    const char* cache_dir,
    const char* cache_key,
    int32_t use_gpu,
    int32_t gpu_priority_low,
    int32_t cpu_threads);

ABP_RVM_API void abp_rvm_destroy(AbpRvmEngine* engine);

ABP_RVM_API int32_t abp_rvm_get_info(
    AbpRvmEngine* engine,
    AbpRvmEngineInfo* out_info,
    char* backend_buf,
    int32_t backend_cap,
    char* error_buf,
    int32_t error_cap);

ABP_RVM_API int32_t abp_rvm_submit_rgba(
    AbpRvmEngine* engine,
    const uint8_t* rgba_bytes,
    int32_t width,
    int32_t height,
    int64_t frame_seq,
    int64_t media_pts_ms,
    int32_t generation,
    int32_t flip_y);

ABP_RVM_API void abp_rvm_reset_recurrent(
    AbpRvmEngine* engine,
    int32_t new_generation);

ABP_RVM_API int32_t abp_rvm_try_acquire_alpha_r8(
    AbpRvmEngine* engine,
    uint8_t* out_alpha_r8,
    int32_t out_capacity,
    AbpRvmResultMeta* out_meta);

typedef struct AbpRvmFitRect {
    int32_t x;
    int32_t y;
    int32_t w;
    int32_t h;
} AbpRvmFitRect;

// Pure testable conversion helpers exposed for host unit tests
ABP_RVM_API void abp_rvm_compute_fit_rect(
    int32_t src_w,
    int32_t src_h,
    int32_t dst_w,
    int32_t dst_h,
    AbpRvmFitRect* out_rect);

ABP_RVM_API void abp_rvm_pack_rgba_to_rgb_f32(
    const uint8_t* rgba,
    int32_t src_w,
    int32_t src_h,
    int32_t flip_y,
    int32_t dst_w,
    int32_t dst_h,
    int32_t nchw,
    float* out_rgb);

ABP_RVM_API void abp_rvm_pack_rgba_to_rgb_f32_fitted(
    const uint8_t* rgba,
    int32_t src_w,
    int32_t src_h,
    int32_t flip_y,
    int32_t dst_w,
    int32_t dst_h,
    int32_t nchw,
    const AbpRvmFitRect* fit,
    float* out_rgb);

ABP_RVM_API void abp_rvm_crop_alpha_r8(
    const uint8_t* full_r8,
    int32_t full_w,
    int32_t full_h,
    const AbpRvmFitRect* fit,
    uint8_t* out_cropped_r8,
    float* out_mean_alpha,
    float* out_fg_coverage);

ABP_RVM_API void abp_rvm_unpack_alpha_f32_to_r8(
    const float* alpha_f32,
    int32_t count,
    uint8_t* out_r8,
    float* out_mean_alpha,
    float* out_fg_coverage);

ABP_RVM_API int32_t abp_rvm_classify_recurrent_slot(const char* tensor_name);

ABP_RVM_API int32_t abp_rvm_is_corrupt_model_status(int32_t litert_status);

typedef struct AbpRvmTensorDesc {
    const char* name;
    int32_t element_type;   // 1 = Float32, 2 = Float16, 0 = other/unsupported
    int32_t rank;
    int32_t dims[4];
    uint64_t packed_bytes;
    uint64_t alloc_bytes;
    int32_t alloc_verified; // 1 only when LiteRtGetTensorBufferSize succeeded
    int32_t buf_type;       // 0 = unknown, >0 = concrete buffer type
} AbpRvmTensorDesc;

typedef struct AbpRvmBoundSignature {
    int32_t src_in_idx;
    int32_t downsample_in_idx;
    int32_t pha_out_idx;
    int32_t in_w;
    int32_t in_h;
    int32_t in_nchw;
    int32_t out_w;
    int32_t out_h;
    int32_t rec_in_idx[4];
    int32_t rec_out_idx[4];
    int32_t rec_can_swap[4];
    int32_t rec_count;
} AbpRvmBoundSignature;

ABP_RVM_API int32_t abp_rvm_validate_signature_contract(
    int32_t num_inputs,
    int32_t accounted_inputs,
    int32_t recurrent_matched,
    int32_t src_batch,
    int32_t pha_batch,
    int32_t in_w,
    int32_t in_h,
    int32_t out_w,
    int32_t out_h);

ABP_RVM_API int32_t abp_rvm_bind_signature_descs(
    const AbpRvmTensorDesc* inputs,
    int32_t num_inputs,
    const AbpRvmTensorDesc* outputs,
    int32_t num_outputs,
    AbpRvmBoundSignature* out_bound);

#ifdef __cplusplus
}
#endif
