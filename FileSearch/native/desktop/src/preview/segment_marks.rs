
use super::{Segment, Windows, WINDOWS, Marks, DocumentLayout, SearchWindow};
use crate::preview_text_layout::{Run, navigate};
use slint::{ComponentHandle, ModelRc, SharedString, VecModel};
use std::{cell::Cell, ops::Range, sync::Arc};

#[derive(PartialEq)]
struct Request {
    revision: String,
    source: super::Source,
    text: SharedString,
    offset: u64,
    rules: Arc<[Range<u64>]>,
    query: SharedString,
    case: bool,
}

impl Request {
    fn current(windows: &Windows, ui: &SearchWindow) -> Option<Self> {
        if ui.get_preview_mode() != 2 || ui.get_exit_pending() || ui.get_preview_restart_required() ||
            ui.get_section() != 0 || ui.get_preview_text().is_empty() { return None; }
        let (revision, Segment {source, text, offset, rule_ranges, ..}, _) = windows.target(ui)?;
        let style = ui.get_preview_text_style();
        Some(Self { revision, source, text, offset, rules: if style.rule_marks { rule_ranges } else { Arc::default() },
            query: if style.find_marks && ui.get_preview_find_open() { ui.get_preview_find_text() } else { SharedString::default() },
            case: ui.get_preview_find_case() })
    }
}

pub(super) struct Projection {
    request: Request,
    marks: Marks,
    runs: Vec<Run>,
}

thread_local! { static QUEUED: Cell<bool> = const { Cell::new(false) }; }

pub(super) fn queue() {
    if QUEUED.replace(true) { return; }
    if slint::invoke_from_event_loop(|| {
        QUEUED.set(false);
        WINDOWS.with_borrow_mut(|windows| {
            let Some(ui) = windows.main.upgrade() else { return; };
            let Some(request) = Request::current(windows,&ui) else {
                if windows.projection.take().is_some() {
                    ui.set_segment_confirmed(false);
                    ui.set_segment_marks(Default::default());
                    ui.set_segment_positions(Default::default());
                }
                ui.set_segment_status(if ui.get_preview_restart_required() {
                    "原规则位置待确认，未显示旧位置。"
                } else { "当前没有可确认的文字段。" }.into());
                return;
            };
            if windows.projection.as_ref().is_none_or(|old|old.request != request) {
                let marks = Marks::new(&request.text, request.offset, &request.rules, &request.query, request.case);
                let runs = marks.runs(&request.text,request.offset);
                let rows:Vec<SharedString> = runs.iter().take(256).map(|run| {
                    let label = match run.kind { 1 => "规则匹配", 2 => "文件内查找", _ => "两组重叠" };
                    format!("字符 {} · {label}", crate::grouped_count(run.position)).into()
                }).collect();
                ui.set_segment_positions(ModelRc::new(VecModel::from(rows)));
                ui.set_segment_confirmed(true);
                windows.projection = Some(Projection { request, marks, runs });
            }
            let Some(current) = &windows.projection else { return; };
            let paths = if current.marks.has_marks() {
                DocumentLayout::read_named(ui.window(),"main-preview-document").map(|layout| layout.draw(&current.request.text,
                    &current.marks,[ui.get_preview_text_view_x(),ui.get_preview_text_view_y(),
                    ui.get_preview_text_view_width(),ui.get_preview_text_view_height()])).unwrap_or_default()
            } else { Default::default() };
            let mut status = String::from("仅当前文字段，不代表全文件次数。");
            if current.marks.limited() { status.push_str(" 标记达到本段容量限制。"); }
            if paths.limited && !current.marks.limited() { status.push_str(" 当前屏幕仅绘制部分标记，仍可用位置列表定位。"); }
            if current.runs.len() > 256 { status.push_str(" 位置列表显示前 256 段；本段前后按钮可浏览其余已投影标记。"); }
            if ui.get_segment_status().as_str() != status { ui.set_segment_status(status.into()); }
            if ui.get_segment_marks() != paths { ui.set_segment_marks(paths); }
        });
    }).is_err() { QUEUED.set(false); }
}

pub(super) fn select(index: i32) {
    WINDOWS.with_borrow(|windows| {
        let Some(ui) = windows.main.upgrade().filter(|ui|!ui.get_busy()) else { return; };
        let Some(current) = &windows.projection else { return; };
        if Request::current(windows,&ui).as_ref() != Some(&current.request) { return; }
        let run = match index {
            -2 | -1 => navigate(&current.runs,ui.get_preview_text_anchor().max(0) as usize,
                ui.get_preview_text_cursor().max(0) as usize,index == -2),
            0..=255 => current.runs.get(index as usize),
            _ => None,
        };
        if let Some(run) = run {
            ui.invoke_select_preview_text(run.bytes.start as i32,run.bytes.end as i32);
        }
    });
}