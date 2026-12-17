use super::{Draft, Editor, Kind, Model, ModelRc, Node, RuleWordListEditorWindow, VecModel, WordListPatternPart, parse_digits};
use crate::WordListPatternAction;
use serde_json::{Value, json};

const NAME_PARTS: [&str; 5] = ["Text", "AnyText", "LegacyCharacter", "LegacyWordStart", "LegacyWordEnd"];
const VISUAL_PARTS: [&str; 3] = ["Literal", "Digit", "DecimalDigit"];

fn blank_part() -> WordListPatternPart {
    WordListPatternPart { minimum: "1".into(), maximum: "1".into(), ..Default::default() }
}

impl Node {
    fn pattern_mode(&self) -> i32 {
        match self.kind {
            Kind::LegacyNamePattern => 1,
            Kind::LegacyBodyPattern => 2,
            Kind::VisualPattern => 3,
            _ => 0,
        }
    }

    fn pattern_rows(&self) -> Vec<WordListPatternPart> {
        if let Some(parts) = &self.pattern_parts { return parts.clone(); }
        let mode = self.pattern_mode();
        let parts = if mode == 3 { &self.visual_pattern.as_ref().unwrap_or(&Value::Null)["parts"] }
            else { self.name_parts.as_ref().unwrap_or(&Value::Null) };
        let Some(parts) = parts.as_array() else {
            return if mode == 0 { Vec::new() } else { vec![blank_part(); if mode == 2 { 2 } else { 1 }] };
        };
        parts.iter().enumerate().filter(|(index, _)| mode != 2 || index % 2 == 0).map(|(_, part)| {
            let (key, kinds): (&str, &[&str]) = if mode == 3 { ("kind", &VISUAL_PARTS) } else { ("type", &NAME_PARTS) };
            let kind = kinds.iter().position(|&kind| part[key] == kind).map_or(-1, |index| index as i32);
            WordListPatternPart {
                kind,
                text: part["text"].as_str().unwrap_or_default().into(),
                minimum: part["minimum"].as_i64().unwrap_or(1).to_string().into(),
                maximum: part["maximum"].as_i64().unwrap_or(1).to_string().into(),
            }
        }).collect()
    }

    pub(super) fn prepare_pattern(&mut self) -> Result<(), (usize, usize, &'static str)> {
        let mode = self.pattern_mode();
        if self.pattern_parts.is_none() && (self.name_parts.is_some() || self.visual_pattern.is_some()) {
            return Ok(());
        }
        let rows = self.pattern_rows();
        if rows.is_empty() || (mode == 2 && rows.len() < 2) {
            return Err((0, 0, if mode == 2 { "请至少填写两段文字。" } else { "请添加至少一个片段。" }));
        }
        let kinds: &[&str] = if mode == 3 { &VISUAL_PARTS } else { &NAME_PARTS };
        let mut parts = Vec::with_capacity(rows.len());
        for (index, row) in rows.iter().enumerate() {
            let Some(kind) = kinds.get(row.kind as usize) else { return Err((index, 0, "请选择片段类型。")); };
            let text = if row.kind == 0 { row.text.as_str() } else { "" };
            if row.kind == 0 && text.is_empty() {
                return Err((index, 1, if mode == 3 { "请为「固定文字」片段填写文字。" } else { "请填写文字片段。" }));
            }
            if mode == 3 {
                let counts = parse_digits(&row.minimum).zip(parse_digits(&row.maximum));
                let Some((minimum, maximum)) = counts.filter(|&(minimum, maximum)| (1..=64).contains(&maximum) && minimum <= maximum)
                else { return Err((index, 2, "次数请填写 0–64 的整数，最多次数至少为 1。")); };
                parts.push(json!({"kind": kind, "text": text, "minimum": minimum, "maximum": maximum}));
            } else {
                if mode == 2 && index > 0 { parts.push(json!({"type": "AnyText", "text": ""})); }
                parts.push(json!({"type": kind, "text": text}));
            }
        }
        if mode == 3 {
            let mut spec = self.visual_pattern.take().unwrap_or_else(|| json!({"acrossLines": false}));
            spec["parts"] = json!(parts);
            self.visual_pattern = Some(spec);
        } else {
            self.name_parts = Some(json!(parts));
        }
        Ok(())
    }
}

impl Draft {
    pub(super) fn show_pattern(view: &RuleWordListEditorWindow, node: &Node) {
        view.set_visual_pattern_mode(node.pattern_mode());
        view.set_visual_pattern_parts(ModelRc::new(VecModel::from(node.pattern_rows())));
    }
}

impl Editor {
    pub(in crate::rule_wordlist_editor) fn edit_visual_pattern(&self, action: WordListPatternAction, row: i32, text: &str) -> bool {
        use WordListPatternAction::*;
        let mut accepted = false;
        self.with_visual(|draft, view| {
            let node = draft.root.at_mut(&draft.path);
            let mode = node.pattern_mode();
            if mode == 0 { return; }
            let index = row as usize;
            let maximum_parts = match mode { 1 => 64, 2 => 9, _ => 12 };
            if node.pattern_parts.is_none() { node.pattern_parts = Some(node.pattern_rows()); }
            let parts = node.pattern_parts.as_mut().unwrap();
            let mut focus = None;
            match action {
                Add if parts.len() < maximum_parts => {
                    parts.push(blank_part());
                    if mode == 3 { focus = Some((parts.len() - 1, 0)); }
                }
                Up | Down if index < parts.len() => {
                    let target = if action == Up { index.checked_sub(1) } else { Some(index + 1).filter(|&next| next < parts.len()) };
                    let Some(target) = target else { return };
                    parts.swap(index, target);
                    if mode == 3 { focus = Some((target, 0)); }
                }
                Remove if index < parts.len() && (mode != 3 || parts.len() > 1) => { parts.remove(index); }
                ChangeKind | Text | Minimum | Maximum => {
                    let Some(part) = parts.get_mut(index) else { return };
                    match action {
                        ChangeKind => {
                            let Some(kind) = parse_digits(text).filter(|kind| match mode {
                                1 => (0..5).contains(kind), 3 => (0..3).contains(kind), _ => *kind == 0
                            }) else { return };
                            part.kind = kind;
                        }
                        Text if !text.contains(['\r', '\n', '\0']) && text.encode_utf16().count() <= if mode == 3 { 256 } else { 1024 } => {
                            part.text = text.into();
                        }
                        Minimum if mode == 3 && text.encode_utf16().count() <= 2 => part.minimum = text.into(),
                        Maximum if mode == 3 && text.encode_utf16().count() <= 2 => part.maximum = text.into(),
                        _ => return,
                    }
                    accepted = true;
                    view.get_visual_pattern_parts().set_row_data(index, part.clone());
                    view.set_visual_status("".into());
                    return;
                }
                _ => return,
            }
            accepted = true;
            Draft::show_pattern(view, node);
            view.set_visual_status("".into());
            if let Some((index, field)) = focus { view.invoke_focus_visual_pattern(index as i32, field); }
        });
        accepted
    }
}
