#![cfg_attr(searchtool_production_desktop, windows_subsystem = "windows")]
//! SearchTool desktop entry point and UI bindings.
use serde_json::{json, Value};
use slint::{winit_030::WinitWindowAccessor, ComponentHandle, Model, ModelRc, SharedString, VecModel};
use std::{cell::{Cell,RefCell},io::Write,path::{Path, PathBuf},rc::Rc, sync::{mpsc,Arc,Mutex,atomic::{AtomicBool,Ordering}}, thread,time::{Instant,SystemTime,UNIX_EPOCH}};
#[path="../../owned_client.rs"]
mod owned_client;
mod system_font;
mod desktop_shell;
mod workflow_dialogs;
mod package_entry;
mod launch_request;
mod explorer_entry;
mod window_launch;
mod preview_entry;

#[path = "export/result_save_copy.rs"]
mod result_save_copy;
#[path = "export/result_export.rs"]
mod result_export;
#[path = "export/result_export_dialog.rs"]
mod result_export_dialog;
#[path = "export/export_hint_popup.rs"]
mod export_hint_popup;
#[path = "export/report_transfer.rs"]
mod report_transfer;
#[path = "export/result_report.rs"]
mod result_report;
#[path = "export/report_source.rs"]
mod report_source;
#[path = "export/report_keywords.rs"]
mod report_keywords;
#[path = "export/report_layout.rs"]
mod report_layout;
#[path = "export/result_copies.rs"]
mod result_copies;
#[path = "export/zip_stream.rs"]
mod zip_stream;
#[path = "export/copy_layout.rs"]
mod copy_layout;

#[path = "index/index_workspace.rs"]
mod index_workspace;
#[path = "index/input_index.rs"]
mod input_index;
#[path = "index/index_manager.rs"]
mod index_manager;

#[path = "locations/file_list_selection.rs"]
mod file_list_selection;
#[path = "locations/file_list_session.rs"]
mod file_list_session;
#[path = "locations/file_list_journal.rs"]
mod file_list_journal;
#[path = "locations/file_list_editor.rs"]
mod file_list_editor;
#[path = "locations/common_exclusions.rs"]
mod common_exclusions;
#[path = "locations/location_preview.rs"]
mod location_preview;
#[path = "locations/dynamic_locations.rs"]
mod dynamic_locations;
#[path = "locations/segmented_locations.rs"]
mod segmented_locations;
#[path = "locations/mixed_locations.rs"]
mod mixed_locations;
#[path = "locations/location_lists.rs"]
mod location_lists;
#[path = "locations/recent_inputs.rs"]
mod recent_inputs;
#[path = "locations/temporary_sources.rs"]
mod temporary_sources;
#[path = "locations/folder_picker.rs"]
mod folder_picker;
#[path = "locations/folder_editor.rs"]
mod folder_editor;
#[path = "locations/exclusion_picker.rs"]
mod exclusion_picker;
#[path = "locations/public_filters.rs"]
mod public_filters;

#[path = "preview/preview_basis.rs"]
mod preview_basis;
#[path = "preview/preview_find.rs"]
mod preview_find;
#[path = "preview/preview_text_layout.rs"]
mod preview_text_layout;
#[path = "preview/preview_text_menu.rs"]
mod preview_text_menu;
#[path = "preview/preview_visual.rs"]
mod preview_visual;
#[path = "preview/detached_visual.rs"]
mod detached_visual;
#[path = "preview/detached_text.rs"]
mod detached_text;
#[path = "preview/detached_transfer.rs"]
mod detached_transfer;
#[path = "preview/detached_task.rs"]
mod detached_task;
#[path = "preview/document_cache.rs"]
mod document_cache;
#[path = "preview/match_context.rs"]
mod match_context;
#[path = "preview/preview_appearance.rs"]
mod preview_appearance;
#[path = "preview/selected_context.rs"]
mod selected_context;

#[path = "results/result_page.rs"]
mod result_page;
#[path = "results/result_folder_suggestions.rs"]
mod result_folder_suggestions;
#[path = "results/result_source_path.rs"]
mod result_source_path;
#[path = "results/result_shell.rs"]
mod result_shell;
#[path = "results/result_open_with.rs"]
mod result_open_with;
#[path = "results/result_thumbnails.rs"]
mod result_thumbnails;
#[path = "results/result_recheck.rs"]
mod result_recheck;
#[path = "results/result_selection.rs"]
mod result_selection;
#[path = "results/result_query.rs"]
mod result_query;
#[path = "results/result_density.rs"]
mod result_density;
#[path = "results/result_text_paste.rs"]
mod result_text_paste;
#[path = "results/result_scope.rs"]
mod result_scope;
#[path = "results/archive_open.rs"]
mod archive_open;
#[path = "results/result_clipboard.rs"]
mod result_clipboard;
#[path = "results/result_drag.rs"]
mod result_drag;
#[path = "results/virtual_files.rs"]
mod virtual_files;
#[path = "results/virtual_stream.rs"]
mod virtual_stream;
#[path = "results/result_table.rs"]
mod result_table;
#[path = "results/issue_groups.rs"]
mod issue_groups;
#[path = "results/result_annotations.rs"]
mod result_annotations;

#[path = "rules/rule_workspace.rs"]
mod rule_workspace;
#[path = "rules/rule_context.rs"]
mod rule_context;
#[path = "rules/rule_source.rs"]
mod rule_source;
#[path = "rules/rule_wordlist_editor.rs"]
mod rule_wordlist_editor;
#[path = "rules/wordlist_legacy_picker.rs"]
mod wordlist_legacy_picker;
#[path = "rules/wordlist_export_dialog.rs"]
mod wordlist_export_dialog;
#[path = "rules/current_rules.rs"]
mod current_rules;
#[path = "rules/rule_organization.rs"]
mod rule_organization;
#[path = "rules/rule_batch.rs"]
mod rule_batch;
#[path = "rules/rule_packages.rs"]
mod rule_packages;
#[path = "rules/rule_example_manifest.rs"]
mod rule_example_manifest;
#[path = "rules/rule_example_suite.rs"]
mod rule_example_suite;
#[path = "rules/rule_example_window.rs"]
mod rule_example_window;

#[path = "search/search_scope.rs"]
mod search_scope;
#[path = "search/scan_conditions.rs"]
mod scan_conditions;
#[path = "search/scan_execution.rs"]
mod scan_execution;
#[path = "search/scan_resources.rs"]
mod scan_resources;
#[path = "search/advanced_conditions.rs"]
mod advanced_conditions;
#[path = "search/file_attribute_input.rs"]
mod file_attribute_input;
#[path = "search/file_dates.rs"]
mod file_dates;
#[path = "search/date_picker.rs"]
mod date_picker;
#[path = "search/date_editor.rs"]
mod date_editor;
#[path = "search/file_types.rs"]
mod file_types;
#[path = "search/scan_rules.rs"]
mod scan_rules;
#[path = "search/condition_settings.rs"]
mod condition_settings;
#[path = "search/search_favorites.rs"]
mod search_favorites;

#[path = "settings/editor_settings.rs"]
mod editor_settings;
#[path = "settings/external_editor_dialog.rs"]
mod external_editor_dialog;
#[path = "settings/external_editor.rs"]
mod external_editor;
#[path = "settings/desktop_preferences.rs"]
mod desktop_preferences;
#[path = "settings/settings.rs"]
mod settings;
#[path = "settings/wake_shortcut.rs"]
mod wake_shortcut;
#[path = "settings/startup_registration.rs"]
mod startup_registration;
#[path = "settings/explorer_registration.rs"]
mod explorer_registration;
#[path = "settings/mcp_access.rs"]
mod mcp_access;

#[path = "tasks/job_control.rs"]
mod job_control;
#[path = "tasks/opened_controls.rs"]
mod opened_controls;
#[path = "tasks/tray_jobs.rs"]
mod tray_jobs;
#[path = "tasks/history_tasks.rs"]
mod history_tasks;
#[path = "tasks/task_conditions.rs"]
mod task_conditions;
#[path = "tasks/task_edits.rs"]
mod task_edits;
#[path = "tasks/task_navigation.rs"]
mod task_navigation;
#[path = "tasks/session_history.rs"]
mod session_history;
#[path = "tasks/blank_sessions.rs"]
mod blank_sessions;
#[path = "tasks/activity_snapshot.rs"]
mod activity_snapshot;
#[path = "tasks/activity_recovery.rs"]
mod activity_recovery;
#[path = "tasks/pending_start.rs"]
mod pending_start;
#[path = "tasks/history_search.rs"]
mod history_search;
#[path = "tasks/history_caption.rs"]
mod history_caption;
#[path = "tasks/history_comparison.rs"]
mod history_comparison;

#[path = "workspace/data_location.rs"]
mod data_location;
#[path = "workspace/startup_recovery.rs"]
mod startup_recovery;
#[path = "workspace/profile_copy.rs"]
mod profile_copy;
#[path = "workspace/production_upgrade.rs"]
mod production_upgrade;
#[path = "workspace/portable_workspace.rs"]
mod portable_workspace;
#[path = "workspace/workspace_reader.rs"]
mod workspace_reader;
#[path = "workspace/workspace_upload.rs"]
mod workspace_upload;

use rule_workspace::temporary_name;
use search_scope::{Scope,Policy,Confirmed};
use job_control::{Active,Control};
use result_page::{Page,Item,PAGE_SIZE};
use owned_client::{Peer,Result,require,field};
use chrono::Datelike;
slint::include_modules!();

// Shared by Enter, the menu and double-click. Dropping a rejected or stale
// command must also release the window for the next open request.
struct ResultOpening(Arc<AtomicBool>);
impl ResultOpening {
    fn begin(pending: &Arc<AtomicBool>) -> Option<Self> {
        if pending.swap(true, Ordering::AcqRel) { return None; }
        Some(Self(pending.clone()))
    }
}
impl Drop for ResultOpening {
    fn drop(&mut self) { self.0.store(false, Ordering::Release); }
}

struct AutoRefreshRequest {
    id: String,
    sequence: u64,
    pending: Arc<AtomicBool>,
}
impl Drop for AutoRefreshRequest {
    fn drop(&mut self) { self.pending.store(false, Ordering::Release); }
}

enum Command { ReadTray(tray_jobs::Read), TrayControl(tray_jobs::Job), SelectionSearch(Box<preview_text_menu::Selection>), UseHistory(String,String,SearchInput,task_navigation::Position), ResolveStart(String,bool,SearchInput,task_navigation::Position), ConditionPicker(blank_sessions::FileAction), Blank(blank_sessions::Action), SessionCheckpoint(i32,String), PortableSave(portable_workspace::save::Action), Favorites(search_favorites::Action), Start(SearchInput,Option<(String,String)>), StartSaved(SearchInput), StartTrial(SearchInput,Box<rule_workspace::Form>), StartJoint(SearchInput,bool,i32), StartReplay, RefreshTaskHint(SearchInput,String,String), OpenJoint, JointChoice(String,bool), Rules(rule_workspace::Action), History(i32,String), SearchHistory(String,i32), OpenedControl(String,String,String,i32), DiscardEdit(String,String,bool), RemoveOpened(String,String), Open(task_navigation::Open,SearchInput,task_navigation::Position), Preview(String,String,bool,Arc<AtomicBool>), ExplainTrial(String,String), SelectPreviewBasis(i32,String,String),
    ReadResultSnippet { revision:String, target:result_density::Target, cancel:Arc<AtomicBool>, reply:mpsc::Sender<std::result::Result<result_density::Snippet,result_density::ReadFailure>> },
    ReadAnnotationColumns { revision:String, cancel:Arc<AtomicBool>, reply:mpsc::Sender<std::result::Result<Vec<(String,result_annotations::ColumnCells)>,String>> },
    PickComparison(String, String, Arc<AtomicBool>), ResetComparison, ReadComparison(history_comparison::Action, Arc<AtomicBool>), CloseComparison,
    SelectComparisonRow(usize, Arc<AtomicBool>), ReadComparisonPreview(usize, history_comparison::PreviewAction, Arc<AtomicBool>),
    StageOpenWith { id: String, revision: String, cancel: Option<Arc<AtomicBool>>, reply: mpsc::Sender<std::result::Result<archive_open::Staged, String>> },
    SaveResultCopy(result_save_copy::Work),
    ResultThumbnails(result_thumbnails::Work),
    Next(String), Previous(String), Exit(Box<SearchInput>), ExitStatus(Option<i64>), ExitReturn, Control(Control,String,String), Starting(Box<Command>,task_navigation::Position,Option<String>), Index(index_workspace::Action, Option<Box<SearchInput>>), ApplyScope(String,bool), StageDroppedScope(Vec<PathBuf>,String,bool,i32), RecentInputs { kind: recent_inputs::Kind, clear: bool }, SelectData(String), CopyData(String),
    ReturnCurrentFind(String,String),
    PreviewFind { origin:Option<Box<detached_text::TaskText>>, id: String, revision: String, generation: i32, resume: Option<preview_find::Session>, text: String, backward: bool, match_case: bool, cancel: Arc<AtomicBool> },
    NavigatePreviewHit { alternative: Option<(selected_context::Anchor,String,String)>, id: String, revision: String, scope: i32, backward: bool, cancel: Arc<AtomicBool> },
    VisualPreview { id: String, revision: String, page: i32, cancel: Arc<AtomicBool> },
    DetachedVisual(detached_visual::Work),
    DetachedText(detached_text::Work),
    ContinuePreviewText(detached_text::MainWork),
    ReturnDetachedText(detached_text::ReturnWork),
    InputIndex(input_index::Work),
    ParseCache(document_cache::Work),
    BuildIndex(index_manager::Draft),
    Snapshot(index_workspace::snapshot::Action, slint::Weak<IndexManagerWindow>),
    CheckFolderCondition(folder_editor::Check),
    NameCondition(temporary_name::Action),
    ReadBodySource(temporary_sources::Read),
    SaveTemporaryRule(BodyInput),
    AppendScanLocations { draft: String, paths: Vec<String> }, PreviewScanLocations(SearchInput),
    DynamicLocations(dynamic_locations::Action),
    SegmentedLocations(segmented_locations::Action),
    MixedLocations(mixed_locations::Action),
    LocationLists(location_lists::Action),
    RecoverRulePackage(String,String),
    RecoverFileList(String,String,bool),
    SelectForRuleMenu(rule_workspace::Action, Box<rule_context::Request>),
    RuleExamples(Box<rule_example_window::Job>),
    ReferenceImport(Box<rule_workspace::text_import::reference::Job>),
    TextImport(Box<rule_workspace::text_import::Job>),
    FileLists(Box<file_list_editor::Job>), FilterRuleList(String,Option<String>), OpenOrganization, FilterOrganization(String,i32,i32), SelectOrganization(String), ApplyOrganization(String,String,String,bool), MarkOrganization(String,bool), SetOrganizationEnabled(bool), RuleBatch(String,Vec<String>,bool),
    ReviewHistory(String,String), OpenConditionFile(String), SaveConditionFile(String,String), ReviewCurrentForm(SearchInput), OpenTaskConditions(String),
    UseConditionForm(SearchInput), RestorePreviousForm, Workspace(portable_workspace::Action), PublicFilters(public_filters::Action),
    CommonExclusions(common_exclusions::Action, slint::Weak<SettingsWindow>),
    RulePackage(rule_packages::Action), ReadRulePackage(rule_packages::Action, Arc<AtomicBool>), ReturnFromRulePackage, Mcp(mcp_access::Action),
    RecoverConditions(scan_conditions::Draft), OpenResultView(String), OpenResultFilters(String), OpenScanSummary(String), OpenIssueGroups(String), SelectIssueGroup(u8,String,bool), ApplyResultView(result_query::Draft,bool,String), ApplyResultRange(result_query::RangeInput,ResultFilterEdit), SwitchResultView(i32,ResultFilterEdit), SortResultColumn(i32, String, Option<String>), RefreshPage(String), AutoRefreshActive(AutoRefreshRequest),
    CaptureResultScope(result_scope::Kind, String), ClearResultScope,
    DragResults { press: result_drag::Press, anchor: String, cancel: Arc<AtomicBool> },
    CopyResult { action: result_clipboard::Action, all: bool, revision: String, anchor: String, cancel: Arc<AtomicBool>, gesture: i32 },
    SelectedFileGroup(String, bool),
    SelectedContext { id: String, revision: String, action: SelectedContextAction, cancel: Arc<AtomicBool> },
    Annotate(result_annotations::Action,String,Arc<AtomicBool>), OpenExport(String,bool),
    SelectResultGesture { revision: String, id: String, gesture: result_selection::Gesture, request: i32 },
    OpenSelectedResults { revision: String, ids: Vec<String>, gesture: i32, only: Option<String>, opening: ResultOpening },
    RevealResults { revision: String, ids: Vec<String>, gesture: i32, activity: Arc<()> },
    ChangeResultFolders { edit: ResultFilterEdit, action: ResultFolderAction },
    AddResultTextFilter(i32,i32,String,ResultFilterEdit), RemoveResultTextFilter(usize,ResultFilterEdit), SetResultRuleFilter(String,bool,ResultFilterEdit), ApplyResultRuleShortcut(String,String,ResultFilterEdit), SetResultMarkFilter(i32,bool,ResultFilterEdit), RemoveResultRangeTag(i32,ResultFilterEdit), AddResultTypes(String,ResultFilterEdit), RemoveResultType(String,ResultFilterEdit), AddResultFolder(String,ResultFilterEdit), ApplyResultQuick(String,String,Arc<AtomicBool>), ClearResultFilters(String),
    SelectResultContext { revision: String, id: String, request: i32, preview: Option<Arc<AtomicBool>> }, ClearSelection(String),
    ExportResults{revision:String,scope:i32,standard:bool,format:result_export::Format,target:result_export::Target,copy_options:Option<copy_layout::Options>,report:Option<report_layout::Layout>,report_captured_at:Option<chrono::DateTime<chrono::Utc>>,include_annotations:bool,complete_counts:bool,cancel:Arc<AtomicBool>} }
enum ResultFolderAction { Add { anchor: String, ids: Vec<String> }, Remove(String) }

struct ResultFilterEdit {
    revision:String,
    quick:Option<String>,
}
impl ResultFilterEdit {
    fn capture(ui:&SearchWindow,revision:slint::SharedString)->Self{
        Self{revision:revision.into(),quick:ui.get_result_quick_dirty().then(||ui.get_result_quick_text().into())}
    }
    fn apply(self,query:result_query::Query)->Result<result_query::Query>{
        match self.quick {
            Some(text)=>query.with_quick_text(text),
            None=>Ok(query),
        }
    }
}

struct State {
    opened_controls: opened_controls::Registry,
    navigation: task_navigation::Journal,
    known_sequence: u64,
    task_view_pinned: bool,
    job:Option<String>, boundary:Option<u64>, cursors:Vec<Option<String>>, next:Option<String>, items:Vec<Item>,
    job_started: Option<String>,
    page_revision:u64, result_trial: bool, result_has_issues: bool,
    refresh_after_selection: bool,
    failed_auto_boundary: Option<u64>,
    auto_revision_floor: Option<u64>,
    preview_basis: Option<preview_basis::Basis>,
    cross_page_preview: Option<String>,
    frozen_request: Option<Value>,
    has_content_attribution: bool,
    selected_context: Option<(String, selected_context::Page)>,
    preview_hit_navigation: Option<(String, String, i32, selected_context::Navigation)>,
    rules:rule_workspace::Book,
    active:Option<Active>,
    background_jobs:Vec<Active>,
    recoverable:Option<Active>,
    index:index_workspace::Workspace,
    scope:Option<Scope>,
    result_scope: Option<result_scope::Snapshot>,
    scope_needs_write: bool,
    dynamic_locations: dynamic_locations::Draft,
    location_cancel: Arc<AtomicBool>,
    conditions:scan_conditions::Conditions,
    conditions_valid:bool,
    previous_form: Option<PreviousForm>,
    task_edits: task_edits::TaskEdits,
    task_form_baseline: Option<task_edits::Prepared>,
    live_form: Option<history_tasks::LiveForm>,
    joint:Option<rule_workspace::Joint>,
    file_lists:file_list_editor::Workspace,
    organization:Option<rule_organization::Catalog>,
    rule_packages:rule_packages::Workspace,
    history:history_tasks::History,
    comparison_anchor: Option<history_comparison::Task>,
    comparison: Option<history_comparison::Comparison>,
    comparison_faulted: bool,
    snippet_faulted: bool,
    pending_start:pending_start::Pending,
    recovery:activity_recovery::Recovery,
    blanks:blank_sessions::Book,
    sessions:session_history::History,
    portable_save:portable_workspace::save::Book,
    workspace:portable_workspace::Workspace,
    public_filters:public_filters::Catalog,
    common_exclusions:common_exclusions::Stored,
    review:Option<history_tasks::Review>,
    selection:result_selection::Selection,
    menu_shell_page: Arc<Mutex<result_shell::MenuPage>>,
    annotations:result_annotations::Editor,
    query:result_query::Query,
    issue_groups:Option<issue_groups::Snapshot>,
    total:Option<u64>,
    unfiltered_total:Option<u64>,
    mcp:mcp_access::Workspace,
}

enum SelectedContextAction {
    Load(Option<bool>),
    Jump { index: usize, saved: bool },
}

enum PreviewOrigin {
    Result,
    RestoredSelection,
    SelectedFile,
    SelectedContext,
}

enum SelectedContextOutcome {
    Page(selected_context::Page),
    Jump(selected_context::Jump),
}
impl State {
    fn new()->Self{Self{opened_controls:Default::default(),navigation:Default::default(),known_sequence:0,task_view_pinned:false,job:None,boundary:None,cursors:vec![None],next:None,items:vec![],job_started:None,page_revision:0,result_trial:false,result_has_issues:false,refresh_after_selection:false,failed_auto_boundary:None,auto_revision_floor:None,preview_basis:None,cross_page_preview:None,frozen_request:None,has_content_attribution:false,selected_context:None,preview_hit_navigation:None,rules:rule_workspace::Book::default(),active:None,background_jobs:vec![],recoverable:None,index:index_workspace::Workspace::default(),scope:None,result_scope:None,scope_needs_write:false,dynamic_locations:dynamic_locations::Draft::default(),location_cancel:Arc::new(AtomicBool::new(false)),conditions:scan_conditions::Conditions::default(),conditions_valid:true,previous_form:None,task_edits:task_edits::TaskEdits::default(),task_form_baseline:None,live_form:None,joint:None,file_lists:Default::default(),organization:None,rule_packages:rule_packages::Workspace::default(),history:history_tasks::History::default(),comparison_anchor:None,comparison:None,comparison_faulted:false,snippet_faulted:false,pending_start:Default::default(),recovery:Default::default(),blanks:Default::default(),sessions:Default::default(),portable_save:Default::default(),workspace:portable_workspace::Workspace::default(),public_filters:public_filters::Catalog::default(),common_exclusions:Ok(Vec::new()),review:None,selection:result_selection::Selection::default(),menu_shell_page:Arc::default(),annotations:result_annotations::Editor::default(),query:result_query::Query::default(),issue_groups:None,total:None,unfiltered_total:None,mcp:mcp_access::Workspace::default()}}
    fn may_read_dynamic_locations(&self) -> bool {
        self.dynamic_locations.enabled() || (self.previous_form.is_none() && self.public_filters.has_dynamic())
    }
    fn render_dynamic_locations(&self, weak: &slint::Weak<SearchWindow>) {
        self.dynamic_locations.render(weak, self.previous_form.is_none() && self.public_filters.has_dynamic());
    }
    fn select(&mut self,id:String,trial:bool,has_issues:bool){if self.job.as_deref()!=Some(id.as_str()){self.task_form_baseline=None;self.known_sequence=0;}self.task_view_pinned=false;self.job=Some(id);self.job_started=None;self.result_trial=trial;self.result_has_issues=has_issues;self.refresh_after_selection=false;self.failed_auto_boundary=None;self.auto_revision_floor=None;self.boundary=None;self.cursors=vec![None];self.next=None;self.items.clear();self.preview_basis=None;self.cross_page_preview=None;self.frozen_request=None;self.has_content_attribution=false;self.selected_context=None;self.selection.clear();self.annotations.set_targets(None,Vec::new());self.query=result_query::Query::initial(trial);self.issue_groups=None;self.total=None;self.unfiltered_total=None;self.page_revision+=1;
        if let Ok(mut page) = self.menu_shell_page.lock() { *page = result_shell::MenuPage::default(); }
    }
    fn accepts_page(&self,revision:&str)->bool{self.boundary.is_some()&&revision.parse::<u64>().ok()==Some(self.page_revision)}
    fn export_sequence(&self,revision:&str,job:&Value)->Result<u64>{
        require(self.accepts_page(revision),"结果已变化，请重新选择")?;
        let id=field(job,"id")?;
        let started=field(job,"started")?;
        let last=count(job,"lastSequence")?;
        job_control::Phase::parse(job)?;
        require(self.job.as_deref()==Some(id) && self.job_started.as_deref()==Some(started)
            && self.active.as_ref().is_none_or(|active|active.id==id && active.started==started)
            && job["request"].is_object() && self.frozen_request.as_ref()==Some(&job["request"])
            && self.boundary.is_some_and(|boundary|boundary<=last),
            "无法确认导出任务或已显示的结果范围，请刷新后重试。")?;
        Ok(last)
    }
    fn accepts_sort(&self, revision: &str) -> bool {
        self.accepts_page(revision) || (self.boundary.is_some() && revision.parse::<u64>().ok().is_some_and(|revision|
            self.auto_revision_floor.is_some_and(|floor| floor <= revision && revision < self.page_revision)))
    }
    fn accepts_issue_context(&self, revision: &str) -> bool {
        self.accepts_page(revision) || (revision.is_empty() && self.boundary.is_none() &&
            self.active.as_ref().is_some_and(|active| self.job.as_deref() == Some(active.id.as_str())))
    }
    fn preview_target(&self,revision:&str,id:&str)->Option<&Item>{
        if !self.accepts_page(revision) || self.job.is_none(){return None;}
        if let Some(active)=&self.active {
            if self.job.as_ref()!=Some(&active.id) || self.job_started.as_deref()!=Some(active.started.as_str()){return None;}
        }
        let saved=self.selection.item(id)?;
        if saved.sequence==0 || saved.sequence>self.boundary? {return None;}
        match self.items.iter().find(|row|row.id==id) {
            Some(row) if row.sequence==saved.sequence && row.provider==saved.provider && row.hash==saved.hash=>Some(row),
            None if self.cross_page_preview.as_deref()==Some(id)=>Some(saved),
            _=>None
        }
    }
    fn refresh_candidate(&self,sequence:u64)->bool{
        !self.task_view_pinned && self.comparison.is_none() && self.cursors.len()==1 &&
            !self.query.has_marks() && self.boundary.is_none_or(|boundary|boundary<sequence) &&
            self.failed_auto_boundary!=Some(sequence)
    }
    fn take_deferred_refresh(&mut self)->bool{
        if self.selection.count()!=0{return false;}
        std::mem::take(&mut self.refresh_after_selection) && self.refresh_candidate(self.known_sequence)
    }
    fn can_auto_refresh(&self, id: &str, sequence: u64) -> bool {
        sequence > 0 && self.active.as_ref().is_some_and(|active| active.id == id && active.sequence() == sequence) &&
            self.job.as_deref() == Some(id) && self.selection.count() == 0 && self.refresh_candidate(sequence)
    }
}
struct NameInput { text: String, full_path: bool, advanced: Option<Value> }
impl NameInput {
    fn from_ui(ui: &SearchWindow) -> Self {
        Self { text: ui.get_name_input().to_string(), full_path: ui.get_name_scope_input() == 1,
            advanced: temporary_name::from_ui(ui) }
    }
    fn from_draft(draft: &scan_conditions::Draft) -> Self {
        Self { text: draft.name.clone(), full_path: draft.full_path, advanced: draft.name_condition.clone() }
    }
    fn render(self, ui: &SearchWindow) {
        ui.set_name_input(self.text.into());
        ui.set_name_scope_input(i32::from(self.full_path));
        temporary_name::render_main(ui, self.advanced.as_ref());
    }
}

#[derive(Clone, PartialEq, serde::Serialize, serde::Deserialize)]
struct BodyInput {
    enabled: bool,
    all: bool,
    whole: bool,
    match_case: bool,
    pending: String,
    terms: Vec<String>,
    near: bool,
    near_words: [String; 2],
    gap: String,
    separate: bool,
    requirements: bool,
    source: Option<temporary_sources::Source>,
    scope: scan_conditions::BodyScope,
}
impl BodyInput {
    fn from_ui(ui: &SearchWindow) -> Self {
        Self {
            enabled: ui.get_scan_content_enabled(),
            all: ui.get_scan_word_relation() == 1,
            whole: ui.get_body_whole(), match_case: ui.get_match_case(),
            pending: ui.get_query().into(), terms: ui.get_scan_word_terms().iter().map(Into::into).collect(),
            near: ui.get_scan_word_relation() == 2,
            near_words: [ui.get_body_near_first().into(), ui.get_body_near_second().into()],
            gap: ui.get_body_near_gap().into(), separate: ui.get_body_near_separate(),
            requirements: ui.get_body_requirements(),
            source: temporary_sources::from_ui(ui),
            scope: advanced_conditions::read_body_scope(&ui.global::<AdvancedDraft>()),
        }
    }
    fn restored(conditions: &scan_conditions::Conditions, body: scan_conditions::Body, match_case: bool) -> Self {
        let draft = &conditions.draft;
        let mut input = Self { enabled: draft.content, all: draft.all, whole: draft.whole, match_case, pending: String::new(),
            terms: Vec::new(), near: false, near_words: Default::default(), gap: scan_conditions::DEFAULT_NEAR_GAP.into(),
            separate: false, requirements: false, source: None, scope: conditions.body_scope.clone() };
        match body {
            scan_conditions::Body::Words(terms) => input.terms = terms,
            scan_conditions::Body::Near { words, gap, separate } => {
                input.near = true; input.near_words = words; input.gap = gap; input.separate = separate;
            }
            scan_conditions::Body::Source(source) => input.source = Some(source),
            scan_conditions::Body::Frozen(_) => unreachable!("历史复杂条件使用独立选项"),
        }
        input
    }
    fn body(&self) -> scan_conditions::Body {
        if let Some(source) = &self.source {
            scan_conditions::Body::Source(source.clone())
        } else if self.near {
            scan_conditions::Body::Near { words: self.near_words.clone(), gap: self.gap.clone(), separate: self.separate }
        } else {
            let mut words = self.terms.clone();
            words.extend(scan_conditions::pending_words(&self.pending).map(str::to_owned));
            scan_conditions::Body::Words(words)
        }
    }
    fn check_source(&self, root: &Path, policy: &Policy) -> Result<()> {
        if self.enabled {
            if let Some(source) = &self.source { source.check_file(root, policy)?; }
        }
        Ok(())
    }
    fn render(self, ui: &SearchWindow) {
        ui.set_scan_body_mode(i32::from(self.enabled));
        ui.set_scan_word_relation(if self.near { 2 } else { i32::from(self.all) });
        ui.set_body_whole(self.whole);
        ui.set_match_case(self.match_case);
        ui.set_query(self.pending.into());
        ui.set_scan_word_terms(ModelRc::new(VecModel::from(self.terms.into_iter().map(SharedString::from).collect::<Vec<_>>())));
        let [first, second] = self.near_words;
        ui.set_body_near_first(first.into());
        ui.set_body_near_second(second.into());
        ui.set_body_near_gap(self.gap.into());
        ui.set_body_near_separate(self.separate);
        advanced_conditions::show_body_scope(&ui.global::<AdvancedDraft>(), self.scope);
        ui.set_body_requirements(self.requirements);
        temporary_sources::render_main(ui, self.source.as_ref());
    }
}

#[derive(Clone, PartialEq)]
struct SearchInput {
    body: BodyInput,
    locations: Option<String>,
    advanced: scan_conditions::Draft,
    recursive: bool,
    rules: scan_rules::Selection,
}
#[derive(serde::Serialize, serde::Deserialize)]
#[serde(deny_unknown_fields)]
struct SearchInputSnapshot {
    body: BodyInput,
    locations: Option<String>,
    advanced: scan_conditions::Draft,
    attribute_text: Option<scan_conditions::AttributeText>,
    recursive: bool,
    rules: scan_rules::SelectionSnapshot,
}
impl SearchInput {
    fn from_ui(ui: &SearchWindow) -> Self {
        Self {
            body: BodyInput::from_ui(ui),
            locations: Some(ui.get_scope_input().into()),
            advanced: scan_draft(ui),
            recursive: ui.get_scope_recursive(),
            rules: scan_rules::Selection::from_ui(ui),
        }
    }
    fn locations(&self) -> &str { self.locations.as_deref().unwrap_or_default() }
    fn snapshot(&self) -> SearchInputSnapshot {
        SearchInputSnapshot { body: self.body.clone(), locations: self.locations.clone(), advanced: self.advanced.clone(),
            attribute_text: self.advanced.attribute_text.clone(), recursive: self.recursive, rules: self.rules.snapshot() }
    }
    fn edit_snapshot(&self) -> Result<SearchInputSnapshot> {
        let mut snapshot=self.snapshot();
        self.rules.freeze_edit(&mut snapshot.rules)?;
        Ok(snapshot)
    }
    fn from_snapshot(snapshot: SearchInputSnapshot) -> Result<Self> {
        let mut advanced = snapshot.advanced;
        advanced.attribute_text = snapshot.attribute_text;
        Ok(Self { body: snapshot.body, locations: snapshot.locations, advanced, recursive: snapshot.recursive,
            rules: scan_rules::Selection::from_snapshot(snapshot.rules)? })
    }
    fn conditions(&self, temporary_body: bool) -> Result<scan_conditions::Conditions> {
        let mut draft = self.advanced.clone();
        draft.content = temporary_body;
        Ok(scan_conditions::Conditions::parse_form(draft)?.with_body_scope(self.body.scope.clone()))
    }
    fn request(&self, scope: &Confirmed, rules: Vec<Value>) -> Result<Value> {
        if let Some((content, case)) = self.rules.historical_content()? {
            history_tasks::admit_transient_content(&content)?;
            return self.conditions(true)?.with_body_scope(scan_conditions::BodyScope::default()).selected_body(
                scope, rules, &scan_conditions::Body::Frozen(content), case, self.rules.multiple, self.rules.relation,
            );
        }
        self.conditions(self.body.enabled)?.selected_body(
            scope, rules, &self.body.body(), self.body.match_case, self.rules.multiple, self.rules.relation,
        )
    }
    fn render(self, ui: &SearchWindow) {
        let temporary = self.body.enabled;
        advanced_conditions::show_fields(&ui.global::<AdvancedDraft>(), &self.advanced);
        ui.set_scope_recursive(self.recursive);
        self.body.render(ui);
        NameInput::from_draft(&self.advanced).render(ui);
        self.rules.render(ui, temporary);
    }
}

fn read_search_rules(
    selection: &scan_rules::Selection, peer: &mut Peer, data: &Path, weak: &slint::Weak<SearchWindow>,
) -> Result<Vec<Value>> {
    selection.resolved(|revision| {
        let (token, rules) = rule_workspace::snapshot(peer.call("ruleSnapshot", json!({}))?)?;
        if token != revision {
            scan_rules::publish(&token, &rules, data, weak)?;
            return Err("规则集已变化，列表已刷新，请确认后重试".into());
        }
        Ok(rules)
    })
}

fn refresh_search_rules(peer: &mut Peer, data: &Path, weak: &slint::Weak<SearchWindow>) -> Result<()> {
    let (revision, rules) = rule_workspace::snapshot(peer.call("ruleSnapshot", json!({}))?)?;
    scan_rules::publish(&revision, &rules, data, weak)
}

// SavedScanConditions.Prepare allows an empty template. Never use this
// relaxed branch to authorize a start, replay, preview or index operation.
fn read_template_location(state:&State,root:&Path,policy:&Policy,input:&SearchInput,peer:&mut Peer)->Result<Confirmed>{
    if state.live_form.is_some() || !input.locations().trim().is_empty(){
        return Ok(read_scan_location(state,root,policy,input,peer)?.1);
    }
    let mut scope=match (&input.locations,&state.scope){
        (None,Some(saved))=>saved.confirmed(root,policy)?,
        _=>Confirmed{roots:Vec::new(),recursive:input.recursive,excluded:policy.excluded()?},
    };
    scope.add_exclusions(search_scope::read_exclusions(peer,root,policy,&input.advanced.excluded_locations)?)?;
    Ok(scope)
}

fn read_scan_location(state: &State, root: &Path, policy: &Policy, input: &SearchInput, peer: &mut Peer) -> Result<(Option<Scope>, Confirmed)> {
    resolve_scan_location(state, root, policy, input, |command, payload| peer.call(command, payload))
}

fn resolve_scan_location(state: &State, root: &Path, policy: &Policy, input: &SearchInput,
    mut call: impl FnMut(&str, Value) -> Result<Value>,
) -> Result<(Option<Scope>, Confirmed)> {
    if let Some(form) = &state.live_form {
        return Ok((None, form.scope.clone()));
    }
    let recursive = input.recursive;
    let paths = input.locations();
    let (scope, mut confirmed) = if paths.trim().is_empty() && state.may_read_dynamic_locations() {
        (None, Confirmed { roots: vec![], recursive, excluded: policy.excluded()? })
    } else {
        let scope = search_scope::resolve_scan_draft(root, paths, recursive, policy, &mut call)?;
        let confirmed = scope.confirmed(root, policy)?;
        (Some(scope), confirmed)
    };
    confirmed.add_exclusions(search_scope::resolve_exclusions(root, policy, &input.advanced.excluded_locations, call)?)?;
    Ok((scope, confirmed))
}

fn show_scan_location_error(weak: &slint::Weak<SearchWindow>, error: impl std::fmt::Display) {
    let message = format!("请检查查找位置：{error}");
    post(weak, move |ui| {
        ui.set_status(message.clone().into());
        ui.set_scope_input_error(message.into());
        if ui.get_section() == 0 { ui.invoke_focus_scan_location(); }
    });
}
struct PreviousForm {
    scope: Option<Scope>, dynamic_locations: dynamic_locations::Draft, conditions: scan_conditions::Conditions,
    result_scope: Option<result_scope::Snapshot>, live: Option<history_tasks::LiveForm>, valid: bool, input: SearchInput,
}
#[derive(serde::Serialize)]
struct TaskFormRef<'a> {
    scope: &'a Option<Scope>,
    scope_needs_write: bool,
    dynamic_locations: &'a dynamic_locations::Draft,
    conditions: &'a scan_conditions::Conditions,
    result_scope: &'a Option<result_scope::Snapshot>,
    live: &'a Option<history_tasks::LiveForm>,
    valid: bool,
    input: SearchInputSnapshot,
}
#[derive(serde::Deserialize)]
#[serde(deny_unknown_fields)]
struct SavedTaskForm {
    scope: Option<Scope>,
    scope_needs_write: bool,
    dynamic_locations: dynamic_locations::Draft,
    conditions: scan_conditions::Conditions,
    result_scope: Option<result_scope::Snapshot>,
    live: Option<history_tasks::LiveForm>,
    valid: bool,
    input: SearchInputSnapshot,
}
struct PreparedTaskForm {
    scope: Option<Scope>,
    scope_needs_write: bool,
    dynamic_locations: dynamic_locations::Draft,
    conditions: scan_conditions::Conditions,
    result_scope: Option<result_scope::Snapshot>,
    live: Option<history_tasks::LiveForm>,
    valid: bool,
    input: SearchInput,
}
#[derive(serde::Serialize)]
struct TaskComparisonRef<'a> {
    dynamic_locations: &'a dynamic_locations::Draft,
    result_scope: Option<Value>,
    live: &'a Option<history_tasks::LiveForm>,
    public_filters: Value,
    input: SearchInputSnapshot,
}
fn comparison_input(input: &SearchInput, result_scope: bool) -> Result<SearchInputSnapshot> {
    let mut normalized = input.clone();
    if result_scope {
        normalized.advanced.archives = false; normalized.advanced.mail = false; normalized.advanced.expand_tar = false;
    }
    normalized.advanced = normalized.conditions(normalized.body.enabled)?.draft;
    normalized.advanced.attribute_text = None;
    if normalized.advanced.date_mode != 5 { normalized.advanced.recent_days.clear(); }
    normalized.body.requirements = false;
    if !normalized.body.enabled {
        normalized.body.all = false; normalized.body.whole = false; normalized.body.match_case = false;
        normalized.body.pending.clear(); normalized.body.terms.clear(); normalized.body.near = false;
        normalized.body.near_words = Default::default(); normalized.body.gap = scan_conditions::DEFAULT_NEAR_GAP.into();
        normalized.body.separate = false; normalized.body.source = None; normalized.body.scope = Default::default();
        normalized.advanced.all = false; normalized.advanced.whole = false;
    } else if normalized.body.source.is_some() {
        normalized.body.pending.clear(); normalized.body.terms.clear();
        normalized.body.near = false; normalized.body.near_words = Default::default();
        normalized.body.gap = scan_conditions::DEFAULT_NEAR_GAP.into(); normalized.body.separate = false;
        if normalized.body.source.as_ref().is_some_and(|source| source.is_hash()) {
            normalized.body.scope = Default::default(); normalized.body.all = false; normalized.body.whole = false;
            normalized.body.match_case = false; normalized.advanced.all = false; normalized.advanced.whole = false;
        }
    } else if normalized.body.near {
        normalized.body.pending.clear(); normalized.body.terms.clear();
    } else {
        normalized.body.near_words = Default::default(); normalized.body.gap = scan_conditions::DEFAULT_NEAR_GAP.into();
        normalized.body.separate = false;
    }
    if !normalized.body.scope.limit_lines {
        normalized.body.scope.first = "1".into(); normalized.body.scope.last.clear();
    }
    if result_scope { normalized.locations = None; normalized.recursive = false; }
    let mut snapshot=normalized.snapshot();
    snapshot.rules.for_hint(normalized.body.enabled);
    Ok(snapshot)
}
fn compare_task_form(id: &str, started: &str, dynamic: &dynamic_locations::Draft,
    result_scope: &Option<result_scope::Snapshot>, live: &Option<history_tasks::LiveForm>,
    public: &public_filters::Catalog, include_public_static: bool, input: &SearchInput,
) -> Result<task_edits::Prepared> {
    let result_reference = result_scope.as_ref().map(|scope| {
        let mut reference = scope.reference("scope-signature");
        require(reference.is_object(), "结果范围无效")?;
        reference["id"] = json!("scope-signature");
        Ok::<_, Box<dyn std::error::Error>>(reference)
    }).transpose()?;
    let form = TaskComparisonRef { dynamic_locations: dynamic, result_scope: result_reference, live,
        public_filters: public.comparison_signature(include_public_static, result_scope.is_some()),
        input: comparison_input(input, result_scope.is_some())? };
    task_edits::TaskEdits::preview_with(id, started, |writer| serde_json::to_writer(writer, &form).map_err(|error| error.to_string()))
        .map_err(Into::into)
}
fn current_task_comparison(state: &State, input: &SearchInput) -> Result<task_edits::Prepared> {
    let id = state.job.as_deref().ok_or("当前没有可比较的任务")?;
    let started = state.job_started.as_deref().ok_or("当前任务身份尚未确认")?;
    compare_task_form(id, started, &state.dynamic_locations, &state.result_scope, &state.live_form, &state.public_filters, true, input)
}
fn preview_task_edit(state: &State, input: &SearchInput) -> Result<task_edits::Prepared> {
    let id = state.job.as_deref().ok_or("当前没有可暂存的任务")?;
    let started = state.job_started.as_deref().ok_or("当前任务身份尚未确认")?;
    capture_edit(state,input,id,started)
}
fn capture_edit(state:&State,input:&SearchInput,id:&str,started:&str)->Result<task_edits::Prepared>{
    require(state.previous_form.is_none() && state.conditions_valid, "当前表单尚不能安全暂存，请先完成条件编辑")?;
    input.conditions(input.body.enabled)?;
    let form = TaskFormRef { scope: &state.scope, scope_needs_write: state.scope_needs_write,
        dynamic_locations: &state.dynamic_locations, conditions: &state.conditions, result_scope: &state.result_scope,
        live: &state.live_form, valid: state.conditions_valid, input: input.edit_snapshot()? };
    task_edits::TaskEdits::preview_with(id, started, |writer| serde_json::to_writer(writer, &form).map_err(|error| error.to_string()))
        .map_err(Into::into)
}
fn task_form_changed(state: &State, input: &SearchInput) -> bool {
    let Some(baseline) = &state.task_form_baseline else { return false };
    if !state.conditions_valid { return true; }
    current_task_comparison(state, input).map_or(true, |current| current != *baseline)
}
#[cfg(test)]
fn prepare_task_edit(state: &State, input: &SearchInput) -> Result<task_edits::Prepared> {
    let prepared = preview_task_edit(state, input)?;
    state.task_edits.check(&prepared)?;
    Ok(prepared)
}
fn baseline_task_form(id: &str, started: &str, prepared: &PreparedTaskForm, public: &public_filters::Catalog) -> Result<task_edits::Prepared> {
    compare_task_form(id, started, &prepared.dynamic_locations, &prepared.result_scope, &prepared.live, public, false, &prepared.input)
}
fn read_task_edit(state: &State, id: &str, started: &str) -> Result<Option<SavedTaskForm>> {
    state.task_edits.get(id, started).map_err(|error| -> Box<dyn std::error::Error> { error.into() })?
        .map(serde_json::from_value).transpose().map_err(Into::into)
}
fn prepare_saved_task_form(saved: SavedTaskForm) -> Result<PreparedTaskForm> {
    let SavedTaskForm { scope, scope_needs_write, dynamic_locations, conditions, result_scope, live, valid, input } = saved;
    require(valid, "暂存条件不能安全恢复")?;
    let input = SearchInput::from_snapshot(input)?;
    input.conditions(input.body.enabled)?;
    Ok(PreparedTaskForm { scope, scope_needs_write, dynamic_locations, conditions, result_scope, live, valid, input })
}
fn prepare_historical_task_form(review: &history_tasks::Review, root: &Path, policy: &Policy) -> Result<PreparedTaskForm> {
    let form = review.prepare_history_display()?;
    let scope = if form.roots.is_empty() { None } else {
        Scope::from_input_for(root, &form.roots, form.recursive, policy).ok()
    };
    let result_scope = form.result_scope.map(result_scope::Snapshot::Sealed);
    if let Some(scope) = &result_scope { scope.label()?; }
    let input = SearchInput { body: BodyInput::restored(&form.conditions, form.body, form.match_case),
        locations: Some(form.roots), advanced: advanced_conditions::rendered_draft(form.conditions.draft.clone()),
        recursive: form.recursive, rules: form.rules };
    Ok(PreparedTaskForm { scope, scope_needs_write: false, dynamic_locations: dynamic_locations::Draft::default(),
        conditions: form.conditions, result_scope, live: None, valid: true, input })
}
fn prepare_task_departure(s: &State, input: &SearchInput)
    -> Result<(Option<task_edits::Prepared>, Option<task_edits::Prepared>)> {
    require(s.previous_form.is_none(), "请先完成或返回当前条件表单")?;
    let blank=blank_sessions::Book::prepare_leave(s,input)?;
    let source = if s.job.is_some() {
        let unchanged = s.task_form_baseline.as_ref().is_some_and(|baseline|
            current_task_comparison(s, input).is_ok_and(|current| current == *baseline));
        if unchanged { None } else {
            let candidate = preview_task_edit(s, input)?;
            s.task_edits.check(&candidate)?;
            Some(candidate)
        }
    } else { None };
    Ok((blank,source))
}

fn prepare_task_arrival(s: &State, id: &str, started: &str, review: &history_tasks::Review,
    source: Option<&task_edits::Prepared>, root: &Path, policy: &Policy)
    -> Result<(task_edits::Prepared, PreparedTaskForm, bool)> {
    let base = prepare_historical_task_form(review, root, policy)?;
    let baseline = baseline_task_form(id, started, &base, &s.public_filters)?;
    let saved = if s.job.as_deref() == Some(id) {
        source.map(|value| value.read(id, started)).transpose()
            .map_err(|error| -> Box<dyn std::error::Error> { error.into() })?
            .map(serde_json::from_value).transpose()?
    } else { read_task_edit(s, id, started)? };
    let edited = saved.is_some();
    let target = saved.map(prepare_saved_task_form).transpose()?.unwrap_or(base);
    Ok((baseline,target,edited))
}

fn activate_opened_job(s: &mut State, observed: Active, weak: &slint::Weak<SearchWindow>) {
    s.focus_job();
    let phase=observed.phase;
    if phase.terminal(){
        s.active=None;
        s.recoverable=Control::Recover.allowed(observed.phase).then_some(observed);
    }else {s.active=Some(observed);s.recoverable=None;}
    s.publish_controls(weak);
}

fn install_saved_task_form(state: &mut State, prepared: PreparedTaskForm) -> SearchInput {
    let PreparedTaskForm { scope, scope_needs_write, dynamic_locations, conditions, result_scope, live, valid, input } = prepared;
    state.scope = scope;
    state.scope_needs_write = scope_needs_write;
    state.dynamic_locations = dynamic_locations;
    state.conditions = conditions;
    state.result_scope = result_scope;
    state.live_form = live;
    state.conditions_valid = valid;
    input
}
fn restore_task_edit(state: &mut State, saved: SavedTaskForm) -> Result<SearchInput> {
    require(state.previous_form.is_none(), "暂存条件不能安全恢复")?;
    let prepared = prepare_saved_task_form(saved)?;
    Ok(install_saved_task_form(state, prepared))
}
#[cfg(test)]
#[test]
fn historical_complex_content_reopens_and_reconstructs_the_same_request() {
    let content = json!({"type":"All","words":[],"children":[{"type":"Words","words":["alpha"]}]});
    let request = json!({"roots":[r"Z:\missing\input"],"excludedRoots":[],"includeSubfolders":true,
        "selectedRules":[],"content":content,"contentMatchCase":true});
    let status = json!({"id":"history","started":"2026-12-12T01:00:00Z","request":request});
    let review = history_tasks::Review::history("history", "2026-12-12T01:00:00Z", status).unwrap();
    let prepared = prepare_historical_task_form(&review, Path::new(r"Z:\missing"), &Policy::Qa).unwrap();
    assert_eq!(prepared.input.locations(), r"Z:\missing\input");
    let rules = prepared.input.rules.resolved(|_| panic!("冻结条件不读取规则库")).unwrap();
    let scope = Confirmed { roots: vec![PathBuf::from(r"Z:\missing\input")], recursive: true, excluded: vec![] };
    let restored = prepared.input.request(&scope, rules).unwrap();
    assert_eq!(restored["content"], content);
    assert_eq!(restored["contentMatchCase"], true);
}
#[cfg(test)]
#[test]
fn historical_form_baseline_distinguishes_pending_edits() {
    let request = json!({"roots":[r"Z:\missing\input"],"excludedRoots":[],"includeSubfolders":true,
        "selectedRules":[],"content":{"type":"Words","words":["alpha"]},"contentMatchCase":true});
    let status = json!({"id":"history","started":"2026-12-12T01:00:00Z","request":request});
    let review = history_tasks::Review::history("history", "2026-12-12T01:00:00Z", status).unwrap();
    let prepared = prepare_historical_task_form(&review, Path::new(r"Z:\missing"), &Policy::Qa).unwrap();
    let mut state = State::new();
    let baseline = baseline_task_form("history", "2026-12-12T01:00:00Z", &prepared, &state.public_filters).unwrap();
    state.job = Some("history".into());
    state.job_started = Some("2026-12-12T01:00:00Z".into());
    let mut input = install_saved_task_form(&mut state, prepared);
    assert!(current_task_comparison(&state, &input).unwrap() == baseline);
    state.task_form_baseline = Some(baseline);
    assert!(!task_form_changed(&state, &input));
    input.body.requirements = true;
    assert!(!task_form_changed(&state, &input));
    assert!(prepare_task_departure(&state,&input).unwrap().1.is_none());
    input.advanced.name = "pending edit".into();
    assert!(task_form_changed(&state, &input));
    let (_,pending) = prepare_task_departure(&state,&input).unwrap();
    let started = "2026-12-12T01:00:00Z";
    let restore = |s: &State, edit: Option<&task_edits::Prepared>| {
        prepare_task_arrival(s,"history",started,&review,edit,Path::new(r"Z:\missing"),&Policy::Qa).unwrap()
    };
    let (_,same,edited) = restore(&state,pending.as_ref());
    assert!(edited && same.input.advanced.name == "pending edit");
    assert!(read_task_edit(&state,"history",started).unwrap().is_none());
    state.task_edits.commit(pending.unwrap()).unwrap();
    state.job = Some("other".into());
    let (baseline,back,edited) = restore(&state,None);
    assert!(!detached_task::target_matches_baseline("history",started,&back,&state,&baseline));
    assert!(edited && back.input.advanced.name == "pending edit");
    state.job = Some("history".into());
    state.task_edits.remove("history");
    let (baseline,clean,edited) = restore(&state,None);
    assert!(!edited && detached_task::target_matches_baseline("history",started,&clean,&state,&baseline));
    input.advanced.name.clear();
    input.advanced.attribute_text.as_mut().unwrap().minimum = "invalid".into();
    assert!(task_form_changed(&state, &input));
    input.advanced.attribute_text.as_mut().unwrap().minimum.clear();
    let mut reference = json!({"id":"one","sourceJobId":"source","boundary":3,"kind":"Selected","count":1,"fingerprint":"A".repeat(64)});
    state.result_scope = Some(result_scope::Snapshot::Sealed(reference.clone()));
    let scope_baseline = current_task_comparison(&state, &input).unwrap();
    reference["id"] = json!("two");
    state.result_scope = Some(result_scope::Snapshot::Sealed(reference));
    assert!(current_task_comparison(&state, &input).unwrap() == scope_baseline);
    input.advanced.archives = true; input.advanced.mail = true; input.advanced.expand_tar = true;
    assert!(current_task_comparison(&state, &input).unwrap() == scope_baseline);
}
#[cfg(test)]
#[test]
fn task_input_snapshot_preserves_raw_fields_and_pending_text() {
    let mut advanced = scan_conditions::Draft::default();
    advanced.name = "未提交名称".into();
    advanced.attribute_text = Some(scan_conditions::AttributeText {
        minimum: "1.25".into(), maximum: "".into(), after: "2026-12-12".into(), before: "".into(),
    });
    let input = SearchInput {
        body: BodyInput { enabled: true, all: false, whole: false, match_case: false, pending: "未提交词".into(),
            terms: vec!["已添加词".into()], near: false, near_words: Default::default(), gap: "8".into(),
            separate: false, requirements: false, source: None, scope: scan_conditions::BodyScope::default() },
        locations: Some("C:\\qa\\folder".into()), advanced, recursive: true, rules: scan_rules::Selection::default(),
    };
    let bytes = serde_json::to_vec(&input.snapshot()).unwrap();
    let snapshot: SearchInputSnapshot = serde_json::from_slice(&bytes).unwrap();
    let restored = SearchInput::from_snapshot(snapshot).unwrap();
    assert!(restored == input);
    let mut state = State::new();
    state.job = Some("task-1".into());
    state.job_started = Some("2026-12-12T01:00:00Z".into());
    state.scope_needs_write = true;
    state.scope = Some(Scope::default());
    state.dynamic_locations = serde_json::from_value(json!({
        "sources":["C:\\qa\\list.txt"], "enabled":true, "mode":1,
        "segmented":{"enabled":true,"anchor":"C:\\qa","segments":[{"text":"reports","mode":"Literal","matchCase":false}]},
        "mixed":{"enabled":false,"expression":"+C:\\qa"}
    })).unwrap();
    let dynamic = state.dynamic_locations.definition();
    let scope_reference = json!({"id":"scope-1","sourceJobId":"task-1","boundary":7,"kind":"Selected","count":1,"fingerprint":"a".repeat(64)});
    state.result_scope = Some(result_scope::Snapshot::Sealed(scope_reference.clone()));
    let prepared = prepare_task_edit(&state, &input).unwrap();
    state.task_edits.commit(prepared).unwrap();
    assert!(read_task_edit(&state, "task-1", "2026-12-12T02:00:00Z").is_err());
    let saved = read_task_edit(&state, "task-1", "2026-12-12T01:00:00Z").unwrap().unwrap();
    state.scope_needs_write = false;
    state.scope = None;
    state.dynamic_locations = dynamic_locations::Draft::default();
    state.result_scope = None;
    state.conditions_valid = false;
    let mut invalid = read_task_edit(&state, "task-1", "2026-12-12T01:00:00Z").unwrap().unwrap();
    invalid.valid = false;
    assert!(restore_task_edit(&mut state, invalid).is_err());
    assert!(state.scope.is_none() && !state.conditions_valid && state.result_scope.is_none());
    assert!(restore_task_edit(&mut state, saved).unwrap() == input);
    assert!(state.scope_needs_write);
    assert!(state.scope.is_some() && state.conditions_valid);
    assert_eq!(state.dynamic_locations.definition(), dynamic);
    assert_eq!(state.result_scope.as_ref().unwrap().reference("unused"), scope_reference);
}
#[cfg(test)]
#[test]
fn stale_page_revision_cannot_target_refreshed_result(){
    let mut s=State::new();s.select("one".into(),false,false);s.boundary=Some(12);s.page_revision+=1;
    let token=s.page_revision.to_string();assert!(s.accepts_page(&token));
    s.select("one".into(),false,false);assert!(!s.accepts_page(&token));
    s.boundary=Some(20);s.page_revision+=1;assert!(!s.accepts_page(&token));
    let token=s.page_revision.to_string();assert!(s.accepts_page(&token));
    s.select("another".into(),false,false);assert!(!s.accepts_page(&token));
}
#[cfg(test)]
#[test]
fn sort_accepts_only_revisions_superseded_by_automatic_refresh() {
    let mut s=State::new();s.select("one".into(),false,false);s.boundary=Some(12);
    let original=s.page_revision;s.auto_revision_floor=Some(original);s.page_revision+=2;
    assert!(s.accepts_sort(&original.to_string()));
    assert!(s.accepts_sort(&s.page_revision.to_string()));
    assert!(!s.accepts_sort(&original.saturating_sub(1).to_string()));
    s.auto_revision_floor=None;
    assert!(!s.accepts_sort(&original.to_string()));
    s.select("another".into(),false,false);s.boundary=Some(20);
    assert!(!s.accepts_sort(&original.to_string()));
}
fn post(weak:&slint::Weak<SearchWindow>,f:impl FnOnce(SearchWindow)+Send+'static){
    let weak=weak.clone();let _=slint::invoke_from_event_loop(move||{if let Some(ui)=weak.upgrade(){f(ui);}});
}
fn status(weak:&slint::Weak<SearchWindow>,message:String){post(weak,move|u|u.set_status(message.into()));}

fn show_exit_return(weak: &slint::Weak<SearchWindow>, reason: owned_client::ExitReturn) {
    post(weak, move |ui| {
        ui.set_ready(false);
        ui.set_exit_preparing(false);
        ui.set_exit_retry_attempt("".into());
        ui.set_exit_status_changed(false);
        ui.set_exit_return_message(reason.message().into());
        ui.set_exit_pending(true);
    });
}

const DEFERRED_SESSION_STATUS: &str = "已请求暂缓 Windows 关机或注销；如未继续，请完成退出后重新操作。";
const SESSION_EXIT_NOT_READY: &str = "软件尚未准备好，请稍后再退出。";

fn show_session_end_notice(ui: &SearchWindow) {
    if ui.get_session_end_deferred() && !ui.get_session_end_notified() {
        ui.set_session_end_notified(true);
        desktop_shell::session_end_notice(ui);
    }
}

fn clear_session_end(ui: &SearchWindow) {
    ui.set_session_end_deferred(false);
    ui.set_session_end_notified(false);
}

fn finish_deferred_session_notice(ui: &SearchWindow) {
    if !ui.get_session_end_deferred() || ui.get_session_end_notified() {
        clear_session_end(ui);
        return;
    }
    let window = ui.as_weak();
    // Let the owner repaint after closing its native exit confirmation.
    desktop_shell::after_main_redraw(ui, move || {
        let Some(ui) = window.upgrade() else { return; };
        if ui.get_exit_preparing() || ui.get_exit_pending() || ui.get_owned_dialog_open() { return; }
        show_session_end_notice(&ui);
        clear_session_end(&ui);
    });
}

fn handle_session_end(ui: &SearchWindow, tray: Option<&desktop_shell::Tray>) {
    if ui.get_owned_dialog_open() { return; }
    let exiting = ui.get_exit_preparing() || ui.get_exit_pending();
    desktop_shell::show_session_window(ui, tray, !exiting);
    if exiting {
        return;
    }
    if !ui.get_ready() {
        ui.set_status(SESSION_EXIT_NOT_READY.into());
        clear_session_end(ui);
        return;
    }
    ui.set_status(DEFERRED_SESSION_STATUS.into());
    let window = ui.as_weak();
    desktop_shell::after_main_redraw(ui, move || {
        let Some(ui) = window.upgrade() else { return; };
        if ui.get_exit_preparing() || ui.get_exit_pending() {
            return;
        }
        show_session_end_notice(&ui);
        if !ui.get_ready() {
            ui.set_status(SESSION_EXIT_NOT_READY.into());
        } else if ui.get_busy() {
            ui.set_status("操作状态已变化，请完成当前操作后再退出。".into());
        } else {
            ui.invoke_exit();
        }
        if !ui.get_exit_preparing() && !ui.get_exit_pending() {
            clear_session_end(&ui);
        }
    });
}

const SCAN_EXIT_NOTICE: &str = "扫描操作正在处理，请完成或取消后再退出。";
const SOURCE_EXIT_NOTICE: &str = "请先完成或取消当前选择；如果文件仍在读取，请稍候再退出。";

// Track commands in flight, not the presence of an active background scan or
// an unresolved journal entry. Those have separate confirmation/recovery flows.
fn command_exit_notice(command: &Command) -> Option<&'static str> {
    match command {
        Command::Starting(..) | Command::ResolveStart(..) | Command::Control(..) |
        Command::OpenedControl(..) | Command::TrayControl(..) => Some(SCAN_EXIT_NOTICE),
        Command::ReadBodySource(_) | Command::FileLists(_) | Command::ReferenceImport(_) |
        Command::TextImport(_) | Command::ReadRulePackage(..) |
        Command::ConditionPicker(blank_sessions::FileAction::Prepare(..) |
            blank_sessions::FileAction::Choose(..) | blank_sessions::FileAction::Import(_)) => Some(SOURCE_EXIT_NOTICE),
        _ => None,
    }
}

fn operation_blocks_exit(ui: &SearchWindow) -> bool {
    let notice = ui.get_exit_operation_notice();
    if ui.get_start_preparing() || notice == SCAN_EXIT_NOTICE {
        ui.set_status(SCAN_EXIT_NOTICE.into());
        return true;
    }
    if file_actions_block_exit(ui) { return true; }
    if ui.get_body_source_open() || notice == SOURCE_EXIT_NOTICE {
        if notice == SOURCE_EXIT_NOTICE { ui.invoke_cancel_source_read(); }
        ui.set_status(SOURCE_EXIT_NOTICE.into());
        return true;
    }
    false
}

fn file_actions_block_exit(ui: &SearchWindow) -> bool {
    if ui.get_result_file_copy_running() || ui.get_file_action_active() ||
        ui.invoke_editor_action_active() || ui.invoke_result_shell_active() {
        ui.set_status("正在处理文件，请完成后再退出。".into());
        return true;
    }
    if ui.get_export_running() {
        let message = match (ui.get_result_export_clipboard(), ui.get_result_export_cancelling()) {
            (true, true) => "正在取消复制，请稍候再退出。",
            (true, false) => "正在复制，请完成或取消后再退出。",
            (false, true) => "正在取消导出，请稍候再退出。",
            (false, false) => "正在导出，请完成或取消后再退出。",
        };
        ui.set_status(message.into());
        return true;
    }
    false
}

fn exit_still_available(weak: &slint::Weak<SearchWindow>) -> bool {
    let (send, answer) = mpsc::sync_channel(1);
    post(weak, move |ui| {
        let ready = ui.get_exit_preparing() && !ui.get_exit_pending() &&
            !ui.get_owned_dialog_open() && !ui.get_export_running();
        if !ready { ui.set_status("操作状态已变化，请完成当前操作后再退出。".into()); }
        let _ = send.send(ready && !operation_blocks_exit(&ui));
    });
    answer.recv_timeout(std::time::Duration::from_secs(30)).unwrap_or(false)
}

fn confirm_exit(weak: &slint::Weak<SearchWindow>, prompt: desktop_shell::ExitPrompt) -> bool {
    let (respond, answer) = mpsc::sync_channel(1);
    post(weak, move |ui| {
        let window = ui.as_weak();
        let open = move || {
            let Some(ui) = window.upgrade() else { return; };
            let retry = matches!(prompt, desktop_shell::ExitPrompt::Retry);
            let decision = desktop_shell::confirm_exit(&ui, prompt).map_err(|_| ());
            if retry && decision == Ok(true) {
                ui.set_exit_retry_attempt("".into());
            }
            let _ = respond.send(decision);
        };
        if ui.get_exit_preparing() {
            desktop_shell::after_main_redraw(&ui, open);
        } else {
            open();
        }
    });
    match answer.recv() {
        Ok(Ok(accepted)) => accepted,
        _ => {
            status(weak, "无法显示退出确认，请稍后再退出。".into());
            false
        }
    }
}
fn scope_error(weak:&slint::Weak<SearchWindow>,message:String){
    post(weak,move|u|{u.set_scope_valid(false);u.set_scope_status(message.clone().into());u.set_status(message.into());});
}
fn confirmed_scope(scope:Option<&Scope>,root:&Path,policy:&Policy,weak:&slint::Weak<SearchWindow>)->Option<Confirmed>{
    let result=scope.ok_or_else(||"请先确认查找位置".into()).and_then(|s|s.confirmed(root,policy));
    match result{Ok(v)=>Some(v),Err(e)=>{scope_error(weak,format!("查找位置不可用：{e}"));None}}
}
fn job_state(text:&str)->&str{match text{
    "Completed"=>"已完成","CompletedWithIssues"=>"已完成（有未完全检查的内容）","Queued"=>"等待","Running"=>"正在查找",
    "Pausing"=>"正在暂停","Paused"=>"已暂停","Stopping"=>"正在停止","Stopped"=>"已停止","Failed"=>"失败","RecoveryNeeded"=>"需要恢复",_=>text}}
fn count(v:&Value,key:&str)->Result<u64>{v[key].as_u64().ok_or_else(||format!("Invalid count {key}").into())}
fn grouped_count(value: u64) -> String {
    let digits = value.to_string();
    let mut result = String::with_capacity(digits.len() + digits.len() / 3);
    for (index, character) in digits.chars().enumerate() {
        if index > 0 && (digits.len() - index) % 3 == 0 { result.push(','); }
        result.push(character);
    }
    result
}

fn format_scan_summary(job: &Value) -> Result<(String, String, String, bool, String)> {
    let state = field(job, "status")?;
    let processed = count(job, "processed")?;
    let matches = count(job, "matches")?;
    let undetermined = count(job, "undetermined")?;
    let issues = count(job, "issues")?;
    let trial = job["request"]["isRuleTrial"] == true;
    let hint = if state == "Stopped" { "这里只显示停止前已记录的结果。" }
        else if matches!(state, "Failed" | "RecoveryNeeded") { "扫描尚未完成，可以查看已记录的结果。" }
        else if matches == 0 && undetermined > 0 { "可在「待确认」中查看尚无法判断的项目。" }
        else if state == "CompletedWithIssues" && matches == 0 { "尚无已确认的匹配，本次检查遇到问题。" }
        else if state == "Completed" && matches == 0 && trial && processed > 0 { "本次试用没有找到匹配，可在「试用文件」中查看已记录的项目。" }
        else if state == "Completed" && matches == 0 { "没有找到符合条件的项目。" }
        else if matches > 0 || (trial && processed > 0) { "选择一条结果查看匹配和文件内容。" } else { "" };
    let mut progress = if state == "CompletedWithIssues" && issues > 0 { job_state("Completed") } else { job_state(state) }.to_owned();
    let mut details = Vec::new();
    let started = job["started"].as_str().and_then(|value| chrono::DateTime::parse_from_rfc3339(value).ok()).filter(|value| value.year() > 1);
    let finished = job["finished"].as_str().and_then(|value| chrono::DateTime::parse_from_rfc3339(value).ok());
    let terminal = matches!(state, "Stopped" | "Completed" | "CompletedWithIssues" | "Failed");
    let active = matches!(state, "Queued" | "Running" | "Pausing" | "Paused" | "Stopping");
    if let Some(started) = started { details.push(format!("创建时间：{}", started.with_timezone(&chrono::Local).format("%Y-%m-%d %H:%M:%S"))); }
    if terminal { if let Some(finished) = finished { details.push(format!("结束时间：{}", finished.with_timezone(&chrono::Local).format("%Y-%m-%d %H:%M:%S"))); } }
    if matches!(state, "Running" | "Pausing" | "Paused" | "Stopping") {
        let pass = &job["passProgress"];
        if let (Some(candidates), Some(processed)) = (pass["candidates"].as_u64(), pass["processed"].as_u64()) {
            if processed <= candidates {
                let candidates_text = grouped_count(candidates); let processed_text = grouped_count(processed);
                let complete = pass["discoveryCompleted"] == true;
                match job["request"]["processingStrategy"].as_str().unwrap_or("MultiPhase") {
                    "Deferred" if complete => progress.push_str(&format!(" · 本次已检查 {processed_text}/{candidates_text}")),
                    "Deferred" if state == "Running" => progress = format!("正在列出 · {candidates_text} 项"),
                    "Deferred" => progress.push_str(&format!(" · 已列出 {candidates_text} 项")),
                    "MultiPhase" | "Immediate" => progress.push_str(&format!(" · 本次已检查 {processed_text}")),
                    _ => {}
                }
                details.push(format!("本次已列出：{candidates_text} 项\n本次已检查：{processed_text} 项\n已列出中尚未完成：{} 项", grouped_count(candidates - processed)));
                if !complete { details.push("项目尚未列完，数量可能继续增加。".to_owned()); }
            }
        }
    }
    let elapsed = started.and_then(|start| if terminal { finished.map(|end| end.signed_duration_since(start)) } else if active { Some(chrono::Utc::now().signed_duration_since(start)) } else { None }).filter(|time| time.num_seconds() >= 0);
    let duration = elapsed.map(|time| { let seconds = time.num_seconds(); format!(" · 历时约 {}:{:02}:{:02}", seconds / 3600, seconds / 60 % 60, seconds % 60) }).unwrap_or_default();
    let counts = format!("已记录 {} · 已找到 {} · 待确认 {}{}{duration}", grouped_count(processed), grouped_count(matches), grouped_count(undetermined), if issues > 0 { format!(" · 有问题 {} 项", grouped_count(issues)) } else { String::new() });
    Ok((progress, counts, hint.to_owned(), issues > 0, details.join("\n")))
}

#[test]
fn scan_summary_reports_verified_pass_and_terminal_facts() {
    let mut job = json!({"status":"Running","started":"2026-01-01T00:00:00Z", "processed":1000,"matches":3,"issues":2,"undetermined":1,
        "request":{"isRuleTrial":false,"processingStrategy":"Deferred"},
        "passProgress":{"candidates":1500,"processed":1000,"discoveryCompleted":false}});
    let (progress, counts, _, issues, details) = format_scan_summary(&job).unwrap();
    assert_eq!(progress, "正在列出 · 1,500 项");
    assert!(counts.contains("已记录 1,000 · 已找到 3 · 待确认 1 · 有问题 2 项"));
    assert!(issues && details.contains("已列出中尚未完成：500 项"));
    job["status"] = json!("Completed");
    job["finished"] = json!("2026-01-01T01:02:03Z");
    let (progress, counts, _, _, details) = format_scan_summary(&job).unwrap();
    assert_eq!(progress, "已完成");
    assert!(counts.contains("历时约 1:02:03"));
    assert!(details.contains("结束时间：") && !details.contains("本次已列出"));
}

#[test]
fn issue_context_accepts_only_the_viewed_active_task_or_current_page() {
    let receipt = json!({"id":"active","started":"2026-01-01T00:00:00Z","commandId":"command","status":"Running",
        "processed":0,"matches":0,"issues":0,"undetermined":0,"lastSequence":0,"request":{"isRuleTrial":false}});
    let mut state = State::new();
    state.select("active".into(), false, false);
    state.active = Some(Active::start(&receipt, "command", Instant::now()).unwrap());
    assert!(state.accepts_issue_context(""));
    state.job = Some("different".into());
    assert!(!state.accepts_issue_context(""));
    state.boundary = Some(2);
    assert!(state.accepts_issue_context(&state.page_revision.to_string()));
    assert!(!state.accepts_issue_context(""));
}
#[test]
fn export_uses_displayed_boundary_while_the_same_task_grows() {
    let mut job=json!({"id":"active","started":"2026-01-01T00:00:00Z","commandId":"command","status":"Running",
        "processed":7,"matches":4,"issues":0,"undetermined":0,"lastSequence":7,"request":{"isRuleTrial":false}});
    let mut state=State::new();
    state.select("active".into(),false,false);
    state.job_started=Some("2026-01-01T00:00:00Z".into());
    state.frozen_request=Some(job["request"].clone());
    state.active=Some(Active::start(&job,"command",Instant::now()).unwrap());
    let revision=state.page_revision.to_string();
    assert!(state.export_sequence(&revision,&job).is_err());
    state.boundary=Some(4);
    for phase in ["Queued","Running","Pausing","Paused","Stopping","Stopped","Completed","CompletedWithIssues","Failed","RecoveryNeeded"] {
        job["status"]=json!(phase);
        assert_eq!(state.export_sequence(&revision,&job).unwrap(),7);
        assert_eq!(state.boundary,Some(4));
        assert_eq!(state.query.request("active",state.boundary,None,10)["boundary"],4);
    }
    assert!(state.export_sequence("stale",&job).is_err());
    for (key,bad) in [("id",json!("other")),("started",json!("later")),("request",json!({"isRuleTrial":true})),
        ("status",json!("unknown")),("lastSequence",json!(3))] {
        let mut changed=job.clone();
        changed[key]=bad;
        assert!(state.export_sequence(&revision,&changed).is_err(),"{key}");
    }
    state.active=None;
    assert_eq!(state.export_sequence(&revision,&job).unwrap(),7);
}
#[test]
fn active_auto_refresh_respects_identity_selection_and_boundary() {
    let receipt = json!({"id":"active","started":"2026-01-01T00:00:00Z","commandId":"command","status":"Running",
        "processed":2,"matches":1,"issues":0,"undetermined":0,"lastSequence":2,"request":{"isRuleTrial":false}});
    let mut state = State::new();
    state.select("active".into(), false, false);
    state.active = Some(Active::start(&receipt, "command", Instant::now()).unwrap());
    assert!(state.can_auto_refresh("active", 2));
    assert!(state.refresh_candidate(0));
    state.query.draft.marks[0]=true;
    assert!(!state.refresh_candidate(2));
    state.query.draft.marks[0]=false;
    state.task_view_pinned=true;
    assert!(!state.refresh_candidate(2));
    assert!(!state.can_auto_refresh("active",2));
    state.task_view_pinned=false;
    assert!(!state.can_auto_refresh("other", 2));
    assert!(!state.can_auto_refresh("active", 1));
    state.boundary = Some(2);
    assert!(!state.can_auto_refresh("active", 2));
    state.boundary = Some(1);
    let item = result_selection::tests::item("one", 1);
    state.selection.set(std::slice::from_ref(&item),Some("one"),true).unwrap();
    assert!(!state.can_auto_refresh("active", 2));
    let revision=state.page_revision.to_string();
    state.items.push(item);
    assert!(state.preview_target(&revision,"one").is_none());
    state.job_started=Some("2026-01-01T00:00:00Z".into());
    assert!(state.preview_target(&revision,"one").is_some());
    state.items.clear();
    assert!(state.preview_target(&revision,"one").is_none());
    state.cross_page_preview=Some("one".into());
    assert!(state.preview_target(&revision,"one").is_some());
    assert!(state.preview_target("old","one").is_none());
    state.known_sequence=2;
    state.refresh_after_selection=true;
    assert!(!state.take_deferred_refresh());
    assert!(state.refresh_after_selection);
    state.selection.clear();
    assert!(state.take_deferred_refresh());
    assert!(!state.take_deferred_refresh());
    state.refresh_after_selection=true;
    state.cursors.push(Some("next".into()));
    assert!(!state.take_deferred_refresh());
    assert!(!state.refresh_after_selection);
    assert!(!state.can_auto_refresh("active", 2));
    state.cursors.pop();
    state.failed_auto_boundary = Some(2);
    assert!(!state.can_auto_refresh("active", 2));
}
#[test]
fn active_auto_refresh_releases_pending_after_queue_rejection_or_completion() {
    let (sender, receiver) = mpsc::sync_channel(1);
    assert!(sender.try_send(Command::RefreshPage("page".into())).is_ok());
    let pending = Arc::new(AtomicBool::new(true));
    let request = || AutoRefreshRequest { id:"job".into(),sequence:1,pending:pending.clone() };
    drop(sender.try_send(Command::AutoRefreshActive(request())));
    assert!(!pending.load(Ordering::Acquire));
    drop(receiver.try_recv());
    pending.store(true, Ordering::Release);
    assert!(sender.try_send(Command::AutoRefreshActive(request())).is_ok());
    assert!(pending.load(Ordering::Acquire));
    drop(receiver.try_recv());
    assert!(!pending.load(Ordering::Acquire));
}
fn new_guid()->Result<String>{
    let id=unsafe{windows::Win32::System::Com::CoCreateGuid()?};
    Ok(format!("{:032x}",id.to_u128()))
}
fn evidence(root:&Path,kind:&str,result:&Value)->Result<()>{
    // Ordinary preview never persists the detailed QA result/preview/rule
    // receipts, which can contain actual user document content.
    if preview_entry::enabled(){return Ok(());}
    static QA_EVIDENCE:std::sync::Mutex<()>=std::sync::Mutex::new(());
    let _line=QA_EVIDENCE.lock().map_err(|_|"QA evidence is unavailable")?;
    let mut f=std::fs::OpenOptions::new().create(true).append(true).open(root.join("desktop-events.jsonl"))?;
    serde_json::to_writer(&mut f,&json!({"kind":kind,"result":result}))?;
    f.write_all(b"\n")?;f.flush()?;Ok(())
}
fn read_page(peer:&mut Peer,s:&mut State,root:&Path,weak:&slint::Weak<SearchWindow>)->Result<()>{
    let query=s.query.clone();let boundary=s.boundary;let cursors=s.cursors.clone();
    read_page_at(peer,s,root,weak,query,boundary,cursors)
}
fn set_hit_directions(ui:&SearchWindow,(previous,next):(bool,bool)) {
    ui.set_preview_has_previous(previous);
    ui.set_preview_has_next(next);
}

fn render_preview_basis(ui: &SearchWindow, basis: Option<preview_basis::Display>) {
    if basis.is_none() {
        detached_visual::TaskBookmark::clear_hidden();
        ui.set_preview_display_path("".into());
        ui.set_preview_find_source(false);
        ui.set_preview_visual_kind(0);
    }
    let basis = basis.unwrap_or_default();
    ui.set_preview_hit_source(basis.navigable);
    set_hit_directions(ui,(true,true));
    ui.set_preview_current_action(basis.current_action.into());
    ui.set_preview_current_enabled(!basis.current_action.is_empty());
    ui.set_preview_current_note(basis.current_note.into());
    ui.set_trial_explanation_open(false);
    ui.set_preview_basis_heading(basis.heading.into());
    ui.set_preview_explain_caption(basis.explain.into());
    ui.set_preview_scope_visible(basis.show_scope);
    ui.set_preview_scope_choices(ModelRc::new(VecModel::from(basis.labels)));
    ui.set_preview_basis_index(0);
    ui.set_preview_basis_lines(ModelRc::new(VecModel::from(basis.lines)));
    ui.invoke_select_preview_text(0, 0);
}

fn render_selected_context(ui: &SearchWindow, id: &str, status: &str, page: Option<&selected_context::Page>) {
    let rows = page.map_or_else(Vec::new, |page| page.excerpts.iter().map(|excerpt| SelectedExcerptRow {
        label: excerpt.label.clone().into(), before: excerpt.before.clone().into(),
        matched: excerpt.matched.clone().into(), after: excerpt.after.clone().into(),
    }).collect());
    ui.set_selected_context_file(id.into());
    ui.set_selected_context_status(status.into());
    ui.set_selected_context_excerpts(ModelRc::new(VecModel::from(rows)));
    ui.set_selected_context_previous(page.is_some_and(|page| page.previous));
    ui.set_selected_context_next(page.is_some_and(|page| page.next));
}
struct PreparedResultPage {
    page: Page,
    cells: Vec<[String; result_table::COLUMN_COUNT]>,
    query: result_query::Query,
    cursors: Vec<Option<String>>,
    found: String,
    undetermined: String,
    unfiltered_total: Option<u64>,
}

fn prepare_result_page(peer: &mut Peer, root: &Path, id: &str, mut query: result_query::Query,
    expected: Option<u64>, cursors: Vec<Option<String>>, superseded:Option<&AtomicBool>) -> Result<PreparedResultPage> {
    let cursor=cursors.last().and_then(|v|v.as_deref());
    let request=query.request(id,expected,cursor,PAGE_SIZE);
    let extensions=request["extensions"].clone();let filter=request["filter"].as_str().unwrap_or("").to_owned();let mark_filter=request.get("annotationFilter").cloned();
    let folders=request.get("folders").cloned();
    let response=match superseded {
        Some(stop)=>peer.read_quick_page(request,stop)?,
        None=>peer.call("page",request)?,
    };
    query.validate_rows(&response)?;
    let mut page=Page::parse(&response,id,expected,cursor,PAGE_SIZE)?;
    let cells = page.desktop_cells(&response)?;
    let receipt=&mut page.receipt;
    receipt["view"]=json!(query.view());receipt["sort"]=json!(query.sort());
    receipt["descending"]=json!(query.draft.descending);receipt["filter"]=json!(filter);
    receipt["extensions"]=extensions;
    if let Some(folders)=folders{receipt["folders"]=folders;}
    query.use_mark_boundary(query.response_mark_boundary(&response)?);
    if let Some(mut filter)=mark_filter{
        filter["boundary"]=json!(query.mark_boundary());receipt["annotationFilter"]=filter;
    }
    require(!superseded.is_some_and(|flag|flag.load(Ordering::Acquire)),"筛选条件已变化。")?;
    evidence(root,"page",receipt)?;
    let found = response["foundTotal"].as_u64().map_or(String::new(), |value| format!(" {value}"));
    let undetermined = response["undeterminedTotal"].as_u64().map_or(String::new(), |value| format!(" {value}"));
    let unfiltered_total = query.unfiltered_total(page.total,&response);
    Ok(PreparedResultPage {page, cells, query, cursors, found, undetermined, unfiltered_total})
}

fn publish_quick_filter(ui:&SearchWindow,revision:&str,applied:&str){
    ui.set_result_applied_quick_text(applied.into());
    if ui.get_result_quick_text().as_str()==applied {
        // A second filter may have committed the draft before the debounce timer fired.
        ui.set_result_quick_pending(false);
        ui.set_result_quick_failed(false);
    } else if ui.get_result_quick_pending() || ui.get_result_quick_too_long() {
        // The user continued typing while the previous page request was running.
        ui.set_result_quick_revision(revision.into());
    } else if !ui.get_result_quick_in_flight() {
        ui.set_result_quick_text(applied.into());
    }
}

fn apply_result_page(s: &mut State, prepared: PreparedResultPage) -> Result<impl FnOnce(SearchWindow) + Send + 'static> {
    let PreparedResultPage {page, cells, query, cursors, found, undetermined, unfiltered_total}=prepared;
    let Page{total,boundary,next,items,..}=page;
    let trial=s.result_trial;
    let has_issues=s.result_has_issues;
    let applied_view = query.draft.view;
    let applied_issue_group = query.draft.issue_group.unwrap_or(0) as i32;
    let quick_text=query.draft.path.clone();
    let has_found_filters=query.has_found_filters();
    let has_display_filters=has_found_filters || query.has_marks();
    let content_attribution=s.has_content_attribution||items.iter().any(|item|item.basis.has_content_attribution());
    let choices=s.frozen_request.as_ref().map(|request|result_query::rule_choices(request,content_attribution)).transpose()?.unwrap_or_default();
    let mut rule_tags=choices.iter().filter(|(id,_)|query.draft.advanced.rule_ids.contains(id)).map(|(id,name)|ResultRuleChoice {
        checked:true,id:id.as_str().into(),name:name.as_str().into()
    }).collect::<Vec<_>>();
    let rule_options=choices.iter().map(|(id,name)|ResultRuleChoice {
        checked:query.draft.advanced.rule_ids.contains(id),id:id.as_str().into(),name:name.as_str().into()
    }).collect::<Vec<_>>();
    let rule_empty=if s.frozen_request.as_ref().is_some_and(|request|!request["content"].is_null()) {"此记录未保存逐规则归属。"} else {"本次没有使用内容规则。"};
    let supports_result_types=s.frozen_request.as_ref().is_some_and(|request|request["target"]!="Folders");
    let mut folder_filters=query.draft.folders.iter().map(|path|SharedString::from(path.as_str())).collect::<Vec<_>>();
    let text_filters=query.draft.advanced.text_filters.iter().map(|filter|SharedString::from(filter.label())).collect::<Vec<_>>();
    let mut type_filters=query.type_filters().iter().map(|value|SharedString::from(value.as_str())).collect::<Vec<_>>();
    let range_tags=query.range_tags().into_iter().map(|(group,label)|ResultRangeTag {group,label:label.into()}).collect::<Vec<_>>();
    // WPF uses StringComparer.Ordinal for tags, independently of query order.
    rule_tags.sort_by(|a,b|a.id.encode_utf16().cmp(b.id.encode_utf16()));
    for labels in [&mut folder_filters,&mut type_filters] {
        labels.sort_by(|a,b|a.encode_utf16().cmp(b.encode_utf16()));
    }
    let applied_sort = query.draft.sort;
    let descending = query.draft.descending;
    let label=query.label(trial);
    s.selection.validate(&items)?;
    s.selection.reset_group();
    let selected_files = s.selection.group(&items).view(s.frozen_request.as_ref());
    let count=s.selection.count() as i32;
    let copy_sources = items.iter().map(|item| ResultCopySource {
        key: item.id.clone().into(), contained: item.basis.is_contained(), directory: item.basis.is_directory(),
        attachment: item.member_copy.as_ref().is_some_and(|row|row["mailAttachment"].is_object()),
        can_copy_file: item.shell.is_some() && !item.basis.excluded_member(),
        can_filter_folder: item.filter_folder.is_some(),
        can_choose_program: item.shell.as_ref().is_some_and(result_shell::Target::can_choose_program),
    }).collect::<Vec<_>>();
    let display=items.iter().zip(cells).map(|(row, mut cells)| {
        let matched = row.basis.matched_rule_choices(&choices);
        if let Some((_, name)) = matched.first() {
            cells[9] = if matched.len() == 1 { name.clone() } else { format!("{name} 等{}项", matched.len()) };
        }
        (row.id.clone(), row.name.clone(), s.selection.contains(&row.id), cells, matched,row.basis.display_path().to_owned(),row.basis.legacy_mail_name(),row.basis.excluded_member())
    }).collect::<Vec<_>>();
    let rule_column_applies = applied_view == 1 && display.iter().any(|(_, _, _, _, rules,..)| !rules.is_empty());
    s.has_content_attribution=content_attribution;s.query=query;s.cursors=cursors;
    s.boundary=Some(boundary);s.total=Some(total);s.unfiltered_total=unfiltered_total;s.next=next;s.items=items;s.preview_basis=None;s.cross_page_preview=None;s.selected_context=None;s.page_revision+=1;
    let revision=s.page_revision.to_string();let more=s.next.is_some();let previous=s.cursors.len()>1;let page=s.cursors.len();
    let count_text = result_scope::formatted_count(total);
    let mut page_text = match unfiltered_total {
        Some(population) => format!("显示 {count_text}／{} 项 · 第 {page} 页", result_scope::formatted_count(population)),
        None => format!("显示 {count_text} 项 · 第 {page} 页"),
    };
    if total == 0 && !previous && applied_view == 1 {
        if unfiltered_total.is_some_and(|population| population > 0) && has_display_filters {
            page_text.push_str(" · 筛选后无结果");
            if !folder_filters.is_empty() { page_text.push_str(" · 可核对文件夹大小写"); }
        } else if unfiltered_total == Some(0) {
            page_text.push_str(" · 当前没有已确认的匹配");
        }
    }
    if let Ok(mut shell_page) = s.menu_shell_page.lock() {
        shell_page.replace(&revision, &s.items, s.job.as_deref());
    }
    let updates = s.known_sequence > boundary;
    let has_mark_filter=s.query.has_marks();
    let marks=s.query.draft.marks;
    Ok(move|u: SearchWindow|{
        let rows = display.into_iter().map(|(id, name, checked, cells, matched_rules,path,legacy_mail,excluded_member)| ResultTableRow {
            excluded_member,
            display_path:path.into(),legacy_mail,
            checked, key: id.into(), name: name.into(),
            snippet: "".into(), snippet_notice: "".into(),
            annotation_note: "".into(), annotation_hint: "".into(),
            cells: ModelRc::new(VecModel::from(cells.map(SharedString::from).to_vec())),
            matched_rules: ModelRc::new(VecModel::from(matched_rules.into_iter().map(|(id, name)| ResultRuleChoice {
                id: id.into(), name: name.into(), checked: false,
            }).collect::<Vec<_>>())),
        }).collect::<Vec<_>>();
        u.set_result_rule_column_applies(rule_column_applies);
        u.set_results(ModelRc::new(VecModel::from(rows)));u.set_selected_count(count);selected_files.render(&u);
        result_selection::publish_page(&u);
        u.set_result_copy_sources(ModelRc::new(VecModel::from(copy_sources)));
        u.set_result_folder_filters(ModelRc::new(VecModel::from(folder_filters)));
        u.set_result_text_filters(ModelRc::new(VecModel::from(text_filters)));
        u.set_result_type_filters(ModelRc::new(VecModel::from(type_filters)));
        u.set_result_type_enabled(supports_result_types);
        u.set_result_range_tags(ModelRc::new(VecModel::from(range_tags)));
        u.set_result_rule_options(ModelRc::new(VecModel::from(rule_options)));
        u.set_result_rule_tags(ModelRc::new(VecModel::from(rule_tags)));
        u.set_result_rule_empty(rule_empty.into());
        u.set_result_has_filters(has_found_filters);
        publish_quick_filter(&u,&revision,&quick_text);
        u.set_page_revision(revision.into());
        u.set_result_scope_all_count(unfiltered_total.map(result_scope::formatted_count).unwrap_or_default().into());
        u.set_result_scope_filtered_count(result_scope::formatted_count(total).into());
        u.set_result_scope_available(boundary > 0);
        u.set_totals(page_text.into());
        u.set_result_trial(trial);render_preview_basis(&u,None);render_selected_context(&u,"","",None);
        u.set_result_view_label(label.into());u.set_result_view_status("".into());
        u.set_result_applied_view(applied_view);u.set_result_has_issues(has_issues);u.set_result_issue_group(applied_issue_group);
        u.set_result_applied_sort(applied_sort);u.set_result_applied_descending(descending);
        u.set_result_trial_count(if trial && applied_view == 0 { format!(" {total}").into() } else { "".into() });
        u.set_result_found_count(found.into());u.set_result_undetermined_count(undetermined.into());
        u.set_result_has_updates(updates);
        u.set_result_has_mark_filter(has_mark_filter);
        u.set_filter_mark_none(marks[0]);u.set_filter_mark_todo(marks[1]);u.set_filter_mark_reviewed(marks[2]);u.set_filter_mark_irrelevant(marks[3]);
        u.set_more(more);u.set_previous(previous);u.set_selected("".into());u.set_preview_text("".into());u.set_issue_record_reason("".into());
        u.set_preview_title("预览".into());u.set_preview_note("选择结果查看原文".into());
    })
}

fn read_page_at(peer:&mut Peer,s:&mut State,root:&Path,weak:&slint::Weak<SearchWindow>,query:result_query::Query,expected:Option<u64>,cursors:Vec<Option<String>>)->Result<()>{
    let id=s.job.as_deref().ok_or("No selected job")?;
    let prepared=prepare_result_page(peer,root,id,query,expected,cursors,None)?;
    commit_result_page(s,weak,prepared,expected,None)
}
fn commit_result_page(s:&mut State,weak:&slint::Weak<SearchWindow>,prepared:PreparedResultPage,
    expected:Option<u64>,superseded:Option<&AtomicBool>)->Result<()>{
    // Keep the displayed page, cursor stack and preview intact for an abandoned draft.
    if superseded.is_some_and(|flag|flag.load(Ordering::Acquire)){return Ok(());}
    post(weak,apply_result_page(s,prepared)?);
    s.auto_revision_floor = None;
    s.refresh_after_selection=false;
    if expected.is_none(){ s.task_view_pinned=false; }
    Ok(())
}
fn read_fresh_result_page(peer:&mut Peer,s:&mut State,root:&Path,weak:&slint::Weak<SearchWindow>,query:result_query::Query)->Result<()>{
    read_page_at(peer,s,root,weak,query.fresh_result(),None,vec![None])
}
fn install_history_page(s: &mut State, id: String, started: String, trial: bool, has_issues: bool,
    request: Value, prepared: Result<PreparedResultPage>, restore: Option<&task_navigation::View>, last:u64) -> Result<impl FnOnce(SearchWindow) + Send + 'static> {
    let prepared = prepared?;
    let attributed = restore.is_some_and(|v|v.attribution) || prepared.page.items.iter().any(|item| item.basis.has_content_attribution());
    result_query::rule_choices(&request, attributed)?;
    s.select(id, trial, has_issues);
    s.known_sequence=last;
    s.task_view_pinned=restore.is_some();
    if let Some(view)=restore {
        s.selection=view.selection.clone();
        s.has_content_attribution=view.attribution;
    }
    s.job_started = Some(started);
    s.frozen_request = Some(request);
    apply_result_page(s, prepared)
}
#[cfg(test)]
#[test]
fn fresh_result_page_keeps_selection_and_rejects_changed_identity(){
    let item=result_selection::tests::item("one",1);
    let mut state=State::new();state.job=Some("job".into());state.boundary=Some(2);
    state.selection.set(std::slice::from_ref(&item),Some("one"),true).unwrap();
    let prepared=|row:Item,boundary|PreparedResultPage {
        page:Page {total:1,boundary,next:None,items:vec![row],display:vec![],receipt:json!({})},
        cells:vec![std::array::from_fn(|_|String::new())],query:result_query::Query::initial(false),
        cursors:vec![None],found:String::new(),undetermined:String::new(),unfiltered_total:Some(1),
    };
    state.cursors.push(Some("second".into()));
    state.task_view_pinned=true;
    state.cross_page_preview=Some("one".into());
    let prior=state.page_revision;
    commit_result_page(&mut state,&slint::Weak::default(),prepared(item.clone(),3),None,Some(&AtomicBool::new(true))).unwrap();
    assert_eq!(state.page_revision,prior);
    assert_eq!(state.boundary,Some(2));
    assert_eq!(state.cursors.last().unwrap().as_deref(),Some("second"));
    assert!(state.task_view_pinned && state.selection.contains("one"));
    assert_eq!(state.cross_page_preview.as_deref(),Some("one"));
    assert!(apply_result_page(&mut state,prepared(item.clone(),3)).is_ok());
    assert!(state.selection.contains("one"));assert_eq!(state.boundary,Some(3));
    let changed=result_selection::tests::item("one",2);
    assert!(apply_result_page(&mut state,prepared(changed,4)).is_err());
    assert!(state.selection.contains("one"));assert_eq!(state.boundary,Some(3));
}
#[cfg(test)]
#[test]
fn history_open_preserves_current_workspace_until_target_is_ready() {
    let item = result_selection::tests::item("old-item", 1);
    let mut state = State::new();
    state.select("old-job".into(), false, false);
    state.job_started = Some("old-start".into());
    state.boundary = Some(2);
    state.selection.set(std::slice::from_ref(&item), Some("old-item"), true).unwrap();
    let revision = state.page_revision;
    let prepared = || PreparedResultPage {
        page: Page { total: 1, boundary: 3, next: None, items: vec![result_selection::tests::item("new-item", 1)], display: vec![], receipt: json!({}) },
        cells: vec![std::array::from_fn(|_| String::new())], query: result_query::Query::initial(false),
        cursors: vec![None], found: String::new(), undetermined: String::new(), unfiltered_total: Some(1),
    };
    assert!(install_history_page(&mut state, "new-job".into(), "new-start".into(), false, false,
        json!({"selectedRules":[]}), Err("page unavailable".into()),None,3).is_err());
    assert!(install_history_page(&mut state, "new-job".into(), "new-start".into(), false, false,
        json!({"selectedRules":null}), Ok(prepared()),None,3).is_err());
    assert_eq!(state.job.as_deref(), Some("old-job"));
    assert_eq!(state.job_started.as_deref(), Some("old-start"));
    assert_eq!(state.boundary, Some(2));
    assert_eq!(state.page_revision, revision);
    assert!(state.selection.contains("old-item"));
    assert!(install_history_page(&mut state, "new-job".into(), "new-start".into(), false, false,
        json!({"selectedRules":[]}), Ok(prepared()),None,3).is_ok());
    assert_eq!(state.job.as_deref(), Some("new-job"));
    assert_eq!(state.boundary, Some(3));
    assert_eq!(state.selection.count(), 0);
}
fn render_selection(s:&mut State,weak:&slint::Weak<SearchWindow>,changed:bool,context_request:Option<i32>){
    let context = context_request.map(|request| (request, s.page_revision.to_string()));
    let ids=s.items.iter().filter(|i|s.selection.contains(&i.id)).map(|i|i.id.clone()).collect::<std::collections::HashSet<_>>();
    let count=s.selection.count() as i32;
    let selected_files = s.selection.group(&s.items).view(s.frozen_request.as_ref());
    let reset_preview = changed && (s.cross_page_preview.take().is_some() || ids.is_empty());
    if reset_preview { s.preview_basis = None; }
    if changed { s.selected_context = None; s.preview_hit_navigation = None; }
    let detached_selection = if changed {
        s.preview_basis.as_ref().and_then(|basis| {
            let binding = detached_visual::Binding::confirmed(s.job.as_deref()?, &basis.item,
                basis.sequence, basis.visual.as_ref()?)?;
            Some((s.page_revision.to_string(), binding, detached_visual::TaskView::capture(s)?))
        })
    } else { None };
    let text_selection = if changed {
        s.preview_basis.as_ref().and_then(|basis| Some((s.page_revision.to_string(), basis.item.clone(),
            detached_task::TaskView::capture(s)?)))
    } else { None };
    post(weak,move|u|{
        if let Some((request, revision)) = context {
            if u.get_result_menu_selection_request() != request || u.get_page_revision().as_str() != revision { return; }
        }
        let rows = u.get_results();
        for (index, mut row) in rows.iter().enumerate() {
            let checked = ids.contains(row.key.as_str());
            if row.checked != checked {
                row.checked = checked;
                rows.set_row_data(index, row);
            }
        }
        u.set_selected_count(count);selected_files.render(&u);
        result_selection::publish_page(&u);
        if changed { render_selected_context(&u,"","",None); }
        if count == 0 { u.set_issue_record_reason("".into()); }
        if reset_preview && u.get_preview_result_request_item().is_empty() && u.get_pending_preview_result().is_empty() {
            render_preview_basis(&u, None);
            u.set_selected("".into());u.set_preview_text("".into());
            u.set_preview_title("预览".into());u.set_preview_note("选择结果查看原文".into());
        }
        if let Some((revision, binding, task)) = detached_selection {
            detached_visual::update_task_view(&u, &revision, &binding, task);
        }
        if let Some((revision, item, task)) = text_selection {
            detached_text::update_task_view(&revision, &item, task);
        }
    });
}
fn arm_preview_restore(ui:&SearchWindow, interrupted:Arc<AtomicBool>) {
    ui.on_interrupt_task_restore(move||interrupted.store(true,Ordering::Release));
}

fn read_visual_page(peer:&mut Peer,s:&mut State,weak:&slint::Weak<SearchWindow>,
    id:String,revision:String,page:i32,cancel:Arc<AtomicBool>,hidden:Option<detached_visual::TaskBookmark>) {
    if cancel.load(Ordering::Acquire) { return; }
    let mut binding = None;
    let result = (|| -> Result<preview_visual::Reply> {
        require(s.preview_target(&revision,&id).is_some(), "结果已刷新，请重新选择文件。")?;
        let job = s.job.as_deref().ok_or("当前没有查找任务。")?;
        let basis = s.preview_basis.as_mut().filter(|basis| basis.item == id)
            .ok_or("当前预览已变化，请重新选择。")?;
        let visual = basis.visual.as_mut().ok_or("当前文件不提供页面预览。")?;
        let reply = visual.read(job, &id, basis.sequence, page, |request| peer.read_visual_preview(request, &cancel))?;
        if matches!(&reply, preview_visual::Reply::Page { .. }) {
            binding = detached_visual::Binding::confirmed(job, &id, basis.sequence, visual);
        }
        Ok(reply)
    })().map_err(|error| error.to_string());
    let changed = if matches!(&result, Ok(preview_visual::Reply::Changed)) && !cancel.load(Ordering::Acquire) {
        s.preview_basis.as_mut().map(|basis| { basis.source_changed(); basis.display() })
    } else { None };
    let saved_view = binding.as_ref().and_then(|_| detached_visual::TaskView::capture(s));
    post(weak, move |ui| {
        if cancel.load(Ordering::Acquire) || ui.get_preview_mode() != (if hidden.is_some(){1}else{3}) ||
            ui.get_selected() != id.as_str() || ui.get_page_revision() != revision.as_str() { return; }
        if hidden.is_some() && (ui.get_section()!=0 || !ui.get_result_preview_enabled() ||
            ui.get_exit_pending() || ui.get_exit_preparing()) { return; }
        ui.set_preview_visual_loading(false);
        match result {
            Ok(preview_visual::Reply::Page { page, total, image, note }) => {
                ui.set_preview_visual_image(slint::Image::from_rgba8(image));
                ui.set_preview_visual_page(page);
                ui.set_preview_visual_total(total);
                ui.set_preview_visual_status(note.into());
                let confirmed=binding.is_some();
                detached_visual::publish(&ui, binding, revision, saved_view);
                if confirmed {
                    if let Some(mark)=hidden { mark.remember_hidden(&ui); }
                }
            }
            Ok(preview_visual::Reply::Changed) => {
                render_preview_basis(&ui, changed);
                ui.set_preview_find_source(false);
                ui.set_preview_text("".into());
                ui.set_preview_visual_image(slint::Image::default());
                ui.set_preview_visual_page(0);
                ui.set_preview_visual_total(0);
                ui.set_preview_visual_status("文件已变化，重新读取可查看当前页面。".into());
                if hidden.is_some() {
                    ui.set_trial_explanation_open(true);
                    ui.set_preview_note("文件已变化，未恢复原页面位置。".into());
                }
                detached_visual::publish(&ui, None, revision, None);
            }
            Ok(preview_visual::Reply::Unavailable(message)) | Err(message) => {
                if hidden.is_some() {ui.set_preview_note(format!("原页面位置无法确认。{message}").into());}
                ui.set_preview_visual_status(message.into());
            }
        }
    });
}

fn show_result_preview(
    peer: &mut Peer, s: &mut State, root: &Path, weak: &slint::Weak<SearchWindow>,
    id: String, revision: String, origin: PreviewOrigin, cancel: Arc<AtomicBool>,
) -> Result<()> {
    let from_selection = !matches!(origin, PreviewOrigin::Result);
    let reveal_text = matches!(origin, PreviewOrigin::SelectedFile);
    if cancel.load(Ordering::Acquire) { return Ok(()); }
    s.preview_basis = None;
    s.preview_hit_navigation = None;
    s.cross_page_preview = None;
    s.selected_context = None;
    post(weak, |u| {render_preview_basis(&u,None);render_selected_context(&u,"","",None);u.set_editor_hit(EditorHit::default());});
    let trial_item=s.result_trial && s.accepts_page(&revision)
        && s.items.iter().any(|item|item.id==id);
    let mut basis = None;
    let mut cross_page = false;
    let mut displayed_path = String::new();
    let mut displayed_name = None;
    let mut text_segment = None;
    let mut restart_preview = false;
    let read = (|| -> Result<(String, String)> {
        require(s.accepts_page(&revision), "结果已刷新，请重新选择")?;
        let visible = s.items.iter().find(|item| item.id == id);
        let item = if matches!(origin,PreviewOrigin::RestoredSelection) {
            require(visible.is_none(),"任务预览目标已变化")?;
            let saved=s.selection.item(&id).ok_or("所选文件已变化，请重新选择")?;
            require(s.boundary.is_some_and(|limit|saved.sequence<=limit),"任务预览范围已变化")?;
            cross_page=true;
            saved
        }else if from_selection {
            require(s.selection.count() >= 2, "所选文件已变化，请重新选择")?;
            let saved = s.selection.group(&s.items).files.into_iter().find(|item| item.id == id)
                .ok_or("所选文件已变化，请重新选择")?;
            cross_page = visible.is_none();
            visible.unwrap_or(saved)
        } else { visible.ok_or("结果已刷新，请重新选择")? };
        let job = s.job.as_ref().ok_or("当前没有可预览的任务")?;
        // Restoring a task bypasses the row click that normally supplies the title.
        displayed_name = Some(item.name.clone());
        displayed_path = item.basis.display_path().to_owned();
        let mut sequence = item.sequence;
        let mut hash = item.hash.clone();
        let mut provider = item.provider.clone();
        let mut recorded = item.basis.clone();
        let loaded = if s.frozen_request.is_some() { None } else {
            peer.call("status",json!({"jobId":job})).ok().filter(|value| value["id"] == job.as_str())
        };
        let frozen = s.frozen_request.as_ref().or_else(|| loaded.as_ref().map(|value| &value["request"]));
        let make_basis = |sequence, recorded: &preview_basis::Recorded, provider: Option<&str>| {
            frozen.map(|value| preview_basis::Basis::new(&id,sequence,recorded,value,provider))
        };
        basis = make_basis(sequence, &recorded, provider.as_deref());
        let mut statistics = item.statistics_notice.to_owned();
        if let Some(original) = &item.deferred {
            let reading = cancel.clone();
            post(weak, move |u| {
                if !reading.load(Ordering::Acquire) {
                    u.set_preview_note("正在统计…".into());
                }
            });
            let completed = result_recheck::complete_with(original, |_, payload| peer.complete_result(payload, &cancel));
            if cancel.load(Ordering::Acquire) {
                return Ok((String::new(), "统计已取消，重新选择文件可继续。".into()));
            }
            match completed? {
                result_recheck::Outcome::Superseded { notice } => return Ok((String::new(), notice)),
                result_recheck::Outcome::Applied { item: result, notice } => {
                    sequence = count(&result, "sequence")?;
                    hash = result["sourceHash"].as_str().map(str::to_owned);
                    provider = result["provider"].as_str().map(str::to_owned);
                    recorded = preview_basis::Recorded::from_row(&result);
                    basis = make_basis(sequence, &recorded, provider.as_deref());
                    if let Some(basis) = basis.as_mut() { basis.record_recheck(item.sequence, &result); }
                    statistics = notice;
                    if matches!(result["coverage"].as_str(), Some("Complete" | "Partial")) {
                        let matches = count(&result, "matchCount")?;
                        let count_note = if result["countComplete"] == true {
                            format!("命中 {matches} 次。")
                        } else if matches > 0 {
                            format!("命中至少 {matches} 次，次数尚未完整。")
                        } else { "命中次数未确定。".into() };
                        if !statistics.is_empty() { statistics.push(' '); }
                        statistics.push_str(&count_note);
                    }
                    if !statistics.is_empty() { statistics.push(' '); }
                    statistics.push_str("刷新可查看最新统计。");
                    if !matches!(result["coverage"].as_str(), Some("Complete" | "Partial"))
                        || hash.is_none() || provider.is_none() {
                        return Ok((String::new(), statistics));
                    }
                }
            }
        }
        if basis.as_ref().is_some_and(|basis| matches!(basis.visual_kind, Some(preview_visual::Kind::Image))) {
            return Ok((String::new(), statistics));
        }
        // Only the observation returned by the Host may supply new preview identity.
        let compare_recorded_text = hash.as_deref().is_some_and(preview_basis::is_hash) &&
            provider.as_deref().is_some_and(detached_text::supported_provider);
        let bind_text = compare_recorded_text || (hash.is_none() &&
            matches!(provider.as_deref(), None | Some("文件条件" | "名称条件")) &&
            basis.as_ref().is_some_and(preview_basis::Basis::can_find));
        let mut request = json!({"jobId":job,"itemId":id,"sequence":sequence,"characters":16384});
        if bind_text {
            request["bindContentIdentity"] = json!(true);
        } else if let (Some(hash), Some(provider)) = (&hash, &provider) {
            request["expectedSourceHash"] = json!(hash);
            request["expectedProvider"] = json!(provider);
        }
        let response = if from_selection || bind_text { peer.read_selected_hit("preview", request, &cancel)? }
            else { peer.call("preview", request)? };
        let source_changed = response["sourceChanged"] == true || (compare_recorded_text && hash.as_deref().zip(provider.as_deref())
            .is_some_and(|(hash, provider)| detached_text::source_changed(&response, hash, provider)));
        if source_changed {
            if let Some(basis) = basis.as_mut() { basis.source_changed(); }
            return Ok((String::new(), "原文已变化，请重新查找".into()));
        }
        require(response["sourceChanged"] == false, "Invalid preview source state")?;
        let text = field(&response, "text")?.to_owned();
        if bind_text { text_segment = detached_text::Segment::initial(job, &id, sequence, &response, 16384); }
        restart_preview = response["hasMore"] == true && text_segment.is_none();
        if let Some(basis) = basis.as_mut() {
            basis.set_source(hash, provider);
            basis.text = text.clone();
        }
        let note = response["reason"].as_str().unwrap_or("原文读取结果").to_owned();
        let note = if response["hasMore"] == true {
            format!("{note} · 此处仅显示前 16384 字符")
        } else {
            note
        };
        let note = if statistics.is_empty() { note } else { format!("{statistics} {note}") };
        evidence(root, "preview", &json!({"jobId":job,"itemId":id,"sequence":sequence,"name":item.name,
            "text":text,"sourceChanged":false,"locations":response["locations"],"reason":response["reason"]}))?;
        Ok((text, note))
    })();
    if cancel.load(Ordering::Acquire) { return Ok(()); }
    s.cross_page_preview = cross_page.then(|| id.clone());
    let find_available = read.is_ok() && basis.as_ref().is_some_and(preview_basis::Basis::can_find);
    let visual_kind = basis.as_ref().and_then(|basis| basis.visual_kind).map_or(0, |kind| kind as i32);
    if let Some(basis)=basis.as_mut() {basis.activate_current_scopes();}
    let basis_ui = basis.as_ref().map(preview_basis::Basis::display);
    s.preview_basis = basis;
    let (text, note) = match read {
        Ok(preview) => preview,
        Err(error) => {
            let message = format!("原文预览未完成：{error}");
            post(weak, move |u| {
                if cancel.load(Ordering::Acquire) || u.get_page_revision() != revision.as_str() { return; }
                detached_text::publish(revision.clone(), None, None);
                if trial_item || basis_ui.is_some() {
                    u.set_selected(id.as_str().into());
                    u.set_preview_text("".into());
                }
                render_preview_basis(&u,basis_ui);
                if u.get_selected() == id.as_str() {
                    if let Some(name) = displayed_name { u.set_preview_title(name.into()); }
                    u.set_preview_display_path(displayed_path.into());
                    u.set_preview_visual_kind(visual_kind);
                    u.set_preview_visual_image(slint::Image::default());
                    u.invoke_initialize_preview_mode();
                }
                u.set_preview_note(message.into());
            });
            return Ok(());
        }
    };
    let text_task = text_segment.as_ref().and_then(|_| detached_task::TaskView::capture(s));
    post(weak, move |u| {
        if cancel.load(Ordering::Acquire) || u.get_page_revision() != revision.as_str() { return; }
        detached_text::publish(revision, text_segment, text_task);
        u.set_preview_restart_required(restart_preview);
        u.set_selected(id.into());
        u.set_preview_text(text.into());
        u.set_preview_note(note.into());
        render_preview_basis(&u,basis_ui);
        if let Some(name) = displayed_name { u.set_preview_title(name.into()); }
        u.set_preview_display_path(displayed_path.into());
        u.set_preview_find_source(find_available);
        u.set_preview_visual_kind(visual_kind);
        u.set_preview_visual_image(slint::Image::default());
        u.invoke_initialize_preview_mode();
        if reveal_text && !u.get_preview_text().is_empty() { u.invoke_reveal_preview_text(); }
    });
    Ok(())
}

fn show_selected_context(
    peer: &mut Peer, s: &mut State, root: &Path, weak: &slint::Weak<SearchWindow>,
    id: String, revision: String, action: SelectedContextAction, cancel: Arc<AtomicBool>,
) -> Result<()> {
    if !s.accepts_page(&revision) || s.active.is_some() || s.selection.count() < 2 || cancel.load(Ordering::Acquire) {
        return Ok(());
    }
    let visible = s.items.iter().find(|item| item.id == id);
    let selected = s.selection.group(&s.items).files.into_iter().find(|item| item.id == id);
    let Some(item) = selected.map(|selected| visible.unwrap_or(selected)) else { return Ok(()) };
    if !item.basis.has_saved_body_positions() { return Ok(()); }
    let starting = matches!(&action, SelectedContextAction::Load(None) | SelectedContextAction::Jump { saved: true, .. });
    if s.preview_basis.as_ref().is_none_or(|basis| basis.item != id) && starting {
        let name = item.name.clone();
        post(weak, move |ui| {
            ui.set_selected("".into());ui.set_preview_title(name.into());
            ui.set_preview_text("".into());ui.set_preview_note("正在读取原文…".into());
        });
        show_result_preview(peer, s, root, weak, id.clone(), revision.clone(), PreviewOrigin::SelectedContext, cancel.clone())?;
    }
    let loading = matches!(&action, SelectedContextAction::Load(_));
    if loading && !cancel.load(Ordering::Acquire) {
        let file = id.clone();
        post(weak, move |ui| render_selected_context(&ui,&file,"正在读取前后文…",None));
    }
    let outcome = (|| -> Result<SelectedContextOutcome> {
        let item = s.items.iter().find(|item| item.id == id).or_else(|| s.selection.item(&id))
            .ok_or("所选文件已变化，请重新选择。")?;
        let job = s.job.as_deref().ok_or("当前没有预览任务。")?;
        let frozen = s.frozen_request.as_ref().ok_or("冻结任务的查找条件暂不可用。")?;
        let target = s.preview_basis.as_ref().ok_or("暂时无法读取该文件，请重试。")?.selected_context(job,item)?;
        let current = || s.selected_context.as_ref().filter(|(file,_)| file == &id).map(|(_,page)| page)
            .ok_or("位置列表已变化，请重新读取。");
        let mut read = |command: &str, request: Value| peer.read_selected_hit(command, request, &cancel);
        match action {
            SelectedContextAction::Load(direction) => {
                let edge = direction.map(|backwards| current().map(|page| (page,backwards))).transpose()?;
                let options = match_context::frozen(frozen)?;
                let mode = report_source::LineEndings::for_row(frozen,&json!(target.source.1))?;
                let page = target.read_page(options,mode,edge,&mut read)?;
                evidence(root,"selected-match-context",&json!({"jobId":job,"itemId":id,"sequence":item.sequence,
                    "rule":target.scope.id,"excerpts":page.excerpts.iter().map(|entry|json!({
                        "label":entry.label,"before":entry.before,"match":entry.matched,"after":entry.after
                    })).collect::<Vec<_>>(),"previous":page.previous,"next":page.next,"status":page.status}))?;
                Ok(SelectedContextOutcome::Page(page))
            }
            SelectedContextAction::Jump { index, saved } => {
                let mut jump = if saved {
                    let position = item.basis.saved_positions().get(index)
                        .filter(|position| item.basis.known_saved_position(position,frozen))
                        .ok_or("位置不完整，请重新检查。")?;
                    target.jump_saved(position,&mut read)?
                } else {
                    target.jump(current()?,index,|request| read("preview",request))?
                };
                if !matches!(report_source::LineEndings::for_row(frozen, &json!(target.source.1)),
                    Ok(report_source::LineEndings::All)) {
                    jump.editor_source = None;
                }
                evidence(root,"selected-match-jump",&json!({"jobId":job,"itemId":id,"sequence":item.sequence,
                    "label":jump.label,"start":jump.selection.0,"end":jump.selection.1,"saved":saved}))?;
                Ok(SelectedContextOutcome::Jump(jump))
            }
        }
    })();
    if cancel.load(Ordering::Acquire) {
        s.selected_context = None;
        post(weak,move |ui| render_selected_context(&ui,&id,"读取已取消，可重新读取。",None));
        return Ok(());
    }
    match outcome {
        Ok(SelectedContextOutcome::Page(page)) => {
            let status = page.status.clone();
            let previous = page.previous;
            let next = page.next;
            let rows = page.excerpts.iter().map(|entry| SelectedExcerptRow {
                label: entry.label.clone().into(), before: entry.before.clone().into(),
                matched: entry.matched.clone().into(), after: entry.after.clone().into(),
            }).collect::<Vec<_>>();
            s.selected_context = Some((id.clone(),page));
            post(weak,move |ui| {
                if ui.get_page_revision() != revision.as_str() || ui.get_selected() != id.as_str() { return; }
                ui.set_selected_context_file(id.into());ui.set_selected_context_status(status.into());
                ui.set_selected_context_excerpts(ModelRc::new(VecModel::from(rows)));
                ui.set_selected_context_previous(previous);ui.set_selected_context_next(next);
            });
        }
        Ok(SelectedContextOutcome::Jump(jump)) => {
            post(weak,move |ui| {
                if ui.get_page_revision() != revision.as_str() || ui.get_selected() != id.as_str() { return; }
                external_editor::certificate(&ui, &id, &revision, &jump.text, jump.selection, &jump.label,
                    jump.editor_source.as_deref());
                detached_text::publish_hit(revision.clone(), jump.text.as_str().into(), jump.continuation);
                ui.set_preview_text(jump.text.into());
                ui.set_preview_note(format!("命中位置 {}", jump.label).into());
                ui.invoke_select_preview_text(jump.selection.0, jump.selection.1);
            });
        }
        Err(error) => {
            s.selected_context = None;
            let message = error.to_string();
            post(weak,move |ui| {
                if ui.get_page_revision() != revision.as_str() { return; }
                render_selected_context(&ui,&id,&message,None);
                if !loading { ui.set_preview_note(message.into()); }
            });
        }
    }
    Ok(())
}
fn render_joint(joint:&rule_workspace::Joint,weak:&slint::Weak<SearchWindow>){
    let rows=joint.rows();let count=joint.count() as i32;
    post(weak,move|u|{u.set_joint_rules(ModelRc::new(VecModel::from(rows)));u.set_joint_count(count);});
}
fn scan_draft(ui: &SearchWindow) -> scan_conditions::Draft {
    let name = NameInput::from_ui(ui);
    let mut draft = scan_conditions::Draft {
        content: ui.get_scan_content_enabled(),
        all: ui.get_scan_word_relation() == 1,
        whole: ui.get_body_whole(),
        name: name.text,
        full_path: name.full_path,
        name_condition: name.advanced,
        ..Default::default()
    };
    advanced_conditions::read_fields(&ui.global::<AdvancedDraft>(), &mut draft);
    draft
}
// Only call after accepting a new task or validating a navigation target.
// Pending popup input belongs to the old page. The restored query and any
// pending quick filter are installed separately, with the new revision.
fn restore_result_position(u:&SearchWindow, position:task_navigation::Position, revision:String, has_position:bool) {
    if let Some(quick)=position.quick {
        u.set_result_quick_text(quick.into());
        u.set_result_quick_revision(revision.as_str().into());
        // Preserve the displayed cursor and selection until the user applies the draft.
        u.set_result_quick_pending(false);
    }
    let w=u.as_weak();
    slint::Timer::single_shot(std::time::Duration::ZERO,move||{
        if let Some(u)=w.upgrade().filter(|u|u.get_page_revision()==revision.as_str()){
            if has_position && u.get_result_row_focus().is_empty() && u.get_result_selection_anchor().is_empty() {
                if u.get_result_columns().iter().any(|column|column.field==position.column) {
                    u.set_result_focused_column(position.column);
                }
                u.set_result_row_focus(position.active_row.into());
                u.set_result_selection_anchor(position.anchor.into());
            }
            u.invoke_restore_task_scroll(position.scroll.0,position.scroll.1);
        }
    });
}

fn reset_task_filters(ui:&SearchWindow) {
    ui.set_result_filter_close_request(ui.get_result_filter_close_request().wrapping_add(1));
    ui.set_result_quick_pending(false);
    ui.set_result_quick_in_flight(false);
    ui.set_result_quick_failed(false);
    ui.set_result_quick_revision(Default::default());
    ui.set_result_row_focus(Default::default());
    ui.set_result_selection_anchor(Default::default());
    ui.set_result_quick_text(Default::default());
    ui.set_result_type_entry(Default::default());
    ui.set_result_folder_entry(Default::default());
    ui.set_result_folder_suggestions(Default::default());
    ui.set_result_folder_case_hint(false);
    ui.set_result_text_terms(Default::default());
    ui.set_result_text_error(Default::default());
    ui.set_result_text_open(false);
    ui.set_result_range_error(Default::default());
    ui.set_result_range_open(false);
    ui.set_result_view_status(Default::default());
    ui.set_clear_result_folders_draft(false);
}

fn clear_result_display(u:&SearchWindow,trial:bool,has_issues:bool){
    u.set_scan_summary_progress("未开始".into());u.set_scan_summary_counts("".into());
    u.set_result_has_updates(false);
    clear_starting_page(u,trial);
    u.set_result_rule_column_applies(false);
    u.set_results(ModelRc::new(VecModel::<ResultTableRow>::default()));
    u.set_selected_count(0);
    u.set_result_page_selected(0);
    u.set_result_page_excluded_member(false);
    u.set_page_revision("".into());
    u.set_result_trial(trial);
    u.set_result_applied_view(if trial { 0 } else { 1 });
    u.set_result_has_issues(has_issues);
    u.set_result_trial_count("".into());
    u.set_result_found_count("".into());
    u.set_result_undetermined_count("".into());
    render_preview_basis(u,None);
    u.set_selected("".into());
    u.set_result_view_label(if trial { "试用文件".into() } else { "已找到".into() });
    u.set_more(false);
    u.set_previous(false);
    u.set_preview_text("".into());
}

fn clear_starting_page(ui:&SearchWindow,trial:bool) {
    ui.set_stored_history_only(false);
    reset_task_filters(ui);
    ui.set_result_folder_filters(Default::default());
    ui.set_result_text_filters(Default::default());
    ui.set_result_type_filters(Default::default());
    ui.set_result_range_tags(Default::default());
    ui.set_result_rule_options(Default::default());
    ui.set_result_rule_tags(Default::default());
    ui.set_result_rule_empty(Default::default());
    ui.set_result_has_filters(false);
    ui.set_result_scope_available(false);
    ui.set_result_scope_all_count(Default::default());
    ui.set_result_scope_filtered_count(Default::default());
    ui.set_result_issue_group(0);
    ui.set_result_applied_sort(0);
    ui.set_result_applied_descending(false);
    ui.set_result_copy_sources(Default::default());
    result_selection::Selection::default().group(&[]).view(None).render(ui);
    render_selected_context(ui,"","",None);
    if let Err(error)=set_result_draft(ui,&result_query::Query::initial(trial).draft) {
        ui.set_status(error.to_string().into());
    }
}

fn set_result_draft(ui:&SearchWindow,draft:&result_query::Draft)->Result<()>{
    let range=draft.range_for_edit()?;
    ui.set_result_view(draft.view);ui.set_result_path(draft.path.clone().into());ui.set_result_extensions(draft.extensions.clone().into());
    ui.set_result_range_min_size(range.minimum_mb.into());ui.set_result_range_max_size(range.maximum_mb.into());
    ui.set_result_range_modified_from(range.modified_from.into());ui.set_result_range_modified_through(range.modified_through.into());
    ui.set_result_range_created_from(range.created_from.into());ui.set_result_range_created_through(range.created_through.into());
    ui.set_result_range_accessed_from(range.accessed_from.into());ui.set_result_range_accessed_through(range.accessed_through.into());
    ui.set_result_range_min_hits(range.minimum_hits.into());ui.set_result_range_max_hits(range.maximum_hits.into());
    ui.set_result_range_open(false);
    ui.set_result_sort(draft.sort);ui.set_result_descending(draft.descending);
    ui.set_clear_result_folders_draft(false);
    let [none,todo,reviewed,irrelevant]=draft.marks;
    ui.set_filter_mark_none(none);ui.set_filter_mark_todo(todo);ui.set_filter_mark_reviewed(reviewed);ui.set_filter_mark_irrelevant(irrelevant);
    Ok(())
}
fn result_range_input(ui:&SearchWindow)->result_query::RangeInput {
    result_query::RangeInput {
        minimum_mb:ui.get_result_range_min_size().to_string(),maximum_mb:ui.get_result_range_max_size().to_string(),
        modified_from:ui.get_result_range_modified_from().to_string(),modified_through:ui.get_result_range_modified_through().to_string(),
        created_from:ui.get_result_range_created_from().to_string(),created_through:ui.get_result_range_created_through().to_string(),
        accessed_from:ui.get_result_range_accessed_from().to_string(),accessed_through:ui.get_result_range_accessed_through().to_string(),
        minimum_hits:ui.get_result_range_min_hits().to_string(),maximum_hits:ui.get_result_range_max_hits().to_string()}
}
fn result_draft(ui:&SearchWindow)->result_query::Draft{
    result_query::Draft{view:ui.get_result_view(),path:ui.get_result_path().to_string(),extensions:ui.get_result_extensions().to_string(),
        sort:ui.get_result_sort(),descending:ui.get_result_descending(),
        folders:if ui.get_clear_result_folders_draft(){Vec::new()}else{ui.get_result_folder_filters().iter().map(|path|path.to_string()).collect()},
        marks:[ui.get_filter_mark_none(),ui.get_filter_mark_todo(),ui.get_filter_mark_reviewed(),ui.get_filter_mark_irrelevant()],
        advanced:Default::default(),range_input:Some(result_range_input(ui)),issue_group:u8::try_from(ui.get_result_issue_group()).ok().filter(|group|*group>0)}
}
fn history(peer:&mut Peer,state:&mut history_tasks::History,root:&Path,weak:&slint::Weak<SearchWindow>,direction:i32,revision:&str)->Result<()>{
    let view=state.read_with(direction,revision,|operation,request|peer.call(operation,request))?;
    publish_history(view,root,weak)
}
fn publish_history(view:history_tasks::View,root:&Path,weak:&slint::Weak<SearchWindow>)->Result<()>{
    evidence(root,"history",&view.proof)?;
    post(weak,move|u|{
        let previous = usize::try_from(u.get_history_selection()).ok()
            .and_then(|index| u.get_history().row_data(index));
        let selected = previous.and_then(|row| view.rows.iter().position(|item| item.key == row.key));
        let selection = if view.rows.is_empty() { -1 } else { selected.unwrap_or(0) as i32 };
        u.set_history_has_resume(view.rows.iter().any(|row| row.badge.as_str()=="resume"));
        u.set_history(ModelRc::new(VecModel::from(view.rows)));u.set_history_more(view.more);u.set_history_previous(view.previous);
        u.set_history_selection(selection);
        u.set_history_search_status(view.search_status.into());
        u.set_history_revision(view.revision.into());u.set_history_status(format!("第 {} 页 · 每页最多 50 项",view.number).into());
    });
    Ok(())
}
fn read_comparison(peer: &mut Peer, state: &mut State, weak: &slint::Weak<SearchWindow>,
    action: history_comparison::Action, cancel: &AtomicBool) {
    let Some(comparison) = state.comparison.as_mut() else { return };
    if state.comparison_faulted { return; }
    post(weak, |ui| ui.set_comparison_status("正在读取对照；已有页面暂时保留。".into()));
    let result = comparison.read(action, |request| {
        let response = peer.read_scan_comparison(request, cancel)?;
        require(!cancel.load(Ordering::Acquire), "对照读取已停止。")?;
        Ok(response)
    });
    if let Err(error) = result {
        let faulted = error.downcast_ref::<owned_client::RejectedCommand>().is_some_and(|reply| reply.code == "ReadCleanupFailed");
        state.comparison_faulted = faulted;
        let message = if faulted { "对照读取资源状态无法确认，原扫描记录保留。".into() }
            else if cancel.load(Ordering::Acquire) { "对照读取已停止。".into() }
            else { format!("对照未完成，已有页面与原扫描记录保留。{error}") };
        post(weak, move |ui| { ui.set_comparison_status(message.into()); ui.set_comparison_faulted(faulted); });
        return;
    }
    let summary = comparison.summary();
    let status = comparison.status();
    let (first, previous, next) = comparison.navigation();
    let rows: Vec<_> = comparison.rows().iter().map(|row| {
        let [earlier, later] = row.observations.each_ref().map(|item| item.as_ref()
            .map_or("该次没有对应观察。", |item| item.detail.as_str()));
        ComparisonRow { change: row.change.into(), confirmation: if row.confirmed { "已确认" } else { "未确认" }.into(),
            path: row.path.as_str().into(), reason: row.reason.as_str().into(), earlier: earlier.into(), later: later.into() }
    }).collect();
    post(weak, move |ui| {
        ui.set_comparison_summary(summary.into()); ui.set_comparison_status(status.into());
        ui.set_comparison_first(first); ui.set_comparison_previous(previous); ui.set_comparison_next(next);
        ui.set_comparison_selected(if rows.is_empty() { -1 } else { 0 });
        ui.set_comparison_rows(ModelRc::new(VecModel::from(rows)));
        ui.set_comparison_page_revision(ui.get_comparison_page_revision().wrapping_add(1));
        ui.set_comparison_earlier(Default::default());
        ui.set_comparison_later(Default::default());
    });
    select_comparison_row(peer, state, weak, 0, cancel);
}
fn publish_comparison_text(previews: &[history_comparison::Preview; 2], weak: &slint::Weak<SearchWindow>) {
    let [earlier, later] = previews.each_ref().map(|preview| {
        let (text, first, previous, next, reload) = preview.render();
        ComparisonText { text: text.into(), status: preview.status.as_str().into(), first, previous, next, reload }
    });
    post(weak, move |ui| { ui.set_comparison_earlier(earlier); ui.set_comparison_later(later); });
}
fn submit_comparison_row(ui:&SearchWindow,tx:&mpsc::SyncSender<Command>,cancel:&Arc<AtomicBool>,index:i32){
    let Ok(row)=usize::try_from(index) else{return};
    if !ui.get_ready() || ui.get_busy() || ui.get_section()!=0 || !ui.get_comparison_open() ||
        ui.get_comparison_faulted() || ui.get_comparison_closing() || ui.get_exit_pending() ||
        ui.get_owned_dialog_open() || row>=ui.get_comparison_rows().row_count() || ui.get_comparison_selected()==index{return;}
    cancel.store(false,Ordering::Release);
    submit(ui,tx,Command::SelectComparisonRow(row,cancel.clone()));
    if ui.get_busy(){
        ui.set_comparison_selected(index);
        ui.set_comparison_earlier(Default::default());
        ui.set_comparison_later(Default::default());
    }
}

fn select_comparison_row(peer: &mut Peer, state: &mut State, weak: &slint::Weak<SearchWindow>, index: usize, cancel: &AtomicBool) {
    let Some(comparison) = state.comparison.as_mut() else { return };
    if state.comparison_faulted { return; }
    comparison.select(index);
    publish_comparison_text(&comparison.previews, weak);
    for side in 0..2 {
        if cancel.load(Ordering::Acquire) { return; }
        read_comparison_text(peer, state, weak, side, history_comparison::PreviewAction::Reload, cancel);
    }
}
fn read_comparison_text(peer: &mut Peer, state: &mut State, weak: &slint::Weak<SearchWindow>, side: usize,
    action: history_comparison::PreviewAction, cancel: &AtomicBool) {
    let Some(comparison) = state.comparison.as_mut() else { return };
    if state.comparison_faulted { return; }
    let Some(preview) = comparison.previews.get_mut(side) else { return };
    if let Err(error) = preview.read(action, |request| {
        let response = peer.read_selected_hit("preview", request, cancel)?;
        require(!cancel.load(Ordering::Acquire), "正文读取已停止。")?;
        Ok(response)
    }) {
        if error.downcast_ref::<owned_client::RejectedCommand>().is_some_and(|reply| reply.code == "ReadCleanupFailed") {
            *preview = history_comparison::Preview::default();
            preview.status = "正文读取资源状态无法确认，原扫描记录保留。".into();
            state.comparison_faulted = true;
            post(weak, |ui| ui.set_comparison_faulted(true));
        } else {
            preview.status = if cancel.load(Ordering::Acquire) { "正文读取已停止。".into() }
                else { format!("正文读取未完成。{error}") };
        }
    }
    publish_comparison_text(&comparison.previews, weak);
}
fn fill_condition_form(s:&mut State,form:history_tasks::EditableForm,previous_input:SearchInput,root:&Path,
    policy:&Policy,weak:&slint::Weak<SearchWindow>,message:&str) {
                    let scope=std::mem::replace(&mut s.scope,form.scope);
                    let result_scope = s.result_scope.take();
                    let live=std::mem::replace(&mut s.live_form,form.live);
                    let dynamic_locations = std::mem::take(&mut s.dynamic_locations);
                    let conditions=std::mem::replace(&mut s.conditions,form.conditions);
                    let valid=std::mem::replace(&mut s.conditions_valid,true);
                    if s.previous_form.is_none() { s.previous_form=Some(PreviousForm{scope,result_scope,dynamic_locations,conditions,live,valid,input:previous_input}); }
                    s.index.invalidate_query(weak);
                    s.render_dynamic_locations(weak);
                    let recursive=form.recursive;
                    let input = SearchInput {
                        body: BodyInput::restored(&s.conditions, form.body, form.match_case),
                        locations: None, advanced: s.conditions.draft.clone(), recursive, rules: form.rules,
                    };
                    render_current_form(s,root,policy,weak,input,message);
}

fn capture_current_conditions(s:&State,input:&SearchInput,scope:&Confirmed,peer:&mut Peer,data:&Path,
    root:&Path,policy:&Policy,weak:&slint::Weak<SearchWindow>)->Result<history_tasks::Review>{
            let live = match &s.live_form {
                Some(form) => Ok(Some(form.locations.clone())),
                None => {
                    let text=input.locations.clone().unwrap_or_else(||search_scope::draft_text(&scope.roots));
                    s.dynamic_locations.captured(&text, &input.advanced.excluded_locations)
                },
            };
            live.and_then(|live| {
                input.body.check_source(root, policy)?;
                let rules = read_search_rules(&input.rules, peer, data, weak)?;
                let request = input.request(scope, rules.clone())?;
                let _guard = rule_organization::guard_enabled(data, &rules)?;
                history_tasks::Review::capture(|op, payload| peer.call(op, payload), root, policy, request, live)
            })
}

fn review_task(s:&mut State,review:history_tasks::Review,root:&Path,policy:&Policy,weak:&slint::Weak<SearchWindow>)->Result<()>{
    let admitted=review.admission(root,policy);
    let title=review.title();let text=review.details()?;
    let folder=if policy.preview(){String::new()}else{result_export::qa_directory(root)?.display().to_string()};
    let valid=admitted.is_ok();
    let current_form=review.is_current_form();let from_file=review.can_fill();
    let live=review.live_locations().is_some();
    let message=match admitted{Ok(()) if current_form=>"选择目录和文件名后保存。此操作不执行查找。".into(),Ok(()) if live=>"打开或填回时保留位置定义，开始查找时重新展开。".into(),Ok(()) if from_file=>"可填回本次表单，或显式按冻结条件查找。".into(),Ok(())=>"原条件及位置已显示。确认后创建新任务，历史记录和当前表单不变。".into(),Err(e)=>format!("暂不能复用：{e}")};
    s.review=Some(review);
    post(weak,move|u|{u.set_task_title(title.into());u.set_task_request(text.into());u.set_task_folder(folder.into());
        u.set_task_name("查找条件".into());u.set_task_valid(valid);u.set_task_status(message.into());
        u.set_task_current_form(current_form);u.set_task_live(live);u.set_task_from_file(from_file);u.set_task_return_section(u.get_section());u.set_section(11);});
    Ok(())
}
fn workspace_position(u:&SearchWindow)->portable_workspace::Position{
    (u.get_workspace_x(),u.get_workspace_y(),u.get_workspace_expanded())
}
fn show_workspace(workspace:&portable_workspace::Workspace,weak:&slint::Weak<SearchWindow>,message:String,selection_only:bool){
    let display=workspace.display();
    let message=if message.is_empty(){display.page_status}
        else if display.page_status.is_empty(){message}
        else {format!("{message}\n{}",display.page_status)};
    let pending_import=workspace.pending_import().to_owned();
    let pending_save=workspace.pending_save().to_owned();
    post(weak,move|u|{
        let active_index=display.items.iter().position(|(key,_,_)|key==&display.active).unwrap_or(0) as i32;
        if selection_only {
            let rows=u.get_workspace_results();
            if rows.row_count()!=display.items.len() || display.items.iter().enumerate().any(|(i,(key,_,_))|
                rows.row_data(i).is_none_or(|row|row.key.as_str()!=key.as_str())){return;}
            for (i,(_,checked,_)) in display.items.iter().enumerate(){
                if let Some(mut row)=rows.row_data(i).filter(|row|row.checked!=*checked){
                    row.checked=*checked;
                    rows.set_row_data(i,row);
                }
            }
            u.set_workspace_active(display.active.into());
            u.set_workspace_current_row(active_index);
            u.set_workspace_note(display.details.into());
            u.set_workspace_summary(display.summary.into());
            u.set_workspace_status(message.into());
            u.invoke_publish_workspace_reader(true);
            return;
        }
        u.set_workspace_pending_import(pending_import.into());
        u.set_workspace_pending_save(pending_save.into());
        u.set_workspace_draft(ModelRc::new(VecModel::from(display.draft)));
        let selected=u.get_workspace_package();
        let use_opened=u.get_workspace_opened()!=display.opened.as_str() ||
            !display.entries.iter().any(|entry|entry.key==selected && entry.badge.is_empty());
        if use_opened {
            let preferred=display.entries.iter().filter(|entry|entry.badge.is_empty())
                .min_by_key(|entry|entry.key.as_str()!=display.opened.as_str());
            u.set_workspace_package(preferred.map(|entry|entry.key.clone()).unwrap_or_default());
        }
        u.set_workspace_opened(display.opened.into());
        u.set_workspace_entries(ModelRc::new(VecModel::from(display.entries)));
        u.set_workspace_sessions(ModelRc::new(VecModel::from(display.sessions)));
        u.set_workspace_conditions(display.conditions.into());
        u.set_workspace_reusable(display.reuse);
        u.set_workspace_filter(display.filter.into());
        u.set_workspace_history(display.history);
        u.set_workspace_active(display.active.into());
        let (width,columns)=portable_workspace::columns::measure(display.columns,&display.items,
            |text,header|u.invoke_measure_workspace_text(text.into(),header));
        u.set_workspace_width(width);
        let rows=display.items.into_iter().map(|(key,checked,cells)|WorkspaceCellRow{
            key:key.into(),checked,cells:ModelRc::new(VecModel::from(cells.into_iter().map(SharedString::from).collect::<Vec<_>>()))
        }).collect::<Vec<_>>();
        u.set_workspace_columns(ModelRc::new(VecModel::from(columns)));
        u.set_workspace_results(ModelRc::new(VecModel::from(rows)));
        u.set_workspace_current_row(active_index);
        u.set_workspace_expanded(display.expanded);
        u.set_workspace_x(-display.offset);
        u.set_workspace_y(-display.vertical);
        u.set_workspace_reading(display.reading);u.set_workspace_has_annotations(display.has_annotations);u.set_workspace_note(display.details.into());
        u.set_workspace_previous(display.previous);u.set_workspace_next(display.next);
        u.set_workspace_summary(display.summary.into());u.set_workspace_status(message.into());
        u.set_workspace_loading(false);
        u.set_workspace_importing(false);
        u.invoke_publish_workspace_reader(false);
    });
}
fn close_workspace(workspace:&mut portable_workspace::Workspace,peer:&mut Peer,root:&Path)->Result<()>{
    let proof=workspace.proof();
    workspace.close(peer)?;
    if let Some(proof)=proof{let _=evidence(root,"workspace-view-closed",&json!({"savedId":proof["savedId"],"viewId":proof["viewId"]}));}
    Ok(())
}
fn current_form_view(state: &State, root: &Path, policy: &Policy, input: SearchInput, session: bool, message: &str)
    -> impl FnOnce(SearchWindow) + Send + 'static {
    let scope = state.scope.as_ref().and_then(|scope| scope.confirmed(root, policy).ok());
    let result_scope = state.result_scope.as_ref().and_then(|scope| scope.label().ok()).unwrap_or_default();
    let live = state.live_form.as_ref().map(|form|(form.locations.title(),form.scope.recursive));
    let valid = state.conditions_valid;
    let message = message.to_owned();
    move |ui| {
        ui.set_result_scope_label(result_scope.into());
        ui.set_scope_live(live.is_some());
        ui.set_scope_input_error("".into());
        if let Some((summary,recursive))=live {
            ui.set_source_path(summary.into());ui.set_scope_recursive(recursive);ui.set_scope_valid(true);
        } else if let Some(scope) = scope {
            let paths = search_scope::draft_text(&scope.roots);
            ui.set_source_path(search_scope::summary(&scope.roots).into());
            ui.invoke_replace_scan_location(input.locations.as_ref().unwrap_or(&paths).as_str().into());
            ui.set_scope_saved_paths(paths.clone().into());ui.set_scope_draft_path(paths.into());
            ui.set_scope_recursive(scope.recursive);ui.set_scope_draft_recursive(scope.recursive);
            ui.set_scope_valid(true);
        } else {
            ui.set_source_path("尚未选择有效查找位置".into());ui.set_scope_valid(false);
            ui.invoke_replace_scan_location(input.locations.as_deref().unwrap_or_default().into());
            ui.set_scope_recursive(input.recursive);ui.set_scope_draft_recursive(input.recursive);
            ui.set_scope_saved_paths("".into());
        }
        ui.set_conditions_valid(valid);
        if valid { ui.set_scan_status("".into()); }
        else { ui.set_scan_status("原查找条件无法读取，请在「更多条件」中重新确认。".into()); }
        input.render(&ui);
        ui.set_condition_form_session(session);ui.set_section(0);ui.set_status(message.into());
        ui.invoke_schedule_task_hint();
    }
}

fn render_current_form(state: &State, root: &Path, policy: &Policy, weak: &slint::Weak<SearchWindow>, input: SearchInput, message: &str) {
    post(weak, current_form_view(state, root, policy, input, state.previous_form.is_some(), message));
}
fn render_organization(catalog:&rule_organization::Catalog,weak:&slint::Weak<SearchWindow>)->Result<()>{
    publish_organization(catalog,weak,None)
}
fn publish_organization(catalog:&rule_organization::Catalog,weak:&slint::Weak<SearchWindow>,requested:Option<String>)->Result<()>{
    let (rows,incomplete)=catalog.rows()?;
    let warning=if incomplete{" · 部分条件无法查找"}else{""};
    let count=rows.len();let marked=catalog.marked() as i32;
    post(weak,move|u|{
        if requested.as_deref().is_some_and(|q|q!=u.get_org_search().as_str()){return;}
        u.set_org_rows(ModelRc::new(VecModel::from(rows)));
        u.set_org_marked(marked);u.set_org_count(format!("显示 {count} 个规则{warning}").into());
        u.set_org_status("".into());});
    Ok(())
}
fn render_organization_groups(catalog:&mut rule_organization::Catalog,weak:&slint::Weak<SearchWindow>){
    let (groups,index)=catalog.group_labels();
    let groups=groups.into_iter().map(slint::SharedString::from).collect::<Vec<_>>();
    post(weak,move|u|{
        if !u.get_org_groups().iter().eq(groups.iter().cloned()){u.set_org_groups(ModelRc::new(VecModel::from(groups)));}
        u.set_org_group_filter(index);
    });
}
fn observe_job(peer:&mut Peer,s:&mut State,reply:Value,root:&Path,weak:&slint::Weak<SearchWindow>,control:Option<Control>)->Result<()>{
    let active=s.active.as_mut().ok_or("No active job")?;
    let changed=active.observe(&reply,Instant::now())?;
    let phase=active.phase;let id=active.id.clone();
    if let Some(c)=control{
        evidence(root,"job-control-confirmed",&json!({"command":c.rpc(),"jobId":id,"started":reply["started"],"status":reply["status"],"processed":reply["processed"],"lastSequence":reply["lastSequence"]}))?;
    }
    if changed||phase.terminal()||control.is_some(){
        evidence(root,"job-state",&json!({"id":id,"status":reply["status"],"processed":reply["processed"],"lastSequence":reply["lastSequence"]}))?;
    }
    // Never update the current result cursor or preview for an unrelated job.
    // This progress is about the active task, not whichever history row is open.
    if changed||phase.terminal()||control.is_some(){
        let message=format!("{} · 检查 {} · 找到 {} · 问题 {}",job_state(field(&reply,"status")?),count(&reply,"processed")?,count(&reply,"matches")?,count(&reply,"issues")?);
        let terminal = phase.terminal();
        post(weak, move |ui| {
            if terminal || !result_save_copy::owns_status(ui.get_status().as_str()) {
                ui.set_status(message.into());
            }
        });
    }
    let (first_match, completion) = active.reminders();
    if first_match || completion != CompletionNotice::None {
        post(weak, move |ui| ui.invoke_background_reminders(first_match, completion));
    }
    if s.job.as_deref() == Some(id.as_str()) {
        s.known_sequence = s.known_sequence.max(active.sequence());
        let updates = s.boundary.is_some_and(|b| b < s.known_sequence);
        if let Ok((progress, counts, hint, issues, details)) = format_scan_summary(&reply) {
            s.result_has_issues = issues;
            let revision = s.page_revision.to_string();
            let viewed_job = id.clone();
            let sequence = active.sequence().to_string();
            let running = !phase.terminal();
            post(weak, move |ui| {
                let visible_revision = ui.get_page_revision();
                if ui.get_section() != 0 || !(visible_revision.as_str() == revision ||
                    (visible_revision.is_empty() && ui.get_active_id().as_str() == viewed_job)) { return; }
                ui.set_scan_summary_progress(progress.into()); ui.set_scan_summary_counts(counts.into());
                ui.set_scan_summary_hint(hint.into()); ui.set_scan_summary_issues(issues); ui.set_scan_summary_details(details.into());
                ui.set_result_has_updates(updates);
                ui.set_result_has_issues(issues);
                if running { ui.invoke_refresh_active_results(viewed_job.into(), sequence.into()); }
            });
        }
    }
    if phase.terminal(){
        evidence(root,"job-terminal",&reply)?;
        s.recoverable=s.active.take().filter(|a|Control::Recover.allowed(a.phase));
        // Refresh the current task only if it is still the viewed result.
        if s.job.as_deref()==Some(id.as_str()){
            // Completion must not reset the user's filters, ordering, page or pinned snapshot.
            if s.refresh_candidate(s.known_sequence) {
                if s.selection.count()>0 {
                    s.refresh_after_selection=true;
                }else{
                    let floor=s.auto_revision_floor.unwrap_or(s.page_revision);
                    let query=s.query.clone();
                    match read_fresh_result_page(peer,s,root,weak,query) {
                        Ok(())=>s.auto_revision_floor=Some(floor),
                        Err(error)=>{
                            s.failed_auto_boundary=Some(s.known_sequence);
                            status(weak,format!("自动刷新结果未完成：{error}。原结果保留。"));
                        }
                    }
                }
            }
        }
        s.publish_controls(weak);
    }else{
        s.publish_controls(weak);
    }
    Ok(())
}
fn poll_job(peer:&mut Peer,s:&mut State,root:&Path,weak:&slint::Weak<SearchWindow>)->Result<()>{
    if let Some(i)=s.background_due(){
        let job=&mut s.background_jobs[i];
        let reply=peer.call("status",job.status_request())?;
        let changed=job.observe(&reply,Instant::now())?;
        let terminal=job.phase.terminal();
        if changed||terminal{
            evidence(root,"job-state",&json!({"id":job.id,"started":reply["started"],"status":reply["status"],
                "processed":reply["processed"],"lastSequence":reply["lastSequence"]}))?;
        }
        let (first,completion)=job.reminders();
        if first||completion!=CompletionNotice::None{
            post(weak,move|ui|ui.invoke_background_reminders(first,completion));
        }
        if terminal{
            evidence(root,"job-terminal",&reply)?;
            s.background_jobs.remove(i);
        }
    }else if let Some(a)=&s.active{
        let reply=peer.call("status",a.status_request())?;observe_job(peer,s,reply,root,weak,None)?;
    }
    Ok(())
}
fn execute(peer:&mut Peer,s:&mut State,cmd:Command,root:&Path,package:&Path,data:&Path,profiles:bool,policy:&Policy,weak:&slint::Weak<SearchWindow>)->Result<bool>{
    if s.index.running()&&!matches!(&cmd,Command::ReadTray(..) | Command::Index(..) | Command::InputIndex(_) | Command::CheckFolderCondition(_) | Command::RefreshTaskHint(..)){
        match cmd {
            Command::DetachedVisual(work) => work.reject(),
            Command::DetachedText(work) => work.reject(),
            Command::ReturnDetachedText(work) => work.reject(),
            Command::SaveResultCopy(_) => result_save_copy::release(weak),
            Command::ResultThumbnails(work) => work.reject(),
            _ => {},
        }
        status(weak,"请先完成或取消索引操作".into());return Ok(true);
    }
    if s.pending_start.blocked() && matches!(&cmd,Command::Open(..) | Command::Blank(..) |
        Command::SessionCheckpoint(..) | Command::ConditionPicker(blank_sessions::FileAction::Prepare(2..=8,..))){
        post(weak,|ui|{ui.set_busy(false);ui.set_status("请先确认上次查找的准备状态。".into());});
        return Ok(true);
    }
    let (cmd,start_position,disabled_edit)=match cmd {
        Command::Starting(command,position,id)=>(*command,position,id),
        other=>(other,task_navigation::Position::default(),None),
    };
    let cmd=match cmd {
        Command::SelectPreviewBasis(index,id,revision)
            if s.preview_basis.as_ref().is_some_and(|b|b.item==id && b.use_current())=>{
            if s.preview_target(&revision,&id).is_none() {return Ok(true);}
            let basis=s.preview_basis.as_mut().ok_or("预览已变化。")?;
            basis.switch_current_scope(usize::try_from(index)?)?;
            let lines=basis.lines();
            let changed=s.selected_context.take().is_some();
            s.preview_hit_navigation=None;
            let (file,page)=(id.clone(),revision.clone());
            post(weak,move|ui|{
                if ui.get_selected()!=file.as_str() || ui.get_page_revision()!=page.as_str() ||
                    ui.get_preview_basis_index()!=index {return;}
                if changed {render_selected_context(&ui,&file,"查找规则已变化，请重新读取前后文。",None);}
                ui.set_preview_basis_lines(ModelRc::new(VecModel::from(lines)));
                ui.set_preview_current_note("".into());
                ui.set_editor_hit(EditorHit::default());
                ui.invoke_select_preview_text(0,0);
            });
            Command::NavigatePreviewHit{alternative:None,id,revision,scope:index,backward:false,
                cancel:Arc::new(AtomicBool::new(false))}
        }
        other=>other,
    };
    match cmd{
        Command::Starting(..)=>return Err("重复的启动请求".into()),
        Command::SelectionSearch(selection) => {
            selection.prepare(s, root, policy, weak)?;
        }
        Command::RefreshTaskHint(input, revision, active) => {
            let current = if revision.is_empty() {
                !active.is_empty() && s.job.as_deref() == Some(active.as_str())
            } else { s.accepts_page(&revision) };
            if current {
                let changed = task_form_changed(s, &input);
                post(weak, move |ui| {
                    if ui.get_page_revision().as_str() == revision &&
                        (!revision.is_empty() || ui.get_active_id().as_str() == active) {
                        ui.set_task_conditions_modified(changed);
                    }
                });
            }
        }
        Command::ReadAnnotationColumns {revision,cancel,reply} => {
            let result=(|| -> Result<Vec<(String,result_annotations::ColumnCells)>> {
                require(s.accepts_page(&revision) && s.active.is_none() && !cancel.load(Ordering::Acquire),"结果已变化")?;
                let job=s.job.as_deref().ok_or("缺少任务身份")?;
                let cursor=s.cursors.last().and_then(|value|value.as_deref());
                let request=s.query.request(job,s.boundary,cursor,PAGE_SIZE);
                let response=peer.call_result_annotation("pageAnnotationSources",request,&cancel)?;
                let page=&response["page"];
                s.query.validate_rows(page)?;
                let confirmed=Page::parse(page,job,s.boundary,cursor,PAGE_SIZE)?;
                require(confirmed.items.len()==s.items.len() && confirmed.items.iter().zip(&s.items)
                    .all(|(a,b)|a.id==b.id && a.sequence==b.sequence),"结果已变化")?;
                let mut boundary=s.query.mark_boundary();
                let cells=result_annotations::for_columns(response,&mut boundary,|request|
                    peer.call_result_annotation("resultAnnotationsRead",request,&cancel))?;
                require(!cancel.load(Ordering::Acquire),"标记读取已取消")?;
                Ok(cells)
            })().map_err(|error|error.to_string());
            let _=reply.send(result);
        }
        Command::ReadResultSnippet {revision,target,cancel,reply} => {
            let valid=!s.snippet_faulted && s.accepts_page(&revision) && target.mode != result_density::Mode::Compact
                && s.items.iter().any(|item| item.snippet_source.for_mode(target.mode) == target);
            let result=if valid && !cancel.load(Ordering::Acquire) {
                result_density::read_from_peer(&target,peer,&cancel).map_err(|error| {
                    if error.downcast_ref::<owned_client::RejectedCommand>().is_some_and(|reply| reply.code == "ReadCleanupFailed") {
                        s.snippet_faulted=true;
                        result_density::ReadFailure::CleanupUnconfirmed
                    } else { result_density::ReadFailure::Ordinary }
                })
            } else if s.snippet_faulted { Err(result_density::ReadFailure::CleanupUnconfirmed) }
            else { Err(result_density::ReadFailure::Ordinary) };
            let _=reply.send(result);
        }
        Command::CheckFolderCondition(check) => check.run(peer),
        Command::Mcp(action)=>{
            let outcome=s.mcp.perform(peer,action,policy);
            s.mcp.render(weak,outcome);
        }
        request @ (Command::RecoverRulePackage(..) | Command::RulePackage(_))=>{
            if s.active.is_none() {
                let change=match request {
                    Command::RecoverRulePackage(action,identity)=>s.rule_packages.recover(&action,&identity,peer,root,policy,weak),
                    Command::RulePackage(action)=>s.rule_packages.execute(action,peer,root,policy,weak,None),
                    _=>unreachable!(),
                };
                if let Some(change)=change {
                    let refreshed=peer.call("ruleSnapshot",json!({})).and_then(|value|{
                        require(rule_packages::Workspace::can_refresh_editor(weak),"当前编辑已保留，请重新载入规则。")?;
                        s.rules.refresh_package(value,change,data,weak)
                    });
                    match refreshed {
                        Ok(())=>{
                            s.joint=None;
                            if let (Some(revision), rules)=s.rules.catalog() {
                                let _=scan_rules::publish(revision,rules,data,weak);
                            }
                        }
                        Err(error)=>{
                            let message=error.to_string();
                            post(weak,move|ui|ui.set_rule_status(format!("{}刷新未完成：{message}",ui.get_rule_package_status()).into()));
                        }
                    }
                }
            }
        }
        Command::ReadRulePackage(action,cancel)=>{
            if s.active.is_none() && !cancel.load(Ordering::Acquire) {
                let _ = s.rule_packages.execute(action,peer,root,policy,weak,Some(cancel));
            }
        }
        Command::ReturnFromRulePackage=>{
            if s.active.is_none(){
                s.rules.execute(rule_workspace::Action::Discard,peer,root,data,policy,s.conditions.draft.line_endings,weak)?;
                if let (Some(revision), rules) = s.rules.catalog() {
                    let _ = scan_rules::publish(revision, rules, data, weak);
                }
                s.rule_packages.clear();s.rule_packages.read_recovery(peer,weak);s.joint=None;
                post(weak,|u|u.set_section(2));
            }
        }
        Command::OpenOrganization=>{
            if s.active.is_some(){return Ok(true);}
            let result=peer.call("ruleSnapshot",json!({})).and_then(|v|rule_organization::Catalog::open(v,data));
            match result{
                Ok(mut catalog)=>{
                    render_organization_groups(&mut catalog,weak);
                    render_organization(&catalog,weak)?;s.organization=Some(catalog);
                    post(weak,|u|{u.set_org_search("".into());u.set_org_filter(0);u.set_org_id("".into());u.set_org_name("".into());
                        u.set_org_group("".into());u.set_org_tags("".into());u.set_org_enabled(true);u.set_org_dirty(false);u.set_section(10);});
                },
                Err(e)=>status(weak,format!("规则整理不可用：{e}"))
            }
        }
        Command::RecoverFileList(action,identity,retain) => {
            let before=s.rules.catalog().0.map(str::to_owned);
            let result=file_list_journal::recover(data,&action,&identity,retain,&mut s.rules,peer,weak);
            file_list_journal::publish(data,weak);
            let message=result.map(str::to_owned).unwrap_or_else(|e|e.to_string());
            post(weak,move|ui|ui.set_rule_status(message.into()));
            let (revision,rules)=s.rules.catalog();
            if let Some(revision)=revision.filter(|r|Some(*r)!=before.as_deref()){
                s.joint=None;
                let _=scan_rules::publish(revision,rules,data,weak);
            }
        }
        Command::RuleExamples(job) => job.execute(peer,root,policy),
        Command::ReferenceImport(job) => job.execute(&mut s.rules,peer,root,policy,weak),
        Command::TextImport(job) => {
            let before=s.rules.catalog().0.map(str::to_owned);
            job.execute(&mut s.rules,peer,root,policy,weak);
            let (revision,rules)=s.rules.catalog();
            if let Some(revision)=revision.filter(|r|Some(*r)!=before.as_deref()){
                s.joint=None;
                let _=scan_rules::publish(revision,rules,data,weak);
            }
        }
        Command::FileLists(job) => {
            let before=s.rules.catalog().0.map(str::to_owned);
            s.file_lists.run(*job,&mut s.rules,peer,data,weak,root,policy);
            let (revision,rules)=s.rules.catalog();
            if let Some(revision)=revision.filter(|r|Some(*r)!=before.as_deref()){
                s.joint=None;
                let _=scan_rules::publish(revision,rules,data,weak);
            }
        }
        Command::FilterRuleList(search,group) => s.rules.filter_list(&search,group,weak),
        Command::FilterOrganization(search,filter,group)=>{
            if let Some(catalog)=&mut s.organization{
                if let Err(e)=catalog.filter(&search,filter,group).and_then(|_|publish_organization(catalog,weak,Some(search))){let message=e.to_string();post(weak,move|u|u.set_org_status(message.into()));}
            }
        }
        Command::MarkOrganization(id,checked)=>{
            if let Some(catalog)=&mut s.organization{
                if let Err(e)=catalog.mark(&id,checked).and_then(|_|render_organization(catalog,weak)){let message=e.to_string();post(weak,move|u|u.set_org_status(message.into()));}
            }
        }
        Command::RuleBatch(token, ids, enabled)=>{
            let result = (|| -> Result<()> {
                require(s.active.is_none(), "请先完成当前查找。")?;
                s.rules.batch_enabled(data, &token, &ids, enabled, peer.call("ruleSnapshot", json!({}))?)?;
                s.rules.refresh_list(data, weak);
                s.joint = None;
                let _ = refresh_search_rules(peer, data, weak);
                Ok(())
            })();
            match result {
                Ok(()) => {
                    let _ = evidence(root, "organization-saved", &json!({"ids":ids,"enabled":enabled,"batch":true,"fromRuleList":true}));
                    let message=format!("所选 {} 个规则集已{}。",ids.len(),if enabled {"启用"} else {"停用"});
                    post(weak,move|ui|ui.set_rule_status(message.into()));
                }
                Err(e) => status(weak,format!("未应用批量启停：{e}")),
            }
        }
        Command::SetOrganizationEnabled(enabled)=>{
            let result=(||->Result<()> {
                let catalog=s.organization.as_mut().ok_or("请先读取规则整理")?;
                let ids=catalog.set_enabled(enabled,peer.call("ruleSnapshot",json!({}))?,data)?;
                s.rules.refresh_list(data,weak);
                s.joint=None;
                evidence(root,"organization-saved",&json!({"ids":ids,"enabled":enabled,"batch":true}))?;
                render_organization_groups(catalog,weak);
                render_organization(catalog,weak)?;
                let _ = refresh_search_rules(peer, data, weak);
                let selected=catalog.selected_info();
                post(weak,move|u|{
                    if let Some(info)=selected {
                        u.set_org_group(info.group.into());
                        u.set_org_tags(info.tags.join("\n").into());
                        u.set_org_enabled(info.enabled);
                    }
                    u.set_org_status(format!("已更新 {} 个所选规则",ids.len()).into());
                });
                Ok(())
            })();
            if let Err(e)=result{let message=format!("未应用规则整理：{e}");evidence(root,"organization-write-rejected",&json!({"reason":message,"batch":true}))?;post(weak,move|u|u.set_org_status(message.into()));}
        }
        Command::SelectOrganization(id)=>{
            if let Some(catalog)=s.organization.as_mut(){
                match catalog.select(&id){
                    Ok((name,info))=>post(weak,move|u|{u.set_org_id(id.into());u.set_org_name(name.into());u.set_org_group(info.group.into());u.set_org_tags(info.tags.join("\n").into());u.set_org_enabled(info.enabled);u.set_org_dirty(false);}),
                    Err(e)=>{let message=e.to_string();post(weak,move|u|u.set_org_status(message.into()));}
                }
            }
        }
        Command::ApplyOrganization(id,group,tags,enabled)=>{
            let result=(||->Result<()>{
                let catalog=s.organization.as_mut().ok_or("请先读取规则整理")?;
                let info=rule_organization::Info::from_form(&group,&tags,enabled)?;
                catalog.apply(&id,info,peer.call("ruleSnapshot",json!({}))?,data)?;
                s.rules.refresh_list(data,weak);
                // Invalidate any previous execution selection. The rule
                // editor keeps its draft; it will recheck before starting.
                s.joint=None;
                evidence(root,"organization-saved",&json!({"ids":[id],"enabled":enabled,"batch":false}))?;
                render_organization_groups(catalog,weak);
                render_organization(catalog,weak)?;
                let (name,info)=catalog.select(&id)?;
                let _ = refresh_search_rules(peer, data, weak);
                post(weak,move|u|{u.set_org_name(name.into());u.set_org_group(info.group.into());
                    u.set_org_tags(info.tags.join("\n").into());u.set_org_enabled(info.enabled);u.set_org_dirty(false);u.set_org_status("规则整理已保存并回读".into());});
                Ok(())
            })();
            if let Err(e)=result{let message=format!("未应用规则整理：{e}");post(weak,move|u|u.set_org_status(message.into()));}
        }
        Command::UseHistory(id,revision,input,position)=>{
            if let Err(e)=blank_sessions::use_history(s,&id,&revision,input,position,root,policy,peer,weak){
                status(weak,format!("未使用历史查找条件：{e}"));
            }
        }
        Command::ReviewHistory(id,revision)=>{
            if s.active.is_some(){status(weak,"请先完成当前任务".into());return Ok(true);}
            let result=(||->Result<()>{
                let started=s.history.accepts(&id,&revision)?.to_owned();
                let review=history_tasks::Review::history(&id,&started,peer.call("status",json!({"jobId":id}))?)?;
                review_task(s,review,root,policy,weak)
            })();
            if let Err(e)=result{status(weak,format!("无法审阅任务：{e}"));}
        }
        Command::OpenTaskConditions(revision) => {
            let result = if s.accepts_page(&revision) {
                s.frozen_request.as_ref().ok_or("当前任务没有冻结条件").and_then(task_conditions::describe)
            } else { Err("任务已变化，请重新打开条件") };
            match result {
                Ok(text) => post(weak, move |ui| {
                    if ui.get_page_revision().as_str() == revision {
                        ui.set_task_conditions_text(text.into());
                        ui.invoke_present_task_conditions();
                    }
                }),
                Err(error) => status(weak, error.into()),
            }
        }
        Command::Workspace(action)=>{
            use portable_workspace::Action;
            if s.active.is_some(){
                let reason="请先完成当前任务";
                status(weak,reason.into());
                show_workspace(&s.workspace,weak,reason.into(),false);
                return Ok(true);
            }
            let selection_only=matches!(&action,Action::Toggle(..)|Action::Active(..));
            let message=(||->Result<String>{
                match action {
                    Action::Enter(cancel)=>{
                        s.workspace.refresh_with_cancel(peer,&cancel)?;
                        let folder=if policy.preview(){None}else{Some(result_export::qa_directory(root)?.display().to_string())};
                        post(weak,move|u|if u.get_section()!=13 {
                            if let Some(folder)=folder{u.set_workspace_folder(folder.into());}
                            u.set_workspace_return_section(u.get_section());u.set_section(13);
                        });
                        Ok(String::new())
                    },
                    Action::Add(id,revision)=>{
                        let started=s.history.finished(&id,&revision)?.to_owned();
                        s.workspace.add(id,started,None)?;
                        status(weak,"已加入便携工作区待保存列表".into());
                        Ok(String::new())
                    },
                    Action::AddFiltered(revision)=>{
                        require(s.accepts_page(&revision)&&s.query.mark_boundary().is_some(),"请先应用结果标记筛选")?;
                        let id=s.job.as_deref().ok_or("缺少任务标识")?;
                        let boundary=s.boundary.ok_or("缺少原扫描边界")?;
                        let job=peer.call("status",json!({"jobId":id}))?;
                        require(job["id"]==id&&count(&job,"lastSequence")?>=boundary&&
                            matches!(job["status"].as_str(),Some("Completed"|"CompletedWithIssues")),"请先完成当前查找")?;
                        let view=portable_workspace::FrozenView{query:s.query.request(id,Some(boundary),None,1),
                            expected_count:s.total.ok_or("缺少当前视图数量")?};
                        s.workspace.refresh(peer)?;
                        s.workspace.add(id.into(),field(&job,"started")?.into(),Some(view))?;
                        let folder=if policy.preview(){None}else{Some(result_export::qa_directory(root)?.display().to_string())};
                        post(weak,move|u|{if let Some(folder)=folder{u.set_workspace_folder(folder.into());}
                            u.set_workspace_include_annotations(true);u.set_workspace_return_section(u.get_section());u.set_section(13);});
                        Ok("已加入当前标记筛选，保存时请保留处理标记与备注。".into())
                    },
                    Action::Remove(id)=>{s.workspace.remove(&id)?;Ok(String::new())},
                    Action::CheckImport(id,cancel)=>{
                        let saved=s.workspace.reconcile_import(peer,&id,&cancel)?;
                        let _=evidence(root,"workspace-imported",&saved);
                        let (message,opened)=s.workspace.show_imported(peer,&saved,&cancel)?;
                        if let Some(proof)=opened{let _=evidence(root,"workspace-view-page",&proof);}
                        Ok(message)
                    },
                    Action::EndImport(id)=>{
                        s.workspace.end_import(&id)?;
                        let _=evidence(root,"workspace-import-ended",&json!({"operationId":id}));
                        Ok(format!("已结束核对，原保存包仍可从目录查看。原导入标识：{id}"))
                    },
                    Action::EndSave(id)=>{s.workspace.end_save(&id)?;Ok(format!("已结束自动核对，原保存包仍可从目录查看。原保存标识：{id}"))},
                    Action::Save(include_annotations)=>{
                        let saved=s.workspace.save(peer,include_annotations)?;
                        let _=evidence(root,"workspace-saved",&saved);
                        let message=format!("工作区已保存，包含 {} 个任务",count(&saved["integrity"],"sessions")?);
                        if let Err(error)=s.workspace.refresh(peer){return Ok(format!("{message}。目录刷新失败：{error}"));}
                        Ok(message)
                    },
                    Action::Open(id,cancel)=>{
                        s.workspace.open(peer,&id,&cancel).inspect_err(|error|{let _=evidence(root,"workspace-view-rejected",&json!({"savedId":id,"reason":error.to_string()}));})?;
                        if let Some(proof)=s.workspace.proof(){let _=evidence(root,"workspace-view-page",&proof);}
                        Ok(String::new())
                    },
                    Action::Select(id,pos,cancel)=>{s.workspace.remember(pos);
                        s.workspace.select(peer,&id,&cancel)?;
                        if let Some(proof)=s.workspace.proof(){let _=evidence(root,"workspace-view-page",&proof);}
                        Ok(String::new())
                    },
                    Action::Toggle(key,pos)=>{s.workspace.remember(pos);s.workspace.gesture(&key,1)},
                    Action::Active(key,mode,pos)=>{s.workspace.remember(pos);s.workspace.gesture(&key,mode)},
                    Action::Filter(text,history,pos,cancel)=>{s.workspace.remember(pos);
                        s.workspace.filter(peer,text,history,&cancel)?;
                        if let Some(proof)=s.workspace.proof(){let _=evidence(root,"workspace-view-page",&proof);}
                        Ok(String::new())
                    },
                    Action::Page(forward,text,history,pos,cancel)=>{s.workspace.remember(pos);
                        s.workspace.page(peer,forward,text,history,&cancel)?;
                        if let Some(proof)=s.workspace.proof(){let _=evidence(root,"workspace-view-page",&proof);}
                        Ok(String::new())
                    },
                    Action::Close=>{close_workspace(&mut s.workspace,peer,root)?;Ok(String::new())},
                    Action::Back=>{
                        close_workspace(&mut s.workspace,peer,root)?;
                        post(weak,|u|{
                            let section=u.get_workspace_return_section();
                            u.set_section(section);
                            if section==0 {u.invoke_focus_saved_menu();}
                        });
                        Ok(String::new())
                    },
                    Action::Copy(id,folder,name,cancel)=>{
                        let receipt=s.workspace.copy(peer,root,policy,id.as_deref(),&folder,&name,&cancel)?;
                        let _=evidence(root,"workspace-copied",&receipt);
                        Ok(format!("会话文件已另存：{}（{} 字节）。原保存包保持不变。",field(&receipt,"path")?,
                            grouped_count(count(&receipt,"bytes")?)))
                    },
                    Action::Import(path,cancel)=>{
                        let imported=match s.workspace.import(peer,root,policy,&path,&cancel){
                            Ok(imported)=>imported,
                            Err(error)=>{
                                let pending=s.workspace.pending_import();
                                let kind=if !pending.is_empty() {"workspace-import-unconfirmed"}
                                    else if error.is::<workspace_upload::Rejected>() {"workspace-import-rejected"}
                                    else if cancel.load(Ordering::Acquire) {"workspace-import-cancelled"}
                                    else {"workspace-import-failed"};
                                let _=evidence(root,kind,&json!({"reason":error.to_string(),"operationId":pending}));
                                return Err(error);
                            },
                        };
                        let _=evidence(root,"workspace-imported",&imported);
                        let (message,opened)=s.workspace.show_imported(peer,&imported,&cancel)?;
                        if let Some(proof)=opened{let _=evidence(root,"workspace-view-page",&proof);}
                        Ok(message)
                    },
                    Action::Review=>{
                        let review=s.workspace.review()?;
                        close_workspace(&mut s.workspace,peer,root)?;
                        review_task(s,review,root,policy,weak)?;
                        Ok(String::new())
                    },
                }
            })();
            let message=message.unwrap_or_else(|error|{
                let message=format!("工作区操作未完成：{error}");
                status(weak,message.clone());message
            });
            show_workspace(&s.workspace,weak,message,selection_only);
        }
        Command::PublicFilters(action)=>{
            s.public_filters.execute(action,peer,root,weak);
            s.render_dynamic_locations(weak);
        }
        Command::CommonExclusions(action, dialog) => {
            common_exclusions::execute(action, &mut s.common_exclusions, peer, data, root, policy, weak, dialog);
        }
        Command::ResolveStart(key,cancel,input,position)=>{
            let resolved=pending_start::execute(s,peer,data,root,policy,weak,&key,cancel,input,position);
            s.pending_start.publish(weak);
            if let Err(e)=resolved{
                let message=e.to_string();
                post(weak,move|ui|{
                    ui.set_start_pending_notice(message.clone().into());
                    ui.set_status(message.into());
                });
            }
        }
        Command::ConditionPicker(action)=>{
            if let Err(e)=blank_sessions::file_action(action,s,root,data,policy,peer,weak){
                let message=e.to_string();post(weak,move|ui|{ui.set_busy(false);ui.set_status(message.into());ui.invoke_focus_saved_menu();});
            }
        }
        Command::Blank(action)=>{
            if let Err(e)=blank_sessions::execute(action,s,root,policy,weak){status(weak,e.to_string());}
        }
        Command::SessionCheckpoint(mode,revision)=>s.sessions.checkpoint(mode,&revision,data,weak),
        Command::PortableSave(action)=>portable_workspace::save::execute(action,s,peer,weak),
        Command::Favorites(action)=>{
            search_favorites::execute(action,s,peer,root,data,policy,weak);
        }
        Command::OpenConditionFile(path)=>{
            if s.active.is_some(){return Ok(true);}
            match history_tasks::Review::load(|operation,payload|peer.call(operation,payload),root,policy,&path).and_then(|review|review_task(s,review,root,policy,weak)){
                Ok(())=>{},
                Err(e)=>status(weak,format!("未打开条件文件：{e}"))
            }
        }
        Command::SaveConditionFile(folder,name)=>{
            if s.active.is_some(){return Ok(true);}
            let result=s.review.as_ref().ok_or_else(||"请先审阅冻结条件".into()).and_then(|review|review.save(|operation,payload|peer.call(operation,payload),root,policy,&folder,&name));
            let message=match result{Ok(receipt)=>format!("条件文件已保存：{}",receipt["path"].as_str().unwrap_or("")),Err(e)=>format!("未保存条件文件：{e}")};
            post(weak,move|u|u.set_task_status(message.into()));
        }
        Command::ReviewCurrentForm(input) => {
            if s.active.is_some() || !s.conditions_valid { return Ok(true); }
            if s.result_scope.is_some() {
                status(weak, "结果范围不能保存为查找条件，请先选择具体位置。".into());
                return Ok(true);
            }
            let scope = match read_template_location(s, root, policy, &input, peer) {
                Ok(scope) => scope,
                Err(error) => { show_scan_location_error(weak, error); return Ok(true); }
            };
            let reviewed = capture_current_conditions(s,&input,&scope,peer,data,root,policy,weak)
                .and_then(|review| review_task(s, review, root, policy, weak));
            if let Err(e) = reviewed { status(weak, format!("无法保存当前条件：{e}")); }
        }
        Command::UseConditionForm(previous_input) => {
            if s.active.is_some() { return Ok(true); }
            let restored = s.review.as_ref().ok_or_else(|| "请先打开条件文件".into())
                .and_then(|review| review.editable(|op, payload| peer.call(op, payload), root, policy));
            match restored {
                Ok(form) => {
                    fill_condition_form(s,form,previous_input,root,policy,weak,"条件已填回本次表单，确认后可开始查找。");
                    let _ = evidence(root,"condition-form-filled",&json!({"settingsWritten":false}));
                }
                Err(e) => { let message=format!("未填回条件：{e}");post(weak,move|ui|ui.set_task_status(message.into())); }
            }
        }
        Command::RestorePreviousForm => {
            if s.active.is_some() { return Ok(true); }
            if let Some(previous)=s.previous_form.take() {
                s.scope=previous.scope;s.conditions=previous.conditions;s.conditions_valid=previous.valid;
                s.result_scope = previous.result_scope;
                s.dynamic_locations=previous.dynamic_locations;
                s.live_form=previous.live;
                s.index.invalidate_query(weak);
                s.render_dynamic_locations(weak);
                render_current_form(s,root,policy,weak,previous.input,"已返回原查找表单。");
                let _ = evidence(root,"condition-form-restored",&json!({"settingsWritten":false}));
            }
        }
        Command::AutoRefreshActive(request) => {
            if s.can_auto_refresh(&request.id, request.sequence) {
                let query = s.query.clone();
                let floor = s.auto_revision_floor.unwrap_or(s.page_revision);
                match read_fresh_result_page(peer,s,root,weak,query) {
                    Ok(()) => { s.failed_auto_boundary = None; s.auto_revision_floor = Some(floor); },
                    Err(error) => { s.failed_auto_boundary = Some(request.sequence); status(weak,format!("自动刷新结果未完成：{error}。原结果保留。")); }
                }
            }
        }
        Command::SelectResultGesture { revision, id, gesture, request } => {
            if !s.accepts_page(&revision) { return Ok(true); }
            let keep_preview = matches!(gesture, result_selection::Gesture::All);
            match s.selection.apply_gesture(&s.items, &id, gesture) {
                Ok(changed) => {
                    let target = if !keep_preview && s.selection.contains(&id) { Some(id) } else {
                        let current = s.preview_basis.as_ref().map(|basis| basis.item.as_str());
                        s.items.iter().filter(|item| s.selection.contains(&item.id))
                            .find(|item| Some(item.id.as_str()) == current)
                            .or_else(|| s.items.iter().find(|item| s.selection.contains(&item.id)))
                            .map(|item| item.id.clone())
                    };
                    let reason = if s.query.view() == "Issues" { target.as_ref().and_then(|id| s.items.iter().find(|item| &item.id == id))
                        .and_then(|item| item.issue_reason.as_ref()).map(|reason| format!("扫描记录：{reason}")) } else { None };
                    render_selection(s, weak, changed, None);
                    let reason_revision = revision.clone();
                    post(weak, move |ui| { if ui.get_result_gesture_request() == request && ui.get_page_revision().as_str() == reason_revision {
                        ui.set_issue_record_reason(reason.unwrap_or_default().into());
                    }});
                    if let Some(target) = target {
                        post(weak, move |ui| {
                            if ui.get_result_gesture_request() == request && ui.get_page_revision().as_str() == revision
                                && ui.get_selected().as_str() != target && ui.get_preview_result_request_item().as_str() != target
                            {
                                ui.invoke_schedule_result_preview(target.into());
                            }
                        });
                    }
                    if s.take_deferred_refresh() {
                        let query = s.query.clone();
                        if let Err(error) = read_fresh_result_page(peer,s,root,weak,query) {
                            status(weak,format!("未刷新结果：{error}。原结果保留。"));
                        }
                    }
                }
                Err(error) => status(weak, error.to_string()),
            }
        }
        Command::SelectResultContext { revision, id, request, preview } => {
            if !s.accepts_page(&revision) {
                render_selection(s, weak, false, Some(request));
                return Ok(true);
            }
            {
                match s.selection.select_context_row(&s.items, &id) {
                    Ok(changed) => {
                        let reason = if s.query.view() == "Issues" { s.items.iter().find(|item| item.id == id)
                            .and_then(|item| item.issue_reason.as_ref()).map(|reason| format!("扫描记录：{reason}")) } else { None };
                        render_selection(s, weak, changed, Some(request));
                        let reason_revision = revision.clone();
                        post(weak, move |ui| { if ui.get_result_menu_selection_request() == request && ui.get_page_revision().as_str() == reason_revision {
                            ui.set_issue_record_reason(reason.unwrap_or_default().into());
                        }});
                        if let Some(cancel) = preview {
                            // Let the row menu show the confirmed range during the source read.
                            let snapshot = result_thumbnails::Snapshot::capture(s, revision.clone()).ok();
                            if let Ok(mut page) = s.menu_shell_page.lock() {
                                page.thumbnail_scope = snapshot.map(|snapshot| (request, snapshot));
                            }
                            let outcome = show_result_preview(peer, s, root, weak, id, revision, PreviewOrigin::Result, cancel);
                            if let Ok(mut page) = s.menu_shell_page.lock() {
                                page.thumbnail_scope = None;
                            }
                            outcome?;
                        }
                    }
                    Err(e) => {
                        render_selection(s, weak, false, Some(request));
                        let message = e.to_string();
                        post(weak, move |ui| {
                            if ui.get_result_menu_selection_request() == request && ui.get_page_revision().as_str() == revision {
                                ui.set_status(message.into());
                            }
                        });
                    }
                }
            }
        }
        Command::ClearSelection(revision)=>{
            if s.accepts_page(&revision){
                let changed=s.selection.count()>0;s.selection.clear();render_selection(s,weak,changed,None);
                if s.take_deferred_refresh() {
                    let query=s.query.clone();
                    if let Err(error)=read_fresh_result_page(peer,s,root,weak,query){status(weak,format!("未刷新结果：{error}。原结果保留。"));}
                }
            }
        }
        Command::SelectedFileGroup(revision,forward)=>{
            if s.accepts_page(&revision) && s.active.is_none() && s.selection.change_group(forward) {
                render_selection(s,weak,true,None);
            }
        }
        Command::OpenJoint=>{
            if s.active.is_some()||!s.conditions_valid{return Ok(true);}
            match peer.call("ruleSnapshot",json!({})).and_then(rule_workspace::Joint::from_snapshot).and_then(|mut joint|{joint.restrict(data)?;Ok(joint)}){
                Ok(joint)=>{
                    render_joint(&joint,weak);s.joint=Some(joint);
                    post(weak,|u|{u.set_joint_relation(0);u.set_joint_content(false);u.set_joint_status("仅显示已启用规则；临时正文可单独加入。".into());u.set_section(9);});
                },
                Err(e)=>status(weak,format!("无法读取联合规则：{e}"))
            }
        }
        Command::JointChoice(id,checked)=>{
            if let Some(joint)=s.joint.as_mut(){
                if let Err(e)=joint.set(&id,checked){let message=e.to_string();post(weak,move|u|u.set_joint_status(message.into()));}
                render_joint(joint,weak);
            }
        }
        Command::Annotate(action,revision,cancel)=>{
            if s.active.is_some(){result_annotations::publish_error(weak,"请等待当前查找完成".into());return Ok(true);}
            if let result_annotations::Action::Open { recovery } = &action {
                let targets=if *recovery {Ok(Vec::new())}else if s.accepts_page(&revision){
                    s.selection.annotation_targets(s.job.as_deref().unwrap_or_default())
                }else if s.job.is_none()&&revision.is_empty(){Ok(Vec::new())}
                else{Err("结果已变化，请重新打开处理标记".into())};
                match targets {
                    Ok(targets)=>s.annotations.set_targets(s.job.clone(),targets),
                    Err(error)=>{result_annotations::publish_error(weak,error.to_string());return Ok(true);}
                }
            }
            s.annotations.run(action,peer,data,root,weak,&cancel);
            if let Ok(used)=result_annotations::was_used(data) {post(weak,move|u|{
                u.set_result_marks_used(used);
                u.set_result_annotation_generation(u.get_result_annotation_generation().wrapping_add(1));
            });}
        }
        Command::OpenExport(revision,advanced)=>{
            if !s.accepts_page(&revision){status(weak,"结果已变化，请重新选择".into());return Ok(true);}
            let directory=if policy.preview(){Ok(String::new())}else{
                result_export::qa_directory(root).map(|p|p.display().to_string())
            };
            let prepare = directory.and_then(|folder| {
                let job = s.job.as_ref().ok_or("当前没有可导出的任务")?;
                let frozen = peer.call("status", json!({"jobId":job}))?;
                let last_sequence=s.export_sequence(&revision,&frozen)?;
                let request = &frozen["request"];
                let has_body = |condition: &Value| condition.is_object() && condition["type"] != "FileHash";
                let report_available = has_body(&request["content"]) || request["selectedRules"].as_array().into_iter().flatten()
                    .any(|rule|rule["nameOnly"] != true && has_body(&rule["condition"]));
                Ok((folder, request["deferMatchCounts"] == true, report_available, last_sequence))
            });
            match prepare{
                Ok((folder, deferred, report_available, last_sequence))=>{
                    let visible=s.total.unwrap_or(0);
                    let outside=s.selection.count().saturating_sub(s.items.iter().filter(|item|s.selection.contains(&item.id)).count());
                    let scope=result_export_dialog::scope_labels(s.query.view(), visible, s.unfiltered_total,
                        s.selection.count(), outside, s.boundary.is_some_and(|boundary|boundary<last_sequence),
                        format!("{} · {} 项；跨页已选 {} 项",s.query.label(s.result_trial),visible,s.selection.count()));
                    let selected = i32::try_from(s.selection.count()).unwrap_or(i32::MAX);
                    let trial = s.result_trial;
                    let annotations_available = advanced || result_annotations::was_used(data).unwrap_or(false);
                    post(weak,move|u|u.invoke_present_result_export(revision.into(), scope, folder.into(), deferred, selected, advanced, trial, report_available, annotations_available));
                },
                Err(e)=>status(weak,format!("无法打开导出：{e}"))
            }
        }
        Command::ExportResults{revision,scope,standard,format,target,copy_options,mut report,report_captured_at,include_annotations,complete_counts,cancel}=>{
            use result_export::Target;
            let copying = matches!(target, Target::Clipboard);
            let result=(||->Result<(Value, Option<String>)>{
                require(s.accepts_page(&revision),"结果已变化，请重新选择")?;
                require(matches!(scope,0..=2),"未知导出范围")?;
                let job=s.job.as_ref().ok_or("缺少任务身份")?.clone();
                let boundary=s.boundary.ok_or("缺少结果快照")?;
                let reply=peer.call("status",json!({"jobId":job}))?;
                // The host may have appended rows since the dialog opened. Never widen the displayed boundary.
                s.export_sequence(&revision,&reply)?;
                require(!include_annotations||format.supports_annotations(),"当前格式不接收处理标记与备注")?;
                let query = match scope {
                    0 => s.query.clone(),
                    1 if standard => s.query.without_filters(),
                    _ => result_query::Query::default(),
                };
                let selected=match scope {
                    2 if standard=>Some(s.selection.export_snapshot(boundary)?),
                    2=>Some(s.selection.snapshot()?),
                    _=>None,
                };
                let annotation_boundary = if standard { s.query.mark_boundary() } else { query.mark_boundary() };
                let mut snapshot=result_export::Snapshot{job,boundary,query,ordered:None,selected,annotation_boundary,
                    total:match scope { 0=>s.total, 1 if standard=>s.unfiltered_total, _=>None }};
                if let Some(layout) = report.as_mut().filter(|layout| layout.standard) {
                    let captured_at = report_captured_at.ok_or("缺少报告范围捕获时间。")?;
                    let displayed_query = if scope == 2 { &s.query } else { &snapshot.query };
                    layout.origin = Some(result_report::origin_description(&snapshot, scope, displayed_query, &reply, captured_at)?);
                }
                snapshot.prepare_selection(data,&cancel,|request| {
                    if include_annotations {
                        result_annotations::page_with_sources(peer.call("pageAnnotationSources",request)?)
                    } else { peer.call("page",request) }
                })?;
                let mut last=Instant::now();
                let progress=|rows,total|{
                    if rows==total||last.elapsed()>=std::time::Duration::from_millis(150){
                        last=Instant::now();
                        post(weak,move|u|u.invoke_update_result_export(if copying { format!("正在复制…已处理 {rows} / {total} 项。") }
                            else { format!("已处理 {rows} / {total} 项，完成后统一保存。") }.into(), false));
                    }
                };
                let Target::File(target) = target else {
                    let mut text = String::new();
                    let receipt = if format.report() {
                        result_report::clipboard(&mut text,data,&snapshot,&reply["request"],format,report,&cancel,peer,progress)?
                    } else {
                        result_export::clipboard(&mut text,&snapshot,format,&cancel,include_annotations,&reply["request"],complete_counts,
                            |command, request| {
                                if command == result_recheck::COMMAND { peer.complete_result(request, &cancel) }
                                else { peer.call(command, request) }
                            }, progress)?
                    };
                    return Ok((receipt, Some(text)));
                };
                let destination=target.destination(root,policy,data,format)?;
                if destination.approved_identity().is_some() {
                    let roots=result_export::protection_roots(peer,&reply["request"],&cancel)?;
                    destination.protect_sources(&roots)?;
                }
                let receipt = if format.copies(){
                    let options=copy_options.ok_or("缺少文件副本选项。")?;
                    result_copies::export(destination,&snapshot,&reply["request"],root,policy,format,options,&cancel,peer,progress)
                }else if format.report(){
                    result_report::export(destination,&snapshot,&reply["request"],format,report,&cancel,peer,progress)
                }else{
                    result_export::export(destination,&snapshot,format,&cancel,include_annotations,&reply["request"],complete_counts,
                        |command, request| {
                            if command == result_recheck::COMMAND { peer.complete_result(request, &cancel) }
                            else { peer.call(command, request) }
                        }, progress)
                }?;
                Ok((receipt, None))
            })();
            if copying {
                let result = result.map_err(|error| error.to_string());
                post(weak, move |ui| {
                    let current = ui.get_ready() && ui.get_section() == 0 && ui.get_page_revision() == revision.as_str()
                        && ui.get_result_export_clipboard() && !ui.get_exit_pending() && !ui.get_exit_preparing();
                    let message = if !current || cancel.load(Ordering::Acquire) {
                        "已取消复制。".to_owned()
                    } else {
                        match result {
                            Ok((_, Some(text))) if text.is_empty() => "所选范围没有可复制的内容。".into(),
                            Ok((receipt, Some(text))) => match desktop_shell::copy_text(ui.window(), &text) {
                                Ok(()) => {
                                    let incomplete = receipt["incomplete"].as_u64().unwrap_or(0);
                                    match (format, incomplete) {
                                        (result_export::Format::Locations, _) => "已复制所选范围的显示位置。".into(),
                                        (result_export::Format::Csv, 0) => "已复制结果表格。".into(),
                                        (result_export::Format::Csv, n) => format!("已复制结果表格，{} 项命中次数未完整。", result_selection::format_count(n as usize)),
                                        (_, 0) => "已复制报告。".into(),
                                        (_, n) => format!("已复制报告，{} 项需要留意，详情见报告。", result_selection::format_count(n as usize)),
                                    }
                                }
                                Err(_) => "剪贴板暂不可用，请稍后重试。".into(),
                            },
                            Ok((_, None)) => "未能复制所选内容。".into(),
                            Err(error) => error,
                        }
                    };
                    ui.set_busy(false);
                    ui.invoke_update_result_export(message.into(), true);
                    if current { ui.invoke_focus_result_export(); }
                });
                return Ok(true);
            }
            let message=match result{
                Ok((receipt, _))=>{
                    let logged=evidence(root,"result-export-completed",&receipt).is_ok();
                    let path=receipt["path"].as_str().unwrap_or("");
                    let mut message = if standard && format.copies() {
                        let amount = |field| result_selection::format_count(receipt[field].as_u64().unwrap_or(0) as usize);
                        let skipped = if receipt["skipped"].as_u64().unwrap_or(0) > 0 {
                            format!("按父子项选项省略 {} 项。", amount("skipped"))
                        } else { String::new() };
                        if format.folder() {
                            format!("已保存 {} 个文件和 {} 个目录记录到 {path}。{skipped}映射见文件清单，目录未展开。", amount("files"), amount("directories"))
                        } else {
                            format!("ZIP 已保存：{} 个文件、{} 个目录记录。{skipped}文件夹未展开，映射见 ZIP 内清单。", amount("files"), amount("directories"))
                        }
                    } else {
                        let extra=if receipt["historicalReport"]==true{
                            format!("；核对 {} 处历史命中，{} 项需留意",receipt["hits"],receipt["incomplete"])
                        }else if receipt["fileCopies"]==true{
                            format!("；{} 个文件、{} 个目录项目，按选择省略 {} 项，{} 个文件仅有大小/时间核对",receipt["files"],receipt["directories"],receipt["skipped"],receipt["metadataOnly"])
                        }else{String::new()};
                        format!("已导出 {} 项（{} 页）：{path}{extra}",receipt["rows"],receipt["pages"])
                    };
                    if !logged { message.push_str("；验收记录写入失败"); }
                    message
                },
                Err(e)=>{
                    let _=evidence(root,"result-export-refused",&json!({"reason":e.to_string()}));
                    if standard && matches!(format, result_export::Format::Zip) && cancel.load(Ordering::Acquire)
                        && e.downcast_ref::<std::io::Error>().is_some_and(|error| error.kind() == std::io::ErrorKind::Interrupted) {
                        "已取消导出。".into()
                    } else { format!("导出未完成：{e}。已有文件和当前结果保留。") }
                }
            };
            post(weak,move|u|{u.invoke_update_result_export(message.clone().into(), true);u.set_status(message.into());});
        }
        Command::RecoverConditions(draft)=>{
            if s.active.is_some() || s.conditions_valid { return Ok(true); }
            let session=s.previous_form.is_some();
            let mut save_attempted = false;
            let result = scan_conditions::Conditions::parse_form(draft).and_then(|conditions| {
                conditions.validate_folder_expressions(|operation, request| peer.call(operation, request))?;
                if s.live_form.is_none() {
                    let mut scope = Confirmed { roots: vec![], recursive: true, excluded: policy.excluded()? };
                    scope.add_exclusions(search_scope::read_exclusions(peer, root, policy, &conditions.draft.excluded_locations)?)?;
                }
                let backup=if session { None } else { save_attempted = true; condition_settings::save(data,&conditions)? };
                Ok((conditions,backup))
            });
            match result{
                Ok((conditions,backup))=>{
                    s.conditions=conditions;s.conditions_valid=true;s.index.invalidate_query(weak);
                    let _ = evidence(root, "conditions-applied", &json!({"backupCreated":backup.is_some(),"settingsWritten":!session}));
                    post(weak,move|ui|{
                        ui.set_conditions_valid(true);
                        ui.set_scan_status("".into());
                        ui.set_status(if backup.is_some() { "已恢复查找条件，原坏配置已备份" }
                            else { "已重新确认查找条件" }.into());
                    });
                },
                Err(e)=>{
                    // If writing or readback is uncertain, require the
                    // currently confirmed durable configuration to match.
                    if save_attempted {s.conditions_valid=s.conditions_valid&&condition_settings::load(data).is_ok_and(|c|c==s.conditions);}
                    let valid=s.conditions_valid;let message=format!("未应用：{e}");
                    post(weak, move |ui| {
                        ui.set_conditions_valid(valid);
                        ui.set_scan_status(message.clone().into());
                        ui.set_status(message.into());
                    });
                }
            }
        }
        Command::OpenResultFilters(revision)=>{
            if !s.accepts_sort(&revision)||s.query.draft.view!=1 {status(weak,"请先确认当前结果".into());return Ok(true);}
            let draft=s.query.draft.clone();
            let roots=s.frozen_request.as_ref().and_then(|request|request["roots"].as_array())
                .map(|roots|roots.iter().filter_map(Value::as_str).map(str::to_owned).collect::<Vec<_>>()).unwrap_or_default();
            let rows=s.items.iter().filter_map(|item|item.filter_folder.as_deref().map(|folder|
                (folder,item.basis.display_path(),item.basis.is_directory()))).collect::<Vec<_>>();
            let folders=result_folder_suggestions::build(&roots,&rows,&draft.folders);
            post(weak,move|u|match set_result_draft(&u,&draft) {
                Ok(())=>{u.set_result_folder_suggestions(ModelRc::new(VecModel::from(folders.into_iter().map(SharedString::from).collect::<Vec<_>>() )));u.invoke_refresh_result_folder_case_hint();u.set_result_view_status("".into());u.invoke_show_result_filters();},
                Err(e)=>u.set_status(format!("无法打开结果筛选：{e}。原结果保留。").into()),
            });
        }
        Command::OpenResultView(revision)=>{
            if !s.accepts_sort(&revision){status(weak,"请先确认当前结果".into());return Ok(true);}
            let draft=s.query.draft.clone();
            post(weak,move|u|{match set_result_draft(&u,&draft){
                Ok(())=>{u.set_result_view_status("筛选和排序在完整结果快照上执行，不限于当前页。".into());u.set_section(7);},
                Err(e)=>u.set_status(format!("无法打开结果筛选：{e}。原结果保留。").into()),
            }});
        }
        Command::CaptureResultScope(kind, revision) => {
            if !s.accepts_page(&revision) {
                status(weak, "结果已刷新，请重新选择查找范围。".into());
                return Ok(true);
            }
            match result_scope::Draft::capture(kind, s, peer).map(result_scope::Snapshot::Draft)
                .and_then(|scope| Ok((scope.label()?, scope))) {
                Ok((label, scope)) => {
                    s.result_scope = Some(scope);
                    s.index.invalidate_query(weak);
                    post(weak, move |ui| {
                        ui.set_result_scope_label(label.into());
                        ui.invoke_schedule_task_hint();
                        ui.set_scope_input_error("".into());
                        if ui.get_scan_content_enabled() { ui.invoke_focus_body_field(0); }
                    });
                }
                Err(error) => status(weak, format!("未采用结果范围：{error}")),
            }
        }
        Command::ClearResultScope => {
            s.result_scope = None;
            s.index.invalidate_query(weak);
            post(weak, |ui| {
                ui.set_result_scope_label("".into());
                ui.invoke_schedule_task_hint();
                ui.set_scope_input_error("".into());
                ui.invoke_focus_scan_location();
            });
        }
        Command::DragResults { press, anchor, cancel } => {
            let ready = (|| -> Result<()> {
                require(!cancel.load(Ordering::Acquire) && s.accepts_page(&press.revision) &&
                    s.items.iter().filter(|row| s.selection.contains(&row.id)).map(|row| &row.id).eq(press.selected.iter()),
                    "结果已刷新，请重新选择文件。")?;
                if !s.selection.contains(&anchor) {
                    let changed = s.selection.apply_gesture(&s.items, &anchor, result_selection::Gesture::Single)?;
                    render_selection(s, weak, changed, None);
                }
                Ok(())
            })();
            if let Err(error) = ready {
                let message = if cancel.load(Ordering::Acquire) { "已取消拖出。".into() } else { error.to_string() };
                post(weak, move |ui| {
                    ui.set_result_file_copy_running(false);
                    ui.set_result_drag_running(false);
                    ui.set_status(message.into());
                });
            } else {
                result_clipboard::copy(s, result_clipboard::Action::Drag, false, press.revision, anchor,
                    root, policy, weak, peer, data, cancel, press.gesture);
            }
        }
        Command::CopyResult { action, all, revision, anchor, cancel, gesture } => {
            result_clipboard::copy(s, action, all, revision, anchor, root, policy, weak, peer, data, cancel, gesture);
        }
        Command::ChangeResultFolders { edit, action } => {
            let valid_revision = match &action {
                ResultFolderAction::Add { .. } => s.accepts_page(&edit.revision),
                ResultFolderAction::Remove(_) => s.accepts_sort(&edit.revision),
            };
            if !valid_revision||s.query.draft.view!=1{return Ok(true);}
            let result=(|| -> Result<()> {
                let mut draft=s.query.draft.clone();
                match action {
                    ResultFolderAction::Add { anchor, ids } => {
                        let items=s.selection.clipboard_items(&s.items,false)?;
                        require(ids.iter().any(|id|id==&anchor)&&items.iter().map(|item|&item.id).eq(&ids),
                            "结果选择已变化，请重新打开菜单。")?;
                        for item in items { draft.folders.push(item.filter_folder.as_ref().ok_or("结果的原文件夹无法确认。")?.clone()); }
                    }
                    ResultFolderAction::Remove(folder) => draft.folders.retain(|path|path!=&folder),
                }
                let mut query=result_query::Query::parse(draft)?;
                if query.draft.folders==s.query.draft.folders{return Ok(());}
                query.use_mark_boundary(s.query.mark_boundary());
                read_fresh_result_page(peer,s,root,weak,edit.apply(query)?)
            })();
            if let Err(error)=result{status(weak,format!("未更新文件夹筛选：{error}"));}
        }
        Command::ClearResultFilters(revision)=>{
            if !s.accepts_sort(&revision)||s.query.draft.view!=1 {status(weak,"结果已刷新，请重新选择。".into());return Ok(true);}
            let query=s.query.without_filters();
            match read_fresh_result_page(peer,s,root,weak,query) {
                Ok(())=>post(weak,|u|{u.set_result_quick_pending(false);u.set_result_quick_text("".into());u.set_result_type_entry("".into());u.set_result_folder_entry("".into());u.set_result_text_terms("".into());u.set_result_text_error("".into());u.set_result_range_error("".into());u.set_result_text_open(false);}),
                Err(error)=>status(weak,format!("未清除结果筛选：{error}。原结果保留。")),
            }
        }
        Command::ApplyResultQuick(text,revision,superseded)=>{
            let result=(|| -> Result<()> {
                if superseded.load(Ordering::Acquire) {return Ok(());}
                require(s.accepts_sort(&revision)&&s.query.draft.view==1,"结果已刷新，请重新输入筛选文字。")?;
                if text==s.query.draft.path {return Ok(());}
                let query=s.query.with_quick_text(text)?.fresh_result();
                let id=s.job.as_deref().ok_or("当前没有查找任务。")?;
                let page=prepare_result_page(peer,root,id,query,None,vec![None],Some(&superseded))?;
                commit_result_page(s,weak,page,None,Some(&superseded))
            })();
            let error=result.err().map(|e|e.to_string());
            post(weak,move|u|finish_quick_query(&u,&superseded,error));
        }
        Command::AddResultFolder(text,edit)=>{
            let result=(|| -> Result<()> {
                require(s.accepts_sort(&edit.revision)&&s.query.draft.view==1,"结果已刷新，请重新打开结果筛选。")?;
                let Some(mut path)=result_query::typed_folder(&text)? else {return Ok(());};
                let known=s.query.draft.folders.contains(&path)||s.items.iter().any(|item|item.filter_folder.as_deref()==Some(&path));
                if !known {
                    if let Some(resolved)=profile_copy::result_folder_spelling(Path::new(&path)).filter(|resolved|resolved!=&path) {
                        let job=s.job.as_ref().ok_or("当前任务不可用。")?;
                        let boundary=s.boundary.ok_or("结果边界不可用。")?;
                        let preview=peer.call("pagePreview",json!({"jobId":job,"boundary":boundary,"view":"All","pageSize":1,"folders":[path]}))?;
                        require(count(&preview,"boundary")?==boundary,"结果边界已变化，请重试。")?;
                        if preview["items"].as_array().ok_or("无法确认历史文件夹。")?.is_empty() {path=resolved;}
                    }
                }
                if !s.query.draft.folders.contains(&path) {
                    let mut draft=s.query.draft.clone();draft.folders.push(path);
                    let mut query=result_query::Query::parse(draft)?;query.use_mark_boundary(s.query.mark_boundary());
                    read_fresh_result_page(peer,s,root,weak,edit.apply(query)?)?;
                }
                Ok(())
            })();
            match result {
                Ok(())=>post(weak,|u|{u.set_result_folder_entry("".into());u.set_result_view_status("".into());}),
                Err(error)=>{let message=error.to_string();post(weak,move|u|u.set_result_view_status(message.into()));}
            }
        }
        Command::AddResultTypes(text,edit)=>{
            let result=(|| -> Result<()> {
                require(s.accepts_sort(&edit.revision)&&s.query.draft.view==1,"结果已刷新，请重新打开结果筛选。")?;
                require(s.frozen_request.as_ref().is_some_and(|request|request["target"]!="Folders"),"文件夹不按文件后缀筛选。")?;
                let query=s.query.add_types(&text)?;
                if query.type_filters()!=s.query.type_filters() {read_fresh_result_page(peer,s,root,weak,edit.apply(query)?)?;}
                Ok(())
            })();
            match result {
                Ok(())=>post(weak,|u|{u.set_result_type_entry("".into());u.set_result_view_status("".into());}),
                Err(error)=>{let message=error.to_string();post(weak,move|u|u.set_result_view_status(message.into()));}
            }
        }
        Command::RemoveResultType(value,edit)=>{
            if !s.accepts_sort(&edit.revision)||s.query.draft.view!=1{return Ok(true);}
            let result=s.query.remove_type(&value).and_then(|query|read_fresh_result_page(peer,s,root,weak,edit.apply(query)?));
            if let Err(error)=result {status(weak,format!("未移除文件类型筛选：{error}。原结果保留。"));}
        }
        Command::RemoveResultRangeTag(group,edit)=>{
            if !s.accepts_sort(&edit.revision)||s.query.draft.view!=1{return Ok(true);}
            let result=s.query.without_range_group(group).and_then(|query|read_fresh_result_page(peer,s,root,weak,edit.apply(query)?));
            if let Err(error)=result {status(weak,format!("未移除范围筛选：{error}。原结果保留。"));}
        }
        Command::ApplyResultRuleShortcut(row_id,id,edit)=>{
            let result=(|| -> Result<()> {
                require(s.accepts_page(&edit.revision)&&s.query.draft.view==1,"结果已刷新，请重新选择规则。")?;
                let request=s.frozen_request.as_ref().ok_or("冻结任务的查找条件暂不可用。")?;
                let choices=result_query::rule_choices(request,s.has_content_attribution)?;
                let row=s.items.iter().find(|row|row.id==row_id).ok_or("结果已刷新，请重新选择规则。")?;
                require(row.basis.matched_rule_choices(&choices).iter().any(|(key,_)|key==&id),"该结果的规则已变化，请重新选择。")?;
                if s.query.draft.advanced.rule_ids.contains(&id) { return Ok(()); }
                let mut draft=s.query.draft.clone();
                draft.advanced.rule_ids.push(id);
                let mut query=result_query::Query::parse(draft)?;
                query.use_mark_boundary(s.query.mark_boundary());
                read_fresh_result_page(peer,s,root,weak,edit.apply(query)?)?;
                Ok(())
            })();
            if let Err(error)=result { status(weak,format!("未更新规则筛选：{error}。原结果保留。")); }
        }
        Command::SetResultRuleFilter(id,checked,edit)=>{
            let result=(|| -> Result<()> {
                require(s.accepts_sort(&edit.revision)&&s.query.draft.view==1,"结果已刷新，请重新打开结果筛选。")?;
                let request=s.frozen_request.as_ref().ok_or("冻结任务的查找条件暂不可用。")?;
                require(result_query::rule_choices(request,s.has_content_attribution)?.iter().any(|(key,_)|key==&id),"规则已变化，请重新打开结果筛选。")?;
                let mut draft=s.query.draft.clone();
                draft.advanced.rule_ids.retain(|key|key!=&id);
                if checked {draft.advanced.rule_ids.push(id);}
                let mut query=result_query::Query::parse(draft)?;
                query.use_mark_boundary(s.query.mark_boundary());
                if query!=s.query {read_fresh_result_page(peer,s,root,weak,edit.apply(query)?)?;}
                Ok(())
            })();
            if let Err(error)=result {
                let options=s.frozen_request.as_ref().and_then(|request|result_query::rule_choices(request,s.has_content_attribution).ok()).unwrap_or_default()
                    .into_iter().map(|(id,name)|ResultRuleChoice {checked:s.query.draft.advanced.rule_ids.contains(&id),id:id.into(),name:name.into()}).collect::<Vec<_>>();
                let message=format!("未更新规则筛选：{error}。原结果保留。");
                post(weak,move|u|{u.set_result_rule_options(ModelRc::new(VecModel::from(options)));u.set_result_view_status(message.clone().into());u.set_status(message.into());});
            }
        }
        Command::AddResultTextFilter(field,relation,text,edit)=>{
            if !s.accepts_sort(&edit.revision)||s.query.draft.view!=1{return Ok(true);}
            let result=(|| -> Result<()> {
                let filter=result_query::TextFilter::from_input(field,relation,&text)?;
                let mut draft=s.query.draft.clone();
                let mut duplicate=draft.advanced.text_filters.iter().any(|existing|existing.equivalent_ascii(&filter));
                if !duplicate && !draft.advanced.text_filters.is_empty() {
                    let job=s.job.as_deref().ok_or("当前任务不可用。")?;
                    let seed=result_scope::text_filter_seed(peer,job,&filter)?;
                    for existing in &draft.advanced.text_filters {
                        if existing.field==filter.field && existing.relation==filter.relation &&
                            result_scope::text_filter_seed(peer,job,existing)?==seed {duplicate=true;break;}
                    }
                }
                if !duplicate {
                    draft.advanced.text_filters.push(filter);
                    let mut query=result_query::Query::parse(draft)?;
                    query.use_mark_boundary(s.query.mark_boundary());
                    read_fresh_result_page(peer,s,root,weak,edit.apply(query)?)?;
                }
                Ok(())
            })();
            match result {
                Ok(())=>post(weak,|u|{u.set_result_text_terms("".into());u.set_result_text_error("".into());}),
                Err(e)=>{let message=format!("{e}");post(weak,move|u|u.set_result_text_error(message.into()));},
            }
        }
        Command::RemoveResultTextFilter(index,edit)=>{
            if !s.accepts_sort(&edit.revision)||s.query.draft.view!=1{return Ok(true);}
            let mut draft=s.query.draft.clone();
            if index>=draft.advanced.text_filters.len(){return Ok(true);}
            draft.advanced.text_filters.remove(index);
            let result=result_query::Query::parse(draft).and_then(|mut query|{
                query.use_mark_boundary(s.query.mark_boundary());
                read_fresh_result_page(peer,s,root,weak,edit.apply(query)?)
            });
            if let Err(error)=result {status(weak,format!("未移除文字筛选：{error}。原结果保留。"));}
        }
        Command::SetResultMarkFilter(index,checked,edit)=>{
            let result=(|| -> Result<()> {
                require(s.accepts_sort(&edit.revision),"结果已刷新，请重新选择标记筛选。")?;
                let mut draft=s.query.draft.clone();
                if index == -1 {draft.marks=[false;4];}
                else {let index=usize::try_from(index).ok().filter(|i|*i<4).ok_or("标记筛选无效。")?;draft.marks[index]=checked;}
                let query=result_query::Query::parse(draft)?;
                if query != s.query {read_fresh_result_page(peer,s,root,weak,edit.apply(query)?)?;}
                Ok(())
            })();
            if let Err(error)=result {
                let marks=s.query.draft.marks;let message=format!("未更新标记筛选：{error}。原结果保留。");
                post(weak,move|u|{u.set_filter_mark_none(marks[0]);u.set_filter_mark_todo(marks[1]);u.set_filter_mark_reviewed(marks[2]);u.set_filter_mark_irrelevant(marks[3]);u.set_status(message.into());});
            }
        }
        Command::ApplyResultView(draft,clear_filters,revision)=>{
            if !s.accepts_sort(&revision)||draft.view!=s.query.draft.view{status(weak,"结果已刷新，请重新打开结果设置".into());return Ok(true);}
            let result=s.query.with_view_draft(draft,clear_filters).and_then(|query|{
                read_fresh_result_page(peer,s,root,weak,query)
            });
            match result{
                Ok(())=>post(weak,|u|{u.set_section(0);u.set_compact_pane(0);u.set_status("已应用结果筛选与排序".into());}),
                Err(e)=>{let message=format!("未应用筛选：{e}。原结果保留。");post(weak,move|u|u.set_result_view_status(message.into()));}
            }
        }
        Command::ApplyResultRange(input,edit)=>{
            if !s.accepts_sort(&edit.revision)||s.query.draft.view!=1 {
                status(weak,"结果已刷新，请重新打开结果筛选".into()); return Ok(true);
            }
            let query=match s.query.with_range(input).and_then(|query|edit.apply(query)) {
                Ok(query)=>query,
                Err(error)=>{let message=error.to_string();post(weak,move|u|u.set_result_range_error(message.into()));return Ok(true);}
            };
            let result=(|| {
                if query==s.query { return Ok(()); }
                read_fresh_result_page(peer,s,root,weak,query)
            })();
            match result {
                Ok(())=>post(weak,|u|{u.set_result_range_error("".into());u.invoke_close_result_filters();u.set_section(0);u.set_compact_pane(0);u.set_status("已应用结果范围筛选".into());}),
                Err(e)=>{let message=format!("未应用范围：{e}。原结果保留。");post(weak,move|u|u.set_result_view_status(message.into()));}
            }
        }
        Command::SwitchResultView(view,edit)=>{
            if !s.accepts_issue_context(&edit.revision){
                status(weak,"结果已刷新，请重新选择".into());
                return Ok(true);
            }
            if view==s.query.draft.view{return Ok(true);}
            if !(match view { 0 => s.result_trial, 1 | 2 => true, 3 => s.result_has_issues, _ => false }) {
                status(weak,"当前任务没有此结果范围".into());
                return Ok(true);
            }
            let mut draft=s.query.draft.clone();
            draft.view=view;
            if view != 3 { draft.issue_group = None; }
            let mut query=result_query::Query::parse(draft)?;
            query.use_mark_boundary(s.query.mark_boundary());
            match edit.apply(query).and_then(|query|read_fresh_result_page(peer,s,root,weak,query)){
                Ok(())=>post(weak,|u|u.set_compact_pane(0)),
                Err(e)=>status(weak,format!("未切换结果范围：{e}。原结果保留。")),
            }
        }
        Command::OpenIssueGroups(revision) => {
            let result = (|| -> Result<_> {
                require(s.accepts_issue_context(&revision), "结果已刷新，请重新查看读取状态。")?;
                let job = s.job.clone().ok_or("缺少当前任务。")?;
                let current = peer.call("status", json!({"jobId":job}))?;
                require(current["id"] == job && s.job_started.as_ref().is_none_or(|started| current["started"] == *started), "任务身份已变化。")?;
                let boundary = count(&current, "lastSequence")?; let issues = count(&current, "issues")?;
                require(issues > 0, "当前任务没有有问题的项目。")?;
                let response = peer.call("issueGroups", json!({"jobId":job,"boundary":boundary}))?;
                let counts = issue_groups::Counts::parse(&response, &job, boundary, issues)?;
                let confirmed = peer.call("status", json!({"jobId":job}))?;
                require(confirmed["id"] == job && confirmed["started"] == current["started"] && count(&confirmed,"lastSequence")? == boundary && count(&confirmed,"issues")? == issues,
                    "扫描结果已更新，请重新查看读取状态。")?;
                Ok((job, boundary, counts))
            })();
            match result {
                Ok((job, boundary, counts)) => {
                    let labels = counts.values.iter().map(|value| SharedString::from(grouped_count(*value))).collect::<Vec<_>>();
                    let enabled = counts.values.iter().map(|value| *value > 0).collect::<Vec<_>>();
                    s.issue_groups = Some(issue_groups::Snapshot {job, boundary, revision:revision.clone(), counts});
                    post(weak, move |ui| { if ui.get_page_revision().as_str() == revision && ui.get_section() == 0 {
                        ui.set_issue_group_counts(ModelRc::new(VecModel::from(labels)));ui.set_issue_group_enabled(ModelRc::new(VecModel::from(enabled)));
                        ui.set_issue_groups_menu_request(ui.get_issue_groups_menu_request().wrapping_add(1));
                    }});
                }
                Err(error) => status(weak, format!("无法读取问题分类：{error}")),
            }
        }
        Command::SelectIssueGroup(group,revision,from_menu) => {
            let result = (|| -> Result<()> {
                require(s.accepts_issue_context(&revision) && group <= 8, "结果已刷新，请重新选择读取状态。")?;
                let job = s.job.clone().ok_or("缺少当前任务。")?;
                let current = peer.call("status", json!({"jobId":job}))?;
                require(current["id"] == job && s.job_started.as_ref().is_none_or(|started| current["started"] == *started), "任务身份已变化。")?;
                let boundary = count(&current,"lastSequence")?;
                if from_menu {
                    let snapshot = s.issue_groups.as_ref().ok_or("请重新查看读取状态。")?;
                    require(group > 0 && snapshot.job == job && snapshot.revision == revision && snapshot.boundary == boundary && snapshot.counts.values[(group - 1) as usize] > 0,
                        "扫描结果已更新，请重新查看读取状态。")?;
                }
                let mut draft = s.query.draft.clone();draft.view = 3;draft.issue_group = (group > 0).then_some(group);
                let query = result_query::Query::parse(draft)?.fresh_result();
                read_page_at(peer,s,root,weak,query,Some(boundary),vec![None])?;
                s.issue_groups = None;
                Ok(())
            })();
            if let Err(error) = result { status(weak, format!("未切换读取状态：{error}")); }
        }
        Command::OpenScanSummary(revision) => {
            if !s.accepts_page(&revision) { return Ok(true); }
            let Some(id) = s.job.clone() else { return Ok(true); };
            let result = (|| -> Result<_> {
                let job = peer.call("status", json!({"jobId":id}))?;
                require(job["id"] == id && s.job_started.as_ref().is_none_or(|started| job["started"] == *started), "任务身份已变化")?;
                format_scan_summary(&job)
            })().map_err(|error| error.to_string());
            post(weak, move |u| {
                if u.get_page_revision().as_str() != revision || u.get_section() != 0 { return; }
                match result {
                    Ok((progress, counts, hint, issues, details)) => { u.set_scan_summary_progress(progress.into()); u.set_scan_summary_counts(counts.into()); u.set_scan_summary_hint(hint.into()); u.set_scan_summary_issues(issues); u.set_scan_summary_details(details.into()); }
                    Err(error) => { u.set_scan_summary_progress("无法读取扫描摘要".into()); u.set_scan_summary_counts("".into()); u.set_scan_summary_hint(error.into()); u.set_scan_summary_issues(false); u.set_scan_summary_details("".into()); }
                }
            });
        }
        Command::SortResultColumn(sort, revision, quick) => {
            let result=(|| -> Result<()> {
                require(s.accepts_sort(&revision),"结果已刷新，请重新排序。")?;
                let query=s.query.sorted(sort,quick)?;
                read_fresh_result_page(peer,s,root,weak,query)
            })();
            if let Err(error)=&result {status(weak,format!("未排序：{error}。原结果保留。"));}
            let failed=result.is_err();
            post(weak,move|u|{
                u.set_result_quick_in_flight(false);
                u.set_result_quick_failed(failed && u.get_result_quick_dirty() && !u.get_result_quick_pending());
            });
        }
        Command::RefreshPage(revision)=>{
            if !s.accepts_page(&revision){status(weak,"结果已刷新，请重新选择".into());return Ok(true);}
            let query=s.query.clone();
            match read_fresh_result_page(peer,s,root,weak,query){
                Ok(())=>status(weak,"已读取最新结果范围".into()),
                Err(e)=>status(weak,format!("刷新未完成：{e}。原结果保留。"))
            }
        }
        Command::CopyData(name)=>{
            if !profiles||s.active.is_some(){status(weak,"当前不能复制数据空间".into());return Ok(true);}
            let plan=match data_location::CopyPlan::inspect(root,data,&name){
                Ok(plan)=>plan,
                Err(e)=>{
                    let message=format!("未开始复制：{e}");
                    evidence(root,"data-copy-rejected",&json!({"reason":message,"hostClosed":false}))?;
                    post(weak,move|u|{u.set_data_copy_confirm(false);u.set_data_status(message.into());});
                    return Ok(true);
                }
            };
            evidence(root,"data-copy-confirmed",&json!({"source":data,"selection":name}))?;
            post(weak,|u|{u.set_data_copy_confirm(false);u.set_data_status("正在等待后台正常退出…".into());});
            let receipt=peer.close(data)?;
            std::fs::write(root.join("desktop-exit.json"),serde_json::to_vec_pretty(&receipt)?)?;
            post(weak,|u|{u.set_ready(false);u.set_data_status("后台已退出，正在复制和校验数据。请勿关闭软件。".into());});
            let mut last=Instant::now();
            let outcome=plan.run(|count,bytes|{
                if last.elapsed()>=std::time::Duration::from_millis(200){
                    last=Instant::now();
                    post(weak,move|u|u.set_data_status(format!("已复制 {count} 个文件 · {} MiB，随后复核完整性",bytes/(1024*1024)).into()));
                }
            });
            match outcome{
                Ok(receipt)=>{
                    let logged=evidence(root,"data-copy-completed",&receipt).is_ok();
                    let target=receipt["target"].as_str().unwrap_or("").to_owned();
                    let files=receipt["files"].as_u64().unwrap_or(0);
                    let bytes=receipt["bytes"].as_u64().unwrap_or(0);
                    post(weak,move|u|{
                        u.set_data_next_path(target.into());u.set_data_next_label(name.into());
                        u.set_data_status(format!("复制完成：{files} 个文件，{bytes} 字节。原数据保留。重新打开后验证新位置，成功才生效。{}",
                            if logged{""}else{"（验收记录写入失败）"}).into());
                        u.set_status("后台已正常退出，数据复制完成".into());u.set_busy(false);
                    });
                }
                Err(e)=>{
                    let message=format!("复制未完成：{e}。原数据保留；请核对下次启动位置后重开。");
                    let _=evidence(root,"data-copy-failed",&json!({"reason":message,"hostClosed":true}));
                    post(weak,move|u|{u.set_data_status(message.into());u.set_status("后台已退出，复制未完成".into());u.set_busy(false);});
                }
            }
            // The Host has exited; no further business requests may run.
            return Ok(false);
        }
        Command::SelectData(name)=>{
            if !profiles||s.active.is_some(){status(weak,"当前不能更改数据位置".into());return Ok(true);}
            let result=data_location::Selection::from_input(&name).and_then(|selection|selection.select(root).map(|path|(selection,path)));
            match result{
                Ok((selection,path))=>{
                    let current=path==data;
                    evidence(root,"data-location-selected",&json!({"current":data,"next":path,"selection":selection.label(),"restartRequired":!current}))?;
                    let label=selection.label().to_owned();let display=path.display().to_string();
                    post(weak,move|u|{
                        u.set_data_next_label(label.clone().into());u.set_data_draft_label(label.into());u.set_data_next_path(display.into());
                        u.set_data_status(if current{"下次启动仍使用当前数据位置".into()}else{"已保存。正常退出后，下次启动使用新位置；当前任务和旧数据不变。".into()});
                    });
                },
                Err(e)=>{
                    let message=format!("未更改数据位置：{e}");
                    evidence(root,"data-location-rejected",&json!({"reason":message}))?;
                    post(weak,move|u|u.set_data_status(message.into()));
                }
            }
        }
        Command::StageDroppedScope(paths,existing,recursive,section)=>{
            let result=(|| -> Result<Vec<PathBuf>> {
                require(s.active.is_none()&&s.live_form.is_none(),"请先完成查找或退出动态范围")?;
                let input=search_scope::drop_draft(&existing,&paths)?;
                let scope=search_scope::from_scan_draft(root,&input,recursive,policy,peer)?;
                Ok(scope.confirmed(root,policy)?.roots)
            })();
            match result {
                Ok(roots)=>{
                    evidence(root,"scope-drop-staged",&json!({"roots":roots,"received":paths.len(),"includeSubfolders":recursive}))?;
                    let draft=search_scope::draft_text(&roots);
                    post(weak,move|ui|{
                        if ui.get_section()!=section{return;}
                        if section == 4 {
                            ui.set_scope_draft_path(draft.into());
                            ui.set_scope_draft_recursive(recursive);
                            ui.set_scope_status("已带入位置，请核对后应用".into());
                        } else {
                            ui.invoke_replace_scan_location(draft.into());
                            ui.set_scope_input_error("".into());
                            ui.set_status("位置已带入，点击开始查找。".into());
                        }
                    });
                },
                Err(error)=>{
                    let message=format!("未带入查找位置：{error}");
                    evidence(root,"scope-drop-rejected",&json!({"reason":message,"received":paths.len()}))?;
                    post(weak,move|ui|{ui.set_scope_status(message.clone().into());ui.set_status(message.into());});
                },
            }
        }
        Command::RecentInputs { kind, clear } => {
            if s.pending_start.blocked() || (matches!(kind, recent_inputs::Kind::Location) && s.live_form.is_some()) {
                return Ok(true);
            }
            let label = kind.label();
            if clear {
                match recent_inputs::clear(data, kind) {
                    Ok(()) => status(weak, format!("已清除{label}。")),
                    Err(error) => status(weak, format!("未清除{label}：{error}")),
                }
            } else {
                match recent_inputs::load_list(data, kind) {
                    Ok(values) => {
                        let rows = values.into_iter().map(|key| Row {
                            name: recent_inputs::label(&key).into(), key: key.into(), detail: "".into(), badge: "".into(),
                        }).collect::<Vec<_>>();
                        post(weak, move |ui| {
                            let rows = ModelRc::new(VecModel::from(rows));
                            match kind {
                                recent_inputs::Kind::Location => {
                                    ui.set_scan_recent_locations(rows);
                                    ui.invoke_show_recent_location_menu();
                                }
                                recent_inputs::Kind::Name => {
                                    ui.set_scan_recent_names(rows);
                                    ui.invoke_show_recent_name_menu();
                                }
                                recent_inputs::Kind::Word => {
                                    ui.set_scan_recent_words(rows);
                                    ui.invoke_show_recent_word_menu();
                                }
                            }
                        });
                    }
                    Err(error) => status(weak, format!("无法读取{label}：{error}")),
                }
            }
        }
        Command::NameCondition(action) => temporary_name::execute(action, peer, data, root, policy, weak),
        Command::ReadBodySource(read) => temporary_sources::execute(read, peer, root, policy, weak),
        Command::AppendScanLocations { draft, paths } => {
            if s.pending_start.blocked() || s.live_form.is_some() { return Ok(true); }
            let recursive = s.scope.as_ref().is_none_or(|scope| scope.recursive);
            let result = search_scope::append_locations(&draft, &paths).and_then(|next| {
                search_scope::from_scan_draft(root, &next, recursive, policy, peer)?;
                Ok(next)
            });
            match result {
                Ok(next) => {
                    let already_searched = s.job.is_some();
                    post(weak, move |ui| {
                        if ui.get_section() != 0 || ui.get_scope_input() != draft || ui.get_exit_pending() { return; }
                        if next != draft {
                            ui.invoke_replace_scan_location(next.into());
                            ui.set_scope_input_error("".into());
                            ui.set_status(if already_searched { "位置已带入，下次查找生效。" } else { "位置已带入，点击开始查找。" }.into());
                        }
                        ui.invoke_focus_location_picker(true);
                    });
                }
                Err(error) => show_scan_location_error(weak, error),
            }
        }
        Command::PreviewScanLocations(input) => {
            if s.live_form.is_some() { return Ok(true); }
            let draft = input.locations().to_owned();
            if s.may_read_dynamic_locations() {
                let preview = (|| -> Result<String> {
                    let (_, scope) = read_scan_location(s, root, policy, &input, peer)?;
                    let request = input.conditions(input.body.enabled)?.location_request(&scope);
                    let request = if s.previous_form.is_none() { common_exclusions::apply(&s.common_exclusions, request)? } else { request };
                    let resolved = s.dynamic_locations.prepare(peer, request, root, policy, &s.location_cancel, weak, true, s.previous_form.is_none())?;
                    dynamic_locations::preview_text(&resolved, &policy.excluded()?)
                })();
                match preview {
                    Ok(text) => post(weak, move |ui| {
                        if ui.get_section() == 0 && ui.get_scope_input() == draft && !ui.get_exit_pending() {
                            ui.invoke_present_dynamic_preview(text.into());
                        }
                    }),
                    Err(error) => status(weak, format!("未展开动态位置：{error}")),
                }
                return Ok(true);
            }
            if s.pending_start.blocked() { return Ok(true); }
            let preview = if draft.trim().is_empty() {
                location_preview::read(peer, root, policy, None, None)
            } else {
                read_scan_location(s, root, policy, &input, peer).and_then(|(_, scope)| {
                    location_preview::read(peer, root, policy, Some(scope), s.previous_form.is_none().then_some(&s.common_exclusions))
                })
            };
            match preview {
                Ok((included, excluded)) => {
                    post(weak, move |ui| {
                        if ui.get_section() == 0 && ui.get_scope_input() == draft && !ui.get_exit_pending() {
                            ui.invoke_present_location_preview(location_preview::rows(included), location_preview::rows(excluded));
                        }
                    });
                }
                Err(error) => show_scan_location_error(weak, error),
            }
        }
        Command::DynamicLocations(action) => {
            if s.live_form.is_some() { return Ok(true); }
            match s.dynamic_locations.apply(action, root, policy) {
                Ok(message) => {
                    s.render_dynamic_locations(weak);
                    s.index.invalidate_query(weak);
                    if let Some(message) = message { status(weak, message.into()); }
                }
                Err(error) => status(weak, format!("未更改动态清单：{error}")),
            }
            post(weak, |ui| if ui.get_section() == 0 { ui.invoke_focus_location_picker(true); });
        }
        Command::SegmentedLocations(action) => segmented_locations::execute(action, s, peer, root, policy, weak),
        Command::MixedLocations(action) => mixed_locations::execute(action, s, peer, root, policy, weak),
        Command::LocationLists(action) => location_lists::execute(action, s, peer, root, policy, weak),
        Command::ApplyScope(path,recursive)=>{
            if s.pending_start.blocked(){status(weak,"请先确认上次查找的准备状态。".into());return Ok(true);}
            if s.live_form.is_some(){status(weak,"请先恢复原查找表单，再选择固定位置".into());return Ok(true);}
            let session=s.previous_form.is_some();
            let result=(||->Result<(Scope,Vec<PathBuf>)>{
                let scope=search_scope::from_scan_draft(root,&path,recursive,policy,peer)?;
                let checked=scope.confirmed(root,policy)?;
                if !session {scope.save_for(root,data,policy)?;}
                Ok((scope,checked.roots))
            })();
            match result{
                Ok((scope,paths))=>{
                    s.scope=Some(scope);s.index.invalidate_query(weak);
                    s.result_scope = None;
                    if !session { s.scope_needs_write = false; }
                    evidence(root,"scope-applied",&json!({"path":paths.first(),"roots":paths,"includeSubfolders":recursive,"settingsWritten":!session}))?;
                    let summary=search_scope::summary(&paths);let draft=search_scope::draft_text(&paths);
                    post(weak,move|u|{u.set_result_scope_label("".into());u.invoke_schedule_task_hint();u.set_source_path(summary.into());u.invoke_replace_scan_location(draft.clone().into());u.set_scope_input_error("".into());u.set_scope_saved_paths(draft.clone().into());u.set_scope_draft_path(draft.into());u.set_scope_recursive(recursive);
                        u.set_scope_draft_recursive(recursive);u.set_scope_valid(true);u.set_scope_status(if session{"位置已应用到本次表单".into()}else{"查找位置已保存".into()});
                        u.set_section(u.get_scope_return_section());u.set_status(if session{"位置已应用到本次表单".into()}else{"已应用查找位置；原有历史和索引定义保持不变".into()});});
                }
                Err(e)=>{
                    // Invalid input is not an uncertain Host mutation.
                    let message=format!("未应用查找位置：{e}");
                    evidence(root,"scope-rejected",&json!({"reason":message}))?;
                    post(weak,move|u|u.set_scope_status(message.into()));
                }
            }
        }
        Command::ParseCache(work) => work.run(peer, data, weak),
        Command::InputIndex(work) => work.run(s, peer, root, policy, weak),
        Command::Snapshot(action, dialog) => {
            if s.active.is_none() {
                s.index.snapshot(action, dialog, peer, root, policy, weak);
                input_index::publish_catalog(&mut s.index, weak);
            }
        }
        Command::BuildIndex(draft) => {
            index_manager::create(draft, s, peer, root, policy, weak)?;
            input_index::publish_catalog(&mut s.index, weak);
        }
        Command::Index(action, input) => {
            if s.active.is_some() {
                if matches!(action, index_workspace::Action::Choose) {
                    input_index::publish_catalog(&mut s.index, weak);
                }
                return Ok(true);
            }
            let (scope, conditions) = if let Some(input) = input {
                if s.live_form.is_some() { status(weak, "动态位置请使用开始查找".into()); return Ok(true); }
                if !s.conditions_valid { status(weak, "请先重新确认查找条件".into()); return Ok(true); }
                let Some(mut scope) = confirmed_scope(s.scope.as_ref(), root, policy, weak) else { return Ok(true) };
                scope.recursive = input.recursive;
                let exclusions = search_scope::read_exclusions(peer, root, policy, &input.advanced.excluded_locations);
                if let Err(error) = exclusions.and_then(|paths| scope.add_exclusions(paths)) {
                    show_scan_location_error(weak, error);
                    return Ok(true);
                }
                let query = matches!(&action, index_workspace::Action::Query { .. });
                match input.conditions(query) {
                    Ok(conditions) => (Some(scope), conditions),
                    Err(error) => {
                        let message = format!("请检查查找条件：{error}");
                        post(weak, move |ui| {
                            if query { ui.set_index_query_status(message.into()); }
                            else { ui.set_index_status(message.into()); }
                        });
                        return Ok(true);
                    }
                }
            } else {
                (None, s.conditions.clone())
            };
            s.index.execute(action,peer,root,weak,scope.as_ref(),&conditions,s.previous_form.is_none().then_some((policy,&s.common_exclusions)))?;
            input_index::publish_catalog(&mut s.index, weak);
        }
        cmd @ (Command::Start(..)|Command::StartSaved(..)|Command::StartTrial(..)|Command::StartJoint(..)|Command::StartReplay)=>{
            if let Command::Start(_,Some((id,time)))=&cmd{
                if s.job.as_ref()!=Some(id)||s.job_started.as_ref()!=Some(time)||
                    !s.active.as_ref().is_some_and(|a|a.id==*id && !a.phase.terminal()){
                    status(weak,"当前查找已变化，请重新打开菜单。".into());return Ok(true);
                }
            }else if s.active.is_some(){status(weak,"请先完成或停止当前任务".into());return Ok(true);}
            if s.pending_start.blocked(){status(weak,"还有一次扫描尚未确认，请先确认状态。".into());return Ok(true);}
            let trial_rule = if let Command::StartTrial(_, form) = &cmd {
                let prepared = (|| -> Result<_> {
                    let rule = s.rules.trial_current(form.as_ref().clone(), peer.call("ruleSnapshot", json!({}))?)
                        .inspect_err(|error| s.rules.show_trial_input_error(error.as_ref(), weak))?;
                    rule_organization::ensure_editor_enabled(disabled_edit.as_deref(),std::slice::from_ref(&rule))?;
                    drop(rule_organization::guard_enabled(data, std::slice::from_ref(&rule))?);
                    let row = scan_rules::Selection::trial_row(&rule)?;
                    Ok((rule, row))
                })();
                let (rule, row) = match prepared {
                    Ok(value) => value,
                    Err(error) => {
                        status(weak, format!("未开始查找：{error}"));
                        return Ok(true);
                    }
                };
                post(weak, move |ui| {
                    scan_rules::Selection::select_trial(&ui, row);
                    ui.set_rule_trial_origin(ui.get_rule_id());
                    ui.set_section(0);
                });
                Some(rule)
            } else { None };
            if !s.conditions_valid{status(weak,"请先重新确认查找条件".into());return Ok(true);}
            let input = match &cmd {
                Command::Start(input,_) | Command::StartSaved(input) | Command::StartTrial(input, _) | Command::StartJoint(input, _, _) => Some(input),
                _ => None,
            };
            let start_form = match &cmd { Command::Start(input,_) => Some(input.clone()), _ => None };
            let stamped = SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
            let key = format!("rust-ui-{}-{stamped}", std::process::id());
            let result_scope = s.result_scope.as_ref().filter(|_| input.is_some());
            let (new_scope, scope) = if let Some(input) = input {
                let location = if result_scope.is_some() {
                    (|| -> Result<_> {
                        require(!s.dynamic_locations.enabled() && s.live_form.is_none(), "结果内查找不能同时展开磁盘位置。")?;
                        let mut scope = Confirmed { roots: Vec::new(), recursive: false, excluded: policy.excluded()? };
                        scope.add_exclusions(search_scope::read_exclusions(peer, root, policy, &input.advanced.excluded_locations)?)?;
                        Ok((None, scope))
                    })()
                } else {
                    read_scan_location(s, root, policy, input, peer)
                };
                match location {
                    Ok((new_scope, confirmed)) => (new_scope, Some(confirmed)),
                    Err(error) => { show_scan_location_error(weak, error); return Ok(true); }
                }
            } else {
                (None, None)
            };
            let form_start=!matches!(&cmd,Command::StartReplay);
            let start_kind=match &cmd{Command::StartSaved(..)=>"saved",Command::StartTrial(..)=>"trial",Command::StartJoint(..)=>"joint",Command::StartReplay=>"replay",_=>"ordinary"};
            let candidate:Result<(Value,Value)>=match cmd{
                Command::Start(input,_)=>{
                    (|| -> Result<_> {
                        let count = if input.body.enabled { input.body.body().word_count() } else { 0 };
                        input.body.check_source(root, policy)?;
                        let rules = read_search_rules(&input.rules, peer, data, weak)?;
                        let request = input.request(scope.as_ref().unwrap(), rules)?;
                        Ok((request, json!({"wordCount":count})))
                    })()
                }
                Command::StartSaved(input)=>{
                    let rule=match peer.call("ruleSnapshot",json!({})).and_then(|latest|s.rules.saved_current(latest)){Ok(r)=>r,Err(e)=>{status(weak,e.to_string());return Ok(true);}};
                    let id=rule["id"].clone();
                    input.conditions(false).and_then(|conditions| conditions.saved(scope.as_ref().unwrap(),rule))
                        .map(|request|(request,json!({"ruleId":id})))
                }
                Command::StartTrial(input, _) => (|| {
                    let rule = trial_rule.expect("trial command must have a validated rule");
                    let id = rule["id"].clone();
                    let request = input.conditions(false)?.saved(scope.as_ref().unwrap(), rule)?;
                    Ok((request, json!({"ruleId": id, "ruleTrial":true})))
                })(),
                Command::StartJoint(input,include,relation)=>{
                    let candidate=(||->Result<(Value,Value)>{
                        let body = input.body.body();
                        if include { input.body.check_source(root, policy)?; }
                        let joint=s.joint.as_ref().ok_or("请先打开联合规则选择")?;
                        let rules=joint.confirmed(peer.call("ruleSnapshot",json!({}))?)?;
                        let ids=rules.iter().map(|r|r["id"].clone()).collect::<Vec<_>>();
                        let request=input.conditions(include)?.combined_body(scope.as_ref().unwrap(),rules,include.then_some((&body,input.body.match_case)),relation)?;
                        Ok((request,json!({"ruleIds":ids,"wordCount":if include{body.word_count()}else{0}})))
                    })();
                    if let Err(e)=&candidate{let message=e.to_string();post(weak,move|u|u.set_joint_status(message.into()));}
                    candidate
                }
                Command::StartReplay=>{
                    let candidate=(||->Result<(Value,Value)>{
                        let review=s.review.as_ref().ok_or("请先审阅冻结条件")?;
                        let request=review.confirm(peer,root,policy)?;
                        Ok((request,json!({"reusedConditions":true,"dynamicLocations":review.live_locations().is_some()})))
                    })();
                    if let Err(e)=&candidate{let message=e.to_string();post(weak,move|u|u.set_task_status(message.into()));}
                    candidate
                }
                _=>unreachable!()
            };
            let candidate=candidate.and_then(|(mut request,mut description)| {
                if let Some(scope) = result_scope {
                    request["resultScope"] = scope.reference(&key);
                    request["searchArchives"] = json!(false);
                    request["searchMailAttachments"] = json!(false);
                    request.as_object_mut().expect("start request").remove("expandCompoundTar");
                    scan_conditions::require_readers_available(&request)?;
                    if s.previous_form.is_none() {
                        request = common_exclusions::apply(&s.common_exclusions, request)?;
                        request = public_filters::prepare(peer, request, root, policy)?;
                    }
                    return Ok((request, description));
                }
                scan_conditions::require_readers_available(&request)?;
                if form_start && s.live_form.is_none() {
                    if s.previous_form.is_some() && !s.dynamic_locations.enabled() { return Ok((request,description)); }
                    let request = if s.previous_form.is_none() { common_exclusions::apply(&s.common_exclusions, request)? } else { request };
                    let reading = s.may_read_dynamic_locations();
                    let request=s.dynamic_locations.prepare(peer,request,root,policy,&s.location_cancel,weak,reading,s.previous_form.is_none()).inspect_err(|error|{
                        let _=evidence(root,"public-filters-preparation-rejected",&json!({"reason":error.to_string()}));
                    })?;
                    if reading { description["dynamicLocations"] = json!(true); }
                    require(request["roots"].as_array().is_some_and(|roots| !roots.is_empty()), "展开后没有可查找的位置")?;
                    return Ok((request,description));
                }
                let Some(form)=s.live_form.as_ref().filter(|_|form_start)else{return Ok((request,description));};
                let request=history_tasks::normalize(&mut |op,payload|peer.call(op,payload),&request)?;
                let resolved=form.locations.resolve(|op,payload|peer.call(op,payload),request,root,policy).inspect_err(|error|{
                    let _=evidence(root,"location-expansion-rejected",&json!({"reason":error.to_string()}));
                })?;
                description["dynamicLocations"]=json!(true);
                let resolved=if s.previous_form.is_none(){
                    let resolved=common_exclusions::apply(&s.common_exclusions,resolved)?;
                    public_filters::prepare(peer,resolved,root,policy)?
                }else{resolved};
                Ok((resolved,description))
            });
            let (mut request, description) = match candidate {
                Ok(value) => value,
                Err(error) => {
                    let message = error.to_string();
                    status(weak, if message.starts_with("未开始查找") || message.starts_with("已取消准备查找位置") {
                        message
                    } else {
                        format!("未开始查找：{message}")
                    });
                    return Ok(true);
                }
            };
            let is_trial = start_kind == "trial";
            if is_trial {
                // Location preparation can normalize through the reusable-conditions contract.
                // The final start request alone carries the trial flag.
                request["isRuleTrial"] = json!(true);
            }
            match_context::freeze_for_start(data, &mut request);
            if serde_json::to_vec(&request)?.len()>=history_tasks::START_LIMIT{
                status(weak,"查找条件超过后台容量，请缩小条件后重试".into());return Ok(true);
            }
            let rules=match request.get("selectedRules"){Some(value)=>value.as_array().ok_or("查找规则列表无效")?.as_slice(),None=>&[]};
            let rule_guard=match rule_organization::ensure_editor_enabled(disabled_edit.as_deref(),rules)
                .and_then(|_|rule_organization::guard_enabled(data,rules)){
                Ok(guard)=>guard,
                Err(error)=>{
                    let message=format!("未开始查找：{error}");
                    evidence(root,"organization-start-rejected",&json!({"kind":start_kind,"reason":message}))?;
                    status(weak,message.clone());
                    if start_kind=="joint"{post(weak,move|u|u.set_joint_status(message.into()));}
                    else if start_kind=="replay"{post(weak,move|u|u.set_task_status(message.into()));}
                    return Ok(true);
                }
            };
            if let Err(error)=s.pending_start.begin(data,&key,&request){
                status(weak,format!("扫描准备记录未能保存，未发送查找。{error}"));
                return Ok(true);
            }
            let submission=pending_start::Submission::begin(data,&key,weak);
            let uploaded_scope = if let Some(result_scope::Snapshot::Draft(draft)) = result_scope {
                match draft.publish_cancellable(peer,&key,&submission.stop) {
                    Ok(sealed) => {
                        request["resultScope"] = sealed;
                        true
                    }
                    Err(error) => {
                        submission.finish(&mut s.pending_start,data)?;
                        s.pending_start.cancel(data)?;
                        let cancelled = peer.call("cancelStart", json!({"commandId": key}))?;
                        require(cancelled["state"] == "Cancelled" && cancelled["commandId"] == key,
                            "未能确认结果范围的启动取消，请重新打开软件。")?;
                        s.pending_start.clear(data,&key)?;
                        status(weak, format!("未开始查找：{error}"));
                        return Ok(true);
                    }
                }
            } else { false };
            let mut submitted=description;submitted["commandId"]=json!(key);
            submitted["roots"]=request["roots"].clone();submitted["includeSubfolders"]=request["includeSubfolders"].clone();
            if !preview_entry::enabled(){submitted["request"]=request.clone();}
            evidence(root,"start-submission",&submitted)?;
            let expected_execution = scan_execution::Settings::from_request(&request)?;
            let expected_result_scope = request["resultScope"].clone();
            s.pending_start.submitted(&request);
            let reply=peer.start_cancellable(json!({"commandId":key,"request":request}),&submission.stop);
            drop(rule_guard);
            let cancelled=submission.finish(&mut s.pending_start,data)?;
            let reply=if cancelled{
                match s.pending_start.resolve(peer,data,&key,true)?{
                    None=>{status(weak,"已取消本次准备。".into());return Ok(true);}
                    Some(job)=>Ok(job),
                }
            }else{reply};
            let job = match reply {
                Ok(job) => job,
                Err(error) => {
                    let Some(rejection) = error.downcast_ref::<owned_client::RejectedCommand>()
                        .filter(|rejection| rejection.code != "ProtocolMismatch") else { return Err(error) };
                    let receipt = peer.call("startReceipt", json!({"commandId":key}))?;
                    require(receipt["commandId"] == key, "启动回执与本次查找不一致。")?;
                    match receipt["state"].as_str() {
                        Some("Unknown" | "Cancelled") if receipt["jobId"].is_null() => {
                            if receipt["state"] != "Cancelled" {
                                s.pending_start.cancel(data)?;
                                let cancelled = peer.call("cancelStart", json!({"commandId": key}))?;
                                require(cancelled["state"] == "Cancelled" && cancelled["commandId"] == key,
                                    "未能确认结果范围的启动取消，请重新打开软件。")?;
                            }
                            s.pending_start.clear(data,&key)?;
                            let message = format!("未开始查找：{}", rejection.message);
                            if start_kind == "joint" {
                                let message = message.clone();
                                post(weak, move |u| u.set_joint_status(message.into()));
                            } else if start_kind == "replay" {
                                let message = message.clone();
                                post(weak, move |u| u.set_task_status(message.into()));
                            }
                            status(weak, message);
                            return Ok(true);
                        }
                        Some("Accepted") => {
                            let id = field(&receipt, "jobId")?;
                            require(!id.is_empty() && id.len() <= 256, "启动回执缺少有效任务标识。")?;
                            let current = peer.call("status", json!({"jobId":id}))?;
                            require(current["id"] == id, "启动后的任务标识不一致。")?;
                            current
                        }
                        _ => return Err(format!("无法确认是否已开始查找：{}", rejection.message).into()),
                    }
                }
            };
            require(job["request"]["resultScope"] == expected_result_scope, "后台接受的结果范围与提交值不一致。")?;
            if uploaded_scope {
                s.result_scope = Some(result_scope::Snapshot::Sealed(expected_result_scope));
            }
            let settings = scan_execution::Settings::from_request(&job["request"])?;
            require(settings == expected_execution, "后台接受的扫描执行设置与提交值不一致。")?;
            let active = Active::start(&job, &key, Instant::now())?;
            let trial=active.trial;
            require(!is_trial || trial, "后台接受的任务类型与试查请求不一致。")?;
            let has_issues = active.has_issues();
            let mut journal=s.navigation.clone();
            journal.commit(task_navigation::source(s,start_position),&active.id,field(&job,"started")?,None)?;
            journal.describe_current(&job["request"]);
            s.pending_start.clear(data,&key)?;
            s.park_active();
            if let Some((id,time))=s.job.as_deref().zip(s.job_started.as_deref()){s.task_edits.remove_matching(id,time);}
            if let Some((id,label))=s.blanks.group(){
                s.sessions.accept_blank(&active.id,field(&job,"started")?,id,label);
                s.blanks.consume();
            }else{
                s.sessions.observe(&active.id,field(&job,"started")?,s.job.as_deref().zip(s.job_started.as_deref()));
            }
            s.navigation=journal;
            s.select(active.id.clone(),trial,has_issues);
            s.navigation.publish(s,weak);
            s.known_sequence=active.sequence();
            s.job_started = Some(field(&job, "started")?.to_owned());
            s.frozen_request = Some(job["request"].clone());
            s.active = Some(active);
            post(weak, move |u| {
                u.set_scope_input_error("".into());
                if !is_trial { u.set_rule_trial_origin("".into()); }
                u.set_section(0);
                u.set_compact_pane(0);
                clear_result_display(&u,trial,has_issues);
                u.set_preview_note("正在查找…".into());
                u.set_scan_summary_progress("正在查找".into());
                u.set_scanning(true);
            });
            if let Err(error) = scan_execution::remember(data, settings) {
                let message = format!("本次查找已开始，未能保存扫描偏好：{error}");
                let _ = evidence(root, "scan-preferences-write-failed", &json!({"reason":error.to_string()}));
                post(weak, move |u| u.set_scan_status(message.into()));
            }
            if !cancelled {
                if let Err(error) = recent_inputs::remember(data, &job["request"]) {
                    let _ = evidence(root, "recent-inputs-write-failed", &json!({"reason":error.to_string()}));
                }
            }
            if let (Some(new_scope), Some(confirmed)) = (new_scope, scope) {
                let changed = s.scope.as_ref() != Some(&new_scope);
                let warning = if s.previous_form.is_none() && (changed || s.scope_needs_write) {
                    let write = new_scope.save_for(root, data, policy);
                    s.scope_needs_write = write.is_err();
                    write.err().map(|error| format!("本次查找已开始，未能保存查找位置：{error}"))
                } else { None };
                s.scope = Some(new_scope);
                if changed { s.index.invalidate_query(weak); }
                let paths = search_scope::draft_text(&confirmed.roots);
                let summary = search_scope::summary(&confirmed.roots);
                post(weak, move |ui| {
                    ui.set_source_path(summary.into());
                    ui.set_scope_saved_paths(paths.into());
                    ui.set_scope_valid(true);
                    if let Some(message) = warning { ui.set_scope_input_error(message.into()); }
                });
            }
            if let Some(input) = &start_form { s.task_form_baseline = current_task_comparison(s, input).ok(); }
            evidence(root,"job-accepted",&json!({"id":job["id"],"status":job["status"],"commandId":key,"started":job["started"]}))?;
            status(weak,format!("{} · 检查 {} · 找到 {} · 问题 {}",job_state(field(&job,"status")?),count(&job,"processed")?,count(&job,"matches")?,count(&job,"issues")?));
            observe_job(peer,s,job,root,weak,None)?;
        }
        Command::Control(control,target,started)=>{
            if control!=Control::Stop{
                let result=opened_controls::current(peer,s,data,root,weak,control,&target,&started);
                s.opened_controls.reload(data);
                s.navigation.publish(s,weak);s.publish_controls(weak);
                if let Err(e)=result{status(weak,format!("控制未确认，请在已打开任务中核对。未自动重发。{e}"));}
                return Ok(true);
            }
            let Some(payload)=s.active.as_ref().and_then(|a|a.control_request(&target,&started,control))else{return Ok(true);};
            // Only one mutation for the acknowledged identity. A lost response
            // is never retried or translated into a recovery command.
            evidence(root,"job-control-submitted",&json!({"command":control.rpc(),"jobId":target,"started":payload["started"]}))?;
            let reply=match peer.call(control.rpc(),payload){
                Ok(v)=>v,
                Err(error)=>{
                    // Completion can race a visible pause/stop button. A
                    // read-only terminal observation can settle that race.
                    let current=peer.call("status",json!({"jobId":target}))?;
                    observe_job(peer,s,current,root,weak,None)?;
                    if s.active.is_none(){return Ok(true);}
                    return Err(error);
                }
            };
            observe_job(peer,s,reply,root,weak,Some(control))?;
        }
        Command::SaveTemporaryRule(input) => {
            if s.active.is_none() {
                let result = (|| -> Result<()> {
                    require(input.enabled,"请先选择临时查找。")?;
                    input.check_source(root,policy)?;
                    let body = input.body();
                    require(!matches!(&body, scan_conditions::Body::Words(words) if words.is_empty()),"请添加要保存的词语。")?;
                    let condition = input.scope.apply(body.condition(input.all,input.whole,false)?)?;
                    let case = input.match_case && condition["type"] != "FileHash";
                    s.rules.open_temporary(condition, case, peer, weak)
                })();
                if let Err(error) = result { status(weak,error.to_string()); }
            }
        },
        Command::Rules(action) | Command::SelectForRuleMenu(action, _) => {
            if s.active.as_ref().is_none_or(|job| job.trial && action.edits_current_draft()) {
                let previous = s.rules.catalog().0.map(str::to_owned);
                let opening=matches!(&action,rule_workspace::Action::Load);
                // Organization settings can fail or recover independently of the rule token.
                let prior_settings=(opening || matches!(&action,rule_workspace::Action::Discard|rule_workspace::Action::DiscardTo(_)))
                    .then(||s.rules.disabled_ids());
                let saving_metadata=match &action{
                    rule_workspace::Action::Save(f,_) |
                    rule_workspace::Action::Blank{save:Some(f),..} |
                    rule_workspace::Action::CopySaved{save:Some(f),..}=>f.organization.is_some(),
                    _=>false
                };
                s.rules.execute(action, peer, root, data, policy, s.conditions.draft.line_endings, weak)?;
                if opening{s.rule_packages.read_recovery(peer,weak);}
                let refresh_settings=prior_settings.is_some_and(|before|before!=s.rules.disabled_ids());
                if saving_metadata || refresh_settings{s.joint=None;}
                let (revision, rules) = s.rules.catalog();
                if let Some(revision) = revision.filter(|revision| refresh_settings || saving_metadata || Some(*revision) != previous.as_deref()) {
                    let _ = scan_rules::publish(revision, rules, data, weak);
                }
            }
        },
        Command::History(direction,revision)=>{
            post(weak,|u|u.set_history_search_status("正在读取历史记录…".into()));
            if let Err(e)=history(peer,&mut s.history,root,weak,direction,&revision){
                let message=format!("历史读取未完成：{e}");post(weak,move|u|u.set_history_search_status(message.into()));
            }
        },
        Command::SearchHistory(text,mode)=>{
            post(weak,|u|u.set_history_search_status("正在查找历史记录…".into()));
            match s.history.search(&text,mode,|operation,request|peer.call(operation,request)) {
                Ok(view)=>{publish_history(view,root,weak)?;},
                Err(e)=>{let message=format!("查找失败，显示上次结果：{e}");post(weak,move|u|u.set_history_search_status(message.into()));}
            }
        },
        Command::PickComparison(id, revision, cancel) => {
            match s.history.comparison_task(&id, &revision) {
                Ok(task) if !s.comparison_faulted => {
                    if let Some(anchor) = s.comparison_anchor.as_ref() {
                        if anchor.id == task.id || cancel.load(Ordering::Acquire) { return Ok(true); }
                        let comparison = history_comparison::Comparison::new(anchor.clone(), task)?;
                        let summary = comparison.summary();
                        s.comparison_anchor = None;
                        s.comparison = Some(comparison);
                        post(weak, move |ui| {
                            ui.set_comparison_anchor("".into());
                            ui.set_comparison_rows(ModelRc::default()); ui.set_comparison_selected(-1);
                            ui.set_comparison_earlier(ComparisonText::default()); ui.set_comparison_later(ComparisonText::default());
                            ui.set_comparison_first(false); ui.set_comparison_previous(false); ui.set_comparison_next(false);
                            ui.set_comparison_filter(0); ui.set_comparison_confirmed(false);
                            ui.set_comparison_summary(summary.into()); ui.set_comparison_open(true); ui.set_section(0);
                        });
                        read_comparison(peer, s, weak, history_comparison::Action::Retry, &cancel);
                    } else {
                        let label = format!("已选：{}。请选择另一条记录。", task.caption(false));
                        s.comparison_anchor = Some(task);
                        post(weak, move |ui| { ui.set_comparison_anchor(id.into()); ui.set_comparison_anchor_label(label.into()); });
                    }
                }
                Ok(_) => status(weak, "对照读取资源状态无法确认。".into()),
                Err(error) => status(weak, format!("未选择历史记录：{error}")),
            }
        }
        Command::ResetComparison => {
            s.comparison_anchor = None;
            post(weak, |ui| ui.set_comparison_anchor("".into()));
        }
        Command::ReadComparison(action, cancel) => read_comparison(peer, s, weak, action, &cancel),
        Command::SelectComparisonRow(index, cancel) => select_comparison_row(peer, s, weak, index, &cancel),
        Command::ReadComparisonPreview(side, action, cancel) => read_comparison_text(peer, s, weak, side, action, &cancel),
        Command::CloseComparison => {
            s.comparison = None;
            post(weak, |ui| { ui.set_comparison_open(false); ui.set_comparison_closing(false); ui.invoke_focus_find_tab(); });
        }
        Command::ReadTray(read)=>read.finish(peer,s),
        Command::TrayControl(job)=>{
            let result=job.apply(peer,s,data);
            s.opened_controls.reload(data);
            s.navigation.publish(s,weak);
            s.publish_controls(weak);
            status(weak,result.unwrap_or_else(|e|format!("任务控制核对未完成：{e}。未自动重发。")));
        }
        Command::OpenedControl(id,started,operation,code)=>{
            let result=opened_controls::execute(peer,s,data,&id,&started,&operation,code);
            s.opened_controls.reload(data);
            s.navigation.publish(s,weak);
            s.publish_controls(weak);
            status(weak,result.unwrap_or_else(|e|format!("任务控制核对未完成：{e}。未自动重发。")));
        }
        Command::DiscardEdit(id,started,reset)=>{
            let outcome=(||->Result<()>{
                require(s.previous_form.is_none() && s.comparison.is_none(),"请先返回当前任务。")?;
                if reset {
                    require(s.job.as_ref()==Some(&id) && s.job_started.as_ref()==Some(&started),"当前任务已经变化。")?;
                    let request=s.frozen_request.as_ref().ok_or("当前任务没有冻结条件")?;
                    let review=history_tasks::Review::history(&id,&started,json!({"id":id,"started":started,"request":request}))?;
                    let prepared=prepare_historical_task_form(&review,root,policy)?;
                    let baseline=baseline_task_form(&id,&started,&prepared,&s.public_filters)?;
                    let input=install_saved_task_form(s,prepared);
                    s.task_form_baseline=Some(baseline);
                    s.task_edits.remove_matching(&id,&started);
                    s.render_dynamic_locations(weak);
                    let render=current_form_view(s,root,policy,input,false,"已恢复本次冻结条件，未重新扫描。");
                    post(weak,move|ui|{
                        let origin=ui.get_section();
                        render(ui.clone_strong());
                        ui.set_section(origin);
                    });
                } else {
                    require(s.job.as_ref()!=Some(&id) || s.job_started.as_ref()!=Some(&started),"当前任务已经变化。")?;
                    s.task_edits.forget(&id,&started)?;
                    status(weak,"已清除此任务暂存的编辑条件，原扫描记录未改变。".into());
                }
                s.navigation.publish(s,weak);
                Ok(())
            })();
            if let Err(error)=outcome { status(weak,error.to_string()); }
        }
        Command::RemoveOpened(id,started)=>{
            match s.navigation.remove(s.job.as_deref(),&id,&started) {
                Ok(())=>{
                    s.navigation.publish(s,weak);
                    status(weak,"已移除任务入口；后台任务和历史数据未停止或删除。".into());
                }
                Err(error)=>status(weak,error.to_string()),
            }
        }
        Command::Open(destination,input,position)=>{
            let moving=matches!(&destination,task_navigation::Open::Move(_));
            let stored_only=destination.stored_results_only();
            let retained=matches!(&destination,task_navigation::Open::Retained(..)|task_navigation::Open::Session(..));
            let prepare_resume=matches!(&destination,task_navigation::Open::PrepareResume(..));
            let opened=(||->Result<_>{
                use task_navigation::Open;
                let (id,started,restore,direction) = match destination {
                    Open::History(id,revision)|Open::PrepareResume(id,revision)=>{
                        let started=s.history.accepts(&id,&revision)?.to_owned();
                        let view=s.navigation.history_view(s.job.as_deref(),&id,&started);
                        (id,started,view,None)
                    }
                    Open::Session(group,id,started,revision)=>{
                        s.sessions.accepts(&group,&id,&started,&revision)?;
                        require(s.comparison.is_none() && s.job.as_ref()!=Some(&id),"当前搜索无法切换。")?;
                        let view=s.navigation.session_view(&id,&started);
                        (id,started,view,None)
                    }
                    Open::Retained(id,started)=>{
                        require(s.comparison.is_none(),"请先退出任务比较")?;
                        let view=s.navigation.retained(s.job.as_deref(),&id,&started)?;
                        (id,started,view,None)
                    }
                    Open::Current(id,started)=>{
                        require(s.active.as_ref().is_some_and(|active|active.id==id),"当前查找已经结束")?;
                        (id,started,None,None)
                    }
                    Open::Move(forward)=>{
                        require(s.comparison.is_none(),"请先退出任务比较")?;
                        let (id,started,view)=s.navigation.target(forward)?;
                        (id,started,view,Some(forward))
                    }
                };
                let (blank,source) = prepare_task_departure(s,&input)?;
                let source_identity = s.job.clone().zip(s.job_started.clone());
                let actual=peer.call("status",json!({"jobId":id}))?;
                require(actual["id"]==id&&actual["started"]==started,"任务身份已变化")?;
                s.sessions.check(&id,&started)?;
                let observed=s.prepare_open_job(&actual,Instant::now())?;
                let review = history_tasks::Review::history(&id, &started, actual.clone())?;
                let (baseline,target,edited) = prepare_task_arrival(s,&id,&started,&review,source.as_ref(),root,policy)?;
                let trial = actual["request"]["isRuleTrial"] == true;
                let issues = count(&actual,"issues")? > 0;
                let last=count(&actual,"lastSequence")?;
                if let Some(view)=&restore {view.validate_restore(trial,last)?;}
                let (query,boundary,cursors)=match &restore {
                    Some(view)=>(view.query.clone(),Some(view.boundary),view.cursors.clone()),
                    None=>(result_query::Query::initial(trial),None,vec![None]),
                };
                let draft=query.draft.clone();
                draft.range_for_edit()?;
                let prepared=prepare_result_page(peer,root,&id,query,boundary,cursors,None)?;
                if let Some(view)=&restore {view.validate(&prepared.page,last)?;}
                let mut journal=s.navigation.clone();
                journal.commit_open(task_navigation::source(s,position),&id,&started,direction,restore.clone())?;
                journal.describe_current(&actual["request"]);
                let render=install_history_page(s,id,started,trial,issues,actual["request"].clone(),Ok(prepared),restore.as_deref(),last)?;
                if let Some(source) = source { s.task_edits.commit(source)?; }
                else if let Some((id,time)) = source_identity { s.task_edits.remove_matching(&id,&time); }
                let input = install_saved_task_form(s, target);
                s.task_form_baseline = Some(baseline);
                s.blanks.leave(blank)?;
                s.navigation=journal;
                if let Some((id,t))=s.job.as_deref().zip(s.job_started.as_deref()){s.sessions.observe(id,t,None);}
                let message=if retained && restore.is_none() && edited {
                    "已恢复此任务尚未执行的编辑条件并打开任务首页；旧浏览页位未保留，结果仍属于本次冻结条件，未重新扫描。"
                } else if retained && restore.is_none() {
                    "已打开任务首页，旧浏览页位未保留；没有重新开始扫描。"
                } else if edited && restore.is_none() {"已恢复此任务尚未执行的编辑条件并打开任务首页；结果仍属于本次冻结条件，未重新扫描。"}
                    else if edited {"已恢复此任务尚未执行的编辑条件和原结果视图；结果仍属于本次冻结条件，未重新扫描。"}
                    else if direction.is_some() && restore.is_none() {"已打开任务首页。临时导航视图未保留，原结果仍在历史中。"}
                    else if restore.is_none() {"已恢复本次条件并打开任务首页；不会重新扫描。"}
                    else {"已恢复本次条件和上次结果视图；不会重新扫描。"};
                Ok((render,input,draft,restore,message,observed,format_scan_summary(&actual).ok()))
            })();
            match opened {
                Ok((render,input,draft,restore,message,observed,summary))=>{
                    let phase=observed.phase;
                    activate_opened_job(s,observed,weak);
                    s.comparison=None; s.index.invalidate_query(weak); s.render_dynamic_locations(weak);
                    s.navigation.publish(s,weak);
                    post(weak,move|u|{
                        // The old preview editor can disappear, leaving no target for the next shortcut.
                        if moving { u.invoke_focus_find_tab(); }
                        reset_task_filters(&u);
                        u.set_stored_history_only(stored_only);
                        render(u.clone_strong());
                        let (progress,counts)=summary.map(|(p,c,_,_,_)|(p,c))
                            .unwrap_or_else(||("扫描状态暂不可用。".into(),String::new()));
                        u.set_scan_summary_progress(progress.into());
                        u.set_scan_summary_counts(counts.into());
                        if let Err(error)=set_result_draft(&u,&draft){u.set_status(error.to_string().into());}
                    });
                    render_current_form(s,root,policy,weak,input,message);
                    if prepare_resume {
                        let label=job_state(&format!("{phase:?}")).to_owned();
                        let available=s.job.as_ref().is_some_and(|id|s.opened_controls.available(id));
                        status(weak,if !phase.can_resume() && !Control::Recover.allowed(phase){
                            format!("原任务状态已变化：{label}。")
                        }else if available {
                            format!("原任务当前{label}。核对结果后，选择「继续原任务」。")
                        }else{
                            format!("原任务当前{label}。请在已打开任务中核对上次操作。")
                        });
                    }
                    let has_position=restore.is_some();
                    let position=restore.as_ref().map(|v|v.restore_position(s)).unwrap_or_default();
                    let revision=s.page_revision.to_string();
                    post(weak,move|u|{
                        u.set_comparison_open(false);u.set_section(0);
                        if has_position { u.set_result_preview_enabled(position.enabled); }
                        u.set_compact_pane(position.pane);
                        restore_result_position(&u,position,revision,has_position);
                    });
                    // History restores the stored rows and selection without opening local files.
                    if let Some(view)=restore.filter(|_|!stored_only) {
                        if let Some(origin)=view.preview_origin(s){
                            let p=view.position.clone();
                            let revision=s.page_revision.to_string();
                            if !p.enabled {
                                post(weak,move|u|if u.get_page_revision()==revision.as_str(){u.set_selected(p.selected.into());});
                            } else {
                                // User input interrupts the saved position, never the initial preview itself.
                                let interrupted=Arc::new(AtomicBool::new(false));
                                let notify=interrupted.clone();
                                post(weak,move|ui|arm_preview_restore(&ui,notify));
                                show_result_preview(peer,s,root,weak,p.selected.clone(),revision.clone(),origin,Arc::new(AtomicBool::new(false)))?;
                                if let Some(text)=p.text {
                                    if text.restore(s,peer,weak,interrupted.clone(),p.mode==1).is_err() {
                                        post(weak,move|u|{
                                            if !interrupted.load(Ordering::Acquire) && u.get_page_revision()==revision.as_str() && u.get_selected()==p.selected.as_str()
                                                && u.get_section()==0 && u.get_result_preview_enabled() && !u.get_exit_pending() && !u.get_exit_preparing() {
                                                u.invoke_restore_task_preview(p.mode,0);
                                                let note=u.get_preview_note();
                                                u.set_preview_note(format!("{note} · 原文字位置无法确认，已保留新打开的预览。").into());
                                            }
                                        });
                                    }
                                } else {
                                    let mut visual=p.visual.filter(|mark|mark.prepare(s));
                                    let hidden=if p.mode==1 {visual.take()} else {None};
                                    let page_revision=revision.clone();
                                    let item=p.selected.clone();
                                    let stop=interrupted.clone();
                                    // Initial preview publication is queued. Do not read a hidden page until
                                    // the UI has accepted this exact task, row and details tab.
                                    let (accept,accepted)=mpsc::sync_channel(1);
                                    post(weak,move|u|{
                                        if stop.load(Ordering::Acquire) || u.get_page_revision()!=page_revision.as_str() || u.get_selected()!=item.as_str() ||
                                            !u.get_result_preview_enabled() || u.get_section()!=0 || u.get_exit_pending() || u.get_exit_preparing() {
                                            stop.store(true,Ordering::Release);
                                            return;
                                        }
                                        if p.mode==3 {
                                            let Some(mark)=visual else{return;};
                                            mark.arm(&u);
                                        }
                                        u.invoke_restore_task_preview(p.mode,p.page);
                                        if p.mode==1 && u.get_preview_mode()==1 {let _=accept.send(());}
                                    });
                                    if let Some(mark)=hidden {
                                        if accepted.recv_timeout(std::time::Duration::from_secs(30)).is_ok() {
                                            read_visual_page(peer,s,weak,p.selected,revision,mark.page(),interrupted,Some(mark));
                                        } else {interrupted.store(true,Ordering::Release);}
                                    }
                                }
                            }
                        }
                    }
                },
                Err(e) => status(weak,format!("未打开历史：{e}")),
            }
        }
        Command::Preview(id,revision,from_selection,cancel) => {
            let origin = if from_selection { PreviewOrigin::SelectedFile } else { PreviewOrigin::Result };
            show_result_preview(peer,s,root,weak,id,revision,origin,cancel)?;
        }
        Command::VisualPreview { id, revision, page, cancel } => {
            read_visual_page(peer,s,weak,id,revision,page,cancel,None);
        }
        Command::DetachedVisual(work) => work.execute(peer, s, root, policy, weak),
        Command::DetachedText(work) => work.execute(peer),
        Command::ContinuePreviewText(work) => work.execute(peer),
        Command::ReturnDetachedText(work) => work.execute(peer, s, root, policy, weak),
        Command::ReturnCurrentFind(id,revision)=>{
            if !s.accepts_page(&revision) || s.active.is_some() {return Ok(true);}
            let origin=s.preview_basis.as_mut().filter(|b|b.item==id).and_then(|b|b.return_view.take());
            if let Some(origin)=origin {
                if origin.restore(s,peer,weak,Arc::new(AtomicBool::new(false)),false).is_err() {
                    if let Some(b)=s.preview_basis.as_mut() {b.current=None;b.find=None;}
                    post(weak,move|ui|{
                        if ui.get_selected()!=id.as_str() || ui.get_page_revision()!=revision.as_str() {return;}
                        detached_text::publish(revision,None,None);
                        ui.invoke_select_preview_text(0,0);
                        ui.set_preview_restart_required(true);
                        ui.set_preview_find_source(false);
                        ui.set_preview_current_action("重新查找".into());
                        ui.set_preview_current_enabled(true);
                        ui.set_preview_current_note("暂时无法确认当前内容，请重新读取。".into());
                    });
                }
            }
        }
        Command::PreviewFind { mut origin, id, revision, generation, resume, text, backward, match_case, cancel } => {
            let result = (|| -> Result<preview_find::Reply> {
                if cancel.load(Ordering::Acquire) { return Ok(preview_find::Reply::Status(String::new())); }
                require(s.preview_target(&revision,&id).is_some(), "结果已刷新，请重新选择文件。")?;
                if origin.as_mut().is_some_and(|v|!v.bind(s)) {origin=None;}
                let job = s.job.as_deref().ok_or("当前没有查找任务。")?;
                let basis = s.preview_basis.as_mut().filter(|basis| basis.item == id && basis.can_find())
                    .ok_or("当前文件无法查找正文。")?;
                let query = preview_find::Query { job, item: &id, sequence: basis.sequence, text: &text, backward, match_case,
                    current_source: basis.find_current_source };
                if basis.find.as_ref().is_some_and(|(revision, _)| *revision != generation) {
                    basis.find = None;
                }
                if let Some(session)=resume { basis.find=Some((generation,session)); }
                let (_, session) = basis.find.get_or_insert_with(|| (generation, preview_find::Session::default()));
                if let Some(current)=&basis.current {
                    if origin.is_some() {basis.return_view=origin;}
                    require(basis.return_view.is_some(),"请重新读取当前内容。")?;
                    let (hash,provider)=current.source();
                    session.find_bound(query,hash,provider,|command,payload|peer.read_preview_find(command,payload,&cancel))
                } else {
                    session.find(query, |command, payload| peer.read_preview_find(command, payload, &cancel))
                }
            })();
            let changed = if matches!(&result, Ok(preview_find::Reply::Changed(_))) && !cancel.load(Ordering::Acquire) {
                s.preview_basis.as_mut().map(|basis| { basis.source_changed(); basis.display() })
            } else { None };
            let result = result.map_err(|error| error.to_string());
            post(weak, move |ui| {
                if cancel.load(Ordering::Acquire) || ui.get_preview_find_generation() != generation ||
                    ui.get_selected() != id.as_str() || ui.get_page_revision() != revision.as_str() { return; }
                ui.set_preview_finding(false);
                match result {
                    Ok(preview_find::Reply::Found { text, start, end, status, frame }) => {
                        let text: slint::SharedString = text.into();
                        detached_text::publish_find(&revision, &id, text.clone(), (start, end), frame);
                        ui.set_preview_text(text);
                        ui.invoke_select_preview_text(start, end);
                        ui.set_preview_find_status(status.into());
                    }
                    Ok(preview_find::Reply::Changed(message)) => {
                        detached_text::publish(revision.clone(), None, None);
                        render_preview_basis(&ui, changed);
                        ui.set_preview_find_source(false);
                        ui.set_preview_text("".into());
                        ui.set_preview_note(message.clone().into());
                        ui.set_preview_find_status(message.into());
                    }
                    Ok(preview_find::Reply::Status(message)) | Err(message) => ui.set_preview_find_status(message.into()),
                }
            });
        }
        Command::SelectedContext { id, revision, action, cancel } => {
            show_selected_context(peer,s,root,weak,id,revision,action,cancel)?;
        }
        Command::NavigatePreviewHit { alternative, id, revision, scope, backward, cancel } => {
            if s.preview_basis.as_ref().is_some_and(|b|b.item==id && b.use_current()) {
                if s.preview_target(&revision,&id).is_none() {return Ok(true);}
                let job=s.job.clone().ok_or("当前没有查找任务。")?;
                let frozen=s.frozen_request.as_ref().ok_or("无法确认本次查找条件。")?;
                let basis=s.preview_basis.as_mut().ok_or("预览已变化。")?;
                let sequence=basis.sequence;
                let rule=basis.scope_id().map(str::to_owned);
                require(basis.scope_index(rule.as_deref())==usize::try_from(scope).ok(),"依据范围已变化。")?;
                let target=current_rules::Target{request:frozen,job:&job,item:&id,sequence,rule:rule.as_deref()};
                let result=target.step(&mut basis.current,backward,alternative,
                    |op,payload|peer.read_selected_hit(op,payload,&cancel)).map_err(|e|e.to_string());
                if cancel.load(Ordering::Acquire) {return Ok(true);}
                match &result {
                    Ok(Some(_))=>{basis.return_view=None;basis.find_current_source=true;basis.find=None;}
                    Err(_)=>{basis.return_view=None;basis.current=None;basis.find=None;}
                    _=>{}
                }
                let directions=basis.current.as_ref().map_or((false,true),current_rules::Session::directions);
                let task=detached_task::TaskView::capture(s);
                post(weak,move|ui|{
                    if cancel.load(Ordering::Acquire) || ui.get_selected()!=id.as_str() ||
                        ui.get_page_revision()!=revision.as_str() || ui.get_preview_basis_index()!=scope {return;}
                    set_hit_directions(&ui,directions);
                    match result {
                        Ok(Some(view))=>detached_text::publish_current(&ui,revision,job,id,sequence,rule,view,task),
                        Ok(None)=>ui.set_preview_note("已读取范围内没有更多命中位置。".into()),
                        Err(error)=>{
                            detached_text::publish(revision,None,None);
                            ui.set_preview_restart_required(true);
                            ui.set_preview_current_action("重新查找".into());
                            ui.set_preview_current_enabled(true);
                            ui.set_preview_current_note("暂时无法确认当前内容，请重新读取。".into());
                            ui.set_preview_find_source(false);
                            ui.set_preview_note(error.into());
                            ui.invoke_select_preview_text(0,0);
                        }
                    }
                });
                return Ok(true);
            }
            let editor_allowed = s.frozen_request.as_ref().is_some_and(|request|
                matches!(report_source::LineEndings::for_row(request, &json!("text")), Ok(report_source::LineEndings::All)));
            let mut navigation = s.preview_hit_navigation.take()
                .filter(|(file, page, selected_scope, _)| file == &id && page == &revision && *selected_scope == scope)
                .map(|(_, _, _, navigation)| navigation).unwrap_or_default();
            let result = (|| -> Result<Option<selected_context::Jump>> {
                let item=s.preview_target(&revision,&id).ok_or("结果已变化，请重新选择文件。")?;
                let job = s.job.as_deref().ok_or("当前没有预览任务。")?;
                let basis = s.preview_basis.as_ref().filter(|basis| basis.item == id)
                    .ok_or("预览已变化，请重新选择文件。")?;
                let request = basis.selected_context(job, item)?;
                if let Some((anchor,layout,coverage))=alternative {
                    navigation=selected_context::Navigation::restore(&request,anchor,&layout,&coverage,
                        |op,payload|peer.read_selected_hit(op,payload,&cancel))?;
                    return navigation.toggle(&request,anchor,|payload|peer.read_selected_hit("preview",payload,&cancel)).map(Some);
                }
                navigation.step(&request, backward, |command, payload| peer.read_selected_hit(command, payload, &cancel))
            })();
            let directions=navigation.directions();
            if !cancel.load(Ordering::Acquire) && result.is_ok() {
                s.preview_hit_navigation = Some((id.clone(), revision.clone(), scope, navigation));
            }
            let result = result.map(|jump| jump.map(|mut jump| {
                if !editor_allowed { jump.editor_source = None; }
                jump
            })).map_err(|error| error.to_string());
            post(weak, move |ui| {
                if cancel.load(Ordering::Acquire) || ui.get_selected() != id.as_str() ||
                    ui.get_page_revision() != revision.as_str() || ui.get_preview_basis_index() != scope { return; }
                match result {
                    Ok(Some(jump)) => {
                        set_hit_directions(&ui,directions);
                        external_editor::certificate(&ui, &id, &revision, &jump.text, jump.selection,
                            &jump.label, jump.editor_source.as_deref());
                        detached_text::publish_hit(revision.clone(), jump.text.as_str().into(), jump.continuation);
                        ui.set_preview_text(jump.text.into());
                        ui.set_preview_note(format!("命中位置 {}", jump.label).into());
                        ui.invoke_select_preview_text(jump.selection.0, jump.selection.1);
                    }
                    Ok(None) => ui.set_preview_note("已读取范围内没有更多命中位置。".into()),
                    Err(error) => ui.set_preview_note(error.into()),
                }
            });
        }
        Command::SelectPreviewBasis(index,id,revision) => {
            s.preview_hit_navigation = None;
            let mut lines = None;
            let mut navigable = false;
            let mut first_selected = false;
            let mut directions=(true,true);
            let mut editor_hit = None;
            let mut continuation = None;
            let mut restart_preview = false;
            let line_endings = s.frozen_request.as_ref().is_some_and(|request|
                matches!(report_source::LineEndings::for_row(request, &json!("text")), Ok(report_source::LineEndings::All)));
            let context_changed = s.accepts_page(&revision) && s.selected_context.take().is_some();
            let result = (|| -> Result<_> {
                require(s.preview_target(&revision,&id).is_some(), "结果已刷新，请重新选择文件。")?;
                let job = s.job.as_deref().ok_or("当前没有预览任务。")?;
                let basis = s.preview_basis.as_mut().filter(|basis| basis.item == id && basis.show_scope)
                    .ok_or("依据范围已变化，请重新选择文件。")?;
                let index = usize::try_from(index)?;
                basis.select_scope(index)?;
                lines = Some(basis.lines());
                let hit = basis.first_hit(job,index,|request| peer.call("navigateHits", request))?;
                navigable = basis.can_navigate();
                if let Some(hit) = hit {
                    first_selected = hit.layout_confirmed;
                    directions=hit.directions;
                    restart_preview = !hit.layout_confirmed;
                    continuation = hit.continuation;
                    if line_endings {
                        if let Some(hash) = hit.editor_source { editor_hit = Some((hit.location.clone(), hash)); }
                    }
                    let note = if hit.layout_confirmed {
                        format!("命中位置 {}", hit.location)
                    } else {
                        format!("原位置无法确认，显示本次读取中的匹配。{}", hit.location)
                    };
                    Ok((hit.text, hit.selection, note))
                } else {
                    Ok((basis.text.clone(), (0,0), "此范围没有可定位的正文位置。".into()))
                }
            })().map_err(|error| error.to_string());
            if first_selected && result.is_ok() {
                s.preview_hit_navigation = Some((id.clone(), revision.clone(), index, selected_context::Navigation::after_first()));
            }
            post(weak, move |ui| {
                if ui.get_selected()!=id.as_str() || ui.get_page_revision()!=revision.as_str()
                    || ui.get_preview_basis_index() != index { return; }
                if context_changed { render_selected_context(&ui,&id,"查找规则已变化，请重新读取前后文。",None); }
                ui.set_preview_hit_source(navigable);
                set_hit_directions(&ui,directions);
                if let Some(lines) = lines { ui.set_preview_basis_lines(ModelRc::new(VecModel::from(lines))); }
                ui.set_editor_hit(EditorHit::default());
                match result {
                    Ok((text,(start,end),note)) => {
                        if let Some((label, hash)) = editor_hit {
                            external_editor::certificate(&ui,&id,&revision,&text,(start,end),&label,Some(&hash));
                        }
                        if let Some(frame) = continuation {
                            detached_text::publish_hit(revision.clone(), text.as_str().into(), frame);
                        } else {
                            detached_text::publish(revision.clone(), None, None);
                            ui.set_preview_restart_required(restart_preview);
                        }
                        ui.set_preview_text(text.into());
                        ui.set_preview_note(note.into());
                        ui.invoke_select_preview_text(start,end);
                    }
                    Err(error) => {
                        detached_text::publish(revision.clone(), None, None);
                        ui.set_preview_text("".into());
                        ui.invoke_select_preview_text(0,0);
                        ui.set_preview_note(format!("未能定位原文：{error}").into());
                    }
                }
            });
        }
        Command::ExplainTrial(id,revision) => {
            if s.preview_target(&revision,&id).is_none() {
                post(weak, |u| u.set_trial_explanation_loading(false));
                return Ok(true);
            }
            let result = (|| -> Result<result_page::Explanation> {
                let basis=s.preview_basis.as_ref().filter(|basis| basis.item==id && !basis.explain.is_empty())
                    .ok_or("结果已刷新，请重新选择")?;
                let job_id=s.job.as_deref().ok_or("当前没有查找任务")?;
                let job=peer.call("status",json!({"jobId":job_id}))?;
                require(job["id"]==job_id,"任务身份已变化")?;
                let response=peer.call("explain",json!({"jobId":job_id,"itemId":id,"sequence":basis.sequence}))?;
                let interpreted=result_page::trial_explanation(&job["request"],&response,basis)?;
                evidence(root,"trial-explanation",&json!({"jobId":job_id,"itemId":id,"sequence":basis.sequence,
                    "sourceChanged":interpreted.source_changed,"rules":response["rules"]}))?;
                Ok(interpreted)
            })().map_err(|error| error.to_string());
            let explanation = result.unwrap_or_else(|error| result_page::Explanation {
                source_changed: false, reason: Some(format!("说明未完成：{error}")), rules: Vec::new(),
            });
            let changed = explanation.source_changed;
            let presentation = s.preview_basis.as_mut().filter(|basis| basis.item == id).map(|basis| {
                basis.set_explanation(explanation);
                basis.display()
            });
            let trial = s.result_trial;
            post(weak, move |u| {
                u.set_trial_explanation_loading(false);
                if u.get_page_revision()!=revision.as_str() || u.get_selected()!=id.as_str() { return; }
                if let Some(display) = presentation {
                    if changed {
                        u.set_preview_text("".into());
                        u.invoke_select_preview_text(0,0);
                        detached_text::publish(revision.clone(),None,None);
                        u.set_preview_find_source(false);
                        u.set_editor_hit(EditorHit::default());
                        render_preview_basis(&u,Some(display));
                        u.set_preview_note(if trial { "原文已变化，请重新试用".into() } else { "原文已变化，请重新查找".into() });
                    } else {
                        u.set_preview_basis_lines(ModelRc::new(VecModel::from(display.lines)));
                    }
                }
            });
        }
        Command::StageOpenWith { id, revision, cancel, reply } => {
            let prepared = (|| -> Result<_> {
                require(s.accepts_page(&revision) && s.active.is_none(), "结果已刷新或正在查找，请重新选择。")?;
                let rows = s.selection.clipboard_items(&s.items, false)?;
                let [item] = rows.as_slice() else { return Err("请在本页选择一个内部文件。".into()); };
                require(item.id == id, "结果选择已变化，请重新选择。")?;
                let row = item.member_copy.as_ref().ok_or("内部成员身份缺失，请重新查找。")?;
                let request = s.frozen_request.as_ref().ok_or("原查找范围暂不可用。")?;
                archive_open::prepare(peer, root, data, policy, request, row, cancel.as_deref().unwrap_or(&AtomicBool::new(false)))
            })().map_err(|error| error.to_string());
            let _ = reply.send(prepared);
        }
        Command::SaveResultCopy(work) => work.run(peer, s, weak),
        Command::ResultThumbnails(work) => work.run(s, peer),
        Command::RevealResults { revision, ids, gesture, activity: _activity } => {
            if !s.accepts_page(&revision) { return Ok(true); }
            let ids = Arc::new(ids);
            let current = || archive_open::current_gesture(weak, &revision, ids.clone(), gesture);
            let message = result_shell::reveal_selected(s, &ids, root, policy, package, current)
                .unwrap_or_else(|error| error.to_string());
            post(weak, move |ui| {
                if ui.get_page_revision() == revision && ui.get_result_gesture_request() == gesture &&
                    ui.get_section() == 0 && !ui.get_exit_pending() && !ui.get_exit_preparing() {
                    ui.set_status(message.into());
                }
            });
        }
        Command::OpenSelectedResults { revision, ids, gesture, only, opening: _opening } => {
            if !s.accepts_page(&revision) { return Ok(true); }
            let ids = Arc::new(ids);
            let current = || archive_open::current_gesture(weak, &revision, ids.clone(), gesture);
            let confirm = |prompt, dialog| archive_open::confirm_open(weak, &revision, ids.clone(), gesture, prompt, dialog);
            let result = (|| -> Result<Option<String>> {
                let mut items = s.selection.clipboard_items(&s.items, false)?;
                require(items.iter().map(|item| item.id.as_str()).eq(ids.iter().map(String::as_str)),
                    "所选项目已变化，请确认后重新打开。")?;
                if let Some(key) = only { items.retain(|item| item.id == key); }
                require(!items.is_empty(), "请在本页选择要打开的文件。")?;
                require(!items.iter().any(|item| item.basis.excluded_member()), result_selection::EXCLUDED_MEMBER)?;
                let requests = items.iter().map(|item| result_shell::Request::from_item(item, s.job.as_deref())
                    .ok_or("所选项目有无法从系统打开的位置，请先确认来源。"))
                    .collect::<std::result::Result<Vec<_>, _>>()?;
                let ordinary = |files: &[result_shell::Request]| result_shell::open_ordinary(files,
                    s.preview_basis.as_ref(), root, policy, current, confirm,
                    |request| request.run(result_shell::Action::Open, root, policy, package));
                if requests.iter().all(|request| !request.is_contained()) {
                    return Ok(ordinary(&requests)?.then(|| "已交给 Windows 处理".to_owned()));
                }
                for (item, request) in items.iter().zip(&requests) {
                    if request.is_contained() {
                        archive_open::validate_binding(item.member_copy.as_deref().ok_or("内部成员身份缺失，请重新查找。")?,
                            s.job.as_deref().ok_or("原任务不可用。")?, &item.id, item.sequence)?;
                    }
                }
                if requests.len() > 10 && !confirm(format!("打开所选 {} 个项目？", requests.len()), result_shell::OpenDialog::Files)? {
                    return Ok(None);
                }
                for (index, (item, request)) in items.iter().zip(&requests).enumerate() {
                    if !current() { return Ok(None); }
                    let opened = if request.is_contained() {
                        archive_open::open_member(peer,root,data,policy,package,s,item,current).map(|_| true)
                    } else { ordinary(std::slice::from_ref(request)) };
                    match opened {
                        Ok(true) => (),
                        Ok(false) => return Ok((index > 0).then(|| format!("已交给系统处理 {index} 项，其余未打开。"))),
                        Err(error) if index > 0 => return Err(format!("已交给系统处理 {index} 项，其余未完成。{error}").into()),
                        Err(error) => return Err(error),
                    }
                }
                Ok(Some(if items.len() == 1 { "已打开只读副本；如需修改，请另存。".into() }
                    else { format!("已交给系统处理 {} 项；内部文件为只读副本。", items.len()) }))
            })();
            if let Some(message) = result.unwrap_or_else(|error| Some(error.to_string())) {
                post(weak,move |ui| {
                    if archive_open::same_selection(&ui, &revision, &ids, gesture) { ui.set_status(message.into()); }
                });
            }
        }
        Command::Next(revision)=>{
            if !s.accepts_page(&revision){status(weak,"结果已刷新，请重新选择页码".into());return Ok(true);}
            let next=s.next.clone().ok_or("No next page")?;
            s.cursors.push(Some(next));
            if let Err(e)=read_page(peer,s,root,weak){s.cursors.pop();return Err(e);}
        }
        Command::Previous(revision)=>{
            if !s.accepts_page(&revision){status(weak,"结果已刷新，请重新选择页码".into());return Ok(true);}
            require(s.cursors.len()>1,"No previous page")?;
            let last=s.cursors.pop().unwrap();
            if let Err(e)=read_page(peer,s,root,weak){s.cursors.push(last);return Err(e);}
        }
        Command::Exit(_) | Command::ExitStatus(_) | Command::ExitReturn => {
            use desktop_shell::ExitPrompt;
            let receipt = if peer.exit_pending() {
                if let Some(reason) = peer.exit_return_reason() {
                    let return_to_app = matches!(cmd, Command::ExitReturn);
                    let Some(receipt) = peer.resolve_exit_return(data, return_to_app)? else {
                        if return_to_app {
                            post(weak, |ui| {
                                ui.set_status("退出未完成，请检查后重试。".into());
                                ui.set_ready(true);
                            });
                        } else {
                            show_exit_return(weak, reason);
                        }
                        return Ok(true);
                    };
                    receipt
                } else {
                    let attempt = match cmd { Command::ExitStatus(attempt) => attempt, _ => None };
                    peer.resume_exit(data, attempt, || confirm_exit(weak, ExitPrompt::Retry))?
                }
            } else {
                let Command::Exit(input)=cmd else{return Err("No exit transaction to check".into())};
                if let Err(error)=blank_sessions::save_for_exit(s,&input,root,data,policy,peer,weak){
                    let pending=s.recovery.pending();
                    post(weak,move|ui|ui.set_recovery_pending(pending));
                    status(weak,format!("本次活动条件未能确认保存：{error}"));
                    if !confirm_exit(weak,ExitPrompt::ActivityRecovery(error.to_string())){return Ok(true);}
                }
                let Ok(snapshot) = peer.inspect_exit() else {
                    status(weak, "无法确认查找状态，请稍后再退出。".into());
                    return Ok(true);
                };
                if snapshot["hasWork"] == true && !confirm_exit(weak, ExitPrompt::ActiveScan) {
                    return Ok(true);
                }
                if let Err(error) = virtual_stream::preserve(weak) {
                    status(weak, error.to_string());
                    return Ok(true);
                }
                if !exit_still_available(weak) { return Ok(true); }
                let Some(receipt) = peer.commit_exit(data, snapshot, || post(weak, |u| {
                    u.set_exit_preparing(false);
                    u.set_exit_pending(true);
                }))? else {
                    show_exit_return(weak, peer.exit_return_reason().ok_or("Exit return reason missing")?);
                    return Ok(true);
                };
                receipt
            };
            // The Host drains its view leases on committed exit. Keep the view intact until then.
            if let Some(proof) = s.workspace.proof() {
                let _ = evidence(root, "workspace-view-closed", &json!({"savedId":proof["savedId"],"viewId":proof["viewId"]}));
            }
            if !preview_entry::enabled() {
                std::fs::write(root.join("desktop-exit.json"), serde_json::to_vec_pretty(&receipt)?)?;
            }
            post(weak, |ui| {
                ui.invoke_window_layout(true);
                show_session_end_notice(&ui);
                ui.set_ready(false);
                let _ = slint::quit_event_loop();
            });
            return Ok(false);
        }
    }
    Ok(true)
}
fn worker(root:PathBuf,package:PathBuf,data:PathBuf,profiles:bool,endpoint:String,runtime:Option<PathBuf>,scope:Option<Scope>,conditions:Option<scan_conditions::Conditions>,policy:Policy,pending:Option<data_location::Pending>,mcp_available:bool,weak:slint::Weak<SearchWindow>,rx:mpsc::Receiver<Command>,location_cancel:Arc<AtomicBool>,menu_shell_page:Arc<Mutex<result_shell::MenuPage>>){
    let migrating=pending.is_some();
    let mut activation_confirmed=false;
    let result=(||->Result<()>{
        let attempt=if let Some(pending)=pending{
            let attempt=pending.begin(&root,&data)?;
            evidence(&root,"data-migration-attempted",&json!({"path":data,"endpoint":endpoint}))?;
            Some(attempt)
        }else{None};
        let launch=if mcp_available{owned_client::launch_with_mcp}else{owned_client::launch_with_mode};
        let mut peer=launch(&package.join("core/Search.CoreHost.exe"),&data,
            &format!(r"\\.\pipe\{endpoint}"),&root.join("desktop-host"),runtime.as_deref(),!preview_entry::enabled())?;
        let mut state=State::new();state.scope=scope;state.conditions_valid=conditions.is_some();state.conditions=conditions.unwrap_or_default();
        state.menu_shell_page = menu_shell_page;
        state.location_cancel = location_cancel;
        state.sessions.initialize(&data);
        state.common_exclusions = common_exclusions::load(&data);
        state.opened_controls.reload(&data);
        state.navigation.publish(&state,&weak);
        let startup=(||->Result<()>{
            require(peer.call("ping",json!({}))?==true,"后台未就绪")?;
            history(&mut peer,&mut state.history,&root,&weak,0,"")?;
            if let Some(attempt)=attempt{
                attempt.confirm(&root,&data)?;
                activation_confirmed=true;
                let _=evidence(&root,"data-migration-activated",&json!({"path":data,"endpoint":endpoint,"historyReadback":true}));
            }
            let _ = state.public_filters.reload(&mut peer);
            state.public_filters.publish_notice(&weak);
            state.render_dynamic_locations(&weak);
            if let Err(error) = refresh_search_rules(&mut peer, &data, &weak) {
                let _ = evidence(&root, "search-rule-catalog-unavailable", &json!({"reason":error.to_string()}));
            }
            Ok(())
        })();
        if let Err(error)=startup{
            if migrating{
                // Only a normal idle shutdown is permitted. If it cannot
                // be established, keep the attempted pointer and report
                // the unresolved target; do not force-kill or auto-switch.
                let closed=peer.close(&data);
                let _=evidence(&root,"data-migration-start-failed",&json!({"reason":error.to_string(),"targetClosed":closed.is_ok()}));
            }
            return Err(error);
        }
        result_annotations::publish_recovery(&data,&weak);
        state.pending_start.reload(&data);
        state.pending_start.publish(&weak);
        let recovery=blank_sessions::initialize(&mut state,&root,&data,&policy,&mut peer,&weak);
        post(&weak,move|u|{u.set_status(recovery.into());u.set_ready(true);u.set_busy(false);u.invoke_receive_launch();});
        loop{
            // No spinning, no unconditional sleep inside the start operation.
            // A bounded mailbox lets the user request controls/history between
            // status calls. Poll due work even when commands keep arriving.
            let due = if peer.exit_pending() {
                None
            } else {
                if state.index.running(){state.index.due()}else{state.poll_due().or_else(||state.index.due())}
            };
            let next=if let Some(due)=due{
                if due<=Instant::now(){None}else{
                    match rx.recv_timeout(due.saturating_duration_since(Instant::now())){
                        Ok(cmd)=>Some(cmd),Err(mpsc::RecvTimeoutError::Timeout)=>None,Err(mpsc::RecvTimeoutError::Disconnected)=>break
                    }
                }
            }else{match rx.recv(){Ok(cmd)=>Some(cmd),Err(_)=>break}};
            let tracked_operation = next.as_ref().and_then(command_exit_notice).is_some();
            let exiting = matches!(&next, Some(Command::Exit(_) | Command::ExitStatus(_) | Command::ExitReturn));
            let retry_requested = matches!(&next, Some(Command::ExitStatus(Some(_))));
            let return_requested = matches!(&next, Some(Command::ExitReturn));
            if peer.exit_pending() && !matches!(&next, Some(Command::ExitStatus(_) | Command::ExitReturn)) {
                if tracked_operation { post(&weak, |ui| ui.set_exit_operation_notice("".into())); }
                match next {
                    Some(Command::DetachedVisual(work)) => work.reject(),
                    Some(Command::DetachedText(work)) => work.reject(),
                    Some(Command::ReturnDetachedText(work)) => work.reject(),
                    Some(Command::SaveResultCopy(_)) => result_save_copy::release(&weak),
                    Some(Command::ResultThumbnails(work)) => work.reject(),
                    _ => {},
                }
                continue;
            }
            let was_command=next.is_some();
            let menu_request = match &next {
                Some(Command::SelectForRuleMenu(action, request)) =>
                    Some((request.clone(), matches!(action, rule_workspace::Action::Save(..)))),
                _ => None,
            };
            let management_return=matches!(&next,Some(Command::RuleBatch(..)|Command::RulePackage(
                rule_packages::Action::Backup(..)|rule_packages::Action::ReviewRollback)));
            let import_return=matches!(&next,Some(Command::ReadRulePackage(
                rule_packages::Action::Picked(_)|rule_packages::Action::Inspect(_),_)
                |Command::RulePackage(rule_packages::Action::Selected(..))));
            let starting=matches!(&next,Some(Command::Starting(..)));
            let handles_busy = matches!(&next, Some(
                Command::ConditionPicker(blank_sessions::FileAction::Prepare(..) | blank_sessions::FileAction::Choose(..))
                | Command::PortableSave(portable_workspace::save::Action::Save(..) | portable_workspace::save::Action::Reconcile | portable_workspace::save::Action::End(_))
                | Command::RefreshTaskHint(..) | Command::ReadTray(..)
                | Command::RuleExamples(..)
                | Command::LocationLists(location_lists::Action::PrepareSave { .. })
                | Command::CheckFolderCondition(_)
                | Command::PublicFilters(_)
                | Command::InputIndex(_)
                | Command::Mcp(mcp_access::Action::Connection(_) | mcp_access::Action::Job(_, _, _) | mcp_access::Action::AllJobs)
                | Command::SelectResultContext { preview: None, .. }
                | Command::SelectResultGesture { .. }
                | Command::DragResults { .. }
                | Command::AutoRefreshActive(..)
                | Command::ReadResultSnippet { .. }
                | Command::ReadAnnotationColumns { .. }
                | Command::ClearSelection(_)
                | Command::DetachedVisual(_)
                | Command::DetachedText(_)
                | Command::ReturnDetachedText(_)
                | Command::StageOpenWith { .. }
                | Command::SaveResultCopy(_)
                | Command::ExportResults { target: result_export::Target::Clipboard, .. }
                | Command::ResultThumbnails(_)
                | Command::Index(index_workspace::Action::Choose | index_workspace::Action::SelectMany(_), _)
            ));
            let outcome=match next{Some(cmd)=>execute(&mut peer,&mut state,cmd,&root,&package,&data,profiles,&policy,&weak),None=>{
                if state.index.running() {
                    state.index.poll(&mut peer,&root,&weak).map(|_| {
                        input_index::publish_catalog(&mut state.index, &weak);
                        true
                    })
                } else { poll_job(&mut peer,&mut state,&root,&weak).map(|_|true) }
            }};
            if tracked_operation { post(&weak, |ui| ui.set_exit_operation_notice("".into())); }
            if starting {
                if outcome.is_err() && state.pending_start.blocked(){state.pending_start.reload(&data);}
                state.pending_start.publish(&weak);
            }
            match outcome{
                Err(error) if starting && state.pending_start.blocked() && !peer.exit_pending()=>{
                    let message=format!("扫描准备状态尚未确认，请核对原操作。{error}");
                    post(&weak,move|ui|{ui.set_busy(false);ui.set_start_pending_notice(message.clone().into());ui.set_status(message.into());});
                }
                Ok(false)=>break,
                Ok(true) => {
                    if was_command && !handles_busy {
                        let exit_ended = exiting && !peer.exit_pending();
                        post(&weak, move |u| {
                            u.set_busy(false);
                            if let Some((request, saved)) = menu_request { request.run(&u, saved); }
                            if (management_return || import_return) && rule_menu_ready(&u) && !u.get_rule_import_open() {
                                if management_return { u.invoke_focus_rule_management(); }
                                else { u.set_rule_source_return(3); }
                            }
                            if exit_ended {
                                u.set_exit_preparing(false);
                                u.set_exit_pending(false);
                                u.set_exit_return_message("".into());
                                finish_deferred_session_notice(&u);
                            }
                        });
                    }
                }
                Err(e)=>{
                    // A lost mutating response is unknown. Never silently
                    // submit another start or re-send an exit transaction.
                    let pending = peer.exit_pending();
                    let retry = e.downcast_ref::<owned_client::ExitCleanupFailed>().map(|failure| failure.0);
                    let changed = e.is::<owned_client::ExitStatusChanged>();
                    if pending && retry.is_none() && !changed {
                        eprintln!("Original Host exit pending: {e}");
                    }
                    let message = format!("操作未完成：{e}");
                    post(&weak, move |u| {
                        u.set_can_pause(false);
                        u.set_can_resume(false);
                        u.set_can_stop(false);
                        u.set_exit_return_message("".into());
                        u.set_exit_retry_attempt(retry.map(|attempt| attempt.to_string()).unwrap_or_default().into());
                        u.set_exit_status_changed(changed);
                        u.set_exit_preparing(false);
                        u.set_exit_pending(pending);
                        if pending || !exiting { u.set_ready(false); }
                        u.set_busy(false);
                        if pending && (return_requested || ((retry.is_some() || changed) && retry_requested)) {
                            u.invoke_focus_exit_status();
                        }
                        if !pending {
                            if u.get_section() == 5 { u.set_data_status(message.clone().into()); }
                            u.set_status(message.into());
                            if exiting { finish_deferred_session_notice(&u); }
                        }
                    });
                    if !pending && !exiting { break; }
                }
            }
        }
        Ok(())
    })();
    if let Err(e)=result{
        let message=if migrating&&!activation_confirmed{
            format!("新数据位置启动未确认：{e}。原数据保留；请关闭并重新打开软件，检查迁移恢复选择。")
        }else{format!("后台连接失败：{e}")};
        status(&weak,message.clone());
        post(&weak,move|u|{u.set_ready(false);u.set_busy(false);u.set_workspace_loading(false);u.set_workspace_importing(false);if migrating&&!activation_confirmed{u.set_section(5);u.set_data_status(message.into());}});
    }
}
fn submit_workspace_read(ui:&SearchWindow,tx:&mpsc::SyncSender<Command>,cancel:&AtomicBool,action:portable_workspace::Action){
    if ui.get_busy() || (ui.get_scanning() && !matches!(&action,
        portable_workspace::Action::Copy(..)|portable_workspace::Action::CheckImport(..))){return;}
    cancel.store(false,Ordering::Release);
    submit(ui,tx,Command::Workspace(action));
    ui.set_workspace_loading(ui.get_busy());
}
fn finish_quick_query(ui:&SearchWindow,superseded:&AtomicBool,error:Option<String>){
    ui.set_result_quick_in_flight(false);
    if !ui.get_result_quick_dirty() {ui.set_result_quick_pending(false);}
    let failed=!superseded.load(Ordering::Acquire) && !ui.get_result_quick_pending() && error.is_some();
    ui.set_result_quick_failed(failed && ui.get_result_quick_dirty());
    if let Some(error)=error.filter(|_|failed) {
        ui.set_status(format!("未更新结果筛选：{error}。原结果保留。").into());
    }
}

fn wire_result_sort(ui:&SearchWindow,tx:&mpsc::SyncSender<Command>){
    let window=ui.as_weak();
    let sender=tx.clone();
    ui.on_apply_result_quick(move|text,revision|{
        let Some(ui)=window.upgrade() else{return;};
        let superseded=Arc::new(AtomicBool::new(false));
        let stop=superseded.clone();
        ui.on_supersede_quick_query(move||stop.store(true,Ordering::Release));
        submit(&ui,&sender,Command::ApplyResultQuick(text.into(),revision.into(),superseded));
        if !ui.get_busy(){ui.set_result_quick_in_flight(false);}
    });
    let window = ui.as_weak();
    let sender = tx.clone();
    ui.on_sort_result_column(move |sort| {
        if let Some(ui) = window.upgrade() {
            if !ui.get_result_page_ready() || ui.get_body_composing() || ui.get_result_quick_too_long()
                || ui.get_owned_dialog_open() { return; }
            let quick=ui.get_result_quick_dirty().then(||ui.get_result_quick_text().into());
            ui.set_result_quick_pending(false);
            ui.set_result_quick_in_flight(true);
            submit(&ui, &sender, Command::SortResultColumn(sort, ui.get_page_revision().into(),quick));
            if !ui.get_busy() {ui.set_result_quick_in_flight(false);}
        }
    });
}
fn opened_menu_available(ui:&SearchWindow, origin:i32)->bool {
    matches!(origin,0|1) && ui.get_section()==origin && ui.get_ready() && !ui.get_busy()
        && !ui.get_exit_pending() && !ui.get_exit_preparing() && !ui.get_owned_dialog_open()
        && !ui.get_index_running() && !ui.get_start_record_error() && ui.get_start_pending_key().is_empty()
        && !ui.get_comparison_open()
}

fn submit(ui:&SearchWindow,tx:&mpsc::SyncSender<Command>,cmd:Command){
    let exit_action = ui.get_exit_pending() && matches!(&cmd, Command::ExitStatus(_) | Command::ExitReturn);
    if (!ui.get_ready() && !exit_action) || ui.get_busy() { return; }
    if ui.get_index_running() && !exit_action && !matches!(&cmd, Command::Index(index_workspace::Action::Cancel, _)) { return; }
    ui.invoke_suspend_input_index();
    ui.set_busy(true);
    let cmd = match cmd {
        Command::Start(..)|Command::StartSaved(..)|Command::StartTrial(..)|Command::StartJoint(..)|Command::StartReplay =>
            Command::Starting(Box::new(cmd),task_navigation::Position::capture(ui),
                (ui.get_inline_available() && !ui.get_inline_enabled()).then(||ui.get_rule_id().to_string())),
        other=>other,
    };
    let cmd = match cmd {
        Command::RulePackage(action @ (rule_packages::Action::Preview(_) | rule_packages::Action::Picked(_) |
            rule_packages::Action::Inspect(_))) => Command::ReadRulePackage(action, Arc::default()),
        other => other,
    };
    let cancel = match &cmd {
        Command::ReadRulePackage(_, token) => Some(token.clone()),
        Command::FileLists(job) => job.read_cancel(),
        _ => None,
    };
    let notice = command_exit_notice(&cmd);
    let preparing = matches!(&cmd, Command::Exit(_));
    if preparing { ui.set_exit_preparing(true); }
    if let Err(error) = tx.try_send(cmd) {
        if preparing { ui.set_exit_preparing(false); }
        ui.set_busy(false);
        match error {
            mpsc::TrySendError::Full(_) => ui.set_status("后台正忙，请稍后重试。".into()),
            mpsc::TrySendError::Disconnected(_) => { ui.set_ready(false);ui.set_status("后台命令无法提交，请核对连接状态".into()); }
        }
    } else if let Some(message) = notice {
        ui.on_cancel_source_read(move || {
            if let Some(token) = &cancel { token.store(true, Ordering::Release); }
        });
        ui.set_exit_operation_notice(message.into());
    }
}
fn rule_form(ui:&SearchWindow)->rule_workspace::Form{
    let scope=ui.get_rule_scope();
    rule_workspace::Form{scope:scan_conditions::BodyScope{file_name:scope.file_name,folder:scope.folder,
        per_line:scope.per_line,limit_lines:scope.limit_lines,first:scope.first.into(),last:scope.last.into()},
        organization:rule_organization::Inline::capture(ui),patches:rule_workspace::full::collect(ui),key:ui.get_rule_key().to_string(),name:ui.get_rule_name().to_string(),
        words:ui.get_rule_words().to_string(),match_case:ui.get_rule_case(),require_all:ui.get_rule_all(),whole_words:ui.get_rule_whole(),
        argument:ui.get_rule_argument().to_string(),end:ui.get_rule_end().to_string(),choice:ui.get_rule_choice().to_string(),
        separate:ui.get_rule_separate(),name_case:ui.get_rule_name_case(),full_path:ui.get_rule_full_path(),
        pattern_start:ui.get_rule_pattern_start(),pattern_end:ui.get_rule_pattern_end(),
        hashes:[ui.get_rule_hash_md5(),ui.get_rule_hash_sha1(),ui.get_rule_hash_sha256(),ui.get_rule_hash_sha512()],across_lines:ui.get_rule_across_lines()}
}
fn rule_menu_ready(ui: &SearchWindow) -> bool {
    ui.get_section() == 2 && ui.get_ready() && !ui.get_busy() && !ui.get_scanning()
        && !ui.get_index_running() && !ui.get_exit_pending() && !ui.get_exit_preparing()
        && !ui.get_owned_dialog_open()
}

fn wire_rule_delete(ui: &SearchWindow, dialog: &RuleDeleteWindow, tx: &mpsc::SyncSender<Command>) {
    use std::{cell::RefCell, rc::Rc};

    let pending = Rc::new(RefCell::new(None));
    {
        let main = ui.as_weak();
        let window = dialog.as_weak();
        let pending = pending.clone();
        ui.on_delete_saved_rule(move || {
            let (Some(ui), Some(dialog)) = (main.upgrade(), window.upgrade()) else { return; };
            let saved_name = ui.get_rule_saved_name();
            if !rule_menu_ready(&ui) || ui.get_rule_id().is_empty() || saved_name.is_empty() || pending.borrow().is_some() { return; }
            let display_name: String = saved_name.chars().take(100).map(|ch| {
                if ch.is_whitespace() || ch.is_control()
                    || matches!(ch, '“' | '”' | '\u{200b}'..='\u{200f}' | '\u{202a}'..='\u{202e}' | '\u{2060}'..='\u{206f}' | '\u{feff}') {
                    ' '
                } else {
                    ch
                }
            }).collect();
            let name = display_name.trim();
            let name = if name.is_empty() { "未命名" } else { name };
            let warning = if ui.get_rule_dirty() { "未保存的修改也会丢失。" } else { "" };
            let message = format!("删除规则集“{name}”？{warning}已完成的扫描记录会保留。");
            let selected = (ui.get_rule_id(), saved_name, rule_form(&ui));
            *pending.borrow_mut() = Some(selected.clone());
            let main = ui.as_weak();
            let window = dialog.as_weak();
            let pending = pending.clone();
            desktop_shell::after_main_redraw(&ui, move || {
                let (Some(ui), Some(dialog)) = (main.upgrade(), window.upgrade()) else { return; };
                if !rule_menu_ready(&ui)
                    || (ui.get_rule_id(), ui.get_rule_saved_name(), rule_form(&ui)) != selected {
                    pending.borrow_mut().take();
                    return;
                }
                dialog.set_ui_font(ui.get_ui_font());
                dialog.set_message(message.into());
                ui.set_owned_dialog_open(true);
                if let Err(error) = desktop_shell::show_rule_delete_window(&ui, dialog.window()) {
                    pending.borrow_mut().take();
                    ui.set_owned_dialog_open(false);
                    ui.set_rule_status(format!("无法打开删除确认：{error}").into());
                } else {
                    dialog.invoke_focus_keep();
                }
            });
        });
    }
    {
        let main = ui.as_weak();
        let window = dialog.as_weak();
        let sender = tx.clone();
        dialog.on_answer(move |delete| {
            let (Some(ui), Some(dialog)) = (main.upgrade(), window.upgrade()) else { return; };
            let Some((id, name, before)) = pending.borrow_mut().take() else { return; };
            desktop_shell::hide_owned_window(&ui, dialog.window());
            ui.set_owned_dialog_open(false);
            if ui.get_rule_source_route() == 8 { ui.set_rule_source_return(8); }
            if delete && rule_menu_ready(&ui) && ui.get_rule_id() == id
                && ui.get_rule_saved_name() == name && rule_form(&ui) == before {
                submit(&ui, &sender, Command::Rules(rule_workspace::Action::DeleteSaved(id.into())));
            }
        });
    }
    let window = dialog.as_weak();
    dialog.window().on_close_requested(move || {
        if let Some(dialog) = window.upgrade() { dialog.invoke_answer(false); }
        slint::CloseRequestResponse::KeepWindowShown
    });
}

fn track_hint_model<T: Clone + 'static>(model: &ModelRc<T>) {
    let tracker = model.model_tracker();
    tracker.track_row_count_changes();
    for row in 0..model.row_count() { tracker.track_row_data_changes(row); }
}
fn track_hint_selected_rule(model: &ModelRc<ScanRuleRow>, selected: i32) {
    let tracker = model.model_tracker();
    tracker.track_row_count_changes();
    if let Ok(row) = usize::try_from(selected) {
        if row < model.row_count() { tracker.track_row_data_changes(row); }
    }
}

#[cfg(test)]
#[test]
fn task_hint_tracker_observes_model_edits() {
    let values = Rc::new(VecModel::from(vec![SharedString::from("first")]));
    let model: ModelRc<SharedString> = values.clone().into();
    let tracker = Box::pin(i_slint_core::properties::PropertyTracker::<false>::default());
    tracker.as_ref().evaluate_as_dependency_root(|| track_hint_model(&model));
    assert!(!tracker.is_dirty());
    values.set_row_data(0, "changed".into());
    assert!(tracker.is_dirty());
    tracker.as_ref().evaluate_as_dependency_root(|| track_hint_model(&model));
    values.push("second".into());
    assert!(tracker.is_dirty());
}
#[cfg(test)]
#[test]
fn task_hint_tracker_ignores_unselected_rule_changes() {
    let rows = Rc::new(VecModel::from(vec![ScanRuleRow::default(), ScanRuleRow::default()]));
    let model: ModelRc<ScanRuleRow> = rows.clone().into();
    let tracker = Box::pin(i_slint_core::properties::PropertyTracker::<false>::default());
    tracker.as_ref().evaluate_as_dependency_root(|| track_hint_selected_rule(&model, 0));
    rows.set_row_data(1, ScanRuleRow { key: "other".into(), ..Default::default() });
    assert!(!tracker.is_dirty());
    rows.set_row_data(0, ScanRuleRow { key: "selected".into(), ..Default::default() });
    assert!(tracker.is_dirty());
}

fn wire_task_hint(ui: &SearchWindow, tx: &mpsc::SyncSender<Command>) {
    let weak = ui.as_weak();
    let tracker = Rc::new(Box::pin(i_slint_core::properties::PropertyTracker::<false, _>::new_with_dirty_handler(move || {
        let weak = weak.clone();
        let _ = slint::invoke_from_event_loop(move || {
            if let Some(ui) = weak.upgrade() { ui.invoke_schedule_task_hint(); }
        });
    })));
    let timer = Rc::new(slint::Timer::default());
    let weak = ui.as_weak();
    ui.on_schedule_task_hint(move || {
        let weak = weak.clone();
        timer.start(slint::TimerMode::SingleShot, std::time::Duration::from_millis(200), move || {
            if let Some(ui) = weak.upgrade() { ui.invoke_refresh_task_hint(); }
        });
    });
    let weak = ui.as_weak();
    let sender = tx.clone();
    ui.on_refresh_task_hint(move || {
        let Some(ui) = weak.upgrade() else { return };
        let (ready, busy, revision, active, input) = tracker.as_ref().as_ref().evaluate_as_dependency_root(|| {
            let ready = ui.get_ready();
            let busy = ui.get_busy();
            let revision = ui.get_page_revision().to_string();
            let active = ui.get_active_id().to_string();
            let _ = (ui.get_dynamic_definition_key(), ui.get_result_scope_label(), ui.get_scope_live(),
                ui.get_public_dynamic_locations(), ui.get_public_filter_hint(), ui.get_public_filter_group_count(),
                ui.get_public_filter_definition_key());
            if !ready || busy || (revision.is_empty() && active.is_empty()) {
                return (ready, busy, revision, active, None);
            }
            track_hint_model(&ui.get_scan_word_terms());
            track_hint_selected_rule(&ui.get_scan_rule_modes(), ui.get_scan_body_mode());
            track_hint_model(&ui.get_scan_rule_picked());
            track_hint_model(&ui.global::<AdvancedDraft>().get_scan_folder_groups());
            let input = SearchInput::from_ui(&ui);
            (ready, busy, revision, active, Some(input))
        });
        if !ready || (revision.is_empty() && active.is_empty()) { ui.set_task_conditions_modified(false); return; }
        if busy { return; }
        let Some(input) = input else { return };
        if matches!(sender.try_send(Command::RefreshTaskHint(input, revision, active)), Err(mpsc::TrySendError::Full(_))) {
            ui.invoke_schedule_task_hint();
        }
    });
    ui.invoke_refresh_task_hint();
}

fn wire_rules(ui:&SearchWindow,tx:&mpsc::SyncSender<Command>){
    let owner=ui.as_weak();
    ui.on_inline_changed(move||if let Some(ui)=owner.upgrade(){
        ui.set_inline_notice(Default::default());
        ui.set_inline_dirty(rule_organization::Inline::changed(&ui));
    });
    use rule_workspace::Action;
    let w=ui.as_weak();let t=tx.clone();
    ui.on_open_rules(move||{if let Some(u)=w.upgrade(){u.set_section(2);submit(&u,&t,Command::Rules(Action::Load));}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_save_temporary_rule(move || {
        let Some(ui) = w.upgrade() else { return };
        if ui.get_section() != 0 || !ui.get_scan_content_enabled() { return; }
        if ui.get_rule_dirty() { ui.set_status("请先保存或放弃当前规则修改。".into()); return; }
        submit(&ui, &t, Command::SaveTemporaryRule(BodyInput::from_ui(&ui)));
    });
    let w=ui.as_weak();let t=tx.clone();
    ui.on_new_rule(move||{if let Some(u)=w.upgrade(){if !u.get_rule_dirty(){
        let text = match BodyInput::from_ui(&u).body() {
            scan_conditions::Body::Words(words) => words.join("\n"),
            scan_conditions::Body::Near { .. } | scan_conditions::Body::Source(_) | scan_conditions::Body::Frozen(_) => String::new(),
        };
        u.set_rule_pane(1);submit(&u,&t,Command::Rules(Action::New(text,u.get_match_case())));
    }}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_new_name_rule(move||{if let Some(u)=w.upgrade(){if !u.get_rule_dirty(){u.set_rule_pane(1);submit(&u,&t,Command::Rules(Action::NewName));}}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_new_hash_rule(move||{if let Some(u)=w.upgrade(){if !u.get_rule_dirty(){u.set_rule_pane(1);submit(&u,&t,Command::Rules(Action::NewHash));}}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_pattern_part(move|op|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Rules(Action::PatternPart(op.to_string(),rule_form(&u))));}});
    {let w=ui.as_weak();let t=tx.clone();
    ui.on_full_part(move|key,index,op|{
        if let Some(u)=w.upgrade().filter(|u|u.get_rule_full() && u.get_rule_editable() && index>=0){
            submit(&u,&t,Command::Rules(Action::FullPart(key.into(),index as usize,op.into(),rule_form(&u))));
        }
    });}
    let w=ui.as_weak();let t=tx.clone();
    ui.on_preview_rule_import(move||{if let Some(u)=w.upgrade(){
        let file=u.get_rule_import_file();
        let action=Action::Import(rule_workspace::ImportText{
            name:u.get_rule_import_name().to_string(),
            input:if file{u.get_rule_import_path().to_string()}else{u.get_rule_import_text().to_string()},
            is_name:u.get_rule_import_name_domain(),all:u.get_rule_import_all(),from_file:file,
            encoding:u.get_rule_import_encoding().to_string(),wildcards:u.get_rule_import_wildcards(),
            normalize_quotes:u.get_rule_import_normalize_quotes(),
        });
        submit(&u,&t,Command::Rules(action));
    }});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_open_rule_source(move |rule_id, name_source| {
        if let Some(u) = w.upgrade().filter(rule_menu_ready) {
            let kind = if name_source { rule_workspace::SourceKind::Name } else { rule_workspace::SourceKind::Content };
            submit(&u, &t, Command::Rules(Action::OpenSource { rule_id: rule_id.to_string(), kind }));
        }
    });
    let w=ui.as_weak();let t=tx.clone();
    ui.on_resolve_rule_conflict(move|copy|{
        if let Some(u)=w.upgrade().filter(rule_menu_ready).filter(|u|u.get_rule_conflict()){
            submit(&u,&t,Command::Rules(Action::ResolveConflict(u.get_rule_id().into(),copy,rule_form(&u))));
        }
    });
    let w=ui.as_weak();let t=tx.clone();
    ui.on_enable_rule_body(move|enabled|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Rules(Action::EnableBody(enabled,rule_form(&u))));}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_rule_domain(move|name|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Rules(Action::Domain(name,rule_form(&u))));}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_disable_name_rule(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Rules(Action::DisableName(rule_form(&u))));}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_add_name_rule(move||{if let Some(u)=w.upgrade(){u.set_rule_pane(1);submit(&u,&t,Command::Rules(Action::AddName(rule_form(&u))));}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_full_relation(move|key,from,to|{
        if let Some(u)=w.upgrade().filter(|u|u.get_rule_full() && u.get_rule_editable() && !u.get_rule_conflict()){
            submit(&u,&t,Command::Rules(Action::FullRelation(key.into(),from.into(),to.into(),rule_form(&u))));
        }
    });
    let w=ui.as_weak();let t=tx.clone();
    ui.on_change_rule_kind(move|kind|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Rules(Action::ChangeKind(kind.to_string(),rule_form(&u))));}});
    let w=ui.as_weak();let t=tx.clone();
    let switch_pending = Arc::new(AtomicBool::new(false));
    {
        let main=ui.as_weak();
        let sender=tx.clone();
        let pending=switch_pending.clone();
        ui.on_new_blank_rule(move||{
            let Some(ui)=main.upgrade() else{return};
            if !rule_menu_ready(&ui) || ui.get_rule_import_open(){return;}
            if !ui.get_rule_dirty(){
                submit(&ui,&sender,Command::Rules(Action::Blank{save:None,discard:false}));
                return;
            }
            if pending.swap(true,Ordering::Relaxed){return;}
            let (window,sender,pending)=(ui.as_weak(),sender.clone(),pending.clone());
            let (id,before,conflict)=(ui.get_rule_id(),rule_form(&ui),ui.get_rule_conflict());
            desktop_shell::after_main_redraw(&ui,move||{
                let Some(ui)=window.upgrade() else{return};
                let current=||rule_menu_ready(&ui) && ui.get_rule_id()==id && ui.get_rule_dirty()
                    && ui.get_rule_conflict()==conflict && rule_form(&ui)==before;
                if !current(){pending.store(false,Ordering::Relaxed);return;}
                let answer=desktop_shell::confirm_rule_switch(ui.window(),conflict);
                pending.store(false,Ordering::Relaxed);
                match answer{
                    Ok(Some(save)) if current()=>submit(&ui,&sender,Command::Rules(
                        Action::Blank{save:save.then_some(before),discard:!save})),
                    Err(e)=>ui.set_rule_status(e.to_string().into()),
                    _=>{}
                }
            });
        });
    }
    {
        let main = ui.as_weak();
        let sender = tx.clone();
        let pending = switch_pending.clone();
        ui.on_copy_saved_rule(move || {
            let Some(ui) = main.upgrade() else { return; };
            if !rule_menu_ready(&ui) || ui.get_rule_id().is_empty() || ui.get_rule_saved_name().is_empty() { return; }
            let id = ui.get_rule_id();
            if !ui.get_rule_dirty() {
                submit(&ui, &sender, Command::Rules(Action::CopySaved { id: id.into(), save: None, discard: false }));
                return;
            }
            if pending.swap(true, Ordering::Relaxed) { return; }
            let window = ui.as_weak();
            let before = rule_form(&ui);
            let conflict = ui.get_rule_conflict();
            let sender = sender.clone();
            let pending = pending.clone();
            desktop_shell::after_main_redraw(&ui, move || {
                let Some(ui) = window.upgrade() else { pending.store(false, Ordering::Relaxed); return; };
                let current = || rule_menu_ready(&ui) && ui.get_rule_id() == id && ui.get_rule_dirty()
                    && ui.get_rule_conflict() == conflict && rule_form(&ui) == before;
                if !current() { pending.store(false, Ordering::Relaxed); return; }
                let choice = desktop_shell::confirm_rule_switch(ui.window(), conflict);
                pending.store(false, Ordering::Relaxed);
                match choice {
                    Ok(Some(save)) if current() => {
                        let action = Action::CopySaved { id: id.into(), save: save.then_some(before), discard: !save };
                        submit(&ui, &sender, Command::Rules(action));
                    }
                    Err(error) => ui.set_rule_status(error.to_string().into()),
                    _ => {}
                }
            });
        });
    }
    rule_context::wire(ui, move |id, request| {
        let Some(u) = w.upgrade() else { return };
        let command = |action, menu: Option<Box<rule_context::Request>>| match menu {
            Some(menu) => Command::SelectForRuleMenu(action, menu),
            None => Command::Rules(action),
        };
        let current = u.get_rule_id();
        if id == current || u.get_section() != 2 || !u.get_ready() || u.get_busy()
            || u.get_scanning() || u.get_index_running() || u.get_exit_pending() { return; }
        let target = id.to_string();
        if !u.get_rule_dirty() {
            submit(&u, &t, command(Action::Select(target), request));
            return;
        }
        if switch_pending.swap(true, Ordering::Relaxed) { return; }
        let pending = switch_pending.clone();
        let sender = t.clone();
        let before = rule_form(&u);
        let conflicted = u.get_rule_conflict();
        // Let the owner repaint and finish handling input before Windows
        // enters the native dialog's message loop.
        let window = u.as_weak();
        desktop_shell::after_main_redraw(&u, move || {
            let Some(u) = window.upgrade() else { return };
            let still_editing = || u.get_rule_id() == current && u.get_section() == 2
                && request.as_ref().is_none_or(|menu| menu.before_switch(&u))
                && u.get_ready() && !u.get_busy() && !u.get_scanning() && !u.get_index_running()
                && !u.get_exit_pending() && u.get_rule_dirty()
                && u.get_rule_conflict() == conflicted && rule_form(&u) == before;
            if !still_editing() {
                pending.store(false, Ordering::Relaxed);
                return;
            }
            let answer = desktop_shell::confirm_rule_switch(u.window(), conflicted);
            pending.store(false, Ordering::Relaxed);
            let choice = match answer {
                Ok(Some(choice)) => choice,
                Ok(None) => return,
                Err(error) => { u.set_rule_status(error.to_string().into()); return; }
            };
            if still_editing() {
                let action = if choice { Action::Save(before, Some(target)) } else { Action::DiscardTo(target) };
                submit(&u, &sender, command(action, request));
            }
        });
    });
    let w=ui.as_weak();let t=tx.clone();
    ui.on_check_rule_inputs(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Rules(Action::CheckInputs(rule_form(&u))));}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_select_node(move|id|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Rules(Action::Node(id.to_string(),rule_form(&u))));}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_structure_action(move|index|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Rules(Action::Structure(index,rule_form(&u))));}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_wrap_rule(move|kind|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Rules(Action::Wrap(kind.to_string(),rule_form(&u))));}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_add_rule_node(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Rules(Action::Add(rule_form(&u))));}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_remove_rule_node(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Rules(Action::Remove(rule_form(&u))));}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_save_rule(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Rules(Action::Save(rule_form(&u), None)));}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_discard_rule(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Rules(Action::Discard));}});
    let w=ui.as_weak();let t=tx.clone();
    ui.on_search_rule(move||{if let Some(u)=w.upgrade(){if !u.get_rule_dirty()&&!u.get_scanning(){submit(&u,&t,Command::StartSaved(SearchInput::from_ui(&u)));}}});
    let weak=ui.as_weak();let sender=tx.clone();
    ui.on_try_rule(move || {
        let Some(ui)=weak.upgrade() else {return};
        if rule_menu_ready(&ui) && !ui.get_rule_import_open() {
            if ui.get_rule_id().is_empty() {
                ui.set_status("先新建或选择一个规则集。".into());
                return;
            }
            submit(&ui,&sender,Command::StartTrial(SearchInput::from_ui(&ui),Box::new(rule_form(&ui))));
        }
    });
}
fn should_resume_result_preview(section:i32,revision:&str,deferred_revision:&str,target:&str,selected:&str,checked:bool)->bool {
    section==0 && !revision.is_empty() && revision==deferred_revision && !target.is_empty() && target!=selected && checked
}

#[cfg(test)]
#[test]
fn deferred_result_preview_only_resumes_current_checked_item() {
    assert!(should_resume_result_preview(0,"page-1","page-1","file-2","file-1",true));
    assert!(!should_resume_result_preview(0,"page-2","page-1","file-2","file-1",true));
    assert!(!should_resume_result_preview(0,"page-1","page-1","file-2","file-1",false));
    assert!(!should_resume_result_preview(0,"page-1","page-1","file-2","file-2",true));
    assert!(!should_resume_result_preview(1,"page-1","page-1","file-2","file-1",true));
    assert!(!should_resume_result_preview(0,"","","file-2","",true));
}

fn show_result_preview_loading(ui: &SearchWindow, name: SharedString) {
    ui.set_selected("".into());
    ui.set_preview_title(name);
    ui.set_preview_text("".into());
    ui.set_preview_display_path("".into());
    ui.set_preview_note("正在读取原文…".into());
}

fn install_result_window_actions(
    ui: &SearchWindow,
    tx: &mpsc::SyncSender<Command>,
    preview_timer: Rc<slint::Timer>,
    active_preview: Rc<RefCell<Option<Arc<AtomicBool>>>>,
    menu_shell: Rc<result_shell::MenuActions>,
) -> Result<()> {
    use std::time::Duration;
    use windows::Win32::UI::Input::KeyboardAndMouse::GetDoubleClickTime;

    let weak = ui.as_weak();
    ui.on_copy_preview_location(move || {
        let Some(ui) = weak.upgrade() else { return };
        if !ui.get_can_copy_preview_location() { return; }
        let path = ui.get_preview_display_path();
        if path.contains('\0') || path.encode_utf16().count() > 4 * 1024 * 1024 {
            ui.set_status("结果包含无效文字，请刷新结果后重试。".into());
            return;
        }
        let message = if desktop_shell::copy_text(ui.window(), &path).is_ok() {
            "已复制显示位置。"
        } else {
            "剪贴板暂不可用，请稍后重试。"
        };
        ui.set_status(message.into());
    });

    let weak=ui.as_weak();let sender=tx.clone();
    ui.on_explain_trial(move || {
        let Some(ui)=weak.upgrade() else {return};
        if ui.get_section()==0 && !ui.get_preview_explain_caption().is_empty() && ui.get_trial_explanation_open() && !ui.get_busy()
            && !ui.get_exit_pending() && !ui.get_selected().is_empty() {
            submit(&ui,&sender,Command::ExplainTrial(ui.get_selected().into(),ui.get_page_revision().into()));
            ui.set_trial_explanation_loading(ui.get_busy());
        }
    });
    let weak=ui.as_weak();let sender=tx.clone();
    ui.on_select_preview_basis(move |index| {
        let Some(ui)=weak.upgrade() else {return};
        if ui.get_section()==0 && ui.get_trial_explanation_open() && !ui.get_busy()
            && !ui.get_exit_pending() && !ui.get_selected().is_empty() {
            submit(&ui,&sender,Command::SelectPreviewBasis(index,ui.get_selected().into(),ui.get_page_revision().into()));
        }
    });

    let delay=Duration::from_millis(u64::from(unsafe{GetDoubleClickTime()})+20);
    ui.set_result_selection_delay_ms(delay.as_millis() as i32);
    {
        let weak = ui.as_weak();
        let sender = tx.clone();
        let timer = preview_timer.clone();
        ui.on_select_result_gesture(move |id, mode, anchor| {
            let Some(ui) = weak.upgrade() else { return; };
            if ui.get_section() != 0 || !ui.get_result_selection_available() || ui.get_owned_dialog_open()
                || ui.get_exit_pending() || ui.get_exit_preparing() || ui.get_page_revision().is_empty() { return; }
            use result_selection::Gesture;
            let gesture = match mode {
                0 => Gesture::Single,
                1 => Gesture::Toggle,
                2 | 3 => Gesture::Range { anchor: anchor.into(), extend: mode == 3 },
                4 => Gesture::All,
                _ => return,
            };
            let request = ui.get_result_gesture_request().wrapping_add(1);
            let command = Command::SelectResultGesture { revision: ui.get_page_revision().into(), id: id.into(), gesture, request };
            if sender.try_send(command).is_ok() {
                timer.stop();
                ui.set_result_gesture_request(request);
            } else {
                ui.set_status("暂时无法更新结果选择，请稍后重试。".into());
            }
        });
    }
    {
        let weak = ui.as_weak();
        let sender = tx.clone();
        let timer = preview_timer.clone();
        let active = active_preview.clone();
        ui.on_clear_result_selection(move || {
            let Some(ui) = weak.upgrade() else { return; };
            if ui.get_section() != 0 || !ui.get_result_selection_available() || ui.get_exit_preparing()
                || ui.get_exit_pending() || ui.get_owned_dialog_open() || ui.get_page_revision().is_empty() { return; }
            if sender.try_send(Command::ClearSelection(ui.get_page_revision().into())).is_err() {
                ui.set_status("暂时无法清除选择，请稍后重试。".into());
                return;
            }
            timer.stop();
            ui.set_result_gesture_request(ui.get_result_gesture_request().wrapping_add(1));
            if let Some(cancel) = active.borrow().as_ref() { cancel.store(true, Ordering::Release); }
            if ui.get_preview_visual_request_active() { ui.invoke_cancel_preview_page(); }
            ui.set_pending_preview_result("".into());
            ui.set_pending_preview_revision("".into());
            ui.set_preview_result_request_item("".into());
            ui.set_deferred_result_preview("".into());
            ui.set_deferred_result_preview_revision("".into());
        });
    }
    let opening_results = Arc::new(AtomicBool::new(false));
    let reveals = Arc::new(());
    {
        let active = opening_results.clone();
        let menu = menu_shell.clone();
        // Each queued or executing reveal owns one additional reference.
        let queued = Arc::downgrade(&reveals);
        ui.on_result_shell_active(move || active.load(Ordering::Acquire) ||
            queued.strong_count() > 1 || menu.active());
    }
    {
        let pending = opening_results.clone();
        let owner = ui.as_weak();
        let sender = tx.clone();
        ui.on_open_selected_results(move || {
            let Some(ui) = owner.upgrade() else { return; };
            let current = |ui: &SearchWindow| ui.get_section() == 0 && !ui.get_exit_preparing() && !ui.get_exit_pending()
                && !ui.get_owned_dialog_open() && ui.get_result_selection_available()
                && ui.get_result_page_selected() > 0 && !ui.get_page_revision().is_empty();
            let open = |ui: &SearchWindow, sender: &mpsc::SyncSender<Command>, command| {
                if ui.get_busy() {
                    if sender.try_send(command).is_err() { ui.set_status("暂时无法打开所选结果，请稍后再试。".into()); }
                } else { submit(ui, sender, command); }
            };
            if !current(&ui) { return; }
            if ui.get_result_page_excluded_member() {
                ui.set_status(result_selection::EXCLUDED_MEMBER.into());
                return;
            }
            let ids = ui.get_results().iter().filter(|row| row.checked).map(|row| row.key.to_string()).collect::<Vec<_>>();
            let Some(opening) = ResultOpening::begin(&pending) else { return; };
            open(&ui, &sender, Command::OpenSelectedResults { opening, revision: ui.get_page_revision().into(),
                ids, gesture: ui.get_result_gesture_request(), only: None });
        });
    }
    {
        let owner=ui.as_weak();
        let sender=tx.clone();
        ui.on_add_result_folder_filter(move||{
            let Some(ui)=owner.upgrade() else{return;};
            let revision=ui.get_page_revision();
            let anchor=ui.get_result_menu_target();
            if ui.get_section()!=0||!ui.get_result_selection_available()||ui.get_exit_pending()||ui.get_exit_preparing()
                ||ui.get_owned_dialog_open()||ui.get_result_applied_view()!=1||!ui.get_result_menu_can_filter_folder()
                ||anchor.is_empty()||revision.is_empty()||ui.get_result_menu_revision()!=revision{return;}
            let ids=ui.get_results().iter().filter(|row|row.checked).map(|row|row.key.to_string()).collect();
            let command=Command::ChangeResultFolders { edit:ResultFilterEdit::capture(&ui,revision), action:ResultFolderAction::Add {anchor:anchor.into(),ids} };
            if ui.get_busy(){
                if sender.try_send(command).is_err(){ui.set_status("暂时无法添加文件夹筛选，请重新打开菜单。".into());}
            }else{submit(&ui,&sender,command);}
        });
    }
    {
        let owner=ui.as_weak();
        let sender=tx.clone();
        ui.on_remove_result_folder_filter(move|path|{
            if let Some(ui)=owner.upgrade().filter(|ui|ui.get_section()==0&&ui.get_result_selection_available()&&!ui.get_busy()
                &&!ui.get_owned_dialog_open()&&!ui.get_exit_pending()&&!ui.get_exit_preparing()&&ui.get_result_applied_view()==1){
                submit(&ui,&sender,Command::ChangeResultFolders { edit:ResultFilterEdit::capture(&ui,ui.get_page_revision()), action:ResultFolderAction::Remove(path.into()) });
            }
        });
    }
    {
        let weak=ui.as_weak();
        let timer=preview_timer.clone();
        ui.on_schedule_result_preview(move |id| {
            let Some(ui) = weak.upgrade() else { return };
            if ui.get_section() != 0 || !ui.get_ready() || ui.get_index_running() { return; }
            ui.set_deferred_result_preview(id.clone());
            ui.set_deferred_result_preview_revision(ui.get_page_revision());
            if !ui.get_result_preview_enabled() { timer.stop(); return; }
            if ui.get_owned_dialog_open() || (ui.get_busy() && !ui.get_result_selection_available()) {
                ui.set_pending_preview_result(id);
                ui.set_pending_preview_revision(ui.get_page_revision());
                return;
            }
            if ui.get_busy() {
                ui.invoke_preview(id);
                ui.set_compact_pane(1);
                return;
            }
            let revision = ui.get_page_revision();
            let weak = weak.clone();
            timer.start(slint::TimerMode::SingleShot, delay, move || {
                let Some(ui) = weak.upgrade() else { return };
                if ui.get_section() != 0 || !ui.get_result_preview_enabled() || ui.get_page_revision() != revision { return; }
                if ui.get_owned_dialog_open() || !ui.get_result_selection_available() {
                    ui.set_pending_preview_result(id.clone());
                    ui.set_pending_preview_revision(revision.clone());
                } else {
                    ui.invoke_preview(id.clone());
                    ui.set_compact_pane(1);
                }
            });
        });
    }
    {
        let weak = ui.as_weak();
        let sender = tx.clone();
        let timer = preview_timer.clone();
        let shell = menu_shell.clone();
        ui.on_prepare_result_menu(move |id| {
            let Some(ui) = weak.upgrade() else { return; };
            ui.set_result_menu_target("".into());
            ui.set_result_menu_revision("".into());
            ui.set_result_system_menu_ready(false);
            if ui.get_section() != 0 || !ui.get_result_selection_available()
                || ui.get_owned_dialog_open() || ui.get_exit_pending() || ui.get_exit_preparing() { return; }
            let revision = ui.get_page_revision();
            if revision.is_empty() { return; }
            if id.is_empty() {
                result_clipboard::prepare_menu(&ui);
                ui.set_result_menu_revision(revision);
                return;
            }
            let rows = ui.get_results();
            let Some(row) = rows.iter().find(|row| row.key == id) else { return; };
            let selection_request = (!row.checked).then(|| ui.get_result_menu_selection_request().wrapping_add(1));
            if let Some(request) = selection_request {
                if !ui.get_result_preview_enabled() {
                    ui.set_deferred_result_preview(id.clone());
                    ui.set_deferred_result_preview_revision(revision.clone());
                }
                let needs_preview = ui.get_result_preview_enabled() && (ui.get_selected() != id || !ui.get_pending_preview_result().is_empty());
                // Keep selection and its initial read in one worker slot. An in-flight read
                // already has a cancellation and latest-request path.
                let preview = (needs_preview && !ui.get_busy()).then(|| Arc::new(AtomicBool::new(false)));
                let command = Command::SelectResultContext {
                    revision: revision.to_string(), id: id.to_string(), request, preview: preview.clone(),
                };
                if sender.try_send(command).is_err() {
                    ui.set_status("暂时无法更新结果选择，请重新打开菜单。".into());
                    return;
                }
                for (index, mut row) in rows.iter().enumerate() {
                    let checked = row.key == id;
                    if row.checked != checked {
                        row.checked = checked;
                        rows.set_row_data(index, row);
                    }
                }
                ui.set_selected_count(1);
                result_selection::publish_page(&ui);
                ui.set_result_gesture_request(ui.get_result_gesture_request().wrapping_add(1));
                ui.set_result_menu_notice("".into());
                if let Some(cancel) = preview {
                    timer.stop();
                    ui.invoke_suspend_input_index();
                    ui.set_busy(true);
                    active_preview.replace(Some(cancel));
                    ui.set_preview_result_request_item(id.clone());
                    show_result_preview_loading(&ui, row.name);
                } else if needs_preview {
                    ui.invoke_preview(id.clone());
                    if ui.get_pending_preview_result() == id {
                        show_result_preview_loading(&ui, row.name);
                    }
                }
            } else {
                let on_page = rows.iter().filter(|row| row.checked).count();
                ui.set_result_menu_notice(result_selection::context_notice(ui.get_selected_count() as usize, on_page).into());
            }
            result_clipboard::prepare_menu(&ui);
            let ids = rows.iter().filter(|row| row.checked).map(|row| row.key.to_string()).collect::<Vec<_>>();
            ui.set_result_system_menu_ready(shell.system_menu_available(revision.as_str(), &ids));
            ui.set_result_menu_revision(revision);
            ui.set_result_menu_target(id);
            if let Some(request) = selection_request { ui.set_result_menu_selection_request(request); }
        });
    }
    {
        let owner = ui.as_weak();
        let sender = tx.clone();
        let cancellation = std::rc::Rc::new(std::cell::RefCell::new(Arc::new(AtomicBool::new(false))));
        let token = cancellation.clone();
        let window = ui.as_weak();
        ui.on_cancel_result_file_copy(move || {
            if let Some(ui) = window.upgrade().filter(|ui| ui.get_result_file_copy_running()) {
                token.borrow().store(true, Ordering::Release);
                ui.set_status(if ui.get_result_drag_running() { "已取消拖出。".into() }
                    else { "正在取消复制，请稍候…".into() });
            }
        });
        let press = Rc::new(RefCell::new(None::<result_drag::Press>));
        let start = press.clone();
        let window = ui.as_weak();
        ui.on_arm_result_drag(move |key| {
            let Some(ui) = window.upgrade() else { return; };
            let captured = result_drag::Press::capture(&ui, key.into(), start.borrow().as_ref()).ok();
            start.replace(captured);
        });
        let token = cancellation.clone();
        let window = ui.as_weak();
        let drag_sender = sender.clone();
        ui.on_move_result_drag(move |key| {
            let Some(ui) = window.upgrade() else { return false; };
            if ui.get_result_file_copy_running() || !ui.get_result_selection_available() ||
                ui.get_owned_dialog_open() || ui.get_exit_pending() || ui.get_exit_preparing() ||
                ui.get_section() != 0 || !press.borrow().as_ref().is_some_and(|p| p.ready(&ui, &key)) {
                return false;
            }
            let Some(press) = press.take() else { return false; };
            let cancel = Arc::new(AtomicBool::new(false));
            if drag_sender.try_send(Command::DragResults { press, anchor: key.to_string(), cancel: cancel.clone() }).is_err() {
                ui.set_status("暂时无法拖出，请重新选择后再试。".into());
                return true;
            }
            ui.set_result_selection_anchor(key);
            token.replace(cancel.clone());
            ui.set_result_drag_running(true);
            ui.set_result_file_copy_running(true);
            ui.set_status("正在准备拖出的文件，请保持鼠标按下。".into());
            result_drag::watch(cancel, ui.as_weak());
            true
        });
        ui.on_copy_result(move |action, all| {
            let Some(ui) = owner.upgrade() else { return; };
            let revision = ui.get_page_revision();
            let anchor = ui.get_result_menu_target();
            if ui.get_section() != 0 || ui.get_exit_pending() || ui.get_exit_preparing()
                || ui.get_owned_dialog_open() || revision.is_empty() || revision != ui.get_result_menu_revision()
                || (!all && anchor.is_empty()) { return; }
            let action = match action {
                0 => result_clipboard::Action::Names,
                1 => result_clipboard::Action::Paths,
                2 => result_clipboard::Action::Files,
                3 => result_clipboard::Action::Original,
                _ => return,
            };
            if ui.get_result_file_copy_running() { return; }
            let preview = ui.get_busy() && (ui.get_preview_visual_request_active() || !ui.get_preview_result_request_item().is_empty());
            if !preview && (!ui.get_ready() || ui.get_busy() || ui.get_index_running()) { return; }
            let cancel = Arc::new(AtomicBool::new(false));
            let files = matches!(action, result_clipboard::Action::Files);
            let command = Command::CopyResult { action, all, revision: revision.into(), anchor: anchor.into(),
                cancel: cancel.clone(), gesture: ui.get_result_gesture_request() };
            if preview {
                if sender.try_send(command).is_err() {
                    ui.set_status("暂时无法复制，请稍后再试。".into());
                    return;
                }
            } else {
                submit(&ui, &sender, command);
                if !ui.get_busy() { return; }
            }
            if files {
                cancellation.replace(cancel);
                ui.set_result_file_copy_running(true);
                ui.set_status("正在准备复制的文件，按 Esc 可取消…".into());
            }
        });
    }
    {
        let owner = ui.as_weak();
        let sender = tx.clone();
        let issue_owner=ui.as_weak();
        let issue_sender=tx.clone();
        ui.on_search_issue_group(move || {
            let Some(ui)=issue_owner.upgrade() else{return;};
            if ui.get_section()!=0 || ui.get_result_applied_view()!=3 || !ui.get_result_scope_available()
                || ui.get_owned_dialog_open() || ui.get_exit_pending() || ui.get_exit_preparing() {return;}
            submit(&ui,&issue_sender,Command::CaptureResultScope(result_scope::Kind::Filtered,ui.get_page_revision().into()));
        });
        ui.on_capture_result_scope(move |scope| {
            let Some(ui) = owner.upgrade() else { return; };
            if ui.get_section() != 0 || ui.get_exit_pending() || ui.get_exit_preparing()
                || ui.get_page_revision() != ui.get_result_menu_revision() { return; }
            let kind = match scope {
                0 => result_scope::Kind::All,
                1 => result_scope::Kind::Filtered,
                2 => result_scope::Kind::Selected,
                _ => return,
            };
            let command = Command::CaptureResultScope(kind, ui.get_page_revision().into());
            if ui.get_busy() && (ui.get_preview_visual_request_active() || !ui.get_preview_result_request_item().is_empty()) {
                if sender.try_send(command).is_err() { ui.set_status("暂时无法固定结果范围，请重新打开菜单。".into()); }
            } else {
                submit(&ui, &sender, command);
            }
        });
    }
    {
        let weak = ui.as_weak();
        let latest_open = Rc::new(Cell::new(0u32));
        ui.on_open_result_menu(move |x, y| {
            let Some(ui) = weak.upgrade() else { return; };
            let target = ui.get_result_menu_target();
            let revision = ui.get_result_menu_revision();
            let request = latest_open.get().wrapping_add(1);
            latest_open.set(request);
            let latest_open = latest_open.clone();
            let weak = ui.as_weak();
            // The native Windows menu tracks synchronously. Paint the new title and
            // selection before entering that loop.
            desktop_shell::after_main_redraw(&ui, move || {
                let Some(ui) = weak.upgrade() else { return; };
                if latest_open.get() == request && ui.get_section() == 0 && !ui.get_exit_pending()
                    && !ui.get_exit_preparing() && ui.get_result_menu_target() == target && ui.get_page_revision() == revision
                {
                    ui.invoke_show_result_menu_at(x, y);
                }
            });
        });
    }
    {
        let weak = ui.as_weak();
        ui.on_open_result_column_menu(move |x, y| {
            let Some(ui) = weak.upgrade() else { return; };
            let window = weak.clone();
            desktop_shell::after_main_redraw(&ui, move || {
                if let Some(ui) = window.upgrade() {
                    ui.invoke_show_result_column_menu_at(x, y);
                }
            });
        });
    }
    {
        let weak = ui.as_weak();
        let shell = menu_shell.clone();
        ui.on_show_result_properties(move || {
            let Some(ui) = weak.upgrade() else { return; };
            let revision = ui.get_page_revision();
            let anchor = ui.get_result_menu_target();
            if ui.get_section() != 0 || !ui.get_result_preview_available() || ui.get_owned_dialog_open()
                || ui.get_exit_preparing() || ui.get_exit_pending() || revision.is_empty()
                || revision != ui.get_result_menu_revision() || anchor.is_empty() { return; }
            if ui.get_result_copy_has_contained() {
                ui.set_status("内部文件暂不能执行此操作。".into());
                return;
            }
            let ids = ui.get_results().iter().filter(|row| row.checked).map(|row| row.key.to_string()).collect::<Vec<_>>();
            if ids.iter().any(|id| id == anchor.as_str()) {
                shell.properties(&ui, revision.into(), ids);
            }
        });
    }
    {
        let weak = ui.as_weak();
        let shell = menu_shell.clone();
        ui.on_show_result_system_menu(move |x, y| {
            let Some(ui) = weak.upgrade() else { return; };
            let revision = ui.get_page_revision();
            let anchor = ui.get_result_menu_target();
            if ui.get_section() != 0 || !ui.get_result_preview_available() || ui.get_owned_dialog_open()
                || ui.get_exit_preparing() || ui.get_exit_pending() || revision.is_empty()
                || revision != ui.get_result_menu_revision() || anchor.is_empty() || !ui.get_result_system_menu_ready() { return; }
            let ids = ui.get_results().iter().filter(|row| row.checked).map(|row| row.key.to_string()).collect::<Vec<_>>();
            if !ids.iter().any(|id| id == anchor.as_str()) { return; }
            match desktop_shell::screen_point(ui.window(), x, y) {
                Ok(position) => shell.system_menu(&ui, revision.into(), ids, position),
                Err(error) => ui.set_status(error.to_string().into()),
            }
        });
    }
    {
        let weak=ui.as_weak();
        let send=tx.clone();
        let original_menu=menu_shell.clone();
        let owner=ui.as_weak();
        ui.on_open_original(move |id|{
            let Some(ui)=owner.upgrade() else{return;};
            if ui.get_result_menu_target()!=id || ui.get_page_revision()!=ui.get_result_menu_revision()
                || ui.get_owned_dialog_open() || !ui.get_result_copy_single_contained() || ui.get_result_page_excluded_member(){return;}
            original_menu.open_original(&ui,&id);
        });
        ui.on_result_shell(move |id,reveal| {
            preview_timer.stop();
            let Some(ui) = weak.upgrade() else { return; };
            if ui.get_exit_pending() || ui.get_exit_preparing() || ui.get_owned_dialog_open() { return; }
            let revision = ui.get_page_revision();
            if ui.get_section() != 0 || !ui.get_result_selection_available() ||
                ui.get_result_menu_target() != id || ui.get_result_menu_revision() != revision { return; }
            let ids = ui.get_results().iter().filter(|row| row.checked).map(|row| row.key.to_string()).collect::<Vec<_>>();
            if !ids.iter().any(|key| key == id.as_str()) { return; }
            let gesture = ui.get_result_gesture_request();
            let command = if reveal {
                Command::RevealResults { revision: revision.into(), ids, gesture, activity: reveals.clone() }
            } else {
                let Some(opening) = ResultOpening::begin(&opening_results) else { return; };
                Command::OpenSelectedResults { opening, revision: revision.into(), ids, gesture, only: Some(id.into()) }
            };
            if ui.get_busy() {
                if send.try_send(command).is_err() { ui.set_status("暂时无法处理文件，请稍后再试。".into()); }
            } else { submit(&ui, &send, command); }
        });
    }
    detached_visual::wire(ui, tx);
    detached_text::wire(ui, tx);
    Ok(())
}

fn main()->Result<()>{
    let args:Vec<_>=std::env::args_os().skip(1).collect();
    let interactive=preview_entry::production() && std::env::var_os("SEARCHTOOL_STARTUP_ENTRY").is_some()
        && args.get(1).is_some_and(|v| v!="--background" && v!="--desktop-mcp-bridge");
    let result=run_desktop(args);
    if let Err(error)=&result {
        if interactive {
            use windows::{core::HSTRING,Win32::UI::WindowsAndMessaging::{MessageBoxW,MB_OK,MB_ICONERROR}};
            unsafe { MessageBoxW(None,&HSTRING::from(error.to_string()),&HSTRING::from("SearchTool"),MB_OK|MB_ICONERROR); }
        }
    }
    result
}

fn run_desktop(args:Vec<std::ffi::OsString>)->Result<()>{
    let production_data=preview_entry::production();
    let mut mcp_bridge=None;
    let mut background=false;
    let mut request=launch_request::Request::default();
    let mut startup=None;
    let mut explorer_launcher=None;
    if production_data{
        require(args.first().is_some_and(|arg|arg=="--bound-production"),"请从绑定的正式数据入口打开软件")?;
        let launcher=std::env::var_os("SEARCHTOOL_STARTUP_ENTRY");
        let arguments=match &args[1..] {
            [rest @ ..,flag,path] if flag=="--desktop-mcp-bridge" => {
                mcp_bridge=mcp_access::bridge_path(Path::new(path)).ok();
                rest
            }
            rest=>rest,
        };
        if launcher.is_some() {
            request=launch_request::parse(arguments)?;
            background=request.background;
        } else if !arguments.is_empty() { return production_upgrade::run(arguments); }
        explorer_launcher=launcher.as_ref().map(PathBuf::from);
        startup=launcher.map(|path|startup_registration::Registration::new(path.into()).map_err(|error|error.to_string()));
    }
    let preview=if preview_entry::enabled(){
        require(production_data||(args.len()==1&&args[0]=="--bound-preview"),"请从绑定的预览启动器打开软件")?;
        match preview_entry::open_or_forward(startup.is_some().then_some(&request))? {
            Some(entry)=>Some(entry),
            None=>return Ok(()),
        }
    }else{None};
    let (root,marker,runtime,package,policy,picker_start)=if let Some(entry)=&preview{
        (entry.root.clone(),json!({}),Some(entry.runtime.clone()),entry.package.clone(),
            Policy::Preview{protected:entry.protected.clone()},entry.picker_start.clone())
    }else{
    require(args.len()==2,"仅允许专用 QA 客机入口")?;
    let packaged=args[0]=="--packaged-qa";
    let root=PathBuf::from(if packaged{&args[1]}else{&args[0]});
    let marker=package_entry::qa_marker(&root)?;
    for path in [&root.join("data"),&root.join("files"),&root.join("headless"),&root.join("headless/core")]{
        require(package_entry::plain(path)?.is_dir(),"Fixture directory differs")?;
    }
    // Validate the actual entry and original data endpoint before reading
    // the profile pointer or displaying a recovery action that could write.
    let base_endpoint=package_entry::endpoint(&root.join("data"))?;
    let runtime=if packaged{
        let clock=Instant::now();let runtime=package_entry::verify(&root,&marker)?;
        evidence(&root,"native-package-entry",&json!({"manifestSha256":marker["packageManifestSha256"],"nativeEndpoint":true,"verifiedMs":clock.elapsed().as_millis() as u64}))?;
        Some(runtime)
    }else{
        let endpoint=args[1].to_str().ok_or("Invalid endpoint")?;
        require(marker["endpoint"]==endpoint&&base_endpoint==endpoint,"Invalid canonical endpoint")?;
        None
    };
    let package=root.join("headless");let picker_start=root.join("files");
    (root,marker,runtime,package,Policy::Qa,picker_start)
    };
    let base_endpoint=package_entry::endpoint(&root.join("data"))?;
    desktop_shell::install_window_icons()?;
    let profiles=production_data||marker["enableDataProfiles"]==true;
    let _lease=if profiles&&preview.is_none(){Some(data_location::session_lease(&root)?)}else{None};
    let mut pending=if profiles{
        match data_location::Pending::inspect(&root){
            Ok(value)=>value,
            Err(e)=>return startup_recovery::run(&root,&format!("无法读取启动配置：{e}"))
        }
    }else{None};
    if let Some(entry)=preview.as_ref().filter(|_|production_data){
        if pending.as_ref().is_some_and(|pending|!pending.needs_review()){
            if let Err(error)=production_upgrade::finish(entry){
                return match data_location::Pending::inspect(&root){
                    Ok(Some(pending))=>startup_recovery::run_migration(&root,pending,&format!("升级尚未确认：{error}")),
                    _=>startup_recovery::run(&root,&format!("升级尚未确认：{error}")),
                };
            }
            pending=None;
        }
    }
    let (selection,_migration_lease,pending)=if let Some(pending)=pending{
        if pending.needs_review(){return startup_recovery::run_migration(&root,pending,"上次新位置验证或启动没有确认完成。");}
        match pending.target(&root){
            Ok((selection,lease))=>(selection,Some(lease),Some(pending)),
            Err(e)=>return startup_recovery::run_migration(&root,pending,&format!("迁移目标不可用：{e}"))
        }
    }else if profiles{
        let selection=match data_location::Selection::load(&root){
            Ok(selection)=>selection,
            Err(e)=>return startup_recovery::run(&root,&format!("无法读取启动数据位置：{e}"))
        };
        (selection,None,None)
    }else{(data_location::Selection::Original,None,None)};
    let data=selection.checked(&root)?;
    if let Some(expected)=request.data {
        require(expected==data,"启动参数中的数据位置与当前绑定的数据位置不一致。")?;
    }
    let target=request.target;
    require(target.is_none() || pending.is_none(),"请先完成数据迁移，再重新带入位置或会话。")?;
    let _external_lease=selection.external_lease(&root)?;
    let _active_binding=if production_data{
        let binding=profile_copy::DirectoryBinding::open(&data)?;
        if pending.is_none(){drop(profile_copy::reserve_idle(&binding.path)?);}
        Some(binding)
    }else{None};
    if _external_lease.is_some()&&pending.is_none(){require(data_location::Selection::load(&root)?==selection,"外部数据空间启动身份已变化")?;}
    let endpoint=if selection==data_location::Selection::Original{base_endpoint}else{package_entry::endpoint(&data)?};
    let ui=SearchWindow::new()?;
    ui.set_result_marks_used(result_annotations::was_used(&data).unwrap_or(false));
    ui.set_ordinary_preview(preview.is_some());
    ui.set_production_data(production_data);
    let mcp_available=mcp_bridge.is_some();
    ui.set_mcp_available(mcp_available);
    ui.set_data_profiles_enabled(profiles);
    if profiles{ui.set_data_external_parent(data_location::external_parent_display(&root).unwrap_or_default().into());}
    let data_display=data.display().to_string();
    ui.set_data_current_path(data_display.clone().into());ui.set_data_next_path(data_display.into());
    ui.set_data_next_label(selection.label().into());ui.set_data_draft_label(selection.label().into());
    if pending.is_some(){ui.set_status("正在验证迁移后的数据位置…".into());ui.set_data_status("新位置通过后台启动和历史读取后才正式生效。".into());}
    if profiles{evidence(&root,"data-location-loaded",&json!({"path":data,"selection":selection.label(),"endpoint":endpoint}))?;}
    let font=system_font::select();
    ui.set_ui_font(font.family.clone().into());
    ui.set_font_notice(if font.covered==font.required{"".into()}else{format!("Chinese glyph coverage: {}/{} — Windows CJK font required",font.covered,font.required).into()});
    evidence(&root,"font",&json!({"family":font.family,"covered":font.covered,"required":font.required}))?;
    let about = AboutWindow::new()?;
    desktop_shell::track_window_icons(about.window());
    about.set_ui_font(ui.get_ui_font());
    let weak = about.as_weak();
    about.on_dismiss(move || {
        if let Some(about) = weak.upgrade() { let _ = about.hide(); }
    });
    let weak = about.as_weak();
    let main = ui.as_weak();
    ui.on_open_about(move || {
        if let (Some(about), Some(ui)) = (weak.upgrade(), main.upgrade()) {
            if let Err(error) = about.show() {
                ui.set_status(format!("无法打开关于窗口：{error}").into());
            } else {
                about.invoke_focus_close();
                let _ = about.window().with_winit_window(|window| {
                    window.set_minimized(false);
                    window.focus_window();
                });
            }
        }
    });
    let palette = CommandPaletteWindow::new()?;
    let help = LocalHelpWindow::new()?;
    workflow_dialogs::wire(&ui, &palette, &help, package.clone());
    let location_preview = LocationPreviewWindow::new()?;
    location_preview::wire(&ui, &location_preview);
    let default_path=if preview.is_some(){String::new()}else{root.join("files").display().to_string()};
    ui.set_scope_default_path(default_path.clone().into());
    let scope=match Scope::load_for(&root,&data,&policy).and_then(|s|s.map(|s|s.confirmed(&root,&policy).map(|p|(s,p.roots))).transpose()){
        Ok(Some((s,paths)))=>{
            let draft=search_scope::draft_text(&paths);
            ui.set_source_path(search_scope::summary(&paths).into());ui.invoke_replace_scan_location(draft.clone().into());ui.set_scope_saved_paths(draft.clone().into());ui.set_scope_draft_path(draft.into());
            ui.set_scope_recursive(s.recursive);ui.set_scope_draft_recursive(s.recursive);ui.set_scope_valid(true);
            evidence(&root,"scope-loaded",&json!({"path":paths.first(),"roots":paths,"includeSubfolders":s.recursive,"valid":true}))?;
            Some(s)
        },
        Ok(None)=>{
            ui.set_source_path("尚未选择查找位置".into());ui.set_scope_valid(false);
            ui.set_scope_status("请选择需要查找的本机文件或目录。".into());
            None
        },
        Err(e)=>{
            ui.set_source_path("尚未确认有效查找位置".into());ui.set_scope_draft_path(default_path.into());
            ui.set_scope_valid(false);ui.set_scope_status(format!("无法恢复已保存的查找位置，请重新确认：{e}").into());
            evidence(&root,"scope-loaded",&json!({"valid":false,"reason":e.to_string()}))?;
            None
        }
    };
    let conditions=match condition_settings::load(&data){
        Ok(conditions)=>{
            ui.set_scan_body_mode(i32::from(conditions.draft.content));
            ui.set_scan_word_relation(i32::from(conditions.draft.all));ui.set_body_whole(conditions.draft.whole);
            advanced_conditions::show_fields(&ui.global::<AdvancedDraft>(), &conditions.draft);
            NameInput::from_draft(&conditions.draft).render(&ui);
            Some(conditions)
        },
        Err(e)=>{ui.set_conditions_valid(false);ui.set_scan_status(format!("请在「更多条件」中重新确认查找条件：{e}").into());None}
    };
    let preferences = desktop_preferences::load(&data);
    ui.set_preview_wrap(preferences.as_ref().ok().and_then(|fields|fields.get("wrapPreviewText")).and_then(Value::as_bool).unwrap_or(true));
    result_table::wire(&ui, &data, preferences.as_ref().ok());
    {
        let window = ui.as_weak();
        ui.on_copy_result_table(move || {
            if let Some(ui) = window.upgrade() { result_table::copy(&ui); }
        });
    }
    let reminders = std::rc::Rc::new(std::cell::Cell::new(preferences.as_ref().ok()
        .and_then(|fields| desktop_preferences::Reminders::read(fields).ok()).unwrap_or_default()));
    if let Ok(fields) = &preferences {
        desktop_shell::wire_window_layout(&ui, &data, fields);
        ui.set_appearance_mode(desktop_preferences::appearance_mode(fields));
        let mode = fields.get("preferredDetailsView").and_then(Value::as_i64).filter(|mode| (1..=3).contains(mode));
        ui.set_preferred_preview_mode(mode.unwrap_or(0) as i32);
        let (view, structure) = desktop_preferences::rule_layout(fields);
        ui.set_rule_view(view);
        ui.set_rule_structure_fraction(structure);
    }
    let settings_window = SettingsWindow::new()?;
    preview_appearance::wire(&ui, &settings_window, &data, preferences.as_ref().ok());
    match preferences.and_then(|fields| scan_execution::preferences(&fields)) {
        Ok(settings) => advanced_conditions::show_execution(&ui.global::<AdvancedDraft>(), settings),
        Err(error) => ui.set_scan_status(format!("无法读取扫描偏好，原设置已保留：{error}").into()),
    }
    settings::wire(&ui, &settings_window, &data, &reminders, startup);
    let match_context = MatchContextWindow::new()?;
    match_context::wire(&ui, &settings_window, &match_context, &data);
    let external_editor_window = ExternalEditorWindow::new()?;
    external_editor_dialog::wire(&ui, &settings_window, &external_editor_window, &data);
    wake_shortcut::wire(&ui, &settings_window, &data);
    {
        let data = data.clone();
        let window = ui.as_weak();
        ui.on_remember_rule_layout(move |view, structure| {
            let Some(ui) = window.upgrade() else { return };
            if ui.get_exit_preparing() || ui.get_exit_pending() { return; }
            if let Err(error) = desktop_preferences::remember_rule_layout(&data, view, structure) {
                ui.set_status(format!("规则集视图已调整，设置未能保存：{error}").into());
            }
        });
    }
    // A QA fixture can prefill editable terms. Searches still enter through
    // the same user action and Host request as the portable application.
    if let Some(words) = marker["initialWords"].as_array() {
        require(words.len() <= 1024 && words.iter().all(|word| word.as_str().is_some_and(|text| {
            !text.is_empty() && !text.contains(['\r', '\n', '\0']) && text.encode_utf16().count() <= 4096
        })), "Invalid fixture word list")?;
        let terms = words.iter().filter_map(Value::as_str).collect::<Vec<_>>();
        require(terms.iter().map(|term| term.encode_utf16().count()).sum::<usize>() <= 65536, "Fixture word list too long")?;
        ui.set_scan_word_terms(ModelRc::new(VecModel::from(terms.into_iter().map(SharedString::from).collect::<Vec<_>>())));
        ui.set_scan_body_mode(1);
        ui.set_match_case(true);
    }
    // One slot for a user action and one for replaceable input precheck work.
    let (tx,rx)=mpsc::sync_channel(2);
    preview_text_menu::wire(&ui, &tx, &data);
    let activity_picker=ActivityPickerWindow::new()?;
    let portable_save=PortableSaveWindow::new()?;
    let favorites=FavoriteWindow::new()?;
    portable_workspace::save::wire(&ui,&portable_save,&tx);
    session_history::wire(&ui,&tx);
    blank_sessions::wire(&ui,&tx);
    blank_sessions::wire_files(&ui,&tx);
    blank_sessions::wire_activity(&ui,&activity_picker,&tx);
    search_favorites::wire(&ui,&favorites,&tx);
    wire_task_hint(&ui, &tx);
    wire_result_sort(&ui,&tx);
    common_exclusions::wire(&ui, &settings_window, &data, &tx);
    let public_filters_window = PublicLocationFiltersWindow::new()?;
    public_filters::wire(&ui, &settings_window, &public_filters_window, &tx);
    let location_cancel = Arc::new(AtomicBool::new(false));
    let dynamic_preview = DynamicLocationPreviewWindow::new()?;
    dynamic_locations::wire(&ui, &dynamic_preview, &tx, picker_start.clone(), location_cancel.clone());
    let segmented_editor = SegmentedLocationWindow::new()?;
    segmented_locations::wire(&ui, &public_filters_window, &segmented_editor, &tx, picker_start.clone());
    let mixed_editor = MixedLocationWindow::new()?;
    mixed_locations::wire(&ui, &mixed_editor, &tx);
    let name_editor = TemporaryNameWindow::new()?;
    temporary_name::wire(&ui, &name_editor, &tx, picker_start.clone(), policy.preview());
    let advanced_editor = AdvancedConditionsWindow::new()?;
    advanced_conditions::wire(&ui, &advanced_editor, &tx);
    input_index::wire(&ui, &advanced_editor, &tx);
    let index_manager = IndexManagerWindow::new()?;
    index_manager::wire(&ui, &advanced_editor, &settings_window, &index_manager, &tx, picker_start.clone());
    let resources = ScanResourceWindow::new()?;
    scan_resources::wire(&ui, &advanced_editor, &resources);
    let folder_editor = FolderConditionWindow::new()?;
    folder_editor::wire(&ui, &advanced_editor, &public_filters_window, &folder_editor, &tx);
    let exclusion_picker = ExclusionPickerWindow::new()?;
    let exclusion_basket = ExclusionBasketWindow::new()?;
    let exclusion_new_folder = ExclusionNewFolderWindow::new()?;
    exclusion_picker::wire(&ui, &advanced_editor, &settings_window, &exclusion_picker, &exclusion_basket, &exclusion_new_folder);
    let date_editor = FileDateRangeWindow::new()?;
    date_editor::wire(&ui, &advanced_editor, &date_editor);
    let type_groups = FileTypeGroupsWindow::new()?;
    file_types::wire(&ui, &advanced_editor, &settings_window, &type_groups, &data);
    location_lists::wire(&ui, &tx, picker_start.clone(), policy.preview());
    temporary_sources::wire(&ui, &tx, picker_start.clone());
    document_cache::wire(&ui, &settings_window, &tx);
    wire_rules(&ui,&tx);
    let rule_batch_window = RuleBatchWindow::new()?;
    rule_batch::wire(&ui,&rule_batch_window,&tx);
    let package_preview = PackagePreviewWindow::new()?;
    rule_packages::dialog::wire(&ui,&package_preview,&tx);
    let rule_wordlist_editor = RuleWordListEditorWindow::new()?;
    let wordlist_locate = WordListLocateWindow::new()?;
    let wordlist_paste = WordListPasteWindow::new()?;
    let wordlist_replace = WordListReplaceWindow::new()?;
    let wordlist_export = WordListSelectionExportWindow::new()?;
    let wordlist_examples = WordListExamplesWindow::new()?;
    rule_wordlist_editor::wire(&ui, &rule_wordlist_editor, &wordlist_locate, &wordlist_paste, &wordlist_replace, &wordlist_export, &wordlist_examples, &tx);
    wordlist_export_dialog::wire(&ui, &rule_wordlist_editor, &wordlist_export, &tx);
    let wordlist_legacy_picker = ExclusionPickerWindow::new()?;
    let wordlist_legacy_new_folder = ExclusionNewFolderWindow::new()?;
    let result_open_with = ResultOpenWithWindow::new()?;
    let thumbnail_scope = ThumbnailScopeWindow::new()?;
    let thumbnail_gallery = ThumbnailGalleryWindow::new()?;
    wordlist_legacy_picker::wire(&ui, &result_open_with, &external_editor_window, &rule_wordlist_editor, &wordlist_export, &wordlist_examples, &wordlist_legacy_picker, &wordlist_legacy_new_folder,
        root.clone(), policy.clone());
    let rule_delete = RuleDeleteWindow::new()?;
    wire_rule_delete(&ui, &rule_delete, &tx);
    let mcp_window = McpWindow::new()?;
    let mcp_review = McpReviewWindow::new()?;
    if let Some(bridge)=mcp_bridge{
        mcp_access::wire(&ui,&settings_window,&mcp_window,&mcp_review,&tx,bridge,data.clone(),picker_start.clone());
    }
    {let w=ui.as_weak();let t=tx.clone();ui.on_recent_locations(move|clear|{if let Some(u)=w.upgrade(){
        if u.get_section()==0 && !u.get_scope_live() && u.get_start_pending_key().is_empty() && !u.get_start_record_error() && !u.get_exit_preparing() && !u.get_exit_pending() {
            submit(&u,&t,Command::RecentInputs { kind: recent_inputs::Kind::Location, clear });
        }
    }});}
    {
        let window = ui.as_weak();
        let sender = tx.clone();
        ui.on_recent_names(move |clear| {
            let Some(ui) = window.upgrade() else { return };
            if ui.get_section() == 0 && ui.get_name_condition_json().is_empty() && ui.get_start_pending_key().is_empty() && !ui.get_start_record_error()
                && !ui.get_owned_dialog_open() && !ui.get_exit_preparing() && !ui.get_exit_pending() {
                submit(&ui, &sender, Command::RecentInputs { kind: recent_inputs::Kind::Name, clear });
            }
        });
    }
    {
        let window = ui.as_weak();
        let sender = tx.clone();
        ui.on_recent_words(move |clear| {
            let Some(ui) = window.upgrade() else { return };
            if ui.get_section() == 0 && ui.get_scan_content_enabled() && ui.get_scan_word_relation() != 2 && ui.get_scan_body_source_kind() == 0
                && ui.get_start_pending_key().is_empty() && !ui.get_start_record_error() && !ui.get_owned_dialog_open() && !ui.get_exit_preparing() && !ui.get_exit_pending() {
                submit(&ui, &sender, Command::RecentInputs { kind: recent_inputs::Kind::Word, clear });
            }
        });
    }
    {
        let window = ui.as_weak();
        ui.on_commit_scan_words(move || {
            let Some(ui) = window.upgrade() else { return };
            let input = BodyInput::from_ui(&ui);
            if !input.enabled || input.near || input.source.is_some() { return; }
            let pending = ui.get_query();
            if pending.is_empty() { return; }
            let condition = input.body();
            if let Err(error) = condition.condition(input.all, input.whole, false) {
                ui.set_status(error.to_string().into());
                return;
            }
            let scan_conditions::Body::Words(terms) = condition else { return };
            ui.set_scan_word_terms(ModelRc::new(VecModel::from(terms.into_iter().map(SharedString::from).collect::<Vec<_>>())));
            ui.set_query("".into());
        });
    }
    {
        let window = ui.as_weak();
        ui.on_remove_scan_word(move |index| {
            let Some(ui) = window.upgrade() else { return };
            let model = ui.get_scan_word_terms();
            let Ok(index) = usize::try_from(index) else { return };
            if index >= model.row_count() { return; }
            let terms = model.iter().enumerate().filter_map(|(row, term)| (row != index).then_some(term)).collect::<Vec<_>>();
            ui.set_scan_word_terms(ModelRc::new(VecModel::from(terms)));
        });
    }
    {let w=ui.as_weak();let t=tx.clone();ui.on_add_common_location(move|location|{if let Some(u)=w.upgrade(){
        if u.get_section()==0 && !u.get_exit_pending() && !u.get_exit_preparing() {
            submit(&u,&t,Command::AppendScanLocations { draft: u.get_scope_input().into(), paths: vec![location.into()] });
        }
    }});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_preview_scan_locations(move||{if let Some(u)=w.upgrade(){
        if u.get_section()==0 && !u.get_exit_pending() && !u.get_exit_preparing() {
            submit(&u,&t,Command::PreviewScanLocations(SearchInput::from_ui(&u)));
        }
    }});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_apply_scope(move||{if let Some(u)=w.upgrade(){
        if u.get_start_pending_key().is_empty() && !u.get_start_record_error()&&!u.get_index_running(){submit(&u,&t,Command::ApplyScope(u.get_scope_draft_path().to_string(),u.get_scope_draft_recursive()));}
    }});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_select_data(move||{if let Some(u)=w.upgrade(){
        if u.get_data_profiles_enabled()&&!u.get_scanning()&&!u.get_index_running()&&!u.get_rule_dirty()&&!u.get_rule_import_open()&&u.get_section()==5{
            submit(&u,&t,Command::SelectData(u.get_data_draft_label().to_string()));
        }
    }});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_copy_data(move||{if let Some(u)=w.upgrade(){
        if u.get_data_profiles_enabled()&&u.get_data_copy_confirm()&&!u.get_scanning()&&!u.get_index_running()&&!u.get_rule_dirty()&&!u.get_rule_import_open()&&u.get_section()==5{
            submit(&u,&t,Command::CopyData(u.get_data_draft_label().to_string()));
        }
    }});}
    {let w=ui.as_weak();let owned=root.clone();let picker_start=picker_start.clone();ui.on_pick_scope(move||{if let Some(u)=w.upgrade(){
        if u.get_busy()||u.get_scanning()||u.get_index_running()||u.get_section()!=4{return;}
        u.set_busy(true);
        let result=folder_picker::pick(&u,&picker_start);
        match result{
            Ok(Some(path))=>{
                let current=u.get_scope_draft_path().to_string();
                let path=path.to_string_lossy();
                let candidate=if current.is_empty(){path.to_string()}else{format!("{}\n{}",current.trim_end_matches(['\r','\n']),path)};
                // No settings write or Host call here. Apply is the only
                // operation that confirms the entire location list.
                u.set_scope_draft_path(candidate.into());
                u.set_scope_status("已添加到待应用目录，请确认后应用".into());
                let _=evidence(&owned,"scope-picker",&json!({"selected":true,"path":path}));
            },
            Ok(None)=>{let _=evidence(&owned,"scope-picker",&json!({"selected":false}));},
            Err(e)=>u.set_scope_status(format!("无法打开目录选择器：{e}").into())
        }
        u.set_busy(false);
    }});}
    {
        let window = ui.as_weak();
        let sender = tx.clone();
        let evidence_root = root.clone();
        let initial = picker_start.clone();
        ui.on_pick_scan_locations(move |add_files| {
            let Some(ui) = window.upgrade() else { return; };
            if !ui.get_ready() || ui.get_section() != 0 || ui.get_busy() || !ui.get_start_pending_key().is_empty() || ui.get_start_record_error()
                || ui.get_index_running() || ui.get_scope_live() || ui.get_exit_pending() || ui.get_exit_preparing() {
                return;
            }
            ui.set_busy(true);
            let result = folder_picker::pick_scan_locations(&ui, &initial, add_files);
            ui.set_busy(false);
            match result {
                Ok(Some(paths)) => {
                    let _ = evidence(&evidence_root, "scope-picker", &json!({"selected":true,"path":paths.first(),"roots":paths}));
                    if add_files {
                        let paths = paths.into_iter().map(|path| path.into_os_string().into_string())
                            .collect::<std::result::Result<Vec<_>, _>>();
                        match paths {
                            Ok(paths) => submit(&ui, &sender, Command::AppendScanLocations { draft: ui.get_scope_input().into(), paths }),
                            Err(_) => ui.set_scope_input_error("所选位置包含无法识别的文字，请重新选择。".into()),
                        }
                    } else {
                        ui.invoke_replace_scan_location(search_scope::draft_text(&paths).into());
                        ui.set_scope_input_error("".into());
                        if !ui.get_result_scope_label().is_empty() { submit(&ui, &sender, Command::ClearResultScope); }
                    }
                }
                Ok(None) => { let _ = evidence(&evidence_root, "scope-picker", &json!({"selected":false})); }
                Err(error) => ui.set_scope_input_error(format!("无法选择查找位置：{error}").into()),
            }
            ui.invoke_focus_location_picker(add_files);
        });
    }
    macro_rules! connect{($on:ident,$command:expr)=>{{let w=ui.as_weak();let t=tx.clone();ui.$on(move||{if let Some(u)=w.upgrade(){submit(&u,&t,$command);}});}}}
    {
        let weak = ui.as_weak();
        ui.on_copy_history_id(move |id| {
            let Some(ui) = weak.upgrade() else {return};
            if ui.get_busy() || ui.get_exit_pending() || ui.get_exit_preparing() {return;}
            let row = usize::try_from(ui.get_history_selection()).ok().and_then(|i| ui.get_history().row_data(i));
            let message = if !row.is_some_and(|row| row.key == id) || id.is_empty() {
                "历史页面已变化，请重新选择"
            } else if desktop_shell::copy_text(ui.window(), id.as_str()).is_ok() {
                "已复制完整编号"
            } else {
                "未能复制完整编号，请重试"
            };
            ui.set_status(message.into());
        });
    }
    {let w=ui.as_weak();let t=tx.clone();ui.on_refresh_history(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::History(0,u.get_history_revision().to_string()));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_search_history(move|text,mode|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::SearchHistory(text.to_string(),mode));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_history_page(move|direction|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::History(direction,u.get_history_revision().to_string()));}});}
    {
        let weak = ui.as_weak();
        ui.on_open_history_context(move |id, x, y| {
            let Some(ui) = weak.upgrade() else { return };
            let weak = ui.as_weak();
            let revision = ui.get_history_revision();
            // Native popup handling can defer UIA and painting until the popup closes.
            desktop_shell::after_main_redraw(&ui, move || {
                let Some(ui) = weak.upgrade() else { return };
                let selected = usize::try_from(ui.get_history_selection()).ok()
                    .and_then(|index| ui.get_history().row_data(index));
                if ui.get_section() == 1 && ui.get_history_revision() == revision && !ui.get_busy()
                    && !ui.get_exit_preparing() && !ui.get_exit_pending() && !ui.get_owned_dialog_open()
                    && selected.is_some_and(|row| row.key == id) {
                    ui.invoke_show_history_context(x, y);
                }
            });
        });
    }
    let comparison_cancel = Arc::new(AtomicBool::new(false));
    {
        let cancel = comparison_cancel.clone();
        ui.on_cancel_comparison(move || cancel.store(true, Ordering::Release));
    }
    {
        let weak = ui.as_weak(); let tx = tx.clone(); let cancel = comparison_cancel.clone();
        ui.on_pick_comparison(move |id| {
            let Some(ui) = weak.upgrade() else { return };
            if ui.get_section() != 1 || ui.get_busy() || ui.get_comparison_faulted() { return; }
            cancel.store(false, Ordering::Release);
            submit(&ui, &tx, Command::PickComparison(id.to_string(), ui.get_history_revision().to_string(), cancel.clone()));
        });
    }
    connect!(on_reset_comparison, Command::ResetComparison);
    {
        let weak = ui.as_weak(); let tx = tx.clone(); let cancel = comparison_cancel.clone();
        ui.on_read_comparison(move |code, filter, confirmed| {
            use history_comparison::Action;
            let Some(ui) = weak.upgrade() else { return };
            if !ui.get_comparison_open() || ui.get_comparison_faulted() || ui.get_comparison_closing() || ui.get_busy() { return; }
            let action = match code {
                0 => Action::First, 1 => Action::Previous, 2 => Action::Next, 3 => Action::Recapture, 4 => Action::Retry,
                5 if filter >= 0 => Action::Filter(filter as usize, confirmed),
                _ => return,
            };
            cancel.store(false, Ordering::Release);
            submit(&ui, &tx, Command::ReadComparison(action, cancel.clone()));
        });
    }
    {
        let weak = ui.as_weak(); let tx = tx.clone(); let cancel = comparison_cancel.clone();
        ui.on_select_comparison_row(move |index| {
            if let Some(ui)=weak.upgrade(){submit_comparison_row(&ui,&tx,&cancel,index);}
        });
    }
    {
        let weak = ui.as_weak(); let tx = tx.clone(); let cancel = comparison_cancel.clone();
        ui.on_read_comparison_preview(move |side, code| {
            use history_comparison::PreviewAction;
            let Some(ui) = weak.upgrade() else { return };
            if ui.get_busy() || ui.get_comparison_faulted() || ui.get_comparison_closing() || !(0..=1).contains(&side) { return; }
            let action = match code {
                0 => PreviewAction::First, 1 => PreviewAction::Previous, 2 => PreviewAction::Next, 3 => PreviewAction::Reload,
                _ => return,
            };
            cancel.store(false, Ordering::Release);
            submit(&ui, &tx, Command::ReadComparisonPreview(side as usize, action, cancel.clone()));
        });
    }
    {
        let weak = ui.as_weak(); let tx = tx.clone();
        ui.on_close_comparison(move || {
            let Some(ui) = weak.upgrade() else { return };
            if !ui.get_comparison_open() || ui.get_comparison_closing() || ui.get_exit_preparing() || ui.get_exit_pending() { return; }
            comparison_cancel.store(true, Ordering::Release);
            if tx.try_send(Command::CloseComparison).is_ok() { ui.set_comparison_closing(true); }
        });
    }
    {
        let w = ui.as_weak();
        let sender = tx.clone();
        ui.on_filter_rule_list(move || {
            let Some(u) = w.upgrade() else { return };
            let group = match u.get_rule_list_group() {
                0 => None,
                1 => Some(String::new()),
                index => {
                    let Some(group) = u.get_rule_list_groups().row_data(index as usize) else {
                        u.set_status("分组已变化，请重新选择".into());
                        return;
                    };
                    Some(group.to_string())
                }
            };
            submit(&u, &sender, Command::FilterRuleList(u.get_rule_list_search().to_string(), group));
        });
    }
    connect!(on_open_organization,Command::OpenOrganization);
    use rule_packages::Action as PackageAction;
    connect!(on_open_rule_package,Command::RulePackage(PackageAction::Open));
    connect!(on_refresh_rule_package,Command::RulePackage(PackageAction::Refresh));
    connect!(on_back_rule_package,Command::ReturnFromRulePackage);
    connect!(on_confirm_rule_rollback,Command::RulePackage(PackageAction::Rollback));
    connect!(on_observe_rule_package,Command::RulePackage(PackageAction::Observe));
    connect!(on_confirm_rule_observation_end,Command::RulePackage(PackageAction::EndObservation));
    {let w=ui.as_weak();let t=tx.clone();ui.on_preview_rule_package(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::RulePackage(PackageAction::Preview(u.get_rule_package_path().into())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_export_rule_package(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::RulePackage(PackageAction::Export(u.get_rule_package_path().into())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_confirm_rule_import(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::RulePackage(PackageAction::Import(u.get_rule_package_path().into())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_inspect_rule_package(move|key|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::RulePackage(PackageAction::Inspect(key.into())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_mark_rule_package(move|key,checked|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::RulePackage(PackageAction::Mark(key.into(),checked)));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_filter_organization(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::FilterOrganization(u.get_org_search().to_string(),u.get_org_filter(),u.get_org_group_filter()));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_mark_organization(move|id,checked|{if let Some(u)=w.upgrade(){if !u.get_org_dirty(){submit(&u,&t,Command::MarkOrganization(id.into(),checked));}}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_set_organization_enabled(move|enabled|{if let Some(u)=w.upgrade(){if !u.get_org_dirty(){submit(&u,&t,Command::SetOrganizationEnabled(enabled));}}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_select_organization(move|id|{if let Some(u)=w.upgrade(){if !u.get_org_dirty(){submit(&u,&t,Command::SelectOrganization(id.to_string()));}}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_apply_organization(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::ApplyOrganization(u.get_org_id().to_string(),u.get_org_group().to_string(),u.get_org_tags().to_string(),u.get_org_enabled()));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_use_history(move|id|{
        if let Some(u)=w.upgrade().filter(|ui|ui.get_section()==1 && !ui.get_exit_pending() && !ui.get_owned_dialog_open()){
            submit(&u,&t,Command::UseHistory(id.to_string(),u.get_history_revision().to_string(),
                SearchInput::from_ui(&u),task_navigation::Position::capture(&u)));
        }
    });}
    {let w=ui.as_weak();let t=tx.clone();ui.on_review_history(move|id|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::ReviewHistory(id.to_string(),u.get_history_revision().to_string()));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_open_task_conditions(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::OpenTaskConditions(u.get_page_revision().to_string()));}});}
    use portable_workspace::Action as WorkspaceAction;
    let reader_window=WorkspaceReaderWindow::new()?;
    workspace_reader::wire(&ui,&reader_window);
    let workspace_cancel=Arc::new(AtomicBool::new(false));
    {let cancel=workspace_cancel.clone();ui.on_cancel_workspace_read(move||cancel.store(true,Ordering::Release));}
    {let w=ui.as_weak();let t=tx.clone();let cancel=workspace_cancel.clone();ui.on_enter_workspace(move||{
        if let Some(u)=w.upgrade(){submit_workspace_read(&u,&t,&cancel,WorkspaceAction::Enter(cancel.clone()));}
    });}
    {let reader=reader_window.as_weak();let owner=ui.as_weak();let sender=tx.clone();let cancel=workspace_cancel.clone();
        ui.on_workspace_reconcile(move|mode,id|if let Some(ui)=owner.upgrade(){
            if ui.get_busy() || ui.get_exit_pending() || id.is_empty(){return;}
            if mode!=0 {
                let label=if mode==1 {"导入"}else{"保存"};
                let active=reader.upgrade().filter(|r|r.window().is_visible());
                match desktop_shell::confirm_end_recovery(active.as_ref().map_or(ui.window(),|r|r.window()),label,&id){
                    Ok(true)=>{},Ok(false)=>{if mode==3 {ui.invoke_focus_saved_menu();}return;},
                    Err(e)=>{ui.set_status(e.to_string().into());return;}
                }
            }
            if ui.get_busy() || ui.get_exit_pending(){return;}
            let action=match mode{
                0=>return submit_workspace_read(&ui,&sender,&cancel,WorkspaceAction::CheckImport(id.into(),cancel.clone())),
                1=>Command::Workspace(WorkspaceAction::EndImport(id.into())),
                2=>Command::Workspace(WorkspaceAction::EndSave(id.into())),
                3=>Command::PortableSave(portable_workspace::save::Action::End(id.into())),
                _=>return,
            };
            submit(&ui,&sender,action);
        });
    }
    {let w=ui.as_weak();let t=tx.clone();ui.on_save_workspace(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Workspace(WorkspaceAction::Save(u.get_workspace_include_annotations())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_add_filtered_workspace(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Workspace(WorkspaceAction::AddFiltered(u.get_page_revision().to_string())));}});}
    connect!(on_close_workspace_view,Command::Workspace(WorkspaceAction::Close));
    connect!(on_leave_workspace,Command::Workspace(WorkspaceAction::Back));
    connect!(on_review_workspace_task,Command::Workspace(WorkspaceAction::Review));
    {let w=ui.as_weak();let t=tx.clone();ui.on_add_workspace_task(move|id|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Workspace(WorkspaceAction::Add(id.to_string(),u.get_history_revision().to_string())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_remove_workspace_task(move|id|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Workspace(WorkspaceAction::Remove(id.to_string())));}});}
    {let w=ui.as_weak();let t=tx.clone();let cancel=workspace_cancel.clone();ui.on_open_workspace(move|id|{if let Some(u)=w.upgrade(){submit_workspace_read(&u,&t,&cancel,WorkspaceAction::Open(id.to_string(),cancel.clone()));}});}
    {let w=ui.as_weak();let t=tx.clone();let cancel=workspace_cancel.clone();ui.on_select_workspace_task(move|id|{if let Some(u)=w.upgrade(){submit_workspace_read(&u,&t,&cancel,WorkspaceAction::Select(id.to_string(),workspace_position(&u),cancel.clone()));}});}
    {let w=ui.as_weak();let t=tx.clone();let cancel=workspace_cancel.clone();ui.on_filter_workspace(move||{if let Some(u)=w.upgrade(){
        submit_workspace_read(&u,&t,&cancel,WorkspaceAction::Filter(u.get_workspace_filter().to_string(),u.get_workspace_history(),workspace_position(&u),cancel.clone()));
    }});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_toggle_workspace_item(move|key|{if let Some(u)=w.upgrade(){
        submit(&u,&t,Command::Workspace(WorkspaceAction::Toggle(key.to_string(),workspace_position(&u))));
    }});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_activate_workspace_item(move|key,mode|{if let Some(u)=w.upgrade(){
        submit(&u,&t,Command::Workspace(WorkspaceAction::Active(key.to_string(),mode,workspace_position(&u))));
    }});}
    {let w=ui.as_weak();let t=tx.clone();let cancel=workspace_cancel.clone();ui.on_workspace_page(move|forward|{if let Some(u)=w.upgrade(){submit_workspace_read(&u,&t,&cancel,WorkspaceAction::Page(forward,u.get_workspace_filter().into(),u.get_workspace_history(),workspace_position(&u),cancel.clone()));}});}
    {let w=ui.as_weak();let t=tx.clone();let cancel=workspace_cancel.clone();
    ui.on_copy_workspace(move||{if let Some(u)=w.upgrade(){
        submit_workspace_read(&u,&t,&cancel,WorkspaceAction::Copy(None,u.get_workspace_folder().to_string(),
            u.get_workspace_name().to_string(),cancel.clone()));
    }});}
    {let reader=reader_window.as_weak();let w=ui.as_weak();let t=tx.clone();let cancel=workspace_cancel.clone();
    let qa_root=(!policy.preview()).then(||root.clone());
    ui.on_save_workspace_as(move|id|{if let Some(u)=w.upgrade(){
        if u.get_section()!=13 || u.get_busy() || !u.get_ready() || u.get_index_running() || u.get_exit_pending()
            || !portable_workspace::saved_id(&id) || u.get_workspace_package()!=id {return;}
        u.set_busy(true);
        let active=reader.upgrade().filter(|r|r.window().is_visible());
        let initial=match &qa_root{
            Some(root)=>result_export::qa_directory(root),
            None=>folder_picker::documents_dir(),
        };
        let choice=initial.and_then(|directory|folder_picker::save_file(
            active.as_ref().map_or(u.window(),|r|r.window()),&directory,"会话另存为新文件（不覆盖）","保存",
            &format!("检索会话-{}.fsw",&id.as_str()[..8]),"fsw","SearchTool 会话与工作区"));
        u.set_busy(false);
        if u.get_exit_pending() || u.get_section()!=13 || u.get_workspace_package()!=id {return;}
        match choice{
            Ok(Some(path))=>match (path.parent().and_then(Path::to_str),path.file_name().and_then(|n|n.to_str())){
                (Some(folder),Some(name))=>{
                    submit_workspace_read(&u,&t,&cancel,
                        WorkspaceAction::Copy(Some(id.to_string()),folder.to_owned(),name.to_owned(),cancel.clone()));
                    if u.get_workspace_loading(){u.set_workspace_status("正在核对保存包并另存新文件…".into());}
                    return;
                },
                _=>u.set_workspace_status("请选择一个新的文件位置。".into()),
            },
            Ok(None)=>{},
            Err(error)=>u.set_workspace_status(error.to_string().into()),
        }
        if let Some(r)=active.as_ref().filter(|r|r.window().is_visible()){
            r.invoke_focus_workspace_picker(true);
        }else if !u.get_workspace_reading(){u.invoke_focus_workspace_picker(true);}
    }});}
    let workspace_cancel=Arc::new(AtomicBool::new(false));
    explorer_entry::wire(&ui,tx.clone(),workspace_cancel.clone(),policy.clone(),target);
    let listener=if production_data && pending.is_none() && explorer_launcher.is_some() {
        match window_launch::listen(&ui,&root,data.clone()) {
            Ok(listener)=>Some(listener),
            Err(error)=>{
                let _=evidence(&root,"window-listener-unavailable",&json!({"reason":error.to_string()}));
                None
            }
        }
    } else { None };
    explorer_registration::wire(&settings_window,&data,explorer_launcher.filter(|_| listener.is_some()));
    {let reader=reader_window.as_weak();let w=ui.as_weak();let t=tx.clone();let initial=picker_start.clone();let cancel=workspace_cancel.clone();ui.on_import_workspace(move||{if let Some(u)=w.upgrade(){
        if !u.get_ready()||u.get_busy()||u.get_scanning()||u.get_index_running()||u.get_section()!=13{return;}
        if !u.get_workspace_pending_import().is_empty(){return;}
        u.set_busy(true);
        let active=reader.upgrade().filter(|r|r.window().is_visible());
        let chosen=folder_picker::pick_workspace(active.as_ref().map_or(u.window(),|r|r.window()),&initial);
        u.set_busy(false);
        if u.get_exit_pending() || u.get_section()!=13 || !u.get_workspace_pending_import().is_empty(){return;}
        let restore=||{
            if let Some(r)=active.as_ref().filter(|r|r.window().is_visible()){
                r.invoke_focus_workspace_picker(false);
            }else if !u.get_workspace_reading(){u.invoke_focus_workspace_picker(false);}
        };
        let path=match chosen{
            Ok(Some(path))=>path,
            Ok(None)=>{restore();return;},
            Err(error)=>{u.set_workspace_status(error.to_string().into());restore();return;}
        };
        let Some(path)=path.to_str() else{u.set_workspace_status("会话文件路径无法表示。".into());restore();return;};
        explorer_entry::import(&u,&t,&cancel,path);
    }});}
    {let w=ui.as_weak();ui.on_cancel_workspace_import(move||{if let Some(u)=w.upgrade(){
        if u.get_workspace_importing(){workspace_cancel.store(true,Ordering::Release);u.set_workspace_status("正在取消并核对保存状态…".into());}
    }});}
    {let reader=reader_window.as_weak();let w=ui.as_weak();let initial=picker_start.clone();ui.on_pick_workspace_folder(move||{if let Some(u)=w.upgrade(){
        if u.get_section()!=13||u.get_busy()||!u.get_ready(){return;}
        u.set_busy(true);
        let current=u.get_workspace_folder().to_string();
        let start=if current.is_empty(){initial.clone()}else{PathBuf::from(current)};
        let active=reader.upgrade().filter(|r|r.window().is_visible());
        match folder_picker::pick_named(active.as_ref().map_or(u.window(),|r|r.window()),&start,"选择工作区副本目录","使用此文件夹"){
            Ok(Some(path))=>u.set_workspace_folder(path.to_string_lossy().into_owned().into()),
            Ok(None)=>{},
            Err(error)=>u.set_workspace_status(format!("无法选择工作区目录：{error}").into()),
        }
        u.set_busy(false);
    }});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_open_condition_file(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::OpenConditionFile(u.get_condition_file_path().to_string()));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_save_condition_file(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::SaveConditionFile(u.get_task_folder().to_string(),u.get_task_name().to_string()));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_review_current_form(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::ReviewCurrentForm(SearchInput::from_ui(&u)));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_use_condition_form(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::UseConditionForm(SearchInput::from_ui(&u)));}});}
    connect!(on_restore_previous_form,Command::RestorePreviousForm);
    connect!(on_clear_result_scope,Command::ClearResultScope);
    connect!(on_start_replay,Command::StartReplay);
    let (owner,sender)=(ui.as_weak(),tx.clone());
    let full_window=ui.as_weak();
    ui.on_edit_full_field(move|index,key,field,value|{
        if let Some(ui)=full_window.upgrade(){rule_workspace::full::edit(&ui,index,key,field,value);}
    });
    ui.on_tree_locate(rule_workspace::tree::locate);
    ui.on_tree_view(rule_workspace::tree::view);
    ui.on_tree_expand(rule_workspace::tree::expand);
    ui.on_outline_limit(rule_workspace::outline::limit);
    ui.on_outline_find(rule_workspace::outline::find);
    ui.on_recovery_items(|list,package,dirty|{
        ModelRc::new(VecModel::from(rule_packages::recovery_items(list.as_str(),package.as_str(),dirty)
            .into_iter().map(|(action,caption,available)|{
                let hint=match action {
                    "list-reload"=>"重新读取待核对状态，不重新提交。",
                    "list-observe"=>"核对上次未确认的保存，不重新提交。",
                    "list-end"=>"只结束核对，不证明成功或失败，不修改规则。",
                    "reload" if package=="error"=>"恢复待核对状态；不会重发规则操作。",
                    "reload"=>"重新读取当前登记；不会重发规则操作。",
                    "observe" if !available=>"请先处理未保存的规则修改；核对不会保存当前编辑。",
                    "observe" if package.starts_with("Rollback:")=>"只读确认未确认的撤销，不重新发送删除。",
                    "observe"=>"只读核对未确认导入，不重新提交。",
                    "end"=>"仅结束登记，不证明成功或失败，不改规则。",
                    _=>"",
                };
                RuleMenuEntry{caption:caption.into(),available,hint:hint.into()}
            }).collect::<Vec<_>>()))
    });
    ui.on_recovery_choice(move|index,list,package|{
        let Some(ui)=owner.upgrade() else{return};
        let current=||rule_menu_ready(&ui) && ui.get_file_list_recovery()==list && ui.get_package_recovery()==package;
        if !current(){return;}
        let rows=rule_packages::recovery_items(list.as_str(),package.as_str(),ui.get_rule_dirty());
        let Some(&(action,_,true))=rows.get(index as usize) else{return};
        if let Some(op)=action.strip_prefix("list-"){
            ui.invoke_recover_file_list(op.into(),list.clone());return;
        }
        if current(){submit(&ui,&sender,Command::RecoverRulePackage(action.into(),package.to_string()));}
    });
    let (owner,sender)=(ui.as_weak(),tx.clone());
    ui.on_recover_file_list(move|action,identity|{
        let Some(ui)=owner.upgrade() else{return};
        if !rule_menu_ready(&ui) || ui.get_file_list_recovery()!=identity{return;}
        if action=="end" && !desktop_shell::confirm_with_default_no(ui.window(),"结束登记核对",
            "结束本次词表组合保存的待确认登记？\n\n这不代表保存成功或失败，原请求仍可能完成。结束后重新操作可能重复，请先检查规则。").unwrap_or(false){return;}
        if rule_menu_ready(&ui) && ui.get_file_list_recovery()==identity{
            submit(&ui,&sender,Command::RecoverFileList(action.to_string(),identity.to_string(),ui.get_rule_dirty()));
        }
    });
    let (owner,sender,initial)=(ui.as_weak(),tx.clone(),picker_start.clone());
    ui.on_rule_backup_action(move|action|{
        let Some(ui)=owner.upgrade() else{return};
        if !rule_menu_ready(&ui) || ui.get_rule_import_open(){return;}
        if action=="backup" {
            submit(&ui,&sender,Command::RulePackage(rule_packages::Action::Backup(initial.clone(),ui.get_rule_id().into())));
            return;
        }
        if ui.get_rule_dirty(){return;}
        if action=="rollback"{
            submit(&ui,&sender,Command::RulePackage(rule_packages::Action::ReviewRollback));
            return;
        }
        let identity=(ui.get_rule_id(),rule_form(&ui));
        let picked=folder_picker::pick_rule_backup(ui.window(),&initial);
        if !rule_menu_ready(&ui) || (ui.get_rule_id(),rule_form(&ui))!=identity{return;}
        if !matches!(&picked,Ok(Some(_))) { ui.set_rule_source_return(3); }
        match picked{
            Ok(Some(path))=>{
                let Ok(text)=path.into_os_string().into_string() else{ui.set_rule_status("规则包路径无效".into());return};
                submit(&ui,&sender,Command::RulePackage(rule_packages::Action::Picked(text)));
            }
            Ok(None)=>{}
            Err(e)=>ui.set_rule_status(e.to_string().into())
        }
    });
    let rule_examples = RuleSuiteWindow::new()?;
    rule_example_window::wire(&ui,&rule_examples,picker_start.clone(),&tx);
    let reference_import=ReferenceImportWindow::new()?;
    rule_workspace::text_import::reference::wire(&ui,&reference_import,picker_start.clone(),&tx);
    let text_import=RuleTextImportWindow::new()?;
    rule_workspace::text_import::wire(&ui,&text_import,picker_start.clone(),&tx);
    let file_lists = FileListWindow::new()?;
    file_list_editor::wire(&ui,&file_lists,picker_start.clone(),&tx);
    let result_export = ResultExportWindow::new()?;
    let advanced_export = ResultExportWindow::new()?;
    let result_copy_options = ResultCopyOptionsWindow::new()?;
    result_export_dialog::wire(&ui, &result_export, &advanced_export, &result_copy_options, picker_start.clone(), &tx);
    {let w=ui.as_weak();let t=tx.clone();ui.on_open_export(move|advanced|{if let Some(u)=w.upgrade(){
        if u.get_section()==0 && !u.get_owned_dialog_open() && !u.get_export_running() && !u.get_exit_pending() && !u.get_exit_preparing(){
            submit(&u,&t,Command::OpenExport(u.get_page_revision().to_string(),advanced));
        }
    }});}
    {let w=ui.as_weak();let initial=picker_start.clone();ui.on_pick_task_folder(move||{if let Some(u)=w.upgrade(){
        if u.get_section()!=11||u.get_busy()||!u.get_ready(){return;}
        u.set_busy(true);
        let current=u.get_task_folder().to_string();
        let start=if current.is_empty(){initial.clone()}else{PathBuf::from(current)};
        match folder_picker::pick_named(u.window(),&start,"选择条件保存目录","使用此文件夹"){
            Ok(Some(path))=>u.set_task_folder(path.to_string_lossy().into_owned().into()),
            Ok(None)=>{},
            Err(e)=>u.set_task_status(format!("无法选择保存目录：{e}").into())
        }
        u.set_busy(false);
    }});}
    connect!(on_open_joint,Command::OpenJoint);
    {let w=ui.as_weak();let t=tx.clone();ui.on_joint_choice(move|id,checked|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::JointChoice(id.to_string(),checked));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_start_joint(move||{if let Some(u)=w.upgrade(){
        submit(&u,&t,Command::StartJoint(SearchInput::from_ui(&u),u.get_joint_content(),u.get_joint_relation()));
    }});}
    let annotation_dialog=ResultAnnotationWindow::new()?;
    result_annotations::wire(&ui,&annotation_dialog,&tx);
    {let w=ui.as_weak();let t=tx.clone();ui.on_change_selected_file_group(move|forward|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::SelectedFileGroup(u.get_page_revision().to_string(),forward));}});}
    {
        let cancel = Arc::new(AtomicBool::new(false));
        let weak = ui.as_weak();
        let token = cancel.clone();
        ui.on_cancel_selected_context(move |id| {
            if id.is_empty() || weak.upgrade().is_some_and(|ui| ui.get_selected_context_file() == id) {
                token.store(true, Ordering::Release);
            }
        });
        let weak = ui.as_weak();
        let sender = tx.clone();
        let token = cancel.clone();
        ui.on_load_selected_context(move |id, direction| {
            let Some(ui) = weak.upgrade().filter(|ui| !ui.get_busy() && ui.get_section() == 0) else { return };
            let edge = match direction { -1 => Some(true), 0 => None, 1 => Some(false), _ => return };
            if edge.is_none() { render_selected_context(&ui,id.as_str(),"正在读取前后文…",None); }
            token.store(false, Ordering::Release);
            submit(&ui,&sender,Command::SelectedContext { id: id.to_string(), revision: ui.get_page_revision().to_string(),
                action: SelectedContextAction::Load(edge), cancel: token.clone() });
        });
        let weak = ui.as_weak();
        let sender = tx.clone();
        ui.on_jump_selected_position(move |id, index, saved| {
            let (Some(ui),Ok(index)) = (weak.upgrade().filter(|ui| !ui.get_busy() && ui.get_section() == 0),usize::try_from(index))
                else { return };
            if saved && ui.get_selected_context_file() != id { render_selected_context(&ui,id.as_str(),"",None); }
            cancel.store(false, Ordering::Release);
            submit(&ui,&sender,Command::SelectedContext { id: id.to_string(), revision: ui.get_page_revision().to_string(),
                action: SelectedContextAction::Jump { index,saved }, cancel: cancel.clone() });
        });
    }
    {
        let weak = ui.as_weak();
        let sender = tx.clone();
        ui.on_toggle_preview_alternative(move || {
            let Some(ui)=weak.upgrade().filter(|ui|ui.get_preview_hit_command_available()) else {return};
            let Some(target)=detached_text::alternative_target(&ui) else {return};
            submit(&ui,&sender,Command::NavigatePreviewHit {alternative:Some(target),backward:false,
                id:ui.get_selected().to_string(),revision:ui.get_page_revision().to_string(),
                scope:ui.get_preview_basis_index(),cancel:Arc::new(AtomicBool::new(false))});
        });
        let weak=ui.as_weak();
        let sender=tx.clone();
        ui.on_toggle_preview_current(move || {
            let Some(ui)=weak.upgrade().filter(|ui|ui.get_preview_hit_command_available()) else {return};
            submit(&ui,&sender,Command::NavigatePreviewHit{alternative:None,id:ui.get_selected().to_string(),
                revision:ui.get_page_revision().to_string(),scope:ui.get_preview_basis_index(),
                backward:false,cancel:Arc::new(AtomicBool::new(false))});
        });
        let weak=ui.as_weak();
        let sender=tx.clone();
        ui.on_navigate_preview_hit(move |backward| {
            let Some(ui) = weak.upgrade().filter(|ui| ui.get_preview_hit_command_available()) else { return };
            submit(&ui, &sender, Command::NavigatePreviewHit {
                id: ui.get_selected().to_string(), revision: ui.get_page_revision().to_string(),
                alternative:None, scope: ui.get_preview_basis_index(), backward, cancel: Arc::new(AtomicBool::new(false)),
            });
        });
    }
    {let w=ui.as_weak();let t=tx.clone();ui.on_open_result_view(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::OpenResultView(u.get_page_revision().to_string()));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_open_result_filters(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::OpenResultFilters(u.get_page_revision().to_string()));}});}
    {let w=ui.as_weak();let t=tx.clone();let pending=Arc::new(AtomicBool::new(false));ui.on_refresh_active_results(move |id, sequence| {
        let Some(u)=w.upgrade() else {return};
        if u.get_section()!=0 || !u.get_scanning() || u.get_active_id()!=id || u.get_selected_count()!=0 ||
            u.get_result_quick_pending() || u.get_result_quick_in_flight() || u.get_result_quick_dirty() ||
            u.get_busy() || u.get_comparison_open() || u.get_owned_dialog_open() || u.get_exit_pending() || u.get_exit_preparing() {return;}
        if let Ok(sequence)=sequence.parse::<u64>() {
            if !pending.swap(true, Ordering::AcqRel) {
                let request=AutoRefreshRequest{id:id.into(),sequence,pending:pending.clone()};
                let _=t.try_send(Command::AutoRefreshActive(request));
            }
        }
    });}
    {let w=ui.as_weak();let t=tx.clone();ui.on_refresh_scan_summary(move||{if let Some(u)=w.upgrade(){let revision=u.get_page_revision().to_string();u.set_scan_summary_details("".into());u.set_scan_summary_details_open(false);if revision.is_empty(){u.set_scan_summary_progress(if u.get_scanning(){"正在查找".into()}else{"未开始".into()});u.set_scan_summary_counts("".into());u.set_scan_summary_hint(if u.get_scanning(){"扫描状态暂不可用。".into()}else{"选择位置后开始查找。".into()});u.set_scan_summary_issues(false);}else{u.set_scan_summary_progress("正在读取扫描摘要…".into());u.set_scan_summary_counts("".into());u.set_scan_summary_hint("".into());u.set_scan_summary_issues(false);submit(&u,&t,Command::OpenScanSummary(revision));}}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_open_issue_groups(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::OpenIssueGroups(u.get_page_revision().to_string()));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_select_issue_group(move|group,from_menu|{if let (Some(u),Ok(group))=(w.upgrade(),u8::try_from(group)){submit(&u,&t,Command::SelectIssueGroup(group,u.get_page_revision().to_string(),from_menu));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_set_result_mark_filter(move|index,checked|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::SetResultMarkFilter(index,checked,ResultFilterEdit::capture(&u,u.get_page_revision())));}});}
    {let w=ui.as_weak();ui.on_refresh_result_folder_case_hint(move||{if let Some(u)=w.upgrade(){
        let input=u.get_result_folder_entry();
        let hint=result_query::typed_folder(input.as_str()).ok().flatten().is_some_and(|path|
            result_folder_suggestions::has_different_case(&path,u.get_result_folder_suggestions().iter()));
        u.set_result_folder_case_hint(hint);
    }});}
    {let w=ui.as_weak();ui.on_result_filter_complete(move|input,folder|{
        let found=if folder {
            w.upgrade().and_then(|u|result_folder_suggestions::completion(input.as_str(),u.get_result_folder_suggestions().iter(),true))
        } else {
            result_folder_suggestions::completion(input.as_str(),["pdf","docx","xlsx","pptx","txt","csv","无扩展名"],false)
        };
        found.map(|(value,prefix)|ResultFilterCompletion {length:value.len() as i32,prefix:prefix as i32,value:value.into()}).unwrap_or_default()
    });}
    ui.on_quick_filter_label(|text|result_query::quick_tag(&text).into());
    ui.on_quick_text_too_long(|text|result_query::quick_text_too_long(&text));
    {let w=ui.as_weak();let t=tx.clone();ui.on_clear_result_filters(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::ClearResultFilters(u.get_page_revision().to_string()));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_apply_result_view(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::ApplyResultView(result_draft(&u),u.get_clear_result_folders_draft(),u.get_page_revision().to_string()));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_apply_result_range(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::ApplyResultRange(result_range_input(&u),ResultFilterEdit::capture(&u,u.get_page_revision())));}});}
    ui.on_result_range_allow_input(|text,anchor,cursor,value,limit| {
        let value=value.as_str();
        if value.is_empty() || value.chars().any(|ch| ch.is_control() || ('\u{e000}'..='\u{f8ff}').contains(&ch)) {return true;}
        let (Ok(anchor),Ok(cursor),Ok(limit))=(usize::try_from(anchor),usize::try_from(cursor),usize::try_from(limit)) else {return false;};
        result_text_paste::paste_within(text.as_str(),anchor,cursor,value,limit).unwrap_or(false)
    });
    ui.on_result_range_allow_paste(|text,anchor,cursor,limit| {
        let (Ok(anchor),Ok(cursor),Ok(limit))=(usize::try_from(anchor),usize::try_from(cursor),usize::try_from(limit)) else {return false;};
        match result_text_paste::clipboard_text() {
            Ok(Some(pasted))=>result_text_paste::paste_within(text.as_str(),anchor,cursor,&pasted,limit).unwrap_or(false),
            Ok(None)=>true,
            Err(())=>false,
        }
    });
    ui.on_result_range_limit_composition(|before,after,anchor,cursor,limit| {
        let adjustment=usize::try_from(anchor).ok().zip(usize::try_from(cursor).ok()).zip(usize::try_from(limit).ok())
            .and_then(|((anchor,cursor),limit)| result_text_paste::limit_composition_to(before.as_str(),after.as_str(),anchor,cursor,limit));
        match adjustment {
            Some((text,cursor))=>ResultTextAdjustment {text:text.into(),cursor:i32::try_from(cursor).unwrap_or(i32::MAX),changed:true},
            None=>ResultTextAdjustment {text:after,cursor:0,changed:false},
        }
    });
    ui.on_result_text_limit_composition(|before,after,anchor,cursor|{
        let adjustment=usize::try_from(anchor).ok().zip(usize::try_from(cursor).ok()).and_then(|(anchor,cursor)|
            result_text_paste::limit_composition(before.as_str(),after.as_str(),anchor,cursor));
        match adjustment {
            Some((text,cursor))=>ResultTextAdjustment {text:text.into(),cursor:i32::try_from(cursor).unwrap_or(i32::MAX),changed:true},
            None=>ResultTextAdjustment {text:after,cursor:0,changed:false},
        }
    });
    ui.on_result_text_allow_input(|text,anchor,cursor,value|{
        let value=value.as_str();
        if value.is_empty() || value.chars().any(|ch| (ch.is_control() && ch!='\n') || ('\u{e000}'..='\u{f8ff}').contains(&ch)) {return true;}
        let (Ok(anchor),Ok(cursor))=(usize::try_from(anchor),usize::try_from(cursor)) else {return false;};
        result_text_paste::paste_within_limit(text.as_str(),anchor,cursor,value).unwrap_or(false)
    });
    {let w=ui.as_weak();ui.on_result_text_allow_paste(move|text,anchor,cursor|{
        let result=(|| {
            let anchor=usize::try_from(anchor).map_err(|_| ())?;
            let cursor=usize::try_from(cursor).map_err(|_| ())?;
            match result_text_paste::clipboard_text()? {
                Some(pasted)=>result_text_paste::paste_within_limit(text.as_str(),anchor,cursor,&pasted).ok_or(()),
                None=>Ok(true),
            }
        })();
        match result {
            Ok(true)=>true,
            other=>{
                if let Some(u)=w.upgrade(){u.set_result_text_error(if matches!(other,Ok(false)) {
                    "粘贴的筛选文字过长，请缩短后重试。".into()
                } else {"无法读取剪贴板，请重试。".into()});}
                false
            }
        }
    });}
    {let w=ui.as_weak();let t=tx.clone();ui.on_add_result_text_filter(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::AddResultTextFilter(u.get_result_text_field(),u.get_result_text_relation(),u.get_result_text_terms().to_string(),ResultFilterEdit::capture(&u,u.get_page_revision())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_set_result_rule_filter(move|id,checked|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::SetResultRuleFilter(id.to_string(),checked,ResultFilterEdit::capture(&u,u.get_page_revision())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_apply_result_rule_shortcut(move|row,id,revision|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::ApplyResultRuleShortcut(row.to_string(),id.to_string(),ResultFilterEdit::capture(&u,revision)));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_remove_result_range_tag(move|group|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::RemoveResultRangeTag(group,ResultFilterEdit::capture(&u,u.get_page_revision())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_add_result_types(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::AddResultTypes(u.get_result_type_entry().to_string(),ResultFilterEdit::capture(&u,u.get_page_revision())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_add_result_folder(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::AddResultFolder(u.get_result_folder_entry().to_string(),ResultFilterEdit::capture(&u,u.get_page_revision())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_result_folder_selected(move|path,revision|{if let Some(u)=w.upgrade(){if !path.is_empty() && !u.get_busy() && u.get_page_revision()==revision {submit(&u,&t,Command::AddResultFolder(path.to_string(),ResultFilterEdit::capture(&u,revision)));}}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_remove_result_type(move|value|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::RemoveResultType(value.to_string(),ResultFilterEdit::capture(&u,u.get_page_revision())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_remove_result_text_filter(move|index|{if let (Some(u),Ok(index))=(w.upgrade(),usize::try_from(index)){submit(&u,&t,Command::RemoveResultTextFilter(index,ResultFilterEdit::capture(&u,u.get_page_revision())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_switch_result_view(move|view|{if let Some(u)=w.upgrade(){submit(&u,&t,Command::SwitchResultView(view,ResultFilterEdit::capture(&u,u.get_page_revision())));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_refresh_page(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::RefreshPage(u.get_page_revision().to_string()));}});}
    connect!(on_index_refresh,Command::Index(index_workspace::Action::Refresh, None));
    {
        let (weak, tx) = (ui.as_weak(), tx.clone());
        ui.on_index_create(move || {
            if let Some(ui) = weak.upgrade() {
                submit(&ui, &tx, Command::Index(index_workspace::Action::Create, Some(Box::new(SearchInput::from_ui(&ui)))));
            }
        });
    }
    connect!(on_index_select,Command::Index(index_workspace::Action::Select, None));
    connect!(on_index_disable,Command::Index(index_workspace::Action::Disable, None));
    connect!(on_index_cancel,Command::Index(index_workspace::Action::Cancel, None));
    {let w=ui.as_weak();let t=tx.clone();ui.on_index_query(move||{if let Some(u)=w.upgrade(){
        if u.get_scan_rule_multiple() && u.get_scan_rule_picked().row_count() > 0 { return; }
        let input = BodyInput::from_ui(&u);
        if let (true, false, scan_conditions::Body::Words(words)) = (input.enabled, input.scope.active(), input.body()) {
            submit(&u,&t,Command::Index(index_workspace::Action::Query {
                words, case: input.match_case, all: input.all, whole: input.whole,
            }, Some(Box::new(SearchInput::from_ui(&u)))));
        }
    }});}
    {
        let w = ui.as_weak();
        ui.on_scan_rule_mode_changed(move || {
            if let Some(ui) = w.upgrade() { scan_rules::Selection::changed_primary(&ui); }
        });
    }
    {
        let w = ui.as_weak();
        ui.on_toggle_scan_rule(move |key, checked| {
            if let Some(ui) = w.upgrade() {
                if let Err(error) = scan_rules::Selection::toggle(&ui, key.as_str(), checked) {
                    ui.set_status(error.to_string().into());
                }
            }
        });
    }
    {let w=ui.as_weak();let t=tx.clone();ui.on_next_page(move||{if let Some(u)=w.upgrade(){if u.get_result_can_page(){submit(&u,&t,Command::Next(u.get_page_revision().to_string()));}}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_previous_page(move||{if let Some(u)=w.upgrade(){if u.get_result_can_page(){submit(&u,&t,Command::Previous(u.get_page_revision().to_string()));}}});}
    {
        let window = ui.as_weak();
        let sender = tx.clone();
        let settings = settings_window.as_weak();
        ui.on_exit(move || {
            let Some(ui) = window.upgrade() else { return; };
            if ui.get_exit_pending() || ui.get_exit_preparing() || desktop_shell::explain_modal_exit(&ui)
                || operation_blocks_exit(&ui) { return; }
            if ui.get_owned_dialog_open() {
                ui.set_status("请先关闭当前窗口，再退出软件。".into());
                return;
            }
            if settings.upgrade().is_some_and(|settings| settings.get_wake_pending()) {
                ui.set_status("快捷键设置正在保存，请稍后再退出。".into());
                return;
            }
            if let Some(settings) = settings.upgrade().filter(|settings| settings.get_common_exclusion_dirty()
                || settings.get_common_exclusion_pending()) {
                let message = if settings.get_common_exclusion_pending() { "公共不查位置正在保存，请稍后再退出。" }
                    else { "公共不查位置有未保存修改，请先保存或还原。" };
                ui.set_status(message.into());
                ui.invoke_open_settings();
                settings.invoke_show_common_exclusions();
                settings.set_appearance_status(message.into());
            } else if ui.get_org_dirty() {
                ui.set_org_status("请先应用整理或明确放弃修改".into());
            } else if ui.get_rule_dirty() || ui.get_rule_import_open() {
                ui.set_rule_status("请先保存或放弃规则修改，或取消词表导入".into());
            } else if ui.get_index_running() && ui.get_ready() {
                ui.set_index_status("请先完成或取消索引操作".into());
            } else if !ui.get_ready() && !ui.get_busy() {
                let _ = slint::quit_event_loop();
            } else {
                submit(&ui, &sender, Command::Exit(Box::new(SearchInput::from_ui(&ui))));
            }
        });
    }
    {
        let window = ui.as_weak();
        let sender = tx.clone();
        ui.on_exit_status(move || {
            if let Some(ui) = window.upgrade() {
                let command = if ui.get_exit_return_message().is_empty() {
                    Command::ExitStatus(ui.get_exit_retry_attempt().as_str().parse().ok())
                } else {
                    Command::ExitReturn
                };
                submit(&ui, &sender, command);
            }
        });
    }
    {let owner=ui.as_weak();let sender=tx.clone();
        ui.on_resolve_start(move|cancel|if let Some(ui)=owner.upgrade(){
            if ui.get_exit_pending() || ui.get_owned_dialog_open(){return;}
            submit(&ui,&sender,Command::ResolveStart(ui.get_start_pending_key().into(),cancel,
                SearchInput::from_ui(&ui),task_navigation::Position::capture(&ui)));
        });
    }
    {let w=ui.as_weak();let t=tx.clone();ui.on_start(move||{if let Some(u)=w.upgrade(){
        if u.get_start_record_error() || !u.get_start_pending_key().is_empty(){u.invoke_resolve_start(false);return;}
        if u.get_input_index_preparing() {
            u.invoke_refresh_input_index();
            u.set_status("正在读取动态清单，请完成或取消后再试。".into());
            return;
        }
        let input = SearchInput::from_ui(&u);
        if input.body.enabled {
            if let Some((field, message)) = input.body.body().invalid_near_field() {
                u.set_status(message.into());
                u.invoke_focus_body_field(field);
                return;
            }
        }
        let owner=u.get_scanning().then(||(u.get_active_id().to_string(),u.get_active_started().to_string()));
        submit(&u,&t,Command::Start(input,owner));
    }});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_opened_control(move|id,started,operation,code,prompt|{
        if let Some(u)=w.upgrade(){
            let origin=u.get_section();
            let allowed=|| opened_menu_available(&u,origin);
            if !allowed() { return; }
            if code==4 {
                u.set_owned_dialog_open(true);
                let decision=desktop_shell::confirm_warning_no(u.window(),"结束任务控制核对",prompt.as_str());
                u.set_owned_dialog_open(false);
                if !allowed() {return;}
                match decision {
                    Ok(true)=>(),
                    Ok(false)=>{u.invoke_focus_opened_tasks();return;}
                    Err(error)=>{u.set_status(error.to_string().into());u.invoke_focus_opened_tasks();return;}
                }
            }
            submit(&u,&t,Command::OpenedControl(id.to_string(),started.to_string(),operation.to_string(),code));
        }
    });}
    {let w=ui.as_weak();let t=tx.clone();ui.on_discard_edit(move|id,started,reset|{
        if let Some(u)=w.upgrade(){
            let origin=u.get_section();
            let allowed=|| opened_menu_available(&u,origin);
            if !allowed() { return; }
            u.set_owned_dialog_open(true);
            let decision=desktop_shell::confirm_discard_edit(u.window(),reset);
            u.set_owned_dialog_open(false);
            if !allowed() { return; }
            match decision {
                Ok(true)=>submit(&u,&t,Command::DiscardEdit(id.to_string(),started.to_string(),reset)),
                Ok(false)=>u.invoke_focus_opened_tasks(),
                Err(error)=>{u.set_status(error.to_string().into());u.invoke_focus_opened_tasks();}
            }
        }
    });}
    {let w=ui.as_weak();let t=tx.clone();ui.on_retained_task(move|id,started,remove|{
        if let Some(u)=w.upgrade(){
            if !opened_menu_available(&u,u.get_section()) { return; }
            let command=if remove { Command::RemoveOpened(id.to_string(),started.to_string()) }
                else { Command::Open(task_navigation::Open::Retained(id.to_string(),started.to_string()),
                    SearchInput::from_ui(&u),task_navigation::Position::capture(&u)) };
            submit(&u,&t,command);
        }
    });}
    {let w=ui.as_weak();let t=tx.clone();ui.on_open_history(move|id|{if let Some(u)=w.upgrade(){let input=SearchInput::from_ui(&u);submit(&u,&t,Command::Open(task_navigation::Open::History(id.to_string(),u.get_history_revision().to_string()),input,task_navigation::Position::capture(&u)));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_prepare_history_resume(move|id|{if let Some(u)=w.upgrade(){let input=SearchInput::from_ui(&u);submit(&u,&t,Command::Open(task_navigation::Open::PrepareResume(id.to_string(),u.get_history_revision().to_string()),input,task_navigation::Position::capture(&u)));}});}
    {
        use std::{cell::RefCell, rc::Rc};
        let active = Rc::new(RefCell::new(None::<Arc<AtomicBool>>));
        let running = active.clone();
        let window = ui.as_weak();
        ui.on_cancel_preview_page(move || {
            if let Some(cancel) = running.borrow_mut().take() { cancel.store(true, Ordering::Release); }
            if let Some(ui) = window.upgrade().filter(|ui| ui.get_preview_visual_loading()) {
                ui.set_preview_visual_loading(false);
                ui.set_preview_visual_status(if ui.get_preview_visual_page() == 0 { "已取消读取。" } else { "" }.into());
            }
        });
        let window = ui.as_weak();
        let sender = tx.clone();
        ui.on_read_preview_page(move |page| {
            let Some(ui) = window.upgrade() else { return };
            if ui.get_preview_mode() != 3 || ui.get_preview_visual_kind() == 0 || ui.get_busy() ||
                ui.get_section() != 0 || ui.get_selected().is_empty() { return; }
            let cancel = Arc::new(AtomicBool::new(false));
            if let Some(old) = active.borrow_mut().replace(cancel.clone()) { old.store(true, Ordering::Release); }
            submit(&ui, &sender, Command::VisualPreview {
                id: ui.get_selected().into(), revision: ui.get_page_revision().into(), page, cancel,
            });
            if ui.get_busy() {
                ui.set_preview_visual_request_active(true);
                ui.set_preview_visual_loading(true);
                ui.set_preview_visual_status("正在读取…".into());
            }
        });
        let window = ui.as_weak();
        let folder = data.clone();
        ui.on_remember_preview_mode(move |mode| {
            let Some(ui) = window.upgrade() else { return };
            if !(1..=3).contains(&mode) {return;}
            detached_text::TaskText::changing_tab(&ui,mode);
            detached_visual::TaskBookmark::changing_tab(&ui,mode);
            if ui.get_preferred_preview_mode() == mode { return; }
            ui.set_preferred_preview_mode(mode);
            if desktop_preferences::update(&folder, |fields| {
                fields.insert("preferredDetailsView".into(), json!(mode));
                Ok(true)
            }).is_err() {
                ui.set_status("本次已切换详情页，设置未能保存。".into());
            }
        });
    }
    {
        use std::{cell::RefCell, rc::Rc};
        let active = Rc::new(RefCell::new(None::<Arc<AtomicBool>>));
        let pending = active.clone();
        let window = ui.as_weak();
        ui.on_cancel_preview_find(move || {
            if let Some(cancel) = pending.borrow_mut().take() { cancel.store(true, Ordering::Release); }
            if let Some(ui) = window.upgrade() { ui.set_preview_finding(false); }
        });
        let window = ui.as_weak();
        ui.on_seed_preview_find(move |anchor, cursor| {
            let Some(ui) = window.upgrade() else { return };
            if anchor == cursor { return; }
            let text = ui.get_preview_text();
            let Ok(start) = usize::try_from(anchor.min(cursor)) else { return };
            let Ok(end) = usize::try_from(anchor.max(cursor)) else { return };
            let Some(selected) = text.get(start..end) else {
                ui.set_preview_find_status("所选文字不完整，已保留原查找文字；请重新选择完整字符。".into());
                return;
            };
            if selected.len() != preview_find::limit_input(selected).len() {
                ui.set_preview_find_status("所选文字超过 4096 个字符，已保留原查找文字；请缩短选区后重试。".into());
                return;
            }
            if selected != ui.get_preview_find_text().as_str() {
                ui.invoke_invalidate_preview_find();
                ui.set_preview_find_text(selected.into());
            }
        });
        let window = ui.as_weak();
        ui.on_edit_preview_find(move |text| {
            let limit = preview_find::limit_input(&text);
            if limit.len() != text.len() {
                if let Some(ui) = window.upgrade() { ui.set_preview_find_text(limit.into()); }
            }
        });
        let window = ui.as_weak();
        let sender = tx.clone();
        ui.on_return_current_find(move || {
            let Some(ui)=window.upgrade() else {return};
            if !ui.get_preview_current_note().is_empty() {
                submit(&ui,&sender,Command::ReturnCurrentFind(ui.get_selected().to_string(),ui.get_page_revision().to_string()));
            }
        });
        let window=ui.as_weak();
        let sender=tx.clone();
        ui.on_run_preview_find(move |text, backward, match_case, generation| {
            let Some(ui) = window.upgrade() else { return };
            if !ui.get_preview_find_source() || ui.get_busy() || ui.get_selected().is_empty() || text.is_empty() { return; }
            let cancel = Arc::new(AtomicBool::new(false));
            if let Some(old) = active.borrow_mut().replace(cancel.clone()) { old.store(true, Ordering::Release); }
            submit(&ui, &sender, Command::PreviewFind {
                origin:detached_text::TaskText::current_origin(&ui),
                resume: detached_text::take_find_session(&ui),
                id: ui.get_selected().to_string(), revision: ui.get_page_revision().to_string(), generation,
                text: text.to_string(), backward, match_case, cancel,
            });
            if ui.get_busy() {
                ui.set_preview_finding(true);
                ui.set_preview_find_status("正在查找…".into());
            }
        });
    }
    let preview_timer = Rc::new(slint::Timer::default());
    let active_preview = Rc::new(RefCell::new(None::<Arc<AtomicBool>>));
    {
        for from_selection in [false, true] {
            let weak = ui.as_weak();
            let sender = tx.clone();
            let active = active_preview.clone();
            let timer = preview_timer.clone();
            let preview = move |id: SharedString| {
                let Some(window) = weak.upgrade() else { return };
                if !window.get_ready() || window.get_index_running() { return; }
                if !from_selection && !window.get_result_preview_enabled() { return; }
                let name = if from_selection {
                    window.get_selected_files().iter().find(|row| row.key == id).map(|row| row.name)
                } else { window.get_results().iter().find(|row| row.key == id && row.checked).map(|row| row.name) };
                let Some(name) = name else { return };
                if !from_selection { timer.stop(); }
                if window.get_busy() {
                    if from_selection || !window.get_result_selection_available() { return; }
                    let reading = window.get_preview_result_request_item();
                    let current = if reading.is_empty() { window.get_selected() } else { reading };
                    if current != id || !window.get_pending_preview_result().is_empty() {
                        if window.get_preview_visual_request_active() {
                            window.invoke_cancel_preview_page();
                        } else if let Some(cancel) = active.borrow().as_ref() {
                            cancel.store(true, Ordering::Release);
                        }
                        window.set_pending_preview_result(id);
                        window.set_pending_preview_revision(window.get_page_revision());
                    }
                    return;
                }
                let cancel = Arc::new(AtomicBool::new(false));
                submit(&window, &sender, Command::Preview(id.to_string(), window.get_page_revision().to_string(), from_selection, cancel.clone()));
                if window.get_busy() {
                    active.replace(Some(cancel));
                    window.set_preview_result_request_item(id);
                    show_result_preview_loading(&window, name);
                }
            };
            if from_selection { ui.on_open_selected_file(preview); } else { ui.on_preview(preview); }
        }
    }
    {
        let weak=ui.as_weak();
        let timer=preview_timer.clone();
        let active=active_preview.clone();
        ui.on_result_preview_visibility_changed(move |enabled| {
            let Some(ui)=weak.upgrade() else {return;};
            if !enabled {
                timer.stop();
                let pending=ui.get_pending_preview_result();
                let reading=ui.get_preview_result_request_item();
                let deferred=if !pending.is_empty(){pending}else{reading};
                if !deferred.is_empty() {
                    ui.set_deferred_result_preview(deferred);
                    ui.set_deferred_result_preview_revision(ui.get_page_revision());
                }
                if let Some(cancel)=active.borrow().as_ref(){cancel.store(true,Ordering::Release);}
                if ui.get_preview_visual_request_active(){ui.invoke_cancel_preview_page();}
                ui.set_pending_preview_result("".into());
                ui.set_pending_preview_revision("".into());
                return;
            }
            let target=ui.get_deferred_result_preview();
            if should_resume_result_preview(ui.get_section(),ui.get_page_revision().as_str(),
                ui.get_deferred_result_preview_revision().as_str(),target.as_str(),ui.get_selected().as_str(),
                ui.get_results().iter().any(|row|row.checked && row.key==target)) {
                if ui.get_busy() {
                    ui.set_pending_preview_result(target);
                    ui.set_pending_preview_revision(ui.get_page_revision());
                } else {
                    ui.invoke_preview(target);
                }
            }
        });
    }
    {let w=ui.as_weak();let t=tx.clone();ui.on_stop(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Control(Control::Stop,u.get_active_id().to_string(),u.get_active_started().to_string()));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_recover_job(move||{if let Some(u)=w.upgrade(){
        submit(&u,&t,Command::Control(Control::Recover,u.get_recover_id().to_string(),u.get_recover_started().to_string()));
    }});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_pause(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Control(Control::Pause,u.get_active_id().to_string(),u.get_active_started().to_string()));}});}
    {let w=ui.as_weak();let t=tx.clone();ui.on_resume(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Control(Control::Resume,u.get_active_id().to_string(),u.get_active_started().to_string()));}});}
    {
        let window = ui.as_weak();
        ui.on_editing_task_input(move || {
            use i_slint_core::{items::TextInput, window::WindowInner};
            let Some(ui) = window.upgrade() else { return true; };
            let inner = WindowInner::from_pub(ui.window());
            let Some(focus) = inner.focus_item.borrow().upgrade() else { return false; };
            focus.downcast::<TextInput>().is_some_and(|input| !input.as_pin_ref().read_only())
        });
    }
    {let w=ui.as_weak();let t=tx.clone();ui.on_navigate_task(move|forward|{
        if let Some(u)=w.upgrade(){
            if !u.get_task_navigation_ready() || u.get_comparison_open() ||
                !(if forward {u.get_can_next_task()} else {u.get_can_previous_task()}) {return;}
            submit(&u,&t,Command::Open(task_navigation::Open::Move(forward),SearchInput::from_ui(&u),task_navigation::Position::capture(&u)));
        }
    });}
    {let w=ui.as_weak();let t=tx.clone();ui.on_current_job(move||{if let Some(u)=w.upgrade(){submit(&u,&t,Command::Open(task_navigation::Open::Current(u.get_active_id().to_string(),u.get_active_started().to_string()),SearchInput::from_ui(&u),task_navigation::Position::capture(&u)));}});}
    let menu_shell = Rc::new(result_shell::MenuActions::new(root.clone(), policy.clone(), package.clone()));
    let _density_timer = result_density::wire(&ui, &data, tx.clone(), menu_shell.page.clone());
    let _annotation_columns_timer = result_annotations::wire_columns(&ui, tx.clone());
    result_open_with::wire(&ui, &result_open_with, menu_shell.page.clone(), tx.clone(), root.clone(), data.clone(), policy.clone(), package.clone());
    external_editor::wire(&ui, menu_shell.page.clone(), tx.clone(), root.clone(), data.clone(), policy.clone(), package.clone());
    let start_save_recovery = result_save_copy::wire(&ui, menu_shell.page.clone(), tx.clone(), root.clone(),
        data.clone(), package.clone(), policy.clone());
    result_thumbnails::wire(&ui, &thumbnail_scope, &thumbnail_gallery, tx.clone(), menu_shell.page.clone());
    install_result_window_actions(&ui, &tx, preview_timer, active_preview, menu_shell.clone())?;
    let tray=std::rc::Rc::new(std::cell::RefCell::new(None::<desktop_shell::Tray>));
    {
        let tray = tray.clone();
        let window = ui.as_weak();
        ui.on_background_reminders(move |first_match, completion| {
            let Some(ui) = window.upgrade() else { return; };
            if ui.get_exit_pending() || ui.get_exit_preparing() { return; }
            if let Some(tray) = tray.borrow().as_ref() {
                tray.remind(first_match, completion, reminders.get());
            }
        });
    }
    {
        let window = ui.as_weak();
        let tray = tray.clone();
        ui.on_wake_window(move || {
            let Some(ui) = window.upgrade() else { return };
            if ui.get_exit_preparing() && !ui.get_exit_pending() { return }
            desktop_shell::show_session_window(&ui, tray.borrow().as_ref(), true);
        });
    }
    let session_ending = std::rc::Rc::new(std::cell::RefCell::new(None));
    let worker_handle = std::rc::Rc::new(std::cell::RefCell::new(None));
    {
        let ready_ui=ui.as_weak();
        let ready_session = session_ending.clone();
        let ready_worker = worker_handle.clone();
        let ready_tray=tray.clone();
        let ready_settings=settings_window.as_weak();
        let ready_menu_shell_page = menu_shell.page.clone();
        let tray_root=root.clone();
        let tray_sender=tx.clone();
        let ready=move || {
            let Some(ui)=ready_ui.upgrade() else{return;};
            match desktop_shell::SessionEnding::install(&ui) {
                Ok(session) => *ready_session.borrow_mut() = Some(session),
                Err(error) => {
                    ui.set_status(error.to_string().into());
                    ui.set_busy(false);
                    if background && desktop_shell::show_main_window_in_work_area(&ui).is_err() { let _ = slint::quit_event_loop(); }
                    return;
                },
            }
            if !background {
                desktop_shell::fit_main_window_to_work_area(&ui);
                let window = ui.as_weak();
                // The first redraw can finish Windows' normal cascaded placement.
                desktop_shell::after_main_redraw(&ui, move || {
                    if let Some(ui) = window.upgrade() { desktop_shell::fit_main_window_to_work_area(&ui); }
                });
            }
            if let Some(settings) = ready_settings.upgrade() { settings.invoke_initialize_wake_shortcut(); }
            let observations=tray_root.clone();
            match desktop_shell::Tray::install(&ui,tray_sender,move |state| {
                let _=evidence(&observations,"tray-state",&json!({"state":state}));
            }) {
                Ok(icon)=>{
                    let available=icon.available();
                    if background && icon.hide() { ui.set_input_index_hidden(true); }
                    *ready_tray.borrow_mut()=Some(icon);
                    let _=evidence(&tray_root,"tray-setup",&json!({"available":available}));
                },
                Err(error)=>{
                    let _=evidence(&tray_root,"tray-setup",&json!({"available":false,"reason":error.to_string()}));
                },
            }
            if background && !ui.get_input_index_hidden() && desktop_shell::show_main_window_in_work_area(&ui).is_err() {
                let _ = slint::quit_event_loop();
                return;
            }
            let weak = ui.as_weak();
            *ready_worker.borrow_mut() = Some(thread::spawn(move || {
                worker(root, package, data, profiles, endpoint, runtime, scope, conditions, policy,
                       pending, mcp_available, weak, rx, location_cancel, ready_menu_shell_page);
            }));
            start_save_recovery();
        };
        let weak=ui.as_weak();
        let send=tx.clone();
        let when_ready=if background {
            let window=ui.as_weak();
            slint::spawn_local(async move {
                let Some(ui)=window.upgrade() else { return; };
                match ui.window().winit_window().await {
                    Ok(_) => ready(),
                    Err(error) => {
                        ui.set_status(error.to_string().into());
                        ui.set_busy(false);
                        if desktop_shell::show_main_window_in_work_area(&ui).is_err() { let _ = slint::quit_event_loop(); }
                    }
                }
            })?;
            None
        } else { Some(ready) };
        let import_window=text_import.as_weak();
        desktop_shell::file_drop(&ui,when_ready,move |paths|{
            let Some(ui)=weak.upgrade() else{return;};
            let section=ui.get_section();
            if section==2 {
                if let Some(window)=import_window.upgrade() {
                    if let Err(e)=rule_workspace::text_import::drop_rules(&ui,&window,&send,paths) {
                        ui.set_rule_status(e.to_string().into());
                        ui.set_status(e.to_string().into());
                    }
                }
                return;
            }
            if !matches!(section,0|4)||!ui.get_ready()||ui.get_busy()||ui.get_scanning()||ui.get_index_running()||ui.get_scope_live(){
                ui.set_status("请在空闲的查找结果或位置设置中拖入文件".into());
                return;
            }
            let (existing,recursive)=if section==4{
                (ui.get_scope_draft_path().to_string(),ui.get_scope_draft_recursive())
            }else{(ui.get_scope_input().to_string(),ui.get_scope_recursive())};
            submit(&ui,&send,Command::StageDroppedScope(paths,existing,recursive,section));
        });
    }
    if !background { ui.show()?; }
    {
        let window = ui.as_weak();
        let tray = tray.clone();
        let deferred = ui.as_weak();
        ui.on_resume_session_notice(move || {
            if let Some(ui) = deferred.upgrade() { finish_deferred_session_notice(&ui); }
        });
        ui.on_session_end(move || {
            if let Some(ui) = window.upgrade() {
                handle_session_end(&ui, tray.borrow().as_ref());
            }
        });
    }
    {
        let weak=ui.as_weak();
        let about=about.as_weak();
        let tray=tray.clone();
        ui.window().on_close_requested(move||{
            if let Some(ui)=weak.upgrade(){
                if ui.get_exit_preparing() || ui.get_exit_pending() || ui.get_owned_dialog_open() { return slint::CloseRequestResponse::KeepWindowShown; }
                if ui.get_ready()&&tray.borrow().as_ref().is_some_and(|tray|tray.hide()) {
                    ui.invoke_suspend_input_index();
                    ui.set_input_index_hidden(true);
                    if let Some(about)=about.upgrade() { let _=about.hide(); }
                    return slint::CloseRequestResponse::KeepWindowShown;
                }
                if ui.get_ready(){
                    ui.set_status("通知区域暂时不可用，可从右上角的更多菜单退出".into());
                }else if !ui.get_busy(){ui.invoke_exit();}
            }
            slint::CloseRequestResponse::KeepWindowShown
        });
    }
    let result=if background { slint::run_event_loop_until_quit() } else { slint::run_event_loop() };
    drop(listener);
    settings_window.invoke_stop_wake_shortcut();
    drop(session_ending.borrow_mut().take());
    drop(tray.borrow_mut().take());
    drop(ui);drop(tx);
    drop(menu_shell);
    if let Some(handle) = worker_handle.borrow_mut().take() {
        handle.join().map_err(|_|"Worker panicked")?;
    }
    result?;
    Ok(())
}
