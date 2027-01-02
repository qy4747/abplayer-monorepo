#include "RvmEngine.h"

#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <thread>
#include <vector>

#define CHECK(cond)                                                                         \
    do {                                                                                    \
        if (!(cond)) {                                                                      \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);            \
            return 1;                                                                       \
        }                                                                                   \
    } while (0)

int main() {
    // 1. Recurrent tensor slot classification
    CHECK(abp_rvm_classify_recurrent_slot("serving_default_r1i:0") == 0);
    CHECK(abp_rvm_classify_recurrent_slot("StatefulPartitionedCall:r2o") == 1);
    CHECK(abp_rvm_classify_recurrent_slot("r3i") == 2);
    CHECK(abp_rvm_classify_recurrent_slot("rec4_out") == 3);
    CHECK(abp_rvm_classify_recurrent_slot("r1") == 0);
    CHECK(abp_rvm_classify_recurrent_slot("src") == -1);
    CHECK(abp_rvm_classify_recurrent_slot("pha") == -1);
    CHECK(abp_rvm_classify_recurrent_slot("downsample_ratio") == -1);

    // 2. RGBA -> NHWC & NCHW float32 packing + flipY
    const uint8_t rgba[2 * 2 * 4] = {
        255,   0,   0, 255,    0, 255,   0, 255,
          0,   0, 255, 255,  128, 128, 128, 255
    };
    float nhwc[2 * 2 * 3]{};
    abp_rvm_pack_rgba_to_rgb_f32(rgba, 2, 2, 0, 2, 2, 0, nhwc);
    CHECK(std::fabs(nhwc[0] - 1.0f) < 1e-4f);
    CHECK(std::fabs(nhwc[4] - 1.0f) < 1e-4f);
    CHECK(std::fabs(nhwc[8] - 1.0f) < 1e-4f);

    float nchw_flip[2 * 2 * 3]{};
    abp_rvm_pack_rgba_to_rgb_f32(rgba, 2, 2, 1, 2, 2, 1, nchw_flip);
    // With flip_y=1, row 0 in output is row 1 of source: (0,0,255) and (128,128,128)
    CHECK(std::fabs(nchw_flip[0] - 0.0f) < 1e-4f);       // R(0,0)
    CHECK(std::fabs(nchw_flip[8] - 1.0f) < 1e-4f);       // B(0,0)
    CHECK(std::fabs(nchw_flip[2] - 1.0f) < 1e-4f);       // R(1,0) came from old row 0

    // 2b. Bilinear downscale smoothness + aspect-preserving portrait pillarbox & alpha crop
    {
        // 2x1 black-to-white ramp upsampled to 4x1 must interpolate smoothly (not blocky nearest-neighbor)
        const uint8_t ramp[2 * 1 * 4] = { 0, 0, 0, 255,  255, 255, 255, 255 };
        float up[4 * 1 * 3]{};
        abp_rvm_pack_rgba_to_rgb_f32(ramp, 2, 1, 0, 4, 1, 0, up);
        CHECK(up[0] < 0.05f);
        CHECK(up[3] > 0.15f && up[3] < 0.40f);
        CHECK(up[6] > 0.60f && up[6] < 0.85f);
        CHECK(up[9] > 0.95f);

        // Aspect fit geometry on static 512x288 landscape RVM tensor
        AbpRvmFitRect fit{};
        abp_rvm_compute_fit_rect(512, 288, 512, 288, &fit); // 16:9 -> full canvas
        CHECK(fit.x == 0 && fit.y == 0 && fit.w == 512 && fit.h == 288);

        abp_rvm_compute_fit_rect(288, 512, 512, 288, &fit); // 9:16 portrait -> centered 162x288 pillarbox
        CHECK(fit.y == 0 && fit.h == 288 && fit.w == 162 && fit.x == 175);

        abp_rvm_compute_fit_rect(512, 512, 512, 288, &fit); // 1:1 square -> centered 288x288 pillarbox
        CHECK(fit.y == 0 && fit.h == 288 && fit.w == 288 && fit.x == 112);

        abp_rvm_compute_fit_rect(3840, 1080, 512, 288, &fit); // 32:9 ultra-wide -> centered 512x144 letterbox
        CHECK(fit.x == 0 && fit.w == 512 && fit.h == 144 && fit.y == 72);

        // Pillarbox pack leaves black margins outside fit rect and fills active interior
        std::vector<uint8_t> white_portrait(4 * 8 * 4, 255u);
        AbpRvmFitRect pfit{3, 0, 2, 4};
        std::vector<float> canvas(8 * 4 * 3, 0.5f);
        abp_rvm_pack_rgba_to_rgb_f32_fitted(white_portrait.data(), 4, 8, 0, 8, 4, 0, &pfit, canvas.data());
        CHECK(std::fabs(canvas[0]) < 1e-4f);                // left black sidebar (x=0)
        CHECK(std::fabs(canvas[(3) * 3] - 1.0f) < 1e-4f);   // active interior (x=3)
        CHECK(std::fabs(canvas[(5) * 3]) < 1e-4f);          // right black sidebar (x=5)

        // Alpha crop extracts active pillarbox and computes foreground stats solely on active area
        std::vector<uint8_t> full_alpha(8 * 4, 0u);
        for (int y = 0; y < 4; ++y) {
            full_alpha[y * 8 + 3] = 255u;
            full_alpha[y * 8 + 4] = 255u;
        }
        std::vector<uint8_t> cropped(2 * 4, 0u);
        float c_mean = 0.0f, c_cov = 0.0f;
        abp_rvm_crop_alpha_r8(full_alpha.data(), 8, 4, &pfit, cropped.data(), &c_mean, &c_cov);
        CHECK(cropped[0] == 255u && cropped[7] == 255u);
        CHECK(std::fabs(c_mean - 1.0f) < 1e-4f);
        CHECK(std::fabs(c_cov - 1.0f) < 1e-4f);
    }

    // 3. Alpha f32 -> R8 quantization, clamping, NaN safety
    const float alpha_in[5] = { -0.5f, 0.0f, 0.5f, 1.4f, NAN };
    uint8_t r8[5]{};
    float mean_a = 0.0f, fg_cov = 0.0f;
    abp_rvm_unpack_alpha_f32_to_r8(alpha_in, 5, r8, &mean_a, &fg_cov);
    CHECK(r8[0] == 0u);
    CHECK(r8[1] == 0u);
    CHECK(r8[2] == 128u);
    CHECK(r8[3] == 255u);
    CHECK(r8[4] == 0u);
    CHECK(std::fabs(mean_a - 0.30f) < 1e-3f);
    CHECK(std::fabs(fg_cov - 0.40f) < 1e-3f);

    // 4. Strict signature contract validation (requires all 4 recurrent pairs, batch=1, matching dims, all inputs bound)
    CHECK(abp_rvm_validate_signature_contract(5, 5, 4, 1, 1, 512, 288, 512, 288) == 1);
    CHECK(abp_rvm_validate_signature_contract(6, 6, 4, 1, 1, 512, 288, 512, 288) == 1);
    // Reject incomplete recurrent states (< 4)
    CHECK(abp_rvm_validate_signature_contract(5, 5, 3, 1, 1, 512, 288, 512, 288) == 0);
    // Reject unbound dangling input
    CHECK(abp_rvm_validate_signature_contract(6, 5, 4, 1, 1, 512, 288, 512, 288) == 0);
    // Reject non-unit batch
    CHECK(abp_rvm_validate_signature_contract(5, 5, 4, 2, 1, 512, 288, 512, 288) == 0);
    // Reject mismatched src vs pha output dimensions
    CHECK(abp_rvm_validate_signature_contract(5, 5, 4, 1, 1, 512, 288, 256, 144) == 0);

    // 4b. Full tensor-descriptor signature binding regression tests (Codex Round 2 counterexamples)
    auto make_4d = [](const char* name, int32_t et, int32_t d1, int32_t d2, int32_t d3,
                      uint64_t bytes, int32_t alloc_ver, int32_t buf_type) {
        AbpRvmTensorDesc d{};
        d.name = name;
        d.element_type = et;
        d.rank = 4;
        d.dims[0] = 1; d.dims[1] = d1; d.dims[2] = d2; d.dims[3] = d3;
        d.packed_bytes = bytes;
        d.alloc_bytes = alloc_ver ? bytes : 0;
        d.alloc_verified = alloc_ver;
        d.buf_type = buf_type;
        return d;
    };
    const AbpRvmTensorDesc std_in[5] = {
        make_4d("src", 1, 288, 512, 3, 288 * 512 * 3 * 4, 1, 1),
        make_4d("r1i", 1, 144, 256, 16, 144 * 256 * 16 * 4, 1, 1),
        make_4d("r2i", 1, 72, 128, 20, 72 * 128 * 20 * 4, 1, 1),
        make_4d("r3i", 1, 36, 64, 40, 36 * 64 * 40 * 4, 1, 1),
        make_4d("r4i", 1, 18, 32, 64, 18 * 32 * 64 * 4, 1, 1),
    };
    const AbpRvmTensorDesc std_out[5] = {
        make_4d("pha", 1, 288, 512, 1, 288 * 512 * 4, 1, 1),
        make_4d("r1o", 1, 144, 256, 16, 144 * 256 * 16 * 4, 1, 1),
        make_4d("r2o", 1, 72, 128, 20, 72 * 128 * 20 * 4, 1, 1),
        make_4d("r3o", 1, 36, 64, 40, 36 * 64 * 40 * 4, 1, 1),
        make_4d("r4o", 1, 18, 32, 64, 18 * 32 * 64 * 4, 1, 1),
    };
    AbpRvmBoundSignature bound{};
    CHECK(abp_rvm_bind_signature_descs(std_in, 5, std_out, 5, &bound) == 1);
    CHECK(bound.rec_count == 4 && bound.rec_can_swap[0] == 1 && bound.rec_can_swap[3] == 1);

    // Counterexample A: missing r4o must be rejected
    CHECK(abp_rvm_bind_signature_descs(std_in, 5, std_out, 4, &bound) == 0);

    // Counterexample B: swapped r3o / r4o names with matching shapes must NOT cross-pair!
    AbpRvmTensorDesc swapped_out[5] = {
        make_4d("pha", 1, 288, 512, 1, 288 * 512 * 4, 1, 1),
        make_4d("r1o", 1, 144, 256, 16, 144 * 256 * 16 * 4, 1, 1),
        make_4d("r2o", 1, 72, 128, 20, 72 * 128 * 20 * 4, 1, 1),
        make_4d("r4o", 1, 36, 64, 40, 36 * 64 * 40 * 4, 1, 1), // named r4o, shape of r3i
        make_4d("r3o", 1, 18, 32, 64, 18 * 32 * 64 * 4, 1, 1), // named r3o, shape of r4i
    };
    CHECK(abp_rvm_bind_signature_descs(std_in, 5, swapped_out, 5, &bound) == 0);

    // Counterexample C: unknown bool scalar "training" must NOT impersonate downsample_ratio!
    AbpRvmTensorDesc bad_scalar_in[6] = { std_in[0], std_in[1], std_in[2], std_in[3], std_in[4], {} };
    bad_scalar_in[5].name = "training";
    bad_scalar_in[5].element_type = 0; // bool / non-float
    bad_scalar_in[5].rank = 0;
    bad_scalar_in[5].packed_bytes = 1;
    CHECK(abp_rvm_bind_signature_descs(bad_scalar_in, 6, std_out, 5, &bound) == 0);

    // Valid float32 downsample_ratio IS accepted
    AbpRvmTensorDesc good_ds_in[6] = { std_in[0], std_in[1], std_in[2], std_in[3], std_in[4], {} };
    good_ds_in[5].name = "downsample_ratio";
    good_ds_in[5].element_type = 1;
    good_ds_in[5].rank = 1;
    good_ds_in[5].dims[0] = 1;
    good_ds_in[5].packed_bytes = 4;
    CHECK(abp_rvm_bind_signature_descs(good_ds_in, 6, std_out, 5, &bound) == 1);
    CHECK(bound.downsample_in_idx == 5);

    // Counterexample D: unverified alloc_bytes MUST disable handle swap (fallback to packed memcpy)
    AbpRvmTensorDesc unverified_out[5] = {
        std_out[0], std_out[1], std_out[2], std_out[3],
        make_4d("r4o", 1, 18, 32, 64, 18 * 32 * 64 * 4, 0, 1), // alloc_verified = 0
    };
    CHECK(abp_rvm_bind_signature_descs(std_in, 5, unverified_out, 5, &bound) == 1);
    CHECK(bound.rec_can_swap[3] == 0);

    // 4c. Model-open error classification: InvalidFlatbuffer -> corrupt (quarantine); FileIO / OOM -> preserve cache
    CHECK(abp_rvm_is_corrupt_model_status(501) == 1);  // kLiteRtStatusErrorInvalidFlatbuffer
    CHECK(abp_rvm_is_corrupt_model_status(1002) == 1); // kLiteRtStatusErrorInvalidGraphInvariant
    CHECK(abp_rvm_is_corrupt_model_status(500) == 0);  // kLiteRtStatusErrorFileIO -> preserve cache!
    CHECK(abp_rvm_is_corrupt_model_status(2) == 0);    // kLiteRtStatusErrorMemoryAllocationFailure -> preserve cache!
    CHECK(abp_rvm_is_corrupt_model_status(3) == 0);    // kLiteRtStatusErrorRuntimeFailure -> preserve cache!

    // 5. Async lifecycle error path reports a concrete LiteRT runtime or model-open error cleanly
    AbpRvmEngine* eng = abp_rvm_create_async("nonexistent_rvm_model.tflite", "", "", "", 0, 0, 2);
    CHECK(eng != nullptr);
    AbpRvmEngineInfo info{};
    char backend[64]{};
    char err[256]{};
    int32_t st = ABP_RVM_STATE_INITIALIZING;
    for (int i = 0; i < 200 && st == ABP_RVM_STATE_INITIALIZING; ++i) {
        st = abp_rvm_get_info(eng, &info, backend, 64, err, 256);
        if (st == ABP_RVM_STATE_INITIALIZING) {
            std::this_thread::sleep_for(std::chrono::milliseconds(2));
        }
    }
    CHECK(st == ABP_RVM_STATE_ERROR);
    CHECK(std::strstr(err, "libLiteRt") != nullptr || std::strstr(err, "LiteRtCreateModelFromFile") != nullptr);
    abp_rvm_reset_recurrent(eng, 2);
    abp_rvm_destroy(eng);

    std::printf("PASS RvmEngine host unit tests\n");
    return 0;
}
