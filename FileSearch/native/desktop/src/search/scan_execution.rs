//! Scan execution settings shared by the editable form, frozen requests and compatible desktop preferences.
use crate::{desktop_preferences, require, Result};
use serde_json::{json, Map, Value};
use std::path::Path;

const SPEEDS: [(&str, i64, &str); 3] = [
    ("LowResource", 1, "Low"),
    ("Balanced", 4, "Normal"),
    ("HighThroughput", 8, "Elevated"),
];
const STRATEGIES: [&str; 3] = ["MultiPhase", "Immediate", "Deferred"];
const SPEED_NUMBERS: [i64; 3] = [1, 0, 2];
const BAD_SPEED: &str = "扫描速度设置无效，请重新选择。";
const BAD_STRATEGY: &str = "检查安排无效，请重新选择。";

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) struct Settings {
    pub speed: i32,
    pub cpu: Option<i32>,
    pub read: Option<i32>,
    pub strategy: i32,
    pub defer: bool,
}

impl Default for Settings {
    fn default() -> Self {
        Self { speed: 1, cpu: None, read: None, strategy: 0, defer: false }
    }
}

fn read_enum(value: &Value, name: &str, number: i64) -> bool {
    value.as_str().is_some_and(|text| text.eq_ignore_ascii_case(name)) || value.as_i64() == Some(number)
}

fn read_limit(value: Option<&Value>, min: i32, max: i32) -> Result<Option<i32>> {
    match value.filter(|value| !value.is_null()) {
        None => Ok(None),
        Some(value) => {
            let value = value.as_i64().and_then(|number| i32::try_from(number).ok())
                .filter(|number| (min..=max).contains(number))
                .ok_or(BAD_SPEED)?;
            Ok(Some(value))
        }
    }
}

impl Settings {
    pub(super) fn validate(self) -> Result<()> {
        require((0..=2).contains(&self.speed), BAD_SPEED)?;
        require((0..=2).contains(&self.strategy), BAD_STRATEGY)?;
        require(self.cpu.is_none_or(|value| (10..=100).contains(&value))
            && self.read.is_none_or(|value| (1..=1024).contains(&value)), BAD_SPEED)
    }

    pub(super) fn from_request(request: &Value) -> Result<Self> {
        let mut value = Self::default();
        if let Some(execution) = request.get("execution").filter(|entry| !entry.is_null()) {
            let execution = execution.as_object().ok_or(BAD_SPEED)?;
            require(execution.keys().all(|key| matches!(key.as_str(),
                "mode" | "parallelFiles" | "priority" | "cpuLimitPercent" | "readLimitMegabytesPerSecond")), BAD_SPEED)?;
            let speed = match execution.get("mode") {
                Some(mode) => SPEEDS.iter().zip(SPEED_NUMBERS).position(|((name, ..), number)| read_enum(mode, name, number))
                    .ok_or(BAD_SPEED)?,
                None => 1,
            };
            let (_, parallel, priority) = SPEEDS[speed];
            // Missing properties have the same defaults as the .NET settings DTO.
            let preset_workers = execution.get("parallelFiles").map_or(parallel == 4, |count| count.as_i64() == Some(parallel));
            let preset_priority = execution.get("priority").map_or(priority == "Normal", |actual| {
                read_enum(actual, priority, SPEED_NUMBERS[speed])
            });
            require(preset_workers && preset_priority, BAD_SPEED)?;
            value.speed = speed as i32;
            value.cpu = read_limit(execution.get("cpuLimitPercent"), 10, 100)?;
            value.read = read_limit(execution.get("readLimitMegabytesPerSecond"), 1, 1024)?;
        }
        if let Some(strategy) = request.get("processingStrategy") {
            value.strategy = STRATEGIES.iter().enumerate().position(|(index, name)| read_enum(strategy, name, index as i64))
                .ok_or(BAD_STRATEGY)? as i32;
        }
        if let Some(defer) = request.get("deferMatchCounts") {
            value.defer = defer.as_bool().ok_or("按需统计设置无效，请重新选择。")?;
        }
        Ok(value)
    }

    fn execution(self) -> Value {
        let (mode, parallel, priority) = SPEEDS[self.speed as usize];
        let mut value = json!({"mode":mode,"parallelFiles":parallel,"priority":priority});
        if let Some(cpu) = self.cpu { value["cpuLimitPercent"] = json!(cpu); }
        if let Some(read) = self.read { value["readLimitMegabytesPerSecond"] = json!(read); }
        value
    }

    pub(super) fn apply(self, request: &mut Value) {
        if self.speed != 1 || self.cpu.is_some() || self.read.is_some() {
            request["execution"] = self.execution();
        }
        if self.strategy != 0 { request["processingStrategy"] = json!(STRATEGIES[self.strategy as usize]); }
        if self.defer { request["deferMatchCounts"] = Value::Bool(true); }
    }
}

pub(super) fn preferences(object: &Map<String, Value>) -> Result<Settings> {
    if let Some(execution) = object.get("scanExecution") {
        require(execution.is_object(), BAD_SPEED)?;
    }
    let fallback = object.get("scanPerformance").map(|number| {
        SPEED_NUMBERS.iter().position(|speed| number.as_i64() == Some(*speed)).ok_or(BAD_SPEED)
    }).transpose()?;
    let mut request = json!({});
    for (old, new) in [("scanExecution","execution"), ("processingStrategy","processingStrategy"), ("deferMatchCounts","deferMatchCounts")] {
        if let Some(value) = object.get(old) { request[new] = value.clone(); }
    }
    let mut settings = Settings::from_request(&request)?;
    if let Some(speed) = fallback {
        require(!object.contains_key("scanExecution") || settings.speed as usize == speed, BAD_SPEED)?;
        settings.speed = speed as i32;
    }
    Ok(settings)
}

pub(super) fn remember(data: &Path, settings: Settings) -> Result<()> {
    settings.validate()?;
    desktop_preferences::update(data, |fields| {
        if settings == preferences(fields)? { return Ok(false); }
        fields.insert("scanPerformance".into(), json!(SPEED_NUMBERS[settings.speed as usize]));
        fields.insert("scanExecution".into(), settings.execution());
        fields.insert("processingStrategy".into(), json!(STRATEGIES[settings.strategy as usize]));
        fields.insert("deferMatchCounts".into(), json!(settings.defer));
        require(preferences(fields)? == settings, "扫描偏好无法保存，原文件已保留。")?;
        Ok(true)
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn frozen_requests_and_older_preferences_keep_their_execution_settings() {
        let legacy = br#"{"scanPerformance":1,"processingStrategy":"Deferred","deferMatchCounts":true,"completionReminders":false}"#;
        let fields = desktop_preferences::parse(Some(legacy)).unwrap();
        let settings = preferences(&fields).unwrap();
        assert_eq!(fields["completionReminders"], false);
        assert_eq!(settings, Settings { speed: 0, strategy: 2, defer: true, ..Settings::default() });

        let settings = Settings { cpu: Some(37), read: Some(7), ..settings };
        let mut request = json!({"roots":["C:/QA"]});
        settings.apply(&mut request);
        assert_eq!(request["execution"], json!({"mode":"LowResource","parallelFiles":1,"priority":"Low",
            "cpuLimitPercent":37,"readLimitMegabytesPerSecond":7}));
        assert_eq!(Settings::from_request(&request).unwrap(), settings);
        request["execution"]["parallelFiles"] = json!(8);
        assert!(Settings::from_request(&request).is_err());
        assert_eq!(Settings::from_request(&json!({"execution":{}})).unwrap(), Settings::default());

        let mut defaults = json!({});
        Settings::default().apply(&mut defaults);
        assert_eq!(defaults, json!({}));
    }
}

