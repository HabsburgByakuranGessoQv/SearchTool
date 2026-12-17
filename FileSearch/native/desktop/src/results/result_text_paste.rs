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
#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn range_limits_account_for_selection_utf16_and_composition() {
        for limit in [10, 19, 24] {
            let full="x".repeat(limit);
            assert_eq!(paste_within(&full,limit,limit,"a",limit),Some(false));
            assert_eq!(paste_within(&full,0,1,"😀",limit),Some(false));
            assert_eq!(paste_within(&full,0,2,"😀",limit),Some(true));
            let before="x".repeat(limit-1);
            let after=format!("{before}你好");
            let (fixed,caret)=limit_composition_to(&before,&after,limit-1,limit-1,limit).unwrap();
            assert_eq!(fixed,format!("{before}你"));
            assert_eq!(caret,limit-1+"你".len());
        }
    }
    #[test]
    fn composition_keeps_old_text_and_fits_replacement() {
        let before=format!("{}尾", "x".repeat(8190));
        let after=format!("{}你好尾", "x".repeat(8190));
        let (fixed,caret)=limit_composition(&before,&after,8190,8190).unwrap();
        assert_eq!(fixed,format!("{}你尾", "x".repeat(8190)));
        assert_eq!(caret,8193);
        let before=format!("{}旧尾", "x".repeat(8190));
        let after=format!("{}你好尾", "x".repeat(8190));
        let (fixed,caret)=limit_composition(&before,&after,8190,8193).unwrap();
        assert_eq!(fixed,format!("{}你尾", "x".repeat(8190)));
        assert_eq!(caret,8193);
        assert!(limit_composition("abc","changed",1,1).is_none());
    }
    #[test]
    fn respects_selection_utf16_and_line_endings() {
        assert_eq!(paste_within_limit("", 0, 0, &"x".repeat(8192)), Some(true));
        assert_eq!(paste_within_limit("", 0, 0, &"x".repeat(8193)), Some(false));
        assert_eq!(paste_within_limit("old", 0, 3, &"😀".repeat(4096)), Some(true));
        assert_eq!(paste_within_limit("old", 0, 3, &"😀".repeat(4097)), Some(false));
        assert_eq!(paste_within_limit(&"x".repeat(8191), 8191, 8191, "\n"), Some(false));
        assert_eq!(paste_within_limit(&"x".repeat(8190), 8190, 8190, "\r\n"), Some(true));
        assert_eq!(paste_within_limit("中a", 1, 3, "x"), None);
        assert_eq!(paste_within_limit("中a", 4, 0, "x"), Some(true));
    }
}
