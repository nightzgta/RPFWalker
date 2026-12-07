use crate::inflate::encode_stored_deflate;
use crate::rpf7::{
    emit_result, invalidate_cache_for_path, normalize_archive_selector, parse_rpf_for_recovery, parse_rpf_header,
    utf16_ptr_to_string, EntryKind, ParsedRpf, RpfEnc, RpfErr, DIR_IDENT, ENC_NONE, ENC_OPEN,
    ONYX_MAGIC, RPF7_MAGIC, RSC7_MAGIC, STATUS_OK, STATUS_USAGE,
};
use std::collections::{HashMap, HashSet};
use std::fs::{self, File, OpenOptions};
use std::io::{BufWriter, Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};

mod batch_move;

const COPY_CHUNK_BYTES: usize = 2 * 1024 * 1024;
const SECTOR_SIZE: u64 = 512;
const MOVEFILE_REPLACE_EXISTING: u32 = 0x1;

static TEMP_SEQ: AtomicU64 = AtomicU64::new(1);

#[link(name = "kernel32")]
extern "system" {
    fn MoveFileExW(
        lpExistingFileName: *const u16,
        lpNewFileName: *const u16,
        dwFlags: u32,
    ) -> i32;
}

struct TempPathGuard {
    path: Option<PathBuf>,
}

impl TempPathGuard {
    fn new(path: PathBuf) -> Self {
        Self { path: Some(path) }
    }

    fn path(&self) -> &Path {
        self.path.as_deref().unwrap()
    }

    fn commit_replace(mut self, target: &Path) -> Result<(), RpfErr> {
        self.replace(target)
    }

    fn replace(&mut self, target: &Path) -> Result<(), RpfErr> {
        let src_path = self.path.as_ref().unwrap();
        let src_w = to_wide_null(src_path);
        let dst_w = to_wide_null(target);
        let ok = unsafe {
            MoveFileExW(
                src_w.as_ptr(),
                dst_w.as_ptr(),
                MOVEFILE_REPLACE_EXISTING,
            )
        };
        if ok != 0 {
            self.path = None;
            Ok(())
        } else {
            let err = std::io::Error::last_os_error();
            Err(RpfErr::Failed(format!(
                "Failed replacing target archive {}: {}",
                target.display(),
                err
            )))
        }
    }
}

impl Drop for TempPathGuard {
    fn drop(&mut self) {
        if let Some(p) = &self.path {
            let _ = fs::remove_file(p);
        }
    }
}

fn to_wide_null(path: &Path) -> Vec<u16> {
    use std::os::windows::ffi::OsStrExt;
    let mut w: Vec<u16> = path.as_os_str().encode_wide().collect();
    w.push(0);
    w
}

#[derive(Clone)]
enum PayloadSource {
    Existing {
        src_start: u64,
        byte_len: u64,
    },
    ForeignArchive {
        file: Arc<File>,
        src_start: u64,
        byte_len: u64,
    },
    ExternalBinary {
        path: PathBuf,
    },
    ExternalResource {
        path: PathBuf,
    },
    MemoryBytes(Vec<u8>),
}

#[derive(Clone)]
enum FileSpec {
    Binary {
        uncompressed_size: u32,
        file_size: u32,
        is_encrypted: bool,
    },
    Resource {
        file_size: u32,
        sys_flags: u32,
        gfx_flags: u32,
    },
}

#[derive(Clone)]
struct WFile {
    name: String,
    spec: FileSpec,
    payload: PayloadSource,
}

#[derive(Clone)]
struct WDir {
    name: String,
    dirs: Vec<WDir>,
    files: Vec<WFile>,
}

enum FlatEntry {
    Dir {
        name: String,
        entries_index: u32,
        entries_count: u32,
    },
    File {
        name: String,
        spec: FileSpec,
        payload: PayloadSource,
        assigned_offset_blocks: u32,
    },
}

fn ensure_open_or_none(enc: RpfEnc) -> Result<u32, RpfErr> {
    match enc {
        RpfEnc::Open | RpfEnc::Ng => Ok(ENC_OPEN),
        RpfEnc::None => Ok(ENC_NONE),
        RpfEnc::Aes | RpfEnc::Unknown(_) => Err(RpfErr::Fallback(
            "AES-encrypted RPF archives use CLI transaction engine.".to_string(),
        )),
    }
}

fn build_wdir_from_parsed(parsed: &ParsedRpf, start_pos: u64) -> Result<WDir, RpfErr> {
    fn visit(entries: &[EntryKind], idx: usize, start_pos: u64) -> Result<WDir, RpfErr> {
        let dir = match &entries[idx] {
            EntryKind::Directory(d) => d,
            _ => return Err(RpfErr::Failed("Invalid directory index in RPF.".to_string())),
        };
        let mut dirs = Vec::with_capacity(dir.dirs.len());
        for &d_idx in &dir.dirs {
            dirs.push(visit(entries, d_idx, start_pos)?);
        }
        let mut files = Vec::with_capacity(dir.files.len());
        for &f_idx in &dir.files {
            match &entries[f_idx] {
                EntryKind::Binary { name, bin, .. } => {
                    let byte_len = bin.get_file_size();
                    files.push(WFile {
                        name: name.clone(),
                        spec: FileSpec::Binary {
                            uncompressed_size: bin.uncompressed_size,
                            file_size: bin.file_size,
                            is_encrypted: bin.is_encrypted,
                        },
                        payload: PayloadSource::Existing {
                            src_start: start_pos + (bin.file_offset as u64) * SECTOR_SIZE,
                            byte_len,
                        },
                    });
                }
                EntryKind::Resource { name, res, .. } => {
                    let byte_len = res.get_file_size();
                    files.push(WFile {
                        name: name.clone(),
                        spec: FileSpec::Resource {
                            file_size: res.file_size,
                            sys_flags: res.sys_flags,
                            gfx_flags: res.gfx_flags,
                        },
                        payload: PayloadSource::Existing {
                            src_start: start_pos + (res.file_offset as u64) * SECTOR_SIZE,
                            byte_len,
                        },
                    });
                }
                EntryKind::Directory(_) => {}
            }
        }
        Ok(WDir {
            name: dir.name.clone(),
            dirs,
            files,
        })
    }
    visit(&parsed.entries, 0, start_pos)
}

fn open_top_level_open_rpf(archive_path: &Path) -> Result<(File, u64, ParsedRpf, u32), RpfErr> {
    let mut file = File::open(archive_path)
        .map_err(|e| RpfErr::Failed(format!("Cannot open archive {}: {}", archive_path.display(), e)))?;
    let len = file
        .metadata()
        .map_err(|e| RpfErr::Failed(format!("Cannot stat archive: {}", e)))?
        .len();
    let arch_name = archive_path
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("archive.rpf");
    let keys = crate::crypto::get_keys();
    let parsed = parse_rpf_header(&mut file, len, 0, arch_name, arch_name, len, keys.as_ref()).map_err(|e| match e {
        RpfErr::KeysRequired(_) => RpfErr::Fallback("Encrypted RPF delegates to CLI.".to_string()),
        other => other,
    })?;
    let enc_u32 = ensure_open_or_none(parsed.encryption)?;
    Ok((file, len, parsed, enc_u32))
}

fn find_dir_mut<'a>(root: &'a mut WDir, segments: &[&str]) -> Option<&'a mut WDir> {
    let mut cur = root;
    for seg in segments {
        let next = cur
            .dirs
            .iter_mut()
            .find(|d| d.name.eq_ignore_ascii_case(seg))?;
        cur = next;
    }
    Some(cur)
}

fn ensure_dir_path_mut<'a>(root: &'a mut WDir, segments: &[String]) -> Result<&'a mut WDir, RpfErr> {
    let mut cur = root;
    for seg in segments {
        validate_entry_name(seg)?;
        if cur
            .files
            .iter()
            .any(|f| f.name.eq_ignore_ascii_case(seg))
        {
            return Err(RpfErr::Failed(format!(
                "A file with name '{}' already exists along directory path.",
                seg
            )));
        }
        let pos = cur.dirs.iter().position(|d| d.name.eq_ignore_ascii_case(seg));
        cur = if let Some(idx) = pos {
            &mut cur.dirs[idx]
        } else {
            cur.dirs.push(WDir {
                name: seg.clone(),
                dirs: Vec::new(),
                files: Vec::new(),
            });
            cur.dirs.last_mut().unwrap()
        };
    }
    Ok(cur)
}

fn split_selector_segments_raw(archive_path: &Path, selector: Option<&str>) -> Vec<String> {
    let raw = selector.unwrap_or("").trim();
    if raw.is_empty() {
        return Vec::new();
    }
    let norm = normalize_archive_selector(raw);
    if norm.is_empty() {
        return Vec::new();
    }
    let arch_lower = archive_path
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("")
        .to_lowercase();

    let mut parts: Vec<&str> = norm.split('\\').filter(|s| !s.is_empty()).collect();
    if !arch_lower.is_empty() && !parts.is_empty() && parts[0].eq_ignore_ascii_case(&arch_lower) {
        parts.remove(0);
    }

    parts.into_iter().map(|s| s.to_string()).collect()
}

fn split_at_first_nested_rpf<'a>(
    parts: &'a [String],
    allow_trailing_rpf_target: bool,
) -> Option<(&'a [String], &'a str, &'a [String])> {
    for (idx, part) in parts.iter().enumerate() {
        let is_container = if allow_trailing_rpf_target {
            idx + 1 < parts.len()
        } else {
            true
        };
        if is_container && part.to_ascii_lowercase().ends_with(".rpf") {
            return Some((&parts[..idx], part.as_str(), &parts[idx + 1..]));
        }
    }
    None
}

fn split_all_container_rpf_prefix(parts: &[String], allow_trailing_rpf_target: bool) -> (Vec<String>, Vec<String>) {
    let limit = if allow_trailing_rpf_target {
        parts.len().saturating_sub(1)
    } else {
        parts.len()
    };
    let mut last_rpf_plus_one = 0usize;
    for i in 0..limit {
        if parts[i].to_ascii_lowercase().ends_with(".rpf") {
            last_rpf_plus_one = i + 1;
        }
    }
    (
        parts[..last_rpf_plus_one].to_vec(),
        parts[last_rpf_plus_one..].to_vec(),
    )
}

fn validate_entry_name(name: &str) -> Result<(), RpfErr> {
    let trimmed = name.trim();
    if trimmed.is_empty() {
        return Err(RpfErr::Usage("Entry name cannot be empty.".to_string()));
    }
    if trimmed == "." || trimmed == ".." {
        return Err(RpfErr::Usage("Invalid entry name.".to_string()));
    }
    if trimmed.chars().any(|c| c == '\\' || c == '/' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|') {
        return Err(RpfErr::Usage("Entry name contains invalid path characters.".to_string()));
    }
    Ok(())
}

#[inline]
fn cmp_ordinal_utf16(a: &str, b: &str) -> std::cmp::Ordering {
    a.encode_utf16().cmp(b.encode_utf16())
}

fn prepare_external_file(path: &Path) -> Result<(FileSpec, PayloadSource, u64), RpfErr> {
    let name_lower = path
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("")
        .to_lowercase();
    prepare_external_file_with_name(path, &name_lower)
}

fn prepare_external_file_with_name(path: &Path, target_name: &str) -> Result<(FileSpec, PayloadSource, u64), RpfErr> {
    let mut f = File::open(path)
        .map_err(|e| RpfErr::Failed(format!("Cannot open source file {}: {}", path.display(), e)))?;
    let meta = f
        .metadata()
        .map_err(|e| RpfErr::Failed(format!("Cannot stat source file {}: {}", path.display(), e)))?;
    let len_u64 = meta.len();
    if len_u64 > 0xFFFF_FFFE {
        return Err(RpfErr::Fallback("File exceeds 4GB RPF7 entry limit.".to_string()));
    }
    let len = len_u64 as u32;
    let name_lower = target_name.to_lowercase();

    let mut hdr = [0u8; 16];
    let is_rsc7 = if len_u64 >= 16 && f.read_exact(&mut hdr).is_ok() {
        u32::from_le_bytes(hdr[0..4].try_into().unwrap()) == RSC7_MAGIC
    } else {
        false
    };

    if is_rsc7 {
        if len >= 0xFF_FFFF {
            return Err(RpfErr::Fallback(
                "Large >=16MB RSC7 resource delegates to CLI.".to_string(),
            ));
        }
        let sys_flags = u32::from_le_bytes(hdr[8..12].try_into().unwrap());
        let gfx_flags = u32::from_le_bytes(hdr[12..16].try_into().unwrap());
        return Ok((
            FileSpec::Resource {
                file_size: len,
                sys_flags,
                gfx_flags,
            },
            PayloadSource::ExternalResource {
                path: path.to_path_buf(),
            },
            len_u64,
        ));
    }

    let mut is_rpf_file = false;
    if name_lower.ends_with(".rpf") && len_u64 >= 16 {
        if u32::from_le_bytes(hdr[0..4].try_into().unwrap()) == RPF7_MAGIC {
            is_rpf_file = true;
        }
    }
    let is_awc = name_lower.ends_with(".awc");

    if is_rpf_file || is_awc || len_u64 >= 0xFE_0000 {
        return Ok((
            FileSpec::Binary {
                uncompressed_size: len,
                file_size: 0,
                is_encrypted: false,
            },
            PayloadSource::ExternalBinary {
                path: path.to_path_buf(),
            },
            len_u64,
        ));
    }

    // Wrap small/medium binary files (<15.8 MB) as stored DEFLATE so both ExtractFileBinary & ScanStructure pass cleanly with zero compression overhead.
    f.seek(SeekFrom::Start(0))
        .map_err(|e| RpfErr::Failed(format!("Seek failed: {}", e)))?;
    let mut raw = Vec::with_capacity(len as usize);
    f.read_to_end(&mut raw)
        .map_err(|e| RpfErr::Failed(format!("Read failed: {}", e)))?;
    let deflated = encode_stored_deflate(&raw);
    if deflated.len() > 0xFF_FFFF {
        return Ok((
            FileSpec::Binary {
                uncompressed_size: len,
                file_size: 0,
                is_encrypted: false,
            },
            PayloadSource::MemoryBytes(raw),
            len_u64,
        ));
    }
    let deflated_len = deflated.len() as u64;
    Ok((
        FileSpec::Binary {
            uncompressed_size: len,
            file_size: deflated_len as u32,
            is_encrypted: false,
        },
        PayloadSource::MemoryBytes(deflated),
        deflated_len,
    ))
}

fn flatten_wdir(root: WDir) -> Result<(Vec<FlatEntry>, Vec<u8>), RpfErr> {
    enum BuildNode {
        Dir(WDir),
        File(WFile),
    }

    let mut flat: Vec<FlatEntry> = Vec::new();
    flat.push(FlatEntry::Dir {
        name: String::new(),
        entries_index: 0,
        entries_count: 0,
    });

    enum Pending {
        Dir { flat_idx: usize, node: WDir },
    }

    let mut stack = vec![Pending::Dir {
        flat_idx: 0,
        node: root,
    }];

    while let Some(Pending::Dir { flat_idx, node }) = stack.pop() {
        let mut children: Vec<BuildNode> =
            Vec::with_capacity(node.dirs.len() + node.files.len());
        for d in node.dirs {
            children.push(BuildNode::Dir(d));
        }
        for f in node.files {
            children.push(BuildNode::File(f));
        }
        children.sort_by(|a, b| {
            let na = match a {
                BuildNode::Dir(d) => d.name.as_str(),
                BuildNode::File(f) => f.name.as_str(),
            };
            let nb = match b {
                BuildNode::Dir(d) => d.name.as_str(),
                BuildNode::File(f) => f.name.as_str(),
            };
            cmp_ordinal_utf16(na, nb)
        });

        let start_index = flat.len() as u32;
        let child_count = children.len() as u32;
        if let FlatEntry::Dir {
            ref mut entries_index,
            ref mut entries_count,
            ..
        } = flat[flat_idx]
        {
            *entries_index = start_index;
            *entries_count = child_count;
        }

        for child in children {
            match child {
                BuildNode::Dir(d) => {
                    let child_flat_idx = flat.len();
                    flat.push(FlatEntry::Dir {
                        name: d.name.clone(),
                        entries_index: 0,
                        entries_count: 0,
                    });
                    stack.push(Pending::Dir {
                        flat_idx: child_flat_idx,
                        node: d,
                    });
                }
                BuildNode::File(f) => {
                    flat.push(FlatEntry::File {
                        name: f.name,
                        spec: f.spec,
                        payload: f.payload,
                        assigned_offset_blocks: 0,
                    });
                }
            }
        }
    }

    // Build deduplicated names table matching RpfFile.GetHeaderNamesData
    let mut name_map: HashMap<String, u32> = HashMap::with_capacity(flat.len());
    let mut names_buf: Vec<u8> = Vec::with_capacity(flat.len() * 16 + 16);
    for entry in &flat {
        let name = match entry {
            FlatEntry::Dir { name, .. } | FlatEntry::File { name, .. } => name.as_str(),
        };
        if !name_map.contains_key(name) {
            let off = names_buf.len() as u32;
            name_map.insert(name.to_string(), off);
            names_buf.extend_from_slice(name.as_bytes());
            names_buf.push(0);
        }
    }
    while names_buf.len() % 16 != 0 {
        names_buf.push(0);
    }

    // Verify all file name offsets fit into u16 (CodeWalker RPF7 requirement)
    for entry in &flat {
        if let FlatEntry::File { name, .. } = entry {
            let off = *name_map.get(name.as_str()).unwrap_or(&0);
            if off > u16::MAX as u32 {
                return Err(RpfErr::Fallback(
                    "Names table exceeds u16 offset range.".to_string(),
                ));
            }
        }
    }

    // Ensure names_buf also helps reconstruct final entries table later
    let _ = &name_map;
    Ok((flat, names_buf))
}

fn make_temp_archive_path(dir: &Path, base_name: &str) -> PathBuf {
    let seq = TEMP_SEQ.fetch_add(1, Ordering::Relaxed);
    let safe_base: String = base_name
        .chars()
        .map(|c| if c.is_ascii_alphanumeric() || c == '.' || c == '_' || c == '-' { c } else { '_' })
        .collect();
    let tmp_name = format!(".{}.rpf_native_tmp.{}.{}", safe_base, std::process::id(), seq);
    dir.join(tmp_name)
}

fn write_wdir_to_temp(
    temp_path: &Path,
    arch_name: &str,
    mut src_file: Option<&mut File>,
    root: WDir,
    encryption_u32: u32,
    defrag_nested: bool,
    cancel: Option<&AtomicBool>,
) -> Result<(u64, u64, Vec<String>), RpfErr> {
    let mut preserved_nested = Vec::new();
    let (mut flat, names_buf) = flatten_wdir(root)?;

    let mut name_offsets: HashMap<String, u32> = HashMap::new();
    {
        let mut scan_off = 0usize;
        while scan_off < names_buf.len() {
            if let Some(rel_end) = names_buf[scan_off..].iter().position(|&b| b == 0) {
                let s = std::str::from_utf8(&names_buf[scan_off..scan_off + rel_end])
                    .unwrap_or("")
                    .to_string();
                name_offsets.entry(s).or_insert(scan_off as u32);
                scan_off += rel_end + 1;
            } else {
                break;
            }
        }
    }

    let entry_count = flat.len() as u32;
    let names_len = names_buf.len() as u32;
    let header_used = 16u64 + (entry_count as u64) * 16 + (names_len as u64);
    let header_blocks = (header_used + SECTOR_SIZE - 1) / SECTOR_SIZE;

    let mut files_written = 0u64;
    let final_bytes;

    {
        let out_raw = OpenOptions::new()
            .create_new(true)
            .write(true)
            .read(true)
            .open(temp_path)
            .map_err(|e| RpfErr::Failed(format!("Cannot create temp archive: {}", e)))?;
        let mut writer = BufWriter::with_capacity(COPY_CHUNK_BYTES, out_raw);

        // Write zeroed header placeholder of `header_bytes`
        let zeros = [0u8; 512];
        for _ in 0..header_blocks {
            writer
                .write_all(&zeros)
                .map_err(|e| RpfErr::Failed(format!("Header reserve write failed: {}", e)))?;
        }

        let mut cur_block = header_blocks;
        let mut copy_buf = vec![0u8; COPY_CHUNK_BYTES];

        for entry in flat.iter_mut() {
            if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                return Err(RpfErr::Cancelled);
            }
            let FlatEntry::File {
                name,
                spec,
                payload,
                assigned_offset_blocks,
            } = entry
            else {
                continue;
            };

            if cur_block > 0x7F_FFFF && matches!(spec, FileSpec::Resource { .. }) {
                return Err(RpfErr::Fallback(
                    "Archive offset exceeds resource 23-bit block range.".to_string(),
                ));
            }
            if cur_block > 0xFF_FFFF {
                return Err(RpfErr::Fallback(
                    "Archive offset exceeds binary 24-bit block range.".to_string(),
                ));
            }

            *assigned_offset_blocks = cur_block as u32;
            let written_bytes: u64 = match payload {
                PayloadSource::Existing { src_start, byte_len } => {
                    let sf = src_file
                        .as_mut()
                        .ok_or_else(|| RpfErr::Failed("Missing source archive handle.".to_string()))?;

                    // Optional nested OPEN/NONE RPF compaction when requested
                    let mut handled_nested = false;
                    let mut actual_len = *byte_len;
                    if defrag_nested && name.to_lowercase().ends_with(".rpf") && *byte_len >= 512 {
                        if let FileSpec::Binary {
                            ref mut uncompressed_size,
                            ref mut file_size,
                            is_encrypted,
                        } = spec
                        {
                            if !*is_encrypted && *file_size == 0 {
                                match try_defrag_nested_open_rpf(
                                    sf,
                                    *src_start,
                                    *byte_len,
                                    name,
                                    cancel,
                                ) {
                                    Ok(Some(compacted)) => {
                                        actual_len = compacted.len() as u64;
                                        *uncompressed_size = actual_len as u32;
                                        writer.write_all(&compacted).map_err(|e| {
                                            RpfErr::Failed(format!("Write nested RPF failed: {}", e))
                                        })?;
                                        handled_nested = true;
                                    }
                                    Err(RpfErr::InvalidToc(_)) => preserved_nested.push(name.clone()),
                                    Ok(None) => {}
                                    Err(e) => return Err(e),
                                }
                            }
                        }
                    }

                    if !handled_nested {
                        sf.seek(SeekFrom::Start(*src_start))
                            .map_err(|e| RpfErr::Failed(format!("Seek source failed: {}", e)))?;
                        let mut rem = *byte_len;
                        while rem > 0 {
                            if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                                return Err(RpfErr::Cancelled);
                            }
                            let take = (rem as usize).min(copy_buf.len());
                            sf.read_exact(&mut copy_buf[..take])
                                .map_err(|e| RpfErr::Failed(format!("Read payload failed: {}", e)))?;
                            writer
                                .write_all(&copy_buf[..take])
                                .map_err(|e| RpfErr::Failed(format!("Write payload failed: {}", e)))?;
                            rem -= take as u64;
                        }
                    }
                    actual_len
                }
                PayloadSource::ForeignArchive { file, src_start, byte_len } => {
                    let mut source = file.as_ref();
                    source.seek(SeekFrom::Start(*src_start))
                        .map_err(|e| RpfErr::Failed(format!("Cannot seek move source: {e}")))?;
                    let mut remaining = *byte_len;
                    while remaining != 0 {
                        if cancel.is_some_and(|flag| flag.load(Ordering::Relaxed)) {
                            return Err(RpfErr::Cancelled);
                        }
                        let take = remaining.min(copy_buf.len() as u64) as usize;
                        source.read_exact(&mut copy_buf[..take])
                            .and_then(|_| writer.write_all(&copy_buf[..take]))
                            .map_err(|e| RpfErr::Failed(format!("Cannot copy moved payload: {e}")))?;
                        remaining -= take as u64;
                    }
                    *byte_len
                }
                PayloadSource::ExternalBinary { path } => {
                    let mut ext = File::open(path)
                        .map_err(|e| RpfErr::Failed(format!("Open source failed: {}", e)))?;
                    let mut total = 0u64;
                    loop {
                        let n = ext
                            .read(&mut copy_buf)
                            .map_err(|e| RpfErr::Failed(format!("Read source failed: {}", e)))?;
                        if n == 0 {
                            break;
                        }
                        writer
                            .write_all(&copy_buf[..n])
                            .map_err(|e| RpfErr::Failed(format!("Write source failed: {}", e)))?;
                        total += n as u64;
                    }
                    total
                }
                PayloadSource::ExternalResource { path } => {
                    let mut ext = File::open(path)
                        .map_err(|e| RpfErr::Failed(format!("Open resource failed: {}", e)))?;
                    let mut total = 0u64;
                    loop {
                        let n = ext
                            .read(&mut copy_buf)
                            .map_err(|e| RpfErr::Failed(format!("Read resource failed: {}", e)))?;
                        if n == 0 {
                            break;
                        }
                        writer
                            .write_all(&copy_buf[..n])
                            .map_err(|e| RpfErr::Failed(format!("Write resource failed: {}", e)))?;
                        total += n as u64;
                    }
                    total
                }
                PayloadSource::MemoryBytes(bytes) => {
                    writer
                        .write_all(bytes)
                        .map_err(|e| RpfErr::Failed(format!("Write payload failed: {}", e)))?;
                    bytes.len() as u64
                }
            };

            let pad_rem = (written_bytes % SECTOR_SIZE) as usize;
            if pad_rem > 0 {
                let pad_len = (SECTOR_SIZE as usize) - pad_rem;
                writer
                    .write_all(&zeros[..pad_len])
                    .map_err(|e| RpfErr::Failed(format!("Sector padding write failed: {}", e)))?;
            }
            let used_blocks = (written_bytes + SECTOR_SIZE - 1) / SECTOR_SIZE;
            cur_block += used_blocks;
            files_written += 1;
        }

        final_bytes = cur_block * SECTOR_SIZE;

        // Serialize finalized entry table & overwrite header at position 0
        let mut entries_bytes = Vec::with_capacity((entry_count as usize) * 16);
        for entry in &flat {
            match entry {
                FlatEntry::Dir {
                    name,
                    entries_index,
                    entries_count,
                } => {
                    let off = *name_offsets.get(name.as_str()).unwrap_or(&0);
                    entries_bytes.extend_from_slice(&off.to_le_bytes());
                    entries_bytes.extend_from_slice(&DIR_IDENT.to_le_bytes());
                    entries_bytes.extend_from_slice(&entries_index.to_le_bytes());
                    entries_bytes.extend_from_slice(&entries_count.to_le_bytes());
                }
                FlatEntry::File {
                    name,
                    spec,
                    assigned_offset_blocks,
                    ..
                } => {
                    let name_off = *name_offsets.get(name.as_str()).unwrap_or(&0) as u16;
                    entries_bytes.extend_from_slice(&name_off.to_le_bytes());
                    match spec {
                        FileSpec::Binary {
                            uncompressed_size,
                            file_size,
                            is_encrypted,
                        } => {
                            let fs = *file_size;
                            let fo = *assigned_offset_blocks;
                            entries_bytes.push((fs & 0xFF) as u8);
                            entries_bytes.push(((fs >> 8) & 0xFF) as u8);
                            entries_bytes.push(((fs >> 16) & 0xFF) as u8);
                            entries_bytes.push((fo & 0xFF) as u8);
                            entries_bytes.push(((fo >> 8) & 0xFF) as u8);
                            entries_bytes.push(((fo >> 16) & 0xFF) as u8);
                            entries_bytes.extend_from_slice(&uncompressed_size.to_le_bytes());
                            entries_bytes.extend_from_slice(&(if *is_encrypted { 1u32 } else { 0u32 }).to_le_bytes());
                        }
                        FileSpec::Resource {
                            file_size,
                            sys_flags,
                            gfx_flags,
                        } => {
                            let fs = (*file_size).min(0xFF_FFFF);
                            let fo = *assigned_offset_blocks;
                            entries_bytes.push((fs & 0xFF) as u8);
                            entries_bytes.push(((fs >> 8) & 0xFF) as u8);
                            entries_bytes.push(((fs >> 16) & 0xFF) as u8);
                            entries_bytes.push((fo & 0xFF) as u8);
                            entries_bytes.push(((fo >> 8) & 0xFF) as u8);
                            entries_bytes.push((((fo >> 16) & 0xFF) | 0x80) as u8);
                            entries_bytes.extend_from_slice(&sys_flags.to_le_bytes());
                            entries_bytes.extend_from_slice(&gfx_flags.to_le_bytes());
                        }
                    }
                }
            }
        }

        writer
            .seek(SeekFrom::Start(0))
            .map_err(|e| RpfErr::Failed(format!("Header seek failed: {}", e)))?;
        writer
            .write_all(&RPF7_MAGIC.to_le_bytes())
            .map_err(|e| RpfErr::Failed(format!("Write magic failed: {}", e)))?;
        writer
            .write_all(&entry_count.to_le_bytes())
            .map_err(|e| RpfErr::Failed(format!("Write count failed: {}", e)))?;
        writer
            .write_all(&names_len.to_le_bytes())
            .map_err(|e| RpfErr::Failed(format!("Write namesLen failed: {}", e)))?;
        writer
            .write_all(&encryption_u32.to_le_bytes())
            .map_err(|e| RpfErr::Failed(format!("Write encryption failed: {}", e)))?;
        writer
            .write_all(&entries_bytes)
            .map_err(|e| RpfErr::Failed(format!("Write entries failed: {}", e)))?;
        writer
            .write_all(&names_buf)
            .map_err(|e| RpfErr::Failed(format!("Write names failed: {}", e)))?;
        writer
            .flush()
            .map_err(|e| RpfErr::Failed(format!("Flush temp archive failed: {}", e)))?;
        let raw_file = writer
            .into_inner()
            .map_err(|e| RpfErr::Failed(format!("Finish temp archive failed: {}", e)))?;
        drop(raw_file);
    }

    // Re-open and fully verify temp archive structure before accepting
    {
        let mut verify_f = File::open(temp_path)
            .map_err(|e| RpfErr::Failed(format!("Verify open failed: {}", e)))?;
        let verify_len = verify_f
            .metadata()
            .map_err(|e| RpfErr::Failed(format!("Verify stat failed: {}", e)))?
            .len();
        let verified = parse_rpf_header(&mut verify_f, verify_len, 0, arch_name, arch_name, verify_len, None)?;
        if verified.entry_count != entry_count {
            return Err(RpfErr::Failed("Post-write RPF verification entry count mismatch.".to_string()));
        }
    }

    Ok((files_written, final_bytes, preserved_nested))
}

fn write_archive_from_wdir(
    target_path: &Path,
    mut src_file: Option<File>,
    root: WDir,
    encryption_u32: u32,
    defrag_nested: bool,
    cancel: Option<&AtomicBool>,
) -> Result<(u64, u64, Vec<String>), RpfErr> {
    let parent = target_path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    let arch_name = target_path
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("archive.rpf");
    let tmp_path = make_temp_archive_path(parent, arch_name);
    let guard = TempPathGuard::new(tmp_path);

    let result = write_wdir_to_temp(
        guard.path(),
        arch_name,
        src_file.as_mut(),
        root,
        encryption_u32,
        defrag_nested,
        cancel,
    )?;

    // Explicitly close source handle BEFORE atomic MoveFileExW replace on Windows!
    drop(src_file);
    if cancel.is_some_and(|flag| flag.load(Ordering::Relaxed)) {
        return Err(RpfErr::Cancelled);
    }
    guard.commit_replace(target_path)?;
    invalidate_cache_for_path(Some(&target_path.to_string_lossy()));
    Ok(result)
}

fn mutate_rpf_tree<F>(
    src_file: &mut File,
    src_total_len: u64,
    start_pos: u64,
    arch_name: &str,
    parts: &[String],
    allow_trailing_rpf_target: bool,
    temp_dir: &Path,
    temp_guards: &mut Vec<TempPathGuard>,
    cancel: Option<&AtomicBool>,
    leaf_mutator: &mut F,
) -> Result<(WDir, u32), RpfErr>
where
    F: FnMut(&mut WDir, &[String]) -> Result<(), RpfErr>,
{
    let arch_size = src_total_len.saturating_sub(start_pos);
    let keys = crate::crypto::get_keys();
    let parsed = parse_rpf_header(
        src_file,
        src_total_len,
        start_pos,
        arch_name,
        arch_name,
        arch_size,
        keys.as_ref(),
    )
    .map_err(|e| match e {
        RpfErr::KeysRequired(_) => RpfErr::Fallback("Encrypted RPF delegates to CLI.".to_string()),
        other => other,
    })?;
    let enc_u32 = ensure_open_or_none(parsed.encryption)?;
    let mut root = build_wdir_from_parsed(&parsed, start_pos)?;

    if let Some((parent_dirs, nested_name, inner_segs)) = split_at_first_nested_rpf(parts, allow_trailing_rpf_target) {
        let parent_refs: Vec<&str> = parent_dirs.iter().map(|s| s.as_str()).collect();
        let parent_dir = find_dir_mut(&mut root, &parent_refs)
            .ok_or_else(|| RpfErr::NotFound("Nested RPF parent folder not found.".to_string()))?;
        let file_entry = parent_dir
            .files
            .iter_mut()
            .find(|f| f.name.eq_ignore_ascii_case(nested_name))
            .ok_or_else(|| RpfErr::NotFound(format!("Nested RPF not found: {}", nested_name)))?;

        let (src_start, byte_len) = match (&file_entry.spec, &file_entry.payload) {
            (
                FileSpec::Binary {
                    file_size: 0,
                    is_encrypted: false,
                    ..
                },
                PayloadSource::Existing { src_start, byte_len },
            ) => (*src_start, *byte_len),
            _ => {
                return Err(RpfErr::Fallback(
                    "Compressed or encrypted nested RPF delegates to CLI.".to_string(),
                ));
            }
        };

        let actual_nested_name = file_entry.name.clone();
        let (nested_root, nested_enc) = mutate_rpf_tree(
            src_file,
            src_start + byte_len,
            src_start,
            &actual_nested_name,
            inner_segs,
            allow_trailing_rpf_target,
            temp_dir,
            temp_guards,
            cancel,
            leaf_mutator,
        )?;

        let nested_tmp = make_temp_archive_path(temp_dir, &actual_nested_name);
        let guard = TempPathGuard::new(nested_tmp.clone());
        let (_, new_len, _) = write_wdir_to_temp(
            guard.path(),
            &actual_nested_name,
            Some(src_file),
            nested_root,
            nested_enc,
            false,
            cancel,
        )?;
        let new_len_u32 = u32::try_from(new_len)
            .map_err(|_| RpfErr::Fallback("Rebuilt nested RPF exceeds 4GB limit.".to_string()))?;
        temp_guards.push(guard);

        file_entry.spec = FileSpec::Binary {
            uncompressed_size: new_len_u32,
            file_size: 0,
            is_encrypted: false,
        };
        file_entry.payload = PayloadSource::ExternalBinary { path: nested_tmp };
        Ok((root, enc_u32))
    } else {
        leaf_mutator(&mut root, parts)?;
        Ok((root, enc_u32))
    }
}

fn mutate_archive_at_path<F>(
    archive_path: &Path,
    selector_parts: &[String],
    allow_trailing_rpf_target: bool,
    cancel: Option<&AtomicBool>,
    mut leaf_mutator: F,
) -> Result<(), RpfErr>
where
    F: FnMut(&mut WDir, &[String]) -> Result<(), RpfErr>,
{
    let (mut src_file, total_len, _, _) = open_top_level_open_rpf(archive_path)?;
    let arch_name = archive_path
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("archive.rpf");
    let parent_dir = archive_path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    let mut temp_guards: Vec<TempPathGuard> = Vec::new();
    let (root, enc_u32) = mutate_rpf_tree(
        &mut src_file,
        total_len,
        0,
        arch_name,
        selector_parts,
        allow_trailing_rpf_target,
        parent_dir,
        &mut temp_guards,
        cancel,
        &mut leaf_mutator,
    )?;
    write_archive_from_wdir(archive_path, Some(src_file), root, enc_u32, false, cancel)?;
    drop(temp_guards);
    Ok(())
}

fn try_defrag_nested_open_rpf(
    parent_file: &mut File,
    nested_start: u64,
    nested_len: u64,
    nested_name: &str,
    cancel: Option<&AtomicBool>,
) -> Result<Option<Vec<u8>>, RpfErr> {
    let mut hdr = [0u8; 16];
    parent_file
        .seek(SeekFrom::Start(nested_start))
        .map_err(|e| RpfErr::Failed(format!("Nested RPF seek failed: {}", e)))?;
    parent_file
        .read_exact(&mut hdr)
        .map_err(|e| RpfErr::Failed(format!("Nested RPF header read failed: {}", e)))?;

    let magic = u32::from_le_bytes(hdr[0..4].try_into().unwrap());
    if magic != RPF7_MAGIC {
        return Ok(None);
    }
    let enc = RpfEnc::from_u32(u32::from_le_bytes(hdr[12..16].try_into().unwrap()));
    if !matches!(enc, RpfEnc::Open | RpfEnc::None | RpfEnc::Ng) {
        // AES or unknown nested RPF cannot be re-signed by native writer; copy intact bytes cleanly
        return Ok(None);
    }

    let keys = crate::crypto::get_keys();
    let parsed = match parse_rpf_header(
        parent_file,
        nested_start + nested_len,
        nested_start,
        nested_name,
        nested_name,
        nested_len,
        keys.as_ref(),
    ) {
        Ok(p) => p,
        Err(RpfErr::KeysRequired(_)) => return Ok(None),
        Err(e) => return Err(e),
    };

    let root = build_wdir_from_parsed(&parsed, nested_start)?;
    let (mut flat, names_buf) = flatten_wdir(root)?;

    let mut name_offsets: HashMap<String, u32> = HashMap::new();
    let mut scan_off = 0usize;
    while scan_off < names_buf.len() {
        if let Some(rel_end) = names_buf[scan_off..].iter().position(|&b| b == 0) {
            let s = std::str::from_utf8(&names_buf[scan_off..scan_off + rel_end])
                .unwrap_or("")
                .to_string();
            name_offsets.entry(s).or_insert(scan_off as u32);
            scan_off += rel_end + 1;
        } else {
            break;
        }
    }

    let entry_count = flat.len() as u32;
    let names_len = names_buf.len() as u32;
    let header_blocks = ((16u64 + (entry_count as u64) * 16 + (names_len as u64)) + SECTOR_SIZE - 1) / SECTOR_SIZE;
    let mut cur_block = header_blocks;

    // Pre-calculate exact compacted size so single allocation suffices
    let mut total_blocks = header_blocks;
    for entry in &flat {
        if let FlatEntry::File { payload: PayloadSource::Existing { byte_len, .. }, .. } = entry {
            total_blocks += (*byte_len + SECTOR_SIZE - 1) / SECTOR_SIZE;
        }
    }
    let final_len = (total_blocks * SECTOR_SIZE) as usize;
    if final_len as u64 >= nested_len {
        return Ok(None); // Already compact!
    }

    let mut out = vec![0u8; final_len];
    for entry in flat.iter_mut() {
        if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
            return Err(RpfErr::Cancelled);
        }
        let FlatEntry::File {
            payload: PayloadSource::Existing { src_start, byte_len },
            assigned_offset_blocks,
            spec,
            ..
        } = entry
        else {
            continue;
        };
        if cur_block > 0x7F_FFFF && matches!(spec, FileSpec::Resource { .. }) {
            return Ok(None);
        }
        *assigned_offset_blocks = cur_block as u32;
        let dst_off = (cur_block * SECTOR_SIZE) as usize;
        parent_file
            .seek(SeekFrom::Start(*src_start))
            .map_err(|e| RpfErr::Failed(format!("Nested RPF payload seek failed: {}", e)))?;
        parent_file
            .read_exact(&mut out[dst_off..dst_off + (*byte_len as usize)])
            .map_err(|e| RpfErr::Failed(format!("Nested RPF payload read failed: {}", e)))?;
        cur_block += (*byte_len + SECTOR_SIZE - 1) / SECTOR_SIZE;
    }

    // Write nested header
    let mut pos = 0usize;
    let mut put = |bytes: &[u8]| {
        out[pos..pos + bytes.len()].copy_from_slice(bytes);
        pos += bytes.len();
    };
    let enc_u32 = if matches!(enc, RpfEnc::Open) { ENC_OPEN } else { ENC_NONE };
    put(&RPF7_MAGIC.to_le_bytes());
    put(&entry_count.to_le_bytes());
    put(&names_len.to_le_bytes());
    put(&enc_u32.to_le_bytes());

    for entry in &flat {
        match entry {
            FlatEntry::Dir { name, entries_index, entries_count } => {
                let off = *name_offsets.get(name.as_str()).unwrap_or(&0);
                put(&off.to_le_bytes());
                put(&DIR_IDENT.to_le_bytes());
                put(&entries_index.to_le_bytes());
                put(&entries_count.to_le_bytes());
            }
            FlatEntry::File { name, spec, assigned_offset_blocks, .. } => {
                let noff = (*name_offsets.get(name.as_str()).unwrap_or(&0) as u16).to_le_bytes();
                put(&noff);
                match spec {
                    FileSpec::Binary { uncompressed_size, file_size, is_encrypted } => {
                        let fs = *file_size;
                        let fo = *assigned_offset_blocks;
                        put(&[(fs & 0xFF) as u8, ((fs >> 8) & 0xFF) as u8, ((fs >> 16) & 0xFF) as u8]);
                        put(&[(fo & 0xFF) as u8, ((fo >> 8) & 0xFF) as u8, ((fo >> 16) & 0xFF) as u8]);
                        put(&uncompressed_size.to_le_bytes());
                        put(&(if *is_encrypted { 1u32 } else { 0u32 }).to_le_bytes());
                    }
                    FileSpec::Resource { file_size, sys_flags, gfx_flags } => {
                        let fs = (*file_size).min(0xFF_FFFF);
                        let fo = *assigned_offset_blocks;
                        put(&[(fs & 0xFF) as u8, ((fs >> 8) & 0xFF) as u8, ((fs >> 16) & 0xFF) as u8]);
                        put(&[(fo & 0xFF) as u8, ((fo >> 8) & 0xFF) as u8, (((fo >> 16) & 0xFF) | 0x80) as u8]);
                        put(&sys_flags.to_le_bytes());
                        put(&gfx_flags.to_le_bytes());
                    }
                }
            }
        }
    }
    put(&names_buf);
    Ok(Some(out))
}

pub(crate) fn create_internal(output_path: &Path) -> Result<Vec<u8>, RpfErr> {
    if output_path.exists() {
        return Err(RpfErr::Failed(format!(
            "Target archive already exists: {}",
            output_path.display()
        )));
    }
    if let Some(parent) = output_path.parent().filter(|p| !p.as_os_str().is_empty()) {
        fs::create_dir_all(parent)
            .map_err(|e| RpfErr::Failed(format!("Cannot create directory: {}", e)))?;
    }
    let mut buf = [0u8; 512];
    buf[0..4].copy_from_slice(&RPF7_MAGIC.to_le_bytes());
    buf[4..8].copy_from_slice(&1u32.to_le_bytes()); // entry_count = 1 (Root)
    buf[8..12].copy_from_slice(&16u32.to_le_bytes()); // names_len = 16
    buf[12..16].copy_from_slice(&ENC_OPEN.to_le_bytes());
    // Root directory entry at [16..32]: name_off=0, ident=DIR_IDENT, entries_index=1, entries_count=0
    buf[16..20].copy_from_slice(&0u32.to_le_bytes());
    buf[20..24].copy_from_slice(&DIR_IDENT.to_le_bytes());
    buf[24..28].copy_from_slice(&1u32.to_le_bytes());
    buf[28..32].copy_from_slice(&0u32.to_le_bytes());

    let mut f = OpenOptions::new()
        .create_new(true)
        .write(true)
        .open(output_path)
        .map_err(|e| RpfErr::Failed(format!("Cannot create RPF file: {}", e)))?;
    f.write_all(&buf)
        .map_err(|e| RpfErr::Failed(format!("Write empty RPF failed: {}", e)))?;
    f.sync_all()
        .map_err(|e| RpfErr::Failed(format!("Sync empty RPF failed: {}", e)))?;

    invalidate_cache_for_path(Some(&output_path.to_string_lossy()));
    Ok(output_path.to_string_lossy().as_bytes().to_vec())
}

fn defragment_internal(archive_path: &Path, cancel: Option<&AtomicBool>) -> Result<Vec<u8>, RpfErr> {
    let (src_file, orig_len, parsed, enc_u32) = open_top_level_open_rpf(archive_path)?;
    let root = build_wdir_from_parsed(&parsed, 0)?;
    let (files_written, new_len, preserved_nested) =
        write_archive_from_wdir(archive_path, Some(src_file), root, enc_u32, true, cancel)?;

    let mut out = Vec::with_capacity(24);
    out.extend_from_slice(&orig_len.to_le_bytes());
    out.extend_from_slice(&new_len.to_le_bytes());
    out.extend_from_slice(&files_written.to_le_bytes());
    out.extend_from_slice(preserved_nested.join("\n").as_bytes());
    Ok(out)
}

pub(crate) fn mkdir_internal(archive_path: &Path, folder_sel: Option<&str>, new_name: &str) -> Result<Vec<u8>, RpfErr> {
    validate_entry_name(new_name)?;
    let trimmed_name = new_name.trim().to_string();
    let segs = split_selector_segments_raw(archive_path, folder_sel);
    mutate_archive_at_path(archive_path, &segs, false, None, |root, leaf_segs| {
        let seg_refs: Vec<&str> = leaf_segs.iter().map(|s| s.as_str()).collect();
        let dir = find_dir_mut(root, &seg_refs)
            .ok_or_else(|| RpfErr::NotFound("Target RPF folder not found.".to_string()))?;
        if dir.dirs.iter().any(|d| d.name.eq_ignore_ascii_case(&trimmed_name))
            || dir.files.iter().any(|f| f.name.eq_ignore_ascii_case(&trimmed_name))
        {
            return Err(RpfErr::Failed(format!(
                "Entry '{}' already exists.",
                trimmed_name
            )));
        }
        dir.dirs.push(WDir {
            name: trimmed_name.clone(),
            dirs: Vec::new(),
            files: Vec::new(),
        });
        Ok(())
    })?;
    Ok(trimmed_name.into_bytes())
}

fn rename_internal(archive_path: &Path, entry_sel: &str, new_name: &str) -> Result<Vec<u8>, RpfErr> {
    validate_entry_name(new_name)?;
    let trimmed_new = new_name.trim().to_string();
    let segs = split_selector_segments_raw(archive_path, Some(entry_sel));
    if segs.is_empty() {
        return Err(RpfErr::Usage("Cannot rename archive root.".to_string()));
    }
    mutate_archive_at_path(archive_path, &segs, true, None, |root, leaf_segs| {
        let (target_name, parent_segs) = leaf_segs
            .split_last()
            .ok_or_else(|| RpfErr::Usage("Cannot rename archive root.".to_string()))?;
        let parent_refs: Vec<&str> = parent_segs.iter().map(|s| s.as_str()).collect();
        let parent = find_dir_mut(root, &parent_refs)
            .ok_or_else(|| RpfErr::NotFound("Parent folder not found.".to_string()))?;

        let dup_other_dir = parent
            .dirs
            .iter()
            .any(|d| !d.name.eq_ignore_ascii_case(target_name) && d.name.eq_ignore_ascii_case(&trimmed_new));
        let dup_other_file = parent
            .files
            .iter()
            .any(|f| !f.name.eq_ignore_ascii_case(target_name) && f.name.eq_ignore_ascii_case(&trimmed_new));
        if dup_other_dir || dup_other_file {
            return Err(RpfErr::Failed(format!(
                "An entry named '{}' already exists.",
                trimmed_new
            )));
        }

        if let Some(d) = parent.dirs.iter_mut().find(|d| d.name.eq_ignore_ascii_case(target_name)) {
            d.name = trimmed_new.clone();
        } else if let Some(f) = parent.files.iter_mut().find(|f| f.name.eq_ignore_ascii_case(target_name)) {
            let is_ng_enc = matches!(f.spec, FileSpec::Binary { is_encrypted: true, .. })
                || f.name.to_ascii_lowercase().ends_with(".ysc");
            if is_ng_enc {
                return Err(RpfErr::Fallback(
                    "Renaming an encrypted RPF entry delegates to CLI.".to_string(),
                ));
            }
            f.name = trimmed_new.clone();
        } else {
            return Err(RpfErr::NotFound("Target RPF entry not found.".to_string()));
        }
        Ok(())
    })?;
    Ok(trimmed_new.into_bytes())
}

fn delete_internal(
    archive_path: &Path,
    entries_nl: &str,
    cancel: Option<&AtomicBool>,
) -> Result<Vec<u8>, RpfErr> {
    let mut parsed_items: Vec<(Vec<String>, Vec<String>)> = Vec::new();
    for raw_line in entries_nl.lines() {
        if cancel.is_some_and(|flag| flag.load(Ordering::Relaxed)) {
            return Err(RpfErr::Cancelled);
        }
        let line = raw_line.trim();
        if line.is_empty() {
            continue;
        }
        let segs = split_selector_segments_raw(archive_path, Some(line));
        if segs.is_empty() {
            continue;
        }
        parsed_items.push(split_all_container_rpf_prefix(&segs, true));
    }
    if parsed_items.is_empty() {
        return Err(RpfErr::NotFound("No matching entries found to delete.".to_string()));
    }

    let first_prefix = parsed_items[0].0.clone();
    let same_container = parsed_items.iter().all(|(prefix, _)| {
        prefix.len() == first_prefix.len()
            && prefix.iter().zip(first_prefix.iter()).all(|(a, b)| a.eq_ignore_ascii_case(b))
    });
    if !same_container {
        return Err(RpfErr::Fallback(
            "Multi-container nested delete delegates to CLI.".to_string(),
        ));
    }

    let mut selector_parts = first_prefix;
    selector_parts.push(String::new());
    let mut deleted = 0u32;
    let leaf_targets: Vec<Vec<String>> = parsed_items.into_iter().map(|(_, l)| l).collect();

    mutate_archive_at_path(archive_path, &selector_parts, true, cancel, |root, _| {
        // A selection from one folder needs just one pass over its child entries.
        if let Some((_, parent_segments)) = leaf_targets[0].split_last() {
            if leaf_targets.iter().all(|target| {
                target.split_last().is_some_and(|(_, parent)| parent == parent_segments)
            }) {
                let targets: HashSet<_> = leaf_targets.iter()
                    .filter_map(|target| target.last().map(|name| name.to_ascii_lowercase()))
                    .collect();
                let parent_refs: Vec<_> = parent_segments.iter().map(String::as_str).collect();
                if let Some(parent) = find_dir_mut(root, &parent_refs) {
                    let before = parent.dirs.len() + parent.files.len();
                    parent.dirs.retain(|d| !targets.contains(&d.name.to_ascii_lowercase()));
                    parent.files.retain(|f| !targets.contains(&f.name.to_ascii_lowercase()));
                    deleted = (before - parent.dirs.len() - parent.files.len()) as u32;
                }
                return if deleted > 0 { Ok(()) } else {
                    Err(RpfErr::NotFound("No matching entries found to delete.".to_string()))
                };
            }
        }

        for segs in &leaf_targets {
            if cancel.is_some_and(|flag| flag.load(Ordering::Relaxed)) {
                return Err(RpfErr::Cancelled);
            }
            if let Some((target_name, parent_segs)) = segs.split_last() {
                let parent_refs: Vec<&str> = parent_segs.iter().map(|s| s.as_str()).collect();
                if let Some(parent) = find_dir_mut(root, &parent_refs) {
                    let before_d = parent.dirs.len();
                    parent.dirs.retain(|d| !d.name.eq_ignore_ascii_case(target_name));
                    deleted += (before_d - parent.dirs.len()) as u32;
                    let before_f = parent.files.len();
                    parent.files.retain(|f| !f.name.eq_ignore_ascii_case(target_name));
                    deleted += (before_f - parent.files.len()) as u32;
                }
            }
        }
        if deleted == 0 {
            return Err(RpfErr::NotFound("No matching entries found to delete.".to_string()));
        }
        Ok(())
    })?;

    Ok(deleted.to_le_bytes().to_vec())
}

// The caller passes a staged archive and commits it after reopening the result.
fn recover_internal(archive_path: &Path, cancel: Option<&AtomicBool>) -> Result<Vec<u8>, RpfErr> {
    let mut file = File::open(archive_path)
        .map_err(|e| RpfErr::Failed(format!("Cannot open the staged archive: {e}")))?;
    let length = file.metadata()
        .map_err(|e| RpfErr::Failed(format!("Cannot stat the staged archive: {e}")))?.len();
    let name = archive_path.file_name().and_then(|name| name.to_str()).unwrap_or("archive.rpf");
    let keys = crate::crypto::get_keys();
    let parsed = parse_rpf_for_recovery(&mut file, length, name, keys.as_ref())?;
    let has_footer = parsed.version == ONYX_MAGIC;
    let removed = parsed.protection_entries_removed;
    if cancel.is_some_and(|flag| flag.load(Ordering::Relaxed)) {
        return Err(RpfErr::Cancelled);
    }

    if removed > 0 {
        let encryption = ensure_open_or_none(parsed.encryption)?;
        let root = build_wdir_from_parsed(&parsed, 0)?;
        write_archive_from_wdir(archive_path, Some(file), root, encryption, false, cancel)?;
    } else if has_footer {
        drop(file);
        // Keep the original file length, payload offsets and NG key selector.
        let mut header = [0u8; 16];
        header[0..4].copy_from_slice(&RPF7_MAGIC.to_le_bytes());
        header[4..8].copy_from_slice(&parsed.entry_count.to_le_bytes());
        header[8..12].copy_from_slice(&parsed.names_len.to_le_bytes());
        header[12..16].copy_from_slice(&parsed.encryption_flag.to_le_bytes());
        let mut output = OpenOptions::new().write(true).open(archive_path)
            .map_err(|e| RpfErr::Failed(format!("Cannot open the staged archive for recovery: {e}")))?;
        output.write_all(&header)
            .map_err(|e| RpfErr::Failed(format!("Cannot restore the archive header: {e}")))?;
        invalidate_cache_for_path(Some(&archive_path.to_string_lossy()));
    }
    Ok((removed + u32::from(has_footer)).to_le_bytes().to_vec())
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_recover(
    archive_utf16: *const u16,
    cancel_flag: *const AtomicBool,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let Some(archive) = utf16_ptr_to_string(archive_utf16) else { return STATUS_USAGE; };
    let cancel = cancel_flag.as_ref();
    emit_result(recover_internal(Path::new(&archive), cancel), out_ptr, out_len)
}

fn collect_import_sources(sources_nl: &str, plans: &mut Vec<(Vec<String>, PathBuf)>) -> Result<(), RpfErr> {
    for raw_line in sources_nl.lines() {
        let trimmed = raw_line.trim();
        if trimmed.is_empty() {
            continue;
        }
        let src = PathBuf::from(trimmed);
        if src.is_file() {
            plans.push((Vec::new(), src));
        } else if src.is_dir() {
            let root_name = src
                .file_name()
                .and_then(|s| s.to_str())
                .ok_or_else(|| RpfErr::Failed("Invalid source folder name.".to_string()))?
                .to_string();
            let mut stack = vec![(vec![root_name], src)];
            while let Some((rel_dirs, cur_dir)) = stack.pop() {
                let rd = fs::read_dir(&cur_dir)
                    .map_err(|e| RpfErr::Failed(format!("Read dir failed {}: {}", cur_dir.display(), e)))?;
                for entry in rd.flatten() {
                    let p = entry.path();
                    if let Ok(ft) = entry.file_type() {
                        if ft.is_dir() {
                            if let Some(n) = p.file_name().and_then(|s| s.to_str()) {
                                let mut next = rel_dirs.clone();
                                next.push(n.to_string());
                                stack.push((next, p));
                            }
                        } else if ft.is_file() {
                            plans.push((rel_dirs.clone(), p));
                        }
                    }
                }
            }
        } else {
            return Err(RpfErr::NotFound(format!(
                "Source file or directory not found: {}",
                src.display()
            )));
        }
    }
    Ok(())
}

pub(crate) fn import_internal(
    archive_path: &Path,
    folder_sel: Option<&str>,
    sources_nl: &str,
    conflict_mode: u8, // 0=replace, 1=skip, 2=error
    cancel: Option<&AtomicBool>,
) -> Result<Vec<u8>, RpfErr> {
    let base_segs = split_selector_segments_raw(archive_path, folder_sel);
    let mut plans = Vec::new();
    collect_import_sources(sources_nl, &mut plans)?;
    if plans.is_empty() {
        return Err(RpfErr::NotFound("No source files to import.".to_string()));
    }

    let mut prepared_plans: Vec<(Vec<String>, String, FileSpec, PayloadSource, u64)> =
        Vec::with_capacity(plans.len());
    for (rel_dirs, src_path) in plans {
        if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
            return Err(RpfErr::Cancelled);
        }
        let file_name = src_path
            .file_name()
            .and_then(|s| s.to_str())
            .ok_or_else(|| RpfErr::Usage("Source file has invalid UTF-8 name.".to_string()))?
            .to_string();
        validate_entry_name(&file_name)?;
        let (spec, payload, payload_bytes) = prepare_external_file(&src_path)?;
        prepared_plans.push((rel_dirs, file_name, spec, payload, payload_bytes));
    }

    let mut imported_count = 0u32;
    let mut skipped_count = 0u32;
    let mut imported_bytes = 0u64;

    mutate_archive_at_path(archive_path, &base_segs, false, cancel, |root, leaf_base| {
        let base_refs: Vec<&str> = leaf_base.iter().map(|s| s.as_str()).collect();
        if find_dir_mut(root, &base_refs).is_none() {
            return Err(RpfErr::NotFound("Target RPF folder not found.".to_string()));
        }

        for (rel_dirs, file_name, spec, payload, payload_bytes) in &prepared_plans {
            if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
                return Err(RpfErr::Cancelled);
            }
            let mut full_dirs = leaf_base.to_vec();
            full_dirs.extend(rel_dirs.iter().cloned());
            let dest_dir = ensure_dir_path_mut(root, &full_dirs)?;
            let existing_idx = dest_dir
                .files
                .iter()
                .position(|f| f.name.eq_ignore_ascii_case(file_name));

            if existing_idx.is_some() {
                match conflict_mode {
                    1 => {
                        skipped_count += 1;
                        continue;
                    }
                    2 => {
                        return Err(RpfErr::Failed(format!(
                            "Destination already contains: {}",
                            file_name
                        )));
                    }
                    _ => {}
                }
            }

            let new_file = WFile {
                name: file_name.clone(),
                spec: spec.clone(),
                payload: payload.clone(),
            };
            if let Some(idx) = existing_idx {
                dest_dir.files[idx] = new_file;
            } else {
                dest_dir.files.push(new_file);
            }
            imported_count += 1;
            imported_bytes += *payload_bytes;
        }
        Ok(())
    })?;

    let mut out = Vec::with_capacity(16);
    out.extend_from_slice(&imported_count.to_le_bytes());
    out.extend_from_slice(&skipped_count.to_le_bytes());
    out.extend_from_slice(&imported_bytes.to_le_bytes());
    Ok(out)
}

fn replace_internal(
    archive_path: &Path,
    entry_sel: &str,
    source_path: &Path,
    cancel: Option<&AtomicBool>,
) -> Result<Vec<u8>, RpfErr> {
    if !source_path.is_file() {
        return Err(RpfErr::NotFound(format!(
            "Replacement file not found: {}",
            source_path.display()
        )));
    }
    let segs = split_selector_segments_raw(archive_path, Some(entry_sel));
    if segs.is_empty() {
        return Err(RpfErr::Usage("Cannot replace archive root.".to_string()));
    }
    let target_file_name = segs.last().unwrap().clone();
    let (spec, payload, payload_bytes) =
        prepare_external_file_with_name(source_path, &target_file_name)?;
    let mut final_name = target_file_name;

    mutate_archive_at_path(archive_path, &segs, true, cancel, |root, leaf_segs| {
        let (target_name, parent_segs) = leaf_segs
            .split_last()
            .ok_or_else(|| RpfErr::Usage("Cannot replace archive root.".to_string()))?;
        let parent_refs: Vec<&str> = parent_segs.iter().map(|s| s.as_str()).collect();
        let parent = find_dir_mut(root, &parent_refs)
            .ok_or_else(|| RpfErr::NotFound("Parent folder not found.".to_string()))?;
        let file = parent
            .files
            .iter_mut()
            .find(|f| f.name.eq_ignore_ascii_case(target_name))
            .ok_or_else(|| RpfErr::NotFound("Target RPF file not found.".to_string()))?;
        file.spec = spec.clone();
        file.payload = payload.clone();
        final_name = file.name.clone();
        Ok(())
    })?;

    let mut out = Vec::with_capacity(8 + final_name.len());
    out.extend_from_slice(&payload_bytes.to_le_bytes());
    out.extend_from_slice(final_name.as_bytes());
    Ok(out)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_create(output_utf16: *const u16) -> i32 {
    let Some(path) = utf16_ptr_to_string(output_utf16) else {
        return STATUS_USAGE;
    };
    match create_internal(Path::new(&path)) {
        Ok(_) => STATUS_OK,
        Err(e) => e.status(),
    }
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_defragment(
    archive_utf16: *const u16,
    cancel_flag: *const AtomicBool,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let Some(archive) = utf16_ptr_to_string(archive_utf16) else {
        return STATUS_USAGE;
    };
    let cancel = if cancel_flag.is_null() { None } else { Some(&*cancel_flag) };
    emit_result(defragment_internal(Path::new(&archive), cancel), out_ptr, out_len)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_mkdir(
    archive_utf16: *const u16,
    folder_utf16: *const u16,
    name_utf16: *const u16,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let (Some(archive), Some(name)) = (utf16_ptr_to_string(archive_utf16), utf16_ptr_to_string(name_utf16)) else {
        return STATUS_USAGE;
    };
    let folder = utf16_ptr_to_string(folder_utf16);
    emit_result(mkdir_internal(Path::new(&archive), folder.as_deref(), &name), out_ptr, out_len)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_rename(
    archive_utf16: *const u16,
    entry_utf16: *const u16,
    new_name_utf16: *const u16,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let (Some(archive), Some(entry), Some(new_name)) = (
        utf16_ptr_to_string(archive_utf16),
        utf16_ptr_to_string(entry_utf16),
        utf16_ptr_to_string(new_name_utf16),
    ) else {
        return STATUS_USAGE;
    };
    emit_result(rename_internal(Path::new(&archive), &entry, &new_name), out_ptr, out_len)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_delete(
    archive_utf16: *const u16,
    entries_nl_utf16: *const u16,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    rpf_native_rpf_delete_cancellable(archive_utf16, entries_nl_utf16, std::ptr::null(), out_ptr, out_len)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_delete_cancellable(
    archive_utf16: *const u16,
    entries_nl_utf16: *const u16,
    cancel_flag: *const AtomicBool,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let (Some(archive), Some(entries_nl)) = (utf16_ptr_to_string(archive_utf16), utf16_ptr_to_string(entries_nl_utf16)) else {
        return STATUS_USAGE;
    };
    let cancel = cancel_flag.as_ref();
    emit_result(delete_internal(Path::new(&archive), &entries_nl, cancel), out_ptr, out_len)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_import(
    archive_utf16: *const u16,
    folder_utf16: *const u16,
    sources_nl_utf16: *const u16,
    conflict_mode: u8,
    cancel_flag: *const AtomicBool,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let (Some(archive), Some(sources_nl)) = (utf16_ptr_to_string(archive_utf16), utf16_ptr_to_string(sources_nl_utf16)) else {
        return STATUS_USAGE;
    };
    let folder = utf16_ptr_to_string(folder_utf16);
    let cancel = if cancel_flag.is_null() { None } else { Some(&*cancel_flag) };
    emit_result(
        import_internal(Path::new(&archive), folder.as_deref(), &sources_nl, conflict_mode, cancel),
        out_ptr,
        out_len,
    )
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_replace(
    archive_utf16: *const u16,
    entry_utf16: *const u16,
    source_utf16: *const u16,
    cancel_flag: *const AtomicBool,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let (Some(archive), Some(entry), Some(source)) = (
        utf16_ptr_to_string(archive_utf16),
        utf16_ptr_to_string(entry_utf16),
        utf16_ptr_to_string(source_utf16),
    ) else {
        return STATUS_USAGE;
    };
    let cancel = if cancel_flag.is_null() { None } else { Some(&*cancel_flag) };
    emit_result(
        replace_internal(Path::new(&archive), &entry, Path::new(&source), cancel),
        out_ptr,
        out_len,
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::rpf7::parse_rpf_header;

    #[test]
    fn restores_onyx_footer_without_moving_data() {
        let dir = std::env::temp_dir().join(format!("rpf_recover_header_{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let archive = dir.join("protected.rpf");
        create_internal(&archive).unwrap();
        let mut original = fs::read(&archive).unwrap();
        let mut footer = original[4..16].to_vec();
        footer.extend_from_slice(&ONYX_MAGIC.to_le_bytes());
        original.extend_from_slice(&footer);
        let mut protected = original.clone();
        protected[..4].copy_from_slice(&ONYX_MAGIC.to_le_bytes());
        protected[4..16].fill(0xff);
        fs::write(&archive, protected).unwrap();

        let mut protected_file = File::open(&archive).unwrap();
        let length = protected_file.metadata().unwrap().len();
        let parsed = parse_rpf_header(&mut protected_file, length, 0, "protected.rpf",
            "protected.rpf", length, None).unwrap();
        assert_eq!(parsed.version, ONYX_MAGIC);
        drop(protected_file);

        assert_eq!(recover_internal(&archive, None).unwrap(), 1u32.to_le_bytes());
        assert_eq!(fs::read(&archive).unwrap(), original);
        assert_eq!(recover_internal(&archive, None).unwrap(), [0; 4]);
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn removes_known_protection_records_without_touching_other_payloads() {
        let dir = std::env::temp_dir().join(format!("rpf_recover_records_{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let archive = dir.join("protected.rpf");
        let root = WDir {
            name: String::new(),
            dirs: vec![WDir {
                name: ")-GK/C".to_string(),
                dirs: vec![],
                files: vec![],
            }],
            files: ["mirz><;;", "mirz.meta", "keep.txt"].into_iter().map(|name| WFile {
                name: name.to_string(),
                spec: FileSpec::Binary { uncompressed_size: 4, file_size: 0, is_encrypted: false },
                payload: PayloadSource::MemoryBytes(b"data".to_vec()),
            }).collect(),
        };
        write_archive_from_wdir(&archive, None, root, ENC_OPEN, false, None).unwrap();
        assert_eq!(recover_internal(&archive, None).unwrap(), 3u32.to_le_bytes());
        let (mut file, _, parsed, _) = open_top_level_open_rpf(&archive).unwrap();
        assert_eq!(parsed.entry_count, 2);
        let EntryKind::Binary { name, bin, .. } = &parsed.entries[1] else { panic!("missing file"); };
        assert_eq!(name, "keep.txt");
        let mut data = [0; 4];
        file.seek(SeekFrom::Start(u64::from(bin.file_offset) * SECTOR_SIZE)).unwrap();
        file.read_exact(&mut data).unwrap();
        assert_eq!(&data, b"data");
        drop(file);
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn archive_recovery_rejects_cyclic_tables_without_writing() {
        let dir = std::env::temp_dir().join(format!("rpf_recover_cycle_{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let archive = dir.join("cyclic.rpf");
        create_internal(&archive).unwrap();
        let mut fixture = fs::read(&archive).unwrap();
        fixture[24..28].copy_from_slice(&0u32.to_le_bytes());
        fixture[28..32].copy_from_slice(&1u32.to_le_bytes());
        fs::write(&archive, &fixture).unwrap();

        assert!(recover_internal(&archive, None).is_err());
        assert_eq!(fs::read(&archive).unwrap(), fixture);
        fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn rpf7_write_full_roundtrip() {
        let dir = std::env::temp_dir().join(format!("rpf_native_write_test_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        let archive = dir.join("pack.rpf");
        create_internal(&archive).unwrap();

        mkdir_internal(&archive, None, "models").unwrap();

        let xml_path = dir.join("test.xml");
        fs::write(&xml_path, b"<Meta><Value>HelloRPF</Value></Meta>").unwrap();

        // Synthetic RSC7 file
        let ydd_path = dir.join("prop_test.ydd");
        let mut rsc = vec![0u8; 64];
        rsc[0..4].copy_from_slice(&RSC7_MAGIC.to_le_bytes());
        rsc[4..8].copy_from_slice(&165u32.to_le_bytes());
        rsc[8..12].copy_from_slice(&((1u32 << 28) | (1u32 << 17)).to_le_bytes());
        rsc[12..16].copy_from_slice(&(0u32).to_le_bytes());
        fs::write(&ydd_path, &rsc).unwrap();

        let sources = format!("{}\n{}", xml_path.display(), ydd_path.display());
        import_internal(&archive, Some("models"), &sources, 0, None).unwrap();

        rename_internal(&archive, "models\\test.xml", "renamed.xml").unwrap();
        delete_internal(&archive, "models\\prop_test.ydd", None).unwrap();
        defragment_internal(&archive, None).unwrap();

        let mut f = File::open(&archive).unwrap();
        let len = f.metadata().unwrap().len();
        let parsed = parse_rpf_header(&mut f, len, 0, "pack.rpf", "pack.rpf", len, None).unwrap();
        assert_eq!(parsed.total_folder_count, 2); // root + models
        assert_eq!(parsed.total_file_count, 1);   // renamed.xml

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn bulk_delete_keeps_unselected_files_and_honors_cancellation() {
        let dir = std::env::temp_dir().join(format!("rpf_bulk_delete_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let files = dir.join("batch");
        fs::create_dir_all(&files).unwrap();
        let archive = dir.join("bulk.rpf");
        create_internal(&archive).unwrap();
        let mut selectors = Vec::new();
        for index in 0..1200 {
            let name = format!("remove_{index:04}.txt");
            fs::write(files.join(&name), b"remove").unwrap();
            selectors.push(format!("batch\\{}", name.to_ascii_uppercase()));
        }
        fs::write(files.join("keep.txt"), b"preserve").unwrap();
        import_internal(&archive, None, &files.to_string_lossy(), 0, None).unwrap();

        let arguments = selectors.join("\n");
        let before = fs::read(&archive).unwrap();
        let cancelled = AtomicBool::new(true);
        assert!(matches!(delete_internal(&archive, &arguments, Some(&cancelled)), Err(RpfErr::Cancelled)));
        assert_eq!(fs::read(&archive).unwrap(), before);

        let deleted = delete_internal(&archive, &arguments, None).unwrap();
        assert_eq!(u32::from_le_bytes(deleted.try_into().unwrap()), 1200);
        let mut file = File::open(&archive).unwrap();
        let len = file.metadata().unwrap().len();
        let parsed = parse_rpf_header(&mut file, len, 0, "bulk.rpf", "bulk.rpf", len, None).unwrap();
        assert_eq!(parsed.total_file_count, 1);
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn rpf7_write_nested_and_replace_roundtrip() {
        let dir = std::env::temp_dir().join(format!("rpf_native_nested_test_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        let outer = dir.join("outer.rpf");
        let inner = dir.join("inner.rpf");
        create_internal(&outer).unwrap();
        create_internal(&inner).unwrap();
        mkdir_internal(&outer, None, "x64").unwrap();
        import_internal(&outer, Some("x64"), &inner.to_string_lossy(), 0, None).unwrap();

        // Nested mkdir, import, replace, rename, delete inside outer.rpf\x64\inner.rpf
        mkdir_internal(&outer, Some("x64\\inner.rpf"), "textures").unwrap();

        let file_a = dir.join("skin.xml");
        fs::write(&file_a, b"<Skin>v1</Skin>").unwrap();
        let file_b = dir.join("skin_new.xml");
        fs::write(&file_b, b"<Skin>v2_updated_payload</Skin>").unwrap();

        import_internal(&outer, Some("x64\\inner.rpf\\textures"), &file_a.to_string_lossy(), 0, None).unwrap();
        replace_internal(&outer, "x64\\inner.rpf\\textures\\skin.xml", &file_b, None).unwrap();
        rename_internal(&outer, "x64\\inner.rpf\\textures\\skin.xml", "skin_v2.xml").unwrap();

        // Add another file and delete it to verify multi-edit nested chain
        import_internal(&outer, Some("x64\\inner.rpf\\textures"), &file_a.to_string_lossy(), 0, None).unwrap();
        delete_internal(&outer, "x64\\inner.rpf\\textures\\skin.xml", None).unwrap();

        // Verify outer and nested header integrity
        let mut f = File::open(&outer).unwrap();
        let len = f.metadata().unwrap().len();
        let parsed_outer = parse_rpf_header(&mut f, len, 0, "outer.rpf", "outer.rpf", len, None).unwrap();
        assert_eq!(parsed_outer.total_file_count, 1);

        let nested_entry = parsed_outer.entries.iter().find_map(|e| match e {
            EntryKind::Binary { name, bin, .. } if name == "inner.rpf" => Some(bin),
            _ => None,
        }).unwrap();
        let n_start = (nested_entry.file_offset as u64) * SECTOR_SIZE;
        let n_len = nested_entry.get_file_size();
        let parsed_inner = parse_rpf_header(&mut f, n_start + n_len, n_start, "inner.rpf", "inner.rpf", n_len, None).unwrap();
        assert_eq!(parsed_inner.total_folder_count, 2); // root + textures
        assert_eq!(parsed_inner.total_file_count, 1);   // skin_v2.xml

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn rpf7_write_ng_outer_and_ng_nested_edits_roundtrip() {
        use crate::archivefix::fix_archive_full;
        let candidates = [
            PathBuf::from(r"D:\Files\ArchiveFix"),
            PathBuf::from(r"..\..\PortableAssets\gta-v-archive-fix-main\Cryptokeys"),
            PathBuf::from(r"CODEWALKER-main\PortableAssets\gta-v-archive-fix-main\Cryptokeys"),
        ];
        let Some(data_dir) = candidates.into_iter().find(|p| {
            p.join("gtav_ng_encrypt_luts.dat").exists()
                && p.join("gtav_ng_decrypt_tables.dat").exists()
                && p.join("gtav_ng_key.dat").exists()
                && p.join("gtav_aes_key.dat").exists()
                && p.join("gtav_hash_lut.dat").exists()
        }) else {
            return;
        };

        let aes = fs::read(data_dir.join("gtav_aes_key.dat")).unwrap();
        let ng_keys = fs::read(data_dir.join("gtav_ng_key.dat")).unwrap();
        let ng_tables = fs::read(data_dir.join("gtav_ng_decrypt_tables.dat")).unwrap();
        let hash_lut = fs::read(data_dir.join("gtav_hash_lut.dat")).unwrap();
        crate::crypto::set_keys(&aes, &ng_keys, &ng_tables, &hash_lut).unwrap();

        let dir = std::env::temp_dir().join(format!("rpf_ng_write_test_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        let outer = dir.join("dlc.rpf");
        let inner = dir.join("nightzmodz.rpf");
        create_internal(&outer).unwrap();
        create_internal(&inner).unwrap();
        mkdir_internal(&outer, None, "x64").unwrap();
        import_internal(&outer, Some("x64"), &inner.to_string_lossy(), 0, None).unwrap();
        fix_archive_full(&outer, &data_dir).unwrap();

        // Now BOTH outer and inner are NG encrypted. Perform full mutations on both!
        mkdir_internal(&outer, Some("dlc.rpf\\x64\\nightzmodz.rpf"), "clothes").unwrap();
        let f1 = dir.join("alpha.xml");
        let f2 = dir.join("beta.xml");
        fs::write(&f1, b"<A>1</A>").unwrap();
        fs::write(&f2, b"<B>2222</B>").unwrap();
        import_internal(
            &outer,
            Some("dlc.rpf\\x64\\nightzmodz.rpf\\clothes"),
            &f1.to_string_lossy(),
            0,
            None,
        )
        .unwrap();
        rename_internal(&outer, "dlc.rpf\\x64\\nightzmodz.rpf\\clothes\\alpha.xml", "alpha_ng.xml").unwrap();
        replace_internal(
            &outer,
            "dlc.rpf\\x64\\nightzmodz.rpf\\clothes\\alpha_ng.xml",
            &f2,
            None,
        )
        .unwrap();
        defragment_internal(&outer, None).unwrap();
        delete_internal(&outer, "dlc.rpf\\x64\\nightzmodz.rpf\\clothes\\alpha_ng.xml", None).unwrap();

        let mut f = File::open(&outer).unwrap();
        let len = f.metadata().unwrap().len();
        let parsed = parse_rpf_header(&mut f, len, 0, "dlc.rpf", "dlc.rpf", len, None).unwrap();
        assert_eq!(parsed.total_file_count, 1);

        let _ = fs::remove_dir_all(&dir);
    }
}
