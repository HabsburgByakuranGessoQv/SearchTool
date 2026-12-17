//! Result row gestures and Windows OLE drag source. Never offer move.
use super::{desktop_shell, require, Result, SearchWindow};
use slint::{ComponentHandle, Model};
use std::{sync::{Arc, atomic::{AtomicBool, Ordering}}, time::{Duration, Instant}};
use windows::{core::{implement, w, BOOL, HRESULT, PCWSTR}, Win32::{
    Foundation::{HANDLE, HWND, POINT, DRAGDROP_S_CANCEL, DRAGDROP_S_DROP, DRAGDROP_S_USEDEFAULTCURSORS, S_OK},
    System::{Ole::{DoDragDrop, IDropSource, IDropSource_Impl, DROPEFFECT, DROPEFFECT_COPY, DROPEFFECT_LINK},
        SystemServices::MODIFIERKEYS_FLAGS},
    UI::{HiDpi::{GetDpiForWindow, GetSystemMetricsForDpi},
        Input::KeyboardAndMouse::{GetAsyncKeyState, GetCapture, GetDoubleClickTime, ReleaseCapture},
        WindowsAndMessaging::{GA_ROOTOWNER, GetAncestor, GetPropW, SetPropW, RemovePropW, GetCursorPos, GetSystemMetrics, GetWindowThreadProcessId, WindowFromPoint, SM_SWAPBUTTON, SM_CXDRAG, SM_CYDRAG,
            SM_CXDOUBLECLK, SM_CYDOUBLECLK}},
}};

fn swapped() -> bool { unsafe { GetSystemMetrics(SM_SWAPBUTTON) != 0 } }
pub(super) fn pressed() -> bool { unsafe { GetAsyncKeyState(if swapped() { 2 } else { 1 }) < 0 } }

fn beyond(origin: POINT, now: POINT, width: i32, height: i32) -> bool {
    origin.x.abs_diff(now.x) >= width.max(1) as u32 || origin.y.abs_diff(now.y) >= height.max(1) as u32
}

pub(super) struct Press {
    key: String,
    pub revision: String,
    pub gesture: i32,
    pub selected: Vec<String>,
    point: POINT,
    time: Instant,
    dpi: u32,
    single: bool,
}

impl Press {
    pub fn capture(ui: &SearchWindow, key: String, previous: Option<&Self>) -> Result<Self> {
        let mut point = POINT::default();
        let hwnd = desktop_shell::window_hwnd(ui.window())?;
        unsafe { GetCursorPos(&mut point)?; }
        let dpi = unsafe { GetDpiForWindow(hwnd) };
        let revision = ui.get_page_revision().to_string();
        let time = Instant::now();
        let repeated = previous.is_some_and(|old| old.key == key && old.revision == revision &&
            time.duration_since(old.time).as_millis() <= unsafe { GetDoubleClickTime() } as u128 &&
            !beyond(old.point, point, unsafe { GetSystemMetricsForDpi(SM_CXDOUBLECLK, dpi) } / 2,
                unsafe { GetSystemMetricsForDpi(SM_CYDOUBLECLK, dpi) } / 2));
        Ok(Self { key, point, dpi, time, single: !repeated, revision,
            gesture: ui.get_result_gesture_request(), selected: selected(ui) })
    }

    pub fn ready(&self, ui: &SearchWindow, key: &str) -> bool {
        let mut now = POINT::default();
        self.single && self.key == key && ui.get_page_revision() == self.revision.as_str() &&
            ui.get_result_gesture_request() == self.gesture && pressed() &&
            unsafe { GetCursorPos(&mut now) }.is_ok() &&
            beyond(self.point, now, unsafe { GetSystemMetricsForDpi(SM_CXDRAG, self.dpi) },
                unsafe { GetSystemMetricsForDpi(SM_CYDRAG, self.dpi) }) && selected(ui) == self.selected
    }
}

fn selected(ui: &SearchWindow) -> Vec<String> {
    ui.get_results().iter().filter(|row| row.checked).map(|row| row.key.to_string()).collect()
}

pub(super) fn watch(token: Arc<AtomicBool>, ui: slint::Weak<SearchWindow>) {
    slint::Timer::single_shot(Duration::from_millis(200), move || {
        if token.load(Ordering::Acquire) { return; }
        if !pressed() || !ui.upgrade().is_some_and(|u| u.get_result_drag_running()) {
            token.store(true, Ordering::Release);
        } else { watch(token, ui); }
    });
}

// Winit exposes only the dropped paths, so the receiving window cannot
// inspect FileSearch.ResultFiles after a native drop has been dispatched.
const RESULT_WINDOW: PCWSTR = w!("FileSearch.ResultFiles.Window");

pub(super) fn mark_window(hwnd: HWND) -> windows::core::Result<()> {
    unsafe { SetPropW(hwnd, RESULT_WINDOW, Some(HANDLE(hwnd.0))) }
}

pub(super) fn unmark_window(hwnd: HWND) {
    unsafe { let _ = RemovePropW(hwnd, RESULT_WINDOW); }
}

fn allowed_target(process: u32, marked: bool) -> bool {
    process != 0 && process != std::process::id() && !marked
}

fn outside_application() -> bool {
    let mut point = POINT::default();
    let mut process = 0;
    unsafe {
        if GetCursorPos(&mut point).is_err() { return false; }
        let window = WindowFromPoint(point);
        if GetWindowThreadProcessId(window, Some(&mut process)) == 0 { return false; }
        let owner = GetAncestor(window, GA_ROOTOWNER);
        !owner.0.is_null() && allowed_target(process, !GetPropW(owner, RESULT_WINDOW).0.is_null())
    }
}

#[test]
fn drag_does_not_route_back_to_our_window_or_another_marked_instance() {
    let own = std::process::id();
    let other = if own == 1 { 2 } else { 1 };
    assert!(!allowed_target(0, false));
    assert!(!allowed_target(own, false));
    assert!(!allowed_target(other, true));
    assert!(allowed_target(other, false));
}

#[implement(IDropSource)]
struct Source { button: u32, allowed: fn() -> bool }
impl IDropSource_Impl for Source_Impl {
    fn QueryContinueDrag(&self, escape: BOOL, state: MODIFIERKEYS_FLAGS) -> HRESULT {
        if escape.as_bool() { DRAGDROP_S_CANCEL }
        else if state.0 & self.button == 0 {
            if (self.allowed)() { DRAGDROP_S_DROP } else { DRAGDROP_S_CANCEL }
        }
        else { S_OK }
    }
    fn GiveFeedback(&self, _: DROPEFFECT) -> HRESULT { DRAGDROP_S_USEDEFAULTCURSORS }
}

pub(super) fn run(ui: &SearchWindow, content: super::result_clipboard::Contents) -> Result<bool> {
    use super::{virtual_stream, result_clipboard::Contents};
    if !pressed() { return Ok(false); }
    let _apartment = virtual_stream::Apartment::enter()?;
    let (data, effects) = match content {
        Contents::Virtual(files) => (virtual_stream::virtual_drag(files)?, DROPEFFECT_COPY),
        Contents::Files(paths) => (virtual_stream::ordinary_drag(&paths)?, DROPEFFECT_COPY | DROPEFFECT_LINK),
        Contents::Text(_) => return Err("请从本页选中的文件开始拖动。".into()),
    };
    let hwnd = desktop_shell::window_hwnd(ui.window())?;
    if unsafe { GetCapture() } == hwnd { unsafe { ReleaseCapture()?; } }
    if !pressed() { return Ok(false); }
    let source: IDropSource = Source { button: if swapped() { 2 } else { 1 }, allowed: outside_application }.into();
    let mut effect = DROPEFFECT::default();
    let status = unsafe { DoDragDrop(&data, &source, effects, &mut effect) };
    if status == DRAGDROP_S_CANCEL { return Ok(false); }
    status.ok()?;
    require(status == DRAGDROP_S_DROP, "无法完成拖出。")?;
    Ok(effect.0 & effects.0 != 0)
}

#[test]
fn drag_threshold_escape_release_and_swapped_buttons() {
    let start = POINT { x: -15, y: 12 };
    assert!(!beyond(start, POINT { x: -12, y: 7 }, 4, 6));
    assert!(beyond(start, POINT { x: -19, y: 12 }, 4, 6));
    assert!(beyond(start, POINT { x: -15, y: 18 }, 4, 6));
    for button in [1, 2] {
        let source: IDropSource = Source { button, allowed: || true }.into();
        let own: IDropSource = Source { button, allowed: || false }.into();
        assert_eq!(unsafe { own.QueryContinueDrag(false, MODIFIERKEYS_FLAGS(0)) }, DRAGDROP_S_CANCEL);
        unsafe {
            assert_eq!(source.QueryContinueDrag(true, MODIFIERKEYS_FLAGS(button)), DRAGDROP_S_CANCEL);
            assert_eq!(source.QueryContinueDrag(false, MODIFIERKEYS_FLAGS(button | 12)), S_OK);
            assert_eq!(source.QueryContinueDrag(false, MODIFIERKEYS_FLAGS(3 - button)), DRAGDROP_S_DROP);
            assert_eq!(source.GiveFeedback(DROPEFFECT_COPY), DRAGDROP_S_USEDEFAULTCURSORS);
        }
    }
}
