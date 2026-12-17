use crate::{Result, require};
use chrono::{DateTime, Datelike, FixedOffset, Local, Months, NaiveDate, NaiveDateTime, NaiveTime,
    TimeDelta, TimeZone, Timelike, Utc};
use serde::{Deserialize, Serialize};

// Keep the existing persisted mode numbers. The order on screen is the WPF order.
pub(super) const MODE_ORDER: [i32; 7] = [0, 5, 1, 2, 3, 4, 6];
pub(super) const CUSTOM_MODE: i32 = 6;

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub(super) enum DateAnchor { Today, WeekStart, WeekEnd, MonthStart, MonthEnd, YearStart, YearEnd }
impl DateAnchor {
    pub(super) const ALL: [Self; 7] = [Self::Today, Self::WeekStart, Self::WeekEnd,
        Self::MonthStart, Self::MonthEnd, Self::YearStart, Self::YearEnd];
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub(super) enum TimeAnchor { DayStart, DayEnd, Now, HourStart, HourEnd, MinuteStart, MinuteEnd }
impl TimeAnchor {
    pub(super) const ALL: [Self; 7] = [Self::DayStart, Self::DayEnd, Self::Now, Self::HourStart,
        Self::HourEnd, Self::MinuteStart, Self::MinuteEnd];
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub(super) enum DateUnit { Days, Weeks, Months, Years }
impl DateUnit {
    pub(super) const ALL: [Self; 4] = [Self::Days, Self::Weeks, Self::Months, Self::Years];
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub(super) enum TimeUnit { Seconds, Minutes, Hours }
impl TimeUnit {
    pub(super) const ALL: [Self; 3] = [Self::Seconds, Self::Minutes, Self::Hours];
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct RelativePoint {
    pub date: DateAnchor,
    pub date_offset: i32,
    pub date_unit: DateUnit,
    pub time: TimeAnchor,
    pub time_offset: i32,
    pub time_unit: TimeUnit,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct DatePoint {
    pub fixed: Option<String>,
    pub relative: Option<RelativePoint>,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct CustomDateRange {
    pub from: Option<DatePoint>,
    pub through: Option<DatePoint>,
}

pub(super) type Bounds = (Option<DateTime<FixedOffset>>, Option<DateTime<FixedOffset>>);

impl CustomDateRange {
    pub(super) fn validate(&self) -> Result<()> {
        let invalid = "请至少设置一个有效的起始或截止时点。";
        require(self.from.is_some() || self.through.is_some(), invalid)?;
        for point in [&self.from, &self.through].into_iter().flatten() {
            match (&point.fixed, &point.relative) {
                (Some(fixed), None) => { read_fixed(fixed)?; }
                (None, Some(_)) => {}
                _ => return Err(invalid.into()),
            }
        }
        Ok(())
    }

    pub(super) fn resolve(&self, now: DateTime<Utc>, zone: &impl TimeZone) -> Result<Bounds> {
        self.validate()?;
        let local = now.with_nanosecond(now.nanosecond() / 100 * 100).unwrap_or(now)
            .with_timezone(zone).fixed_offset();
        let from = self.from.as_ref().map(|point| point.resolve(local, false, zone)).transpose()?;
        let through = self.through.as_ref().map(|point| point.resolve(local, true, zone)).transpose()?;
        require(!matches!((from, through), (Some(left), Some(right)) if left > right), "日期起始不能晚于截止。")?;
        Ok((from, through))
    }
}

impl DatePoint {
    fn resolve(&self, now: DateTime<FixedOffset>, end: bool, zone: &impl TimeZone) -> Result<DateTime<FixedOffset>> {
        if let Some(relative) = &self.relative { return relative.resolve(now, end, zone); }
        read_fixed(self.fixed.as_deref().unwrap_or_default())
    }
}

pub(super) fn read_fixed(input: &str) -> Result<DateTime<FixedOffset>> {
    require(input.len() <= 64, "日期输入过长")?;
    let instant = DateTime::parse_from_rfc3339(input).map_err(|_| "固定日期时间无效。")?;
    require((1..=9999).contains(&instant.year()) && (1..=9999).contains(&instant.naive_utc().year())
        && instant.offset().local_minus_utc().abs() <= 14 * 3600
        && instant.nanosecond() < 1_000_000_000 && instant.nanosecond() % 100 == 0,
        "日期超出后台精度或范围")?;
    Ok(instant)
}

impl RelativePoint {
    fn resolve(&self, now: DateTime<FixedOffset>, end: bool, zone: &impl TimeZone) -> Result<DateTime<FixedOffset>> {
        let overflow = "偏移后的时点超出有效日期范围。";
        let today = now.date_naive();
        let anchor = match self.date {
            DateAnchor::Today => today,
            DateAnchor::WeekStart => period_days(2, today)?.0,
            DateAnchor::WeekEnd => period_days(2, today)?.1,
            DateAnchor::MonthStart => period_days(3, today)?.0,
            DateAnchor::MonthEnd => period_days(3, today)?.1,
            DateAnchor::YearStart => period_days(4, today)?.0,
            DateAnchor::YearEnd => period_days(4, today)?.1,
        };
        let date = match self.date_unit {
            DateUnit::Days => anchor.checked_add_signed(TimeDelta::days(i64::from(self.date_offset))),
            DateUnit::Weeks => anchor.checked_add_signed(TimeDelta::weeks(i64::from(self.date_offset))),
            DateUnit::Months | DateUnit::Years => {
                let amount = self.date_offset.unsigned_abs().checked_mul(if self.date_unit == DateUnit::Years { 12 } else { 1 }).ok_or(overflow)?;
                let months = Months::new(amount);
                if self.date_offset < 0 { anchor.checked_sub_months(months) } else { anchor.checked_add_months(months) }
            }
        }.filter(|day| (1..=9999).contains(&day.year())).ok_or(overflow)?;
        let hour = now.hour();
        let minute = now.minute();
        let clock = match self.time {
            TimeAnchor::DayStart => NaiveTime::MIN,
            TimeAnchor::DayEnd => NaiveTime::from_hms_nano_opt(23, 59, 59, 999_999_900).unwrap(),
            TimeAnchor::Now => now.time(),
            TimeAnchor::HourStart => NaiveTime::from_hms_opt(hour, 0, 0).unwrap(),
            TimeAnchor::HourEnd => NaiveTime::from_hms_nano_opt(hour, 59, 59, 999_999_900).unwrap(),
            TimeAnchor::MinuteStart => NaiveTime::from_hms_opt(hour, minute, 0).unwrap(),
            TimeAnchor::MinuteEnd => NaiveTime::from_hms_nano_opt(hour, minute, 59, 999_999_900).unwrap(),
        };
        let amount = i64::from(self.time_offset);
        let delta = match self.time_unit {
            TimeUnit::Seconds => TimeDelta::seconds(amount),
            TimeUnit::Minutes => TimeDelta::minutes(amount),
            TimeUnit::Hours => TimeDelta::hours(amount),
        };
        let local = date.and_time(clock).checked_add_signed(delta)
            .filter(|time| (1..=9999).contains(&time.year())).ok_or(overflow)?;
        if self.time == TimeAnchor::Now && local == now.naive_local() { return Ok(now); }
        crate::scan_conditions::local_boundary_at(local, end, zone)
    }
}

pub(super) fn period_days(mode: i32, today: NaiveDate) -> Result<(NaiveDate, NaiveDate)> {
    let make = |year, month, day| NaiveDate::from_ymd_opt(year, month, day).ok_or("日期越界");
    Ok(match mode {
        1 => (today, today),
        2 => {
            let first = today - TimeDelta::days(i64::from(today.weekday().num_days_from_monday()));
            (first, (first + TimeDelta::days(6)).min(make(9999, 12, 31)?))
        }
        3 => {
            let first = make(today.year(), today.month(), 1)?;
            let next = first.checked_add_months(Months::new(1)).ok_or("日期越界")?;
            (first, next.pred_opt().ok_or("日期越界")?)
        }
        4 => (make(today.year(), 1, 1)?, make(today.year(), 12, 31)?),
        _ => return Err("相对日期类型无效".into()),
    })
}

pub(super) fn wire_time(instant: DateTime<FixedOffset>) -> String {
    format!("{}.{:07}{}", instant.format("%Y-%m-%dT%H:%M:%S"), instant.nanosecond() / 100, instant.format("%:z"))
}

pub(super) fn parse_clock(input: &str) -> Option<NaiveTime> {
    fn field(text: &str, width: std::ops::RangeInclusive<usize>) -> Option<u32> {
        (width.contains(&text.len()) && text.bytes().all(|b| b.is_ascii_digit()))
            .then(|| text.parse().ok()).flatten()
    }
    let mut fields = input.trim().split(':');
    let hour = field(fields.next()?, 1..=2)?;
    let minute = field(fields.next()?, 2..=2)?;
    let seconds = fields.next().unwrap_or("00");
    let (second, fraction) = seconds.split_once('.').unwrap_or((seconds, ""));
    if fields.next().is_some() { return None; }
    let second = field(second, 2..=2)?;
    let nanos = if fraction.is_empty() { 0 } else {
        field(fraction, 1..=7)? * 10u32.pow((9 - fraction.len()) as u32)
    };
    NaiveTime::from_hms_nano_opt(hour, minute, second, nanos)
}

pub(super) fn fixed_point(local: NaiveDateTime, end: bool, original: &str) -> Result<String> {
    if let Ok(saved) = read_fixed(original) {
        if saved.naive_local() == local { return Ok(original.into()); }
    }
    let fixed = crate::scan_conditions::local_boundary_at(local, end, &Local)?;
    require(fixed.naive_local() == local, "所选时刻在本地时区不存在或超出有效范围，请调整时间。")?;
    Ok(wire_time(fixed))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn custom_range_crosses_leap_month_and_keeps_end_of_minute_tick() {
        let zone = FixedOffset::east_opt(8 * 3600).unwrap();
        let now = Utc.with_ymd_and_hms(2028, 3, 17, 17, 50, 35).unwrap();
        let range = CustomDateRange {
            from: Some(DatePoint { fixed: None, relative: Some(RelativePoint {
                date: DateAnchor::MonthEnd, date_offset: -1, date_unit: DateUnit::Months,
                time: TimeAnchor::DayStart, time_offset: 0, time_unit: TimeUnit::Hours,
            })}),
            through: Some(DatePoint { fixed: None, relative: Some(RelativePoint {
                date: DateAnchor::Today, date_offset: 1, date_unit: DateUnit::Weeks,
                time: TimeAnchor::MinuteEnd, time_offset: -2, time_unit: TimeUnit::Minutes,
            })}),
        };
        let (from, through) = range.resolve(now, &zone).unwrap();
        assert_eq!(wire_time(from.unwrap()), "2028-02-29T00:00:00.0000000+08:00");
        assert_eq!(wire_time(through.unwrap()), "2028-03-25T01:48:59.9999999+08:00");
        let json = serde_json::to_value(&range).unwrap();
        assert_eq!(json["from"]["relative"]["dateUnit"], "Months");
        assert_eq!(serde_json::from_value::<CustomDateRange>(json).unwrap(), range);
        let reversed = CustomDateRange { from: range.through, through: range.from };
        assert_eq!(reversed.resolve(now, &zone).unwrap_err().to_string(), "日期起始不能晚于截止。");
    }

    #[test]
    fn fixed_clock_accepts_wpf_precision_and_keeps_a_saved_offset() {
        assert_eq!(parse_clock("9:30").unwrap().hour(), 9);
        assert_eq!(parse_clock("23:59:59.9999999").unwrap().nanosecond(), 999_999_900);
        for invalid in ["24:00", "12:3", "12:30:60", "12:30:00.00000001", "+9:00", "09:30:00:00"] {
            assert!(parse_clock(invalid).is_none(), "{invalid}");
        }
        let original = "2020-01-02T09:30:00.1234567-03:00";
        let saved = read_fixed(original).unwrap();
        assert_eq!(fixed_point(saved.naive_local(), true, original).unwrap(), original);
    }
}
