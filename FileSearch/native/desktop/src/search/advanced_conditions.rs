use crate::{AdvancedConditionsWindow, AdvancedDraft, Command, SearchWindow,
    desktop_shell, file_attribute_input::{date_display, size_display}, file_dates::MODE_ORDER,
    folder_editor, scan_conditions::{AttributeText, BodyScope, Draft},
    scan_draft, submit};
use slint::{CloseRequestResponse, ComponentHandle, winit_030::WinitWindowAccessor};
use std::sync::mpsc::SyncSender;

// Mirror the values show_fields places in the editable controls so a restored
// form and the same untouched form read back from the UI compare equally.
pub(super) fn rendered_draft(mut draft: Draft) -> Draft {
    if draft.attribute_text.is_none() {
        draft.attribute_text = Some(AttributeText {
            minimum: size_display(&draft.minimum), maximum: size_display(&draft.maximum),
            after: date_display(&draft.date_after), before: date_display(&draft.date_before),
        });
        if draft.recent_days.is_empty() { draft.recent_days = "7".into(); }
    }
    draft
}

pub(super) fn read_fields(view: &AdvancedDraft<'_>, draft: &mut Draft) {
    draft.name_case = view.get_scan_name_case();
    draft.extensions = view.get_scan_extensions().into();
    draft.minimum = view.get_scan_minimum_source().into();
    draft.maximum = view.get_scan_maximum_source().into();
    draft.target = view.get_scan_target();
    draft.attributes = [view.get_scan_readonly(), view.get_scan_hidden(),
        view.get_scan_system(), view.get_scan_archive_attribute()];
    draft.filesystem_attributes = [view.get_scan_compressed(), view.get_scan_encrypted(),
        view.get_scan_sparse(), view.get_scan_not_indexed()];
    draft.archives = view.get_scan_archives();
    draft.mail = view.get_scan_mail();
    draft.expand_tar = view.get_scan_expand_tar();
    draft.date_kind = view.get_scan_date_kind();
    draft.date_mode = MODE_ORDER.get(view.get_scan_date_mode() as usize).copied().unwrap_or(-1);
    draft.date_after = view.get_scan_date_after_source().into();
    draft.date_before = view.get_scan_date_before_source().into();
    draft.custom_date_range = serde_json::from_str(&view.get_scan_custom_dates()).ok();
    draft.attribute_text = Some(AttributeText {
        minimum: view.get_scan_minimum().into(), maximum: view.get_scan_maximum().into(),
        after: view.get_scan_date_after().into(), before: view.get_scan_date_before().into(),
    });
    draft.recent_days = view.get_scan_recent_days().into();
    draft.execution = crate::scan_execution::Settings {
        speed: view.get_scan_speed(),
        cpu: (view.get_scan_cpu() != 0).then(|| view.get_scan_cpu()),
        read: (view.get_scan_read() != 0).then(|| view.get_scan_read()),
        strategy: view.get_scan_strategy(),
        defer: view.get_scan_defer_counts(),
    };
    draft.encoding = view.get_scan_encoding();
    draft.line_endings = view.get_scan_line_endings();
    draft.unknown_text = view.get_scan_unknown_text();
    draft.compressed_document_mode = view.get_scan_document_mode();
    draft.disabled_document_readers = view.get_scan_disabled_readers().into();
    draft.filter_readers = view.get_scan_filter_readers().into();
    draft.converter_readers = view.get_scan_converter_readers().into();
    draft.excluded_locations = view.get_scan_excluded_locations().into();
    let (primary, additional) = folder_editor::read_fields(view);
    draft.folder_include = primary.include;
    draft.folder_exclude = primary.exclude;
    draft.folder_case = primary.match_case;
    draft.folder_mode = primary.mode;
    draft.folder_groups = additional;
}

pub(super) fn show_fields(view: &AdvancedDraft<'_>, draft: &Draft) {
    view.set_scan_name_case(draft.name_case);
    if view.get_scan_extensions() != draft.extensions.as_str() || view.get_scan_target() != draft.target {
        view.set_type_preset_index(0);
    }
    view.set_scan_extensions(draft.extensions.as_str().into());
    view.set_scan_minimum_source(draft.minimum.as_str().into());
    view.set_scan_maximum_source(draft.maximum.as_str().into());
    view.set_scan_date_after_source(draft.date_after.as_str().into());
    view.set_scan_date_before_source(draft.date_before.as_str().into());
    if let Some(text) = &draft.attribute_text {
        view.set_scan_minimum(text.minimum.as_str().into());
        view.set_scan_maximum(text.maximum.as_str().into());
        view.set_scan_date_after(text.after.as_str().into());
        view.set_scan_date_before(text.before.as_str().into());
    } else {
        view.set_scan_minimum(size_display(&draft.minimum).into());
        view.set_scan_maximum(size_display(&draft.maximum).into());
        view.set_scan_date_after(date_display(&draft.date_after).into());
        view.set_scan_date_before(date_display(&draft.date_before).into());
    }
    view.set_scan_target(draft.target);
    let [read_only, hidden, system, archive] = draft.attributes;
    view.set_scan_readonly(read_only);
    view.set_scan_hidden(hidden);
    view.set_scan_system(system);
    view.set_scan_archive_attribute(archive);
    let [compressed, encrypted, sparse, not_indexed] = draft.filesystem_attributes;
    view.set_scan_compressed(compressed);
    view.set_scan_encrypted(encrypted);
    view.set_scan_sparse(sparse);
    view.set_scan_not_indexed(not_indexed);
    view.set_scan_archives(draft.archives);
    view.set_scan_mail(draft.mail);
    view.set_scan_expand_tar(draft.expand_tar);
    view.set_scan_date_kind(draft.date_kind);
    view.set_scan_date_mode(MODE_ORDER.iter().position(|mode| *mode == draft.date_mode).unwrap_or(0) as i32);
    if draft.recent_days.is_empty() && draft.attribute_text.is_none() {
        view.set_scan_recent_days("7".into());
    } else {
        view.set_scan_recent_days(draft.recent_days.as_str().into());
    }
    view.set_scan_custom_dates(draft.custom_date_range.as_ref().and_then(|range| serde_json::to_string(range).ok()).unwrap_or_default().into());
    show_execution(view, draft.execution);
    view.set_scan_encoding(draft.encoding);
    view.set_scan_line_endings(draft.line_endings);
    view.set_scan_unknown_text(draft.unknown_text);
    view.set_scan_document_mode(draft.compressed_document_mode);
    view.set_scan_disabled_readers(draft.disabled_document_readers.as_str().into());
    view.set_scan_filter_readers(draft.filter_readers.as_str().into());
    view.set_scan_converter_readers(draft.converter_readers.as_str().into());
    view.set_scan_excluded_locations(draft.excluded_locations.as_str().into());
    folder_editor::show_fields(view, &crate::scan_conditions::FolderDraft {
        include: draft.folder_include.clone(), exclude: draft.folder_exclude.clone(),
        match_case: draft.folder_case, mode: draft.folder_mode,
    }, &draft.folder_groups);
}

pub(super) fn show_execution(view: &AdvancedDraft<'_>, execution: crate::scan_execution::Settings) {
    view.set_scan_speed(execution.speed);
    view.set_scan_cpu(execution.cpu.unwrap_or_default());
    view.set_scan_read(execution.read.unwrap_or_default());
    view.set_scan_strategy(execution.strategy);
    view.set_scan_defer_counts(execution.defer);
}

pub(super) fn read_body_scope(view: &AdvancedDraft<'_>) -> BodyScope {
    BodyScope {
        file_name: view.get_body_scope_file_name(), folder: view.get_body_scope_folder(),
        per_line: view.get_body_scope_per_line(), limit_lines: view.get_body_scope_limit_lines(),
        first: view.get_body_scope_first().into(), last: view.get_body_scope_last().into(),
    }
}

pub(super) fn show_body_scope(view: &AdvancedDraft<'_>, scope: BodyScope) {
    view.set_body_scope_file_name(scope.file_name);
    view.set_body_scope_folder(scope.folder);
    view.set_body_scope_per_line(scope.per_line);
    view.set_body_scope_limit_lines(scope.limit_lines);
    view.set_body_scope_first(scope.first.into());
    view.set_body_scope_last(scope.last.into());
}

fn finish(ui: &SearchWindow, dialog: &AdvancedConditionsWindow) {
    if !ui.get_owned_dialog_open() || !dialog.window().is_visible() { return; }
    let source = dialog.global::<AdvancedDraft>();
    let destination = ui.global::<AdvancedDraft>();
    let mut draft = Draft::default();
    read_fields(&source, &mut draft);
    show_fields(&destination, &draft);
    destination.set_type_preset_index(source.get_type_preset_index());
    show_body_scope(&destination, read_body_scope(&source));
    destination.set_include_subfolders(source.get_include_subfolders());
    desktop_shell::hide_owned_window(ui, dialog.window());
    ui.set_owned_dialog_open(false);
    ui.invoke_focus_more_conditions();
    crate::finish_deferred_session_notice(ui);
}

pub(super) fn wire(ui: &SearchWindow, dialog: &AdvancedConditionsWindow, tx: &SyncSender<Command>) {
    let _ = dialog.window().has_winit_window();
    let window = dialog.as_weak();
    let mut cursor = None;
    desktop_shell::track_window_icons_with(dialog.window(), move |native, event| {
        if let Some((x, y)) = desktop_shell::pointer_press(native, event, &mut cursor) {
            if let Some(dialog) = window.upgrade() {
                crate::input_index::picker_owner_press(native, dialog.global::<crate::InputIndex>(), x, y);
            }
        }
    });
    for view in [ui.global::<AdvancedDraft>(), dialog.global::<AdvancedDraft>()] {
        view.on_has_value(|text| !text.trim().is_empty());
        view.on_limit_disabled_readers(|text| crate::scan_conditions::limit_disabled_readers(&text).into());
    }
    let (main, child) = (ui.as_weak(), dialog.as_weak());
    ui.on_open_conditions(move || {
        let (Some(ui), Some(dialog)) = (main.upgrade(), child.upgrade()) else { return };
        if ui.get_section() != 0 || !ui.get_ready() || ui.get_owned_dialog_open() || ui.get_busy()
            || !ui.get_start_pending_key().is_empty() || ui.get_start_record_error() || ui.get_index_running() || ui.get_exit_pending() || ui.get_exit_preparing() {
            return;
        }
        if ui.get_inline_conditions_fit() {
            ui.set_more_conditions_inline(true);
            return;
        }
        let source = ui.global::<AdvancedDraft>();
        let destination = dialog.global::<AdvancedDraft>();
        let mut draft = Draft::default();
        read_fields(&source, &mut draft);
        show_fields(&destination, &draft);
        destination.set_type_preset_index(source.get_type_preset_index());
        show_body_scope(&destination, read_body_scope(&source));
        destination.set_include_subfolders(source.get_include_subfolders());
        dialog.set_dark(ui.get_dark());
        dialog.set_ui_font(ui.get_ui_font());
        dialog.set_show_body_scope(ui.get_scan_content_enabled() && ui.get_scan_body_source_kind() != 2);
        dialog.set_near_mode(ui.get_scan_word_relation() == 2);
        dialog.set_live_location(ui.get_scope_live());
        dialog.set_result_location(!ui.get_result_scope_label().is_empty());
        dialog.set_recovery_required(!ui.get_conditions_valid());
        dialog.invoke_reset_scroll();
        ui.set_owned_dialog_open(true);
        if let Err(error) = desktop_shell::show_owned_window(&ui, dialog.window()) {
            ui.set_owned_dialog_open(false);
            ui.set_status(format!("未打开更多条件：{error}").into());
            ui.invoke_focus_more_conditions();
        }
    });

    let (main, child) = (ui.as_weak(), dialog.as_weak());
    dialog.on_done(move || {
        if let (Some(ui), Some(dialog)) = (main.upgrade(), child.upgrade()) { finish(&ui, &dialog); }
    });
    let (main, child) = (ui.as_weak(), dialog.as_weak());
    dialog.window().on_close_requested(move || {
        if let (Some(ui), Some(dialog)) = (main.upgrade(), child.upgrade()) { finish(&ui, &dialog); }
        CloseRequestResponse::KeepWindowShown
    });

    let (main, child, channel) = (ui.as_weak(), dialog.as_weak(), tx.clone());
    dialog.on_recover(move || {
        if let (Some(ui), Some(dialog)) = (main.upgrade(), child.upgrade()) {
            finish(&ui, &dialog);
            submit(&ui, &channel, Command::RecoverConditions(scan_draft(&ui)));
        }
    });
    let (main, channel) = (ui.as_weak(), tx.clone());
    ui.on_recover_conditions(move || {
        if let Some(ui) = main.upgrade() { submit(&ui, &channel, Command::RecoverConditions(scan_draft(&ui))); }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use slint::platform::{Platform,WindowAdapter,software_renderer::{MinimalSoftwareWindow,RepaintBufferType}};

    struct Headless(std::rc::Rc<std::cell::Cell<u64>>);
    impl Platform for Headless {
        fn duration_since_start(&self)->std::time::Duration {
            std::time::Duration::from_millis(self.0.get())
        }
        fn create_window_adapter(&self)->Result<std::rc::Rc<dyn WindowAdapter>,slint::PlatformError>{
            Ok(MinimalSoftwareWindow::new(RepaintBufferType::NewBuffer))
        }
    }

    #[test]
    fn slint_summary_and_hit_commands_follow_live_properties_without_native_windows() {
        // No show(), event loop, native windows, application startup, Host or filesystem.
        let clock=std::rc::Rc::new(std::cell::Cell::new(0));
        slint::platform::set_platform(Box::new(Headless(clock.clone()))).unwrap();
        let ui=SearchWindow::new().unwrap();
        {
            let panel=SearchWindow::new().unwrap();
            let (sender,queue)=std::sync::mpsc::sync_channel(1);
            crate::session_history::wire(&panel,&sender);
            panel.set_ready(true);
            panel.set_busy(false);
            panel.set_session_revision("7".into());
            panel.set_section(1);
            panel.invoke_session_checkpoint(0);
            panel.set_section(0);
            panel.set_start_pending_key("pending".into());
            panel.invoke_session_checkpoint(0);
            panel.invoke_session_task("group".into(),crate::SessionTaskEntry::default());
            assert!(!panel.get_busy() && queue.try_recv().is_err());
            panel.set_start_pending_key("".into());
            panel.invoke_session_checkpoint(0);
            assert!(matches!(queue.try_recv(),Ok(crate::Command::SessionCheckpoint(0,revision)) if revision=="7"));
        }
        {
            let panel = SearchWindow::new().unwrap();
            panel.set_section(0);
            panel.set_page_revision("a".into());
            panel.set_ready(true);
            panel.set_busy(false);
            panel.set_scanning(true);
            assert!(!crate::operation_blocks_exit(&panel));
            let (commands, queue) = std::sync::mpsc::sync_channel(1);
            for (cmd, expected) in [
                (crate::Command::Control(crate::Control::Pause, "job".into(), "start".into()), crate::SCAN_EXIT_NOTICE),
                (crate::Command::OpenedControl("job".into(), "start".into(), "stop".into(), 0), crate::SCAN_EXIT_NOTICE),
                (crate::Command::RulePackage(crate::rule_packages::Action::Preview("sample".into())), crate::SOURCE_EXIT_NOTICE),
            ] {
                crate::submit(&panel, &commands, cmd);
                assert!(crate::operation_blocks_exit(&panel));
                assert_eq!(panel.get_status(), expected);
                let queued = queue.try_recv().unwrap();
                assert_eq!(crate::command_exit_notice(&queued), Some(expected));
                if let crate::Command::ReadRulePackage(_, token) = queued {
                    assert!(token.load(std::sync::atomic::Ordering::Acquire));
                }
                panel.set_exit_operation_notice("".into());
                panel.set_busy(false);
                assert!(!crate::operation_blocks_exit(&panel));
            }
            for action in [crate::rule_packages::Action::Inspect("0".into()),
                crate::rule_packages::Action::Picked("sample".into())] {
                crate::submit(&panel, &commands, crate::Command::RulePackage(action));
                let crate::Command::ReadRulePackage(_, token) = queue.try_recv().unwrap() else { panic!("missing token") };
                assert!(!token.load(std::sync::atomic::Ordering::Acquire));
                panel.invoke_cancel_source_read();
                assert!(token.load(std::sync::atomic::Ordering::Acquire));
                panel.set_exit_operation_notice("".into());
                panel.set_busy(false);
            }
            for action in [crate::rule_packages::Action::Import("sample".into()),
                crate::rule_packages::Action::Export("sample".into()), crate::rule_packages::Action::Rollback] {
                crate::submit(&panel, &commands, crate::Command::RulePackage(action));
                assert!(matches!(queue.try_recv(), Ok(crate::Command::RulePackage(_))));
                assert!(panel.get_exit_operation_notice().is_empty());
                panel.set_busy(false);
            }
            drop(queue);
            crate::submit(&panel, &commands, crate::Command::Control(crate::Control::Stop, "job".into(), "start".into()));
            assert!(!crate::operation_blocks_exit(&panel));
            panel.set_ready(true);
            panel.set_scanning(false);
            let resumes = std::rc::Rc::new(std::cell::Cell::new(0));
            let observed = resumes.clone();
            panel.on_resume_session_notice(move || observed.set(observed.get() + 1));
            for (notified, preparing, expected) in [(false,false,1), (true,false,1), (false,true,1)] {
                panel.set_owned_dialog_open(true);
                slint::platform::update_timers_and_animations();
                panel.set_session_end_deferred(true);
                panel.set_session_end_notified(notified);
                panel.set_exit_preparing(preparing);
                panel.set_owned_dialog_open(false);
                slint::platform::update_timers_and_animations();
                assert_eq!(resumes.get(), expected);
            }
            panel.set_exit_preparing(false);
            crate::clear_session_end(&panel);
            panel.set_status("原提示".into());
            let begin = || crate::result_save_copy::begin_action(&panel, "正在准备另存副本，保存窗口可以取消。");
            begin();
            assert!(panel.get_file_action_visible());
            assert!(panel.get_file_action_active());
            panel.invoke_end_file_action("".into());
            assert!(!panel.get_file_action_active());
            assert_eq!(panel.get_status(), "原提示");
            assert!(!panel.get_owned_dialog_open());
            begin();
            panel.invoke_update_file_action("正在保存副本，请稍候。".into());
            panel.set_status("任务已完成".into());
            assert!(!panel.get_file_action_visible());
            panel.invoke_end_file_action("副本已保存。".into());
            assert_eq!(panel.get_status(), "任务已完成");
            begin();
            panel.set_page_revision("b".into());
            assert!(!panel.get_file_action_visible());
            panel.invoke_end_file_action("副本已保存。".into());
            assert_eq!(panel.get_status(), "任务已完成");
            begin();
            panel.invoke_end_file_action("副本已保存。".into());
            assert_eq!(panel.get_status(), "副本已保存。");
            panel.set_status("保存副本未完成：原文件不可用".into());
            begin();
            assert!(!panel.get_file_action_visible());
            panel.invoke_end_file_action("".into());
            assert_eq!(panel.get_status(), "保存副本未完成：原文件不可用");
        }
        {
            use slint::{platform::{Key, WindowEvent}, ModelRc, StandardListViewItem, VecModel};
            use std::{rc::Rc, cell::Cell};
            let dialog = crate::ResultOpenWithWindow::new().unwrap();
            dialog.window().set_size(slint::LogicalSize::new(374., 281.));
            let opened = Rc::new(Cell::new(-1));
            let index = opened.clone();
            dialog.on_open(move |row| index.set(row));
            let browsed = Rc::new(Cell::new(false));
            let flag = browsed.clone();
            dialog.on_browse(move || flag.set(true));
            let cancelled = Rc::new(Cell::new(false));
            let flag = cancelled.clone();
            dialog.on_cancel(move || flag.set(true));
            let key = |key: Key| {
                dialog.window().dispatch_event(WindowEvent::KeyPressed { text: key.into() });
                dialog.window().dispatch_event(WindowEvent::KeyReleased { text: key.into() });
            };
            dialog.invoke_focus_listing();
            key(Key::Return);
            assert_eq!(opened.get(), -1);
            dialog.set_applications(ModelRc::new(VecModel::from(vec![
                StandardListViewItem::from("程序甲"), StandardListViewItem::from("程序乙")])));
            dialog.invoke_focus_listing();
            key(Key::Return);
            assert_eq!(opened.replace(-1), 0);
            dialog.window().dispatch_event(WindowEvent::KeyPressed { text: Key::Shift.into() });
            key(Key::Tab);
            dialog.window().dispatch_event(WindowEvent::KeyReleased { text: Key::Shift.into() });
            key(Key::End);
            dialog.invoke_resume_browse();
            key(Key::Return);
            assert!(browsed.get());
            assert_eq!(opened.get(), -1);
            key(Key::Tab);
            key(Key::Return);
            assert_eq!(opened.replace(-1), 1);
            key(Key::Escape);
            assert!(cancelled.get());
            dialog.invoke_focus_listing();
            key(Key::Return);
            assert_eq!(opened.get(), 0);
        }
        {
            use crate::{Command, ResultTableRow, result_selection::publish_page};
            use std::{rc::Rc, sync::mpsc::sync_channel};
            for reveal in [false, true] {
                for focus in ["a", "c"] {
                    let table = SearchWindow::new().unwrap();
                    table.set_section(0);
                    table.set_ready(true);
                    table.set_busy(false);
                    table.set_result_preview_enabled(false);
                    table.set_page_revision("42".into());
                    table.set_selected_count(4); // two selected entries are outside this page
                    table.set_results(slint::ModelRc::new(slint::VecModel::from(
                        ["a","b","c"].map(|key| ResultTableRow { key: key.into(), checked: key != "c",
                            ..Default::default() }).to_vec())));
                    publish_page(&table);
                    let (sender, receiver) = sync_channel(8);
                    let menu = crate::result_shell::MenuActions::new(Default::default(),
                        crate::search_scope::Policy::Qa, Default::default());
                    crate::install_result_window_actions(&table, &sender, Rc::default(), Rc::default(), Rc::new(menu)).unwrap();
                    table.invoke_activate_result_row("missing".into(), reveal);
                    assert!(receiver.try_recv().is_err());
                    table.invoke_activate_result_row(focus.into(), reveal);
                    if focus == "c" {
                        assert!(matches!(receiver.try_recv(), Ok(Command::SelectResultContext { id, revision, .. })
                            if id == "c" && revision == "42"));
                        assert_eq!(table.get_selected_count(), 1);
                    } else {
                        assert_eq!(table.get_selected_count(), 4);
                    }
                    let expected = if focus == "c" { vec!["c"] } else { vec!["a", "b"] };
                    assert!(crate::file_actions_block_exit(&table));
                    assert_eq!(table.get_status(), "正在处理文件，请完成后再退出。");
                    match receiver.try_recv().unwrap() {
                        Command::RevealResults { revision, ids, gesture, .. } if reveal => {
                            assert_eq!(revision, "42");
                            assert_eq!(ids, expected);
                            assert_eq!(gesture, table.get_result_gesture_request());
                        }
                        Command::OpenSelectedResults { revision, ids, only: None, .. } if !reveal => {
                            assert_eq!(revision, "42");
                            assert_eq!(ids, expected);
                        }
                        _ => panic!("unexpected result action"),
                    }
                    assert!(!crate::file_actions_block_exit(&table));
                    table.set_result_file_copy_running(true);
                    table.on_cancel_result_file_copy(|| panic!("exit must not cancel copy"));
                    assert!(crate::file_actions_block_exit(&table));
                    assert!(table.get_result_file_copy_running());
                    table.set_result_file_copy_running(false);
                    table.on_editor_action_active(|| true);
                    assert!(crate::file_actions_block_exit(&table));
                    table.on_editor_action_active(|| false);
                    table.set_export_running(true);
                    for (clipboard, cancelling, message) in [
                        (true, true, "正在取消复制，请稍候再退出。"),
                        (true, false, "正在复制，请完成或取消后再退出。"),
                        (false, true, "正在取消导出，请稍候再退出。"),
                        (false, false, "正在导出，请完成或取消后再退出。"),
                    ] {
                        table.set_result_export_clipboard(clipboard);
                        table.set_result_export_cancelling(cancelling);
                        assert!(crate::file_actions_block_exit(&table));
                        assert_eq!(table.get_status(), message);
                    }
                    table.set_export_running(false);
                    assert!(!crate::file_actions_block_exit(&table));
                    assert!(receiver.try_recv().is_err());
                    if focus == "a" {
                        table.set_busy(false);
                        table.invoke_prepare_result_menu("b".into());
                        table.invoke_result_shell("b".into(), false);
                        let queued = receiver.try_recv().unwrap();
                        assert!(matches!(&queued, Command::OpenSelectedResults { ids, only: Some(key), .. }
                            if ids.as_slice() == ["a","b"] && key == "b"));
                        // A pending preview keeps the result actions available while busy.
                        table.set_preview_result_request_item("b".into());
                        table.set_busy(true);
                        assert!(table.get_result_selection_available());
                        table.invoke_open_selected_results();
                        table.invoke_result_shell("b".into(), false);
                        assert!(receiver.try_recv().is_err());
                        drop(queued);
                        table.invoke_open_selected_results();
                        assert!(matches!(receiver.try_recv(), Ok(Command::OpenSelectedResults { only: None, .. })));
                        assert!(receiver.try_recv().is_err());
                    }
                }
            }
        }
        {
            use crate::{preview_basis::Recorded, result_selection::publish_page, ResultTableRow};
            use serde_json::json;
            let table = SearchWindow::new().unwrap();
            let ordinary = Recorded::from_row(&json!({"coverage":"Excluded"}));
            assert!(!ordinary.excluded_member());
            for mut row in [
                json!({"archiveMember":{"containerPath":"a.zip","entryName":"file"}}),
                json!({"mailAttachment":{"messagePath":"a.eml","name":"part.txt"},"name":"part.txt"}),
            ] {
                assert!(!Recorded::from_row(&row).excluded_member());
                row["coverage"] = json!("Excluded");
                let excluded_member = Recorded::from_row(&row).excluded_member();
                for checked in [true, false] {
                    table.set_results(slint::ModelRc::new(slint::VecModel::from(vec![
                        ResultTableRow { checked: true, ..Default::default() },
                        ResultTableRow { checked, excluded_member, ..Default::default() },
                    ])));
                    table.set_selected_count(if checked { 10000 } else { 1 });
                    publish_page(&table);
                    assert_eq!(table.get_result_page_excluded_member(), checked);
                    assert_eq!(table.get_result_page_selected(), if checked { 2 } else { 1 });
                    assert_eq!(table.get_result_selection_size().as_str(), if checked {
                        "已选 10,000 项（另有 9,998 项不在当前页）"
                    } else { "已选 1 项" });
                }
            }
        }
        {
            use std::sync::{Arc,atomic::{AtomicBool,Ordering}};
            let panel=SearchWindow::new().unwrap();
            let previous=Arc::new(AtomicBool::new(false));
            let active=Arc::new(AtomicBool::new(false));
            crate::arm_preview_restore(&panel,previous.clone());
            crate::arm_preview_restore(&panel,active.clone());
            panel.set_task_visual_armed(true);
            panel.set_task_viewport_generation(7);
            panel.set_restore_visual_generation(7);
            panel.set_restore_visual_requested(true);
            panel.invoke_preview_pointer_at(-1.,-1.);
            assert!(!active.load(Ordering::Acquire));
            assert!(panel.get_restore_visual_requested());
            panel.invoke_preview_interaction();
            assert!(active.load(Ordering::Acquire));
            assert!(!previous.load(Ordering::Acquire));
            assert!(!panel.get_task_visual_armed());
            assert!(!panel.get_restore_visual_requested());
            // A detached window return owns a different generation.
            panel.set_restore_visual_generation(8);
            panel.set_restore_visual_requested(true);
            panel.invoke_preview_interaction();
            assert!(panel.get_restore_visual_requested());
        }
        {
            let table=SearchWindow::new().unwrap();
            table.set_section(1);
            table.window().set_size(slint::LogicalSize::new(1080.,800.));
            table.set_results(slint::ModelRc::new(slint::VecModel::from(vec![crate::ResultTableRow::default();20])));
            table.set_page_revision("42".into());
            table.set_result_density(2);
            table.set_stored_history_only(true);
            assert_eq!(table.get_displayed_result_density(),0);
            assert_eq!(table.get_result_density(),2);
            table.invoke_restore_task_scroll(-30.,-75.);
            table.invoke_apply_result_density(2);
            assert_eq!(table.get_displayed_result_density(),2);
            assert!(!table.get_stored_history_only());
            assert!((table.get_task_scroll_y()+161.8).abs()<0.01);
            table.invoke_apply_result_density(1);
            assert!((table.get_task_scroll_y()+161.8).abs()<0.01);
            table.invoke_apply_result_density(0);
            assert!((table.get_task_scroll_y()+75.).abs()<0.01);
            assert_eq!(table.get_task_scroll_x(),-30.);
            assert_eq!(table.get_page_revision().as_str(),"42");
        }
        {
            use slint::platform::{Key,WindowEvent};
            let panel=SearchWindow::new().unwrap();
            panel.window().set_size(slint::LogicalSize::new(1050.,650.));
            panel.set_section(0);
            panel.set_ready(true);
            panel.set_busy(false);
            panel.set_selected("a".into());
            panel.set_page_revision("42".into());
            panel.set_preview_find_source(true);
            panel.set_result_preview_enabled(false);
            panel.invoke_focus_command_palette_button();
            let press=|text|panel.window().dispatch_event(WindowEvent::KeyPressed { text });
            let release=|text|panel.window().dispatch_event(WindowEvent::KeyReleased { text });
            press(Key::Control.into());
            press(Key::Shift.into());
            press("F".into()); release("F".into());
            release(Key::Shift.into());
            assert!(!panel.get_result_preview_enabled());
            panel.on_editing_task_input(||true);
            press("f".into()); release("f".into());
            assert!(!panel.get_result_preview_enabled());
            panel.on_editing_task_input(||false);
            panel.set_deferred_result_preview_revision("42".into());
            panel.set_deferred_result_preview("b".into());
            press("f".into()); release("f".into());
            assert!(!panel.get_result_preview_enabled());
            panel.set_deferred_result_preview("".into());
            press("f".into()); release("f".into());
            release(Key::Control.into());
            assert!(panel.get_result_preview_enabled());
            assert_eq!(panel.get_compact_pane(),1);
        }
        {
            use std::cell::Cell;
            use std::rc::Rc;
            let panel=SearchWindow::new().unwrap();
            panel.set_ready(true);
            panel.set_section(0);
            panel.set_selected("a".into());
            panel.set_page_revision("1".into());
            panel.set_preview_mode(2);
            panel.set_preview_current_note("当前规则".into());
            let returns=Rc::new(Cell::new(0));
            let count=returns.clone();
            panel.on_return_current_find(move ||count.set(count.get()+1));
            slint::platform::update_timers_and_animations();
            for change in 0..3 {
                panel.set_busy(true);
                panel.set_preview_finding(true);
                panel.set_preview_find_open(true);
                slint::platform::update_timers_and_animations();
                panel.invoke_close_preview_find();
                assert_eq!(panel.get_status().as_str(),"已取消预览查找。");
                assert!(!panel.get_preview_find_open());
                assert_eq!(returns.get(),if change==0 {0} else {1});
                if change==1 { panel.set_selected("b".into()); }
                if change==2 { panel.set_page_revision("2".into()); }
                panel.set_preview_finding(false);
                panel.set_busy(false);
                slint::platform::update_timers_and_animations();
                assert_eq!(returns.get(),1);
            }
        }
        {
            use std::{cell::Cell,rc::Rc};
            let table=SearchWindow::new().unwrap();
            table.set_section(0);
            table.set_ready(true);
            table.set_busy(false);
            table.set_scanning(true);
            table.set_page_revision("31".into());
            table.set_result_applied_view(1);
            let calls=Rc::new(Cell::new(0));
            let applied=calls.clone();
            table.on_apply_result_quick(move |text,revision|{
                assert_eq!(text.as_str()," 报告 ");
                assert_eq!(revision.as_str(),"31");
                applied.set(applied.get()+1);
            });
            let refreshed=calls.clone();
            table.on_refresh_page(move ||refreshed.set(refreshed.get()+10));
            assert!(table.get_result_can_page());
            table.set_result_quick_pending(true);
            assert!(!table.get_result_can_page());
            table.set_result_quick_text(" 报告 ".into());
            table.set_body_composing(true);
            table.invoke_refresh_displayed_results();
            assert_eq!(calls.get(),0);
            table.set_body_composing(false);
            table.invoke_refresh_displayed_results();
            assert_eq!(calls.get(),1);
            assert!(!table.get_result_quick_pending() && table.get_result_quick_in_flight());
            table.set_result_quick_in_flight(false);
            assert!(!table.get_result_can_page()); // failed filter, original page remains
            table.set_result_applied_quick_text(" 报告 ".into());
            assert!(table.get_result_can_page());
            table.invoke_refresh_displayed_results();
            assert_eq!(calls.get(),11);
            table.set_busy(true);
            assert!(!table.get_result_page_ready());
        }
        {
            let table=SearchWindow::new().unwrap();
            table.set_section(0);
            table.set_ready(true);
            table.set_busy(false);
            table.set_page_revision("77".into());
            table.set_totals("第 2 页".into());
            table.set_result_applied_view(1);
            table.on_quick_text_too_long(|text|crate::result_query::quick_text_too_long(&text));
            table.set_result_quick_text("😀".repeat(512).into());
            table.invoke_edit_result_quick();
            assert!(table.get_result_quick_pending());
            assert_eq!(table.get_result_page_caption().as_str(),"条件已更改，显示上次结果");
            let long=format!("{}字","😀".repeat(512));
            table.set_result_quick_text(long.as_str().into());
            table.invoke_edit_result_quick();
            assert!(!table.get_result_quick_pending());
            assert_eq!(table.get_result_page_caption().as_str(),"筛选文字过长，请缩短后重试。");
            table.invoke_refresh_displayed_results();
            assert!(!table.get_result_quick_in_flight());
            assert_eq!(crate::task_navigation::Position::capture(&table).quick.as_deref(),Some(long.as_str()));
            table.invoke_clear_displayed_filters();
            assert_eq!(table.get_page_revision().as_str(),"77");
            assert_eq!(table.get_result_page_caption().as_str(),"第 2 页");
            assert!(table.get_result_can_page());
            table.set_result_applied_quick_text("原条件".into());
            table.set_result_quick_text("".into());
            table.set_result_quick_in_flight(true);
            assert_eq!(table.get_result_page_caption().as_str(),"正在筛选，显示上次结果…");
            table.set_result_quick_in_flight(false);
            table.set_result_quick_failed(true);
            assert_eq!(table.get_result_page_caption().as_str(),"筛选失败，显示上次结果");
            let saved=crate::task_navigation::Position::capture(&table);
            assert_eq!(saved.quick.as_deref(),Some(""));
            table.set_result_quick_text("原条件".into());
            table.invoke_edit_result_quick();
            assert!(!table.get_result_quick_pending() && table.get_result_can_page());
            assert!(crate::task_navigation::Position::capture(&table).quick.is_none());
        }
        {
            let table=SearchWindow::new().unwrap();
            table.set_section(0);
            table.set_ready(true);
            table.set_busy(false);
            table.set_page_revision("82".into());
            table.set_result_applied_view(1);
            table.on_quick_text_too_long(|text|crate::result_query::quick_text_too_long(&text));
            let (tx,rx)=std::sync::mpsc::sync_channel(1);
            crate::wire_result_sort(&table,&tx);
            let request=||{
                table.invoke_commit_result_quick();
                let crate::Command::ApplyResultQuick(text,revision,stop)=rx.try_recv().unwrap() else {panic!("expected quick filter")};
                assert_eq!(revision,"82");
                assert_eq!(text,table.get_result_quick_text().as_str());
                assert!(!stop.load(std::sync::atomic::Ordering::Acquire));
                stop
            };
            table.set_result_quick_text("旧条件".into());
            table.invoke_edit_result_quick();
            let old=request();
            table.set_result_quick_text(" 新条件😀 ".into());
            table.invoke_edit_result_quick();
            assert!(old.load(std::sync::atomic::Ordering::Acquire));
            table.set_status("保持提示".into());
            crate::finish_quick_query(&table,&old,Some("过期错误".into()));
            assert_eq!(table.get_status(),"保持提示");
            assert!(table.get_result_quick_pending() && !table.get_result_quick_failed());
            table.set_busy(false);
            table.set_body_composing(true);
            table.invoke_commit_result_quick();
            assert!(rx.try_recv().is_err());
            table.set_body_composing(false);
            let newer=request();
            table.set_result_quick_text("".into());
            table.invoke_edit_result_quick();
            crate::finish_quick_query(&table,&newer,None);
            table.set_busy(false);
            assert!(table.get_result_can_page() && !table.get_result_quick_pending());
            let long="😀".repeat(513);
            table.set_result_quick_text(long.as_str().into());
            table.invoke_edit_result_quick();
            crate::publish_quick_filter(&table,"83","原条件");
            assert_eq!(table.get_result_quick_text().as_str(),long);
            assert!(!table.get_result_can_page() && table.get_result_quick_too_long());
        }
        {
            let table=SearchWindow::new().unwrap();
            table.set_section(0);
            table.set_ready(true);
            table.set_busy(false);
            table.set_page_revision("83".into());
            table.set_result_applied_view(1);
            table.on_quick_text_too_long(|text|crate::result_query::quick_text_too_long(&text));
            let (tx,rx)=std::sync::mpsc::sync_channel(1);
            crate::wire_result_sort(&table,&tx);
            table.set_result_quick_text("文".repeat(1025).into());
            table.invoke_edit_result_quick();
            table.invoke_sort_result_column(1);
            assert!(rx.try_recv().is_err());
            table.set_result_quick_text(" 中文😀 ".into());
            table.invoke_edit_result_quick();
            table.set_body_composing(true);
            table.invoke_sort_result_column(1);
            assert!(rx.try_recv().is_err() && table.get_result_quick_pending());
            table.set_body_composing(false);
            table.invoke_sort_result_column(1);
            assert!(matches!(rx.try_recv(),Ok(crate::Command::SortResultColumn(1,revision,Some(text)))
                if revision=="83" && text==" 中文😀 "));
            assert!(!table.get_result_quick_pending() && table.get_result_quick_in_flight());
            table.invoke_sort_result_column(1);
            assert!(rx.try_recv().is_err());
            table.set_result_quick_text("更新".into());
            table.invoke_edit_result_quick();
            assert!(table.get_result_quick_pending());
        }
        {
            let table=SearchWindow::new().unwrap();
            table.set_section(0);
            table.set_ready(true);
            table.set_busy(false);
            table.set_page_revision("84".into());
            table.set_result_applied_view(1);
            let (tx,rx)=std::sync::mpsc::channel();
            table.on_apply_result_quick(move |text,revision|tx.send((text.to_string(),revision.to_string())).unwrap());
            for (time,text) in [(10,"字"),(210,"字字"),(410,"字字字")] {
                clock.set(time);
                slint::platform::update_timers_and_animations();
                table.set_result_quick_text(text.into());
                table.invoke_edit_result_quick();
                slint::platform::update_timers_and_animations();
            }
            clock.set(709);
            slint::platform::update_timers_and_animations();
            assert!(rx.try_recv().is_err());
            clock.set(711);
            slint::platform::update_timers_and_animations();
            assert_eq!(rx.try_recv().unwrap(),("字字字".to_owned(),"84".to_owned()));
            clock.set(1100);
            slint::platform::update_timers_and_animations();
            assert!(rx.try_recv().is_err());
        }
        {
            use slint::platform::{Key,WindowEvent};
            use std::{cell::Cell,rc::Rc};
            let table=SearchWindow::new().unwrap();
            table.window().set_size(slint::LogicalSize::new(1010.,740.));
            table.set_section(0);
            table.set_ready(true);
            table.set_busy(false);
            table.set_page_revision("85".into());
            table.set_result_type_enabled(true);
            table.set_result_type_entry("pdf".into());
            let calls=Rc::new(Cell::new(0));
            let added=calls.clone();
            table.on_add_result_types(move ||added.set(added.get()+1));
            let press=|key:Key|table.window().dispatch_event(WindowEvent::KeyPressed {text:key.into()});
            let release=|key:Key|table.window().dispatch_event(WindowEvent::KeyReleased {text:key.into()});
            let enter=||{press(Key::Return);release(Key::Return);};
            let pump=||{clock.set(clock.get()+50);slint::platform::update_timers_and_animations();};
            pump();
            table.invoke_show_result_filters();
            pump();pump();
            assert!(table.get_result_filter_visible());
            for modifier in [Key::Shift,Key::Control,Key::Alt,Key::Meta] {
                press(modifier);enter();release(modifier);
            }
            table.set_body_composing(true);
            enter();
            press(Key::Escape);release(Key::Escape);
            pump();
            assert!(table.get_result_filter_visible());
            table.set_body_composing(false);
            assert_eq!(calls.get(),0);
            enter();
            assert_eq!(calls.get(),1);
            press(Key::DownArrow);release(Key::DownArrow);pump();
            press(Key::Escape);release(Key::Escape);pump();
            assert!(table.get_result_filter_visible());
            press(Key::Escape);release(Key::Escape);pump();
            assert!(!table.get_result_filter_visible());
        }
        {
            let table=SearchWindow::new().unwrap();
            table.set_section(0);
            table.set_ready(true);
            table.set_busy(false);
            table.set_page_revision("86".into());
            table.set_result_applied_view(1);
            table.on_quick_filter_label(|text|crate::result_query::quick_tag(&text).into());
            let (tx,rx)=std::sync::mpsc::channel();
            table.on_apply_result_quick(move |text,revision|tx.send((text.to_string(),revision.to_string())).unwrap());
            table.set_result_quick_text(" 草稿 ".into());
            table.invoke_edit_result_quick();
            table.invoke_remove_quick_tag();
            assert!(rx.try_recv().is_err());
            assert!(table.get_result_quick_text().is_empty() && table.get_result_can_page());
            table.set_result_applied_quick_text("已提交".into());
            table.set_result_quick_text("已提交".into());
            table.invoke_remove_quick_tag();
            assert_eq!(rx.try_recv().unwrap(),(String::new(),"86".into()));
            assert!(!table.get_result_can_page());
        }
        {
            let table=SearchWindow::new().unwrap();
            table.set_section(0);
            table.set_ready(true);
            table.set_busy(false);
            table.set_page_revision("91".into());
            table.set_result_applied_view(1);
            table.set_result_quick_text(" 发票😀 ".into());
            table.invoke_edit_result_quick();
            let capture=||crate::ResultFilterEdit::capture(&table,table.get_page_revision());
            let original=crate::result_query::Query::initial(false);
            let edit=capture();
            assert_eq!(edit.revision,"91");
            let combined=edit.apply(original.add_types("txt").unwrap()).unwrap();
            let request=combined.request("job",Some(19),None,10);
            assert_eq!(request["filter"]," 发票😀 ");
            assert_eq!(request["extensions"],serde_json::json!([".txt"]));
            crate::publish_quick_filter(&table,"92",&combined.draft.path);
            assert!(!table.get_result_quick_pending());
            assert!(capture().quick.is_none());
            table.set_page_revision("92".into());
            table.set_result_quick_text("".into());
            table.invoke_edit_result_quick();
            let cleared=capture().apply(combined.remove_type(".txt").unwrap()).unwrap();
            assert!(cleared.draft.path.is_empty() && cleared.type_filters().is_empty());
            table.set_result_quick_text("更新".into());
            table.invoke_edit_result_quick();
            crate::publish_quick_filter(&table,"93",&cleared.draft.path);
            assert_eq!(table.get_result_quick_text().as_str(),"更新");
            assert_eq!(table.get_result_quick_revision().as_str(),"93");
            assert!(table.get_result_quick_pending());
            let other=capture().apply(crate::result_query::Query::initial(true)).unwrap();
            assert!(other.request("job",Some(19),None,10)["filter"].is_null());
            assert_eq!(other.draft.path,"更新");
            table.set_result_quick_text("字".repeat(1025).into());
            assert!(capture().apply(original).is_err());
        }
        for broken_at_start in [true,false] {
            let dir=std::env::temp_dir().join(format!("searchtool-density-session-{}",crate::new_guid().unwrap()));
            std::fs::create_dir(&dir).unwrap();
            let path=dir.join("result-density.json");
            if broken_at_start { std::fs::write(&path,b"invalid").unwrap(); }
            let table=SearchWindow::new().unwrap();
            let (sender,_receiver)=std::sync::mpsc::sync_channel(1);
            let _timer=crate::result_density::wire(&table,&dir,sender,Default::default());
            assert_eq!(table.get_density_save_unavailable(),broken_at_start);
            if !broken_at_start { std::fs::write(&path,b"invalid").unwrap(); }
            table.invoke_set_result_density(1);
            assert!(table.get_density_save_unavailable());
            assert_eq!(table.get_displayed_result_density(),1);
            assert_eq!(std::fs::read(&path).unwrap(),b"invalid");
            std::fs::remove_file(&path).unwrap();
            table.invoke_set_result_density(2);
            assert_eq!(table.get_displayed_result_density(),2);
            assert!(!path.exists());
            std::fs::remove_dir(dir).unwrap();
        }
        crate::workspace_reader::verify_presentation(&ui);
        crate::rule_organization::verify_inline_editor(&ui);
        crate::file_list_editor::verify_relation_selection();
        crate::rule_wordlist_editor::verify_issue_rows();
        crate::wordlist_export_dialog::verify_save_queue(&ui);
        crate::detached_text::TaskText::verify_match_tab();
        crate::detached_visual::TaskBookmark::verify_match_tab();
        {
            let main = crate::SearchWindow::new().unwrap();
            let before = crate::detached_task::CurrentView::capture(&main);
            main.set_result_quick_text("正在编辑".into());
            assert!(before != crate::detached_task::CurrentView::capture(&main));
            main.set_result_quick_pending(true);
            crate::reset_task_filters(&main);
            crate::publish_quick_filter(&main,"28","原任务");
            assert_eq!(main.get_result_quick_text().as_str(),"原任务");
            assert!(!main.get_result_quick_pending());
        }
        crate::rule_workspace::text_import::verify_inputs();
        {
            let panel=SearchWindow::new().unwrap();
            let (sender,receiver)=std::sync::mpsc::sync_channel(1);
            let cancel=std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
            panel.set_ready(true);
            panel.set_busy(false);
            panel.set_section(0);
            panel.set_comparison_open(true);
            panel.set_comparison_rows(slint::ModelRc::new(slint::VecModel::from(vec![crate::ComparisonRow::default();2])));
            panel.set_comparison_selected(0);
            panel.set_comparison_earlier(crate::ComparisonText{text:"甲".into(),..Default::default()});
            panel.set_comparison_later(crate::ComparisonText{text:"乙".into(),..Default::default()});
            for index in [0,-1,2]{crate::submit_comparison_row(&panel,&sender,&cancel,index);}
            assert!(receiver.try_recv().is_err());
            assert_eq!(panel.get_comparison_earlier().text,"甲");
            crate::submit_comparison_row(&panel,&sender,&cancel,1);
            assert!(matches!(receiver.try_recv(),Ok(crate::Command::SelectComparisonRow(1,_))));
            assert_eq!(panel.get_comparison_selected(),1);
            assert!(panel.get_comparison_earlier().text.is_empty() && panel.get_comparison_later().text.is_empty());
            panel.set_busy(false);
            panel.set_comparison_closing(true);
            crate::submit_comparison_row(&panel,&sender,&cancel,0);
            assert!(receiver.try_recv().is_err());
        }
        let draft=ui.global::<AdvancedDraft>();
        draft.on_has_value(|text|!text.trim().is_empty());
        draft.set_scan_extensions("  ".into());
        assert_eq!(draft.invoke_more_summary(false,false),"");
        draft.set_scan_extensions("txt".into());
        draft.set_scan_date_mode(1);
        draft.set_scan_minimum("1".into());
        draft.set_scan_sparse(1);
        draft.set_folder_summary("采购".into());
        draft.set_scan_excluded_locations("排除".into());
        draft.set_include_subfolders(false);
        draft.set_scan_archives(true);
        draft.set_scan_mail(true);
        draft.set_scan_name_case(true);
        draft.set_scan_encoding(1);
        draft.set_scan_speed(2);
        ui.global::<crate::InputIndex>().set_enabled(true);
        assert_eq!(draft.invoke_more_summary(false,true),
            "类型 · 日期 · 大小 · 文件属性 · 所在目录 · 排除位置 · 不含子文件夹 · 压缩包 · 邮件附件 · 文件名区分大小写 · 正文范围 · 读取方式 · 扫描安排 · 输入预查");
        assert_eq!(draft.invoke_more_summary(true,false),
            "类型 · 日期 · 大小 · 文件属性 · 所在目录 · 排除位置 · 文件名区分大小写 · 读取方式 · 扫描安排 · 输入预查");
        ui.set_ready(true);
        ui.set_selected("file".into());
        ui.set_preview_hit_source(true);
        crate::set_hit_directions(&ui,(true,false));
        assert!(ui.get_busy() && !ui.get_preview_previous_available() && !ui.get_preview_next_available());
        ui.set_busy(false);
        assert!(ui.get_task_navigation_ready());
        ui.set_start_pending_key("unconfirmed".into());
        assert!(!ui.get_task_navigation_ready());
        ui.set_start_pending_key(Default::default());
        ui.set_start_record_error(true);
        assert!(!ui.get_task_navigation_ready());
        ui.set_start_record_error(false);
        ui.set_blank_current("draft".into());
        assert!(!ui.get_task_navigation_ready());
        ui.set_blank_current(Default::default());
        assert!(ui.get_task_navigation_ready());
        assert!(ui.get_preview_previous_available() && !ui.get_preview_next_available());
        let calls=std::rc::Rc::new(std::cell::RefCell::new(Vec::new()));
        let recorded=calls.clone();
        ui.on_navigate_preview_hit(move|backward|recorded.borrow_mut().push(backward));
        ui.invoke_move_preview_hit(false);
        ui.invoke_move_preview_hit(true);
        assert_eq!(calls.borrow().as_slice(),&[true]);
        ui.set_preview_current_action("重新查找".into());
        ui.set_preview_current_enabled(true);
        assert!(!ui.get_preview_previous_available() && ui.get_preview_next_available());
        ui.set_busy(true);
        assert!(!ui.get_preview_previous_available() && !ui.get_preview_next_available());
    }
}
