//! Source-bound text used by the optional result-list density modes.
//! UI scheduling and persistence remain owned by the result workspace.
use serde_json::{json, Value};

const DISPLAY_UNITS: usize = 512;

#[derive(Clone, Copy, Debug, Eq, Hash, PartialEq)]
pub(super) enum Mode { Compact, OpeningText, HitExcerpt }

const SETTINGS: &str = "result-density.json";
const SETTINGS_ERROR: &str = "列表密度设置无法读取，原文件保留；本次使用紧凑列表。";

fn parse_mode(bytes: &[u8]) -> super::Result<Mode> {
    let value=super::report_transfer::parse(bytes)?;
    super::require(super::report_transfer::exact(&value,&["format","mode"]) && value["format"] == 1,SETTINGS_ERROR)?;
    match value["mode"].as_str() {
        Some("compact")=>Ok(Mode::Compact),
        Some("openingText")=>Ok(Mode::OpeningText),
        Some("hitExcerpt")=>Ok(Mode::HitExcerpt),
        _=>Err(SETTINGS_ERROR.into()),
    }
}

fn read_setting(data: &std::path::Path) -> super::Result<Option<Vec<u8>>> {
    let bytes=super::condition_settings::read_bounded(&data.join(SETTINGS),1024)?;
    if bytes.is_none() {
        for entry in std::fs::read_dir(data)? {
            let name=entry?.file_name();
            let Some(name)=name.to_str() else { continue; };
            if let Some(id)=name.strip_prefix("result-density.json.").and_then(|v|v.strip_suffix(".tmp")) {
                super::require(id.len()!=32 || !id.bytes().all(|c|c.is_ascii_hexdigit()),"列表密度设置仍有未完成保存，已保留。")?;
            }
        }
    }
    Ok(bytes)
}

pub(super) fn load_mode(data: &std::path::Path) -> super::Result<Mode> {
    let _binding=super::profile_copy::DirectoryBinding::open(data)?;
    match read_setting(data)? { Some(bytes)=>parse_mode(&bytes), None=>Ok(Mode::Compact) }
}

pub(super) fn save_mode(data: &std::path::Path, mode: Mode) -> super::Result<()> {
    let _binding=super::profile_copy::DirectoryBinding::open(data)?;
    let original=read_setting(data)?;
    if let Some(bytes)=&original { parse_mode(bytes)?; }
    let mode=match mode { Mode::Compact=>"compact",Mode::OpeningText=>"openingText",Mode::HitExcerpt=>"hitExcerpt" };
    let bytes=serde_json::to_vec(&json!({"format":1,"mode":mode}))?;
    let target=data.join(SETTINGS);
    let temp=data.join(format!("{SETTINGS}.{}.tmp",super::new_guid()?));
    super::result_export::write_setting(&target,temp,&bytes,original.is_some(),||
        super::require(super::condition_settings::read_bounded(&target,1024)? == original,"列表密度设置已由其他程序更新。"))?;
    super::require(super::condition_settings::read_bounded(&target,1024)?.as_deref()==Some(bytes.as_slice()),
        "列表密度设置写入后无法确认。")
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub(super) struct Snippet { pub text: String, pub notice: String }

fn hash(value: &str) -> bool { value.len() == 64 && value.bytes().all(|c| c.is_ascii_hexdigit()) }

#[derive(Clone, Debug, Eq, Hash, PartialEq)]
pub(super) struct Target {
    pub job: String,
    pub item: String,
    pub sequence: u64,
    pub source_hash: String,
    pub provider: String,
    pub partial: bool,
    pub has_hits: bool,
    pub mode: Mode,
    pub unavailable: Option<&'static str>,
}

/// One outstanding read; only current visible observations can enter the bounded cache.
#[derive(Default)]
pub(super) struct VisibleQueue {
    visible: Vec<Target>,
    cache: std::collections::HashMap<Target, Snippet>,
    order: std::collections::VecDeque<Target>,
    inflight: Option<(Target, std::sync::Arc<std::sync::atomic::AtomicBool>)>,
    faulted: bool,
}

impl VisibleQueue {
    pub fn offer(&mut self, targets: Vec<Target>) -> super::Result<()> {
        use std::sync::atomic::Ordering;
        let mut unique=std::collections::HashSet::new();
        let targets=targets.into_iter().filter(|target| unique.insert(target.clone())).collect::<Vec<_>>();
        super::require(targets.len() <= 32, "片段只读取有限的可见行。")?;
        if let Some((target,cancel))=&self.inflight {
            if !targets.contains(target) { cancel.store(true,Ordering::Release); }
        }
        for target in &targets {
            if self.cache.contains_key(target) { self.order.retain(|key| key != target); self.order.push_back(target.clone()); }
        }
        self.visible=targets;
        Ok(())
    }

    pub fn next(&mut self) -> Option<(Target,std::sync::Arc<std::sync::atomic::AtomicBool>)> {
        if self.faulted || self.inflight.is_some() { return None; }
        let target=self.visible.iter().find(|target| target.mode != Mode::Compact && target.unavailable.is_none() && !self.cache.contains_key(*target))?.clone();
        let cancel=std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
        self.inflight=Some((target.clone(),cancel.clone()));
        Some((target,cancel))
    }

    pub fn complete(&mut self, target: &Target, cancel: &std::sync::Arc<std::sync::atomic::AtomicBool>, snippet: Snippet) -> bool {
        use std::sync::{Arc,atomic::Ordering};
        if self.inflight.as_ref().is_none_or(|(active,token)| active != target || !Arc::ptr_eq(token,cancel)) { return false; }
        self.inflight=None;
        if cancel.load(Ordering::Acquire) || !self.visible.contains(target)
            || snippet.text.encode_utf16().count() > DISPLAY_UNITS || snippet.notice.encode_utf16().count() > 1024 { return false; }
        self.order.retain(|key| key != target);
        self.order.push_back(target.clone());
        self.cache.insert(target.clone(),snippet);
        while self.order.len() > 64 { if let Some(old)=self.order.pop_front() { self.cache.remove(&old); } }
        true
    }

    fn abandon(&mut self, target: &Target, cancel: &std::sync::Arc<std::sync::atomic::AtomicBool>) {
        if self.inflight.as_ref().is_some_and(|(active,token)| active == target && std::sync::Arc::ptr_eq(token,cancel)) {
            self.inflight=None;
        }
    }

    pub fn get(&self, target: &Target) -> Option<&Snippet> { self.cache.get(target) }

    fn fail_cleanup(&mut self) {
        self.suspend(true);
        self.inflight=None;
        self.faulted=true;
    }

    pub fn suspend(&mut self, clear_cache: bool) {
        use std::sync::atomic::Ordering;
        self.visible.clear();
        if let Some((_,cancel))=&self.inflight { cancel.store(true,Ordering::Release); }
        if clear_cache { self.cache.clear(); self.order.clear(); }
    }

}

impl Drop for VisibleQueue {
    fn drop(&mut self) { self.suspend(true); }
}

/// The queue stays with the UI while the worker owns this cancellable Host read.
pub(super) fn read_from_peer(target: &Target, peer: &mut super::Peer,
    cancel: &std::sync::atomic::AtomicBool) -> super::Result<Snippet> {
    target.read(|command,payload| peer.read_result_snippet(command,payload,cancel))
}

pub(super) enum ReadFailure { Ordinary, CleanupUnconfirmed }
type Pending = (Target, std::sync::Arc<std::sync::atomic::AtomicBool>,
    std::sync::mpsc::Receiver<std::result::Result<Snippet,ReadFailure>>);

pub(super) fn wire(ui: &super::SearchWindow, data: &std::path::Path,
    sender: std::sync::mpsc::SyncSender<super::Command>, page: std::sync::Arc<std::sync::Mutex<super::result_shell::MenuPage>>)
    -> slint::Timer {
    use slint::{ComponentHandle, Model};
    use std::{cell::RefCell, rc::Rc, time::Duration};
    fn number(mode: Mode) -> i32 { match mode { Mode::Compact=>0,Mode::OpeningText=>1,Mode::HitExcerpt=>2 } }
    fn mode(value: i32) -> Option<Mode> { match value { 0=>Some(Mode::Compact),1=>Some(Mode::OpeningText),2=>Some(Mode::HitExcerpt),_=>None } }
    match load_mode(data) {
        Ok(saved)=>ui.set_result_density(number(saved)),
        Err(_)=>{
            ui.set_density_save_unavailable(true);
            ui.set_result_density(0);
            ui.set_status(SETTINGS_ERROR.into());
        }
    }
    let queue=Rc::new(RefCell::new(VisibleQueue::default()));
    let change_queue=queue.clone();
    let weak=ui.as_weak();
    let path=data.to_owned();
    ui.on_set_result_density(move |choice| {
        let (Some(ui),Some(mode))=(weak.upgrade(),mode(choice)) else { return; };
        if ui.get_exit_pending() || ui.get_exit_preparing() { return; }
        // A compact history view is temporary. Explicitly choosing the stored
        // preference must re-enable snippets without rewriting the settings file.
        let persist=ui.get_result_density()!=choice;
        if !persist && !ui.get_stored_history_only() { return; }
        change_queue.borrow_mut().suspend(choice==0);
        let rows=ui.get_results();
        for index in 0..rows.row_count() {
            if let Some(mut row)=rows.row_data(index) {
                row.snippet="".into();row.snippet_notice="".into();rows.set_row_data(index,row);
            }
        }
        if persist {
            if ui.get_density_save_unavailable() {
                ui.set_status("列表显示已切换；设置暂时无法保存，本次有效。".into());
            } else if save_mode(&path,mode).is_err() {
                // Keep the session in memory after an uncertain write, even if
                // another process later repairs or replaces the settings file.
                ui.set_density_save_unavailable(true);
                ui.set_status("列表显示已切换；设置保存结果未确认，本次有效，重新打开后请核对。".into());
            }
        }
        ui.invoke_apply_result_density(choice);
    });
    let pending=Rc::new(RefCell::new(None::<Pending>));
    let weak=ui.as_weak();
    let timer=slint::Timer::default();
    timer.start(slint::TimerMode::Repeated,Duration::from_millis(150),move || {
        let Some(ui)=weak.upgrade() else { return; };
        let active=ui.get_ready() && !ui.get_busy() && !ui.get_index_running() && ui.get_section()==0
            && !ui.get_exit_pending() && !ui.get_exit_preparing() && ui.window().is_visible()
            && ui.get_displayed_result_density()!=0 && !ui.get_page_revision().is_empty();
        let mut queue=queue.borrow_mut();
        if !active { queue.suspend(ui.get_displayed_result_density()==0); }
        let current_mode=mode(ui.get_displayed_result_density()).unwrap_or(Mode::Compact);
        let revision=ui.get_page_revision().to_string();
        let rows=ui.get_results();
        let start=usize::try_from(ui.get_result_visible_first()).unwrap_or(0).min(rows.row_count());
        let end=start.saturating_add(usize::try_from(ui.get_result_visible_count()).unwrap_or(0).min(32)).min(rows.row_count());
        let ids=if active { (start..end).filter_map(|i|rows.row_data(i).map(|r|r.key.to_string())).collect::<Vec<_>>() } else { Vec::new() };
        let targets=if active { page.lock().ok().and_then(|page|page.snippets(&revision,&ids,current_mode).ok()).unwrap_or_default() } else { Vec::new() };
        if active { let _=queue.offer(targets.clone()); }
        let mut pending=pending.borrow_mut();
        if let Some((target,cancel,receiver))=pending.as_ref() {
            match receiver.try_recv() {
                Ok(result)=>{
                    match result {
                        Err(ReadFailure::CleanupUnconfirmed) => {
                            queue.fail_cleanup();
                            ui.set_status("片段读取资源状态无法确认，已停止片段读取；原结果保留。".into());
                        }
                        result => {
                            let snippet=result.unwrap_or_else(|_|Snippet {text:String::new(),notice:"片段暂不可用；原结果不变。可重新开启片段后重试。".into()});
                            queue.complete(target,cancel,snippet);
                        }
                    }
                    *pending=None;
                }
                Err(std::sync::mpsc::TryRecvError::Disconnected)=>{queue.abandon(target,cancel);*pending=None;}
                Err(std::sync::mpsc::TryRecvError::Empty)=>{}
            }
        }
        for (index,target) in (start..end).zip(targets.iter()) {
            if let Some(mut row)=rows.row_data(index) {
                let (text,notice)=if queue.faulted {("","片段读取已停用，请核对资源状态；普通结果不变。")}
                    else if let Some(reason)=target.unavailable {("",reason)}
                    else if let Some(snippet)=queue.get(target) {(snippet.text.as_str(),snippet.notice.as_str())}
                    else {("","正在读取片段…")};
                if row.snippet.as_str()!=text || row.snippet_notice.as_str()!=notice {
                    row.snippet=text.into();row.snippet_notice=notice.into();rows.set_row_data(index,row);
                }
            }
        }
        if active && pending.is_none() {
            if let Some((target,cancel))=queue.next() {
                let (reply,receiver)=std::sync::mpsc::channel();
                let command=super::Command::ReadResultSnippet {revision,target:target.clone(),cancel:cancel.clone(),reply};
                if sender.try_send(command).is_ok() { *pending=Some((target,cancel,receiver)); }
                else { queue.abandon(&target,&cancel); }
            }
        }
    });
    timer
}

impl Target {
    pub fn for_mode(&self, mode: Mode) -> Self {
        let mut target=self.clone();
        if target.unavailable == Some("没有可确认的正文命中位置。") { target.unavailable=None; }
        target.mode=mode;
        if target.unavailable.is_none() && mode == Mode::HitExcerpt && !target.has_hits {
            target.unavailable=Some("没有可确认的正文命中位置。");
        }
        target
    }
    /// Capture the recorded observation; never substitute the current file for a missing identity.
    pub fn from_row(job: &str, row: &Value, mode: Mode) -> Self {
        let item = row["id"].as_str().unwrap_or_default();
        let sequence = row["sequence"].as_u64().unwrap_or_default();
        let source_hash = row["sourceHash"].as_str().unwrap_or_default();
        let provider = row["provider"].as_str().unwrap_or_default();
        let coverage = row["coverage"].as_str().unwrap_or_default();
        let mut unavailable = if row["isDirectory"] == true { Some("文件夹没有正文片段。") }
            else if !row["deferredSearch"].is_null() { Some("正文尚未检查；片段模式不触发补全统计。") }
            else if !matches!(coverage, "Complete" | "Partial") { Some("该观察没有可核对的正文。") }
            else if row["changedDuringRead"] == true || row["recheck"]["sourceRelation"] == "Unavailable" {
                Some("来源状态无法核对，未读取当前文件来代替。")
            }
            else if !matches!(provider, "text" | "document:segments-v1") { Some("该来源不提供文字片段。") }
            else if !hash(source_hash) { Some("旧观察未保存来源摘要，不能核对片段。") }
            else { None };
        if job.is_empty() || job.encode_utf16().count() > 256 || item.is_empty()
            || item.encode_utf16().count() > 256 || sequence == 0 || sequence > i64::MAX as u64 {
            unavailable = Some("观察身份不完整，不能读取片段。");
        }
        if unavailable.is_none() && mode == Mode::HitExcerpt && row["matchCount"].as_u64().unwrap_or_default() == 0 {
            unavailable = Some("没有可确认的正文命中位置。");
        }
        Self { job: job.into(), item: item.into(), sequence, source_hash: source_hash.into(),
            provider: provider.into(), partial: coverage == "Partial", has_hits: row["matchCount"].as_u64().unwrap_or_default() > 0, mode, unavailable }
    }

    /// The caller owns the cancellable Host read and visible-row lifetime.
    pub fn read(&self, mut fetch: impl FnMut(&str, Value) -> super::Result<Value>) -> super::Result<Snippet> {
        if let Some(reason) = self.unavailable {
            return Ok(Snippet { text: String::new(), notice: reason.into() });
        }
        match self.mode {
            Mode::Compact => Err("紧凑列表不读取片段。".into()),
            Mode::OpeningText => {
                let request=json!({"jobId":self.job,"itemId":self.item,"sequence":self.sequence,
                    "offset":0,"characters":2048,"bindContentIdentity":true});
                let response=fetch("preview",request)?;
                Ok(opening(&response,&self.source_hash,&self.provider,self.partial))
            }
            Mode::HitExcerpt => {
                let request=json!({"jobId":self.job,"itemId":self.item,"sequence":self.sequence,
                    "expectedSourceHash":self.source_hash,"expectedProvider":self.provider,
                    "ruleId":null,"cursor":null,"backward":false,"pageSize":1});
                let response=fetch("navigateHits",request)?;
                Ok(hit_excerpt(self,&response))
            }
        }
    }
}

/// Accept opening text only when the host confirms the recorded source identity.
pub(super) fn opening(response: &Value, source_hash: &str, provider: &str, partial: bool) -> Snippet {
    let layout = response["contentLayoutHash"].as_str().is_some_and(hash);
    let available = hash(source_hash) && matches!(provider, "text" | "document:segments-v1") && layout
        && response["contentStatus"] == "Available" && response["sourceChanged"] == false
        && response["offset"] == 0 && response["hasMore"].is_boolean()
        && response["text"].as_str().is_some_and(|text| text.encode_utf16().count() <= 2048)
        && ["contentIdentityChanged", "contentLayoutChanged", "layoutChanged", "partialReadBoundary"]
            .iter().all(|key| response[*key] != true)
        && response["contentProvider"] == provider
        && response["contentSourceHash"].as_str().is_some_and(|actual| actual.eq_ignore_ascii_case(source_hash));
    let Some(text) = response["text"].as_str().filter(|_| available) else {
        return Snippet { text: String::new(), notice: "原观察内容无法核对，未用当前文件替代。".into() };
    };
    let text = opening_text(text, response["hasMore"] == true);
    let mut notice = String::from("正文开头片段，已核对原扫描摘要；不是命中摘录或当前状态证明。");
    if partial { notice.push_str(" 原观察仅部分读取。"); }
    if text.is_empty() { notice.push_str(" 开头没有可显示文字。"); }
    Snippet { text, notice }
}

/// Decode only a verified first hit from the frozen observation.
pub(super) fn hit_excerpt(target: &Target, response: &Value) -> Snippet {
    fn unavailable(message: &'static str) -> Snippet { Snippet { text: String::new(), notice: message.into() } }
    if let Some(reason) = target.unavailable { return unavailable(reason); }
    let invalid = || unavailable("原检查的位置无法确认，请重新查找。");
    if target.mode != Mode::HitExcerpt || !target.has_hits || !hash(&target.source_hash)
        || response["sourceHash"].as_str().is_none_or(|v| !v.eq_ignore_ascii_case(&target.source_hash))
        || response["provider"] != target.provider || !response["layoutHash"].as_str().is_some_and(hash)
        || response["coverage"] != if target.partial { "Partial" } else { "Complete" }
        || !matches!(response["scanLayoutComparison"].as_str(), Some("Same" | "Unknown"))
        || target.provider == "document:segments-v1" && response["scanLayoutComparison"] != "Same"
        || !response["currentMatch"].is_null() || !response["currentRuleResults"].is_null()
        || !response["resolvedAnchor"].is_null() || response["alternativeFallback"] == true
        || response["alternativeGrouping"] == true && target.provider != "document:segments-v1"
        || response["hasPrevious"] != false || !response["hasNext"].is_boolean() {
        return invalid();
    }
    let Some(rows) = response["locations"].as_array().filter(|v| v.len() <= 1) else { return invalid(); };
    let Some(eligible) = response["eligibleCount"].as_u64() else { return invalid(); };
    if eligible < rows.len() as u64 || response["hasNext"] != (eligible > rows.len() as u64) { return invalid(); }
    let Some(hit) = rows.first() else { return unavailable("没有可确认的正文命中位置。"); };
    fn valid_hit(hit: &Value, document: bool) -> Option<(u64, u64)> {
        use std::collections::HashSet;
        let offset=hit["offset"].as_u64()?;
        let length=hit["length"].as_u64()?;
        let word=hit["word"].as_str()?;
        let context=hit["contextText"].as_str()?;
        let context_offset=hit["contextOffset"].as_u64()?;
        let units=context.encode_utf16().count() as u64;
        let local=offset.checked_sub(context_offset)?;
        let end=local.checked_add(length)?;
        if !(1..=32768).contains(&length) || word.encode_utf16().count() as u64 != length
            || offset > i64::MAX as u64 - length || units > length + 802
            || context_offset > i64::MAX as u64 - units || local > 401 || end > units || units - end > 401
            || hit["location"].as_str().is_some_and(|v| v.encode_utf16().count() > 1024)
            || !(hit["location"].is_null() || hit["location"].is_string()) { return None; }
        let ids=hit["ruleIds"].as_array()?;
        let mut seen=HashSet::new();
        if !(1..=64).contains(&ids.len()) || !ids.iter().all(|id| id.as_str().is_some_and(|id|
            id.encode_utf16().count() <= 128 && (id.is_empty() || !id.trim().is_empty()) && seen.insert(id))) { return None; }
        if !hit["contentRange"].is_null() {
            if !document { return None; }
            let first=hit["contentRange"]["offset"].as_u64()?;
            let range_length=hit["contentRange"]["length"].as_u64()?;
            let last=first.checked_add(range_length).filter(|end| *end <= i64::MAX as u64)?;
            if range_length == 0 || first > context_offset || context_offset + units > last
                || first > offset || offset + length > last { return None; }
        }
        let from=super::preview_basis::utf8_offset(context,local)?;
        let to=super::preview_basis::utf8_offset(context,end)?;
        (context.get(from..to) == Some(word)).then_some((offset,length))
    }
    let Some((first_offset,first_length)) = valid_hit(hit, target.provider == "document:segments-v1") else { return invalid(); };
    if !hit["alternative"].is_null() {
        if target.provider != "document:segments-v1" { return invalid(); }
        let Some((other_offset,other_length))=valid_hit(&hit["alternative"],true) else { return invalid(); };
        if first_length + other_length > 32768 || !(other_offset + other_length <= first_offset || first_offset + first_length <= other_offset) { return invalid(); }
    }
    if let Some(ordinal)=response["firstOrdinal"].as_u64() {
        if ordinal != 1 { return invalid(); }
    } else if !response["firstOrdinal"].is_null() { return invalid(); }
    let (Some(offset), Some(length), Some(context_offset), Some(word), Some(context)) = (
        hit["offset"].as_u64(), hit["length"].as_u64(), hit["contextOffset"].as_u64(),
        hit["word"].as_str(), hit["contextText"].as_str()) else { return invalid(); };
    let context_units = context.encode_utf16().count() as u64;
    let Some(local) = offset.checked_sub(context_offset) else { return invalid(); };
    let Some(end) = local.checked_add(length) else { return invalid(); };
    if !(1..=32768).contains(&length) || word.encode_utf16().count() as u64 != length
        || offset > i64::MAX as u64 - length || context_offset > i64::MAX as u64 - context_units
        || context_units > length + 802 || local > 401 || end > context_units || context_units - end > 401 {
        return invalid();
    }
    let (Some(start_byte), Some(end_byte)) = (super::preview_basis::utf8_offset(context, local),
        super::preview_basis::utf8_offset(context, end)) else { return invalid(); };
    if &context[start_byte..end_byte] != word { return invalid(); }
    let mut start = local.saturating_sub(100);
    while super::preview_basis::utf8_offset(context, start).is_none() { start -= 1; }
    let mut finish = (start + 508).min(context_units);
    while super::preview_basis::utf8_offset(context, finish).is_none() { finish -= 1; }
    let from = super::preview_basis::utf8_offset(context, start).unwrap();
    let to = super::preview_basis::utf8_offset(context, finish).unwrap();
    let text = opening_text(&context[from..to], false);
    let text = if text.is_empty() { text } else {
        format!("{}{}{}", if start > 0 { "…" } else { "" }, text, if finish < context_units { "…" } else { "" })
    };
    let mut notice = if text.is_empty() { "首处正文命中附近没有可显示文字。" } else { "首处正文命中附近的摘录。" }.to_owned();
    if target.partial { notice.push_str(" 原观察仅部分读取。"); }
    Snippet { text, notice }
}

fn opening_text(input: &str, more: bool) -> String {
    let mut result = String::new();
    let mut units = 0;
    let mut space = false;
    let mut consumed = 0;
    for (offset, ch) in input.char_indices() {
        if units >= DISPLAY_UNITS - 1 { break; }
        consumed = offset + ch.len_utf8();
        if ch.is_whitespace() || ch.is_control() { space = !result.is_empty(); continue; }
        if space && units < DISPLAY_UNITS - 2 { result.push(' '); units += 1; }
        space = false;
        let n = ch.len_utf16();
        if n == 2 && units > DISPLAY_UNITS - 3 { consumed = offset; break; }
        result.push(ch); units += n;
    }
    if !result.is_empty() && (more || consumed < input.len()) { result.push('…'); }
    result
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn opening_rejects_changed_identity_and_bounds_text() {
        let hash="a".repeat(64);
        let mut response=json!({"contentStatus":"Available","sourceChanged":false,"contentProvider":"text",
            "contentSourceHash":hash,"contentLayoutHash":"b".repeat(64),"text":"甲 \n乙","offset":0,"hasMore":false});
        assert_eq!(opening(&response,&hash,"text",false).text,"甲 乙");
        response["contentSourceHash"]=json!("c".repeat(64));
        assert!(opening(&response,&hash,"text",false).text.is_empty());
        response["contentSourceHash"]=json!(hash);
        response["contentLayoutChanged"]=json!(true);
        assert!(opening(&response,&hash,"text",false).text.is_empty());
        let text=opening_text(&"😀".repeat(300),false);
        assert!(text.encode_utf16().count()<=512 && text.ends_with('…'));
    }
    #[test]
    fn target_rejects_unverifiable_and_deferred_observations() {
        let mut row=json!({"id":"item","sequence":1,"coverage":"Complete","provider":"text",
            "sourceHash":"a".repeat(64),"matchCount":1});
        assert!(Target::from_row("job",&row,Mode::OpeningText).unavailable.is_none());
        row["deferredSearch"]=json!({});
        assert!(Target::from_row("job",&row,Mode::OpeningText).unavailable.is_some());
        row["deferredSearch"]=Value::Null;
        row["matchCount"]=json!(0);
        assert!(Target::from_row("job",&row,Mode::HitExcerpt).unavailable.is_some());
        let opening=Target::from_row("job",&row,Mode::OpeningText);
        assert!(opening.for_mode(Mode::HitExcerpt).unavailable.is_some());
        assert!(opening.for_mode(Mode::HitExcerpt).for_mode(Mode::OpeningText).unavailable.is_none());
        row["sourceHash"]=json!("bad");
        assert!(Target::from_row("job",&row,Mode::OpeningText).unavailable.is_some());
    }
    #[test]
    fn density_settings_match_legacy_format_and_reject_invalid_data() {
        assert_eq!(parse_mode(br#"{"format":1,"mode":"openingText"}"#).unwrap(),Mode::OpeningText);
        assert_eq!(parse_mode(br#"{"format":1,"mode":"hitExcerpt"}"#).unwrap(),Mode::HitExcerpt);
        assert!(parse_mode(br#"{"format":1,"mode":"compact","mode":"hitExcerpt"}"#).is_err());
        assert!(parse_mode(br#"{"format":2,"mode":"compact"}"#).is_err());
        assert!(parse_mode(br#"{"format":1,"mode":"missing"}"#).is_err());
    }
    #[test]
    fn density_settings_save_reopen_and_preserve_invalid_file() {
        let dir=std::env::temp_dir().join(format!("searchtool-density-test-{}",super::super::new_guid().unwrap()));
        std::fs::create_dir(&dir).unwrap();
        assert_eq!(load_mode(&dir).unwrap(),Mode::Compact);
        save_mode(&dir,Mode::HitExcerpt).unwrap();
        assert_eq!(load_mode(&dir).unwrap(),Mode::HitExcerpt);
        let path=dir.join(SETTINGS);
        std::fs::write(&path,b"invalid").unwrap();
        assert!(save_mode(&dir,Mode::Compact).is_err());
        assert_eq!(std::fs::read(&path).unwrap(),b"invalid");
        std::fs::remove_file(path).unwrap();
        std::fs::remove_dir(dir).unwrap();
    }
    #[test]
    fn read_uses_the_recorded_observation_and_skips_ineligible_targets() {
        let mut row=json!({"id":"item","sequence":5,"coverage":"Complete","provider":"text",
            "sourceHash":"a".repeat(64),"matchCount":1});
        let target=Target::from_row("job",&row,Mode::OpeningText);
        let result=target.read(|command,request| {
            assert_eq!(command,"preview");
            assert_eq!(request["jobId"],"job");
            assert_eq!(request["sequence"],5);
            assert_eq!(request["bindContentIdentity"],true);
            Ok(json!({"contentStatus":"Available","sourceChanged":false,"contentProvider":"text",
                "contentSourceHash":"a".repeat(64),"contentLayoutHash":"b".repeat(64),"text":"正文","offset":0,"hasMore":false}))
        }).unwrap();
        assert_eq!(result.text,"正文");
        row["deferredSearch"]=json!({});
        let target=Target::from_row("job",&row,Mode::OpeningText);
        assert!(target.read(|_,_| panic!("ineligible observation must not be read")).unwrap().text.is_empty());
    }
    #[test]
    fn visible_queue_cancels_stale_reads_and_rejects_late_completion() {
        let row=json!({"id":"item","sequence":1,"coverage":"Complete","provider":"text",
            "sourceHash":"a".repeat(64),"matchCount":1});
        let first=Target::from_row("job",&row,Mode::OpeningText);
        let mut other=first.clone(); other.item="other".into();
        let mut queue=VisibleQueue::default();
        queue.offer(vec![first.clone()]).unwrap();
        let (active,cancel)=queue.next().unwrap();
        queue.offer(vec![other.clone()]).unwrap();
        assert!(cancel.load(std::sync::atomic::Ordering::Acquire));
        assert!(queue.next().is_none());
        assert!(!queue.complete(&active,&cancel,Snippet {text:"stale".into(),notice:String::new()}));
        let (active,cancel)=queue.next().unwrap();
        assert_eq!(active,other);
        assert!(queue.complete(&active,&cancel,Snippet {text:"fresh".into(),notice:String::new()}));
        assert_eq!(queue.get(&other).unwrap().text,"fresh");
        queue.suspend(true);
        assert!(queue.get(&other).is_none());
        other.mode=Mode::Compact;
        queue.offer(vec![other]).unwrap();
        assert!(queue.next().is_none());
    }
    #[test]
    fn cleanup_failure_stops_even_a_cancelled_queue() {
        let row=json!({"id":"item","sequence":1,"coverage":"Complete","provider":"text",
            "sourceHash":"a".repeat(64),"matchCount":1});
        let target=Target::from_row("job",&row,Mode::OpeningText);
        let mut queue=VisibleQueue::default();
        queue.offer(vec![target.clone()]).unwrap();
        let (_,cancel)=queue.next().unwrap();
        queue.suspend(true);
        assert!(cancel.load(std::sync::atomic::Ordering::Acquire));
        queue.fail_cleanup();
        queue.offer(vec![target]).unwrap();
        assert!(queue.next().is_none());
        assert!(queue.faulted);
    }
    #[test]
    fn hit_excerpt_checks_identity_and_utf16_position() {
        let row=json!({"id":"item","sequence":1,"coverage":"Complete","provider":"text",
            "sourceHash":"a".repeat(64),"matchCount":1});
        let target=Target::from_row("job",&row,Mode::HitExcerpt);
        let mut reply=json!({"sourceHash":"a".repeat(64),"provider":"text","layoutHash":"b".repeat(64),
            "coverage":"Complete","scanLayoutComparison":"Same","hasPrevious":false,"hasNext":false,"eligibleCount":1,
            "locations":[{"offset":2,"length":1,"contextOffset":0,"word":"中","contextText":"😀中文","ruleIds":[""]}]});
        assert_eq!(hit_excerpt(&target,&reply).text,"😀中文");
        reply["locations"][0]["offset"]=json!(1);
        assert!(hit_excerpt(&target,&reply).text.is_empty());
        reply["locations"][0]["offset"]=json!(2);
        reply["sourceHash"]=json!("c".repeat(64));
        assert!(hit_excerpt(&target,&reply).text.is_empty());
        reply["sourceHash"]=json!("a".repeat(64));
        reply["locations"][0]["ruleIds"]=json!(["r","r"]);
        assert!(hit_excerpt(&target,&reply).text.is_empty());
    }
    #[test]
    fn distant_hit_excerpt_differs_from_opening_text() {
        let row=json!({"id":"item","sequence":7,"coverage":"Complete","provider":"text",
            "sourceHash":"a".repeat(64),"matchCount":1});
        let opening=Target::from_row("job",&row,Mode::OpeningText);
        let excerpt=opening.for_mode(Mode::HitExcerpt);
        let start=opening.read(|command,request| {
            assert_eq!(command,"preview");
            assert_eq!(request["offset"],0);
            Ok(json!({"contentStatus":"Available","sourceChanged":false,"contentProvider":"text",
                "contentSourceHash":"a".repeat(64),"contentLayoutHash":"b".repeat(64),
                "text":"OPENING ".repeat(80),"offset":0,"hasMore":true}))
        }).unwrap();
        let hit=excerpt.read(|command,request| {
            assert_eq!(command,"navigateHits");
            assert_eq!(request["expectedSourceHash"],"a".repeat(64));
            Ok(json!({"sourceHash":"a".repeat(64),"provider":"text","layoutHash":"b".repeat(64),
                "coverage":"Complete","scanLayoutComparison":"Same","hasPrevious":false,"hasNext":false,"eligibleCount":1,
                "locations":[{"offset":600,"length":6,"contextOffset":550,"word":"NEEDLE",
                    "contextText":format!("{}NEEDLE{}","b".repeat(50),"c".repeat(100)),"ruleIds":[""]}]}))
        }).unwrap();
        assert!(start.text.starts_with("OPENING"));
        assert!(!start.text.contains("NEEDLE"));
        assert!(hit.text.contains("NEEDLE"));
        assert!(!hit.text.contains("OPENING"));
    }
}
