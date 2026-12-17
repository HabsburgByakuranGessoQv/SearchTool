use super::{local_address, same_path, UNSAFE_ATTRIBUTES};
use crate::profile_copy::with_scan_directory;
use std::fs::{self, OpenOptions};
use std::io::Read;
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};

pub(super) const INVALID: &str = "快捷方式无法使用，请选择实际的本机文件夹。";
const LIMIT: usize = 1024 * 1024;
const CLASS_ID: [u8; 16] = [1, 20, 2, 0, 0, 0, 0, 0, 192, 0, 0, 0, 0, 0, 0, 70];

#[link(name = "kernel32")]
extern "system" {
    fn MultiByteToWideChar(page: u32, flags: u32, input: *const u8, input_size: i32, wide: *mut u16, size: i32) -> i32;
}

#[derive(PartialEq, Eq)]
pub(super) struct Link {
    pub source: PathBuf,
    pub target: PathBuf,
    pub consent: bool,
    bytes: Vec<u8>,
}

#[derive(PartialEq, Eq)]
pub(super) struct Resolution {
    pub folders: Vec<PathBuf>,
    pub skipped: Vec<PathBuf>,
    pub links: Vec<Link>,
}

pub(crate) fn is_link(path: &Path) -> bool {
    path.extension().and_then(|ext| ext.to_str()).is_some_and(|ext| ext.eq_ignore_ascii_case("lnk"))
}

pub(super) fn resolve(paths: &[PathBuf]) -> Result<Resolution, &'static str> {
    let mut result = Resolution { folders: vec![], skipped: vec![], links: vec![] };
    // Keep candidate receipts bounded while also retaining exact bytes across consent.
    let mut retained_bytes = 0;
    for source in paths {
        let mut path = source.clone();
        let mut visited = Vec::new();
        loop {
            if let Ok(folder) = with_scan_directory(&path, Path::to_path_buf) {
                if !super::contains(&result.folders, &folder) {
                    result.folders.push(folder);
                }
                break;
            }
            if !is_link(&path) {
                if !visited.is_empty() && ordinary_file(&path) {
                    result.skipped.push(source.clone());
                    break;
                }
                return Err("所选项目已变化或无法访问，请重新选择。");
            }
            if visited.len() >= 8 || super::contains(&visited, &path) {
                return Err(INVALID);
            }
            visited.push(path.clone());
            let link = read(&path)?;
            retained_bytes += link.bytes.len();
            if retained_bytes > 16 * LIMIT {
                return Err(INVALID);
            }
            path = link.target.clone();
            result.links.push(link);
        }
    }
    Ok(result)
}

fn ordinary_file(path: &Path) -> bool {
    let (Some(parent), Some(name)) = (path.parent(), path.file_name()) else { return false };
    with_scan_directory(parent, |folder| {
        fs::symlink_metadata(folder.join(name)).is_ok_and(|status| {
            status.is_file() && status.file_attributes() & UNSAFE_ATTRIBUTES == 0
        })
    }).unwrap_or(false)
}

fn read(path: &Path) -> Result<Link, &'static str> {
    let parent = path.parent().ok_or(INVALID)?;
    let name = path.file_name().ok_or(INVALID)?;
    let bytes = with_scan_directory(parent, |folder| read_bytes(&folder.join(name))).map_err(|_| INVALID)??;
    let (target, consent) = parse(&bytes, path, same_path).ok_or(INVALID)?;
    Ok(Link { source: path.to_owned(), target, consent, bytes })
}

pub(crate) fn content(path: &Path) -> crate::Result<Vec<u8>> {
    let parent = path.parent().ok_or(INVALID)?;
    let name = path.file_name().ok_or(INVALID)?;
    Ok(with_scan_directory(parent, |folder| read_bytes(&folder.join(name)))??)
}

pub(crate) fn open_location(bytes: &[u8], source: &Path, same_object: impl Fn(&Path, &Path) -> bool)
    -> crate::Result<(PathBuf, bool)> {
    if u32_at(bytes, 20).is_some_and(|flags| flags & (16 | 32) != 0) {
        return Err("快捷方式包含启动设置，请选择其他打开方式。".into());
    }
    Ok(parse(bytes, source, same_object).ok_or("无法使用此快捷方式，请选择本机文件或文件夹。")?)
}

fn read_bytes(path: &Path) -> Result<Vec<u8>, &'static str> {
    fn usable(status: &fs::Metadata) -> bool {
        status.is_file() && status.file_attributes() & UNSAFE_ATTRIBUTES == 0
            && (76..=LIMIT as u64).contains(&status.len())
    }
    let name = path.file_name().and_then(|name| name.to_str()).ok_or(INVALID)?;
    if name.contains([':', '\0', '\r', '\n']) || name.ends_with(['.', ' ']) {
        return Err(INVALID);
    }
    if !fs::symlink_metadata(path).is_ok_and(|status| usable(&status)) {
        return Err(INVALID);
    }
    // Read only ordinary data, with the final entry opened as a reparse point
    // for validation and with other write/delete opens excluded during this read.
    let mut file = OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000)
        .open(path).map_err(|_| INVALID)?;
    let status = file.metadata().map_err(|_| INVALID)?;
    if !usable(&status) { return Err(INVALID); }
    let mut bytes = Vec::with_capacity(status.len() as usize);
    file.by_ref().take((LIMIT + 1) as u64).read_to_end(&mut bytes).map_err(|_| INVALID)?;
    if bytes.len() != status.len() as usize { return Err(INVALID); }
    Ok(bytes)
}

fn u16_at(bytes: &[u8], at: usize) -> Option<usize> {
    Some(u16::from_le_bytes(bytes.get(at..at.checked_add(2)?)?.try_into().ok()?) as usize)
}

fn u32_at(bytes: &[u8], at: usize) -> Option<usize> {
    Some(u32::from_le_bytes(bytes.get(at..at.checked_add(4)?)?.try_into().ok()?) as usize)
}

fn decode(bytes: &[u8], wide: bool) -> Option<String> {
    if bytes.is_empty() { return Some(String::new()); }
    let units = if wide {
        if bytes.len() % 2 != 0 { return None; }
        bytes.chunks_exact(2).map(|unit| u16::from_le_bytes([unit[0], unit[1]])).collect::<Vec<_>>()
    } else {
        let mut units = vec![0u16; bytes.len()];
        let size = unsafe {
            MultiByteToWideChar(0, 8, bytes.as_ptr(), bytes.len() as i32, units.as_mut_ptr(), units.len() as i32)
        };
        if size <= 0 { return None; }
        units.truncate(size as usize);
        units
    };
    if units.contains(&0) { return None; }
    String::from_utf16(&units).ok()
}

fn terminated(bytes: &[u8], offset: usize, wide: bool) -> Option<(&[u8], usize)> {
    let bytes = bytes.get(offset..)?;
    let step = if wide { 2 } else { 1 };
    let count = bytes.chunks_exact(step).position(|unit| unit.iter().all(|&byte| byte == 0))?;
    Some((&bytes[..count * step], offset + (count + 1) * step))
}

fn absolute_info(info: &[u8]) -> Option<String> {
    let header = u32_at(info, 4)?;
    if (header != 28 && header < 36) || header > info.len()
        || u32_at(info, 8)? != 1 || u32_at(info, 20)? != 0
    {
        return None;
    }
    let volume = u32_at(info, 12)?;
    if volume < header { return None; }
    let volume_size = u32_at(info, volume)?;
    let volume_end = volume.checked_add(volume_size)?;
    let volume_data = info.get(volume..volume_end)?;
    if volume_size <= 16 || u32_at(volume_data, 4)? > 6 { return None; }
    let label = u32_at(volume_data, 12)?;
    if label == 20 {
        let actual = u32_at(volume_data, 16)?;
        if actual < 20 { return None; }
        terminated(volume_data, actual, true)?;
    } else {
        if label < 16 { return None; }
        terminated(volume_data, label, false)?;
    }
    // Empty suffixes may share a terminator, never path or volume data.
    let mut occupied = vec![(volume..volume_end, volume_end)];
    let mut field = |at, wide| {
        let offset = u32_at(info, at)?;
        let (bytes, end) = terminated(info, offset, wide)?;
        let terminator = offset + bytes.len();
        if offset < header || occupied.iter().any(|(used, nul)| {
            let start = offset.max(used.start);
            start < end.min(used.end) && start < terminator.max(*nul)
        }) {
            return None;
        }
        occupied.push((offset..end, terminator));
        decode(bytes, wide)
    };
    let ansi = field(16, false)? + &field(24, false)?;
    if header == 28 { return Some(ansi); }
    let unicode = field(28, true)? + &field(32, true)?;
    let (a, b) = (local_address(&ansi, None)?, local_address(&unicode, None)?);
    (a == b).then_some(unicode)
}

fn parse(bytes: &[u8], source: &Path, same_object: impl Fn(&Path, &Path) -> bool) -> Option<(PathBuf, bool)> {
    if u32_at(bytes, 0)? != 76 || bytes.get(4..20)? != CLASS_ID {
        return None;
    }
    let flags = u32_at(bytes, 20)?;
    // Never interpret launch metadata, shell namespace IDs, or extra blocks.
    if flags & !0xff != 0 { return None; }
    let mut cursor: usize = 76;
    let mut needs_consent = flags & 1 != 0;
    if needs_consent {
        let length = u16_at(bytes, cursor)?;
        cursor += 2;
        let items = bytes.get(cursor..cursor.checked_add(length)?)?;
        let mut at = 0;
        loop {
            let size = u16_at(items, at)?;
            if size == 0 {
                if at + 2 != length { return None; }
                break;
            }
            if size < 2 || size > length - at { return None; }
            at += size;
        }
        cursor += length;
    }
    let mut absolute = None;
    if flags & 2 != 0 {
        let size = u32_at(bytes, cursor)?;
        let end = cursor.checked_add(size)?;
        let info = bytes.get(cursor..end)?;
        absolute = Some(local_address(&absolute_info(info)?, None)?);
        cursor = end;
    }
    let mut relative = None;
    for field in [4, 8, 16, 32, 64] {
        if flags & field == 0 { continue; }
        let wide = flags & 128 != 0;
        let len = u16_at(bytes, cursor)? * if wide { 2 } else { 1 };
        cursor += 2;
        let end = cursor.checked_add(len)?;
        let stored = bytes.get(cursor..end)?;
        if field == 8 {
            let stored = decode(stored, wide)?;
            let path = Path::new(&stored);
            if path.has_root() || stored.contains(':') { return None; }
            relative = Some(local_address(&stored, source.parent())?);
        }
        cursor = end;
    }
    let mut extras = 0;
    loop {
        let size = u32_at(bytes, cursor)?;
        if size == 0 {
            if cursor + 4 != bytes.len() { return None; }
            break;
        }
        if size < 8 { return None; }
        let end = cursor.checked_add(size)?;
        let block = bytes.get(cursor..end)?;
        let bit = match u32_at(block, 4)? {
            0xA0000003 if size == 96 && u32_at(block, 8)? == 88 && u32_at(block, 12)? == 0 && block[16..32].contains(&0) => 1,
            0xA0000009 if size >= 12 => 2,
            _ => return None,
        };
        if extras & bit != 0 { return None; }
        extras |= bit;
        needs_consent = true;
        cursor = end;
    }
    if let (Some(a), Some(b)) = (&absolute, &relative) {
        if a != b && (needs_consent || !same_path(a, b) || !same_object(a, b)) { return None; }
    }
    Some((relative.or(absolute)?, needs_consent))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn stored_fields_may_share_only_the_terminator_and_must_agree() {
        let mut info = vec![0u8; 53];
        let name = r"C:\sample.txt";
        let wide = 53 + name.len() + 1;
        let end = wide + 2 * (name.len() + 1);
        for (at, value) in [(0,end), (4,36), (8,1), (12,36), (16,53), (24,wide-1),
            (28,wide), (32,end-2), (36,17), (40,3), (48,16)] {
            info[at..at+4].copy_from_slice(&(value as u32).to_le_bytes());
        }
        info.extend(name.bytes().chain([0]));
        info.extend(name.encode_utf16().chain([0]).flat_map(u16::to_le_bytes));
        assert_eq!(absolute_info(&info).as_deref(), Some(name));
        for (at, value) in [(24,54), (16,52), (20,1), (28,0), (wide+6,b'S')] {
            let mut bad = info.clone();
            bad[at] = value;
            assert!(absolute_info(&bad).is_none(), "offset {at}");
        }
        let mut bytes = vec![0u8;76];
        bytes[0] = 76;
        bytes[4..20].copy_from_slice(&CLASS_ID);
        bytes[20] = 2 | 8;
        bytes.extend(info);
        bytes.extend([10,0]);
        bytes.extend(b"Sample.txt");
        bytes.extend([0;4]);
        let source = Path::new(r"C:\test.lnk");
        assert!(open_location(&bytes, source, |_, _| false).is_err());
        let (target, consent) = open_location(&bytes, source, |a, b|
            a == Path::new(name) && b == Path::new(r"C:\Sample.txt")).unwrap();
        assert_eq!(target, Path::new(r"C:\Sample.txt"));
        assert!(!consent);
        let tail = bytes.len()-4;
        bytes.splice(tail..tail, [12,0,0,0,9,0,0,160,0,0,0,0]);
        assert!(open_location(&bytes, source, |_, _| panic!("ambiguous")).is_err());
    }
}
