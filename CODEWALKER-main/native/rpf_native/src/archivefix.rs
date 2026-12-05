use crate::crypto::{self, KeyMaterial};
use crate::into_boxed_buffer;
use crate::rpf7::{
    invalidate_cache_for_path, utf16_ptr_to_string, RPF7_MAGIC, STATUS_FAILED, STATUS_OK,
    STATUS_USAGE,
};
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::Path;
use std::sync::{Arc, RwLock};

const FLAG_OPEN: u32 = 0x4E45_504F;
const FLAG_AES: u32 = 0x0FFF_FFF9;
const FLAG_NG: u32 = 0x0FEF_FFFF;
const DIR_MARKER: u32 = 0x7FFF_FF00;
const HEADER_SIZE: usize = 16;
const SECTOR_SIZE: u64 = 512;

const KEY_COUNT: usize = 101;
const BLOCK_LEN: usize = 16;
const ROUNDS: usize = 17;
const LOOKUP_PLANE_LEN: usize = 65_536;
const LOOKUP_LEN: usize = 3 * LOOKUP_PLANE_LEN;
const KEYS_BYTES_LEN: usize = KEY_COUNT * ROUNDS * BLOCK_LEN;
const ENC_TABLES_BYTES_LEN: usize = ROUNDS * BLOCK_LEN * 256 * 4;
const ENC_LUTS_BYTES_LEN: usize = ROUNDS * BLOCK_LEN * LOOKUP_LEN;
const DEC_TABLES_BYTES_LEN: usize = ROUNDS * BLOCK_LEN * 256 * 4;

static TABLE_CACHE: RwLock<Option<(String, Arc<ArchiveFixTables>)>> = RwLock::new(None);

pub struct ArchiveFixTables {
    keys: Vec<u8>,
    hash_lut: [u8; 256],
    enc_tables: Vec<u32>,
    enc_luts: Vec<u8>,
    decrypt_keys: Option<Arc<KeyMaterial>>,
}

#[derive(Default, Debug, Copy, Clone, PartialEq, Eq)]
pub struct FixStats {
    pub scanned: u32,
    pub fixed: u32,
    pub already_encrypted: u32,
}

impl ArchiveFixTables {
    pub fn load_from_dir(dir: &Path) -> Result<Self, String> {
        let keys = read_exact_file(dir, "gtav_ng_key.dat", KEYS_BYTES_LEN)?;
        let hash_lut_vec = read_exact_file(dir, "gtav_hash_lut.dat", 256)?;
        let enc_tables_bytes = read_exact_file(dir, "gtav_ng_encrypt_tables.dat", ENC_TABLES_BYTES_LEN)?;
        let enc_luts = read_exact_file(dir, "gtav_ng_encrypt_luts.dat", ENC_LUTS_BYTES_LEN)?;

        let mut hash_lut = [0u8; 256];
        hash_lut.copy_from_slice(&hash_lut_vec);

        let mut enc_tables = Vec::with_capacity(ENC_TABLES_BYTES_LEN / 4);
        for chunk in enc_tables_bytes.chunks_exact(4) {
            enc_tables.push(u32::from_le_bytes(chunk.try_into().unwrap()));
        }

        let decrypt_keys = match (
            read_exact_file(dir, "gtav_aes_key.dat", 32),
            read_exact_file(dir, "gtav_ng_decrypt_tables.dat", DEC_TABLES_BYTES_LEN),
        ) {
            (Ok(aes), Ok(dec_tables)) => {
                crypto::build_key_material(&aes, &keys, &dec_tables, &hash_lut).ok()
            }
            _ => None,
        };

        Ok(Self {
            keys,
            hash_lut,
            enc_tables,
            enc_luts,
            decrypt_keys,
        })
    }

    pub fn get_key_offset(&self, name: &str, archive_len: u32) -> Result<usize, String> {
        if name.is_empty() || name.contains('/') || name.contains('\\') {
            return Err("Provide the original archive file name without a directory.".to_string());
        }

        let mut hash: u32 = 0;
        for ch in name.encode_utf16() {
            if (ch as usize) >= self.hash_lut.len() {
                return Err("The archive name contains a character outside the GTA V NG name table.".to_string());
            }
            let step = 1025u32.wrapping_mul((self.hash_lut[ch as usize] as u32).wrapping_add(hash));
            hash = (step >> 6) ^ step;
        }
        let final_step = 9u32.wrapping_mul(hash);
        hash = 32769u32.wrapping_mul((final_step >> 11) ^ final_step);
        let key_idx = (hash.wrapping_add(archive_len).wrapping_add(61) % (KEY_COUNT as u32)) as usize;
        Ok(key_idx * ROUNDS * BLOCK_LEN)
    }

    pub fn encrypt_slice(&self, data: &mut [u8], key_offset: usize) {
        let block_end = data.len() - (data.len() % BLOCK_LEN);
        for chunk in data[..block_end].chunks_exact_mut(BLOCK_LEN) {
            let mut block = [0u8; BLOCK_LEN];
            let mut next = [0u8; BLOCK_LEN];
            block.copy_from_slice(chunk);

            for round in (0..ROUNDS).rev() {
                let round_key = key_offset + round * BLOCK_LEN;
                for lane in 0..BLOCK_LEN {
                    block[lane] ^= self.keys[round_key + lane];
                }

                if round == 16 || round == 1 || round == 0 {
                    self.apply_table_round(&block, &mut next, round);
                } else {
                    self.apply_lookup_round(&block, &mut next, round);
                }
                std::mem::swap(&mut block, &mut next);
            }

            chunk.copy_from_slice(&block);
        }
    }

    #[inline]
    fn apply_table_round(&self, block: &[u8; BLOCK_LEN], output: &mut [u8; BLOCK_LEN], round: usize) {
        let round_base = round * BLOCK_LEN * 256;
        for group in (0..BLOCK_LEN).step_by(4) {
            let mut value = 0u32;
            for lane in group..(group + 4) {
                let table_idx = round_base + lane * 256 + (block[lane] as usize);
                value ^= self.enc_tables[table_idx];
            }
            output[group..group + 4].copy_from_slice(&value.to_le_bytes());
        }
    }

    #[inline]
    fn apply_lookup_round(&self, block: &[u8; BLOCK_LEN], output: &mut [u8; BLOCK_LEN], round: usize) {
        let round_base = round * BLOCK_LEN * LOOKUP_LEN;
        for lane in 0..BLOCK_LEN {
            let interval = ((lane / 4 + lane % 4) % 4) * 4;
            let value = u32::from_le_bytes(block[interval..interval + 4].try_into().unwrap());
            let lookup_off = round_base + lane * LOOKUP_LEN;
            let high = self.enc_luts[lookup_off + 2 * LOOKUP_PLANE_LEN + ((value >> 16) as usize)] as usize;
            let middle = self.enc_luts
                [lookup_off + LOOKUP_PLANE_LEN + high * 256 + (((value >> 8) & 0xFF) as usize)]
                as usize;
            output[lane] = self.enc_luts[lookup_off + middle * 256 + ((value & 0xFF) as usize)];
        }
    }
}

fn read_exact_file(dir: &Path, name: &str, expected_size: usize) -> Result<Vec<u8>, String> {
    let path = dir.join(name);
    let mut file = File::open(&path).map_err(|e| format!("Failed to open {}: {}", path.display(), e))?;
    let len = file.metadata().map_err(|e| format!("Failed to stat {}: {}", path.display(), e))?.len();
    if len != expected_size as u64 {
        return Err(format!("Unexpected GTA V data size: {}", path.display()));
    }
    let mut buf = vec![0u8; expected_size];
    file.read_exact(&mut buf)
        .map_err(|e| format!("Failed to read {}: {}", path.display(), e))?;
    Ok(buf)
}

fn get_or_load_tables(data_dir: &Path) -> Result<Arc<ArchiveFixTables>, String> {
    let key = data_dir.to_string_lossy().to_lowercase();
    if let Ok(guard) = TABLE_CACHE.read() {
        if let Some((cached_key, cached)) = guard.as_ref() {
            if cached_key == &key {
                return Ok(cached.clone());
            }
        }
    }
    let loaded = Arc::new(ArchiveFixTables::load_from_dir(data_dir)?);
    if let Ok(mut guard) = TABLE_CACHE.write() {
        *guard = Some((key, loaded.clone()));
    }
    Ok(loaded)
}

#[inline]
fn read_u32_le(data: &[u8], offset: usize) -> u32 {
    u32::from_le_bytes(data[offset..offset + 4].try_into().unwrap())
}

pub fn validate_tables(entries: &[u8], names: &[u8], count: u32) -> Result<(), String> {
    let last_terminator = names.iter().rposition(|&b| b == 0);
    let Some(last_term) = last_terminator else {
        return Err("The RPF7 root directory or name table is invalid.".to_string());
    };
    if entries.len() < 16 || read_u32_le(entries, 4) != DIR_MARKER {
        return Err("The RPF7 root directory or name table is invalid.".to_string());
    }

    let mut has_parent = vec![false; count as usize];
    for index in 0..count {
        let offset = (index as usize) * 16;
        let is_dir = read_u32_le(entries, offset + 4) == DIR_MARKER;
        let mut name_offset = read_u32_le(entries, offset) as usize;
        if !is_dir {
            name_offset &= 0xFFFF;
        }
        if name_offset > last_term {
            return Err("An RPF7 entry name is outside its table.".to_string());
        }
        if !is_dir {
            continue;
        }
        let first_child = read_u32_le(entries, offset + 8);
        let child_count = read_u32_le(entries, offset + 12);
        if child_count == 0 {
            continue;
        }
        if first_child == 0 || first_child >= count || child_count > count - first_child {
            return Err("An RPF7 directory points outside the entry table.".to_string());
        }
        for child in first_child..(first_child + child_count) {
            if has_parent[child as usize] {
                return Err("An RPF7 entry has multiple parents.".to_string());
            }
            has_parent[child as usize] = true;
        }
    }
    Ok(())
}

fn read_cstr(names: &[u8], offset: usize) -> Option<String> {
    if offset >= names.len() {
        return None;
    }
    let slice = &names[offset..];
    let end = slice.iter().position(|&b| b == 0).unwrap_or(slice.len());
    Some(String::from_utf8_lossy(&slice[..end]).into_owned())
}

fn write_header_with_rollback(
    file: &mut File,
    base_offset: u64,
    original: &[u8],
    updated: &[u8],
) -> Result<(), String> {
    file.seek(SeekFrom::Start(base_offset))
        .map_err(|e| format!("Seek failed before writing RPF7 header: {}", e))?;
    if let Err(write_err) = file.write_all(updated).and_then(|_| file.flush()) {
        let _ = file.seek(SeekFrom::Start(base_offset));
        let _ = file.write_all(original).and_then(|_| file.flush());
        return Err(format!("Failed writing updated RPF7 header: {}", write_err));
    }
    Ok(())
}

fn fix_rpf_at(
    file: &mut File,
    base_offset: u64,
    archive_len: u64,
    archive_name: &str,
    tables: &ArchiveFixTables,
    stats: &mut FixStats,
    depth: usize,
) -> Result<(), String> {
    if depth > 16 {
        return Err("Nested RPF depth limit exceeded.".to_string());
    }
    if archive_len < HEADER_SIZE as u64 {
        return Err("The RPF7 header is incomplete.".to_string());
    }

    let mut hdr = [0u8; HEADER_SIZE];
    file.seek(SeekFrom::Start(base_offset))
        .map_err(|e| format!("Seek failed reading RPF7 header: {}", e))?;
    file.read_exact(&mut hdr)
        .map_err(|e| format!("Failed reading RPF7 header: {}", e))?;

    let magic = read_u32_le(&hdr, 0);
    if magic != RPF7_MAGIC {
        return Err("Expected a GTA V RPF7 archive.".to_string());
    }

    let count = read_u32_le(&hdr, 4);
    let names_len = read_u32_le(&hdr, 8);
    let flags = read_u32_le(&hdr, 12);
    let entries_len_u64 = (count as u64) * 16;
    let end_u64 = (HEADER_SIZE as u64)
        .checked_add(entries_len_u64)
        .and_then(|v| v.checked_add(names_len as u64))
        .ok_or_else(|| "The RPF7 tables overflow.".to_string())?;

    if count == 0 || names_len == 0 || end_u64 > archive_len || end_u64 > (i32::MAX as u64) {
        return Err("The RPF7 tables are incomplete or invalid.".to_string());
    }
    let end = end_u64 as usize;
    let entries_len = entries_len_u64 as usize;

    let mut original = vec![0u8; end];
    file.seek(SeekFrom::Start(base_offset))
        .map_err(|e| format!("Seek failed reading RPF7 tables: {}", e))?;
    file.read_exact(&mut original)
        .map_err(|e| format!("The RPF7 tables are incomplete: {}", e))?;

    let mut plain_entries = original[HEADER_SIZE..HEADER_SIZE + entries_len].to_vec();
    let mut plain_names = original[HEADER_SIZE + entries_len..end].to_vec();

    let is_open_or_none = flags == FLAG_OPEN || flags == 0;
    if is_open_or_none {
        validate_tables(&plain_entries, &plain_names, count)?;
    } else if flags == FLAG_AES {
        let dec = tables
            .decrypt_keys
            .clone()
            .or_else(crypto::get_keys)
            .ok_or_else(|| "GTA V AES decrypt keys are unavailable.".to_string())?;
        crypto::decrypt_aes(&mut plain_entries, &dec);
        crypto::decrypt_aes(&mut plain_names, &dec);
    } else if flags == FLAG_NG {
        let dec = tables
            .decrypt_keys
            .clone()
            .or_else(crypto::get_keys)
            .ok_or_else(|| "GTA V NG decrypt keys are unavailable.".to_string())?;
        crypto::decrypt_ng(&mut plain_entries, archive_name, archive_len as u32, &dec);
        crypto::decrypt_ng(&mut plain_names, archive_name, archive_len as u32, &dec);
    } else {
        return Err(format!("Unsupported RPF7 encryption: 0x{:08X}", flags));
    }

    // Traverse nested uncompressed binary .rpf entries bottom-up
    for idx in 0..(count as usize) {
        let off = idx * 16;
        let x = read_u32_le(&plain_entries, off + 4);
        if x == DIR_MARKER || (x & 0x8000_0000) != 0 {
            continue;
        }
        let buf = u64::from_le_bytes(plain_entries[off..off + 8].try_into().unwrap());
        let name_offset = (buf & 0xFFFF) as usize;
        let file_size = ((buf >> 16) & 0xFF_FFFF) as u32;
        let file_offset = ((buf >> 40) & 0xFF_FFFF) as u32;
        let uncompressed_size = read_u32_le(&plain_entries, off + 8) as u64;
        let enc_type = read_u32_le(&plain_entries, off + 12);

        if file_size != 0 || enc_type != 0 || uncompressed_size < HEADER_SIZE as u64 {
            continue;
        }
        let Some(child_name) = read_cstr(&plain_names, name_offset) else {
            continue;
        };
        if !child_name.to_ascii_lowercase().ends_with(".rpf") {
            continue;
        }

        let child_off = base_offset.saturating_add((file_offset as u64) * SECTOR_SIZE);
        if child_off.saturating_add(uncompressed_size) > base_offset.saturating_add(archive_len) {
            continue;
        }

        let mut magic_buf = [0u8; 4];
        file.seek(SeekFrom::Start(child_off))
            .map_err(|e| format!("Seek failed probing nested RPF {}: {}", child_name, e))?;
        if file.read_exact(&mut magic_buf).is_ok()
            && u32::from_le_bytes(magic_buf) == RPF7_MAGIC
        {
            fix_rpf_at(
                file,
                child_off,
                uncompressed_size,
                &child_name,
                tables,
                stats,
                depth + 1,
            )?;
        }
    }

    stats.scanned += 1;
    if is_open_or_none {
        let mut updated = original.clone();
        let key_off = tables.get_key_offset(archive_name, archive_len as u32)?;
        tables.encrypt_slice(&mut updated[HEADER_SIZE..HEADER_SIZE + entries_len], key_off);
        tables.encrypt_slice(&mut updated[HEADER_SIZE + entries_len..end], key_off);
        updated[12..16].copy_from_slice(&FLAG_NG.to_le_bytes());
        write_header_with_rollback(file, base_offset, &original, &updated)?;
        stats.fixed += 1;
    } else {
        stats.already_encrypted += 1;
    }

    Ok(())
}

pub fn fix_archive_full(archive_path: &Path, data_dir: &Path) -> Result<FixStats, String> {
    let tables = get_or_load_tables(data_dir)?;
    let archive_name = archive_path
        .file_name()
        .and_then(|s| s.to_str())
        .ok_or_else(|| "Archive has no valid file name.".to_string())?;
    if !fs::exists(archive_path).unwrap_or(false) {
        return Err(format!("Archive not found: {}", archive_path.display()));
    }

    let mut file = OpenOptions::new()
        .read(true)
        .write(true)
        .open(archive_path)
        .map_err(|e| format!("Cannot open archive for ArchiveFix: {}", e))?;
    let total_len = file
        .metadata()
        .map_err(|e| format!("Cannot stat archive: {}", e))?
        .len();

    let mut stats = FixStats::default();
    fix_rpf_at(&mut file, 0, total_len, archive_name, &tables, &mut stats, 0)?;
    let _ = file.sync_all();
    drop(file);
    invalidate_cache_for_path(archive_path.to_str());
    Ok(stats)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_archive_fix_full(
    archive_utf16: *const u16,
    data_dir_utf16: *const u16,
    out_scanned: *mut u32,
    out_fixed: *mut u32,
    out_already_enc: *mut u32,
    out_err_ptr: *mut *mut u8,
    out_err_len: *mut usize,
) -> i32 {
    if !out_scanned.is_null() {
        *out_scanned = 0;
    }
    if !out_fixed.is_null() {
        *out_fixed = 0;
    }
    if !out_already_enc.is_null() {
        *out_already_enc = 0;
    }
    if !out_err_ptr.is_null() {
        *out_err_ptr = std::ptr::null_mut();
    }
    if !out_err_len.is_null() {
        *out_err_len = 0;
    }

    let Some(archive) = utf16_ptr_to_string(archive_utf16) else {
        return STATUS_USAGE;
    };
    let Some(data_dir) = utf16_ptr_to_string(data_dir_utf16) else {
        return STATUS_USAGE;
    };

    match fix_archive_full(Path::new(&archive), Path::new(&data_dir)) {
        Ok(stats) => {
            if !out_scanned.is_null() {
                *out_scanned = stats.scanned;
            }
            if !out_fixed.is_null() {
                *out_fixed = stats.fixed;
            }
            if !out_already_enc.is_null() {
                *out_already_enc = stats.already_encrypted;
            }
            STATUS_OK
        }
        Err(msg) => {
            let bytes = msg.into_bytes();
            if !bytes.is_empty() {
                into_boxed_buffer(bytes, out_err_ptr, out_err_len);
            }
            STATUS_FAILED
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::rpf7::parse_rpf_header;
    use crate::rpf7_write::{create_internal, import_internal, mkdir_internal};
    use std::path::PathBuf;

    fn find_test_data_dir() -> Option<PathBuf> {
        let candidates = [
            PathBuf::from(r"D:\Files\ArchiveFix"),
            PathBuf::from(r"..\..\PortableAssets\gta-v-archive-fix-main\Cryptokeys"),
            PathBuf::from(r"CODEWALKER-main\PortableAssets\gta-v-archive-fix-main\Cryptokeys"),
        ];
        for cand in candidates {
            if cand.join("gtav_ng_encrypt_luts.dat").exists()
                && cand.join("gtav_ng_encrypt_tables.dat").exists()
                && cand.join("gtav_ng_key.dat").exists()
                && cand.join("gtav_hash_lut.dat").exists()
            {
                return Some(cand);
            }
        }
        None
    }

    #[test]
    fn validate_tables_rejects_broken_root() {
        let entries = [0u8; 16];
        let names = b"\0";
        assert!(validate_tables(&entries, names, 1).is_err());
    }

    #[test]
    fn recursive_archive_fix_open_to_ng_roundtrip() {
        let Some(data_dir) = find_test_data_dir() else {
            return;
        };

        let dir = std::env::temp_dir().join(format!("rpf_archivefix_test_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        let outer = dir.join("dlc.rpf");
        let inner = dir.join("vehicles.rpf");
        create_internal(&outer).unwrap();
        create_internal(&inner).unwrap();
        mkdir_internal(&outer, None, "x64").unwrap();
        import_internal(&outer, Some("x64"), &inner.to_string_lossy(), 0, None).unwrap();
        let sample = dir.join("test.meta");
        fs::write(&sample, b"<Test>123</Test>").unwrap();
        import_internal(&outer, Some("x64\\vehicles.rpf"), &sample.to_string_lossy(), 0, None).unwrap();

        let stats1 = fix_archive_full(&outer, &data_dir).unwrap();
        assert_eq!(stats1.scanned, 2);
        assert_eq!(stats1.fixed, 2);
        assert_eq!(stats1.already_encrypted, 0);

        let tables = get_or_load_tables(&data_dir).unwrap();
        let dec = tables.decrypt_keys.as_ref().unwrap();
        let mut f = File::open(&outer).unwrap();
        let len = f.metadata().unwrap().len();
        let parsed_outer = parse_rpf_header(&mut f, len, 0, "dlc.rpf", "dlc.rpf", len, Some(dec)).unwrap();
        assert!(matches!(parsed_outer.encryption, crate::rpf7::RpfEnc::Ng));

        let nested = parsed_outer
            .entries
            .iter()
            .find_map(|e| match e {
                crate::rpf7::EntryKind::Binary { name, bin, .. } if name == "vehicles.rpf" => Some(bin),
                _ => None,
            })
            .unwrap();
        let child_start = (nested.file_offset as u64) * SECTOR_SIZE;
        let child_len = nested.get_file_size();
        let parsed_inner = parse_rpf_header(
            &mut f,
            child_start + child_len,
            child_start,
            "vehicles.rpf",
            "vehicles.rpf",
            child_len,
            Some(dec),
        )
        .unwrap();
        assert!(matches!(parsed_inner.encryption, crate::rpf7::RpfEnc::Ng));
        assert_eq!(parsed_inner.total_file_count, 1);

        // Second pass skips both already-NG archives
        drop(f);
        let stats2 = fix_archive_full(&outer, &data_dir).unwrap();
        assert_eq!(stats2.scanned, 2);
        assert_eq!(stats2.fixed, 0);
        assert_eq!(stats2.already_encrypted, 2);

        let _ = fs::remove_dir_all(&dir);
    }
}
