use super::{Command, DetachedVisualWindow, Peer, Policy, SearchInput, SearchWindow, State,
    VisualViewportPosition, desktop_shell, detached_task::{self, CurrentView, PreparedTask},
    detached_transfer::{self, Outcome, Transfer}, preview_basis, preview_visual::{Reply, Session}};
pub(super) use super::detached_task::TaskView;
use slint::{CloseRequestResponse, ComponentHandle, Image, Timer, Weak, winit_030::{WinitWindowAccessor,
    winit::platform::windows::WindowExtWindows}};
use std::{cell::{Cell, RefCell}, path::Path, sync::{Arc, atomic::{AtomicBool, Ordering}, mpsc::{SyncSender, sync_channel}}, time::Duration};

const INITIAL: &str = "独立查看已确认的页面，不跟随主窗口选择。";
const FOLLOWING: &str = "跟随主窗已确认的视图。";
const WAITING: &str = "主窗尚无已确认的图片/PDF 页面，保留原页面并等待。";
const CHANGED: &str = "来源、读取方式或页数已变化，保留旧页面；请回主窗口重新确认。";
const RETURN_UNCONFIRMED: &str = "未能确认同一来源与页面位置，独立页面已保留。";
const READ_CLEANUP_UNCONFIRMED: &str = "页面读取未能安全结束，保留旧页面。";
const CLOSE_CLEANUP_UNCONFIRMED: &str = "页面结束状态未确认，保留窗口。请检查后再退出。";
const MAX_WINDOWS: usize = 4;
const VIEWPORT_WAIT: Duration = Duration::from_millis(180);

#[derive(Clone, PartialEq, Eq, serde::Serialize)]
pub(super) struct Binding {
    job: String,
    item: String,
    sequence: u64,
    source: Session,
}

impl Binding {
    pub fn confirmed(job: &str, item: &str, sequence: u64, source: &Session) -> Option<Self> {
        source.can_detach().then(|| Self { job: job.into(), item: item.into(), sequence, source: source.clone() })
    }
}

// Store only the identity and viewport. A task switch never reuses old pixels.
#[derive(Clone, serde::Serialize)]
pub(super) struct TaskBookmark {
    binding: Binding,
    page: i32,
    zoom: i32,
    x: f32,
    y: f32,
}

impl TaskBookmark {
    pub fn capture(main: &SearchWindow) -> Option<Self> {
        if main.get_preview_visual_loading() || !main.get_result_preview_enabled() ||
            main.get_return_probe_page() > 0 { return None; }
        if main.get_preview_mode()==1 {
            return WINDOWS.with_borrow(|w|w.behind_match.as_ref()
                .filter(|(revision,mark)|main.get_page_revision()==revision.as_str() && mark.matches_tab(main))
                .map(|(_,mark)|mark.clone()));
        }
        if main.get_preview_mode()!=3 {return None;}
        let frame = WINDOWS.with_borrow(|windows| windows.displayed(main))?;
        let pos = main.get_main_visual_position();
        if !(1..=frame.total).contains(&frame.page) || !valid_viewport(pos.zoom_index, pos.center_x, pos.center_y) {
            return None;
        }
        Some(Self { binding: frame.binding, page: frame.page, zoom: pos.zoom_index, x: pos.center_x, y: pos.center_y })
    }

    fn matches_tab(&self,main:&SearchWindow)->bool {
        main.get_selected()==self.binding.item.as_str() && main.get_section()==0 &&
            !main.get_exit_pending() && !main.get_exit_preparing() && main.get_preview_visual_kind()==self.binding.source.kind() as i32
    }

    pub fn page(&self)->i32 {self.page}

    pub fn remember_hidden(&self,main:&SearchWindow) {
        if self.matches_tab(main) && main.get_result_preview_enabled() {
            WINDOWS.with_borrow_mut(|w|w.behind_match=Some((main.get_page_revision().into(),self.clone())));
        }
    }

    #[cfg(test)]
    pub fn verify_match_tab(){
        let ui=SearchWindow::new().unwrap();
        ui.set_ready(true);
        ui.set_busy(false);
        ui.set_section(0);
        ui.set_result_preview_enabled(true);
        ui.set_page_revision("17".into());
        ui.set_selected("pdf".into());
        ui.set_preview_mode(3);
        ui.set_preview_visual_kind(2);
        ui.set_preview_visual_page(2);
        ui.set_preview_visual_total(3);
        ui.set_main_visual_position(VisualViewportPosition{zoom_index:4,center_x:0.25,center_y:0.75});
        let binding=Binding::confirmed("job","pdf",3,&Session::confirmed_test_pdf()).unwrap();
        publish(&ui,Some(binding.clone()),"17".into(),None);
        let prior = WINDOWS.with_borrow_mut(|w| std::mem::replace(&mut w.main,ui.as_weak()));
        start_return(usize::MAX,2);
        assert!(crate::task_navigation::Position::capture(&ui).visual.is_some());
        Self::changing_tab(&ui,1);
        ui.set_preview_mode(1);
        start_return(usize::MAX,2);
        WINDOWS.with_borrow_mut(|w| w.main=prior);
        let mark=Self::capture(&ui).unwrap();
        assert_eq!((mark.page,mark.zoom,mark.x,mark.y),(2,4,0.25,0.75));
        ui.set_page_revision("18".into());
        assert!(Self::capture(&ui).is_none());
        ui.set_page_revision("17".into());
        ui.set_selected("other".into());
        assert!(Self::capture(&ui).is_none());
        ui.set_selected("pdf".into());
        ui.set_preview_visual_kind(3);
        assert!(Self::capture(&ui).is_none());
        ui.set_preview_visual_kind(2);
        Self::clear_hidden();
        ui.invoke_initialize_preview_mode();
        ui.invoke_restore_task_preview(1,0);
        mark.remember_hidden(&ui);
        assert_eq!(ui.get_preview_visual_page(),0);
        let requested=std::rc::Rc::new(Cell::new(0));
        let observed=requested.clone();
        ui.on_read_preview_page(move|page|observed.set(page));
        Self::changing_tab(&ui,3);
        assert_eq!(requested.get(),2);
        assert!(!ui.get_restore_visual_requested());
        ui.set_preview_visual_page(2);
        ui.set_preview_visual_total(3);
        let mut other=binding.clone();
        other.sequence+=1;
        mark.apply(&ui,&other);
        assert!(!ui.get_restore_visual_requested());
        publish(&ui,Some(binding.clone()),"17".into(),None);
        assert!(ui.get_restore_visual_requested());
        let pos=ui.get_restore_visual_position();
        assert_eq!((pos.zoom_index,pos.center_x,pos.center_y),(4,0.25,0.75));
        ui.invoke_preview_interaction();
        assert!(!ui.get_restore_visual_requested());
        ui.invoke_restore_task_preview(1,0);
        publish(&ui,Some(binding),"17".into(),None);
        mark.remember_hidden(&ui);
        requested.set(0);
        Self::changing_tab(&ui,3);
        assert_eq!(requested.get(),0);
        assert_eq!(ui.get_preview_mode(),3);
        assert!(ui.get_restore_visual_requested());
        publish(&ui,None,"17".into(),None);
    }

    pub fn clear_hidden() {
        WINDOWS.with_borrow_mut(|w|w.behind_match=None);
    }

    pub fn changing_tab(main:&SearchWindow,mode:i32) {
        let prior=main.get_preview_mode();
        if prior==mode {return;}
        let mark=if (prior,mode)==(3,1) || (prior,mode)==(1,3) { Self::capture(main) } else {None};
        Self::clear_hidden();
        if let Some(mark)=mark {
            if mode==1 {
                mark.remember_hidden(main);
            } else {
                // A fresh page may already have been verified during task navigation.
                let verified=WINDOWS.with_borrow(|w|w.displayed(main)).filter(|frame|
                    frame.page==mark.page && mark.matches_binding(&frame.binding));
                if let Some(frame)=verified {
                    main.set_preview_mode(3);
                    main.set_trial_explanation_open(false);
                    mark.apply(main,&frame.binding);
                } else {
                    mark.arm(main);
                    main.invoke_restore_task_preview(3,mark.page);
                }
            }
        }
    }

    // The regular visual reader sends both saved identity fields to the Host and
    // checks them and the page count again before decoding any returned image.
    pub fn prepare(&self, state: &mut State) -> bool {
        if state.job.as_deref() != Some(self.binding.job.as_str()) { return false; }
        let Some(basis) = state.preview_basis.as_mut() else { return false; };
        if basis.item != self.binding.item || basis.sequence != self.binding.sequence ||
            !self.binding.source.permits_restore(basis.open_change(basis.sequence)==Some(true)) ||
            !basis.visual_kind.is_some_and(|kind| self.binding.source.can_resume(kind, self.page)) {
            return false;
        }
        basis.visual = Some(self.binding.source.clone());
        true
    }

    pub fn arm(&self, main: &SearchWindow) {
        if main.get_selected().as_str() != self.binding.item || main.get_section() != 0 ||
            !main.get_result_preview_enabled() || main.get_exit_pending() || main.get_exit_preparing() { return; }
        WINDOWS.with_borrow_mut(|w| w.task_restore = Some((main.get_page_revision().into(), self.clone())));
        main.set_task_visual_armed(true);
    }

    fn matches_binding(&self,binding:&Binding)->bool {
        self.binding.job==binding.job && self.binding.item==binding.item &&
            self.binding.sequence==binding.sequence && self.binding.source.same_source(&binding.source)
    }

    fn apply(&self, main: &SearchWindow, binding: &Binding) {
        if main.get_preview_mode() != 3 || main.get_section() != 0 || !main.get_result_preview_enabled() ||
            main.get_exit_pending() || main.get_exit_preparing() || main.get_return_probe_page() > 0 ||
            main.get_preview_visual_page() != self.page || !self.matches_binding(binding) { return; }
        let generation = request_viewport(main, VisualViewportPosition {
            zoom_index: self.zoom, center_x: self.x, center_y: self.y,
        });
        main.set_task_viewport_generation(generation);
        let weak = main.as_weak();
        Timer::single_shot(VIEWPORT_WAIT, move || {
            if let Some(ui) = weak.upgrade().filter(|ui| ui.get_restore_visual_generation() == generation) {
                ui.set_restore_visual_requested(false);
            }
        });
    }
}

fn valid_viewport(zoom: i32, x: f32, y: f32) -> bool {
    (-1..=8).contains(&zoom) && (0.0..=1.0).contains(&x) && (0.0..=1.0).contains(&y)
}

#[derive(Clone)]
struct Frame {
    binding: Binding,
    revision: String,
    title: slint::SharedString,
    path: slint::SharedString,
    text: slint::SharedString,
    note: slint::SharedString,
    task: Option<Arc<TaskView>>,
    form: Arc<SearchInput>,
    image: Image,
    page: i32,
    total: i32,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Action { Read, Return }

enum ReadFailure {
    CleanupUnconfirmed,
    Other(String),
}

impl ReadFailure {
    fn from_error(error: Box<dyn std::error::Error>) -> Self {
        if error.downcast_ref::<super::owned_client::RejectedCommand>()
            .is_some_and(|rejection| rejection.code == "ReadCleanupFailed") {
            Self::CleanupUnconfirmed
        } else {
            Self::Other(error.to_string())
        }
    }
}

struct ReturnTask {
    task: Arc<TaskView>,
    current: CurrentView,
    position: crate::task_navigation::Position,
    same_view: bool,
    path: slint::SharedString,
    text: slint::SharedString,
}

pub(super) struct Work {
    id: usize,
    binding: Binding,
    page: i32,
    cancel: Arc<AtomicBool>,
    return_task: Option<ReturnTask>,
}

impl Work {
    pub fn execute(mut self, peer: &mut Peer, state: &mut State, root: &Path, policy: &Policy, weak: &Weak<SearchWindow>) {
        let same_view = if let Some(target) = self.return_task.take() {
            let clean = target.current.matches_frozen_form(state);
            if !target.same_view || !clean {
                if let Err(error) = self.restore_task(target, !clean, peer, state, root, policy, weak) {
                    self.finish(Err(ReadFailure::from_error(error)));
                }
                return;
            }
            Some(target.current)
        } else { None };
        let outcome = self.read(peer).map_err(ReadFailure::from_error);
        if let (Some(current), Ok(Reply::Page { page, total, image, .. })) = (same_view, &outcome) {
            let (page, total, image) = (*page, *total, image.clone());
            let _ = slint::invoke_from_event_loop(move || {
                probe_viewport(self.id, current, Image::from_rgba8(image), page, total, move |ready| {
                    let outcome = if ready.is_some() { outcome } else { Err(ReadFailure::Other(RETURN_UNCONFIRMED.into())) };
                    WINDOWS.with_borrow_mut(|windows| windows.finish(self, outcome));
                });
            });
            return;
        }
        self.finish(outcome);
    }

    fn read(&self, peer: &mut Peer) -> super::Result<Reply> {
        self.binding.source.clone().read(&self.binding.job, &self.binding.item, self.binding.sequence,
            self.page, |payload| peer.read_visual_preview(payload, &self.cancel))
    }

    fn finish(self, outcome: std::result::Result<Reply, ReadFailure>) {
        let _ = slint::invoke_from_event_loop(move || WINDOWS.with_borrow_mut(|windows| windows.finish(self, outcome)));
    }

    fn return_owner(&self, current: &CurrentView) -> super::Result<isize> {
        let (send, receive) = sync_channel(1);
        let id = self.id;
        let current = current.clone();
        slint::invoke_from_event_loop(move || {
            let result = (|| -> super::Result<isize> {
                let child = WINDOWS.with_borrow(|windows| windows.return_window(id, &current)).ok_or(RETURN_UNCONFIRMED)?;
                desktop_shell::owned_dialog_handle(child.window())
            })();
            let _ = send.send(result.map_err(|error| error.to_string()));
        })?;
        receive.recv()?.map_err(Into::into)
    }

    fn check_current(&self, current: &CurrentView, prompt: bool) -> super::Result<()> {
        let owner = self.return_owner(current)?;
        if prompt {
            // Keep the Slint event loop out of the native modal loop.
            if !desktop_shell::confirm_detached_return(owner)? {
                self.cancel.store(true, Ordering::Release);
                return Err(RETURN_UNCONFIRMED.into());
            }
            super::require(self.return_owner(current)? == owner, RETURN_UNCONFIRMED)?;
        }
        Ok(())
    }

    fn restore_task(&self, target: ReturnTask, prompt: bool, peer: &mut Peer, state: &mut State, root: &Path,
        policy: &Policy, weak: &Weak<SearchWindow>) -> super::Result<()> {
        let ReturnTask { task, current, position, path, text, .. } = target;
        super::require(state.active.is_none() && current.revision == state.page_revision.to_string(), RETURN_UNCONFIRMED)?;
        self.check_current(&current, prompt)?;

        let binding = &self.binding;
        let keep_draft = prompt && state.job.as_deref() == Some(binding.job.as_str());
        let mut planned = task.prepare(&binding.job, state, &current.form, position, keep_draft, peer, root, policy)?;
        let item = planned.item(&binding.item, binding.sequence, path.as_str())?;
        let mut basis = preview_basis::Basis::new(&item.id, item.sequence, &item.basis, task.request(), item.provider.as_deref());
        let kind = basis.visual_kind.ok_or("原结果已没有页面预览。")?;
        basis.visual = Some(binding.source.clone());
        basis.text = text.to_string();
        basis.set_source(item.hash.clone(), item.provider.clone());
        let find = basis.can_find();
        let display = basis.display();
        planned.state.preview_basis = Some(basis);
        // Re-read before changing either window. This checks the saved source and reader as well as the physical page.
        let reply = self.read(peer)?;
        let Reply::Page { page, total, image, .. } = &reply else {
            return Err(match reply { Reply::Unavailable(message) => message, _ => CHANGED.into() }.into());
        };
        let (page, total, image) = (*page, *total, image.clone());
        let (send, receive) = sync_channel(1);
        let PreparedTask { state: restored, transition, keep_window, render_page, render_form } = planned;
        let revision = restored.page_revision.to_string();
        let filter = restored.query.draft.clone();
        let work = Work { id: self.id, binding: binding.clone(), page: self.page, cancel: self.cancel.clone(),
            return_task: None };
        slint::invoke_from_event_loop(move || {
            probe_viewport(work.id, current, Image::from_rgba8(image), page, total, move |ready| {
                let Some((main, mut frame)) = ready else {
                    let _ = send.send(false);
                    return;
                };
                if let Err(error)=super::set_result_draft(&main,&filter) {
                    main.set_status(format!("无法恢复结果筛选：{error}。原结果保留。").into());
                    let _=send.send(false); return;
                }
                if let Some(render) = render_form { render(main.clone_strong()); }
                main.set_stored_history_only(false);
                render_page(main.clone_strong());
                super::render_preview_basis(&main, Some(display));
                main.set_selected(work.binding.item.as_str().into());
                main.set_preview_title(frame.title.clone());
                main.set_preview_display_path(frame.path.clone());
                main.set_preview_text(frame.text.clone());
                main.set_preview_note(frame.note.clone());
                main.set_preview_find_source(find);
                main.set_preview_visual_kind(kind as i32);
                main.set_preview_visual_loading(false);
                main.set_visual_source_confirmed(true);
                main.set_preview_visual_page(frame.page);
                frame.revision = revision;
                frame.form = Arc::new(SearchInput::from_ui(&main));
                WINDOWS.with_borrow_mut(|windows| {
                    let entry = windows.entries.iter_mut().find(|entry| entry.id == work.id).expect("return passed the UI guard");
                    entry.frame.revision.clone_from(&frame.revision);
                    entry.frame.form.clone_from(&frame.form);
                    if let Some(pending) = &mut entry.pending { pending.keep_window = keep_window; }
                    windows.published = Some(frame);
                    windows.finish(work, Ok(reply));
                });
                let _ = send.send(true);
            });
        })?;
        super::require(receive.recv()?, RETURN_UNCONFIRMED)?;
        detached_task::commit(state, restored, transition, weak)
    }

    pub fn reject(self) {
        let _ = slint::invoke_from_event_loop(move || WINDOWS.with_borrow_mut(|windows| {
            windows.finish(self, Err(ReadFailure::Other("软件正在准备退出，页面读取已暂停。".into())));
        }));
    }
}

struct Pending {
    action: Action,
    cancel: Arc<AtomicBool>,
    position: VisualViewportPosition,
    keep_window: bool,
}

struct Entry {
    id: usize,
    view: DetachedVisualWindow,
    frame: Frame,
    pending: Option<Pending>,
    following: bool,
    next_frame: Option<(Frame, VisualViewportPosition)>,
    followed_position: Option<VisualViewportPosition>,
    opening: bool,
    closing: bool,
    cleanup_unconfirmed: bool,
}

impl Entry {
    fn shows_page(&self, frame: &Frame) -> bool {
        !self.view.get_stale() && self.frame.binding == frame.binding &&
            self.frame.page == frame.page && self.frame.total == frame.total
    }

    fn can_transfer(&self) -> bool {
        self.following && !self.opening && !self.closing && !self.view.get_suspended() &&
            self.pending.as_ref().is_none_or(|pending| pending.action != Action::Return) &&
            self.view.window().is_visible()
    }

    fn show_frame(&mut self, frame: Frame, position: Option<VisualViewportPosition>) {
        self.view.set_document_title(frame.title.clone());
        self.view.set_document_display_path(frame.path.clone());
        self.view.set_page_image(frame.image.clone());
        self.view.set_page(frame.page);
        self.view.set_total(frame.total);
        self.view.invoke_set_page_entry(frame.page.to_string().into());
        self.frame = frame;
        if let Some(position) = position { self.view.invoke_restore_position(position); }
        else { self.view.invoke_show_page_start(); }
    }

    fn cancel(&self) {
        if let Some(pending) = &self.pending {
            if !self.view.get_return_committing() { pending.cancel.store(true, Ordering::Release); }
        }
    }

    fn apply_follow(&mut self) {
        if self.pending.is_some() || self.closing || self.view.get_suspended() { return; }
        if let Some((frame, position)) = self.next_frame.take() {
            self.followed_position = Some(position.clone());
            if self.shows_page(&frame) {
                self.frame = frame;
                self.view.invoke_restore_position(position);
            } else {
                self.show_frame(frame, Some(position));
            }
            self.view.set_stale(false);
            self.view.set_return_enabled(true);
            self.view.set_status(FOLLOWING.into());
        }
    }
}

#[derive(Default)]
struct Windows {
    main: Weak<SearchWindow>,
    sender: Option<SyncSender<Command>>,
    published: Option<Frame>,
    task_restore: Option<(String, TaskBookmark)>,
    behind_match: Option<(String, TaskBookmark)>,
    entries: Vec<Entry>,
    next_id: usize,
}

thread_local! {
    static WINDOWS: RefCell<Windows> = RefCell::new(Windows::default());
    static REFRESH_PENDING: Cell<bool> = const { Cell::new(false) };
}

fn start_return(id: usize, page: i32) {
    let Some(main) = WINDOWS.with_borrow(|windows| windows.main.upgrade()) else { return };
    let position = crate::task_navigation::Position::capture(&main);
    WINDOWS.with_borrow_mut(|windows| windows.start(id, page, Some(position)));
}

impl Windows {
    fn displayed(&self, main: &SearchWindow) -> Option<Frame> {
        self.published.as_ref().filter(|frame| {
            frame.binding.item == main.get_selected().as_str() &&
                frame.revision == main.get_page_revision().as_str() &&
                main.get_visual_source_confirmed() && frame.page == main.get_preview_visual_page()
        }).cloned().map(|mut frame| {
            frame.task = frame.task.as_ref().map(|task| task.at_list(main));
            frame
        })
    }

    fn open(&mut self, main: &SearchWindow) -> super::Result<()> {
        let frame = self.displayed(main).filter(|_| main.get_can_detach_visual())
            .ok_or("此页面的来源尚未确认，请重新读取后再打开。")?;
        if let Some(entry) = self.entries.iter_mut().find(|entry|
            entry.frame.binding == frame.binding && !entry.closing && !entry.view.get_stale() &&
                !(entry.opening && entry.following)) {
            if entry.pending.as_ref().is_none_or(|pending| pending.action == Action::Read) {
                entry.frame.revision = frame.revision;
                entry.frame.task = frame.task;
                entry.frame.form = frame.form;
            }
            if entry.opening { return Ok(()); }
            return desktop_shell::show_modeless_owned_window(main.window(), entry.view.window());
        }
        let text_count = super::detached_text::count();
        super::require(self.window_count() + text_count < MAX_WINDOWS, "最多同时打开 4 个独立查看窗口，请先关闭一个。")?;
        self.open_window(main, frame, None)
    }

    fn window_count(&self) -> usize {
        self.entries.iter().filter(|entry| !(entry.opening && entry.following)).count()
    }

    fn open_window(&mut self, main: &SearchWindow, frame: Frame, transfer: Option<Transfer>) -> super::Result<()> {
        let view = if transfer.is_some() {
            desktop_shell::new_inactive_window(DetachedVisualWindow::new)?
        } else {
            DetachedVisualWindow::new()?
        };
        view.set_ui_font(main.get_ui_font());
        view.set_dark(main.get_dark());
        view.set_following(transfer.is_some());
        view.set_status(if transfer.is_some() { FOLLOWING } else { INITIAL }.into());
        view.set_return_enabled(true);
        desktop_shell::track_window_icons(view.window());

        let id = self.next_id;
        self.next_id += 1;
        view.on_read_page(move |page| WINDOWS.with_borrow_mut(|windows| windows.start(id, page, None)));
        let weak = view.as_weak();
        view.on_go_to_page(move || {
            let Some(view) = weak.upgrade() else { return };
            let input = view.get_page_input();
            if let Some(page) = page_number(&input, view.get_total()) {
                WINDOWS.with_borrow_mut(|windows| windows.start(id, page, None));
            } else {
                view.set_status(format!("请输入 1 到 {} 的页号。", view.get_total()).into());
            }
        });
        view.on_cancel_read(move || WINDOWS.with_borrow(|windows| {
            if let Some(entry) = windows.entries.iter().find(|entry| entry.id == id) { entry.cancel(); }
        }));
        view.on_change_follow(move |enabled| WINDOWS.with_borrow_mut(|windows| windows.follow(id, enabled)));
        let weak = view.as_weak();
        view.on_return_to_main(move || {
            if let Some(view) = weak.upgrade() {
                start_return(id, view.get_page());
            }
        });
        view.window().on_close_requested(move || {
            WINDOWS.with_borrow_mut(|windows| windows.close(id));
            CloseRequestResponse::KeepWindowShown
        });

        let position = main.get_main_visual_position();
        let mut entry = Entry { id, view, frame: frame.clone(), pending: None, next_frame: None,
            following: transfer.is_some(), followed_position: None, opening: true, closing: false, cleanup_unconfirmed: false };
        entry.show_frame(frame, None);
        let weak = entry.view.as_weak();
        self.entries.push(entry);
        let spawn = slint::spawn_local(async move {
            let Some(view) = weak.upgrade() else { return };
            // Obtain the Winit window while hidden so its owner is assigned before the first show.
            let created = view.window().winit_window().await;
            let opened = WINDOWS.with_borrow_mut(|windows| {
                let (Some(main), Some(index)) = (windows.main.upgrade(),
                    windows.entries.iter().position(|entry| entry.id == id)) else { return Outcome::Superseded };
                let position = if transfer.is_some() {
                    let current = windows.displayed(&main).filter(|current| {
                        let staged = &windows.entries[index].frame;
                        detached_transfer::can_transfer(&main) && main.get_can_detach_visual() &&
                            current.binding == staged.binding && current.revision == staged.revision &&
                            current.page == staged.page && current.total == staged.total
                    });
                    let Some(current) = current else {
                        windows.entries.remove(index);
                        return Outcome::Superseded;
                    };
                    windows.entries[index].show_frame(current, None);
                    main.get_main_visual_position()
                } else { position };
                let result = (|| -> super::Result<()> {
                    created?.set_skip_taskbar(true);
                    super::require(!main.get_exit_preparing() && !main.get_exit_pending(), "软件正在准备退出。")?;
                    match &transfer {
                        Some(transfer) => transfer.show(&main, view.window()),
                        None => desktop_shell::show_modeless_owned_window(main.window(), view.window()),
                    }
                })();
                if let Err(error) = result {
                    let _ = view.hide();
                    windows.entries.remove(index);
                    if transfer.is_none() { main.set_status(error.to_string().into()); }
                    else { eprintln!("独立页面窗口交接失败：{error}"); }
                    Outcome::Failed
                } else {
                    windows.entries[index].opening = false;
                    if transfer.is_some() { windows.entries[index].followed_position = Some(position.clone()); }
                    Timer::single_shot(Duration::ZERO, move || {
                        if let Some(view) = weak.upgrade() { view.invoke_restore_position(position); }
                    });
                    Outcome::Opened
                }
            });
            if let Some(transfer) = transfer { transfer.finish(opened); }
        });
        if let Err(error) = spawn {
            self.entries.retain(|entry| entry.id != id);
            return Err(error.into());
        }
        Ok(())
    }

    fn return_window(&self, id: usize, current: &CurrentView) -> Option<DetachedVisualWindow> {
        let main = self.main.upgrade()?;
        let entry = self.entries.iter().find(|entry| entry.id == id)?;
        let pending = entry.pending.as_ref().filter(|pending| pending.action == Action::Return)?;
        (!entry.closing && !pending.cancel.load(Ordering::Acquire) && !main.get_scanning() &&
            main.get_busy() && !main.get_exit_preparing() && !main.get_exit_pending() && !main.get_owned_dialog_open() &&
            position_still_matches(&entry.view.invoke_position(), &pending.position) &&
            CurrentView::capture(&main) == *current).then(|| entry.view.clone_strong())
    }

    fn start(&mut self, id: usize, page: i32, position: Option<crate::task_navigation::Position>) {
        let action = if position.is_some() { Action::Return } else { Action::Read };
        let (Some(main), Some(sender)) = (self.main.upgrade(), &self.sender) else { return };
        let displayed = self.displayed(&main);
        let returning = self.entries.iter().any(|entry| entry.pending.as_ref().is_some_and(|pending| pending.action == Action::Return));
        let Some(entry) = self.entries.iter_mut().find(|entry| entry.id == id) else { return };
        if !main.get_ready() || entry.pending.is_some() || entry.closing || entry.view.get_stale() || entry.view.get_suspended() ||
            main.get_exit_preparing() || main.get_exit_pending() || !(1..=entry.frame.total).contains(&page) {
            return;
        }
        if action == Action::Read && page == entry.frame.page { return; }
        if action == Action::Return && (returning || main.get_busy() || main.get_scanning() || main.get_owned_dialog_open()) {
            entry.view.set_status(RETURN_UNCONFIRMED.into());
            return;
        }
        let return_task = if let Some(position) = position {
            let current = CurrentView::capture(&main);
            let same_view = displayed.is_some_and(|frame| frame.binding == entry.frame.binding &&
                frame.revision == entry.frame.revision && *entry.frame.form == current.form);
            let Some(task) = entry.frame.task.clone() else {
                entry.view.set_status(RETURN_UNCONFIRMED.into());
                return;
            };
            Some(ReturnTask { task, current, position, same_view, path: entry.frame.path.clone(), text: entry.frame.text.clone() })
        } else { None };
        let cancel = Arc::new(AtomicBool::new(false));
        let work = Work { id, binding: entry.frame.binding.clone(), page, cancel: cancel.clone(), return_task };
        if sender.try_send(Command::DetachedVisual(work)).is_err() {
            entry.view.set_status("页面读取无法提交，已保留上次页面。".into());
            return;
        }
        entry.pending = Some(Pending { action, cancel, position: entry.view.invoke_position(), keep_window: false });
        if action == Action::Return {
            main.set_busy(true);
            entry.following = false;
            entry.next_frame = None;
            entry.view.set_following(false);
        }
        entry.view.set_reading(true);
        entry.view.set_status(if action == Action::Read { "正在读取页面…" }
            else { "正在确认原任务与页面位置，取消后保留独立页面…" }.into());
    }

    fn finish(&mut self, work: Work, outcome: std::result::Result<Reply, ReadFailure>) {
        let Some(index) = self.entries.iter().position(|entry| entry.id == work.id) else { return };
        let entry = &mut self.entries[index];
        let Some(pending) = entry.pending.take() else { return };
        if pending.action == Action::Return {
            if let Some(main) = self.main.upgrade() { main.set_busy(false); }
        }
        entry.view.set_reading(false);
        if matches!(&outcome, Err(ReadFailure::CleanupUnconfirmed)) {
            entry.cleanup_unconfirmed = true;
            entry.next_frame = None;
            entry.view.set_stale(true);
            entry.view.set_suspended(true);
            entry.view.set_status(if entry.closing { CLOSE_CLEANUP_UNCONFIRMED } else { READ_CLEANUP_UNCONFIRMED }.into());
            return;
        }
        if entry.closing {
            let _ = entry.view.hide();
            self.entries.remove(index);
            return;
        }
        if entry.following { detached_transfer::request(); }
        if pending.cancel.load(Ordering::Acquire) {
            entry.view.set_status(if pending.action == Action::Read { "已取消，保留上次页面。" }
                else { "收回已取消，独立页面已保留；跟随保持关闭。" }.into());
            entry.apply_follow();
            return;
        }
        let (page, image) = match outcome {
            Ok(Reply::Page { page, total, image, .. }) if work.binding == entry.frame.binding && total == entry.frame.total =>
                (page, Image::from_rgba8(image)),
            Ok(Reply::Unavailable(_)) if pending.action == Action::Read => {
                entry.view.set_status("暂时无法读取，已保留旧页面。".into());
                return;
            }
            Ok(Reply::Unavailable(message)) | Err(ReadFailure::Other(message)) => {
                entry.view.set_status(message.into());
                return;
            }
            _ => {
                entry.view.set_stale(true);
                entry.view.set_status(CHANGED.into());
                return;
            }
        };
        let frame = Frame { page, image, ..entry.frame.clone() };
        if pending.action == Action::Read {
            entry.show_frame(frame, None);
            entry.view.set_status("已读取同一来源的页面。".into());
            entry.apply_follow();
            return;
        }

        let same_view = self.main.upgrade().filter(|main| {
            !main.get_busy() && !main.get_scanning() && !main.get_exit_pending() && !main.get_exit_preparing() &&
                !main.get_owned_dialog_open() && position_still_matches(&entry.view.invoke_position(), &pending.position) &&
                self.published.as_ref().is_some_and(|displayed|
                    displayed.binding.item == main.get_selected().as_str() &&
                    displayed.revision == main.get_page_revision().as_str() && main.get_visual_source_confirmed() &&
                    displayed.page == main.get_preview_visual_page() &&
                    displayed.binding == frame.binding && displayed.revision == frame.revision)
        });
        if let Some(main) = same_view {
            main.set_section(0);
            main.set_compact_pane(1);
            main.set_preview_mode(3);
            main.set_preview_visual_image(frame.image.clone());
            main.set_preview_visual_page(frame.page);
            main.set_preview_visual_total(frame.total);
            main.set_preview_visual_status("".into());
            self.published = Some(frame);
            let generation = request_viewport(&main, pending.position.clone());
            entry.view.set_return_committing(true);
            entry.view.set_status("正在同步主窗页面…".into());
            entry.pending = Some(pending);
            entry.view.set_reading(true);
            let (id, page) = (work.id, work.page);
            Timer::single_shot(VIEWPORT_WAIT, move || {
                WINDOWS.with_borrow_mut(|windows| windows.confirm_return(id, page, generation));
            });
        } else {
            self.entries[index].view.set_status(RETURN_UNCONFIRMED.into());
        }
    }

    fn confirm_return(&mut self, id: usize, page: i32, generation: i32) {
        let Some(index) = self.entries.iter().position(|entry| entry.id == id) else { return };
        let main = self.main.upgrade();
        let displayed = main.as_ref().and_then(|main| self.displayed(main));
        let entry = &mut self.entries[index];
        let Some(pending) = entry.pending.take() else { return };
        entry.view.set_return_committing(false);
        entry.view.set_reading(false);
        let main = main.filter(|main| {
            let owns_request = main.get_restore_visual_generation() == generation;
            if owns_request { main.set_restore_visual_requested(false); }
            owns_request && main.get_restored_visual_generation() == generation && !main.get_exit_pending() &&
                !main.get_exit_preparing() && !main.get_busy() && !main.get_owned_dialog_open() &&
                main.get_preview_mode() == 3 && main.get_section() == 0 && displayed.is_some_and(|frame|
                    frame.page == page && frame.binding == entry.frame.binding && frame.revision == entry.frame.revision)
        });
        let cancelled = pending.cancel.load(Ordering::Acquire);
        let main = main.filter(|ui| SearchInput::from_ui(ui) == *entry.frame.form &&
            !entry.view.get_suspended() && entry.view.window().is_visible());
        if let Some(main) = main.filter(|_| !cancelled && !entry.closing &&
            position_still_matches(&entry.view.invoke_position(), &pending.position)) {
            if pending.keep_window {
                main.set_status(RETURN_UNCONFIRMED.into());
                entry.view.set_status("收回未完成，独立页面已保留；跟随保持关闭。".into());
                return;
            }
            main.set_status("已收回同屏，保留原任务范围、页面和显示位置。".into());
            desktop_shell::show_session_window(&main, None, true);
            let _ = entry.view.hide();
            self.entries.remove(index);
        } else if entry.closing {
            let _ = entry.view.hide();
            self.entries.remove(index);
        } else {
            entry.view.set_status(if cancelled { "收回已取消，独立页面已保留；跟随保持关闭。" }
                else { RETURN_UNCONFIRMED }.into());
        }
    }

    fn close(&mut self, id: usize) {
        let Some(index) = self.entries.iter().position(|entry| entry.id == id) else { return };
        let entry = &mut self.entries[index];
        if entry.cleanup_unconfirmed {
            entry.view.set_status(CLOSE_CLEANUP_UNCONFIRMED.into());
            return;
        }
        if entry.pending.is_some() {
            entry.closing = true;
            entry.view.set_suspended(true);
            entry.view.set_status("正在结束页面读取，请稍候…".into());
            entry.cancel();
        } else {
            let _ = entry.view.hide();
            self.entries.remove(index);
        }
    }

    fn follow(&mut self, id: usize, enabled: bool) {
        let Some(entry) = self.entries.iter_mut().find(|entry| entry.id == id) else { return };
        if entry.closing || entry.view.get_suspended() { return; }
        entry.following = enabled;
        entry.view.set_following(enabled);
        entry.followed_position = None;
        if !enabled {
            entry.next_frame = None;
            if entry.pending.is_none() { entry.view.set_status(INITIAL.into()); }
        }
        self.refresh();
    }

    fn refresh(&mut self) {
        let Some(main) = self.main.upgrade() else { return };
        let suspended = main.get_exit_preparing() || main.get_exit_pending();
        super::detached_text::suspend(suspended);
        if !suspended && (main.get_can_detach_preview() || main.get_can_detach_visual()) {
            detached_transfer::request();
        }
        let current = self.displayed(&main).filter(|_| main.get_can_detach_visual());
        let position = main.get_main_visual_position();
        for entry in &mut self.entries {
            if entry.closing || entry.cleanup_unconfirmed { continue; }
            let was_suspended = entry.view.get_suspended();
            entry.view.set_suspended(suspended);
            if suspended || current.is_none() { entry.followed_position = None; }
            if suspended {
                entry.next_frame = None;
                entry.cancel();
                entry.view.set_status("软件正在准备退出，页面读取已暂停。".into());
            } else if entry.following && !entry.opening && entry.pending.as_ref().is_none_or(|pending| pending.action != Action::Return) {
                entry.next_frame = current.as_ref().filter(|frame| !entry.shows_page(frame) ||
                    entry.followed_position.as_ref() != Some(&position)).map(|frame| (frame.clone(), position.clone()));
                if entry.next_frame.is_some() {
                    if entry.pending.is_some() { entry.cancel(); }
                    entry.apply_follow();
                } else if entry.pending.is_none() {
                    if let Some(frame) = &current {
                        entry.frame.task.clone_from(&frame.task);
                        entry.frame.revision.clone_from(&frame.revision);
                        entry.frame.form.clone_from(&frame.form);
                    }
                    entry.view.set_status(if current.is_some() { FOLLOWING } else { WAITING }.into());
                }
            } else if was_suspended && entry.pending.is_none() {
                entry.view.set_status(if entry.view.get_stale() { CHANGED } else { INITIAL }.into());
            }
        }
    }
}

fn probe_viewport(id: usize, mut current: CurrentView, image: Image, page: i32, total: i32,
    complete: impl FnOnce(Option<(SearchWindow, Frame)>) + 'static) {
    let active = WINDOWS.with_borrow(|windows| {
        let main = windows.main.upgrade()?;
        let child = windows.return_window(id, &current)?;
        let entry = windows.entries.iter().find(|entry| entry.id == id)?;
        let pending = entry.pending.as_ref()?;
        (total == entry.frame.total).then(|| (main, child, entry.frame.clone(), pending.position.clone()))
    });
    let Some((main, child, frame, position)) = active else {
        complete(None);
        return;
    };
    let original_section = current.section;
    let original_pane = main.get_compact_pane();
    let original_inline = main.get_more_conditions_inline();
    let original_position = main.get_main_visual_position();
    current.section = 0;
    main.set_section(0);
    main.set_compact_pane(1);
    main.set_return_probe_image(image);
    main.set_return_probe_page(page);
    let generation = request_viewport(&main, position);
    child.set_status("正在核对主窗页面位置，取消后保留原工作区…".into());
    let weak = main.as_weak();
    // Probe the canvas while the displayed page, search form, and results still belong to the current task.
    Timer::single_shot(VIEWPORT_WAIT, move || {
        let Some(main) = weak.upgrade() else {
            complete(None);
            return;
        };
        let owns_request = main.get_restore_visual_generation() == generation;
        let ready = owns_request && main.get_restored_visual_generation() == generation &&
            WINDOWS.with_borrow(|windows| windows.return_window(id, &current).is_some());
        clear_return_probe(&main);
        if ready {
            complete(Some((main, frame)));
            return;
        }
        if owns_request && main.get_section() == 0 && main.get_compact_pane() == 1 {
            main.set_section(original_section);
            main.set_compact_pane(original_pane);
            main.set_more_conditions_inline(original_inline);
            if original_section == 0 && main.get_preview_mode() == 3 {
                let previous = request_viewport(&main, original_position);
                let weak = main.as_weak();
                Timer::single_shot(VIEWPORT_WAIT, move || {
                    if let Some(main) = weak.upgrade().filter(|main| main.get_restore_visual_generation() == previous) {
                        main.set_restore_visual_requested(false);
                    }
                });
            }
        }
        complete(None);
    });
}

fn request_viewport(main: &SearchWindow, position: VisualViewportPosition) -> i32 {
    let generation = main.get_restore_visual_generation().wrapping_add(1);
    main.set_restore_visual_key(format!("{}/{}/{}", main.get_selected(), main.get_page_revision(),
        main.get_preview_visual_page()).into());
    main.set_restore_visual_position(position);
    main.set_restore_visual_generation(generation);
    main.set_restore_visual_requested(true);
    generation
}

fn clear_return_probe(main: &SearchWindow) {
    main.set_restore_visual_requested(false);
    main.set_return_probe_page(0);
    main.set_return_probe_image(Image::default());
}

fn position_still_matches(left: &VisualViewportPosition, right: &VisualViewportPosition) -> bool {
    left.zoom_index == right.zoom_index && (left.center_x - right.center_x).abs() < 0.002 &&
        (left.center_y - right.center_y).abs() < 0.002
}

fn page_number(input: &str, total: i32) -> Option<i32> {
    if input.len() > 7 || !input.bytes().all(|byte| byte.is_ascii_digit()) { return None; }
    input.parse().ok().filter(|page| (1..=total).contains(page))
}

pub(super) fn publish(main: &SearchWindow, binding: Option<Binding>, revision: String, task: Option<Arc<TaskView>>) {
    main.set_visual_source_confirmed(binding.is_some());
    let pending = WINDOWS.with_borrow_mut(|w| {
        w.behind_match=None;
        w.task_restore.take()
    });
    if main.get_task_visual_armed() {
        main.set_task_visual_armed(false);
        if let (Some((saved_revision, bookmark)), Some(verified)) = (pending, binding.as_ref()) {
            if saved_revision == revision { bookmark.apply(main, verified); }
        }
    }
    WINDOWS.with_borrow_mut(|windows| {
        windows.published = binding.map(|binding| Frame {
            binding, revision, title: main.get_preview_title(), path: main.get_preview_display_path(),
            text: main.get_preview_text(), note: main.get_preview_note(), task,
            form: Arc::new(SearchInput::from_ui(main)),
            image: main.get_preview_visual_image(), page: main.get_preview_visual_page(), total: main.get_preview_visual_total(),
        });
        windows.refresh();
    });
    detached_transfer::request();
}

pub(super) fn update_task_view(main: &SearchWindow, revision: &str, binding: &Binding, task: Arc<TaskView>) {
    if main.get_page_revision().as_str() != revision || main.get_selected().as_str() != binding.item ||
        !main.get_visual_source_confirmed() {
        return;
    }
    WINDOWS.with_borrow_mut(|windows| {
        let Some(frame) = windows.published.as_mut().filter(|frame|
            frame.revision == revision && frame.binding == *binding) else { return };
        frame.task = Some(task.at_list(main));
        for entry in &mut windows.entries {
            if entry.following && !entry.closing && entry.pending.is_none() &&
                entry.frame.binding == frame.binding && entry.frame.page == frame.page {
                entry.frame.revision.clone_from(&frame.revision);
                entry.frame.task.clone_from(&frame.task);
            }
        }
    });
}

pub(super) fn wire(main: &SearchWindow, sender: &SyncSender<Command>) {
    WINDOWS.with_borrow_mut(|windows| {
        windows.main = main.as_weak();
        windows.sender = Some(sender.clone());
    });
    let weak = main.as_weak();
    main.on_detach_visual(move || {
        if let Some(main) = weak.upgrade() {
            if let Err(error) = WINDOWS.with_borrow_mut(|windows| windows.open(&main)) {
                main.invoke_announce_status(error.to_string().into());
            }
        }
    });
    main.on_visual_context_changed(|| {
        // Property changes can fire while a preview window is being opened or returned.
        if REFRESH_PENDING.replace(true) { return; }
        if slint::invoke_from_event_loop(|| {
            REFRESH_PENDING.set(false);
            WINDOWS.with_borrow_mut(Windows::refresh);
        }).is_err() {
            REFRESH_PENDING.set(false);
        }
    });
}

pub(super) fn text_slot_available(text_count: usize) -> bool {
    WINDOWS.with_borrow(|windows| windows.window_count() + text_count < MAX_WINDOWS)
}

pub(super) fn following_source() -> Option<detached_transfer::Source> {
    WINDOWS.with_borrow(|windows| windows.entries.iter().filter(|entry| entry.can_transfer()).find_map(|entry| {
        if entry.pending.is_some() {
            entry.cancel();
            entry.view.set_status("切换前正在结束旧读取，请稍候…".into());
            return None;
        }
        Some(detached_transfer::Source::Visual(entry.id))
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
            entry.view.set_status("文字切换未完成，当前独立页面已保留。".into());
        }
    });
}

pub(super) fn transfer_from_text() -> bool {
    let target = WINDOWS.with_borrow(|windows| {
        let main = windows.main.upgrade()
            .filter(|main| detached_transfer::can_transfer(main) && main.get_can_detach_visual())?;
        Some((windows.displayed(&main)?, main))
    });
    let Some((target, main)) = target else { return false };
    let Some(source) = super::detached_text::following_source() else { return false };
    if WINDOWS.with_borrow_mut(|windows| windows.open_window(&main, target, Some(Transfer::new(source)))).is_err() {
        source.report_failure();
    }
    true
}

#[cfg(test)]
mod tests {
    use super::{page_number, valid_viewport};

    #[test]
    fn task_view_accepts_only_finite_normalized_centers_and_supported_zoom_levels() {
        assert!(valid_viewport(-1, 0.5, 0.5));
        assert!(valid_viewport(8, 0.21, 0.82));
        assert!(!valid_viewport(9, 0.5, 0.5));
        assert!(!valid_viewport(2, f32::NAN, 0.5));
        assert!(!valid_viewport(4, 0.5, -0.1));
    }

    #[test]
    fn accepts_only_an_existing_physical_page() {
        assert_eq!(page_number("03", 3), Some(3));
        for invalid in ["", "0", "4", "+2", " 2", "２", "00000002"] {
            assert_eq!(page_number(invalid, 3), None, "{invalid:?}");
        }
    }
}
