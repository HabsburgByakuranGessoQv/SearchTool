use super::{desktop_shell, post, require, result_page::Item, result_selection::format_count,
    search_scope::Policy, Result, SearchWindow, State};
use slint::{ComponentHandle, Model};
use std::{path::Path, sync::{Arc, atomic::{AtomicBool, Ordering}}};

pub(super) const MAX_CHARACTERS: usize = 4 * 1024 * 1024;

#[derive(Clone, Copy)]
pub(super) enum Action { Names, Paths, Files, Original, Drag }

pub(super) enum Contents { Text(String), Files(Vec<String>), Virtual(super::result_copies::PreparedFiles) }

pub(super) fn prepare_menu(ui: &SearchWindow) {
    let selected = ui.get_results().iter().filter(|item| item.checked).map(|item| item.key)
        .collect::<std::collections::HashSet<_>>();
    let sources = ui.get_result_copy_sources().iter().filter(|source| selected.contains(&source.key)).collect::<Vec<_>>();
    let total = ui.get_selected_count() as usize;
    ui.set_result_copy_has_hidden(total > selected.len());
    ui.set_result_copy_count(format_count(total).into());
    ui.set_result_copy_has_contained(sources.iter().any(|source| source.contained));
    ui.set_result_copy_single_contained(selected.len()==1 && sources.len()==1 && sources[0].contained);
    ui.set_result_copy_attachment(sources.len()==1 && sources[0].attachment);
    ui.set_result_copy_has_directory(sources.iter().any(|source| source.directory));
    ui.set_result_copy_page_files(!sources.is_empty() && sources.len() == selected.len() && sources.iter().all(|source| source.can_copy_file)
        && !(sources.iter().any(|s| s.contained) && sources.iter().any(|s| s.directory)));
    ui.set_result_menu_can_filter_folder(!sources.is_empty() && sources.len() == selected.len() && sources.iter().all(|source| source.can_filter_folder));
    ui.set_result_menu_can_choose_program(selected.len() == 1 && sources.len() == 1 && sources[0].can_choose_program);
    ui.set_result_copy_page_suffix(if !selected.is_empty() && total > selected.len() { "（本页）".into() } else { "".into() });
}

pub(super) fn copy(state: &State, action: Action, all: bool, revision: String, anchor: String,
    root: &Path, policy: &Policy, weak: &slint::Weak<SearchWindow>, peer: &mut super::Peer,
    data: &Path, cancel: Arc<AtomicBool>, gesture: i32) {
    let drag = matches!(action, Action::Drag);
    let prepared = (|| -> Result<_> {
        require(state.accepts_page(&revision) &&
            (if anchor.is_empty() { all } else { state.items.iter().any(|item| item.id == anchor) && state.selection.contains(&anchor) }),
            "结果已变化，请重新选择。")?;
        let items = state.selection.clipboard_items(&state.items, all)?;
        let boundary = state.boundary.ok_or("当前结果范围不可用。")?;
        require(!items.is_empty() && items.iter().all(|item| (1..=boundary).contains(&item.sequence)),
            "所选项目与当前结果范围不一致，请刷新后重选。")?;
        let (contents, field) = match action {
            Action::Names => (Contents::Text(text(&items, all, true)?), "名称"),
            Action::Paths => (Contents::Text(text(&items, all, false)?), "位置"),
            Action::Files | Action::Drag if items.iter().any(|item| item.basis.is_contained()) => {
                let job = state.job.as_deref().ok_or("当前任务不可用。")?;
                let request = state.frozen_request.as_ref().ok_or("原查找范围暂不可用。")?;
                (Contents::Virtual(super::result_copies::prepare_virtual(peer, root, data, policy, request,
                    job, boundary, &state.selection, &items, &cancel)?), "文件")
            }
            Action::Files | Action::Drag => {
                let mut characters = 1;
                let mut paths = Vec::with_capacity(items.len());
                for item in &items {
                    let target = item.shell.as_ref().ok_or("所选项目不可作为普通文件复制，请先确认来源。")?;
                    let path = if drag {
                        let current = target.drag_path(root, policy)?;
                        let original = state.selection.item(&item.id).and_then(|saved| saved.shell.as_ref())
                            .ok_or("选中的检查记录已变化，请重新选择。")?;
                        require(original.drag_path(root, policy)? == current, "选中的项目与当前列表不一致，请重新选择。")?;
                        current
                    } else { target.clipboard_path(root, policy)? };
                    characters += path.encode_utf16().count() + 1;
                    require(characters <= MAX_CHARACTERS, "所选位置过多，请减少选择或使用导出文件副本。")?;
                    paths.push(path);
                }
                (Contents::Files(paths), "文件或文件夹")
            }
            Action::Original => {
                require(!all && items.len() == 1, "请在本页选择一个内部文件。")?;
                let target = items[0].shell.as_ref().ok_or("原文件位置不可用。")?;
                (Contents::Text(target.original_path(root, policy)?), "原文件路径")
            }
        };
        let message = if drag {
            drag_message(items.len(), state.selection.count())
        } else if matches!(action, Action::Original) { "已复制原文件路径。".to_owned() } else {
            let range = if all { "全部已选" } else { "本页" };
            format!("已复制{range} {} 项{field}。", format_count(items.len()))
        };
        let visible = state.items.iter().filter(|item| state.selection.contains(&item.id))
            .map(|item| item.id.clone()).collect::<Vec<_>>();
        Ok((contents, message, visible, state.selection.count() as i32))
    })();
    let prepared = prepared.map_err(|error| error.to_string());
    post(weak, move |ui| {
        if drag {
            ui.set_result_drag_running(false);
            ui.set_result_file_copy_running(false);
        } else if matches!(action, Action::Files) { ui.set_result_file_copy_running(false); }
        if cancel.swap(true, Ordering::AcqRel) {
            ui.set_status(if drag { "已取消拖出。".into() } else { "已取消复制。".into() });
            return;
        }
        if ui.get_result_gesture_request() != gesture { return; }
        match prepared {
        Ok((contents, message, visible, selected)) => {
            let checked = ui.get_results().iter().filter(|row| row.checked).map(|row| row.key.to_string()).collect::<Vec<_>>();
            if ui.get_page_revision() != revision || ui.get_section() != 0 || ui.get_exit_pending() || ui.get_exit_preparing() ||
                ui.get_selected_count() != selected || checked != visible { return; }
            if drag {
                ui.set_status(message.clone().into());
                let result = super::result_drag::run(&ui, contents);
                if ui.get_page_revision() == revision && ui.get_status() == message.as_str() {
                    match result {
                        Ok(true) => (),
                        Ok(false) => ui.set_status("已取消拖出。".into()),
                        Err(_) => ui.set_status("暂时无法拖出，请重新选择后再试。".into()),
                    }
                }
                return;
            }
            let copied = match contents {
                Contents::Text(text) => desktop_shell::copy_text(ui.window(), &text),
                Contents::Files(files) => desktop_shell::copy_files(ui.window(), &files),
                Contents::Virtual(files) => super::virtual_stream::publish(files),
            };
            ui.set_status(if copied.is_ok() { message.into() } else { "剪贴板暂不可用，请稍后重试。".into() });
        }
        Err(error) if drag => ui.set_status(error.into()),
        Err(error) => ui.set_status(format!("未能复制：{error}").into()),
        }
    });
}

fn drag_message(page: usize, total: usize) -> String {
    let mut text = format!("拖出本页 {} 项", format_count(page));
    if total > page { text.push_str(&format!("，另 {} 项不在本页", format_count(total - page))); }
    text
}

#[test]
fn drag_counts_exclude_hidden_selection() {
    assert_eq!(drag_message(2, 2), "拖出本页 2 项");
    assert_eq!(drag_message(2, 10000), "拖出本页 2 项，另 9,998 项不在本页");
}

fn text(items: &[&Item], all: bool, names: bool) -> Result<String> {
    let mut output = String::new();
    let mut characters = 0;
    for (index, item) in items.iter().enumerate() {
        let value = if names { &item.name } else { item.basis.display_path() };
        require(!value.contains('\0') && (!all || !value.trim().is_empty()), "结果包含无效文字，请刷新结果后重试。")?;
        require(!(all || items.len() > 1) || !value.contains(['\r', '\n']),
            "有项目的名称或位置包含换行，请逐项复制或使用表格导出。")?;
        characters += value.encode_utf16().count() + if index > 0 { 2 } else { 0 };
        require(characters <= MAX_CHARACTERS, "所选内容过多，请减少选择或导出为文件。")?;
        if index > 0 { output.push_str("\r\n"); }
        output.push_str(value);
    }
    Ok(output)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::result_selection::tests::item;

    #[test]
    fn name_copy_preserves_order_and_rejects_ambiguous_batches() -> Result<()> {
        let first = item("第二.txt", 1);
        let second = item("第一.txt", 2);
        let newline = item("跨\n行.txt", 3);
        assert_eq!(text(&[&first, &second], false, true)?, "第二.txt\r\n第一.txt");
        assert_eq!(text(&[&newline], false, true)?, "跨\n行.txt");
        assert!(text(&[&first, &newline], false, true).is_err());
        assert!(text(&[&newline], true, true).is_err());
        Ok(())
    }
}
