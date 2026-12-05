use crate::{collect_physical_files, gentle_worker_count, into_boxed_buffer};
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::slice;
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::Mutex;

const STREAM_CHUNK_SIZE: usize = 256 * 1024;
const PARALLEL_SPLIT_THRESHOLD: u64 = 8 * 1024 * 1024;
const PARALLEL_SLICE_BYTES: u64 = 4 * 1024 * 1024;

#[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
#[target_feature(enable = "avx2")]
unsafe fn scan_slice_avx2<F>(
    haystack: &[u8],
    pat: &[u8],
    rev_pat: Option<&[u8]>,
    base_offset: u64,
    max_end_start: usize,
    mut on_match: F,
) where
    F: FnMut(u64),
{
    #[cfg(target_arch = "x86_64")]
    use std::arch::x86_64::*;

    let m = pat.len();
    let ptr = haystack.as_ptr();
    let first_f = _mm256_set1_epi8(pat[0] as i8);
    let mut i = 0usize;

    if let Some(rev) = rev_pat {
        let first_r = _mm256_set1_epi8(rev[0] as i8);
        while i + 32 <= max_end_start {
            let chunk = _mm256_loadu_si256(ptr.add(i) as *const __m256i);
            let mut mask = (_mm256_movemask_epi8(_mm256_cmpeq_epi8(chunk, first_f)) as u32)
                | (_mm256_movemask_epi8(_mm256_cmpeq_epi8(chunk, first_r)) as u32);
            while mask != 0 {
                let bit = mask.trailing_zeros() as usize;
                let pos = i + bit;
                if pos < max_end_start {
                    if pos + m <= haystack.len() && haystack.get_unchecked(pos..pos + m) == pat {
                        on_match(base_offset + pos as u64);
                    }
                    if pos + rev.len() <= haystack.len() && haystack.get_unchecked(pos..pos + rev.len()) == rev {
                        on_match(base_offset + pos as u64);
                    }
                }
                mask &= mask - 1;
            }
            i += 32;
        }
        while i < max_end_start {
            let b = *ptr.add(i);
            if b == pat[0] && i + m <= haystack.len() && &haystack[i..i + m] == pat {
                on_match(base_offset + i as u64);
            }
            if b == rev[0] && i + rev.len() <= haystack.len() && &haystack[i..i + rev.len()] == rev {
                on_match(base_offset + i as u64);
            }
            i += 1;
        }
    } else {
        while i + 32 <= max_end_start {
            let chunk = _mm256_loadu_si256(ptr.add(i) as *const __m256i);
            let mut mask = _mm256_movemask_epi8(_mm256_cmpeq_epi8(chunk, first_f)) as u32;
            while mask != 0 {
                let bit = mask.trailing_zeros() as usize;
                let pos = i + bit;
                if pos < max_end_start && pos + m <= haystack.len() && haystack.get_unchecked(pos..pos + m) == pat {
                    on_match(base_offset + pos as u64);
                }
                mask &= mask - 1;
            }
            i += 32;
        }
        while i < max_end_start {
            if *ptr.add(i) == pat[0] && i + m <= haystack.len() && &haystack[i..i + m] == pat {
                on_match(base_offset + i as u64);
            }
            i += 1;
        }
    }
}

#[inline(always)]
fn scan_slice_scalar<F>(
    haystack: &[u8],
    pat: &[u8],
    rev_pat: Option<&[u8]>,
    base_offset: u64,
    max_end_start: usize,
    mut on_match: F,
) where
    F: FnMut(u64),
{
    let m = pat.len();
    let f0 = pat[0];
    if let Some(rev) = rev_pat {
        let r0 = rev[0];
        for i in 0..max_end_start {
            let b = haystack[i];
            if b == f0 && i + m <= haystack.len() && &haystack[i..i + m] == pat {
                on_match(base_offset + i as u64);
            }
            if b == r0 && i + rev.len() <= haystack.len() && &haystack[i..i + rev.len()] == rev {
                on_match(base_offset + i as u64);
            }
        }
    } else {
        for i in 0..max_end_start {
            if haystack[i] == f0 && i + m <= haystack.len() && &haystack[i..i + m] == pat {
                on_match(base_offset + i as u64);
            }
        }
    }
}

fn scan_slice_fast<F>(
    haystack: &[u8],
    pat: &[u8],
    rev_pat: Option<&[u8]>,
    base_offset: u64,
    max_end_start: usize,
    on_match: F,
) where
    F: FnMut(u64),
{
    if pat.is_empty() || haystack.len() < pat.len() || max_end_start == 0 {
        return;
    }
    #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
    {
        if std::arch::is_x86_feature_detected!("avx2") {
            unsafe { scan_slice_avx2(haystack, pat, rev_pat, base_offset, max_end_start, on_match) };
            return;
        }
    }
    scan_slice_scalar(haystack, pat, rev_pat, base_offset, max_end_start, on_match);
}

#[cfg(test)]
fn scan_reader_streaming<R: Read>(
    reader: R,
    pat: &[u8],
    rev_pat: Option<&[u8]>,
    cancel: Option<&AtomicBool>,
    on_match: impl FnMut(u64),
) -> std::io::Result<()> {
    scan_reader_range(reader, 0, u64::MAX, pat, rev_pat, cancel, on_match)
}

fn scan_reader_range<R: Read>(
    mut reader: R,
    start_offset: u64,
    end_start_exclusive: u64,
    pat: &[u8],
    rev_pat: Option<&[u8]>,
    cancel: Option<&AtomicBool>,
    mut on_match: impl FnMut(u64),
) -> std::io::Result<()> {
    let m = pat.len();
    let overlap = m.saturating_sub(1);
    let mut buf = vec![0u8; overlap + STREAM_CHUNK_SIZE];
    let mut valid_carry = 0usize;
    let mut stream_pos = start_offset;

    loop {
        if cancel.is_some_and(|f| f.load(Ordering::Relaxed)) {
            return Ok(());
        }
        let n = reader.read(&mut buf[valid_carry..valid_carry + STREAM_CHUNK_SIZE])?;
        if n == 0 {
            break;
        }

        let total_len = valid_carry + n;
        let window = &buf[..total_len];
        let window_base = stream_pos - (valid_carry as u64);

        if total_len >= m && window_base < end_start_exclusive {
            let max_by_len = total_len - m + 1;
            let max_by_end = (end_start_exclusive - window_base).min(max_by_len as u64) as usize;
            if max_by_end > 0 {
                scan_slice_fast(window, pat, rev_pat, window_base, max_by_end, &mut on_match);
            }
        }

        stream_pos += n as u64;
        if stream_pos >= end_start_exclusive.saturating_add(overlap as u64) {
            break;
        }
        if overlap > 0 {
            let keep = total_len.min(overlap);
            buf.copy_within(total_len - keep..total_len, 0);
            valid_carry = keep;
        } else {
            valid_carry = 0;
        }
    }

    Ok(())
}

struct ScanTask {
    file_idx: usize,
    start: u64,
    end_exclusive: u64,
    count_file: bool,
}

fn search_internal(
    root_utf16: &[u16],
    pat: &[u8],
    recursive: bool,
    reverse: bool,
    limit: usize,
    cancel: Option<&AtomicBool>,
) -> Vec<u8> {
    let (files, mut enum_errors, enum_canceled) = collect_physical_files(root_utf16, recursive, cancel);

    let rev_vec: Option<Vec<u8>> = if reverse && pat.len() > 1 {
        let mut r = pat.to_vec();
        r.reverse();
        if r != pat {
            Some(r)
        } else {
            None
        }
    } else {
        None
    };

    let workers = gentle_worker_count(4);
    let mut tasks: Vec<ScanTask> = Vec::with_capacity(files.len());
    let mut pre_errors = 0usize;

    for (file_idx, path) in files.iter().enumerate() {
        match std::fs::metadata(path) {
            Ok(meta) => {
                let len = meta.len();
                if workers > 1 && len >= PARALLEL_SPLIT_THRESHOLD {
                    let mut pos = 0u64;
                    while pos < len {
                        let next = (pos + PARALLEL_SLICE_BYTES).min(len);
                        tasks.push(ScanTask {
                            file_idx,
                            start: pos,
                            end_exclusive: next,
                            count_file: next == len,
                        });
                        pos = next;
                    }
                } else {
                    tasks.push(ScanTask {
                        file_idx,
                        start: 0,
                        end_exclusive: u64::MAX,
                        count_file: true,
                    });
                }
            }
            Err(e) => {
                pre_errors += 1;
                if enum_errors.len() < 50 {
                    enum_errors.push(format!("{}: {}", path, e));
                }
            }
        }
    }

    let next_task_idx = AtomicUsize::new(0);
    let total_matches = AtomicU64::new(0);
    let files_scanned = AtomicUsize::new(0);
    let error_count = AtomicUsize::new(pre_errors + enum_errors.len());

    let shared_matches: Mutex<Vec<(String, u64)>> = Mutex::new(Vec::new());
    let shared_errors: Mutex<Vec<String>> = Mutex::new(enum_errors);

    if !enum_canceled && !tasks.is_empty() {
        let active_workers = workers.min(tasks.len());
        let overlap = pat.len().saturating_sub(1) as u64;
        std::thread::scope(|scope| {
            for _ in 0..active_workers {
                scope.spawn(|| {
                    let mut local_matches: Vec<(String, u64)> = Vec::new();
                    let mut local_errors: Vec<String> = Vec::new();
                    let mut local_scanned = 0usize;
                    let mut local_err_count = 0usize;

                    loop {
                        if cancel.is_some_and(|f| f.load(Ordering::Relaxed)) {
                            break;
                        }
                        let idx = next_task_idx.fetch_add(1, Ordering::Relaxed);
                        if idx >= tasks.len() {
                            break;
                        }
                        let task = &tasks[idx];
                        let path = &files[task.file_idx];
                        match File::open(path) {
                            Ok(mut f) => {
                                let res = if task.start > 0 {
                                    match f.seek(SeekFrom::Start(task.start)) {
                                        Ok(_) => {
                                            let max_read = task.end_exclusive.saturating_sub(task.start).saturating_add(overlap);
                                            scan_reader_range(f.take(max_read), task.start, task.end_exclusive, pat, rev_vec.as_deref(), cancel, |off| {
                                                let prev_total = total_matches.fetch_add(1, Ordering::Relaxed);
                                                if (prev_total as usize) < limit && local_matches.len() < limit {
                                                    local_matches.push((path.clone(), off));
                                                }
                                            })
                                        }
                                        Err(e) => Err(e),
                                    }
                                } else {
                                    scan_reader_range(f, 0, task.end_exclusive, pat, rev_vec.as_deref(), cancel, |off| {
                                        let prev_total = total_matches.fetch_add(1, Ordering::Relaxed);
                                        if (prev_total as usize) < limit && local_matches.len() < limit {
                                            local_matches.push((path.clone(), off));
                                        }
                                    })
                                };

                                if let Err(e) = res {
                                    local_err_count += 1;
                                    if local_errors.len() < 50 {
                                        local_errors.push(format!("{}: {}", path, e));
                                    }
                                } else if task.count_file {
                                    local_scanned += 1;
                                }
                            }
                            Err(e) => {
                                local_err_count += 1;
                                if local_errors.len() < 50 {
                                    local_errors.push(format!("{}: {}", path, e));
                                }
                            }
                        }
                    }

                    files_scanned.fetch_add(local_scanned, Ordering::Relaxed);
                    error_count.fetch_add(local_err_count, Ordering::Relaxed);
                    if !local_matches.is_empty() {
                        let mut guard = shared_matches.lock().unwrap();
                        guard.extend(local_matches);
                    }
                    if !local_errors.is_empty() {
                        let mut guard = shared_errors.lock().unwrap();
                        for err in local_errors {
                            if guard.len() < 50 {
                                guard.push(err);
                            } else {
                                break;
                            }
                        }
                    }
                });
            }
        });
    }

    let canceled = enum_canceled || cancel.is_some_and(|f| f.load(Ordering::Relaxed));
    let mut matches = shared_matches.into_inner().unwrap();
    matches.sort_by(|a, b| a.0.cmp(&b.0).then(a.1.cmp(&b.1)));
    if matches.len() > limit {
        matches.truncate(limit);
    }
    let errors = shared_errors.into_inner().unwrap();

    let mut out = Vec::with_capacity(4096);
    out.extend_from_slice(&total_matches.load(Ordering::Relaxed).to_le_bytes());
    out.extend_from_slice(&(files_scanned.load(Ordering::Relaxed) as u32).to_le_bytes());
    out.extend_from_slice(&(error_count.load(Ordering::Relaxed) as u32).to_le_bytes());
    out.push(if canceled { 1 } else { 0 });

    out.extend_from_slice(&(matches.len() as u32).to_le_bytes());
    for (p, off) in matches {
        let pb = p.as_bytes();
        out.extend_from_slice(&(pb.len() as u32).to_le_bytes());
        out.extend_from_slice(pb);
        out.extend_from_slice(&off.to_le_bytes());
    }

    out.extend_from_slice(&(errors.len() as u32).to_le_bytes());
    for err in errors {
        let eb = err.as_bytes();
        out.extend_from_slice(&(eb.len() as u32).to_le_bytes());
        out.extend_from_slice(eb);
    }
    out
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_binary_search(
    root_utf16: *const u16,
    pat_ptr: *const u8,
    pat_len: usize,
    recursive: u8,
    reverse: u8,
    limit: u32,
    cancel_flag: *const AtomicBool,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    if root_utf16.is_null() || pat_ptr.is_null() || pat_len == 0 || limit == 0 || out_ptr.is_null() || out_len.is_null() {
        return 1;
    }
    let mut rlen = 0usize;
    while *root_utf16.add(rlen) != 0 {
        rlen += 1;
    }
    let root_slice = slice::from_raw_parts(root_utf16, rlen);
    let pat = slice::from_raw_parts(pat_ptr, pat_len);
    let cancel = if cancel_flag.is_null() { None } else { Some(&*cancel_flag) };

    let buf = search_internal(
        root_slice,
        pat,
        recursive != 0,
        reverse != 0,
        limit as usize,
        cancel,
    );
    into_boxed_buffer(buf, out_ptr, out_len)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    #[test]
    fn streaming_scan_finds_cross_chunk_and_reverse_matches() {
        let mut data = vec![0xAAu8; STREAM_CHUNK_SIZE * 2 + 1024];
        let boundary = STREAM_CHUNK_SIZE - 2;
        data[boundary..boundary + 4].copy_from_slice(&[0xDE, 0xAD, 0xBE, 0xEF]);
        let rev_off = STREAM_CHUNK_SIZE + 500;
        data[rev_off..rev_off + 4].copy_from_slice(&[0xEF, 0xBE, 0xAD, 0xDE]);

        let mut hits = Vec::new();
        scan_reader_streaming(
            Cursor::new(&data),
            &[0xDE, 0xAD, 0xBE, 0xEF],
            Some(&[0xEF, 0xBE, 0xAD, 0xDE]),
            None,
            |off| hits.push(off),
        )
        .unwrap();

        assert!(hits.contains(&(boundary as u64)));
        assert!(hits.contains(&(rev_off as u64)));
        assert_eq!(hits.len(), 2);
    }
}
