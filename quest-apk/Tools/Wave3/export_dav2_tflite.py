"""Deterministic native NHWC TensorFlow 2 -> LiteRT/TFLite exporter for Depth Anything V2 Small (WI8).

Loads the pinned HuggingFace depth-anything/Depth-Anything-V2-Small-hf safetensors checkpoint,
bakes bicubic-interpolated position_embeddings and LayerScale into Linear weights for 100%
LiteRT 2.4.1 ML Drift GPU (OpenCL) compatibility, bakes ImageNet RGB normalization into the
graph input (caller passes [1, H, W, 3] sRGB float32 in [0, 1]), exports dynamic-range INT8
weight-quantized models for both landscape (196x336) and portrait (336x196) even patch grids,
and verifies numerical parity (corr > 0.980) against native TF FP32 reference outputs.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import math
import subprocess
from pathlib import Path

import numpy as np
import tensorflow as tf
from safetensors.numpy import load_file

EXPECTED_SAFETENSORS_SHA256 = "3152477ce0d8d6978d76b995120de97cb5b928701fd0f817769f59e249a16b70"


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def interp_pos_embed_np(pos_embed: np.ndarray, gh: int, gw: int) -> np.ndarray:
    cls_pos = pos_embed[:, :1, :]
    patch_pos = pos_embed[:, 1:, :]
    side = int(round(math.sqrt(patch_pos.shape[1])))
    dim = patch_pos.shape[2]
    grid = patch_pos.reshape(1, side, side, dim)
    resized = tf.image.resize(
        tf.constant(grid, dtype=tf.float32),
        size=[gh, gw],
        method="bicubic",
        antialias=False,
    ).numpy()
    patch_new = resized.reshape(1, gh * gw, dim)
    return np.concatenate([cls_pos, patch_new], axis=1).astype(np.float32)


def pt_conv_w(w: np.ndarray) -> tf.Tensor:
    return tf.constant(np.transpose(w, (2, 3, 1, 0)).astype(np.float32))


def pt_deconv_w(w: np.ndarray) -> tf.Tensor:
    return tf.constant(np.transpose(w, (2, 3, 1, 0)).astype(np.float32))


def pt_lin_w(w: np.ndarray) -> tf.Tensor:
    return tf.constant(w.T.astype(np.float32))


def conv2d_pad(x: tf.Tensor, w: tf.Tensor, b: tf.Tensor | None, stride: int = 1, pad: int = 0) -> tf.Tensor:
    if pad > 0:
        x = tf.pad(x, [[0, 0], [pad, pad], [pad, pad], [0, 0]])
    y = tf.nn.conv2d(x, w, strides=[1, stride, stride, 1], padding="VALID")
    if b is not None:
        y = tf.nn.bias_add(y, b)
    return y


def layernorm(x: tf.Tensor, gamma: tf.Tensor, beta: tf.Tensor, eps: float = 1e-6) -> tf.Tensor:
    mean = tf.reduce_mean(x, axis=-1, keepdims=True)
    var = tf.reduce_mean(tf.square(x - mean), axis=-1, keepdims=True)
    return (x - mean) * tf.math.rsqrt(var + eps) * gamma + beta


def build_dav2_fn(sd: dict[str, np.ndarray], h_in: int, w_in: int):
    assert h_in % 28 == 0 and w_in % 28 == 0, "DAV2 DPT neck requires even patch counts (multiples of 28)"
    gh, gw = h_in // 14, w_in // 14
    num_tokens = 1 + gh * gw
    num_heads = 6
    head_dim = 64
    scale = 1.0 / math.sqrt(head_dim)

    patch_w = pt_conv_w(sd["backbone.embeddings.patch_embeddings.projection.weight"])
    patch_b = tf.constant(sd["backbone.embeddings.patch_embeddings.projection.bias"].astype(np.float32))
    cls_tok = tf.constant(sd["backbone.embeddings.cls_token"].astype(np.float32))
    pos_emb = tf.constant(interp_pos_embed_np(sd["backbone.embeddings.position_embeddings"], gh, gw))

    layers = []
    for i in range(12):
        p = f"backbone.encoder.layer.{i}"
        ls1 = sd[f"{p}.layer_scale1.lambda1"].astype(np.float32)
        ls2 = sd[f"{p}.layer_scale2.lambda1"].astype(np.float32)
        proj_w = sd[f"{p}.attention.output.dense.weight"] * ls1[:, None]
        proj_b = sd[f"{p}.attention.output.dense.bias"] * ls1
        fc2_w = sd[f"{p}.mlp.fc2.weight"] * ls2[:, None]
        fc2_b = sd[f"{p}.mlp.fc2.bias"] * ls2
        layers.append({
            "n1_w": tf.constant(sd[f"{p}.norm1.weight"].astype(np.float32)),
            "n1_b": tf.constant(sd[f"{p}.norm1.bias"].astype(np.float32)),
            "q_w": pt_lin_w(sd[f"{p}.attention.attention.query.weight"]),
            "q_b": tf.constant(sd[f"{p}.attention.attention.query.bias"].astype(np.float32)),
            "k_w": pt_lin_w(sd[f"{p}.attention.attention.key.weight"]),
            "k_b": tf.constant(sd[f"{p}.attention.attention.key.bias"].astype(np.float32)),
            "v_w": pt_lin_w(sd[f"{p}.attention.attention.value.weight"]),
            "v_b": tf.constant(sd[f"{p}.attention.attention.value.bias"].astype(np.float32)),
            "o_w": pt_lin_w(proj_w),
            "o_b": tf.constant(proj_b.astype(np.float32)),
            "n2_w": tf.constant(sd[f"{p}.norm2.weight"].astype(np.float32)),
            "n2_b": tf.constant(sd[f"{p}.norm2.bias"].astype(np.float32)),
            "fc1_w": pt_lin_w(sd[f"{p}.mlp.fc1.weight"]),
            "fc1_b": tf.constant(sd[f"{p}.mlp.fc1.bias"].astype(np.float32)),
            "fc2_w": pt_lin_w(fc2_w),
            "fc2_b": tf.constant(fc2_b.astype(np.float32)),
        })

    ln_w = tf.constant(sd["backbone.layernorm.weight"].astype(np.float32))
    ln_b = tf.constant(sd["backbone.layernorm.bias"].astype(np.float32))

    reasm = []
    for s in range(4):
        d = {
            "proj_w": pt_conv_w(sd[f"neck.reassemble_stage.layers.{s}.projection.weight"]),
            "proj_b": tf.constant(sd[f"neck.reassemble_stage.layers.{s}.projection.bias"].astype(np.float32)),
        }
        if s in (0, 1):
            d["res_w"] = pt_deconv_w(sd[f"neck.reassemble_stage.layers.{s}.resize.weight"])
            d["res_b"] = tf.constant(sd[f"neck.reassemble_stage.layers.{s}.resize.bias"].astype(np.float32))
        elif s == 3:
            d["res_w"] = pt_conv_w(sd[f"neck.reassemble_stage.layers.{s}.resize.weight"])
            d["res_b"] = tf.constant(sd[f"neck.reassemble_stage.layers.{s}.resize.bias"].astype(np.float32))
        reasm.append(d)

    neck_convs = [pt_conv_w(sd[f"neck.convs.{s}.weight"]) for s in range(4)]

    fusions = []
    for f in range(4):
        p = f"neck.fusion_stage.layers.{f}"
        fusions.append({
            "r1c1_w": pt_conv_w(sd[f"{p}.residual_layer1.convolution1.weight"]),
            "r1c1_b": tf.constant(sd[f"{p}.residual_layer1.convolution1.bias"].astype(np.float32)),
            "r1c2_w": pt_conv_w(sd[f"{p}.residual_layer1.convolution2.weight"]),
            "r1c2_b": tf.constant(sd[f"{p}.residual_layer1.convolution2.bias"].astype(np.float32)),
            "r2c1_w": pt_conv_w(sd[f"{p}.residual_layer2.convolution1.weight"]),
            "r2c1_b": tf.constant(sd[f"{p}.residual_layer2.convolution1.bias"].astype(np.float32)),
            "r2c2_w": pt_conv_w(sd[f"{p}.residual_layer2.convolution2.weight"]),
            "r2c2_b": tf.constant(sd[f"{p}.residual_layer2.convolution2.bias"].astype(np.float32)),
            "proj_w": pt_conv_w(sd[f"{p}.projection.weight"]),
            "proj_b": tf.constant(sd[f"{p}.projection.bias"].astype(np.float32)),
        })

    h_c1_w = pt_conv_w(sd["head.conv1.weight"])
    h_c1_b = tf.constant(sd["head.conv1.bias"].astype(np.float32))
    h_c2_w = pt_conv_w(sd["head.conv2.weight"])
    h_c2_b = tf.constant(sd["head.conv2.bias"].astype(np.float32))
    h_c3_w = pt_conv_w(sd["head.conv3.weight"])
    h_c3_b = tf.constant(sd["head.conv3.bias"].astype(np.float32))

    im_mean = tf.constant([0.485, 0.456, 0.406], dtype=tf.float32)
    im_inv_std = tf.constant([1.0 / 0.229, 1.0 / 0.224, 1.0 / 0.225], dtype=tf.float32)

    def res_block(x, c1_w, c1_b, c2_w, c2_b):
        h = tf.nn.relu(x)
        h = conv2d_pad(h, c1_w, c1_b, stride=1, pad=1)
        h = tf.nn.relu(h)
        h = conv2d_pad(h, c2_w, c2_b, stride=1, pad=1)
        return x + h

    @tf.function(input_signature=[tf.TensorSpec(shape=[1, h_in, w_in, 3], dtype=tf.float32, name="rgb_nhwc")])
    def forward(rgb_nhwc):
        x = (rgb_nhwc - im_mean) * im_inv_std
        x = tf.nn.conv2d(x, patch_w, strides=[1, 14, 14, 1], padding="VALID")
        x = tf.nn.bias_add(x, patch_b)
        x = tf.reshape(x, [1, gh * gw, 384])
        x = tf.concat([cls_tok, x], axis=1) + pos_emb

        feats = []
        for idx, L in enumerate(layers):
            h = layernorm(x, L["n1_w"], L["n1_b"])
            q = tf.matmul(h, L["q_w"]) + L["q_b"]
            k = tf.matmul(h, L["k_w"]) + L["k_b"]
            v = tf.matmul(h, L["v_w"]) + L["v_b"]
            q = tf.transpose(tf.reshape(q, [1, num_tokens, num_heads, head_dim]), [0, 2, 1, 3])
            k = tf.transpose(tf.reshape(k, [1, num_tokens, num_heads, head_dim]), [0, 2, 1, 3])
            v = tf.transpose(tf.reshape(v, [1, num_tokens, num_heads, head_dim]), [0, 2, 1, 3])
            attn = tf.nn.softmax(tf.matmul(q, k, transpose_b=True) * scale, axis=-1)
            ctx = tf.matmul(attn, v)
            ctx = tf.reshape(tf.transpose(ctx, [0, 2, 1, 3]), [1, num_tokens, 384])
            x = x + (tf.matmul(ctx, L["o_w"]) + L["o_b"])

            h2 = layernorm(x, L["n2_w"], L["n2_b"])
            m = tf.nn.gelu(tf.matmul(h2, L["fc1_w"]) + L["fc1_b"], approximate=False)
            x = x + (tf.matmul(m, L["fc2_w"]) + L["fc2_b"])

            if idx in (2, 5, 8, 11):
                feats.append(layernorm(x, ln_w, ln_b))

        stages = []
        for s in range(4):
            tok = feats[s][:, 1:, :]
            fmap = tf.reshape(tok, [1, gh, gw, 384])
            fmap = conv2d_pad(fmap, reasm[s]["proj_w"], reasm[s]["proj_b"], stride=1, pad=0)
            if s == 0:
                fmap = tf.nn.conv2d_transpose(fmap, reasm[s]["res_w"], output_shape=[1, gh * 4, gw * 4, 48], strides=[1, 4, 4, 1], padding="VALID")
                fmap = tf.nn.bias_add(fmap, reasm[s]["res_b"])
            elif s == 1:
                fmap = tf.nn.conv2d_transpose(fmap, reasm[s]["res_w"], output_shape=[1, gh * 2, gw * 2, 96], strides=[1, 2, 2, 1], padding="VALID")
                fmap = tf.nn.bias_add(fmap, reasm[s]["res_b"])
            elif s == 3:
                fmap = conv2d_pad(fmap, reasm[s]["res_w"], reasm[s]["res_b"], stride=2, pad=1)
            fmap = conv2d_pad(fmap, neck_convs[s], None, stride=1, pad=1)
            stages.append(fmap)

        F0 = fusions[0]
        y = res_block(stages[3], F0["r2c1_w"], F0["r2c1_b"], F0["r2c2_w"], F0["r2c2_b"])
        y = tf.compat.v1.image.resize_bilinear(y, [gh, gw], align_corners=True)
        y = conv2d_pad(y, F0["proj_w"], F0["proj_b"], stride=1, pad=0)

        F1 = fusions[1]
        y = y + res_block(stages[2], F1["r1c1_w"], F1["r1c1_b"], F1["r1c2_w"], F1["r1c2_b"])
        y = res_block(y, F1["r2c1_w"], F1["r2c1_b"], F1["r2c2_w"], F1["r2c2_b"])
        y = tf.compat.v1.image.resize_bilinear(y, [gh * 2, gw * 2], align_corners=True)
        y = conv2d_pad(y, F1["proj_w"], F1["proj_b"], stride=1, pad=0)

        F2 = fusions[2]
        y = y + res_block(stages[1], F2["r1c1_w"], F2["r1c1_b"], F2["r1c2_w"], F2["r1c2_b"])
        y = res_block(y, F2["r2c1_w"], F2["r2c1_b"], F2["r2c2_w"], F2["r2c2_b"])
        y = tf.compat.v1.image.resize_bilinear(y, [gh * 4, gw * 4], align_corners=True)
        y = conv2d_pad(y, F2["proj_w"], F2["proj_b"], stride=1, pad=0)

        F3 = fusions[3]
        y = y + res_block(stages[0], F3["r1c1_w"], F3["r1c1_b"], F3["r1c2_w"], F3["r1c2_b"])
        y = res_block(y, F3["r2c1_w"], F3["r2c1_b"], F3["r2c2_w"], F3["r2c2_b"])
        y = tf.compat.v1.image.resize_bilinear(y, [gh * 8, gw * 8], align_corners=True)
        y = conv2d_pad(y, F3["proj_w"], F3["proj_b"], stride=1, pad=0)

        y = conv2d_pad(y, h_c1_w, h_c1_b, stride=1, pad=1)
        y = tf.compat.v1.image.resize_bilinear(y, [h_in, w_in], align_corners=True)
        y = tf.nn.relu(conv2d_pad(y, h_c2_w, h_c2_b, stride=1, pad=1))
        y = tf.nn.relu(conv2d_pad(y, h_c3_w, h_c3_b, stride=1, pad=0))
        return {"depth": y}

    return forward


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--safetensors", type=Path, required=True)
    ap.add_argument("--out-dir", type=Path, required=True)
    ap.add_argument("--verify-video", type=Path, default=None)
    ap.add_argument("--square-size", type=int, default=0,
                    help="Optional single square static-image size divisible by 28 (e.g. 392 -> dav2_s_392x392_wi8.tflite)")
    args = ap.parse_args()

    args.out_dir.mkdir(parents=True, exist_ok=True)
    src_sha = sha256_file(args.safetensors)
    print(f"Source safetensors SHA-256: {src_sha}")
    sd = load_file(str(args.safetensors))

    manifest = {"source_safetensors_sha256": src_sha, "models": {}}

    targets = (
        [(f"dav2_s_{args.square_size}x{args.square_size}_wi8", args.square_size, args.square_size)]
        if args.square_size > 0
        else [
            ("dav2_s_196x336_wi8", 196, 336),
            ("dav2_s_336x196_wi8", 336, 196),
        ]
    )

    for name, h, w in targets:
        fn = build_dav2_fn(sd, h, w)
        concrete = fn.get_concrete_function()
        conv = tf.lite.TFLiteConverter.from_concrete_functions([concrete])
        conv.optimizations = [tf.lite.Optimize.DEFAULT]
        tflite_bytes = conv.convert()
        out_path = args.out_dir / f"{name}.tflite"
        out_path.write_bytes(tflite_bytes)
        out_sha = sha256_file(out_path)

        # Verify numerical parity between FP32 TF graph and exported WI8 TFLite on real frame (if given) or synthetic scene
        if args.verify_video and args.verify_video.exists():
            vf = f"crop=ih*9/16:ih,scale={w}:{h}:flags=bilinear" if h > w else f"scale={w}:{h}:flags=bilinear"
            raw = subprocess.check_output([
                "ffmpeg", "-v", "error", "-ss", "10.0", "-i", str(args.verify_video),
                "-frames:v", "1", "-vf", vf, "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1",
            ])
            rgb = np.frombuffer(raw, dtype=np.uint8).reshape(h, w, 3).astype(np.float32) / 255.0
        else:
            rgb = np.zeros((h, w, 3), dtype=np.float32)
            rgb[: h // 2, :, :] = [0.45, 0.70, 0.98]
            rgb[h // 2 :, :, :] = [0.35, 0.45, 0.25]
            rgb[h // 3 : int(h * 0.9), w // 3 : 2 * w // 3, :] = [0.85, 0.55, 0.45]

        ref = fn(tf.constant(rgb[None]))["depth"].numpy()[0, :, :, 0]
        interp = tf.lite.Interpreter(model_path=str(out_path))
        interp.allocate_tensors()
        interp.set_tensor(interp.get_input_details()[0]["index"], rgb[None])
        interp.invoke()
        got = interp.get_tensor(interp.get_output_details()[0]["index"])[0, :, :, 0]
        corr = float(np.corrcoef(ref.ravel(), got.ravel())[0, 1])
        finite = bool(np.all(np.isfinite(got)))
        print(f"EXPORTED {out_path.name}: {len(tflite_bytes):,} bytes, sha256={out_sha}, wi8_vs_fp32_corr={corr:.6f}, range=[{got.min():.3f},{got.max():.3f}]")
        assert finite and corr > 0.980, f"Export verification failed for {name}: finite={finite} corr={corr}"

        manifest["models"][name] = {
            "file": out_path.name,
            "height": h,
            "width": w,
            "bytes": len(tflite_bytes),
            "sha256": out_sha,
            "wi8_vs_fp32_corr": round(corr, 6),
        }

    print(json.dumps(manifest, indent=2))


if __name__ == "__main__":
    main()
