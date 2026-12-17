//! Source document transport. The Host remains the only rule compiler.
use super::{Result,require,field};
use base64::{Engine,engine::general_purpose::STANDARD};
use serde_json::{Value,json};
use std::{ffi::c_void,os::windows::fs::MetadataExt,path::{Path,PathBuf}};

const MAX_BYTES:usize=1024*1024;
#[link(name="bcrypt")]
extern "system"{
    fn BCryptOpenAlgorithmProvider(handle:*mut *mut c_void,id:*const u16,implementation:*const u16,flags:u32)->i32;
    fn BCryptHash(handle:*mut c_void,secret:*const u8,secret_len:u32,input:*const u8,input_len:u32,output:*mut u8,output_len:u32)->i32;
    fn BCryptCloseAlgorithmProvider(handle:*mut c_void,flags:u32)->i32;
}
pub(super) fn sha256(bytes:&[u8])->Result<String>{
    require(bytes.len()<=MAX_BYTES,"词表文件过大")?;
    let mut handle=std::ptr::null_mut();let id=[83u16,72,65,50,53,54,0];let mut digest=[0u8;32];
    // Windows CNG is already present on the supported offline Win10 baseline.
    let opened=unsafe{BCryptOpenAlgorithmProvider(&mut handle,id.as_ptr(),std::ptr::null(),0)};
    require(opened==0&&!handle.is_null(),"无法初始化词表摘要检查")?;
    let status=unsafe{BCryptHash(handle,std::ptr::null(),0,bytes.as_ptr(),bytes.len() as u32,digest.as_mut_ptr(),32)};
    let closed=unsafe{BCryptCloseAlgorithmProvider(handle,0)};
    require(status==0&&closed==0,"无法确认词表摘要")?;
    Ok(digest.iter().map(|b|format!("{b:02X}")).collect())
}
pub(super) fn source_bytes(source:&Value)->Result<Vec<u8>>{
    let encoded=field(source,"base64")?;
    require(encoded.len()<=(MAX_BYTES+2)/3*4,"词表原文过大")?;
    let bytes=STANDARD.decode(encoded)?;
    require(!bytes.is_empty()&&bytes.len()<=MAX_BYTES&&sha256(&bytes)?.eq_ignore_ascii_case(field(source,"sha256")?),"词表原文摘要不一致")?;
    Ok(bytes)
}

pub(super) struct TextExport {
    pub bytes: Vec<u8>,
    pub sha256: String,
    pub generated: bool,
}

pub(super) fn export_parts(rule:&Value,preview:&Value)->Result<Vec<(super::WordListExportRow, Option<TextExport>)>>{
    let parts=preview.as_array().ok_or("词表导出预览无效")?;
    let mut expected=Vec::with_capacity(2);
    if rule["nameCondition"].is_object(){expected.push("Name");}
    if rule["nameOnly"]!=true{expected.push("Content");}
    require(parts.len()==expected.len()&&!parts.is_empty(),"词表导出预览用途不一致")?;
    let title=field(rule,"name")?;
    parts.iter().zip(expected).map(|(part,kind)| export_part(rule,part,title,kind)).collect()
}

fn export_part(rule:&Value,part:&Value,title:&str,kind:&str)->Result<(super::WordListExportRow, Option<TextExport>)>{
    require(part["kind"]==kind,"词表导出预览用途不一致")?;
    if let Some(reason)=part["reason"].as_str(){
        require(!reason.trim().is_empty()&&reason.encode_utf16().count()<=256&&part["sha256"].is_null()
            &&part["encoding"].is_null()&&part["entries"]==0&&part["sample"].as_array().is_some_and(Vec::is_empty)
            &&part["generatedSource"].is_null(),"词表导出预览无效")?;
        let label=kind_label(kind);
        return Ok((super::WordListExportRow {
            part:super::WordListSelectionPreview{title:title.into(),kind_label:label.into(),part_label:label.into(),..Default::default()},
            reason:reason.into(),..Default::default()
        },None));
    }
    let original=&rule[if kind=="Name"{"nameTextSource"}else{"bodyTextSource"}];
    let generated=original.is_null();
    let source=if generated{&part["generatedSource"]}else{original};
    let encoding=field(part,"encoding")?;
    let entries=part["entries"].as_u64().filter(|count|(1..=4096).contains(count)).ok_or("词表预览条数无效")? as usize;
    let sample=part["sample"].as_array().filter(|lines|lines.len()==entries.min(4)).ok_or("词表预览示例无效")?;
    require(part["reason"].is_null()&&
        matches!(encoding,"UTF-8"|"UTF-16 LE"|"UTF-16 BE"|"UTF-32 LE"|"UTF-32 BE"|"GB18030")&&
        (generated&&source["encoding"]=="Utf8"&&encoding=="UTF-8"||!generated&&part["generatedSource"].is_null())&&
        sample.iter().all(|line|line.as_str().is_some_and(valid_sample))&&
        field(part,"sha256")?.eq_ignore_ascii_case(field(source,"sha256")?),"词表导出预览与来源不一致")?;
    let bytes=source_bytes(source)?;
    let sha256=field(source,"sha256")?.to_ascii_uppercase();
    let sample=sample.iter().filter_map(Value::as_str).collect::<Vec<_>>();
    if generated {
        let body = &rule["condition"];
        let reference_case=if kind=="Content" {source["referenceCase"]==true}
            else {matches!(source.get("referenceCase"),None|Some(Value::Bool(false)))};
        require(bytes.starts_with(Codec::Utf8.bom()) && matches!(source.get("regexOperands"),None|Some(Value::Bool(false)))
            && source["normalizeQuotes"]==false && reference_case
            && source["legacyDefaultNearGap"].is_null(), "生成词表设置无效")?;
        let text=std::str::from_utf8(&bytes[3..])?;
        let rows=text.strip_suffix("\r\n").ok_or("生成词表换行无效")?.split("\r\n")
            .filter(|text|!text.is_empty()).collect::<Vec<_>>();
        require(rows.len()==entries && rows.iter().all(|line|valid_sample(line)) && rows.starts_with(&sample),
            "生成词表字节与预览不一致")?;
        require(if source["countMatchedRows"]==true {kind=="Content" && body["type"]=="LegacyMatchedRows"}
            else if entries==1 {source["requireAll"]!=true}
            else {kind=="Content" && matches!(body["type"].as_str(),Some("All"|"Any"))
                && (source["requireAll"]==true)==(body["type"]=="All")},"生成词表的组合设置不一致")?;
    }
    let presentation=presentation(rule, &rule["condition"], source, PreviewFields {title,kind,encoding,count:entries,sample:&sample,selection:false})?;
    Ok((super::WordListExportRow{part:presentation,generated,chosen:true,..Default::default()},
        Some(TextExport{bytes,sha256,generated})))
}

fn valid_sample(text:&str)->bool{!text.is_empty() && text.encode_utf16().count()<=4096 && !text.contains(['\r','\n','\0'])}
fn kind_label(kind:&str)->&'static str{if kind=="Name"{"名称词表"}else{"正文词表"}}

pub(super) fn selection_presentation(rule: &Value, preview: &Value, lines: &[usize], title: &str, kind: &str)
    -> Result<super::WordListSelectionPreview> {
    let count = lines.len();
    let sample = preview["sample"].as_array().filter(|sample| sample.len() == count.min(4))
        .ok_or("导出预览条目无效")?;
    let entries = sample.iter().zip(lines).map(|(entry, line)| {
        require(entry["line"].as_u64() == Some(*line as u64), "导出预览源行不一致")?;
        let text = field(entry, "text")?;
        require(valid_sample(text), "导出预览条目无效")?;
        Ok(text)
    }).collect::<Result<Vec<_>>>()?;
    let (body,notice)=if kind=="Content"{
        super::rule_workspace::wordlist_body_scope(&rule["condition"],&preview["bodyCondition"])?
    }else{(Value::Null,None)};
    let mut presentation=presentation(rule, &body, &preview["source"], PreviewFields {
        title, kind, encoding:field(preview,"encoding")?, count, sample:&entries, selection:true,
    })?;
    presentation.scope_notice=notice.unwrap_or_default().into();
    Ok(presentation)
}

struct PreviewFields<'a>{title:&'a str,kind:&'a str,encoding:&'a str,count:usize,sample:&'a [&'a str],selection:bool}

fn presentation(rule:&Value,body:&Value,source:&Value,fields:PreviewFields<'_>)->Result<super::WordListSelectionPreview>{
    let PreviewFields{title,kind,encoding,count,sample,selection}=fields;
    let name_source = kind == "Name";
    let kind_label = kind_label(kind);
    let mut scope = if name_source {
        if rule["nameScope"] == "FullPath" { "完整路径" } else { "文件名" }
    } else { "整个文件正文" }.to_owned();
    if !name_source {
        if let Some(first)=body["bodyLines"]["first"].as_u64() {
            scope=if let Some(last)=body["bodyLines"]["last"].as_u64(){format!("正文第 {first} 至 {last} 行")}
                else {format!("正文第 {first} 行起")};
        }
        if body["includeFileName"]==true{scope.push_str("、文件名");}
        if body["includeFolderPath"]==true{scope.push_str("、文件夹路径");}
        if body["bodyLineByLine"]==true{scope.push_str(" · 逐行判断");}
    }
    let case = if rule[if name_source { "nameMatchCase" } else { "matchCase" }] == true { "区分大小写" } else { "忽略大小写" };
    let relation = if source["requireAll"] == true { "每行都满足" } else { "任意一行满足" };
    let mut settings = format!("查找{scope} · {case} · {relation} · {}", if source["regexOperands"] == true {
        "旧版样式组合"
    } else if source["wildcards"] == true { "使用可变文字" } else { "不使用可变文字" });
    if !name_source && source["referenceCase"] != true {
        let mut pending = vec![body];
        while let Some(condition) = pending.pop() {
            if condition["visualPattern"]["referenceCase"] == false || source["regexOperands"] == true {
                settings.push_str(" · 使用较早的大小写处理，重新导入后请核对匹配结果");
                break;
            }
            if let Some(children) = condition["children"].as_array() { pending.extend(children); }
        }
    }
    if source["countMatchedRows"] == true {
        settings.push_str(" · 仅统计符合条件的命中（导出的 TXT 不包含此选项，重新导入时须另行选择）");
    }
    let grouped = super::rule_wordlist_editor::paste::grouped_count;
    if let Some(length) = source["legacyLineLength"].as_u64() {
        settings.push_str(&format!(" · 按旧版切分（{} 字符）", grouped(length as usize)));
    }
    if let Some(gap) = source["legacyDefaultNearGap"].as_u64() {
        settings.push_str(&format!(" · 原文未写距离时按 {} 字符", grouped(gap as usize)));
    }
    if let Some(profile) = source["legacyLikeProfile"].as_u64() {
        let degree = ["较严格", "适中", "较宽松"].get(profile as usize).ok_or("旧版相似设置无效")?;
        settings.push_str(&format!(" · 旧版相似方式：{degree}（原设置 {profile}）"));
    }
    settings.push_str(if source["normalizeQuotes"] == true { " · 识别样式引号" } else { " · 保留样式引号的原有含义" });
    let safe_title: String = title.chars().map(|ch| if ch < ' ' || "<>:\"/\\|?*".contains(ch) { '_' } else { ch }).collect();
    let safe_title = safe_title.trim_matches([' ', '.']);
    let suffix=if selection{"（勾选条目）"}else{""};
    let default_name = format!("{} - {kind_label}{suffix}.txt", if safe_title.is_empty() { "规则集" } else { safe_title });
    Ok(super::WordListSelectionPreview {
        title: title.into(), kind_label: kind_label.into(),
        part_label: format!("{kind_label} · {} 条 · {encoding}", grouped(count)).into(),
        sample: sample.join("\n").into(), sample_lines: sample.len() as i32,
        settings: settings.into(), default_name: default_name.into(), ..Default::default()
    })
}
#[derive(Clone,Copy,Debug,PartialEq,Eq)]
pub(super) enum Codec{Utf8,Utf16Le,Utf16Be,Utf32Le,Utf32Be,Chinese}
pub(super) fn decode_unicode_text(bytes: &[u8]) -> Result<String> {
    for codec in [Codec::Utf32Le, Codec::Utf32Be, Codec::Utf8, Codec::Utf16Le, Codec::Utf16Be] {
        if let Some(text) = bytes.strip_prefix(codec.bom()) { return codec.decode(text); }
    }
    Codec::Utf8.decode(bytes)
}
impl Codec{
    fn from_document(document:&Value)->Result<Self>{
        Ok(match document["codePage"].as_u64(){Some(65001)=>Self::Utf8,Some(1200)=>Self::Utf16Le,Some(1201)=>Self::Utf16Be,
            Some(12000)=>Self::Utf32Le,Some(12001)=>Self::Utf32Be,Some(54936)=>Self::Chinese,_=>return Err("无法确认词表编码，请重新打开后再试。".into())})
    }
    fn bom(self)->&'static[u8]{match self{Self::Utf8=>&[239,187,191],Self::Utf16Le=>&[255,254],Self::Utf16Be=>&[254,255],Self::Utf32Le=>&[255,254,0,0],Self::Utf32Be=>&[0,0,254,255],Self::Chinese=>&[]}}
    fn explicit(self)->&'static str{match self{Self::Utf8=>"Utf8",Self::Utf16Le=>"Utf16LittleEndian",Self::Utf16Be=>"Utf16BigEndian",Self::Utf32Le=>"Utf32LittleEndian",Self::Utf32Be=>"Utf32BigEndian",Self::Chinese=>"Chinese"}}
    pub(super) fn label(self)->&'static str{
        match self{Self::Utf8=>"UTF-8",Self::Utf16Le=>"UTF-16 LE",Self::Utf16Be=>"UTF-16 BE",
            Self::Utf32Le=>"UTF-32 LE",Self::Utf32Be=>"UTF-32 BE",Self::Chinese=>"GB18030"}
    }
    pub(super) fn detect(bytes:&[u8],requested:&str)->Result<(Self,usize)>{
        let options=[Self::Utf32Le,Self::Utf32Be,Self::Utf8,Self::Utf16Le,Self::Utf16Be,Self::Chinese];
        let explicit=options.into_iter().find(|c|c.explicit()==requested);
        require(requested=="Automatic" || explicit.is_some(),"词表编码无效")?;
        for codec in options{
            if !codec.bom().is_empty() && bytes.starts_with(codec.bom()){return Ok((codec,codec.bom().len()));}
        }
        Ok((explicit.unwrap_or_else(||if std::str::from_utf8(bytes).is_ok(){Self::Utf8}else{Self::Chinese}),0))
    }
    pub(super) fn decode(self,bytes:&[u8])->Result<String>{
        let text=match self{
            Self::Utf8=>std::str::from_utf8(bytes)?.to_owned(),
            Self::Chinese=>{
                use windows::Win32::Globalization::{MultiByteToWideChar,MB_ERR_INVALID_CHARS};
                require(!bytes.is_empty() && bytes.len()<=MAX_BYTES,"中文词表为空或过大")?;
                let mut wide=vec![0u16;bytes.len()];
                let n=unsafe{MultiByteToWideChar(54936,MB_ERR_INVALID_CHARS,bytes,Some(&mut wide))};
                require(n>0,"词表编码无法完整读取，请检查文件或选择正确编码。")?;
                String::from_utf16(&wide[..n as usize])?
            }
            Self::Utf16Le|Self::Utf16Be=>{
                require(bytes.len()%2==0,"UTF-16原文长度无效")?;
                let units=bytes.chunks_exact(2).map(|b|if self==Self::Utf16Le{u16::from_le_bytes([b[0],b[1]])}else{u16::from_be_bytes([b[0],b[1]])}).collect::<Vec<_>>();
                String::from_utf16(&units)?
            }
            Self::Utf32Le|Self::Utf32Be=>{
                require(bytes.len()%4==0,"UTF-32原文长度无效")?;
                let mut text=String::new();for b in bytes.chunks_exact(4){
                    let a=[b[0],b[1],b[2],b[3]];let n=if self==Self::Utf32Le{u32::from_le_bytes(a)}else{u32::from_be_bytes(a)};
                    text.push(char::from_u32(n).ok_or("UTF-32原文含无效字符")?);
                }text
            }
        };
        require(!text.contains('\0'),"原文含不可编辑字符")?;Ok(text)
    }
    pub(super) fn encode(self,text:&str)->Result<Vec<u8>>{
        require(!text.is_empty()&&!text.contains('\0')&&text.encode_utf16().count()<=MAX_BYTES,"词表文字为空、过长或含无效字符")?;
        let mut bytes=Vec::new();
        match self{
            Self::Utf8=>bytes.extend_from_slice(text.as_bytes()),
            Self::Chinese=>{
                use windows::Win32::Globalization::{WideCharToMultiByte,WC_ERR_INVALID_CHARS};
                let wide:Vec<_>=text.encode_utf16().collect();
                let convert=|buffer:Option<&mut [u8]>|unsafe{
                    WideCharToMultiByte(54936,WC_ERR_INVALID_CHARS,&wide,buffer,windows::core::PCSTR::null(),None)
                };
                let n=convert(None);
                require(n>0 && n as usize<=MAX_BYTES,"中文词表无法编码或过大")?;
                bytes.resize(n as usize,0);
                require(convert(Some(&mut bytes))==n && self.decode(&bytes)?==text,"修改后的中文词表不能无损编码")?;
            }
            Self::Utf16Le|Self::Utf16Be=>for u in text.encode_utf16(){bytes.extend(if self==Self::Utf16Le{u.to_le_bytes()}else{u.to_be_bytes()});},
            Self::Utf32Le|Self::Utf32Be=>for c in text.chars(){let u=c as u32;bytes.extend(if self==Self::Utf32Le{u.to_le_bytes()}else{u.to_be_bytes()});}
        }
        require(bytes.len()<=MAX_BYTES,"修改后的词表过大")?;Ok(bytes)
    }
}
pub(super) fn open_text(source:&Value,document:&Value,kind:&str)->Result<(Codec,String,usize)>{
    require(document["kind"]==kind&&field(document,"sha256")?.eq_ignore_ascii_case(field(source,"sha256")?)&&
        field(document,"encoding")?.len()<=32,"词表文档身份不一致")?;
    let codec=Codec::from_document(document)?;let bytes=source_bytes(source)?;
    require(document["encoding"]==codec.label(),"词表编码与原文不一致")?;
    let preamble=document["preamble"].as_u64().filter(|&n|n<=4).ok_or("词表编码标记无效")? as usize;
    require(preamble<bytes.len() && Codec::detect(&bytes,field(source,"encoding")?)?==(codec,preamble),"词表编码标记与原文不一致")?;
    let text=codec.decode(&bytes[preamble..])?;
    require(codec.encode(&text)?==bytes[preamble..],"词表原文不能无损编辑")?;
    Ok((codec,text,preamble))
}
#[derive(Debug)]
pub(super) enum TextChanges {
    Rows(Vec<(usize, String)>),
    Full(String),
}

pub(super) fn settings(source: &Value) -> Result<super::WordListSourceSettings> {
    fn optional_value(value: &Value, valid: impl FnOnce(i32) -> bool) -> Result<i32> {
        if value.is_null() { return Ok(-1); }
        value.as_i64().and_then(|value| i32::try_from(value).ok()).filter(|&value| valid(value))
            .ok_or_else(|| "旧词表匹配设置无效".into())
    }
    let legacy_options_visible = source["regexOperands"] != true;
    Ok(super::WordListSourceSettings {
        require_all: source["requireAll"].as_bool().ok_or("词表行关系无效")?,
        normalize_quotes: source["normalizeQuotes"].as_bool().ok_or("词表引号设置无效")?,
        count_matched_rows: source["countMatchedRows"].as_bool().unwrap_or(false),
        legacy_profile: optional_value(&source["legacyLikeProfile"], |value| (0..=2).contains(&value))?,
        legacy_gap: optional_value(&source["legacyDefaultNearGap"], |value| (0..=32768).contains(&value))?,
        legacy_length: optional_value(&source["legacyLineLength"], |value| matches!(value, 8192 | 20480))?,
        legacy_options_visible,
        legacy_length_visible: legacy_options_visible && source["wildcards"] == true,
    })
}

pub(super) fn apply_legacy_options(payload: &mut Value, source: &Value, options: &super::WordListSourceSettings) {
    for (key, change_key, desired) in [
        ("legacyLikeProfile", "changeLegacyLikeProfile", options.legacy_profile),
        ("legacyDefaultNearGap", "changeLegacyDefaultNearGap", options.legacy_gap),
        ("legacyLineLength", "changeLegacyLineLength", options.legacy_length),
    ] {
        let value = if desired == -1 { Value::Null } else { json!(desired) };
        if source[key] != value {
            payload[change_key] = json!(true);
            payload[key] = value;
        }
    }
}

pub(super) fn edit_payload(document: &Value, codec: Codec, changes: TextChanges, options: &super::WordListSourceSettings) -> Result<Value> {
    let mut value = match changes {
        TextChanges::Rows(rows) => {
            let replacements = rows.into_iter().map(|(line, text)| json!({"line":line,"text":text})).collect::<Vec<_>>();
            json!({"document":document,"replacements":replacements})
        }
        TextChanges::Full(text) => json!({"document":document,"replacements":[],"documentBytes":STANDARD.encode(codec.encode(&text)?)}),
    };
    value["requireAll"] = json!(options.require_all);
    value["normalizeQuotes"] = json!(options.normalize_quotes);
    if document["kind"] == "Content" {
        value["countMatchedRows"] = json!(options.count_matched_rows);
    } else {
        require(!options.count_matched_rows, "仅正文词表可以按符合条件的命中计数")?;
    }
    require(serde_json::to_vec(&value)?.len()<768*1024,"修改内容过多，请分批编辑")?;Ok(value)
}
pub(super) fn compatible_edit(old:&Value,new:&Value,codec:Codec,preamble:usize,options:&super::WordListSourceSettings,settings_only:bool)->Result<Vec<u8>>{
    let bytes=source_bytes(new)?;
    require((new["encoding"]==old["encoding"]||new["encoding"]==codec.explicit())&&
        preamble<bytes.len() && Codec::detect(&bytes,field(new,"encoding")?)?==(codec,preamble),"修改后的编码标记发生变化")?;
    if settings_only { require(new["base64"] == old["base64"], "只改匹配设置时词表原文字节发生变化")?; }
    require(settings(new)? == *options, "词表匹配设置写回不一致")?;
    let mut a=old.clone();let mut b=new.clone();
    for v in [&mut a, &mut b] {
        let object = v.as_object_mut().ok_or("词表来源无效")?;
        for key in ["base64", "sha256", "encoding", "requireAll", "normalizeQuotes", "countMatchedRows",
            "legacyLikeProfile", "legacyDefaultNearGap", "legacyLineLength"] {
            object.remove(key);
        }
    }
    require(a==b,"修改后的词表解释选项发生变化")?;
    codec.decode(&bytes[preamble..])?;Ok(bytes)
}
// The desktop slice still runs only against synthetic QA data. Do not
// let a typed import path expand its authority beyond the owned directory.
pub(super) fn owned_import(root:&Path,input:&str)->Result<PathBuf>{
    let dir=root.join("imports");let supplied=Path::new(input);
    let file=supplied.file_name().and_then(|s|s.to_str()).ok_or("请选择词表文件")?;
    require(!file.contains([':', '\\','/'])&&file!="."&&file!=".."&&!file.ends_with([' ','.']),"词表文件名无效")?;
    require(supplied==Path::new(file)||supplied==dir.join(file),"开发版仅允许独立测试目录内的词表文件")?;
    require(std::fs::symlink_metadata(&dir)?.file_attributes()&0x400==0&&dir.canonicalize()?.parent()==Some(root.canonicalize()?.as_path()),"测试词表目录无效")?;
    let path=dir.join(file);let meta=std::fs::symlink_metadata(&path)?;
    require(meta.is_file()&&meta.file_attributes()&0x400==0&&meta.len()>0&&meta.len()<=MAX_BYTES as u64&&path.canonicalize()?.parent()==Some(dir.canonicalize()?.as_path()),"词表文件不可用或过大")?;
    Ok(path)
}
pub(super) fn import_path(root:&Path,input:&str,policy:&super::search_scope::Policy)->Result<PathBuf>{
    if !policy.preview(){return owned_import(root,input);}
    let supplied=Path::new(input);
    let name=supplied.file_name().and_then(|s|s.to_str()).ok_or("请选择词表文件")?;
    require(super::package_entry::safe_relative(name)&&!name.contains('/'),"词表文件名无效")?;
    let parent=policy.check_local(supplied.parent().ok_or("请输入完整本机词表路径")?)?;
    let path=parent.join(name);
    let meta=super::package_entry::plain(&path)?;
    require(meta.is_file()&&meta.file_attributes()&(0x1000|0x00400000|0x00040000)==0&&meta.len()>0&&meta.len()<=MAX_BYTES as u64,
        "词表文件不可用或过大")?;
    require(path.canonicalize()?.parent()==Some(parent.canonicalize()?.as_path()),"词表文件位置已变化")?;
    Ok(path)
}

#[cfg(test)]mod tests{
    use super::*;

    #[test]
    fn full_export_keeps_generated_and_unavailable_parts_in_protocol_order(){
        let rule=json!({"name":"测试规则","nameCondition":{"type":"Contains","text":"needle"},"condition":{"type":"FileHash"}});
        let bytes=b"\xef\xbb\xbfneedle\r\n";
        let hash=sha256(bytes).unwrap();
        let mut parts=json!([
            {"kind":"Name","sha256":hash,"encoding":"UTF-8","entries":1,"sample":["needle"],"generatedSource":{
                "base64":STANDARD.encode(bytes),"sha256":hash,"encoding":"Utf8","requireAll":false,"normalizeQuotes":false,
                "wildcards":false}},
            {"kind":"Content","reason":"此条件暂不能转换为可确认的词表。","entries":0,"sample":[]}
        ]);
        let rows=export_parts(&rule,&parts).unwrap();
        assert!(rows[0].0.chosen&&rows[0].0.generated);
        assert_eq!(rows[0].0.part.default_name.as_str(),"测试规则 - 名称词表.txt");
        assert_eq!(rows[0].1.as_ref().unwrap().bytes,bytes);
        assert!(!rows[1].0.chosen&&rows[1].1.is_none());
        let mut explicit_regex=parts.clone();
        explicit_regex[0]["generatedSource"]["regexOperands"]=json!(true);
        assert!(export_parts(&rule,&explicit_regex).is_err());
        let mut stale=parts.clone();
        stale[0]["sha256"]=json!("0".repeat(64));
        assert!(export_parts(&rule,&stale).is_err());
        parts[0]["sample"][0]=json!("different");
        assert!(export_parts(&rule,&parts).is_err());
    }
    #[test]
    fn selected_export_preview_checks_source_order_and_preserves_setting_labels() {
        let rule = json!({"nameScope":"FullPath","nameMatchCase":true});
        let preview = json!({"encoding":"UTF-16 LE", "sample":[{"line":1,"text":"first"},{"line":3,"text":"third"}],
            "source":{"requireAll":true,"normalizeQuotes":true,"wildcards":true}});
        let presentation = selection_presentation(&rule, &preview, &[1, 3], "综合/规则", "Name").unwrap();
        assert_eq!(presentation.sample.as_str(), "first\nthird");
        assert_eq!(presentation.part_label.as_str(), "名称词表 · 2 条 · UTF-16 LE");
        assert_eq!(presentation.settings.as_str(), "查找完整路径 · 区分大小写 · 每行都满足 · 使用可变文字 · 识别样式引号");
        assert_eq!(presentation.default_name.as_str(), "综合_规则 - 名称词表（勾选条目）.txt");
        assert!(selection_presentation(&rule, &preview, &[3, 1], "综合规则", "Name").is_err());
    }
    #[test]fn hash_and_unicode_roundtrip(){
        assert_eq!(sha256(b"abc").unwrap(),"BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD");
        let text="中文😀\r\nword\n";for codec in [Codec::Utf8,Codec::Utf16Le,Codec::Utf16Be,Codec::Utf32Le,Codec::Utf32Be]{
            let bytes=codec.encode(text).unwrap();assert_eq!(codec.decode(&bytes).unwrap(),text);
        }
        assert!(Codec::Utf8.decode(&[0xff]).is_err());assert!(Codec::Utf16Le.decode(&[0,0xd8]).is_err());assert!(Codec::Utf32Le.decode(&[0,0,17,0]).is_err());
    }
    #[test]
    fn gb18030_identity_roundtrip_and_invalid_sequences(){
        let bytes=[0xd6,0xd0,0xce,0xc4];
        let source=json!({"base64":STANDARD.encode(bytes),"sha256":sha256(&bytes).unwrap(),"encoding":"Automatic",
            "wildcards":true,"normalizeQuotes":false,"requireAll":false});
        let mut doc=json!({"kind":"Content","codePage":54936,"preamble":0,"encoding":"GB18030","sha256":source["sha256"]});
        let (codec,text,preamble)=open_text(&source,&doc,"Content").unwrap();
        assert_eq!(text,"中文");
        assert_eq!(codec.encode(&text).unwrap(),bytes);
        let edited="甲😀\r\n中文";
        assert_eq!(codec.decode(&codec.encode(edited).unwrap()).unwrap(),edited);
        assert!(compatible_edit(&source,&source,codec,preamble,&settings(&source).unwrap(),true).is_ok());
        assert!(codec.decode(&[0x81]).is_err());
        doc["encoding"]=json!("UTF-8");
        assert!(open_text(&source,&doc,"Content").is_err());
        assert_eq!(Codec::detect(&[255,254,0,0,65,0,0,0],"Chinese").unwrap(),(Codec::Utf32Le,4));
        assert_eq!(Codec::detect(b"abc","Automatic").unwrap(),(Codec::Utf8,0));
    }
    #[test]fn edit_identity_and_options(){
        let codec=Codec::Utf16Le;let mut bytes=codec.bom().to_vec();bytes.extend(codec.encode("abc\r\n").unwrap());
        let old=json!({"encoding":"Automatic","base64":STANDARD.encode(&bytes),"sha256":sha256(&bytes).unwrap(),
            "wildcards":false,"requireAll":false,"normalizeQuotes":false});
        let doc=json!({"kind":"Name","codePage":1200,"preamble":2,"encoding":"UTF-16 LE","sha256":old["sha256"]});
        let (c,t,p)=open_text(&old,&doc,"Name").unwrap();assert_eq!((c,t,p),(codec,"abc\r\n".into(),2));
        let mut options=settings(&old).unwrap();
        options.require_all=true;
        let mut updated=old.clone();updated["encoding"]=json!("Utf16LittleEndian");updated["requireAll"]=json!(true);
        assert!(compatible_edit(&old,&updated,c,p,&options,true).is_ok());
        updated["normalizeQuotes"]=json!(true);assert!(compatible_edit(&old,&updated,c,p,&options,true).is_err());
        updated["normalizeQuotes"]=json!(false);updated["wildcards"]=json!(true);assert!(compatible_edit(&old,&updated,c,p,&options,true).is_err());
        updated=old.clone();updated["sha256"]=json!("0".repeat(64));assert!(source_bytes(&updated).is_err());
        assert!(open_text(&old,&doc,"Content").is_err());
    }
    #[test]
    fn legacy_settings_distinguish_clearing_from_preserving() {
        let source = json!({
            "requireAll": false, "normalizeQuotes": true, "wildcards": true,
            "legacyLikeProfile": 0, "legacyDefaultNearGap": 42, "legacyLineLength": 8192
        });
        let mut options = settings(&source).unwrap();
        let mut fields = json!({});
        apply_legacy_options(&mut fields, &source, &options);
        assert_eq!(fields, json!({}));

        options.legacy_profile = -1;
        options.legacy_gap = 0;
        options.legacy_length = 20480;
        apply_legacy_options(&mut fields, &source, &options);
        assert_eq!(fields, json!({
            "changeLegacyLikeProfile": true, "legacyLikeProfile": null,
            "changeLegacyDefaultNearGap": true, "legacyDefaultNearGap": 0,
            "changeLegacyLineLength": true, "legacyLineLength": 20480
        }));
    }
    #[test]fn export_preserves_bytes_and_binds_the_preview_to_the_saved_source(){
        let bytes=b"\xef\xbb\xbfOne\r\nTwo\n";
        let sha=sha256(bytes).unwrap();
        let source=json!({"encoding":"Utf8","base64":STANDARD.encode(bytes),"sha256":sha,"requireAll":true});
        let rule=json!({"name":"测试规则","bodyTextSource":source});
        let preview=json!([{"kind":"Content","sha256":sha,"encoding":"UTF-8","entries":2,"sample":["One","Two"]}]);
        let rows=export_parts(&rule,&preview).unwrap();
        let original=rows[0].1.as_ref().unwrap();
        assert_eq!(original.bytes,bytes);
        assert!(!original.generated);
        let mut generated=preview.clone();generated[0]["generatedSource"]=source;
        assert!(export_parts(&rule,&generated).is_err());
        let mut wrong_kind=preview;
        wrong_kind[0]["kind"]=json!("Name");
        assert!(export_parts(&rule,&wrong_kind).is_err());
    }
}
