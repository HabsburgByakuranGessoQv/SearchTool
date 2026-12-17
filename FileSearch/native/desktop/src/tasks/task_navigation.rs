//! In-memory task history. A move is committed only after validating the target page.
use super::{SearchWindow, State, Result, result_query, result_selection, require};
use std::sync::Arc;

const MAX_ENTRIES: usize = 32;
const MAX_VIEW: usize = 4 * 1024 * 1024;
const MAX_TOTAL: usize = 16 * 1024 * 1024;

// Match the serialized byte count without allocating a second copy of the
// query, cursor stack and preview bookmarks. Stop at the existing view limit.
struct ViewSize(usize);
impl std::io::Write for ViewSize {
    fn write(&mut self, bytes:&[u8])->std::io::Result<usize> {
        if bytes.len()>MAX_VIEW.saturating_sub(self.0) {
            return Err(std::io::ErrorKind::WriteZero.into());
        }
        self.0+=bytes.len();
        Ok(bytes.len())
    }
    fn flush(&mut self)->std::io::Result<()> {Ok(())}
}

fn encoded_size(selection:usize, value:&impl serde::Serialize)->Option<usize> {
    if selection>MAX_VIEW {return None;}
    let mut size=ViewSize(selection);
    serde_json::to_writer(&mut size,value).ok()?;
    Some(size.0)
}

pub(super) enum Open {
    History(String, String),
    PrepareResume(String, String),
    Session(String,String,String,String),
    Retained(String, String),
    Move(bool),
    Current(String, String),
}

impl Open {
    pub(super) fn stored_results_only(&self) -> bool {
        matches!(self, Self::History(..) | Self::PrepareResume(..))
    }
}

#[derive(Default, Clone, serde::Serialize)]
pub(super) struct Position {
    pub revision: String,
    pub selected: String,
    pub active_row: String,
    pub anchor: String,
    pub column: i32,
    pub scroll: (f32, f32),
    pub mode: i32,
    pub page: i32,
    pub enabled: bool,
    pub pane: i32,
    pub text: Option<super::detached_text::TaskText>,
    pub visual: Option<super::detached_visual::TaskBookmark>,
    pub quick: Option<String>,
}

impl Position {
    pub fn validate_keyboard(&mut self,s:&State,keyboard:[Option<u64>;2]) {
        for (id,sequence) in [&mut self.active_row,&mut self.anchor].into_iter().zip(keyboard) {
            if !s.items.iter().any(|row|row.id==*id && Some(row.sequence)==sequence) {id.clear();}
        }
        if self.active_row.is_empty() && s.items.iter().any(|row|row.id==self.selected)
            && s.selection.contains(&self.selected) {
            self.active_row.clone_from(&self.selected);
        }
    }

    pub fn capture(ui: &SearchWindow) -> Self {
        Self {
            text: super::detached_text::TaskText::capture(ui),
            visual: super::detached_visual::TaskBookmark::capture(ui),
            ..Self::list(ui)
        }
    }

    // Safe while a detached window registry is borrowed. Do not read preview registries here.
    pub fn list(ui: &SearchWindow) -> Self {
        Self {
            revision: ui.get_page_revision().into(), selected: ui.get_selected().into(),
            active_row:ui.get_result_row_focus().into(), anchor:ui.get_result_selection_anchor().into(),
            column:ui.get_result_focused_column(),
            scroll: (ui.get_task_scroll_x(), ui.get_task_scroll_y()),
            mode: ui.get_preview_mode(), page: ui.get_preview_visual_page(),
            enabled: ui.get_result_preview_enabled(), pane: ui.get_compact_pane(),
            text: None, visual: None,
            quick: ui.get_result_quick_dirty().then(||ui.get_result_quick_text().into()),
        }
    }
}

pub(super) struct View {
    pub query: result_query::Query,
    pub selection: result_selection::Selection,
    pub boundary: u64,
    pub cursors: Vec<Option<String>>,
    pub position: Position,
    pub attribution: bool,
    pub caption: String,
    first: Option<(String, u64)>,
    // Ctrl+arrow may focus a different row from the preview or selection.
    // Retain identity only, never a row payload or an open reader.
    keyboard: [Option<u64>;2],
    preview: Option<(u64, Option<String>, Option<String>, bool)>,
    bytes: usize,
}

impl View {
    pub fn saved_rows(&self,current:bool)->(Option<(&str,u64)>,Option<(&str,u64)>) {
        let first=self.first.as_ref().map(|(id,n)|(id.as_str(),*n));
        // WPF uses the grid's current row. A preview may belong to a different page.
        let active=match self.keyboard[0] {
            Some(n) if current || self.selection.contains(&self.position.active_row)=>
                Some((self.position.active_row.as_str(),n)),
            None=>self.preview.as_ref().filter(|(_,_,_,explicit)|!*explicit)
                .map(|(n,..)|(self.position.selected.as_str(),*n)),
            _=>None,
        };
        (first,active)
    }
    pub fn capture(s: &State, mut position: Position) -> Option<Arc<Self>> {
        let boundary = s.boundary?;
        if position.revision != s.page_revision.to_string() { return None; }
        // MainWindow.TaskSelectedPreview falls back only when no preview was bound.
        // Never transfer a bookmark to the fallback row.
        if position.enabled && position.selected.is_empty() {
            let row=s.items.iter().find(|row|row.id==position.active_row)
                .or_else(||s.items.iter().find(|row|s.selection.contains(&row.id)));
            if let Some(row)=row.filter(|row|s.selection.contains(&row.id)){
                position.selected.clone_from(&row.id);
                position.text=None;
                position.visual=None;
            }
        }
        if position.text.as_mut().is_some_and(|text| !text.bind(s)) {position.text=None;}
        let first = s.items.first().map(|item| (item.id.clone(), item.sequence));
        let explicit=s.cross_page_preview.as_deref()==Some(position.selected.as_str());
        let preview = s.selection.item(&position.selected)
            .filter(|saved|saved.sequence>0 && saved.sequence<=boundary &&
                s.items.iter().find(|i|i.id==position.selected).map_or(explicit,|row|
                    row.sequence==saved.sequence && row.hash==saved.hash && row.provider==saved.provider))
            .map(|i|(i.sequence, i.hash.clone(), i.provider.clone(), explicit));
        let keyboard=[&mut position.active_row,&mut position.anchor].map(|id|{
            let sequence=s.items.iter().find(|row|row.id==*id).map(|row|row.sequence);
            if sequence.is_none() {id.clear();}
            sequence
        });
        // Count the selection with its existing export/preview metadata budget.
        // No pixel buffers, reader handles, or preview text enter the journal.
        let caption = s.frozen_request.as_ref().map(super::task_conditions::portable_caption).unwrap_or_default();
        let bytes = encoded_size(s.selection.navigation_bytes(), &(
            &caption,
            &s.query, &s.cursors, &position, &first, &preview, &keyboard, boundary
        ))?;
        Some(Arc::new(Self {
            query: s.query.clone(), selection: s.selection.clone(), boundary,
            cursors: s.cursors.clone(), position, first, preview, keyboard, bytes,
            attribution: s.has_content_attribution, caption,
        }))
    }

    pub fn validate_restore(&self,trial:bool,last:u64)->Result<()> {
        // Slint stores the negative translation, WPF the positive offset.
        let (x,y)=self.position.scroll;
        require(x.is_finite() && y.is_finite() && x<=0. && y<=0. &&
            self.boundary<=last && (trial || self.query.draft.view!=0) &&
            self.query.has_marks()==self.query.mark_boundary().is_some() &&
            self.cursors.first()==Some(&None) &&
            self.cursors.iter().skip(1).all(|cursor|cursor.as_ref().is_some_and(|v|!v.is_empty())),
            "任务视图无法恢复，原工作区保持不变。")
    }

    pub fn validate(&self, page: &super::Page, last: u64) -> Result<()> {
        require(page.boundary == self.boundary && self.boundary <= last &&
            self.first.as_ref().map(|(id,n)|(id.as_str(),*n)) ==
                page.items.first().map(|i|(i.id.as_str(),i.sequence)),
            "任务结果范围已经变化，原工作区保持不变。")?;
        require(self.selection.scope_members().all(|(id,n)| !id.is_empty() && n > 0 && n <= last),
            "任务选择范围无法确认，原工作区保持不变。")?;
        self.selection.validate(&page.items)
    }

    pub fn restore_position(&self,s:&State)->Position {
        let mut position=self.position.clone();
        position.validate_keyboard(s,self.keyboard);
        position
    }

    pub fn preview_origin(&self, s: &State) -> Option<super::PreviewOrigin> {
        let (sequence, hash, provider, explicit) = self.preview.as_ref()?;
        let id = &self.position.selected;
        if s.boundary!=Some(self.boundary) || *sequence>self.boundary {return None;}
        let same=|item:&super::Item| item.sequence==*sequence && item.hash==*hash && item.provider==*provider;
        if !same(s.selection.item(id)?) {return None;}
        match s.items.iter().find(|i|i.id==*id) {
            Some(row) if same(row)=>Some(super::PreviewOrigin::Result),
            None if *explicit=>Some(super::PreviewOrigin::RestoredSelection),
            _=>None,
        }
    }
}

#[derive(Clone)]
struct Entry {
    topic: super::history_caption::Topic,
    id: String,
    started: String,
    view: Option<Arc<View>>,
}

#[derive(Clone,Default)]
pub(super) struct Journal {
    entries: Vec<Entry>,
    opened: Vec<Entry>,
    current: usize,
}

impl Journal {
    pub fn retained_views(&self)->impl Iterator<Item=(&str,&str,&View)> {
        self.opened.iter().rev().filter_map(|entry|
            Some((entry.id.as_str(),entry.started.as_str(),entry.view.as_deref()?)))
    }
    pub fn has(&self,id:&str,time:&str)->bool {
        self.opened.iter().any(|e|e.id==id && e.started==time)
    }

    fn adjacent(&self, forward: bool) -> Option<usize> {
        if forward { (self.current + 1 < self.entries.len()).then_some(self.current + 1) }
        else { self.current.checked_sub(1) }
    }

    pub fn target(&self, forward: bool) -> Result<(String,String,Option<Arc<View>>)> {
        let entry = &self.entries[self.adjacent(forward).ok_or("没有可切换的任务。")?];
        Ok((entry.id.clone(),entry.started.clone(),entry.view.clone()))
    }

    pub fn history_view(&self, current: Option<&str>, id: &str, started: &str) -> Option<Arc<View>> {
        if current == Some(id) { return None; }
        self.session_view(id,started).or_else(|| self.entries.iter().rev()
                .find(|e| e.id == id && e.started == started).and_then(|e| e.view.clone()))
    }

    // Session history only uses the opened workspace. Explicit history also
    // searches the navigation journal after an entry has been removed.
    pub fn session_view(&self, id: &str, started: &str) -> Option<Arc<View>> {
        self.opened.iter().find(|e| e.id == id && e.started == started)
            .and_then(|e| e.view.clone())
    }

    fn retained_index(&self, current: Option<&str>, id: &str, started: &str) -> Result<usize> {
        require(current != Some(id), "此任务已经是当前任务。")?;
        self.opened.iter().position(|e| e.id == id && e.started == started)
            .ok_or_else(|| "此任务入口已移除，请重新打开菜单或从历史选择。".into())
    }

    pub fn retained(&self, current: Option<&str>, id: &str, started: &str) -> Result<Option<Arc<View>>> {
        Ok(self.opened[self.retained_index(current,id,started)?].view.clone())
    }

    pub fn remove(&mut self, current: Option<&str>, id: &str, started: &str) -> Result<()> {
        let index = self.retained_index(current,id,started)?;
        self.opened.remove(index);
        Ok(())
    }

    fn remember(&mut self, mut entry: Entry, preserve_missing: bool) {
        if let Some(index) = self.opened.iter().position(|e| e.id == entry.id) {
            let old = self.opened.remove(index);
            if old.started == entry.started && entry.topic.head.is_empty() { entry.topic = old.topic; }
            if preserve_missing && old.started == entry.started && entry.view.is_none() { entry.view = old.view; }
        }
        self.opened.push(entry);
        if self.opened.len() > MAX_ENTRIES { self.opened.remove(0); }
        let mut total = 0;
        for e in self.opened.iter_mut().rev() {
            if let Some(view) = &e.view {
                total += view.bytes;
                if total > MAX_TOTAL { e.view = None; }
            }
        }
    }

    // Refresh only the opened workspace, without moving Back/Forward.
    pub(super) fn capture_menu(&mut self, current: Option<(String,String,Capture)>) {
        let Some((id,started,capture)) = current else { return };
        let preserve = matches!(capture, Capture::Unavailable);
        let view = if let Capture::Saved(view) = capture { Some(view) } else { None };
        self.remember(Entry { id, started, view, topic:Default::default() }, preserve);
    }

    fn visit(&mut self, id: &str, started: &str, view: Option<Arc<View>>) {
        if self.entries.get(self.current).is_some_and(|e|e.id == id && e.started == started) { return; }
        self.entries.truncate(self.current + 1);
        self.entries.push(Entry{id:id.into(), started:started.into(), view, topic:Default::default()});
        if self.entries.len() > MAX_ENTRIES { self.entries.remove(0); }
        self.current = self.entries.len()-1;
    }

    pub fn commit(&mut self, source: Option<(String,String,Capture)>,
        id: &str, started: &str, direction: Option<bool>) -> Result<()> {
        self.commit_open(source,id,started,direction,None)
    }

    pub fn commit_open(&mut self, source: Option<(String,String,Capture)>,
        id: &str, started: &str, direction: Option<bool>, restored: Option<Arc<View>>) -> Result<()> {
        let target = if let Some(forward) = direction {
            let index = self.adjacent(forward).ok_or("任务切换记录已经变化。")?;
            let e = &self.entries[index];
            require(e.id == id && e.started == started &&
                source.as_ref().is_some_and(|(old,time,_)|self.entries[self.current].id == *old &&
                    self.entries[self.current].started == *time), "任务切换记录已经变化。")?;
            Some(index)
        } else { None };
        if let Some((old,time,view)) = source {
            self.visit(&old,&time,None);
            let preserve_missing = matches!(view, Capture::Unavailable);
            self.entries[self.current].view = match view {
                Capture::Saved(snapshot) => Some(snapshot),
                Capture::Unavailable | Capture::OverBudget => None,
            };
            self.remember(self.entries[self.current].clone(), preserve_missing);
            self.trim_views();
        }
        if let Some(index) = target {
            self.current = index;
        } else {
            self.visit(id,started,restored.clone());
            self.trim_views();
        }
        // Capturing the departing page may have evicted the target. The
        // validated view used for this open remains the authoritative one.
        let mut entry=self.entries[self.current].clone();
        if restored.is_some() { entry.view=restored; }
        self.remember(entry, true);
        Ok(())
    }

    // A caption belongs to the identity, independent of the evictable view and draft.
    pub fn describe_current(&mut self, request: &serde_json::Value) {
        let Some(entry) = self.entries.get_mut(self.current) else { return };
        entry.topic = super::history_caption::Topic::frozen(request);
        if let Some(opened) = self.opened.iter_mut().find(|e| e.id == entry.id && e.started == entry.started) {
            opened.topic = entry.topic.clone();
        }
    }

    pub fn topic(&self, id: &str, started: &str) -> Option<&super::history_caption::Topic> {
        self.opened.iter().chain(self.entries.iter()).find(|e| e.id == id && e.started == started).map(|e| &e.topic)
    }

    fn trim_views(&mut self) {
        let mut total: usize = self.entries.iter().filter_map(|e|e.view.as_ref()).map(|v|v.bytes).sum();
        for (i,e) in self.entries.iter_mut().enumerate() {
            if total <= MAX_TOTAL { break; }
            if i != self.current {
                if let Some(v) = e.view.take() { total -= v.bytes; }
            }
        }
    }

    pub fn publish(&self, state: &State, weak: &slint::Weak<SearchWindow>) {
        let previous = state.job.is_some() && self.adjacent(false).is_some();
        let next = state.job.is_some() && self.adjacent(true).is_some();
        state.opened_controls.publish(weak,self);
        let edits = state.task_edits.identities();
        let collisions = super::history_caption::collisions(self.opened.iter().map(|e| e.id.as_str()));
        let rows: Vec<_> = self.opened.iter().rev().map(|e| {
            let mut name = e.topic.label(&e.id, &e.started, collisions.contains(&super::history_caption::short(&e.id)));
            let badge = if state.job.as_ref() == Some(&e.id) {
                name.push_str("（当前）"); "current"
            } else if e.view.is_some() { "view" } else { "home" };
            if e.view.is_none() { name.push_str("（仅保留入口）"); }
            let edited = edits.iter().any(|(id,time)| *id == e.id && *time == e.started);
            if edited { name.push_str("（有暂存编辑）"); }
            let (operation,prompt)=state.opened_controls.details(&e.id,&e.started);
            (e.id.clone(),e.started.clone(),name,badge,e.view.is_some(),edited,state.opened_controls.available(&e.id),operation,prompt)
        }).collect();
        let omitted: Vec<_> = edits.into_iter().filter(|(id,time)| !self.has(id,time)).collect();
        super::post(weak,move|u|{
            u.set_omitted_edits(slint::ModelRc::new(slint::VecModel::from(omitted.into_iter()
                .map(|(id,time)|super::Row{key:id.into(),detail:time.into(),..Default::default()})
                .collect::<Vec<_>>())));
            u.set_can_previous_task(previous);
            u.set_can_next_task(next);
            u.set_opened_tasks(slint::ModelRc::new(slint::VecModel::from(rows.into_iter()
                .map(|(id,time,name,badge,has_view,edited,available,operation,prompt)|super::OpenedTask{
                    key:id.into(),detail:time.into(),name:name.into(),badge:badge.into(),has_view,edited,available,
                    operation:operation.into(),prompt:prompt.into()})
                .collect::<Vec<_>>())));
        });
    }
}

// WPF preserves a previous opened view only when no page was available to capture.
// An oversized replacement must evict it, including from portable workspace saves.
pub(super) enum Capture {
    Unavailable,
    OverBudget,
    Saved(Arc<View>),
}

pub(super) fn source(s:&State,position:Position)->Option<(String,String,Capture)> {
    let (job, started) = (s.job.clone()?, s.job_started.clone()?);
    let capture = if s.boundary.is_none() || position.revision != s.page_revision.to_string() {
        Capture::Unavailable
    } else {
        View::capture(s,position).map_or(Capture::OverBudget,Capture::Saved)
    };
    Some((job,started,capture))
}

#[cfg(test)]
mod tests {
    use super::*;
    fn source_id(id:&str)->Option<(String,String,Capture)> {
        Some((id.into(),"T".into(),Capture::Unavailable))
    }

    #[test]
    fn explicit_history_avoids_automatic_source_reads() {
        let key=||String::from("id");
        assert!(Open::History(key(),key()).stored_results_only());
        assert!(Open::PrepareResume(key(),key()).stored_results_only());
        for target in [Open::Move(true),Open::Move(false),Open::Current(key(),key()),
            Open::Retained(key(),key()),Open::Session(key(),key(),key(),key())] {
            assert!(!target.stored_results_only());
        }
    }

    #[test]
    fn moves_require_both_identities_and_new_branch_drops_forward_entries() {
        let mut j=Journal::default();
        j.commit(None,"a","T",None).unwrap();
        j.commit(source_id("a"),"b","T",None).unwrap();
        assert_eq!(j.target(false).unwrap().0,"a");
        assert!(j.commit(source_id("x"),"a","T",Some(false)).is_err());
        assert!(j.commit(source_id("b"),"a","stale",Some(false)).is_err());
        assert!(j.target(true).is_err());
        j.commit(source_id("b"),"a","T",Some(false)).unwrap();
        assert_eq!(j.target(true).unwrap().0,"b");
        j.commit(source_id("a"),"c","T",None).unwrap();
        assert!(j.target(true).is_err());
        for n in 0..40 { j.visit(&n.to_string(),"T",None); }
        assert_eq!(j.entries.len(),32);
        assert_eq!(j.entries[0].id,"8");
    }

    #[test]
    fn history_survives_branching_but_current_refresh_and_reused_id_do_not_restore() {
        let mut s=State::new();
        s.boundary=Some(7);
        let v=View::capture(&s,Position{revision:s.page_revision.to_string(),..Default::default()}).unwrap();
        let mut j=Journal::default();
        j.commit(None,"a","T",None).unwrap();
        j.commit(source_id("a"),"b","T",None).unwrap();
        j.commit(Some(("b".into(),"T".into(),Capture::Saved(v.clone()))),"a","T",Some(false)).unwrap();
        assert!(j.remove(Some("a"),"a","T").is_err());
        assert!(j.remove(Some("a"),"b","other").is_err());
        j.remove(Some("a"),"b","T").unwrap();
        assert!(j.retained(Some("a"),"b","T").is_err());
        assert!(j.session_view("b","T").is_none());
        assert!(Arc::ptr_eq(&j.history_view(Some("a"),"b","T").unwrap(),&v));
        j.commit(source_id("a"),"b","T",Some(true)).unwrap();
        j.commit(Some(("b".into(),"T".into(),Capture::Saved(v.clone()))),"a","T",Some(false)).unwrap();
        j.commit(source_id("a"),"c","T",None).unwrap();
        assert!(j.target(true).is_err());
        assert!(Arc::ptr_eq(&j.history_view(Some("c"),"b","T").unwrap(),&v));
        assert!(j.history_view(Some("b"),"b","T").is_none());
        assert!(j.history_view(Some("c"),"b","other").is_none());
        for i in 0..40 { j.commit(None,&i.to_string(),"T",None).unwrap(); }
        assert_eq!(j.opened.len(),32);
        assert_eq!(j.opened[0].id,"8");
    }

    #[test]
    fn explicit_history_reinstates_removed_view_for_session_and_navigation() {
        let mut s=State::new();
        s.boundary=Some(7);
        let view=View::capture(&s,Position{revision:s.page_revision.to_string(),..Default::default()}).unwrap();
        let mut j=Journal::default();
        j.commit(Some(("a".into(),"T".into(),Capture::Saved(view.clone()))),"b","T",None).unwrap();
        j.remove(Some("b"),"a","T").unwrap();
        assert!(j.session_view("a","T").is_none());
        let restored=j.history_view(Some("b"),"a","T").unwrap();
        j.commit_open(source_id("b"),"a","T",None,Some(restored)).unwrap();
        assert!(Arc::ptr_eq(&j.session_view("a","T").unwrap(),&view));
        assert!(j.session_view("a","other").is_none());
        assert!(Arc::ptr_eq(j.entries[j.current].view.as_ref().unwrap(),&view));
        assert_eq!(j.target(false).unwrap().0,"b");
    }

    #[test]
    fn opening_menu_tracks_actual_view_without_moving_navigation() {
        let mut s=State::new();
        s.job=Some("a".into());
        s.job_started=Some("T".into());
        let position=Position {revision:s.page_revision.to_string(),..Default::default()};
        let mut journal=Journal::default();
        journal.capture_menu(source(&s,position.clone()));
        assert!(journal.has("a","T") && journal.opened[0].view.is_none());
        s.boundary=Some(7);
        journal.capture_menu(source(&s,position.clone()));
        s.boundary=None;
        journal.capture_menu(source(&s,position.clone()));
        assert_eq!(journal.opened[0].view.as_ref().unwrap().boundary,7);
        s.boundary=Some(9);
        s.cursors.push(Some("x".repeat(MAX_VIEW)));
        journal.capture_menu(source(&s,position));
        assert!(journal.opened[0].view.is_none());
        assert!(journal.entries.is_empty());
    }

    #[test]
    fn oversized_replacement_drops_stale_opened_and_portable_view_but_keeps_entry() {
        let mut s = State::new();
        s.job = Some("a".into());
        s.job_started = Some("T".into());
        s.boundary = Some(7);
        let position = Position { revision:s.page_revision.to_string(), ..Default::default() };
        let mut journal = Journal::default();
        journal.commit(source(&s,position.clone()),"b","T",None).unwrap();
        journal.commit(source_id("b"),"a","T",Some(false)).unwrap();
        // A provisional page is not a replacement for the retained view.
        s.boundary = None;
        journal.commit(source(&s,position.clone()),"b","T",Some(true)).unwrap();
        assert_eq!(journal.retained(Some("b"),"a","T").unwrap().unwrap().boundary,7);
        journal.commit(source_id("b"),"a","T",Some(false)).unwrap();
        s.boundary = Some(9);
        s.cursors.push(Some("x".repeat(MAX_VIEW)));
        journal.commit(source(&s,position),"b","T",Some(true)).unwrap();
        assert!(journal.has("a","T"));
        assert!(journal.retained(Some("b"),"a","T").unwrap().is_none());
        assert!(journal.history_view(Some("b"),"a","T").is_none());
        assert!(!journal.retained_views().any(|(id,_,_)|id=="a"));
        let (id,_,view) = journal.target(false).unwrap();
        assert!(id=="a" && view.is_none());
    }

    #[test]
    fn budget_discards_old_views_but_keeps_navigation_and_current_snapshot() {
        let mut j=Journal::default();
        let mut s=State::new();
        s.boundary=Some(1);
        let p=Position{revision:s.page_revision.to_string(),..Default::default()};
        for i in 0..5 {
            let mut v=View::capture(&s,p.clone()).unwrap();
            Arc::get_mut(&mut v).unwrap().bytes=MAX_VIEW;
            j.commit(Some((i.to_string(),"T".into(),Capture::Saved(v))),&(i+1).to_string(),"T",None).unwrap();
        }
        assert!(j.entries[0].view.is_none());
        assert!(j.opened[0].view.is_none());
        assert_eq!(j.opened.iter().filter(|e|e.view.is_some()).count(),4);
        assert!(j.target(false).unwrap().2.is_some());
        assert_eq!(j.entries.len(),6);
        s.cursors.push(Some("a".repeat(MAX_VIEW)));
        assert!(View::capture(&s,p).is_none());
    }

    #[test]
    fn counted_view_size_includes_escapes_and_multibyte_scalars_at_the_limit() {
        let payload=("中文😀\n\t\"\\",vec![Some("位置"),None]);
        let bytes=serde_json::to_vec(&payload).unwrap().len();
        assert_eq!(encoded_size(0,&payload),Some(bytes));
        assert_eq!(encoded_size(MAX_VIEW-bytes,&payload),Some(MAX_VIEW));
        assert_eq!(encoded_size(MAX_VIEW-bytes+1,&payload),None);
        assert_eq!(encoded_size(usize::MAX,&payload),None);
    }

    #[test]
    fn keyboard_row_anchor_and_preview_are_independent_and_identity_bound() {
        let mut s=State::new();
        s.select("a".into(),false,false);
        s.boundary=Some(8);
        for (key,sequence) in [("preview",1),("keyboard",2),("anchor",3)] {
            s.items.push(super::super::result_selection::tests::item(key,sequence));
        }
        s.selection.set(&s.items,Some("preview"),true).unwrap();
        let p=Position{revision:s.page_revision.to_string(),selected:"preview".into(),
            active_row:"keyboard".into(),anchor:"anchor".into(),column:4,..Default::default()};
        s.frozen_request=Some(serde_json::json!({"nameContains":"原始条件"}));
        let view=View::capture(&s,p).unwrap();
        s.frozen_request=Some(serde_json::json!({"nameContains":"修改后的条件"}));
        assert_eq!(view.caption,"名称 原始条件");
        let restored=view.restore_position(&s);
        assert_eq!(restored.active_row,"keyboard");
        assert_eq!(view.saved_rows(true).1,Some(("keyboard",2)));
        assert_eq!(view.saved_rows(false).1,None);
        assert_eq!(restored.anchor,"anchor");
        assert_eq!(restored.column,4);
        assert_eq!(restored.selected,"preview");
        s.items[1].sequence=7;
        s.items.pop();
        let stale=view.restore_position(&s);
        assert_eq!(stale.active_row,"preview");
        assert!(stale.anchor.is_empty());
        s.selection.clear();
        assert!(view.restore_position(&s).active_row.is_empty());
    }

    #[test]
    fn missing_preview_falls_back_to_selected_current_row_only(){
        let mut s=State::new();
        s.select("a".into(),false,false);
        s.boundary=Some(8);
        for (id,n) in [("one",1),("two",2)]{s.items.push(super::super::result_selection::tests::item(id,n));}
        s.selection.set(&s.items,Some("two"),true).unwrap();
        let mut p=Position{revision:s.page_revision.to_string(),enabled:true,..Default::default()};
        let fallback=View::capture(&s,p.clone()).unwrap();
        assert_eq!(fallback.position.selected,"two");
        assert!(fallback.preview_origin(&s).is_some());
        p.active_row="one".into();
        assert!(View::capture(&s,p.clone()).unwrap().preview_origin(&s).is_none());
        p.active_row="two".into();
        p.selected="missing".into();
        assert!(View::capture(&s,p).unwrap().preview_origin(&s).is_none());
    }

    #[test]
    fn only_an_explicit_selected_target_can_reopen_off_page() {
        let mut s=State::new();
        s.select("a".into(),false,false);
        s.boundary=Some(8);
        s.items.push(super::super::result_selection::tests::item("file",2));
        let p=Position{revision:s.page_revision.to_string(),selected:"file".into(),..Default::default()};
        s.selection.set(&s.items,Some("file"),true).unwrap();
        let on=View::capture(&s,p.clone()).unwrap();
        assert!(matches!(on.preview_origin(&s),Some(super::super::PreviewOrigin::Result)));
        s.items.clear();
        assert!(on.preview_origin(&s).is_none());
        assert!(View::capture(&s,p.clone()).unwrap().preview_origin(&s).is_none());
        s.cross_page_preview=Some("file".into());
        let off=View::capture(&s,p).unwrap();
        assert_eq!(off.saved_rows(true).1,None);
        assert!(matches!(off.preview_origin(&s),Some(super::super::PreviewOrigin::RestoredSelection)));
        s.boundary=Some(9);
        assert!(off.preview_origin(&s).is_none());
        s.boundary=Some(8);
        s.selection.clear();
        assert!(off.preview_origin(&s).is_none());
    }

    #[test]
    fn view_binds_page_cursor_selection_and_does_not_follow_a_new_boundary() {
        let mut s=State::new();
        s.select("a".into(),false,false);
        s.boundary=Some(8);
        s.cursors.push(Some("next".into()));
        s.items.push(super::super::result_selection::tests::item("one",1));
        s.selection.set(&s.items,Some("one"),true).unwrap();
        s.query=result_query::Query::parse(result_query::Draft{view:1,path:"采购".into(),sort:1,descending:true,..Default::default()}).unwrap();
        let p=Position{revision:s.page_revision.to_string(),scroll:(-30.,-42.),selected:"one".into(),..Default::default()};
        let view=View::capture(&s,p.clone()).unwrap();
        assert!(view.validate_restore(false,9).is_ok());
        assert!(view.validate_restore(false,7).is_err());
        for x in [1.,f32::INFINITY,f32::NEG_INFINITY,f32::NAN] {
            let mut bad=p.clone();
            bad.scroll.0=x;
            assert!(View::capture(&s,bad).is_none_or(|v|v.validate_restore(false,9).is_err()));
        }
        let mut bad=View::capture(&s,p.clone()).unwrap();
        let snapshot=Arc::get_mut(&mut bad).unwrap();
        snapshot.query=result_query::Query::initial(true);
        assert!(snapshot.validate_restore(false,9).is_err());
        assert!(snapshot.validate_restore(true,9).is_ok());
        snapshot.query.draft.marks[1]=true;
        assert!(snapshot.validate_restore(true,9).is_err());
        snapshot.query.use_mark_boundary(Some(0));
        assert!(snapshot.validate_restore(true,9).is_ok());
        snapshot.cursors.push(None);
        assert!(snapshot.validate_restore(true,9).is_err());
        s.selection.clear();
        assert!(view.selection.contains("one"));
        assert_eq!(view.position.scroll,(-30.,-42.));
        assert_eq!(view.query.draft.path,"采购");
        assert!(view.query.draft.descending);
        assert_eq!(view.cursors[1].as_deref(),Some("next"));
        let mut page=super::super::Page{total:1,boundary:8,next:None,items:s.items.clone(),display:vec![],receipt:serde_json::Value::Null};
        assert!(view.validate(&page,9).is_ok());
        page.boundary=9;
        assert!(view.validate(&page,9).is_err());
        page.boundary=8;
        page.items[0].sequence=2;
        assert!(view.validate(&page,9).is_err());
        s.page_revision+=1;
        assert!(View::capture(&s,p).is_none());
    }
}
