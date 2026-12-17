//! Observe each owned job independently of which result is displayed.
//! The Host, not this client, owns scan scheduling and durable job facts.
use serde_json::{json,Value};
use super::{CompletionNotice,Result,require,field};
use std::time::{Duration,Instant};

#[derive(Clone,Copy,Debug,PartialEq,Eq)]
pub(super) enum Phase{Queued,Running,Pausing,Paused,Stopping,Stopped,Completed,CompletedWithIssues,Failed,RecoveryNeeded}
impl Phase{
    pub(super) fn parse(v:&Value)->Result<Self>{
        Ok(match field(v,"status")?{
            "Queued"=>Self::Queued,"Running"=>Self::Running,"Pausing"=>Self::Pausing,"Paused"=>Self::Paused,
            "Stopping"=>Self::Stopping,"Stopped"=>Self::Stopped,"Completed"=>Self::Completed,
            "CompletedWithIssues"=>Self::CompletedWithIssues,"Failed"=>Self::Failed,"RecoveryNeeded"=>Self::RecoveryNeeded,
            _=>return Err("Unknown job state".into())
        })
    }
    pub(super) fn terminal(self)->bool{matches!(self,Self::Stopped|Self::Completed|Self::CompletedWithIssues|Self::Failed|Self::RecoveryNeeded)}
    pub(super) fn can_pause(self)->bool{self==Self::Running}
    pub(super) fn can_resume(self)->bool{self==Self::Paused}
    pub(super) fn can_stop(self)->bool{matches!(self,Self::Queued|Self::Running|Self::Pausing|Self::Paused)}
}
#[derive(Clone,Copy,Debug,PartialEq,Eq)]
pub(super) enum Control{Pause,Resume,Recover,Stop}
impl Control{
    pub(super) fn rpc(self)->&'static str{match self{Self::Pause=>"pauseVerified",Self::Resume=>"resumePausedVerified",Self::Recover=>"resumeRecoveryVerified",Self::Stop=>"stopVerified"}}
    pub(super) fn allowed(self,p:Phase)->bool{match self{Self::Pause=>p.can_pause(),Self::Resume=>p.can_resume(),Self::Recover=>matches!(p,Phase::Stopped|Phase::Failed|Phase::RecoveryNeeded),Self::Stop=>p.can_stop()}}
}
#[derive(Clone)]
pub(super) struct Active{
    pub id:String,pub(super) started:String,command:String,pub phase:Phase,
    pub trial: bool,
    facts:[u64;5],pub due:Instant,unchanged:u8,
    first_match_pending: bool,
}
impl Active {
    pub(super) fn identity(&self)->(&str,&str){(&self.id,&self.started)}
    pub(super) fn verify_recovery(&self,reply:&Value)->Result<Active>{
        let mut next=Active::start(reply,&self.command,Instant::now())?;
        require(matches!(next.phase,Phase::Queued|Phase::Running|Phase::Pausing|Phase::Paused|Phase::Completed|Phase::CompletedWithIssues),
            "恢复状态尚未确认，不能按已继续处理。")?;
        require(Control::Recover.allowed(self.phase) && next.identity()==self.identity() &&
            next.trial==self.trial && next.sequence()>=self.sequence(),"原任务恢复回执与任务身份或结果边界不一致")?;
        next.first_match_pending=self.first_match_pending;
        Ok(next)
    }
    pub(super) fn sequence(&self) -> u64 { self.facts[4] }
}
fn facts(v:&Value)->Result<[u64;5]>{
    let mut counts=[0;5];
    for(i,k)in ["processed","matches","issues","undetermined","lastSequence"].iter().enumerate(){
        counts[i]=v[*k].as_u64().ok_or("Invalid job facts")?;
    }
    Ok(counts)
}
impl Active{
    pub(super) fn start(v:&Value,command:&str,now:Instant)->Result<Self>{
        let id=field(v,"id")?;let started=field(v,"started")?;
        require(!id.trim().is_empty()&&id.encode_utf16().count()<=256&&!started.is_empty()&&v["commandId"]==command,"Start receipt identity differs")?;
        Ok(Self{id:id.into(),started:started.into(),command:command.into(),phase:Phase::parse(v)?,trial:v["request"]["isRuleTrial"]==true,facts:facts(v)?,due:now,unchanged:0,first_match_pending:true})
    }
    pub(super) fn status_request(&self)->Value{json!({"jobId":self.id})}
    pub(super) fn has_issues(&self) -> bool { self.facts[2] > 0 }
    pub(super) fn reminders(&mut self) -> (bool, CompletionNotice) {
        let first = self.facts[1] > 0 && std::mem::take(&mut self.first_match_pending)
            && matches!(self.phase, Phase::Running | Phase::Pausing | Phase::Paused | Phase::Completed | Phase::CompletedWithIssues);
        let completion = match self.phase {
            Phase::Failed => CompletionNotice::Failed,
            Phase::CompletedWithIssues => CompletionNotice::Issues,
            Phase::Completed if self.has_issues() || self.facts[3] > 0 => CompletionNotice::Issues,
            Phase::Completed => CompletionNotice::Completed,
            _ => CompletionNotice::None,
        };
        (first, completion)
    }
    pub(super) fn control_request(&self,target:&str,started:&str,c:Control)->Option<Value>{
        if target!=self.id||started!=self.started||!c.allowed(self.phase){None}else{Some(json!({"jobId":self.id,"started":self.started}))}
    }
    pub(super) fn observe(&mut self,v:&Value,now:Instant)->Result<bool>{
        require(v["id"]==self.id&&v["started"]==self.started&&v["commandId"]==self.command,"Job observation identity differs")?;
        require((v["request"]["isRuleTrial"]==true) == self.trial,"Job observation type differs")?;
        let phase=Phase::parse(v)?;let f=facts(v)?;
        require(f[4]>=self.facts[4],"Job observation regressed")?;
        require(!self.phase.terminal()||phase==self.phase,"Terminal job state changed")?;
        let changed=phase!=self.phase||f!=self.facts;
        self.unchanged=if changed{0}else{self.unchanged.saturating_add(1)};
        self.phase=phase;self.facts=f;
        // Paused tasks have no useful high-frequency status traffic. While
        // draining pause/stop, keep a shorter cadence; otherwise back off.
        let ms=match phase{Phase::Paused=>1200,Phase::Pausing|Phase::Stopping=>150,
            Phase::Queued=>300,_=>if self.unchanged>=4{1000}else{250}};
        self.due=now+Duration::from_millis(ms);
        Ok(changed)
    }
}
#[cfg(test)]mod tests{
    use super::*;
    fn receipt(state:&str,sequence:u64)->Value{json!({"id":"a","started":"2026-11-26T00:00:00Z","commandId":"c","status":state,"processed":sequence,"matches":0,"issues":0,"undetermined":0,"lastSequence":sequence})}
    #[test]
    fn stopped_job_only_accepts_verified_recovery_of_the_same_version(){
        let job=Active::start(&receipt("Stopped",5),"c",Instant::now()).unwrap();
        assert!(!Control::Resume.allowed(job.phase));
        assert!(Control::Recover.allowed(job.phase));
        assert!(job.verify_recovery(&receipt("Running",5)).is_ok());
        assert!(job.verify_recovery(&receipt("Running",4)).is_err());
        assert!(job.verify_recovery(&receipt("Stopped",5)).is_err());
        let mut foreign=receipt("Running",6);foreign["started"]=json!("other");
        assert!(job.verify_recovery(&foreign).is_err());
        assert!(!Control::Recover.allowed(Phase::Completed));
    }
    #[test]fn verified_control_and_adaptive_poll(){
        let now=Instant::now();let mut a=Active::start(&receipt("Running",0),"c",now).unwrap();
        let started="2026-11-26T00:00:00Z";
        assert!(a.control_request("other",started,Control::Pause).is_none());
        assert!(a.control_request("a","different",Control::Pause).is_none());
        assert_eq!(a.control_request("a",started,Control::Pause).unwrap()["started"],started);
        assert!(a.control_request("a",started,Control::Resume).is_none());
        for _ in 0..4{assert!(!a.observe(&receipt("Running",0),now).unwrap());}
        assert_eq!(a.due-now,Duration::from_secs(1));
        assert!(a.observe(&receipt("Pausing",1),now).unwrap());assert_eq!(a.due-now,Duration::from_millis(150));
        assert!(a.control_request("a",started,Control::Resume).is_none());
        a.observe(&receipt("Paused",1),now).unwrap();assert_eq!(a.due-now,Duration::from_millis(1200));
        assert!(a.control_request("a",started,Control::Resume).is_some());
        a.observe(&receipt("Running",2),now).unwrap();assert!(a.control_request("a",started,Control::Stop).is_some());
        a.observe(&receipt("Stopped",2),now).unwrap();assert!(a.phase.terminal());assert!(a.control_request("a",started,Control::Resume).is_none());
    }
    #[test]fn mismatched_receipts_and_terminal_regression(){
        let now=Instant::now();let mut a=Active::start(&receipt("Running",2),"c",now).unwrap();
        assert!(a.observe(&receipt("Running",1),now).is_err());
        let mut v=receipt("Running",2);v["started"]=json!("different");assert!(a.observe(&v,now).is_err());
        v=receipt("Running",2);v["commandId"]=json!("other");assert!(a.observe(&v,now).is_err());
        a.observe(&receipt("Completed",3),now).unwrap();assert!(a.observe(&receipt("Running",3),now).is_err());
    }
    #[test]
    fn reminders_cover_first_result_and_the_final_outcome() -> Result<()> {
        let now = Instant::now();
        let mut active = Active::start(&receipt("Running", 0), "c", now)?;
        assert_eq!(active.reminders(), (false, CompletionNotice::None));
        let mut found = receipt("Running", 1);
        found["matches"] = json!(1);
        active.observe(&found, now)?;
        assert_eq!(active.reminders(), (true, CompletionNotice::None));
        assert_eq!(active.reminders(), (false, CompletionNotice::None));
        let mut completed = receipt("Completed", 2);
        completed["undetermined"] = json!(1);
        active.observe(&completed, now)?;
        assert_eq!(active.reminders(), (false, CompletionNotice::Issues));

        for (status, notice) in [("Completed", CompletionNotice::Completed), ("Failed", CompletionNotice::Failed),
            ("Stopped", CompletionNotice::None), ("RecoveryNeeded", CompletionNotice::None)] {
            let mut terminal = receipt(status, 1);
            terminal["matches"] = json!(1);
            let mut active = Active::start(&terminal, "c", now)?;
            assert_eq!(active.reminders(), (status == "Completed", notice));
        }
        Ok(())
    }
}


// Each accepted job keeps its own observations and notification flags. Only
// the job owning the visible page may publish progress or refresh that page.
impl super::State {
    // Stage the observation before replacing the current page. Keep each running
    // job's notification history and reject regressions even while it is parked.
    pub(super) fn prepare_open_job(&self,actual:&Value,now:Instant)->Result<Active>{
        let id=field(actual,"id")?;
        let started=field(actual,"started")?;
        if let Some(job)=self.active.iter().chain(self.background_jobs.iter())
            .find(|job|job.id==id && job.started==started){
            let mut fresh=job.clone();
            fresh.observe(actual,now)?;
            Ok(fresh)
        }else{
            Active::start(actual,field(actual,"commandId")?,now)
        }
    }
    pub(super) fn park_active(&mut self) {
        self.recoverable=None;
        if let Some(job)=self.active.take(){self.background_jobs.push(job);}
    }
    pub(super) fn focus_job(&mut self){
        if self.active.as_ref().is_some_and(|a|self.job.as_ref()==Some(&a.id) && self.job_started.as_ref()==Some(&a.started)){return;}
        self.park_active();
        if let Some(i)=self.background_jobs.iter().position(|a|self.job.as_ref()==Some(&a.id)&&self.job_started.as_ref()==Some(&a.started)){
            let mut job=self.background_jobs.remove(i);
            job.due=Instant::now();
            self.active=Some(job);
        }
    }
    pub(super) fn publish_controls(&self,weak:&slint::Weak<super::SearchWindow>){
        let current=self.active.as_ref().map(|a|(a.id.clone(),a.started.clone(),a.phase));
        let recovery=self.recoverable.as_ref().filter(|a|self.active.is_none() &&
            self.job.as_ref()==Some(&a.id) && self.job_started.as_ref()==Some(&a.started))
            .map(|a|(a.id.clone(),a.started.clone())).unwrap_or_default();
        let available=self.job.as_ref().is_some_and(|id|self.opened_controls.available(id));
        super::post(weak,move|ui|{
            ui.set_recover_id(recovery.0.into());ui.set_recover_started(recovery.1.into());
            ui.set_current_control_available(available);
            ui.set_scanning(current.is_some());
            let (id,started,phase)=current.unwrap_or((String::new(),String::new(),Phase::Completed));
            ui.set_active_id(id.into());ui.set_active_started(started.into());
            ui.set_active_phase(if phase.terminal(){String::new()}else{format!("{phase:?}")}.into());
            ui.set_can_pause(phase.can_pause());ui.set_can_resume(phase.can_resume());ui.set_can_stop(phase.can_stop());
        });
    }
    pub(super) fn poll_due(&self)->Option<Instant>{
        self.active.iter().chain(self.background_jobs.iter()).map(|a|a.due).min()
    }
    pub(super) fn background_due(&self)->Option<usize>{
        self.background_jobs.iter().enumerate().min_by_key(|(_,a)|a.due)
            .filter(|(_,a)|self.active.as_ref().is_none_or(|visible|a.due<visible.due)).map(|(i,_)|i)
    }
}

#[cfg(test)]
#[test]
fn switching_two_running_jobs_keeps_controls_and_polling_bound_to_start_identity()->Result<()>{
    let now=Instant::now();
    let mut s=super::State::new();
    let make=|id:&str|Active::start(&json!({"id":id,"started":"t","commandId":id,"status":"Running",
        "processed":0,"matches":0,"issues":0,"undetermined":0,"lastSequence":0}),id,now);
    s.active=Some(make("a")?);s.park_active();s.active=Some(make("b")?);
    s.job=Some("a".into());s.job_started=Some("stale".into());s.focus_job();
    assert!(s.active.is_none());assert_eq!(s.background_jobs.len(),2);
    s.job_started=Some("t".into());s.focus_job();
    let active=s.active.as_ref().unwrap();
    assert!(active.control_request("b","t",Control::Stop).is_none());
    assert!(active.control_request("a","t",Control::Stop).is_some());
    s.active.as_mut().unwrap().due=now+Duration::from_secs(1);
    assert_eq!(s.poll_due(),Some(now));assert_eq!(s.background_due(),Some(0));
    let mut paused=json!({"id":"b","started":"t","commandId":"b","status":"Paused",
        "processed":1,"matches":0,"issues":0,"undetermined":0,"lastSequence":1});
    assert!(s.prepare_open_job(&paused,now)?.phase.can_resume());
    assert!(s.background_jobs[0].phase.can_pause());
    paused["commandId"]=json!("a");
    assert!(s.prepare_open_job(&paused,now).is_err());
    s.job=Some("b".into());s.focus_job();
    assert_eq!(s.active.unwrap().id,"b");assert_eq!(s.background_jobs[0].id,"a");
    Ok(())
}
