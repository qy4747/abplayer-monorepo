#include "NativeAsrEngine.h"
#include "third_party/sherpa-onnx/c-api.h"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#if defined(__ANDROID__)
  #include <android/log.h>
  #include <dlfcn.h>
  #include <jni.h>
  #include <sys/stat.h>
#elif defined(_WIN32)
  #define WIN32_LEAN_AND_MEAN
  #include <windows.h>
  #include <sys/stat.h>
#else
  #include <dlfcn.h>
  #include <sys/stat.h>
#endif

namespace {

constexpr int32_t kSampleRate = 16000;
constexpr int32_t kFrameSamples = 320;       // 20 ms @ 16 kHz
constexpr int32_t kFrameMs = 20;
constexpr float kMinRmsThreshold = 0.014f;
constexpr float kNoiseFloorMultiplier = 2.6f;
constexpr float kNoiseFloorEmaAlpha = 0.05f;
constexpr int32_t kOnsetFrames = 5;          // 100 ms
constexpr int32_t kMinSpeechFrames = 15;     // 300 ms
constexpr int32_t kEndSilenceFrames = 21;    // 420 ms
constexpr int32_t kMaxUtteranceFrames = 500; // 10,000 ms hard cap
constexpr int32_t kPreRollFrames = 9;        // 180 ms
constexpr int32_t kPostRollFrames = 6;       // 120 ms
constexpr int32_t kMaxUtteranceSamples = kSampleRate * 10; // 320 KB PCM16 ceiling

bool file_exists(const std::string& path) {
    if (path.empty()) return false;
    struct stat st;
    return stat(path.c_str(), &st) == 0 && (st.st_mode & S_IFREG) != 0;
}

std::string join_path(const std::string& dir, const char* file) {
    if (dir.empty()) return std::string(file ? file : "");
    char last = dir.back();
    if (last == '/' || last == '\\') return dir + (file ? file : "");
    return dir + "/" + (file ? file : "");
}

void copy_cstr(char* dst, size_t cap, const char* src) {
    if (!dst || cap == 0) return;
    if (!src) {
        dst[0] = '\0';
        return;
    }
    size_t len = std::strlen(src);
    if (len >= cap) len = cap - 1;
    std::memcpy(dst, src, len);
    dst[len] = '\0';
}

// Dynamic sherpa-onnx v1.13.x C API loader (libonnxruntime.so + libsherpa-onnx-c-api.so).
// Validates SherpaOnnxGetVersionStr() starts with "1.13." before passing v1.13 struct layouts.
struct SherpaOnnxRuntimeApi {
    const char* (*get_version_str)() = nullptr;
    const SherpaOnnxOfflineRecognizer* (*create_recognizer)(const SherpaOnnxOfflineRecognizerConfig*) = nullptr;
    void (*destroy_recognizer)(const SherpaOnnxOfflineRecognizer*) = nullptr;
    const SherpaOnnxOfflineStream* (*create_stream)(const SherpaOnnxOfflineRecognizer*) = nullptr;
    void (*destroy_stream)(const SherpaOnnxOfflineStream*) = nullptr;
    void (*accept_waveform)(const SherpaOnnxOfflineStream*, int32_t, const float*, int32_t) = nullptr;
    void (*decode_stream)(const SherpaOnnxOfflineRecognizer*, const SherpaOnnxOfflineStream*) = nullptr;
    const SherpaOnnxOfflineRecognizerResult* (*get_result)(const SherpaOnnxOfflineStream*) = nullptr;
    void (*destroy_result)(const SherpaOnnxOfflineRecognizerResult*) = nullptr;

    bool loaded = false;
    std::string status = "sherpa_runtime_missing";
};

SherpaOnnxRuntimeApi& runtime_api() {
    static SherpaOnnxRuntimeApi api;
    static std::once_flag once;
    std::call_once(once, []() {
#if defined(_WIN32)
        // Optional Windows x64 host testing: load sherpa-onnx-c-api.dll if present next to test binary.
        HMODULE ort = LoadLibraryA("onnxruntime.dll");
        (void)ort;
        HMODULE mod = LoadLibraryA("sherpa-onnx-c-api.dll");
        if (!mod) {
            api.status = "sherpa_runtime_missing";
            return;
        }
        auto resolve = [mod](const char* sym) -> void* {
            return reinterpret_cast<void*>(GetProcAddress(mod, sym));
        };
#else
        // Android / POSIX: load exclusively from read-only native library search path (API 29+ W^X safe).
        void* ort = dlopen("libonnxruntime.so", RTLD_NOW | RTLD_LOCAL);
        (void)ort;
        void* mod = dlopen("libsherpa-onnx-c-api.so", RTLD_NOW | RTLD_LOCAL);
        if (!mod) {
            api.status = "sherpa_runtime_missing";
            return;
        }
        auto resolve = [mod](const char* sym) -> void* {
            return dlsym(mod, sym);
        };
#endif
        api.get_version_str = reinterpret_cast<const char* (*)()>(resolve("SherpaOnnxGetVersionStr"));
        api.create_recognizer = reinterpret_cast<const SherpaOnnxOfflineRecognizer* (*)(const SherpaOnnxOfflineRecognizerConfig*)>(
            resolve("SherpaOnnxCreateOfflineRecognizer"));
        api.destroy_recognizer = reinterpret_cast<void (*)(const SherpaOnnxOfflineRecognizer*)>(
            resolve("SherpaOnnxDestroyOfflineRecognizer"));
        api.create_stream = reinterpret_cast<const SherpaOnnxOfflineStream* (*)(const SherpaOnnxOfflineRecognizer*)>(
            resolve("SherpaOnnxCreateOfflineStream"));
        api.destroy_stream = reinterpret_cast<void (*)(const SherpaOnnxOfflineStream*)>(
            resolve("SherpaOnnxDestroyOfflineStream"));
        api.accept_waveform = reinterpret_cast<void (*)(const SherpaOnnxOfflineStream*, int32_t, const float*, int32_t)>(
            resolve("SherpaOnnxAcceptWaveformOffline"));
        api.decode_stream = reinterpret_cast<void (*)(const SherpaOnnxOfflineRecognizer*, const SherpaOnnxOfflineStream*)>(
            resolve("SherpaOnnxDecodeOfflineStream"));
        api.get_result = reinterpret_cast<const SherpaOnnxOfflineRecognizerResult* (*)(const SherpaOnnxOfflineStream*)>(
            resolve("SherpaOnnxGetOfflineStreamResult"));
        api.destroy_result = reinterpret_cast<void (*)(const SherpaOnnxOfflineRecognizerResult*)>(
            resolve("SherpaOnnxDestroyOfflineRecognizerResult"));

        if (!api.create_recognizer || !api.destroy_recognizer || !api.create_stream ||
            !api.destroy_stream || !api.accept_waveform || !api.decode_stream ||
            !api.get_result || !api.destroy_result) {
            api.status = "sherpa_abi_symbols_missing";
            return;
        }

        if (api.get_version_str) {
            const char* ver = api.get_version_str();
            if (!ver || std::strncmp(ver, "1.13.", 5) != 0) {
                api.status = std::string("sherpa_abi_version_mismatch:") + (ver ? ver : "null");
                return;
            }
            api.status = std::string("sherpa_onnx_cpu_") + ver;
        } else {
            api.status = "sherpa_onnx_cpu";
        }
        api.loaded = true;
    });
    return api;
}

bool validate_model_files(int32_t engine_kind, const std::string& model_dir,
                          std::string& sensevoice_model,
                          std::string& tokens_file,
                          std::string& moon_pre,
                          std::string& moon_enc,
                          std::string& moon_uncached,
                          std::string& moon_cached) {
    if (model_dir.empty()) return false;
    tokens_file = join_path(model_dir, "tokens.txt");
    if (!file_exists(tokens_file)) return false;

    if (engine_kind == ABP_ASR_ENGINE_SENSEVOICE) {
        std::string int8_path = join_path(model_dir, "model.int8.onnx");
        std::string fp32_path = join_path(model_dir, "model.onnx");
        if (file_exists(int8_path)) {
            sensevoice_model = int8_path;
            return true;
        }
        if (file_exists(fp32_path)) {
            sensevoice_model = fp32_path;
            return true;
        }
        return false;
    }

    if (engine_kind == ABP_ASR_ENGINE_MOONSHINE) {
        moon_pre = join_path(model_dir, "preprocess.onnx");
        moon_enc = join_path(model_dir, "encode.int8.onnx");
        moon_uncached = join_path(model_dir, "uncached_decode.int8.onnx");
        moon_cached = join_path(model_dir, "cached_decode.int8.onnx");
        return file_exists(moon_pre) && file_exists(moon_enc) &&
               file_exists(moon_uncached) && file_exists(moon_cached);
    }
    return false;
}

struct AbpAsrEngine {
    int32_t engine_kind = ABP_ASR_ENGINE_SENSEVOICE;
    int32_t num_threads = 2;
    std::string model_dir;
    std::string language_hint;
    std::string status = "uninitialized";
    bool model_files_valid = false;
    const SherpaOnnxOfflineRecognizer* recognizer = nullptr;
    std::atomic<int32_t> active_fence{0};
    std::mutex infer_mutex;

    ~AbpAsrEngine() {
        // Safe: destructor runs only when shared_ptr refcount reaches 0 (no active callers or lock holders).
        if (recognizer) {
            auto& api = runtime_api();
            if (api.destroy_recognizer) {
                api.destroy_recognizer(recognizer);
            }
            recognizer = nullptr;
        }
    }
};

std::mutex& registry_mutex() {
    static std::mutex mu;
    return mu;
}

std::unordered_map<int64_t, std::shared_ptr<AbpAsrEngine>>& handle_registry() {
    static std::unordered_map<int64_t, std::shared_ptr<AbpAsrEngine>> map;
    return map;
}

std::atomic<int64_t>& next_handle_id() {
    static std::atomic<int64_t> counter{1};
    return counter;
}

std::shared_ptr<AbpAsrEngine> lookup_engine(int64_t handle_id) {
    if (handle_id <= 0) return nullptr;
    std::lock_guard<std::mutex> lock(registry_mutex());
    auto& reg = handle_registry();
    auto it = reg.find(handle_id);
    return it != reg.end() ? it->second : nullptr;
}

float compute_frame_rms(const int16_t* frame, int32_t count) {
    double sum_sq = 0.0;
    for (int32_t s = 0; s < count; ++s) {
        const float v = static_cast<float>(frame[s]) / 32768.0f;
        sum_sq += static_cast<double>(v) * static_cast<double>(v);
    }
    return static_cast<float>(std::sqrt(sum_sq / count));
}

} // namespace

struct AbpAsrStreamingVad {
    float noise_floor = kMinRmsThreshold * 0.35f;
    bool in_speech = false;
    int32_t onset_run = 0;
    int32_t silence_run = 0;
    int32_t speech_active_frames = 0;
    int32_t last_speech_frame_in_utt = 0;
    int64_t utt_start_ms = 0;

    // Residual samples (< 1 frame of 320 samples) carried across chunk boundaries.
    int16_t residual[kFrameSamples];
    int32_t residual_count = 0;
    int64_t residual_start_ms = 0;

    // Pre-roll ring of recent silent frames (up to kPreRollFrames = 9 frames = 180 ms).
    std::vector<int16_t> pre_roll_pcm;
    int32_t pre_roll_frames = 0;

    // Pending onset candidate frames before speech onset is confirmed.
    std::vector<int16_t> onset_pcm;
    std::vector<float> onset_rms;
    int64_t onset_start_ms = 0;

    // Active utterance PCM & per-frame RMS (hard-capped at kMaxUtteranceFrames + post-roll).
    std::vector<int16_t> active_pcm;
    std::vector<float> active_rms;

    AbpAsrStreamingVad() {
        pre_roll_pcm.reserve(static_cast<size_t>(kPreRollFrames) * kFrameSamples);
        onset_pcm.reserve(static_cast<size_t>(kOnsetFrames) * kFrameSamples);
        onset_rms.reserve(static_cast<size_t>(kOnsetFrames));
        active_pcm.reserve(static_cast<size_t>(kMaxUtteranceFrames + kEndSilenceFrames) * kFrameSamples);
        active_rms.reserve(static_cast<size_t>(kMaxUtteranceFrames + kEndSilenceFrames));
        reset();
    }

    void reset() {
        noise_floor = kMinRmsThreshold * 0.35f;
        in_speech = false;
        onset_run = 0;
        silence_run = 0;
        speech_active_frames = 0;
        last_speech_frame_in_utt = 0;
        utt_start_ms = 0;
        residual_count = 0;
        residual_start_ms = 0;
        pre_roll_pcm.clear();
        pre_roll_frames = 0;
        onset_pcm.clear();
        onset_rms.clear();
        onset_start_ms = 0;
        active_pcm.clear();
        active_rms.clear();
    }

    void push_pre_roll(const int16_t* frame) {
        if (pre_roll_frames >= kPreRollFrames) {
            pre_roll_pcm.erase(pre_roll_pcm.begin(), pre_roll_pcm.begin() + kFrameSamples);
            pre_roll_frames--;
        }
        pre_roll_pcm.insert(pre_roll_pcm.end(), frame, frame + kFrameSamples);
        pre_roll_frames++;
    }

    int32_t emit_utterance(int32_t emit_frames, AbpAsrUtteranceCallback cb, void* user_data) {
        if (emit_frames <= 0) return 0;
        const int32_t clamped_frames = std::min(emit_frames, static_cast<int32_t>(active_rms.size()));
        const int32_t samples = std::min(clamped_frames * kFrameSamples, static_cast<int32_t>(active_pcm.size()));
        if (samples < kFrameSamples) return 0;
        const int64_t end_ms = utt_start_ms + static_cast<int64_t>(samples) * 1000 / kSampleRate;
        if (cb) {
            cb(utt_start_ms, end_ms, active_pcm.data(), samples, user_data);
        }
        return 1;
    }

    int32_t process_frame(const int16_t* frame, int64_t frame_ms, AbpAsrUtteranceCallback cb, void* user_data) {
        const float rms = compute_frame_rms(frame, kFrameSamples);
        const float thresh = std::max(kMinRmsThreshold, noise_floor * kNoiseFloorMultiplier);
        const bool is_voice = rms >= thresh;
        int32_t emitted = 0;

        if (!in_speech) {
            if (is_voice) {
                if (onset_run == 0) {
                    onset_start_ms = frame_ms;
                    onset_pcm.clear();
                    onset_rms.clear();
                }
                onset_pcm.insert(onset_pcm.end(), frame, frame + kFrameSamples);
                onset_rms.push_back(rms);
                onset_run++;
                if (onset_run >= kOnsetFrames) {
                    in_speech = true;
                    active_pcm.clear();
                    active_rms.clear();
                    const int64_t pre_ms = static_cast<int64_t>(pre_roll_frames) * kFrameMs;
                    utt_start_ms = std::max<int64_t>(0, onset_start_ms - pre_ms);
                    if (!pre_roll_pcm.empty()) {
                        active_pcm.insert(active_pcm.end(), pre_roll_pcm.begin(), pre_roll_pcm.end());
                        active_rms.insert(active_rms.end(), static_cast<size_t>(pre_roll_frames), noise_floor);
                    }
                    active_pcm.insert(active_pcm.end(), onset_pcm.begin(), onset_pcm.end());
                    active_rms.insert(active_rms.end(), onset_rms.begin(), onset_rms.end());
                    speech_active_frames = onset_run;
                    last_speech_frame_in_utt = static_cast<int32_t>(active_rms.size()) - 1;
                    silence_run = 0;
                    pre_roll_pcm.clear();
                    pre_roll_frames = 0;
                    onset_pcm.clear();
                    onset_rms.clear();
                }
            } else {
                if (onset_run > 0) {
                    for (int32_t i = 0; i < onset_run; ++i) {
                        push_pre_roll(onset_pcm.data() + static_cast<size_t>(i) * kFrameSamples);
                    }
                    onset_pcm.clear();
                    onset_rms.clear();
                    onset_run = 0;
                }
                push_pre_roll(frame);
                noise_floor = noise_floor * (1.0f - kNoiseFloorEmaAlpha) + rms * kNoiseFloorEmaAlpha;
            }
            return 0;
        }

        // Currently in speech.
        active_pcm.insert(active_pcm.end(), frame, frame + kFrameSamples);
        active_rms.push_back(rms);
        const int32_t total_frames = static_cast<int32_t>(active_rms.size());
        if (is_voice) {
            speech_active_frames++;
            last_speech_frame_in_utt = total_frames - 1;
            silence_run = 0;
        } else {
            silence_run++;
        }

        if (silence_run >= kEndSilenceFrames) {
            if (speech_active_frames >= kMinSpeechFrames) {
                const int32_t emit_frames = std::min(total_frames, last_speech_frame_in_utt + 1 + kPostRollFrames);
                emitted += emit_utterance(emit_frames, cb, user_data);
            }
            in_speech = false;
            onset_run = 0;
            silence_run = 0;
            speech_active_frames = 0;
            active_pcm.clear();
            active_rms.clear();
            return emitted;
        }

        if (total_frames >= kMaxUtteranceFrames) {
            // Forced split at lowest-energy frame in tail 25% window; shift remaining audio seamlessly!
            const int32_t search_from = std::max(kMinSpeechFrames, total_frames - kMaxUtteranceFrames / 4);
            int32_t split_frame = total_frames - 1;
            float min_e = 1e9f;
            for (int32_t k = search_from; k < total_frames; ++k) {
                if (active_rms[static_cast<size_t>(k)] < min_e) {
                    min_e = active_rms[static_cast<size_t>(k)];
                    split_frame = k;
                }
            }
            const int32_t emit_frames = split_frame + 1;
            emitted += emit_utterance(emit_frames, cb, user_data);

            const int32_t remain_frames = total_frames - emit_frames;
            utt_start_ms += static_cast<int64_t>(emit_frames) * kFrameMs;
            if (remain_frames > 0) {
                active_pcm.erase(active_pcm.begin(), active_pcm.begin() + static_cast<size_t>(emit_frames) * kFrameSamples);
                active_rms.erase(active_rms.begin(), active_rms.begin() + static_cast<size_t>(emit_frames));
                speech_active_frames = remain_frames;
                last_speech_frame_in_utt = remain_frames - 1;
                silence_run = 0;
            } else {
                in_speech = false;
                onset_run = 0;
                silence_run = 0;
                speech_active_frames = 0;
                active_pcm.clear();
                active_rms.clear();
            }
        }
        return emitted;
    }

    int32_t flush(AbpAsrUtteranceCallback cb, void* user_data) {
        int32_t emitted = 0;
        if (in_speech && speech_active_frames >= kMinSpeechFrames && !active_rms.empty()) {
            const int32_t total_frames = static_cast<int32_t>(active_rms.size());
            const int32_t emit_frames = std::min(total_frames, last_speech_frame_in_utt + 1 + kPostRollFrames);
            emitted += emit_utterance(emit_frames, cb, user_data);
        }
        reset();
        return emitted;
    }
};

extern "C" {

ABP_ASR_API int64_t abp_asr_create(
    int32_t engine_kind,
    const char* model_dir,
    const char* language_hint,
    int32_t num_threads) {
    auto eng = std::make_shared<AbpAsrEngine>();
    if (!eng) return 0;

    eng->engine_kind = (engine_kind == ABP_ASR_ENGINE_MOONSHINE)
        ? ABP_ASR_ENGINE_MOONSHINE
        : ABP_ASR_ENGINE_SENSEVOICE;
    eng->num_threads = std::max(1, std::min(3, num_threads > 0 ? num_threads : 2));
    eng->model_dir = model_dir ? model_dir : "";
    eng->language_hint = (language_hint && language_hint[0]) ? language_hint : "auto";

    std::string sv_model, tokens_file, moon_pre, moon_enc, moon_uncached, moon_cached;
    eng->model_files_valid = validate_model_files(
        eng->engine_kind, eng->model_dir,
        sv_model, tokens_file, moon_pre, moon_enc, moon_uncached, moon_cached);

    auto& api = runtime_api();
    if (!eng->model_files_valid) {
        eng->status = "model_files_missing";
    } else if (!api.loaded) {
        eng->status = api.status;
    } else {
        SherpaOnnxOfflineRecognizerConfig cfg;
        std::memset(&cfg, 0, sizeof(cfg));
        cfg.feat_config.sample_rate = kSampleRate;
        cfg.feat_config.feature_dim = 80;
        cfg.model_config.tokens = tokens_file.c_str();
        cfg.model_config.num_threads = eng->num_threads;
        cfg.model_config.debug = 0;
        cfg.model_config.provider = "cpu";
        cfg.decoding_method = "greedy_search";
        cfg.max_active_paths = 4;

        if (eng->engine_kind == ABP_ASR_ENGINE_SENSEVOICE) {
            cfg.model_config.sense_voice.model = sv_model.c_str();
            cfg.model_config.sense_voice.language =
                (eng->language_hint == "auto") ? "" : eng->language_hint.c_str();
            cfg.model_config.sense_voice.use_itn = 1;
        } else {
            cfg.model_config.moonshine.preprocessor = moon_pre.c_str();
            cfg.model_config.moonshine.encoder = moon_enc.c_str();
            cfg.model_config.moonshine.uncached_decoder = moon_uncached.c_str();
            cfg.model_config.moonshine.cached_decoder = moon_cached.c_str();
        }

        eng->recognizer = api.create_recognizer(&cfg);
        eng->status = eng->recognizer ? api.status : "sherpa_recognizer_init_failed";
    }

    const int64_t id = next_handle_id().fetch_add(1, std::memory_order_relaxed);
    {
        std::lock_guard<std::mutex> lock(registry_mutex());
        handle_registry()[id] = std::move(eng);
    }
    return id;
}

ABP_ASR_API void abp_asr_destroy(int64_t handle_id) {
    if (handle_id <= 0) return;
    std::shared_ptr<AbpAsrEngine> removed;
    {
        std::lock_guard<std::mutex> lock(registry_mutex());
        auto& reg = handle_registry();
        auto it = reg.find(handle_id);
        if (it != reg.end()) {
            removed = std::move(it->second);
            reg.erase(it);
        }
    }
    if (removed) {
        removed->active_fence.store(-1, std::memory_order_release);
    }
    // `removed` drops out of scope outside any mutex lock; destructor runs safely when refcount == 0.
}

ABP_ASR_API void abp_asr_set_fence(int64_t handle_id, int32_t new_fence) {
    auto eng = lookup_engine(handle_id);
    if (!eng) return;
    eng->active_fence.store(new_fence, std::memory_order_release);
}

ABP_ASR_API AbpAsrStreamingVad* abp_asr_vad_create(void) {
    return new (std::nothrow) AbpAsrStreamingVad();
}

ABP_ASR_API void abp_asr_vad_destroy(AbpAsrStreamingVad* vad) {
    delete vad;
}

ABP_ASR_API void abp_asr_vad_reset(AbpAsrStreamingVad* vad) {
    if (vad) vad->reset();
}

ABP_ASR_API int32_t abp_asr_vad_push_pcm16(
    AbpAsrStreamingVad* vad,
    const int16_t* pcm16,
    int32_t sample_count,
    int64_t chunk_start_ms,
    int32_t flush_eos,
    AbpAsrUtteranceCallback callback,
    void* user_data) {
    if (!vad) return 0;
    int32_t emitted = 0;
    const int64_t safe_start = chunk_start_ms > 0 ? chunk_start_ms : 0;

    if (pcm16 && sample_count > 0) {
        int32_t offset = 0;
        if (vad->residual_count > 0) {
            const int32_t need = kFrameSamples - vad->residual_count;
            const int32_t take = std::min(need, sample_count);
            std::memcpy(vad->residual + vad->residual_count, pcm16, static_cast<size_t>(take) * sizeof(int16_t));
            vad->residual_count += take;
            offset += take;
            if (vad->residual_count == kFrameSamples) {
                emitted += vad->process_frame(vad->residual, vad->residual_start_ms, callback, user_data);
                vad->residual_count = 0;
            }
        }
        while (offset + kFrameSamples <= sample_count) {
            const int64_t frame_ms = safe_start + static_cast<int64_t>(offset) * 1000 / kSampleRate;
            emitted += vad->process_frame(pcm16 + offset, frame_ms, callback, user_data);
            offset += kFrameSamples;
        }
        if (offset < sample_count) {
            const int32_t rem = sample_count - offset;
            std::memcpy(vad->residual, pcm16 + offset, static_cast<size_t>(rem) * sizeof(int16_t));
            vad->residual_count = rem;
            vad->residual_start_ms = safe_start + static_cast<int64_t>(offset) * 1000 / kSampleRate;
        }
    }

    if (flush_eos) {
        emitted += vad->flush(callback, user_data);
    }
    return emitted;
}

ABP_ASR_API int32_t abp_asr_segment_pcm16(
    const int16_t* pcm16,
    int32_t sample_count,
    int64_t stream_start_ms,
    int32_t flush_eos,
    AbpAsrVadSegment* out_segments,
    int32_t max_segments) {
    if (!pcm16 || sample_count < kFrameSamples || !out_segments || max_segments <= 0) {
        return 0;
    }
    struct Collector {
        AbpAsrVadSegment* out;
        int32_t max_count;
        int32_t written;
    } col{out_segments, max_segments, 0};

    AbpAsrStreamingVad vad;
    abp_asr_vad_push_pcm16(
        &vad, pcm16, sample_count, stream_start_ms, flush_eos,
        [](int64_t s_ms, int64_t e_ms, const int16_t*, int32_t, void* ud) {
            auto* c = static_cast<Collector*>(ud);
            if (c->written < c->max_count && e_ms > s_ms) {
                c->out[c->written].start_ms = s_ms;
                c->out[c->written].end_ms = e_ms;
                c->written++;
            }
        },
        &col);
    return col.written;
}

static std::string sanitize_lang_field(const std::string& raw) {
    // SenseVoice returns bracketed tokens like "<|en|>" / "<|zh|>" / "<|en|><|NEUTRAL|>".
    // Never emit '|' inside the JNI "OK|<lang>|<text>" delimiter field.
    std::string out;
    size_t pos = raw.find("<|");
    if (pos != std::string::npos) {
        size_t close = raw.find("|>", pos + 2);
        if (close != std::string::npos && close > pos + 2) {
            out = raw.substr(pos + 2, close - (pos + 2));
        }
    } else {
        out = raw;
    }
    std::string clean;
    clean.reserve(out.size());
    for (char ch : out) {
        if (ch == '|' || ch == '<' || ch == '>' || ch == '\r' || ch == '\n') continue;
        clean.push_back(ch);
    }
    return clean;
}

ABP_ASR_API int32_t abp_asr_recognize(
    int64_t handle_id,
    const int16_t* pcm16,
    int32_t sample_count,
    int32_t fence,
    char* out_lang,
    size_t out_lang_cap,
    char* out_text,
    size_t out_text_cap) {
    copy_cstr(out_lang, out_lang_cap, "");
    copy_cstr(out_text, out_text_cap, "");
    if (handle_id <= 0 || !pcm16 || sample_count <= 0) {
        return ABP_ASR_ERR_INVALID_ARG;
    }

    auto eng = lookup_engine(handle_id);
    if (!eng) {
        return ABP_ASR_ERR_CANCELLED;
    }

    const int32_t clamped_samples = std::min(sample_count, kMaxUtteranceSamples);
    const int32_t cur_fence = eng->active_fence.load(std::memory_order_acquire);
    if (cur_fence != 0 && cur_fence != fence) {
        return ABP_ASR_ERR_CANCELLED;
    }
    if (!eng->model_files_valid) {
        return ABP_ASR_ERR_MODEL_INVALID;
    }

    auto& api = runtime_api();
    if (!api.loaded) {
        return ABP_ASR_ERR_RUNTIME_MISSING;
    }
    if (!eng->recognizer) {
        return ABP_ASR_ERR_MODEL_INVALID;
    }

    std::vector<float> samples_f32(static_cast<size_t>(clamped_samples));
    for (int32_t i = 0; i < clamped_samples; ++i) {
        samples_f32[static_cast<size_t>(i)] = static_cast<float>(pcm16[i]) / 32768.0f;
    }

    std::string recognized_lang;
    std::string recognized_text;
    {
        std::lock_guard<std::mutex> lock(eng->infer_mutex);
        const int32_t after_lock_fence = eng->active_fence.load(std::memory_order_acquire);
        if (after_lock_fence != 0 && after_lock_fence != fence) {
            return ABP_ASR_ERR_CANCELLED;
        }

        const SherpaOnnxOfflineStream* stream = api.create_stream(eng->recognizer);
        if (!stream) {
            return ABP_ASR_ERR_INFERENCE_FAILED;
        }
        api.accept_waveform(stream, kSampleRate, samples_f32.data(), clamped_samples);
        api.decode_stream(eng->recognizer, stream);
        const SherpaOnnxOfflineRecognizerResult* res = api.get_result(stream);
        if (res) {
            if (res->lang) recognized_lang = res->lang;
            if (res->text) recognized_text = res->text;
            api.destroy_result(res);
        }
        api.destroy_stream(stream);
    }

    const int32_t post_fence = eng->active_fence.load(std::memory_order_acquire);
    if (post_fence != 0 && post_fence != fence) {
        return ABP_ASR_ERR_CANCELLED;
    }

    const std::string safe_lang = sanitize_lang_field(recognized_lang);
    copy_cstr(out_lang, out_lang_cap, safe_lang.c_str());
    copy_cstr(out_text, out_text_cap, recognized_text.c_str());
    return ABP_ASR_OK;
}

ABP_ASR_API int32_t abp_asr_copy_backend_status(int64_t handle_id, char* out_buf, size_t out_cap) {
    auto eng = lookup_engine(handle_id);
    if (!eng) {
        copy_cstr(out_buf, out_cap, "uninitialized");
        return 0;
    }
    copy_cstr(out_buf, out_cap, eng->status.c_str());
    return 1;
}

ABP_ASR_API int32_t abp_asr_is_runtime_available(void) {
    return runtime_api().loaded ? 1 : 0;
}

ABP_ASR_API int32_t abp_asr_is_engine_ready(int64_t handle_id) {
    auto eng = lookup_engine(handle_id);
    if (!eng) return 0;
    return (runtime_api().loaded && eng->model_files_valid && eng->recognizer != nullptr) ? 1 : 0;
}

} // extern "C"

#if defined(__ANDROID__)
extern "C" {

static std::string jstring_to_utf8(JNIEnv* env, jstring str) {
    if (!env || !str) return "";
    const char* utf = env->GetStringUTFChars(str, nullptr);
    if (!utf) return "";
    std::string out(utf);
    env->ReleaseStringUTFChars(str, utf);
    return out;
}

JNIEXPORT jlong JNICALL
Java_com_abplayer_xr_NativeAsrJni_nativeCreateEngine(
    JNIEnv* env, jclass, jint engineKind, jstring modelDir, jstring languageHint, jint numThreads) {
    std::string dir = jstring_to_utf8(env, modelDir);
    std::string lang = jstring_to_utf8(env, languageHint);
    return static_cast<jlong>(abp_asr_create(engineKind, dir.c_str(), lang.c_str(), numThreads));
}

JNIEXPORT void JNICALL
Java_com_abplayer_xr_NativeAsrJni_nativeDestroyEngine(JNIEnv*, jclass, jlong handle) {
    abp_asr_destroy(static_cast<int64_t>(handle));
}

JNIEXPORT void JNICALL
Java_com_abplayer_xr_NativeAsrJni_nativeCancelGeneration(JNIEnv*, jclass, jlong handle, jint newFence) {
    abp_asr_set_fence(static_cast<int64_t>(handle), newFence);
}

JNIEXPORT jlongArray JNICALL
Java_com_abplayer_xr_NativeAsrJni_nativeSegmentPcm16(
    JNIEnv* env, jclass, jlong, jshortArray pcmArray, jint sampleCount, jlong streamStartMs, jboolean flushEos) {
    if (!env || !pcmArray || sampleCount <= 0) {
        return env ? env->NewLongArray(0) : nullptr;
    }
    const jsize arrayLen = env->GetArrayLength(pcmArray);
    const int32_t count = std::min(static_cast<int32_t>(arrayLen), static_cast<int32_t>(sampleCount));
    if (count <= 0) return env->NewLongArray(0);

    std::vector<int16_t> samples(static_cast<size_t>(count));
    env->GetShortArrayRegion(pcmArray, 0, count, samples.data());

    AbpAsrVadSegment segs[32];
    const int32_t seg_count = abp_asr_segment_pcm16(
        samples.data(), count, streamStartMs, flushEos ? 1 : 0, segs, 32);

    jlongArray out = env->NewLongArray(seg_count * 2);
    if (!out) return nullptr;
    if (seg_count > 0) {
        jlong flat[64];
        for (int32_t i = 0; i < seg_count; ++i) {
            flat[i * 2] = segs[i].start_ms;
            flat[i * 2 + 1] = segs[i].end_ms;
        }
        env->SetLongArrayRegion(out, 0, seg_count * 2, flat);
    }
    return out;
}

JNIEXPORT jstring JNICALL
Java_com_abplayer_xr_NativeAsrJni_nativeRecognizeUtterance(
    JNIEnv* env, jclass, jlong handle, jshortArray pcmArray, jint sampleCount, jint fence) {
    if (!env) return nullptr;
    if (handle <= 0 || !pcmArray || sampleCount <= 0) {
        return env->NewStringUTF("ERR|invalid_args");
    }

    const jsize arrayLen = env->GetArrayLength(pcmArray);
    const int32_t count = std::min(static_cast<int32_t>(arrayLen), std::min(static_cast<int32_t>(sampleCount), kMaxUtteranceSamples));
    if (count <= 0) {
        return env->NewStringUTF("ERR|empty_pcm");
    }

    std::vector<int16_t> samples(static_cast<size_t>(count));
    env->GetShortArrayRegion(pcmArray, 0, count, samples.data());

    char lang[32];
    char text[4096];
    int32_t rc = abp_asr_recognize(static_cast<int64_t>(handle), samples.data(), count, fence, lang, sizeof(lang), text, sizeof(text));
    if (rc == ABP_ASR_OK) {
        std::string payload = std::string("OK|") + lang + "|" + text;
        return env->NewStringUTF(payload.c_str());
    }
    if (rc == ABP_ASR_ERR_CANCELLED) {
        return env->NewStringUTF("CANCELLED");
    }
    if (rc == ABP_ASR_ERR_RUNTIME_MISSING) {
        return env->NewStringUTF("RUNTIME_MISSING|libsherpa-onnx-c-api.so_not_loaded");
    }
    if (rc == ABP_ASR_ERR_MODEL_INVALID) {
        return env->NewStringUTF("ERR|model_files_missing");
    }
    return env->NewStringUTF("ERR|inference_failed");
}

JNIEXPORT jstring JNICALL
Java_com_abplayer_xr_NativeAsrJni_nativeGetBackendStatus(JNIEnv* env, jclass, jlong handle) {
    if (!env) return nullptr;
    char buf[128];
    abp_asr_copy_backend_status(static_cast<int64_t>(handle), buf, sizeof(buf));
    return env->NewStringUTF(buf);
}

JNIEXPORT jboolean JNICALL
Java_com_abplayer_xr_NativeAsrJni_nativeIsRuntimeAvailable(JNIEnv*, jclass) {
    return abp_asr_is_runtime_available() ? JNI_TRUE : JNI_FALSE;
}

JNIEXPORT jboolean JNICALL
Java_com_abplayer_xr_NativeAsrJni_nativeIsEngineReady(JNIEnv*, jclass, jlong handle) {
    return abp_asr_is_engine_ready(static_cast<int64_t>(handle)) ? JNI_TRUE : JNI_FALSE;
}

} // extern "C"
#endif
