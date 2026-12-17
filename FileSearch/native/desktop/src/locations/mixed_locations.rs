use super::{advanced_conditions, desktop_shell, dynamic_locations, history_tasks, post, require,
    scan_conditions, scan_draft, search_scope, submit, AdvancedDraft,
    Command, MixedLocationWindow, Peer, Policy, Result, SearchWindow, State};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use slint::{winit_030::WinitWindowAccessor, ComponentHandle};
use std::{cell::RefCell, path::Path, rc::Rc, sync::{atomic::{AtomicBool, Ordering}, mpsc, Arc}};

#[derive(Serialize, Deserialize)]
pub(super) struct Definition {
    pub(super) enabled: bool,
    expression: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Preview {
    included: Vec<String>,
    excluded: Vec<String>,
    folder_filter: Value,
}

impl Preview {
    fn description(&self) -> Result<String> {
        let folder_filter = dynamic_locations::describe_folder_filter(&self.folder_filter)?;
        Ok(format!("扫描位置\n{}\n\n排除位置\n{}\n\n{folder_filter}", self.included.join("\n"), self.excluded.join("\n")))
    }
}

pub(super) enum Action {
    Open(bool),
    Toggle,
    Remove,
    Expand { expression: String, mode: i32, cancel: Arc<AtomicBool>, dialog: slint::Weak<MixedLocationWindow> },
    Adopt { preview: Preview, definition: Definition, mode: i32, draft: String, fields: scan_conditions::Draft, editing: bool, dialog: slint::Weak<MixedLocationWindow> },
}

pub(super) fn execute(action: Action, state: &mut State, peer: &mut Peer, root: &Path, policy: &Policy, weak: &slint::Weak<SearchWindow>) {
    match action {
        Action::Open(editing) => {
            if state.live_form.is_some() || state.pending_start.blocked() { return; }
            let initial = state.dynamic_locations.mixed.as_ref().filter(|_| editing);
            if editing && initial.is_none() { return; }
            let expression = initial.map(|definition| definition.expression.clone()).unwrap_or_default();
            let enabled = initial.is_some_and(|definition| definition.enabled);
            let mode = state.dynamic_locations.mode() as i32;
            post(weak, move |ui| ui.invoke_present_mixed_locations(expression.into(), mode, enabled, editing));
        }
        Action::Toggle | Action::Remove => {
            if state.pending_start.blocked() { return; }
            if matches!(action, Action::Remove) {
                state.dynamic_locations.mixed = None;
            } else if let Some(definition) = &mut state.dynamic_locations.mixed {
                if state.live_form.is_none() || definition.enabled { definition.enabled = !definition.enabled; }
            }
            state.render_dynamic_locations(weak);
            state.index.invalidate_query(weak);
            post(weak, |ui| ui.invoke_focus_location_picker(true));
        }
        Action::Expand { expression, mode, cancel, dialog } => {
            let result = (|| -> Result<Value> {
                let mode = dynamic_locations::MODES.get(mode as usize).ok_or("目录条件匹配方式无效。")?;
                let mut payload = history_tasks::location_authority(root, policy)?;
                payload["expression"] = expression.into();
                payload["folderMode"] = (*mode).into();
                peer.read_location_with_cleanup("previewDesktopLocationExpression", payload, &cancel)
            })();
            let (data, error) = match result {
                Ok(preview) => (preview.to_string(), String::new()),
                Err(error) => (String::new(), error.to_string()),
            };
            let _ = dialog.upgrade_in_event_loop(move |view| view.invoke_preview_finished(data.into(), error.into()));
        }
        Action::Adopt { preview, definition, mode, draft, fields, editing, dialog } => {
            let repeat = definition.enabled;
            let result = (|| -> Result<_> {
                require(state.live_form.is_none() && !state.pending_start.blocked(), "条件已变化，未采用旧混合表达式展开。")?;
                if repeat {
                    state.dynamic_locations.apply(dynamic_locations::Action::Mode(mode), root, policy)?;
                    state.dynamic_locations.mixed = Some(definition);
                    return Ok((None, "动态混合定义已保存；模式用于所有引用清单，每次开始重新展开，旧任务不变。".into()));
                }
                let next = search_scope::append_locations(&draft, &preview.included)?;
                let prior_exclusions = fields.excluded_locations.lines().count();
                let fields = fields.with_location_filters(&preview.excluded, &preview.folder_filter)?;
                let roots = next.lines().count().saturating_sub(draft.lines().count());
                let excluded = fields.excluded_locations.lines().count().saturating_sub(prior_exclusions);
                if editing { state.dynamic_locations.mixed = None; }
                Ok((Some((next, fields)), format!("已加入{roots}个扫描位置、{excluded}个排除位置及冻结目录条件；未开始扫描，不保留活动清单引用。")))
            })();
            match result {
                Ok((fixed, message)) => {
                    state.render_dynamic_locations(weak);
                    state.index.invalidate_query(weak);
                    post(weak, move |ui| {
                        if let Some((next, fields)) = fixed {
                            ui.invoke_replace_scan_location(next.into());
                            ui.set_scope_input_error("".into());
                            advanced_conditions::show_fields(&ui.global::<AdvancedDraft>(), &fields);
                        }
                        ui.set_status(message.into());
                        if let Some(view) = dialog.upgrade() { view.invoke_adopt_finished("".into()); }
                    });
                }
                Err(error) => {
                    let message = error.to_string();
                    let _ = dialog.upgrade_in_event_loop(move |view| view.invoke_adopt_finished(message.into()));
                }
            }
        }
    }
}

#[derive(Default)]
struct Editor {
    draft: String,
    editing: bool,
    pending: Option<Arc<AtomicBool>>,
    prepared: Option<Preview>,
}

impl Editor {
    fn invalidate(&mut self, view: &MixedLocationWindow) {
        if let Some(cancel) = &self.pending { cancel.store(true, Ordering::Release); }
        self.prepared = None;
        view.set_can_adopt(false);
        view.set_preview("".into());
        view.set_status("".into());
    }
}

fn close(ui: &SearchWindow, view: &MixedLocationWindow) {
    desktop_shell::hide_owned_window(ui, view.window());
    ui.set_owned_dialog_open(false);
    ui.invoke_focus_location_picker(true);
    super::finish_deferred_session_notice(ui);
}

pub(super) fn wire(ui: &SearchWindow, view: &MixedLocationWindow, tx: &mpsc::SyncSender<Command>) {
    let _ = view.window().has_winit_window();
    desktop_shell::track_window_icons(view.window());
    let state = Rc::new(RefCell::new(Editor::default()));
    let main = ui.as_weak();
    let dialog = view.as_weak();
    let session = state.clone();
    ui.on_present_mixed_locations(move |expression, mode, repeat, editing| {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        if ui.get_section() != 0 || ui.get_scope_live() || ui.get_owned_dialog_open() || ui.get_exit_pending() || ui.get_exit_preparing() { return; }
        *session.borrow_mut() = Editor { draft: ui.get_scope_input().into(), editing, ..Editor::default() };
        view.set_ui_font(ui.get_ui_font());
        view.set_dark(ui.get_dark());
        view.set_closing(false);
        view.set_reading(false);
        view.set_applying(false);
        view.set_mode(mode);
        view.set_expression(expression);
        view.set_repeat(repeat);
        session.borrow_mut().invalidate(&view);
        view.set_adopt_label("加入当前条件".into());
        ui.set_owned_dialog_open(true);
        if let Err(error) = desktop_shell::show_owned_window(&ui, view.window()) {
            ui.set_owned_dialog_open(false);
            ui.set_status(format!("无法打开位置和范围：{error}").into());
        } else { view.invoke_focus_expression(); }
    });

    let main = ui.as_weak();
    let tx_menu = tx.clone();
    ui.on_open_mixed_locations(move |editing| {
        if let Some(ui) = main.upgrade() { submit(&ui, &tx_menu, Command::MixedLocations(Action::Open(editing))); }
    });
    let main = ui.as_weak();
    let tx_menu = tx.clone();
    ui.on_change_mixed_definition(move |remove| {
        if let Some(ui) = main.upgrade() {
            let action = if remove { Action::Remove } else { Action::Toggle };
            submit(&ui, &tx_menu, Command::MixedLocations(action));
        }
    });
    let dialog = view.as_weak();
    let session = state.clone();
    view.on_inputs_changed(move || {
        if let Some(view) = dialog.upgrade() {
            session.borrow_mut().invalidate(&view);
            view.set_status("请展开并核对当前表达式。".into());
        }
    });

    let main = ui.as_weak();
    let dialog = view.as_weak();
    let session = state.clone();
    let tx_expand = tx.clone();
    view.on_expand(move || {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        let mut editor = session.borrow_mut();
        if ui.get_busy() || view.get_closing() || editor.pending.is_some() { return; }
        editor.invalidate(&view);
        let expression: String = view.get_expression().into();
        if expression.encode_utf16().count() > 32_768 {
            view.set_status("混合位置表达式过长或包含无效控制字符。".into());
            return;
        }
        let cancel = Arc::new(AtomicBool::new(false));
        editor.pending = Some(cancel.clone());
        view.set_reading(true);
        view.set_status("正在展开；不会开始扫描。".into());
        submit(&ui, &tx_expand, Command::MixedLocations(Action::Expand { expression, mode: view.get_mode(), cancel, dialog: dialog.clone() }));
        if !ui.get_busy() {
            editor.pending = None;
            view.set_reading(false);
            view.set_status(ui.get_status());
        }
    });

    let main = ui.as_weak();
    let dialog = view.as_weak();
    let session = state.clone();
    view.on_preview_finished(move |data, error| {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        let mut editor = session.borrow_mut();
        let Some(cancel) = editor.pending.take() else { return };
        view.set_reading(false);
        if view.get_closing() {
            close(&ui, &view);
        } else if cancel.load(Ordering::Acquire) {
            view.set_status("已取消，请重新展开。".into());
        } else if !error.is_empty() {
            view.set_status(error);
        } else {
            let result = (|| -> Result<_> {
                let preview: Preview = serde_json::from_str(data.as_str())?;
                Ok((preview.description()?, preview))
            })();
            match result {
                Ok((text, preview)) => {
                    editor.prepared = Some(preview);
                    view.set_preview(text.into());
                    view.set_can_adopt(true);
                    view.set_adopt_label(if view.get_repeat() { "保存动态定义" } else { "加入当前条件" }.into());
                    view.set_status(if view.get_repeat() { "预览完成；每次开始时会重新展开位置。" }
                        else { "核对后加入；已有条件会保留。" }.into());
                }
                Err(error) => view.set_status(format!("无法确认展开结果：{error}").into()),
            }
        }
    });

    let main = ui.as_weak();
    let dialog = view.as_weak();
    let session = state.clone();
    let tx_adopt = tx.clone();
    view.on_adopt(move || {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        let mut editor = session.borrow_mut();
        if ui.get_busy() || view.get_closing() { return; }
        if ui.get_scope_input() != editor.draft || ui.get_section() != 0 || ui.get_scope_live() || ui.get_exit_pending() {
            editor.invalidate(&view);
            view.set_status("条件已变化，未采用旧混合表达式展开。".into());
            return;
        }
        let Some(preview) = editor.prepared.take() else { return };
        view.set_applying(true);
        let definition = Definition { enabled: view.get_repeat(), expression: view.get_expression().into() };
        let action = Action::Adopt { preview, definition, mode: view.get_mode(), draft: editor.draft.clone(),
            fields: scan_draft(&ui), editing: editor.editing, dialog: dialog.clone() };
        submit(&ui, &tx_adopt, Command::MixedLocations(action));
        if !ui.get_busy() { view.invoke_adopt_finished(ui.get_status()); }
    });

    let main = ui.as_weak();
    let dialog = view.as_weak();
    view.on_adopt_finished(move |error| {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        view.set_applying(false);
        if error.is_empty() { close(&ui, &view); }
        else {
            view.set_can_adopt(false);
            view.set_status(error);
        }
    });

    let main = ui.as_weak();
    let dialog = view.as_weak();
    view.on_dismiss(move || {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        if view.get_applying() { return; }
        if let Some(cancel) = &state.borrow().pending {
            view.set_closing(true);
            view.set_can_adopt(false);
            view.set_status("正在取消并等待来源读取结束…".into());
            cancel.store(true, Ordering::Release);
        } else { close(&ui, &view); }
    });
    let dialog = view.as_weak();
    view.window().on_close_requested(move || {
        if let Some(view) = dialog.upgrade() { view.invoke_dismiss(); }
        slint::CloseRequestResponse::KeepWindowShown
    });
}
