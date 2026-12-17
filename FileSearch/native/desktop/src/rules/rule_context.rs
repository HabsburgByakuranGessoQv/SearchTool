//! 单个规则集的上下文操作。仅在本次切换完成后允许执行，取消不留下待执行命令。
use super::{desktop_shell, rule_menu_ready, Result, RuleCatalogRow, RuleValidationFocus, SearchWindow};
use slint::{ComponentHandle, Model, SharedString};
use std::rc::Rc;
use windows::{core::{w, PCWSTR}, Win32::UI::WindowsAndMessaging::{
    AppendMenuW, CreatePopupMenu, DestroyMenu, TrackPopupMenu, MF_GRAYED, MF_SEPARATOR,
    MF_STRING, TPM_NONOTIFY, TPM_RETURNCMD, TPM_RIGHTBUTTON,
}};

#[derive(Clone, Copy, PartialEq, Eq)]
enum Action { New, Import, Trial, EditName, EditBody, EditFiles, Copy, Export, Delete }

#[derive(Clone)]
pub(super) struct Request {
    row: RuleCatalogRow,
    query: SharedString,
    group: i32,
    token: SharedString,
    action: Action,
}

fn ready(ui: &SearchWindow) -> bool {
    rule_menu_ready(ui) && !ui.get_rule_import_open()
}

impl Request {
    fn current(&self, ui: &SearchWindow) -> bool {
        ready(ui) && ui.get_rule_list_search() == self.query && ui.get_rule_list_group() == self.group
            && (self.row.key.is_empty() || ui.get_rule_list().iter().any(|row| row == self.row))
    }

    pub(super) fn before_switch(&self, ui: &SearchWindow) -> bool {
        self.current(ui) && ui.get_batch_token() == self.token
    }

    pub(super) fn run(&self, ui: &SearchWindow, saved_before_switch: bool) {
        // 保存旧编辑后仓库版本可以更新。仍须核对所选目标、筛选和目标能力。
        if !self.current(ui) || self.row.key.is_empty() || ui.get_rule_id() != self.row.key
            || ui.get_rule_saved_name().is_empty() { return; }
        if !saved_before_switch && self.token != ui.get_batch_token() {
            ui.set_rule_status("规则集已变化，请重新选择操作。".into());
            return;
        }
        let can_edit = !ui.get_rule_dirty() && !ui.get_rule_conflict();
        match self.action {
            Action::Trial => {
                ui.set_trial_validation_focus(RuleValidationFocus::None);
                ui.invoke_try_rule();
            }
            Action::Copy => ui.invoke_copy_saved_rule(),
            Action::Delete if !ui.get_rule_conflict() => {
                ui.set_rule_source_route(8);
                ui.invoke_delete_saved_rule();
            }
            Action::EditFiles if can_edit && ui.get_rule_has_file_list() => {
                ui.set_rule_source_route(8);
                ui.invoke_open_file_list(true);
            }
            Action::Export if can_edit && ui.get_rule_can_export() => {
                ui.set_rule_source_route(8);
                ui.invoke_open_rule_txt();
            }
            Action::EditName | Action::EditBody if can_edit => {
                let name = self.action == Action::EditName;
                if (name && ui.get_rule_can_name_source()) || (!name && ui.get_rule_can_body_source()) {
                    ui.set_rule_source_route(8);
                    ui.invoke_open_rule_source(self.row.key.clone(), name);
                }
            }
            _ => ui.set_rule_status("当前规则已变化，请重新选择操作。".into()),
        }
    }
}

fn show(ui: &SearchWindow, row: &RuleCatalogRow, x: f32, y: f32) -> Result<Option<Action>> {
    let hwnd = desktop_shell::window_hwnd(ui.window())?;
    let (x,y) = desktop_shell::screen_point(ui.window(), x, y)?;
    // 使用 Windows 菜单处理键盘、屏幕边界、缩放和 Esc。只接收返回值，不投递 WM_COMMAND。
    unsafe {
        let menu = CreatePopupMenu()?;
        let result = (|| -> Result<Option<Action>> {
            let mut actions = Vec::new();
            let mut add = |action, caption: PCWSTR, enabled| -> Result<()> {
                actions.push(action);
                let flags = if enabled { MF_STRING } else { MF_STRING | MF_GRAYED };
                AppendMenuW(menu, flags, actions.len(), caption)?;
                Ok(())
            };
            if row.key.is_empty() {
                add(Action::New, w!("新建规则集"), true)?;
                add(Action::Import, w!("导入词表…"), !ui.get_rule_conflict())?;
            } else {
                let editable = row.key != ui.get_rule_id() || (!ui.get_rule_dirty() && !ui.get_rule_conflict());
                add(Action::Trial, w!("试查"), true)?;
                if row.name_source { add(Action::EditName, w!("编辑名称词表…"), editable)?; }
                if row.body_source { add(Action::EditBody, w!("编辑正文词表…"), editable)?; }
                if row.file_list { add(Action::EditFiles, w!("编辑词表组合…"), editable)?; }
                AppendMenuW(menu, MF_SEPARATOR, 0, PCWSTR::null())?;
                add(Action::Copy, w!("复制已保存的规则…"), true)?;
                if row.can_export { add(Action::Export, w!("导出词表为 TXT…"), editable)?; }
                AppendMenuW(menu, MF_SEPARATOR, 0, PCWSTR::null())?;
                add(Action::Delete, w!("删除规则集…"), row.key != ui.get_rule_id() || !ui.get_rule_conflict())?;
            }
            let id = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON,
                x, y, None, hwnd, None).0;
            Ok(if id > 0 { actions.get(id as usize - 1).copied() } else { None })
        })();
        let _ = DestroyMenu(menu);
        result
    }
}

pub(super) fn wire(ui: &SearchWindow, select: impl Fn(SharedString, Option<Box<Request>>) + 'static) {
    let select = Rc::new(select);
    let ordinary = select.clone();
    ui.on_select_rule(move |key| ordinary(key, None));
    let weak = ui.as_weak();
    ui.on_open_rule_context(move |key, x, y| {
        let Some(ui) = weak.upgrade().filter(ready) else { return; };
        let row = if key.is_empty() {
            RuleCatalogRow::default()
        } else {
            let Some(row) = ui.get_rule_list().iter().find(|r| r.key == key) else { return; };
            row
        };
        let mut request = Request { row, query: ui.get_rule_list_search(), group: ui.get_rule_list_group(),
            token: ui.get_batch_token(), action: Action::Trial };
        let current = ui.get_rule_id();
        ui.set_rule_menu_key(key.clone());
        let weak = ui.as_weak();
        let select = select.clone();
        desktop_shell::after_main_redraw(&ui, move || {
            let Some(ui) = weak.upgrade().filter(|u| u.get_rule_menu_key() == key) else { return; };
            let valid = || current == ui.get_rule_id() && request.before_switch(&ui);
            let choice = if valid() { show(&ui, &request.row, x, y) } else { Ok(None) };
            ui.set_rule_menu_key(SharedString::default());
            let action = match choice {
                Ok(Some(action)) if valid() => action,
                Err(error) => { ui.set_status(format!("无法显示规则菜单：{error}").into()); return; }
                _ => return,
            };
            request.action = action;
            match action {
                Action::New => ui.invoke_new_blank_rule(),
                Action::Import if !ui.get_rule_conflict() => ui.invoke_open_text_import(),
                _ if current == key => request.run(&ui, false),
                _ if !key.is_empty() => select(key, Some(Box::new(request))),
                _ => {}
            }
        });
    });
}
