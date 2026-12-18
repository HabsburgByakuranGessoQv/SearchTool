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
