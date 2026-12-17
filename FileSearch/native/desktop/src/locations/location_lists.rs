use super::{finish_deferred_session_notice, folder_picker, history_tasks, package_entry, post, search_scope,
    status, submit, AdvancedDraft, Command, Peer, Policy, Result, SearchWindow, State};
use serde::Deserialize;
use serde_json::Value;
use slint::ComponentHandle;
use std::{path::{Path, PathBuf}, sync::{atomic::{AtomicBool, Ordering}, mpsc, Arc}};

#[derive(Clone, Copy)]
pub(super) enum Kind { Scan, Excluded, Mixed }

impl Kind {
    fn parse(index: i32) -> Option<Self> {
        [Self::Scan, Self::Excluded, Self::Mixed].get(index as usize).copied()
    }

    fn save_dialog(self) -> (&'static str, &'static str) {
        match self {
            Self::Scan => ("保存位置清单", "扫描位置清单.txt"),
            Self::Excluded => ("保存位置清单", "排除位置清单.txt"),
            Self::Mixed => ("保存本次扫描和排除位置", "混合位置清单.txt"),
        }
    }

    fn payload(self, roots: &str, excluded: &str, root: &Path, policy: &Policy) -> Result<Value> {
        let mut payload = history_tasks::location_authority(root, policy)?;
        let (roots, excluded) = match self {
            Self::Scan => (roots, ""),
            Self::Excluded => ("", excluded),
            Self::Mixed => (roots, excluded),
        };
        payload["kind"] = match self { Self::Scan => "Scan", Self::Excluded => "Excluded", Self::Mixed => "Mixed" }.into();
        payload["location"] = search_scope::location_spelling(roots, excluded)?;
        Ok(payload)
    }

    fn save_guard(self, state: &State) -> Result<()> {
        let reason = if matches!(self, Self::Mixed) {
            "混合文本清单不保存动态引用，请先停用；本次动态定义通过保存条件保存，公共组定义在设置中保存。"
        } else {
            "普通文本清单仅保存静态位置，请先停用动态引用；本次动态定义通过保存条件保存，公共组定义在设置中保存。"
        };
        super::require(!state.may_read_dynamic_locations(), reason)
    }
}

pub(super) enum Action {
    Import { kind: Kind, path: PathBuf, draft: String, excluded: String, cancel: Arc<AtomicBool> },
    PrepareSave { kind: Kind, draft: String, excluded: String },
    Save { kind: Kind, path: PathBuf, draft: String, excluded: String, sha256: String },
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Imported {
    roots: Option<String>,
    excluded: Option<String>,
    roots_added: usize,
    excluded_added: usize,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SavePrepared { sha256: String, initial_directory: String }

pub(super) fn execute(action: Action, state: &mut State, peer: &mut Peer, root: &Path, policy: &Policy, weak: &slint::Weak<SearchWindow>) {
    match action {
        Action::Import { kind, path, draft, excluded, cancel } => {
            let outcome = (|| -> Result<Imported> {
                super::require(state.live_form.is_none(), "当前查找条件已变化，请重新导入位置清单。")?;
                let mut payload = kind.payload(&draft, &excluded, root, policy)?;
                payload["path"] = serde_json::to_value(path)?;
                let value = peer.read_location_with_cleanup("readDesktopLocationList", payload, &cancel)?;
                Ok(serde_json::from_value(value)?)
            })().map_err(|error| error.to_string());
            let has_job = state.job.is_some();
            let (notify, accepted) = mpsc::channel();
            post(weak, move |ui| {
                let fields = ui.global::<AdvancedDraft>();
                let current = !cancel.load(Ordering::Acquire) && current_form(&ui) &&
                    (matches!(kind, Kind::Excluded) || ui.get_scope_input() == draft.as_str()) &&
                    (matches!(kind, Kind::Scan) || fields.get_scan_excluded_locations() == excluded.as_str());
                ui.set_location_list_read_kind(-1);
                if !current { return; }
                match outcome {
                    Ok(result) => {
                        if notify.send(()).is_err() { return; }
                        if let Some(roots) = result.roots {
                            if result.roots_added != 0 { ui.invoke_replace_scan_location(roots.into()); }
                            ui.set_scope_input_error("".into());
                        }
                        if let Some(excluded) = result.excluded { fields.set_scan_excluded_locations(excluded.into()); }
                        let message = match kind {
                            Kind::Scan => format!("已添加{}个位置。", result.roots_added),
                            Kind::Excluded => format!("已添加{}个位置。", result.excluded_added),
                            Kind::Mixed => format!("已添加{}个扫描位置、{}个排除位置。{}", result.roots_added,
                                result.excluded_added, if has_job { "下次扫描生效。" } else { "" }),
                        };
                        ui.set_status(message.into());
                    }
                    Err(error) => ui.set_status(error.into()),
                }
                ui.invoke_focus_location_picker(true);
            });
            if accepted.recv().is_ok() { state.index.invalidate_query(weak); }
        }
        Action::PrepareSave { kind, draft, excluded } => {
            let outcome = (|| -> Result<SavePrepared> {
                super::require(state.live_form.is_none(), "当前范围使用活动条件，请先选择具体位置再保存清单。")?;
                kind.save_guard(state)?;
                let payload = kind.payload(&draft, &excluded, root, policy)?;
                let mut prepared: SavePrepared = serde_json::from_value(peer.call("prepareDesktopLocationListSave", payload)?)?;
                super::require(package_entry::hex(&prepared.sha256), "无法确认位置清单的内容。")?;
                if !policy.preview() {
                    prepared.initial_directory = super::result_export::qa_directory(root)?.to_str().ok_or("导出位置无效")?.into();
                }
                Ok(prepared)
            })().map_err(|error| error.to_string());
            post(weak, move |ui| {
                ui.set_busy(false);
                if !current_form(&ui) || ui.get_scope_input() != draft.as_str() { return; }
                match outcome {
                    Ok(prepared) => ui.invoke_present_location_list_save(kind as i32, draft.into(),
                        prepared.initial_directory.into(), prepared.sha256.into()),
                    Err(error) => {
                        ui.set_status(error.into());
                        ui.invoke_focus_location_picker(true);
                    }
                }
            });
        }
        Action::Save { kind, path, draft, excluded, sha256 } => {
            let outcome = (|| -> Result<()> {
                super::require(state.live_form.is_none(), "当前查找条件已变化，请重新选择保存位置。")?;
                kind.save_guard(state)?;
                let mut payload = kind.payload(&draft, &excluded, root, policy)?;
                payload["path"] = serde_json::to_value(path)?;
                payload["sha256"] = sha256.clone().into();
                let receipt = peer.call("saveDesktopLocationList", payload)?;
                super::require(receipt["sha256"] == sha256, "保存结果无法确认，请检查所选位置。")
            })();
            let message = match outcome {
                Ok(()) if matches!(kind, Kind::Mixed) => "本次扫描和排除位置已保存；其他过滤和查找条件未包含在位置清单中。".into(),
                Ok(()) => "位置清单已保存。".into(),
                Err(error) => error.to_string(),
            };
            status(weak, message);
        }
    }
}

fn current_form(ui: &SearchWindow) -> bool {
    ui.get_ready() && ui.get_section() == 0 && !ui.get_scope_live() && !ui.get_index_running()
        && !ui.get_owned_dialog_open() && !ui.get_exit_pending() && !ui.get_exit_preparing()
}

pub(super) fn wire(ui: &SearchWindow, tx: &mpsc::SyncSender<Command>, picker_start: PathBuf, ordinary: bool) {
    let cancel = Arc::new(AtomicBool::new(false));
    let cancel_read = cancel.clone();
    ui.on_cancel_location_list_read(move || cancel_read.store(true, Ordering::Release));

    let window = ui.as_weak();
    let sender = tx.clone();
    let import_initial = ordinary.then(|| std::env::var("SystemDrive").ok()).flatten()
        .filter(|drive| matches!(drive.as_bytes(), [letter, b':'] if letter.is_ascii_alphabetic()))
        .map(|drive| PathBuf::from(format!("{drive}\\"))).unwrap_or_else(|| picker_start.clone());
    ui.on_location_list_action(move |index, saving| {
        let (Some(ui), Some(kind)) = (window.upgrade(), Kind::parse(index)) else { return };
        if !current_form(&ui) || ui.get_busy() { return; }
        let draft: String = ui.get_scope_input().into();
        if saving {
            let excluded = ui.global::<AdvancedDraft>().get_scan_excluded_locations().into();
            submit(&ui, &sender, Command::LocationLists(Action::PrepareSave { kind, draft, excluded }));
            return;
        }

        ui.set_busy(true);
        ui.set_owned_dialog_open(true);
        let selected = folder_picker::pick_location_list(&ui, &import_initial);
        ui.set_busy(false);
        ui.set_owned_dialog_open(false);
        finish_deferred_session_notice(&ui);
        if !current_form(&ui) || (!matches!(kind, Kind::Excluded) && ui.get_scope_input() != draft.as_str()) { return; }
        match selected {
            Ok(Some(path)) => {
                cancel.store(false, Ordering::Release);
                ui.set_location_list_read_kind(index);
                let excluded = ui.global::<AdvancedDraft>().get_scan_excluded_locations().into();
                submit(&ui, &sender, Command::LocationLists(Action::Import { kind, path, draft, excluded, cancel: cancel.clone() }));
                if !ui.get_busy() { ui.set_location_list_read_kind(-1); }
            }
            Ok(None) => ui.invoke_focus_location_picker(true),
            Err(error) => ui.set_status(format!("无法选择位置清单：{error}").into()),
        }
    });

    let window = ui.as_weak();
    let sender = tx.clone();
    ui.on_present_location_list_save(move |index, draft, directory, sha256| {
        let (Some(ui), Some(kind)) = (window.upgrade(), Kind::parse(index)) else { return };
        if !current_form(&ui) || ui.get_busy() || ui.get_scope_input() != draft { return; }
        let (title, name) = kind.save_dialog();
        let initial = if directory.is_empty() { &picker_start } else { Path::new(directory.as_str()) };
        ui.set_busy(true);
        ui.set_owned_dialog_open(true);
        let selected = folder_picker::save_location_list(&ui, initial, title, name);
        ui.set_busy(false);
        ui.set_owned_dialog_open(false);
        finish_deferred_session_notice(&ui);
        if !current_form(&ui) || ui.get_scope_input() != draft { return; }
        match selected {
            Ok(Some(path)) => submit(&ui, &sender, Command::LocationLists(Action::Save {
                kind, path, draft: draft.into(), sha256: sha256.into(),
                excluded: ui.global::<AdvancedDraft>().get_scan_excluded_locations().into(),
            })),
            Ok(None) => (),
            Err(error) => ui.set_status(format!("无法选择保存位置：{error}").into()),
        }
        ui.invoke_focus_location_picker(true);
    });
}
