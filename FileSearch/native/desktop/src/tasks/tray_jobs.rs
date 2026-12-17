
use super::{field, job_control::Phase, opened_controls::Registry, require, Peer, Result, State};
use serde_json::{Value,json};
use std::sync::mpsc::SyncSender;
use windows::Win32::{Foundation::{HWND,WPARAM,LPARAM},UI::WindowsAndMessaging::{PostMessageW,WM_APP}};

pub(super) const READY:u32=WM_APP+0x155;
pub(super) struct Read(pub isize,pub SyncSender<Menu>);
pub(super) enum Menu { Empty, Notice(&'static str), Target(Job) }
#[derive(Clone,PartialEq,Eq,Debug)]
pub(super) struct Job {
    pub id:String, pub started:String, pub phase:Phase, pub suffix:String,
}

fn description(started:chrono::DateTime<chrono::FixedOffset>,location:&str)->String {
    let chars=location.chars().map(|c|if c.is_whitespace() || c.is_control() ||
        super::copy_layout::is_format_character(c)
        {' '}else{c}).collect::<Vec<_>>();
    let short=if chars.len()>42 {
        chars[..19].iter().copied().chain(['…']).chain(chars[chars.len()-20..].iter().copied()).collect::<String>()
    }else{chars.into_iter().collect()};
    let name=short.trim().replace('&',"&&");
    let stamp=started.with_timezone(&chrono::Local).format("%m-%d %H:%M:%S").to_string();
    if name.is_empty(){format!("（{stamp}）")}else{format!("（{stamp} · {name}）")}
}

pub(super) fn choose(jobs:&Value,current:Option<&str>,registry:&Registry)->Result<Menu>{
    if registry.failed(){return Ok(Menu::Notice("任务控制登记需核对，请打开软件查看"));}
    let mut pending=false;
    let mut eligible=Vec::new();
    for job in jobs.as_array().ok_or("任务列表无效")?{
        let id=field(job,"id")?;
        if !registry.available(id){pending=true;continue;}
        let phase=Phase::parse(job)?;
        if matches!(phase,Phase::Running|Phase::Pausing|Phase::Paused){eligible.push((job,id,phase));}
    }
    let Some(&(job,id,phase))=eligible.iter().find(|(_,id,_)|Some(*id)==current).or_else(||eligible.first()) else {
        return Ok(if pending {Menu::Notice("任务操作待核对，请打开软件查看")}else{Menu::Empty});
    };
    let started=job["started"].as_str().unwrap_or_default();
    let Some(time)=chrono::DateTime::parse_from_rfc3339(started).ok().filter(|_| !started.starts_with("0001-01-01T00:00:00")) else {
        return Ok(Menu::Notice("任务身份无法确认，请打开软件查看"));
    };
    let suffix=if eligible.len()>1 || current.is_some_and(|key|id!=key){
        description(time,job["location"].as_str().unwrap_or_default())
    }else{String::new()};
    Ok(Menu::Target(Job{id:id.into(),started:started.into(),phase,suffix}))
}

impl Read {
    pub fn finish(self,peer:&mut Peer,state:&State){
        let menu=peer.call("jobs",json!({})).and_then(|jobs|choose(&jobs,state.job.as_deref(),&state.opened_controls))
            .unwrap_or(Menu::Notice("暂时无法读取扫描状态"));
        if self.1.try_send(menu).is_ok(){
            unsafe {let _=PostMessageW(Some(HWND(self.0 as *mut _)),READY,WPARAM(0),LPARAM(0));}
        }
    }
}

impl Job {
    pub fn apply(self,peer:&mut Peer,state:&mut State,data:&std::path::Path)->Result<String>{
        let code=match self.phase {Phase::Running=>1,Phase::Paused=>2,_=>return Err("任务状态已变化。".into())};
        require(state.job.as_ref()!=Some(&self.id) || state.job_started.as_ref()==Some(&self.started),
            "任务开始身份已变化，请重新打开托盘菜单；未提交控制。")?;
        super::opened_controls::execute_tray(peer,state,data,&self.id,&self.started,code)
    }
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn selected_then_background_and_stable_labels(){
        let rows=json!([{"id":"a","status":"Paused","started":"2026-12-12T13:14:15Z","location":"甲&乙"},
            {"id":"b","status":"Running","started":"2026-12-12T13:14:16Z","location":"🙂".repeat(45)}]);
        let registry=Registry::default();
        let Menu::Target(job)=choose(&rows,Some("b"),&registry).unwrap() else{panic!()};
        assert_eq!(job.id,"b");
        assert!(job.suffix.contains(&format!("{}…{}","🙂".repeat(19),"🙂".repeat(20))));
        let Menu::Target(job)=choose(&rows,Some("other"),&registry).unwrap() else{panic!()};
        assert_eq!(job.id,"a");
        assert_eq!(job.phase,Phase::Paused);
        assert!(job.suffix.contains("甲&&乙"));
        assert!(matches!(choose(&json!([]),None,&registry),Ok(Menu::Empty)));
        assert!(matches!(choose(&json!([{"id":"a","status":"Running"}]),None,&registry),Ok(Menu::Notice(_))));
    }
}