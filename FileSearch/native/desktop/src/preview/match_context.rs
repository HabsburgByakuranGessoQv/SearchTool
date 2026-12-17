use crate::{MatchContextWindow, Result, SearchWindow, SettingsWindow, desktop_preferences, desktop_shell};
use serde_json::{Map, Value, json};
use slint::{CloseRequestResponse, ComponentHandle, LogicalSize, Weak,
    winit_030::{WinitWindowAccessor, winit::platform::windows::WindowExtWindows}};
use std::{path::{Path, PathBuf}, thread};

const KEY: &str = "matchContext";
const MAX_LINES: u8 = 100;
const INVALID_INPUT: &str = "请输入 0 至 100 的整数。";
const INVALID_PREFERENCES: &str = "前后文设置无效，原文件已保留。";
const SAVE_ERROR: &str = "设置未能保存，请检查本机设置和目录权限。";

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(super) struct Options {
    pub before: u8,
    pub after: u8,
    pub enabled: bool,
}

impl Default for Options {
    fn default() -> Self { Self { before: 1, after: 1, enabled: true } }
}

impl Options {
    pub(super) fn read(fields: &Map<String, Value>) -> Result<Self> {
        let Some(value) = fields.get(KEY) else { return Ok(Self::default()); };
        let value = value.as_object().ok_or(INVALID_PREFERENCES)?;
        let lines = |key: &str| -> Result<u8> {
            value.get(key).and_then(Value::as_u64).filter(|&value| value <= u64::from(MAX_LINES))
                .map(|value| value as u8).ok_or_else(|| INVALID_PREFERENCES.into())
        };
        let enabled = match value.get("enabled") {
            None => true,
            Some(Value::Bool(enabled)) => *enabled,
            _ => return Err(INVALID_PREFERENCES.into()),
        };
        Ok(Self { before: lines("beforeLines")?, after: lines("afterLines")?, enabled })
    }

    fn load(data: &Path) -> Result<Self> { Self::read(&desktop_preferences::load(data)?) }

    fn from_editor(view: &MatchContextWindow) -> Result<Self> {
        let lines = |value: &str| -> Result<u8> {
            if !value.bytes().all(|byte| byte.is_ascii_digit()) { return Err(INVALID_INPUT.into()); }
            value.parse::<u8>().ok().filter(|&value| value <= MAX_LINES).ok_or_else(|| INVALID_INPUT.into())
        };
        Ok(Self { before: lines(&view.get_before_lines())?, after: lines(&view.get_after_lines())?,
            enabled: view.get_context_enabled() })
    }

    fn wire_value(self) -> Value {
        json!({"beforeLines": self.before, "afterLines": self.after, "enabled": self.enabled})
    }

    fn save(self, data: &Path) -> Result<()> {
        desktop_preferences::update(data, |fields| {
            Self::read(fields)?;
            let value = self.wire_value();
            if fields.get(KEY) == Some(&value) { return Ok(false); }
            fields.insert(KEY.into(), value);
            Ok(true)
        })
    }
}

pub(super) fn freeze_for_start(data: &Path, request: &mut Value) {
    request[KEY] = Options::load(data).unwrap_or_default().wire_value();
}

pub(super) fn frozen(request: &Value) -> Result<Option<Options>> {
    let fields = request.as_object().ok_or(INVALID_PREFERENCES)?;
    if fields.get(KEY).is_none_or(Value::is_null) { return Ok(None); }
    Options::read(fields).map(Some)
}

#[derive(Clone)]
struct Dialog {
    main: Weak<SearchWindow>,
    owner: Weak<SettingsWindow>,
    view: Weak<MatchContextWindow>,
    data: PathBuf,
}

impl Dialog {
    fn open(&self) {
        let (Some(main), Some(owner), Some(view)) = (self.main.upgrade(), self.owner.upgrade(), self.view.upgrade()) else { return; };
        if !owner.window().is_visible() || view.window().is_visible() || !desktop_shell::accepts_input(owner.window())
            || main.get_exit_preparing() || main.get_exit_pending() { return; }
        let loaded = Options::load(&self.data);
        let options = loaded.as_ref().copied().unwrap_or_default();
        view.set_ui_font(main.get_ui_font());
        view.set_before_lines(options.before.to_string().into());
        view.set_after_lines(options.after.to_string().into());
        view.set_context_enabled(options.enabled);
        view.set_feedback(loaded.err().map(|error| error.to_string()).unwrap_or_default().into());
        view.window().set_size(LogicalSize::new(364., 311.));
        if let Err(error) = desktop_shell::show_window_owned_by_rounded(owner.window(), owner.window(), view.window()) {
            owner.set_appearance_status(format!("无法打开匹配前后文：{error}").into());
        } else {
            view.invoke_focus_first();
        }
    }

    fn close(&self) {
        let (Some(main), Some(owner), Some(view)) = (self.main.upgrade(), self.owner.upgrade(), self.view.upgrade()) else { return; };
        if view.get_saving() || !view.window().is_visible() { return; }
        desktop_shell::hide_child_window(owner.window(), view.window());
        owner.invoke_focus_match_context();
        crate::finish_deferred_session_notice(&main);
    }

    fn save(&self) {
        let (Some(main), Some(view)) = (self.main.upgrade(), self.view.upgrade()) else { return; };
        if !view.window().is_visible() || view.get_saving() || main.get_exit_preparing() || main.get_exit_pending() { return; }
        let value = match Options::from_editor(&view) {
            Ok(value) => value,
            Err(error) => { view.set_feedback(error.to_string().into()); return; }
        };
        view.set_saving(true);
        view.set_feedback("".into());
        let dialog = self.clone();
        let launch = thread::Builder::new().name("match-context-settings".into()).spawn(move || {
            let result = value.save(&dialog.data).map_err(|error| error.to_string());
            let _ = slint::invoke_from_event_loop(move || {
                let Some(view) = dialog.view.upgrade() else { return; };
                view.set_saving(false);
                match result {
                    Ok(()) => dialog.close(),
                    Err(error) => view.set_feedback(format!("{SAVE_ERROR}\n{error}").into()),
                }
            });
        });
        if let Err(error) = launch {
            view.set_saving(false);
            view.set_feedback(format!("{SAVE_ERROR}\n{error}").into());
        }
    }
}

pub(super) fn wire(main: &SearchWindow, owner: &SettingsWindow, view: &MatchContextWindow, data: &Path) {
    let _ = view.window().with_winit_window(|window| window.set_skip_taskbar(true));
    desktop_shell::track_window_icons(view.window());
    let dialog = Dialog { main: main.as_weak(), owner: owner.as_weak(), view: view.as_weak(), data: data.to_owned() };
    let open = dialog.clone();
    owner.on_open_match_context(move || open.open());
    let save = dialog.clone();
    view.on_save(move || save.save());
    let close = dialog.clone();
    view.on_dismiss(move || close.close());
    view.window().on_close_requested(move || { dialog.close(); CloseRequestResponse::KeepWindowShown });
}
