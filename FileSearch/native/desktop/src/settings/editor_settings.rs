use super::{archive_open::{self, Identity}, condition_settings::read_bounded, new_guid, package_entry::plain,
    profile_copy::{publish_move, DirectoryBinding}, report_transfer, require, result_export::Temporary,
    result_open_with::{checked_program, program_spelling}, Result};
use serde::{Deserialize, Serialize};
use std::{fs::{self, File, OpenOptions}, io::{self, Write}, os::windows::fs::{MetadataExt, OpenOptionsExt},
    path::{Path, PathBuf}, thread, time::{Duration, Instant}};

const NAME: &str = "external-editor.json";
const BACKUP: &str = "external-editor.json.backup-";
const LIMIT: u64 = 256 * 1024;
const CONFLICT: &str = "外部编辑器设置已在其他位置更改，请重新打开设置后再试。";

pub(super) const PRESETS: &[&[&str]] = &[&["{file}"], &["-n{line}", "{file}"], &["--goto", "{file}:{line}"]];

#[derive(Clone, PartialEq, Eq, Serialize, Deserialize)]
pub(super) struct Configuration {
    pub program: PathBuf,
    pub arguments: Vec<String>,
}

impl Configuration {
    pub(super) fn from_form(program: &str, preset: i32, custom: &str) -> Result<Self> {
        let program = checked_program(Path::new(program))?;
        let arguments: Vec<String> = match preset {
            0..=2 => PRESETS[preset as usize].iter().map(|part| (*part).into()).collect(),
            3 => custom.replace("\r\n", "\n").replace('\r', "\n").split('\n').map(str::to_owned).collect(),
            _ => return Err("请选择打开方式。".into()),
        };
        validate_arguments(&arguments)?;
        Ok(Self { program, arguments })
    }

    fn validate(&self) -> Result<()> {
        require(program_spelling(&self.program) && self.program.as_os_str().to_str()
            .is_some_and(|program| program.encode_utf16().count() <= 32760), "请选择本机的应用程序（.exe）。")?;
        validate_arguments(&self.arguments)
    }

    pub(super) fn preset(&self) -> i32 {
        PRESETS.iter().position(|preset| self.arguments.iter().map(String::as_str).eq(preset.iter().copied()))
            .map_or(3, |index| index as i32)
    }
}

fn validate_arguments(arguments: &[String]) -> Result<()> {
    require((1..=32).contains(&arguments.len()) && arguments.iter().all(|arg|
        arg.encode_utf16().count() <= 4096 && !arg.chars().any(char::is_control)), "请检查编辑器的打开参数。")?;
    require(arguments.iter().flat_map(|arg| arg.match_indices("{file}")).count() == 1, "打开参数需要包含一次文件位置。")
}

#[derive(PartialEq, Eq)]
enum Raw {
    Missing,
    Bytes(Vec<u8>),
    Oversize(Identity),
}

fn read(data: &Path) -> Result<Raw> {
    let path = data.join(NAME);
    let original = match fs::symlink_metadata(&path) {
        Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(Raw::Missing),
        Err(error) => return Err(error.into()),
        Ok(_) => plain(&path)?,
    };
    if original.len() <= LIMIT {
        return Ok(read_bounded(&path, LIMIT)?.map_or(Raw::Missing, Raw::Bytes));
    }
    let file = OpenOptions::new().access_mode(0x80).share_mode(1).custom_flags(0x0020_0000).open(path)?;
    require(file.metadata()?.len() == original.len(), CONFLICT)?;
    Ok(Raw::Oversize(archive_open::observe(&file, false)?))
}

fn parse(bytes: &[u8]) -> Result<Option<Configuration>> {
    let value: Option<Configuration> = serde_json::from_value(report_transfer::parse(bytes)?)?;
    if let Some(config) = &value { config.validate()?; }
    Ok(value)
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Recovery { Invalid, Interrupted }

pub(super) struct Draft {
    raw: Raw,
    pub value: Option<Configuration>,
    pub recovery: Option<Recovery>,
}

fn inspect_locked(data: &Path) -> Result<Draft> {
    let raw = read(data)?;
    let (value, recovery) = match &raw {
        Raw::Bytes(bytes) => match parse(bytes) {
            Ok(value) => (value, None),
            Err(_) => (None, Some(Recovery::Invalid)),
        },
        Raw::Oversize(_) => (None, Some(Recovery::Invalid)),
        Raw::Missing => {
            let mut backup = false;
            for item in fs::read_dir(data)? {
                let name = item?.file_name();
                if name.to_str().and_then(|name| name.strip_prefix(BACKUP))
                    .is_some_and(|part| part.len() == 32 && part.bytes().all(|byte| byte.is_ascii_hexdigit())) {
                    backup = true;
                    break;
                }
            }
            (None, backup.then_some(Recovery::Interrupted))
        }
    };
    Ok(Draft { raw, value, recovery })
}

fn guard(data: &Path) -> Result<(DirectoryBinding, File)> {
    let binding = DirectoryBinding::open(data)?;
    let path = data.join("external-editor.lock");
    let started = Instant::now();
    loop {
        match OpenOptions::new().read(true).write(true).create(true).truncate(false).share_mode(0)
            .custom_flags(0x0020_0000).open(&path) {
            Ok(file) => {
                let info = file.metadata()?;
                require(info.is_file() && info.file_attributes() & 0x0044_1400 == 0, "外部编辑器设置锁身份无效。")?;
                return Ok((binding, file));
            }
            Err(error) if matches!(error.raw_os_error(), Some(32 | 33)) && started.elapsed() < Duration::from_millis(500) =>
                thread::sleep(Duration::from_millis(25)),
            Err(error) => return Err(error.into()),
        }
    }
}

pub(super) fn inspect(data: &Path) -> Result<Draft> {
    let _guard = guard(data)?;
    inspect_locked(data)
}

pub(super) fn load(data: &Path) -> Result<Option<Configuration>> {
    let draft = inspect(data)?;
    match draft.recovery {
        Some(Recovery::Invalid) => Err("外部编辑器设置无法读取，原设置已保留。".into()),
        Some(Recovery::Interrupted) => Err("外部编辑器设置缺失，已保留原设置备份。".into()),
        None => Ok(draft.value),
    }
}

fn commit(data: &Path, original: &Raw, value: Option<&Configuration>) -> Result<()> {
    let target = data.join(NAME);
    let bytes = serde_json::to_vec(&value)?;
    require(bytes.len() as u64 <= LIMIT, "外部编辑器设置过长。")?;
    let mut temporary = Temporary::create_at(data.join(format!("{NAME}.{}.tmp", new_guid()?)))?;
    let written = (|| -> Result<()> {
        temporary.file.write_all(&bytes)?;
        temporary.file.sync_all()?;
        require(read(data)? == *original, CONFLICT)?;
        temporary.publish_replacing(&target, !matches!(original, Raw::Missing))
    })();
    if let Err(error) = written {
        return match temporary.remove() {
            Ok(()) => Err(error),
            Err(_) => Err(format!("{error} 临时文件清理未确认，请检查数据目录。").into()),
        };
    }
    drop(temporary);
    require(read(data)? == Raw::Bytes(bytes), "外部编辑器设置写入后无法确认。")
}

pub(super) fn save(data: &Path, opened: &Draft, value: Option<&Configuration>) -> Result<()> {
    if let Some(config) = value { config.validate()?; }
    let _guard = guard(data)?;
    let current = inspect_locked(data)?;
    require(current.recovery.is_none() && current.value == opened.value && opened.recovery.is_none(), CONFLICT)?;
    commit(data, &current.raw, value)
}

pub(super) fn recover(data: &Path, opened: &Draft) -> Result<Draft> {
    let _guard = guard(data)?;
    let current = inspect_locked(data)?;
    require(current.recovery.is_some() && current.recovery == opened.recovery && current.raw == opened.raw, CONFLICT)?;
    let path = data.join(NAME);
    let backup = if current.recovery == Some(Recovery::Invalid) {
        let backup = data.join(format!("{BACKUP}{}", new_guid()?));
        publish_move(&path, &backup, false)?;
        Some(backup)
    } else { None };
    if let Err(error) = commit(data, &Raw::Missing, None) {
        return match backup {
            Some(ref file) if publish_move(file, &path, false).is_err() =>
                Err(format!("设置未能恢复，原设置保存在：{}。{error}", file.display()).into()),
            _ => Err(format!("设置未能恢复，原设置已保留。{error}").into()),
        };
    }
    inspect_locked(data)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn held_lock_times_out_and_reopens() {
        let temp = std::env::temp_dir().canonicalize().unwrap();
        let temp = temp.to_str().unwrap().strip_prefix(r"\\?\").unwrap();
        let data = Path::new(temp).join(format!("searchtool-editor-lock-{}", new_guid().unwrap()));
        fs::create_dir(&data).unwrap();
        let held = guard(&data).unwrap();
        let worker_data = data.clone();
        let (send, receive) = std::sync::mpsc::channel();
        let worker = thread::spawn(move || send.send(inspect(&worker_data).is_err()).unwrap());
        let rejected = receive.recv_timeout(Duration::from_secs(5));
        drop(held);
        worker.join().unwrap();
        let reopened = inspect(&data);
        fs::remove_file(data.join("external-editor.lock")).unwrap();
        fs::remove_dir(data).unwrap();
        assert!(rejected.unwrap());
        assert!(reopened.unwrap().value.is_none());
    }

    #[test]
    fn keeps_the_wpf_argument_boundaries() {
        for (index, arguments) in PRESETS.iter().enumerate() {
            let config = Configuration { program: r"C:\Tools\editor.exe".into(), arguments: arguments.iter().map(|s| (*s).into()).collect() };
            assert_eq!(config.preset(), index as i32);
            assert_eq!(parse(&serde_json::to_vec(&config).unwrap()).unwrap().unwrap().arguments, config.arguments);
        }
        assert!(parse(br#"{"program":"C:\\Tools\\editor.exe","arguments":["{file}","{file}"]}"#).is_err());
        assert!(parse(br#"{"program":"C:\\Tools\\editor.exe","arguments":["--goto","{line}"]}"#).is_err());
        assert!(parse(b"null").unwrap().is_none());
        assert!(validate_arguments(&["{file}".into(), "".into()]).is_ok());
    }
}
