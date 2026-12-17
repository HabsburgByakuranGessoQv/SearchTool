use super::{paste::grouped_count, Editor};
use crate::{rule_source::TextChanges, rule_workspace::{Action, SourceSelection},
    submit, Command, SearchWindow, WordListEditorIssue, WordListSelectionPreview};
use slint::{ComponentHandle, Model, ModelRc, SharedString};
use std::sync::{Arc, atomic::{AtomicBool, Ordering}};

#[derive(Default)]
pub(super) struct State {
    revision: i32,
    previous_status: SharedString,
}

impl Editor {
    pub(super) fn wire_selection_export(&self, main: &SearchWindow) {
        let editor = self.clone();
        main.on_rule_source_selection_reply(move |revision, presentation, status, issues| {
            editor.selection_export_reply(revision, presentation, status, issues);
        });
    }

    pub(super) fn open_selection_export(&self, expected: &[usize]) {
        let (Some(main), Some(export)) = (self.main.upgrade(), self.export.upgrade()) else { return };
        if export.window().is_visible() || !main.get_ready() || main.get_busy() || main.get_index_running()
            || main.get_exit_pending() || main.get_exit_preparing() { return; }
        let mut request = None;
        self.with_document(|document, view| {
            if view.get_raw_mode() { return; }
            let mut lines = document.shown_marks();
            if lines.is_empty() || lines != expected {
                view.set_status("显示或勾选的条目已变化，请重新打开词表工具。".into());
                return;
            }
            if !self.validate_legacy_gap(view) { return; }
            lines.iter_mut().for_each(|line| *line += 1);
            lines.sort_unstable();
            let mut changes = document.changes();
            if let TextChanges::Rows(rows) = &mut changes {
                rows.retain(|(line, _)| lines.binary_search(line).is_ok());
            }
            let mut state = self.export_state.borrow_mut();
            state.revision = state.revision.wrapping_add(1);
            state.previous_status = view.get_status();
            view.set_busy(true);
            view.set_checking(true);
            view.set_status(format!("正在检查勾选的 {} 条…", grouped_count(lines.len())).into());
            request = Some(SourceSelection { revision: state.revision, lines, changes, settings: view.get_settings(),
                cancel: Arc::new(AtomicBool::new(false)) });
        });
        let Some(request) = request else { return };
        let revision = request.revision;
        self.state.borrow_mut().cancel_check = Some(request.cancel.clone());
        submit(&main, &self.sender, Command::Rules(Action::PreviewSourceSelection(request)));
        if !main.get_busy() {
            self.selection_export_reply(revision, WordListSelectionPreview::default(),
                "后台命令无法提交，请核对连接状态。".into(), ModelRc::default());
        }
    }

    fn selection_export_reply(&self, revision: i32, presentation: WordListSelectionPreview, status: SharedString,
        issues: ModelRc<WordListEditorIssue>) {
        let (Some(view), Some(export)) = (self.view.upgrade(), self.export.upgrade()) else { return };
        if !view.window().is_visible() || self.export_state.borrow().revision != revision { return; }
        let Some(cancel) = self.state.borrow_mut().cancel_check.take() else { return };
        view.set_busy(false);
        view.set_checking(false);
        if cancel.load(Ordering::Acquire) || status.is_empty() {
            view.set_status(self.export_state.borrow().previous_status.clone());
        } else {
            view.set_status(status);
            if issues.row_count() > 0 {
                if let Some(doc)=self.state.borrow_mut().document.as_mut(){doc.clear_issues(&view,false);}
                super::issue_navigation::show(&view,issues);
                view.invoke_focus_issues();
            }
            return;
        }
        if cancel.load(Ordering::Acquire) || presentation.title.is_empty() { return; }
        export.invoke_show_selection(revision, presentation);
    }
}
