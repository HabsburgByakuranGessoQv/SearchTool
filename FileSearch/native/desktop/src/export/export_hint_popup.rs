use super::{desktop_shell, ChoiceHint, Result};
use accesskit::{ActionHandler, ActionRequest, ActivationHandler, Node, NodeId, Rect, Role, TreeId, TreeInfo, TreeUpdate};
use accesskit_windows::Adapter;
use std::{cell::RefCell, mem::size_of};
use windows::{
    core::{w, HSTRING},
    Win32::{
        Foundation::{COLORREF, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM},
        Graphics::Direct2D::{
            Common::{D2D1_ALPHA_MODE_IGNORE, D2D1_COLOR_F, D2D1_PIXEL_FORMAT, D2D_RECT_F},
            D2D1CreateFactory, D2D1_DRAW_TEXT_OPTIONS_CLIP, D2D1_FACTORY_TYPE_SINGLE_THREADED,
            D2D1_RENDER_TARGET_PROPERTIES, D2D1_RENDER_TARGET_TYPE_SOFTWARE,
            D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE, ID2D1DCRenderTarget, ID2D1Factory, ID2D1SolidColorBrush,
        },
        Graphics::DirectWrite::{
            DWriteCreateFactory, DWRITE_FACTORY_TYPE_SHARED, DWRITE_FONT_STRETCH_NORMAL,
            DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_MEASURING_MODE_NATURAL,
            DWRITE_PARAGRAPH_ALIGNMENT_CENTER, DWRITE_PIXEL_GEOMETRY_FLAT, DWRITE_RENDERING_MODE_NATURAL,
            DWRITE_WORD_WRAPPING_NO_WRAP, IDWriteFactory, IDWriteTextFormat,
        },
        Graphics::Dxgi::Common::DXGI_FORMAT_B8G8R8A8_UNORM,
        Graphics::Gdi::{
            BeginPaint, CreateFontW, CreatePen, CreateRoundRectRgn, CreateSolidBrush, DeleteObject,
            DrawTextW, EndPaint, FillRect, GetMonitorInfoW, MonitorFromPoint, RoundRect, SelectObject,
            SetBkMode, SetTextColor, SetWindowRgn, ANTIALIASED_QUALITY, CLIP_DEFAULT_PRECIS,
            DEFAULT_CHARSET, DT_NOPREFIX, DT_SINGLELINE, DT_VCENTER, HBRUSH, HDC, HFONT,
            HPEN, MONITORINFO, MONITOR_DEFAULTTONEAREST, OUT_DEFAULT_PRECIS, PAINTSTRUCT,
            PS_SOLID, TRANSPARENT,
        },
        UI::{
            Shell::{DefSubclassProc, RemoveWindowSubclass, SetWindowSubclass},
            Accessibility::{
                IRawElementProviderSimple, UiaClientsAreListening, UiaRaiseAutomationEvent,
                UiaReturnRawElementProvider, UIA_ToolTipOpenedEventId,
            },
            WindowsAndMessaging::{
                CreateWindowExW, DestroyWindow, GetClientRect, GetForegroundWindow,
                IsWindowVisible, KillTimer, PostMessageW, SendMessageW, SetLayeredWindowAttributes, SetTimer, SetWindowPos, ShowWindow,
                LWA_ALPHA, SW_HIDE, SWP_NOACTIVATE, SWP_NOZORDER, SWP_SHOWWINDOW, WM_APP, WM_DESTROY, WM_GETOBJECT, WM_NCDESTROY,
                WM_PAINT, WM_TIMER, WS_EX_LAYERED, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TRANSPARENT,
                WS_POPUP,
            },
        },
    },
};

const NOTIFY_TOOLTIP_OPENED: u32 = WM_APP + 0x155;
const RETIRE_TOOLTIP: u32 = WM_APP + 0x156;
const RETIRE_TIMER: usize = 1;
const PROVIDER_RETIRE_DELAY_MS: u32 = 250;

pub(super) struct ExportHintPopup {
    hwnd: HWND,
    request: ChoiceHint,
    scale: f32,
}

impl ExportHintPopup {
    pub(super) fn show(owner: &slint::Window, request: ChoiceHint, font_family: &str) -> Result<Self> {
        let owner_hwnd = desktop_shell::window_hwnd(owner)?;
        super::require(unsafe { GetForegroundWindow() } == owner_hwnd, "导出提示的所属窗口不在前台")?;
        let scale = owner.scale_factor();
        let bounds = bounds(owner, &request)?;
        let hwnd = unsafe {
            CreateWindowExW(WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT,
                w!("STATIC"), &HSTRING::from(request.text.as_str()), WS_POPUP,
                bounds.left, bounds.top, bounds.right - bounds.left, bounds.bottom - bounds.top,
                Some(owner_hwnd), None, None, None)?
        };
        let popup = Self { hwnd, request, scale };
        let paint = HintPaint::new(&popup.request, font_family, scale)?;
        let corner_diameter = paint.corner_diameter;
        let mut node = Node::new(Role::Tooltip);
        node.set_label(popup.request.text.as_str());
        node.set_bounds(Rect::new(0.0, 0.0, f64::from(bounds.right - bounds.left), f64::from(bounds.bottom - bounds.top)));
        let accessibility = RefCell::new((Adapter::new(hwnd, false, IgnoreHintActions), HintActivation(Some(node))));
        let paint = Box::new(HintWindow { paint, accessibility });
        let raw = Box::into_raw(paint);
        if !unsafe { SetWindowSubclass(hwnd, Some(paint_hint), 1, raw as usize) }.as_bool() {
            // The subclass did not take ownership of the paint data.
            unsafe { drop(Box::from_raw(raw)); }
            return Err("无法关联导出提示的原生绘制".into());
        }
        let region = unsafe {
            // GDI's region excludes the last pixel at the right and bottom coordinates.
            CreateRoundRectRgn(0, 0, bounds.right - bounds.left + 1,
                bounds.bottom - bounds.top + 1, corner_diameter, corner_diameter)
        };
        if !region.is_invalid() && unsafe { SetWindowRgn(hwnd, Some(region), false) } == 0 {
            unsafe { let _ = DeleteObject(region.into()); }
        }
        unsafe { SetLayeredWindowAttributes(hwnd, COLORREF(0), 255, LWA_ALPHA)?; }
        popup.position(owner)?;
        super::require(unsafe { IsWindowVisible(hwnd) }.as_bool() && unsafe { GetForegroundWindow() } == owner_hwnd,
            "无法无焦点显示导出提示")?;
        Ok(popup)
    }

    pub(super) fn reposition(&mut self, owner: &slint::Window, font_family: &str) {
        if self.scale != owner.scale_factor() && unsafe { GetForegroundWindow() } == desktop_shell::window_hwnd(owner).unwrap_or_default() {
            if let Ok(replacement) = Self::show(owner, self.request.clone(), font_family) {
                *self = replacement;
                return;
            }
        }
        let _ = self.position(owner);
    }

    fn position(&self, owner: &slint::Window) -> Result<()> {
        if unsafe { GetForegroundWindow() } != desktop_shell::window_hwnd(owner)? {
            self.hide();
            return Ok(());
        }
        let bounds = bounds(owner, &self.request)?;
        unsafe {
            let was_visible = IsWindowVisible(self.hwnd).as_bool();
            SetWindowPos(self.hwnd, None, bounds.left, bounds.top, bounds.right - bounds.left,
                bounds.bottom - bounds.top, SWP_NOACTIVATE | SWP_NOZORDER | SWP_SHOWWINDOW)?;
            if !was_visible && UiaClientsAreListening().as_bool() {
                let _ = PostMessageW(Some(self.hwnd), NOTIFY_TOOLTIP_OPENED, WPARAM(0), LPARAM(0));
            }
        }
        Ok(())
    }

    pub(super) fn hide(&self) {
        unsafe { let _ = ShowWindow(self.hwnd, SW_HIDE); }
    }
}

impl Drop for ExportHintPopup {
    fn drop(&mut self) {
        self.hide();
        unsafe {
            if UiaClientsAreListening().as_bool() && SendMessageW(self.hwnd, RETIRE_TOOLTIP, None, None).0 != 0 {
                return;
            }
            let _ = DestroyWindow(self.hwnd);
        }
    }
}

fn bounds(owner: &slint::Window, request: &ChoiceHint) -> Result<RECT> {
    let (x, y) = desktop_shell::screen_point(owner, request.x, request.y)?;
    let scale = owner.scale_factor();
    let width = (request.width * scale).round() as i32;
    let height = (request.height * scale).round() as i32;
    super::require(width > 0 && height > 0, "无法确认导出提示的尺寸")?;
    let monitor = unsafe { MonitorFromPoint(POINT { x, y }, MONITOR_DEFAULTTONEAREST) };
    let mut info = MONITORINFO { cbSize: size_of::<MONITORINFO>() as u32, ..Default::default() };
    super::require(unsafe { GetMonitorInfoW(monitor, &mut info) }.as_bool(), "无法读取导出提示的屏幕边界")?;
    let area = info.rcWork;
    let left = x.clamp(area.left, (area.right - width).max(area.left));
    let top = y.clamp(area.top, (area.bottom - height).max(area.top));
    Ok(RECT { left, top, right: left + width, bottom: top + height })
}

struct HintText {
    target: ID2D1DCRenderTarget,
    format: IDWriteTextFormat,
    ink: ID2D1SolidColorBrush,
    face: D2D1_COLOR_F,
    scale: f32,
}

impl HintText {
    fn new(request: &ChoiceHint, font_family: &str, scale: f32) -> Option<Self> {
        unsafe {
            let drawing: ID2D1Factory = D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None).ok()?;
            let writing: IDWriteFactory = DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED).ok()?;
            let parameters = writing.CreateCustomRenderingParams(
                2.2, 0.0, 0.0, DWRITE_PIXEL_GEOMETRY_FLAT, DWRITE_RENDERING_MODE_NATURAL).ok()?;
            let properties = D2D1_RENDER_TARGET_PROPERTIES {
                r#type: D2D1_RENDER_TARGET_TYPE_SOFTWARE,
                pixelFormat: D2D1_PIXEL_FORMAT {
                    format: DXGI_FORMAT_B8G8R8A8_UNORM,
                    alphaMode: D2D1_ALPHA_MODE_IGNORE,
                },
                dpiX: 96.0,
                dpiY: 96.0,
                ..Default::default()
            };
            let target = drawing.CreateDCRenderTarget(&properties).ok()?;
            target.SetTextRenderingParams(&parameters);
            target.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            let format = writing.CreateTextFormat(&HSTRING::from(font_family), None, DWRITE_FONT_WEIGHT_NORMAL,
                DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, 12.0 * scale, w!("zh-CN")).ok()?;
            format.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER).ok()?;
            format.SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP).ok()?;
            let color = |color: slint::Color| D2D1_COLOR_F {
                r: f32::from(color.red()) / 255.0,
                g: f32::from(color.green()) / 255.0,
                b: f32::from(color.blue()) / 255.0,
                a: 1.0,
            };
            let ink = target.CreateSolidColorBrush(&color(request.foreground), None).ok()?;
            Some(Self { target, format, ink, face: color(request.background), scale })
        }
    }

    unsafe fn draw(&self, dc: HDC, area: &RECT, text: &[u16]) -> bool {
        // Bind only the interior so the opaque text surface cannot cover the GDI rim.
        let margin = (4.0 * self.scale).ceil() as i32;
        let interior = RECT { left: margin, top: margin, right: area.right - margin, bottom: area.bottom - margin };
        if interior.right <= interior.left || interior.bottom <= interior.top || self.target.BindDC(dc, &interior).is_err() {
            return false;
        }
        let inset = 10.0 * self.scale;
        let layout = D2D_RECT_F {
            left: inset - interior.left as f32,
            top: -(interior.top as f32),
            right: area.right as f32 - inset - interior.left as f32,
            bottom: area.bottom as f32 - 2.0 * self.scale - interior.top as f32,
        };
        self.target.BeginDraw();
        self.target.Clear(Some(&self.face));
        self.target.DrawText(text, &self.format, &layout, &self.ink, D2D1_DRAW_TEXT_OPTIONS_CLIP, DWRITE_MEASURING_MODE_NATURAL);
        self.target.EndDraw(None, None).is_ok()
    }
}

struct HintPaint {
    brush: HBRUSH,
    pen: HPEN,
    horizontal_border: HBRUSH,
    direct_text: Option<HintText>,
    font: HFONT,
    foreground: COLORREF,
    text: Vec<u16>,
    corner_diameter: i32,
    text_inset: i32,
    text_rise: i32,
}

impl HintPaint {
    fn new(request: &ChoiceHint, font_family: &str, scale: f32) -> Result<Self> {
        let rgb = |color: slint::Color| COLORREF(u32::from(color.red()) |
            (u32::from(color.green()) << 8) | (u32::from(color.blue()) << 16));
        let paint = unsafe {
            Self {
                brush: CreateSolidBrush(rgb(request.background)),
                pen: CreatePen(PS_SOLID, (scale.round() as i32).max(1), rgb(request.border)),
                horizontal_border: CreateSolidBrush(rgb(request.horizontal_border)),
                direct_text: HintText::new(request, font_family, scale),
                font: CreateFontW(-(12.0 * scale).round() as i32, 0, 0, 0, 400, 0, 0, 0,
                    DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, ANTIALIASED_QUALITY,
                    0, &HSTRING::from(font_family)),
                foreground: rgb(request.foreground),
                text: request.text.as_str().encode_utf16().collect(),
                corner_diameter: (8.0 * scale).round() as i32,
                text_inset: (10.0 * scale).round() as i32,
                text_rise: scale.round() as i32,
            }
        };
        super::require(!paint.brush.is_invalid() && !paint.pen.is_invalid() && !paint.horizontal_border.is_invalid() && !paint.font.is_invalid(),
            "无法创建导出提示的绘制资源")?;
        Ok(paint)
    }

    unsafe fn draw(&self, hwnd: HWND) {
        let mut paint = PAINTSTRUCT::default();
        let dc = BeginPaint(hwnd, &mut paint);
        let mut area = RECT::default();
        if !dc.is_invalid() && GetClientRect(hwnd, &mut area).is_ok() {
            let brush = SelectObject(dc, self.brush.into());
            let pen = SelectObject(dc, self.pen.into());
            let _ = RoundRect(dc, 0, 0, area.right, area.bottom, self.corner_diameter, self.corner_diameter);
            let left = self.corner_diameter;
            let right = area.right - self.corner_diameter;
            if right > left {
                let top = RECT { left, top: 0, right, bottom: 1 };
                let bottom = RECT { left, top: area.bottom - 1, right, bottom: area.bottom };
                FillRect(dc, &top, self.horizontal_border);
                FillRect(dc, &bottom, self.horizontal_border);
            }
            if !self.direct_text.as_ref().is_some_and(|renderer| renderer.draw(dc, &area, &self.text)) {
                let font = SelectObject(dc, self.font.into());
                SetTextColor(dc, self.foreground);
                SetBkMode(dc, TRANSPARENT);
                area.left += self.text_inset;
                area.right -= self.text_inset;
                area.top -= self.text_rise;
                area.bottom -= self.text_rise;
                DrawTextW(dc, &mut self.text.clone(), &mut area, DT_SINGLELINE | DT_VCENTER | DT_NOPREFIX);
                SelectObject(dc, font);
            }
            SelectObject(dc, pen);
            SelectObject(dc, brush);
        }
        let _ = EndPaint(hwnd, &paint);
    }
}

impl Drop for HintPaint {
    fn drop(&mut self) {
        unsafe {
            let _ = DeleteObject(self.font.into());
            let _ = DeleteObject(self.horizontal_border.into());
            let _ = DeleteObject(self.pen.into());
            let _ = DeleteObject(self.brush.into());
        }
    }
}

struct HintWindow {
    paint: HintPaint,
    accessibility: RefCell<(Adapter, HintActivation)>,
}

struct HintActivation(Option<Node>);

impl ActivationHandler for HintActivation {
    fn request_initial_tree(&mut self) -> Option<TreeUpdate> {
        let root = NodeId(0);
        let inactive_focus = NodeId(1);
        let mut tooltip = self.0.take()?;
        // AccessKit requires a focus node even for inactive windows. Keep it out
        // of the exposed tree so the tooltip itself stays non-focusable.
        let mut placeholder = Node::new(Role::GenericContainer);
        placeholder.set_hidden();
        tooltip.set_children(vec![inactive_focus]);
        Some(TreeUpdate {
            nodes: vec![(root, tooltip), (inactive_focus, placeholder)],
            tree: Some(TreeInfo::new(root)),
            tree_id: TreeId::ROOT,
            focus: inactive_focus,
        })
    }
}

struct IgnoreHintActions;

impl ActionHandler for IgnoreHintActions {
    fn do_action(&mut self, _: ActionRequest) {}
}

unsafe extern "system" fn paint_hint(hwnd: HWND, msg: u32, wparam: WPARAM, lparam: LPARAM,
    subclass: usize, data: usize) -> LRESULT {
    let window = data as *mut HintWindow;
    match msg {
        WM_PAINT => {
            (*window).paint.draw(hwnd);
            return LRESULT(0);
        }
        WM_GETOBJECT => {
            let response = (*window).accessibility.try_borrow_mut().ok().and_then(|mut state| {
                let (adapter, activation) = &mut *state;
                adapter.handle_wm_getobject(wparam, lparam, activation)
            });
            // UI Automation can re-enter this window while returning a provider.
            if let Some(response) = response { return response.into(); }
        }
        NOTIFY_TOOLTIP_OPENED => {
            if IsWindowVisible(hwnd).as_bool() {
                let provider = (*window).accessibility.try_borrow_mut().ok().map(|mut state| {
                    let (adapter, activation) = &mut *state;
                    adapter.root_provider(activation)
                });
                // The event can call WM_GETOBJECT synchronously.
                if let Some(provider) = provider {
                    let _ = UiaRaiseAutomationEvent(&provider, UIA_ToolTipOpenedEventId);
                }
            }
            return LRESULT(0);
        }
        RETIRE_TOOLTIP => {
            // The hidden window owns the AccessKit tree used by the queued close event.
            let timer = SetTimer(Some(hwnd), RETIRE_TIMER, PROVIDER_RETIRE_DELAY_MS, None);
            return LRESULT(isize::from(timer != 0));
        }
        WM_TIMER if wparam.0 == RETIRE_TIMER => {
            let _ = KillTimer(Some(hwnd), RETIRE_TIMER);
            let _ = DestroyWindow(hwnd);
            return LRESULT(0);
        }
        WM_DESTROY => {
            UiaReturnRawElementProvider(hwnd, WPARAM(0), LPARAM(0), None::<&IRawElementProviderSimple>);
        }
        WM_NCDESTROY => {
            let _ = RemoveWindowSubclass(hwnd, Some(paint_hint), subclass);
            drop(Box::from_raw(window));
        }
        _ => {}
    }
    DefSubclassProc(hwnd, msg, wparam, lparam)
}
