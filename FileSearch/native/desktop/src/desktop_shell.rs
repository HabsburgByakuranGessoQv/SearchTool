use super::{desktop_preferences::Reminders, job_control::Phase, submit, Command, CompletionNotice, tray_jobs, Result, SearchWindow};
use raw_window_handle::{HasWindowHandle, RawWindowHandle};
use slint::{
    winit_030::{
        winit::{self, dpi::{PhysicalPosition, PhysicalSize}, event::{ElementState, Ime, MouseButton, TouchPhase, WindowEvent}, platform::windows::{IconExtWindows, WindowAttributesExtWindows, WindowExtWindows}, window::{Icon, WindowButtons}},
        EventResult, WinitWindowAccessor,
    },
    ComponentHandle,
};
use std::{cell::{Cell, RefCell}, fs, io, mem::size_of, path::{Path, PathBuf}, rc::Rc, sync::mpsc::SyncSender, time::Duration};
use windows::{core::{w, BOOL, HSTRING, PCWSTR}, Win32::{
    Foundation::{HANDLE, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM},
    Graphics::Gdi::{ClientToScreen, GetMonitorInfoW, GetSysColor, MonitorFromWindow, MONITORINFO, MONITOR_DEFAULTTONEAREST,
        COLOR_BTNTEXT, COLOR_BTNFACE, COLOR_GRAYTEXT, COLOR_HIGHLIGHT, COLOR_HIGHLIGHTTEXT, COLOR_WINDOW, COLOR_WINDOWTEXT},
    System::{
        Diagnostics::Debug::MessageBeep,
        Shutdown::{ShutdownBlockReasonCreate, ShutdownBlockReasonDestroy},
        StationsAndDesktops::{GetThreadDesktop, GetUserObjectInformationW, UOI_IO},
        Threading::{GetCurrentThreadId, SetProcessShutdownParameters},
    },
    UI::{Accessibility::{HCF_HIGHCONTRASTON, HIGHCONTRASTW}, HiDpi::{GetDpiForSystem, GetDpiForWindow, GetSystemMetricsForDpi},
    Input::KeyboardAndMouse::{EnableWindow, IsWindowEnabled, SetActiveWindow},
    Shell::{DefSubclassProc, RemoveWindowSubclass, SetWindowSubclass, Shell_NotifyIconGetRect,
        Shell_NotifyIconW, NIF_ICON, NIF_INFO, NIF_MESSAGE, NIF_REALTIME, NIF_SHOWTIP, NIF_TIP,
        NIIF_NOSOUND, NIIF_RESPECT_QUIET_TIME, NIM_ADD, NIM_DELETE, NIM_MODIFY,
        NIM_SETFOCUS, NIM_SETVERSION, NIN_BALLOONUSERCLICK, NOTIFYICONDATAW, NOTIFYICONIDENTIFIER, NOTIFYICON_VERSION_4,
        NOTIFY_ICON_MESSAGE},
    WindowsAndMessaging::{AppendMenuW, CreateIconFromResourceEx, CreatePopupMenu, DestroyIcon,
        DestroyMenu, GetCursorPos, GetForegroundWindow, GetLastActivePopup, GetWindow, GetWindowLongPtrW, GetWindowPlacement, GetWindowRect, GetWindowThreadProcessId, IsIconic, IsWindowVisible, IsZoomed, KillTimer, MessageBoxW,
        PostMessageW, RegisterWindowMessageW, SetForegroundWindow, SetTimer, SetWindowLongPtrW, SetWindowPlacement, SetWindowPos, ShowWindow, TrackPopupMenu, GWL_EXSTYLE, GWL_STYLE, GW_ENABLEDPOPUP, GW_OWNER, GWLP_HWNDPARENT, SWP_FRAMECHANGED, SWP_NOACTIVATE, SWP_NOZORDER,
        HICON, IMAGE_FLAGS, MF_GRAYED, MF_SEPARATOR, MF_STRING, HMENU, MF_BYPOSITION, InsertMenuW, ModifyMenuW, DeleteMenu,
        IDCANCEL, IDNO, IDOK, IDYES, MB_DEFBUTTON2, MB_ICONINFORMATION, MB_ICONQUESTION, MB_ICONWARNING, MB_OK, MB_OKCANCEL, MB_SETFOREGROUND, MB_YESNO, MB_YESNOCANCEL, MESSAGEBOX_RESULT, MESSAGEBOX_STYLE,
        SM_CXICON, SM_CXSMICON, SM_CYICON, SM_CYSMICON, SW_HIDE, SW_RESTORE, SW_SHOW, SW_SHOWMAXIMIZED, SW_SHOWMINNOACTIVE, SW_SHOWNOACTIVATE, SW_SHOWNA,
        TPM_NONOTIFY, TPM_RETURNCMD, TPM_RIGHTBUTTON,
        WINDOWPLACEMENT, WPF_RESTORETOMAXIMIZED, WS_EX_NOACTIVATE, WS_MAXIMIZE,
        SPI_GETHIGHCONTRAST, SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS, SystemParametersInfoW,
        WM_ACTIVATE, WM_ACTIVATEAPP, WM_APP, WM_CONTEXTMENU, WM_ENDSESSION, WM_HOTKEY, WM_LBUTTONUP, WM_NCDESTROY, WM_NULL, WM_QUERYENDSESSION, WM_SYSCOLORCHANGE, WM_THEMECHANGED, WM_TIMER}}
}};

pub(super) fn export_contrast() -> super::ExportContrast {
    let mut settings = HIGHCONTRASTW { cbSize: size_of::<HIGHCONTRASTW>() as u32, ..Default::default() };
    // The scheme pointer returned by SPI_GETHIGHCONTRAST remains owned by Windows.
    let result = unsafe { SystemParametersInfoW(SPI_GETHIGHCONTRAST, settings.cbSize,
        Some((&mut settings as *mut HIGHCONTRASTW).cast()), SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS(0)) };
    if result.is_err() || !settings.dwFlags.contains(HCF_HIGHCONTRASTON) {
        return super::ExportContrast::default();
    }
    let color = |index| {
        let rgb = unsafe { GetSysColor(index) };
        slint::Color::from_rgb_u8(rgb as u8, (rgb >> 8) as u8, (rgb >> 16) as u8)
    };
    super::ExportContrast {
        active: true,
        window: color(COLOR_WINDOW),
        text: color(COLOR_WINDOWTEXT),
        face: color(COLOR_BTNFACE),
        face_text: color(COLOR_BTNTEXT),
        disabled: color(COLOR_GRAYTEXT),
        highlight: color(COLOR_HIGHLIGHT),
        highlight_text: color(COLOR_HIGHLIGHTTEXT),
    }
}

fn window_icons(dpi: u32) -> (Option<Icon>, Option<Icon>) {
    let load = |width, height| Icon::from_resource(101, Some(PhysicalSize::new(
        unsafe { GetSystemMetricsForDpi(width, dpi) }.max(1) as u32,
        unsafe { GetSystemMetricsForDpi(height, dpi) }.max(1) as u32,
    ))).ok();
    (load(SM_CXSMICON, SM_CYSMICON), load(SM_CXICON, SM_CYICON))
}

thread_local! {
    // Only windows which disabled their owner participate; detached previews stay modeless.
    static MODAL_WINDOWS: RefCell<Vec<(HWND, HWND)>> = const { RefCell::new(Vec::new()) };
    static EXIT_NOTICE_OPEN: Cell<bool> = const { Cell::new(false) };
    static CREATE_INACTIVE_WINDOW: Cell<bool> = const { Cell::new(false) };
}

pub(super) fn new_inactive_window<T: ComponentHandle>(
    new: impl FnOnce() -> std::result::Result<T, slint::PlatformError>,
) -> std::result::Result<T, slint::PlatformError> {
    let previous = CREATE_INACTIVE_WINDOW.replace(true);
    let view = new();
    if let Ok(view) = &view { let _ = view.window(); }
    CREATE_INACTIVE_WINDOW.set(previous);
    view
}

// Winit still passes Alt+Space to the Windows system menu. Do not also
// dispatch it to Slint checkboxes, buttons or the focused rule grid.
struct SystemMenuShortcut(Option<winit::window::WindowId>);

impl slint::winit_030::CustomApplicationHandler for SystemMenuShortcut {
    fn window_event(&mut self, _: &winit::event_loop::ActiveEventLoop,
        id: winit::window::WindowId, _: Option<&winit::window::Window>,
        _: Option<&slint::Window>, event: &WindowEvent) -> EventResult {
        use winit::keyboard::{KeyCode, PhysicalKey};
        match event {
            WindowEvent::ModifiersChanged(modifiers) => {
                let keys = modifiers.state();
                self.0 = (keys.alt_key() && !keys.control_key()).then_some(id);
            }
            WindowEvent::Focused(false) | WindowEvent::Destroyed if self.0 == Some(id) => self.0 = None,
            WindowEvent::KeyboardInput { event, .. } if self.0 == Some(id)
                && event.state == ElementState::Pressed
                && event.physical_key == PhysicalKey::Code(KeyCode::Space) => return EventResult::PreventDefault,
            _ => {}
        }
        EventResult::Propagate
    }
}

pub(super) fn install_window_icons() -> Result<()> {
    // Winit sets DPI awareness before this hook runs and owns both icon handles.
    slint::BackendSelector::new()
        .with_winit_custom_application_handler(SystemMenuShortcut(None))
        .with_winit_window_attributes_hook(|attributes| {
            let attributes = if CREATE_INACTIVE_WINDOW.get() { attributes.with_active(false) } else { attributes };
            let (small, large) = window_icons(unsafe { GetDpiForSystem() });
            if small.is_none() && large.is_none() {
                return attributes;
            }
            attributes.with_window_icon(small).with_taskbar_icon(large)
        })
        .select()?;
    Ok(())
}

fn refresh_window_icons(window: &slint::Window, event: &WindowEvent, last_dpi: &mut u32) {
    if *last_dpi != 0 && !matches!(event, WindowEvent::ScaleFactorChanged { .. }) {
        return;
    }
    window.with_winit_window(|native| {
        let Ok(handle) = native.window_handle() else { return; };
        let RawWindowHandle::Win32(handle) = handle.as_raw() else { return; };
        let dpi = unsafe { GetDpiForWindow(HWND(handle.hwnd.get() as *mut _)) };
        if dpi == 0 || dpi == *last_dpi {
            return;
        }
        *last_dpi = dpi;
        let (small, large) = window_icons(dpi);
        if let Some(small) = small {
            native.set_window_icon(Some(small));
        }
        if let Some(large) = large {
            native.set_taskbar_icon(Some(large));
        }
    });
}

pub(super) fn track_window_icons(window: &slint::Window) {
    track_window_icons_with(window, |_, _| {});
}

pub(super) fn track_window_icons_with(window: &slint::Window,
    mut observe: impl FnMut(&slint::Window, &WindowEvent) + 'static,
) {
    let mut dpi = 0;
    window.on_winit_window_event(move |window, event| {
        refresh_window_icons(window, event, &mut dpi);
        observe(window, event);
        EventResult::Propagate
    });
}

pub(super) fn pointer_press(window: &slint::Window, event: &WindowEvent,
    cursor: &mut Option<PhysicalPosition<f64>>,
) -> Option<(f32, f32)> {
    let position = match event {
        WindowEvent::CursorMoved { position, .. } => {
            *cursor = Some(*position);
            return None;
        }
        WindowEvent::MouseInput { state: ElementState::Pressed, .. } => (*cursor)?,
        WindowEvent::Touch(touch) if touch.phase == TouchPhase::Started => touch.location,
        _ => return None,
    }.to_logical::<f32>(f64::from(window.scale_factor()));
    Some((position.x, position.y))
}

const ACTIVITY_RECOVERY: &str = "activity-recovery.fsactivity";

pub(super) fn has_unresolved_activity_recovery(data: &Path) -> io::Result<bool> {
    match fs::symlink_metadata(data.join(ACTIVITY_RECOVERY)) {
        Ok(_) => return Ok(true),
        Err(error) if error.kind() == io::ErrorKind::NotFound => {}
        Err(error) => return Err(error),
    }

    let entries = match fs::read_dir(data) {
        Ok(entries) => entries,
        Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(false),
        Err(error) => return Err(error),
    };
    for entry in entries {
        let entry = entry?;
        let name = entry.file_name();
        let Some(name) = name.to_str() else { continue; };
        let Some((stem, suffix)) = name.rsplit_once('.') else { continue; };
        let Some((base, id)) = stem.rsplit_once('.') else { continue; };
        if base.eq_ignore_ascii_case(ACTIVITY_RECOVERY)
            && suffix.eq_ignore_ascii_case("tmp")
            && id.len() == 32 && id.as_bytes().iter().all(u8::is_ascii_hexdigit)
            && !entry.file_type()?.is_dir()
        {
            return Ok(true);
        }
    }
    Ok(false)
}

#[cfg(test)]
#[test]
fn activity_recovery_exit_honors_checkpoints_and_pending_records() -> Result<()> {
    let data = std::env::temp_dir().join(format!("searchtool-activity-exit-{}", super::new_guid()?));
    assert!(!has_unresolved_activity_recovery(&data)?);
    fs::create_dir(&data)?;
    let lock = data.join(format!("{ACTIVITY_RECOVERY}.lock"));
    let unrelated = data.join(format!("{ACTIVITY_RECOVERY}.other.tmp"));
    let pending = data.join("ACTIVITY-RECOVERY.FSACTIVITY.0123456789abcdef0123456789abcdef.TMP");
    let checkpoint = data.join(ACTIVITY_RECOVERY);
    fs::write(&lock, [])?;
    fs::write(&unrelated, [])?;
    fs::create_dir(&pending)?;
    assert!(!has_unresolved_activity_recovery(&data)?);
    fs::remove_dir(&pending)?;
    fs::write(&pending, b"partial record")?;
    assert!(has_unresolved_activity_recovery(&data)?);
    assert_eq!(fs::read(&pending)?, b"partial record");
    fs::remove_file(&pending)?;
    fs::write(&checkpoint, b"unreadable record")?;
    assert!(has_unresolved_activity_recovery(&data)?);
    assert_eq!(fs::read(&checkpoint)?, b"unreadable record");
    for path in [checkpoint, unrelated, lock] { fs::remove_file(path)?; }
    fs::remove_dir(data)?;
    Ok(())
}

pub(super) enum ExitPrompt {
    ActivityRecovery(String),
    ActiveScan,
    Retry,
}

pub(super) fn main_hwnd(ui: &SearchWindow) -> Result<HWND> {
    window_hwnd(ui.window())
}

pub(super) fn show_main_window_in_work_area(ui: &SearchWindow) -> Result<()> {
    ui.show()?;
    fit_main_window_to_work_area(ui);
    Ok(())
}

pub(super) fn wire_window_layout(ui: &SearchWindow, data: &Path, fields: &serde_json::Map<String, serde_json::Value>) {
    use super::desktop_preferences::{self, WindowLayout};
    let saved = WindowLayout::read(fields);
    if let Some(layout) = saved {
        ui.set_result_preview_right_fraction(layout.preview_fraction as f32);
        ui.set_result_preview_below_fraction(layout.below_fraction as f32);
        ui.set_result_preview_below(layout.preview_below);
    }
    let opening = Cell::new(None);
    let data = data.to_owned();
    let weak = ui.as_weak();
    ui.on_window_layout(move |closing| {
        let Some(ui) = weak.upgrade() else { return };
        if closing != opening.get().is_some() { return; }
        let Ok(hwnd) = main_hwnd(&ui) else { return };
        let scale = unsafe { GetDpiForWindow(hwnd) } as f64 / 96.;
        if scale <= 0. { return; }
        if !closing {
            if let Some(layout) = saved {
                let mut monitor = MONITORINFO { cbSize: size_of::<MONITORINFO>() as u32, ..Default::default() };
                unsafe {
                    if !GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), &mut monitor).as_bool() { return; }
                    let work = monitor.rcWork;
                    let width = ((layout.width.max(560.) * scale).round() as i32).min(work.right - work.left);
                    let height = ((layout.height.max(390.) * scale).round() as i32).min(work.bottom - work.top);
                    let _ = SetWindowPos(hwnd, None, work.left + (work.right - work.left - width) / 2,
                        work.top + (work.bottom - work.top - height) / 2, width, height, SWP_NOACTIVATE | SWP_NOZORDER);
                }
            }
        }
        // Read normal bounds even when exiting from the tray or a maximized window.
        let mut placement = WINDOWPLACEMENT { length: size_of::<WINDOWPLACEMENT>() as u32, ..Default::default() };
        if unsafe { GetWindowPlacement(hwnd, &mut placement) }.is_err() { return; }
        let rect = placement.rcNormalPosition;
        let current = WindowLayout {
            width: (rect.right - rect.left) as f64 / scale,
            height: (rect.bottom - rect.top) as f64 / scale,
            preview_fraction: ui.get_result_preview_right_fraction() as f64,
            below_fraction: ui.get_result_preview_below_fraction() as f64,
            preview_below: ui.get_result_preview_below(),
        };
        let Some(initial) = opening.get() else { opening.set(Some(current)); return };
        if let Some(layout) = current.changed(initial, saved) {
            if let Err(error) = desktop_preferences::update(&data, |fields| {
                super::require(WindowLayout::read(fields) == saved, "窗口布局已由其他窗口更改。")?;
                fields.insert("windowLayout".into(), serde_json::json!(layout));
                Ok(true)
            }) {
                warn_owned(ui.window(), "退出 SearchTool", &format!("窗口布局未能保存。{error}"));
            }
        }
    });
}

pub(super) fn fit_main_window_to_work_area(ui: &SearchWindow) {
    let Ok(hwnd) = main_hwnd(ui) else { return };
    let mut bounds = RECT::default();
    let mut monitor = MONITORINFO { cbSize: size_of::<MONITORINFO>() as u32, ..Default::default() };
    unsafe {
        if GetWindowRect(hwnd, &mut bounds).is_err() { return; }
        let screen = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if !GetMonitorInfoW(screen, &mut monitor).as_bool() { return; }
        let work = monitor.rcWork;
        if bounds.left < work.left || bounds.top < work.top || bounds.right > work.right || bounds.bottom > work.bottom {
            let width = (bounds.right - bounds.left).min(work.right - work.left);
            let height = (bounds.bottom - bounds.top).min(work.bottom - work.top);
            let x = work.left + (work.right - work.left - width) / 2;
            let y = work.top + (work.bottom - work.top - height) / 2;
            let _ = SetWindowPos(hwnd, None, x, y, width, height, SWP_NOACTIVATE | SWP_NOZORDER);
        }
    }
    ui.invoke_window_layout(false);
}

pub(super) fn window_hwnd(window: &slint::Window) -> Result<HWND> {
    let provider = window.window_handle();
    let handle = provider.window_handle()?;
    let RawWindowHandle::Win32(handle) = handle.as_raw() else {
        return Err("无法确认原生窗口".into());
    };
    Ok(HWND(handle.hwnd.get() as *mut _))
}

pub(super) fn screen_point(window: &slint::Window, x: f32, y: f32) -> Result<(i32, i32)> {
    let owner = window_hwnd(window)?;
    let scale = window.scale_factor();
    super::require(x.is_finite() && y.is_finite(), "无法确认系统菜单位置。")?;
    let mut point = POINT { x: (x * scale).round() as i32, y: (y * scale).round() as i32 };
    super::require(unsafe { ClientToScreen(owner, &mut point).as_bool() }, "无法确认系统菜单位置。")?;
    Ok((point.x, point.y))
}

pub(super) fn show_modeless_owned_window(owner: &slint::Window, window: &slint::Window) -> Result<()> {
    let owner = window_hwnd(owner)?;
    let child = window_hwnd(window)?;
    unsafe { SetWindowLongPtrW(child, GWLP_HWNDPARENT, owner.0 as isize); }
    super::require(unsafe { GetWindow(child, GW_OWNER) }.ok() == Some(owner), "无法确认独立查看的所属窗口")?;
    if !window.is_visible() {
        window.show()?;
        if let Err(error) = center_owned_window(owner, child, 0) {
            let _ = window.hide();
            return Err(error);
        }
    }
    unsafe {
        if IsIconic(child).as_bool() { let _ = ShowWindow(child, SW_RESTORE); }
        let _ = SetForegroundWindow(child);
    }
    Ok(())
}

fn detached_placement(hwnd: HWND) -> Result<(WINDOWPLACEMENT, Option<RECT>)> {
    let mut placement = WINDOWPLACEMENT { length: size_of::<WINDOWPLACEMENT>() as u32, ..Default::default() };
    unsafe { GetWindowPlacement(hwnd, &mut placement)?; }
    let normal = placement.rcNormalPosition;
    super::require(normal.right > normal.left && normal.bottom > normal.top, "无法确认独立窗口的还原位置")?;
    let visible = if unsafe { IsIconic(hwnd) }.as_bool() {
        placement.showCmd = SW_SHOWMINNOACTIVE.0 as u32;
        None
    } else {
        let mut bounds = RECT::default();
        unsafe { GetWindowRect(hwnd, &mut bounds)?; }
        placement.showCmd = if unsafe { IsZoomed(hwnd) }.as_bool() { SW_SHOWMAXIMIZED } else { SW_SHOWNA }.0 as u32;
        Some(bounds)
    };
    Ok((placement, visible))
}

fn same_detached_placement(hwnd: HWND, expected: &(WINDOWPLACEMENT, Option<RECT>)) -> bool {
    detached_placement(hwnd).is_ok_and(|(current, bounds)| {
        current.showCmd == expected.0.showCmd && current.rcNormalPosition == expected.0.rcNormalPosition &&
            (current.flags & WPF_RESTORETOMAXIMIZED) == (expected.0.flags & WPF_RESTORETOMAXIMIZED) &&
            bounds == expected.1
    })
}

pub(super) fn show_detached_replacement(owner: &slint::Window, source: isize, window: &slint::Window) -> Result<()> {
    let owner = window_hwnd(owner)?;
    let source = HWND(source as *mut _);
    let child = window_hwnd(window)?;
    super::require(unsafe { IsWindowVisible(source) }.as_bool() &&
        unsafe { GetWindow(source, GW_OWNER) }.ok() == Some(owner), "无法确认原独立窗口")?;
    let placement = detached_placement(source)?;
    let foreground = unsafe { GetForegroundWindow() };
    let style = unsafe {
        SetWindowLongPtrW(child, GWLP_HWNDPARENT, owner.0 as isize);
        GetWindowLongPtrW(child, GWL_EXSTYLE)
    };
    super::require(unsafe { GetWindow(child, GW_OWNER) }.ok() == Some(owner), "无法确认独立查看的所属窗口")?;
    unsafe { SetWindowLongPtrW(child, GWL_EXSTYLE, style | WS_EX_NOACTIVATE.0 as isize); }
    let shown = (|| -> Result<()> {
        let mut hidden = placement.0;
        hidden.showCmd = SW_HIDE.0 as u32;
        unsafe { SetWindowPlacement(child, &hidden)?; }
        super::require(unsafe { GetForegroundWindow() } == foreground, "准备独立窗口位置时前台焦点发生变化")?;
        window.show()?;
        super::require(unsafe { GetForegroundWindow() } == foreground, "首次显示独立窗口时前台焦点发生变化")?;
        let mut restored = placement.0;
        let mut position_flags = SWP_NOACTIVATE | SWP_NOZORDER;
        if restored.showCmd == SW_SHOWMAXIMIZED.0 as u32 {
            // SW_SHOWMAXIMIZED activates the window. Preserve its normal restore
            // rectangle while applying the maximized style and bounds without activation.
            unsafe {
                let child_style = GetWindowLongPtrW(child, GWL_STYLE);
                SetWindowLongPtrW(child, GWL_STYLE, child_style | WS_MAXIMIZE.0 as isize);
            }
            restored.showCmd = SW_SHOWNA.0 as u32;
            position_flags |= SWP_FRAMECHANGED;
        }
        unsafe { SetWindowPlacement(child, &restored)?; }
        if let Some(bounds) = placement.1 {
            unsafe {
                SetWindowPos(child, None, bounds.left, bounds.top, bounds.right - bounds.left,
                    bounds.bottom - bounds.top, position_flags)?;
            }
        }
        super::require(unsafe { IsWindowVisible(child) }.as_bool() &&
            unsafe { GetWindow(child, GW_OWNER) }.ok() == Some(owner) &&
            same_detached_placement(source, &placement) && same_detached_placement(child, &placement),
            "无法确认独立窗口的交接位置")?;
        super::require(unsafe { GetForegroundWindow() } == foreground, "独立窗口交接改变了前台焦点")
    })();
    unsafe { SetWindowLongPtrW(child, GWL_EXSTYLE, style); }
    shown?;
    if foreground == source {
        unsafe { let _ = SetForegroundWindow(child); }
        super::require(unsafe { GetForegroundWindow() } == child, "未能把前台焦点交给新独立窗口")?;
    }
    Ok(())
}

pub(super) fn show_owned_window(ui: &SearchWindow, window: &slint::Window) -> Result<()> {
    show_window_owned_by(ui.window(), ui.window(), window)
}

pub(super) fn show_rule_delete_window(ui: &SearchWindow, window: &slint::Window) -> Result<()> {
    show_owned_window(ui, window)?;
    if window.with_winit_window(|native| {
        native.set_resizable(false);
        native.set_enabled_buttons(WindowButtons::CLOSE);
        native.set_skip_taskbar(true);
    }).is_none() {
        hide_owned_window(ui, window);
        return Err("无法设置删除确认窗口的按钮".into());
    }
    Ok(())
}

pub(super) fn show_window_owned_by(owner: &slint::Window, active: &slint::Window, window: &slint::Window) -> Result<()> {
    show_centered_owned_window(owner, active, window, 0)
}

pub(super) fn show_window_owned_by_rounded(owner: &slint::Window, active: &slint::Window, window: &slint::Window) -> Result<()> {
    show_centered_owned_window(owner, active, window, 1)
}

fn show_centered_owned_window(owner: &slint::Window, active: &slint::Window, window: &slint::Window, center_offset: i32) -> Result<()> {
    let owner = window_hwnd(owner)?;
    let blocked = window_hwnd(active)?;
    let child = window_hwnd(window)?;
    super::require(unsafe { IsWindowEnabled(blocked) }.as_bool(), "原窗口已有对话框")?;
    unsafe { SetWindowLongPtrW(child, GWLP_HWNDPARENT, owner.0 as isize); }
    super::require(unsafe { GetWindow(child, GW_OWNER) }.ok() == Some(owner), "无法确认对话框所属窗口")?;
    unsafe { let _ = EnableWindow(blocked, false); }
    let result = (|| -> Result<()> {
        super::require(!unsafe { IsWindowEnabled(blocked) }.as_bool(), "无法锁定对话框所属窗口")?;
        window.show()?;
        center_owned_window(owner, child, center_offset)?;
        MODAL_WINDOWS.with_borrow_mut(|windows| {
            windows.retain(|(_, previous)| *previous != child);
            windows.push((blocked, child));
        });
        unsafe { let _ = SetForegroundWindow(child); }
        Ok(())
    })();
    if result.is_err() { hide_child_window(active, window); }
    result
}

fn center_owned_window(owner: HWND, child: HWND, offset: i32) -> Result<()> {
    unsafe {
        let mut owner_rect = RECT::default();
        let mut child_rect = RECT::default();
        GetWindowRect(owner, &mut owner_rect)?;
        GetWindowRect(child, &mut child_rect)?;
        let mut width = child_rect.right - child_rect.left;
        let mut height = child_rect.bottom - child_rect.top;
        let mut x = (owner_rect.left + owner_rect.right - width + offset) / 2;
        let mut y = (owner_rect.top + owner_rect.bottom - height + offset) / 2;
        let monitor = MonitorFromWindow(owner, MONITOR_DEFAULTTONEAREST);
        let mut info = MONITORINFO { cbSize: size_of::<MONITORINFO>() as u32, ..Default::default() };
        if GetMonitorInfoW(monitor, &mut info).as_bool() {
            let work = info.rcWork;
            width = width.min(work.right - work.left);
            height = height.min(work.bottom - work.top);
            x = x.clamp(work.left, work.right - width);
            y = y.clamp(work.top, work.bottom - height);
        }
        SetWindowPos(child, None, x, y, width, height, SWP_NOZORDER)?;
    }
    Ok(())
}

pub(super) fn hide_owned_window(ui: &SearchWindow, window: &slint::Window) {
    hide_child_window(ui.window(), window);
}

pub(super) fn accepts_input(window: &slint::Window) -> bool {
    window_hwnd(window).is_ok_and(|hwnd| unsafe { IsWindowEnabled(hwnd) }.as_bool())
}

pub(super) fn hide_child_window(active: &slint::Window, window: &slint::Window) {
    if let Ok(child) = window_hwnd(window) {
        MODAL_WINDOWS.with_borrow_mut(|windows| windows.retain(|(_, previous)| *previous != child));
    }
    let _ = window.hide();
    if let Ok(owner) = window_hwnd(active) {
        unsafe {
            let _ = EnableWindow(owner, true);
            let _ = SetForegroundWindow(owner);
        }
    }
}

pub(super) fn confirm_owned(window: &slint::Window, title: &str, message: &str, warning: bool) -> Result<bool> {
    let owner = window_hwnd(window)?;
    let icon = if warning { MB_ICONWARNING } else { MB_ICONQUESTION };
    Ok(unsafe { MessageBoxW(Some(owner), &HSTRING::from(message), &HSTRING::from(title), MB_OKCANCEL | icon | MB_SETFOREGROUND) } == IDOK)
}

pub(super) fn owned_dialog_handle(window: &slint::Window) -> Result<isize> {
    Ok(window_hwnd(window)?.0 as isize)
}

pub(super) fn editor_prompt_on_worker(owner: isize, title: &str, message: &str, flags: MESSAGEBOX_STYLE) -> Result<MESSAGEBOX_RESULT> {
    let owner = HWND(owner as _);
    let mut pid = 0;
    let thread = unsafe { GetWindowThreadProcessId(owner, Some(&mut pid)) };
    super::require(thread != 0 && pid == std::process::id() && unsafe {
        IsWindowVisible(owner).as_bool() && IsWindowEnabled(owner).as_bool()
    }, "无法确认外部编辑器提示的所属窗口。")?;
    // Keep the Slint event loop free while Windows displays the owned modal window.
    let answer = unsafe { MessageBoxW(Some(owner), &HSTRING::from(message), &HSTRING::from(title), flags | MB_SETFOREGROUND) };
    if answer.0 == 0 { return Err(windows::core::Error::from_thread().into()); }
    Ok(answer)
}

pub(super) fn confirm_detached_return(owner: isize) -> Result<bool> {
    let owner = HWND(owner as _);
    let mut pid = 0;
    let thread = unsafe { GetWindowThreadProcessId(owner, Some(&mut pid)) };
    super::require(thread != 0 && pid == std::process::id(), "无法确认收回提示的所属窗口。")?;
    let flags = MB_OKCANCEL | MB_ICONQUESTION | MB_DEFBUTTON2 | MB_SETFOREGROUND;
    let result = unsafe { MessageBoxW(Some(owner),
        w!("收回会恢复此文件所属任务的条件和原结果范围。当前输入的更改不会自动保存，是否继续？"),
        w!("收回同屏"), flags) };
    if result.0 == 0 { return Err(windows::core::Error::from_thread().into()); }
    Ok(result == IDOK)
}

pub(super) fn show_information(window: &slint::Window, title: &str, message: &str) {
    use windows::Win32::UI::WindowsAndMessaging::MB_ICONINFORMATION;
    if let Ok(owner) = window_hwnd(window) {
        unsafe { MessageBoxW(Some(owner), &HSTRING::from(message), &HSTRING::from(title), MB_OK | MB_ICONINFORMATION | MB_SETFOREGROUND); }
    }
}

pub(super) fn show_save_recovery(owner: isize, message: &str) -> Result<()> {
    let owner = HWND(owner as _);
    let mut pid = 0;
    let thread = unsafe { GetWindowThreadProcessId(owner, Some(&mut pid)) };
    super::require(thread != 0 && pid == std::process::id(), "无法确认文件保存提示的所属窗口。")?;
    let result = unsafe { MessageBoxW(Some(owner), &HSTRING::from(message), w!("检查文件保存"), MB_OK | MB_SETFOREGROUND) };
    if result.0 == 0 { return Err(std::io::Error::last_os_error().into()); }
    Ok(())
}

pub(super) fn copy_text(window: &slint::Window, text: &str) -> Result<()> {
    let bytes = text.encode_utf16().chain(Some(0)).flat_map(u16::to_le_bytes).collect::<Vec<_>>();
    write_clipboard(window, 13, &bytes) // CF_UNICODETEXT
}

pub(super) fn copy_files(window: &slint::Window, paths: &[String]) -> Result<()> {
    write_clipboard(window, 15, &file_drop_bytes(paths)) // CF_HDROP
}

pub(super) fn file_drop_bytes(paths: &[String]) -> Vec<u8> {
    let mut bytes = Vec::new();
    // DROPFILES: byte offset, unused point and fNC, then fWide.
    for field in [20u32, 0, 0, 0, 1] { bytes.extend(field.to_le_bytes()); }
    for path in paths {
        bytes.extend(path.encode_utf16().chain(Some(0)).flat_map(u16::to_le_bytes));
    }
    bytes.extend(0u16.to_le_bytes());
    bytes
}

fn write_clipboard(window: &slint::Window, format: u32, bytes: &[u8]) -> Result<()> {
    use windows::Win32::{Foundation::GlobalFree, System::{
        DataExchange::{CloseClipboard, EmptyClipboard, OpenClipboard, SetClipboardData},
        Memory::{GlobalAlloc, GlobalLock, GlobalUnlock, GMEM_MOVEABLE},
    }};
    let owner = window_hwnd(window)?;
    struct Clip;
    impl Drop for Clip { fn drop(&mut self) { let _ = unsafe { CloseClipboard() }; } }
    unsafe {
        OpenClipboard(Some(owner))?;
        let _clip = Clip;
        let memory = GlobalAlloc(GMEM_MOVEABLE, bytes.len())?;
        let result = (|| -> Result<()> {
            let ptr = GlobalLock(memory).cast::<u8>();
            super::require(!ptr.is_null(), "无法写入剪贴板")?;
            ptr.copy_from_nonoverlapping(bytes.as_ptr(), bytes.len());
            let _ = GlobalUnlock(memory);
            EmptyClipboard()?;
            SetClipboardData(format, Some(HANDLE(memory.0)))?;
            Ok(())
        })();
        if result.is_err() { let _ = GlobalFree(Some(memory)); }
        result
    }
}

pub(super) fn warn_owned(window: &slint::Window, title: &str, message: &str) {
    if let Ok(owner) = window_hwnd(window) {
        unsafe { MessageBoxW(Some(owner), &HSTRING::from(message), &HSTRING::from(title), MB_OK | MB_ICONWARNING | MB_SETFOREGROUND); }
    }
}

pub(super) fn confirm_with_default_cancel(window: &slint::Window, title: &str, message: &str) -> Result<bool> {
    let owner = window_hwnd(window)?;
    let flags = MB_OKCANCEL | MB_ICONWARNING | MB_DEFBUTTON2 | MB_SETFOREGROUND;
    Ok(unsafe { MessageBoxW(Some(owner), &HSTRING::from(message), &HSTRING::from(title), flags) } == IDOK)
}

pub(super) fn confirm_owned_yes_no(window: &slint::Window, title: &str, message: &str) -> Result<bool> {
    let owner = window_hwnd(window)?;
    Ok(unsafe { MessageBoxW(Some(owner), &HSTRING::from(message), &HSTRING::from(title), MB_YESNO | MB_ICONQUESTION | MB_SETFOREGROUND) } == IDYES)
}

pub(super) fn confirm_wordlist_close(window: &slint::Window, message: &str) -> Result<bool> {
    confirm_with_default_no(window, "编辑词表", message)
}

pub(super) fn confirm_discard_edit(window: &slint::Window, reset: bool) -> Result<bool> {
    let (title,message) = if reset {
        ("恢复本次条件","放弃当前查找表单的编辑，恢复这次任务实际使用的冻结条件？\n不会改变任务、结果或全局规则。动态位置定义将清除；不会重新扫描。")
    } else {
        ("清除暂存条件","只清除此任务尚未执行的暂存条件？之后打开将使用任务原来的冻结条件。\n不会删除任务、结果、规则或已保存文件。")
    };
    confirm_warning_no(window,title,message)
}

// The recovery dialog needs named actions and a non-destructive Enter/Escape default.
pub(super) fn confirm_end_recovery(window:&slint::Window,label:&str,id:&str)->Result<bool> {
    use windows::Win32::UI::WindowsAndMessaging::*;
    unsafe extern "system" fn dialog(hwnd:HWND,msg:u32,w:WPARAM,l:LPARAM)->isize {
        match msg {
            WM_INITDIALOG=>{
                let mut parent=RECT::default();
                let mut child=RECT::default();
                unsafe {
                    if GetWindowRect(HWND(l.0 as *mut _),&mut parent).is_ok() && GetWindowRect(hwnd,&mut child).is_ok(){
                        let x=parent.left+(parent.right-parent.left-(child.right-child.left))/2;
                        let y=parent.top+(parent.bottom-parent.top-(child.bottom-child.top))/2;
                        let _=SetWindowPos(hwnd,None,x,y,0,0,SWP_NOSIZE|SWP_NOZORDER|SWP_NOACTIVATE);
                    }
                }
                1 // first tab stop is Keep
            }
            WM_COMMAND if matches!(w.0 & 0xffff,2|6)=>{
                let _=unsafe{EndDialog(hwnd,(w.0 & 0xffff) as isize)};
                1
            }
            WM_CLOSE=>{let _=unsafe{EndDialog(hwnd,2)};1}
            _=>0,
        }
    }
    fn text(words:&mut Vec<u16>,value:&str){words.extend(value.encode_utf16().chain([0]));}
    let owner=window_hwnd(window)?;
    let style=WS_POPUP.0|WS_CAPTION.0|WS_SYSMENU.0|(DS_MODALFRAME|DS_SETFONT) as u32;
    // Standard DLGTEMPLATE followed by DWORD-aligned DLGITEMTEMPLATE records.
    let mut words=vec![style as u16,(style>>16) as u16,0,0,3,0,0,260,86,0,0];
    text(&mut words,&format!("结束{label}核对"));
    words.push(9);
    text(&mut words,"Microsoft YaHei UI");
    let message=format!("后台仍可能完成{label}，已保存的包仍可打开。再次{label}可能得到另一份副本。\r\n{label}标识：{id}");
    let button=WS_TABSTOP.0;
    for (class,number,x,y,width,height,flags,caption) in [
        (0x82,100,10,8,240,46,0,message.as_str()),
        (0x80,2,196,59,54,18,button|BS_DEFPUSHBUTTON as u32,"保留核对"),
        (0x80,6,137,59,54,18,button,"结束核对"),
    ] {
        if words.len()%2!=0 {words.push(0);}
        let flags=flags|WS_CHILD.0|WS_VISIBLE.0;
        words.extend([flags as u16,(flags>>16) as u16,0,0,x,y,width,height,number,0xffff,class]);
        text(&mut words,caption);
        words.push(0);
    }
    words.push(0);
    let aligned:Vec<u32>=words.chunks_exact(2).map(|p|u32::from(p[0])|(u32::from(p[1])<<16)).collect();
    match unsafe{DialogBoxIndirectParamW(None,aligned.as_ptr().cast(),Some(owner),Some(dialog),LPARAM(owner.0 as isize))}{
        6=>Ok(true),2=>Ok(false),_=>Err("无法打开结束核对窗口，已保留原标识。".into()),
    }
}

pub(super) fn confirm_warning_no(window:&slint::Window,title:&str,message:&str)->Result<bool> {
    let owner = window_hwnd(window)?;
    let flags = MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2 | MB_SETFOREGROUND;
    Ok(unsafe { MessageBoxW(Some(owner), &HSTRING::from(message), &HSTRING::from(title), flags) } == IDYES)
}

pub(super) fn confirm_with_default_no(window: &slint::Window, title: &str, message: &str) -> Result<bool> {
    let owner = window_hwnd(window)?;
    let flags = MB_YESNO | MB_ICONQUESTION | MB_DEFBUTTON2 | MB_SETFOREGROUND;
    Ok(unsafe { MessageBoxW(Some(owner), &HSTRING::from(message), &HSTRING::from(title), flags) } == IDYES)
}

pub(super) fn confirm_rule_switch(window: &slint::Window, conflicted: bool) -> Result<Option<bool>> {
    let owner = window_hwnd(window)?;
    let (message, title, buttons) = if conflicted {
        (w!("已保存的规则与当前编辑不同，不能直接覆盖。继续将放弃当前编辑；请先复制需要保留的内容。\n\n放弃当前编辑并继续？"),
            w!("规则已变化"), MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2)
    } else {
        (w!("保存对当前规则的修改？"), w!("规则集"), MB_YESNOCANCEL)
    };
    match unsafe { MessageBoxW(Some(owner), message, title, buttons) } {
        IDYES => Ok(Some(!conflicted)),
        IDNO if !conflicted => Ok(Some(false)),
        IDNO | IDCANCEL => Ok(None),
        _ => Err(std::io::Error::last_os_error().into()),
    }
}

pub(super) fn confirm_exit(ui: &SearchWindow, prompt: ExitPrompt) -> Result<bool> {
    let owner = main_hwnd(ui)?;
    let detail;
    let (message, buttons) = match prompt {
        ExitPrompt::ActivityRecovery(reason) => {
            detail=HSTRING::from(format!("{reason}\n\n本次活动条件未能确认保存。仍要退出吗？选择“否”返回软件另存或检查。"));
            (windows::core::PCWSTR(detail.as_ptr()),MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2)
        },
        ExitPrompt::ActiveScan => (w!("退出后扫描将停止，已保存的结果会保留。仍要退出吗？"), MB_OKCANCEL),
        ExitPrompt::Retry => (w!("退出尚未完成，是否继续尝试？"), MB_OKCANCEL),
    };
    let answer = unsafe { MessageBoxW(Some(owner), message, w!("退出 SearchTool"), buttons) };
    match answer {
        IDOK | IDYES => Ok(true),
        IDCANCEL | IDNO => Ok(false),
        _ => Err(std::io::Error::last_os_error().into()),
    }
}

pub(super) struct SessionEnding(Box<SessionWindow>);

const SESSION_INPUT_TIMER: usize = 0x53455353;
const SESSION_RESTORE_POPUP: u32 = WM_APP + 0x154;

#[derive(Clone, Copy, PartialEq, Eq)]
enum SessionRequest { Idle, AwaitingResult, AwaitingInput }

struct SessionWindow {
    hwnd: HWND,
    attached: Cell<bool>,
    request: Cell<SessionRequest>,
    ui: slint::Weak<SearchWindow>,
}

impl SessionEnding {
    pub(super) fn install(ui: &SearchWindow) -> Result<Self> {
        let state = Box::new(SessionWindow {
            hwnd: main_hwnd(ui)?, attached: Cell::new(false), request: Cell::new(SessionRequest::Idle), ui: ui.as_weak(),
        });
        let session = Self(state);
        let pointer = &*session.0 as *const SessionWindow as usize;
        super::require(
            unsafe { SetWindowSubclass(session.0.hwnd, Some(session_message), SUBCLASS, pointer) }.as_bool(),
            "无法接入 Windows 安全退出",
        )?;
        session.0.attached.set(true);
        // A missing marker must not prevent startup or Windows session handling.
        if let Err(error) = super::result_drag::mark_window(session.0.hwnd) {
            eprintln!("Result drag window marker unavailable: {error}");
        }
        // Windows must ask the window that owns the exit decision before its child Host.
        unsafe { SetProcessShutdownParameters(0x300, 0) }
            .map_err(|error| format!("无法设置 Windows 安全退出顺序：{error}"))?;
        Ok(session)
    }
}

impl Drop for SessionEnding {
    fn drop(&mut self) {
        self.0.detach();
    }
}

impl SessionWindow {
    fn detach(&self) {
        if self.attached.replace(false) {
            super::result_drag::unmark_window(self.hwnd);
            unsafe {
                let _ = KillTimer(Some(self.hwnd), SESSION_INPUT_TIMER);
                let _ = ShutdownBlockReasonDestroy(self.hwnd);
                let _ = RemoveWindowSubclass(self.hwnd, Some(session_message), SUBCLASS);
            }
        }
    }

    fn focus_owned_popup(&self) {
        unsafe {
            if IsWindowEnabled(self.hwnd).as_bool() { return; }
            let Ok(popup) = GetWindow(self.hwnd, GW_ENABLEDPOPUP) else { return; };
            if popup == self.hwnd || !IsWindowVisible(popup).as_bool()
                || GetWindowThreadProcessId(popup, None) != GetCurrentThreadId() { return; }
            if GetForegroundWindow() == self.hwnd {
                let _ = SetForegroundWindow(popup);
            } else {
                let _ = SetActiveWindow(popup);
            }
        }
    }

    fn resume_on_input_desktop(&self) {
        if self.request.get() != SessionRequest::AwaitingInput || !desktop_receives_input() { return; }
        self.request.set(SessionRequest::Idle);
        unsafe { let _ = KillTimer(Some(self.hwnd), SESSION_INPUT_TIMER); }
        self.focus_owned_popup();
        let window = self.ui.clone();
        let _ = slint::invoke_from_event_loop(move || {
            if let Some(ui) = window.upgrade().filter(|ui| !ui.get_session_end_deferred()) {
                ui.set_session_end_deferred(true);
                ui.invoke_session_end();
            }
        });
    }
}

fn desktop_receives_input() -> bool {
    unsafe {
        let Ok(desktop) = GetThreadDesktop(GetCurrentThreadId()) else { return false; };
        let mut active = BOOL::default();
        GetUserObjectInformationW(HANDLE(desktop.0), UOI_IO, Some((&mut active as *mut BOOL).cast()),
            size_of::<BOOL>() as u32, None).is_ok() && active.as_bool()
    }
}

unsafe extern "system" fn session_message(hwnd: HWND, message: u32, wparam: WPARAM, lparam: LPARAM,
    _: usize, state: usize) -> LRESULT {
    let state = unsafe { &*(state as *const SessionWindow) };
    match message {
        WM_HOTKEY if super::wake_shortcut::matches(wparam.0, lparam.0) => {
            let window = state.ui.clone();
            let _ = slint::invoke_from_event_loop(move || {
                if let Some(ui) = window.upgrade().filter(|ui| ui.get_wake_shortcut_active()) {
                    ui.invoke_wake_window();
                }
            });
            return LRESULT(0);
        }
        WM_QUERYENDSESSION if state.ui.upgrade().is_some() => {
            state.request.set(SessionRequest::AwaitingResult);
            if !unsafe { IsWindowVisible(hwnd) }.as_bool() {
                // Windows needs an explicit reason to defer for a hidden window.
                unsafe { let _ = ShutdownBlockReasonCreate(hwnd, w!("SearchTool 正在处理退出。")); }
            }
            return LRESULT(0);
        }
        WM_ENDSESSION if state.request.get() == SessionRequest::AwaitingResult => {
            unsafe {
                let _ = ShutdownBlockReasonDestroy(hwnd);
                let _ = KillTimer(Some(hwnd), SESSION_INPUT_TIMER);
            }
            state.request.set(SessionRequest::Idle);
            if wparam.0 == 0 {
                // Wait for input to leave the system shutdown screen before making a window modal.
                state.request.set(SessionRequest::AwaitingInput);
                if unsafe { SetTimer(Some(hwnd), SESSION_INPUT_TIMER, 100, None) } == 0 {
                    state.resume_on_input_desktop();
                }
            }
            return LRESULT(0);
        }
        WM_TIMER if wparam.0 == SESSION_INPUT_TIMER => {
            state.resume_on_input_desktop();
            return LRESULT(0);
        }
        WM_ACTIVATE if (wparam.0 & 0xffff) != 0 && !unsafe { IsWindowEnabled(hwnd) }.as_bool() => {
            // Windows can activate the disabled owner after returning to this input desktop.
            unsafe { let _ = PostMessageW(Some(hwnd), SESSION_RESTORE_POPUP, WPARAM(0), LPARAM(0)); }
        }
        SESSION_RESTORE_POPUP => {
            if desktop_receives_input() { state.focus_owned_popup(); }
            return LRESULT(0);
        }
        WM_ACTIVATEAPP if wparam.0 != 0 => state.resume_on_input_desktop(),
        WM_SYSCOLORCHANGE | WM_THEMECHANGED => {
            let window = state.ui.clone();
            let _ = slint::invoke_from_event_loop(move || {
                if let Some(ui) = window.upgrade() { ui.invoke_system_colors_changed(); }
            });
        }
        WM_NCDESTROY => state.detach(),
        _ => (),
    }
    unsafe { DefSubclassProc(hwnd, message, wparam, lparam) }
}

fn modal_child(main: HWND, windows: &[(HWND, HWND)], visible: impl Fn(HWND) -> bool) -> Option<HWND> {
    let mut active = main;
    for &(owner, child) in windows {
        if owner == active && visible(child) { active = child; }
    }
    (active != main).then_some(active)
}

fn exit_dialog(main: HWND) -> Option<HWND> {
    if unsafe { IsWindowEnabled(main) }.as_bool() { return None; }
    let windows = MODAL_WINDOWS.with_borrow(Clone::clone);
    modal_child(main, &windows, |child| unsafe {
        GetWindowThreadProcessId(child, None) == GetCurrentThreadId() && IsWindowVisible(child).as_bool()
    })
}

pub(super) fn explain_modal_exit(ui: &SearchWindow) -> bool {
    if EXIT_NOTICE_OPEN.get() { return true; }
    let Some(dialog) = main_hwnd(ui).ok().and_then(exit_dialog) else { return false; };
    if !unsafe { IsWindowEnabled(dialog) }.as_bool() { return true; }
    EXIT_NOTICE_OPEN.set(true);
    reveal_window(dialog, true);
    unsafe {
        let _ = MessageBoxW(Some(dialog), w!("请先关闭当前窗口，再退出软件。"),
            w!("退出 SearchTool"), MB_OK | MB_SETFOREGROUND);
    }
    EXIT_NOTICE_OPEN.set(false);
    true
}

#[test]
fn modal_exit_tracks_only_the_visible_blocking_chain() {
    let id = |n: usize| HWND(n as *mut _);
    let chain = [(id(1),id(2)), (id(7),id(8)), (id(2),id(3))];
    assert_eq!(modal_child(id(1), &chain, |_| true), Some(id(3)));
    assert_eq!(modal_child(id(1), &chain, |h| h != id(3)), Some(id(2)));
    assert_eq!(modal_child(id(1), &chain, |h| h != id(2)), None);
    assert_eq!(modal_child(id(1), &[], |_| true), None);
}

pub(super) fn session_end_notice(ui: &SearchWindow) {
    let Ok(main) = main_hwnd(ui) else { return; };
    unsafe {
        let popup = GetLastActivePopup(main);
        let owner = exit_dialog(main).unwrap_or_else(|| {
            if !IsWindowEnabled(main).as_bool() && IsWindowVisible(popup).as_bool() { popup } else { main }
        });
        let _ = MessageBoxW(Some(owner),
            w!("软件正在处理退出。若 Windows 关机或注销未继续，请完成软件退出后重新操作。"),
            w!("SearchTool"), MB_OK | MB_SETFOREGROUND);
    }
}

pub(super) fn show_session_window(ui: &SearchWindow, tray: Option<&Tray>, activate: bool) {
    if let Some(tray) = tray {
        tray.0.restore(activate);
    } else if let Ok(hwnd) = main_hwnd(ui) {
        reveal_window(hwnd, activate);
    }
    ui.set_input_index_hidden(false);
}

fn reveal_window(hwnd: HWND, activate: bool) {
    unsafe {
        let command = if IsIconic(hwnd).as_bool() {
            Some(if activate { SW_RESTORE } else { SW_SHOWNOACTIVATE })
        } else if !IsWindowVisible(hwnd).as_bool() {
            Some(if activate { SW_SHOW } else { SW_SHOWNOACTIVATE })
        } else {
            None
        };
        if let Some(command) = command { let _ = ShowWindow(hwnd, command); }
        if activate { let _ = SetForegroundWindow(hwnd); }
    }
}

type MainRedrawAction = Rc<RefCell<Option<Box<dyn FnOnce()>>>>;

thread_local! {
    static AFTER_MAIN_REDRAW: RefCell<Option<MainRedrawAction>> = const { RefCell::new(None) };
}

fn run_deferred_main_action(pending: MainRedrawAction) {
    let action = pending.borrow_mut().take();
    if let Some(action) = action { action(); }
}

pub(super) fn after_main_redraw(ui: &SearchWindow, action: impl FnOnce() + 'static) {
    let pending: MainRedrawAction = Rc::new(RefCell::new(Some(Box::new(action))));
    let _ = AFTER_MAIN_REDRAW.with(|queued| queued.replace(Some(pending.clone())));
    ui.window().request_redraw();
    // An occluded window may miss a redraw. Keep its confirmation reachable.
    slint::Timer::single_shot(Duration::from_millis(250), move || {
        AFTER_MAIN_REDRAW.with(|queued| {
            let still_queued = queued.borrow().as_ref().is_some_and(|action| Rc::ptr_eq(action, &pending));
            if still_queued { let _ = queued.take(); }
        });
        run_deferred_main_action(pending);
    });
}

pub(super) fn file_drop(ui: &SearchWindow, mut when_ready: Option<impl FnOnce() + 'static>, receive: impl Fn(Vec<PathBuf>) + 'static) {
    let pending = Rc::new(RefCell::new(Vec::new()));
    let receive = Rc::new(receive);
    let flush = slint::Timer::default();
    let mut dpi = 0;
    let mut cursor: Option<PhysicalPosition<f64>> = None;
    let weak = ui.as_weak();
    // Keep icon updates and file drops in the main window's shared event filter.
    ui.window().on_winit_window_event(move |window, event| {
        refresh_window_icons(window, event, &mut dpi);
        if matches!(event, WindowEvent::CursorLeft { .. }) { cursor = None; }
        if matches!(event, WindowEvent::MouseWheel { .. }) {
            if let (Some(pos), Some(ui)) = (cursor, weak.upgrade()) {
                let point = pos.to_logical::<f32>(f64::from(window.scale_factor()));
                ui.invoke_preview_pointer_at(point.x, point.y);
            }
        }
        if let Some((x, y)) = pointer_press(window, event, &mut cursor) {
            if let Some(ui) = weak.upgrade() {
                ui.invoke_preview_pointer_at(x, y);
                if matches!(event, WindowEvent::MouseInput { button: MouseButton::Left, .. }) && ui.get_result_filter_visible() {
                    let (outside, nested) = {
                        use i_slint_core::{item_tree::ItemTreeRc, window::{PopupWindowLocation, WindowInner}};
                        let popups = WindowInner::from_pub(ui.window()).active_popups();
                        if popups.is_empty() { (false, false) } else {
                            let outside = match &popups[0].location {
                                PopupWindowLocation::TopLevel(_) => true,
                                PopupWindowLocation::ChildWindow(position) => {
                                    let rect = ItemTreeRc::borrow_pin(&popups[0].component).as_ref().item_geometry(0);
                                    let (px, py) = (x - position.x, y - position.y);
                                    px < rect.origin.x || py < rect.origin.y ||
                                        px >= rect.origin.x + rect.size.width || py >= rect.origin.y + rect.size.height
                                }
                            };
                            (outside, popups.len() > 1)
                        }
                    };
                    if outside && nested {
                        ui.invoke_close_result_filters();
                        return EventResult::PreventDefault;
                    }
                    if ui.invoke_prepare_result_filter_clear_at(x, y) {
                        return EventResult::PreventDefault;
                    }
                    if outside { ui.invoke_close_result_filters(); }
                }
                if matches!(event, WindowEvent::MouseInput { button: MouseButton::Right, .. })
                    && slint::private_unstable_api::re_exports::WindowInner::from_pub(ui.window()).active_popups().is_empty()
                    && ui.invoke_prepare_result_menu_at(x, y)
                {
                    return EventResult::PreventDefault;
                }
                super::input_index::picker_owner_press(window, ui.global::<super::InputIndex>(), x, y);
            }
        }
        let composing = match event {
            WindowEvent::Ime(Ime::Preedit(text, _)) => Some(!text.is_empty()),
            WindowEvent::Ime(Ime::Commit(_) | Ime::Disabled) | WindowEvent::Focused(false) => Some(false),
            _ => None,
        };
        if let (Some(composing), Some(ui)) = (composing, weak.upgrade()) {
            ui.set_body_composing(composing);
        }
        if matches!(event, WindowEvent::RedrawRequested) {
            if let Some(pending) = AFTER_MAIN_REDRAW.with(RefCell::take) {
                slint::Timer::single_shot(Duration::ZERO, move || run_deferred_main_action(pending));
            }
        }
        if let Some(ready) = when_ready.take() {
            // The first native event establishes the HWND. Install outside
            // this filter because Windows can dispatch messages synchronously.
            slint::Timer::single_shot(Duration::ZERO, ready);
        }
        let WindowEvent::DroppedFile(path) = event else { return EventResult::Propagate; };
        let mut batch = pending.borrow_mut();
        if batch.len() <= 256 { batch.push(path.clone()); }
        if !flush.running() {
            let pending = pending.clone();
            let receive = receive.clone();
            let owner = weak.clone();
            let Some(ui) = owner.upgrade() else { return EventResult::PreventDefault; };
            let revision = ui.get_drop_revision();
            let section = ui.get_section();
            let rule = ui.get_rule_id();
            // Winit delivers one event per path from a single Windows drop.
            // Drain after the current event burst so the whole drop is checked.
            flush.start(slint::TimerMode::SingleShot, Duration::ZERO, move || {
                let batch = std::mem::take(&mut *pending.borrow_mut());
                // Discard the entire drop if navigation changed while Explorer was returning.
                if let Some(ui) = owner.upgrade() {
                    if ui.get_drop_revision() == revision && ui.get_section() == section
                        && (section != 2 || ui.get_rule_id() == rule)
                    {
                        receive(batch);
                    }
                }
            });
        }
        EventResult::PreventDefault
    });
}

const ICON_ID: u32 = 1;
const SUBCLASS: usize = 0x5354;
const CALLBACK: u32 = WM_APP + 0x153;
const NIN_SELECT: u32 = 0x400;
const NIN_KEYSELECT: u32 = 0x401;

pub(super) struct Tray(Box<TrayState>);

struct TrayState {
    hwnd: HWND,
    icon: HICON,
    taskbar_created: u32,
    attached: Cell<bool>,
    registered: Cell<bool>,
    hidden: Cell<bool>,
    menu_open: Cell<bool>,
    pending_menu: RefCell<Option<(HMENU,std::sync::mpsc::Receiver<tray_jobs::Menu>)>>,
    bound_job: RefCell<Option<tray_jobs::Job>>,
    ui: slint::Weak<SearchWindow>,
    sender: SyncSender<Command>,
    observe: Box<dyn Fn(&str)>,
}

impl Tray {
    pub(super) fn install(ui: &SearchWindow, sender: SyncSender<Command>, observe: impl Fn(&str) + 'static) -> Result<Self> {
        let provider = ui.window().window_handle();
        let handle = provider.window_handle()?;
        let RawWindowHandle::Win32(handle) = handle.as_raw() else {
            return Err("无法确认通知区域的原生窗口".into());
        };
        let taskbar_created = unsafe { RegisterWindowMessageW(w!("TaskbarCreated")) };
        super::require(taskbar_created != 0, "无法登记通知区域恢复事件")?;
        let state = Box::new(TrayState {
            hwnd: HWND(handle.hwnd.get() as *mut _), icon: application_icon()?, taskbar_created,
            attached: Cell::new(false), registered: Cell::new(false), hidden: Cell::new(false), menu_open: Cell::new(false), pending_menu: RefCell::default(), bound_job: RefCell::default(),
            ui: ui.as_weak(), sender, observe: Box::new(observe),
        });
        let tray = Self(state);
        let pointer = &*tray.0 as *const TrayState as usize;
        super::require(unsafe { SetWindowSubclass(tray.0.hwnd, Some(tray_message), SUBCLASS, pointer) }.as_bool(),
            "无法接入通知区域")?;
        tray.0.attached.set(true);
        tray.0.ensure();
        Ok(tray)
    }

    pub(super) fn available(&self) -> bool {
        self.0.registered.get()
    }

    pub(super) fn hide(&self) -> bool {
        if !self.0.ensure() { return false; }
        if let Some(ui) = self.0.ui.upgrade() { ui.invoke_hide_detached_preview(); }
        self.0.hidden.set(true);
        unsafe { let _ = ShowWindow(self.0.hwnd, SW_HIDE); }
        let hidden = !unsafe { IsWindowVisible(self.0.hwnd) }.as_bool();
        self.0.hidden.set(hidden);
        if hidden { (self.0.observe)("hidden"); }
        hidden
    }

    pub(super) fn remind(&self, first_match: bool, completion: CompletionNotice, settings: Reminders) {
        let window = self.0.hwnd;
        if unsafe { IsWindowVisible(window) }.as_bool() && !unsafe { IsIconic(window) }.as_bool() { return; }
        let results = "可以打开软件查看结果。";
        let attention = "有待处理项，可以打开软件查看。";
        let mut sent = settings.first_match && first_match && self.0.notice("已找到结果", results);
        if settings.completion {
            if let Some((title, message)) = match completion {
                CompletionNotice::None => None,
                CompletionNotice::Completed => Some(("扫描完成", results)),
                CompletionNotice::Issues => Some(("扫描完成", attention)),
                CompletionNotice::Failed => Some(("扫描未完成", attention)),
            } {
                sent |= self.0.notice(title, message);
            }
        }
        if sent && settings.sound { let _ = unsafe { MessageBeep(MB_ICONINFORMATION) }; }
    }
}

impl Drop for Tray {
    fn drop(&mut self) {
        self.0.detach();
        unsafe { let _ = DestroyIcon(self.0.icon); }
    }
}

fn application_icon() -> Result<HICON> {
    let ico = include_bytes!("../assets/search.ico");
    let count = u16::from_le_bytes([ico[4], ico[5]]) as usize;
    let table = ico.get(6..6 + count * 16).ok_or("图标清单无效")?;
    let entry = table.chunks_exact(16).min_by_key(|entry| {
        i32::from(if entry[0] == 0 { 255 } else { entry[0] }).abs_diff(32)
    }).ok_or("图标清单为空")?;
    let size = u32::from_le_bytes(entry[8..12].try_into()?) as usize;
    let offset = u32::from_le_bytes(entry[12..16].try_into()?) as usize;
    let bits = ico.get(offset..offset.checked_add(size).ok_or("图标长度无效")?).ok_or("图标内容无效")?;
    // ICO offsets need not be aligned, while the Win32 resource buffer must be.
    let mut aligned = vec![0u32; size.div_ceil(4)];
    let buffer = unsafe { std::slice::from_raw_parts_mut(aligned.as_mut_ptr().cast::<u8>(), size) };
    buffer.copy_from_slice(bits);
    Ok(unsafe { CreateIconFromResourceEx(buffer, true, 0x0003_0000, 0, 0, IMAGE_FLAGS(0)) }?)
}

impl TrayState {
    fn notice(&self, title: &str, message: &str) -> bool {
        if !self.ensure() {
            if self.hidden.get() {
                self.restore(true);
                if let Some(ui) = self.ui.upgrade() { ui.set_status("通知区域暂时不可用，已恢复窗口".into()); }
            }
            return false;
        }
        let mut data = NOTIFYICONDATAW {
            cbSize: size_of::<NOTIFYICONDATAW>() as u32,
            hWnd: self.hwnd,
            uID: ICON_ID,
            uFlags: NIF_INFO | NIF_REALTIME,
            dwInfoFlags: NIIF_NOSOUND | NIIF_RESPECT_QUIET_TIME,
            ..Default::default()
        };
        for (dest, source) in data.szInfoTitle[..63].iter_mut().zip(title.encode_utf16()) { *dest = source; }
        for (dest, source) in data.szInfo[..255].iter_mut().zip(message.encode_utf16()) { *dest = source; }
        unsafe { Shell_NotifyIconW(NIM_MODIFY, &data) }.as_bool()
    }

    fn send(&self, command: NOTIFY_ICON_MESSAGE) -> bool {
        let mut data = NOTIFYICONDATAW::default();
        data.cbSize = size_of::<NOTIFYICONDATAW>() as u32;
        data.hWnd = self.hwnd;
        data.uID = ICON_ID;
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        data.uCallbackMessage = CALLBACK;
        data.hIcon = self.icon;
        data.Anonymous.uVersion = NOTIFYICON_VERSION_4;
        for (dest, source) in data.szTip.iter_mut().zip("SearchTool".encode_utf16()) { *dest = source; }
        unsafe { Shell_NotifyIconW(command, &data) }.as_bool()
    }

    fn ensure(&self) -> bool {
        if self.registered.get() && self.send(NIM_MODIFY) { return true; }
        self.registered.set(false);
        if !self.send(NIM_ADD) { return false; }
        if !self.send(NIM_SETVERSION) {
            self.send(NIM_DELETE);
            return false;
        }
        self.registered.set(true);
        true
    }

    fn detach(&self) {
        if self.registered.replace(false) { self.send(NIM_DELETE); }
        if self.attached.replace(false) {
            unsafe { let _ = RemoveWindowSubclass(self.hwnd, Some(tray_message), SUBCLASS); }
        }
    }

    fn restore(&self, activate: bool) {
        if let Some(ui) = self.ui.upgrade() {
            // Login startup creates the native window without showing it in Slint.
            if !ui.window().is_visible() {
                // A hidden window can get a default position beyond the current work area.
                // Keep the desktop usable even if Windows refuses to reposition it.
                let _ = show_main_window_in_work_area(&ui);
            }
            ui.set_input_index_hidden(false);
        }
        let was_hidden = self.hidden.replace(false);
        reveal_window(self.hwnd, activate);
        if was_hidden && unsafe { IsWindowVisible(self.hwnd) }.as_bool() { (self.observe)("restored"); }
    }

    fn context_menu(&self) {
        if self.menu_open.replace(true) { return; }
        let ui = self.ui.upgrade();
        let ready=ui.as_ref().is_some_and(|ui|ui.get_ready() && !ui.get_exit_pending() && !ui.get_exit_preparing());
        let command = self.show_menu(ready);
        self.pending_menu.borrow_mut().take();
        let bound=self.bound_job.borrow_mut().take();
        self.menu_open.set(false);
        match command {
            1 => self.restore(true),
            2 => {
                self.restore(true);
                (self.observe)("exit-requested");
                if let Some(ui) = ui { ui.invoke_exit(); }
            }
            3 | 4 => {
                // The native menu pumps messages. A click applies only to the job
                // and phase that were presented when the menu opened.
                if let (Some(ui), Some(job)) = (ui, bound) {
                    if !ui.get_exit_pending() && !ui.get_exit_preparing()
                        && matches!((command,job.phase),(3,Phase::Running)|(4,Phase::Paused)) {
                        submit(&ui,&self.sender,Command::TrayControl(job));
                    }
                }
                self.send(NIM_SETFOCUS);
            }
            _ => { self.send(NIM_SETFOCUS); }
        }
    }

    fn refresh_menu(&self) {
        let mut pending=self.pending_menu.borrow_mut();
        let Some((menu,receiver))=pending.as_ref() else{return};
        let Ok(result)=receiver.try_recv() else{return};
        let menu=*menu;
        pending.take();
        drop(pending);
        let disabled=MF_BYPOSITION | MF_STRING | MF_GRAYED;
        unsafe {
            match result {
                tray_jobs::Menu::Empty=>{let _=DeleteMenu(menu,1,MF_BYPOSITION);}
                tray_jobs::Menu::Notice(text)=>{let _=ModifyMenuW(menu,1,disabled,0,&HSTRING::from(text));}
                tray_jobs::Menu::Target(job)=>{
                    let (label,id,action)=match job.phase {
                        Phase::Running=>("查找中",3,"暂停扫描"),
                        Phase::Pausing=>("正在暂停",3,"正在暂停…"),
                        Phase::Paused=>("已暂停",4,"继续扫描"),
                        _=>return,
                    };
                    let status=HSTRING::from(format!("{label}{}",job.suffix));
                    let caption=HSTRING::from(format!("{action}{}",job.suffix));
                    let enabled=job.phase!=Phase::Pausing && self.ui.upgrade().is_some_and(|ui|
                        ui.get_ready() && !ui.get_exit_pending() && !ui.get_exit_preparing()
                        && !ui.get_busy() && !ui.get_index_running());
                    let flags=if enabled {MF_BYPOSITION | MF_STRING} else {disabled};
                    if ModifyMenuW(menu,1,disabled,0,&status).is_ok()
                        && InsertMenuW(menu,2,flags,id,&caption).is_ok() {
                        *self.bound_job.borrow_mut()=Some(job);
                    }
                }
            }
        }
    }

    fn show_menu(&self, ready:bool) -> i32 {
        unsafe {
            let Ok(menu) = CreatePopupMenu() else { return 0; };
            let command = (|| {
                AppendMenuW(menu, MF_STRING, 1, w!("显示窗口")).ok()?;
                if ready {
                    let (send,receive)=std::sync::mpsc::sync_channel(1);
                    let read=tray_jobs::Read(self.hwnd.0 as isize,send);
                    let status=if self.sender.try_send(Command::ReadTray(read)).is_ok(){
                        *self.pending_menu.borrow_mut()=Some((menu,receive));
                        w!("正在读取扫描状态…")
                    } else {w!("暂时无法读取扫描状态")};
                    AppendMenuW(menu, MF_STRING | MF_GRAYED, 0, status).ok()?;
                }
                AppendMenuW(menu, MF_SEPARATOR, 0, PCWSTR::null()).ok()?;
                AppendMenuW(menu, MF_STRING, 2, w!("退出软件")).ok()?;
                let mut point = POINT::default();
                GetCursorPos(&mut point).ok()?;
                let identifier = NOTIFYICONIDENTIFIER {
                    cbSize: size_of::<NOTIFYICONIDENTIFIER>() as u32, hWnd: self.hwnd, uID: ICON_ID, ..Default::default()
                };
                if let Ok(rect) = Shell_NotifyIconGetRect(&identifier) {
                    // With keyboard invocation the cursor can be far from the icon.
                    point = POINT { x: rect.left + (rect.right - rect.left) / 2, y: rect.bottom };
                }
                let _ = SetForegroundWindow(self.hwnd);
                let command = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON,
                    point.x, point.y, None, self.hwnd, None).0;
                let _ = PostMessageW(Some(self.hwnd), WM_NULL, WPARAM(0), LPARAM(0));
                Some(command)
            })().unwrap_or(0);
            self.pending_menu.borrow_mut().take();
            let _ = DestroyMenu(menu);
            command
        }
    }
}

unsafe extern "system" fn tray_message(hwnd: HWND, message: u32, wparam: WPARAM, lparam: LPARAM,
    _: usize, state: usize) -> LRESULT {
    let state = unsafe { &*(state as *const TrayState) };
    if message == state.taskbar_created {
        if !state.ensure() && state.hidden.get() {
            state.restore(true);
            if let Some(ui) = state.ui.upgrade() { ui.set_status("通知区域暂时不可用，已恢复窗口".into()); }
        }
    } else if message == tray_jobs::READY {
        state.refresh_menu();
        return LRESULT(0);
    } else if message == CALLBACK && ((lparam.0 as u32 >> 16) & 0xffff) == ICON_ID {
        match lparam.0 as u32 & 0xffff {
            NIN_SELECT | NIN_KEYSELECT | NIN_BALLOONUSERCLICK | WM_LBUTTONUP => state.restore(true),
            WM_CONTEXTMENU => state.context_menu(),
            _ => (),
        }
        return LRESULT(0);
    } else if message == WM_NCDESTROY {
        state.detach();
    }
    unsafe { DefSubclassProc(hwnd, message, wparam, lparam) }
}
