#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <thread>
#include <vector>

#include "DepthEngine.h"

#define REQUIRE(cond, msg) do { \
    if (!(cond)) { \
        fprintf(stderr, "FAIL: %s (line %d)\n", msg, __LINE__); \
        return 1; \
    } \
} while (0)

static std::vector<uint8_t> make_synthetic_scene(int w, int h, bool black_frame) {
    std::vector<uint8_t> rgba(static_cast<size_t>(w) * static_cast<size_t>(h) * 4u, 255);
    if (black_frame) {
        for (size_t i = 0; i < rgba.size(); i += 4) {
            rgba[i + 0] = 2; rgba[i + 1] = 2; rgba[i + 2] = 2; rgba[i + 3] = 255;
        }
        return rgba;
    }
    for (int y = 0; y < h; ++y) {
        for (int x = 0; x < w; ++x) {
            bool fg = (y >= h * 35 / 100 && y < h * 96 / 100 && x >= w * 36 / 100 && x < w * 64 / 100);
            uint8_t r = fg ? 218 : (y < h / 2 ? 115 : 90);
            uint8_t g = fg ? 140 : (y < h / 2 ? 178 : 115);
            uint8_t b = fg ? 115 : (y < h / 2 ? 250 : 64);
            size_t idx = (static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(x)) * 4u;
            rgba[idx + 0] = r; rgba[idx + 1] = g; rgba[idx + 2] = b; rgba[idx + 3] = 255;
        }
    }
    return rgba;
}

int main(int argc, char** argv) {
    if (argc < 3) {
        fprintf(stderr, "Usage: %s <abplayer_depth.dll> <StreamingAssets/Depth dir>\n", argv[0]);
        return 2;
    }
    std::string dll_path = argv[1];
    std::string depth_dir = argv[2];

    HMODULE mod = LoadLibraryA(dll_path.c_str());
    REQUIRE(mod != nullptr, "LoadLibraryA(abplayer_depth.dll) failed");

    auto resolve = [&](const char* name) -> void* { return reinterpret_cast<void*>(GetProcAddress(mod, name)); };
    auto p_create = reinterpret_cast<decltype(&abp_depth_create_async)>(resolve("abp_depth_create_async"));
    auto p_destroy = reinterpret_cast<decltype(&abp_depth_destroy)>(resolve("abp_depth_destroy"));
    auto p_info = reinterpret_cast<decltype(&abp_depth_get_info)>(resolve("abp_depth_get_info"));
    auto p_submit = reinterpret_cast<decltype(&abp_depth_submit_rgba)>(resolve("abp_depth_submit_rgba"));
    auto p_reset = reinterpret_cast<decltype(&abp_depth_reset_temporal)>(resolve("abp_depth_reset_temporal"));
    auto p_set_ac = reinterpret_cast<decltype(&abp_depth_set_adaptive_contrast)>(resolve("abp_depth_set_adaptive_contrast"));
    auto p_acquire = reinterpret_cast<decltype(&abp_depth_try_acquire_r16)>(resolve("abp_depth_try_acquire_r16"));
    auto p_acquire_fp16 = reinterpret_cast<decltype(&abp_depth_try_acquire_fp16)>(resolve("abp_depth_try_acquire_fp16"));
    auto p_selftest = reinterpret_cast<decltype(&abp_depth_run_selftest)>(resolve("abp_depth_run_selftest"));
    REQUIRE(p_create && p_destroy && p_info && p_submit && p_reset && p_set_ac && p_acquire && p_acquire_fp16 && p_selftest, "Missing DLL exports");

    std::string land_model = depth_dir + "\\zipdepth_192x320_wi8.tflite";
    std::string port_model = depth_dir + "\\zipdepth_320x192_wi8.tflite";

    // 1. Isolated self-test on both landscape and portrait WI8 models
    char summary[256]{};
    int st_land = p_selftest(land_model.c_str(), -1, 0, 0, "", "", "", 0, summary, sizeof(summary));
    printf("[SelfTest Landscape] %s\n", summary);
    REQUIRE(st_land == 1, "Landscape selftest failed");

    int st_port = p_selftest(port_model.c_str(), -1, 0, 0, "", "", "", 0, summary, sizeof(summary));
    printf("[SelfTest Portrait ] %s\n", summary);
    REQUIRE(st_port == 1, "Portrait selftest failed");

    // 2. Async background engine lifecycle, frame-seq alignment, dark-frame gate, seek reset
    AbpDepthEngine* eng = p_create(land_model.c_str(), "", "", "", 0, 0, 3);
    REQUIRE(eng != nullptr, "abp_depth_create_async returned null");

    AbpDepthEngineInfo info{};
    char backend[64]{}, err[256]{};
    int state = ABP_DEPTH_STATE_INITIALIZING;
    for (int i = 0; i < 400; ++i) {
        state = p_info(eng, &info, backend, sizeof(backend), err, sizeof(err));
        if (state != ABP_DEPTH_STATE_INITIALIZING) break;
        std::this_thread::sleep_for(std::chrono::milliseconds(15));
    }
    printf("[Async Engine] state=%d backend=%s in=%dx%d init=%.1fms err=%s\n",
           state, backend, info.input_width, info.input_height, info.init_ms, err);
    REQUIRE(state == ABP_DEPTH_STATE_READY, "Engine did not reach READY");
    REQUIRE(info.input_width == 320 && info.input_height == 192, "Unexpected landscape input dimensions");

    auto scene_rgba = make_synthetic_scene(320, 192, false);
    REQUIRE(p_submit(eng, scene_rgba.data(), 320, 192, /*seq=*/101, /*pts=*/3333, /*gen=*/1, /*flip_y=*/0) == 1,
            "submit scene frame failed");

    constexpr int pixels = 320 * 192;
    constexpr int guard = 32;
    constexpr uint16_t marker = 0xaba5;
    std::vector<uint16_t> guarded(pixels + guard * 2, marker);
    auto bounds_intact = [&]() {
        for (int i = 0; i < guard; ++i) {
            if (guarded[i] != marker || guarded[guard + pixels + i] != marker) return false;
        }
        return true;
    };
    std::vector<uint16_t> r16(pixels);
    AbpDepthResultMeta meta{};
    int got = 0;
    for (int i = 0; i < 400; ++i) {
        got = p_acquire(eng, guarded.data() + guard, pixels, &meta);
        if (got == 1) break;
        std::this_thread::sleep_for(std::chrono::milliseconds(15));
    }
    REQUIRE(got == 1, "Did not acquire completed depth frame 101");
    REQUIRE(bounds_intact(), "R16 output crossed the frame boundary");
    REQUIRE(meta.frame_seq == 101 && meta.media_pts_ms == 3333 && meta.generation == 1, "Frame metadata mismatch");
    REQUIRE(meta.confidence > 0.35f, "Expected high confidence on synthetic scene");
    printf("[Frame 101] ms=%.1f range=[%.3f,%.3f] conf=%.2f cut=%d\n",
           meta.inference_ms, meta.raw_min, meta.raw_max, meta.confidence, meta.scene_cut);

    // 3. Dark-frame confidence gate: solid near-black frame must collapse cleanly to neutral ~0.5 (32768)
    auto black_rgba = make_synthetic_scene(320, 192, true);
    p_reset(eng, 2);
    REQUIRE(p_submit(eng, black_rgba.data(), 320, 192, /*seq=*/102, /*pts=*/3400, /*gen=*/2, /*flip_y=*/0) == 1,
            "submit black frame failed");
    got = 0;
    for (int i = 0; i < 400; ++i) {
        got = p_acquire(eng, r16.data(), static_cast<int32_t>(r16.size()), &meta);
        if (got == 1) break;
        std::this_thread::sleep_for(std::chrono::milliseconds(15));
    }
    REQUIRE(got == 1 && meta.frame_seq == 102 && meta.generation == 2, "Did not acquire black frame 102");
    float max_dev = 0.0f;
    for (uint16_t q : r16) {
        float dev = std::fabs(q / 65535.0f - 0.5f);
        if (dev > max_dev) max_dev = dev;
    }
    printf("[Black Frame 102] conf=%.3f max_dev_from_0.5=%.4f\n", meta.confidence, max_dev);
    REQUIRE(meta.confidence < 0.05f && max_dev < 0.03f, "Black frame did not collapse to neutral 0.5");

    // 4. Unity bottom-up flip_y=1 parity test + negative/undersized buffer guard
    std::vector<uint8_t> flipped_rgba(scene_rgba.size());
    for (int y = 0; y < 192; ++y) {
        std::memcpy(
            flipped_rgba.data() + static_cast<size_t>(191 - y) * 320u * 4u,
            scene_rgba.data() + static_cast<size_t>(y) * 320u * 4u,
            320u * 4u);
    }
    p_reset(eng, 3);
    REQUIRE(p_submit(eng, flipped_rgba.data(), 320, 192, /*seq=*/103, /*pts=*/3500, /*gen=*/3, /*flip_y=*/1) == 1,
            "submit flip_y=1 scene frame failed");
    got = 0;
    for (int i = 0; i < 400; ++i) {
        // First exercise negative & undersized buffer rejection without consuming the completed frame.
        int neg = p_acquire(eng, r16.data(), -1, &meta);
        if (neg == -1) {
            REQUIRE(p_acquire(eng, r16.data(), 16, &meta) == -1, "undersized out_cap_elements should return -1");
            got = p_acquire(eng, r16.data(), static_cast<int32_t>(r16.size()), &meta);
            break;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(15));
    }
    REQUIRE(got == 1 && meta.frame_seq == 103 && meta.generation == 3, "Did not acquire flip_y=1 frame 103");
    // Because flip_y=1 flipped output back to Unity bottom-up, row 0..48 (bottom) holds near foreground,
    // while top rows (144..191) hold far sky.
    double bot_fg = 0.0, top_sky = 0.0;
    int bot_n = 0, top_n = 0;
    for (int y = 0; y < 192; ++y) {
        for (int x = 0; x < 320; ++x) {
            float v = r16[static_cast<size_t>(y) * 320u + static_cast<size_t>(x)] / 65535.0f;
            if (y >= 15 && y < 85 && x >= 134 && x < 186) { bot_fg += v; bot_n++; }
            if (y >= 144 && x < 96) { top_sky += v; top_n++; }
        }
    }
    double bot_mean = bot_fg / bot_n, top_mean = top_sky / top_n;
    printf("[FlipY Frame 103] unity_bottom_fg=%.3f unity_top_sky=%.3f\n", bot_mean, top_mean);
    REQUIRE(bot_mean > top_mean + 0.15, "flip_y=1 output orientation mismatch");

    // 5. FP16 acquire check (verifies IEEE-754 binary16 encoding for Android GL_R16F upload)
    p_reset(eng, 4);
    REQUIRE(p_submit(eng, scene_rgba.data(), 320, 192, /*seq=*/104, /*pts=*/3600, /*gen=*/4, /*flip_y=*/0) == 1,
            "submit fp16 scene frame failed");
    guarded.assign(pixels + guard * 2, marker);
    uint16_t* fp16 = guarded.data() + guard;
    got = 0;
    for (int i = 0; i < 400; ++i) {
        if (p_acquire_fp16(eng, fp16, pixels - 1, &meta) == -1) {
            for (uint16_t v : guarded) REQUIRE(v == marker, "Short FP16 output was modified");
            got = p_acquire_fp16(eng, fp16, pixels, &meta);
            break;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(15));
    }
    REQUIRE(got == 1 && meta.frame_seq == 104 && meta.generation == 4, "Did not acquire fp16 frame 104");
    REQUIRE(bounds_intact(), "FP16 output crossed the frame boundary");
    auto fp16_to_float = [](uint16_t h) -> float {
        uint32_t sign = (static_cast<uint32_t>(h & 0x8000u)) << 16;
        uint32_t exp = (h >> 10) & 0x1Fu;
        uint32_t mant = h & 0x03FFu;
        if (exp == 0) return 0.0f;
        uint32_t fbits = sign | ((exp + 112u) << 23) | (mant << 13);
        float out = 0.0f;
        std::memcpy(&out, &fbits, sizeof(out));
        return out;
    };
    double fp16_fg = 0.0, fp16_sky = 0.0;
    int fp16_fg_n = 0, fp16_sky_n = 0;
    for (int y = 0; y < 192; ++y) {
        for (int x = 0; x < 320; ++x) {
            uint16_t h = fp16[static_cast<size_t>(y) * 320u + static_cast<size_t>(x)];
            REQUIRE((h & 0x8000u) == 0 && h <= 0x3C00u, "fp16 depth value out of [0.0, 1.0] range");
            float v = fp16_to_float(h);
            if (y < 48 && x < 96) { fp16_sky += v; fp16_sky_n++; }
            if (y >= 106 && y < 172 && x >= 134 && x < 186) { fp16_fg += v; fp16_fg_n++; }
        }
    }
    double fp16_fg_mean = fp16_fg / fp16_fg_n, fp16_sky_mean = fp16_sky / fp16_sky_n;
    printf("[FP16 Frame 104] top_sky=%.3f bot_fg=%.3f\n", fp16_sky_mean, fp16_fg_mean);
    REQUIRE(fp16_fg_mean > fp16_sky_mean + 0.15, "fp16 upright depth ordering mismatch");

    // 6. Adaptive contrast monotonicity check: higher adaptive contrast increases fg-sky separation
    auto measure_spread = [&](float ac, int32_t gen, int64_t seq) -> double {
        p_set_ac(eng, ac);
        p_reset(eng, gen);
        if (p_submit(eng, scene_rgba.data(), 320, 192, seq, 3700 + gen * 100, gen, 0) != 1) return -1.0;
        int g = 0;
        for (int i = 0; i < 400; ++i) {
            g = p_acquire(eng, r16.data(), static_cast<int32_t>(r16.size()), &meta);
            if (g == 1) break;
            std::this_thread::sleep_for(std::chrono::milliseconds(15));
        }
        if (g != 1 || meta.frame_seq != seq) return -1.0;
        double fg_s = 0.0, sky_s = 0.0;
        int fg_c = 0, sky_c = 0;
        for (int y = 0; y < 192; ++y) {
            for (int x = 0; x < 320; ++x) {
                float v = r16[static_cast<size_t>(y) * 320u + static_cast<size_t>(x)] / 65535.0f;
                if (y < 48 && x < 96) { sky_s += v; sky_c++; }
                if (y >= 106 && y < 172 && x >= 134 && x < 186) { fg_s += v; fg_c++; }
            }
        }
        return (fg_s / fg_c) - (sky_s / sky_c);
    };
    double spread_low = measure_spread(0.0f, 5, 105);
    double spread_mid = measure_spread(0.5f, 6, 106);
    double spread_high = measure_spread(1.0f, 7, 107);
    printf("[AdaptiveContrast] spread low=%.4f mid=%.4f high=%.4f\n", spread_low, spread_mid, spread_high);
    REQUIRE(spread_low > 0.10 && spread_mid > spread_low + 0.03 && spread_high > spread_mid + 0.03,
            "Adaptive contrast spread must be strictly monotonic (low < mid < high)");
    p_set_ac(eng, 0.5f);

    // 7. Stale generation submission must be rejected cleanly
    REQUIRE(p_submit(eng, scene_rgba.data(), 320, 192, /*seq=*/99, /*pts=*/1000, /*gen=*/1, /*flip_y=*/0) == 0,
            "Stale generation submission should be rejected");

    // 6. Clean idle shutdown
    p_destroy(eng);

    // 7. Non-blocking destroy during async initialization (must return quickly without stalling XR thread)
    auto t0 = std::chrono::steady_clock::now();
    AbpDepthEngine* quick = p_create(land_model.c_str(), "", "", "", 0, 0, 3);
    REQUIRE(quick != nullptr, "quick create returned null");
    p_destroy(quick);
    auto dt_ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t0).count();
    printf("[NonBlocking Destroy During Init] elapsed=%lldms\n", static_cast<long long>(dt_ms));
    REQUIRE(dt_ms < 100, "abp_depth_destroy stalled during async initialization");
    // Give detached test worker a moment to wind down cleanly before process exit.
    std::this_thread::sleep_for(std::chrono::milliseconds(80));
    printf("ALL DEPTH ENGINE NATIVE TESTS PASSED!\n");
    return 0;
}
