const MAX_BITS: usize = 15;
const FAST_BITS: usize = 9;
const FAST_SIZE: usize = 1 << FAST_BITS;
const FAST_MASK: u64 = (FAST_SIZE - 1) as u64;

const CL_ORDER: [usize; 19] = [
    16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15,
];

const LEN_BASE: [u16; 29] = [
    3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131,
    163, 195, 227, 258,
];

const LEN_EXTRA: [u8; 29] = [
    0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0,
];

const DIST_BASE: [u16; 30] = [
    1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537,
    2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577,
];

const DIST_EXTRA: [u8; 30] = [
    0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13,
    13,
];

struct BitReader<'a> {
    input: &'a [u8],
    pos: usize,
    bit_buf: u64,
    bit_cnt: u8,
}

impl<'a> BitReader<'a> {
    fn new(input: &'a [u8]) -> Self {
        Self {
            input,
            pos: 0,
            bit_buf: 0,
            bit_cnt: 0,
        }
    }

    #[inline(always)]
    fn fill(&mut self) {
        while self.bit_cnt <= 56 && self.pos < self.input.len() {
            self.bit_buf |= (self.input[self.pos] as u64) << self.bit_cnt;
            self.pos += 1;
            self.bit_cnt += 8;
        }
    }

    #[inline(always)]
    fn read_bits(&mut self, n: u8) -> Result<u32, &'static str> {
        if n == 0 {
            return Ok(0);
        }
        if self.bit_cnt < n {
            self.fill();
            if self.bit_cnt < n {
                return Err("unexpected end of deflate stream");
            }
        }
        let mask = (1u64 << n) - 1;
        let val = (self.bit_buf & mask) as u32;
        self.bit_buf >>= n;
        self.bit_cnt -= n;
        Ok(val)
    }

    #[inline(always)]
    fn read_bit(&mut self) -> Result<u32, &'static str> {
        self.read_bits(1)
    }

    fn align_byte(&mut self) {
        let drop = self.bit_cnt & 7;
        self.bit_buf >>= drop;
        self.bit_cnt -= drop;
    }

    fn read_aligned_u16(&mut self) -> Result<u16, &'static str> {
        let lo = self.read_bits(8)? as u16;
        let hi = self.read_bits(8)? as u16;
        Ok(lo | (hi << 8))
    }

    fn copy_aligned_bytes(&mut self, len: usize, out: &mut Vec<u8>) -> Result<(), &'static str> {
        let mut remaining = len;
        while remaining > 0 && self.bit_cnt >= 8 {
            out.push((self.bit_buf & 0xff) as u8);
            self.bit_buf >>= 8;
            self.bit_cnt -= 8;
            remaining -= 1;
        }
        if remaining > 0 {
            if self.pos + remaining > self.input.len() {
                return Err("stored block exceeds input length");
            }
            out.extend_from_slice(&self.input[self.pos..self.pos + remaining]);
            self.pos += remaining;
        }
        Ok(())
    }

    fn consumed_bytes(&self) -> usize {
        self.pos - ((self.bit_cnt as usize) / 8)
    }
}

struct HuffTable {
    fast: [u32; FAST_SIZE],
    counts: [u16; MAX_BITS + 1],
    symbols: Vec<u16>,
}

#[inline]
fn reverse_bits(mut code: u32, len: usize) -> usize {
    let mut rev = 0u32;
    for _ in 0..len {
        rev = (rev << 1) | (code & 1);
        code >>= 1;
    }
    rev as usize
}

impl HuffTable {
    fn from_lengths(lengths: &[u8]) -> Result<Self, &'static str> {
        let mut counts = [0u16; MAX_BITS + 1];
        for &len in lengths {
            if (len as usize) > MAX_BITS {
                return Err("invalid huffman code length");
            }
            counts[len as usize] += 1;
        }
        if counts[0] as usize == lengths.len() {
            return Ok(Self {
                fast: [0u32; FAST_SIZE],
                counts,
                symbols: Vec::new(),
            });
        }

        let mut left = 1i32;
        for len in 1..=MAX_BITS {
            left <<= 1;
            left -= counts[len] as i32;
            if left < 0 {
                return Err("oversubscribed huffman tree");
            }
        }

        let mut offsets = [0u16; MAX_BITS + 1];
        let mut total = 0u16;
        for len in 1..=MAX_BITS {
            offsets[len] = total;
            total += counts[len];
        }

        let mut symbols = vec![0u16; total as usize];
        let mut cur_off = offsets;
        for (sym, &len) in lengths.iter().enumerate() {
            if len != 0 {
                let idx = cur_off[len as usize] as usize;
                symbols[idx] = sym as u16;
                cur_off[len as usize] += 1;
            }
        }

        let mut next_code = [0u32; MAX_BITS + 1];
        let mut code = 0u32;
        for bits in 1..=MAX_BITS {
            code = (code + counts[bits - 1] as u32) << 1;
            next_code[bits] = code;
        }

        let mut fast = [0u32; FAST_SIZE];
        for len in 1..=FAST_BITS {
            let count = counts[len] as usize;
            let start = offsets[len] as usize;
            let mut c = next_code[len];
            for i in 0..count {
                let sym = symbols[start + i];
                let rev = reverse_bits(c, len);
                let step = 1usize << len;
                let packed = ((len as u32) << 16) | (sym as u32);
                let mut slot = rev;
                while slot < FAST_SIZE {
                    fast[slot] = packed;
                    slot += step;
                }
                c += 1;
            }
        }

        Ok(Self {
            fast,
            counts,
            symbols,
        })
    }

    #[inline]
    fn decode(&self, reader: &mut BitReader<'_>) -> Result<u16, &'static str> {
        if self.symbols.is_empty() {
            return Err("empty huffman alphabet");
        }
        if self.fast[0] != 0 || self.bit_fast_available() {
            if reader.bit_cnt < FAST_BITS as u8 {
                reader.fill();
            }
            let entry = self.fast[(reader.bit_buf & FAST_MASK) as usize];
            if entry != 0 {
                let len = (entry >> 16) as u8;
                if reader.bit_cnt >= len {
                    reader.bit_buf >>= len;
                    reader.bit_cnt -= len;
                    return Ok((entry & 0xffff) as u16);
                }
            }
        }

        let mut code = 0i32;
        let mut first = 0i32;
        let mut index = 0i32;
        for len in 1..=MAX_BITS {
            code |= reader.read_bit()? as i32;
            let count = self.counts[len] as i32;
            if code - count < first {
                let sym_idx = (index + (code - first)) as usize;
                return Ok(self.symbols[sym_idx]);
            }
            index += count;
            first = (first + count) << 1;
            code <<= 1;
        }
        Err("invalid huffman symbol")
    }

    #[inline(always)]
    fn bit_fast_available(&self) -> bool {
        true
    }
}

fn fixed_tables() -> Result<(HuffTable, HuffTable), &'static str> {
    let mut lit_len = [0u8; 288];
    lit_len[..=143].fill(8);
    lit_len[144..=255].fill(9);
    lit_len[256..=279].fill(7);
    lit_len[280..=287].fill(8);
    let dist = [5u8; 32];
    Ok((
        HuffTable::from_lengths(&lit_len)?,
        HuffTable::from_lengths(&dist)?,
    ))
}

fn dynamic_tables(reader: &mut BitReader<'_>) -> Result<(HuffTable, HuffTable), &'static str> {
    let hlit = reader.read_bits(5)? as usize + 257;
    let hdist = reader.read_bits(5)? as usize + 1;
    let hclen = reader.read_bits(4)? as usize + 4;

    if hlit > 286 || hdist > 30 {
        return Err("invalid dynamic huffman header counts");
    }

    let mut cl_lengths = [0u8; 19];
    for i in 0..hclen {
        cl_lengths[CL_ORDER[i]] = reader.read_bits(3)? as u8;
    }
    let cl_table = HuffTable::from_lengths(&cl_lengths)?;

    let total = hlit + hdist;
    let mut lengths = vec![0u8; total];
    let mut idx = 0usize;
    while idx < total {
        let sym = cl_table.decode(reader)?;
        match sym {
            0..=15 => {
                lengths[idx] = sym as u8;
                idx += 1;
            }
            16 => {
                if idx == 0 {
                    return Err("repeat code 16 with no previous length");
                }
                let prev = lengths[idx - 1];
                let rep = reader.read_bits(2)? as usize + 3;
                if idx + rep > total {
                    return Err("code length repeat overflows dynamic header");
                }
                lengths[idx..idx + rep].fill(prev);
                idx += rep;
            }
            17 => {
                let rep = reader.read_bits(3)? as usize + 3;
                if idx + rep > total {
                    return Err("code 17 zero run overflows dynamic header");
                }
                lengths[idx..idx + rep].fill(0);
                idx += rep;
            }
            18 => {
                let rep = reader.read_bits(7)? as usize + 11;
                if idx + rep > total {
                    return Err("code 18 zero run overflows dynamic header");
                }
                lengths[idx..idx + rep].fill(0);
                idx += rep;
            }
            _ => return Err("unexpected code length symbol"),
        }
    }

    if lengths[256] == 0 {
        return Err("dynamic block missing end-of-block symbol");
    }

    let lit_table = HuffTable::from_lengths(&lengths[..hlit])?;
    let dist_table = HuffTable::from_lengths(&lengths[hlit..])?;
    Ok((lit_table, dist_table))
}

pub fn inflate_deflate(input: &[u8]) -> Result<(Vec<u8>, usize), &'static str> {
    if input.is_empty() {
        return Err("empty deflate stream");
    }
    let mut reader = BitReader::new(input);
    let mut out = Vec::with_capacity(input.len().saturating_mul(2).min(4 * 1024 * 1024));

    loop {
        let bfinal = reader.read_bit()?;
        let btype = reader.read_bits(2)?;

        match btype {
            0 => {
                reader.align_byte();
                let len = reader.read_aligned_u16()?;
                let nlen = reader.read_aligned_u16()?;
                if len != !nlen {
                    return Err("stored block length complement mismatch");
                }
                reader.copy_aligned_bytes(len as usize, &mut out)?;
            }
            1 | 2 => {
                let (lit_table, dist_table) = if btype == 1 {
                    fixed_tables()?
                } else {
                    dynamic_tables(&mut reader)?
                };

                loop {
                    let sym = lit_table.decode(&mut reader)?;
                    if sym < 256 {
                        out.push(sym as u8);
                    } else if sym == 256 {
                        break;
                    } else {
                        let len_idx = (sym as usize) - 257;
                        if len_idx >= LEN_BASE.len() {
                            return Err("invalid length symbol");
                        }
                        let match_len = LEN_BASE[len_idx] as usize
                            + reader.read_bits(LEN_EXTRA[len_idx])? as usize;

                        let dist_sym = dist_table.decode(&mut reader)? as usize;
                        if dist_sym >= DIST_BASE.len() {
                            return Err("invalid distance symbol");
                        }
                        let dist = DIST_BASE[dist_sym] as usize
                            + reader.read_bits(DIST_EXTRA[dist_sym])? as usize;

                        if dist == 0 || dist > out.len() {
                            return Err("distance precedes output buffer start");
                        }

                        out.reserve(match_len);
                        if dist == 1 {
                            let b = *out.last().unwrap();
                            out.resize(out.len() + match_len, b);
                        } else if dist >= match_len {
                            let start = out.len() - dist;
                            out.extend_from_within(start..start + match_len);
                        } else {
                            for _ in 0..match_len {
                                let b = out[out.len() - dist];
                                out.push(b);
                            }
                        }
                    }
                }
            }
            _ => return Err("reserved deflate block type"),
        }

        if bfinal == 1 {
            break;
        }
    }

    Ok((out, reader.consumed_bytes()))
}

pub fn encode_stored_deflate(input: &[u8]) -> Vec<u8> {
    if input.is_empty() {
        return vec![0x01, 0x00, 0x00, 0xff, 0xff];
    }
    let chunk_max = 65535usize;
    let chunks = input.len().div_ceil(chunk_max);
    let mut out = Vec::with_capacity(input.len() + chunks * 5);
    let mut pos = 0usize;
    while pos < input.len() {
        let len = (input.len() - pos).min(chunk_max);
        let is_final = pos + len >= input.len();
        out.push(if is_final { 0x01 } else { 0x00 });
        let len16 = len as u16;
        out.extend_from_slice(&len16.to_le_bytes());
        out.extend_from_slice(&(!len16).to_le_bytes());
        out.extend_from_slice(&input[pos..pos + len]);
        pos += len;
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn inflate_stored_roundtrip() {
        let payload = b"Hello RPF Explorer fast deflate roundtrip!".repeat(2000);
        let encoded = encode_stored_deflate(&payload);
        let (decoded, consumed) = inflate_deflate(&encoded).unwrap();
        assert_eq!(consumed, encoded.len());
        assert_eq!(decoded, payload);
    }

    #[test]
    fn inflate_fixed_huffman() {
        // Raw deflate fixed-Huffman encoding of "Hello, world!"
        let compressed: &[u8] = &[
            0xf3, 0x48, 0xcd, 0xc9, 0xc9, 0xd7, 0x51, 0x28, 0xcf, 0x2f, 0xca, 0x49, 0x51, 0x04,
            0x00,
        ];
        let (decoded, consumed) = inflate_deflate(compressed).unwrap();
        assert_eq!(&decoded, b"Hello, world!");
        assert_eq!(consumed, compressed.len());
    }

    #[test]
    fn inflate_trailing_bytes_reported() {
        let mut buf = encode_stored_deflate(b"abc");
        let exact = buf.len();
        buf.extend_from_slice(&[0xaa, 0xbb, 0xcc]);
        let (decoded, consumed) = inflate_deflate(&buf).unwrap();
        assert_eq!(&decoded, b"abc");
        assert_eq!(consumed, exact);
    }
}
