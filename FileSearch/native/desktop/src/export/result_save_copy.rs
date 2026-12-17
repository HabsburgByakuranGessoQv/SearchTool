use super::{archive_open::{self, Identity}, desktop_shell, new_guid, package_entry::{plain, safe_relative},
    post, profile_copy::DirectoryBinding, require, result_copies, result_export::{self, Temporary},
    result_shell::{MenuPage, Request}, search_scope::Policy, Command, Peer, Result, SearchWindow, State};
use serde::{Deserialize, Serialize};
use slint::{ComponentHandle, Model};
use std::{fs::{self, File, OpenOptions}, io::{self, Read, Write}, os::windows::fs::OpenOptionsExt,
    path::{Path, PathBuf}, sync::{mpsc, Arc, Mutex, atomic::AtomicBool}, thread};

const BACKUP_PREFIX: &str = ".file-search-original-";

pub(super) fn owns_status(message: &str) -> bool {
    message == "副本已保存。" || message == "保存副本暂不可用，请稍后重试。" ||
        ["保存副本未完成：", "无法保存副本：", "无法准备另存副本："].iter().any(|prefix| message.starts_with(prefix))
}

pub(super) fn begin_action(window: &SearchWindow, message: &str) {
    let status = window.get_status();
    let protected = (owns_status(&status) && status != "副本已保存。") ||
        ["无法准备打开方式：", "未能用所选程序打开：", "无法启动所选程序：", "无法显示打开方式："]
            .iter().any(|prefix| status.starts_with(prefix));
    window.set_owned_dialog_open(true);
    window.invoke_begin_file_action(message.into(), protected);
}

fn exists(path: &Path) -> Result<bool> {
    match plain(path) {
        Ok(metadata) => { require(metadata.is_file(), "请选择副本的文件名，不能替换文件夹。")?; Ok(true) }
        Err(error) if error.downcast_ref::<io::Error>().is_some_and(|error| error.kind() == io::ErrorKind::NotFound) => Ok(false),
        Err(error) => Err(error),
    }
}

fn open(path: &Path, access: u32, share: u32) -> Result<File> {
    Ok(OpenOptions::new().access_mode(access).share_mode(share).custom_flags(0x00200000).open(path)?)
}

pub(super) fn stamp(path: &Path) -> Result<Option<Identity>> {
    if !exists(path)? { return Ok(None); }
    Ok(Some(archive_open::observe(&open(path, 0x80, 7)?, false)?))
}

fn same_path(first: &Path, second: &Path) -> bool {
    first.to_string_lossy().to_lowercase() == second.to_string_lossy().to_lowercase()
}

fn protected(path: &Path, root: &Path) -> bool {
    Path::new(&path.to_string_lossy().to_lowercase()).starts_with(Path::new(&root.to_string_lossy().to_lowercase()))
}

fn name_for_copy(name: &str) -> String {
    match name.rsplit_once('.') {
        Some((stem, extension)) => format!("{stem} - 副本.{extension}"),
        None => format!("{name} - 副本"),
    }
}

fn folder_for(path: &Path, roots: &Roots) -> Result<DirectoryBinding> {
    let parent = path.parent().ok_or("请选择有效的保存位置。")?;
    let name = path.file_name().and_then(|name| name.to_str()).ok_or("请选择副本的文件名。")?;
    require(safe_relative(name) && name.encode_utf16().count() <= 255, "请选择有效的副本文件名。")?;
    let folder = DirectoryBinding::open(parent)?;
    require(!protected(&folder.path, &roots.data) && !protected(&folder.path, &roots.package),
        "请选择软件及数据目录以外的位置。")?;
    if roots.policy.preview() { roots.policy.check_local(&folder.path)?; }
    else { require(folder.path == result_export::qa_directory(&roots.root)?, "请选择测试导出目录。")?; }
    Ok(folder)
}

#[derive(Clone)]
struct Roots { root: PathBuf, data: PathBuf, package: PathBuf, policy: Policy }

struct Selection { row: String, revision: String, request: Request, path: PathBuf, name: String,
    source: Identity, warning: Option<&'static str> }

impl Selection {
    fn current(&self, window: &SearchWindow) -> bool {
        window.get_section() == 0 && window.get_page_revision().as_str() == self.revision &&
            !window.get_exit_pending() && !window.get_exit_preparing() && sole_row(window, &self.row)
    }
}

fn sole_row(window: &SearchWindow, id: &str) -> bool {
    let model = window.get_results();
    let mut selected = model.iter().filter(|row| row.checked);
    selected.next().is_some_and(|row| row.key.as_str() == id) && selected.next().is_none()
}

pub(super) struct Work { selection: Selection, target: PathBuf, approval: Option<Identity>, folder: DirectoryBinding, roots: Roots }

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Recovery { version: u32, target: PathBuf, backup: PathBuf, original: Identity, replacement: Identity }

fn start_recovery(data: &Path, id: &str, record: &Recovery) -> Result<Temporary> {
    let root = data.join("archive-copy-recovery");
    let _data = DirectoryBinding::open(data)?;
    match fs::create_dir(&root) {
        Ok(()) => (),
        Err(error) if error.kind() == io::ErrorKind::AlreadyExists => (),
        Err(error) => return Err(error.into()),
    }
    let root = DirectoryBinding::open(&root)?;
    let mut note = Temporary::create_at(root.path.join(format!("{id}.tmp")))?;
    note.file.write_all(&serde_json::to_vec(record)?)?;
    note.file.sync_all()?;
    note.publish(&root.path.join(format!("{id}.json")))?;
    Ok(note)
}

fn recover_one(path: &Path, id: &str, roots: &Roots) -> Result<Option<String>> {
    let mut record = open(path, 0x80010080, 0)?;
    archive_open::observe(&record, true)?;
    let mut bytes = Vec::new();
    (&mut record).take(16_385).read_to_end(&mut bytes)?;
    require(bytes.len() <= 16_384, "恢复记录超出长度限制。")?;
    let note: Recovery = serde_json::from_slice(&bytes)?;
    let folder = folder_for(&note.target, roots)?;
    let backup = folder.path.join(format!("{BACKUP_PREFIX}{id}.tmp"));
    require(note.version == 1 && same_path(&note.backup, &backup) &&
        !same_path(&note.target, &backup), "恢复记录中的文件路径无效。")?;
    let target = stamp(&note.target)?;
    if !exists(&backup)? {
        if !target.is_some_and(|current| current.same_file(&note.original) || current.same_file(&note.replacement)) {
            return Ok(Some(format!("请检查保存位置：{}", note.target.display())));
        }
    } else {
        let previous = open(&backup, 0x10080, 1)?;
        if !archive_open::observe(&previous, false)?.same_content_stamp(&note.original) {
            return Ok(Some(format!("原文件备份需要检查：{}", backup.display())));
        }
        if target.is_some() { return Ok(Some(format!("原文件保留在：{}", backup.display()))); }
        result_export::rename_handle(&previous, &note.target)?;
    }
    archive_open::remove_owned(&record)?;
    Ok(None)
}

fn recover(roots: &Roots) -> Result<Vec<String>> {
    let _data = DirectoryBinding::open(&roots.data)?;
    let directory = roots.data.join("archive-copy-recovery");
    match plain(&directory) {
        Ok(_) => (),
        Err(error) if error.downcast_ref::<io::Error>().is_some_and(|error| error.kind() == io::ErrorKind::NotFound) => return Ok(Vec::new()),
        Err(error) => return Err(error),
    }
    let _directory = DirectoryBinding::open(&directory)?;
    let mut notices = Vec::new();
    let records = fs::read_dir(&directory)?.filter(|entry| entry.as_ref().is_err() ||
        entry.as_ref().is_ok_and(|entry| entry.path().extension().is_some_and(|ext| ext == "json")));
    for (index, entry) in records.take(257).enumerate() {
        if index == 256 {
            notices.push("未完成的文件保存记录较多，请检查软件数据目录。".into());
            break;
        }
        let entry = entry?;
        let name = entry.file_name();
        let id = name.to_str().and_then(|name| name.strip_suffix(".json"));
        let valid = id.filter(|id| id.len() == 32 &&
            id.bytes().all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte)));
        match valid.map(|id| recover_one(&entry.path(), id, roots)) {
            Some(Ok(None)) => (),
            Some(Ok(Some(message))) => notices.push(message),
            _ => notices.push("有一项未完成的文件保存需要检查，恢复记录保留在软件数据目录。".into()),
        }
    }
    Ok(notices)
}

pub(super) fn replace(data: &Path, target: &Path, folder: &DirectoryBinding, staged: &mut Temporary,
    approved: &Identity, before_publish: impl FnOnce() -> Result<()>) -> Result<()> {
    let previous = open(target, 0x10080, 1).map_err(|error| format!("无法确认原目标文件，请重新选择。{error}"))?;
    let original = archive_open::observe(&previous, false)?;
    require(&original == approved, "目标文件已变化，请重新选择并确认保存位置。")?;
    let id = new_guid()?;
    let backup = folder.path.join(format!("{BACKUP_PREFIX}{id}.tmp"));
    let mut journal = start_recovery(data, &id, &Recovery { version: 1, target: target.to_owned(),
        backup: backup.clone(), original, replacement: archive_open::observe(&staged.file, true)? })?;
    if let Err(error) = result_export::rename_handle(&previous, &backup) {
        journal.remove().map_err(|cleanup| format!("{error}；恢复记录未能清理：{cleanup}"))?;
        return Err(error);
    }
    if let Err(error) = before_publish().and_then(|()| staged.publish(target)) {
        if result_export::rename_handle(&previous, target).is_err() {
            return Err(format!("保存未完成，原目标文件保留在“{}”，请检查后恢复。{error}", backup.display()).into());
        }
        journal.remove().map_err(|cleanup| format!("{error}；恢复记录未能清理：{cleanup}"))?;
        return Err(error);
    }
    archive_open::remove_owned(&previous).map_err(|error| format!("文件已保存，原目标文件仍保留在“{}”：{error}", backup.display()))?;
    journal.remove().map_err(|error| format!("文件已保存，恢复记录未能清理：{error}"))?;
    Ok(())
}

impl Work {
    fn save(&self, peer: &mut Peer, state: &State) -> Result<()> {
        require(state.accepts_page(&self.selection.revision), "结果已刷新，请重新选择。")?;
        let visible = state.selection.clipboard_items(&state.items, false)?;
        let [item] = visible.as_slice() else { return Err("请在本页选择一个文件。".into()); };
        require(item.id == self.selection.row, "所选结果已变化，请重新选择。")?;
        let folder = folder_for(&self.target, &self.roots)?;
        require(folder.identity() == self.folder.identity(), "保存目录已变化，请重新选择。")?;
        let path = self.selection.request.copy_source(&self.roots.root, &self.roots.policy)?;
        require(!same_path(path, &self.target), "副本不能覆盖原文件，请另选名称或位置。")?;
        let _parent = DirectoryBinding::open(path.parent().ok_or("原文件位置不可用。")?)?;
        let mut source = open(path, 0x80000000, 1)?;
        let observed = archive_open::observe(&source, false)?;
        require(!self.approval.is_some_and(|target| observed.same_file(&target)),
            "副本不能覆盖原文件，请另选名称或位置。")?;
        require(observed == self.selection.source, "文件已变化，请重新选择后再保存副本。")?;
        require(stamp(&self.target)? == self.approval, "目标文件已变化，请重新选择并确认保存位置。")?;
        let mut staged = Temporary::create_at(self.folder.path.join(format!(".file-search-copy-{}.tmp", new_guid()?)))?;
        let save = (|| -> Result<()> {
            if self.selection.request.is_contained() {
                let row = item.member_copy.as_deref().ok_or("内部成员身份缺失，请重新查找。")?;
                let frozen = state.frozen_request.as_ref().ok_or("原查找范围暂不可用。")?;
                result_copies::stage_member(peer, &self.roots.root, &self.roots.policy, frozen, row,
                    &mut staged.file, &AtomicBool::new(false))?;
            } else {
                let length = source.metadata()?.len();
                let copied = io::copy(&mut source, &mut staged.file)?;
                require(copied == length && archive_open::observe(&source, false)? == observed, "源文件在复制期间发生变化。")?;
            }
            staged.file.sync_all()?;
            if let Some(approved) = &self.approval {
                require(!observed.same_file(approved), "副本不能覆盖原文件，请另选名称或位置。")?;
                replace(&self.roots.data, &self.target, &self.folder, &mut staged, approved, || Ok(()))
            } else { staged.publish(&self.target) }
        })();
        if let Err(error) = save {
            if !staged.is_published() {
                staged.remove().map_err(|cleanup| format!("{error}；副本暂存文件未能清理：{cleanup}"))?;
            }
            return Err(error);
        }
        Ok(())
    }

    pub(super) fn run(self, peer: &mut Peer, state: &State, window: &slint::Weak<SearchWindow>) {
        let result = self.save(peer, state).map_err(|error| format!("保存副本未完成：{error}"));
        post(window, move |window| {
            let current = self.selection.current(&window);
            window.invoke_end_file_action(if current && result.is_ok() { "副本已保存。".into() } else { "".into() });
            if let Err(message) = result { window.set_status(message.into()); }
        });
    }
}

pub(super) fn release(window: &slint::Weak<SearchWindow>) {
    post(window, |window| window.invoke_end_file_action("".into()));
}

#[derive(Clone)]
struct SaveCopy {
    window: slint::Weak<SearchWindow>,
    page: Arc<Mutex<MenuPage>>,
    jobs: mpsc::SyncSender<Command>,
    roots: Roots,
    pending: Arc<Mutex<Option<Selection>>>,
}

impl SaveCopy {
    fn begin(&self) {
        let Some(window) = self.window.upgrade() else { return };
        if window.get_owned_dialog_open() || window.get_section() != 0 || !window.get_result_selection_available() ||
            !window.get_result_menu_can_choose_program() || window.get_exit_pending() || window.get_exit_preparing() { return; }
        let revision = window.get_page_revision().to_string();
        let row = window.get_result_menu_target().to_string();
        if window.get_result_menu_revision().as_str() != revision || !sole_row(&window, &row) { return; }
        let Some(request) = self.page.lock().ok().and_then(|page| page.file_request(&revision, &row)) else { return };
        let Some(row_name) = window.get_results().iter().find(|item| item.key.as_str() == row).map(|item| item.name) else { return };
        begin_action(&window, "正在准备另存副本，保存窗口可以取消。");
        let owner = self.clone();
        let task = thread::Builder::new().spawn(move || {
            let selection = (|| -> Result<_> {
                let path = request.copy_source(&owner.roots.root, &owner.roots.policy)?.to_owned();
                let input = open(&path, 0x80, 7)?;
                let source = archive_open::observe(&input, false)?;
                let warning = request.source_warning(&input.metadata()?);
                let name = if request.is_contained() {
                    archive_open::file_name(row_name.as_str())
                }
                    else { path.file_name().and_then(|name| name.to_str()).ok_or("无法生成默认副本名称。")?.to_owned() };
                Ok(Selection { row, revision, request, path, name: name_for_copy(&name), source, warning })
            })().map_err(|error| error.to_string());
            post(&owner.window.clone(), move |window| owner.ready(&window, selection));
        });
        if let Err(error) = task { Self::finish(&window, format!("无法准备另存副本：{error}")); }
    }

    fn ready(&self, window: &SearchWindow, selection: std::result::Result<Selection, String>) {
        let result = (|| -> Result<()> {
            let selection = selection?;
            if !selection.current(window) { window.invoke_end_file_action("".into()); return Ok(()); }
            if let Some(warning) = selection.warning {
                if !desktop_shell::confirm_owned(window.window(), "文件操作", warning, false)? {
                    window.invoke_end_file_action("".into());
                    return Ok(());
                }
            }
            if !selection.current(window) { window.invoke_end_file_action("".into()); return Ok(()); }
            let parent = selection.path.parent().ok_or("原文件位置不可用。")?.to_string_lossy().into_owned();
            let name = selection.name.clone();
            *self.pending.lock().unwrap() = Some(selection);
            window.invoke_pick_result_copy(parent.into(), name.into());
            Ok(())
        })();
        if let Err(error) = result { Self::finish(window, format!("无法准备另存副本：{error}")); }
    }

    fn picked(&self, target: &str, failure: &str) {
        let Some(window) = self.window.upgrade() else { return };
        let selection = self.pending.lock().unwrap().take();
        if target.is_empty() { Self::finish(&window, failure.into()); return; }
        let Some(mut selection) = selection.filter(|item| item.current(&window)) else { Self::finish(&window, "结果已变化，请重新选择。".into()); return };
        let prepared = (|| -> Result<_> {
            let target = PathBuf::from(target);
            let folder = folder_for(&target, &self.roots)?;
            require(!same_path(&target, &selection.path), "副本不能覆盖原文件，请另选名称或位置。")?;
            let approval = stamp(&target)?;
            if let Some(approved) = &approval {
                require(!selection.source.same_file(approved), "副本不能覆盖原文件，请另选名称或位置。")?;
                let name = target.file_name().unwrap_or_default().to_string_lossy();
                if !desktop_shell::confirm_with_default_no(window.window(), "确认替换", &format!("“{name}”已存在，是否替换？"))? { return Ok(None); }
            }
            if !selection.current(&window) { return Ok(None); }
            if !selection.request.is_contained() {
                let Some(latest) = crate::result_shell::reconfirm_source(selection.source, || {
                    let path = selection.request.copy_source(&self.roots.root, &self.roots.policy)?;
                    let source = stamp(path)?.ok_or("原文件已移动或删除。")?;
                    require(!approval.is_some_and(|target| source.same_file(&target)),
                        "副本不能覆盖原文件，请另选名称或位置。")?;
                    Ok(source)
                }, || Ok(selection.current(&window) && desktop_shell::confirm_owned(window.window(),
                    "文件操作", selection.request.changed_warning(), false)? && selection.current(&window)))?
                    else { return Ok(None); };
                selection.source = latest;
            }
            if !selection.current(&window) { return Ok(None); }
            Ok(Some(Work { selection, target, approval, folder, roots: self.roots.clone() }))
        })();
        match prepared {
            Ok(Some(work)) => {
                if self.jobs.try_send(Command::SaveResultCopy(work)).is_ok() { window.invoke_update_file_action("正在保存副本，请稍候。".into()); }
                else { Self::finish(&window, "保存副本暂不可用，请稍后重试。".into()); }
            }
            Ok(None) => Self::finish(&window, String::new()),
            Err(error) => Self::finish(&window, format!("无法保存副本：{error}")),
        }
    }

    fn finish(window: &SearchWindow, message: String) {
        window.invoke_end_file_action("".into());
        if !message.is_empty() { window.set_status(message.into()); }
    }
}

fn present_recovery_notice(window: SearchWindow, message: String) {
    if window.get_exit_pending() || window.get_exit_preparing() {
        window.set_status(message.into());
        return;
    }
    let weak = window.as_weak();
    if window.get_owned_dialog_open() {
        slint::Timer::single_shot(std::time::Duration::from_millis(200), move || {
            if let Some(window) = weak.upgrade() { present_recovery_notice(window, message); }
        });
        return;
    }
    let owner = (|| -> Result<isize> {
        if !window.window().is_visible() { desktop_shell::show_main_window_in_work_area(&window)?; }
        Ok(desktop_shell::main_hwnd(&window)?.0 as isize)
    })();
    let Ok(owner) = owner else { window.set_status(message.into()); return };
    window.set_owned_dialog_open(true);
    let fallback = message.clone();
    let started = thread::Builder::new().spawn(move || {
        let shown = desktop_shell::show_save_recovery(owner, &message).is_ok();
        post(&weak, move |window| {
            window.set_owned_dialog_open(false);
            if !shown { window.set_status(message.into()); }
        });
    });
    if started.is_err() {
        window.set_owned_dialog_open(false);
        window.set_status(fallback.into());
    }
}

pub(super) fn wire(window: &SearchWindow, page: Arc<Mutex<MenuPage>>, jobs: mpsc::SyncSender<Command>,
    root: PathBuf, data: PathBuf, package: PathBuf, policy: Policy) -> impl FnOnce() {
    let owner = SaveCopy { window: window.as_weak(), page, jobs, roots: Roots { root, data, package, policy }, pending: Arc::default() };
    let recovery_window = owner.window.clone();
    let recovery_roots = owner.roots.clone();
    let begin = owner.clone();
    window.on_begin_result_save_copy(move || begin.begin());
    window.on_result_copy_path(move |target, failure| owner.picked(target.as_str(), failure.as_str()));
    move || {
        thread::spawn(move || {
            let notices = recover(&recovery_roots)
                .unwrap_or_else(|_| vec!["无法检查未完成的文件保存，请检查软件数据目录。".into()]);
            if notices.is_empty() { return; }
            let mut message = notices[..notices.len().min(3)].join("\r\n");
            if notices.len() > 3 { message.push_str("\r\n还有其他未完成的保存，请检查软件数据目录。"); }
            post(&recovery_window, move |window| present_recovery_notice(window, message));
        });
    }
}
