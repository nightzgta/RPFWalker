use crate::crypto::{self, KeyMaterial};
use crate::inflate::{encode_stored_deflate, inflate_deflate};
use crate::into_boxed_buffer;
use std::collections::{HashMap, VecDeque};
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Seek, SeekFrom};
use std::os::windows::fs::MetadataExt;
use std::path::{Component, Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

pub(crate) const RPF7_MAGIC: u32 = 0x5250_4637;
pub(crate) const ONYX_MAGIC: u32 = 0x4F4E_5958;
pub(crate) const DIR_IDENT: u32 = 0x7FFF_FF00;

pub(crate) const ENC_NONE: u32 = 0;
pub(crate) const ENC_OPEN: u32 = 0x4E45_504F;
const ENC_AES: u32 = 0x0FFF_FFF9;
const ENC_NG: u32 = 0x0FEF_FFFF;

pub(crate) const RSC7_MAGIC: u32 = 0x3743_5352;
const MAX_CACHED_ARCHIVES: usize = 4096;
const MAX_DIRECTORY_DEPTH: usize = 256;
const MAX_TOC_BYTES: u64 = 128 * 1024 * 1024;
const MAX_ENTRIES: u32 = 1_000_000;

pub const STATUS_OK: i32 = 0;
pub const STATUS_USAGE: i32 = 1;
pub const STATUS_KEYS_REQUIRED: i32 = 2;
pub const STATUS_NOT_FOUND: i32 = 3;
pub const STATUS_FAILED: i32 = 4;
pub const STATUS_CANCELLED: i32 = 5;
pub const STATUS_FALLBACK_REQUIRED: i32 = 10;

#[derive(Debug)]
pub(crate) enum RpfErr {
    Usage(String),
    KeysRequired(String),
    NotFound(String),
    Failed(String),
    Cancelled,
    Fallback(String),
    InvalidToc(String),
}

impl RpfErr {
    pub(crate) fn status(&self) -> i32 {
        match self {
            RpfErr::Usage(_) => STATUS_USAGE,
            RpfErr::KeysRequired(_) => STATUS_KEYS_REQUIRED,
            RpfErr::NotFound(_) => STATUS_NOT_FOUND,
            RpfErr::Failed(_) | RpfErr::InvalidToc(_) => STATUS_FAILED,
            RpfErr::Cancelled => STATUS_CANCELLED,
            RpfErr::Fallback(_) => STATUS_FALLBACK_REQUIRED,
        }
    }

    pub(crate) fn message(&self) -> &str {
        match self {
            RpfErr::Usage(m)
            | RpfErr::KeysRequired(m)
            | RpfErr::NotFound(m)
            | RpfErr::Failed(m)
            | RpfErr::Fallback(m)
            | RpfErr::InvalidToc(m) => m,
            RpfErr::Cancelled => "Operation cancelled.",
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub(crate) enum RpfEnc {
    None,
    Open,
    Aes,
    Ng,
    Unknown(u32),
}

impl RpfEnc {
    pub(crate) fn from_u32(v: u32) -> Self {
        match v {
            ENC_NONE => Self::None,
            ENC_OPEN => Self::Open,
            ENC_AES => Self::Aes,
            ENC_NG => Self::Ng,
            other => Self::Unknown(other),
        }
    }

    fn as_label(self) -> String {
        match self {
            Self::None => "NONE".to_string(),
            Self::Open => "OPEN".to_string(),
            Self::Aes => "AES".to_string(),
            Self::Ng => "NG".to_string(),
            Self::Unknown(v) => v.to_string(),
        }
    }

    fn needs_keys(self) -> bool {
        !matches!(self, Self::None | Self::Open)
    }
}

#[derive(Clone)]
pub(crate) struct DirEntry {
    pub(crate) name: String,
    pub(crate) name_lower: String,
    pub(crate) path: String,
    pub(crate) entries_index: u32,
    pub(crate) entries_count: u32,
    pub(crate) dirs: Vec<usize>,
    pub(crate) files: Vec<usize>,
    pub(crate) subtree_size: u64,
}

#[derive(Clone)]
pub(crate) struct BinaryEntry {
    pub(crate) file_offset: u32,
    pub(crate) file_size: u32,
    pub(crate) uncompressed_size: u32,
    pub(crate) is_encrypted: bool,
}

#[derive(Clone)]
pub(crate) struct ResourceEntry {
    pub(crate) file_offset: u32,
    pub(crate) file_size: u32,
    pub(crate) sys_flags: u32,
    pub(crate) gfx_flags: u32,
    pub(crate) is_encrypted: bool,
}

#[derive(Clone)]
pub(crate) enum EntryKind {
    Directory(DirEntry),
    Binary {
        name: String,
        name_lower: String,
        path: String,
        bin: BinaryEntry,
    },
    Resource {
        name: String,
        name_lower: String,
        path: String,
        res: ResourceEntry,
    },
}

impl EntryKind {
    pub(crate) fn name(&self) -> &str {
        match self {
            Self::Directory(d) => &d.name,
            Self::Binary { name, .. } | Self::Resource { name, .. } => name,
        }
    }

    pub(crate) fn name_lower(&self) -> &str {
        match self {
            Self::Directory(d) => &d.name_lower,
            Self::Binary { name_lower, .. } | Self::Resource { name_lower, .. } => name_lower,
        }
    }

    pub(crate) fn path(&self) -> &str {
        match self {
            Self::Directory(d) => &d.path,
            Self::Binary { path, .. } | Self::Resource { path, .. } => path,
        }
    }

    pub(crate) fn file_size_for_listing(&self) -> u64 {
        match self {
            Self::Directory(_) => 0,
            Self::Binary { bin, .. } => bin.get_file_size(),
            Self::Resource { res, .. } => res.get_file_size(),
        }
    }

    fn is_nested_rpf_candidate(&self) -> bool {
        matches!(self, Self::Binary { name_lower, path, .. } if name_lower.ends_with(".rpf") && is_valid_archive_path(path))
    }
}

impl BinaryEntry {
    #[inline]
    pub(crate) fn get_file_size(&self) -> u64 {
        if self.file_size == 0 {
            self.uncompressed_size as u64
        } else {
            self.file_size as u64
        }
    }
}

impl ResourceEntry {
    #[inline]
    pub(crate) fn system_size(&self) -> u32 {
        flags_size(self.sys_flags)
    }

    #[inline]
    pub(crate) fn graphics_size(&self) -> u32 {
        flags_size(self.gfx_flags)
    }

    #[inline]
    fn version(&self) -> u32 {
        let sv = (self.sys_flags >> 28) & 0xF;
        let gv = (self.gfx_flags >> 28) & 0xF;
        (sv << 4) + gv
    }

    #[inline]
    pub(crate) fn get_file_size(&self) -> u64 {
        if self.file_size == 0 {
            (self.system_size() as u64) + (self.graphics_size() as u64)
        } else {
            self.file_size as u64
        }
    }
}

#[inline]
fn flags_size(flags: u32) -> u32 {
    let s0 = ((flags >> 27) & 0x1) << 0;
    let s1 = ((flags >> 26) & 0x1) << 1;
    let s2 = ((flags >> 25) & 0x1) << 2;
    let s3 = ((flags >> 24) & 0x1) << 3;
    let s4 = ((flags >> 17) & 0x7F) << 4;
    let s5 = ((flags >> 11) & 0x3F) << 5;
    let s6 = ((flags >> 7) & 0xF) << 6;
    let s7 = ((flags >> 5) & 0x3) << 7;
    let s8 = ((flags >> 4) & 0x1) << 8;
    let ss = flags & 0xF;
    let base_size = 0x200u32.wrapping_shl(ss);
    base_size.wrapping_mul(s0 + s1 + s2 + s3 + s4 + s5 + s6 + s7 + s8)
}

#[inline]
fn is_valid_archive_path(path: &str) -> bool {
    if path.is_empty() {
        return false;
    }
    if path.chars().count() > 500 {
        return false;
    }
    let mut dir_sep_count = 0usize;
    for ch in path.chars() {
        if ch == ':' || ch == ';' {
            return false;
        }
        if ch == '/' || ch == '\\' {
            dir_sep_count += 1;
        }
    }
    dir_sep_count <= 20
}

pub(crate) struct ParsedRpf {
    pub(crate) name: String,
    pub(crate) start_pos: u64,
    pub(crate) file_size: u64,
    pub(crate) version: u32,
    pub(crate) encryption: RpfEnc,
    pub(crate) entry_count: u32,
    pub(crate) names_len: u32,
    pub(crate) encryption_flag: u32,
    pub(crate) protection_entries_removed: u32,
    pub(crate) total_file_count: u32,
    pub(crate) total_folder_count: u32,
    pub(crate) total_resource_count: u32,
    pub(crate) total_binary_count: u32,
    pub(crate) entries: Vec<EntryKind>,
}

struct CachedRoot {
    file_len: u64,
    last_write_time: u64,
    last_access: u64,
    root: Arc<ParsedRpf>,
    nested: HashMap<String, Arc<ParsedRpf>>,
    nested_has_children_by_offset: HashMap<u64, bool>,
}

struct ArchiveCache {
    entries: HashMap<String, CachedRoot>,
    access_counter: u64,
}

impl ArchiveCache {
    fn new() -> Self {
        Self {
            entries: HashMap::new(),
            access_counter: 0,
        }
    }

    fn invalidate(&mut self, archive_path: Option<&str>) {
        match archive_path {
            None | Some("") => self.entries.clear(),
            Some(path) => {
                let key = normalize_fs_cache_key(path);
                self.entries.remove(&key);
            }
        }
    }

    fn evict_if_full(&mut self, inserting_key: &str) {
        if self.entries.len() < MAX_CACHED_ARCHIVES || self.entries.contains_key(inserting_key) {
            return;
        }
        let mut oldest_key: Option<String> = None;
        let mut oldest_access = u64::MAX;
        for (k, v) in &self.entries {
            if v.last_access < oldest_access {
                oldest_access = v.last_access;
                oldest_key = Some(k.clone());
            }
        }
        if let Some(k) = oldest_key {
            self.entries.remove(&k);
        }
    }
}

static ARCHIVE_CACHE: Mutex<Option<ArchiveCache>> = Mutex::new(None);

fn with_cache<F, R>(f: F) -> Result<R, RpfErr>
where
    F: FnOnce(&mut ArchiveCache) -> R,
{
    let mut guard = ARCHIVE_CACHE
        .lock()
        .map_err(|_| RpfErr::Failed("Archive cache lock poisoned.".to_string()))?;
    let cache = guard.get_or_insert_with(ArchiveCache::new);
    Ok(f(cache))
}

fn normalize_fs_cache_key(path: &str) -> String {
    let normalized = normalize_fs_path(path);
    normalized.to_lowercase()
}

fn normalize_fs_path(path: &str) -> String {
    let trimmed = path.trim();
    if trimmed.is_empty() {
        return String::new();
    }
    let pb = PathBuf::from(trimmed);
    let abs = if pb.is_absolute() {
        pb
    } else if let Ok(cwd) = std::env::current_dir() {
        cwd.join(pb)
    } else {
        pb
    };
    let mut out = PathBuf::new();
    for comp in abs.components() {
        match comp {
            Component::CurDir => {}
            Component::ParentDir => {
                out.pop();
            }
            _ => out.push(comp.as_os_str()),
        }
    }
    out.to_string_lossy().into_owned()
}

pub(crate) fn invalidate_cache_for_path(path: Option<&str>) {
    let _ = with_cache(|cache| cache.invalidate(path));
}

pub(crate) fn normalize_archive_selector(s: &str) -> String {
    s.replace('/', "\\")
        .trim_matches('\\')
        .to_lowercase()
}

pub(crate) fn utf16_ptr_to_string(ptr: *const u16) -> Option<String> {
    if ptr.is_null() {
        return None;
    }
    unsafe {
        let mut len = 0usize;
        while *ptr.add(len) != 0 {
            len += 1;
        }
        let slice = std::slice::from_raw_parts(ptr, len);
        Some(String::from_utf16_lossy(slice))
    }
}

fn read_exact_at(file: &mut File, offset: u64, buf: &mut [u8]) -> Result<(), RpfErr> {
    file.seek(SeekFrom::Start(offset))
        .map_err(|e| RpfErr::Failed(format!("Seek failed at {}: {}", offset, e)))?;
    file.read_exact(buf)
        .map_err(|e| RpfErr::Failed(format!("Read failed at {} ({} bytes): {}", offset, buf.len(), e)))?;
    Ok(())
}

fn peek_rpf_header(file: &mut File, offset: u64, stream_len: u64) -> Option<(u32, u32, u32, RpfEnc)> {
    if offset.saturating_add(16) > stream_len {
        return None;
    }
    let mut buf = [0u8; 16];
    if file.seek(SeekFrom::Start(offset)).is_err() {
        return None;
    }
    if file.read_exact(&mut buf).is_err() {
        return None;
    }
    let version = u32::from_le_bytes(buf[0..4].try_into().unwrap());
    let entry_count = u32::from_le_bytes(buf[4..8].try_into().unwrap());
    let names_len = u32::from_le_bytes(buf[8..12].try_into().unwrap());
    let enc = RpfEnc::from_u32(u32::from_le_bytes(buf[12..16].try_into().unwrap()));
    Some((version, entry_count, names_len, enc))
}

pub(crate) fn parse_rpf_header(
    file: &mut File,
    stream_len: u64,
    start_pos: u64,
    archive_name: &str,
    root_rel_path: &str,
    archive_file_size: u64,
    keys: Option<&Arc<KeyMaterial>>,
) -> Result<ParsedRpf, RpfErr> {
    parse_rpf_header_impl(
        file, stream_len, start_pos, archive_name, root_rel_path, archive_file_size, keys, false,
    )
}

pub(crate) fn parse_rpf_for_recovery(
    file: &mut File,
    archive_len: u64,
    archive_name: &str,
    keys: Option<&Arc<KeyMaterial>>,
) -> Result<ParsedRpf, RpfErr> {
    parse_rpf_header_impl(file, archive_len, 0, archive_name, archive_name, archive_len, keys, true)
}

fn parse_rpf_header_impl(
    file: &mut File,
    stream_len: u64,
    start_pos: u64,
    archive_name: &str,
    root_rel_path: &str,
    archive_file_size: u64,
    keys: Option<&Arc<KeyMaterial>>,
    recover: bool,
) -> Result<ParsedRpf, RpfErr> {
    let archive_end = start_pos
        .checked_add(archive_file_size)
        .filter(|&end| end <= stream_len)
        .ok_or_else(|| RpfErr::Failed("RPF archive extends beyond the source file.".to_string()))?;
    if start_pos.saturating_add(16) > archive_end {
        return Err(RpfErr::Failed("Invalid RPF7 archive header.".to_string()));
    }
    let mut hdr = [0u8; 16];
    read_exact_at(file, start_pos, &mut hdr)?;
    let version = u32::from_le_bytes(hdr[0..4].try_into().unwrap());
    if version != RPF7_MAGIC && version != ONYX_MAGIC {
        return Err(RpfErr::Failed("Invalid Resource - not GTAV!".to_string()));
    }

    let mut toc_limit = archive_end;
    let (entry_count, names_len, enc_raw) = if version == ONYX_MAGIC {
        if archive_file_size < 32 {
            return Err(RpfErr::Failed("The ONYX recovery footer is incomplete.".to_string()));
        }
        toc_limit -= 16;
        let mut footer = [0u8; 16];
        read_exact_at(file, toc_limit, &mut footer)?;
        if u32::from_le_bytes(footer[12..16].try_into().unwrap()) != ONYX_MAGIC {
            return Err(RpfErr::Failed("The ONYX recovery footer is missing.".to_string()));
        }
        (
            u32::from_le_bytes(footer[0..4].try_into().unwrap()),
            u32::from_le_bytes(footer[4..8].try_into().unwrap()),
            u32::from_le_bytes(footer[8..12].try_into().unwrap()),
        )
    } else {
        (
            u32::from_le_bytes(hdr[4..8].try_into().unwrap()),
            u32::from_le_bytes(hdr[8..12].try_into().unwrap()),
            u32::from_le_bytes(hdr[12..16].try_into().unwrap()),
        )
    };
    let encryption = RpfEnc::from_u32(enc_raw);

    if encryption.needs_keys() && keys.is_none() {
        return Err(RpfErr::KeysRequired(
            "GTA V encryption keys are not loaded.".to_string(),
        ));
    }

    let entries_bytes_len = (entry_count as u64)
        .checked_mul(16)
        .ok_or_else(|| RpfErr::Failed("Entry table overflow.".to_string()))?;
    let names_bytes_len = names_len as u64;
    let toc_end = start_pos
        .checked_add(16)
        .and_then(|v| v.checked_add(entries_bytes_len))
        .and_then(|v| v.checked_add(names_bytes_len))
        .ok_or_else(|| RpfErr::Failed("Archive TOC size overflow.".to_string()))?;
    if toc_end > toc_limit || toc_end - start_pos > MAX_TOC_BYTES || entry_count > MAX_ENTRIES {
        return Err(RpfErr::InvalidToc(format!(
            "{archive_name}: invalid RPF table (entries: {entry_count}, names: {names_bytes_len} bytes, table ends at byte {}, archive size: {archive_file_size} bytes).",
            toc_end - start_pos
        )));
    }

    let mut entries_data = vec![0u8; entries_bytes_len as usize];
    let mut names_data = vec![0u8; names_bytes_len as usize];
    read_exact_at(file, start_pos + 16, &mut entries_data)?;
    file.read_exact(&mut names_data)
        .map_err(|e| RpfErr::Failed(format!("Failed reading RPF names: {}", e)))?;

    match encryption {
        RpfEnc::None | RpfEnc::Open => {}
        RpfEnc::Aes => {
            let k = keys.unwrap();
            crypto::decrypt_aes(&mut entries_data, k);
            crypto::decrypt_aes(&mut names_data, k);
        }
        RpfEnc::Ng | RpfEnc::Unknown(_) => {
            let k = keys.unwrap();
            crate::archivefix::decrypt_ng_tables(
                &mut entries_data, &mut names_data, archive_name, archive_file_size as u32, k,
            ).map_err(|error| RpfErr::InvalidToc(format!("{archive_name}: {error}")))?;
        }
    }

    if entry_count == 0 {
        return Err(RpfErr::Failed("RPF archive has 0 entries.".to_string()));
    }

    let mut entries = Vec::with_capacity(entry_count as usize);
    let mut total_file_count = 0u32;
    let mut total_folder_count = 0u32;
    let mut total_resource_count = 0u32;
    let mut total_binary_count = 0u32;

    for i in 0..(entry_count as usize) {
        let rec = &entries_data[i * 16..i * 16 + 16];
        let y = u32::from_le_bytes(rec[0..4].try_into().unwrap());
        let x = u32::from_le_bytes(rec[4..8].try_into().unwrap());
        let w2 = u32::from_le_bytes(rec[8..12].try_into().unwrap());
        let w3 = u32::from_le_bytes(rec[12..16].try_into().unwrap());

        if x == DIR_IDENT {
            total_folder_count += 1;
            let name = read_toc_name(&names_data, y as usize)?;
            let name_lower = name.to_lowercase();
            entries.push(EntryKind::Directory(DirEntry {
                name,
                name_lower,
                path: String::new(),
                entries_index: w2,
                entries_count: w3,
                dirs: Vec::new(),
                files: Vec::new(),
                subtree_size: 0,
            }));
        } else if (x & 0x8000_0000) == 0 {
            total_binary_count += 1;
            total_file_count += 1;
            let buf = u64::from_le_bytes(rec[0..8].try_into().unwrap());
            let name_offset = (buf & 0xFFFF) as u32;
            let file_size = ((buf >> 16) & 0xFF_FFFF) as u32;
            let file_offset = ((buf >> 40) & 0xFF_FFFF) as u32;
            let enc_type = w3;
            let is_encrypted = match enc_type {
                0 => false,
                1 => true,
                _ => return Err(RpfErr::Failed("Error in RPF7 file entry.".to_string())),
            };
            let name = read_toc_name(&names_data, name_offset as usize)?;
            let name_lower = name.to_lowercase();
            entries.push(EntryKind::Binary {
                name,
                name_lower,
                path: String::new(),
                bin: BinaryEntry {
                    file_offset,
                    file_size,
                    uncompressed_size: w2,
                    is_encrypted,
                },
            });
        } else {
            total_resource_count += 1;
            total_file_count += 1;
            let name_offset = u16::from_le_bytes(rec[0..2].try_into().unwrap()) as u32;
            let mut file_size = (rec[2] as u32) | ((rec[3] as u32) << 8) | ((rec[4] as u32) << 16);
            let file_offset =
                ((rec[5] as u32) | ((rec[6] as u32) << 8) | ((rec[7] as u32) << 16)) & 0x7F_FFFF;
            if file_size == 0xFF_FFFF {
                let abs_off = start_pos + (file_offset as u64) * 512;
                let mut fbuf = [0u8; 16];
                read_exact_at(file, abs_off, &mut fbuf)?;
                file_size = ((fbuf[7] as u32) << 0)
                    | ((fbuf[14] as u32) << 8)
                    | ((fbuf[5] as u32) << 16)
                    | ((fbuf[2] as u32) << 24);
            }
            let name = read_toc_name(&names_data, name_offset as usize)?;
            let name_lower = name.to_lowercase();
            let is_encrypted = name_lower.ends_with(".ysc");
            entries.push(EntryKind::Resource {
                name,
                name_lower,
                path: String::new(),
                res: ResourceEntry {
                    file_offset,
                    file_size,
                    sys_flags: w2,
                    gfx_flags: w3,
                    is_encrypted,
                },
            });
        }
    }

    if !matches!(entries[0], EntryKind::Directory(_)) {
        return Err(RpfErr::Failed(
            "RPF7 root entry is not a directory.".to_string(),
        ));
    }

    let root_path_lower = root_rel_path.to_lowercase();
    if let EntryKind::Directory(ref mut root_dir) = entries[0] {
        root_dir.path = root_path_lower;
    }

    let skip_protection = recover || version == ONYX_MAGIC;
    let is_mirz = skip_protection && entries.iter().any(|entry| {
        matches!(entry.name_lower(), "mirz><;;" | "mirz1234")
    });
    let mut protection_entries_removed = 0;
    let mut stack = vec![(0, 0)];
    let mut visited = vec![false; entries.len()];
    visited[0] = true;
    let mut order: Vec<usize> = Vec::with_capacity(entry_count as usize);
    while let Some((dir_idx, depth)) = stack.pop() {
        if depth > MAX_DIRECTORY_DEPTH {
            return Err(RpfErr::Failed("RPF directory depth limit exceeded.".to_string()));
        }
        order.push(dir_idx);
        let (dir_path, start_i, count) = match &entries[dir_idx] {
            EntryKind::Directory(d) => (d.path.clone(), d.entries_index as usize, d.entries_count as usize),
            _ => continue,
        };
        if count == 0 {
            continue;
        }
        let end_i = start_i
            .checked_add(count)
            .filter(|&end| end <= entries.len())
            .ok_or_else(|| RpfErr::Failed("RPF directory entries are out of range.".to_string()))?;
        let mut child_dirs = Vec::new();
        let mut child_files = Vec::new();
        for ci in start_i..end_i {
            if skip_protection && is_protection_entry(&entries[ci], is_mirz) {
                protection_entries_removed += 1;
                continue;
            }
            if std::mem::replace(&mut visited[ci], true) {
                return Err(RpfErr::Failed("RPF directory references an entry more than once.".to_string()));
            }
            match &mut entries[ci] {
                EntryKind::Directory(child) => {
                    child.path = format!("{}\\{}", dir_path, child.name_lower);
                    child_dirs.push(ci);
                    stack.push((ci, depth + 1));
                }
                EntryKind::Binary { name_lower, path, .. }
                | EntryKind::Resource { name_lower, path, .. } => {
                    *path = format!("{}\\{}", dir_path, name_lower);
                    child_files.push(ci);
                }
            }
        }
        if let EntryKind::Directory(ref mut d) = entries[dir_idx] {
            d.dirs = child_dirs;
            d.files = child_files;
        }
    }

    // Bottom-up subtree size computation so browse responses are O(children)
    for &dir_idx in order.iter().rev() {
        let (dirs, files) = match &entries[dir_idx] {
            EntryKind::Directory(d) => (d.dirs.clone(), d.files.clone()),
            _ => continue,
        };
        let mut sum = 0u64;
        for fidx in files {
            sum = sum.saturating_add(entries[fidx].file_size_for_listing());
        }
        for didx in dirs {
            if let EntryKind::Directory(sub) = &entries[didx] {
                sum = sum.saturating_add(sub.subtree_size);
            }
        }
        if let EntryKind::Directory(ref mut d) = entries[dir_idx] {
            d.subtree_size = sum;
        }
    }

    Ok(ParsedRpf {
        name: archive_name.to_string(),
        start_pos,
        file_size: archive_file_size,
        version,
        encryption,
        entry_count,
        names_len,
        encryption_flag: enc_raw,
        protection_entries_removed,
        total_file_count,
        total_folder_count,
        total_resource_count,
        total_binary_count,
        entries,
    })
}

fn is_protection_entry(entry: &EntryKind, is_mirz: bool) -> bool {
    let name = entry.name_lower();
    if matches!(entry, EntryKind::Directory(_)) {
        matches!(name, ")-gk/c" | "@825b:0:45:0" | "@825b:0:45;0")
            || (name.starts_with("__onyx_") && name.ends_with("_protected__"))
    } else {
        is_mirz && matches!(name, "mirz><;;" | "mirz1234" | "mirz.meta")
    }
}

fn read_toc_name(names_data: &[u8], offset: usize) -> Result<String, RpfErr> {
    if offset >= names_data.len() {
        return Err(RpfErr::Failed("RPF name offset out of range.".to_string()));
    }
    let tail = &names_data[offset..];
    let nul_pos = tail.iter().position(|&b| b == 0).unwrap_or(tail.len());
    Ok(display_toc_name(&tail[..nul_pos]))
}

// Clothing packs sometimes number variants with a single byte past 'z'.
// A lossy UTF-8 conversion collapses many distinct archive paths into one.
// Keep ordinary UTF-8 intact and escape raw bytes and Windows-invalid '|'
// with a reversible notation. Double the literal opening delimiter.
fn display_toc_name(raw: &[u8]) -> String {
    use std::fmt::Write as _;
    let mut name = String::with_capacity(raw.len());
    let mut remaining = 256;
    for chunk in raw.utf8_chunks() {
        for c in chunk.valid().chars() {
            if remaining == 0 { return name; }
            remaining -= 1;
            match c {
                '⟦' => name.push_str("⟦⟦"),
                '|' => name.push_str("⟦7C⟧"),
                '\x7f' => name.push_str("⟦7F⟧"),
                _ => name.push(c),
            }
        }
        for b in chunk.invalid() {
            if remaining == 0 { return name; }
            remaining -= 1;
            let _ = write!(name, "⟦{b:02X}⟧");
        }
    }
    name
}

pub(crate) fn append_toc_name(name: &str, table: &mut Vec<u8>) {
    let mut tail = name;
    while let Some(pos) = tail.find('⟦') {
        table.extend_from_slice(&tail.as_bytes()[..pos]);
        tail = &tail[pos + '⟦'.len_utf8()..];
        if let Some(literal) = tail.strip_prefix('⟦') {
            tail = literal;
        } else if let Some(hex) = tail.get(..2) {
            if let Some(rest) = tail[2..].strip_prefix('⟧') {
                if let Ok(byte @ (0x7c | 0x7f..=0xff)) = u8::from_str_radix(hex, 16) {
                    table.push(byte);
                    tail = rest;
                    continue;
                }
            }
        }
        table.extend_from_slice("⟦".as_bytes());
    }
    table.extend_from_slice(tail.as_bytes());
}

fn open_archive_read(archive_path: &str) -> Result<(File, String, String, u64, u64), RpfErr> {
    if archive_path.trim().is_empty() {
        return Err(RpfErr::Usage("No .rpf path provided.".to_string()));
    }
    let full = normalize_fs_path(archive_path);
    let key = full.to_lowercase();
    let file = OpenOptions::new()
        .read(true)
        .open(&full)
        .map_err(|e| {
            if e.kind() == std::io::ErrorKind::NotFound {
                RpfErr::NotFound(format!("File not found: {}", full))
            } else {
                RpfErr::Failed(format!("Failed to open '{}': {}", full, e))
            }
        })?;
    let meta = file
        .metadata()
        .map_err(|e| RpfErr::Failed(format!("Metadata failed for '{}': {}", full, e)))?;
    Ok((file, full, key, meta.len(), meta.last_write_time()))
}

fn get_or_load_root(archive_path: &str, use_cache: bool) -> Result<(File, u64, String, Arc<ParsedRpf>), RpfErr> {
    let (mut file, full, cache_key, file_len, mtime) = open_archive_read(archive_path)?;

    if use_cache {
        let cached = with_cache(|cache| {
            if let Some(existing) = cache.entries.get_mut(&cache_key) {
                if existing.file_len == file_len && existing.last_write_time == mtime {
                    cache.access_counter += 1;
                    existing.last_access = cache.access_counter;
                    return Some(Arc::clone(&existing.root));
                }
                cache.entries.remove(&cache_key);
            }
            None
        })?;
        if let Some(root) = cached {
            return Ok((file, file_len, cache_key, root));
        }
    }

    let keys = crypto::get_keys();

    let file_name = Path::new(&full)
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("archive.rpf");
    let root = Arc::new(parse_rpf_header(
        &mut file,
        file_len,
        0,
        file_name,
        file_name,
        file_len,
        keys.as_ref(),
    )?);

    if use_cache {
        with_cache(|cache| {
            cache.evict_if_full(&cache_key);
            cache.access_counter += 1;
            let access = cache.access_counter;
            cache.entries.insert(
                cache_key.clone(),
                CachedRoot {
                    file_len,
                    last_write_time: mtime,
                    last_access: access,
                    root: Arc::clone(&root),
                    nested: HashMap::new(),
                    nested_has_children_by_offset: HashMap::new(),
                },
            );
        })?;
    }

    Ok((file, file_len, cache_key, root))
}

fn get_or_load_nested(
    cache_key: &str,
    use_cache: bool,
    file: &mut File,
    stream_len: u64,
    parent: &ParsedRpf,
    entry_idx: usize,
) -> Result<Arc<ParsedRpf>, RpfErr> {
    let (nested_name, nested_path_lower, file_offset, file_size) = match &parent.entries[entry_idx] {
        EntryKind::Binary {
            name,
            path,
            bin,
            ..
        } => (
            name.clone(),
            normalize_archive_selector(path),
            bin.file_offset,
            bin.get_file_size(),
        ),
        _ => return Err(RpfErr::Failed("Target entry is not a binary RPF.".to_string())),
    };

    if use_cache {
        let hit = with_cache(|cache| {
            cache
                .entries
                .get(cache_key)
                .and_then(|c| c.nested.get(&nested_path_lower).cloned())
        })?;
        if let Some(child) = hit {
            return Ok(child);
        }
    }

    let relative_offset = u64::from(file_offset) * 512;
    let child_offset = parent.start_pos + relative_offset;
    if relative_offset == 0
        || file_size < 16
        || relative_offset.saturating_add(file_size) > parent.file_size
    {
        return Err(RpfErr::Failed(format!(
            "Nested RPF archive header is unreadable: {}",
            parent.entries[entry_idx].path()
        )));
    }

    let keys = crypto::get_keys();

    let child = Arc::new(parse_rpf_header(
        file,
        stream_len,
        child_offset,
        &nested_name,
        parent.entries[entry_idx].path(),
        file_size,
        keys.as_ref(),
    )?);

    if use_cache {
        with_cache(|cache| {
            if let Some(c) = cache.entries.get_mut(cache_key) {
                c.nested.insert(nested_path_lower, Arc::clone(&child));
            }
        })?;
    }

    Ok(child)
}

fn push_len_str(buf: &mut Vec<u8>, s: &str) {
    let bytes = s.as_bytes();
    buf.extend_from_slice(&(bytes.len() as u32).to_le_bytes());
    buf.extend_from_slice(bytes);
}

fn browse_internal(archive_path: &str, selector: Option<&str>) -> Result<Vec<u8>, RpfErr> {
    let (mut file, stream_len, cache_key, root_rpf) = get_or_load_root(archive_path, true)?;
    let mut current_archive = Arc::clone(&root_rpf);
    let mut current_dir_idx = 0usize;

    if let Some(sel) = selector.filter(|s| !s.trim().is_empty()) {
        let normalized = normalize_archive_selector(sel);
        let root_norm = normalize_archive_selector(root_rpf.entries[0].path());
        if normalized != root_norm {
            let prefix = format!("{}\\", root_norm);
            let relative = if let Some(rest) = normalized.strip_prefix(&prefix) {
                rest
            } else {
                normalized.as_str()
            };

            for seg in relative.split('\\').filter(|s| !s.is_empty()) {
                let seg_lower = seg.to_lowercase();
                let (dirs, files) = match &current_archive.entries[current_dir_idx] {
                    EntryKind::Directory(d) => (&d.dirs, &d.files),
                    _ => return Err(RpfErr::NotFound(format!("RPF folder not found: {}", sel))),
                };

                let mut next_dir: Option<usize> = None;
                for &didx in dirs {
                    if current_archive.entries[didx].name_lower() == seg_lower {
                        next_dir = Some(didx);
                        break;
                    }
                }
                if let Some(didx) = next_dir {
                    current_dir_idx = didx;
                    continue;
                }

                let mut next_rpf: Option<usize> = None;
                for &fidx in files {
                    let e = &current_archive.entries[fidx];
                    if e.is_nested_rpf_candidate() && e.name_lower() == seg_lower {
                        next_rpf = Some(fidx);
                        break;
                    }
                }
                let rpf_idx = next_rpf
                    .ok_or_else(|| RpfErr::NotFound(format!("RPF folder not found: {}", sel)))?;
                current_archive = get_or_load_nested(
                    &cache_key,
                    true,
                    &mut file,
                    stream_len,
                    &current_archive,
                    rpf_idx,
                )?;
                current_dir_idx = 0;
            }
        }
    }

    let dir = match &current_archive.entries[current_dir_idx] {
        EntryKind::Directory(d) => d,
        _ => return Err(RpfErr::Failed("Target entry is not a directory.".to_string())),
    };

    let mut out = Vec::with_capacity(4096);
    push_len_str(&mut out, &dir.name);
    push_len_str(&mut out, &dir.path);
    out.extend_from_slice(&dir.subtree_size.to_le_bytes());
    let dir_has_children = (!dir.dirs.is_empty() || !dir.files.is_empty()) as u8;
    out.push(dir_has_children);

    out.extend_from_slice(&(dir.dirs.len() as u32).to_le_bytes());
    for &didx in &dir.dirs {
        if let EntryKind::Directory(sub) = &current_archive.entries[didx] {
            push_len_str(&mut out, &sub.name);
            push_len_str(&mut out, &sub.path);
            out.extend_from_slice(&sub.subtree_size.to_le_bytes());
            let hc = (!sub.dirs.is_empty() || !sub.files.is_empty()) as u8;
            out.push(hc);
        }
    }

    out.extend_from_slice(&(dir.files.len() as u32).to_le_bytes());
    for &fidx in &dir.files {
        let entry = &current_archive.entries[fidx];
        let is_nested = entry.is_nested_rpf_candidate();
        let kind: u8 = if is_nested {
            2 // rpf
        } else if matches!(entry, EntryKind::Resource { .. }) {
            1 // resource
        } else {
            0 // binary
        };
        let fsize = entry.file_size_for_listing();
        let mut has_children = false;
        if let EntryKind::Binary { path, bin, .. } = entry {
            if is_nested {
                let nested_key = normalize_archive_selector(path);
                let child_offset = current_archive.start_pos + (bin.file_offset as u64) * 512;
                let cached_hc = with_cache(|cache| {
                    if let Some(c) = cache.entries.get(&cache_key) {
                        if let Some(child) = c.nested.get(&nested_key) {
                            if let Some(EntryKind::Directory(r)) = child.entries.first() {
                                return Some(!r.dirs.is_empty() || !r.files.is_empty());
                            }
                        }
                        if let Some(&hc) = c.nested_has_children_by_offset.get(&child_offset) {
                            return Some(hc);
                        }
                    }
                    None
                })?;

                if let Some(hc) = cached_hc {
                    has_children = hc;
                } else {
                    if fsize >= 16 && child_offset + 16 <= stream_len {
                        if let Some((nv, ncount, _, _)) =
                            peek_rpf_header(&mut file, child_offset, stream_len)
                        {
                            has_children = nv == ONYX_MAGIC || (nv == RPF7_MAGIC && ncount > 1);
                        }
                    }
                    let _ = with_cache(|cache| {
                        if let Some(c) = cache.entries.get_mut(&cache_key) {
                            c.nested_has_children_by_offset
                                .insert(child_offset, has_children);
                        }
                    });
                }
            }
        }

        out.push(kind);
        push_len_str(&mut out, entry.name());
        push_len_str(&mut out, entry.path());
        out.extend_from_slice(&fsize.to_le_bytes());
        out.push(has_children as u8);
    }

    Ok(out)
}

#[derive(Default)]
struct ScanTotals {
    grand_rpf: u32,
    grand_files: u32,
    grand_folders: u32,
    grand_resources: u32,
    grand_binaries: u32,
}

fn scan_totals_recursive(
    file: &mut File,
    stream_len: u64,
    cache_key: &str,
    archive: &ParsedRpf,
) -> ScanTotals {
    let mut totals = ScanTotals {
        grand_rpf: 1,
        grand_files: 1,
        grand_folders: 0,
        grand_resources: 0,
        grand_binaries: 0,
    };

    for (idx, entry) in archive.entries.iter().enumerate() {
        match entry {
            EntryKind::Binary { .. } => {
                if entry.is_nested_rpf_candidate() {
                    if let Ok(child) =
                        get_or_load_nested(cache_key, true, file, stream_len, archive, idx)
                    {
                        let sub = scan_totals_recursive(file, stream_len, cache_key, &child);
                        totals.grand_rpf += sub.grand_rpf;
                        totals.grand_files += sub.grand_files;
                        totals.grand_folders += sub.grand_folders;
                        totals.grand_resources += sub.grand_resources;
                        totals.grand_binaries += sub.grand_binaries;
                    }
                } else {
                    totals.grand_binaries += 1;
                    totals.grand_files += 1;
                }
            }
            EntryKind::Resource { .. } => {
                totals.grand_resources += 1;
                totals.grand_files += 1;
            }
            EntryKind::Directory(_) => {
                totals.grand_folders += 1;
            }
        }
    }
    totals
}

fn info_internal(archive_path: &str, selector: Option<&str>) -> Result<Vec<u8>, RpfErr> {
    let (mut file, stream_len, cache_key, root) = get_or_load_root(archive_path, true)?;
    let mut target_archive = Arc::clone(&root);
    let mut current_dir_idx = 0usize;
    let mut full_path = normalize_fs_path(archive_path);

    if let Some(sel) = selector.filter(|s| !s.trim().is_empty()) {
        let normalized = normalize_archive_selector(sel);
        let root_norm = normalize_archive_selector(root.entries[0].path());
        if normalized != root_norm {
            let trimmed = sel.trim().replace('/', "\\");
            let trimmed_root = format!("{}\\", root.entries[0].path());
            let relative_orig = if trimmed.to_lowercase().starts_with(&trimmed_root.to_lowercase()) {
                &trimmed[trimmed_root.len()..]
            } else {
                trimmed.as_str()
            };

            let mut seg_trail: Vec<String> = Vec::new();
            let mut last_nested_rpf_depth: usize = 0;

            for seg in relative_orig.split('\\').filter(|s| !s.is_empty()) {
                let seg_lower = seg.to_lowercase();
                let (dirs, files) = match &target_archive.entries[current_dir_idx] {
                    EntryKind::Directory(d) => (&d.dirs, &d.files),
                    _ => return Err(RpfErr::NotFound(format!("RPF path not found: {}", sel))),
                };

                let mut next_dir: Option<usize> = None;
                for &didx in dirs {
                    if target_archive.entries[didx].name_lower() == seg_lower {
                        next_dir = Some(didx);
                        break;
                    }
                }
                if let Some(didx) = next_dir {
                    seg_trail.push(target_archive.entries[didx].name().to_string());
                    current_dir_idx = didx;
                    continue;
                }

                let mut next_rpf: Option<usize> = None;
                for &fidx in files {
                    let e = &target_archive.entries[fidx];
                    if e.is_nested_rpf_candidate() && e.name_lower() == seg_lower {
                        next_rpf = Some(fidx);
                        break;
                    }
                }
                if let Some(rpf_idx) = next_rpf {
                    let exact_name = target_archive.entries[rpf_idx].name().to_string();
                    seg_trail.push(exact_name);
                    last_nested_rpf_depth = seg_trail.len();
                    target_archive = get_or_load_nested(
                        &cache_key,
                        true,
                        &mut file,
                        stream_len,
                        &target_archive,
                        rpf_idx,
                    )?;
                    current_dir_idx = 0;
                    continue;
                }

                return Err(RpfErr::NotFound(format!("RPF archive not found: {}", sel)));
            }

            if last_nested_rpf_depth > 0 {
                full_path = format!(
                    "{}\\{}",
                    full_path,
                    seg_trail[..last_nested_rpf_depth].join("\\")
                );
            }
        }
    }

    let totals = scan_totals_recursive(&mut file, stream_len, &cache_key, &target_archive);
    let enc_label = target_archive.encryption.as_label();

    let mut out = Vec::with_capacity(256);
    out.extend_from_slice(&(target_archive.file_size as i64).to_le_bytes());
    out.extend_from_slice(&target_archive.version.to_le_bytes());
    out.extend_from_slice(&target_archive.entry_count.to_le_bytes());
    out.extend_from_slice(&target_archive.total_file_count.to_le_bytes());
    out.extend_from_slice(&target_archive.total_folder_count.to_le_bytes());
    out.extend_from_slice(&target_archive.total_resource_count.to_le_bytes());
    out.extend_from_slice(&target_archive.total_binary_count.to_le_bytes());
    out.extend_from_slice(&totals.grand_rpf.to_le_bytes());
    out.extend_from_slice(&totals.grand_files.to_le_bytes());
    out.extend_from_slice(&totals.grand_folders.to_le_bytes());
    push_len_str(&mut out, &target_archive.name);
    push_len_str(&mut out, &full_path);
    push_len_str(&mut out, &enc_label);
    Ok(out)
}

fn collect_all_rpfs(
    file: &mut File,
    stream_len: u64,
    cache_key: &str,
    use_cache: bool,
    root: Arc<ParsedRpf>,
) -> Result<Vec<Arc<ParsedRpf>>, RpfErr> {
    let mut out = vec![Arc::clone(&root)];
    let mut stack = vec![root];
    while let Some(cur) = stack.pop() {
        for (idx, entry) in cur.entries.iter().enumerate() {
            if entry.is_nested_rpf_candidate() {
                let child = get_or_load_nested(cache_key, use_cache, file, stream_len, &cur, idx)?;
                out.push(Arc::clone(&child));
                stack.push(child);
            }
        }
    }
    Ok(out)
}

fn extract_entry_bytes_from(
    file: &mut File,
    stream_len: u64,
    archive: &ParsedRpf,
    entry: &EntryKind,
    raw_mode: bool,
) -> Result<Vec<u8>, RpfErr> {
    match entry {
        EntryKind::Binary { name, bin, .. } => {
            let l = bin.get_file_size();
            if l == 0 {
                return Err(RpfErr::Failed("Binary entry has zero size.".to_string()));
            }
            let off = archive.start_pos + (bin.file_offset as u64) * 512;
            if off.saturating_add(l) > stream_len {
                return Err(RpfErr::Failed("Binary entry extends beyond file end.".to_string()));
            }
            let mut buf = vec![0u8; l as usize];
            read_exact_at(file, off, &mut buf)?;
            if bin.is_encrypted {
                let keys = crypto::get_keys().ok_or_else(|| {
                    RpfErr::KeysRequired("GTA V encryption keys are not loaded.".to_string())
                })?;
                if archive.encryption == RpfEnc::Aes {
                    crypto::decrypt_aes(&mut buf, &keys);
                } else {
                    crypto::decrypt_ng(&mut buf, name, bin.uncompressed_size, &keys);
                }
            }
            if bin.file_size > 0 {
                let (decompressed, _) = inflate_deflate(&buf)
                    .map_err(|e| RpfErr::Failed(format!("Could not decompress: {}", e)))?;
                Ok(decompressed)
            } else {
                Ok(buf)
            }
        }
        EntryKind::Resource { name, res, .. } => {
            let decr = read_resource_payload(file, stream_len, archive, name, res)?;
            if raw_mode {
                match inflate_deflate(&decr) {
                    Ok((decompressed, _)) => Ok(decompressed),
                    Err(_) => Ok(decr),
                }
            } else {
                let compressed_body = match inflate_deflate(&decr) {
                    Ok((_, consumed)) => &decr[..consumed],
                    Err(_) => {
                        let stored = encode_stored_deflate(&decr);
                        let mut out = Vec::with_capacity(16 + stored.len());
                        out.extend_from_slice(&RSC7_MAGIC.to_le_bytes());
                        out.extend_from_slice(&res.version().to_le_bytes());
                        out.extend_from_slice(&res.sys_flags.to_le_bytes());
                        out.extend_from_slice(&res.gfx_flags.to_le_bytes());
                        out.extend_from_slice(&stored);
                        return Ok(out);
                    }
                };
                let mut out = Vec::with_capacity(16 + compressed_body.len());
                out.extend_from_slice(&RSC7_MAGIC.to_le_bytes());
                out.extend_from_slice(&res.version().to_le_bytes());
                out.extend_from_slice(&res.sys_flags.to_le_bytes());
                out.extend_from_slice(&res.gfx_flags.to_le_bytes());
                out.extend_from_slice(compressed_body);
                Ok(out)
            }
        }
        EntryKind::Directory(_) => Err(RpfErr::Failed("Cannot extract directory entry.".to_string())),
    }
}

fn read_resource_payload(
    file: &mut File,
    stream_len: u64,
    archive: &ParsedRpf,
    name: &str,
    res: &ResourceEntry,
) -> Result<Vec<u8>, RpfErr> {
    if res.file_size <= 0x10 {
        return Err(RpfErr::Failed("Resource entry has no payload.".to_string()));
    }
    let relative = u64::from(res.file_offset) * 512;
    let offset = archive.start_pos + relative;
    let length = u64::from(res.file_size);
    if relative.saturating_add(length) > archive.file_size || offset.saturating_add(length) > stream_len {
        return Err(RpfErr::Failed("Resource entry extends beyond its archive.".to_string()));
    }
    let mut payload = vec![0; (length - 16) as usize];
    read_exact_at(file, offset + 16, &mut payload)?;
    if res.is_encrypted {
        let keys = crypto::get_keys().ok_or_else(|| {
            RpfErr::KeysRequired("GTA V encryption keys are not loaded.".to_string())
        })?;
        if archive.encryption == RpfEnc::Aes {
            crypto::decrypt_aes(&mut payload, &keys);
        } else {
            crypto::decrypt_ng(&mut payload, name, res.file_size, &keys);
        }
    }
    Ok(payload)
}

fn resolve_entry_path(
    file: &mut File,
    stream_len: u64,
    cache_key: &str,
    mut archive: Arc<ParsedRpf>,
    relative: &str,
) -> Result<Option<(Arc<ParsedRpf>, usize)>, RpfErr> {
    let mut directory = 0;
    let mut segments = relative.split('\\').filter(|segment| !segment.is_empty()).peekable();
    while let Some(segment) = segments.next() {
        let EntryKind::Directory(dir) = &archive.entries[directory] else {
            return Ok(None);
        };
        let matching_file = dir.files.iter().copied()
            .find(|&index| archive.entries[index].name_lower() == segment);
        if segments.peek().is_none() {
            return Ok(matching_file.map(|index| (archive, index)));
        }
        if let Some(index) = dir.dirs.iter().copied()
            .find(|&index| archive.entries[index].name_lower() == segment)
        {
            directory = index;
        } else if let Some(index) = matching_file.filter(|&index| archive.entries[index].is_nested_rpf_candidate()) {
            archive = get_or_load_nested(cache_key, true, file, stream_len, &archive, index)?;
            directory = 0;
        } else {
            return Ok(None);
        }
    }
    Ok(None)
}

fn open_archive_entry(archive_path: &str, entry_path: &str) -> Result<(File, u64, Arc<ParsedRpf>, usize), RpfErr> {
    if entry_path.trim().is_empty() {
        return Err(RpfErr::Usage("No entry path provided.".to_string()));
    }
    let target_norm = normalize_archive_selector(entry_path);
    let (mut file, stream_len, cache_key, root) = get_or_load_root(archive_path, true)?;

    let root_path = root.entries[0].path();
    if let Some(relative) = target_norm.strip_prefix(root_path).and_then(|path| path.strip_prefix('\\')) {
        if let Some((archive, index)) = resolve_entry_path(&mut file, stream_len, &cache_key, Arc::clone(&root), relative)? {
            return Ok((file, stream_len, archive, index));
        }
    }

    // Keep the existing lookup for basename selectors and legacy paths.
    let all = collect_all_rpfs(&mut file, stream_len, &cache_key, true, root)?;
    for archive in all {
        for (index, entry) in archive.entries.iter().enumerate() {
            if entry.path().is_empty() || matches!(entry, EntryKind::Directory(_)) {
                continue;
            }
            if normalize_archive_selector(entry.path()) == target_norm
                || normalize_archive_selector(entry.name()) == target_norm
            {
                return Ok((file, stream_len, archive, index));
            }
        }
    }

    Err(RpfErr::NotFound(format!("Entry not found in archive: {}", entry_path)))
}

fn extract_entry_internal(archive_path: &str, entry_path: &str, raw_mode: bool) -> Result<Vec<u8>, RpfErr> {
    let (mut file, stream_len, archive, index) = open_archive_entry(archive_path, entry_path)?;
    extract_entry_bytes_from(&mut file, stream_len, &archive, &archive.entries[index], raw_mode)
}

fn read_preview_resource(archive_path: &str, entry_path: &str) -> Result<(Vec<u8>, u32, u32, u64), RpfErr> {
    let (mut file, stream_len, archive, index) = open_archive_entry(archive_path, entry_path)?;
    let EntryKind::Resource { name, res, .. } = &archive.entries[index] else {
        return Err(RpfErr::Fallback("Archive entry is not an RSC7 resource.".to_string()));
    };
    let payload = read_resource_payload(&mut file, stream_len, &archive, name, res)?;
    let (bytes, packed_size) = match inflate_deflate(&payload) {
        Ok((bytes, consumed)) => (bytes, 16 + consumed as u64),
        Err(_) => {
            let length = payload.len() as u64;
            (payload, 16 + length + 5 * length.div_ceil(65_535))
        }
    };
    if (bytes.len() as u64) < u64::from(res.system_size()) + u64::from(res.graphics_size()) {
        return Err(RpfErr::Failed("Decoded RSC7 resource is shorter than its page flags require.".to_string()));
    }
    Ok((bytes, res.sys_flags, res.gfx_flags, packed_size))
}

fn wildcard_matches(pattern_lower: &[char], text_lower: &[char]) -> bool {
    let mut pi = 0usize;
    let mut ti = 0usize;
    let mut star_pi: Option<usize> = None;
    let mut star_ti = 0usize;

    while ti < text_lower.len() {
        if pi < pattern_lower.len() && (pattern_lower[pi] == '?' || pattern_lower[pi] == text_lower[ti]) {
            pi += 1;
            ti += 1;
        } else if pi < pattern_lower.len() && pattern_lower[pi] == '*' {
            star_pi = Some(pi);
            pi += 1;
            star_ti = ti;
        } else if let Some(sp) = star_pi {
            pi = sp + 1;
            star_ti += 1;
            ti = star_ti;
        } else {
            return false;
        }
    }
    while pi < pattern_lower.len() && pattern_lower[pi] == '*' {
        pi += 1;
    }
    pi == pattern_lower.len()
}

fn combine_safe_relative(base_dir: &Path, relative_entry_path: &str) -> Result<PathBuf, RpfErr> {
    let cleaned = relative_entry_path.replace('/', "\\");
    let mut target = base_dir.to_path_buf();
    let mut segment_count = 0usize;
    for part in cleaned.split('\\') {
        if part.is_empty() || part == "." {
            continue;
        }
        if part == ".." || part.contains(':') {
            return Err(RpfErr::Failed(format!("Unsafe archive entry path: {}", relative_entry_path)));
        }
        target.push(part);
        segment_count += 1;
    }
    if segment_count == 0 {
        return Err(RpfErr::Failed("Empty relative archive path.".to_string()));
    }
    Ok(target)
}

fn write_bytes_with_retry(path: &Path, data: &[u8]) -> Result<(), RpfErr> {
    let mut last_err = None;
    for attempt in 0..4 {
        match fs::write(path, data) {
            Ok(()) => return Ok(()),
            Err(e) => {
                last_err = Some(e);
                if attempt < 3 {
                    std::thread::sleep(std::time::Duration::from_millis(80 * (attempt + 1)));
                }
            }
        }
    }
    Err(RpfErr::Failed(format!(
        "Failed to write '{}': {}",
        path.display(),
        last_err.map(|e| e.to_string()).unwrap_or_default()
    )))
}

fn selector_can_match_nested_prefix(selector_lower: &str, root_path_lower: &str, nested_path_lower: &str) -> bool {
    let root_prefix = format!("{}\\", root_path_lower);
    if !selector_lower.starts_with(&root_prefix) {
        return true;
    }
    let wildcard_idx = selector_lower
        .find(['*', '?'])
        .unwrap_or(selector_lower.len());
    let literal = &selector_lower[..wildcard_idx];
    let dir_prefix = match literal.rfind('\\') {
        Some(pos) => &literal[..=pos],
        None => literal,
    };
    let nested_dir = format!("{}\\", nested_path_lower);
    nested_dir.starts_with(dir_prefix) || dir_prefix.starts_with(&nested_dir)
}

fn extract_to_dir_internal(
    archive_path: &str,
    selector: &str,
    out_dir: &str,
    raw_mode: bool,
    cancel: Option<&AtomicBool>,
) -> Result<Vec<u8>, RpfErr> {
    if selector.trim().is_empty() {
        return Err(RpfErr::Usage("extract requires a name/mask.".to_string()));
    }
    if out_dir.trim().is_empty() {
        return Err(RpfErr::Usage("No output directory provided.".to_string()));
    }

    let out_base = PathBuf::from(out_dir);
    fs::create_dir_all(&out_base)
        .map_err(|e| RpfErr::Failed(format!("Failed to create output directory: {}", e)))?;

    let (mut file, stream_len, cache_key, root) = get_or_load_root(archive_path, true)?;
    let root_norm = normalize_archive_selector(root.entries[0].path());
    let selector_lower = selector.to_lowercase();
    let exact_mode = !selector.contains('*') && !selector.contains('?');
    let pat_chars: Vec<char> = selector_lower.chars().collect();

    let mut written: Vec<String> = Vec::new();
    let mut errors: Vec<String> = Vec::new();
    let mut matched = 0usize;

    let mut queue = VecDeque::new();
    queue.push_back(root);

    'archive_loop: while let Some(archive) = queue.pop_front() {
        for (idx, entry) in archive.entries.iter().enumerate() {
            if let Some(flag) = cancel {
                if flag.load(Ordering::Relaxed) {
                    return Err(RpfErr::Cancelled);
                }
            }
            if entry.path().is_empty() || matches!(entry, EntryKind::Directory(_)) {
                continue;
            }
            let name_chars: Vec<char> = entry.name_lower().chars().collect();
            let path_lower = entry.path().to_lowercase();
            let path_chars: Vec<char> = path_lower.chars().collect();
            let is_match = wildcard_matches(&pat_chars, &name_chars)
                || wildcard_matches(&pat_chars, &path_chars);
            let is_nested = entry.is_nested_rpf_candidate();

            if !is_match {
                if is_nested && selector_can_match_nested_prefix(&selector_lower, &root_norm, &path_lower) {
                    match get_or_load_nested(&cache_key, true, &mut file, stream_len, &archive, idx) {
                        Ok(child) => queue.push_back(child),
                        Err(RpfErr::KeysRequired(m)) => return Err(RpfErr::KeysRequired(m)),
                        Err(_) => {}
                    }
                }
                continue;
            }

            matched += 1;
            match extract_entry_bytes_from(&mut file, stream_len, &archive, entry, raw_mode) {
                Ok(bytes) => {
                    let target = match combine_safe_relative(&out_base, entry.path()) {
                        Ok(p) => p,
                        Err(e) => {
                            errors.push(format!("{}: {}", entry.path(), e.message()));
                            if exact_mode {
                                break 'archive_loop;
                            }
                            continue;
                        }
                    };
                    if let Some(parent) = target.parent() {
                        if let Err(e) = fs::create_dir_all(parent) {
                            errors.push(format!("{}: {}", entry.path(), e));
                            if exact_mode {
                                break 'archive_loop;
                            }
                            continue;
                        }
                    }
                    if let Err(e) = write_bytes_with_retry(&target, &bytes) {
                        errors.push(format!("{}: {}", entry.path(), e.message()));
                        if exact_mode {
                            break 'archive_loop;
                        }
                        continue;
                    }
                    written.push(target.to_string_lossy().into_owned());
                }
                Err(RpfErr::KeysRequired(m)) => return Err(RpfErr::KeysRequired(m)),
                Err(e) => errors.push(format!("{}: {}", entry.path(), e.message())),
            }
            // Do not descend into a nested RPF if the .rpf binary itself matched and was written as a file:
            // creating directories underneath `<nested>.rpf\` fails on Windows with ERROR_ALREADY_EXISTS (183).
            if exact_mode {
                break 'archive_loop;
            }
        }
    }

    if matched == 0 {
        return Err(RpfErr::NotFound(
            "По выбранному пути файлы не найдены.".to_string(),
        ));
    }
    if !errors.is_empty() {
        let preview: Vec<String> = errors.into_iter().take(6).collect();
        return Err(RpfErr::Failed(format!(
            "Не удалось обработать часть файлов:\n{}",
            preview.join("\n")
        )));
    }

    let mut out = Vec::with_capacity(written.len() * 64 + 8);
    out.extend_from_slice(&(written.len() as u32).to_le_bytes());
    for w in &written {
        push_len_str(&mut out, w);
    }
    Ok(out)
}

#[inline]
fn matches_search(
    name_lower: &str,
    path: &str,
    size: u64,
    query_lower: Option<&str>,
    ext_lower: Option<&str>,
    path_filter_lower: Option<&str>,
    min_size: Option<u64>,
    max_size: Option<u64>,
) -> bool {
    if let Some(min) = min_size {
        if size < min {
            return false;
        }
    }
    if let Some(max) = max_size {
        if size > max {
            return false;
        }
    }
    if let Some(ext) = ext_lower {
        if !name_lower.ends_with(ext) {
            return false;
        }
    }
    if let Some(q) = query_lower {
        if !name_lower.contains(q) && !crate::contains_case_insensitive(path, q) {
            return false;
        }
    }
    if let Some(pf) = path_filter_lower {
        if !crate::contains_case_insensitive(path, pf) {
            return false;
        }
    }
    true
}

struct SearchRow {
    kind: u8, // 0 = directory, 1 = resource, 2 = file
    size: u64,
    name: String,
    path: String,
    archive: String,
}

fn try_get_cached_archive_snapshot(
    archive_path: &str,
) -> Result<(String, String, u64, Option<(Arc<ParsedRpf>, HashMap<String, Arc<ParsedRpf>>)>), RpfErr> {
    if archive_path.trim().is_empty() {
        return Err(RpfErr::Usage("No .rpf path provided.".to_string()));
    }
    let full = normalize_fs_path(archive_path);
    let cache_key = full.to_lowercase();
    let meta = fs::metadata(&full).map_err(|e| {
        if e.kind() == std::io::ErrorKind::NotFound {
            RpfErr::NotFound(format!("File not found: {}", full))
        } else {
            RpfErr::Failed(format!("Metadata failed for '{}': {}", full, e))
        }
    })?;
    let file_len = meta.len();
    let mtime = meta.last_write_time();

    let snapshot = with_cache(|cache| {
        if let Some(existing) = cache.entries.get_mut(&cache_key) {
            if existing.file_len == file_len && existing.last_write_time == mtime {
                cache.access_counter += 1;
                existing.last_access = cache.access_counter;
                return Some((Arc::clone(&existing.root), existing.nested.clone()));
            }
            cache.entries.remove(&cache_key);
        }
        None
    })?;

    Ok((full, cache_key, file_len, snapshot))
}

fn search_single_archive(
    archive_path: &str,
    query_lower: Option<&str>,
    ext_lower: Option<&str>,
    path_filter_lower: Option<&str>,
    min_size: Option<u64>,
    max_size: Option<u64>,
    cancel: Option<&AtomicBool>,
    hit_counter: Option<&std::sync::atomic::AtomicUsize>,
    max_results: Option<usize>,
) -> Result<Vec<SearchRow>, RpfErr> {
    if let Some(flag) = cancel {
        if flag.load(Ordering::Relaxed) {
            return Err(RpfErr::Cancelled);
        }
    }
    if let (Some(counter), Some(limit)) = (hit_counter, max_results) {
        if counter.load(Ordering::Relaxed) >= limit {
            return Ok(Vec::new());
        }
    }

    let (full_archive, cache_key, mut stream_len, cached) =
        try_get_cached_archive_snapshot(archive_path)?;
    let (mut file_opt, root, mut nested_map) = match cached {
        Some((r, n)) => (None, r, n),
        None => {
            let (f, slen, _, r) = get_or_load_root(&full_archive, true)?;
            stream_len = slen;
            (Some(f), r, HashMap::new())
        }
    };

    let mut rows = Vec::new();
    let mut stack = vec![root];

    while let Some(cur) = stack.pop() {
        if let Some(flag) = cancel {
            if flag.load(Ordering::Relaxed) {
                return Err(RpfErr::Cancelled);
            }
        }
        if let (Some(counter), Some(limit)) = (hit_counter, max_results) {
            if counter.load(Ordering::Relaxed) >= limit {
                break;
            }
        }
        for (idx, entry) in cur.entries.iter().enumerate() {
            if let (Some(counter), Some(limit)) = (hit_counter, max_results) {
                if counter.load(Ordering::Relaxed) >= limit {
                    break;
                }
            }
            let size = entry.file_size_for_listing();
            if matches_search(
                entry.name_lower(),
                entry.path(),
                size,
                query_lower,
                ext_lower,
                path_filter_lower,
                min_size,
                max_size,
            ) {
                let can_push = match (hit_counter, max_results) {
                    (Some(counter), Some(limit)) => {
                        let prev = counter.fetch_add(1, Ordering::Relaxed);
                        prev < limit
                    }
                    _ => true,
                };
                if !can_push {
                    break;
                }
                let kind = match entry {
                    EntryKind::Directory(_) => 0u8,
                    EntryKind::Resource { .. } => 1u8,
                    EntryKind::Binary { .. } => 2u8,
                };
                rows.push(SearchRow {
                    kind,
                    size,
                    name: entry.name().to_string(),
                    path: entry.path().to_string(),
                    archive: full_archive.clone(),
                });
            }

            if entry.is_nested_rpf_candidate() {
                let nested_key = normalize_archive_selector(entry.path());
                if let Some(child) = nested_map.get(&nested_key) {
                    stack.push(Arc::clone(child));
                } else {
                    if file_opt.is_none() {
                        let (f, _, _, _, _) = open_archive_read(&full_archive)?;
                        file_opt = Some(f);
                    }
                    let file = file_opt.as_mut().unwrap();
                    match get_or_load_nested(&cache_key, true, file, stream_len, &cur, idx) {
                        Ok(child) => {
                            nested_map.insert(nested_key, Arc::clone(&child));
                            stack.push(child);
                        }
                        Err(RpfErr::KeysRequired(m)) => return Err(RpfErr::KeysRequired(m)),
                        Err(_) => {}
                    }
                }
            }
        }
    }

    Ok(rows)
}

fn search_archives_internal(
    archives_nl: &str,
    query: Option<&str>,
    ext: Option<&str>,
    path_filter: Option<&str>,
    min_size: i64,
    max_size: i64,
    max_results: i32,
    cancel: Option<&AtomicBool>,
) -> Result<Vec<u8>, RpfErr> {
    let archives: Vec<String> = archives_nl
        .lines()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string)
        .collect();
    if archives.is_empty() {
        return Err(RpfErr::Usage("No archive path provided.".to_string()));
    }

    let query_lower = query.filter(|s| !s.is_empty()).map(|s| s.to_lowercase());
    let ext_lower = ext
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(|s| {
            let l = s.to_lowercase();
            if l.starts_with('.') {
                l
            } else {
                format!(".{}", l)
            }
        });
    let path_filter_lower = path_filter
        .filter(|s| !s.trim().is_empty())
        .map(|s| s.to_lowercase());
    let min_opt = if min_size >= 0 { Some(min_size as u64) } else { None };
    let max_opt = if max_size >= 0 { Some(max_size as u64) } else { None };
    let max_res_opt = if max_results > 0 { Some(max_results as usize) } else { None };
    let hit_counter = std::sync::atomic::AtomicUsize::new(0);

    let all_rows: Vec<SearchRow> = if archives.len() == 1 {
        search_single_archive(
            &archives[0],
            query_lower.as_deref(),
            ext_lower.as_deref(),
            path_filter_lower.as_deref(),
            min_opt,
            max_opt,
            cancel,
            max_res_opt.map(|_| &hit_counter),
            max_res_opt,
        )?
    } else {
        let workers = std::thread::available_parallelism()
            .map(|n| n.get())
            .unwrap_or(4)
            .clamp(2, 12)
            .min(archives.len());
        let next_idx = std::sync::atomic::AtomicUsize::new(0);
        let keys_needed = AtomicBool::new(false);
        let cancelled = AtomicBool::new(false);
        let results = Mutex::new(Vec::<SearchRow>::new());

        std::thread::scope(|scope| {
            for _ in 0..workers {
                scope.spawn(|| {
                    let mut local = Vec::new();
                    loop {
                        if cancelled.load(Ordering::Relaxed)
                            || keys_needed.load(Ordering::Relaxed)
                            || cancel.is_some_and(|c| c.load(Ordering::Relaxed))
                            || max_res_opt.is_some_and(|lim| hit_counter.load(Ordering::Relaxed) >= lim)
                        {
                            break;
                        }
                        let idx = next_idx.fetch_add(1, Ordering::Relaxed);
                        if idx >= archives.len() {
                            break;
                        }
                        match search_single_archive(
                            &archives[idx],
                            query_lower.as_deref(),
                            ext_lower.as_deref(),
                            path_filter_lower.as_deref(),
                            min_opt,
                            max_opt,
                            cancel,
                            max_res_opt.map(|_| &hit_counter),
                            max_res_opt,
                        ) {
                            Ok(mut rows) => local.append(&mut rows),
                            Err(RpfErr::KeysRequired(_)) => {
                                keys_needed.store(true, Ordering::Relaxed);
                                break;
                            }
                            Err(RpfErr::Cancelled) => {
                                cancelled.store(true, Ordering::Relaxed);
                                break;
                            }
                            Err(_) => {}
                        }
                    }
                    if !local.is_empty() {
                        if let Ok(mut guard) = results.lock() {
                            guard.extend(local);
                        }
                    }
                });
            }
        });

        if cancelled.load(Ordering::Relaxed) || cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
            return Err(RpfErr::Cancelled);
        }
        if keys_needed.load(Ordering::Relaxed) {
            return Err(RpfErr::KeysRequired(
                "GTA V encryption keys are not loaded.".to_string(),
            ));
        }
        results.into_inner().unwrap_or_default()
    };

    let mut out = Vec::with_capacity(all_rows.len() * 64 + 8);
    out.extend_from_slice(&(all_rows.len() as u32).to_le_bytes());
    for row in &all_rows {
        out.push(row.kind);
        out.extend_from_slice(&row.size.to_le_bytes());
        push_len_str(&mut out, &row.name);
        push_len_str(&mut out, &row.path);
        push_len_str(&mut out, &row.archive);
    }
    Ok(out)
}

pub(crate) fn emit_result(
    res: Result<Vec<u8>, RpfErr>,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    match res {
        Ok(buf) => {
            into_boxed_buffer(buf, out_ptr, out_len);
            STATUS_OK
        }
        Err(err) => {
            let status = err.status();
            let msg = err.message().as_bytes().to_vec();
            if msg.is_empty() {
                unsafe {
                    if !out_ptr.is_null() {
                        *out_ptr = std::ptr::null_mut();
                    }
                    if !out_len.is_null() {
                        *out_len = 0;
                    }
                }
            } else {
                into_boxed_buffer(msg, out_ptr, out_len);
            }
            status
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_set_keys(
    aes_ptr: *const u8,
    aes_len: usize,
    ng_keys_ptr: *const u8,
    ng_keys_len: usize,
    ng_tables_ptr: *const u8,
    ng_tables_len: usize,
    hash_lut_ptr: *const u8,
    hash_lut_len: usize,
) -> i32 {
    if aes_ptr.is_null() || ng_keys_ptr.is_null() || ng_tables_ptr.is_null() || hash_lut_ptr.is_null()
    {
        return STATUS_USAGE;
    }
    let aes = std::slice::from_raw_parts(aes_ptr, aes_len);
    let ng_keys = std::slice::from_raw_parts(ng_keys_ptr, ng_keys_len);
    let ng_tables = std::slice::from_raw_parts(ng_tables_ptr, ng_tables_len);
    let hash_lut = std::slice::from_raw_parts(hash_lut_ptr, hash_lut_len);
    match crypto::set_keys(aes, ng_keys, ng_tables, hash_lut) {
        Ok(()) => STATUS_OK,
        Err(()) => STATUS_USAGE,
    }
}

#[no_mangle]
pub extern "C" fn rpf_native_has_keys() -> i32 {
    if crypto::get_keys().is_some() {
        1
    } else {
        0
    }
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_invalidate(archive_utf16: *const u16) -> i32 {
    let target = utf16_ptr_to_string(archive_utf16);
    match with_cache(|cache| cache.invalidate(target.as_deref())) {
        Ok(()) => STATUS_OK,
        Err(e) => e.status(),
    }
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_browse(
    archive_utf16: *const u16,
    selector_utf16: *const u16,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let Some(archive) = utf16_ptr_to_string(archive_utf16) else {
        return STATUS_USAGE;
    };
    let selector = utf16_ptr_to_string(selector_utf16);
    emit_result(browse_internal(&archive, selector.as_deref()), out_ptr, out_len)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_info(
    archive_utf16: *const u16,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let Some(archive) = utf16_ptr_to_string(archive_utf16) else {
        return STATUS_USAGE;
    };
    emit_result(info_internal(&archive, None), out_ptr, out_len)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_info_at(
    archive_utf16: *const u16,
    selector_utf16: *const u16,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let Some(archive) = utf16_ptr_to_string(archive_utf16) else {
        return STATUS_USAGE;
    };
    let selector = utf16_ptr_to_string(selector_utf16);
    emit_result(info_internal(&archive, selector.as_deref()), out_ptr, out_len)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_extract_entry(
    archive_utf16: *const u16,
    entry_path_utf16: *const u16,
    raw_mode: u8,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let Some(archive) = utf16_ptr_to_string(archive_utf16) else {
        return STATUS_USAGE;
    };
    let Some(entry_path) = utf16_ptr_to_string(entry_path_utf16) else {
        return STATUS_USAGE;
    };
    emit_result(
        extract_entry_internal(&archive, &entry_path, raw_mode != 0),
        out_ptr,
        out_len,
    )
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_read_preview_resource(
    archive_utf16: *const u16,
    entry_path_utf16: *const u16,
    out_system_flags: *mut u32,
    out_graphics_flags: *mut u32,
    out_packed_size: *mut u64,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    if out_system_flags.is_null() || out_graphics_flags.is_null() || out_packed_size.is_null() {
        return STATUS_USAGE;
    }
    let Some(archive) = utf16_ptr_to_string(archive_utf16) else {
        return STATUS_USAGE;
    };
    let Some(entry_path) = utf16_ptr_to_string(entry_path_utf16) else {
        return STATUS_USAGE;
    };
    let result = read_preview_resource(&archive, &entry_path).map(|(data, system, graphics, size)| {
        *out_system_flags = system;
        *out_graphics_flags = graphics;
        *out_packed_size = size;
        data
    });
    emit_result(result, out_ptr, out_len)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_extract_to_dir(
    archive_utf16: *const u16,
    selector_utf16: *const u16,
    out_dir_utf16: *const u16,
    raw_mode: u8,
    cancel_flag: *const AtomicBool,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let Some(archive) = utf16_ptr_to_string(archive_utf16) else {
        return STATUS_USAGE;
    };
    let Some(selector) = utf16_ptr_to_string(selector_utf16) else {
        return STATUS_USAGE;
    };
    let Some(out_dir) = utf16_ptr_to_string(out_dir_utf16) else {
        return STATUS_USAGE;
    };
    let cancel = if cancel_flag.is_null() {
        None
    } else {
        Some(&*cancel_flag)
    };
    emit_result(
        extract_to_dir_internal(&archive, &selector, &out_dir, raw_mode != 0, cancel),
        out_ptr,
        out_len,
    )
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_search(
    archives_nl_utf16: *const u16,
    query_utf16: *const u16,
    ext_utf16: *const u16,
    path_filter_utf16: *const u16,
    min_size: i64,
    max_size: i64,
    max_results: i32,
    cancel_flag: *const AtomicBool,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let Some(archives_nl) = utf16_ptr_to_string(archives_nl_utf16) else {
        return STATUS_USAGE;
    };
    let query = utf16_ptr_to_string(query_utf16);
    let ext = utf16_ptr_to_string(ext_utf16);
    let path_filter = utf16_ptr_to_string(path_filter_utf16);
    let cancel = if cancel_flag.is_null() {
        None
    } else {
        Some(&*cancel_flag)
    };
    emit_result(
        search_archives_internal(
            &archives_nl,
            query.as_deref(),
            ext.as_deref(),
            path_filter.as_deref(),
            min_size,
            max_size,
            max_results,
            cancel,
        ),
        out_ptr,
        out_len,
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn variant_names_are_distinct_and_round_trip() {
        let mut names = std::collections::HashSet::new();
        for byte in b'a'..=0xff {
            let raw = [b"jbib_diff_104_".as_slice(), &[byte], b"_uni.ytd"].concat();
            let name = display_toc_name(&raw);
            assert!(names.insert(name.to_lowercase()));
            let mut encoded = Vec::new();
            append_toc_name(&name, &mut encoded);
            assert_eq!(encoded, raw);
        }
        for literal in ["кофта.ydd", "⟦80⟧.ytd", "⟦⟦.ytd", "a�b"] {
            let mut encoded = Vec::new();
            let name = display_toc_name(literal.as_bytes());
            assert!(!names.contains(&name.to_lowercase()));
            append_toc_name(&name, &mut encoded);
            assert_eq!(encoded, literal.as_bytes());
        }
    }

    #[test]
    fn matches_search_zero_alloc_and_filters() {
        assert!(matches_search(
            "mp_m_freemode_01^jbib_000_u.ydd",
            "dlc.rpf\\x64\\models\\cdimages\\mp_m_freemode_01\\mp_m_freemode_01^jbib_000_u.ydd",
            12345,
            Some("jbib"),
            Some(".ydd"),
            Some("cdimages"),
            Some(1000),
            Some(20000),
        ));
        assert!(matches_search(
            "a.ytd",
            "dlc.rpf\\X64\\Textures\\a.ytd",
            100,
            Some("textures"),
            None,
            Some("x64\\textures"),
            None,
            None,
        ));
        assert!(!matches_search(
            "a.ytd",
            "dlc.rpf\\X64\\a.ytd",
            100,
            Some("textures"),
            None,
            None,
            None,
            None,
        ));
    }

    #[test]
    fn wildcard_match_cases() {
        let pat: Vec<char> = "dlc.rpf\\x64\\*\\*.ytd".chars().collect();
        let yes: Vec<char> = "dlc.rpf\\x64\\models\\a.ytd".chars().collect();
        let no: Vec<char> = "dlc.rpf\\common\\a.ytd".chars().collect();
        assert!(wildcard_matches(&pat, &yes));
        assert!(!wildcard_matches(&pat, &no));
    }

    #[test]
    fn flags_size_matches_codewalker_examples() {
        assert_eq!(flags_size((1 << 17) | 0), 8192);
        assert_eq!(flags_size((1 << 11) | 0), 16384);
        assert_eq!(flags_size((5 << 17) | (1 << 5) | (1 << 4) | 0), 237568);
        assert_eq!(flags_size((13 << 17) | (5 << 7) | 5), 8650752);
    }

    #[test]
    fn preview_reads_only_the_requested_branch_and_preserves_resource_flags() {
        use crate::rpf7_write::{create_internal, import_internal};
        use std::io::Write;

        let dir = std::env::temp_dir().join(format!("rpf-preview-resource-{}", std::process::id()));
        fs::create_dir(&dir).unwrap();
        let outer = dir.join("outer.rpf");
        let chosen = dir.join("chosen.rpf");
        let sibling = dir.join("sibling.rpf");
        let model = dir.join("sample.ydd");
        for path in [&outer, &chosen, &sibling] {
            create_internal(path).unwrap();
        }

        let system = 1u32 << 27;
        let graphics = (0xdu32 << 28) | (1 << 27);
        let body: Vec<u8> = (0..1024).map(|i| (i % 251) as u8).collect();
        let mut packed = Vec::new();
        for field in [RSC7_MAGIC, 0xD, system, graphics] {
            packed.extend_from_slice(&field.to_le_bytes());
        }
        packed.extend_from_slice(&encode_stored_deflate(&body));
        fs::write(&model, &packed).unwrap();
        import_internal(&chosen, None, model.to_str().unwrap(), 0, None).unwrap();
        import_internal(&outer, None, sibling.to_str().unwrap(), 0, None).unwrap();
        import_internal(&outer, None, chosen.to_str().unwrap(), 0, None).unwrap();
        let archive = outer.to_str().unwrap();

        let (file, _, parsed, index) = open_archive_entry(archive, "outer.rpf\\sibling.rpf").unwrap();
        drop(file);
        let EntryKind::Binary { bin, .. } = &parsed.entries[index] else { panic!("missing sibling entry") };
        let mut file = OpenOptions::new().write(true).open(&outer).unwrap();
        file.seek(SeekFrom::Start(u64::from(bin.file_offset) * 512)).unwrap();
        file.write_all(&[0; 4]).unwrap();
        drop(file);
        invalidate_cache_for_path(Some(archive));

        let path = "OUTER.RPF/CHOSEN.RPF/SAMPLE.YDD";
        let (decoded, sys_flags, gfx_flags, packed_size) = read_preview_resource(archive, path).unwrap();
        assert_eq!(decoded, body);
        assert_eq!((sys_flags, gfx_flags), (system, graphics));
        assert_eq!(packed_size, packed.len() as u64);
        assert_eq!(extract_entry_internal(archive, path, false).unwrap(), packed);
        assert!(read_preview_resource(archive, "outer.rpf\\sibling.rpf").is_err());
        invalidate_cache_for_path(Some(archive));
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn safe_relative_rejects_traversal() {
        let base = Path::new("C:\\temp\\out");
        assert!(combine_safe_relative(base, "rpf\\common\\a.xml").is_ok());
        assert!(combine_safe_relative(base, "..\\evil.txt").is_err());
        assert!(combine_safe_relative(base, "C:\\evil.txt").is_err());
    }

    #[test]
    fn info_internal_supports_nested_rpf_selector() {
        fn build_empty_rpf7(version: u32, enc_tag: u32) -> Vec<u8> {
            // Minimal RPF7 with 1 root directory entry + 1-byte name table "\0"
            let mut buf = vec![0u8; 2048];
            buf[0..4].copy_from_slice(&version.to_le_bytes());
            buf[4..8].copy_from_slice(&1u32.to_le_bytes()); // entry_count = 1
            buf[8..12].copy_from_slice(&4u32.to_le_bytes()); // names_len = 4
            buf[12..16].copy_from_slice(&enc_tag.to_le_bytes());
            // Entry 0 (16 bytes at offset 16): Directory (offset field = 0x7FFFFF << 40 => name_offset=0)
            let dir_word0: u64 = 0u64 | (0x7FFFFFu64 << 40); // Directory flag
            let dir_word1: u64 = 0u64; // start=0, count=0
            buf[16..24].copy_from_slice(&dir_word0.to_le_bytes());
            buf[24..32].copy_from_slice(&dir_word1.to_le_bytes());
            buf
        }

        // Build outer RPF7 containing root dir -> binary child "inner.rpf" at block 1 (offset 512)
        let inner = build_empty_rpf7(RPF7_MAGIC, 0x4E45504F); // OPEN
        let mut outer = vec![0u8; 512 + inner.len()];
        let names = b"\0inner.rpf\0";
        let names_len = ((names.len() + 15) / 16) * 16;
        outer[0..4].copy_from_slice(&RPF7_MAGIC.to_le_bytes());
        outer[4..8].copy_from_slice(&2u32.to_le_bytes()); // entry_count = 2
        outer[8..12].copy_from_slice(&(names_len as u32).to_le_bytes());
        outer[12..16].copy_from_slice(&0x4E45504Fu32.to_le_bytes()); // OPEN
        // Entry 0: root dir (entries_index=1, entries_count=1)
        let root_w0: u64 = 0x7FFFFFu64 << 40;
        let root_w1: u64 = 1u64 | (1u64 << 32);
        outer[16..24].copy_from_slice(&root_w0.to_le_bytes());
        outer[24..32].copy_from_slice(&root_w1.to_le_bytes());
        // Entry 1: binary "inner.rpf" at block offset 1 (512 bytes), file_size=0 (uncompressed), real_size=inner.len()
        // For binary entry in RPF7: name_offset (0..16), file_size (16..40), file_offset (40..64) in u64[0]
        // Note name_offset = 1 ("inner.rpf"), file_size = 0 (uncompressed), file_offset = 1
        let child_w0: u64 = 1u64 | (0u64 << 16) | (1u64 << 40);
        let child_w1: u64 = (inner.len() as u64) | (0u64 << 32);
        outer[32..40].copy_from_slice(&child_w0.to_le_bytes());
        outer[40..48].copy_from_slice(&child_w1.to_le_bytes());
        // Names start at 16 + 2*16 = 48
        outer[48..48 + names.len()].copy_from_slice(names);
        outer[512..512 + inner.len()].copy_from_slice(&inner);

        let tmp = std::env::temp_dir().join(format!("rpf_nested_info_test_{}.rpf", std::process::id()));
        std::fs::write(&tmp, &outer).unwrap();
        let tmp_str = tmp.to_string_lossy().to_string();

        let outer_payload = info_internal(&tmp_str, None).unwrap();
        let nested_payload = info_internal(&tmp_str, Some("inner.rpf")).unwrap();
        let _ = std::fs::remove_file(&tmp);

        let outer_size = i64::from_le_bytes(outer_payload[0..8].try_into().unwrap());
        let nested_size = i64::from_le_bytes(nested_payload[0..8].try_into().unwrap());
        assert_eq!(outer_size as usize, outer.len());
        assert_eq!(nested_size as usize, inner.len());
        // Nested name should appear in payload
        let nested_text = String::from_utf8_lossy(&nested_payload);
        assert!(nested_text.contains("inner.rpf"));
        assert!(nested_text.contains("OPEN"));
    }
}
