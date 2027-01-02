#define ABP_RVM_EXPORTS 1
#include "RvmEngine.h"

#include <algorithm>
#include <atomic>
#include <cctype>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#if defined(_WIN32)
  #ifndef WIN32_LEAN_AND_MEAN
    #define WIN32_LEAN_AND_MEAN
  #endif
  #include <windows.h>
#else
  #include <dlfcn.h>
  #include <unistd.h>
  #if defined(__ANDROID__)
    #include <android/log.h>
    #include <jni.h>
    #include <sys/resource.h>
    #include <sys/system_properties.h>
    #if defined(__aarch64__)
      #include <cerrno>
      #include <cstdarg>
      #include <elf.h>
      #include <fcntl.h>
      #include <link.h>
      #include <sys/mman.h>
    #endif
  #endif
#endif

#include "litert/c/litert_common.h"
#include "litert/c/litert_compiled_model.h"
#include "litert/c/litert_environment.h"
#include "litert/c/litert_model.h"
#include "litert/c/litert_opaque_options.h"
#include "litert/c/litert_options.h"
#include "litert/c/litert_tensor_buffer.h"

namespace {

double now_ms() {
    using clk = std::chrono::steady_clock;
    return std::chrono::duration<double, std::milli>(clk::now().time_since_epoch()).count();
}

void log_info(const char* fmt, ...) {
#if defined(__ANDROID__)
    va_list args;
    va_start(args, fmt);
    __android_log_vprint(ANDROID_LOG_INFO, "ABPlayerRvm", fmt, args);
    va_end(args);
#else
    (void)fmt;
#endif
}

void log_err(const char* fmt, ...) {
#if defined(__ANDROID__)
    va_list args;
    va_start(args, fmt);
    __android_log_vprint(ANDROID_LOG_ERROR, "ABPlayerRvm", fmt, args);
    va_end(args);
#else
    (void)fmt;
#endif
}

void copy_cstr(char* dst, int32_t cap, const std::string& src) {
    if (!dst || cap <= 0) return;
    const size_t n = std::min<size_t>(static_cast<size_t>(cap - 1), src.size());
    if (n > 0) std::memcpy(dst, src.data(), n);
    dst[n] = '\0';
}

std::string to_lower_ascii(const char* s) {
    std::string out;
    if (!s) return out;
    out.reserve(std::strlen(s));
    for (const unsigned char* p = reinterpret_cast<const unsigned char*>(s); *p; ++p) {
        out.push_back(static_cast<char>(std::tolower(*p)));
    }
    return out;
}

std::string escape_toml_str(const std::string& s) {
    std::string out;
    out.reserve(s.size() + 8);
    for (char c : s) {
        if (c == '\\' || c == '"') out.push_back('\\');
        if (c == '\r' || c == '\n') continue;
        out.push_back(c);
    }
    return out;
}

inline uint16_t float_to_fp16(float f) {
    if (!std::isfinite(f)) return 0u;
    uint32_t bits = 0;
    std::memcpy(&bits, &f, sizeof(bits));
    const uint32_t sign = (bits >> 16) & 0x8000u;
    const uint32_t exp = (bits >> 23) & 0xFFu;
    const uint32_t mant = bits & 0x7FFFFFu;
    if (exp < 113u) return static_cast<uint16_t>(sign);
    if (exp >= 143u) return static_cast<uint16_t>(sign | 0x7BFFu);
    uint32_t h_exp = exp - 112u;
    uint32_t h_mant = (mant + 0x1000u) >> 13;
    if (h_mant >= 0x400u) {
        h_exp++;
        h_mant = 0u;
    }
    if (h_exp >= 31u) return static_cast<uint16_t>(sign | 0x7BFFu);
    return static_cast<uint16_t>(sign | (h_exp << 10) | h_mant);
}

inline float fp16_to_float(uint16_t h) {
    const uint32_t sign = static_cast<uint32_t>(h & 0x8000u) << 16;
    const uint32_t exp = (h >> 10) & 0x1Fu;
    const uint32_t mant = h & 0x3FFu;
    uint32_t bits = 0;
    if (exp == 0u) {
        if (mant == 0u) {
            bits = sign;
        } else {
            uint32_t m = mant;
            uint32_t e = 127u - 14u;
            while ((m & 0x400u) == 0u) {
                m <<= 1;
                e--;
            }
            m &= 0x3FFu;
            bits = sign | (e << 23) | (m << 13);
        }
    } else if (exp == 31u) {
        bits = sign | 0x7F800000u | (mant << 13);
    } else {
        bits = sign | ((exp + 112u) << 23) | (mant << 13);
    }
    float out = 0.0f;
    std::memcpy(&out, &bits, sizeof(out));
    return out;
}

std::mutex& litert_init_mutex() {
    static auto* s_mu = new std::mutex();
    return *s_mu;
}

struct LiteRtApi {
    bool loaded = false;
    std::string load_error;
    std::string detected_lib_dir;

    decltype(&LiteRtGetStatusString) GetStatusString = nullptr;
    decltype(&LiteRtCreateEnvironment) CreateEnvironment = nullptr;
    decltype(&LiteRtDestroyEnvironment) DestroyEnvironment = nullptr;
    decltype(&LiteRtCreateModelFromFile) CreateModelFromFile = nullptr;
    decltype(&LiteRtDestroyModel) DestroyModel = nullptr;
    decltype(&LiteRtCreateOptions) CreateOptions = nullptr;
    decltype(&LiteRtDestroyOptions) DestroyOptions = nullptr;
    decltype(&LiteRtSetOptionsHardwareAccelerators) SetOptionsHardwareAccelerators = nullptr;
    decltype(&LiteRtCreateOpaqueOptions) CreateOpaqueOptions = nullptr;
    decltype(&LiteRtDestroyOpaqueOptions) DestroyOpaqueOptions = nullptr;
    decltype(&LiteRtAddOpaqueOptions) AddOpaqueOptions = nullptr;
    decltype(&LiteRtCreateCompiledModel) CreateCompiledModel = nullptr;
    decltype(&LiteRtDestroyCompiledModel) DestroyCompiledModel = nullptr;
    decltype(&LiteRtCompiledModelIsNonCpuFullyAccelerated) IsNonCpuFullyAccelerated = nullptr;
    decltype(&LiteRtGetModelSignature) GetModelSignature = nullptr;
    decltype(&LiteRtGetNumSignatureInputs) GetNumSignatureInputs = nullptr;
    decltype(&LiteRtGetSignatureInputName) GetSignatureInputName = nullptr;
    decltype(&LiteRtGetSignatureInputTensorByIndex) GetSignatureInputTensorByIndex = nullptr;
    decltype(&LiteRtGetNumSignatureOutputs) GetNumSignatureOutputs = nullptr;
    decltype(&LiteRtGetSignatureOutputName) GetSignatureOutputName = nullptr;
    decltype(&LiteRtGetSignatureOutputTensorByIndex) GetSignatureOutputTensorByIndex = nullptr;
    decltype(&LiteRtGetRankedTensorType) GetRankedTensorType = nullptr;
    decltype(&LiteRtGetCompiledModelInputBufferRequirements) GetInputBufReq = nullptr;
    decltype(&LiteRtGetCompiledModelOutputBufferRequirements) GetOutputBufReq = nullptr;
    decltype(&LiteRtCreateManagedTensorBufferFromRequirements) CreateManagedTensorBuffer = nullptr;
    decltype(&LiteRtDestroyTensorBuffer) DestroyTensorBuffer = nullptr;
    decltype(&LiteRtGetTensorBufferType) GetTensorBufferType = nullptr;
    decltype(&LiteRtGetTensorBufferSize) GetTensorBufferSize = nullptr;
    decltype(&LiteRtGetTensorBufferPackedSize) GetTensorBufferPackedSize = nullptr;
    decltype(&LiteRtLockTensorBuffer) LockTensorBuffer = nullptr;
    decltype(&LiteRtUnlockTensorBuffer) UnlockTensorBuffer = nullptr;
    decltype(&LiteRtClearTensorBuffer) ClearTensorBuffer = nullptr;
    decltype(&LiteRtRunCompiledModel) RunCompiledModel = nullptr;

    std::string status_str(LiteRtStatus st) const {
        if (GetStatusString) {
            const char* s = GetStatusString(st);
            if (s) return std::string(s);
        }
        return "LiteRtStatus(" + std::to_string(static_cast<int>(st)) + ")";
    }

    static const LiteRtApi& instance() {
        static auto* s_api = new LiteRtApi();
        return *s_api;
    }

private:
    LiteRtApi() {
#if defined(_WIN32)
        HMODULE mod = LoadLibraryW(L"libLiteRt.dll");
        if (!mod) {
            load_error = "Failed to load libLiteRt.dll";
            return;
        }
        auto resolve = [mod](const char* name) -> void* {
            return reinterpret_cast<void*>(GetProcAddress(mod, name));
        };
#else
        void* mod = dlopen("libLiteRt.so", RTLD_NOW | RTLD_LOCAL);
        if (!mod) {
            const char* dlerr = dlerror();
            load_error = std::string("Failed to dlopen libLiteRt.so: ") + (dlerr ? dlerr : "unknown");
            return;
        }
        auto resolve = [mod](const char* name) -> void* { return dlsym(mod, name); };
#endif

#define LOAD_SYM(field, sym)                                                                 \
    do {                                                                                     \
        field = reinterpret_cast<decltype(field)>(resolve(#sym));                            \
        if (!field) {                                                                        \
            load_error = std::string("Missing LiteRT symbol: ") + #sym;                      \
            return;                                                                          \
        }                                                                                    \
    } while (0)

        GetStatusString = reinterpret_cast<decltype(GetStatusString)>(resolve("LiteRtGetStatusString"));
        DestroyOpaqueOptions = reinterpret_cast<decltype(DestroyOpaqueOptions)>(resolve("LiteRtDestroyOpaqueOptions"));
        GetTensorBufferType = reinterpret_cast<decltype(GetTensorBufferType)>(resolve("LiteRtGetTensorBufferType"));
        GetTensorBufferSize = reinterpret_cast<decltype(GetTensorBufferSize)>(resolve("LiteRtGetTensorBufferSize"));
        ClearTensorBuffer = reinterpret_cast<decltype(ClearTensorBuffer)>(resolve("LiteRtClearTensorBuffer"));

        LOAD_SYM(CreateEnvironment, LiteRtCreateEnvironment);
        LOAD_SYM(DestroyEnvironment, LiteRtDestroyEnvironment);
        LOAD_SYM(CreateModelFromFile, LiteRtCreateModelFromFile);
        LOAD_SYM(DestroyModel, LiteRtDestroyModel);
        LOAD_SYM(CreateOptions, LiteRtCreateOptions);
        LOAD_SYM(DestroyOptions, LiteRtDestroyOptions);
        LOAD_SYM(SetOptionsHardwareAccelerators, LiteRtSetOptionsHardwareAccelerators);
        LOAD_SYM(CreateOpaqueOptions, LiteRtCreateOpaqueOptions);
        LOAD_SYM(AddOpaqueOptions, LiteRtAddOpaqueOptions);
        LOAD_SYM(CreateCompiledModel, LiteRtCreateCompiledModel);
        LOAD_SYM(DestroyCompiledModel, LiteRtDestroyCompiledModel);
        LOAD_SYM(IsNonCpuFullyAccelerated, LiteRtCompiledModelIsNonCpuFullyAccelerated);
        LOAD_SYM(GetModelSignature, LiteRtGetModelSignature);
        LOAD_SYM(GetNumSignatureInputs, LiteRtGetNumSignatureInputs);
        LOAD_SYM(GetSignatureInputName, LiteRtGetSignatureInputName);
        LOAD_SYM(GetSignatureInputTensorByIndex, LiteRtGetSignatureInputTensorByIndex);
        LOAD_SYM(GetNumSignatureOutputs, LiteRtGetNumSignatureOutputs);
        LOAD_SYM(GetSignatureOutputName, LiteRtGetSignatureOutputName);
        LOAD_SYM(GetSignatureOutputTensorByIndex, LiteRtGetSignatureOutputTensorByIndex);
        LOAD_SYM(GetRankedTensorType, LiteRtGetRankedTensorType);
        LOAD_SYM(GetInputBufReq, LiteRtGetCompiledModelInputBufferRequirements);
        LOAD_SYM(GetOutputBufReq, LiteRtGetCompiledModelOutputBufferRequirements);
        LOAD_SYM(CreateManagedTensorBuffer, LiteRtCreateManagedTensorBufferFromRequirements);
        LOAD_SYM(DestroyTensorBuffer, LiteRtDestroyTensorBuffer);
        LOAD_SYM(GetTensorBufferPackedSize, LiteRtGetTensorBufferPackedSize);
        LOAD_SYM(LockTensorBuffer, LiteRtLockTensorBuffer);
        LOAD_SYM(UnlockTensorBuffer, LiteRtUnlockTensorBuffer);
        LOAD_SYM(RunCompiledModel, LiteRtRunCompiledModel);
#undef LOAD_SYM

#if !defined(_WIN32)
        Dl_info info{};
        if (dladdr(reinterpret_cast<void*>(CreateEnvironment), &info) && info.dli_fname) {
            std::string p(info.dli_fname);
            size_t slash = p.find_last_of('/');
            if (slash != std::string::npos) detected_lib_dir = p.substr(0, slash);
        }
#endif
        loaded = true;
    }
};

struct TensorSlot {
    std::string name;
    LiteRtRankedTensorType type{};
    LiteRtTensorBuffer buffer = nullptr;
    size_t packed_bytes = 0;
    size_t alloc_bytes = 0;
    bool alloc_verified = false;
    LiteRtTensorBufferType buf_type = kLiteRtTensorBufferTypeUnknown;
};

struct RecurrentPair {
    int32_t in_idx = -1;
    int32_t out_idx = -1;
    bool can_swap_handles = false;
};

bool zero_tensor_buffer(const LiteRtApi& api, LiteRtTensorBuffer buf, size_t packed_bytes) {
    if (!buf || packed_bytes == 0) return false;
    if (api.ClearTensorBuffer && api.ClearTensorBuffer(buf) == kLiteRtStatusOk) {
        return true;
    }
    void* ptr = nullptr;
    if (api.LockTensorBuffer(buf, &ptr, kLiteRtTensorBufferLockModeWrite) != kLiteRtStatusOk || !ptr) {
        return false;
    }
    std::memset(ptr, 0, packed_bytes);
    api.UnlockTensorBuffer(buf);
    return true;
}

struct LiteRtRvmSession {
    LiteRtEnvironment env = nullptr;
    LiteRtModel model = nullptr;
    LiteRtOptions opts = nullptr;
    LiteRtCompiledModel compiled = nullptr;

    std::vector<TensorSlot> inputs;
    std::vector<TensorSlot> outputs;
    std::vector<LiteRtTensorBuffer> in_handles;
    std::vector<LiteRtTensorBuffer> out_handles;
    std::vector<RecurrentPair> recurrent_pairs;

    int32_t src_in_idx = -1;
    int32_t downsample_in_idx = -1;
    int32_t pha_out_idx = -1;

    int32_t in_w = 0;
    int32_t in_h = 0;
    bool in_nchw = false;
    LiteRtElementType in_elem_type = kLiteRtElementTypeFloat32;

    int32_t out_w = 0;
    int32_t out_h = 0;
    LiteRtElementType out_elem_type = kLiteRtElementTypeFloat32;

    bool using_gpu = false;
    bool gpu_priority_low_active = false;
    int32_t logged_perf_frames = 0;
    float init_ms = 0.0f;
    std::string backend_name = "None";
    std::vector<float> rgb_f32_scratch;
    std::vector<float> alpha_f32_scratch;
    std::vector<uint8_t> full_alpha_r8_scratch;
    AbpRvmFitRect last_fit{0, 0, 0, 0};

    ~LiteRtRvmSession() { destroy(); }

    void destroy() {
        const auto& api = LiteRtApi::instance();
        if (!api.loaded) return;
        for (auto& s : inputs) {
            if (s.buffer) {
                api.DestroyTensorBuffer(s.buffer);
                s.buffer = nullptr;
            }
        }
        for (auto& s : outputs) {
            if (s.buffer) {
                api.DestroyTensorBuffer(s.buffer);
                s.buffer = nullptr;
            }
        }
        inputs.clear();
        outputs.clear();
        in_handles.clear();
        out_handles.clear();
        recurrent_pairs.clear();
        if (compiled) { api.DestroyCompiledModel(compiled); compiled = nullptr; }
        if (opts) { api.DestroyOptions(opts); opts = nullptr; }
        if (model) { api.DestroyModel(model); model = nullptr; }
        if (env) { api.DestroyEnvironment(env); env = nullptr; }
    }

    bool reset_recurrent_states() {
        const auto& api = LiteRtApi::instance();
        if (!api.loaded) return false;
        bool all_ok = true;
        for (const auto& pair : recurrent_pairs) {
            if (pair.in_idx < 0 || static_cast<size_t>(pair.in_idx) >= inputs.size()) continue;
            auto& slot = inputs[static_cast<size_t>(pair.in_idx)];
            if (!zero_tensor_buffer(api, slot.buffer, slot.packed_bytes)) {
                all_ok = false;
            }
        }
        last_fit = AbpRvmFitRect{0, 0, 0, 0};
        return all_ok;
    }

    bool write_downsample_ratio(float ratio) {
        if (downsample_in_idx < 0 || static_cast<size_t>(downsample_in_idx) >= inputs.size()) return true;
        const auto& api = LiteRtApi::instance();
        auto& slot = inputs[static_cast<size_t>(downsample_in_idx)];
        const bool is_fp16 = (slot.type.element_type == kLiteRtElementTypeFloat16 && slot.packed_bytes == sizeof(uint16_t));
        const bool is_fp32 = (slot.type.element_type == kLiteRtElementTypeFloat32 && slot.packed_bytes == sizeof(float));
        if (!is_fp16 && !is_fp32) return false;
        void* ptr = nullptr;
        if (api.LockTensorBuffer(slot.buffer, &ptr, kLiteRtTensorBufferLockModeWrite) != kLiteRtStatusOk || !ptr) {
            return false;
        }
        if (is_fp16) {
            *reinterpret_cast<uint16_t*>(ptr) = float_to_fp16(ratio);
        } else {
            *reinterpret_cast<float*>(ptr) = ratio;
        }
        api.UnlockTensorBuffer(slot.buffer);
        return true;
    }

    bool init(
        const std::string& model_path,
        const std::string& runtime_lib_dir,
        const std::string& cache_dir,
        const std::string& cache_key,
        bool want_gpu,
        bool gpu_priority_low,
        int32_t cpu_threads,
        std::string& out_error) {
        const auto& api = LiteRtApi::instance();
        if (!api.loaded) {
            out_error = api.load_error.empty() ? "LiteRT runtime unavailable" : api.load_error;
            return false;
        }
        if (model_path.empty()) {
            out_error = "Empty RVM model path";
            return false;
        }

        const double t0 = now_ms();
        const std::string lib_dir = !runtime_lib_dir.empty() ? runtime_lib_dir : api.detected_lib_dir;
        LiteRtEnvOption env_opts[2]{};
        int num_env_opts = 0;
        if (want_gpu) {
            if (!lib_dir.empty()) {
                env_opts[num_env_opts].tag = kLiteRtEnvOptionTagRuntimeLibraryDir;
                env_opts[num_env_opts].value.type = kLiteRtAnyTypeString;
                env_opts[num_env_opts].value.str_value = lib_dir.c_str();
                num_env_opts++;
            }
        } else {
            env_opts[num_env_opts].tag = kLiteRtEnvOptionTagAutoRegisterAccelerators;
            env_opts[num_env_opts].value.type = kLiteRtAnyTypeInt;
            env_opts[num_env_opts].value.int_value = static_cast<int64_t>(kLiteRtHwAcceleratorCpu);
            num_env_opts++;
        }

        LiteRtStatus st = api.CreateEnvironment(num_env_opts, num_env_opts ? env_opts : nullptr, &env);
        if (st != kLiteRtStatusOk) {
            out_error = "LiteRtCreateEnvironment failed: " + api.status_str(st);
            destroy();
            return false;
        }

        st = api.CreateModelFromFile(env, model_path.c_str(), &model);
        if (st != kLiteRtStatusOk) {
            const char* prefix = abp_rvm_is_corrupt_model_status(static_cast<int32_t>(st))
                ? "MODEL_CORRUPT:" : "";
            out_error = std::string(prefix) + "LiteRtCreateModelFromFile failed: " + api.status_str(st);
            destroy();
            return false;
        }

        const int32_t safe_threads = std::clamp(cpu_threads > 0 ? cpu_threads : 4, 1, 6);
        auto clear_buffers = [&]() {
            for (auto& s : inputs) {
                if (s.buffer) { api.DestroyTensorBuffer(s.buffer); s.buffer = nullptr; }
            }
            for (auto& s : outputs) {
                if (s.buffer) { api.DestroyTensorBuffer(s.buffer); s.buffer = nullptr; }
            }
            inputs.clear();
            outputs.clear();
            in_handles.clear();
            out_handles.clear();
            recurrent_pairs.clear();
        };

        auto try_build = [&](bool enable_gpu, std::string& build_err) -> bool {
            clear_buffers();
            if (compiled) { api.DestroyCompiledModel(compiled); compiled = nullptr; }
            if (opts) { api.DestroyOptions(opts); opts = nullptr; }
            st = api.CreateOptions(&opts);
            if (st != kLiteRtStatusOk) { build_err = "CreateOptions failed: " + api.status_str(st); return false; }
            st = api.SetOptionsHardwareAccelerators(
                opts, enable_gpu ? kLiteRtHwAcceleratorGpu : kLiteRtHwAcceleratorCpu);
            if (st != kLiteRtStatusOk) { build_err = "SetHardwareAccelerators failed: " + api.status_str(st); return false; }

            if (enable_gpu) {
                std::string toml;
                toml += "precision = 1\n";
                if (gpu_priority_low) toml += "priority = 1\n";
                toml += "kernel_batch_size = 6\n";
                if (!cache_dir.empty() && !cache_key.empty()) {
                    toml += "serialization_dir = \"" + escape_toml_str(cache_dir) + "\"\n";
                    toml += "model_cache_key = \"" + escape_toml_str(cache_key) + "\"\n";
                    toml += "serialize_program_cache = true\n";
                }
                char* payload = static_cast<char*>(std::malloc(toml.size() + 1));
                if (payload) {
                    std::memcpy(payload, toml.c_str(), toml.size() + 1);
                    LiteRtOpaqueOptions opaque = nullptr;
                    if (api.CreateOpaqueOptions("gpu_options", payload, std::free, &opaque) == kLiteRtStatusOk) {
                        if (api.AddOpaqueOptions(opts, opaque) != kLiteRtStatusOk && api.DestroyOpaqueOptions) {
                            api.DestroyOpaqueOptions(opaque);
                        }
                    } else {
                        std::free(payload);
                    }
                }
            } else {
                std::string toml = "num_threads = " + std::to_string(safe_threads) + "\n";
                char* payload = static_cast<char*>(std::malloc(toml.size() + 1));
                if (payload) {
                    std::memcpy(payload, toml.c_str(), toml.size() + 1);
                    LiteRtOpaqueOptions opaque = nullptr;
                    if (api.CreateOpaqueOptions("cpu_options", payload, std::free, &opaque) == kLiteRtStatusOk) {
                        if (api.AddOpaqueOptions(opts, opaque) != kLiteRtStatusOk && api.DestroyOpaqueOptions) {
                            api.DestroyOpaqueOptions(opaque);
                        }
                    } else {
                        std::free(payload);
                    }
                }
            }

            st = api.CreateCompiledModel(env, model, opts, &compiled);
            if (st != kLiteRtStatusOk) {
                compiled = nullptr;
                build_err = "CreateCompiledModel failed: " + api.status_str(st);
                return false;
            }
            bool full_non_cpu = false;
            api.IsNonCpuFullyAccelerated(compiled, &full_non_cpu);
            using_gpu = enable_gpu && full_non_cpu;
            gpu_priority_low_active = using_gpu && gpu_priority_low;
            logged_perf_frames = 0;
            if (enable_gpu && !full_non_cpu) {
                build_err = "GPU model not fully accelerated";
                return false;
            }
            backend_name = using_gpu
                ? "LiteRT_RVM_GPU_FP16"
                : ("LiteRT_RVM_CPU_XNNPACK_" + std::to_string(safe_threads) + "T");

            LiteRtSignature sig = nullptr;
            st = api.GetModelSignature(model, 0, &sig);
            if (st != kLiteRtStatusOk || !sig) {
                build_err = "LiteRtGetModelSignature failed: " + api.status_str(st);
                return false;
            }

            LiteRtParamIndex num_in = 0, num_out = 0;
            if (api.GetNumSignatureInputs(sig, &num_in) != kLiteRtStatusOk ||
                api.GetNumSignatureOutputs(sig, &num_out) != kLiteRtStatusOk ||
                num_in < 5 || num_out < 5) {
                build_err = "RVM signature requires at least 5 inputs and 5 outputs";
                return false;
            }

            inputs.resize(num_in);
            outputs.resize(num_out);
            in_handles.resize(num_in, nullptr);
            out_handles.resize(num_out, nullptr);

            for (LiteRtParamIndex i = 0; i < num_in; ++i) {
                const char* name = nullptr;
                LiteRtTensor tensor = nullptr;
                LiteRtTensorBufferRequirements req = nullptr;
                if (api.GetSignatureInputName(sig, i, &name) == kLiteRtStatusOk && name) {
                    inputs[i].name = name;
                }
                if (api.GetSignatureInputTensorByIndex(sig, i, &tensor) != kLiteRtStatusOk ||
                    api.GetRankedTensorType(tensor, &inputs[i].type) != kLiteRtStatusOk ||
                    api.GetInputBufReq(compiled, 0, i, &req) != kLiteRtStatusOk ||
                    api.CreateManagedTensorBuffer(env, &inputs[i].type, req, &inputs[i].buffer) != kLiteRtStatusOk ||
                    api.GetTensorBufferPackedSize(inputs[i].buffer, &inputs[i].packed_bytes) != kLiteRtStatusOk ||
                    inputs[i].packed_bytes == 0) {
                    build_err = "Failed to allocate RVM input buffer #" + std::to_string(i);
                    return false;
                }
                inputs[i].alloc_bytes = 0;
                inputs[i].alloc_verified = false;
                if (api.GetTensorBufferSize) {
                    size_t sz = 0;
                    if (api.GetTensorBufferSize(inputs[i].buffer, &sz) == kLiteRtStatusOk && sz > 0) {
                        inputs[i].alloc_bytes = sz;
                        inputs[i].alloc_verified = true;
                    }
                }
                if (api.GetTensorBufferType) api.GetTensorBufferType(inputs[i].buffer, &inputs[i].buf_type);
                in_handles[i] = inputs[i].buffer;
            }

            for (LiteRtParamIndex i = 0; i < num_out; ++i) {
                const char* name = nullptr;
                LiteRtTensor tensor = nullptr;
                LiteRtTensorBufferRequirements req = nullptr;
                if (api.GetSignatureOutputName(sig, i, &name) == kLiteRtStatusOk && name) {
                    outputs[i].name = name;
                }
                if (api.GetSignatureOutputTensorByIndex(sig, i, &tensor) != kLiteRtStatusOk ||
                    api.GetRankedTensorType(tensor, &outputs[i].type) != kLiteRtStatusOk ||
                    api.GetOutputBufReq(compiled, 0, i, &req) != kLiteRtStatusOk ||
                    api.CreateManagedTensorBuffer(env, &outputs[i].type, req, &outputs[i].buffer) != kLiteRtStatusOk ||
                    api.GetTensorBufferPackedSize(outputs[i].buffer, &outputs[i].packed_bytes) != kLiteRtStatusOk ||
                    outputs[i].packed_bytes == 0) {
                    build_err = "Failed to allocate RVM output buffer #" + std::to_string(i);
                    return false;
                }
                outputs[i].alloc_bytes = 0;
                outputs[i].alloc_verified = false;
                if (api.GetTensorBufferSize) {
                    size_t sz = 0;
                    if (api.GetTensorBufferSize(outputs[i].buffer, &sz) == kLiteRtStatusOk && sz > 0) {
                        outputs[i].alloc_bytes = sz;
                        outputs[i].alloc_verified = true;
                    }
                }
                if (api.GetTensorBufferType) api.GetTensorBufferType(outputs[i].buffer, &outputs[i].buf_type);
                out_handles[i] = outputs[i].buffer;
            }

            if (!bind_rvm_signature(build_err)) {
                return false;
            }
            if (!reset_recurrent_states()) {
                build_err = "Failed to zero-initialize RVM recurrent state buffers";
                return false;
            }
            if (!write_downsample_ratio(1.0f)) {
                build_err = "Failed to initialize RVM downsample_ratio buffer";
                return false;
            }
            return true;
        };

        std::string gpu_err;
        bool built = false;
        if (want_gpu) {
            built = try_build(true, gpu_err);
            if (!built) {
                log_err("LiteRT RVM GPU init failed (%s), falling back to CPU XNNPACK", gpu_err.c_str());
                std::string cpu_err;
                built = try_build(false, cpu_err);
                if (!built) out_error = cpu_err;
            }
        } else {
            built = try_build(false, out_error);
        }
        if (!built) {
            destroy();
            return false;
        }

        rgb_f32_scratch.resize(static_cast<size_t>(in_w) * static_cast<size_t>(in_h) * 3u);
        alpha_f32_scratch.resize(static_cast<size_t>(out_w) * static_cast<size_t>(out_h));
        init_ms = static_cast<float>(now_ms() - t0);
        log_info("RVM ready backend=%s in=%dx%d(%s) out=%dx%d recurrent=%zu init_ms=%.1f",
                 backend_name.c_str(), in_w, in_h, in_nchw ? "NCHW" : "NHWC",
                 out_w, out_h, recurrent_pairs.size(), init_ms);
        return true;
    }

    bool bind_rvm_signature(std::string& out_error) {
        src_in_idx = -1;
        downsample_in_idx = -1;
        pha_out_idx = -1;
        recurrent_pairs.clear();

        auto map_elem = [](LiteRtElementType et) -> int32_t {
            if (et == kLiteRtElementTypeFloat32) return 1;
            if (et == kLiteRtElementTypeFloat16) return 2;
            return 0;
        };
        auto to_descs = [&](const std::vector<TensorSlot>& slots) {
            std::vector<AbpRvmTensorDesc> descs(slots.size());
            for (size_t i = 0; i < slots.size(); ++i) {
                descs[i].name = slots[i].name.c_str();
                descs[i].element_type = map_elem(slots[i].type.element_type);
                descs[i].rank = static_cast<int32_t>(slots[i].type.layout.rank);
                for (int d = 0; d < 4; ++d) {
                    descs[i].dims[d] = (d < descs[i].rank) ? slots[i].type.layout.dimensions[d] : 0;
                }
                descs[i].packed_bytes = static_cast<uint64_t>(slots[i].packed_bytes);
                descs[i].alloc_bytes = static_cast<uint64_t>(slots[i].alloc_bytes);
                descs[i].alloc_verified = slots[i].alloc_verified ? 1 : 0;
                descs[i].buf_type = (slots[i].buf_type == kLiteRtTensorBufferTypeUnknown)
                    ? 0 : static_cast<int32_t>(slots[i].buf_type);
            }
            return descs;
        };

        std::vector<AbpRvmTensorDesc> in_descs = to_descs(inputs);
        std::vector<AbpRvmTensorDesc> out_descs = to_descs(outputs);
        AbpRvmBoundSignature bound{};
        if (!abp_rvm_bind_signature_descs(
                in_descs.data(), static_cast<int32_t>(in_descs.size()),
                out_descs.data(), static_cast<int32_t>(out_descs.size()),
                &bound)) {
            out_error = "MODEL_CORRUPT:Invalid RVM signature contract (requires batch=1, matching src/pha dims, 4 strict recurrent states, valid float downsample_ratio, and all inputs bound)";
            return false;
        }

        src_in_idx = bound.src_in_idx;
        downsample_in_idx = bound.downsample_in_idx;
        pha_out_idx = bound.pha_out_idx;
        in_w = bound.in_w;
        in_h = bound.in_h;
        in_nchw = bound.in_nchw != 0;
        out_w = bound.out_w;
        out_h = bound.out_h;
        in_elem_type = inputs[static_cast<size_t>(src_in_idx)].type.element_type;
        out_elem_type = outputs[static_cast<size_t>(pha_out_idx)].type.element_type;

        for (int k = 0; k < bound.rec_count; ++k) {
            RecurrentPair pair{};
            pair.in_idx = bound.rec_in_idx[k];
            pair.out_idx = bound.rec_out_idx[k];
            pair.can_swap_handles = bound.rec_can_swap[k] != 0;
            recurrent_pairs.push_back(pair);
        }
        return true;
    }

    bool infer(
        const uint8_t* rgba,
        int32_t src_w,
        int32_t src_h,
        bool flip_y,
        bool need_reset_recurrent,
        std::vector<uint8_t>& out_alpha_r8,
        int32_t& out_actual_w,
        int32_t& out_actual_h,
        float& out_infer_ms,
        float& out_mean_alpha,
        float& out_fg_coverage,
        std::string& out_error) {
        const auto& api = LiteRtApi::instance();
        if (!compiled || src_in_idx < 0 || pha_out_idx < 0) {
            out_error = "RVM session not initialized";
            return false;
        }
        AbpRvmFitRect fit{};
        abp_rvm_compute_fit_rect(src_w, src_h, in_w, in_h, &fit);
        if (last_fit.w > 0 &&
            (fit.x != last_fit.x || fit.y != last_fit.y || fit.w != last_fit.w || fit.h != last_fit.h)) {
            need_reset_recurrent = true;
        }
        if (need_reset_recurrent && !reset_recurrent_states()) {
            out_error = "Failed to reset RVM recurrent buffers";
            return false;
        }
        last_fit = fit;

        const double t0 = now_ms();
        abp_rvm_pack_rgba_to_rgb_f32_fitted(
            rgba, src_w, src_h, flip_y ? 1 : 0,
            in_w, in_h, in_nchw ? 1 : 0, &fit, rgb_f32_scratch.data());

        // Upload src tensor
        auto& src_slot = inputs[static_cast<size_t>(src_in_idx)];
        void* in_ptr = nullptr;
        LiteRtStatus st = api.LockTensorBuffer(src_slot.buffer, &in_ptr, kLiteRtTensorBufferLockModeWrite);
        if (st != kLiteRtStatusOk || !in_ptr) {
            out_error = "Lock src buffer failed: " + api.status_str(st);
            return false;
        }
        const size_t elem_count = rgb_f32_scratch.size();
        if (in_elem_type == kLiteRtElementTypeFloat32 && src_slot.packed_bytes >= elem_count * sizeof(float)) {
            std::memcpy(in_ptr, rgb_f32_scratch.data(), elem_count * sizeof(float));
        } else if (in_elem_type == kLiteRtElementTypeFloat16 && src_slot.packed_bytes >= elem_count * sizeof(uint16_t)) {
            auto* dst = static_cast<uint16_t*>(in_ptr);
            for (size_t i = 0; i < elem_count; ++i) dst[i] = float_to_fp16(rgb_f32_scratch[i]);
        } else if (in_elem_type == kLiteRtElementTypeUInt8 && src_slot.packed_bytes >= elem_count) {
            auto* dst = static_cast<uint8_t*>(in_ptr);
            for (size_t i = 0; i < elem_count; ++i) {
                int v = static_cast<int>(std::lround(rgb_f32_scratch[i] * 255.0f));
                dst[i] = static_cast<uint8_t>(std::clamp(v, 0, 255));
            }
        } else {
            api.UnlockTensorBuffer(src_slot.buffer);
            out_error = "Unsupported RVM src tensor format/size";
            return false;
        }
        api.UnlockTensorBuffer(src_slot.buffer);
        const double t_pack = now_ms();

        for (size_t i = 0; i < inputs.size(); ++i) in_handles[i] = inputs[i].buffer;
        for (size_t i = 0; i < outputs.size(); ++i) out_handles[i] = outputs[i].buffer;

        st = api.RunCompiledModel(
            compiled, 0,
            in_handles.size(), in_handles.data(),
            out_handles.size(), out_handles.data());
        if (st != kLiteRtStatusOk) {
            reset_recurrent_states();
            out_error = "LiteRtRunCompiledModel failed: " + api.status_str(st);
            return false;
        }
        const double t_run = now_ms();

        // Read pha alpha matte
        auto& pha_slot = outputs[static_cast<size_t>(pha_out_idx)];
        void* out_ptr = nullptr;
        st = api.LockTensorBuffer(pha_slot.buffer, &out_ptr, kLiteRtTensorBufferLockModeRead);
        if (st != kLiteRtStatusOk || !out_ptr) {
            out_error = "Lock pha buffer failed: " + api.status_str(st);
            return false;
        }
        const size_t px_count = static_cast<size_t>(out_w) * static_cast<size_t>(out_h);
        const bool is_cropped = !(fit.x == 0 && fit.y == 0 && fit.w == in_w && fit.h == in_h);
        std::vector<uint8_t>& unpack_dst = is_cropped ? full_alpha_r8_scratch : out_alpha_r8;
        unpack_dst.resize(px_count);
        if (out_elem_type == kLiteRtElementTypeFloat32 && pha_slot.packed_bytes >= px_count * sizeof(float)) {
            abp_rvm_unpack_alpha_f32_to_r8(
                static_cast<const float*>(out_ptr), static_cast<int32_t>(px_count),
                unpack_dst.data(), &out_mean_alpha, &out_fg_coverage);
        } else if (out_elem_type == kLiteRtElementTypeFloat16 && pha_slot.packed_bytes >= px_count * sizeof(uint16_t)) {
            const auto* src = static_cast<const uint16_t*>(out_ptr);
            for (size_t i = 0; i < px_count; ++i) alpha_f32_scratch[i] = fp16_to_float(src[i]);
            abp_rvm_unpack_alpha_f32_to_r8(
                alpha_f32_scratch.data(), static_cast<int32_t>(px_count),
                unpack_dst.data(), &out_mean_alpha, &out_fg_coverage);
        } else if (out_elem_type == kLiteRtElementTypeUInt8 && pha_slot.packed_bytes >= px_count) {
            const auto* src = static_cast<const uint8_t*>(out_ptr);
            double sum = 0.0;
            size_t fg = 0;
            for (size_t i = 0; i < px_count; ++i) {
                uint8_t v = src[i];
                unpack_dst[i] = v;
                sum += static_cast<double>(v) / 255.0;
                if (v >= 128u) fg++;
            }
            out_mean_alpha = px_count ? static_cast<float>(sum / static_cast<double>(px_count)) : 0.0f;
            out_fg_coverage = px_count ? static_cast<float>(static_cast<double>(fg) / static_cast<double>(px_count)) : 0.0f;
        } else {
            api.UnlockTensorBuffer(pha_slot.buffer);
            out_error = "Unsupported RVM pha tensor format/size";
            return false;
        }
        api.UnlockTensorBuffer(pha_slot.buffer);
        if (is_cropped) {
            AbpRvmFitRect out_fit = fit;
            if (in_w != out_w || in_h != out_h) {
                out_fit.x = static_cast<int32_t>((static_cast<int64_t>(fit.x) * out_w) / std::max(1, in_w));
                out_fit.y = static_cast<int32_t>((static_cast<int64_t>(fit.y) * out_h) / std::max(1, in_h));
                out_fit.w = std::max(1, static_cast<int32_t>((static_cast<int64_t>(fit.w) * out_w) / std::max(1, in_w)));
                out_fit.h = std::max(1, static_cast<int32_t>((static_cast<int64_t>(fit.h) * out_h) / std::max(1, in_h)));
                out_fit.x = std::clamp(out_fit.x, 0, std::max(0, out_w - 1));
                out_fit.y = std::clamp(out_fit.y, 0, std::max(0, out_h - 1));
                out_fit.w = std::clamp(out_fit.w, 1, out_w - out_fit.x);
                out_fit.h = std::clamp(out_fit.h, 1, out_h - out_fit.y);
            }
            out_alpha_r8.resize(static_cast<size_t>(out_fit.w) * static_cast<size_t>(out_fit.h));
            abp_rvm_crop_alpha_r8(
                full_alpha_r8_scratch.data(), out_w, out_h, &out_fit,
                out_alpha_r8.data(), &out_mean_alpha, &out_fg_coverage);
            out_actual_w = out_fit.w;
            out_actual_h = out_fit.h;
        } else {
            out_actual_w = out_w;
            out_actual_h = out_h;
        }
        const double t_pha = now_ms();

        // Advance recurrent states r1o..r4o -> r1i..r4i (O(1) handle swap on matching zero-stride buffers)
        int swap_count = 0;
        for (const auto& pair : recurrent_pairs) {
            auto& in_slot = inputs[static_cast<size_t>(pair.in_idx)];
            auto& out_slot = outputs[static_cast<size_t>(pair.out_idx)];
            if (pair.can_swap_handles) {
                std::swap(in_slot.buffer, out_slot.buffer);
                swap_count++;
            } else if (in_slot.packed_bytes == out_slot.packed_bytes && in_slot.packed_bytes > 0) {
                void* src_p = nullptr;
                void* dst_p = nullptr;
                if (api.LockTensorBuffer(out_slot.buffer, &src_p, kLiteRtTensorBufferLockModeRead) != kLiteRtStatusOk || !src_p) {
                    reset_recurrent_states();
                    out_error = "Failed to lock recurrent output buffer";
                    return false;
                }
                if (api.LockTensorBuffer(in_slot.buffer, &dst_p, kLiteRtTensorBufferLockModeWrite) != kLiteRtStatusOk || !dst_p) {
                    api.UnlockTensorBuffer(out_slot.buffer);
                    reset_recurrent_states();
                    out_error = "Failed to lock recurrent input buffer";
                    return false;
                }
                std::memcpy(dst_p, src_p, in_slot.packed_bytes);
                api.UnlockTensorBuffer(in_slot.buffer);
                api.UnlockTensorBuffer(out_slot.buffer);
            } else {
                reset_recurrent_states();
                out_error = "Recurrent buffer size mismatch";
                return false;
            }
        }

        const double t_rec = now_ms();
        out_infer_ms = static_cast<float>(t_rec - t0);
        if (logged_perf_frames < 5) {
            logged_perf_frames++;
            log_info("RVM frame #%d: pack=%.1fms run=%.1fms pha=%.1fms rec=%.1fms total=%.1fms swap=%d/%u gpu=%d prioLow=%d batch=6",
                logged_perf_frames,
                t_pack - t0, t_run - t_pack, t_pha - t_run, t_rec - t_pha, t_rec - t0,
                swap_count, static_cast<unsigned>(recurrent_pairs.size()),
                using_gpu ? 1 : 0, gpu_priority_low_active ? 1 : 0);
        }
        return true;
    }
};

} // namespace

struct RvmEngineImpl {
    std::string model_path;
    std::string runtime_lib_dir;
    std::string cache_dir;
    std::string cache_key;
    bool want_gpu = true;
    bool gpu_priority_low = true;
    int32_t cpu_threads = 4;

    std::mutex mu;
    std::condition_variable cv;
    bool stop_requested = false;

    int32_t state = ABP_RVM_STATE_INITIALIZING;
    int32_t in_w = 0;
    int32_t in_h = 0;
    int32_t out_w = 0;
    int32_t out_h = 0;
    int32_t using_gpu = 0;
    int32_t recurrent_count = 0;
    int32_t completed_frames = 0;
    int32_t consecutive_infer_errors = 0;
    float init_ms = 0.0f;
    std::string backend_name = "Initializing";
    std::string error_msg;

    struct PendingJob {
        bool valid = false;
        std::vector<uint8_t> rgba;
        int32_t width = 0;
        int32_t height = 0;
        int64_t frame_seq = -1;
        int64_t media_pts_ms = -1;
        int32_t generation = 0;
        bool flip_y = false;
    } pending;

    struct CompletedResult {
        bool valid = false;
        std::vector<uint8_t> alpha_r8;
        AbpRvmResultMeta meta{};
    } completed;

    bool recurrent_reset_pending = true;
    int32_t active_generation = 0;

#if defined(__ANDROID__)
    JavaVM* jvm = nullptr;
    jobject wakeup_global = nullptr;
    jmethodID runnable_run = nullptr;

    void set_wakeup_callback(JNIEnv* env, jobject callback) {
        std::lock_guard<std::mutex> lock(mu);
        if (wakeup_global && env) {
            env->DeleteGlobalRef(wakeup_global);
            wakeup_global = nullptr;
            runnable_run = nullptr;
        }
        if (env && callback) {
            env->GetJavaVM(&jvm);
            wakeup_global = env->NewGlobalRef(callback);
            jclass cls = env->GetObjectClass(callback);
            if (cls) {
                runnable_run = env->GetMethodID(cls, "run", "()V");
                env->DeleteLocalRef(cls);
            }
        }
    }

    void notify_wakeup(JNIEnv* worker_env) {
        if (!worker_env) return;
        jobject cb = nullptr;
        jmethodID run_mid = nullptr;
        {
            std::lock_guard<std::mutex> lock(mu);
            if (!stop_requested && wakeup_global && runnable_run) {
                cb = worker_env->NewLocalRef(wakeup_global);
                run_mid = runnable_run;
            }
        }
        if (cb) {
            worker_env->CallVoidMethod(cb, run_mid);
            if (worker_env->ExceptionCheck()) worker_env->ExceptionClear();
            worker_env->DeleteLocalRef(cb);
        }
    }
#endif

    std::thread worker;

    void start() {
        worker = std::thread([this]() { run_loop(); });
    }

    void stop() {
        {
            std::lock_guard<std::mutex> lock(mu);
            stop_requested = true;
            state = ABP_RVM_STATE_SHUTDOWN;
            pending.valid = false;
        }
        cv.notify_all();
        if (worker.joinable()) worker.join();
#if defined(__ANDROID__)
        if (jvm && wakeup_global) {
            JNIEnv* env = nullptr;
            bool attached = false;
            if (jvm->GetEnv(reinterpret_cast<void**>(&env), JNI_VERSION_1_6) == JNI_EDETACHED) {
                if (jvm->AttachCurrentThread(&env, nullptr) == JNI_OK) attached = true;
            }
            if (env) {
                env->DeleteGlobalRef(wakeup_global);
                wakeup_global = nullptr;
                runnable_run = nullptr;
            }
            if (attached) jvm->DetachCurrentThread();
        }
#endif
    }

    void run_loop() {
#if defined(__ANDROID__)
        setpriority(PRIO_PROCESS, 0, -2);
        JNIEnv* worker_env = nullptr;
        bool attached_jvm = false;
#endif
        std::unique_ptr<LiteRtRvmSession> sess(new LiteRtRvmSession());
        std::string err;
        bool ok = false;
        {
            std::lock_guard<std::mutex> init_lock(litert_init_mutex());
            ok = sess->init(model_path, runtime_lib_dir, cache_dir, cache_key,
                            want_gpu, gpu_priority_low, cpu_threads, err);
        }
        {
            std::lock_guard<std::mutex> lock(mu);
            if (stop_requested) return;
            if (!ok) {
                state = ABP_RVM_STATE_ERROR;
                backend_name = "None";
                error_msg = err;
            } else {
                state = ABP_RVM_STATE_READY;
                in_w = sess->in_w;
                in_h = sess->in_h;
                out_w = sess->out_w;
                out_h = sess->out_h;
                using_gpu = sess->using_gpu ? 1 : 0;
                recurrent_count = static_cast<int32_t>(sess->recurrent_pairs.size());
                init_ms = sess->init_ms;
                backend_name = sess->backend_name;
                error_msg.clear();
            }
        }
#if defined(__ANDROID__)
        auto ensure_worker_env = [&]() -> JNIEnv* {
            if (worker_env) return worker_env;
            JavaVM* vm = nullptr;
            {
                std::lock_guard<std::mutex> lock(mu);
                vm = jvm;
            }
            if (!vm) return nullptr;
            if (vm->GetEnv(reinterpret_cast<void**>(&worker_env), JNI_VERSION_1_6) == JNI_EDETACHED) {
                if (vm->AttachCurrentThread(&worker_env, nullptr) == JNI_OK) {
                    attached_jvm = true;
                } else {
                    worker_env = nullptr;
                }
            }
            return worker_env;
        };
        notify_wakeup(ensure_worker_env());
#endif
        if (!ok) {
#if defined(__ANDROID__)
            if (attached_jvm && jvm) jvm->DetachCurrentThread();
#endif
            return;
        }

        std::vector<uint8_t> work_rgba;
        std::vector<uint8_t> out_alpha;
        while (true) {
            int32_t w = 0, h = 0, gen = 0;
            int64_t seq = -1, pts = -1;
            bool flip_y = false;
            bool do_reset = false;
            {
                std::unique_lock<std::mutex> lock(mu);
                cv.wait(lock, [this]() { return stop_requested || pending.valid; });
                if (stop_requested) break;
                work_rgba.swap(pending.rgba);
                w = pending.width;
                h = pending.height;
                seq = pending.frame_seq;
                pts = pending.media_pts_ms;
                gen = pending.generation;
                flip_y = pending.flip_y;
                pending.valid = false;
                if (recurrent_reset_pending || gen != active_generation) {
                    do_reset = true;
                    recurrent_reset_pending = false;
                    active_generation = gen;
                }
            }

            int32_t actual_out_w = sess->out_w;
            int32_t actual_out_h = sess->out_h;
            float infer_ms = 0.0f, mean_a = 0.0f, fg_cov = 0.0f;
            std::string run_err;
            const bool ran = sess->infer(
                work_rgba.data(), w, h, flip_y, do_reset,
                out_alpha, actual_out_w, actual_out_h, infer_ms, mean_a, fg_cov, run_err);
            bool fatal_error = false;
            {
                std::lock_guard<std::mutex> lock(mu);
                if (stop_requested) break;
                if (!ran) {
                    error_msg = run_err;
                    recurrent_reset_pending = true;
                    consecutive_infer_errors++;
                    if (consecutive_infer_errors >= 5) {
                        state = ABP_RVM_STATE_ERROR;
                        pending.valid = false;
                        completed.valid = false;
                        fatal_error = true;
                    }
                } else {
                    consecutive_infer_errors = 0;
                    if (gen == active_generation) {
                        completed.alpha_r8.swap(out_alpha);
                        completed.meta.frame_seq = seq;
                        completed.meta.media_pts_ms = pts;
                        completed.meta.generation = gen;
                        completed.meta.width = actual_out_w;
                        completed.meta.height = actual_out_h;
                        completed.meta.recurrent_reset = do_reset ? 1 : 0;
                        completed.meta.inference_ms = infer_ms;
                        completed.meta.mean_alpha = mean_a;
                        completed.meta.fg_coverage = fg_cov;
                        completed.valid = true;
                        completed_frames++;
                    }
                }
            }
#if defined(__ANDROID__)
            notify_wakeup(ensure_worker_env());
#endif
            if (fatal_error) break;
        }
#if defined(__ANDROID__)
        if (attached_jvm && jvm) jvm->DetachCurrentThread();
#endif
    }
};

struct AbpRvmEngine {
    std::unique_ptr<RvmEngineImpl> impl;
};

extern "C" {

ABP_RVM_API void abp_rvm_compute_fit_rect(
    int32_t src_w,
    int32_t src_h,
    int32_t dst_w,
    int32_t dst_h,
    AbpRvmFitRect* out_rect) {
    if (!out_rect) return;
    if (src_w <= 0 || src_h <= 0 || dst_w <= 0 || dst_h <= 0) {
        out_rect->x = 0;
        out_rect->y = 0;
        out_rect->w = std::max(0, dst_w);
        out_rect->h = std::max(0, dst_h);
        return;
    }
    const double src_aspect = static_cast<double>(src_w) / static_cast<double>(src_h);
    const double dst_aspect = static_cast<double>(dst_w) / static_cast<double>(dst_h);
    const double ratio = src_aspect / dst_aspect;

    // Keep full canvas for near-matching aspects (16:9, 16:10, 2:1 full-SBS, 2.39:1 scope).
    if (ratio >= 0.80 && ratio <= 1.35) {
        out_rect->x = 0;
        out_rect->y = 0;
        out_rect->w = dst_w;
        out_rect->h = dst_h;
        return;
    }
    if (ratio < 0.80) {
        // Portrait / square / 4:3 in a landscape model: preserve upright 1:1 proportions via pillarbox.
        int32_t fit_w = static_cast<int32_t>(std::lround(static_cast<double>(dst_h) * src_aspect));
        if (fit_w > 16) fit_w = (fit_w + 1) & ~1;
        fit_w = std::clamp(fit_w, std::min(16, dst_w), dst_w);
        out_rect->x = (dst_w - fit_w) / 2;
        out_rect->y = 0;
        out_rect->w = fit_w;
        out_rect->h = dst_h;
        return;
    }
    // Ultra-wide (> 1.35x model aspect, e.g. 32:9 SBS): letterbox vertically to avoid severe vertical stretch.
    int32_t fit_h = static_cast<int32_t>(std::lround(static_cast<double>(dst_w) / src_aspect));
    if (fit_h > 16) fit_h = (fit_h + 1) & ~1;
    fit_h = std::clamp(fit_h, std::min(16, dst_h), dst_h);
    out_rect->x = 0;
    out_rect->y = (dst_h - fit_h) / 2;
    out_rect->w = dst_w;
    out_rect->h = fit_h;
}

ABP_RVM_API void abp_rvm_pack_rgba_to_rgb_f32_fitted(
    const uint8_t* rgba,
    int32_t src_w,
    int32_t src_h,
    int32_t flip_y,
    int32_t dst_w,
    int32_t dst_h,
    int32_t nchw,
    const AbpRvmFitRect* fit,
    float* out_rgb) {
    if (!rgba || !out_rgb || src_w <= 0 || src_h <= 0 || dst_w <= 0 || dst_h <= 0) return;
    const int32_t fx0 = fit ? std::clamp(fit->x, 0, dst_w - 1) : 0;
    const int32_t fy0 = fit ? std::clamp(fit->y, 0, dst_h - 1) : 0;
    const int32_t fw = fit ? std::clamp(fit->w, 1, dst_w - fx0) : dst_w;
    const int32_t fh = fit ? std::clamp(fit->h, 1, dst_h - fy0) : dst_h;

    constexpr float kInv255 = 1.0f / 255.0f;
    const size_t plane = static_cast<size_t>(dst_w) * static_cast<size_t>(dst_h);
    const bool full_canvas = (fx0 == 0 && fy0 == 0 && fw == dst_w && fh == dst_h);
    if (!full_canvas) {
        std::memset(out_rgb, 0, plane * 3u * sizeof(float));
    }

    const bool same_size = (src_w == fw && src_h == fh);
    if (same_size) {
        for (int32_t y = 0; y < fh; ++y) {
            const int32_t sy = flip_y ? ((src_h - 1) - y) : y;
            const uint8_t* src_row = rgba + static_cast<size_t>(sy) * static_cast<size_t>(src_w) * 4u;
            const int32_t dy = fy0 + y;
            for (int32_t x = 0; x < fw; ++x) {
                const uint8_t* px = src_row + static_cast<size_t>(x) * 4u;
                const float r = static_cast<float>(px[0]) * kInv255;
                const float g = static_cast<float>(px[1]) * kInv255;
                const float b = static_cast<float>(px[2]) * kInv255;
                const size_t idx = static_cast<size_t>(dy) * static_cast<size_t>(dst_w) + static_cast<size_t>(fx0 + x);
                if (nchw) {
                    out_rgb[idx] = r;
                    out_rgb[plane + idx] = g;
                    out_rgb[2u * plane + idx] = b;
                } else {
                    float* dst = out_rgb + idx * 3u;
                    dst[0] = r;
                    dst[1] = g;
                    dst[2] = b;
                }
            }
        }
        return;
    }

    // Pixel-center aligned bilinear resampling eliminates blocky nearest-neighbor aliasing.
    const float scale_x = static_cast<float>(src_w) / static_cast<float>(fw);
    const float scale_y = static_cast<float>(src_h) / static_cast<float>(fh);
    const float max_sx = static_cast<float>(src_w - 1);
    const float max_sy = static_cast<float>(src_h - 1);

    for (int32_t y = 0; y < fh; ++y) {
        float fy = (static_cast<float>(y) + 0.5f) * scale_y - 0.5f;
        if (flip_y) fy = max_sy - fy;
        fy = std::clamp(fy, 0.0f, max_sy);
        const int32_t y0 = static_cast<int32_t>(std::floor(fy));
        const int32_t y1 = std::min(y0 + 1, src_h - 1);
        const float wy1 = fy - static_cast<float>(y0);
        const float wy0 = 1.0f - wy1;
        const uint8_t* row0 = rgba + static_cast<size_t>(y0) * static_cast<size_t>(src_w) * 4u;
        const uint8_t* row1 = rgba + static_cast<size_t>(y1) * static_cast<size_t>(src_w) * 4u;
        const int32_t dy = fy0 + y;

        for (int32_t x = 0; x < fw; ++x) {
            float fx = (static_cast<float>(x) + 0.5f) * scale_x - 0.5f;
            fx = std::clamp(fx, 0.0f, max_sx);
            const int32_t x0 = static_cast<int32_t>(std::floor(fx));
            const int32_t x1 = std::min(x0 + 1, src_w - 1);
            const float wx1 = fx - static_cast<float>(x0);
            const float wx0 = 1.0f - wx1;

            const uint8_t* p00 = row0 + static_cast<size_t>(x0) * 4u;
            const uint8_t* p10 = row0 + static_cast<size_t>(x1) * 4u;
            const uint8_t* p01 = row1 + static_cast<size_t>(x0) * 4u;
            const uint8_t* p11 = row1 + static_cast<size_t>(x1) * 4u;

            const float w00 = wx0 * wy0;
            const float w10 = wx1 * wy0;
            const float w01 = wx0 * wy1;
            const float w11 = wx1 * wy1;

            const float r = (p00[0] * w00 + p10[0] * w10 + p01[0] * w01 + p11[0] * w11) * kInv255;
            const float g = (p00[1] * w00 + p10[1] * w10 + p01[1] * w01 + p11[1] * w11) * kInv255;
            const float b = (p00[2] * w00 + p10[2] * w10 + p01[2] * w01 + p11[2] * w11) * kInv255;

            const size_t idx = static_cast<size_t>(dy) * static_cast<size_t>(dst_w) + static_cast<size_t>(fx0 + x);
            if (nchw) {
                out_rgb[idx] = r;
                out_rgb[plane + idx] = g;
                out_rgb[2u * plane + idx] = b;
            } else {
                float* dst = out_rgb + idx * 3u;
                dst[0] = r;
                dst[1] = g;
                dst[2] = b;
            }
        }
    }
}

ABP_RVM_API void abp_rvm_pack_rgba_to_rgb_f32(
    const uint8_t* rgba,
    int32_t src_w,
    int32_t src_h,
    int32_t flip_y,
    int32_t dst_w,
    int32_t dst_h,
    int32_t nchw,
    float* out_rgb) {
    AbpRvmFitRect full{0, 0, dst_w, dst_h};
    abp_rvm_pack_rgba_to_rgb_f32_fitted(rgba, src_w, src_h, flip_y, dst_w, dst_h, nchw, &full, out_rgb);
}

ABP_RVM_API void abp_rvm_crop_alpha_r8(
    const uint8_t* full_r8,
    int32_t full_w,
    int32_t full_h,
    const AbpRvmFitRect* fit,
    uint8_t* out_cropped_r8,
    float* out_mean_alpha,
    float* out_fg_coverage) {
    if (!full_r8 || !out_cropped_r8 || !fit || full_w <= 0 || full_h <= 0 || fit->w <= 0 || fit->h <= 0) {
        if (out_mean_alpha) *out_mean_alpha = 0.0f;
        if (out_fg_coverage) *out_fg_coverage = 0.0f;
        return;
    }
    const int32_t x0 = std::clamp(fit->x, 0, full_w - 1);
    const int32_t y0 = std::clamp(fit->y, 0, full_h - 1);
    const int32_t cw = std::clamp(fit->w, 1, full_w - x0);
    const int32_t ch = std::clamp(fit->h, 1, full_h - y0);
    double sum = 0.0;
    int64_t fg = 0;
    const int64_t total = static_cast<int64_t>(cw) * static_cast<int64_t>(ch);
    for (int32_t y = 0; y < ch; ++y) {
        const uint8_t* src_row = full_r8 + static_cast<size_t>(y0 + y) * static_cast<size_t>(full_w) + static_cast<size_t>(x0);
        uint8_t* dst_row = out_cropped_r8 + static_cast<size_t>(y) * static_cast<size_t>(cw);
        std::memcpy(dst_row, src_row, static_cast<size_t>(cw));
        for (int32_t x = 0; x < cw; ++x) {
            const uint8_t v = dst_row[x];
            sum += static_cast<double>(v) / 255.0;
            if (v >= 128u) fg++;
        }
    }
    if (out_mean_alpha) *out_mean_alpha = total > 0 ? static_cast<float>(sum / static_cast<double>(total)) : 0.0f;
    if (out_fg_coverage) *out_fg_coverage = total > 0 ? static_cast<float>(static_cast<double>(fg) / static_cast<double>(total)) : 0.0f;
}

ABP_RVM_API void abp_rvm_unpack_alpha_f32_to_r8(
    const float* alpha_f32,
    int32_t count,
    uint8_t* out_r8,
    float* out_mean_alpha,
    float* out_fg_coverage) {
    if (!alpha_f32 || !out_r8 || count <= 0) {
        if (out_mean_alpha) *out_mean_alpha = 0.0f;
        if (out_fg_coverage) *out_fg_coverage = 0.0f;
        return;
    }
    double sum = 0.0;
    int32_t fg = 0;
    for (int32_t i = 0; i < count; ++i) {
        float v = alpha_f32[i];
        if (!std::isfinite(v) || v < 0.0f) v = 0.0f;
        else if (v > 1.0f) v = 1.0f;
        const int q = static_cast<int>(std::lround(v * 255.0f));
        out_r8[i] = static_cast<uint8_t>(std::clamp(q, 0, 255));
        sum += static_cast<double>(v);
        if (v >= 0.5f) fg++;
    }
    if (out_mean_alpha) *out_mean_alpha = static_cast<float>(sum / static_cast<double>(count));
    if (out_fg_coverage) *out_fg_coverage = static_cast<float>(static_cast<double>(fg) / static_cast<double>(count));
}

ABP_RVM_API int32_t abp_rvm_classify_recurrent_slot(const char* tensor_name) {
    if (!tensor_name || !*tensor_name) return -1;
    const std::string lower = to_lower_ascii(tensor_name);
    for (int32_t slot = 1; slot <= 4; ++slot) {
        const char digit = static_cast<char>('0' + slot);
        const std::string p_in = std::string("r") + digit + "i";
        const std::string p_out = std::string("r") + digit + "o";
        const std::string p_rec = std::string("rec") + digit;
        if (lower.find(p_in) != std::string::npos ||
            lower.find(p_out) != std::string::npos ||
            lower.find(p_rec) != std::string::npos) {
            return slot - 1;
        }
        const std::string p_short = std::string("r") + digit;
        if (lower == p_short ||
            (lower.size() >= 3 && lower.compare(lower.size() - 2, 2, p_short) == 0 &&
             !std::isalnum(static_cast<unsigned char>(lower[lower.size() - 3])))) {
            return slot - 1;
        }
    }
    return -1;
}

ABP_RVM_API int32_t abp_rvm_is_corrupt_model_status(int32_t litert_status) {
    // Only confirmed model-content/schema corruption may quarantine an internal cache file.
    // Transient FileIO (500), MemoryAllocationFailure (2), RuntimeFailure (3), etc. MUST preserve cache.
    switch (litert_status) {
        case kLiteRtStatusErrorInvalidFlatbuffer:
        case kLiteRtStatusErrorInvalidGraphInvariant:
        case kLiteRtStatusErrorInvalidIrType:
        case kLiteRtStatusErrorMissingInputTensor:
            return 1;
        default:
            return 0;
    }
}

ABP_RVM_API int32_t abp_rvm_validate_signature_contract(
    int32_t num_inputs,
    int32_t accounted_inputs,
    int32_t recurrent_matched,
    int32_t src_batch,
    int32_t pha_batch,
    int32_t in_w,
    int32_t in_h,
    int32_t out_w,
    int32_t out_h) {
    if (num_inputs < 5 || accounted_inputs != num_inputs) return 0;
    if (recurrent_matched != 4) return 0;
    if (src_batch != 1 || pha_batch != 1) return 0;
    if (in_w <= 0 || in_h <= 0 || out_w <= 0 || out_h <= 0) return 0;
    if (out_w != in_w || out_h != in_h) return 0;
    return 1;
}

ABP_RVM_API int32_t abp_rvm_bind_signature_descs(
    const AbpRvmTensorDesc* inputs,
    int32_t num_inputs,
    const AbpRvmTensorDesc* outputs,
    int32_t num_outputs,
    AbpRvmBoundSignature* out_bound) {
    if (!inputs || !outputs || !out_bound || num_inputs < 5 || num_outputs < 5) return 0;
    std::memset(out_bound, 0, sizeof(*out_bound));
    out_bound->src_in_idx = -1;
    out_bound->downsample_in_idx = -1;
    out_bound->pha_out_idx = -1;
    for (int k = 0; k < 4; ++k) {
        out_bound->rec_in_idx[k] = -1;
        out_bound->rec_out_idx[k] = -1;
        out_bound->rec_can_swap[k] = 0;
    }

    auto same_desc_shape = [](const AbpRvmTensorDesc& a, const AbpRvmTensorDesc& b) -> bool {
        if (a.element_type <= 0 || a.element_type != b.element_type) return false;
        if (a.rank != b.rank || a.rank <= 0 || a.rank > 4) return false;
        for (int i = 0; i < a.rank; ++i) {
            if (a.dims[i] <= 0 || a.dims[i] != b.dims[i]) return false;
        }
        return true;
    };

    auto is_valid_downsample_desc = [](const AbpRvmTensorDesc& d, const std::string& lower) -> bool {
        if (lower.find("downsample") == std::string::npos && lower.find("ratio") == std::string::npos) {
            return false;
        }
        const bool fp32_ok = (d.element_type == 1 && d.packed_bytes == sizeof(float));
        const bool fp16_ok = (d.element_type == 2 && d.packed_bytes == sizeof(uint16_t));
        if (!fp32_ok && !fp16_ok) return false;
        if (d.rank == 0) return true;
        if (d.rank == 1 && d.dims[0] == 1) return true;
        return false;
    };

    int32_t rec_in_slots[4] = { -1, -1, -1, -1 };
    int32_t rec_out_slots[4] = { -1, -1, -1, -1 };
    std::vector<bool> is_named_rec_in(static_cast<size_t>(num_inputs), false);
    std::vector<bool> is_named_rec_out(static_cast<size_t>(num_outputs), false);
    int32_t src_batch = 0;
    int32_t pha_batch = 0;

    // 1. Classify input tensors strictly
    for (int32_t i = 0; i < num_inputs; ++i) {
        const auto& s = inputs[i];
        const std::string lower = to_lower_ascii(s.name);
        const int32_t rslot = abp_rvm_classify_recurrent_slot(s.name);
        if (rslot >= 0 && rslot < 4) {
            if (rec_in_slots[rslot] >= 0) return 0; // duplicate named recurrent input
            rec_in_slots[rslot] = i;
            is_named_rec_in[static_cast<size_t>(i)] = true;
            continue;
        }
        if (is_valid_downsample_desc(s, lower)) {
            if (out_bound->downsample_in_idx >= 0) return 0; // duplicate downsample input
            out_bound->downsample_in_idx = i;
            continue;
        }
        if (s.rank == 4 && (s.element_type == 1 || s.element_type == 2)) {
            const int32_t d1 = s.dims[1];
            const int32_t d2 = s.dims[2];
            const int32_t d3 = s.dims[3];
            const bool is_src_name = lower.find("src") != std::string::npos ||
                                     lower.find("image") != std::string::npos ||
                                     lower.find("input") != std::string::npos;
            if (out_bound->src_in_idx < 0 && (d3 == 3 || d1 == 3) && (is_src_name || i == 0)) {
                out_bound->src_in_idx = i;
                src_batch = s.dims[0];
                out_bound->in_nchw = (d1 == 3 && d3 != 3) ? 1 : 0;
                out_bound->in_h = out_bound->in_nchw ? d2 : d1;
                out_bound->in_w = out_bound->in_nchw ? d3 : d2;
            }
        }
    }
    if (out_bound->src_in_idx < 0) {
        int32_t match_count = 0;
        int32_t match_idx = -1;
        for (int32_t i = 0; i < num_inputs; ++i) {
            if (is_named_rec_in[static_cast<size_t>(i)] || i == out_bound->downsample_in_idx) continue;
            const auto& s = inputs[i];
            if (s.rank != 4 || (s.element_type != 1 && s.element_type != 2)) continue;
            if (s.dims[3] == 3 || s.dims[1] == 3) {
                match_count++;
                match_idx = i;
            }
        }
        if (match_count == 1 && match_idx >= 0) {
            const auto& s = inputs[match_idx];
            out_bound->src_in_idx = match_idx;
            src_batch = s.dims[0];
            out_bound->in_nchw = (s.dims[1] == 3 && s.dims[3] != 3) ? 1 : 0;
            out_bound->in_h = out_bound->in_nchw ? s.dims[2] : s.dims[1];
            out_bound->in_w = out_bound->in_nchw ? s.dims[3] : s.dims[2];
        }
    }

    // 2. Classify output tensors strictly
    for (int32_t i = 0; i < num_outputs; ++i) {
        const auto& s = outputs[i];
        const std::string lower = to_lower_ascii(s.name);
        const int32_t rslot = abp_rvm_classify_recurrent_slot(s.name);
        if (rslot >= 0 && rslot < 4) {
            if (rec_out_slots[rslot] >= 0) return 0; // duplicate named recurrent output
            rec_out_slots[rslot] = i;
            is_named_rec_out[static_cast<size_t>(i)] = true;
            continue;
        }
        if (s.rank == 4 && (s.element_type == 1 || s.element_type == 2)) {
            const int32_t d1 = s.dims[1];
            const int32_t d2 = s.dims[2];
            const int32_t d3 = s.dims[3];
            const bool is_pha_name = lower.find("pha") != std::string::npos ||
                                     lower.find("alpha") != std::string::npos ||
                                     lower.find("matte") != std::string::npos;
            if (out_bound->pha_out_idx < 0 && is_pha_name && (d3 == 1 || d1 == 1)) {
                out_bound->pha_out_idx = i;
                pha_batch = s.dims[0];
                const bool nchw = (d1 == 1 && d3 != 1);
                out_bound->out_h = nchw ? d2 : d1;
                out_bound->out_w = nchw ? d3 : d2;
            }
        }
    }
    if (out_bound->pha_out_idx < 0 && out_bound->src_in_idx >= 0) {
        int32_t match_count = 0;
        int32_t match_idx = -1;
        for (int32_t i = 0; i < num_outputs; ++i) {
            if (is_named_rec_out[static_cast<size_t>(i)]) continue;
            const auto& s = outputs[i];
            if (s.rank != 4 || (s.element_type != 1 && s.element_type != 2)) continue;
            const bool nchw = (s.dims[1] == 1 && s.dims[3] != 1);
            const bool is_1ch = (s.dims[3] == 1 || s.dims[1] == 1);
            const int32_t cand_h = nchw ? s.dims[2] : s.dims[1];
            const int32_t cand_w = nchw ? s.dims[3] : s.dims[2];
            if (is_1ch && cand_w == out_bound->in_w && cand_h == out_bound->in_h) {
                match_count++;
                match_idx = i;
            }
        }
        if (match_count == 1 && match_idx >= 0) {
            const auto& s = outputs[match_idx];
            out_bound->pha_out_idx = match_idx;
            pha_batch = s.dims[0];
            const bool nchw = (s.dims[1] == 1 && s.dims[3] != 1);
            out_bound->out_h = nchw ? s.dims[2] : s.dims[1];
            out_bound->out_w = nchw ? s.dims[3] : s.dims[2];
        }
    }

    if (out_bound->src_in_idx < 0 || out_bound->pha_out_idx < 0) return 0;

    auto can_swap = [&](int32_t ii, int32_t oi) -> int32_t {
        const auto& a = inputs[ii];
        const auto& b = outputs[oi];
        const bool ok =
            a.alloc_verified == 1 &&
            b.alloc_verified == 1 &&
            a.packed_bytes > 0 &&
            a.packed_bytes == b.packed_bytes &&
            a.alloc_bytes == a.packed_bytes &&
            b.alloc_bytes == b.packed_bytes &&
            a.buf_type > 0 &&
            a.buf_type == b.buf_type;
        return ok ? 1 : 0;
    };

    std::vector<bool> used_in(static_cast<size_t>(num_inputs), false);
    std::vector<bool> used_out(static_cast<size_t>(num_outputs), false);
    used_in[static_cast<size_t>(out_bound->src_in_idx)] = true;
    if (out_bound->downsample_in_idx >= 0) used_in[static_cast<size_t>(out_bound->downsample_in_idx)] = true;
    used_out[static_cast<size_t>(out_bound->pha_out_idx)] = true;

    // 3. Pair named recurrent states r1..r4 strictly by matching slot index
    int32_t rec_count = 0;
    for (int k = 0; k < 4; ++k) {
        if (rec_in_slots[k] >= 0 && rec_out_slots[k] >= 0) {
            const int32_t ii = rec_in_slots[k];
            const int32_t oi = rec_out_slots[k];
            if (!used_in[static_cast<size_t>(ii)] && !used_out[static_cast<size_t>(oi)] &&
                inputs[ii].rank == 4 && inputs[ii].dims[0] == 1 &&
                same_desc_shape(inputs[ii], outputs[oi])) {
                out_bound->rec_in_idx[rec_count] = ii;
                out_bound->rec_out_idx[rec_count] = oi;
                out_bound->rec_can_swap[rec_count] = can_swap(ii, oi);
                rec_count++;
                used_in[static_cast<size_t>(ii)] = true;
                used_out[static_cast<size_t>(oi)] = true;
            }
        }
    }

    // 4. Anonymous fallback ONLY for unnamed 4D recurrent tensors — NEVER cross-pair named slots!
    for (int32_t ii = 0; ii < num_inputs && rec_count < 4; ++ii) {
        if (used_in[static_cast<size_t>(ii)] || is_named_rec_in[static_cast<size_t>(ii)]) continue;
        if (inputs[ii].rank != 4 || inputs[ii].dims[0] != 1) continue;
        int32_t unique_oi = -1;
        int32_t matches = 0;
        for (int32_t oi = 0; oi < num_outputs; ++oi) {
            if (used_out[static_cast<size_t>(oi)] || is_named_rec_out[static_cast<size_t>(oi)]) continue;
            if (outputs[oi].rank != 4) continue;
            if (same_desc_shape(inputs[ii], outputs[oi])) {
                unique_oi = oi;
                matches++;
            }
        }
        if (matches == 1 && unique_oi >= 0) {
            out_bound->rec_in_idx[rec_count] = ii;
            out_bound->rec_out_idx[rec_count] = unique_oi;
            out_bound->rec_can_swap[rec_count] = can_swap(ii, unique_oi);
            rec_count++;
            used_in[static_cast<size_t>(ii)] = true;
            used_out[static_cast<size_t>(unique_oi)] = true;
        }
    }
    out_bound->rec_count = rec_count;

    int32_t accounted_inputs = 0;
    for (bool u : used_in) { if (u) accounted_inputs++; }
    return abp_rvm_validate_signature_contract(
        num_inputs,
        accounted_inputs,
        rec_count,
        src_batch,
        pha_batch,
        out_bound->in_w,
        out_bound->in_h,
        out_bound->out_w,
        out_bound->out_h);
}

ABP_RVM_API AbpRvmEngine* abp_rvm_create_async(
    const char* model_path,
    const char* runtime_lib_dir,
    const char* cache_dir,
    const char* cache_key,
    int32_t use_gpu,
    int32_t gpu_priority_low,
    int32_t cpu_threads) {
    auto* eng = new AbpRvmEngine();
    eng->impl.reset(new RvmEngineImpl());
    eng->impl->model_path = model_path ? model_path : "";
    eng->impl->runtime_lib_dir = runtime_lib_dir ? runtime_lib_dir : "";
    eng->impl->cache_dir = cache_dir ? cache_dir : "";
    eng->impl->cache_key = cache_key ? cache_key : "";
    eng->impl->want_gpu = use_gpu != 0;
    eng->impl->gpu_priority_low = gpu_priority_low != 0;
    eng->impl->cpu_threads = cpu_threads;
    eng->impl->start();
    return eng;
}

ABP_RVM_API void abp_rvm_destroy(AbpRvmEngine* engine) {
    if (!engine) return;
    if (engine->impl) engine->impl->stop();
    delete engine;
}

ABP_RVM_API int32_t abp_rvm_get_info(
    AbpRvmEngine* engine,
    AbpRvmEngineInfo* out_info,
    char* backend_buf,
    int32_t backend_cap,
    char* error_buf,
    int32_t error_cap) {
    if (!engine || !engine->impl) return ABP_RVM_STATE_SHUTDOWN;
    auto& impl = *engine->impl;
    std::lock_guard<std::mutex> lock(impl.mu);
    if (out_info) {
        out_info->state = impl.state;
        out_info->input_width = impl.in_w;
        out_info->input_height = impl.in_h;
        out_info->output_width = impl.out_w;
        out_info->output_height = impl.out_h;
        out_info->using_gpu = impl.using_gpu;
        out_info->recurrent_count = impl.recurrent_count;
        out_info->completed_frames = impl.completed_frames;
        out_info->init_ms = impl.init_ms;
    }
    copy_cstr(backend_buf, backend_cap, impl.backend_name);
    copy_cstr(error_buf, error_cap, impl.error_msg);
    return impl.state;
}

ABP_RVM_API int32_t abp_rvm_submit_rgba(
    AbpRvmEngine* engine,
    const uint8_t* rgba_bytes,
    int32_t width,
    int32_t height,
    int64_t frame_seq,
    int64_t media_pts_ms,
    int32_t generation,
    int32_t flip_y) {
    if (!engine || !engine->impl || !rgba_bytes || width <= 0 || height <= 0) return 0;
    const size_t bytes = static_cast<size_t>(width) * static_cast<size_t>(height) * 4u;
    auto& impl = *engine->impl;
    {
        std::lock_guard<std::mutex> lock(impl.mu);
        if (impl.stop_requested || impl.state != ABP_RVM_STATE_READY) return 0;
        impl.pending.rgba.resize(bytes);
        std::memcpy(impl.pending.rgba.data(), rgba_bytes, bytes);
        impl.pending.width = width;
        impl.pending.height = height;
        impl.pending.frame_seq = frame_seq;
        impl.pending.media_pts_ms = media_pts_ms;
        impl.pending.generation = generation;
        impl.pending.flip_y = flip_y != 0;
        impl.pending.valid = true;
    }
    impl.cv.notify_one();
    return 1;
}

ABP_RVM_API void abp_rvm_reset_recurrent(AbpRvmEngine* engine, int32_t new_generation) {
    if (!engine || !engine->impl) return;
    auto& impl = *engine->impl;
    std::lock_guard<std::mutex> lock(impl.mu);
    impl.recurrent_reset_pending = true;
    impl.active_generation = new_generation;
    impl.pending.valid = false;
    impl.completed.valid = false;
}

ABP_RVM_API int32_t abp_rvm_try_acquire_alpha_r8(
    AbpRvmEngine* engine,
    uint8_t* out_alpha_r8,
    int32_t out_capacity,
    AbpRvmResultMeta* out_meta) {
    if (!engine || !engine->impl || !out_alpha_r8 || out_capacity <= 0) return 0;
    auto& impl = *engine->impl;
    std::lock_guard<std::mutex> lock(impl.mu);
    if (!impl.completed.valid) return 0;
    const size_t need = impl.completed.alpha_r8.size();
    if (static_cast<size_t>(out_capacity) < need) return -1;
    std::memcpy(out_alpha_r8, impl.completed.alpha_r8.data(), need);
    if (out_meta) *out_meta = impl.completed.meta;
    impl.completed.valid = false;
    return 1;
}

} // extern "C"

#if defined(__ANDROID__)
namespace {

std::string jstring_to_utf8(JNIEnv* env, jstring s) {
    if (!env || !s) return {};
    const char* chars = env->GetStringUTFChars(s, nullptr);
    if (!chars) return {};
    std::string out(chars);
    env->ReleaseStringUTFChars(s, chars);
    return out;
}

} // namespace

extern "C" {

JNIEXPORT jlong JNICALL
Java_com_abplayer_xr_NativeRvmPipeline_nativeCreateAsync(
    JNIEnv* env, jclass,
    jstring model_path,
    jstring runtime_lib_dir,
    jstring cache_dir,
    jstring cache_key,
    jint use_gpu,
    jint gpu_priority_low,
    jint cpu_threads) {
    std::string m_path = jstring_to_utf8(env, model_path);
    std::string lib_dir = jstring_to_utf8(env, runtime_lib_dir);
    std::string c_dir = jstring_to_utf8(env, cache_dir);
    std::string c_key = jstring_to_utf8(env, cache_key);
    AbpRvmEngine* eng = abp_rvm_create_async(
        m_path.c_str(), lib_dir.c_str(), c_dir.c_str(), c_key.c_str(),
        static_cast<int32_t>(use_gpu),
        static_cast<int32_t>(gpu_priority_low),
        static_cast<int32_t>(cpu_threads));
    return reinterpret_cast<jlong>(eng);
}

JNIEXPORT void JNICALL
Java_com_abplayer_xr_NativeRvmPipeline_nativeSetWakeupCallback(
    JNIEnv* env, jclass, jlong handle, jobject callback) {
    if (handle == 0) return;
    reinterpret_cast<AbpRvmEngine*>(handle)->impl->set_wakeup_callback(env, callback);
}

JNIEXPORT void JNICALL
Java_com_abplayer_xr_NativeRvmPipeline_nativeDestroy(
    JNIEnv*, jclass, jlong handle) {
    if (handle == 0) return;
    abp_rvm_destroy(reinterpret_cast<AbpRvmEngine*>(handle));
}

JNIEXPORT jint JNICALL
Java_com_abplayer_xr_NativeRvmPipeline_nativeGetInfo(
    JNIEnv* env, jclass, jlong handle,
    jintArray out_ints, jfloatArray out_floats, jobjectArray out_strings) {
    if (handle == 0) return ABP_RVM_STATE_SHUTDOWN;
    AbpRvmEngineInfo info{};
    char backend[64]{};
    char err[256]{};
    int32_t st = abp_rvm_get_info(
        reinterpret_cast<AbpRvmEngine*>(handle), &info,
        backend, static_cast<int32_t>(sizeof(backend)),
        err, static_cast<int32_t>(sizeof(err)));
    if (out_ints && env->GetArrayLength(out_ints) >= 8) {
        jint vals[8] = {
            info.state, info.input_width, info.input_height,
            info.output_width, info.output_height,
            info.using_gpu, info.recurrent_count, info.completed_frames
        };
        env->SetIntArrayRegion(out_ints, 0, 8, vals);
    }
    if (out_floats && env->GetArrayLength(out_floats) >= 1) {
        jfloat fv[1] = { info.init_ms };
        env->SetFloatArrayRegion(out_floats, 0, 1, fv);
    }
    if (out_strings && env->GetArrayLength(out_strings) >= 2) {
        jstring jb = env->NewStringUTF(backend);
        jstring je = env->NewStringUTF(err);
        if (jb) { env->SetObjectArrayElement(out_strings, 0, jb); env->DeleteLocalRef(jb); }
        if (je) { env->SetObjectArrayElement(out_strings, 1, je); env->DeleteLocalRef(je); }
    }
    return static_cast<jint>(st);
}

JNIEXPORT jint JNICALL
Java_com_abplayer_xr_NativeRvmPipeline_nativeSubmitRgba(
    JNIEnv* env, jclass, jlong handle,
    jobject rgba_direct_buf, jint width, jint height,
    jlong frame_seq, jlong media_pts_ms, jint generation, jint flip_y) {
    if (handle == 0 || !rgba_direct_buf || width <= 0 || height <= 0) return 0;
    void* ptr = env->GetDirectBufferAddress(rgba_direct_buf);
    jlong cap = env->GetDirectBufferCapacity(rgba_direct_buf);
    const jlong need = static_cast<jlong>(width) * static_cast<jlong>(height) * 4LL;
    if (!ptr || cap < need) return 0;
    return static_cast<jint>(abp_rvm_submit_rgba(
        reinterpret_cast<AbpRvmEngine*>(handle),
        static_cast<const uint8_t*>(ptr),
        static_cast<int32_t>(width), static_cast<int32_t>(height),
        static_cast<int64_t>(frame_seq), static_cast<int64_t>(media_pts_ms),
        static_cast<int32_t>(generation), static_cast<int32_t>(flip_y)));
}

JNIEXPORT void JNICALL
Java_com_abplayer_xr_NativeRvmPipeline_nativeResetRecurrent(
    JNIEnv*, jclass, jlong handle, jint new_generation) {
    if (handle == 0) return;
    abp_rvm_reset_recurrent(reinterpret_cast<AbpRvmEngine*>(handle), static_cast<int32_t>(new_generation));
}

JNIEXPORT jint JNICALL
Java_com_abplayer_xr_NativeRvmPipeline_nativeTryAcquireAlpha(
    JNIEnv* env, jclass, jlong handle,
    jobject out_alpha_direct, jlongArray out_longs, jintArray out_ints, jfloatArray out_floats) {
    if (handle == 0 || !out_alpha_direct) return 0;
    void* ptr = env->GetDirectBufferAddress(out_alpha_direct);
    jlong cap = env->GetDirectBufferCapacity(out_alpha_direct);
    if (!ptr || cap <= 0 || cap > INT32_MAX) return 0;
    AbpRvmResultMeta meta{};
    int32_t rc = abp_rvm_try_acquire_alpha_r8(
        reinterpret_cast<AbpRvmEngine*>(handle),
        static_cast<uint8_t*>(ptr), static_cast<int32_t>(cap), &meta);
    if (rc <= 0) return static_cast<jint>(rc);
    if (out_longs && env->GetArrayLength(out_longs) >= 2) {
        jlong lv[2] = { meta.frame_seq, meta.media_pts_ms };
        env->SetLongArrayRegion(out_longs, 0, 2, lv);
    }
    if (out_ints && env->GetArrayLength(out_ints) >= 4) {
        jint iv[4] = { meta.generation, meta.width, meta.height, meta.recurrent_reset };
        env->SetIntArrayRegion(out_ints, 0, 4, iv);
    }
    if (out_floats && env->GetArrayLength(out_floats) >= 3) {
        jfloat fv[3] = { meta.inference_ms, meta.mean_alpha, meta.fg_coverage };
        env->SetFloatArrayRegion(out_floats, 0, 3, fv);
    }
    return 1;
}

} // extern "C"
#endif
