use super::{Editor, EntryBatch, TextChange, MAX_TEXT};
use crate::{desktop_shell, rule_source::TextChanges, rule_workspace::{Action, SourceOperation},
    submit, Command, RuleWordListEditorWindow, SearchWindow, WordListPasteWindow};
use slint::{winit_030::{winit::platform::windows::WindowExtWindows, WinitWindowAccessor},
    CloseRequestResponse, ComponentHandle, LogicalSize, SharedString};
use std::{collections::VecDeque, sync::{Arc, atomic::{AtomicBool, Ordering}}};

#[derive(Default)]
pub(super) struct State {
    revision: i32,
    input: SharedString,
    undo: VecDeque<TextChange>,
    redo: Vec<TextChange>,
    cancel: Option<Arc<AtomicBool>>,
    candidate: Option<(EntryBatch, usize)>,
}

impl State {
    fn accept_input(&mut self, paste: &WordListPasteWindow, input: SharedString) {
        self.input = input;
        self.candidate = None;
        paste.set_has_input(!is_blank(&self.input));
        paste.set_approved(false);
        paste.set_status("".into());
    }
}

pub(super) fn is_blank(text: &str) -> bool {
    text.chars().all(char::is_whitespace)
}

pub(crate) fn grouped_count(count: usize) -> String {
    if count < 1000 { count.to_string() } else { format!("{},{:03}", count / 1000, count % 1000) }
}

fn input_exceeds_limit(text: &str) -> bool {
    // The Windows text box counts each physical break as CRLF.
    let extra = text.bytes().filter(|&byte| byte == b'\r' || byte == b'\n').count()
        - 2 * text.match_indices("\r\n").count();
    text.encode_utf16().count() + extra > MAX_TEXT
}

impl Editor {
    pub(super) fn wire_paste(&self, main: &SearchWindow, view: &RuleWordListEditorWindow, paste: &WordListPasteWindow) {
        let _ = paste.window().has_winit_window();
        desktop_shell::track_window_icons(paste.window());
        let link = self.clone();
        view.on_open_paste(move || link.open_paste());
        let link = self.clone();
        paste.on_edit_input(move |input| link.edit_paste(input));
        let link = self.clone();
        paste.on_history(move |redo| link.replay_paste_edit(redo));
        let link = self.clone();
        paste.on_check(move || link.check_paste());
        let link = self.clone();
        paste.on_add(move || link.close_paste(true));
        let link = self.clone();
        paste.on_cancel(move || link.close_paste(false));
        let link = self.clone();
        paste.window().on_close_requested(move || {
            link.close_paste(false);
            CloseRequestResponse::KeepWindowShown
        });
        let link = self.clone();
        main.on_rule_source_paste_reply(move |revision, approved, message| link.paste_reply(revision, approved, message));
    }

    fn open_paste(&self) {
        let (Some(view), Some(paste)) = (self.view.upgrade(), self.paste.upgrade()) else { return };
        if paste.window().is_visible() || view.get_raw_mode() { return; }
        self.with_document(|_, _| {
            let state = &mut *self.paste_state.borrow_mut();
            state.input = SharedString::default();
            state.undo.clear();
            state.redo.clear();
            paste.set_ui_font(view.get_ui_font());
            paste.set_dark(view.get_dark());
            paste.set_input(state.input.clone());
            paste.set_status("".into());
            paste.set_checking(false);
            paste.set_has_input(false);
            paste.set_approved(false);
            let _ = paste.window().with_winit_window(|window| window.set_skip_taskbar(true));
            paste.window().set_size(LogicalSize::new(474., 268.));
            if let Err(error) = desktop_shell::show_window_owned_by_rounded(view.window(), view.window(), paste.window()) {
                view.set_status(format!("未打开粘贴窗口：{error}").into());
                return;
            }
            paste.invoke_focus_input();
        });
    }

    fn edit_paste(&self, input: SharedString) {
        let Some(paste) = self.paste.upgrade() else { return };
        let mut state = self.paste_state.borrow_mut();
        if input == state.input { return; }
        if paste.get_checking() || input_exceeds_limit(&input) {
            paste.set_input(state.input.clone());
            if !paste.get_checking() { paste.set_status("粘贴的文字过多，请分批添加。".into()); }
            return;
        }
        let change = TextChange::between(&state.input, &input, None, paste.get_input_cursor().max(0) as usize);
        if state.undo.len() == 100 { state.undo.pop_front(); }
        state.undo.push_back(change);
        state.redo.clear();
        state.accept_input(&paste, input);
    }

    fn replay_paste_edit(&self, redo: bool) {
        let Some(paste) = self.paste.upgrade().filter(|paste| paste.window().is_visible()) else { return };
        if paste.get_checking() { return; }
        let mut state = self.paste_state.borrow_mut();
        let change = if redo { state.redo.pop() } else { state.undo.pop_back() };
        let Some(change) = change else { return };
        let mut text = state.input.to_string();
        let Some(caret) = change.replay(&mut text, redo) else { return };
        if redo { state.undo.push_back(change); } else { state.redo.push(change); }
        let input: SharedString = text.into();
        state.accept_input(&paste, input.clone());
        paste.set_input(input);
        paste.invoke_focus_selection(caret as i32);
    }

    fn check_paste(&self) {
        let (Some(main), Some(view), Some(paste)) = (self.main.upgrade(), self.view.upgrade(), self.paste.upgrade()) else { return };
        if !paste.window().is_visible() || paste.get_checking() || !paste.get_has_input() { return; }
        paste.set_approved(false);
        let mut state = self.paste_state.borrow_mut();
        state.candidate = None;
        if view.get_legacy_gap_invalid() {
            paste.set_status("旧词距请输入 0 至 32768 之间的整数，或留空。".into());
            return;
        }
        if !main.get_ready() || main.get_busy() || main.get_index_running()
            || main.get_exit_preparing() || main.get_exit_pending() {
            paste.set_status("当前无法检查词表，请稍后重试。".into());
            return;
        }
        let document_state = self.state.borrow();
        let Some(document) = document_state.document.as_ref() else { return };
        let (batch, text, count) = match document.plan_appended_text(&state.input) {
            Ok(candidate) => candidate,
            Err(error) => {
                paste.set_status(error.to_string().into());
                return;
            }
        };
        state.revision = state.revision.wrapping_add(1);
        let cancel = Arc::new(AtomicBool::new(false));
        let operation = SourceOperation::CheckPaste { revision: state.revision, cancel: cancel.clone() };
        submit(&main, &self.sender, Command::Rules(Action::EditSource {
            changes: TextChanges::Full(text), settings: view.get_settings(), operation,
        }));
        if !main.get_busy() {
            paste.set_status("后台命令无法提交，请核对连接状态。".into());
            return;
        }
        state.cancel = Some(cancel);
        state.candidate = Some((batch, count));
        paste.set_checking(true);
        paste.set_status("正在检查整份词表…".into());
    }

    fn paste_reply(&self, revision: i32, approved: bool, message: SharedString) {
        let Some(paste) = self.paste.upgrade().filter(|paste| paste.window().is_visible()) else { return };
        let mut state = self.paste_state.borrow_mut();
        if state.revision != revision || state.cancel.take().is_none() { return; }
        paste.set_checking(false);
        if approved {
            if let Some((_, count)) = &state.candidate {
                paste.set_status(format!("将添加 {} 条。保存词表后生效。", grouped_count(*count)).into());
                paste.set_approved(true);
            }
        } else {
            state.candidate = None;
            paste.set_status(message);
        }
    }

    pub(super) fn close_paste(&self, add: bool) {
        let (Some(view), Some(paste)) = (self.view.upgrade(), self.paste.upgrade()) else { return };
        if !paste.window().is_visible() || (add && !paste.get_approved()) { return; }
        let mut state = self.paste_state.borrow_mut();
        if let Some(cancel) = state.cancel.take() { cancel.store(true, Ordering::Release); }
        let candidate = state.candidate.take();
        state.input = SharedString::default();
        state.undo.clear();
        state.redo.clear();
        drop(state);
        desktop_shell::hide_child_window(view.window(), paste.window());
        paste.set_input("".into());
        if let Some((batch, _)) = candidate.filter(|_| add) {
            self.with_document(|document, view| {
                view.set_filter("".into());
                document.apply_entry_batch(view, batch);
            });
        } else {
            view.invoke_focus_paste();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::WordListSourceSettings;

    #[test]
    fn bulk_append_keeps_mixed_breaks_blank_lines_and_original_draft() {
        let mut doc = super::super::Document::new("old\r\n\r\nlast\r", WordListSourceSettings::default());
        doc.lines[0] = "edited".into();
        doc.selected = Some(0);
        doc.marked.insert(2);
        let (batch, preview, count) = doc.plan_appended_text("\n \r\n新\n\n🧪").unwrap();
        assert_eq!(preview, "edited\r\n\r\nlast\r\r\n \r\n新\n\n🧪\r\n");
        assert_eq!(count, 2);
        assert_eq!(batch.after.selected, Some(5));
        assert_eq!(batch.after.marked, batch.before.marked);
        assert_eq!(doc.working_text(), "edited\r\n\r\nlast\r");
        assert!(doc.plan_appended_text(&"x\n".repeat(4097)).is_err());
        assert!(doc.plan_appended_text(&"x\n".repeat(4095)).is_err());
        assert!(doc.plan_appended_text(" \n\t").is_err());
        assert!(!input_exceeds_limit(&"\r\n".repeat(MAX_TEXT / 2)));
        assert!(input_exceeds_limit(&"\n".repeat(MAX_TEXT / 2 + 1)));
        assert!(input_exceeds_limit(&"🧪".repeat(MAX_TEXT / 2 + 1)));
    }

    #[test]
    fn paste_text_undo_restores_replaced_selection_in_one_step() {
        let previous = "首条\r\n\r\n中间🧪\r\n末条";
        let next = "首条\r\n第二条\r\n末条";
        let change = TextChange::between(previous, next, None, next.len());
        let mut input = next.to_owned();
        assert!(change.replay(&mut input, false).is_some());
        assert_eq!(input, previous);
        assert_eq!(change.replay(&mut input, true), Some(next.len()));
        assert_eq!(input, next);
    }
}
