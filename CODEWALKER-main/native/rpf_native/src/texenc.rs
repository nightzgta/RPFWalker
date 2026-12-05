use crate::gentle_worker_count;
use crate::into_boxed_buffer;
use crate::texdec::resize_bgra_bilinear;
use std::slice;

// TextureFormat u32 constants matching CodeWalker.GameFiles.TextureFormat
const FMT_A8R8G8B8: u32 = 21;
const FMT_DXT1: u32 = 0x3154_5844;
const FMT_DXT3: u32 = 0x3354_5844;
const FMT_DXT5: u32 = 0x3554_5844;
const FMT_ATI1: u32 = 0x3149_5441;
const FMT_ATI2: u32 = 0x3249_5441;
const FMT_BC7: u32 = 0x2037_4342;

const PARALLEL_ENCODE_PIXEL_THRESHOLD: usize = 128 * 128;

const BC7_W2: [i32; 4] = [0, 21, 43, 64];
const BC7_W4: [i32; 16] = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

#[inline(always)]
fn extract_block_rgba(src: &[u8], width: usize, height: usize, bx: usize, by: usize) -> [[u8; 4]; 16] {
    let mut block = [[0u8; 4]; 16];
    let base_x = bx * 4;
    let base_y = by * 4;
    for py in 0..4 {
        let sy = (base_y + py).min(height - 1);
        let row_off = sy * width * 4;
        for px in 0..4 {
            let sx = (base_x + px).min(width - 1);
            let o = row_off + sx * 4;
            // BGRA8 input -> [r, g, b, a]
            block[py * 4 + px] = [src[o + 2], src[o + 1], src[o], src[o + 3]];
        }
    }
    block
}

#[inline(always)]
fn pack_rgb565(r: u8, g: u8, b: u8) -> u16 {
    let r5 = ((r as u32 * 31 + 127) / 255) as u16;
    let g6 = ((g as u32 * 63 + 127) / 255) as u16;
    let b5 = ((b as u32 * 31 + 127) / 255) as u16;
    (r5 << 11) | (g6 << 5) | b5
}

#[inline(always)]
fn unpack_rgb565(c: u16) -> [i32; 3] {
    let r5 = ((c >> 11) & 0x1F) as i32;
    let g6 = ((c >> 5) & 0x3F) as i32;
    let b5 = (c & 0x1F) as i32;
    [
        (r5 << 3) | (r5 >> 2),
        (g6 << 2) | (g6 >> 4),
        (b5 << 3) | (b5 >> 2),
    ]
}

#[inline(always)]
fn color_dist_sq(a: [i32; 3], b: [i32; 3]) -> i32 {
    let dr = a[0] - b[0];
    let dg = a[1] - b[1];
    let db = a[2] - b[2];
    dr * dr * 3 + dg * dg * 4 + db * db * 2
}

fn select_endpoints_pca_or_bbox(rgba: &[[u8; 4]; 16], use_alpha_mask: bool) -> ([u8; 3], [u8; 3]) {
    let mut min_c = [255i32; 3];
    let mut max_c = [0i32; 3];
    let mut count = 0i32;
    let mut sum = [0i32; 3];

    for p in rgba {
        if use_alpha_mask && p[3] < 128 {
            continue;
        }
        count += 1;
        for c in 0..3 {
            let v = p[c] as i32;
            sum[c] += v;
            if v < min_c[c] { min_c[c] = v; }
            if v > max_c[c] { max_c[c] = v; }
        }
    }

    if count == 0 {
        return ([0, 0, 0], [0, 0, 0]);
    }
    if min_c == max_c {
        let c = [min_c[0] as u8, min_c[1] as u8, min_c[2] as u8];
        return (c, c);
    }

    // Refine endpoints along main bounding-box diagonal (or covariance sign direction)
    let mean = [sum[0] as f32 / count as f32, sum[1] as f32 / count as f32, sum[2] as f32 / count as f32];
    let mut dir = [(max_c[0] - min_c[0]) as f32, (max_c[1] - min_c[1]) as f32, (max_c[2] - min_c[2]) as f32];
    let mut cov_dir = [0.0f32; 3];
    for p in rgba {
        if use_alpha_mask && p[3] < 128 {
            continue;
        }
        let d = [p[0] as f32 - mean[0], p[1] as f32 - mean[1], p[2] as f32 - mean[2]];
        let dot = d[0] * dir[0] + d[1] * dir[1] + d[2] * dir[2];
        let s = if dot >= 0.0 { 1.0 } else { -1.0 };
        cov_dir[0] += d[0] * s;
        cov_dir[1] += d[1] * s;
        cov_dir[2] += d[2] * s;
    }
    let norm_sq = cov_dir[0] * cov_dir[0] + cov_dir[1] * cov_dir[1] + cov_dir[2] * cov_dir[2];
    if norm_sq > 1e-6 {
        dir = cov_dir;
    }

    let mut min_t = f32::MAX;
    let mut max_t = f32::MIN;
    let mut best_lo = [0u8; 3];
    let mut best_hi = [0u8; 3];
    for p in rgba {
        if use_alpha_mask && p[3] < 128 {
            continue;
        }
        let t = (p[0] as f32 - mean[0]) * dir[0]
            + (p[1] as f32 - mean[1]) * dir[1]
            + (p[2] as f32 - mean[2]) * dir[2];
        if t < min_t {
            min_t = t;
            best_lo = [p[0], p[1], p[2]];
        }
        if t > max_t {
            max_t = t;
            best_hi = [p[0], p[1], p[2]];
        }
    }

    // Apply slight 1/16 inset to minimize quantization error across interpolated points
    let mut hi_out = [0u8; 3];
    let mut lo_out = [0u8; 3];
    for c in 0..3 {
        let diff = best_hi[c] as i32 - best_lo[c] as i32;
        let inset = diff / 16;
        hi_out[c] = (best_hi[c] as i32 - inset).clamp(0, 255) as u8;
        lo_out[c] = (best_lo[c] as i32 + inset).clamp(0, 255) as u8;
    }
    (hi_out, lo_out)
}

fn encode_bc1_block(rgba: &[[u8; 4]; 16], allow_punchthrough: bool) -> [u8; 8] {
    let has_punch = allow_punchthrough && rgba.iter().any(|p| p[3] < 128);
    let (e_hi, e_lo) = select_endpoints_pca_or_bbox(rgba, has_punch);

    let mut c0 = pack_rgb565(e_hi[0], e_hi[1], e_hi[2]);
    let mut c1 = pack_rgb565(e_lo[0], e_lo[1], e_lo[2]);

    if has_punch {
        if c0 > c1 {
            std::mem::swap(&mut c0, &mut c1);
        }
    } else if c0 < c1 {
        std::mem::swap(&mut c0, &mut c1);
    }

    // Refine c0 / c1 by simple least-squares when 4-color opaque mode has distinct endpoints
    if !has_punch && c0 != c1 {
        for _ in 0..2 {
            let p0 = unpack_rgb565(c0);
            let p1 = unpack_rgb565(c1);
            let pal = [
                p0,
                p1,
                [(2 * p0[0] + p1[0]) / 3, (2 * p0[1] + p1[1]) / 3, (2 * p0[2] + p1[2]) / 3],
                [(p0[0] + 2 * p1[0]) / 3, (p0[1] + 2 * p1[1]) / 3, (p0[2] + 2 * p1[2]) / 3],
            ];
            // Weight contributions: w0=3, 2, 1, 0 divided by 3
            let mut sum_a = [0.0f32; 3];
            let mut sum_b = [0.0f32; 3];
            let mut aa = 0.0f32;
            let mut ab = 0.0f32;
            let mut bb = 0.0f32;
            const W0: [f32; 4] = [1.0, 0.0, 2.0 / 3.0, 1.0 / 3.0];
            for px in rgba {
                let target = [px[0] as i32, px[1] as i32, px[2] as i32];
                let mut best_k = 0usize;
                let mut best_d = i32::MAX;
                for (k, &cand) in pal.iter().enumerate() {
                    let d = color_dist_sq(target, cand);
                    if d < best_d {
                        best_d = d;
                        best_k = k;
                    }
                }
                let a = W0[best_k];
                let b = 1.0 - a;
                aa += a * a;
                ab += a * b;
                bb += b * b;
                for ch in 0..3 {
                    sum_a[ch] += a * target[ch] as f32;
                    sum_b[ch] += b * target[ch] as f32;
                }
            }
            let det = aa * bb - ab * ab;
            if det > 1e-4 {
                let inv_det = 1.0 / det;
                let n0r = ((bb * sum_a[0] - ab * sum_b[0]) * inv_det).round().clamp(0.0, 255.0) as u8;
                let n0g = ((bb * sum_a[1] - ab * sum_b[1]) * inv_det).round().clamp(0.0, 255.0) as u8;
                let n0b = ((bb * sum_a[2] - ab * sum_b[2]) * inv_det).round().clamp(0.0, 255.0) as u8;
                let n1r = ((-ab * sum_a[0] + aa * sum_b[0]) * inv_det).round().clamp(0.0, 255.0) as u8;
                let n1g = ((-ab * sum_a[1] + aa * sum_b[1]) * inv_det).round().clamp(0.0, 255.0) as u8;
                let n1b = ((-ab * sum_a[2] + aa * sum_b[2]) * inv_det).round().clamp(0.0, 255.0) as u8;
                let mut nc0 = pack_rgb565(n0r, n0g, n0b);
                let mut nc1 = pack_rgb565(n1r, n1g, n1b);
                if nc0 < nc1 {
                    std::mem::swap(&mut nc0, &mut nc1);
                }
                if nc0 != nc1 {
                    c0 = nc0;
                    c1 = nc1;
                }
            }
        }
    }

    let p0 = unpack_rgb565(c0);
    let p1 = unpack_rgb565(c1);
    let mut indices = 0u32;

    if has_punch {
        let pal = [
            p0,
            p1,
            [(p0[0] + p1[0]) / 2, (p0[1] + p1[1]) / 2, (p0[2] + p1[2]) / 2],
        ];
        for (i, px) in rgba.iter().enumerate() {
            let code = if px[3] < 128 {
                3u32
            } else {
                let target = [px[0] as i32, px[1] as i32, px[2] as i32];
                let mut best_k = 0u32;
                let mut best_d = i32::MAX;
                for (k, &cand) in pal.iter().enumerate() {
                    let d = color_dist_sq(target, cand);
                    if d < best_d {
                        best_d = d;
                        best_k = k as u32;
                    }
                }
                best_k
            };
            indices |= code << (i * 2);
        }
    } else if c0 == c1 {
        // Solid block -> index 0
        indices = 0;
    } else {
        let pal = [
            p0,
            p1,
            [(2 * p0[0] + p1[0]) / 3, (2 * p0[1] + p1[1]) / 3, (2 * p0[2] + p1[2]) / 3],
            [(p0[0] + 2 * p1[0]) / 3, (p0[1] + 2 * p1[1]) / 3, (p0[2] + 2 * p1[2]) / 3],
        ];
        for (i, px) in rgba.iter().enumerate() {
            let target = [px[0] as i32, px[1] as i32, px[2] as i32];
            let mut best_k = 0u32;
            let mut best_d = i32::MAX;
            for (k, &cand) in pal.iter().enumerate() {
                let d = color_dist_sq(target, cand);
                if d < best_d {
                    best_d = d;
                    best_k = k as u32;
                }
            }
            indices |= best_k << (i * 2);
        }
    }

    let mut out = [0u8; 8];
    out[0..2].copy_from_slice(&c0.to_le_bytes());
    out[2..4].copy_from_slice(&c1.to_le_bytes());
    out[4..8].copy_from_slice(&indices.to_le_bytes());
    out
}

fn eval_bc4_endpoints(vals: &[u8; 16], a0: u8, a1: u8) -> (u64, u64) {
    let mut pal = [0u8; 8];
    pal[0] = a0;
    pal[1] = a1;
    if a0 > a1 {
        for k in 2..8usize {
            pal[k] = (((8 - k) * a0 as usize + (k - 1) * a1 as usize) / 7) as u8;
        }
    } else {
        for k in 2..6usize {
            pal[k] = (((6 - k) * a0 as usize + (k - 1) * a1 as usize) / 5) as u8;
        }
        pal[6] = 0;
        pal[7] = 255;
    }

    let mut mask = 0u64;
    let mut err = 0u64;
    for (i, &v) in vals.iter().enumerate() {
        let mut best_k = 0u64;
        let mut best_d = i32::MAX;
        for (k, &pv) in pal.iter().enumerate() {
            let d = (v as i32 - pv as i32).abs();
            if d < best_d {
                best_d = d;
                best_k = k as u64;
                if d == 0 {
                    break;
                }
            }
        }
        err += (best_d as u64) * (best_d as u64);
        mask |= best_k << (i * 3);
    }
    (mask, err)
}

fn encode_bc4_channel_block(vals: [u8; 16]) -> [u8; 8] {
    let mut min_v = 255u8;
    let mut max_v = 0u8;
    let mut min_int = 255u8;
    let mut max_int = 0u8;
    let mut has_extreme = false;

    for &v in &vals {
        if v < min_v { min_v = v; }
        if v > max_v { max_v = v; }
        if v == 0 || v == 255 {
            has_extreme = true;
        } else {
            if v < min_int { min_int = v; }
            if v > max_int { max_int = v; }
        }
    }

    if min_v == max_v {
        return [min_v, min_v, 0, 0, 0, 0, 0, 0];
    }

    // Mode A: 8-level interpolation across [max_v, min_v] (max_v > min_v)
    let mut best_a0 = max_v;
    let mut best_a1 = min_v;
    let (mut best_mask, best_err) = eval_bc4_endpoints(&vals, best_a0, best_a1);

    // Mode B: if extremes (0/255) coexist with interior alpha, test 6-level + {0,255}
    if has_extreme && min_int <= max_int && min_int < max_int {
        let (mask_b, err_b) = eval_bc4_endpoints(&vals, min_int, max_int);
        if err_b < best_err {
            best_a0 = min_int;
            best_a1 = max_int;
            best_mask = mask_b;
        }
    } else if has_extreme && min_int == max_int && min_int > 0 && min_int < 255 {
        let (mask_b, err_b) = eval_bc4_endpoints(&vals, min_int, min_int);
        if err_b < best_err {
            best_a0 = min_int;
            best_a1 = min_int;
            best_mask = mask_b;
        }
    }

    let mut out = [0u8; 8];
    out[0] = best_a0;
    out[1] = best_a1;
    let mb = best_mask.to_le_bytes();
    out[2..8].copy_from_slice(&mb[0..6]);
    out
}

#[inline(always)]
fn push_bits(acc: &mut u128, pos: &mut u32, val: u32, count: u32) {
    *acc |= ((val as u128) & ((1u128 << count) - 1)) << *pos;
    *pos += count;
}

#[inline(always)]
fn unq_bc7_7(val_plus_p: u8) -> i32 {
    // 8-bit endpoint (7 bits + pbit) unquantizes identically to itself per Khronos spec
    val_plus_p as i32
}

fn encode_bc7_mode6(rgba: &[[u8; 4]; 16]) -> ([u8; 16], u64) {
    // Endpoints in RGBA space along principal axis
    let mut min_c = [255i32; 4];
    let mut max_c = [0i32; 4];
    let mut sum = [0i32; 4];
    for p in rgba {
        for ch in 0..4 {
            let v = p[ch] as i32;
            sum[ch] += v;
            if v < min_c[ch] { min_c[ch] = v; }
            if v > max_c[ch] { max_c[ch] = v; }
        }
    }

    let (e0_init, e1_init) = if min_c == max_c {
        let v = [min_c[0] as u8, min_c[1] as u8, min_c[2] as u8, min_c[3] as u8];
        (v, v)
    } else {
        let mean = [sum[0] as f32 / 16.0, sum[1] as f32 / 16.0, sum[2] as f32 / 16.0, sum[3] as f32 / 16.0];
        let dir = [
            (max_c[0] - min_c[0]) as f32,
            (max_c[1] - min_c[1]) as f32,
            (max_c[2] - min_c[2]) as f32,
            (max_c[3] - min_c[3]) as f32,
        ];
        let mut cov = [0.0f32; 4];
        for p in rgba {
            let d = [p[0] as f32 - mean[0], p[1] as f32 - mean[1], p[2] as f32 - mean[2], p[3] as f32 - mean[3]];
            let dot = d[0] * dir[0] + d[1] * dir[1] + d[2] * dir[2] + d[3] * dir[3];
            let s = if dot >= 0.0 { 1.0 } else { -1.0 };
            for ch in 0..4 {
                cov[ch] += d[ch] * s;
            }
        }
        let use_dir = if cov[0] * cov[0] + cov[1] * cov[1] + cov[2] * cov[2] + cov[3] * cov[3] > 1e-6 { cov } else { dir };
        let mut min_t = f32::MAX;
        let mut max_t = f32::MIN;
        let mut lo = rgba[0];
        let mut hi = rgba[0];
        for &p in rgba {
            let t = (p[0] as f32 - mean[0]) * use_dir[0]
                + (p[1] as f32 - mean[1]) * use_dir[1]
                + (p[2] as f32 - mean[2]) * use_dir[2]
                + (p[3] as f32 - mean[3]) * use_dir[3];
            if t < min_t { min_t = t; lo = p; }
            if t > max_t { max_t = t; hi = p; }
        }
        (lo, hi)
    };

    // Test the 4 p-bit pairs (p0, p1) using rounded 7-bit top bits
    let mut best_err = u64::MAX;
    let mut best_ep0 = [0u8; 4];
    let mut best_ep1 = [0u8; 4];
    let mut best_p0 = 0u8;
    let mut best_p1 = 0u8;
    let mut best_idx = [0u8; 16];

    for p0 in 0..=1u8 {
        for p1 in 0..=1u8 {
            let mut c0 = [0u8; 4];
            let mut c1 = [0u8; 4];
            for ch in 0..4 {
                // Closest 8-bit integer with LSB == pbit
                let v0 = ((e0_init[ch] as i32 - p0 as i32 + 1) >> 1).clamp(0, 127) as u8;
                let v1 = ((e1_init[ch] as i32 - p1 as i32 + 1) >> 1).clamp(0, 127) as u8;
                c0[ch] = (v0 << 1) | p0;
                c1[ch] = (v1 << 1) | p1;
            }
            let mut idx = [0u8; 16];
            let mut err = 0u64;
            for (i, px) in rgba.iter().enumerate() {
                let mut bk = 0usize;
                let mut bd = u32::MAX;
                for (k, &w) in BC7_W4.iter().enumerate() {
                    let iw = 64 - w;
                    let r = (iw * unq_bc7_7(c0[0]) + w * unq_bc7_7(c1[0]) + 32) >> 6;
                    let g = (iw * unq_bc7_7(c0[1]) + w * unq_bc7_7(c1[1]) + 32) >> 6;
                    let b = (iw * unq_bc7_7(c0[2]) + w * unq_bc7_7(c1[2]) + 32) >> 6;
                    let a = (iw * unq_bc7_7(c0[3]) + w * unq_bc7_7(c1[3]) + 32) >> 6;
                    let dr = px[0] as i32 - r;
                    let dg = px[1] as i32 - g;
                    let db = px[2] as i32 - b;
                    let da = px[3] as i32 - a;
                    let d = (dr * dr + dg * dg + db * db + da * da) as u32;
                    if d < bd {
                        bd = d;
                        bk = k;
                        if d == 0 {
                            break;
                        }
                    }
                }
                err += bd as u64;
                idx[i] = bk as u8;
            }
            if err < best_err {
                best_err = err;
                best_ep0 = c0;
                best_ep1 = c1;
                best_p0 = p0;
                best_p1 = p1;
                best_idx = idx;
            }
        }
    }

    // Anchor index 0 MSB must be 0 (< 8)
    if best_idx[0] >= 8 {
        std::mem::swap(&mut best_ep0, &mut best_ep1);
        std::mem::swap(&mut best_p0, &mut best_p1);
        for v in &mut best_idx {
            *v = 15 - *v;
        }
    }

    let mut bits = 0u128;
    let mut pos = 0u32;
    push_bits(&mut bits, &mut pos, 0b100_0000, 7); // Mode 6
    for ch in 0..4 {
        push_bits(&mut bits, &mut pos, (best_ep0[ch] >> 1) as u32, 7);
        push_bits(&mut bits, &mut pos, (best_ep1[ch] >> 1) as u32, 7);
    }
    push_bits(&mut bits, &mut pos, best_p0 as u32, 1);
    push_bits(&mut bits, &mut pos, best_p1 as u32, 1);
    push_bits(&mut bits, &mut pos, best_idx[0] as u32, 3);
    for i in 1..16 {
        push_bits(&mut bits, &mut pos, best_idx[i] as u32, 4);
    }
    (bits.to_le_bytes(), best_err)
}

fn encode_bc7_mode5(rgba: &[[u8; 4]; 16]) -> ([u8; 16], u64) {
    let (hi_rgb, lo_rgb) = select_endpoints_pca_or_bbox(rgba, false);
    let mut e0 = [(lo_rgb[0] >> 1), (lo_rgb[1] >> 1), (lo_rgb[2] >> 1)];
    let mut e1 = [(hi_rgb[0] >> 1), (hi_rgb[1] >> 1), (hi_rgb[2] >> 1)];
    let unq = |v7: u8| ((v7 as i32) << 1) | ((v7 as i32) >> 6);

    let mut idx1 = [0u8; 16];
    let mut err_rgb = 0u64;
    for (i, px) in rgba.iter().enumerate() {
        let mut bk = 0usize;
        let mut bd = u32::MAX;
        for (k, &w) in BC7_W2.iter().enumerate() {
            let iw = 64 - w;
            let r = (iw * unq(e0[0]) + w * unq(e1[0]) + 32) >> 6;
            let g = (iw * unq(e0[1]) + w * unq(e1[1]) + 32) >> 6;
            let b = (iw * unq(e0[2]) + w * unq(e1[2]) + 32) >> 6;
            let dr = px[0] as i32 - r;
            let dg = px[1] as i32 - g;
            let db = px[2] as i32 - b;
            let d = (dr * dr + dg * dg + db * db) as u32;
            if d < bd {
                bd = d;
                bk = k;
            }
        }
        err_rgb += bd as u64;
        idx1[i] = bk as u8;
    }
    if idx1[0] >= 2 {
        std::mem::swap(&mut e0, &mut e1);
        for v in &mut idx1 {
            *v = 3 - *v;
        }
    }

    let mut a0 = 255u8;
    let mut a1 = 0u8;
    for px in rgba {
        if px[3] < a0 { a0 = px[3]; }
        if px[3] > a1 { a1 = px[3]; }
    }
    let mut idx2 = [0u8; 16];
    let mut err_a = 0u64;
    for (i, px) in rgba.iter().enumerate() {
        let mut bk = 0usize;
        let mut bd = i32::MAX;
        for (k, &w) in BC7_W2.iter().enumerate() {
            let iw = 64 - w;
            let a = (iw * a0 as i32 + w * a1 as i32 + 32) >> 6;
            let d = (px[3] as i32 - a).abs();
            if d < bd {
                bd = d;
                bk = k;
            }
        }
        err_a += (bd as u64) * (bd as u64);
        idx2[i] = bk as u8;
    }
    if idx2[0] >= 2 {
        std::mem::swap(&mut a0, &mut a1);
        for v in &mut idx2 {
            *v = 3 - *v;
        }
    }

    let mut bits = 0u128;
    let mut pos = 0u32;
    push_bits(&mut bits, &mut pos, 0b10_0000, 6); // Mode 5
    push_bits(&mut bits, &mut pos, 0, 2);         // rotation = 0
    for ch in 0..3 {
        push_bits(&mut bits, &mut pos, e0[ch] as u32, 7);
        push_bits(&mut bits, &mut pos, e1[ch] as u32, 7);
    }
    push_bits(&mut bits, &mut pos, a0 as u32, 8);
    push_bits(&mut bits, &mut pos, a1 as u32, 8);
    push_bits(&mut bits, &mut pos, idx1[0] as u32, 1);
    for i in 1..16 {
        push_bits(&mut bits, &mut pos, idx1[i] as u32, 2);
    }
    push_bits(&mut bits, &mut pos, idx2[0] as u32, 1);
    for i in 1..16 {
        push_bits(&mut bits, &mut pos, idx2[i] as u32, 2);
    }
    (bits.to_le_bytes(), err_rgb + err_a)
}

#[inline(always)]
fn encode_bc7_block(rgba: &[[u8; 4]; 16]) -> [u8; 16] {
    let (b6, e6) = encode_bc7_mode6(rgba);
    if e6 <= 16 {
        return b6;
    }
    let has_alpha_var = rgba.iter().any(|p| p[3] != rgba[0][3]);
    if has_alpha_var {
        let (b5, e5) = encode_bc7_mode5(rgba);
        if e5 < e6 {
            return b5;
        }
    }
    b6
}

fn encode_block_strip(
    format: u32,
    src: &[u8],
    width: usize,
    height: usize,
    block_bytes: usize,
    blocks_x: usize,
    by_start: usize,
    by_end: usize,
    dst_strip: &mut [u8],
) {
    let mut out_off = 0usize;
    for by in by_start..by_end {
        for bx in 0..blocks_x {
            let rgba = extract_block_rgba(src, width, height, bx, by);
            match format {
                FMT_DXT1 => {
                    let blk = encode_bc1_block(&rgba, true);
                    dst_strip[out_off..out_off + 8].copy_from_slice(&blk);
                }
                FMT_DXT3 => {
                    let mut a_bits = 0u64;
                    for (i, px) in rgba.iter().enumerate() {
                        let q = (((px[3] as u32) * 15 + 127) / 255) as u64;
                        a_bits |= (q & 0xF) << (i * 4);
                    }
                    let c_blk = encode_bc1_block(&rgba, false);
                    dst_strip[out_off..out_off + 8].copy_from_slice(&a_bits.to_le_bytes());
                    dst_strip[out_off + 8..out_off + 16].copy_from_slice(&c_blk);
                }
                FMT_DXT5 => {
                    let mut a_vals = [0u8; 16];
                    for i in 0..16 {
                        a_vals[i] = rgba[i][3];
                    }
                    let a_blk = encode_bc4_channel_block(a_vals);
                    let c_blk = encode_bc1_block(&rgba, false);
                    dst_strip[out_off..out_off + 8].copy_from_slice(&a_blk);
                    dst_strip[out_off + 8..out_off + 16].copy_from_slice(&c_blk);
                }
                FMT_ATI1 => {
                    let mut r_vals = [0u8; 16];
                    for i in 0..16 {
                        r_vals[i] = rgba[i][0];
                    }
                    let r_blk = encode_bc4_channel_block(r_vals);
                    dst_strip[out_off..out_off + 8].copy_from_slice(&r_blk);
                }
                FMT_ATI2 => {
                    let mut r_vals = [0u8; 16];
                    let mut g_vals = [0u8; 16];
                    for i in 0..16 {
                        r_vals[i] = rgba[i][0];
                        g_vals[i] = rgba[i][1];
                    }
                    let r_blk = encode_bc4_channel_block(r_vals);
                    let g_blk = encode_bc4_channel_block(g_vals);
                    dst_strip[out_off..out_off + 8].copy_from_slice(&r_blk);
                    dst_strip[out_off + 8..out_off + 16].copy_from_slice(&g_blk);
                }
                FMT_BC7 => {
                    let blk = encode_bc7_block(&rgba);
                    dst_strip[out_off..out_off + 16].copy_from_slice(&blk);
                }
                _ => {}
            }
            out_off += block_bytes;
        }
    }
}

pub fn encoded_slice_len(format: u32, width: usize, height: usize) -> Option<usize> {
    if width == 0 || height == 0 {
        return None;
    }
    match format {
        FMT_A8R8G8B8 => width.checked_mul(height)?.checked_mul(4),
        FMT_DXT1 | FMT_ATI1 => {
            let bx = (width + 3) / 4;
            let by = (height + 3) / 4;
            bx.checked_mul(by)?.checked_mul(8)
        }
        FMT_DXT3 | FMT_DXT5 | FMT_ATI2 | FMT_BC7 => {
            let bx = (width + 3) / 4;
            let by = (height + 3) / 4;
            bx.checked_mul(by)?.checked_mul(16)
        }
        _ => None,
    }
}

pub fn encode_texture_bgra(
    format: u32,
    src: &[u8],
    width: usize,
    height: usize,
    dst: &mut [u8],
) -> Result<usize, ()> {
    if width == 0 || height == 0 {
        return Err(());
    }
    let expected_src = width.checked_mul(height).and_then(|v| v.checked_mul(4)).ok_or(())?;
    if src.len() < expected_src {
        return Err(());
    }
    let needed_dst = encoded_slice_len(format, width, height).ok_or(())?;
    if dst.len() < needed_dst {
        return Err(());
    }

    if format == FMT_A8R8G8B8 {
        dst[..needed_dst].copy_from_slice(&src[..expected_src]);
        return Ok(needed_dst);
    }

    let block_bytes = match format {
        FMT_DXT1 | FMT_ATI1 => 8usize,
        FMT_DXT3 | FMT_DXT5 | FMT_ATI2 | FMT_BC7 => 16usize,
        _ => return Err(()),
    };
    let blocks_x = (width + 3) / 4;
    let blocks_y = (height + 3) / 4;
    let workers = if width * height >= PARALLEL_ENCODE_PIXEL_THRESHOLD && blocks_y >= 8 {
        gentle_worker_count(4).min(blocks_y)
    } else {
        1
    };

    if workers <= 1 {
        encode_block_strip(
            format,
            src,
            width,
            height,
            block_bytes,
            blocks_x,
            0,
            blocks_y,
            &mut dst[..needed_dst],
        );
        return Ok(needed_dst);
    }

    let strip_blocks = (blocks_y + workers - 1) / workers;
    let strip_row_bytes = blocks_x * block_bytes;
    std::thread::scope(|scope| {
        let mut remaining = &mut dst[..needed_dst];
        let mut by_cur = 0usize;
        while by_cur < blocks_y && !remaining.is_empty() {
            let by_end = (by_cur + strip_blocks).min(blocks_y);
            let split_bytes = (by_end - by_cur) * strip_row_bytes;
            let (strip_dst, rest) = remaining.split_at_mut(split_bytes);
            remaining = rest;
            let b_start = by_cur;
            scope.spawn(move || {
                encode_block_strip(
                    format,
                    src,
                    width,
                    height,
                    block_bytes,
                    blocks_x,
                    b_start,
                    by_end,
                    strip_dst,
                );
            });
            by_cur = by_end;
        }
    });

    Ok(needed_dst)
}

fn downsample_box_half(src: &[u8], src_w: usize, src_h: usize) -> (Vec<u8>, usize, usize) {
    let dst_w = (src_w >> 1).max(1);
    let dst_h = (src_h >> 1).max(1);
    let mut dst = vec![0u8; dst_w * dst_h * 4];
    if src_w == dst_w * 2 && src_h == dst_h * 2 {
        let src_stride = src_w * 4;
        for y in 0..dst_h {
            let r0 = (y * 2) * src_stride;
            let r1 = r0 + src_stride;
            let drow = y * dst_w * 4;
            for x in 0..dst_w {
                let s0 = r0 + x * 8;
                let s1 = r1 + x * 8;
                let d = drow + x * 4;
                for ch in 0..4 {
                    let sum = src[s0 + ch] as u32
                        + src[s0 + 4 + ch] as u32
                        + src[s1 + ch] as u32
                        + src[s1 + 4 + ch] as u32;
                    dst[d + ch] = ((sum + 2) >> 2) as u8;
                }
            }
        }
    } else {
        let _ = resize_bgra_bilinear(src, src_w, src_h, &mut dst, dst_w, dst_h);
    }
    (dst, dst_w, dst_h)
}

fn compute_mip_levels(width: usize, height: usize, format: u32, max_mips: usize) -> usize {
    let cap = max_mips.clamp(1, 16);
    let min_dim = if format == FMT_A8R8G8B8 { 1 } else { 4 };
    let mut levels = 1usize;
    while levels < cap {
        let w = width >> levels;
        let h = height >> levels;
        if min_dim > 1 {
            if w < min_dim || h < min_dim {
                break;
            }
        } else if w < 1 && h < 1 {
            break;
        }
        levels += 1;
    }
    levels
}

pub fn encode_mip_chain_bgra(
    format: u32,
    src: &[u8],
    width: usize,
    height: usize,
    max_mips: usize,
) -> Result<(Vec<u8>, usize), ()> {
    if width == 0 || height == 0 {
        return Err(());
    }
    let expected_src = width.checked_mul(height).and_then(|v| v.checked_mul(4)).ok_or(())?;
    if src.len() < expected_src {
        return Err(());
    }
    encoded_slice_len(format, width, height).ok_or(())?;

    let levels = compute_mip_levels(width, height, format, max_mips);
    let mut total_bytes = 0usize;
    for mip in 0..levels {
        let w = (width >> mip).max(1);
        let h = (height >> mip).max(1);
        total_bytes = total_bytes
            .checked_add(encoded_slice_len(format, w, h).ok_or(())?)
            .ok_or(())?;
    }

    let mut out = vec![0u8; total_bytes];
    let mut out_off = 0usize;

    let mut cur_w = width;
    let mut cur_h = height;
    let mut owned_buf: Option<Vec<u8>> = None;

    for mip in 0..levels {
        let slice_len = encoded_slice_len(format, cur_w, cur_h).ok_or(())?;
        let mip_src: &[u8] = match &owned_buf {
            Some(v) => v.as_slice(),
            None => &src[..expected_src],
        };
        encode_texture_bgra(
            format,
            mip_src,
            cur_w,
            cur_h,
            &mut out[out_off..out_off + slice_len],
        )?;
        out_off += slice_len;
        if mip + 1 < levels {
            let (next_buf, nw, nh) = downsample_box_half(mip_src, cur_w, cur_h);
            owned_buf = Some(next_buf);
            cur_w = nw;
            cur_h = nh;
        }
    }

    Ok((out, levels))
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_encode_texture_bgra(
    format: u32,
    src_ptr: *const u8,
    width: u32,
    height: u32,
    dst_ptr: *mut u8,
    dst_len: usize,
) -> i32 {
    if src_ptr.is_null() || dst_ptr.is_null() || width == 0 || height == 0 {
        return 1;
    }
    let w = width as usize;
    let h = height as usize;
    let Some(src_len) = w.checked_mul(h).and_then(|v| v.checked_mul(4)) else {
        return 1;
    };
    let src = slice::from_raw_parts(src_ptr, src_len);
    let dst = slice::from_raw_parts_mut(dst_ptr, dst_len);
    match encode_texture_bgra(format, src, w, h, dst) {
        Ok(_) => 0,
        Err(_) => 4,
    }
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_encode_mip_chain_bgra(
    format: u32,
    src_ptr: *const u8,
    width: u32,
    height: u32,
    max_mips: u32,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
    out_levels: *mut u32,
) -> i32 {
    if src_ptr.is_null() || out_ptr.is_null() || out_len.is_null() || width == 0 || height == 0 {
        return 1;
    }
    let w = width as usize;
    let h = height as usize;
    let Some(src_len) = w.checked_mul(h).and_then(|v| v.checked_mul(4)) else {
        return 1;
    };
    let src = slice::from_raw_parts(src_ptr, src_len);
    match encode_mip_chain_bgra(format, src, w, h, max_mips as usize) {
        Ok((payload, levels)) => {
            if !out_levels.is_null() {
                *out_levels = levels as u32;
            }
            into_boxed_buffer(payload, out_ptr, out_len)
        }
        Err(_) => 4,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::texdec::decode_texture_bgra;

    #[test]
    fn encode_decode_roundtrip_all_formats() {
        // 8x8 BGRA smooth correlated gradient + alpha edge (models realistic textured surface)
        let w = 8usize;
        let h = 8usize;
        let mut src = vec![0u8; w * h * 4];
        for y in 0..h {
            for x in 0..w {
                let o = (y * w + x) * 4;
                let t = ((x + y) * 16).min(255) as u8;
                src[o] = t;                         // B
                src[o + 1] = t.saturating_add(16);  // G
                src[o + 2] = 255 - t;               // R
                src[o + 3] = if x < 2 { 255 } else { 200 };
            }
        }

        for fmt in [FMT_DXT1, FMT_DXT3, FMT_DXT5, FMT_ATI1, FMT_ATI2, FMT_BC7] {
            let (chain, levels) = encode_mip_chain_bgra(fmt, &src, w, h, 9).unwrap();
            assert_eq!(levels, 2); // 8x8 -> 4x4
            let slice0 = encoded_slice_len(fmt, w, h).unwrap();
            let mut decoded = vec![0u8; w * h * 4];
            decode_texture_bgra(fmt, &chain[..slice0], w, h, &mut decoded).unwrap();

            let mut max_diff = 0i32;
            for i in 0..(w * h) {
                let o = i * 4;
                match fmt {
                    FMT_ATI1 => {
                        max_diff = max_diff.max((src[o + 2] as i32 - decoded[o + 2] as i32).abs());
                    }
                    FMT_ATI2 => {
                        max_diff = max_diff.max((src[o + 2] as i32 - decoded[o + 2] as i32).abs());
                        max_diff = max_diff.max((src[o + 1] as i32 - decoded[o + 1] as i32).abs());
                    }
                    _ => {
                        for ch in 0..3 {
                            max_diff = max_diff.max((src[o + ch] as i32 - decoded[o + ch] as i32).abs());
                        }
                        if fmt != FMT_DXT1 {
                            max_diff = max_diff.max((src[o + 3] as i32 - decoded[o + 3] as i32).abs());
                        }
                    }
                }
            }
            assert!(max_diff <= 16, "Format 0x{:X} had max_diff={}", fmt, max_diff);
        }
    }
}
