//! Display-only labels. Never use a caption or a short number to open a task.
use chrono::{DateTime, Datelike, Local};
use serde_json::Value;
use unicode_segmentation::UnicodeSegmentation;

#[derive(Clone, Default, Debug, PartialEq)]
pub(super) struct Topic {
    pub head: String,
    pub suffix: String,
    pub notes: String,
}

pub(super) fn short(id: &str) -> String {
    if id.len() == 32 && id.bytes().all(|b| b.is_ascii_hexdigit()) {
        id[..8].to_ascii_uppercase()
    } else {
        String::new()
    }
}

pub(super) fn collisions<'a>(ids: impl Iterator<Item = &'a str>) -> std::collections::HashSet<String> {
    let mut seen = std::collections::HashSet::new();
    ids.map(short).filter(|s| !s.is_empty() && !seen.insert(s.clone())).collect()
}

fn cleaned(raw: &str) -> String {
    raw.chars().map(|c| if c.is_control() || matches!(c, '\u{061c}' | '\u{200e}' | '\u{200f}' | '\u{2028}'..='\u{202e}' | '\u{2066}'..='\u{2069}') { ' ' } else { c })
        .collect::<String>().trim().to_owned()
}

fn clip(s: &str, limit: usize) -> String {
    if s.encode_utf16().count() <= limit { return s.into(); }
    let mut left = limit - 1;
    let mut out = String::new();
    for cluster in s.graphemes(true) {
        let Some(rest) = left.checked_sub(cluster.encode_utf16().count()) else { break };
        out.push_str(cluster);
        left = rest;
    }
    out.push('…');
    out
}

pub(super) fn location(summary: &Value, original: &str) -> (String,String) {
    let count = summary["rootCount"].as_u64().unwrap_or(0);
    let first = summary["firstRoot"].as_str().filter(|s| !s.is_empty() && (2..=256).contains(&count));
    let mut path = cleaned(first.unwrap_or(original));
    if path.encode_utf16().count() > 48 && !path.ends_with('…') {
        if let Some((dir, leaf)) = path.trim_end_matches('\\').rsplit_once('\\') {
            if dir.contains('\\') && !leaf.is_empty() {
                let start = dir.split('\\').next().unwrap_or("");
                path = format!("{}\\…\\{}", clip(start, 12), clip(leaf, 36));
            }
        }
    }
    let suffix = if first.is_some() { format!(" 等 {count} 处") } else { String::new() };
    (path,suffix)
}

fn directory_filter(filter: &Value) -> bool {
    ["included", "excluded"].iter().any(|k| filter[*k].as_array().is_some_and(|a| !a.is_empty()))
        || filter["required"].as_array().is_some_and(|a| a.iter().any(directory_filter))
}

fn filters(r: &Value, projected: bool) -> Option<Vec<&'static str>> {
    let mut tags = Vec::new();
    if (projected && r["folderFilter"].is_object()) || directory_filter(&r["folderFilter"]) {
        tags.push("所在目录筛选");
    }
    if let Some(types) = r["extensions"].as_array().filter(|a| !a.is_empty()) {
        tags.push(if types.iter().all(|s| matches!(s.as_str().map(str::trim), Some("" | "." | "*."))) { "无扩展名" } else { "文件类型" });
    }
    if !r["minimumBytes"].is_null() || !r["maximumBytes"].is_null() { tags.push("文件大小"); }
    if ["modifiedAfter", "modifiedBefore", "dateAfter", "dateBefore", "recentDays", "datePeriod", "customDateRange"]
        .iter().any(|key| !r[*key].is_null()) {
        tags.push(match r["dateKind"].as_str().unwrap_or("Modified") {
            "Modified" => "修改时间", "Created" => "创建时间", "Accessed" => "访问时间", _ => return None,
        });
    }
    if ["requiredAttributes", "excludedAttributes"].iter().any(|key| {
        let a = &r[*key];
        !a.is_null() && a != 0 && a != "0" && a != false && a != ""
    }) { tags.push("文件属性"); }
    Some(tags)
}

// The opt-in list response carries only category markers. Already-open jobs have
// the original request. Both follow the same precedence without reading a rule file.
impl Topic {
    pub fn projected(r: &Value) -> Option<Self> {
        let root_count = r["rootCount"].as_u64()?;
        let rules = r["ruleCount"].as_u64()?;
        if root_count > 256 || (root_count == 0 && r["resultScope"].is_null()) || rules > 64
            || !matches!(r["dateKind"].as_str(), Some("Modified" | "Created" | "Accessed"))
            || ["isRuleTrial", "includeSubfolders", "searchArchives", "searchMailAttachments"].iter().any(|k| !r[*k].is_boolean())
            || !r["target"].is_string() || !r["nameScope"].is_string() { return None; }
        Self::build(r, rules, true)
    }

    pub fn frozen(r: &Value) -> Self {
        let Some(rules) = r["selectedRules"].as_array() else { return Self::default() };
        Self::build(r, rules.len() as u64, false).unwrap_or_default()
    }

    fn build(r: &Value, rules: u64, projected: bool) -> Option<Self> {
        let target = r["target"].as_str().unwrap_or("Files");
        let name_label = match target {
            "Files" => "文件名称", "Folders" => "文件夹名称", "FilesAndFolders" => "文件或文件夹名称",
            _ => return None,
        };
        let path = match r["nameScope"].as_str().unwrap_or("Name") {
            "Name" => false, "FullPath" => true, _ => return None,
        };
        let node = &r["nameCondition"];
        let name = if node.is_null() { r["nameContains"].as_str().is_some_and(|s| !s.is_empty()) }
            else { match node["type"].as_str()? {
                "Contains" | "StartsWith" | "EndsWith" | "Equals" | "Pattern" | "NoExtension"
                | "All" | "Any" | "Not" | "WordList" => true, _ => return None,
            }};
        let body = if r["content"].is_null() { None } else { Some(match r["content"]["type"].as_str()? {
            "FileHash" => "校验",
            "Words" | "All" | "Any" | "Not" | "WordList" | "FuzzyText" | "LegacyWordPattern" | "Near"
            | "LineRange" | "VisualPattern" | "LegacyMatchedRows" => "正文", _ => return None,
        }) };
        let mut tags = filters(r, projected)?;
        let extra = !tags.is_empty();
        let mut scope = Vec::new();
        if r["includeSubfolders"] == false { scope.push("仅当前层"); }
        if r["excludedRoots"].as_array().is_some_and(|a| !a.is_empty()) { scope.push("含排除位置"); }
        if r["searchArchives"] == true { scope.push("含压缩包"); }
        if r["searchMailAttachments"] == true { scope.push("含邮件附件"); }
        let mut suffix = String::new();
        let mut head = if rules > 0 {
            let first = cleaned(r["selectedRules"][0]["name"].as_str()?);
            if first.is_empty() { return None; }
            if rules > 1 { suffix = format!(" 等 {rules} 个规则集"); }
            if name || body.is_some() || extra { suffix.push_str(" · 另有条件"); }
            let clipped = clip(&first, 64);
            if clipped == "…" && first != "…" { return None; }
            clipped
        } else if let Some(body) = body {
            if name { format!("{}和{body}", if path { "路径" } else { "文件名" }) }
            else if body == "校验" { "文件校验".into() } else { body.into() }
        } else if name {
            if path { "完整路径" } else if node["type"] == "NoExtension" && target == "Files" && !extra {
                "无扩展名"
            } else { name_label }.to_owned()
        } else {
            match tags.as_slice() {
                [one] => *one, [_, _, ..] => "多条件查找",
                _ if target == "Folders" => "查找文件夹",
                _ if target == "FilesAndFolders" => "查找文件和文件夹",
                _ if !r["resultScope"].is_null() => "结果内查找",
                _ if !scope.is_empty() => "按范围查找",
                _ => "仅按位置查找",
            }.to_owned()
        };
        if r["isRuleTrial"] == true { head.insert_str(0, "试查 · "); }
        tags.extend(scope);
        Some(Self { head, suffix, notes: tags.join("、") })
    }

    pub fn text(&self) -> String { format!("{}{}", self.head, self.suffix) }

    pub fn label(&self, id: &str, started: &str, collision: bool) -> String {
        let time = DateTime::parse_from_rfc3339(started).map(|t| {
            let local = t.with_timezone(&Local);
            local.format(if local.year() == Local::now().year() { "%m-%d %H:%M:%S" } else { "%Y-%m-%d %H:%M:%S" }).to_string()
        }).unwrap_or_default();
        let mut parts = Vec::new();
        if !self.head.is_empty() { parts.push(format!("{}{}", clip(&self.head, 24), self.suffix)); }
        if !time.is_empty() { parts.push(time); }
        let number = short(id);
        if !number.is_empty() { parts.push(format!("编号 {number}{}", if collision { "（同号）" } else { "" })); }
        parts.join(" · ")
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::history_tasks::History;
    use serde_json::json;

    fn summary() -> Value {
        json!({"ruleCount":0,"rootCount":1,"target":"Files","nameScope":"Name","dateKind":"Modified",
            "isRuleTrial":false,"includeSubfolders":true,"searchArchives":false,"searchMailAttachments":false})
    }

    #[test]
    fn title_cases_and_original_request_agree() {
        for (name, path, body, expected) in [
            (false,false,"","仅按位置查找"),(true,false,"","文件名称"),(true,true,"","完整路径"),
            (false,false,"Words","正文"),(true,false,"Words","文件名和正文"),(true,true,"Words","路径和正文"),
            (false,false,"FileHash","文件校验"),(true,false,"FileHash","文件名和校验"),(true,true,"FileHash","路径和校验"),
        ] {
            for n in 0..=2 {
                let mut r=summary();
                if name {r["nameContains"]=json!(" ");}
                if path {r["nameScope"]=json!("FullPath");}
                if !body.is_empty(){r["content"]=json!({"type":body,"words":["private"]});}
                r["ruleCount"]=json!(n);
                r["selectedRules"]=json!((0..n).map(|_|json!({"name":"复核"})).collect::<Vec<_>>());
                let mut label=if n==0 {expected.to_string()}else{"复核".to_owned()};
                if n==2 {label.push_str(" 等 2 个规则集");}
                if n>0 && (name || !body.is_empty()) {label.push_str(" · 另有条件");}
                assert_eq!(Topic::frozen(&r).text(),label);
                if n==2 {r["selectedRules"].as_array_mut().unwrap().truncate(1);}
                assert_eq!(Topic::projected(&r).unwrap().text(),label);
            }
        }
    }

    #[test]
    fn filters_boundaries_and_untrusted_fields() {
        for (data,expected) in [
            (json!({"nameCondition":{"type":"NoExtension"}}),"无扩展名"),
            (json!({"extensions":["","."]}),"无扩展名"),(json!({"extensions":["","pdf"]}),"文件类型"),
            (json!({"folderFilter":{}}),"所在目录筛选"),(json!({"minimumBytes":0}),"文件大小"),
            (json!({"minimumBytes":0,"dateAfter":true}),"多条件查找"),
            (json!({"modifiedBefore":true,"recentDays":true}),"修改时间"),
            (json!({"dateKind":"Accessed","datePeriod":true}),"访问时间"),
            (json!({"dateKind":"Created","dateAfter":true}),"创建时间"),
            (json!({"requiredAttributes":true}),"文件属性"),(json!({"target":"Folders"}),"查找文件夹"),
            (json!({"target":"FilesAndFolders"}),"查找文件和文件夹"),
            (json!({"searchMailAttachments":true}),"按范围查找"),
            (json!({"rootCount":0,"resultScope":true}),"结果内查找"),
            (json!({"isRuleTrial":true,"content":{"type":"Not","children":[{"words":["secret"]}]}}),"试查 · 正文"),
        ] {
            let mut r=summary();
            r.as_object_mut().unwrap().extend(data.as_object().unwrap().clone());
            assert_eq!(Topic::projected(&r).unwrap().text(),expected);
        }
        assert!(Topic::projected(&json!({})).is_none());
        let mut future=summary(); future["content"]=json!({"type":"Future"});
        assert!(Topic::projected(&future).is_none());
        assert_eq!(short("xyz"),"");
        assert_eq!(short("0123456701234567012345670123456z"),"");
        assert_eq!(clip("甲乙e\u{301}💡",4),"甲乙…");
        assert_eq!(cleaned(" 甲\u{202e}乙\n"),"甲 乙");
    }

    #[test]
    fn list_search_collision_proof_and_stale_target() {
        let mut r=summary();
        r["selectedRules"]=json!([{"name":"合同复核"}]);r["ruleCount"]=json!(1);
        r["firstRoot"]=json!(r"D:\甲、乙");r["rootCount"]=json!(2);
        let mut page=json!({"cursor":"a","nextCursor":null,"items":(1..=2).map(|i|json!({
            "id":format!("abcdefff{i:024}"),"started":"2026-12-16T02:30:01Z","status":"CompletedWithIssues",
            "location":r"D:\甲、乙、D:\丙","processed":1234,"issues":1,"matches":3,"displaySummary":r
        })).collect::<Vec<_>>()});
        let mut h=History::default();
        let v=h.search("合同 丙 ABCDEFFF",3,|op,request|{
            assert_eq!(op,"history");assert_eq!(request["includeDisplaySummary"],true);Ok(page.clone())
        }).unwrap();
        assert_eq!(v.rows.len(),2);
        assert!(!v.proof.to_string().contains("合同"));
        for row in &v.rows {
            assert!(row.collision && row.time.ends_with(":01"));
            assert_eq!(row.name.as_str(),r"D:\甲、乙");
            assert_eq!(row.location_suffix.as_str()," 等 2 处");
            assert_eq!(row.short_id.as_str(),"ABCDEFFF");
            assert!(h.comparison_task(row.key.as_str(),&v.revision).unwrap().caption(true).contains("合同复核"));
        }
        let old=h.search("合同",0,|_,_|Ok(page.clone())).unwrap();
        assert!(old.rows.is_empty());
        assert!(h.accepts(v.rows[0].key.as_str(),&v.revision).is_err());
        page["items"][0].as_object_mut().unwrap().remove("displaySummary");
        let mixed=h.search("合同",3,|_,_|Ok(page.clone())).unwrap();
        assert!(mixed.search_status.contains("标题不可用"));
        assert_eq!(mixed.rows.len(),1);
        assert!(!mixed.rows[0].collision);
        let mut normal=History::default();
        normal.read(0,"",|request|{assert!(request.get("includeDisplaySummary").is_none());Ok(page.clone())}).unwrap();
    }

    #[test]
    fn bounded_search_and_retained_task_identity() {
        let mut history=History::default();
        let mut calls=0;
        let view=history.search("不存在",3,|op,_|{
            assert_eq!(op,"history");calls+=1;
            Ok(json!({"cursor":calls.to_string(),"nextCursor":(calls+1).to_string(),
                "items":(0..50).map(|i|json!({"id":format!("{calls}-{i}"),"started":"2026-12-16T02:30:01Z",
                "location":"folder","displaySummary":summary()})).collect::<Vec<_>>()}))
        }).unwrap();
        assert_eq!(calls,10); assert!(view.more && view.rows.is_empty() && view.search_status.contains("500项"));
        let mut journal=crate::task_navigation::Journal::default();
        journal.commit(None,"id","t",None).unwrap();
        journal.describe_current(&json!({"selectedRules":[{"name":"已保存"}]}));
        journal.capture_menu(Some(("id".into(),"t".into(),crate::task_navigation::Capture::OverBudget)));
        assert_eq!(journal.topic("id","t").unwrap().text(),"已保存");
        assert!(journal.topic("id","other").is_none());
    }
}
