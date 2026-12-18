//! Bounded, in-memory edits keyed by the frozen task identity.
use serde_json::Value;
use std::{collections::BTreeMap, io::{self, Write}};

const MAX_ENTRIES: usize = 32;
pub(super) const MAX_ENTRY: usize = 4 * 1024 * 1024;
const MAX_TOTAL: usize = 16 * 1024 * 1024;

#[derive(Default)]
pub(super) struct TaskEdits {
    entries: BTreeMap<String, (String, Vec<u8>)>,
    bytes: usize,
}

#[derive(PartialEq, Eq)]
pub(super) struct Prepared {
    id: String,
    started: String,
    bytes: Vec<u8>,
}

fn read_entry(bytes: &[u8], started: &str) -> Result<Value, String> {
    let mut stored: Value = serde_json::from_slice(bytes).map_err(|e| e.to_string())?;
    if stored["started"] != started { return Err("任务开始身份已变化，未载入另一任务的暂存条件".into()); }
    stored.as_object_mut().and_then(|object| object.remove("draft")).ok_or_else(|| "暂存条件无效".into())
}

impl Prepared {
    pub(super) fn size(&self)->usize{self.bytes.len()}
    // Reopening the current task must see its newly prepared edits before commit.
    pub(super) fn read(&self, id: &str, started: &str) -> Result<Value, String> {
        if self.id != id { return Err("暂存条件任务身份不一致".into()); }
        read_entry(&self.bytes, started)
    }
}

struct Bounded(Vec<u8>);
impl Write for Bounded {
    fn write(&mut self, data: &[u8]) -> io::Result<usize> {
        if data.len() > MAX_ENTRY.saturating_sub(self.0.len()) {
            return Err(io::Error::new(io::ErrorKind::WriteZero, "单任务暂存条件超过4MiB"));
        }
        self.0.extend_from_slice(data);
        Ok(data.len())
    }
    fn flush(&mut self) -> io::Result<()> { Ok(()) }
}

impl TaskEdits {
    fn capacity(&self, id: &str, bytes: usize) -> Result<(), &'static str> {
        let old = self.entries.get(id).map_or(0, |(_,bytes)| bytes.len());
        if (!self.entries.contains_key(id) && self.entries.len() >= MAX_ENTRIES) ||
            self.bytes - old + bytes > MAX_TOTAL { return Err("暂存条件已达32项或16MiB上限，原编辑未丢弃"); }
        Ok(())
    }

    pub(super) fn prepare(&self, id: &str, started: &str, draft: &Value) -> Result<Prepared, String> {
        self.prepare_with(id, started, |out| serde_json::to_writer(out, draft).map_err(|e| e.to_string()))
    }

    pub(super) fn prepare_with(&self, id: &str, started: &str,
        write_draft: impl FnOnce(&mut dyn Write) -> Result<(), String>) -> Result<Prepared, String> {
        let prepared = Self::preview_with(id, started, write_draft)?;
        self.check(&prepared).map_err(str::to_owned)?;
        Ok(prepared)
    }

    pub(super) fn preview_with(id: &str, started: &str,
        write_draft: impl FnOnce(&mut dyn Write) -> Result<(), String>) -> Result<Prepared, String> {
        if id.trim().is_empty() || id.encode_utf16().count() > 256 ||
            chrono::DateTime::parse_from_rfc3339(started).is_err() {
            return Err("暂存条件身份或内容无效".into());
        }
        let mut out = Bounded(Vec::new());
        out.write_all(b"{\"started\":").map_err(|e| e.to_string())?;
        serde_json::to_writer(&mut out, started).map_err(|e| e.to_string())?;
        out.write_all(b",\"draft\":").map_err(|e| e.to_string())?;
        write_draft(&mut out)?;
        out.write_all(b"}").map_err(|e| e.to_string())?;
        let checked: Value = serde_json::from_slice(&out.0).map_err(|e| e.to_string())?;
        if !checked.as_object().is_some_and(|object| object.len() == 2 && object.contains_key("draft")) || checked["started"] != started {
            return Err("暂存条件无效".into());
        }
        Ok(Prepared { id: id.into(), started: started.into(), bytes: out.0 })
    }

    pub(super) fn check(&self, prepared: &Prepared) -> Result<(), &'static str> {
        if self.entries.get(&prepared.id).is_some_and(|(started,_)|started!=&prepared.started) {
            return Err("任务开始身份已变化，原暂存条件未覆盖。");
        }
        self.capacity(&prepared.id, prepared.bytes.len())
    }

    pub(super) fn remaining_after(&self,changes:&[Prepared])->Result<usize,&'static str>{
        self.check_batch(changes)?;
        Ok(MAX_TOTAL-self.bytes+changes.iter().filter_map(|change|self.entries.get(&change.id))
            .map(|(_,v)|v.len()).sum::<usize>()-changes.iter().map(Prepared::size).sum::<usize>())
    }

    pub(super) fn check_batch(&self,changes:&[Prepared])->Result<(),&'static str>{
        let mut bytes=self.bytes;
        let mut entries=self.entries.len();
        for (i,change) in changes.iter().enumerate(){
            if changes[..i].iter().any(|prior|prior.id==change.id){return Err("会话条件标识重复。");}
            if let Some((started,old))=self.entries.get(&change.id){
                if started!=&change.started{return Err("会话开始身份不一致。");}
                bytes-=old.len();
            }else{entries+=1;}
            bytes+=change.bytes.len();
            if bytes>MAX_TOTAL || entries>MAX_ENTRIES{return Err("未扫描会话条件已达32项或16MiB上限，原编辑未丢弃。");}
        }
        Ok(())
    }

    pub(super) fn commit(&mut self, prepared: Prepared) -> Result<(), &'static str> {
        self.check(&prepared)?;
        let added = prepared.bytes.len();
        let old = self.entries.insert(prepared.id, (prepared.started,prepared.bytes)).map_or(0, |(_,value)| value.len());
        self.bytes = self.bytes - old + added;
        Ok(())
    }

    pub(super) fn get(&self, id: &str, started: &str) -> Result<Option<Value>, String> {
        let Some((_,bytes)) = self.entries.get(id) else { return Ok(None); };
        read_entry(bytes, started).map(Some)
    }

    pub(super) fn identities(&self) -> Vec<(String,String)> {
        self.entries.iter().map(|(id,(time,_))| (id.clone(),time.clone())).collect()
    }

    pub(super) fn forget(&mut self, id: &str, started: &str) -> Result<(),String> {
        let (time,_) = self.entries.get(id).ok_or("此任务已无暂存条件。")?;
        if time != started { return Err("任务开始身份已变化，未清除暂存条件。".into()); }
        self.remove(id);
        Ok(())
    }

    pub(super) fn remove_matching(&mut self, id: &str, started: &str) {
        if self.entries.get(id).is_some_and(|(time,_)| time == started) {
            self.remove(id);
        }
    }

    pub(super) fn remove(&mut self, id: &str) {
        if let Some((_,old)) = self.entries.remove(id) { self.bytes -= old.len(); }
    }
}
