use super::{Command, Result, ResultCopyOptionsWindow, ResultExportWindow, SearchWindow, copy_layout, desktop_shell,
    export_hint_popup::ExportHintPopup,
    folder_picker, profile_copy::DirectoryBinding, report_layout, result_export::{FileTarget, Format, Target},
    result_save_copy, result_scope::formatted_count, submit, ExportLineEdit, ExportScopeLabels};
use slint::{winit_030::winit::event::WindowEvent, CloseRequestResponse, ComponentHandle};
use std::{cell::RefCell,path::{Path, PathBuf}, rc::Rc, sync::{Arc, atomic::{AtomicBool, Ordering}, mpsc::SyncSender}};

struct PendingCopy {
    revision: String,
    scope: i32,
    format: Format,
    initial: PathBuf,
}

struct ExportPlan {
    revision: String,
    scope: i32,
    standard: bool,
    format: Format,
    copy_options: Option<copy_layout::Options>,
    report: Option<report_layout::Layout>,
    report_captured_at: Option<chrono::DateTime<chrono::Utc>>,
    include_annotations: bool,
    complete_counts: bool,
}

impl ExportPlan {
    fn command(self, target: Target, cancel: Arc<AtomicBool>) -> Command {
        Command::ExportResults {
            revision: self.revision, scope: self.scope, standard: self.standard, format: self.format,
            target, copy_options: self.copy_options, report: self.report, report_captured_at: self.report_captured_at,
            include_annotations: self.include_annotations,
            complete_counts: self.complete_counts, cancel,
        }
    }
}

struct PendingDestination {
    export: ExportPlan,
    folder_name: Option<String>,
}

pub(super) fn scope_labels(view: &str, visible: u64, all: Option<u64>, selected: usize, outside: usize,
    stale: bool, description: String) -> ExportScopeLabels {
    let title = match view {
        "All" => "全部试用文件",
        "Found" => "全部已找到",
        "Issues" => "全部有问题项目",
        _ => "全部待确认",
    };
    let suffix = if stale { "（上次刷新时）" } else { "" };
    let all_count = all.map_or_else(|| "总数待确认".into(), |count| format!("{}项", formatted_count(count)));
    let other_pages = if outside == 0 { String::new() } else { format!("，含其他页{}项", formatted_count(outside as u64)) };
    ExportScopeLabels {
        filtered: format!("当前列表（{}项）{suffix}", formatted_count(visible)).into(),
        all: format!("{title}（{all_count}）{suffix}").into(),
        selected: format!("已选（{}项{other_pages}）", formatted_count(selected as u64)).into(),
        description: description.into(),
    }
}

fn release_dialog(ui: &SearchWindow) {
    ui.set_owned_dialog_open(false);
    ui.invoke_focus_result_export();
    super::finish_deferred_session_notice(ui);
}

fn close(ui: &SearchWindow, dialog: &ResultExportWindow) {
    if !dialog.window().is_visible() || dialog.get_choosing_folder() || dialog.get_export_running() {
        return;
    }
    desktop_shell::hide_owned_window(ui, dialog.window());
    release_dialog(ui);
}

fn report_options(dialog: &ResultExportWindow, format: Format, annotations: bool) -> Result<Option<report_layout::Layout>> {
    let Format::Styled(style) = format else { return Ok(None) };
    let title = dialog.get_report_title();
    let standard = !dialog.get_advanced();
    let layout = match dialog.get_report_kind() {
        0 => {
            let columns = [dialog.get_report_path(), dialog.get_report_position(), dialog.get_report_word(),
                dialog.get_report_context(), dialog.get_report_rules(), dialog.get_report_alternative()];
            let mask = columns.into_iter().enumerate().fold(0, |mask, (index, selected)| mask | (u8::from(selected) << index));
            if standard && mask == 0 { return Err("请至少选择一项报告内容。".into()); }
            let mut layout = report_layout::Layout::new(style, mask, &title)?;
            layout.standard = standard;
            if dialog.get_report_full() { layout.with_context(&dialog.get_report_before(), &dialog.get_report_after())? } else { layout }
        }
        kind @ (1 | 2) => {
            let configured = if standard { !dialog.get_report_merge_actual() } else { dialog.get_report_configured() };
            report_layout::Layout::keywords(style, kind == 2, configured, &title)?
        }
        _ => return Err("请选择报告内容。".into()),
    };
    let mut layout = layout.with_annotations(annotations);
    layout.standard = standard;
    layout.validate_title()?;
    Ok(Some(layout))
}

fn initial_folder(dialog: &ResultExportWindow, fallback: &Path) -> PathBuf {
    let saved = dialog.get_export_folder();
    if saved.is_empty() { folder_picker::documents_dir().unwrap_or_else(|_| fallback.to_owned()) }
    else { PathBuf::from(saved.as_str()) }
}

fn pick_destination(ui: &SearchWindow, initial: &Path, format: Format, rule_trial: bool) {
    let (title, stem) = match format {
        Format::Csv => ("导出", if rule_trial { "规则试用" } else { "检索结果" }),
        Format::Locations => ("导出", "结果位置"),
        Format::Zip => ("导出文件副本 ZIP", "检索文件"),
        Format::Styled(_) => ("导出内容报告", "内容报告"),
        Format::Folder => {
            ui.invoke_pick_result_export_target(initial.to_string_lossy().as_ref().into(), "选择副本父目录".into(),
                "".into(), "".into(), "".into());
            return;
        }
        _ => { ui.invoke_result_export_target("".into(), "未知导出格式".into()); return; }
    };
    let extension = format.extension();
    let label = match extension {
        "csv" => "CSV 表格", "tsv" => "制表符表格", "xml" => "XML 文件", "html" => "HTML 文件",
        "zip" => "ZIP 压缩包", _ => "文本文件",
    };
    ui.invoke_pick_result_export_target(initial.to_string_lossy().as_ref().into(), title.into(),
        format!("{stem}.{extension}").into(), extension.into(), label.into());
}

pub(super) fn file_target(ui: &SearchWindow, path: &Path) -> Result<Option<Target>> {
    let folder = path.parent().and_then(Path::to_str).ok_or("请选择一个有效的保存位置。")?;
    let name = path.file_name().and_then(|name| name.to_str()).ok_or("请选择一个有效的文件名。")?;
    if !super::package_entry::safe_relative(name) || name.contains('/') {
        return Err("请选择一个有效的文件名。".into());
    }
    let parent = DirectoryBinding::open(Path::new(folder))?;
    let approved = if let Some(original) = result_save_copy::stamp(&parent.path.join(name))? {
        let message = format!("“{name}”已存在，是否替换？");
        if !desktop_shell::confirm_with_default_no(ui.window(), "确认替换", &message)? { return Ok(None); }
        Some((parent, original))
    } else { None };
    Ok(Some(Target::File(FileTarget { folder: folder.into(), name: name.into(), approved })))
}

fn begin_export(ui: &SearchWindow, dialog: &ResultExportWindow, tx: &SyncSender<Command>, command: Command, in_place: bool) {
    let Command::ExportResults { revision, target, cancel, .. } = &command else { return };
    if !ui.get_ready() || ui.get_section() != 0 || ui.get_busy() || ui.get_index_running()
        || ui.get_exit_pending() || ui.get_exit_preparing() || !in_place && ui.get_owned_dialog_open()
        || ui.get_page_revision() != revision.as_str() { return; }
    cancel.store(false, Ordering::Release);
    let copy = matches!(target, Target::Clipboard);
    ui.set_export_running(true);
    ui.set_result_export_cancel_visible(!in_place);
    ui.set_result_export_clipboard(copy);
    dialog.set_export_running(in_place);
    dialog.set_export_cancel_requested(false);
    let starting = if copy { "正在复制…" } else { "正在读取完整结果范围…" }.into();
    if in_place { dialog.set_export_status(starting); } else { ui.set_status(starting); }
    submit(ui, tx, command);
    if !ui.get_ready() {
        ui.set_export_running(false);
        ui.set_result_export_cancel_visible(false);
        ui.set_result_export_clipboard(false);
        dialog.set_export_running(false);
        dialog.set_export_status(ui.get_status());
    }
}

fn cancel_options(ui: &SearchWindow, options: &ResultCopyOptionsWindow, pending: &RefCell<Option<PendingCopy>>) {
    if pending.borrow_mut().take().is_some() {
        desktop_shell::hide_owned_window(ui, options.window());
        release_dialog(ui);
    }
}

pub(super) fn wire(ui: &SearchWindow, dialog: &ResultExportWindow, advanced_dialog: &ResultExportWindow,
    options: &ResultCopyOptionsWindow, picker_start: PathBuf, tx: &SyncSender<Command>) {
    let hint = Rc::new(RefCell::new(None::<ExportHintPopup>));
    let hint_for_events = hint.clone();
    let hint_owner = dialog.as_weak();
    desktop_shell::track_window_icons_with(dialog.window(), move |window, event| {
        let mut active = hint_for_events.borrow_mut();
        let Some(popup) = active.as_mut() else { return; };
        match event {
            WindowEvent::Focused(false) => popup.hide(),
            WindowEvent::Focused(true) | WindowEvent::Moved(_) => {
                if let Some(dialog) = hint_owner.upgrade() { popup.reposition(window, &dialog.get_ui_font()); }
            }
            _ => {}
        }
    });
    let hint_owner = dialog.as_weak();
    dialog.on_show_content_hint(move |request| {
        drop(hint.borrow_mut().take());
        if request.text.is_empty() { return false; }
        let Some(dialog) = hint_owner.upgrade() else { return false; };
        if let Ok(popup) = ExportHintPopup::show(dialog.window(), request, &dialog.get_ui_font()) {
            *hint.borrow_mut() = Some(popup);
            true
        } else {
            false
        }
    });
    desktop_shell::track_window_icons(advanced_dialog.window());
    desktop_shell::track_window_icons(options.window());
    advanced_dialog.set_advanced(true);
    let standard = dialog.as_weak();
    ui.on_system_colors_changed(move || {
        if let Some(dialog) = standard.upgrade().filter(|dialog| dialog.window().is_visible()) {
            dialog.set_contrast(desktop_shell::export_contrast());
        }
    });
    let (main, standard_window, advanced_window) = (ui.as_weak(), dialog.as_weak(), advanced_dialog.as_weak());
    ui.on_present_result_export(move |revision, scope, folder, deferred, selected, advanced, trial, report_available, annotations_available| {
        let window = if advanced { &advanced_window } else { &standard_window };
        let (Some(ui), Some(dialog)) = (main.upgrade(), window.upgrade()) else { return };
        if ui.get_section() != 0 || ui.get_owned_dialog_open() || ui.get_exit_pending()
            || ui.get_exit_preparing() || ui.get_page_revision() != revision {
            return;
        }
        dialog.set_revision(revision);
        dialog.set_rule_trial(trial);
        dialog.set_report_available(report_available);
        dialog.set_annotations_available(annotations_available);
        dialog.set_dark(ui.get_dark());
        if !advanced { dialog.set_contrast(desktop_shell::export_contrast()); }
        dialog.set_ui_font(ui.get_ui_font());
        dialog.set_selected_count(selected);
        dialog.set_scope_labels(scope);
        dialog.set_export_folder(folder);
        dialog.set_export_deferred_counts(deferred);
        dialog.set_export_status(if advanced { "选择范围及新文件名。不会覆盖已有文件。" } else { "" }.into());
        dialog.set_export_error("".into());
        if advanced {
            dialog.set_export_name("查找结果".into());
            dialog.set_export_scope(0);
            dialog.set_export_format(0);
            dialog.set_export_complete_counts(true);
            dialog.set_copy_layout(1);
            dialog.set_copy_conflict(0);
            dialog.set_copy_parents(0);
            dialog.set_copy_metadata(true);
            dialog.set_report_title("".into());
            dialog.set_report_path(true);
            dialog.set_report_position(true);
            dialog.set_report_word(true);
            dialog.set_report_context(true);
            dialog.set_report_rules(true);
            dialog.set_report_alternative(true);
            dialog.set_report_kind(0);
            dialog.set_report_full(false);
            dialog.set_report_before("0".into());
            dialog.set_report_after("0".into());
            dialog.set_report_configured(false);
            dialog.set_include_annotations(false);
        }
        dialog.invoke_reset_scroll();
        dialog.window().set_size(slint::LogicalSize::new(524.0, 421.0));
        ui.set_owned_dialog_open(true);
        if let Err(error) = desktop_shell::show_owned_window(&ui, dialog.window()) {
            ui.set_owned_dialog_open(false);
            ui.set_status(format!("无法打开导出：{error}").into());
            ui.invoke_focus_result_export();
        } else {
            dialog.invoke_focus_scope();
        }
    });

    let (main, standard_window, advanced_window) = (ui.as_weak(), dialog.as_weak(), advanced_dialog.as_weak());
    ui.on_update_result_export(move |message, finished| {
        let dialog = advanced_window.upgrade().filter(|dialog| dialog.window().is_visible())
            .or_else(|| standard_window.upgrade());
        let (Some(ui), Some(dialog)) = (main.upgrade(), dialog) else { return };
        if finished {
            ui.set_export_running(false);
            ui.set_result_export_cancel_visible(false);
            ui.set_result_export_cancelling(false);
            ui.set_result_export_clipboard(false);
            dialog.set_export_running(false);
            dialog.set_export_cancel_requested(false);
        }
        if finished || !dialog.get_export_cancel_requested() {
            if dialog.window().is_visible() { dialog.set_export_status(message); }
            else if finished || !ui.get_result_export_cancelling() { ui.set_status(message); }
        }
    });

    let cancel = Arc::new(AtomicBool::new(false));
    let main = ui.as_weak();
    let cancel_request = cancel.clone();
    ui.on_cancel_result_export(move || {
        let Some(ui) = main.upgrade() else { return };
        if ui.get_result_export_cancel_visible() {
            cancel_request.store(true, Ordering::Release);
            ui.set_result_export_cancelling(true);
            ui.set_status(if ui.get_result_export_clipboard() { "正在取消复制…" } else { "正在取消导出…" }.into());
        }
    });

    let destination = Rc::new(RefCell::new(None::<PendingDestination>));
    let (main, window, reply, sender, cancel_destination) =
        (ui.as_weak(), dialog.as_weak(), destination.clone(), tx.clone(), cancel.clone());
    ui.on_result_export_target(move |path, error| {
        let Some(selected) = reply.borrow_mut().take() else { return };
        let (Some(ui), Some(dialog)) = (main.upgrade(), window.upgrade()) else { return };
        let target = if !error.is_empty() {
            Err(error.to_string().into())
        } else if path.is_empty() || ui.get_page_revision().as_str() != selected.export.revision {
            Ok(None)
        } else if let Some(name) = selected.folder_name {
            Ok(Some(Target::File(FileTarget { folder: path.into(), name, approved: None })))
        } else {
            file_target(&ui, Path::new(path.as_str()))
        };
        release_dialog(&ui);
        match target {
            Ok(Some(target)) => begin_export(&ui, &dialog, &sender, selected.export.command(target, cancel_destination.clone()), false),
            Ok(None) => (),
            Err(error) => ui.set_status(format!("无法选择导出位置：{error}").into()),
        }
    });

    let pending = Rc::new(RefCell::new(None));
    let (main, copy_window, plan) = (ui.as_weak(), options.as_weak(), pending.clone());
    options.on_cancel(move || {
        if let (Some(ui), Some(options)) = (main.upgrade(), copy_window.upgrade()) { cancel_options(&ui, &options, &plan); }
    });
    let (main, copy_window, plan) = (ui.as_weak(), options.as_weak(), pending.clone());
    options.window().on_close_requested(move || {
        if let (Some(ui), Some(options)) = (main.upgrade(), copy_window.upgrade()) { cancel_options(&ui, &options, &plan); }
        CloseRequestResponse::KeepWindowShown
    });
    options.on_limit_name(|name| copy_layout::limit_folder_name(&name).into());
    let (main, copy_window, plan, target) = (ui.as_weak(), options.as_weak(), pending.clone(), destination.clone());
    options.on_choose(move || {
        let (Some(ui), Some(options)) = (main.upgrade(), copy_window.upgrade()) else { return };
        if !options.window().is_visible() { return; }
        let name = options.get_folder_name();
        let configured = (|| {
            if !options.get_zip() { copy_layout::validate_folder_name(&name)?; }
            copy_layout::Options::parse(options.get_layout_index() + 1, options.get_conflict_index(),
                options.get_parents_index(), options.get_metadata())
        })();
        let configured = match configured {
            Ok(configured) => configured,
            Err(error) => { options.set_error(error.to_string().into()); return; }
        };
        let Some(plan) = plan.borrow_mut().take() else { return };
        desktop_shell::hide_owned_window(&ui, options.window());
        *target.borrow_mut() = Some(PendingDestination {
            export: ExportPlan {
                revision: plan.revision, scope: plan.scope, standard: true, format: plan.format,
                copy_options: Some(configured), report: None, report_captured_at: None,
                include_annotations: false, complete_counts: false,
            },
            folder_name: plan.format.folder().then(|| name.into()),
        });
        pick_destination(&ui, &plan.initial, plan.format, false);
    });

    for window in [dialog, advanced_dialog] {
        wire_dialog(ui, window, options, picker_start.clone(), tx, pending.clone(), destination.clone(), cancel.clone());
    }
}

fn wire_dialog(ui: &SearchWindow, dialog: &ResultExportWindow, options: &ResultCopyOptionsWindow,
    picker_start: PathBuf, tx: &SyncSender<Command>, pending: Rc<RefCell<Option<PendingCopy>>>,
    destination: Rc<RefCell<Option<PendingDestination>>>, cancel: Arc<AtomicBool>) {
    dialog.on_limit_export_edit(|previous, proposed, limit| {
        match super::result_annotations::limit_text_edit(&previous, &proposed, limit.max(0) as usize) {
            Some((text, caret)) => ExportLineEdit { text: text.into(), caret },
            None => ExportLineEdit { text: proposed, caret: -1 },
        }
    });
    let (main, window) = (ui.as_weak(), dialog.as_weak());
    dialog.on_request_close(move || {
        if let (Some(ui), Some(dialog)) = (main.upgrade(), window.upgrade()) { close(&ui, &dialog); }
    });
    let (main, window) = (ui.as_weak(), dialog.as_weak());
    dialog.window().on_close_requested(move || {
        if let (Some(ui), Some(dialog)) = (main.upgrade(), window.upgrade()) { close(&ui, &dialog); }
        CloseRequestResponse::KeepWindowShown
    });

    let window = dialog.as_weak();
    let folder_start = picker_start.clone();
    dialog.on_pick_export(move || {
        let Some(dialog) = window.upgrade() else { return };
        if !dialog.window().is_visible() || dialog.get_choosing_folder() || dialog.get_export_running() { return; }
        dialog.set_choosing_folder(true);
        let folder = dialog.get_export_folder();
        let start = if folder.is_empty() { folder_start.clone() } else { PathBuf::from(folder.as_str()) };
        match folder_picker::pick_named(dialog.window(), &start, "选择导出目录", "使用此文件夹") {
            Ok(Some(path)) => dialog.set_export_folder(path.to_string_lossy().into_owned().into()),
            Ok(None) => (),
            Err(error) => dialog.set_export_status(format!("无法选择导出位置：{error}").into()),
        }
        dialog.set_choosing_folder(false);
    });

    let window = dialog.as_weak();
    let cancel_request = cancel.clone();
    let export_owner = ui.as_weak();
    dialog.on_cancel_export(move || {
        let Some(dialog) = window.upgrade() else { return };
        if dialog.get_export_running() {
            cancel_request.store(true, Ordering::Release);
            if let Some(main) = export_owner.upgrade() { main.set_result_export_cancelling(true); }
            dialog.set_export_cancel_requested(true);
            dialog.set_export_status("已请求取消，等待当前后台读取结束；若文件已完成发布则保留。".into());
        }
    });

    let (main, window, tx) = (ui.as_weak(), dialog.as_weak(), tx.clone());
    let copy_window = options.as_weak();
    dialog.on_export_results(move || {
        let (Some(ui), Some(dialog)) = (main.upgrade(), window.upgrade()) else { return };
        if !dialog.window().is_visible() || dialog.get_choosing_folder() || dialog.get_export_running()
            || !ui.get_ready() || ui.get_busy() || ui.get_index_running() { return; }
        let Ok(format) = Format::parse(dialog.get_effective_format()) else { return };
        let standard = !dialog.get_advanced();
        if standard && format.copies() {
            let Some(options) = copy_window.upgrade() else { return };
            if pending.borrow().is_some() { return; }
            let plan = PendingCopy { revision: dialog.get_revision().into(), scope: dialog.get_export_scope(),
                format, initial: initial_folder(&dialog, &picker_start) };
            options.set_zip(!format.folder());
            options.set_ui_font(ui.get_ui_font());
            options.set_dark(ui.get_dark());
            options.set_folder_name("检索文件".into());
            options.set_layout_index(0);
            options.set_conflict_index(0);
            options.set_parents_index(0);
            options.set_metadata(true);
            options.set_error("".into());
            options.window().set_size(slint::LogicalSize::new(464.0, 431.0));
            desktop_shell::hide_owned_window(&ui, dialog.window());
            match desktop_shell::show_owned_window(&ui, options.window()) {
                Ok(()) => { *pending.borrow_mut() = Some(plan); options.invoke_focus_first(); }
                Err(error) => { release_dialog(&ui); ui.set_status(format!("无法打开副本选项：{error}").into()); }
            }
            return;
        }
        let include_annotations = dialog.get_annotations_available() && dialog.get_include_annotations() && format.supports_annotations();
        let report = match report_options(&dialog, format, include_annotations) {
            Ok(report) => {
                dialog.set_export_error("".into());
                report
            }
            Err(error) => {
                let message = error.to_string().into();
                if standard { dialog.invoke_show_export_error(message); }
                else { dialog.set_export_status(message); }
                return;
            }
        };
        let copy = standard && dialog.get_copy_to_clipboard();
        let in_place = !standard;
        let copy_options = if format.copies() {
            match copy_layout::Options::parse(dialog.get_copy_layout(), dialog.get_copy_conflict(), dialog.get_copy_parents(), dialog.get_copy_metadata()) {
                Ok(options) => Some(options),
                Err(error) => { dialog.set_export_status(error.to_string().into()); return; }
            }
        } else { None };
        let export = ExportPlan {
            revision: dialog.get_revision().into(), scope: dialog.get_export_scope(), standard, format,
            report_captured_at: report.as_ref().filter(|layout| layout.standard).map(|_| chrono::Utc::now()),
            copy_options, report, include_annotations,
            complete_counts: dialog.get_export_deferred_counts() && matches!(format, Format::Csv | Format::Tsv) && dialog.get_export_complete_counts(),
        };
        let target = if copy {
            close(&ui, &dialog);
            Target::Clipboard
        } else if in_place {
            let stem = dialog.get_export_name();
            let name = if format.folder() { stem.to_string() } else { format!("{stem}.{}",format.extension()) };
            Target::File(FileTarget { folder: dialog.get_export_folder().into(), name, approved: None })
        } else {
            desktop_shell::hide_owned_window(&ui, dialog.window());
            *destination.borrow_mut() = Some(PendingDestination { export, folder_name: None });
            pick_destination(&ui, &initial_folder(&dialog, &picker_start), format, dialog.get_rule_trial());
            return;
        };
        begin_export(&ui, &dialog, &tx, export.command(target, cancel.clone()), in_place);
    });
}
