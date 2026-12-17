use super::{Active, Item, Peer, Policy, task_edits, task_navigation, Result, SearchInput, SearchWindow, State,
    history_tasks, result_query, result_selection};
use serde_json::{Value, json};
use slint::{ComponentHandle, Weak};
use std::{path::Path, sync::Arc};

pub(super) struct TaskView {
    snapshot: Arc<Snapshot>,
    position: Option<task_navigation::Position>,
}

struct Snapshot {
    job: String,
    rows: Vec<(String, u64)>,
    attribution: bool,
    started: String,
    request: Value,
    boundary: u64,
    cursors: Vec<Option<String>>,
    query: result_query::Query,
    selection: result_selection::Selection,
}

impl TaskView {
    pub fn request(&self) -> &Value { &self.snapshot.request }

    pub fn capture(state: &State) -> Option<Arc<Self>> {
        Some(Arc::new(Self { position: None, snapshot: Arc::new(Snapshot {
            job: state.job.clone()?,
            rows: state.items.iter().map(|row| (row.id.clone(),row.sequence)).collect(),
            attribution: state.has_content_attribution,
            started: state.job_started.clone()?, request: state.frozen_request.clone()?,
            boundary: state.boundary?, cursors: state.cursors.clone(), query: state.query.clone(),
            selection: state.selection.clone() }) }))
    }

    pub fn at_list(self: &Arc<Self>, ui: &SearchWindow) -> Arc<Self> {
        Arc::new(Self { snapshot: self.snapshot.clone(), position: Some(task_navigation::Position::list(ui)) })
    }

    fn list_position(&self, state: &State) -> Result<task_navigation::Position> {
        let mut position = self.position.clone().unwrap_or_default();
        let (x,y) = position.scroll;
        super::require(x.is_finite() && y.is_finite() && x <= 0. && y <= 0.,
            "无法确认原任务滚动位置，已保留独立窗口。")?;
        let keyboard = [&position.active_row,&position.anchor].map(|id|
            self.snapshot.rows.iter().find(|(key,_)| key == id).map(|(_,n)| *n));
        position.validate_keyboard(state,keyboard);
        Ok(position)
    }

    fn validate_page(&self, page: &super::Page, last: u64) -> Result<()> {
        super::require(self.snapshot.boundary <= last && page.boundary == self.snapshot.boundary &&
            self.snapshot.rows.first().map(|(id,n)| (id.as_str(),*n)) ==
                page.items.first().map(|row| (row.id.as_str(),row.sequence)),
            "任务结果范围已经变化，原工作区保持不变。")?;
        super::require(self.snapshot.selection.scope_members().all(|(id,n)| !id.is_empty() && n > 0 && n <= last),
            "任务选择范围无法确认，原工作区保持不变。")?;
        self.snapshot.selection.validate(&page.items)
    }

    pub fn prepare(&self, job: &str, current: &State, input: &SearchInput,
        position: task_navigation::Position, keep_draft: bool, peer: &mut Peer,
        root: &Path, policy: &Policy) -> Result<PreparedTask> {
        super::require(job == self.snapshot.job, "独立预览的任务身份已变化。")?;
        let (blank,source) = super::prepare_task_departure(current,input)?;
        current.sessions.check(job,&self.snapshot.started)?;
        let status = peer.call("status", json!({"jobId":job}))?;
        super::require(status["request"] == self.snapshot.request, "原任务的冻结条件已变化。")?;
        let last = super::count(&status, "lastSequence")?;
        super::require(self.snapshot.boundary <= last && self.snapshot.cursors.first() == Some(&None) &&
            self.snapshot.cursors.iter().skip(1).all(|c| c.as_ref().is_some_and(|v| !v.is_empty())),
            "任务视图无法恢复，原工作区保持不变。")?;
        let issues = super::count(&status, "issues")? > 0;
        let observed = current.prepare_open_job(&status,std::time::Instant::now())?;
        let summary = super::format_scan_summary(&status).ok();
        let review = history_tasks::Review::history(job, &self.snapshot.started, status)?;
        let (baseline,target,_) = super::prepare_task_arrival(current,job,&self.snapshot.started,&review,
            source.as_ref(),root,policy)?;
        let keep_window = !target_matches_baseline(job,&self.snapshot.started,&target,current,&baseline);
        let prepared = super::prepare_result_page(peer, root, job, self.snapshot.query.clone(),
            Some(self.snapshot.boundary), self.snapshot.cursors.clone(), None)?;
        self.validate_page(&prepared.page, last)?;
        let mut state = State::new();
        state.known_sequence = last;
        state.task_view_pinned = true;
        state.has_content_attribution = self.snapshot.attribution;
        state.job = Some(job.into());
        state.job_started = Some(self.snapshot.started.clone());
        state.frozen_request = Some(self.snapshot.request.clone());
        state.query = self.snapshot.query.clone();
        state.selection = self.snapshot.selection.clone();
        state.result_trial = self.snapshot.request["isRuleTrial"] == true;
        state.result_has_issues = issues;
        state.page_revision = current.page_revision;
        state.navigation = current.navigation.clone();
        state.navigation.commit(task_navigation::source(current,position),job,&self.snapshot.started,None)?;
        state.navigation.describe_current(&self.snapshot.request);
        state.task_form_baseline = Some(baseline);
        let render = super::apply_result_page(&mut state, prepared)?;
        let list = self.list_position(&state)?;
        let revision = state.page_revision.to_string();
        let render_page = Box::new(move |ui: SearchWindow| {
            super::reset_task_filters(&ui);
            let (progress,counts) = summary.map(|(p,c,_,_,_)| (p,c))
                .unwrap_or_else(|| ("扫描状态暂不可用。".into(),String::new()));
            ui.set_scan_summary_progress(progress.into());
            ui.set_scan_summary_counts(counts.into());
            render(ui.clone_strong());
            super::restore_result_position(&ui,list,revision,true);
        });
        let render_form = (!keep_draft).then(|| {
            let input = super::install_saved_task_form(&mut state,target);
            super::current_form_view(&state, root, policy, input, false, "正在收回同屏…")
        });
        let transition = Transition { blank, source, observed, keep_draft };
        Ok(PreparedTask { state, transition, keep_window, render_page, render_form: render_form.map(|render| Box::new(render) as Render) })
    }
}

#[cfg(test)]
#[test]
fn detached_list_preserves_scroll_and_drops_reused_keyboard_targets() {
    let row = crate::result_selection::tests::item;
    let mut state = State::new();
    state.job = Some("job".into());
    state.job_started = Some("started".into());
    state.frozen_request = Some(json!({}));
    state.boundary = Some(5);
    state.items = vec![row("one",1),row("two",2)];
    let mut view = TaskView::capture(&state).unwrap();
    Arc::get_mut(&mut view).unwrap().position = Some(task_navigation::Position {
        active_row:"two".into(), anchor:"one".into(), scroll:(-17.,-75.), column:4,
        quick:Some("草稿".into()), ..Default::default()
    });
    let pos = view.list_position(&state).unwrap();
    assert_eq!((pos.scroll,pos.column),((-17.,-75.),4));
    assert_eq!(pos.quick.as_deref(),Some("草稿"));
    assert_eq!((pos.active_row.as_str(),pos.anchor.as_str()),("two","one"));
    state.items[1] = row("two",3);
    let pos = view.list_position(&state).unwrap();
    assert!(pos.active_row.is_empty() && pos.anchor=="one");
    Arc::get_mut(&mut view).unwrap().position.as_mut().unwrap().scroll.1=f32::NAN;
    assert!(view.list_position(&state).is_err());
}

#[cfg(test)]
#[test]
fn detached_return_checks_snapshot_and_off_page_selection() {
    let row = crate::result_selection::tests::item;
    let mut state = State::new();
    state.job = Some("job".into());
    state.job_started = Some("started".into());
    state.frozen_request = Some(json!({}));
    state.boundary = Some(2);
    state.items = vec![row("one",1)];
    state.selection.set(&[row("other",3)],Some("other"),true).unwrap();
    let view = TaskView::capture(&state).unwrap();
    let mut page = crate::Page { total:1, boundary:2, next:None, items:state.items,
        display:vec![], receipt:json!({}) };
    assert!(view.validate_page(&page,3).is_ok());
    assert!(view.validate_page(&page,2).is_err());
    page.boundary = 3;
    assert!(view.validate_page(&page,3).is_err());
    page.boundary = 2;
    page.items[0] = row("one",2);
    assert!(view.validate_page(&page,3).is_err());
}

type Render = Box<dyn FnOnce(SearchWindow) + Send>;

pub(super) struct Transition {
    blank: Option<task_edits::Prepared>,
    source: Option<task_edits::Prepared>,
    observed: Active,
    keep_draft: bool,
}

pub(super) struct PreparedTask {
    pub transition: Transition,
    pub keep_window: bool,
    pub state: State,
    pub render_page: Render,
    pub render_form: Option<Render>,
}

impl PreparedTask {
    pub fn item(&mut self, id: &str, sequence: u64, path: &str) -> Result<&Item> {
        let visible = self.state.items.iter().find(|item| item.id == id);
        let item = visible.or_else(|| self.state.selection.item(id))
            .filter(|item| item.sequence == sequence && item.basis.display_path() == path)
            .ok_or("原结果范围内已无法确认此文件。")?;
        if visible.is_none() { self.state.cross_page_preview = Some(id.into()); }
        Ok(item)
    }
}

#[derive(Clone, PartialEq)]
pub(super) struct CurrentView {
    pub form: SearchInput,
    filter: result_query::Draft,
    quick: String,
    pub revision: String,
    selected: String,
    pub section: i32,
    live: bool,
}

impl CurrentView {
    pub fn capture(main: &SearchWindow) -> Self {
        Self { form: SearchInput::from_ui(main), filter: super::result_draft(main),
            quick: main.get_result_quick_text().into(),
            revision: main.get_page_revision().into(), selected: main.get_selected().into(),
            section: main.get_section(), live: main.get_scope_live() }
    }

    pub fn matches_frozen_form(&self, state: &State) -> bool {
        state.previous_form.is_none() && state.task_form_baseline.is_some() && !super::task_form_changed(state,&self.form)
    }
}

// A different task may itself have pending edits, even when the source was clean.
pub(super) fn target_matches_baseline(job: &str, started: &str, target: &super::PreparedTaskForm,
    current: &State, baseline: &task_edits::Prepared) -> bool {
    target.valid && super::compare_task_form(job,started,&target.dynamic_locations,&target.result_scope,
        &target.live,&current.public_filters,true,&target.input).is_ok_and(|value| value == *baseline)
}

pub(super) fn commit(state: &mut State, restored: State, transition: Transition,
    weak: &Weak<SearchWindow>) -> Result<()> {
    // Both capacities were checked before rendering, with the worker retaining exclusive state.
    if let Some(source) = transition.source { state.task_edits.commit(source)?; }
    else if let Some((id,time)) = state.job.as_deref().zip(state.job_started.as_deref()) {
        state.task_edits.remove_matching(id,time);
    }
    state.blanks.leave(transition.blank)?;
    state.navigation = restored.navigation;
    state.task_form_baseline = restored.task_form_baseline;
    state.known_sequence = restored.known_sequence;
    state.task_view_pinned = restored.task_view_pinned;
    state.has_content_attribution = restored.has_content_attribution;
    state.unfiltered_total = restored.unfiltered_total;
    state.auto_revision_floor = None;
    state.failed_auto_boundary = None;
    state.refresh_after_selection = false;
    state.preview_hit_navigation = None;
    state.issue_groups = None;
    state.job = restored.job;
    state.job_started = restored.job_started;
    state.frozen_request = restored.frozen_request;
    state.boundary = restored.boundary;
    state.cursors = restored.cursors;
    state.next = restored.next;
    state.items = restored.items;
    state.page_revision = restored.page_revision;
    if let Ok(mut page) = state.menu_shell_page.lock() {
        page.replace(&state.page_revision.to_string(), &state.items, state.job.as_deref());
    }
    state.result_trial = restored.result_trial;
    state.result_has_issues = restored.result_has_issues;
    state.preview_basis = restored.preview_basis;
    state.cross_page_preview = restored.cross_page_preview;
    state.selected_context = None;
    state.selection = restored.selection;
    state.annotations.set_targets(None, Vec::new());
    state.query = restored.query;
    state.total = restored.total;
    if !transition.keep_draft {
        state.scope = restored.scope;
        state.result_scope = restored.result_scope;
        state.scope_needs_write = restored.scope_needs_write;
        state.live_form = restored.live_form;
        state.dynamic_locations = restored.dynamic_locations;
        state.conditions = restored.conditions;
        state.conditions_valid = restored.conditions_valid;
    }
    if let Some((id,t)) = state.job.as_deref().zip(state.job_started.as_deref()) {
        state.sessions.observe(id,t,None);
    }
    super::activate_opened_job(state,transition.observed,weak);
    state.comparison = None;
    state.navigation.publish(state,weak);
    state.index.invalidate_query(weak);
    state.render_dynamic_locations(weak);
    Ok(())
}
