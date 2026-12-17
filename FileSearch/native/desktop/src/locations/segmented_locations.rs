use super::{
    desktop_shell, folder_picker, history_tasks, post, require, search_scope, submit,
    Command, Peer, Policy, PublicLocationFiltersWindow, PublicSegmentRow, Result, SearchWindow, SegmentOperation, SegmentedLocationWindow, State,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use slint::{winit_030::WinitWindowAccessor, ComponentHandle, Model, ModelRc, SharedString, StandardListViewItem, VecModel};
use std::{
    cell::RefCell,
    path::{Path, PathBuf},
    rc::Rc,
    sync::{atomic::{AtomicBool, Ordering}, mpsc, Arc},
};

const MAX_SEGMENTS: usize = 32;
const MAX_TEXT: usize = 8256;
const INVALID_NAME: &str = "请填写有效的文件夹名称或名称片段。";
const EDITABLE_NAME: &str = "请选择具体名称；任意一层或高级条件可先移除再添加。";

#[derive(Clone, Serialize, Deserialize)]
pub(super) struct Definition {
    pub enabled: bool,
    anchor: String,
    segments: Vec<Segment>,
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Segment {
    text: String,
    mode: Mode,
    match_case: bool,
}

#[derive(Clone, Copy, Serialize, Deserialize)]
enum Mode { Literal, RegularExpression }

impl Definition {
    fn parse(anchor: String, text: &str) -> Result<Self> {
        require(anchor.encode_utf16().count() <= 32767, "起始文件夹路径过长。")?;
        require(text.encode_utf16().count() <= MAX_TEXT, "文件夹名称合计过长，请减少层数或名称长度。")?;
        let lines = segment_lines(text);
        require((1..=MAX_SEGMENTS).contains(&lines.len()), "请填写1至32个目录段。")?;
        let mut segments = Vec::with_capacity(lines.len());
        for line in lines {
            let (mode, match_case) = match line.as_bytes()[0] {
                b'=' => (Mode::Literal, false),
                b'!' => (Mode::Literal, true),
                b'~' => (Mode::RegularExpression, false),
                b'^' => (Mode::RegularExpression, true),
                _ => return Err("每行须以=、~、!或^标明普通名/单段正则及大小写模式，不能填写整条路径。".into()),
            };
            let text = &line[1..];
            require(!text.is_empty(), "每行须以=、~、!或^标明普通名/单段正则及大小写模式，不能填写整条路径。")?;
            segments.push(Segment { text: text.into(), mode, match_case });
        }
        Ok(Self { enabled: true, anchor, segments })
    }

    fn advanced_text(&self) -> String {
        self.segments.iter().map(|part| {
            let prefix = match (part.mode, part.match_case) {
                (Mode::Literal, false) => '=',
                (Mode::Literal, true) => '!',
                (Mode::RegularExpression, false) => '~',
                (Mode::RegularExpression, true) => '^',
            };
            format!("{prefix}{}", part.text)
        }).collect::<Vec<_>>().join("\n")
    }
}

fn segment_lines(text: &str) -> Vec<&str> {
    text.split(['\r', '\n']).filter(|line| !line.is_empty()).collect()
}

fn escape_name(name: &str) -> String {
    let mut escaped = String::new();
    for ch in name.chars() {
        if "\\*+?|{[()^$.# ".contains(ch) { escaped.push('\\'); }
        escaped.push(ch);
    }
    escaped
}

fn build_name(name: &str, mode: i32, match_case: bool) -> Result<String> {
    require(!name.is_empty() && name.encode_utf16().count() <= 1024
        && !name.chars().any(char::is_control) && !name.contains(['\\', '/', ':', '*', '?', '"', '<', '>', '|']), INVALID_NAME)?;
    if mode == 0 {
        require(!name.ends_with([' ', '.']), "普通目录段必须是单个目录名，不能跳转目录或包含通配符。")?;
        return Ok(format!("{}{name}", if match_case { '!' } else { '=' }));
    }
    let name = escape_name(name);
    let pattern = match mode {
        1 => format!("{name}.*"),
        2 => format!(".*{name}"),
        3 => format!(".*{name}.*"),
        _ => return Err(INVALID_NAME.into()),
    };
    require(pattern.encode_utf16().count() <= 1024, "分段目录表达式超过限制或包含无效文字。")?;
    Ok(format!("{}{pattern}", if match_case { '^' } else { '~' }))
}

fn name_segment(line: &str) -> Option<(String, i32, bool)> {
    if let Some(name) = line.strip_prefix('=').or_else(|| line.strip_prefix('!')) {
        return (!name.is_empty()).then(|| (name.into(), 0, line.starts_with('!')));
    }
    let pattern = line.strip_prefix('~').or_else(|| line.strip_prefix('^'))?;
    if pattern == ".*" { return None; }
    let (prefix, rest) = pattern.strip_prefix(".*").map_or((false, pattern), |value| (true, value));
    let (suffix, literal) = rest.strip_suffix(".*").map_or((false, rest), |value| (true, value));
    let mode = match (prefix, suffix) {
        (false, true) => 1,
        (true, false) => 2,
        (true, true) => 3,
        _ => return None,
    };
    let mut chars = literal.chars();
    let mut name = String::new();
    while let Some(ch) = chars.next() {
        name.push(if ch == '\\' { chars.next()? } else { ch });
    }
    (!name.is_empty() && escape_name(&name) == literal).then(|| (name, mode, line.starts_with('^')))
}

fn describe(line: &str) -> String {
    if matches!(line, "~.*" | "^.*") { return "任意一层".into(); }
    let Some((name, mode, match_case)) = name_segment(line) else { return format!("高级条件：{line}") };
    let label = ["文件夹名称相同", "文件夹名称开头是", "文件夹名称结尾是", "文件夹名称包含"][mode as usize];
    let case = if match_case { "（区分大小写）" } else { "" };
    format!("{label}{case}：{name}")
}

pub(super) struct Prepared {
    definition: Definition,
    paths: Vec<String>,
}

pub(super) enum Action {
    Open(bool),
    Toggle,
    Remove,
    Preview(Definition, Arc<AtomicBool>, slint::Weak<SegmentedLocationWindow>),
    Adopt {
        prepared: Prepared,
        draft: String,
        editing: bool,
        repeat: bool,
        dialog: slint::Weak<SegmentedLocationWindow>,
    },
}

pub(super) fn execute(action: Action, state: &mut State, peer: &mut Peer, root: &Path,
    policy: &Policy, weak: &slint::Weak<SearchWindow>,
) {
    match action {
        Action::Open(editing) => {
            if state.live_form.is_some() { return; }
            let initial = state.dynamic_locations.segmented().filter(|_| editing);
            if editing && initial.is_none() { return; }
            let anchor = initial.map(|d| d.anchor.clone()).unwrap_or_default();
            let lines = initial.map(Definition::advanced_text).unwrap_or_default();
            let enabled = initial.is_some_and(|d| d.enabled);
            post(weak, move |ui| ui.invoke_present_segmented_locations(anchor.into(), lines.into(), enabled, editing));
        }
        Action::Toggle | Action::Remove => {
            if state.live_form.is_some() { return; }
            if matches!(action, Action::Toggle) {
                state.dynamic_locations.toggle_segmented();
            } else {
                state.dynamic_locations.set_segmented(None);
            }
            state.render_dynamic_locations(weak);
            state.index.invalidate_query(weak);
            post(weak, |ui| ui.invoke_focus_location_picker(true));
        }
        Action::Preview(definition, cancel, dialog) => {
            let response = resolve(&definition, &cancel, peer, root, policy);
            let (paths, error) = match response {
                Ok(paths) => (paths, String::new()),
                Err(error) => (vec![], error.to_string()),
            };
            let _ = dialog.upgrade_in_event_loop(move |view| {
                let paths = paths.into_iter().map(Into::into).collect::<Vec<_>>();
                view.invoke_preview_finished(ModelRc::new(VecModel::from(paths)), error.into());
            });
        }
        Action::Adopt { prepared, draft, editing, repeat, dialog } => {
            let result = (|| -> Result<(String, usize)> {
                require(state.live_form.is_none(), "当前表单已变化，请重新操作。")?;
                if repeat {
                    state.dynamic_locations.set_segmented(Some(prepared.definition));
                    return Ok((draft.clone(), 0));
                }
                require(prepared.paths.iter().all(|path| Path::new(path).is_dir()), "要添加的目录已变化，请重新展开。")?;
                let next = search_scope::append_locations(&draft, &prepared.paths)?;
                let recursive = state.scope.as_ref().is_none_or(|scope| scope.recursive);
                search_scope::from_scan_draft(root, &next, recursive, policy, peer)?;
                let count = next.lines().count().saturating_sub(draft.lines().count());
                if editing { state.dynamic_locations.set_segmented(None); }
                Ok((next, count))
            })();
            match result {
                Ok((next, count)) => {
                    state.render_dynamic_locations(weak);
                    state.index.invalidate_query(weak);
                    post(weak, move |ui| {
                        if !repeat && ui.get_scope_input() == draft {
                            ui.invoke_replace_scan_location(next.into());
                            ui.set_scope_input_error("".into());
                        }
                        let message = if repeat {
                            "已保存动态分段定义；每次开始重新展开，历史任务范围不变。".into()
                        } else {
                            format!("已添加{count}个具体位置；不自动跟随目录变化，未开始扫描。")
                        };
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

fn resolve(definition: &Definition, cancel: &AtomicBool, peer: &mut Peer, root: &Path, policy: &Policy) -> Result<Vec<String>> {
    let request = json!({"roots": [], "excludedRoots": [], "includeSubfolders": false});
    let dynamic = json!({"enabled": false, "sources": [], "segmented": definition});
    let payload = history_tasks::location_payload(&request, &dynamic, &Value::Null, root, policy)?;
    let response = peer.call_location("resolveDesktopConditionLocations", payload, cancel)?;
    history_tasks::admit_resolved(&response, root, policy)?;
    Ok(serde_json::from_value(response["roots"].clone())?)
}

#[derive(Default)]
struct Editor {
    draft: String,
    editing_definition: bool,
    editing_line: Option<(usize, String)>,
    pending: Option<(Definition, Arc<AtomicBool>)>,
    prepared: Option<Prepared>,
}

impl Editor {
    fn invalidate(&mut self, view: &SegmentedLocationWindow) {
        self.prepared = None;
        view.set_preview("".into());
        view.set_can_adopt(false);
        let message = if let Some((_, cancel)) = &self.pending {
            cancel.store(true, Ordering::Release);
            "输入已变化，正在取消旧展开。"
        } else { "请展开并核对具体位置后添加。" };
        view.set_status(message.into());
    }

    fn refresh(view: &SegmentedLocationWindow, selected: i32) {
        let items = segment_lines(view.get_advanced_text().as_str()).iter().enumerate().map(|(index, line)|
            StandardListViewItem::from(format!("{}. {}", index + 1, describe(line)).as_str())).collect::<Vec<_>>();
        let selected = if selected >= 0 && (selected as usize) < items.len() { selected } else { -1 };
        view.set_rows(ModelRc::new(VecModel::from(items)));
        view.set_selected(selected);
    }

    fn change_lines(&mut self, view: &SegmentedLocationWindow, operation: SegmentOperation) -> Result<()> {
        use SegmentOperation::*;
        let operation = if operation == CommitName {
            if self.editing_line.is_some() { ApplyEdit } else { AddName }
        } else { operation };
        let advanced = view.get_advanced_text();
        let mut lines = segment_lines(advanced.as_str()).into_iter().map(str::to_owned).collect::<Vec<_>>();
        let mut index = view.get_selected();
        match operation {
            AddName | AddAny => {
                require(self.editing_line.is_none(), "请先应用或取消当前修改，再添加层级。")?;
                let line = if operation == AddAny { "~.*".into() } else {
                    build_name(view.get_name().as_str(), view.get_mode(), view.get_match_case())?
                };
                require(lines.len() < MAX_SEGMENTS, "最多添加32层文件夹。")?;
                index = lines.len() as i32;
                lines.push(line);
            }
            MoveUp | MoveDown | Remove => {
                require(self.editing_line.is_none(), "请先应用或取消当前修改，再调整层级。")?;
                if index < 0 || index as usize >= lines.len() { return Ok(()); }
                if operation == Remove {
                    lines.remove(index as usize);
                    index = index.min(lines.len() as i32 - 1);
                } else {
                    let target = index + if operation == MoveUp { -1 } else { 1 };
                    if target < 0 || target as usize >= lines.len() { return Ok(()); }
                    lines.swap(index as usize, target as usize);
                    index = target;
                }
            }
            Edit => {
                require(self.editing_line.is_none(), "请先应用或取消当前修改，再编辑其他层级。")?;
                let line = lines.get(index as usize).ok_or("请先选择要修改的文件夹。")?;
                let (name, mode, match_case) = name_segment(line).ok_or(EDITABLE_NAME)?;
                require(view.get_name().is_empty(), "输入框中还有文字，请先添加、应用或清空，再编辑所选项。")?;
                self.invalidate(view);
                view.set_name(name.into());
                view.set_mode(mode);
                view.set_match_case(match_case);
                self.editing_line = Some((index as usize, line.clone()));
                view.set_status("修改后点“应用修改”；其他层级不变。".into());
                view.invoke_focus_name();
                return Ok(());
            }
            ApplyEdit => {
                let line = lines.get_mut(index as usize).ok_or("请先选择要修改的文件夹。")?;
                let (_, mut mode, mut match_case) = name_segment(line).ok_or(EDITABLE_NAME)?;
                if let Some((editing, original)) = &self.editing_line {
                    require(*editing == index as usize && original == line, "所选层级已变化，请重新选择并编辑；输入的文字仍保留。")?;
                    mode = view.get_mode();
                    match_case = view.get_match_case();
                }
                *line = build_name(view.get_name().as_str(), mode, match_case)?;
            }
            CancelEdit => {
                if self.editing_line.take().is_some() {
                    view.set_name("".into());
                    self.invalidate(view);
                    view.set_status("已取消本次修改，层级未改变。".into());
                }
                return Ok(());
            }
            CommitName => unreachable!("resolved to add or apply"),
        }
        let text = lines.join("\n");
        require(text.encode_utf16().count() + lines.len().saturating_sub(1) <= MAX_TEXT,
            "文件夹名称合计过长，请减少层数或名称长度。")?;
        view.set_advanced_text(text.into());
        Self::refresh(view, index);
        if matches!(operation, AddName | ApplyEdit) { view.set_name("".into()); }
        self.editing_line = None;
        self.invalidate(view);
        Ok(())
    }
}

fn close(ui: &SearchWindow, view: &SegmentedLocationWindow, public: Option<&PublicLocationFiltersWindow>) {
    if view.get_definition_only() {
        if let Some(public) = public {
            desktop_shell::hide_child_window(public.window(), view.window());
            public.invoke_focus_segment();
        }
    } else {
        desktop_shell::hide_owned_window(ui, view.window());
        ui.set_owned_dialog_open(false);
        ui.invoke_focus_location_picker(true);
        super::finish_deferred_session_notice(ui);
    }
}

fn initialize(ui: &SearchWindow, view: &SegmentedLocationWindow, anchor: SharedString, lines: SharedString,
    repeat: bool, definition_only: bool,
) {
    view.set_ui_font(ui.get_ui_font());
    view.set_dark(ui.get_dark());
    view.set_anchor(anchor);
    view.set_advanced_text(lines);
    view.set_definition_only(definition_only);
    view.set_repeat(repeat);
    view.set_closing(false);
    view.set_reading(false);
    view.set_applying(false);
    view.set_can_adopt(false);
    view.set_adopt_label(if definition_only { "保存动态定义".into() } else { "添加这些具体位置".into() });
    view.set_advanced_open(false);
    view.set_name("".into());
    view.set_mode(0);
    view.set_match_case(false);
    view.set_preview("".into());
    view.set_status("".into());
    Editor::refresh(view, -1);
}

pub(super) fn wire(ui: &SearchWindow, public: &PublicLocationFiltersWindow, view: &SegmentedLocationWindow,
    tx: &mpsc::SyncSender<Command>, initial: PathBuf,
) {
    let _ = view.window().has_winit_window();
    desktop_shell::track_window_icons(view.window());
    let state = Rc::new(RefCell::new(Editor::default()));
    let main = ui.as_weak();
    let dialog = view.as_weak();
    let session = state.clone();
    ui.on_present_segmented_locations(move |anchor, lines, repeat, editing| {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        if ui.get_owned_dialog_open() || ui.get_exit_preparing() || ui.get_exit_pending() || ui.get_section() != 0 { return; }
        *session.borrow_mut() = Editor { draft: ui.get_scope_input().into(), editing_definition: editing, ..Editor::default() };
        initialize(&ui, &view, anchor, lines, repeat, false);
        ui.set_owned_dialog_open(true);
        if let Err(error) = desktop_shell::show_owned_window(&ui, view.window()) {
            ui.set_owned_dialog_open(false);
            ui.set_status(format!("无法打开分段编辑器：{error}").into());
        } else { view.invoke_focus_anchor(); }
    });

    let main = ui.as_weak();
    let dialog = view.as_weak();
    let group = public.as_weak();
    let session = state.clone();
    public.on_edit_segment(move || {
        let (Some(ui), Some(view), Some(group)) = (main.upgrade(), dialog.upgrade(), group.upgrade()) else { return };
        if view.window().is_visible() || group.get_selected() < 0 || !group.get_available() || group.get_working()
            || !desktop_shell::accepts_input(group.window()) || ui.get_busy() || !ui.get_ready() || ui.get_index_running() {
            return;
        }
        let definition = Definition {
            enabled: true,
            anchor: group.get_anchor().into(),
            segments: group.get_segments().iter().map(|row| Segment {
                text: row.text.into(),
                mode: if row.mode == 0 { Mode::Literal } else { Mode::RegularExpression },
                match_case: row.match_case,
            }).collect(),
        };
        let lines = definition.advanced_text();
        *session.borrow_mut() = Editor::default();
        initialize(&ui, &view, definition.anchor.into(), lines.into(), true, true);
        if let Err(error) = desktop_shell::show_window_owned_by(group.window(), group.window(), view.window()) {
            group.set_status(format!("无法打开分段编辑器：{error}").into());
        } else { view.invoke_focus_anchor(); }
    });

    let main = ui.as_weak();
    let tx_menu = tx.clone();
    ui.on_open_segmented_locations(move |editing| {
        if let Some(ui) = main.upgrade() { submit(&ui, &tx_menu, Command::SegmentedLocations(Action::Open(editing))); }
    });
    let main = ui.as_weak();
    let tx_menu = tx.clone();
    ui.on_change_segmented_definition(move |remove| {
        if let Some(ui) = main.upgrade() {
            let action = if remove { Action::Remove } else { Action::Toggle };
            submit(&ui, &tx_menu, Command::SegmentedLocations(action));
        }
    });
    let dialog = view.as_weak();
    let session = state.clone();
    view.on_inputs_changed(move |advanced| {
        if let Some(view) = dialog.upgrade() {
            if advanced { Editor::refresh(&view, view.get_selected()); }
            session.borrow_mut().invalidate(&view);
        }
    });
    let dialog = view.as_weak();
    let session = state.clone();
    view.on_change_line(move |operation| {
        if let Some(view) = dialog.upgrade() {
            if let Err(error) = session.borrow_mut().change_lines(&view, operation) { view.set_status(error.to_string().into()); }
        }
    });
    let dialog = view.as_weak();
    let session = state.clone();
    view.on_pick_anchor(move || {
        let Some(view) = dialog.upgrade() else { return };
        match folder_picker::pick_segment_anchor(view.window(), &initial) {
            Ok(Some(path)) if !view.get_closing() => {
                view.set_anchor(path.to_string_lossy().as_ref().into());
                session.borrow_mut().invalidate(&view);
            }
            Ok(_) => {}
            Err(error) => view.set_status(format!("无法选择起始文件夹：{error}").into()),
        }
    });

    let main = ui.as_weak();
    let dialog = view.as_weak();
    let tx_preview = tx.clone();
    let session = state.clone();
    view.on_expand(move || {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        if ui.get_busy() || view.get_closing() { return; }
        let mut editor = session.borrow_mut();
        let result = (|| -> Result<Definition> {
            require(editor.editing_line.is_none(), "请先应用或取消当前修改，再展开预览。")?;
            require(view.get_name().is_empty(), "请先添加输入的名称，或清空输入框，再展开预览。")?;
            Definition::parse(view.get_anchor().into(), view.get_advanced_text().as_str())
        })();
        match result {
            Ok(definition) => {
                let cancel = Arc::new(AtomicBool::new(false));
                editor.prepared = None;
                editor.pending = Some((definition.clone(), cancel.clone()));
                view.set_can_adopt(false);
                view.set_preview("".into());
                view.set_reading(true);
                view.set_status("正在展开；不会开始扫描。".into());
                submit(&ui, &tx_preview, Command::SegmentedLocations(Action::Preview(definition, cancel, dialog.clone())));
                if !ui.get_busy() {
                    editor.pending = None;
                    view.set_reading(false);
                    view.set_status("后台命令无法提交，请核对连接状态。".into());
                }
            }
            Err(error) => view.set_status(error.to_string().into()),
        }
    });
    let main = ui.as_weak();
    let dialog = view.as_weak();
    let session = state.clone();
    let group = public.as_weak();
    view.on_preview_finished(move |paths, error| {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        let mut editor = session.borrow_mut();
        let Some((definition, cancel)) = editor.pending.take() else { return };
        view.set_reading(false);
        if view.get_closing() {
            close(&ui, &view, group.upgrade().as_ref());
        } else if cancel.load(Ordering::Acquire) {
            view.set_status("已取消旧展开，请重新展开。".into());
        } else if !error.is_empty() {
            view.set_status(format!("未采用展开：{error}").into());
        } else {
            let paths = paths.iter().map(String::from).collect::<Vec<_>>();
            let message = if view.get_repeat() {
                "预览成功；保存后每次开始重新展开，当次范围可能不同。".into()
            } else {
                format!("已展开{}个具体目录；添加前仍会核对当前表单及本机路径。", paths.len())
            };
            view.set_preview(paths.join("\n").into());
            view.set_adopt_label(if view.get_repeat() { "保存动态定义".into() } else { "添加这些具体位置".into() });
            view.set_can_adopt(true);
            view.set_status(message.into());
            editor.prepared = Some(Prepared { definition, paths });
        }
    });
    let main = ui.as_weak();
    let dialog = view.as_weak();
    let tx_adopt = tx.clone();
    let session = state.clone();
    let group = public.as_weak();
    view.on_adopt(move || {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        if ui.get_busy() || view.get_closing() { return; }
        let mut editor = session.borrow_mut();
        if view.get_definition_only() {
            let (Some(group), Some(prepared)) = (group.upgrade(), editor.prepared.take()) else { return };
            let definition = prepared.definition;
            group.set_anchor(definition.anchor.into());
            group.set_segments(ModelRc::new(VecModel::from(definition.segments.into_iter().map(|segment| PublicSegmentRow {
                text: segment.text.into(),
                mode: i32::from(matches!(segment.mode, Mode::RegularExpression)),
                match_case: segment.match_case,
            }).collect::<Vec<_>>())));
            group.set_segment_enabled(true);
            group.invoke_nested_conditions_changed();
            close(&ui, &view, Some(&group));
            return;
        }
        if ui.get_scope_input() != editor.draft || ui.get_section() != 0 || ui.get_scope_live() {
            editor.invalidate(&view);
            view.set_status("当前条件已变化，未添加旧分段展开，请重新操作。".into());
            return;
        }
        let Some(prepared) = editor.prepared.take() else { return };
        view.set_applying(true);
        let action = Action::Adopt { prepared, draft: editor.draft.clone(), editing: editor.editing_definition,
            repeat: view.get_repeat(), dialog: dialog.clone() };
        submit(&ui, &tx_adopt, Command::SegmentedLocations(action));
        if !ui.get_busy() { view.invoke_adopt_finished("后台命令无法提交，请核对连接状态。".into()); }
    });
    let main = ui.as_weak();
    let dialog = view.as_weak();
    view.on_adopt_finished(move |error| {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        view.set_applying(false);
        if error.is_empty() {
            close(&ui, &view, None);
        } else {
            view.set_can_adopt(false);
            view.set_preview("".into());
            view.set_status(format!("未采用展开：{error}").into());
        }
    });
    let main = ui.as_weak();
    let dialog = view.as_weak();
    let group = public.as_weak();
    view.on_dismiss(move || {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        if view.get_applying() { return; }
        if let Some((_, cancel)) = &state.borrow().pending {
            view.set_closing(true);
            view.set_can_adopt(false);
            view.set_status("正在取消并等待目录读取结束…".into());
            cancel.store(true, Ordering::Release);
        } else { close(&ui, &view, group.upgrade().as_ref()); }
    });
    let dialog = view.as_weak();
    view.window().on_close_requested(move || {
        if let Some(view) = dialog.upgrade() { view.invoke_dismiss(); }
        slint::CloseRequestResponse::KeepWindowShown
    });
}

#[cfg(test)]
#[test]
fn friendly_names_round_trip_without_turning_advanced_patterns_into_literal_text() {
    for mode in 0..4 {
        for match_case in [false, true] {
            let name = "账目 [1](二)#";
            let line = build_name(name, mode, match_case).unwrap();
            assert_eq!(name_segment(&line), Some((name.into(), mode, match_case)));
        }
    }
    assert_eq!(build_name("a+b", 1, false).unwrap(), "~a\\+b.*");
    assert!(name_segment("~.*").is_none());
    assert!(name_segment("~[a-z].*").is_none());
    assert!(build_name("..", 0, false).is_err());
    assert!(Definition::parse("C:\\owned".into(), "unprefixed").is_err());
    let definition = Definition::parse("C:\\owned".into(), "~.*\r\n!leaf").unwrap();
    assert_eq!(definition.advanced_text(), "~.*\n!leaf");
    assert_eq!(json!(definition)["segments"][1], json!({"text":"leaf","mode":"Literal","matchCase":true}));
}
