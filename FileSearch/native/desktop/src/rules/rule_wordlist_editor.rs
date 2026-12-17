use crate::{desktop_shell, rule_source::TextChanges, rule_workspace::{Action, SourceOperation},
    submit, Command, RuleWordListEditorWindow, SearchWindow, WordListEditorIssue, WordListEditorOutcome,
    WordListEditorRow, WordListFindAction, WordListLocateWindow, WordListPasteWindow, WordListReplaceWindow,
    WordListExamplesWindow, WordListSelectionExportWindow, WordListSourceSettings};
use slint::{winit_030::{winit::{platform::windows::WindowExtWindows, window::WindowButtons}, WinitWindowAccessor},
    CloseRequestResponse, ComponentHandle, LogicalSize, Model, ModelRc, VecModel, Weak};
use std::{cell::RefCell, collections::{BTreeSet, VecDeque}, ops::Range, rc::Rc, sync::{Arc, mpsc, atomic::{AtomicBool, Ordering}}, time::Duration};
use windows::Win32::Globalization::{FIND_FROMEND, FIND_FROMSTART, FindStringOrdinal};

#[path = "wordlist_trial.rs"]
pub(crate) mod trial;
#[path = "wordlist_examples.rs"]
pub(crate) mod examples;
#[path = "wordlist_visual.rs"]
pub(crate) mod visual;
#[path = "wordlist_paste.rs"]
pub(super) mod paste;
#[path = "wordlist_entry_tools.rs"]
mod entry_tools;
pub(super) use entry_tools::compare_wordlist_text;
#[path = "wordlist_replace.rs"]
mod replace;
#[path = "wordlist_selection_export.rs"]
mod selection_export;
#[path = "wordlist_issues.rs"]
pub(crate) mod issue_navigation;

const MAX_ENTRIES: usize = 4096;
const MAX_TEXT: usize = 1024 * 1024;
const MAX_EXPRESSION: usize = 4096;

#[derive(Clone, Copy, PartialEq, Eq)]
enum TextTarget { Entry(usize), Full }

impl TextTarget {
    fn limit(self) -> usize { if self == Self::Full { MAX_TEXT } else { MAX_EXPRESSION } }
}

pub(super) struct TextChange {
    start: usize,
    removed: String,
    inserted: String,
    caret_before: usize,
    caret_after: usize,
}

impl TextChange {
    pub(super) fn stored_bytes(&self) -> usize { self.removed.len() + self.inserted.len() }
    pub(super) fn between(before: &str, after: &str, carets: Option<(usize, usize)>, caret_after: usize) -> Self {
        let start = before.chars().zip(after.chars()).take_while(|(a, b)| a == b).map(|(ch, _)| ch.len_utf8()).sum::<usize>();
        let suffix = before[start..].chars().rev().zip(after[start..].chars().rev())
            .take_while(|(a, b)| a == b).map(|(ch, _)| ch.len_utf8()).sum::<usize>();
        let (caret_before, caret_after) = carets.unwrap_or((start, caret_after));
        Self { start, removed: before[start..before.len() - suffix].into(), inserted: after[start..after.len() - suffix].into(),
            caret_before, caret_after }
    }

    pub(super) fn replay(&self, text: &mut String, redo: bool) -> Option<usize> {
        let (expected, replacement, caret) = if redo {
            (&self.removed, &self.inserted, self.caret_after)
        } else {
            (&self.inserted, &self.removed, self.caret_before)
        };
        let range = self.start..self.start + expected.len();
        if text.get(range.clone()) != Some(expected.as_str()) { return None; }
        text.replace_range(range, replacement);
        Some(caret)
    }
}

struct TextHistory {
    target: TextTarget,
    undo: VecDeque<TextChange>,
    redo: Vec<TextChange>,
}

struct TextSearch {
    text: Vec<u16>,
    needle: Vec<u16>,
    bytes: Vec<usize>,
    ignore_case: bool,
}

impl TextSearch {
    fn new(text: &str, needle: &str, ignore_case: bool) -> Self {
        let mut bytes = Vec::new();
        for (byte, ch) in text.char_indices() {
            bytes.push(byte);
            if ch.len_utf16() == 2 { bytes.push(usize::MAX); }
        }
        bytes.push(text.len());
        Self { text: text.encode_utf16().collect(), needle: needle.encode_utf16().collect(), bytes, ignore_case }
    }

    fn find_units(&self, scope: Range<usize>, backward: bool) -> Option<Range<usize>> {
        let source = self.text.get(scope.clone())?;
        if self.needle.is_empty() || self.needle.len() > source.len() { return None; }
        let direction = if backward { FIND_FROMEND } else { FIND_FROMSTART };
        let position = unsafe { FindStringOrdinal(direction, source, &self.needle, self.ignore_case) };
        let start = scope.start + usize::try_from(position).ok()?;
        Some(start..start + self.needle.len())
    }

    fn byte_range(&self, units: Range<usize>) -> Option<Range<usize>> {
        let start = *self.bytes.get(units.start)?;
        let end = *self.bytes.get(units.end)?;
        (start != usize::MAX && end != usize::MAX).then_some(start..end)
    }

    fn find(&self, text: &str, selection: Range<usize>, backward: bool) -> Option<Range<usize>> {
        let from = if backward { selection.start } else { selection.end };
        let units = text.get(..from)?.encode_utf16().count();
        let scope = if backward { 0..units } else { units..self.text.len() };
        self.find_units(scope, backward).or_else(|| self.find_units(0..self.text.len(), backward))
            .and_then(|range| self.byte_range(range))
    }

    fn all(&self) -> Vec<Range<usize>> {
        let mut ranges = Vec::new();
        let mut start = 0;
        while let Some(units) = self.find_units(start..self.text.len(), false) {
            start = units.end;
            if let Some(bytes) = self.byte_range(units) { ranges.push(bytes); }
        }
        ranges
    }
}

fn entry_position(current:usize,count:usize,step:i32,wrap:bool)->usize {
    if count==0{return 0;}
    if wrap { (current as i64 + i64::from(step)).rem_euclid(count as i64) as usize }
    else { current.saturating_add_signed(step as isize).min(count-1) }
}

#[test]
fn paging_two_entries_does_not_wrap_like_find_next(){
    assert_eq!(entry_position(4,5,2,false),4);
    assert_eq!(entry_position(0,5,-2,false),0);
    assert_eq!(entry_position(1,5,2,false),3);
    assert_eq!(entry_position(4,5,1,true),0);
    assert_eq!(entry_position(0,5,-1,true),4);
}

fn text_selection(view: &RuleWordListEditorWindow, text: &str) -> Range<usize> {
    let anchor = view.get_text_anchor().max(0) as usize;
    let cursor = view.get_text_cursor().max(0) as usize;
    let range = anchor.min(cursor)..anchor.max(cursor);
    if text.get(range.clone()).is_some() { range } else { 0..0 }
}

#[derive(Clone)]
struct EntryDraft {
    lines: Vec<String>,
    line_endings: Option<Vec<&'static str>>,
    full_text_changed: bool,
    selected: Option<usize>,
    marked: BTreeSet<usize>,
}

struct EntryBatch {
    before: EntryDraft,
    after: EntryDraft,
    changes_lines_in_place: bool,
}

struct Document {
    original: Vec<String>,
    original_line_endings: Vec<&'static str>,
    working_line_endings: Option<Vec<&'static str>>,
    original_settings: WordListSourceSettings,
    lines: Vec<String>,
    visible: Vec<usize>,
    mark_anchor: Option<usize>,
    selected: Option<usize>,
    marked: BTreeSet<usize>,
    full_text_changed: bool,
    sort: entry_tools::EntrySort,
    history: Option<TextHistory>,
    entry_undo: VecDeque<EntryBatch>,
    entry_redo: Vec<EntryBatch>,
}

impl Document {
    fn new(text: &str, original_settings: WordListSourceSettings) -> Self {
        let (lines, original_line_endings) = Self::split_with_endings(text);
        Self { original: lines.clone(), original_line_endings, working_line_endings: None, original_settings,
            lines, visible: Vec::new(), mark_anchor: None, selected: None, marked: BTreeSet::new(), full_text_changed: false, sort: Default::default(),
            history: None, entry_undo: VecDeque::new(), entry_redo: Vec::new() }
    }

    fn split_with_endings(mut remaining: &str) -> (Vec<String>, Vec<&'static str>) {
        let mut lines = Vec::new();
        let mut original_line_endings = Vec::new();
        while let Some(offset) = remaining.find(['\r', '\n']) {
            let ending = if remaining[offset..].starts_with("\r\n") { "\r\n" }
                else if remaining.as_bytes()[offset] == b'\r' { "\r" } else { "\n" };
            lines.push(remaining[..offset].to_owned());
            original_line_endings.push(ending);
            remaining = &remaining[offset + ending.len()..];
        }
        lines.push(remaining.to_owned());
        (lines, original_line_endings)
    }

    fn split(text: &str) -> Vec<String> {
        text.replace("\r\n", "\n").replace('\r', "\n").split('\n').map(str::to_owned).collect()
    }

    fn update_full_text(&mut self, text: &str) {
        let lines = Self::split(text);
        if self.lines == lines { return; }
        if self.lines.len() != lines.len() { self.working_line_endings = None; }
        self.selected = None;
        self.marked.clear();
        self.full_text_changed = self.original != lines;
        self.lines = lines;
    }

    fn changes(&self) -> TextChanges {
        if self.full_text_changed {
            return TextChanges::Full(self.working_text());
        }
        TextChanges::Rows(self.original.iter().zip(&self.lines).enumerate()
            .filter(|(_, (original, current))| original != current)
            .map(|(line, (_, current))| (line + 1, current.clone())).collect())
    }

    fn working_text(&self) -> String {
        self.text_for_lines(&self.lines)
    }

    fn text_for_lines(&self, lines: &[String]) -> String {
        let mut text = String::new();
        for (index, line) in lines.iter().enumerate() {
            text.push_str(line);
            if index + 1 < lines.len() { text.push_str(self.line_ending(index)); }
        }
        text
    }

    fn line_ending(&self, index: usize) -> &'static str {
        if let Some(endings) = &self.working_line_endings { return endings[index]; }
        if self.lines.len() == self.original.len() { return self.original_line_endings[index]; }
        "\n"
    }

    fn can_append_entry(&self) -> bool {
        (0..self.lines.len()).filter(|&index| self.has_entry(index)).count() < MAX_ENTRIES
    }

    fn plan_append(&self, expression: &str) -> crate::Result<EntryBatch> {
        if !self.can_append_entry() { return Err("词表最多包含 4,096 条。".into()); }
        if expression.trim().is_empty() || expression.contains(['\r', '\n', '\0']) || expression.encode_utf16().count() > MAX_EXPRESSION {
            return Err("请至少输入一条有效内容。".into());
        }
        self.plan_appended_text(expression).map(|(batch, _, _)| batch)
    }

    fn plan_appended_text(&self, pasted: &str) -> crate::Result<(EntryBatch, String, usize)> {
        let (additions, _) = Self::split_with_endings(pasted);
        if additions.iter().filter(|line| !line.is_empty()).count() > MAX_ENTRIES {
            return Err("粘贴的条目过多，请分批添加。".into());
        }
        let count = additions.iter().filter(|line| !paste::is_blank(line)).count();
        if count == 0 { return Err("请至少输入一条内容。".into()); }
        let mut text = self.working_text();
        let terminated = text.ends_with(['\r', '\n']);
        if text.ends_with('\r') && pasted.starts_with('\n') {
            text.push('\r');
        } else if !terminated && !text.is_empty() {
            text.push_str("\r\n");
        }
        text.push_str(pasted);
        if terminated && !pasted.ends_with(['\r', '\n']) { text.push_str("\r\n"); }
        if text.encode_utf16().count() > MAX_TEXT {
            return Err("编辑后的词表过大，请减少文字或条目后重试。".into());
        }
        let (lines, endings) = Self::split_with_endings(&text);
        if lines.iter().filter(|line| !line.is_empty()).count() > MAX_ENTRIES {
            return Err("编辑后的词表过大，请减少文字或条目后重试。".into());
        }
        let selected = lines.iter().enumerate().rev()
            .filter(|(_, line)| !paste::is_blank(line)).nth(count - 1).map(|(index, _)| index);
        let after = EntryDraft {
            lines, line_endings: Some(endings), full_text_changed: true, selected, marked: self.marked.clone(),
        };
        Ok((EntryBatch { before: self.entry_draft(), after, changes_lines_in_place: false }, text, count))
    }

    fn append_entry(&mut self, view: &RuleWordListEditorWindow, expression: &str) -> crate::Result<()> {
        let batch = self.plan_append(expression)?;
        view.set_filter("".into());
        self.apply_entry_batch(view, batch);
        Ok(())
    }

    fn apply_entry_batch(&mut self, view: &RuleWordListEditorWindow, batch: EntryBatch) {
        self.load_entry_draft(view, &batch.after, None);
        if self.entry_undo.len() == 12 { self.entry_undo.pop_front(); }
        self.entry_undo.push_back(batch);
        self.entry_redo.clear();
        self.publish_edit(view);
    }

    fn can_replay_entries(&self, redo: bool) -> bool {
        let draft = if redo { self.entry_redo.last().map(|batch| &batch.before) }
            else { self.entry_undo.back().map(|batch| &batch.after) };
        draft.is_some_and(|draft| self.lines == draft.lines && self.working_line_endings == draft.line_endings)
    }

    fn replay_entries(&mut self, view: &RuleWordListEditorWindow, redo: bool) {
        if !self.can_replay_entries(redo) { return; }
        let batch = if redo { self.entry_redo.pop().unwrap() } else { self.entry_undo.pop_back().unwrap() };
        let draft = if redo { &batch.after } else { &batch.before };
        let selection = batch.changes_lines_in_place.then(|| {
            let mut marks = self.marked.clone();
            for line in batch.before.marked.symmetric_difference(&batch.after.marked) {
                if draft.marked.contains(line) { marks.insert(*line); } else { marks.remove(line); }
            }
            (self.selected, marks)
        });
        self.load_entry_draft(view, draft, selection);
        if redo { self.entry_undo.push_back(batch); } else { self.entry_redo.push(batch); }
        self.publish_edit(view);
    }

    fn load_entry_draft(&mut self, view: &RuleWordListEditorWindow, draft: &EntryDraft,
        selection: Option<(Option<usize>, BTreeSet<usize>)>) {
        self.lines.clone_from(&draft.lines);
        self.working_line_endings.clone_from(&draft.line_endings);
        let (selected, marked) = selection.unwrap_or_else(|| (draft.selected, draft.marked.clone()));
        self.marked = marked;
        self.full_text_changed = draft.full_text_changed;
        self.history = None;
        let selection_changed = self.selected != selected;
        self.selected = selected;
        self.refresh_visible(view);
        if selection_changed { view.invoke_reset_expression_selection(); }
    }

    fn row(&self, index: usize) -> WordListEditorRow {
        WordListEditorRow { line: (index + 1) as i32, expression: self.lines[index].as_str().into(), marked: self.marked.contains(&index) }
    }

    fn has_entry(&self, index: usize) -> bool {
        !self.lines[index].is_empty() || (!self.full_text_changed && !self.original[index].is_empty())
    }

    fn refresh_visible(&mut self, view: &RuleWordListEditorWindow) {
        self.mark_anchor=None;
        let filter = view.get_filter().encode_utf16().collect::<Vec<_>>();
        let entries = self.lines.iter().enumerate().filter(|(index, _)| self.has_entry(*index));
        view.set_line_count(entries.clone().count() as i32);
        let issues=view.get_only_issues().then(||view.get_issues().iter().map(|row|row.line).collect::<BTreeSet<_>>());
        self.visible = entries.filter(|(index,line)|match &issues{
            Some(lines)=>lines.contains(&((*index+1) as i32)),
            None=>issue_navigation::matches_entry(*index,line,&filter),
        }).map(|(index, _)| index).collect();
        self.sort.apply(&mut self.visible, &self.lines);
        view.set_entry_sort_column(self.sort.column());
        view.set_entry_sort_descending(self.sort.descending());
        let rows = self.visible.iter().map(|&index| self.row(index)).collect::<Vec<_>>();
        view.set_rows(ModelRc::new(VecModel::from(rows)));
        self.publish_marks(view);
        let selected = self.selected.filter(|index| self.visible.contains(index)).or_else(|| self.visible.first().copied());
        self.select(selected, view);
    }

    fn select(&mut self, index: Option<usize>, view: &RuleWordListEditorWindow) {
        let changed_row = self.selected != index;
        if changed_row { self.history = None; }
        self.selected = index;
        view.set_selected_line(index.map_or(0, |index| (index + 1) as i32));
        view.set_expression(index.map_or("", |index| self.lines[index].as_str()).into());
        if changed_row { view.invoke_reset_expression_selection(); }
        if let Some(position) = self.visible.iter().position(|&line| Some(line) == index) {
            view.invoke_reveal_entry(position as i32);
        }
    }

    fn publish_edit(&mut self, view: &RuleWordListEditorWindow) {
        let edited_text = self.original != self.lines;
        let settings = view.get_settings();
        let edited_settings = settings != self.original_settings || view.get_legacy_gap_invalid();
        view.set_changed_draft(edited_text || edited_settings);
        view.set_entry_can_undo(self.can_replay_entries(false));
        view.set_entry_can_redo(self.can_replay_entries(true));
        self.clear_issues(view,true);
        if view.get_can_save() {
            let mut changes = Vec::new();
            if edited_text {
                changes.push(if self.full_text_changed { "全文已修改".into() }
                    else { format!("已修改 {} 行", self.original.iter().zip(&self.lines).filter(|(old, new)| old != new).count()) });
            }
            if settings.require_all != self.original_settings.require_all { changes.push("行关系已修改".into()); }
            if settings.count_matched_rows != self.original_settings.count_matched_rows { changes.push("计数方式已修改".into()); }
            if settings.normalize_quotes != self.original_settings.normalize_quotes { changes.push("引号设置已修改".into()); }
            if settings.legacy_profile != self.original_settings.legacy_profile { changes.push("相似方式已修改".into()); }
            if settings.legacy_gap != self.original_settings.legacy_gap || view.get_legacy_gap_invalid() { changes.push("旧词距已修改".into()); }
            if settings.legacy_length != self.original_settings.legacy_length { changes.push("长行设置已修改".into()); }
            view.set_status(changes.join(" · ").into());
        }
    }

    fn publish_marks(&self, view: &RuleWordListEditorWindow) {
        view.set_visible_marked(self.visible.iter().filter(|index| self.marked.contains(*index)).count() as i32);
        view.set_total_marked(self.marked.len() as i32);
    }

    fn mark_entry(&mut self,line:i32,marked:bool,shift:bool,view:&RuleWordListEditorWindow){
        let Some(end)=self.visible.iter().position(|&index|(index+1) as i32==line) else{return;};
        let start=if shift{
            self.mark_anchor.and_then(|anchor|self.visible.iter().position(|&i|i==anchor)).unwrap_or(end)
        }else{end};
        let model=view.get_rows();
        for position in start.min(end)..=start.max(end){
            let index=self.visible[position];
            let changed=if marked{self.marked.insert(index)}else{self.marked.remove(&index)};
            if changed{model.set_row_data(position,self.row(index));}
        }
        self.mark_anchor=Some(self.visible[end]);
        self.publish_marks(view);
    }

    fn toggle_visible_marks(&mut self, view: &RuleWordListEditorWindow) {
        self.mark_anchor=None;
        let mark = self.visible.iter().any(|index| !self.marked.contains(index));
        let model = view.get_rows();
        for (position, &index) in self.visible.iter().enumerate() {
            let changed = if mark { self.marked.insert(index) } else { self.marked.remove(&index) };
            if changed { model.set_row_data(position, self.row(index)); }
        }
        self.publish_marks(view);
    }

    fn focus_line(&mut self, index: usize, select_raw: bool, view: &RuleWordListEditorWindow) {
        if !view.get_raw_mode() && self.has_entry(index) {
            if !self.visible.contains(&index) {
                view.set_only_issues(false);
                view.set_filter("".into());
                self.refresh_visible(view);
            }
            self.select(Some(index), view);
            view.invoke_focus_expression();
            return;
        }
        if !view.get_raw_mode() {
            view.invoke_close_text_find(false);
            self.history = None;
            view.set_raw_text(self.lines.join("\n").into());
            view.set_raw_mode(true);
        }
        let offset = self.lines[..index].iter().map(|line| line.len() + 1).sum::<usize>();
        let end = if select_raw { offset + self.lines[index].len() } else { offset };
        view.invoke_focus_raw_line(offset as i32, end as i32);
    }

    fn update_row(&self, index: usize, view: &RuleWordListEditorWindow) {
        if let Some(position) = self.visible.iter().position(|&line| line == index) {
            view.get_rows().set_row_data(position, self.row(index));
        }
    }

    fn text_target(&self, view: &RuleWordListEditorWindow) -> Option<TextTarget> {
        if view.get_raw_mode() { Some(TextTarget::Full) } else { self.selected.map(TextTarget::Entry) }
    }

    fn text(&self, target: TextTarget) -> String {
        match target { TextTarget::Entry(index) => self.lines[index].clone(), TextTarget::Full => self.lines.join("\n") }
    }

    fn apply_text(&mut self, view: &RuleWordListEditorWindow, target: TextTarget, text: &str) {
        match target {
            TextTarget::Entry(index) => {
                self.lines[index] = text.to_owned();
                if view.get_expression().as_str() != text { view.set_expression(text.into()); }
                self.update_row(index, view);
            }
            TextTarget::Full => {
                self.update_full_text(text);
                if view.get_raw_text().as_str() != text { view.set_raw_text(text.into()); }
            }
        }
        self.publish_edit(view);
    }

    fn edit_text(&mut self, view: &RuleWordListEditorWindow, target: TextTarget, text: &str, carets: Option<(usize, usize)>) {
        let before = self.text(target);
        if before == text { return; }
        let change = TextChange::between(&before, text, carets, text_selection(view, text).end);
        if !self.history.as_ref().is_some_and(|history| history.target == target) {
            self.history = Some(TextHistory { target, undo: VecDeque::new(), redo: Vec::new() });
        }
        let history = self.history.as_mut().unwrap();
        history.undo.push_back(change);
        let undo_limit = if target == TextTarget::Full { 20 } else { 100 };
        if history.undo.len() > undo_limit { history.undo.pop_front(); }
        history.redo.clear();
        self.apply_text(view, target, text);
    }

    fn replay_text_edit(&mut self, view: &RuleWordListEditorWindow, redo: bool) {
        let Some(target) = self.text_target(view) else { return };
        let Some(history) = self.history.as_mut().filter(|history| history.target == target) else { return };
        let change = if redo { history.redo.pop() } else { history.undo.pop_back() };
        let Some(change) = change else { return };
        let mut text = self.text(target);
        let Some(caret) = change.replay(&mut text, redo) else { return };
        self.apply_text(view, target, &text);
        let history = self.history.as_mut().unwrap();
        if redo { history.undo.push_back(change); } else { history.redo.push(change); }
        view.invoke_focus_text_selection(caret as i32, caret as i32);
    }
}

#[derive(Default)]
struct Editing {
    document: Option<Document>,
    cancel_check: Option<Arc<AtomicBool>>,
    confirming: bool,
    save_unknown: bool,
    reading_legacy: bool,
    move_source: Option<usize>,
    tool_targets: Vec<usize>,
}

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct LegacySettings {
    pub(super) profile: Option<i32>,
    pub(super) near_gap: Option<i32>,
    pub(super) line_length: Option<i32>,
    pub(super) normalize_quotes: Option<bool>,
}

impl LegacySettings {
    pub(super) fn valid(&self) -> bool {
        self.profile.is_none_or(|value| (0..=2).contains(&value))
            && self.near_gap.is_none_or(|value| (0..=32768).contains(&value))
            && self.line_length.is_none_or(|value| matches!(value, 8192 | 20480))
    }
}

#[derive(Clone)]
struct Editor {
    main: Weak<SearchWindow>,
    view: Weak<RuleWordListEditorWindow>,
    locate: Weak<WordListLocateWindow>,
    paste: Weak<WordListPasteWindow>,
    paste_state: Rc<RefCell<paste::State>>,
    replace: Weak<WordListReplaceWindow>,
    replace_state: Rc<RefCell<replace::State>>,
    export: Weak<WordListSelectionExportWindow>,
    export_state: Rc<RefCell<selection_export::State>>,
    examples: Weak<WordListExamplesWindow>,
    examples_state: Rc<RefCell<examples::State>>,
    state: Rc<RefCell<Editing>>,
    trial: Rc<RefCell<trial::State>>,
    visual: Rc<RefCell<visual::State>>,
    sender: mpsc::SyncSender<Command>,
}

impl Editor {
    fn open(&self, caption: slint::SharedString, text: &str, name_source: bool, settings: WordListSourceSettings, subject: slint::SharedString, sources: crate::WordListTrialSources) {
        let (Some(main), Some(view)) = (self.main.upgrade(), self.view.upgrade()) else { return };
        if main.get_section() != 2 || main.get_owned_dialog_open() || main.get_exit_pending() || main.get_exit_preparing() { return; }
        let mut document = Document::new(text, settings.clone());
        view.set_ui_font(main.get_ui_font());
        view.set_dark(main.get_dark());
        view.set_name_source(name_source);
        view.set_trial_subject(subject);
        view.set_trial_sources(sources);
        self.reset_trial();
        self.reset_visual();
        view.set_caption(caption);
        view.set_filter("".into());
        view.set_raw_text("".into());
        view.set_raw_mode(false);
        view.invoke_close_text_find(false);
        view.set_show_replacement(false);
        view.set_find_case(false);
        view.set_find_text("".into());
        view.set_replacement_text("".into());
        view.set_status("".into());
        view.set_legacy_read_status("".into());
        view.set_legacy_gap_text(if settings.legacy_gap < 0 { "".into() } else { settings.legacy_gap.to_string().into() });
        view.set_legacy_gap_invalid(false);
        view.set_settings(settings);
        view.set_settings_expanded(false);
        view.set_entries_expanded(false);
        issue_navigation::show(&view,Default::default());
        view.set_changed_draft(false);
        view.set_entry_can_undo(false);
        view.set_entry_can_redo(false);
        view.set_busy(false);
        view.set_checking(false);
        view.set_can_save(true);
        document.refresh_visible(&view);
        *self.state.borrow_mut() = Editing { document: Some(document), ..Editing::default() };
        view.window().set_size(LogicalSize::new(864., 581.));
        let _ = view.window().with_winit_window(|window| window.set_skip_taskbar(true));
        main.set_owned_dialog_open(true);
        if let Err(error) = desktop_shell::show_owned_window(&main, view.window()) {
            *self.state.borrow_mut() = Editing::default();
            main.set_owned_dialog_open(false);
            main.set_status(format!("未打开词表编辑窗口：{error}").into());
            return;
        }
        view.invoke_focus_entry_filter();
    }

    fn with_document(&self, edit: impl FnOnce(&mut Document, &RuleWordListEditorWindow)) {
        let Some(view) = self.view.upgrade() else { return };
        if view.get_busy() || view.get_trial_open() || view.get_visual_open() || view.get_visual_waiting()
            || !view.window().is_visible() || self.state.borrow().confirming { return; }
        if let Some(document) = self.state.borrow_mut().document.as_mut() { edit(document, &view); }
    }

    fn validate_legacy_gap(&self, view: &RuleWordListEditorWindow) -> bool {
        if !view.get_legacy_gap_invalid() { return true; }
        view.set_status("旧词距请输入 0 至 32768 之间的整数，或留空。".into());
        view.invoke_focus_legacy_gap();
        false
    }

    fn read_legacy_file(&self, path: &str) {
        let (Some(main), Some(view)) = (self.main.upgrade(), self.view.upgrade()) else { return };
        if !main.get_ready() || main.get_busy() || main.get_exit_pending() || main.get_exit_preparing()
            || !view.window().is_visible() || view.get_busy() || view.get_trial_open() || view.get_visual_open()
            || view.get_visual_waiting() || self.state.borrow().document.is_none() { return; }
        view.set_busy(true);
        self.state.borrow_mut().reading_legacy = true;
        submit(&main, &self.sender, Command::Rules(Action::ReadLegacySourceSettings(path.into())));
        if !main.get_busy() {
            self.state.borrow_mut().reading_legacy = false;
            view.set_busy(false);
            view.set_status("后台命令无法提交，请核对连接状态。".into());
        }
    }

    fn legacy_reply(&self, reply: &str, error: &str) {
        let Some(view) = self.view.upgrade() else { return };
        let mut state = self.state.borrow_mut();
        if !std::mem::take(&mut state.reading_legacy) || !view.window().is_visible() { return; }
        let Some(document) = state.document.as_mut() else { return };
        view.set_busy(false);
        view.invoke_focus_read_legacy();
        let name = view.get_name_source();
        let read = serde_json::from_str::<LegacySettings>(reply).ok().filter(LegacySettings::valid);
        let Some(read) = read else {
            if name {
                view.set_status("无法读取引号设置，请检查文件。".into());
            } else {
                let message = match error {
                    "此相似设置暂不支持，请保留原词表。" | "未找到可确认的相似设置。" => error,
                    _ => "无法读取相似设置，请检查文件。",
                };
                view.set_legacy_read_status(format!("{message} 其他匹配设置未更改，请核对。").into());
            }
            return;
        };
        let mut settings = view.get_settings();
        if name {
            let Some(quotes) = read.normalize_quotes else {
                view.set_status("未找到可确认的引号设置，请手动选择。".into());
                return;
            };
            settings.normalize_quotes = quotes;
            view.set_settings(settings);
            document.publish_edit(&view);
            view.set_status(if quotes == document.original_settings.normalize_quotes {
                "已读取引号设置，与原设置一致。".into()
            } else { "已读取引号设置，请核对后保存。".into() });
            return;
        }
        if !settings.legacy_options_visible { return; }
        let mut missing = Vec::new();
        if let Some(profile) = read.profile { settings.legacy_profile = profile; }
        else { missing.push("相似方式"); }
        if let Some(gap) = read.near_gap {
            settings.legacy_gap = gap;
            view.set_legacy_gap_text(gap.to_string().into());
            view.set_legacy_gap_invalid(false);
        } else { missing.push("词距"); }
        if settings.legacy_length_visible {
            if let Some(length) = read.line_length { settings.legacy_length = length; }
            else { missing.push("长行设置"); }
        }
        if let Some(quotes) = read.normalize_quotes { settings.normalize_quotes = quotes; }
        else { missing.push("引号设置"); }
        view.set_settings(settings.clone());
        document.publish_edit(&view);
        view.set_legacy_read_status(if missing.is_empty() {
            if settings.legacy_length_visible { "已读取旧设置".into() } else { "已读取相似方式、词距和引号设置".into() }
        } else { format!("{}请手动确认", missing.join("、")).into() });
    }

    fn submit(&self, save: bool) {
        let (Some(main), Some(view)) = (self.main.upgrade(), self.view.upgrade()) else { return };
        if view.get_busy() || view.get_trial_open() || view.get_visual_open() || view.get_visual_waiting()
            || !view.get_changed_draft() || !main.get_ready() || main.get_busy()
            || (save && !view.get_can_save()) || !view.window().is_visible() { return; }
        if !self.validate_legacy_gap(&view) { return; }
        let mut state = self.state.borrow_mut();
        let Some(document) = state.document.as_mut() else { return };
        let changes = document.changes();
        document.clear_issues(&view,false);
        let operation = if save { SourceOperation::Save } else {
            let cancel = Arc::new(AtomicBool::new(false));
            state.cancel_check = Some(cancel.clone());
            SourceOperation::Check(cancel)
        };
        view.set_busy(true);
        view.set_checking(!save);
        view.set_status(if save { "正在检查并保存…" } else { "正在检查词表修改…" }.into());
        submit(&main, &self.sender, Command::Rules(Action::EditSource { changes, settings: view.get_settings(), operation }));
        if !main.get_busy() {
            state.cancel_check = None;
            view.set_busy(false);
            view.set_checking(false);
            view.set_status("后台命令无法提交，请核对连接状态。".into());
        }
    }

    fn hide(&self) {
        let (Some(main), Some(view)) = (self.main.upgrade(), self.view.upgrade()) else { return };
        self.close_paste(false);
        self.close_replace(false);
        self.cancel_trial();
        self.reset_visual();
        desktop_shell::hide_owned_window(&main, view.window());
        *self.state.borrow_mut() = Editing::default();
        view.set_rows(ModelRc::default());
        view.set_expression("".into());
        view.set_raw_text("".into());
        main.set_owned_dialog_open(false);
        main.set_rule_source_return(main.get_rule_source_route());
        crate::finish_deferred_session_notice(&main);
    }

    fn open_locate(&self) {
        self.open_source_line(None);
    }

    fn open_source_line(&self, move_source: Option<usize>) {
        let (Some(view), Some(locate)) = (self.view.upgrade(), self.locate.upgrade()) else { return };
        if !view.window().is_visible() || view.get_busy() || locate.window().is_visible() { return; }
        locate.set_ui_font(view.get_ui_font());
        locate.set_dark(view.get_dark());
        locate.set_moving(move_source.is_some());
        locate.set_prompt(move_source.map_or_else(|| "输入要查看的源行号。".into(),
            |source| format!("将第 {} 行移到一个已有条目的源行。", paste::grouped_count(source + 1)).into()));
        self.state.borrow_mut().move_source = move_source;
        locate.set_source_line("".into());
        locate.set_error("".into());
        let _ = locate.window().with_winit_window(|window| {
            window.set_resizable(false);
            window.set_enabled_buttons(WindowButtons::CLOSE);
            window.set_skip_taskbar(true);
        });
        if let Err(error) = desktop_shell::show_window_owned_by(view.window(), view.window(), locate.window()) {
            self.state.borrow_mut().move_source = None;
            view.set_status(format!("未打开定位窗口：{error}").into());
            return;
        }
        locate.invoke_focus_input();
    }

    fn finish_locate(&self, accept: bool) {
        let (Some(view), Some(locate)) = (self.view.upgrade(), self.locate.upgrade()) else { return };
        if !locate.window().is_visible() { return; }
        if !accept {
            desktop_shell::hide_child_window(view.window(), locate.window());
            if self.state.borrow_mut().move_source.take().is_some() { view.invoke_focus_entry_tools(); }
            else { view.invoke_focus_locate(); }
            return;
        }
        let mut state = self.state.borrow_mut();
        let moving = state.move_source;
        let Some(document) = state.document.as_mut() else { return };
        let line = locate.get_source_line().trim().parse::<usize>().ok()
            .and_then(|line| line.checked_sub(1)).filter(|&index| index < document.lines.len()
                && (moving.is_none() || document.has_entry(index)));
        let Some(index) = line else {
            locate.set_error(if moving.is_some() { "请输入表格中已有条目的源行号。" }
                else { "词表中没有这一行。" }.into());
            locate.invoke_focus_input();
            return;
        };
        desktop_shell::hide_child_window(view.window(), locate.window());
        if let Some(source) = moving {
            if document.selected == Some(source) && document.can_move(&view) { document.move_entry_to(source, index, &view); }
            state.move_source = None;
            view.invoke_focus_entry_tools();
        } else {
            document.focus_line(index, false, &view);
        }
    }

    fn open_text_find(&self, replace: bool) {
        self.with_document(|document, view| {
            let Some(target) = document.text_target(view) else { return };
            let text = document.text(target);
            let selected = &text[text_selection(view, &text)];
            if !selected.is_empty() && !selected.contains(['\r', '\n', '\0']) && selected.encode_utf16().count() <= MAX_EXPRESSION {
                view.set_find_text(selected.into());
            }
            view.set_find_status("".into());
            view.set_show_replacement(replace);
            view.set_find_open(true);
            view.invoke_focus_text_find();
        });
    }

    fn text_find(&self, action: WordListFindAction) {
        use WordListFindAction::{Previous, Replace, ReplaceAll};
        let mut pending = None;
        self.with_document(|document, view| {
            if !view.get_find_open() { return; }
            let Some(target) = document.text_target(view) else { return };
            let text = document.text(target);
            let selected = text_selection(view, &text);
            let needle = view.get_find_text();
            if needle.is_empty() || needle.contains(['\r', '\n', '\0']) || needle.encode_utf16().count() > MAX_EXPRESSION {
                view.set_find_status("请输入一行要查找的文字。".into());
                return;
            }
            let replacement = view.get_replacement_text();
            let replacing = matches!(action, Replace | ReplaceAll);
            if replacing && (replacement.contains(['\r', '\n', '\0']) || replacement.encode_utf16().count() > MAX_EXPRESSION) {
                view.set_find_status("替换文字须在一行内。".into());
                return;
            }
            let ignore_case = !view.get_find_case();
            let search = TextSearch::new(&text, &needle, ignore_case);
            let selected_matches = action == Replace && search.find_units(0..text[..selected.end].encode_utf16().count(), true)
                .and_then(|range| search.byte_range(range)) == Some(selected.clone());
            if action != ReplaceAll && !selected_matches {
                if let Some(found) = search.find(&text, selected, action == Previous) {
                    view.set_find_status("".into());
                    view.invoke_focus_text_selection(found.start as i32, found.end as i32);
                } else {
                    view.set_find_status("没有找到。".into());
                }
                return;
            }
            let matches = if selected_matches { vec![selected] } else { search.all() };
            if matches.is_empty() {
                view.set_find_status("没有找到。".into());
                return;
            }
            let new_utf16 = search.text.len() - search.needle.len() * matches.len() + replacement.encode_utf16().count() * matches.len();
            if new_utf16 > target.limit() {
                view.set_find_status("替换后文字过长。".into());
                return;
            }
            let mut updated = String::new();
            let mut cursor = 0;
            for range in &matches {
                updated.push_str(&text[cursor..range.start]);
                updated.push_str(&replacement);
                cursor = range.end;
            }
            updated.push_str(&text[cursor..]);
            if action == ReplaceAll {
                pending = Some((target, text, updated, matches.len()));
            } else {
                let start = matches[0].start;
                let end = start + replacement.len();
                document.edit_text(view, target, &updated, Some((start, end)));
                view.invoke_focus_text_selection(end as i32, end as i32);
                view.set_find_status("已替换一处。".into());
            }
        });
        if let Some((target, original, updated, count)) = pending {
            self.confirm_replacement(target, original, updated, count);
        }
    }

    fn confirm_replacement(&self, target: TextTarget, original: String, updated: String, count: usize) {
        self.state.borrow_mut().confirming = true;
        let link = self.clone();
        slint::Timer::single_shot(Duration::from_millis(20), move || {
            let Some(view) = link.view.upgrade() else { return };
            let scope = if target == TextTarget::Full { "全文" } else { "当前条目" };
            let confirm = desktop_shell::confirm_with_default_no(view.window(), "确认全部替换", &format!("将替换{scope}的 {count} 处文字。继续？"));
            link.state.borrow_mut().confirming = false;
            match confirm {
                Ok(true) => link.with_document(|document, view| {
                    if document.text_target(view) != Some(target) || document.text(target) != original { return; }
                    document.edit_text(view, target, &updated, Some((0, updated.len())));
                    view.invoke_focus_text_selection(updated.len() as i32, updated.len() as i32);
                    view.set_find_status(format!("已替换 {count} 处。").into());
                }),
                Ok(false) => {},
                Err(error) => view.set_find_status(error.to_string().into()),
            }
        });
    }

    fn close(&self) {
        let Some(view) = self.view.upgrade() else { return };
        if !view.window().is_visible() { return; }
        if view.get_trial_open() { self.leave_trial(); return; }
        if view.get_visual_open() || view.get_visual_waiting() { self.leave_visual(); return; }
        let mut state = self.state.borrow_mut();
        if let Some(cancel) = state.cancel_check.as_ref() { cancel.store(true, Ordering::Release); return; }
        if view.get_busy() || state.confirming { return; }
        if view.get_changed_draft() || state.save_unknown {
            state.confirming = true;
            let link = self.clone();
            slint::Timer::single_shot(Duration::from_millis(20), move || {
                let Some(view) = link.view.upgrade() else { return };
                let message = if link.state.borrow().save_unknown {
                    "保存结果未确认。请先复制需要保留的修改，关闭后重新打开软件核对词表。确定关闭？"
                } else { "还有未保存的词表修改。放弃修改并关闭？" };
                let answer = desktop_shell::confirm_wordlist_close(view.window(), message);
                link.state.borrow_mut().confirming = false;
                match answer {
                    Ok(true) => link.discard(),
                    Ok(false) => {},
                    Err(error) => view.set_status(error.to_string().into()),
                }
            });
        } else {
            drop(state);
            self.discard();
        }
    }

    fn discard(&self) {
        let (Some(main), Some(view)) = (self.main.upgrade(), self.view.upgrade()) else { return };
        view.set_busy(true);
        submit(&main, &self.sender, Command::Rules(Action::CancelSource));
        if !main.get_busy() { self.hide(); }
    }

    fn reply(&self, outcome: WordListEditorOutcome, message: slint::SharedString, issues: ModelRc<WordListEditorIssue>) {
        use WordListEditorOutcome as Outcome;
        let Some(view) = self.view.upgrade() else { return };
        if !view.window().is_visible() { return; }
        if matches!(outcome, Outcome::Closed | Outcome::Saved) { self.hide(); return; }
        let mut state = self.state.borrow_mut();
        state.cancel_check = None;
        if matches!(outcome, Outcome::Unknown | Outcome::Stale) { view.set_can_save(false); }
        state.save_unknown |= outcome == Outcome::Unknown;
        view.set_status(if state.save_unknown && outcome == Outcome::Checked {
            "检查通过，但上次保存结果仍未确认。请关闭后重新打开软件核对词表。".into()
        } else { message });
        view.set_busy(false);
        view.set_checking(false);
        let has_issues = issues.row_count() > 0;
        issue_navigation::show(&view,issues);
        if has_issues { view.invoke_focus_issues(); }
    }
}

pub(super) fn wire(main: &SearchWindow, view: &RuleWordListEditorWindow, locate: &WordListLocateWindow,
    paste: &WordListPasteWindow, replace: &WordListReplaceWindow, export: &WordListSelectionExportWindow,
    examples: &WordListExamplesWindow, sender: &mpsc::SyncSender<Command>) {
    let _ = view.window().has_winit_window();
    desktop_shell::track_window_icons(view.window());
    let _ = locate.window().has_winit_window();
    desktop_shell::track_window_icons(locate.window());
    let link = Editor { main: main.as_weak(), view: view.as_weak(), locate: locate.as_weak(), paste: paste.as_weak(),
        replace: replace.as_weak(), replace_state: Rc::default(), state: Rc::default(),
        export: export.as_weak(), export_state: Rc::default(), examples: examples.as_weak(), examples_state: Rc::default(),
        paste_state: Rc::default(), trial: Rc::default(), visual: Rc::default(), sender: sender.clone() };
    link.wire_paste(main, view, paste);
    link.wire_replace(main, view, replace);
    link.wire_selection_export(main);
    link.wire_examples(main, examples);
    let action = link.clone();
    view.on_open_trial_examples(move || action.open_examples());
    let action = link.clone();
    main.on_show_rule_source(move |caption, text, name, settings, subject, sources| action.open(caption, &text, name, settings, subject, sources));
    let action = link.clone();
    main.on_rule_source_trial_reply(move |revision, result| action.trial_reply(revision, result));
    let action = link.clone();
    main.on_rule_source_trial_file_reply(move |revision, loaded, positive, negative, status| {
        action.trial_example_reply(revision, loaded, positive, negative, &status);
    });
    let action = link.clone();
    main.on_rule_source_visual_reply(move |revision, reply, error| {
        let result = if error.is_empty() { serde_json::from_str(&reply).map_err(Into::into) }
            else { Err(error.to_string().into()) };
        action.visual_reply(revision, result);
    });
    let action = link.clone();
    main.on_rule_source_legacy_reply(move |reply, error| action.legacy_reply(&reply, &error));
    let action = link.clone();
    view.on_legacy_file_selected(move |path| action.read_legacy_file(&path));
    let action = link.clone();
    view.on_open_visual(move |adding| action.open_visual(adding));
    let action = link.clone();
    view.on_replay_entry_edit(move |redo| action.with_document(|document, view| document.replay_entries(view, redo)));
    let action = link.clone();
    view.on_leave_visual(move || action.leave_visual());
    let action = link.clone();
    view.on_select_visual(move |index, toggle| action.select_visual(index, toggle));
    let action = link.clone();
    view.on_visual_direction(move |right| action.move_visual_selection(right));
    let action = link.clone();
    view.on_resize_visual(move || action.refresh_visual_tools());
    let action = link.clone();
    view.on_visual_action(move |operation| action.visual_action(operation));
    let action = link.clone();
    view.on_visual_relation(move |index| action.visual_relation(index));
    let action = link.clone();
    view.on_edit_visual(move |field, value| action.edit_visual(field, &value));
    let action = link.clone();
    view.on_edit_visual_pattern(move |operation, row, value| action.edit_visual_pattern(operation, row, &value));
    let action = link.clone();
    view.on_apply_visual(move || action.apply_visual());
    let action = link.clone();
    view.on_explain_row(move || action.queue_trial(false, false));
    let action = link.clone();
    view.on_open_trial(move || action.open_trial());
    let action = link.clone();
    view.on_verify_trial(move |include_empty| action.queue_trial(true, include_empty));
    let action = link.clone();
    view.on_choose_trial_example_file(move |save| action.choose_trial_example_file(save));
    let action = link.clone();
    view.on_trial_example_file_selected(move |path, error| action.trial_example_path(&path, &error));
    let action = link.clone();
    view.on_leave_trial(move || action.leave_trial());
    let action = link.clone();
    main.on_rule_source_reply(move |outcome, message, issues| action.reply(outcome, message, issues));
    let action = link.clone();
    view.on_filter_entries(move |_| action.with_document(|document, view| document.refresh_visible(view)));
    let action = link.clone();
    view.on_select_entry(move |line| action.with_document(|document, view| {
        if let Some(index) = document.visible.iter().copied().find(|&index| (index + 1) as i32 == line) {
            document.select(Some(index), view);
        }
    }));
    let action = link.clone();
    view.on_step_entry(move |direction, wrap| action.with_document(|document, view| {
        if document.visible.is_empty() { return; }
        let next = document.visible.iter().position(|&index|Some(index)==document.selected)
            .map(|position|entry_position(position,document.visible.len(),direction,wrap))
            .unwrap_or_else(||if direction<0{document.visible.len()-1}else{0});
        document.select(Some(document.visible[next]), view);
    }));
    let action = link.clone();
    view.on_mark_entry(move |line, marked| action.with_document(|document, view| {
        use windows::Win32::UI::Input::KeyboardAndMouse::{GetKeyState,VK_SHIFT};
        // Read the modifier associated with this UI thread's current input event.
        let shift=unsafe{GetKeyState(i32::from(VK_SHIFT.0))}<0;
        document.mark_entry(line,marked,shift,view);
    }));
    let action = link.clone();
    view.on_toggle_visible_marks(move || action.with_document(|document, view| document.toggle_visible_marks(view)));
    let action = link.clone();
    view.on_prepare_entry_tools(move || action.prepare_entry_tools());
    let action = link.clone();
    view.on_entry_tool(move |tool| action.entry_tool(tool));
    let action = link.clone();
    view.on_change_setting(move |field, checked| action.with_document(|document, view| {
        let mut settings = view.get_settings();
        match field {
            0 => settings.require_all = checked,
            1 => settings.count_matched_rows = checked,
            2 => settings.normalize_quotes = checked,
            _ => return,
        }
        view.set_settings(settings);
        document.publish_edit(view);
    }));
    let action = link.clone();
    view.on_change_legacy_selection(move |length, index| action.with_document(|document, view| {
        let mut settings = view.get_settings();
        if view.get_name_source() || !settings.legacy_options_visible { return; }
        if length {
            let Some(&value) = [-1, 8192, 20480].get(index as usize) else { return };
            if !settings.legacy_length_visible { return; }
            settings.legacy_length = value;
        } else {
            if !(0..=3).contains(&index) { return; }
            settings.legacy_profile = index - 1;
            view.set_legacy_read_status("".into());
        }
        view.set_settings(settings);
        document.publish_edit(view);
    }));
    let action = link.clone();
    view.on_change_legacy_gap(move |input| action.with_document(|document, view| {
        let mut settings = view.get_settings();
        if view.get_name_source() || !settings.legacy_options_visible { return; }
        let text = input.trim();
        let gap = if text.is_empty() { Some(-1) } else if text.bytes().all(|byte| byte.is_ascii_digit()) {
            text.parse::<i32>().ok().filter(|value| (0..=32768).contains(value))
        } else { None };
        view.set_legacy_gap_invalid(gap.is_none());
        if let Some(value) = gap {
            settings.legacy_gap = value;
            view.set_settings(settings);
        }
        document.publish_edit(view);
    }));
    let action = link.clone();
    view.on_edit_entry(move |text| action.with_document(|document, view| {
        let Some(index) = document.selected else { return };
        if text.contains(['\r', '\n', '\0']) || text.encode_utf16().count() > MAX_EXPRESSION {
            view.set_expression(document.lines[index].as_str().into());
            view.set_status("每个条目须为单行，最多 4096 个 UTF-16 代码单元。可在「编辑全文」中粘贴多行。".into());
            return;
        }
        document.edit_text(view, TextTarget::Entry(index), &text, None);
    }));
    let action = link.clone();
    view.on_edit_raw(move |text| action.with_document(|document, view| {
        if text.contains('\0') || text.encode_utf16().count() > MAX_TEXT {
            view.set_raw_text(document.lines.join("\n").into());
            view.set_status("词表原文过长或含无效字符。".into());
            return;
        }
        if text.contains('\r') {
            let caret = text_selection(view, &text).end;
            let normalized = text.replace("\r\n", "\n").replace('\r', "\n");
            let normalized_caret = text[..caret].replace("\r\n", "\n").len();
            document.edit_text(view, TextTarget::Full, &normalized, None);
            view.set_raw_text(normalized.into());
            view.invoke_focus_text_selection(normalized_caret as i32, normalized_caret as i32);
        } else {
            document.edit_text(view, TextTarget::Full, &text, None);
        }
    }));
    let action = link.clone();
    view.on_switch_view(move |raw| action.with_document(|document, view| {
        if !raw && document.lines.iter().filter(|line| !line.is_empty()).count() > MAX_ENTRIES {
            view.set_status("条目超过 4096 条，请在全文中减少后再切换。".into());
            return;
        }
        view.invoke_close_text_find(false);
        document.history = None;
        if raw {
            view.set_raw_text(document.lines.join("\n").into());
            view.invoke_reset_raw_selection();
        }
        else { document.refresh_visible(view); }
        view.set_raw_mode(raw);
        view.invoke_focus_view();
    }));
    let action = link.clone();
    view.on_open_text_find(move |replace| action.open_text_find(replace));
    let action = link.clone();
    view.on_run_text_find(move |operation| action.text_find(operation));
    let action = link.clone();
    view.on_edit_history(move |redo| action.with_document(|document, view| document.replay_text_edit(view, redo)));
    let action = link.clone();
    view.on_select_issue(move |index| action.with_document(|document, view|document.locate_issue(index,view)));
    let action = link.clone();
    view.on_locate_line(move || action.open_locate());
    let action = link.clone();
    locate.on_locate(move || action.finish_locate(true));
    let action = link.clone();
    locate.on_cancel(move || action.finish_locate(false));
    let action = link.clone();
    locate.window().on_close_requested(move || { action.finish_locate(false); CloseRequestResponse::KeepWindowShown });
    let action = link.clone();
    view.on_check(move || action.submit(false));
    let action = link.clone();
    view.on_save(move || action.submit(true));
    let action = link.clone();
    view.on_request_close(move || action.close());
    view.window().on_close_requested(move || { link.close(); CloseRequestResponse::KeepWindowShown });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn legacy_file_settings_allow_partial_values_and_reject_invalid_ranges() {
        let valid=|value:serde_json::Value| serde_json::from_value::<super::LegacySettings>(value)
            .is_ok_and(|settings|settings.valid());
        assert!(valid(serde_json::json!({"nearGap":0,"normalizeQuotes":false})));
        assert!(valid(serde_json::json!({"profile":2,"nearGap":32768,"lineLength":20480})));
        for bad in [serde_json::json!({"profile":3}),serde_json::json!({"nearGap":-1}),
            serde_json::json!({"nearGap":32769}),serde_json::json!({"lineLength":8193}),
            serde_json::json!({"normalizeQuotes":"false"})] {
            assert!(!valid(bad));
        }
    }
    #[test]
    fn text_search_wraps_and_preserves_unicode_edit_boundaries() {
        let text = "前🧪Béta\na🧪BÉTA后";
        let search = TextSearch::new(text, "béta", true);
        let occurrences = search.all();
        assert_eq!(occurrences.iter().map(|range| &text[range.clone()]).collect::<Vec<_>>(), ["Béta", "BÉTA"]);
        assert_eq!(search.find(text, occurrences[1].clone(), false), Some(occurrences[0].clone()));
        assert_eq!(search.find(text, occurrences[0].clone(), true), Some(occurrences[1].clone()));
        assert!(TextSearch::new(text, "béta", false).all().is_empty());
        let change = TextChange::between("甲🧪乙", "甲换乙", None, 6);
        assert_eq!((change.start, change.removed.as_str(), change.inserted.as_str()), (3, "🧪", "换"));
    }

    #[test]
    fn selected_rows_keep_source_line_numbers_and_raw_edits_use_full_document() {
        let mut doc = Document::new("first\r\n\r\n重复\n重复\r", WordListSourceSettings::default());
        assert_eq!(doc.lines, ["first", "", "重复", "重复", ""]);
        doc.lines[3] = "changed".into();
        assert!(matches!(doc.changes(), TextChanges::Rows(rows) if rows == [(4, "changed".into())]));
        doc.update_full_text("first\n\nadded\n重复\nchanged\n");
        assert!(matches!(doc.changes(), TextChanges::Full(text) if text == "first\n\nadded\n重复\nchanged\n"));
        doc.update_full_text("first\n\n用词\n重复\n");
        assert!(matches!(doc.changes(), TextChanges::Full(text) if text == "first\r\n\r\n用词\n重复\r"));
    }

    #[test]
    fn append_preserves_existing_endings_and_the_original_draft() {
        let mut doc = Document::new("first\r\n\r\nsecond\nthird\r", WordListSourceSettings::default());
        doc.lines[2] = "edited".into();
        doc.selected = Some(2);
        doc.marked.insert(3);
        let batch = doc.plan_append("\"added\"").unwrap();
        assert_eq!(batch.before.selected, Some(2));
        assert_eq!(batch.after.selected, Some(4));
        assert_eq!(batch.after.marked, BTreeSet::from([3]));
        doc.lines = batch.after.lines;
        doc.working_line_endings = batch.after.line_endings;
        doc.full_text_changed = batch.after.full_text_changed;
        assert!(matches!(doc.changes(), TextChanges::Full(text) if text == "first\r\n\r\nedited\nthird\r\"added\"\r\n"));
        doc.lines = batch.before.lines;
        doc.working_line_endings = batch.before.line_endings;
        doc.full_text_changed = batch.before.full_text_changed;
        assert!(matches!(doc.changes(), TextChanges::Rows(rows) if rows == [(3, "edited".into())]));

        let doc = Document::new("first\nsecond", WordListSourceSettings::default());
        let batch = doc.plan_append("\"added\"").unwrap();
        assert_eq!(batch.after.lines, ["first", "second", "\"added\""]);
        assert_eq!(batch.after.line_endings.unwrap(), ["\n", "\r\n"]);
        assert!(doc.plan_append("\n").is_err());
    }
}


#[cfg(test)]
pub(super) fn verify_issue_rows(){
    let view=RuleWordListEditorWindow::new().unwrap();
    let mut doc=Document::new("甲\r\n乙𠀀文\n丙\r丁",Default::default());
    view.set_filter("甲".into());
    doc.refresh_visible(&view);
    let issues=[(0,0,-1),(2,3,1),(2,4,1),(4,1,0)].map(|(line,column,span)|
        WordListEditorIssue{line,column,span,reason:"检查".into()});
    issue_navigation::show(&view,ModelRc::new(VecModel::from(issues.to_vec())));
    assert_eq!(view.get_issue_count(),"2");
    view.set_only_issues(true);
    doc.refresh_visible(&view);
    assert_eq!(doc.visible,[1,3]);
    assert!(!doc.can_move(&view));
    for (index,line) in [(1,2),(2,2),(3,4),(1,2)]{
        doc.locate_issue(-1,&view);
        assert_eq!(view.get_issue_index(),index);
        assert_eq!(view.get_selected_line(),line);
    }
    doc.apply_text(&view,TextTarget::Entry(1),"乙修订");
    assert_eq!(view.get_selected_line(),2);
    assert!(!view.get_only_issues() && view.get_issue_count().is_empty() && view.get_filter().is_empty());
    assert_eq!(doc.visible,[0,1,2,3]);
    doc.mark_entry(3,true,false,&view);
    view.set_filter("乙".into());
    doc.refresh_visible(&view);
    doc.mark_entry(2,true,true,&view);
    assert_eq!(doc.marked,BTreeSet::from([1,2]));
    view.set_filter("".into());
    doc.refresh_visible(&view);
    doc.mark_entry(4,true,false,&view);
    doc.mark_entry(1,true,true,&view);
    assert_eq!(view.get_visible_marked(),4);
    doc.mark_entry(3,false,true,&view);
    assert_eq!(doc.marked,BTreeSet::from([3]));
    doc.toggle_visible_marks(&view);
    assert_eq!(doc.mark_anchor,None);
}
