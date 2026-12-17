//! Version-one desktop/CLI example manifests. Parsing never opens a target.
//! Callers supply the local source validator for the active desktop policy.
use serde::{Deserialize, Serialize};
use std::{collections::{HashMap, HashSet}, path::{Component, Path, PathBuf, Prefix}};

pub const MAX_BYTES: usize = 131072;
pub const MAX_ENTRIES: usize = 256;

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Manifest {
    version: i32,
    entries: Vec<Entry>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Entry {
    pub rule_id: String,
    pub examples_file: String,
}

fn resolve(folder: Option<&Path>, text: &str) -> Result<PathBuf, String> {
    if text.is_empty() || text.encode_utf16().count() > 32767 || text.chars().any(char::is_control) {
        return Err("样例来源路径无效。".into());
    }
    let path = Path::new(text);
    let full = if path.is_absolute() {
        path.to_owned()
    } else {
        if path.has_root() || matches!(path.components().next(), Some(Component::Prefix(_))) {
            return Err("样例来源路径无效。".into());
        }
        folder.ok_or("编辑的样例来源须为完整本机路径。")?.join(path)
    };
    if !matches!(full.components().next(), Some(Component::Prefix(p)) if matches!(p.kind(), Prefix::Disk(_))) {
        return Err("请选择完整本机路径。".into());
    }
    std::path::absolute(full).map_err(|_| "样例来源路径无效。".into())
}

fn validated(mut entries: Vec<Entry>, folder: Option<&Path>,
    mut local: impl FnMut(&Path) -> Result<PathBuf, String>) -> Result<Vec<Entry>, String> {
    if !(1..=MAX_ENTRIES).contains(&entries.len()) {
        return Err("样例集合须包含1至256个明确目标。".into());
    }
    let mut seen = HashSet::new();
    for entry in &mut entries {
        entry.examples_file = validated_source(entry, folder, &mut seen, &mut local)?;
    }
    Ok(entries)
}

pub fn decode(bytes: &[u8], manifest: &Path,
    local: impl FnMut(&Path) -> Result<PathBuf, String>) -> Result<Vec<Entry>, String> {
    if !(2..=MAX_BYTES).contains(&bytes.len()) {
        return Err("集合清单为空或超过128KiB。".into());
    }
    let bytes = bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(bytes);
    let invalid = "集合清单字段缺失、未知、重复或类型无效。";
    // Derive rejects duplicate fields but also accepts positional arrays.
    // The WPF wire contract requires objects at both levels.
    let value: Manifest = serde_json::from_slice(bytes).map_err(|_| invalid)?;
    if value.version != 1 { return Err("不支持的样例集合版本。".into()); }
    let shape: serde_json::Value = serde_json::from_slice(bytes).map_err(|_| invalid)?;
    if !shape["entries"].as_array().is_some_and(|entries| entries.iter().all(|e| e.is_object())) {
        return Err(invalid.into());
    }
    validated(value.entries, Some(manifest.parent().ok_or("集合清单路径无效。")?), local)
}

fn validated_source(entry: &Entry, folder: Option<&Path>, seen: &mut HashSet<String>,
    local: &mut impl FnMut(&Path) -> Result<PathBuf, String>) -> Result<String, String> {
    if entry.rule_id.trim().is_empty() || entry.rule_id.encode_utf16().count() > 128 {
        return Err("规则标识为空或过长。".into());
    }
    let path = local(&resolve(folder, &entry.examples_file)?)?;
    let file = path.into_os_string().into_string().map_err(|_| "样例来源路径无效。")?;
    if !seen.insert(file.clone()) {
        return Err("集合重复引用同一样例文件，未重复登记。".into());
    }
    Ok(file)
}

// Match the default System.Text.Json encoder used by 34ad557b. The 128 KiB
// limit applies after escaping UTF-16, not to the unescaped UTF-8 text.
fn write_text(out: &mut String, text: &str) -> Result<(), String> {
    escaped(out,text,MAX_BYTES).map_err(|_|"清单超过128KiB，未截断。".into())
}
pub(super) fn escaped(out:&mut String,text:&str,limit:usize)->Result<(),String>{
    use std::fmt::Write;
    out.push('"');
    for unit in text.encode_utf16() {
        match unit {
            8 => out.push_str(r"\b"),
            9 => out.push_str(r"\t"),
            10 => out.push_str(r"\n"),
            12 => out.push_str(r"\f"),
            13 => out.push_str(r"\r"),
            92 => out.push_str(r"\\"),
            34 | 38 | 39 | 43 | 60 | 62 | 96 | 0..=31 | 127..=65535 => {
                write!(out, "\\u{unit:04X}").expect("String write");
            }
            _ => out.push(unit as u8 as char),
        }
        if out.len() > limit { return Err("样例报告超过大小限制。".into()); }
    }
    out.push('"');
    Ok(())
}

// Protocol.Json also escapes strings inside the serialized interpretation.
pub fn report_json(value:&serde_json::Value)->Result<String,String>{
    const LIMIT:usize=8*1024*1024;
    fn append(out:&mut String,v:&serde_json::Value)->Result<(),String>{
        use serde_json::Value;
        match v{
            Value::Object(map)=>{
                out.push('{');
                for (i,(key,item)) in map.iter().enumerate(){
                    if i>0{out.push(',');}
                    escaped(out,key,LIMIT)?;
                    out.push(':');
                    append(out,item)?;
                }
                out.push('}');
            }
            Value::Array(list)=>{
                out.push('[');
                for (i,item) in list.iter().enumerate(){
                    if i>0{out.push(',');}
                    append(out,item)?;
                }
                out.push(']');
            }
            Value::String(s)=>escaped(out,s,LIMIT)?,
            _=>out.push_str(&v.to_string()),
        }
        if out.len()>LIMIT{return Err("批次报告超过8MiB，未截断目标或样本。".into());}
        Ok(())
    }
    let mut out=String::new();
    append(&mut out,value)?;
    Ok(out)
}

#[test]
fn report_limits_include_utf16_escapes(){
    let v=serde_json::json!({"text":["甲😀","\"+",false,null,2]});
    let bytes=report_json(&v).unwrap();
    assert!(bytes.contains(r"\u7532\uD83D\uDE00"));
    assert_eq!(serde_json::from_str::<serde_json::Value>(&bytes).unwrap(),v);
    assert!(report_json(&serde_json::Value::String("甲".repeat(8*1024*1024/6+1))).is_err());
}

pub fn encode(entries: &[Entry], mut local: impl FnMut(&Path) -> Result<PathBuf, String>) -> Result<Vec<u8>, String> {
    if entries.len() > MAX_ENTRIES { return Err("清单最多256个目标，未截断。".into()); }
    let mut out = String::from(r#"{"version":1,"entries":["#);
    let mut seen = HashSet::new();
    for (index, entry) in entries.iter().enumerate() {
        if index != 0 { out.push(','); }
        let path = validated_source(entry, None, &mut seen, &mut local)?;
        out.push_str(r#"{"ruleId":"#);
        write_text(&mut out, &entry.rule_id)?;
        out.push_str(r#","examplesFile":"#);
        write_text(&mut out, &path)?;
        out.push('}');
    }
    if entries.is_empty() { return Err("请至少添加一个目标。".into()); }
    out.push_str("]}");
    if out.len() > MAX_BYTES { return Err("清单超过128KiB，未截断。".into()); }
    Ok(out.into_bytes())
}

pub fn labels(mut rules: Vec<(&str, &str)>) -> Result<HashMap<String, String>, String> {
    // StringComparer.Ordinal compares UTF-16 code units, including surrogate pairs.
    rules.sort_by(|a,b| a.0.encode_utf16().cmp(b.0.encode_utf16()));
    let mut total = HashMap::new();
    for &(_,name) in &rules { *total.entry(name).or_insert(0usize) += 1; }
    let mut counts = HashMap::new();
    let mut labels = HashMap::new();
    for &(id,name) in &rules {
        let n = counts.entry(name).or_insert(0usize);
        *n += 1;
        let label = if total[name] == 1 { name.to_string() } else { format!("{name}（同名 {n}）") };
        if id.trim().is_empty() || name.trim().is_empty() || labels.insert(id.to_string(), label).is_some() {
            return Err("已保存规则信息不完整，请重新打开后重试。".into());
        }
    }
    if labels.values().collect::<HashSet<_>>().len() != rules.len() {
        for (i,(id,name)) in rules.into_iter().enumerate() {
            labels.insert(id.to_string(), format!("{}. {name}",i+1));
        }
    }
    Ok(labels)
}

#[cfg(test)]
mod tests {
    use super::*;
    fn pass(p:&Path)->Result<PathBuf,String>{ Ok(p.to_owned()) }
    fn parse(s:&[u8])->Result<Vec<Entry>,String>{decode(s,Path::new(r"D:\集合\清单.json"),pass)}
    fn row(i:usize)->Entry{Entry{rule_id:"采购".into(),examples_file:format!(r"D:\集合\{i}.json")}}
    #[test]
    fn bom_relative_and_roundtrip() {
        let s="\u{feff}".to_owned()+r#"{"version":1,"entries":[{"ruleId":"采购","examplesFile":"子/../1.json"}]}"#;
        let rows=parse(s.as_bytes()).unwrap();
        assert_eq!(rows,[row(1)]);
        assert_eq!(parse(&encode(&rows,pass).unwrap()).unwrap(),rows);
    }
    #[test]
    fn strict_shape_and_paths() {
        for bad in [r#"{"version":1,"entries":[]}"#,r#"{"version":1,"version":1,"entries":[{"ruleId":"x","examplesFile":"a"}]}"#,
            r#"{"version":1,"entries":[{"ruleId":"x","ruleId":"x","examplesFile":"a"}]}"#,
            r#"{"version":1,"entries":[{"ruleId":"x","extra":0,"examplesFile":"a"}]}"#,
            r#"{"version":1,"entries":[["x","a"]]}"#,r#"[1,[{"ruleId":"x","examplesFile":"a"}]]"#,
            r#"{"version":2,"entries":[{"ruleId":"x","examplesFile":"a"}]}"#] {
            assert!(parse(bad.as_bytes()).is_err(),"{bad}");
        }
        for bad in [r"\foo",r"C:foo",r"\\host\share\foo",r"\\?\C:\foo","x\nq",""] {
            assert!(resolve(Some(Path::new(r"D:\集合")),bad).is_err());
        }
        assert!(encode(&[row(1),row(1)],pass).is_err());
        assert!(encode(&[row(1)],|_|Err("拒绝".into())).is_err());
    }
    #[test]
    fn exact_limits_no_truncation() {
        let entries=(0..257).map(row).collect::<Vec<_>>();
        assert_eq!(parse(&encode(&entries[..256],pass).unwrap()).unwrap().len(),256);
        assert!(encode(&entries,pass).is_err());
        let mut data=encode(&entries[..1],pass).unwrap();
        data.resize(MAX_BYTES,b' ');
        assert!(parse(&data).is_ok());
        data.push(b' ');
        assert!(parse(&data).is_err());
        let mut target=row(1);
        target.rule_id="😀".repeat(64);
        assert!(encode(&[target.clone()],pass).is_ok());
        target.rule_id.push('x');
        assert!(encode(&[target],pass).is_err());
    }
    #[test]
    fn labels_keep_ordinal_and_resolve_collisions() {
        let mut rules=vec![("\u{e000}","甲"),("😀","甲")];
        assert_eq!(labels(rules.clone()).unwrap()["😀"],"甲（同名 1）");
        rules.push(("z","甲（同名 1）"));
        assert_eq!(labels(rules).unwrap()["😀"],"2. 甲");
        assert!(labels(vec![("a","x"),("a","y")]).is_err());
    }
    #[test]
    fn matches_dotnet_10_manifest_bytes() {
        let entry=Entry{rule_id:"采购😀".into(),examples_file:r"D:\集合\a+&'`=1.json".into()};
        let expected=br#"{"version":1,"entries":[{"ruleId":"\u91C7\u8D2D\uD83D\uDE00","examplesFile":"D:\\\u96C6\u5408\\a\u002B\u0026\u0027\u0060=1.json"}]}"#;
        assert_eq!(encode(&[entry],pass).unwrap(), expected);
        let entries=(0..256).map(|i|Entry{rule_id:"中文".repeat(45),..row(i)}).collect::<Vec<_>>();
        assert!(encode(&entries,pass).is_err());
    }
}

