//! Validate a bounded result page before changing the visible snapshot.
//! Keep only preview identity in the worker; move presentation strings to UI.
use serde_json::{json,Value};
use std::{collections::HashSet, sync::Arc};
use super::{Result,require,field,count};

pub(super) const PAGE_SIZE:usize=100;
const MAX_CURSOR:usize=384*1024;
const CHANGED:&str="读取时文件发生变化，请重新检查。";
const CHANGED_CLEANUP:&str="读取时文件发生变化，请重新检查。 临时加密快照未能确认清理，请检查系统临时目录。";
#[derive(Clone)]
pub(super) struct Item{
    pub id:String,pub name:String,pub sequence:u64,pub hash:Option<String>,pub provider:Option<String>,
    pub shell:Option<super::result_shell::Target>,
    pub filter_folder:Option<String>,
    pub member_copy: Option<Arc<Value>>,
    pub deferred: Option<Value>,
    pub statistics_notice: &'static str,
    pub issue_reason: Option<String>,
    pub basis: super::preview_basis::Recorded,
    pub snippet_source: super::result_density::Target,
    pub thumbnail: super::result_thumbnails::Source,
}
pub(super) struct DisplayRow {
    pub badge: String,
}
pub(super) struct Page{
    pub total:u64,pub boundary:u64,pub next:Option<String>,pub items:Vec<Item>,
    pub display:Vec<DisplayRow>,pub receipt:Value,
}
fn optional_string<'a>(row:&'a Value,key:&str)->Result<Option<&'a str>>{
    if row[key].is_null(){Ok(None)}else{Ok(Some(field(row,key)?))}
}

pub(super) struct Explanation {
    pub source_changed: bool,
    pub reason: Option<String>,
    pub rules: Vec<(String, String)>,
}

pub(super) fn trial_explanation(request: &Value, response: &Value, basis: &super::preview_basis::Basis) -> Result<Explanation> {
    fn decision(status: &Value) -> Result<&'static str> {
        match status.as_str() {
            Some("Matched") => Ok("符合"),
            Some("NotMatched") => Ok("不符合"),
            Some("Undetermined") => Ok("尚不能确认"),
            _ => Err("试用说明包含未知的判断结果".into()),
        }
    }
    fn condition(lines: &mut Vec<String>, rule: &Value, result: &Value, depth: usize) -> Result<()> {
        require(depth < 64 && lines.len() < 2048, "试用说明超过显示范围")?;
        let relation = match field(rule, "type")? {
            "All" => "同时满足",
            "Any" => "满足其中之一",
            "Not" => "不满足以下条件",
            "Near" => "词距",
            "LineRange" => "正文行范围",
            "FuzzyText" => "近似文字",
            "VisualPattern" => "文本样式",
            "LegacyWordPattern" => "词内可变样式",
            "LegacyMatchedRows" => "词表行",
            "FileHash" => "文件校验",
            "Words" | "WordList" if rule["wholeWords"] == true && rule["requireAll"] == true => "全部完整词语出现",
            "Words" | "WordList" if rule["wholeWords"] == true => "任一完整词语出现",
            "Words" | "WordList" if rule["requireAll"] == true => "全部词语出现",
            "Words" | "WordList" => "任一词语出现",
            _ => return Err("试用说明包含未知的条件".into()),
        };
        let indent = "  ".repeat(depth);
        lines.push(format!("{indent}{relation} · {}", decision(&result["match"])?));
        let words = rule["words"].as_array().ok_or("试用词语缺失")?;
        let statuses = result["words"].as_array().ok_or("试用词语判断缺失")?;
        if matches!(rule["type"].as_str(), Some("FuzzyText" | "VisualPattern")) {
            require(statuses.len() == 1 && statuses[0] == result["match"], "试用文字判断不一致")?;
        } else {
            require(words.len() == statuses.len(), "试用词语数量不一致")?;
            for (word, status) in words.iter().zip(statuses) {
                let word = word.as_str().ok_or("试用词语无效")?;
                let description = match status.as_str() {
                    Some("Matched") => format!("已找到“{word}”"),
                    Some("NotMatched") => format!("没有找到“{word}”"),
                    Some("Undetermined") => format!("已读取部分未找到“{word}”，其余内容尚未确认。"),
                    _ => return Err("试用说明包含未知的判断结果".into()),
                };
                lines.push(format!("{indent}  {description}"));
            }
        }
        let inputs = rule["children"].as_array().ok_or("试用子条件缺失")?;
        let outputs = result["children"].as_array().ok_or("试用子条件判断缺失")?;
        require(inputs.len() == outputs.len(), "试用子条件数量不一致")?;
        for (input, output) in inputs.iter().zip(outputs) {
            condition(lines, input, output, depth+1)?;
        }
        Ok(())
    }

    let trial = request["isRuleTrial"] == true;
    let source_changed = response["sourceChanged"].as_bool().ok_or("试用说明缺少文件状态")?;
    let reason = optional_string(response, "reason")?.map(str::to_owned);
    let mut explained = Vec::new();
    if !source_changed {
        let rules = response["rules"].as_array().ok_or("试用说明缺少规则结果")?;
        let selected = request["selectedRules"].as_array().ok_or("试用规则缺失")?;
        if trial { require(selected.len() == 1 && rules.len() <= 1, "试用规则数量不一致")?; }
        require(rules.len() <= 64, "匹配说明的规则超出范围")?;
        let mut seen = HashSet::new();
        for result in rules {
            let id = field(result,"ruleId")?;
            require(seen.insert(id), "匹配说明的规则重复")?;
            let mut lines = Vec::new();
            if id.is_empty() && !trial && request["content"].is_object() {
                lines.push(basis.rule_summary(id, None).unwrap_or_else(|| "本次查找".into()));
                condition(&mut lines, &request["content"], &result["condition"], 0)?;
            } else {
                let rule = selected.iter().find(|rule| rule["id"] == id).ok_or("试用规则身份不一致")?;
                let name_decision = if result["nameMatch"].is_null() {
                    None
                } else {
                    require(rule["nameCondition"].is_object(), "试用名称条件身份不一致")?;
                    Some(decision(&result["nameMatch"])?)
                };
                if let Some(summary) = basis.rule_summary(id, name_decision) {
                    lines.push(summary);
                } else if !trial {
                    lines.push(field(rule,"name")?.into());
                }
                if rule["nameOnly"] != true && !basis.skip_body_explanation(id, name_decision) {
                    condition(&mut lines, &rule["condition"], &result["condition"], 0)?;
                }
            }
            if !lines.is_empty() {
                explained.push((id.to_owned(), super::preview_basis::bounded_summary(lines.join("\n"))));
            }
        }
    }
    require(source_changed || reason.is_some() || !explained.is_empty(), "此文件没有可显示的试用说明")?;
    Ok(Explanation { source_changed, reason, rules: explained })
}

fn badge(row:&Value,rules:&[Value],complete:bool)->Result<String>{
    let matched=count(row,"matchCount")?;
    let changed=matches!(optional_string(row,"reason")?,Some(CHANGED|CHANGED_CLEANUP));
    let contradiction=complete&&rules.iter().any(|r|r["countComplete"]!=true);
    let legacy_sheet=row["provider"]=="document:segments-v1"&&
        matches!(row["extension"].as_str(),Some(".xlsx"|".xlsm"|".xltx"|".xltm"|".xls"|".xlt"|".ods"))&&
        !row["scanLayoutIdentity"].as_str().is_some_and(|s|s.starts_with("v2:"));
    Ok(match field(row,"match")?{
        "Matched" if row["provider"]=="名称条件"=>"名称匹配".into(),
        "Matched" if row["provider"]=="文件校验"=>"校验匹配".into(),
        "Matched" if row["isDirectory"]==true=>"目录匹配".into(),
        "Matched" if row["deferredSearch"].is_object() => "命中次数未统计".into(),
        "Matched" if changed||contradiction||matched>0&&legacy_sheet||matched==0&&!complete=>"匹配 · 次数待确认".into(),
        "Matched" if matched==0=>"匹配".into(),
        "Matched"=>format!("{} 处{}",matched,if complete{""}else{"+"}),
        "NotMatched"=>"未找到".into(),"Undetermined"=>"待确认".into(),
        _=>return Err("Unknown match state".into()),
    })
}

fn display_cells(row: &Value, name: &str, path: &str, coverage: &str, rules: &[Value], complete: bool) -> Result<[String; super::result_table::COLUMN_COUNT]> {
    use std::path::Path;
    let directory = row["isDirectory"] == true;
    let provider = row["provider"].as_str();
    let match_state = field(row, "match")?;
    let matched = count(row, "matchCount")?;
    let changed = matches!(optional_string(row, "reason")?, Some(CHANGED | CHANGED_CLEANUP));
    let contradiction = complete && rules.iter().any(|rule| rule["countComplete"] != true);
    let excluded = coverage == "Excluded";
    let file_hash = provider == Some("文件校验");
    let name_only = provider == Some("名称条件");
    let deferred = row["deferredSearch"].is_object();
    let extension = row["extension"].as_str().unwrap_or("");
    let sheet = provider == Some("document:segments-v1")
        && matches!(extension, ".xlsx" | ".xlsm" | ".xltx" | ".xltm" | ".xls" | ".xlt" | ".ods");
    let display_folder = Path::new(if directory { path.trim_end_matches(['\\', '/']) } else { path })
        .parent().and_then(Path::to_str).unwrap_or("");
    let hits = match (directory || file_hash || excluded, name_only, matched) {
        (true, _, _) => "—".into(),
        (_, true, _) => if match_state == "Matched" { "名称" } else { "—" }.into(),
        _ if changed || contradiction || sheet && matched > 0 => "未确定".into(),
        (_, _, 0) => {
            let metadata = if match_state == "Matched" { row["metadataMatches"]["sources"].as_str() } else { None };
            match metadata {
                Some("FileName") => "名称",
                Some("FolderPath") => "位置",
                Some("FileName, FolderPath") => "名称/位置",
                _ if deferred => "未统计",
                _ if !complete => "未确定",
                _ => "—",
            }.into()
        }
        _ => format!("{}{}", super::result_scope::formatted_count(matched), if complete { "" } else { "+" }),
    };
    let status = match (coverage, match_state) {
        ("Excluded", _) if matches!(row["reason"].as_str(), Some("邮件附件已重新检查，原项目不再属于当前结果。" | "压缩包内容已重新检查，原项目不再属于当前结果。")) => "已失效",
        ("Excluded", _) => "已排除",
        (_, "NotMatched") => "不符合",
        (_, "Undetermined") => "待确认",
        ("Unreadable", _) => "正文未读",
        ("NotScanned", _) if !(directory || file_hash || name_only) => "正文未读",
        ("Partial", _) => "部分已查",
        _ => "已找到",
    };
    let time = |field: &str| row[field].as_str().and_then(|value| chrono::DateTime::parse_from_rfc3339(value).ok())
        .filter(|value| value.timestamp() != -62_135_596_800)
        .map(|value| value.with_timezone(&chrono::Local).format("%Y-%m-%d %H:%M").to_string())
        .unwrap_or_else(|| "—".into());
    let size = if directory { "—".into() } else { row["size"].as_u64().map_or_else(|| "—".into(), size_label) };
    Ok([
        if directory { format!("[文件夹] {name}") } else { name.into() },
        if directory { "文件夹" } else if extension.is_empty() { "—" } else { extension.trim_start_matches('.') }.into(),
        display_folder.into(), size, hits, status.into(), time("modified"), time("createdUtc"), time("accessedUtc"), String::new(), String::new(), String::new(),
    ])
}

fn size_label(bytes: u64) -> String {
    if bytes < 1024 { return format!("{bytes} B"); }
    let power = (u64::BITS - 1 - bytes.leading_zeros()) / 10;
    let unit = ["B", "KB", "MB", "GB", "TB", "PB", "EB"][power as usize];
    let divisor = 1_u128 << (10 * power);
    let tenths = (u128::from(bytes) * 10 + divisor / 2) / divisor;
    if tenths % 10 == 0 { format!("{} {unit}", tenths / 10) }
    else { format!("{}.{} {unit}", tenths / 10, tenths % 10) }
}

impl Page{
    pub(super) fn desktop_cells(&self, response: &Value) -> Result<Vec<[String; super::result_table::COLUMN_COUNT]>> {
        let rows = response["items"].as_array().ok_or("Missing page items")?;
        require(rows.len() == self.items.len(), "Result display differs from the validated page")?;
        rows.iter().zip(&self.items).map(|(row, item)| {
            let rules = row["ruleResults"].as_array().ok_or("Missing rule results")?;
            let complete = row["countComplete"].as_bool().ok_or("Missing count completeness")?;
            display_cells(row, &item.name, item.basis.display_path(), field(row, "coverage")?, rules, complete)
        }).collect()
    }

    pub(super) fn parse(response:&Value,job:&str,expected:Option<u64>,cursor:Option<&str>,limit:usize)->Result<Self>{
        let total=count(response,"total")?;let boundary=count(response,"boundary")?;
        require(expected.is_none_or(|b|b==boundary),"Result boundary changed")?;
        for key in ["foundTotal","undeterminedTotal"]{
            require(response[key].is_null()||response[key].is_u64(),"Invalid snapshot count")?;
        }
        let next=optional_string(response,"nextCursor")?;
        require(next.is_none_or(|n|!n.is_empty()&&n.len()<=MAX_CURSOR&&Some(n)!=cursor),"Invalid continuation cursor")?;
        let rows=response["items"].as_array().ok_or("Missing page items")?;
        require(rows.len()<=limit&&rows.len() as u64<=total&&(!rows.is_empty()||next.is_none()),"Invalid result page size")?;
        let mut ids=HashSet::with_capacity(rows.len());let mut items=Vec::with_capacity(rows.len());
        let mut display=Vec::with_capacity(rows.len());let mut proof=Vec::with_capacity(rows.len());
        for row in rows{
            require(row["jobId"]==job,"Result belongs to another job")?;
            let id=field(row,"id")?;let name=field(row,"name")?;let path=field(row,"path")?;
            require(!id.is_empty()&&!name.is_empty()&&!path.is_empty()&&ids.insert(id),"Invalid or duplicate result identity")?;
            let sequence=count(row,"sequence")?;require(sequence>0&&sequence<=boundary,"Result outside snapshot")?;
            let complete=row["countComplete"].as_bool().ok_or("Missing count completeness")?;
            let rules=row["ruleResults"].as_array().ok_or("Missing rule results")?;
            require(rules.iter().all(|r|r["ruleId"].is_string()&&r["countComplete"].is_boolean()),"Invalid rule count identity")?;
            let coverage=field(row,"coverage")?;
            require(matches!(coverage, "Complete" | "Partial" | "Unreadable" | "NotScanned" | "Excluded" | "Deferred"), "Unknown coverage state")?;
            let badge=badge(row,rules,complete)?;
            let hash=optional_string(row,"sourceHash")?.map(str::to_owned);let provider=optional_string(row,"provider")?.map(str::to_owned);
            proof.push(json!({"name":name,"id":id,"sequence":sequence,"match":row["match"],"matchCount":row["matchCount"],"coverage":coverage,"countComplete":complete,"badge":badge,"provider":provider}));
            let deferred = if row["deferredSearch"].is_null() { None } else {
                require(coverage == "Deferred" && row["deferredSearch"].is_object() && !complete, "按需检查标识无效")?;
                Some(json!({"jobId":job,"id":id,"path":path,"sequence":sequence,"coverage":coverage,
                    "provider":provider,"isDirectory":row["isDirectory"],"deferredSearch":row["deferredSearch"],
                    "archiveMember":row["archiveMember"],"mailAttachment":row["mailAttachment"],"linkedSource":row["linkedSource"]}))
            };
            let member_copy = (row["archiveMember"].is_object() ^ row["mailAttachment"].is_object()).then(|| Arc::new(json!({
                "jobId":job,"id":id,"name":name,"path":path,"sequence":sequence,"coverage":coverage,
                "size":row["size"],"modified":row["modified"],"reason":row["reason"],"sourceHash":row["sourceHash"],
                "isDirectory":row["isDirectory"],"linkedSource":row["linkedSource"],
                "archiveMember":row["archiveMember"],"mailAttachment":row["mailAttachment"],
            })));
            items.push(Item{id:id.into(),name:name.into(),sequence,hash,provider,shell:super::result_shell::Target::from_row(row,path),
                filter_folder:row["folder"].as_str().and_then(super::result_query::historical_folder),
                member_copy, deferred, statistics_notice: super::result_recheck::notice(row),
                issue_reason: optional_string(row,"reason")?.filter(|reason| !reason.trim().is_empty()).map(str::to_owned),
                basis: super::preview_basis::Recorded::from_row(row),
                snippet_source: super::result_density::Target::from_row(job, row, super::result_density::Mode::OpeningText),
                thumbnail: super::result_thumbnails::Source::from_row(row, path)});
            display.push(DisplayRow { badge });
        }
        Ok(Self{total,boundary,next:next.map(str::to_owned),items,display,receipt:json!({"jobId":job,"total":total,"boundary":boundary,"items":proof})})
    }
}
#[cfg(test)]
mod tests{
    use super::*;
    #[test] fn rule_trial_explanation_checks_rule_and_condition_identity(){
        let request=json!({"isRuleTrial":true,"selectedRules":[{"id":"trial","condition":{"type":"Words","words":["draft-only"],"children":[]}}]});
        let response=json!({"sourceChanged":false,"rules":[{"ruleId":"trial","condition":{"match":"NotMatched","words":["NotMatched"],"children":[]}}]});
        let basis=super::super::preview_basis::Basis::new("file",1,&Default::default(),&request,None);
        let explained = trial_explanation(&request,&response,&basis).unwrap();
        assert!(!explained.source_changed);
        assert_eq!(explained.rules, [("trial".into(), "任一词语出现 · 不符合\n  没有找到“draft-only”".into())]);
        let mut stale=response;
        stale["rules"][0]["ruleId"]=json!("old");
        assert!(trial_explanation(&request,&stale,&basis).is_err());
        stale["sourceChanged"]=json!(true);
        stale["reason"]=json!("文件已变化。");
        let stale = trial_explanation(&request,&stale,&basis).unwrap();
        assert!(stale.source_changed && stale.rules.is_empty());
        assert_eq!(stale.reason.as_deref(), Some("文件已变化。"));
    }
    #[test]
    fn rejected_name_gate_preserves_the_frozen_path_and_skips_unapplied_body() {
        use super::super::preview_basis::{Basis, Recorded};
        let mut request = json!({"isRuleTrial":true,"selectedRules":[{
            "id":"trial","name":"查找报告","nameScope":"FullPath","nameMatchCase":true,
            "nameCondition":{"type":"StartsWith","text":"C:\\Reports\\"},
            "condition":{"type":"Words","words":["body-only"],"children":[]}
        }]});
        let recorded = Recorded::from_row(&json!({"name":"report.txt","path":"C:\\Other\\report.txt",
            "ruleResults":[{"ruleId":"trial","matchCount":0,"match":"NotMatched"}]}));
        let response = json!({"sourceChanged":false,"rules":[{"ruleId":"trial","nameMatch":"NotMatched",
            "condition":{"match":"NotMatched","words":[],"children":[]}}]});
        let basis = Basis::new("file",1,&recorded,&request,Some("名称条件"));
        assert_eq!(trial_explanation(&request,&response,&basis).unwrap().rules[0].1,
            "查找报告 · 不符合\n名称条件（扫描时）\nC:\\Other\\report.txt\n完整路径：以“C:\\Reports\\”开头，区分大小写\n名称条件不符合。\n名称条件不符合，未应用此规则的内容条件。");

        request["selectedRules"][0]["nameOnly"] = json!(true);
        let basis = Basis::new("file",1,&recorded,&request,Some("名称条件"));
        let static_summary = basis.summary();
        assert!(static_summary.ends_with("名称条件不符合。\n仅检查名称，不读取正文。"));
        assert_eq!(trial_explanation(&request,&response,&basis).unwrap().rules[0].1, static_summary);
    }
    fn row()->Value{json!({"jobId":"job","id":"a","name":"a.txt","path":"C:\\qa\\a.txt","sequence":3,"coverage":"Complete","match":"Matched","matchCount":2,"countComplete":true,"provider":"text","ruleResults":[]})}
    fn page(r:Value)->Value{json!({"total":4,"boundary":4,"nextCursor":"next","items":[r]})}
    #[test]fn projection_retains_identity_and_original_counts(){
        let p=Page::parse(&page(row()),"job",Some(4),None,PAGE_SIZE).unwrap();
        assert_eq!(p.items[0].sequence,3);assert_eq!(p.display[0].badge,"2 处");assert_eq!(p.receipt["items"][0]["matchCount"],2);
    }
    #[test]fn invalid_snapshot_does_not_project(){
        let mut v=page(row());assert!(Page::parse(&v,"job",Some(5),None,PAGE_SIZE).is_err());
        assert!(Page::parse(&v,"job",None,Some("next"),PAGE_SIZE).is_err());
        v["items"][0]["sequence"]=json!(5);assert!(Page::parse(&v,"job",None,None,PAGE_SIZE).is_err());
        v=page(row());v["items"].as_array_mut().unwrap().push(row());assert!(Page::parse(&v,"job",None,None,PAGE_SIZE).is_err());
        v=page(row());v["items"][0]["jobId"]=json!("other");assert!(Page::parse(&v,"job",None,None,PAGE_SIZE).is_err());
        v=page(row());v["items"]=json!([]);assert!(Page::parse(&v,"job",None,None,PAGE_SIZE).is_err());
    }
    #[test]fn count_labels_respect_serialized_facts(){
        let mut r=row();r["reason"]=json!(CHANGED);assert_eq!(Page::parse(&page(r.clone()),"job",None,None,PAGE_SIZE).unwrap().display[0].badge,"匹配 · 次数待确认");
        r["reason"]=json!(CHANGED_CLEANUP);assert_eq!(Page::parse(&page(r.clone()),"job",None,None,PAGE_SIZE).unwrap().display[0].badge,"匹配 · 次数待确认");
        r["reason"]=Value::Null;r["ruleResults"]=json!([{"ruleId":"r","countComplete":false}]);
        assert_eq!(Page::parse(&page(r.clone()),"job",None,None,PAGE_SIZE).unwrap().display[0].badge,"匹配 · 次数待确认");
        r["ruleResults"]=json!([]);r["provider"]=json!("document:segments-v1");r["extension"]=json!(".xlsx");
        assert_eq!(Page::parse(&page(r.clone()),"job",None,None,PAGE_SIZE).unwrap().display[0].badge,"匹配 · 次数待确认");
        r["scanLayoutIdentity"]=json!("v2:abc");assert_eq!(Page::parse(&page(r.clone()),"job",None,None,PAGE_SIZE).unwrap().display[0].badge,"2 处");
        r["provider"]=json!("文件校验");assert_eq!(Page::parse(&page(r),"job",None,None,PAGE_SIZE).unwrap().display[0].badge,"校验匹配");
    }

    #[test]
    fn page_validation_uses_the_requested_row_limit() {
        let items = (1..=100).map(|number| {
            let mut item = row();
            item["id"] = json!(number.to_string());
            item["sequence"] = json!(number);
            item
        }).collect::<Vec<_>>();
        let response = json!({"total":104,"boundary":104,"nextCursor":"next","items":items});
        assert_eq!(Page::parse(&response,"job",Some(104),None,PAGE_SIZE).unwrap().items.len(),100);
        assert!(Page::parse(&response,"job",Some(104),None,50).is_err());
    }
}
