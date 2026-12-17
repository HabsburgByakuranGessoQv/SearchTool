use crate::PreviewMarkPaths;
use slint::{Window, private_unstable_api::re_exports::{
    AccessibleStringProperty, ItemRc, LogicalPoint, LogicalRect, TextCursorAffinity, TextInput,
    WindowAdapterRc, WindowInner,
}};
use std::{fmt::Write, ops::Range};
use windows::Win32::Globalization::{FIND_FROMSTART, FindStringOrdinal};

const MAX_RANGES: usize = 4096;
const MAX_DRAWN: usize = 4096;

pub(super) struct DocumentLayout {
    item: ItemRc,
    adapter: WindowAdapterRc,
}

impl DocumentLayout {
    pub fn read(window: &Window) -> Option<Self> {
        Self::read_named(window, "detached-preview-document")
    }

    pub fn read_named(window: &Window, document_id: &str) -> Option<Self> {
        let window = WindowInner::from_pub(window);
        let mut items = vec![(ItemRc::new_root(window.try_component()?), false)];
        let mut document = None;
        while let Some((item, in_document)) = items.pop() {
            let in_document = in_document || item.accessible_string_property(AccessibleStringProperty::Id)
                .is_some_and(|id| id == document_id);
            if in_document && item.downcast::<TextInput>().is_some() {
                // The document, not the separate find field, supplies the text layout.
                if document.replace(item).is_some() { return None; }
                continue;
            }
            let mut child = item.first_child();
            while let Some(item) = child {
                child = item.next_sibling();
                items.push((item, in_document));
            }
        }
        Some(Self { item: document?, adapter: window.window_adapter() })
    }

    pub fn offset(&self, x: f32, y: f32) -> usize {
        let Some(input) = self.item.downcast::<TextInput>() else { return 0 };
        self.adapter.renderer().text_input_byte_offset_for_position(
            input.as_pin_ref(), &self.item, LogicalPoint::new(x, y),
        ).0
    }

    fn caret(&self, offset: usize, affinity: TextCursorAffinity) -> LogicalRect {
        let Some(input) = self.item.downcast::<TextInput>() else { return LogicalRect::default() };
        self.adapter.renderer().text_input_cursor_rect_for_byte_offset(input.as_pin_ref(), &self.item, offset, affinity)
    }

    pub fn row_top(&self, byte: usize) -> f32 {
        self.caret(byte, TextCursorAffinity::NextCharacter).origin.y
    }

    pub fn draw(&self, text: &str, ranges: &Marks, [x, y, width, height]: [f32; 4]) -> PreviewMarkPaths {
        if width <= 0. || height <= 0. || ![x, y, width, height].iter().all(|value| value.is_finite()) {
            return PreviewMarkPaths::default();
        }
        let offsets = [self.offset(-x, -y), self.offset(width-x, -y),
            self.offset(-x, height-y), self.offset(width-x, height-y)];
        let first = *offsets.iter().min().unwrap();
        let last = *offsets.iter().max().unwrap();
        let first = text.floor_char_boundary(first);
        let last = text.ceil_char_boundary(last);
        let last = last + text[last..].chars().next().map_or(0, char::len_utf8);
        let mut budget = MAX_DRAWN;
        let mut result = PreviewMarkPaths { limited: ranges.limited, ..Default::default() };
        let mut render = |ranges: &[Range<usize>], top: bool| {
            let mut fill = String::new();
            let mut lines = String::new();
            for range in ranges {
                let start = range.start.max(first);
                let end = range.end.min(last);
                if start >= end { continue; }
                let mut span: Option<[f32; 4]> = None;
                for (relative, ch) in text[start..end].char_indices() {
                    if budget == 0 { result.limited = true; break; }
                    budget -= 1;
                    if ch == '\n' || ch == '\r' { continue; }
                    let start = start + relative;
                    let lead = self.caret(start, TextCursorAffinity::NextCharacter);
                    let trail = self.caret(start + ch.len_utf8(), TextCursorAffinity::PreviousCharacter);
                    if (lead.origin.y - trail.origin.y).abs() > 0.5 { continue; }
                    let left = (lead.origin.x.min(trail.origin.x) + x).max(0.);
                    let right = (lead.origin.x.max(trail.origin.x) + x).min(width);
                    let upper = lead.origin.y + y;
                    let lower = upper + lead.size.height;
                    if right <= left || lower <= 0. || upper >= height { continue; }
                    if let Some(previous) = &mut span {
                        if (previous[1] - upper).abs() <= 0.5 && left <= previous[2] + 0.5 && right >= previous[0] - 0.5 {
                            previous[0] = previous[0].min(left);
                            previous[2] = previous[2].max(right);
                            continue;
                        }
                        append_span(&mut fill, &mut lines, *previous, top);
                    }
                    span = Some([left, upper, right, lower]);
                }
                if let Some(span) = span { append_span(&mut fill, &mut lines, span, top); }
                if budget == 0 { break; }
            }
            (fill.into(), lines.into())
        };
        (result.rule_fill, result.rule_line) = render(&ranges.rules, false);
        (result.find_fill, result.find_line) = render(&ranges.find, true);
        result
    }
}

fn append_span(fill: &mut String, line: &mut String, [left, top, right, bottom]: [f32; 4], upper: bool) {
    let edge = if upper { top + 1. } else { bottom - 1. };
    let _ = write!(fill, "M{left:.2} {top:.2}H{right:.2}V{bottom:.2}H{left:.2}Z ");
    let _ = write!(line, "M{left:.2} {edge:.2}H{right:.2} ");
}

#[derive(Default)]
pub(super) struct Marks {
    rules: Vec<Range<usize>>,
    find: Vec<Range<usize>>,
    limited: bool,
}

impl Marks {
    pub fn has_marks(&self) -> bool { self.limited || !self.rules.is_empty() || !self.find.is_empty() }

    pub fn new(text: &str, offset: u64, rules: &[Range<u64>], needle: &str, match_case: bool) -> Self {
        if text.encode_utf16().take(262145).count() > 262144 {
            return Self { limited: true, ..Default::default() };
        }
        if rules.is_empty() && needle.is_empty() { return Self::default(); }
        let mut unit_to_byte = Vec::new();
        for (byte, ch) in text.char_indices() {
            unit_to_byte.push(byte);
            if ch.len_utf16() == 2 { unit_to_byte.push(byte); }
        }
        unit_to_byte.push(text.len());
        let units = (unit_to_byte.len() - 1) as u64;
        let to_bytes = |start: u64, end: u64| {
            let (start, end) = (start.min(units) as usize, end.min(units) as usize);
            let mut end_byte = unit_to_byte[end];
            if end > 0 && end_byte == unit_to_byte[end - 1] { end_byte = unit_to_byte[end + 1]; }
            unit_to_byte[start]..end_byte
        };
        let mut rule_bytes = Vec::new();
        for rule in rules.iter().take(MAX_RANGES) {
            if rule.start >= rule.end || rule.end > i64::MAX as u64 || rule.end <= offset || rule.start >= offset.saturating_add(units) { continue; }
            rule_bytes.push(to_bytes(rule.start.saturating_sub(offset), rule.end - offset));
        }
        let mut limited = rules.len() > MAX_RANGES || needle.encode_utf16().take(MAX_RANGES+1).count() > MAX_RANGES;
        let mut find = Vec::new();
        if !needle.is_empty() {
            let needle: Vec<u16> = needle.encode_utf16().collect();
            let text: Vec<u16> = text.encode_utf16().collect();
            let mut start = 0;
            while start + needle.len() <= text.len() && needle.len() <= MAX_RANGES {
                let relative = unsafe { FindStringOrdinal(FIND_FROMSTART, &text[start..], &needle, !match_case) };
                if relative < 0 { break; }
                let hit = start + relative as usize;
                if find.len() == MAX_RANGES { limited = true; break; }
                find.push(to_bytes(hit as u64, (hit + needle.len()) as u64));
                start = hit + 1;
            }
        }
        Self { rules: merge(rule_bytes), find: merge(find), limited }
    }
}

#[derive(Debug, PartialEq, Eq)]
pub(super) struct Run {
    pub bytes: Range<usize>,
    pub position: u64,
    pub kind: u8,
}

impl Marks {
    pub fn limited(&self) -> bool { self.limited }

    // Each group has already been merged. At a boundary, toggle only the groups that start or end there.
    pub fn runs(&self, text: &str, offset: u64) -> Vec<Run> {
        let mut events = Vec::with_capacity((self.rules.len() + self.find.len()) * 2);
        for (group, bit) in [(&self.rules,1u8), (&self.find,2)] {
            for range in group { events.extend([(range.start,bit),(range.end,bit)]); }
        }
        events.sort_unstable();
        let (mut previous, mut units, mut kind) = (0, offset, 0);
        let mut runs = Vec::new();
        for (at, bit) in events {
            if at > previous {
                if kind != 0 { runs.push(Run { bytes:previous..at, position:units+1, kind }); }
                units += text[previous..at].encode_utf16().count() as u64;
                previous = at;
            }
            kind ^= bit;
        }
        runs
    }
}

pub(super) fn navigate(runs: &[Run], anchor: usize, cursor: usize, backward: bool) -> Option<&Run> {
    if backward {
        runs.iter().rev().find(|run| run.bytes.end <= anchor.min(cursor)).or_else(||runs.last())
    } else {
        runs.iter().find(|run| run.bytes.start >= anchor.max(cursor)).or_else(||runs.first())
    }
}

fn merge(mut ranges: Vec<Range<usize>>) -> Vec<Range<usize>> {
    ranges.sort_unstable_by_key(|range| range.start);
    let mut merged: Vec<Range<usize>> = Vec::new();
    for range in ranges {
        if let Some(last) = merged.last_mut().filter(|last| range.start <= last.end) {
            last.end = last.end.max(range.end);
        } else {
            merged.push(range);
        }
    }
    merged
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn projected_runs_split_overlaps_and_wrap_around_reversed_selections() {
        let text = "文😀aba中";
        let marks = Marks::new(text, 12, &[14..17], "ABA", false);
        let runs = marks.runs(text,12);
        assert_eq!(runs, vec![Run{bytes:3..7,position:14,kind:1},Run{bytes:7..9,position:16,kind:3},Run{bytes:9..10,position:18,kind:2}]);
        assert_eq!(navigate(&runs,9,7,false),runs.last());
        assert_eq!(navigate(&runs,9,7,true),runs.first());
        assert_eq!(navigate(&runs,10,10,false),runs.first());
        assert_eq!(navigate(&runs,0,0,true),runs.last());
        assert!(Marks::new(text,0,&[],&"a".repeat(4097),true).limited());
        assert!(Marks::new(&"文".repeat(262145),0,&[],"文",true).limited());
    }

    #[test]
    fn mark_ranges_clip_absolute_offsets_and_keep_overlapping_unicode_matches() {
        let marks = Marks::new("a🧭AaAAA", 10, &[8..12, 12..14], "aa", false);
        assert_eq!(marks.rules, [0..6]);
        assert_eq!(marks.find, [5..10]);
        let exact = Marks::new("a🧭AaAAA", 10, &[], "AA", true);
        assert_eq!(exact.find, [7..10]);
    }
}
