use super::{evidence, field, history_tasks, new_guid, package_entry, post, require, Command, Peer, Policy, PublicGroupRow, PublicLocationFiltersWindow, PublicSegmentRow, Result, SearchWindow, SettingsWindow};
use serde_json::{json, Value};
use slint::{CloseRequestResponse, ComponentHandle, LogicalSize, Model, ModelRc, VecModel, Weak, winit_030::WinitWindowAccessor};
use std::{cell::RefCell, collections::HashSet, path::Path, rc::Rc, sync::mpsc::SyncSender};

const FOLDER_MODES: [&str;3] = ["PlainText", "RegularExpression", "Boolean"];
const SEGMENT_MODES: [&str;2] = ["Literal", "RegularExpression"];
const MAX_GROUPS: usize = 32;

pub(super) struct Action {
    view: Weak<PublicLocationFiltersWindow>,
    operation: Operation,
}

enum Operation {
    Open,
    Reload,
    Save { expected: Value, groups: Vec<Value> },
    Inspect,
    Restore,
}

#[derive(Default)]
pub(super) struct Catalog {
    saved: Option<Snapshot>,
    load_error: Option<String>,
    recovery: Vec<Value>,
}

struct Snapshot { stamp: Value, groups: Vec<Value> }

#[derive(Clone, Default)]
struct Draft {
    name: String, enabled: bool, included: String, excluded: String, sources: String, mixed: String,
    folder_include: String, folder_exclude: String, folder_case: bool, folder_mode: i32,
    segmented: bool, anchor: String, segments: Vec<PublicSegmentRow>,
}

pub(super) fn prepare(peer:&mut Peer, request:Value, root:&Path, policy:&Policy)->Result<Value> {
    prepare_locations(request, &json!({"enabled":false,"sources":[]}), root, policy, |op, payload| peer.call(op, payload))
}

pub(super) fn prepare_locations(request: Value, definition: &Value, root: &Path, policy: &Policy,
    mut call: impl FnMut(&str, Value) -> Result<Value>,
) -> Result<Value> {
    let payload = || history_tasks::location_payload(&request, definition, &Value::Null, root, policy);
    let merged = call("preparePublicLocationFilters", payload()?)?;
    let resolved = if merged != false {
        merged
    } else if definition["enabled"] == true || definition["segmented"]["enabled"] == true || definition["mixed"]["enabled"] == true {
        call("resolveDesktopConditionLocations", payload()?)?
    } else {
        return Ok(request);
    };
    if request["resultScope"].is_null() {
        history_tasks::admit_resolved(&resolved, root, policy)?;
    } else {
        require(resolved["resultScope"] == request["resultScope"] && resolved["roots"] == json!([]),
            "公共位置过滤不能更改已固定的结果范围。")?;
        let omitted: Vec<std::path::PathBuf> = serde_json::from_value(resolved["excludedRoots"].clone())?;
        require(policy.excluded()?.iter().all(|path| omitted.contains(path)), "结果范围缺少必要排除位置。")?;
    }
    Ok(resolved)
}

fn strings(value:&Value)->Result<String> {
    value.as_array().ok_or("公共组位置列表无效")?.iter().map(|line|line.as_str().ok_or("公共组位置文字无效".into()))
        .collect::<Result<Vec<_>>>().map(|lines|lines.join("\n"))
}

fn lines(text:&str)->Vec<&str> {
    text.split(['\r','\n']).map(str::trim).filter(|line| !line.is_empty()).collect()
}

fn mode(choices:&[&str], value:&Value)->Result<i32> {
    choices.iter().position(|candidate|value==*candidate).map(|n|n as i32).ok_or("公共组匹配模式无效".into())
}

impl Draft {
    fn pull(&mut self, view: &PublicLocationFiltersWindow) {
        self.included = view.get_included().into();
        self.excluded = view.get_excluded().into();
        self.sources = view.get_sources().into();
        self.mixed = view.get_mixed().into();
        self.folder_include = view.get_folder_include().into();
        self.folder_exclude = view.get_folder_exclude().into();
        self.folder_case = view.get_folder_case();
        self.folder_mode = view.get_folder_mode();
        self.segmented = view.get_segment_enabled();
        self.anchor = view.get_anchor().into();
        self.segments = view.get_segments().iter().collect();
    }

    fn read(group:&Value)->Result<Self> {
        let mut draft=Self { name:field(group,"name")?.into(),enabled:group["enabled"].as_bool().ok_or("公共组启用状态无效")?,
            included:strings(&group["included"])?,excluded:strings(&group["excluded"])?,sources:strings(&group["dynamicSources"])?,
            mixed:group["mixedExpression"].as_str().unwrap_or("").into(),..Default::default() };
        let folder=&group["folderFilter"];
        if !folder.is_null() {
            draft.folder_mode=match folder.get("mode"){Some(value)=>mode(&FOLDER_MODES,value)?,None=>0};
            draft.folder_include=strings(&folder["included"])?;
            draft.folder_exclude=strings(&folder["excluded"])?;
            draft.folder_case=folder["matchCase"].as_bool().ok_or("目录条件大小写选项无效")?;
        }
        let segmented=&group["segmented"];
        if !segmented.is_null() {
            draft.segmented=segmented["enabled"].as_bool().ok_or("公共组分段状态无效")?;
            draft.anchor=field(segmented,"anchor")?.into();
            for segment in segmented["segments"].as_array().ok_or("公共组分段定义无效")? {
                draft.segments.push(PublicSegmentRow { text:field(segment,"text")?.into(),mode:mode(&SEGMENT_MODES,&segment["mode"])?,
                    match_case:segment["matchCase"].as_bool().ok_or("分段大小写选项无效")? });
            }
            require(draft.segments.len()<=32,"公共组分段数量无效")?;
        }
        Ok(draft)
    }

    fn encode(&self,id:&str)->Result<Value> {
        let positive=super::scan_conditions::folder_lines(&self.folder_include).collect::<Vec<_>>();
        let negative=super::scan_conditions::folder_lines(&self.folder_exclude).collect::<Vec<_>>();
        let folder=if positive.is_empty() && negative.is_empty(){Value::Null}else {
            let mode=FOLDER_MODES.get(self.folder_mode as usize).ok_or("请选择目录匹配模式")?;
            json!({"mode":mode,"included":positive,"excluded":negative,"matchCase":self.folder_case})
        };
        let segmented=if self.anchor.is_empty() && self.segments.is_empty() && !self.segmented {Value::Null}else {
            let segments=self.segments.iter().map(|row|{
                let mode=SEGMENT_MODES.get(row.mode as usize).ok_or("请选择分段匹配模式")?;
                Ok(json!({"text":row.text.as_str(),"mode":mode,"matchCase":row.match_case}))
            }).collect::<Result<Vec<_>>>()?;
            json!({"enabled":self.segmented,"anchor":self.anchor,"segments":segments})
        };
        let mixed=(!self.mixed.trim().is_empty()).then_some(&self.mixed);
        Ok(json!({"id":id,"name":self.name.trim(),"enabled":self.enabled,"included":lines(&self.included),"excluded":lines(&self.excluded),
            "dynamicSources":lines(&self.sources),"mixedExpression":mixed,"folderFilter":folder,"segmented":segmented}))
    }

    fn show(&self, view: &PublicLocationFiltersWindow) {
        view.set_included(self.included.as_str().into());
        view.set_excluded(self.excluded.as_str().into());
        view.set_sources(self.sources.as_str().into());
        view.set_mixed(self.mixed.as_str().into());
        view.set_folder_include(self.folder_include.as_str().into());
        view.set_folder_exclude(self.folder_exclude.as_str().into());
        view.set_folder_case(self.folder_case);
        view.set_folder_mode(self.folder_mode);
        view.set_segment_enabled(self.segmented);
        view.set_anchor(self.anchor.as_str().into());
        view.set_segments(ModelRc::new(VecModel::from(self.segments.clone())));
    }

    fn row(&self) -> PublicGroupRow {
        let included = super::scan_conditions::folder_lines(&self.folder_include).count();
        let excluded = super::scan_conditions::folder_lines(&self.folder_exclude).count();
        let mode = ["普通文字", "有界正则", "布尔子集"].get(self.folder_mode as usize).unwrap_or(&"");
        let folder = if included + excluded == 0 { "不限".into() } else { format!("含{included}段/不含{excluded}段 {mode}") };
        let segment = if self.segments.is_empty() { "无".into() } else {
            format!("{}段{}", self.segments.len(), if self.segmented { "" } else { "（停用）" })
        };
        PublicGroupRow {
            name: self.name.as_str().into(),
            enabled: self.enabled,
            folder: folder.into(),
            segment: segment.into(),
        }
    }
}

fn snapshot(value:Value)->Result<Snapshot> {
    let stamp=value.get("stamp").ok_or("公共组版本回执无效")?.clone();
    require(stamp.is_null() || stamp.as_str().is_some_and(package_entry::hex),"公共组版本摘要无效")?;
    let groups=value["groups"].as_array().ok_or("公共组列表回执无效")?;
    require(groups.len()<=MAX_GROUPS && (!stamp.is_null() || groups.is_empty()),"公共组列表边界无效")?;
    let mut ids=HashSet::new();
    for group in groups {
        let id=field(group,"id")?;
        require(id.len()==32 && id.bytes().all(|ch|matches!(ch,b'0'..=b'9'|b'a'..=b'f')) && ids.insert(id),"公共组标识无效")?;
        Draft::read(group)?;
    }
    Ok(Snapshot {stamp,groups:groups.clone()})
}

enum Reply {
    Loaded(String, String),
    Inspect(String),
    Failed(String, bool),
}

impl Catalog {
    // Only enabled groups affect the next request. Names and storage stamps
    // are presentation metadata, not search conditions.
    pub(super) fn comparison_signature(&self, include_static: bool, result_scoped: bool) -> Value {
        let Some(saved) = &self.saved else { return json!({"unavailable":self.load_error.is_some()}); };
        let active = saved.groups.iter().filter(|group| group["enabled"] == true).collect::<Vec<_>>();
        let distinct = |field: &str| {
            let mut seen = HashSet::new();
            active.iter().flat_map(|group| group[field].as_array().into_iter().flatten())
                .filter_map(Value::as_str).filter(|value| seen.insert((*value).to_owned()))
                .map(str::to_owned).collect::<Vec<_>>()
        };
        let segmented = active.iter().filter(|group| group["segmented"]["enabled"] == true)
            .map(|group| group["segmented"].clone()).collect::<Vec<_>>();
        let mixed = active.iter().map(|group| group["mixedExpression"].clone()).collect::<Vec<_>>();
        let folders = if include_static { active.iter().filter(|group| !group["folderFilter"].is_null())
            .map(|group| group["folderFilter"].clone()).collect::<Vec<_>>() } else { Vec::new() };
        json!({"unavailable":false,"dynamicSources":distinct("dynamicSources"),"segmented":segmented,"mixed":mixed,
            "included":if include_static && !result_scoped { distinct("included") } else { Vec::new() },
            "excluded":if include_static { distinct("excluded") } else { Vec::new() },"folders":folders})
    }
    pub fn execute(&mut self, action: Action, peer: &mut Peer, root: &Path, weak: &Weak<SearchWindow>) {
        let reply = match action.operation {
            Operation::Open => match self.reload(peer) {
                Ok(()) => self.loaded(String::new()),
                Err(error) => Reply::Failed(error.to_string(), true),
            },
            Operation::Reload => match self.reload(peer) {
                Ok(()) => self.loaded("已重新读取，请核对后继续。".into()),
                Err(error) => Reply::Failed(error.to_string(), true),
            },
            Operation::Save { expected, groups } => match self.write(peer, root, expected, groups) {
                Ok(()) => self.loaded("已保存，下次查找使用启用的过滤组。".into()),
                Err(error) => {
                    let _ = evidence(root, "public-filters-write-rejected", &json!({"reason":error.to_string()}));
                    Reply::Failed(format!("保存未确认，编辑仍保留。请先重新读取并核对磁盘设置，不要重复保存。\n{error}"), true)
                }
            },
            Operation::Inspect => match self.inspect(peer) {
                Ok(prompt) => Reply::Inspect(prompt),
                Err(error) => Reply::Failed(recovery_failure(&error.to_string()), false),
            },
            Operation::Restore => match self.restore(peer, root) {
                Ok(message) => self.loaded(message),
                Err(error) => Reply::Failed(recovery_failure(&error.to_string()), false),
            },
        };
        self.publish_notice(weak);
        post(weak, move |ui| {
            ui.set_busy(false);
            if let Some(view) = action.view.upgrade() {
                match reply {
                    Reply::Loaded(payload, message) => view.invoke_catalog_loaded(payload.into(), message.into()),
                    Reply::Inspect(prompt) => view.invoke_confirm_recovery(prompt.into()),
                    Reply::Failed(message, recover) => view.invoke_catalog_failed(message.into(), recover),
                }
            }
        });
    }

    fn loaded(&self, message: String) -> Reply {
        let saved = self.saved.as_ref().expect("successful catalog operation returns a snapshot");
        Reply::Loaded(json!({"stamp": saved.stamp, "groups": saved.groups}).to_string(), message)
    }

    fn notice(&self) -> (i32, String) {
        let Some(saved) = &self.saved else {
            let detail = "公共位置过滤组无法读取，请在设置中核对后再查找。";
            let hint = match &self.load_error {
                Some(error) => format!("{detail} {error}"),
                None => detail.into(),
            };
            return (-1, hint);
        };

        let mut lines = Vec::new();
        for group in saved.groups.iter().filter(|group| group["enabled"] == true) {
            let count = |field: &str| group[field].as_array().map_or(0, Vec::len);
            let name = group["name"].as_str().unwrap_or_default();
            let mut line = format!("{name}：附加{}项，不查{}项，动态清单{}份",
                count("included"), count("excluded"), count("dynamicSources"));
            if group["mixedExpression"].is_string() { line.push_str("，动态混合启用"); }
            if group["segmented"]["enabled"] == true { line.push_str("，动态分段启用"); }
            if !group["folderFilter"].is_null() { line.push_str("，另有目录条件"); }
            lines.push(line);
        }
        if lines.is_empty() { return Default::default(); }

        let count = lines.len() as i32;
        lines.push("仅影响下一次查找。结果内再搜不追加磁盘位置。".into());
        (count, lines.join("\n"))
    }

    pub(super) fn publish_notice(&self, weak: &Weak<SearchWindow>) {
        let (count, hint) = self.notice();
        let definition = self.comparison_signature(true, false).to_string();
        post(weak, move |ui| {
            ui.set_public_filter_hint(hint.into());
            ui.set_public_filter_group_count(count);
            ui.set_public_filter_definition_key(definition.into());
        });
    }

    pub(super) fn has_dynamic(&self) -> bool {
        self.saved.as_ref().is_some_and(|snapshot| snapshot.groups.iter().any(|group|
            group["enabled"] == true && (group["dynamicSources"].as_array().is_some_and(|sources| !sources.is_empty())
                || group["segmented"]["enabled"] == true || group["mixedExpression"].is_string())))
    }

    pub(super) fn reload(&mut self, peer: &mut Peer) -> Result<()> {
        self.recovery.clear();
        match peer.call("publicLocationFiltersState", json!({})).and_then(snapshot) {
            Ok(saved) => {
                self.saved = Some(saved);
                self.load_error = None;
                Ok(())
            }
            Err(error) => {
                self.saved = None;
                let message = error.to_string();
                self.load_error = Some(match message.strip_prefix("Host publicLocationFiltersState: ") {
                    Some(detail) => serde_json::from_str::<String>(detail).unwrap_or_else(|_| detail.into()),
                    None => message,
                });
                Err(error)
            }
        }
    }

    fn write(&mut self, peer: &mut Peer, root: &Path, expected: Value, groups: Vec<Value>) -> Result<()> {
        let expected_ids: Vec<_> = groups.iter().map(|group| &group["id"]).collect();
        let response = peer.call("publicLocationFiltersSave", json!({"expectedStamp":expected,"groups":groups}))?;
        let saved = snapshot(response.clone())?;
        require(!saved.stamp.is_null() && saved.groups.iter().map(|group| &group["id"]).eq(expected_ids),
            "公共组保存后的标识无法确认，请重新读取")?;
        self.saved = Some(saved);
        let _ = evidence(root, "public-filters-saved", &response);
        Ok(())
    }

    fn inspect(&mut self, peer: &mut Peer) -> Result<String> {
        self.recovery.clear();
        let value = peer.call("publicLocationFiltersInspect", json!({}))?;
        let files = value["files"].as_array().filter(|files| !files.is_empty() && files.len() <= 32)
            .ok_or("未找到待恢复公共组文件")?;
        let mut bytes = 0u64;
        let mut names = Vec::new();
        for file in files {
            let name = field(file, "name")?;
            require(file["hash"].as_str().is_some_and(package_entry::hex), "公共组恢复摘要无效")?;
            let length = file["length"].as_u64().ok_or("公共组恢复文件长度无效")?;
            bytes = bytes.checked_add(length).ok_or("公共组恢复文件总长度无效")?;
            if names.len() < 8 { names.push(name); }
        }
        self.recovery = files.clone();
        Ok(format!("将完整保留当前设置及待确认文件的副本，然后把公共位置过滤组恢复为空。\n这会替换窗口内未保存编辑，并仅影响后续查找；旧任务和数据库不变。\n待保留 {} 个文件，共 {bytes} 字节。\n{}\n是否继续？",
            files.len(), names.join("\n")))
    }

    fn restore(&mut self, peer: &mut Peer, root: &Path) -> Result<String> {
        require(!self.recovery.is_empty(), "请先核对待保留的文件")?;
        let recovery = std::mem::take(&mut self.recovery);
        let value = peer.call("publicLocationFiltersRestore", json!({"files":recovery}))?;
        let saved = snapshot(value["snapshot"].clone())?;
        require(saved.groups.is_empty() && !saved.stamp.is_null(), "未确认空公共组")?;
        let backup = field(&value, "backupDirectory")?;
        self.saved = Some(saved);
        self.load_error = None;
        let _ = evidence(root, "public-filters-restored", &value);
        Ok(format!("已恢复为空组。原文件副本：{backup}"))
    }
}

fn recovery_failure(error: &str) -> String {
    format!("恢复未确认，请先重新读取并核对，不要重复恢复。\n{error}")
}

#[derive(Clone)]
struct Group { id: String, draft: Draft }

#[derive(Clone, Copy)]
enum Owner { Main, Settings }

#[derive(Default)]
struct Session {
    expected: Value,
    rows: Vec<Group>,
    original: Vec<Group>,
    owner: Option<Owner>,
}

impl Session {
    fn load(&mut self, value: &str) -> Result<()> {
        let snapshot = snapshot(serde_json::from_str(value)?)?;
        let rows = snapshot.groups.iter().map(|group| {
            Ok(Group { id: field(group, "id")?.into(), draft: Draft::read(group)? })
        }).collect::<Result<Vec<_>>>()?;
        self.expected = snapshot.stamp;
        self.original = rows.clone();
        self.rows = rows;
        Ok(())
    }

    fn pull(&mut self, view: &PublicLocationFiltersWindow) {
        if let Some(group) = self.rows.get_mut(view.get_selected() as usize) {
            group.draft.pull(view);
        }
    }

    fn dirty(&self) -> bool {
        self.rows.len() != self.original.len() || self.rows.iter().zip(&self.original).any(|(draft, saved)| {
            match (draft.draft.encode(&draft.id), saved.draft.encode(&saved.id)) {
                (Ok(draft), Ok(saved)) => draft != saved,
                _ => true,
            }
        })
    }

    fn next_name(&self) -> String {
        (1..).map(|index| if index == 1 { "新过滤组".into() } else { format!("新过滤组 {index}") })
            .find(|name| self.rows.iter().all(|row| !row.draft.name.trim().eq_ignore_ascii_case(name)))
            .expect("the catalog contains at most 32 groups")
    }

    fn encode(&self) -> Result<Vec<Value>> {
        let mut names = HashSet::new();
        self.rows.iter().map(|row| {
            let name = row.draft.name.trim();
            require(!name.is_empty() && name.encode_utf16().count() <= 80 && !name.chars().any(char::is_control)
                && names.insert(name.to_uppercase()), "过滤组名称需为1至80个字符，且不能重复。")?;
            row.draft.encode(&row.id)
        }).collect()
    }

    fn render(&self, view: &PublicLocationFiltersWindow, selected: i32) {
        view.set_rows(ModelRc::new(VecModel::from(self.rows.iter().map(|row| row.draft.row()).collect::<Vec<_>>())));
        self.select(view, selected);
    }

    fn select(&self, view: &PublicLocationFiltersWindow, selected: i32) {
        view.set_selected(selected);
        match self.rows.get(selected as usize) {
            Some(row) => row.draft.show(view),
            None => Draft::default().show(view),
        }
        view.invoke_reveal_row(selected);
    }
}

#[derive(Clone)]
struct Dialog {
    main: Weak<SearchWindow>,
    settings: Weak<SettingsWindow>,
    view: Weak<PublicLocationFiltersWindow>,
    tx: SyncSender<Command>,
    session: Rc<RefCell<Session>>,
}

impl Dialog {
    fn open(&self, owner: Owner) {
        let (Some(main), Some(settings), Some(view)) =
            (self.main.upgrade(), self.settings.upgrade(), self.view.upgrade()) else { return };
        let parent = match owner { Owner::Main => main.window(), Owner::Settings => settings.window() };
        if view.window().is_visible() || !super::desktop_shell::accepts_input(parent)
            || main.get_busy() || main.get_index_running() || !main.get_ready() { return; }
        *self.session.borrow_mut() = Session { owner: Some(owner), ..Session::default() };
        view.set_ui_font(main.get_ui_font());
        view.set_dark(main.get_dark());
        view.set_available(false);
        view.set_recovery_enabled(false);
        view.window().set_size(LogicalSize::new(804., 651.));
        self.session.borrow().render(&view, -1);
        let opened = match owner {
            Owner::Main => super::desktop_shell::show_owned_window(&main, view.window()),
            Owner::Settings => super::desktop_shell::show_window_owned_by(parent, parent, view.window()),
        };
        if let Err(error) = opened {
            main.set_status(format!("无法打开公共位置过滤组：{error}").into());
            return;
        }
        main.set_owned_dialog_open(true);
        view.invoke_reset_window();
        self.request(&view, Operation::Open, "正在读取…");
    }

    fn request(&self, view: &PublicLocationFiltersWindow, operation: Operation, status: &str) {
        let Some(main) = self.main.upgrade() else { return };
        if !main.get_ready() || main.get_busy() || main.get_index_running() {
            view.set_status("后台正忙，请稍后再试。".into());
            return;
        }
        view.set_working(true);
        view.set_status(status.into());
        super::submit(&main, &self.tx, Command::PublicFilters(Action { view: view.as_weak(), operation }));
        if !main.get_busy() {
            view.set_working(false);
            view.set_status("无法连接后台，编辑仍保留。".into());
        }
    }

    fn edit(&self, apply: impl FnOnce(&PublicLocationFiltersWindow, &mut Session)) {
        let Some(view) = self.view.upgrade() else { return };
        if view.get_available() && !view.get_working() {
            apply(&view, &mut self.session.borrow_mut());
        }
    }

    fn close(&self) {
        let (Some(main), Some(settings), Some(view)) =
            (self.main.upgrade(), self.settings.upgrade(), self.view.upgrade()) else { return };
        if !super::desktop_shell::accepts_input(view.window()) { return; }
        if view.get_working() {
            view.set_status("文件操作尚未结束，请稍候再关闭。".into());
            return;
        }
        let (owner, dirty) = {
            let mut session = self.session.borrow_mut();
            session.pull(&view);
            (session.owner, session.dirty())
        };
        if dirty && !self.confirm(&view, "过滤组还有未保存编辑。放弃本次编辑并关闭？", false) { return; }
        match owner {
            Some(Owner::Settings) => {
                super::desktop_shell::hide_child_window(settings.window(), view.window());
                settings.invoke_focus_public_filters();
            }
            Some(Owner::Main) => {
                super::desktop_shell::hide_owned_window(&main, view.window());
                main.set_owned_dialog_open(false);
                main.invoke_focus_public_filters();
                super::finish_deferred_session_notice(&main);
            }
            None => return,
        }
        *self.session.borrow_mut() = Session::default();
    }

    fn confirm(&self, view: &PublicLocationFiltersWindow, message: &str, warning: bool) -> bool {
        match super::desktop_shell::confirm_owned(view.window(), "公共位置过滤组", message, warning) {
            Ok(accepted) => accepted,
            Err(error) => {
                view.set_status(error.to_string().into());
                false
            }
        }
    }
}

pub(super) fn wire(main: &SearchWindow, settings: &SettingsWindow, view: &PublicLocationFiltersWindow, tx: &SyncSender<Command>) {
    let dialog = Dialog { main: main.as_weak(), settings: settings.as_weak(), view: view.as_weak(),
        tx: tx.clone(), session: Rc::new(RefCell::new(Session::default())) };
    let _ = view.window().has_winit_window();
    super::desktop_shell::track_window_icons(view.window());

    let state = dialog.clone();
    main.on_open_public_filters(move || state.open(Owner::Main));
    let state = dialog.clone();
    settings.on_open_public_filters(move || state.open(Owner::Settings));

    let state = dialog.clone();
    view.on_select_row(move |index| state.edit(|view, session| {
        if view.get_selected() != index && session.rows.get(index as usize).is_some() {
            session.pull(view);
            session.select(view, index);
        }
    }));
    let state = dialog.clone();
    view.on_change_name(move |index, name| state.edit(|view, session| {
        if let Some(row) = session.rows.get_mut(index as usize) {
            row.draft.name = name.into();
            view.get_rows().set_row_data(index as usize, row.draft.row());
        }
    }));
    let state = dialog.clone();
    view.on_change_enabled(move |index, enabled| state.edit(|view, session| {
        if let Some(row) = session.rows.get_mut(index as usize) {
            row.draft.enabled = enabled;
            view.get_rows().set_row_data(index as usize, row.draft.row());
        }
    }));
    let state = dialog.clone();
    view.on_add_row(move || state.edit(|view, session| {
        if session.rows.len() >= MAX_GROUPS { return; }
        session.pull(view);
        match new_guid() {
            Ok(id) => {
                let name = session.next_name();
                session.rows.push(Group { id, draft: Draft { name, ..Draft::default() } });
                session.render(view, session.rows.len() as i32 - 1);
            }
            Err(error) => view.set_status(error.to_string().into()),
        }
    }));
    let state = dialog.clone();
    view.on_remove_row(move || state.edit(|view, session| {
        let index = view.get_selected() as usize;
        if index < session.rows.len() {
            session.rows.remove(index);
            session.render(view, (index as i32).min(session.rows.len() as i32 - 1));
        }
    }));
    let state = dialog.clone();
    view.on_remove_segment(move || state.edit(|view, session| {
        view.set_anchor("".into());
        view.set_segments(ModelRc::default());
        view.set_segment_enabled(false);
        session.pull(view);
        session.render(view, view.get_selected());
    }));
    let state = dialog.clone();
    view.on_nested_conditions_changed(move || state.edit(|view, session| {
        session.pull(view);
        session.render(view, view.get_selected());
    }));

    let state = dialog.clone();
    view.on_save(move || state.edit(|view, session| {
        session.pull(view);
        if !session.dirty() {
            view.set_status("没有需要保存的修改。".into());
            return;
        }
        match session.encode() {
            Ok(groups) => state.request(view, Operation::Save { expected: session.expected.clone(), groups }, "正在保存…"),
            Err(error) => view.set_status(error.to_string().into()),
        }
    }));
    let state = dialog.clone();
    view.on_reload(move || {
        let Some(view) = state.view.upgrade() else { return };
        if view.get_working() || !super::desktop_shell::accepts_input(view.window()) { return; }
        let dirty = {
            let mut session = state.session.borrow_mut();
            session.pull(&view);
            session.dirty()
        };
        if !dirty || state.confirm(&view, "重新读取将替换窗口内尚未保存的编辑，磁盘文件不变。是否继续？", false) {
            state.request(&view, Operation::Reload, "正在读取…");
        }
    });
    let state = dialog.clone();
    view.on_recover(move || {
        if let Some(view) = state.view.upgrade().filter(|view| view.get_recovery_enabled() && !view.get_working()) {
            state.request(&view, Operation::Inspect, "正在核对待恢复文件…");
        }
    });
    let state = dialog.clone();
    view.on_confirm_recovery(move |prompt| {
        let Some(view) = state.view.upgrade() else { return };
        view.set_working(false);
        if state.confirm(&view, prompt.as_str(), true) {
            state.request(&view, Operation::Restore, "正在保留副本并恢复空组…");
        } else {
            view.set_status("已取消恢复，原设置和编辑不变。".into());
        }
    });
    let state = dialog.clone();
    view.on_catalog_loaded(move |payload, message| {
        let Some(view) = state.view.upgrade() else { return };
        view.set_working(false);
        let mut session = state.session.borrow_mut();
        match session.load(payload.as_str()) {
            Ok(()) => {
                session.render(&view, if session.rows.is_empty() { -1 } else { 0 });
                view.set_available(true);
                view.set_recovery_enabled(false);
                view.set_status(message);
            }
            Err(error) => view.invoke_catalog_failed(error.to_string().into(), true),
        }
    });
    let state = dialog.clone();
    view.on_catalog_failed(move |message, recover| {
        if let Some(view) = state.view.upgrade() {
            view.set_working(false);
            view.set_available(false);
            view.set_recovery_enabled(recover);
            view.set_status(message);
        }
    });
    let state = dialog.clone();
    view.on_dismiss(move || state.close());
    view.window().on_close_requested(move || {
        dialog.close();
        CloseRequestResponse::KeepWindowShown
    });
}

#[cfg(test)]
#[test]
fn comparison_tracks_enabled_conditions_without_names_or_catalog_stamps() {
    let group = json!({"id":"one","name":"旧名","enabled":true,"included":["C:\\a"],"excluded":["C:\\x"],
        "dynamicSources":["C:\\list.txt","C:\\list.txt"],"mixedExpression":null,"folderFilter":null,"segmented":null});
    let mut catalog = Catalog { saved: Some(Snapshot { stamp: json!("first"), groups: vec![group] }), ..Default::default() };
    let original = catalog.comparison_signature(true, false);
    catalog.saved.as_mut().unwrap().stamp = json!("second");
    catalog.saved.as_mut().unwrap().groups[0]["name"] = json!("新名");
    assert_eq!(catalog.comparison_signature(true, false), original);
    assert_eq!(original["dynamicSources"], json!(["C:\\list.txt"]));
    assert_eq!(catalog.comparison_signature(true, true)["included"], json!([]));
    catalog.saved.as_mut().unwrap().groups[0]["excluded"] = json!(["C:\\other"]);
    assert_ne!(catalog.comparison_signature(true, false), original);
}

#[cfg(test)]
#[test]
fn catalog_editor_preserves_shared_modes_and_disabled_definitions(){
    let group=json!({"id":"f0","name":"A","enabled":false,"included":["C:\\owned"],"excluded":[],
        "dynamicSources":["C:\\owned\\list.txt"],"mixedExpression":null,"folderFilter":{"included":["inside"],"excluded":[],"matchCase":false},
        "segmented":{"enabled":false,"anchor":"C:\\owned","segments":[{"text":"a.*","mode":"RegularExpression","matchCase":true}]}});
    let edited=Draft::read(&group).unwrap().encode("f0").unwrap();
    assert_eq!(edited["folderFilter"]["mode"],"PlainText");
    assert_eq!(edited["segmented"],group["segmented"]);
    assert_eq!(edited["enabled"],false);
    assert_eq!(edited["dynamicSources"],group["dynamicSources"]);
}
