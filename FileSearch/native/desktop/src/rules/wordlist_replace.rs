use super::{paste::grouped_count, Document, Editor, EntryBatch, TextSearch, MAX_EXPRESSION, MAX_TEXT};
use crate::{desktop_shell, rule_source::TextChanges, rule_workspace::{Action, SourceOperation},
    submit, Command, RuleWordListEditorWindow, SearchWindow, WordListReplaceWindow};
use slint::{winit_030::{winit::platform::windows::WindowExtWindows, WinitWindowAccessor},
    CloseRequestResponse, ComponentHandle, LogicalSize, ModelRc, SharedString, VecModel};
use std::sync::{Arc, atomic::{AtomicBool, Ordering}};

#[derive(Default)]
pub(super) struct State {
    revision: i32,
    targets: Vec<usize>,
    from_menu: bool,
    cancel: Option<Arc<AtomicBool>>,
    candidate: Option<(EntryBatch, Vec<usize>)>,
}

impl Document {
    fn plan_replacement(&self, targets: &[usize], find: &str, replacement: &str, match_case: bool)
        -> crate::Result<Option<(EntryBatch, Vec<usize>, TextChanges)>> {
        let find_length = find.encode_utf16().count();
        let replacement_length = replacement.encode_utf16().count();
        if !(1..=MAX_EXPRESSION).contains(&find_length) || replacement_length > MAX_EXPRESSION
            || find.contains(['\r', '\n', '\0']) || replacement.contains(['\r', '\n', '\0']) {
            return Err("请输入一行查找文字，替换文字也须在一行内。".into());
        }
        let before = self.entry_draft();
        let mut after = before.clone();
        let mut changed = Vec::new();
        let mut total = 0;
        for &line in targets {
            let original = &before.lines[line];
            let search = TextSearch::new(original, find, !match_case);
            let matches = search.all();
            if matches.is_empty() { continue; }
            let length = original.encode_utf16().count() - matches.len() * find_length + matches.len() * replacement_length;
            if length > MAX_EXPRESSION {
                return Err(format!("第 {} 行替换后超过 4,096 个字符。", grouped_count(line + 1)).into());
            }
            let mut value = String::new();
            let mut start = 0;
            for range in matches {
                value.push_str(&original[start..range.start]);
                value.push_str(replacement);
                start = range.end;
            }
            value.push_str(&original[start..]);
            if value == *original { continue; }
            total += length;
            if total > MAX_TEXT { return Err("本次替换的文字过多，请缩小勾选范围。".into()); }
            after.lines[line] = value;
            changed.push(line);
        }
        if changed.is_empty() { return Ok(None); }
        for line in targets { after.marked.remove(line); }
        let changes = if after.full_text_changed {
            TextChanges::Full(self.text_for_lines(&after.lines))
        } else {
            TextChanges::Rows(self.original.iter().zip(&after.lines).enumerate()
                .filter(|(_, (original, current))| original != current)
                .map(|(line, (_, current))| (line + 1, current.clone())).collect())
        };
        Ok(Some((EntryBatch { before, after, changes_lines_in_place: true }, changed, changes)))
    }
}

impl Editor {
    pub(super) fn wire_replace(&self, main: &SearchWindow, view: &RuleWordListEditorWindow, replace: &WordListReplaceWindow) {
        let _ = replace.window().has_winit_window();
        desktop_shell::track_window_icons(replace.window());
        let editor = self.clone();
        view.on_open_marked_replace(move || editor.open_replace(None));
        let editor = self.clone();
        replace.on_invalidate(move || {
            editor.replace_state.borrow_mut().candidate = None;
            if let Some(replace) = editor.replace.upgrade() { Self::clear_replace_preview(&replace); }
        });
        let editor = self.clone();
        replace.on_preview(move || editor.preview_replace());
        let editor = self.clone();
        replace.on_apply(move || editor.close_replace(true));
        let editor = self.clone();
        replace.on_cancel(move || editor.close_replace(false));
        let editor = self.clone();
        replace.window().on_close_requested(move || {
            editor.close_replace(false);
            CloseRequestResponse::KeepWindowShown
        });
        let editor = self.clone();
        main.on_rule_source_replace_reply(move |revision, approved, status, issues| editor.replace_reply(revision, approved, status, issues));
    }

    fn clear_replace_preview(replace: &WordListReplaceWindow) {
        replace.set_status("".into());
        replace.set_rows(ModelRc::default());
        replace.set_approved(false);
        replace.invoke_clear_selection();
    }

    pub(super) fn open_replace(&self, expected: Option<&[usize]>) {
        let (Some(view), Some(replace)) = (self.view.upgrade(), self.replace.upgrade()) else { return };
        if replace.window().is_visible() || view.get_raw_mode() { return; }
        let mut targets = Vec::new();
        self.with_document(|document, view| {
            let marked = document.shown_marks();
            if expected.is_some_and(|expected| marked != expected) {
                view.set_status("显示或勾选的条目已变化，请重新打开词表工具。".into());
            } else if marked.is_empty() {
                view.set_status("请先勾选要替换的条目。".into());
            } else {
                targets = marked;
            }
        });
        if targets.is_empty() { return; }
        replace.set_ui_font(view.get_ui_font());
        replace.set_dark(view.get_dark());
        replace.set_description(format!("仅处理已勾选的 {} 条；须预览并检查后才可应用。", grouped_count(targets.len())).into());
        replace.set_find("".into());
        replace.set_replacement("".into());
        replace.set_match_case(true);
        replace.set_checking(false);
        Self::clear_replace_preview(&replace);
        let _ = replace.window().with_winit_window(|window| window.set_skip_taskbar(true));
        replace.window().set_size(LogicalSize::new(504., 411.));
        if let Err(error) = desktop_shell::show_window_owned_by_rounded(view.window(), view.window(), replace.window()) {
            view.set_status(format!("未打开批量替换窗口：{error}").into());
            return;
        }
        let mut state = self.replace_state.borrow_mut();
        state.targets = targets;
        state.from_menu = expected.is_some();
        replace.invoke_focus_input();
    }

    fn preview_replace(&self) {
        let (Some(main), Some(view), Some(replace)) = (self.main.upgrade(), self.view.upgrade(), self.replace.upgrade()) else { return };
        if !replace.window().is_visible() || replace.get_checking() { return; }
        Self::clear_replace_preview(&replace);
        let mut state = self.replace_state.borrow_mut();
        state.candidate = None;
        let document_state = self.state.borrow();
        let Some(document) = document_state.document.as_ref() else { return };
        let (batch, lines, changes) = match document.plan_replacement(&state.targets, &replace.get_find(), &replace.get_replacement(), replace.get_match_case()) {
            Ok(Some(plan)) => plan,
            Ok(None) => {
                replace.set_status("勾选的条目中没有需要修改的文字。".into());
                return;
            }
            Err(error) => {
                replace.set_status(error.to_string().into());
                return;
            }
        };
        if view.get_legacy_gap_invalid() {
            replace.set_status("旧词距请输入 0 至 32768 之间的整数，或留空。".into());
            return;
        }
        let settings = view.get_settings();
        if matches!(&changes, TextChanges::Rows(rows) if rows.is_empty()) && settings == document.original_settings {
            state.candidate = Some((batch, lines));
            Self::show_approved_replace(&replace, state.candidate.as_ref().unwrap());
            return;
        }
        if !main.get_ready() || main.get_busy() || main.get_index_running() || main.get_exit_preparing() || main.get_exit_pending() {
            replace.set_status("当前无法检查词表，请稍后重试。".into());
            return;
        }
        state.revision = state.revision.wrapping_add(1);
        let cancel = Arc::new(AtomicBool::new(false));
        let operation = SourceOperation::CheckReplace { revision: state.revision, cancel: cancel.clone() };
        submit(&main, &self.sender, Command::Rules(Action::EditSource { changes, settings, operation }));
        if !main.get_busy() {
            replace.set_status("后台命令无法提交，请核对连接状态。".into());
            return;
        }
        state.cancel = Some(cancel);
        state.candidate = Some((batch, lines));
        replace.set_checking(true);
        replace.set_status("正在检查整份词表…".into());
    }

    fn show_approved_replace(replace: &WordListReplaceWindow, (batch, lines): &(EntryBatch, Vec<usize>)) {
        let rows = lines.iter().take(12).map(|&line| format!("第 {} 行\n原文  {}\n替换  {}",
            grouped_count(line + 1), batch.before.lines[line], batch.after.lines[line]).into()).collect::<Vec<_>>();
        let count = grouped_count(lines.len());
        let status = if lines.len() > 12 { format!("将修改 {count} 行，下面显示前 12 行。") } else { format!("将修改 {count} 行。") };
        replace.set_status(status.into());
        replace.set_rows(ModelRc::new(VecModel::from(rows)));
        replace.set_approved(true);
    }

    fn replace_reply(&self, revision: i32, approved: bool, status: SharedString, issues: ModelRc<SharedString>) {
        let Some(replace) = self.replace.upgrade().filter(|replace| replace.window().is_visible()) else { return };
        let mut state = self.replace_state.borrow_mut();
        if state.revision != revision || state.cancel.take().is_none() { return; }
        replace.set_checking(false);
        if approved {
            if let Some(candidate) = &state.candidate { Self::show_approved_replace(&replace, candidate); }
        } else {
            state.candidate = None;
            replace.set_status(status);
            replace.set_rows(issues);
        }
    }

    pub(super) fn close_replace(&self, apply: bool) {
        let (Some(view), Some(replace)) = (self.view.upgrade(), self.replace.upgrade()) else { return };
        if !replace.window().is_visible() || (apply && !replace.get_approved()) { return; }
        let mut state = self.replace_state.borrow_mut();
        if let Some(cancel) = state.cancel.take() { cancel.store(true, Ordering::Release); }
        let candidate = state.candidate.take();
        let from_menu = state.from_menu;
        state.targets.clear();
        drop(state);
        desktop_shell::hide_child_window(view.window(), replace.window());
        Self::clear_replace_preview(&replace);
        if let Some((batch, _)) = candidate.filter(|_| apply) {
            self.with_document(|document, view| {
                if document.lines == batch.before.lines && document.working_line_endings == batch.before.line_endings {
                    document.apply_entry_batch(view, batch);
                }
            });
        }
        if from_menu { view.invoke_focus_entry_tools(); }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn marked_replace_preserves_scope_order_and_unrelated_draft() {
        let mut doc = Document::new("needle\r\nNEEDLE\rneedle needle\n", Default::default());
        doc.lines[1] = "hidden NEEDLE".into();
        doc.marked.extend([0, 1, 2]);
        let (batch, lines, edits) = doc.plan_replacement(&[2, 0], "NEEDLE", "新", false).unwrap().unwrap();
        assert_eq!(lines, [2, 0]);
        assert_eq!(batch.after.lines, ["新", "hidden NEEDLE", "新 新", ""]);
        assert_eq!(batch.before.marked, [0, 1, 2].into_iter().collect());
        assert_eq!(batch.after.marked, [1].into_iter().collect());
        assert!(matches!(edits, TextChanges::Rows(rows) if rows.len() == 3 && rows[1] == (2, "hidden NEEDLE".into())));
        assert_eq!(doc.working_text(), "needle\r\nhidden NEEDLE\rneedle needle\n");
        assert!(doc.plan_replacement(&[2, 0], "NEEDLE", "新", true).unwrap().is_none());
        assert!(doc.plan_replacement(&[2], "needle", &"🧪".repeat(1025), true).is_err());
        doc.full_text_changed = true;
        let (_, _, edits) = doc.plan_replacement(&[0], "needle", "新", true).unwrap().unwrap();
        assert!(matches!(edits, TextChanges::Full(text) if text == "新\r\nhidden NEEDLE\rneedle needle\n"));
    }
}
