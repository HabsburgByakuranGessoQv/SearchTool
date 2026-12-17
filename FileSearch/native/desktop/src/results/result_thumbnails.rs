use super::{desktop_shell, post, preview_visual, require, result_page::{Item, Page}, result_query::Query,
    Command, Peer, Result, SearchWindow, State, ThumbnailCard, ThumbnailChoice, ThumbnailGalleryWindow, ThumbnailScopeWindow};
use serde_json::Value;
use slint::{ComponentHandle, Model, ModelRc, Rgba8Pixel, SharedPixelBuffer, VecModel};
use std::{collections::VecDeque, sync::{Arc, Mutex, mpsc, atomic::{AtomicBool, Ordering}}};

const GROUP: usize = 12;
const MAX_TARGETS: usize = 100;
const RETURN_PAGES: usize = 32;
const INVALID_RANGE: &str = "结果或选中项目已变化，请重新打开缩略图范围。";
const INVALID_PAGE: &str = "画廊固定结果页无法确认，未移动原游标；请重试或刷新原结果后重新打开。";

#[derive(Clone, Default)]
pub(super) struct Source {
    kind: Option<preview_visual::Kind>,
    unavailable: Option<&'static str>,
}

impl Source {
    pub(super) fn from_row(row: &Value, path: &str) -> Self {
        let kind = preview_visual::Kind::from_name(path);
        let unavailable = if row["isDirectory"] == true { Some("文件夹不提供缩略图。") }
            else if !row["archiveMember"].is_null() || !row["mailAttachment"].is_null() { Some("本视图暂不读取容器内部文件。") }
            else if row["coverage"] == "Excluded" { Some("原结果已排除，本次不读取。") }
            else if row["provider"] == "文件校验" { Some("文件校验结果不提供缩略图。") }
            else if !row["deferredSearch"].is_null() { Some("请先完成延迟检查，再查看视觉内容。") }
            else if kind.is_none() { Some("此格式暂不支持缩略图。") }
            else { None };
        Self { kind, unavailable }
    }

    fn paged(&self) -> bool {
        matches!(self.kind, Some(preview_visual::Kind::Pdf | preview_visual::Kind::Tiff))
    }
}

#[derive(Clone)]
struct Target {
    id: String,
    seq: u64,
    name: String,
    path: String,
    source: Source,
}

impl From<&Item> for Target {
    fn from(item: &Item) -> Self {
        Self { id: item.id.clone(), seq: item.sequence, name: item.name.clone(),
            path: item.basis.display_path().into(), source: item.thumbnail.clone() }
    }
}

#[derive(Clone, Copy)]
enum Scope { Selected, Page, Filtered, Document }

impl Scope {
    const ALL: [Self; 4] = [Self::Selected, Self::Page, Self::Filtered, Self::Document];

    fn title(self) -> &'static str {
        match self {
            Self::Selected => "本页所选缩略图",
            Self::Page => "当前结果页缩略图",
            Self::Filtered => "固定筛选结果缩略图",
            Self::Document => "文件分页缩略图",
        }
    }
}

struct Choice {
    label: String,
    enabled: bool,
    detail: &'static str,
}

#[derive(Clone)]
pub(super) struct Snapshot {
    revision: String,
    job: String,
    boundary: u64,
    query: Query,
    selected: Vec<Target>,
    page: Vec<Target>,
    filtered: bool,
    unseen: bool,
}

impl Snapshot {
    pub(super) fn capture(state: &State, revision: String) -> Result<Self> {
        require(state.accepts_page(&revision), INVALID_RANGE)?;
        let unseen = state.active.as_ref().is_some_and(|active|
            state.boundary.is_some_and(|boundary| active.sequence() > boundary));
        let selected = state.selection.clipboard_items(&state.items, false)?;
        let selected = selected.into_iter().map(Target::from).collect();
        let page = state.items.iter().map(Target::from).collect();
        Ok(Self { revision, job: state.job.clone().ok_or(INVALID_RANGE)?, boundary: state.boundary.ok_or(INVALID_RANGE)?,
            query: state.query.clone(), selected, page, filtered: !state.query.has_marks() || state.query.mark_boundary().is_some(), unseen })
    }

    fn choice(&self, scope: Scope) -> Choice {
        let (label, enabled, detail) = match scope {
            Scope::Selected => {
                let n = self.selected.len();
                (format!("本页所选（{n} 项）"), (1..=MAX_TARGETS).contains(&n),
                    match n { 0 => "请先在当前结果页选择文件。", 1..=MAX_TARGETS => "仅本页已选，每组12张；图片和PDF首页可预览，其他项目显示原因。", _ => "本页所选最多支持100项。" })
            }
            Scope::Page => {
                let n = self.page.len();
                (format!("当前结果页（{n} 项）"), (1..=MAX_TARGETS).contains(&n),
                    match n { 0 => "当前页没有结果。", 1..=MAX_TARGETS => "仅当前页，每组12张；不改变原结果选择。", _ => "当前页超过100项。" })
            }
            Scope::Filtered => (if self.unseen { "筛选后的全部结果（上次刷新时）" } else { "筛选后的全部结果" }.into(), self.filtered,
                if self.filtered { "按当前已确认的筛选与排序浏览；新结果可刷新后查看。" } else { "请等待筛选、排序或结果统计完成。" }),
            Scope::Document => {
                let choice = match self.selected.as_slice() { [target] if target.source.paged() => Some(&target.source), _ => None };
                let enabled = choice.is_some_and(|source| source.unavailable.is_none());
                ("当前文件各页".into(), enabled, choice.and_then(|source| source.unavailable).unwrap_or(if enabled {
                    "按所选 PDF 或 TIFF 原文件浏览，每组最多12页。"
                } else { "请选择一个支持分页预览的 PDF 或 TIFF 文件。" }))
            }
        };
        Choice { label, enabled, detail }
    }

    fn is_current(&self, root: &SearchWindow) -> bool {
        root.get_section() == 0 && root.get_page_revision().as_str() == self.revision &&
            !root.get_exit_pending() && !root.get_exit_preparing() &&
            root.get_results().iter().filter(|row| row.checked).map(|row| row.key.to_string())
                .eq(self.selected.iter().map(|item| item.id.clone()))
    }
}

#[derive(Clone, Copy)]
enum Move { First, Previous, Next, Retry, Jump(usize) }

#[derive(Clone)]
struct Anchor {
    cursor: Option<String>,
    offset: u64,
    order: Vec<(String, u64)>,
}

#[derive(Default)]
struct Pager {
    previous: VecDeque<Anchor>,
    cursor: Option<Anchor>,
    next: Option<String>,
    total: Option<u64>,
}

fn stopped(cancel: &AtomicBool) -> bool { cancel.load(Ordering::Acquire) }

impl Pager {
    fn read(&mut self, job: &str, boundary: u64, query: &Query, direction: Move, cancel: &AtomicBool,
        read: impl FnOnce(Value) -> Result<Value>) -> Result<Vec<Target>> {
        let first = || Anchor { cursor: None, offset: 0, order: Vec::new() };
        let anchor = match direction {
            Move::First => first(),
            Move::Retry => self.cursor.clone().unwrap_or_else(first),
            Move::Previous => self.previous.back().cloned().ok_or(INVALID_PAGE)?,
            Move::Next => {
                let current = self.cursor.as_ref().ok_or(INVALID_PAGE)?;
                Anchor { cursor: Some(self.next.clone().ok_or(INVALID_PAGE)?),
                    offset: current.offset.checked_add(current.order.len() as u64).ok_or(INVALID_PAGE)?, order: Vec::new() }
            }
            Move::Jump(_) => return Err(INVALID_PAGE.into()),
        };
        require(!stopped(cancel), "已停止读取。")?;
        let response = read(query.request(job, Some(boundary), anchor.cursor.as_deref(), GROUP))?;
        require(!stopped(cancel), "已停止读取。")?;
        query.validate_rows(&response)?;
        let page = Page::parse(&response, job, Some(boundary), anchor.cursor.as_deref(), GROUP)?;
        let end = anchor.offset.checked_add(page.items.len() as u64).ok_or(INVALID_PAGE)?;
        require(self.total.is_none_or(|old| old == page.total) && end <= page.total &&
            (if let Some(cursor) = &page.next {
                !page.items.is_empty() && end < page.total && cursor.len() <= 65536
            } else { end == page.total }), INVALID_PAGE)?;
        let order: Vec<_> = page.items.iter().map(|item| (item.id.clone(), item.sequence)).collect();
        if let Some(current) = &self.cursor {
            match direction {
                Move::Previous => require(order == anchor.order && page.next == current.cursor &&
                    order.iter().all(|item| !current.order.contains(item)), INVALID_PAGE)?,
                Move::Next => require(order.iter().all(|item| !current.order.contains(item)) &&
                    page.next.as_ref().is_none_or(|cursor| self.previous.iter().all(|saved| saved.cursor.as_ref() != Some(cursor))
                        && current.cursor.as_ref() != Some(cursor)), INVALID_PAGE)?,
                Move::Retry => require(order == current.order && page.next == self.next, INVALID_PAGE)?,
                _ => (),
            }
        }
        match direction {
            Move::First => self.previous.clear(),
            Move::Next => if let Some(previous) = self.cursor.take() {
                self.previous.push_back(previous);
                if self.previous.len() > RETURN_PAGES { self.previous.pop_front(); }
            },
            Move::Previous => { self.previous.pop_back(); }
            _ => (),
        }
        self.cursor = Some(Anchor { order, ..anchor });
        self.total = Some(page.total);
        self.next = page.next;
        Ok(page.items.iter().map(Target::from).collect())
    }
}

struct Gallery {
    snapshot: Snapshot,
    scope: Scope,
    pager: Pager,
    document: Option<(preview_visual::Session, usize)>,
    group: usize,
}

impl Gallery {
    fn new(snapshot: Snapshot, scope: Scope) -> Self {
        Self { snapshot, scope, pager: Pager::default(), document: None, group: 0 }
    }

    fn total(&self) -> usize {
        match self.scope {
            Scope::Selected => self.snapshot.selected.len(),
            Scope::Page => self.snapshot.page.len(),
            Scope::Document => self.document.as_ref().map_or(0, |(_, count)| *count),
            Scope::Filtered => 0,
        }
    }

    fn move_to(&mut self, direction: Move) -> Result<()> {
        let group = match direction {
            Move::First => 0,
            Move::Next => self.group + 1,
            Move::Previous => self.group.checked_sub(1).ok_or(INVALID_PAGE)?,
            Move::Retry => self.group,
            Move::Jump(page) => {
                let total = self.total();
                require((1..=total).contains(&page), &format!("请输入1至{total}的页码。"))?;
                (page - 1) / GROUP
            }
        };
        if !matches!(direction, Move::Retry) { require(group < self.total().div_ceil(GROUP), INVALID_PAGE)?; }
        self.group = group;
        Ok(())
    }

    fn page(&mut self, direction: Move, peer: &mut Peer, cancel: &AtomicBool) -> Result<(Vec<Target>, Option<preview_visual::Reply>)> {
        let job = &self.snapshot.job;
        if matches!(self.scope, Scope::Filtered) {
            let targets = self.pager.read(job, self.snapshot.boundary, &self.snapshot.query, direction, cancel, |request| peer.call("page", request))?;
            return Ok((targets, None));
        }
        let mut first = None;
        if matches!(self.scope, Scope::Document) && self.document.is_none() {
            let target = self.snapshot.selected.first().ok_or(INVALID_RANGE)?;
            let mut session = preview_visual::Session::new(target.source.kind.ok_or(INVALID_RANGE)?);
            let reply = session.read(job, &target.id, target.seq, 1, |request| peer.read_visual_preview(request, cancel))?;
            let preview_visual::Reply::Page { total, .. } = &reply else { return Err("页数或来源身份无法确认，未展开分页缩略图。".into()); };
            require(!stopped(cancel), "已停止读取。")?;
            self.document = Some((session, *total as usize));
            first = Some(reply);
        }
        self.move_to(direction)?;
        let start = self.group * GROUP;
        let end = (start + GROUP).min(self.total());
        let targets = match self.scope {
            Scope::Selected => self.snapshot.selected[start..end].to_vec(),
            Scope::Page => self.snapshot.page[start..end].to_vec(),
            Scope::Document => (start + 1..=end).map(|page| {
                let mut target = self.snapshot.selected[0].clone();
                target.name = format!("{} · 第{page}页", target.name);
                target
            }).collect(),
            Scope::Filtered => unreachable!(),
        };
        Ok((targets, first))
    }

    fn read(&self, target: &Target, index: usize, peer: &mut Peer, cancel: &AtomicBool) -> Result<preview_visual::Reply> {
        let (mut session, page) = if let Some((original, _)) = &self.document {
            // Changed must never turn a fixed gallery into a current-source read.
            (original.clone(), (self.group * GROUP + index + 1) as i32)
        } else { (preview_visual::Session::new(target.source.kind.ok_or(INVALID_RANGE)?), 1) };
        session.read(&self.snapshot.job, &target.id, target.seq, page, |request| peer.read_visual_preview(request, cancel))
    }

    fn position(&self, count: usize) -> String {
        if let Some(anchor) = &self.pager.cursor {
            return format!("固定范围第{}至{}项 / {}项（可后退{}页）",
                if count == 0 { 0 } else { anchor.offset + 1 }, anchor.offset + count as u64,
                self.pager.total.unwrap_or(0), self.pager.previous.len());
        }
        format!("第{} / {}组，共{}{}", self.group + 1, self.total().div_ceil(GROUP), self.total(),
            if matches!(self.scope, Scope::Document) { "页" } else { "项" })
    }
}

#[derive(Default)]
struct Windows {
    snapshot: Option<Snapshot>,
    gallery: Option<Arc<Mutex<Gallery>>>,
    active: Option<Arc<AtomicBool>>,
    closing: bool,
    toolbar: bool,
}

#[derive(Clone)]
pub(super) struct View {
    root: slint::Weak<SearchWindow>,
    scope: slint::Weak<ThumbnailScopeWindow>,
    gallery: slint::Weak<ThumbnailGalleryWindow>,
    state: Arc<Mutex<Windows>>,
    queue: mpsc::SyncSender<Command>,
}

impl View {
    fn present_scope(&self, root: &SearchWindow, snapshot: Result<Snapshot>) {
        if let Err(error) = snapshot.and_then(|snapshot| self.show_scope(root, snapshot)) {
            root.set_status(error.to_string().into());
            self.release_root(root);
        }
    }

    fn close_scope(&self) {
        if let (Some(root), Some(scope)) = (self.root.upgrade(), self.scope.upgrade()) {
            if !scope.window().is_visible() { return; }
            self.state.lock().unwrap().snapshot = None;
            desktop_shell::hide_child_window(root.window(), scope.window());
            self.release_root(&root);
        }
    }

    fn release_root(&self, root: &SearchWindow) {
        root.set_owned_dialog_open(false);
        if self.state.lock().unwrap().toolbar { root.invoke_focus_thumbnail_entry(); }
    }

    fn show_scope(&self, root: &SearchWindow, snapshot: Snapshot) -> Result<()> {
        require(snapshot.is_current(root), INVALID_RANGE)?;
        let window = self.scope.upgrade().ok_or(INVALID_RANGE)?;
        let choices: Vec<_> = Scope::ALL.into_iter().map(|scope| snapshot.choice(scope)).collect();
        let first = choices.iter().position(|item| item.enabled).ok_or(INVALID_RANGE)?;
        window.set_dark(root.get_dark());
        window.set_ui_font(root.get_ui_font());
        window.set_choices(ModelRc::new(VecModel::from(choices.into_iter().map(|choice| ThumbnailChoice {
            label: choice.label.into(), detail: choice.detail.into(), available: choice.enabled,
        }).collect::<Vec<_>>())));
        window.set_selected(first as i32);
        self.state.lock().unwrap().snapshot = Some(snapshot);
        window.window().set_size(slint::LogicalSize::new(444., 371.));
        desktop_shell::show_window_owned_by_rounded(root.window(), root.window(), window.window())?;
        window.invoke_focus_options();
        Ok(())
    }

    fn show_gallery(&self, choice: i32) {
        let (Some(root), Some(scope), Some(window)) = (self.root.upgrade(), self.scope.upgrade(), self.gallery.upgrade()) else { return };
        if !scope.window().is_visible() { return; }
        let Some(choice) = usize::try_from(choice).ok().and_then(|index| Scope::ALL.get(index)).copied() else { return };
        let snapshot = self.state.lock().unwrap().snapshot.take();
        let Some(snapshot) = snapshot.filter(|snapshot| snapshot.choice(choice).enabled && snapshot.is_current(&root)) else {
            root.set_status(INVALID_RANGE.into());
            self.close_scope();
            return;
        };
        desktop_shell::hide_child_window(root.window(), scope.window());
        window.set_dark(root.get_dark());
        window.set_ui_font(root.get_ui_font());
        window.set_caption(choice.title().into());
        window.set_filtered(matches!(choice, Scope::Filtered));
        window.set_document(matches!(choice, Scope::Document));
        window.set_can_jump(false);
        window.set_jump_page("1".into());
        window.set_cards(ModelRc::default());
        window.set_position("".into());
        window.set_status("每组最多12张，不自动改用变化后的文件。".into());
        window.window().set_size(slint::LogicalSize::new(884., 611.));
        if let Err(error) = desktop_shell::show_window_owned_by_rounded(root.window(), root.window(), window.window()) {
            root.set_status(error.to_string().into());
            self.release_root(&root);
            return;
        }
        self.state.lock().unwrap().gallery = Some(Arc::new(Mutex::new(Gallery::new(snapshot, choice))));
        self.navigate(Move::Retry);
    }

    fn navigate(&self, direction: Move) {
        let Some(window) = self.gallery.upgrade().filter(|window| window.window().is_visible()) else { return };
        let mut state = self.state.lock().unwrap();
        if state.active.is_some() || state.closing { return; }
        let Some(gallery) = state.gallery.clone() else { return };
        let token = Arc::new(AtomicBool::new(false));
        let work = Work(Action::Read { view: self.clone(), gallery, direction, cancel: token.clone() });
        if self.queue.try_send(Command::ResultThumbnails(work)).is_err() {
            window.set_status("缩略图暂不可用，请稍后重试。".into());
            return;
        }
        state.active = Some(token);
        window.set_reading(true);
        window.set_stopping(false);
        window.set_status(if window.get_filtered() {
            "正在读取固定筛选范围；最多保留32个返回页，不累计全部结果或图片…"
        } else if window.get_document() && !window.get_can_jump() { "正在确认首页及页数…" }
        else { "正在逐项读取当前组；切组释放旧图片，返回时会重新核查来源。" }.into());
    }

    fn stop(&self, closing: bool) {
        let Some(window) = self.gallery.upgrade().filter(|window| window.window().is_visible()) else { return };
        let mut state = self.state.lock().unwrap();
        state.closing |= closing;
        if let Some(cancel) = &state.active {
            cancel.store(true, Ordering::Release);
            window.set_stopping(true);
            window.set_status(if closing { "正在取消并等待当前读取结束…" } else { "正在停止并等待读取结束…" }.into());
        } else if closing {
            drop(state);
            self.close_gallery();
        }
    }

    fn close_gallery(&self) {
        let (Some(root), Some(window)) = (self.root.upgrade(), self.gallery.upgrade()) else { return };
        if !window.window().is_visible() { return; }
        let mut state = self.state.lock().unwrap();
        state.gallery = None;
        state.closing = false;
        drop(state);
        window.set_cards(ModelRc::default());
        desktop_shell::hide_child_window(root.window(), window.window());
        self.release_root(&root);
    }

    fn update(&self, update: impl FnOnce(ThumbnailGalleryWindow) + Send + 'static) {
        let weak = self.gallery.clone();
        let _ = slint::invoke_from_event_loop(move || {
            if let Some(window) = weak.upgrade().filter(|window| window.window().is_visible()) { update(window); }
        });
    }

    fn finish(&self, message: String, previous: bool, next: bool, can_jump: bool, stopped: bool) {
        let view = self.clone();
        self.update(move |window| {
            let closing = {
                let mut state = view.state.lock().unwrap();
                state.active = None;
                state.closing
            };
            if closing { view.close_gallery(); return; }
            if stopped {
                let cards = window.get_cards();
                for (index, mut card) in cards.iter().enumerate() {
                    if card.status == "等待读取…" {
                        card.status = "未读取（已停止）。".into();
                        cards.set_row_data(index, card);
                    }
                }
            }
            window.set_status(message.into());
            window.set_previous(previous);
            window.set_next(next);
            window.set_can_jump(can_jump);
            window.set_reading(false);
            window.set_stopping(false);
        });
    }
}

pub(super) struct Work(Action);

enum Action {
    Capture { view: View, revision: String },
    Read { view: View, gallery: Arc<Mutex<Gallery>>, direction: Move, cancel: Arc<AtomicBool> },
}

impl Work {
    pub(super) fn reject(self) {
        match self.0 {
            Action::Capture { view, .. } => {
                let weak = view.root.clone();
                post(&weak, move |root| view.release_root(&root));
            }
            Action::Read { view, gallery, .. } => {
                let gallery = gallery.lock().unwrap();
                let (previous, next) = navigation(&gallery);
                view.finish("当前无法读取缩略图，请稍后重试。".into(), previous, next, gallery.document.is_some(), false);
            }
        }
    }

    pub(super) fn run(self, state: &State, peer: &mut Peer) {
        match self.0 {
            Action::Capture { view, revision } => {
                let snapshot = Snapshot::capture(state, revision).map_err(|error| error.to_string());
                let weak = view.root.clone();
                post(&weak, move |root| view.present_scope(&root, snapshot.map_err(Into::into)));
            }
            Action::Read { view, gallery, direction, cancel } => {
                let mut gallery = gallery.lock().unwrap();
                let message = match gallery.page(direction, peer, &cancel) {
                    Ok((targets, first)) => render(&view, &gallery, targets, first, peer, &cancel),
                    Err(error) if !stopped(&cancel) && matches!(direction, Move::Jump(_)) => error.to_string(),
                    Err(_) if matches!(gallery.scope, Scope::Filtered) => match (stopped(&cancel), gallery.pager.cursor.is_some()) {
                        (true, true) => "已停止切换，仍显示原来的结果；可再次切换。".into(),
                        (true, false) => "已停止读取结果，可重新读取。".into(),
                        (false, true) => "未能切换结果，仍显示原来的结果；可再次切换。".into(),
                        (false, false) => "结果读取未完成，可重新读取。".into(),
                    },
                    Err(_) if stopped(&cancel) => "本组读取已停止，保留已取得的图片；可重新读取本组或转到其他组。".into(),
                    Err(_) => "缩略图读取未完成，可重新读取本组或返回其他组。".into(),
                };
                let (previous, next) = navigation(&gallery);
                view.finish(message, previous, next, gallery.document.is_some(), stopped(&cancel));
            }
        }
    }
}

fn navigation(gallery: &Gallery) -> (bool, bool) {
    if matches!(gallery.scope, Scope::Filtered) {
        (!gallery.pager.previous.is_empty(), gallery.pager.next.is_some())
    } else { (gallery.group > 0, gallery.group + 1 < gallery.total().div_ceil(GROUP)) }
}

fn thumbnail(image: SharedPixelBuffer<Rgba8Pixel>) -> SharedPixelBuffer<Rgba8Pixel> {
    let (width, height) = (image.width(), image.height());
    let largest = width.max(height);
    if largest <= 256 { return image; }
    let scaled_width = (width * 256 / largest).max(1);
    let scaled_height = (height * 256 / largest).max(1);
    let mut scaled = SharedPixelBuffer::new(scaled_width, scaled_height);
    let source = image.as_slice();
    for (index, pixel) in scaled.make_mut_slice().iter_mut().enumerate() {
        let x = index as u32 % scaled_width;
        let y = index as u32 / scaled_width;
        *pixel = source[((y * height / scaled_height) * width + x * width / scaled_width) as usize];
    }
    scaled
}

fn render(view: &View, gallery: &Gallery, targets: Vec<Target>, mut first: Option<preview_visual::Reply>,
    peer: &mut Peer, cancel: &AtomicBool) -> String {
    let names: Vec<_> = targets.iter().map(|target| (target.name.clone(), target.path.clone())).collect();
    let position = gallery.position(targets.len());
    view.update(move |window| {
        window.set_position(position.into());
        window.set_status("正在逐项读取当前组；切组释放旧图片，返回时会重新核查来源。".into());
        window.set_cards(ModelRc::new(VecModel::from(names.into_iter().map(|(name, path)| ThumbnailCard {
            name: name.into(), path: path.into(), image: Default::default(), status: "等待读取…".into(),
        }).collect::<Vec<_>>())));
        window.invoke_reset_scroll();
    });
    for (index, target) in targets.iter().enumerate() {
        if stopped(cancel) { return "本组读取已停止，保留已取得的图片；可重新读取本组或转到其他组。".into(); }
        let (image, message) = if let Some(reason) = target.source.unavailable { (None, reason.into()) }
        else {
            match first.take().map(Ok).unwrap_or_else(|| gallery.read(target, index, peer, cancel)) {
                Ok(preview_visual::Reply::Page { page, total, image, note }) => (Some(thumbnail(image)),
                    format!("第{page} / {total}页{}", if note.is_empty() { String::new() } else { format!("；{note}") })),
                Ok(preview_visual::Reply::Changed) => (None, "文件已变化，未自动读取当前文件。请返回原结果检查。".into()),
                Ok(preview_visual::Reply::Unavailable(error)) => (None, error),
                Err(_) => (None, "缩略图读取失败；其他项目仍可查看，文字预览不受影响。".into()),
            }
        };
        if stopped(cancel) { return "本组读取已停止，保留已取得的图片；可重新读取本组或转到其他组。".into(); }
        view.update(move |window| {
            let cards = window.get_cards();
            if let Some(mut card) = cards.row_data(index) {
                card.status = message.into();
                if let Some(image) = image { card.image = slint::Image::from_rgba8(image); }
                cards.set_row_data(index, card);
            }
        });
    }
    "本组缩略图读取结束。失败/不支持项目保留原因；未执行文字检查或更改结果。".into()
}

pub(super) fn wire(root: &SearchWindow, scope: &ThumbnailScopeWindow, gallery: &ThumbnailGalleryWindow,
    queue: mpsc::SyncSender<Command>, menu_page: Arc<Mutex<super::result_shell::MenuPage>>,
) {
    let view = View { root: root.as_weak(), scope: scope.as_weak(), gallery: gallery.as_weak(), state: Arc::default(), queue };
    let capture = view.clone();
    root.on_open_thumbnails(move |toolbar| {
        let Some(root) = capture.root.upgrade() else { return };
        if root.get_owned_dialog_open() || root.get_section() != 0 || root.get_index_running() ||
            root.get_exit_pending() || root.get_exit_preparing() || root.get_page_revision().is_empty() { return; }
        let revision = root.get_page_revision().to_string();
        if !toolbar && root.get_result_menu_revision().as_str() != revision { return; }
        capture.state.lock().unwrap().toolbar = toolbar;
        root.set_owned_dialog_open(true);
        if !toolbar {
            let request = root.get_result_menu_selection_request();
            let snapshot = menu_page.lock().ok().and_then(|page| {
                let (confirmed_request, snapshot) = page.thumbnail_scope.as_ref()?;
                (*confirmed_request == request && snapshot.is_current(&root)).then(|| snapshot.clone())
            });
            if let Some(snapshot) = snapshot {
                capture.present_scope(&root, Ok(snapshot));
                return;
            }
        }
        if capture.queue.try_send(Command::ResultThumbnails(Work(Action::Capture { view: capture.clone(), revision }))).is_err() {
            capture.release_root(&root);
            root.set_status("缩略图暂不可用，请稍后重试。".into());
        }
    });
    let choose = view.clone();
    scope.on_confirm_scope(move |choice| choose.show_gallery(choice));
    let stop = view.clone();
    scope.on_cancel(move || stop.close_scope());
    let stop = view.clone();
    scope.window().on_close_requested(move || { stop.close_scope(); slint::CloseRequestResponse::KeepWindowShown });
    let step = view.clone();
    gallery.on_navigate(move |action| {
        let direction = match action { 0 => Move::Retry, 1 => Move::Previous, 2 => Move::Next, 3 => Move::First, _ => return };
        step.navigate(direction);
    });
    let step = view.clone();
    gallery.on_go_to_page(move |value| step.navigate(Move::Jump(value.parse().unwrap_or(0))));
    let stop = view.clone();
    gallery.on_stop(move || stop.stop(false));
    let stop = view.clone();
    gallery.on_close_gallery(move || stop.stop(true));
    gallery.window().on_close_requested(move || { view.stop(true); slint::CloseRequestResponse::KeepWindowShown });
    for window in [scope.window(), gallery.window()] { desktop_shell::track_window_icons(window); }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn fixed_thumbnail_navigation_preserves_cursor_after_bad_page() {
        fn page(id: &str, sequence: u64, next: Option<&str>) -> Value {
            json!({"total":2,"boundary":10,"nextCursor":next,"items":[
                {"jobId":"job","id":id,"sequence":sequence,"name":"sample.pdf","path":"C:\\fixtures\\sample.pdf",
                 "countComplete":true,"coverage":"Complete","match":"Matched","matchCount":1,"ruleResults":[]}
            ]})
        }
        let mut pager = Pager::default();
        let cancel = AtomicBool::new(false);
        let query = Query::default();
        assert_eq!(pager.read("job", 10, &query, Move::Retry, &cancel, |request| {
            assert_eq!(request["pageSize"], 12);
            assert_eq!(request["boundary"], 10);
            Ok(page("one", 1, Some("next")))
        }).unwrap()[0].id, "one");
        assert!(pager.read("job", 10, &query, Move::Next, &cancel, |_| Ok(page("one", 1, None))).is_err());
        assert!(pager.previous.is_empty());
        assert_eq!(pager.cursor.as_ref().unwrap().order[0].0, "one");
        assert_eq!(pager.read("job", 10, &query, Move::Next, &cancel, |_| Ok(page("two", 2, None))).unwrap()[0].id, "two");
        assert_eq!(pager.read("job", 10, &query, Move::Previous, &cancel, |_| Ok(page("one", 1, Some("next")))).unwrap()[0].id, "one");
        assert!(pager.previous.is_empty());
    }
}
