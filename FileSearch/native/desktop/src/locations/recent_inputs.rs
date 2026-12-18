use super::{condition_settings::read_bounded, package_entry::plain, profile_copy::{publish_move, DirectoryBinding}, require, Result};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::{
    fs::{self, File, OpenOptions},
    io::Write,
    os::windows::fs::{MetadataExt, OpenOptionsExt},
    path::Path,
    thread::sleep,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

const NAME: &str = "recent-inputs.json";
const LIMIT: u64 = 2 * 1024 * 1024;
const ITEMS: usize = 10;

#[derive(Clone, Default, PartialEq, Eq, Deserialize, Serialize)]
#[serde(default, deny_unknown_fields)]
struct RecentInputs {
    names: Vec<String>,
    words: Vec<String>,
    locations: Vec<String>,
}

#[derive(Clone, Copy)]
pub(super) enum Kind { Name, Location, Word }

impl Kind {
    fn list(self, inputs: &mut RecentInputs) -> &mut Vec<String> {
        match self {
            Self::Name => &mut inputs.names,
            Self::Location => &mut inputs.locations,
            Self::Word => &mut inputs.words,
        }
    }

    pub(super) fn label(self) -> &'static str {
        match self {
            Self::Name => "最近输入的名称",
            Self::Location => "最近位置",
            Self::Word => "最近输入的词语",
        }
    }
}

fn load(data: &Path) -> Result<RecentInputs> {
    let Some(bytes) = read_bounded(&data.join(NAME), LIMIT)? else {
        for entry in fs::read_dir(data)? {
            let name = entry?.file_name();
            let pending = name.to_str().and_then(|s| s.strip_prefix("recent-inputs.json.")).and_then(|s| s.strip_suffix(".tmp"));
            require(!pending.is_some_and(|id| id.len() == 32 && id.bytes().all(|b| b.is_ascii_hexdigit())),
                "最近输入记录未完成保存，原临时记录已保留")?;
        }
        return Ok(RecentInputs::default());
    };
    let inputs: RecentInputs = serde_json::from_slice(&bytes)?;
    for (values, limit) in [(&inputs.names, 1024), (&inputs.words, 4096), (&inputs.locations, 32767)] {
        require(values.len() <= ITEMS && values.iter().enumerate().all(|(index, value)| {
            !value.trim().is_empty() && value.encode_utf16().count() <= limit && !value.contains('\0')
                && !values[..index].contains(value)
        }), "最近输入无法读取，原记录已保留")?;
    }
    Ok(inputs)
}

fn acquire(data: &Path) -> Result<File> {
    let path = data.join("recent-inputs.lock");
    let deadline = Instant::now() + Duration::from_millis(500);
    loop {
        match OpenOptions::new().read(true).write(true).create(true).share_mode(0).custom_flags(0x00200000).open(&path) {
            Ok(file) => {
                let meta = file.metadata()?;
                require(meta.is_file() && meta.file_attributes() & 0x00441400 == 0, "最近输入锁文件不是普通文件")?;
                return Ok(file);
            }
            Err(error) if matches!(error.raw_os_error(), Some(32 | 33)) && Instant::now() < deadline => {
                sleep(Duration::from_millis(25));
            }
            Err(error) => return Err(error.into()),
        }
    }
}

fn update(data: &Path, change: impl FnOnce(&mut RecentInputs)) -> Result<()> {
    let _binding = DirectoryBinding::open(data)?;
    let _lock = acquire(data)?;
    let mut inputs = load(data)?;
    let previous = inputs.clone();
    change(&mut inputs);
    if inputs == previous { return Ok(()); }
    let bytes = serde_json::to_vec(&inputs)?;
    require(bytes.len() as u64 <= LIMIT, "最近输入过多，原记录已保留")?;
    let stamp = SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
    let target = data.join(NAME);
    let temp = data.join(format!("{NAME}.{stamp:032x}.tmp"));
    let mut file = OpenOptions::new().write(true).create_new(true).share_mode(0).open(&temp)?;
    let result = (|| -> Result<()> {
        file.write_all(&bytes)?;
        file.sync_all()?;
        drop(file);
        if target.symlink_metadata().is_ok() { plain(&target)?; }
        publish_move(&temp, &target, true)?;
        Ok(())
    })();
    if result.is_err() { let _ = fs::remove_file(&temp); }
    result
}

pub(super) fn load_list(data: &Path, kind: Kind) -> Result<Vec<String>> {
    let _binding = DirectoryBinding::open(data)?;
    let mut inputs = load(data)?;
    Ok(std::mem::take(kind.list(&mut inputs)))
}

fn merge(old: &mut Vec<String>, added: &[&str], limit: usize) {
    if added.is_empty() { return; }
    let mut merged = Vec::with_capacity(ITEMS);
    for value in added.iter().copied().chain(old.iter().map(String::as_str)) {
        if !value.trim().is_empty() && !value.contains('\0') && value.encode_utf16().count() <= limit &&
            !merged.iter().any(|entry| entry == value) {
            merged.push(value.to_owned());
        }
        if merged.len() == ITEMS { break; }
    }
    *old = merged;
}

pub(super) fn remember(data: &Path, request: &Value) -> Result<()> {
    fn strings(values: Option<&Vec<Value>>) -> Vec<&str> {
        values.into_iter().flatten().filter_map(Value::as_str).collect()
    }
    let name = request["nameContains"].as_str().filter(|_| request["nameCondition"].is_null());
    let content = &request["content"];
    let words = content["words"].as_array().filter(|_| content["type"] == "Words");
    let roots = request["roots"].as_array().filter(|_| request["resultScope"].is_null());
    if name.is_none() && words.is_none() && roots.is_none() { return Ok(()); }
    update(data, |inputs| {
        if let Some(name) = name { merge(&mut inputs.names, &[name], 1024); }
        merge(&mut inputs.words, &strings(words), 4096);
        merge(&mut inputs.locations, &strings(roots), 32767);
    })
}

pub(super) fn clear(data: &Path, kind: Kind) -> Result<()> {
    update(data, |inputs| kind.list(inputs).clear())
}

pub(super) fn label(value: &str) -> String {
    if value.encode_utf16().count() <= 80 { return value.to_owned(); }
    let mut units = 0;
    let prefix = value.chars().take_while(|ch| {
        units += ch.len_utf16();
        units <= 77
    }).collect::<String>();
    format!("{prefix}…")
}
