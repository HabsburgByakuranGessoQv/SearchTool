//! Selection is independent of preview focus and belongs to one frozen
//! job/boundary. Only verified visible result identities can enter it.
use super::{require, Result, SearchWindow, SelectedFileRow, SelectedSavedPositionRow, match_context, result_page::Item};
use slint::{ModelRc, VecModel};
use std::collections::BTreeMap;
use serde_json::Value;
const LIMIT:usize=10000;
const BYTES:usize=16*1024*1024;
const FILES_PER_GROUP: usize = 32;

pub(super) enum Gesture {
    Single,
    Toggle,
    Range { anchor: String, extend: bool },
    All,
}
#[derive(Clone,Debug,PartialEq,Eq)]
pub(super) struct Identity{sequence:u64,hash:Option<String>,provider:Option<String>,name:String}
impl Identity{
    fn from_item(item:&Item)->Self{Self{sequence:item.sequence,hash:item.hash.clone(),provider:item.provider.clone(),name:item.name.clone()}}
    fn cost(&self,id:&str)->usize{128+id.len()+self.name.len()+self.hash.as_ref().map_or(0,String::len)+self.provider.as_ref().map_or(0,String::len)}
    pub fn matches(&self,item:&Item)->bool{self.sequence==item.sequence&&self.hash==item.hash&&self.provider==item.provider}
}
pub(super) struct Selected {
    ids: BTreeMap<String, Identity>,
    pub order: Option<Vec<String>>,
}

impl Selected {
    pub fn len(&self) -> usize { self.ids.len() }
}
#[derive(Clone)]
struct SelectedItem {
    item: Item,
    cost: usize,
    export_slot: usize,
    member_digest: Option<String>,
}

#[derive(Clone, Default)]
pub(super) struct Selection {
    items: BTreeMap<String, SelectedItem>,
    order: Vec<String>,
    export_free_slots: Vec<usize>,
    bytes: usize,
    group: usize,
}

pub(super) struct FileGroup<'a> {
    pub files: Vec<&'a Item>,
    pub start: usize,
    pub total: usize,
    pub outside: usize,
}

pub(super) struct FileGroupView {
    files: Vec<SelectedFileView>,
    heading: String,
    range: String,
    outside: String,
    previous: bool,
    next: bool,
    context_disabled: bool,
}

struct SelectedFileView {
    key: String,
    name: String,
    path: String,
    has_positions: bool,
    more_positions: bool,
    positions: Vec<SelectedSavedPositionRow>,
}

pub(super) fn format_count(count: usize) -> String {
    if count < 1000 { count.to_string() } else { format!("{},{:03}", count / 1000, count % 1000) }
}

pub(super) const EXCLUDED_MEMBER: &str = "本页所选项目包含已排除的压缩包成员或邮件附件，无法打开。";

pub(super) fn publish_page(ui: &super::SearchWindow) {
    use slint::Model;
    let mut page = 0usize;
    let mut excluded = false;
    for row in ui.get_results().iter().filter(|row| row.checked) {
        page += 1;
        excluded |= row.excluded_member;
    }
    let total = ui.get_selected_count() as usize;
    let mut label = format!("已选 {} 项", format_count(total));
    if total > page {
        label.push_str(&format!("（另有 {} 项不在当前页）", format_count(total - page)));
    }
    ui.set_result_selection_size(label.into());
    ui.set_result_page_selected(page as i32);
    ui.set_result_page_excluded_member(excluded);
}

pub(super) fn context_notice(total: usize, on_page: usize) -> String {
    if total > on_page {
        format!("已选 {} 项，本页 {} 项。普通文件操作仅作用于本页。", format_count(total), format_count(on_page))
    } else if on_page > 1 {
        format!("本页已选 {} 项", format_count(on_page))
    } else {
        String::new()
    }
}

impl FileGroup<'_> {
    pub fn view(&self, request: Option<&Value>) -> FileGroupView {
        let end = self.start + self.files.len();
        let files = if self.total >= 2 {
            self.files.iter().map(|item| {
                let recorded = &item.basis;
                let positions = recorded.saved_positions().iter().map(|position| SelectedSavedPositionRow {
                    label: position.label.clone().into(),
                    enabled: request.is_some_and(|request| recorded.known_saved_position(position, request)),
                }).collect();
                SelectedFileView { key: item.id.clone(), name: item.name.clone(), path: recorded.display_path().into(),
                    has_positions: recorded.has_saved_body_positions(), more_positions: recorded.saved_positions_limited(), positions }
            }).collect()
        } else { Vec::new() };
        let range = if self.total > FILES_PER_GROUP {
            format!("{}–{} / {}", format_count(self.start + 1), format_count(end), format_count(self.total))
        } else { String::new() };
        let outside = if self.outside == 0 { String::new() }
            else { format!("其中 {} 项不在当前结果页。", format_count(self.outside)) };
        let context_disabled = request.and_then(|request| match_context::frozen(request).ok().flatten())
            .is_some_and(|options| !options.enabled);
        FileGroupView { files, heading: format!("已选文件（{} 项）", format_count(self.total)), range, outside,
            previous: self.start > 0, next: end < self.total, context_disabled }
    }
}

impl FileGroupView {
    pub fn render(self, ui: &SearchWindow) {
        let files = self.files.into_iter().map(|file| SelectedFileRow {
            key: file.key.into(), name: file.name.into(), path: file.path.into(),
            has_positions: file.has_positions, more_positions: file.more_positions,
            positions: ModelRc::new(VecModel::from(file.positions)),
        }).collect::<Vec<_>>();
        ui.set_selected_files(ModelRc::new(VecModel::from(files)));
        ui.set_selected_files_heading(self.heading.into());
        ui.set_selected_files_range(self.range.into());
        ui.set_selected_files_outside(self.outside.into());
        ui.set_selected_files_previous(self.previous);
        ui.set_selected_files_next(self.next);
        ui.set_selected_files_generation(ui.get_selected_files_generation().wrapping_add(1));
        ui.set_selected_context_disabled(self.context_disabled);
    }
}

impl Selection{
    pub(super) fn navigation_bytes(&self)->usize { self.bytes }
    pub fn count(&self)->usize{self.items.len()}
    pub fn contains(&self,id:&str)->bool{self.items.contains_key(id)}
    pub fn clear(&mut self) { *self = Self::default(); }
    pub fn item(&self, id: &str) -> Option<&Item> { self.items.get(id).map(|entry| &entry.item) }

    pub fn select_context_row(&mut self, visible: &[Item], id: &str) -> Result<bool> {
        if self.contains(id) {
            return self.set(visible, Some(id), true);
        }
        let mut selection = Self::default();
        selection.set(visible, Some(id), true)?;
        *self = selection;
        Ok(true)
    }

    pub fn reset_group(&mut self) { self.group = 0; }

    pub fn change_group(&mut self, forward: bool) -> bool {
        let next = if forward { self.group + 1 } else { self.group.saturating_sub(1) };
        if next == self.group || next * FILES_PER_GROUP >= self.count() { return false; }
        self.group = next;
        true
    }

    pub fn group(&self, visible: &[Item]) -> FileGroup<'_> {
        let start = self.group * FILES_PER_GROUP;
        let total = self.count();
        let outside = total.saturating_sub(visible.iter().filter(|item| self.contains(&item.id)).count());
        let files = self.order.iter().skip(start).take(FILES_PER_GROUP)
            .map(|id| &self.items[id].item).collect();
        FileGroup { files, start, total, outside }
    }

    pub fn annotation_targets(&self,job:&str)->Result<Vec<super::result_annotations::Target>>{
        use super::result_annotations::{Key,Target,EDIT_LIMIT};
        require(self.items.len()<=EDIT_LIMIT,"一次最多修改 256 个处理标记，请减少选择")?;
        Ok(self.items.iter().map(|(id,entry)|{ let item = &entry.item; Target{
            key:Key{job_id:job.into(),item_id:id.clone(),sequence:item.sequence},
            hash:item.hash.as_ref().map(|hash|hash.to_ascii_uppercase()),identity:None,name:item.basis.display_path().to_owned(),recovered:false
        }}).collect())
    }
    pub fn snapshot(&self)->Result<Selected>{
        require(!self.items.is_empty(),"请先选择至少一个结果")?;
        Ok(Selected { ids: self.items.iter().map(|(id, entry)| (id.clone(), Identity::from_item(&entry.item))).collect(), order: None })
    }
    pub fn export_snapshot(&self, boundary: u64) -> Result<Selected> {
        let mut selected = self.snapshot()?;
        let mut entries = self.items.iter().collect::<Vec<_>>();
        require(entries.iter().all(|(_, entry)| entry.item.sequence > 0 && entry.item.sequence <= boundary),
            "已选项目超出当前显示范围。请刷新结果后重新选择。")?;
        entries.sort_unstable_by_key(|(_, entry)| entry.export_slot);
        selected.order = Some(entries.into_iter().map(|(id, _)| id.clone()).collect());
        Ok(selected)
    }
    pub(super) fn scope_members(&self) -> impl Iterator<Item = (&str, u64)> {
        self.items.values().map(|entry| (entry.item.id.as_str(), entry.item.sequence))
    }
    pub(super) fn validate_transfer(&self, current: &Item) -> Result<()> {
        let entry = self.items.get(&current.id).ok_or("所选结果已变化，请重新选择。")?;
        let saved = &entry.item;
        require(same_identity(saved, current) && saved.name == current.name &&
            saved.basis.transfer_allowed() && current.basis.transfer_allowed() &&
            saved.basis.display_path() == current.basis.display_path() &&
            saved.shell.as_ref().and_then(|t| t.transfer_metadata()).is_some_and(|metadata|
                Some(metadata) == current.shell.as_ref().and_then(|t| t.transfer_metadata())) &&
            entry.member_digest == member_digest(current)?, "选中的检查记录已变化，请重新选择。")
    }

    pub(super) fn clipboard_items<'a>(&'a self, visible: &'a [Item], all: bool) -> Result<Vec<&'a Item>> {
        self.validate(visible)?;
        let mut by_id = std::collections::HashMap::new();
        let mut page = Vec::new();
        for current in visible {
            let Some(selected) = self.item(&current.id) else { continue; };
            require(self.items[&current.id].member_digest == member_digest(current)? &&
                selected.basis.display_path() == current.basis.display_path() &&
                selected.basis.is_directory() == current.basis.is_directory() &&
                selected.basis.is_contained() == current.basis.is_contained(),
                "选中的项目与当前列表不一致，请重新选择。")?;
            page.push(current);
            by_id.insert(current.id.as_str(), current);
        }
        if all {
            require(self.count() > page.len(), "当前没有本页之外的已选项目。")?;
            // WPF copies selection.Values, reusing removed dictionary slots just like export.
            let mut entries = self.items.values().collect::<Vec<_>>();
            entries.sort_unstable_by_key(|entry| entry.export_slot);
            return Ok(entries.into_iter().map(|entry| {
                by_id.get(entry.item.id.as_str()).copied().unwrap_or(&entry.item)
            }).collect());
        }
        Ok(page)
    }
    pub fn set(&mut self,visible:&[Item],id:Option<&str>,checked:bool)->Result<bool>{
        let rows=visible.iter().filter(|item|id.is_none_or(|id|id==item.id)).collect::<Vec<_>>();
        require(id.is_none()||rows.len()==1,"结果不在当前页")?;
        if checked { self.change(rows, std::iter::empty()) }
        else { self.change(std::iter::empty(), rows) }
    }

    pub fn apply_gesture(&mut self, visible: &[Item], id: &str, gesture: Gesture) -> Result<bool> {
        self.validate(visible)?;
        if matches!(gesture, Gesture::All) { return self.set(visible, None, true); }
        let index = visible.iter().position(|item| item.id == id).ok_or("结果不在当前页")?;
        if matches!(gesture, Gesture::Toggle) { return self.set(visible, Some(id), !self.contains(id)); }
        let mut range = index..index + 1;
        if let Gesture::Range { anchor, extend } = gesture {
            let start = visible.iter().position(|item| item.id == anchor).unwrap_or(index);
            range = start.min(index)..start.max(index) + 1;
            if extend { return self.change(&visible[range], std::iter::empty()); }
        }
        self.change(&visible[range.clone()], visible[..range.start].iter().chain(&visible[range.end..]))
    }

    fn change<'a>(&mut self, add: impl IntoIterator<Item = &'a Item>, remove: impl IntoIterator<Item = &'a Item>) -> Result<bool> {
        let removed = remove.into_iter().filter_map(|item| self.items.get(&item.id).map(|entry| (item, entry.cost))).collect::<Vec<_>>();
        let removed_bytes = removed.iter().map(|(_, cost)| cost).sum::<usize>();
        let mut pending = Vec::new();
        let mut added_bytes = 0usize;
        for item in add {
            if let Some(old) = self.item(&item.id) {
                require(same_identity(old, item), "已选结果身份变化，请刷新后重选")?;
                continue;
            }
            require(item.id.len() <= 1024, "结果标识过长")?;
            let member_digest = member_digest(item)?;
            let cost = Identity::from_item(item).cost(&item.id) + item.id.len() * 2 +
                member_digest.as_ref().map_or(0, String::len) +
                item.basis.selection_cost() + item.shell.as_ref().map_or(0, |target| target.path_cost()) +
                item.deferred.as_ref().map_or(0, |deferred| deferred.to_string().len()) + item.issue_reason.as_ref().map_or(0, String::len);
            added_bytes += cost;
            pending.push((item, cost, member_digest));
        }
        require(self.count() - removed.len() + pending.len() <= LIMIT && self.bytes - removed_bytes + added_bytes <= BYTES,
            "跨页选择最多10000项、16MiB记录预算")?;
        let changed = !removed.is_empty() || !pending.is_empty();
        if !removed.is_empty() {
            // WPF exports Dictionary.Values, including its reuse of removed entry slots.
            for (item, _) in removed {
                if let Some(entry) = self.items.remove(&item.id) { self.export_free_slots.push(entry.export_slot); }
            }
            self.order.retain(|id| self.items.contains_key(id));
        }
        for (item, cost, member_digest) in pending {
            self.order.push(item.id.clone());
            let mut saved = item.clone();
            saved.member_copy = None;
            let export_slot = self.export_free_slots.pop().unwrap_or(self.items.len());
            self.items.insert(item.id.clone(), SelectedItem { item: saved, cost, export_slot, member_digest });
        }
        self.bytes = self.bytes - removed_bytes + added_bytes;
        self.group = self.group.min(self.count().saturating_sub(1) / FILES_PER_GROUP);
        Ok(changed)
    }
    pub fn validate(&self,items:&[Item])->Result<()>{
        require(items.iter().all(|item| self.item(&item.id).is_none_or(|old| same_identity(old, item))),
            "已选结果身份变化，请刷新后重新选择")
    }
}

// Keep the transfer identity after dropping the potentially large member JSON.
fn member_digest(item: &Item) -> Result<Option<String>> {
    let Some(row) = item.member_copy.as_deref() else { return Ok(None); };
    let mut digest = super::package_entry::Digest::new()?;
    let identity = (&row["jobId"], &row["archiveMember"], &row["mailAttachment"],
        &row["size"], &row["modified"], &row["linkedSource"], &row["path"]);
    digest.update(&serde_json::to_vec(&identity)?)?;
    Ok(Some(digest.finish()?))
}

fn same_identity(old: &Item, current: &Item) -> bool {
    old.sequence == current.sequence && old.hash == current.hash && old.provider == current.provider
}
// The optional identity snapshot travels through every export format.
// It does not accept IDs supplied directly by the UI or a saved file.
pub(super) fn project(selected:&Selected,item:&Item)->Result<bool>{
    if let Some(v)=selected.ids.get(&item.id){
        require(v.matches(item),"导出时已选结果身份变化，请刷新后重新选择")?;Ok(true)
    }else{Ok(false)}
}
pub(super) fn description(selected:Option<&Selected>)->Value{
    selected.map_or(Value::Null,|v|serde_json::json!({"kind":"explicit-selection","items":v.len()}))
}
#[cfg(test)]pub(super) mod tests{
    use super::*;
    pub fn item(id:&str,n:u64)->Item{Item{id:id.into(),name:id.into(),sequence:n,hash:Some("A".repeat(64)),provider:Some("text".into()),shell:None,filter_folder:None,member_copy:None,deferred:None,statistics_notice:"",issue_reason:None,basis:Default::default(),thumbnail:Default::default(),snippet_source:super::super::result_density::Target::from_row("job",&serde_json::json!({"id":id,"sequence":n,"coverage":"Complete","provider":"text","sourceHash":"A".repeat(64),"matchCount":1}),super::super::result_density::Mode::OpeningText)}}
    #[test]
    fn clipboard_rejects_member_replacement_with_identical_label_and_source_hash() {
        let mut row = item("member", 1);
        for (field, index) in [("archiveMember", "entryIndex"), ("mailAttachment", "partIndex")] {
            let mut selected = Selection::default();
            let mut source = serde_json::json!({"jobId":"job","size":42,"modified":"2026-12-13T00:00:00Z"});
            source[field] = serde_json::json!({(index): 7});
            row.member_copy = Some(source.clone().into());
            selected.set(std::slice::from_ref(&row), None, true).unwrap();
            assert!(selected.item("member").unwrap().member_copy.is_none());
            assert!(selected.clipboard_items(std::slice::from_ref(&row), false).is_ok());
            for key in [field, "jobId", "size", "modified", "path", "linkedSource"] {
                let mut changed = source.clone();
                changed[key] = if key == field { serde_json::json!({(index): 8}) } else { serde_json::json!("different") };
                row.member_copy = Some(changed.into());
                assert!(selected.clipboard_items(std::slice::from_ref(&row), false).is_err(), "{key}");
            }
            row.member_copy = None;
            assert!(selected.clipboard_items(std::slice::from_ref(&row), false).is_err());
        }
    }

    #[test]
    fn copy_all_reuses_dictionary_slots_but_page_copy_keeps_display_order() {
        let rows = [item("a", 1), item("b", 2), item("c", 3)];
        let visible = [item("d", 4), item("a", 1)];
        let mut selection = Selection::default();
        selection.set(&rows, None, true).unwrap();
        selection.set(&rows, Some("b"), false).unwrap();
        selection.set(&visible, Some("d"), true).unwrap();
        let ids = |all| selection.clipboard_items(&visible, all).unwrap().into_iter()
            .map(|row| row.id.clone()).collect::<Vec<_>>();
        assert_eq!(ids(false), ["d", "a"]);
        assert_eq!(ids(true), ["a", "d", "c"]);
        assert_eq!(ids(true), selection.export_snapshot(4).unwrap().order.unwrap());
    }

    #[test]fn selection_survives_pages_but_rejects_identity_changes(){
        let first=vec![item("a",1),item("b",2)];let second=vec![item("c",51),item("d",52)];
        let mut s=Selection::default();s.set(&first,Some("a"),true).unwrap();s.set(&second,None,true).unwrap();
        assert_eq!(s.count(),3);s.set(&second,Some("d"),false).unwrap();
        assert!(s.contains("a")&&s.contains("c"));assert!(s.set(&first,Some("missing"),true).is_err());
        assert!(s.validate(&[item("a",2)]).is_err());assert!(project(&s.snapshot().unwrap(),&item("a",2)).is_err());
        s.set(&second,None,false).unwrap();assert_eq!(s.count(),1);s.clear();assert!(s.snapshot().is_err());
    }

    #[test]
    fn context_selection_preserves_checked_rows_and_replaces_only_for_a_valid_visible_target() {
        let visible = [item("a", 1), item("b", 2)];
        let mut selection = Selection::default();
        selection.set(&visible, Some("a"), true).unwrap();
        selection.set(&[item("other-page", 51)], None, true).unwrap();
        assert!(!selection.select_context_row(&visible, "a").unwrap());
        assert!(selection.select_context_row(&visible, "missing").is_err());
        assert!(selection.select_context_row(&[item("a", 3)], "a").is_err());
        assert_eq!(selection.count(), 2);
        assert!(selection.contains("other-page"));
        assert!(selection.select_context_row(&visible, "b").unwrap());
        assert_eq!(selection.count(), 1);
        assert!(selection.contains("b"));
    }

    #[test]
    fn left_and_range_gestures_replace_only_visible_rows() {
        let page = [item("a", 1), item("b", 2), item("c", 3), item("d", 4)];
        let mut selected = Selection::default();
        selected.set(&[item("other-page", 51)], None, true).unwrap();
        selected.apply_gesture(&page, "a", Gesture::Single).unwrap();
        selected.apply_gesture(&page, "d", Gesture::Toggle).unwrap();
        selected.apply_gesture(&page, "c", Gesture::Range { anchor: "a".into(), extend: false }).unwrap();
        assert!(selected.contains("a") && selected.contains("b") && selected.contains("c") && !selected.contains("d"));
        selected.apply_gesture(&page, "c", Gesture::Single).unwrap();
        assert!(selected.contains("other-page") && selected.contains("c"));
        assert_eq!(selected.count(), 2);
        let invalid_page = [item("c", 17), item("d", 4)];
        assert!(selected.apply_gesture(&invalid_page, "d", Gesture::Single).is_err());
        assert_eq!(selected.count(), 2);
    }

    #[test]
    fn selected_files_follow_insertion_order_and_bound_page_changes() {
        let visible = (0..34).rev().map(|index| item(&format!("f{index:02}"), index + 1)).collect::<Vec<_>>();
        let mut selection = Selection::default();
        assert!(selection.set(&visible, None, true).unwrap());
        assert!(!selection.set(&visible, Some("f33"), true).unwrap());
        let page = selection.group(&visible[..30]);
        assert_eq!((page.files[0].id.as_str(), page.files[31].id.as_str(), page.start, page.outside), ("f33", "f02", 0, 4));
        assert!(selection.change_group(true));
        assert_eq!(selection.group(&[]).files.iter().map(|file| file.id.as_str()).collect::<Vec<_>>(), ["f01", "f00"]);
        assert!(!selection.change_group(true));
        selection.set(&visible[32..], None, false).unwrap();
        assert_eq!(selection.group(&visible).start, 0);
        selection.set(&visible, Some("f33"), false).unwrap();
        selection.set(&visible, Some("f33"), true).unwrap();
        assert_eq!(selection.group(&visible).files.last().unwrap().id, "f33");
    }
}
