//! Complete one deferred observation through the Host's frozen scan request.
use super::{field, package_entry::hex, require, Result};
use chrono::{DateTime, Datelike, NaiveTime};
use serde_json::{json, Value};

pub(super) const COMMAND: &str = "complete-result";

pub(super) enum Outcome {
    Applied { item: Value, notice: String },
    Superseded { notice: String },
}

pub(super) fn complete_with(
    original: &Value,
    call: impl FnOnce(&str, Value) -> Result<Value>,
) -> Result<Outcome> {
    let job = field(original, "jobId")?;
    let id = field(original, "id")?;
    let path = field(original, "path")?;
    let sequence = original["sequence"]
        .as_i64()
        .filter(|&n| n > 0)
        .ok_or("请选择有效的检查记录。")?;
    require(
        valid_identity(job)
            && valid_identity(id)
            && !path.is_empty()
            && original["coverage"] == "Deferred"
            && original["provider"] == "text"
            && original["deferredSearch"].is_object()
            && ordinary_file(original),
        "请选择需要按需统计的普通文件。",
    )?;

    let mut reply = call(COMMAND, json!({"jobId":job,"itemId":id,"sequence":sequence}))?;
    require(
        reply["baseSequence"].as_i64() == Some(sequence)
            && (reply["reason"].is_null() || reply["reason"].is_string()),
        "统计回复与所选记录不一致。",
    )?;
    match reply["outcome"].as_str() {
        Some("Superseded") => {
            require(reply["item"].is_null(), "统计回复包含了其他检查记录。")?;
            let notice = reply["reason"].as_str().filter(|reason| !reason.is_empty())
                .unwrap_or("检查记录已有更新，请刷新列表后查看。");
            Ok(Outcome::Superseded { notice: notice.into() })
        }
        Some("Committed" | "AlreadyCommitted") => {
            let item = reply["item"].take();
            require(
                item["jobId"] == job
                    && item["id"] == id
                    && item["path"] == path
                    && item["sequence"].as_i64().is_some_and(|n| n > sequence)
                    && item["recheck"]["fromSequence"].as_i64() == Some(sequence)
                    && item["deferredSearch"].is_null()
                    && ordinary_file(&item)
                    && valid_observation(&item),
                "统计回复与所选记录不一致。",
            )?;
            let notice = notice(&item).into();
            Ok(Outcome::Applied { item, notice })
        }
        _ => Err("无法确认统计回复的状态。".into()),
    }
}

fn valid_identity(value: &str) -> bool {
    !value.trim().is_empty() && value.encode_utf16().count() <= 128 && !value.chars().any(char::is_control)
}

fn ordinary_file(item: &Value) -> bool {
    (item["isDirectory"].is_null() || item["isDirectory"] == false)
        && ["archiveMember", "mailAttachment", "linkedSource"].iter().all(|key| item[*key].is_null())
}

fn known_match(state: &Value) -> bool {
    matches!(state.as_str(), Some("Matched" | "NotMatched" | "Undetermined"))
}

fn nonnegative(value: &Value) -> bool {
    value.as_i64().is_some_and(|n| n >= 0)
}

fn valid_observation(item: &Value) -> bool {
    let coverage = item["coverage"].as_str();
    let origin = &item["recheck"];
    let observed = origin["observedAt"].as_str().and_then(|value| DateTime::parse_from_rfc3339(value).ok());
    let valid_timestamp = observed.is_some_and(|time| {
        let utc = time.naive_utc();
        (1..=9999).contains(&utc.year())
            && (utc.year() != 1 || utc.ordinal() != 1 || utc.time() != NaiveTime::MIN)
            && (1..=9999).contains(&time.year())
    });
    matches!(coverage, Some("Complete" | "Partial" | "Unreadable" | "NotScanned" | "Excluded"))
        && known_match(&item["match"])
        && (coverage != Some("Excluded") || item["match"] == "NotMatched")
        && nonnegative(&item["matchCount"])
        && item["countComplete"].is_boolean()
        && (item["reason"].is_null() || item["reason"].is_string())
        && (item["provider"].is_null() || item["provider"].is_string())
        && (item["sourceHash"].is_null() || item["sourceHash"].as_str().is_some_and(hex))
        && (item["failureKind"].is_null()
            || coverage == Some("Unreadable")
                && matches!(item["failureKind"].as_str(), Some("AccessBlocked" | "SourceMissing" | "UnsupportedFormat")))
        && valid_timestamp
        && matches!(origin["sourceRelation"].as_str(), Some("NoObservedChange" | "Changed" | "Unavailable"))
        && item["locations"].as_array().is_some_and(|locations| locations.iter().all(|location| {
            nonnegative(&location["offset"])
                && location["length"].as_i64().is_some_and(|n| (0..=i32::MAX as i64).contains(&n))
                && location["word"].is_string()
                && location["ruleIds"].as_array().is_some_and(|ids| ids.iter().all(Value::is_string))
        }))
        && item["ruleResults"].as_array().is_some_and(|rules| rules.iter().all(|rule| {
            rule["ruleId"].is_string()
                && known_match(&rule["match"])
                && nonnegative(&rule["matchCount"])
                && rule["countComplete"].is_boolean()
        }))
}

pub(super) fn notice(item: &Value) -> &'static str {
    let coverage = item["coverage"].as_str();
    match item["recheck"]["sourceRelation"].as_str() {
        Some("Changed") if coverage == Some("Excluded") => "文件已变化，当前文件不符合本次范围条件。",
        Some("Changed") if coverage == Some("Complete") => "文件已变化，已按当前内容重新检查。",
        Some("Changed") => "文件已变化，本次未能完整读取。",
        Some("Unavailable") if coverage == Some("Complete")
            && item["countComplete"] == true
            && item["sourceHash"].as_str().is_some_and(hex) => "已按当前内容重新检查，无法确认文件是否变化。",
        Some("Unavailable") if matches!(coverage, Some("Unreadable" | "NotScanned")) => "文件暂时无法读取，未能补全统计。",
        Some("Unavailable") if item["countComplete"] == false => "无法确认文件是否变化，统计尚未完整。",
        Some("Unavailable") => "无法确认文件是否变化。",
        _ => "",
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn completes_only_the_original_deferred_observation() {
        let original = json!({"jobId":"job","id":"row","path":"C:\\qa\\a.txt","sequence":4,
            "coverage":"Deferred","provider":"text","deferredSearch":{"format":2}});
        let item = json!({"jobId":"job","id":"row","path":"C:\\qa\\a.txt","sequence":7,
            "coverage":"Complete","provider":"text","match":"Matched","matchCount":3,
            "countComplete":true,"sourceHash":"A".repeat(64),"locations":[],"ruleResults":[],
            "recheck":{"fromSequence":4,"observedAt":"2026-12-04T15:00:00+08:00","sourceRelation":"Changed"}});
        for outcome in ["Committed", "AlreadyCommitted"] {
            let completed = complete_with(&original, |command, payload| {
                assert_eq!(command, COMMAND);
                assert_eq!(payload, json!({"jobId":"job","itemId":"row","sequence":4}));
                Ok(json!({"baseSequence":4,"outcome":outcome,"item":item}))
            }).unwrap();
            let Outcome::Applied { item: observed, notice } = completed else { panic!("missing observation") };
            assert_eq!(observed, item);
            assert_eq!(notice, "文件已变化，已按当前内容重新检查。");
        }
        assert!(matches!(
            complete_with(&original, |_, _| Ok(json!({"baseSequence":4,"outcome":"Superseded","item":null}))).unwrap(),
            Outcome::Superseded { notice } if !notice.is_empty()
        ));
        let mut partial = item.clone();
        partial["coverage"] = json!("Partial");
        partial["countComplete"] = json!(false);
        partial["recheck"]["sourceRelation"] = json!("Unavailable");
        assert!(matches!(
            complete_with(&original, |_, _| Ok(json!({"baseSequence":4,"outcome":"Committed","item":partial}))).unwrap(),
            Outcome::Applied { item, notice } if item["countComplete"] == false && notice.contains("尚未完整")
        ));
        for (key, value) in [("path", json!("C:\\other.txt")), ("sequence", json!(4)), ("deferredSearch", json!({})),
            ("countComplete", Value::Null), ("sourceHash", json!("invalid"))] {
            let mut wrong = item.clone();
            wrong[key] = value;
            assert!(complete_with(&original, |_, _| Ok(json!({"baseSequence":4,"outcome":"Committed","item":wrong}))).is_err());
        }
        assert!(complete_with(&original, |_, _| Ok(json!({"baseSequence":4,"outcome":"Superseded","item":item}))).is_err());
        let mut wrong = item.clone();
        wrong["recheck"]["observedAt"] = json!("0001-01-01T00:00:00+00:00");
        assert!(complete_with(&original, |_, _| Ok(json!({"baseSequence":4,"outcome":"Committed","item":wrong}))).is_err());
        assert!(complete_with(&item, |_, _| panic!("a completed row must not be submitted")).is_err());
    }
}
