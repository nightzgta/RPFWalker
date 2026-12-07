use crate::crypto::{self, KeyMaterial};
use crate::into_boxed_buffer;
use crate::rpf7::{
    invalidate_cache_for_path, utf16_ptr_to_string, RPF7_MAGIC, STATUS_CANCELLED, STATUS_FAILED,
    STATUS_KEYS_REQUIRED, STATUS_OK, STATUS_USAGE,
};
use std::fs::{self, File, OpenOptions};
use std::io::{self, BufReader, BufWriter, Read, Seek, SeekFrom, Write};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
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
static JOURNAL_SEQUENCE: AtomicU64 = AtomicU64::new(0);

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
        let enc_tables_bytes =
            read_exact_file(dir, "gtav_ng_encrypt_tables.dat", ENC_TABLES_BYTES_LEN)?;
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
                return Err(
                    "The archive name contains a character outside the GTA V NG name table."
                        .to_string(),
                );
            }
            let step = 1025u32.wrapping_mul((self.hash_lut[ch as usize] as u32).wrapping_add(hash));
            hash = (step >> 6) ^ step;
        }
        let final_step = 9u32.wrapping_mul(hash);
        hash = 32769u32.wrapping_mul((final_step >> 11) ^ final_step);
        let key_idx =
            (hash.wrapping_add(archive_len).wrapping_add(61) % (KEY_COUNT as u32)) as usize;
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
    fn apply_table_round(
        &self,
        block: &[u8; BLOCK_LEN],
        output: &mut [u8; BLOCK_LEN],
        round: usize,
    ) {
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
    fn apply_lookup_round(
        &self,
        block: &[u8; BLOCK_LEN],
        output: &mut [u8; BLOCK_LEN],
        round: usize,
    ) {
        let round_base = round * BLOCK_LEN * LOOKUP_LEN;
        for lane in 0..BLOCK_LEN {
            let interval = ((lane / 4 + lane % 4) % 4) * 4;
            let value = u32::from_le_bytes(block[interval..interval + 4].try_into().unwrap());
            let lookup_off = round_base + lane * LOOKUP_LEN;
            let high = self.enc_luts[lookup_off + 2 * LOOKUP_PLANE_LEN + ((value >> 16) as usize)]
                as usize;
            let middle = self.enc_luts
                [lookup_off + LOOKUP_PLANE_LEN + high * 256 + (((value >> 8) & 0xFF) as usize)]
                as usize;
            output[lane] = self.enc_luts[lookup_off + middle * 256 + ((value & 0xFF) as usize)];
        }
    }
}

fn read_exact_file(dir: &Path, name: &str, expected_size: usize) -> Result<Vec<u8>, String> {
    let path = dir.join(name);
    let mut file =
        File::open(&path).map_err(|e| format!("Failed to open {}: {}", path.display(), e))?;
    let len = file
        .metadata()
        .map_err(|e| format!("Failed to stat {}: {}", path.display(), e))?
        .len();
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

pub(crate) fn decrypt_ng_tables(
    entries: &mut [u8],
    names: &mut [u8],
    archive_name: &str,
    archive_len: u32,
    keys: &KeyMaterial,
) -> Result<(), String> {
    let root: [u8; 16] = entries
        .get(..16)
        .ok_or("The RPF7 root directory is missing.")?
        .try_into()
        .unwrap();
    let expected_key = crypto::ng_key_index(archive_name, archive_len, keys);
    let root_matches = |key| {
        let mut block = root;
        crypto::decrypt_ng_with_key(&mut block, key, keys);
        read_u32_le(&block, 4) == DIR_MARKER
    };
    let key = if root_matches(expected_key) {
        expected_key
    } else {
        // NG keys depend on basename and size. Probe only the root block until a key matches.
        let mut matches =
            (0..crypto::NG_KEY_COUNT).filter(|&key| key != expected_key && root_matches(key));
        let key = matches
            .next()
            .ok_or("The RPF7 NG tables could not be decrypted with any GTA V key.")?;
        if matches.next().is_some() {
            return Err("The RPF7 NG table key is ambiguous.".to_string());
        }
        key
    };
    crypto::decrypt_ng_with_key(entries, key, keys);
    crypto::decrypt_ng_with_key(names, key, keys);
    if key != expected_key {
        validate_tables(entries, names, (entries.len() / 16) as u32)?;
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

const CANCELLED: &str = "ArchiveFix cancelled.";
const MAX_HEADER_BYTES: u64 = 128 * 1024 * 1024;
const MAX_JOURNAL_BYTES: u64 = 512 * 1024 * 1024;

struct HeaderPatch {
    offset: u64,
    original: Vec<u8>,
    updated: Vec<u8>,
}

#[derive(Default)]
struct FixPlan {
    stats: FixStats,
    patches: Vec<HeaderPatch>,
    header_bytes: u64,
}

fn check_cancel(cancel: Option<&AtomicBool>) -> Result<(), String> {
    if cancel.is_some_and(|flag| flag.load(Ordering::Relaxed)) {
        Err(CANCELLED.into())
    } else {
        Ok(())
    }
}

fn check_patch_ranges(patches: &[HeaderPatch], file_size: u64) -> io::Result<()> {
    let mut ranges: Vec<_> = patches
        .iter()
        .map(|patch| (patch.offset, patch.original.len() as u64))
        .collect();
    ranges.sort_unstable();
    let mut previous_end = 0;
    for (offset, length) in ranges {
        let end = offset.checked_add(length).filter(|end| *end <= file_size);
        if offset < previous_end || end.is_none() {
            return Err(io::Error::new(
                io::ErrorKind::InvalidData,
                "ArchiveFix headers overlap or exceed file bounds",
            ));
        }
        previous_end = end.unwrap();
    }
    Ok(())
}

fn write_patch(file: &mut File, offset: u64, contents: &[u8]) -> io::Result<()> {
    file.seek(SeekFrom::Start(offset))?;
    file.write_all(contents)
}

fn is_verified_header_patch(patch: &HeaderPatch, keys: &KeyMaterial) -> bool {
    let original = &patch.original;
    let updated = &patch.updated;
    let count = read_u32_le(original, 4);
    let entries_end = 16 + u64::from(count) * 16;
    let names_len = u64::from(read_u32_le(original, 8));
    if patch.offset % SECTOR_SIZE != 0
        || read_u32_le(original, 0) != RPF7_MAGIC
        || !matches!(read_u32_le(original, 12), FLAG_OPEN | 0)
        || original[..12] != updated[..12]
        || read_u32_le(updated, 12) != FLAG_NG
        || entries_end + names_len != original.len() as u64
        || count == 0
    {
        return false;
    }
    let entries_end = entries_end as usize;
    let mut entries = updated[16..entries_end].to_vec();
    let mut names = updated[entries_end..].to_vec();
    // The verified pair must contain the same table in plaintext and as NG ciphertext.
    decrypt_ng_tables(&mut entries, &mut names, "", 0, keys).is_ok()
        && entries == original[16..entries_end]
        && names == original[entries_end..]
        && validate_tables(&entries, &names, count).is_ok()
}

fn restore_header_journal(
    file: &mut File,
    journal: &Path,
    meta: &fs::Metadata,
    verify_keys: Option<&KeyMaterial>,
) -> io::Result<()> {
    let input = File::open(journal)?;
    let journal_size = input.metadata()?.len();
    let invalid = || {
        io::Error::new(
            io::ErrorKind::InvalidData,
            "ArchiveFix journal does not match this archive",
        )
    };
    if !(32..=MAX_JOURNAL_BYTES).contains(&journal_size) {
        return Err(invalid());
    }
    let mut reader = BufReader::new(input);
    fn read_u64(reader: &mut impl Read) -> io::Result<u64> {
        let mut bytes = [0; 8];
        reader.read_exact(&mut bytes)?;
        Ok(u64::from_le_bytes(bytes))
    }
    let mut magic = [0; 8];
    reader.read_exact(&mut magic)?;
    if &magic != b"RPFFIX01"
        || read_u64(&mut reader)? != meta.len()
        || read_u64(&mut reader)? != meta.creation_time()
    {
        return Err(invalid());
    }
    let count = read_u64(&mut reader)?;
    if count > journal_size / 48 {
        return Err(invalid());
    }
    let mut remaining = journal_size - 32;
    let mut patches = Vec::new();
    for _ in 0..count {
        let offset = read_u64(&mut reader)?;
        let length = read_u64(&mut reader)?;
        if !(16..=MAX_HEADER_BYTES).contains(&length) || length * 2 + 16 > remaining {
            return Err(invalid());
        }
        remaining -= length * 2 + 16;
        let mut original = vec![0; length as usize];
        let mut updated = vec![0; length as usize];
        reader.read_exact(&mut original)?;
        reader.read_exact(&mut updated)?;
        patches.push(HeaderPatch {
            offset,
            original,
            updated,
        });
    }
    if remaining != 0 {
        return Err(invalid());
    }
    drop(reader);
    check_patch_ranges(&patches, meta.len())?;
    let mut dirty = Vec::new();
    for patch in &patches {
        if verify_keys.is_some_and(|keys| !is_verified_header_patch(patch, keys)) {
            return Err(invalid());
        }
        file.seek(SeekFrom::Start(patch.offset))?;
        let mut current = vec![0; patch.original.len()];
        file.read_exact(&mut current)?;
        if current
            .iter()
            .zip(&patch.original)
            .zip(&patch.updated)
            .any(|((current, original), updated)| current != original && current != updated)
        {
            return Err(invalid());
        }
        if current != patch.original {
            dirty.push(patch);
        }
    }
    for patch in dirty.iter().rev() {
        write_patch(file, patch.offset, &patch.original)?;
    }
    if !dirty.is_empty() {
        file.sync_all()?;
    }
    fs::remove_file(journal)
}

fn header_journal_path(archive_path: &Path, archive_name: &str) -> PathBuf {
    archive_path.with_file_name(format!(".{archive_name}.rpfwalker-fix-journal"))
}

fn recover_pending_archive_fix(
    archive_path: &Path,
    keys: Option<&KeyMaterial>,
) -> Result<bool, (i32, String)> {
    let name = archive_path
        .file_name()
        .and_then(|name| name.to_str())
        .ok_or((STATUS_USAGE, "Archive has no valid file name.".to_string()))?;
    let journal = header_journal_path(archive_path, name);
    let journal_error = |error: io::Error| {
        (
            STATUS_FAILED,
            format!("Cannot recover ArchiveFix journal: {error}"),
        )
    };
    match journal.symlink_metadata() {
        Ok(meta) if meta.is_file() => {}
        Ok(_) => {
            return Err((
                STATUS_FAILED,
                "ArchiveFix journal is not a regular file.".to_string(),
            ))
        }
        Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(false),
        Err(error) => return Err(journal_error(error)),
    }
    let keys = keys.ok_or((
        STATUS_KEYS_REQUIRED,
        "GTA V keys are required to verify the ArchiveFix journal.".to_string(),
    ))?;
    let mut file = OpenOptions::new()
        .read(true)
        .write(true)
        .share_mode(0)
        .open(archive_path)
        .map_err(journal_error)?;
    let meta = file.metadata().map_err(journal_error)?;
    match restore_header_journal(&mut file, &journal, &meta, Some(keys)) {
        Ok(()) => {
            invalidate_cache_for_path(archive_path.to_str());
            Ok(true)
        }
        Err(error) if error.kind() == io::ErrorKind::NotFound && !journal.exists() => Ok(false),
        Err(error) => Err(journal_error(error)),
    }
}

fn stage_header_journal(
    journal: &Path,
    meta: &fs::Metadata,
    patches: &[HeaderPatch],
) -> io::Result<()> {
    check_patch_ranges(patches, meta.len())?;
    let instance = JOURNAL_SEQUENCE.fetch_add(1, Ordering::Relaxed);
    let pending = journal.with_extension(format!(
        "rpfwalker-fix-pending-{}-{instance}",
        std::process::id()
    ));
    let pending_file = File::create_new(&pending)?;
    let staged = (|| {
        // A pending file can only exist before the first write to the archive.
        let mut writer = BufWriter::new(pending_file);
        writer.write_all(b"RPFFIX01")?;
        writer.write_all(&meta.len().to_le_bytes())?;
        writer.write_all(&meta.creation_time().to_le_bytes())?;
        writer.write_all(&(patches.len() as u64).to_le_bytes())?;
        for patch in patches {
            writer.write_all(&patch.offset.to_le_bytes())?;
            writer.write_all(&(patch.original.len() as u64).to_le_bytes())?;
            writer.write_all(&patch.original)?;
            writer.write_all(&patch.updated)?;
        }
        writer.flush()?;
        writer.get_ref().sync_all()?;
        drop(writer);
        fs::rename(&pending, journal)
    })();
    if staged.is_err() {
        let _ = fs::remove_file(&pending);
    }
    staged
}

fn commit_header_patches(
    file: &mut File,
    journal: &Path,
    meta: &fs::Metadata,
    patches: &[HeaderPatch],
    cancel: Option<&AtomicBool>,
) -> io::Result<()> {
    stage_header_journal(journal, meta, patches)?;
    if cancel.is_some_and(|flag| flag.load(Ordering::Relaxed)) {
        fs::remove_file(journal)?;
        return Err(io::ErrorKind::Interrupted.into());
    }

    // Keep cancellation between archives once the header transaction begins.
    let committed = (|| {
        for patch in patches {
            write_patch(file, patch.offset, &patch.updated)?;
        }
        file.sync_all()?;
        for patch in patches {
            file.seek(SeekFrom::Start(patch.offset))?;
            let mut verified = vec![0; patch.updated.len()];
            file.read_exact(&mut verified)?;
            if verified != patch.updated {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "ArchiveFix header verification failed",
                ));
            }
        }
        fs::remove_file(journal)
    })();
    if let Err(error) = committed {
        restore_header_journal(file, journal, meta, None).map_err(|rollback| {
            io::Error::other(format!(
                "{error}; rollback failed: {rollback}; recovery journal: {}",
                journal.display()
            ))
        })?;
        return Err(error);
    }
    Ok(())
}

fn fix_rpf_at(
    file: &mut File,
    base_offset: u64,
    archive_len: u64,
    archive_name: &str,
    tables: &ArchiveFixTables,
    plan: &mut FixPlan,
    depth: usize,
    cancel: Option<&AtomicBool>,
) -> Result<(), String> {
    check_cancel(cancel)?;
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

    if count == 0 || names_len == 0 || end_u64 > archive_len || end_u64 > MAX_HEADER_BYTES {
        return Err("The RPF7 tables are incomplete or invalid.".to_string());
    }
    let end = end_u64 as usize;
    let entries_len = entries_len_u64 as usize;

    let mut original = vec![0u8; end];
    original[..HEADER_SIZE].copy_from_slice(&hdr);
    file.read_exact(&mut original[HEADER_SIZE..])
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
        decrypt_ng_tables(
            &mut plain_entries,
            &mut plain_names,
            archive_name,
            archive_len as u32,
            &dec,
        )?;
    } else {
        return Err(format!("Unsupported RPF7 encryption: 0x{:08X}", flags));
    }
    if !is_open_or_none {
        validate_tables(&plain_entries, &plain_names, count)?;
    }

    // Visit sibling containers in physical order to avoid seeking back and forth on HDDs.
    let mut nested = Vec::new();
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
        let Some(name) = plain_names.get(name_offset..) else {
            continue;
        };
        let end = name.iter().position(|&b| b == 0).unwrap_or(name.len());
        if end < 4 || !name[end - 4..end].eq_ignore_ascii_case(b".rpf") {
            continue;
        }

        let child_off = base_offset.saturating_add((file_offset as u64) * SECTOR_SIZE);
        if child_off < base_offset + end_u64
            || child_off.saturating_add(uncompressed_size) > base_offset.saturating_add(archive_len)
        {
            continue;
        }
        let child_name = read_cstr(&plain_names, name_offset).unwrap();
        nested.push((child_off, uncompressed_size, child_name));
    }
    nested.sort_unstable_by_key(|child| child.0);
    for (child_off, uncompressed_size, child_name) in nested {
        check_cancel(cancel)?;

        let mut magic_buf = [0u8; 4];
        file.seek(SeekFrom::Start(child_off))
            .map_err(|e| format!("Seek failed probing nested RPF {}: {}", child_name, e))?;
        if file.read_exact(&mut magic_buf).is_ok() && u32::from_le_bytes(magic_buf) == RPF7_MAGIC {
            fix_rpf_at(
                file,
                child_off,
                uncompressed_size,
                &child_name,
                tables,
                plan,
                depth + 1,
                cancel,
            )
            .map_err(|error| {
                if error == CANCELLED {
                    error
                } else {
                    format!("{child_name}: {error}")
                }
            })?;
        }
    }

    plan.stats.scanned += 1;
    if is_open_or_none {
        let mut updated = original.clone();
        let key_off = tables.get_key_offset(archive_name, archive_len as u32)?;
        tables.encrypt_slice(
            &mut updated[HEADER_SIZE..HEADER_SIZE + entries_len],
            key_off,
        );
        tables.encrypt_slice(&mut updated[HEADER_SIZE + entries_len..end], key_off);
        updated[12..16].copy_from_slice(&FLAG_NG.to_le_bytes());
        plan.header_bytes += end_u64;
        if plan.header_bytes > MAX_JOURNAL_BYTES / 2 - 1024 * 1024 {
            return Err("The ArchiveFix transaction exceeds its header size limit.".into());
        }
        plan.patches.push(HeaderPatch {
            offset: base_offset,
            original,
            updated,
        });
        plan.stats.fixed += 1;
    } else {
        plan.stats.already_encrypted += 1;
    }

    Ok(())
}

pub fn fix_archive_full(archive_path: &Path, data_dir: &Path) -> Result<FixStats, String> {
    fix_archive_full_cancellable(archive_path, data_dir, None)
}

fn fix_archive_full_cancellable(
    archive_path: &Path,
    data_dir: &Path,
    cancel: Option<&AtomicBool>,
) -> Result<FixStats, String> {
    check_cancel(cancel)?;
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
        .share_mode(0)
        .open(archive_path)
        .map_err(|e| format!("Cannot open archive for ArchiveFix: {}", e))?;
    let meta = file
        .metadata()
        .map_err(|e| format!("Cannot stat archive: {e}"))?;
    let journal = header_journal_path(archive_path, archive_name);
    if journal.exists() {
        let keys = tables
            .decrypt_keys
            .clone()
            .or_else(crypto::get_keys)
            .ok_or("GTA V keys are required to verify the ArchiveFix journal.")?;
        restore_header_journal(&mut file, &journal, &meta, Some(&keys))
            .map_err(|error| format!("Cannot recover ArchiveFix journal: {error}"))?;
        invalidate_cache_for_path(archive_path.to_str());
    }
    let mut plan = FixPlan::default();
    fix_rpf_at(
        &mut file,
        0,
        meta.len(),
        archive_name,
        &tables,
        &mut plan,
        0,
        cancel,
    )?;
    check_cancel(cancel)?;
    if plan.patches.is_empty() {
        return Ok(plan.stats);
    }
    commit_header_patches(&mut file, &journal, &meta, &plan.patches, cancel).map_err(|error| {
        if error.kind() == std::io::ErrorKind::Interrupted {
            CANCELLED.into()
        } else {
            error.to_string()
        }
    })?;
    drop(file);
    invalidate_cache_for_path(archive_path.to_str());
    Ok(plan.stats)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_archive_fix_recover_pending(
    archive_utf16: *const u16,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    if out_ptr.is_null() || out_len.is_null() {
        return STATUS_USAGE;
    }
    *out_ptr = std::ptr::null_mut();
    *out_len = 0;
    let Some(archive) = utf16_ptr_to_string(archive_utf16) else {
        return STATUS_USAGE;
    };
    let keys = crypto::get_keys();
    match recover_pending_archive_fix(Path::new(&archive), keys.as_deref()) {
        Ok(recovered) => {
            into_boxed_buffer(vec![u8::from(recovered)], out_ptr, out_len);
            STATUS_OK
        }
        Err((status, error)) => {
            into_boxed_buffer(error.into_bytes(), out_ptr, out_len);
            status
        }
    }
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
    rpf_native_archive_fix_full_cancellable(
        archive_utf16,
        data_dir_utf16,
        std::ptr::null(),
        out_scanned,
        out_fixed,
        out_already_enc,
        out_err_ptr,
        out_err_len,
    )
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_archive_fix_full_cancellable(
    archive_utf16: *const u16,
    data_dir_utf16: *const u16,
    cancel: *const AtomicBool,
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

    match fix_archive_full_cancellable(Path::new(&archive), Path::new(&data_dir), cancel.as_ref()) {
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
        Err(msg) if msg == CANCELLED => STATUS_CANCELLED,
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
    fn interrupted_header_transaction_recovers_only_the_patched_bytes() {
        let temp = std::env::temp_dir().join(format!("archivefix-journal-{}", std::process::id()));
        fs::create_dir(&temp).unwrap();
        let archive = temp.join("test.rpf");
        let journal = temp.join(".test.rpfwalker-fix-journal");
        let original = vec![3; 4096];
        fs::write(&archive, &original).unwrap();
        let mut file = OpenOptions::new()
            .read(true)
            .write(true)
            .open(&archive)
            .unwrap();
        let meta = file.metadata().unwrap();
        let patches = [
            HeaderPatch {
                offset: 1024,
                original: vec![3; 32],
                updated: vec![4; 32],
            },
            HeaderPatch {
                offset: 0,
                original: vec![3; 32],
                updated: vec![5; 32],
            },
        ];
        let cancelled = AtomicBool::new(true);
        assert_eq!(
            commit_header_patches(&mut file, &journal, &meta, &patches, Some(&cancelled))
                .unwrap_err()
                .kind(),
            io::ErrorKind::Interrupted
        );
        assert!(!journal.exists());
        assert_eq!(fs::read(&archive).unwrap(), original);

        stage_header_journal(&journal, &meta, &patches).unwrap();
        write_patch(&mut file, 1024, &patches[0].updated).unwrap();
        write_patch(&mut file, 0, &patches[1].updated[..15]).unwrap();
        restore_header_journal(&mut file, &journal, &meta, None).unwrap();
        assert_eq!(fs::read(&archive).unwrap(), original);
        assert!(!journal.exists());
        drop(file);
        fs::remove_file(archive).unwrap();
        fs::remove_dir(temp).unwrap();
    }

    #[test]
    #[ignore = "read-only measurement on an installed GTA directory"]
    fn measure_archive_fix_folder_read_only() {
        let root = PathBuf::from(std::env::var_os("RPF_ARCHIVE_FIX_MEASURE_DIR").unwrap());
        let keys = PathBuf::from(std::env::var_os("RPF_ARCHIVE_FIX_MEASURE_KEYS").unwrap());
        let timer = std::time::Instant::now();
        let tables = get_or_load_tables(&keys).unwrap();
        let mut folders = vec![root];
        let mut archives = 0;
        let mut scanned = 0;
        let mut changed = 0;
        let mut errors = 0;
        while let Some(folder) = folders.pop() {
            for entry in fs::read_dir(folder).unwrap() {
                let entry = entry.unwrap();
                let kind = entry.file_type().unwrap();
                if kind.is_dir() {
                    folders.push(entry.path());
                } else if kind.is_file()
                    && entry
                        .path()
                        .extension()
                        .is_some_and(|ext| ext.eq_ignore_ascii_case("rpf"))
                {
                    let mut file = File::open(entry.path()).unwrap();
                    let mut plan = FixPlan::default();
                    let len = file.metadata().unwrap().len();
                    let name = entry.file_name();
                    archives += 1;
                    if let Err(error) = fix_rpf_at(
                        &mut file,
                        0,
                        len,
                        name.to_str().unwrap(),
                        &tables,
                        &mut plan,
                        0,
                        None,
                    ) {
                        eprintln!("{}: {error}", entry.path().display());
                        errors += 1;
                        continue;
                    }
                    scanned += plan.stats.scanned;
                    changed += plan.stats.fixed;
                }
            }
        }
        println!("{archives} physical files, {scanned} total valid RPF, {changed} would change, {errors} errors, {} ms",
            timer.elapsed().as_millis());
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
        import_internal(
            &outer,
            Some("x64\\vehicles.rpf"),
            &sample.to_string_lossy(),
            0,
            None,
        )
        .unwrap();

        let stats1 = fix_archive_full(&outer, &data_dir).unwrap();
        assert_eq!(stats1.scanned, 2);
        assert_eq!(stats1.fixed, 2);
        assert_eq!(stats1.already_encrypted, 0);

        let tables = get_or_load_tables(&data_dir).unwrap();
        let dec = tables.decrypt_keys.as_ref().unwrap();
        let mut f = File::open(&outer).unwrap();
        let len = f.metadata().unwrap().len();
        let parsed_outer =
            parse_rpf_header(&mut f, len, 0, "dlc.rpf", "dlc.rpf", len, Some(dec)).unwrap();
        assert!(matches!(parsed_outer.encryption, crate::rpf7::RpfEnc::Ng));

        let nested = parsed_outer
            .entries
            .iter()
            .find_map(|e| match e {
                crate::rpf7::EntryKind::Binary { name, bin, .. } if name == "vehicles.rpf" => {
                    Some(bin)
                }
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
        let unchanged_since = fs::metadata(&outer).unwrap().modified().unwrap();
        let stats2 = fix_archive_full(&outer, &data_dir).unwrap();
        assert_eq!(stats2.scanned, 2);
        assert_eq!(stats2.fixed, 0);
        assert_eq!(stats2.already_encrypted, 2);
        assert_eq!(
            fs::metadata(&outer).unwrap().modified().unwrap(),
            unchanged_since
        );

        // A copy must still browse and pass ArchiveFix under its new name.
        let renamed = dir.join("переименованный.rpf");
        assert_ne!(
            crypto::ng_key_index("dlc.rpf", len as u32, dec),
            crypto::ng_key_index("переименованный.rpf", len as u32, dec)
        );
        fs::rename(&outer, &renamed).unwrap();
        let mut f = File::open(&renamed).unwrap();
        let parsed = parse_rpf_header(
            &mut f,
            len,
            0,
            "переименованный.rpf",
            "переименованный.rpf",
            len,
            Some(dec),
        )
        .unwrap();
        assert!(parsed
            .entries
            .iter()
            .any(|entry| entry.name_lower() == "vehicles.rpf"));
        drop(f);
        assert_eq!(fix_archive_full(&renamed, &data_dir).unwrap(), stats2);
        assert_eq!(
            fs::metadata(&renamed).unwrap().modified().unwrap(),
            unchanged_since
        );

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn pending_recovery_verifies_all_header_pairs_before_writing() {
        let Some(data_dir) = find_test_data_dir() else {
            return;
        };
        let dir = std::env::temp_dir().join(format!("rpf-verified-journal-{}", std::process::id()));
        fs::create_dir(&dir).unwrap();
        let name = "repair.rpf";
        let archive = dir.join(name);
        create_internal(&archive).unwrap();
        mkdir_internal(&archive, None, "test").unwrap();
        let original = fs::read(&archive).unwrap();
        let tables = get_or_load_tables(&data_dir).unwrap();
        let keys = tables.decrypt_keys.as_deref().unwrap();
        let mut file = OpenOptions::new()
            .read(true)
            .write(true)
            .open(&archive)
            .unwrap();
        let meta = file.metadata().unwrap();
        let mut plan = FixPlan::default();
        fix_rpf_at(&mut file, 0, meta.len(), name, &tables, &mut plan, 0, None).unwrap();
        let journal = header_journal_path(&archive, name);
        write_patch(&mut file, 12, &plan.patches[0].updated[12..30]).unwrap();
        let changed = fs::read(&archive).unwrap();
        drop(file);

        let correct = plan.patches[0].updated[31];
        plan.patches[0].updated[31] ^= 0x80;
        stage_header_journal(&journal, &meta, &plan.patches).unwrap();
        assert!(recover_pending_archive_fix(&archive, Some(keys)).is_err());
        assert!(journal.exists());
        assert_eq!(fs::read(&archive).unwrap(), changed);

        fs::remove_file(&journal).unwrap();
        plan.patches[0].updated[31] = correct;
        stage_header_journal(&journal, &meta, &plan.patches).unwrap();
        assert!(recover_pending_archive_fix(&archive, Some(keys)).unwrap());
        assert!(!recover_pending_archive_fix(&archive, Some(keys)).unwrap());
        assert_eq!(fs::read(&archive).unwrap(), original);
        fs::remove_dir_all(&dir).unwrap();
    }
}
