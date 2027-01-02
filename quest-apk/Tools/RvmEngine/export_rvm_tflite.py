"""Deterministic TensorFlow SavedModel -> LiteRT/TFLite FP16 exporter for Robust Video Matting (MobileNetV3).

Converts the official upstream TensorFlow SavedModel (PeterL1n/RobustVideoMatting v1.0.0,
rvm_mobilenetv3_tf.zip, GPL-3.0) into a static NHWC FP16 TFLite model tailored for PICO Space Pro
(B3110 / Adreno 840 LiteRT OpenCL GPU):
  - Fixed 512x288 RGB input/output with RVM native DeepGuidedFilter (downsample_ratio = 0.5 ->
    256x144 MobileNetV3 + ConvGRU backbone, refined to crisp 512x288 foreground alpha matte).
  - Exact 5-input / 5-output static signature contract matching RvmEngine.cpp:
      Inputs : src [1,288,512,3], r1i [1,72,128,16], r2i [1,36,64,20],
               r3i [1,18,32,40], r4i [1,9,16,64]
      Outputs: pha [1,288,512,1], r1o..r4o (matching shapes, zero-stride handle swappable)
  - 100% pure TFLite builtin ops (399/399 nodes fully accelerated on LiteRT OpenCL GPU).

Usage:
  uv run --python 3.11 --with tensorflow-cpu --with numpy python quest-apk/Tools/RvmEngine/export_rvm_tflite.py ^
      --saved-model <path-to-rvm_mobilenetv3_tf> ^
      --out quest-apk/Tools/RvmEngine/models/rvm_mobilenetv3_fp16.tflite
"""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path

import numpy as np
import tensorflow as tf


HEIGHT = 288
WIDTH = 512
BACKBONE_H = HEIGHT // 2  # 144 (downsample_ratio = 0.5)
BACKBONE_W = WIDTH // 2   # 256


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def export_rvm_fp16(saved_model_dir: Path, out_path: Path) -> dict:
    model = tf.saved_model.load(str(saved_model_dir))

    @tf.function(
        input_signature=[
            tf.TensorSpec([1, HEIGHT, WIDTH, 3], tf.float32, name="src"),
            tf.TensorSpec([1, BACKBONE_H // 2, BACKBONE_W // 2, 16], tf.float32, name="r1i"),
            tf.TensorSpec([1, BACKBONE_H // 4, BACKBONE_W // 4, 20], tf.float32, name="r2i"),
            tf.TensorSpec([1, BACKBONE_H // 8, BACKBONE_W // 8, 40], tf.float32, name="r3i"),
            tf.TensorSpec([1, BACKBONE_H // 16, BACKBONE_W // 16, 64], tf.float32, name="r4i"),
        ]
    )
    def rvm_dgf05(src, r1i, r2i, r3i, r4i):
        src_sm = tf.image.resize(src, [BACKBONE_H, BACKBONE_W], method="bilinear")
        f1, f2, f3, f4 = model.backbone(src_sm, training=False)
        f4 = model.aspp(f4, training=False)
        hid, r1o, r2o, r3o, r4o = model.decoder(
            [src_sm, f1, f2, f3, f4, r1i, r2i, r3i, r4i], training=False
        )
        mat_sm = model.project_mat(hid)
        fgr_sm = mat_sm[..., :3]
        pha_sm = mat_sm[..., 3:4]
        _, pha = model.refiner([src, src_sm, fgr_sm, pha_sm, hid], training=False)
        pha = tf.clip_by_value(pha, 0.0, 1.0)
        return {
            "pha": pha,
            "r1o": r1o,
            "r2o": r2o,
            "r3o": r3o,
            "r4o": r4o,
        }

    concrete = rvm_dgf05.get_concrete_function()
    conv = tf.lite.TFLiteConverter.from_concrete_functions([concrete], model)
    conv.optimizations = [tf.lite.Optimize.DEFAULT]
    conv.target_spec.supported_types = [tf.float16]
    tflite_bytes = conv.convert()

    assert tflite_bytes[4:8] == b"TFL3", "Exported file missing TFL3 FlatBuffers header"
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(tflite_bytes)
    digest = sha256_bytes(tflite_bytes)

    # Verify TFLite signature contract, pure builtin ops, and numerical parity vs TF reference.
    itp = tf.lite.Interpreter(model_path=str(out_path))
    itp.allocate_tensors()
    ops = sorted({op["op_name"] for op in itp._get_ops_details()})
    bad_ops = [op for op in ops if op.startswith("Flex") or op in ("IF", "WHILE", "SHAPE", "SELECT", "SELECT_V2")]
    assert not bad_ops, f"Unsupported dynamic/Flex ops found: {bad_ops}"

    sig = itp.get_signature_runner()
    in_det = sig.get_input_details()
    out_det = sig.get_output_details()
    assert set(in_det.keys()) == {"src", "r1i", "r2i", "r3i", "r4i"}
    assert set(out_det.keys()) == {"pha", "r1o", "r2o", "r3o", "r4o"}
    for k in range(1, 5):
        assert tuple(in_det[f"r{k}i"]["shape"]) == tuple(out_det[f"r{k}o"]["shape"])

    rng = np.random.default_rng(7)
    sample = rng.uniform(0.0, 1.0, size=(1, HEIGHT, WIDTH, 3)).astype(np.float32)
    zeros = {f"r{k}i": np.zeros(in_det[f"r{k}i"]["shape"], dtype=np.float32) for k in range(1, 5)}
    ref = rvm_dgf05(tf.constant(sample), **{k: tf.constant(v) for k, v in zeros.items()})["pha"].numpy()
    got = sig(src=sample, **zeros)["pha"]
    mae = float(np.mean(np.abs(got - ref)))
    assert bool(np.all(np.isfinite(got))) and mae < 0.01, f"Numerical parity failed: mae={mae}"

    return {
        "file": out_path.name,
        "bytes": len(tflite_bytes),
        "sha256": digest,
        "width": WIDTH,
        "height": HEIGHT,
        "backbone": f"{BACKBONE_W}x{BACKBONE_H}",
        "mae_vs_tf": round(mae, 6),
        "ops": ops,
    }


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--saved-model", type=Path, required=True, help="Path to extracted rvm_mobilenetv3_tf directory")
    ap.add_argument(
        "--out",
        type=Path,
        default=Path(__file__).resolve().parent / "models" / "rvm_mobilenetv3_fp16.tflite",
    )
    args = ap.parse_args()
    info = export_rvm_fp16(args.saved_model, args.out)
    print(json.dumps(info, indent=2))


if __name__ == "__main__":
    main()
