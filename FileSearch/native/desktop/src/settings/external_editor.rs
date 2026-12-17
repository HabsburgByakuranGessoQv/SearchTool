use super::{archive_open::{self, Identity, Staged}, desktop_shell, editor_settings::{self, Configuration}, package_entry,
    post, require, result_open_with::{checked_program, sole_selection}, result_shell::{self, MenuPage, Request},
    search_scope::Policy, Command, EditorHit, Result, SearchWindow};
use serde_json::json;
use slint::{ComponentHandle, Weak};
use std::{cell::RefCell, fs::{File, OpenOptions}, io::Read, os::windows::fs::OpenOptionsExt,
    path::{Path, PathBuf}, rc::Rc, sync::{atomic::{AtomicBool, Ordering}, mpsc, Arc, Mutex},
    thread, time::Duration};
use windows::Win32::UI::WindowsAndMessaging::{IDYES, MB_DEFBUTTON2, MB_ICONQUESTION, MB_YESNO};

const CONFIGURE: &str = "请先在设置中选择外部编辑器。";
const NO_LINE: &str = "暂时无法确认文件行号。只打开文件时，本次不会使用设置的打开参数。是否继续？";
const CHANGED: &str = "文件已变化，是否使用当前文件？";

pub(super) fn line_number(label: &str) -> Option<i64> {
    let (line, column) = label.strip_prefix("第 ")?.split_once(" 行，字符 ")?;
    fn positive(text: &str) -> Option<i64> {
        if text.is_empty() || !text.bytes().all(|byte| byte.is_ascii_digit()) { return None; }
        text.parse::<i64>().ok().filter(|number| *number > 0)
    }
    positive(column)?;
    positive(line)
}

#[derive(Clone, PartialEq, Eq)]
struct Line { number: i64, sha: String }

fn visible_line(ui: &SearchWindow, id: &str, revision: &str) -> Option<Line> {
    let hit = ui.get_editor_hit();
    if hit.item.as_str() != id || ui.get_selected().as_str() != id || hit.revision.as_str() != revision ||
        ui.get_preview_mode() != 2 || ui.get_preview_finding() || hit.text != ui.get_preview_text() ||
        hit.start != ui.get_preview_text_anchor() || hit.end != ui.get_preview_text_cursor() {
        return None;
    }
    Some(Line { number: line_number(hit.label.as_str())?, sha: hit.source_hash.to_string() })
}

struct Selected { id: String, revision: String, gesture: i32 }

impl Selected {
    fn current(&self, ui: &SearchWindow) -> bool {
        ui.get_section() == 0 && ui.get_result_preview_available() && !ui.get_exit_preparing() && !ui.get_exit_pending() &&
            ui.get_page_revision().as_str() == self.revision && ui.get_result_gesture_request() == self.gesture &&
            sole_selection(ui, &self.id)
    }

    fn on_ui<T: Send + 'static>(self: &Arc<Self>, main: &Weak<SearchWindow>, cancel: &AtomicBool,
        action: impl FnOnce(&SearchWindow) -> Result<T> + Send + 'static) -> Result<Option<T>> {
        let (send, result) = mpsc::sync_channel(1);
        let selected = self.clone();
        post(main, move |ui| {
            let value = if selected.current(&ui) { action(&ui).map(Some) } else { Ok(None) };
            let _ = send.send(value.map_err(|error| error.to_string()));
        });
        while !cancel.load(Ordering::Acquire) {
            match result.recv_timeout(Duration::from_millis(80)) {
                Ok(result) => return Ok(result?),
                Err(mpsc::RecvTimeoutError::Disconnected) => break,
                Err(mpsc::RecvTimeoutError::Timeout) => {}
            }
        }
        Ok(None)
    }
}

enum Source {
    Ordinary(PathBuf, Identity),
    Contained(Staged),
}

fn observe(path: &Path) -> Result<(Identity, std::fs::Metadata)> {
    let file = OpenOptions::new().access_mode(0x80).share_mode(7).custom_flags(0x0020_0000).open(path)?;
    Ok((archive_open::observe(&file, false)?, file.metadata()?))
}

impl Source {
    fn path(&self) -> Result<&Path> {
        match self {
            Self::Ordinary(path, identity) => {
                require(observe(path)?.0 == *identity, "文件已变化，请重新打开。")?;
                Ok(path)
            }
            Self::Contained(staged) => staged.path(),
        }
    }
}

fn same_bytes(path: &Path, sha: &str, cancel: &AtomicBool) -> Result<bool> {
    let mut file: File = OpenOptions::new().read(true).share_mode(1).custom_flags(0x0020_0000).open(path)?;
    let initial = archive_open::observe(&file, false)?;
    let mut digest = package_entry::Digest::new()?;
    let mut block = vec![0; 65536];
    loop {
        if cancel.load(Ordering::Acquire) { return Ok(false); }
        let bytes = file.read(&mut block)?;
        if bytes == 0 { break; }
        digest.update(&block[..bytes])?;
    }
    Ok(archive_open::observe(&file, false)? == initial && digest.finish()?.eq_ignore_ascii_case(sha))
}

#[derive(Clone)]
struct Action {
    main: Weak<SearchWindow>,
    page: Arc<Mutex<MenuPage>>,
    jobs: mpsc::SyncSender<Command>,
    root: PathBuf,
    data: PathBuf,
    policy: Policy,
    package: PathBuf,
}

impl Action {
    fn input(&self, request: &Request, selected: &Arc<Selected>, cancel: &Arc<AtomicBool>) -> Result<Option<Source>> {
        if request.is_contained() {
            let (reply, receive) = mpsc::channel();
            self.jobs.try_send(Command::StageOpenWith {
                id: selected.id.clone(), revision: selected.revision.clone(), reply, cancel: Some(cancel.clone()),
            }).map_err(|_| "暂时无法准备只读副本，请稍后再试。")?;
            return Ok(Some(Source::Contained(receive.recv().map_err(|_| "准备只读副本已停止。")??)));
        }
        let path = request.choose_program_source(&self.root, &self.policy)?.to_owned();
        let (mut known, meta) = observe(&path)?;
        let mut warning = request.source_warning(&meta);
        loop {
            if let Some(message) = warning {
                if selected.on_ui(&self.main, cancel, move |ui| desktop_shell::confirm_owned(ui.window(), "文件操作", message, false))? != Some(true) {
                    return Ok(None);
                }
            }
            let latest = observe(request.choose_program_source(&self.root, &self.policy)?)?.0;
            if known == latest { return Ok(Some(Source::Ordinary(path, known))); }
            known = latest;
            warning = Some(CHANGED);
        }
    }

    fn dispatch(&self, selected: &Arc<Selected>, configuration: Configuration, source: &Source, line: Option<Line>,
        cancel: &AtomicBool, sent: &mut bool) -> Result<()> {
        require(configuration.program.is_file(), "所选应用程序不存在或无法访问，请在设置中重新选择。")?;
        let program = checked_program(&configuration.program)?;
        let mut arguments = configuration.arguments;
        let mut number = None;
        if arguments.iter().any(|argument| argument.contains("{line}")) {
            if let Some(line) = line {
                post(&self.main, |ui| {
                    if !ui.get_editor_preparation().is_empty() { ui.set_editor_preparation("正在确认文件内容…".into()); }
                });
                if same_bytes(source.path()?, &line.sha, cancel)? {
                    let id = selected.id.clone();
                    let revision = selected.revision.clone();
                    let confirmed_number = line.number;
                    if selected.on_ui(&self.main, cancel, move |ui| Ok(visible_line(ui, &id, &revision) == Some(line)))? == Some(true) {
                        number = Some(confirmed_number);
                    }
                }
            }
            if number.is_none() {
                let Some(owner) = selected.on_ui(&self.main, cancel, |ui| desktop_shell::owned_dialog_handle(ui.window()))?
                    else { return Ok(()); };
                if cancel.load(Ordering::Acquire) || desktop_shell::editor_prompt_on_worker(owner, "外部编辑器", NO_LINE,
                    MB_YESNO | MB_ICONQUESTION | MB_DEFBUTTON2)? != IDYES {
                    return Ok(());
                }
                arguments = vec!["{file}".to_owned()];
            }
        }
        require(self.page.lock().ok().and_then(|page| page.file_request(&selected.revision, &selected.id)).is_some(),
            "结果已刷新，请重新选择。")?;
        let path = source.path()?;
        if selected.on_ui(&self.main, cancel, |ui| {
            ui.set_editor_preparation("".into());
            Ok(())
        })?.is_none() || cancel.load(Ordering::Acquire) { return Ok(()); }
        *sent = true;
        result_shell::exchange("openEditor", json!({"path": path, "program": program,
            "template": arguments, "line": number}), &self.package)?;
        Ok(())
    }
}

pub(super) fn certificate(ui: &SearchWindow, item: &str, revision: &str, text: &str, selection: (i32, i32),
    label: &str, source: Option<&str>) {
    let proof = source.filter(|sha| package_entry::hex(sha) && line_number(label).is_some()).map(|sha| EditorHit {
        item: item.into(), revision: revision.into(), text: text.into(), start: selection.0, end: selection.1,
        label: label.into(), source_hash: sha.into(),
    });
    ui.set_editor_hit(proof.unwrap_or_default());
}

pub(super) fn wire(main: &SearchWindow, page: Arc<Mutex<MenuPage>>, jobs: mpsc::SyncSender<Command>,
    root: PathBuf, data: PathBuf, policy: Policy, package: PathBuf) {
    let action = Action { main: main.as_weak(), page, jobs, root, data, policy, package };
    let running = Rc::new(RefCell::new(None::<Arc<AtomicBool>>));
    let current = running.clone();
    let weak = main.as_weak();
    main.on_cancel_editor_preparation(move || {
        if let Some(cancel) = current.borrow().as_ref() { cancel.store(true, Ordering::Release); }
        if let Some(main) = weak.upgrade() { main.set_editor_preparation("".into()); }
    });
    // Cancellation hides the progress strip before the worker releases its source.
    let active = running.clone();
    main.on_editor_action_active(move || active.borrow().is_some());
    let finishing = running.clone();
    main.on_open_result_editor(move || {
        let Some(main) = action.main.upgrade() else { return };
        if running.borrow().is_some() || main.get_owned_dialog_open() || !main.get_result_menu_can_choose_program() { return; }
        let selected = Arc::new(Selected { id: main.get_result_menu_target().to_string(),
            revision: main.get_page_revision().to_string(), gesture: main.get_result_gesture_request() });
        if main.get_result_menu_revision().as_str() != selected.revision || !selected.current(&main) { return; }
        let Some(request) = action.page.lock().ok().and_then(|page| page.file_request(&selected.revision, &selected.id)) else { return };
        let line = visible_line(&main, &selected.id, &selected.revision);
        let cancel = Arc::new(AtomicBool::new(false));
        running.replace(Some(cancel.clone()));
        main.set_editor_preparation(if request.is_contained() { "正在准备只读副本…" } else { "正在确认文件内容…" }.into());
        let worker = action.clone();
        let spawned = thread::Builder::new().name("external-editor-open".into()).spawn(move || {
            let mut sent = false;
            let outcome = (|| -> Result<Option<&'static str>> {
                let config = editor_settings::load(&worker.data)?.ok_or(CONFIGURE)?;
                let Some(source) = worker.input(&request, &selected, &cancel)? else { return Ok(None) };
                let dispatch = worker.dispatch(&selected, config, &source, line, &cancel, &mut sent);
                if !sent {
                    if let Source::Contained(staged) = source { staged.discard()?; }
                }
                dispatch?;
                Ok(sent.then_some(if request.is_contained() { "已打开只读副本；如需修改，请另存。" } else { "" }))
            })().map_err(|error| error.to_string());
            post(&worker.main, move |ui| {
                ui.invoke_editor_preparation_finished();
                if let Some(message) = match outcome {
                    Ok(message) if selected.current(&ui) => message.map(str::to_owned),
                    Err(error) if sent || !cancel.load(Ordering::Acquire) && selected.current(&ui) => Some(error),
                    _ => None,
                } { ui.set_status(message.into()); }
            });
        });
        if let Err(error) = spawned {
            running.replace(None);
            main.set_editor_preparation("".into());
            main.set_status(format!("无法准备外部编辑器：{error}").into());
        }
    });
    let weak = main.as_weak();
    main.on_editor_preparation_finished(move || {
        finishing.replace(None);
        if let Some(main) = weak.upgrade() { main.set_editor_preparation("".into()); }
    });
}

#[cfg(test)]
mod tests {
    use super::line_number;

    #[test]
    fn requires_a_complete_physical_text_position() {
        assert_eq!(line_number("第 12 行，字符 3"), Some(12));
        for display in ["第 0 行，字符 1", "第 1 行，字符 0", "第 12 页", "第 3 行，字符 1 "] {
            assert_eq!(line_number(display), None);
        }
    }
}
