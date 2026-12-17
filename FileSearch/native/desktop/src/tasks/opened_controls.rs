//! WPF v1.5 opened-task-controls.json. Record once, never replay a mutation.
use super::{Result, require, field, new_guid, job_control::Phase, result_export::Temporary,
    result_save_copy, profile_copy::DirectoryBinding, condition_settings::read_bounded};
use serde::{Deserialize,Serialize};
use std::{collections::HashSet,fs::{self,OpenOptions},io::Write,os::windows::fs::OpenOptionsExt,path::Path};

const FILE:&str="opened-task-controls.json";
const LIMIT:u64=65536;

#[derive(Debug,PartialEq,Eq,Clone,Copy,Deserialize,Serialize)]
enum Action { Pause, Resume, Recover }

impl Action {
    fn allowed(self,status:Phase)->bool {
        match self { Self::Pause=>status.can_pause(), Self::Resume=>status.can_resume(),
            Self::Recover=>matches!(status,Phase::Stopped|Phase::RecoveryNeeded|Phase::Failed) }
    }

    fn settles(self,status:Phase,direct:bool)->bool {
        use Phase::*;
        match self {
            Self::Pause=>matches!(status,Paused|Completed|CompletedWithIssues|Stopped|Failed) || direct && status==Pausing,
            Self::Resume=>matches!(status,Running|Completed|CompletedWithIssues|Stopped|Failed),
            Self::Recover=>matches!(status,Queued|Running|Pausing|Paused|Completed|CompletedWithIssues),
        }
    }
}

#[derive(Clone,Debug,PartialEq,Eq,Deserialize,Serialize)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
struct Pending { operation_id:String, job_id:String, started:String, action:Action }

#[derive(Deserialize,Serialize)]
#[serde(deny_unknown_fields)]
struct Document { format:u8, pending:Vec<Pending> }

fn guid(text:&str)->bool { text.len()==32 && text.bytes().all(|b|b.is_ascii_hexdigit()) }

fn parse(bytes:&[u8])->Result<Vec<Pending>> {
    require((2..=LIMIT as usize).contains(&bytes.len()),"任务控制登记大小无效。")?;
    let doc:Document=serde_json::from_slice(bytes)?;
    require(matches!(doc.format,1|2) && doc.pending.len()<=32,"任务控制登记版本或数量无效。")?;
    let mut tasks=HashSet::new();
    let mut operations=HashSet::new();
    for p in &doc.pending {
        let time=chrono::DateTime::parse_from_rfc3339(&p.started)?;
        require(guid(&p.operation_id) && p.operation_id.bytes().any(|b|b!=b'0')
            && !p.job_id.trim().is_empty() && p.job_id.encode_utf16().count()<=256
            && !p.job_id.chars().any(char::is_control) && time.timestamp()>-62135596800
            && tasks.insert(&p.job_id) && operations.insert(p.operation_id.to_ascii_lowercase())
            && (doc.format==2 || p.action!=Action::Recover),"任务控制登记身份、版本或操作无效。")?;
    }
    Ok(doc.pending)
}

fn no_pending(data:&Path,owned:Option<&Path>)->Result<()> {
    for entry in fs::read_dir(data)? {
        let path=entry?.path();
        if Some(path.as_path())==owned {continue;}
        let name=path.file_name().unwrap_or_default().to_string_lossy().to_ascii_lowercase();
        if name.strip_prefix("opened-task-controls.json.").and_then(|s|s.strip_suffix(".tmp")).is_some_and(guid) {
            return Err("任务控制登记存在未完成保存的临时记录，请检查数据目录；暂不重复控制任务。".into());
        }
    }
    Ok(())
}

enum Change<'a> { Load, Record(&'a Pending), Resolve(&'a Pending) }

fn journal(data:&Path,change:Change<'_>)->Result<Vec<Pending>> {
    let _directory=DirectoryBinding::open(data)?;
    let _gate=OpenOptions::new().read(true).write(true).create(true).truncate(false)
        .share_mode(0).custom_flags(0x00200000).open(data.join(format!("{FILE}.lock")))?;
    no_pending(data,None)?;
    let path=data.join(FILE);
    let stamp=result_save_copy::stamp(&path)?;
    let original=read_bounded(&path,LIMIT)?;
    require(stamp.is_some()==original.is_some() && result_save_copy::stamp(&path)?==stamp,"任务控制登记读取期间变化。")?;
    let mut rows=original.as_deref().map(parse).transpose()?.unwrap_or_default();
    match change {
        Change::Load=>return Ok(rows),
        Change::Record(p)=>{
            require(!rows.iter().any(|v|v.job_id==p.job_id),"此任务已有未确认控制登记，请先重新读取并核对。")?;
            rows.push(p.clone());
        }
        Change::Resolve(p)=>{
            let Some(index)=rows.iter().position(|v|v.job_id==p.job_id) else {return Ok(rows)};
            require(&rows[index]==p,"任务控制登记已变化，未清除另一操作。")?;
            rows.remove(index);
        }
    }
    let format=if rows.iter().any(|p|p.action==Action::Recover){2}else{1};
    let bytes=serde_json::to_vec(&Document{format,pending:rows})?;
    let rows=parse(&bytes)?;
    let tmp=data.join(format!("{FILE}.{}.tmp",new_guid()?));
    let mut staged=Temporary::create_at(tmp.clone())?;
    let result=(||->Result<()>{
        staged.file.write_all(&bytes)?;
        staged.file.sync_all()?;
        no_pending(data,Some(&tmp))?;
        require(read_bounded(&path,LIMIT)?==original && result_save_copy::stamp(&path)?==stamp,
            "任务控制登记已被其他操作修改，请重新读取。")?;
        if let Some(identity)=stamp {
            // Keep the old identity locked across both renames. Crash remnants use
            // the WPF pending-file pattern so neither client treats a gap as empty.
            let previous=OpenOptions::new().access_mode(0x10080).share_mode(1)
                .custom_flags(0x00200000).open(&path)?;
            require(super::archive_open::observe(&previous,true)?==identity,"任务控制登记已变化。")?;
            let backup=data.join(format!("{FILE}.{}.tmp",new_guid()?));
            super::result_export::rename_handle(&previous,&backup)?;
            if let Err(error)=staged.publish(&path) {
                super::result_export::rename_handle(&previous,&path)
                    .map_err(|_|format!("原任务控制登记保留在 {}，请检查后恢复。",backup.display()))?;
                return Err(error);
            }
            super::archive_open::remove_owned(&previous)?;
        } else { staged.publish(&path)?; }
        Ok(())
    })();
    if let Err(error)=result {
        if !staged.is_published() { staged.remove()?; }
        return Err(error);
    }
    drop(staged);
    require(read_bounded(&path,LIMIT)?.as_deref()==Some(&bytes),"任务控制登记写入后无法确认。")?;
    Ok(rows)
}

#[derive(Default)]
pub(super) struct Registry {
    rows:Vec<Pending>,
    error:Option<String>,
}
impl Registry {
    pub fn failed(&self)->bool {self.error.is_some()}
    pub fn reload(&mut self,data:&Path) {
        match journal(data,Change::Load) {
            Ok(rows)=>{self.rows=rows;self.error=None;}
            Err(error)=>self.error=Some(error.to_string()),
        }
    }
    pub fn available(&self,id:&str)->bool {
        self.error.is_none() && !self.rows.iter().any(|p|p.job_id==id)
    }
    pub fn publish(&self,weak:&slint::Weak<super::SearchWindow>,nav:&super::task_navigation::Journal) {
        let rows:Vec<_>=self.rows.iter().filter(|p|!nav.has(&p.job_id,&p.started)).cloned().collect();
        let error=self.error.clone().unwrap_or_default();
        super::post(weak,move|ui|{
            ui.set_control_error(error.into());
            ui.set_pending_controls(slint::ModelRc::new(slint::VecModel::from(rows.into_iter().map(|p|super::Row{
                name:p.prompt().into(),key:p.job_id.into(),detail:p.started.into(),badge:p.operation_id.into()
            }).collect::<Vec<_>>())));
        });
    }
    pub fn details(&self,id:&str,started:&str)->(String,String) {
        // A stale registration still blocks sending, but belongs only to the original task.
        self.rows.iter().find(|p|p.job_id==id && p.started==started)
            .map(|p|(p.operation_id.clone(),p.prompt())).unwrap_or_default()
    }
}

impl Pending {
    fn prompt(&self)->String {
        let action=match self.action {Action::Pause=>"暂停",Action::Resume=>"继续",Action::Recover=>"恢复"};
        let time=chrono::DateTime::parse_from_rfc3339(&self.started).map(|t|t.with_timezone(&chrono::Local)
            .format("%Y-%m-%d %H:%M:%S").to_string()).unwrap_or_default();
        format!("结束这次{action}操作的核对？\n\n任务：{}\n任务开始：{time}\n操作标识：{}\n\n这不能证明原操作失败或未执行，也不会撤销、停止或删除任务。仅移除待确认登记。之后再次点控制将是另一次明确操作，不会自动重发。",self.job_id,self.operation_id)
    }
}

fn validate(value:&serde_json::Value,id:&str,time:&str)->Result<Phase> {
    require(field(value,"id")?==id && field(value,"started")?==time,"任务开始身份与控制登记不一致，未清除登记。")?;
    Phase::parse(value)
}
fn label(phase:Phase)->&'static str {
    use Phase::*;
    match phase {
        Queued=>"已排队",Running=>"正在查找",Pausing=>"正在暂停",Paused=>"已暂停",Stopping=>"正在停止",
        Stopped=>"已停止",Completed=>"已完成",CompletedWithIssues=>"已完成（有问题）",Failed=>"失败",RecoveryNeeded=>"需要恢复"
    }
}

pub(super) fn execute(peer:&mut super::Peer,state:&mut super::State,data:&Path,id:&str,time:&str,operation:&str,code:i32)->Result<String> {
    execute_bound(peer,state,data,id,time,operation,code,false)
}

pub(super) fn execute_tray(peer:&mut super::Peer,state:&mut super::State,data:&Path,id:&str,time:&str,code:i32)->Result<String> {
    require(matches!(code,1|2),"托盘只允许暂停或继续。")?;
    execute_bound(peer,state,data,id,time,"",code,true)
}

fn execute_bound(peer:&mut super::Peer,state:&mut super::State,data:&Path,id:&str,time:&str,operation:&str,code:i32,tray:bool)->Result<String> {
    use serde_json::json;
    let rows=journal(data,Change::Load)?;
    if code==0 { return Ok("已读取待确认控制登记，没有重发任何操作。".into()); }
    let pending=rows.iter().find(|p|p.job_id==id);
    require(pending==state.opened_controls.rows.iter().find(|p|p.job_id==id)
        && pending.map_or("",|p|p.operation_id.as_str())==operation,"待确认操作已变化，请重新打开菜单核对。")?;
    if let Some(p)=pending {require(p.started==time,"任务开始身份与控制登记不一致，未清除登记。")?;}
    if code==4 {
        journal(data,Change::Resolve(pending.ok_or("此操作已结束核对。")?))?;
        return Ok(format!("已按你的选择结束该操作核对；原操作结果仍未知，没有发送新控制，也没有停止或删除任务。操作标识：{operation}"));
    }
    require(tray || state.navigation.has(id,time) || code==3 && pending.is_some(),"此任务入口已移除，请重新打开菜单或从历史选择。")?;
    let observed=peer.call("status",json!({"jobId":id}))?;
    let phase=validate(&observed,id,time)?;
    if code==3 {
        let mut suffix="";
        if let Some(p)=pending {
            if p.action.settles(phase,false) {
                if p.action==Action::Recover && state.job.as_deref()==Some(id) && state.job_started.as_deref()==Some(time){
                    if let Some(original)=state.recoverable.as_ref().filter(|a|a.identity()==(id,time)){
                        let resumed=original.verify_recovery(&observed)?;
                        state.active=Some(resumed);
                        state.recoverable=None;
                    }
                }
                journal(data,Change::Resolve(p))?;
            }
            else {suffix="上次操作仍未确认，继续保留等待状态。";}
        }
        return Ok(format!("任务 {id} 核对返回的状态：{}。只读核对，没有重复提交。{suffix}",label(phase)));
    }
    require(state.opened_controls.available(id) && pending.is_none(),"请先核对上次操作。")?;
    let (action,rpc,name)=match code {
        1=>(Action::Pause,"pauseVerified","暂停"),
        2=>(Action::Resume,"resumePausedVerified","继续"),
        _=>return Err("未知任务操作。".into()),
    };
    if !action.allowed(phase) {return Ok(format!("任务 {id} 当前为{}，本次未提交{name}；停止/失败任务不从此入口重新启动。",label(phase)));}
    let intent=Pending{operation_id:new_guid()?,job_id:id.into(),started:time.into(),action};
    journal(data,Change::Record(&intent))?;
    let reply=peer.call(rpc,json!({"jobId":id,"started":time}))?;
    let phase=validate(&reply,id,time)?;
    require(action.settles(phase,true),"任务回执状态未确认，已保留待核对登记。")?;
    journal(data,Change::Resolve(&intent))?;
    Ok(format!("任务 {id} 的{name}请求已返回，回执状态：{}。",label(phase)))
}

#[cfg(test)]
mod tests {
    use super::*;
    fn pending()->Pending {
        Pending{job_id:"任务 A".into(),operation_id:"a".repeat(32),
            started:"2026-12-12T01:00:00+08:00".into(),action:Action::Pause}
    }

    #[test]
    fn pending_prompt_belongs_only_to_the_original_start() {
        let registry=Registry{rows:vec![pending()],error:None};
        let original=&registry.rows[0];
        assert_eq!(registry.details(&original.job_id,&original.started).0,original.operation_id);
        assert_eq!(registry.details(&original.job_id,"2026-12-12T02:00:00+08:00"),(String::new(),String::new()));
        assert!(!registry.available(&original.job_id));
    }

    #[test]
    fn tray_excludes_pending_and_blocks_on_registry_error() {
        use crate::tray_jobs::{choose,Menu};
        let mut registry=Registry{rows:vec![pending()],error:None};
        let mut jobs=serde_json::json!([{"id":"任务 A","started":"2026-12-12T01:00:00+08:00","status":"Paused"}]);
        assert!(matches!(choose(&jobs,Some("任务 A"),&registry).unwrap(),Menu::Notice("任务操作待核对，请打开软件查看")));
        jobs.as_array_mut().unwrap().push(serde_json::json!({"id":"B","started":"2026-12-12T01:00:01+08:00",
            "status":"Pausing","location":"后台&任务"}));
        let Menu::Target(job)=choose(&jobs,Some("任务 A"),&registry).unwrap() else {panic!()};
        assert_eq!(job.id,"B");
        assert_eq!(job.phase,Phase::Pausing);
        assert!(job.suffix.contains("后台&&任务"));
        registry.error=Some("unreadable".into());
        assert!(matches!(choose(&jobs,None,&registry).unwrap(),Menu::Notice("任务控制登记需核对，请打开软件查看")));
    }

    #[test]
    fn pending_action_is_not_replayed_or_resolved_by_a_transitional_poll() {
        assert!(Action::Pause.allowed(Phase::Running));
        assert!(!Action::Pause.allowed(Phase::Paused));
        assert!(Action::Pause.settles(Phase::Pausing,true));
        assert!(!Action::Pause.settles(Phase::Pausing,false));
        assert!(Action::Pause.settles(Phase::Paused,false));
        assert!(!Action::Resume.allowed(Phase::Stopped));
        assert!(!Action::Resume.settles(Phase::RecoveryNeeded,true));
        assert!(Action::Resume.settles(Phase::Running,false));
        assert!(!Action::Recover.settles(Phase::Stopped,false));
        assert!(Action::Recover.settles(Phase::Queued,false));
    }

    #[test]
    fn rejects_duplicate_fields_ids_unknown_actions_and_wrong_recovery_version() {
        let p=pending();
        let encoded=|format,pending|serde_json::to_vec(&Document{format,pending}).unwrap();
        assert!(parse(br#"{"format":1,"pending":[],"pending":[]}"#).is_err());
        assert!(parse(br#"{"format":1,"pending":[],"extra":null}"#).is_err());
        assert!(parse(&encoded(1,vec![p.clone(),p.clone()])).is_err());
        let mut q=p.clone();
        q.job_id="B".into();
        assert!(parse(&encoded(1,vec![p,q.clone()])).is_err());
        q.action=Action::Recover;
        assert!(parse(&encoded(1,vec![q.clone()])).is_err());
        let bytes=encoded(2,vec![q.clone()]);
        assert_eq!(parse(&bytes).unwrap(),vec![q]);
        assert!(parse(String::from_utf8(bytes).unwrap().replace("Recover","Restart").as_bytes()).is_err());
    }

    #[test]
    fn persisted_intent_survives_reopen_and_rejects_stale_resolution() -> Result<()> {
        let data=std::env::temp_dir().join(format!("opened-check-{}",new_guid()?));
        fs::create_dir(&data)?;
        let p=pending();
        journal(&data,Change::Record(&p))?;
        assert!(journal(&data,Change::Record(&p)).is_err());
        let mut stale=p.clone();
        stale.operation_id="b".repeat(32);
        assert!(journal(&data,Change::Resolve(&stale)).is_err());
        assert_eq!(journal(&data,Change::Load)?,vec![p.clone()]);
        let tmp=data.join(format!("{FILE}.{}.tmp",new_guid()?));
        fs::write(&tmp,b"incomplete")?;
        assert!(journal(&data,Change::Resolve(&p)).is_err());
        fs::remove_file(tmp)?;
        assert!(journal(&data,Change::Resolve(&p))?.is_empty());
        assert!(journal(&data,Change::Load)?.is_empty());
        fs::write(data.join(FILE),b"broken")?;
        assert!(journal(&data,Change::Record(&p)).is_err());
        assert_eq!(fs::read(data.join(FILE))?,b"broken");
        fs::remove_file(data.join(FILE))?;
        fs::remove_file(data.join(format!("{FILE}.lock")))?;
        fs::remove_dir(data)?;
        Ok(())
    }
}


pub(super) fn current(peer:&mut super::Peer,state:&mut super::State,data:&Path,root:&Path,
    weak:&slint::Weak<super::SearchWindow>,control:super::Control,id:&str,time:&str)->Result<()>{
    use super::Control;
    let action=match control{
        Control::Pause=>Action::Pause,Control::Resume=>Action::Resume,Control::Recover=>Action::Recover,
        Control::Stop=>return Err("停止不属于暂停和继续操作。".into()),
    };
    let target=if control==Control::Recover{state.recoverable.as_ref()}else{state.active.as_ref()};
    let payload=target.and_then(|a|a.control_request(id,time,control)).ok_or("原任务状态已经变化，请重新核对。")?;
    require(state.job.as_deref()==Some(id) && state.job_started.as_deref()==Some(time) &&
        state.opened_controls.available(id),"请先在已打开任务中核对上次操作。")?;
    let intent=Pending{operation_id:new_guid()?,job_id:id.into(),started:time.into(),action};
    super::evidence(root,"job-control-submitted",&serde_json::json!({"command":control.rpc(),"jobId":id,"started":time,"operationId":intent.operation_id}))?;
    journal(data,Change::Record(&intent))?;
    let reply=peer.call(control.rpc(),payload)?;
    require(action.settles(validate(&reply,id,time)?,true),"任务控制回执状态未确认，已保留待核对登记。")?;
    if control==Control::Recover{
        let resumed=state.recoverable.as_ref().ok_or("原任务已变化")?.verify_recovery(&reply)?;
        state.recoverable=None;state.active=Some(resumed);
    }
    super::observe_job(peer,state,reply,root,weak,Some(control))?;
    journal(data,Change::Resolve(&intent))?;
    Ok(())
}
