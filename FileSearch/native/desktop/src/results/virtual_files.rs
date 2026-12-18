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
