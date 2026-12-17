use super::{package_entry::plain, profile_copy::DirectoryBinding, require, Result};
use std::{path::{Path, PathBuf}, rc::Rc};
use windows::{core::{w, PCWSTR}, Win32::{
    Foundation::{ERROR_FILE_NOT_FOUND, ERROR_MORE_DATA},
    System::Registry::{RegCloseKey, RegCreateKeyExW, RegDeleteValueW, RegOpenKeyExW,
        RegQueryValueExW, RegSetValueExW, HKEY, HKEY_CURRENT_USER, KEY_QUERY_VALUE,
        KEY_SET_VALUE, REG_OPTION_NON_VOLATILE, REG_SAM_FLAGS, REG_SZ, REG_VALUE_TYPE},
}};

const RUN_KEY: PCWSTR = w!("Software\\Microsoft\\Windows\\CurrentVersion\\Run");
const VALUE: PCWSTR = w!("FileSearch.Desktop");
const MAX_COMMAND_UNITS: usize = 260;
pub(super) const CONFLICT: &str = "开机启动已由其他位置设置，已保留原设置。";

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum State { Disabled, Enabled, Conflict }

#[derive(Clone)]
pub(super) struct Registration(Rc<Command>);

struct Command {
    entry: PathBuf,
    bytes: Vec<u8>,
}

impl Registration {
    pub(super) fn new(entry: PathBuf) -> Result<Self> {
        let bytes = command_bytes(&entry)?;
        Ok(Self(Rc::new(Command { entry, bytes })))
    }

    pub(super) fn read(&self) -> Result<State> {
        match RunKey::open(KEY_QUERY_VALUE)? {
            Some(key) => key.state(&self.0.bytes),
            None => Ok(State::Disabled),
        }
    }

    pub(super) fn set_enabled(&self, enabled: bool) -> Result<()> {
        let _parent = if enabled {
            let parent = DirectoryBinding::open(self.0.entry.parent().ok_or("软件位置无效")?)?;
            require(plain(&self.0.entry)?.is_file(), "便携启动入口不可用。")?;
            Some(parent)
        } else { None };
        let key = match RunKey::open(KEY_QUERY_VALUE | KEY_SET_VALUE)? {
            Some(key) => key,
            None if enabled => RunKey::create()?,
            None => return Ok(()),
        };
        match (key.state(&self.0.bytes)?, enabled) {
            (State::Conflict, _) => return Err(CONFLICT.into()),
            (State::Disabled, true) => unsafe { RegSetValueExW(key.0, VALUE, None, REG_SZ, Some(&self.0.bytes)) }.ok()?,
            (State::Enabled, false) => {
                let status = unsafe { RegDeleteValueW(key.0, VALUE) };
                if status != ERROR_FILE_NOT_FOUND { status.ok()?; }
            }
            _ => {},
        }
        let expected = if enabled { State::Enabled } else { State::Disabled };
        require(key.state(&self.0.bytes)? == expected, "开机启动设置未能保存，请重试。")
    }
}

fn command_bytes(path: &Path) -> Result<Vec<u8>> {
    let path = path.to_str().ok_or("软件位置编码无效。")?;
    let path = path.strip_prefix(r"\\?\").unwrap_or(path);
    let name = Path::new(path).file_name().and_then(|name| name.to_str());
    let raw = path.as_bytes();
    require(raw.len() >= 3 && raw[0].is_ascii_alphabetic() && raw[1..3] == *b":\\"
        && !path[2..].contains([':', '"', '\0'])
        && name.is_some_and(|name| name.eq_ignore_ascii_case("SearchTool.exe")),
        "请选择本机的完整软件位置。")?;
    let command = format!("\"{path}\" --background");
    require(command.encode_utf16().count() <= MAX_COMMAND_UNITS, "软件位置过长，无法设置开机启动。")?;
    Ok(command.encode_utf16().chain([0]).flat_map(u16::to_le_bytes).collect())
}

struct RunKey(HKEY);

impl RunKey {
    fn open(access: REG_SAM_FLAGS) -> Result<Option<Self>> {
        let mut key = HKEY::default();
        let status = unsafe { RegOpenKeyExW(HKEY_CURRENT_USER, RUN_KEY, None, access, &mut key) };
        if status == ERROR_FILE_NOT_FOUND { return Ok(None); }
        status.ok()?;
        Ok(Some(Self(key)))
    }

    fn create() -> Result<Self> {
        let mut key = HKEY::default();
        unsafe { RegCreateKeyExW(HKEY_CURRENT_USER, RUN_KEY, None, PCWSTR::null(), REG_OPTION_NON_VOLATILE,
            KEY_QUERY_VALUE | KEY_SET_VALUE, None, &mut key, None) }.ok()?;
        Ok(Self(key))
    }

    fn state(&self, command: &[u8]) -> Result<State> {
        let mut kind = REG_VALUE_TYPE::default();
        let mut bytes = [0; (MAX_COMMAND_UNITS + 1) * 2];
        let mut size = bytes.len() as u32;
        let status = unsafe { RegQueryValueExW(self.0, VALUE, None, Some(&mut kind),
            Some(bytes.as_mut_ptr()), Some(&mut size)) };
        if status == ERROR_FILE_NOT_FOUND { return Ok(State::Disabled); }
        if status == ERROR_MORE_DATA { return Ok(State::Conflict); }
        status.ok()?;
        Ok(if kind == REG_SZ && bytes.get(..size as usize) == Some(command) { State::Enabled } else { State::Conflict })
    }
}

impl Drop for RunKey {
    fn drop(&mut self) { unsafe { let _ = RegCloseKey(self.0); } }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn startup_command_quotes_the_portable_entry_and_respects_windows_limit() {
        let path = r"C:\便携 工具\SearchTool.exe";
        let expected = format!("\"{path}\" --background\0");
        assert_eq!(command_bytes(Path::new(path)).unwrap(),
            expected.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<_>>());
        assert!(command_bytes(Path::new(r"\\server\share\SearchTool.exe")).is_err());
        assert!(command_bytes(Path::new(r"C:\portable\nested:stream\SearchTool.exe")).is_err());
        let fixed = r"C:\\SearchTool.exe".len() + "\"\" --background".len();
        let exact = format!(r"C:\{}\SearchTool.exe", "x".repeat(MAX_COMMAND_UNITS - fixed));
        assert_eq!(command_bytes(Path::new(&exact)).unwrap().len(), (MAX_COMMAND_UNITS + 1) * 2);
        assert!(command_bytes(Path::new(&exact.replacen("x", "xx", 1))).is_err());
    }
}
