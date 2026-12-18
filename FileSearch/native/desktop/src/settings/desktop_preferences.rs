use crate::{
    condition_settings::read_bounded, profile_copy::{publish_move, DirectoryBinding},
    report_transfer, require, ReminderSetting, Result,
};
use serde_json::{json, Map, Value};
use std::{fs, io::Write, os::windows::fs::OpenOptionsExt, path::Path, sync::Mutex};

const PREFERENCES: &str = "desktop-preferences.json";
const MAX_PREFERENCES: u64 = 4096;
static WRITE_LOCK: Mutex<()> = Mutex::new(());

fn read_bytes(data: &Path) -> Result<Option<Vec<u8>>> {
    let bytes = read_bounded(&data.join(PREFERENCES), MAX_PREFERENCES)?;
    if bytes.is_none() { require(!interrupted(data)?, "设置恢复尚未完成，原备份已保留。")?; }
    Ok(bytes)
}

pub(super) fn parse(bytes: Option<&[u8]>) -> Result<Map<String, Value>> {
    let bytes = bytes.map(|raw| raw.strip_prefix(b"\xef\xbb\xbf").unwrap_or(raw));
    let value = bytes.map(report_transfer::parse).transpose()?.unwrap_or_else(|| json!({}));
    match value {
        Value::Object(fields) => Ok(fields),
        _ => Err("外观和扫描偏好无效，原文件已保留。".into()),
    }
}

pub(super) fn load(data: &Path) -> Result<Map<String, Value>> {
    let _binding = DirectoryBinding::open(data)?;
    parse(read_bytes(data)?.as_deref())
}

pub(super) fn update(data: &Path, edit: impl FnOnce(&mut Map<String, Value>) -> Result<bool>) -> Result<()> {
    let _write = WRITE_LOCK.lock().map_err(|_| "无法锁定桌面偏好。")?;
    let _binding = DirectoryBinding::open(data)?;
    let original = read_bytes(data)?;
    let mut fields = parse(original.as_deref())?;
    if !edit(&mut fields)? { return Ok(()); }
    let bytes = serde_json::to_vec(&fields)?;
    require(bytes.len() as u64 <= MAX_PREFERENCES, "无法保存桌面偏好，原文件已保留。")?;
    let path = data.join(PREFERENCES);
    let staged = data.join(format!("{PREFERENCES}.{}.tmp", crate::new_guid()?));
    let mut writer = fs::OpenOptions::new().write(true).create_new(true).share_mode(0).open(&staged)?;
    let saved = (|| -> Result<()> {
        writer.write_all(&bytes)?;
        writer.sync_all()?;
        drop(writer);
        require(read_bytes(data)? == original, "桌面偏好已由其他程序更新，请重新确认。")?;
        publish_move(&staged, &path, original.is_some())?;
        require(read_bounded(&path, MAX_PREFERENCES)?.as_deref() == Some(bytes.as_slice()),
            "桌面偏好写入后无法确认。")
    })();
    if saved.is_err() { let _ = fs::remove_file(staged); }
    saved
}

pub(super) fn appearance_mode(fields: &Map<String, Value>) -> i32 {
    match fields.get("appearanceMode").and_then(Value::as_i64) {
        Some(1) => 1,
        Some(2) => 2,
        _ => 0,
    }
}

pub(super) fn remember_appearance_mode(data: &Path, mode: i32) -> Result<()> {
    require((0..=2).contains(&mode), "应用主题无效。")?;
    update(data, |fields| {
        let value = json!(mode);
        if fields.get("appearanceMode") == Some(&value) { return Ok(false); }
        fields.insert("appearanceMode".into(), value);
        Ok(true)
    })
}

#[derive(Clone, Copy, Default)]
pub(super) struct Reminders {
    pub completion: bool,
    pub first_match: bool,
    pub sound: bool,
}

impl Reminders {
    pub(super) fn read(fields: &Map<String, Value>) -> Result<Self> {
        let flag = |key: &str, fallback: bool| -> Result<bool> {
            match fields.get(key) {
                None => Ok(fallback),
                Some(Value::Bool(value)) => Ok(*value),
                _ => Err("提醒设置无效，原文件已保留。".into()),
            }
        };
        Ok(Self {
            completion: flag("completionReminders", true)?,
            first_match: flag("firstMatchReminders", false)?,
            sound: flag("reminderSound", false)?,
        })
    }

    pub(super) fn save(&mut self, data: &Path, setting: ReminderSetting, requested: bool) -> Result<()> {
        let mut committed = *self;
        update(data, |fields| {
            let mut current = Self::read(fields)?;
            let (key, previous) = match setting {
                ReminderSetting::Completion => ("completionReminders", &mut current.completion),
                ReminderSetting::FirstMatch => ("firstMatchReminders", &mut current.first_match),
                ReminderSetting::Sound => ("reminderSound", &mut current.sound),
            };
            let changed = *previous != requested;
            *previous = requested;
            if changed { fields.insert(key.into(), Value::Bool(requested)); }
            committed = current;
            Ok(changed)
        })?;
        *self = committed;
        Ok(())
    }
}

#[derive(Clone, Copy, Debug, PartialEq, serde::Deserialize, serde::Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct WindowLayout {
    pub width: f64,
    pub height: f64,
    pub preview_fraction: f64,
    #[serde(default)]
    pub preview_below: bool,
    #[serde(default = "default_below_fraction")]
    pub below_fraction: f64,
}
fn default_below_fraction() -> f64 { 0.4 }

impl WindowLayout {
    fn valid(&self) -> bool {
        [self.width, self.height].iter().all(|&n| n > 0. && n <= 32768.) &&
            [self.preview_fraction, self.below_fraction].iter().all(|&n| n > 0. && n < 1.)
    }

    pub fn read(fields: &Map<String, Value>) -> Option<Self> {
        serde_json::from_value::<Self>(fields.get("windowLayout")?.clone()).ok().filter(Self::valid)
    }

    pub fn changed(mut self, opening: Self, saved: Option<Self>) -> Option<Self> {
        let width_changed = (self.width - opening.width).abs() >= 2.;
        let height_changed = (self.height - opening.height).abs() >= 2.;
        if !self.valid() || (!width_changed && !height_changed && self.preview_below == opening.preview_below &&
            (self.preview_fraction - opening.preview_fraction).abs() < 0.001 &&
            (self.below_fraction - opening.below_fraction).abs() < 0.001) { return None; }
        // Do not persist a size imposed by the current monitor on an untouched axis.
        let original = saved.unwrap_or(opening);
        if !width_changed { self.width = original.width; }
        if !height_changed { self.height = original.height; }
        Some(self)
    }
}

pub(super) fn rule_layout(fields: &Map<String, Value>) -> (i32, f32) {
    let view = fields.get("ruleWorkspaceView").and_then(Value::as_i64)
        .filter(|view| (0..=2).contains(view)).unwrap_or(0) as i32;
    let structure = fields.get("ruleStructureFraction").and_then(Value::as_f64)
        .filter(|fraction| (0.3..=0.7).contains(fraction)).unwrap_or(1.12 / 2.12) as f32;
    (view, structure)
}

pub(super) fn remember_rule_layout(data: &Path, view: i32, structure: f32) -> Result<()> {
    require((0..=2).contains(&view) && (0.3..=0.7).contains(&structure), "规则集视图设置无效。")?;
    update(data, |fields| {
        if rule_layout(fields) == (view, structure) { return Ok(false); }
        fields.insert("ruleWorkspaceView".into(), json!(view));
        fields.insert("ruleStructureFraction".into(), json!(structure));
        Ok(true)
    })
}


fn validate_recovery_source(bytes:&[u8]) -> Result<()> {
    fn within_depth(v:&Value, depth:usize) -> bool {
        match v {
            Value::Array(a)=>depth<4 && a.iter().all(|item|within_depth(item,depth+1)),
            Value::Object(o)=>depth<4 && o.values().all(|item|within_depth(item,depth+1)),
            _=>true,
        }
    }
    let fields=parse(Some(bytes))?;
    require(fields.values().all(|v|within_depth(v,1)),"设置层级无效。")?;
    Reminders::read(&fields)?;
    crate::scan_execution::preferences(&fields)?;
    crate::match_context::Options::read(&fields)?;
    crate::preview_appearance::Appearance::read(&fields)?;
    for (name,value) in &fields {
        for key in ["documentParseCacheEnabled","documentParseCachePersistent"] {
            if name.eq_ignore_ascii_case(key) {require(name==key && value.is_boolean(),"缓存设置无效。")?;}
        }
        match name.as_str() {
            "appearanceMode"=>require(value.as_u64().is_some_and(|n|n<=2),"主题设置无效。")?,
            "preferredDetailsView"=>require(value.as_u64().is_some_and(|n|n<=3),"预览方式无效。")?,
            "wrapPreviewText"=>require(value.is_boolean(),"预览换行设置无效。")?,
            _=>(),
        }
    }
    Ok(())
}

fn interrupted(data:&Path)->Result<bool> {
    for entry in fs::read_dir(data)? {
        let name=entry?.file_name();
        if name.to_str().and_then(|s|s.strip_prefix("desktop-preferences.json.backup-"))
            .is_some_and(|id|id.len()==32 && id.bytes().all(|b|b.is_ascii_hexdigit())) {return Ok(true);}
    }
    Ok(false)
}

pub(super) fn recoverable(data:&Path)->bool {
    let path=data.join(PREFERENCES);
    match fs::symlink_metadata(&path) {
        Ok(m) if m.is_file() && !m.file_type().is_symlink() => m.len()>MAX_PREFERENCES ||
            read_bounded(&path,MAX_PREFERENCES).ok().flatten().is_some_and(|bytes|validate_recovery_source(&bytes).is_err()),
        Err(e) if e.kind()==std::io::ErrorKind::NotFound=>interrupted(data).unwrap_or(false),
        _=>false,
    }
}

pub(super) fn recover_defaults(data:&Path)->Result<()> {
    use crate::result_export::{Temporary,rename_handle};
    use std::{io::Read,os::windows::fs::MetadataExt};
    let _guard=WRITE_LOCK.lock().map_err(|_|"无法锁定桌面偏好。")?;
    let _binding=DirectoryBinding::open(data)?;
    let path=data.join(PREFERENCES);
    let mut temporary=Temporary::create_at(data.join(format!("{PREFERENCES}.{}.tmp",crate::new_guid()?)))?;
    let bytes=br#"{"completionReminders":false,"firstMatchReminders":false,"reminderSound":false,"documentParseCacheEnabled":true,"documentParseCachePersistent":false,"wrapPreviewText":true}"#;
    temporary.file.write_all(bytes)?;
    temporary.file.sync_all()?;
    // Bind validation, backup and rollback to one exclusive, non-following handle.
    match fs::OpenOptions::new().read(true).access_mode(0x80010000).share_mode(0).custom_flags(0x00200000).open(&path) {
        Ok(mut source)=>{
            let metadata=source.metadata()?;
            require(metadata.is_file() && metadata.file_attributes()&0x00441400==0,"设置文件不是有效普通文件。")?;
            if metadata.len()<=MAX_PREFERENCES {
                let mut original=Vec::new();
                source.read_to_end(&mut original)?;
                require(original.len() as u64==metadata.len(),"设置文件读取不完整。")?;
                require(validate_recovery_source(&original).is_err(),"当前设置可以读取，无需恢复。")?;
            }
            let backup=data.join(format!("{PREFERENCES}.backup-{}",crate::new_guid()?));
            rename_handle(&source,&backup)?;
            if let Err(error)=temporary.publish(&path) {
                if rename_handle(&source,&path).is_err() {
                    return Err(format!("设置未能恢复，原设置保存在：{}（{error}）",backup.display()).into());
                }
                return Err(format!("设置未能恢复，原设置已保留。{error}").into());
            }
        }
        Err(e) if e.kind()==std::io::ErrorKind::NotFound && interrupted(data)?=>temporary.publish(&path)?,
        Err(e)=>return Err(e.into()),
    }
    drop(temporary);
    require(read_bounded(&path,MAX_PREFERENCES)?.as_deref()==Some(bytes.as_slice()),"默认设置写入后无法确认，原备份已保留。")
}
