use super::{
    advanced_conditions, history_tasks, index_workspace::{self, Action}, owned_client::RejectedCommand,
    post, public_filters, require, resolve_scan_location, scan_conditions, AdvancedConditionsWindow,
    AdvancedDraft, Command, InputIndex, InputIndexColumn, InputIndexPointerPress, InputIndexRow, Peer, Policy, Result, SearchInput, SearchWindow, State,
};
use serde_json::Value;
use slint::{ComponentHandle, Model, ModelRc, Timer, TimerMode, VecModel};
use std::{
    cell::{Cell, RefCell}, cmp::Ordering as Comparison, path::Path, rc::Rc,
    sync::{atomic::{AtomicBool, Ordering}, mpsc::SyncSender, Arc}, time::Duration,
};
use windows::{core::PCWSTR, Win32::Globalization::{CompareStringEx, COMPARE_STRING_FLAGS, CSTR_EQUAL, CSTR_GREATER_THAN, CSTR_LESS_THAN}};

const OFF: &str = "输入预查默认关闭，不保存任务或替换正式结果。";
const CLOSED: &str = "输入预查已关闭，原正式任务与结果保留。";
const SELECT: &str = "请先在当前工作区明确选用本机索引。";
const DYNAMIC: &str = "请点击“更新范围并预查”；位置变化后需重新预查。";
const DYNAMIC_CANCELED: &str = "动态范围预查未开始；已取消准备查找位置。";
const ACTIVE_SCAN: &str = "正式扫描仍在进行，输入预查暂缓，避免重复读取来源。";
const SUSPENDED: &str = "当前工作区暂不预查；原正式任务和结果不变。";

pub(super) fn picker_owner_press(window: &slint::Window, view: InputIndex<'_>, x: f32, y: f32) {
    if !view.get_picker_open() { return; }
    let size = window.size().to_logical(window.scale_factor());
    view.set_picker_press(InputIndexPointerPress {
        x, y, width: size.width, height: size.height,
        sequence: view.get_picker_press().sequence.wrapping_add(1),
    });
    // Finish the picker's close before Slint 1.19 hit-tests the original owner press.
    slint::private_unstable_api::re_exports::WindowInner::from_pub(window).ensure_tree_instantiated();
}

struct Request {
    input: SearchInput,
    dynamic: bool,
    selection: String,
    cancel: Arc<AtomicBool>,
}

pub(super) struct Work {
    request: Option<Request>,
    slot: Arc<AtomicBool>,
}

impl Drop for Work {
    fn drop(&mut self) { self.slot.store(false, Ordering::Release); }
}

pub(super) fn publish_catalog(index: &mut index_workspace::Workspace, weak: &slint::Weak<SearchWindow>) {
    let state = index.input_catalog();
    let open_picker = index.take_picker_ready();
    let rows = index.manager_rows();
    let manager_available = index.manager_available();
    let needs_reconcile = index.needs_reconcile();
    let (manager_state, operation) = index.manager_status();
    post(weak, move |ui| {
        let view = ui.global::<InputIndex>();
        view.set_status(state.status.into());
        if open_picker { view.set_choices(ModelRc::new(VecModel::from(state.choices))); }
        view.set_can_choose(state.can_choose);
        view.set_can_manage(state.can_manage);
        view.set_can_disable(state.can_disable);
        ui.set_input_index_selection(state.selection_key.into());
        ui.invoke_input_index_catalog_ready(open_picker);
        ui.set_index_manager_rows(ModelRc::new(VecModel::from(rows)));
        ui.set_index_manager_available(manager_available);
        ui.set_index_needs_reconcile(needs_reconcile);
        ui.set_index_manager_state(manager_state.into());
        ui.set_index_manager_operation(operation.into());
        ui.invoke_sync_index_manager();
    });
}

fn confirmed_failure(error: &(dyn std::error::Error + 'static), cancel: &AtomicBool) -> bool {
    if let Some(error) = error.downcast_ref::<RejectedCommand>() {
        return !matches!(error.code.as_str(), "ReadCleanupFailed" | "ProtocolMismatch");
    }
    cancel.load(Ordering::Acquire) && error.to_string() == "已取消读取。"
}

fn read_location(peer: &mut Peer, command: &str, payload: Value, cancel: &AtomicBool, uncertain: &mut bool) -> Result<Value> {
    require(!cancel.load(Ordering::Acquire), "已取消读取。")?;
    peer.read_index_locations(command, payload, cancel).inspect_err(|error| {
        *uncertain |= !confirmed_failure(error.as_ref(), cancel);
    })
}

fn prepare_request(state: &State, input: &SearchInput, dynamic: bool, peer: &mut Peer, root: &Path, policy: &Policy,
    cancel: &AtomicBool, uncertain: &mut bool,
) -> Result<Value> {
    require(state.active.is_none() && state.conditions_valid, "请先完成当前扫描或重新确认查找条件。")?;
    require(dynamic == (state.live_form.is_some() || state.may_read_dynamic_locations()), DYNAMIC)?;
    require(input.body.enabled && !input.rules.has_active_rules()
        && matches!(input.body.body(), scan_conditions::Body::Words(words) if !words.is_empty()),
        "输入预查只支持普通文件、即时计数的临时词语；其他条件请使用正式扫描。")?;
    require(input.advanced.filter_readers.is_empty() && input.advanced.converter_readers.is_empty(),
        "指定外部读取器的搜索不能使用内置正文索引预查，未切换读取器。")?;
    let (_, scope) = resolve_scan_location(state, root, policy, input,
        |command, payload| read_location(peer, command, payload, cancel, uncertain))?;
    let mut request = input.request(&scope, Vec::new())?;
    request["processingStrategy"] = "Immediate".into();
    if let Some(fields) = request.as_object_mut() { fields.remove("deferMatchCounts"); }
    let restored = state.live_form.as_ref().map(|form| form.locations.clone()).or_else(|| {
        (dynamic && state.previous_form.is_some()).then(||
            history_tasks::LiveLocations::new(state.dynamic_locations.definition(), Value::Null))
    });
    if let Some(restored) = restored {
        let request = history_tasks::normalize(&mut |command, payload| peer.call(command, payload), &request)?;
        return restored.resolve(|command, payload| read_location(peer, command, payload, cancel, uncertain), request, root, policy);
    }
    if state.previous_form.is_none() {
        let request = super::common_exclusions::apply(&state.common_exclusions, request)?;
        public_filters::prepare_locations(request, &state.dynamic_locations.definition(), root, policy,
            |command, payload| read_location(peer, command, payload, cancel, uncertain))
    } else { Ok(request) }
}

impl Work {
    pub(super) fn run(mut self, state: &mut State, peer: &mut Peer, root: &Path, policy: &Policy,
        weak: &slint::Weak<SearchWindow>,
    ) {
        let Some(Request { input, dynamic, selection, cancel }) = self.request.take() else {
            if state.index.running() { return; }
            if let Err(error) = state.index.refresh_input_state(peer, root) {
                let message = format!("索引状态尚未核对；普通扫描可独立使用。 {error}");
                post(weak, move |ui| {
                    ui.global::<InputIndex>().set_status(message.into());
                    ui.invoke_sync_input_index();
                });
            } else { publish_catalog(&mut state.index, weak); }
            return;
        };
        let index_busy = state.index.running();
        if index_busy || cancel.load(Ordering::Acquire) {
            post(weak, move |ui| {
                if dynamic { ui.invoke_finish_input_index_preparation(); }
                if index_busy && !cancel.load(Ordering::Acquire) {
                    show_message(&ui, "请先等待当前索引操作结束。", Vec::new());
                }
            });
            return;
        }
        let mut preparing = dynamic;
        let mut uncertain = false;
        let result = (|| {
            state.index.refresh_input_state(peer, root)?;
            if state.index.input_catalog().selection_key != selection { return Ok(None); }
            let request = prepare_request(state, &input, dynamic, peer, root, policy, &cancel, &mut uncertain)?;
            if cancel.load(Ordering::Acquire) { return Ok(None); }
            let stamp = cancel.clone();
            preparing = false;
            post(weak, move |ui| {
                if dynamic { ui.invoke_finish_input_index_preparation(); }
                if !stamp.load(Ordering::Acquire) {
                    show_message(&ui, "正在核对当前来源，预查不写入正式任务历史。", Vec::new());
                }
            });
            state.index.query_input(peer, root, request, &selection, &cancel).inspect_err(|error| {
                uncertain |= !confirmed_failure(error.as_ref(), &cancel);
            })
        })().map_err(|error| error.to_string());
        publish_catalog(&mut state.index, weak);
        post(weak, move |ui| {
            if preparing { ui.invoke_finish_input_index_preparation(); }
            if uncertain {
                ui.invoke_fault_input_index("预查资源状态无法确认，本次已停用。".into());
                return;
            }
            if cancel.load(Ordering::Acquire) { return; }
            match result {
                Ok(Some(value)) => show_message(&ui, &value.message, value.rows),
                Ok(None) => show_message(&ui, "选用的索引已变化，请重新确认当前索引。", Vec::new()),
                Err(error) if preparing => {
                    ui.set_status(error.as_str().into());
                    show_message(&ui, &format!("动态范围预查未开始；{error}"), Vec::new());
                }
                Err(error) => show_message(&ui, &format!("预查未完成，请调整范围或正式扫描。 {error}"), Vec::new()),
            }
        });
    }
}

fn show_message(ui: &SearchWindow, message: &str, rows: Vec<InputIndexRow>) {
    let view = ui.global::<InputIndex>();
    view.set_message(message.into());
    let rows = ModelRc::new(VecModel::from(rows));
    view.set_selected_row(-1);
    view.set_sort_column(-1);
    view.set_sort_descending(false);
    view.set_display_rows(rows.clone());
    view.set_rows(rows);
    ui.invoke_sync_input_index();
}

fn sort_preview_rows(rows: impl Iterator<Item = InputIndexRow>, column: i32, descending: bool) -> Vec<InputIndexRow> {
    let mut entries = rows.map(|row| {
        // The WPF grid binds the three displayed strings, including formatted match counts.
        let key = match column {
            0 => &row.path,
            1 => &row.match_text,
            _ => &row.state,
        }.as_str().encode_utf16().collect::<Vec<_>>();
        (row, key)
    }).collect::<Vec<_>>();
    entries.sort_by(|(_, left), (_, right)| {
        let comparison = if left.is_empty() || right.is_empty() {
            left.cmp(right)
        } else {
            match unsafe { CompareStringEx(PCWSTR::null(), COMPARE_STRING_FLAGS(0), left, right, None, None, None) } {
                CSTR_LESS_THAN => Comparison::Less,
                CSTR_EQUAL => Comparison::Equal,
                CSTR_GREATER_THAN => Comparison::Greater,
                _ => left.cmp(right),
            }
        };
        if descending { comparison.reverse() } else { comparison }
    });
    entries.into_iter().map(|(row, _)| row).collect()
}

fn resize_preview_column(columns: &mut [InputIndexColumn], index: usize, delta: f32, available: f32) {
    const MINIMUM: f32 = 20.;
    if index >= columns.len() || !delta.is_finite() || !available.is_finite() { return; }
    let fixed_width: f32 = columns.iter().map(|column| column.extent).sum();
    let star = columns.iter().position(|column| column.extent == 0.);
    let width = if star == Some(index) { (available - fixed_width).max(MINIMUM) } else { columns[index].extent };
    let delta = delta.max(MINIMUM - width);
    let apply = if let Some(star) = star {
        let star_width = (available - fixed_width).max(MINIMUM);
        if delta >= 0. {
            let mut left = delta - delta.min((available - fixed_width - star_width).max(0.));
            // With a star column present the grid takes width from columns to the right.
            for column in columns[index + 1..].iter_mut().rev().filter(|column| column.extent > column.desired) {
                let used = left.min(column.extent - column.desired);
                column.extent -= used;
                left -= used;
            }
            if star > index { left -= left.min(star_width - MINIMUM); }
            for column in columns[index + 1..].iter_mut().rev().filter(|column| column.extent > 0.) {
                let used = left.min(column.extent - MINIMUM);
                column.extent -= used;
                left -= used;
            }
            delta - left
        } else {
            let mut left = -delta;
            for column in columns[index + 1..].iter_mut().filter(|column| column.extent > 0.) {
                let used = left.min((column.desired - column.extent).max(0.));
                column.extent += used;
                left -= used;
            }
            if star > index { left = 0.; }
            if let Some(column) = columns[index + 1..].iter_mut().find(|column| column.extent > 0.) {
                column.extent += left;
                left = 0.;
            }
            if star == index { delta + left } else { delta }
        }
    } else { delta };
    if star != Some(index) && apply != 0. {
        columns[index].extent = width + apply;
        columns[index].desired = columns[index].extent;
    }
}

#[derive(PartialEq, Eq)]
struct AdvancedInput {
    filters: scan_conditions::Draft,
    scope: scan_conditions::BodyScope,
    recursive: bool,
}

impl AdvancedInput {
    fn read(view: &AdvancedDraft<'_>) -> Self {
        let mut filters = scan_conditions::Draft::default();
        advanced_conditions::read_fields(view, &mut filters);
        Self {
            filters,
            scope: advanced_conditions::read_body_scope(view),
            recursive: view.get_include_subfolders(),
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Preparation {
    Idle,
    Scheduled,
    Reading,
    Cancelling,
}

struct Preview {
    main: slint::Weak<SearchWindow>,
    advanced: slint::Weak<AdvancedConditionsWindow>,
    sender: SyncSender<Command>,
    debounce: Timer,
    poll: Timer,
    slot: Arc<AtomicBool>,
    current: RefCell<Option<Arc<AtomicBool>>>,
    preparation: Cell<Preparation>,
    chooser: Cell<Option<bool>>,
    advanced_input: RefCell<Option<AdvancedInput>>,
}

impl Preview {
    fn send(&self, request: Option<Request>) -> bool {
        if self.slot.swap(true, Ordering::AcqRel) { return false; }
        self.sender.try_send(Command::InputIndex(Work { request, slot: self.slot.clone() })).is_ok()
    }

    fn nested(&self) -> bool {
        self.advanced.upgrade().is_some_and(|window| window.window().is_visible())
    }

    fn available(&self, ui: &SearchWindow) -> bool {
        ui.get_ready() && ui.get_section() == 0 && ui.window().is_visible() && !ui.get_busy()
            && !ui.get_input_index_hidden() && !ui.get_body_composing()
            && !ui.get_exit_preparing() && !ui.get_exit_pending() && !ui.get_index_running()
            && ui.get_location_list_read_kind() < 0 && !ui.get_dynamic_reading()
    }

    fn send_choice(&self, ui: &SearchWindow, action: Action) -> bool {
        // Catalog work keeps the preview until the Host confirms a different selection.
        self.available(ui) && !ui.get_scanning() && self.sender.try_send(Command::Index(action, None)).is_ok()
    }

    fn clear_pending(&self, ui: &SearchWindow) {
        self.debounce.stop();
        if let Some(cancel) = self.current.borrow_mut().take() { cancel.store(true, Ordering::Release); }
        if self.preparation.get() == Preparation::Scheduled { self.finish_preparation(ui); }
    }

    fn finish_preparation(&self, ui: &SearchWindow) {
        let cancelled = self.preparation.replace(Preparation::Idle) == Preparation::Cancelling;
        ui.set_input_index_preparing(false);
        if cancelled && self.available(ui) && ui.get_input_index_dynamic()
            && ui.global::<InputIndex>().get_enabled() && self.current.borrow().is_none() {
            show_message(ui, DYNAMIC_CANCELED, Vec::new());
        }
    }

    fn cancel_preparation(&self, ui: &SearchWindow) {
        match self.preparation.get() {
            Preparation::Scheduled => {
                self.clear_pending(ui);
                show_message(ui, DYNAMIC_CANCELED, Vec::new());
            }
            Preparation::Reading => {
                self.preparation.set(Preparation::Cancelling);
                self.clear_pending(ui);
            }
            Preparation::Idle | Preparation::Cancelling => {}
        }
    }

    fn close_picker(&self, ui: &SearchWindow) {
        self.chooser.set(None);
        let view = ui.global::<InputIndex>();
        view.set_picker_dismiss(view.get_picker_dismiss().wrapping_add(1));
        view.set_picker_open(false);
        if let Some(advanced) = self.advanced.upgrade() {
            let view = advanced.global::<InputIndex>();
            view.set_picker_dismiss(view.get_picker_dismiss().wrapping_add(1));
            view.set_picker_open(false);
        }
    }

    fn advanced_input(&self, ui: &SearchWindow) -> AdvancedInput {
        if let Some(dialog) = self.advanced.upgrade().filter(|window| window.window().is_visible()) {
            AdvancedInput::read(&dialog.global::<AdvancedDraft>())
        } else {
            AdvancedInput::read(&ui.global::<AdvancedDraft>())
        }
    }

    fn refresh_advanced(self: &Rc<Self>, ui: &SearchWindow) {
        if !ui.global::<InputIndex>().get_enabled() { return; }
        // The same draft may be copied between windows while its change callbacks are queued.
        let changed = self.advanced_input.borrow().as_ref() != Some(&self.advanced_input(ui));
        if changed { self.refresh(ui, false); }
    }

    fn refresh(self: &Rc<Self>, ui: &SearchWindow, force_dynamic: bool) {
        if force_dynamic && self.preparation.get() != Preparation::Idle { return; }
        if self.preparation.get() == Preparation::Cancelling {
            self.preparation.set(Preparation::Reading);
        }
        self.clear_pending(ui);
        let view = ui.global::<InputIndex>();
        if !view.get_enabled() { return; }
        self.advanced_input.replace(Some(self.advanced_input(ui)));
        let message = if !self.available(ui) || !ui.get_conditions_valid() {
            Some(SUSPENDED)
        } else if ui.get_scanning() {
            Some(ACTIVE_SCAN)
        } else if !ui.get_result_scope_label().is_empty() {
            Some("查找位置来自已固定的结果范围。")
        } else if ui.get_input_index_selection().is_empty() {
            Some(SELECT)
        } else if ui.get_input_index_dynamic() != force_dynamic {
            Some(DYNAMIC)
        } else { None };
        if let Some(message) = message { show_message(ui, message, Vec::new()); return; }
        let cancel = Arc::new(AtomicBool::new(false));
        *self.current.borrow_mut() = Some(cancel.clone());
        if force_dynamic {
            self.preparation.set(Preparation::Scheduled);
            ui.set_input_index_preparing(true);
        }
        let message = if force_dynamic { "正在准备动态位置范围；本次预查只使用读取/展开时冻结的范围。" }
            else { "输入稳定后预查当前来源。" };
        show_message(ui, message, Vec::new());
        let delay = if force_dynamic { Duration::ZERO } else { Duration::from_millis(400) };
        self.schedule(cancel, force_dynamic, delay);
    }

    fn schedule(self: &Rc<Self>, cancel: Arc<AtomicBool>, dynamic: bool, delay: Duration) {
        let preview = Rc::downgrade(self);
        self.debounce.start(TimerMode::SingleShot, delay, move || {
            let Some(preview) = preview.upgrade() else { return; };
            let Some(ui) = preview.main.upgrade() else { return; };
            if cancel.load(Ordering::Acquire) { return; }
            if !preview.available(&ui) || ui.get_scanning() {
                preview.clear_pending(&ui);
                return;
            }
            let mut input = SearchInput::from_ui(&ui);
            if let Some(advanced) = preview.advanced.upgrade().filter(|window| window.window().is_visible()) {
                let view = advanced.global::<AdvancedDraft>();
                advanced_conditions::read_fields(&view, &mut input.advanced);
                input.body.scope = advanced_conditions::read_body_scope(&view);
                input.recursive = view.get_include_subfolders();
            }
            if preview.send(Some(Request { input, dynamic, selection: ui.get_input_index_selection().into(), cancel: cancel.clone() })) {
                if dynamic { preview.preparation.set(Preparation::Reading); }
            } else {
                preview.schedule(cancel.clone(), dynamic, Duration::from_millis(60));
            }
        });
    }

    fn sync(&self, ui: &SearchWindow) {
        let Some(advanced) = self.advanced.upgrade() else { return; };
        let main = ui.global::<InputIndex>();
        let view = advanced.global::<InputIndex>();
        view.set_enabled(main.get_enabled());
        view.set_expanded(main.get_expanded());
        view.set_status(main.get_status());
        view.set_message(main.get_message());
        view.set_rows(main.get_rows());
        view.set_display_rows(main.get_display_rows());
        view.set_columns(main.get_columns());
        view.set_sort_column(main.get_sort_column());
        view.set_sort_descending(main.get_sort_descending());
        view.set_selected_row(main.get_selected_row());
        view.set_choices(main.get_choices());
        view.set_can_toggle(main.get_can_toggle());
        view.set_can_choose(main.get_can_choose());
        view.set_can_manage(main.get_can_manage());
        view.set_can_disable(main.get_can_disable());
    }
}

pub(super) fn wire(ui: &SearchWindow, advanced: &AdvancedConditionsWindow, sender: &SyncSender<Command>) {
    let preview = Rc::new(Preview { main: ui.as_weak(), advanced: advanced.as_weak(), sender: sender.clone(),
        debounce: Timer::default(), poll: Timer::default(), slot: Arc::new(AtomicBool::new(false)),
        current: RefCell::new(None), preparation: Cell::new(Preparation::Idle),
        chooser: Cell::new(None), advanced_input: RefCell::new(None) });
    let owner = preview.clone();
    ui.on_sync_input_index(move || { if let Some(ui) = owner.main.upgrade() { owner.sync(&ui); } });
    let grid = ui.global::<InputIndex>();
    grid.set_message(OFF.into());
    grid.set_columns(ModelRc::new(VecModel::from(vec![
        InputIndexColumn { field: 0, extent: 0., desired: 0. },
        InputIndexColumn { field: 1, extent: 110., desired: 110. },
        InputIndexColumn { field: 2, extent: 160., desired: 160. },
    ])));
    preview.sync(ui);

    let owner = preview.clone();
    ui.on_refresh_input_index(move || {
        if let Some(ui) = owner.main.upgrade() {
            if ui.get_section() != 0 || !ui.window().is_visible() || ui.get_input_index_hidden() { owner.close_picker(&ui); }
            owner.refresh(&ui, false);
        }
    });
    let owner = preview.clone();
    ui.on_suspend_input_index(move || {
        if let Some(ui) = owner.main.upgrade() { owner.clear_pending(&ui); }
    });
    let owner = preview.clone();
    ui.on_refresh_dynamic_index(move || {
        if let Some(ui) = owner.main.upgrade() { owner.refresh(&ui, true); }
    });
    let owner = preview.clone();
    ui.on_cancel_dynamic_index(move || {
        if let Some(ui) = owner.main.upgrade() { owner.cancel_preparation(&ui); }
    });
    let owner = preview.clone();
    ui.on_finish_input_index_preparation(move || {
        if let Some(ui) = owner.main.upgrade() { owner.finish_preparation(&ui); }
    });
    let owner = preview.clone();
    ui.on_fault_input_index(move |message| {
        if let Some(ui) = owner.main.upgrade() {
            owner.clear_pending(&ui);
            let view = ui.global::<InputIndex>();
            view.set_enabled(false);
            view.set_can_toggle(false);
            show_message(&ui, message.as_str(), Vec::new());
        }
    });
    let owner = preview.clone();
    ui.on_input_index_catalog_ready(move |requested| {
        let Some(ui) = owner.main.upgrade() else { return; };
        owner.sync(&ui);
        if !requested { return; }
        let Some(nested) = owner.chooser.take() else { return; };
        let owner = owner.clone();
        Timer::single_shot(Duration::ZERO, move || {
            let Some(ui) = owner.main.upgrade().filter(|ui| owner.available(ui)) else { return; };
            if nested != owner.nested() { return; }
            if let Some(advanced) = owner.advanced.upgrade().filter(|window| nested && window.window().is_visible()) {
                let view = advanced.global::<InputIndex>();
                view.set_picker_request(view.get_picker_request().wrapping_add(1));
            } else if !nested && ui.get_more_conditions_inline() && !ui.get_owned_dialog_open() {
                let view = ui.global::<InputIndex>();
                view.set_picker_request(view.get_picker_request().wrapping_add(1));
            }
        });
    });

    for (view, nested) in [(ui.global::<InputIndex>(), false), (advanced.global::<InputIndex>(), true)] {
        let owner = preview.clone();
        view.on_sort(move |column| {
            let Some(ui) = owner.main.upgrade().filter(|_| (0..3).contains(&column)) else { return; };
            let grid = ui.global::<InputIndex>();
            let descending = grid.get_sort_column() == column && !grid.get_sort_descending();
            let selected = usize::try_from(grid.get_selected_row()).ok()
                .and_then(|index| grid.get_display_rows().row_data(index)).map(|row| row.path);
            let rows = sort_preview_rows(grid.get_rows().iter(), column, descending);
            let new_selection = selected.and_then(|path| rows.iter().position(|row| row.path == path))
                .map_or(-1, |index| index as i32);
            grid.set_display_rows(ModelRc::new(VecModel::from(rows)));
            grid.set_sort_column(column);
            grid.set_sort_descending(descending);
            grid.set_selected_row(new_selection);
            owner.sync(&ui);
        });
        let owner = preview.clone();
        view.on_move_column(move |from, to| {
            let Some(ui) = owner.main.upgrade() else { return; };
            let grid = ui.global::<InputIndex>();
            let mut columns = grid.get_columns().iter().collect::<Vec<_>>();
            let (Ok(from), Ok(to)) = (usize::try_from(from), usize::try_from(to)) else { return; };
            if from == to || from >= columns.len() || to >= columns.len() { return; }
            let column = columns.remove(from);
            columns.insert(to, column);
            grid.set_columns(ModelRc::new(VecModel::from(columns)));
            owner.sync(&ui);
        });
        let owner = preview.clone();
        view.on_resize_column(move |column, delta, available| {
            let (Some(ui), Ok(column)) = (owner.main.upgrade(), usize::try_from(column)) else { return; };
            let model = ui.global::<InputIndex>().get_columns();
            let mut columns = model.iter().collect::<Vec<_>>();
            resize_preview_column(&mut columns, column, delta, available);
            for (index, column) in columns.into_iter().enumerate() {
                if model.row_data(index).as_ref() != Some(&column) { model.set_row_data(index, column); }
            }
        });
        let owner = preview.clone();
        view.on_select_row(move |row| {
            let Some(ui) = owner.main.upgrade() else { return; };
            let grid = ui.global::<InputIndex>();
            if (0..grid.get_display_rows().row_count() as i32).contains(&row) {
                grid.set_selected_row(row);
                owner.sync(&ui);
            }
        });
        let owner = preview.clone();
        view.on_toggle(move |enabled| {
            if let Some(ui) = owner.main.upgrade() {
                let view = ui.global::<InputIndex>();
                if !view.get_can_toggle() { return; }
                view.set_enabled(enabled);
                if enabled { view.set_expanded(true); owner.sync(&ui); owner.refresh(&ui, false); }
                else { owner.clear_pending(&ui); show_message(&ui, CLOSED, Vec::new()); }
            }
        });
        let owner = preview.clone();
        view.on_expansion_changed(move |expanded| {
            if let Some(ui) = owner.main.upgrade() {
                ui.global::<InputIndex>().set_expanded(expanded);
                owner.sync(&ui);
            }
        });
        let owner = preview.clone();
        view.on_choose(move || {
            let Some(ui) = owner.main.upgrade() else { return; };
            let view = ui.global::<InputIndex>();
            if !view.get_can_choose() { return; }
            if owner.send_choice(&ui, Action::Choose) {
                owner.chooser.set(Some(nested));
                view.set_can_choose(false);
            } else {
                view.set_status("请先等待当前索引操作结束。".into());
            }
            owner.sync(&ui);
        });
        let owner = preview.clone();
        let advanced = advanced.as_weak();
        view.on_apply(move || {
            use slint::Model;
            let Some(ui) = owner.main.upgrade().filter(|ui| owner.available(ui)) else {
                return "请先等待当前索引操作结束。".into();
            };
            let choices = if nested {
                let Some(dialog) = advanced.upgrade().filter(|dialog| dialog.window().is_visible()) else {
                    return "请重新打开索引选择。".into();
                };
                dialog.global::<InputIndex>().get_choices()
            } else { ui.global::<InputIndex>().get_choices() };
            let ids = choices.iter().filter(|choice| choice.selectable && choice.checked)
                .map(|choice| String::from(choice.id)).collect::<Vec<_>>();
            if !(1..=8).contains(&ids.len()) { return "请选择一至八个索引。".into(); }
            if owner.send_choice(&ui, Action::SelectMany(ids)) { "".into() }
            else { "请先等待当前索引操作结束。".into() }
        });
        let owner = preview.clone();
        view.on_disable(move || {
            if let Some(ui) = owner.main.upgrade() { super::submit(&ui, &owner.sender, Command::Index(Action::Disable, None)); }
        });
    }

    let owner = preview.clone();
    ui.global::<AdvancedDraft>().on_preview_input_changed(move || {
        if let Some(ui) = owner.main.upgrade().filter(|_| !owner.nested()) { owner.refresh_advanced(&ui); }
    });
    let owner = preview.clone();
    advanced.global::<AdvancedDraft>().on_preview_input_changed(move || {
        if let Some(ui) = owner.main.upgrade().filter(|_| owner.nested()) { owner.refresh_advanced(&ui); }
    });
    let owner = Rc::downgrade(&preview);
    preview.poll.start(TimerMode::Repeated, Duration::from_secs(2), move || {
        let Some(owner) = owner.upgrade() else { return; };
        let Some(ui) = owner.main.upgrade() else { return; };
        if owner.available(&ui) && (ui.get_more_conditions_inline() || owner.nested())
            && (ui.global::<InputIndex>().get_enabled() || !ui.get_input_index_selection().is_empty()
                || ui.global::<InputIndex>().get_status().starts_with("索引状态尚未核对")) {
            owner.send(None);
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn preview_sort_uses_displayed_counts_in_both_directions() {
        let rows = [
            InputIndexRow { path: "beta".into(), match_text: "命中 2".into(), state: "已读".into() },
            InputIndexRow { path: "alpha".into(), match_text: "命中 10".into(), state: "已读".into() },
        ];
        assert_eq!(sort_preview_rows(rows.iter().cloned(), 1, false)[0].path, "alpha");
        assert_eq!(sort_preview_rows(rows.iter().cloned(), 1, true)[0].path, "beta");
        assert_eq!(sort_preview_rows(rows.iter().cloned(), 2, false)[0].path, "beta");
    }

    #[test]
    fn preview_column_drag_rebalances_only_columns_to_its_right() {
        let mut columns = [
            InputIndexColumn { field: 0, extent: 0., desired: 0. },
            InputIndexColumn { field: 1, extent: 110., desired: 110. },
            InputIndexColumn { field: 2, extent: 160., desired: 160. },
        ];
        resize_preview_column(&mut columns, 1, 32., 450.);
        assert_eq!(columns.each_ref().map(|column| column.extent), [0., 142., 128.]);
        resize_preview_column(&mut columns, 1, -32., 450.);
        assert_eq!(columns.each_ref().map(|column| column.extent), [0., 110., 160.]);
        columns.swap(0, 1);
        resize_preview_column(&mut columns, 0, 24., 450.);
        assert_eq!(columns.each_ref().map(|column| column.extent), [134., 0., 160.]);
    }
}
