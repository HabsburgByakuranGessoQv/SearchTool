//! Read context only from the frozen job, with the verified source and layout.
use super::{Result, count, field, match_context::Options, preview_basis::{is_hash, utf8_offset},
    report_source::LineEndings, require, result_page::Item};
use serde_json::{Value, json};
use std::collections::HashSet;

const PAGE_SIZE: usize = 8;
const WINDOW: u64 = 65_536;
const RADIUS: u64 = 16_000;
const DISPLAY: usize = 8_192;
const UNVERIFIED: &str = "前后文来源或读取范围无法确认，请重新读取。";
const SPLIT_CHARACTER: &str = "Host preview: 预览位置位于字符内部，请重新查看。";

fn initial_page_edges(backwards: bool, previous: bool, next: bool, eligible: u64, rows: usize) -> bool {
    if backwards { !next && previous == (eligible > rows as u64) }
    else { !previous && next == (eligible > rows as u64) }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub(super) struct Position {
    offset: u64,
    length: u64,
}

impl Position {
    fn from_value(value: &Value) -> Result<Self> {
        let position = Self { offset: count(value, "offset")?, length: count(value, "length")? };
        require((1..=32_768).contains(&position.length) &&
            position.offset <= i64::MAX as u64 - position.length, UNVERIFIED)?;
        Ok(position)
    }

    fn end(self) -> u64 { self.offset + self.length }
    fn wire(self) -> Value { json!({"offset":self.offset,"length":self.length}) }
}

#[derive(Clone)]
pub(super) struct SavedPosition {
    pub label: String,
    pub rules: Vec<String>,
    position: Option<Position>,
    word: String,
}

impl SavedPosition {
    pub fn from_row(row: &Value) -> Self {
        let mut position = Position::from_value(row).ok();
        let label = row["location"].as_str().map(short_label).unwrap_or_else(|| row["offset"].as_u64()
            .filter(|&offset| offset < i64::MAX as u64)
            .map_or_else(|| "位置不完整".into(), |offset| format!("字符 {}", offset + 1)));
        let word = row["word"].as_str().unwrap_or_default();
        let mut unique = HashSet::new();
        let rules = row["ruleIds"].as_array().filter(|ids| (1..=64).contains(&ids.len()))
            .and_then(|ids| ids.iter().map(|id| id.as_str().filter(|id|
                id.encode_utf16().count() <= 128 && (id.is_empty() || !id.trim().is_empty()) && unique.insert(*id))
                .map(str::to_owned)).collect::<Option<Vec<_>>>()).unwrap_or_default();
        if rules.is_empty() || position.is_none_or(|position| position.length != word.encode_utf16().count() as u64) {
            position = None;
        }
        Self { label, rules, position, word: if position.is_some() { word.into() } else { String::new() } }
    }

    pub fn valid(&self) -> bool { self.position.is_some() }

    pub fn cost(&self) -> usize {
        std::mem::size_of::<Self>() + self.label.len() + self.word.len() +
            self.rules.iter().map(|id| std::mem::size_of::<String>() + id.len()).sum::<usize>()
    }
}

pub(super) struct Scope<'a> {
    pub id: Option<&'a str>,
    pub label: &'a str,
    pub rules: &'a HashSet<String>,
}

pub(super) struct Request<'a> {
    pub job: &'a str,
    pub item: &'a Item,
    pub source: (&'a str, &'a str),
    pub scope: Scope<'a>,
}

impl Request<'_> {
    fn target(&self) -> Value {
        json!({"jobId":self.job,"itemId":self.item.id,"sequence":self.item.sequence,
            "expectedSourceHash":self.source.0,"expectedProvider":self.source.1})
    }

    pub fn read_page(
        &self, options: Option<Options>, mode: LineEndings, edge: Option<(&Page, bool)>,
        read: impl FnMut(&str, Value) -> Result<Value>,
    ) -> Result<Page> {
        let backwards = edge.as_ref().is_some_and(|(_, backwards)| *backwards);
        self.read_page_direction(options, mode, edge, backwards, None, read)
    }

    pub fn read_page_direction(
        &self, options: Option<Options>, mode: LineEndings, edge: Option<(&Page, bool)>,
        backwards: bool, expected_layout: Option<&str>,
        mut read: impl FnMut(&str, Value) -> Result<Value>,
    ) -> Result<Page> {
        self.read_at(options,mode,edge,backwards,expected_layout,None,&mut read)
    }

    fn read_at(&self, options: Option<Options>, mode: LineEndings, edge: Option<(&Page,bool)>,
        backwards: bool, expected_layout: Option<&str>, before: Option<Position>,
        mut read: impl FnMut(&str, Value) -> Result<Value>) -> Result<Page> {
        require(options.is_none_or(|options| options.enabled), "该任务未启用匹配前后文。")?;
        let mut request = self.target();
        request["ruleId"] = json!(self.scope.id);
        request["pageSize"] = json!(PAGE_SIZE);
        if backwards { request["backward"] = json!(true); }
        if let Some(layout) = expected_layout { request["expectedLayoutHash"] = json!(layout); }
        let cursor = if let Some((previous, edge_backwards)) = edge {
            require(backwards == edge_backwards, UNVERIFIED)?;
            require(expected_layout.is_none_or(|layout| layout.eq_ignore_ascii_case(&previous.layout)), UNVERIFIED)?;
            require(previous.rule.as_deref() == self.scope.id &&
                if edge_backwards { previous.previous } else { previous.next },
                "位置列表已变化，请重新读取。")?;
            let position = if edge_backwards { previous.first } else { previous.last }.ok_or(UNVERIFIED)?;
            request["cursor"] = position.wire();
            request["backward"] = json!(edge_backwards);
            request["expectedLayoutHash"] = json!(previous.layout);
            Some((position, edge_backwards, previous.layout.as_str()))
        } else if let Some(position) = before {
            request["cursor"] = position.wire();
            Some((position,false,expected_layout.ok_or(UNVERIFIED)?))
        } else { None };
        let response = read("navigateHits", request)?;
        let layout = field(&response, "layoutHash")?;
        require(field(&response, "sourceHash")?.eq_ignore_ascii_case(self.source.0) &&
            field(&response, "provider")? == self.source.1 && is_hash(layout) &&
            expected_layout.is_none_or(|expected| layout.eq_ignore_ascii_case(expected)) &&
            cursor.is_none_or(|(_, _, expected)| layout.eq_ignore_ascii_case(expected)) &&
            response["currentMatch"].is_null() && response["currentRuleResults"].is_null(), UNVERIFIED)?;
        require(response["scanLayoutComparison"] == "Same", "原位置无法确认，请重新检查文件。")?;
        let coverage = field(&response, "coverage")?;
        require(matches!(coverage, "Complete" | "Partial"), UNVERIFIED)?;
        let rows = response["locations"].as_array().ok_or(UNVERIFIED)?;
        let eligible = count(&response, "eligibleCount")?;
        let previous = response["hasPrevious"].as_bool().ok_or(UNVERIFIED)?;
        let next = response["hasNext"].as_bool().ok_or(UNVERIFIED)?;
        require(rows.len() <= PAGE_SIZE && rows.len() as u64 <= eligible &&
            (!rows.is_empty() || eligible == 0 && !previous && !next) &&
            (cursor.is_some() || initial_page_edges(backwards, previous, next, eligible, rows.len())), UNVERIFIED)?;
        let mut hits = Vec::with_capacity(rows.len() * 2);
        let mut primary = Vec::with_capacity(rows.len());
        let mut first = None;
        let mut last = None;
        for row in rows {
            let hit = Hit::parse(row, &self.scope, self.source.1 == "document:segments-v1", false)?;
            require(last.is_none_or(|last| last < hit.position) &&
                cursor.is_none_or(|(edge, backwards, _)| if backwards { hit.position < edge } else { hit.position > edge }), UNVERIFIED)?;
            first.get_or_insert(hit.position);
            last = Some(hit.position);
            let position = hit.position;
            primary.push(hits.len());
            hits.push(hit);
            if !row["alternative"].is_null() {
                require(self.source.1 == "document:segments-v1" && response["alternativeGrouping"] == true, UNVERIFIED)?;
                let alternative = Hit::parse(&row["alternative"], &self.scope, true, true)?;
                require(alternative.position.end() <= position.offset || position.end() <= alternative.position.offset, UNVERIFIED)?;
                hits.push(alternative);
            }
        }
        require(hits.iter().map(|hit| hit.position.length).sum::<u64>() <= 32_768, UNVERIFIED)?;
        let mut cached: Option<(Value, Preview, bool)> = None;
        let mut excerpts = Vec::with_capacity(hits.len());
        for hit in &hits {
            let excerpt = if let Some(options) = options {
                let lower = hit.range.map_or(0, |range| range.0);
                let mut request = self.window(layout, hit.position.offset.saturating_sub(RADIUS).max(lower));
                let mut response = read_window(&mut read, &mut cached, &request, layout, coverage);
                if response.as_ref().is_err_and(|error| error.to_string() == SPLIT_CHARACTER)
                    && request["offset"].as_u64().is_some_and(|offset| offset > lower)
                {
                    request["offset"] = json!(count(&request, "offset")? - 1);
                    response = read_window(&mut read, &mut cached, &request, layout, coverage);
                }
                response?.excerpt(hit, options, mode)?
            } else { hit.legacy_excerpt()? };
            excerpts.push(excerpt);
        }
        confirm_cached(&mut read, &mut cached, layout, coverage)?;
        let status = if excerpts.is_empty() { "当前范围没有可显示的前后文。".into() } else {
            let coverage = if coverage == "Partial" { "仅显示已读取范围的前后文" } else { "显示读取时的前后文" };
            format!("{coverage}（{}）；摘录可能截断，跳转会再次核对文件。", self.scope.label)
        };
        let grouped=response["alternativeGrouping"]==true;
        require(response["alternativeFallback"]!=true && (!grouped || self.source.1=="document:segments-v1"),UNVERIFIED)?;
        Ok(Page { grouped, first, last, layout: layout.into(), rule: self.scope.id.map(str::to_owned),
            coverage: coverage.into(), previous, next, hits, primary, excerpts, status })
    }

    fn window(&self, layout: &str, offset: u64) -> Value {
        let mut request = self.target();
        request["expectedLayoutHash"] = json!(layout);
        request["layoutRuleId"] = json!(self.scope.id);
        request["offset"] = json!(offset);
        request["characters"] = json!(WINDOW);
        request
    }

    pub fn jump(
        &self, page: &Page, index: usize, mut read: impl FnMut(Value) -> Result<Value>,
    ) -> Result<Jump> {
        require(page.rule.as_deref() == self.scope.id, "位置列表已变化，请重新读取。")?;
        let hit = page.hits.get(index).ok_or("位置列表已变化，请重新读取。")?;
        let mut jump=self.jump_to(&page.layout, &page.coverage, hit, &mut read)?;
        (jump.continuation.anchor,jump.continuation.pair)=page.anchor(index)?;
        Ok(jump)
    }

    pub fn jump_saved(
        &self, saved: &SavedPosition, mut read: impl FnMut(&str, Value) -> Result<Value>,
    ) -> Result<Jump> {
        let position = saved.position.ok_or("位置不完整，请重新检查。")?;
        require(self.scope.id.is_none_or(|id| saved.rules.iter().any(|rule| rule == id)),
            "该位置不属于当前规则，请切换到全部位置或对应规则。")?;
        let mut request = self.target();
        request["ruleId"] = json!(self.scope.id);
        request["pageSize"] = json!(1);
        let response = read("navigateHits", request)?;
        let layout = field(&response, "layoutHash")?;
        let coverage = field(&response, "coverage")?;
        require(field(&response, "sourceHash")?.eq_ignore_ascii_case(self.source.0) &&
            field(&response, "provider")? == self.source.1 && is_hash(layout) &&
            response["currentMatch"].is_null() && response["currentRuleResults"].is_null() &&
            response["scanLayoutComparison"] == "Same" && matches!(coverage, "Complete" | "Partial") &&
            count(&response, "eligibleCount")? > 0, "原位置无法确认，请重新检查文件。")?;
        let hit = Hit { detail:String::new(), position, word: saved.word.clone(), label: saved.label.clone(),
            context: String::new(), context_offset: 0, range: None };
        self.jump_to(layout, coverage, &hit, &mut |request| read("preview", request))
    }

    fn jump_to(
        &self, layout: &str, coverage: &str, hit: &Hit, read: &mut impl FnMut(Value) -> Result<Value>,
    ) -> Result<Jump> {
        let low = hit.range.map_or(0, |range| range.0);
        let offset = hit.position.offset.saturating_sub(RADIUS).max(low);
        let mut request = self.window(layout, offset);
        let mut response = read(request.clone());
        if offset > low && response.as_ref().is_err_and(|error| error.to_string() == SPLIT_CHARACTER) {
            request["offset"] = json!(offset - 1);
            response = read(request.clone());
        }
        let preview = Preview::parse(response?, &request, layout, coverage)?;
        let (start, end) = preview.match_offsets(hit)?;
        let continuation = super::detached_text::HitFrame {
            ranges: vec![hit.position.offset..hit.position.offset.checked_add(hit.position.length).ok_or(UNVERIFIED)?].into(),
            job: self.job.into(), item: self.item.id.clone(), sequence: self.item.sequence,
            hash: self.source.0.into(), provider: self.source.1.into(),
            layout: layout.into(), coverage: coverage.into(), rule: self.scope.id.map(str::to_owned),
            anchor: Anchor::single((hit.position.offset,hit.position.length)), pair:None,
            offset: preview.offset, more: preview.more,
        };
        Ok(Jump { text: preview.text, selection: (start as i32, end as i32), label: hit.label.clone(),
            editor_source: (coverage == "Complete" && self.source.1 == "text").then(|| self.source.0.to_owned()), continuation })
    }
}

pub(super) struct Jump {
    pub text: String,
    pub selection: (i32, i32),
    pub label: String,
    pub editor_source: Option<String>,
    pub continuation: super::detached_text::HitFrame,
}

#[derive(Clone, Copy, PartialEq, Eq, serde::Serialize)]
pub(super) struct Anchor {
    primary: (u64,u64),
    grouped: bool,
    other: Option<(u64,u64)>,
    pub displayed: bool,
}

impl Anchor {
    pub fn single(primary: (u64,u64)) -> Self {
        Self { primary, grouped:false, other:None, displayed:false }
    }

    pub fn first(response:&Value, scope:&Scope<'_>, document:bool) -> Result<(Self,Option<Pair>)> {
        let row=&response["locations"][0];
        let grouped=response["alternativeGrouping"]==true;
        require(response["alternativeFallback"]!=true && (!grouped || document),UNVERIFIED)?;
        let primary=Position::from_value(row)?;
        let mut anchor=Self::single((primary.offset,primary.length));
        anchor.grouped=grouped;
        if row["alternative"].is_null() { return Ok((anchor,None)); }
        require(grouped,UNVERIFIED)?;
        let a=Hit::parse(row,scope,true,false)?;
        let b=Hit::parse(&row["alternative"],scope,true,true)?;
        require(a.position.end()<=b.position.offset || b.position.end()<=a.position.offset,UNVERIFIED)?;
        anchor.other=Some((b.position.offset,b.position.length));
        Ok((anchor,Some((a.detail,b.detail))))
    }

    pub fn primary(self)->(u64,u64) {self.primary}

    pub fn current(row:&Value,scope:&Scope<'_>,document:bool,grouped:bool)
        ->Result<(Self,Option<Pair>,u64)> {
        let a=Hit::parse(row,scope,document && !row["contentRange"].is_null(),false)?;
        let mut anchor=Self::single((a.position.offset,a.position.length));
        anchor.grouped=grouped;
        if row["alternative"].is_null() {return Ok((anchor,None,a.position.length));}
        require(grouped && document,UNVERIFIED)?;
        let b=Hit::parse(&row["alternative"],scope,!row["alternative"]["contentRange"].is_null(),true)?;
        require(a.position.end()<=b.position.offset || b.position.end()<=a.position.offset,UNVERIFIED)?;
        anchor.other=Some((b.position.offset,b.position.length));
        Ok((anchor,Some((a.detail,b.detail)),a.position.length+b.position.length))
    }

    pub fn selected(self) -> (u64,u64) {
        if self.displayed { self.other.unwrap_or(self.primary) } else { self.primary }
    }
}

pub(super) type Pair=(String,String);

impl Page {
    fn anchor(&self, i:usize) -> Result<(Anchor,Option<Pair>)> {
        let slot=self.primary.partition_point(|&v|v<=i).checked_sub(1).ok_or(UNVERIFIED)?;
        let start=self.primary[slot];
        let a=&self.hits[start];
        let b=(self.primary.get(slot+1).copied().unwrap_or(self.hits.len())==start+2)
            .then(||&self.hits[start+1]);
        Ok((Anchor{primary:(a.position.offset,a.position.length),grouped:self.grouped,
            other:b.map(|h|(h.position.offset,h.position.length)),displayed:i!=start},
            b.map(|b|(a.detail.clone(),b.detail.clone()))))
    }
}

pub(super) struct Page {
    grouped: bool,
    first: Option<Position>,
    last: Option<Position>,
    layout: String,
    rule: Option<String>,
    coverage: String,
    pub previous: bool,
    pub next: bool,
    hits: Vec<Hit>,
    primary: Vec<usize>,
    pub excerpts: Vec<Excerpt>,
    pub status: String,
}

#[derive(Default)]
pub(super) struct Navigation {
    page: Option<Page>,
    index: usize,
    first_already_selected: bool,
}

pub(super) fn directions(partial:bool,index:usize,len:usize,previous:bool,next:bool)->(bool,bool) {
    if len==0 {return (false,true);}
    (!partial || index>0 || previous,!partial || index+1<len || next)
}

impl Navigation {
    pub fn directions(&self)->(bool,bool) {
        self.page.as_ref().map_or((true,true),|page|directions(page.coverage=="Partial",
            self.index,page.primary.len(),page.previous,page.next))
    }

    pub fn restore(request: &Request<'_>, anchor: Anchor, layout: &str, coverage: &str,
        read: impl FnMut(&str, Value) -> Result<Value>) -> Result<Self> {
        let target = Position::from_value(&json!({"offset":anchor.primary.0,"length":anchor.primary.1}))?;
        let before = if target.length > 1 {
            Some(Position{offset:target.offset,length:target.length-1})
        } else {
            target.offset.checked_sub(1).filter(|&offset|offset <= i64::MAX as u64 - i32::MAX as u64)
                .map(|offset| Position{offset,length:i32::MAX as u64})
        };
        let page=request.read_at(None,LineEndings::All,None,false,Some(layout),before,read)?;
        require(page.coverage==coverage,UNVERIFIED)?;
        let index=page.primary.iter().position(|&i|page.hits[i].position==target).ok_or(UNVERIFIED)?;
        let (actual,_)=page.anchor(page.primary[index])?;
        require(actual==Anchor{displayed:false,..anchor} && (!anchor.displayed || actual.other.is_some()),UNVERIFIED)?;
        Ok(Self{page:Some(page),index,first_already_selected:false})
    }

    pub fn pair(&self) -> Option<Pair> {
        let page=self.page.as_ref()?;
        page.anchor(*page.primary.get(self.index)?).ok()?.1
    }

    pub fn toggle(&self, request:&Request<'_>, anchor:Anchor, read:impl FnMut(Value)->Result<Value>) -> Result<Jump> {
        let page=self.page.as_ref().ok_or(UNVERIFIED)?;
        let start=page.primary[self.index];
        require(anchor.other.is_some() && page.anchor(start)?.0==Anchor{displayed:false,..anchor},UNVERIFIED)?;
        request.jump(page,start+usize::from(!anchor.displayed),read)
    }

    pub fn after_first() -> Self { Self { first_already_selected: true, ..Self::default() } }

    pub fn step(
        &mut self, request: &Request<'_>, backwards: bool,
        mut read: impl FnMut(&str, Value) -> Result<Value>,
    ) -> Result<Option<Jump>> {
        if self.page.is_none() && self.first_already_selected {
            let first = request.read_page_direction(None, LineEndings::All, None, false, None, &mut read)?;
            if first.primary.is_empty() { self.first_already_selected = false; return Ok(None); }
            self.page = Some(first);
            self.index = 0;
            self.first_already_selected = false;
        }
        let current = self.page.as_ref();
        require(current.is_none_or(|page| page.rule.as_deref() == request.scope.id),
            "位置列表已变化，请重新读取。")?;
        let in_page = current.and_then(|page| {
            if backwards { self.index.checked_sub(1) }
            else { self.index.checked_add(1).filter(|&index| index < page.primary.len()) }
        });
        if let (Some(page), Some(index)) = (current, in_page) {
            let jump = request.jump(page, page.primary[index], |payload| read("preview", payload))?;
            self.index = index;
            return Ok(Some(jump));
        }
        let (edge, expected) = if let Some(page) = current {
            let more = if backwards { page.previous } else { page.next };
            if !more && page.coverage != "Complete" { return Ok(None); }
            (more.then_some((page, backwards)), Some(page.layout.as_str()))
        } else { (None, None) };
        let page = request.read_page_direction(None, LineEndings::All, edge, backwards, expected, &mut read)?;
        require(current.is_none_or(|previous| previous.coverage == page.coverage), UNVERIFIED)?;
        if page.primary.is_empty() { return Ok(None); }
        let index = if backwards { page.primary.len() - 1 } else { 0 };
        let jump = request.jump(&page, page.primary[index], |payload| read("preview", payload))?;
        self.page = Some(page);
        self.index = index;
        Ok(Some(jump))
    }
}

pub(super) struct Excerpt {
    pub label: String,
    pub before: String,
    pub matched: String,
    pub after: String,
}

struct Hit {
    detail:String,
    position: Position,
    word: String,
    label: String,
    context: String,
    context_offset: u64,
    range: Option<(u64, u64)>,
}

fn short_label(text: &str) -> String {
    text.char_indices().scan(0, |units, (byte, ch)| {
        *units += ch.len_utf16();
        Some((byte, *units))
    }).find(|(_, units)| *units > 180)
        .map_or_else(|| text.into(), |(byte, _)| format!("{}…", &text[..byte]))
}

impl Hit {
    fn parse(row: &Value, scope: &Scope<'_>, document: bool, alternative: bool) -> Result<Self> {
        let position = Position::from_value(row)?;
        let word = field(row, "word")?;
        let context = field(row, "contextText")?;
        let context_offset = count(row, "contextOffset")?;
        let units = context.encode_utf16().count() as u64;
        let relative = position.offset.checked_sub(context_offset).ok_or(UNVERIFIED)?;
        require(relative <= 401 && units.checked_sub(relative + position.length).is_some_and(|tail| tail <= 401) &&
            context_offset <= i64::MAX as u64 - units, UNVERIFIED)?;
        let start = utf8_offset(context, relative).ok_or(UNVERIFIED)?;
        let end = utf8_offset(context, relative + position.length).ok_or(UNVERIFIED)?;
        require(context.get(start..end) == Some(word), UNVERIFIED)?;
        let ids = row["ruleIds"].as_array().ok_or(UNVERIFIED)?;
        let mut unique = HashSet::new();
        require((1..=64).contains(&ids.len()) && ids.iter().all(|id| id.as_str()
            .is_some_and(|id| scope.rules.contains(id) && unique.insert(id))) &&
            scope.id.is_none_or(|id| alternative || unique.contains(id)), "返回的位置不属于此依据范围。")?;
        let range = if document {
            let range = &row["contentRange"];
            let first = count(range, "offset")?;
            let end = first.checked_add(count(range, "length")?).filter(|end| *end <= i64::MAX as u64)
                .ok_or("文档内容范围无法确认，请重新读取。")?;
            require(first <= context_offset && context_offset + units <= end &&
                first <= position.offset && position.end() <= end, "文档内容范围无法确认，请重新读取。")?;
            Some((first, end))
        } else { None };
        require(row["location"].is_null() || row["location"].as_str().is_some_and(|s|s.encode_utf16().count()<=1024),UNVERIFIED)?;
        let label = row["location"].as_str().map_or_else(|| format!("字符 {}", position.offset + 1), short_label);
        let label = if alternative { format!("同一命中的另一处 · {label}") } else { label };
        let detail=if document || alternative || !row["alternative"].is_null() {
            let name=row["location"].as_str().unwrap_or(if alternative {"显示值"} else {"已保存的值"});
            let suffix=if scope.id.is_some_and(|id|!unique.contains(id)) {"（当前规则未在此处命中）"} else {""};
            let line_start=context[..start].rfind(['\r','\n']).map_or(0,|i|i+1);
            let line_end=context[start..].find(['\r','\n']).map_or(context.len(),|i|start+i);
            let from=utf8_offset(context,relative.saturating_sub(64))
                .or_else(||utf8_offset(context,relative.saturating_sub(65))).unwrap_or(0).max(line_start);
            let limit=relative+position.length.min(128)+64;
            let to=utf8_offset(context,limit).or_else(||utf8_offset(context,limit+1)).unwrap_or(context.len()).min(line_end);
            format!("{name}{suffix}：{}{}{}",if from>line_start {"…"} else {""},&context[from..to],if to<line_end {"…"} else {""})
        } else {String::new()};
        Ok(Self { detail, position, word: word.into(), label, context: context.into(), context_offset, range })
    }

    fn legacy_excerpt(&self) -> Result<Excerpt> {
        let context: Vec<_> = self.context.encode_utf16().collect();
        let start = (self.position.offset - self.context_offset) as usize;
        let length = self.position.length as usize;
        let from = start.saturating_sub(80);
        let to = context.len().min(start + length + 80).min(from + 240);
        excerpt(self.label.clone(), &context, from, to, start, length, from > 0, to < context.len())
    }
}

#[derive(PartialEq, Eq, Debug)]
struct Preview {
    offset: u64,
    text: String,
    more: bool,
    complete: bool,
}

impl Preview {
    fn parse(value: Value, request: &Value, layout: &str, coverage: &str) -> Result<Self> {
        require(value["sourceChanged"] == false && value["layoutChanged"] != true &&
            value["partialReadBoundary"] != true && value["contentStatus"] == "Available" &&
            value["layoutCoverage"] == coverage && field(&value, "layoutHash")?.eq_ignore_ascii_case(layout), UNVERIFIED)?;
        let offset = count(&value, "offset")?;
        let text = field(&value, "text")?;
        let units = text.encode_utf16().count() as u64;
        require(offset == count(request, "offset")? && units <= WINDOW && offset <= i64::MAX as u64 - units, UNVERIFIED)?;
        Ok(Self { offset, text: text.into(), more: value["hasMore"].as_bool().ok_or(UNVERIFIED)?,
            complete: coverage == "Complete" })
    }

    fn match_offsets(&self, hit: &Hit) -> Result<(usize, usize)> {
        let relative = hit.position.offset.checked_sub(self.offset).ok_or(UNVERIFIED)?;
        let start = utf8_offset(&self.text, relative).ok_or(UNVERIFIED)?;
        let end = utf8_offset(&self.text, relative + hit.position.length).ok_or(UNVERIFIED)?;
        require(self.text.get(start..end) == Some(hit.word.as_str()), UNVERIFIED)?;
        Ok((start, end))
    }

    fn excerpt(&self, hit: &Hit, options: Options, mode: LineEndings) -> Result<Excerpt> {
        self.match_offsets(hit)?;
        let units = self.text.encode_utf16().collect::<Vec<_>>();
        let window_end = self.offset + units.len() as u64;
        let (lower, upper) = hit.range.unwrap_or((0, window_end));
        let ends_at_boundary = hit.range.map_or(!self.more && self.complete, |(_, end)| window_end >= end);
        let start = (self.offset.max(lower) - self.offset) as usize;
        let end = (window_end.min(upper) - self.offset) as usize;
        let matching = (hit.position.offset - self.offset) as usize;
        require(start <= matching && matching + hit.position.length as usize <= end, UNVERIFIED)?;
        line_excerpt(hit.label.clone(), &units[start..end], matching - start, hit.position.length as usize,
            options, mode, self.offset <= lower, ends_at_boundary)
    }
}

fn read_window<'a>(
    read: &mut impl FnMut(&str, Value) -> Result<Value>, cached: &'a mut Option<(Value, Preview, bool)>,
    request: &Value, layout: &str, coverage: &str,
) -> Result<&'a Preview> {
    if cached.as_ref().is_some_and(|(previous, _, _)| previous == request) {
        let (_, response, reused) = cached.as_mut().ok_or(UNVERIFIED)?;
        *reused = true;
        return Ok(response);
    }
    confirm_cached(read, cached, layout, coverage)?;
    let response = Preview::parse(read("preview", request.clone())?, request, layout, coverage)?;
    Ok(&cached.insert((request.clone(), response, false)).1)
}

fn confirm_cached(
    read: &mut impl FnMut(&str, Value) -> Result<Value>, cached: &mut Option<(Value, Preview, bool)>,
    layout: &str, coverage: &str,
) -> Result<()> {
    if let Some((request, response, true)) = cached.take() {
        let confirmed = Preview::parse(read("preview", request.clone())?, &request, layout, coverage)?;
        require(confirmed == response, UNVERIFIED)?;
    }
    Ok(())
}

fn break_length(text: &[u16], index: usize, mode: LineEndings) -> usize {
    match text[index] {
        13 if text.get(index + 1) == Some(&10) => 2,
        10 if index > 0 && text[index - 1] == 13 => 1,
        13 if matches!(mode, LineEndings::All | LineEndings::WindowsAndCr) => 1,
        10 if matches!(mode, LineEndings::All | LineEndings::WindowsAndLf) => 1,
        _ => 0,
    }
}

fn line_start(text: &[u16], offset: usize, mode: LineEndings) -> usize {
    let mut index = 0;
    let mut start = 0;
    while index < offset {
        let length = break_length(text, index, mode);
        if length == 0 { index += 1; continue; }
        index += length;
        if index <= offset { start = index; }
    }
    start
}

fn line_end(text: &[u16], offset: usize, mode: LineEndings) -> usize {
    (offset..text.len()).find(|&index| break_length(text, index, mode) > 0).unwrap_or(text.len())
}

fn line_excerpt(
    label: String, text: &[u16], matching: usize, length: usize, options: Options,
    mode: LineEndings, at_start: bool, at_end: bool,
) -> Result<Excerpt> {
    let mut start = line_start(text, matching, mode);
    for _ in 0..options.before {
        if start == 0 { break; }
        let mut edge = start - 1;
        if edge > 0 && text[edge] == 10 && text[edge - 1] == 13 { edge -= 1; }
        start = line_start(text, edge, mode);
    }
    let mut end = line_end(text, matching + length, mode);
    for _ in 0..options.after {
        if end == text.len() { break; }
        end = line_end(text, end + break_length(text, end, mode), mode);
    }
    let mut clipped_before = start == 0 && !at_start;
    let mut clipped_after = end == text.len() && !at_end;
    if end - start > DISPLAY {
        let original = (start, end);
        start = if length > DISPLAY { matching } else {
            start.max(matching.saturating_sub(DISPLAY / 2)).max((matching + length).saturating_sub(DISPLAY))
        };
        end = end.min(start + DISPLAY);
        clipped_before |= start > original.0;
        clipped_after |= end < original.1;
    }
    excerpt(label, text, start, end, matching, length, clipped_before, clipped_after)
}

fn excerpt(
    label: String, text: &[u16], mut start: usize, mut end: usize, matching: usize,
    length: usize, mut clipped_before: bool, mut clipped_after: bool,
) -> Result<Excerpt> {
    let low = |candidate| (0xDC00..=0xDFFF).contains(&candidate);
    if start < end && low(text[start]) { start += 1; clipped_before = true; }
    if end < text.len() && end > start && low(text[end]) { end -= 1; clipped_after = true; }
    let word_start = matching.clamp(start, end);
    let word_end = (matching + length).clamp(word_start, end);
    let before = String::from_utf16(&text[start..word_start])?;
    let matched = String::from_utf16(&text[word_start..word_end])?;
    let after = String::from_utf16(&text[word_end..end])?;
    Ok(Excerpt { label, before: if clipped_before { format!("…{before}") } else { before }, matched,
        after: if clipped_after { format!("{after}…") } else { after } })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn partial_buttons_respect_page_edges_and_complete_wrap() {
        assert_eq!(directions(true,0,0,false,false),(false,true));
        assert_eq!(directions(true,0,1,false,false),(false,false));
        assert_eq!(directions(true,0,2,false,false),(false,true));
        assert_eq!(directions(true,1,2,false,false),(true,false));
        assert_eq!(directions(true,0,1,true,true),(true,true));
        assert_eq!(directions(false,0,1,false,false),(true,true));
    }

    #[test]
    fn initial_navigation_page_checks_the_requested_edge() {
        assert!(initial_page_edges(false, false, true, 9, 8));
        assert!(initial_page_edges(true, true, false, 9, 8));
        assert!(initial_page_edges(false, false, false, 1, 1));
        assert!(initial_page_edges(true, false, false, 1, 1));
        assert!(!initial_page_edges(true, false, true, 9, 8));
        assert!(!initial_page_edges(false, true, false, 9, 8));
    }

    #[test]
    fn navigation_moves_across_pages_and_wraps_only_complete_content() {
        let item = super::super::result_selection::tests::item("file", 1);
        let rules = HashSet::from(["r".to_owned()]);
        let source = "A".repeat(64);
        let layout = "B".repeat(64);
        let request = Request { job: "job", item: &item, source: (&source, "text"),
            scope: Scope { id: None, label: "全部位置", rules: &rules } };
        let mut coverage = "Complete";
        let mut navigation = Navigation::default();
        let run = |navigation: &mut Navigation, backward| {
            navigation.step(&request, backward, |command, payload| {
                if command == "preview" {
                    return Ok(json!({"sourceChanged":false,"layoutChanged":false,"partialReadBoundary":false,
                        "contentStatus":"Available","layoutCoverage":coverage,"layoutHash":layout,
                        "offset":0,"text":"xxxxxxxxx","hasMore":false}));
                }
                assert_eq!(command, "navigateHits");
                let backwards = payload["backward"] == true;
                let cursor = payload["cursor"]["offset"].as_u64();
                let (start, end) = match (backwards, cursor) {
                    (false, None) => (0, 8), (false, Some(7)) => (8, 9),
                    (true, None) => (1, 9), (true, Some(8)) => (0, 8),
                    other => panic!("unexpected page request: {other:?}"),
                };
                let locations: Vec<_> = (start..end).map(|offset| json!({"offset":offset,"length":1,
                    "word":"x","contextOffset":offset,"contextText":"x","ruleIds":["r"]})).collect();
                Ok(json!({"sourceHash":source,"provider":"text","layoutHash":layout,
                    "scanLayoutComparison":"Same","coverage":coverage,"eligibleCount":9,
                    "hasPrevious":start > 0,"hasNext":end < 9,"locations":locations}))
            }).unwrap().map(|jump| jump.selection)
        };
        for index in 0..9 { assert_eq!(run(&mut navigation, false), Some((index, index + 1))); }
        assert_eq!(run(&mut navigation, false), Some((0, 1)));
        assert_eq!(run(&mut navigation, true), Some((8, 9)));
        let mut selected_first = Navigation::after_first();
        assert_eq!(run(&mut selected_first, false), Some((1, 2)));
        assert_eq!(run(&mut selected_first, true), Some((0, 1)));
        assert_eq!(run(&mut selected_first, true), Some((8, 9)));
        coverage = "Partial";
        let mut partial = Navigation::default();
        let mut read = |command: &str, payload: Value| {
            if command == "preview" {
                Ok(json!({"sourceChanged":false,"contentStatus":"Available","layoutCoverage":coverage,
                    "layoutHash":layout,"offset":0,"text":"x","hasMore":false}))
            } else {
                assert_eq!(payload["backward"], true);
                Ok(json!({"sourceHash":source,"provider":"text","layoutHash":layout,
                    "scanLayoutComparison":"Same","coverage":coverage,"eligibleCount":1,
                    "hasPrevious":false,"hasNext":false,"locations":[{"offset":0,"length":1,
                    "word":"x","contextOffset":0,"contextText":"x","ruleIds":["r"]}]}))
            }
        };
        assert!(partial.step(&request, true, &mut read).unwrap().is_some());
        assert!(partial.step(&request, true, &mut read).unwrap().is_none());
    }

    #[test]
    fn grouped_document_toggle_restores_primary_and_rejects_changed_pair() {
        let item=super::super::result_selection::tests::item("file",1);
        let rules=HashSet::from(["r".to_owned(),"s".to_owned()]);
        let source="A".repeat(64);
        let layout="B".repeat(64);
        let request=Request{job:"job",item:&item,source:(&source,"document:segments-v1"),
            scope:Scope{id:Some("r"),label:"规则",rules:&rules}};
        let row=|offset,word:&str,id:&str|json!({"offset":offset,"length":1,"word":word,
            "contextOffset":offset,"contextText":word,"ruleIds":[id],"contentRange":{"offset":offset,"length":1}});
        let mut primary=row(0,"甲","r");
        primary["alternative"]=row(4,"乙","s");
        let mut response=json!({"sourceHash":source,"provider":request.source.1,"layoutHash":layout,
            "scanLayoutComparison":"Same","coverage":"Complete","eligibleCount":1,"hasPrevious":false,
            "hasNext":false,"alternativeGrouping":true,"locations":[primary]});
        let (anchor,pair)=Anchor::first(&response,&request.scope,true).unwrap();
        assert!(pair.unwrap().1.contains("当前规则未在此处命中"));
        let restore=|anchor,value:&Value|Navigation::restore(&request,anchor,&layout,"Complete",|_,_|Ok(value.clone()));
        let nav=restore(anchor,&response).unwrap();
        let jump=nav.toggle(&request,anchor,|payload|{
            assert_eq!(payload["offset"],4);
            Ok(json!({"sourceChanged":false,"contentStatus":"Available","layoutCoverage":"Complete",
                "layoutHash":layout,"offset":4,"text":"乙","hasMore":false}))
        }).unwrap();
        let shown=jump.continuation.anchor;
        assert_eq!(jump.selection,(0,3));
        assert_eq!(shown.primary,(0,1));
        assert_eq!(shown.selected(),(4,1));
        assert!(restore(shown,&response).is_ok());
        response["locations"][0]["alternative"]=row(5,"乙","s");
        assert!(restore(shown,&response).is_err());
        response["locations"][0]["alternative"]=Value::Null;
        assert!(restore(shown,&response).is_err());
    }

    #[test]
    fn task_hit_restore_verifies_the_exact_anchor_and_preserves_next_direction() {
        let item=super::super::result_selection::tests::item("file",1);
        let rules=HashSet::from(["r".to_owned()]);
        let source="A".repeat(64);
        let layout="B".repeat(64);
        let request=Request{job:"job",item:&item,source:(&source,"text"),
            scope:Scope{id:Some("r"),label:"规则",rules:&rules}};
        let load=|offset|Navigation::restore(&request,Anchor::single((4,1)),&layout,"Complete",|op,payload|{
            assert_eq!(op,"navigateHits");
            assert_eq!(payload["cursor"],json!({"offset":3,"length":i32::MAX}));
            assert_eq!(payload["expectedLayoutHash"],layout);
            assert_eq!(payload["ruleId"],"r");
            Ok(json!({"sourceHash":source,"provider":"text","layoutHash":layout,"scanLayoutComparison":"Same",
                "coverage":"Complete","eligibleCount":8,"hasPrevious":true,"hasNext":false,
                "locations":[{"offset":offset,"length":1,"word":"x","contextOffset":offset,"contextText":"x","ruleIds":["r"]},
                    {"offset":7,"length":1,"word":"x","contextOffset":7,"contextText":"x","ruleIds":["r"]}]}))
        });
        assert!(load(5).is_err());
        let mut nav=load(4).unwrap();
        let jump=nav.step(&request,false,|op,_|{
            assert_eq!(op,"preview");
            Ok(json!({"sourceChanged":false,"layoutChanged":false,"partialReadBoundary":false,
                "contentStatus":"Available","layoutCoverage":"Complete","layoutHash":layout,
                "offset":0,"text":"xxxxxxxx","hasMore":false}))
        }).unwrap().unwrap();
        assert_eq!(jump.selection,(7,8));
    }

    #[test]
    fn frozen_lines_observe_utf16_and_requested_line_endings() {
        let text = "前前😀\r\n前一\n命中😀行\r\n后行";
        let units = text.encode_utf16().collect::<Vec<_>>();
        let hit = "前前😀\r\n前一\n".encode_utf16().count();
        let result = line_excerpt("字符 10".into(), &units, hit, 4,
            Options { before: 1, after: 0, enabled: true }, LineEndings::All, true, true).unwrap();
        assert_eq!((result.before.as_str(), result.matched.as_str(), result.after.as_str()), ("前一\n", "命中😀", "行"));
        let windows = line_excerpt("字符 10".into(), &units, hit, 4,
            Options { before: 1, after: 0, enabled: true }, LineEndings::WindowsOnly, true, true).unwrap();
        assert_eq!(windows.before, "前前😀\r\n前一\n");
        let text = format!("{}😀xy", "X".repeat(DISPLAY - 1));
        let units = text.encode_utf16().collect::<Vec<_>>();
        let excerpt = excerpt(String::new(), &units, 0, DISPLAY, DISPLAY - 1, 2, false, true).unwrap();
        assert!(excerpt.matched.is_empty() && excerpt.after == "…");
    }
}
