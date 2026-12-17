use crate::{CalendarCell, CalendarPage, file_attribute_input::{display_day, locale_value, read_day}};
use chrono::{DateTime, Datelike, Local, Months, NaiveDate, TimeDelta};
use slint::{ModelRc, SharedString, VecModel};
use std::sync::OnceLock;
use windows::Win32::Globalization::{LOCALE_IFIRSTDAYOFWEEK, LOCALE_SABBREVMONTHNAME1, LOCALE_SMONTHNAME1, LOCALE_SSHORTESTDAYNAME1};

fn valid_day(day: NaiveDate) -> bool { (1..=9999).contains(&day.year()) }

fn encode(day: NaiveDate) -> i32 { day.year() * 10000 + day.month() as i32 * 100 + day.day() as i32 }

fn decode(key: i32) -> Option<NaiveDate> {
    NaiveDate::from_ymd_opt(key / 10000, (key / 100 % 100) as u32, (key % 100) as u32).filter(|day| valid_day(*day))
}

pub(super) fn open_at(input: &str) -> i32 {
    let stored = DateTime::parse_from_rfc3339(input).ok().map(|instant| instant.with_timezone(&Local).date_naive());
    encode(stored.or_else(|| read_day(input)).unwrap_or_else(|| Local::now().date_naive()))
}

pub(super) fn move_cursor(current: i32, days: i32, months: i32) -> i32 {
    let Some(day) = decode(current) else { return open_at(""); };
    let months_from_start = (day.year() - 1) * 12 + day.month0() as i32;
    let months = months.clamp(-months_from_start, 9999 * 12 - 1 - months_from_start);
    let shifted = if months < 0 {
        day.checked_sub_months(Months::new(months.unsigned_abs()))
    } else {
        day.checked_add_months(Months::new(months as u32))
    }.unwrap_or(day);
    shifted.checked_add_signed(TimeDelta::days(i64::from(days))).filter(|day| valid_day(*day)).map_or(encode(shifted), encode)
}

pub(super) fn month_edge(key: i32, end: bool) -> i32 {
    let Some(day) = decode(key) else { return open_at(""); };
    let first = day.with_day(1).unwrap();
    if !end { return encode(first); }
    encode(first.checked_add_months(Months::new(1)).and_then(|next| next.pred_opt()).unwrap_or(day))
}

struct CalendarLabels {
    weekdays: Vec<SharedString>,
    first_weekday: i32,
    months: Vec<SharedString>,
    short_months: Vec<SharedString>,
}

fn calendar_labels() -> &'static CalendarLabels {
    static LABELS: OnceLock<CalendarLabels> = OnceLock::new();
    LABELS.get_or_init(|| {
        let first_weekday = locale_value(LOCALE_IFIRSTDAYOFWEEK).parse::<i32>().ok().filter(|value| (0..=6).contains(value)).unwrap_or(6);
        let weekdays = (0..7).map(|index| {
            let day = (first_weekday + index) as u32 % 7;
            nonempty(locale_value(LOCALE_SSHORTESTDAYNAME1 + day), ["Mo", "Tu", "We", "Th", "Fr", "Sa", "Su"][day as usize])
        }).collect();
        let month_names = |field| (0..12).map(|index| nonempty(locale_value(field + index), &(index + 1).to_string())).collect();
        CalendarLabels { weekdays, first_weekday, months: month_names(LOCALE_SMONTHNAME1), short_months: month_names(LOCALE_SABBREVMONTHNAME1) }
    })
}

fn nonempty(label: String, fallback: &str) -> SharedString {
    if label.is_empty() { fallback.into() } else { label.into() }
}

pub(super) fn page(key: i32, level: i32) -> CalendarPage {
    let day = decode(key).unwrap_or_else(|| Local::now().date_naive());
    let labels = calendar_labels();
    let mut weekdays = ModelRc::default();
    let (title, days) = match level {
        1 => {
            let days = (1..=12).map(|month| {
                let date = NaiveDate::from_ymd_opt(day.year(), month, 1).unwrap();
                CalendarCell { key: encode(date), label: labels.short_months[date.month0() as usize].clone(),
                    description: format!("{} {}", labels.months[date.month0() as usize], day.year()).into(), adjacent: false }
            }).collect::<Vec<_>>();
            (day.year().to_string(), days)
        }
        2 => {
            let decade = day.year() / 10 * 10;
            let days = (decade - 1..=decade + 10).map(|year| {
                if !(1..=9999).contains(&year) { return CalendarCell::default(); }
                let text: SharedString = year.to_string().into();
                CalendarCell { key: encode(NaiveDate::from_ymd_opt(year, 1, 1).unwrap()),
                    label: text.clone(), description: text, adjacent: year < decade || year >= decade + 10 }
            }).collect::<Vec<_>>();
            (format!("{}–{}", decade.max(1), (decade + 9).min(9999)), days)
        }
        _ => {
            let first = day.with_day(1).unwrap();
            let leading = (first.weekday().num_days_from_monday() as i32 - labels.first_weekday).rem_euclid(7);
            let days = (0..42).map(|index| {
                let date = first + TimeDelta::days(i64::from(index - leading));
                if !valid_day(date) { return CalendarCell::default(); }
                CalendarCell { key: encode(date), label: date.day().to_string().into(),
                    description: display_day(date, false).into(), adjacent: date.month() != day.month() }
            }).collect::<Vec<_>>();
            weekdays = ModelRc::new(VecModel::from(labels.weekdays.clone()));
            (format!("{} {}", labels.months[day.month0() as usize], day.year()), days)
        }
    };
    CalendarPage { title: title.into(), weekdays, cells: ModelRc::new(VecModel::from(days)) }
}

pub(super) fn display(key: i32, short: bool) -> SharedString {
    decode(key).map_or_else(SharedString::default, |day| display_day(day, short).into())
}

pub(super) fn selected_day(key: i32) -> SharedString {
    decode(key).map_or_else(SharedString::default, |day| day.to_string().into())
}
