use super::{Editor, MAX_EXPRESSION, TextTarget};
use crate::{Command, Peer, Result, RuleWordListEditorWindow, WordListVisualAction, WordListVisualKind,
    WordListPatternPart, WordListVisualRow, WordListVisualSelection, WordListVisualTool, rule_workspace::Action, submit};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use slint::{ComponentHandle, Model, ModelRc, VecModel};
use std::sync::{Arc, atomic::{AtomicBool, Ordering}};

#[derive(Clone, Copy, Debug, Default, Deserialize, Serialize, PartialEq, Eq)]
enum Kind {
    #[default]
    Contains,
    All,
    Any,
    Not,
    LineRange,
    VisualPattern,
    Near,
    LegacyLike,
    LegacyNamePattern,
    LegacyBodyPattern,
}

impl Kind {
    fn wrapper(self) -> bool { matches!(self, Self::Not | Self::LineRange) }
    fn group(self) -> bool { self.wrapper() || matches!(self, Self::All | Self::Any) }
}

#[derive(Clone, Debug, Default, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct Node {
    kind: Kind,
    text: String,
    children: Vec<Node>,
    #[serde(skip_serializing_if = "Option::is_none")]
    line_range: Option<LineRange>,
    #[serde(skip_serializing_if = "Option::is_none")]
    near: Option<Near>,
    #[serde(skip_serializing_if = "Option::is_none")]
    visual_pattern: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    name_parts: Option<Value>,
    #[serde(skip)]
    inputs: Option<[String; 3]>,
    #[serde(skip)]
    pattern_parts: Option<Vec<WordListPatternPart>>,
    #[serde(skip)]
    collapsed: bool,
}

#[path = "wordlist_pattern.rs"]
mod pattern;

#[derive(Clone, Debug, Deserialize, Serialize)]
struct LineRange {
    first: i32,
    last: Option<i32>,
}

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct Near {
    first: String,
    second: String,
    maximum_gap: i32,
}

impl Node {
    fn of(kind: Kind) -> Self { Self { kind, ..Self::default() } }

    fn at(&self, path: &[usize]) -> &Self {
        path.iter().fold(self, |parent, &index| &parent.children[index])
    }

    fn at_mut(&mut self, path: &[usize]) -> &mut Self {
        path.iter().fold(self, |parent, &index| &mut parent.children[index])
    }

    fn wrap(&mut self, path: &[usize], kind: Kind) {
        let node = self.at_mut(path);
        let child = std::mem::replace(node, Self::of(kind));
        node.children.push(child);
    }

    fn within_budget(&self) -> bool {
        fn count(node: &Node, depth: usize, remaining: &mut usize) -> bool {
            if depth > 8 || *remaining == 0 { return false; }
            *remaining -= 1;
            node.children.iter().all(|child| count(child, depth + 1, remaining))
        }
        count(self, 1, &mut 256)
    }

    fn input_values(&self) -> [String; 3] {
        if let Some(inputs) = &self.inputs { return inputs.clone(); }
        if self.kind == Kind::LineRange {
            let first = self.line_range.as_ref().map_or(1, |range| range.first);
            let last = self.line_range.as_ref().and_then(|range| range.last);
            return [first.to_string(), last.map(|last| last.to_string()).unwrap_or_default(), String::new()];
        }
        if self.kind == Kind::Near {
            return self.near.as_ref().map_or_else(|| [String::new(), String::new(), "100".to_owned()],
                |near| [near.first.clone(), near.second.clone(), near.maximum_gap.to_string()]);
        }
        [self.text.clone(), String::new(), String::new()]
    }

    fn label(&self) -> String {
        match self.kind {
            Kind::Contains | Kind::LegacyLike => {
                let label = if self.kind == Kind::Contains { "包含" } else { "旧版相似" };
                let text = if self.text.is_empty() { "输入文字" } else { &self.text };
                format!("{label} · {text}")
            }
            Kind::All => "全部满足".into(),
            Kind::Any => "任一满足".into(),
            Kind::Not => "不满足".into(),
            Kind::LineRange => match read_range(&self.input_values()) {
                Some(LineRange { first, last: Some(last) }) => format!("正文第 {first} 至 {last} 行"),
                Some(LineRange { first, last: None }) => format!("正文第 {first} 行起"),
                None => "限定分支行 · 请填写范围".into(),
            },
            Kind::Near => "词距 · 两段不重叠".into(),
            Kind::VisualPattern => "可视样式".into(),
            Kind::LegacyNamePattern => "名称样式".into(),
            Kind::LegacyBodyPattern => "词内样式".into(),
        }
    }

    fn prepare(&mut self, path: &mut Vec<usize>) -> std::result::Result<(), (usize, Option<usize>, &'static str)> {
        match self.kind {
            Kind::LineRange => {
                self.line_range = read_range(&self.input_values());
                if self.line_range.is_none() { return Err((0, None, "请填写有效的正文起始行和截止行，截止行可留空。")); }
            }
            Kind::Near => {
                let [first, second, gap] = self.input_values();
                for (index, term) in [&first, &second].into_iter().enumerate() {
                    if term.is_empty() || term.encode_utf16().count() > MAX_EXPRESSION {
                        return Err((index, None, if index == 0 { "请填写第一段单行文字。" } else { "请填写第二段单行文字。" }));
                    }
                }
                let Some(maximum_gap) = parse_digits(&gap).filter(|gap| (0..=32768).contains(gap)) else {
                    return Err((2, None, "最多相隔请填写 0 至 32768 之间的整数。"));
                };
                self.near = Some(Near { first, second, maximum_gap });
            }
            Kind::VisualPattern | Kind::LegacyNamePattern | Kind::LegacyBodyPattern => {
                self.prepare_pattern().map_err(|(part, field, message)| (field, Some(part), message))?;
            }
            _ => {}
        }
        for (index, child) in self.children.iter_mut().enumerate() {
            path.push(index);
            child.prepare(path)?;
            path.pop();
        }
        Ok(())
    }
}

fn parse_digits(text: &str) -> Option<i32> {
    let text = text.trim();
    text.bytes().all(|digit| digit.is_ascii_digit()).then(|| text.parse().ok()).flatten()
}

fn read_range([first, last, _]: &[String; 3]) -> Option<LineRange> {
    let first = parse_digits(first).filter(|&first| first >= 1)?;
    let last = if last.trim().is_empty() { None } else { Some(parse_digits(last).filter(|&last| last >= first)?) };
    Some(LineRange { first, last })
}

#[derive(Debug)]
enum Input { New, Expression(String), Condition(Value) }

#[derive(Debug)]
pub(crate) struct Request {
    pub(crate) revision: i32,
    pub(crate) cancel: Arc<AtomicBool>,
    input: Input,
    settings: crate::WordListSourceSettings,
}

#[derive(Deserialize, Serialize)]
pub(crate) struct Opened {
    node: Node,
    legacy_like: bool,
    wildcards: bool,
}

#[derive(Deserialize, Serialize)]
pub(crate) enum Reply { Opened(Opened), Formatted(String) }

pub(crate) fn preview(peer: &mut Peer, document: &Value, original: &Value, request: &Request) -> Result<Reply> {
    let body = document["kind"] == "Content";
    let source = &original[if body { "bodyTextSource" } else { "nameTextSource" }];
    let parse = |peer: &mut Peer, expression: Value, condition: Value| {
        let mut payload = json!({
            "document": document, "expression": expression, "condition": condition, "normalizeQuotes": request.settings.normalize_quotes
        });
        crate::rule_source::apply_legacy_options(&mut payload, source, &request.settings);
        peer.preview_rule_text_visual(payload, &request.cancel)
    };
    let opened = |node: Node| {
        let legacy_like = body && request.settings.legacy_profile >= 0;
        let wildcards = source["wildcards"] == true && (!body || source["regexOperands"] != true);
        Reply::Opened(Opened { node, legacy_like, wildcards })
    };
    match &request.input {
        Input::New => Ok(opened(Node::default())),
        Input::Expression(expression) => {
            let reply = parse(peer, json!(expression), Value::Null)?;
            let node: Node = serde_json::from_value(reply["condition"].clone())?;
            if !node.within_budget() { return Err("当前条目的条件组已到可视编辑上限。".into()); }
            Ok(opened(node))
        }
        Input::Condition(node) => {
            let reply = parse(peer, Value::Null, node.clone())?;
            let text = crate::field(&reply, "expression")?;
            if text.is_empty() || text.contains(['\r', '\n', '\0']) || text.encode_utf16().count() > MAX_EXPRESSION {
                return Err("无法生成有效的条目文字。".into());
            }
            Ok(Reply::Formatted(text.to_owned()))
        }
    }
}

#[derive(Default)]
pub(super) struct State {
    revision: i32,
    cancel: Option<Arc<AtomicBool>>,
    row: Option<(usize, String)>,
    draft: Option<Draft>,
}

struct Draft {
    original: Value,
    root: Node,
    path: Vec<usize>,
    visible: Vec<Vec<usize>>,
}

impl Draft {
    fn publish(&mut self, view: &RuleWordListEditorWindow) {
        fn collect(node: &Node, path: &mut Vec<usize>, rows: &mut Vec<WordListVisualRow>, visible: &mut Vec<Vec<usize>>) {
            rows.push(WordListVisualRow { depth: path.len() as i32, label: node.label().into(),
                has_children: !node.children.is_empty(), expanded: !node.collapsed });
            visible.push(path.clone());
            if node.collapsed { return; }
            for (index, child) in node.children.iter().enumerate() {
                path.push(index);
                collect(child, path, rows, visible);
                path.pop();
            }
        }
        let mut rows = Vec::new();
        self.visible.clear();
        collect(&self.root, &mut Vec::new(), &mut rows, &mut self.visible);
        view.set_visual_rows(ModelRc::new(VecModel::from(rows)));
        self.show_selection(view);
    }

    fn show_selection(&self, view: &RuleWordListEditorWindow) {
        let node = self.root.at(&self.path);
        let (can_remove, can_move_up, can_move_down) = self.path.split_last().map_or((false, false, false),
            |(&index, parent)| (true, index > 0, index + 1 < self.root.at(parent).children.len()));
        let [first, second, third] = node.input_values();
        let (kind, relation) = match node.kind {
            Kind::Contains | Kind::LegacyLike => (WordListVisualKind::Literal, 0),
            Kind::All => (WordListVisualKind::Group, 0),
            Kind::Any => (WordListVisualKind::Group, 1),
            Kind::Not => (WordListVisualKind::Group, 2),
            Kind::LineRange => (WordListVisualKind::Range, 0),
            Kind::Near => (WordListVisualKind::Near, 0),
            _ => (WordListVisualKind::Pattern, 0),
        };
        let index = self.visible.iter().position(|path| *path == self.path).unwrap_or(0) as i32;
        view.set_visual_selection(WordListVisualSelection { index, kind, relation, first: first.into(), second: second.into(), third: third.into(),
            can_remove, can_move_up, can_move_down });
        Self::show_pattern(view, node);
        view.invoke_sync_visual_fields();
        view.invoke_reveal_visual_row(index);
    }

    fn change_structure(&mut self, action: WordListVisualAction) -> bool {
        use WordListVisualAction::*;
        let mut root = self.root.clone();
        let mut path = self.path.clone();
        match action {
            AddText | AddGroup | AddNear | AddLike | AddVisualPattern | AddNamePattern | AddBodyPattern => {
                let kind = match action {
                    AddNear => Kind::Near,
                    AddLike => Kind::LegacyLike,
                    AddVisualPattern => Kind::VisualPattern,
                    AddNamePattern => Kind::LegacyNamePattern,
                    AddBodyPattern => Kind::LegacyBodyPattern,
                    _ => Kind::Contains,
                };
                let selected = root.at(&path);
                if selected.kind.wrapper() && !selected.children.is_empty() {
                    path.push(0);
                    root.wrap(&path, Kind::All);
                } else if !selected.kind.group() {
                    if path.split_last().is_none_or(|(_, parent)| root.at(parent).kind.wrapper()) {
                        root.wrap(&path, Kind::All);
                    } else {
                        path.pop();
                    }
                }
                let parent = root.at_mut(&path);
                parent.collapsed = false;
                path.push(parent.children.len());
                let leaf = Node::of(kind);
                if action == AddGroup {
                    parent.children.push(Node { children: vec![leaf], ..Node::of(Kind::All) });
                    path.push(0);
                } else {
                    parent.children.push(leaf);
                }
            }
            Exclude | LimitLines => root.wrap(&path, if action == Exclude { Kind::Not } else { Kind::LineRange }),
            MoveUp | MoveDown | Remove => {
                let Some((&index, parent)) = path.split_last() else { return true };
                let children = &mut root.at_mut(parent).children;
                let target = match action { MoveUp => index.checked_sub(1), MoveDown => Some(index + 1).filter(|&next| next < children.len()), _ => None };
                if action == Remove {
                    children.remove(index);
                    path.pop();
                } else if let Some(target) = target {
                    children.swap(index, target);
                    *path.last_mut().unwrap() = target;
                }
            }
        }
        if !root.within_budget() { return false; }
        self.root = root;
        self.path = path;
        true
    }
}

impl Editor {
    pub(super) fn reset_visual(&self) {
        let mut state = self.visual.borrow_mut();
        if let Some(cancel) = state.cancel.take() { cancel.store(true, Ordering::Release); }
        *state = State { revision: state.revision.wrapping_add(1), ..State::default() };
        if let Some(view) = self.view.upgrade() {
            view.set_visual_open(false);
            view.set_visual_new(false);
            view.set_visual_waiting(false);
            view.set_visual_rows(ModelRc::default());
            view.set_visual_pattern_parts(ModelRc::default());
        }
    }

    pub(super) fn open_visual(&self, adding: bool) {
        self.with_document(|document, view| {
            if view.get_raw_mode() { return; }
            let input = if adding {
                if !document.can_append_entry() {
                    view.set_status("词表最多包含 4,096 条。".into());
                    return;
                }
                self.visual.borrow_mut().row = None;
                Input::New
            } else {
                let Some(row) = document.selected else { return };
                let expression = document.lines[row].clone();
                self.visual.borrow_mut().row = Some((row, expression.clone()));
                Input::Expression(expression)
            };
            self.cancel_trial();
            view.set_visual_status("".into());
            view.set_visual_new(adding);
            if !self.request_visual(view, input) { self.reset_visual(); }
        });
    }

    fn request_visual(&self, view: &RuleWordListEditorWindow, input: Input) -> bool {
        let Some(main) = self.main.upgrade() else { return false };
        if !self.validate_legacy_gap(view) { return false; }
        if main.get_busy() || !main.get_ready() || main.get_exit_pending() || main.get_exit_preparing() || main.get_index_running() {
            self.visual_error(view, "当前无法读取条目，请稍后重试。");
            return false;
        }
        let mut state = self.visual.borrow_mut();
        state.revision = state.revision.wrapping_add(1);
        let cancel = Arc::new(AtomicBool::new(false));
        let request = Request { revision: state.revision, cancel: cancel.clone(), input, settings: view.get_settings() };
        submit(&main, &self.sender, Command::Rules(Action::VisualSourceRow(request)));
        if !main.get_busy() {
            self.visual_error(view, "后台命令无法提交，请核对连接状态。");
            return false;
        }
        state.cancel = Some(cancel);
        view.set_visual_waiting(true);
        true
    }

    fn visual_error(&self, view: &RuleWordListEditorWindow, message: impl Into<slint::SharedString>) {
        if view.get_visual_open() { view.set_visual_status(message.into()); }
        else { view.set_status(message.into()); }
    }

    pub(super) fn visual_reply(&self, revision: i32, reply: Result<Reply>) {
        let Some(view) = self.view.upgrade() else { return };
        if !view.window().is_visible() { return; }
        let mut state = self.visual.borrow_mut();
        if state.revision != revision || state.cancel.take().is_none() { return; }
        view.set_visual_waiting(false);
        match reply {
            Ok(Reply::Opened(Opened { node, legacy_like, wildcards })) => {
                let Ok(original) = serde_json::to_value(&node) else {
                    view.set_status("无法读取当前条目的条件。".into());
                    return;
                };
                state.draft = Some(Draft { original, root: node, path: Vec::new(), visible: Vec::new() });
                view.set_visual_legacy_like(legacy_like);
                view.set_visual_wildcards(wildcards);
                state.draft.as_mut().unwrap().publish(&view);
                view.set_visual_open(true);
                self.refresh_visual_tools();
                view.invoke_focus_visual(0);
            }
            Ok(Reply::Formatted(text)) => {
                if view.get_visual_new() {
                    let result = self.state.borrow_mut().document.as_mut().ok_or("词表已关闭。")
                        .map_err(|error| -> Box<dyn std::error::Error> { error.into() })
                        .and_then(|document| document.append_entry(&view, &text));
                    if let Err(error) = result {
                        self.visual_error(&view, error.to_string());
                        return;
                    }
                    drop(state);
                    self.reset_visual();
                    view.invoke_focus_visual_button();
                    return;
                }
                let row = state.row.take();
                drop(state);
                self.reset_visual();
                self.with_document(|document, view| {
                    if let Some((index, original)) = row {
                        if document.selected == Some(index) && document.lines.get(index) == Some(&original) {
                            document.edit_text(view, TextTarget::Entry(index), &text, None);
                            document.refresh_visible(view);
                        }
                    }
                });
                view.invoke_focus_visual_button();
            }
            Err(error) => {
                self.visual_error(&view, error.to_string());
                if !view.get_visual_open() {
                    state.row = None;
                    view.set_visual_new(false);
                    view.invoke_focus_visual_button();
                }
            }
        }
    }

    pub(super) fn refresh_visual_tools(&self) {
        use WordListVisualAction::*;
        let Some(view) = self.view.upgrade() else { return };
        if !view.get_visual_open() { return; }
        let mut actions = vec![(AddText, "添加文字", 80.0), (AddGroup, "添加条件组", 93.0), (Exclude, "排除所选", 80.0)];
        if !view.get_name_source() {
            actions.extend([(LimitLines, "限定所选行", 93.0), (AddVisualPattern, "添加样式", 80.0), (AddNear, "添加词距", 80.0)]);
            if view.get_visual_legacy_like() { actions.push((AddLike, "添加相似文字", 106.0)); }
            if view.get_visual_wildcards() { actions.push((AddBodyPattern, "添加词内样式", 106.0)); }
        } else if view.get_visual_wildcards() {
            actions.push((AddNamePattern, "添加名称样式", 106.0));
        }
        actions.extend([(MoveUp, "上移", 54.0), (MoveDown, "下移", 54.0), (Remove, "删除所选", 80.0)]);
        let available = view.get_visual_width();
        let (mut x, mut y) = (3.0, 3.0);
        let tools = actions.into_iter().map(|(action, label, width)| {
            if x > 3.0 && x + width + 3.0 > available {
                x = 3.0;
                y += 38.0;
            }
            let tool = WordListVisualTool { action, label: label.into(), x, y, width };
            x += width + 6.0;
            tool
        }).collect::<Vec<_>>();
        view.set_visual_tools(ModelRc::new(VecModel::from(tools)));
        view.set_visual_tools_height(y + 35.0);
    }

    pub(super) fn leave_visual(&self) {
        let Some(view) = self.view.upgrade() else { return };
        if view.get_visual_open() && view.get_visual_waiting() {
            let mut state = self.visual.borrow_mut();
            if let Some(cancel) = state.cancel.take() { cancel.store(true, Ordering::Release); }
            view.set_visual_waiting(false);
            view.set_visual_status("已取消，请继续编辑。".into());
            view.invoke_focus_visual(0);
            return;
        }
        self.reset_visual();
        view.invoke_focus_visual_button();
    }

    pub(super) fn select_visual(&self, index: i32, toggle: bool) {
        self.with_visual(|draft, view| {
            if let Some(path) = draft.visible.get(index as usize) {
                draft.path = path.clone();
                if toggle {
                    let node = draft.root.at_mut(&draft.path);
                    if !node.children.is_empty() { node.collapsed = !node.collapsed; }
                    draft.publish(view);
                } else {
                    draft.show_selection(view);
                }
            }
        });
    }

    pub(super) fn move_visual_selection(&self, right: bool) {
        self.with_visual(|draft, view| {
            let node = draft.root.at_mut(&draft.path);
            if !node.children.is_empty() && node.collapsed == right {
                node.collapsed = !right;
            } else if right && !node.children.is_empty() {
                draft.path.push(0);
            } else if !right {
                draft.path.pop();
            }
            draft.publish(view);
        });
    }

    pub(super) fn visual_relation(&self, index: i32) {
        self.with_visual(|draft, view| {
            let next = match index { 0 => Kind::All, 1 => Kind::Any, 2 => Kind::Not, _ => return };
            let mut root = draft.root.clone();
            let node = root.at_mut(&draft.path);
            if !matches!(node.kind, Kind::All | Kind::Any | Kind::Not) { return; }
            if next == Kind::Not && node.children.len() > 1 {
                let children = std::mem::take(&mut node.children);
                node.children.push(Node { children, ..Node::of(node.kind) });
            }
            node.kind = next;
            if root.within_budget() {
                draft.root = root;
                view.set_visual_status("".into());
            } else {
                view.set_visual_status("当前条目的条件组已到可视编辑上限。".into());
            }
            draft.publish(view);
        });
    }

    pub(super) fn edit_visual(&self, field: i32, text: &str) {
        self.with_visual(|draft, view| {
            let node = draft.root.at_mut(&draft.path);
            let limit = match (node.kind, field) { (Kind::LineRange, _) => 10, (Kind::Near, 2) => 5, _ => MAX_EXPRESSION };
            if text.contains(['\r', '\n', '\0']) || text.encode_utf16().count() > limit {
                draft.show_selection(view);
                return;
            }
            if matches!(node.kind, Kind::Contains | Kind::LegacyLike) && field == 0 {
                node.text = text.to_owned();
            } else if matches!(node.kind, Kind::LineRange | Kind::Near) && (0..3).contains(&field) {
                let mut inputs = node.input_values();
                inputs[field as usize] = text.to_owned();
                node.inputs = Some(inputs);
            }
            view.set_visual_status("".into());
            draft.publish(view);
        });
    }

    pub(super) fn visual_action(&self, action: WordListVisualAction) {
        self.with_visual(|draft, view| {
            if !draft.change_structure(action) {
                view.set_visual_status("当前条目的条件组已到可视编辑上限。".into());
                return;
            }
            view.set_visual_status("".into());
            draft.publish(view);
            match action {
                WordListVisualAction::AddText | WordListVisualAction::AddGroup | WordListVisualAction::AddNear
                | WordListVisualAction::AddLike | WordListVisualAction::LimitLines | WordListVisualAction::AddVisualPattern
                | WordListVisualAction::AddNamePattern | WordListVisualAction::AddBodyPattern => view.invoke_focus_visual(0),
                WordListVisualAction::MoveUp | WordListVisualAction::MoveDown => view.invoke_focus_visual_tree(),
                _ => {}
            }
        });
    }

    pub(super) fn apply_visual(&self) {
        let Some(view) = self.view.upgrade() else { return };
        if !view.get_visual_open() || view.get_visual_waiting() { return; }
        let mut state = self.visual.borrow_mut();
        let Some(draft) = state.draft.as_mut() else { return };
        let mut node = draft.root.clone();
        let mut path = Vec::new();
        if let Err((field, part, message)) = node.prepare(&mut path) {
            for depth in 0..path.len() { draft.root.at_mut(&path[..depth]).collapsed = false; }
            draft.path = path;
            draft.publish(&view);
            view.set_visual_status(message.into());
            if let Some(part) = part { view.invoke_focus_visual_pattern(part as i32, field as i32); }
            else { view.invoke_focus_visual(field as i32); }
            return;
        }
        let Ok(condition) = serde_json::to_value(&node) else {
            view.set_visual_status("无法读取当前条目的条件。".into());
            return;
        };
        let unchanged = !view.get_visual_new() && condition == draft.original;
        drop(state);
        if unchanged { self.leave_visual(); }
        else {
            view.set_visual_status("".into());
            self.request_visual(&view, Input::Condition(condition));
        }
    }

    fn with_visual(&self, edit: impl FnOnce(&mut Draft, &RuleWordListEditorWindow)) {
        let Some(view) = self.view.upgrade() else { return };
        if !view.get_visual_open() || view.get_visual_waiting() { return; }
        if let Some(draft) = self.visual.borrow_mut().draft.as_mut() { edit(draft, &view); }
    }
}
