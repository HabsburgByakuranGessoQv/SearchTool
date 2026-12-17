use super::{Editor, entry_tools::compare_wordlist_text, trial};
use crate::{desktop_shell, field, report_transfer, require, result_export, rule_workspace::Action,
    search_scope::Policy, submit, Command, Peer, Result, SearchWindow, WordListExampleField,
    WordListExampleRow, WordListExamplesWindow, WordListSourceSettings, WordListTrialSample};
use serde_json::{json, Value};
use slint::{CloseRequestResponse, ComponentHandle, LogicalSize, Model, ModelRc, SharedString, VecModel};
use slint::winit_030::{WinitWindowAccessor, winit::platform::windows::WindowExtWindows};
use std::{io::Write, path::{Path, PathBuf}, rc::Rc, sync::{Arc, atomic::{AtomicBool, Ordering}}, time::Duration};

const MAX_ROWS: usize = 64;
const MAX_FILE: u64 = 2 * 1024 * 1024;
const MAX_UPLOAD: usize = 10 * 1024 * 1024;
const UNCHECKED: &str = "尚未核对";
const STOPPED: &str = "本次核对已停止，没有记录全部通过。";

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Operation { Read, Save, Evaluate }

#[derive(Clone, Copy)]
struct Sort { column: i32, descending: bool }

impl Sort {
    fn key(self, row: &WordListExampleRow) -> &str {
        match self.column {
            0 => if row.expected { "1" } else { "0" },
            1 => row.name.as_str(),
            2 => row.text.as_str(),
            3 => row.file_name.as_str(),
            4 => row.folder.as_str(),
            _ => row.outcome.as_str(),
        }
    }
}

#[derive(Debug)]
pub(crate) struct Request {
    pub(crate) revision: i32,
    operation: Operation,
    path: Option<PathBuf>,
    rows: Vec<WordListExampleRow>,
    expression: String,
    settings: WordListSourceSettings,
    cancel: Arc<AtomicBool>,
}

#[derive(Default)]
pub(super) struct State {
    rows: Vec<WordListExampleRow>,
    visible: Rc<VecModel<WordListExampleRow>>,
    order: Vec<usize>,
    sort: Option<Sort>,
    revision: i32,
    operation: Option<Operation>,
    cancel: Option<Arc<AtomicBool>>,
    dirty: bool,
    close_requested: bool,
}

impl State {
    fn source_index(&self, visible_index: i32) -> Option<usize> {
        self.order.get(visible_index as usize).copied()
    }

    fn visible_index(&self, source_index: Option<usize>) -> i32 {
        source_index.and_then(|source| self.order.iter().position(|&index| index == source))
            .map_or(-1, |index| index as i32)
    }

    fn refresh(&mut self) {
        let mut order: Vec<_> = (0..self.rows.len()).collect();
        if let Some(sort) = self.sort {
            let keys: Vec<Vec<u16>> = self.rows.iter().map(|row| sort.key(row).encode_utf16().collect()).collect();
            order.sort_by(|&left, &right| {
                let comparison = compare_wordlist_text(&keys[left], &keys[right]);
                if sort.descending { comparison.reverse() } else { comparison }
            });
        }
        if order == self.order {
            self.refresh_cells();
        } else {
            self.order = order;
            self.visible.set_vec(self.order.iter().map(|&index| self.rows[index].clone()).collect::<Vec<_>>());
        }
    }

    fn refresh_cells(&self) {
        for (visible, &source) in self.order.iter().enumerate() {
            let row = &self.rows[source];
            if self.visible.row_data(visible).as_ref() != Some(row) {
                self.visible.set_row_data(visible, row.clone());
            }
        }
    }
}

pub(crate) fn process(peer: &mut Peer, document: &Value, rule: &Value, line_endings: i32,
    request: &Request, root: &Path, policy: &Policy) -> Result<Value> {
    let context = trial::example_context(document, rule, line_endings, &request.expression, &request.settings)?;
    let operation = match request.operation { Operation::Read => "read", Operation::Save => "save", Operation::Evaluate => "evaluate" };
    let mut path = None;
    let mut destination = None;
    if let Some(target) = &request.path {
        match request.operation {
            Operation::Read => path = Some(crate::wordlist_legacy_picker::checked_file(target, root, policy)?),
            Operation::Save => destination = Some(trial::example_destination(root, policy, target)?),
            Operation::Evaluate => return Err("样例集合操作无效。".into()),
        }
    }
    let upload = if request.operation == Operation::Read { Vec::new() } else {
        require((1..=MAX_ROWS).contains(&request.rows.len()), "请选择一个至六十四个样例。")?;
        let rows: Vec<_> = request.rows.iter().map(|row| json!({"name":row.name.as_str(),"expectedMatch":row.expected,
            "sample":{"text":row.text.as_str(),"fileName":row.file_name.as_str(),"folder":row.folder.as_str()}})).collect();
        let bytes = serde_json::to_vec(&rows)?;
        require(bytes.len() <= MAX_UPLOAD, "正反例集合数据过大。")?;
        bytes
    };
    let mut bytes = Vec::new();
    peer.wordlist_examples(json!({"context":context,"operation":operation,"path":path,"sampleBytes":upload.len()}),
        &upload, &request.cancel, |mut pipe, id| report_transfer::receive_examples(&mut pipe, id, &mut bytes, MAX_FILE))?;
    result_export::cancelled(&request.cancel)?;
    if let Some(destination) = destination {
        result_export::publish(destination, &request.cancel, |file, _| {
            (&*file).write_all(&bytes)?;
            Ok(json!({"bytes":bytes.len()}))
        }).map_err(trial::example_save_error)?;
        return Ok(Value::Null);
    }
    report_transfer::parse(&bytes)
}

fn row_from_pair(name: &str, sample: WordListTrialSample, expected: bool) -> WordListExampleRow {
    row_with_previews(WordListExampleRow { name: name.into(), text: sample.text, file_name: sample.file_name,
        folder: sample.folder, expected, outcome: UNCHECKED.into(), ..Default::default() })
}

fn loaded_rows(value: &Value) -> Result<Vec<WordListExampleRow>> {
    let items = value["examples"].as_array().filter(|rows| (1..=MAX_ROWS).contains(&rows.len()))
        .ok_or("样例集合读取结果无效。")?;
    items.iter().map(|item| Ok(row_with_previews(WordListExampleRow { name: field(item, "name")?.into(), text: field(item, "text")?.into(),
        file_name: field(item, "fileName")?.into(), folder: field(item, "folder")?.into(),
        expected: item["expectedMatch"].as_bool().ok_or("样例预期结果无效。")?, outcome: UNCHECKED.into(), ..Default::default() }))).collect()
}

fn row_with_previews(mut row: WordListExampleRow) -> WordListExampleRow {
    let preview = |value: &str| -> SharedString {
        let first = value.split(['\r', '\n']).next().unwrap_or_default();
        limit(first, 160)
    };
    row.text_preview = preview(&row.text);
    row.body_preview = if row.text.contains('\r') {
        row.text.replace("\r\n", "\n").replace('\r', "\n").into()
    } else {
        row.text.clone()
    };
    row.file_preview = preview(&row.file_name);
    row.folder_preview = preview(&row.folder);
    row
}

fn limit(text: &str, maximum: usize) -> SharedString {
    let mut count = 0;
    for (offset, ch) in text.char_indices() {
        count += ch.len_utf16();
        if count > maximum { return text[..offset].into(); }
    }
    text.into()
}

impl Editor {
    pub(super) fn wire_examples(&self, main: &SearchWindow, collection: &WordListExamplesWindow) {
        let _ = collection.window().has_winit_window();
        let _ = collection.window().with_winit_window(|window| window.set_skip_taskbar(true));
        desktop_shell::track_window_icons(collection.window());
        collection.set_rows(ModelRc::from(self.examples_state.borrow().visible.clone()));
        let editor = self.clone();
        collection.on_sort(move |column| editor.sort_examples(column));
        let editor = self.clone();
        collection.on_select(move |index| editor.select_example(index));
        let editor = self.clone();
        collection.on_edit(move |index, field, value| editor.change_example(index, |row, body| {
            let (slot, length) = match field {
                WordListExampleField::Name => (&mut row.name, 80),
                WordListExampleField::Text => (&mut row.text, if body { 16 * 1024 } else { 4096 }),
                WordListExampleField::FileName => (&mut row.file_name, 4096),
                WordListExampleField::Folder => (&mut row.folder, 4096),
            };
            *slot = limit(&value, length);
        }));
        let editor = self.clone();
        collection.on_change_expected(move |index, expected| editor.change_example(index, |row, _| row.expected = expected));
        let editor = self.clone();
        collection.on_add(move || editor.add_example());
        let editor = self.clone();
        collection.on_remove(move || editor.remove_example());
        let editor = self.clone();
        collection.on_choose_file(move |save| editor.choose_examples_file(save));
        let editor = self.clone();
        collection.on_path_result(move |path, error| editor.examples_path(&path, &error));
        let editor = self.clone();
        collection.on_run(move || editor.start_examples(Operation::Evaluate, None));
        let editor = self.clone();
        collection.on_stop(move || editor.stop_examples());
        let editor = self.clone();
        collection.on_request_close(move || editor.close_examples());
        let editor = self.clone();
        collection.window().on_close_requested(move || { editor.close_examples(); CloseRequestResponse::KeepWindowShown });
        let editor = self.clone();
        main.on_rule_source_examples_reply(move |revision, reply, error| {
            let reply = if error.is_empty() { serde_json::from_str(&reply).map_err(Into::into) }
                else { Err(error.to_string().into()) };
            editor.finish_examples(revision, reply);
        });
    }

    pub(super) fn open_examples(&self) {
        let (Some(owner), Some(view)) = (self.view.upgrade(), self.examples.upgrade()) else { return };
        if !owner.get_trial_open() || owner.get_busy() || view.window().is_visible() || !self.validate_legacy_gap(&owner) { return; }
        self.cancel_trial();
        let positive = owner.invoke_collect_trial_positive();
        let negative = owner.invoke_collect_trial_negative();
        let body = !owner.get_name_source();
        let invalid = [&positive, &negative].into_iter().any(|sample| {
            sample.text.encode_utf16().count() > if body { 16 * 1024 } else { 4096 }
                || sample.file_name.encode_utf16().count() > 4096 || sample.folder.encode_utf16().count() > 4096
        });
        if invalid {
            let mut result = owner.get_trial_result();
            result.status = "正反例文件超限或字段无效；必须保留明确条目、解释身份和预期结果。".into();
            owner.set_trial_result(result);
            return;
        }
        {
            let mut state = self.examples_state.borrow_mut();
            state.sort = None;
            state.rows = vec![row_from_pair("应匹配", positive, true), row_from_pair("不应匹配", negative, false)];
            state.refresh();
            state.dirty = false;
            state.close_requested = false;
        }
        view.set_dark(owner.get_dark());
        view.set_ui_font(owner.get_ui_font());
        view.set_expression(owner.get_expression());
        view.set_subject(owner.get_trial_subject());
        view.set_body(body);
        view.set_sources(owner.get_trial_sources());
        view.set_status("".into());
        view.set_selected(-1);
        view.set_sort_column(-1);
        view.set_sort_descending(false);
        view.window().set_size(LogicalSize::new(964., 531.));
        match desktop_shell::show_window_owned_by(owner.window(), owner.window(), view.window()) {
            Ok(()) => { owner.set_busy(true); view.invoke_focus_table(); }
            Err(error) => {
                let mut result = owner.get_trial_result();
                result.status = error.to_string().into();
                owner.set_trial_result(result);
                owner.invoke_focus_trial_examples();
            }
        }
    }

    fn select_example(&self, index: i32) {
        let Some(view) = self.examples.upgrade() else { return };
        if !view.get_busy() && self.examples_state.borrow().source_index(index).is_some() {
            view.set_selected(index);
        }
    }

    fn sort_examples(&self, column: i32) {
        let Some(view) = self.examples.upgrade() else { return };
        let sources = view.get_sources();
        if view.get_busy() || !(0..=5).contains(&column)
            || (column == 3 && !sources.file_name) || (column == 4 && !sources.folder) { return; }
        let mut state = self.examples_state.borrow_mut();
        let selected = state.source_index(view.get_selected());
        let descending = state.sort.is_some_and(|sort| sort.column == column && !sort.descending);
        state.sort = Some(Sort { column, descending });
        state.refresh();
        view.set_selected(state.visible_index(selected));
        view.set_sort_column(column);
        view.set_sort_descending(descending);
    }

    fn change_example(&self, index: i32, change: impl FnOnce(&mut WordListExampleRow, bool)) {
        let Some(view) = self.examples.upgrade() else { return };
        if view.get_busy() { return; }
        let mut state = self.examples_state.borrow_mut();
        let Some(source) = state.source_index(index) else { return };
        let mut row = state.rows[source].clone();
        let before = row.clone();
        change(&mut row, view.get_body());
        if row == before { return; }
        state.rows[source] = row_with_previews(row);
        state.dirty = true;
        clear_outcomes(&view, &mut state.rows);
        state.refresh_cells();
    }

    fn add_example(&self) {
        let Some(view) = self.examples.upgrade() else { return };
        if view.get_busy() { return; }
        view.invoke_finish_edit(true);
        let mut state = self.examples_state.borrow_mut();
        if state.rows.len() >= MAX_ROWS { return; }
        let name = (1..=MAX_ROWS).map(|number| format!("样本{number}"))
            .find(|name| state.rows.iter().all(|row| row.name.as_str() != name));
        let Some(name) = name else { return };
        state.rows.push(row_from_pair(&name, WordListTrialSample::default(), false));
        state.dirty = true;
        clear_outcomes(&view, &mut state.rows);
        state.refresh();
        view.set_selected(state.visible_index(Some(state.rows.len() - 1)));
        view.invoke_reveal_selection();
    }

    fn remove_example(&self) {
        let Some(view) = self.examples.upgrade() else { return };
        if view.get_busy() { return; }
        view.invoke_finish_edit(true);
        let mut state = self.examples_state.borrow_mut();
        let visible = view.get_selected();
        let Some(index) = state.source_index(visible) else { return };
        state.rows.remove(index);
        state.order.remove(visible as usize);
        for source in &mut state.order {
            if *source > index { *source -= 1; }
        }
        state.visible.remove(visible as usize);
        state.dirty = true;
        clear_outcomes(&view, &mut state.rows);
        state.refresh_cells();
        view.set_selected(-1);
    }

    fn choose_examples_file(&self, save: bool) {
        let Some(view) = self.examples.upgrade() else { return };
        if !view.window().is_visible() || view.get_busy() || save && view.get_rows().row_count() == 0 { return; }
        view.invoke_finish_edit(true);
        if !save && self.examples_state.borrow().dirty {
            match desktop_shell::confirm_with_default_no(view.window(), "本条的验证样例", "读取集合会替换当前未另存的样本。继续？") {
                Ok(true) => {}, Ok(false) => return,
                Err(error) => { view.set_status(error.to_string().into()); return; }
            }
        }
        self.examples_state.borrow_mut().operation = Some(if save { Operation::Save } else { Operation::Read });
        view.set_busy(true);
        view.invoke_open_picker(save);
    }

    fn examples_path(&self, path: &str, error: &str) {
        let Some(view) = self.examples.upgrade() else { return };
        let operation = self.examples_state.borrow().operation;
        let Some(operation @ (Operation::Read | Operation::Save)) = operation else { return };
        if path.is_empty() {
            let close = {
                let mut state = self.examples_state.borrow_mut();
                state.operation = None;
                std::mem::take(&mut state.close_requested)
            };
            view.set_busy(false);
            if !error.is_empty() { view.set_status(error.into()); }
            if close { self.close_examples(); }
            else if error.is_empty() { view.invoke_focus_window(); }
            else { view.invoke_focus_file(operation == Operation::Save); }
            return;
        }
        self.start_examples(operation, Some(path.into()));
    }

    fn start_examples(&self, operation: Operation, path: Option<PathBuf>) {
        let (Some(owner), Some(view)) = (self.view.upgrade(), self.examples.upgrade()) else { return };
        if !view.window().is_visible() || operation == Operation::Evaluate && view.get_busy() { return; }
        view.invoke_finish_edit(true);
        let request = {
            let mut state = self.examples_state.borrow_mut();
            let rows = if operation == Operation::Read { Vec::new() } else { state.rows.clone() };
            if operation != Operation::Read && rows.is_empty() { return; }
            state.revision = state.revision.wrapping_add(1);
            let cancel = Arc::new(AtomicBool::new(false));
            state.cancel = Some(cancel.clone());
            state.operation = Some(operation);
            if operation == Operation::Evaluate {
                clear_outcomes(&view, &mut state.rows);
                state.refresh_cells();
                view.set_status("正在逐批核对，停止或关闭将等待实际操作结束。".into());
            }
            Request { revision: state.revision, operation, path, rows, expression: view.get_expression().to_string(), settings: owner.get_settings(), cancel }
        };
        view.set_busy(true);
        view.set_running(operation == Operation::Evaluate);
        self.dispatch_examples(request);
    }

    fn dispatch_examples(&self, request: Request) {
        let Some(main) = self.main.upgrade() else { return };
        let revision = request.revision;
        if request.cancel.load(Ordering::Acquire) {
            self.finish_examples(revision, Err(STOPPED.into()));
        } else if !main.get_ready() || main.get_exit_pending() || main.get_exit_preparing() || main.get_index_running() {
            self.finish_examples(revision, Err("当前无法处理样例集合，请稍后重试。".into()));
        } else if main.get_busy() {
            let editor = self.clone();
            slint::Timer::single_shot(Duration::from_millis(75), move || editor.dispatch_examples(request));
        } else {
            submit(&main, &self.sender, Command::Rules(Action::TrialExampleCollection(request)));
            if !main.get_ready() { self.finish_examples(revision, Err("后台命令无法提交，请核对连接状态。".into())); }
        }
    }

    fn stop_examples(&self) {
        let Some(view) = self.examples.upgrade() else { return };
        let state = self.examples_state.borrow();
        if state.operation != Some(Operation::Evaluate) { return; }
        if let Some(cancel) = &state.cancel { cancel.store(true, Ordering::Release); }
        view.set_status("已请求停止，等待当前批次实际结束。".into());
    }

    fn finish_examples(&self, revision: i32, reply: Result<Value>) {
        let Some(view) = self.examples.upgrade() else { return };
        let (operation, close) = {
            let mut state = self.examples_state.borrow_mut();
            if state.revision != revision { return; }
            let Some(operation) = state.operation.take() else { return };
            let stopped = state.cancel.take().is_some_and(|cancel| cancel.load(Ordering::Acquire));
            let status: Result<&str> = if stopped { Ok(STOPPED) } else { reply.and_then(|value| match operation {
                Operation::Read => {
                    state.rows = loaded_rows(&value)?;
                    state.refresh();
                    state.dirty = false;
                    view.set_selected(-1);
                    Ok("已完整载入集合，请重新核对。")
                }
                Operation::Save => { state.dirty = false; Ok("集合已另存，不包含本次通过结论。") }
                Operation::Evaluate => {
                    let selected = state.source_index(view.get_selected());
                    let status = show_report(&mut state.rows, &value)?;
                    state.refresh();
                    view.set_selected(state.visible_index(selected));
                    Ok(status)
                },
            }) };
            match status { Ok(status) => view.set_status(status.into()), Err(error) => view.set_status(error.to_string().into()) }
            (operation, std::mem::take(&mut state.close_requested))
        };
        view.set_running(false);
        view.set_busy(false);
        if close { self.close_examples(); }
        else if operation == Operation::Save { view.invoke_focus_window(); }
        else if operation == Operation::Read { view.invoke_focus_file(false); }
    }

    fn close_examples(&self) {
        let (Some(owner), Some(view)) = (self.view.upgrade(), self.examples.upgrade()) else { return };
        if !view.window().is_visible() { return; }
        if view.get_busy() {
            let mut state = self.examples_state.borrow_mut();
            state.close_requested = true;
            if state.operation == Some(Operation::Evaluate) {
                if let Some(cancel) = &state.cancel { cancel.store(true, Ordering::Release); }
            }
            view.set_status("等待当前操作结束后关闭。".into());
            return;
        }
        view.invoke_finish_edit(true);
        if self.examples_state.borrow().dirty {
            match desktop_shell::confirm_with_default_no(view.window(), "本条的验证样例", "样本集合尚未另存。放弃本次样本修改并关闭？") {
                Ok(true) => {}, Ok(false) => return,
                Err(error) => { view.set_status(error.to_string().into()); return; }
            }
        }
        desktop_shell::hide_child_window(owner.window(), view.window());
        let mut state = self.examples_state.borrow_mut();
        state.rows.clear();
        state.refresh();
        owner.set_busy(false);
        owner.invoke_focus_trial_examples();
    }
}

fn clear_outcomes(view: &WordListExamplesWindow, rows: &mut [WordListExampleRow]) {
    for row in rows { row.outcome = UNCHECKED.into(); }
    view.set_status("".into());
}

fn show_report(rows: &mut [WordListExampleRow], value: &Value) -> Result<&'static str> {
    let outcomes = value["outcomes"].as_array().filter(|outcomes| outcomes.len() == rows.len()).ok_or("样例核对结果无效。")?;
    for (row, outcome) in rows.iter().zip(outcomes) {
        require(outcome["name"] == row.name.as_str() && outcome["expectedMatch"] == row.expected, "样例核对结果顺序不一致。")?;
    }
    for (row, outcome) in rows.iter_mut().zip(outcomes) {
        row.outcome = match outcome["meetsExpectation"].as_bool() {
            Some(true) => "符合预期", Some(false) => "与预期不符", None => outcome["reason"].as_str().unwrap_or("未确认"),
        }.into();
    }
    Ok(if value["allPassed"] == true { "本次全部符合预期。" }
        else if value["complete"] == true { "本次核对完成，存在与预期不符。" }
        else { "本次核对不完整，未知或未执行项不算通过。" })
}
