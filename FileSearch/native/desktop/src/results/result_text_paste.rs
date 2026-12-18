// The Slint text selection uses UTF-8 byte offsets; WPF counts UTF-16 code units
// and stores each line break as CRLF. Check before changing the selection.
pub(crate) fn paste_within_limit(current: &str, anchor: usize, cursor: usize, pasted: &str) -> Option<bool> {
    paste_within(current, anchor, cursor, pasted, 8192)
}

pub(crate) fn paste_within(current: &str, anchor: usize, cursor: usize, pasted: &str, limit: usize) -> Option<bool> {
    let start = anchor.min(cursor);
    let end = anchor.max(cursor);
    if !current.is_char_boundary(start) || !current.is_char_boundary(end) || end > current.len() {
        return None;
    }
    fn windows_len(text: &str) -> usize {
        let mut chars = text.chars().peekable();
        let mut length = 0;
        while let Some(ch) = chars.next() {
            match ch {
                '\r' => { if chars.peek() == Some(&'\n') { chars.next(); } length += 2; }
                '\n' => length += 2,
                _ => length += ch.len_utf16(),
            }
        }
        length
    }
    let mut proposed = String::with_capacity(current.len() - (end - start) + pasted.len());
    proposed.push_str(&current[..start]);
    proposed.push_str(pasted);
    proposed.push_str(&current[end..]);
    Some(windows_len(&proposed) <= limit)
}

// Keep the existing text around the composition and admit only the longest
// whole-character prefix that fits the original Windows text-box limit.
pub(crate) fn limit_composition(before: &str, after: &str, anchor: usize, cursor: usize) -> Option<(String, usize)> {
    limit_composition_to(before, after, anchor, cursor, 8192)
}

pub(crate) fn limit_composition_to(before: &str, after: &str, anchor: usize, cursor: usize, limit: usize) -> Option<(String, usize)> {
    let start=anchor.min(cursor);
    let end=anchor.max(cursor);
    if !before.is_char_boundary(start) || !before.is_char_boundary(end) || end>before.len() { return None; }
    let prefix=&before[..start];
    let suffix=&before[end..];
    let insertion=after.strip_prefix(prefix)?.strip_suffix(suffix)?;
    if paste_within(before,anchor,cursor,insertion,limit)? { return None; }
    let mut bounds=insertion.char_indices().map(|(offset,_)| offset).collect::<Vec<_>>();
    bounds.push(insertion.len());
    let count=bounds.partition_point(|&offset| paste_within(before,anchor,cursor,&insertion[..offset],limit)==Some(true));
    let accepted=if count==0 {0} else {bounds[count-1]};
    let mut corrected=String::with_capacity(prefix.len()+accepted+suffix.len());
    corrected.push_str(prefix);
    corrected.push_str(&insertion[..accepted]);
    corrected.push_str(suffix);
    Some((corrected,start+accepted))
}
#[cfg(windows)]
pub(crate) fn clipboard_text() -> Result<Option<String>, ()> {
    use windows::Win32::{Foundation::HGLOBAL, System::{
        DataExchange::{CloseClipboard, GetClipboardData, IsClipboardFormatAvailable, OpenClipboard},
        Memory::{GlobalLock, GlobalSize, GlobalUnlock},
    }};
    const CF_UNICODETEXT: u32 = 13;
    unsafe {
        OpenClipboard(None).map_err(|_| ())?;
        struct ClipboardGuard;
        impl Drop for ClipboardGuard { fn drop(&mut self) { let _ = unsafe { CloseClipboard() }; } }
        let _clipboard = ClipboardGuard;
        if IsClipboardFormatAvailable(CF_UNICODETEXT).is_err() { return Ok(None); }
        let handle = GetClipboardData(CF_UNICODETEXT).map_err(|_| ())?;
        let memory = HGLOBAL(handle.0);
        let bytes = GlobalSize(memory);
        if bytes < 2 || bytes > 16 * 1024 * 1024 || bytes % 2 != 0 { return Err(()); }
        let ptr = GlobalLock(memory).cast::<u16>();
        if ptr.is_null() { return Err(()); }
        let data = std::slice::from_raw_parts(ptr, bytes / 2);
        let result = data.iter().position(|&ch| ch == 0)
            .and_then(|end| String::from_utf16(&data[..end]).ok()).ok_or(());
        let _ = GlobalUnlock(memory);
        result.map(Some)
    }
}
