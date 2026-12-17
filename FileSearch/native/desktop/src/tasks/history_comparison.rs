//! Read-only pages of the Host's saved observations. Ordinary result state is owned separately.
use super::{field, require, Result};
use super::result_source_path::member_display_path;
use chrono::{DateTime, FixedOffset, Local};
use serde_json::{json, Value};

const PAGE_SIZE: usize = 32;
const CHANGE: [&str; 5] = ["NewMatch", "StillMatched", "NoLongerMatched", "StillNotMatched", "Undetermined"];
const LABEL: [&str; 6] = ["全部对照", "新增命中", "仍有命中", "未再发现", "两次均未命中", "无法确定"];

#[derive(Clone)]
pub(super) struct Task {
    pub id: String,
    pub started: DateTime<FixedOffset>,
    pub location: String,
    pub topic: String,
}

impl Task {
    pub fn caption(&self, collision: bool) -> String {
        let mut parts = Vec::new();
        if !self.topic.is_empty() { parts.push(self.topic.clone()); }
        parts.push(self.location.clone());
        parts.push(self.started.with_timezone(&Local).format("%Y-%m-%d %H:%M:%S").to_string());
        let number = super::history_caption::short(&self.id);
        if !number.is_empty() { parts.push(format!("编号 {number}{}", if collision { "（同号）" } else { "" })); }
        parts.join(" · ")
    }
}

#[derive(Clone, Default)]
struct Query {
    context: Option<Value>,
    cursor: Option<String>,
    trail: Vec<Option<String>>,
    filter: usize,
    confirmed: bool,
}

pub(super) enum Action {
    First,
    Previous,
    Next,
    Recapture,
    Retry,
    Filter(usize, bool),
}

pub(super) struct Observation {
    pub detail: String,
    source: Value,
}

const PREVIEW_LENGTH: u64 = 32768;

pub(super) enum PreviewAction { First, Previous, Next, Reload }

struct Frame {
    offset: u64,
    length: u64,
    layout: String,
    more: bool,
    previous: Vec<u64>,
    text: String,
}

#[derive(Default)]
pub(super) struct Preview {
    target: Option<Value>,
    frame: Option<Frame>,
    pub status: String,
}

impl Preview {
    fn new(observation: Option<&Observation>) -> Self {
        let (target, status) = match observation.map(|value| &value.source) {
            None => (None, "该次扫描没有对应观察，不能显示或推测该次正文。"),
            Some(source) if source["isDirectory"] == true || !matches!(source["provider"].as_str(), Some("text" | "document:segments-v1")) =>
                (None, "该观察没有可核对的正文读取方式，仅显示记录信息。"),
            Some(source) if !source["sourceHash"].as_str().is_some_and(is_hash) || source["hasDeferredRead"] == true
                || !matches!(source["coverage"].as_str(), Some("Complete" | "Partial")) || source["sourceRelation"] == "Unavailable" =>
                (None, "该观察缺少可校验正文或未完成读取，不能用当前文件替代历史内容。"),
            Some(source) => (Some(source.clone()), "正在核对这一侧的原观察来源。"),
        };
        Self { target, frame: None, status: status.into() }
    }

    pub fn render(&self) -> (&str, bool, bool, bool, bool) {
        let first = self.frame.is_some();
        let previous = self.frame.as_ref().is_some_and(|frame| !frame.previous.is_empty());
        let more = self.frame.as_ref().is_some_and(|frame| frame.more);
        (self.frame.as_ref().map_or("", |frame| frame.text.as_str()), first, previous, more, self.target.is_some())
    }

    pub fn read(&mut self, action: PreviewAction, fetch: impl FnOnce(Value) -> Result<Value>) -> Result<()> {
        let Some(target) = &self.target else { return Ok(()) };
        let (offset, layout, previous) = match (action, &mut self.frame) {
            (PreviewAction::Reload, frame) => { *frame = None; (0, None, vec![]) }
            (PreviewAction::First, Some(frame)) => (0, Some(frame.layout.as_str()), vec![]),
            (PreviewAction::Previous, Some(frame)) => {
                let mut previous = frame.previous.clone();
                let Some(offset) = previous.pop() else { return Ok(()) };
                (offset, Some(frame.layout.as_str()), previous)
            }
            (PreviewAction::Next, Some(frame)) if frame.more => {
                let mut previous = frame.previous.clone();
                if previous.len() == 256 { previous.remove(0); }
                previous.push(frame.offset);
                (frame.offset + frame.length, Some(frame.layout.as_str()), previous)
            }
            _ => return Ok(()),
        };
        let hash = field(target, "sourceHash")?;
        let provider = field(target, "provider")?;
        let response = fetch(json!({
            "jobId": target["jobId"], "itemId": target["itemId"], "sequence": target["sequence"],
            "offset": offset, "characters": PREVIEW_LENGTH, "bindContentIdentity": true,
            "expectedSourceHash": layout.map(|_| hash), "expectedProvider": layout.map(|_| provider),
            "expectedContentLayoutHash": layout,
        }))?;
        let actual_layout = response["contentLayoutHash"].as_str().filter(|value| is_hash(value));
        let available = response["contentStatus"] == "Available" && response["sourceChanged"] == false
            && ["contentIdentityChanged", "contentLayoutChanged", "layoutChanged", "partialReadBoundary"].iter()
                .all(|flag| response[flag] != true)
            && response["contentProvider"] == provider
            && response["contentSourceHash"].as_str().is_some_and(|value| value.eq_ignore_ascii_case(hash))
            && actual_layout.is_some_and(|value| layout.is_none_or(|expected| value.eq_ignore_ascii_case(expected)));
        if !available {
            self.frame = None;
            let reason = response["reason"].as_str().unwrap_or("原版本内容可能已变化或未留存。");
            self.status = format!("无法核对该次观察的原内容，不显示当前文件来替代它。 {}", short_read_reason(reason));
            return Ok(());
        }
        let text = field(&response, "text")?;
        let length = text.encode_utf16().count() as u64;
        let more = response["hasMore"].as_bool().ok_or("正文分段状态无效。")?;
        require(response["offset"].as_u64() == Some(offset) && length <= PREVIEW_LENGTH
            && offset <= i64::MAX as u64 - length && (length > 0 || !more), "正文分段边界无效。")?;
        if length == 0 && offset > 0 {
            if let Some(frame) = &mut self.frame { frame.more = false; }
        } else {
            self.frame = Some(Frame { offset, length, layout: actual_layout.unwrap_or_default().to_owned(), more, previous, text: text.into() });
        }
        self.status = "本次读取的内容摘要与该次观察相符，显示当前读取器核对的文字；不是另存的历史正文副本。".into();
        if target["coverage"] == "Partial" { self.status.push_str(" 原观察仅部分读取，变化结论仍未确认。"); }
        if let Some(reason) = response["reason"].as_str().filter(|reason| !reason.is_empty()) {
            self.status.push(' ');
            self.status.push_str(&short_read_reason(reason));
        }
        Ok(())
    }
}

pub(super) struct Row {
    pub path: String,
    pub change: &'static str,
    pub confirmed: bool,
    pub reason: String,
    pub observations: [Option<Observation>; 2],
}

struct Page {
    query: Query,
    next: Option<String>,
    rows: Vec<Row>,
    examined: u64,
}

pub(super) struct Comparison {
    tasks: [Task; 2],
    last: Query,
    page: Option<Page>,
    pub previews: [Preview; 2],
}

impl Comparison {
    pub fn new(first: Task, second: Task) -> Result<Self> {
        require(first.id != second.id, "请选择两条不同记录。")?;
        let tasks = if first.started <= second.started { [first, second] } else { [second, first] };
        Ok(Self { tasks, last: Query::default(), page: None, previews: Default::default() })
    }

    pub fn read(&mut self, action: Action, fetch: impl FnOnce(Value) -> Result<Value>) -> Result<()> {
        let reset = |query: &mut Query| { query.cursor = None; query.trail.clear(); };
        let mut query = match action {
            Action::Retry | Action::Recapture => self.last.clone(),
            _ => self.page.as_ref().ok_or("请先读取对照结果。")?.query.clone(),
        };
        match action {
            Action::First => reset(&mut query),
            Action::Previous => query.cursor = query.trail.pop().ok_or("没有上一页。")?,
            Action::Next => {
                let next = self.page.as_ref().and_then(|page| page.next.clone()).ok_or("没有下一页。")?;
                if query.trail.len() == 256 { query.trail.remove(0); }
                let previous = query.cursor.replace(next);
                query.trail.push(previous);
            }
            Action::Recapture => { reset(&mut query); query.context = None; }
            Action::Retry => (),
            Action::Filter(filter, confirmed) => {
                require(filter < LABEL.len(), "对照筛选无效。")?;
                reset(&mut query);
                query.filter = filter;
                query.confirmed = confirmed;
            }
        }
        self.last = query.clone();
        let change = query.filter.checked_sub(1).map(|index| CHANGE[index]);
        let context = query.context.as_ref().unwrap_or(&Value::Null);
        let response = fetch(json!({
            "earlierJobId": self.tasks[0].id, "laterJobId": self.tasks[1].id,
            "earlierBoundary": context["earlier"]["boundary"], "laterBoundary": context["later"]["boundary"],
            "cursor": query.cursor, "change": change, "confirmedOnly": query.confirmed, "pageSize": PAGE_SIZE,
        }))?;
        let context = &response["context"];
        require(query.context.as_ref().is_none_or(|fixed| fixed == context), "对照边界已变化。")?;
        for (side, task) in ["earlier", "later"].into_iter().zip(&self.tasks) {
            let stamp = &context[side];
            require(stamp["jobId"] == task.id && timestamp(stamp, "started")? == task.started
                && stamp["boundary"].as_i64().is_some_and(|boundary| boundary >= 0)
                && ["locationsHash", "conditionsHash"].iter().all(|key| {
                    stamp[key].as_str().is_some_and(is_hash)
                }), "后台返回的对照任务或保存边界不同。")?;
        }
        let items = response["rows"].as_array().ok_or("对照行无效。")?;
        let examined = response["examinedPairs"].as_u64().ok_or("对照检查数量无效。")?;
        require(items.len() <= PAGE_SIZE && (items.len() as u64..=256).contains(&examined), "对照检查数量无效。")?;
        let next = if response["nextCursor"].is_null() {
            None
        } else {
            let cursor = field(&response, "nextCursor")?;
            require(examined > 0 && !cursor.is_empty() && cursor.encode_utf16().count() <= 8192
                && !cursor.chars().any(char::is_control) && query.cursor.as_deref() != Some(cursor)
                && !query.trail.iter().any(|entry| entry.as_deref() == Some(cursor)), "对照分页标记无效。")?;
            Some(cursor.to_owned())
        };
        let rows = items.iter().map(|value| {
            let decision = &value["decision"];
            let kind = field(decision, "change")?;
            let label = CHANGE.iter().position(|candidate| *candidate == kind).ok_or("未知的保存观察变化。")? + 1;
            let confirmed = decision["confirmed"].as_bool().ok_or("对照确认状态无效。")?;
            let reasons = decision["reasons"].as_array().ok_or("对照原因无效。")?;
            require(change.is_none_or(|filter| filter == kind) && (!query.confirmed || confirmed)
                && reasons.len() <= 14 && (!confirmed || (kind != "Undetermined" && reasons.is_empty())), "对照行与已采用筛选不一致。")?;
            let observations = [observation(value, context, "earlier")?, observation(value, context, "later")?];
            let source = observations[0].as_ref().or(observations[1].as_ref()).ok_or("该行没有对应观察。")?;
            let saved_path = field(&source.source, "path")?;
            let path = member_display_path(&source.source).unwrap_or_else(|| saved_path.to_owned());
            let reason = if confirmed { "仅比较两次保存观察，不说明当前状态。".into() }
                else { reasons.iter().map(|reason| change_reason(reason.as_str().unwrap_or_default())).collect::<Vec<_>>().join("\n") };
            Ok(Row { path, change: LABEL[label], confirmed, reason, observations })
        }).collect::<Result<Vec<_>>>()?;
        query.context = Some(context.clone());
        self.last = query.clone();
        self.page = Some(Page { query, next, rows, examined });
        Ok(())
    }

    pub fn rows(&self) -> &[Row] { self.page.as_ref().map_or(&[], |page| page.rows.as_slice()) }

    pub fn select(&mut self, index: usize) {
        self.previews = self.rows().get(index).map_or_else(Default::default, |row| {
            row.observations.each_ref().map(|observation| Preview::new(observation.as_ref()))
        });
    }

    pub fn navigation(&self) -> (bool, bool, bool) {
        self.page.as_ref().map_or((false, false, false), |page| (true, !page.query.trail.is_empty(), page.next.is_some()))
    }

    pub fn summary(&self) -> String {
        let [earlier, later] = &self.tasks;
        let collision = !super::history_caption::collisions([earlier.id.as_str(),later.id.as_str()].into_iter()).is_empty();
        let scope = format!("前次：{}\n后次：{}", earlier.caption(collision), later.caption(collision));
        let Some(page) = &self.page else { return scope };
        let context = page.query.context.as_ref().expect("accepted page has a fixed context");
        let locations = if context["earlier"]["locationsHash"] == context["later"]["locationsHash"] { "相同" } else { "不同" };
        let conditions = if context["earlier"]["conditionsHash"] == context["later"]["conditionsHash"] {
            "完整查找条件相同。"
        } else { "查找条件不同，不能确认变化。" };
        let confirmed = if page.query.confirmed { "仅已确认" } else { "包括未确认" };
        format!("{scope}\n保存的位置范围{locations}；{conditions}\n已显示筛选：{}，{confirmed}。", LABEL[page.query.filter])
    }

    pub fn status(&self) -> String {
        let Some(page) = &self.page else { return "正在读取对照。".into() };
        if page.rows.is_empty() && page.next.is_some() {
            return format!("本段检查 {} 对，没有符合筛选的项目；可继续下一段，尚未遍历全部。", page.examined);
        }
        let end = if page.next.is_some() { "可继续下一页，当前不是全部数量。" } else { "已到此筛选范围末尾。" };
        format!("本页 {} 对，检查 {} 对。{end} 已确认仅表示两次保存观察的比较，不代表当前文件状态。", page.rows.len(), page.examined)
    }
}

fn timestamp(value: &Value, key: &str) -> Result<DateTime<FixedOffset>> {
    Ok(DateTime::parse_from_rfc3339(field(value, key)?)?)
}

fn is_hash(value: &str) -> bool {
    value.len() == 64 && value.bytes().all(|byte| byte.is_ascii_hexdigit())
}

fn short_read_reason(value: &str) -> String {
    if value.encode_utf16().count() <= 300 { return value.to_owned(); }
    let mut remaining = 299usize;
    let boundary = value.char_indices().find_map(|(byte, character)| {
        if let Some(left) = remaining.checked_sub(character.len_utf16()) {
            remaining = left;
            None
        } else {
            Some(byte)
        }
    }).unwrap_or(value.len());
    format!("{}…", &value[..boundary])
}

fn change_reason(reason: &str) -> &'static str {
    match reason {
        "LocationsDiffer" => "两次查找的位置或范围不同。",
        "ConditionsDiffer" => "两次冻结的查找条件不同。",
        "ScanNotFinished" => "至少一次扫描尚未完整结束。",
        "ObservationTimesOverlap" => "两次观察的时间范围重叠或无法确认先后。",
        "EarlierObservationMissing" => "前次没有对应观察，不能确认这是新出现的命中。",
        "LaterObservationMissing" => "后次没有对应观察。删除、改名、未枚举或范围不可用尚不能区分，不等于已消失。",
        "EarlierReadIncomplete" => "前次对应项目未完整检查。",
        "LaterReadIncomplete" => "后次对应项目未完整检查。",
        "EarlierSourceUnavailable" => "前次重新检查时来源不可用，不据此认定文件已删除。",
        "LaterSourceUnavailable" => "后次重新检查时来源不可用，不据此认定文件已删除。",
        "SourceChangedDuringRead" => "读取期间来源发生变化，不能确认变化结论。",
        "ReaderIdentityUnconfirmed" => "两次读取方式不同或缺少读取身份。",
        "ContainerVersionChanged" => "容器版本改变，不能仅凭同名和成员顺序认定为同一内部项目。",
        "RetiredObservation" => "内部项目已退出当前结果，不等于其内容已消失。",
        _ => "比较依据无法确认。",
    }
}

fn observation(row: &Value, context: &Value, side: &str) -> Result<Option<Observation>> {
    let source = &row[side];
    if source.is_null() { return Ok(None); }
    let stamp = &context[side];
    let id = field(source, "itemId")?;
    let path = field(source, "path")?;
    let sequence = source["sequence"].as_i64().ok_or("保存观察序号无效。")?;
    require(source["jobId"] == stamp["jobId"] && !id.is_empty() && id.encode_utf16().count() <= 256
        && !path.is_empty() && path.encode_utf16().count() <= 32760 && !path.contains('\0')
        && sequence > 0 && stamp["boundary"].as_i64().is_some_and(|boundary| sequence <= boundary), "保存观察超出该任务的对照边界。")?;
    let started = timestamp(stamp, "started")?.with_timezone(&Local);
    let modified = timestamp(source, "modified")?.with_timezone(&Local);
    let mut detail = format!("扫描：{}\n观察序号：{sequence}", started.format("%Y-%m-%d %H:%M:%S"));
    if !source["recheckedAt"].is_null() {
        let rechecked = timestamp(source, "recheckedAt")?.with_timezone(&Local);
        detail.push_str(&format!(" · 重查：{}", rechecked.format("%Y-%m-%d %H:%M:%S")));
    }
    detail.push_str(&format!("\n文件修改时间：{}", modified.format("%Y-%m-%d %H:%M:%S")));
    Ok(Some(Observation { detail, source: source.clone() }))
}

#[cfg(test)]
mod tests {
    use super::*;

    const DAY1: &str = "2026-12-01T12:00:00+08:00";
    const DAY2: &str = "2026-12-02T12:00:00+08:00";

    fn task(id: &str, date: &str) -> Task {
        Task { id: id.into(), topic: String::new(), started: DateTime::parse_from_rfc3339(date).unwrap(), location: r"C:\fixtures".into() }
    }

    fn response() -> Value {
        let stamp = |id: &str, started: &str| json!({"jobId": id, "boundary": 3, "started": started,
            "locationsHash": "A".repeat(64), "conditionsHash": "B".repeat(64)});
        let observation = |id: &str, item: &str| json!({"jobId": id, "itemId": item, "sequence": 2,
            "path": r"C:\fixtures\note.txt", "modified": DAY1, "provider": "text", "sourceHash": "C".repeat(64),
            "isDirectory": false, "coverage": "Complete", "hasDeferredRead": false});
        json!({"context": {"earlier": stamp("old", DAY1), "later": stamp("new", DAY2)}, "examinedPairs": 1,
            "nextCursor": "next", "rows": [{"earlier": observation("old", "left"), "later": observation("new", "right"),
                "decision": {"change": "StillMatched", "confirmed": true, "reasons": []}}]})
    }

    #[test]
    fn failed_page_keeps_displayed_scope_and_retries_exact_cursor() {
        assert!(Comparison::new(task("old", DAY1), task("old", DAY1)).is_err());
        let mut comparison = Comparison::new(task("new", DAY2), task("old", DAY1)).unwrap();
        comparison.read(Action::Retry, |request| {
            assert_eq!(request["earlierJobId"], "old");
            assert_eq!(request["laterJobId"], "new");
            assert!(request["earlierBoundary"].is_null());
            Ok(response())
        }).unwrap();
        let first = comparison.summary();
        assert_eq!(comparison.navigation(), (true, false, true));
        let mut failed = Value::Null;
        assert!(comparison.read(Action::Next, |request| {
            failed = request;
            let mut result = response();
            result["context"]["earlier"]["boundary"] = json!(4);
            Ok(result)
        }).is_err());
        assert_eq!(comparison.summary(), first);
        assert_eq!(comparison.rows().len(), 1);
        comparison.read(Action::Retry, |request| {
            assert_eq!(request, failed);
            let mut result = response(); result["nextCursor"] = Value::Null;
            Ok(result)
        }).unwrap();
        assert_eq!(comparison.navigation(), (true, true, false));
        comparison.read(Action::Previous, |request| { assert!(request["cursor"].is_null()); Ok(response()) }).unwrap();
        comparison.read(Action::Filter(2, true), |request| {
            assert_eq!(request["change"], "StillMatched");
            assert_eq!(request["confirmedOnly"], true);
            assert_eq!(request["earlierBoundary"], 3);
            Ok(response())
        }).unwrap();
        comparison.read(Action::First, |request| { assert!(request["cursor"].is_null()); Ok(response()) }).unwrap();
        comparison.read(Action::Recapture, |request| {
            assert!(request["earlierBoundary"].is_null() && request["laterBoundary"].is_null());
            assert_eq!(request["change"], "StillMatched");
            Ok(response())
        }).unwrap();
    }

    #[test]
    fn unconfirmed_row_retains_its_observation_path_and_ordered_reasons() {
        let mut comparison = Comparison::new(task("old", DAY1), task("new", DAY2)).unwrap();
        comparison.read(Action::Retry, |_| {
            let mut page = response();
            let row = &mut page["rows"][0];
            row["earlier"]["archiveMember"] = json!({"containerPath": r"C:\fixtures\pack.zip", "entryName": "dir/note.txt"});
            row["later"] = Value::Null;
            row["decision"] = json!({"change":"NoLongerMatched","confirmed":false,
                "reasons":["LocationsDiffer", "LaterObservationMissing"]});
            Ok(page)
        }).unwrap();
        let row = &comparison.rows()[0];
        assert_eq!(row.path, r"C:\fixtures\pack.zip\dir\note.txt");
        assert_eq!(row.reason, "两次查找的位置或范围不同。\n后次没有对应观察。删除、改名、未枚举或范围不可用尚不能区分，不等于已消失。");
        assert!(row.observations[0].as_ref().unwrap().detail.contains("观察序号：2"));
    }

    #[test]
    fn each_preview_uses_its_observation_and_clears_changed_content() {
        let mut comparison = Comparison::new(task("old", DAY1), task("new", DAY2)).unwrap();
        comparison.read(Action::Retry, |_| Ok(response())).unwrap();
        comparison.select(0);
        let frame = |offset: u64, text: &str, more: bool| json!({"contentStatus": "Available", "sourceChanged": false,
            "contentProvider": "text", "contentSourceHash": "C".repeat(64), "contentLayoutHash": "D".repeat(64),
            "offset": offset, "text": text, "hasMore": more});
        let [earlier, later] = &mut comparison.previews;
        earlier.read(PreviewAction::Reload, |request| {
            assert_eq!((request["jobId"].as_str(), request["itemId"].as_str()), (Some("old"), Some("left")));
            Ok(frame(0, "前😀", true))
        }).unwrap();
        later.read(PreviewAction::Reload, |request| {
            assert_eq!((request["jobId"].as_str(), request["itemId"].as_str()), (Some("new"), Some("right")));
            let mut reply = frame(0, "后次", false);
            reply["reason"] = json!("读取器的原页说明。");
            Ok(reply)
        }).unwrap();
        assert!(later.status.ends_with(" 读取器的原页说明。"));
        assert_eq!(short_read_reason(&format!("{}😀剩余", "a".repeat(298))), format!("{}…", "a".repeat(298)));
        earlier.read(PreviewAction::Next, |request| {
            assert_eq!(request["offset"], 3);
            assert_eq!(request["expectedContentLayoutHash"], "D".repeat(64));
            Ok(frame(3, "前次后段", false))
        }).unwrap();
        earlier.read(PreviewAction::Previous, |request| {
            assert_eq!(request["offset"], 0);
            Ok(frame(0, "前😀", true))
        }).unwrap();
        earlier.read(PreviewAction::First, |_| {
            let mut changed = frame(0, "当前内容", false);
            changed["contentSourceHash"] = json!("E".repeat(64));
            Ok(changed)
        }).unwrap();
        assert_eq!(earlier.render().0, "");
        assert_eq!(later.render().0, "后次");
    }
}
