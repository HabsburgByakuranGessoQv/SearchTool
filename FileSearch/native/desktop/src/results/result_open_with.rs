use super::{archive_open, desktop_shell, package_entry::{plain, safe_relative}, post, profile_copy::DirectoryBinding,
    require, result_shell::{self, MenuPage, Request}, search_scope::Policy, Command, Result, ResultOpenWithWindow, SearchWindow};
use serde::Deserialize;
use serde_json::json;
use slint::winit_030::{winit::platform::windows::WindowExtWindows, WinitWindowAccessor};
use slint::{CloseRequestResponse, ComponentHandle, LogicalSize, Model, ModelRc, StandardListViewItem, VecModel};
use std::{fs::OpenOptions, os::windows::fs::{MetadataExt, OpenOptionsExt},
    path::{Component, Path, PathBuf, Prefix}, sync::{mpsc, Arc, Mutex}, thread};
#[derive(Clone, Deserialize)]
struct Application { executable: PathBuf, name: String }

fn observe_source(path: &Path) -> Result<(archive_open::Identity, std::fs::Metadata)> {
    let file = OpenOptions::new().access_mode(0x80).share_mode(7).custom_flags(0x0020_0000).open(path)?;
    Ok((archive_open::observe(&file, false)?, file.metadata()?))
}

pub(super) fn program_spelling(path: &Path) -> bool {
    let mut parts = path.components();
    matches!(parts.next(), Some(Component::Prefix(prefix)) if matches!(prefix.kind(), Prefix::Disk(_))) &&
        parts.next() == Some(Component::RootDir) &&
        parts.all(|part| matches!(part, Component::Normal(name) if name.to_str().is_some_and(safe_relative))) &&
        path.extension().is_some_and(|extension| extension.eq_ignore_ascii_case("exe"))
}

pub(super) fn checked_program(path: &Path) -> Result<PathBuf> {
    require(program_spelling(path), "请选择本机的应用程序（.exe）。")?;
    let meta = plain(path).map_err(|_| "所选应用程序不存在或无法访问，请重新选择。")?;
    require(meta.is_file() && meta.file_attributes() & (0x1000 | 0x40000 | 0x400000) == 0,
        "所选应用程序不存在或无法访问，请重新选择。")?;
    let canonical = path.canonicalize()?;
    let full = PathBuf::from(canonical.to_str().and_then(|text| text.strip_prefix(r"\\?\"))
        .ok_or("请选择本机的应用程序（.exe）。")?);
    require(program_spelling(&full), "请选择本机的应用程序（.exe）。")?;
    let parent = path.parent().ok_or("无法确认应用程序位置。")?;
    let physical_parent = full.parent().ok_or("无法确认应用程序位置。")?;
    require(parent.to_string_lossy().eq_ignore_ascii_case(&physical_parent.to_string_lossy()),
        "请选择应用程序的本机原始位置。")?;
    DirectoryBinding::open(physical_parent)?;
    Ok(full)
}

enum Source { Ordinary(archive_open::Identity), Contained(archive_open::Staged) }

struct Pending { revision: String, row: String, request: Request, source: Source, applications: Vec<Application> }

pub(super) fn sole_selection(main: &SearchWindow, id: &str) -> bool {
    let rows = main.get_results();
    let mut checked = rows.iter().filter(|row| row.checked);
    checked.next().is_some_and(|row| row.key.as_str() == id) && checked.next().is_none()
}

impl Pending {
    fn current(&self, main: &SearchWindow) -> bool {
        main.get_section() == 0 && !main.get_exit_pending() && !main.get_exit_preparing() &&
            main.get_page_revision().as_str() == self.revision && sole_selection(main, &self.row)
    }
}

#[derive(Clone)]
struct OpenWith {
    main: slint::Weak<SearchWindow>,
    window: slint::Weak<ResultOpenWithWindow>,
    page: Arc<Mutex<MenuPage>>,
    jobs: mpsc::SyncSender<Command>,
    root: PathBuf,
    policy: Policy,
    package: PathBuf,
    pending: Arc<Mutex<Option<Pending>>>,
}

impl OpenWith {
    fn check_selection(&self, revision: &str, row: &str, warning: Option<&'static str>) -> Result<bool> {
        let (send, answer) = mpsc::sync_channel(1);
        let (revision, row) = (revision.to_owned(), row.to_owned());
        post(&self.main, move |main| {
            let current = || main.get_section() == 0 && !main.get_exit_pending() && !main.get_exit_preparing()
                && main.get_page_revision().as_str() == revision && sole_selection(&main, &row);
            let result = match warning {
                Some(text) if current() => desktop_shell::confirm_owned(main.window(), "文件操作", text, false)
                    .map(|yes| yes && current()).map_err(|error| error.to_string()),
                _ => Ok(current()),
            };
            let _ = send.send(result);
        });
        Ok(answer.recv().map_err(|_| "打开方式已取消。")??)
    }

    fn begin(&self, installed: bool) {
        let Some(main) = self.main.upgrade() else { return };
        if main.get_owned_dialog_open() || main.get_section() != 0 || !main.get_result_preview_available() ||
            !main.get_result_menu_can_choose_program() || main.get_exit_pending() || main.get_exit_preparing() { return; }
        let revision = main.get_page_revision().to_string();
        let row = main.get_result_menu_target().to_string();
        if main.get_result_menu_revision().as_str() != revision || !sole_selection(&main, &row) { return; }
        let request = self.page.lock().ok().and_then(|page| page.file_request(&revision, &row));
        let Some(request) = request else { return };
        crate::result_save_copy::begin_action(&main, "正在准备打开方式，选择程序的窗口可以取消。");
        let owner = self.clone();
        let thread = thread::Builder::new().spawn(move || {
            let prepared = (|| -> Result<_> {
                let (path, source) = if request.is_contained() {
                    let (reply, result) = mpsc::channel();
                    owner.jobs.try_send(Command::StageOpenWith { id: row.clone(), revision: revision.clone(), cancel: None, reply })
                        .map_err(|_| "打开方式暂不可用，请稍后重试。")?;
                    let staged = result.recv().map_err(|_| "临时副本准备已停止。")??;
                    (staged.path()?.to_owned(), Source::Contained(staged))
                } else {
                    let path = request.choose_program_source(&owner.root, &owner.policy)?;
                    let (source, metadata) = observe_source(path)?;
                    if !owner.check_selection(&revision, &row, request.source_warning(&metadata))? {
                        return Ok(None);
                    }
                    (path.to_owned(), Source::Ordinary(source))
                };
                let applications: Vec<Application> = if installed {
                    let value = result_shell::exchange("applications", json!({"path": path}), &owner.package)?;
                    serde_json::from_value(value["applications"].clone())?
                } else { Vec::new() };
                require(applications.len() <= 128 && applications.iter().all(|app| !app.name.trim().is_empty() &&
                    app.name.encode_utf16().count() <= 512 && program_spelling(&app.executable)), "本机应用列表无效。")?;
                Ok(Some(Pending { revision, row, request, source, applications }))
            })().map_err(|error| error.to_string());
            post(&owner.main.clone(), move |main| match prepared {
                Ok(None) => main.invoke_end_file_action("".into()),
                Ok(Some(pending)) => owner.ready(&main, Ok(pending), installed),
                Err(error) => owner.ready(&main, Err(error), installed),
            });
        });
        if let Err(error) = thread {
            main.invoke_end_file_action("".into());
            main.set_status(format!("无法准备打开方式：{error}").into());
        }
    }

    fn ready(&self, main: &SearchWindow, prepared: std::result::Result<Pending, String>, installed: bool) {
        let Some(window) = self.window.upgrade() else { main.invoke_end_file_action("".into()); return };
        let pending = match prepared {
            Ok(pending) if pending.current(main) => pending,
            Ok(pending) => {
                main.invoke_end_file_action("".into());
                if let Source::Contained(staged) = pending.source {
                    let weak = self.main.clone();
                    thread::spawn(move || {
                        if let Err(error) = staged.discard() {
                            let message = format!("所选结果已变化，临时副本清理尚未确认：{error}");
                            post(&weak, move |main| main.set_status(message.into()));
                        }
                    });
                }
                return;
            }
            Err(error) => {
                main.invoke_end_file_action("".into());
                main.set_status(format!("无法准备打开方式：{error}").into());
                return;
            }
        };
        let items = pending.applications.iter().map(|app| StandardListViewItem::from(app.name.as_str())).collect::<Vec<_>>();
        *self.pending.lock().unwrap() = Some(pending);
        if !installed { main.invoke_pick_result_program(); return; }
        window.set_applications(ModelRc::new(VecModel::from(items)));
        window.set_error("".into());
        window.set_dark(main.get_dark());
        window.set_ui_font(main.get_ui_font());
        window.window().set_size(LogicalSize::new(374., 281.));
        match desktop_shell::show_owned_window(main, window.window()) {
            Ok(()) => window.invoke_focus_listing(),
            Err(error) => {
                self.cancel();
                main.set_status(format!("无法显示打开方式：{error}").into());
            }
        }
    }

    fn selection_current(&self, main: &SearchWindow) -> bool {
        self.pending.lock().unwrap().as_ref().is_some_and(|pending| pending.current(main))
    }

    fn cancel(&self) {
        let (Some(main), Some(window)) = (self.main.upgrade(), self.window.upgrade()) else { return };
        if window.window().is_visible() {
            if !desktop_shell::accepts_input(window.window()) { return; }
            desktop_shell::hide_owned_window(&main, window.window());
        }
        self.pending.lock().unwrap().take();
        main.invoke_end_file_action("".into());
    }

    fn launch(&self, program: PathBuf, associated: bool) {
        let (Some(main), Some(window)) = (self.main.upgrade(), self.window.upgrade()) else { return };
        if window.window().is_visible() && !desktop_shell::accepts_input(window.window()) { return; }
        let pending = self.pending.lock().unwrap().take();
        if window.window().is_visible() { desktop_shell::hide_owned_window(&main, window.window()); }
        let Some(pending) = pending.filter(|pending| pending.current(&main)) else {
            main.invoke_end_file_action("".into());
            return;
        };
        let owner = self.clone();
        let thread = thread::Builder::new().spawn(move || {
            let result = (|| -> Result<bool> {
                require(owner.page.lock().ok().and_then(|page| page.file_request(&pending.revision, &pending.row)).is_some(),
                    "结果已刷新，请重新选择。")?;
                if let Source::Ordinary(observed) = &pending.source {
                    let accepted = result_shell::reconfirm_source(*observed, || {
                        let path = pending.request.choose_program_source(&owner.root, &owner.policy)?;
                        Ok(observe_source(path)?.0)
                    }, || owner.check_selection(&pending.revision, &pending.row,
                        Some(pending.request.changed_warning())))?;
                    if accepted.is_none() { return Ok(false); }
                }
                let checked = checked_program(&program)?;
                let path = match &pending.source {
                    Source::Ordinary(_) => pending.request.choose_program_source(&owner.root, &owner.policy)?,
                    Source::Contained(staged) => staged.path()?,
                };
                if !owner.check_selection(&pending.revision, &pending.row, None)? { return Ok(false); }
                post(&owner.main, |main| main.invoke_update_file_action("正在打开所选程序，请稍候。".into()));
                let command = if associated { "openAssociated" } else { "openProgram" };
                // The Shell worker compares registered association names using ordinal spelling.
                let program = if associated { program } else { checked };
                result_shell::exchange(command, json!({"path": path, "program": program}), &owner.package)?;
                Ok(true)
            })().map_err(|error| error.to_string());
            post(&owner.main, move |main| {
                let current = pending.current(&main);
                let notice = if current && pending.request.is_contained() && matches!(result, Ok(true)) {
                    "已打开只读副本；如需修改，请另存。"
                } else { "" };
                main.invoke_end_file_action(notice.into());
                if let Err(error) = result {
                    if current { main.set_status(format!("未能用所选程序打开：{error}").into()); }
                }
            });
        });
        if let Err(error) = thread { main.invoke_end_file_action("".into()); main.set_status(format!("无法启动所选程序：{error}").into()); }
    }
}

pub(super) fn wire(main: &SearchWindow, window: &ResultOpenWithWindow, page: Arc<Mutex<MenuPage>>,
    jobs: mpsc::SyncSender<Command>, root: PathBuf, data: PathBuf, policy: Policy, package: PathBuf) {
    let _ = window.window().has_winit_window();
    let _ = window.window().with_winit_window(|native| native.set_skip_taskbar(true));
    desktop_shell::track_window_icons(window.window());
    thread::spawn(move || { if let Err(error) = archive_open::clean(&data) { eprintln!("临时副本清理未完成：{error}"); } });
    let link = OpenWith { main: main.as_weak(), window: window.as_weak(), page, jobs, root, policy, package, pending: Arc::default() };
    let current = link.clone();
    main.on_begin_result_open_with(move |installed| current.begin(installed));
    let current = link.clone();
    window.on_browse(move || {
        let (Some(main), Some(dialog)) = (current.main.upgrade(), current.window.upgrade()) else { return };
        if !dialog.window().is_visible() || !desktop_shell::accepts_input(dialog.window()) { return; }
        if !current.selection_current(&main) { current.cancel(); return; }
        dialog.set_error("".into());
        main.invoke_pick_result_program();
    });
    let current = link.clone();
    window.on_cancel(move || current.cancel());
    let current = link.clone();
    window.window().on_close_requested(move || { current.cancel(); CloseRequestResponse::KeepWindowShown });
    let current = link.clone();
    window.on_open(move |index| {
        let program = current.pending.lock().unwrap().as_ref()
            .and_then(|pending| pending.applications.get(index as usize)).map(|app| app.executable.clone());
        if let Some(program) = program { current.launch(program, true); }
    });
    main.on_result_program_selected(move |path, error| {
        if !path.is_empty() { link.launch(PathBuf::from(path.as_str()), false); return; }
        if let Some(window) = link.window.upgrade().filter(|window| window.window().is_visible()) {
            let Some(main) = link.main.upgrade() else { return };
            if !link.selection_current(&main) { link.cancel(); return; }
            window.set_error(error);
            window.invoke_resume_browse();
        } else {
            link.cancel();
            if !error.is_empty() {
                if let Some(main) = link.main.upgrade() { main.set_status(error); }
            }
        }
    });
}
