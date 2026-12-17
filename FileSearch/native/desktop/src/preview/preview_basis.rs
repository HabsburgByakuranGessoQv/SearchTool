//! Rule identities for the selected result and the Host's verified first hit.
use super::{count, field, require, Result};
use serde_json::{json, Value};
use std::collections::HashSet;

#[derive(Clone, Default)]
pub(super) struct Recorded {
    name: String,
    path: String,
    member_display_path: Option<String>,
    legacy_mail_name:bool,
    rules: Vec<RecordedRule>,
    locations: HashSet<String>,
    saved_locations: Vec<super::selected_context::SavedPosition>,
    saved_count: usize,
    metadata: bool,
    directory: bool,
    excluded: bool,
    changed_during_read: bool,
    joint_rejection: bool,
}

#[derive(Clone)]
struct RecordedRule {
    id: String,
    count: u64,
    count_complete: bool,
    status: String,
}

fn location_ids(locations: &Value) -> impl Iterator<Item = &str> {
    locations.as_array().into_iter().flatten()
        .flat_map(|location| location["ruleIds"].as_array().into_iter().flatten())
        .filter_map(Value::as_str)
}

pub(super) use super::result_source_path::member_display_path;

impl Recorded {
    pub fn has_content_attribution(&self)->bool { self.rules.iter().any(|rule|rule.id.is_empty()) }
    pub fn matched_rule_choices(&self, choices: &[(String, String)]) -> Vec<(String, String)> {
        choices.iter().filter(|(id, _)| self.rules.iter().any(|rule| rule.id == *id && rule.status == "Matched"))
            .cloned().collect()
    }
    pub fn from_row(row: &Value) -> Self {
        let directory = row["isDirectory"] == true;
        let metadata = !directory && row["metadataMatches"].is_object();
        let mut locations = location_ids(&row["locations"]).map(str::to_owned).collect::<HashSet<_>>();
        if metadata {
            locations.extend(location_ids(&row["metadataMatches"]["locations"]).map(str::to_owned));
        }
        let saved = row["locations"].as_array();
        let saved_count = saved.map_or(0, Vec::len);
        let saved_locations = saved.into_iter().flatten().take(8)
            .map(super::selected_context::SavedPosition::from_row).collect();
        let rules = row["ruleResults"].as_array().into_iter().flatten().filter_map(|rule| {
            Some(RecordedRule {
                id: rule["ruleId"].as_str()?.to_owned(),
                count: rule["matchCount"].as_u64()?,
                count_complete: rule["countComplete"] == true,
                status: rule["match"].as_str()?.to_owned(),
            })
        }).collect();
        Self { name: row["name"].as_str().unwrap_or_default().into(),
            path: row["path"].as_str().unwrap_or_default().into(), member_display_path: member_display_path(row),legacy_mail_name:row["legacyMailName"]==true,
            rules, locations, saved_locations, saved_count, metadata, directory,
            excluded: row["coverage"] == "Excluded",
            changed_during_read: row["changedDuringRead"] == true || row["reason"].as_str()
                .is_some_and(|reason| reason.starts_with("读取时文件发生变化")),
            joint_rejection: row["jointContentRejection"].is_object() }
    }

    pub fn legacy_mail_name(&self)->bool{self.legacy_mail_name}
    pub fn display_path(&self) -> &str { self.member_display_path.as_deref().unwrap_or(&self.path) }

    pub fn transfer_allowed(&self) -> bool { !self.directory && !self.excluded && !self.changed_during_read }
    pub fn excluded_member(&self) -> bool { self.excluded && self.is_contained() }
    pub fn is_contained(&self) -> bool { self.member_display_path.is_some() }

    pub fn is_directory(&self) -> bool { self.directory }

    pub fn has_saved_body_positions(&self) -> bool {
        !self.directory && (self.saved_count > 0 || self.rules.iter().any(|rule| rule.count > 0))
    }

    pub fn saved_positions(&self) -> &[super::selected_context::SavedPosition] { &self.saved_locations }

    pub fn saved_positions_limited(&self) -> bool { self.saved_count > self.saved_locations.len() }

    pub fn known_saved_position(&self, position: &super::selected_context::SavedPosition, request: &Value) -> bool {
        position.valid() && position.rules.iter().any(|id|
            self.rules.iter().any(|rule| &rule.id == id && rule.status == "Matched") &&
            if id.is_empty() { request["content"].is_object() } else {
                request["selectedRules"].as_array().into_iter().flatten()
                    .any(|rule| rule["id"] == id.as_str() && rule["condition"].is_object())
            })
    }

    pub fn selection_cost(&self) -> usize {
        self.name.len() + self.path.len() + self.member_display_path.as_ref().map_or(0, String::len) +
            self.rules.iter().map(|rule| std::mem::size_of::<RecordedRule>() + rule.id.len() + rule.status.len()).sum::<usize>() +
            self.locations.iter().map(|id| std::mem::size_of::<String>() + id.len()).sum::<usize>() +
            self.saved_locations.iter().map(super::selected_context::SavedPosition::cost).sum::<usize>()
    }
}

struct Rule<'a> {
    id: &'a str,
    name: &'a str,
    count: u64,
    status: &'a str,
    name_rule: Option<&'a Value>,
    name_only: bool,
    match_case: bool,
    show_exact_count: bool,
}

pub(super) struct Basis {
    pub item: String,
    pub sequence: u64,
    pub heading: &'static str,
    pub explain: &'static str,
    pub show_scope: bool,
    scope_when_single: bool,
    pub text: String,
    source: Option<(String, String)>,
    source_changed: bool,
    recheck_change: Option<(u64, bool)>,
    pub current:Option<super::current_rules::Session>,
    pub return_view:Option<Box<super::detached_text::TaskText>>,
    find_allowed: bool,
    pub find_current_source: bool,
    pub find: Option<(i32, super::preview_find::Session)>,
    pub visual_kind: Option<super::preview_visual::Kind>,
    pub visual: Option<super::preview_visual::Session>,
    scopes: Vec<Scope>,
    current_scopes:Vec<Scope>,
    multiple_conditions:bool,
    scope: usize,
    combination: &'static str,
    evidence: Vec<RuleBasis>,
    explanation: Option<super::result_page::Explanation>,
    body_rules: HashSet<String>,
}

struct RuleBasis {
    id: String,
    heading: String,
    name: Option<NameBasis>,
    exact_count: Option<u64>,
}

impl RuleBasis {
    fn text(&self, name_decision: Option<&str>) -> String {
        let mut text = self.heading.clone();
        if let Some(name) = &self.name {
            text.push('\n');
            text.push_str(&name.text(name_decision));
        }
        text
    }
}

struct NameBasis {
    evidence: String,
    stored_decision: Option<&'static str>,
    name_only: bool,
    body_skipped: bool,
}

impl NameBasis {
    fn text(&self, decision: Option<&str>) -> String {
        let mut text = self.evidence.clone();
        if let Some(decision) = decision.or(self.stored_decision) {
            text.push_str(&format!("\n名称条件{decision}。"));
        }
        let body_note = if self.name_only {
            "仅检查名称，不读取正文。"
        } else if decision == Some("不符合") {
            "名称条件不符合，未应用此规则的内容条件。"
        } else if self.body_skipped {
            "本次未应用此规则的内容条件。"
        } else {
            ""
        };
        if !body_note.is_empty() {
            text.push('\n');
            text.push_str(body_note);
        }
        text
    }
}

#[derive(Clone)]
struct Scope {
    id: Option<String>,
    label: String,
    body: bool,
}

#[derive(Default)]
pub(super) struct Display {
    pub heading: &'static str,
    pub explain: &'static str,
    pub show_scope: bool,
    pub navigable: bool,
    pub current_action:&'static str,
    pub current_note:String,
    pub labels: Vec<slint::SharedString>,
    pub lines: Vec<super::PreviewBasisLine>,
}

impl Basis {
    pub fn new(item: &str, sequence: u64, recorded: &Recorded, request: &Value, provider: Option<&str>) -> Self {
        let checksum = provider == Some("文件校验");
        let selected = request["selectedRules"].as_array().into_iter().flatten().filter_map(|rule| {
            let id = rule["id"].as_str()?;
            if id.is_empty() { return None; }
            Some((id, rule["name"].as_str()?, &rule["condition"], rule["nameCondition"].is_object().then_some(rule),
                rule["nameOnly"] == true, rule["matchCase"] == true))
        });
        let content_match_case = request["contentMatchCase"].as_bool().unwrap_or(request["matchCase"] == true);
        let rules = request["content"].is_object().then_some(("", "本次查找", &request["content"], None, false, content_match_case))
            .into_iter().chain(selected).map(|(id, name, condition, name_rule, name_only, match_case)| {
                let result = recorded.rules.iter().find(|result| result.id == id);
                let show_exact_count = provider == Some("text") && !recorded.directory && !recorded.excluded
                    && !recorded.changed_during_read
                    && name_rule.is_none() && !name_only && condition["type"] == "Words"
                    && condition["includeFileName"] != true && condition["includeFolderPath"] != true
                    && result.is_some_and(|rule| rule.count_complete);
                Rule { id, name, count: result.map_or(0, |r| r.count), status: result.map_or("", |r| r.status.as_str()),
                    name_rule: name_rule.filter(|_| result.is_some() && (!recorded.directory || name_only)),
                    name_only, match_case, show_exact_count }
            }).collect::<Vec<_>>();
        let can_explain = !checksum && (!recorded.directory || rules.iter().any(|rule| rule.name_rule.is_some())) &&
            (recorded.joint_rejection || !rules.is_empty());
        let trial = request["isRuleTrial"] == true && can_explain;
        let heading = if checksum { "校验依据" } else if trial { "试用依据" } else { "匹配依据" };
        let explain = if !can_explain { "" } else if recorded.joint_rejection { "查看保存的双来源说明" }
            else if trial { "查看试用说明" } else { "查看匹配说明" };
        let mut scopes = vec![Scope { id: None, label: "全部位置".into(),
            body: rules.iter().any(|rule| !rule.name_only && rule.count > 0) }];
        if !checksum {
            scopes.extend(rules.iter().filter(|rule| rule.count > 0 || rule.name_rule.is_some() || recorded.locations.contains(rule.id))
                .map(|rule| Scope { id: Some(rule.id.into()), label: rule.name.into(), body: !rule.name_only && rule.count > 0 }));
        }
        let scope_when_single = !checksum && !(recorded.metadata || rules.iter().any(|r| r.name_rule.is_some()));
        let show_scope = scope_when_single || !checksum && scopes.len() > 2;
        let combination = if rules.len() <= 1 || recorded.directory || recorded.excluded || checksum {
            ""
        } else if request["requireContentAndAnyRule"] == true {
            "本次查找必须满足，并满足任一规则集"
        } else if request["ruleRelation"] == "All" {
            "全部规则都满足时找到文件"
        } else {
            "任一规则满足时找到文件"
        };
        let multiple_conditions=rules.len()>1;
        let current_scopes=std::iter::once(Scope{id:None,label:"全部位置".into(),body:true})
            .chain(rules.iter().filter(|rule|!rule.name_only)
                .map(|rule|Scope{id:Some(rule.id.into()),label:rule.name.into(),body:true})).collect();
        let body_rules = rules.iter().filter(|rule| !rule.name_only).map(|rule| rule.id.into()).collect();
        let evidence = rules.into_iter().filter_map(|rule| {
            let (status, name_status) = match rule.status {
                "Matched" => ("符合", "符合"),
                "NotMatched" => ("不符合", "不符合"),
                "Undetermined" => ("不能确认", "尚不能确认"),
                _ => return None,
            };
            let name = rule.name_rule.filter(|_| !recorded.excluded).map(|frozen| {
                let (scope, subject) = if frozen["nameScope"] == "FullPath" {
                    ("完整路径", &recorded.path)
                } else { ("名称", &recorded.name) };
                let condition = super::temporary_name::describe(&frozen["nameCondition"]);
                let case = if frozen["nameMatchCase"] == true { "区分大小写" } else { "不区分大小写" };
                NameBasis { evidence: format!("名称条件（扫描时）\n{subject}\n{scope}：{condition}，{case}"),
                    stored_decision: rule.name_only.then_some(name_status), name_only: rule.name_only,
                    body_skipped: provider == Some("名称条件") }
            });
            let case = if rule.match_case && !recorded.directory && !checksum { " · 区分大小写" } else { "" };
            Some(RuleBasis { id: rule.id.into(), heading: format!("{} · {status}{case}", rule.name), name,
                exact_count: rule.show_exact_count.then_some(rule.count) })
        }).collect();
        let visual_kind = (!recorded.directory && !recorded.excluded && !checksum)
            .then(|| super::preview_visual::Kind::from_name(&recorded.name)).flatten();
        Self { item: item.into(), sequence, heading, explain, show_scope, scope_when_single, scopes, current_scopes, multiple_conditions, scope: 0, combination,
            evidence, explanation: None, body_rules, source: None, source_changed: false, recheck_change: None, current:None, return_view:None, text: String::new(),
            find_allowed: !recorded.directory && !recorded.excluded && !checksum &&
                !matches!(visual_kind, Some(super::preview_visual::Kind::Image)),
            find_current_source: recorded.changed_during_read, find: None, visual_kind,
            visual: visual_kind.map(super::preview_visual::Session::new) }
    }

    pub fn use_current(&self)->bool {
        self.find_allowed && self.sequence>0 && !self.body_rules.is_empty() &&
            (self.source_changed || self.source.is_none() || self.current.is_some())
    }

    pub fn can_find(&self) -> bool { self.find_allowed && (!self.source_changed || self.current.is_some()) && self.sequence > 0 }

    pub fn can_navigate(&self) -> bool {
        self.can_find() && self.source.is_some() && self.scopes.get(self.scope).is_some_and(|scope| scope.body)
    }

    pub fn set_source(&mut self, hash: Option<String>, provider: Option<String>) {
        self.source = hash.zip(provider).filter(|(hash, provider)| is_hash(hash) &&
            matches!(provider.as_str(), "text" | "document:segments-v1"));
        if self.use_current() {self.activate_current_scopes();}
    }

    pub fn activate_current_scopes(&mut self) {
        if self.use_current() {
            self.scopes.clone_from(&self.current_scopes);
            self.show_scope=self.scope_when_single || self.multiple_conditions && self.scopes.len()>1;
        }
    }

    pub fn switch_current_scope(&mut self,index:usize)->Result<()> {
        require(self.use_current() && self.show_scope,"当前文件无法切换规则。")?;
        self.select_scope(index)?;
        self.current=None;
        self.find=None;
        self.return_view=None;
        Ok(())
    }

    pub fn record_recheck(&mut self, original: u64, result: &Value) {
        let recheck = &result["recheck"];
        if self.sequence <= original || recheck["fromSequence"] != original { return; }
        self.recheck_change = match recheck["sourceRelation"].as_str() {
            Some("Changed") => Some((original, true)),
            Some("Unavailable") => Some((original, false)),
            _ => None,
        };
    }

    // Some(false) means a related recheck could not establish source identity.
    pub fn open_change(&self, sequence: u64) -> Option<bool> {
        if self.sequence == sequence && self.source_changed { return Some(true); }
        self.recheck_change.filter(|(from, _)| *from == sequence).map(|(_, changed)| changed)
    }

    pub fn source_changed(&mut self) {
        self.source = None;
        self.source_changed = true;
        self.current=None;
        self.return_view=None;
        self.find = None;
        self.show_scope = self.scope_when_single;
        self.scopes.truncate(1);
        self.activate_current_scopes();
        self.scope = 0;
        self.explanation = None;
        self.text.clear();
    }

    pub fn scope_id(&self) -> Option<&str> {
        self.scopes.get(self.scope).and_then(|scope|scope.id.as_deref())
    }

    pub fn scope_index(&self, id: Option<&str>) -> Option<usize> {
        self.scopes.iter().position(|scope|scope.id.as_deref()==id)
    }

    pub fn select_scope(&mut self, scope: usize) -> Result<()> {
        require(scope < self.scopes.len(), "当前文件没有这个依据范围")?;
        self.scope = scope;
        Ok(())
    }

    pub fn set_explanation(&mut self, explanation: super::result_page::Explanation) {
        if explanation.source_changed { self.source_changed(); }
        self.explanation = Some(explanation);
    }

    pub fn labels(&self) -> impl Iterator<Item = &str> {
        self.scopes.iter().map(|scope| scope.label.as_str())
    }

    pub fn display(&self) -> Display {
        Display { heading: self.heading, explain: self.explain, show_scope: self.show_scope, navigable: self.current.as_ref().map_or_else(||self.can_navigate(),|p|!p.empty()),
            current_action:if !self.use_current() {""} else {match &self.current {
                None=>"查找当前内容",Some(p) if p.empty()=>"重新查找",_=>""}},
            current_note:self.current.as_ref().map_or_else(String::new,|s|s.note().to_owned()),
            labels: self.labels().map(Into::into).collect(), lines: self.lines() }
    }

    pub fn lines(&self) -> Vec<super::PreviewBasisLine> {
        let headings: HashSet<_> = self.evidence.iter().map(|rule| rule.heading.as_str()).collect();
        self.summary().lines().map(|line| {
            let text = line.trim_start_matches(' ');
            let depth = ((line.len() - text.len()) / 2).min(4);
            super::PreviewBasisLine {
                text: text.into(),
                indent: (depth * 10) as i32,
                bold: headings.contains(text),
            }
        }).collect()
    }

    pub fn summary(&self) -> String {
        let selected = self.scopes[self.scope].id.as_deref();
        let mut lines = Vec::new();
        if let Some(reason) = self.explanation.as_ref().and_then(|explanation| explanation.reason.as_ref()) {
            lines.push(reason.clone());
        }
        if self.source_changed {
            lines.push("文件已变化，以下条件和结论来自上次检查；当前预览不作为上次依据。".into());
        }
        if !self.combination.is_empty() { lines.push(self.combination.into()); }
        for evidence in self.evidence.iter().filter(|evidence| selected.is_none_or(|id| id == evidence.id)) {
            let checked = self.explanation.as_ref().filter(|_| !self.source_changed).and_then(|explanation| explanation.rules.iter()
                .find(|(id, _)| id == &evidence.id).map(|(_, text)| text));
            lines.push(checked.cloned().unwrap_or_else(|| evidence.text(None)));
            if let Some(count) = evidence.exact_count {
                lines.push(format!("匹配次数：{count}"));
            }
        }
        bounded_summary(lines.join("\n"))
    }

    pub fn rule_summary(&self, id: &str, name_decision: Option<&str>) -> Option<String> {
        self.evidence.iter().find(|evidence| evidence.id == id).map(|rule| rule.text(name_decision))
    }

    pub fn skip_body_explanation(&self, id: &str, name_decision: Option<&str>) -> bool {
        name_decision == Some("不符合") || self.evidence.iter().find(|rule| rule.id == id)
            .and_then(|rule| rule.name.as_ref()).is_some_and(|name| name.name_only || name.body_skipped)
    }

    pub fn first_hit(&self, job: &str, index: usize, read: impl FnOnce(Value) -> Result<Value>) -> Result<Option<FirstHit>> {
        let scope = self.scopes.get(index).ok_or("当前文件没有这个依据范围")?;
        let Some((hash, provider)) = self.source.as_ref().filter(|_| scope.body) else { return Ok(None); };
        let response = read(json!({"jobId":job,"itemId":self.item,"sequence":self.sequence,
            "expectedSourceHash":hash,"expectedProvider":provider,"ruleId":scope.id,"pageSize":1}))?;
        let ids = self.body_rules.iter().map(String::as_str);
        let mut hit = FirstHit::parse(&response, hash, provider, scope.id.as_deref(), ids.collect())?;
        if let Some(found) = hit.as_mut().filter(|found| found.layout_confirmed) {
            let (anchor,pair)=super::selected_context::Anchor::first(&response,&super::selected_context::Scope{
                id:scope.id.as_deref(),label:&scope.label,rules:&self.body_rules},provider=="document:segments-v1")?;
            found.continuation = Some(super::detached_text::HitFrame {
                ranges: super::detached_text::page_ranges(&response,scope.id.as_deref()),
                job: job.into(), item: self.item.clone(), sequence: self.sequence,
                hash: hash.clone(), provider: provider.clone(), layout: field(&response, "layoutHash")?.into(),
                coverage: field(&response, "coverage")?.into(), rule: scope.id.clone(),
                anchor, pair,
                offset: count(&response["locations"][0], "contextOffset")?, more: true,
            });
        }
        Ok(hit)
    }

    pub fn selected_context<'a>(&'a self, job: &'a str, item: &'a super::result_page::Item)
        -> Result<super::selected_context::Request<'a>>
    {
        self.context_for_scope(job,item,self.scope)
    }

    pub fn context_for_scope<'a>(&'a self, job: &'a str, item: &'a super::result_page::Item, index: usize)
        -> Result<super::selected_context::Request<'a>>
    {
        use super::selected_context::{Request, Scope};
        require(self.item==item.id && self.sequence==item.sequence, "文件已变化，请刷新结果后重新选择。")?;
        let scope = self.scopes.get(index).ok_or("当前文件没有这个依据范围")?;
        let (hash, provider) = self.source.as_ref().filter(|_| scope.body).ok_or("当前没有可确认的正文位置。")?;
        Ok(Request { job, item, source: (hash, provider), scope: Scope {
            id: scope.id.as_deref(), label: &scope.label, rules: &self.body_rules,
        } })
    }
}

pub(super) fn bounded_summary(mut text: String) -> String {
    const MAX_EXPLANATION: usize = 64 * 1024;
    if text.len() > MAX_EXPLANATION {
        text.truncate(text.floor_char_boundary(MAX_EXPLANATION));
        text.push_str("\n其余说明超出显示范围。");
    }
    text
}

pub(super) fn is_hash(value: &str) -> bool {
    value.len() == 64 && value.bytes().all(|byte| byte.is_ascii_hexdigit())
}

pub(super) struct FirstHit {
    pub text: String,
    pub selection: (i32, i32),
    pub location: String,
    pub layout_confirmed: bool,
    pub directions:(bool,bool),
    pub editor_source: Option<String>,
    pub continuation: Option<super::detached_text::HitFrame>,
}

impl FirstHit {
    fn parse(response: &Value, hash: &str, provider: &str, selected: Option<&str>, allowed: HashSet<&str>) -> Result<Option<Self>> {
        require(field(response, "sourceHash")?.eq_ignore_ascii_case(hash) && field(response, "provider")? == provider &&
            is_hash(field(response, "layoutHash")?) && response["currentRuleResults"].is_null() && response["currentMatch"].is_null(),
            "返回的文件来源已变化，请重新选择。")?;
        require(matches!(field(response, "coverage")?, "Complete" | "Partial") &&
            matches!(field(response, "scanLayoutComparison")?, "Same" | "Unknown" | "Different"),
            "返回的位置覆盖范围无法确认。")?;
        let locations = response["locations"].as_array().ok_or("返回的命中位置无效。")?;
        let total = count(response, "eligibleCount")?;
        require(locations.len() == usize::from(total != 0) && response["hasPrevious"] == false &&
            response["hasNext"] == (total > 1), "返回的首处命中无法确认。")?;
        let Some(hit) = locations.first() else { return Ok(None) };
        let ids = hit["ruleIds"].as_array().ok_or("返回的位置缺少规则身份。")?;
        let mut distinct = HashSet::new();
        require((1..=64).contains(&ids.len()) && ids.iter().all(|id| id.as_str()
            .is_some_and(|id| allowed.contains(id) && distinct.insert(id))) &&
            selected.is_none_or(|id| distinct.contains(id)), "返回的位置不属于此依据范围。")?;
        let context = field(hit, "contextText")?;
        let word = field(hit, "word")?;
        let length = count(hit, "length")?;
        let offset = count(hit, "offset")?;
        let context_offset = count(hit, "contextOffset")?;
        let relative = offset.checked_sub(context_offset).ok_or("命中位置超出原文片段。")?;
        require((1..=32768).contains(&length) && word.encode_utf16().count() as u64 == length &&
            offset.checked_add(length).is_some_and(|end| end <= i64::MAX as u64),
            "返回的命中文字长度无效。")?;
        let context_length = context.encode_utf16().count() as u64;
        require(relative <= 401 && context_length.checked_sub(relative + length).is_some_and(|tail| tail <= 401) &&
            context_offset.checked_add(context_length).is_some_and(|end| end <= i64::MAX as u64),
            "命中位置超出原文片段。")?;
        let range = (utf8_offset(context, relative), utf8_offset(context, relative + length));
        let (Some(start), Some(end)) = range else { return Err("命中位置截断了字符。".into()); };
        require(context.get(start..end) == Some(word), "命中文字与原文片段不一致。")?;
        let location = hit["location"].as_str().unwrap_or("");
        require(location.encode_utf16().count() <= 1024, "返回的命中位置标签过长。")?;
        Ok(Some(Self { text: context.into(), selection: (start as i32, end as i32), location: location.into(), continuation: None,
            layout_confirmed: response["scanLayoutComparison"] == "Same",
            directions:super::selected_context::directions(response["coverage"]=="Partial",0,1,false,response["hasNext"]==true),
            editor_source: (provider == "text" && response["coverage"] == "Complete" && response["scanLayoutComparison"] == "Same")
                .then(|| hash.to_owned()) }))
    }
}

pub(super) fn utf8_offset(text: &str, units: u64) -> Option<usize> {
    let mut offset = 0;
    for (byte, ch) in text.char_indices() {
        if offset == units { return Some(byte); }
        offset += ch.len_utf16() as u64;
        if offset > units { return None; }
    }
    (offset == units).then_some(text.len())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn current_scopes_use_frozen_body_conditions_even_without_historical_hits() {
        let request=json!({"content":{},"selectedRules":[
            {"id":"n","name":"名称","nameOnly":true,"nameCondition":{"type":"Contains","text":"甲"}},
            {"id":"b","name":"正文","condition":{"type":"Words"}}]});
        let mut basis=Basis::new("file",3,&Recorded::default(),&request,Some("text"));
        basis.set_source(Some("a".repeat(64)),Some("text".into()));
        assert_eq!(basis.labels().collect::<Vec<_>>(),["全部位置"]);
        basis.source_changed();
        assert_eq!(basis.labels().collect::<Vec<_>>(),["全部位置","本次查找","正文"]);
        assert_eq!(basis.scope_index(Some("n")),None);
        basis.switch_current_scope(1).unwrap();
        assert_eq!(basis.scope_id(),Some(""));
        assert!(basis.switch_current_scope(3).is_err());
        assert_eq!(basis.scope_id(),Some(""));
        assert!(basis.use_current() && !basis.can_navigate());
    }

    #[test]
    fn result_shortcut_choices_follow_frozen_order_and_only_matched_rules() {
        let record = Recorded::from_row(&json!({"ruleResults":[
            {"ruleId":"beta","matchCount":0,"match":"Matched"},
            {"ruleId":"alpha","matchCount":3,"match":"NotMatched"},
            {"ruleId":"","matchCount":1,"match":"Matched"},
            {"ruleId":"unlisted","matchCount":1,"match":"Matched"}
        ]}));
        let choices = vec![("".into(), "本次查找".into()), ("alpha".into(), "甲".into()), ("beta".into(), "乙".into())];
        assert_eq!(record.matched_rule_choices(&choices), vec![("".into(), "本次查找".into()), ("beta".into(), "乙".into())]);
        assert!(Recorded::default().matched_rule_choices(&choices).is_empty());
    }

    #[test]
    fn choices_follow_frozen_order_and_metadata_name_visibility() {
        let record = Recorded::from_row(&json!({"ruleResults":[
            {"ruleId":"name","matchCount":0,"match":"Matched"},
            {"ruleId":"body","matchCount":2,"match":"Matched"},
            {"ruleId":"","matchCount":1,"match":"Matched"},
            {"ruleId":"not-in-request","matchCount":5,"match":"Matched"}
        ]}));
        let request = json!({"content":{},"selectedRules":[
            {"id":"name","name":"名称甲","nameOnly":true,"nameCondition":{"type":"Contains","text":"甲"}},{"id":"body","name":"正文乙"}
        ]});
        let mut basis = Basis::new("file",4,&record,&request,Some("text"));
        assert_eq!(basis.labels().collect::<Vec<_>>(), ["全部位置","本次查找","名称甲","正文乙"]);
        basis.select_scope(2).unwrap();
        assert!(basis.summary().contains("名称甲 · 符合\n名称条件（扫描时）"));
        assert!(basis.summary().ends_with("名称条件符合。\n仅检查名称，不读取正文。"));
        let name = json!({"isRuleTrial":true,"selectedRules":[request["selectedRules"][0].clone()]});
        let basis = Basis::new("file",4,&record,&name,Some("名称条件"));
        assert!(!basis.show_scope);
        assert!(basis.first_hit("job",1,|_| panic!("name-only result must not read a body position")).unwrap().is_none());
        let basis = Basis::new("file",4,&record,&request,Some("文件校验"));
        assert!(!basis.show_scope);
    }

    #[test]
    fn verified_explanation_follows_the_scope_and_source() {
        let words = |word| json!({"type":"Words","words":[word],"children":[]});
        let request = json!({"content":words("临时词"),"requireContentAndAnyRule":true,"selectedRules":[
            {"id":"alpha","name":"同名","matchCase":true,"condition":words("甲词")},
            {"id":"beta","name":"同名","condition":words("乙词")}
        ]});
        let rule = |id| json!({"ruleId":id,"match":"Matched","matchCount":1,"countComplete":true});
        let record = Recorded::from_row(&json!({"ruleResults":[rule("beta"),rule(""),rule("alpha")]}));
        let checked = |id| json!({"ruleId":id,"condition":{"match":"Matched","words":["Matched"],"children":[]}});
        let response = json!({"reason":"按本次条件重新核对。","sourceChanged":false,
            "rules":[checked("alpha"),checked(""),checked("beta")]});
        let mut basis = Basis::new("file",1,&record,&request,Some("text"));
        let explanation = super::super::result_page::trial_explanation(&request,&response,&basis).unwrap();
        basis.select_scope(2).unwrap();
        basis.set_explanation(explanation);
        let alpha = basis.summary();
        assert!(alpha.starts_with("按本次条件重新核对。\n本次查找必须满足，并满足任一规则集\n"));
        assert!(alpha.contains("同名 · 符合 · 区分大小写") && alpha.contains("甲词"));
        assert!(!alpha.contains("乙词") && !alpha.contains("临时词"));
        basis.select_scope(3).unwrap();
        assert!(basis.summary().contains("乙词") && !basis.summary().contains("甲词"));
        basis.select_scope(0).unwrap();
        let all = basis.summary();
        assert!(all.find("临时词") < all.find("甲词") && all.find("甲词") < all.find("乙词"));
        let lines = basis.lines();
        assert_eq!(lines.iter().filter(|line| line.text == "匹配次数：1").count(), 3);
        assert!(lines.iter().any(|line| line.text == "同名 · 符合 · 区分大小写" && line.bold && line.indent == 0));
        assert!(lines.iter().any(|line| line.text == "已找到“甲词”" && !line.bold && line.indent == 10));

        basis.set_explanation(super::super::result_page::Explanation {
            source_changed: true, reason: Some("文件已变化，请重新扫描。".into()), rules: Vec::new(),
        });
        assert_eq!(basis.labels().collect::<Vec<_>>(), ["全部位置","本次查找","同名","同名"]);
        let historical = basis.summary();
        assert!(historical.contains("结论来自上次检查") && historical.contains("同名 · 符合"));
        assert!(!historical.contains("甲词") && basis.select_scope(4).is_err());
        basis.switch_current_scope(2).unwrap();
        assert_eq!(basis.scope_id(),Some("alpha"));
        assert!(basis.first_hit("job",0,|_| panic!("changed file must not be navigated")).unwrap().is_none());
    }

    #[test]
    fn exact_counts_are_not_projected_from_changed_or_incomplete_results() {
        let request = json!({"content":{"type":"Words","words":["例子"]},"selectedRules":[]});
        let mut recorded = json!({"ruleResults":[{"ruleId":"","match":"Matched","matchCount":3,"countComplete":true}]});
        let render = |row: &Value| Basis::new("file",1,&Recorded::from_row(row),&request,Some("text")).summary();
        assert!(render(&recorded).contains("匹配次数：3"));
        recorded["changedDuringRead"] = json!(true);
        assert!(!render(&recorded).contains("匹配次数"));
        recorded["changedDuringRead"] = json!(false);
        recorded["ruleResults"][0]["countComplete"] = json!(false);
        assert!(!render(&recorded).contains("匹配次数"));
    }

    #[test]
    fn first_hit_requires_scope_and_converts_utf16_to_utf8() {
        let hash = "F".repeat(64);
        let record = Recorded::from_row(&json!({"ruleResults":[{"ruleId":"r","matchCount":1,"match":"Matched"}]}));
        let request = json!({"selectedRules":[{"id":"r","name":"名称"},{"id":"other","name":"另一规则"}]});
        let mut basis = Basis::new("file",4,&record,&request,Some("text"));
        basis.set_source(Some(hash.clone()),Some("text".into()));
        let reply = json!({"sourceHash":hash,"provider":"text","layoutHash":"A".repeat(64),
            "coverage":"Complete","scanLayoutComparison":"Same","hasPrevious":false,"hasNext":false,"eligibleCount":1,
            "locations":[{"word":"命中","length":2,"offset":23,"contextOffset":20,
                "contextText":"前😀命中后","ruleIds":["r"],"location":"第 1 行"}]});
        let hit = basis.first_hit("job",1,|request|{
            assert_eq!(request["jobId"],"job");
            assert_eq!(request["itemId"],"file");
            assert_eq!(request["sequence"],4);
            assert_eq!(request["ruleId"],"r");
            Ok(reply.clone())
        }).unwrap().unwrap();
        assert_eq!(hit.selection,(7,13));
        assert_eq!(&hit.text[7..13],"命中");
        let mut different = reply.clone();
        different["locations"][0]["ruleIds"] = json!(["other"]);
        assert!(basis.first_hit("job",1,|_| Ok(different)).is_err());
        let mut split = reply;
        split["locations"][0]["offset"] = json!(22);
        assert!(basis.first_hit("job",1,|_| Ok(split)).is_err());
        basis.source_changed();
        assert_eq!(basis.labels().collect::<Vec<_>>(), ["全部位置","名称","另一规则"]);
        basis.switch_current_scope(2).unwrap();
        assert_eq!(basis.scope_id(),Some("other"));
        assert!(basis.first_hit("job",0,|_| panic!("changed file must not be navigated")).unwrap().is_none());
    }
}
