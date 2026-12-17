use super::{count, field, preview_basis::{is_hash, utf8_offset}, require, Result};
use serde_json::{json, Value};
use windows::Win32::Globalization::{CompareStringOrdinal, CSTR_EQUAL};

const INVALID: &str = "暂时无法确认位置，请重新查找。";
const CHANGED: &str = "文件已变化，请重新读取后查找。";
const LAYOUT_CHANGED: &str = "内容排布反复变化，请稍后重新查找。";

#[derive(Clone, Default)]
pub(super) struct Session {
    identity: Option<Identity>,
    offset: Option<u64>,
}

#[derive(Clone)]
struct Identity {
    hash: String,
    provider: String,
    layout: String,
}

pub(super) enum Reply {
    Status(String),
    Changed(String),
    Found { text: String, start: i32, end: i32, status: String, frame: FindFrame },
}

pub(super) struct FindFrame {
    pub hash: String,
    pub provider: String,
    pub offset: u64,
    pub more: bool,
    pub layout: String,
    pub coverage: String,
}

pub(super) struct Query<'a> {
    pub job: &'a str,
    pub item: &'a str,
    pub sequence: u64,
    pub text: &'a str,
    pub backward: bool,
    pub match_case: bool,
    pub current_source: bool,
}

pub(super) fn limit_input(text: &str) -> &str {
    if text.len() <= 4096 { return text; }
    let mut units = 0;
    for (index, ch) in text.char_indices() {
        units += ch.len_utf16();
        if units > 4096 { return &text[..index]; }
    }
    text
}

fn reason(response: &Value, fallback: &str) -> String {
    response["reason"].as_str().filter(|text| !text.is_empty()).unwrap_or(fallback).into()
}

fn find_identity(response: &Value, expected: Option<&Identity>) -> Result<Identity> {
    let hash = field(response, "sourceHash")?;
    let provider = field(response, "provider")?;
    let layout = field(response, "layoutHash")?;
    require(is_hash(hash) && is_hash(layout) && matches!(provider, "text" | "document:segments-v1") &&
        expected.is_none_or(|value| hash.eq_ignore_ascii_case(&value.hash) &&
            provider == value.provider && layout.eq_ignore_ascii_case(&value.layout)), INVALID)?;
    Ok(Identity { hash: hash.into(), provider: provider.into(), layout: layout.into() })
}

fn verified_selection(text: &str, context_offset: u64, hit: u64, needle: &str, match_case: bool) -> Result<(i32, i32)> {
    let start = hit.checked_sub(context_offset).ok_or(INVALID)?;
    let end = start + needle.encode_utf16().count() as u64;
    let start = utf8_offset(text, start).ok_or(INVALID)?;
    let end = utf8_offset(text, end).ok_or(INVALID)?;
    let displayed = &text[start..end];
    let same = if match_case || displayed == needle {
        displayed == needle
    } else {
        let lhs: Vec<_> = displayed.encode_utf16().collect();
        let rhs: Vec<_> = needle.encode_utf16().collect();
        // Both slices come from the same bounded UTF-16 length validated for the Host request.
        (unsafe { CompareStringOrdinal(&lhs, &rhs, true) }) == CSTR_EQUAL
    };
    require(same, "位置无法确认，请重新读取或查找。")?;
    Ok((i32::try_from(start)?, i32::try_from(end)?))
}

impl Session {
    pub(super) fn hit_for(&self, hash: &str, provider: &str, layout: &str) -> Option<u64> {
        let known = self.identity.as_ref()?;
        (known.hash.eq_ignore_ascii_case(hash) && known.provider == provider &&
            known.layout.eq_ignore_ascii_case(layout)).then_some(self.offset).flatten()
    }

    // A saved hit is an exact anchor. A wrapped or later hit must not silently replace it.
    pub(super) fn confirm(query: Query<'_>, hash: &str, provider: &str, layout: &str,
        coverage: &str, offset: u64, read: impl FnOnce(Value) -> Result<Value>) -> Result<Self> {
        let units = query.text.encode_utf16().count() as u64;
        require((1..=4096).contains(&units) && offset <= i64::MAX as u64 - units, INVALID)?;
        let expected = Identity { hash: hash.into(), provider: provider.into(), layout: layout.into() };
        let response = read(json!({"jobId":query.job,"itemId":query.item,"sequence":query.sequence,
            "text":query.text,"matchCase":query.match_case,"startOffset":offset,"backward":false,
            "expectedSourceHash":hash,"expectedProvider":provider,"expectedLayoutHash":layout,
            "requireLayout":true,"currentSource":query.current_source}))?;
        require(response["sourceChanged"] == false && response["layoutChanged"] == false &&
            response["coverage"] == coverage && matches!(coverage,"Complete"|"Partial") &&
            response["wrapped"] == false && response["hit"]["offset"] == offset &&
            response["hit"]["length"] == units, INVALID)?;
        let identity = find_identity(&response, Some(&expected))?;
        Ok(Self { identity: Some(identity), offset: Some(offset) })
    }

    pub fn find(&mut self, query: Query<'_>, read: impl FnMut(&str, Value) -> Result<Value>) -> Result<Reply> {
        self.search(query, None, read)
    }

    pub fn find_bound(&mut self, query: Query<'_>, hash: &str, provider: &str,
        read: impl FnMut(&str, Value) -> Result<Value>) -> Result<Reply> {
        self.search(query, Some((hash, provider)), read)
    }

    fn search(&mut self, query: Query<'_>, bound: Option<(&str, &str)>,
        mut read: impl FnMut(&str, Value) -> Result<Value>) -> Result<Reply> {
        let length = query.text.encode_utf16().count() as u64;
        require((1..=4096).contains(&length), "请输入有效的查找文字，最多4096个字符。")?;
        require((1..=i64::MAX as u64).contains(&query.sequence), INVALID)?;
        let edge = if query.backward { i64::MAX as u64 } else { 0 };
        for attempt in 0..=1 {
            let start = self.offset.map_or(edge, |offset| {
                if query.backward { offset } else { (offset + 1).min(i64::MAX as u64) }
            });
            let mut request = json!({"jobId":query.job,"itemId":query.item,"sequence":query.sequence,
                "text":query.text,"startOffset":start,"backward":query.backward,"matchCase":query.match_case,
                "requireLayout":true,"currentSource":query.current_source});
            let source = bound.or_else(|| self.identity.as_ref().map(|prior| (prior.hash.as_str(), prior.provider.as_str())));
            if let Some((hash, provider)) = source {
                request["expectedSourceHash"] = json!(hash);
                request["expectedProvider"] = json!(provider);
            }
            if let Some(prior) = &self.identity {
                request["expectedLayoutHash"] = json!(prior.layout);
            }
            let response = read("findInFile", request)?;
            if response["sourceChanged"] == true {
                *self = Self::default();
                return Ok(Reply::Changed(reason(&response, CHANGED)));
            }
            if response["layoutChanged"] == true {
                if bound.is_some() { return Ok(Reply::Changed(reason(&response, CHANGED))); }
                *self = Self::default();
                continue;
            }
            require(response["sourceChanged"] == false && response["layoutChanged"] == false, INVALID)?;
            let coverage = field(&response, "coverage")?;
            let partial = coverage == "Partial";
            if !matches!(coverage, "Complete" | "Partial") {
                require(response["hit"].is_null() && matches!(coverage, "Unreadable" | "NotScanned" | "Excluded"), INVALID)?;
                *self = Self::default();
                let fallback = if coverage == "Excluded" { "此文件已排除，本次未读取。" }
                    else { "暂时无法读取此文件，请重新选择。" };
                return Ok(Reply::Status(reason(&response, fallback)));
            }
            let identity = find_identity(&response, self.identity.as_ref())?;
            if bound.is_some_and(|(hash, provider)| !identity.hash.eq_ignore_ascii_case(hash) || identity.provider != provider) {
                return Ok(Reply::Changed(CHANGED.into()));
            }
            if response["hit"].is_null() {
                self.identity = Some(identity);
                self.offset = None;
                return Ok(Reply::Status(if partial { "在已读取内容中未找到，其余内容尚未确认。" }
                    else { "未找到。" }.into()));
            }
            let hit = &response["hit"];
            let offset = count(hit, "offset")?;
            require(count(hit, "length")? == length && offset <= i64::MAX as u64 - length, INVALID)?;
            let wrapped = response["wrapped"].as_bool().ok_or(INVALID)?;
            let requested_offset = offset.saturating_sub(400).min(i64::MAX as u64 - 65537);
            let context = read("preview", json!({"jobId":query.job,"itemId":query.item,"sequence":query.sequence,
                "offset":requested_offset,"characters":65536,
                "expectedSourceHash":identity.hash,"expectedProvider":identity.provider,
                "expectedLayoutHash":identity.layout,"findLayout":true,"currentSource":query.current_source}))?;
            if context["sourceChanged"] == true {
                *self = Self::default();
                return Ok(Reply::Changed(reason(&context, CHANGED)));
            }
            if context["layoutChanged"] == true {
                if bound.is_some() { return Ok(Reply::Changed(reason(&context, CHANGED))); }
                *self = Self::default();
                continue;
            }
            require(context["sourceChanged"] == false && context["layoutChanged"] == false, INVALID)?;
            if context["contentStatus"] != "Available" {
                *self = Self::default();
                return Ok(Reply::Status(reason(&context, "暂时无法读取当前内容，请稍后重试。")));
            }
            let context_coverage = field(&context, "layoutCoverage")?;
            require(field(&context, "layoutHash")?.eq_ignore_ascii_case(&identity.layout) &&
                matches!(context_coverage, "Complete" | "Partial"), INVALID)?;
            if bound.is_some() && (context_coverage != coverage || context["partialReadBoundary"] == true) {
                return Ok(Reply::Changed(CHANGED.into()));
            }
            let text = field(&context, "text")?;
            let context_offset = count(&context, "offset")?;
            require(text.encode_utf16().count() <= 65536 &&
                (requested_offset.saturating_sub(1)..=requested_offset).contains(&context_offset), INVALID)?;
            let (start, end) = verified_selection(text, context_offset, offset, query.text, query.match_case)?;
            let location = hit["location"].as_str().map(str::to_owned).unwrap_or_else(|| format!("字符 {}", offset + 1));
            require(location.encode_utf16().count() <= 1024, INVALID)?;
            let prefix = if attempt == 1 { "内容排布已变化，从头查找 · " } else { "" };
            let progress = if partial { "在已读取内容中找到 · " } else { "已找到 · " };
            let wrap = match (wrapped, partial) {
                (true, true) => "（已在已读取内容中循环）",
                (true, false) => "（已循环）",
                (false, _) => "",
            };
            let frame = FindFrame { offset: context_offset, more: context["hasMore"].as_bool().ok_or(INVALID)?,
                hash: identity.hash.clone(), provider: identity.provider.clone(),
                layout: identity.layout.clone(), coverage: context_coverage.into() };
            self.offset = Some(offset);
            self.identity = Some(identity);
            let status = if bound.is_some() { format!("{}{} · {location}",
                if partial { "在已读取内容中找到" } else { "已找到" }, if wrapped { "（已循环）" } else { "" }) }
                else { format!("{prefix}{progress}{location}{wrap}") };
            return Ok(Reply::Found { text: text.into(), start, end, status, frame });
        }
        Ok(Reply::Status(LAYOUT_CHANGED.into()))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn query(backward: bool, match_case: bool) -> Query<'static> {
        Query { job: "original-job", item: "original-item", sequence: 44, text: "a🧭",
            backward, match_case, current_source: false }
    }

    fn hit(hash: &str, layout: &str, wrapped: bool) -> Value {
        json!({"sourceChanged":false,"layoutChanged":false,"coverage":"Complete","sourceHash":hash,
            "provider":"text","layoutHash":layout,"hit":{"offset":1,"length":3,"location":"第 1 行"},"wrapped":wrapped})
    }

    #[test]
    fn task_find_resume_requires_exact_utf16_hit_and_coverage() {
        let hash = "A".repeat(64);
        let layout = "B".repeat(64);
        let verify = |reply: Value| Session::confirm(query(false, true), &hash,"text",&layout,"Complete",1,|r|{
            assert_eq!(r["startOffset"],1);
            assert_eq!(r["matchCase"],true);
            assert_eq!(r["expectedLayoutHash"],layout);
            Ok(reply)
        });
        let ok = hit(&hash,&layout,false);
        assert_eq!(verify(ok.clone()).unwrap().hit_for(&hash,"text",&layout),Some(1));
        for (key,value) in [("coverage",json!("Partial")),("wrapped",json!(true)),("layoutChanged",json!(true)),
            ("hit",json!({"offset":2,"length":3})),("hit",json!({"offset":1,"length":2})),("sourceHash",json!("C".repeat(64)))] {
            let mut reply=ok.clone();
            reply[key]=value;
            assert!(verify(reply).is_err());
        }
    }

    #[test]
    fn selected_bytes_and_direction_come_from_verified_host_layout() {
        let hash = "A".repeat(64);
        let layout = "B".repeat(64);
        let mut session = Session::default();
        for (backward, boundary) in [(false, 0), (false, 2), (true, 1)] {
            let result = session.find(query(backward, false), |command, payload| {
                assert_eq!(payload["jobId"], "original-job");
                assert_eq!(payload["itemId"], "original-item");
                assert_eq!(payload["sequence"], 44);
                if command == "findInFile" {
                    assert_eq!(payload["startOffset"], boundary);
                    assert_eq!(payload["backward"], backward);
                    if boundary != 0 { assert_eq!(payload["expectedLayoutHash"], layout); }
                    Ok(hit(&hash, &layout, backward))
                } else {
                    assert_eq!(command, "preview");
                    assert_eq!(payload["expectedSourceHash"], hash);
                    assert_eq!(payload["expectedLayoutHash"], layout);
                    Ok(json!({"sourceChanged":false,"layoutChanged":false,"layoutHash":layout,"layoutCoverage":"Complete",
                        "contentStatus":"Available","offset":0,"text":"xA🧭--","hasMore":false}))
                }
            }).unwrap();
            let Reply::Found { text, start, end, status, .. } = result else { panic!("missing selection") };
            assert_eq!(&text[start as usize..end as usize], "A🧭");
            assert_eq!(status.ends_with("（已循环）"), backward);
        }
        assert!(verified_selection("xA🧭--", 0, 1, "a🧭", true).is_err());
        assert!(verified_selection("xA🧭--", 0, 3, "a🧭", false).is_err());
        let input = format!("{}🧭!", "a".repeat(4095));
        assert_eq!(limit_input(&input).len(), 4095);
    }

    #[test]
    fn a_changed_layout_restarts_find_and_never_uses_the_old_excerpt() {
        let hash = "A".repeat(64);
        let layout = "B".repeat(64);
        let mut session = Session {
            identity: Some(Identity { hash: hash.clone(), provider: "text".into(), layout: layout.clone() }),
            offset: Some(100),
        };
        let mut calls = 0;
        let result = session.find(query(false, false), |command, payload| {
            calls += 1;
            match calls {
                1 => {
                    assert_eq!(command, "findInFile");
                    assert_eq!(payload["startOffset"], 101);
                    Ok(hit(&hash, &layout, true))
                }
                2 => {
                    assert_eq!(command, "preview");
                    Ok(json!({"sourceChanged":false,"layoutChanged":true}))
                }
                3 => {
                    assert_eq!(command, "findInFile");
                    assert_eq!(payload["startOffset"], 0);
                    assert!(payload["expectedLayoutHash"].is_null());
                    Ok(json!({"sourceChanged":true,"layoutChanged":false}))
                }
                _ => panic!("stale excerpt was requested"),
            }
        }).unwrap();
        assert!(matches!(result, Reply::Changed(_)));
        assert_eq!(calls, 3);
        assert!(session.identity.is_none() && session.offset.is_none());
    }

    #[test]
    fn detached_find_pins_first_request_and_rejects_changed_context_without_retry() {
        let hash = "A".repeat(64);
        let layout = "B".repeat(64);
        let mut session = Session::default();
        let mut calls = 0;
        let reply = session.find_bound(query(false, true), &hash, "text", |command, payload| {
            calls += 1;
            assert_eq!(payload["expectedSourceHash"], hash);
            assert_eq!(payload["expectedProvider"], "text");
            match (calls, command) {
                (1, "findInFile") => {
                    assert!(payload["expectedLayoutHash"].is_null());
                    Ok(hit(&hash, &layout, false))
                }
                (2, "preview") => {
                    assert_eq!(payload["expectedLayoutHash"], layout);
                    Ok(json!({"sourceChanged":false,"layoutChanged":true}))
                }
                _ => panic!("detached find retried a changed layout"),
            }
        }).unwrap();
        assert!(matches!(reply, Reply::Changed(_)));
        assert_eq!(calls, 2);
        assert!(session.identity.is_none() && session.offset.is_none());
    }
}
