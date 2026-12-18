//! Recorded folder candidates for the result-filter editor.
use std::{collections::HashSet, path::Path};

const LIMIT: usize = 768;

#[link(name = "kernel32")]
extern "system" {
    fn CompareStringOrdinal(a: *const u16, a_len: i32, b: *const u16, b_len: i32, ignore_case: i32) -> i32;
}

fn equal_ignoring_case(a: &str, b: &str) -> bool {
    let a: Vec<u16> = a.encode_utf16().collect();
    let b: Vec<u16> = b.encode_utf16().collect();
    equal_wide(&a, &b)
}

fn equal_wide(a: &[u16], b: &[u16]) -> bool {
    unsafe { CompareStringOrdinal(a.as_ptr(), a.len() as i32, b.as_ptr(), b.len() as i32, 1) == 2 }
}

fn trim_directory(path: &str) -> &str {
    let trimmed = path.trim_end_matches(['\\', '/']);
    if trimmed.len() == 2 && trimmed.ends_with(':') && path.len() > 2 { &path[..3] }
    else if trimmed.is_empty() { path }
    else { trimmed }
}

fn within_root(path: &str, root: &str) -> bool {
    let path = trim_directory(path);
    let root = trim_directory(root);
    if equal_ignoring_case(path, root) { return true; }
    let mut prefix = root.to_owned();
    if !prefix.ends_with(['\\', '/']) { prefix.push('\\'); }
    let path: Vec<u16> = path.encode_utf16().collect();
    let prefix: Vec<u16> = prefix.encode_utf16().collect();
    path.get(..prefix.len()).is_some_and(|start| equal_wide(start, &prefix))
}

pub(super) fn has_different_case(path: &str, candidates: impl IntoIterator<Item = impl AsRef<str>>) -> bool {
    let path = trim_directory(path);
    candidates.into_iter().any(|candidate| {
        let candidate = candidate.as_ref().replace('/', "\\");
        let candidate = trim_directory(&candidate);
        candidate != path && equal_ignoring_case(candidate, path)
    })
}

pub(super) fn completion(input: &str, candidates: impl IntoIterator<Item = impl AsRef<str>>, case_sensitive: bool) -> Option<(String, usize)> {
    if input.is_empty() { return None; }
    let characters = input.chars().count();
    candidates.into_iter().find_map(|candidate| {
        let candidate = candidate.as_ref();
        let end = candidate.char_indices().nth(characters).map(|(index, _)| index).unwrap_or(candidate.len());
        let prefix = &candidate[..end];
        let matches = if case_sensitive { prefix == input } else { equal_ignoring_case(prefix, input) };
        (matches && end < candidate.len()).then(|| (candidate.to_owned(), end))
    })
}

pub(super) fn build(roots: &[String], rows: &[(&str, &str, bool)], selected: &[String]) -> Vec<String> {
    let roots: Vec<&str> = roots.iter().map(|root| trim_directory(root)).collect();
    let folders: Vec<&str> = rows.iter().map(|row| row.0).collect();
    let mut values = Vec::new();
    let mut seen = HashSet::new();
    let mut add = |value: &str| {
        if values.len() < LIMIT && seen.insert(value.to_owned()) { values.push(value.to_owned()); }
    };
    for root in &roots {
        let mut prefix = (*root).to_owned();
        if !prefix.ends_with(['\\', '/']) { prefix.push('\\'); }
        if folders.iter().any(|folder| *folder == *root || folder.starts_with(&prefix)) { add(root); }
    }
    for folder in &folders { add(folder); }
    for folder in selected { add(folder); }
    for (_, path, directory) in rows { if *directory { add(path); } }
    let in_scope = |ancestor: &str| roots.is_empty() || roots.iter().any(|root| within_root(ancestor, root));
    for folder in &folders {
        if let Some(parent) = Path::new(folder).parent().and_then(Path::to_str) {
            if in_scope(parent) { add(parent); }
        }
    }
    for folder in &folders {
        let mut ancestor = Path::new(folder).parent();
        while let Some(parent) = ancestor {
            let Some(value) = parent.to_str() else { break };
            if !in_scope(value) { break; }
            add(value);
            ancestor = parent.parent();
        }
    }
    values
}
