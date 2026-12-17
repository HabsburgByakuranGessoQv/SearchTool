
//! Per-user Explorer verbs. A save touches only the selected verb group.
//! The three directory verbs share one registry transaction.
use super::{package_entry::plain, profile_copy::DirectoryBinding, require, Result, SettingsWindow};
use std::{os::windows::io::{FromRawHandle, OwnedHandle}, path::{Path, PathBuf}, ptr::null_mut};
use windows::{core::{HSTRING, PCWSTR}, Win32::{
    Foundation::{ERROR_FILE_NOT_FOUND, HANDLE},
    Storage::FileSystem::{CreateTransaction, CommitTransaction},
    System::Registry::*,
    UI::Shell::{SHChangeNotify, SHCNE_ASSOCCHANGED, SHCNF_IDLIST},
}};

const FOLDERS: [&str; 3] = [r"Directory\shell\FileSearch.Scan",
    r"Directory\Background\shell\FileSearch.Scan", r"Drive\shell\FileSearch.Scan"];
const FILES: [&str; 1] = [r"*\shell\FileSearch.Scan"];
const WORKSPACES: [&str; 1] = [r"SystemFileAssociations\.fsw\shell\FileSearch.OpenWorkspace"];
const NAMES: [&str; 5] = ["FileSearch.Owner", "", "Icon", "MultiSelectModel", "NoWorkingDirectory"];
const CONFLICT: &str = "右键菜单已由其他位置设置，已保留原设置。";

struct Verb {
    path: String,
    values: [String; 5],
    command: String,
}

fn literal(path: &Path) -> Result<&str> {
    let s = path.to_str().ok_or("位置编码无效。")?;
    let s = s.strip_prefix(r"\\?\").unwrap_or(s);
    let b = s.as_bytes();
    require(b.len() >= 3 && b[0].is_ascii_alphabetic() && &b[1..3] == b":\\"
        && !s[2..].contains([':', '"', '%']) && !s.chars().any(char::is_control)
        && !s.ends_with('\\'), "请使用不含百分号的本机完整位置。")?;
    Ok(s)
}

fn verbs(entry: &Path, data: &Path, group: i32) -> Result<Vec<Verb>> {
    let exe = literal(entry)?;
    let data = literal(data)?;
    require(entry.file_name().is_some_and(|s| s.eq_ignore_ascii_case("SearchTool.exe")), "便携入口无效。")?;
    let keys: &[&str] = match group { 0 => &FOLDERS, 1 => &FILES, 2 => &WORKSPACES, _ => return Err("入口类型无效。".into()) };
    keys.iter().map(|path| {
        let tail = match group {
            1 => r#"--scan-file "%1""#,
            2 => r#"--open-workspace "%1""#,
            _ if *path == FOLDERS[1] => r#"--scan-folder "%V\.""#,
            _ => r#"--scan-folder "%1\.""#,
        };
        let command = format!(r#""{exe}" --data "{data}" {tail}"#);
        require(command.encode_utf16().count() <= 32766, "软件或数据位置过长，无法设置右键入口。")?;
        Ok(Verb {
            path: format!(r"Software\Classes\{path}"),
            values: [format!(r#"FileSearch.Desktop.Explorer.v1 "{exe}" "{data}""#),
                if group == 2 { "用 SearchTool 打开会话" } else { "用 SearchTool 查找" }.into(),
                format!(r#""{exe}",0"#), if group == 1 { "Document" } else { "Single" }.into(), String::new()],
            command,
        })
    }).collect()
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum State { Disabled, Enabled, Partial }

fn compare(actual: &[Option<String>], expected: &[String], owner: bool) -> Result<State> {
    require(actual.len() == expected.len(), CONFLICT)?;
    let mut state = State::Enabled;
    for (i, (value, desired)) in actual.iter().zip(expected).enumerate() {
        match value {
            Some(v) if v == desired => continue,
            None if !owner || i != 0 => state = State::Partial,
            Some(v) if owner && i == 1 && matches!((v.as_str(), desired.as_str()),
                ("用文件检索查找", "用 SearchTool 查找") | ("用文件检索打开会话", "用 SearchTool 打开会话")) =>
                state = State::Partial,
            _ => return Err(CONFLICT.into()),
        }
    }
    Ok(state)
}

struct Key(HKEY);
impl Drop for Key {
    fn drop(&mut self) { unsafe { let _ = RegCloseKey(self.0); } }
}

impl Key {
    fn open(path: &str, transaction: Option<HANDLE>) -> Result<Option<Self>> {
        let mut key = HKEY::default();
        let name = HSTRING::from(path);
        let status = unsafe { match transaction {
            Some(tx) => RegOpenKeyTransactedW(HKEY_CURRENT_USER, &name, None, KEY_READ, &mut key, tx, None),
            None => RegOpenKeyExW(HKEY_CURRENT_USER, &name, None, KEY_READ, &mut key),
        }};
        if status == ERROR_FILE_NOT_FOUND { return Ok(None); }
        status.ok()?;
        Ok(Some(Self(key)))
    }

    fn read(&self, name: &str) -> Result<Option<String>> {
        let mut kind = REG_VALUE_TYPE::default();
        let mut buffer = vec![0u16; 32768];
        let mut bytes = 65536;
        let status = unsafe { RegQueryValueExW(self.0, &HSTRING::from(name), None, Some(&mut kind),
            Some(buffer.as_mut_ptr().cast()), Some(&mut bytes)) };
        if status == ERROR_FILE_NOT_FOUND { return Ok(None); }
        status.ok()?;
        require(kind == REG_SZ && bytes >= 2 && bytes % 2 == 0, CONFLICT)?;
        let len = (bytes / 2) as usize - 1;
        require(buffer[len] == 0, CONFLICT)?;
        Ok(Some(String::from_utf16(&buffer[..len])?))
    }

    fn check(&self, names: &[&str], values: &[String], children: u32) -> Result<State> {
        let actual = names.iter().map(|name| self.read(name)).collect::<Result<Vec<_>>>()?;
        let (mut keys, mut count) = (0, 0);
        unsafe { RegQueryInfoKeyW(self.0, None, None, None, Some(&mut keys), None, None,
            Some(&mut count), None, None, None, None) }.ok()?;
        require(keys == children && count as usize == actual.iter().flatten().count(), CONFLICT)?;
        compare(&actual, values, names.len() > 1)
    }

    fn write(path: &str, tx: HANDLE, names: &[&str], values: &[String]) -> Result<()> {
        let mut key = HKEY::default();
        unsafe { RegCreateKeyTransactedW(HKEY_CURRENT_USER, &HSTRING::from(path), None, PCWSTR::null(),
            REG_OPTION_NON_VOLATILE, KEY_SET_VALUE, None, &mut key, None, tx, None) }.ok()?;
        let key = Self(key);
        for (name, value) in names.iter().zip(values) {
            let bytes: Vec<_> = value.encode_utf16().chain([0]).flat_map(u16::to_le_bytes).collect();
            unsafe { RegSetValueExW(key.0, &HSTRING::from(*name), None, REG_SZ, Some(&bytes)) }.ok()?;
        }
        Ok(())
    }
}

fn inspect(verb: &Verb, tx: Option<HANDLE>) -> Result<State> {
    let Some(key) = Key::open(&verb.path, tx)? else { return Ok(State::Disabled); };
    let child = Key::open(&format!(r"{}\command", verb.path), tx)?;
    let parent = key.check(&NAMES, &verb.values, u32::from(child.is_some()))?;
    let Some(child) = child else { return Ok(State::Partial); };
    let command = child.check(&[""], std::slice::from_ref(&verb.command), 0)?;
    Ok(if command == State::Enabled && parent == State::Enabled { State::Enabled } else { State::Partial })
}

fn state(items: &[Verb], tx: Option<HANDLE>) -> Result<State> {
    let states = items.iter().map(|v| inspect(v, tx)).collect::<Result<Vec<_>>>()?;
    Ok(if states.iter().all(|v| *v == states[0]) { states[0] } else { State::Partial })
}

fn save(entry: &Path, data: &Path, group: i32, enable: bool) -> Result<()> {
    let _parent = DirectoryBinding::open(entry.parent().ok_or("软件位置无效。")?)?;
    let _data = DirectoryBinding::open(data)?;
    require(!enable || plain(entry)?.is_file(), "软件程序已不在原位置，无法设置右键入口。")?;
    let items = verbs(entry, data, group)?;
    let expected = if enable { State::Enabled } else { State::Disabled };
    let tx = unsafe { CreateTransaction(null_mut(), null_mut(), 0, 0, 0, 5000, PCWSTR::null())? };
    // Closing the only handle without a commit rolls back all changes.
    let _transaction = unsafe { OwnedHandle::from_raw_handle(tx.0) };
    if state(&items, Some(tx))? == expected { return Ok(()); }
    for v in &items {
        if inspect(v, Some(tx))? == expected { continue; }
        let command = format!(r"{}\command", v.path);
        if enable {
            Key::write(&v.path, tx, &NAMES, &v.values)?;
            Key::write(&command, tx, &[""], std::slice::from_ref(&v.command))?;
        } else {
            for path in [&command, &v.path] {
                let result = unsafe { RegDeleteKeyTransactedW(HKEY_CURRENT_USER, &HSTRING::from(path.as_str()), 0, None, tx, None) };
                if result != ERROR_FILE_NOT_FOUND { result.ok()?; }
            }
        }
    }
    require(state(&items, Some(tx))? == expected, "右键入口未能保存。")?;
    unsafe { CommitTransaction(tx)?; }
    if group == 2 { unsafe { SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, None, None); } }
    require(state(&items, None)? == expected, "右键菜单状态已改变，请重新检查。")
}

fn refresh(window: &SettingsWindow, entry: Option<&Path>, data: &Path) {
    use slint::{ModelRc, VecModel};
    let mut message = String::new();
    let mut states = Vec::new();
    for group in 0..3 {
        let Some(entry) = entry else { states.push(-1); continue; };
        states.push(match verbs(entry, data, group).and_then(|items| state(&items, None)) {
            Ok(State::Disabled) => 0,
            Ok(State::Enabled) => 1,
            Ok(State::Partial) => {
                if message.is_empty() { message = "右键菜单只有部分设置完成，可取消后重新勾选。".into(); }
                2
            }
            Err(e) => { message = e.to_string(); -1 }
        });
    }
    window.set_explorer_states(ModelRc::new(VecModel::from(states)));
    window.set_explorer_message(message.into());
}

pub(super) fn wire(settings: &SettingsWindow, data: &Path, entry: Option<PathBuf>) {
    use slint::ComponentHandle;
    let data = data.to_owned();
    let window = settings.as_weak();
    settings.on_explorer_setting(move |group, enabled| {
        let Some(window) = window.upgrade() else { return; };
        let mut failure = None;
        if let Some(exe) = entry.as_deref().filter(|_| (0..3).contains(&group)) {
            if let Err(e) = save(exe, &data, group, enabled) { failure = Some(e.to_string()); }
        }
        refresh(&window, entry.as_deref(), &data);
        if let Some(message) = failure { window.set_explorer_message(format!("右键菜单未能保存：{message}").into()); }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn explorer_templates_preserve_placeholders_and_owner() -> Result<()> {
        let build = |group| verbs(Path::new(r"D:\便携 版\SearchTool.exe"), Path::new(r"D:\数据"), group);
        let folders = build(0)?;
        assert_eq!(folders.len(), 3);
        assert!(folders[0].command.ends_with(r#"--scan-folder "%1\.""#));
        assert!(folders[1].command.ends_with(r#"--scan-folder "%V\.""#));
        assert_eq!(folders[0].command, folders[2].command);
        assert_eq!(build(1)?[0].values[3], "Document");
        assert!(build(1)?[0].command.ends_with(r#"--scan-file "%1""#));
        assert!(build(2)?[0].command.ends_with(r#"--open-workspace "%1""#));
        assert_eq!(folders[0].values[0], build(2)?[0].values[0]);
        assert!(verbs(Path::new(r"D:\%1\SearchTool.exe"), Path::new(r"D:\data"), 1).is_err());
        assert!(build(3).is_err());
        Ok(())
    }

    #[test]
    fn reject_foreign_changes_allow_missing_owned_values_and_old_label() -> Result<()> {
        let desired = ["owner".to_string(), "用 SearchTool 查找".into()];
        let mut current = desired.clone().map(Some);
        assert_eq!(compare(&current, &desired, true)?, State::Enabled);
        current[1] = Some("用文件检索查找".into());
        assert_eq!(compare(&current, &desired, true)?, State::Partial);
        current[1] = None;
        assert_eq!(compare(&current, &desired, true)?, State::Partial);
        current[0] = None;
        assert!(compare(&current, &desired, true).is_err());
        assert!(compare(&[Some("other".into())], &["command".into()], false).is_err());
        Ok(())
    }
}
