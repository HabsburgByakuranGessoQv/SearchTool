use super::{desktop_shell, paste::grouped_count, Document, Editor, EntryBatch, EntryDraft, MAX_TEXT};
use crate::{RuleWordListEditorWindow, WordListTool, WordListToolState};
use slint::ComponentHandle;
use std::{cmp::Ordering, collections::{BTreeSet, HashMap}, time::Duration};
use windows::{core::PCWSTR, Win32::Globalization::{CompareStringEx, COMPARE_STRING_FLAGS, CSTR_EQUAL, CSTR_GREATER_THAN, CSTR_LESS_THAN}};

pub(crate) fn compare_wordlist_text(left: &[u16], right: &[u16]) -> Ordering {
    if left.is_empty() || right.is_empty() { return left.cmp(right); }
    match unsafe { CompareStringEx(PCWSTR::null(), COMPARE_STRING_FLAGS(0), left, right, None, None, None) } {
        CSTR_LESS_THAN => Ordering::Less,
        CSTR_EQUAL => Ordering::Equal,
        CSTR_GREATER_THAN => Ordering::Greater,
        _ => left.cmp(right),
    }
}

#[derive(Clone, Copy, Default, PartialEq, Eq)]
pub(super) enum EntrySort {
    #[default]
    Source,
    Line(bool),
    Text(bool),
}

impl EntrySort {
    pub(super) fn column(self) -> i32 {
        match self { Self::Source => 0, Self::Line(_) => 1, Self::Text(_) => 2 }
    }

    pub(super) fn descending(self) -> bool { matches!(self, Self::Line(true) | Self::Text(true)) }

    fn cycle(self, tool: WordListTool) -> Self {
        match (tool, self) {
            (WordListTool::SortLine, Self::Line(false)) => Self::Line(true),
            (WordListTool::SortText, Self::Text(false)) => Self::Text(true),
            (WordListTool::SortLine, Self::Line(true)) | (WordListTool::SortText, Self::Text(true))
                | (WordListTool::RestoreOrder, _) => Self::Source,
            (WordListTool::SortLine, _) => Self::Line(false),
            (WordListTool::SortText, _) => Self::Text(false),
            _ => self,
        }
    }

    pub(super) fn apply(self, rows: &mut [usize], source: &[String]) {
        match self {
            Self::Source | Self::Line(false) => {}
            Self::Line(true) => rows.reverse(),
            Self::Text(descending) => {
                let keys = rows.iter().map(|&line| (line, source[line].encode_utf16().collect::<Vec<_>>()))
                    .collect::<HashMap<_, _>>();
                rows.sort_by(|a, b| {
                    let comparison = compare_wordlist_text(&keys[a], &keys[b]);
                    (if descending { comparison.reverse() } else { comparison }).then_with(|| a.cmp(b))
                });
            }
        }
    }
}

impl Document {
    pub(super) fn entry_draft(&self) -> EntryDraft {
        EntryDraft { lines: self.lines.clone(), line_endings: self.working_line_endings.clone(),
            full_text_changed: self.full_text_changed, selected: self.selected, marked: self.marked.clone() }
    }

    fn source_rows(&self) -> Vec<usize> {
        (0..self.lines.len()).filter(|&index| self.has_entry(index)).collect()
    }

    pub(super) fn shown_marks(&self) -> Vec<usize> {
        self.visible.iter().copied().filter(|line| self.marked.contains(line)).collect()
    }

    fn plan_duplicate(&self, index: usize) -> Option<EntryBatch> {
        let expression = &self.lines[index];
        if expression.trim().is_empty() || !self.can_append_entry() { return None; }
        let mut endings = (0..self.lines.len() - 1).map(|line| self.line_ending(line)).collect::<Vec<_>>();
        let separator = endings.get(index).or_else(|| endings.last()).copied().unwrap_or("\r\n");
        if self.working_text().encode_utf16().count() + expression.encode_utf16().count() + separator.len() > MAX_TEXT {
            return None;
        }
        endings.insert((index + 1).min(endings.len()), separator);
        let before = self.entry_draft();
        let mut after = before.clone();
        after.lines.insert(index + 1, expression.clone());
        after.line_endings = Some(endings);
        after.full_text_changed = true;
        after.selected = Some(index + 1);
        after.marked = before.marked.iter().map(|&line| if line > index { line + 1 } else { line }).collect();
        Some(EntryBatch { before, after, changes_lines_in_place: false })
    }

    fn duplicates(&self) -> Vec<Vec<usize>> {
        let mut positions = HashMap::new();
        let mut groups: Vec<Vec<usize>> = Vec::new();
        for (index, text) in self.lines.iter().enumerate().filter(|(_, text)| !text.is_empty()) {
            let group = positions.entry(text.as_str()).or_insert_with(|| {
                groups.push(Vec::new());
                groups.len() - 1
            });
            groups[*group].push(index);
        }
        groups.retain(|group| group.len() > 1);
        groups
    }

    fn duplicate_summary(&self) -> Option<String> {
        let groups = self.duplicates();
        if groups.is_empty() { return None; }
        let mut description = format!("发现 {} 组完全相同的条目，原内容保持不变。", grouped_count(groups.len()));
        for group in groups.iter().take(20) {
            let text = &self.lines[group[0]];
            let end = text.char_indices().scan(0, |units, (index, ch)| {
                *units += ch.len_utf16();
                Some((index, *units))
            }).find_map(|(index, units)| (units > 80).then_some(index));
            let (text, truncated) = end.map_or((text.as_str(), ""), |end| (&text[..end], "…"));
            let lines = group.iter().take(8).map(|line| (line + 1).to_string()).collect::<Vec<_>>().join("、");
            let more = if group.len() > 8 { "…" } else { "" };
            description.push_str(&format!("\n\n{text}{truncated}\n第 {lines}{more} 行"));
        }
        if groups.len() > 20 { description.push_str(&format!("\n\n还有 {} 组未显示。", grouped_count(groups.len() - 20))); }
        Some(description)
    }

    pub(super) fn can_move(&self, view: &RuleWordListEditorWindow) -> bool {
        self.sort == EntrySort::Source && view.get_filter().is_empty() && !view.get_raw_mode() && !view.get_only_issues()
    }

    fn plan_move(&self, source: usize, destination: usize) -> Option<EntryBatch> {
        if source == destination { return None; }
        let mut slots = self.source_rows();
        let from = slots.binary_search(&source).ok()?;
        let to = slots.binary_search(&destination).ok()?;
        let first = from.min(to);
        let last = from.max(to);
        let original_slots = slots[first..=last].to_vec();
        if from < to { slots[first..=last].rotate_left(1); }
        else { slots[first..=last].rotate_right(1); }
        let before = self.entry_draft();
        let mut after = before.clone();
        for (target, original) in original_slots.into_iter().zip(&slots[first..=last]) {
            after.lines[target].clone_from(&before.lines[*original]);
            if before.marked.contains(original) { after.marked.insert(target); }
            else { after.marked.remove(&target); }
        }
        after.selected = Some(destination);
        (before.lines != after.lines || before.marked != after.marked)
            .then_some(EntryBatch { before, after, changes_lines_in_place: false })
    }

    pub(super) fn move_entry_to(&mut self, source: usize, destination: usize, view: &RuleWordListEditorWindow) {
        if let Some(batch) = self.plan_move(source, destination) { self.apply_entry_batch(view, batch); }
        else { self.select(Some(destination), view); }
    }

    fn plan_delete(&self, targets: &[usize]) -> Option<EntryBatch> {
        let targets: BTreeSet<_> = targets.iter().copied().collect();
        let visible = self.source_rows().into_iter().filter(|line| !targets.contains(line)
            && !self.lines[*line].is_empty()).collect::<Vec<_>>();
        let previous = self.selected.unwrap_or_default();
        let next = *visible.iter().find(|&&line| line >= previous).or_else(|| visible.last())?;
        let mut text = String::new();
        let mut marks = BTreeSet::new();
        let mut offset = 0;
        for (index, line) in self.lines.iter().enumerate() {
            if targets.contains(&index) { continue; }
            if self.marked.contains(&index) && !line.is_empty() { marks.insert(offset); }
            text.push_str(line);
            if index + 1 < self.lines.len() { text.push_str(self.line_ending(index)); }
            offset += 1;
        }
        let (lines, line_endings) = Self::split_with_endings(&text);
        let after = EntryDraft { lines, line_endings: Some(line_endings),
            full_text_changed: true, selected: Some(next - targets.range(..next).count()), marked: marks };
        Some(EntryBatch { before: self.entry_draft(), after, changes_lines_in_place: false })
    }
}

impl Editor {
    pub(super) fn prepare_entry_tools(&self) {
        let mut targets = Vec::new();
        self.with_document(|document, view| {
            targets = document.shown_marks();
            let selected = document.selected;
            let movable = document.can_move(view) && document.visible.len() > 1;
            view.set_entry_tool_state(WordListToolState {
                duplicate: selected.is_some_and(|line| !document.lines[line].trim().is_empty()),
                restore: document.sort != EntrySort::Source,
                move_up: movable && selected.is_some() && selected != document.visible.first().copied(),
                move_down: movable && selected.is_some() && selected != document.visible.last().copied(),
                move_to: movable && selected.is_some(),
                marked: targets.len() as i32,
                marked_count: grouped_count(targets.len()).into(),
                clear: !document.marked.is_empty(),
            });
        });
        self.state.borrow_mut().tool_targets = targets;
    }

    pub(super) fn entry_tool(&self, tool: WordListTool) {
        use WordListTool::*;
        let targets = self.state.borrow().tool_targets.clone();
        if tool == ReplaceMarked {
            self.open_replace(Some(&targets));
            return;
        }
        if tool == ExportMarked {
            self.open_selection_export(&targets);
            return;
        }
        let mut dialog = None;
        let mut move_source = None;
        let mut delete = None;
        self.with_document(|document, view| {
            if view.get_raw_mode() { return; }
            if matches!(tool, CopyMarked | DeleteMarked) && (targets.is_empty() || document.shown_marks() != targets) {
                view.set_status("显示或勾选的条目已变化，请重新打开词表工具。".into());
                return;
            }
            let status = match tool {
                Duplicate => {
                    if let Some(source) = document.selected.filter(|&line| !document.lines[line].trim().is_empty()) {
                        if let Some(batch) = document.plan_duplicate(source) {
                            document.apply_entry_batch(view, batch);
                            document.focus_line(source + 1, false, view);
                        } else {
                            view.set_status("词表已达到容量上限，请减少文字或条目。".into());
                        }
                    }
                    None
                }
                ShowDuplicates => {
                    dialog = document.duplicate_summary();
                    dialog.is_none().then(|| "没有完全相同的条目。".to_owned())
                }
                MarkDuplicates => {
                    let repeats: BTreeSet<_> = document.duplicates().into_iter().flat_map(|group| group.into_iter().skip(1)).collect();
                    let added = document.visible.iter().filter(|&&line| repeats.contains(&line) && document.marked.insert(line)).count();
                    document.refresh_visible(view);
                    Some(if added == 0 { "当前显示的条目没有需要新增勾选的重复项。".to_owned() }
                        else { format!("已勾选 {} 条重复项，请检查后选择操作。", grouped_count(added)) })
                }
                SortText | SortLine | RestoreOrder => {
                    document.sort = document.sort.cycle(tool);
                    document.refresh_visible(view);
                    None
                }
                MoveUp | MoveDown | MoveTo if document.can_move(view) => {
                    if let Some(source) = document.selected {
                        if tool == MoveTo && document.visible.len() > 1 { move_source = Some(source); }
                        else if let Some(index) = document.visible.iter().position(|&line| line == source) {
                            let destination = if tool == MoveUp { index.checked_sub(1) } else { Some(index + 1) };
                            if let Some(&destination) = destination.and_then(|index| document.visible.get(index)) {
                                document.move_entry_to(source, destination, view);
                            }
                        }
                    }
                    None
                }
                ClearMarks if !document.marked.is_empty() => {
                    document.marked.clear();
                    document.refresh_visible(view);
                    Some("已清除全部勾选。".to_owned())
                }
                CopyMarked => {
                    let mut ordered = targets.clone();
                    ordered.sort_unstable();
                    let text = ordered.iter().map(|&line| document.lines[line].as_str()).collect::<Vec<_>>().join("\r\n");
                    Some(if text.is_empty() { "勾选的条目没有文字可复制。".to_owned() }
                        else if text.encode_utf16().count() > MAX_TEXT { "勾选内容过多，请分批复制。".to_owned() }
                        else if desktop_shell::copy_text(view.window(), &text).is_ok() {
                            format!("已复制 {} 条。", grouped_count(ordered.len()))
                        } else { "暂时无法复制，请稍后重试。".to_owned() })
                }
                DeleteMarked => {
                    delete = document.plan_delete(&targets);
                    delete.is_none().then(|| "词表至少需要保留一个条目。".to_owned())
                }
                _ => None,
            };
            if let Some(mut status) = status {
                if view.get_changed_draft() { status.push_str(" 修改尚未保存。"); }
                view.set_status(status.into());
            }
        });

        if let Some(source) = move_source {
            self.open_source_line(Some(source));
        } else if dialog.is_some() || delete.is_some() {
            self.state.borrow_mut().confirming = true;
            let editor = self.clone();
            slint::Timer::single_shot(Duration::from_millis(20), move || {
                let Some(view) = editor.view.upgrade() else { return };
                let confirmed = if let Some(summary) = dialog {
                    desktop_shell::show_information(view.window(), "检查重复条目", &summary);
                    false
                } else {
                    desktop_shell::confirm_with_default_no(view.window(), "删除条目",
                        &format!("删除勾选的 {} 条？保存后生效。", grouped_count(targets.len()))).unwrap_or(false)
                };
                editor.state.borrow_mut().confirming = false;
                if let Some(batch) = delete.filter(|_| confirmed) {
                    editor.with_document(|document, view| document.apply_entry_batch(view, batch));
                }
                view.invoke_focus_entry_tools();
            });
        }
    }
}

#[cfg(test)]
#[test]
fn entry_tools_keep_physical_breaks_and_remap_marks() {
    use crate::WordListSourceSettings;
    let mut doc = Document::new("甲\r\n\r乙\n甲", WordListSourceSettings::default());
    doc.marked.extend([2, 3]);
    let copied = doc.plan_duplicate(0).unwrap().after;
    assert_eq!(copied.lines, ["甲", "甲", "", "乙", "甲"]);
    assert_eq!(copied.line_endings.unwrap(), ["\r\n", "\r\n", "\r", "\n"]);
    assert_eq!(copied.marked, BTreeSet::from([3, 4]));
    let moved = doc.plan_move(0, 2).unwrap().after;
    assert_eq!(moved.lines, ["乙", "", "甲", "甲"]);
    assert_eq!(moved.marked, BTreeSet::from([0, 3]));
    assert_eq!(doc.duplicates(), [vec![0, 3]]);
    let deleted = doc.plan_delete(&[3]).unwrap().after;
    assert_eq!(deleted.lines, ["甲", "", "乙", ""]);
    assert_eq!(deleted.marked, BTreeSet::from([2]));
    let mut rows = vec![0, 2, 3];
    EntrySort::Line(true).apply(&mut rows, &doc.lines);
    assert_eq!(rows, [3, 2, 0]);
    EntrySort::Text(true).apply(&mut rows, &doc.lines);
    assert!(rows.iter().position(|&i| i == 0) < rows.iter().position(|&i| i == 3));
}
