use super::{desktop_shell, AdvancedDraft, finish_deferred_session_notice, package_entry, require, rule_source, CommandPaletteRow, CommandPaletteWindow, LocalHelpWindow, Result, SearchWindow};
use slint::{
    winit_030::{winit::event::{Ime, WindowEvent}, EventResult, WinitWindowAccessor},
    ComponentHandle, Model, ModelRc, VecModel,
};
use std::{cell::Cell, path::{Path, PathBuf}, rc::Rc};

#[derive(Clone, Copy)]
enum Action {
    Page(i32),
    Start,
    PauseOrResume,
    Stop,
    Locations,
    NameConditions,
    ChooseRules,
    SavedConditions,
    ScanResources,
    ResultFilter,
    Export,
    AdvancedExport,
    RefreshResults,
    PreviousPage,
    NextPage,
    TaskConditions,
    DetachedPreview,
    PreviewFind,
    PreviewHit(bool),
    RefreshHistory,
    HistorySearch,
    Settings,
    NavigateTask(bool),
}

struct Entry {
    id: &'static str,
    category: &'static str,
    title: &'static str,
    keywords: &'static str,
    shortcut: &'static str,
    unavailable: &'static str,
    action: Action,
}

const fn entry(id: &'static str, category: &'static str, title: &'static str, keywords: &'static str,
    shortcut: &'static str, unavailable: &'static str, action: Action) -> Entry {
    Entry { id, category, title, keywords, shortcut, unavailable, action }
}

// Order, captions and search terms follow MainWindow.CommandPalette in the frozen WPF release.
const ENTRIES: &[Entry] = &[
    entry("page.scan", "页面", "查找与结果", "导航 切换", "", "暂时不能切换页面。", Action::Page(0)),
    entry("page.rules", "页面", "规则集管理", "导航 切换", "", "暂时不能切换页面。", Action::Page(1)),
    entry("page.history", "页面", "打开历史页", "导航 切换", "", "暂时不能切换页面。", Action::Page(2)),
    entry("scan.start", "查找", "开始查找", "扫描 搜索 开始", "", "当前不能开始查找，请先完成查找页上的准备。", Action::Start),
    entry("scan.pause", "扫描", "暂停或继续当前任务", "控制 恢复", "", "需要有可暂停或继续的任务。", Action::PauseOrResume),
    entry("scan.stop", "扫描", "停止当前任务", "结束 控制", "", "需要有可停止的任务。", Action::Stop),
    entry("scan.locations", "条件", "更多位置选择", "目录 文件 动态 清单", "", "请在查找页展开位置条件。", Action::Locations),
    entry("scan.names", "条件", "名称条件", "文件名 路径", "", "当前不能打开名称条件。", Action::NameConditions),
    entry("scan.rules", "条件", "选择附加规则集", "多规则 任意 全部", "", "请在查找页展开规则条件。", Action::ChooseRules),
    entry("scan.saved", "会话", "保存与打开", "条件 结果 收藏 工作区 切换", "", "当前条件或会话暂不能保存与打开。", Action::SavedConditions),
    entry("scan.resources", "条件", "调整扫描占用", "性能 CPU 速度 内存", "", "当前状态下暂不能调整扫描占用。", Action::ScanResources),
    entry("results.filter", "结果", "筛选结果", "文件 类型 目录", "", "需要先显示可筛选的结果。", Action::ResultFilter),
    entry("results.export", "结果", "导出菜单", "报告 CSV 关键词 文件副本", "", "需要先显示可导出的结果。", Action::Export),
    entry("results.refresh", "结果", "刷新结果", "更新", "", "需要先显示可刷新的任务结果。", Action::RefreshResults),
    entry("results.previous", "结果", "上一页结果", "分页", "", "上一页结果当前不可用。", Action::PreviousPage),
    entry("results.next", "结果", "下一页结果", "分页", "", "下一页结果当前不可用。", Action::NextPage),
    entry("task.previous", "任务", "上个任务", "导航 后退 Alt 左", "Alt+左箭头", "上个任务当前不可用。", Action::NavigateTask(false)),
    entry("task.next", "任务", "下个任务", "导航 前进 Alt 右", "Alt+右箭头", "下个任务当前不可用。", Action::NavigateTask(true)),
    entry("task.conditions", "任务", "查看本次冻结条件", "快照", "", "当前任务没有可从此处查看的冻结条件。", Action::TaskConditions),
    entry("preview.find", "预览", "在文件中查找", "正文 Ctrl F", "Ctrl+F", "请打开可搜索的文件预览。", Action::PreviewFind),
    entry("preview.detached", "预览", "独立查看文字段", "窗口", "", "请打开可独立查看的文本预览。", Action::DetachedPreview),
    entry("preview.previous", "预览", "上一处命中", "定位", "Shift+F3（文件内查找关闭时）", "当前预览没有可跳转的上一处命中。", Action::PreviewHit(true)),
    entry("preview.next", "预览", "下一处命中", "定位", "F3（文件内查找关闭时）", "当前预览没有可跳转的下一处命中。", Action::PreviewHit(false)),
    entry("history.search", "历史", "查找历史记录", "历史任务 搜索", "在历史查找框按 Enter", "历史查找暂不可用。", Action::HistorySearch),
    entry("history.refresh", "历史", "刷新历史", "任务", "", "正在读取历史，请稍候。", Action::RefreshHistory),
    entry("settings", "应用", "设置", "选项", "", "当前不能打开设置。", Action::Settings),
];
static ADVANCED_EXPORT: Entry = entry("results.export-advanced", "结果", "导出高级格式…",
    "额外格式 JSONL TSV", "", "需要先显示可导出的结果。", Action::AdvancedExport);

// WPF MaxLength counts UTF-16 code units. Preserve the unchanged suffix
// when a long paste replaces a selection in the middle of the query.
fn bounded_edit(previous:&str, next:&str)->String{
    if next.encode_utf16().count()<=256{return next.to_owned();}
    let prefix=previous.chars().zip(next.chars()).take_while(|(a,b)|a==b)
        .map(|(c,_)|c.len_utf8()).sum::<usize>();
    let suffix=previous[prefix..].chars().rev().zip(next[prefix..].chars().rev())
        .take_while(|(a,b)|a==b).map(|(c,_)|c.len_utf8()).sum::<usize>();
    let mut value=next[..prefix].to_owned();
    let tail=&next[next.len()-suffix..];
    let mut units=value.encode_utf16().count()+tail.encode_utf16().count();
    for ch in next[prefix..next.len()-suffix].chars(){
        units+=ch.len_utf16();
        if units>256{break;}
        value.push(ch);
    }
    value.push_str(tail);
    value
}

fn filtered(query: &str) -> impl Iterator<Item = &'static Entry> {
    use windows::Win32::Globalization::{FindStringOrdinal,FIND_FROMSTART};
    let terms:Vec<Vec<u16>>=query.split_whitespace().map(|s|s.encode_utf16().collect()).collect();
    ENTRIES.iter().chain((!terms.is_empty()).then_some(&ADVANCED_EXPORT)).filter(move |command| {
        if terms.is_empty(){return true;}
        let fields=[command.category,command.title,command.keywords,command.shortcut]
            .map(|s|s.encode_utf16().collect::<Vec<_>>());
        terms.iter().all(|term|fields.iter().any(|field|!field.is_empty() &&
            unsafe{FindStringOrdinal(FIND_FROMSTART,field,term,true)}>=0))
    })
}

fn unavailable(ui: &SearchWindow, command: &Entry, opened_page: i32) -> Option<&'static str> {
    if !ui.get_ready() || ui.get_exit_pending() || ui.get_exit_preparing() {
        return Some("主窗口暂时不能执行命令。");
    }
    let page = ui.get_section();
    let idle = !ui.get_busy() && !ui.get_scanning() && !ui.get_index_running();
    match command.action {
        Action::Page(index) => {
            return (page >= 4 || ui.get_busy() || ui.get_rule_dirty() || ui.get_rule_import_open()
                || ui.get_index_running() || index == 1 && ui.get_scanning()).then_some(command.unavailable);
        }
        Action::Settings => {
            return (page >= 4 || ui.get_busy() || ui.get_rule_dirty() || ui.get_rule_import_open()
                || ui.get_index_running()).then_some(command.unavailable);
        }
        _ => {}
    }
    if page != opened_page { return Some("当前工作区或页面已变化，请重新打开查找功能。"); }
    if command.category == "历史" && page != 1 { return Some("请先打开历史页。"); }
    if command.category != "历史" && page != 0 { return Some("请先打开查找与结果页。"); }
    let result = idle && !ui.get_page_revision().is_empty();
    if ui.get_export_running() && matches!(command.action, Action::Export | Action::AdvancedExport) {
        return Some("正在导出或复制结果，请等待完成，或从结果工具栏取消。");
    }
    let usable = match command.action {
        Action::Start => idle && ui.get_conditions_valid(),
        Action::PauseOrResume => !ui.get_busy() && ui.get_scanning() && (ui.get_can_pause() || ui.get_can_resume()),
        Action::Stop => !ui.get_busy() && ui.get_scanning() && ui.get_can_stop(),
        Action::Locations => idle && !ui.get_scope_live(),
        Action::NameConditions => idle,
        Action::ChooseRules => ui.get_scan_rule_command_available(),
        Action::SavedConditions | Action::ScanResources => idle,
        Action::ResultFilter => result && ui.get_result_applied_view() == 1,
        Action::Export | Action::AdvancedExport => ui.get_result_page_ready(),
        Action::RefreshResults => ui.get_result_page_ready() && !ui.get_body_composing(),
        Action::PreviousPage => ui.get_result_can_page() && ui.get_previous(),
        Action::NextPage => ui.get_result_can_page() && ui.get_more(),
        Action::NavigateTask(forward) => ui.get_task_navigation_ready()
            && if forward { ui.get_can_next_task() } else { ui.get_can_previous_task() },
        Action::TaskConditions => result,
        Action::DetachedPreview => result && ui.get_detached_preview_available(),
        Action::PreviewFind => ui.get_preview_find_command_available(),
        Action::PreviewHit(backward) => if backward {ui.get_preview_previous_available()} else {ui.get_preview_next_available()},
        Action::RefreshHistory | Action::HistorySearch => !ui.get_busy(),
        _ => false,
    };
    (!usable).then_some(command.unavailable)
}

fn execute(ui: &SearchWindow, action: Action) {
    match action {
        Action::Page(page) => ui.invoke_select_workspace_page(page),
        Action::Start => ui.invoke_start_from_scan_page(),
        Action::PauseOrResume if ui.get_can_resume() => ui.invoke_resume(),
        Action::PauseOrResume => ui.invoke_pause(),
        Action::Stop => ui.invoke_stop(),
        Action::Locations => ui.invoke_open_location_menu(),
        Action::NameConditions => ui.invoke_open_name_condition(),
        Action::ChooseRules => ui.invoke_open_scan_rule_entry(),
        Action::SavedConditions => ui.invoke_open_condition_files_entry(),
        Action::ScanResources => ui.global::<AdvancedDraft>().invoke_edit_scan_resources(),
        Action::ResultFilter => ui.invoke_open_result_filters(),
        Action::Export => ui.invoke_open_export(false),
        Action::AdvancedExport => ui.invoke_open_export(true),
        Action::RefreshResults => ui.invoke_refresh_displayed_results(),
        Action::PreviousPage => ui.invoke_previous_page(),
        Action::NextPage => ui.invoke_next_page(),
        Action::TaskConditions => ui.invoke_open_task_conditions(),
        Action::DetachedPreview => ui.invoke_show_detached_preview(),
        Action::PreviewFind => ui.invoke_open_preview_find_entry(),
        Action::PreviewHit(backward) => ui.invoke_move_preview_hit(backward),
        Action::RefreshHistory => ui.invoke_refresh_history(),
        Action::HistorySearch => ui.invoke_focus_history_search(),
        Action::Settings => ui.invoke_open_settings_entry(),
        Action::NavigateTask(forward) => ui.invoke_navigate_task(forward),
    }
}

fn current(palette: &CommandPaletteWindow) -> Option<&'static Entry> {
    let row = palette.get_rows().row_data(usize::try_from(palette.get_selected()).ok()?)?;
    ENTRIES.iter().chain([&ADVANCED_EXPORT]).find(|entry| row.id == entry.id)
}

fn describe(ui: &SearchWindow, palette: &CommandPaletteWindow, page: i32) {
    if palette.get_query().encode_utf16().count() > 256 {
        palette.set_feedback("命令查找文字过长。".into());
        palette.set_can_run(false);
        return;
    }
    let Some(command) = current(palette) else {
        palette.set_feedback("没有匹配的命令。".into());
        palette.set_can_run(false);
        return;
    };
    let reason = unavailable(ui, command, page);
    palette.set_can_run(reason.is_none());
    let mut feedback = reason.unwrap_or_default().to_owned();
    if !command.shortcut.is_empty() {
        if !feedback.is_empty() { feedback.push('\n'); }
        feedback.push_str("快捷键 ");
        feedback.push_str(command.shortcut);
    }
    palette.set_feedback(feedback.into());
}

fn refresh(ui: &SearchWindow, palette: &CommandPaletteWindow, page: i32) {
    let query = palette.get_query();
    let selected = current(palette).map(|entry| entry.id);
    let rows = if query.encode_utf16().count() > 256 {
        Vec::new()
    } else {
        filtered(query.as_str()).map(|command| CommandPaletteRow {
            id: command.id.into(),
            label: format!("{} · {}", command.category, command.title).into(),
            available: unavailable(ui, command, page).is_none(),
        }).collect::<Vec<_>>()
    };
    let next = if rows.is_empty() { -1 } else {
        rows.iter().position(|row| selected.is_some_and(|id| row.id == id)).unwrap_or(0) as i32
    };
    palette.set_rows(ModelRc::new(VecModel::from(rows)));
    palette.set_selected(next);
    describe(ui, palette, page);
    palette.invoke_reveal_selection();
}

fn dismiss(ui: &SearchWindow, window: &slint::Window, palette: bool) {
    desktop_shell::hide_owned_window(ui, window);
    ui.set_owned_dialog_open(false);
    if palette { ui.invoke_restore_dialog_focus(); } else { ui.invoke_focus_application_menu_button(); }
    finish_deferred_session_notice(ui);
}

fn help_line(mut rest: &str) -> String {
    let mut rendered = String::new();
    while let Some((before, candidate)) = rest.split_once('[') {
        let Some((label, after)) = candidate.split_once(']') else { break; };
        if let Some((_, remaining)) = after.strip_prefix('(').and_then(|url| url.split_once(')')) {
            rendered.push_str(before.strip_suffix('!').unwrap_or(before));
            rendered.push_str(label);
            rest = remaining;
        } else {
            rendered.push_str(&rest[..rest.len() - after.len()]);
            rest = after;
        }
    }
    rendered.push_str(rest);
    rendered.replace("**", "").replace('`', "")
}

fn packaged_help(package: &Path) -> Result<String> {
    let bytes = package_entry::read_bounded(&package.join("使用说明.md"), 131_072)?;
    let text = rule_source::decode_unicode_text(&bytes)?;
    require(!text.trim().is_empty(), "使用帮助内容为空")?;
    Ok(render_help_text(&text))
}

fn render_help_text(text: &str) -> String {
    let mut paragraphs = Vec::new();
    let mut lines = Vec::new();
    for line in text.lines().chain(std::iter::once("")) {
        if line.trim().is_empty() {
            if !lines.is_empty() {
                let block = lines.join("\n");
                let block = block.trim();
                let block = if block.starts_with('#') { block.trim_start_matches('#').trim_start() } else { block };
                paragraphs.push(help_line(block));
                lines.clear();
            }
        } else {
            lines.push(line);
        }
    }
    paragraphs.join("\n\n")
}

pub(super) fn wire(ui: &SearchWindow, palette: &CommandPaletteWindow, help: &LocalHelpWindow, package: PathBuf) {
    // Register the hidden Winit windows before the event loop handles either entry.
    let _ = palette.window().has_winit_window();
    let last_query=std::rc::Rc::new(std::cell::RefCell::new(String::new()));
    let _ = help.window().has_winit_window();
    let page = Rc::new(Cell::new(0));
    {
        let main = ui.as_weak();
        let dialog = palette.as_weak();
        let opened = page.clone();
        let previous=last_query.clone();
        ui.on_open_command_palette(move || {
            let (Some(ui), Some(palette)) = (main.upgrade(), dialog.upgrade()) else { return; };
            if ui.get_owned_dialog_open() || !ui.get_ready() || ui.get_exit_pending() || ui.get_exit_preparing() || ui.get_section() >= 4 {
                return;
            }
            opened.set(ui.get_section());
            ui.invoke_remember_dialog_focus();
            palette.set_ui_font(ui.get_ui_font());
            palette.set_dark(ui.get_dark());
            palette.set_composing(false);
            palette.set_rows(ModelRc::default());
            previous.borrow_mut().clear();
            palette.set_query("".into());
            refresh(&ui, &palette, opened.get());
            ui.set_owned_dialog_open(true);
            if let Err(error) = desktop_shell::show_owned_window(&ui, palette.window()) {
                ui.set_owned_dialog_open(false);
                ui.set_status(format!("无法打开查找功能：{error}").into());
            } else {
                palette.invoke_focus_search();
            }
        });
    }
    {
        let main = ui.as_weak();
        let dialog = palette.as_weak();
        let opened = page.clone();
        palette.on_filter(move |value| {
            if let (Some(ui), Some(palette)) = (main.upgrade(), dialog.upgrade()) {
                let edited=bounded_edit(&last_query.borrow(),value.as_str());
                if edited!=value.as_str(){palette.set_query(edited.as_str().into());}
                *last_query.borrow_mut()=edited;
                refresh(&ui, &palette, opened.get());
            }
        });
    }
    {
        let main = ui.as_weak();
        let dialog = palette.as_weak();
        let opened = page.clone();
        palette.on_select(move |index| {
            let (Some(ui), Some(palette)) = (main.upgrade(), dialog.upgrade()) else { return; };
            if index < 0 || index as usize >= palette.get_rows().row_count() { return; }
            palette.set_selected(index);
            describe(&ui, &palette, opened.get());
            palette.invoke_reveal_selection();
        });
    }
    {
        let main = ui.as_weak();
        let dialog = palette.as_weak();
        palette.on_run_command(move || {
            let (Some(ui), Some(palette)) = (main.upgrade(), dialog.upgrade()) else { return; };
            let Some(command) = current(&palette) else { return; };
            if palette.get_composing() { return; }
            if unavailable(&ui, command, page.get()).is_some() { describe(&ui, &palette, page.get()); return; }
            let opened = page.get();
            dismiss(&ui, palette.window(), true);
            let main = ui.as_weak();
            let run = move || {
                let Some(ui) = main.upgrade() else { return };
                if let Some(reason) = unavailable(&ui, command, opened) {
                    ui.set_status(reason.into());
                } else {
                    execute(&ui, command.action);
                }
            };
            if matches!(command.action, Action::DetachedPreview) {
                // Let the modal window finish closing before a modeless preview takes focus.
                let _ = slint::invoke_from_event_loop(run);
            } else {
                run();
            }
        });
    }
    {
        let main = ui.as_weak();
        let dialog = palette.as_weak();
        palette.on_dismiss(move || {
            if let (Some(ui), Some(palette)) = (main.upgrade(), dialog.upgrade()) { dismiss(&ui, palette.window(), true); }
        });
        let dialog = palette.as_weak();
        palette.window().on_close_requested(move || {
            if let Some(palette) = dialog.upgrade() { palette.invoke_dismiss(); }
            slint::CloseRequestResponse::KeepWindowShown
        });
        let dialog = palette.as_weak();
        palette.window().on_winit_window_event(move |_, event| {
            if let Some(palette) = dialog.upgrade() {
                match event {
                    WindowEvent::Ime(Ime::Preedit(text, _)) => palette.set_composing(!text.is_empty()),
                    WindowEvent::Ime(Ime::Commit(_) | Ime::Disabled) | WindowEvent::Focused(false) => palette.set_composing(false),
                    _ => {}
                }
            }
            EventResult::Propagate
        });
    }
    {
        let main = ui.as_weak();
        let dialog = help.as_weak();
        ui.on_open_help(move || {
            let (Some(ui), Some(help)) = (main.upgrade(), dialog.upgrade()) else { return; };
            if ui.get_owned_dialog_open() || ui.get_exit_pending() || ui.get_exit_preparing() { return; }
            let Ok(text) = packaged_help(&package) else {
                ui.set_status("使用帮助暂时无法读取，请保留完整的软件文件夹后重试。".into());
                return;
            };
            help.set_ui_font(ui.get_ui_font());
            help.set_dark(ui.get_dark());
            help.set_body(text.into());
            ui.set_owned_dialog_open(true);
            if let Err(error) = desktop_shell::show_owned_window(&ui, help.window()) {
                ui.set_owned_dialog_open(false);
                ui.set_status(format!("无法打开使用帮助：{error}").into());
            } else {
                help.invoke_focus_close();
            }
        });
    }
    {
        let main = ui.as_weak();
        let dialog = help.as_weak();
        help.on_dismiss(move || {
            if let (Some(ui), Some(help)) = (main.upgrade(), dialog.upgrade()) { dismiss(&ui, help.window(), false); }
        });
        let dialog = help.as_weak();
        help.window().on_close_requested(move || {
            if let Some(help) = dialog.upgrade() { help.invoke_dismiss(); }
            slint::CloseRequestResponse::KeepWindowShown
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn query_paste_keeps_suffix_and_utf16_boundaries(){
        let a="查".repeat(254);
        assert_eq!(bounded_edit(&format!("{a}尾"),&format!("{a}😀尾")),format!("{a}尾"));
        assert_eq!(bounded_edit("任务",&format!("任{}务","😀".repeat(130))),format!("任{}务","😀".repeat(127)));
    }

    #[test]
    fn palette_keeps_the_frozen_order_and_matches_all_terms() {
        let all: Vec<_> = filtered("").map(|entry| entry.id).collect();
        assert_eq!(all.len(), 26);
        assert_eq!(all.iter().collect::<std::collections::HashSet<_>>().len(), all.len());
        assert_eq!(&all[..4], &["page.scan", "page.rules", "page.history", "scan.start"]);
        assert_eq!(filtered("结果 csv").map(|entry| entry.id).collect::<Vec<_>>(), ["results.export"]);
        assert_eq!(filtered("jsonl").map(|entry| entry.id).collect::<Vec<_>>(), ["results.export-advanced"]);
        assert_eq!(filtered("预览 ctrl+f").map(|entry| entry.id).collect::<Vec<_>>(), ["preview.find"]);
        assert!(matches!(filtered("导航 后退 Alt 左").next().map(|entry| entry.action), Some(Action::NavigateTask(false))));
        assert!(matches!(filtered("导航 前进 Alt 右").next().map(|entry| entry.action), Some(Action::NavigateTask(true))));
        assert!(filtered("公开网络 退出").next().is_none());
    }

    #[test]
    fn help_retains_literal_patterns_and_only_displays_link_labels() {
        assert_eq!(help_line("**查找** `*.txt` [说明](local.md) ![示意](figure.png)"), "查找 *.txt 说明 示意");
        assert_eq!(help_line("[保留] 和 [未闭合"), "[保留] 和 [未闭合");
        assert!(rule_source::decode_unicode_text(&[0xEF, 0xBB, 0xBF, 0xFF]).is_err());
        assert_eq!(render_help_text("\n  # 标题  \r\n\r\n  正文\n# 保留行内井号\n\n  \n[说明](local.md)  "),
            "标题\n\n正文\n# 保留行内井号\n\n说明");
    }
}
