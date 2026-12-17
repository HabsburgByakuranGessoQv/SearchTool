use serde_json::{json, Map, Value};
use slint::{ComponentHandle, Model, ModelRc, VecModel};
use std::{cell::RefCell, path::Path, rc::Rc};

use crate::{desktop_preferences, desktop_shell, require, Result, ResultColumn, SearchWindow};

const MAX_TABLE_CHARACTERS: usize = 4 * 1024 * 1024;
pub(super) const COLUMN_COUNT: usize = 12;
const RULE_COLUMN: usize = 9;
const MARK_COLUMN: usize = 10;
const NOTE_COLUMN: usize = 11;
const TITLES: [&str; COLUMN_COUNT] = ["名称", "类型", "所在位置", "大小", "命中", "状态", "修改时间", "创建时间", "访问时间", "规则", "处理标记", "备注"];
const WIDTHS: [i32; COLUMN_COUNT] = [190, 66, 110, 85, 65, 90, 145, 145, 145, 140, 110, 200];
const MIN_WIDTHS: [i32; COLUMN_COUNT] = [102, 44, 96, 44, 46, 46, 126, 126, 126, 100, 52, 52];
const SORT: [i32; COLUMN_COUNT] = [1, 2, 0, 3, 5, -1, 4, 7, 8, -1, -1, -1];
const PREFERENCE: &str = "resultTableColumns";
const RULE_PREFERENCE: &str = "resultRuleColumn";
const ANNOTATION_PREFERENCE: &str = "resultAnnotationColumns";

fn annotation_extent(width:f64)->f32 {width.max(52.0) as f32}

#[derive(Clone,Copy,Debug,Eq,PartialEq)]
enum AnnotationWidthUnit {Pixel,SizeToHeader,SizeToCells,Star,Auto}
impl AnnotationWidthUnit {
    fn parse(value:&str)->Option<Self>{match value {"Pixel"=>Some(Self::Pixel),"Star"=>Some(Self::Star),"SizeToCells"=>Some(Self::SizeToCells),"SizeToHeader"=>Some(Self::SizeToHeader),"Auto"=>Some(Self::Auto),_=>None}}
    fn name(self)->&'static str {match self {Self::Pixel=>"Pixel",Self::Star=>"Star",Self::SizeToCells=>"SizeToCells",Self::SizeToHeader=>"SizeToHeader",Self::Auto=>"Auto"}}
}

fn legacy_annotation_preferences(data:&Path)->Result<Option<Value>> {
    let Some(bytes)=crate::condition_settings::read_bounded(&data.join("result-annotation-display.json"),4096)? else {
        let entries=match std::fs::read_dir(data) {
            Ok(entries)=>entries,
            Err(error) if error.kind()==std::io::ErrorKind::NotFound=>return Ok(None),
            Err(error)=>return Err(error.into()),
        };
        for entry in entries {
            let name=entry?.file_name();
            let Some(name)=name.to_str() else {continue;};
            if let Some(id)=name.strip_prefix("result-annotation-display.json.").and_then(|name|name.strip_suffix(".tmp")) {
                require(id.len()!=32 || !id.bytes().all(|byte|byte.is_ascii_hexdigit()),"旧标记列设置留有未完成保存，原文件保留。")?;
            }
        }
        return Ok(None);
    };
    let value=crate::report_transfer::parse(&bytes)?;
    require(crate::report_transfer::exact(&value,&["format","settings"]) && value["format"]==1,
        "旧标记列设置无法读取，原文件保留。")?;
    let settings=&value["settings"];
    require(crate::report_transfer::exact(settings,&["used","showMark","showNote","markUnit","markWidth","markPosition",
        "noteUnit","noteWidth","notePosition"]),"旧标记列设置无法读取，原文件保留。")?;
    let used=settings["used"].as_bool().ok_or("旧标记列设置无效")?;
    let show_mark=settings["showMark"].as_bool().ok_or("旧标记列设置无效")?;
    let show_note=settings["showNote"].as_bool().ok_or("旧标记列设置无效")?;
    require(used || (!show_mark && !show_note),"旧标记列设置无效")?;
    let entry=|prefix:&str,show:bool,default_hidden:bool|->Result<Value>{
        let unit=settings[format!("{prefix}Unit")].as_str().and_then(AnnotationWidthUnit::parse)
            .ok_or("旧标记列宽度模式尚未支持，原文件保留。")?;
        let width=settings[format!("{prefix}Width")].as_f64().ok_or("旧标记列宽度无效")?;
        require(width.is_finite() && (0.0..=100000.0).contains(&width),
            "旧标记列宽度无法无损还原，原文件保留。")?;
        let position=settings[format!("{prefix}Position")].as_u64().ok_or("旧标记列位置无效")?;
        require(position<12,"旧标记列位置无效")?;
        Ok(json!({"position":position,"width":width,"unit":unit.name(),"hidden":if used {!show} else {default_hidden}}))
    };
    let mark=entry("mark",show_mark,false)?;let note=entry("note",show_note,true)?;
    require(mark["position"]!=note["position"],"旧标记列位置重复")?;
    Ok(Some(json!({"mark":mark,"note":note})))
}

#[derive(Clone)]
struct Layout {
    order: Vec<usize>,
    hidden: [bool; COLUMN_COUNT],
    widths: [i32; COLUMN_COUNT],
    annotation_widths: [f64;2],
    annotation_units: [AnnotationWidthUnit;2],
    grow_location: bool,
}

impl Default for Layout {
    fn default() -> Self {
        Self {
            order: vec![0, 1, 2, 3, 4, RULE_COLUMN, 5, 6, 7, 8, MARK_COLUMN, NOTE_COLUMN],
            hidden: [false, false, false, false, false, false, false, true, true, false, false, true],
            widths: WIDTHS,
            annotation_widths: [110.0,200.0],
            annotation_units: [AnnotationWidthUnit::Pixel;2],
            grow_location: true,
        }
    }
}

impl Layout {
    fn read(value: Option<&Value>) -> Option<Self> {
        let Some(value) = value else { return Some(Self::default()); };
        let saved_order = value["order"].as_array()?;
        let saved_hidden = value["hidden"].as_array()?;
        let saved_widths = value["widths"].as_array()?;
        let count = saved_order.len();
        if !matches!(count, 9 | 10) || saved_hidden.len() != count || saved_widths.len() != count {
            return None;
        }
        let mut layout = Self::default();
        layout.order.clear();
        let mut seen = [false; COLUMN_COUNT];
        for index in 0..count {
            let column = usize::try_from(saved_order[index].as_u64()?).ok()?;
            if column >= count || seen[column] { return None; }
            seen[column] = true;
            layout.order.push(column);
            layout.hidden[index] = saved_hidden[index].as_bool()?;
            let width = i32::try_from(saved_widths[index].as_u64()?).ok()?;
            if !(MIN_WIDTHS[index]..=2048).contains(&width) { return None; }
            layout.widths[index] = width;
        }
        if count == 9 {
            let position = layout.order.iter().position(|column| *column == 4)? + 1;
            layout.order.insert(position, RULE_COLUMN);
        }
        layout.order.extend([MARK_COLUMN, NOTE_COLUMN]);
        if layout.hidden[0] { return None; }
        layout.grow_location = value["growLocation"].as_bool()?;
        Some(layout)
    }

    fn read_with_rule(value: Option<&Value>, rule: Option<&Value>) -> Option<Self> {
        let mut layout = Self::read(value)?;
        if let Some(rule) = rule {
            let position = usize::try_from(rule["position"].as_u64()?).ok()?;
            let width = i32::try_from(rule["width"].as_u64()?).ok()?;
            if position >= 10 || !(MIN_WIDTHS[RULE_COLUMN]..=150).contains(&width) { return None; }
            layout.hidden[RULE_COLUMN] = rule["hidden"].as_bool()?;
            layout.widths[RULE_COLUMN] = width;
            layout.order.retain(|column| *column != RULE_COLUMN);
            layout.order.insert(position, RULE_COLUMN);
        }
        Some(layout)
    }

    fn preferences(&self) -> (Value, Value) {
        let order = self.order.iter().copied().filter(|column| *column < RULE_COLUMN).collect::<Vec<_>>();
        let old = json!({"order": order, "hidden": &self.hidden[..RULE_COLUMN], "widths": &self.widths[..RULE_COLUMN],
            "growLocation": self.grow_location});
        let rule = json!({"position": self.order.iter().copied().filter(|column| *column < MARK_COLUMN).position(|column| column == RULE_COLUMN).unwrap_or(5),
            "hidden": self.hidden[RULE_COLUMN], "width": self.widths[RULE_COLUMN]});
        (old, rule)
    }

    fn read_annotations(&mut self, value: Option<&Value>) -> Option<()> {
        let Some(value) = value else { return Some(()); };
        let mark = value.get("mark")?; let note = value.get("note")?;
        let mut entries=Vec::new();
        for (field, entry) in [(MARK_COLUMN,mark),(NOTE_COLUMN,note)] {
            let position=usize::try_from(entry["position"].as_u64()?).ok()?;
            let width=entry["width"].as_f64()?;
            let unit=match entry.get("unit") {None=>AnnotationWidthUnit::Pixel,Some(value)=>AnnotationWidthUnit::parse(value.as_str()?)?};
            if position>=COLUMN_COUNT || !width.is_finite() || !(0.0..=100000.0).contains(&width) {return None;}
            self.hidden[field]=entry["hidden"].as_bool()?; self.annotation_widths[field-MARK_COLUMN]=width;
            self.annotation_units[field-MARK_COLUMN]=unit;
            entries.push((position,field));
        }
        if entries[0].0==entries[1].0 {return None;}
        self.order.retain(|field| *field<MARK_COLUMN);
        entries.sort_unstable();
        for (position,field) in entries {self.order.insert(position,field);}
        Some(())
    }

    fn annotation_preferences(&self)->Value {
        let item=|field:usize| json!({"position":self.order.iter().position(|value| *value==field).unwrap(),
            "hidden":self.hidden[field],"width":self.annotation_widths[field-MARK_COLUMN],"unit":self.annotation_units[field-MARK_COLUMN].name()});
        json!({"mark":item(MARK_COLUMN),"note":item(NOTE_COLUMN)})
    }

    fn save(&self, data: &Path, save_annotations: bool) -> Result<()> {
        let (value, rule) = self.preferences();
        let annotation = self.annotation_preferences();
        desktop_preferences::update(data, |fields| {
            if fields.get(PREFERENCE) == Some(&value) && fields.get(RULE_PREFERENCE) == Some(&rule)
                && (!save_annotations || fields.get(ANNOTATION_PREFERENCE) == Some(&annotation)) { return Ok(false); }
            fields.insert(PREFERENCE.into(), value);
            fields.insert(RULE_PREFERENCE.into(), rule);
            if save_annotations {fields.insert(ANNOTATION_PREFERENCE.into(), annotation);}
            Ok(true)
        })
    }

    fn render(&self, ui: &SearchWindow) {
        // Preserve hidden columns and user order even when a rule column is
        // temporarily inapplicable to the displayed job.
        const IDS:[&str;10]=["name","type","folder","size","count","state","modified","created","accessed","rule"];
        let saved=self.order.iter().copied().filter(|i|*i<MARK_COLUMN).map(|i|{
            let grow=i==2 && self.grow_location;
            json!({"id":IDS[i],"unit":if grow {"Star"} else {"Pixel"},
                "width":if grow {1} else {self.widths[i]},"visible":!self.hidden[i]})
        }).collect::<Vec<_>>();
        ui.set_portable_columns(Value::Array(saved).to_string().into());
        ui.set_result_mark_auto_active(matches!(self.annotation_units[0], AnnotationWidthUnit::Auto | AnnotationWidthUnit::SizeToCells));
        ui.set_result_note_auto_active(matches!(self.annotation_units[1], AnnotationWidthUnit::Auto | AnnotationWidthUnit::SizeToCells));
        let mut offset = 0.0;
        let mut total_shrink = 0.0;
        let mut after_grow = false;
        let mut columns = self.order.iter().copied().filter(|column| !self.hidden[*column] &&
            (*column != RULE_COLUMN || ui.get_result_rule_column_applies()) &&
            (*column < MARK_COLUMN || (ui.get_result_marks_used() && ui.get_result_annotation_columns_ready()))).map(|column| {
            let grow = column == 2 && self.grow_location;
            let shrink = if column < MARK_COLUMN && self.widths[column] == WIDTHS[column] { WIDTHS[column] - MIN_WIDTHS[column] } else { 0 };
            let extent=if column>=MARK_COLUMN {
                let index=column-MARK_COLUMN;
                match self.annotation_units[index] {
                    AnnotationWidthUnit::Pixel=>annotation_extent(self.annotation_widths[index]),
                    AnnotationWidthUnit::Star=>52.0,
                    AnnotationWidthUnit::SizeToCells=>if index==0 {ui.get_result_mark_auto_width().max(52.0)} else {ui.get_result_note_auto_width().max(52.0)},
                    AnnotationWidthUnit::SizeToHeader=>if index==0 {ui.get_result_mark_heading_width().max(52.0)} else {ui.get_result_note_heading_width().max(52.0)},
                    AnnotationWidthUnit::Auto=>if index==0 {ui.get_result_mark_heading_width().max(ui.get_result_mark_auto_width()).max(52.0)} else {ui.get_result_note_heading_width().max(ui.get_result_note_auto_width()).max(52.0)},
                }
            } else {self.widths[column] as f32};
            let shrink = if column >= MARK_COLUMN && matches!(self.annotation_units[column-MARK_COLUMN],AnnotationWidthUnit::Auto | AnnotationWidthUnit::SizeToCells) {
                (extent-52.0).max(0.0)
            } else {shrink as f32};
            let item = ResultColumn {
                field: column as i32, title: TITLES[column].into(), sort: SORT[column],
                extent, offset, grow, after_grow,
                shrink, shrink_before: total_shrink,
            };
            offset += extent;
            total_shrink += shrink;
            after_grow |= grow;
            item
        }).collect::<Vec<_>>();
        let mut weights = [0.0; COLUMN_COUNT];
        let mut proportional = false;
        for column in &columns {
            let field = column.field as usize;
            if column.grow { weights[field] = 1.0; }
            if field >= MARK_COLUMN && self.annotation_units[field-MARK_COLUMN] == AnnotationWidthUnit::Star {
                weights[field] = self.annotation_widths[field-MARK_COLUMN];
                proportional = true;
            }
        }
        ui.set_result_proportional_columns(proportional);
        if proportional {
            offset = distribute(&mut columns, weights, ui.get_result_column_room());
        }
        ui.set_result_table_extent(offset);
        ui.set_result_table_shrink(total_shrink);
        if !columns.iter().any(|column| column.field == ui.get_result_focused_column()) {
            ui.set_result_focused_column(columns.first().map_or(0, |column| column.field));
        }
        let mut sort_columns = columns.iter().filter(|column| column.sort >= 0).cloned().collect::<Vec<_>>();
        sort_columns.sort_by_key(|column| column.field);
        ui.set_result_sort_columns(ModelRc::new(VecModel::from(sort_columns)));
        ui.set_result_columns(ModelRc::new(VecModel::from(columns)));
        ui.set_result_hidden_columns(ModelRc::new(VecModel::from(self.hidden.to_vec())));
    }
}

// Resolve constrained star widths once for headers, cells, drag targets and hit testing.
fn distribute(columns:&mut [ResultColumn], mut weights:[f64;COLUMN_COUNT], room:f32)->f32 {
    let mut available=f64::from(room);
    for col in columns.iter_mut() {
        col.grow=false;
        col.after_grow=false;
        if weights[col.field as usize]==0.0 { available-=f64::from(col.extent); }
    }
    loop {
        let sum:f64=weights.iter().sum();
        if sum<=0.0 {break;}
        let mut pinned=false;
        for col in columns.iter() {
            let weight=&mut weights[col.field as usize];
            if *weight>0.0 && available*(*weight/sum)<f64::from(col.extent) {
                available-=f64::from(col.extent);
                *weight=0.0;
                pinned=true;
                break;
            }
        }
        if pinned {continue;}
        for col in columns.iter_mut() {
            let weight=weights[col.field as usize];
            if weight>0.0 {col.extent=(available*(weight/sum)) as f32;}
        }
        break;
    }
    let mut offset=0.0;
    for col in columns {col.offset=offset;offset+=col.extent;}
    offset
}

fn column_at(columns: &[ResultColumn], x: f32, compression: f32, fill: f32) -> Option<i32> {
    if !x.is_finite() || !compression.is_finite() || !fill.is_finite() { return None; }
    columns.iter().find(|column| {
        let left = column.offset - column.shrink_before * compression + if column.after_grow { fill } else { 0.0 };
        let right = left + column.extent - column.shrink * compression + if column.grow { fill } else { 0.0 };
        x >= left && x < right
    }).map(|column| column.field)
}

fn adjacent_column(columns: &[ResultColumn], current: i32, direction: i32) -> Option<i32> {
    let index = columns.iter().position(|column| column.field == current)?;
    let next = if direction < 0 { index.checked_sub(1)? } else if direction > 0 { index.checked_add(1)? } else { return None; };
    columns.get(next).map(|column| column.field)
}

pub(super) fn wire(ui: &SearchWindow, data: &Path, prefs: Option<&Map<String, Value>>) {
    let stored = Layout::read_with_rule(prefs.and_then(|fields| fields.get(PREFERENCE)),
        prefs.and_then(|fields| fields.get(RULE_PREFERENCE)));
    if stored.is_none() { ui.set_status("结果列布局无法读取，本次使用默认列。".into()); }
    let mut initial=stored.unwrap_or_default();
    let mut annotated=initial.clone();
    let native=prefs.and_then(|fields| fields.get(ANNOTATION_PREFERENCE));
    let legacy=if native.is_none() {legacy_annotation_preferences(data)} else {Ok(None)};
    let annotation_valid=legacy.as_ref().ok().is_some_and(|old|
        annotated.read_annotations(native.or(old.as_ref())).is_some());
    if annotation_valid {initial=annotated;} else {ui.set_status("标记列设置无法读取，原设置保留；本次使用默认标记列。".into());}
    let layout = Rc::new(RefCell::new(initial));
    layout.borrow().render(ui);
    let owner = ui.as_weak();
    let refresh_layout = layout.clone();
    ui.on_refresh_result_columns(move || {
        if let Some(ui) = owner.upgrade() { refresh_layout.borrow().render(&ui); }
    });
    let owner = ui.as_weak();
    ui.on_focus_result_column_at(move |x, compression, fill| {
        let Some(ui) = owner.upgrade() else { return; };
        let columns = ui.get_result_columns().iter().collect::<Vec<_>>();
        if let Some(field) = column_at(&columns, x, compression, fill) {
            ui.set_result_focused_column(field);
        }
    });
    let owner = ui.as_weak();
    ui.on_move_result_column_focus(move |direction| {
        let Some(ui) = owner.upgrade() else { return; };
        let columns = ui.get_result_columns().iter().collect::<Vec<_>>();
        if let Some(field) = adjacent_column(&columns, ui.get_result_focused_column(), direction) {
            ui.set_result_focused_column(field);
        }
    });
    let owner = ui.as_weak();
    let data = data.to_owned();
    ui.on_change_result_columns(move |operation, field, target, width, compression| {
        let Some(ui) = owner.upgrade() else { return; };
        if ui.get_exit_preparing() || ui.get_exit_pending() || ui.get_owned_dialog_open() { return; }
        let Ok(field) = usize::try_from(field) else { return; };
        if field >= COLUMN_COUNT { return; }
        if field >= MARK_COLUMN && !annotation_valid {ui.set_status("标记列设置无法读取，原设置保留。".into());return;}
        let mut layout = layout.borrow_mut();
        let mut proposed = layout.clone();
        match operation {
            0 if field != 0 && (field != RULE_COLUMN || ui.get_result_rule_column_applies()) && (field < MARK_COLUMN || ui.get_result_marks_used()) => proposed.hidden[field] = !proposed.hidden[field],
            1 if !proposed.hidden[field] && width.is_finite() => {
                if field>=MARK_COLUMN {proposed.annotation_widths[field-MARK_COLUMN]=f64::from(width.clamp(52.0,100000.0));proposed.annotation_units[field-MARK_COLUMN]=AnnotationWidthUnit::Pixel;}
                else {proposed.widths[field] = (width.round() as i32).clamp(MIN_WIDTHS[field], if field == RULE_COLUMN { 150 } else { 2048 });}
                if field == 2 { proposed.grow_location = false; }
            }
            3 if field>=MARK_COLUMN && !proposed.hidden[field] => {
                proposed.annotation_units[field-MARK_COLUMN]=AnnotationWidthUnit::Auto;
                proposed.annotation_widths[field-MARK_COLUMN]=1.0;
            }
            2 if target >= 0.0 => {
                let target_column = ui.get_result_columns().iter().find(|column| {
                    let left = column.offset - column.shrink_before * compression + if column.after_grow { width } else { 0.0 };
                    let right = left + column.extent - column.shrink * compression + if column.grow { width } else { 0.0 };
                    target >= left && target < right
                });
                let Some(target) = target_column.map(|column| column.field as usize) else { return; };
                if target == field { return; }
                let Some(from) = proposed.order.iter().position(|column| *column == field) else { return; };
                let Some(to) = proposed.order.iter().position(|column| *column == target) else { return; };
                proposed.order.remove(from);
                proposed.order.insert(to, field);
            }
            _ => return,
        }
        match proposed.save(&data, annotation_valid) {
            Ok(()) => {
                *layout = proposed;
                if operation==3 {
                    if field==MARK_COLUMN {ui.set_result_mark_auto_width(0.0);} else {ui.set_result_note_auto_width(0.0);}
                    ui.set_result_annotation_measure_generation(ui.get_result_annotation_measure_generation().wrapping_add(1));
                }
                layout.render(&ui);
            }
            Err(error) => ui.set_status(format!("结果列设置未保存：{error}").into()),
        }
    });
}

pub(super) fn copy(ui: &SearchWindow) {
    if ui.get_section() != 0 || ui.get_exit_pending() || ui.get_exit_preparing()
        || ui.get_owned_dialog_open() || ui.get_page_revision().is_empty() { return; }
    let rows = ui.get_results().iter().filter(|row| row.checked).collect::<Vec<_>>();
    if rows.is_empty() { return; }
    let columns = ui.get_result_columns().iter().collect::<Vec<_>>();
    if columns.is_empty() { return; }
    let mut text = String::new();
    let mut characters = 0;
    let result = (|| -> Result<()> {
        for (index, column) in columns.iter().enumerate() {
            append_cell(&mut text, &mut characters, column.title.as_str(), index, columns.len())?;
        }
        for row in &rows {
            for (index, column) in columns.iter().enumerate() {
                let cell = row.cells.row_data(column.field as usize).ok_or("结果列无法确认。")?;
                append_cell(&mut text, &mut characters, cell.as_str(), index, columns.len())?;
            }
        }
        desktop_shell::copy_text(ui.window(), &text).map_err(|_| "剪贴板暂不可用，请稍后重试。".into())
    })();
    ui.set_status(match result {
        Ok(()) => format!("已复制本页 {} 项表格。", crate::result_scope::formatted_count(rows.len() as u64)),
        Err(error) => format!("未能复制：{error}"),
    }.into());
}

fn append_cell(text: &mut String, characters: &mut usize, value: &str, index: usize, columns: usize) -> Result<()> {
    require(!value.contains('\0'), "表格内容包含无效字符，请刷新结果后重试。")?;
    let prefix = value.starts_with(['\t', '\r', '\n'])
        || value.trim_start().starts_with(['=', '+', '-', '@', '＝', '＋', '－', '＠']);
    let quoted = value.contains(['\t', '\r', '\n', '"']);
    let extra_quotes = value.bytes().filter(|byte| *byte == b'"').count();
    let length = value.encode_utf16().count() + usize::from(prefix) + usize::from(quoted) * 2 + extra_quotes;
    *characters += length + usize::from(index > 0) + if index + 1 == columns { 2 } else { 0 };
    require(*characters <= MAX_TABLE_CHARACTERS, "所选表格内容过多，请减少本页选择或使用导出。")?;
    if index > 0 { text.push('\t'); }
    if quoted { text.push('"'); }
    if prefix { text.push('\''); }
    for part in value.split_inclusive('"') {
        text.push_str(part);
        if part.ends_with('"') { text.push('"'); }
    }
    if quoted { text.push('"'); }
    if index + 1 == columns { text.push_str("\r\n"); }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn previous_nine_column_layout_keeps_user_order_and_widths() {
        let old = json!({"order":[2,0,4,1,3,5,6,7,8],"hidden":[false,true,false,false,false,false,false,true,true],
            "widths":[190,66,160,85,65,90,145,145,145],"growLocation":false});
        let mut layout = Layout::read_with_rule(Some(&old), None).unwrap();
        assert_eq!(layout.order, [2,0,4,9,1,3,5,6,7,8,10,11]);
        assert_eq!(layout.widths[2], 160);
        assert!(layout.hidden[1] && !layout.hidden[RULE_COLUMN]);
        assert!(!layout.grow_location);
        layout.order.retain(|column| *column != RULE_COLUMN);
        layout.order.insert(1, RULE_COLUMN);
        layout.hidden[RULE_COLUMN] = true;
        layout.widths[RULE_COLUMN] = 130;
        let (saved, rule) = layout.preferences();
        assert_eq!(saved["order"], old["order"]);
        assert_eq!(saved["hidden"], old["hidden"]);
        assert_eq!(saved["widths"], old["widths"]);
        let reopened = Layout::read_with_rule(Some(&saved), Some(&rule)).unwrap();
        assert_eq!(reopened.order, [2,9,0,4,1,3,5,6,7,8,10,11]);
        assert!(reopened.hidden[RULE_COLUMN]);
        assert_eq!(reopened.widths[RULE_COLUMN], 130);
        assert!(Layout::read_with_rule(Some(&saved), Some(&json!({"position":1,"hidden":false,"width":151}))).is_none());
        let mut bad = old;
        bad["order"][0] = json!(9);
        assert!(Layout::read(Some(&bad)).is_none());
    }

    #[test]
    fn annotation_columns_keep_legacy_and_rule_layouts_compatible() {
        let mut layout=Layout::default();
        layout.order.retain(|field| *field!=MARK_COLUMN);
        layout.order.insert(1,MARK_COLUMN);
        layout.hidden[NOTE_COLUMN]=false;
        layout.annotation_widths[0]=130.5;
        let (old,rule)=layout.preferences();
        let annotations=layout.annotation_preferences();
        assert_eq!(old["order"].as_array().unwrap().len(),9);
        assert_eq!(rule["position"],5);
        let mut restored=Layout::read_with_rule(Some(&old),Some(&rule)).unwrap();
        restored.read_annotations(Some(&annotations)).unwrap();
        assert_eq!(restored.order,layout.order);
        assert_eq!(restored.annotation_widths[0],130.5);
        assert!(!restored.hidden[NOTE_COLUMN]);
        let duplicate=json!({"mark":{"position":1,"width":110,"hidden":false},
            "note":{"position":1,"width":200,"hidden":true}});
        assert!(restored.read_annotations(Some(&duplicate)).is_none());
        assert_eq!(annotation_extent(0.0),52.0);
        assert_eq!(annotation_extent(51.5),52.0);
        assert_eq!(annotation_extent(125.5),125.5);
    }

    #[test]
    fn wpf_annotation_pixels_import_without_overwriting_legacy_file() -> Result<()> {
        let data=std::env::temp_dir().join(format!("searchtool-column-migration-{}",crate::new_guid()?));
        assert!(legacy_annotation_preferences(&data)?.is_none());
        std::fs::create_dir(&data)?;
        let path=data.join("result-annotation-display.json");
        let value=json!({"format":1,"settings":{"used":true,"showMark":false,"showNote":true,
            "markUnit":"Pixel","markWidth":125,"markPosition":3,
            "noteUnit":"Pixel","noteWidth":210,"notePosition":11}});
        let bytes=serde_json::to_vec(&value)?;
        std::fs::write(&path,&bytes)?;
        let imported=legacy_annotation_preferences(&data)?.unwrap();
        let mut layout=Layout::default();
        layout.read_annotations(Some(&imported)).ok_or("不能导入旧设置")?;
        assert!(layout.hidden[MARK_COLUMN]);
        assert!(!layout.hidden[NOTE_COLUMN]);
        assert_eq!(layout.annotation_widths[0],125.0);
        assert_eq!(layout.order[3],MARK_COLUMN);
        assert_eq!(std::fs::read(&path)?,bytes);
        let mut fractional=value.clone();
        fractional["settings"]["markWidth"]=json!(125.5);
        fractional["settings"]["noteWidth"]=json!(100000.0);
        std::fs::write(&path,serde_json::to_vec(&fractional)?)?;
        let imported=legacy_annotation_preferences(&data)?.unwrap();
        let mut layout=Layout::default();
        layout.read_annotations(Some(&imported)).ok_or("不能导入小数宽度")?;
        assert_eq!(layout.annotation_widths,[125.5,100000.0]);
        assert_eq!(layout.annotation_preferences()["mark"]["width"],json!(125.5));
        fractional["settings"]["markUnit"]=json!("SizeToHeader");
        fractional["settings"]["markWidth"]=json!(1.0);
        std::fs::write(&path,serde_json::to_vec(&fractional)?)?;
        let imported=legacy_annotation_preferences(&data)?.unwrap();
        let mut layout=Layout::default();
        layout.read_annotations(Some(&imported)).ok_or("不能导入表头宽度")?;
        assert_eq!(layout.annotation_units[0],AnnotationWidthUnit::SizeToHeader);
        assert_eq!(layout.annotation_preferences()["mark"]["unit"],"SizeToHeader");
        assert_eq!(layout.annotation_preferences()["mark"]["width"],json!(1.0));
        fractional["settings"]["markUnit"]=json!("Auto");
        std::fs::write(&path,serde_json::to_vec(&fractional)?)?;
        let imported=legacy_annotation_preferences(&data)?.unwrap();
        let mut layout=Layout::default();
        layout.read_annotations(Some(&imported)).ok_or("不能导入自动宽度")?;
        assert_eq!(layout.annotation_units[0],AnnotationWidthUnit::Auto);
        assert_eq!(layout.annotation_preferences()["mark"]["unit"],"Auto");
        assert_eq!(layout.annotation_preferences()["mark"]["width"],json!(1.0));
        fractional["settings"]["markUnit"]=json!("Pixel");
        fractional["settings"]["markWidth"]=json!(0.0);
        std::fs::write(&path,serde_json::to_vec(&fractional)?)?;
        let imported=legacy_annotation_preferences(&data)?.unwrap();
        assert_eq!(imported["mark"]["width"],json!(0.0));
        let mut unsupported=value;
        for unit in ["Star","SizeToCells"] {
            unsupported["settings"]["markUnit"]=json!(unit);
            unsupported["settings"]["markWidth"]=json!(2.5);
            let bytes=serde_json::to_vec(&unsupported)?;
            std::fs::write(&path,&bytes)?;
            let imported=legacy_annotation_preferences(&data)?.unwrap();
            let mut layout=Layout::default();
            layout.read_annotations(Some(&imported)).ok_or("不能导入旧列宽模式")?;
            assert_eq!(layout.annotation_preferences()["mark"],imported["mark"]);
            assert_eq!(layout.order[3],MARK_COLUMN);
            assert_eq!(std::fs::read(&path)?,bytes);
        }
        unsupported["settings"]["markUnit"]=json!("Unknown");
        let bytes=serde_json::to_vec(&unsupported)?;
        std::fs::write(&path,&bytes)?;
        assert!(legacy_annotation_preferences(&data).is_err());
        assert_eq!(std::fs::read(&path)?,bytes);
        std::fs::remove_file(path)?;
        let pending=data.join("result-annotation-display.json.0123456789abcdef0123456789abcdef.tmp");
        std::fs::write(&pending,b"pending")?;
        assert!(legacy_annotation_preferences(&data).is_err());
        assert_eq!(std::fs::read(&pending)?,b"pending");
        std::fs::remove_file(pending)?;
        std::fs::remove_dir(data)?;
        Ok(())
    }

    #[test]
    fn table_protects_spreadsheet_formulas_and_retains_cell_boundaries() -> Result<()> {
        let mut table = String::new();
        let mut chars = 0;
        append_cell(&mut table, &mut chars, "名称", 0, 2)?;
        append_cell(&mut table, &mut chars, "所在位置", 1, 2)?;
        append_cell(&mut table, &mut chars, " =A1😀", 0, 2)?;
        append_cell(&mut table, &mut chars, "\t两\n行\"", 1, 2)?;
        assert_eq!(table, "名称\t所在位置\r\n' =A1😀\t\"'\t两\n行\"\"\"\r\n");
        assert_eq!(chars, table.encode_utf16().count());
        assert!(append_cell(&mut table, &mut chars, "bad\0cell", 0, 1).is_err());
        chars = MAX_TABLE_CHARACTERS - 2;
        assert!(append_cell(&mut table, &mut chars, "x", 0, 1).is_err());
        Ok(())
    }
}

#[cfg(test)]
mod focus_tests {
    use super::*;

    #[test]
    fn star_columns_share_room_and_respect_minimums() {
        let mut weights=[0.0;COLUMN_COUNT];
        weights[2]=1.0;
        weights[10]=2.0;
        for (room,total,location,mark) in [(500.,500.,150.,300.),(300.,300.,110.,140.),(100.,212.,110.,52.)] {
            let mut columns=[column(2,0.,110.,true,false),column(0,110.,50.,false,true),column(10,160.,52.,false,true)];
            assert_eq!(distribute(&mut columns,weights,room),total);
            assert_eq!(columns[0].extent,location);
            assert_eq!(columns[2].extent,mark);
            assert_eq!(column_at(&columns,location+50.,0.,100.),Some(10));
            assert_eq!(column_at(&columns,total,0.,100.),None);
        }
    }

    fn column(field: i32, offset: f32, extent: f32, grow: bool, after_grow: bool) -> ResultColumn {
        ResultColumn { field, title: "".into(), sort: 0, offset, extent, grow, after_grow, shrink: 0.0, shrink_before: 0.0 }
    }

    #[test]
    fn visible_column_hit_testing_and_navigation_follow_rendered_order() {
        let columns = vec![column(3, 0.0, 100.0, true, false), column(0, 100.0, 80.0, false, true)];
        assert_eq!(column_at(&columns, 199.0, 0.0, 100.0), Some(3));
        assert_eq!(column_at(&columns, 200.0, 0.0, 100.0), Some(0));
        assert_eq!(column_at(&columns, 280.0, 0.0, 100.0), None);
        assert_eq!(column_at(&columns, f32::NAN, 0.0, 100.0), None);
        assert_eq!(adjacent_column(&columns, 3, 1), Some(0));
        assert_eq!(adjacent_column(&columns, 0, -1), Some(3));
        assert_eq!(adjacent_column(&columns, 3, -1), None);
        assert_eq!(adjacent_column(&columns, 4, 1), None);
    }
}
