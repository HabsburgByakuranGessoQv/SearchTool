
//! Independent, bounded edits for sessions which do not yet have a Host job.
use crate::{State,SearchWindow,SearchInput,Command,Result,require,new_guid,task_edits::{TaskEdits,Prepared},
    task_navigation::{self,Position},capture_edit,prepare_saved_task_form,PreparedTaskForm,BodyInput,scan_conditions,
    install_saved_task_form,render_current_form,Policy,post,desktop_shell,submit};
use slint::{ComponentHandle,Weak,ModelRc,VecModel};
use std::{path::Path,sync::mpsc::SyncSender};
const GONE:&str="此未扫描会话已经关闭，请重新打开菜单。";

#[derive(Clone)]
struct Entry {id:String,created:String,label:String}
#[derive(Default)]
pub(super) struct Book {activity:Option<Choices>,edits:TaskEdits,entries:Vec<Entry>,active:Option<String>}
pub(super) struct Action {mode:i32,id:String,input:SearchInput,position:Position}

fn empty()->PreparedTaskForm {
    let conditions=scan_conditions::Conditions::default();
    let input=SearchInput{body:BodyInput::restored(&conditions,scan_conditions::Body::Words(vec![]),false),
        locations:Some(String::new()),advanced:conditions.draft.clone(),recursive:true,rules:Default::default()};
    PreparedTaskForm{scope:None,scope_needs_write:false,dynamic_locations:Default::default(),conditions,
        result_scope:None,live:None,valid:true,input}
}
fn encode(entry:&Entry,form:&PreparedTaskForm)->Result<Prepared>{
    let draft=crate::TaskFormRef{scope:&form.scope,scope_needs_write:form.scope_needs_write,
        dynamic_locations:&form.dynamic_locations,conditions:&form.conditions,result_scope:&form.result_scope,
        live:&form.live,valid:form.valid,input:form.input.edit_snapshot()?};
    Ok(TaskEdits::preview_with(&entry.id,&entry.created,|out|serde_json::to_writer(out,&draft).map_err(|e|e.to_string()))?)
}
impl Book {
    fn entry(&self,id:&str)->Result<&Entry>{self.entries.iter().find(|e|e.id==id).ok_or_else(||GONE.into())}
    pub fn group(&self)->Option<(&str,&str)>{
        let e=self.entry(self.active.as_deref()?).ok()?;
        Some((&e.id,&e.label))
    }
    pub fn prepare_leave(state:&State,input:&SearchInput)->Result<Option<Prepared>>{
        let Some(id)=state.blanks.active.as_deref() else{return Ok(None);};
        require(state.job.is_none(),"未扫描会话身份无法确认，未切换。")?;
        let entry=state.blanks.entry(id)?;
        let edit=capture_edit(state,input,id,&entry.created)
            .map_err(|e|format!("当前未扫描会话尚不能安全暂存，未丢弃输入。请修正输入，或明确清空本会话后再切换。{e}"))?;
        state.blanks.edits.check(&edit)?;
        Ok(Some(edit))
    }
    pub fn leave(&mut self,edit:Option<Prepared>)->Result<()>{
        if let Some(edit)=edit {self.edits.commit(edit)?;}
        self.active=None;
        Ok(())
    }
    fn remove(&mut self,id:&str){
        self.edits.remove(id);self.entries.retain(|e|e.id!=id);
    }
    pub fn consume(&mut self){if let Some(id)=self.active.take(){self.remove(&id);}}
    pub fn menu(&self,unowned:bool,weak:&Weak<SearchWindow>){
        let entries=self.entries.clone();let current=self.active.clone();
        post(weak,move|ui|{
            let rows=entries.into_iter().map(|entry|crate::SessionTaskEntry{
                current:current.as_ref()==Some(&entry.id),key:entry.id.into(),started:entry.created.into(),caption:entry.label.into()
            }).collect::<Vec<_>>();
            ui.set_blank_adopt(unowned && current.is_none());
            ui.set_blank_current(current.unwrap_or_default().into());
            ui.set_blank_entries(ModelRc::new(VecModel::from(rows)));
        });
    }
}

pub(super) fn execute(action:Action,s:&mut State,root:&Path,policy:&Policy,weak:&Weak<SearchWindow>)->Result<()>{
    let Action{mode,id,input,position}=action;
    require(s.comparison.is_none() && s.previous_form.is_none(),"请先完成或返回当前条件表单。")?;
    let active=s.blanks.active.as_deref()==Some(id.as_str());
    if mode==2 {
        s.blanks.entry(&id)?;
        require(!active,"当前未扫描会话不能直接关闭。")?;
        s.blanks.remove(&id);
        crate::status(weak,"已关闭未扫描会话，未删除查找任务。".into());
        return Ok(());
    }
    let unowned=s.job.is_none() && s.blanks.active.is_none();
    let mut writes=Vec::new();
    if mode!=3 {if let Some(edit)=Book::prepare_leave(s,&input)?{writes.push(edit);}}
    let (entry,prepared)=match mode {
        0=>{
            require(s.blanks.entries.len()<32,"未扫描会话已达32个，请先明确关闭不用的会话。")?;
            let now=chrono::Local::now();
            let entry=Entry{id:new_guid()?,created:now.to_rfc3339(),label:format!("未扫描 · {} · {}",now.format("%H:%M:%S"),s.blanks.entries.len()+1)};
            let form=if unowned {
                let edit=capture_edit(s,&input,&entry.id,&entry.created)?;
                let saved=prepare_saved_task_form(serde_json::from_value(edit.read(&entry.id,&entry.created)?)?)?;
                writes.push(edit);saved
            }else{
                let form=empty();writes.push(encode(&entry,&form)?);form
            };
            (entry,form)
        }
        1=>{
            require(!unowned,"请先保留当前条件为未扫描会话，再切换。")?;
            require(!active,GONE)?;
            let entry=s.blanks.entry(&id)?.clone();
            let saved=s.blanks.edits.get(&id,&entry.created)?.ok_or(GONE)?;
            (entry,prepare_saved_task_form(serde_json::from_value(saved)?)?)
        }
        3=>{
            require(active && s.job.is_none(),GONE)?;
            let entry=s.blanks.entry(&id)?.clone();
            let form=empty();writes.push(encode(&entry,&form)?);(entry,form)
        }
        _=>return Err(GONE.into())
    };
    publish(s,root,policy,weak,entry,prepared,writes,vec![],input,position,mode)
}

fn publish(s:&mut State,root:&Path,policy:&Policy,weak:&Weak<SearchWindow>,entry:Entry,prepared:PreparedTaskForm,
    writes:Vec<Prepared>,extras:Vec<Entry>,input:SearchInput,position:Position,mode:i32)->Result<()>{
    let unowned=s.job.is_none() && s.blanks.active.is_none();
    s.blanks.edits.check_batch(&writes)?;
    let mut journal=s.navigation.clone();
    if let Some((job,time,view))=task_navigation::source(s,position){
        journal.commit(Some((job.clone(),time.clone(),view)),&job,&time,None)?;
        if s.task_form_baseline.as_ref().is_some_and(|baseline|
            crate::current_task_comparison(s,&input).is_ok_and(|current|current==*baseline)){
            s.task_edits.remove_matching(&job,&time);
        }else{
            let edit=crate::preview_task_edit(s,&input)?;
            s.task_edits.commit(edit)?;
        }
    }else{require(s.job.is_none(),"当前任务身份尚未确认。")?;}
    for edit in writes{s.blanks.edits.commit(edit)?;}
    s.blanks.active=Some(entry.id.clone());
    s.blanks.entries.extend(extras);
    if mode==0 || mode==4 {s.blanks.entries.push(entry.clone());}
    s.navigation=journal;
    s.select(String::new(),false,false);s.job=None;
    s.focus_job();s.publish_controls(weak);
    s.navigation.publish(s,weak);
    let input=install_saved_task_form(s,prepared);
    s.index.invalidate_query(weak);s.render_dynamic_locations(weak);
    let message=if mode==4 {"已恢复为新的未扫描会话，未启动扫描。"}else if mode==3 {"已清空此未扫描会话的条件，未启动扫描。"}else if unowned {"已保留当前条件为未扫描会话，没有开始扫描。"}
        else{"已切换未扫描会话；原任务继续保持原状态，未停止或重新扫描。"};
    render_current_form(s,root,policy,weak,input,message);
    post(weak,move|u|{
        crate::clear_result_display(&u,false,false);
        u.set_section(0);u.set_compact_pane(0);u.set_scan_status(entry.label.into());
        u.set_task_conditions_modified(false);u.set_task_conditions_text(Default::default());
        u.set_preview_note("此会话尚未扫描；开始后才会产生独立任务和结果。".into());
        u.invoke_focus_saved_menu();
    });
    Ok(())
}

pub(super) fn wire(ui:&SearchWindow,tx:&SyncSender<Command>){
    let owner=ui.as_weak();let sender=tx.clone();
    ui.on_blank_session(move|mode,id,label|if let Some(ui)=owner.upgrade(){
        if ui.get_busy() || ui.get_exit_pending() || ui.get_owned_dialog_open() || ui.get_section()!=0{return;}
        let answer=match mode {
            2=>desktop_shell::confirm_warning_no(ui.window(),"关闭未扫描会话",
                &format!("关闭“{label}”并丢弃其尚未扫描的条件？\n不删除任何扫描任务或已保存条件文件。")),
            3=>desktop_shell::confirm_warning_no(ui.window(),"清空未扫描会话",
                "丢弃当前未扫描会话的所有查找条件，恢复空白默认条件？\n公共过滤设置不变，不启动或停止扫描。"),
            _=>Ok(true),
        };
        match answer {
            Ok(true) if !ui.get_exit_pending()=>submit(&ui,&sender,Command::Blank(Action{
                mode,id:id.into(),input:SearchInput::from_ui(&ui),position:Position::capture(&ui)
            })),
            Err(e)=>ui.set_status(e.to_string().into()),
            _=>ui.invoke_focus_saved_menu(),
        }
    });
}

use crate::{Peer,result_export::{self,Target,FileTarget,Format},folder_picker,history_tasks::{Review,EditableForm}};
use std::path::PathBuf;
pub(super) enum FileAction {
    Prepare(i32,Vec<String>,SearchInput,Position,SyncSender<Command>),
    Write(FileTarget,Vec<u8>,snapshot::Protection,Format),
    Choose(String,Vec<bool>,bool,SyncSender<Command>),
    Import(Import),
}
pub(super) struct Import {
    batch:bool,input:SearchInput,position:Position,entries:Vec<Entry>,writes:Vec<Prepared>,
    original:Option<Entry>,target:Option<PreparedTaskForm>,
}
fn form_for_restore(mut form:EditableForm)->PreparedTaskForm{
    let recursive=form.recursive;
    let (dynamic_locations,locations)=match form.live.as_ref().and_then(crate::dynamic_locations::Draft::restored){
        Some((draft,text))=>{form.live=None;(draft,Some(text))},
        None=>(Default::default(),None),
    };
    let input=SearchInput{body:BodyInput::restored(&form.conditions,form.body,form.match_case),
        locations,advanced:form.conditions.draft.clone(),recursive,rules:form.rules};
    PreparedTaskForm{scope:form.scope,scope_needs_write:false,dynamic_locations,
        conditions:form.conditions,result_scope:None,live:form.live,valid:true,input}
}
pub(super) fn load_form(s:&mut State,form:EditableForm,root:&Path,policy:&Policy,weak:&Weak<SearchWindow>,message:&str){
    let prepared=form_for_restore(form);
    let input=install_saved_task_form(s,prepared);
    s.index.invalidate_query(weak);
    s.render_dynamic_locations(weak);
    render_current_form(s,root,policy,weak,input,message);
}

fn prepare_import(s:&State,paths:&[String],batch:bool,input:SearchInput,position:Position,
    root:&Path,policy:&Policy,peer:&mut Peer)->Result<Import>{
    let unowned=s.job.is_none() && s.blanks.active.is_none();
    require((1..=32).contains(&paths.len()) && (batch || paths.len()==1),"请选择1至32个不重复的条件文件。")?;
    require(s.blanks.entries.len()+paths.len()+usize::from(unowned)<=32,"恢复后未扫描会话将超过32个，未加入任何会话。")?;
    let mut entries=vec![];let mut writes=vec![];let mut target=None;
    let original=if unowned {
        let entry=Entry{id:new_guid()?,created:chrono::Local::now().to_rfc3339(),label:"恢复前的未扫描条件".into()};
        writes.push(capture_edit(s,&input,&entry.id,&entry.created)?);
        Some(entry)
    }else{None};
    if let Some(current)=Book::prepare_leave(s,&input)?{writes.push(current);}
    for (i,path) in paths.iter().enumerate(){
        require(!paths[..i].iter().any(|other|crate::search_favorites::same(path,other)),"请选择不重复的条件文件。")?;
        let review=Review::load(|op,p|peer.call(op,p),root,policy,path)?;
        require(review.request["resultScope"].is_null() && review.request["isRuleTrial"]!=true,
            "不能把结果范围或规则试用恢复成独立查找会话。")?;
        let form=form_for_restore(review.editable(|op,p|peer.call(op,p),root,policy)?);
        let now=chrono::Local::now();
        let label=if batch {format!("批量条件恢复 · {} · {}",now.format("%H:%M:%S"),i+1+usize::from(unowned))}
            else{format!("条件恢复 · {}",now.format("%H:%M:%S"))};
        let entry=Entry{id:new_guid()?,created:now.to_rfc3339(),label};
        writes.push(encode(&entry,&form)?);
        s.blanks.edits.check_batch(&writes)?;
        entries.push(entry);
        if !batch {target=Some(form);}
    }
    Ok(Import{batch,input,position,entries,writes,original,target})
}
fn apply_import(mut import:Import,s:&mut State,root:&Path,policy:&Policy,weak:&Weak<SearchWindow>)->Result<()>{
    require(s.page_revision.to_string()==import.position.revision || (s.job.is_none() && import.position.revision.is_empty()),
        "当前任务已经变化，未恢复条件。")?;
    s.blanks.edits.check_batch(&import.writes)?;
    if !import.batch {
        return publish(s,root,policy,weak,import.entries.pop().ok_or(GONE)?,import.target.ok_or(GONE)?,
            import.writes,import.original.into_iter().collect(),import.input,import.position,4);
    }
    for edit in import.writes {s.blanks.edits.commit(edit)?;}
    if let Some(original)=import.original {
        s.blanks.active=Some(original.id.clone());s.blanks.entries.push(original);
    }
    let n=import.entries.len();
    s.blanks.entries.extend(import.entries);
    crate::status(weak,format!("已加入{n}个独立未扫描会话；当前表单未替换。请从未扫描会话菜单切换并核对后手动开始。"));
    Ok(())
}

fn prompt(weak:&Weak<SearchWindow>,sender:SyncSender<Command>,choose:impl FnOnce(&SearchWindow)->Result<Option<FileAction>>+Send+'static){
    post(weak,move|ui|{
        let ready=||!ui.get_exit_pending() && ui.get_section()==0 && ui.get_ready() && !ui.get_owned_dialog_open();
        let result=if ready(){choose(&ui)}else{Ok(None)};
        ui.set_busy(false);
        match result {
            Ok(Some(action)) if ready()=>submit(&ui,&sender,Command::ConditionPicker(action)),
            Err(e)=>{ui.set_status(e.to_string().into());ui.invoke_focus_saved_menu();}
            _=>ui.invoke_focus_saved_menu(),
        }
    });
}
pub(super) fn file_action(action:FileAction,s:&mut State,root:&Path,data:&Path,policy:&Policy,peer:&mut Peer,weak:&Weak<SearchWindow>)->Result<()>{
    match action {
        FileAction::Prepare(0,_,input,_,sender)=>{
            require(s.conditions_valid && s.result_scope.is_none(),"请先确认查找条件和具体位置。")?;
            let scope=crate::read_template_location(s,root,policy,&input,peer)?;
            let review=crate::capture_current_conditions(s,&input,&scope,peer,data,root,policy,weak)?;
            let bytes=review.condition_bytes(|op,p|peer.call(op,p),root,policy)?;
            let mut sources=snapshot::Protection::default();
            sources.paths=scope.roots;sources.add(&review);
            prompt(weak,sender,move|ui|{
                let Some(path)=folder_picker::save_file(ui.window(),&folder_picker::documents_dir()?,
                    "保存位置和查找条件（仅条件）","保存","查找条件.json","json","查找条件")? else{return Ok(None)};
                let Some(Target::File(file))=crate::result_export_dialog::file_target(ui,&path)? else{return Ok(None)};
                Ok(Some(FileAction::Write(file,bytes,sources,Format::Conditions)))
            });
        }
        FileAction::Prepare(1,paths,_,_,_)=>{
            require(paths.len()==1,"请选择一个查找条件文件。")?;
            let review=Review::load(|op,p|peer.call(op,p),root,policy,&paths[0])?;
            let form=review.editable(|op,p|peer.call(op,p),root,policy)?;
            load_form(s,form,root,policy,weak,"条件已打开，确认后可开始查找。");
            post(weak,|ui|{ui.set_busy(false);ui.invoke_focus_saved_menu();});
        }
        FileAction::Prepare(8,_,_,_,_)=>{
            s.recovery.reload(data)?;
            let pending=s.recovery.pending();
            post(weak,move|ui|{
                ui.set_busy(false);ui.set_recovery_pending(pending);
                ui.set_status(if pending {"上次活动条件已重新读取，可从会话菜单恢复。".into()}else{"没有待恢复的活动条件。".into()});
                ui.invoke_focus_saved_menu();
            });
        }
        FileAction::Prepare(mode @ 4..=7,paths,input,position,sender)=>{
            activity(mode,paths,input,position,s,root,data,policy,peer,weak,sender)?;
        }
        FileAction::Choose(key,chosen,open,sender)=>{
            choose_activity(key,chosen,open,s,root,data,policy,peer,weak,sender)?;
        }
        FileAction::Prepare(mode,paths,input,position,sender)=>{
            require(matches!(mode,2|3) && s.comparison.is_none() && s.previous_form.is_none(),"请先完成或返回当前条件表单。")?;
            let import=prepare_import(s,&paths,mode==3,input,position,root,policy,peer)?;
            prompt(weak,sender,move|ui|{
                let (title,text)=if mode==2 {("恢复为新会话","把文件中的查找条件和执行策略恢复为新的未扫描会话？\n当前任务、结果和有效编辑会保留。不会开始扫描、导入全局规则或恢复旧任务。首次窗口的现有表单也会保留为单独会话。".to_owned())}
                    else{("批量恢复条件",format!("将 {} 个条件文件恢复为独立的未扫描会话？当前表单保持不变，不启动扫描。",paths.len()))};
                Ok(desktop_shell::confirm_with_default_no(ui.window(),title,&text)?.then_some(FileAction::Import(import)))
            });
        }
        FileAction::Write(file,bytes,mut sources,format)=>{
            let dest=file.destination(root,policy,data,format)?;
            let _locked=sources.pin(peer,root,policy)?;
            dest.protect_sources(&sources.paths)?;
            result_export::publish(dest,&std::sync::atomic::AtomicBool::new(false),|file,_|{
                let mut output=result_export::Output::new(file)?;output.write(&bytes)?;
                let (bytes,sha)=output.finish()?;
                Ok(serde_json::json!({"bytes":bytes,"sha256":sha,"kind":"frozen-conditions"}))
            })?;
            post(weak,move|ui|{ui.set_status(if matches!(format,Format::Activity) {"已保存活动条件快照，不包含任务身份或执行进度。".into()}
                else{"已保存查找条件，不包含查找结果。".into()});ui.invoke_focus_saved_menu();});
        }
        FileAction::Import(import)=>apply_import(import,s,root,policy,weak)?,
    }
    Ok(())
}
pub(super) fn wire_files(ui:&SearchWindow,tx:&SyncSender<Command>){
    let owner=ui.as_weak();let sender=tx.clone();
    ui.on_condition_picker(move|mode|if let Some(ui)=owner.upgrade(){
        let ready=||!ui.get_busy() && !ui.get_exit_pending() && !ui.get_owned_dialog_open() && ui.get_section()==0;
        if !ready(){return;}
        let input=SearchInput::from_ui(&ui);let position=Position::capture(&ui);
        let pick=||->Result<Option<Vec<String>>>{
            if mode==6 {
                return Ok(folder_picker::pick_activity(ui.window(),&folder_picker::documents_dir()?)?
                    .map(|p|p.to_str().map(|v|vec![v.to_owned()]).ok_or("活动条件文件名无效。")).transpose()?);
            }
            let title=match mode {0|4|5|7|8=>return Ok(Some(vec![])),1=>"打开查找条件",2=>"从条件文件恢复为新会话",
                3=>"批量恢复条件为未扫描会话",_=>return Ok(None)};
            let Some(paths)=folder_picker::pick_conditions(ui.window(),&folder_picker::documents_dir()?,title,mode==3)? else{return Ok(None)};
            Ok(Some(paths.into_iter().map(|path|path.into_os_string().into_string().map_err(|_|"文件名包含无法读取的字符。")).collect::<std::result::Result<_,_>>()?))
        };
        match pick(){
            Ok(Some(paths)) if ready() && position.revision==ui.get_page_revision().as_str()=>
                submit(&ui,&sender,Command::ConditionPicker(FileAction::Prepare(mode,paths,input,position,sender.clone()))),
            Err(e)=>{ui.set_status(e.to_string().into());ui.invoke_focus_saved_menu();}
            _=>ui.invoke_focus_saved_menu(),
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    fn entry(i:usize)->Entry{Entry{id:format!("{i:032x}"),created:"2026-12-13T00:01:00+08:00".into(),label:format!("空白{i}")}}
    #[test]
    fn fresh_blank_does_not_inherit_dormant_text_or_locations()->Result<()>{
        let e=entry(1);
        let edit=encode(&e,&empty())?;
        let restored=prepare_saved_task_form(serde_json::from_value(edit.read(&e.id,&e.created)?)?)?;
        assert_eq!(restored.input.locations(),"");
        assert!(restored.input.body.terms.is_empty() && restored.input.body.pending.is_empty());
        assert!(restored.scope.is_none() && restored.live.is_none() && restored.result_scope.is_none());
        Ok(())
    }
    #[test]
    fn leave_is_reversible_until_acceptance_and_consumes_only_active()->Result<()>{
        let mut s=State::new();
        let a=entry(1);let b=entry(2);
        for e in [&a,&b]{s.blanks.edits.commit(encode(e,&empty())?)?;s.blanks.entries.push(e.clone());}
        s.blanks.active=Some(a.id.clone());
        let mut input=empty().input;
        input.body.pending="保留中文输入".into();
        let prepared=Book::prepare_leave(&s,&input)?;
        assert!(s.blanks.group().is_some());
        s.blanks.leave(prepared)?;
        let stored=s.blanks.edits.get(&a.id,&a.created)?.unwrap();
        assert_eq!(prepare_saved_task_form(serde_json::from_value(stored)?)?.input.body.pending,"保留中文输入");
        s.blanks.active=Some(b.id.clone());s.blanks.consume();
        assert!(s.blanks.entry(&a.id).is_ok() && s.blanks.entry(&b.id).is_err());
        assert!(s.blanks.edits.get(&b.id,&b.created)?.is_none());
        Ok(())
    }
    #[test]
    fn aggregate_limit_and_duplicate_rejected_before_commit()->Result<()>{
        let mut store=TaskEdits::default();
        let form=empty();
        for i in 1..32 {store.commit(encode(&entry(i),&form)?)?;}
        let before=store.identities();
        assert!(store.check_batch(&[encode(&entry(32),&form)?,encode(&entry(33),&form)?]).is_err());
        assert!(store.check_batch(&[encode(&entry(32),&form)?,encode(&entry(32),&form)?]).is_err());
        assert_eq!(store.identities(),before);
        Ok(())
    }
}

use crate::activity_snapshot as snapshot;
struct Choices {
    key:String, input:SearchInput, position:Position,
    candidates:Candidates,
}
enum Candidates {
    Save(Vec<(String,String)>),
    Restore{active:usize,forms:Vec<(Entry,Prepared)>,recovery:Option<Vec<usize>>},
}
fn decode_form(form:snapshot::Form,root:&Path,policy:&Policy,peer:&mut Peer)->Result<(Entry,Prepared)>{
            let review=Review::from_bytes(|op,p|peer.call(op,p),root,policy,"活动条件".into(),form.bytes)?
                .with_activity_spelling(form.location,peer,root,policy)?;
            require(review.request["resultScope"].is_null() && review.request["isRuleTrial"]!=true,"快照包含不支持的结果范围或规则试用。")?;
            let prepared=form_for_restore(review.editable(|op,p|peer.call(op,p),root,policy)?);
            let entry=Entry{id:new_guid()?,created:chrono::Local::now().to_rfc3339(),label:form.label};
            let encoded=encode(&entry,&prepared)?;
            Ok((entry,encoded))
}
fn current_for_activity(s:&State,input:&SearchInput)->Result<(Option<Entry>,Vec<Prepared>)>{
    let mut writes=vec![];
    if let Some(edit)=Book::prepare_leave(s,input)?{writes.push(edit);}
    let original=if s.job.is_none() && s.blanks.active.is_none(){
        let entry=Entry{id:new_guid()?,created:chrono::Local::now().to_rfc3339(),label:"批量恢复前的未扫描条件".into()};
        writes.push(capture_edit(s,input,&entry.id,&entry.created)?);
        Some(entry)
    }else{None};
    Ok((original,writes))
}

fn activity(mode:i32,paths:Vec<String>,input:SearchInput,position:Position,s:&mut State,root:&Path,data:&Path,policy:&Policy,
    peer:&mut Peer,weak:&Weak<SearchWindow>,sender:SyncSender<Command>)->Result<()>{
    require(s.comparison.is_none() && s.previous_form.is_none(),"请先完成或返回当前条件表单。")?;
    s.blanks.activity=None;
    if mode==4 {return save_snapshot(s,&input,vec![],root,data,policy,peer,weak,sender);}
    let mut labels=vec![];let mut sizes=vec![];
    let (candidates,active,count,capacity)=if mode==5{
        let edits=s.task_edits.identities().into_iter().filter(|(id,t)|s.job.as_ref()!=Some(id) && s.navigation.has(id,t)).collect::<Vec<_>>();
        require(!edits.is_empty(),"其他已打开任务没有有效暂存编辑；可使用普通活动条件快照保存当前表单。")?;
        let available=32usize.saturating_sub(s.blanks.entries.len()+usize::from(s.blanks.active.is_none()));
        require(available>0,"未扫描会话及当前表单已占满32项；请先明确关闭不用的未扫描会话，未截断保存。")?;
        for (job,t) in &edits{labels.push(s.sessions.activity_label(job,t)?);sizes.push(0);}
        (Candidates::Save(edits),-1,available,0)
    }else{
        let bytes=if mode==7 {s.recovery.verified(data)?}else{
        let path=Path::new(paths.first().ok_or("请选择活动条件快照。")?);
        let parent=crate::profile_copy::DirectoryBinding::open(path.parent().ok_or("活动条件目录无效。")?)?;
        if policy.preview(){policy.check_local(&parent.path)?;}
        else{require(parent.path==root.join("exports") || parent.path==root.join("imports"),"开发版仅允许专用导入或导出目录。")?;}
        let name=path.file_name().and_then(|v|v.to_str()).ok_or("无效文件名。")?;
        require(crate::package_entry::safe_relative(name) && parent.path.join(name)==path &&
            name.to_ascii_lowercase().ends_with(".fsactivity"),"请选择本机活动条件快照。")?;
        crate::condition_settings::read_bounded(path,snapshot::LIMIT as u64)?.ok_or("活动条件快照不存在。")?
        };
        let (forms,active)=snapshot::decode(&bytes)?;
        drop(bytes);
        let (original,writes)=current_for_activity(s,&input)?;
        let count=32usize.saturating_sub(s.blanks.entries.len()+usize::from(original.is_some()));
        let capacity=s.blanks.edits.remaining_after(&writes)?;
        let mut choices=vec![];let mut indices=vec![];
        let mut total=0;
        for (i,form) in forms.into_iter().enumerate(){
            if mode==7 && s.recovery.adopted(i){continue;}
            indices.push(i);
            let (entry,encoded)=decode_form(form,root,policy,peer)?;
            total+=encoded.size();
            require(total<=32*4*1024*1024,"活动条件展开后过大。")?;
            sizes.push(encoded.size() as i32);
            labels.push(format!("{}{}",entry.label,if i==active {"（保存时正在使用）"}else{""}));
            choices.push((entry,encoded));
        }
        let active=indices.iter().position(|i|*i==active).unwrap_or(usize::MAX);
        let recovery=(mode==7).then_some(indices);
        if mode==7 && choices.len()<=count && total<=capacity {
            let key=new_guid()?;
            let chosen=vec![true;choices.len()];
            s.blanks.activity=Some(Choices{key:key.clone(),input,position,candidates:Candidates::Restore{active,forms:choices,recovery}});
            return choose_activity(key,chosen,false,s,root,data,policy,peer,weak,sender);
        }
        (Candidates::Restore{active,forms:choices,recovery},if mode==7 {-1}else{active as i32},count,capacity)
    };
    let key=new_guid()?;
    s.blanks.activity=Some(Choices{key:key.clone(),input,position,candidates});
    post(weak,move|ui|{
        ui.set_busy(false);
        ui.invoke_activity_ready(key.into(),ModelRc::new(VecModel::from(labels.into_iter().map(slint::SharedString::from).collect::<Vec<_>>())),
            ModelRc::new(VecModel::from(sizes)),active,count as i32,capacity as i32,mode==5);
    });
    Ok(())
}

fn choose_activity(key:String,chosen:Vec<bool>,open:bool,s:&mut State,root:&Path,data:&Path,policy:&Policy,
    peer:&mut Peer,weak:&Weak<SearchWindow>,sender:SyncSender<Command>)->Result<()>{
    require(s.blanks.activity.as_ref().is_some_and(|c|c.key==key),GONE)?;
    let Choices{input,position,candidates,..}=s.blanks.activity.take().ok_or(GONE)?;
    if chosen.is_empty(){post(weak,|ui|ui.set_busy(false));return Ok(());}
    require(chosen.iter().any(|b|*b),"请先勾选要处理的条件。")?;
    match candidates{
        Candidates::Save(edits)=>{
            require(edits.len()==chosen.len(),GONE)?;
            let selected=edits.into_iter().zip(chosen).filter_map(|(edit,b)|b.then_some(edit)).collect();
            save_snapshot(s,&input,selected,root,data,policy,peer,weak,sender)
        }
        Candidates::Restore{active,forms,recovery}=>{
            require(forms.len()==chosen.len() && (!open || (recovery.is_none() && chosen.get(active)==Some(&true))),GONE)?;
            let mut adopted=vec![];
            if let Some(indices)=recovery {
                s.recovery.verified(data)?;
                adopted=indices.into_iter().zip(&chosen).filter_map(|(i,b)|(*b).then_some(i)).collect();
            }
            let (original,mut writes)=current_for_activity(s,&input)?;
            let mut entries=vec![];let mut selected=None;
            for (i,(entry,edit)) in forms.into_iter().enumerate(){
                if chosen[i]{if i==active{selected=Some(entry.id.clone());}entries.push(entry);writes.push(edit);}
            }
            require(s.blanks.entries.len()+entries.len()+usize::from(original.is_some())<=32,"未扫描会话已超过32个。")?;
            apply_import(Import{batch:true,input,position,entries,writes,original,target:None},s,root,policy,weak)?;
            if !adopted.is_empty(){
                s.recovery.mark(&adopted);
                let pending=s.recovery.pending();
                post(weak,move|ui|ui.set_recovery_pending(pending));
            }
            post(weak,|ui|ui.set_busy(false));
            if open {
                let id=selected.ok_or(GONE)?;
                post(weak,move|ui|ui.invoke_blank_session(1,id.into(),Default::default()));
            }
            Ok(())
        }
    }
}

fn save_snapshot(s:&State,input:&SearchInput,edits:Vec<(String,String)>,root:&Path,data:&Path,policy:&Policy,
    peer:&mut Peer,weak:&Weak<SearchWindow>,sender:SyncSender<Command>)->Result<()>{
    let selected=edits.len();
    let (bytes,sources,n)=prepare_snapshot(s,input,edits,root,data,policy,peer,weak,false)?;
    save_snapshot_dialog(bytes,sources,n,selected,weak,sender)
}
fn prepare_snapshot(s:&State,input:&SearchInput,edits:Vec<(String,String)>,root:&Path,data:&Path,policy:&Policy,
    peer:&mut Peer,weak:&Weak<SearchWindow>,recovery:bool)->Result<(Vec<u8>,snapshot::Protection,usize)>{
    let n=s.blanks.entries.len()+usize::from(s.blanks.active.is_none())+edits.len();
    require(n<=32,"本快照含当前表单后超过32份，未截断保存。")?;
    let mut forms=vec![];let mut sources=snapshot::Protection::default();let protected=&mut sources.paths;
    let common=s.public_filters.comparison_signature(true,false);
    for key in ["included","dynamicSources"]{
        for source in common[key].as_array().into_iter().flatten().filter_map(|v|v.as_str()){
            protected.push(PathBuf::from(source));
        }
    }
    for segment in common["segmented"].as_array().into_iter().flatten(){
        if let Some(anchor)=segment["anchor"].as_str(){protected.push(PathBuf::from(anchor));}
    }
    for (id,t) in &edits {
        let actual=peer.call("status",serde_json::json!({"jobId":id}))?;
        require(actual["id"]==id.as_str() && actual["started"]==t.as_str(),"任务编辑的原始身份已变化，未保存。")?;
    }
    let mut add=|state:&State,input:&SearchInput,label:String|->Result<snapshot::Form>{
        require(state.conditions_valid && state.result_scope.is_none(),"活动表单存在不能单独复用的条件。")?;
        let scope=crate::read_template_location(state,root,policy,input,peer)?;
        let review=crate::capture_current_conditions(state,input,&scope,peer,data,root,policy,weak)?;
        let location=if let Some(live)=review.live_locations(){
            live.add_protection(&mut sources.paths);
            live.spelling().cloned()
        }else{
            let text=input.locations.clone().unwrap_or_else(||crate::search_scope::draft_text(&scope.roots));
            Some(crate::search_scope::location_spelling(&text,&input.advanced.excluded_locations)?)
        };
        sources.paths.extend(scope.roots);sources.add(&review);
        let bytes=review.condition_bytes(|op,p|peer.call(op,p),root,policy)?;
        Ok(snapshot::Form{label,bytes,location})
    };
    let mut scratch=State::new();
    for entry in &s.blanks.entries{
        if s.blanks.active.as_ref()==Some(&entry.id){continue;}
        let draft=s.blanks.edits.get(&entry.id,&entry.created)?.ok_or("未扫描会话条件缺失，未保存不完整快照。")?;
        let other=install_saved_task_form(&mut scratch,prepare_saved_task_form(serde_json::from_value(draft)?)?);
        forms.push(add(&scratch,&other,entry.label.clone())?);
    }
    let active=forms.len();
    forms.push(add(s,input,s.blanks.group().map_or(if recovery {"上次查找条件"}else{"当前表单条件"},|(_,label)|label).to_owned())?);
    for (i,(id,t)) in edits.iter().enumerate(){
        require((recovery || s.navigation.has(id,t)) && s.job.as_ref()!=Some(id),GONE)?;
        let saved=crate::read_task_edit(s,id,t)?.ok_or("暂存编辑已变化，请重新选择。")?;
        let other=install_saved_task_form(&mut scratch,prepare_saved_task_form(saved)?);
        forms.push(add(&scratch,&other,format!("{} {}",if recovery {"其他任务条件"}else{"另存任务编辑"},i+1))?);
    }
    let bytes=snapshot::encode(forms,active)?;
    Ok((bytes,sources,n))
}
fn save_snapshot_dialog(bytes:Vec<u8>,sources:snapshot::Protection,n:usize,selected:usize,weak:&Weak<SearchWindow>,sender:SyncSender<Command>)->Result<()>{
    prompt(weak,sender,move|ui|{
        let text=format!("保存{n}份查找条件，包括选择的{selected}份其他任务编辑？\n文件保留位置输入和关键词，不包含未选择的编辑、结果、扫描进度及公共过滤设置。恢复后请核对条件，再开始查找。");
        if !desktop_shell::confirm_with_default_no(ui.window(),"保存活动条件快照",&text)? {return Ok(None);}
        let Some(path)=folder_picker::save_file(ui.window(),&folder_picker::documents_dir()?,
            "保存活动条件快照","保存","活动条件快照.fsactivity","fsactivity","活动条件快照")? else{return Ok(None)};
        let Some(Target::File(file))=crate::result_export_dialog::file_target(ui,&path)? else{return Ok(None)};
        Ok(Some(FileAction::Write(file,bytes,sources,Format::Activity)))
    });
    Ok(())
}

use crate::ActivityPickerWindow;
use slint::{Model,winit_030::WinitWindowAccessor};
fn selection_notice(saving:bool,count:usize,available:usize,bytes:usize,capacity:usize)->(bool,String){
    if saving{
        if count==0{return (false,"请明确选择要另行保存的编辑；未选项不会包含。".into());}
        if count>available{return (false,"超过剩余名额，请减少选择；不会截断。".into());}
        return (true,format!("已选{count}份，随后逐项核对原任务身份并检查完整快照容量。"));
    }
    if count==0{return (false,"请选择需要恢复的会话；不会自动截断或替你选择。".into());}
    if count>available || bytes>capacity{return (false,"所选条目超过剩余容量，请减少选择；当前表单和已有会话不会被替换。".into());}
    (true,format!("将加入{count}个未扫描会话；保留当前表单，不启动扫描。"))
}

#[cfg(test)]
#[test]
fn explicit_activity_choices_respect_distinct_limits(){
    for saving in [false,true]{assert!(!selection_notice(saving,0,1,0,1).0);assert!(!selection_notice(saving,2,1,0,1).0);}
    assert!(selection_notice(true,1,1,0,0).0);
    assert!(selection_notice(false,1,1,10,10).0);
    assert!(!selection_notice(false,1,1,11,10).0);
}

pub(super) fn wire_activity(ui:&SearchWindow,window:&ActivityPickerWindow,tx:&SyncSender<Command>){
    let _=window.window().has_winit_window();
    let owner=ui.as_weak();let dialog=window.as_weak();let sender=tx.clone();
    ui.on_activity_ready(move|key,labels,sizes,active,available,capacity,saving|{
        let (Some(ui),Some(window))=(owner.upgrade(),dialog.upgrade())else{return;};
        if ui.get_owned_dialog_open() || ui.get_exit_pending() || ui.get_section()!=0 {
            submit(&ui,&sender,Command::ConditionPicker(FileAction::Choose(key.into(),vec![],false,sender.clone())));
            return;
        }
        window.set_dark(ui.get_dark());window.set_ui_font(ui.get_ui_font());
        window.set_saving(saving);
        window.window().set_size(if saving{slint::LogicalSize::new(624.,411.)}else{slint::LogicalSize::new(634.,441.)});
        window.set_available(available);window.set_active(active);
        window.set_open_active(false);
        window.set_chosen(ModelRc::new(VecModel::from(vec![false;labels.row_count()])));
        window.set_labels(labels);
        let dialog=window.as_weak();
        window.on_inspect(move||if let Some(window)=dialog.upgrade(){
            let chosen=window.get_chosen();
            let count=chosen.iter().filter(|b|*b).count();
            let bytes=chosen.iter().zip(sizes.iter()).filter_map(|(b,size)|b.then_some(size as usize)).sum::<usize>();
            let (allowed,notice)=selection_notice(saving,count,available as usize,bytes,capacity as usize);
            if !allowed || active<0 || !chosen.row_data(active as usize).unwrap_or(false){window.set_open_active(false);}
            window.set_allowed(allowed);
            window.set_notice(notice.into());
        });
        let owner=ui.as_weak();let dialog=window.as_weak();let sender=sender.clone();
        window.on_finish(move|accept|{
            let (Some(ui),Some(window))=(owner.upgrade(),dialog.upgrade())else{return;};
            if accept && !window.get_allowed(){return;}
            let chosen=if accept{window.get_chosen().iter().collect()}else{vec![]};
            desktop_shell::hide_owned_window(&ui,window.window());
            ui.set_owned_dialog_open(false);window.set_labels(Default::default());
            submit(&ui,&sender,Command::ConditionPicker(FileAction::Choose(key.to_string(),chosen,window.get_open_active(),sender.clone())));
            ui.invoke_focus_saved_menu();
            crate::finish_deferred_session_notice(&ui);
        });
        window.invoke_inspect();
        ui.set_owned_dialog_open(true);
        if let Err(e)=desktop_shell::show_owned_window(&ui,window.window()){
            window.invoke_finish(false);
            ui.set_status(e.to_string().into());
        }else{window.invoke_reset_view();}
    });
    let dialog=window.as_weak();
    window.on_select_all(move|all|if let Some(window)=dialog.upgrade(){
        window.set_chosen(ModelRc::new(VecModel::from(vec![all;window.get_labels().row_count()])));
        window.invoke_inspect();
    });
    let dialog=window.as_weak();
    window.window().on_close_requested(move||{
        if let Some(window)=dialog.upgrade(){window.invoke_finish(false);}
        slint::CloseRequestResponse::KeepWindowShown
    });
}

fn signature(state:&State,input:&SearchInput)->Result<String>{
    let bytes=serde_json::to_vec(&(input.snapshot(),&state.dynamic_locations,&state.live_form,&state.result_scope,
        state.conditions_valid,&state.conditions))?;
    crate::package_entry::sha256(&bytes[..],bytes.len() as u64)
}
fn startup_form(weak:&Weak<SearchWindow>)->Result<(SearchInput,Position,bool)>{
    let (tx,rx)=std::sync::mpsc::sync_channel(1);
    post(weak,move|ui|{
        let _=tx.send((SearchInput::from_ui(&ui),Position::capture(&ui),
            ui.get_section()==0 && !ui.get_owned_dialog_open() && !ui.get_exit_pending() && !ui.get_exit_preparing()));
    });
    Ok(rx.recv_timeout(std::time::Duration::from_secs(5))?)
}
pub(super) fn initialize(s:&mut State,root:&Path,data:&Path,policy:&Policy,peer:&mut Peer,weak:&Weak<SearchWindow>)->String{
    let outcome=(||->Result<&str>{
        if desktop_shell::has_unresolved_activity_recovery(data).unwrap_or(true){s.recovery.reload(data)?;}
        let (input,position,eligible)=startup_form(weak)?;
        let original=signature(s,&input)?;
        s.recovery.startup=Some(original.clone());
        if !s.recovery.pending(){
            return Ok(if input.locations().trim().is_empty() && s.scope.is_none(){
                "选择位置后开始查找，也可以拖入文件或文件夹。"
            }else{"位置已带入，点击开始查找。"});
        }
        if !eligible || s.pending_start.blocked() {return Ok("有上次活动条件可从未扫描会话菜单恢复。");}
        let bytes=s.recovery.verified(data)?;
        let (forms,active)=snapshot::decode(&bytes)?;
        drop(bytes);
        let mut entries=vec![];let mut writes=vec![];let mut target=None;
        for (i,form) in forms.into_iter().enumerate(){
            let (entry,edit)=decode_form(form,root,policy,peer)?;
            if i==active {
                let prepared=prepare_saved_task_form(serde_json::from_value(edit.read(&entry.id,&entry.created)?)?)?;
                target=Some((entry,prepared));
            }else{entries.push(entry);}
            writes.push(edit);
            s.blanks.edits.check_batch(&writes)?;
        }
        let (entry,prepared)=target.ok_or("活动条件的当前项无法确认。")?;
        let total=writes.len();
        s.recovery.verified(data)?;
        let (latest,_,eligible)=startup_form(weak)?;
        require(eligible && signature(s,&latest)?==original && s.job.is_none() && s.blanks.entries.is_empty(),
            "启动表单已经变化，未替换当前输入。")?;
        publish(s,root,policy,weak,entry,prepared,writes,entries,input,position,4)?;
        s.recovery.mark(&(0..total).collect::<Vec<_>>());
        Ok("已恢复上次活动条件，可检查后开始查找。")
    })();
    let pending=s.recovery.pending();
    post(weak,move|ui|ui.set_recovery_pending(pending));
    match outcome {Ok(text)=>text.into(),Err(error)=>format!("上次活动条件未自动恢复，原记录已保留。{error}")}
}

pub(super) fn save_for_exit(s:&mut State,input:&SearchInput,root:&Path,data:&Path,policy:&Policy,peer:&mut Peer,weak:&Weak<SearchWindow>)->Result<()>{
    require(!s.recovery.pending(),"上次活动条件尚未恢复或无法读取，原记录会保留。")?;
    let edits=s.task_edits.identities().into_iter().filter(|(id,_)|s.job.as_ref()!=Some(id)).collect::<Vec<_>>();
    let initial=signature(s,input)?;
    if !s.recovery.existing() && s.job.is_none() && s.blanks.entries.is_empty() && edits.is_empty()
        && s.recovery.startup.as_ref()==Some(&initial) && !desktop_shell::has_unresolved_activity_recovery(data)? {
        return Ok(());
    }
    let deadline=std::time::Instant::now()+std::time::Duration::from_secs(30);
    let (bytes,mut sources,_)=prepare_snapshot(s,input,edits,root,data,policy,peer,weak,true)?;
    require(std::time::Instant::now()<deadline,"保存活动条件超时，原记录保留。")?;
    let _locked=sources.pin(peer,root,policy)?;
    let (current,_,_)=startup_form(weak)?;
    require(signature(s,&current)?==initial && std::time::Instant::now()<deadline,
        "活动条件在保存期间变化或超时，未保存。")?;
    s.recovery.save(data,&bytes,&sources.paths)
}

pub(super) fn pristine(s:&State,input:&SearchInput)->bool{
    signature(s,input).is_ok_and(|value|s.recovery.startup.as_ref()==Some(&value))
}

/// Reuse the frozen request, never an unsaved edit or the source job's results.
pub(super) fn use_history(s:&mut State,id:&str,revision:&str,input:SearchInput,position:Position,
    root:&Path,policy:&Policy,peer:&mut Peer,weak:&Weak<SearchWindow>)->Result<()>{
    require(!s.pending_start.blocked() && s.comparison.is_none() && s.previous_form.is_none(),
        "请先完成当前操作再恢复历史条件。")?;
    let started=s.history.accepts(id,revision)?.to_owned();
    let unowned=s.job.is_none() && s.blanks.active.is_none();
    require(s.blanks.entries.len()+1+usize::from(unowned)<=32,"没有足够的未扫描会话容量；原表单未替换，请先关闭不用的会话。")?;
    let actual=peer.call("status",serde_json::json!({"jobId":id}))?;
    let mut review=Review::history(id,&started,actual)?;
    review.request["isRuleTrial"]=serde_json::json!(false);
    let form=crate::prepare_historical_task_form(&review,root,policy)?;
    let now=chrono::Local::now();
    let entry=Entry{id:new_guid()?,created:now.to_rfc3339(),label:format!("历史条件 · {}",now.format("%H:%M:%S"))};
    let mut writes=vec![encode(&entry,&form)?];
    let mut extras=vec![];
    if unowned{
        let original=Entry{id:new_guid()?,created:entry.created.clone(),label:format!("恢复前的未扫描条件 · {}",now.format("%H:%M:%S"))};
        writes.push(capture_edit(s,&input,&original.id,&original.created)?);
        extras.push(original);
    }
    if let Some(edit)=Book::prepare_leave(s,&input)?{writes.push(edit);}
    publish(s,root,policy,weak,entry,form,writes,extras,input,position,4)
}
