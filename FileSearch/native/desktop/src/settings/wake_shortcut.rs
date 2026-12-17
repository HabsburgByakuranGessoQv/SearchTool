use super::{condition_settings::read_bounded, desktop_shell, new_guid,
    profile_copy::{publish_move, DirectoryBinding}, report_transfer, require, Result, SearchWindow, SettingsWindow};
use slint::ComponentHandle;
use std::{cell::RefCell, fs::{self, OpenOptions}, io::Write, os::windows::fs::OpenOptionsExt, path::Path, rc::Rc, thread};
use windows::Win32::{Foundation::{ERROR_HOTKEY_ALREADY_REGISTERED, HWND}, UI::Input::KeyboardAndMouse::{
    MOD_ALT, MOD_CONTROL, MOD_NOREPEAT, RegisterHotKey, UnregisterHotKey,
}};

const ID: i32 = 0x4f15;
const KEY: u32 = b'F' as u32;
const FILE: &str = "wake-shortcut.json";
const LIMIT: u64 = 4096;
const CONFLICT: &str = "Ctrl+Alt+F 已被其他软件占用，未能启用。";
const UNAVAILABLE: &str = "快捷键暂时无法设置，请重试。";
const READ_ERROR: &str = "快捷键设置无法读取，本次未启用。可在设置中重新保存。";

pub(super) fn matches(id: usize, keys: isize) -> bool {
    id == ID as usize && keys == ((KEY << 16) | MOD_CONTROL.0 | MOD_ALT.0) as isize
}

fn parse(bytes: Option<&[u8]>) -> Result<bool> {
    let Some(bytes) = bytes else { return Ok(false) };
    require(bytes.len() as u64 <= LIMIT, READ_ERROR)?;
    report_transfer::parse(bytes)?["enabled"].as_bool().ok_or_else(|| READ_ERROR.into())
}

fn load(data: &Path) -> Result<bool> {
    let _directory = DirectoryBinding::open(data)?;
    parse(read_bounded(&data.join(FILE), LIMIT)?.as_deref())
}

fn save(data: &Path, enabled: bool) -> Result<()> {
    let _directory = DirectoryBinding::open(data)?;
    let target = data.join(FILE);
    let original = read_bounded(&target, LIMIT)?;
    let bytes = serde_json::to_vec(&serde_json::json!({"enabled": enabled}))?;
    let staged = data.join(format!("{FILE}.{}.tmp", new_guid()?));
    let mut file = OpenOptions::new().write(true).create_new(true).share_mode(0).open(&staged)?;
    let result = (|| {
        file.write_all(&bytes)?;
        file.sync_all()?;
        drop(file);
        require(read_bounded(&target, LIMIT)? == original, "快捷键设置已变化，请重新确认。")?;
        publish_move(&staged, &target, original.is_some())
    })();
    if result.is_err() { let _ = fs::remove_file(staged); }
    result
}

struct Change { requested: bool, previous_registration: bool }

#[derive(Default)]
struct Shortcut {
    hwnd: Option<HWND>,
    requested: bool,
    registered: bool,
    registration_error: Option<&'static str>,
    pending: Option<Change>,
}

impl Shortcut {
    fn register(&mut self, enabled: bool) -> std::result::Result<(), &'static str> {
        if self.registered == enabled { return Ok(()) }
        let hwnd = self.hwnd.ok_or(UNAVAILABLE)?;
        let result = unsafe {
            if enabled { RegisterHotKey(Some(hwnd), ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, KEY) }
            else { UnregisterHotKey(Some(hwnd), ID) }
        };
        result.map_err(|error| if enabled && error.code() == ERROR_HOTKEY_ALREADY_REGISTERED.to_hresult() {
            CONFLICT
        } else { UNAVAILABLE })?;
        self.registered = enabled;
        self.registration_error = None;
        Ok(())
    }

    fn refresh(&self, main: &SearchWindow, settings: &SettingsWindow) {
        let unavailable = self.requested && !self.registered;
        main.set_wake_shortcut_active(self.registered && (self.requested || self.pending.is_some()));
        settings.set_wake_confirmed(self.requested);
        settings.set_wake_checked(self.pending.as_ref().map_or(self.requested, |change| change.requested));
        settings.set_wake_available(self.hwnd.is_some());
        settings.set_wake_pending(self.pending.is_some());
        settings.set_wake_retry_visible(unavailable);
        settings.set_wake_hint(if unavailable { self.registration_error.unwrap_or(UNAVAILABLE).into() } else { "".into() });
    }
}

impl Drop for Shortcut {
    fn drop(&mut self) { let _ = self.register(false); }
}

pub(super) fn wire(main: &SearchWindow, settings: &SettingsWindow, data: &Path) {
    let state = Rc::new(RefCell::new(Shortcut::default()));
    let shortcut = state.clone();
    let (ui, dialog, path) = (main.as_weak(), settings.as_weak(), data.to_owned());
    settings.on_initialize_wake_shortcut(move || {
        let (Some(ui), Some(dialog)) = (ui.upgrade(), dialog.upgrade()) else { return };
        let mut shortcut = shortcut.borrow_mut();
        shortcut.hwnd = desktop_shell::main_hwnd(&ui).ok();
        match load(&path) {
            Ok(requested) => {
                shortcut.requested = requested;
                shortcut.registration_error = shortcut.register(requested).err();
            }
            Err(_) => dialog.set_wake_load_error(READ_ERROR.into()),
        }
        shortcut.refresh(&ui, &dialog);
    });

    let shortcut = state.clone();
    let (ui, dialog, path) = (main.as_weak(), settings.as_weak(), data.to_owned());
    settings.on_remember_wake_shortcut(move |requested| {
        let (Some(ui), Some(dialog)) = (ui.upgrade(), dialog.upgrade()) else { return };
        let mut shortcut = shortcut.borrow_mut();
        if shortcut.pending.is_some() || ui.get_exit_preparing() || ui.get_exit_pending() || shortcut.requested == requested {
            shortcut.refresh(&ui, &dialog);
            return;
        }
        let previous_registration = shortcut.registered;
        if let Err(error) = shortcut.register(requested) {
            dialog.set_appearance_status(error.into());
            shortcut.refresh(&ui, &dialog);
            return;
        }
        shortcut.pending = Some(Change { requested, previous_registration });
        shortcut.refresh(&ui, &dialog);
        dialog.set_appearance_status("".into());
        let path = path.clone();
        let reply = dialog.as_weak();
        if thread::Builder::new().spawn(move || {
            let saved = save(&path, requested).is_ok();
            let _ = reply.upgrade_in_event_loop(move |dialog| dialog.invoke_finish_wake_save(saved));
        }).is_err() {
            drop(shortcut);
            dialog.invoke_finish_wake_save(false);
        }
    });

    let shortcut = state.clone();
    let (ui, dialog) = (main.as_weak(), settings.as_weak());
    settings.on_finish_wake_save(move |saved| {
        let (Some(ui), Some(dialog)) = (ui.upgrade(), dialog.upgrade()) else { return };
        let mut shortcut = shortcut.borrow_mut();
        let Some(change) = shortcut.pending.take() else { return };
        let message = if saved {
            shortcut.requested = change.requested;
            dialog.set_wake_load_error("".into());
            ""
        } else if let Err(error) = shortcut.register(change.previous_registration) {
            shortcut.registration_error = Some(error);
            "快捷键设置未能恢复，请退出后重新打开软件。"
        } else {
            "快捷键设置未能保存，已保留原设置。"
        };
        shortcut.refresh(&ui, &dialog);
        if dialog.window().is_visible() { dialog.set_appearance_status(message.into()); }
        else if !message.is_empty() { ui.set_status(message.into()); }
    });

    let shortcut = state.clone();
    let (ui, dialog) = (main.as_weak(), settings.as_weak());
    settings.on_retry_wake_shortcut(move || {
        let (Some(ui), Some(dialog)) = (ui.upgrade(), dialog.upgrade()) else { return };
        let mut shortcut = shortcut.borrow_mut();
        if !shortcut.requested || shortcut.pending.is_some() || ui.get_exit_preparing() || ui.get_exit_pending() { return }
        shortcut.registration_error = shortcut.register(true).err();
        shortcut.refresh(&ui, &dialog);
        dialog.set_appearance_status(shortcut.registration_error.unwrap_or("").into());
    });

    settings.on_stop_wake_shortcut(move || { let _ = state.borrow_mut().register(false); });
}

#[cfg(test)]
#[test]
fn accepts_the_legacy_setting_and_exact_message_identity() {
    assert!(!parse(None).unwrap());
    assert!(parse(Some(br#"{"enabled":true}"#)).unwrap());
    assert!(!parse(Some(br#"{"enabled":false}"#)).unwrap());
    assert!(parse(Some(br#"{"enabled":"true"}"#)).is_err());
    assert!(parse(Some(b"{}")).is_err());
    assert!(parse(Some(&[b' '; 4097])).is_err());
    assert!(matches(0x4f15, 0x0046_0003));
    assert!(!matches(0x4f16, 0x0046_0003));
    assert!(!matches(0x4f15, 0x0046_0002));
}
