//! WPF FileListImportWindow source order. No file reads or writes here.
type Result<T> = std::result::Result<T, &'static str>;
const LIMIT: usize = 16;
const TOO_MANY: &str = "一次最多添加 16 份词表，请分为多个规则集。";
const TOO_LONG: &str = "组合条件过长，请拆分为多个规则集。";
const INVALID: &str = "词表来源信息无效，请重新选择本机词表文件。";
const DUPLICATE: &str = "所选词表中有重复位置，请重新选择。";

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Source {
    pub path: String,
    pub all: bool,
}

pub(super) fn normalize(raw: &str) -> Result<String> {
    let path = raw.replace('/', "\\");
    let bytes = path.as_bytes();
    if bytes.len() < 3 || !bytes[0].is_ascii_alphabetic() || &bytes[1..3] != b":\\"
        || path[2..].contains(':') || path.chars().any(char::is_control) || path.encode_utf16().count() > 32767 {
        return Err(INVALID);
    }
    if path.contains('"') { return Err("词表位置包含无法使用的字符，请重新选择。"); }
    std::path::absolute(path).map_err(|_| INVALID)?.into_os_string().into_string().map_err(|_| INVALID)
}

pub(super) fn same(a: &str, b: &str, exact: bool) -> bool {
    if exact {
        return a.as_bytes()[0].eq_ignore_ascii_case(&b.as_bytes()[0]) && a[1..] == b[1..];
    }
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn CompareStringOrdinal(a:*const u16, na:i32, b:*const u16, nb:i32, ignore:i32) -> i32;
    }
    let (a,b) = (a.encode_utf16().collect::<Vec<_>>(), b.encode_utf16().collect::<Vec<_>>());
    // Buffers are live and bounded by the validated Windows path length.
    unsafe { CompareStringOrdinal(a.as_ptr(), a.len() as i32, b.as_ptr(), b.len() as i32, 1) == 2 }
}

pub(super) fn expression(base: &str, items: &[Source]) -> Result<String> {
    if items.len() > LIMIT { return Err(TOO_MANY); }
    if items.is_empty() { return Ok(base.to_owned()); }
    let mut text = base.trim().to_owned();
    for item in items {
        let term = format!("FILELIST \"{}\"", item.path);
        if text.is_empty() { text = term; }
        else { text = format!("({text}) {} {term}", if item.all { "AND" } else { "OR" }); }
        if text.encode_utf16().count() > 4096 {
            if !base.trim().is_empty() || items.len() == 1 { return Err(TOO_LONG); }
            // WPF compacts only a pure source list, preserving left-associative OR before AND.
            text.clear();
            let mut alternative = false;
            for (index, item) in items.iter().enumerate() {
                if index > 0 {
                    if alternative && item.all {
                        text = format!("({text})");
                        alternative = false;
                    }
                    alternative |= !item.all;
                    text.push_str(if item.all { " AND " } else { " OR " });
                }
                text.push_str(&format!("FILELIST \"{}\"", item.path));
                if text.encode_utf16().count() > 4096 { return Err(TOO_LONG); }
            }
            break;
        }
    }
    Ok(text)
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Selection {
    exact: bool,
    base: String,
    rows: Vec<Source>,
    removed: Option<(usize, Source)>,
    pub selected: Option<usize>,
    pub text: String,
    pub revision: u64,
}

// Project a saved expression into the left-folding editor only when every
// right-hand subtree has the same operator as its incoming edge.
struct Visual<'a> {
    rest: &'a str,
    pending: Vec<String>,
    exact: bool,
}
impl Visual<'_> {
    fn parse(&mut self, depth: usize, and_only: bool) -> Option<Vec<Source>> {
        if depth >= LIMIT { return None; }
        self.rest = self.rest.trim_start();
        let mut rows = if let Some(inner) = self.rest.strip_prefix('(') {
            self.rest = inner;
            let group = self.parse(depth+1, false)?;
            self.rest = self.rest.trim_start().strip_prefix(')')?;
            group
        } else {
            let tail = self.rest.strip_prefix("FILELIST")?;
            if !tail.starts_with(char::is_whitespace) { return None; }
            let (raw, rest) = tail.trim_start().strip_prefix('"')?.split_once('"')?;
            if !rest.is_empty() && !rest.starts_with(char::is_whitespace) && !rest.starts_with(')') { return None; }
            let path = normalize(raw).ok()?;
            let index = self.pending.iter().position(|p| same(p,&path,self.exact))?;
            self.rest = rest;
            vec![Source { path:self.pending.remove(index), all:false }]
        };
        loop {
            self.rest = self.rest.trim_start();
            let all = self.rest.starts_with("AND");
            if !all && (and_only || !self.rest.starts_with("OR")) { break; }
            self.rest = &self.rest[if all {3} else {2}..];
            if !self.rest.starts_with(char::is_whitespace) && !self.rest.starts_with('(') { return None; }
            let mut right = self.parse(depth, true)?;
            if right[1..].iter().any(|r| r.all != all) { return None; }
            right[0].all = all;
            rows.extend(right);
        }
        Some(rows)
    }
}

impl Selection {
    pub fn restore_visual(&mut self, paths: Vec<String>) -> bool {
        if !(1..=LIMIT).contains(&paths.len()) || self.text.encode_utf16().count()>4096 { return false; }
        for (i,p) in paths.iter().enumerate() {
            if normalize(p).as_ref()!=Ok(p) || paths[..i].iter().any(|other|same(other,p,self.exact)) { return false; }
        }
        let mut reader = Visual{rest:&self.text,pending:paths,exact:self.exact};
        let Some(rows) = reader.parse(0,false) else {return false};
        if !reader.rest.is_empty() || !reader.pending.is_empty() { return false; }
        self.base.clear();
        self.rows=rows;
        self.removed=None;
        self.selected=None;
        true
    }
}

pub enum Action {
    Add(Vec<String>, bool),
    Move(isize),
    Relation(bool),
    Remove,
    Restore,
}

impl Selection {
    pub fn new(exact: bool) -> Self {
        Self { exact, base:String::new(), rows:vec![], removed:None, selected:None, text:String::new(), revision:0 }
    }
    pub fn has_base(&self) -> bool { !self.base.trim().is_empty() }
    pub fn rows(&self) -> &[Source] { &self.rows }
    pub fn can_restore(&self) -> bool { self.removed.is_some() && self.rows.len() < LIMIT }
    pub fn edit(&mut self, text: String) {
        if self.text == text { return; }
        self.base = text.clone();
        self.text = text;
        self.rows.clear();
        self.removed = None;
        self.selected = None;
        self.revision += 1;
    }
    pub fn apply(&mut self, action: Action) -> Result<()> {
        let mut rows = self.rows.clone();
        let mut removed = self.removed.clone();
        let select = || self.selected.filter(|i| *i < rows.len()).ok_or("请选择词表。");
        let selected = match action {
            Action::Add(paths, all) => {
                if paths.is_empty() { return Ok(()); }
                if paths.len() > LIMIT - rows.len() { return Err(TOO_MANY); }
                for raw in paths {
                    let path = normalize(&raw)?;
                    if rows.iter().any(|s| same(&s.path,&path,self.exact)) { return Err(DUPLICATE); }
                    if removed.as_ref().is_some_and(|(_,s)| same(&s.path,&path,self.exact)) { removed = None; }
                    rows.push(Source { path, all });
                }
                Some(rows.len()-1)
            }
            Action::Move(offset) => {
                let i = select()?;
                let j = i.checked_add_signed(offset).filter(|j| *j < rows.len() && i.abs_diff(*j) == 1)
                    .ok_or("无法继续移动。")?;
                rows.swap(i,j);
                let all = rows[i].all;
                rows[i].all = rows[j].all;
                rows[j].all = all;
                Some(j)
            }
            Action::Relation(all) => {
                let i = select()?;
                if i == 0 && self.base.trim().is_empty() { return Err("首项没有前置条件。"); }
                rows[i].all = all;
                Some(i)
            }
            Action::Remove => {
                let i = select()?;
                removed = Some((i, rows.remove(i)));
                rows.len().checked_sub(1).map(|last| i.min(last))
            }
            Action::Restore => {
                let (index, item) = removed.take().ok_or("没有可恢复的词表。")?;
                let i = index.min(rows.len());
                rows.insert(i,item);
                Some(i)
            }
        };
        let next = expression(&self.base, &rows)?;
        self.rows = rows;
        self.removed = removed;
        self.selected = selected;
        self.text = next;
        self.revision += 1;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn add(path:&str, all:bool)->Action { Action::Add(vec![path.into()],all) }
    #[test]
    fn saved_groups_are_flattened_only_when_equivalent(){
        let paths=||vec![r"C:\甲".to_string(), r"C:\乙".into(), r"C:\丙".into()];
        let mut s=Selection::new(true);
        let text=r#"(FILELIST "C:\乙" OR FILELIST "C:\甲") AND FILELIST "C:\丙""#;
        s.edit(text.into());
        assert!(s.restore_visual(paths()));
        assert_eq!(s.text,text);
        assert_eq!(s.rows[0].path,r"C:\乙");
        assert_eq!(s.rows.iter().map(|r|r.all).collect::<Vec<_>>(),[false,false,true]);
        assert!(!s.has_base());
        s.edit(r#"FILELIST "C:\甲" AND (FILELIST "C:\乙" AND FILELIST "C:\丙")"#.into());
        assert!(s.restore_visual(paths()));
        for expr in [r#"FILELIST "C:\甲" OR FILELIST "C:\乙" AND FILELIST "C:\丙""#,
                     r#"FILELIST "C:\甲" AND (FILELIST "C:\乙" OR FILELIST "C:\丙")"#,
                     r#"FILELIST "C:\甲" OR FILELIST "C:\乙" OR FILELIST "C:\乙""#,
                     r#"FILELIST "C:\甲" AND FILELIST "C:\乙""#] {
            s.edit(expr.into());
            let before=s.clone();
            assert!(!s.restore_visual(paths()));
            assert_eq!(s,before);
        }
    }
    #[test]
    fn keeps_relation_slots_and_restores_original_position() {
        let mut s = Selection::new(true);
        s.apply(add("C:/甲",false)).unwrap();
        assert!(s.apply(Action::Relation(true)).is_err());
        s.apply(add("C:/乙",true)).unwrap();
        s.apply(add("C:/丙",false)).unwrap();
        s.apply(Action::Move(-1)).unwrap();
        assert_eq!(s.text,r#"((FILELIST "C:\甲") AND FILELIST "C:\丙") OR FILELIST "C:\乙""#);
        let original = s.clone();
        s.apply(Action::Remove).unwrap();
        assert!(s.can_restore());
        s.apply(Action::Restore).unwrap();
        assert_eq!(s.text,original.text);
        assert_eq!(s.selected,Some(1));
        assert_eq!(s.revision,original.revision+2);
        s.apply(Action::Remove).unwrap();
        s.edit("hello".into());
        assert!(!s.can_restore() && s.rows().is_empty());
        s.apply(add("C:/新",false)).unwrap();
        s.apply(Action::Relation(true)).unwrap();
        assert_eq!(s.text,r#"(hello) AND FILELIST "C:\新""#);
    }
    #[test]
    fn normalized_duplicate_paths_reject_the_entire_edit() {
        for exact in [false,true] {
            let mut s = Selection::new(exact);
            s.apply(add("C:/a.txt",false)).unwrap();
            let baseline=s.clone();
            for path in ["c:/temp/../a.txt","//server/share/a","C:/a:stream","relative","D:/bad\"file","C:/line\n"] {
                assert!(s.apply(Action::Add(vec!["C:/b".into(),path.into()],false)).is_err());
                assert_eq!(s,baseline);
            }
            assert_eq!(s.apply(add("C:/A.txt",false)).is_ok(),exact);
        }
    }
    #[test]
    fn overflow_and_capacity_are_transactional() {
        let mut s = Selection::new(true);
        s.apply(Action::Add((0..16).map(|i|format!("C:/{i}")).collect(),false)).unwrap();
        let original=s.clone();
        assert_eq!(s.apply(add("C:/17",false)),Err(TOO_MANY));
        assert_eq!(s,original);
        s.apply(Action::Remove).unwrap();
        s.apply(add("c:/15",false)).unwrap();
        s.apply(Action::Remove).unwrap();
        assert!(s.can_restore());
        let before=s.clone();
        assert_eq!(s.apply(add(&format!("C:/{}","𠀀".repeat(2048)),false)),Err(TOO_LONG));
        assert_eq!(s,before);
    }
    #[test]
    fn compact_fallback_preserves_or_before_and() {
        let mut rows:Vec<_>=(0..16).map(|i|Source{path:format!("C:/{}{}","a".repeat(236),i),all:i==15}).collect();
        let text=expression("",&rows).unwrap();
        assert!(text.starts_with("(FILELIST ") && text.contains(") AND FILELIST ") && text.matches('(').count()==1);
        rows[0].path.push_str(&"a".repeat(50));
        assert_eq!(expression("",&rows),Err(TOO_LONG));
    }
}

