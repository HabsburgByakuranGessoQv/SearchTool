//! Use the existing Host annotation journal. The native preparation file
//! retains the exact intent across a lost reply or a desktop restart.
use super::{evidence,field,new_guid,owned_client::{AnnotationConflict,Peer},post,profile_copy::DirectoryBinding,
    require,result_export::write_setting,desktop_shell,Command,Result,ResultAnnotationRow,ResultAnnotationWindow,SearchWindow};
use serde::{Deserialize,Serialize};
use serde_json::{json,Value};
use slint::{winit_030::WinitWindowAccessor,CloseRequestResponse,ComponentHandle,LogicalSize,Model,ModelRc,VecModel};
use std::{cell::{Cell,RefCell},fs::OpenOptions,io::{self,Read},os::windows::fs::{MetadataExt,OpenOptionsExt},path::{Path,PathBuf},
    rc::Rc,sync::{Arc,mpsc::SyncSender,atomic::{AtomicBool,Ordering}},time::Duration};

const FILE: &str = "native-result-annotation-operation.json";
const USED: &str = "resultAnnotationsUsed";
const READ_LIMIT: usize = 32;
pub(super) const EDIT_LIMIT: usize = 256;
const JOURNAL_LIMIT: u64 = 2 * 1024 * 1024;
const NOTE_LIMIT: usize = 4096;
pub(super) const NOTICE:&str="处理标记仅适用于原扫描观察。";
pub(super) const COLUMNS:[&str;9]=["处理标记","备注","标记对应记录序号","标记修订","标记提交边界","标记来源指纹","标记来源摘要","标记更新时间UTC","标记适用说明"];
const BATCH_NOTE_LIMIT: usize = 65536;

#[derive(Clone,Debug,Deserialize,Eq,Ord,PartialEq,PartialOrd,Serialize)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
pub(super) struct Key { pub job_id:String, pub item_id:String, pub sequence:u64 }

#[derive(Clone,Copy,Debug,Default,Deserialize,Eq,PartialEq,Serialize)]
enum Mark { #[default] None, Todo, Reviewed, Irrelevant }
impl Mark {
    fn label(self)->&'static str { match self { Self::None=>"未标记",Self::Todo=>"待处理",Self::Reviewed=>"已查看",Self::Irrelevant=>"不相关" } }
    fn from_editor(index:i32)->Result<Option<Self>>{
        Ok(match index {0=>None,1=>Some(Self::None),2=>Some(Self::Todo),3=>Some(Self::Reviewed),4=>Some(Self::Irrelevant),
            _=>return Err("请选择有效的处理标记".into())})
    }
}

#[derive(Clone,Debug,Deserialize,Serialize)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
struct Snapshot { key:Key,source_identity:String,revision:u64,mark:Mark,note:String,updated_at:String,source_hash:Option<String> }

#[derive(Clone,Debug,Deserialize,Serialize)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
pub(super) struct Entry { key:Key,source_identity:String,source_hash:Option<String>,annotation:Option<Snapshot> }

#[derive(Clone, Debug, Eq, PartialEq)]
pub(super) struct ColumnCells { pub mark:String, pub note:String, pub note_preview:String, pub hint:String }

impl ColumnCells {
    pub fn loading()->Self {
        Self { mark:"读取中".into(), note:String::new(), note_preview:String::new(),
            hint:"正在读取扫描记录的标记，不重新检查当前源文件。".into() }
    }
    pub fn unavailable(reason:&str)->Self {
        Self { mark:"未确认".into(), note:String::new(), note_preview:String::new(), hint:reason.into() }
    }
}

fn note_preview(note:&str)->String {
    let mut plain=String::new();
    let mut units=0;
    let mut truncated=false;
    for ch in note.chars() {
        let ch=if matches!(ch,'\r'|'\n'|'\t') {' '} else {ch};
        if units+ch.len_utf16()>150 { truncated=true;break; }
        units+=ch.len_utf16();plain.push(ch);
    }
    if truncated { plain.push('…'); }
    plain
}

impl Entry {
    fn mark(&self)->Mark { self.annotation.as_ref().map_or(Mark::None,|a|a.mark) }
    pub fn note(&self)->&str { self.annotation.as_ref().map_or("",|a|a.note.as_str()) }
    pub fn revision(&self)->u64 { self.annotation.as_ref().map_or(0,|a|a.revision) }
    pub fn label(&self)->&'static str{self.mark().label()}
    pub fn mark_wire(&self)->Value{json!(self.mark())}
    pub fn column_cells(&self, changed_during_read:bool)->ColumnCells {
        let Some(snapshot)=&self.annotation else {
            return ColumnCells { mark:"未标记".into(), note:String::new(), note_preview:String::new(),
                hint:"本次扫描记录没有处理标记；源文件当前内容未重新检查。".into() };
        };
        let message=if snapshot.source_hash.is_none() || changed_during_read {
            "此标记属于该扫描记录；缺少完整来源确认，不能据此判断当前文件已查看。"
        } else { "此标记属于该扫描记录；没有重新确认源文件当前内容。" };
        ColumnCells { mark:snapshot.mark.label().into(), note:snapshot.note.clone(), note_preview:note_preview(&snapshot.note),
            hint:format!("{message} 修订 {}。",snapshot.revision) }
    }
    fn validate(&self,key:&Key,hash:Option<&str>,identity:Option<&str>,boundary:u64)->Result<()>{
        require(self.key==*key&&valid_key(key)&&is_hash(&self.source_identity)&&self.source_hash.as_deref()==hash&&
            hash.is_none_or(is_hash)&&identity.is_none_or(|id|id==self.source_identity),"标记来源与原观察不一致")?;
        if let Some(mark)=&self.annotation{
            require(mark.key==self.key&&mark.source_identity==self.source_identity&&mark.source_hash==self.source_hash&&
                (1..=boundary).contains(&mark.revision)&&!mark.updated_at.is_empty()&&mark.updated_at.len()<=40,"标记修订或来源无效")?;
            note_units(&mark.note)?;
        }
        Ok(())
    }
    pub fn from_portable(item:&Value,payload:&Value,boundary:Option<u64>)->Result<Option<Self>>{
        require(payload.is_null()==boundary.is_none(),"便携标记载荷与声明边界不一致")?;
        let Some(boundary)=boundary else{return Ok(None)};
        let key=Key{job_id:field(item,"jobId")?.to_owned(),item_id:field(item,"id")?.to_owned(),sequence:super::count(item,"sequence")?};
        let hash=if item["sourceHash"].is_null(){None}else{Some(field(item,"sourceHash")?.to_ascii_uppercase())};
        let entry:Self=serde_json::from_value(payload.clone())?;
        entry.validate(&key,hash.as_deref(),None,boundary)?;
        Ok(Some(entry))
    }
    pub fn cells(&self,boundary:u64)->[String;9] {
        [self.mark().label().into(),self.note().into(),self.key.sequence.to_string(),self.revision().to_string(),
            boundary.to_string(),self.source_identity.clone(),self.source_hash.as_deref().unwrap_or("未知").into(),
            self.annotation.as_ref().map_or("",|a|a.updated_at.as_str()).into(),NOTICE.into()]
    }
    pub fn description(&self,boundary:u64)->String {
        format!("{NOTICE}\n{} · 原观察 {} · 修订 {} · 标记边界 {} · 来源指纹 {} · 来源摘要 {} · 更新时间 {}\n备注原文：{}",
            self.mark().label(),self.key.sequence,self.revision(),boundary,self.source_identity,self.source_hash.as_deref().unwrap_or("未知"),
            self.annotation.as_ref().map_or("无",|a|a.updated_at.as_str()),self.note())
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct ReadReply { items:Vec<Entry>,boundary:u64 }

#[derive(Clone)]
pub(super) struct Target { pub key:Key, pub hash:Option<String>, pub identity:Option<String>, pub name:String, pub recovered:bool }
impl Target {
    pub fn from_row(row:&Value)->Result<Self> {
        let hash=if row["sourceHash"].is_null(){None}else{Some(field(row,"sourceHash")?.to_ascii_uppercase())};
        Ok(Self{key:Key{job_id:field(row,"jobId")?.to_owned(),item_id:field(row,"id")?.to_owned(),
            sequence:super::count(row,"sequence")?},hash,identity:Some(field(row,"annotationSourceIdentity")?.to_owned()),name:String::new(),recovered:false})
    }
}
fn is_hash(value:&str)->bool { value.len()==64&&value.bytes().all(|b|b.is_ascii_hexdigit()&&!b.is_ascii_lowercase()) }
fn valid_key(key:&Key)->bool {
    key.sequence>0&&key.sequence<=i64::MAX as u64&&[&key.job_id,&key.item_id].iter()
        .all(|v|!v.trim().is_empty()&&v.encode_utf16().count()<=256&&!v.chars().any(char::is_control))
}
fn note_units(note:&str)->Result<usize> {
    let units=note.encode_utf16().count();
    require(units<=NOTE_LIMIT&&!note.chars().any(|c|c.is_control()&&!matches!(c,'\r'|'\n'|'\t')),"备注字符无效或超过 4096 个 UTF-16 单元")?;
    Ok(units)
}

pub(super) fn limit_text_edit(previous: &str, proposed: &str, limit: usize) -> Option<(String, i32)> {
    if proposed.encode_utf16().take(limit + 1).count() <= limit {
        return None;
    }
    let previous = if previous.encode_utf16().take(limit + 1).count() <= limit { previous } else { "" };
    let prefix = previous.chars().zip(proposed.chars())
        .take_while(|(old, new)| old == new).map(|(ch, _)| ch.len_utf8()).sum::<usize>();
    let suffix = previous[prefix..].chars().rev().zip(proposed[prefix..].chars().rev())
        .take_while(|(old, new)| old == new).map(|(ch, _)| ch.len_utf8()).sum::<usize>();
    let tail = proposed.len() - suffix;
    let preserved = proposed[..prefix].encode_utf16().count() + proposed[tail..].encode_utf16().count();
    let mut remaining = limit - preserved;
    let mut caret = prefix;
    for ch in proposed[prefix..tail].chars() {
        if ch.len_utf16() > remaining {
            break;
        }
        remaining -= ch.len_utf16();
        caret += ch.len_utf8();
    }
    let text = [ &proposed[..caret], &proposed[tail..] ].concat();
    Some((text, caret as i32))
}
fn guid(value:&str)->bool {
    value.len()==36&&value.bytes().enumerate().all(|(i,c)|if matches!(i,8|13|18|23){c==b'-'}else{c.is_ascii_hexdigit()&&!c.is_ascii_uppercase()})&&
        value!="00000000-0000-0000-0000-000000000000"
}
fn command_id()->Result<String> {
    let id=new_guid()?;
    Ok(format!("{}-{}-{}-{}-{}",&id[..8],&id[8..12],&id[12..16],&id[16..20],&id[20..]))
}

// The ordinary page route stays light. Only annotation-enabled exports
// request canonical fingerprints for the exact rows that were projected.
pub(super) fn page_with_sources(mut response:Value)->Result<Value>{
    let sources=response["sources"].take();
    let mut page=response["page"].take();
    let rows=page["items"].as_array_mut().ok_or("标记报告结果页缺失")?;
    let sources=sources.as_array().filter(|v|v.len()==rows.len()).ok_or("结果来源指纹数量不一致")?;
    for (row,source) in rows.iter_mut().zip(sources) {
        require(row.is_object()&&source.as_str().is_some_and(is_hash),"结果来源指纹无效")?;
        row["annotationSourceIdentity"]=source.clone();
    }
    Ok(page)
}

pub(super) fn read(targets:&[Target],boundary:&mut Option<u64>,mut call:impl FnMut(Value)->Result<Value>)->Result<Vec<Entry>> {
    let mut entries=Vec::with_capacity(targets.len());
    for group in targets.chunks(READ_LIMIT) {
        require(group.iter().all(|t|valid_key(&t.key)&&t.hash.as_deref().is_none_or(is_hash)&&t.identity.as_deref().is_none_or(is_hash)
            && (!t.recovered || t.identity.is_some())),"标记观察身份无效")?;
        let mut request=json!({"items":group.iter().map(|item|&item.key).collect::<Vec<_>>()});
        if let Some(limit)=boundary{request["boundary"]=json!(limit);}
        let reply:ReadReply=serde_json::from_value(call(request)?)?;
        require(reply.boundary<=i64::MAX as u64&&boundary.is_none_or(|b|b==reply.boundary)&&reply.items.len()==group.len(),"标记读取边界或条目数量不一致")?;
        for (entry,target) in reply.items.iter().zip(group) {
            let hash = if target.recovered { entry.source_hash.as_deref() } else { target.hash.as_deref() };
            entry.validate(&target.key,hash,target.identity.as_deref(),reply.boundary)?;
        }
        *boundary=Some(reply.boundary);
        entries.extend(reply.items);
    }
    Ok(entries)
}

pub(super) fn for_export(rows:&[Value],boundary:&mut Option<u64>,call:impl FnMut(Value)->Result<Value>)->Result<Vec<Entry>>{
    let targets=rows.iter().map(Target::from_row).collect::<Result<Vec<_>>>()?;
    read(&targets,boundary,call)
}

/// Project a source-bound page only after every annotation belongs to its recorded observation.
pub(super) fn for_columns(response:Value,boundary:&mut Option<u64>,call:impl FnMut(Value)->Result<Value>)
    ->Result<Vec<(String,ColumnCells)>> {
    let page=page_with_sources(response)?;
    let rows=page["items"].as_array().ok_or("标记结果页缺失")?;
    let targets=rows.iter().map(Target::from_row).collect::<Result<Vec<_>>>()?;
    let entries=read(&targets,boundary,call)?;
    Ok(rows.iter().zip(entries).map(|(row,entry)| {
        let changed=row["changedDuringRead"].as_bool()!=Some(false) || row["reason"].as_str()
            .is_some_and(|reason| reason.starts_with("读取时文件发生变化"));
        (entry.key.item_id.clone(),entry.column_cells(changed))
    }).collect())
}

type ColumnReply=std::result::Result<Vec<(String,ColumnCells)>,String>;
type PendingColumns=(String,Arc<AtomicBool>,std::sync::mpsc::Receiver<ColumnReply>);

pub(super) fn wire_columns(ui:&SearchWindow,sender:SyncSender<Command>)->slint::Timer {
    let pending=Rc::new(RefCell::new(None::<PendingColumns>));
    let completed=Rc::new(RefCell::new(String::new()));
    let weak=ui.as_weak();
    let timer=slint::Timer::default();
    timer.start(slint::TimerMode::Repeated,Duration::from_millis(150),move || {
        let Some(ui)=weak.upgrade() else{return;};
        let revision=ui.get_page_revision().to_string();
        let key=format!("{}:{}",revision,ui.get_result_annotation_generation());
        let active=ui.get_ready() && !ui.get_busy() && !ui.get_index_running() && ui.get_section()==0
            && ui.get_result_marks_used() && ui.get_result_columns().iter().any(|column|column.field>=10)
            && !ui.get_exit_pending() && !ui.get_exit_preparing()
            && !ui.get_owned_dialog_open() && ui.window().is_visible() && !revision.is_empty();
        let mut pending=pending.borrow_mut();
        if let Some((old,cancel,_))=pending.as_ref() {
            if !active || *old!=key {cancel.store(true,Ordering::Release);}
        }
        if let Some((old,_,receiver))=pending.as_ref() {
            match receiver.try_recv() {
                Ok(result)=>{
                    if active && *old==key {
                        let rows=ui.get_results();
                        let values=result.unwrap_or_else(|_|rows.iter().map(|row|
                            (row.key.to_string(),ColumnCells::unavailable("标记暂未确认，不代表没有标记。"))).collect());
                        for (index,(id,value)) in values.into_iter().enumerate() {
                            if let Some(mut row)=rows.row_data(index).filter(|row|row.key.as_str()==id) {
                                let mut cells=row.cells.iter().collect::<Vec<_>>();
                                if cells.len()<=11 {continue;}
                                cells[10]=value.mark.into();cells[11]=value.note_preview.into();
                                row.cells=ModelRc::new(VecModel::from(cells));
                                row.annotation_note=value.note.into();row.annotation_hint=value.hint.into();
                                rows.set_row_data(index,row);
                            }
                        }
                        *completed.borrow_mut()=key.clone();
                    }
                    *pending=None;
                }
                Err(std::sync::mpsc::TryRecvError::Disconnected)=>{*pending=None;}
                Err(std::sync::mpsc::TryRecvError::Empty)=>{}
            }
        }
        if active && pending.is_none() && *completed.borrow()!=key {
            let cancel=Arc::new(AtomicBool::new(false));
            let (reply,receiver)=std::sync::mpsc::channel();
            let command=Command::ReadAnnotationColumns {revision,cancel:cancel.clone(),reply};
            if sender.try_send(command).is_ok() {
                let rows=ui.get_results();
                for index in 0..rows.row_count() {
                    if let Some(mut row)=rows.row_data(index) {
                        let mut cells=row.cells.iter().collect::<Vec<_>>();
                        if cells.len()<=11 {continue;}
                        let loading=ColumnCells::loading();
                        cells[10]=loading.mark.into();cells[11]="".into();
                        row.cells=ModelRc::new(VecModel::from(cells));
                        row.annotation_note="".into();row.annotation_hint=loading.hint.into();
                        rows.set_row_data(index,row);
                    }
                }
                *pending=Some((key,cancel,receiver));
            }
        }
    });
    ui.set_result_annotation_columns_ready(true);
    timer
}

#[derive(Clone,Debug,Deserialize,Serialize)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
struct Version { key:Key,source_identity:String,revision:u64 }

#[derive(Clone,Debug,Deserialize,Serialize)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
struct Receipt { command_id:String,request_hash:String,applied_at:String,items:Vec<Version>,undo_of:Option<String> }
impl Receipt {
    fn validate(&self)->Result<()> {
        require(guid(&self.command_id)&&is_hash(&self.request_hash)&&!self.applied_at.is_empty()&&self.applied_at.len()<=40&&
            (1..=EDIT_LIMIT).contains(&self.items.len())&&self.undo_of.as_deref().is_none_or(|id|guid(id)&&id!=self.command_id)&&
            self.items.windows(2).all(|pair|pair[0].key<pair[1].key)&&self.items.iter().all(|v|
                valid_key(&v.key)&&v.key.job_id==self.items[0].key.job_id&&is_hash(&v.source_identity)&&(1..=i64::MAX as u64).contains(&v.revision)),
            "标记提交回执无效")
    }
}

#[derive(Clone,Debug,Deserialize,Serialize)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
struct Change { key:Key,source_identity:String,expected_revision:u64,mark:Mark,note:String }

#[derive(Clone,Debug,Deserialize,Serialize)]
#[serde(untagged)]
enum Intent { Apply(Apply), Undo(Undo) }
#[derive(Clone,Debug,Deserialize,Serialize)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
struct Apply { command_id:String,items:Vec<Change> }
#[derive(Clone,Debug,Deserialize,Serialize)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
struct Undo { command_id:String,original_command_id:String }
impl Intent {
    fn id(&self)->&str { match self { Self::Apply(p)=>&p.command_id,Self::Undo(p)=>&p.command_id } }
    fn rpc(&self)->&'static str { match self { Self::Apply(_)=>"resultAnnotationsApply",Self::Undo(_)=>"resultAnnotationsUndo" } }
    fn validate(&self,last:Option<&Receipt>)->Result<()> {
        require(guid(self.id()),"待确认标记的批次标识无效")?;
        match self {
            Self::Apply(request)=>{
                require((1..=EDIT_LIMIT).contains(&request.items.len())&&request.items.windows(2).all(|pair|pair[0].key<pair[1].key)&&
                    request.items.iter().all(|i|valid_key(&i.key)&&i.key.job_id==request.items[0].key.job_id&&
                        is_hash(&i.source_identity)&&i.expected_revision<i64::MAX as u64),"待确认标记的观察身份无效")?;
                let units=request.items.iter().try_fold(0,|sum,i|->Result<usize>{Ok(sum+note_units(&i.note)?)})?;
                require(units<=BATCH_NOTE_LIMIT,"本批备注总长度超过 65536 个 UTF-16 单元，请减少选择")
            }
            Self::Undo(request)=>require(last.is_some_and(|prior|prior.undo_of.is_none()&&prior.command_id==request.original_command_id&&
                prior.items.iter().all(|v|v.revision<i64::MAX as u64))&&request.original_command_id!=request.command_id,"待撤销批次的原始回执不一致"),
        }
    }
    fn accept(&self,receipt:&Receipt,last:Option<&Receipt>)->Result<()> {
        self.validate(last)?;
        receipt.validate()?;
        require(receipt.command_id==self.id(),"标记回执关联到其他批次")?;
        let matches=match self {
            Self::Apply(request)=>receipt.undo_of.is_none()&&request.items.len()==receipt.items.len()&&
                request.items.iter().zip(&receipt.items).all(|(a,b)|a.key==b.key&&a.source_identity==b.source_identity&&a.expected_revision+1==b.revision),
            Self::Undo(request)=>{
                let prior=last.ok_or("缺少原标记回执")?;
                receipt.undo_of.as_ref()==Some(&request.original_command_id)&&prior.items.len()==receipt.items.len()&&
                    prior.items.iter().zip(&receipt.items).all(|(a,b)|a.key==b.key&&a.source_identity==b.source_identity&&a.revision+1==b.revision)
            }
        };
        require(matches,"标记回执的身份或修订与原意图不符")
    }
}

#[derive(Deserialize,Serialize)]
#[serde(deny_unknown_fields)]
struct Record { version:u8,pending:Option<Intent>,last:Option<Receipt> }
struct Journal { parent:DirectoryBinding,target:PathBuf,original:Option<Vec<u8>>,record:Record }
fn read_journal(path:&Path)->Result<Option<Vec<u8>>> {
    let file=match OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(path){
        Ok(file)=>file,Err(error) if error.kind()==io::ErrorKind::NotFound=>return Ok(None),Err(error)=>return Err(error.into())
    };
    let meta=file.metadata()?;
    require(meta.is_file()&&meta.file_attributes()&(0x400|0x1000|0x00400000)==0&&(1..=JOURNAL_LIMIT).contains(&meta.len()),"标记准备文件不是有效的本地文件")?;
    let mut bytes=Vec::new();
    file.take(JOURNAL_LIMIT+1).read_to_end(&mut bytes)?;
    require(bytes.len() as u64==meta.len(),"标记准备文件读取不完整")?;
    Ok(Some(bytes))
}
impl Journal {
    fn open(data:&Path)->Result<Self> {
        let parent=DirectoryBinding::open(data)?;
        let target=parent.path.join(FILE);
        let original=read_journal(&target)?;
        let record:Record=if let Some(bytes)=&original { serde_json::from_slice(bytes)? } else { Record{version:1,last:None,pending:None} };
        require(record.version==1,"标记准备文件版本不支持")?;
        if let Some(last)=&record.last { last.validate()?; }
        if let Some(pending)=&record.pending { pending.validate(record.last.as_ref())?; }
        Ok(Self{parent,target,original,record})
    }
    fn persist(&mut self)->Result<()> {
        let bytes=serde_json::to_vec(&self.record)?;
        require(bytes.len() as u64<=JOURNAL_LIMIT,"标记准备记录过大")?;
        let temp=self.parent.path.join(format!(".native-annotation-{}.tmp",new_guid()?));
        write_setting(&self.target,temp,&bytes,self.original.is_some(),||{
            require(read_journal(&self.target)?==self.original,"标记操作记录已变化，请重新打开")
        })?;
        self.original=Some(bytes);
        Ok(())
    }
    fn prepare(&mut self,intent:Intent)->Result<()> {
        require(self.record.pending.is_none(),"请先核对上次标记操作")?;
        intent.validate(self.record.last.as_ref())?;
        self.record.pending=Some(intent);
        self.persist()
    }
    fn settle(&mut self,mut call:impl FnMut(&str,Value)->Result<Value>,read_only:bool,fresh:bool)->Result<(String,Option<Receipt>)> {
        let pending=self.record.pending.as_ref().ok_or("当前没有待确认的标记操作")?;
        let payload=serde_json::to_value(pending)?;
        let reply=if read_only {
            let response=call("confirmResultAnnotation",payload)?;
            require(response["commandId"]==pending.id()&&response.get("receipt").is_some(),"标记回执查询身份不一致")?;
            if response["receipt"].is_null(){return Ok(("暂未取得原命令回执。可以继续核对，或按同一命令重试。".into(),None));}
            response["receipt"].clone()
        }else{
            match call(pending.rpc(),payload) {
                Ok(receipt)=>receipt,
                Err(error) if fresh&&error.is::<AnnotationConflict>()=>{
                    self.record.pending=None;
                    self.persist()?;
                    return Err("所选观察或标记已变化，请重新读取后再修改。".into());
                }
                Err(error)=>return Err(error),
            }
        };
        let receipt:Receipt=serde_json::from_value(reply)?;
        pending.accept(&receipt,self.record.last.as_ref())?;
        let undone=receipt.undo_of.is_some();
        self.record.pending=None;
        self.record.last=if undone{None}else{Some(receipt.clone())};
        self.persist()?;
        Ok(((if undone{"已撤销原标记批次。"}else{"已确认保存处理标记。"}).into(),Some(receipt)))
    }
}

pub(super) enum Action { Open { recovery: bool },Refresh,Save(i32,bool,String),Undo,Confirm,Retry }

pub(super) fn was_used(data: &Path) -> Result<bool> {
    let fields = super::desktop_preferences::load(data)?;
    if let Some(value) = fields.get(USED) {
        return value.as_bool().ok_or_else(|| "标记显示设置无效，原设置已保留。".into());
    }
    // Older Rust profiles recorded use when the first change reached their journal.
    let journal = Journal::open(data)?;
    if journal.original.is_some() { return Ok(true); }
    let path = journal.parent.path.join("result-annotation-display.json");
    let Some(bytes) = super::condition_settings::read_bounded(&path, 4096)? else { return Ok(false); };
    let legacy = super::report_transfer::parse(&bytes)?;
    require(legacy["format"] == 1, "旧版标记显示设置格式无效")?;
    legacy["settings"]["used"].as_bool().ok_or_else(|| "旧版标记显示设置无效".into())
}

fn remember_use(data: &Path) -> Result<()> {
    super::desktop_preferences::update(data, |fields| {
        match fields.get(USED) {
            Some(Value::Bool(true)) => return Ok(false),
            None | Some(Value::Bool(false)) => (),
            Some(_) => return Err("标记显示设置无效，原设置已保留。".into()),
        }
        fields.insert(USED.into(), Value::Bool(true));
        Ok(true)
    })
}

#[derive(Default)]
pub(super) struct Editor { job:Option<String>,targets:Vec<Target>,entries:Vec<Entry>,last_confirmed:Option<String> }
impl Editor {
    pub fn set_targets(&mut self,job:Option<String>,targets:Vec<Target>){
        self.job=job;self.targets=targets;self.entries.clear();self.last_confirmed=None;
    }
    fn receipt<'a>(&self,record:&'a Record)->Option<&'a Receipt> {
        record.last.as_ref().filter(|r|self.last_confirmed.as_deref()==Some(r.command_id.as_str()) &&
            self.job.as_ref().is_some_and(|job|job==&r.items[0].key.job_id))
    }
    fn reload(&mut self,peer:&mut Peer,root:&Path,cancel:&AtomicBool)->Result<()> {
        self.entries.clear();
        let mut boundary=None;
        self.entries=read(&self.targets,&mut boundary,|request|peer.call_result_annotation("resultAnnotationsRead",request,cancel))?;
        if !super::preview_entry::enabled(){
            let items=self.entries.iter().map(|entry|Ok(json!({"key":entry.key,"mark":entry.mark(),"revision":entry.revision(),
                "sourceIdentity":entry.source_identity,"noteSha256":super::package_entry::sha256(entry.note().as_bytes(),entry.note().len() as u64)?})))
                .collect::<Result<Vec<_>>>()?;
            let _=evidence(root,"annotation-page-loaded",&json!({"jobId":self.job,"boundary":boundary,"items":items}));
        }
        Ok(())
    }
    fn apply(&self,index:i32,replace:bool,note:&str)->Result<Intent> {
        require(!self.entries.is_empty(),"请先选择并读取要修改的结果")?;
        let mark=Mark::from_editor(index)?;
        require(mark.is_some()||replace,"请选择要修改的标记或备注")?;
        if replace{note_units(note)?;}
        let mut items=self.entries.iter().map(|entry|Change{
            key:entry.key.clone(),source_identity:entry.source_identity.clone(),expected_revision:entry.revision(),
            mark:mark.unwrap_or_else(||entry.mark()),note:(if replace{note}else{entry.note()}).to_owned(),
        }).collect::<Vec<_>>();
        items.sort_by(|a,b|a.key.cmp(&b.key));
        Ok(Intent::Apply(Apply{command_id:command_id()?,items}))
    }
    pub fn run(&mut self,action:Action,peer:&mut Peer,data:&Path,root:&Path,weak:&slint::Weak<SearchWindow>,cancel:&AtomicBool){
        let opening=matches!(action,Action::Open{..});
        let saving=matches!(action,Action::Save(..));
        let mut reset=opening;
        let outcome=(||->Result<String>{
            let mut journal=Journal::open(data)?;
            if matches!(action,Action::Open{..}|Action::Refresh){
                self.last_confirmed=None;
                let message=if journal.record.pending.is_some() {
                    require(opening,"请先查询原批回执或按同一批次重试。")?;
                    self.targets=recovery_targets(&journal.record);
                    self.job=self.targets.first().map(|target|target.key.job_id.clone());
                    "有一批标记待确认；尚未重复提交。"
                }else{
                    require(!self.targets.is_empty(),"未找到待确认标记，请先选择结果。")?;
                    self.reload(peer,root,cancel)?;
                    "已读取这些扫描记录的标记；未重新检查源文件当前内容。"
                };
                if opening {
                    if let Err(error) = remember_use(data) { return Ok(format!("{message} 无法保存标记显示设置：{error}")); }
                }
                return Ok(message.into());
            }
            let call=|command:&str,payload|peer.call_result_annotation(command,payload,cancel);
            let (message,receipt)=match action{
                Action::Save(index,replace,note)=>{
                    journal.prepare(self.apply(index,replace,&note)?)?;
                    journal.settle(call,false,true)?
                }
                Action::Undo=>{
                    let original=self.receipt(&journal.record).ok_or("当前任务没有可撤销的已确认标记批次")?;
                    journal.prepare(Intent::Undo(Undo{command_id:command_id()?,original_command_id:original.command_id.clone()}))?;
                    journal.settle(call,false,true)?
                }
                Action::Confirm=>journal.settle(call,true,false)?,
                Action::Retry=>journal.settle(call,false,false)?,
                _=>unreachable!()
            };
            if journal.record.pending.is_none(){
                reset=true;
                self.last_confirmed=receipt.as_ref().filter(|receipt|receipt.undo_of.is_none()).map(|receipt|receipt.command_id.clone());
                let _=evidence(root,"annotation-operation-confirmed",&json!({"receipt":receipt,"message":message}));
                if let Err(error)=self.reload(peer,root,cancel){return Ok(format!("{message} 读取更新后的标记失败：{error}"));}
            }
            Ok(message)
        })();
        let journal=Journal::open(data);
        let pending=journal.as_ref().is_ok_and(|j|j.record.pending.is_some());
        let can_undo=journal.as_ref().is_ok_and(|j|!pending&&self.receipt(&j.record).is_some());
        let message=match outcome{
            Ok(value)=>value,
            Err(error)=>{
                if !pending&&error.to_string().starts_with("所选观察或标记已变化"){self.entries.clear();}
                let message=format!("处理标记操作未完成：{error}");
                let _=evidence(root,"annotation-operation-unsettled",&json!({"pending":pending,"reason":message}));
                message
            }
        };
        let can_reload=journal.is_ok()&&!pending&&!self.targets.is_empty();
        let can_save=journal.is_ok()&&!pending&&!self.entries.is_empty();
        let rows=self.targets.iter().enumerate().map(|(index,target)|{
            let entry=self.entries.get(index);
            let intent=journal.as_ref().ok().and_then(|j| j.record.pending.as_ref());
            let proposed = match intent { Some(Intent::Apply(request))=>request.items.iter().find(|change|change.key==target.key), _=>None };
            let note=proposed.map(|change|change.note.as_str()).or_else(||entry.map(Entry::note)).unwrap_or_default();
            let mark=if let Some(change)=proposed{format!("待确认：{}",change.mark.label())}
                else if matches!(intent,Some(Intent::Undo(_))){"撤销待确认".into()}
                else{entry.map(Entry::label).unwrap_or("尚未读取").into()};
            let revision=if let Some(change)=proposed{format!("基于 {}",change.expected_revision)}
                else{entry.map(|entry|entry.revision().to_string()).unwrap_or_else(||"未知".into())};
            ResultAnnotationRow{key:target.key.item_id.as_str().into(),label:target.name.as_str().into(),
                summary:note.replace(['\r','\n']," ").chars().take(150).collect::<String>().into(),note:note.into(),
                mark:mark.into(),revision:revision.into()}
        }).collect::<Vec<_>>();
        let scope=self.job.as_ref().map_or(String::new(),|job|format!(
            "固定 {} 个项目，包含打开窗口时已选择的其他页项目；之后切换选择不会改变本批。任务：{job}",rows.len()));
        let message=journal.as_ref().ok().and_then(|j|j.record.pending.as_ref()).map_or_else(||message.clone(),|intent|format!("{message}\n原批次：{}",intent.id()));
        let recovery=recovery_notice(&journal);
        post(weak,move|ui|{
            ui.set_annotation_pending(pending);ui.set_annotation_recovery(recovery.into());
            ui.invoke_render_annotation(ModelRc::new(VecModel::from(rows)),scope.into(),message.into(),
                can_save,can_reload,can_undo,pending,reset||(saving&&pending));
        });
    }
}

fn recovery_targets(record:&Record)->Vec<Target>{
    let fixed = match &record.pending {
        Some(Intent::Apply(request))=>request.items.iter().map(|v|(&v.key,&v.source_identity)).collect::<Vec<_>>(),
        Some(Intent::Undo(_))=>record.last.iter().flat_map(|receipt|&receipt.items).map(|v|(&v.key,&v.source_identity)).collect(),
        None=>return Vec::new(),
    };
    fixed.into_iter().map(|(key,identity)|Target{key:key.clone(),hash:None,identity:Some(identity.clone()),
        name:format!("历史项目标识 {}",key.item_id),recovered:true}).collect()
}

fn recovery_notice(journal:&Result<Journal>)->String{
    match journal {
        Ok(journal) if journal.record.pending.is_some()=>"有一批标记待确认；尚未重复提交。".into(),
        Ok(_)=>String::new(),
        Err(error)=>format!("无法读取标记准备记录：{error}"),
    }
}

pub(super) fn publish_recovery(data:&Path,weak:&slint::Weak<SearchWindow>){
    let journal=Journal::open(data);
    let pending=journal.as_ref().is_ok_and(|journal|journal.record.pending.is_some());
    let notice=recovery_notice(&journal);
    post(weak,move|ui|{ui.set_annotation_pending(pending);ui.set_annotation_recovery(notice.into());});
}

pub(super) fn publish_error(weak:&slint::Weak<SearchWindow>,message:String){
    post(weak,move|ui|ui.invoke_render_annotation(ModelRc::default(),"".into(),message.into(),false,false,false,false,false));
}

struct DialogSession {
    owner:slint::Weak<SearchWindow>,
    dialog:slint::Weak<ResultAnnotationWindow>,
    sender:SyncSender<Command>,
    current:RefCell<Option<Arc<AtomicBool>>>,
    origin:Cell<i32>,
}

impl DialogSession {
    fn submit(&self,owner:&SearchWindow,dialog:&ResultAnnotationWindow,action:Action){
        let cancel=Arc::new(AtomicBool::new(false));
        super::submit(owner,&self.sender,Command::Annotate(action,owner.get_page_revision().into(),cancel.clone()));
        if owner.get_busy(){
            self.current.replace(Some(cancel));
            dialog.set_working(true);
        }else{
            dialog.set_notice("暂时无法开始标记操作，请关闭后重新打开。".into());
        }
    }

    fn stop(&self,dialog:&ResultAnnotationWindow){
        if let Some(cancel)=self.current.borrow().as_ref(){
            cancel.store(true,Ordering::Release);
            dialog.set_notice("正在停止等待，已提交或待确认的批次会保留。".into());
        }
    }

    fn finish(&self,owner:&SearchWindow,dialog:&ResultAnnotationWindow){
        dialog.set_closing(false);
        desktop_shell::hide_owned_window(owner,dialog.window());
        owner.set_owned_dialog_open(false);
        owner.invoke_restore_annotation_focus(self.origin.get());
        super::finish_deferred_session_notice(owner);
    }

    fn ask_discard(self:&Rc<Self>,reload:bool){
        let Some(dialog)=self.dialog.upgrade() else{return};
        if dialog.get_asking(){return;}
        dialog.set_asking(true);
        let session=self.clone();
        slint::Timer::single_shot(Duration::ZERO,move||{
            let (Some(owner),Some(dialog))=(session.owner.upgrade(),session.dialog.upgrade()) else{return};
            let answer=desktop_shell::confirm_owned(dialog.window(),"关闭标记与备注",
                "输入的标记或备注还没有提交。放弃这些输入并关闭吗？已提交或待确认的批次会保留。",false);
            dialog.set_asking(false);
            match answer{
                Ok(true)=>{
                    dialog.invoke_reset_draft();
                    if reload{session.submit(&owner,&dialog,Action::Refresh);}else{session.finish(&owner,&dialog);}
                }
                Err(error)=>dialog.set_notice(error.to_string().into()),
                _=>{}
            }
        });
    }

    fn dismiss(self:&Rc<Self>){
        let (Some(owner),Some(dialog))=(self.owner.upgrade(),self.dialog.upgrade()) else{return};
        if !dialog.window().is_visible() || dialog.get_asking() || dialog.get_closing(){return;}
        if dialog.get_working(){
            dialog.set_closing(true);
            self.stop(&dialog);
        }else if dialog.get_dirty()&&!dialog.get_pending(){self.ask_discard(false);}
        else{self.finish(&owner,&dialog);}
    }
}

pub(super) fn wire(owner:&SearchWindow,dialog:&ResultAnnotationWindow,sender:&SyncSender<Command>){
    let _=dialog.window().has_winit_window();
    desktop_shell::track_window_icons(dialog.window());
    let session=Rc::new(DialogSession{owner:owner.as_weak(),dialog:dialog.as_weak(),sender:sender.clone(),
        current:RefCell::new(None),origin:Cell::new(0)});
    let note_editor = dialog.as_weak();
    dialog.on_edit_note(move |previous, proposed| {
        let Some(dialog) = note_editor.upgrade() else { return };
        if let Some((limited, caret)) = limit_text_edit(&previous, &proposed, NOTE_LIMIT) {
            dialog.invoke_accept_note(limited.into(), caret);
        } else {
            dialog.invoke_accept_note(proposed, -1);
        }
    });
    let view=session.clone();
    owner.on_annotations(move|origin|{
        let (Some(owner),Some(dialog))=(view.owner.upgrade(),view.dialog.upgrade()) else{return};
        if owner.get_owned_dialog_open()||owner.get_busy()||owner.get_exit_pending()||owner.get_exit_preparing()||!owner.get_ready(){return;}
        let recovery=origin==2||owner.get_annotation_pending();
        if !recovery&&!(1..=EDIT_LIMIT as i32).contains(&owner.get_selected_count()){return;}
        if origin==1 && (owner.get_result_menu_target().is_empty()||owner.get_result_menu_revision()!=owner.get_page_revision()){return;}
        view.origin.set(origin);
        dialog.set_ui_font(owner.get_ui_font());dialog.set_dark(owner.get_dark());
        dialog.set_rows(ModelRc::default());dialog.set_scope("".into());dialog.set_notice("正在读取所选记录…".into());
        dialog.set_can_save(false);dialog.set_can_undo(false);dialog.set_can_reload(false);dialog.set_pending(false);
        dialog.window().set_size(LogicalSize::new(824.,641.));
        owner.set_owned_dialog_open(true);
        if let Err(error)=desktop_shell::show_owned_window(&owner,dialog.window()){
            owner.set_owned_dialog_open(false);owner.set_status(error.to_string().into());return;
        }
        dialog.invoke_initialize();
        view.submit(&owner,&dialog,Action::Open{recovery});
    });

    let view=session.clone();
    owner.on_render_annotation(move|rows,scope,message,can_save,can_reload,can_undo,pending,reset|{
        let Some(dialog)=view.dialog.upgrade() else{return};
        let selected=dialog.get_selected_key();
        let index=rows.iter().position(|row|row.key==selected).unwrap_or(0);
        dialog.set_rows(rows);dialog.invoke_restore_row(index as i32);dialog.set_scope(scope);dialog.set_notice(message);
        dialog.set_can_save(can_save);dialog.set_can_reload(can_reload);dialog.set_can_undo(can_undo);dialog.set_pending(pending);
        if reset{dialog.invoke_reset_draft();}
        view.current.replace(None);
        dialog.set_working(false);
        if dialog.get_closing(){dialog.set_closing(false);view.dismiss();}
    });

    let view=session.clone();
    dialog.on_action(move|action|{
        let (Some(owner),Some(dialog))=(view.owner.upgrade(),view.dialog.upgrade()) else{return};
        if action==6 && dialog.get_working(){view.stop(&dialog);return;}
        if owner.get_busy()||dialog.get_working()||dialog.get_asking()||dialog.get_closing(){return;}
        let command=match action{
            1 if dialog.get_can_reload()=>{
                if dialog.get_dirty(){view.ask_discard(true);return;}
                Action::Refresh
            }
            2 if dialog.get_can_save()=>Action::Save(dialog.get_mark_choice(),dialog.get_replace_note(),dialog.get_draft().into()),
            3 if dialog.get_can_undo()=>Action::Undo,
            4 if dialog.get_pending()=>Action::Confirm,
            5 if dialog.get_pending()=>Action::Retry,
            _=>return,
        };
        view.submit(&owner,&dialog,command);
    });

    let view=session.clone();
    dialog.on_dismiss(move||view.dismiss());
    dialog.window().on_close_requested(move||{session.dismiss();CloseRequestResponse::KeepWindowShown});
}

#[cfg(test)]
mod tests{
    use super::*;
    use std::fs;

    #[test]
    fn annotation_visibility_preserves_existing_profiles_and_rejects_a_damaged_flag() {
        let data = std::env::current_dir().unwrap().join(format!(".annotation-used-{}", new_guid().unwrap()));
        fs::create_dir(&data).unwrap();
        let data = DirectoryBinding::open(&data).unwrap().path;
        let legacy = data.join("result-annotation-display.json");
        let preferences = data.join("desktop-preferences.json");
        assert!(!was_used(&data).unwrap());
        fs::write(&legacy, br#"{"format":1,"settings":{"used":true}}"#).unwrap();
        assert!(was_used(&data).unwrap());
        fs::write(&legacy, br#"{"format":1,"settings":{"used":false}}"#).unwrap();
        assert!(!was_used(&data).unwrap());
        Journal::open(&data).unwrap().persist().unwrap();
        assert!(was_used(&data).unwrap());

        fs::write(&preferences, br#"{"appearanceMode":2}"#).unwrap();
        remember_use(&data).unwrap();
        assert!(was_used(&data).unwrap());
        assert_eq!(super::super::desktop_preferences::load(&data).unwrap()["appearanceMode"], 2);
        let damaged = br#"{"appearanceMode":2,"resultAnnotationsUsed":"unknown"}"#;
        fs::write(&preferences, damaged).unwrap();
        assert!(remember_use(&data).is_err());
        assert!(was_used(&data).is_err());
        assert_eq!(fs::read(&preferences).unwrap(), damaged);
        fs::remove_dir_all(&data).unwrap();
    }

    #[test]
    fn overlong_paste_preserves_existing_suffix_and_complete_characters() {
        let previous = format!("{}尾", "a".repeat(NOTE_LIMIT - 4));
        let proposed = format!("{}✨😀Z尾", "a".repeat(NOTE_LIMIT - 4));
        let (limited, caret) = limit_text_edit(&previous, &proposed, NOTE_LIMIT).unwrap();
        assert_eq!(note_units(&limited).unwrap(), NOTE_LIMIT);
        assert!(limited.ends_with("✨😀尾"));
        assert_eq!(&limited[caret as usize..], "尾");

        let (limited, caret) = limit_text_edit("", &format!("{}😀", "a".repeat(NOTE_LIMIT - 1)), NOTE_LIMIT).unwrap();
        assert_eq!(limited.len(), NOTE_LIMIT - 1);
        assert_eq!(caret as usize, limited.len());

        assert_eq!(limit_text_edit("01", "02341", 3), Some(("021".into(), 2)));
        assert_eq!(limit_text_edit("", "1000", 3), Some(("100".into(), 3)));
        assert_eq!(limit_text_edit("", "101", 3), None);
    }

    fn target(index:u64)->Target {
        Target{key:Key{job_id:"job".into(),item_id:format!("result-{index:03}"),sequence:index},
            hash:Some("A".repeat(64)),identity:Some("B".repeat(64)),name:"fixture.txt".into(),recovered:false}
    }

    #[test]
    fn result_column_text_preserves_recorded_meaning_and_utf16_boundary() {
        let target=target(1);
        let mut entry=Entry { key:target.key.clone(), source_identity:"B".repeat(64),
            source_hash:target.hash.clone(), annotation:None };
        assert_eq!(entry.column_cells(false).mark,"未标记");
        assert_eq!(ColumnCells::loading().mark,"读取中");
        assert_eq!(ColumnCells::unavailable("读取失败").mark,"未确认");
        let note=format!("{}😀\r\n尾", "甲".repeat(149));
        entry.annotation=Some(Snapshot { key:target.key,source_identity:"B".repeat(64),revision:3,mark:Mark::Reviewed,
            note:note.clone(),updated_at:"2026-12-11T00:00:00Z".into(),source_hash:target.hash });
        let cells=entry.column_cells(false);
        assert_eq!(cells.mark,"已查看");
        assert_eq!(cells.note,note);
        assert_eq!(cells.note_preview,format!("{}…","甲".repeat(149)));
        assert!(cells.hint.contains("修订 3"));
        assert!(entry.column_cells(true).hint.contains("缺少完整来源确认"));
        assert_eq!(note_preview("甲\r\n\t乙"),"甲   乙");
        assert_eq!(note_preview(&"甲".repeat(150)),"甲".repeat(150));
    }

    #[test]
    fn column_page_requires_matching_source_identity_before_showing_marks() {
        let row=json!({"jobId":"job","id":"item","sequence":1,"sourceHash":"A".repeat(64),"changedDuringRead":false});
        let page=json!({"page":{"items":[row]},"sources":["B".repeat(64)]});
        let mut boundary=None;
        let reply=|request:Value,identity:&str| json!({"boundary":5,"items":[{
            "key":request["items"][0],"sourceIdentity":identity,"sourceHash":"A".repeat(64),
            "annotation":{"key":request["items"][0],"sourceIdentity":identity,"sourceHash":"A".repeat(64),
                "revision":3,"mark":"Reviewed","note":"一\n二","updatedAt":"2026-12-11T00:00:00Z"}
        }]});
        let result=for_columns(page.clone(),&mut boundary,|request|Ok(reply(request,&"B".repeat(64)))).unwrap();
        assert_eq!(boundary,Some(5));
        assert_eq!(result[0].0,"item");
        assert_eq!(result[0].1.mark,"已查看");
        assert_eq!(result[0].1.note_preview,"一 二");
        assert!(for_columns(page,&mut None,|request|Ok(reply(request,&"C".repeat(64)))).is_err());
    }

    #[test]
    fn annotation_reads_freeze_one_boundary_before_emitting_rows(){
        let items=(1..=33).map(target).collect::<Vec<_>>();
        let mut boundary=None;
        let mut calls=0;
        let result=read(&items,&mut boundary,|request|{
            let keys=request["items"].as_array().unwrap();
            calls+=1;
            if calls==1{assert_eq!(keys.len(),32);assert!(request.get("boundary").is_none());}
            else{assert_eq!(keys.len(),1);assert_eq!(request["boundary"],17);}
            Ok(json!({"boundary":17,"items":keys.iter().map(|key|json!({"key":key,
                "sourceIdentity":if calls==1{"B".repeat(64)}else{"C".repeat(64)},"sourceHash":"A".repeat(64),"annotation":null})).collect::<Vec<_>>()}))
        });
        assert_eq!(calls,2);
        assert!(result.is_err());
    }

    #[test]
    fn interrupted_annotation_keeps_exact_intent_and_resolves_once_after_reopen(){
        let data=std::env::current_dir().unwrap().join(format!(".annotation-check-{}",new_guid().unwrap()));
        fs::create_dir(&data).unwrap();
        let data=DirectoryBinding::open(&data).unwrap().path;
        let key=target(1).key;
        let intent=Intent::Apply(Apply{command_id:command_id().unwrap(),items:vec![Change{key:key.clone(),
            source_identity:"B".repeat(64),expected_revision:0,mark:Mark::Todo,note:"=备注 <x>\r\n😀".into()}]});
        let expected=serde_json::to_value(&intent).unwrap();
        let receipt=json!({"commandId":intent.id(),"requestHash":"C".repeat(64),"appliedAt":"2026-11-30T10:00:00+00:00",
            "items":[{"key":key,"sourceIdentity":"B".repeat(64),"revision":1}],"undoOf":null});
        {
            let mut journal=Journal::open(&data).unwrap();
            journal.prepare(intent).unwrap();
            assert!(journal.settle(|command,payload|{
                assert_eq!(command,"resultAnnotationsApply");assert_eq!(payload,expected);
                Err("lost after dispatch".into())
            },false,true).is_err());
        }
        {
            let mut journal=Journal::open(&data).unwrap();
            let (_,missing)=journal.settle(|command,payload|{
                assert_eq!(command,"confirmResultAnnotation");assert_eq!(payload,expected);
                Ok(json!({"commandId":expected["commandId"],"receipt":null}))
            },true,false).unwrap();
            assert!(missing.is_none()&&journal.record.pending.is_some());
            let (_,confirmed)=journal.settle(|command,payload|{
                assert_eq!(command,"confirmResultAnnotation");assert_eq!(payload,expected);
                Ok(json!({"commandId":expected["commandId"],"receipt":receipt}))
            },true,false).unwrap();
            assert!(confirmed.is_some());
        }
        let reopened=Journal::open(&data).unwrap();
        assert!(reopened.record.pending.is_none());
        assert_eq!(reopened.record.last.as_ref().unwrap().command_id,expected["commandId"]);
        drop(reopened);
        fs::remove_file(data.join(FILE)).unwrap();
        fs::remove_dir(data).unwrap();
    }
}
