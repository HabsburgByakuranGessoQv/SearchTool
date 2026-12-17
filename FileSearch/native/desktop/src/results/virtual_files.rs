//! FILEGROUPDESCRIPTORW order must match the content stream indices.
use super::{archive_open, require, result_page::Item, Result};
use std::{cmp::Ordering, collections::{BTreeMap, BTreeSet}};
use windows::Win32::Globalization::{CompareStringOrdinal, CSTR_EQUAL, CSTR_GREATER_THAN, CSTR_LESS_THAN};

pub(super) const STRIDE: usize = 592;
const NAME: usize = 72;

struct Name(Vec<u16>);
impl Ord for Name {
    fn cmp(&self, other: &Self) -> Ordering {
        match unsafe { CompareStringOrdinal(&self.0, &other.0, true) } {
            CSTR_LESS_THAN => Ordering::Less,
            CSTR_EQUAL => Ordering::Equal,
            CSTR_GREATER_THAN => Ordering::Greater,
            _ => self.0.cmp(&other.0),
        }
    }
}
impl PartialOrd for Name {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> { Some(self.cmp(other)) }
}
impl PartialEq for Name {
    fn eq(&self, other: &Self) -> bool { self.cmp(other).is_eq() }
}
impl Eq for Name {}

pub(super) fn descriptors(items: &[&Item]) -> Result<Vec<u8>> {
    require((1..=10_000).contains(&items.len()), "所选文件过多，请减少选择后重试。")?;
    let mut data = vec![0; 4 + items.len() * STRIDE];
    data[..4].copy_from_slice(&(items.len() as u32).to_le_bytes());
    let mut used = BTreeSet::new();
    let mut next = BTreeMap::new();
    for (item, descriptor) in items.iter().zip(data[4..].chunks_exact_mut(STRIDE)) {
        require(item.basis.transfer_allowed(), "文件记录无法用于复制，请重新扫描。")?;
        let (size, modified) = item.shell.as_ref().and_then(|target| target.transfer_metadata())
            .ok_or("文件记录无法用于复制，请重新扫描。")?;
        let original = archive_open::file_name(&item.name);
        let key = || Name(original.encode_utf16().collect());
        let name = if used.insert(key()) {
            original
        } else {
            let suffix = next.entry(key()).or_insert(2usize);
            let split = original.rfind('.').unwrap_or(original.len());
            let (stem, extension) = original.split_at(split);
            loop {
                // The sanitized original is at most 180 UTF-16 units. Even the
                // largest suffix in this bounded batch fits the 255-unit limit.
                let candidate = format!("{} ({suffix}){extension}", stem.trim_end_matches([' ', '.']));
                *suffix += 1;
                if used.insert(Name(candidate.encode_utf16().collect())) { break candidate; }
            }
        };
        let mut flags = 0x44u32;
        if let Some(time) = modified {
            flags |= 0x20;
            descriptor[56..64].copy_from_slice(&time.to_le_bytes());
        }
        descriptor[..4].copy_from_slice(&flags.to_le_bytes());
        descriptor[36..40].copy_from_slice(&0x80u32.to_le_bytes());
        descriptor[64..68].copy_from_slice(&((size >> 32) as u32).to_le_bytes());
        descriptor[68..72].copy_from_slice(&(size as u32).to_le_bytes());
        for (dest, unit) in descriptor[NAME..].chunks_exact_mut(2).zip(name.encode_utf16()) {
            dest.copy_from_slice(&unit.to_le_bytes());
        }
    }
    Ok(data)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{preview_basis::Recorded, result_selection::tests::item, result_shell::Target};
    use serde_json::json;

    #[test]
    fn descriptors_keep_order_filetime_large_size_and_collision_suffixes() {
        let row = json!({"size":4294967305u64,"modified":"1970-01-01T00:00:00Z","coverage":"Complete"});
        let entries = ["甲.txt", "甲 (2).TXT", "甲.TXT", "甲.txt", "AUX.txt"].map(|name| {
            let mut entry = item(name, 1);
            entry.shell = Target::from_row(&row, r"C:\inputs\source.zip");
            entry
        });
        let data = descriptors(&entries.iter().collect::<Vec<_>>()).unwrap();
        assert_eq!(data.len(), 4 + 5 * STRIDE);
        assert_eq!(&data[..4], &5u32.to_le_bytes());
        for (d, expected) in data[4..].chunks_exact(STRIDE).zip(
            ["甲.txt", "甲 (2).TXT", "甲 (3).TXT", "甲 (4).txt", "_AUX.txt"]) {
            assert_eq!(&d[..4], &0x64u32.to_le_bytes());
            assert_eq!(&d[36..40], &128u32.to_le_bytes());
            assert_eq!(&d[56..64], &116444736000000000u64.to_le_bytes());
            assert_eq!(&d[64..72], &[1,0,0,0,9,0,0,0]);
            let name = d[NAME..].chunks_exact(2).map(|b| u16::from_le_bytes([b[0],b[1]]))
                .take_while(|unit| *unit != 0).collect::<Vec<_>>();
            assert_eq!(String::from_utf16(&name).unwrap(), expected);
        }
    }

    #[test]
    fn descriptors_reject_changed_excluded_and_directory_even_with_valid_target() {
        let mut entry = item("x", 1);
        entry.shell = Target::from_row(&json!({"size":0}), r"C:\inputs\source.zip");
        assert_eq!(descriptors(&[&entry]).unwrap()[4], 0x44);
        assert!(descriptors(&[]).is_err());
        assert!(descriptors(&vec![&entry; 10_001]).is_err());
        for row in [json!({"changedDuringRead":true}),json!({"coverage":"Excluded"}),json!({"isDirectory":true})] {
            entry.basis = Recorded::from_row(&row);
            assert!(descriptors(&[&entry]).is_err());
        }
    }
}
