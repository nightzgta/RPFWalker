use std::sync::{Arc, OnceLock, RwLock};

#[derive(Clone)]
pub struct KeyMaterial {
    aes_round_keys: [[u8; 16]; 15],
    ng_keys: Box<[[u32; 68]; 101]>,
    ng_tables: Box<[[[u32; 256]; 16]; 17]>,
    hash_lut: [u8; 256],
}

static KEY_STORE: RwLock<Option<Arc<KeyMaterial>>> = RwLock::new(None);

struct AesTables {
    inv_sbox: [u8; 256],
    mul09: [u8; 256],
    mul0b: [u8; 256],
    mul0d: [u8; 256],
    mul0e: [u8; 256],
    sbox: [u8; 256],
}

static AES_TABLES: OnceLock<AesTables> = OnceLock::new();

#[inline(always)]
const fn xtime(x: u8) -> u8 {
    let shifted = x << 1;
    if (x & 0x80) != 0 {
        shifted ^ 0x1b
    } else {
        shifted
    }
}

#[inline(always)]
const fn gf_mul(mut a: u8, mut b: u8) -> u8 {
    let mut p = 0u8;
    let mut i = 0;
    while i < 8 {
        if (b & 1) != 0 {
            p ^= a;
        }
        a = xtime(a);
        b >>= 1;
        i += 1;
    }
    p
}

fn gf_inv(a: u8) -> u8 {
    if a == 0 {
        return 0;
    }
    let mut res = 1u8;
    for _ in 0..254 {
        res = gf_mul(res, a);
    }
    res
}

fn aes_tables() -> &'static AesTables {
    AES_TABLES.get_or_init(|| {
        let mut sbox = [0u8; 256];
        let mut inv_sbox = [0u8; 256];
        let mut mul09 = [0u8; 256];
        let mut mul0b = [0u8; 256];
        let mut mul0d = [0u8; 256];
        let mut mul0e = [0u8; 256];
        for i in 0..256 {
            let x = i as u8;
            let q = gf_inv(x);
            let s = q
                ^ q.rotate_left(1)
                ^ q.rotate_left(2)
                ^ q.rotate_left(3)
                ^ q.rotate_left(4)
                ^ 0x63;
            sbox[i] = s;
            inv_sbox[s as usize] = x;
            mul09[i] = gf_mul(x, 0x09);
            mul0b[i] = gf_mul(x, 0x0b);
            mul0d[i] = gf_mul(x, 0x0d);
            mul0e[i] = gf_mul(x, 0x0e);
        }
        AesTables {
            inv_sbox,
            mul09,
            mul0b,
            mul0d,
            mul0e,
            sbox,
        }
    })
}

fn expand_aes256_key(key: &[u8; 32]) -> [[u8; 16]; 15] {
    const RCON: [u8; 8] = [0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80];
    let tables = aes_tables();
    let mut w = [[0u8; 4]; 60];
    for i in 0..8 {
        w[i] = [key[4 * i], key[4 * i + 1], key[4 * i + 2], key[4 * i + 3]];
    }
    for i in 8..60 {
        let mut temp = w[i - 1];
        if i % 8 == 0 {
            temp = [
                tables.sbox[temp[1] as usize] ^ RCON[(i / 8) - 1],
                tables.sbox[temp[2] as usize],
                tables.sbox[temp[3] as usize],
                tables.sbox[temp[0] as usize],
            ];
        } else if i % 8 == 4 {
            temp = [
                tables.sbox[temp[0] as usize],
                tables.sbox[temp[1] as usize],
                tables.sbox[temp[2] as usize],
                tables.sbox[temp[3] as usize],
            ];
        }
        for b in 0..4 {
            w[i][b] = w[i - 8][b] ^ temp[b];
        }
    }
    let mut round_keys = [[0u8; 16]; 15];
    for r in 0..15 {
        for c in 0..4 {
            round_keys[r][c * 4..c * 4 + 4].copy_from_slice(&w[r * 4 + c]);
        }
    }
    round_keys
}

#[inline]
fn add_round_key(state: &mut [u8; 16], rk: &[u8; 16]) {
    for i in 0..16 {
        state[i] ^= rk[i];
    }
}

#[inline]
fn inv_shift_rows_and_sub_bytes(state: &mut [u8; 16], inv_sbox: &[u8; 256]) {
    // Column-major indices: row r, col c => c * 4 + r
    // Row 0: unshifted (0, 4, 8, 12)
    state[0] = inv_sbox[state[0] as usize];
    state[4] = inv_sbox[state[4] as usize];
    state[8] = inv_sbox[state[8] as usize];
    state[12] = inv_sbox[state[12] as usize];

    // Row 1: shift right 1 => 13 -> 1, 1 -> 5, 5 -> 9, 9 -> 13
    let t1 = state[13];
    state[13] = inv_sbox[state[9] as usize];
    state[9] = inv_sbox[state[5] as usize];
    state[5] = inv_sbox[state[1] as usize];
    state[1] = inv_sbox[t1 as usize];

    // Row 2: shift right 2 => 2 <-> 10, 6 <-> 14
    let t2 = state[2];
    state[2] = inv_sbox[state[10] as usize];
    state[10] = inv_sbox[t2 as usize];
    let t6 = state[6];
    state[6] = inv_sbox[state[14] as usize];
    state[14] = inv_sbox[t6 as usize];

    // Row 3: shift right 3 (= left 1) => 3 -> 15 -> 11 -> 7 -> 3
    let t3 = state[3];
    state[3] = inv_sbox[state[7] as usize];
    state[7] = inv_sbox[state[11] as usize];
    state[11] = inv_sbox[state[15] as usize];
    state[15] = inv_sbox[t3 as usize];
}

#[inline]
fn inv_mix_columns(state: &mut [u8; 16], tables: &AesTables) {
    for c in 0..4 {
        let base = c * 4;
        let s0 = state[base] as usize;
        let s1 = state[base + 1] as usize;
        let s2 = state[base + 2] as usize;
        let s3 = state[base + 3] as usize;
        state[base] = tables.mul0e[s0] ^ tables.mul0b[s1] ^ tables.mul0d[s2] ^ tables.mul09[s3];
        state[base + 1] =
            tables.mul09[s0] ^ tables.mul0e[s1] ^ tables.mul0b[s2] ^ tables.mul0d[s3];
        state[base + 2] =
            tables.mul0d[s0] ^ tables.mul09[s1] ^ tables.mul0e[s2] ^ tables.mul0b[s3];
        state[base + 3] =
            tables.mul0b[s0] ^ tables.mul0d[s1] ^ tables.mul09[s2] ^ tables.mul0e[s3];
    }
}

pub fn decrypt_aes256_block_in_place(block: &mut [u8; 16], round_keys: &[[u8; 16]; 15]) {
    let tables = aes_tables();
    add_round_key(block, &round_keys[14]);
    for round in (1..=13).rev() {
        inv_shift_rows_and_sub_bytes(block, &tables.inv_sbox);
        add_round_key(block, &round_keys[round]);
        inv_mix_columns(block, tables);
    }
    inv_shift_rows_and_sub_bytes(block, &tables.inv_sbox);
    add_round_key(block, &round_keys[0]);
}

pub fn decrypt_aes(data: &mut [u8], keys: &KeyMaterial) {
    for chunk in data.chunks_exact_mut(16) {
        let block: &mut [u8; 16] = chunk.try_into().unwrap();
        decrypt_aes256_block_in_place(block, &keys.aes_round_keys);
    }
}

#[inline]
pub fn calculate_gta_hash(name: &str, lut: &[u8; 256]) -> u32 {
    let mut result = 0u32;
    for ch in name.encode_utf16() {
        let idx = (ch as usize) & 0xff;
        let temp = 1025u32.wrapping_mul((lut[idx] as u32).wrapping_add(result));
        result = (temp >> 6) ^ temp;
    }
    let r9 = 9u32.wrapping_mul(result);
    32769u32.wrapping_mul((r9 >> 11) ^ r9)
}

#[inline]
fn decrypt_ng_round_a(b: &mut [u8; 16], key: &[u32], table: &[[u32; 256]; 16]) {
    let x1 = table[0][b[0] as usize]
        ^ table[1][b[1] as usize]
        ^ table[2][b[2] as usize]
        ^ table[3][b[3] as usize]
        ^ key[0];
    let x2 = table[4][b[4] as usize]
        ^ table[5][b[5] as usize]
        ^ table[6][b[6] as usize]
        ^ table[7][b[7] as usize]
        ^ key[1];
    let x3 = table[8][b[8] as usize]
        ^ table[9][b[9] as usize]
        ^ table[10][b[10] as usize]
        ^ table[11][b[11] as usize]
        ^ key[2];
    let x4 = table[12][b[12] as usize]
        ^ table[13][b[13] as usize]
        ^ table[14][b[14] as usize]
        ^ table[15][b[15] as usize]
        ^ key[3];
    b[0..4].copy_from_slice(&x1.to_le_bytes());
    b[4..8].copy_from_slice(&x2.to_le_bytes());
    b[8..12].copy_from_slice(&x3.to_le_bytes());
    b[12..16].copy_from_slice(&x4.to_le_bytes());
}

#[inline]
fn decrypt_ng_round_b(b: &mut [u8; 16], key: &[u32], table: &[[u32; 256]; 16]) {
    let x1 = table[0][b[0] as usize]
        ^ table[7][b[7] as usize]
        ^ table[10][b[10] as usize]
        ^ table[13][b[13] as usize]
        ^ key[0];
    let x2 = table[1][b[1] as usize]
        ^ table[4][b[4] as usize]
        ^ table[11][b[11] as usize]
        ^ table[14][b[14] as usize]
        ^ key[1];
    let x3 = table[2][b[2] as usize]
        ^ table[5][b[5] as usize]
        ^ table[8][b[8] as usize]
        ^ table[15][b[15] as usize]
        ^ key[2];
    let x4 = table[3][b[3] as usize]
        ^ table[6][b[6] as usize]
        ^ table[9][b[9] as usize]
        ^ table[12][b[12] as usize]
        ^ key[3];
    b[0..4].copy_from_slice(&x1.to_le_bytes());
    b[4..8].copy_from_slice(&x2.to_le_bytes());
    b[8..12].copy_from_slice(&x3.to_le_bytes());
    b[12..16].copy_from_slice(&x4.to_le_bytes());
}

pub fn decrypt_ng(data: &mut [u8], name: &str, length: u32, keys: &KeyMaterial) {
    decrypt_ng_with_key(data, ng_key_index(name, length, keys), keys);
}

pub(crate) const NG_KEY_COUNT: usize = 101;

pub(crate) fn ng_key_index(name: &str, length: u32, keys: &KeyMaterial) -> usize {
    let hash = calculate_gta_hash(name, &keys.hash_lut);
    (hash.wrapping_add(length).wrapping_add(61) % NG_KEY_COUNT as u32) as usize
}

pub(crate) fn decrypt_ng_with_key(data: &mut [u8], key_index: usize, keys: &KeyMaterial) {
    let key = &keys.ng_keys[key_index];
    for chunk in data.chunks_exact_mut(16) {
        let block: &mut [u8; 16] = chunk.try_into().unwrap();
        decrypt_ng_round_a(block, &key[0..4], &keys.ng_tables[0]);
        decrypt_ng_round_a(block, &key[4..8], &keys.ng_tables[1]);
        for k in 2..=15 {
            decrypt_ng_round_b(block, &key[4 * k..4 * k + 4], &keys.ng_tables[k]);
        }
        decrypt_ng_round_a(block, &key[64..68], &keys.ng_tables[16]);
    }
}

pub fn build_key_material(
    aes: &[u8],
    ng_keys_raw: &[u8],
    ng_tables_raw: &[u8],
    hash_lut: &[u8],
) -> Result<Arc<KeyMaterial>, ()> {
    if aes.len() != 32
        || ng_keys_raw.len() != 101 * 272
        || ng_tables_raw.len() != 17 * 16 * 256 * 4
        || hash_lut.len() != 256
    {
        return Err(());
    }

    let aes_arr: &[u8; 32] = aes.try_into().unwrap();
    let aes_round_keys = expand_aes256_key(aes_arr);

    let mut ng_keys = Box::new([[0u32; 68]; 101]);
    for i in 0..101 {
        let base = i * 272;
        for w in 0..68 {
            let off = base + w * 4;
            ng_keys[i][w] = u32::from_le_bytes(ng_keys_raw[off..off + 4].try_into().unwrap());
        }
    }

    let mut ng_tables = Box::new([[[0u32; 256]; 16]; 17]);
    let mut off = 0usize;
    for r in 0..17 {
        for t in 0..16 {
            for k in 0..256 {
                ng_tables[r][t][k] =
                    u32::from_le_bytes(ng_tables_raw[off..off + 4].try_into().unwrap());
                off += 4;
            }
        }
    }

    let mut lut = [0u8; 256];
    lut.copy_from_slice(hash_lut);

    Ok(Arc::new(KeyMaterial {
        aes_round_keys,
        ng_keys,
        ng_tables,
        hash_lut: lut,
    }))
}

pub fn set_keys(aes: &[u8], ng_keys_raw: &[u8], ng_tables_raw: &[u8], hash_lut: &[u8]) -> Result<(), ()> {
    let mat = build_key_material(aes, ng_keys_raw, ng_tables_raw, hash_lut)?;
    if let Ok(mut guard) = KEY_STORE.write() {
        *guard = Some(mat);
        Ok(())
    } else {
        Err(())
    }
}

pub fn get_keys() -> Option<Arc<KeyMaterial>> {
    KEY_STORE.read().ok().and_then(|g| g.clone())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fips197_aes256_decrypt_vector() {
        let key: [u8; 32] = [
            0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0a, 0x0b, 0x0c, 0x0d,
            0x0e, 0x0f, 0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x1b,
            0x1c, 0x1d, 0x1e, 0x1f,
        ];
        let mut block: [u8; 16] = [
            0x8e, 0xa2, 0xb7, 0xca, 0x51, 0x67, 0x45, 0xbf, 0xea, 0xfc, 0x49, 0x90, 0x4b, 0x49,
            0x60, 0x89,
        ];
        let expected: [u8; 16] = [
            0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd,
            0xee, 0xff,
        ];
        let rk = expand_aes256_key(&key);
        decrypt_aes256_block_in_place(&mut block, &rk);
        assert_eq!(block, expected);
    }

    #[test]
    fn gta_hash_deterministic() {
        let mut lut = [0u8; 256];
        for i in 0..256 {
            lut[i] = i as u8;
        }
        assert_ne!(calculate_gta_hash("test.rpf", &lut), 0);
        assert_eq!(
            calculate_gta_hash("abc", &lut),
            calculate_gta_hash("abc", &lut)
        );
    }
}
