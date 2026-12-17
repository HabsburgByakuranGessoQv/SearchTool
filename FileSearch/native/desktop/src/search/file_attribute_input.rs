use crate::{Result, require};
use chrono::{DateTime, Datelike, Local, NaiveDate};
use windows::{
    Win32::{
        Foundation::SYSTEMTIME,
        Globalization::{
            DATE_LONGDATE, DATE_SHORTDATE, GetDateFormatEx, GetLocaleInfoEx,
            LOCALE_USER_DEFAULT, LOCALE_SDECIMAL, LOCALE_SNEGATIVESIGN,
            LOCALE_SPOSITIVESIGN, LOCALE_STHOUSAND,
        },
        System::{Ole::{VAR_DATEVALUEONLY, VarDateFromStr}, Variant::VariantTimeToSystemTime},
    },
    core::{HSTRING, PCWSTR},
};

const BYTES_PER_MB: u128 = 1 << 20;
const FRACTION_SCALE: u128 = 10u128.pow(20);
const INVALID_SIZE: &str = "请填写有效的文件大小。";

pub(super) fn locale_value(field: u32) -> String {
    let mut buffer = [0u16; 128];
    let length = unsafe { GetLocaleInfoEx(PCWSTR::null(), field, Some(&mut buffer)) };
    if length > 0 { String::from_utf16_lossy(&buffer[..length as usize - 1]) } else { String::new() }
}

struct NumberFormat {
    decimal: String,
    group: String,
    positive: String,
    negative: String,
}

fn number_format() -> &'static NumberFormat {
    static FORMAT: std::sync::OnceLock<NumberFormat> = std::sync::OnceLock::new();
    FORMAT.get_or_init(|| {
        fn or(field: u32, fallback: &str) -> String {
            let actual = locale_value(field);
            if actual.is_empty() { fallback.into() } else { actual }
        }
        NumberFormat {
            decimal: or(LOCALE_SDECIMAL, "."),
            group: locale_value(LOCALE_STHOUSAND),
            positive: or(LOCALE_SPOSITIVESIGN, "+"),
            negative: or(LOCALE_SNEGATIVESIGN, "-"),
        }
    })
}

pub(super) fn size_display(bytes: &str) -> String {
    format_bytes(bytes, &number_format().decimal)
}

fn format_bytes(bytes: &str, decimal: &str) -> String {
    let Ok(bytes) = bytes.trim().parse::<u64>() else { return bytes.into() };
    let bytes = u128::from(bytes);
    let whole = bytes / BYTES_PER_MB;
    let fraction = bytes % BYTES_PER_MB * (FRACTION_SCALE / BYTES_PER_MB);
    if fraction == 0 { return whole.to_string(); }
    format!("{whole}{decimal}{}", format!("{fraction:020}").trim_end_matches('0'))
}

pub(super) fn size_bytes(input: &str, prior: &str) -> Result<String> {
    let format = number_format();
    if input.trim() == format_bytes(prior, &format.decimal) {
        return Ok(prior.into());
    }
    parse_mb(input, format)
}

fn parse_mb(input: &str, format: &NumberFormat) -> Result<String> {
    let input = input.trim();
    if input.is_empty() { return Ok(String::new()); }
    let (input, negative) = [
        (format.negative.as_str(), true), (format.positive.as_str(), false),
    ].into_iter().find_map(|(sign, negative)| {
        let rest = input.strip_prefix(sign).or_else(|| input.strip_suffix(sign))?;
        Some((rest, negative))
    }).unwrap_or((input, false));
    let (whole, fraction) = input.split_once(&format.decimal).unwrap_or((input, ""));
    let whole = if format.group.is_empty() || !whole.contains(&format.group) {
        whole.to_owned()
    } else {
        require(whole.starts_with(|ch: char| ch.is_ascii_digit()), INVALID_SIZE)?;
        whole.replace(&format.group, "")
    };
    require((!whole.is_empty() || !fraction.is_empty()) &&
        whole.bytes().chain(fraction.bytes()).all(|byte| byte.is_ascii_digit()), INVALID_SIZE)?;
    let significant_fraction = fraction.trim_end_matches('0');
    let whole = whole.trim_start_matches('0');
    let whole = if whole.is_empty() { 0 } else { whole.parse::<u128>().map_err(|_| INVALID_SIZE)? };
    let maximum_mb = i64::MAX as u128 / BYTES_PER_MB;
    require((!negative || (whole == 0 && significant_fraction.is_empty())) &&
        (whole < maximum_mb || (whole == maximum_mb && significant_fraction.is_empty())), INVALID_SIZE)?;
    // One byte has an exact, terminating representation at 20 MB decimal places.
    let digits = &fraction[..fraction.len().min(20)];
    let fractional_bytes = if digits.is_empty() { 0 } else {
        digits.parse::<u128>().map_err(|_| INVALID_SIZE)? * BYTES_PER_MB / 10u128.pow(digits.len() as u32)
    };
    Ok((whole * BYTES_PER_MB + fractional_bytes).to_string())
}

pub(super) fn read_day(input: &str) -> Option<NaiveDate> {
    let input = input.trim();
    if input.is_empty() || input.len() > 256 || input.contains('\0') { return None; }
    if input.len() == 10 && input.as_bytes()[4] == b'-' && input.as_bytes()[7] == b'-' {
        return NaiveDate::parse_from_str(input, "%Y-%m-%d").ok().filter(|day| (1..=9999).contains(&day.year()));
    }
    // OLE's two-digit year window also consumes explicit years 0001–0099.
    let explicit_year = input.match_indices("00").find_map(|(start, _)| {
        let stop = start + 4;
        let bytes = input.as_bytes();
        if start > 0 && bytes[start - 1].is_ascii_digit() || bytes.get(stop).is_some_and(u8::is_ascii_digit) {
            return None;
        }
        let digits = input.get(start..stop)?;
        if !digits.bytes().all(|byte| byte.is_ascii_digit()) { return None; }
        Some((start..stop, digits.parse::<i32>().ok()?))
    });
    if let Some((span, year)) = explicit_year {
        if year == 0 { return None; }
        // An offset of five Gregorian cycles preserves the month, day and weekday.
        let substitute = year + 2000;
        let mut date = input.to_owned();
        date.replace_range(span, &substitute.to_string());
        return read_windows_day(&date).filter(|day| day.year() == substitute)?.with_year(year);
    }
    read_windows_day(input)
}

fn read_windows_day(input: &str) -> Option<NaiveDate> {
    let value = unsafe { VarDateFromStr(&HSTRING::from(input), LOCALE_USER_DEFAULT, VAR_DATEVALUEONLY) }.ok()?;
    let mut date = SYSTEMTIME::default();
    if unsafe { VariantTimeToSystemTime(value, &mut date) } == 0 { return None; }
    NaiveDate::from_ymd_opt(date.wYear.into(), date.wMonth.into(), date.wDay.into())
}

pub(super) fn display_day(day: NaiveDate, short: bool) -> String {
    if !(1..=9999).contains(&day.year()) { return String::new(); }
    let date = SYSTEMTIME {
        wYear: day.year() as u16, wMonth: day.month() as u16, wDay: day.day() as u16, ..Default::default()
    };
    let mut buffer = [0u16; 128];
    let format = if short { DATE_SHORTDATE } else { DATE_LONGDATE };
    let length = unsafe { GetDateFormatEx(PCWSTR::null(), format, Some(&date), PCWSTR::null(), Some(&mut buffer), PCWSTR::null()) };
    if length > 0 { String::from_utf16_lossy(&buffer[..length as usize - 1]) } else { day.to_string() }
}

pub(super) fn date_display(source: &str) -> String {
    let day = NaiveDate::parse_from_str(source, "%Y-%m-%d").ok()
        .or_else(|| DateTime::parse_from_rfc3339(source).ok().map(|instant| instant.with_timezone(&Local).date_naive()));
    day.map_or_else(|| source.into(), |day| display_day(day, false))
}

pub(super) fn date_text(input: &str, prior: &str) -> Result<String> {
    let input = input.trim();
    if input.is_empty() { return Ok(String::new()); }
    if input == date_display(prior) { return Ok(prior.into()); }
    if DateTime::parse_from_rfc3339(input).is_ok() { return Ok(input.into()); }
    read_day(input).map(|day| day.to_string()).ok_or_else(|| "请填写有效的日期。".into())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn megabytes_round_down_without_losing_saved_bytes() {
        let en = NumberFormat { decimal: ".".into(), group: ",".into(), positive: "+".into(), negative: "-".into() };
        for (input, bytes) in [("  ", ""), (".5", "524288"), ("1,024.5+", "1074266112"),
            ("0.00000095367431640625", "1"), ("0.00000095367431640624999", "0"),
            ("8796093022207", "9223372036853727232")] {
            assert_eq!(parse_mb(input, &en).unwrap(), bytes, "{input}");
        }
        for invalid in ["1e3", "1.2.3", "-0.25", ".", "8796093022207.000001", "8796093022208"] {
            assert!(parse_mb(invalid, &en).is_err(), "{invalid}");
        }
        let de = NumberFormat { decimal: ",".into(), group: ".".into(), ..en };
        assert_eq!(parse_mb("1,5", &de).unwrap(), "1572864");
        let prior = i64::MAX.to_string();
        assert_eq!(size_bytes(&size_display(&prior), &prior).unwrap(), prior);
        assert_eq!(parse_mb(&format_bytes("85393232", ","), &de).unwrap(), "85393232");
    }

    #[test]
    fn localized_date_input_keeps_exact_existing_instant_until_edited() {
        let old = "2020-01-02T09:30:00.123456700+08:00";
        assert_eq!(date_text(&date_display(old), old).unwrap(), old);
        assert_eq!(date_text("2020-02-29", old).unwrap(), "2020-02-29");
        let day = NaiveDate::from_ymd_opt(2020, 2, 29).unwrap();
        for short in [true, false] {
            assert_eq!(read_day(&display_day(day, short)), Some(day));
        }
        assert!(date_text("2020-02-30", old).is_err());
    }

    #[test]
    fn four_digit_years_below_one_hundred_remain_in_the_original_century() {
        for year in [1, 99, 100] {
            let day = NaiveDate::from_ymd_opt(year, 1, 2).unwrap();
            assert_eq!(read_day(&day.to_string()), Some(day));
            for short in [true, false] {
                if locale_value(windows::Win32::Globalization::LOCALE_SSHORTDATE).contains("yyyy") || !short {
                    assert_eq!(read_day(&display_day(day, short)), Some(day));
                }
            }
        }
    }
}
