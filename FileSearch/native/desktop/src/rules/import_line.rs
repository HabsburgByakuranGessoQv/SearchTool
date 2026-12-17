//! One physical line per child window. Save is delegated to the import history.
use super::*;
use crate::ImportLineEditor;
use slint::winit_030::WinitWindowAccessor;

pub(super) fn validate(text: &str) -> Result<()> {
    require(!text.contains(['\r','\n']), "这里一次只能改一行。要粘贴多行，请到全文编辑。")?;
    require(!text.contains('\0'), "文字中含有无法保存的字符。")
}

fn check_clipboard() -> Result<bool> {
    let Some(text) = crate::result_text_paste::clipboard_text().map_err(|_| "无法读取剪贴板，请重试。")?
        else { return Ok(false) };
    validate(&text)?;
    Ok(!text.is_empty())
}

pub(super) fn reason(d: &ImportDetail) -> &str {
    match d.code.as_str() {
        "Quotes" => "这行有弯引号。查找时需要连引号一起匹配吗？",
        "MissingClose" if !d.close.is_empty() => "行尾可能缺少右括号，请核对这组条件的结束位置。",
        "NeedGap" => "需要确认两个词之间允许相隔的距离。",
        "NeedProfile" => "需要确认这份词表原先使用的相似程度。",
        _ => d.caption.as_str(),
    }
}

fn suggestion(d: &ImportDetail) -> &str {
    match d.code.as_str() {
        "Quotes" if !d.phrase.is_empty() && !d.literal.is_empty() =>
            "选择一种查找方式，先对比修改前后的文字，再决定是否应用。",
        "Quotes" => "只核对引号附近的文字，保留其余查找和排除条件。不要把整条组合条件放进引号里。",
        "MissingClose" if !d.close.is_empty() => d.close_info.as_str(),
        "NeedGap" | "NeedProfile" => "请在“匹配选项”中设置。此设置会影响整份词表。",
        _ => "请对照原文修改。应用后会重新检查这行内容。",
    }
}

struct Source {
    id: i32,
    version: i32,
    line: i32,
    original: SS,
    digest: SS,
}

fn replace(row: &ImportRow, version: i32, source: &Source, text: &str) -> Result<String> {
    validate(text)?;
    let stale = "词表已经变化。请复制要保留的文字，再重新打开这一行。";
    require(source.line > 0 && row.id == source.id && version == source.version && row.digest == source.digest, stale)?;
    let span = ranges(&row.text).nth(source.line as usize - 1).ok_or(stale)?;
    require(&row.text[span.clone()] == source.original.as_str(), stale)?;
    let mut value = row.text.to_string();
    value.replace_range(span, text);
    Ok(value)
}

type OpenWindow = Rc<RefCell<Option<ImportLineEditor>>>;

fn open(w: &Window, stack: Stack, active: &OpenWindow, line: i32, paste: bool) -> Result<()> {
    if w.get_line_open() || w.get_composing() || w.get_writing() || w.get_closing() ||
        w.get_blocked() || active.borrow().is_some() || line < 1 { return Ok(()) }
    let row = current(w).ok_or("请先选择词表。")?;
    let item = w.get_view().row_data((line-1) as usize).ok_or("请重新选择要修改的行。")?;
    let span = ranges(&row.text).nth((line-1) as usize).ok_or("这一行已变化，请重新选择。")?;
    require(item.number == line && item.offset == span.start as i32 && item.content == &row.text[span.clone()],
        "这一行已变化，请重新选择。")?;
    let source = Source { id: row.id, version: w.get_version(), line, original: item.content, digest: row.digest };
    let child = ImportLineEditor::new()?;
    child.set_number(line);
    child.set_source_label(if row.filename.is_empty() { row.label } else { row.filename });
    child.set_original(source.original.clone());
    if let Some(d) = details(w).into_iter().find(|d| d.file == source.id && d.line == line && d.before == source.original) {
        child.set_problem(reason(&d).into());
        child.set_suggestion(suggestion(&d).into());
        child.set_needs_options(matches!(d.code.as_str(), "NeedGap" | "NeedProfile"));
        if d.precise && item.precise && d.start == item.start && d.end == item.end {
            child.set_start(d.start - item.offset);
            child.set_stop(d.end - item.offset);
            child.set_marked(item.mark);
        }
        child.set_phrase(d.phrase);
        child.set_literal(d.literal);
        child.set_closing(d.close);
    }
    let weak = child.as_weak();
    child.on_can_paste(move || check_clipboard().unwrap_or_else(|err| {
        if let Some(editor) = weak.upgrade() { editor.set_error(err.to_string().into()); }
        false
    }));
    let weak = child.as_weak();
    child.window().on_close_requested(move || {
        if let Some(editor) = weak.upgrade() { editor.invoke_cancel(); }
        slint::CloseRequestResponse::KeepWindowShown
    });
    let (owner, editor, opened) = (w.as_weak(), child.as_weak(), Rc::downgrade(active));
    child.on_leave(move |apply, options| {
        let (Some(w), Some(child), Some(slot)) = (owner.upgrade(), editor.upgrade(), opened.upgrade()) else {return};
        if !w.get_line_open() { return; }
        if apply {
            let result = (|| -> Result<()> {
                let row = current(&w).ok_or("词表已移除，请先复制要保留的文字。")?;
                let replacement = replace(&row, w.get_version(), &source, &child.get_value())?;
                record(&w, &stack, vec![(w.get_active() as usize, replacement, source.line)])
            })();
            if let Err(error) = result {
                child.set_error(error.to_string().into());
                return;
            }
        }
        desktop_shell::hide_child_window(w.window(), child.window());
        slot.borrow_mut().take();
        w.set_line_open(false);
        w.invoke_return_to_line();
        if options { w.invoke_show_options(); }
    });
    // A newly constructed Slint component has no HWND until winit services
    // its creation request. Keep the parent guarded while the event loop runs.
    desktop_shell::track_window_icons(child.window());
    let (owner, slot, version) = (w.as_weak(), Rc::downgrade(active), w.get_version());
    w.set_line_open(true);
    let scheduled = slint::spawn_local(async move {
        let ready = child.window().winit_window().await;
        let (Some(w), Some(slot)) = (owner.upgrade(), slot.upgrade()) else { return };
        if !w.get_line_open() { return; }
        if !w.window().is_visible() || w.get_closing() || w.get_version() != version {
            w.set_line_open(false);
            return;
        }
        if ready.is_err() || desktop_shell::show_window_owned_by(w.window(), w.window(), child.window()).is_err() {
            w.set_line_open(false);
            w.set_message("无法打开行编辑窗口。已保留原文，可切换到全文修改。".into());
            w.invoke_return_to_line();
            return;
        }
        child.invoke_begin(paste);
        *slot.borrow_mut() = Some(child);
    });
    if scheduled.is_err() {
        w.set_line_open(false);
        return Err("无法开始编辑，已保留原文。".into());
    }
    Ok(())
}

pub(super) fn wire(w: &Window, stack: Stack) {
    let owner = w.as_weak();
    w.on_can_paste_line(move || check_clipboard().unwrap_or_else(|err| {
        if let Some(w) = owner.upgrade() { w.set_message(err.to_string().into()); }
        false
    }));
    let owner = w.as_weak();
    let active = OpenWindow::default();
    w.on_edit_line(move |n,paste| {
        let Some(w) = owner.upgrade() else {return};
        if let Err(err) = open(&w, stack.clone(), &active, n, paste) {
            w.set_message(err.to_string().into());
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn import_line_uses_physical_row_and_rejects_stale_feedback() {
        let prefix = "甲\r\n".repeat(125);
        let line = format!("{}“甲”", "𠀀".repeat(79));
        let text = format!("{prefix}{line}\n末");
        let mut row = ImportRow { id: 2, text: text.clone().into(), kind: 1, ..Default::default() };
        let source = Source { id: 2, version: 4, line: 126, original: line.clone().into(), digest: SS::default() };
        let result = json!({"kind":"Content","diagnosticSha256":pasted_digest(&text).unwrap(),
            "issues":[{"line":126,"reason":"请核对引号","code":"Quotes","column":159,"spanLength":1}]});
        let mut hints = Vec::new();
        diagnostics(&mut row, &result, &mut hints).unwrap();
        let issue = &hints[0];
        assert!(issue.precise && issue.phrase.is_empty() && issue.literal.is_empty());
        assert_eq!(&text[issue.start as usize..issue.end as usize], "“");
        assert_eq!(replace(&row,4,&source,"乙").unwrap(), format!("{prefix}乙\n末"));
        for invalid in ["甲\n乙","甲\r乙","甲\r\n乙","甲\0"] {
            assert!(replace(&row,4,&source,invalid).is_err());
        }
        assert!(replace(&row,5,&source,"乙").is_err());
        row.id += 1;
        assert!(replace(&row,4,&source,"乙").is_err());
        row.id -= 1;
        row.text = format!("{prefix}另一行\n末").into();
        assert!(replace(&row,4,&source,"乙").is_err());
    }
}
