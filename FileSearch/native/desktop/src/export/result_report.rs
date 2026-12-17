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

#[cfg(test)]
mod tests{
    use super::*;
    use crate::{result_query::{Draft,Query},search_scope::Policy};
    use std::{fs,io::Cursor,path::PathBuf,sync::atomic::Ordering};
    struct Fixture(PathBuf);
    impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
    fn fixture()->(PathBuf,Fixture){
        let base=PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").expect("isolated build target"));
        let path=base.join(format!("fs-report-{}-{}",std::process::id(),SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()));
        fs::create_dir(&path).unwrap();(path.clone(),Fixture(path))
    }
    fn reset()->Value{json!({"reset":true,"offset":0,"length":0,"roots":0,"word":null,"contextOffset":0,
        "context":null,"alternative":null,"location":null,"source":null,"ranges":null})}
    fn hit(offset:u64,word:&str,context:&str,start:u64,mask:u64)->Value{
        json!({"reset":false,"offset":offset,"length":word.encode_utf16().count(),"roots":mask,"word":word,
            "contextOffset":start,"context":context,"location":null,"alternative":null,"source":null,"ranges":null})
    }
    fn serialize(records:&[Value])->Vec<u8>{
        let mut bytes=Vec::new();
        for v in records{serde_json::to_writer(&mut bytes,v).unwrap();bytes.push(b'\n');}bytes
    }
    fn first()->Vec<Value>{
        let mut a=hit(10,"命中","前😀命中后",7,1);
        a["location"]=json!("Sheet 1");
        a["alternative"]=json!({"offset":30,"length":1,"roots":2,"word":"另","contextOffset":30,"context":"另","location":"原值"});
        vec![reset(),hit(0,"旧","旧",0,1),reset(),a,hit(20,"😀","😀",20,3)]
    }
    #[test]fn reset_and_utf16_alternatives_are_validated(){
        let (root,_fixture)=fixture();let cancel=AtomicBool::new(false);
        let records=first();let bytes=serialize(&records);
        let mut file=scratch(&root).unwrap();file.write_all(&bytes).unwrap();
        let start=verify_evidence(&mut file,2,2,true,&cancel).unwrap();
        assert_eq!(start,serialize(&records[..3]).len() as u64);
        assert!(verify_evidence(&mut file,3,2,true,&cancel).is_err());
        assert!(verify_evidence(&mut file,2,2,false,&cancel).is_err());
        for change in ["word","root","overlap","reset","order","missing","source"]{
            let mut bad=records.clone();
            match change{
                "word"=>bad[3]["offset"]=json!(9),
                "root"=>bad[3]["roots"]=json!(4),
                "overlap"=>bad[3]["alternative"]["offset"]=json!(10),
                "reset"=>bad[2]["word"]=json!("bad"),
                "order"=>bad[4]=bad[3].clone(),
                "missing"=>{bad.remove(0);},
                "source"=>bad[3]["source"]=json!("YQ=="),
                _=>unreachable!()
            }
            file.set_len(0).unwrap();file.seek(SeekFrom::Start(0)).unwrap();file.write_all(&serialize(&bad)).unwrap();
            assert!(verify_evidence(&mut file,2,2,true,&cancel).is_err(),"{change}");
        }
    }
    fn request()->Value{json!({"content":{"type":"Words","words":["命中"]},"selectedRules":[{"id":"rule-a","name":"原规则"}]})}
    fn snapshot()->Snapshot{Snapshot{job:"report-job".into(),boundary:100,total:Some(53),selected:None,ordered:None,annotation_boundary:None,
        query:Query::parse(Draft{sort:6,..Default::default()}).unwrap()}}
    fn row(n:u64)->Value{
        let mut v=json!({"id":format!("record-{n}"),"jobId":"report-job","path":format!(r"C:\fixture\file-{n}.txt"),
            "name":format!("文件-{n}.txt"),"sequence":n,"size":100,"match":"NotMatched","coverage":"Complete","matchCount":0,
            "countComplete":true,"provider":"text","sourceHash":"A".repeat(64),"extension":".txt","reason":null,
            "ruleResults":[{"ruleId":"","match":"NotMatched","matchCount":0,"countComplete":true},{"ruleId":"rule-a","match":"NotMatched","matchCount":0,"countComplete":true}]});
        if n==1{
            v["provider"]=json!("document:segments-v1");v["extension"]=json!(".xlsx");v["scanLayoutIdentity"]=json!("v2:fixture");
            v["path"]=json!(r"C:\fixture\book.xlsx");v["match"]=json!("Matched");v["matchCount"]=json!(2);
        }else if n==51{
            v["match"]=json!("Matched");v["matchCount"]=json!(1);v["coverage"]=json!("Partial");v["countComplete"]=json!(false);
            v["ruleResults"][0]["countComplete"]=json!(false);v["reason"]=json!("读取部分内容");
            v["path"]=json!(r"C:\fixture\message.eml");v["mailAttachment"]=json!({"messagePath":v["path"],"name":"附件.txt","partIndex":1,"decodedSize":100,"messageSha256":"B".repeat(64)});
        }else if n==53{
            v["deferredSearch"]=json!({"fixture":true});v["coverage"]=json!("Deferred");v["countComplete"]=json!(false);
        }
        v
    }
    struct Fake{calls:usize,fault:bool,cancel_after_first:bool}
    impl Source for Fake{
        fn page(&mut self,request:Value)->Result<Value>{
            assert_eq!(request["boundary"],100);assert_eq!(request["jobId"],"report-job");assert_eq!(request["sort"],"sequence");
            let (first,last,next)=if request["cursor"].is_null(){(1,50,Some("next"))}else{
                assert_eq!(request["cursor"],"next");(51,53,None)};
            Ok(json!({"boundary":100,"total":53,"items":(first..=last).map(row).collect::<Vec<_>>(),"nextCursor":next}))
        }
        fn evidence(&mut self,request:Value,mut output:&mut dyn Write,maximum:u64,cancel:&AtomicBool)->Result<Value>{
            self.calls+=1;
            assert_eq!(request["includeSource"],false);let nav=&request["navigation"];
            assert_eq!(nav["currentRules"],false);assert_eq!(nav["expectedSourceHash"],"A".repeat(64));assert_eq!(nav["jobId"],"report-job");
            let records=if self.calls==1{
                assert_eq!(nav["sequence"],1);assert_eq!(nav["itemId"],"record-1");first()
            }else{
                assert_eq!(nav["sequence"],51);assert_eq!(nav["itemId"],"record-51");
                if self.fault{vec![reset()]}else{vec![reset(),hit(5,"😀","😀",5,2)]}
            };
            let bytes=serialize(&records);
            let wire=report_transfer::tests::wire(&bytes,"fixture");
            let result=report_transfer::receive(&mut Cursor::new(wire),"fixture",&mut output,maximum,cancel);
            if self.cancel_after_first{cancel.store(true,Ordering::Release);}
            result
        }
    }
    #[test]
    fn report_uses_the_same_frozen_advanced_filters_as_its_header() {
        use super::super::result_query::{Advanced,Range,TextFilter};
        struct Filtered(Fake);
        impl Source for Filtered {
            fn page(&mut self,request:Value)->Result<Value> {
                assert_eq!(request["ruleIds"],json!(["rule-a"]));
                assert_eq!(request["range"]["minimumBytes"],32);
                assert_eq!(request["textFilters"][0]["terms"],json!(["报告"]));
                Ok(json!({"boundary":100,"total":1,"items":[row(1)],"nextCursor":null}))
            }
            fn evidence(&mut self,request:Value,output:&mut dyn Write,maximum:u64,cancel:&AtomicBool)->Result<Value> {
                self.0.evidence(request,output,maximum,cancel)
            }
        }
        let (root,_fixture)=fixture();let folder=result_export::qa_directory(&root).unwrap();
        let cancel=AtomicBool::new(false);let mut snap=snapshot();snap.total=Some(1);
        snap.query=Query::parse(Draft {view:1,sort:6,advanced:Advanced {rule_ids:vec!["rule-a".into()],
            range:Some(Range {minimum_bytes:Some(32),..Default::default()}),
            text_filters:vec![TextFilter {field:"Name".into(),relation:"All".into(),terms:vec!["报告".into()]}]},..Default::default()}).unwrap();
        let target=result_export::destination(&root,&Policy::Qa,folder.to_str().unwrap(),"filtered.jsonl",Format::ReportJsonl).unwrap();
        let mut source=Filtered(Fake{calls:0,fault:false,cancel_after_first:false});
        let receipt=result_export::publish(target,&cancel,|file,parent|write_report(Output::new(file)?,parent,&snap,&request(),Format::ReportJsonl,None,&cancel,&mut source,|_,_|{})).unwrap();
        assert_eq!(receipt["rows"],1);
        let contents=fs::read_to_string(folder.join("filtered.jsonl")).unwrap();
        let header:Value=serde_json::from_str(contents.lines().next().unwrap()).unwrap();
        assert_eq!(header["query"]["ruleIds"],json!(["rule-a"]));
        assert_eq!(header["query"]["range"]["minimumBytes"],32);
        assert_eq!(header["query"]["textFilters"][0]["terms"],json!(["报告"]));
    }
    fn run(root:&Path,format:Format,name:&str,source:&mut Fake,cancel:&AtomicBool)->Result<Value>{
        let folder=result_export::qa_directory(root)?;
        let destination=result_export::destination(root,&Policy::Qa,folder.to_str().unwrap(),name,format)?;
        result_export::publish(destination,cancel,|file,parent|write_report(Output::new(file)?,parent,&snapshot(),&request(),format,None,cancel,source,|_,_|{}))
    }
    #[test]
    fn styled_reports_project_fields_and_escape_the_existing_verified_stream(){
        use super::super::report_layout::Style;
        let (root,_fixture)=fixture();
        let folder=result_export::qa_directory(&root).unwrap();
        let cancel=AtomicBool::new(false);
        for (style,expected) in [
            (Style::Grouped,"命中文字：命中"),
            (Style::Csv,"\"命中文字\",\"匹配规则\",\"状态\""),
            (Style::Tsv,"\"命中文字\"\t\"匹配规则\"\t\"状态\""),
            (Style::Xml,"<Word>命中</Word><Rules>临时查找条件</Rules>"),
            (Style::Html,"<td>命中</td><td>临时查找条件</td>"),
        ] {
            let format=Format::Styled(style);
            let file_name=format!("styled.{}",format.extension());
            let destination=result_export::destination(&root,&Policy::Qa,folder.to_str().unwrap(),&file_name,format).unwrap();
            let layout=Layout::new(style,4|16,"=<示例>&").unwrap();
            let mut source=Fake{calls:0,fault:false,cancel_after_first:false};
            let receipt=result_export::publish(destination,&cancel,|file,parent|
                write_report(Output::new(file)?,parent,&snapshot(),&request(),format,Some(layout),&cancel,&mut source,|_,_|{})).unwrap();
            let text=fs::read_to_string(folder.join(file_name)).unwrap();
            assert_eq!(receipt["reportColumns"],20);
            assert_eq!(receipt["hits"],3);
            assert_eq!(source.calls,2);
            assert!(text.contains(expected));
            assert!(!text.contains(r"C:\fixture")&&!text.contains("另一种显示")&&!text.contains("命中摘录"));
            match style {
                Style::Csv|Style::Tsv=>assert!(text.contains("\"'=<示例>&\"")),
                Style::Xml|Style::Html=>assert!(text.contains("=&lt;示例&gt;&amp;")),
                Style::Grouped=>assert!(text.contains("=<示例>&")),
            }
        }
        assert!(Layout::new(Style::Html,0,"").is_err());
        let format=Format::Styled(Style::Xml);
        let destination=result_export::destination(&root,&Policy::Qa,folder.to_str().unwrap(),"invalid.xml",format).unwrap();
        let mut source=Fake{calls:0,fault:false,cancel_after_first:false};
        let layout=Layout::new(Style::Xml,1,"invalid\u{1}").unwrap();
        assert!(result_export::publish(destination,&cancel,|file,parent|
            write_report(Output::new(file)?,parent,&snapshot(),&request(),format,Some(layout),&cancel,&mut source,|_,_|{})).is_err());
        assert!(!folder.join("invalid.xml").exists());
        assert!(!fs::read_dir(folder).unwrap().any(|entry|entry.unwrap().path().extension().is_some_and(|extension|extension=="tmp")));
    }
    #[test]
    fn standard_reports_match_grouping_and_html_escaping_in_saved_files_and_clipboard() {
        use super::super::report_layout::Style;

        let (root, _fixture) = fixture();
        let record = hit(0, "命中", "=一+\r\n<>&'😀", 0, 1);
        let mut with_alternative = record.clone();
        with_alternative["alternative"] = json!({"offset":40,"word":"替代","context":"替代","roots":1,"location":null});
        let roots = [json!({"name":"规则"})];
        let render = |style, mut output: Output<'_>| -> Result<()> {
            let mut layout = Layout::new(style, 4 | 8 | 32, "=<标题> + '😀'")?;
            layout.standard = true;
            layout.origin = Some("来源".into());
            layout.begin(&mut output, "job", 5)?;
            layout.file(&mut output, r"C:\fixture\report.txt", None)?;
            layout.status(&mut output, r"C:\fixture\report.txt", "查找状态", false)?;
            layout.hit(&mut output, r"C:\fixture\report.txt", &record, &roots)?;
            layout.hit(&mut output, r"C:\fixture\report.txt", &with_alternative, &roots)?;
            layout.end(&mut output)?;
            output.finish()?;
            Ok(())
        };
        for style in [Style::Grouped, Style::Html, Style::Xml] {
            let path = root.join(format!("standard.{}", style.extension()));
            let file = File::create(&path).unwrap();
            render(style, Output::new(&file).unwrap()).unwrap();
            let mut clipboard = String::new();
            render(style, Output::clipboard(&mut clipboard).unwrap()).unwrap();
            assert_eq!(fs::read_to_string(path).unwrap(), format!("\u{feff}{clipboard}"));
            match style {
                Style::Grouped => {
                    assert!(clipboard.contains("\nC:\\fixture\\report.txt\r\n查找状态\n\r\n"));
                    assert!(clipboard.contains("命中文字：命中\n命中摘录：=一+\r\n<>&'😀\n另一种显示：\n\r\n"));
                    assert!(clipboard.contains("另一种显示：字符位置 41\n替代\n替代\n规则\n\r\n"));
                }
                Style::Html => {
                    assert!(clipboard.contains("margin:24px") && clipboard.contains("padding:6px;vertical-align:top"));
                    assert!(clipboard.contains("<h1>=&lt;&#x6807;&#x9898;&gt; &#x2B; &#x27;&#x1F600;&#x27;</h1>"));
                    assert!(clipboard.contains("<td>=&#x4E00;&#x2B;&#xD;&#xA;&lt;&gt;&amp;&#x27;&#x1F600;</td>"));
                }
                Style::Xml => assert!(clipboard.contains("<Alternative>字符位置 41\n替代\n替代\n规则</Alternative>")),
                _ => unreachable!(),
            }
        }
        let mut invalid = Layout::new(Style::Xml, 1, "报告\u{fffe}").unwrap();
        invalid.standard = true;
        assert_eq!(invalid.validate_title().unwrap_err().to_string(), "报告标题含有 XML 不支持的字符，请修改后重试。");
        let mut keywords = Layout::keywords(Style::Grouped, true, true, "").unwrap();
        keywords.standard = true;
        let mut text = String::new();
        let mut output = Output::clipboard(&mut text).unwrap();
        keywords.begin(&mut output, "job", 5).unwrap();
        output.finish().unwrap();
        assert!(text.starts_with("按文件关键词报告\n仅列出"));
        assert!(text.contains("行类型：文件/报告状态\n状态：任务 job · 快照边界 5\n\r\n"));
    }

    #[test]
    fn standard_reports_keep_frozen_source_and_status_separate_from_hits() {
        use super::super::report_layout::Style;

        let (root, _fixture) = fixture();
        let cancel = AtomicBool::new(false);
        let format = Format::Styled(Style::Xml);
        let mut detail = Layout::new(Style::Xml, 4, "").unwrap();
        detail.standard = true;
        let snapshot = snapshot();
        let mut query = Query::parse(Draft { view: 1, marks: [false, true, true, false], ..Draft::default() }).unwrap();
        query.use_mark_boundary(Some(0));
        let job = json!({"started":"2026-12-08T23:01:02.123456+08:00","finished":"2026-12-08T23:02:00+08:00"});
        let captured_at = "2026-12-09T00:00:01.234567890+08:00".parse::<DateTime<Utc>>().unwrap();
        let origin = origin_description(&snapshot, 2, &query, &job, captured_at).unwrap();
        assert_eq!(origin, "来源任务：report-job；范围：已选项目（已找到）；冻结记录边界：100；任务开始：2026-12-08T15:01:02.1234560+00:00；任务结束：2026-12-08T15:02:00.0000000+00:00；导出范围捕获：2026-12-08T16:00:01.2345678+00:00。时间使用 UTC；文件逐项检查时间未单独记录，不能用修改时间或任务时间代替。 捕获时处理标记筛选：待处理、已查看；标记提交边界：0。处理状态不是检查结论。");
        let all = origin_description(&snapshot, 1, &query.without_filters(), &json!({"started":"0001-01-01T00:00:00+00:00"}), captured_at).unwrap();
        assert!(all.contains("范围：全部当前视图（已找到）；冻结记录边界：100；任务开始：未知/尚未结束；任务结束：未知/尚未结束；"));
        assert!(!all.contains("捕获时处理标记筛选"));
        detail.origin = Some(origin.clone());
        let mut source = Fake { calls: 0, fault: false, cancel_after_first: false };
        let mut xml = String::new();
        let receipt = write_report(Output::clipboard(&mut xml).unwrap(), &root, &snapshot, &request(), format,
            Some(detail), &cancel, &mut source, |_, _| {}).unwrap();
        assert!(xml.contains(&format!("<origin>{origin}</origin>")));
        assert_eq!(receipt["hits"], 3);
        assert_eq!(xml.matches("<status>来源记录：").count(), 53);
        assert!(xml.contains(&format!("来源记录：record-1；记录序号：1；读取方式：document:segments-v1；原记录源摘要 SHA-256：{}；布局标识：v2:fixture。\n位置：C:\\fixture\\book.xlsx", "A".repeat(64))));
        assert!(xml.contains("<Word>命中</Word>"));
        assert!(!xml.contains("<Path>"));

        for (configured, count_kind) in [(true, "配置词合计"), (false, "实际文字合计")] {
            let mut keywords = Layout::keywords(Style::Xml, false, configured, "").unwrap();
            keywords.standard = true;
            keywords.origin = Some(origin.clone());
            let mut source = Extended { calls: 0, mode: Format::KeywordSummary, fault: "configured-fixture" };
            let mut xml = String::new();
            let receipt = write_report(Output::clipboard(&mut xml).unwrap(), &root, &snapshot, &request(), format,
                Some(keywords), &cancel, &mut source, |_, _| {}).unwrap();
            assert!(xml.contains(&format!("<rowKind>文件/报告状态</rowKind><actualText></actualText><count></count><fileCount></fileCount><status>{origin}</status>")));
            assert_eq!(receipt["keywordConfigured"], configured);
            assert_eq!(receipt["hits"], 3);
            assert_eq!(xml.matches("<status>来源记录：").count(), 53);
            assert!(xml.contains(&format!("<rowKind>{count_kind}</rowKind>")));
            assert!(xml.contains("<condition>文字；不区分大小写</condition>"));
            if !configured {
                let needle = xml.lines().filter(|line| line.contains("<actualText>Needle</actualText>")).collect::<Vec<_>>();
                assert_eq!(needle.len(), 3);
                assert!(needle[0].contains("<rowKind>实际文字合计</rowKind><actualText>Needle</actualText><count>1</count><fileCount>1</fileCount>"));
                for source in &needle[1..] {
                    assert!(source.contains("<configuredTerm>nEeDlE</configuredTerm>"));
                    assert!(source.contains("<rowKind>配置词来源（可重叠）</rowKind><actualText>Needle</actualText><count>1</count><fileCount>1</fileCount>"));
                }
                let uppercase = xml.lines().find(|line| line.contains("<actualText>NEEDLE</actualText>") &&
                    line.contains("<rowKind>配置词来源（可重叠）</rowKind>")).unwrap();
                assert!(uppercase.contains("<configuredTerm>NEEDLE</configuredTerm>"));
            }
            assert!(xml.contains("<rowKind>文件/报告状态</rowKind><actualText></actualText><count>0</count><fileCount>0</fileCount><status>没有正文命中。</status>"));
            assert!(xml.contains("范围内文件/条目 53 个，其中 2 个未完整确认。未列出的配置词不能视为零次。"));
        }
    }

    #[test]
    fn standard_keyword_reports_only_write_zero_for_confirmed_records() {
        use super::super::report_layout::Style;

        struct StatusSource(Vec<Value>);
        impl Source for StatusSource {
            fn page(&mut self, _: Value) -> Result<Value> {
                Ok(json!({"boundary":100,"total":self.0.len(),"items":self.0,"nextCursor":null}))
            }
            fn evidence(&mut self, _: Value, _: &mut dyn Write, _: u64, _: &AtomicBool) -> Result<Value> {
                panic!("a report status must not read hit evidence")
            }
        }

        let (root, _fixture) = fixture();
        let mut rows = (2..=10).map(row).collect::<Vec<_>>();
        rows[0]["reason"] = json!(" ");
        rows[1]["provider"] = json!("名称条件");
        rows[2]["provider"] = json!("文件校验");
        rows[3]["ruleResults"][1]["countComplete"] = json!(false);
        rows[4]["reason"] = json!(CLEANUP_WARNING);
        rows[5]["coverage"] = json!("Unreadable");
        rows[5]["reason"] = json!("文件暂时无权访问。");
        rows[6]["path"] = json!("C:\\fixture\\old\u{1}.txt");
        rows[7]["coverage"] = json!("Excluded");
        let retired = "邮件附件已重新检查，原项目不再属于当前结果。";
        rows[7]["reason"] = json!(retired);
        rows[8]["isDirectory"] = json!(true);
        let checks = [
            (0, true, "没有正文命中。"),
            (1, true, "正文条件不适用，未读取正文。"),
            (2, false, "正文读取状态无法确认。"),
            (3, false, "词表规则的命中次数未确定，请重新检查。"),
            (4, false, "没有正文命中。 文件检查有提示。 临时加密快照未能确认清理，请检查系统临时目录。"),
            (5, false, "内容读取或命中次数未完整。 文件暂时无权访问。"),
            (6, false, "文件位置包含 XML 不支持的字符，未输出该文件内容。"),
            (7, false, retired),
            (8, true, "文件夹没有可检查的正文。"),
        ];

        let mut snapshot = snapshot();
        snapshot.total = Some(rows.len() as u64);
        let mut request = request();
        request["selectedRules"][0]["condition"] = json!({"type":"LegacyMatchedRows"});
        let mut source = StatusSource(rows);
        let mut layout = Layout::keywords(Style::Xml, false, false, "").unwrap();
        layout.standard = true;
        let mut xml = String::new();
        let receipt = write_report(Output::clipboard(&mut xml).unwrap(), &root, &snapshot, &request,
            Format::Styled(Style::Xml), Some(layout), &AtomicBool::new(false), &mut source, |_, _| {}).unwrap();
        assert_eq!(receipt["rows"], 9);
        assert_eq!(receipt["hits"], 0);
        assert_eq!(receipt["incomplete"], 6);
        assert_eq!(xml.matches("<status>来源记录：").count(), 9);
        for (index, verified, status) in checks {
            let path = if index == 6 { "C:\\fixture\\old�.txt" } else { source.0[index]["path"].as_str().unwrap() };
            let count = if verified { "0" } else { "" };
            assert!(xml.contains(&format!("<path>{path}</path><rule></rule><configuredTerm></configuredTerm><condition></condition><rowKind>文件/报告状态</rowKind><actualText></actualText><count>{count}</count><fileCount>{count}</fileCount><status>{status}</status>")), "{status}");
        }
        assert!(xml.contains("<count></count><fileCount></fileCount><status>范围内文件/条目 9 个，其中 6 个未完整确认。未列出的配置词不能视为零次。</status>"));
    }

    #[test]
    fn standard_reports_export_original_annotation_fields_and_line_endings() {
        use super::super::report_layout::Style;

        struct AnnotatedRows<'a> { note: &'a str }
        impl Source for AnnotatedRows<'_> {
            fn page(&mut self, _: Value) -> Result<Value> { panic!("expected frozen annotation sources") }
            fn evidence(&mut self, _: Value, _: &mut dyn Write, _: u64, _: &AtomicBool) -> Result<Value> {
                panic!("the unhit rows have no hit evidence")
            }
            fn annotation_page(&mut self, _: Value) -> Result<Value> {
                let mut rows = [row(2), row(3)];
                rows[1]["sourceHash"] = Value::Null;
                for item in &mut rows { item["annotationSourceIdentity"] = json!("B".repeat(64)); }
                Ok(json!({"boundary":100,"total":2,"items":rows,"nextCursor":null}))
            }
            fn annotations(&mut self, request: Value) -> Result<Value> {
                assert_eq!(request["boundary"], 9);
                let items = request["items"].as_array().unwrap();
                let source = "B".repeat(64);
                let hash = "A".repeat(64);
                let note = json!({"key":items[0],"sourceIdentity":source,"sourceHash":hash,"revision":7,
                    "mark":"Todo","note":self.note,"updatedAt":"2026-12-09T01:02:03.0040056+08:00"});
                Ok(json!({"boundary":9,"items":[
                    {"key":items[0],"sourceIdentity":source,"sourceHash":hash,"annotation":note},
                    {"key":items[1],"sourceIdentity":source,"sourceHash":null,"annotation":null}]}))
            }
        }

        let (root, _fixture) = fixture();
        let mut snapshot = snapshot();
        snapshot.total = Some(2);
        snapshot.annotation_boundary = Some(9);
        let cancel = AtomicBool::new(false);
        let mut source = AnnotatedRows { note: "=备注 <甲>&\r\n第二行\r末行\n完" };
        let mut xml = String::new();
        let mut layout = Layout::new(Style::Xml, 4, "").unwrap().with_annotations(true);
        layout.standard = true;
        let receipt = write_report(Output::clipboard(&mut xml).unwrap(), &root, &snapshot, &request(),
            Format::Styled(Style::Xml), Some(layout), &cancel, &mut source, |_, _| {}).unwrap();
        assert_eq!(receipt["annotationBoundary"], 9);
        assert_eq!(receipt["hits"], 0);
        let notice = "仅适用于原扫描观察，不代表当前文件或报告中重新检查的内容已查看；不改变检查结论。";
        for (sequence, mark, note, revision, source_hash, updated) in [
            (2, "待处理", "=备注 &lt;甲&gt;&amp;&#xD;\n第二行&#xD;末行\n完", 7, "A".repeat(64), "2026-12-08T17:02:03.0040056+00:00"),
            (3, "未标记", "", 0, "未知".into(), ""),
        ] {
            assert!(xml.contains(&format!("<annotation><path>C:\\fixture\\file-{sequence}.txt</path><mark>{mark}</mark><note>{note}</note><recordSequence>{sequence}</recordSequence><revision>{revision}</revision><commitBoundary>9</commitBoundary><sourceIdentity>{}</sourceIdentity><sourceHash>{source_hash}</sourceHash><updatedUtc>{updated}</updatedUtc><notice>{notice}</notice></annotation>", "B".repeat(64))));
        }
        assert!(!xml.contains("<description>"));

        let mut grouped = String::new();
        let mut layout = Layout::new(Style::Grouped, 4, "").unwrap().with_annotations(true);
        layout.standard = true;
        write_report(Output::clipboard(&mut grouped).unwrap(), &root, &snapshot, &request(),
            Format::Styled(Style::Grouped), Some(layout), &cancel, &mut source, |_, _| {}).unwrap();
        assert!(grouped.contains(&format!("标记更新时间 UTC：2026-12-08T17:02:03.0040056+00:00。\n{notice}\n备注原文：\n{}", source.note)));
        assert!(grouped.contains("备注原文：（空）"));

        source.note = "需要其他格式\u{fffe}";
        let format = Format::Styled(Style::Xml);
        let folder = result_export::qa_directory(&root).unwrap();
        let destination = result_export::destination(&root, &Policy::Qa, folder.to_str().unwrap(), "annotation.xml", format).unwrap();
        let mut layout = Layout::new(Style::Xml, 4, "").unwrap().with_annotations(true);
        layout.standard = true;
        let error = result_export::publish(destination, &cancel, |file, parent| {
            write_report(Output::new(file)?, parent, &snapshot, &request(), format, Some(layout), &cancel, &mut source, |_, _| {})
        }).unwrap_err();
        assert_eq!(error.to_string(), "备注含 XML 不支持的字符，请选择其他报告格式；原备注未修改。");
        assert!(!folder.join("annotation.xml").exists());
        assert_eq!(source.note, "需要其他格式\u{fffe}");
    }
    fn success(root:&Path)->Vec<Value>{
        let cancel=AtomicBool::new(false);let mut results=Vec::new();
        for (name,format) in [("历史命中.txt",Format::ReportText),("历史命中.jsonl",Format::ReportJsonl)]{
            let mut source=Fake{calls:0,fault:false,cancel_after_first:false};
            let receipt=run(root,format,name,&mut source,&cancel).unwrap();
            assert_eq!(source.calls,2);assert_eq!(receipt["rows"],53);assert_eq!(receipt["hits"],3);
            assert_eq!(receipt["incomplete"],2);assert_eq!(receipt["pages"],2);
            let bytes=fs::read(root.join("exports").join(name)).unwrap();
            assert_eq!(receipt["sha256"],sha256(bytes.as_slice(),bytes.len() as u64).unwrap());
            let text=String::from_utf8(bytes).unwrap();
            assert!(!text.contains("\"旧\""));assert!(text.contains("命中"));assert!(text.contains("😀"));assert!(text.contains("附件.txt"));
            results.push(receipt);
        }
        assert_eq!(fs::read_dir(root.join("exports")).unwrap().count(),2);
        results
    }
    fn source_records(second:bool)->Vec<Value>{
        use base64::{engine::general_purpose::STANDARD,Engine};
        let source=|units:&[u16]|{
            let bytes=units.iter().flat_map(|u|u.to_le_bytes()).collect::<Vec<_>>();
            let mut record=reset();record["reset"]=json!(false);record["source"]=json!(STANDARD.encode(bytes));record
        };
        let range=|ranges:Value|{
            let mut record=reset();record["reset"]=json!(false);record["ranges"]=ranges;record
        };
        if second{
            let units="12345😀尾".encode_utf16().collect::<Vec<_>>();
            return vec![reset(),range(json!([])),source(&units[..6]),source(&units[6..]),hit(5,"😀","😀",5,2)];
        }
        let mut units=vec![b'x' as u16;8200];
        let phrase="前😀命中后".encode_utf16().collect::<Vec<_>>();
        units[7..7+phrase.len()].copy_from_slice(&phrase);
        units[20..22].copy_from_slice(&[0xD83D,0xDE00]);units[30]='另' as u16;
        units[8191..8193].copy_from_slice(&[0xD83D,0xDE00]);
        let mut result=vec![reset(),range(json!([{"offset":0,"length":1}])),source(&['旧' as u16]),hit(0,"旧","旧",0,1),
            reset(),range(json!([{"offset":0,"length":24},{"offset":30,"length":8170}])),source(&units[..8192]),source(&units[8192..])];
        result.extend(first().into_iter().skip(3));result
    }
    fn term_record(kind:&str)->Value{
        json!({"kind":kind,"slot":-1,"definition":null,"position":null,"offset":0,"length":0,"roots":0,"word":null,"version":1})
    }
    fn configured(slot:u64,word:&str)->Value{
        let mut v=term_record("definition");
        v["slot"]=json!(slot);v["definition"]=json!({"text":word,"kind":"literal","matchCase":true,"wholeWords":false,
            "maximumEdits":null,"legacyLikeProfile":null,"visualExpression":null,"referenceCaseExpression":null,
            "legacyLineLength":null,"firstLine":null,"lastLine":null});v
    }
    fn physical(slot:u64,offset:u64,word:&str,roots:u64)->Value{
        let mut v=term_record("term");
        v["slot"]=json!(slot);v["offset"]=json!(offset);v["length"]=json!(word.encode_utf16().count());
        v["word"]=json!(word);v["roots"]=json!(roots);v
    }
    fn position_record(hit:Value)->Value{
        let mut v=term_record("position");v["position"]=hit;v
    }
    fn term_records(second:bool)->Vec<Value>{
        if second{return vec![term_record("reset"),configured(2,"😀"),physical(2,5,"😀",2),position_record(hit(5,"😀","😀",5,2))];}
        // Same actual word occurs at two logical positions; the first
        // also has an alternative at a later physical position. Two
        // identical configurations in different slots must not count
        // the same word/root/definition twice at the same logical hit.
        let mut first=hit(10,"😀","😀",10,3);
        first["alternative"]=json!({"offset":30,"length":2,"roots":2,"word":"😀","contextOffset":30,"context":"😀","location":"原值"});
        vec![term_record("reset"),configured(0,"旧"),physical(0,0,"旧",1),position_record(hit(0,"旧","旧",0,1)),
            term_record("reset"),configured(2,"😀"),configured(3,"😀"),configured(4,"命中"),
            physical(2,10,"😀",3),physical(3,10,"😀",1),position_record(first),
            physical(4,20,"命中",1),position_record(hit(20,"命中","命中",20,1)),physical(2,30,"😀",2)]
    }
    struct DeferredReport{outcome:&'static str,completed:u32,transfers:u32}
    impl DeferredReport{
        fn transfer(&mut self,nav:&Value,records:&[Value],mut output:&mut dyn Write,maximum:u64,cancel:&AtomicBool)->Result<Value>{
            self.transfers+=1;
            assert_eq!(nav["jobId"],"report-job");assert_eq!(nav["itemId"],"record-53");
            assert_eq!(nav["sequence"],101);assert_eq!(nav["expectedSourceHash"],"B".repeat(64));
            assert_eq!(nav["expectedProvider"],"text");assert_eq!(nav["currentRules"],false);
            let wire=report_transfer::tests::wire(&serialize(records),"recheck");
            report_transfer::receive(&mut Cursor::new(wire),"recheck",&mut output,maximum,cancel)
        }
    }
    impl Source for DeferredReport{
        fn page(&mut self,query:Value)->Result<Value>{
            assert_eq!(query["boundary"],100);
            let mut original=row(53);
            original["match"]=json!("Matched");original["matchCount"]=json!(1);original["sourceHash"]=Value::Null;
            Ok(json!({"boundary":100,"total":1,"items":[original],"nextCursor":null}))
        }
        fn complete(&mut self,request:Value,cancel:&AtomicBool)->Result<Value>{
            self.completed+=1;
            assert_eq!(request,json!({"jobId":"report-job","itemId":"record-53","sequence":53}));
            match self.outcome{
                "ReadBusy"|"ReadCleanupFailed"=>return Err(RejectedCommand{code:self.outcome.into(),message:"受控的补查失败".into()}.into()),
                "Superseded"=>return Ok(json!({"baseSequence":53,"outcome":"Superseded","reason":"已有其他记录"})),
                "cancel"=>cancel.store(true,Ordering::Release),
                _=>{},
            }
            let mut item=row(53);
            item["sequence"]=json!(101);item["coverage"]=json!("Complete");item["countComplete"]=json!(true);
            item["match"]=json!("Matched");item["matchCount"]=json!(2);item["sourceHash"]=json!("B".repeat(64));
            item["ruleResults"][0]["match"]=json!("Matched");item["ruleResults"][0]["matchCount"]=json!(2);
            item["deferredSearch"]=Value::Null;
            item["locations"]=json!([{"offset":5,"length":2,"word":"命中","ruleIds":[""]},
                {"offset":20,"length":2,"word":"命中","ruleIds":[""]}]);
            item["recheck"]=json!({"fromSequence":53,"sourceRelation":"Changed","observedAt":"2026-12-04T02:00:00Z"});
            Ok(json!({"baseSequence":if self.outcome=="forged"{52}else{53},"outcome":"AlreadyCommitted","item":item}))
        }
        fn evidence(&mut self,request:Value,output:&mut dyn Write,maximum:u64,cancel:&AtomicBool)->Result<Value>{
            let records=[reset(),hit(5,"命中","命中",5,1),hit(20,"命中","命中",20,1)];
            self.transfer(&request["navigation"],&records,output,maximum,cancel)
        }
        fn terms(&mut self,nav:Value,output:&mut dyn Write,maximum:u64,cancel:&AtomicBool)->Result<Value>{
            let mut records=vec![term_record("reset"),configured(0,"命中")];
            for offset in [5,20]{
                records.push(physical(0,offset,"命中",1));
                records.push(position_record(hit(offset,"命中","命中",offset,1)));
            }
            self.transfer(&nav,&records,output,maximum,cancel)
        }
    }
    #[test]
    fn deferred_reports_keep_frozen_membership_and_use_validated_observations(){
        let (root,_fixture)=fixture();let folder=result_export::qa_directory(&root).unwrap();
        let mut snapshot=snapshot();snapshot.total=Some(1);
        let mut request=request();request["deferMatchCounts"]=json!(true);
        for (name,format,outcome) in [("body",Format::ReportJsonl,"ok"),("terms",Format::KeywordSummary,"ok"),
            ("busy",Format::ReportJsonl,"ReadBusy"),("superseded",Format::KeywordsByFile,"Superseded"),
            ("cleanup",Format::ReportJsonl,"ReadCleanupFailed"),("cancel",Format::ReportJsonl,"cancel"),
            ("forged",Format::ReportJsonl,"forged")]{
            let file_name=format!("{name}.jsonl");let cancel=AtomicBool::new(false);
            let destination=result_export::destination(&root,&Policy::Qa,folder.to_str().unwrap(),&file_name,format).unwrap();
            let mut source=DeferredReport{outcome,completed:0,transfers:0};
            let result=result_export::publish(destination,&cancel,|file,parent|
                write_report(Output::new(file)?,parent,&snapshot,&request,format,None,&cancel,&mut source,|_,_|{}));
            assert_eq!(source.completed,1,"{name}");
            let file=folder.join(file_name);
            if matches!(outcome,"ReadCleanupFailed"|"cancel"|"forged"){
                assert!(result.is_err()&&!file.exists(),"{name}");assert_eq!(source.transfers,0,"{name}");continue;
            }
            let result=result.unwrap();
            let records=fs::read_to_string(file).unwrap().lines().map(|line|serde_json::from_str::<Value>(line).unwrap()).collect::<Vec<_>>();
            assert_eq!(result["boundary"],100);assert_eq!(records[1]["record"]["sequence"],53);
            assert_eq!(records[1]["record"]["coverage"],"Deferred");assert_eq!(records[1]["record"]["matchCount"],1);
            if outcome=="ok"{
                assert_eq!(source.transfers,1);assert_eq!(result["hits"],2);assert_eq!(result["incomplete"],0);
                assert_eq!(result["recheckedFiles"],1);assert_eq!(result["latestRecheckSequence"],101);
                assert_eq!(records[1]["observation"]["sequence"],101);assert_eq!(records[1]["observation"]["matchCount"],2);
                assert!(records[1]["status"].as_str().unwrap().contains("文件已变化"));
                if name=="body"{
                    let hits=records.iter().filter(|row|row["kind"]=="hit").collect::<Vec<_>>();
                    assert_eq!(hits.len(),2);assert!(hits.iter().all(|row|row["sequence"]==101));
                }
            }else{
                assert_eq!(source.transfers,0);assert_eq!(result["hits"],0);assert_eq!(result["incomplete"],1);
                assert!(records[1]["observation"].is_null());
                assert!(records[1]["status"].as_str().unwrap().contains(if outcome=="ReadBusy"{"受控的补查失败"}else{"已有其他记录"}));
            }
        }
    }
    fn configured_fixture(second:bool)->Vec<Value>{
        let insensitive=|slot,text|{
            let mut term=configured(slot,text);
            term["definition"]["matchCase"]=json!(false);
            term
        };
        if second{
            return vec![term_record("reset"),insensitive(2,"needle"),physical(2,5,"needle",1),position_record(hit(5,"needle","needle",5,1))];
        }
        let mut first=hit(10,"Needle","Needle",10,3);
        first["alternative"]=json!({"offset":30,"length":6,"roots":1,"word":"NEEDLE","contextOffset":30,"context":"NEEDLE","location":"原值"});
        vec![term_record("reset"),insensitive(2,"nEeDlE"),insensitive(3,"NEEDLE"),insensitive(4,"Else"),
            physical(2,10,"Needle",3),physical(3,10,"Needle",1),position_record(first),
            physical(4,20,"Else",1),position_record(hit(20,"Else","Else",20,1)),physical(3,30,"NEEDLE",1)]
    }
    struct Extended{calls:usize,mode:Format,fault:&'static str}
    impl Source for Extended{
        fn page(&mut self,request:Value)->Result<Value>{
            Fake{calls:0,fault:false,cancel_after_first:false}.page(request)
        }
        fn evidence(&mut self,request:Value,mut output:&mut dyn Write,maximum:u64,cancel:&AtomicBool)->Result<Value>{
            assert!(matches!(self.mode,Format::SourceJsonl));assert_eq!(request["includeSource"],true);
            self.calls+=1;let mut records=source_records(self.calls==2);
            assert_eq!(request["navigation"]["currentRules"],false);
            assert_eq!(request["navigation"]["sequence"],if self.calls==1{1}else{51});
            if self.calls==2{
                match self.fault{
                    "range"=>records[1]["ranges"]=json!([{"offset":0,"length":6}]),
                    "word"=>{let hit=records.last_mut().unwrap();hit["word"]=json!("不同");hit["context"]=json!("不同");},
                    "odd"=>records[2]["source"]=json!("YQ=="),
                    "surrogate"=>records[3]["source"]=json!("YQAAAA=="),
                    "missing"=>{records.remove(1);},
                    _=>{}
                }
            }
            let bytes=serialize(&records);let wire=report_transfer::tests::wire(&bytes,"extended");
            let result=report_transfer::receive(&mut Cursor::new(wire),"extended",&mut output,maximum,cancel);
            if self.fault=="cancel"{cancel.store(true,Ordering::Release);}
            result
        }
        fn terms(&mut self,nav:Value,mut output:&mut dyn Write,maximum:u64,cancel:&AtomicBool)->Result<Value>{
            assert!(self.mode.keywords());self.calls+=1;
            assert_eq!(nav["sequence"],if self.calls==1{1}else{51});assert_eq!(nav["currentRules"],false);
            assert_eq!(nav["expectedSourceHash"],"A".repeat(64));
            assert!(maximum<=super::super::report_keywords::TRANSFER_LIMIT);
            let mut records=if self.fault=="configured-fixture"{configured_fixture(self.calls==2)}else{term_records(self.calls==2)};
            if self.calls==1{
                match self.fault{
                    "duplicate"=>{records.insert(10,records[9].clone());},
                    "mask"=>records[8]["roots"]=json!(1),
                    "term-word"=>records[9]["word"]=json!("不同"),
                    "missing-term"=>{records.pop();},
                    "definition"=>records[7]["definition"]["maximumEdits"]=json!(1),
                    "position"=>{records[10]["position"]["alternative"]["offset"]=json!(20);records[10]["position"]["alternative"]["contextOffset"]=json!(20);},
                    _=>{}
                }
            }
            let wire=report_transfer::tests::wire(&serialize(&records),"extended");
            report_transfer::receive(&mut Cursor::new(wire),"extended",&mut output,maximum,cancel)
        }
        fn ordinal_words(&mut self,words:&[&str])->Result<Value>{
            assert_eq!(self.fault,"configured-fixture");
            // Deliberately colliding digest. Equivalence comes from the
            // representative returned for the compared inputs.
            Ok(json!(words.iter().map(|word|json!({"hash":7,"first":words.iter().position(|candidate|candidate.eq_ignore_ascii_case(word)).unwrap()}))
                .collect::<Vec<_>>()))
        }
    }
    fn run_extended(root:&Path,mode:Format,name:&str,fault:&'static str,cancel:&AtomicBool)->Result<Value>{
        let folder=result_export::qa_directory(root)?;
        let destination=result_export::destination(root,&Policy::Qa,folder.to_str().unwrap(),name,mode)?;
        let mut source=Extended{calls:0,mode,fault};
        result_export::publish(destination,cancel,|file,parent|write_report(Output::new(file)?,parent,&snapshot(),&request(),mode,None,cancel,&mut source,|_,_|{}))
    }
    fn extended_success(root:&Path)->Vec<Value>{
        let cancel=AtomicBool::new(false);
        let mut receipts=Vec::new();
        for (name,mode) in [("完整读取.jsonl",Format::SourceJsonl),("关键词汇总.jsonl",Format::KeywordSummary),("逐文件关键词.jsonl",Format::KeywordsByFile)]{
            let receipt=run_extended(root,mode,name,"",&cancel).unwrap();
            assert_eq!(receipt["rows"],53);assert_eq!(receipt["hits"],3);assert_eq!(receipt["incomplete"],2);assert_eq!(receipt["pages"],2);
            let bytes=fs::read(root.join("exports").join(name)).unwrap();
            assert_eq!(receipt["sha256"],sha256(bytes.as_slice(),bytes.len() as u64).unwrap());
            let records=String::from_utf8(bytes).unwrap().lines().map(|l|serde_json::from_str::<Value>(l).unwrap()).collect::<Vec<_>>();
            assert!(!records.iter().any(|v|v["word"]=="旧"));
            if mode.keywords(){
                let words=records.iter().filter(|v|v["kind"]=="keyword").collect::<Vec<_>>();
                if matches!(mode,Format::KeywordSummary){
                    assert_eq!(words.len(),2);
                    let emoji=words.iter().find(|v|v["word"]=="😀").unwrap();
                    assert_eq!(emoji["count"],2);assert_eq!(emoji["files"],2);assert_eq!(emoji["roots"],3);
                }else{assert_eq!(words.len(),3);}
                let sources=records.iter().filter(|v|v["kind"]=="keyword-source").collect::<Vec<_>>();
                assert_eq!(sources.len(),if matches!(mode,Format::KeywordSummary){3}else{4});
            }else{
                assert_eq!(records.iter().filter(|v|v["kind"]=="source-begin").count(),2);
                let chunks=records.iter().filter(|v|v["kind"]=="source-chunk"&&v["itemId"]=="record-1").collect::<Vec<_>>();
                assert_eq!(chunks.len(),2);assert_eq!(chunks[0]["utf16Units"],8191);assert_eq!(chunks[1]["offset"],8191);
                assert!(chunks[1]["text"].as_str().unwrap().starts_with('😀'));
            }
            receipts.push(receipt);
        }
        receipts
    }
    #[test]fn reader_source_and_keywords_are_verified_across_pages(){
        let (root,_fixture)=fixture();extended_success(&root);
    }
    #[test]
    fn styled_context_and_keywords_reuse_verified_evidence_across_pages(){
        use super::super::report_layout::Style;
        let (root,_fixture)=fixture();
        let folder=result_export::qa_directory(&root).unwrap();
        let cancel=AtomicBool::new(false);
        assert!(Layout::new(Style::Xml,4,"").unwrap().with_context("0","0").is_err());
        assert!(Layout::new(Style::Xml,8,"").unwrap().with_context("101","0").is_err());
        let format=Format::Styled(Style::Xml);
        let layout=Layout::new(Style::Xml,8|32,"").unwrap().with_context("1","1").unwrap();
        let dest=result_export::destination(&root,&Policy::Qa,folder.to_str().unwrap(),"context.xml",format).unwrap();
        let mut source=Extended{calls:0,mode:Format::SourceJsonl,fault:""};
        let receipt=result_export::publish(dest,&cancel,|file,parent|write_report(Output::new(file)?,parent,&snapshot(),&request(),format,
            Some(layout),&cancel,&mut source,|_,_|{})).unwrap();
        let text=fs::read_to_string(folder.join("context.xml")).unwrap();
        assert!(text.contains("<Context>")&&text.contains("<Alternative>原值\n另\n")&&!text.contains("source-begin"));
        assert_eq!(receipt["contextLines"],json!([1,1]));assert_eq!(receipt["hits"],3);
        for (by_file,expected) in [(false,2),(true,3)]{
            let filename=if by_file{"files.xml"}else{"summary.xml"};
            let layout=Layout::keywords(Style::Xml,by_file,false,"关键词 <验证>").unwrap();
            let dest=result_export::destination(&root,&Policy::Qa,folder.to_str().unwrap(),filename,format).unwrap();
            let mut source=Extended{calls:0,mode:Format::KeywordSummary,fault:""};
            let receipt=result_export::publish(dest,&cancel,|file,parent|write_report(Output::new(file)?,parent,&snapshot(),&request(),format,
                Some(layout),&cancel,&mut source,|_,_|{})).unwrap();
            let text=fs::read_to_string(folder.join(filename)).unwrap();
            assert!(text.contains("<keywordReport>")&&text.contains("关键词 &lt;验证&gt;")&&text.contains("配置词来源（可重叠）"));
            assert_eq!(text.matches("<rowKind>实际文字合计</rowKind>").count(),expected);
            if !by_file{assert!(text.contains("<actualText>😀</actualText><count>2</count><fileCount>2</fileCount>"));}
            assert_eq!(receipt["keywordByFile"],by_file);assert_eq!(receipt["hits"],3);
        }
    }
    #[test]
    fn configured_reports_deduplicate_aliases_alternatives_and_each_file(){
        use super::super::report_layout::Style;
        let (root,_fixture)=fixture();
        let folder=result_export::qa_directory(&root).unwrap();
        let cancel=AtomicBool::new(false);
        for by_file in [false,true]{
            let name=if by_file{"files.xml"}else{"summary.xml"};
            let format=Format::Styled(Style::Xml);
            let layout=Layout::keywords(Style::Xml,by_file,true,"报告").unwrap();
            let destination=result_export::destination(&root,&Policy::Qa,folder.to_str().unwrap(),name,format).unwrap();
            let mut source=Extended{calls:0,mode:Format::KeywordSummary,fault:"configured-fixture"};
            let receipt=result_export::publish(destination,&cancel,|file,parent|write_report(Output::new(file)?,parent,&snapshot(),&request(),format,
                Some(layout),&cancel,&mut source,|_,_|{})).unwrap();
            let text=fs::read_to_string(folder.join(name)).unwrap();
            assert_eq!(receipt["keywordConfigured"],true);
            assert_eq!(text.matches("<rowKind>配置词合计</rowKind>").count(),if by_file{4}else{3});
            assert!(text.contains("<configuredTerm>Else</configuredTerm>"));
            assert!(text.contains("<actualText>NEEDLE</actualText><count>1</count><fileCount>1</fileCount>"));
            assert!(text.contains("<actualText>Needle</actualText><count>1</count><fileCount>1</fileCount>"));
            if !by_file{
                assert!(text.contains("<configuredTerm>nEeDlE</configuredTerm><condition>文字 · 不区分大小写</condition><rowKind>配置词合计</rowKind><actualText></actualText><count>2</count><fileCount>2</fileCount>"));
            }
        }
    }
    #[test]fn invalid_source_or_keyword_relation_never_publishes(){
        let (root,_fixture)=fixture();
        for fault in ["range","word","odd","surrogate","missing","cancel"]{
            let cancel=AtomicBool::new(false);
            assert!(run_extended(&root,Format::SourceJsonl,"bad.jsonl",fault,&cancel).is_err(),"{fault}");
            assert_eq!(fs::read_dir(root.join("exports")).unwrap().count(),0);
        }
        for fault in ["duplicate","mask","term-word","missing-term","definition","position"]{
            let cancel=AtomicBool::new(false);
            assert!(run_extended(&root,Format::KeywordSummary,"bad.jsonl",fault,&cancel).is_err(),"{fault}");
            assert_eq!(fs::read_dir(root.join("exports")).unwrap().count(),0);
        }
    }
    #[test]fn report_spans_pages_without_publishing_discarded_evidence(){
        let (root,_fixture)=fixture();success(&root);
    }
    #[test]fn failed_or_cancelled_report_leaves_no_publication_or_scratch(){
        let (root,_fixture)=fixture();let cancel=AtomicBool::new(false);
        let mut source=Fake{calls:0,fault:true,cancel_after_first:false};
        assert!(run(&root,Format::ReportJsonl,"failed.jsonl",&mut source,&cancel).is_err());
        assert_eq!(fs::read_dir(root.join("exports")).unwrap().count(),0);
        let mut source=Fake{calls:0,fault:false,cancel_after_first:true};
        assert!(run(&root,Format::ReportText,"cancel.txt",&mut source,&cancel).is_err());
        assert_eq!(fs::read_dir(root.join("exports")).unwrap().count(),0);
    }
    #[test]fn independent_report_fixture(){
        let Some(path)=std::env::var_os("SEARCHTOOL_REPORT_FIXTURE")else{return;};
        let root=PathBuf::from(path);let base=PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").unwrap());
        assert_eq!(root.canonicalize().unwrap().parent(),Some(base.canonicalize().unwrap().as_path()));
        assert!(root.file_name().and_then(|s|s.to_str()).is_some_and(|s|s.strip_prefix("fs-report-fixture-").is_some_and(|n|n.len()==32&&n.bytes().all(|b|b.is_ascii_hexdigit()))));
        let marker:Value=serde_json::from_slice(&fs::read(root.join("fixture.json")).unwrap()).unwrap();
        assert_eq!(marker,json!({"kind":"SearchToolSyntheticReport","path":root}));
        assert!(!root.join("exports").exists());
        let receipts=success(&root);
        let mut proof=OpenOptions::new().write(true).create_new(true).open(root.join("rust-receipts.json")).unwrap();
        proof.write_all(&serde_json::to_vec(&receipts).unwrap()).unwrap();proof.sync_all().unwrap();
        let extended=extended_success(&root);
        let mut proof=OpenOptions::new().write(true).create_new(true).open(root.join("extended-receipts.json")).unwrap();
        proof.write_all(&serde_json::to_vec(&extended).unwrap()).unwrap();proof.sync_all().unwrap();
    }
}
