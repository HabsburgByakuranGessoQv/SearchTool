use super::{desktop_shell, public_filters, search_scope::Confirmed, LocationPreviewWindow, Peer, Policy, Result, SearchWindow};
use serde_json::json;
use slint::{winit_030::WinitWindowAccessor, ComponentHandle, Model, ModelRc, StandardListViewItem, VecModel};
use std::path::{Path, PathBuf};

pub(super) fn read(
    peer: &mut Peer, root: &Path, policy: &Policy, scope: Option<Confirmed>,
    common: Option<&super::common_exclusions::Stored>,
) -> Result<(Vec<String>, Vec<String>)> {
    let Some(scope) = scope else {
        return Ok((vec!["尚未选择位置".into()], vec!["无".into()]));
    };
    let protected = policy.excluded()?;
    let request = json!({"roots": scope.roots, "excludedRoots": scope.excluded, "includeSubfolders": scope.recursive});
    let request = match common { Some(saved) => super::common_exclusions::apply(saved, request)?, None => request };
    let mut preview = public_filters::prepare(peer, request, root, policy)?;
    let included: Vec<String> = serde_json::from_value(preview["roots"].take())?;
    let exclusions: Vec<PathBuf> = serde_json::from_value(preview["excludedRoots"].take())?;
    let mut excluded = exclusions.into_iter().filter(|path| !protected.contains(path))
        .map(|path| path.to_string_lossy().into_owned()).collect::<Vec<_>>();
    if excluded.is_empty() { excluded.push("无".into()); }
    Ok((included, excluded))
}

pub(super) fn rows(paths: Vec<String>) -> ModelRc<StandardListViewItem> {
    let items: Vec<_> = paths.into_iter().map(|path| StandardListViewItem::from(path.as_str())).collect();
    ModelRc::new(VecModel::from(items))
}

pub(super) fn wire(ui: &SearchWindow, preview: &LocationPreviewWindow) {
    let _ = preview.window().has_winit_window();
    desktop_shell::track_window_icons(preview.window());
    {
        let main = ui.as_weak();
        let dialog = preview.as_weak();
        ui.on_present_location_preview(move |included, excluded| {
            let (Some(ui), Some(preview)) = (main.upgrade(), dialog.upgrade()) else { return };
            if ui.get_owned_dialog_open() || ui.get_exit_pending() || ui.get_exit_preparing() { return; }
            preview.set_ui_font(ui.get_ui_font());
            preview.set_dark(ui.get_dark());
            preview.set_included_longest(included.iter().max_by_key(|row| row.text.encode_utf16().count())
                .map(|row| row.text).unwrap_or_default());
            preview.set_excluded_longest(excluded.iter().max_by_key(|row| row.text.encode_utf16().count())
                .map(|row| row.text).unwrap_or_default());
            preview.set_included(included);
            preview.set_excluded(excluded);
            preview.invoke_reset_selection();
            ui.set_owned_dialog_open(true);
            if let Err(error) = desktop_shell::show_owned_window(&ui, preview.window()) {
                ui.set_owned_dialog_open(false);
                ui.set_status(format!("无法查看展开后的位置：{error}").into());
            } else {
                preview.invoke_focus_close();
            }
        });
    }
    {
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
    }
    let dialog = preview.as_weak();
    preview.window().on_close_requested(move || {
        if let Some(preview) = dialog.upgrade() { preview.invoke_dismiss(); }
        slint::CloseRequestResponse::KeepWindowShown
    });
}
