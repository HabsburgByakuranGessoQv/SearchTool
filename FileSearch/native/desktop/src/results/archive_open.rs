use super::{field, new_guid, package_entry::{hex, plain, safe_relative, sha256}, profile_copy::DirectoryBinding,
    require, result_copies, result_export::{cancelled, Temporary}, search_scope::Policy, Peer, Result};
use chrono::{DateTime, TimeDelta, Utc};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::{fs::{self, File, OpenOptions}, io::{Read, Write}, os::windows::{fs::OpenOptionsExt, io::AsRawHandle},
    path::{Path, PathBuf}, sync::atomic::AtomicBool};
use windows::Win32::{Foundation::HANDLE, Storage::FileSystem::{BY_HANDLE_FILE_INFORMATION, FILE_BASIC_INFO,
    FILE_DISPOSITION_INFO, FileBasicInfo, FileDispositionInfo, GetFileInformationByHandle, GetFileInformationByHandleEx,
    SetFileInformationByHandle}};

const DIRECTORY_ATTRIBUTE: u32 = 0x10;
const BAD_ATTRIBUTES: u32 = 0x400 | 0x1000 | 0x4000 | 0x40000 | 0x400000;
const RECORD_PREFIX: &str = ".file-search-open-";

#[derive(Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub(super) struct Identity { volume: u32, index_high: u32, index_low: u32, size_high: u32, size_low: u32,
    write_high: i32, write_low: i32, change_time: i64 }

impl Identity {
    pub(super) fn known_volume(&self) -> bool { self.volume != 0 }

    pub(super) fn same_file(&self, other: &Self) -> bool {
        (self.volume, self.index_high, self.index_low) == (other.volume, other.index_high, other.index_low)
    }

    pub(super) fn same_content_stamp(&self, other: &Self) -> bool {
        self.same_file(other) && (self.size_high, self.size_low, self.write_high, self.write_low) ==
            (other.size_high, other.size_low, other.write_high, other.write_low)
    }
}

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Ownership { version: u32, id: String, file_name: String, identity: Identity, length: u64,
    sha256: String, created_utc: String }

pub(super) fn observe(file: &File, single_link: bool) -> Result<Identity> {
    observe_item(file, single_link, false)
}

pub(super) fn observe_directory(file: &File) -> Result<Identity> {
    observe_item(file, false, true)
}

fn observe_item(file: &File, single_link: bool, directory: bool) -> Result<Identity> {
    let handle = HANDLE(file.as_raw_handle());
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    let mut basic = FILE_BASIC_INFO::default();
    unsafe {
        GetFileInformationByHandle(handle, &mut info)?;
        GetFileInformationByHandleEx(handle, FileBasicInfo, (&mut basic as *mut FILE_BASIC_INFO).cast(),
            std::mem::size_of::<FILE_BASIC_INFO>() as u32)?;
    }
    let kind_matches = (info.dwFileAttributes & DIRECTORY_ATTRIBUTE != 0) == directory;
    require(kind_matches && (!single_link || info.nNumberOfLinks == 1) &&
        info.dwFileAttributes & BAD_ATTRIBUTES == 0 && (info.nFileIndexHigh != 0 || info.nFileIndexLow != 0),
        if directory { "无法确认文件夹的身份。" } else { "无法确认普通文件的身份。" })?;
    Ok(Identity { volume: info.dwVolumeSerialNumber, index_high: info.nFileIndexHigh, index_low: info.nFileIndexLow,
        size_high: info.nFileSizeHigh, size_low: info.nFileSizeLow, write_high: info.ftLastWriteTime.dwHighDateTime as i32,
        write_low: info.ftLastWriteTime.dwLowDateTime as i32, change_time: basic.ChangeTime })
}

fn inspect(file: &File) -> Result<Identity> { observe(file, true) }

pub(super) fn file_name(name: &str) -> String {
    let cleaned: String = name.chars().map(|c| {
        if c.is_control() || matches!(c, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*') { '_' } else { c }
    }).collect();
    let name = limit_member_name(cleaned.trim_end_matches([' ', '.']));
    let stem = name.split('.').next().unwrap_or_default().trim_end_matches(' ');
    if !safe_relative(&name) || stem.eq_ignore_ascii_case("CLOCK$") {
        limit_member_name(&format!("_{name}"))
    } else {
        name
    }
}

fn limit_member_name(cleaned: &str) -> String {
    let extension = cleaned.rsplit_once('.').map_or("", |(stem, _)| &cleaned[stem.len()..]);
    let extension_len = extension.encode_utf16().count();
    let keep = if extension_len < 180 { 180 - extension_len } else { 180 };
    let mut units = 0;
    let prefix: String = cleaned.chars().take_while(|c| {
        units += c.len_utf16();
        units <= keep
    }).collect();
    let name = if cleaned.encode_utf16().count() <= 180 { cleaned.to_owned() }
        else if keep < 180 { format!("{prefix}{extension}") } else { prefix };
    let name = name.trim_end_matches([' ', '.']);
    if name.trim().is_empty() { "内部文件".to_owned() } else { name.to_owned() }
}

#[test]
fn member_names_recheck_device_stems_and_utf16_after_prefixing() {
    for stem in ["clock$", "CONIN$", "Com¹", "LPT0", "aux "] {
        assert_eq!(file_name(&format!("{stem}.txt")), format!("_{stem}.txt"));
    }
    assert_eq!(file_name("　"), "内部文件");
    assert_eq!(file_name("文/件?.txt ."), "文_件_.txt");
    let long = file_name(&format!("NUL.{}.txt", "😀".repeat(100)));
    assert!(long.starts_with("_NUL.") && long.ends_with(".txt"));
    assert!(long.encode_utf16().count() <= 180 && !long.contains('�'));
}

pub(super) struct Staged { path: PathBuf, record: PathBuf, pinned: File, identity: Identity, directory: DirectoryBinding }

impl Staged {
    pub(super) fn path(&self) -> Result<&Path> {
        require(self.pinned.metadata()?.permissions().readonly() && inspect(&self.pinned)? == self.identity,
            "临时副本已变化，请重新打开。")?;
        Ok(&self.path)
    }

    pub(super) fn discard(self) -> Result<()> {
        drop(self.pinned);
        clean_one(&self.record, &self.directory.path, Utc::now())
    }
}

pub(super) fn prepare(peer: &mut Peer, root: &Path, data: &Path, policy: &Policy, request: &Value,
    row: &Value, cancel: &AtomicBool) -> Result<Staged>
{
    let directory = data.join("archive-open");
    let _base = DirectoryBinding::open(data)?;
    match fs::create_dir(&directory) {
        Ok(()) => (),
        Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => (),
        Err(error) => return Err(error.into()),
    }
    let binding = DirectoryBinding::open(&directory)?;
    let id = new_guid()?;
    let name = format!("{id}-{}", file_name(field(row, "name")?));
    require(safe_relative(&name), "无法生成可打开的文件名。")?;
    let path = directory.join(&name);
    let record = directory.join(format!("{RECORD_PREFIX}{id}.json"));
    let mut temporary = Temporary::create_at(directory.join(format!("{RECORD_PREFIX}{id}.tmp")))?;
    let mut ownership = None;
    let result = (|| -> Result<Identity> {
        let (length, digest) = result_copies::stage_member(peer, root, policy, request, row, &mut temporary.file, cancel)?;
        temporary.file.sync_all()?;
        cancelled(cancel)?;
        let note = Ownership { version: 1, id: id.clone(), file_name: name, identity: inspect(&temporary.file)?,
            length, sha256: digest, created_utc: Utc::now().to_rfc3339_opts(chrono::SecondsFormat::Millis, true) };
        let mut note_file = Temporary::create_at(directory.join(format!("{RECORD_PREFIX}{id}.record-tmp")))?;
        note_file.file.write_all(&serde_json::to_vec(&note)?)?;
        note_file.file.sync_all()?;
        note_file.publish(&record)?;
        ownership = Some(note_file);
        temporary.publish(&path)?;
        set_readonly(&temporary.file, true)?;
        inspect(&temporary.file)
    })();
    let identity = match result {
        Ok(identity) => identity,
        Err(error) => {
            let removal = set_readonly(&temporary.file, false).and_then(|()| temporary.remove());
            if let Err(cleanup) = removal { return Err(format!("{error}；临时副本清理尚未确认：{cleanup}").into()); }
            if let Some(mut note) = ownership { note.remove().map_err(|cleanup| format!("{error}；副本归属记录清理尚未确认：{cleanup}"))?; }
            return Err(error);
        }
    };
    drop(temporary);
    drop(ownership);
    let pinned = OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(&path)?;
    let staged = Staged { path, record, pinned, identity, directory: binding };
    staged.path()?;
    Ok(staged)
}

fn set_readonly(file: &File, read_only: bool) -> Result<()> {
    let mut permissions = file.metadata()?.permissions();
    if permissions.readonly() != read_only {
        permissions.set_readonly(read_only);
        file.set_permissions(permissions)?;
    }
    Ok(())
}

pub(super) fn remove_owned(file: &File) -> Result<()> {
    let info = FILE_DISPOSITION_INFO { DeleteFile: true.into() };
    unsafe { SetFileInformationByHandle(HANDLE(file.as_raw_handle()), FileDispositionInfo,
        (&info as *const FILE_DISPOSITION_INFO).cast(), std::mem::size_of::<FILE_DISPOSITION_INFO>() as u32)?; }
    Ok(())
}

fn read_owned(path: &Path) -> Result<File> {
    let file = OpenOptions::new().access_mode(0x80010180).share_mode(0).custom_flags(0x00200000).open(path)?;
    inspect(&file)?;
    Ok(file)
}

fn clean_one(path: &Path, root: &Path, before: DateTime<Utc>) -> Result<()> {
    let mut record = read_owned(path)?;
    let mut bytes = Vec::new();
    (&mut record).take(16385).read_to_end(&mut bytes)?;
    require(bytes.len() <= 16384, "临时副本归属记录过大。")?;
    let note: Ownership = serde_json::from_slice(&bytes)?;
    require(note.version == 1 && note.id.len() == 32 && note.id.bytes().all(|c| c.is_ascii_digit() || (b'a'..=b'f').contains(&c)) &&
        path.file_name().and_then(|s| s.to_str()) == Some(format!("{RECORD_PREFIX}{}.json", note.id).as_str()) &&
        safe_relative(&note.file_name) && !note.file_name.contains(['/', '\\']) &&
        note.file_name.starts_with(&format!("{}-", note.id)) &&
        DateTime::parse_from_rfc3339(&note.created_utc)?.with_timezone(&Utc) <= before &&
        note.length <= super::report_transfer::LIMIT && hex(&note.sha256), "临时副本归属记录无效或尚需保留。")?;
    let mut file = read_owned(&root.join(&note.file_name))?;
    let meta = file.metadata()?;
    require(meta.permissions().readonly() && meta.len() == note.length && inspect(&file)?.same_file(&note.identity),
        "临时副本与归属记录不一致。")?;
    require(sha256(&mut file, note.length)?.eq_ignore_ascii_case(&note.sha256), "临时副本摘要不一致。")?;
    set_readonly(&file, false)?;
    if let Err(error) = remove_owned(&file) { let _ = set_readonly(&file, true); return Err(error); }
    remove_owned(&record)
}

pub(super) fn clean(data: &Path) -> Result<()> {
    let path = data.join("archive-open");
    match plain(&path) {
        Err(error) if error.downcast_ref::<std::io::Error>().is_some_and(|error| error.kind() == std::io::ErrorKind::NotFound) => return Ok(()),
        other => { other?; }
    }
    let root = DirectoryBinding::open(&path)?;
    let before = Utc::now() - TimeDelta::days(7);
    for entry in fs::read_dir(&root.path)? {
        let Ok(entry) = entry else { continue };
        if entry.file_name().to_str().is_some_and(|name| name.starts_with(RECORD_PREFIX) && name.ends_with(".json")) {
            let _ = clean_one(&entry.path(), &root.path, before);
        }
    }
    Ok(())
}


// Recheck the live page after the host has finished transferring a member.
// The command worker owns the frozen job throughout the transfer.
pub(super) fn same_selection(ui: &crate::SearchWindow, revision: &str, ids: &[String], gesture: i32) -> bool {
    use slint::Model;
    ui.get_section() == 0 && !ui.get_exit_pending() && !ui.get_exit_preparing()
        && !ui.get_owned_dialog_open() && ui.get_page_revision() == revision
        && ui.get_result_gesture_request() == gesture
        && ui.get_results().iter().filter(|row| row.checked).map(|row| row.key.to_string()).eq(ids.iter().cloned())
}

pub(super) fn current_gesture(weak:&slint::Weak<crate::SearchWindow>,revision:&str,ids:std::sync::Arc<Vec<String>>,gesture:i32)->bool{
    let (send,answer)=std::sync::mpsc::sync_channel(1);
    let revision=revision.to_owned();
    crate::post(weak,move|ui|{
        let _=send.send(same_selection(&ui, &revision, &ids, gesture));
    });
    answer.recv_timeout(std::time::Duration::from_secs(4)).unwrap_or(false)
}

pub(super) fn confirm_open(weak: &slint::Weak<crate::SearchWindow>, revision: &str,
    ids: std::sync::Arc<Vec<String>>, gesture: i32, prompt: String, dialog: crate::result_shell::OpenDialog) -> Result<bool> {
    use slint::ComponentHandle;
    let (send, answer) = std::sync::mpsc::sync_channel(1);
    let revision = revision.to_owned();
    crate::post(weak, move |ui| {
        let current = || same_selection(&ui, &revision, &ids, gesture);
        if !current() { let _ = send.send(Ok(false)); return; }
        use crate::result_shell::OpenDialog;
        let answer = match dialog {
            OpenDialog::Shortcut => crate::desktop_shell::confirm_with_default_no(ui.window(), "确认位置", &prompt),
            OpenDialog::Files => crate::desktop_shell::confirm_owned(ui.window(), "打开文件", &prompt, false),
            OpenDialog::FileAction => crate::desktop_shell::confirm_owned(ui.window(), "文件操作", &prompt, false),
        }
            .map(|accepted| accepted && current()).map_err(|e| e.to_string());
        let _ = send.send(answer);
    });
    Ok(answer.recv().map_err(|_| "无法显示打开确认，请稍后重试。")??)
}

pub(super) fn validate_binding(row:&Value,job:&str,id:&str,sequence:u64)->Result<()>{
    require(row["jobId"]==job && row["id"]==id && row["sequence"]==sequence &&
        row["coverage"].as_str().is_some_and(|coverage|coverage!="Excluded") &&
        row["linkedSource"].is_null() && (row["archiveMember"].is_object() ^ row["mailAttachment"].is_object()),
        "内部文件不可用或已变化，请重新查找。")
}

pub(super) fn open_member(peer:&mut Peer,root:&Path,data:&Path,policy:&Policy,package:&Path,
    state:&crate::State,item:&crate::result_page::Item,still_current:impl Fn()->bool)->Result<()>{
    let row=item.member_copy.as_ref().ok_or("内部成员身份缺失，请重新查找。")?;
    validate_binding(row,state.job.as_deref().ok_or("原任务不可用。")?,&item.id,item.sequence)?;
    let request=state.frozen_request.as_ref().ok_or("原查找范围暂不可用。")?;
    require(still_current(),"所选项目已变化，请重新选择。")?;
    let staged=prepare(peer,root,data,policy,request,row,&AtomicBool::new(false))?;
    if !still_current(){
        staged.discard()?;
        return Err("所选项目已变化，已取消打开。".into());
    }
    let receipt=crate::result_shell::exchange("open",serde_json::json!({"path":staged.path()?}),package)?;
    crate::evidence(root,"result-shell",&serde_json::json!({"action":"openMember","itemId":item.id,
        "jobId":state.job,"sequence":item.sequence,"helperPid":receipt["helperProcessId"]}))
}

#[test]
fn member_dispatch_binds_job_item_sequence_and_coverage(){
    let original=serde_json::json!({"jobId":"one","id":"file","sequence":7,"coverage":"Complete","archiveMember":{}});
    assert!(validate_binding(&original,"one","file",7).is_ok());
    for (field,value) in [("jobId",serde_json::json!("two")),("id",serde_json::json!("other")),
        ("sequence",serde_json::json!(8)),("coverage",serde_json::json!("Excluded")),
        ("linkedSource",serde_json::json!({})),("mailAttachment",serde_json::json!({}))]{
        let mut row=original.clone();
        row[field]=value;
        assert!(validate_binding(&row,"one","file",7).is_err());
    }
}