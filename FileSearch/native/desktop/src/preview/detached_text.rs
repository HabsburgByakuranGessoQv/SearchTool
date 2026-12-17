use super::{Command, DetachedPreviewWindow, Peer, Result, SearchWindow, desktop_shell, detached_visual,
    detached_task::TaskView, detached_transfer::{self, Outcome, Transfer}, preview_basis::is_hash, preview_find,
    preview_text_layout::{DocumentLayout, Marks}};
use serde_json::{Value, json};
use slint::{CloseRequestResponse, ComponentHandle, Model, Timer, winit_030::{WinitWindowAccessor,
    winit::platform::windows::WindowExtWindows}};
use std::{cell::{Cell, RefCell}, ops::Range, rc::Rc,
    sync::{Arc, atomic::{AtomicBool, Ordering}, mpsc::SyncSender}, time::Duration};

const CHARACTERS: u64 = 65536;
const INITIAL: &str = "独立查看已打开的文字，不跟随主窗口选择。";
const FOLLOWING: &str = "已打开独立文字段。";
const WAITING: &str = "主窗尚无已确认的文字视图，保留原文字并等待。";
const CHANGED: &str = "来源或文字排布已变化，保留旧文字；请回主窗口重新读取后再打开。";
const UNAVAILABLE: &str = "当前内容无法确认，已保留原文字。";

#[path = "segment_marks.rs"]
mod segment_marks;
#[path = "detached_text_return.rs"]
mod restore;
#[path = "task_text_bookmark.rs"]
mod task_text;
pub(super) use task_text::{TaskText, take_find_session};
pub(super) use restore::ReturnWork;

#[derive(Clone, PartialEq, Eq, serde::Serialize)]
struct Source {
    job: String,
    item: String,
    sequence: u64,
    hash: String,
    provider: String,
    layout: String,
}

impl Source {
    fn matches(&self, reply: &Value) -> bool {
        reply["contentSourceHash"].as_str().is_some_and(|value| value.eq_ignore_ascii_case(&self.hash)) &&
            reply["contentProvider"] == self.provider &&
            reply["contentLayoutHash"].as_str().is_some_and(|value| value.eq_ignore_ascii_case(&self.layout))
    }
}

#[derive(Clone, PartialEq, Eq)]
pub(super) struct Segment {
    source: Source,
    offset: u64,
    text: slint::SharedString,
    length: u64,
    more: bool,
    find_layout: Option<FindLayout>,
    selection: (i32, i32),
    rule_ranges: Arc<[Range<u64>]>,
}

#[derive(Clone, PartialEq, Eq, serde::Serialize)]
struct FindLayout { current:Option<crate::current_rules::Mark>, hash: String, coverage: String, rule: Option<Option<String>>, anchor: Option<crate::selected_context::Anchor> }

pub(super) struct HitFrame {
    pub ranges: Arc<[Range<u64>]>,
    pub anchor: crate::selected_context::Anchor,
    pub pair: Option<crate::selected_context::Pair>,
    pub job: String, pub item: String, pub sequence: u64,
    pub hash: String, pub provider: String, pub layout: String, pub coverage: String,
    pub rule: Option<String>, pub offset: u64, pub more: bool,
}

pub(super) fn page_ranges(page: &Value, rule: Option<&str>) -> Arc<[Range<u64>]> {
    let mut ranges = Vec::new();
    for row in page["locations"].as_array().into_iter().flatten().take(2049) {
        for location in [row, &row["alternative"]] {
            if rule.is_some_and(|id| !location["ruleIds"].as_array().is_some_and(|ids|ids.iter().any(|item|item == id))) { continue; }
            if let (Some(start),Some(length)) = (location["offset"].as_u64(),location["length"].as_u64()) {
                if let Some(end) = start.checked_add(length).filter(|end|*end > start && *end <= i64::MAX as u64) {
                    ranges.push(start..end);
                }
            }
        }
    }
    ranges.into()
}

impl Segment {
    fn next_offset(&self) -> Option<u64> {
        self.more.then(|| self.offset.checked_add(self.length)).flatten()
    }
    fn found(source: Source, text: slint::SharedString, selection: (i32, i32), frame: preview_find::FindFrame) -> Self {
        let length = text.encode_utf16().count() as u64;
        Self { source, offset: frame.offset, length, more: frame.more, text,
            find_layout: Some(FindLayout { current:None, hash: frame.layout, coverage: frame.coverage, rule: None, anchor: None }),
            selection, rule_ranges: Arc::default() }
    }

    fn from_reply(source: Source, find_layout: Option<FindLayout>, requested: u64, reply: &Value, maximum: u64) -> Option<Self> {
        let offset = reply["offset"].as_u64()?;
        let matches = match &find_layout {
            Some(layout) => (if layout.rule.is_some() { offset == requested }
                else { (requested.saturating_sub(1)..=requested).contains(&offset) }) &&
                reply["layoutHash"].as_str().is_some_and(|hash| hash.eq_ignore_ascii_case(&layout.hash)) &&
                reply["layoutCoverage"] == layout.coverage,
            None => offset == requested && source.matches(reply),
        };
        if !matches || reply["contentStatus"] != "Available" || reply["sourceChanged"] != false ||
            reply["contentIdentityChanged"] == true || reply["contentLayoutChanged"] == true ||
            reply["layoutChanged"] == true || reply["partialReadBoundary"] == true {
            return None;
        }
        let text = reply["text"].as_str()?;
        let length = text.encode_utf16().count() as u64;
        let more = reply["hasMore"].as_bool()?;
        let rule_ranges = if find_layout.is_none() && source.provider == "text" {
            // For the text provider, the Host returns these only when the recorded layout agrees.
            reply["locations"].as_array().into_iter().flatten().filter_map(|location| {
                let start = location["offset"].as_u64()?;
                let length = location["length"].as_u64()?;
                (length > 0).then_some(start..start.checked_add(length)?)
            }).collect::<Vec<_>>().into()
        } else { Arc::default() };
        (length <= maximum && offset <= i64::MAX as u64 - length && (!more || length > 0))
            .then(|| Self { source, offset, text: text.into(), length, more, find_layout, selection: (0, 0), rule_ranges })
    }

    pub(super) fn initial(job: &str, item: &str, sequence: u64, reply: &Value, maximum: u64) -> Option<Self> {
        let hash = reply["contentSourceHash"].as_str()?.to_owned();
        let provider = reply["contentProvider"].as_str()?.to_owned();
        let layout = reply["contentLayoutHash"].as_str()?.to_owned();
        if !is_hash(&hash) || !is_hash(&layout) || !matches!(provider.as_str(), "text" | "document:segments-v1") {
            return None;
        }
        Self::from_reply(Source { job: job.into(), item: item.into(), sequence, hash, provider, layout }, None, 0, reply, maximum)
    }
}

pub(super) fn supported_provider(provider: &str) -> bool {
    matches!(provider, "text" | "document:segments-v1")
}

pub(super) fn source_changed(reply: &Value, hash: &str, provider: &str) -> bool {
    reply["sourceChanged"] == true ||
        reply["contentSourceHash"].as_str().is_some_and(|value| !value.eq_ignore_ascii_case(hash)) ||
        reply["contentProvider"].as_str().is_some_and(|value| value != provider)
}

#[derive(Clone, Copy)]
enum Step { First, Previous, Next }

#[derive(Clone)]
struct Find { text: slint::SharedString, match_case: bool, session: preview_find::Session }

enum Operation {
    Move { offset: u64, step: Step, layout: Option<FindLayout> },
    Find { input: Find, backward: bool },
}

pub(super) struct Work {
    id: usize,
    source: Source,
    operation: Operation,
    cancel: Arc<AtomicBool>,
}

pub(super) struct MainWork {
    revision: String,
    frame: Segment,
    task: Option<Arc<TaskView>>,
    main: slint::Weak<SearchWindow>,
}

impl MainWork {
    pub(super) fn execute(self, peer: &mut Peer) {
        let cancel = AtomicBool::new(false);
        let Some(offset) = self.frame.next_offset() else { return };
        let result = Work::read_page(&self.frame.source, offset, Step::Next,
            self.frame.find_layout.as_ref(), peer, &cancel);
        super::post(&self.main, move |ui| {
            if ui.get_page_revision() != self.revision.as_str() ||
                ui.get_selected() != self.frame.source.item.as_str() || ui.get_preview_text() != self.frame.text { return; }
            match result {
                Read::Page(frame, _) => {
                    let text = frame.text.clone();
                    publish(self.revision, Some(frame), self.task);
                    ui.set_preview_text(text);
                    ui.invoke_select_preview_text(0, 0);
                    ui.set_preview_note("已读取下一段原文。".into());
                }
                Read::Changed => {
                    publish(self.revision, None, None);
                    ui.set_preview_restart_required(true);
                    ui.set_preview_note("来源或文字排布已变化，请重新读取。".into());
                }
                Read::End(partial) => { ui.set_preview_can_continue(false); ui.set_preview_note(
                    if partial { "已到可读取范围边界。" } else { "已到原文末尾。" }.into()); }
                Read::Error(message) => ui.set_preview_note(message.into()),
                _ => {}
            }
        });
    }
}

enum Read {
    Page(Segment, Step), Found(Segment, String, Find), NotFound(String, Find),
    End(bool), Changed, Error(String), Cancelled,
}

impl Work {
    pub(super) fn execute(mut self, peer: &mut Peer) {
        let outcome = match &mut self.operation {
            Operation::Move { offset, step, layout } => Self::read_page(&self.source, *offset, *step, layout.as_ref(), peer, &self.cancel),
            Operation::Find { input, backward } => Self::search(&self.source, input, *backward, peer, &self.cancel),
        };
        let outcome = if self.cancel.load(Ordering::Acquire) { Read::Cancelled } else { outcome };
        self.post(outcome);
    }

    fn read_page(source: &Source, offset: u64, step: Step, layout: Option<&FindLayout>, peer: &mut Peer, cancel: &AtomicBool) -> Read {
        let request = Self::page_request(source, offset, layout);
        match peer.read_selected_hit("preview", request, cancel) {
            Ok(reply) if reply["sourceChanged"] == true || reply["contentIdentityChanged"] == true ||
                reply["contentLayoutChanged"] == true || reply["layoutChanged"] == true => Read::Changed,
            Ok(reply) if reply["partialReadBoundary"] == true => Read::End(true),
            Ok(reply) if reply["contentStatus"] == "Available" && layout.is_some_and(|layout| reply["layoutCoverage"] != layout.coverage) => Read::Changed,
            Ok(reply) => match Segment::from_reply(source.clone(), layout.cloned(), offset, &reply, CHARACTERS) {
                Some(segment) if segment.length == 0 => Read::End(false),
                Some(segment) => Read::Page(segment, step),
                None => Read::Error(reply["reason"].as_str().filter(|reason| !reason.is_empty()).unwrap_or(UNAVAILABLE).into()),
            },
            Err(error) => Read::Error(error.to_string()),
        }
    }

    fn page_request(source: &Source, offset: u64, layout: Option<&FindLayout>) -> Value {
        let mut request = json!({
            "jobId":source.job, "itemId":source.item, "sequence":source.sequence,
            "offset":offset, "characters":CHARACTERS,
            "expectedSourceHash":source.hash, "expectedProvider":source.provider,
        });
        if let Some(layout) = layout {
            if layout.current.is_some() {request["currentRules"]=json!(true);}
            if let Some(rule) = &layout.rule { request["layoutRuleId"] = json!(rule); }
            else { request["findLayout"] = json!(true); }
            request["expectedLayoutHash"] = json!(layout.hash);
        } else {
            request["bindContentIdentity"] = json!(true);
            request["expectedContentLayoutHash"] = json!(source.layout);
        }
        request
    }

    fn search(source: &Source, input: &mut Find, backward: bool, peer: &mut Peer, cancel: &AtomicBool) -> Read {
        let query = preview_find::Query { job: &source.job, item: &source.item, sequence: source.sequence,
            text: &input.text, backward, match_case: input.match_case, current_source: false };
        match input.session.find_bound(query, &source.hash, &source.provider,
            |command, request| peer.read_preview_find(command, request, cancel)) {
            Ok(preview_find::Reply::Found { text, start, end, status, frame }) => {
                Read::Found(Segment::found(source.clone(), text.into(), (start, end), frame), status, input.clone())
            }
            Ok(preview_find::Reply::Status(message)) => Read::NotFound(message, input.clone()),
            Ok(preview_find::Reply::Changed(_)) => Read::Changed,
            Err(error) => Read::Error(error.to_string()),
        }
    }

    pub(super) fn reject(self) {
        self.post(Read::Error("当前暂停独立文字读取，已保留原文字。".into()));
    }

    fn post(self, outcome: Read) {
        let _ = slint::invoke_from_event_loop(move || WINDOWS.with_borrow_mut(|windows| windows.complete(self, outcome)));
    }
}

struct Entry {
    id: usize,
    view: DetachedPreviewWindow,
    item: slint::SharedString,
    revision: slint::SharedString,
    frame: Option<Segment>,
    task: Option<Arc<TaskView>>,
    find: Option<Find>,
    previous: Vec<u64>,
    pending: Option<Arc<AtomicBool>>,
    last_follow: Option<(String, Segment)>,
    opening: bool,
    closing: bool,
    mark_cache: Option<(MarkRequest, Marks)>,
}

#[derive(PartialEq)]
struct MarkRequest { revision: i32, query: slint::SharedString, case: bool, rules: bool }

impl Entry {
    fn can_transfer(&self) -> bool {
        self.view.get_following() && !self.opening && !self.closing && !self.view.get_suspended() &&
            !self.view.get_returning() && self.view.window().is_visible()
    }

    fn set_following(&mut self, following: bool) {
        self.last_follow = None;
        self.view.set_following(following);
    }

    fn show_frame(&self) {
        self.view.set_can_read_previous(self.frame.as_ref().is_some_and(|frame| frame.offset > 0));
        self.view.set_can_read_next(self.frame.as_ref().is_some_and(|frame| frame.more));
        if let Some(frame) = &self.frame {
            self.view.set_document_text(frame.text.clone());
            self.view.set_range_text(if frame.length == 0 { "当前文字段为空。".into() }
                else { format!("当前文字段：字符 {}–{}。", frame.offset + 1, frame.offset + frame.length).into() });
            if !self.opening { self.reset_after_layout(); }
        }
    }

    fn reset_after_layout(&self) {
        let weak = self.view.as_weak();
        let revision = self.view.get_frame_revision().wrapping_add(1);
        self.view.set_frame_revision(revision);
        let (start, end) = self.frame.as_ref().map_or((0, 0), |frame| frame.selection);
        // A newly sized or wrapped text area can adjust the scroll after binding the text.
        Timer::single_shot(Duration::from_millis(16), move || {
            if let Some(view) = weak.upgrade().filter(|view| view.get_frame_revision() == revision && view.window().is_visible()) {
                view.invoke_show_segment_selection(start, end);
            }
        });
    }

    fn draw_marks(&mut self) {
        let view = &self.view;
        let (Some(frame), true) = (&self.frame, view.window().is_visible() && !self.closing) else { return };
        let style = view.get_preview_text_style();
        let request = MarkRequest { revision: view.get_frame_revision(),
            query: if style.find_marks { view.get_mark_query() } else { slint::SharedString::default() },
            case: view.get_mark_case(), rules: style.rule_marks };
        if self.mark_cache.as_ref().is_none_or(|(previous, _)| previous != &request) {
            let marks = Marks::new(&frame.text, frame.offset,
                if request.rules { &frame.rule_ranges } else { &[] }, &request.query, request.case);
            self.mark_cache = Some((request, marks));
        }
        let Some((_, marks)) = &self.mark_cache else { return };
        let paths = if marks.has_marks() {
            DocumentLayout::read(view.window()).map(|layout| layout.draw(&frame.text, marks, [
                view.get_text_view_x(), view.get_text_view_y(), view.get_text_view_width(), view.get_text_view_height(),
            ])).unwrap_or_default()
        } else { crate::PreviewMarkPaths::default() };
        if view.get_text_marks() != paths { view.set_text_marks(paths); }
    }

    fn submit(&mut self, operation: Operation, send: &SyncSender<Command>, status: &str) {
        let Some(frame) = &self.frame else { return };
        let cancel = Arc::new(AtomicBool::new(false));
        let work = Work { id: self.id, source: frame.source.clone(), operation, cancel: cancel.clone() };
        if send.try_send(Command::DetachedText(work)).is_err() {
            self.view.set_status("文字读取无法提交，已保留上次文字。".into());
            return;
        }
        self.pending = Some(cancel);
        self.view.set_reading(true);
        self.view.set_status(status.into());
    }
}

#[derive(Default)]
struct Windows {
    projection: Option<segment_marks::Projection>,
    main: slint::Weak<SearchWindow>,
    sender: Option<SyncSender<Command>>,
    published: Option<(String, Segment, Option<Arc<TaskView>>)>,
    // Geometry belongs to the published text, even while the match tab covers it.
    behind_match: Option<TaskText>,
    entries: Vec<Entry>,
    next_id: usize,
}

thread_local! {
    static WINDOWS: RefCell<Windows> = RefCell::new(Windows::default());
    static REFRESH_QUEUED: Cell<bool> = const { Cell::new(false) };
}

impl Windows {
    fn target(&self, main: &SearchWindow) -> Option<(String, Segment, Option<Arc<TaskView>>)> {
        let (revision, published, task) = self.published.as_ref()?;
        if main.get_page_revision() != revision.as_str() || main.get_selected() != published.source.item.as_str() ||
            main.get_preview_text() != published.text { return None; }
        let mut frame = published.clone();
        let selection = (main.get_preview_text_anchor(), main.get_preview_text_cursor());
        if restore::valid_selection(&frame.text, selection) { frame.selection = selection; }
        Some((revision.clone(), frame, task.as_ref().map(|view| view.at_list(main))))
    }

    fn refresh(&mut self) {
        let Some(main) = self.main.upgrade() else { return };
        if !self.entries.iter().any(|entry| entry.view.get_following()) { return; }
        let target = main.get_can_detach_preview().then(|| self.target(&main)).flatten();
        for entry in &mut self.entries {
            if !entry.view.get_following() || entry.opening || entry.closing || entry.view.get_suspended() ||
                entry.view.get_returning() { continue; }
            let Some((revision, frame, task)) = &target else {
                entry.last_follow = None;
                if entry.pending.is_none() { entry.view.set_status(WAITING.into()); }
                continue;
            };
            if let Some((last_revision, last_frame)) = &entry.last_follow {
                if last_revision == revision && last_frame == frame {
                    if entry.pending.is_none() && entry.frame.as_ref() == Some(frame) {
                        entry.task.clone_from(task);
                        entry.view.set_return_enabled(entry.task.is_some());
                    }
                    continue;
                }
            }
            if let Some(cancel) = &entry.pending {
                cancel.store(true, Ordering::Release);
                entry.view.set_status("切换前正在结束旧读取，请稍候…".into());
                continue;
            }
            entry.item = frame.source.item.as_str().into();
            entry.revision = revision.as_str().into();
            entry.task.clone_from(task);
            entry.view.set_return_enabled(entry.task.is_some());
            entry.last_follow = Some((revision.clone(), frame.clone()));
            if entry.frame.as_ref() != Some(frame) || entry.view.get_stale() {
                entry.frame = Some(frame.clone());
                entry.find = None;
                entry.previous.clear();
                entry.view.set_stale(false);
                entry.view.set_can_find(true);
                entry.view.set_document_note("".into());
                entry.view.set_document_title(main.get_preview_title());
                entry.view.set_document_display_path(main.get_preview_display_path());
                entry.show_frame();
            }
            entry.view.set_status(FOLLOWING.into());
        }
    }

    fn follow(&mut self, id: usize, following: bool) {
        let Some(entry) = self.entries.iter_mut().find(|entry| entry.id == id && !entry.closing &&
            !entry.view.get_returning() && !entry.view.get_suspended()) else { return };
        entry.set_following(following);
        if !following && entry.pending.is_none() {
            entry.view.set_status(if entry.view.get_stale() { CHANGED } else { INITIAL }.into());
        }
        request_refresh();
    }

    fn open(&mut self, main: &SearchWindow, sender: &SyncSender<Command>) -> Result<()> {
        let item = main.get_selected();
        let revision = main.get_page_revision();
        let target = self.target(main);
        let (frame, task) = target.as_ref().map_or((None, None), |(_, frame, task)| (Some(frame), task.clone()));
        if let Some(entry) = self.entries.iter_mut().find(|entry| !entry.closing && !entry.view.get_stale() &&
            !(entry.opening && entry.view.get_following()) && match (&entry.frame, frame) {
                (Some(open), Some(shown)) => open.source == shown.source,
                (None, None) => entry.item == item && entry.revision == revision && entry.view.get_document_text() == main.get_preview_text(),
                _ => false,
            }) {
            if !entry.view.get_returning() {
                entry.task = task;
                entry.view.set_return_enabled(entry.task.is_some());
            }
            if entry.opening { return Ok(()); }
            return desktop_shell::show_modeless_owned_window(main.window(), entry.view.window());
        }
        super::require(detached_visual::text_slot_available(self.window_count()), "最多同时打开 4 个独立查看窗口，请先关闭一个。")?;
        self.open_window(main, sender, target, None)
    }

    fn window_count(&self) -> usize {
        self.entries.iter().filter(|entry| !(entry.opening && entry.view.get_following())).count()
    }

    fn open_window(&mut self, main: &SearchWindow, sender: &SyncSender<Command>,
        target: Option<TextTarget>, transfer: Option<Transfer>) -> Result<()> {
        let item = main.get_selected();
        let revision = main.get_page_revision();
        let (frame, task) = target.map_or((None, None), |(_, frame, task)| (Some(frame), task));
        let view = if transfer.is_some() {
            desktop_shell::new_inactive_window(DetachedPreviewWindow::new)?
        } else {
            DetachedPreviewWindow::new()?
        };
        desktop_shell::track_window_icons(view.window());
        view.set_ui_font(main.get_ui_font());
        view.set_dark(main.get_dark());
        view.set_preview_text_style(main.get_preview_text_style());
        view.set_document_title(main.get_preview_title());
        view.set_document_display_path(main.get_preview_display_path());
        if frame.is_none() { view.set_document_note(main.get_preview_note()); }
        view.set_document_text(main.get_preview_text());
        view.set_can_find(frame.is_some());
        view.set_return_enabled(task.is_some());
        view.set_following(transfer.is_some());
        view.set_status(if transfer.is_some() { FOLLOWING } else { INITIAL }.into());
        let id = self.next_id;
        self.next_id += 1;
        let send = sender.clone();
        view.on_read_segment(move |direction| {
            let step = match direction { -1 => Step::Previous, 0 => Step::First, 1 => Step::Next, _ => return };
            WINDOWS.with_borrow_mut(|windows| windows.start(id, step, &send));
        });
        let send = sender.clone();
        view.on_find_in_file(move |text, match_case, backward| {
            WINDOWS.with_borrow_mut(|windows| windows.find(id, text, match_case, backward, &send));
        });
        let pending_draw = Cell::new(false);
        let pending_draw = Rc::new(pending_draw);
        view.on_text_view_changed(move || {
            if pending_draw.replace(true) { return; }
            let pending_draw = pending_draw.clone();
            Timer::single_shot(Duration::from_millis(16), move || {
                pending_draw.set(false);
                WINDOWS.with_borrow_mut(|windows| {
                    if let Some(entry) = windows.entries.iter_mut().find(|entry| entry.id == id) { entry.draw_marks(); }
                });
            });
        });
        let wrap_generation = Rc::new(Cell::new(0u32));
        let weak = view.as_weak();
        view.on_toggle_text_wrap(move |wrap| {
            let Some(view) = weak.upgrade().filter(|view| view.get_wrap_lines() != wrap) else { return };
            let top = DocumentLayout::read(view.window()).map(|layout| layout.offset(0., 1. - view.get_text_view_y()));
            let selection = (view.get_text_anchor(), view.get_text_cursor());
            let revision = view.get_frame_revision();
            let generation = wrap_generation.get().wrapping_add(1);
            wrap_generation.set(generation);
            view.set_wrap_lines(wrap);
            let (weak, wrap_generation) = (weak.clone(), wrap_generation.clone());
            Timer::single_shot(Duration::from_millis(16), move || {
                let Some(view) = weak.upgrade().filter(|view| view.window().is_visible() &&
                    view.get_frame_revision() == revision && wrap_generation.get() == generation &&
                    (view.get_text_anchor(), view.get_text_cursor()) == selection) else { return };
                if let Some((layout, offset)) = DocumentLayout::read(view.window()).zip(top) {
                    view.invoke_restore_text_row(layout.row_top(offset));
                }
            });
        });
        let owner = main.as_weak();
        view.on_update_text_marks(move |rule, find| {
            if let Some(owner) = owner.upgrade() { owner.invoke_update_preview_marks(rule, find); }
        });
        view.on_limit_find_input(|text| preview_find::limit_input(&text).into());
        let weak = view.as_weak();
        view.on_seed_find(move |anchor, cursor, fallback| {
            let Some(view) = weak.upgrade() else { return fallback };
            let text = view.get_document_text();
            let (start, end) = (anchor.min(cursor) as usize, anchor.max(cursor) as usize);
            let Some(selected) = text.get(start..end).filter(|text| !text.is_empty()) else { return fallback };
            if preview_find::limit_input(selected) != selected {
                view.set_status("所选文字超过 4096 个字符，已保留原查找文字；请缩短选区后重试。".into());
                fallback
            } else { selected.into() }
        });
        view.on_cancel_read(move || WINDOWS.with_borrow(|windows| {
            if let Some(cancel) = windows.entries.iter().find(|entry| entry.id == id && !entry.view.get_return_committing())
                .and_then(|entry| entry.pending.as_ref()) {
                cancel.store(true, Ordering::Release);
            }
        }));
        let owner = main.as_weak();
        let send = sender.clone();
        view.on_return_to_main(move || {
            if let Some(owner) = owner.upgrade() { restore::start(id, &owner, &send); }
        });
        view.on_change_follow(move |enabled| WINDOWS.with_borrow_mut(|windows| windows.follow(id, enabled)));
        view.window().on_close_requested(move || {
            WINDOWS.with_borrow_mut(|windows| windows.close(id));
            CloseRequestResponse::KeepWindowShown
        });
        let entry = Entry { id, view, item, revision, frame, task, find: None, previous: Vec::new(), pending: None, last_follow: None,
            opening: true, closing: false, mark_cache: None };
        entry.show_frame();
        let view = entry.view.as_weak();
        let main = main.as_weak();
        self.entries.push(entry);
        let opening = slint::spawn_local(async move {
            let (Some(main), Some(view)) = (main.upgrade(), view.upgrade()) else { return };
            let native = view.window().winit_window().await;
            let opened = WINDOWS.with_borrow_mut(|windows| {
                let Some(index) = windows.entries.iter().position(|entry| entry.id == id) else { return Outcome::Superseded };
                if transfer.is_some() {
                    let current = windows.target(&main).filter(|(revision, frame, _)| {
                        detached_transfer::can_transfer(&main) && main.get_can_detach_preview() &&
                            windows.entries[index].revision.as_str() == revision &&
                            windows.entries[index].frame.as_ref() == Some(frame)
                    });
                    let Some((revision, frame, task)) = current else {
                        windows.entries.remove(index);
                        return Outcome::Superseded;
                    };
                    let entry = &mut windows.entries[index];
                    entry.last_follow = Some((revision, frame));
                    entry.task = task;
                    view.set_return_enabled(entry.task.is_some());
                }
                let opened = (|| -> Result<()> {
                    native?.set_skip_taskbar(true);
                    super::require(!main.get_exit_preparing() && !main.get_exit_pending(), "软件正在准备退出。")?;
                    match &transfer {
                        Some(transfer) => transfer.show(&main, view.window()),
                        None => desktop_shell::show_modeless_owned_window(main.window(), view.window()),
                    }
                })();
                if let Err(error) = opened {
                    let _ = view.hide();
                    windows.entries.remove(index);
                    if transfer.is_none() { main.set_status(error.to_string().into()); }
                    else { eprintln!("独立文字窗口交接失败：{error}"); }
                    Outcome::Failed
                } else {
                    let entry = &mut windows.entries[index];
                    entry.opening = false;
                    entry.reset_after_layout();
                    Outcome::Opened
                }
            });
            if let Some(transfer) = transfer { transfer.finish(opened); }
        });
        if let Err(error) = opening {
            self.entries.retain(|entry| entry.id != id);
            return Err(error.into());
        }
        Ok(())
    }

    fn start(&mut self, id: usize, step: Step, send: &SyncSender<Command>) {
        let Some(entry) = self.entries.iter_mut().find(|entry| entry.id == id && !entry.closing && !entry.opening) else { return };
        if entry.pending.is_some() || entry.view.get_stale() || entry.view.get_suspended() { return; }
        let Some(frame) = &entry.frame else { return };
        let offset = match step {
            Step::First if frame.offset > 0 => 0,
            Step::Previous if frame.offset > 0 => if frame.find_layout.is_some() {
                frame.offset.saturating_sub(CHARACTERS)
            } else { entry.previous.last().copied().unwrap_or(0) },
            Step::Next if frame.more => frame.offset + frame.length,
            _ => return,
        };
        entry.submit(Operation::Move { offset, step, layout: frame.find_layout.clone() }, send, "正在读取…");
    }

    fn find(&mut self, id: usize, text: slint::SharedString, match_case: bool, backward: bool, send: &SyncSender<Command>) {
        let Some(entry) = self.entries.iter_mut().find(|entry| entry.id == id && !entry.closing && !entry.opening) else { return };
        if entry.pending.is_some() || entry.view.get_stale() || entry.view.get_suspended() || text.is_empty() { return; }
        let input = entry.find.as_ref().filter(|input| input.text == text && input.match_case == match_case).cloned()
            .unwrap_or_else(|| Find { text, match_case, session: preview_find::Session::default() });
        entry.submit(Operation::Find { input, backward }, send, "正在查找…");
    }

    fn complete(&mut self, work: Work, outcome: Read) {
        let Some(index) = self.entries.iter().position(|entry| entry.id == work.id) else { return };
        let entry = &mut self.entries[index];
        if !entry.pending.as_ref().is_some_and(|cancel| Arc::ptr_eq(cancel, &work.cancel)) { return; }
        let Some(cancel) = entry.pending.take() else { return };
        if entry.closing {
            let _ = entry.view.hide();
            self.entries.remove(index);
            return;
        }
        entry.view.set_reading(false);
        let outcome = if cancel.load(Ordering::Acquire) { Read::Cancelled } else { outcome };
        match outcome {
            Read::Page(frame, step) => {
                match step {
                    Step::First => entry.previous.clear(),
                    Step::Previous => { entry.previous.pop(); }
                    Step::Next => if let Some(old) = &entry.frame { entry.previous.push(old.offset); },
                }
                let partial = frame.find_layout.as_ref().is_some_and(|layout| layout.coverage == "Partial");
                entry.frame = Some(frame);
                entry.show_frame();
                entry.view.set_status(if partial { "显示本次已读取内容中的文字段，其余内容未确认。" }
                    else { "已读取当前文字段。" }.into());
            }
            Read::Found(frame, status, input) => {
                entry.find = Some(input);
                entry.previous.clear();
                entry.frame = Some(frame);
                entry.show_frame();
                entry.view.set_status(status.into());
            }
            Read::NotFound(status, input) => {
                entry.find = Some(input);
                entry.view.set_status(status.into());
            }
            Read::End(partial) => {
                if let Some(frame) = &mut entry.frame { frame.more = false; }
                entry.view.set_can_read_next(false);
                entry.view.set_status(if partial { "已到本次可读取内容的末尾；其余内容未确认。" } else { "已到内容末尾。" }.into());
            }
            Read::Changed => { entry.view.set_stale(true); entry.view.set_status(CHANGED.into()); }
            Read::Error(message) => entry.view.set_status(message.into()),
            Read::Cancelled => entry.view.set_status("操作已取消，保留上次文字。".into()),
        }
        if entry.view.get_following() { request_refresh(); }
    }

    fn close(&mut self, id: usize) {
        let Some(index) = self.entries.iter().position(|entry| entry.id == id) else { return };
        let entry = &mut self.entries[index];
        if let Some(cancel) = &entry.pending {
            entry.closing = true;
            entry.view.set_suspended(true);
            entry.view.set_status("正在结束文字读取，请稍候…".into());
            if !entry.view.get_return_committing() { cancel.store(true, Ordering::Release); }
        } else {
            let _ = entry.view.hide();
            self.entries.remove(index);
        }
    }
}

type TextTarget = (String, Segment, Option<Arc<TaskView>>);

pub(super) fn count() -> usize { WINDOWS.with_borrow(Windows::window_count) }

pub(super) fn following_source() -> Option<detached_transfer::Source> {
    WINDOWS.with_borrow(|windows| windows.entries.iter().filter(|entry| entry.can_transfer()).find_map(|entry| {
        if let Some(cancel) = &entry.pending {
            cancel.store(true, Ordering::Release);
            entry.view.set_status("切换前正在结束旧读取，请稍候…".into());
            return None;
        }
        Some(detached_transfer::Source::Text(entry.id))
    }))
}

pub(super) fn transfer_handle(id: usize) -> Option<isize> {
    WINDOWS.with_borrow(|windows| windows.entries.iter()
        .find(|entry| entry.id == id && entry.can_transfer() && entry.pending.is_none())
        .and_then(|entry| desktop_shell::owned_dialog_handle(entry.view.window()).ok()))
}

pub(super) fn close_transferred(id: usize) {
    WINDOWS.with_borrow_mut(|windows| windows.close(id));
}

pub(super) fn transfer_failed(id: usize) {
    WINDOWS.with_borrow(|windows| {
        if let Some(entry) = windows.entries.iter().find(|entry| entry.id == id && entry.can_transfer() && entry.pending.is_none()) {
            entry.view.set_status("页面切换未完成，当前独立文字已保留。".into());
        }
    });
}

pub(super) fn transfer_from_visual() {
    let target = WINDOWS.with_borrow(|windows| {
        let main = windows.main.upgrade()
            .filter(|main| detached_transfer::can_transfer(main) && main.get_can_detach_preview())?;
        Some((windows.target(&main)?, main, windows.sender.clone()?))
    });
    let Some((target, main, sender)) = target else { return };
    let Some(source) = detached_visual::following_source() else { return };
    if WINDOWS.with_borrow_mut(|windows| windows.open_window(&main, &sender, Some(target), Some(Transfer::new(source)))).is_err() {
        source.report_failure();
    }
}

fn request_refresh() {
    segment_marks::queue();
    detached_transfer::request();
    if WINDOWS.with(|windows| windows.try_borrow().is_ok_and(|windows|
        !windows.entries.iter().any(|entry| entry.view.get_following()))) { return; }
    if REFRESH_QUEUED.with(|queued| queued.replace(true)) { return; }
    if slint::invoke_from_event_loop(|| {
        REFRESH_QUEUED.set(false);
        WINDOWS.with_borrow_mut(Windows::refresh);
    }).is_err() {
        REFRESH_QUEUED.set(false);
    }
}

pub(super) fn alternative_target(ui:&SearchWindow) -> Option<(crate::selected_context::Anchor,String,String)> {
    WINDOWS.with_borrow(|w| {
        let (revision,frame,_)=w.published.as_ref()?;
        if revision!=ui.get_page_revision().as_str() || frame.source.item!=ui.get_selected().as_str() ||
            frame.text!=ui.get_preview_text() {return None;}
        let layout=frame.find_layout.as_ref()?;
        let anchor=layout.anchor?;
        let (start,end)=pair_range(frame)?;
        let (a,b)=(ui.get_preview_text_anchor(),ui.get_preview_text_cursor());
        if (a.min(b),a.max(b))!=(start,end) {return None;}
        Some((anchor,layout.hash.clone(),layout.coverage.clone()))
    })
}

fn pair_range(frame:&Segment)->Option<(i32,i32)> {
    let (offset,length)=frame.find_layout.as_ref()?.anchor?.selected();
    let from=offset.checked_sub(frame.offset)?;
    let byte=|n|crate::preview_basis::utf8_offset(&frame.text,n).and_then(|i|i32::try_from(i).ok());
    Some((byte(from)?,byte(from.checked_add(length)?)?))
}

fn show_pair(ui:&SearchWindow,pair:Option<crate::selected_context::Pair>,displayed:bool) {
    let Some((first,second))=pair else {return};
    let Some((start,end))=WINDOWS.with_borrow(|w|pair_range(&w.published.as_ref()?.1)) else {return};
    ui.set_preview_pair_start(start);
    ui.set_preview_pair_end(end);
    ui.set_preview_display_active(displayed);
    ui.set_preview_original_hit(first.into());
    ui.set_preview_display_hit(second.into());
}

pub(super) fn publish(revision: String, frame: Option<Segment>, task: Option<Arc<TaskView>>) {
    WINDOWS.with_borrow(|windows| if let Some(main) = windows.main.upgrade() {
        main.set_preview_original_hit("".into());
        main.set_preview_display_hit("".into());
        main.set_preview_can_continue(frame.as_ref().is_some_and(|frame| frame.more));
        main.set_preview_restart_required(false);
    });
    WINDOWS.with_borrow_mut(|windows| {
        windows.behind_match=None;
        windows.published = frame.map(|frame| (revision, frame, task));
    });
    request_refresh();
}

pub(super) fn publish_current(ui:&SearchWindow,revision:String,job:String,item:String,sequence:u64,
    rule:Option<String>,view:crate::current_rules::View,task:Option<Arc<TaskView>>) {
    let length=view.text.encode_utf16().count() as u64;
    let anchor=view.mark.anchor;
    let frame=Segment{
        source:Source{job,item,sequence,hash:view.hash,provider:view.provider,layout:view.layout.clone()},
        offset:view.offset,length,text:view.text.into(),more:view.more,selection:view.selection,
        find_layout:Some(FindLayout{current:Some(view.mark),hash:view.layout,coverage:view.coverage,rule:Some(rule),anchor}),
        rule_ranges:view.ranges,
    };
    ui.set_preview_text(frame.text.clone());
    ui.set_preview_note(view.label.into());
    ui.set_preview_current_note(view.note.into());
    ui.set_preview_find_source(true);
    ui.set_preview_current_action(if anchor.is_some(){""}else{"重新查找"}.into());
    ui.set_preview_current_enabled(true);
    ui.set_preview_hit_source(anchor.is_some());
    ui.set_editor_hit(crate::EditorHit::default());
    ui.invoke_restore_task_preview(2,0);
    ui.invoke_select_preview_text(view.selection.0,view.selection.1);
    publish(revision,Some(frame),task);
    show_pair(ui,view.pair,anchor.is_some_and(|a|a.displayed));
}

pub(super) fn publish_hit(revision: String, text: slint::SharedString, hit: HitFrame) {
    let task = WINDOWS.with_borrow(|windows| windows.published.as_ref()
        .filter(|(shown, frame, _)| shown == &revision && frame.source.item == hit.item &&
            frame.source.job == hit.job && frame.source.sequence == hit.sequence)
        .and_then(|(_, _, task)| task.clone()));
    let length = text.encode_utf16().count() as u64;
    let frame = Segment {
        source: Source { job: hit.job, item: hit.item, sequence: hit.sequence,
            hash: hit.hash, provider: hit.provider, layout: hit.layout.clone() },
        offset: hit.offset, text, length, more: hit.more,
        find_layout: Some(FindLayout { current:None, hash: hit.layout, coverage: hit.coverage, rule: Some(hit.rule), anchor: Some(hit.anchor) }),
        selection: (0, 0), rule_ranges: hit.ranges,
    };
    publish(revision, Some(frame), task);
    let main=WINDOWS.with_borrow(|w|w.main.upgrade());
    if let Some(ui)=main {show_pair(&ui,hit.pair,hit.anchor.displayed);}
}

pub(super) fn publish_find(revision: &str, item: &str, text: slint::SharedString,
    selection: (i32, i32), found: preview_find::FindFrame) {
    WINDOWS.with_borrow_mut(|windows| {
        let Some((shown_revision, frame, _)) = &mut windows.published else { return };
        if shown_revision != revision || frame.source.item != item { return; }
        windows.behind_match=None;
        if frame.source.hash.eq_ignore_ascii_case(&found.hash) && frame.source.provider == found.provider {
            let same_layout = frame.source.layout == found.layout &&
                frame.find_layout.as_ref().is_some_and(|layout| layout.hash == found.layout);
            let mut next = Segment::found(frame.source.clone(), text, selection, found);
            if same_layout {
                next.rule_ranges = frame.rule_ranges.clone();
            }
            *frame = next;
        } else {
            windows.published = None;
        }
    });
    WINDOWS.with_borrow(|windows| if let Some(main) = windows.main.upgrade() {
        main.set_preview_original_hit("".into());
        main.set_preview_display_hit("".into());
        main.set_preview_can_continue(windows.published.as_ref().is_some_and(|(_, frame, _)| frame.more));
        main.set_preview_restart_required(false);
    });
    request_refresh();
}

pub(super) fn update_task_view(revision: &str, item: &str, task: Arc<TaskView>) {
    WINDOWS.with_borrow_mut(|windows| {
        if let Some((shown_revision, frame, stored)) = &mut windows.published {
            if shown_revision == revision && frame.source.item == item { *stored = Some(task); }
        }
    });
    request_refresh();
}

pub(super) fn suspend(suspended: bool) {
    WINDOWS.with_borrow(|windows| for entry in &windows.entries {
        entry.view.set_suspended(suspended || entry.closing);
        if suspended && !entry.view.get_return_committing() {
            if let Some(cancel) = &entry.pending { cancel.store(true, Ordering::Release); }
        }
    });
    if !suspended { request_refresh(); }
}

pub(super) fn wire(main: &SearchWindow, sender: &SyncSender<Command>) {
    WINDOWS.with_borrow_mut(|windows| {
        windows.main = main.as_weak();
        windows.sender = Some(sender.clone());
    });
    main.on_detached_text_context_changed(request_refresh);
    main.on_refresh_segment_marks(segment_marks::queue);
    main.on_navigate_segment_mark(segment_marks::select);
    {
        let weak = main.as_weak();
        let sender = sender.clone();
        main.on_continue_preview_text(move || {
            let Some(ui) = weak.upgrade().filter(|ui| !ui.get_busy()) else { return };
            if ui.get_preview_restart_required() {
                let item = ui.get_selected();
                if ui.get_results().iter().any(|row| row.key == item && row.checked) {
                    ui.invoke_preview(item);
                } else { ui.invoke_open_selected_file(item); }
                return;
            }
            if !ui.get_preview_can_continue() { return; }
            let target = WINDOWS.with_borrow(|windows| windows.target(&ui));
            if let Some((revision, frame, task)) = target.filter(|(_, frame, _)| frame.more) {
                super::submit(&ui, &sender, Command::ContinuePreviewText(MainWork {
                    revision, frame, task, main: ui.as_weak(),
                }));
            } else { ui.set_preview_can_continue(false); }
        });
    }
    let weak = main.as_weak();
    let sender = sender.clone();
    main.on_detach_preview(move || {
        if let Some(main) = weak.upgrade().filter(|ui| ui.get_can_detach_preview()) {
            if let Err(error) = WINDOWS.with_borrow_mut(|windows| windows.open(&main, &sender)) {
                main.invoke_announce_status(error.to_string().into());
            }
        }
    });
    let weak = main.as_weak();
    main.on_preview_text_style_changed(move || {
        if let Some(main) = weak.upgrade() {
            WINDOWS.with_borrow(|windows| for entry in &windows.entries {
                entry.view.set_preview_text_style(main.get_preview_text_style());
            });
        }
    });
    main.on_hide_detached_preview(|| WINDOWS.with_borrow_mut(|windows| {
        for index in (0..windows.entries.len()).rev() {
            let entry = &windows.entries[index];
            let _ = entry.view.hide();
            let id = entry.id;
            windows.close(id);
        }
    }));
}

#[cfg(test)]
mod continuation_tests {
    use super::*;

    #[test]
    fn next_segment_uses_utf16_offset_and_rejects_changed_identity() {
        let hash = "a".repeat(64);
        let layout = "b".repeat(64);
        let source = Source { job: "job".into(), item: "item".into(), sequence: 1,
            hash: hash.clone(), provider: "text".into(), layout: layout.clone() };
        let first = json!({"offset":0,"text":"a😀","hasMore":true,"contentStatus":"Available",
            "sourceChanged":false,"contentSourceHash":hash,"contentProvider":"text","contentLayoutHash":layout});
        let frame = Segment::from_reply(source.clone(), None, 0, &first, 10).unwrap();
        assert_eq!(frame.next_offset(), Some(3));
        let mut next = first.clone();
        next["offset"] = json!(3); next["text"] = json!("end"); next["hasMore"] = json!(false);
        let last = Segment::from_reply(source.clone(), None, 3, &next, 10).unwrap();
        assert_eq!(last.next_offset(), None);
        next["contentLayoutHash"] = json!("c".repeat(64));
        assert!(Segment::from_reply(source, None, 3, &next, 10).is_none());
    }

    #[test]
    fn hit_continuation_keeps_the_selected_rule_and_layout() {
        let source = Source { job: "job".into(), item: "item".into(), sequence: 7,
            hash: "a".repeat(64), provider: "text".into(), layout: "b".repeat(64) };
        let scope = FindLayout { current:None, hash: "c".repeat(64), coverage: "Complete".into(),
            rule: Some(Some("rule-1".into())), anchor: Some(crate::selected_context::Anchor::single((32,1))) };
        let request = Work::page_request(&source, 32, Some(&scope));
        assert_eq!(request["layoutRuleId"], "rule-1");
        assert_eq!(request["expectedLayoutHash"], scope.hash);
        assert_eq!(request["expectedSourceHash"], source.hash);
        assert!(request.get("findLayout").is_none());
        let response = json!({"offset":32,"text":"tail","hasMore":false,"contentStatus":"Available",
            "sourceChanged":false,"layoutHash":scope.hash,"layoutCoverage":"Complete"});
        assert!(Segment::from_reply(source.clone(), Some(scope.clone()), 32, &response, 10).is_some());
        let mut changed = response;
        changed["layoutCoverage"] = json!("Partial");
        assert!(Segment::from_reply(source, Some(scope), 32, &changed, 10).is_none());
    }
}


#[test]
fn page_ranges_keep_only_matching_primary_and_alternative_locations() {
    let page = json!({"locations":[{"offset":1,"length":2,"ruleIds":["a"],
        "alternative":{"offset":6,"length":2,"ruleIds":["b"]}},
        {"offset":u64::MAX,"length":2,"ruleIds":["a"]}]});
    assert_eq!(&*page_ranges(&page,None), &[1..3,6..8]);
    assert_eq!(&*page_ranges(&page,Some("b")), &[6..8]);
    assert!(page_ranges(&page,Some("unknown")).is_empty());
}