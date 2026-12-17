use crate::{desktop_shell, AdvancedConditionsWindow, AdvancedDraft, ScanResourceWindow, SearchWindow};
use slint::{winit_030::WinitWindowAccessor, CloseRequestResponse, ComponentHandle, LogicalSize, Weak};

fn limit(text: &str, enabled: bool, minimum: i32, maximum: i32) -> Option<i32> {
    if !enabled { return Some(0); }
    let text = text.trim();
    if !text.bytes().all(|byte| byte.is_ascii_digit()) { return None; }
    text.parse::<i32>().ok().filter(|value| (minimum..=maximum).contains(value))
}

#[derive(Clone)]
struct ResourceEditor {
    main: Weak<SearchWindow>,
    advanced: Weak<AdvancedConditionsWindow>,
    dialog: Weak<ScanResourceWindow>,
}

impl ResourceEditor {
    fn open(&self, nested: bool) {
        let (Some(main), Some(advanced), Some(dialog)) =
            (self.main.upgrade(), self.advanced.upgrade(), self.dialog.upgrade()) else { return };
        if main.get_section() != 0 || !main.get_ready() || main.get_busy() || main.get_scanning()
            || main.get_index_running() || main.get_exit_pending() || main.get_exit_preparing()
            || main.get_owned_dialog_open() != nested || advanced.window().is_visible() != nested
            || dialog.window().is_visible() {
            return;
        }
        let (owner, fields) = if nested { (advanced.window(), advanced.global::<AdvancedDraft>()) }
            else { (main.window(), main.global::<AdvancedDraft>()) };
        let cpu = fields.get_scan_cpu();
        let read = fields.get_scan_read();
        dialog.set_cpu_limited(cpu != 0);
        dialog.set_read_limited(read != 0);
        dialog.set_cpu_value(if cpu == 0 { 50 } else { cpu }.to_string().into());
        dialog.set_read_value(if read == 0 { 20 } else { read }.to_string().into());
        dialog.set_error("".into());
        dialog.set_dark(main.get_dark());
        dialog.set_ui_font(main.get_ui_font());
        dialog.window().set_size(LogicalSize::new(404., 321.));
        main.set_owned_dialog_open(true);
        match desktop_shell::show_window_owned_by(owner, owner, dialog.window()) {
            Ok(()) => dialog.invoke_focus_first(),
            Err(error) => {
                main.set_owned_dialog_open(nested);
                main.set_status(format!("未打开扫描占用：{error}").into());
            }
        }
    }

    fn close(&self, accept: bool) {
        let (Some(main), Some(advanced), Some(dialog)) =
            (self.main.upgrade(), self.advanced.upgrade(), self.dialog.upgrade()) else { return };
        if !dialog.window().is_visible() { return; }
        let nested = advanced.window().is_visible();
        let (owner, fields) = if nested { (advanced.window(), advanced.global::<AdvancedDraft>()) }
            else { (main.window(), main.global::<AdvancedDraft>()) };
        if accept && !main.get_exit_pending() && !main.get_exit_preparing() {
            let Some(cpu) = limit(&dialog.get_cpu_value(), dialog.get_cpu_limited(), 10, 100) else {
                dialog.set_error("处理器用量上限请输入10到100之间的整数。".into());
                dialog.invoke_focus_invalid(true);
                return;
            };
            let Some(read) = limit(&dialog.get_read_value(), dialog.get_read_limited(), 1, 1024) else {
                dialog.set_error("读取速度上限请输入1到1024之间的整数。".into());
                dialog.invoke_focus_invalid(false);
                return;
            };
            fields.set_scan_cpu(cpu);
            fields.set_scan_read(read);
        }
        desktop_shell::hide_child_window(owner, dialog.window());
        main.set_owned_dialog_open(nested);
        if nested || main.get_more_conditions_inline() {
            fields.set_scan_resource_focus(fields.get_scan_resource_focus() + 1);
        }
        crate::finish_deferred_session_notice(&main);
    }
}

pub(super) fn wire(main: &SearchWindow, advanced: &AdvancedConditionsWindow, dialog: &ScanResourceWindow) {
    let _ = dialog.window().has_winit_window();
    desktop_shell::track_window_icons(dialog.window());
    let link = ResourceEditor { main: main.as_weak(), advanced: advanced.as_weak(), dialog: dialog.as_weak() };
    let open = link.clone();
    main.global::<AdvancedDraft>().on_edit_scan_resources(move || open.open(false));
    let open = link.clone();
    advanced.global::<AdvancedDraft>().on_edit_scan_resources(move || open.open(true));
    let close = link.clone();
    dialog.on_confirm(move || close.close(true));
    let close = link.clone();
    dialog.on_cancel(move || close.close(false));
    dialog.on_limit_input(|text, limit| {
        let mut output = String::new();
        let mut units = 0;
        for character in text.chars() {
            units += character.len_utf16();
            if units > limit as usize { break; }
            output.push(character);
        }
        output.into()
    });
    dialog.window().on_close_requested(move || {
        link.close(false);
        CloseRequestResponse::KeepWindowShown
    });
}

