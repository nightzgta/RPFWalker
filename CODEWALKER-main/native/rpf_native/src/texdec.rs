use crate::gentle_worker_count;
use std::slice;

// TextureFormat u32 constants matching CodeWalker.GameFiles.TextureFormat
const FMT_A8R8G8B8: u32 = 21;
const FMT_X8R8G8B8: u32 = 22;
const FMT_A1R5G5B5: u32 = 25;
const FMT_A8: u32 = 28;
const FMT_A8B8G8R8: u32 = 32;
const FMT_L8: u32 = 50;
const FMT_DXT1: u32 = 0x3154_5844;
const FMT_DXT3: u32 = 0x3354_5844;
const FMT_DXT5: u32 = 0x3554_5844;
const FMT_ATI1: u32 = 0x3149_5441;
const FMT_ATI2: u32 = 0x3249_5441;
const FMT_BC7: u32 = 0x2037_4342;

const PARALLEL_PIXEL_THRESHOLD: usize = 256 * 256;

#[inline(always)]
fn unpack_rgb565(c: u16) -> (u8, u8, u8) {
    let r5 = ((c >> 11) & 0x1F) as u32;
    let g6 = ((c >> 5) & 0x3F) as u32;
    let b5 = (c & 0x1F) as u32;
    let r = ((r5 << 3) | (r5 >> 2)) as u8;
    let g = ((g6 << 2) | (g6 >> 4)) as u8;
    let b = ((b5 << 3) | (b5 >> 2)) as u8;
    (r, g, b)
}

#[inline(always)]
fn interpolate_6bit(a0: u8, a1: u8, code: u32) -> u8 {
    match code {
        0 => a0,
        1 => a1,
        _ if a0 > a1 => {
            (((8 - code) * (a0 as u32) + (code - 1) * (a1 as u32)) / 7) as u8
        }
        6 => 0,
        7 => 255,
        _ => (((6 - code) * (a0 as u32) + (code - 1) * (a1 as u32)) / 5) as u8,
    }
}

#[inline(always)]
fn read_48bits_le(src: &[u8]) -> u64 {
    (src[0] as u64)
        | ((src[1] as u64) << 8)
        | ((src[2] as u64) << 16)
        | ((src[3] as u64) << 24)
        | ((src[4] as u64) << 32)
        | ((src[5] as u64) << 40)
}

#[inline(always)]
fn decode_bc1_block_bgra(
    block: &[u8],
    bx: usize,
    by: usize,
    width: usize,
    height: usize,
    dst: &mut [u8],
    y_base: usize,
) {
    let c0 = u16::from_le_bytes([block[0], block[1]]);
    let c1 = u16::from_le_bytes([block[2], block[3]]);
    let bits = u32::from_le_bytes([block[4], block[5], block[6], block[7]]);
    let (r0, g0, b0) = unpack_rgb565(c0);
    let (r1, g1, b1) = unpack_rgb565(c1);

    let mut pal = [[0u8; 4]; 4];
    pal[0] = [b0, g0, r0, 255];
    pal[1] = [b1, g1, r1, 255];
    if c0 > c1 {
        pal[2] = [
            ((2 * b0 as u32 + b1 as u32) / 3) as u8,
            ((2 * g0 as u32 + g1 as u32) / 3) as u8,
            ((2 * r0 as u32 + r1 as u32) / 3) as u8,
            255,
        ];
        pal[3] = [
            ((b0 as u32 + 2 * b1 as u32) / 3) as u8,
            ((g0 as u32 + 2 * g1 as u32) / 3) as u8,
            ((r0 as u32 + 2 * r1 as u32) / 3) as u8,
            255,
        ];
    } else {
        pal[2] = [
            ((b0 as u32 + b1 as u32) / 2) as u8,
            ((g0 as u32 + g1 as u32) / 2) as u8,
            ((r0 as u32 + r1 as u32) / 2) as u8,
            255,
        ];
        pal[3] = [0, 0, 0, 0];
    }

    let max_py = (height - by * 4).min(4);
    let max_px = (width - bx * 4).min(4);
    for py in 0..max_py {
        let row_y = by * 4 + py - y_base;
        let row_off = (row_y * width + bx * 4) * 4;
        for px in 0..max_px {
            let idx = ((bits >> ((py * 4 + px) * 2)) & 3) as usize;
            dst[row_off + px * 4..row_off + px * 4 + 4].copy_from_slice(&pal[idx]);
        }
    }
}

#[inline(always)]
fn decode_bc2_block_bgra(
    block: &[u8],
    bx: usize,
    by: usize,
    width: usize,
    height: usize,
    dst: &mut [u8],
    y_base: usize,
) {
    let alpha_bits = u64::from_le_bytes(block[0..8].try_into().unwrap());
    let c0 = u16::from_le_bytes([block[8], block[9]]);
    let c1 = u16::from_le_bytes([block[10], block[11]]);
    let bits = u32::from_le_bytes([block[12], block[13], block[14], block[15]]);
    let (r0, g0, b0) = unpack_rgb565(c0);
    let (r1, g1, b1) = unpack_rgb565(c1);

    let pal = [
        [b0, g0, r0],
        [b1, g1, r1],
        [
            ((2 * b0 as u32 + b1 as u32) / 3) as u8,
            ((2 * g0 as u32 + g1 as u32) / 3) as u8,
            ((2 * r0 as u32 + r1 as u32) / 3) as u8,
        ],
        [
            ((b0 as u32 + 2 * b1 as u32) / 3) as u8,
            ((g0 as u32 + 2 * g1 as u32) / 3) as u8,
            ((r0 as u32 + 2 * r1 as u32) / 3) as u8,
        ],
    ];

    let max_py = (height - by * 4).min(4);
    let max_px = (width - bx * 4).min(4);
    for py in 0..max_py {
        let row_y = by * 4 + py - y_base;
        let row_off = (row_y * width + bx * 4) * 4;
        for px in 0..max_px {
            let p_idx = py * 4 + px;
            let c_idx = ((bits >> (p_idx * 2)) & 3) as usize;
            let a4 = ((alpha_bits >> (p_idx * 4)) & 0xF) as u8;
            let a = (a4 << 4) | a4;
            let o = row_off + px * 4;
            dst[o] = pal[c_idx][0];
            dst[o + 1] = pal[c_idx][1];
            dst[o + 2] = pal[c_idx][2];
            dst[o + 3] = a;
        }
    }
}

#[inline(always)]
fn decode_bc3_block_bgra(
    block: &[u8],
    bx: usize,
    by: usize,
    width: usize,
    height: usize,
    dst: &mut [u8],
    y_base: usize,
) {
    let a0 = block[0];
    let a1 = block[1];
    let a_mask = read_48bits_le(&block[2..8]);
    let c0 = u16::from_le_bytes([block[8], block[9]]);
    let c1 = u16::from_le_bytes([block[10], block[11]]);
    let bits = u32::from_le_bytes([block[12], block[13], block[14], block[15]]);
    let (r0, g0, b0) = unpack_rgb565(c0);
    let (r1, g1, b1) = unpack_rgb565(c1);

    let pal = [
        [b0, g0, r0],
        [b1, g1, r1],
        [
            ((2 * b0 as u32 + b1 as u32) / 3) as u8,
            ((2 * g0 as u32 + g1 as u32) / 3) as u8,
            ((2 * r0 as u32 + r1 as u32) / 3) as u8,
        ],
        [
            ((b0 as u32 + 2 * b1 as u32) / 3) as u8,
            ((g0 as u32 + 2 * g1 as u32) / 3) as u8,
            ((r0 as u32 + 2 * r1 as u32) / 3) as u8,
        ],
    ];

    let max_py = (height - by * 4).min(4);
    let max_px = (width - bx * 4).min(4);
    for py in 0..max_py {
        let row_y = by * 4 + py - y_base;
        let row_off = (row_y * width + bx * 4) * 4;
        for px in 0..max_px {
            let p_idx = py * 4 + px;
            let c_idx = ((bits >> (p_idx * 2)) & 3) as usize;
            let a_code = ((a_mask >> (p_idx * 3)) & 7) as u32;
            let a = interpolate_6bit(a0, a1, a_code);
            let o = row_off + px * 4;
            dst[o] = pal[c_idx][0];
            dst[o + 1] = pal[c_idx][1];
            dst[o + 2] = pal[c_idx][2];
            dst[o + 3] = a;
        }
    }
}

#[inline(always)]
fn decode_bc4_block_bgra(
    block: &[u8],
    bx: usize,
    by: usize,
    width: usize,
    height: usize,
    dst: &mut [u8],
    y_base: usize,
) {
    let r0 = block[0];
    let r1 = block[1];
    let r_mask = read_48bits_le(&block[2..8]);
    let max_py = (height - by * 4).min(4);
    let max_px = (width - bx * 4).min(4);
    for py in 0..max_py {
        let row_y = by * 4 + py - y_base;
        let row_off = (row_y * width + bx * 4) * 4;
        for px in 0..max_px {
            let p_idx = py * 4 + px;
            let r_code = ((r_mask >> (p_idx * 3)) & 7) as u32;
            let r = interpolate_6bit(r0, r1, r_code);
            let o = row_off + px * 4;
            dst[o] = 0;
            dst[o + 1] = 0;
            dst[o + 2] = r;
            dst[o + 3] = 255;
        }
    }
}

#[inline(always)]
fn decode_bc5_block_bgra(
    block: &[u8],
    bx: usize,
    by: usize,
    width: usize,
    height: usize,
    dst: &mut [u8],
    y_base: usize,
) {
    let r0 = block[0];
    let r1 = block[1];
    let r_mask = read_48bits_le(&block[2..8]);
    let g0 = block[8];
    let g1 = block[9];
    let g_mask = read_48bits_le(&block[10..16]);

    let max_py = (height - by * 4).min(4);
    let max_px = (width - bx * 4).min(4);
    for py in 0..max_py {
        let row_y = by * 4 + py - y_base;
        let row_off = (row_y * width + bx * 4) * 4;
        for px in 0..max_px {
            let p_idx = py * 4 + px;
            let r = interpolate_6bit(r0, r1, ((r_mask >> (p_idx * 3)) & 7) as u32);
            let g = interpolate_6bit(g0, g1, ((g_mask >> (p_idx * 3)) & 7) as u32);
            let o = row_off + px * 4;
            dst[o] = 0;
            dst[o + 1] = g;
            dst[o + 2] = r;
            dst[o + 3] = 255;
        }
    }
}

// ============================================================================
// Complete Khronos BPTC / BC7 8-mode Decoder -> BGRA8
// ============================================================================

struct Bc7Mode {
    subsets: u8,
    part_bits: u8,
    rot_bits: u8,
    idx_sel_bits: u8,
    color_bits: u8,
    alpha_bits: u8,
    endpoint_pbits: u8,
    shared_pbits: u8,
    idx_bits: u8,
    idx2_bits: u8,
}

const BC7_MODES: [Bc7Mode; 8] = [
    Bc7Mode { subsets: 3, part_bits: 4, rot_bits: 0, idx_sel_bits: 0, color_bits: 4, alpha_bits: 0, endpoint_pbits: 1, shared_pbits: 0, idx_bits: 3, idx2_bits: 0 },
    Bc7Mode { subsets: 2, part_bits: 6, rot_bits: 0, idx_sel_bits: 0, color_bits: 6, alpha_bits: 0, endpoint_pbits: 0, shared_pbits: 1, idx_bits: 3, idx2_bits: 0 },
    Bc7Mode { subsets: 3, part_bits: 6, rot_bits: 0, idx_sel_bits: 0, color_bits: 5, alpha_bits: 0, endpoint_pbits: 0, shared_pbits: 0, idx_bits: 2, idx2_bits: 0 },
    Bc7Mode { subsets: 2, part_bits: 6, rot_bits: 0, idx_sel_bits: 0, color_bits: 7, alpha_bits: 0, endpoint_pbits: 1, shared_pbits: 0, idx_bits: 2, idx2_bits: 0 },
    Bc7Mode { subsets: 1, part_bits: 0, rot_bits: 2, idx_sel_bits: 1, color_bits: 5, alpha_bits: 6, endpoint_pbits: 0, shared_pbits: 0, idx_bits: 2, idx2_bits: 3 },
    Bc7Mode { subsets: 1, part_bits: 0, rot_bits: 2, idx_sel_bits: 0, color_bits: 7, alpha_bits: 8, endpoint_pbits: 0, shared_pbits: 0, idx_bits: 2, idx2_bits: 2 },
    Bc7Mode { subsets: 1, part_bits: 0, rot_bits: 0, idx_sel_bits: 0, color_bits: 7, alpha_bits: 7, endpoint_pbits: 1, shared_pbits: 0, idx_bits: 4, idx2_bits: 0 },
    Bc7Mode { subsets: 2, part_bits: 6, rot_bits: 0, idx_sel_bits: 0, color_bits: 5, alpha_bits: 5, endpoint_pbits: 1, shared_pbits: 0, idx_bits: 2, idx2_bits: 0 },
];

const BC7_WEIGHTS2: [u16; 4] = [0, 21, 43, 64];
const BC7_WEIGHTS3: [u16; 8] = [0, 9, 18, 27, 37, 46, 55, 64];
const BC7_WEIGHTS4: [u16; 16] = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

const BC7_PART_2: [[u8; 16]; 64] = [
    [0,0,1,1,0,0,1,1,0,0,1,1,0,0,1,1], [0,0,0,1,0,0,0,1,0,0,0,1,0,0,0,1],
    [0,1,1,1,0,1,1,1,0,1,1,1,0,1,1,1], [0,0,0,1,0,0,1,1,0,0,1,1,0,1,1,1],
    [0,0,0,0,0,0,0,1,0,0,0,1,0,0,1,1], [0,0,1,1,0,1,1,1,0,1,1,1,1,1,1,1],
    [0,0,0,1,0,0,1,1,0,1,1,1,1,1,1,1], [0,0,0,0,0,0,0,1,0,0,1,1,0,1,1,1],
    [0,0,0,0,0,0,0,0,0,0,0,1,0,0,1,1], [0,0,1,1,0,1,1,1,1,1,1,1,1,1,1,1],
    [0,0,0,0,0,0,0,1,0,1,1,1,1,1,1,1], [0,0,0,0,0,0,0,0,0,0,0,1,0,1,1,1],
    [0,0,0,1,0,1,1,1,1,1,1,1,1,1,1,1], [0,0,0,0,0,0,0,0,1,1,1,1,1,1,1,1],
    [0,0,0,0,1,1,1,1,1,1,1,1,1,1,1,1], [0,0,0,0,0,0,0,0,0,0,0,0,1,1,1,1],
    [0,0,0,0,1,0,0,0,1,1,1,0,1,1,1,1], [0,1,1,1,0,0,0,1,0,0,0,0,0,0,0,0],
    [0,0,0,0,0,0,0,0,1,0,0,0,1,1,1,0], [0,1,1,1,0,0,1,1,0,0,0,1,0,0,0,0],
    [0,0,1,1,0,0,0,1,0,0,0,0,0,0,0,0], [0,0,0,0,1,0,0,0,1,1,0,0,1,1,1,0],
    [0,0,0,0,0,0,0,0,1,0,0,0,1,1,0,0], [0,1,1,1,0,0,1,1,0,0,1,1,0,0,0,1],
    [0,0,1,1,0,0,0,1,0,0,0,1,0,0,0,0], [0,0,0,0,1,0,0,0,1,0,0,0,1,1,0,0],
    [0,1,1,0,0,1,1,0,0,1,1,0,0,1,1,0], [0,0,1,1,0,1,1,0,0,1,1,0,1,1,0,0],
    [0,0,0,1,0,1,1,1,1,1,1,0,1,0,0,0], [0,0,0,0,1,1,1,1,1,1,1,1,0,0,0,0],
    [0,1,1,1,0,0,0,1,1,0,0,0,1,1,1,0], [0,0,1,1,1,0,0,1,1,0,0,1,1,1,0,0],
    [0,1,0,1,0,1,0,1,0,1,0,1,0,1,0,1], [0,0,0,0,1,1,1,1,0,0,0,0,1,1,1,1],
    [0,1,0,1,1,0,1,0,0,1,0,1,1,0,1,0], [0,0,1,1,0,0,1,1,1,1,0,0,1,1,0,0],
    [0,0,1,1,1,1,0,0,0,0,1,1,1,1,0,0], [0,1,0,1,0,1,0,1,1,0,1,0,1,0,1,0],
    [0,1,1,0,1,0,0,1,0,1,1,0,1,0,0,1], [0,1,0,1,1,0,1,0,1,0,1,0,0,1,0,1],
    [0,1,1,1,0,0,1,1,1,1,0,0,1,1,1,0], [0,0,0,1,0,0,1,1,1,1,0,0,1,0,0,0],
    [0,0,1,1,0,0,1,0,0,1,0,0,1,1,0,0], [0,0,1,1,1,0,1,1,1,1,0,1,1,1,0,0],
    [0,1,1,0,1,0,0,1,1,0,0,1,0,1,1,0], [0,0,1,1,1,1,0,0,1,1,0,0,0,0,1,1],
    [0,1,1,0,0,1,1,0,1,0,0,1,1,0,0,1], [0,0,0,0,0,1,1,0,0,1,1,0,0,0,0,0],
    [0,1,0,0,1,1,1,0,0,1,0,0,0,0,0,0], [0,0,1,0,0,1,1,1,0,0,1,0,0,0,0,0],
    [0,0,0,0,0,0,1,0,0,1,1,1,0,0,1,0], [0,0,0,0,0,1,0,0,1,1,1,0,0,1,0,0],
    [0,1,1,0,1,1,0,0,1,0,0,1,0,0,1,1], [0,0,1,1,0,1,1,0,1,1,0,0,1,0,0,1],
    [0,1,1,0,0,0,1,1,1,0,0,1,1,1,0,0], [0,0,1,1,1,0,0,1,1,1,0,0,0,1,1,0],
    [0,1,1,0,1,1,0,0,1,1,0,0,1,0,0,1], [0,1,1,0,0,0,1,1,0,0,1,1,1,0,0,1],
    [0,1,1,1,1,1,1,0,1,0,0,0,0,0,0,1], [0,0,0,1,1,0,0,0,1,1,1,0,0,1,1,1],
    [0,0,0,0,1,1,1,1,0,0,1,1,0,0,1,1], [0,0,1,1,0,0,1,1,1,1,1,1,0,0,0,0],
    [0,0,1,0,0,0,1,0,1,1,1,0,1,1,1,0], [0,1,0,0,0,1,0,0,0,1,1,1,0,1,1,1],
];

const BC7_PART_3: [[u8; 16]; 64] = [
    [0,0,1,1,0,0,1,1,0,2,2,1,2,2,2,2], [0,0,0,1,0,0,1,1,2,2,1,1,2,2,2,1],
    [0,0,0,0,2,0,0,1,2,2,1,1,2,2,1,1], [0,2,2,2,0,0,2,2,0,0,1,1,0,1,1,1],
    [0,0,0,0,0,0,0,0,1,1,2,2,1,1,2,2], [0,0,1,1,0,0,1,1,0,0,2,2,0,0,2,2],
    [0,0,2,2,0,0,2,2,1,1,1,1,1,1,1,1], [0,0,1,1,0,0,1,1,2,2,1,1,2,2,1,1],
    [0,0,0,0,0,0,0,0,1,1,1,1,2,2,2,2], [0,0,0,0,1,1,1,1,1,1,1,1,2,2,2,2],
    [0,0,0,0,1,1,1,1,2,2,2,2,2,2,2,2], [0,0,1,2,0,0,1,2,0,0,1,2,0,0,1,2],
    [0,1,1,2,0,1,1,2,0,1,1,2,0,1,1,2], [0,1,2,2,0,1,2,2,0,1,2,2,0,1,2,2],
    [0,0,1,1,0,1,1,2,1,1,2,2,1,2,2,2], [0,0,1,1,2,0,0,1,2,2,0,0,2,2,2,0],
    [0,0,0,1,0,0,1,1,0,1,1,2,1,1,2,2], [0,1,1,1,0,0,1,1,2,0,0,1,2,2,0,0],
    [0,0,0,0,1,1,2,2,1,1,2,2,1,1,2,2], [0,0,2,2,0,0,2,2,0,0,2,2,1,1,1,1],
    [0,1,1,1,0,1,1,1,0,2,2,2,0,2,2,2], [0,0,0,1,0,0,0,1,2,2,2,1,2,2,2,1],
    [0,0,0,0,0,0,1,1,0,1,2,2,0,1,2,2], [0,0,0,0,1,1,0,0,2,2,1,0,2,2,1,0],
    [0,1,2,2,0,1,2,2,0,0,1,1,0,0,0,0], [0,0,1,2,0,0,1,2,1,1,2,2,2,2,2,2],
    [0,1,1,0,1,2,2,1,1,2,2,1,0,1,1,0], [0,0,0,0,0,1,1,0,1,2,2,1,1,2,2,1],
    [0,0,2,2,1,1,0,2,1,1,0,2,0,0,2,2], [0,1,1,0,0,1,1,0,2,0,0,2,2,2,2,2],
    [0,0,1,1,0,1,2,2,0,1,2,2,0,0,1,1], [0,0,0,0,2,0,0,0,2,2,1,1,2,2,2,1],
    [0,0,0,0,0,0,0,2,1,1,2,2,1,2,2,2], [0,2,2,2,0,0,2,2,0,0,1,2,0,0,1,1],
    [0,0,1,1,0,0,1,2,0,0,2,2,0,2,2,2], [0,1,2,0,0,1,2,0,0,1,2,0,0,1,2,0],
    [0,0,0,0,1,1,1,1,2,2,2,2,0,0,0,0], [0,1,2,0,1,2,0,1,2,0,1,2,0,1,2,0],
    [0,1,2,0,2,0,1,2,1,2,0,1,0,1,2,0], [0,0,1,1,2,2,0,0,1,1,2,2,0,0,1,1],
    [0,0,1,1,1,1,2,2,2,2,0,0,0,0,1,1], [0,1,0,1,0,1,0,1,2,2,2,2,2,2,2,2],
    [0,0,0,0,0,0,0,0,2,1,2,1,2,1,2,1], [0,0,2,2,1,1,2,2,0,0,2,2,1,1,2,2],
    [0,0,2,2,0,0,1,1,0,0,2,2,0,0,1,1], [0,2,2,0,1,2,2,1,0,2,2,0,1,2,2,1],
    [0,1,0,1,2,2,2,2,2,2,2,2,0,1,0,1], [0,0,0,0,2,1,2,1,2,1,2,1,2,1,2,1],
    [0,1,0,1,0,1,0,1,0,1,0,1,2,2,2,2], [0,2,2,2,0,1,1,1,0,2,2,2,0,1,1,1],
    [0,0,0,2,1,1,1,2,0,0,0,2,1,1,1,2], [0,0,0,0,2,1,1,2,2,1,1,2,2,1,1,2],
    [0,2,2,2,0,1,1,1,0,1,1,1,0,2,2,2], [0,0,0,2,1,1,1,2,1,1,1,2,0,0,0,2],
    [0,1,1,0,0,1,1,0,0,1,1,0,2,2,2,2], [0,0,0,0,0,0,0,0,2,1,1,2,2,1,1,2],
    [0,1,1,0,0,1,1,0,2,2,2,2,2,2,2,2], [0,0,2,2,0,0,1,1,0,0,1,1,0,0,2,2],
    [0,0,2,2,1,1,2,2,1,1,2,2,0,0,2,2], [0,0,0,0,0,0,0,0,0,0,0,0,2,1,1,2],
    [0,0,0,2,0,0,0,1,0,0,0,2,0,0,0,1], [0,2,2,2,1,2,2,2,0,2,2,2,1,2,2,2],
    [0,1,0,1,2,2,2,2,2,2,2,2,2,2,2,2], [0,1,1,1,2,0,1,1,2,2,0,1,2,2,2,0],
];

const BC7_ANCHOR_2: [u8; 64] = [
    15,15,15,15,15,15,15,15, 15,15,15,15,15,15,15,15,
    15,2,8,2,2,8,8,15, 2,8,2,2,8,8,2,2,
    15,15,6,8,2,8,15,15, 2,8,2,2,2,15,15,6,
    6,2,6,8,15,15,2,2, 15,15,15,15,15,2,2,15,
];

const BC7_ANCHOR_3A: [u8; 64] = [
    3,3,15,15,8,3,15,15, 8,8,6,6,6,5,3,3,
    3,3,8,15,3,3,6,10, 5,8,8,6,8,5,15,15,
    8,15,3,5,6,10,8,15, 15,3,15,5,15,15,15,15,
    3,15,5,5,5,8,5,10, 5,10,8,13,15,12,3,3,
];

const BC7_ANCHOR_3B: [u8; 64] = [
    15,8,8,3,15,15,3,8, 15,15,15,15,15,15,15,8,
    15,8,15,3,15,8,15,8, 3,15,6,10,15,15,10,8,
    15,3,15,10,10,8,9,10, 6,15,8,15,3,6,6,8,
    15,3,15,15,15,15,15,15, 15,15,15,15,3,15,15,8,
];

#[inline(always)]
fn read_bits_u128(val: u128, pos: &mut u32, count: u8) -> u32 {
    if count == 0 {
        return 0;
    }
    let mask = ((1u128 << count) - 1) as u128;
    let res = ((val >> *pos) & mask) as u32;
    *pos += count as u32;
    res
}

#[inline(always)]
fn unquantize_bc7(v: u8, bits: u8) -> u8 {
    // Mode 6 endpoints already contain all eight bits, including the p-bit.
    if bits == 8 {
        return v;
    }
    let shift = 8 - bits;
    let base = v << shift;
    base | (base >> bits)
}

#[inline(always)]
fn decode_bc7_block_bgra(
    block: &[u8],
    bx: usize,
    by: usize,
    width: usize,
    height: usize,
    dst: &mut [u8],
    y_base: usize,
) {
    let bits = u128::from_le_bytes(block[0..16].try_into().unwrap());
    let mode_tz = (bits as u32 & 0xFF).trailing_zeros();
    if mode_tz >= 8 {
        // Reserved mode -> opaque black zeroed per spec
        let max_py = (height - by * 4).min(4);
        let max_px = (width - bx * 4).min(4);
        for py in 0..max_py {
            let row_y = by * 4 + py - y_base;
            let row_off = (row_y * width + bx * 4) * 4;
            for px in 0..max_px {
                let o = row_off + px * 4;
                dst[o] = 0;
                dst[o + 1] = 0;
                dst[o + 2] = 0;
                dst[o + 3] = 0;
            }
        }
        return;
    }

    let mode = &BC7_MODES[mode_tz as usize];
    let mut pos: u32 = mode_tz + 1;
    let part = read_bits_u128(bits, &mut pos, mode.part_bits) as usize;
    let rot = read_bits_u128(bits, &mut pos, mode.rot_bits);
    let idx_sel = read_bits_u128(bits, &mut pos, mode.idx_sel_bits);

    let subsets = mode.subsets as usize;
    let num_endpoints = subsets * 2;
    let mut ep_r = [0u8; 6];
    let mut ep_g = [0u8; 6];
    let mut ep_b = [0u8; 6];
    let mut ep_a = [255u8; 6];

    for e in 0..num_endpoints {
        ep_r[e] = read_bits_u128(bits, &mut pos, mode.color_bits) as u8;
    }
    for e in 0..num_endpoints {
        ep_g[e] = read_bits_u128(bits, &mut pos, mode.color_bits) as u8;
    }
    for e in 0..num_endpoints {
        ep_b[e] = read_bits_u128(bits, &mut pos, mode.color_bits) as u8;
    }
    if mode.alpha_bits > 0 {
        for e in 0..num_endpoints {
            ep_a[e] = read_bits_u128(bits, &mut pos, mode.alpha_bits) as u8;
        }
    }

    let mut color_total_bits = mode.color_bits;
    let mut alpha_total_bits = mode.alpha_bits;
    if mode.endpoint_pbits > 0 {
        for e in 0..num_endpoints {
            let p = read_bits_u128(bits, &mut pos, 1) as u8;
            ep_r[e] = (ep_r[e] << 1) | p;
            ep_g[e] = (ep_g[e] << 1) | p;
            ep_b[e] = (ep_b[e] << 1) | p;
            if mode.alpha_bits > 0 {
                ep_a[e] = (ep_a[e] << 1) | p;
            }
        }
        color_total_bits += 1;
        if mode.alpha_bits > 0 {
            alpha_total_bits += 1;
        }
    } else if mode.shared_pbits > 0 {
        for s in 0..subsets {
            let p = read_bits_u128(bits, &mut pos, 1) as u8;
            for e in [s * 2, s * 2 + 1] {
                ep_r[e] = (ep_r[e] << 1) | p;
                ep_g[e] = (ep_g[e] << 1) | p;
                ep_b[e] = (ep_b[e] << 1) | p;
            }
        }
        color_total_bits += 1;
    }

    for e in 0..num_endpoints {
        ep_r[e] = unquantize_bc7(ep_r[e], color_total_bits);
        ep_g[e] = unquantize_bc7(ep_g[e], color_total_bits);
        ep_b[e] = unquantize_bc7(ep_b[e], color_total_bits);
        if mode.alpha_bits > 0 {
            ep_a[e] = unquantize_bc7(ep_a[e], alpha_total_bits);
        } else {
            ep_a[e] = 255;
        }
    }

    let mut idx1 = [0u8; 16];
    for p in 0..16usize {
        let s = match subsets {
            1 => 0usize,
            2 => BC7_PART_2[part][p] as usize,
            _ => BC7_PART_3[part][p] as usize,
        };
        let is_anchor = p == 0
            || (subsets == 2 && s == 1 && p == BC7_ANCHOR_2[part] as usize)
            || (subsets == 3 && s == 1 && p == BC7_ANCHOR_3A[part] as usize)
            || (subsets == 3 && s == 2 && p == BC7_ANCHOR_3B[part] as usize);
        let bcount = if is_anchor { mode.idx_bits - 1 } else { mode.idx_bits };
        idx1[p] = read_bits_u128(bits, &mut pos, bcount) as u8;
    }

    let mut idx2 = [0u8; 16];
    if mode.idx2_bits > 0 {
        for p in 0..16usize {
            let bcount = if p == 0 { mode.idx2_bits - 1 } else { mode.idx2_bits };
            idx2[p] = read_bits_u128(bits, &mut pos, bcount) as u8;
        }
    }

    let weights1: &[u16] = match mode.idx_bits {
        2 => &BC7_WEIGHTS2,
        3 => &BC7_WEIGHTS3,
        _ => &BC7_WEIGHTS4,
    };
    let weights2: &[u16] = match mode.idx2_bits {
        2 => &BC7_WEIGHTS2,
        3 => &BC7_WEIGHTS3,
        _ => &BC7_WEIGHTS4,
    };

    let max_py = (height - by * 4).min(4);
    let max_px = (width - bx * 4).min(4);
    for py in 0..max_py {
        let row_y = by * 4 + py - y_base;
        let row_off = (row_y * width + bx * 4) * 4;
        for px in 0..max_px {
            let p_idx = py * 4 + px;
            let s = match subsets {
                1 => 0usize,
                2 => BC7_PART_2[part][p_idx] as usize,
                _ => BC7_PART_3[part][p_idx] as usize,
            };
            let e0 = s * 2;
            let e1 = e0 + 1;

            let (cw, aw) = if mode.idx2_bits > 0 {
                if idx_sel != 0 {
                    (weights2[idx2[p_idx] as usize], weights1[idx1[p_idx] as usize])
                } else {
                    (weights1[idx1[p_idx] as usize], weights2[idx2[p_idx] as usize])
                }
            } else {
                let w = weights1[idx1[p_idx] as usize];
                (w, w)
            };

            let mut r = (((64 - cw) * ep_r[e0] as u16 + cw * ep_r[e1] as u16 + 32) >> 6) as u8;
            let mut g = (((64 - cw) * ep_g[e0] as u16 + cw * ep_g[e1] as u16 + 32) >> 6) as u8;
            let mut b = (((64 - cw) * ep_b[e0] as u16 + cw * ep_b[e1] as u16 + 32) >> 6) as u8;
            let mut a = (((64 - aw) * ep_a[e0] as u16 + aw * ep_a[e1] as u16 + 32) >> 6) as u8;

            match rot {
                1 => std::mem::swap(&mut a, &mut r),
                2 => std::mem::swap(&mut a, &mut g),
                3 => std::mem::swap(&mut a, &mut b),
                _ => {}
            }

            let o = row_off + px * 4;
            dst[o] = b;
            dst[o + 1] = g;
            dst[o + 2] = r;
            dst[o + 3] = a;
        }
    }
}

fn decode_block_strip(
    format: u32,
    src: &[u8],
    block_bytes: usize,
    blocks_x: usize,
    by_start: usize,
    by_end: usize,
    width: usize,
    height: usize,
    dst_strip: &mut [u8],
) {
    let y_base = by_start * 4;
    for by in by_start..by_end {
        for bx in 0..blocks_x {
            let b_off = (by * blocks_x + bx) * block_bytes;
            let blk = &src[b_off..b_off + block_bytes];
            match format {
                FMT_DXT1 => decode_bc1_block_bgra(blk, bx, by, width, height, dst_strip, y_base),
                FMT_DXT3 => decode_bc2_block_bgra(blk, bx, by, width, height, dst_strip, y_base),
                FMT_DXT5 => decode_bc3_block_bgra(blk, bx, by, width, height, dst_strip, y_base),
                FMT_ATI1 => decode_bc4_block_bgra(blk, bx, by, width, height, dst_strip, y_base),
                FMT_ATI2 => decode_bc5_block_bgra(blk, bx, by, width, height, dst_strip, y_base),
                FMT_BC7 => decode_bc7_block_bgra(blk, bx, by, width, height, dst_strip, y_base),
                _ => {}
            }
        }
    }
}

pub fn decode_texture_bgra(
    format: u32,
    src: &[u8],
    width: usize,
    height: usize,
    dst: &mut [u8],
) -> Result<(), ()> {
    if width == 0 || height == 0 {
        return Err(());
    }
    let expected_dst = width.checked_mul(height).and_then(|v| v.checked_mul(4)).ok_or(())?;
    if dst.len() < expected_dst {
        return Err(());
    }

    let block_bytes = match format {
        FMT_DXT1 | FMT_ATI1 => 8usize,
        FMT_DXT3 | FMT_DXT5 | FMT_ATI2 | FMT_BC7 => 16usize,
        FMT_A8R8G8B8 | FMT_X8R8G8B8 => {
            if src.len() < expected_dst {
                return Err(());
            }
            dst[..expected_dst].copy_from_slice(&src[..expected_dst]);
            return Ok(());
        }
        FMT_A8B8G8R8 => {
            if src.len() < expected_dst {
                return Err(());
            }
            for (d, s) in dst[..expected_dst].chunks_exact_mut(4).zip(src[..expected_dst].chunks_exact(4)) {
                d[0] = s[2];
                d[1] = s[1];
                d[2] = s[0];
                d[3] = s[3];
            }
            return Ok(());
        }
        FMT_A8 => {
            let npix = width * height;
            if src.len() < npix {
                return Err(());
            }
            for (d, &v) in dst[..expected_dst].chunks_exact_mut(4).zip(src[..npix].iter()) {
                d[0] = v;
                d[1] = v;
                d[2] = v;
                d[3] = 255;
            }
            return Ok(());
        }
        FMT_L8 => {
            let npix = width * height;
            if src.len() < npix {
                return Err(());
            }
            for (d, &v) in dst[..expected_dst].chunks_exact_mut(4).zip(src[..npix].iter()) {
                d[0] = 0;
                d[1] = 0;
                d[2] = v;
                d[3] = 255;
            }
            return Ok(());
        }
        FMT_A1R5G5B5 => {
            let needed = width * height * 2;
            if src.len() < needed {
                return Err(());
            }
            for (d, s) in dst[..expected_dst].chunks_exact_mut(4).zip(src[..needed].chunks_exact(2)) {
                let v = u16::from_le_bytes([s[0], s[1]]);
                let a = if (v & 0x8000) != 0 { 255u8 } else { 0u8 };
                let r5 = ((v >> 10) & 0x1F) as u8;
                let g5 = ((v >> 5) & 0x1F) as u8;
                let b5 = (v & 0x1F) as u8;
                d[0] = (b5 << 3) | (b5 >> 2);
                d[1] = (g5 << 3) | (g5 >> 2);
                d[2] = (r5 << 3) | (r5 >> 2);
                d[3] = a;
            }
            return Ok(());
        }
        _ => return Err(()),
    };

    let blocks_x = (width + 3) / 4;
    let blocks_y = (height + 3) / 4;
    let needed_src = blocks_x
        .checked_mul(blocks_y)
        .and_then(|v| v.checked_mul(block_bytes))
        .ok_or(())?;
    if src.len() < needed_src {
        return Err(());
    }

    let workers = if width * height >= PARALLEL_PIXEL_THRESHOLD && blocks_y >= 8 {
        gentle_worker_count(4).min(blocks_y)
    } else {
        1
    };

    if workers <= 1 {
        decode_block_strip(
            format,
            src,
            block_bytes,
            blocks_x,
            0,
            blocks_y,
            width,
            height,
            &mut dst[..expected_dst],
        );
        return Ok(());
    }

    let strip_blocks = (blocks_y + workers - 1) / workers;
    let row_bytes = width * 4;
    std::thread::scope(|scope| {
        let mut remaining_dst = &mut dst[..expected_dst];
        let mut by_cur = 0usize;
        while by_cur < blocks_y && !remaining_dst.is_empty() {
            let by_end = (by_cur + strip_blocks).min(blocks_y);
            let y_rows = (by_end * 4).min(height) - by_cur * 4;
            let split_bytes = y_rows * row_bytes;
            let (strip_dst, rest) = remaining_dst.split_at_mut(split_bytes);
            remaining_dst = rest;
            let b_start = by_cur;
            scope.spawn(move || {
                decode_block_strip(
                    format,
                    src,
                    block_bytes,
                    blocks_x,
                    b_start,
                    by_end,
                    width,
                    height,
                    strip_dst,
                );
            });
            by_cur = by_end;
        }
    });
    Ok(())
}

pub fn resize_bgra_bilinear(
    src: &[u8],
    src_w: usize,
    src_h: usize,
    dst: &mut [u8],
    dst_w: usize,
    dst_h: usize,
) -> Result<(), ()> {
    if src_w == 0 || src_h == 0 || dst_w == 0 || dst_h == 0 {
        return Err(());
    }
    let src_len = src_w.checked_mul(src_h).and_then(|v| v.checked_mul(4)).ok_or(())?;
    let dst_len = dst_w.checked_mul(dst_h).and_then(|v| v.checked_mul(4)).ok_or(())?;
    if src.len() < src_len || dst.len() < dst_len {
        return Err(());
    }
    if src_w == dst_w && src_h == dst_h {
        dst[..dst_len].copy_from_slice(&src[..dst_len]);
        return Ok(());
    }

    let src_stride = src_w * 4;
    let dst_stride = dst_w * 4;

    if dst_w == 1 || dst_h == 1 || src_w == 1 || src_h == 1 {
        for y in 0..dst_h {
            let sy = (((y * 2 + 1) * src_h) / (dst_h * 2)).min(src_h - 1);
            let srow = sy * src_stride;
            let drow = y * dst_stride;
            for x in 0..dst_w {
                let sx = (((x * 2 + 1) * src_w) / (dst_w * 2)).min(src_w - 1);
                dst[drow + x * 4..drow + x * 4 + 4]
                    .copy_from_slice(&src[srow + sx * 4..srow + sx * 4 + 4]);
            }
        }
        return Ok(());
    }

    // 16.16 fixed-point coordinates matching C# double ratio
    let x_step = (((src_w - 1) as u64) << 16) / ((dst_w - 1) as u64);
    let y_step = (((src_h - 1) as u64) << 16) / ((dst_h - 1) as u64);

    let mut x0_lut = Vec::with_capacity(dst_w);
    let mut x1_lut = Vec::with_capacity(dst_w);
    let mut fx_lut = Vec::with_capacity(dst_w);
    for x in 0..dst_w {
        let gx = (x as u64) * x_step;
        let x0 = (gx >> 16) as usize;
        let x1 = (x0 + 1).min(src_w - 1);
        let fx = (gx & 0xFFFF) as u32;
        x0_lut.push(x0 * 4);
        x1_lut.push(x1 * 4);
        fx_lut.push(fx >> 8); // 0..255 weight
    }

    for y in 0..dst_h {
        let gy = (y as u64) * y_step;
        let y0 = (gy >> 16) as usize;
        let y1 = (y0 + 1).min(src_h - 1);
        let fy = ((gy & 0xFFFF) >> 8) as u32; // 0..255
        let inv_fy = 256 - fy;
        let row0 = &src[y0 * src_stride..(y0 + 1) * src_stride];
        let row1 = &src[y1 * src_stride..(y1 + 1) * src_stride];
        let dst_row = &mut dst[y * dst_stride..(y + 1) * dst_stride];

        for x in 0..dst_w {
            let sx0 = x0_lut[x];
            let sx1 = x1_lut[x];
            let fx = fx_lut[x];
            let inv_fx = 256 - fx;
            let w00 = inv_fx * inv_fy;
            let w10 = fx * inv_fy;
            let w01 = inv_fx * fy;
            let w11 = fx * fy;
            let di = x * 4;
            for ch in 0..4 {
                let v = (row0[sx0 + ch] as u32) * w00
                    + (row0[sx1 + ch] as u32) * w10
                    + (row1[sx0 + ch] as u32) * w01
                    + (row1[sx1 + ch] as u32) * w11
                    + 32768;
                dst_row[di + ch] = (v >> 16).min(255) as u8;
            }
        }
    }
    Ok(())
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_decode_texture_bgra(
    format: u32,
    src_ptr: *const u8,
    src_len: usize,
    width: u32,
    height: u32,
    dst_ptr: *mut u8,
    dst_len: usize,
) -> i32 {
    if src_ptr.is_null() || dst_ptr.is_null() || src_len == 0 || dst_len == 0 {
        return 1;
    }
    let src = slice::from_raw_parts(src_ptr, src_len);
    let dst = slice::from_raw_parts_mut(dst_ptr, dst_len);
    match decode_texture_bgra(format, src, width as usize, height as usize, dst) {
        Ok(()) => 0,
        Err(()) => 4,
    }
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_resize_bgra(
    src_ptr: *const u8,
    src_w: u32,
    src_h: u32,
    dst_ptr: *mut u8,
    dst_w: u32,
    dst_h: u32,
) -> i32 {
    if src_ptr.is_null() || dst_ptr.is_null() || src_w == 0 || src_h == 0 || dst_w == 0 || dst_h == 0 {
        return 1;
    }
    let Some(src_len) = (src_w as usize)
        .checked_mul(src_h as usize)
        .and_then(|v| v.checked_mul(4))
    else {
        return 1;
    };
    let Some(dst_len) = (dst_w as usize)
        .checked_mul(dst_h as usize)
        .and_then(|v| v.checked_mul(4))
    else {
        return 1;
    };
    let src = slice::from_raw_parts(src_ptr, src_len);
    let dst = slice::from_raw_parts_mut(dst_ptr, dst_len);
    match resize_bgra_bilinear(src, src_w as usize, src_h as usize, dst, dst_w as usize, dst_h as usize) {
        Ok(()) => 0,
        Err(()) => 4,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dxt1_decodes_solid_red_as_bgra() {
        // Pure red RGB565 = 0xF800 (r=31,g=0,b=0) -> 0xFF,0,0 -> BGRA = [0,0,255,255]
        let mut block = [0u8; 8];
        block[0..2].copy_from_slice(&0xF800u16.to_le_bytes());
        block[2..4].copy_from_slice(&0x001Fu16.to_le_bytes());
        // bits = all 0 -> endpoint 0 everywhere
        let mut dst = vec![0u8; 4 * 4 * 4];
        decode_texture_bgra(FMT_DXT1, &block, 4, 4, &mut dst).unwrap();
        assert_eq!(&dst[0..4], &[0, 0, 255, 255]);
        assert_eq!(&dst[60..64], &[0, 0, 255, 255]);
    }

    #[test]
    fn dxt5_decodes_alpha_interpolation() {
        let mut block = [0u8; 16];
        block[0] = 200;
        block[1] = 100;
        // code 1 at pixel 0 (bits 0..2 = 1) -> a1 = 100
        block[2] = 1;
        block[8..10].copy_from_slice(&0xFFFFu16.to_le_bytes());
        let mut dst = vec![0u8; 4 * 4 * 4];
        decode_texture_bgra(FMT_DXT5, &block, 4, 4, &mut dst).unwrap();
        assert_eq!(dst[0], 255);
        assert_eq!(dst[3], 100);
        assert_eq!(dst[7], 200);
    }

    #[test]
    fn bc7_mode6_decodes_exact_endpoints() {
        // Mode 6: bit 6 set (byte0 = 0x40), pbits, 7-bit color/alpha
        let mut block = [0u8; 16];
        let val: u128 = 1u128 << 6; // mode 6, all color/alpha/pbit/index = 0 -> [0,0,0,0]
        block.copy_from_slice(&val.to_le_bytes());
        let mut dst = vec![99u8; 4 * 4 * 4];
        decode_texture_bgra(FMT_BC7, &block, 4, 4, &mut dst).unwrap();
        assert_eq!(&dst[0..4], &[0, 0, 0, 0]);
    }

    #[test]
    fn resize_bilinear_preserves_uniform_color() {
        let src: Vec<u8> = [10u8, 20, 30, 255].repeat(8 * 8);
        let mut dst = vec![0u8; 4 * 4 * 4];
        resize_bgra_bilinear(&src, 8, 8, &mut dst, 4, 4).unwrap();
        assert_eq!(&dst[0..4], &[10, 20, 30, 255]);
        assert_eq!(&dst[60..64], &[10, 20, 30, 255]);
    }
}
