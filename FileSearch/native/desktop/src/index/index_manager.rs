use super::{desktop_shell, folder_picker, index_workspace::Action, post, require, search_scope, submit,
    AdvancedConditionsWindow, Command, IndexManagerWindow, InputIndex, Peer, Policy, Result, SearchWindow, SettingsWindow, State};
use serde_json::json;
use slint::{winit_030::WinitWindowAccessor, ComponentHandle, Model, ModelRc, SharedString, VecModel};
use std::{cell::RefCell, collections::BTreeSet, path::{Path, PathBuf}, rc::Rc, sync::mpsc::SyncSender};

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct LoadedScope {
    roots: Vec<String>, excluded_roots: Vec<String>, extensions: Vec<String>,
    include_subfolders: bool, include_file_names: bool, index_contents: bool,
    search_archives: bool, search_mail_attachments: bool,
    text_encoding: String, text_line_endings: String, read_unknown_as_text: bool,
    #[serde(default)]
    expand_compound_tar: bool,
}

pub(super) fn load(dialog: slint::Weak<IndexManagerWindow>, key: String, generation: String,
    value: serde_json::Value, weak: &slint::Weak<SearchWindow>) {
    post(weak, move |ui| {
        let Some(dialog) = dialog.upgrade() else { return; };
        if !dialog.window().is_visible() || dialog.get_selected_id().as_str() != key
            || dialog.get_generation().as_str() != generation { return; }
        let (Some(name), Ok(scope)) = (value["name"].as_str(), serde_json::from_value::<LoadedScope>(value["scope"].clone())) else {
            ui.set_index_status("索引范围不完整，请重新核对目录。".into());
            return;
        };
        dialog.set_name(name.into());
        dialog.set_roots(scope.roots.join("\n").into());
        dialog.set_excluded(scope.excluded_roots.join("\n").into());
        dialog.set_extensions(scope.extensions.join(" ").into());
        dialog.set_subfolders(scope.include_subfolders);
        dialog.set_file_names(scope.include_file_names);
        dialog.set_bodies(scope.index_contents);
        dialog.set_archives(scope.search_archives);
        dialog.set_mail(scope.search_mail_attachments);
        dialog.set_original_scope(value["scope"].to_string().into());
        dialog.set_editing_id(key.into());
        dialog.set_editing_generation(generation.into());
        ui.set_index_status("已载入所选索引范围。".into());
    });
}

pub(super) struct Draft {
    original: Option<LoadedScope>, target: Option<(String, String, bool)>,
    name: String, roots: String, excluded: String, extensions: String,
    subfolders: bool, file_names: bool, bodies: bool, archives: bool, mail: bool, select_on_complete: bool,
}

fn definition(draft: &Draft, scope: search_scope::Confirmed, name: &str) -> Result<serde_json::Value> {
    require(draft.extensions.len() <= 65_536, "索引扩展名列表过长。")?;
    let extensions: Vec<_> = draft.extensions.split([' ', '\t', '\r', '\n', ',', ';'])
        .map(str::trim).filter(|value| !value.is_empty()).collect();
    let mut seen = BTreeSet::new();
    require(extensions.len() <= 128 && extensions.iter().all(|value| {
        value.starts_with('.') && value.len() > 1 && value.encode_utf16().count() <= 64
            && !value[1..].contains('.') && !value.contains(['\\', '/', ':', '*', '?', '"', '<', '>', '|'])
            && !value.chars().any(char::is_control) && seen.insert(value.to_lowercase())
    }), "请按 .txt .log 的格式填写互不重复的扩展名。")?;
    let path_characters: usize = scope.roots.iter().chain(&scope.excluded)
        .map(|path| path.to_string_lossy().encode_utf16().count()).sum();
    require(path_characters <= 65_536, "索引位置及排除位置过长。")?;

    // The Host requires the expanded-tar field only in formats 2 and 4.
    let expand = draft.archives && (draft.target.is_none() || draft.original.as_ref().is_some_and(|s| s.expand_compound_tar));
    let format = 1 + 2 * u8::from(scope.roots.len() > 64) + u8::from(expand);
    let mut scope = json!({"roots":scope.roots,"excludedRoots":scope.excluded,"extensions":extensions,
        "includeSubfolders":draft.subfolders,"includeFileNames":draft.file_names,"indexContents":draft.bodies,
        "searchArchives":draft.archives,"searchMailAttachments":draft.mail,
        "textEncoding":"Automatic","textLineEndings":"All","readUnknownAsText":false});
    if let Some(old) = &draft.original {
        scope["textEncoding"] = json!(old.text_encoding);
        scope["textLineEndings"] = json!(old.text_line_endings);
        scope["readUnknownAsText"] = old.read_unknown_as_text.into();
    }
    if expand { scope["expandCompoundTar"] = true.into(); }
    Ok(json!({"format":format,"name":name,"scope":scope}))
}

pub(super) fn create(draft: Draft, state: &mut State, peer: &mut Peer, root: &Path, policy: &Policy,
    weak: &slint::Weak<SearchWindow>,
) -> Result<()> {
    if state.active.is_some() || state.index.running() { return Ok(()); }
    let definition = (|| -> Result<_> {
        let name = draft.name.trim();
        require(!name.is_empty() && name.encode_utf16().count() <= 128 && !name.chars().any(char::is_control), "请填写有效的索引名称。")?;
        require(draft.file_names || draft.bodies, "请至少收录文件名或正文。")?;
        let roots = draft.roots.lines().map(str::trim).filter(|line| !line.is_empty()).collect::<Vec<_>>().join("\n");
        let scope = search_scope::Scope::from_input_for(root, &roots, draft.subfolders, policy)?;
        let mut scope = scope.confirmed(root, policy)?;
        scope.add_exclusions(search_scope::read_exclusions(peer, root, policy, &draft.excluded)?)?;
        definition(&draft, scope, name)
    })();
    let definition = match definition {
        Ok(value) => value,
        Err(error) => {
            let message = format!("未构建索引：{error}");
            post(weak, move |ui| ui.set_index_status(message.into()));
            return Ok(());
        }
    };
    let action = if let Some((key, generation, rebuild)) = draft.target {
        let mut definition = definition;
        definition["id"] = key.into();
        Action::Replace(definition, generation, rebuild, draft.select_on_complete)
    } else { Action::CreateDefinition(definition, draft.select_on_complete) };
    state.index.execute(action, peer, root, weak, None, &state.conditions, None)
}

fn append_roots(existing: &str, paths: &[PathBuf]) -> Result<String> {
    let mut seen = BTreeSet::new();
    let mut roots = Vec::new();
    for path in existing.lines().map(str::trim).filter(|s| !s.is_empty()) {
        if seen.insert(path) { roots.push(path); }
    }
    for path in paths {
        let text = path.to_str().ok_or("目录编码无效。")?;
        if seen.insert(text) { roots.push(text); }
    }
    let text = roots.join("\n");
    require(roots.len() <= 256 && text.encode_utf16().count() <= 65536, "索引位置过多或过长，请先移除部分位置。")?;
    Ok(text)
}

#[derive(Default)]
struct Selected {
    ids: BTreeSet<SharedString>,
    anchor: Option<SharedString>,
}

impl Selected {
    fn render(&self, dialog: &IndexManagerWindow) {
        let rows = dialog.get_catalog();
        dialog.set_selected_rows(ModelRc::new(VecModel::from(rows.iter().map(|row| self.ids.contains(&row.id)).collect::<Vec<_>>())));
        let single = rows.iter().find(|row| self.ids.len() == 1 && self.ids.contains(&row.id));
        dialog.set_single_detail(single.as_ref().map(|row| row.detail.clone()).unwrap_or_default());
        dialog.set_selected_id(single.as_ref().map(|row| row.id.clone()).unwrap_or_default());
        dialog.set_generation(single.map(|row| row.generation).unwrap_or_default());
        dialog.set_selected_count(self.ids.len() as i32);
        dialog.set_can_select(!self.ids.is_empty() && rows.iter().filter(|row| self.ids.contains(&row.id))
            .all(|row| !row.sources.is_empty()));
    }
}

#[derive(Clone)]
struct Manager {
    main: slint::Weak<SearchWindow>, advanced: slint::Weak<AdvancedConditionsWindow>,
    settings: slint::Weak<SettingsWindow>,
    dialog: slint::Weak<IndexManagerWindow>, tx: SyncSender<Command>, selected: Rc<RefCell<Selected>>,
}

impl Manager {
    fn show(&self, nested: bool) {
        let (Some(ui), Some(advanced), Some(settings), Some(dialog)) =
            (self.main.upgrade(), self.advanced.upgrade(), self.settings.upgrade(), self.dialog.upgrade()) else { return; };
        let from_settings = settings.window().is_visible();
        let from_advanced = advanced.window().is_visible();
        if !ui.get_ready() || ui.get_busy() || ui.get_exit_pending() || ui.get_exit_preparing()
            || ui.get_owned_dialog_open() != nested || (from_settings || from_advanced) != nested || dialog.window().is_visible() { return; }
        let (owner, view) = if from_settings { (settings.window(), ui.global::<InputIndex>()) }
            else if from_advanced { (advanced.window(), advanced.global::<InputIndex>()) }
            else { (ui.window(), ui.global::<InputIndex>()) };
        view.set_picker_dismiss(view.get_picker_dismiss().wrapping_add(1));
        dialog.set_dark(ui.get_dark());
        dialog.set_ui_font(ui.get_ui_font());
        dialog.invoke_reset_draft();
        dialog.set_renewal_name("索引整理副本".into());
        *self.selected.borrow_mut() = Selected::default();
        self.sync(&ui, &dialog);
        ui.set_owned_dialog_open(true);
        if let Err(error) = desktop_shell::show_window_owned_by(owner, owner, dialog.window()) {
            ui.set_owned_dialog_open(nested);
            if from_settings { settings.set_appearance_status(format!("无法打开本机正文索引：{error}").into()); }
            ui.set_status(format!("无法打开本机正文索引：{error}").into());
            return;
        }
        if !ui.get_index_running() && !ui.get_scanning() { submit(&ui, &self.tx, Command::Index(Action::Open, None)); }
    }

    fn hide(&self) {
        let (Some(ui), Some(advanced), Some(settings), Some(dialog)) =
            (self.main.upgrade(), self.advanced.upgrade(), self.settings.upgrade(), self.dialog.upgrade()) else { return; };
        if !dialog.window().is_visible() { return; }
        let from_settings = settings.window().is_visible();
        let from_advanced = advanced.window().is_visible();
        let (owner, view) = if from_settings { (settings.window(), ui.global::<InputIndex>()) }
            else if from_advanced { (advanced.window(), advanced.global::<InputIndex>()) }
            else { (ui.window(), ui.global::<InputIndex>()) };
        desktop_shell::hide_child_window(owner, dialog.window());
        ui.set_owned_dialog_open(from_settings || from_advanced);
        if from_settings { settings.invoke_focus_index(); }
        else { view.set_focus_manage(view.get_focus_manage().wrapping_add(1)); }
        super::finish_deferred_session_notice(&ui);
    }

    fn sync(&self, ui: &SearchWindow, dialog: &IndexManagerWindow) {
        let rows = ui.get_index_manager_rows();
        let mut selected = self.selected.borrow_mut();
        selected.ids.retain(|id| rows.iter().any(|row| row.id == *id));
        if !dialog.get_catalog().iter().eq(rows.iter()) { dialog.set_catalog(rows); }
        selected.render(dialog);
        let available = ui.get_index_manager_available() && !ui.get_busy() && !ui.get_scanning();
        dialog.set_can_reconcile(available);
        dialog.set_needs_reconcile(ui.get_index_needs_reconcile());
        let available = available && !ui.get_index_needs_reconcile();
        dialog.set_available(available);
        dialog.set_can_cancel(ui.get_index_can_cancel() && !ui.get_busy());
        dialog.set_can_observe(ui.get_ready() && !ui.get_busy() && !ui.get_index_running() && !ui.get_scanning());
        dialog.set_can_disable(available && ui.global::<InputIndex>().get_can_disable());
        dialog.set_state(ui.get_index_manager_state());
        dialog.set_status(format!("{}{}", ui.get_index_status(), ui.get_index_manager_operation()).into());
    }
}

pub(super) fn wire(ui: &SearchWindow, advanced: &AdvancedConditionsWindow, settings: &SettingsWindow, dialog: &IndexManagerWindow,
    tx: &SyncSender<Command>, initial: PathBuf,
) {
    super::index_workspace::snapshot::wire(ui, dialog, tx, initial.clone());
    let _ = dialog.window().has_winit_window();
    desktop_shell::track_window_icons(dialog.window());
    let manager = Manager { main: ui.as_weak(), advanced: advanced.as_weak(), settings: settings.as_weak(), dialog: dialog.as_weak(), tx: tx.clone(),
        selected: Rc::new(RefCell::new(Selected::default())) };
    let link = manager.clone();
    settings.on_open_index(move || link.show(true));
    let link = manager.clone();
    ui.global::<InputIndex>().on_manage(move || link.show(false));
    let link = manager.clone();
    advanced.global::<InputIndex>().on_manage(move || link.show(true));
    let link = manager.clone();
    ui.on_sync_index_manager(move || {
        if let (Some(ui), Some(dialog)) = (link.main.upgrade(), link.dialog.upgrade()) { link.sync(&ui, &dialog); }
    });

    macro_rules! action {
        ($callback:ident, $action:expr) => {{
            let link = manager.clone();
            dialog.$callback(move || {
                if let Some(ui) = link.main.upgrade() { submit(&ui, &link.tx, Command::Index($action, None)); }
            });
        }};
    }
    action!(on_refresh, Action::Refresh);
    action!(on_observe, Action::Open);
    action!(on_disable, Action::Disable);
    action!(on_cancel, Action::Cancel);

    let link = manager.clone();
    dialog.on_select_row(move |index, additive| {
        let Some(dialog) = link.dialog.upgrade() else { return; };
        let Some(row) = usize::try_from(index).ok().and_then(|index| dialog.get_catalog().row_data(index)) else { return; };
        let mut selected = link.selected.borrow_mut();
        selected.anchor = Some(row.id.clone());
        if !additive { selected.ids.clear(); }
        if !additive || !selected.ids.remove(&row.id) { selected.ids.insert(row.id); }
        selected.render(&dialog);
    });
    let link = manager.clone();
    dialog.on_select_range(move |index| {
        let Some(dialog) = link.dialog.upgrade() else { return; };
        let rows = dialog.get_catalog();
        let Ok(index) = usize::try_from(index) else { return; };
        if index >= rows.row_count() { return; }
        let mut selected = link.selected.borrow_mut();
        let start = rows.iter().position(|row| selected.anchor.as_ref() == Some(&row.id)).unwrap_or(index);
        selected.ids = rows.iter().skip(start.min(index)).take(start.abs_diff(index) + 1).map(|row| row.id).collect();
        selected.render(&dialog);
    });
    let link = manager.clone();
    dialog.on_select(move |combined| {
        let Some(ui) = link.main.upgrade() else { return; };
        let ids = link.selected.borrow().ids.iter().map(|id| id.as_str().to_owned()).collect::<Vec<_>>();
        if (combined || ids.len() == 1) && (1..=8).contains(&ids.len()) {
            submit(&ui, &link.tx, Command::Index(Action::SelectMany(ids), None));
        } else if let Some(dialog) = link.dialog.upgrade() { dialog.set_status("请选择一至八个索引。".into()); }
    });

    let link = manager.clone();
    dialog.on_choose_folders(move || {
        let Some(dialog) = link.dialog.upgrade() else { return; };
        let roots = dialog.get_roots();
        match folder_picker::pick_named_folders(dialog.window(), &initial, "选择索引包含位置", "确定").and_then(|picked| {
            picked.map(|paths| append_roots(roots.as_str(), &paths)).transpose()
        }) {
            Ok(Some(roots)) => dialog.set_roots(roots.into()),
            Ok(None) => (),
            Err(error) => dialog.set_status(format!("无法添加索引位置：{error}").into()),
        }
    });
    let link = manager.clone();
    dialog.on_reconcile(move || {
        let (Some(ui), Some(dialog)) = (link.main.upgrade(), link.dialog.upgrade()) else { return; };
        if dialog.get_can_reconcile() && (dialog.get_needs_reconcile() || !dialog.get_selected_id().is_empty()) {
            submit(&ui, &link.tx, Command::Index(Action::Reconcile(dialog.get_selected_id().into()), None));
        }
    });
    let link = manager.clone();
    dialog.on_renew(move || {
        let (Some(ui), Some(dialog)) = (link.main.upgrade(), link.dialog.upgrade()) else { return; };
        if !dialog.get_available() || dialog.get_generation().is_empty() || dialog.get_catalog().row_count() >= 32 { return; }
        let source = dialog.get_selected_id();
        let generation = dialog.get_generation();
        let name = dialog.get_renewal_name();
        if name.trim().is_empty() || name.encode_utf16().count() > 128 || name.chars().any(char::is_control) {
            dialog.set_status("请填写有效的整理副本名称（最多 128 个字符）。".into());
            return;
        }
        match desktop_shell::confirm_owned_yes_no(dialog.window(), "整理为新索引",
            "将所选已确认代次复制为一个仅含当前内容的新索引。\n原索引、旧提交和未确认文件全部保留，原选择不改变，也不会重新读取来源。\n此操作需要额外磁盘空间及一个索引目录名额（总上限 32），不会释放原目录空间。\n是否创建整理副本？") {
            Ok(true) => submit(&ui, &link.tx, Command::Index(Action::Renew(source.into(), generation.into(), name.into()), None)),
            Ok(false) => (),
            Err(error) => dialog.set_status(format!("无法确认整理操作：{error}").into()),
        }
    });
    let link = manager.clone();
    dialog.on_edit_scope(move || {
        let (Some(ui), Some(dialog)) = (link.main.upgrade(), link.dialog.upgrade()) else { return; };
        if dialog.get_available() && !dialog.get_generation().is_empty() {
            submit(&ui, &link.tx, Command::Index(Action::Edit(dialog.get_selected_id().into(),
                dialog.get_generation().into(), dialog.as_weak()), None));
        }
    });
    let link = manager.clone();
    dialog.on_build(move |kind| {
        let (Some(ui), Some(dialog)) = (link.main.upgrade(), link.dialog.upgrade()) else { return; };
        if !dialog.get_available() { return; }
        let original = if dialog.get_original_scope().is_empty() { None } else {
            let Ok(scope) = serde_json::from_str(dialog.get_original_scope().as_str()) else {
                dialog.set_status("请重新载入索引范围。".into());
                return;
            };
            Some(scope)
        };
        let target = if kind == 0 { None } else {
            if original.is_none() || dialog.get_generation().is_empty() || dialog.get_generation() != dialog.get_editing_generation()
                || dialog.get_selected_id() != dialog.get_editing_id() {
                dialog.set_status("请先载入所选索引的范围并核对当前代次。".into());
                return;
            }
            Some((dialog.get_editing_id().into(), dialog.get_editing_generation().into(), kind == 2))
        };
        let draft = Draft { original, target, name: dialog.get_name().into(), roots: dialog.get_roots().into(), excluded: dialog.get_excluded().into(),
            extensions: dialog.get_extensions().into(), subfolders: dialog.get_subfolders(), file_names: dialog.get_file_names(),
            bodies: dialog.get_bodies(), archives: dialog.get_archives(), mail: dialog.get_mail(), select_on_complete: dialog.get_select_on_complete() };
        submit(&ui, &link.tx, Command::BuildIndex(draft));
    });
    let link = manager.clone();
    dialog.on_close_window(move || link.hide());
    dialog.window().on_close_requested(move || {
        manager.hide();
        slint::CloseRequestResponse::KeepWindowShown
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::Value;

    #[test]
    fn index_folder_selection_appends_in_order_with_ordinal_identity() {
        assert_eq!(append_roots("C:\\A\nC:\\A", &[r"C:\A".into(), r"C:\a".into(), r"C:\中文".into()]).unwrap(),
            "C:\\A\nC:\\a\nC:\\中文");
    }

    #[test]
    fn index_definition_matches_all_frozen_scope_formats() {
        let mut draft = Draft { original: None, target: None,
            name: "本机文字".into(), roots: String::new(), excluded: String::new(), extensions: ".txt .log .csv".into(),
            subfolders: true, file_names: true, bodies: true, archives: false, mail: false, select_on_complete: true,
        };
        for (roots, archives, format) in [(64, false, 1), (64, true, 2), (65, false, 3), (65, true, 4)] {
            draft.archives = archives;
            let scope = search_scope::Confirmed {
                roots: (0..roots).map(|index| PathBuf::from(format!(r"C:\test\{index}"))).collect(),
                recursive: true, excluded: Vec::new(),
            };
            let value = definition(&draft, scope, &draft.name).unwrap();
            assert_eq!(value["format"], format);
            assert_eq!(value["scope"]["extensions"], json!([".txt", ".log", ".csv"]));
            assert_eq!(value["scope"]["textEncoding"], "Automatic");
            assert_eq!(value["scope"]["textLineEndings"], "All");
            assert_eq!(value["scope"]["readUnknownAsText"], false);
            assert_eq!(value["scope"].get("expandCompoundTar"), archives.then_some(&Value::Bool(true)));
            assert_eq!(value["scope"].as_object().unwrap().len(), 11 + usize::from(archives));
            let mut old = value["scope"].clone();
            old["textEncoding"] = json!("Utf8");
            old["textLineEndings"] = json!("CrLf");
            old["readUnknownAsText"] = true.into();
            old.as_object_mut().unwrap().remove("expandCompoundTar");
            draft.original = Some(serde_json::from_value(old.clone()).unwrap());
            draft.target = Some(("id".into(), "generation".into(), false));
            let edited = definition(&draft, search_scope::Confirmed {
                roots: (0..roots).map(|index| PathBuf::from(format!(r"C:\test\{index}"))).collect(),
                recursive: true, excluded: Vec::new(),
            }, &draft.name).unwrap();
            assert_eq!(edited["scope"], old);
            assert_eq!(edited["format"], if roots > 64 { 3 } else { 1 });
            draft.original = None;
            draft.target = None;
        }
    }
}
