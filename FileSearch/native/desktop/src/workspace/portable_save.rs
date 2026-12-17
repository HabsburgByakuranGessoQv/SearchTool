
//! Capture only the last displayed snapshot. A lost response may be queried by
//! operation ID, but must never trigger a second portableCreate.
use super::{count,field,new_id,require,summaries,Peer,Result,MAX_RECORDS,MAX_SESSIONS};
use crate::{result_scope::{Draft,Kind},result_query::Query,task_navigation::View};
use serde_json::{Value,json};
use std::{sync::atomic::{AtomicBool,Ordering},time::{Instant,Duration}};

const INVALID:&str="会话保存的任务、范围或当前视图无法确认。";
const MISMATCH:&str="会话保存回执与提交的任务、数量或范围不一致，请按原标识核对。";

struct Source {
    job:String, started:String, caption:String, boundary:u64, query:Query,
    selected:Vec<(String,u64)>, layout:Value,
}
pub(crate) struct Options {
    groups:bool,
    kind:Kind, history:bool, annotations:bool, layout:bool,
}
fn check(cancel:&AtomicBool)->Result<()> {
    require(!cancel.load(Ordering::Acquire),"已取消会话保存。")
}
impl Source {
    fn label(&self, index: usize) -> String {
        let caption = if self.caption.is_empty() { String::new() } else { format!(" · {}", self.caption) };
        let current = if index == 0 { "（当前）" } else { "" };
        format!("查找 {}{caption}{current} · 已选 {} 项", index + 1, crate::result_scope::formatted_count(self.selected.len() as u64))
    }
    fn capture(job:&str,started:&str,view:&View,layout:Value)->Result<Self>{
        require(super::valid_id(job) && (!view.query.has_marks() || view.query.mark_boundary().is_some()),INVALID)?;
        super::time(started)?;
        // Validate even for All/Filtered: the optional desktop layout carries the selection too.
        require(view.boundary <= i64::MAX as u64 && view.selection.count() as u64 <= MAX_RECORDS,INVALID)?;
        let mut selected = Vec::with_capacity(view.selection.count());
        for (id,n) in view.selection.scope_members() {
            let item = view.selection.item(id).ok_or(INVALID)?;
            require(super::valid_id(id) && (1..=view.boundary).contains(&n) &&
                item.snippet_source.job == job && item.snippet_source.item == id &&
                item.snippet_source.sequence == n, "会话所选项目与原任务或冻结结果范围不一致。")?;
            selected.push((id.to_owned(),n));
        }
        Ok(Self{job:job.into(),started:started.into(),caption:view.caption.clone(),boundary:view.boundary,query:view.query.clone(),selected,layout})
    }

    fn export(&self,peer:&mut Peer,options:&Options,remaining:u64,owned:&mut Vec<String>,cancel:&AtomicBool)->Result<Value>{
        check(cancel)?;
        let query=if options.kind==Kind::All {self.query.without_filters()} else {self.query.clone()};
        require(options.annotations || !query.has_marks(),"保存标记筛选范围必须包含处理标记；请勾选包含标记，或选择全部范围。")?;
        let request=query.request(&self.job,Some(self.boundary),None,1);
        let expected=if options.kind==Kind::Selected {self.selected.len() as u64} else {
            let mut probe=request.clone();
            probe["sort"]=json!("sequence");
            probe["descending"]=json!(false);
            let page=peer.call("page",probe)?;
            require(count(&page,"boundary")?==self.boundary &&
                query.response_mark_boundary(&page)?==query.mark_boundary(),INVALID)?;
            count(&page,"total")?
        };
        require(expected<=remaining,"多个会话的结果总数超过保存上限，请减少范围。")?;
        let scope=if expected==0 {Value::Null} else {
            check(cancel)?;
            let draft=Draft::export(peer,options.kind,&request,expected,
                self.selected.iter().map(|(id,n)|(id.as_str(),*n)))?;
            check(cancel)?;
            let id=new_id()?;
            owned.push(id.clone());
            draft.publish_cancellable(peer,&id,cancel)?
        };
        let mut session=json!({"jobId":self.job,"boundary":self.boundary,"selectionKind":options.kind,
            "expectedCount":expected,"scope":scope,"query":request,"includeHistory":options.history,
            "view":options.layout.then_some(&self.layout)});
        if options.annotations {
            session["includeAnnotations"]=json!(true);
            if let Some(n)=self.query.mark_boundary(){session["annotationBoundary"]=json!(n);}
        }
        Ok(session)
    }
}

struct Pending {
    command:Value,
    started:Vec<(String,String)>,
}
impl Pending {
    fn validate(&self,receipt:&Value)->Result<()> {
        let command=&self.command;
        let (active,sessions)=summaries(receipt,field(command,"operationId")?,&Value::Null)?;
        let header=&receipt["integrity"]["header"];
        let sources=command["sessions"].as_array().ok_or(INVALID)?;
        require(header["kind"]==command["kind"] && header["activeJobId"]==active &&
            command["activeJobId"]==active && header["searchGroups"]==command["searchGroups"] &&
            sources.len()==sessions.len(),MISMATCH)?;
        for (session,row) in sessions.iter().zip(receipt["sessions"].as_array().ok_or(MISMATCH)?) {
            let source=sources.iter().find(|s|s["jobId"]==session.id).ok_or(MISMATCH)?;
            let format=match source["query"]["issueGroup"].as_str(){
                Some("AccessBlocked"|"SourceMissing"|"UnsupportedFormat"|"UnknownReadFailure")=>18,
                Some(_)=>16,None=>1,
            };
            require(count(header,"format")?>=format &&
                self.started.iter().any(|(id,t)|id==&session.id && t==&session.started) &&
                source["expectedCount"]==session.count && source["selectionKind"]==session.kind &&
                row["includesHistory"]==source["includeHistory"] &&
                session.annotation_boundary.is_some()==(source["includeAnnotations"]==true) &&
                source["annotationBoundary"].as_u64().is_none_or(|n|Some(n)==session.annotation_boundary),MISMATCH)?;
        }
        Ok(())
    }
}

use crate::{SearchWindow,task_navigation::Position,State};
use slint::ComponentHandle;

pub(crate) struct Frame {width:f32,height:f32,columns:String}
impl Frame {
    fn capture(ui:&SearchWindow)->Self {
        let window=ui.window();
        let size=window.size().to_logical(window.scale_factor());
        Self{width:size.width,height:size.height,columns:ui.get_portable_columns().into()}
    }
    fn layout(&self,job:&str,view:&View,current:bool)->Value {
        let Ok(Value::Array(columns))=serde_json::from_str(&self.columns) else{return Value::Null};
        let offset=(-view.position.scroll.0).max(0.);
        if columns.len()!=10 || !(1.0..=32768.0).contains(&self.width) ||
            !(1.0..=32768.0).contains(&self.height) || offset>10000000. {return Value::Null;}
        let member=|(id,n):(&str,u64)|json!({"itemId":id,"sequence":n});
        let selected=view.selection.scope_members().take(4097).map(member).collect::<Vec<_>>();
        if selected.len()>4096 {return Value::Null;}
        let (first,active)=view.saved_rows(current);
        let mut value=json!({"kind":"filesearch.saved-view","version":2,"jobId":job,"boundary":view.boundary,
            "windowWidth":self.width,"windowHeight":self.height,"columns":columns,"detailsVisible":view.position.enabled,
            "horizontalOffset":offset,"selected":selected,"active":active.map(member)});
        if let Some(row)=first {value["pageFirst"]=member(row);}
        if value.to_string().len()>256*1024 {return Value::Null;}
        value
    }
}

#[derive(Default)]
pub(crate) struct Book {
    sources:Vec<Source>, multiple:bool,pending:Option<Pending>,unreleased:Vec<String>,
}
impl Book {
    fn capture(state:&State,position:Position,frame:Frame,multiple:bool)->Result<Vec<Source>>{
        require(state.comparison.is_none() && state.total.is_some(),INVALID)?;
        let job=state.job.as_deref().ok_or(INVALID)?;
        let started=state.job_started.as_deref().ok_or(INVALID)?;
        let current=View::capture(state,position).ok_or("当前结果视图已变化或超过可保留大小，请刷新后重试。")?;
        let mut sources=vec![Source::capture(job,started,&current,frame.layout(job,&current,true))?];
        if multiple {
            for (id,time,view) in state.navigation.retained_views() {
                if sources.len()==MAX_SESSIONS {break;}
                if !sources.iter().any(|source|source.job==id){
                    sources.push(Source::capture(id,time,view,frame.layout(id,view,false))?);
                }
            }
        }
        Ok(sources)
    }
    fn submit(&mut self,peer:&mut Peer,history:&crate::session_history::History,chosen:&[bool],options:Options,cancel:&AtomicBool,id:String)->Result<String>{
        require(self.pending.is_none() && self.unreleased.is_empty() && chosen.len()==self.sources.len(),INVALID)?;
        let jobs=self.sources.iter().zip(chosen).filter(|(_,b)|**b)
            .map(|(s,_)|(s.job.clone(),s.started.clone())).collect::<Vec<_>>();
        require(!jobs.is_empty(),"请至少勾选一个会话。")?;
        let groups=options.groups.then(||history.portable(&jobs)).transpose()?;
        let mut sessions=Vec::new();
        let mut started=Vec::new();
        let mut remaining=MAX_RECORDS;
        for (source,_) in self.sources.iter().zip(chosen).filter(|(_,checked)|**checked) {
            require(!options.layout || source.layout.is_object(),"保存布局超出支持范围。可取消保存布局，仅保存结果。")?;
            let session=source.export(peer,&options,remaining,&mut self.unreleased,cancel)?;
            remaining-=count(&session,"expectedCount")?;
            sessions.push(session);
            started.push((source.job.clone(),source.started.clone()));
        }
        let active=&started.first().ok_or("请至少勾选一个会话。")?.0;
        let mut command=json!({"operationId":id,"kind":if self.multiple {"Workspace"}else{"Session"},
            "activeJobId":active,"sessions":sessions});
        if let Some(groups)=groups{command["searchGroups"]=groups;}
        require(serde_json::to_vec(&command)?.len()<=512*1024,"会话视图信息过大，请减少保存的视图或任务数量。")?;
        check(cancel)?;
        self.pending=Some(Pending{command:command.clone(),started});
        let receipt=peer.call("portableCreate",command)?;
        self.confirm(receipt)
    }
    fn confirm(&mut self,receipt:Value)->Result<String>{
        let pending=self.pending.as_ref().ok_or(INVALID)?;
        pending.validate(&receipt)?;
        let id=field(&pending.command,"operationId")?.to_owned();
        let sessions=pending.command["sessions"].as_array().ok_or(INVALID)?;
        let total=sessions.iter().try_fold(0u64,|sum,s| -> Result<u64> {
            sum.checked_add(count(s,"expectedCount")?).ok_or_else(||MISMATCH.into())
        })?;
        let message=format!("已保存 {} 个会话、{} 项结果。\n保存标识：{id}",sessions.len(),crate::result_scope::formatted_count(total));
        self.pending=None;
        self.sources.clear();
        Ok(message)
    }
    fn reconcile(&mut self,peer:&mut Peer)->Result<String>{
        let id=field(&self.pending.as_ref().ok_or(INVALID)?.command,"operationId")?;
        let receipt=peer.call("portableImportReceipt",json!({"id":id,"stamp":null}))?;
        require(!receipt.is_null(),"尚未查到此标识的保存回执，请稍后再核对。")?;
        self.confirm(receipt)
    }
    fn release(&mut self,peer:&mut Peer){
        let deadline=Instant::now()+Duration::from_secs(8);
        self.unreleased.retain(|id|{
            let mut method="cancelStart";
            while Instant::now()<deadline {
                let Ok(reply)=peer.call(method,json!({"commandId":id})) else {return true};
                if reply["commandId"]!=id.as_str() || !reply["jobId"].is_null(){return true;}
                match reply["state"].as_str(){
                    Some("Cancelled")=>return false,
                    Some("Preparing"|"Cancelling")=>{
                        method="startReceipt";
                        std::thread::sleep(Duration::from_millis(100));
                    }
                    _=>return true,
                }
            }
            true
        });
    }
}

use crate::{Command,PortableSaveWindow,desktop_shell,post,submit};
use std::sync::{Arc,mpsc::SyncSender};
use slint::{Weak,Model,ModelRc,VecModel,SharedString,winit_030::WinitWindowAccessor};
pub(crate) enum Action {
    End(String), Open(Position,Frame,bool), Save(Vec<bool>,Options,Arc<AtomicBool>,String), Reconcile, Close,
}
pub(crate) fn execute(action:Action,state:&mut State,peer:&mut Peer,weak:&Weak<SearchWindow>){
    let book=&mut state.portable_save;
    let result=match action {
        Action::Open(position,frame,multiple)=>{
            if book.pending.is_some() || !book.unreleased.is_empty() {
                crate::status(weak,"上次保存仍需核对或释放范围。".into());
                return;
            }
            book.sources.clear();
            match Book::capture(state,position,frame,multiple){
                Ok(sources)=>{
                    let labels=sources.iter().enumerate().map(|(i,s)|s.label(i)).collect::<Vec<_>>();
                    state.portable_save.sources=sources;
                    state.portable_save.multiple=multiple;
                    post(weak,move|ui|ui.invoke_portable_save_ready(ModelRc::new(VecModel::from(
                        labels.into_iter().map(SharedString::from).collect::<Vec<_>>())),multiple));
                }
                Err(e)=>crate::status(weak,e.to_string()),
            }
            return;
        }
        Action::Close=>{book.sources.clear();return;}
        Action::Save(chosen,options,cancel,id)=>book.submit(peer,&state.sessions,&chosen,options,&cancel,id.clone())
            .map_err(|e| -> Box<dyn std::error::Error> {
                if book.pending.is_none() { format!("{e}\n保存标识：{id}").into() } else { e }
            }),
        Action::End(id)=>{
            if book.pending.as_ref().is_some_and(|p|p.command["operationId"]==id) {
                book.pending=None;book.sources.clear();
                Ok(format!("已结束自动核对，原保存包仍可从目录查看。原保存标识：{id}"))
            }else{Err("保存标识已变化，请重新打开菜单。".into())}
        }
        Action::Reconcile if book.pending.is_some()=>book.reconcile(peer),
        Action::Reconcile=>Ok("已核对临时范围。".to_owned()),
    };
    book.release(peer);
    let pending=book.pending.is_some();
    let operation=book.pending.as_ref().and_then(|p|p.command["operationId"].as_str()).unwrap_or_default().to_owned();
    let cleanup=!book.unreleased.is_empty();
    let completed=result.is_ok() && book.sources.is_empty();
    let mut notice=result.unwrap_or_else(|e|e.to_string());
    if let Some(saved)=&book.pending {
        notice=format!("保存结果尚未确认，请按原标识 {} 核对。取消、超时或丢失回复都不能证明未保存，不自动重复保存。{}",saved.command["operationId"].as_str().unwrap_or_default(),notice);
    }
    if cleanup {notice.push_str(" 部分临时范围未确认释放，请重试释放范围。");}
    post(weak,move|ui|{
        ui.set_busy(false);
        ui.set_portable_save_pending(pending || cleanup);
        ui.set_portable_save_id(operation.into());
        ui.set_status(notice.clone().into());
        ui.invoke_portable_save_finished(notice.into(),pending,cleanup,completed);
    });
}

pub(crate) fn wire(ui:&SearchWindow,window:&PortableSaveWindow,tx:&SyncSender<Command>){
    let _=window.window().has_winit_window();
    let cancel=Arc::new(AtomicBool::new(false));
    let owner=ui.as_weak();let sender=tx.clone();
    ui.on_prepare_portable_save(move|multiple|if let Some(ui)=owner.upgrade(){
        if ui.get_owned_dialog_open() || ui.get_exit_pending() || ui.get_portable_save_pending() || ui.get_section()!=0{return;}
        submit(&ui,&sender,Command::PortableSave(Action::Open(Position::capture(&ui),Frame::capture(&ui),multiple)));
    });
    let owner=ui.as_weak();let sender=tx.clone();
    ui.on_reconcile_portable_save(move||if let Some(ui)=owner.upgrade(){
        if ui.get_portable_save_pending() && !ui.get_owned_dialog_open() && !ui.get_exit_pending(){
            submit(&ui,&sender,Command::PortableSave(Action::Reconcile));
        }
    });
    let owner=ui.as_weak();let dialog=window.as_weak();
    ui.on_portable_save_ready(move|labels,multiple|{
        let (Some(ui),Some(window))=(owner.upgrade(),dialog.upgrade()) else{return;};
        if ui.get_owned_dialog_open() || ui.get_exit_pending() || ui.get_section()!=0 {return;}
        window.set_ui_font(ui.get_ui_font());
        window.set_dark(ui.get_dark());
        window.set_multiple(multiple);
        window.set_working(false);window.set_pending(false);window.set_cleanup(false);window.set_completed(false);
        window.set_closing(false);
        window.set_notice("打开后可只读查看已保存的结果。原文件副本和预览正文不随结果保存。".into());
        window.set_chosen(ModelRc::new(VecModel::from((0..labels.row_count()).map(|i|i==0).collect::<Vec<_>>())));
        window.set_labels(labels);
        window.set_groups(false);window.set_scope(1);window.set_annotations(true);window.set_layout(true);window.set_history(false);
        ui.set_owned_dialog_open(true);
        if let Err(e)=desktop_shell::show_owned_window(&ui,window.window()){
            ui.set_owned_dialog_open(false);
            ui.set_status(format!("无法打开会话保存窗口：{e}").into());
            ui.invoke_focus_saved_menu();
        }
    });
    let dialog=window.as_weak();
    ui.on_portable_save_finished(move|notice,pending,cleanup,completed|if let Some(window)=dialog.upgrade(){
        window.set_working(false);window.set_pending(pending);window.set_cleanup(cleanup);
        window.set_completed(completed);window.set_notice(notice);
        if window.get_closing() { window.invoke_dismiss(); }
    });
    for reconcile in [false,true]{
        let owner=ui.as_weak();let dialog=window.as_weak();let sender=tx.clone();let cancel=cancel.clone();
        let run=move||{
            let (Some(ui),Some(window))=(owner.upgrade(),dialog.upgrade()) else{return;};
            if !ui.get_owned_dialog_open() || window.get_working() || ui.get_busy() || ui.get_exit_pending(){return;}
            cancel.store(false,Ordering::Release);
            let id=if reconcile { ui.get_portable_save_id().to_string() } else {
                match new_id() {
                    Ok(id)=>id,
                    Err(e)=>{window.set_notice(e.to_string().into());return;}
                }
            };
            let action=if reconcile {Action::Reconcile} else {
                let kind=match window.get_scope(){0=>Kind::All,1=>Kind::Filtered,2=>Kind::Selected,_=>return};
                Action::Save(window.get_chosen().iter().collect(),Options{kind,groups:window.get_groups(),annotations:window.get_annotations(),
                    layout:window.get_layout(),history:window.get_history()},cancel.clone(),id.clone())
            };
            submit(&ui,&sender,Command::PortableSave(action));
            window.set_working(ui.get_busy());
            let message=if reconcile {"正在核对保存状态…"}else{"正在准备冻结范围并保存会话…"};
            window.set_operation_id(id.clone().into());
            window.set_notice(if !ui.get_busy(){ui.get_status()}else if id.is_empty(){message.into()}
                else{format!("{message}\n保存标识：{id}").into()});
        };
        if reconcile {window.on_reconcile(run);}else{window.on_save(run);}
    }
    let dialog=window.as_weak();
    window.on_stop(move||if let Some(window)=dialog.upgrade(){
        cancel.store(true,Ordering::Release);
        window.set_notice(format!("已请求取消。如果已提交，将等待原操作回执。\n保存标识：{}", window.get_operation_id()).into());
    });
    let owner=ui.as_weak();let dialog=window.as_weak();let sender=tx.clone();
    window.on_dismiss(move||{
        let (Some(ui),Some(window))=(owner.upgrade(),dialog.upgrade()) else{return;};
        if window.get_working(){
            if !window.get_closing() { window.set_closing(true); window.invoke_stop(); }
            return;
        }
        window.set_closing(false);
        desktop_shell::hide_owned_window(&ui,window.window());
        ui.set_owned_dialog_open(false);
        window.set_labels(Default::default());window.set_chosen(Default::default());
        submit(&ui,&sender,Command::PortableSave(Action::Close));
        ui.invoke_focus_saved_menu();
        crate::finish_deferred_session_notice(&ui);
    });
    let dialog=window.as_weak();
    window.window().on_close_requested(move||{
        if let Some(window)=dialog.upgrade(){window.invoke_dismiss();}
        slint::CloseRequestResponse::KeepWindowShown
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn save_source_rejects_foreign_or_later_selected_rows_before_submission() {
        let mut state=State::new();
        state.boundary=Some(3);
        let row=crate::result_selection::tests::item("selected",3);
        state.selection.set(&[row],Some("selected"),true).unwrap();
        let capture=|state:&State,job:&str| {
            let view=View::capture(state,Position{revision:state.page_revision.to_string(),..Default::default()}).unwrap();
            Source::capture(job,"2026-12-13T01:00:00+08:00",&view,Value::Null)
        };
        assert_eq!(capture(&state,"job").unwrap().selected,vec![("selected".to_owned(),3)]);
        assert!(capture(&state,"other").is_err());
        state.boundary=Some(2);
        assert!(capture(&state,"job").is_err());
    }

    #[test]
    fn reconcile_empty_selection_only_on_exact_receipt()->Result<()>{
        let id="a".repeat(32);
        let t="2026-12-13T01:00:00+08:00";
        let command=json!({"operationId":id,"activeJobId":"j","kind":"Session","sessions":[{
            "jobId":"j","selectionKind":"Selected","expectedCount":0,"includeHistory":false,
            "includeAnnotations":true,"annotationBoundary":7,"query":{"issueGroup":"AccessBlocked"}
        }]});
        let mut book=Book{pending:Some(Pending{command,started:vec![("j".into(),t.into())]}),..Default::default()};
        let receipt=json!({"id":id,"integrity":{"bytes":12,"sessions":1,"records":0,"includedResults":0,"sha256":"A".repeat(64),
            "header":{"id":id,"savedAt":t,"kind":"Session","sessionCount":1,"activeJobId":"j","format":18}},
            "sessions":[{"jobId":"j","started":t,"includedCount":0,"selectionKind":"Selected","includesHistory":false,"annotationBoundary":7}]});
        for (key,value) in [("/id",json!("b".repeat(32))),("/integrity/header/format",json!(16)),
            ("/integrity/header/format",json!(25)),("/integrity/header/id",json!("0".repeat(32))),
            ("/integrity/header/savedAt",json!("0001-01-01T00:00:00Z")),("/integrity/records",json!(1000001)),
            ("/sessions/0/started",json!("2026-12-13T01:00:01+08:00")),("/sessions/0/includesHistory",json!(true)),
            ("/sessions/0/annotationBoundary",json!(8)),("/sessions/0/selectionKind",json!("Filtered"))] {
            let mut invalid=receipt.clone();*invalid.pointer_mut(key).unwrap()=value;
            assert!(book.confirm(invalid).is_err() && book.pending.is_some());
        }
        assert_eq!(book.confirm(receipt)?,format!("已保存 1 个会话、0 项结果。\n保存标识：{id}"));
        assert!(book.pending.is_none());
        Ok(())
    }
}