
use super::*;

struct Selection {
    token: String,
    editing: String,
    ids: Vec<String>,
    marked: Vec<bool>,
    cursor: usize,
    anchor: usize,
}

impl Selection {
    fn new(token: String, editing: String, ids: Vec<String>) -> Self {
        Self { token, editing, marked: vec![false; ids.len()], ids, cursor: 0, anchor: 0 }
    }

    fn includes_unsaved_organization(&self, dirty:bool)->bool {
        dirty && self.ids.iter().zip(&self.marked).any(|(id,marked)| *marked && id==&self.editing)
    }

    fn pick(&mut self, index: i32, ctrl: bool, shift: bool, focus_only: bool) {
        if index == -1 {
            self.marked.fill(true);
            return;
        }
        let i = index as usize;
        if i >= self.ids.len() { return; }
        self.cursor = i;
        if focus_only { return; }
        if !ctrl { self.marked.fill(false); }
        if shift {
            self.marked[i.min(self.anchor)..=i.max(self.anchor)].fill(true);
        } else {
            self.marked[i] = !self.marked[i];
            self.anchor = i;
        }
    }

    fn render(&self, dialog: &RuleBatchWindow) {
        use result_scope::formatted_count;
        let count = self.marked.iter().filter(|v| **v).count();
        dialog.set_header(format!("已选 {} / {} 个规则集，可按 Ctrl 或 Shift 多选。",
            formatted_count(count as u64), formatted_count(self.ids.len() as u64)).into());
        dialog.set_has_selection(count > 0);
        dialog.set_marked(ModelRc::new(VecModel::from(self.marked.clone())));
        dialog.set_current(self.cursor as i32);
    }

    fn selected(&self) -> Vec<String> {
        self.ids.iter().zip(&self.marked).filter(|(_, m)| **m).map(|(id, _)| id.clone()).collect()
    }
}

fn available(ui: &SearchWindow) -> bool {
    ui.get_ready() && !ui.get_busy() && !ui.get_scanning() && !ui.get_index_running()
        && !ui.get_exit_pending() && !ui.get_exit_preparing() && ui.get_section() == 2
        && !ui.get_rule_import_open()
}

pub(super) fn wire(ui: &SearchWindow, dialog: &RuleBatchWindow, sender: &mpsc::SyncSender<Command>) {
    desktop_shell::track_window_icons(dialog.window());
    let state = Rc::new(RefCell::new(None::<Selection>));
    let (main, window, draft) = (ui.as_weak(), dialog.as_weak(), state.clone());
    ui.on_open_rule_batch(move || {
        let (Some(ui), Some(dialog)) = (main.upgrade(), window.upgrade()) else { return; };
        if !available(&ui) || ui.get_owned_dialog_open() { return; }
        let list = ui.get_rule_list();
        if list.row_count() == 0 {
            ui.set_status("当前列表没有可操作的规则集。".into());
            return;
        }
        if !ui.get_batch_available() {
            ui.set_status("规则设置暂时无法保存，请检查后重试。".into());
            return;
        }
        let selection = Selection::new(ui.get_batch_token().to_string(), ui.get_rule_id().to_string(),
            list.iter().map(|r| r.key.to_string()).collect());
        dialog.set_ui_font(ui.get_ui_font());
        dialog.set_names(ModelRc::new(VecModel::from(list.iter().map(|r| r.name).collect::<Vec<_>>())));
        selection.render(&dialog);
        if let Err(e) = desktop_shell::show_owned_window(&ui, dialog.window()) {
            ui.set_status(e.to_string().into());
            return;
        }
        *draft.borrow_mut() = Some(selection);
        ui.set_owned_dialog_open(true);
        dialog.invoke_start();
    });
    let (window, draft) = (dialog.as_weak(), state.clone());
    dialog.on_pick(move |index, ctrl, shift, focus_only| {
        if let (Some(dialog), Some(selection)) = (window.upgrade(), draft.borrow_mut().as_mut()) {
            selection.pick(index, ctrl, shift, focus_only);
            selection.render(&dialog);
        }
    });
    let (main, window, tx) = (ui.as_weak(), dialog.as_weak(), sender.clone());
    dialog.on_finish(move |mode| {
        let (Some(ui), Some(dialog), Some(selection)) = (main.upgrade(), window.upgrade(), state.take()) else { return; };
        desktop_shell::hide_owned_window(&ui, dialog.window());
        ui.set_owned_dialog_open(false);
        dialog.set_names(Default::default());
        dialog.set_marked(Default::default());
        ui.set_rule_source_return(4);
        if mode == 0 || mode == 1 {
            let ids = selection.selected();
            if !available(&ui) || ids.is_empty() || ui.get_batch_token().as_str() != selection.token
                || ui.get_rule_id().as_str() != selection.editing
                || !ui.get_rule_list().iter().map(|r| r.key.to_string()).eq(selection.ids.iter().cloned()) {
                ui.set_status("规则集或当前列表已变化，请重新选择。".into());
            } else if selection.includes_unsaved_organization(ui.get_inline_dirty()) {
                ui.set_rule_status("请先保存或放弃当前规则集的分组和启停修改。".into());
            } else {
                submit(&ui, &tx, Command::RuleBatch(selection.token, ids, mode == 1));
            }
        }
        finish_deferred_session_notice(&ui);
    });
    let window = dialog.as_weak();
    dialog.window().on_close_requested(move || {
        if let Some(dialog) = window.upgrade() { dialog.invoke_finish(-1); }
        slint::CloseRequestResponse::KeepWindowShown
    });
}

#[cfg(test)]
#[test]
fn only_selected_unsaved_organization_blocks_a_batch() {
    let mut s=Selection::new("token".into(),"current".into(),vec!["current".into(),"other".into()]);
    s.pick(1,false,false,false);
    assert!(!s.includes_unsaved_organization(true));
    s.pick(0,true,false,false);
    assert!(s.includes_unsaved_organization(true));
    assert!(!s.includes_unsaved_organization(false));
    s.pick(0,true,false,false);
    assert!(!s.includes_unsaved_organization(true));
}

#[cfg(test)]
#[test]
fn extended_selection_tracks_anchor_cursor_and_filtered_ids() {
    let mut s = Selection::new(String::new(), String::new(), ["a","c","d","g","h"].map(String::from).to_vec());
    s.pick(1,false,false,false);
    s.pick(3,true,false,false);
    assert_eq!(s.selected(), ["c","g"]);
    s.pick(2,true,true,false);
    assert_eq!(s.selected(), ["c","d","g"]);
    s.pick(4,false,true,false);
    assert_eq!(s.selected(), ["g","h"]);
    s.pick(0,true,false,true);
    assert_eq!(s.selected(), ["g","h"]);
    s.pick(3,true,false,false);
    assert_eq!(s.selected(), ["h"]);
    s.pick(-1,false,false,false);
    assert_eq!(s.selected(), s.ids);
}
