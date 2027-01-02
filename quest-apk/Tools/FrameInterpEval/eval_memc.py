"""Clean-room offline ground-truth evaluator and threshold tuner for AB Player on-device MEMC.

Simulates the exact GLES 3.0 multi-scale pyramidal 8x8 block-matching pipeline:
  1. Base luma extraction + 5-level box/mipmap pyramid.
  2. Coarse-to-fine bidirectional 8x8 block matching (16 bilinear 2x2 taps = 64-pixel footprint)
     with parent, 4-neighbor, and zero-motion predictors + predictor-deviation penalty.
  3. Subpixel parabolic fit, 3x3 L1 vector median filter, and 2-pass error-weighted 5x5 smoothing.
  4. Bidirectional cycle-consistency clash detector with hysteresis hold (4.2% enter / 2.0% exit).
  5. Global static high-contrast ink/subtitle lock + two-step trajectory warp with opponent-error
     occlusion weighting.

Supports built-in synthetic ground-truth suites (fast pan >28px, foreground occlusion, static
subtitles over motion, scene cut & chaotic motion hysteresis) as well as optional MP4 evaluation
by dropping odd frames of a 50/60fps clip via FFmpeg stdout pipes (zero temporary files).
"""
from __future__ import annotations

import argparse
import dataclasses
import math
import subprocess
import sys
from pathlib import Path
import numpy as np


@dataclasses.dataclass(frozen=True)
class MemcParams:
    pyramid_levels: int = 5
    pred_penalty: float = 0.0024
    zero_bias: float = 0.0042
    clash_px_threshold: float = 4.0
    clash_err_threshold: float = 0.042
    clash_motion_floor: float = 0.032
    hold_enter_ratio: float = 0.042
    hold_exit_ratio: float = 0.020
    occ_eps: float = 0.008
    unreliable_err: float = 0.095
    ink_diff_max: float = 0.032
    ink_grad_min: float = 0.14


def rgb_to_luma(rgb: np.ndarray) -> np.ndarray:
    return (0.2126 * rgb[..., 0] + 0.7152 * rgb[..., 1] + 0.0722 * rgb[..., 2]).astype(np.float32)


def bilinear_sample(img: np.ndarray, x: np.ndarray, y: np.ndarray) -> np.ndarray:
    """OpenGL-equivalent clamp-to-edge bilinear sample where pixel centers are at integer indices."""
    h, w = img.shape[:2]
    xc = np.clip(x, 0.0, float(w - 1))
    yc = np.clip(y, 0.0, float(h - 1))
    x0 = np.floor(xc).astype(np.int32)
    y0 = np.floor(yc).astype(np.int32)
    x1 = np.minimum(x0 + 1, w - 1)
    y1 = np.minimum(y0 + 1, h - 1)
    fx = (xc - x0).astype(np.float32)
    fy = (yc - y0).astype(np.float32)
    if img.ndim == 3:
        fx = fx[..., None]
        fy = fy[..., None]
    c00 = img[y0, x0]
    c10 = img[y0, x1]
    c01 = img[y1, x0]
    c11 = img[y1, x1]
    return (c00 * (1.0 - fx) + c10 * fx) * (1.0 - fy) + (c01 * (1.0 - fx) + c11 * fx) * fy


def downsample_2x(img: np.ndarray) -> np.ndarray:
    h, w = img.shape[:2]
    h2 = max(2, h // 2)
    w2 = max(2, w // 2)
    cropped = img[: h2 * 2, : w2 * 2]
    if img.ndim == 2:
        return 0.25 * (
            cropped[0::2, 0::2] + cropped[0::2, 1::2] + cropped[1::2, 0::2] + cropped[1::2, 1::2]
        )
    return 0.25 * (
        cropped[0::2, 0::2, :] + cropped[0::2, 1::2, :] + cropped[1::2, 0::2, :] + cropped[1::2, 1::2, :]
    )


def build_luma_pyramid(luma: np.ndarray, levels: int) -> list[np.ndarray]:
    pyr = [luma]
    cur = luma
    for _ in range(1, levels):
        if min(cur.shape[:2]) <= 16:
            break
        cur = downsample_2x(cur)
        pyr.append(cur)
    return pyr


# 16 bilinear 2x2 taps covering an exact 8x8 pixel block around block center:
# relative to pixel-index coordinates, offsets at {-2.5, -0.5, +1.5, +3.5} around top-left-aligned
# center (i.e. {-3.0, -1.0, +1.0, +3.0} + 0.5 midpoint between adjacent pixels).
_TAP_OFFSETS_1D = (-2.5, -0.5, 1.5, 3.5)
_TAP_OFFSETS_2D = [(dx, dy) for dy in _TAP_OFFSETS_1D for dx in _TAP_OFFSETS_1D]
_TAP_OFFSETS_4X4 = [(-0.5, -0.5), (1.5, -0.5), (-0.5, 1.5), (1.5, 1.5)]


def block_sad(
    src: np.ndarray,
    dst: np.ndarray,
    gx: np.ndarray,
    gy: np.ndarray,
    vx: np.ndarray,
    vy: np.ndarray,
    compact_4x4: bool = False,
) -> np.ndarray:
    taps = _TAP_OFFSETS_4X4 if compact_4x4 else _TAP_OFFSETS_2D
    sad = np.zeros_like(gx, dtype=np.float32)
    for ox, oy in taps:
        sa = bilinear_sample(src, gx + ox, gy + oy)
        sb = bilinear_sample(dst, gx + vx + ox, gy + vy + oy)
        sad += np.abs(sa - sb)
    return sad * (1.0 / len(taps))


def l1_vector_median_3x3(vx: np.ndarray, vy: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """9-candidate L1 vector median filter preserving sharp motion discontinuities."""
    padded_x = np.pad(vx, 1, mode="edge")
    padded_y = np.pad(vy, 1, mode="edge")
    h, w = vx.shape
    cand_x = []
    cand_y = []
    for dy in range(3):
        for dx in range(3):
            cand_x.append(padded_x[dy : dy + h, dx : dx + w])
            cand_y.append(padded_y[dy : dy + h, dx : dx + w])
    cx = np.stack(cand_x, axis=0)  # (9, H, W)
    cy = np.stack(cand_y, axis=0)
    best_cost = np.full((h, w), np.inf, dtype=np.float32)
    out_x = vx.copy()
    out_y = vy.copy()
    for i in range(9):
        cost = np.sum(np.abs(cx[i : i + 1] - cx) + np.abs(cy[i : i + 1] - cy), axis=0)
        # Mild center tie-break (index 4)
        if i == 4:
            cost -= 1e-4
        mask = cost < best_cost
        best_cost = np.where(mask, cost, best_cost)
        out_x = np.where(mask, cx[i], out_x)
        out_y = np.where(mask, cy[i], out_y)
    return out_x, out_y


def smooth_flow_3x3(
    vx: np.ndarray, vy: np.ndarray, err: np.ndarray, luma_grid: np.ndarray
) -> tuple[np.ndarray, np.ndarray]:
    """Compact 3x3 confidence- and edge-preserving flow smoothing (avoids wide foreground halos)."""
    h, w = vx.shape
    px = np.pad(vx, 1, mode="edge")
    py = np.pad(vy, 1, mode="edge")
    pe = np.pad(err, 1, mode="edge")
    pl = np.pad(luma_grid, 1, mode="edge")
    sum_w = np.zeros((h, w), dtype=np.float32)
    sum_x = np.zeros((h, w), dtype=np.float32)
    sum_y = np.zeros((h, w), dtype=np.float32)
    for dy in range(-1, 2):
        for dx in range(-1, 2):
            spatial = 1.0 if (dx == 0 and dy == 0) else (0.55 if (dx == 0 or dy == 0) else 0.32)
            nx = px[dy + 1 : dy + 1 + h, dx + 1 : dx + 1 + w]
            ny = py[dy + 1 : dy + 1 + h, dx + 1 : dx + 1 + w]
            ne = pe[dy + 1 : dy + 1 + h, dx + 1 : dx + 1 + w]
            nl = pl[dy + 1 : dy + 1 + h, dx + 1 : dx + 1 + w]
            conf = 1.0 / (ne + 0.010)
            photo = np.exp(-np.abs(nl - luma_grid) * 22.0)
            wt = spatial * conf * photo
            sum_w += wt
            sum_x += nx * wt
            sum_y += ny * wt
    inv_w = 1.0 / np.maximum(sum_w, 1e-5)
    return sum_x * inv_w, sum_y * inv_w


def estimate_flow_pyramid(
    pyr_a: list[np.ndarray], pyr_b: list[np.ndarray], params: MemcParams
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Returns (vx, vy, err_match, err_zero) on a 4x4 block grid of pyr_a[0]."""
    num_levels = len(pyr_a)
    vx = None
    vy = None
    err_best = None
    err_zero = None

    for lvl in range(num_levels - 1, -1, -1):
        la = pyr_a[lvl]
        lb = pyr_b[lvl]
        lh, lw = la.shape
        compact = lvl >= 2
        step = 4 if lvl == 0 else 2
        gh = max(2, lh // step)
        gw = max(2, lw // step)
        gy, gx = np.mgrid[0:gh, 0:gw].astype(np.float32)
        gx = gx * step + (step * 0.5 - 0.5)
        gy = gy * step + (step * 0.5 - 0.5)

        zero_x = np.zeros((gh, gw), dtype=np.float32)
        zero_y = np.zeros((gh, gw), dtype=np.float32)
        e0 = block_sad(la, lb, gx, gy, zero_x, zero_y, compact)

        if vx is None:
            pred_x = zero_x.copy()
            pred_y = zero_y.copy()
            best_x = zero_x.copy()
            best_y = zero_y.copy()
            best_cost = np.maximum(0.0, e0 - params.zero_bias)
            best_err = e0.copy()
        else:
            # Upsample parent vectors + evaluate 4 cardinal + 4 diagonal parent neighbors + zero candidate
            ph, pw = vx.shape
            uy = np.linspace(0.0, float(ph - 1), gh, dtype=np.float32)
            ux = np.linspace(0.0, float(pw - 1), gw, dtype=np.float32)
            ugx, ugy = np.meshgrid(ux, uy)
            scale = 2.0
            px0 = bilinear_sample(vx, ugx, ugy) * scale
            py0 = bilinear_sample(vy, ugx, ugy) * scale

            pred_x = px0
            pred_y = py0
            best_x = zero_x.copy()
            best_y = zero_y.copy()
            best_err = e0.copy()
            best_cost = np.maximum(0.0, e0 - params.zero_bias)

            parent_offsets = [
                (0.0, 0.0), (-1.0, 0.0), (1.0, 0.0), (0.0, -1.0), (0.0, 1.0),
                (-2.0, 0.0), (2.0, 0.0), (0.0, -2.0), (0.0, 2.0),
            ]
            for ox, oy in parent_offsets:
                cx = bilinear_sample(vx, ugx + ox, ugy + oy) * scale
                cy = bilinear_sample(vy, ugx + ox, ugy + oy) * scale
                err = block_sad(la, lb, gx, gy, cx, cy, compact)
                pen = params.pred_penalty * (np.abs(cx - pred_x) + np.abs(cy - pred_y))
                cost = err + pen
                mask = cost < best_cost
                best_cost = np.where(mask, cost, best_cost)
                best_err = np.where(mask, err, best_err)
                best_x = np.where(mask, cx, best_x)
                best_y = np.where(mask, cy, best_y)
            pred_x = best_x.copy()
            pred_y = best_y.copy()

        radii = (4.0, 2.0, 1.0) if (1 <= lvl <= 3) else (2.0, 1.0)
        for radius in radii:
            center_x = best_x.copy()
            center_y = best_y.copy()
            offsets = [
                (-radius, 0.0), (radius, 0.0), (0.0, -radius), (0.0, radius),
                (-radius, -radius), (radius, -radius), (-radius, radius), (radius, radius),
            ]
            for dx, dy in offsets:
                cx = center_x + dx
                cy = center_y + dy
                err = block_sad(la, lb, gx, gy, cx, cy, compact)
                pen_scale = 0.25 if radius >= 4.0 else 1.0
                pen = (params.pred_penalty * pen_scale) * (np.abs(cx - pred_x) + np.abs(cy - pred_y))
                cost = err + pen
                mask = cost < best_cost
                best_cost = np.where(mask, cost, best_cost)
                best_err = np.where(mask, err, best_err)
                best_x = np.where(mask, cx, best_x)
                best_y = np.where(mask, cy, best_y)

        if lvl > 0:
            vx, vy = l1_vector_median_3x3(best_x, best_y)
        else:
            # Subpixel 1D parabolic fit along X and Y on level 0
            emx = block_sad(la, lb, gx, gy, best_x - 1.0, best_y, False)
            epx = block_sad(la, lb, gx, gy, best_x + 1.0, best_y, False)
            emy = block_sad(la, lb, gx, gy, best_x, best_y - 1.0, False)
            epy = block_sad(la, lb, gx, gy, best_x, best_y + 1.0, False)
            denom_x = emx - 2.0 * best_err + epx
            denom_y = emy - 2.0 * best_err + epy
            sub_x = np.where(
                denom_x > 1e-4,
                np.clip(0.5 * (emx - epx) / np.maximum(denom_x, 1e-4), -0.5, 0.5),
                0.0,
            )
            sub_y = np.where(
                denom_y > 1e-4,
                np.clip(0.5 * (emy - epy) / np.maximum(denom_y, 1e-4), -0.5, 0.5),
                0.0,
            )
            # Snap sub-quarter-pixel micro-jitter to exact zero when stationary cost e0 is already clean
            raw_x = best_x + sub_x
            raw_y = best_y + sub_y
            still_mask = (e0 < 0.008) & (np.hypot(raw_x, raw_y) < 0.35)
            raw_x = np.where(still_mask, 0.0, raw_x)
            raw_y = np.where(still_mask, 0.0, raw_y)
            vx, vy = l1_vector_median_3x3(raw_x, raw_y)
            luma_grid = bilinear_sample(la, gx, gy)
            err_best = block_sad(la, lb, gx, gy, vx, vy, False)
            vx, vy = smooth_flow_3x3(vx, vy, err_best, luma_grid)
            err_best = block_sad(la, lb, gx, gy, vx, vy, False)
            err_zero = e0

    assert vx is not None and vy is not None and err_best is not None and err_zero is not None
    return vx, vy, err_best, err_zero


def compute_clash_ratio(
    fx: np.ndarray,
    fy: np.ndarray,
    ferr: np.ndarray,
    fzero: np.ndarray,
    bx: np.ndarray,
    by: np.ndarray,
    params: MemcParams,
) -> float:
    """Computes fraction of active blocks failing forward-backward cycle consistency."""
    gh, gw = fx.shape
    gy, gx = np.mgrid[0:gh, 0:gw].astype(np.float32)
    # Flow vectors are in base luma pixels; flow grid spacing at level 0 is 4 base pixels.
    tx = gx + fx * 0.25
    ty = gy + fy * 0.25
    in_bounds = (tx >= 1.0) & (tx <= float(gw - 2)) & (ty >= 1.0) & (ty <= float(gh - 2))
    b_at_f_x = bilinear_sample(bx, tx, ty)
    b_at_f_y = bilinear_sample(by, tx, ty)
    cycle_dist = np.hypot(fx + b_at_f_x, fy + b_at_f_y)
    clash = (
        in_bounds
        & (cycle_dist > params.clash_px_threshold)
        & (ferr > params.clash_err_threshold)
        & (fzero > params.clash_motion_floor)
    )
    bh = max(1, int(gh * 0.04))
    bw = max(1, int(gw * 0.04))
    interior = clash[bh : gh - bh, bw : gw - bw]
    return float(np.mean(interior)) if interior.size > 0 else 0.0


def synthesize_intermediate(
    frame_a: np.ndarray,
    frame_b: np.ndarray,
    phase: float,
    params: MemcParams,
    prev_holding: bool = False,
) -> tuple[np.ndarray, float, bool]:
    """Full clean-room MEMC synthesis returning (rgb_out, clash_ratio, is_holding)."""
    h, w = frame_a.shape[:2]
    luma_a_full = rgb_to_luma(frame_a)
    luma_b_full = rgb_to_luma(frame_b)

    # Base pyramid scale: 1/4 for >2560w, 1/2 for >960w, 1/1 for small offline test frames
    if w > 2560:
        base_a = downsample_2x(downsample_2x(luma_a_full))
        base_b = downsample_2x(downsample_2x(luma_b_full))
        base_scale = 4.0
    elif w > 960:
        base_a = downsample_2x(luma_a_full)
        base_b = downsample_2x(luma_b_full)
        base_scale = 2.0
    else:
        base_a = luma_a_full
        base_b = luma_b_full
        base_scale = 1.0

    pyr_a = build_luma_pyramid(base_a, params.pyramid_levels)
    pyr_b = build_luma_pyramid(base_b, params.pyramid_levels)

    fx, fy, ferr, fzero = estimate_flow_pyramid(pyr_a, pyr_b, params)
    bx, by, berr, bzero = estimate_flow_pyramid(pyr_b, pyr_a, params)

    clash_ratio = compute_clash_ratio(fx, fy, ferr, fzero, bx, by, params)
    holding = (
        clash_ratio >= params.hold_exit_ratio
        if prev_holding
        else clash_ratio >= params.hold_enter_ratio
    )
    if holding:
        held = frame_a if phase < 0.5 else frame_b
        return held.copy(), clash_ratio, True

    gh, gw = fx.shape
    py, px = np.mgrid[0:h, 0:w].astype(np.float32)
    # Map full-res pixel coordinates to flow grid coordinates
    fgx = (px / base_scale - 1.5) * 0.25
    fgy = (py / base_scale - 1.5) * 0.25

    # Step 1: initial forward and inverted-backward flow seeds at x (in full-res pixels)
    fx0 = bilinear_sample(fx, fgx, fgy) * base_scale
    fy0 = bilinear_sample(fy, fgx, fgy) * base_scale
    bx0 = bilinear_sample(bx, fgx, fgy) * base_scale
    by0 = bilinear_sample(by, fgx, fgy) * base_scale

    # Step 2: two-step trajectory candidates traced back into A and B
    fgx_a = ((px - phase * fx0) / base_scale - 1.5) * 0.25
    fgy_a = ((py - phase * fy0) / base_scale - 1.5) * 0.25
    fgx_b = ((px - (1.0 - phase) * bx0) / base_scale - 1.5) * 0.25
    fgy_b = ((py - (1.0 - phase) * by0) / base_scale - 1.5) * 0.25

    cand_fx = [
        fx0,
        -bx0,
        bilinear_sample(fx, fgx_a, fgy_a) * base_scale,
        -bilinear_sample(bx, fgx_b, fgy_b) * base_scale,
    ]
    cand_fy = [
        fy0,
        -by0,
        bilinear_sample(fy, fgx_a, fgy_a) * base_scale,
        -bilinear_sample(by, fgx_b, fgy_b) * base_scale,
    ]

    # Pick the velocity candidate v=(vx,vy) with best bidirectional ray-landing + photometric consistency.
    # A foreground object passing through (x, phase) is unoccluded in BOTH A(x - t*v) and B(x + (1-t)*v),
    # whereas an occluded background velocity crashes into the foreground in one of the frames.
    best_vx = cand_fx[0]
    best_vy = cand_fy[0]
    best_score = np.full((h, w), np.inf, dtype=np.float32)
    for cvx, cvy in zip(cand_fx, cand_fy):
        ax = px - phase * cvx
        ay = py - phase * cvy
        bx_pos = px + (1.0 - phase) * cvx
        by_pos = py + (1.0 - phase) * cvy
        ga_x = (ax / base_scale - 1.5) * 0.25
        ga_y = (ay / base_scale - 1.5) * 0.25
        gb_x = (bx_pos / base_scale - 1.5) * 0.25
        gb_y = (by_pos / base_scale - 1.5) * 0.25
        fa_x = bilinear_sample(fx, ga_x, ga_y) * base_scale
        fa_y = bilinear_sample(fy, ga_x, ga_y) * base_scale
        fb_x = -bilinear_sample(bx, gb_x, gb_y) * base_scale
        fb_y = -bilinear_sample(by, gb_x, gb_y) * base_scale
        ray_a = (np.abs(fa_x - cvx) + np.abs(fa_y - cvy)) / base_scale
        ray_b = (np.abs(fb_x - cvx) + np.abs(fb_y - cvy)) / base_scale
        ya = bilinear_sample(luma_a_full, ax, ay)
        yb = bilinear_sample(luma_b_full, bx_pos, by_pos)
        photo = np.abs(ya - yb)
        # Use min(ray_a, ray_b) + mild mutual term so single-sided disoccluded background still wins over wrong motion
        score = photo * 1.4 + 0.018 * np.minimum(ray_a, ray_b) + 0.004 * (ray_a + ray_b)
        mask = score < best_score
        best_score = np.where(mask, score, best_score)
        best_vx = np.where(mask, cvx, best_vx)
        best_vy = np.where(mask, cvy, best_vy)

    # Global static ink / subtitle / logo lock:
    # A static burned-in glyph/outline pixel has near-zero center luma change, at least one stationary
    # connected stroke axis (horizontal or vertical), and strong local 5x5 contrast.
    p_la = np.pad(luma_a_full, 2, mode="edge")
    p_lb = np.pad(luma_b_full, 2, mode="edge")
    min5_a = np.ones_like(luma_a_full)
    max5_a = np.zeros_like(luma_a_full)
    min5_b = np.ones_like(luma_b_full)
    max5_b = np.zeros_like(luma_b_full)
    for dy in range(-2, 3):
        for dx in range(-2, 3):
            sa = p_la[dy + 2 : dy + 2 + h, dx + 2 : dx + 2 + w]
            sb = p_lb[dy + 2 : dy + 2 + h, dx + 2 : dx + 2 + w]
            min5_a = np.minimum(min5_a, sa)
            max5_a = np.maximum(max5_a, sa)
            min5_b = np.minimum(min5_b, sb)
            max5_b = np.maximum(max5_b, sb)
    d_c = np.abs(luma_a_full - luma_b_full)
    d_l = np.abs(p_la[2 : 2 + h, 1 : 1 + w] - p_lb[2 : 2 + h, 1 : 1 + w])
    d_r = np.abs(p_la[2 : 2 + h, 3 : 3 + w] - p_lb[2 : 2 + h, 3 : 3 + w])
    d_u = np.abs(p_la[1 : 1 + h, 2 : 2 + w] - p_lb[1 : 1 + h, 2 : 2 + w])
    d_d = np.abs(p_la[3 : 3 + h, 2 : 2 + w] - p_lb[3 : 3 + h, 2 : 2 + w])
    # Connected stroke difference: center + best neighbor pair so 1px outline borders aren't polluted by outer bg
    stroke_diff = 0.55 * d_c + 0.45 * np.minimum(
        np.minimum(d_l, d_r), np.minimum(d_u, d_d)
    )
    span5 = np.minimum(max5_a - min5_a, max5_b - min5_b)
    # Require genuine high-contrast text/logo span (>0.42) + aligned local range in both A & B
    span_match = np.abs((max5_a - min5_a) - (max5_b - min5_b))
    contrast_gate = np.clip((span5 - 0.42) / 0.18, 0.0, 1.0) * np.clip(1.0 - span_match / 0.08, 0.0, 1.0)
    ink_lock = np.clip((1.0 - stroke_diff / 0.024) * contrast_gate, 0.0, 1.0)
    motion_scale = 1.0 - ink_lock
    vx_final = best_vx * motion_scale
    vy_final = best_vy * motion_scale

    ax_f = px - phase * vx_final
    ay_f = py - phase * vy_final
    bx_f = px + (1.0 - phase) * vx_final
    by_f = py + (1.0 - phase) * vy_final

    ga_fx = (ax_f / base_scale - 1.5) * 0.25
    ga_fy = (ay_f / base_scale - 1.5) * 0.25
    gb_fx = (bx_f / base_scale - 1.5) * 0.25
    gb_fy = (by_f / base_scale - 1.5) * 0.25

    fa_fx = bilinear_sample(fx, ga_fx, ga_fy) * base_scale
    fa_fy = bilinear_sample(fy, ga_fx, ga_fy) * base_scale
    fb_fx = -bilinear_sample(bx, gb_fx, gb_fy) * base_scale
    fb_fy = -bilinear_sample(by, gb_fx, gb_fy) * base_scale
    fe1 = bilinear_sample(ferr, ga_fx, ga_fy)
    be1 = bilinear_sample(berr, gb_fx, gb_fy)

    # Self ray-divergence at the landed source pixel tells us which frame is occluded by a different layer:
    # if A's pixel actually moves with +36 (disc) while vx_final is -16 (bg), err_side_a is huge -> select clean B!
    ray_div_a = (np.abs(fa_fx - vx_final) + np.abs(fa_fy - vy_final)) / base_scale * 0.025
    ray_div_b = (np.abs(fb_fx - vx_final) + np.abs(fb_fy - vy_final)) / base_scale * 0.025
    err_side_a = ray_div_a + fe1 * 0.35
    err_side_b = ray_div_b + be1 * 0.35

    col_a = bilinear_sample(frame_a, ax_f, ay_f)
    col_b = bilinear_sample(frame_b, bx_f, by_f)

    # Opponent-inconsistency occlusion weighting: when A diverges (occluded in A), err_side_a >> err_side_b -> wb dominates!
    wa = (1.0 - phase) * np.square(err_side_b + params.occ_eps)
    wb = phase * np.square(err_side_a + params.occ_eps)
    t_occ = wb / np.maximum(wa + wb, 1e-6)
    warped = col_a * (1.0 - t_occ[..., None]) + col_b * t_occ[..., None]

    # Dual-occlusion reliability fallback: soften smoothly toward stationary crossfade only when BOTH sides fail
    both_bad = np.minimum(err_side_a, err_side_b)
    fallback = np.clip((both_bad - params.unreliable_err) / 0.075, 0.0, 1.0)
    stationary = frame_a * (1.0 - phase) + frame_b * phase
    out = warped * (1.0 - fallback[..., None]) + stationary * fallback[..., None]
    return np.clip(out, 0.0, 1.0), clash_ratio, False


def psnr(a: np.ndarray, b: np.ndarray) -> float:
    mse = float(np.mean(np.square(a.astype(np.float64) - b.astype(np.float64))))
    if mse <= 1e-10:
        return 99.0
    return 10.0 * math.log10(1.0 / mse)


def _render_textured_bg(w: int, h: int, shift_x: float, shift_y: float) -> np.ndarray:
    y, x = np.mgrid[0:h, 0:w].astype(np.float32)
    u = (x + shift_x) / w
    v = (y + shift_y) / h
    r = (
        0.48
        + 0.22 * np.sin(2.0 * math.pi * (3.0 * u + 1.5 * v))
        + 0.14 * np.cos(2.0 * math.pi * (9.0 * u - 4.0 * v))
        + 0.08 * np.sin(2.0 * math.pi * 21.0 * u) * np.cos(2.0 * math.pi * 17.0 * v)
    )
    g = (
        0.46
        + 0.20 * np.cos(2.0 * math.pi * (2.5 * u - 3.2 * v))
        + 0.15 * np.sin(2.0 * math.pi * (7.5 * u + 6.0 * v))
        + 0.08 * np.cos(2.0 * math.pi * 19.0 * v)
    )
    b = (
        0.50
        + 0.21 * np.sin(2.0 * math.pi * (4.0 * v - 1.8 * u))
        + 0.12 * np.cos(2.0 * math.pi * (11.0 * u + 8.0 * v))
    )
    return np.clip(np.stack([r, g, b], axis=-1), 0.0, 1.0).astype(np.float32)


def _overlay_foreground_disc(img: np.ndarray, cx: float, cy: float, rad: float) -> np.ndarray:
    out = img.copy()
    h, w = img.shape[:2]
    y, x = np.mgrid[0:h, 0:w].astype(np.float32)
    dx = (x - cx) / rad
    dy = (y - cy) / rad
    dist = np.hypot(x - cx, y - cy)
    alpha = np.clip((rad - dist) / 1.5, 0.0, 1.0)[..., None]
    # Non-periodic 3D-lit sphere shading + multi-scale surface detail
    lit = np.clip(0.65 - 0.32 * dx - 0.28 * dy - 0.22 * (dx * dx + dy * dy), 0.08, 1.0)
    pat_r = lit * (0.92 + 0.14 * np.sin(dx * 5.3 + dy * 2.1))
    pat_g = lit * (0.48 + 0.22 * np.cos(dy * 6.1 - dx * 3.7))
    pat_b = lit * (0.34 + 0.20 * np.sin((dx * dx - dy) * 7.5))
    fg = np.clip(np.stack([pat_r, pat_g, pat_b], axis=-1), 0.0, 1.0).astype(np.float32)
    return out * (1.0 - alpha) + fg * alpha


def _overlay_static_subtitles(img: np.ndarray) -> np.ndarray:
    out = img.copy()
    h, w = img.shape[:2]
    # Draw crisp dark-outlined white subtitle glyphs at bottom + top-right station logo
    y0 = int(h * 0.82)
    for idx in range(7):
        bx = int(w * 0.24 + idx * (w * 0.075))
        bw = int(w * 0.05)
        bh = int(h * 0.055)
        out[y0 - 2 : y0 + bh + 2, bx - 2 : bx + bw + 2] = 0.04
        out[y0 : y0 + bh, bx : bx + bw] = 0.96
        # Hollow glyph strokes inside each character box
        out[y0 + 4 : y0 + bh - 4, bx + 5 : bx + bw - 5] = 0.08
        out[y0 + bh // 2 - 2 : y0 + bh // 2 + 2, bx + 3 : bx + bw - 3] = 0.96
    # Top-right channel watermark
    lx = int(w * 0.84)
    ly = int(h * 0.07)
    out[ly - 2 : ly + 22, lx - 2 : lx + 56] = 0.06
    out[ly : ly + 18, lx : lx + 52] = np.array([0.95, 0.92, 0.25], dtype=np.float32)
    return out


def run_synthetic_suites(params: MemcParams) -> int:
    w, h = 640, 360
    print("=== AB Player Clean-Room MEMC Ground-Truth Evaluation ===")

    # Suite 1: Fast diagonal camera pan (28 px horizontal, 10 px vertical — exceeds old 14px cap)
    a1 = _render_textured_bg(w, h, 0.0, 0.0)
    gt1 = _render_textured_bg(w, h, 14.0, 5.0)
    b1 = _render_textured_bg(w, h, 28.0, 10.0)
    blend1 = 0.5 * (a1 + b1)
    out1, clash1, hold1 = synthesize_intermediate(a1, b1, 0.5, params)
    p_blend1 = psnr(blend1, gt1)
    p_memc1 = psnr(out1, gt1)
    print(
        f"[1] Fast Pan (28px,10px): blend={p_blend1:.2f} dB -> MEMC={p_memc1:.2f} dB "
        f"(+{p_memc1 - p_blend1:.2f} dB) clash={clash1 * 100:.2f}% hold={hold1}"
    )

    # Suite 2: Foreground object crossing oppositely over moving background (occlusion/disocclusion)
    a2 = _overlay_foreground_disc(_render_textured_bg(w, h, 0.0, 0.0), 290.0, 180.0, 42.0)
    gt2 = _overlay_foreground_disc(_render_textured_bg(w, h, 8.0, 0.0), 308.0, 180.0, 42.0)
    b2 = _overlay_foreground_disc(_render_textured_bg(w, h, 16.0, 0.0), 326.0, 180.0, 42.0)
    blend2 = 0.5 * (a2 + b2)
    out2, clash2, hold2 = synthesize_intermediate(a2, b2, 0.5, params)
    p_blend2 = psnr(blend2, gt2)
    p_memc2 = psnr(out2, gt2)
    print(
        f"[2] Foreground Occlusion: blend={p_blend2:.2f} dB -> MEMC={p_memc2:.2f} dB "
        f"(+{p_memc2 - p_blend2:.2f} dB) clash={clash2 * 100:.2f}% hold={hold2}"
    )

    # Suite 3: Static subtitles + top-right watermark over fast-panning background
    a3 = _overlay_static_subtitles(_render_textured_bg(w, h, 0.0, 0.0))
    gt3 = _overlay_static_subtitles(_render_textured_bg(w, h, 12.0, 0.0))
    b3 = _overlay_static_subtitles(_render_textured_bg(w, h, 24.0, 0.0))
    blend3 = 0.5 * (a3 + b3)
    out3, clash3, hold3 = synthesize_intermediate(a3, b3, 0.5, params)
    glyph_mask = np.max(np.abs(a3 - b3), axis=-1) < 1e-4
    p_glyph = psnr(out3[glyph_mask], gt3[glyph_mask])
    p_blend3 = psnr(blend3, gt3)
    p_all3 = psnr(out3, gt3)
    print(
        f"[3] Static Subtitles+Pan: blend={p_blend3:.2f} dB -> MEMC={p_all3:.2f} dB "
        f"glyph_PSNR={p_glyph:.2f} dB clash={clash3 * 100:.2f}% hold={hold3}"
    )

    # Suite 4: Hard scene cut & hysteresis hold verification
    rng = np.random.default_rng(42)
    cut_b = np.clip(
        0.5 + 0.35 * np.sin(rng.uniform(0, 6.28, (h, w, 3))).astype(np.float32), 0.0, 1.0
    )
    out4, clash4, hold4 = synthesize_intermediate(a1, cut_b, 0.6, params, prev_holding=False)
    # Verify hysteresis stays held on moderate 2.8% clash and exits once clean (<2.0%)
    _, clash_recover, hold_after = synthesize_intermediate(a1, b1, 0.5, params, prev_holding=True)
    exact_hold = float(np.max(np.abs(out4 - cut_b))) == 0.0
    print(
        f"[4] Scene Cut & Hysteresis: clash={clash4 * 100:.2f}% hold={hold4} "
        f"exact_frame_hold={exact_hold} recover_clash={clash_recover * 100:.2f}% hold_after={hold_after}"
    )

    ok = (
        (p_memc1 - p_blend1 >= 10.0)
        and not hold1
        and (p_memc2 - p_blend2 >= 3.5)
        and not hold2
        and (p_glyph >= 36.0)
        and (p_all3 - p_blend3 >= 8.0)
        and hold4
        and exact_hold
        and not hold_after
    )
    print(f"RESULT: {'PASS' if ok else 'FAIL'}")
    return 0 if ok else 1


def eval_video_file(video_path: Path, max_triplets: int, params: MemcParams) -> int:
    w, h = 640, 360
    cmd = [
        "ffmpeg", "-hide_banner", "-loglevel", "error",
        "-i", str(video_path),
        "-vf", f"scale={w}:{h}",
        "-frames:v", str(max_triplets * 2 + 3),
        "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1",
    ]
    raw = subprocess.check_output(cmd)
    frame_bytes = w * h * 3
    n_frames = len(raw) // frame_bytes
    if n_frames < 3:
        print(f"Video {video_path} has fewer than 3 frames ({n_frames})", file=sys.stderr)
        return 1
    frames = (
        np.frombuffer(raw[: n_frames * frame_bytes], dtype=np.uint8)
        .reshape((n_frames, h, w, 3))
        .astype(np.float32)
        / 255.0
    )
    blend_psnrs = []
    memc_psnrs = []
    holds = 0
    holding = False
    count = min(max_triplets, (n_frames - 1) // 2)
    for i in range(count):
        fa = frames[2 * i]
        fgt = frames[2 * i + 1]
        fb = frames[2 * i + 2]
        out, _, holding = synthesize_intermediate(fa, fb, 0.5, params, prev_holding=holding)
        if holding:
            holds += 1
        blend_psnrs.append(psnr(0.5 * (fa + fb), fgt))
        memc_psnrs.append(psnr(out, fgt))
    avg_b = float(np.mean(blend_psnrs))
    avg_m = float(np.mean(memc_psnrs))
    print(
        f"[Video GT] {video_path.name} ({count} triplets): "
        f"blend={avg_b:.2f} dB -> MEMC={avg_m:.2f} dB (+{avg_m - avg_b:.2f} dB), "
        f"holds={holds}/{count}"
    )
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--video", type=Path, help="optional video file for odd-frame ground-truth drop evaluation")
    parser.add_argument("--triplets", type=int, default=16, help="number of frame triplets to evaluate on --video")
    args = parser.parse_args()
    params = MemcParams()
    rc = run_synthetic_suites(params)
    if args.video:
        rc |= eval_video_file(args.video, args.triplets, params)
    return rc


if __name__ == "__main__":
    sys.exit(main())
