use crate::{AdvancedConditionsWindow, AdvancedDraft, CalendarDate, DatePointInput, FileDateRangeWindow, Result,
    SearchWindow, date_picker, desktop_shell, file_attribute_input::{display_day, read_day},
    file_dates::{self, Bounds, CustomDateRange, DateAnchor, DatePoint, DateUnit, RelativePoint, TimeAnchor, TimeUnit}};
use chrono::{DateTime, FixedOffset, Local, Timelike, Utc};
use slint::{CloseRequestResponse, ComponentHandle, LogicalSize, Weak, winit_030::WinitWindowAccessor};

fn input(point: Option<&DatePoint>, end: bool) -> DatePointInput {
    let mut state = DatePointInput {
        clock: if end { "23:59:59.9999999" } else { "00:00:00" }.into(),
        date_offset: "0".into(), time_offset: "0".into(),
        time_anchor: if end { TimeAnchor::DayEnd } else { TimeAnchor::DayStart } as i32,
        time_unit: TimeUnit::Hours as i32, ..DatePointInput::default()
    };
    if let Some(point) = point {
        if let Some(fixed) = point.fixed.as_deref() {
            if let Ok(instant) = file_dates::read_fixed(fixed) {
                state.mode = 1;
                state.date = display_day(instant.date_naive(), true).into();
                state.selected_date = instant.date_naive().to_string().into();
                let clock = instant.format("%H:%M:%S");
                let ticks = instant.nanosecond() / 100;
                state.clock = if ticks == 0 { clock.to_string() } else {
                    format!("{clock}.{}", format!("{ticks:07}").trim_end_matches('0'))
                }.into();
                state.fixed_source = fixed.into();
            }
        } else if let Some(relative) = &point.relative {
            state.mode = 2;
            state.date_anchor = relative.date as i32;
            state.date_offset = relative.date_offset.to_string().into();
            state.date_unit = relative.date_unit as i32;
            state.time_anchor = relative.time as i32;
            state.time_offset = relative.time_offset.to_string().into();
            state.time_unit = relative.time_unit as i32;
        }
    }
    state
}

fn read(input: DatePointInput, end: bool) -> Result<Option<DatePoint>> {
    let label = if end { "截止" } else { "起始" };
    let invalid = "请选择有效的时点或单位。";
    let offset = |text: &str| text.trim().parse::<i32>().map_err(|_| format!("请填写有效的{label}偏移整数。"));
    match input.mode {
        0 => Ok(None),
        1 => {
            let date = if input.selected_date.is_empty() { &input.date } else { &input.selected_date };
            let day = read_day(date).ok_or_else(|| format!("请选择有效的{label}日期。"))?;
            let clock = file_dates::parse_clock(&input.clock)
                .ok_or_else(|| format!("请用 24 小时制填写{label}时间，如 09:30。"))?;
            let fixed = file_dates::fixed_point(day.and_time(clock), end, &input.fixed_source)?;
            Ok(Some(DatePoint { fixed: Some(fixed), relative: None }))
        }
        2 => {
            let date = *DateAnchor::ALL.get(input.date_anchor as usize).ok_or(invalid)?;
            let date_unit = *DateUnit::ALL.get(input.date_unit as usize).ok_or(invalid)?;
            let time = *TimeAnchor::ALL.get(input.time_anchor as usize).ok_or(invalid)?;
            let time_unit = *TimeUnit::ALL.get(input.time_unit as usize).ok_or(invalid)?;
            let relative = RelativePoint { date, date_unit, time, time_unit,
                date_offset: offset(&input.date_offset)?, time_offset: offset(&input.time_offset)? };
            Ok(Some(DatePoint { fixed: None, relative: Some(relative) }))
        }
        _ => Err(invalid.into()),
    }
}

fn current(editor: &FileDateRangeWindow) -> Result<(CustomDateRange, Bounds)> {
    let range = CustomDateRange { from: read(editor.get_from_value(), false)?, through: read(editor.get_through_value(), true)? };
    let bounds = range.resolve(Utc::now(), &Local)?;
    Ok((range, bounds))
}

fn refresh(editor: &FileDateRangeWindow) -> Option<CustomDateRange> {
    match current(editor) {
        Ok((range, (from, through))) => {
            let format = |value: Option<DateTime<FixedOffset>>| {
                value.map_or_else(|| "不限".into(), |instant| instant.format("%Y-%m-%d %H:%M:%S %:z").to_string())
            };
            let mut message = format!("当前范围  {}  至  {}", format(from), format(through));
            if [&range.from, &range.through].into_iter().flatten().any(|point| point.relative.is_some()) {
                message.push_str("\n相对时点在开始扫描时确定。");
            }
            editor.set_invalid(false);
            editor.set_preview(message.into());
            Some(range)
        }
        Err(error) => {
            editor.set_invalid(true);
            editor.set_preview(error.to_string().into());
            None
        }
    }
}

#[derive(Clone)]
struct DateEditor {
    main: Weak<SearchWindow>,
    advanced: Weak<AdvancedConditionsWindow>,
    editor: Weak<FileDateRangeWindow>,
}

impl DateEditor {
    fn open(&self, nested: bool) {
        let (Some(main), Some(advanced), Some(editor)) = (self.main.upgrade(), self.advanced.upgrade(), self.editor.upgrade()) else { return };
        if main.get_section() != 0 || !main.get_ready() || main.get_busy() || main.get_scanning()
            || main.get_index_running() || main.get_exit_pending() || main.get_exit_preparing()
            || main.get_owned_dialog_open() != nested || advanced.window().is_visible() != nested
            || editor.window().is_visible() { return; }
        let (owner, fields) = if nested { (advanced.window(), advanced.global::<AdvancedDraft>()) }
            else { (main.window(), main.global::<AdvancedDraft>()) };
        let initial = serde_json::from_str::<CustomDateRange>(&fields.get_scan_custom_dates()).ok();
        editor.set_initial_from(input(initial.as_ref().and_then(|range| range.from.as_ref()), false));
        editor.set_initial_through(input(initial.as_ref().and_then(|range| range.through.as_ref()), true));
        editor.set_dark(main.get_dark());
        editor.set_ui_font(main.get_ui_font());
        editor.window().set_size(LogicalSize::new(504., 401.));
        editor.invoke_load_points();
        editor.set_active(true);
        refresh(&editor);
        main.set_owned_dialog_open(true);
        match desktop_shell::show_window_owned_by(owner, owner, editor.window()) {
            Ok(()) => editor.invoke_focus_first(),
            Err(error) => {
                editor.set_active(false);
                main.set_owned_dialog_open(nested);
                main.set_status(format!("未打开自定义日期时点：{error}").into());
            }
        }
    }

    fn close(&self, accept: bool) {
        let (Some(main), Some(advanced), Some(editor)) = (self.main.upgrade(), self.advanced.upgrade(), self.editor.upgrade()) else { return };
        if !editor.get_active() || !editor.window().is_visible() { return; }
        let nested = advanced.window().is_visible();
        let (owner, fields) = if nested { (advanced.window(), advanced.global::<AdvancedDraft>()) }
            else { (main.window(), main.global::<AdvancedDraft>()) };
        if accept {
            let Some(range) = refresh(&editor) else { return };
            if main.get_exit_pending() || main.get_exit_preparing() { return; }
            let Ok(text) = serde_json::to_string(&range) else { return };
            fields.set_scan_custom_dates(text.into());
        }
        editor.set_active(false);
        desktop_shell::hide_child_window(owner, editor.window());
        main.set_owned_dialog_open(nested);
        fields.set_custom_date_focus(fields.get_custom_date_focus() + 1);
        crate::finish_deferred_session_notice(&main);
    }
}

fn serve_calendar(calendar: CalendarDate<'_>) {
    calendar.on_open_at(|text| date_picker::open_at(&text));
    calendar.on_move(date_picker::move_cursor);
    calendar.on_month_edge(date_picker::month_edge);
    calendar.on_page(date_picker::page);
    calendar.on_display(date_picker::display);
    calendar.on_selected_day(date_picker::selected_day);
}

pub(super) fn wire(main: &SearchWindow, advanced: &AdvancedConditionsWindow, editor: &FileDateRangeWindow) {
    let _ = editor.window().has_winit_window();
    desktop_shell::track_window_icons(editor.window());
    serve_calendar(main.global::<CalendarDate>());
    serve_calendar(advanced.global::<CalendarDate>());
    serve_calendar(editor.global::<CalendarDate>());
    let link = DateEditor { main: main.as_weak(), advanced: advanced.as_weak(), editor: editor.as_weak() };
    let view = editor.as_weak();
    editor.on_refresh(move || { if let Some(editor) = view.upgrade() { refresh(&editor); } });
    let open = link.clone();
    main.global::<AdvancedDraft>().on_edit_custom_dates(move || open.open(false));
    let open = link.clone();
    advanced.global::<AdvancedDraft>().on_edit_custom_dates(move || open.open(true));
    let close = link.clone();
    editor.on_confirm(move || close.close(true));
    let close = link.clone();
    editor.on_cancel(move || close.close(false));
    editor.window().on_close_requested(move || {
        link.close(false);
        CloseRequestResponse::KeepWindowShown
    });
}
