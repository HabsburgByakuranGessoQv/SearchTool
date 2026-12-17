use super::{folder_picker, package_entry, post, require, submit, BodySourceEditor, Command, Peer, Policy, Result, SearchWindow};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use slint::ComponentHandle;
use std::{cell::RefCell, os::windows::fs::MetadataExt, path::{Component, Path, PathBuf, Prefix}, rc::Rc,
    sync::{atomic::{AtomicBool, Ordering}, mpsc, Arc}};

const ENCODINGS: [&str; 7] = ["Automatic", "Utf8", "Utf16LittleEndian", "Utf16BigEndian", "Utf32LittleEndian", "Utf32BigEndian", "Chinese"];
pub(super) const ALGORITHMS: [(&str, usize); 4] = [("Md5", 32), ("Sha1", 40), ("Sha256", 64), ("Sha512", 128)];
const ALGORITHM_LABELS: [&str; 4] = ["MD5", "SHA-1", "SHA-256", "SHA-512"];
const HASH_KINDS: [&str; 3] = ["Values", "SampleFile", "ListFile"];

#[derive(Clone, PartialEq, Serialize, Deserialize)]
pub(super) enum Source {
    Words { reference: Value, preview: Value },
    Hash(Value),
}

impl Source {
    pub(super) fn in_content(condition: &Value) -> Result<Option<Self>> {
        if matches!(condition["type"].as_str(), Some("WordList" | "FileHash")) ||
            (condition["type"] == "Words" && !condition["wordList"].is_null()) {
            Self::read(condition).map(Some)
        } else { Ok(None) }
    }

    pub(super) fn read(condition: &Value) -> Result<Self> {
        match condition["type"].as_str() {
            Some("WordList" | "Words") => {
                let reference = &condition["wordList"];
                check_reference(reference)?;
                let preview = &condition["wordListSource"];
                require(preview.is_null() || (preview["path"] == reference["path"] &&
                    preview["sha256"].as_str().is_some_and(package_entry::hex) && preview["entries"].as_u64().is_some_and(|entries| entries > 0) &&
                    preview["encoding"].as_str().is_some()), "词表预览不属于该文件。")?;
                Ok(Self::Words { reference: reference.clone(), preview: condition["wordListSource"].clone() })
            }
            Some("FileHash") => {
                let hash = &condition["fileHash"];
                check_hash(hash)?;
                Ok(Self::Hash(hash.clone()))
            }
            _ => Err("当前条件不使用正文来源".into()),
        }
    }

    pub(super) fn is_hash(&self) -> bool { matches!(self, Self::Hash(_)) }

    pub(super) fn condition(&self, all: bool, whole: bool) -> Value {
        match self {
            Self::Words { reference, .. } => json!({"type":"WordList", "words":[], "children":[],
                "wordList":reference, "requireAll":all, "wholeWords":whole}),
            Self::Hash(hash) => {
                let mut template = hash.clone();
                if template["source"] != "Values" {
                    template["values"] = json!([]);
                    template["snapshot"] = Value::Null;
                }
                json!({"type":"FileHash", "words":[], "children":[], "fileHash":template,
                    "requireAll":false, "wholeWords":false})
            }
        }
    }

    pub(super) fn reference_path(&self) -> Option<&Path> {
        match self {
            Self::Words { reference, .. } => reference["path"].as_str().map(Path::new),
            Self::Hash(hash) => hash["reference"]["path"].as_str().map(Path::new),
        }
    }

    pub(super) fn check_file(&self, root: &Path, policy: &Policy) -> Result<()> {
        if let Some(path) = self.reference_path() { check_source_file(path, root, policy)?; }
        Ok(())
    }

    pub(super) fn label(&self) -> String {
        let filename = self.reference_path().and_then(Path::file_name).and_then(|name| name.to_str()).unwrap_or_default();
        match self {
            Self::Words { preview, .. } => {
                let detail = if let (Some(entries), Some(encoding)) = (preview["entries"].as_u64(), preview["encoding"].as_str()) {
                    format!("{entries} 条 · {encoding}{}", if preview["changedSincePreview"] == true { " · 与预览时不同" } else { "" })
                } else { "开始扫描时读取".into() };
                format!("{filename} · {detail} · 每行按原文作为词条")
            }
            Self::Hash(hash) => {
                let algorithms = hash["algorithms"].as_array().into_iter().flatten().filter_map(|name| {
                    ALGORITHMS.iter().position(|(key, _)| name == *key).map(|index| ALGORITHM_LABELS[index])
                }).collect::<Vec<_>>().join("、");
                let count = hash["values"].as_array().map_or(0, Vec::len);
                if filename.is_empty() { format!("{algorithms} · {count} 项校验值") }
                else if hash["snapshot"].is_null() { format!("{algorithms} · {filename} · 开始扫描时读取") }
                else { format!("{algorithms} · {filename} · {count} 项") }
            }
        }
    }
}

fn check_reference(reference: &Value) -> Result<()> {
    let path = Path::new(reference["path"].as_str().ok_or("请选择本机文件")?);
    require(matches!(path.components().next(), Some(Component::Prefix(prefix)) if matches!(prefix.kind(), Prefix::Disk(_))) &&
        path.is_absolute() && path.components().skip(2).all(|part| matches!(part, Component::Normal(name) if
            name.to_str().is_some_and(package_entry::safe_relative))) && path.file_name().is_some() &&
        reference["encoding"].as_str().is_some_and(|encoding| ENCODINGS.contains(&encoding)) &&
        (reference["previewSha256"].is_null() || reference["previewSha256"].as_str().is_some_and(package_entry::hex)),
        "正文来源必须是普通本机文件。")
}

pub(super) fn check_source_file(path: &Path, root: &Path, policy: &Policy) -> Result<()> {
    let parent = path.parent().ok_or("没有可用的正文来源目录")?;
    if policy.preview() { policy.check_local(parent)?; }
    else { require(path.starts_with(root), "正文来源超出当前测试数据范围")?; }
    let metadata = package_entry::plain(path)?;
    require(metadata.is_file() && metadata.file_attributes() & 0x00441000 == 0, "请选择可读取的普通本机文件。")
}

pub(super) fn hash_values(text: &str, flags: [bool; 4]) -> Result<Vec<String>> {
    require(flags.contains(&true), "请至少选择一种校验算法。")?;
    require(text.encode_utf16().count() <= 1048576, "校验值输入过长。")?;
    let values = text.split([',', '\r', '\n']).map(str::trim).filter(|value| !value.is_empty()).collect::<Vec<_>>();
    require((1..=4096).contains(&values.len()) && values.iter().all(|value| valid_hash(value, flags)),
        "请输入与所选算法对应的完整十六进制校验值。")?;
    Ok(values.into_iter().map(str::to_ascii_uppercase).collect())
}

fn valid_hash(value: &str, flags: [bool; 4]) -> bool {
    value.bytes().all(|byte| byte.is_ascii_hexdigit()) &&
        ALGORITHMS.iter().zip(flags).any(|((_, length), chosen)| chosen && value.len() == *length)
}

fn check_hash(hash: &Value) -> Result<()> {
    let methods = hash["algorithms"].as_array().ok_or("文件校验算法无效")?;
    let flags = ALGORITHMS.map(|(key, _)| methods.iter().any(|method| method == key));
    require(!methods.is_empty() && methods.len() == flags.iter().filter(|&&checked| checked).count(), "文件校验算法无效。")?;
    let values = hash["values"].as_array().ok_or("缺少完整文件校验值")?;
    require(values.len() <= 4096 && values.iter().all(|value| value.as_str().is_some_and(|value| valid_hash(value, flags))), "完整文件校验值无效。")?;
    match hash["source"].as_str() {
        Some("Values") => require(!values.is_empty() && hash["reference"].is_null() && hash["snapshot"].is_null(), "文件校验值不完整。"),
        Some("SampleFile" | "ListFile") => {
            check_reference(&hash["reference"])?;
            require(hash["source"] != "SampleFile" || hash["reference"]["encoding"] == "Automatic", "样例文件不能选择文字编码。")?;
            let snapshot = &hash["snapshot"];
            require(if snapshot.is_null() { values.is_empty() } else {
                !values.is_empty() && snapshot["path"] == hash["reference"]["path"] && snapshot["entries"] == values.len() &&
                    snapshot["sha256"].as_str().is_some_and(package_entry::hex)
            }, "文件校验读取结果不完整。")
        }
        _ => Err("文件校验来源无效。".into()),
    }
}

pub(super) fn from_ui(ui: &SearchWindow) -> Option<Source> {
    serde_json::from_str(ui.get_scan_body_source_json().as_str()).ok()
}

pub(super) fn render_main(ui: &SearchWindow, source: Option<&Source>) {
    ui.set_scan_body_source_json(source.map(|source| serde_json::to_string(source).expect("serializable body source")).unwrap_or_default().into());
    ui.set_scan_body_source_kind(source.map_or(0, |source| if source.is_hash() { 2 } else { 1 }));
    ui.set_scan_body_source_label(source.map(Source::label).unwrap_or_default().into());
    if matches!(source, Some(Source::Words { .. })) && ui.get_scan_word_relation() == 2 {
        ui.set_scan_word_relation(0);
    }
}

pub(super) struct Read {
    name_list: bool,
    word_list: bool,
    request: Value,
    cancel: Arc<AtomicBool>,
}

#[derive(Serialize, Deserialize)]
struct ReadResult { source: Source, sample: String, note: String }

pub(super) fn execute(read: Read, peer: &mut Peer, root: &Path, policy: &Policy, weak: &slint::Weak<SearchWindow>) {
    let outcome = (|| -> Result<ReadResult> {
        let reference = if read.word_list { &read.request } else { &read.request["reference"] };
        check_reference(reference)?;
        let path=Path::new(reference["path"].as_str().unwrap());
        if read.name_list {
            check_source_file(path, &root.join("files"), policy)?;
            let result=peer.read_body_source("wordList", json!({"kind":"Name","reference":reference}), &read.cancel)?;
            let reference=super::temporary_name::verified_word_list(reference,&result)?;
            let (sample,status)=super::temporary_name::word_list_preview(&result);
            return Ok(ReadResult { source: Source::Words { reference, preview: result["source"].clone() }, sample, note: status });
        }
        check_source_file(path, root, policy)?;
        if read.word_list {
            let result = peer.read_body_source("wordList", json!({"kind":"Content", "reference":reference}), &read.cancel)?;
            let mut preview = result["source"].clone();
            require(preview["path"] == reference["path"] && preview["sha256"].as_str().is_some_and(package_entry::hex) &&
                preview["entries"].as_u64().is_some_and(|entries| entries > 0) && preview["encoding"].is_string(), "无法确认词表预览。")?;
            let sample = result["sample"].as_array().filter(|sample| sample.len() <= 10).ok_or("词表示例无效")?;
            let mut lines = Vec::with_capacity(sample.len());
            let mut expression = false;
            for line in sample {
                let number = line["line"].as_u64().filter(|number| *number > 0).ok_or("词表行号无效")?;
                let text = super::field(line, "text")?;
                expression |= text.contains(['*', '?', '<', '>']) || text.split(|ch: char| ch.is_whitespace() || matches!(ch, '(' | ')')).any(|token|
                    matches!(token, "AND" | "OR" | "NOT" | "NEAR" | "LIKE" | "REGEX" | "FILELIST" | "LINES" | "DOSEX") || token.starts_with("NEAR:") || token.starts_with("LINES:"));
                lines.push(format!("{number}　{text}"));
            }
            let mut reference = reference.clone();
            reference["previewSha256"] = preview["sha256"].clone();
            let mut note = if preview["changedSincePreview"] == true { " · 内容已更新".to_owned() } else { String::new() };
            preview["changedSincePreview"] = json!(false);
            if expression { note.push_str(" · 前几行含组合符号，仍按原文查找。旧版组合词表请在规则集选择“导入…”。"); }
            Ok(ReadResult { source: Source::Words { reference, preview }, sample: lines.join("\n"), note })
        } else {
            let hash = peer.read_body_source("fileHash", read.request.clone(), &read.cancel)?;
            check_hash(&hash)?;
            require(hash["source"] == read.request["source"] && hash["algorithms"] == read.request["algorithms"] &&
                hash["reference"]["path"] == reference["path"] && hash["reference"]["encoding"] == reference["encoding"] &&
                !hash["snapshot"].is_null(), "无法确认所选文件校验来源。")?;
            Ok(ReadResult { source: Source::Hash(hash), sample: String::new(), note: String::new() })
        }
    })();
    let (value, ok) = match outcome {
        Ok(value) => (serde_json::to_string(&value).expect("serializable source preview"), true),
        Err(error) => (error.to_string(), false),
    };
    post(weak, move |ui| {
        if !read.cancel.load(Ordering::Acquire) {
            ui.global::<BodySourceEditor>().invoke_read_result(value.into(), ok);
        }
    });
}

struct Draft {
    rule:Option<(String,String,bool)>,
    word_list: bool,
    words: Option<Source>,
    hashes: [Option<Value>; 2],
    algorithm_order: Vec<&'static str>,
    pending: Option<Arc<AtomicBool>>,
}

impl Draft {
    fn open(word_list: bool, source: Option<Source>) -> Self {
        let mut draft = Self { rule:None, word_list, words: None, hashes: [None, None], algorithm_order: vec!["Sha256"], pending: None };
        match source {
            Some(source @ Source::Words { .. }) if word_list => draft.words = Some(source),
            Some(Source::Hash(hash)) if !word_list => {
                draft.read_algorithm_order(&hash);
                if let Ok(index) = usize::try_from(hash_kind(&hash) - 1) { draft.hashes[index] = Some(hash); }
            }
            _ => (),
        }
        draft
    }

    fn reference(&self, kind: i32) -> Option<&Value> {
        if self.word_list {
            if let Some(Source::Words { reference, .. }) = &self.words { Some(reference) } else { None }
        } else { self.hash(kind).map(|hash| &hash["reference"]) }
    }

    fn hash(&self, kind: i32) -> Option<&Value> { self.hashes.get(kind.wrapping_sub(1) as usize)?.as_ref() }

    fn read_algorithm_order(&mut self, hash: &Value) {
        self.algorithm_order = hash["algorithms"].as_array().into_iter().flatten().filter_map(|value| {
            ALGORITHMS.iter().find(|(key, _)| value == *key).map(|(key, _)| *key)
        }).collect();
    }

    fn methods(&self, editor: &BodySourceEditor) -> Vec<&'static str> {
        let selected = flags(editor);
        let mut methods = Vec::with_capacity(4);
        for name in self.algorithm_order.iter().copied().chain(ALGORITHMS.map(|(name, _)| name)) {
            let index = ALGORITHMS.iter().position(|(key, _)| *key == name).expect("known hash algorithm");
            if selected[index] && !methods.contains(&name) { methods.push(name); }
        }
        methods
    }

    fn request(&self, editor: &BodySourceEditor, path: &Path) -> Value {
        let kind = editor.get_hash_kind();
        let encoding = if self.word_list || kind == 2 {
            ENCODINGS.get(editor.get_encoding() as usize).copied().unwrap_or(ENCODINGS[0])
        } else { ENCODINGS[0] };
        let mut reference = json!({"path":path, "encoding":encoding, "matchWholeName":true});
        if let Some(previous) = self.reference(kind).filter(|old| old["path"] == reference["path"]) {
            reference["previewSha256"] = previous["previewSha256"].clone();
        }
        if self.word_list {
            if editor.get_name_list() { reference["matchWholeName"]=json!(editor.get_whole_name()); }
            reference
        }
        else { json!({"source":HASH_KINDS[kind as usize], "reference":reference,
            "algorithms":self.methods(editor), "values":[]}) }
    }

    fn accepted(&self, editor: &BodySourceEditor) -> Result<Source> {
        if self.word_list {
            let mut source=self.words.clone().ok_or("请选择本机词表文件。")?;
            if let Source::Words { reference, .. }=&mut source {
                if editor.get_name_list() { reference["matchWholeName"]=json!(editor.get_whole_name()); }
            }
            return Ok(source);
        }
        let kind = editor.get_hash_kind();
        if kind == 0 {
            let values = hash_values(editor.get_values().as_str(), flags(editor))?;
            return Ok(Source::Hash(json!({"source":"Values", "algorithms":self.methods(editor), "values":values})));
        }
        let previous = self.hash(kind).ok_or("请选择用于校验的本机文件。")?;
        let path = previous["reference"]["path"].as_str().ok_or("文件校验来源不完整")?;
        let mut current = self.request(editor, Path::new(path));
        if current["algorithms"] == previous["algorithms"] && current["reference"]["encoding"] == previous["reference"]["encoding"] {
            current = previous.clone();
        }
        check_hash(&current)?;
        Ok(Source::Hash(current))
    }

    fn show_hash_source(&self, editor: &BodySourceEditor) {
        let kind = editor.get_hash_kind();
        let active = self.hash(kind);
        editor.set_confirmed_path(active.and_then(|v|v["reference"]["path"].as_str()).unwrap_or_default().into());
        let methods = self.methods(editor);
        let text = match kind {
            _ if methods.is_empty() => "未选算法 · 请选择至少一种校验算法。".into(),
            0 if editor.get_values().is_empty() => "未填校验值 · 请填写完整校验值。".into(),
            0 => "按文件的完整校验值比较。".into(),
            _ if active.is_some() => {
                let previous = active.unwrap();
                if previous["algorithms"] != json!(methods) || (kind == 2 && encoding_index(&previous["reference"]) != editor.get_encoding()) {
                    "待重新读取 · 算法或编码已改变，之前的读取结果不适用于当前设置。".into()
                } else {
                    Source::Hash(previous.clone()).label()
                }
            }
            1 => "选择用于比较的样例文件。".into(),
            _ => "清单中每行一个完整校验值。".into(),
        };
        editor.set_summary(text.into());
    }
}

fn hash_kind(hash: &Value) -> i32 { HASH_KINDS.iter().position(|kind| hash["source"] == *kind).unwrap_or(1) as i32 }
fn encoding_index(reference: &Value) -> i32 { ENCODINGS.iter().position(|encoding| reference["encoding"] == *encoding).unwrap_or(0) as i32 }
fn flags(editor: &BodySourceEditor) -> [bool; 4] { [editor.get_md5(), editor.get_sha1(), editor.get_sha256(), editor.get_sha512()] }

fn begin_read(ui: &SearchWindow, draft: &mut Draft, path: &Path, sender: &mpsc::SyncSender<Command>) {
    if ui.get_busy() || !ui.get_body_source_open() { return; }
    let editor = ui.global::<BodySourceEditor>();
    let request = draft.request(&editor, path);
    if !draft.word_list && !flags(&editor).contains(&true) { editor.set_error("请至少选择一种校验算法。".into()); return; }
    let cancel = Arc::new(AtomicBool::new(false));
    submit(ui, sender, Command::ReadBodySource(Read { name_list: editor.get_name_list(), word_list: draft.word_list, request, cancel: cancel.clone() }));
    if ui.get_busy() {
        draft.pending = Some(cancel);
        editor.set_reading(true);
        editor.set_error("".into());
    }
}

pub(super) fn wire(ui: &SearchWindow, tx: &mpsc::SyncSender<Command>, picker_start: PathBuf) {
    let state = Rc::new(RefCell::<Option<Draft>>::new(None));
    let window = ui.as_weak(); let session = state.clone();
    ui.on_open_body_source(move |word_list| {
        let Some(ui) = window.upgrade() else { return };
        if ui.get_body_source_open() || ui.get_busy() || ui.get_exit_pending(){return;}
        let rule=ui.get_section()==2;
        let source=if rule {
            if !ui.get_rule_editable() || ui.get_rule_conflict() || (!word_list && ui.get_rule_name_domain()){return;}
            if word_list {
                match ui.get_rule_kind().as_str() {
                    "Words" if !ui.get_rule_name_domain() => None,
                    "Contains"|"StartsWith"|"EndsWith"|"Equals" if ui.get_rule_name_domain() => None,
                    "WordList" => {
                        let Ok(value)=serde_json::from_str::<Value>(ui.get_rule_word_seed().as_str()) else{return;};
                        let Ok(source)=Source::read(&value) else{return;};
                        Some(source)
                    }
                    _ => return,
                }
            } else {
                if ui.get_rule_kind()!="FileHash"{return;}
                let Ok(hash)=serde_json::from_str::<Value>(ui.get_rule_hash_seed().as_str()) else{return;};
                if !hash["algorithms"].is_array(){return;}
                Some(Source::Hash(hash))
            }
        }else{
            if ui.get_section()!=0 || !ui.get_body_requirements() || !ui.get_scan_content_enabled(){return;}
            from_ui(&ui)
        };
        let mut draft = Draft::open(word_list, source.clone());
        let name_list=rule && ui.get_rule_name_domain();
        if rule{draft.rule=Some((ui.get_rule_id().into(),ui.get_rule_key().into(),name_list));}
        let editor = ui.global::<BodySourceEditor>();
        editor.set_word_list(word_list);
        editor.set_name_list(name_list);
        editor.set_whole_name(draft.reference(0).is_none_or(|r|r["matchWholeName"]!=false));
        editor.set_confirmed_path("".into());
        editor.set_sample("".into()); editor.set_show_sample(false);
        editor.set_error("".into()); editor.set_reading(false);
        editor.set_hash_kind(1); editor.set_encoding(0); editor.set_values("".into());
        editor.set_md5(false); editor.set_sha1(false); editor.set_sha256(true); editor.set_sha512(false);
        if word_list {
            if let Some(existing @ Source::Words { reference, .. }) = draft.words.as_ref() {
                editor.set_encoding(encoding_index(reference));
                let label=if name_list {
                    let file=existing.reference_path().and_then(Path::file_name).unwrap_or_default().to_string_lossy();
                    format!("{file} · 开始扫描时读取")
                } else { existing.label() };
                editor.set_summary(label.into());
            } else { editor.set_summary(if name_list { "每行一个名称。".into() } else { "每行一个词语。".into() }); }
        } else {
            if let Some(Source::Hash(hash)) = source {
                editor.set_hash_kind(hash_kind(&hash));
                editor.set_encoding(encoding_index(&hash["reference"]));
                editor.set_md5(hash["algorithms"].as_array().unwrap().contains(&json!("Md5")));
                editor.set_sha1(hash["algorithms"].as_array().unwrap().contains(&json!("Sha1")));
                editor.set_sha256(hash["algorithms"].as_array().unwrap().contains(&json!("Sha256")));
                editor.set_sha512(hash["algorithms"].as_array().unwrap().contains(&json!("Sha512")));
                if editor.get_hash_kind() == 0 {
                    let values = hash["values"].as_array().unwrap().iter().filter_map(Value::as_str).collect::<Vec<_>>().join("\n");
                    editor.set_values(values.into());
                }
            }
            if rule && editor.get_hash_kind()==0{
                editor.set_values(ui.get_rule_words());
                if ui.get_rule_words().trim().is_empty(){editor.set_hash_kind(1);}
                editor.set_md5(ui.get_rule_hash_md5());
                editor.set_sha1(ui.get_rule_hash_sha1());
                editor.set_sha256(ui.get_rule_hash_sha256());
                editor.set_sha512(ui.get_rule_hash_sha512());
            }
            draft.show_hash_source(&editor);
        }
        *session.borrow_mut() = Some(draft);
        ui.invoke_show_body_source();
    });

    let session = state.clone();
    ui.on_body_source_closed(move || {
        if let Some(draft) = session.borrow_mut().take() {
            if let Some(cancel) = draft.pending { cancel.store(true, Ordering::Release); }
        }
    });

    let window = ui.as_weak();
    ui.on_remove_body_source(move || {
        let Some(ui) = window.upgrade() else { return };
        if ui.get_scan_body_source_kind() == 0 || ui.get_busy() { return; }
        if ui.get_scan_word_relation() == 2 { ui.set_scan_word_relation(0); }
        ui.set_query("".into());
        ui.set_scan_word_terms(Default::default());
        render_main(&ui, None);
        ui.invoke_focus_temporary_words();
    });

    let editor = ui.global::<BodySourceEditor>();
    let (window, session, sender) = (ui.as_weak(), state.clone(), tx.clone());
    editor.on_choose(move || {
        let Some(ui) = window.upgrade() else { return };
        if ui.get_busy() || !ui.get_body_source_open() { return; }
        let editor = ui.global::<BodySourceEditor>();
        let (kind, folder) = {
            let session = session.borrow();
            let Some(draft) = session.as_ref() else { return };
            let kind = if draft.word_list { 0 } else { editor.get_hash_kind() };
            let folder = draft.reference(kind).and_then(|reference| reference["path"].as_str())
                .and_then(|path| Path::new(path).parent()).filter(|path| path.is_dir()).unwrap_or(&picker_start).to_owned();
            (kind, folder)
        };
        ui.set_owned_dialog_open(true);
        let selected = if editor.get_name_list() { folder_picker::pick_name_word_list(ui.window(), &folder) }
            else { folder_picker::pick_body_source(ui.window(), &folder, kind) };
        ui.set_owned_dialog_open(false);
        super::finish_deferred_session_notice(&ui);
        if !ui.get_body_source_open() || ui.get_exit_pending() { return; }
        match selected {
            Ok(Some(path)) => {
                if let Some(draft) = session.borrow_mut().as_mut() { begin_read(&ui, draft, &path, &sender); }
            }
            Ok(None) => (),
            Err(error) => editor.set_error(error.to_string().into()),
        }
    });

    let (window, session, sender) = (ui.as_weak(), state.clone(), tx.clone());
    editor.on_preview(move || {
        let Some(ui) = window.upgrade() else { return };
        let editor = ui.global::<BodySourceEditor>();
        let mut session = session.borrow_mut();
        let Some(draft) = session.as_mut() else { return };
        let path = draft.reference(editor.get_hash_kind()).and_then(|reference| reference["path"].as_str()).map(PathBuf::from);
        if let Some(path) = path { begin_read(&ui, draft, &path, &sender); }
        else if !draft.word_list { editor.set_error("请选择用于校验的本机文件。".into()); }
    });

    let (window, session) = (ui.as_weak(), state.clone());
    editor.on_hash_changed(move |source_changed| {
        let Some(ui) = window.upgrade() else { return };
        let editor = ui.global::<BodySourceEditor>();
        if let Some(draft) = session.borrow().as_ref() {
            if source_changed { editor.set_encoding(draft.reference(editor.get_hash_kind()).map_or(0, encoding_index)); }
            editor.set_error("".into());
            draft.show_hash_source(&editor);
        }
    });

    let (window, session) = (ui.as_weak(), state.clone());
    editor.on_read_result(move |text, ok| {
        let Some(ui) = window.upgrade() else { return };
        let editor = ui.global::<BodySourceEditor>();
        editor.set_reading(false);
        let mut session = session.borrow_mut();
        let Some(draft) = session.as_mut() else { return };
        if !ui.get_body_source_open() || !draft.pending.take().is_some_and(|cancel| !cancel.load(Ordering::Acquire)) { return; }
        if !ok {
            if draft.word_list { editor.set_encoding(draft.reference(0).map_or(0, encoding_index)); }
            editor.set_error(text);
            return;
        }
        let Ok(result) = serde_json::from_str::<ReadResult>(text.as_str()) else { editor.set_error("无法确认正文来源。".into()); return; };
        match result.source {
            source @ Source::Words { .. } => {
                if editor.get_name_list() {
                    let filename=source.reference_path().and_then(Path::file_name).unwrap_or_default().to_string_lossy();
                    editor.set_summary(format!("{filename} · {}",result.note).into());
                } else { editor.set_summary(format!("{}{}", source.label(), result.note).into()); }
                editor.set_sample(result.sample.into());
                draft.words = Some(source);
            }
            Source::Hash(hash) => {
                draft.read_algorithm_order(&hash);
                if let Ok(index) = usize::try_from(hash_kind(&hash) - 1) { draft.hashes[index] = Some(hash); }
                draft.show_hash_source(&editor);
            }
        }
    });

    let window = ui.as_weak();
    let sender=tx.clone();
    editor.on_apply(move || {
        let Some(ui) = window.upgrade() else { return };
        if ui.get_busy() || !ui.get_body_source_open() || ui.get_exit_pending() { return; }
        let rule=state.borrow().as_ref().and_then(|d|d.rule.clone());
        if rule.is_none() && (!ui.get_scan_content_enabled() || ui.get_section()!=0){return;}
        let editor = ui.global::<BodySourceEditor>();
        let accepted = state.borrow().as_ref().map(|draft| draft.accepted(&editor));
        match accepted {
            Some(Ok(source)) => {
                if let Some((id,key,name_list))=rule{
                    if ui.get_section()!=2 || ui.get_rule_id().as_str()!=id || ui.get_rule_key().as_str()!=key ||
                        !ui.get_rule_editable() || ui.get_rule_conflict() || ui.get_rule_name_domain()!=name_list ||
                        source.is_hash()==editor.get_word_list(){
                        editor.set_error("规则条件已变化，未替换来源。".into());
                        return;
                    }
                    let action=if source.is_hash() {
                        super::rule_workspace::Action::SetHashSource(id,source.condition(false,false),super::rule_form(&ui))
                    } else {
                        super::rule_workspace::Action::SetWordSource(id,key,name_list,source.condition(false,false),super::rule_form(&ui))
                    };
                    submit(&ui,&sender,Command::Rules(action));
                    if !ui.get_busy(){editor.set_error("来源未提交，请稍后重试。".into());return;}
                }else{render_main(&ui, Some(&source));}
                ui.invoke_close_body_source();
            }
            Some(Err(error)) => editor.set_error(error.to_string().into()),
            None => (),
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn frozen_hash_drops_only_reference_preview_values() {
        let digest = "a".repeat(64);
        let hash = json!({"source":"SampleFile", "algorithms":["Sha256"], "values":[digest],
            "reference":{"path":r"C:\qa\sample.txt", "encoding":"Automatic"},
            "snapshot":{"path":r"C:\qa\sample.txt", "entries":1, "sha256":digest}});
        let source = Source::read(&json!({"type":"FileHash", "fileHash":hash})).unwrap();
        let condition = source.condition(true, true);
        assert_eq!(condition["fileHash"]["reference"], hash["reference"]);
        assert_eq!(condition["fileHash"]["values"], json!([]));
        assert!(condition["fileHash"]["snapshot"].is_null());
        assert_eq!(condition["wholeWords"], false);
        let parsed = hash_values(&format!(" {},\n{} ", "a".repeat(32), "b".repeat(64)), [true, false, true, false]).unwrap();
        assert_eq!(parsed, ["A".repeat(32), "B".repeat(64)]);
        assert!(hash_values(&"a".repeat(32), [false, false, true, false]).is_err());
    }

    #[test]
    fn materialized_word_list_round_trips_as_a_reference() {
        let reference = json!({"path":r"C:\qa\words.txt", "encoding":"Automatic"});
        let source = Source::in_content(&json!({"type":"Words", "wordList":reference, "words":["match"]})).unwrap().unwrap();
        let restored = source.condition(true, false);
        assert_eq!(restored["type"], "WordList");
        assert_eq!(restored["wordList"], reference);
        assert_eq!(restored["words"], json!([]));
    }
}
