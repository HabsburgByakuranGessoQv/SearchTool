use super::{desktop_preferences::{self, Reminders}, desktop_shell, finish_deferred_session_notice,
    startup_registration::{Registration, State, CONFLICT}, SearchWindow, SettingsWindow};
use slint::{winit_030::WinitWindowAccessor, CloseRequestResponse, ComponentHandle, LogicalSize};
use std::{cell::Cell, path::Path, rc::Rc};
use windows::{core::{w, HSTRING, PCWSTR}, Win32::UI::{Shell::ShellExecuteW, WindowsAndMessaging::SW_SHOWNORMAL}};

fn dismiss(main: &SearchWindow, settings: &SettingsWindow) -> bool {
    if !settings.window().is_visible() || !desktop_shell::accepts_input(settings.window()) || settings.get_preview_style_saving() || settings.get_cache_busy() {
        return false;
    }
    desktop_shell::hide_owned_window(main, settings.window());
    main.set_owned_dialog_open(false);
    main.invoke_focus_application_menu_button();
    finish_deferred_session_notice(main);
    true
}

fn show_reminders(dialog: &SettingsWindow, reminders: Reminders) {
    dialog.set_completion_reminder(reminders.completion);
    dialog.set_first_match_reminder(reminders.first_match);
    dialog.set_reminder_sound(reminders.sound);
}

fn refresh_startup(dialog: &SettingsWindow, startup: Option<&Result<Registration, String>>) -> Option<String> {
    let (state, message) = match startup {
        Some(Ok(registration)) => match registration.read() {
            Ok(State::Conflict) => (None, Some(CONFLICT.to_owned())),
            Ok(state) => (Some(state), None),
            Err(error) => (None, Some(format!("无法读取开机启动设置。{error}"))),
        },
        Some(Err(message)) => (None, Some(message.clone())),
        None => (None, None),
    };
    dialog.set_startup_available(state.is_some());
    dialog.set_startup_checked(state == Some(State::Enabled));
    message
}

pub(super) fn wire(main: &SearchWindow, settings: &SettingsWindow, data: &Path, reminders: &Rc<Cell<Reminders>>,
    startup: Option<Result<Registration, String>>) {
    let _ = settings.window().has_winit_window();
    desktop_shell::track_window_icons(settings.window());
    let ui = main.as_weak();
    let dialog = settings.as_weak();
    let recovery_reminders=reminders.clone();
    let recovery_main=main.as_weak();
    let recovery_dialog=settings.as_weak();
    let recovery_folder=data.to_owned();
    settings.on_recover_preferences(move || {
        let (Some(ui),Some(dialog))=(recovery_main.upgrade(),recovery_dialog.upgrade()) else {return;};
        if ui.get_exit_preparing() || ui.get_exit_pending() || dialog.get_preview_style_saving() || dialog.get_cache_busy() {return;}
        let result=desktop_shell::confirm_owned(dialog.window(),"恢复设置",
            "设置无法读取或缺失。恢复后会保留原文件或已有备份，并使用默认设置。是否继续？",false)
            .and_then(|confirmed| if confirmed {desktop_preferences::recover_defaults(&recovery_folder).map(|_|true)}else{Ok(false)});
        match result {
            Ok(false)=>return,
            Err(error)=>{ dialog.set_appearance_status(error.to_string().into()); return; }
            Ok(true)=>(),
        }
        recovery_reminders.set(Reminders::default());
        show_reminders(&dialog,recovery_reminders.get());
        let (view,fraction)=desktop_preferences::rule_layout(&Default::default());
        ui.set_rule_view(view);
        ui.set_rule_structure_fraction(fraction);
        ui.set_appearance_mode(0);
        dialog.set_appearance_mode(0);
        ui.set_preferred_preview_mode(0);
        crate::advanced_conditions::show_execution(&ui.global::<crate::AdvancedDraft>(),Default::default());
        crate::preview_appearance::Appearance::default().apply(&ui);
        ui.set_preview_wrap(true);
        dialog.set_preview_style_font(0);
        dialog.set_preview_style_size(3);
        dialog.set_preview_style_rule_marks(true);
        dialog.set_preview_style_find_marks(true);
        dialog.set_preview_style_load_error("".into());
        dialog.set_preview_style_status("".into());
        dialog.set_recoverable(false);
        dialog.set_appearance_status("默认设置已恢复，原文件已保留；文档解析缓存的后台状态尚未确认，请展开该设置刷新核对。".into());
        dialog.invoke_cache_action(5,false);
    });
    let initial_reminders = reminders.clone();
    let initial_startup = startup.clone();
    let preference_folder=data.to_owned();
    main.on_open_settings(move || {
        let (Some(ui), Some(dialog)) = (ui.upgrade(), dialog.upgrade()) else { return; };
        if dialog.window().is_visible() {
            if desktop_shell::accepts_input(dialog.window()) {
                let _ = dialog.window().with_winit_window(|window| {
                    window.set_minimized(false);
                    window.focus_window();
                });
            }
            return;
        }
        if ui.get_owned_dialog_open() || ui.get_exit_preparing() || ui.get_exit_pending() { return; }
        let idle = !ui.get_scanning() && !ui.get_index_running();
        dialog.set_recoverable(desktop_preferences::recoverable(&preference_folder));
        dialog.set_ui_font(ui.get_ui_font());
        let style = ui.get_preview_text_style();
        dialog.set_preview_style_font(style.font_index);
        dialog.set_preview_style_size(style.size - 10);
        dialog.set_preview_style_rule_marks(style.rule_marks);
        dialog.set_preview_style_find_marks(style.find_marks);
        dialog.set_preview_style_status(dialog.get_preview_style_load_error());
        dialog.set_appearance_mode(ui.get_appearance_mode());
        let status = refresh_startup(&dialog, initial_startup.as_ref());
        dialog.set_appearance_status(status.map(Into::into).unwrap_or_else(|| dialog.get_wake_load_error()));
        dialog.set_wake_checked(dialog.get_wake_confirmed());
        show_reminders(&dialog, initial_reminders.get());
        dialog.set_types_enabled(idle);
        dialog.set_index_enabled(idle);
        dialog.set_mcp_available(ui.get_mcp_available());
        dialog.set_data_profiles_enabled(ui.get_data_profiles_enabled());
        let _ = dialog.window().with_winit_window(|window| {
            window.set_minimized(false);
            window.set_maximized(false);
        });
        dialog.window().set_size(LogicalSize::new(604.0, 461.0));
        ui.set_owned_dialog_open(true);
        match desktop_shell::show_owned_window(&ui, dialog.window()) {
            Ok(()) => dialog.invoke_initialize(),
            Err(error) => {
                ui.set_owned_dialog_open(false);
                ui.set_status(format!("无法打开设置：{error}").into());
            }
        }
    });

    let ui = main.as_weak();
    let dialog = settings.as_weak();
    settings.on_remember_startup(move |enabled| {
        let (Some(ui), Some(dialog)) = (ui.upgrade(), dialog.upgrade()) else { return; };
        let mut failed = None;
        if !ui.get_exit_preparing() && !ui.get_exit_pending() {
            if let Some(Ok(registration)) = startup.as_ref() {
                failed = registration.set_enabled(enabled).err();
            }
        }
        let status = refresh_startup(&dialog, startup.as_ref())
            .or_else(|| failed.map(|error| format!("无法保存开机启动设置。{error}")));
        dialog.set_appearance_status(status.unwrap_or_default().into());
    });

    let ui = main.as_weak();
    let dialog = settings.as_weak();
    let close = move || {
        if let (Some(ui), Some(dialog)) = (ui.upgrade(), dialog.upgrade()) { dismiss(&ui, &dialog); }
    };
    settings.on_dismiss(close.clone());
    settings.window().on_close_requested(move || { close(); CloseRequestResponse::KeepWindowShown });

    let ui = main.as_weak();
    let dialog = settings.as_weak();
    let folder = data.to_owned();
    settings.on_remember_appearance_mode(move |mode| {
        let (Some(ui), Some(dialog)) = (ui.upgrade(), dialog.upgrade()) else { return; };
        if ui.get_exit_preparing() || ui.get_exit_pending() { return; }
        ui.set_appearance_mode(mode);
        let status = match desktop_preferences::remember_appearance_mode(&folder, mode) {
            Ok(()) => String::new(),
            Err(error) => format!("当前会话已采用所选主题设置，保存失败。{error}"),
        };
        dialog.set_appearance_status(status.into());
    });

    let ui = main.as_weak();
    let dialog = settings.as_weak();
    let folder = data.to_owned();
    let reminders = reminders.clone();
    settings.on_remember_reminder(move |setting, requested| {
        let (Some(ui), Some(dialog)) = (ui.upgrade(), dialog.upgrade()) else { return; };
        let mut confirmed = reminders.get();
        if !ui.get_exit_preparing() && !ui.get_exit_pending() {
            match confirmed.save(&folder, setting, requested) {
                Ok(()) => {
                    reminders.set(confirmed);
                    dialog.set_appearance_status("".into());
                }
                Err(error) => dialog.set_appearance_status(format!("提醒设置未能保存：{error}").into()),
            }
        }
        show_reminders(&dialog, confirmed);
    });

    let dialog = settings.as_weak();
    let folder = HSTRING::from(data.as_os_str());
    settings.on_open_data_folder(move || {
        let Some(dialog) = dialog.upgrade() else { return; };
        let result = unsafe { ShellExecuteW(None, w!("open"), &folder, PCWSTR::null(), PCWSTR::null(), SW_SHOWNORMAL) };
        let message = if result.0 as isize <= 32 { "无法打开数据目录。" } else { "" };
        dialog.set_appearance_status(message.into());
    });

    let ui = main.as_weak();
    let dialog = settings.as_weak();
    let leave = move |action: fn(&SearchWindow)| {
        if let (Some(ui), Some(dialog)) = (ui.upgrade(), dialog.upgrade()) {
            if dismiss(&ui, &dialog) && !ui.get_exit_pending() && !ui.get_exit_preparing() { action(&ui); }
        }
    };
    let ui = main.as_weak();
    settings.on_open_mcp(move || { if let Some(ui) = ui.upgrade() { ui.invoke_mcp_open(); } });
    let open = leave.clone();
    settings.on_open_about(move || open(SearchWindow::invoke_open_about));
    settings.on_open_data_location(move || leave(|ui| {
        ui.set_data_draft_label(ui.get_data_next_label());
        ui.set_data_copy_confirm(false);
        ui.set_section(5);
    }));
}
