use super::{make_node, name_condition, Domain, Node};
use crate::{desktop_shell, finish_deferred_session_notice, folder_picker, history_tasks, post, require,
    search_scope::Policy, submit, Command, NameWorkPart, NameWorkRow, Peer, Result, SearchWindow, TemporaryNameWindow};
use serde_json::{json, Value};
use slint::{ComponentHandle, ModelRc, VecModel};
use std::{cell::{Cell, RefCell}, collections::{BTreeMap, BTreeSet}, path::{Path, PathBuf}, rc::Rc,
    sync::{mpsc, Arc, atomic::{AtomicBool, Ordering}}};

const KINDS: [&str; 10] = ["Contains", "StartsWith", "EndsWith", "Equals", "Pattern", "NoExtension",
    "All", "Any", "Not", "WordList"];
const CAPTIONS: [&str; 10] = ["包含", "开头", "结尾", "相同", "名称样式", "无扩展名",
    "同时满足", "满足其中之一", "不满足", "本地词表"];
const PARTS: [&str; 6] = ["Text", "AnyText", "OneCharacter", "LegacyCharacter", "LegacyWordStart", "LegacyWordEnd"];
const ENCODINGS: [&str; 7] = ["Automatic", "Utf8", "Utf16LittleEndian", "Utf16BigEndian",
    "Utf32LittleEndian", "Utf32BigEndian", "Chinese"];

pub(crate) enum Action {
    Validate { generation: i32, condition: Value, full_path: bool },
    Preview { generation: i32, reference: Value, cancel: Arc<AtomicBool> },
}

fn group(kind: &str) -> bool { matches!(kind, "All" | "Any" | "Not") }

use crate::task_conditions::name_label as label;

pub(crate) fn from_ui(ui: &SearchWindow) -> Option<Value> {
    let value = ui.get_name_condition_json();
    if value.is_empty() { None } else {
        Some(serde_json::from_str(value.as_str()).unwrap_or_else(|_| Value::String(value.into())))
    }
}

pub(crate) fn render_main(ui: &SearchWindow, condition: Option<&Value>) {
    let Some(condition) = condition else {
        ui.set_name_condition_json("".into());
        ui.set_name_condition_caption("名称条件…".into());
        ui.set_name_condition_description("设置开头、结尾、可变样式或组合条件".into());
        return;
    };
    let description = describe(condition);
    let brief = label(condition);
    let mut length = 0;
    let prefix = brief.chars().take_while(|ch| {
        length += ch.len_utf16();
        length <= 16
    }).collect::<String>();
    ui.set_name_condition_json(condition.to_string().into());
    ui.set_name_condition_caption(format!("名称条件：{prefix}{}", if prefix == brief { "" } else { "…" }).into());
    ui.set_name_condition_description(description.into());
}

pub(crate) use crate::task_conditions::describe_name as describe;

pub(crate) fn validate(condition: &Value) -> Result<()> {
    let mut characters = 0;
    let mut parts = 0;
    let mut count = 0;
    fn walk(value: &Value, depth: usize, count: &mut usize, parts: &mut usize, characters: &mut usize) -> Result<()> {
        *count += 1;
        let invalid = "请检查名称文字和组合条件；文字或条件较多时，请分成较小的条件。";
        require(depth <= 8 && *count <= 768 && value.as_object().is_some_and(|object|
            object.keys().all(|key| matches!(key.as_str(), "type" | "text" | "parts" | "children" | "fromStart" |
                "toEnd" | "wholeWords" | "wordList" | "wordListSource"))), invalid)?;
        let kind = value["type"].as_str().filter(|kind| KINDS.contains(kind)).ok_or(invalid)?;
        let name = value["text"].as_str().ok_or(invalid)?;
        let children = value["children"].as_array().ok_or(invalid)?;
        let pieces = value["parts"].as_array().ok_or(invalid)?;
        let flags = ["fromStart", "toEnd", "wholeWords"];
        require(flags.iter().all(|key| value[*key].is_null() || value[*key].is_boolean()), invalid)?;
        let anchors = value["fromStart"] == true || value["toEnd"] == true;
        let whole = value["wholeWords"] == true;
        *parts += pieces.len();
        require(children.len() <= 64 && pieces.len() <= 64 && *parts <= 384, invalid)?;
        require((value["wordList"].is_null() || matches!(kind, "WordList" | "Any")) &&
            (value["wordListSource"].is_null() || kind == "Any" && value["wordList"].is_object()), invalid)?;
        let valid = match kind {
            "All" | "Any" | "Not" => name.is_empty() && pieces.is_empty() && !anchors && !whole && !children.is_empty() &&
                (kind != "Not" || children.len() == 1) && (value["wordList"].is_null() ||
                    value["wordListSource"]["entries"].as_u64() == Some(children.len() as u64)),
            "Pattern" => name.is_empty() && children.is_empty() && super::pattern_parts(value),
            "WordList" => name.is_empty() && children.is_empty() && pieces.is_empty() && !anchors && !whole &&
                value["wordList"]["path"].as_str().is_some_and(|path| !path.is_empty() && !path.contains('\0')),
            "NoExtension" => name.is_empty() && children.is_empty() && pieces.is_empty() && !anchors && !whole,
            _ => !name.is_empty() && children.is_empty() && pieces.is_empty() && !anchors,
        };
        require(valid, invalid)?;
        for text in std::iter::once(name).chain(pieces.iter().filter_map(|part| part["text"].as_str())) {
            let length = text.encode_utf16().count();
            *characters += length;
            require(length <= 1024 && *characters <= 8192 && !text.contains(['\r','\n','\0']), invalid)?;
        }
        for child in children { walk(child, depth + 1, count, parts, characters)?; }
        Ok(())
    }
    walk(condition, 1, &mut count, &mut parts, &mut characters)
}

pub(crate) fn execute(action: Action, peer: &mut Peer, data: &Path, root: &Path, policy: &Policy, weak: &slint::Weak<SearchWindow>) {
    let (generation, outcome) = match action {
        Action::Validate { generation, condition, full_path } => {
            let outcome = (|| -> Result<Value> {
                validate(&condition)?;
                let request = json!({ "roots": [data], "nameCondition": condition,
                    "nameScope": if full_path { "FullPath" } else { "Name" } });
                let result = history_tasks::normalize(&mut |operation, payload| peer.call(operation, payload), &request)?;
                validate(&result["nameCondition"])?;
                Ok(result["nameCondition"].clone())
            })();
            (generation, outcome)
        }
        Action::Preview { generation, reference, cancel } => {
            let outcome = (|| -> Result<Value> {
                let path = Path::new(reference["path"].as_str().ok_or("词表路径无效")?);
                super::temporary_sources::check_source_file(path, &root.join("files"), policy)?;
                peer.read_body_source("wordList", json!({"reference": reference, "kind": "Name"}), &cancel)
                    .map_err(word_list_error)
            })();
            (generation, outcome)
        }
    };
    let (text, success) = match outcome {
        Ok(value) => (value.to_string(), true),
        Err(error) => (error.to_string(), false),
    };
    post(weak, move |ui| ui.invoke_name_condition_result(text.into(), generation, success));
}

fn word_list_error(error: Box<dyn std::error::Error>) -> Box<dyn std::error::Error> {
    let text = error.to_string();
    match text.strip_prefix("Host wordList: ").and_then(|value| serde_json::from_str::<String>(value).ok()) {
        Some(message) if !message.trim().is_empty() => message.into(),
        _ => error,
    }
}

fn parsed_node(source: &Value, next: &mut u64, depth: usize) -> Result<Node> {
    let mut node = Node::from_json(source, next, depth, Domain::Name)?;
    fn restore(node: &mut Node) {
        if node.kind() == "Pattern" {
            node.raw = node.original["text"].as_str().unwrap_or_default().to_owned();
        }
        if node.original["wordList"].is_object() && node.kind() != "WordList" {
            let mut reference = node.original["wordList"].clone();
            if node.original["wordListSource"]["sha256"].is_string() {
                reference["previewSha256"] = node.original["wordListSource"]["sha256"].clone();
            }
            node.original = name_condition("WordList", "");
            node.original["wordList"] = reference;
            node.children.clear();
        }
        for child in &mut node.children { restore(child); }
    }
    restore(&mut node);
    Ok(node)
}

enum Pending { Apply, Preview { node: u64, reference: Value, cancel: Arc<AtomicBool> } }

pub(crate) fn verified_word_list(reference: &Value, result: &Value) -> Result<Value> {
    let source = &result["source"];
    let hash = source["sha256"].as_str().filter(|hash| crate::package_entry::hex(hash)).ok_or("无法确认词表摘要")?;
    let entries = source["entries"].as_u64().filter(|count| (1..=64).contains(count)).ok_or("名称词表最多包含64条有效条件")?;
    let encoding = source["encoding"].as_str().filter(|encoding| !encoding.trim().is_empty() && encoding.encode_utf16().count() <= 32);
    let changed = source["changedSincePreview"].as_bool();
    let expected_changed = reference["previewSha256"].as_str().is_some_and(|previous| !previous.eq_ignore_ascii_case(hash));
    let dates_valid = ["modified", "loadedAt"].iter().all(|key| source[*key].as_str().is_some_and(|text|
        chrono::DateTime::parse_from_rfc3339(text).is_ok() && !text.starts_with("0001-01-01T00:00:00")));
    let sample = result["sample"].as_array();
    require(source["path"] == reference["path"] && encoding.is_some() &&
        source["bytes"].as_u64().is_some_and(|bytes| (1..=1024 * 1024).contains(&bytes)) && dates_valid &&
        changed == Some(expected_changed) && sample.is_some_and(|rows| rows.len() <= (entries as usize).min(10) &&
            rows.iter().all(|row| row["line"].as_u64().is_some_and(|line| line >= 1) && row["text"].is_string())) &&
        (result["hasNameBooleanWords"].is_null() || result["hasNameBooleanWords"].is_boolean()), "无法确认词表读取结果")?;
    let mut confirmed = reference.clone();
    confirmed["previewSha256"] = json!(hash);
    Ok(confirmed)
}

pub(crate) fn word_list_preview(result: &Value) -> (String, String) {
    let rows = result["sample"].as_array().expect("verified word list sample");
    let sample = rows.iter().map(|row| format!("{}　{}", row["line"].as_u64().unwrap(), row["text"].as_str().unwrap()))
        .collect::<Vec<_>>().join("\n");
    let mut status = format!("{} 条 · {}", result["source"]["entries"].as_u64().unwrap(),
        result["source"]["encoding"].as_str().unwrap());
    if result["source"]["changedSincePreview"] == true { status.push_str(" · 内容已更新"); }
    let boolean_words = rows.iter().any(|row| row["text"].as_str().unwrap().split(|c: char|
        c.is_whitespace() || matches!(c, '(' | ')')).any(|word| matches!(word, "AND" | "OR" | "NOT")));
    if result["hasNameBooleanWords"] == true || boolean_words {
        status.push_str(" · 词表中的 AND/OR/NOT 按名称文字处理。");
    } else if result["hasNameBooleanWords"].is_null() && result["source"]["entries"].as_u64().unwrap() > rows.len() as u64 {
        status.push_str(" · 仅核对了预览行的组合词，请检查其余内容");
    }
    (sample, status)
}

struct Editor {
    node: Node,
    selected: u64,
    next: u64,
    expanded: BTreeSet<u64>,
    hidden_whole_drafts: BTreeMap<u64, bool>,
    pattern_drafts: BTreeMap<u64, (Value, Value, Value)>,
    word_list_drafts: BTreeMap<u64, Value>,
    word_list_previews: BTreeMap<u64, (String, String)>,
    word_list_expanded: BTreeSet<u64>,
    word_list_options: BTreeMap<u64, (i32, bool)>,
    queued_encoding: Option<i32>,
    checked: bool,
    initial_text: String,
    initial_json: String,
    scope: i32,
    pending: Option<(i32, Pending)>,
}

impl Editor {
    fn pattern_part_count(&self) -> usize {
        fn active(node: &Node) -> usize {
            node.original["parts"].as_array().map_or(0, Vec::len) + node.children.iter().map(active).sum::<usize>()
        }
        active(&self.node) + self.pattern_drafts.values().map(|(parts, _, _)| parts.as_array().map_or(0, Vec::len)).sum::<usize>()
    }

    fn open(ui: &SearchWindow) -> Result<Self> {
        let text: String = ui.get_name_input().into();
        let source = from_ui(ui).unwrap_or_else(|| name_condition("Contains", &text));
        let mut next = 1;
        let node = parsed_node(&source, &mut next, 1)?;
        let selected = node.key;
        Ok(Self { node, selected, next, expanded: BTreeSet::from([selected]), hidden_whole_drafts: BTreeMap::new(), pattern_drafts: BTreeMap::new(), word_list_drafts: BTreeMap::new(), word_list_previews: BTreeMap::new(), word_list_expanded: BTreeSet::new(), word_list_options: BTreeMap::new(), queued_encoding: None, checked: false,
            initial_text: text, initial_json: ui.get_name_condition_json().into(), scope: ui.get_name_scope_input(), pending: None })
    }

    fn current(&self, ui: &SearchWindow) -> bool {
        ui.get_section() == 0 && ui.get_ready() && ui.get_owned_dialog_open() && !ui.get_exit_pending() &&
            !ui.get_exit_preparing() && ui.get_name_scope_input() == self.scope &&
            ui.get_name_input().as_str() == self.initial_text && ui.get_name_condition_json().as_str() == self.initial_json
    }

    fn read_fields(&mut self, view: &TemporaryNameWindow) {
        let node = self.node.find_mut(self.selected).expect("selected name condition");
        if node.kind() == "WordList" {
            if view.get_word_list_sample_open() { self.word_list_expanded.insert(node.key); }
            else { self.word_list_expanded.remove(&node.key); }
            self.word_list_options.insert(node.key, (view.get_word_list_encoding(), view.get_word_list_whole()));
        }
        match node.kind() {
            "Contains" | "StartsWith" | "EndsWith" | "Equals" => {
                node.raw = view.get_match_text().into();
                node.original["wholeWords"] = json!(view.get_whole_words());
            }
            "Pattern" => {
                node.original["wholeWords"] = json!(view.get_whole_words());
                node.original["fromStart"] = json!(view.get_from_start());
                node.original["toEnd"] = json!(view.get_to_end());
            }
            "WordList" if node.original["wordList"].is_object() => {
                let reference = &mut node.original["wordList"];
                reference["matchWholeName"] = json!(view.get_word_list_whole());
            }
            _ => {}
        }
    }

    fn render_fields(&self, view: &TemporaryNameWindow) {
        let current = self.node.find(self.selected).expect("selected name condition");
        let kind = KINDS.iter().position(|kind| *kind == current.kind()).unwrap_or_default();
        view.set_kind(kind as i32);
        view.set_match_text(current.raw.clone().into());
        view.set_whole_words(current.original["wholeWords"] == true);
        view.set_from_start(current.original["fromStart"] == true);
        view.set_to_end(current.original["toEnd"] == true);
        let word_list = &current.original["wordList"];
        view.set_word_list_path(word_list["path"].as_str().unwrap_or_default().into());
        let options = self.word_list_options.get(&current.key).copied().unwrap_or_else(||
            (ENCODINGS.iter().position(|encoding| word_list["encoding"] == *encoding).unwrap_or_default() as i32,
             word_list["matchWholeName"] != false));
        view.set_word_list_encoding(options.0);
        view.set_word_list_whole(options.1);
        let preview = (current.kind() == "WordList").then(|| self.word_list_previews.get(&current.key)).flatten();
        let word_list_status = match word_list["path"].as_str().filter(|path| !path.is_empty()) {
            Some(path) => {
                let name = Path::new(path).file_name().and_then(|name| name.to_str()).unwrap_or(path);
                format!("{} · {} · 英文分号（;）可分隔名称条件。", name,
                    preview.map(|(_, status)| status.as_str()).unwrap_or("开始扫描时读取"))
            }
            None => "每行一个名称条件。英文分号（;）可分隔名称条件。".to_owned(),
        };
        view.set_word_list_status(word_list_status.into());
        view.set_word_list_sample(preview.map(|(sample, _)| sample.as_str()).unwrap_or("").into());
        view.set_word_list_has_preview(preview.is_some());
        view.set_word_list_sample_open(current.kind() == "WordList" && self.word_list_expanded.contains(&current.key));
        let parts = current.original["parts"].as_array().into_iter().flatten().map(|part| NameWorkPart {
            kind: PARTS.iter().position(|kind| part["type"] == *kind).unwrap_or_default() as i32,
            text: part["text"].as_str().unwrap_or_default().into(),
        }).collect::<Vec<_>>();
        view.set_parts(ModelRc::new(VecModel::from(parts)));
        view.set_scope_label(CAPTIONS[kind].into());
        view.set_can_remove(self.node.parent(self.selected).is_some());
        view.set_can_move_up(self.neighbour(-1).is_some());
        view.set_can_move_down(self.neighbour(1).is_some());
    }

    fn rows(&self) -> Vec<Entry> {
        fn gather(node: &Node, path: String, depth: i32, parents: &mut Vec<u64>, entries: &mut Vec<Entry>) {
            let relation = node.kind();
            let kind = KINDS.iter().position(|kind| *kind == relation).unwrap_or_default();
            let caption = CAPTIONS[kind];
            let badge = match relation { "All" => "AND", "Any" => "OR", "Not" => "NOT", "Contains" => "名称", _ => caption };
            let summary = if group(relation) {
                format!("{badge} · {} 个直接条件", node.children.len())
            } else if relation == "Pattern" {
                label(&node.original)
            } else if relation == "WordList" {
                label(&node.original)
            } else if node.raw.is_empty() || relation == "NoExtension" {
                caption.to_owned()
            } else {
                format!("{caption} · {}", node.raw)
            };
            entries.push(Entry { row: NameWorkRow { key: node.key as i32, depth, badge: badge.into(), summary: summary.into(),
                relation: caption.into(), path: path.clone().into(), status: "待校验".into(), group: group(relation), expanded: false },
                parents: parents.clone(), kind });
            parents.push(node.key);
            for (index, child) in node.children.iter().enumerate() {
                let path = if depth == 0 { (index + 1).to_string() } else { format!("{path}.{}", index + 1) };
                gather(child, path, depth + 1, parents, entries);
            }
            parents.pop();
        }
        let mut rows = Vec::new();
        gather(&self.node, "根".into(), 0, &mut Vec::new(), &mut rows);
        rows
    }

    fn render_rows(&self, view: &TemporaryNameWindow) {
        let rows = self.rows();
        let query = view.get_query().to_lowercase();
        let find = |row: &Entry| row.row.summary.to_lowercase().contains(&query) || row.row.relation.to_lowercase().contains(&query);
        let matches = rows.iter().filter(|row| !query.is_empty() && find(row)).collect::<Vec<_>>();
        let selected = rows.iter().find(|entry| entry.row.key as u64 == self.selected).expect("selected name row");
        let current_group = if selected.row.group { Some(self.selected) } else { selected.parents.last().copied() };
        view.set_in_group(current_group.is_some());
        view.set_selected_key(self.selected as i32);
        view.set_logic_path(format!("根 · {}", selected.row.path).into());
        view.set_groups(rows.iter().filter(|row| row.row.group).count() as i32);
        view.set_nodes(rows.len() as i32);
        view.set_hits(matches.len() as i32);
        view.set_complete_text(if view.get_show_complete() {
            rows.iter().map(|row| format!("{}{} · {}", "  ".repeat(row.parents.len()), row.row.path, row.row.summary)).collect::<Vec<_>>().join("\n").into()
        } else { "".into() });
        let outline = rows.iter().filter(|row| row.parents.iter().all(|parent| self.expanded.contains(parent)) ||
            matches.iter().any(|hit| hit.row.key == row.row.key || hit.parents.contains(&(row.row.key as u64)))).map(|entry| {
                let mut row = entry.row.clone();
                row.expanded = self.expanded.contains(&(row.key as u64));
                row
            }).collect::<Vec<_>>();
        view.set_outline(ModelRc::new(VecModel::from(outline)));
        let filter = view.get_overview_query().to_lowercase();
        let logic = ["", "All", "Any", "Not"].get(view.get_overview_logic().max(0) as usize).copied().unwrap_or_default();
        let overview = rows.iter().filter(|entry| {
            let row = &entry.row;
            (match view.get_overview_kind() { 0 => !row.group, 2 => row.group, _ => true }) &&
                (logic.is_empty() || KINDS[entry.kind] == logic || entry.parents.iter().any(|key|
                    self.node.find(*key).is_some_and(|node| node.kind() == logic))) &&
                (!view.get_current_group() || current_group.is_none_or(|key| entry.parents.contains(&key) || as_key(row) == key)) &&
                (filter.is_empty() || row.summary.to_lowercase().contains(&filter) || row.relation.to_lowercase().contains(&filter))
        }).map(|entry| {
            let mut row = entry.row.clone();
            if self.checked {
                if let Some(node) = self.node.find(as_key(&row)) {
                    row.status = if node.serialize(1, &mut 0).is_ok() { "通过".into() } else { "需检查".into() };
                }
            }
            row
        }).collect::<Vec<_>>();
        view.set_overview(ModelRc::new(VecModel::from(overview)));
    }

    fn choose(&mut self, key: u64, view: &TemporaryNameWindow, detail: bool) {
        let rows = self.rows();
        let Some(entry) = rows.iter().find(|entry| as_key(&entry.row) == key) else { return };
        self.read_fields(view);
        self.selected = key;
        self.expanded.extend(entry.parents.iter().copied());
        if detail { view.set_active_pane(2); }
        self.render_fields(view);
        self.render_rows(view);
    }

    fn value(&self) -> Result<Value> {
        let value = self.node.serialize(1, &mut 0)?;
        validate(&value)?;
        Ok(value)
    }

    fn validate_input(&mut self, view: &TemporaryNameWindow) -> Result<Value> {
        self.read_fields(view);
        self.checked = true;
        let value = self.value();
        self.render_rows(view);
        match value {
            Ok(value) => {
                view.set_error("".into());
                view.set_checked_summary("输入检查通过".into());
                Ok(value)
            }
            Err(error) => {
                let invalid = self.rows().into_iter().find(|entry|
                    self.node.find(as_key(&entry.row)).is_some_and(|node|
                        matches!(node.kind(), "Contains" | "StartsWith" | "EndsWith" | "Equals") && node.raw.is_empty()));
                if let Some(invalid) = invalid {
                    self.choose(as_key(&invalid.row), view, true);
                    view.invoke_focus_name_text();
                    view.set_error("请填写名称或路径文字。".into());
                } else {
                    view.set_error(error.to_string().into());
                }
                view.set_checked_summary("请检查输入".into());
                Err(error)
            }
        }
    }

    fn change_kind(&mut self, index: i32) -> Result<()> {
        let target = KINDS.get(index as usize).ok_or("名称匹配方式无效")?;
        let old = self.node.find(self.selected).expect("selected name condition");
        if old.kind() == *target { return Ok(()); }
        if *target == "Pattern" && !self.pattern_drafts.contains_key(&old.key) {
            require(self.pattern_part_count() < 384, "样式片段较多，请先移除一段。")?;
        }
        let wrap = group(target) && (!group(old.kind()) || *target == "Not");
        if wrap {
            require(self.node.node_count() < 768 && self.node.level(old.key).unwrap_or(9) + old.depth() <= 8,
                "条件较多或嵌套较深，暂时不能再包一层。")?;
        }
        let current = self.node.find_mut(self.selected).expect("selected name condition");
        if wrap {
            let key = self.next;
            self.next += 1;
            let child = std::mem::replace(current, make_node(key, target, Domain::Name));
            current.children.push(child);
            self.selected = key;
            self.expanded.insert(key);
            return Ok(());
        }
        let mut replacement = make_node(current.key, target, Domain::Name);
        if group(target) {
            replacement.children = std::mem::take(&mut current.children);
            if current.kind() == "Not" && replacement.children.first().is_some_and(|child| matches!(child.kind(), "All" | "Any")) {
                replacement.children = replacement.children.remove(0).children;
            }
        } else {
            require(!group(current.kind()), "请在逻辑结构中选择要编辑的具体条件。")?;
            replacement.raw = current.raw.clone();
            if current.kind() == "Pattern" {
                self.pattern_drafts.insert(current.key, (current.original["parts"].clone(),
                    current.original["fromStart"].clone(), current.original["toEnd"].clone()));
            }
            if current.kind() == "WordList" {
                self.word_list_drafts.insert(current.key, current.original["wordList"].clone());
            }
            if matches!(*target, "NoExtension" | "WordList") && (KINDS[..4].contains(&current.kind()) || current.kind() == "Pattern") {
                self.hidden_whole_drafts.insert(current.key, current.original["wholeWords"] == true);
            }
            if *target == "Pattern" {
                let (parts, from_start, to_end) = self.pattern_drafts.remove(&current.key).unwrap_or_else(||
                    (json!([{"type": "Text", "text": current.raw}]), json!(true), json!(true)));
                replacement.original["parts"] = parts;
                replacement.original["fromStart"] = from_start;
                replacement.original["toEnd"] = to_end;
                replacement.original["wholeWords"] = current.original["wholeWords"].clone();
            } else if KINDS[..4].contains(target) {
                replacement.original["wholeWords"] = current.original["wholeWords"].clone();
            } else if *target == "WordList" {
                replacement.original["wordList"] = self.word_list_drafts.remove(&current.key).unwrap_or(Value::Null);
            }
            if matches!(current.kind(), "NoExtension" | "WordList") && (*target == "Pattern" || KINDS[..4].contains(target)) {
                replacement.original["wholeWords"] = json!(self.hidden_whole_drafts.remove(&current.key).unwrap_or(false));
            }
        }
        *current = replacement;
        Ok(())
    }

    fn add_child(&mut self) -> Result<()> {
        require(self.node.node_count() < 768 && self.node.level(self.selected).unwrap_or(8) < 8,
            "条件较多或嵌套较深，请先移除一项再添加。")?;
        let node = self.node.find_mut(self.selected).expect("selected name condition");
        require(matches!(node.kind(), "All" | "Any") && node.children.len() < 64, "名称组最多64项。")?;
        self.expanded.insert(node.key);
        self.selected = self.next;
        self.next += 1;
        node.children.push(make_node(self.selected, "Contains", Domain::Name));
        Ok(())
    }

    fn neighbour(&self, direction: i32) -> Option<(u64, usize, usize)> {
        let parent = self.node.parent(self.selected)?;
        let index = parent.children.iter().position(|n| n.key == self.selected)?;
        let target = match direction { -1 => index.checked_sub(1)?, 1 => index + 1, _ => return None };
        (target < parent.children.len()).then_some((parent.key, index, target))
    }

    fn move_child(&mut self, direction: i32) -> Result<()> {
        let (key, index, target) = self.neighbour(direction).ok_or("条件已在边界。")?;
        self.node.find_mut(key).ok_or("子条件已变化")?.children.swap(index, target);
        Ok(())
    }

    fn remove_child(&mut self) -> Result<()> {
        let parent = self.node.parent(self.selected).ok_or("请先选择要移除的子条件")?;
        let key = parent.key;
        let last = parent.children.len() == 1;
        require(self.node.remove(self.selected), "子条件已变化")?;
        if last {
            // WPF Render recreates a blank condition for an empty group, including Not.
            self.node.find_mut(key).unwrap().children.push(make_node(self.next, "Contains", Domain::Name));
            self.next += 1;
        }
        self.selected = key;
        Ok(())
    }

    fn parts(&mut self) -> Result<&mut Vec<Value>> {
        self.node.find_mut(self.selected).and_then(|node| node.original["parts"].as_array_mut()).ok_or_else(|| "样式已变化".into())
    }
}

struct Entry { row: NameWorkRow, parents: Vec<u64>, kind: usize }
fn as_key(row: &NameWorkRow) -> u64 { row.key as u64 }

fn close(ui: &SearchWindow, view: &TemporaryNameWindow) {
    desktop_shell::hide_owned_window(ui, view.window());
    ui.set_owned_dialog_open(false);
    ui.invoke_focus_name_condition();
    finish_deferred_session_notice(ui);
}

fn edit_state(view: &TemporaryNameWindow, editor: &mut Editor, edit: impl FnOnce(&mut Editor) -> Result<()>) {
    editor.read_fields(view);
    match edit(editor) {
        Ok(()) => { editor.checked = false; view.set_error("".into()); view.set_checked_summary("".into()); }
        Err(error) => view.set_error(error.to_string().into()),
    }
    editor.hidden_whole_drafts.retain(|key, _| editor.node.find(*key).is_some());
    editor.pattern_drafts.retain(|key, _| editor.node.find(*key).is_some());
    editor.word_list_drafts.retain(|key, _| editor.node.find(*key).is_some());
    editor.word_list_previews.retain(|key, _| editor.node.find(*key).is_some());
    editor.word_list_expanded.retain(|key| editor.node.find(*key).is_some());
    editor.word_list_options.retain(|key, _| editor.node.find(*key).is_some());
    editor.render_fields(view);
    editor.render_rows(view);
}

#[cfg(test)]
#[test]
fn nested_name_moves_keep_identity_and_last_removal_creates_fresh_draft() -> Result<()> {
    let mut node = make_node(1, "All", Domain::Name);
    let mut group = make_node(2, "Any", Domain::Name);
    group.children = vec![make_node(3, "Contains", Domain::Name), make_node(4, "StartsWith", Domain::Name)];
    group.children[0].raw = "甲".into();
    group.children[1].raw = "乙".into();
    node.children = vec![group, make_node(5, "NoExtension", Domain::Name)];
    let mut e = Editor { node, selected: 3, next: 6, expanded: BTreeSet::from([1,2]),
        hidden_whole_drafts: BTreeMap::new(), pattern_drafts: BTreeMap::new(), word_list_drafts: BTreeMap::new(),
        word_list_previews: BTreeMap::new(), word_list_expanded: BTreeSet::new(), word_list_options: BTreeMap::new(),
        queued_encoding: None, checked: false, initial_text: String::new(), initial_json: String::new(), scope: 0, pending: None };
    assert!(e.move_child(-1).is_err());
    e.move_child(1)?;
    assert_eq!(e.selected, 3);
    assert!(e.move_child(1).is_err());
    assert_eq!(e.node.children[1].key, 5);
    assert_eq!(e.node.serialize(1, &mut 0)?["children"][0]["children"][1]["text"], "甲");
    e.remove_child()?;
    e.selected = 4;
    e.remove_child()?;
    assert_eq!(e.selected, 2);
    assert_eq!(e.node.children[0].children[0].key, 6);
    assert!(e.node.children[0].children[0].raw.is_empty());
    assert!(e.node.serialize(1, &mut 0).is_err());
    Ok(())
}

#[cfg(test)]
#[test]
fn name_draft_no_extension_preserves_literal_without_serializing_it() {
    let mut node = make_node(1, "Contains", Domain::Name);
    node.raw = "example-qa".into();
    node.original["wholeWords"] = json!(true);
    let mut editor = Editor { node, selected: 1, next: 2, expanded: BTreeSet::from([1]),
        hidden_whole_drafts: BTreeMap::new(), pattern_drafts: BTreeMap::new(), word_list_drafts: BTreeMap::new(), word_list_previews: BTreeMap::new(), word_list_expanded: BTreeSet::new(), word_list_options: BTreeMap::new(), queued_encoding: None, checked: false, initial_text: String::new(),
        initial_json: String::new(), scope: 0, pending: None };
    editor.change_kind(5).unwrap();
    let frozen = editor.node.serialize(1, &mut 0).unwrap();
    assert_eq!(frozen["type"], "NoExtension");
    assert_eq!(frozen["text"], "");
    assert_eq!(frozen["wholeWords"], false);
    editor.change_kind(3).unwrap();
    let restored = editor.node.serialize(1, &mut 0).unwrap();
    assert_eq!(restored["text"], "example-qa");
    assert_eq!(restored["wholeWords"], true);
}

#[cfg(test)]
#[test]
fn name_draft_pattern_and_literal_keep_separate_drafts() {
    let mut node = make_node(1, "Contains", Domain::Name);
    node.raw = "literal".into();
    let mut editor = Editor { node, selected: 1, next: 2, expanded: BTreeSet::from([1]),
        hidden_whole_drafts: BTreeMap::new(), pattern_drafts: BTreeMap::new(), word_list_drafts: BTreeMap::new(), word_list_previews: BTreeMap::new(), word_list_expanded: BTreeSet::new(), word_list_options: BTreeMap::new(), queued_encoding: None, checked: false,
        initial_text: String::new(), initial_json: String::new(), scope: 0, pending: None };
    editor.change_kind(4).unwrap();
    editor.node.original["parts"][0]["text"] = json!("pattern");
    editor.node.original["fromStart"] = json!(false);
    editor.change_kind(5).unwrap();
    editor.change_kind(3).unwrap();
    assert_eq!(editor.node.raw, "literal");
    editor.change_kind(4).unwrap();
    assert_eq!(editor.node.original["parts"][0]["text"], "pattern");
    assert_eq!(editor.node.original["fromStart"], false);
}

#[cfg(test)]
#[test]
fn name_draft_word_list_and_literal_keep_separate_drafts() {
    let mut node = make_node(1, "Contains", Domain::Name);
    node.raw = "literal".into();
    node.original["wholeWords"] = json!(true);
    let mut editor = Editor { node, selected: 1, next: 2, expanded: BTreeSet::from([1]),
        hidden_whole_drafts: BTreeMap::new(), pattern_drafts: BTreeMap::new(), word_list_drafts: BTreeMap::new(), word_list_previews: BTreeMap::new(), word_list_expanded: BTreeSet::new(), word_list_options: BTreeMap::new(), queued_encoding: None,
        checked: false, initial_text: String::new(), initial_json: String::new(), scope: 0, pending: None };
    editor.change_kind(9).unwrap();
    let reference = json!({"path":"C:\\qa\\names.txt","encoding":"Utf8","matchWholeName":true,"previewSha256":"A".repeat(64)});
    editor.node.original["wordList"] = reference.clone();
    editor.change_kind(3).unwrap();
    let literal = editor.node.serialize(1, &mut 0).unwrap();
    assert_eq!(literal["text"], "literal");
    assert_eq!(literal["wholeWords"], true);
    assert!(literal["wordList"].is_null());
    editor.change_kind(9).unwrap();
    assert_eq!(editor.node.original["wordList"], reference);
}

#[cfg(test)]
#[test]
fn name_draft_pattern_group_wrap_keeps_existing_node_at_budget() {
    let mut node = make_node(1, "Pattern", Domain::Name);
    node.original["parts"] = json!([{"type":"Text","text":"example"}]);
    let saved = (json!([{"type":"Text","text":"saved"}]), json!(true), json!(true));
    let pattern_drafts = (2..386).map(|key| (key, saved.clone())).collect();
    let mut editor = Editor { node, selected: 1, next: 1000, expanded: BTreeSet::from([1]),
        hidden_whole_drafts: BTreeMap::new(), pattern_drafts, word_list_drafts: BTreeMap::new(), word_list_previews: BTreeMap::new(), word_list_expanded: BTreeSet::new(), word_list_options: BTreeMap::new(), queued_encoding: None,
        checked: false, initial_text: String::new(), initial_json: String::new(), scope: 0, pending: None };
    editor.change_kind(6).unwrap();
    assert_eq!(editor.node.kind(), "All");
    assert_eq!(editor.node.children[0].kind(), "Pattern");
    assert_eq!(editor.node.children[0].original["parts"][0]["text"], "example");
}

#[cfg(test)]
#[test]
fn name_draft_pattern_budget_counts_saved_and_active_parts() {
    let node = make_node(1, "Contains", Domain::Name);
    let saved = (json!([{"type":"Text","text":"saved"}]), json!(true), json!(true));
    let pattern_drafts = (2..386).map(|key| (key, saved.clone())).collect();
    let mut editor = Editor { node, selected: 1, next: 1000, expanded: BTreeSet::from([1]),
        hidden_whole_drafts: BTreeMap::new(), pattern_drafts, word_list_drafts: BTreeMap::new(), word_list_previews: BTreeMap::new(), word_list_expanded: BTreeSet::new(), word_list_options: BTreeMap::new(), queued_encoding: None,
        checked: false, initial_text: String::new(), initial_json: String::new(), scope: 0, pending: None };
    assert_eq!(editor.pattern_part_count(), 384);
    assert!(editor.change_kind(4).is_err());
    editor.pattern_drafts.remove(&2);
    editor.change_kind(4).unwrap();
    assert_eq!(editor.pattern_part_count(), 384);
}

#[cfg(test)]
#[test]
fn name_word_list_confirmation_preserves_reference_until_valid() {
    let reference = json!({"path":"C:\\qa\\names.txt","encoding":"Utf8","matchWholeName":true,"previewSha256":null});
    let hash = "A".repeat(64);
    let mut result = json!({"source":{"path":"C:\\qa\\names.txt","encoding":"UTF-8","bytes":5,"sha256":hash,
        "modified":"2026-12-12T00:00:00Z","loadedAt":"2026-12-12T00:00:01Z","entries":1,"changedSincePreview":false},
        "sample":[{"line":1,"text":"test"}],"hasNameBooleanWords":false});
    let confirmed = verified_word_list(&reference, &result).unwrap();
    assert_eq!(confirmed["previewSha256"], "A".repeat(64));
    result["source"]["path"] = json!("C:\\qa\\other.txt");
    assert!(verified_word_list(&reference, &result).is_err());
    assert!(reference["previewSha256"].is_null());
    result["source"]["path"] = reference["path"].clone();
    result["source"]["entries"] = json!(65);
    assert!(verified_word_list(&reference, &result).is_err());
}

#[cfg(test)]
#[test]
fn name_word_list_error_displays_the_underlying_message() {
    assert_eq!(word_list_error("Host wordList: \"词表编码无效\"".into()).to_string(), "词表编码无效");
    let message = "无法读取\n请检查\"编码\"";
    let wrapped = format!("Host wordList: {}", serde_json::to_string(message).unwrap());
    assert_eq!(word_list_error(wrapped.into()).to_string(), message);
    assert_eq!(word_list_error("读取来源已取消".into()).to_string(), "读取来源已取消");
    assert_eq!(word_list_error("Host wordList: {bad json}".into()).to_string(), "Host wordList: {bad json}");
}

#[cfg(test)]
#[test]
fn name_word_list_sample_renders_line_numbers_and_boolean_note() {
    let result = json!({"source":{"entries":2,"encoding":"UTF-8","changedSincePreview":true},
        "sample":[{"line":3,"text":"(AND) file"},{"line":8,"text":"name"}],"hasNameBooleanWords":false});
    let (sample, status) = word_list_preview(&result);
    assert_eq!(sample, "3　(AND) file\n8　name");
    assert!(status.contains("内容已更新"));
    assert!(status.contains("AND/OR/NOT 按名称文字处理"));
}

fn begin_word_list_read(ui: &SearchWindow, view: &TemporaryNameWindow, draft: &mut Editor, sender: &mpsc::SyncSender<Command>, serial: &Cell<i32>, active: &Cell<Option<i32>>, reference: Value) {
    if ui.get_busy() { return; }
    let generation = serial.get().wrapping_add(1);
    serial.set(generation);
    let cancel = Arc::new(AtomicBool::new(false));
    view.set_error("".into());
    submit(ui, sender, Command::NameCondition(Action::Preview { generation, reference: reference.clone(), cancel: cancel.clone() }));
    if ui.get_busy() {
        active.set(Some(generation));
        draft.pending = Some((generation, Pending::Preview { node: draft.selected, reference, cancel }));
        view.set_busy(true);
    }
}

fn restore_word_list_encoding(draft: &mut Editor, view: &TemporaryNameWindow, node: u64) {
    let encoding = draft.node.find(node).and_then(|n| n.original["wordList"]["encoding"].as_str()).unwrap_or(ENCODINGS[0]);
    let index = ENCODINGS.iter().position(|v| *v == encoding).unwrap_or(0) as i32;
    draft.word_list_options.insert(node, (index, view.get_word_list_whole()));
    view.set_word_list_encoding(index);
}

pub(crate) fn wire(ui: &SearchWindow, view: &TemporaryNameWindow, tx: &mpsc::SyncSender<Command>, picker_start: PathBuf, ordinary: bool) {
    let editor = Rc::new(RefCell::new(None::<Editor>));
    let generation = Rc::new(Cell::new(0i32));
    let inflight = Rc::new(Cell::new(None::<i32>));
    let (main, dialog, state) = (ui.as_weak(), view.as_weak(), editor.clone());
    ui.on_edit_name_condition(move || {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        if ui.get_section() != 0 || ui.get_owned_dialog_open() || ui.get_busy() || ui.get_exit_pending() ||
            ui.get_exit_preparing() || ui.get_index_running() || !ui.get_start_pending_key().is_empty() || ui.get_start_record_error() { return; }
        match Editor::open(&ui) {
            Ok(draft) => {
                view.set_ui_font(ui.get_ui_font());
                view.set_dark(ui.get_dark());
                view.set_full_path(draft.scope == 1);
                view.set_query("".into());
                view.set_overview_query("".into());
                view.set_error("".into());
                view.set_checked_summary("".into());
                view.set_busy(false);
                view.set_active_pane(if view.get_view_mode() == 2 { 1 } else { 0 });
                draft.render_fields(&view);
                draft.render_rows(&view);
                *state.borrow_mut() = Some(draft);
                ui.set_owned_dialog_open(true);
                if let Err(error) = desktop_shell::show_owned_window(&ui, view.window()) {
                    ui.set_owned_dialog_open(false);
                    *state.borrow_mut() = None;
                    ui.set_status(format!("无法打开名称条件：{error}").into());
                } else { view.invoke_focus_query(); }
            }
            Err(error) => ui.set_status(error.to_string().into()),
        }
    });

    let (main, dialog, state) = (ui.as_weak(), view.as_weak(), editor.clone());
    view.on_dismiss(move || {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        if let Some(draft) = state.borrow_mut().take() {
            if let Some((_, Pending::Preview { cancel, .. })) = draft.pending { cancel.store(true, Ordering::Release); }
            close(&ui, &view);
        }
    });
    let dialog = view.as_weak();
    view.window().on_close_requested(move || {
        if let Some(view) = dialog.upgrade() { view.invoke_dismiss(); }
        slint::CloseRequestResponse::KeepWindowShown
    });

    let (main, dialog, state) = (ui.as_weak(), view.as_weak(), editor.clone());
    view.on_clear(move || {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        if !state.borrow().as_ref().is_some_and(|draft| draft.current(&ui) && draft.pending.is_none()) { return; }
        ui.set_name_input("".into());
        render_main(&ui, None);
        state.borrow_mut().take();
        close(&ui, &view);
    });

    let (main, dialog, state, sender, serial, active) = (ui.as_weak(), view.as_weak(), editor.clone(), tx.clone(), generation.clone(), inflight.clone());
    view.on_apply(move || {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        let mut state = state.borrow_mut();
        let Some(draft) = state.as_mut().filter(|draft| draft.pending.is_none() && draft.current(&ui)) else { return };
        let Ok(condition) = draft.validate_input(&view) else { return };
        let generation = serial.get().wrapping_add(1);
        serial.set(generation);
        submit(&ui, &sender, Command::NameCondition(Action::Validate { generation, condition, full_path: draft.scope == 1 }));
        if ui.get_busy() {
            active.set(Some(generation));
            draft.pending = Some((generation, Pending::Apply));
            view.set_busy(true);
        }
    });

    let (main, dialog, state, sender, serial, active) = (ui.as_weak(), view.as_weak(), editor.clone(), tx.clone(), generation.clone(), inflight.clone());
    ui.on_name_condition_result(move |value, generation, success| {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        if active.get() != Some(generation) { return; }
        active.set(None);
        ui.set_busy(false);
        view.set_busy(false);
        let mut state = state.borrow_mut();
        let Some(draft) = state.as_mut().filter(|draft| draft.current(&ui) &&
            draft.pending.as_ref().is_some_and(|result| result.0 == generation)) else { return };
        let (_, pending) = draft.pending.take().expect("matched pending name action");
        if let Pending::Preview { node, .. } = &pending {
            if let Some(index) = draft.queued_encoding.take() {
                if let Some(item) = draft.node.find(*node) {
                    let mut reference = item.original["wordList"].clone();
                    if reference.is_object() {
                        reference["encoding"] = json!(ENCODINGS.get(index.max(0) as usize).unwrap_or(&ENCODINGS[0]));
                        reference["matchWholeName"] = json!(view.get_word_list_whole());
                        begin_word_list_read(&ui, &view, draft, &sender, &serial, &active, reference);
                        return;
                    }
                }
            }
        }
        if !success {
            if let Pending::Preview { node, .. } = pending { restore_word_list_encoding(draft, &view, node); }
            view.set_error(value); return;
        }
        let Ok(result) = serde_json::from_str::<Value>(value.as_str()) else {
            if let Pending::Preview { node, .. } = pending { restore_word_list_encoding(draft, &view, node); }
            view.set_error("无法确认名称条件".into()); return;
        };
        match pending {
            Pending::Apply => {
                render_main(&ui, Some(&result));
                state.take();
                close(&ui, &view);
            }
            Pending::Preview { node, reference, .. } => {
                let mut reference = match verified_word_list(&reference, &result) {
                    Ok(reference) => reference,
                    Err(error) => { restore_word_list_encoding(draft, &view, node); view.set_error(error.to_string().into()); return; }
                };
                if draft.selected != node || draft.node.find(node).is_none_or(|item| item.kind() != "WordList") {
                    view.set_error("词表条件已变化，请重新选择。".into()); return;
                }
                reference["matchWholeName"] = json!(view.get_word_list_whole());
                let index = ENCODINGS.iter().position(|e| Some(*e) == reference["encoding"].as_str()).unwrap_or(0) as i32;
                draft.word_list_options.insert(node, (index, view.get_word_list_whole()));
                if view.get_word_list_sample_open() { draft.word_list_expanded.insert(node); }
                else { draft.word_list_expanded.remove(&node); }
                draft.node.find_mut(node).expect("verified name condition").original["wordList"] = reference;
                draft.word_list_previews.insert(node, word_list_preview(&result));
                draft.checked = false;
                view.set_checked_summary("".into());
                draft.render_fields(&view);
                draft.render_rows(&view);
            }
        }
    });

    let (dialog, state) = (view.as_weak(), editor.clone());
    view.on_refresh(move || {
        if let (Some(view), Ok(state)) = (dialog.upgrade(), state.try_borrow()) {
            if let Some(draft) = state.as_ref() { draft.render_rows(&view); }
        }
    });
    let (dialog, state) = (view.as_weak(), editor.clone());
    view.on_fields_changed(move || {
        if let (Some(view), Ok(mut state)) = (dialog.upgrade(), state.try_borrow_mut()) {
            if let Some(draft) = state.as_mut() {
                draft.read_fields(&view);
                draft.checked = false;
                view.set_checked_summary("".into());
                draft.render_rows(&view);
            }
        }
    });
    let (dialog, state) = (view.as_weak(), editor.clone());
    view.on_choose(move |key, detail| {
        if let (Some(view), Some(draft)) = (dialog.upgrade(), state.borrow_mut().as_mut()) { draft.choose(key as u64, &view, detail); }
    });
    let (dialog, state) = (view.as_weak(), editor.clone());
    view.on_toggle_group(move |key| {
        if let (Some(view), Some(draft)) = (dialog.upgrade(), state.borrow_mut().as_mut()) {
            draft.read_fields(&view);
            if !draft.expanded.remove(&(key as u64)) { draft.expanded.insert(key as u64); }
            draft.render_rows(&view);
        }
    });
    let (dialog, state) = (view.as_weak(), editor.clone());
    view.on_all_groups(move |expanded| {
        if let (Some(view), Some(draft)) = (dialog.upgrade(), state.borrow_mut().as_mut()) {
            draft.read_fields(&view);
            draft.expanded = if expanded { draft.rows().iter().filter(|entry| entry.row.group).map(|entry| as_key(&entry.row)).collect() }
                else { BTreeSet::new() };
            draft.render_rows(&view);
        }
    });
    let (dialog, state) = (view.as_weak(), editor.clone());
    view.on_search_step(move |forward| {
        let (Some(view), Ok(mut state)) = (dialog.upgrade(), state.try_borrow_mut()) else { return };
        let Some(draft) = state.as_mut() else { return };
        draft.read_fields(&view);
        let query = view.get_query().to_lowercase();
        if query.is_empty() { return; }
        let keys = draft.rows().into_iter().filter(|entry| entry.row.summary.to_lowercase().contains(&query) ||
            entry.row.relation.to_lowercase().contains(&query)).map(|entry| as_key(&entry.row)).collect::<Vec<_>>();
        if keys.is_empty() { return; }
        let next = match keys.iter().position(|key| *key == draft.selected) {
            Some(index) if forward => (index + 1) % keys.len(),
            Some(index) => (index + keys.len() - 1) % keys.len(),
            None if forward => 0,
            None => keys.len() - 1,
        };
        draft.choose(keys[next], &view, false);
    });
    let (dialog, state) = (view.as_weak(), editor.clone());
    view.on_check_inputs(move || {
        if let (Some(view), Some(draft)) = (dialog.upgrade(), state.borrow_mut().as_mut()) { let _ = draft.validate_input(&view); }
    });
    let (dialog, state) = (view.as_weak(), editor.clone());
    view.on_change_kind(move |kind| {
        if let (Some(view), Some(draft)) = (dialog.upgrade(), state.borrow_mut().as_mut()) {
            edit_state(&view, draft, |draft| draft.change_kind(kind));
        }
    });
    let (dialog, state) = (view.as_weak(), editor.clone());
    view.on_add_child(move || {
        if let (Some(view), Some(draft)) = (dialog.upgrade(), state.borrow_mut().as_mut()) {
            edit_state(&view, draft, Editor::add_child);
        }
    });
    let (dialog, state) = (view.as_weak(), editor.clone());
    view.on_move_child(move |direction| {
        if let (Some(view), Some(draft)) = (dialog.upgrade(), state.borrow_mut().as_mut()) {
            edit_state(&view, draft, |editor| editor.move_child(direction));
        }
    });
    let (dialog, state) = (view.as_weak(), editor.clone());
    view.on_remove_child(move || {
        if let (Some(view), Some(draft)) = (dialog.upgrade(), state.borrow_mut().as_mut()) {
            edit_state(&view, draft, Editor::remove_child);
        }
    });
    let (dialog, state) = (view.as_weak(), editor.clone());
    view.on_edit_part(move |index, kind, text| {
        let (Some(view), Ok(mut state)) = (dialog.upgrade(), state.try_borrow_mut()) else { return };
        let Some(draft) = state.as_mut() else { return };
        if kind < 0 {
            if let Some(part) = draft.parts().ok().and_then(|parts| parts.get_mut(index as usize)) {
                part["text"] = json!(text.as_str());
                draft.checked = false;
                view.set_checked_summary("".into());
            }
        } else if let Some(kind) = PARTS.get(kind as usize) {
            edit_state(&view, draft, |draft| {
                let part = draft.parts()?.get_mut(index as usize).ok_or("片段已变化")?;
                if part["type"] != *kind { *part = json!({"type": kind, "text": ""}); }
                Ok(())
            });
        }
    });
    let (dialog, state) = (view.as_weak(), editor.clone());
    view.on_move_part(move |index, direction| {
        if let (Some(view), Some(draft)) = (dialog.upgrade(), state.borrow_mut().as_mut()) {
            edit_state(&view, draft, |draft| {
                let total = draft.pattern_part_count();
                let parts = draft.parts()?;
                let index = usize::try_from(index)?;
                if index == parts.len() && direction == 0 {
                    require(parts.len() < 64 && total < 384, "样式片段较多，请先移除一段。")?;
                    parts.push(json!({"type":"Text","text":""}));
                } else if direction == 0 && index < parts.len() {
                    parts.remove(index);
                } else {
                    let other = index.checked_add_signed(direction as isize).ok_or("片段位置无效")?;
                    require(index < parts.len() && other < parts.len(), "片段位置无效")?;
                    parts.swap(index, other);
                }
                Ok(())
            });
        }
    });

    let (main, dialog, state, sender, serial, active) = (ui.as_weak(), view.as_weak(), editor.clone(), tx.clone(), generation.clone(), inflight.clone());
    view.on_choose_word_list(move || {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        let initial = PathBuf::from(view.get_word_list_path().as_str());
        let folder = initial.parent().filter(|path| path.is_absolute()).unwrap_or(&picker_start);
        match folder_picker::pick_name_word_list(view.window(), folder) {
            Ok(Some(path)) => {
                let mut state = state.borrow_mut();
                let Some(draft) = state.as_mut().filter(|draft| draft.pending.is_none() && draft.current(&ui)) else { return };
                if !ordinary && !path.starts_with(&picker_start) { view.set_error("词表超出当前测试数据范围".into()); return; }
                let Some(node) = draft.node.find(draft.selected).filter(|node| node.kind() == "WordList") else { return };
                let node = node.key;
                if view.get_word_list_sample_open() { draft.word_list_expanded.insert(node); }
                else { draft.word_list_expanded.remove(&node); }
                let encoding = ENCODINGS.get(view.get_word_list_encoding().max(0) as usize).unwrap_or(&ENCODINGS[0]);
                let reference = json!({"path":path,"encoding":encoding,"matchWholeName":view.get_word_list_whole()});
                begin_word_list_read(&ui, &view, draft, &sender, &serial, &active, reference);
            }
            Ok(None) => (),
            Err(error) => view.set_error(error.to_string().into()),
        }
    });
    let (main, dialog, state, sender, serial, active) = (ui.as_weak(), view.as_weak(), editor.clone(), tx.clone(), generation.clone(), inflight.clone());
    view.on_word_list_encoding_selected(move || {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        let mut state = state.borrow_mut();
        let Some(draft) = state.as_mut().filter(|draft| draft.current(&ui)) else { return };
        let index = view.get_word_list_encoding();
        draft.word_list_options.insert(draft.selected, (index, view.get_word_list_whole()));
        if let Some((_, Pending::Preview { cancel, .. })) = &draft.pending {
            draft.queued_encoding = Some(index);
            cancel.store(true, Ordering::Release);
            return;
        }
        if draft.pending.is_some() { return; }
        let Some(node) = draft.node.find(draft.selected).filter(|node| node.kind() == "WordList") else { return };
        let mut reference = node.original["wordList"].clone();
        if !reference.is_object() { return; }
        let encoding = ENCODINGS.get(index.max(0) as usize).unwrap_or(&ENCODINGS[0]);
        if reference["encoding"].as_str() == Some(*encoding) { return; }
        reference["encoding"] = json!(encoding);
        reference["matchWholeName"] = json!(view.get_word_list_whole());
        begin_word_list_read(&ui, &view, draft, &sender, &serial, &active, reference);
    });
    let (main, dialog, state, sender, serial, active) = (ui.as_weak(), view.as_weak(), editor, tx.clone(), generation, inflight);
    view.on_preview_word_list(move || {
        let (Some(ui), Some(view)) = (main.upgrade(), dialog.upgrade()) else { return };
        let mut state = state.borrow_mut();
        let Some(draft) = state.as_mut().filter(|draft| draft.pending.is_none() && draft.current(&ui)) else { return };
        draft.read_fields(&view);
        let Some(node) = draft.node.find(draft.selected).filter(|node| node.kind() == "WordList") else { return };
        let reference = node.original["wordList"].clone();
        begin_word_list_read(&ui, &view, draft, &sender, &serial, &active, reference);
    });
}
