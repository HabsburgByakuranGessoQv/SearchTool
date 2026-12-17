use super::{desktop_shell, editor_settings::{self, Configuration, Draft}, ExternalEditorWindow, SearchWindow, SettingsWindow};
use slint::{winit_030::{winit::platform::windows::WindowExtWindows, WinitWindowAccessor}, CloseRequestResponse,
    ComponentHandle, LogicalSize, Weak};
use std::{path::{Path, PathBuf}, sync::{Arc, Mutex}, thread};
use windows::Win32::UI::WindowsAndMessaging::{MB_ICONWARNING, MB_OK};

const RECOVERY: &str = "外部编辑器设置无法读取。恢复后会保留原设置备份，并清除当前配置。是否继续？";
const UNREADABLE: &str = "外部编辑器设置无法读取，原设置已保留。";
const RECOVERY_TITLE: &str = "恢复外部编辑器设置";

#[derive(Clone)]
struct Dialog {
    main: Weak<SearchWindow>,
    owner: Weak<SettingsWindow>,
    view: Weak<ExternalEditorWindow>,
    data: PathBuf,
    draft: Arc<Mutex<Option<Draft>>>,
}

impl Dialog {
    fn open(&self) {
        let (Some(main), Some(owner), Some(view)) = (self.main.upgrade(), self.owner.upgrade(), self.view.upgrade()) else { return };
        if view.window().is_visible() || !owner.window().is_visible() || !desktop_shell::accepts_input(owner.window()) ||
            owner.get_external_editor_loading() || main.get_exit_pending() || main.get_exit_preparing() { return; }
        self.prepare(&owner, None);
    }

    fn prepare(&self, owner: &SettingsWindow, recovery: Option<Draft>) {
        let Ok(window) = desktop_shell::owned_dialog_handle(owner.window()) else {
            desktop_shell::warn_owned(owner.window(), "外部编辑器", UNREADABLE);
            return;
        };
        owner.set_external_editor_loading(true);
        let dialog = self.clone();
        let recovering = recovery.is_some();
        let spawned = thread::Builder::new().name("external-editor-settings".into()).spawn(move || {
            let draft = match recovery {
                Some(opened) => editor_settings::recover(&dialog.data, &opened),
                None => editor_settings::inspect(&dialog.data),
            };
            let draft = match draft {
                Ok(draft) => Some(draft),
                Err(error) => {
                    let (title, message) = if recovering { (RECOVERY_TITLE, error.to_string()) }
                        else { ("外部编辑器", UNREADABLE.to_owned()) };
                    let _ = desktop_shell::editor_prompt_on_worker(window, title, &message, MB_OK | MB_ICONWARNING);
                    None
                }
            };
            let _ = slint::invoke_from_event_loop(move || dialog.open_ready(draft));
        });
        if spawned.is_err() {
            owner.set_external_editor_loading(false);
            desktop_shell::warn_owned(owner.window(), "外部编辑器", UNREADABLE);
        }
    }

    fn open_ready(&self, result: Option<Draft>) {
        let (Some(main), Some(owner), Some(view)) = (self.main.upgrade(), self.owner.upgrade(), self.view.upgrade()) else { return };
        owner.set_external_editor_loading(false);
        if !owner.window().is_visible() || view.window().is_visible() || !desktop_shell::accepts_input(owner.window()) ||
            main.get_exit_pending() || main.get_exit_preparing() { return; }
        let Some(opened) = result else { return; };
        if opened.recovery.is_some() {
            if desktop_shell::confirm_with_default_cancel(owner.window(), RECOVERY_TITLE, RECOVERY).unwrap_or(false) &&
                owner.window().is_visible() && !main.get_exit_pending() && !main.get_exit_preparing() {
                self.prepare(&owner, Some(opened));
            }
            return;
        }
        view.set_ui_font(main.get_ui_font());
        let value = opened.value.as_ref();
        view.set_program(value.map_or_else(String::new, |config| config.program.to_string_lossy().into_owned()).into());
        view.set_mode(value.map_or(0, Configuration::preset));
        view.set_arguments(value.map_or_else(|| "{file}".to_owned(), |config| config.arguments.join("\n")).into());
        view.set_feedback("".into());
        view.window().set_size(LogicalSize::new(504., 381.));
        *self.draft.lock().unwrap() = Some(opened);
        if let Err(error) = desktop_shell::show_window_owned_by_rounded(owner.window(), owner.window(), view.window()) {
            self.draft.lock().unwrap().take();
            owner.set_appearance_status(format!("无法打开外部编辑器设置：{error}").into());
        } else { view.invoke_focus_first(); }
    }

    fn close(&self) {
        let (Some(main), Some(owner), Some(view)) = (self.main.upgrade(), self.owner.upgrade(), self.view.upgrade()) else { return };
        if view.get_saving() || !view.window().is_visible() || !desktop_shell::accepts_input(view.window()) { return; }
        self.draft.lock().unwrap().take();
        desktop_shell::hide_child_window(owner.window(), view.window());
        owner.invoke_focus_external_editor();
        super::finish_deferred_session_notice(&main);
    }

    fn save(&self, remove: bool) {
        let (Some(main), Some(view)) = (self.main.upgrade(), self.view.upgrade()) else { return };
        if view.get_saving() || !view.window().is_visible() || !desktop_shell::accepts_input(view.window()) ||
            main.get_exit_pending() || main.get_exit_preparing() { return; }
        let (program, mode, arguments) = (view.get_program().to_string(), view.get_mode(), view.get_arguments().to_string());
        view.set_saving(true);
        view.set_feedback("".into());
        let dialog = self.clone();
        let launched = thread::Builder::new().name("external-editor-settings-save".into()).spawn(move || {
            let saved = (|| -> super::Result<()> {
                let value = (!remove).then(|| Configuration::from_form(&program, mode, &arguments)).transpose()?;
                let draft = dialog.draft.lock().map_err(|_| "外部编辑器设置当前不可用。")?;
                editor_settings::save(&dialog.data, draft.as_ref().ok_or("请重新打开外部编辑器设置。")?, value.as_ref())
            })().map_err(|error| error.to_string());
            let _ = slint::invoke_from_event_loop(move || {
                let Some(view) = dialog.view.upgrade() else { return };
                view.set_saving(false);
                match saved {
                    Ok(()) => dialog.close(),
                    Err(error) => view.set_feedback(error.into()),
                }
            });
        });
        if let Err(error) = launched {
            view.set_saving(false);
            view.set_feedback(format!("设置未能保存，原设置已保留。{error}").into());
        }
    }
}

pub(super) fn wire(main: &SearchWindow, owner: &SettingsWindow, view: &ExternalEditorWindow, data: &Path) {
    let _ = view.window().with_winit_window(|window| window.set_skip_taskbar(true));
    desktop_shell::track_window_icons(view.window());
    let dialog = Dialog { main: main.as_weak(), owner: owner.as_weak(), view: view.as_weak(),
        data: data.to_owned(), draft: Arc::default() };
    let handler = dialog.clone();
    owner.on_open_external_editor(move || handler.open());
    let handler = dialog.clone();
    view.on_save(move |remove| handler.save(remove));
    let handler = dialog.clone();
    view.on_dismiss(move || handler.close());
    view.window().on_close_requested(move || { dialog.close(); CloseRequestResponse::KeepWindowShown });
}
