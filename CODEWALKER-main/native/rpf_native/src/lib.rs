#![allow(non_snake_case, non_camel_case_types)]

pub mod archivefix;
pub mod binsearch;
mod crypto;
mod inflate;
pub mod meshproc;
pub mod rpf7;
pub mod rpf7_write;
pub mod texdec;
pub mod texenc;

pub(crate) fn gentle_worker_count(max_cap: usize) -> usize {
    let cores = std::thread::available_parallelism()
        .map(|n| n.get())
        .unwrap_or(4);
    (cores / 2).clamp(2, max_cap.max(2))
}

use std::collections::VecDeque;
use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Condvar, Mutex};
use std::time::Instant;

const INVALID_HANDLE_VALUE: isize = -1;
const FILE_ATTRIBUTE_DIRECTORY: u32 = 0x10;
const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;
const FIND_EX_INFO_BASIC: i32 = 1;
const FIND_EX_SEARCH_NAME_MATCH: i32 = 0;
const FIND_FIRST_EX_LARGE_FETCH: u32 = 2;

#[repr(C)]
#[derive(Copy, Clone)]
struct FileTime {
    dwLowDateTime: u32,
    dwHighDateTime: u32,
}

#[repr(C)]
struct Win32FindDataW {
    dwFileAttributes: u32,
    ftCreationTime: FileTime,
    ftLastAccessTime: FileTime,
    ftLastWriteTime: FileTime,
    nFileSizeHigh: u32,
    nFileSizeLow: u32,
    dwReserved0: u32,
    dwReserved1: u32,
    cFileName: [u16; 260],
    cAlternateFileName: [u16; 14],
}

const _: () = assert!(std::mem::size_of::<Win32FindDataW>() == 592);

#[link(name = "kernel32")]
extern "system" {
    fn FindFirstFileExW(
        lpFileName: *const u16,
        fInfoLevelId: i32,
        lpFindFileData: *mut Win32FindDataW,
        fSearchOp: i32,
        lpSearchFilter: *const c_void,
        dwAdditionalFlags: u32,
    ) -> isize;
    fn FindNextFileW(hFindFile: isize, lpFindFileData: *mut Win32FindDataW) -> i32;
    fn FindClose(hFindFile: isize) -> i32;
}

unsafe fn utf16_ptr_to_slice<'a>(ptr: *const u16) -> &'a [u16] {
    if ptr.is_null() {
        return &[];
    }
    let mut len = 0usize;
    while *ptr.add(len) != 0 {
        len += 1;
    }
    std::slice::from_raw_parts(ptr, len)
}

fn c_file_name_slice(data: &Win32FindDataW) -> &[u16] {
    let mut len = 0usize;
    while len < data.cFileName.len() && data.cFileName[len] != 0 {
        len += 1;
    }
    &data.cFileName[..len]
}

fn is_dot_or_dotdot(name: &[u16]) -> bool {
    (name.len() == 1 && name[0] == b'.' as u16)
        || (name.len() == 2 && name[0] == b'.' as u16 && name[1] == b'.' as u16)
}

fn trim_trailing_seps(path: &[u16]) -> &[u16] {
    let mut end = path.len();
    while end > 0 && (path[end - 1] == b'\\' as u16 || path[end - 1] == b'/' as u16) {
        if end == 3 && path[1] == b':' as u16 {
            break;
        }
        end -= 1;
    }
    &path[..end]
}

fn build_search_pattern(dir: &[u16], out: &mut Vec<u16>) {
    out.clear();
    let trimmed = trim_trailing_seps(dir);
    let already_extended = trimmed.len() >= 4
        && trimmed[0] == b'\\' as u16
        && trimmed[1] == b'\\' as u16
        && trimmed[2] == b'?' as u16
        && trimmed[3] == b'\\' as u16;
    let is_unc = trimmed.len() >= 2 && trimmed[0] == b'\\' as u16 && trimmed[1] == b'\\' as u16;
    if !already_extended && trimmed.len() >= 240 {
        if is_unc {
            out.extend_from_slice(&[b'\\' as u16, b'\\' as u16, b'?' as u16, b'\\' as u16, b'U' as u16, b'N' as u16, b'C' as u16, b'\\' as u16]);
            out.extend_from_slice(&trimmed[2..]);
        } else {
            out.extend_from_slice(&[b'\\' as u16, b'\\' as u16, b'?' as u16, b'\\' as u16]);
            out.extend_from_slice(trimmed);
        }
    } else {
        out.extend_from_slice(trimmed);
    }
    if !out.is_empty() && out[out.len() - 1] != b'\\' as u16 {
        out.push(b'\\' as u16);
    }
    out.push(b'*' as u16);
    out.push(0);
}

fn join_child_utf16(parent: &[u16], name: &[u16], out: &mut Vec<u16>) {
    out.clear();
    let trimmed = trim_trailing_seps(parent);
    out.extend_from_slice(trimmed);
    if !out.is_empty() && out[out.len() - 1] != b'\\' as u16 {
        out.push(b'\\' as u16);
    }
    out.extend_from_slice(name);
}

fn find_first_fast(pattern: &[u16], data: &mut Win32FindDataW) -> isize {
    let mut handle = unsafe {
        FindFirstFileExW(
            pattern.as_ptr(),
            FIND_EX_INFO_BASIC,
            data as *mut Win32FindDataW,
            FIND_EX_SEARCH_NAME_MATCH,
            std::ptr::null(),
            FIND_FIRST_EX_LARGE_FETCH,
        )
    };
    if handle == INVALID_HANDLE_VALUE {
        handle = unsafe {
            FindFirstFileExW(
                pattern.as_ptr(),
                FIND_EX_INFO_BASIC,
                data as *mut Win32FindDataW,
                FIND_EX_SEARCH_NAME_MATCH,
                std::ptr::null(),
                0,
            )
        };
    }
    handle
}

pub(crate) fn into_boxed_buffer(mut buf: Vec<u8>, out_ptr: *mut *mut u8, out_len: *mut usize) -> i32 {
    buf.shrink_to_fit();
    let mut boxed = buf.into_boxed_slice();
    let len = boxed.len();
    let ptr = boxed.as_mut_ptr();
    std::mem::forget(boxed);
    unsafe {
        if !out_ptr.is_null() {
            *out_ptr = ptr;
        }
        if !out_len.is_null() {
            *out_len = len;
        }
    }
    0
}

pub(crate) fn collect_physical_files(
    root_utf16: &[u16],
    recursive: bool,
    cancel: Option<&AtomicBool>,
) -> (Vec<String>, Vec<String>, bool) {
    let trimmed = trim_trailing_seps(root_utf16);
    if trimmed.is_empty() {
        return (Vec::new(), vec!["Empty root path.".to_string()], false);
    }

    let root_str = String::from_utf16_lossy(trimmed);
    let root_meta = match std::fs::metadata(&root_str) {
        Ok(m) => m,
        Err(e) => return (Vec::new(), vec![format!("{}: {}", root_str, e)], false),
    };
    if root_meta.is_file() {
        return (vec![root_str], Vec::new(), false);
    }
    if !root_meta.is_dir() {
        return (Vec::new(), vec![format!("Path not found: {}", root_str)], false);
    }

    let mut files = Vec::new();
    let mut errors = Vec::new();
    let mut pending: Vec<Vec<u16>> = vec![trimmed.to_vec()];
    let mut pattern_buf = Vec::<u16>::with_capacity(512);
    let mut child_buf = Vec::<u16>::with_capacity(512);
    let mut find_data: Win32FindDataW = unsafe { std::mem::zeroed() };

    while let Some(dir) = pending.pop() {
        if cancel.is_some_and(|f| f.load(Ordering::Relaxed)) {
            return (files, errors, true);
        }
        build_search_pattern(&dir, &mut pattern_buf);
        let handle = find_first_fast(&pattern_buf, &mut find_data);
        if handle == INVALID_HANDLE_VALUE {
            if errors.len() < 50 {
                errors.push(format!("{}: cannot open directory", String::from_utf16_lossy(&dir)));
            }
            continue;
        }

        loop {
            if cancel.is_some_and(|f| f.load(Ordering::Relaxed)) {
                unsafe { FindClose(handle) };
                return (files, errors, true);
            }
            let name = c_file_name_slice(&find_data);
            if !is_dot_or_dotdot(name) {
                let attrs = find_data.dwFileAttributes;
                let is_dir = (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
                let is_reparse = (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
                join_child_utf16(&dir, name, &mut child_buf);
                if is_dir {
                    if recursive && !is_reparse {
                        pending.push(child_buf.clone());
                    }
                } else {
                    files.push(String::from_utf16_lossy(&child_buf));
                }
            }
            if unsafe { FindNextFileW(handle, &mut find_data as *mut Win32FindDataW) } == 0 {
                break;
            }
        }
        unsafe { FindClose(handle) };
    }

    (files, errors, false)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_free_buffer(ptr: *mut u8, len: usize) {
    if !ptr.is_null() && len > 0 {
        let slice_ptr = std::ptr::slice_from_raw_parts_mut(ptr, len);
        drop(Box::from_raw(slice_ptr));
    }
}

/// Binary layout returned via `out_ptr`/`out_len`:
///   u32 count
///   repeated `count` times:
///     u8  is_dir (1 for directory, 0 for file)
///     u64 size (file bytes, 0 for directory)
///     u32 name_utf8_len
///     [u8; name_utf8_len]
#[no_mangle]
pub unsafe extern "C" fn rpf_native_list_dir(
    path_utf16: *const u16,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    list_dir(path_utf16, out_ptr, out_len, false)
}

/// Same layout as `rpf_native_list_dir`, with a u64 UTC FILETIME after each size.
#[no_mangle]
pub unsafe extern "C" fn rpf_native_list_dir_with_timestamps(
    path_utf16: *const u16,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    list_dir(path_utf16, out_ptr, out_len, true)
}

unsafe fn list_dir(
    path_utf16: *const u16,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
    include_timestamps: bool,
) -> i32 {
    if path_utf16.is_null() || out_ptr.is_null() || out_len.is_null() {
        return 1;
    }
    *out_ptr = std::ptr::null_mut();
    *out_len = 0;

    let root = utf16_ptr_to_slice(path_utf16);
    if root.is_empty() {
        return 1;
    }

    let mut pattern = Vec::with_capacity(root.len() + 8);
    build_search_pattern(root, &mut pattern);

    let mut find_data: Win32FindDataW = std::mem::zeroed();
    let handle = find_first_fast(&pattern, &mut find_data);
    if handle == INVALID_HANDLE_VALUE {
        return 2;
    }

    let mut buf = Vec::with_capacity(4096);
    buf.extend_from_slice(&0u32.to_le_bytes());
    let mut count: u32 = 0;
    let mut name_utf8 = String::with_capacity(128);

    loop {
        let name_u16 = c_file_name_slice(&find_data);
        if !is_dot_or_dotdot(name_u16) {
            let is_dir = (find_data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
            let size = if is_dir {
                0u64
            } else {
                ((find_data.nFileSizeHigh as u64) << 32) | (find_data.nFileSizeLow as u64)
            };

            name_utf8.clear();
            for ch in std::char::decode_utf16(name_u16.iter().copied()) {
                match ch {
                    Ok(c) => name_utf8.push(c),
                    Err(_) => name_utf8.push('\u{FFFD}'),
                }
            }
            let bytes = name_utf8.as_bytes();
            let name_len = bytes.len() as u32;

            buf.push(if is_dir { 1 } else { 0 });
            buf.extend_from_slice(&size.to_le_bytes());
            if include_timestamps {
                let stamp = find_data.ftLastWriteTime;
                let file_time = (u64::from(stamp.dwHighDateTime) << 32) | u64::from(stamp.dwLowDateTime);
                buf.extend_from_slice(&file_time.to_le_bytes());
            }
            buf.extend_from_slice(&name_len.to_le_bytes());
            buf.extend_from_slice(bytes);
            count = count.saturating_add(1);
        }

        if FindNextFileW(handle, &mut find_data) == 0 {
            break;
        }
    }
    FindClose(handle);

    buf[0..4].copy_from_slice(&count.to_le_bytes());
    into_boxed_buffer(buf, out_ptr, out_len)
}

#[inline]
fn should_stop_measure(
    cancel_flag: Option<&AtomicBool>,
    max_entries: u64,
    total_entries: &AtomicU64,
    time_budget_ms: u64,
    start: Instant,
    truncated: &AtomicBool,
) -> bool {
    if let Some(flag) = cancel_flag {
        if flag.load(Ordering::Relaxed) {
            return true;
        }
    }
    if max_entries > 0 && total_entries.load(Ordering::Relaxed) >= max_entries {
        truncated.store(true, Ordering::Relaxed);
        return true;
    }
    if time_budget_ms > 0 && start.elapsed().as_millis() as u64 >= time_budget_ms {
        truncated.store(true, Ordering::Relaxed);
        return true;
    }
    false
}

fn scan_single_dir(
    dir: &[u16],
    skip_reparse: bool,
    child_dirs: &mut Vec<Vec<u16>>,
    pattern_buf: &mut Vec<u16>,
    find_data: &mut Win32FindDataW,
) -> (u64, u64, u64, u64) {
    build_search_pattern(dir, pattern_buf);
    let handle = find_first_fast(pattern_buf, find_data);
    if handle == INVALID_HANDLE_VALUE {
        return (0, 0, 0, 0);
    }

    let mut bytes = 0u64;
    let mut files = 0u64;
    let mut dirs = 0u64;
    let mut rpfs = 0u64;

    loop {
        let name_u16 = c_file_name_slice(find_data);
        if !is_dot_or_dotdot(name_u16) {
            let attrs = find_data.dwFileAttributes;
            if (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0 {
                dirs += 1;
                if !skip_reparse || (attrs & FILE_ATTRIBUTE_REPARSE_POINT) == 0 {
                    let mut child = Vec::with_capacity(dir.len() + 1 + name_u16.len());
                    join_child_utf16(dir, name_u16, &mut child);
                    child_dirs.push(child);
                }
            } else {
                files += 1;
                bytes += ((find_data.nFileSizeHigh as u64) << 32) | (find_data.nFileSizeLow as u64);
                if ends_with_rpf(name_u16) {
                    rpfs += 1;
                }
            }
        }

        if unsafe { FindNextFileW(handle, find_data) } == 0 {
            break;
        }
    }
    unsafe { FindClose(handle) };
    (bytes, files, dirs, rpfs)
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_measure_dir(
    path_utf16: *const u16,
    max_entries: u64,
    time_budget_ms: u64,
    skip_reparse: u8,
    cancel_flag: *const AtomicBool,
    out_bytes: *mut u64,
    out_files: *mut u64,
    out_dirs: *mut u64,
    out_rpfs: *mut u64,
    out_truncated: *mut u8,
) -> i32 {
    if path_utf16.is_null() {
        return 1;
    }

    let root = utf16_ptr_to_slice(path_utf16);
    if root.is_empty() {
        return 1;
    }

    let start = Instant::now();
    let cancel_ref = cancel_flag.as_ref();
    let skip_rep = skip_reparse != 0;

    let total_bytes = AtomicU64::new(0);
    let total_files = AtomicU64::new(0);
    let total_dirs = AtomicU64::new(0);
    let total_rpfs = AtomicU64::new(0);
    let total_entries = AtomicU64::new(0);
    let truncated = AtomicBool::new(false);

    // Fast path for shallow / small directories before paying thread-spawn overhead.
    let mut root_children = Vec::new();
    let mut pattern_buf = Vec::with_capacity(root.len() + 16);
    let mut find_data: Win32FindDataW = std::mem::zeroed();
    let (rb, rf, rd, rr) = scan_single_dir(root, skip_rep, &mut root_children, &mut pattern_buf, &mut find_data);
    total_bytes.fetch_add(rb, Ordering::Relaxed);
    total_files.fetch_add(rf, Ordering::Relaxed);
    total_dirs.fetch_add(rd, Ordering::Relaxed);
    total_rpfs.fetch_add(rr, Ordering::Relaxed);
    total_entries.fetch_add(rf + rd, Ordering::Relaxed);

    if !root_children.is_empty()
        && !should_stop_measure(cancel_ref, max_entries, &total_entries, time_budget_ms, start, &truncated)
    {
        if root_children.len() < 4 {
            let mut local_stack = std::mem::take(&mut root_children);
            let mut sub_children = Vec::new();
            let mut sub_scanned_count = 0usize;
            while let Some(dir) = local_stack.pop() {
                if should_stop_measure(cancel_ref, max_entries, &total_entries, time_budget_ms, start, &truncated) {
                    break;
                }
                sub_children.clear();
                let (b, f, d, r) = scan_single_dir(&dir, skip_rep, &mut sub_children, &mut pattern_buf, &mut find_data);
                total_bytes.fetch_add(b, Ordering::Relaxed);
                total_files.fetch_add(f, Ordering::Relaxed);
                total_dirs.fetch_add(d, Ordering::Relaxed);
                total_rpfs.fetch_add(r, Ordering::Relaxed);
                total_entries.fetch_add(f + d, Ordering::Relaxed);
                local_stack.extend(sub_children.drain(..));
                sub_scanned_count += 1;
                if local_stack.len() >= 8 && sub_scanned_count >= 2 {
                    root_children = std::mem::take(&mut local_stack);
                    break;
                }
            }
        }

        if !root_children.is_empty()
            && !should_stop_measure(cancel_ref, max_entries, &total_entries, time_budget_ms, start, &truncated)
        {
            struct WorkState {
                queue: VecDeque<Vec<u16>>,
                active: usize,
                done: bool,
            }
            let state = (
                Mutex::new(WorkState {
                    queue: VecDeque::from(root_children),
                    active: 0,
                    done: false,
                }),
                Condvar::new(),
            );

            let worker_count = std::thread::available_parallelism()
                .map(|n| n.get().clamp(2, 8))
                .unwrap_or(4);

            std::thread::scope(|s| {
                for _ in 0..worker_count {
                    s.spawn(|| {
                        let mut local_children = Vec::with_capacity(32);
                        let mut pat = Vec::with_capacity(512);
                        let mut fdata: Win32FindDataW = std::mem::zeroed();
                        loop {
                            let dir = {
                                let (lock, cvar) = &state;
                                let mut guard = lock.lock().unwrap();
                                loop {
                                    if guard.done
                                        || should_stop_measure(
                                            cancel_ref,
                                            max_entries,
                                            &total_entries,
                                            time_budget_ms,
                                            start,
                                            &truncated,
                                        )
                                    {
                                        guard.done = true;
                                        cvar.notify_all();
                                        return;
                                    }
                                    if let Some(next) = guard.queue.pop_front() {
                                        guard.active += 1;
                                        break next;
                                    }
                                    if guard.active == 0 {
                                        guard.done = true;
                                        cvar.notify_all();
                                        return;
                                    }
                                    guard = cvar.wait(guard).unwrap();
                                }
                            };

                            local_children.clear();
                            let (b, f, d, r) = scan_single_dir(&dir, skip_rep, &mut local_children, &mut pat, &mut fdata);
                            total_bytes.fetch_add(b, Ordering::Relaxed);
                            total_files.fetch_add(f, Ordering::Relaxed);
                            total_dirs.fetch_add(d, Ordering::Relaxed);
                            total_rpfs.fetch_add(r, Ordering::Relaxed);
                            total_entries.fetch_add(f + d, Ordering::Relaxed);

                            let (lock, cvar) = &state;
                            let mut guard = lock.lock().unwrap();
                            guard.active -= 1;
                            if should_stop_measure(
                                cancel_ref,
                                max_entries,
                                &total_entries,
                                time_budget_ms,
                                start,
                                &truncated,
                            ) {
                                guard.done = true;
                                cvar.notify_all();
                                return;
                            }
                            for c in local_children.drain(..) {
                                guard.queue.push_back(c);
                            }
                            if guard.queue.is_empty() && guard.active == 0 {
                                guard.done = true;
                            }
                            cvar.notify_all();
                        }
                    });
                }
            });
        }
    }

    if !out_bytes.is_null() {
        *out_bytes = total_bytes.load(Ordering::Relaxed);
    }
    if !out_files.is_null() {
        *out_files = total_files.load(Ordering::Relaxed);
    }
    if !out_dirs.is_null() {
        *out_dirs = total_dirs.load(Ordering::Relaxed);
    }
    if !out_rpfs.is_null() {
        *out_rpfs = total_rpfs.load(Ordering::Relaxed);
    }
    if !out_truncated.is_null() {
        *out_truncated = if truncated.load(Ordering::Relaxed) { 1 } else { 0 };
    }
    if let Some(flag) = cancel_ref {
        if flag.load(Ordering::Relaxed) {
            return 3;
        }
    }
    0
}

pub(crate) fn contains_case_insensitive(haystack: &str, needle_lower: &str) -> bool {
    if needle_lower.is_empty() {
        return true;
    }
    if haystack.is_ascii() && needle_lower.is_ascii() {
        let hb = haystack.as_bytes();
        let nb = needle_lower.as_bytes();
        if nb.len() > hb.len() {
            return false;
        }
        return hb.windows(nb.len()).any(|w| {
            w.iter()
                .zip(nb.iter())
                .all(|(a, b)| a.to_ascii_lowercase() == *b)
        });
    }
    haystack.to_lowercase().contains(needle_lower)
}

fn ends_with_rpf(name: &[u16]) -> bool {
    name.len() >= 4
        && name[name.len() - 4] == b'.' as u16
        && (name[name.len() - 3] == b'r' as u16 || name[name.len() - 3] == b'R' as u16)
        && (name[name.len() - 2] == b'p' as u16 || name[name.len() - 2] == b'P' as u16)
        && (name[name.len() - 1] == b'f' as u16 || name[name.len() - 1] == b'F' as u16)
}

unsafe fn utf16_slice_to_string(slice: &[u16], scratch: &mut String) {
    scratch.clear();
    for ch in std::char::decode_utf16(slice.iter().copied()) {
        match ch {
            Ok(c) => scratch.push(c),
            Err(_) => scratch.push('\u{FFFD}'),
        }
    }
}

/// Multi-threaded native Win32 physical recursive search + RPF container discovery.
/// Output binary buffer:
///   u32 hit_count
///     each hit: u64 size, u32 path_utf8_len, [u8; path_utf8_len], u32 name_utf8_len, [u8; name_utf8_len]
///   u32 rpf_count
///     each rpf: u32 path_utf8_len, [u8; path_utf8_len]
#[no_mangle]
pub unsafe extern "C" fn rpf_native_search_physical(
    root_utf16: *const u16,
    query_utf16: *const u16,
    ext_utf16: *const u16,
    path_filter_utf16: *const u16,
    min_size: i64,
    max_size: i64,
    cancel_flag: *const AtomicBool,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    if root_utf16.is_null() || out_ptr.is_null() || out_len.is_null() {
        return 1;
    }
    *out_ptr = std::ptr::null_mut();
    *out_len = 0;

    let root = utf16_ptr_to_slice(root_utf16);
    if root.is_empty() {
        return 1;
    }

    let mut tmp = String::new();
    utf16_slice_to_string(utf16_ptr_to_slice(query_utf16), &mut tmp);
    let query_lower = tmp.trim().to_lowercase();

    utf16_slice_to_string(utf16_ptr_to_slice(ext_utf16), &mut tmp);
    let trimmed_ext = tmp.trim();
    let ext_lower = if trimmed_ext.is_empty() {
        String::new()
    } else if trimmed_ext.starts_with('.') {
        trimmed_ext.to_lowercase()
    } else {
        format!(".{}", trimmed_ext.to_lowercase())
    };

    utf16_slice_to_string(utf16_ptr_to_slice(path_filter_utf16), &mut tmp);
    let path_filter_lower = tmp.trim().to_lowercase();

    let cancel_ref = cancel_flag.as_ref();

    struct SearchState {
        queue: VecDeque<Vec<u16>>,
        active: usize,
        done: bool,
    }

    let state = (
        Mutex::new(SearchState {
            queue: VecDeque::from(vec![root.to_vec()]),
            active: 0,
            done: false,
        }),
        Condvar::new(),
    );

    let results_mutex: Mutex<(Vec<(u64, String, String)>, Vec<String>)> = Mutex::new((Vec::new(), Vec::new()));

    let worker_count = std::thread::available_parallelism()
        .map(|n| n.get().clamp(2, 8))
        .unwrap_or(4);

    std::thread::scope(|s| {
        for _ in 0..worker_count {
            s.spawn(|| {
                let mut local_hits: Vec<(u64, String, String)> = Vec::new();
                let mut local_rpfs: Vec<String> = Vec::new();
                let mut local_dirs: Vec<Vec<u16>> = Vec::with_capacity(32);
                let mut pattern = Vec::with_capacity(512);
                let mut full_u16 = Vec::with_capacity(512);
                let mut name_str = String::with_capacity(128);
                let mut path_str = String::with_capacity(512);
                let mut find_data: Win32FindDataW = std::mem::zeroed();

                loop {
                    let dir = {
                        let (lock, cvar) = &state;
                        let mut guard = lock.lock().unwrap();
                        loop {
                            if guard.done || cancel_ref.is_some_and(|f| f.load(Ordering::Relaxed)) {
                                guard.done = true;
                                cvar.notify_all();
                                break None;
                            }
                            if let Some(next) = guard.queue.pop_front() {
                                guard.active += 1;
                                break Some(next);
                            }
                            if guard.active == 0 {
                                guard.done = true;
                                cvar.notify_all();
                                break None;
                            }
                            guard = cvar.wait(guard).unwrap();
                        }
                    };

                    let Some(dir) = dir else {
                        break;
                    };

                    local_dirs.clear();
                    build_search_pattern(&dir, &mut pattern);
                    let handle = find_first_fast(&pattern, &mut find_data);
                    if handle != INVALID_HANDLE_VALUE {
                        loop {
                            if cancel_ref.is_some_and(|f| f.load(Ordering::Relaxed)) {
                                break;
                            }
                            let name_u16 = c_file_name_slice(&find_data);
                            if !is_dot_or_dotdot(name_u16) {
                                let attrs = find_data.dwFileAttributes;
                                if (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0 {
                                    if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) == 0 {
                                        let mut child = Vec::with_capacity(dir.len() + 1 + name_u16.len());
                                        join_child_utf16(&dir, name_u16, &mut child);
                                        local_dirs.push(child);
                                    }
                                } else {
                                    let size = ((find_data.nFileSizeHigh as u64) << 32) | (find_data.nFileSizeLow as u64);
                                    let is_rpf = ends_with_rpf(name_u16);
                                    let size_ok = (min_size < 0 || size as i64 >= min_size)
                                        && (max_size < 0 || size as i64 <= max_size);

                                    if is_rpf || size_ok {
                                        utf16_slice_to_string(name_u16, &mut name_str);
                                        let ext_ok = ext_lower.is_empty()
                                            || if ext_lower.is_ascii() {
                                                let nb = name_str.as_bytes();
                                                let eb = ext_lower.as_bytes();
                                                nb.len() >= eb.len() && nb[nb.len() - eb.len()..].eq_ignore_ascii_case(eb)
                                            } else {
                                                name_str.to_lowercase().ends_with(&ext_lower)
                                            };
                                        if is_rpf || (size_ok && ext_ok) {
                                            join_child_utf16(&dir, name_u16, &mut full_u16);
                                            utf16_slice_to_string(&full_u16, &mut path_str);
                                            if is_rpf {
                                                local_rpfs.push(path_str.clone());
                                            }
                                            if size_ok
                                                && ext_ok
                                                && (query_lower.is_empty()
                                                    || contains_case_insensitive(&name_str, &query_lower)
                                                    || contains_case_insensitive(&path_str, &query_lower))
                                                && (path_filter_lower.is_empty()
                                                    || contains_case_insensitive(&path_str, &path_filter_lower))
                                            {
                                                local_hits.push((size, path_str.clone(), name_str.clone()));
                                            }
                                        }
                                    }
                                }
                            }
                            if FindNextFileW(handle, &mut find_data) == 0 {
                                break;
                            }
                        }
                        FindClose(handle);
                    }

                    let (lock, cvar) = &state;
                    let mut guard = lock.lock().unwrap();
                    guard.active -= 1;
                    if cancel_ref.is_some_and(|f| f.load(Ordering::Relaxed)) {
                        guard.done = true;
                    } else {
                        for d in local_dirs.drain(..) {
                            guard.queue.push_back(d);
                        }
                        if guard.queue.is_empty() && guard.active == 0 {
                            guard.done = true;
                        }
                    }
                    cvar.notify_all();
                }

                if !local_hits.is_empty() || !local_rpfs.is_empty() {
                    let mut out = results_mutex.lock().unwrap();
                    out.0.extend(local_hits);
                    out.1.extend(local_rpfs);
                }
            });
        }
    });

    if cancel_ref.is_some_and(|f| f.load(Ordering::Relaxed)) {
        return 3;
    }

    let (hits, rpfs) = results_mutex.into_inner().unwrap();
    let mut buf = Vec::with_capacity(16384);
    buf.extend_from_slice(&(hits.len() as u32).to_le_bytes());
    for (size, path, name) in hits {
        let pb = path.as_bytes();
        let nb = name.as_bytes();
        buf.extend_from_slice(&size.to_le_bytes());
        buf.extend_from_slice(&(pb.len() as u32).to_le_bytes());
        buf.extend_from_slice(pb);
        buf.extend_from_slice(&(nb.len() as u32).to_le_bytes());
        buf.extend_from_slice(nb);
    }
    buf.extend_from_slice(&(rpfs.len() as u32).to_le_bytes());
    for rpf in rpfs {
        let rb = rpf.as_bytes();
        buf.extend_from_slice(&(rb.len() as u32).to_le_bytes());
        buf.extend_from_slice(rb);
    }
    into_boxed_buffer(buf, out_ptr, out_len)
}
