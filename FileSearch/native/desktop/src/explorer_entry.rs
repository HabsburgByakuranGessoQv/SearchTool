
//! Explorer requests arrive after the previous session has been restored.
use super::{launch_request::Kind, *};

type Target = (Kind, PathBuf);

fn checked(policy: &Policy, (kind, path): &Target) -> Result<PathBuf> {
    let path = policy.check_location(path)?;
    let meta = package_entry::plain(&path)?;
    require(if *kind == Kind::Folder { meta.is_dir() } else { meta.is_file() },
        "位置类型已改变，请重新选择文件或文件夹。")?;
    Ok(path)
}

pub(super) fn import(ui: &SearchWindow, tx: &mpsc::SyncSender<Command>, cancel: &Arc<AtomicBool>, path: &str) {
    cancel.store(false, Ordering::Release);
    ui.set_workspace_importing(true);
    ui.set_workspace_status("正在验证工作区文件…".into());
    submit(ui, tx, Command::Workspace(portable_workspace::Action::Import(path.to_owned(), cancel.clone())));
    if !ui.get_busy() { ui.set_workspace_importing(false); }
}

#[derive(Default)]
struct Locations {
    automatic: Option<(PathBuf, i32)>,
    pending: Vec<Target>,
}

impl Locations {
    fn receive(&mut self, item: Target, revision: i32, idle: bool, empty: bool) -> Result<Option<PathBuf>> {
        if self.pending.is_empty() && idle {
            if empty {
                self.automatic = (item.0 == Kind::File).then(|| (item.1.clone(), revision.wrapping_add(1)));
                return Ok(Some(item.1));
            }
            if item.0 == Kind::File {
                if let Some((first, _)) = self.automatic.as_ref().filter(|(_, r)| *r == revision) {
                    if first == &item.1 { return Ok(None); }
                    self.pending.push((Kind::File, first.clone()));
                }
            }
        }
        if let Some(old) = self.pending.iter_mut().find(|old| old.1 == item.1) {
            old.0 = item.0;
        } else {
            require(self.pending.len() < 256, "待用位置已达256项，请先使用或取消后再添加。")?;
            self.pending.push(item);
        }
        Ok(None)
    }

    fn publish(&self, ui: &SearchWindow) {
        let rows: Vec<SharedString> = self.pending.iter().map(|(_, p)| p.to_string_lossy().as_ref().into()).collect();
        ui.set_explorer_notice(match rows.as_slice() {
            [] => "".into(),
            [one] => format!("来自右键菜单：{one}").into(),
            many => format!("来自右键菜单的{}个位置", many.len()).into(),
        });
        let hints = rows.iter().take(4).map(|row| {
            let mut units = 0;
            let mut hint = String::new();
            for c in row.chars() {
                units += c.len_utf16();
                if units > 240 { hint.push('…'); break; }
                hint.push(c);
            }
            hint
        }).collect::<Vec<_>>();
        ui.set_explorer_hint(hints.join("\n").into());
        ui.set_explorer_paths(ModelRc::new(VecModel::from(rows)));
    }
}

fn replace(ui: &SearchWindow, paths: &[PathBuf]) {
    ui.invoke_replace_scan_location(search_scope::draft_text(paths).into());
    ui.set_scope_input_error("".into());
    let current = !ui.get_active_id().is_empty() || !ui.get_page_revision().is_empty();
    ui.set_status(if current { "位置已带入，下次查找生效。" } else { "位置已带入，点击开始查找。" }.into());
}

pub(super) fn wire(ui: &SearchWindow, tx: mpsc::SyncSender<Command>, cancel: Arc<AtomicBool>,
                   policy: Policy, target: Option<Target>) {
    let initial = RefCell::new(target);
    let state = Rc::new(RefCell::new(Locations::default()));
    let pending = state.clone();
    let validator = policy.clone();
    let weak = ui.as_weak();
    ui.on_receive_launch(move || {
        let (Some(ui), Some((kind,path))) = (weak.upgrade(), initial.take()) else { return; };
        let mode = match kind { Kind::Folder => 0, Kind::File => 1, Kind::Workspace => 2 };
        ui.invoke_forward_launch(mode, path.to_string_lossy().as_ref().into());
    });
    let weak = ui.as_weak();
    ui.on_forward_launch(move |mode, path| {
        let Some(ui) = weak.upgrade() else { return false; };
        let kind = match mode { 0 => Kind::Folder, 1 => Kind::File, 2 => Kind::Workspace, _ => return false };
        let item = (kind, PathBuf::from(path.as_str()));
        let path = match checked(&validator, &item) {
            Ok(path) => path,
            Err(e) => { ui.set_status(format!("启动位置未能带入：{e}").into()); return false; }
        };
        if kind == Kind::Workspace {
            if ui.get_busy() || ui.get_scanning() || ui.get_index_running() || ui.get_rule_dirty()
                || ui.get_comparison_open() || ui.get_section() > 3 || !ui.get_workspace_pending_import().is_empty() {
                ui.set_status("请先完成当前操作，再从会话菜单打开文件。".into());
                return false;
            }
            ui.set_workspace_return_section(ui.get_section());
            ui.set_section(13);
            import(&ui, &tx, &cancel, &path.to_string_lossy());
            return ui.get_workspace_importing();
        }
        let idle = !ui.get_busy() && !ui.get_scanning() && !ui.get_comparison_open()
            && ui.get_active_id().is_empty() && ui.get_page_revision().is_empty()
            && ui.get_start_pending_key().is_empty() && !ui.get_start_record_error()
            && !ui.get_input_index_dynamic() && ui.get_result_scope_label().is_empty();
        let mut locations = pending.borrow_mut();
        let empty = ui.get_section() == 0 && ui.get_scope_input().trim().is_empty();
        match locations.receive((kind, path), ui.get_location_revision(), idle, empty) {
            Ok(Some(path)) => replace(&ui, &[path]),
            Ok(None) => locations.publish(&ui),
            Err(e) => { ui.set_status(e.to_string().into()); return false; }
        }
        if ui.get_comparison_open() {
            ui.set_status("右键菜单的位置已保留，返回原扫描后可使用；对照记录与条件不变。".into());
        } else if ui.get_section() <= 3 && !ui.get_rule_dirty() && !ui.get_busy() {
            ui.set_section(0);
        } else {
            ui.set_status("右键菜单的位置已保留，返回查找后可使用。".into());
        }
        true
    });
    let weak = ui.as_weak();
    ui.on_apply_explorer(move |apply| {
        let Some(ui) = weak.upgrade() else { return; };
        let mut locations = state.borrow_mut();
        if apply {
            if locations.pending.is_empty() || ui.get_busy() || ui.get_scope_live() || ui.get_comparison_open() { return; }
            let paths = locations.pending.iter().map(|item| checked(&policy, item)).collect::<Result<Vec<_>>>();
            match paths {
                Ok(paths) => replace(&ui, &paths),
                Err(_) => { desktop_shell::show_information(ui.window(), "SearchTool", "待用位置已变化，请检查文件或文件夹后重新添加。"); return; }
            }
        }
        *locations = Locations::default();
        locations.publish(&ui);
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    fn file(i: usize) -> Target { (Kind::File, format!("D:/样本/{i}").into()) }

    #[test]
    fn automatic_file_joins_second_only_before_user_edit() -> Result<()> {
        for revision in [1, 2] {
            let mut state = Locations::default();
            assert_eq!(state.receive(file(0), 0, true, true)?, Some(file(0).1));
            assert_eq!(state.receive(file(0), 1, true, false)?, None);
            assert!(state.pending.is_empty());
            state.receive(file(1), revision, true, false)?;
            assert_eq!(state.pending, if revision == 1 { vec![file(0), file(1)] } else { vec![file(1)] });
        }
        Ok(())
    }
    #[test]
    fn pending_never_overwrites_and_capacity_counts_distinct_paths() -> Result<()> {
        let mut state = Locations::default();
        for i in 0..256 { assert_eq!(state.receive(file(i), 0, false, true)?, None); }
        state.receive(file(0), 0, true, true)?;
        assert!(state.receive(file(256), 0, true, true).is_err());
        assert_eq!(state.pending, (0..256).map(file).collect::<Vec<_>>());
        Ok(())
    }
}
