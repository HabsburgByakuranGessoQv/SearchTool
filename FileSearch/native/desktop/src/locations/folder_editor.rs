use crate::{
    AdvancedConditionsWindow, AdvancedDraft, Command, FolderConditionRow, FolderConditionWindow,
    Peer, PublicLocationFiltersWindow, Result, RetainedFolderCondition, SearchWindow, desktop_shell, history_tasks, require, submit,
    scan_conditions::{FolderDraft, MAX_ADDITIONAL_FOLDER_GROUPS, additional_folder_drafts, folder_draft, folder_lines},
};
use serde_json::{Value, json};
use slint::{CloseRequestResponse, ComponentHandle, LogicalSize, Model, ModelRc, VecModel, Weak, winit_030::WinitWindowAccessor};
use std::sync::mpsc::SyncSender;

const MODES: [&str; 3] = ["PlainText", "RegularExpression", "Boolean"];
const MODE_LABELS: [&str; 3] = ["普通文字", "有界正则", "布尔子集"];
const EMPTY_GROUP: &str = "请先填写本组条件，再添加下一组。";
const FULL_GROUPS: &str = "目录条件组已达到上限，请先移除不需要的组。";
const TOO_MANY: &str = "所在目录条件无效或过多：每组最多32段、8192字符；合计最多33组、128段、32768字符。";

fn empty() -> FolderDraft {
    FolderDraft { include: String::new(), exclude: String::new(), match_case: false, mode: 0 }
}

fn has_parts(group: &FolderDraft) -> bool {
    folder_lines(&group.include).chain(folder_lines(&group.exclude)).next().is_some()
}

fn row(group: &FolderDraft) -> FolderConditionRow {
    FolderConditionRow {
        included: group.include.as_str().into(), excluded: group.exclude.as_str().into(),
        case_sensitive: group.match_case, mode: group.mode,
    }
}

fn from_row(row: FolderConditionRow) -> FolderDraft {
    FolderDraft { include: row.included.into(), exclude: row.excluded.into(), match_case: row.case_sensitive, mode: row.mode }
}

fn mode_label(mode: i32) -> &'static str {
    MODE_LABELS.get(mode as usize).copied().unwrap_or("未知模式")
}

pub(super) fn summary(primary: &FolderDraft, rest: &[FolderDraft]) -> String {
    let mut groups = std::iter::once(primary).chain(rest).filter(|group| has_parts(group));
    let Some(group) = groups.next() else { return "不限".into() };
    let additional = groups.count();
    if additional > 0 { return format!("{}组需同时满足", additional + 1); }
    format!("包含{}段，不含{}段，{}{}", folder_lines(&group.include).count(), folder_lines(&group.exclude).count(),
        mode_label(group.mode), if group.match_case { "，区分大小写" } else { "" })
}

pub(super) fn read_fields(view: &AdvancedDraft<'_>) -> (FolderDraft, Vec<FolderDraft>) {
    let primary = FolderDraft {
        include: view.get_scan_folder_include().into(), exclude: view.get_scan_folder_exclude().into(),
        match_case: view.get_scan_folder_case(), mode: view.get_scan_folder_mode(),
    };
    (primary, view.get_scan_folder_groups().iter().map(from_row).collect())
}

pub(super) fn show_fields(view: &AdvancedDraft<'_>, primary: &FolderDraft, rest: &[FolderDraft]) {
    view.set_scan_folder_include(primary.include.as_str().into());
    view.set_scan_folder_exclude(primary.exclude.as_str().into());
    view.set_scan_folder_case(primary.match_case);
    view.set_scan_folder_mode(primary.mode);
    view.set_scan_folder_groups(ModelRc::new(VecModel::from(rest.iter().map(row).collect::<Vec<_>>())));
    view.set_folder_summary(summary(primary, rest).into());
}

fn description(group: &FolderDraft) -> String {
    let mut lines = vec!["所在目录条件（1组同时满足）".into(),
        format!("  第1组：{}，{}区分大小写", mode_label(group.mode), if group.match_case { "" } else { "不" })];
    for (label, content) in [("包含任一", &group.include), ("不含任何", &group.exclude)] {
        if !content.is_empty() {
            let parts = folder_lines(content).map(|text| format!("“{text}”")).collect::<Vec<_>>().join("、");
            lines.push(format!("  {label}：{parts}"));
        }
    }
    lines.join("\n")
}

fn form(editor: &FolderConditionWindow) -> FolderDraft {
    FolderDraft { include: editor.get_included().into(), exclude: editor.get_excluded().into(),
        match_case: editor.get_case_sensitive(), mode: editor.get_mode() }
}

fn retained(editor: &FolderConditionWindow) -> Vec<FolderDraft> {
    editor.get_retained().iter().map(|item| from_row(item.condition)).collect()
}

fn load_form(editor: &FolderConditionWindow, current: &FolderDraft) {
    editor.set_included(current.include.as_str().into());
    editor.set_excluded(current.exclude.as_str().into());
    editor.set_case_sensitive(current.match_case);
    editor.set_mode(current.mode);
}

fn load_retained(editor: &FolderConditionWindow, groups: &[FolderDraft]) {
    let rows = groups.iter().map(|group| RetainedFolderCondition {
        condition: row(group), description: description(group).into(),
    }).collect::<Vec<_>>();
    editor.set_retained(ModelRc::new(VecModel::from(rows)));
    if groups.is_empty() { editor.set_groups_expanded(false); }
}

fn raw_request(primary: &FolderDraft, rest: &[FolderDraft]) -> Result<Value> {
    fn leaf(group: &FolderDraft) -> Result<Value> {
        require(group.include.len() <= 32768 && group.exclude.len() <= 32768, TOO_MANY)?;
        let included = folder_lines(&group.include).collect::<Vec<_>>();
        let excluded = folder_lines(&group.exclude).collect::<Vec<_>>();
        require(included.len() + excluded.len() <= 32, TOO_MANY)?;
        let mode = MODES.get(group.mode as usize).ok_or(TOO_MANY)?;
        Ok(json!({"included":included,"excluded":excluded,"matchCase":group.match_case,"mode":mode}))
    }
    require(rest.len() <= MAX_ADDITIONAL_FOLDER_GROUPS, TOO_MANY)?;
    let mut filter = leaf(primary)?;
    if !rest.is_empty() { filter["required"] = json!(rest.iter().map(leaf).collect::<Result<Vec<_>>>()?); }
    Ok(json!({"roots":[],"folderFilter":filter}))
}

#[derive(Clone, Copy)]
enum Owner { Wide, Narrow, Public }

impl Owner {
    fn valid(self, main: &SearchWindow, advanced: &AdvancedConditionsWindow, public: &PublicLocationFiltersWindow) -> bool {
        match self {
            Self::Wide => main.get_section() == 0 && main.get_more_conditions_inline() && !advanced.window().is_visible(),
            Self::Narrow => main.get_section() == 0 && advanced.window().is_visible(),
            Self::Public => public.window().is_visible() && public.get_available() && !public.get_working()
                && public.get_selected() >= 0,
        }
    }

    fn nested(self) -> bool { !matches!(self, Self::Wide) }

    fn parent<'a>(self, main: &'a SearchWindow, advanced: &'a AdvancedConditionsWindow,
        public: &'a PublicLocationFiltersWindow) -> &'a slint::Window {
        match self {
            Self::Wide => main.window(),
            Self::Narrow => advanced.window(),
            Self::Public => public.window(),
        }
    }
}

#[derive(Clone)]
struct Editor {
    main: Weak<SearchWindow>,
    advanced: Weak<AdvancedConditionsWindow>,
    public: Weak<PublicLocationFiltersWindow>,
    view: Weak<FolderConditionWindow>,
    tx: SyncSender<Command>,
}

impl Editor {
    fn open(&self, owner: Owner) {
        let (Some(main), Some(advanced), Some(public), Some(view)) =
            (self.main.upgrade(), self.advanced.upgrade(), self.public.upgrade(), self.view.upgrade()) else { return };
        if !owner.valid(&main, &advanced, &public) || main.get_owned_dialog_open() != owner.nested() || view.get_active()
            || !main.get_ready() || main.get_busy() || main.get_scanning() || main.get_index_running()
            || main.get_exit_pending() || main.get_exit_preparing() { return; }
        let (primary, rest) = match owner {
            Owner::Wide => read_fields(&main.global::<AdvancedDraft>()),
            Owner::Narrow => read_fields(&advanced.global::<AdvancedDraft>()),
            Owner::Public => (FolderDraft { include: public.get_folder_include().into(), exclude: public.get_folder_exclude().into(),
                match_case: public.get_folder_case(), mode: public.get_folder_mode() }, Vec::new()),
        };
        view.set_revision(view.get_revision().wrapping_add(1));
        view.set_single_group(matches!(owner, Owner::Public));
        view.set_dark(main.get_dark());
        view.set_ui_font(main.get_ui_font());
        view.set_error("".into());
        view.set_checking(false);
        view.set_groups_expanded(false);
        load_form(&view, &primary);
        load_retained(&view, &rest);
        view.invoke_reset_scroll();
        view.window().set_size(LogicalSize::new(644., 441.));
        main.set_owned_dialog_open(true);
        let parent = owner.parent(&main, &advanced, &public);
        match desktop_shell::show_window_owned_by(parent, parent, view.window()) {
            Ok(()) => { view.set_active(true); view.invoke_focus_first(); }
            Err(error) => {
                main.set_owned_dialog_open(owner.nested());
                main.set_status(format!("未打开所在目录条件：{error}").into());
            }
        }
    }

    fn close(&self) {
        let (Some(main), Some(advanced), Some(public), Some(view)) =
            (self.main.upgrade(), self.advanced.upgrade(), self.public.upgrade(), self.view.upgrade()) else { return };
        if !view.get_active() { return; }
        let owner = if advanced.window().is_visible() { Owner::Narrow }
            else if view.get_single_group() { Owner::Public } else { Owner::Wide };
        close_window(&main, &advanced, &public, &view, owner);
    }

    fn check(&self, action: Action) {
        let (Some(main), Some(advanced), Some(public), Some(view)) =
            (self.main.upgrade(), self.advanced.upgrade(), self.public.upgrade(), self.view.upgrade()) else { return };
        if !view.get_active() || view.get_checking() || !main.get_ready() || main.get_busy() ||
            main.get_exit_pending() || main.get_exit_preparing() || main.get_scanning() || main.get_index_running() { return; }
        let owner = if advanced.window().is_visible() { Owner::Narrow }
            else if view.get_single_group() { Owner::Public } else { Owner::Wide };
        if !owner.valid(&main, &advanced, &public) || view.get_single_group() && !matches!(action, Action::Apply) { return; }
        let current = form(&view);
        if matches!(action, Action::Add) && !has_parts(&current) { view.set_error(EMPTY_GROUP.into()); return; }
        let prior = retained(&view);
        if matches!(action, Action::Swap(index) if index >= prior.len()) { return; }
        let groups = if matches!(action, Action::Swap(_)) { &[] } else { &prior[..] };
        match raw_request(&current, groups) {
            Ok(request) => {
                view.set_checking(true);
                submit(&main, &self.tx, Command::CheckFolderCondition(Check {
                    request, action, owner, revision: view.get_revision(),
                    main: self.main.clone(), advanced: self.advanced.clone(), public: self.public.clone(), view: self.view.clone(),
                }));
                if !main.get_busy() {
                    view.set_checking(false);
                    view.set_error("后台暂时无法检查目录条件。请稍后重试。".into());
                }
            }
            Err(error) => view.set_error(error.to_string().into()),
        }
    }
}

fn close_window(main: &SearchWindow, advanced: &AdvancedConditionsWindow, public: &PublicLocationFiltersWindow,
    view: &FolderConditionWindow, owner: Owner) {
    view.set_active(false);
    view.set_checking(false);
    view.set_revision(view.get_revision().wrapping_add(1));
    let parent = owner.parent(main, advanced, public);
    desktop_shell::hide_child_window(parent, view.window());
    main.set_owned_dialog_open(owner.nested());
    if owner.valid(main, advanced, public) {
        match owner {
            Owner::Wide | Owner::Narrow => {
                let fields = if owner.nested() { advanced.global::<AdvancedDraft>() } else { main.global::<AdvancedDraft>() };
                fields.set_folder_editor_focus(fields.get_folder_editor_focus().wrapping_add(1));
            }
            Owner::Public => public.invoke_focus_folder(),
        }
    }
    crate::finish_deferred_session_notice(main);
}

#[derive(Clone, Copy)]
enum Action { Apply, Add, Swap(usize) }

pub(super) struct Check {
    request: Value,
    action: Action,
    owner: Owner,
    revision: i32,
    main: Weak<SearchWindow>,
    advanced: Weak<AdvancedConditionsWindow>,
    public: Weak<PublicLocationFiltersWindow>,
    view: Weak<FolderConditionWindow>,
}

impl Check {
    pub(super) fn run(self, peer: &mut Peer) {
        let outcome = history_tasks::normalize(&mut |operation, request| peer.call(operation, request), &self.request)
            .and_then(|request| {
                let filter = &request["folderFilter"];
                let primary = folder_draft(filter)?;
                let rest = additional_folder_drafts(filter)?;
                Ok((primary, rest))
            }).map_err(|error| error.to_string());
        let _ = self.view.clone().upgrade_in_event_loop(move |view| self.finish(view, outcome));
    }

    fn finish(self, view: FolderConditionWindow, outcome: std::result::Result<(FolderDraft, Vec<FolderDraft>), String>) {
        let Some(main) = self.main.upgrade() else { return };
        main.set_busy(false);
        if !view.get_active() || !view.get_checking() || view.get_revision() != self.revision { return; }
        view.set_checking(false);
        let (Some(advanced), Some(public)) = (self.advanced.upgrade(), self.public.upgrade()) else { return };
        if !self.owner.valid(&main, &advanced, &public) || !main.get_owned_dialog_open() || main.get_exit_pending() || main.get_exit_preparing() { return; }
        let (primary, rest) = match outcome {
            Ok(value) => value,
            Err(error) => { view.set_error(error.into()); return; }
        };
        match self.action {
            Action::Apply => {
                match self.owner {
                    Owner::Wide => show_fields(&main.global::<AdvancedDraft>(), &primary, &rest),
                    Owner::Narrow => show_fields(&advanced.global::<AdvancedDraft>(), &primary, &rest),
                    Owner::Public => {
                        public.set_folder_include(primary.include.into());
                        public.set_folder_exclude(primary.exclude.into());
                        public.set_folder_case(primary.match_case);
                        public.set_folder_mode(primary.mode);
                        public.invoke_nested_conditions_changed();
                    }
                }
                close_window(&main, &advanced, &public, &view, self.owner);
            }
            Action::Add => {
                if rest.len() >= MAX_ADDITIONAL_FOLDER_GROUPS { view.set_error(FULL_GROUPS.into()); return; }
                let groups = std::iter::once(primary).chain(rest).collect::<Vec<_>>();
                load_retained(&view, &groups);
                load_form(&view, &empty());
                view.set_error("".into());
                view.set_groups_expanded(true);
                view.invoke_focus_include();
            }
            Action::Swap(index) => {
                let mut groups = retained(&view);
                if index >= groups.len() { return; }
                let target = groups.remove(index);
                if has_parts(&primary) { groups.insert(index, primary); }
                load_retained(&view, &groups);
                load_form(&view, &target);
                view.set_error("".into());
                view.invoke_focus_include();
            }
        }
    }
}

pub(super) fn wire(main: &SearchWindow, advanced: &AdvancedConditionsWindow, public: &PublicLocationFiltersWindow,
    view: &FolderConditionWindow, tx: &SyncSender<Command>) {
    let _ = view.window().has_winit_window();
    desktop_shell::track_window_icons(view.window());
    let editor = Editor { main: main.as_weak(), advanced: advanced.as_weak(), public: public.as_weak(), view: view.as_weak(), tx: tx.clone() };
    let link = editor.clone();
    main.global::<AdvancedDraft>().on_edit_folder_condition(move || link.open(Owner::Wide));
    let link = editor.clone();
    advanced.global::<AdvancedDraft>().on_edit_folder_condition(move || link.open(Owner::Narrow));
    let link = editor.clone();
    public.on_edit_folder(move || link.open(Owner::Public));
    let link = editor.clone();
    view.on_apply(move || link.check(Action::Apply));
    let link = editor.clone();
    view.on_add_group(move || link.check(Action::Add));
    let link = editor.clone();
    view.on_edit_group(move |index| { if let Ok(index) = usize::try_from(index) { link.check(Action::Swap(index)); } });
    let weak = view.as_weak();
    view.on_remove_group(move |index| {
        let Some(view) = weak.upgrade() else { return };
        let Ok(index) = usize::try_from(index) else { return };
        let mut groups = retained(&view);
        if view.get_active() && !view.get_single_group() && !view.get_checking() && index < groups.len() {
            groups.remove(index);
            load_retained(&view, &groups);
        }
    });
    let weak = view.as_weak();
    view.on_clear(move || {
        if let Some(view) = weak.upgrade() {
            if view.get_active() && !view.get_checking() {
                load_form(&view, &empty());
                load_retained(&view, &[]);
            }
        }
    });
    let link = editor.clone();
    view.on_cancel(move || link.close());
    view.window().on_close_requested(move || {
        editor.close();
        CloseRequestResponse::KeepWindowShown
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn validation_keeps_raw_spaces_modes_and_order_for_the_existing_contract() {
        let first = FolderDraft { include: "alpha\n ".into(), exclude: "skip".into(), match_case: true, mode: 0 };
        let second = FolderDraft { include: "beta AND gamma".into(), mode: 2, ..empty() };
        let request = raw_request(&first, &[second]).unwrap();
        let filter = &request["folderFilter"];
        assert_eq!(filter["included"], json!(["alpha", " "]));
        assert_eq!(filter["matchCase"], true);
        assert_eq!(filter["required"][0]["mode"], "Boolean");
        assert_eq!(summary(&first, &[]), "包含2段，不含1段，普通文字，区分大小写");
        let oversized = FolderDraft { include: "same\n".repeat(33), ..empty() };
        assert!(raw_request(&oversized, &[]).is_err());
    }
}
