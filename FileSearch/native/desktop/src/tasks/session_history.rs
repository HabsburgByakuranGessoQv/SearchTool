
//! The grouped search directory survives navigation branch changes. It contains
//! identities and captions only. Persist only on explicit checkpoint requests.
use crate::{Result,require,new_guid,archive_open,profile_copy::DirectoryBinding,package_entry::sha256,
    report_transfer,search_favorites::{catalog_lock,publish_catalog}};
use serde::{Deserialize,Serialize};
use serde_json::{Value,json};
use std::{path::Path,collections::HashSet,fs::{self,OpenOptions},io::{Read,ErrorKind},os::windows::fs::OpenOptionsExt};

const FILE:&str="search-session-history.json";
const LIMIT:usize=2*1024*1024;
const INVALID:&str="会话历史检查点无效，不会当作空目录覆盖。";
const STALE:&str="此任务与本窗口会话历史的开始身份不一致，未替换当前条件和结果。";
const MISSING:&str="所选任务尚无可确认的会话归属，请先打开相应任务核对，或取消保存归属。";
#[derive(Clone,Serialize,Deserialize)]
#[serde(deny_unknown_fields)]
struct Task {id:String,started:String,label:String}
#[derive(Clone,Serialize,Deserialize)]
#[serde(deny_unknown_fields)]
struct Group {id:String,label:String,tasks:Vec<Task>}
#[derive(Serialize,Deserialize)]
#[serde(deny_unknown_fields)]
struct FileData {format:u8,groups:Vec<Group>}
#[derive(Default)]
pub(super) struct History {
    groups:Vec<Group>,stamp:Option<(archive_open::Identity,String)>,error:Option<String>,
    notice:Option<String>,revision:u64,
}
fn valid(s:&str,max:usize)->bool {
    !s.trim().is_empty() && s.encode_utf16().count()<=max && !s.chars().any(char::is_control)
}
fn time(s:&str)->Result<chrono::DateTime<chrono::FixedOffset>>{
    let t=chrono::DateTime::parse_from_rfc3339(s)?;
    require(t.timestamp()!=-62135596800 || t.timestamp_subsec_nanos()!=0,INVALID)?;
    Ok(t)
}
fn validate(groups:&[Group])->Result<()>{
    let mut sessions=HashSet::new();let mut jobs=HashSet::new();
    require(groups.len()<=32,INVALID)?;
    for group in groups {
        require(group.id.len()==32 && group.id.bytes().all(|b|b.is_ascii_hexdigit()) &&
            group.id!="0".repeat(32) && sessions.insert(&group.id) && valid(&group.label,512) &&
            (1..=32).contains(&group.tasks.len()),INVALID)?;
        for task in &group.tasks {
            time(&task.started)?;
            require(valid(&task.id,256) && valid(&task.label,512) && jobs.insert(&task.id) && jobs.len()<=256,INVALID)?;
        }
    }
    Ok(())
}
fn read(data:&Path)->Result<(Vec<Group>,Option<(archive_open::Identity,String)>)>{
    for entry in fs::read_dir(data)? {
        let name=entry?.file_name().to_string_lossy().to_ascii_lowercase();
        if name.strip_prefix("search-session-history.json.").and_then(|s|s.strip_suffix(".tmp"))
            .is_some_and(|id|id.len()==32 && id.bytes().all(|b|b.is_ascii_hexdigit())){
            return Err("会话历史目录存在未完成的临时记录，请先核对数据目录。".into());
        }
    }
    let file=match OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(data.join(FILE)){
        Ok(f)=>f,Err(e) if e.kind()==ErrorKind::NotFound=>return Ok((vec![],None)),Err(e)=>return Err(e.into())
    };
    let stamp=archive_open::observe(&file,true)?;
    let size=file.metadata()?.len();
    require((2..=LIMIT as u64).contains(&size),INVALID)?;
    let mut bytes=Vec::with_capacity(size as usize);
    (&file).take(size+1).read_to_end(&mut bytes)?;
    require(bytes.len() as u64==size && archive_open::observe(&file,true)?==stamp,INVALID)?;
    let file:FileData=serde_json::from_value(report_transfer::parse(&bytes)?)?;
    require(file.format==1,INVALID)?;
    validate(&file.groups)?;
    Ok((file.groups,Some((stamp,sha256(&bytes[..],size)?))))
}
impl History {
    pub fn initialize(&mut self,data:&Path){
        if let Err(e)=self.reload(data){self.error=Some(e.to_string());}
    }
    fn reload(&mut self,data:&Path)->Result<()>{
        let _dir=DirectoryBinding::open(data)?;
        let _lock=catalog_lock(data,"search-session-history.json.lock")?;
        let (groups,stamp)=read(data)?;
        self.groups=groups;self.stamp=stamp;self.error=None;self.notice=None;self.revision+=1;
        Ok(())
    }
    fn save(&mut self,data:&Path)->Result<()>{
        require(self.error.is_none(),INVALID)?;
        validate(&self.groups)?;
        let bytes=serde_json::to_vec(&json!({"format":1,"groups":self.groups}))?;
        require(bytes.len()<=LIMIT,"会话历史检查点过大。")?;
        let _dir=DirectoryBinding::open(data)?;
        let _lock=catalog_lock(data,"search-session-history.json.lock")?;
        let (_,stamp)=read(data)?;
        require(stamp==self.stamp,"检查点已被更改，请先重新载入。")?;
        publish_catalog(data,FILE,"会话历史检查点",&bytes,LIMIT,stamp.map(|s|s.0))?;
        let (_,updated)=read(data)?;
        let digest=sha256(&bytes[..],bytes.len() as u64)?;
        require(updated.as_ref().is_some_and(|s|s.1==digest),INVALID)?;
        self.stamp=updated;
        Ok(())
    }
    fn find(&self,id:&str)->Option<(&Group,&Task)>{
        self.groups.iter().find_map(|g|g.tasks.iter().find(|t|t.id==id).map(|t|(g,t)))
    }
    pub fn activity_label(&self,id:&str,started:&str)->Result<String>{
        if let Some((_,task))=self.find(id){
            require(time(&task.started)?==time(started)?,STALE)?;
            return Ok(task.label.clone());
        }
        Ok(format!("{} · {id}",time(started)?.with_timezone(&chrono::Local).format("%Y-%m-%d %H:%M:%S")))
    }
    pub fn check(&self,id:&str,started:&str)->Result<()>{
        if let Some((_,t))=self.find(id){require(time(&t.started)?==time(started)?,STALE)?;}
        Ok(())
    }
    fn record(&mut self,id:&str,started:&str,source:Option<(&str,&str)>)->Result<()>{
        self.check(id,started)?;
        if self.find(id).is_some(){return Ok(());}
        let label=format!("{} · {id}",time(started)?.with_timezone(&chrono::Local).format("%Y-%m-%d %H:%M:%S"));
        require(valid(id,256) && valid(&label,512),INVALID)?;
        let mut group=if let Some((parent,t))=source {
            require(parent!=id,STALE)?;
            self.record(parent,t,None)?;
            let i=self.groups.iter().position(|g|g.tasks.iter().any(|t|t.id==parent)).ok_or(STALE)?;
            self.groups.remove(i)
        }else{Group{id:new_guid()?,label:label.clone(),tasks:vec![]}};
        group.tasks.insert(0,Task{id:id.to_owned(),started:started.to_owned(),label});
        group.tasks.truncate(32);
        self.groups.insert(0,group);
        while self.groups.len()>32 || self.groups.iter().map(|g|g.tasks.len()).sum::<usize>()>256 {self.groups.pop();}
        self.revision+=1;
        Ok(())
    }
    pub fn accept_blank(&mut self,id:&str,started:&str,group:&str,label:&str){
        if self.find(id).is_some(){self.observe(id,started,None);return;}
        if self.groups.iter().any(|g|g.id==group) || !valid(label,512) || self.record(id,started,None).is_err(){
            self.notice=Some("新任务已接受，但原会话归属无法确认，未强行合并。".into());
            return;
        }
        self.groups[0].id=group.to_owned();
        self.groups[0].label=label.to_owned();
    }
    pub fn observe(&mut self,id:&str,started:&str,source:Option<(&str,&str)>){
        if self.record(id,started,source).is_err(){
            self.notice=Some("任务已接受，但原会话归属无法确认，未强行合并；可清除分组后重新建立。".into());
        }
    }
    pub fn portable(&self,jobs:&[(String,String)])->Result<Value>{
        let mut seen=HashSet::new();
        let mut result=vec![];
        for (id,t) in jobs {
            self.check(id,t)?;
            let (g,_)=self.find(id).ok_or(MISSING)?;
            require(g.id==g.id.to_ascii_lowercase(),MISSING)?;
            if !seen.insert(&g.id){continue;}
            let tasks=g.tasks.iter().filter(|task|jobs.iter().any(|(id,_)|id==&task.id))
                .map(|task|json!({"jobId":task.id,"started":task.started})).collect::<Vec<_>>();
            result.push(json!({"id":g.id,"label":g.label,"selectedSearchesOnly":true,"tasks":tasks}));
        }
        Ok(Value::Array(result))
    }
}

use crate::{SessionTaskEntry,SessionGroupEntry,SearchWindow,Command,SearchInput,task_navigation::{Position,Open},desktop_shell,submit,post};
use slint::{ComponentHandle,Weak,VecModel,ModelRc,Model};
use std::sync::mpsc::SyncSender;

impl History {
    pub fn accepts(&self,group:&str,id:&str,t:&str,revision:&str)->Result<()>{
        require(self.revision.to_string()==revision && self.find(id).is_some_and(|(g,task)|g.id==group && task.started==t),
            "会话历史入口已变化，请重新打开菜单；原任务仍可从历史查找。")
    }
    pub fn menu(&self,current:Option<&str>,navigation:&crate::task_navigation::Journal,weak:&Weak<SearchWindow>){
        // Only the menu copy gets display labels. Group names and saved checkpoints stay unchanged.
        let mut groups=self.groups.clone();
        for group in &mut groups {
            let collisions = crate::history_caption::collisions(group.tasks.iter().map(|t| t.id.as_str()));
            for task in &mut group.tasks {
                let short = crate::history_caption::short(&task.id);
                let topic = navigation.topic(&task.id,&task.started).cloned().unwrap_or_default();
                if !short.is_empty() && task.label.ends_with(&format!(" · {}", task.id)) {
                    task.label = topic.label(&task.id,&task.started,collisions.contains(&short));
                }
            }
        }
        let current=current.map(str::to_owned);
        let notice=self.notice.clone().unwrap_or_default();
        let error=self.error.clone().unwrap_or_default();
        let revision=self.revision.to_string();
        post(weak,move|ui|{
            let rows=groups.into_iter().map(|g|{
                let active=g.tasks.iter().any(|task|Some(&task.id)==current.as_ref());
                let tasks=g.tasks.into_iter().map(|task|{
                    let chosen=current.as_ref()==Some(&task.id);
                    SessionTaskEntry{key:task.id.into(),started:task.started.into(),current:chosen,
                        caption:format!("{}{}",task.label,if chosen {"（当前搜索）"}else{""}).into()}
                }).collect::<Vec<_>>();
                SessionGroupEntry{key:g.id.into(),caption:format!("{}{}",g.label,if active {"（当前会话）"}else{""}).into(),
                    tasks:ModelRc::new(VecModel::from(tasks))}
            }).collect::<Vec<_>>();
            ui.set_session_groups(ModelRc::new(VecModel::from(rows)));
            ui.set_session_error(error.into());ui.set_session_notice(notice.into());ui.set_session_revision(revision.into());
        });
    }
    pub fn checkpoint(&mut self,mode:i32,revision:&str,data:&Path,weak:&Weak<SearchWindow>){
        let result=(||->Result<&str>{
            require(self.revision.to_string()==revision,"历史目录已变化，请重新打开菜单。")?;
            match mode {
                0=>{self.save(data)?;Ok("会话历史目录检查点已保存。下次启动只恢复入口，不自动打开、扫描或继续任务；未保存编辑表单和结果页位。")}
                1=>{
                    self.reload(data)?;
                    Ok(if self.stamp.is_none() {"尚无历史目录检查点，已载入空目录；后台任务和暂存编辑未改变。"}
                        else {"已载入会话历史目录，只恢复入口；选择任务后仍须核对其身份，没有重新扫描。"})
                }
                2=>{self.groups.clear();self.revision+=1;self.notice=None;Ok("已清除本窗口的会话历史分组，任务、结果和磁盘检查点保持不变。")}
                _=>Err(INVALID.into()),
            }
        })();
        let text=match result {Ok(message)=>message.to_owned(),Err(e)=>{
            let current=self.revision.to_string()==revision;
            if current && matches!(mode,0|1) {self.error=Some(e.to_string());}
            if current && mode==0 {
                format!("会话历史目录保存未确认。当前内存目录和原任务未删除；请重新读取检查点核对，不会自动重试覆盖。\n{e}")
            }else{e.to_string()}
        }};
        post(weak,move|ui|{ui.set_status(text.into());ui.invoke_focus_saved_menu();});
    }
}

pub(super) fn wire(ui:&SearchWindow,tx:&SyncSender<Command>){
    let owner=ui.as_weak();let sender=tx.clone();
    ui.on_session_task(move|group,row|if let Some(ui)=owner.upgrade(){
        if row.current || !super::opened_menu_available(&ui,0){return;}
        let destination=Open::Session(group.into(),row.key.into(),row.started.into(),ui.get_session_revision().into());
        submit(&ui,&sender,Command::Open(destination,SearchInput::from_ui(&ui),Position::capture(&ui)));
    });
    let owner=ui.as_weak();let sender=tx.clone();
    ui.on_session_checkpoint(move|mode|if let Some(ui)=owner.upgrade(){
        if !super::opened_menu_available(&ui,0){return;}
        let revision=ui.get_session_revision().to_string();
        let confirm=mode==2 || (mode==1 && ui.get_session_groups().row_count()>0);
        if confirm {ui.set_owned_dialog_open(true);}
        let answer=match mode {
            2=>desktop_shell::confirm_warning_no(ui.window(),"清除历史分组",
                "清除本窗口的全部会话历史归属？\n不会删除任务、结果、编辑条件或磁盘检查点；之后打开任务会重新建立独立分组。若要更新磁盘检查点，需另外明确保存。"),
            1 if confirm=>desktop_shell::confirm_warning_no(ui.window(),"载入会话历史目录",
                "重新载入检查点将替换本窗口的会话历史分组，检查点之后新出现的归属可能不再显示。\n不会删除后台任务、结果、已打开视图或暂存编辑，不会开始或继续扫描。是否载入？"),
            _=>Ok(true),
        };
        if confirm {ui.set_owned_dialog_open(false);}
        if !super::opened_menu_available(&ui,0){return;}
        match answer {
            Ok(true) if ui.get_session_revision().as_str()==revision=>submit(&ui,&sender,Command::SessionCheckpoint(mode,revision)),
            Err(e)=>{ui.set_status(e.to_string().into());ui.invoke_focus_saved_menu();}
            _=>ui.invoke_focus_saved_menu(),
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    const T:&str="2026-12-13T01:00:00+08:00";
    #[test]
    fn branching_preserves_later_search_and_limits_portable_membership()->Result<()>{
        let mut history=History::default();
        history.record("A",T,None)?;
        history.record("B",T,Some(("A",T)))?;
        history.record("C",T,Some(("A",T)))?;
        history.record("B",T,None)?;
        assert_eq!(history.groups.len(),1);
        assert_eq!(history.groups[0].tasks.iter().map(|t|t.id.as_str()).collect::<Vec<_>>(),["C","B","A"]);
        let subset=history.portable(&[("A".into(),T.into()),("C".into(),T.into())])?;
        assert_eq!(subset[0]["tasks"],json!([{"jobId":"C","started":T},{"jobId":"A","started":T}]));
        assert!(history.portable(&[("D".into(),T.into())]).is_err());
        assert!(history.record("B","2026-12-13T02:00:00+08:00",None).is_err());
        assert!(history.accepts(&history.groups[0].id,"B",T,"1").is_err());
        Ok(())
    }
    #[test]
    fn evict_only_catalog_entries()->Result<()>{
        let mut history=History::default();
        for group in 0..10 {
            let mut previous=None::<String>;
            for n in 0..35 {
                let id=format!("{group}-{n}");
                history.record(&id,T,previous.as_deref().map(|p|(p,T)))?;
                previous=Some(id);
            }
        }
        validate(&history.groups)?;
        assert_eq!(history.groups.len(),8);
        assert!(history.find("1-34").is_none() && history.find("9-2").is_none() && history.find("9-3").is_some());
        Ok(())
    }
    #[test]
    fn checkpoint_detects_replacement_and_preserves_unreadable_input()->Result<()>{
        let dir=std::path::PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").unwrap()).join(format!("session-test-{}",new_guid()?));
        fs::create_dir(&dir)?;
        let mut first=History::default();
        first.record("甲",T,None)?;
        first.save(&dir)?;
        let mut second=History::default();second.reload(&dir)?;
        first.record("乙",T,None)?;first.save(&dir)?;
        assert!(second.save(&dir).is_err());
        second.reload(&dir)?;
        assert!(second.find("乙").is_some());
        let file=dir.join(FILE);
        let bad=br#"{"format":1,"format":1,"groups":[]}"#;
        fs::write(&file,bad)?;
        assert!(second.reload(&dir).is_err() && second.find("乙").is_some());
        assert!(second.save(&dir).is_err());
        assert_eq!(fs::read(&file)?,bad);
        fs::remove_file(file)?;fs::remove_file(dir.join("search-session-history.json.lock"))?;fs::remove_dir(dir)?;
        Ok(())
    }
}