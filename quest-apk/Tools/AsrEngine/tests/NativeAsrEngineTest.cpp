#include "NativeAsrEngine.h"

#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <thread>
#include <vector>

#define REQUIRE(cond, msg) do { \
    if (!(cond)) { \
        std::fprintf(stderr, "FAIL [%s:%d]: %s\n", __FILE__, __LINE__, (msg)); \
        return 1; \
    } \
} while (0)

static void append_tone(std::vector<int16_t>& buf, int duration_ms, double amplitude) {
    const int samples = (16000 * duration_ms) / 1000;
    for (int i = 0; i < samples; ++i) {
        double t = static_cast<double>(i) / 16000.0;
        double s = amplitude * std::sin(2.0 * 3.141592653589793 * 440.0 * t);
        int v = static_cast<int>(s * 32767.0);
        if (v > 32767) v = 32767;
        if (v < -32768) v = -32768;
        buf.push_back(static_cast<int16_t>(v));
    }
}

static void append_silence(std::vector<int16_t>& buf, int duration_ms) {
    const int samples = (16000 * duration_ms) / 1000;
    buf.insert(buf.end(), static_cast<size_t>(samples), 0);
}

struct EmittedUtt {
    int64_t start_ms;
    int64_t end_ms;
    int32_t samples;
};

int main() {
    // 1. Two clean speech utterances separated by 700ms silence.
    std::vector<int16_t> pcm;
    append_silence(pcm, 400);
    append_tone(pcm, 900, 0.25);
    append_silence(pcm, 700);
    append_tone(pcm, 1100, 0.30);
    append_silence(pcm, 600);

    AbpAsrVadSegment segs[16];
    int32_t count = abp_asr_segment_pcm16(pcm.data(), static_cast<int32_t>(pcm.size()), 10000, 1, segs, 16);
    REQUIRE(count == 2, "expected 2 VAD segments");
    REQUIRE(segs[0].start_ms >= 10000 && segs[0].end_ms > segs[0].start_ms, "first segment bounds invalid");
    REQUIRE(segs[1].start_ms >= segs[0].end_ms - 300 && segs[1].end_ms > segs[1].start_ms, "second segment bounds invalid");

    // 2. Regression for P1-01: 13s continuous speech fed in incremental 3s chunks MUST NOT lose speech across chunks!
    std::vector<int16_t> long_pcm;
    append_tone(long_pcm, 8500, 0.25);
    append_tone(long_pcm, 200, 0.03); // natural energy dip inside tail 25% window
    append_tone(long_pcm, 4500, 0.25);
    append_silence(long_pcm, 600);

    AbpAsrStreamingVad* vad = abp_asr_vad_create();
    REQUIRE(vad != nullptr, "streaming vad allocation failed");
    std::vector<EmittedUtt> streamed;
    const int32_t chunk_samples = 16000 * 3; // 3s streaming chunks (shorter than 10s utterance!)
    int32_t pos = 0;
    while (pos < static_cast<int32_t>(long_pcm.size())) {
        const int32_t n = std::min(chunk_samples, static_cast<int32_t>(long_pcm.size()) - pos);
        const int64_t chunk_ms = static_cast<int64_t>(pos) * 1000 / 16000;
        const int32_t is_last = (pos + n >= static_cast<int32_t>(long_pcm.size())) ? 1 : 0;
        abp_asr_vad_push_pcm16(
            vad, long_pcm.data() + pos, n, chunk_ms, is_last,
            [](int64_t s, int64_t e, const int16_t*, int32_t cnt, void* ud) {
                static_cast<std::vector<EmittedUtt>*>(ud)->push_back(EmittedUtt{s, e, cnt});
            },
            &streamed);
        pos += n;
    }
    abp_asr_vad_destroy(vad);

    REQUIRE(streamed.size() >= 2, "13s chunked streaming speech must produce >= 2 utterances without dropping audio");
    REQUIRE(streamed[0].start_ms <= 200, "first streamed utterance must preserve start of speech");
    REQUIRE((streamed[0].end_ms - streamed[0].start_ms) <= 10200, "first split segment exceeded 10s cap");
    int64_t total_covered_ms = 0;
    for (const auto& u : streamed) total_covered_ms += (u.end_ms - u.start_ms);
    REQUIRE(total_covered_ms >= 12000, "chunked streaming VAD lost speech duration");

    // 3. Regression for P0-02: concurrent create / set_fence / recognize / destroy stress (zero UAF!).
    for (int iter = 0; iter < 16; ++iter) {
        int64_t h = abp_asr_create(ABP_ASR_ENGINE_SENSEVOICE, "/nonexistent/model", "zh", 8);
        REQUIRE(h > 0, "handle creation failed");
        char status[64];
        abp_asr_copy_backend_status(h, status, sizeof(status));
        REQUIRE(std::strcmp(status, "model_files_missing") == 0, "expected model_files_missing status");

        std::atomic<bool> go{false};
        std::thread t1([&]() {
            while (!go.load()) {}
            char lang[32];
            char text[256];
            abp_asr_set_fence(h, 42);
            abp_asr_recognize(h, pcm.data(), static_cast<int32_t>(pcm.size()), 41, lang, sizeof(lang), text, sizeof(text));
        });
        std::thread t2([&]() {
            while (!go.load()) {}
            abp_asr_destroy(h);
        });
        go.store(true);
        t1.join();
        t2.join();
        // Calling destroy / set_fence / recognize on retired handle must be safe no-op / cancelled.
        abp_asr_destroy(h);
        abp_asr_set_fence(h, 99);
        char lang[16];
        char text[64];
        int32_t rc = abp_asr_recognize(h, pcm.data(), static_cast<int32_t>(pcm.size()), 99, lang, sizeof(lang), text, sizeof(text));
        REQUIRE(rc == ABP_ASR_ERR_CANCELLED, "destroyed handle must return ABP_ASR_ERR_CANCELLED");
    }

    // 4. Stale fence, missing model error codes, and engine-ready reporting.
    int64_t eng = abp_asr_create(ABP_ASR_ENGINE_MOONSHINE, "/nonexistent/moonshine", "en", 2);
    REQUIRE(eng > 0, "moonshine handle creation failed");
    REQUIRE(abp_asr_is_engine_ready(eng) == 0, "missing model engine must never report ready");
    REQUIRE(abp_asr_is_engine_ready(0) == 0, "null handle must never report ready");
    char lang[32];
    char text[256];
    abp_asr_set_fence(eng, 42);
    int32_t cancelled_rc = abp_asr_recognize(eng, pcm.data(), static_cast<int32_t>(pcm.size()), 41, lang, sizeof(lang), text, sizeof(text));
    REQUIRE(cancelled_rc == ABP_ASR_ERR_CANCELLED, "stale fence must return ABP_ASR_ERR_CANCELLED");
    int32_t missing_rc = abp_asr_recognize(eng, pcm.data(), static_cast<int32_t>(pcm.size()), 42, lang, sizeof(lang), text, sizeof(text));
    REQUIRE(missing_rc == ABP_ASR_ERR_MODEL_INVALID, "missing model files must return ABP_ASR_ERR_MODEL_INVALID");
    abp_asr_destroy(eng);
    REQUIRE(abp_asr_is_engine_ready(eng) == 0, "destroyed handle must never report ready");

    std::printf("NativeAsrEngineTest: ALL PASSED (batch=%d, streamed=%zu, coveredMs=%lld)\n",
        count, streamed.size(), static_cast<long long>(total_covered_ms));
    return 0;
}
