use super::*;
use std::sync::Mutex;

static MOVE_LOCK: Mutex<()> = Mutex::new(());

enum MovedEntry {
    File(WFile),
    Directory(WDir),
}

impl MovedEntry {
    fn prepare(&mut self, foreign_archive: Option<&Arc<File>>) -> Result<(), RpfErr> {
        fn prepare_file(
            entry: &mut WFile,
            foreign_archive: Option<&Arc<File>>,
        ) -> Result<(), RpfErr> {
            if matches!(
                entry.spec,
                FileSpec::Binary {
                    is_encrypted: true,
                    ..
                }
            ) || entry.name.to_ascii_lowercase().ends_with(".ysc")
            {
                return Err(RpfErr::Fallback(
                    "Encrypted move payload uses the CLI.".into(),
                ));
            }
            if let (
                Some(file),
                PayloadSource::Existing {
                    src_start,
                    byte_len,
                },
            ) = (foreign_archive, &entry.payload)
            {
                entry.payload = PayloadSource::ForeignArchive {
                    file: Arc::clone(file),
                    src_start: *src_start,
                    byte_len: *byte_len,
                };
            }
            Ok(())
        }

        fn prepare_directory(dir: &mut WDir, archive: Option<&Arc<File>>) -> Result<(), RpfErr> {
            for file in &mut dir.files {
                prepare_file(file, archive)?;
            }
            for child in &mut dir.dirs {
                prepare_directory(child, archive)?;
            }
            Ok(())
        }

        match self {
            Self::File(file) => prepare_file(file, foreign_archive),
            Self::Directory(dir) => prepare_directory(dir, foreign_archive),
        }
    }
}

fn segments_equal(a: &[String], b: &[String]) -> bool {
    a.len() == b.len() && starts_with(a, b)
}

fn starts_with(path: &[String], prefix: &[String]) -> bool {
    path.len() >= prefix.len()
        && path
            .iter()
            .zip(prefix)
            .all(|(a, b)| a.eq_ignore_ascii_case(b))
}

fn directory<'a>(root: &'a mut WDir, path: &[String]) -> Result<&'a mut WDir, RpfErr> {
    let segments = path.iter().map(String::as_str).collect::<Vec<_>>();
    find_dir_mut(root, &segments)
        .ok_or_else(|| RpfErr::NotFound(format!("RPF folder not found: {}", path.join("\\"))))
}

fn check_cancel(cancel: Option<&AtomicBool>) -> Result<(), RpfErr> {
    if cancel.is_some_and(|flag| flag.load(Ordering::Relaxed)) {
        Err(RpfErr::Cancelled)
    } else {
        Ok(())
    }
}

fn take_selection(
    source: &mut WDir,
    mut destination: Option<&mut WDir>,
    folder: &[String],
    entries: &[Vec<String>],
    conflict: u8,
    foreign_archive: Option<&Arc<File>>,
    cancel: Option<&AtomicBool>,
) -> Result<(Vec<MovedEntry>, u32), RpfErr> {
    let same_archive = destination.is_none();
    let mut skipped = 0;
    let mut moved = Vec::new();
    let mut names = HashSet::new();
    for path in entries {
        check_cancel(cancel)?;
        let (name, parent) = path
            .split_last()
            .ok_or_else(|| RpfErr::Usage("Cannot move the archive root.".into()))?;
        if same_archive && starts_with(folder, path) {
            return Err(RpfErr::Usage("Cannot move a directory into itself.".into()));
        }
        if !names.insert(name.to_ascii_lowercase()) {
            return Err(RpfErr::Fallback(
                "Move with duplicate destination names uses the CLI.".into(),
            ));
        }
        let src = directory(source, parent)?;
        let file = src
            .files
            .iter()
            .position(|file| file.name.eq_ignore_ascii_case(name));
        let dir = src
            .dirs
            .iter()
            .position(|dir| dir.name.eq_ignore_ascii_case(name));
        if file.is_none() && dir.is_none() {
            return Err(RpfErr::NotFound(format!(
                "Move entry was not found: {}",
                path.join("\\")
            )));
        }
        if same_archive && segments_equal(parent, folder) {
            skipped += 1;
            continue;
        }
        let target = directory(destination.as_deref_mut().unwrap_or(&mut *source), folder)?;
        let target_file = target
            .files
            .iter()
            .position(|entry| entry.name.eq_ignore_ascii_case(name));
        let target_dir = target
            .dirs
            .iter()
            .any(|entry| entry.name.eq_ignore_ascii_case(name));
        if target_file.is_some() || target_dir {
            match conflict {
                1 => {
                    skipped += 1;
                    continue;
                }
                2 => {
                    return Err(RpfErr::Failed(format!(
                        "Destination already contains: {name}"
                    )))
                }
                _ if target_dir || dir.is_some() => {
                    return Err(RpfErr::Fallback(
                        "Directory conflict requires the CLI merge rules.".into(),
                    ))
                }
                _ => {
                    target.files.remove(target_file.unwrap());
                }
            }
        }
        let src = directory(source, parent)?;
        let mut selected = if let Some(index) = file {
            MovedEntry::File(src.files.remove(index))
        } else {
            MovedEntry::Directory(src.dirs.remove(dir.unwrap()))
        };
        selected.prepare(foreign_archive)?;
        moved.push(selected);
    }
    Ok((moved, skipped))
}

fn insert_selection(
    root: &mut WDir,
    folder: &[String],
    selected: Vec<MovedEntry>,
) -> Result<(), RpfErr> {
    let target = directory(root, folder)?;
    for entry in selected {
        match entry {
            MovedEntry::File(file) => target.files.push(file),
            MovedEntry::Directory(dir) => target.dirs.push(dir),
        }
    }
    Ok(())
}

fn stage_archive(path: &Path) -> TempPathGuard {
    let name = path
        .file_name()
        .and_then(|name| name.to_str())
        .unwrap_or("archive.rpf");
    TempPathGuard::new(make_temp_archive_path(
        path.parent().unwrap_or_else(|| Path::new(".")),
        name,
    ))
}

fn counts(moved: u32, skipped: u32) -> Vec<u8> {
    [moved.to_le_bytes(), skipped.to_le_bytes()].concat()
}

fn move_internal(
    source: &Path,
    destination: &Path,
    folder: &str,
    entries: &str,
    conflict: u8,
    cancel: Option<&AtomicBool>,
) -> Result<Vec<u8>, RpfErr> {
    check_cancel(cancel)?;
    let _guard = MOVE_LOCK.lock().unwrap_or_else(|error| error.into_inner());
    check_cancel(cancel)?;
    let source = fs::canonicalize(source)
        .map_err(|e| RpfErr::Failed(format!("Cannot resolve move source: {e}")))?;
    let destination = fs::canonicalize(destination)
        .map_err(|e| RpfErr::Failed(format!("Cannot resolve move destination: {e}")))?;
    let same_archive = source == destination;
    let (container, folder) = split_all_container_rpf_prefix(
        &split_selector_segments_raw(&destination, Some(folder)),
        false,
    );
    let mut targets = Vec::new();
    for entry in entries.lines().filter(|line| !line.is_empty()) {
        let (entry_container, target) = split_all_container_rpf_prefix(
            &split_selector_segments_raw(&source, Some(entry)),
            true,
        );
        if !segments_equal(&entry_container, &container) || (!same_archive && !container.is_empty())
        {
            return Err(RpfErr::Fallback(
                "Move between nested archive containers uses the CLI.".into(),
            ));
        }
        targets.push(target);
    }
    if targets.is_empty() || conflict > 2 {
        return Err(RpfErr::Usage(
            "Batch move has no entries or an invalid conflict policy.".into(),
        ));
    }

    if same_archive {
        let mut selector = container;
        selector.extend(folder.iter().cloned());
        let mut moved = 0;
        let mut skipped = 0;
        let outcome = mutate_archive_at_path(&source, &selector, false, cancel, |root, leaf| {
            let (selected, skipped_count) =
                take_selection(root, None, leaf, &targets, conflict, None, cancel)?;
            moved = selected.len() as u32;
            skipped = skipped_count;
            if selected.is_empty() {
                return Err(RpfErr::Usage("No archive change required.".into()));
            }
            insert_selection(root, leaf, selected)
        });
        if moved == 0 && skipped != 0 {
            return Ok(counts(0, skipped));
        }
        outcome?;
        return Ok(counts(moved, skipped));
    }

    let (source_file, _, source_header, source_flags) = open_top_level_open_rpf(&source)?;
    let (mut dest_file, _, dest_header, dest_flags) = open_top_level_open_rpf(&destination)?;
    let source_stamp = source_file
        .metadata()
        .and_then(archive_stamp)
        .map_err(|e| RpfErr::Failed(format!("Cannot inspect move source: {e}")))?;
    let dest_stamp = dest_file
        .metadata()
        .and_then(archive_stamp)
        .map_err(|e| RpfErr::Failed(format!("Cannot inspect move destination: {e}")))?;
    // Managed transactions own encrypted-container semantics. Open/none payloads can be copied byte for byte.
    if !matches!(source_header.encryption, RpfEnc::Open | RpfEnc::None)
        || !matches!(dest_header.encryption, RpfEnc::Open | RpfEnc::None)
    {
        return Err(RpfErr::Fallback(
            "Encrypted archive moves use the CLI.".into(),
        ));
    }
    let mut source_tree = build_wdir_from_parsed(&source_header, 0)?;
    let mut dest_tree = build_wdir_from_parsed(&dest_header, 0)?;
    let source_file = Arc::new(source_file);
    let (selected, skipped) = take_selection(
        &mut source_tree,
        Some(&mut dest_tree),
        &folder,
        &targets,
        conflict,
        Some(&source_file),
        cancel,
    )?;
    let moved = selected.len() as u32;
    if moved == 0 {
        return Ok(counts(0, skipped));
    }
    insert_selection(&mut dest_tree, &folder, selected)?;

    let dest_stage = stage_archive(&destination);
    let src_stage = stage_archive(&source);
    let dest_name = destination
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or("archive.rpf");
    let source_name = source
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or("archive.rpf");
    write_wdir_to_temp(
        dest_stage.path(),
        dest_name,
        Some(&mut dest_file),
        dest_tree,
        dest_flags,
        false,
        cancel,
    )?;
    let mut source_file = Arc::try_unwrap(source_file)
        .map_err(|_| RpfErr::Failed("Move source is still in use.".into()))?;
    write_wdir_to_temp(
        src_stage.path(),
        source_name,
        Some(&mut source_file),
        source_tree,
        source_flags,
        false,
        cancel,
    )?;
    drop(dest_file);
    drop(source_file);
    for (archive, stamp, stage) in [
        (&destination, dest_stamp, &dest_stage),
        (&source, source_stamp, &src_stage),
    ] {
        OpenOptions::new()
            .write(true)
            .open(stage.path())
            .and_then(|file| file.sync_all())
            .map_err(|e| RpfErr::Failed(format!("Cannot flush staged archive: {e}")))?;
        let current = fs::metadata(archive)
            .and_then(archive_stamp)
            .map_err(|e| RpfErr::Failed(format!("Cannot recheck move archive: {e}")))?;
        if current != stamp {
            return Err(RpfErr::Failed(format!(
                "Archive changed during the batch move: {}",
                archive.display()
            )));
        }
    }
    commit_cross_archive(&source, &destination, src_stage, dest_stage, cancel)?;
    Ok(counts(moved, skipped))
}

fn archive_stamp(metadata: fs::Metadata) -> std::io::Result<(u64, std::time::SystemTime)> {
    Ok((metadata.len(), metadata.modified()?))
}

fn commit_cross_archive(
    source: &Path,
    destination: &Path,
    src_stage: TempPathGuard,
    dest_stage: TempPathGuard,
    cancel: Option<&AtomicBool>,
) -> Result<(), RpfErr> {
    let mut dest_original = stage_archive(destination);
    fs::hard_link(destination, dest_original.path())
        .map_err(|e| RpfErr::Fallback(format!("Cannot retain destination for rollback: {e}")))?;
    check_cancel(cancel)?;

    // Publish the destination first. The source survives an interruption before its replacement.
    dest_stage.commit_replace(destination)?;
    let outcome = src_stage.commit_replace(source);
    if outcome.is_err() {
        if let Err(rollback) = dest_original.replace(destination) {
            let retained = dest_original.path.take().unwrap();
            invalidate_cache_for_path(Some(&destination.to_string_lossy()));
            return Err(RpfErr::Failed(format!(
                "Move could not be finished or rolled back: {}. Original destination: {}.",
                rollback.message(),
                retained.display()
            )));
        }
    } else {
        invalidate_cache_for_path(Some(&source.to_string_lossy()));
    }
    invalidate_cache_for_path(Some(&destination.to_string_lossy()));
    outcome
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_rpf_move_many(
    source: *const u16,
    destination: *const u16,
    folder: *const u16,
    entries: *const u16,
    conflict: u8,
    cancel: *const AtomicBool,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    let (Some(src), Some(dst), Some(folder), Some(entries)) = (
        utf16_ptr_to_string(source),
        utf16_ptr_to_string(destination),
        utf16_ptr_to_string(folder),
        utf16_ptr_to_string(entries),
    ) else {
        return STATUS_USAGE;
    };
    emit_result(
        move_internal(
            Path::new(&src),
            Path::new(&dst),
            &folder,
            &entries,
            conflict,
            cancel.as_ref(),
        ),
        out_ptr,
        out_len,
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::os::windows::fs::OpenOptionsExt;

    #[test]
    fn cross_archive_commit_restores_destination_if_source_becomes_locked() {
        let directory = make_temp_archive_path(&std::env::temp_dir(), "rpf-move-test");
        fs::create_dir(&directory).unwrap();
        let source = TempPathGuard::new(directory.join("source.rpf"));
        let destination = TempPathGuard::new(directory.join("destination.rpf"));
        fs::write(source.path(), b"original source").unwrap();
        fs::write(destination.path(), b"original destination").unwrap();

        let source_stage = stage_archive(source.path());
        let dest_stage = stage_archive(destination.path());
        fs::write(source_stage.path(), b"modified source").unwrap();
        fs::write(dest_stage.path(), b"modified destination").unwrap();

        let locked = OpenOptions::new()
            .read(true)
            .share_mode(0)
            .open(source.path())
            .unwrap();
        let result = commit_cross_archive(
            source.path(),
            destination.path(),
            source_stage,
            dest_stage,
            None,
        );
        drop(locked);

        assert!(matches!(result, Err(RpfErr::Failed(_))));
        assert_eq!(fs::read(source.path()).unwrap(), b"original source");
        assert_eq!(
            fs::read(destination.path()).unwrap(),
            b"original destination"
        );
        drop(source);
        drop(destination);
        fs::remove_dir(directory).unwrap();
    }
}
