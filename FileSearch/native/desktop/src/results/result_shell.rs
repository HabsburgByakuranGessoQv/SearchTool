use super::{archive_open, desktop_shell, evidence, field, new_guid, package_entry::{plain, safe_relative}, post,
    profile_copy::DirectoryBinding, require, result_page::Item, search_scope::Policy, Result, SearchWindow};
use serde_json::{json, Value};
use slint::{ComponentHandle, Model};
use std::{cell::RefCell, collections::HashMap, fs::OpenOptions, io::{self, Read, Write}, os::windows::{ffi::OsStrExt, fs::{MetadataExt, OpenOptionsExt}, process::CommandExt},
    path::{Component, Path, PathBuf, Prefix}, process::{Child, ChildStdin, Command, Stdio},
    sync::{mpsc, Arc, Mutex, atomic::{AtomicBool, AtomicUsize, Ordering}}, thread, time::{Duration, Instant}};
use windows::{core::{w, BOOL, PCWSTR}, Win32::{Foundation::{HWND, LPARAM}, Globalization::{CompareStringOrdinal, CSTR_EQUAL}, UI::WindowsAndMessaging::{
    AllowSetForegroundWindow, EnumWindows, FindWindowExW, GetClassNameW, GetDlgItem, GetWindowThreadProcessId, IsWindowVisible,
}}};

#[derive(Clone, Copy)]
pub(super) enum Action { Open, Reveal, Properties }

impl Action {
    pub(super) fn command(self) -> &'static str {
        match self { Self::Open => "open", Self::Reveal => "reveal", Self::Properties => "properties" }
    }
}

#[derive(Clone)]
pub(super) struct Target { path: PathBuf, contained: bool, directory: bool, modified: Option<u64>, size: Option<u64>, preview_changed: bool }

impl Target {
    pub(super) fn can_choose_program(&self) -> bool { !self.directory }

    pub(super) fn transfer_metadata(&self) -> Option<(u64, Option<u64>)> {
        if self.directory || self.preview_changed { return None; }
        Some((self.size.filter(|size| *size <= i64::MAX as u64)?, self.modified))
    }

    pub fn path_cost(&self) -> usize { self.path.as_os_str().as_encoded_bytes().len() }

    pub(super) fn from_row(row: &Value, path: &str) -> Option<Self> {
        Self::parse(row, path, false)
    }

    fn parse(row: &Value, path: &str, reveal_container: bool) -> Option<Self> {
        let archive = !row["archiveMember"].is_null();
        let attachment = !row["mailAttachment"].is_null();
        if !row["linkedSource"].is_null() || archive && attachment ||
            (row["coverage"] == "Excluded" && !(reveal_container && (archive || attachment))) {
            return None;
        }
        let path = PathBuf::from(path);
        let mut parts = path.components();
        if !matches!(parts.next(), Some(Component::Prefix(p)) if matches!(p.kind(), Prefix::Disk(_))) ||
            parts.next() != Some(Component::RootDir) ||
            !parts.all(|p| matches!(p, Component::Normal(name) if name.to_str().is_some_and(safe_relative))) {
            return None;
        }
        let directory = row["isDirectory"] == true;
        let modified = (|| {
            let stamped = chrono::DateTime::parse_from_rfc3339(row["modified"].as_str()?).ok()?;
            let seconds = u64::try_from(stamped.timestamp().checked_add(11_644_473_600)?).ok()?;
            seconds.checked_mul(10_000_000)?.checked_add(u64::from(stamped.timestamp_subsec_nanos() / 100))
        })();
        let preview_changed = row["reason"].as_str().is_some_and(|reason| reason.starts_with("读取时文件发生变化，请重新检查。"));
        Some(Self { path, contained: archive || attachment, directory, modified, size: row["size"].as_u64(), preview_changed })
    }

    fn checked(&self, action: Action, root: &Path, policy: &Policy) -> Result<&Path> {
        require(!self.contained || matches!(action, Action::Reveal),
            "内部成员可用原文预览或另存副本打开")?;
        let parent = self.path.parent().unwrap_or(&self.path);
        if policy.preview() {
            policy.check_local(parent)?;
            if plain(&self.path).is_ok_and(|metadata| metadata.is_dir()) {
                policy.check_local(&self.path)?;
            }
        } else {
            require(self.path.starts_with(root.join("files")), "结果不在专用测试文件目录内")?;
            DirectoryBinding::open(if self.path == root.join("files") { &self.path } else { parent })?;
        }
        match plain(&self.path) {
            Ok(_) => (),
            Err(error) if matches!(action, Action::Reveal) &&
                error.downcast_ref::<io::Error>().is_some_and(|e| e.kind() == io::ErrorKind::NotFound) => (),
            Err(error) => return Err(error),
        }
        Ok(&self.path)
    }

    pub(super) fn drag_path(&self, root: &Path, policy: &Policy) -> Result<String> {
        let path = self.checked(Action::Open, root, policy)?;
        let metadata = plain(path)?;
        require(metadata.is_dir() == self.directory && self.modified == Some(metadata.last_write_time())
            && (self.directory || self.size == Some(metadata.len())), "文件已变化，请重新检查后再拖出。")?;
        Ok(path.to_str().ok_or("文件位置包含无法识别的文字。")?.to_owned())
    }

    pub(super) fn clipboard_path(&self, root: &Path, policy: &Policy) -> Result<String> {
        let path = self.checked(Action::Open, root, policy)?;
        let metadata = plain(path)?;
        require(metadata.is_dir() == self.directory &&
            (!self.directory || self.modified == Some(metadata.last_write_time())), "项目已变化，请刷新后重新选择。")?;
        Ok(path.to_str().ok_or("文件位置包含无法识别的文字。")?.to_owned())
    }

    pub(super) fn original_path(&self, root: &Path, policy: &Policy) -> Result<String> {
        require(self.contained, "本页未选择内部文件。")?;
        let path = self.checked(Action::Reveal, root, policy)?;
        Ok(path.to_str().ok_or("原文件位置包含无法识别的文字。")?.to_owned())
    }
}

#[derive(Clone)]
pub(super) struct Request {
    name: String,
    target: Target,
    id: String,
    job: Option<String>,
    sequence: u64,
}

impl Request {
    pub(super) fn is_contained(&self) -> bool { self.target.contained }

    pub(super) fn copy_source(&self, root: &Path, policy: &Policy) -> Result<&Path> {
        let action = if self.is_contained() { Action::Reveal } else { Action::Open };
        let path = self.target.checked(action, root, policy)?;
        require(!self.target.directory && plain(path)?.is_file(), "另存副本只适用于文件。")?;
        Ok(path)
    }

    pub(super) fn changed_warning(&self) -> &'static str {
        if self.target.preview_changed { "文件或读取结果已变化，是否使用当前文件？" }
        else { "文件已变化，是否使用当前文件？" }
    }

    pub(super) fn source_warning(&self, metadata: &std::fs::Metadata) -> Option<&'static str> {
        if self.is_contained() { return None; }
        if self.target.preview_changed { return Some("文件或读取结果已变化，是否使用当前文件？"); }
        match (self.target.size, self.target.modified) {
            (Some(size), Some(modified)) if metadata.len() == size && metadata.last_write_time() == modified => None,
            (Some(_), Some(_)) => Some("文件已变化，是否使用当前文件？"),
            _ => Some("无法确认文件是否变化，是否使用当前文件？"),
        }
    }

    pub(super) fn from_item(item: &Item, job: Option<&str>) -> Option<Self> {
        Some(Self { name: item.name.clone(), target: item.shell.clone()?, id: item.id.clone(), job: job.map(str::to_owned), sequence: item.sequence })
    }

    pub(super) fn run(self, action: Action, root: &Path, policy: &Policy, package: &Path) -> Result<()> {
        let mut receipt = run(&self.target, action, root, policy, package)?;
        receipt["itemId"] = json!(self.id);
        receipt["jobId"] = json!(self.job);
        receipt["sequence"] = json!(self.sequence);
        evidence(root, "result-shell", &receipt)
    }

    pub(super) fn choose_program_source(&self, root: &Path, policy: &Policy) -> Result<&Path> {
        require(!self.is_contained() && self.target.can_choose_program(), "请在本页选择一个普通文件。")?;
        let path = self.target.checked(Action::Open, root, policy)?;
        require(plain(path)?.is_file(), "文件已变化，请刷新后重新选择。")?;
        Ok(path)
    }
}

#[derive(Default)]
pub(super) struct MenuPage {
    revision: String,
    requests: HashMap<String, Request>,
    snippet_targets: HashMap<String, super::result_density::Target>,
    pub(super) thumbnail_scope: Option<(i32, super::result_thumbnails::Snapshot)>,
}

impl MenuPage {
    pub(super) fn replace(&mut self, revision: &str, items: &[Item], job: Option<&str>) {
        self.revision = revision.to_owned();
        self.thumbnail_scope = None;
        self.requests = items.iter().filter_map(|item| {
            Request::from_item(item, job).map(|request| (item.id.clone(), request))
        }).collect();
        self.snippet_targets = items.iter().map(|item| (item.id.clone(),item.snippet_source.clone())).collect();
    }

    pub(super) fn snippets(&self, revision: &str, ids: &[String], mode: super::result_density::Mode)
        -> Result<Vec<super::result_density::Target>> {
        require(self.revision == revision && !revision.is_empty(), "结果已刷新，请重新选择文件。")?;
        require(ids.len() <= 32, "片段只读取有限的可见行。")?;
        let mut seen=std::collections::HashSet::new();
        ids.iter().map(|id| {
            require(seen.insert(id), "可见结果包含重复项。")?;
            Ok(self.snippet_targets.get(id).ok_or("可见结果已变化，请刷新。")?.for_mode(mode))
        }).collect()
    }

    pub(super) fn file_request(&self, revision: &str, id: &str) -> Option<Request> {
        if self.revision != revision { return None; }
        self.requests.get(id).filter(|request| request.target.can_choose_program()).cloned()
    }

    fn context_requests(&self, revision: &str, ids: &[String]) -> Result<Vec<Request>> {
        require(self.revision == revision, "结果已刷新，请重新选择文件。")?;
        require(!ids.is_empty(), "请先选择文件或文件夹。")?;
        require(ids.len() <= 64, "系统菜单每次最多选择64项。")?;
        let selection = ids.iter().map(|id| self.requests.get(id).ok_or("所选项目的位置不可用。"))
            .collect::<std::result::Result<Vec<_>, _>>()?;
        let parent = selection[0].target.path.parent();
        let mut paths: Vec<Vec<u16>> = Vec::with_capacity(selection.len());
        for request in &selection {
            require(!request.is_contained(), "压缩包或邮件内的文件不能使用系统更多菜单。")?;
            let path = &request.target.path;
            require(selection.len() == 1 || parent.is_some() && path.parent() == parent,
                "系统更多菜单的多选项目必须位于同一文件夹；跨文件夹请使用常用操作或分别选择。")?;
            let spelling = path.as_os_str().encode_wide().collect::<Vec<_>>();
            require(spelling.len() <= 32760, "系统菜单仅接受本机完整路径。")?;
            require(!paths.iter().any(|seen| unsafe { CompareStringOrdinal(seen, &spelling, true) } == CSTR_EQUAL),
                "系统菜单选择包含重复或大小写歧义路径。")?;
            paths.push(spelling);
        }
        Ok(selection.into_iter().cloned().collect())
    }
}

struct ContextSelection {
    revision: String,
    gesture: i32,
    ids: Vec<String>,
}

impl ContextSelection {
    fn current(&self, ui: &SearchWindow) -> bool {
        !ui.get_exit_pending() && !ui.get_exit_preparing() && ui.get_section() == 0 && ui.get_result_preview_available()
            && ui.get_page_revision().as_str() == self.revision && ui.get_result_gesture_request() == self.gesture
            && ui.get_results().iter().filter(|row| row.checked).map(|row| row.key.to_string())
                .eq(self.ids.iter().cloned())
    }

    fn confirm(self: &Arc<Self>, weak: &slint::Weak<SearchWindow>, closing: &AtomicBool,
        warning: Option<&'static str>) -> Result<bool> {
        let (send, wait) = mpsc::sync_channel(1);
        let selection = self.clone();
        post(weak, move |ui| {
            let approved = (|| -> Result<bool> {
                if !selection.current(&ui) { return Ok(false); }
                if let Some(message) = warning {
                    if !desktop_shell::confirm_owned(ui.window(), "文件操作", message, false)? {
                        return Ok(false);
                    }
                }
                Ok(selection.current(&ui))
            })();
            let _ = send.send(approved.map_err(|error| error.to_string()));
        });
        while !closing.load(Ordering::Acquire) {
            match wait.recv_timeout(Duration::from_millis(100)) {
                Ok(approved) => return Ok(approved?),
                Err(mpsc::RecvTimeoutError::Disconnected) => break,
                Err(mpsc::RecvTimeoutError::Timeout) => {}
            }
        }
        Ok(false)
    }
}

fn context_stamps(requests: &[Request], root: &Path, policy: &Policy)
    -> Result<Vec<(archive_open::Identity, Option<&'static str>)>> {
    requests.iter().map(|request| {
        let path = request.target.checked(Action::Open, root, policy)?;
        let file = OpenOptions::new().access_mode(0x80).share_mode(7)
            .custom_flags(0x0200_0000 | 0x0020_0000).open(path)?;
        let metadata = file.metadata()?;
        require(metadata.is_dir() == request.target.directory, "所选项目的类型已变化，请重新查找。")?;
        if request.target.directory {
            let warning = (request.target.modified != Some(metadata.last_write_time()))
                .then_some("文件夹已变化或无法确认，是否使用当前文件夹？");
            Ok((archive_open::observe_directory(&file)?, warning))
        } else {
            Ok((archive_open::observe(&file, false)?, request.source_warning(&metadata)))
        }
    }).collect()
}

pub(super) struct MenuActions {
    pub(super) page: Arc<Mutex<MenuPage>>,
    root: PathBuf,
    policy: Policy,
    package: PathBuf,
    running: RefCell<Option<thread::JoinHandle<()>>>,
    closing: Arc<AtomicBool>,
}

impl MenuActions {
    pub(super) fn new(root: PathBuf, policy: Policy, package: PathBuf) -> Self {
        Self { page: Arc::default(), root, policy, package, running: RefCell::default(), closing: Arc::default() }
    }

    pub(super) fn open_original(&self, ui: &SearchWindow, id: &str) {
        let revision = ui.get_page_revision().to_string();
        let selection = Arc::new(ContextSelection {
            revision, gesture: ui.get_result_gesture_request(), ids: vec![id.to_owned()],
        });
        if !selection.current(ui) { return; }
        let request = self.page.lock().ok().and_then(|page| page.file_request(&selection.revision, id));
        let Some(request) = request.filter(Request::is_contained) else {
            ui.set_status("原文件位置不可用，请重新选择。".into());
            return;
        };
        let (root, policy, package) = (self.root.clone(), self.policy.clone(), self.package.clone());
        let (weak, closing) = (ui.as_weak(), self.closing.clone());
        self.start(ui, move || {
            let result = (|| -> Result<()> {
                let observe = || -> Result<_> {
                    let path = request.target.checked(Action::Reveal, &root, &policy)?;
                    let file = OpenOptions::new().access_mode(0x80).share_mode(7)
                        .custom_flags(0x0020_0000).open(path)?;
                    archive_open::observe(&file, false)
                };
                let stamp = observe()?;
                if !selection.confirm(&weak, &closing, None)? { return Ok(()); }
                require(stamp == observe()?, "原文件已变化，请重新查找。")?;
                let path = &request.target.path;
                let receipt = exchange("open", json!({"path":path}), &package)?;
                evidence(&root, "result-shell", &json!({"action":"openOriginal","path":path,
                    "itemId":request.id,"jobId":request.job,"sequence":request.sequence,
                    "helperPid":receipt["helperProcessId"]}))
            })();
            let message = match result {
                Ok(()) => "已交给 Windows 处理".to_owned(),
                Err(error) => format!("系统操作未确认：{error}"),
            };
            post(&weak, move |ui| {
                if selection.current(&ui) { ui.set_status(message.into()); }
            });
        });
    }

    pub(super) fn properties(&self, ui: &SearchWindow, revision: String, ids: Vec<String>) {
        let requests = self.page.lock().ok().and_then(|page| {
            if page.revision != revision { return None; }
            ids.iter().map(|id| page.requests.get(id).filter(|request| !request.is_contained()).cloned())
                .collect::<Option<Vec<_>>>()
        });
        let Some(requests) = requests else {
            ui.set_status("结果已刷新或位置不可用，请重新选择文件。".into());
            return;
        };
        let (root, policy, package) = (self.root.clone(), self.policy.clone(), self.package.clone());
        let weak = ui.as_weak();
        let gesture = ui.get_result_gesture_request();
        self.start(ui, move || {
            let mut message = "已交给 Windows 处理".to_string();
            let total = requests.len();
            for (index, request) in requests.into_iter().enumerate() {
                let (ready, wait) = mpsc::sync_channel(1);
                let revision = revision.clone();
                let ids = ids.clone();
                post(&weak, move |ui| {
                    let current = !ui.get_exit_pending() && !ui.get_exit_preparing() && ui.get_section() == 0
                        && ui.get_page_revision().as_str() == revision && ui.get_result_gesture_request() == gesture
                        && ui.get_results().iter().filter(|row| row.checked)
                            .map(|row| row.key.to_string()).eq(ids);
                    let _ = ready.send(current);
                });
                if wait.recv_timeout(Duration::from_secs(2)) != Ok(true) { return; }
                let name = request.name.clone();
                if let Err(error) = request.run(Action::Properties, &root, &policy, &package) {
                    message = incomplete(&name, "操作", index, total, "项", &error);
                    break;
                }
            }
            post(&weak, move |ui| {
                if !ui.get_exit_pending() && !ui.get_exit_preparing() && ui.get_page_revision().as_str() == revision
                    && ui.get_result_gesture_request() == gesture {
                    ui.set_status(message.into());
                }
            });
        });
    }

    pub(super) fn system_menu_available(&self, revision: &str, ids: &[String]) -> bool {
        self.page.lock().ok().is_some_and(|page| page.context_requests(revision, ids).is_ok())
    }

    pub(super) fn system_menu(&self, ui: &SearchWindow, revision: String, ids: Vec<String>, position: (i32,i32)) {
        let requests = self.page.lock().map_err(|_| "结果页暂不可用。".into())
            .and_then(|page| page.context_requests(&revision, &ids));
        let requests = match requests {
            Ok(requests) => requests,
            Err(error) => { ui.set_status(error.to_string().into()); return; }
        };
        let selection = Arc::new(ContextSelection { revision, gesture: ui.get_result_gesture_request(), ids });
        let (root, policy, package) = (self.root.clone(), self.policy.clone(), self.package.clone());
        let (weak, closing) = (ui.as_weak(), self.closing.clone());
        self.start(ui, move || {
            let result = (|| -> Result<bool> {
                let mut previous = context_stamps(&requests, &root, &policy)?;
                let mut warning = previous.iter().find_map(|(_, warning)| *warning);
                loop {
                    if !selection.confirm(&weak, &closing, warning)? { return Ok(false); }
                    let latest = context_stamps(&requests, &root, &policy)?;
                    if latest == previous { break; }
                    require(requests.len() == 1, "所选项目在准备系统菜单期间发生变化或无法确认，请检查后重新打开菜单。")?;
                    previous = latest;
                    warning = Some("文件已变化，是否使用当前文件？");
                }
                if !selection.confirm(&weak, &closing, None)? { return Ok(false); }
                let pending = selection.clone();
                post(&weak, move |ui| {
                    if pending.current(&ui) { ui.set_status("正在等待系统菜单完成，菜单打开后可按 Esc 关闭。".into()); }
                });
                let paths = requests.iter().map(|request| &request.target.path).collect::<Vec<_>>();
                exchange("contextMenu", json!({"path": paths[0], "paths": paths,
                    "menuPosition": {"x": position.0, "y": position.1}}), &package)?;
                Ok(true)
            })();
            let message = match result {
                Ok(true) => "系统菜单已交给 Windows；具体文件操作结果请以系统窗口为准。".into(),
                Ok(false) => return,
                Err(error) => error.to_string(),
            };
            post(&weak, move |ui| { if selection.current(&ui) { ui.set_status(message.into()); } });
        });
    }

    pub(super) fn active(&self) -> bool {
        self.running.borrow().as_ref().is_some_and(|task| !task.is_finished())
    }

    fn start(&self, ui: &SearchWindow, task: impl FnOnce() + Send + 'static) {
        let mut running = self.running.borrow_mut();
        if running.as_ref().is_some_and(|task| !task.is_finished()) {
            ui.set_status("正在处理上一项文件命令，请稍后再试。".into());
            return;
        }
        if let Some(task) = running.take() { let _ = task.join(); }
        let task = thread::Builder::new().spawn(task);
        match task {
            Ok(task) => *running = Some(task),
            Err(error) => ui.set_status(format!("无法开始系统操作：{error}").into()),
        }
    }
}

impl Drop for MenuActions {
    fn drop(&mut self) {
        self.closing.store(true, Ordering::Release);
        if let Some(task) = self.running.get_mut().take() { let _ = task.join(); }
    }
}

fn reply(stream: &mut impl Read, id: &str, pid: u32, operation: &str) -> Result<Value> {
    let mut header = [0; 4];
    stream.read_exact(&mut header)?;
    let size = u32::from_le_bytes(header) as usize;
    require((1..=64 * 1024).contains(&size), "系统操作响应长度无效")?;
    let mut bytes = vec![0; size];
    stream.read_exact(&mut bytes)?;
    let response: Value = serde_json::from_slice(&bytes)?;
    require(response["requestId"] == id, "系统操作响应身份不一致")?;
    if response["ok"] == false {
        return Err(field(&response, "error")?.to_owned().into());
    }
    let state = &response["payload"];
    require(response["ok"] == true && response["error"].is_null() &&
        response["errorCode"].is_null() && state["helperProcessId"] == pid &&
        state["apartment"] == "STA" && (state["state"] == "dispatched" ||
            matches!(operation, "openAssociated" | "properties" | "contextMenu") && state["state"] == "window" ||
            operation == "properties" && state["state"] == "cancelled"), "系统操作响应无效")?;
    Ok(response["payload"].clone())
}

fn release(child: &mut Child) -> io::Result<()> {
    let until = Instant::now() + Duration::from_secs(2);
    loop {
        if child.try_wait()?.is_some() { return Ok(()); }
        if Instant::now() >= until {
            child.kill()?;
            child.wait()?;
            return Ok(());
        }
        thread::sleep(Duration::from_millis(25));
    }
}

pub(super) fn run(
    target: &Target, action: Action, root: &Path, policy: &Policy, package: &Path,
) -> Result<Value> {
    let path = target.checked(action, root, policy)?;
    let receipt = exchange(action.command(), json!({"path": path}), package)?;
    Ok(json!({"action": action.command(), "path": path, "contained": target.contained,
        "helperPid": receipt["helperProcessId"]}))
}

#[derive(Clone, Copy)]
struct OpenStamp {
    directory: bool,
    size: u64,
    modified: u64,
    identity: Option<archive_open::Identity>,
}

impl OpenStamp {
    fn observe(request: &Request, root: &Path, policy: &Policy) -> Result<Self> {
        let path = request.target.checked(Action::Open, root, policy)?;
        let file = OpenOptions::new().access_mode(0x80).share_mode(7)
            .custom_flags(0x0200_0000 | 0x0020_0000).open(path);
        let (metadata, identity) = match file {
            Ok(file) => {
                let metadata = file.metadata()?;
                require(metadata.file_attributes() & 0x400 == 0, "不能打开重解析点。")?;
                let identity = if metadata.is_dir() { None } else { archive_open::observe(&file, false).ok() };
                (metadata, identity)
            }
            Err(_) => (plain(path)?, None),
        };
        Ok(Self { directory: metadata.is_dir(), size: if metadata.is_dir() { 0 } else { metadata.len() },
            modified: metadata.last_write_time(), identity })
    }

    fn recheck(self, latest: Self, name: &str) -> Result<()> {
        require(self.identity.is_none() || latest.identity.is_some(),
            &format!("无法确认“{name}”是否变化，请重新选择后打开。"))?;
        require(self.directory == latest.directory && self.size == latest.size && self.modified == latest.modified &&
            self.identity.is_none_or(|stamp| Some(stamp) == latest.identity),
            &format!("“{name}”在检查后发生变化，请重新选择后打开。"))
    }
}

fn open_prompt(requests: &[Request], stamps: &[OpenStamp], preview: Option<&super::preview_basis::Basis>) -> Option<String> {
    let noun = if requests.iter().any(|r| r.target.directory) { "项目" } else { "文件" };
    let mut changed = Vec::new();
    let mut uncertain = Vec::new();
    let mut preview_changed = false;
    for (request, stamp) in requests.iter().zip(stamps) {
        let t = &request.target;
        let known = preview.filter(|p| p.item == request.id).and_then(|p| p.open_change(request.sequence));
        let proven = known == Some(true) || t.preview_changed;
        preview_changed |= proven;
        let different = proven || stamp.directory != t.directory ||
            t.modified.is_some_and(|time| time != stamp.modified) ||
            !stamp.directory && t.size.is_some_and(|size| size != stamp.size);
        if different { changed.push(request.name.as_str()); }
        if !stamp.directory && stamp.identity.is_none() ||
            !different && (known == Some(false) || t.modified.is_none() || !stamp.directory && t.size.is_none()) {
            uncertain.push(request.name.as_str());
        }
    }
    let names = |list: &[&str]| {
        let mut text = list[..list.len().min(3)].join("、");
        if list.len() > 3 { text.push('等'); }
        text
    };
    let mut notices = Vec::new();
    if !changed.is_empty() {
        let detail = if preview_changed { "的文件或读取结果" } else { "" };
        notices.push(format!("所选{noun}中有 {} 项{detail}已变化：\n{}", changed.len(), names(&changed)));
    }
    if !uncertain.is_empty() {
        let later = if notices.is_empty() { "" } else { "后续" };
        notices.push(format!("所选{noun}中有 {} 项无法确认{later}是否变化：\n{}", uncertain.len(), names(&uncertain)));
    }
    let count = requests.len();
    if !notices.is_empty() { Some(format!("{}\n是否打开当前的 {count} 项？", notices.join("\n"))) }
    else if count > 10 { Some(format!("打开所选 {count} 个{noun}？")) }
    else { None }
}

fn incomplete(name: &str, action: &str, index: usize, count: usize, unit: &str, error: &dyn std::fmt::Display) -> String {
    if count > 1 { format!("“{name}”{action}未完成，之前已有 {index} {unit}交给系统处理；{error}") }
    else { error.to_string() }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum OpenDialog { Files, Shortcut, FileAction }

// A modal picker or confirmation can outlive the file it was opened for.
pub(super) fn reconfirm_source(mut previous: archive_open::Identity,
    mut observe: impl FnMut() -> Result<archive_open::Identity>,
    mut confirm: impl FnMut() -> Result<bool>) -> Result<Option<archive_open::Identity>> {
    loop {
        let latest = observe()?;
        if latest == previous { return Ok(Some(latest)); }
        if !confirm()? { return Ok(None); }
        previous = latest;
    }
}

struct OpenLocation {
    request: Request,
    chain: Vec<(PathBuf, String)>,
}

impl OpenLocation {
    fn prepare(request: &Request, root: &Path, policy: &Policy, current: &impl Fn() -> bool,
        confirm: &impl Fn(String, OpenDialog) -> Result<bool>) -> Result<Option<Self>> {
        use crate::exclusion_picker::shortcut;
        let mut request = request.clone();
        let mut chain = Vec::new();
        while shortcut::is_link(&request.target.path) {
            if !current() { return Ok(None); }
            let path = request.target.checked(Action::Open, root, policy)?;
            if plain(path)?.is_dir() { break; }
            require(chain.len() < 8 && !chain.iter().any(|(seen, _)| seen == path),
                "无法使用此快捷方式，请选择本机文件或文件夹。")?;
            let bytes = shortcut::content(path)?;
            let identity = |candidate: &Path| -> Result<archive_open::Identity> {
                let mut target = request.target.clone();
                target.path = candidate.to_owned();
                target.checked(Action::Open, root, policy)?;
                let file = OpenOptions::new().access_mode(0).share_mode(3)
                    .custom_flags(0x0220_0000).open(candidate)?;
                if file.metadata()?.is_dir() { archive_open::observe_directory(&file) }
                else { archive_open::observe(&file, false) }
            };
            let (target, consent) = shortcut::open_location(&bytes, path, |a, b| {
                matches!((identity(a), identity(b)), (Ok(x), Ok(y)) if x.known_volume() && x.same_file(&y))
            })?;
            if consent && (!current() || !confirm(format!(
                "快捷方式：{}\n\n它还包含其他位置信息，无法确认是否与下面的位置一致：\n{}\n\n是否打开此位置？",
                path.display(), target.display()), OpenDialog::Shortcut)? || !current()) {
                return Ok(None);
            }
            chain.push((path.to_owned(), crate::package_entry::sha256(&bytes[..], bytes.len() as u64)?));
            request.target.path = target;
            request.target.checked(Action::Open, root, policy)?;
        }
        Ok(Some(Self { request, chain }))
    }

    fn unchanged(&self) -> Result<()> {
        for (path, expected) in &self.chain {
            let bytes = crate::exclusion_picker::shortcut::content(path)
                .map_err(|_| format!("无法确认“{}”的快捷方式，请重新选择后打开。", self.request.name))?;
            require(crate::package_entry::sha256(&bytes[..], bytes.len() as u64)? == *expected,
                &format!("“{}”的快捷方式内容已变化，请重新选择后打开。", self.request.name))?;
        }
        Ok(())
    }
}

pub(super) fn open_ordinary(requests: &[Request], preview: Option<&super::preview_basis::Basis>,
    root: &Path, policy: &Policy, current: impl Fn() -> bool, confirm: impl Fn(String, OpenDialog) -> Result<bool>,
    mut dispatch: impl FnMut(Request) -> Result<()>) -> Result<bool> {
    require(!requests.is_empty(), "请先选择文件。")?;
    let mut stamps = Vec::with_capacity(requests.len());
    let mut locations = Vec::with_capacity(requests.len());
    for request in requests {
        if !current() { return Ok(false); }
        let stamp = OpenStamp::observe(request, root, policy).map_err(|error| {
            match error.downcast_ref::<io::Error>().map(io::Error::kind) {
                Some(io::ErrorKind::NotFound) => format!("“{}”已移动或删除，请刷新结果。", request.name),
                Some(io::ErrorKind::PermissionDenied) => format!("无法访问“{}”，请检查文件权限。", request.name),
                _ => format!("无法打开“{}”：{error}", request.name),
            }
        })?;
        let Some(location) = OpenLocation::prepare(request, root, policy, &current, &confirm)
            .map_err(|e| format!("无法打开“{}”：{e}", request.name))? else { return Ok(false); };
        locations.push(location);
        stamps.push(stamp);
    }
    if !current() { return Ok(false); }
    if let Some(prompt) = open_prompt(requests, &stamps, preview) {
        if !confirm(prompt, OpenDialog::Files)? { return Ok(false); }
    }
    for (index, ((request, before), location)) in requests.iter().zip(stamps).zip(locations).enumerate() {
        if !current() { return Ok(false); }
        let single_file = requests.len() == 1 && !request.target.directory && !before.directory
            && !crate::exclusion_picker::shortcut::is_link(&request.target.path);
        let mut previous = before;
        loop {
            let latest = OpenStamp::observe(request, root, policy).map_err(|error| {
                let prefix = if index > 0 { format!("已有 {index} 项交给系统处理；") } else { String::new() };
                format!("{prefix}无法检查“{}”，请重新选择后打开。{error}", request.name)
            })?;
            if !current() { return Ok(false); }
            if !single_file {
                previous.recheck(latest, &request.name).map_err(|error| if index > 0 {
                    format!("已有 {index} 项交给系统处理；{error}")
                } else { error.to_string() })?;
                break;
            }
            require(previous.identity.is_none() || latest.identity.is_some() || latest.directory,
                "无法确认文件是否发生变化，请检查文件权限或占用情况后重试。")?;
            if previous.recheck(latest, &request.name).is_ok() { break; }
            let changed = request.target.preview_changed || preview.is_some_and(|p|
                p.item == request.id && p.open_change(request.sequence) == Some(true));
            let subject = if changed { "文件或读取结果" } else { "文件" };
            let uncertain = if latest.identity.is_none() && !latest.directory { "且无法确认后续是否变化，" } else { "" };
            if !confirm(format!("{subject}已变化，{uncertain}是否使用当前文件？"), OpenDialog::FileAction)?
                || !current() { return Ok(false); }
            previous = latest;
        }
        location.unchanged().map_err(|error| if index > 0 {
            format!("已有 {index} 项交给系统处理；{error}")
        } else { error.to_string() })?;
        if !current() { return Ok(false); }
        dispatch(location.request).map_err(|error| incomplete(&request.name, "打开", index, requests.len(), "项", &error))?;
    }
    Ok(true)
}

// ShellRevealSelection groups by ordinal parent and removes duplicate container
// paths. Keep the original page order even when the same folder recurs later.
fn reveal_groups(requests: &[Request]) -> Vec<Vec<&Request>> {
    let mut folders = Vec::<Vec<&Request>>::new();
    let mut indices = HashMap::new();
    let mut paths = std::collections::HashSet::new();
    for request in requests {
        let path = request.target.path.as_path();
        if !paths.insert(path.as_os_str()) { continue; }
        let parent = path.parent().unwrap_or(path).as_os_str();
        let index = *indices.entry(parent).or_insert_with(|| {
            folders.push(Vec::new());
            folders.len() - 1
        });
        folders[index].push(request);
    }
    folders.into_iter().flat_map(|folder| folder.chunks(100).map(<[_]>::to_vec).collect::<Vec<_>>()).collect()
}

fn unavailable_count(receipt: &Value, count: usize) -> Result<usize> {
    let missing = receipt["unavailableItems"].as_u64().ok_or("系统定位回执缺少未定位数量。")?;
    require(missing <= count as u64, "系统定位回执与所选数量不一致。")?;
    Ok(missing as usize)
}

fn reveal_group(group: &[&Request], root: &Path, policy: &Policy, package: &Path) -> Result<usize> {
    if let [single] = group {
        (*single).clone().run(Action::Reveal, root, policy, package)?;
        return Ok(0);
    }
    let paths = group.iter().map(|r| r.target.checked(Action::Reveal, root, policy)).collect::<Result<Vec<_>>>()?;
    let receipt = exchange("revealSelection", json!({"path":paths[0], "paths":paths}), package)?;
    let missing = unavailable_count(&receipt, paths.len())?;
    evidence(root, "result-shell", &json!({"action":"revealSelection", "paths": paths,
        "jobId":group[0].job, "items":group.iter().map(|r| json!({"itemId":r.id,"sequence":r.sequence})).collect::<Vec<_>>(),
        "helperPid":receipt["helperProcessId"], "unavailableItems":missing}))?;
    Ok(missing)
}

pub(super) fn reveal_selected(state: &super::State, ids: &[String], root: &Path, policy: &Policy,
    package: &Path, current: impl Fn() -> bool) -> Result<String> {
    let items = state.selection.clipboard_items(&state.items, false)?;
    require(!items.is_empty() && items.iter().map(|item| &item.id).eq(ids), "所选项目已变化，请重新选择。")?;
    let job = state.job.as_deref().ok_or("当前任务不可用。")?;
    let boundary = state.boundary.ok_or("当前结果范围不可用。")?;
    let mut requests = Vec::with_capacity(items.len());
    for item in items {
        require((1..=boundary).contains(&item.sequence), "所选项目与当前结果范围不一致。")?;
        let mut request = Request::from_item(item, Some(job));
        if let Some(row) = item.member_copy.as_deref() {
            let source = if row["archiveMember"].is_object() { &row["archiveMember"]["containerPath"] }
                else { &row["mailAttachment"]["messagePath"] };
            require(row["jobId"] == job && row["id"] == item.id && row["sequence"] == item.sequence &&
                source.is_string() && source == &row["path"] && row["isDirectory"] != true,
                "内部文件信息不一致，请重新选择。")?;
            if request.is_none() && item.basis.excluded_member() {
                let target = Target::parse(row, field(row, "path")?, true).ok_or("原文件位置不可用。")?;
                request = Some(Request { target, name: item.name.clone(), id: item.id.clone(), sequence: item.sequence, job: Some(job.into()) });
            }
        }
        requests.push(request.ok_or("结果已刷新或位置不可用，请重新选择文件。")?);
    }
    let mut missing = 0;
    let groups = reveal_groups(&requests);
    let total = groups.len();
    for (index, group) in groups.into_iter().enumerate() {
        if !current() { return Err("所选项目已变化，请重新选择。".into()); }
        match reveal_group(&group, root, policy, package) {
            Ok(n) => missing += n,
            Err(error) => {
                let mut message = incomplete(&group[0].name, "操作", index, total, "组", &error);
                if missing > 0 { message.push_str(&format!(" 此外，之前有 {missing} 个项目无法定位。")); }
                return Err(message.into());
            }
        }
    }
    Ok(if missing == 0 { "已交给 Windows 处理".into() }
        else { format!("已请求打开所在文件夹；其中 {missing} 个项目无法定位。") })
}

static PROPERTY_WINDOWS: AtomicUsize = AtomicUsize::new(0);

struct PropertyWindow;

impl PropertyWindow {
    fn reserve() -> Result<Self> {
        PROPERTY_WINDOWS.try_update(Ordering::AcqRel, Ordering::Acquire, |count|
            (count < 4).then_some(count + 1))
            .map_err(|_| "系统操作窗口较多，请关闭部分窗口后重试。")?;
        Ok(Self)
    }
}

impl Drop for PropertyWindow {
    fn drop(&mut self) { PROPERTY_WINDOWS.fetch_sub(1, Ordering::AcqRel); }
}

fn visible_property_sheet(pid: u32) -> bool {
    struct Witness { pid: u32, found: bool }
    unsafe extern "system" fn examine(window: HWND, context: LPARAM) -> BOOL {
        let witness = unsafe { &mut *(context.0 as *mut Witness) };
        let mut owner = 0;
        let mut class = [0u16; 8];
        unsafe {
            GetWindowThreadProcessId(window, Some(&mut owner));
            witness.found = owner == witness.pid && IsWindowVisible(window).as_bool()
                && GetClassNameW(window, &mut class) == 6 && &class[..6] == w!("#32770").as_wide()
                && FindWindowExW(Some(window), None, w!("SysTabControl32"), PCWSTR::null()).is_ok()
                && GetDlgItem(Some(window), 2).is_ok();
        }
        BOOL::from(!witness.found)
    }
    let mut witness = Witness { pid, found: false };
    let _ = unsafe { EnumWindows(Some(examine), LPARAM((&mut witness as *mut Witness) as isize)) };
    witness.found
}

type WireReply = std::result::Result<(Value, ChildStdin), String>;

enum ShellReply {
    Wire(Value, ChildStdin),
    VisibleProperty { receive: mpsc::Receiver<WireReply>, reader: thread::JoinHandle<()> },
}

pub(super) fn exchange(operation: &str, payload: Value, package: &Path) -> Result<Value> {
    let property_window = if operation == "properties" { Some(PropertyWindow::reserve()?) } else { None };
    let worker = package.join("core/reader/ifilter-worker/Search.Worker.exe");
    require(plain(&worker)?.is_file(), "完整包中缺少系统操作组件")?;
    let id = new_guid()?;
    let request = serde_json::to_vec(&json!({"command": operation, "requestId": id,
        "protocolVersion": super::owned_client::VERSION, "payload": payload}))?;
    let mut command = Command::new(&worker);
    super::owned_client::configure_runtime(&mut command, &package.join("core/reader/runtime"))?;
    command.arg("shell").current_dir(worker.parent().ok_or("系统操作组件目录无效")?)
        .creation_flags(0x0800_0000) // CREATE_NO_WINDOW
        .stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(Stdio::null());
    let mut child = command.spawn()?;
    let pid = child.id();
    if operation == "contextMenu" {
        let _ = unsafe { AllowSetForegroundWindow(pid) };
    }
    let result = (|| -> Result<_> {
        let mut input = child.stdin.take().ok_or("无法连接系统操作组件")?;
        let mut output = child.stdout.take().ok_or("无法读取系统操作组件")?;
        let (send, receive) = mpsc::sync_channel(1);
        let operation = operation.to_owned();
        let reader = thread::Builder::new().spawn(move || {
            let result = (|| -> Result<Value> {
                input.write_all(&(request.len() as u32).to_le_bytes())?;
                input.write_all(&request)?;
                input.flush()?;
                reply(&mut output, &id, pid, &operation)
            })();
            let _ = send.send(result.map(|receipt| (receipt, input)).map_err(|error| error.to_string()));
        })?;
        // The shell can show a property sheet while the Worker is still inside ShellExecuteEx.
        let deadline = Instant::now() + Duration::from_secs(20);
        let response = loop {
            let remaining = deadline.saturating_duration_since(Instant::now());
            let wait = if property_window.is_some() { remaining.min(Duration::from_millis(50)) } else { remaining };
            match receive.recv_timeout(wait) {
                Err(mpsc::RecvTimeoutError::Timeout) if property_window.is_some() && visible_property_sheet(pid) => {
                    return Ok(ShellReply::VisibleProperty { receive, reader });
                }
                Err(mpsc::RecvTimeoutError::Timeout) if Instant::now() < deadline => continue,
                response => break response,
            }
        };
        if response.is_err() {
            let _ = child.kill();
        }
        reader.join().map_err(|_| "系统操作组件连接中断")?;
        let (receipt, input) = response.map_err(|_| "系统操作结果未确认，请先检查已打开的窗口")??;
        Ok(ShellReply::Wire(receipt, input))
    })();
    match result {
        Ok(ShellReply::VisibleProperty { receive, reader }) => {
            thread::spawn(move || {
                let _property_window = property_window;
                // Keep the receiver (and the reply's owner pipe, if sent) alive while the sheet is visible.
                while child.try_wait().ok().flatten().is_none() && visible_property_sheet(pid) {
                    thread::sleep(Duration::from_millis(100));
                }
                let _ = release(&mut child);
                let _ = reader.join();
                drop(receive);
            });
            Ok(json!({"helperProcessId":pid, "state":"window"}))
        }
        Ok(ShellReply::Wire(receipt, input)) if matches!(operation, "openAssociated" | "properties" | "contextMenu") => {
            thread::spawn(move || { let (_input, _property_window) = (input, property_window); let _ = child.wait(); });
            Ok(receipt)
        }
        Ok(ShellReply::Wire(receipt, input)) => {
            drop(input);
            release(&mut child)?;
            Ok(receipt)
        }
        Err(error) => {
            release(&mut child)?;
            Err(error)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn snippet_targets_are_bound_to_the_current_page_and_visible_limit() {
        let rows=vec![super::super::result_selection::tests::item("a",1),super::super::result_selection::tests::item("b",2)];
        let mut page=MenuPage::default();
        page.replace("revision-1",&rows,Some("job"));
        let targets=page.snippets("revision-1",&["b".into()],super::super::result_density::Mode::HitExcerpt).unwrap();
        assert_eq!(targets[0].item,"b");
        assert_eq!(targets[0].mode,super::super::result_density::Mode::HitExcerpt);
        assert!(page.snippets("revision-0",&["a".into()],super::super::result_density::Mode::OpeningText).is_err());
        assert!(page.snippets("revision-1",&["a".into(),"a".into()],super::super::result_density::Mode::OpeningText).is_err());
        assert!(page.snippets("revision-1",&vec!["a".into();33],super::super::result_density::Mode::OpeningText).is_err());
    }

    #[test]
    fn shell_target_rejects_virtual_links_and_untrusted_paths() {
        let row = json!({"coverage": "Partial", "archiveMember": {"name": "internal.txt"}});
        let path = r"C:\qa\中文 路径\case.zip";
        let target = Target::from_row(&row, path).unwrap();
        assert_eq!(target.path, Path::new(path));
        assert!(target.checked(Action::Open, Path::new(r"C:\qa"), &Policy::Qa)
            .unwrap_err().to_string().contains("内部成员"));
        for unsafe_path in [r"\\server\share\a.txt", r"C:\qa\..\a.txt", r"C:\qa\a.txt:payload", r"C:\qa\NUL.txt"] {
            assert!(Target::from_row(&row, unsafe_path).is_none());
        }
        assert!(Target::from_row(&json!({"linkedSource": {}}), path).is_none());
        assert!(Target::from_row(&json!({"coverage": "Excluded"}), path).is_none());
    }

    #[test]
    fn open_notices_bound_names_distinguish_unknown_and_match_recheck_sequence() {
        let mut requests = (0..11).map(|i| Request {
            target: Target::from_row(&json!({"isDirectory":true,"modified":"1970-01-01T00:00:00Z"}), r"C:\qa\folder").unwrap(),
            id:i.to_string(), job:Some("job".into()), name:format!("目录{i}"), sequence:1,
        }).collect::<Vec<_>>();
        let mut stamps = vec![OpenStamp { directory:true, size:0, modified:116444736000000000, identity:None };11];
        assert_eq!(open_prompt(&requests, &stamps, None).unwrap(), "打开所选 11 个项目？");
        assert!(open_prompt(&requests[..10], &stamps[..10], None).is_none());
        for stamp in &mut stamps[..4] { stamp.modified += 1; }
        requests[4].target.modified = None;
        let prompt = open_prompt(&requests, &stamps, None).unwrap();
        assert_eq!(prompt,"所选项目中有 4 项已变化：\n目录0、目录1、目录2等\n所选项目中有 1 项无法确认后续是否变化：\n目录4\n是否打开当前的 11 项？");
        let mut preview = crate::preview_basis::Basis::new("5", 2, &Default::default(), &json!({}), None);
        preview.record_recheck(1, &json!({"recheck":{"fromSequence":1,"sourceRelation":"Changed"}}));
        assert!(open_prompt(&requests[5..], &stamps[5..], Some(&preview)).unwrap().contains("读取结果已变化：\n目录5"));
        assert_eq!(preview.open_change(3), None);
        preview.record_recheck(1, &json!({"recheck":{"fromSequence":1,"sourceRelation":"Unavailable"}}));
        assert!(open_prompt(&requests[5..], &stamps[5..], Some(&preview)).unwrap().contains("无法确认是否变化"));
        assert_eq!(incomplete("目录0","操作",1,2,"组",&"失败"),"“目录0”操作未完成，之前已有 1 组交给系统处理；失败");
    }

    #[test]
    fn reveal_groups_preserve_order_deduplicate_containers_and_bound_worker_batches() {
        let request = |id: usize, path: String| Request {
            name: path.clone(), target: Target::from_row(&json!({}), &path).unwrap(),
            id: id.to_string(), job: Some("job".into()), sequence: id as u64 + 1,
        };
        let mut rows = [r"C:\甲\a.zip", r"C:\乙\b", r"C:\甲\a.zip", r"C:\甲\A.zip", r"C:\乙\c"]
            .iter().enumerate().map(|(i, path)| request(i, path.to_string())).collect::<Vec<_>>();
        rows.extend((5..106).map(|i| request(i, format!(r"C:\丙\{i}.txt"))));
        let groups = reveal_groups(&rows);
        assert_eq!(groups.iter().map(Vec::len).collect::<Vec<_>>(), [2,2,100,1]);
        let order = |index: usize| groups[index].iter().map(|r| r.sequence).collect::<Vec<_>>();
        assert_eq!(order(0), [1,4]);
        assert_eq!(order(1), [2,5]);
        assert_eq!(order(3), [106]);
        assert_eq!(unavailable_count(&json!({"unavailableItems":2}), 2).unwrap(), 2);
        for receipt in [json!({}), json!({"unavailableItems":-1}), json!({"unavailableItems":3})] {
            assert!(unavailable_count(&receipt, 2).is_err());
        }
    }

    #[test]
    fn excluded_reveal_exception_is_limited_to_original_container_paths() {
        let path = r"C:\qa\a.zip";
        let mut row = json!({"coverage":"Excluded"});
        assert!(Target::parse(&row, path, true).is_none());
        row["archiveMember"] = json!({"containerPath":path});
        assert!(Target::from_row(&row, path).is_none());
        let target = Target::parse(&row, path, true).unwrap();
        assert!(target.contained);
        assert!(target.checked(Action::Open, Path::new(r"C:\qa"), &Policy::Qa).is_err());
        row["linkedSource"] = json!({});
        assert!(Target::parse(&row, path, true).is_none());
    }

    #[test]
    fn shell_receipt_requires_matching_request_apartment_and_process() {
        let mut response = json!({"requestId": "id", "ok": true, "payload":
            {"helperProcessId": 22, "apartment": "STA", "state": "dispatched"}});
        fn frame(response: &Value) -> Vec<u8> {
            let body = serde_json::to_vec(response).unwrap();
            [(body.len() as u32).to_le_bytes().as_slice(), &body].concat()
        }
        assert!(reply(&mut frame(&response).as_slice(), "id", 22, "open").is_ok());
        assert!(reply(&mut frame(&response).as_slice(), "other", 22, "open").is_err());
        assert!(reply(&mut frame(&response).as_slice(), "id", 23, "open").is_err());
        response["payload"]["state"] = json!("window");
        assert!(reply(&mut frame(&response).as_slice(), "id", 22, "openAssociated").is_ok());
        assert!(reply(&mut frame(&response).as_slice(), "id", 22, "properties").is_ok());
        assert!(reply(&mut frame(&response).as_slice(), "id", 22, "contextMenu").is_ok());
        assert!(reply(&mut frame(&response).as_slice(), "id", 22, "open").is_err());
        response["payload"]["state"] = json!("cancelled");
        assert!(reply(&mut frame(&response).as_slice(), "id", 22, "properties").is_ok());
        assert!(reply(&mut frame(&response).as_slice(), "id", 22, "openAssociated").is_err());
        response["payload"]["apartment"] = json!("MTA");
        assert!(reply(&mut frame(&response).as_slice(), "id", 22, "properties").is_err());
    }
}
