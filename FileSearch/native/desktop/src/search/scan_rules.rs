use super::{Result, ScanRuleRow, SearchWindow, field, post, require, rule_organization, rule_workspace};
use serde_json::Value;
use slint::{Model, ModelRc, SharedString, VecModel};
use std::{collections::BTreeSet, path::Path};
const HISTORICAL_CONTENT: &str = "\u{1f}historical-content";

#[derive(Clone, Default, PartialEq)]
pub(super) struct Selection {
    primary: Option<ScanRuleRow>,
    extra: Vec<ScanRuleRow>,
    pub multiple: bool,
    pub relation: i32,
    revision: SharedString,
}

#[derive(serde::Serialize, serde::Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct SelectionSnapshot {
    primary: Option<RowSnapshot>,
    extra: Vec<RowSnapshot>,
    multiple: bool,
    relation: i32,
    revision: String,
}

#[derive(serde::Serialize, serde::Deserialize)]
#[serde(deny_unknown_fields)]
struct RowSnapshot {
    key: String, name: String, label: String, description: String, frozen: String,
    enabled: bool, checked: bool,
    #[serde(default,skip_serializing_if="String::is_empty")]
    condition_digest: String,
}

impl SelectionSnapshot {
    // Comparison copies only. The original editor snapshot and start-time
    // catalog revision must remain intact for restore and submission.
    pub(super) fn for_hint(&mut self, has_content:bool) {
        // Match ReadSelectedRules: primary first, then enabled additional
        // choices, once per ID. A historical content row is not a rule.
        let mut seen=BTreeSet::new();
        let historical=self.primary.as_ref().is_some_and(|row|row.key==HISTORICAL_CONTENT);
        if let Some(primary)=self.primary.as_ref().filter(|_|!historical) {
            seen.insert(primary.key.clone());
        }
        if self.multiple { self.extra.retain(|row|seen.insert(row.key.clone())); }
        else { self.extra.clear(); }
        let groups=seen.len()+usize::from(has_content || historical);
        if !self.multiple || (groups<=1 && self.relation!=2) { self.relation=0; }
        if groups>0 && self.relation==0 { self.multiple=groups>1; }
        let mut needs_revision=false;
        for row in self.primary.iter_mut().chain(self.extra.iter_mut()) {
            if row.condition_digest.is_empty() {
                needs_revision |= row.frozen.is_empty();
                continue;
            }
            row.name.clear();
            row.label.clear();
            row.description.clear();
            row.frozen.clear();
            row.checked=false;
        }
        if !needs_revision { self.revision.clear(); }
    }
}

impl From<&ScanRuleRow> for RowSnapshot {
    fn from(row: &ScanRuleRow) -> Self {
        Self { key: row.key.to_string(), name: row.name.to_string(), label: row.label.to_string(),
            description: row.description.to_string(), frozen: row.frozen.to_string(),
            enabled: row.enabled, checked: row.checked, condition_digest: row.condition_digest.to_string() }
    }
}

impl From<RowSnapshot> for ScanRuleRow {
    fn from(row: RowSnapshot) -> Self {
        Self { key: row.key.into(), name: row.name.into(), label: row.label.into(),
            description: row.description.into(), frozen: row.frozen.into(),
            enabled: row.enabled, checked: row.checked, condition_digest: row.condition_digest.into(),
            live_execution: Default::default() }
    }
}

fn condition_digest(rule:&Value)->Result<SharedString> {
    // WPF FormSignature omits display names. Hash only execution fields once
    // when publishing a row, never reload the catalog on each keystroke.
    let fields=rule.as_object().ok_or("规则结构无效")?.iter()
        .filter(|(key,_)|!matches!(key.as_str(),"name"|"bodyTextSource"|"nameTextSource"))
        .collect::<std::collections::BTreeMap<_,_>>();
    let bytes=serde_json::to_vec(&fields)?;
    let mut digest=super::package_entry::Digest::new()?;
    digest.update(&bytes)?;
    Ok(digest.finish()?.into())
}

fn saved_row(rule: &Value, enabled: bool) -> Result<ScanRuleRow> {
    let name = field(rule, "name")?;
    Ok(ScanRuleRow {
        condition_digest:condition_digest(rule)?,
        key: field(rule, "id")?.into(),
        name: name.into(),
        label: if enabled { name.into() } else { format!("{name}（已停用）").into() },
        description: if !rule["nameCondition"].is_null() {
            rule_organization::search_name(rule).unwrap_or_else(||"规则名称条件无效。".into()).into()
        } else if rule["matchCase"] == true { "区分大小写".into() } else { "不区分大小写".into() },
        enabled,
        ..Default::default()
    })
}

// Keep one shared execution string per live catalog row. Starting a new
// search still resolves live rows against the Host revision.
fn live_row(rule:&Value,enabled:bool)->Result<ScanRuleRow>{
    let mut row=saved_row(rule,enabled)?;
    let execution=rule.as_object().ok_or("规则结构无效")?.iter()
        .filter(|(key,_)| !matches!(key.as_str(),"bodyTextSource"|"nameTextSource"))
        .collect::<std::collections::BTreeMap<_,_>>();
    row.live_execution=serde_json::to_string(&execution)?.into();
    Ok(row)
}

pub(super) fn publish(revision: &str, rules: &[Value], data: &Path, weak: &slint::Weak<SearchWindow>) -> Result<()> {
    let organization = rule_organization::load(data).map_err(|error|{
        post(weak,|ui|{
            let selection=Selection::from_ui(&ui);
            ui.set_scan_rule_notice("规则整理设置无法读取，暂不能使用保存的规则。临时查找与已有记录仍可使用。".into());
            // Don't leave stale catalog choices available, or silently drop
            // an existing primary and turn a restricted scan into a broad one.
            ui.set_scan_rule_catalog(ModelRc::default());
            selection.render(&ui,ui.get_scan_content_enabled());
        });
        error
    })?;
    let catalog = rules.iter().map(|rule| {
        let id = field(rule, "id")?;
        live_row(rule, organization.get(id).is_none_or(|e| e.enabled))
    }).collect::<Result<Vec<_>>>()?;
    let revision = SharedString::from(revision);
    post(weak, move |ui| {
        let mut selection = Selection::from_ui(&ui);
        let temporary = ui.get_scan_content_enabled();
        let refresh = |choice: &mut ScanRuleRow| {
            if !choice.frozen.is_empty() { return true; }
            if let Some(row) = catalog.iter().find(|row| row.key == choice.key) {
                *choice = row.clone();
                true
            } else {
                false
            }
        };
        if selection.primary.as_mut().is_some_and(|row| !refresh(row)) { selection.primary = None; }
        selection.extra.retain_mut(refresh);
        ui.set_scan_rule_notice(Default::default());
        ui.set_scan_rule_catalog(ModelRc::new(VecModel::from(catalog)));
        ui.set_scan_rule_revision(revision);
        selection.render(&ui, temporary);
    });
    Ok(())
}

impl Selection {
    pub(super) fn select_historical_content(&mut self, content: Value, match_case: bool) -> Result<()> {
        require(content.is_object(), "冻结正文条件无效")?;
        self.primary = Some(ScanRuleRow {
            key: HISTORICAL_CONTENT.into(), name: "本次扫描的条件".into(), label: "本次扫描的条件".into(),
            frozen: serde_json::to_string(&serde_json::json!({"content":content,"matchCase":match_case}))?.into(),
            enabled: true, ..Default::default()
        });
        Ok(())
    }

    pub(super) fn historical_content(&self) -> Result<Option<(Value, bool)>> {
        let Some(row) = self.primary.as_ref().filter(|row| row.key == HISTORICAL_CONTENT) else { return Ok(None) };
        let value: Value = serde_json::from_str(row.frozen.as_str())?;
        let content = value.get("content").filter(|v| v.is_object()).ok_or("冻结正文条件无效")?;
        let case = value["matchCase"].as_bool().ok_or("冻结正文条件大小写设置无效")?;
        Ok(Some((content.clone(), case)))
    }
    pub(super) fn snapshot(&self) -> SelectionSnapshot {
        let uses_catalog = self.primary.iter().chain(self.extra.iter()).any(|row| row.frozen.is_empty());
        SelectionSnapshot { primary: self.primary.as_ref().map(RowSnapshot::from),
            extra: self.extra.iter().map(RowSnapshot::from).collect(), multiple: self.multiple,
            relation: self.relation, revision: if uses_catalog { self.revision.to_string() } else { String::new() } }
    }

    pub(super) fn freeze_edit(&self, snapshot:&mut SelectionSnapshot)->Result<()> {
        let mut total=0usize;
        for (source,row) in self.primary.iter().chain(&self.extra)
            .zip(snapshot.primary.iter_mut().chain(&mut snapshot.extra)) {
            if row.frozen.is_empty() {
                require(!source.live_execution.is_empty(),"所选规则缺少原始条件，请重新选择。")?;
                total=total.saturating_add(source.live_execution.len());
                require(total<=super::task_edits::MAX_ENTRY,"暂存条件超出单项上限，原编辑未丢弃")?;
                row.frozen=source.live_execution.to_string();
            }
            // Derived data must not consume the bounded edit journal.
            row.condition_digest.clear();
        }
        snapshot.revision.clear();
        Ok(())
    }

    pub(super) fn from_snapshot(mut snapshot: SelectionSnapshot) -> Result<Self> {
        require(snapshot.extra.len() <= 64 && (0..=2).contains(&snapshot.relation), "暂存规则选择无效")?;
        for row in snapshot.primary.iter_mut().chain(&mut snapshot.extra) {
            if row.key==HISTORICAL_CONTENT || row.frozen.is_empty(){continue;}
            let rule:Value=serde_json::from_str(&row.frozen)?;
            require(rule["id"].as_str()==Some(row.key.as_str()),"暂存规则身份不一致")?;
            row.condition_digest=condition_digest(&rule)?.to_string();
        }
        Ok(Self { primary: snapshot.primary.map(Into::into), extra: snapshot.extra.into_iter().map(Into::into).collect(),
            multiple: snapshot.multiple, relation: snapshot.relation, revision: snapshot.revision.into() })
    }
    pub(super) fn trial_row(rule: &Value) -> Result<ScanRuleRow> {
        let mut row = saved_row(rule, true)?;
        row.label = "正在试用的条件".into();
        row.frozen = serde_json::to_string(rule)?.into();
        Ok(row)
    }

    pub(super) fn select_trial(ui: &SearchWindow, row: ScanRuleRow) {
        let mut selection = Self::from_ui(ui);
        selection.primary = Some(row);
        selection.multiple = false;
        selection.render(ui, false);
    }

    pub fn from_ui(ui: &SearchWindow) -> Self {
        let primary = ui.get_scan_rule_modes().row_data(ui.get_scan_body_mode().max(0) as usize)
            .filter(|row| !row.key.is_empty());
        Self {
            primary,
            extra: ui.get_scan_rule_picked().iter().collect(),
            multiple: ui.get_scan_rule_multiple(),
            relation: ui.get_scan_rule_relation(),
            revision: ui.get_scan_rule_revision(),
        }
    }

    pub fn from_request(request: &Value) -> Result<Self> {
        let has_body = !request["content"].is_null();
        let mut selected = request["selectedRules"].as_array().ok_or("冻结规则列表无效")?.iter().map(|rule| {
            let mut row = saved_row(rule, true)?;
            row.frozen = serde_json::to_string(rule)?.into();
            Ok(row)
        }).collect::<Result<Vec<_>>>()?;
        let multiple = selected.len() + usize::from(has_body) > 1;
        let primary = if !has_body && !selected.is_empty() { Some(selected.remove(0)) } else { None };
        let relation = if request["requireContentAndAnyRule"] == true { 2 } else { i32::from(request["ruleRelation"] == "All") };
        Ok(Self { primary, extra: selected, multiple, relation, ..Self::default() })
    }

    fn active(&self) -> impl Iterator<Item = &ScanRuleRow> {
        let primary = self.primary.as_ref().filter(|row| row.key != HISTORICAL_CONTENT);
        primary.into_iter().chain(self.extra.iter().filter(move |row| {
            self.multiple && primary.is_none_or(|primary| row.key != primary.key)
        }))
    }

    pub(super) fn has_active_rules(&self) -> bool { self.active().next().is_some() }

    pub fn resolved(&self, latest: impl FnOnce(&str) -> Result<Vec<Value>>) -> Result<Vec<Value>> {
        let catalog = if self.active().any(|row| row.frozen.is_empty()) { latest(&self.revision)? } else { vec![] };
        self.active().map(|row| {
            let rule = if row.frozen.is_empty() {
                catalog.iter().find(|v| v["id"].as_str() == Some(row.key.as_str()))
                    .cloned().ok_or("所选规则已不存在，请重新选择")?
            } else {
                let value: Value = serde_json::from_str(row.frozen.as_str())?;
                require(value["id"].as_str() == Some(row.key.as_str()), "冻结规则身份不一致")?;
                value
            };
            rule_workspace::for_execution(rule)
        }).collect()
    }

    fn modes(&self,catalog:impl Iterator<Item=ScanRuleRow>,unavailable:bool)->Vec<ScanRuleRow>{
        let mut modes = vec![
            ScanRuleRow { label: "内容不限".into(), ..Default::default() },
            ScanRuleRow { label: "临时查找".into(), ..Default::default() },
        ];
        if !unavailable {
            modes.extend(catalog.filter(|row| row.enabled ||
                self.primary.as_ref().is_some_and(|primary| primary.key == row.key)));
        }
        if let Some(primary) = self.primary.as_ref().filter(|row| unavailable || !row.frozen.is_empty()) {
            let mut row=primary.clone();
            if unavailable && row.key!=HISTORICAL_CONTENT {
                row.label=format!("{}（设置不可用）",row.name).into();
            }
            modes.push(row);
        }
        modes
    }

    pub fn render(&self, ui: &SearchWindow, temporary: bool) {
        let modes=self.modes(ui.get_scan_rule_catalog().iter(),!ui.get_scan_rule_notice().is_empty());
        let index = self.primary.as_ref().and_then(|primary| modes.iter().position(|row| {
            row.key == primary.key && row.frozen == primary.frozen
        })).map_or(i32::from(temporary), |index| index as i32);
        let labels = modes.iter().map(|row| row.label.clone()).collect::<Vec<_>>();
        ui.set_scan_rule_picked(ModelRc::new(VecModel::from(self.extra.clone())));
        ui.set_scan_rule_modes(ModelRc::new(VecModel::from(modes)));
        ui.set_scan_rule_labels(ModelRc::new(VecModel::from(labels)));
        ui.set_scan_body_mode(index);
        ui.set_scan_rule_multiple(self.multiple);
        ui.set_scan_rule_relation(self.relation);
        self.render_options(ui);
    }

    fn options(&self, catalog:impl Iterator<Item=ScanRuleRow>, unavailable:bool) -> Vec<ScanRuleRow> {
        // A frozen legacy body is content, never a rule checkbox.
        let primary=self.primary.as_ref().filter(|row| row.key!=HISTORICAL_CONTENT);
        let mut seen = BTreeSet::new();
        let (enabled,disabled):(Vec<_>,Vec<_>)=catalog.filter(|_|!unavailable).partition(|row|row.enabled);
        primary.into_iter().cloned().chain(self.extra.iter().cloned())
            .map(|mut row|{
                // Selection labels reflect current organization, even for
                // trial and frozen rows. Never substitute the current rule.
                row.label=if unavailable {format!("{}（设置不可用）",row.name).into()}
                else if disabled.iter().any(|entry|entry.key==row.key) {
                    format!("{}（已停用）",row.name).into()
                }else{row.name.clone()};
                row
            })
            .chain(enabled)
            .filter_map(|mut row| {
                if !seen.insert(row.key.clone()) { return None; }
                let is_primary = primary.is_some_and(|p| p.key == row.key);
                row.enabled = !is_primary;
                row.checked = is_primary || self.extra.iter().any(|extra| extra.key == row.key);
                Some(row)
            }).collect()
    }

    fn render_options(&self, ui: &SearchWindow) {
        let options=self.options(ui.get_scan_rule_catalog().iter(),!ui.get_scan_rule_notice().is_empty());
        let tags = self.extra.iter().filter(|row| self.primary.as_ref().is_none_or(|primary| row.key != primary.key)).cloned()
            .collect::<Vec<_>>();
        let focus = options.iter().position(|row| row.enabled && row.checked)
            .or_else(|| options.iter().position(|row| row.enabled)).map_or(-1, |index| index as i32);
        ui.set_scan_rule_focus(focus);
        let current = ui.get_scan_rule_options();
        // Keep live checkbox items in the popup while selections move them to the top.
        // Replacing the model here can destroy the focused item during its click.
        if let Some(model) = current.as_any().downcast_ref::<VecModel<ScanRuleRow>>()
            .filter(|model| model.row_count() == options.len())
        {
            for (index, row) in options.into_iter().enumerate() {
                if model.row_data(index).as_ref() != Some(&row) {
                    model.set_row_data(index, row);
                }
            }
        } else {
            ui.set_scan_rule_options(ModelRc::new(VecModel::from(options)));
        }
        ui.set_scan_rule_tags(ModelRc::new(VecModel::from(tags)));
    }

    pub fn changed_primary(ui: &SearchWindow) {
        Self::from_ui(ui).render_options(ui);
    }

    pub fn toggle(ui: &SearchWindow, key: &str, checked: bool) -> Result<()> {
        let mut selection = Self::from_ui(ui);
        if selection.primary.as_ref().is_some_and(|row| row.key == key) { return Ok(()); }
        let previous = selection.extra.iter().position(|row| row.key == key);
        let outcome = match (checked, previous) {
            (true, None) => {
                let groups = selection.active().count() + usize::from(ui.get_scan_content_enabled() || selection.historical_content()?.is_some());
                let row = ui.get_scan_rule_catalog().iter().find(|r| r.enabled && r.key == key);
                if groups >= 64 {
                    Err("最多同时使用64组条件。".into())
                } else if let Some(row) = row {
                    selection.extra.push(row);
                    Ok(())
                } else {
                    Err("所选规则已不存在，请重新选择".into())
                }
            }
            (false, Some(index)) => { selection.extra.remove(index); Ok(()) }
            _ => Ok(()),
        };
        ui.set_scan_rule_picked(ModelRc::new(VecModel::from(selection.extra.clone())));
        selection.render_options(ui);
        if outcome.is_err() {
            // A rejected click changed the checkbox locally, although the
            // model still has its old value. Re-emit that row to reset it.
            let options=ui.get_scan_rule_options();
            if let Some(model)=options.as_any().downcast_ref::<VecModel<ScanRuleRow>>() {
                if let Some(index)=options.iter().position(|row|row.key==key) {
                    if let Some(row)=model.row_data(index){model.set_row_data(index,row);}
                }
            }
        }
        outcome
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn unavailable_organization_keeps_selections_but_offers_no_new_rules()->Result<()> {
        let make=|id:&str|live_row(&json!({"id":id,"name":id,"condition":{"type":"Words"}}),true);
        let catalog=[make("采购")?,make("归档")?,make("其它")?];
        let selection=Selection{primary:Some(catalog[0].clone()),extra:vec![catalog[1].clone()],
            multiple:true,..Default::default()};
        let modes=selection.modes(catalog.iter().cloned(),true);
        assert_eq!(modes.iter().map(|r|r.label.as_str()).collect::<Vec<_>>(),
            ["内容不限","临时查找","采购（设置不可用）"]);
        assert_eq!(modes[2].live_execution,catalog[0].live_execution);
        let options=selection.options(catalog.iter().cloned(),true);
        assert_eq!(options.len(),2);
        assert!(options[0].checked && !options[0].enabled);
        assert!(options[1].checked && options[1].enabled);
        assert_eq!(options[1].label.as_str(),"归档（设置不可用）");
        let restored=selection.options(catalog.iter().cloned(),false);
        assert_eq!(restored.len(),3);
        assert_eq!(restored[0].label.as_str(),"采购");
        assert!(!restored[2].checked && restored[2].enabled);
        assert_eq!(Selection::default().modes(catalog.into_iter(),true).len(),2);
        Ok(())
    }

    #[test]
    fn historical_content_is_not_a_checkbox_and_frozen_extras_win_by_id()->Result<()> {
        let rule=json!({"id":"a","name":"旧条件","nameCondition":{"type":"EndsWith","text":".txt"},
            "nameScope":"FullPath","nameMatchCase":true,"matchCase":false,"condition":{"type":"Words"}});
        let mut draft=Selection::from_request(&json!({"selectedRules":[rule],"content":{"type":"Words"}}))?;
        draft.select_historical_content(json!({"type":"Words"}),false)?;
        assert!(Selection{primary:draft.primary.clone(),..Default::default()}.options(std::iter::empty(),false).is_empty());
        let current=live_row(&json!({"id":"a","name":"当前条件","matchCase":false}),true)?;
        let other=live_row(&json!({"id":"b","name":"另一条","matchCase":true}),true)?;
        let catalog=[current,other];
        let rows=draft.options(catalog.iter().cloned(),false);
        assert_eq!(rows.len(),2);
        assert!(rows[0].enabled && rows[0].checked);
        assert_eq!(rows[0].name.as_str(),"旧条件");
        assert_eq!(rows[0].description.as_str(),"完整路径：以“.txt”结尾，区分大小写");
        assert_eq!(rows[1].description.as_str(),"区分大小写");
        let mut disabled=catalog[0].clone();
        disabled.enabled=false;
        let marked=draft.options(std::iter::once(disabled.clone()),false);
        assert_eq!(marked[0].label.as_str(),"旧条件（已停用）");
        assert!(marked[0].enabled && marked[0].checked);
        assert_eq!(marked[0].frozen,draft.extra[0].frozen);
        draft.extra.clear();
        assert!(draft.options(std::iter::once(disabled),false).is_empty());
        let rows=draft.options(catalog.iter().cloned(),false);
        assert!(!rows[0].checked && rows[0].enabled);
        assert_eq!(rows[0].name.as_str(),"当前条件");
        draft.primary=Some(catalog[1].clone());
        let rows=draft.options(catalog.into_iter(),false);
        assert!(rows[0].checked && !rows[0].enabled);
        assert_eq!(rows[0].key.as_str(),"b");
        Ok(())
    }

    #[test]
    fn snapshots_ignore_catalog_revision_only_when_no_live_rule_uses_it() {
        let mut selection = Selection::default();
        selection.revision = "first".into();
        let frozen = serde_json::to_value(selection.snapshot()).unwrap();
        selection.revision = "second".into();
        assert_eq!(serde_json::to_value(selection.snapshot()).unwrap(), frozen);
        selection.primary = Some(ScanRuleRow { key: "live".into(), ..Default::default() });
        assert_eq!(serde_json::to_value(selection.snapshot()).unwrap()["revision"], "second");
    }

    #[test]
    fn task_hint_tracks_selected_conditions_not_catalog_or_labels() {
        let rule=json!({"id":"a","name":"原名","condition":{"type":"Words","words":["甲"]},
            "nameCondition":{"type":"Words","words":["乙"]},"matchCase":false});
        let hint=|selection:&Selection|{
            let mut snapshot=selection.snapshot();
            snapshot.for_hint(false);
            serde_json::to_value(snapshot).unwrap()
        };
        let mut live=Selection{primary:Some(saved_row(&rule,true).unwrap()),revision:"one".into(),..Default::default()};
        let original=hint(&live);
        live.revision="two".into();
        assert_eq!(hint(&live),original);
        let mut renamed=rule.clone();
        renamed["name"]=json!("改名");
        renamed["bodyTextSource"]=json!({"text":"仅编辑器"});
        live.primary=Some(saved_row(&renamed,true).unwrap());
        assert_eq!(hint(&live),original);
        let restored=Selection::from_snapshot(live.snapshot()).unwrap();
        assert_eq!(hint(&restored),original);
        assert_eq!(restored.snapshot().revision,"two");
        assert_eq!(restored.primary.unwrap().name.as_str(),"改名");
        let frozen=Selection::from_request(&json!({"selectedRules":[rule]})).unwrap();
        assert_eq!(hint(&frozen),original);
        live.extra.push(saved_row(&json!({"id":"other","name":"额外条件","condition":{}}),true).unwrap());
        live.relation=1;
        assert_eq!(hint(&live),original);
        live.multiple=true;
        assert_ne!(hint(&live),original);
        live.extra[0]=live.primary.clone().unwrap();
        assert_eq!(hint(&live),original);
        live.extra.clear();
        for (path,value) in [("/condition/words/0",json!("丙")),("/nameCondition/words/0",json!("丁")),
            ("/matchCase",json!(true)),("/id",json!("b"))] {
            let mut changed=rule.clone();
            *changed.pointer_mut(path).unwrap()=value;
            live.primary=Some(saved_row(&changed,true).unwrap());
            assert_ne!(hint(&live),original,"{path}");
        }
    }

    #[test]
    fn restored_rule_choices_keep_source_order_and_frozen_definitions() {
        let first = json!({"id":"second","name":"原第二条","condition":{"type":"Words","words":["甲"]}});
        let second = json!({"id":"first","name":"原第一条","condition":{"type":"Words","words":["乙"]}});
        let mut draft = Selection::from_request(&json!({"selectedRules":[first,second],"ruleRelation":"All"})).unwrap();
        assert_eq!(draft.primary.as_ref().unwrap().key, "second");
        assert!(draft.multiple);
        assert_eq!(draft.relation, 1);
        assert_eq!(draft.resolved(|_| panic!("frozen catalog")).unwrap(), vec![first.clone(),second.clone()]);
        draft.multiple = false;
        assert_eq!(draft.resolved(|_| panic!("frozen catalog")).unwrap(), vec![first.clone()]);
        draft.multiple = true;
        assert_eq!(draft.resolved(|_| panic!("frozen catalog")).unwrap(), vec![first,second]);
    }

    #[test]
    fn live_catalog_shares_execution_text_and_drops_editor_sources()->Result<()> {
        let started=std::time::Instant::now();
        let mut rows=Vec::new();
        for n in 0..1000 {
            let rule=json!({"id":n.to_string(),"name":"中文规则","condition":{"type":"Words","words":["词语","αβ"]},
                "nameTextSource":{"text":"编辑来源"}});
            rows.push(live_row(&rule,true)?);
        }
        let elapsed=started.elapsed();
        let shared=rows.clone();
        let mut bytes=0;
        for (row,copy) in rows.iter().zip(shared.iter()){
            assert_eq!(row.live_execution.as_str().as_ptr(),copy.live_execution.as_str().as_ptr());
            assert!(!row.live_execution.contains("编辑来源"));
            assert_eq!(row.condition_digest.len(),64);
            bytes+=row.live_execution.len()+row.condition_digest.len();
        }
        println!("synthetic catalog rows={} execution+digest UTF8 bytes={bytes} elapsed={elapsed:?}",rows.len());
        Ok(())
    }

    #[test]
    fn leaving_task_freezes_live_rules_without_charging_hint_cache()->Result<()> {
        use crate::task_edits::{TaskEdits,MAX_ENTRY};
        let started="2026-12-14T00:00:00Z";
        let primary=json!({"id":"a","name":"甲","condition":{"type":"Words","words":["原文"]},
            "nameCondition":{"type":"Words","words":["文件"]},"bodyTextSource":{"text":"仅供编辑"}});
        let extra=json!({"id":"b","name":"乙","condition":{"type":"Words","words":["其他"]}});
        let selection=Selection{primary:Some(live_row(&primary,true)?),extra:vec![live_row(&extra,true)?],
            multiple:true,relation:1,revision:"original".into()};
        let mut draft=selection.snapshot();
        selection.freeze_edit(&mut draft)?;
        let encoded=serde_json::to_string(&draft)?;
        assert!(!encoded.contains("condition_digest") && !encoded.contains("仅供编辑"));
        assert!(draft.revision.is_empty());
        let prepare=|n|TaskEdits::preview_with("job",started,|out|{
            serde_json::to_writer(out,&(&draft,"x".repeat(n))).map_err(|e|e.to_string())
        });
        let padding=MAX_ENTRY-prepare(0)?.size();
        let exact=prepare(padding)?;
        assert_eq!(exact.size(),MAX_ENTRY);
        assert!(prepare(padding+1).is_err());
        assert!(exact.read("another",started).is_err());
        let value=exact.read("job",started)?;
        let restored=Selection::from_snapshot(serde_json::from_value(value[0].clone())?)?;
        assert_eq!(restored.resolved(|_|panic!("restored edit read a newer catalog"))?,
            [rule_workspace::for_execution(primary)?,extra]);
        let mut before=selection.snapshot();
        let mut after=restored.snapshot();
        before.for_hint(false);
        after.for_hint(false);
        assert_eq!(serde_json::to_value(before)?,serde_json::to_value(after)?);
        assert!(selection.resolved(|revision|{
            assert_eq!(revision,"original");
            Err("catalog changed".into())
        }).is_err());
        draft.extra[0].key="other".into();
        assert!(Selection::from_snapshot(draft).is_err());
        Ok(())
    }

    #[test]
    fn task_edit_snapshot_preserves_rule_rows_and_frozen_content() {
        let request = json!({"selectedRules":[{"id":"one","name":"原规则","condition":{"type":"Words","words":["甲"]}}],"ruleRelation":"All"});
        let original = Selection::from_request(&request).unwrap();
        let encoded = serde_json::to_vec(&original.snapshot()).unwrap();
        let decoded: SelectionSnapshot = serde_json::from_slice(&encoded).unwrap();
        let restored = Selection::from_snapshot(decoded).unwrap();
        assert!(restored == original);
        assert_eq!(restored.resolved(|_| panic!("frozen rule should be retained")).unwrap(), request["selectedRules"].as_array().unwrap().clone());
    }
}
