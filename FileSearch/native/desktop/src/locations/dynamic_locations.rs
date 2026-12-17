use super::{desktop_shell, folder_picker, history_tasks, mixed_locations, post, public_filters, require,
    search_scope::{self, Scope}, segmented_locations, status, submit, Command, DynamicLocationPreviewWindow,
    Peer, Policy, Result, SearchWindow};
use serde_json::{json, Value};
use slint::{winit_030::WinitWindowAccessor, ComponentHandle, ModelRc, VecModel};
use std::{path::{Path, PathBuf}, sync::{mpsc, Arc, atomic::{AtomicBool, Ordering}}};

pub(super) const MODES: [&str; 3] = ["PlainText", "RegularExpression", "Boolean"];

pub(super) enum Action {
    Add(PathBuf), Remove(String), Toggle, Mode(i32),
}

#[derive(Default, serde::Serialize, serde::Deserialize)]
pub(super) struct Draft {
    sources: Vec<String>,
    enabled: bool,
    mode: usize,
    segmented: Option<segmented_locations::Definition>,
    pub(super) mixed: Option<mixed_locations::Definition>,
}

impl Draft {
    pub(super) fn enabled(&self) -> bool {
        self.enabled || self.segmented.as_ref().is_some_and(|definition| definition.enabled)
            || self.mixed.as_ref().is_some_and(|definition| definition.enabled)
    }

    pub(super) fn mode(&self) -> usize { self.mode }

    pub(super) fn segmented(&self) -> Option<&segmented_locations::Definition> { self.segmented.as_ref() }

    pub(super) fn set_segmented(&mut self, definition: Option<segmented_locations::Definition>) { self.segmented = definition; }

    pub(super) fn toggle_segmented(&mut self) {
        if let Some(definition) = &mut self.segmented { definition.enabled = !definition.enabled; }
    }

    pub(super) fn apply(&mut self, action: Action, root: &Path, policy: &Policy) -> Result<Option<&'static str>> {
        match action {
            Action::Add(path) => {
                let text = path.to_str().ok_or("清单文件路径编码无效")?;
                let confirmed = Scope::from_input_for(root, text, false, policy)?.confirmed(root, policy)?;
                require(confirmed.roots.len() == 1 && confirmed.roots[0] == path && path.is_file(), "请选择单个本机清单文件")?;
                if !self.sources.iter().any(|known| known == text) {
                    require(self.sources.len() < 32, "最多可引用32份位置清单")?;
                    self.sources.push(text.to_owned());
                }
                self.enabled = true;
                return Ok(Some("已添加动态清单引用；每次开始时重新读取，已存在任务范围不会改变。"));
            }
            Action::Remove(path) => {
                self.sources.retain(|source| source != &path);
                self.enabled &= !self.sources.is_empty();
            }
            Action::Toggle if !self.sources.is_empty() => self.enabled = !self.enabled,
            Action::Toggle => (),
            Action::Mode(mode) => {
                require((0..MODES.len() as i32).contains(&mode), "动态清单目录匹配模式无效")?;
                self.mode = mode as usize;
            }
        }
        Ok(None)
    }

    pub(super) fn definition(&self) -> Value {
        let mut definition = json!({"enabled": self.enabled, "sources": self.sources});
        if self.mode != 0 { definition["folderMode"] = MODES[self.mode].into(); }
        if let Some(segmented) = &self.segmented { definition["segmented"] = json!(segmented); }
        if let Some(mixed) = &self.mixed { definition["mixed"] = json!(mixed); }
        definition
    }

    pub(super) fn captured(&self, text: &str, excluded: &str) -> Result<Option<history_tasks::LiveLocations>> {
        // The v5 desktop envelope carries the editable spelling even for static roots.
        // The shared codec decides whether these can be used as concrete paths.
        Ok(Some(history_tasks::LiveLocations::new(self.definition(), search_scope::location_spelling(text, excluded)?)))
    }

    pub(super) fn render(&self, weak: &slint::Weak<SearchWindow>, public: bool) {
        let definition_key = self.definition().to_string();
        let enabled = self.enabled;
        let has_definition = self.segmented.is_some();
        let segmented_enabled = self.segmented.as_ref().is_some_and(|definition| definition.enabled);
        let mixed_defined = self.mixed.is_some();
        let mixed_enabled = self.mixed.as_ref().is_some_and(|definition| definition.enabled);
        let mode = self.mode as i32;
        let sources = self.sources.iter().map(|source| source.as_str().into()).collect::<Vec<_>>();
        post(weak, move |ui| {
            ui.set_dynamic_definition_key(definition_key.into());
            ui.set_dynamic_reference_enabled(enabled);
            ui.set_segmented_defined(has_definition);
            ui.set_segmented_enabled(segmented_enabled);
            ui.set_mixed_defined(mixed_defined);
            ui.set_mixed_enabled(mixed_enabled);
            ui.set_dynamic_folder_mode(mode);
            ui.set_dynamic_sources(ModelRc::new(VecModel::from(sources)));
            ui.set_public_dynamic_locations(public);
            ui.invoke_refresh_input_index();
        });
    }

    pub(super) fn prepare(&self, peer: &mut Peer, request: Value, root: &Path, policy: &Policy,
        cancel: &AtomicBool, weak: &slint::Weak<SearchWindow>, reading: bool, include_public: bool,
    ) -> Result<Value> {
        let definition = self.definition();
        if !reading {
            return public_filters::prepare_locations(request, &definition, root, policy, |op, payload| peer.call(op, payload));
        }
        cancel.store(false, Ordering::Release);
        post(weak, |ui| ui.set_dynamic_reading(true));
        let result = if include_public {
            public_filters::prepare_locations(request, &definition, root, policy, |op, payload| peer.call_location(op, payload, cancel))
        } else {
            history_tasks::normalize(&mut |op, payload| peer.call(op, payload), &request)
                .and_then(|request| history_tasks::LiveLocations::new(definition, Value::Null)
                    .resolve(|op, payload| peer.call_location(op, payload, cancel), request, root, policy))
        };
        post(weak, |ui| ui.set_dynamic_reading(false));
        require(!cancel.load(Ordering::Acquire), "已取消准备查找位置。")?;
        result
    }
}

pub(super) fn preview_text(resolved: &Value, protected: &[PathBuf]) -> Result<String> {
    let roots: Vec<String> = serde_json::from_value(resolved["roots"].clone())?;
    let excluded: Vec<String> = serde_json::from_value(resolved["excludedRoots"].clone())?;
    let excluded = excluded.iter().filter(|path| !protected.iter().any(|protected| protected == Path::new(path)))
        .map(String::as_str).collect::<Vec<_>>();
    let filter = &resolved["folderFilter"];
    let description = if filter.is_null() { "无所在目录条件".into() } else { describe_folder_filter(filter)? };
    Ok(format!("本次预览；正式开始时会重新读取。\n\n扫描位置\n{}\n\n排除位置\n{}\n\n{description}",
        roots.join("\n"), excluded.join("\n")))
}

pub(super) fn describe_folder_filter(filter: &Value) -> Result<String> {
        if filter.is_null() { return Ok(String::new()); }
        let groups = std::iter::once(filter).chain(filter["required"].as_array().into_iter().flatten());
        let mut lines = vec![format!("所在目录条件（{}组同时满足）", groups.clone().count())];
        for (index, group) in groups.enumerate() {
            let mode = match group["mode"].as_str().unwrap_or_default() {
                "" | "PlainText" => "普通文字", "RegularExpression" => "有界正则", "Boolean" => "布尔子集",
                _ => return Err("无法确认预览的目录表达式模式".into()),
            };
            let case = if group["matchCase"] == true { "区分大小写" } else { "不区分大小写" };
            lines.push(format!("  第{}组：{mode}，{case}", index + 1));
            for (key, label) in [("included", "包含任一"), ("excluded", "不含任何")] {
                let parts = group[key].as_array().into_iter().flatten().filter_map(Value::as_str)
                    .map(|part| format!("“{part}”")).collect::<Vec<_>>();
                if !parts.is_empty() { lines.push(format!("  {label}：{}", parts.join("、"))); }
            }
        }
        Ok(lines.join("\n"))
}

pub(super) fn wire(ui: &SearchWindow, preview: &DynamicLocationPreviewWindow, sender: &mpsc::SyncSender<Command>,
    initial: PathBuf, cancel: Arc<AtomicBool>,
) {
    let _ = preview.window().has_winit_window();
    desktop_shell::track_window_icons(preview.window());
    let main = ui.as_weak();
    let dialog = preview.as_weak();
    ui.on_present_dynamic_preview(move |text| {
        let (Some(ui), Some(preview)) = (main.upgrade(), dialog.upgrade()) else { return };
        if ui.get_owned_dialog_open() || ui.get_exit_pending() || ui.get_exit_preparing() { return; }
        preview.set_ui_font(ui.get_ui_font());
        preview.set_dark(ui.get_dark());
        preview.set_body(text);
        ui.set_owned_dialog_open(true);
        if let Err(error) = desktop_shell::show_owned_window(&ui, preview.window()) {
            ui.set_owned_dialog_open(false);
            ui.set_status(format!("无法查看本次展开：{error}").into());
        } else {
            preview.invoke_focus_body();
        }
    });
    let main = ui.as_weak();
    let dialog = preview.as_weak();
    preview.on_dismiss(move || {
        if let (Some(ui), Some(preview)) = (main.upgrade(), dialog.upgrade()) {
            desktop_shell::hide_owned_window(&ui, preview.window());
            ui.set_owned_dialog_open(false);
            ui.invoke_focus_location_picker(true);
            super::finish_deferred_session_notice(&ui);
        }
    });
    let dialog = preview.as_weak();
    preview.window().on_close_requested(move || {
        if let Some(preview) = dialog.upgrade() { preview.invoke_dismiss(); }
        slint::CloseRequestResponse::KeepWindowShown
    });
    let window = ui.as_weak();
    let tx = sender.clone();
    ui.on_add_dynamic_source(move || {
        let Some(ui) = window.upgrade().filter(can_edit) else { return };
        ui.set_busy(true);
        let result = folder_picker::pick_location_list(&ui, &initial);
        ui.set_busy(false);
        if !can_edit(&ui) { return; }
        match result {
            Ok(Some(path)) => submit(&ui, &tx, Command::DynamicLocations(Action::Add(path))),
            Ok(None) => ui.invoke_focus_location_picker(true),
            Err(error) => status(&window, format!("无法选择动态清单：{error}")),
        }
    });
    let window = ui.as_weak();
    let tx = sender.clone();
    ui.on_remove_dynamic_source(move |path| {
        if let Some(ui) = window.upgrade().filter(can_edit) {
            submit(&ui, &tx, Command::DynamicLocations(Action::Remove(path.into())));
        }
    });
    let window = ui.as_weak();
    let tx = sender.clone();
    ui.on_toggle_dynamic_sources(move || {
        if let Some(ui) = window.upgrade().filter(can_edit) {
            submit(&ui, &tx, Command::DynamicLocations(Action::Toggle));
        }
    });
    let window = ui.as_weak();
    let tx = sender.clone();
    ui.on_set_dynamic_folder_mode(move |mode| {
        if let Some(ui) = window.upgrade().filter(can_edit) {
            submit(&ui, &tx, Command::DynamicLocations(Action::Mode(mode)));
        }
    });
    let window = ui.as_weak();
    ui.on_cancel_dynamic_location_read(move || {
        if window.upgrade().is_some_and(|ui| ui.get_dynamic_reading()) { cancel.store(true, Ordering::Release); }
    });
}

fn can_edit(ui: &SearchWindow) -> bool {
    ui.get_ready() && ui.get_section() == 0 && !ui.get_busy() && !ui.get_index_running()
        && !ui.get_scope_live() && !ui.get_exit_pending() && !ui.get_exit_preparing()
}


impl Draft {
    /// Only adopt editable representations which can be serialized without
    /// losing any stored source, literal flag or segment option.
    pub(super) fn restored(live:&history_tasks::LiveForm)->Option<(Self,String)>{
        let definition=live.locations.definition();
        let mode=match definition.get("folderMode"){
            None=>0,
            Some(v)=>MODES.iter().position(|m|v==*m)?,
        };
        let draft=Self{
            sources:serde_json::from_value(definition["sources"].clone()).ok()?,
            enabled:definition["enabled"].as_bool()?,mode,
            segmented:serde_json::from_value(definition["segmented"].clone()).ok()?,
            mixed:serde_json::from_value(definition["mixed"].clone()).ok()?,
        };
        let mut original=definition.clone();
        if mode==0 {original.as_object_mut()?.remove("folderMode");}
        for k in ["segmented","mixed"]{if original[k].is_null(){original.as_object_mut()?.remove(k);}}
        if draft.definition()!=original{return None;}
        let roots=match live.locations.spelling(){
            None=>search_scope::draft_text(&live.scope.roots),
            Some(saved)=>{
                let text=saved["rootsText"].as_str()?;
                let reconstructed=search_scope::location_spelling(text,saved["excludedText"].as_str()?).ok()?;
                for k in ["literalRoots","literalExcluded"]{
                    let literals=|v:&Value|serde_json::from_value::<std::collections::BTreeSet<String>>(v[k].clone()).ok();
                    if literals(&reconstructed)!=literals(saved){return None;}
                }
                text.to_owned()
            }
        };
        Some((draft,roots))
    }
}

#[cfg(test)]
mod restore_tests{
    use super::*;
    #[test]
    fn live_sources_round_trip_without_reinterpreting_literals(){
        let definition=json!({"enabled":true,"sources":["C:\\清单.txt"],"folderMode":"Boolean"});
        let location=search_scope::location_spelling("$(DesktopFolder)","").unwrap();
        let mut live=history_tasks::LiveForm{locations:history_tasks::LiveLocations::new(definition.clone(),location.clone()),
            scope:search_scope::Confirmed{roots:vec![],excluded:vec![],recursive:true}};
        let (draft,roots)=Draft::restored(&live).unwrap();
        assert_eq!(draft.definition(),definition);assert_eq!(roots,"$(DesktopFolder)");
        let mut changed=location;changed["literalRoots"]=json!(["$(DesktopFolder)"]);
        live.locations=history_tasks::LiveLocations::new(definition,changed);
        assert!(Draft::restored(&live).is_none());
    }
}
