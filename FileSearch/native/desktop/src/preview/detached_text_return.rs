use super::{Command, DetachedPreviewWindow, DocumentLayout, Entry, Peer, Read, Result, SearchWindow,
    Segment, Step, TaskView, WINDOWS, Work, desktop_shell};
use crate::{Policy, State, detached_task::{self, CurrentView, PreparedTask}, preview_basis};
use slint::{ComponentHandle, SharedString, Timer, Weak};
use std::{path::Path, sync::{Arc, atomic::{AtomicBool, Ordering}, mpsc::{SyncSender, sync_channel}}, time::Duration};

const UNCONFIRMED: &str = "未能确认同一文字位置，独立窗口已保留。";
const CANCELLED: &str = "收回已取消，独立文字已保留；跟随保持关闭。";
const KEPT: &str = "收回未完成，独立文字已保留；跟随保持关闭。";

#[derive(Clone)]
struct Position {
    selection: (i32, i32),
    top: usize,
    left: f32,
    vertical: f32,
    revision: i32,
    needle: SharedString,
    match_case: bool,
}

pub(super) fn valid_selection(text: &str, (anchor, cursor): (i32, i32)) -> bool {
    anchor >= 0 && cursor >= 0 && text.is_char_boundary(anchor as usize) && text.is_char_boundary(cursor as usize)
}

impl Position {
    fn capture(entry: &Entry, frame: &Segment) -> Option<Self> {
        let view = &entry.view;
        let selection = (view.get_text_anchor(), view.get_text_cursor());
        if !valid_selection(&frame.text, selection) { return None; }
        let left = -view.get_text_view_x();
        let vertical = -view.get_text_view_y();
        if !left.is_finite() || !vertical.is_finite() { return None; }
        let top = DocumentLayout::read(view.window())?.offset(0., vertical + 1.);
        frame.text.is_char_boundary(top).then(|| Self { selection, top, left: left.max(0.), vertical,
            revision: view.get_frame_revision(), needle: view.get_mark_query(), match_case: view.get_mark_case() })
    }

    fn matches(&self, view: &DetachedPreviewWindow) -> bool {
        view.get_frame_revision() == self.revision &&
            (view.get_text_anchor(), view.get_text_cursor()) == self.selection &&
            (view.get_text_view_x() + self.left).abs() <= 0.75 &&
            (view.get_text_view_y() + self.vertical).abs() <= 0.75 &&
            view.get_mark_query() == self.needle && view.get_mark_case() == self.match_case
    }
}

#[derive(Clone)]
pub(crate) struct ReturnWork {
    id: usize,
    main: Weak<SearchWindow>,
    current: CurrentView,
    source_position: crate::task_navigation::Position,
    preview_mode: i32,
    position: Position,
    task: Arc<TaskView>,
    frame: Segment,
    path: SharedString,
    title: SharedString,
    cancel: Arc<AtomicBool>,
}

pub(super) fn start(id: usize, main: &SearchWindow, sender: &SyncSender<Command>) {
    // Capturing the preview reads WINDOWS, so finish it before mutating the entry.
    let source_position = crate::task_navigation::Position::capture(main);
    WINDOWS.with_borrow_mut(|windows| {
        let Some(entry) = windows.entries.iter_mut().find(|entry| entry.id == id) else { return };
        if entry.opening || entry.closing || entry.pending.is_some() || entry.view.get_stale() || entry.view.get_suspended() { return; }
        if !main.get_ready() || main.get_busy() || main.get_scanning() || main.get_index_running() ||
            main.get_preview_finding() || main.get_owned_dialog_open() || main.get_exit_preparing() || main.get_exit_pending() {
            entry.view.set_status(UNCONFIRMED.into());
            return;
        }
        let Some((frame, task)) = entry.frame.as_ref().zip(entry.task.as_ref()) else { return };
        let Some(position) = Position::capture(entry, frame) else {
            entry.view.set_status(UNCONFIRMED.into());
            return;
        };
        let cancel = Arc::new(AtomicBool::new(false));
        let work = ReturnWork { id, main: main.as_weak(), current: CurrentView::capture(main),
            source_position,
            preview_mode: main.get_preview_mode(), position, task: task.clone(), frame: frame.clone(),
            path: entry.view.get_document_display_path(), title: entry.view.get_document_title(), cancel: cancel.clone() };
        if sender.try_send(Command::ReturnDetachedText(work)).is_err() {
            entry.view.set_status(UNCONFIRMED.into());
            return;
        }
        main.set_busy(true);
        if entry.view.get_following() { entry.set_following(false); }
        entry.pending = Some(cancel);
        entry.view.set_returning(true);
        entry.view.set_reading(true);
        entry.view.set_status("正在确认原任务和文字位置，取消后会保留独立窗口…".into());
    });
}

impl ReturnWork {
    pub(crate) fn execute(self, peer: &mut Peer, state: &mut State, root: &Path, policy: &Policy, weak: &Weak<SearchWindow>) {
        if let Err(error) = self.perform(peer, state, root, policy, weak) { self.finish_later(error.to_string()); }
    }

    pub(crate) fn reject(self) { self.finish_later(UNCONFIRMED.into()); }

    fn perform(&self, peer: &mut Peer, state: &mut State, root: &Path, policy: &Policy, weak: &Weak<SearchWindow>) -> Result<()> {
        crate::require(state.active.is_none() && !state.index.running() &&
            self.current.revision == state.page_revision.to_string(), UNCONFIRMED)?;
        let owner = self.owner()?;
        let dirty = !self.current.matches_frozen_form(state);
        if dirty {
            crate::require(self.owner()? == owner, UNCONFIRMED)?;
            if !desktop_shell::confirm_detached_return(owner)? {
                return Err(KEPT.into());
            }
            crate::require(self.owner()? == owner, UNCONFIRMED)?;
        }
        let source = &self.frame.source;
        let keep_draft = dirty && state.job.as_deref() == Some(source.job.as_str());
        let mut planned = self.task.prepare(&source.job, state, &self.current.form, self.source_position.clone(), keep_draft, peer, root, policy)?;
        let item = planned.item(&source.item, source.sequence, &self.path)?;
        crate::require(item.hash.as_deref().is_some_and(|hash| hash.eq_ignore_ascii_case(&source.hash)) &&
            item.provider.as_deref() == Some(&source.provider), UNCONFIRMED)?;
        let mut basis = preview_basis::Basis::new(&item.id, item.sequence, &item.basis,
            self.task.request(), item.provider.as_deref());
        basis.set_source(item.hash.clone(), item.provider.clone());
        let read = Work::read_page(source, self.frame.offset, Step::First, self.frame.find_layout.as_ref(), peer, &self.cancel);
        let mut frame = match read {
            Read::Page(fresh, _) if fresh.offset == self.frame.offset && fresh.find_layout == self.frame.find_layout &&
                fresh.text.starts_with(self.frame.text.as_str()) => fresh,
            _ => return Err(UNCONFIRMED.into()),
        };
        frame.selection = self.position.selection;
        basis.text = frame.text.to_string();
        let visual_kind = basis.visual_kind.map_or(0, |kind| kind as i32);
        let display = basis.display();
        let can_find = basis.can_find();
        planned.state.preview_basis = Some(basis);
        let PreparedTask { state: restored, transition, keep_window, render_form, render_page } = planned;
        let revision = restored.page_revision.to_string();
        let filter = restored.query.draft.clone();
        let mut work = self.clone();
        let (send, receive) = sync_channel(1);
        slint::invoke_from_event_loop(move || {
            let accepted = WINDOWS.with_borrow(|windows| work.ready(&windows.entries));
            let Some((main, child)) = accepted else { let _ = send.send(false); return; };
            if let Err(error)=crate::set_result_draft(&main,&filter) {
                main.set_status(format!("无法恢复结果筛选：{error}。原结果保留。").into());
                let _=send.send(false); return;
            }
            child.set_return_committing(true);
            if let Some(render) = render_form { render(main.clone_strong()); }
            main.set_stored_history_only(false);
            render_page(main.clone_strong());
            crate::render_preview_basis(&main, Some(display));
            main.set_selected(frame.source.item.as_str().into());
            main.set_preview_title(work.title.clone());
            main.set_preview_display_path(work.path.clone());
            main.set_preview_text(frame.text.clone());
            main.set_preview_note("原文读取结果".into());
            main.set_preview_find_source(can_find);
            main.set_preview_visual_kind(visual_kind);
            main.set_visual_source_confirmed(false);
            main.set_preview_visual_loading(false);
            main.set_preview_visual_page(0);
            main.set_preview_visual_total(0);
            main.invoke_show_returned_text(frame.selection.0, frame.selection.1);
            super::publish(revision.clone(), Some(frame.clone()), Some(work.task.clone()));
            work.current = CurrentView::capture(&main);
            let _ = send.send(true);
            Timer::single_shot(Duration::from_millis(32), move || work.show_find_and_place(frame, revision, keep_window));
        })?;
        crate::require(receive.recv()?, UNCONFIRMED)?;
        detached_task::commit(state, restored, transition, weak)
    }

    fn ready(&self, entries: &[Entry]) -> Option<(SearchWindow, DetachedPreviewWindow)> {
        let entry = entries.iter().find(|entry| entry.id == self.id)?;
        let main = self.main.upgrade()?;
        let view = &entry.view;
        (!entry.closing && view.window().is_visible() && view.get_returning() && !view.get_return_committing() &&
            !view.get_suspended() && entry.pending.as_ref().is_some_and(|cancel| Arc::ptr_eq(cancel, &self.cancel)) &&
            !self.cancel.load(Ordering::Acquire) && main.get_busy() && !main.get_scanning() && !main.get_index_running() &&
            !main.get_exit_preparing() && !main.get_exit_pending() && !main.get_owned_dialog_open() &&
            main.get_preview_mode() == self.preview_mode && CurrentView::capture(&main) == self.current &&
            self.position.matches(view)).then(|| (main, view.clone_strong()))
    }

    fn owner(&self) -> Result<isize> {
        let (send, receive) = sync_channel(1);
        let work = self.clone();
        slint::invoke_from_event_loop(move || {
            let ready = WINDOWS.with_borrow(|windows| work.ready(&windows.entries));
            let result = ready.ok_or(UNCONFIRMED.into())
                .and_then(|(_, child)| desktop_shell::owned_dialog_handle(child.window()));
            let _ = send.send(result.map_err(|error| error.to_string()));
        })?;
        receive.recv()?.map_err(Into::into)
    }

    fn show_find_and_place(self, frame: Segment, revision: String, keep_window: bool) {
        let Some(main) = self.main.upgrade().filter(|main| self.displayed(main, &frame, &revision)) else {
            self.finish(false, UNCONFIRMED.into());
            return;
        };
        if frame.find_layout.is_some() {
            // Changing the result first runs the ordinary invalidation of the old find bar.
            main.invoke_show_returned_find(self.position.needle.clone(), self.position.match_case);
        }
        Timer::single_shot(Duration::from_millis(16), move || self.place(frame, &revision, keep_window));
    }

    fn place(self, frame: Segment, revision: &str, keep_window: bool) {
        let Some(main) = self.main.upgrade().filter(|main| self.displayed(main, &frame, revision)) else {
            self.finish(false, UNCONFIRMED.into());
            return;
        };
        let Some(layout) = DocumentLayout::read_named(main.window(), "main-preview-document") else {
            self.finish(false, UNCONFIRMED.into());
            return;
        };
        let top = layout.row_top(self.position.top);
        let request = main.invoke_restore_returned_text_position(top, self.position.left);
        let revision = revision.to_owned();
        Timer::single_shot(Duration::from_millis(16), move || {
            let confirmed = self.main.upgrade().filter(|main| self.displayed(main, &frame, &revision))
                .is_some_and(|main| {
                    let visible = top + main.get_preview_text_view_y();
                    request == main.get_returned_text_position_done() &&
                        (main.get_preview_text_anchor(), main.get_preview_text_cursor()) == frame.selection &&
                        visible >= -1. && visible <= main.get_preview_text_view_height() + 1.
                });
            let message = if confirmed && !keep_window { "已收回同屏，保留原任务范围、当前文件和文字位置。" }
                else if confirmed { KEPT } else { UNCONFIRMED };
            self.finish(confirmed && !keep_window, message.into());
        });
    }

    fn displayed(&self, main: &SearchWindow, frame: &Segment, revision: &str) -> bool {
        main.get_page_revision() == revision && main.get_selected() == frame.source.item.as_str() &&
            main.get_preview_text() == frame.text && main.get_preview_mode() == 2 &&
            !main.get_exit_pending() && !main.get_exit_preparing() && !main.get_owned_dialog_open() &&
            !self.cancel.load(Ordering::Acquire) && CurrentView::capture(main) == self.current
    }

    fn finish_later(self, message: String) {
        let _ = slint::invoke_from_event_loop(move || self.finish(false, message));
    }

    fn finish(self, success: bool, message: String) {
        let cancelled = self.cancel.load(Ordering::Acquire);
        let confirmed = success && !cancelled && WINDOWS.with_borrow(|windows| windows.entries.iter()
            .find(|entry| entry.id == self.id).is_some_and(|entry|
                !entry.closing && !entry.view.get_suspended() && entry.view.window().is_visible() &&
                self.position.matches(&entry.view)));
        let message = if cancelled { CANCELLED.into() }
            else if success && !confirmed { KEPT.into() } else { message };
        let success = confirmed;
        let completed = WINDOWS.with_borrow_mut(|windows| {
            let Some(index) = windows.entries.iter().position(|entry| entry.id == self.id && entry.view.get_returning() &&
                entry.pending.as_ref().is_some_and(|cancel| Arc::ptr_eq(cancel, &self.cancel))) else { return None; };
            let entry = &mut windows.entries[index];
            let committed = entry.view.get_return_committing();
            entry.pending = None;
            entry.view.set_return_committing(false);
            entry.view.set_returning(false);
            entry.view.set_reading(false);
            if success || entry.closing {
                let entry = windows.entries.remove(index);
                Some((Some(entry.view), committed))
            } else {
                entry.view.set_status(message.as_str().into());
                Some((None, committed))
            }
        });
        let Some((hidden, committed)) = completed else { return };
        if let Some(main) = self.main.upgrade() {
            main.set_busy(false);
            if committed { main.set_status(message.into()); }
            if success {
                desktop_shell::show_session_window(&main, None, true);
            }
        }
        if let Some(child) = hidden { let _ = child.hide(); }
    }
}
