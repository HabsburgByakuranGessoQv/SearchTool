
//! WPF pending-start.json is a recovery key, never a replayable request.
use crate::{Result,require,field,archive_open,profile_copy::DirectoryBinding,new_guid,result_export,Peer,
    SearchWindow,State,SearchInput,task_navigation::{self,Position},post,job_control::{Active,Phase}};
use serde::{Deserialize,Serialize};
use serde_json::{Value,json};
use std::{fs::{File,OpenOptions},io::{Read,ErrorKind},os::windows::fs::OpenOptionsExt,path::Path,time::{Instant,Duration}};
use slint::Weak;

const FILE:&str="pending-start.json";
const INVALID:&str="扫描准备记录无法读取，已保留原文件。请检查数据目录。";
const CHANGED:&str="扫描准备记录与本次操作不一致，已保留记录。";
#[derive(Clone,Debug,PartialEq,Eq,Serialize,Deserialize)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
struct Record {command_id:String,cancel_requested:bool}
fn parse(bytes:&[u8])->Result<Record>{
    require(bytes.len()<=1024,INVALID)?;
    let record:Record=serde_json::from_slice(bytes).map_err(|_|INVALID)?;
    require(!record.command_id.trim().is_empty() && record.command_id.encode_utf16().count()<=128,INVALID)?;
    Ok(record)
}
fn read(file:&File)->Result<(Record,archive_open::Identity)>{
    let stamp=archive_open::observe(file,true)?;
    let mut bytes=vec![];file.take(1025).read_to_end(&mut bytes)?;
    require(archive_open::observe(file,true)?==stamp,CHANGED)?;
    Ok((parse(&bytes)?,stamp))
}
fn load(data:&Path)->Result<Option<(Record,archive_open::Identity)>>{
    let _parent=DirectoryBinding::open(data)?;
    match OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(data.join(FILE)){
        Ok(file)=>Ok(Some(read(&file)?)),
        Err(e) if e.kind()==ErrorKind::NotFound=>Ok(None),Err(e)=>Err(e.into()),
    }
}
fn write(data:&Path,value:&Record,prior:Option<(Record,archive_open::Identity)>)->Result<()>{
    let _parent=DirectoryBinding::open(data)?;
    require(prior.as_ref().is_none_or(|(old,_)|old.command_id==value.command_id && (!old.cancel_requested || value.cancel_requested)),CHANGED)?;
    let bytes=serde_json::to_vec(value)?;
    require(parse(&bytes)?==*value,INVALID)?;
    result_export::write_setting(&data.join(FILE),data.join(format!("{FILE}.{}.tmp",new_guid()?)),&bytes,prior.is_some(),
        ||require(load(data)?==prior,CHANGED))?;
    require(load(data)?.is_some_and(|(actual,_)|actual==*value),CHANGED)
}
#[derive(Default)]
pub(super) struct Pending {
    record:Option<Record>,failure:Option<String>,expected:Option<Value>,accepted:Option<String>,
}
impl Pending {
    pub fn blocked(&self)->bool{self.record.is_some() || self.failure.is_some()}
    pub fn reload(&mut self,data:&Path){
        match load(data){
            Ok(value)=>{
                let current=value.map(|v|v.0);
                if self.record.as_ref().is_some_and(|old|current.as_ref().is_none_or(|r|r.command_id!=old.command_id || (old.cancel_requested && !r.cancel_requested))){
                    self.failure=Some(CHANGED.into());return;
                }
                if current.is_none() && self.failure.is_some(){
                    self.failure=Some("未找到原记录，仍不能开始新扫描。".into());return;
                }
                self.record=current;self.failure=None;
            }
            Err(e)=>self.failure=Some(format!("{INVALID} {e}")),
        }
    }
    pub fn publish(&self,weak:&Weak<SearchWindow>){
        let failed=self.failure.is_some();
        let key=self.record.as_ref().map(|r|r.command_id.clone()).unwrap_or_default();
        let notice=self.failure.clone().unwrap_or_else(||match &self.record {
            Some(r) if r.cancel_requested=>"已请求取消，尚未确认。请核对原操作状态。".into(),
            Some(_)=>"尚未确认是否已开始查找，请确认状态或取消本次准备。".into(),
            None=>String::new(),
        });
        post(weak,move|ui|{
            ui.set_start_preparing(false);ui.set_start_cancelling(false);
            ui.on_interrupt_start(||{});
            ui.set_start_pending_key(key.into());ui.set_start_record_error(failed);
            ui.set_start_pending_notice(notice.into());
        });
    }
    pub fn begin(&mut self,data:&Path,key:&str,request:&Value)->Result<()>{
        require(!self.blocked(),"还有一次扫描尚未确认，请先确认状态。")?;
        let value=Record{command_id:key.into(),cancel_requested:false};
        if let Err(error)=write(data,&value,None){
            self.reload(data);return Err(error);
        }
        self.record=Some(value);self.expected=Some(request.clone());Ok(())
    }
    pub fn submitted(&mut self,request:&Value){self.expected=Some(request.clone());}
    pub fn cancel(&mut self,data:&Path)->Result<()>{
        let record=self.record.as_ref().ok_or(CHANGED)?;
        let prior=load(data)?.ok_or(CHANGED)?;
        require(prior.0==*record,CHANGED)?;
        if record.cancel_requested{return Ok(());}
        let changed=Record{command_id:record.command_id.clone(),cancel_requested:true};
        write(data,&changed,Some(prior))?;self.record=Some(changed);Ok(())
    }
    pub fn clear(&mut self,data:&Path,key:&str)->Result<()>{
        let record=self.record.as_ref().ok_or(CHANGED)?;
        require(record.command_id==key,CHANGED)?;
        let _parent=DirectoryBinding::open(data)?;
        let file=OpenOptions::new().access_mode(0x80010080).share_mode(0).custom_flags(0x00200000).open(data.join(FILE))?;
        require(read(&file)?.0==*record,CHANGED)?;
        archive_open::remove_owned(&file)?;
        *self=Self::default();Ok(())
    }
    fn receipt(&self,value:&Value)->Result<Option<String>>{
        let record=self.record.as_ref().ok_or(CHANGED)?;
        require(value["commandId"]==record.command_id,CHANGED)?;
        match field(value,"state")?{
            "Accepted"=>{
                let job=field(value,"jobId")?;
                require(!job.trim().is_empty() && job.encode_utf16().count()<=256 &&
                    self.accepted.as_deref().is_none_or(|old|old==job),CHANGED)?;
                Ok(Some(job.to_owned()))
            }
            "Preparing"|"Cancelling"|"Unknown"|"Cancelled" if value["jobId"].is_null()=>Ok(None),
            _=>Err(CHANGED.into())
        }
    }
    pub(super) fn resolve(&mut self,peer:&mut Peer,data:&Path,key:&str,cancel:bool)->Result<Option<Value>>{
        require(self.failure.is_none() && self.record.as_ref().is_some_and(|r|r.command_id==key),CHANGED)?;
        if cancel {self.cancel(data)?;}
        let record=self.record.as_ref().ok_or(CHANGED)?;
        require(load(data)?.is_some_and(|v|v.0==*record),CHANGED)?;
        let deadline=Instant::now()+Duration::from_secs(4);
        let mut sent=cancel;
        let mut op=if cancel {"cancelStart"}else{"startReceipt"};
        loop{
            let reply=peer.start_control(op,json!({"commandId":key}),deadline)?;
            if let Some(id)=self.receipt(&reply)?{
                self.accepted=Some(id.clone());
                let mut job=peer.start_control("status",json!({"jobId":id}),deadline)?;
                require(job["id"]==id && job["commandId"]==key && job["request"]["roots"].as_array()
                    .is_some_and(|r|job["request"]["resultScope"].is_null() || r.is_empty()),CHANGED)?;
                let settings=crate::scan_execution::Settings::from_request(&job["request"])?;
                if let Some(expected)=&self.expected{
                    require(settings==crate::scan_execution::Settings::from_request(expected)? &&
                        expected["resultScope"]==job["request"]["resultScope"] &&
                        (expected["isRuleTrial"]==true)==(job["request"]["isRuleTrial"]==true),CHANGED)?;
                }
                let active=Active::start(&job,key,Instant::now())?;
                if record.cancel_requested && active.phase==Phase::Stopping{
                    return Err("扫描停止状态尚未确认。".into());
                }
                if record.cancel_requested && (!active.phase.terminal() || active.phase==Phase::RecoveryNeeded){
                    let started=field(&job,"started")?.to_owned();
                    job=peer.start_control("stopVerified",json!({"jobId":id,"started":started}),deadline)?;
                    require(job["id"]==id && job["commandId"]==key && job["started"]==started &&
                        matches!(Phase::parse(&job)?,Phase::Stopped|Phase::Completed|Phase::CompletedWithIssues|Phase::Failed),
                        "扫描停止状态尚未确认。")?;
                }
                require(Instant::now()<=deadline,"本次核对已超时，请再确认状态。")?;
                return Ok(Some(job));
            }
            match field(&reply,"state")?{
                "Cancelled"=>{self.clear(data,key)?;return Ok(None);}
                "Unknown"|"Preparing" if record.cancel_requested && !sent=>{op="cancelStart";sent=true;}
                "Cancelling" if Instant::now()<deadline=>{std::thread::sleep(Duration::from_millis(100));op="startReceipt";}
                _=>return Err("本次准备尚未确认，请稍后再确认状态。".into()),
            }
        }
    }
}

pub(super) fn execute(s:&mut State,peer:&mut Peer,data:&Path,root:&Path,policy:&crate::Policy,weak:&Weak<SearchWindow>,
    key:&str,cancel:bool,input:SearchInput,position:Position)->Result<()>{
    require(s.pending_start.blocked(),CHANGED)?;
    if s.pending_start.failure.is_some(){
        s.pending_start.reload(data);
        let notice=if s.pending_start.failure.is_some(){INVALID}else if s.pending_start.blocked(){
            "已重新读取准备记录，请确认状态。"
        }else{"未发现待确认准备记录，请核对条件后再开始查找。"};
        crate::status(weak,notice.into());
        return Ok(());
    }
    let Some(job)=s.pending_start.resolve(peer,data,key,cancel)? else{
        crate::status(weak,"已取消本次准备。".into());return Ok(());
    };
    let active=Active::start(&job,key,Instant::now())?;
    let started=field(&job,"started")?;
    let recovery=s.pending_start.expected.is_none();
    let was_cancelled=s.pending_start.record.as_ref().is_some_and(|r|r.cancel_requested);
    let settings=crate::scan_execution::Settings::from_request(&job["request"])?;
    let form=if recovery{
        let review=crate::history_tasks::Review::history(&active.id,started,job.clone())?;
        let form=crate::prepare_historical_task_form(&review,root,policy)?;
        let baseline=crate::baseline_task_form(&active.id,started,&form,&s.public_filters)?;
        Some((form,baseline))
    }else{None};
    let mut navigation=s.navigation.clone();
    navigation.commit(task_navigation::source(s,position),&active.id,started,None)?;
    navigation.describe_current(&job["request"]);
    let restore=recovery && s.job.is_none() && s.blanks.group().is_none() && s.previous_form.is_none() &&
        crate::blank_sessions::pristine(s,&input);
    let blank=if recovery {crate::blank_sessions::Book::prepare_leave(s,&input)?}else{None};
    s.pending_start.clear(data,key)?;
    if recovery {
        s.blanks.leave(blank)?;
        s.sessions.observe(&active.id,started,None);
    }else{
        if let Some((id,time))=s.job.as_deref().zip(s.job_started.as_deref()){s.task_edits.remove_matching(id,time);}
        if let Some((id,label))=s.blanks.group(){
            s.sessions.accept_blank(&active.id,started,id,label);s.blanks.consume();
        }else{s.sessions.observe(&active.id,started,s.job.as_deref().zip(s.job_started.as_deref()));}
    }
    let trial=active.trial;let issues=active.has_issues();
    s.select(active.id.clone(),trial,issues);
    s.navigation=navigation;
    s.known_sequence=active.sequence();
    s.job_started=Some(started.into());
    s.frozen_request=Some(job["request"].clone());
    s.park_active();s.active=Some(active);
    if let Some((form,baseline))=form{
        s.task_form_baseline=Some(baseline);
        if restore{
            let recovered=crate::install_saved_task_form(s,form);
            s.index.invalidate_query(weak);s.render_dynamic_locations(weak);
            crate::render_current_form(s,root,policy,weak,recovered,"已恢复原操作的有效条件。");
        }
    }
    if !job["request"]["resultScope"].is_null(){
        s.result_scope=Some(crate::result_scope::Snapshot::Sealed(job["request"]["resultScope"].clone()));
    }
    s.navigation.publish(s,weak);
    let _=crate::scan_execution::remember(data,settings);
    if !was_cancelled{let _=crate::recent_inputs::remember(data,&job["request"]);}
    post(weak,move|ui|{
        ui.set_section(0);ui.set_compact_pane(0);ui.set_scanning(true);
        crate::clear_result_display(&ui,trial,issues);
        ui.set_preview_note("已确认原操作，正在读取任务状态。".into());
    });
    crate::observe_job(peer,s,job,root,weak,None)?;
    crate::status(weak,if was_cancelled{"已确认原任务结束。".into()}else{"已确认原查找任务，未重复提交。".into()});
    Ok(())
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn strict_wire_and_receipts()->Result<()>{
        let good=br#"{"commandId":"key","cancelRequested":false}"#;
        let pending=Pending{record:Some(parse(good)?),..Default::default()};
        for bad in [r#"{"commandId":"key","cancelRequested":false,"more":null}"#,
            r#"{"commandId":"key","commandId":"other","cancelRequested":false}"#,
            r#"{"commandId":" ","cancelRequested":false}"#] {assert!(parse(bad.as_bytes()).is_err());}
        for (state,id) in [("Accepted",Value::Null),("Cancelled",json!("job")),("Preparing",json!("job")),("Alien",Value::Null)]{
            assert!(pending.receipt(&json!({"commandId":"key","state":state,"jobId":id})).is_err());
        }
        assert_eq!(pending.receipt(&json!({"commandId":"key","state":"Accepted","jobId":"job"}))?.as_deref(),Some("job"));
        Ok(())
    }
    #[test]
    fn restart_persists_cancel_and_refuses_wrong_owner()->Result<()>{
        let dir=std::path::PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").unwrap())
            .join(format!("pending-start-test-{}",new_guid()?));
        std::fs::create_dir(&dir)?;
        let mut pending=Pending::default();
        pending.begin(&dir,"key",&Value::Null)?;
        let mut second=Pending::default();
        assert!(second.begin(&dir,"another",&Value::Null).is_err());
        assert!(second.blocked());
        let submission=Submission{slot:Arc::new(Mutex::new(Slot::default())),stop:Arc::new(AtomicBool::new(false))};
        let writer=submission.slot.clone();
        let signal=submission.stop.clone();
        let path=dir.clone();
        writer.lock().unwrap().writer=Some(std::thread::spawn(move||{
            persist_cancel(&path,"key".to_owned(),&signal)
        }));
        assert!(submission.finish(&mut pending,&dir)?);
        assert!(writer.lock().unwrap().closed);
        assert!(pending.record.as_ref().unwrap().cancel_requested);
        pending.cancel(&dir)?;
        assert!(second.clear(&dir,"key").is_err());
        second.reload(&dir);
        assert!(second.record.as_ref().unwrap().cancel_requested);
        assert!(second.clear(&dir,"another").is_err());
        let stale=AtomicBool::new(false);
        assert!(persist_cancel(&dir,"other".into(),&stale).is_err());
        assert!(!stale.load(Ordering::Acquire));
        second.clear(&dir,"key")?;
        assert!(load(&dir)?.is_none());
        std::fs::remove_dir(dir)?;
        Ok(())
    }
}

use std::sync::{Arc,Mutex,atomic::{AtomicBool,Ordering}};

// Only the current button callback can install a writer. Closing the slot
// before observing the reply prevents a late click cancelling a later job.
type Writer=std::thread::JoinHandle<std::result::Result<(),String>>;
#[derive(Default)]
struct Slot { closed:bool, writer:Option<Writer> }
pub(super) struct Submission {
    slot:Arc<Mutex<Slot>>,
    pub stop:Arc<AtomicBool>,
}
fn persist_cancel(data:&Path,key:String,stop:&AtomicBool)->std::result::Result<(),String>{
    let mut pending=Pending{record:Some(Record{command_id:key,cancel_requested:false}),..Default::default()};
    pending.cancel(data).map_err(|e|e.to_string())?;
    stop.store(true,Ordering::Release);
    Ok(())
}
impl Submission{
    pub fn begin(data:&Path,key:&str,weak:&Weak<SearchWindow>)->Self{
        let slot=Arc::new(Mutex::new(Slot::default()));
        let stop=Arc::new(AtomicBool::new(false));
        let guard=Self{slot:slot.clone(),stop:stop.clone()};
        let data=data.to_owned();let key=key.to_owned();
        post(weak,move|ui|{
            use slint::ComponentHandle;
            if slot.lock().map_or(true,|s|s.closed){return;}
            let weak=ui.as_weak();
            ui.set_start_preparing(true);
            ui.on_interrupt_start(move||{
                let Some(ui)=weak.upgrade()else{return};
                let Ok(mut slot)=slot.lock()else{return};
                if slot.closed || slot.writer.is_some() || ui.get_exit_pending(){return;}
                let data=data.clone();let key=key.clone();let stop=stop.clone();
                match std::thread::Builder::new().name("save-start-cancellation".into()).spawn(move||{
                    persist_cancel(&data,key,&stop)
                }){
                    Ok(writer)=>{slot.writer=Some(writer);ui.set_start_cancelling(true);}
                    Err(e)=>ui.set_status(format!("无法提交取消请求：{e}").into()),
                }
            });
        });
        guard
    }
    fn close(&self)->Result<bool>{
        let writer={
            let mut slot=self.slot.lock().map_err(|_|CHANGED)?;
            slot.closed=true;slot.writer.take()
        };
        if let Some(writer)=writer{
            writer.join().map_err(|_|CHANGED)?.map_err(|e|format!("取消记录未能保存：{e}"))?;
        }
        Ok(self.stop.load(Ordering::Acquire))
    }
    pub fn finish(&self,pending:&mut Pending,data:&Path)->Result<bool>{
        let result=self.close();
        if !matches!(result,Ok(false)){pending.reload(data);}
        result
    }
}
impl Drop for Submission{
    fn drop(&mut self){let _=self.close();}
}
