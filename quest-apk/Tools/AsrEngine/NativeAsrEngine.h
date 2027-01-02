#pragma once

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32)
  #if defined(ABP_ASR_EXPORTS)
    #define ABP_ASR_API __declspec(dllexport)
  #else
    #define ABP_ASR_API
  #endif
#else
  #define ABP_ASR_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

enum AbpAsrEngineKind {
    ABP_ASR_ENGINE_SENSEVOICE = 0,
    ABP_ASR_ENGINE_MOONSHINE = 1
};

enum AbpAsrStatus {
    ABP_ASR_OK = 0,
    ABP_ASR_ERR_INVALID_ARG = -1,
    ABP_ASR_ERR_CANCELLED = -2,
    ABP_ASR_ERR_RUNTIME_MISSING = -3,
    ABP_ASR_ERR_MODEL_INVALID = -4,
    ABP_ASR_ERR_INFERENCE_FAILED = -5
};

typedef struct AbpAsrVadSegment {
    int64_t start_ms;
    int64_t end_ms;
} AbpAsrVadSegment;

typedef struct AbpAsrStreamingVad AbpAsrStreamingVad;

typedef void (*AbpAsrUtteranceCallback)(
    int64_t start_ms,
    int64_t end_ms,
    const int16_t* pcm16,
    int32_t sample_count,
    void* user_data);

// Creates an on-device CPU ASR engine (SenseVoice / Moonshine via sherpa-onnx C API) capped to 1..3 threads.
// Returns an opaque non-zero handle ID managed by an internal thread-safe refcounted registry (never raw pointer UAF).
ABP_ASR_API int64_t abp_asr_create(
    int32_t engine_kind,
    const char* model_dir,
    const char* language_hint,
    int32_t num_threads);

// Unregisters and marks the handle cancelled; underlying engine frees only after all active callers finish.
ABP_ASR_API void abp_asr_destroy(int64_t handle_id);

// Updates the active generation/seek fence; any in-flight or queued request with a different fence aborts.
ABP_ASR_API void abp_asr_set_fence(int64_t handle_id, int32_t new_fence);

// Runs batch deterministic adaptive-energy VAD over 16 kHz mono PCM16 samples.
ABP_ASR_API int32_t abp_asr_segment_pcm16(
    const int16_t* pcm16,
    int32_t sample_count,
    int64_t stream_start_ms,
    int32_t flush_eos,
    AbpAsrVadSegment* out_segments,
    int32_t max_segments);

// Stateful streaming VAD preserving noise floor, pre-roll, and active utterance PCM across arbitrary chunk boundaries.
ABP_ASR_API AbpAsrStreamingVad* abp_asr_vad_create(void);
ABP_ASR_API void abp_asr_vad_destroy(AbpAsrStreamingVad* vad);
ABP_ASR_API void abp_asr_vad_reset(AbpAsrStreamingVad* vad);
ABP_ASR_API int32_t abp_asr_vad_push_pcm16(
    AbpAsrStreamingVad* vad,
    const int16_t* pcm16,
    int32_t sample_count,
    int64_t chunk_start_ms,
    int32_t flush_eos,
    AbpAsrUtteranceCallback callback,
    void* user_data);

// Recognizes a single 16 kHz mono PCM16 utterance under the given fence.
ABP_ASR_API int32_t abp_asr_recognize(
    int64_t handle_id,
    const int16_t* pcm16,
    int32_t sample_count,
    int32_t fence,
    char* out_lang,
    size_t out_lang_cap,
    char* out_text,
    size_t out_text_cap);

ABP_ASR_API int32_t abp_asr_copy_backend_status(int64_t handle_id, char* out_buf, size_t out_cap);
ABP_ASR_API int32_t abp_asr_is_runtime_available(void);
ABP_ASR_API int32_t abp_asr_is_engine_ready(int64_t handle_id);

#ifdef __cplusplus
}
#endif
