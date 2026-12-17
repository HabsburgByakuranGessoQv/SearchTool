//! A confirmed, per-data-space scan form. The existing Host remains the
//! authority for discovery, metadata, matching and archive/mail handling.
use super::{require,Result,search_scope::Confirmed};
use crate::{file_attribute_input, file_dates::{self, CUSTOM_MODE, CustomDateRange}};
use serde_json::{json,Map,Value};
use std::collections::BTreeSet;
use chrono::{DateTime,Datelike,Days,FixedOffset,Local,NaiveDate,NaiveDateTime,Offset,SecondsFormat,TimeDelta,TimeZone,Utc};

pub(super) const MAX_ADDITIONAL_FOLDER_GROUPS: usize = 32;
fn default_mode(mode: &i32) -> bool { *mode == 0 }

const DOS_ATTRIBUTES: [(&str, u32); 4] = [
    ("ReadOnly", 0x0001), ("Hidden", 0x0002), ("System", 0x0004), ("Archive", 0x0020),
];
const FILESYSTEM_ATTRIBUTES: [(&str, u32); 4] = [
    ("Compressed", 0x0800), ("Encrypted", 0x4000), ("SparseFile", 0x0200), ("NotContentIndexed", 0x2000),
];

fn unrestricted_attributes(attributes: &[i32; 4]) -> bool {
    *attributes == [0; 4]
}

fn attribute_mask(value: &Value) -> Result<u32> {
    let flags = DOS_ATTRIBUTES.iter().chain(&FILESYSTEM_ATTRIBUTES);
    let invalid = "记录中的文件属性条件无效，可在审阅页查看冻结条件";
    let mask = match value {
        Value::Null => 0,
        Value::String(name) if name == "None" => 0,
        Value::String(names) => {
            let mut mask = 0;
            for name in names.split(',') {
                let (_, bit) = flags.clone().find(|(known, _)| *known == name.trim()).ok_or(invalid)?;
                mask |= bit;
            }
            mask
        }
        _ => value.as_u64().and_then(|mask| u32::try_from(mask).ok()).ok_or(invalid)?,
    };
    let supported = flags.fold(0, |mask, (_, bit)| mask | bit);
    require(mask & !supported == 0, invalid)?;
    Ok(mask)
}

#[derive(Clone, Debug, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct FolderDraft {
    pub include: String,
    pub exclude: String,
    pub match_case: bool,
    pub mode: i32,
}

#[derive(Clone, Debug, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
pub(super) struct AttributeText {
    pub minimum: String,
    pub maximum: String,
    pub after: String,
    pub before: String,
}

#[derive(Clone,Debug,PartialEq,Eq,serde::Serialize,serde::Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Draft{
    pub content:bool,pub all:bool,pub whole:bool,
    pub name:String,pub full_path:bool,pub name_case:bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub name_condition: Option<Value>,
    pub extensions:String,pub minimum:String,pub maximum:String,
    pub target:i32,pub attributes:[i32;4],
    #[serde(default, skip_serializing_if = "unrestricted_attributes")]
    pub filesystem_attributes: [i32; 4],
    pub archives:bool,pub mail:bool,
    #[serde(skip)]
    pub execution: super::scan_execution::Settings,
    pub date_kind:i32,pub date_after:String,pub date_before:String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub custom_date_range: Option<CustomDateRange>,
    #[serde(skip)]
    pub attribute_text: Option<AttributeText>,
    pub encoding:i32,pub line_endings:i32,pub unknown_text:bool,
    #[serde(default, skip_serializing_if = "default_mode")]
    pub compressed_document_mode: i32,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub disabled_document_readers: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub filter_readers: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub converter_readers: String,
    #[serde(default)] pub date_mode:i32,
    #[serde(default)] pub recent_days:String,
    #[serde(default, skip_serializing_if = "String::is_empty")] pub excluded_locations: String,
    #[serde(default)] pub folder_include:String,
    #[serde(default)] pub folder_exclude:String,
    #[serde(default)] pub folder_case:bool,
    #[serde(default, skip_serializing_if = "default_mode")] pub folder_mode: i32,
    #[serde(default, skip_serializing_if = "Vec::is_empty")] pub folder_groups: Vec<FolderDraft>,
    #[serde(default)] pub expand_tar:bool,
}
impl Default for Draft{
    fn default()->Self{Self{content:true,all:false,whole:false,name:String::new(),full_path:false,name_case:false,name_condition:None,
        extensions:String::new(),minimum:String::new(),maximum:String::new(),target:0,attributes:[0;4],filesystem_attributes:[0;4],archives:false,mail:false,
        execution: Default::default(), date_kind:0,date_after:String::new(),date_before:String::new(),custom_date_range:None,attribute_text:None,
        encoding:0,line_endings:0,unknown_text:false,
        compressed_document_mode:0,disabled_document_readers:String::new(),filter_readers:String::new(),converter_readers:String::new(),
        date_mode:0,recent_days:String::new(),excluded_locations:String::new(),folder_include:String::new(),folder_exclude:String::new(),folder_case:false,
        folder_mode:0,folder_groups:Vec::new(),expand_tar:false}}
}
#[derive(Clone,Debug,PartialEq,Eq,serde::Serialize,serde::Deserialize)]
pub(super) struct Conditions{
    pub draft:Draft,extensions:Vec<String>,minimum:Option<i64>,maximum:Option<i64>,
    required:u32,excluded:u32,recent:Option<u32>,folders:Option<Value>,
    reader_overrides: Map<String, Value>,
    pub body_scope: BodyScope,
}
impl Default for Conditions{fn default()->Self{Self::parse(Draft::default()).expect("valid defaults")}}

#[derive(Clone, Debug, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
pub(super) struct BodyScope {
    pub file_name: bool,
    pub folder: bool,
    pub per_line: bool,
    pub limit_lines: bool,
    pub first: String,
    pub last: String,
}

impl Default for BodyScope {
    fn default() -> Self {
        Self { file_name: false, folder: false, per_line: false, limit_lines: false, first: "1".into(), last: String::new() }
    }
}

impl BodyScope {
    const INVALID_LINES: &str = "请填写有效的正文起始行和截止行，截止行可留空。";

    pub fn read(content: &Value) -> Result<Self> {
        let mut scope = Self {
            file_name: content["includeFileName"] == true,
            folder: content["includeFolderPath"] == true,
            per_line: content["bodyLineByLine"] == true,
            ..Self::default()
        };
        let lines = &content["bodyLines"];
        if !lines.is_null() {
            scope.limit_lines = true;
            scope.first = lines["first"].as_i64().ok_or(Self::INVALID_LINES)?.to_string();
            if !lines["last"].is_null() {
                scope.last = lines["last"].as_i64().ok_or(Self::INVALID_LINES)?.to_string();
            }
            scope.line_range()?;
        }
        Ok(scope)
    }

    pub(super) fn line_range(&self) -> Result<Value> {
        fn positive_line(text: &str) -> Option<i32> {
            let text = text.trim();
            if !text.bytes().all(|byte| byte.is_ascii_digit()) { return None; }
            text.parse::<i32>().ok().filter(|line| *line >= 1)
        }
        let first = positive_line(&self.first).ok_or(Self::INVALID_LINES)?;
        let last = if self.last.trim().is_empty() { None } else {
            Some(positive_line(&self.last).filter(|line| *line >= first).ok_or(Self::INVALID_LINES)?)
        };
        Ok(json!({"first":first,"last":last}))
    }

    pub fn active(&self) -> bool {
        self.file_name || self.folder || self.per_line || self.limit_lines
    }

    pub fn apply(&self, mut content: Value) -> Result<Value> {
        match content["type"].as_str() {
            Some("FileHash") => return Ok(content),
            Some("Words" | "WordList") if !self.limit_lines && !self.per_line => {
                if self.file_name { content["includeFileName"] = json!(true); }
                if self.folder { content["includeFolderPath"] = json!(true); }
            }
            _ => {}
        }
        if self.per_line { content["bodyLineByLine"] = json!(true); }
        if self.limit_lines { content["bodyLines"] = self.line_range()?; }
        Ok(content)
    }
}

fn valid_name(name: &str) -> bool {
    name.encode_utf16().count() <= 1024 && !name.contains('\0')
}

// Match the existing Host normalization; never split a literal word at
// spaces or treat a no-extension selector as no condition.
pub(super) fn extensions(text:&str,max_len:usize)->Result<Vec<String>>{
    require(text.len()<=65536,"文件类型条件过长")?;
    let mut seen=BTreeSet::new();let mut values=Vec::new();
    for raw in text.split([',',';','\r','\n','，','；']){
        let s=raw.trim();if s.is_empty(){continue;}
        let s=s.strip_prefix('*').filter(|_|s.starts_with("*.")).unwrap_or(s);
        require(s.encode_utf16().count()<=max_len&&!s.contains(['*','?','/','\\',':','\0']),"文件类型无效，请用逗号分隔扩展名")?;
        let s=if s=="."{String::new()}else if s.starts_with('.') {s.to_lowercase()}else{format!(".{}",s.to_lowercase())};
        require(s.encode_utf16().count()<=max_len,"规范化后的文件类型过长")?;
        if seen.insert(s.clone()){values.push(s);}
        require(values.len()<=256,"文件类型过多")?;
    }
    Ok(values)
}
fn bound(text:&str)->Result<Option<i64>>{
    let text=text.trim();
    if text.is_empty(){return Ok(None);}
    require(text.len()<=19&&text.bytes().all(|b|b.is_ascii_digit()),"文件大小请输入非负整数字节数")?;
    Ok(Some(text.parse::<i64>().map_err(|_|"文件大小超出范围")?))
}
pub(super) fn pending_words(text: &str) -> impl Iterator<Item = &str> {
    let multiline = text.contains(['\r', '\n']);
    text.split(['\r', '\n']).filter(move |word| {
        if multiline { !word.trim().is_empty() } else { !word.is_empty() }
    })
}

pub(super) const DEFAULT_NEAR_GAP: &str = "100";
const MAX_NEAR_GAP: u32 = 32768;

pub(super) enum Body {
    Words(Vec<String>),
    Near { words: [String; 2], gap: String, separate: bool },
    Source(super::temporary_sources::Source),
    Frozen(Value),
}
impl Body {
    fn read(value: &Value) -> Result<Self> {
        if let Some(source) = super::temporary_sources::Source::in_content(value)? { return Ok(Self::Source(source)); }
        let words = condition_list(&value["words"])?;
        match value["type"].as_str() {
            None if value.is_null() => Ok(Self::Words(Vec::new())),
            Some("Words") => Ok(Self::Words(words)),
            Some("Near") => Ok(Self::Near {
                words: words.try_into().map_err(|_| "记录中的词距条件缺少两段文字")?,
                gap: value["maximumGap"].as_u64().ok_or("记录中的词距条件缺少字符间距")?.to_string(),
                separate: value["separateNearTerms"] == true,
            }),
            _ => Err("该正文条件无法填入文字查找表单，可在审阅页按冻结条件执行".into()),
        }
    }

    pub(super) fn word_count(&self) -> usize {
        match self { Self::Words(words) => words.len(), Self::Near { .. } => 2, Self::Source(_) | Self::Frozen(_) => 0 }
    }

    fn is_file_hash(&self) -> bool { matches!(self, Self::Source(source) if source.is_hash()) }

    pub(super) fn invalid_near_field(&self) -> Option<(i32, &'static str)> {
        let Self::Near { words, gap, .. } = self else { return None; };
        let valid_term = |text: &str| !text.is_empty() && text.encode_utf16().count() <= 4096 && !text.contains(['\r', '\n', '\0']);
        if !valid_term(&words[0]) { return Some((0, "请在第一段填写有效的单行文字。")); }
        if !valid_term(&words[1]) { return Some((1, "请在第二段填写有效的单行文字。")); }
        if read_near_gap(gap).is_none() { return Some((2, "最多相隔请填写 0 至 32768 之间的整数。")); }
        None
    }

    pub(super) fn condition(&self, all: bool, whole: bool, preview: bool) -> Result<Value> {
        match self {
            Self::Words(words) => word_condition(words, all, whole, preview),
            Self::Near { words, gap, separate } => {
                require(!preview, "输入预查仅支持普通词语，请使用正式查找")?;
                if let Some((_, message)) = self.invalid_near_field() { return Err(message.into()); }
                Ok(json!({"type":"Near", "words":words, "maximumGap":read_near_gap(gap),
                    "wholeWords":whole, "separateNearTerms":separate}))
            }
            Self::Source(source) => {
                require(!preview, "输入预查仅支持普通词语，请使用正式查找")?;
                Ok(source.condition(all, whole))
            }
            Self::Frozen(content) => {
                require(!preview, "冻结条件不能用于输入预查")?;
                Ok(content.clone())
            }
        }
    }
}

fn read_near_gap(text: &str) -> Option<u32> {
    let text = text.trim();
    if !text.bytes().all(|byte| byte.is_ascii_digit()) { return None; }
    text.parse().ok().filter(|gap| *gap <= MAX_NEAR_GAP)
}

fn word_condition(words: &[String], all: bool, whole: bool, preview: bool) -> Result<Value> {
    validate_words(words, preview)?;
    Ok(json!({"type":"Words","words":words,"requireAll":all,"wholeWords":whole}))
}

// Only pending input is split into lines. Committed selections are literal terms.
fn validate_words(words:&[String],preview:bool)->Result<()>{
    let (n,each,total)=if preview{(32,1024,8192)}else{(1024,4096,65536)};
    require(!words.is_empty()&&words.len()<=n&&words.iter().all(|w|!w.is_empty()&&!w.contains('\0')&&w.encode_utf16().count()<=each)
        &&words.iter().map(|w|w.encode_utf16().count()).sum::<usize>()<=total,
        if preview{"输入预查仅支持1至32个有效词语"}else if words.is_empty(){"请添加要查找的词语。"}else{"请输入有效查找文字"})
}
const ENCODINGS:[&str;9]=["Automatic","Utf8","Utf16LittleEndian","Utf16BigEndian","Utf32LittleEndian","Utf32BigEndian","Gb18030","Windows1252","LegacySevenBit"];
pub(super) const LINE_ENDINGS:[&str;4]=["All","WindowsOnly","WindowsAndLf","WindowsAndCr"];
const DOCUMENT_MODES: [&str; 3] = ["ExtractedText", "RawTextParts", "Deep"];
const DISABLED_READERS_LIMIT: usize = 2048;
const DATE_KINDS:[&str;3]=["Modified","Created","Accessed"];

pub(super) fn limit_disabled_readers(text: &str) -> &str {
    if text.len() <= DISABLED_READERS_LIMIT { return text; }
    let mut units = 0;
    for (offset, character) in text.char_indices() {
        units += character.len_utf16();
        if units > DISABLED_READERS_LIMIT { return &text[..offset]; }
    }
    text
}

fn reader_index(value: &Value, choices: &[&str], invalid: &str) -> Result<i32> {
    if value.is_null() { return Ok(0); }
    value.as_str().and_then(|value| choices.iter().position(|choice| *choice == value))
        .map(|index| index as i32).ok_or_else(|| invalid.to_owned().into())
}

fn disabled_readers(text: &str) -> Result<BTreeSet<String>> {
    require(limit_disabled_readers(text) == text, "停用文档转换的类型过长。")?;
    let tokens = text.split([';', ',', ' ', '\t', '\r', '\n']).filter(|token| !token.is_empty());
    require(tokens.clone().count() <= 64, "停用文档转换的类型最多64种。")?;
    tokens.map(|token| {
        let valid = token.strip_prefix('.').is_some_and(|suffix| (1..=16).contains(&suffix.len())
            && suffix.bytes().all(|byte| byte.is_ascii_alphanumeric()));
        require(valid, "停用类型请使用 .pdf 这样的后缀，不接受路径或通配符。")?;
        Ok(token.to_ascii_lowercase())
    }).collect()
}

fn restored_disabled_readers(value: &Value) -> Result<String> {
    if value.is_null() { return Ok(String::new()); }
    require(value["disabledExtensions"].is_array(), "记录中的停用文档转换条件无效")?;
    Ok(condition_list(&value["disabledExtensions"])?.join(";"))
}

fn reader_overrides(draft: &Draft) -> Result<Map<String, Value>> {
    let document_mode = DOCUMENT_MODES.get(draft.compressed_document_mode as usize)
        .ok_or("压缩文档读取方式无效。")?;
    let mut options = Map::new();
    if draft.compressed_document_mode != 0 {
        options.insert("compressedDocumentMode".into(), json!(document_mode));
    }
    let disabled = disabled_readers(&draft.disabled_document_readers)?;
    if !disabled.is_empty() {
        options.insert("documentReaders".into(), json!({"disabledExtensions": disabled}));
    }
    for (key, saved) in [("filterReaders", &draft.filter_readers), ("converterReaders", &draft.converter_readers)] {
        if !saved.is_empty() {
            let value: Value = serde_json::from_str(saved)?;
            require(value.is_object(), "记录中的读取方式选择无效")?;
            options.insert(key.into(), value);
        }
    }
    Ok(options)
}

pub(super) fn require_readers_available(request: &Value) -> Result<()> {
    // The Host keeps the same execution gates. Reject here before the current results leave the screen.
    require(request["compressedDocumentMode"] != "Deep", "此压缩文档读取方式尚不能用于查找；当前只保留载入的条件。")?;
    require(request["filterReaders"].is_null(), "IFilter 执行尚未开放，请在读取方式中清除此项。")?;
    require(request["converterReaders"].is_null(), "外部转换器执行尚未开放，请在读取方式中清除此项。")
}
fn local_boundary<Z:TimeZone>(day:NaiveDate,end:bool,zone:&Z)->Result<DateTime<FixedOffset>>{
    let local=if end{day.and_hms_nano_opt(23,59,59,999999900)}else{day.and_hms_opt(0,0,0)}
        .ok_or("日期无效")?;
    local_boundary_at(local,end,zone)
}
pub(super) fn local_boundary_at<Z:TimeZone>(mut local:NaiveDateTime,end:bool,zone:&Z)->Result<DateTime<FixedOffset>>{
    require((1..=9999).contains(&local.year()),"日期超出后台范围")?;
    let offset_at=|time:&NaiveDateTime|{
        let valid=|offset:Z::Offset|{
            let fixed=offset.fix();
            let utc=*time-TimeDelta::seconds(fixed.local_minus_utc().into());
            (zone.offset_from_utc_datetime(&utc).fix()==fixed).then_some(fixed)
        };
        // Chrono's Windows mapping can include phantom offsets at the exact transition.
        match zone.offset_from_local_datetime(time){
            chrono::LocalResult::Single(offset)=>valid(offset),
            chrono::LocalResult::Ambiguous(early,late)=>{
                let (first,second)=if end{(late,early)}else{(early,late)};
                valid(first).or_else(||valid(second))
            },
            chrono::LocalResult::None=>None,
        }
    };
    if offset_at(&local).is_none(){
        // Match the WPF calendar's inward search at a skipped day boundary.
        let step=TimeDelta::minutes(if end{-1}else{1});
        let mut valid=(1..=1441).map(|minute|local+step*minute)
            .find(|time|offset_at(time).is_some()).ok_or("所选日期在当前时区不可用")?;
        while let Some(ticks)=valid.signed_duration_since(local).num_nanoseconds().map(|n|n/100).filter(|n|n.abs()>1){
            let middle=local+TimeDelta::nanoseconds((ticks/2)*100);
            if offset_at(&middle).is_some(){valid=middle;}else{local=middle;}
        }
        local=valid;
    }
    let offset=offset_at(&local).ok_or("所选日期在当前时区不可用")?;
    let seconds=offset.local_minus_utc();
    require(seconds.abs()<=14*3600&&seconds%60==0,"本地时区偏移超出后台范围")?;
    let minimum=NaiveDate::from_ymd_opt(1,1,1).unwrap().and_hms_opt(0,0,0).unwrap();
    let maximum=NaiveDate::from_ymd_opt(9999,12,31).unwrap().and_hms_nano_opt(23,59,59,999999900).unwrap();
    let utc=(local-TimeDelta::seconds(seconds.into())).clamp(minimum,maximum);
    require((minimum..=maximum).contains(&(utc+TimeDelta::seconds(seconds.into()))),"日期超出后台范围")?;
    Ok(DateTime::from_naive_utc_and_offset(utc,offset))
}
fn date(text:&str,end:bool,zone:&impl TimeZone)->Result<Option<DateTime<FixedOffset>>>{
    let text=text.trim();if text.is_empty(){return Ok(None);}
    require(text.len()<=64,"日期输入过长")?;
    let instant=if let Ok(day)=NaiveDate::parse_from_str(text,"%Y-%m-%d"){
        require(text.len()==10&&text.as_bytes()[4]==b'-'&&text.as_bytes()[7]==b'-',"请输入 YYYY-MM-DD")?;
        local_boundary(day,end,zone)?
    }else{DateTime::parse_from_rfc3339(text).map_err(|_|"日期须为 YYYY-MM-DD（Windows 本地日期）或带时区的 ISO 8601 时间")?};
    require((1..=9999).contains(&instant.year())&&(1..=9999).contains(&instant.naive_utc().year())&&
        instant.offset().local_minus_utc().abs()<=14*3600&&instant.timestamp_subsec_nanos()<1_000_000_000&&
        instant.timestamp_subsec_nanos()%100==0,"日期超出后台精度或范围")?;
    Ok(Some(instant))
}
pub(super) fn folder_lines(text: &str) -> impl Iterator<Item = &str> {
    text.split(['\r', '\n']).filter(|line| !line.is_empty())
}

fn folder_parts(text:&str, plain: bool)->Result<Vec<String>>{
    require(text.len()<=32768,"目录文字条件过长")?;
    let mut seen=BTreeSet::new();let mut parts=Vec::new();
    for line in folder_lines(text) {
        require(line.encode_utf16().count()<=1024&&!line.chars().any(char::is_control),"目录文字条件无效")?;
        let normalized = if plain { line.replace('/', "\\") } else { line.to_owned() };
        if seen.insert(normalized.clone()){parts.push(normalized);}
        require(parts.len()<=32,"目录文字最多32项")?;
    }
    Ok(parts)
}
fn condition_list(value: &Value) -> Result<Vec<String>> {
    if value.is_null() { return Ok(Vec::new()); }
    value.as_array().ok_or("条件列表无效")?.iter()
        .map(|value| value.as_str().map(str::to_owned).ok_or_else(|| "条件文字无效".into())).collect()
}

pub(super) fn folder_draft(value: &Value) -> Result<FolderDraft> {
    let mode = match value["mode"].as_str().unwrap_or_default() {
        "" | "PlainText" => 0,
        "RegularExpression" => 1,
        "Boolean" => 2,
        _ => return Err("目录匹配方式无效".into()),
    };
    Ok(FolderDraft { include: condition_list(&value["included"])?.join("\n"),
        exclude: condition_list(&value["excluded"])?.join("\n"), match_case: value["matchCase"] == true, mode })
}

pub(super) fn additional_folder_drafts(value: &Value) -> Result<Vec<FolderDraft>> {
    value["required"].as_array().map(|items| items.iter().map(folder_draft).collect()).transpose()
        .map(Option::unwrap_or_default)
}

fn folder_filter(draft: &Draft) -> Result<Option<Value>> {
    require(draft.folder_groups.len() <= MAX_ADDITIONAL_FOLDER_GROUPS, "目录条件最多33组")?;
    let primary = (draft.folder_include.as_str(), draft.folder_exclude.as_str(), draft.folder_case, draft.folder_mode);
    let additional = draft.folder_groups.iter().map(|group| (group.include.as_str(), group.exclude.as_str(), group.match_case, group.mode));
    let mut leaves = Vec::new();
    let (mut total_fragments, mut total_chars) = (0, 0);
    for (include, exclude, match_case, mode) in std::iter::once(primary).chain(additional) {
        let mode_name = match mode {
            0 => "PlainText",
            1 => "RegularExpression",
            2 => "Boolean",
            _ => return Err("目录匹配方式无效".into()),
        };
        let included = folder_parts(include, mode == 0)?;
        let excluded = folder_parts(exclude, mode == 0)?;
        let fragments = included.len() + excluded.len();
        if fragments == 0 { continue; }
        let chars = included.iter().chain(&excluded).map(|text| text.encode_utf16().count()).sum::<usize>();
        require(fragments <= 32 && chars <= 8192, "每组目录条件最多32项、8192字符")?;
        let leaf = json!({"included":included,"excluded":excluded,"matchCase":match_case,"mode":mode_name});
        if leaves.contains(&leaf) { continue; }
        total_fragments += fragments;
        total_chars += chars;
        require(total_fragments <= 128 && total_chars <= 32768, "目录条件合计最多128项、32768字符")?;
        leaves.push(leaf);
    }
    let mut leaves = leaves.into_iter();
    Ok(leaves.next().map(|mut first| {
        let required = leaves.collect::<Vec<_>>();
        if !required.is_empty() { first["required"] = json!(required); }
        first
    }))
}
fn calendar(mode:i32,recent:Option<u32>,today:NaiveDate,zone:&impl TimeZone)->Result<(DateTime<FixedOffset>,DateTime<FixedOffset>)>{
    let (first,last)=if mode==5 {
        (today.checked_sub_days(Days::new(recent.ok_or("缺少最近天数")? as u64-1)).ok_or("日期越界")?,today)
    } else {
        file_dates::period_days(mode,today)?
    };
    let start=local_boundary(first,false,zone)?;
    let end=local_boundary(last,true,zone)?;
    require(start.date_naive()==first&&end.date_naive()==last,"无法确定这个日期范围，请改用指定日期")?;
    Ok((start,end))
}
impl Draft {
    pub(super) fn with_location_filters(mut self, excluded: &[String], filter: &Value) -> Result<Self> {
        self.excluded_locations = super::search_scope::append_locations(&self.excluded_locations, excluded)?;
        if !filter.is_null() {
            let folders = folder_filter(&self)?;
            let primary = folder_draft(folders.as_ref().unwrap_or(filter))?;
            let mut groups = folders.as_ref().map(additional_folder_drafts).transpose()?.unwrap_or_default();
            for group in std::iter::once(folder_draft(filter)?).chain(additional_folder_drafts(filter)?) {
                if group != primary && !groups.contains(&group) { groups.push(group); }
            }
            self.folder_include = primary.include;
            self.folder_exclude = primary.exclude;
            self.folder_case = primary.match_case;
            self.folder_mode = primary.mode;
            self.folder_groups = groups;
            folder_filter(&self)?;
        }
        Ok(self)
    }
}

impl Conditions{
    pub(super) fn from_request(request: &Value) -> Result<(Self, Body, bool)> {
        fn text(value: &Value) -> String { value.as_str().unwrap_or_default().to_owned() }
        fn index(value: &Value, choices: &[&str]) -> i32 {
            value.as_str().and_then(|value| choices.iter().position(|name| *name == value)).unwrap_or_default() as i32
        }
        let content = &request["content"];
        let input = Body::read(content)?;
        let case = request["contentMatchCase"].as_bool().unwrap_or(request["matchCase"] == true);
        let date_kind = index(&request["dateKind"], &DATE_KINDS);
        let (after, before) = if date_kind == 0 { ("modifiedAfter", "modifiedBefore") } else { ("dateAfter", "dateBefore") };
        let custom_date_range: Option<CustomDateRange> = serde_json::from_value(request["customDateRange"].clone())?;
        let date_mode = if custom_date_range.is_some() { CUSTOM_MODE } else if request["recentDays"].is_u64() { 5 } else {
            index(&request["datePeriod"], &["", "Today", "ThisWeek", "ThisMonth", "ThisYear"])
        };
        let required = attribute_mask(&request["requiredAttributes"])?;
        let excluded = attribute_mask(&request["excludedAttributes"])?;
        require(required & excluded == 0, "记录中的文件属性条件互相冲突，可在审阅页查看冻结条件")?;
        let restore = |flags: [(&str, u32); 4]| flags.map(|(_, bit)| {
            if required & bit != 0 { 1 } else if excluded & bit != 0 { 2 } else { 0 }
        });
        let filter = &request["folderFilter"];
        let main = folder_draft(filter)?;
        let groups = additional_folder_drafts(filter)?;
        let size_text = |value: &Value| value.as_i64().map(|value| value.to_string()).unwrap_or_default();
        let extensions = condition_list(&request["extensions"])?.into_iter().map(|value| if value.is_empty() { ".".into() } else { value }).collect::<Vec<_>>().join("\n");
        let draft = Draft {
            content: !content.is_null(), all: content["requireAll"] == true, whole: content["wholeWords"] == true,
            name: text(&request["nameContains"]), full_path: request["nameScope"] == "FullPath", name_case: request["matchCase"] == true,
            name_condition: (!request["nameCondition"].is_null()).then(|| request["nameCondition"].clone()),
            extensions, minimum: size_text(&request["minimumBytes"]), maximum: size_text(&request["maximumBytes"]),
            target: index(&request["target"], &["Files", "Folders", "FilesAndFolders"]),
            attributes: restore(DOS_ATTRIBUTES), filesystem_attributes: restore(FILESYSTEM_ATTRIBUTES),
            archives: request["searchArchives"] == true, mail: request["searchMailAttachments"] == true, date_kind,
            execution: super::scan_execution::Settings::from_request(request)?,
            date_after: if date_mode == 0 { text(&request[after]) } else { String::new() },
            date_before: if date_mode == 0 { text(&request[before]) } else { String::new() },
            custom_date_range, attribute_text: None, date_mode, recent_days: size_text(&request["recentDays"]),
            encoding: reader_index(&request["textEncoding"], &ENCODINGS, "记录中的文字编码无效")?,
            line_endings: reader_index(&request["textLineEndings"], &LINE_ENDINGS, "记录中的文字换行方式无效")?,
            unknown_text: request["readUnknownAsText"] == true, expand_tar: request["expandCompoundTar"] == true,
            compressed_document_mode: reader_index(&request["compressedDocumentMode"], &DOCUMENT_MODES, "记录中的压缩文档读取方式无效")?,
            disabled_document_readers: restored_disabled_readers(&request["documentReaders"])?,
            filter_readers: request.get("filterReaders").filter(|value| !value.is_null()).map(Value::to_string).unwrap_or_default(),
            converter_readers: request.get("converterReaders").filter(|value| !value.is_null()).map(Value::to_string).unwrap_or_default(),
            excluded_locations: String::new(),
            folder_include: main.include, folder_exclude: main.exclude, folder_case: main.match_case, folder_mode: main.mode, folder_groups: groups,
        };
        Ok((Self::parse(draft)?.with_body_scope(BodyScope::read(content)?), input, case))
    }

    pub fn parse_form(mut draft: Draft) -> Result<Self> {
        draft.extensions = draft.extensions.replace([' ', '\t'], ",");
        if let Some(input) = draft.attribute_text.take() {
            draft.minimum = file_attribute_input::size_bytes(&input.minimum, &draft.minimum)?;
            draft.maximum = file_attribute_input::size_bytes(&input.maximum, &draft.maximum)?;
            if draft.date_mode == 0 {
                let label = ["修改日期", "创建日期", "访问日期"].get(draft.date_kind as usize).ok_or("请选择日期条件。")?;
                let invalid = |_| format!("请填写有效的{label}。");
                draft.date_after = file_attribute_input::date_text(&input.after, &draft.date_after).map_err(invalid)?;
                draft.date_before = file_attribute_input::date_text(&input.before, &draft.date_before).map_err(invalid)?;
            } else {
                draft.date_after.clear();
                draft.date_before.clear();
            }
            if draft.date_mode != 5 { draft.recent_days.clear(); }
            if draft.date_mode != CUSTOM_MODE { draft.custom_date_range = None; }
        }
        Self::parse(draft)
    }

    pub fn parse(draft:Draft)->Result<Self>{
        Self::parse_in(draft,&Local)
    }
    fn parse_in(draft:Draft,zone:&impl TimeZone)->Result<Self>{
        require(matches!(draft.target,0..=2) && (draft.name_condition.is_some() || valid_name(&draft.name)), "名称或查找对象无效")?;
        if let Some(condition) = &draft.name_condition { super::temporary_name::validate(condition)?; }
        draft.execution.validate()?;
        let extensions=extensions(&draft.extensions,128)?;
        let minimum=bound(&draft.minimum)?;let maximum=bound(&draft.maximum)?;
        require((0..3).contains(&draft.date_kind)&&(0..9).contains(&draft.encoding)&&(0..4).contains(&draft.line_endings),"日期或文本读取选项无效")?;
        let after=date(&draft.date_after,false,zone)?;let before=date(&draft.date_before,true,zone)?;
        require((0..=CUSTOM_MODE).contains(&draft.date_mode)&& (draft.date_mode==0||after.is_none()&&before.is_none()),"固定日期和相对日期不能同时使用")?;
        if draft.date_mode == CUSTOM_MODE {
            draft.custom_date_range.as_ref().ok_or("请先设置起始或截止时点。")?.validate()?;
        } else {
            require(draft.custom_date_range.is_none(), "自定义时点仅用于自定义日期范围")?;
        }
        let recent=if draft.date_mode==5{
            let text=draft.recent_days.trim();
            let invalid = "最近天数请填写1至36500之间的整数。";
            require(text.len()<=5&&text.bytes().all(|b|b.is_ascii_digit()),invalid)?;
            let n=text.parse::<u32>().map_err(|_|invalid)?;require((1..=36500).contains(&n),invalid)?;Some(n)
        }else{require(draft.recent_days.trim().is_empty(),"最近天数仅用于最近N日")?;None};
        let folders = folder_filter(&draft)?;
        super::search_scope::validate_location_text(&draft.excluded_locations)?;
        require(!draft.expand_tar||draft.archives,"复合压缩包展开须先启用压缩包查找")?;
        require(!matches!((after,before),(Some(a),Some(b)) if a>b),"日期起始不能晚于截止。")?;
        require(!matches!((minimum,maximum),(Some(a),Some(b)) if a>b),"最小文件大小不能超过最大值")?;
        let mut required=0;let mut excluded=0;
        let values = draft.attributes.iter().chain(&draft.filesystem_attributes);
        for (value, (_, flag)) in values.zip(DOS_ATTRIBUTES.into_iter().chain(FILESYSTEM_ATTRIBUTES)) {
            match value{0=>{},1=>required|=flag,2=>excluded|=flag,_=>return Err("文件属性条件无效".into())}
        }
        if draft.target == 1 {
            require(!draft.content && extensions.is_empty() && minimum.is_none() && maximum.is_none(),
                "仅查文件夹时，不能同时使用内容、大小或文件后缀条件。请清除这些条件，或改为查找文件。")?;
        }
        let reader_overrides = reader_overrides(&draft)?;
        Ok(Self{draft,extensions,minimum,maximum,required,excluded,recent,folders,reader_overrides,body_scope:BodyScope::default()})
    }

    pub fn with_temporary_body(mut self, content: bool, all: bool, whole: bool) -> Self {
        self.draft.content = content;
        self.draft.all = all;
        self.draft.whole = whole;
        self
    }

    pub fn with_body_scope(mut self, scope: BodyScope) -> Self {
        self.body_scope = scope;
        self
    }
    pub fn validate_folder_expressions(&self, mut call: impl FnMut(&str, Value) -> Result<Value>) -> Result<()> {
        if let Some(filter) = &self.folders {
            // Use the same .NET regex and Boolean syntax validation as a real request.
            if filter["mode"] != "PlainText" || filter["required"].as_array().is_some_and(|groups| groups.iter().any(|group| group["mode"] != "PlainText")) {
                call("encodeScanConditions", json!({"roots":[],"folderFilter":filter}))?;
            }
        }
        Ok(())
    }
    pub fn reader_settings(&self)->Value{
        json!({"textEncoding":(ENCODINGS[self.draft.encoding as usize]),
            "textLineEndings":(LINE_ENDINGS[self.draft.line_endings as usize]),"readUnknownAsText":self.draft.unknown_text})
    }
    fn base_at(&self,scope:&Confirmed,now:DateTime<Utc>,zone:&impl TimeZone)->Result<Value>{
        let d=&self.draft;
        let mut request=json!({"roots":scope.roots,"excludedRoots":scope.excluded,"includeSubfolders":scope.recursive,
            "target":match d.target{0=>"Files",1=>"Folders",_=>"FilesAndFolders"},
            "nameContains":if d.name.is_empty() || d.name_condition.is_some(){None}else{Some(&d.name)},
            "nameScope":if d.full_path{"FullPath"}else{"Name"},"matchCase":d.name_case,
            "extensions":self.extensions,"minimumBytes":self.minimum,"maximumBytes":self.maximum,
            "requiredAttributes":self.required,"excludedAttributes":self.excluded,
            "searchArchives":d.archives,"searchMailAttachments":d.mail});
        d.execution.apply(&mut request);
        if let Some(condition) = &d.name_condition { request["nameCondition"] = condition.clone(); }
        let (after,before)=if let Some(range) = &d.custom_date_range {
            range.resolve(now,zone)?
        }else if d.date_mode==0{(date(&d.date_after,false,zone)?,date(&d.date_before,true,zone)?)}else{
            let today=now.with_timezone(zone).date_naive();
            let (a,b)=calendar(d.date_mode,self.recent,today,zone)?;(Some(a),Some(b))
        };
        require(!matches!((after,before),(Some(a),Some(b)) if a>b),"日期起始不能晚于截止。")?;
        if d.date_kind != 0 || after.is_some() || before.is_some() {
            request["dateKind"] = json!(DATE_KINDS[d.date_kind as usize]);
        }
        if after.is_some()||before.is_some(){
            let (a,b)=if d.date_kind==0{("modifiedAfter","modifiedBefore")}else{("dateAfter","dateBefore")};
            if let Some(range) = &d.custom_date_range {
                request[a]=json!(after.map(file_dates::wire_time));
                request[b]=json!(before.map(file_dates::wire_time));
                request["customDateRange"]=json!(range);
            } else {
                request[a]=json!(after.map(|v|v.to_rfc3339_opts(SecondsFormat::Nanos,true)));
                request[b]=json!(before.map(|v|v.to_rfc3339_opts(SecondsFormat::Nanos,true)));
                if d.date_mode == 5 {
                    request["recentDays"] = json!(self.recent);
                } else if d.date_mode != 0 {
                    request["datePeriod"] = json!(["", "Today", "ThisWeek", "ThisMonth", "ThisYear"][d.date_mode as usize]);
                }
            }
        }
        if let Some(folders)=&self.folders{request["folderFilter"]=folders.clone();}
        if d.expand_tar{request["expandCompoundTar"]=json!(true);}
        if d.encoding!=0{request["textEncoding"]=json!(ENCODINGS[d.encoding as usize]);}
        if d.line_endings!=0{request["textLineEndings"]=json!(LINE_ENDINGS[d.line_endings as usize]);}
        if d.unknown_text{request["readUnknownAsText"]=json!(true);}
        for (key, value) in &self.reader_overrides { request[key] = value.clone(); }
        Ok(request)
    }
    fn base(&self,scope:&Confirmed)->Result<Value>{
        self.base_at(scope,std::time::SystemTime::now().into(),&Local)
    }
    pub(super) fn location_request(&self, scope: &Confirmed) -> Value {
        let mut request = json!({"roots": scope.roots, "excludedRoots": scope.excluded, "includeSubfolders": scope.recursive});
        if let Some(folders) = &self.folders { request["folderFilter"] = folders.clone(); }
        request
    }
    pub fn ordinary(&self,scope:&Confirmed,words:&[String],case:bool,preview:bool)->Result<Value>{
        self.ordinary_with(scope, case, preview, || word_condition(words, self.draft.all, self.draft.whole, preview))
    }
    pub fn ordinary_body(&self, scope: &Confirmed, body: &Body, case: bool, preview: bool) -> Result<Value> {
        self.ordinary_with(scope, case && !body.is_file_hash(), preview, || body.condition(self.draft.all, self.draft.whole, preview))
    }
    fn ordinary_with(&self, scope: &Confirmed, case: bool, preview: bool, condition: impl FnOnce() -> Result<Value>) -> Result<Value> {
        if preview{
            require(self.draft.content&&self.draft.target==0&&!self.draft.archives&&!self.draft.mail&&!self.body_scope.active()
                && self.reader_overrides.is_empty(),
                "当前条件不支持输入预查，请使用正式查找")?;
        }
        let mut request=self.base(scope)?;
        if self.draft.content{
            require(self.draft.target != 1, "仅查文件夹时不能使用临时正文")?;
            let content = condition()?;
            request["content"] = self.body_scope.apply(content)?;
            // Name filtering and temporary content have separate case choices.
            request["contentMatchCase"]=json!(case);
        }
        if preview{
            request["processingStrategy"]=json!("Immediate");
            request.as_object_mut().expect("request object").remove("deferMatchCounts");
            require(serde_json::to_vec(&request)?.len()<240*1024,"预查条件过多，请使用正式查找")?;
        }
        Ok(request)
    }
    pub fn saved(&self,scope:&Confirmed,rule:Value)->Result<Value>{
        self.combined_body(scope,vec![rule],None,0)
    }

    pub fn selected_body(
        &self, scope: &Confirmed, rules: Vec<Value>, body: &Body, case: bool,
        multiple: bool, relation: i32,
    ) -> Result<Value> {
        let groups = rules.len() + usize::from(self.draft.content);
        require(groups <= 64, "最多同时使用64组条件。")?;
        require(!multiple || groups > 0, "请选择要使用的规则集。")?;
        let require_body = multiple && relation == 2;
        require(!require_body || (self.draft.content && !rules.is_empty() && !body.is_file_hash()),
            "请选择本次查找的内容和至少一个规则集，或更换多组条件关系。")?;
        if rules.is_empty() {
            return self.ordinary_body(scope, body, case, false);
        }
        let relation = if require_body { 2 } else { i32::from(multiple && groups > 1 && relation == 1) };
        self.combined_body(scope, rules, self.draft.content.then_some((body, case)), relation)
    }
    pub fn combined_body(&self,scope:&Confirmed,rules:Vec<Value>,content:Option<(&Body,bool)>,relation:i32)->Result<Value>{
        require((0..=2).contains(&relation)&&!rules.is_empty()&&rules.len()+usize::from(content.is_some())<=64,"联合条件数量或关系无效")?;
        require(relation!=2||content.is_some_and(|(body,_)|!body.is_file_hash()),"正文且任一规则需要临时正文")?;
        require(self.draft.target != 1 || (content.is_none() && rules.iter().all(|r|r["nameOnly"]==true)),
            "仅查文件夹时只能使用名称规则。请选择文件或名称规则。")?;
        let mut ids=BTreeSet::new();
        for rule in &rules{
            // saved() also accepts the legacy synthetic nameOnly fixtures.
            if let Some(id)=rule["id"].as_str(){require(!id.is_empty()&&ids.insert(id),"所选规则身份重复")?;}
        }
        let mut request=if let Some((body,case))=content{
            require(self.draft.content,"请先在查找条件中启用临时正文")?;
            self.ordinary_body(scope,body,case,false)?
        }else{self.base(scope)?};
        request["selectedRules"]=json!(rules);
        request["ruleRelation"]=json!(if relation==1{"All"}else{"Any"});
        if relation==2{request["requireContentAndAnyRule"]=json!(true);}
        require(serde_json::to_vec(&request)?.len()<240*1024,"联合条件超过后台请求容量")?;
        Ok(request)
    }
}

#[cfg(test)]mod tests{
    use super::*;
    #[test]
    fn custom_date_request_restores_the_formula_and_existing_byte_values() {
        let zone = FixedOffset::east_opt(8 * 3600).unwrap();
        let now = Utc.with_ymd_and_hms(2026, 12, 4, 3, 0, 0).unwrap();
        let range = serde_json::from_value(json!({
            "from": {"fixed":null,"relative":{"date":"Today","dateOffset":-1,"dateUnit":"Days",
                "time":"DayStart","timeOffset":0,"timeUnit":"Hours"}},
            "through":{"fixed":"2026-12-03T23:59:59.9999999+08:00","relative":null}
        })).unwrap();
        let conditions = Conditions::parse_form(Draft {
            content: false, date_kind: 1, date_mode: CUSTOM_MODE, custom_date_range: Some(range),
            attribute_text: Some(AttributeText { minimum: "0".into(), maximum: "1".into(),
                after: "unsaved inactive date".into(), before: String::new() }),
            recent_days: "7".into(), ..Draft::default()
        }).unwrap();
        let scope = Confirmed { roots: vec![r"C:\QA".into()], excluded: vec![], recursive: true };
        let request = conditions.base_at(&scope, now, &zone).unwrap();
        assert_eq!(request["minimumBytes"], 0);
        assert_eq!(request["maximumBytes"], 1_048_576);
        assert_eq!(request["dateKind"], "Created");
        assert_eq!(request["dateAfter"], "2026-12-03T00:00:00.0000000+08:00");
        assert_eq!(request["dateBefore"], "2026-12-03T23:59:59.9999999+08:00");
        assert!(request["modifiedAfter"].is_null() && conditions.draft.attribute_text.is_none());
        let (reopened, _, _) = Conditions::from_request(&request).unwrap();
        assert_eq!(reopened.draft, conditions.draft);
        let reopened_request = reopened.base_at(&scope, now, &zone).unwrap();
        assert_eq!(reopened_request, request);
    }
    fn terms(text: &str) -> Vec<String> { pending_words(text).map(str::to_owned).collect() }
    #[test]
    fn temporary_scope_keeps_inactive_paths_out_of_frozen_requests() {
        let ordinary = Body::Words(terms("alpha\nbeta"));
        let conditions = Conditions::default().with_temporary_body(true, true, false);
        let paths = BodyScope { file_name: true, folder: true, ..BodyScope::default() };
        let request = conditions.clone().with_body_scope(paths.clone()).ordinary_body(&scope(), &ordinary, false, false).unwrap();
        assert_eq!(request["content"]["includeFileName"], true);
        assert_eq!(request["content"]["includeFolderPath"], true);
        assert!(conditions.clone().with_body_scope(paths.clone()).ordinary_body(&scope(), &ordinary, false, true).is_err());

        let limited = BodyScope { limit_lines: true, per_line: true, first: " 2 ".into(), last: String::new(), ..paths };
        let request = conditions.clone().with_body_scope(limited.clone()).ordinary_body(&scope(), &ordinary, false, false).unwrap();
        assert_eq!(request["content"]["bodyLines"], json!({"first":2,"last":null}));
        assert_eq!(request["content"]["bodyLineByLine"], true);
        assert!(request["content"].get("includeFileName").is_none() && request["content"].get("includeFolderPath").is_none());
        let (recovered, body, case) = Conditions::from_request(&request).unwrap();
        assert_eq!(recovered.ordinary_body(&scope(), &body, case, false).unwrap(), request);

        let invalid = BodyScope { first: "5".into(), last: "2".into(), ..limited };
        assert!(conditions.with_body_scope(invalid.clone()).ordinary_body(&scope(), &ordinary, false, false).is_err());
        let hash = json!({"type":"FileHash","fileHash":{"source":"Values"}});
        assert_eq!(invalid.apply(hash.clone()).unwrap(), hash);
        let near = json!({"type":"Near","words":["alpha","beta"],"maximumGap":1});
        let paths_only = BodyScope { file_name:true, folder:true, ..BodyScope::default() };
        assert_eq!(paths_only.apply(near.clone()).unwrap(), near);
    }
    #[test]
    fn inline_name_keeps_literal_spaces_and_leaves_confirmed_conditions_unchanged() {
        let saved = Conditions::parse(Draft { extensions: "txt".into(), name_case: true, ..Draft::default() }).unwrap();
        let edited = Conditions::parse(Draft { name: " 合同 ".into(), full_path: true, ..saved.draft.clone() }).unwrap();
        assert_eq!(edited.draft.name, " 合同 ");
        assert!(edited.draft.full_path && edited.draft.name_case);
        assert_eq!(edited.extensions, saved.extensions);
        assert!(saved.draft.name.is_empty() && !saved.draft.full_path);
        assert!(Conditions::parse(Draft { name: "𠮷".repeat(513), ..saved.draft.clone() }).is_err());
        assert!(Conditions::parse(Draft { name: "one\0two".into(), ..saved.draft }).is_err());
    }

    #[test]
    fn advanced_name_uses_the_existing_request_field_and_restores_from_frozen_conditions() {
        let condition = json!({
            "type": "All", "text": "", "parts": [], "children": [
                {"type":"StartsWith","text":"合同","parts":[],"children":[]},
                {"type":"EndsWith","text":".txt","parts":[],"children":[]}
            ],
        });
        let saved = Conditions::parse(Draft { content: false, ..Draft::default() }).unwrap();
        let scope = Confirmed { roots: vec![r"C:\fixtures".into()], excluded: vec![], recursive: true };
        let edited = Conditions::parse(Draft {
            name: "原临时文字".into(), full_path: true, name_condition: Some(condition.clone()), ..saved.draft.clone()
        }).unwrap();
        let request = edited.ordinary(&scope, &[], false, false).unwrap();
        assert!(request["nameContains"].is_null());
        assert_eq!(request["nameCondition"], condition);
        let (restored, _, _) = Conditions::from_request(&request).unwrap();
        assert_eq!(restored.draft.name_condition.as_ref(), Some(&condition));
        assert!(restored.draft.full_path);
        assert_eq!(restored.ordinary(&scope, &[], false, false).unwrap()["nameCondition"], condition);
        assert!(Conditions::parse(Draft {
            name_condition: Some(json!({"type":"Regex","text":"unsupported","parts":[],"children":[]})), ..saved.draft
        }).is_err());
    }

    #[test]
    fn folder_groups_use_flat_host_conjunction_and_preserve_expression_text() {
        let regular = FolderDraft { include: r"/reports\\dept-(01|02)$".into(), exclude: String::new(), match_case: true, mode: 1 };
        let boolean = FolderDraft { include: "\"active\" AND NOT \"archive/old\"".into(), exclude: String::new(), match_case: false, mode: 2 };
        let draft = Draft { folder_include: "one/two".into(), folder_exclude: "denied".into(),
            folder_groups: vec![regular.clone(), regular.clone(), boolean], ..Draft::default() };
        let restored: Draft = serde_json::from_value(serde_json::to_value(&draft).unwrap()).unwrap();
        assert_eq!(restored, draft);
        let c = Conditions::parse(restored).unwrap();
        let request = c.ordinary(&scope(), &["word".into()], false, false).unwrap();
        let filter = &request["folderFilter"];
        assert_eq!(filter["included"], json!([r"one\two"]));
        assert_eq!(filter["excluded"], json!(["denied"]));
        let required = filter["required"].as_array().unwrap();
        assert_eq!(required.len(), 2);
        assert_eq!(required[0], json!({"mode":"RegularExpression","included":[regular.include],"excluded":[],"matchCase":true}));
        assert_eq!(required[1]["included"][0], "\"active\" AND NOT \"archive/old\"");
        assert_eq!(required[1]["mode"], "Boolean");
        assert!(required.iter().all(|leaf| leaf.get("required").is_none()));
        let mut called = false;
        let error = c.validate_folder_expressions(|operation, probe| {
            called = true;
            assert_eq!(operation, "encodeScanConditions");
            assert_eq!(&probe["folderFilter"], filter);
            Err("Host expression validation error".into())
        }).unwrap_err();
        assert!(called);
        assert_eq!(error.to_string(), "Host expression validation error");
        assert!(Conditions::default().validate_folder_expressions(|_, _| panic!("no filter to validate")).is_ok());
        assert!(Conditions::parse(Draft { folder_mode: 3, ..Draft::default() }).is_err());
        assert!(Conditions::parse(Draft { folder_groups: vec![regular; MAX_ADDITIONAL_FOLDER_GROUPS + 1], ..Draft::default() }).is_err());
        let long_groups = (0..5).map(|group| FolderDraft {
            include: (0..32).map(|item| format!("{group}-{item}")).collect::<Vec<_>>().join("\n"),
            exclude: String::new(), match_case: false, mode: 0,
        }).collect();
        assert!(Conditions::parse(Draft { folder_groups: long_groups, ..Draft::default() }).is_err());
    }
    #[test]
    fn fixed_mixed_locations_keep_prior_filters_and_save_exclusions_losslessly() -> Result<()> {
        let prior = Draft { folder_exclude: "old".into(),
            excluded_locations: r"C:\qa\keep".into(), ..Draft::default() };
        let incoming = json!({"included":["report.*"],"mode":"RegularExpression"});
        let next = prior.clone().with_location_filters(&[r"c:\QA\Keep".into(), r"C:\qa\semi;colon".into()], &incoming)?;
        assert_eq!(next.excluded_locations, "C:\\qa\\keep\nC:\\qa\\semi;colon");
        assert_eq!(next.folder_exclude, "old");
        assert_eq!(next.folder_groups.len(), 1);
        assert_eq!(next.folder_groups[0].include, "report.*");
        assert_eq!(next.clone().with_location_filters(&[], &incoming)?, next);
        let spelling = super::super::search_scope::location_spelling("", &next.excluded_locations)?;
        assert_eq!(spelling["literalExcluded"], json!([r"C:\qa\keep", r"C:\qa\semi;colon"]));
        assert_eq!(prior.excluded_locations, r"C:\qa\keep");
        Ok(())
    }
    fn scope()->Confirmed{Confirmed{roots:vec!["C:\\qa".into()],excluded:vec!["C:\\qa\\private".into()],recursive:false}}
    #[test]fn metadata_and_literal_semantics_are_explicit(){
        let form=Draft{all:true,whole:true,name:" 合同 ".into(),full_path:true,extensions:"TXT;*.pdf;txt;.".into(),
            minimum:"0".into(),maximum:"9223372036854775807".into(),attributes:[1,2,0,1],archives:true,mail:true,..Draft::default()};
        let options=Conditions::parse(form).unwrap();
        let request=options.ordinary(&scope(),&terms(" a \n \nb"),true,false).unwrap();
        assert_eq!(request["content"]["words"],json!([" a ","b"]));assert_eq!(request["content"]["requireAll"],true);
        assert_eq!(request["content"]["wholeWords"],true);assert_eq!(request["matchCase"],false);
        assert_eq!(request["contentMatchCase"],true);assert_eq!(request["nameContains"]," 合同 ");
        assert_eq!(request["nameScope"],"FullPath");assert_eq!(request["extensions"],json!([".txt",".pdf",""]));
        assert_eq!(request["minimumBytes"],0);assert_eq!(request["maximumBytes"],i64::MAX);
        assert_eq!(request["requiredAttributes"],33);assert_eq!(request["excludedAttributes"],2);
        assert_eq!(request["excludedRoots"],json!(["C:\\qa\\private"]));
        assert_eq!(request["searchArchives"],true);assert_eq!(request["searchMailAttachments"],true);
        assert!(options.ordinary(&scope(),&terms("a"),false,true).is_err());
        let rule=json!({"id":"rule","matchCase":true,"condition":{"type":"Words","words":["own"]}});
        let r=options.saved(&scope(),rule.clone()).unwrap();
        assert_eq!(r["selectedRules"][0],rule);assert!(r.get("content").is_none());
        assert!(r.get("contentMatchCase").is_none());
    }
    #[test]
    fn filesystem_attribute_conditions_survive_history_and_older_settings() {
        let mut request = json!({
            "requiredAttributes": "ReadOnly, Compressed, NotContentIndexed",
            "excludedAttributes": "Hidden, SparseFile, Encrypted",
        });
        let restore = |request| Conditions::from_request(request).unwrap().0;
        let options = restore(&request);
        assert_eq!(options.draft.attributes, [1, 2, 0, 0]);
        assert_eq!(options.draft.filesystem_attributes, [1, 2, 2, 1]);
        let generated = options.ordinary(&scope(), &[], false, false).unwrap();
        assert_eq!(generated["requiredAttributes"], 0x2801);
        assert_eq!(generated["excludedAttributes"], 0x4202);
        assert_eq!(restore(&generated), options);

        let settings = serde_json::to_value(&options.draft).unwrap();
        let rebuilt: Draft = serde_json::from_value(settings).unwrap();
        assert_eq!(Conditions::parse(rebuilt).unwrap(), options);
        let mut legacy = serde_json::to_value(Draft::default()).unwrap();
        assert!(legacy.get("filesystem_attributes").is_none());
        legacy["attributes"] = json!([2, 1, 0, 0]);
        let legacy: Draft = serde_json::from_value(legacy).unwrap();
        assert_eq!(legacy.attributes, [2, 1, 0, 0]);
        assert_eq!(legacy.filesystem_attributes, [0; 4]);

        for invalid in [json!("ReadOnly"), json!("Normal"), json!(128), json!(true)] {
            request["excludedAttributes"] = invalid;
            assert!(Conditions::from_request(&request).is_err());
        }
        let invalid = Draft { filesystem_attributes: [0, 0, 3, 0], ..Draft::default() };
        assert!(Conditions::parse(invalid).is_err());
    }
    #[test]fn invalid_or_conflicting_inputs_never_broaden_a_request(){
        for draft in [
            Draft{minimum:"2".into(),maximum:"1".into(),..Draft::default()},
            Draft{minimum:"-1".into(),..Draft::default()},
            Draft{maximum:"9223372036854775808".into(),..Draft::default()},
            Draft{extensions:"txt;*.?".into(),..Draft::default()},
            Draft{attributes:[3,0,0,0],..Draft::default()},
            Draft{target:1,..Draft::default()},
            Draft{target:1,content:false,extensions:"txt".into(),..Draft::default()}
        ]{assert!(Conditions::parse(draft).is_err());}
        let folders=Conditions::parse(Draft{target:1,content:false,..Draft::default()}).unwrap();
        let r=folders.ordinary(&scope(),&[],false,false).unwrap();
        assert_eq!(r["target"],"Folders");assert!(r.get("content").is_none());
        assert!(folders.saved(&scope(),json!({"nameOnly":false})).is_err());
        assert!(folders.saved(&scope(),json!({"nameOnly":true})).is_ok());
        assert!(folders.ordinary(&scope(),&[],false,true).is_err());
        let defaults=Conditions::default();
        assert_eq!(defaults.ordinary(&scope(),&terms(" "),true,false).unwrap()["content"]["words"],json!([" "]));
        assert!(defaults.ordinary(&scope(),&terms(""),true,false).is_err());
        assert_eq!(defaults.ordinary(&scope(),&terms("word"),true,true).unwrap()["processingStrategy"],"Immediate");
    }
    #[test]
    fn mixed_targets_keep_file_filters_and_only_folder_targets_refuse_them() -> Result<()> {
        let draft = Draft { target: 2, extensions: "txt  PDF\t.".into(), ..Draft::default() };
        let conditions = Conditions::parse_form(draft)?;
        let request = conditions.ordinary(&scope(), &["needle".into()], false, false)?;
        assert_eq!(request["target"], "FilesAndFolders");
        assert_eq!(request["extensions"], json!([".txt", ".pdf", ""]));
        assert_eq!(request["content"]["words"], json!(["needle"]));
        assert!(conditions.saved(&scope(), json!({"nameOnly":false})).is_ok());
        let archives = Conditions::parse_form(Draft { target: 1, content: false, archives: true, ..Draft::default() })?;
        assert_eq!(archives.ordinary(&scope(), &[], false, false)?["searchArchives"], true);
        Ok(())
    }

    #[test] fn temporary_body_keeps_literal_terms_and_round_trips_near_bounds() {
        assert_eq!(terms(" two words \r\n \rsecond\n\t"), [" two words ", "second"]);
        let conditions = Conditions::default().with_temporary_body(true, false, true);
        let body = |gap: &str| Body::Near { words: ["first".into(), "second".into()], gap: gap.into(), separate: true };
        for (raw, expected) in [("0", 0), (" 32768 ", 32768)] {
            let request = conditions.ordinary_body(&scope(), &body(raw), false, false).unwrap();
            assert_eq!(request["content"], json!({"type":"Near", "words":["first","second"], "maximumGap":expected,
                "wholeWords":true, "separateNearTerms":true}));
            let (restored, body, case) = Conditions::from_request(&request).unwrap();
            assert_eq!(restored.ordinary_body(&scope(), &body, case, false).unwrap(), request);
        }
        for gap in ["", "-1", "+1", "32769"] { assert_eq!(body(gap).invalid_near_field().unwrap().0, 2); }
        assert!(conditions.ordinary_body(&scope(), &body("1"), false, true).is_err());
        let metadata = conditions.with_temporary_body(false, false, true);
        assert!(metadata.ordinary_body(&scope(), &body("bad"), false, false).unwrap()["content"].is_null());
    }
    #[test]fn dates_and_combined_rules_preserve_independent_semantics(){
        let c=Conditions::parse(Draft{date_kind:1,date_after:"2026-01-02T09:00:00+09:00".into(),date_before:"2026-01-02T23:59:59.9999999Z".into(),encoding:6,line_endings:2,unknown_text:true,..Default::default()}).unwrap();
        let rules=vec![json!({"id":"a","matchCase":true,"condition":{"type":"Words","words":["one"]}}),json!({"id":"b","nameOnly":true})];
        let r=c.combined_body(&scope(),rules.clone(),Some((&Body::Words(vec!["two".into()]),false)),2).unwrap();
        assert_eq!(r["dateKind"],"Created");assert_eq!(r["dateAfter"],"2026-01-02T09:00:00.000000000+09:00");
        assert_eq!(r["dateBefore"],"2026-01-02T23:59:59.999999900Z");
        assert!(r.get("modifiedAfter").is_none());assert_eq!(r["textEncoding"],"Gb18030");
        assert_eq!(r["textLineEndings"],"WindowsAndLf");assert_eq!(r["readUnknownAsText"],true);
        assert_eq!(r["selectedRules"],json!(rules));assert_eq!(r["contentMatchCase"],false);
        assert_eq!(r["ruleRelation"],"Any");assert_eq!(r["requireContentAndAnyRule"],true);
        assert_eq!(c.combined_body(&scope(),rules.clone(),None,1).unwrap()["ruleRelation"],"All");
        assert!(c.combined_body(&scope(),rules.clone(),None,2).is_err());
        assert!(c.combined_body(&scope(),vec![rules[0].clone(),rules[0].clone()],None,0).is_err());
        assert!(Conditions::parse(Draft{date_after:"2026-02-30".into(),..Default::default()}).is_err());
        assert!(Conditions::parse(Draft{date_after:"2026-01-03".into(),date_before:"2026-01-02".into(),..Default::default()}).is_err());
    }

    #[test]
    fn reader_choices_round_trip_without_converting_unavailable_modes() {
        let mut defaults = Conditions::default().base(&scope()).unwrap();
        assert!(defaults.get("compressedDocumentMode").is_none());
        defaults["requiredAttributes"] = json!("None");
        defaults["excludedAttributes"] = json!("None");
        let (restored, _, _) = Conditions::from_request(&defaults).unwrap();
        assert_eq!(restored.draft.attributes, [0; 4]);
        assert_eq!(restored.draft.filesystem_attributes, [0; 4]);
        let words = ["café".to_owned()];
        let settings = Conditions::parse(Draft {
            encoding: 7, line_endings: 1, unknown_text: true, compressed_document_mode: 1,
            disabled_document_readers: ".RTF; .pdf,.rtf".into(), ..Draft::default()
        }).unwrap();
        let mut request = settings.ordinary(&scope(), &words, false, false).unwrap();
        assert_eq!(request["documentReaders"]["disabledExtensions"], json!([".pdf", ".rtf"]));
        assert_eq!(request["compressedDocumentMode"], "RawTextParts");
        assert!(settings.ordinary(&scope(), &words, false, true).is_err());
        for (key, value) in [("filterReaders", json!({"format":1, "modules":[]})),
            ("converterReaders", json!({"format":1, "plans":[]})), ("compressedDocumentMode", json!("Deep"))] {
            let original = request[key].clone();
            request[key] = value;
            let (restored, body, case) = Conditions::from_request(&request).unwrap();
            assert_eq!(restored.ordinary_body(&scope(), &body, case, false).unwrap(), request);
            assert!(require_readers_available(&request).is_err());
            if original.is_null() { request.as_object_mut().unwrap().remove(key); }
            else { request[key] = original; }
        }
        assert!(require_readers_available(&request).is_ok());
        assert!(disabled_readers(".pdf; C:\\fixture.rtf").is_err());
        assert!(disabled_readers(&".pdf;".repeat(65)).is_err());
        let text = format!("{}🙂", "x".repeat(2047));
        assert_eq!(limit_disabled_readers(&text).len(), 2047);
        assert!(disabled_readers(&text).is_err());
    }
    #[test]fn relative_calendar_and_folder_filter_freeze_without_mutating_draft(){
        let east=FixedOffset::east_opt(8*3600).unwrap();
        let now=Utc.with_ymd_and_hms(2028,2,28,16,30,0).unwrap();
        for (mode,first,last) in [(1,"2028-02-29","2028-02-29"),(2,"2028-02-28","2028-03-05"),(3,"2028-02-01","2028-02-29"),(4,"2028-01-01","2028-12-31"),(5,"2028-02-27","2028-02-29")]{
            let c=Conditions::parse(Draft{date_mode:mode,recent_days:if mode==5{"3".into()}else{String::new()},date_kind:2,
                folder_include:"合同/采购\n合同/采购".into(),folder_exclude:"作废".into(),folder_case:true,archives:true,expand_tar:true,..Default::default()}).unwrap();
            let r=c.base_at(&scope(),now,&east).unwrap();
            assert_eq!(r["dateKind"],"Accessed");
            assert_eq!(r["dateAfter"],format!("{first}T00:00:00.000000000+08:00"));assert_eq!(r["dateBefore"],format!("{last}T23:59:59.999999900+08:00"));
            assert_eq!(r["folderFilter"]["included"],json!(["合同\\采购"]));assert_eq!(r["folderFilter"]["excluded"],json!(["作废"]));
            assert_eq!(r["folderFilter"]["matchCase"],true);assert_eq!(r["expandCompoundTar"],true);
            assert!(r.get("modifiedAfter").is_none());assert!(c.draft.date_after.is_empty());
            assert_ne!(r,c.base_at(&scope(),Utc.with_ymd_and_hms(2029,3,2,0,0,0).unwrap(),&east).unwrap());
        }
        assert!(Conditions::parse(Draft{date_mode:1,date_after:"2028-01-01".into(),..Default::default()}).is_err());
        assert!(Conditions::parse(Draft{date_mode:5,recent_days:"0".into(),..Default::default()}).is_err());
        assert!(Conditions::parse(Draft{date_mode:1,recent_days:"3".into(),..Default::default()}).is_err());
        assert!(Conditions::parse(Draft{expand_tar:true,..Default::default()}).is_err());
    }
    #[test]fn fixed_local_days_use_the_zone_at_submission(){
        let east=FixedOffset::east_opt(8*3600).unwrap();
        let west=FixedOffset::west_opt(5*3600).unwrap();
        let now=Utc.with_ymd_and_hms(2026,11,27,16,30,0).unwrap();
        let form=Conditions::parse_in(Draft{date_after:"2026-11-28".into(),date_before:"2026-11-28".into(),..Default::default()},&east).unwrap();
        let first=form.base_at(&scope(),now,&east).unwrap();
        assert_eq!(first["modifiedAfter"],"2026-11-28T00:00:00.000000000+08:00");
        assert_eq!(first["modifiedBefore"],"2026-11-28T23:59:59.999999900+08:00");
        let after_change=form.base_at(&scope(),now,&west).unwrap();
        assert_eq!(after_change["modifiedAfter"],"2026-11-28T00:00:00.000000000-05:00");
        assert_eq!(after_change["modifiedBefore"],"2026-11-28T23:59:59.999999900-05:00");
        let mixed=Conditions::parse_in(Draft{date_after:"2026-11-28T20:00:00Z".into(),date_before:"2026-11-28".into(),..Default::default()},&west).unwrap();
        assert!(mixed.base_at(&scope(),now,&east).is_err());
    }
    #[test]fn daylight_transitions_preserve_inclusive_windows_boundaries(){
        use chrono::LocalResult::{self,Ambiguous,None as Skipped,Single};
        fn time(month:u32,day:u32,hour:u32)->NaiveDateTime{
            NaiveDate::from_ymd_opt(2021,month,day).unwrap().and_hms_opt(hour,0,0).unwrap()
        }
        #[derive(Clone)] struct Zone{spring:NaiveDateTime,fall:NaiveDateTime}
        impl TimeZone for Zone{
            type Offset=FixedOffset;
            fn from_offset(_: &Self::Offset)->Self{Self{spring:time(3,14,2),fall:time(11,7,2)}}
            fn offset_from_local_date(&self,day:&NaiveDate)->LocalResult<Self::Offset>{
                self.offset_from_local_datetime(&day.and_hms_opt(0,0,0).unwrap())
            }
            fn offset_from_local_datetime(&self,local:&NaiveDateTime)->LocalResult<Self::Offset>{
                let std=FixedOffset::east_opt(0).unwrap();let dst=FixedOffset::east_opt(3600).unwrap();
                let hour=TimeDelta::hours(1);
                // Model the offset candidates returned at the Windows transition endpoints.
                if *local==self.spring{return Single(std);}
                if *local>self.spring&&*local<self.spring+hour{return Skipped;}
                if *local>=self.fall-hour&&*local<=self.fall{return Ambiguous(dst,std);}
                Single(if *local>=self.spring&&*local<self.fall{dst}else{std})
            }
            fn offset_from_utc_date(&self,day:&NaiveDate)->Self::Offset{
                self.offset_from_utc_datetime(&day.and_hms_opt(0,0,0).unwrap())
            }
            fn offset_from_utc_datetime(&self,utc:&NaiveDateTime)->Self::Offset{
                FixedOffset::east_opt(if *utc>=self.spring&&*utc<self.fall-TimeDelta::hours(1){3600}else{0}).unwrap()
            }
        }
        let zone=Zone{spring:time(3,14,2),fall:time(11,7,2)};
        for (day,hours,offsets) in [(time(3,14,0).date(),23,(0,3600)),(time(11,7,0).date(),25,(3600,0))]{
            let (start,end)=calendar(1,None,day,&zone).unwrap();
            assert_eq!((start.offset().local_minus_utc(),end.offset().local_minus_utc()),offsets);
            assert_eq!(end-start,TimeDelta::hours(hours)-TimeDelta::nanoseconds(100));
        }
        let midnight=Zone{spring:time(3,14,0),fall:time(11,7,1)};
        let skipped=local_boundary(time(3,14,0).date(),false,&midnight).unwrap();
        assert_eq!(skipped.naive_local(),time(3,14,1));
        assert_eq!(skipped.naive_utc(),time(3,14,0));
        let repeated_start=local_boundary(time(11,7,0).date(),false,&midnight).unwrap();
        assert_eq!(repeated_start.offset().local_minus_utc(),3600);
        let fold_ends_at_midnight=Zone{spring:time(3,14,0),fall:time(11,7,0)};
        let after_fold=local_boundary(time(11,7,0).date(),false,&fold_ends_at_midnight).unwrap();
        assert_eq!(after_fold.offset().local_minus_utc(),0);
        let boundary_end=Zone{spring:time(3,14,23),fall:time(11,7,0)};
        let skipped_end=local_boundary(time(3,14,0).date(),true,&boundary_end).unwrap();
        assert_eq!(skipped_end.naive_local(),time(3,14,23)-TimeDelta::nanoseconds(100));
        let repeated_end=local_boundary(time(11,6,0).date(),true,&boundary_end).unwrap();
        assert_eq!(repeated_end.offset().local_minus_utc(),0);
        let plus14=FixedOffset::east_opt(14*3600).unwrap();
        let minus14=FixedOffset::west_opt(14*3600).unwrap();
        assert_eq!(local_boundary(NaiveDate::from_ymd_opt(1,1,1).unwrap(),false,&plus14).unwrap().naive_utc().year(),1);
        assert_eq!(local_boundary(NaiveDate::from_ymd_opt(9999,12,31).unwrap(),true,&minus14).unwrap().naive_utc().year(),9999);
    }
}
