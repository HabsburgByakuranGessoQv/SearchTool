use super::Editor;
use crate::{Command, Peer, Result, WordListSourceSettings, WordListTrialResult, WordListTrialSample, field, require, result_export, rule_source, rule_workspace::Action, search_scope::Policy, submit, temporary_name};
use base64::{Engine, engine::general_purpose::STANDARD};
use serde_json::{Value, json};
use slint::ComponentHandle;
use std::{io::Write, path::{Path, PathBuf}, sync::{Arc, atomic::{AtomicBool, Ordering}}, time::Duration};

#[derive(Debug)]
pub(crate) struct Request {
    pub(crate) revision: i32,
    pub(crate) cancel: Arc<AtomicBool>,
    expression: String,
    settings: WordListSourceSettings,
    samples: [Option<WordListTrialSample>; 2],
}

#[derive(Debug)]
pub(crate) struct ExampleFileRequest {
    pub(crate) revision: i32,
    path: PathBuf,
    expression: String,
    settings: WordListSourceSettings,
    save: Option<[WordListTrialSample; 2]>,
}

#[derive(Default)]
pub(super) struct State {
    revision: i32,
    cancel: Option<Arc<AtomicBool>>,
    row: Option<(i32, String, WordListSourceSettings)>,
    example_save: Option<bool>,
}

pub(crate) fn subject(rule: &Value, name: bool) -> &'static str {
    if !name { "正文" } else if rule["nameScope"] == "FullPath" { "完整路径" } else { "文件名" }
}

fn line_endings(name: bool, index: i32) -> Result<&'static str> {
    if name { return Ok("All"); }
    Ok(*crate::scan_conditions::LINE_ENDINGS.get(index as usize).ok_or("试用的文字换行方式无效。")?)
}

pub(super) fn sample_value(sample: &WordListTrialSample) -> Value {
    json!({"text":sample.text.as_str(),"fileName":sample.file_name.as_str(),"folder":sample.folder.as_str()})
}

pub(super) fn example_context(document: &Value, rule: &Value, line_endings_index: i32, expression: &str,
    settings: &WordListSourceSettings) -> Result<Value> {
    let name = document["kind"] == "Name";
    let source = &rule[if name { "nameTextSource" } else { "bodyTextSource" }];
    let mut context = json!({"document":document,"expression":expression,
        "textLineEndings":line_endings(name, line_endings_index)?,"samples":[]});
    if settings.normalize_quotes != (source["normalizeQuotes"] == true) {
        context["normalizeQuotes"] = json!(settings.normalize_quotes);
    }
    rule_source::apply_legacy_options(&mut context, source, settings);
    Ok(context)
}

pub(crate) fn example_file(peer: &mut Peer, document: &Value, rule: &Value, line_endings_index: i32,
    request: &ExampleFileRequest, root: &Path, policy: &Policy) -> Result<Option<[WordListTrialSample; 2]>> {
    let mut context = example_context(document, rule, line_endings_index, &request.expression, &request.settings)?;
    if let Some(samples) = &request.save {
        let destination = example_destination(root, policy, &request.path)?;
        context["samples"] = json!(samples.each_ref().map(sample_value));
        let response = peer.call("encodeRuleTextExamplePair", json!({"context":context}))?;
        let bytes = STANDARD.decode(field(&response, "bytes")?)?;
        result_export::publish(destination, &AtomicBool::new(false), |file, _| {
            (&*file).write_all(&bytes)?;
            Ok(json!({"bytes":bytes.len()}))
        }).map_err(example_save_error)?;
        return Ok(None);
    }
    let path = crate::wordlist_legacy_picker::checked_file(&request.path, root, policy)?;
    let response = peer.call("readRuleTextExamplePair", json!({"context":context,"path":path}))?;
    let [positive, negative] = response["samples"].as_array().map(Vec::as_slice).ok_or("样例文件返回结果无效。")?
        else { return Err("样例文件返回结果无效。".into()); };
    let parse = |sample: &Value| -> Result<WordListTrialSample> {
        Ok(WordListTrialSample { text: field(sample, "text")?.into(), file_name: field(sample, "fileName")?.into(),
            folder: field(sample, "folder")?.into() })
    };
    Ok(Some([parse(positive)?, parse(negative)?]))
}

pub(super) fn example_destination(root: &Path, policy: &Policy, path: &Path) -> Result<result_export::Destination> {
    let folder = path.parent().and_then(Path::to_str).ok_or("请选择有效的保存位置")?;
    let name = path.file_name().and_then(|name| name.to_str()).ok_or("请选择有效的文件名")?;
    require(path.extension().and_then(|value| value.to_str()).is_some_and(|value| value.eq_ignore_ascii_case("json")),
        "请使用.json文件名保存正反例。")?;
    result_export::destination(root, policy, folder, name, result_export::Format::RuleExamples).map_err(example_save_error)
}

pub(super) fn example_save_error(error: Box<dyn std::error::Error>) -> Box<dyn std::error::Error> {
    if error.is::<result_export::TemporaryFileCreationError>() {
        "无法创建临时文件。".into()
    } else if error.to_string() == "目标数据空间已存在，不会覆盖" {
        "文件已存在，请另选新文件名；不会覆盖旧样本。".into()
    } else { error }
}

pub(crate) fn evaluate(peer: &mut Peer, document: &Value, rule: &Value, line_endings_index: i32, request: &Request) -> Result<WordListTrialResult> {
    let name = document["kind"] == "Name";
    let line_endings = line_endings(name, line_endings_index)?;
    let samples: Vec<_> = request.samples.iter().flatten().map(sample_value).collect();
    let mut payload = json!({"document":document,"expression":request.expression,
        "normalizeQuotes":request.settings.normalize_quotes,"textLineEndings":line_endings,"samples":samples});
    rule_source::apply_legacy_options(&mut payload, &rule[if name { "nameTextSource" } else { "bodyTextSource" }], &request.settings);
    let response = peer.trial_rule_text_row(payload, &request.cancel)?;
    require(response["kind"] == document["kind"], "试用结果用途不一致。")?;
    let parsed = if name { &response["name"] } else { &response["body"] };
    require(parsed.is_object(), "试用结果缺少条件说明。")?;
    let case = if rule[if name { "nameMatchCase" } else { "matchCase" }] == true { "区分大小写" } else { "忽略大小写" };
    let condition = if name { temporary_name::describe(parsed) } else { describe_body(parsed, 0)? };
    let mut description = format!("查找{} · {case}\n{condition}", subject(rule, name));
    if !name {
        let omitted = [("includeFileName","文件名"),("includeFolderPath","所在文件夹")].into_iter()
            .filter_map(|(key,label)| (rule["condition"][key]==true && parsed[key]!=true).then_some(label))
            .collect::<Vec<_>>();
        if !omitted.is_empty(){description.push_str(&format!("\n本条不检查{}，相应样本不参与试用。",omitted.join("、")));}
    }
    match line_endings {
        "WindowsOnly" => description.push_str("\n试用的文字换行：仅 Windows。"),
        "WindowsAndLf" => description.push_str("\n试用的文字换行：Windows 和 LF。"),
        "WindowsAndCr" => description.push_str("\n试用的文字换行：Windows 和 CR。"),
        _ => {},
    }
    let mut result = WordListTrialResult { description: description.into(), ..Default::default() };
    if response["timedOut"] == true {
        result.status = "试用超时，请缩短样本后重试。".into();
        return Ok(result);
    }
    let results = response["results"].as_array().filter(|items| items.len() == samples.len()).ok_or("试用结果数量不一致。")?;
    if samples.is_empty() { result.status = "输入样本即可核对；手动试用会一并检查空样本。".into(); }
    for ((slot, _), status) in request.samples.iter().enumerate().filter(|(_, sample)| sample.is_some()).zip(results) {
        let text = outcome(status.as_str().unwrap_or_default(), slot == 0)?;
        if slot == 0 { result.positive = text.into(); } else { result.negative = text.into(); }
    }
    Ok(result)
}

fn outcome(status: &str, expected_match: bool) -> Result<String> {
    let (label, matched) = match status {
        "Matched" => ("匹配", true),
        "NotMatched" => ("不匹配", false),
        "Undetermined" => return Ok("无法确定".into()),
        _ => return Err("试用返回了未知结果。".into()),
    };
    Ok(format!("{label} · {}", if matched == expected_match { "符合预期" } else { "与预期不符" }))
}

fn describe_body(condition: &Value, depth: usize) -> Result<String> {
    require(depth <= 64, "试用条件嵌套过深。")?;
    let kind = field(condition, "type")?;
    let all = condition["requireAll"] == true;
    let label = match kind {
        "All" => "同时满足".into(),
        "Any" => "满足其中之一".into(),
        "Not" => "不满足".into(),
        "LegacyWordPattern" => "词内可变文字".into(),
        "Near" => format!("两段文字最多相隔 {} 个字符{}", condition["maximumGap"],
            if condition["separateNearTerms"] == true { "，不能重叠" } else { "" }),
        "LineRange" => format!("查找第 {} 至 {} 行", condition["lineRange"]["first"], condition["lineRange"]["last"]),
        "VisualPattern" => "样式匹配".into(),
        "FuzzyText" => "近似文字".into(),
        "Words" => (if condition["wholeWords"] == true {
            if all { "包含全部完整词语" } else { "包含任意一个完整词语" }
        } else if all { "包含全部词" } else { "包含任意一个词" }).into(),
        _ => return Err("试用结果含无法显示的正文条件。".into()),
    };
    let indent = "  ".repeat(depth);
    let mut lines = Vec::new();
    if condition["includeFileName"]==true || condition["includeFolderPath"]==true {
        let file_name=if condition["includeFileName"]==true {"、文件名"}else{""};
        let folder=if condition["includeFolderPath"]==true {"、所在文件夹"}else{""};
        lines.push(format!("{indent}查找范围：正文{file_name}{folder}"));
    }
    if let Some(first)=condition["bodyLines"]["first"].as_u64() {
        let end=condition["bodyLines"]["last"].as_u64().map_or_else(||" 行起".to_string(),|last|format!(" 行至第 {last} 行"));
        lines.push(format!("{indent}正文从第 {first}{end}"));
    }
    if condition["bodyLineByLine"]==true {lines.push(format!("{indent}逐行判断"));}
    lines.push(format!("{indent}{label}："));
    for value in condition["words"].as_array().into_iter().flatten() {
        if let Some(word) = value.as_str() { lines.push(format!("{indent}  “{word}”")); }
    }
    if let Some(text) = condition["fuzzyText"]["text"].as_str() { lines.push(format!("{indent}  “{text}”")); }
    for child in condition["children"].as_array().into_iter().flatten() { lines.push(describe_body(child, depth + 1)?); }
    Ok(lines.join("\n"))
}

impl Editor {
    pub(super) fn reset_trial(&self) {
        self.cancel_trial();
        let mut state = self.trial.borrow_mut();
        state.row = None;
        state.example_save = None;
        if let Some(view) = self.view.upgrade() {
            view.set_trial_open(false);
            view.set_trial_result(WordListTrialResult::default());
        }
    }

    pub(super) fn cancel_trial(&self) {
        let mut state = self.trial.borrow_mut();
        if let Some(cancel) = state.cancel.take() { cancel.store(true, Ordering::Release); }
        state.revision = state.revision.wrapping_add(1);
    }

    pub(super) fn open_trial(&self) {
        self.with_document(|_, view| {
            if view.get_raw_mode() || view.get_selected_line() <= 0 || view.get_expression().is_empty() { return; }
            if !self.validate_legacy_gap(view) { return; }
            view.invoke_clear_trial_samples();
            view.set_trial_open(true);
            view.invoke_focus_trial();
        });
        self.queue_trial(true, false);
    }

    pub(super) fn leave_trial(&self) {
        let Some(view) = self.view.upgrade() else { return };
        if !view.get_trial_open() { return; }
        if view.get_busy() {
            let mut result = view.get_trial_result();
            result.status = "正在处理样例文件，请稍候。".into();
            view.set_trial_result(result);
            return;
        }
        self.cancel_trial();
        view.set_trial_open(false);
        view.invoke_focus_trial_button();
    }

    pub(super) fn choose_trial_example_file(&self, save: bool) {
        let Some(view) = self.view.upgrade() else { return };
        if !view.get_trial_open() || view.get_busy() || !self.validate_legacy_gap(&view) { return; }
        self.cancel_trial();
        self.trial.borrow_mut().example_save = Some(save);
        view.set_busy(true);
        view.invoke_open_trial_example_picker(save);
    }

    pub(super) fn trial_example_path(&self, path: &str, error: &str) {
        let Some(view) = self.view.upgrade() else { return };
        let (revision, save) = {
            let state = self.trial.borrow();
            let Some(save) = state.example_save else { return };
            (state.revision, save)
        };
        if path.is_empty() {
            let status = if !error.is_empty() { error }
                else if save { "未选择保存位置。" } else { "未选择文件。" };
            self.trial_example_reply(revision, false, Default::default(), Default::default(), status);
            return;
        }
        self.dispatch_example_file(ExampleFileRequest {
            revision, path: path.into(), expression: view.get_expression().to_string(), settings: view.get_settings(),
            save: save.then(|| [view.invoke_collect_trial_positive(), view.invoke_collect_trial_negative()]),
        });
    }

    fn dispatch_example_file(&self, request: ExampleFileRequest) {
        let Some(main) = self.main.upgrade() else { return };
        if self.trial.borrow().revision != request.revision { return; }
        if !main.get_ready() || main.get_exit_pending() || main.get_exit_preparing() || main.get_index_running() {
            self.trial_example_reply(request.revision, false, Default::default(), Default::default(), "当前无法处理样例文件，请稍后重试。");
        } else if main.get_busy() {
            let link = self.clone();
            slint::Timer::single_shot(Duration::from_millis(75), move || link.dispatch_example_file(request));
        } else {
            submit(&main, &self.sender, Command::Rules(Action::TrialExampleFile(request)));
            if !main.get_ready() {
                let revision = self.trial.borrow().revision;
                self.trial_example_reply(revision, false, Default::default(), Default::default(), "当前无法处理样例文件，请稍后重试。");
            }
        }
    }

    pub(super) fn trial_example_reply(&self, revision: i32, loaded: bool, positive: WordListTrialSample,
        negative: WordListTrialSample, status: &str) {
        let Some(view) = self.view.upgrade() else { return };
        let save = {
            let mut state = self.trial.borrow_mut();
            if state.revision != revision { return; }
            let Some(save) = state.example_save.take() else { return };
            save
        };
        let mut result = view.get_trial_result();
        if loaded {
            view.invoke_restore_trial_samples(positive, negative);
            result.positive = "".into();
            result.negative = "".into();
        }
        result.status = status.into();
        view.set_trial_result(result);
        view.set_busy(false);
        view.invoke_focus_trial_example_file(save);
    }

    pub(super) fn queue_trial(&self, panel: bool, include_empty: bool) {
        let Some(view) = self.view.upgrade() else { return };
        if !view.window().is_visible() || view.get_busy() || view.get_trial_open() != panel || view.get_raw_mode() || view.get_selected_line() <= 0 { return; }
        if !self.validate_legacy_gap(&view) { return; }
        self.cancel_trial();
        let expression = view.get_expression().to_string();
        if expression.is_empty() { view.set_trial_result(WordListTrialResult::default()); return; }
        let settings = view.get_settings();
        let row = (view.get_selected_line(), expression.clone(), settings.clone());
        let mut state = self.trial.borrow_mut();
        let mut result = WordListTrialResult::default();
        if panel && state.row.as_ref() == Some(&row) { result.description = view.get_trial_result().description; }
        result.status = if !panel || include_empty { "正在核对…".into() } else { "".into() };
        view.set_trial_result(result);
        let samples = if panel {
            [view.invoke_collect_trial_positive(), view.invoke_collect_trial_negative()].map(|sample|
                (include_empty || !sample.text.is_empty() || !sample.file_name.is_empty() || !sample.folder.is_empty()).then_some(sample))
        } else { [None, None] };
        state.row = Some(row);
        let cancel = Arc::new(AtomicBool::new(false));
        state.cancel = Some(cancel.clone());
        let request = Request { revision: state.revision, cancel, expression, settings, samples };
        let delay = if panel && !include_empty { 250 } else { 0 };
        let link = self.clone();
        slint::Timer::single_shot(Duration::from_millis(delay), move || link.dispatch_trial(request));
    }

    fn dispatch_trial(&self, request: Request) {
        let (Some(main), Some(view)) = (self.main.upgrade(), self.view.upgrade()) else { return };
        if request.cancel.load(Ordering::Acquire) || !view.window().is_visible() || view.get_raw_mode()
            || view.get_expression().as_str() != request.expression || view.get_settings() != request.settings
            || view.get_legacy_gap_invalid() { return; }
        if !main.get_ready() || main.get_exit_pending() || main.get_exit_preparing() || main.get_index_running() {
            let mut result = view.get_trial_result();
            result.status = "当前无法核对样例，请稍后重试。".into();
            view.set_trial_result(result);
            return;
        }
        if main.get_busy() {
            let link = self.clone();
            slint::Timer::single_shot(Duration::from_millis(75), move || link.dispatch_trial(request));
            return;
        }
        submit(&main, &self.sender, Command::Rules(Action::TrialSourceRow(request)));
    }

    pub(super) fn trial_reply(&self, revision: i32, result: WordListTrialResult) {
        let Some(view) = self.view.upgrade() else { return };
        let mut state = self.trial.borrow_mut();
        if state.revision != revision || !view.window().is_visible() || view.get_raw_mode() { return; }
        state.cancel = None;
        if view.get_legacy_gap_invalid() || !state.row.as_ref().is_some_and(|(line, text, settings)| *line == view.get_selected_line()
            && *text == view.get_expression().as_str() && *settings == view.get_settings()) { return; }
        view.set_trial_result(result);
    }
}
