//! Report membership is bound to the original snapshot. Evidence is bound to
//! the saved observation or to its validated recheck. Raw evidence is provisional
//! until the transfer receipt and the final reset epoch have been checked.
use super::{require,field,count,Result,owned_client::{Peer,RejectedCommand},package_entry::{hex,sha256},
    report_layout::{Layout, utc_label, xml_character},
    report_transfer::{self,exact},result_export::{self,Format,Snapshot,Destination,Output,Pager,cancelled},
    result_recheck::{self,Outcome}};
use serde_json::{json,Value};
use chrono::{DateTime, Utc};
use std::{collections::HashSet,fs::{File,OpenOptions},io::{BufRead,BufReader,BufWriter,Read,Seek,SeekFrom,Write},
    os::windows::fs::OpenOptionsExt,path::Path,sync::atomic::AtomicBool,time::{SystemTime,UNIX_EPOCH}};

const MAX_LINE:usize=1024*1024;
pub(super) const RECORD_KEYS:[&str;11]=["reset","offset","length","roots","word","contextOffset","context","alternative","location","source","ranges"];
const ALTERNATIVE_KEYS:[&str;7]=["offset","length","roots","word","contextOffset","context","location"];

fn roots(request:&Value)->Result<Vec<Value>>{
    require(request.is_object()&&request.get("content").is_some(),"原查找条件无法确认")?;
    let selected=request["selectedRules"].as_array().ok_or("原保存规则列表无法确认")?;
    let mut result=Vec::new();let mut ids=HashSet::new();
    if !request["content"].is_null(){
        require(request["content"].is_object(),"原临时查找条件无效")?;
        ids.insert(String::new());result.push(json!({"id":"","name":"临时查找条件"}));
    }
    for rule in selected{
        let id=field(rule,"id")?;let name=field(rule,"name")?;
        require(!id.trim().is_empty()&&id.encode_utf16().count()<=128&&ids.insert(id.to_owned()),"原规则身份重复或无效")?;
        result.push(json!({"id":id,"name":name}));
    }
    require(result.len()<=64,"正文规则根数量超限")?;
    Ok(result)
}
fn position(record:&Value,root_count:usize)->Result<(u64,u64)>{
    let offset=count(record,"offset")?;let len=count(record,"length")?;
    let context_offset=count(record,"contextOffset")?;let mask=count(record,"roots")?;
    require((1..=32768).contains(&len)&&offset<=i64::MAX as u64-len&&context_offset<=offset&&
        (1..=64).contains(&root_count)&&mask!=0&&(root_count==64||mask>>root_count==0),"报告位置或规则根无效")?;
    let word=field(record,"word")?.encode_utf16().collect::<Vec<_>>();
    let context=field(record,"context")?.encode_utf16().collect::<Vec<_>>();
    let local=offset-context_offset;
    require(word.len() as u64==len&&context.len() as u64<=len+802&&local<=401&&
        context_offset<=i64::MAX as u64-context.len() as u64&&local+len<=context.len() as u64&&
        context.len() as u64-local-len<=401,"报告文字位置无效")?;
    require(context[local as usize..(local+len) as usize]==word,"报告文字与UTF-16位置不一致")?;
    require(record["location"].is_null()||record["location"].as_str().is_some_and(|s|s.encode_utf16().count()<=1024),"报告位置说明无效")?;
    Ok((offset,len))
}
pub(super) fn record_valid(record:&Value,root_count:usize,alternatives:bool)->Result<Option<(u64,u64)>>{
    require(exact(record,&RECORD_KEYS)&&record["reset"].is_boolean()&&record["source"].is_null()&&record["ranges"].is_null(),
        "报告记录字段无效（本次不请求完整源文）")?;
    if record["reset"]==true{
        require(["offset","length","roots","contextOffset"].iter().all(|key|record[*key].as_u64()==Some(0))&&
            ["word","context","alternative","location"].iter().all(|key|record[*key].is_null()),"报告重置信息无效")?;
        return Ok(None);
    }
    let (offset,len)=position(record,root_count)?;
    if !record["alternative"].is_null(){
        let alternative=&record["alternative"];
        require(alternatives&&exact(alternative,&ALTERNATIVE_KEYS),"报告合并位置无效")?;
        let (other,n)=position(alternative,root_count)?;
        require(offset+len<=other||other+n<=offset,"报告合并位置重叠")?;
    }
    Ok(Some((offset,len)))
}
pub(super) fn next_record(reader:&mut impl BufRead,line:&mut Vec<u8>)->Result<Option<Value>>{
    line.clear();
    let n=reader.take((MAX_LINE+1) as u64).read_until(b'\n',line)?;
    if n==0{return Ok(None);}
    require(n<=MAX_LINE&&line.last()==Some(&b'\n')&&n>1,"报告行超限或内容不完整")?;
    Ok(Some(report_transfer::parse(&line[..n-1])?))
}
// Validate every epoch, but only publish records after the last reset.
fn verify_evidence(file:&mut File,expected:u64,root_count:usize,alternatives:bool,cancel:&AtomicBool)->Result<u64>{
    file.seek(SeekFrom::Start(0))?;
    let mut reader=BufReader::with_capacity(64*1024,&mut *file);let mut line=Vec::new();
    let mut position_bytes=0u64;let mut reset=None;let mut seen=0u64;let mut previous=None;
    loop{
        cancelled(cancel)?;
        let Some(record)=next_record(&mut reader,&mut line)?else{break;};
        position_bytes=position_bytes.checked_add(line.len() as u64).ok_or("证据位置溢出")?;
        match record_valid(&record,root_count,alternatives)?{
            None=>{reset=Some(position_bytes);seen=0;previous=None;},
            Some(key)=>{
                require(reset.is_some()&&previous.is_none_or(|last|last<key),"报告命中顺序或重置状态无效")?;
                seen=seen.checked_add(1).ok_or("报告命中数溢出")?;previous=Some(key);
            }
        }
    }
    require(seen==expected,"报告命中次数与历史记录不一致")?;
    reset.ok_or_else(||"报告缺少重置记录".into())
}
pub(super) fn scratch(parent:&Path)->Result<File>{
    let stamp=SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
    let path=parent.join(format!(".searchtool-evidence-{}-{stamp}.tmp",std::process::id()));
    // Read/write + DELETE; exclusive, no path-based deletion and OS
    // delete-on-close. No evidence is retained in the QA log.
    Ok(OpenOptions::new().read(true).write(true).access_mode(0xC0010080).share_mode(0)
        .custom_flags(0x04200000).create_new(true).open(path)?)
}
trait Source{
    fn page(&mut self,request:Value)->Result<Value>;
    fn annotation_page(&mut self,_request:Value)->Result<Value>{Err("缺少标记结果页".into())}
    fn annotations(&mut self,_request:Value)->Result<Value>{Err("缺少原观察标记".into())}
    fn complete(&mut self,_request:Value,_cancel:&AtomicBool)->Result<Value>{Err("按需统计不可用".into())}
    fn evidence(&mut self,request:Value,output:&mut dyn Write,maximum:u64,cancel:&AtomicBool)->Result<Value>;
    fn terms(&mut self,_request:Value,_output:&mut dyn Write,_maximum:u64,_cancel:&AtomicBool)->Result<Value>{Err("关键词证据不可用".into())}
    fn ordinal_words(&mut self,_words:&[&str])->Result<Value>{Err("配置词序数比较不可用".into())}
}
impl Source for Peer{
    fn page(&mut self,request:Value)->Result<Value>{self.call("page",request)}
    fn annotation_page(&mut self,request:Value)->Result<Value>{super::result_annotations::page_with_sources(self.call("pageAnnotationSources",request)?)}
    fn annotations(&mut self,request:Value)->Result<Value>{self.call("resultAnnotationsRead",request)}
    fn complete(&mut self,request:Value,cancel:&AtomicBool)->Result<Value>{self.complete_result(request,cancel)}
    fn evidence(&mut self,request:Value,mut output:&mut dyn Write,maximum:u64,cancel:&AtomicBool)->Result<Value>{
        self.transfer("reportEvidence",request,|pipe,id|report_transfer::receive(pipe,id,&mut output,maximum,cancel))
    }
    fn terms(&mut self,request:Value,mut output:&mut dyn Write,maximum:u64,cancel:&AtomicBool)->Result<Value>{
        self.transfer("reportTermEvidence",request,|pipe,id|report_transfer::receive(pipe,id,&mut output,maximum,cancel))
    }
    fn ordinal_words(&mut self,words:&[&str])->Result<Value>{self.call("reportOrdinalWords",json!(words))}
}
fn report_observation(original:&Value,request:&Value,source:&mut impl Source,cancel:&AtomicBool)->Result<(Option<Value>,Option<String>)>{
    if request["deferMatchCounts"]!=true||original["deferredSearch"].is_null(){return Ok((None,None));}
    let completed=result_recheck::complete_with(original,|_,payload|source.complete(payload,cancel));
    cancelled(cancel)?;
    match completed {
        Ok(Outcome::Applied{item,..})=>Ok((Some(item),None)),
        Ok(Outcome::Superseded{notice})=>Ok((None,Some(notice))),
        Err(error)=>{
            let Some(rejected)=error.downcast_ref::<RejectedCommand>() else{return Err(error);};
            match rejected.code.as_str(){
                "ReadBusy"|"ReadTimeout"|"ExclusionUnavailable"|"OperationFailed"=>Ok((None,Some(rejected.message.clone()))),
                _=>Err(error),
            }
        }
    }
}
const CHANGED: &str = "读取时文件发生变化，请重新检查。";
const CLEANUP_WARNING: &str = "临时加密快照未能确认清理，请检查系统临时目录。";

fn changed_during_read(row: &Value) -> bool {
    row["reason"].as_str().is_some_and(|reason| {
        reason == CHANGED || reason.strip_prefix(CHANGED).and_then(|tail| tail.strip_prefix(' ')) == Some(CLEANUP_WARNING)
    })
}

fn spreadsheet_row(row: &Value) -> bool {
    row["provider"] == "document:segments-v1" && matches!(row["extension"].as_str(), Some(".xlsx" | ".xlsm" | ".xltx" | ".xltm" | ".xls" | ".xlt" | ".ods"))
}

fn grouped_layout(row: &Value) -> bool {
    row["scanLayoutIdentity"].as_str().is_some_and(|value| value.starts_with("v2:"))
}

enum Coverage{Skip(&'static str,bool),Read{incomplete:bool,note:&'static str}}
fn coverage(row:&Value)->Result<Coverage>{
    let provider=row["provider"].as_str().unwrap_or("");
    let hits=count(row,"matchCount")?;
    let complete=row["countComplete"].as_bool().ok_or("报告计数标记无效")?;
    if !row["deferredSearch"].is_null(){return Ok(Coverage::Skip("命中次数尚未完成",true));}
    if changed_during_read(row){return Ok(Coverage::Skip("扫描时来源变化，历史命中无法确认",true));}
    if row["isDirectory"]==true||matches!(provider,"名称条件"|"文件校验"){
        return Ok(Coverage::Skip("正文不适用；保留原结果",false));
    }
    let partial=row["coverage"]=="Partial"&&!complete&&hits>0&&
        (provider=="text"||provider=="document:segments-v1"&&grouped_layout(row));
    let contradiction=complete&&row["ruleResults"].as_array().ok_or("报告规则结论无效")?.iter().any(|r|r["countComplete"]!=true);
    if contradiction||!partial&&(row["coverage"]!="Complete"||!complete){
        return Ok(Coverage::Skip("读取范围或原计数未完整，无法确认全部历史命中",true));
    }
    if !matches!(provider,"text"|"document:segments-v1"){return Ok(Coverage::Skip("正文读取身份不适用或无法确认",true));}
    if hits==0{return Ok(Coverage::Skip(if row["recheck"].is_null(){"原记录没有正文命中"}else{"重新检查后没有正文命中"},!row["reason"].is_null()));}
    if !row["sourceHash"].as_str().is_some_and(hex){return Ok(Coverage::Skip("原内容摘要缺失",true));}
    let legacy_sheet=spreadsheet_row(row)&&!grouped_layout(row);
    let warning=partial||legacy_sheet||!row["reason"].is_null();
    Ok(Coverage::Read{incomplete:warning,note:if partial{"仅包含已读取范围内的命中"}else if legacy_sheet{"旧表格原值与显示值可能分别计数"}else if warning{"检查记录含提示，请结合记录"}else if !row["recheck"].is_null(){"补查命中已核对"}else{"历史命中已核对"}})
}

struct StandardFileState {
    read: bool,
    incomplete: bool,
    verified_zero: bool,
    statuses: Vec<String>,
}

fn reason_notice(reason: Option<&str>, message: &str) -> String {
    let detail = reason.filter(|reason| !reason.trim().is_empty() &&
        reason.encode_utf16().take(1025).count() <= 1024 && reason.chars().all(xml_character));
    detail.map_or_else(|| message.into(), |detail| format!("{message} {}", detail.trim()))
}

fn standard_file_state(row: &Value, request: &Value, keyword: bool,
    completion_failure: Option<&str>, invalid_xml_path: bool) -> Result<StandardFileState> {
    let coverage = &row["coverage"];
    let count_complete = row["countComplete"].as_bool().ok_or("报告计数标记无效")?;
    let hits = count(row, "matchCount")?;
    let reason = row["reason"].as_str();
    let provider = row["provider"].as_str();
    let body = matches!(provider, Some("text" | "document:segments-v1"));
    let partial = coverage == "Partial" && !count_complete && hits > 0 &&
        (provider == Some("text") || provider == Some("document:segments-v1") && grouped_layout(row));
    let legacy_sheet = hits > 0 && spreadsheet_row(row) && !grouped_layout(row);
    let recheck = row["recheck"]["sourceRelation"].as_str();
    let complete_notice = reason.filter(|reason| coverage == "Complete" && !reason.trim().is_empty())
        .map(|reason| reason_notice(Some(reason), "文件检查有提示。"));
    let mut no_hits = false;
    let stop = if invalid_xml_path {
        Some("文件位置包含 XML 不支持的字符，未输出该文件内容。".into())
    } else if let Some(failure) = completion_failure {
        Some(reason_notice(Some(failure), "未能补全命中次数。"))
    } else if !row["deferredSearch"].is_null() {
        Some("命中次数尚未完成。".into())
    } else if changed_during_read(row) {
        Some("查找时文件发生变化，命中明细无法确认，请重新检查。".into())
    } else if coverage == "Excluded" && matches!(reason, Some("压缩包内容已重新检查，原项目不再属于当前结果。" | "邮件附件已重新检查，原项目不再属于当前结果。")) {
        reason.map(str::to_owned)
    } else if count_complete && row["ruleResults"].as_array().is_none_or(|rules| rules.iter().any(|rule| rule["countComplete"] != true)) {
        let legacy = row["ruleResults"].as_array().is_some_and(|rules| rules.iter().any(|rule| {
            if rule["countComplete"] == true { return false; }
            let Some(id) = rule["ruleId"].as_str() else { return false; };
            if id.is_empty() { return request["content"]["type"] == "LegacyMatchedRows"; }
            request["selectedRules"].as_array().is_some_and(|selected| selected.iter().any(|rule| {
                rule["id"] == id && rule["condition"]["type"] == "LegacyMatchedRows"
            }))
        }));
        Some(if legacy { "词表规则的命中次数未确定，请重新检查。" }
            else { "部分规则的命中次数未确定，无法确认总次数，请重新检查。" }.into())
    } else if !partial && (coverage != "Complete" || !count_complete) {
        let mut message = reason_notice(reason, "内容读取或命中次数未完整。");
        if legacy_sheet { message.push_str(" 原值与显示值可能分别计数，合并后的命中次数未确定。"); }
        Some(message)
    } else if hits == 0 {
        let message = if row["isDirectory"] == true { "文件夹没有可检查的正文。" }
            else if provider == Some("名称条件") { "正文条件不适用，未读取正文。" }
            else if !body { "正文读取状态无法确认。" }
            else { match recheck {
                Some("Changed") => "文件已变化，重新检查后没有正文命中。",
                Some("Unavailable") => "无法确认文件是否变化，重新检查后没有正文命中。",
                _ => "没有正文命中。",
            }};
        no_hits = row["isDirectory"] == true || provider == Some("名称条件") || body;
        Some(message.into())
    } else if !body || !row["sourceHash"].as_str().is_some_and(hex) {
        Some("无法确认原文件内容。".into())
    } else if keyword && legacy_sheet {
        Some("旧表格记录缺少原值与显示值的可靠合并关系，关键词次数无法确认，请重新检查后导出。".into())
    } else {
        None
    };

    if let Some(mut status) = stop {
        let verified_zero = no_hits && complete_notice.is_none();
        if let Some(notice) = complete_notice { status.push(' '); status.push_str(&notice); }
        if reason.is_some_and(|reason| reason.contains(CLEANUP_WARNING)) && !status.contains(CLEANUP_WARNING) {
            status.push(' ');
            status.push_str(CLEANUP_WARNING);
        }
        return Ok(StandardFileState { read: false, incomplete: !verified_zero, verified_zero, statuses: vec![status] });
    }

    let incomplete = partial || legacy_sheet || complete_notice.is_some();
    let mut statuses = Vec::new();
    if partial { statuses.push(reason_notice(reason, "仅包含已读取范围内的命中，文件未完整读取。")); }
    if legacy_sheet { statuses.push("原值与显示值可能分别列出，合并后的命中次数未确定。".into()); }
    statuses.extend(complete_notice);
    if let Some(message) = match (recheck, keyword) {
        (Some("Changed"), true) => Some("文件已变化，以下统计来自重新检查。"),
        (Some("Changed"), false) => Some("文件已变化，以下为重新检查的内容。"),
        (Some("Unavailable"), true) => Some("无法确认文件是否变化，以下统计来自重新检查。"),
        (Some("Unavailable"), false) => Some("无法确认文件是否变化，以下为重新检查的内容。"),
        _ => None,
    } { statuses.push(message.into()); }
    Ok(StandardFileState { read: true, incomplete, verified_zero: false, statuses })
}

fn report_identity(value: &Value) -> &str {
    safe_identity(value.as_str().unwrap_or_default())
}

fn safe_identity(text: &str) -> &str {
    if text.trim().is_empty() { return "未知"; }
    if text.encode_utf16().count() > 256 || !text.chars().all(xml_character) {
        return "无法显示";
    }
    text
}

pub(super) fn origin_description(snapshot: &Snapshot, scope: i32, query: &super::result_query::Query,
    job: &Value, captured_at: DateTime<Utc>) -> Result<String> {
    let job_time = |field: &str| {
        let time = job[field].as_str().and_then(|value| DateTime::parse_from_rfc3339(value).ok())
            .map(|time| time.with_timezone(&Utc));
        let default_start = chrono::NaiveDate::from_ymd_opt(1, 1, 1).and_then(|date| date.and_hms_opt(0, 0, 0));
        time.filter(|time| field != "started" || Some(time.naive_utc()) != default_start)
            .map_or_else(|| "未知/尚未结束".into(), utc_label)
    };
    let scope_label = match scope {
        0 => "当前筛选", 1 => "全部当前视图", 2 => "已选项目", _ => return Err("未知导出范围".into()),
    };
    let view = match query.view() {
        "All" => "全部", "Found" => "已找到", "Undetermined" => "待确认", "Issues" => "有问题", _ => "兼容视图",
    };
    let mut origin = format!("来源任务：{}；范围：{scope_label}（{view}）；冻结记录边界：{}；任务开始：{}；任务结束：{}；导出范围捕获：{}。时间使用 UTC；文件逐项检查时间未单独记录，不能用修改时间或任务时间代替。",
        safe_identity(&snapshot.job), snapshot.boundary, job_time("started"), job_time("finished"), utc_label(captured_at));
    if query.has_marks() {
        let marks = query.mark_labels().collect::<Vec<_>>().join("、");
        let boundary = query.mark_boundary().ok_or("标记筛选报告缺少提交边界。")?;
        use std::fmt::Write as _;
        write!(origin, " 捕获时处理标记筛选：{marks}；标记提交边界：{boundary}。处理状态不是检查结论。")?;
    }
    Ok(origin)
}

fn describe_record(row: &Value) -> Result<String> {
    use std::fmt::Write as _;

    let sequence = count(row, "sequence")?;
    let hash = row["sourceHash"].as_str().filter(|value| hex(value)).unwrap_or("未知");
    let mut description = format!("来源记录：{}；记录序号：{sequence}；读取方式：{}；原记录源摘要 SHA-256：{hash}；布局标识：{}。",
        report_identity(&row["id"]), report_identity(&row["provider"]), report_identity(&row["scanLayoutIdentity"]));
    let selected = &row["selectedContentSource"];
    if selected["route"] == "rawDocumentParts-v1" {
        description.push_str("本记录选用压缩文档原始文字部件，不是转换后的正文，也不表示完整Deep覆盖。");
    }
    let filter = &selected["filter"];
    if !filter.is_null() {
        write!(description, "本记录选用IFilter明确正文块；模块CLSID：{}；模块SHA-256：{}；块布局SHA-256：{}。仅为保存身份，不证明当前可重开或全部内容已覆盖。",
            report_identity(&filter["filterClass"]), report_identity(&filter["moduleSha256"]), report_identity(&filter["outputSha256"]))?;
    }
    let converter = &selected["converter"];
    if !converter.is_null() {
        write!(description, "本记录选用外部转换器UTF-8输出；计划SHA-256：{}；资产清单SHA-256：{}；输出SHA-256：{}。仅为保存身份，不代表当前批准或完整提取。",
            report_identity(&converter["planSha256"]), report_identity(&converter["assetManifestSha256"]), report_identity(&converter["outputSha256"]))?;
    }
    let joint = &row["jointContentRejection"];
    if !joint.is_null() {
        write!(description, "联合拒绝保存摘要：{}；正文布局：{}；原始部件布局：{}。两份来源各自拒绝整个表达式，未重新读取当前文件，逐规则及计数不合并。",
            report_identity(&joint["sourceHash"]), report_identity(&joint["converted"]["layoutIdentity"]), report_identity(&joint["raw"]["layoutIdentity"]))?;
    }
    if !row["recheck"].is_null() {
        let from = count(&row["recheck"], "fromSequence")?;
        write!(description, "本条重新检查自记录序号 {from}。")?;
    }
    Ok(description)
}

fn text(output:&mut Output<'_>,line:&str)->Result<()>{
    output.write(line.as_bytes())?;output.write(b"\r\n")
}
fn quoted(v:&Value)->Result<String>{Ok(serde_json::to_string(v)?)}
fn write_report(mut output:Output<'_>,parent:&Path,snapshot:&Snapshot,request:&Value,format:Format,mut layout:Option<Layout>,cancel:&AtomicBool,
    source:&mut impl Source,mut progress:impl FnMut(u64,u64))->Result<Value>{
    require(format.report(),"报告格式无效")?;
    let mut roots=roots(request)?;
    let standard = layout.as_ref().is_some_and(|options| options.standard);
    let standard_xml = standard && layout.as_ref().is_some_and(Layout::xml_output);
    if standard {
        if let Some(root) = roots.first_mut().filter(|root| root["id"] == "") {
            root["name"] = json!("临时查找");
        }
    }
    let mut pager=Pager::new(snapshot);
    let structured=!matches!(format,Format::ReportText);
    let reader_text=matches!(format,Format::SourceJsonl);
    let context_lines=layout.as_ref().and_then(|options|options.context);
    let full=reader_text||context_lines.is_some();
    let styled_keywords=layout.as_ref().and_then(|options|options.keywords_by_file);
    let keyword=format.keywords()||styled_keywords.is_some();
    let configured=layout.as_ref().is_some_and(|options|options.keyword_configured);
    let include_annotations=layout.as_ref().is_some_and(|options|options.include_annotations);
    let mut annotation_boundary=snapshot.annotation_boundary;
    let summary_mode=matches!(format,Format::KeywordSummary)||styled_keywords==Some(false);
    let mut summary=super::report_keywords::Counts::new(configured);
    let mut ordinal_groups=super::report_keywords::OrdinalGroups::default();
    let mut files=0u64;let mut hits=0u64;let mut incomplete=0u64;let mut transferred=0u64;
    let mut rechecked_files=0u64;
    let mut latest_recheck=0u64;
    if !structured{output.bom()?;}
    loop{
        let (page,response)=pager.next(cancel,|request| {
            if include_annotations { source.annotation_page(request) } else { source.page(request) }
        })?;
        if pager.pages==1{
            let header=json!({"kind":"report","version":1,"total":page.total,"query":snapshot.query.request(&snapshot.job,Some(snapshot.boundary),None,50),
                "roots":roots,"contextOnly":!full&&!keyword,"historical":true,
                "selection":super::result_selection::description(snapshot.selected.as_ref()),
                "readerSource":full,"keywordGrouping":if keyword{Some("exact-actual-text")}else{None},
                "keywordScope":if matches!(format,Format::KeywordSummary){Some("summary")}else if keyword{Some("by-file")}else{None}});
            if let Some(layout)=layout.as_mut(){layout.begin(&mut output,&snapshot.job,snapshot.boundary)?;}
            else if structured{output.line(&header)?;}else{
                text(&mut output,"SearchTool 历史正文命中报告（含命中上下文，不是全文）")?;
                text(&mut output,&format!("任务：{}；快照边界：{}；项目：{}",snapshot.job,snapshot.boundary,page.total))?;
                text(&mut output,&format!("规则根（位序从0开始）：{}",quoted(&header["roots"])?))?;
                text(&mut output,&format!("查询：{}",quoted(&header["query"])?))?;
            }
        }
        let rows=response["items"].as_array().unwrap();
        let annotations=if include_annotations{
            super::result_annotations::for_export(rows,&mut annotation_boundary,|request|{
                cancelled(cancel)?;
                source.annotations(request)
            })?
        }else{Vec::new()};
        for (index,original) in rows.iter().enumerate(){
            cancelled(cancel)?;
            let mut display_path = String::new();
            if layout.is_some() {
                display_path.push_str(field(original,"path")?);
                if let Some(name)=original["archiveMember"]["entryName"].as_str().or(original["mailAttachment"]["name"].as_str()){
                    display_path.push_str(" › ");display_path.push_str(name);
                }
            }
            let invalid_xml_path = standard_xml && !display_path.chars().all(xml_character);
            if invalid_xml_path {
                display_path = display_path.chars().map(|ch| if xml_character(ch) { ch } else { '\u{fffd}' }).collect();
            }
            let (observation,completion_failure) = if invalid_xml_path { (None, None) }
                else { report_observation(original,request,source,cancel)? };
            let row=observation.as_ref().unwrap_or(original);
            let state = if standard { Some(standard_file_state(row, request, keyword,
                completion_failure.as_deref(), invalid_xml_path)?) } else { None };
            let (note,warning,read) = if let Some(state) = &state {
                ("", state.incomplete, state.read)
            } else {
                match coverage(row)? {
                    Coverage::Read{..} if keyword && spreadsheet_row(row) && !grouped_layout(row) =>
                        ("旧表格未确认合并关系，关键词次数无法确认",true,false),
                    Coverage::Skip(note,warning)=>(note,warning,false),
                    Coverage::Read{incomplete,note}=>(note,incomplete,true),
                }
            };
            let mut note=note.to_owned();
            let recheck_notice = if standard { "" } else { result_recheck::notice(row) };
            if !standard {
                if let Some(failure)=completion_failure.as_deref(){
                    note.push_str("；未能补全命中次数：");
                    note.push_str(failure);
                }
                if !recheck_notice.is_empty(){note.push_str("；");note.push_str(recheck_notice);}
            }
            if observation.is_some(){
                rechecked_files+=1;
                latest_recheck=latest_recheck.max(count(row,"sequence")?);
                if !standard {
                    let source_hash=row["sourceHash"].as_str().unwrap_or("未知");
                    let provider=row["provider"].as_str().unwrap_or("未知");
                    note.push_str(&format!("；原序号 {}，补查序号 {}，读取方式 {}，补查来源 SHA-256 {}，补查命中数 {}",
                        original["sequence"],row["sequence"],provider,source_hash,row["matchCount"]));
                }
            }
            if warning{incomplete+=1;}
            if let Some(layout)=layout.as_mut(){
                let show_status=warning||!read||observation.is_some()||!recheck_notice.is_empty();
                if styled_keywords.is_none() {
                    layout.file(&mut output,&display_path,(!layout.standard && show_status).then_some(&note))?;
                } else if !layout.standard && show_status {
                    layout.status(&mut output, &display_path, &note, false)?;
                }
                if let Some(entry)=annotations.get(index){
                    layout.annotation(&mut output,&display_path,entry,annotation_boundary.ok_or("标记提交边界缺失")?)?;
                }
                if let Some(state) = state {
                    layout.status(&mut output, &display_path, &describe_record(row)?, false)?;
                    for status in &state.statuses {
                        layout.status(&mut output, &display_path, status, state.verified_zero)?;
                    }
                }
            }else if structured{
                let mut entry=json!({"kind":"item","record":original,"status":note,"incomplete":warning,"evidenceRequested":read});
                if let Some(observation)=observation.as_ref(){
                    entry["observation"]=json!({"sequence":observation["sequence"],"provider":observation["provider"],
                        "sourceHash":observation["sourceHash"],"match":observation["match"],"coverage":observation["coverage"],
                        "matchCount":observation["matchCount"],"countComplete":observation["countComplete"],
                        "reason":observation["reason"],"recheck":observation["recheck"]});
                }
                output.line(&entry)?;
            }else{
                text(&mut output,"")?;
                text(&mut output,&format!("[{}] {} · {}",files+1,quoted(&original["name"])?,quoted(&original["path"])?))?;
                text(&mut output,&format!("状态：{}；原命中数：{}；覆盖：{}；计数完整：{}；待留意：{}",note,original["matchCount"],original["coverage"],original["countComplete"],warning))?;
                if !original["archiveMember"].is_null(){text(&mut output,&format!("压缩包成员：{}",quoted(&original["archiveMember"])?))?;}
                if !original["mailAttachment"].is_null(){text(&mut output,&format!("邮件附件：{}",quoted(&original["mailAttachment"])?))?;}
                if !original["reason"].is_null(){text(&mut output,&format!("原说明：{}",quoted(&original["reason"])?))?;}
                if !row["recheck"].is_null(){text(&mut output,&format!("复核：{}",quoted(&row["recheck"])?))?;}
            }
            if read{
                require(!roots.is_empty()&&field(row,"id")?.encode_utf16().count()<=256&&snapshot.job.encode_utf16().count()<=256,
                    "历史命中请求身份无效")?;
                let expected=count(row,"matchCount")?;
                let mut temporary=scratch(parent)?;
                let navigation=json!({"jobId":snapshot.job,"itemId":row["id"],"sequence":row["sequence"],
                    "expectedSourceHash":row["sourceHash"],"expectedProvider":row["provider"],"ruleId":null,
                    "cursor":null,"backward":false,"pageSize":16,"expectedLayoutHash":null,"currentRules":false});
                let receipt={
                    let mut writer=BufWriter::with_capacity(64*1024,&mut temporary);
                    let remaining=report_transfer::LIMIT-transferred;
                    let receipt=if keyword{source.terms(navigation,&mut writer,remaining.min(super::report_keywords::TRANSFER_LIMIT),cancel)?}
                        else{source.evidence(json!({"navigation":navigation,"includeSource":full}),&mut writer,remaining,cancel)?};
                    writer.flush()?;receipt
                };
                let bytes=count(&receipt,"length")?;
                require(bytes<=report_transfer::LIMIT-transferred&&temporary.metadata()?.len()==bytes,"历史证据暂存长度无效")?;
                transferred+=bytes;
                temporary.seek(SeekFrom::Start(0))?;
                require(sha256(&mut temporary,bytes)?.eq_ignore_ascii_case(field(&receipt,"sha256")?),"历史证据暂存摘要不一致")?;
                let alternatives=row["provider"]=="document:segments-v1";
                if keyword{
                    let mut classify=|words:&[&str]|source.ordinal_words(words);
                    let groups=if configured||standard{
                        Some((&mut ordinal_groups,&mut classify as &mut super::report_keywords::Classify<'_>))
                    }else{None};
                    let counts=super::report_keywords::verify(&mut temporary,expected,roots.len(),alternatives,configured,groups,cancel)?;
                    if summary_mode{summary.merge(&counts,cancel)?;}
                    else if let Some(layout)=layout.as_mut(){counts.emit_styled(&mut output,layout,&display_path,&roots,!warning,cancel)?;}
                    else{counts.emit(&mut output,Some(field(row,"id")?),cancel)?;}
                    hits=hits.checked_add(expected).ok_or("报告总命中数溢出")?;
                }else{
                let mut reader_source=if full{Some(super::report_source::VerifiedSource::read(&mut temporary,parent,expected,roots.len(),alternatives,cancel)?)}else{None};
                let start=if let Some(body)=reader_source.as_mut(){
                    if reader_text{body.emit(&mut output,field(row,"id")?,cancel)?;}
                    body.start
                }else{verify_evidence(&mut temporary,expected,roots.len(),alternatives,cancel)?};
                let mut context=match (context_lines,reader_source.as_mut()){
                    (Some(lines),Some(body))=>Some(body.context(super::report_source::LineEndings::for_row(request,&row["provider"])?,lines)),
                    _=>None,
                };
                temporary.seek(SeekFrom::Start(start))?;
                let mut reader=BufReader::with_capacity(64*1024,&mut temporary);let mut line=Vec::new();let mut emitted=0u64;
                while let Some(record)=next_record(&mut reader,&mut line)?{
                    cancelled(cancel)?;
                    if full&&(!record["source"].is_null()||!record["ranges"].is_null()){continue;}
                    require(record_valid(&record,roots.len(),alternatives)?.is_some(),"已确认命中段出现重置")?;
                    if let Some(layout)=layout.as_mut(){
                        if let Some(source)=context.as_mut(){layout.full_hit(&mut output,&display_path,&record,&roots,source,cancel)?;}
                        else{layout.hit(&mut output,&display_path,&record,&roots)?;}
                    }
                    else if structured{output.line(&json!({"kind":"hit","itemId":row["id"],"sequence":row["sequence"],"record":record}))?;}else{
                        text(&mut output,&format!("  命中 {} · UTF-16位置 {} · 长度 {} · 规则位掩码 {} · {}",
                            emitted+1,record["offset"],record["length"],record["roots"],quoted(&record["location"])?))?;
                        text(&mut output,&format!("  词语：{}；上下文起点：{}；上下文：{}",quoted(&record["word"])?,record["contextOffset"],quoted(&record["context"])?))?;
                        if !record["alternative"].is_null(){text(&mut output,&format!("  合并位置：{}",quoted(&record["alternative"])?))?;}
                    }
                    emitted+=1;
                }
                require(emitted==expected,"报告最终输出命中数不一致")?;
                hits=hits.checked_add(emitted).ok_or("报告总命中数溢出")?;
                }
            }
            files+=1;progress(files,page.total);
        }
        if pager.finished{break;}
    }
    cancelled(cancel)?;
    require(files==pager.rows,"报告结果总数不一致")?;
    if summary_mode {
        if let Some(layout)=layout.as_mut(){
            summary.emit_styled(&mut output,layout,"",&roots,incomplete==0,cancel)?;
            if layout.standard {
                let note = if incomplete == 0 { "未列出的配置词没有已确认命中。" } else { "未列出的配置词不能视为零次。" };
                layout.status(&mut output, "", &format!("范围内文件/条目 {files} 个，其中 {incomplete} 个未完整确认。{note}"), incomplete == 0 && hits == 0)?;
            }
        }
        else{summary.emit(&mut output,None,cancel)?;}
    }
    let footer=json!({"kind":"complete","rows":files,"hits":hits,"incomplete":incomplete,"boundary":snapshot.boundary});
    if let Some(layout)=&layout{layout.end(&mut output)?;}
    else if structured{output.line(&footer)?;}else{
        text(&mut output,"")?;text(&mut output,&format!("结束：{} 项，已核对命中 {} 处，{} 项需留意。",files,hits,incomplete))?;
    }
    let (bytes,sha)=output.finish()?;
    let mut receipt=json!({"jobId":snapshot.job,"boundary":snapshot.boundary,"rows":files,"pages":pager.pages,"hits":hits,
        "incomplete":incomplete,"evidenceBytes":transferred,"bytes":bytes,"sha256":sha,"format":format.extension(),"historicalReport":true,
        "readerSource":reader_text,"keywordReport":keyword});
    if rechecked_files>0{
        receipt["recheckedFiles"]=json!(rechecked_files);
        receipt["latestRecheckSequence"]=json!(latest_recheck);
    }
    if include_annotations{
        receipt["annotationBoundary"]=json!(annotation_boundary);
        receipt["annotationsIncluded"]=json!(true);
    }
    if let Some(layout)=layout{
        if let Some(lines)=layout.context{receipt["contextLines"]=json!(lines);}
        if let Some(by_file)=layout.keywords_by_file{
            receipt["keywordByFile"]=json!(by_file);
            receipt["keywordConfigured"]=json!(layout.keyword_configured);
        }
        else{receipt["reportColumns"]=json!(layout.mask);}
    }
    Ok(receipt)
}
pub(super) fn export(dest:Destination,snapshot:&Snapshot,request:&Value,format:Format,layout:Option<Layout>,cancel:&AtomicBool,peer:&mut Peer,progress:impl FnMut(u64,u64))->Result<Value>{
    result_export::publish(dest,cancel,|file,parent|write_report(Output::new(file)?,parent,snapshot,request,format,layout,cancel,peer,progress))
}

pub(super) fn clipboard(text: &mut String, data: &Path, snapshot: &Snapshot, request: &Value, format: Format,
    layout: Option<Layout>, cancel: &AtomicBool, peer: &mut Peer, progress: impl FnMut(u64,u64)) -> Result<Value> {
    require(matches!(format, Format::Styled(_)) && layout.is_some(), "所选报告格式不能复制到剪贴板。")?;
    let scratch = super::profile_copy::DirectoryBinding::open(data)?;
    write_report(Output::clipboard(text)?, &scratch.path, snapshot, request, format, layout, cancel, peer, progress)
}
