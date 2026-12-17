//! Owned editor for FILELIST sources. No file content is read by the UI thread.
use super::{desktop_shell,field,file_list_journal, file_list_selection::{Action,Selection,same},
    file_list_session::{Review,Saved},folder_picker,require,rule_workspace::Book,submit,
    Command,FileListWindow,ListSourceOptions,Peer,Result,SearchWindow};
use serde_json::{json,Value};
use slint::{ComponentHandle,Model,ModelRc,VecModel,SharedString};
use std::{cell::RefCell,path::{Path,PathBuf},rc::Rc,sync::{Arc,atomic::{AtomicBool,Ordering},mpsc::SyncSender}};

const ENCODINGS:[&str;7]=["Automatic","Utf8","Utf16LittleEndian","Utf16BigEndian","Utf32LittleEndian","Utf32BigEndian","Chinese"];
fn options(row:&Value,saved:bool)->ListSourceOptions {
    let reference=&row["reference"];
    let encoding=ENCODINGS.iter().position(|s|reference["encoding"]==*s).unwrap_or_default() as i32;
    ListSourceOptions{
        path:reference["path"].as_str().unwrap_or_default().into(),saved,
        encoding,saved_encoding:encoding,
        wildcards:row["wildcards"]==true,all:row["requireAll"]==true,quotes:row["normalizeQuotes"]==true,
        line:match row["legacyLineLength"].as_u64(){Some(8192)=>1,Some(20480)=>2,_=>0},
        gap:row["legacyDefaultNearGap"].as_u64().map(|v|v.to_string()).unwrap_or_default().into(),
        profile:row["legacyLikeProfile"].as_i64().map_or(0,|n|n as i32+1),expanded:false,
    }
}
fn legacy(row:&ListSourceOptions)->Result<Value>{
    let raw=row.gap.trim();
    let gap=if raw.is_empty(){None}else{
        Some(raw.parse::<u32>().ok().filter(|v|*v<=32768 && raw.bytes().all(|b|b.is_ascii_digit()) && row.gap.len()<=8)
            .ok_or("旧词距请输入 0 至 32768 之间的整数，或留空。")?)
    };
    let line=match row.line{0=>None,1=>Some(8192),2=>Some(20480),_=>return Err("请重新选择行长。".into())};
    require(line.is_none()||row.wildcards,"已选择旧版长行处理，请先启用可变文字，或将长行处理改为按原文查找。")?;
    Ok(json!({"legacyLineLength":line,"legacyDefaultNearGap":gap,"legacyLikeProfile":(row.profile>0).then_some(row.profile-1)}))
}
fn outer_options(row:&ListSourceOptions)->Result<Value>{
    let value=legacy(row)?;
    Ok(if value.as_object().unwrap().values().all(Value::is_null){Value::Null}else{value})
}
#[derive(Default)]
pub(super) struct Workspace {
    baseline:String,id:String,saved:Option<Saved>,review:Option<(i32,Review)>,prepared:Option<(i32,Value)>,
    pending:Option<file_list_journal::Pending>,
}
pub(super) struct Job {
    settings_file:Option<PathBuf>,action:String,id:String,retain:bool,generation:i32,name:String,text:String,outer:ListSourceOptions,
    rows:Vec<ListSourceOptions>,confirmed:bool,reread:bool,cancel:Arc<AtomicBool>,window:slint::Weak<FileListWindow>,
}
impl Job {
    pub(super) fn read_cancel(&self) -> Option<Arc<AtomicBool>> {
        (matches!(self.action.as_str(), "open" | "discover" | "prepare") || self.action.starts_with("legacy:"))
            .then(|| self.cancel.clone())
    }
}

fn strings(items:Vec<String>)->ModelRc<SharedString>{
    ModelRc::new(VecModel::from(items.into_iter().map(SharedString::from).collect::<Vec<_>>()))
}
fn update(window:&slint::Weak<FileListWindow>,f:impl FnOnce(FileListWindow)+Send+'static){
    let weak=window.clone();
    let _=slint::invoke_from_event_loop(move||if let Some(w)=weak.upgrade(){f(w)});
}
impl Workspace {
    pub fn run(&mut self,job:Job,book:&mut Book,peer:&mut Peer,data:&Path,main:&slint::Weak<SearchWindow>,root:&Path,policy:&super::search_scope::Policy){
        let dlg=job.window.clone();
        let result=self.apply(&job,book,peer,data,main,root,policy);
        if matches!(job.action.as_str(),"open"|"save"|"observe"){
            file_list_journal::publish(data,main);
        }
        let done=result.is_ok() && matches!(job.action.as_str(),"save"|"observe");
        let message=result.unwrap_or_else(|e|e.to_string());
        let pending=self.pending.is_some();
        if done { *self=Self::default(); }
        let owner=main.clone();
        update(&dlg,move|w|{
            w.set_writing(false);
            w.set_busy(false);
            w.set_pending(pending);
            w.set_message(message.clone().into());
            if done {
                if let Some(ui)=owner.upgrade(){
                    ui.set_rule_status(message.into());
                    close(&ui,&w);
                }
            }
        });
    }

    fn apply(&mut self,j:&Job,book:&mut Book,peer:&mut Peer,data:&Path,main:&slint::Weak<SearchWindow>,root:&Path,policy:&super::search_scope::Policy)->Result<String>{
        let mut call=|cmd:&str,payload:Value| -> Result<Value> {
            if cmd=="fileListPrepare" {
                // Only confirmed new or explicitly re-read sources reach this RPC.
                for row in payload["sources"].as_array().ok_or("没有可读取的词表。")? {
                    require(!j.cancel.load(Ordering::Acquire),"已取消读取。")?;
                    let path=Path::new(field(&row["reference"],"path")?);
                    let checked=super::wordlist_legacy_picker::checked_file(path,root,policy)?;
                    require(checked==path,"词表位置已变化，请重新核对。")?;
                }
            }
            let response=peer.file_list(cmd,payload,&j.cancel)?;
            require(!j.cancel.load(Ordering::Acquire),"已取消读取。")?;
            Ok(response)
        };
        if let Some(target)=j.action.strip_prefix("legacy:") {
            let path=j.settings_file.as_ref().ok_or("请选择一个设置文件。")?;
            let checked=super::wordlist_legacy_picker::checked_file(path,root,policy)?;
            let read:super::rule_wordlist_editor::LegacySettings=serde_json::from_value(
                call("readLegacyWordListSettings",json!(checked))?)?;
            require(read.valid(),"旧设置结果无法确认，其他匹配设置未更改，请核对。")?;
            let index=if target=="outer"{None}else{Some(target.parse::<usize>()?)};
            let mut row=match index{
                Some(i)=>j.rows.get(i).ok_or("词表已变化，请重新核对。")?,
                None=>&j.outer
            }.clone();
            let mut missing=Vec::new();
            if let Some(v)=read.profile {row.profile=v+1;} else {missing.push("相似方式");}
            if let Some(v)=read.near_gap {row.gap=v.to_string().into();} else {missing.push("词距");}
            if let Some(v)=read.line_length {row.line=if v==8192{1}else{2};} else {missing.push("长行设置");}
            if index.is_some(){
                if let Some(v)=read.normalize_quotes {row.quotes=v;} else {missing.push("引号设置");}
            }
            self.prepared=None;
            if index.is_none(){self.review=None;}
            update(&j.window,move|w|{
                if let Some(i)=index{w.get_sources().set_row_data(i,row);}else{w.set_outer(row);}
                w.invoke_invalidate(index.is_none());
            });
            return Ok(if missing.is_empty(){"已读取旧设置".into()}else{format!("{}请手动确认",missing.join("、"))});
        }
        match j.action.as_str(){
            "open"=>{
                *self=Self::default();
                self.pending=file_list_journal::load(data)?;
                if self.pending.is_some(){return Ok("已有待核对的词表组合保存，请先核对。".into())}
                self.baseline=book.catalog().0.ok_or("请先读取已保存的规则。")?.to_owned();
                self.id=j.id.clone();
                if self.id.is_empty(){return Ok("请添加词表或填写高级条件。".into())}
                require(!j.retain,"请先保存或放弃当前编辑，再重组保存来源。")?;
                let original=book.selected_saved(&self.id)?;
                let encoded=field(original,"bodyFileListSnapshot")?;
                let saved=Saved::inspect(encoded,call("fileListInspect",json!({"snapshot":encoded}))?)?;
                let mut outer=options(&saved.view["outerOptions"],false);
                outer.wildcards=saved.view["wildcards"]==true;
                let name=field(original,"name")?.to_owned();
                let text=field(&saved.view,"expression")?.to_owned();
                let paths=saved.view["sources"].as_array().unwrap().iter().map(|r|r["reference"]["path"].as_str().unwrap().to_owned()).collect();
                let exact=saved.exact;
                self.saved=Some(saved);
                update(&j.window,move|w|{
                    w.set_rule_name(name.into()); w.set_outer(outer); w.set_expression(text.into());
                    w.set_exact(exact); w.set_all_saved(strings(paths)); w.invoke_reset_selection();
                });
                Ok("默认使用已保存内容，不重新读取原词表。".into())
            }
            "discover"=>{
                self.review=None;
                self.prepared=None;
                require(!self.baseline.is_empty() && (self.id.is_empty()||self.saved.is_some()),"请重新打开组合窗口。")?;
                let outer=outer_options(&j.outer)?;
                let review=Review::discover(&j.text,j.outer.wildcards,outer,self.saved.clone(),&mut call)?;
                let rows=review.selections().iter().map(|row|{
                    let p=row["reference"]["path"].as_str().unwrap();
                    let saved=self.saved.as_ref().is_some_and(|s|s.source(p).is_some());
                    let mut entry=options(row,saved);
                    let exact=self.saved.as_ref().is_none_or(|s|s.exact);
                    if let Some(draft)=j.rows.iter().find(|old|old.saved==saved && same(old.path.as_str(),entry.path.as_str(),exact)){
                        let encoding=entry.encoding;
                        let path=entry.path;
                        entry=draft.clone();
                        entry.path=path;
                        entry.saved_encoding=encoding;
                        if saved && !j.reread {entry.encoding=encoding;}
                    }
                    entry
                }).collect::<Vec<_>>();
                self.review=Some((j.generation,review));
                let count=rows.len();
                update(&j.window,move|w|{
                    w.set_includes_new(rows.iter().any(|r|!r.saved));
                    w.set_sources(ModelRc::new(VecModel::from(rows)));
                    w.set_checked_paths(true);
                });
                Ok(format!("发现 {count} 个来源，尚未读取。请核对所有路径、编码和每行解释选项。"))
            }
            "prepare"=>{
                self.prepared=None;
                let (generation,review)=self.review.as_ref().ok_or("请重新核对来源。")?;
                require(*generation<=j.generation && j.confirmed,"请确认全部来源。")?;
                require(review.matches_query(&j.text,j.outer.wildcards,&outer_options(&j.outer)?),"组合条件已变化，请重新核对来源。")?;
                let mut rows=review.selections();
                require(rows.len()==j.rows.len(),"词表数目已变化。")?;
                for (row,settings) in rows.iter_mut().zip(&j.rows){
                    require(row["reference"]["path"]==settings.path.as_str(),"词表路径已变化。")?;
                    if !settings.saved || j.reread {
                        row["reference"]["encoding"]=json!(ENCODINGS.get(settings.encoding as usize).ok_or("请重新选择编码。")?);
                    }
                    row["wildcards"]=json!(settings.wildcards);
                    row["requireAll"]=json!(settings.all);
                    row["normalizeQuotes"]=json!(settings.quotes);
                    for (key,value) in legacy(settings)?.as_object().unwrap(){row[key]=value.clone();}
                }
                let prepared=review.prepare(rows,j.confirmed,j.reread,&mut call)?;
                let description=super::task_conditions::describe_saved_rule(&prepared["condition"])
                    .unwrap_or_else(|_|prepared["condition"].to_string());
                let preview=super::task_conditions::preview_prefix(description,"（仅显示部分条件，保存时保留完整内容。）");
                self.prepared=Some((j.generation,prepared));
                update(&j.window,move|w|w.set_preview(preview.into()));
                Ok("预览已生成。请核对详细条件，确认后保存。".into())
            }
            "save"=>{
                let (generation,value)=self.prepared.as_ref().ok_or("请先读取并预览。")?;
                require(*generation==j.generation && j.confirmed && self.pending.is_none(),"条件已变化，请重新预览。")?;
                let mut candidate=value.clone();
                candidate["name"]=j.name.clone().into();
                let result=book.save_file_list(peer,data,&self.baseline,&self.id,candidate,j.retain,main);
                if let Err(error)=result{
                    self.prepared=None;
                    update(&j.window,|w|{w.set_preview("".into());w.set_confirmed(false);});
                    self.pending=file_list_journal::load(data)?;
                    return Err(error);
                }
                Ok("词表组合已保存。".into())
            }
            "observe"=>{
                let expected=self.pending.as_ref().ok_or("请重新打开窗口核对。")?;
                book.observe_file_list(data,peer,j.retain,expected,main)?;
                Ok("已核对词表组合保存。".into())
            }
            "release"=>{*self=Self::default();Ok(String::new())}
            _=>Err("未知词表组合操作。".into())
        }
    }
}

fn close(ui:&SearchWindow,w:&FileListWindow){
    desktop_shell::hide_owned_window(ui,w.window());
    ui.set_owned_dialog_open(false);
    w.set_sources(ModelRc::default());
    w.set_paths(ModelRc::default());
    w.set_all_saved(ModelRc::default());
    w.set_saved_paths(ModelRc::default());
    w.set_preview("".into());
    w.set_expression("".into());
    w.invoke_reset_selection();
    w.set_dirty(false);
    ui.invoke_focus_file_list(w.get_editing());
}

fn render(w:&FileListWindow,s:&Selection){
    let saved=w.get_all_saved().iter().map(|v|v.to_string()).collect::<Vec<_>>();
    let remaining=saved.iter().filter(|p|!s.rows().iter().any(|r|same(p,&r.path,w.get_exact()))).cloned().collect();
    w.set_saved_paths(strings(remaining));
    w.set_saved_choice(0);
    w.set_has_base(s.has_base());
    w.set_can_restore(s.can_restore());
    w.set_expression(s.text.clone().into());
    let mut paths=vec![];
    let mut captions=vec![];
    for (index,row) in s.rows().iter().enumerate(){
        let join=if index==0 && !s.has_base(){""}else if row.all{"都满足 · "}else{"任一满足 · "};
        let added=if w.get_editing() && !saved.iter().any(|p|same(p,&row.path,w.get_exact())){"新增 · "}else{""};
        let name=Path::new(&row.path).file_name().and_then(|s|s.to_str()).unwrap_or(&row.path);
        let label=if s.rows().iter().filter(|r|Path::new(&r.path).file_name().and_then(|s|s.to_str()).is_some_and(|n|same(n,name,false))).count()>1{&row.path}else{name};
        paths.push(format!("{join}{added}{}",row.path));
        captions.push(format!("{join}{added}{label}"));
    }
    w.set_source_paths(strings(s.rows().iter().map(|r|r.path.clone()).collect()));
    w.set_captions(strings(captions));
    w.set_paths(strings(paths));
    w.set_joins(ModelRc::new(VecModel::from(s.rows().iter().map(|r|r.all).collect::<Vec<_>>())));
    w.invoke_select_source(s.selected.map_or(-1,|i|i as i32));
}

fn refresh_read_mode(w:&FileListWindow){
    if !w.get_reread(){
        let sources=w.get_sources();
        for i in 0..sources.row_count(){
            if let Some(mut row)=sources.row_data(i).filter(|r|r.saved && r.encoding!=r.saved_encoding){
                row.encoding=row.saved_encoding;
                sources.set_row_data(i,row);
            }
        }
    }
    w.invoke_invalidate(false);
    w.set_message(if w.get_reread(){"请核对路径并确认后重新读取词表。"}else if w.get_includes_new(){
        "已保存词表使用原内容；确认后会读取新增词表。"
    }else{"将使用已保存的词表内容，请重新确认。"}.into());
}

fn validate_settings(w:&FileListWindow,include_sources:bool)->bool{
    let sources=w.get_sources();
    for (i,mut row) in std::iter::once(w.get_outer()).chain(sources.iter().take(if include_sources{sources.row_count()}else{0})).enumerate(){
        let line=row.line!=0 && !row.wildcards;
        let error=if line {Some("已选择旧版长行处理，请先启用可变文字，或将长行处理改为按原文查找。".to_string())}
            else {legacy(&row).err().map(|e|e.to_string())};
        let Some(error)=error else{continue};
        row.expanded=true;
        if i==0{
            w.set_advanced(true);
            w.set_outer(row);
            w.set_message(format!("组合条件：{error}").into());
        }else{
            w.set_message(format!("词表“{}”：{error}",row.path).into());
            sources.set_row_data(i-1,row);
        }
        w.invoke_reveal_setting(i as i32,line);
        return false;
    }
    true
}

pub(super) fn wire(ui:&SearchWindow,w:&FileListWindow,initial:PathBuf,tx:&SyncSender<Command>){
    let window=w.as_weak();
    w.on_read_mode_changed(move||if let Some(w)=window.upgrade(){refresh_read_mode(&w);});
    let selection=Rc::new(RefCell::new(Selection::new(true)));
    let cancel=Arc::new(AtomicBool::new(false));
    let (window,state)=(w.as_weak(),selection.clone());
    w.on_reset_selection(move||if let Some(w)=window.upgrade(){
        let mut s=Selection::new(w.get_exact());
        s.edit(w.get_expression().to_string());
        // Restore only the initial saved snapshot, never a manual text edit.
        if w.get_busy() && w.get_editing() && w.get_all_saved().row_count()>0 {
            let paths=w.get_all_saved().iter().map(|p|p.to_string()).collect();
            w.set_advanced(!s.restore_visual(paths));
        }
        render(&w,&s);
        *state.borrow_mut()=s;
    });
    let window=w.as_weak();
    let settings_start=initial.clone();
    w.on_change(move|op|if let Some(w)=window.upgrade(){
        if w.get_busy() || w.get_pending(){return;}
        let result=(||->Result<()>{
            let all=w.get_relation()==1;
            let action=match op.as_str(){
                "add"=>{
                    let Some(paths)=folder_picker::pick_file_lists(w.window(),&initial)? else{return Ok(())};
                    let paths=paths.into_iter().map(|p|p.into_os_string().into_string().map_err(|_|"词表路径无效。"))
                        .collect::<std::result::Result<Vec<_>,_>>()?;
                    Action::Add(paths,all)
                }
                "saved"=>Action::Add(vec![w.get_saved_paths().row_data(w.get_saved_choice() as usize).ok_or("请选择保存的词表。")?.to_string()],all),
                "up"=>Action::Move(-1),"down"=>Action::Move(1),"relation"=>Action::Relation(all),
                "remove"=>Action::Remove,"restore"=>Action::Restore,
                _=>return Err("无效的词表操作。".into())
            };
            let mut s=selection.borrow_mut();
            s.selected=usize::try_from(w.get_selected()).ok();
            s.apply(action)?;
            render(&w,&s);
            w.invoke_invalidate(true);
            Ok(())
        })();
        if let Err(e)=result{w.set_message(e.to_string().into());}
    });
    let (main,window,sender,stop)=(ui.as_weak(),w.as_weak(),tx.clone(),cancel.clone());
    w.on_act(move|action|{
        let (Some(ui),Some(w))=(main.upgrade(),window.upgrade()) else{return};
        if w.get_busy()||ui.get_busy()||ui.get_index_running()||!ui.get_ready(){return;}
        if matches!(action.as_str(),"discover"|"prepare") && !validate_settings(&w,action=="prepare"){return;}
        let settings_file=if action.as_str().starts_with("legacy:"){
            match folder_picker::pick_legacy_file(w.window(),&settings_start){
                Ok(Some(path))=>Some(path),Ok(None)=>return,
                Err(error)=>{w.set_message(error.to_string().into());return;}
            }
        }else{None};
        let writing=action=="save" || action=="observe";
        if action=="discover"||action=="prepare"{w.set_preview("".into());}
        if action=="discover"{w.set_checked_paths(false);w.set_confirmed(false);}
        w.set_busy(true);w.set_writing(writing);
        w.set_message(if action=="save"{"正在保存，请稍候。"}else{"正在核对，请稍候。"}.into());
        stop.store(false,Ordering::Release);
        let job=Job{settings_file,action:action.to_string(),id:if w.get_editing(){ui.get_rule_id().to_string()}else{String::new()},
            retain:ui.get_rule_dirty(),generation:w.get_generation(),name:w.get_rule_name().to_string(),
            text:w.get_expression().to_string(),outer:w.get_outer(),rows:w.get_sources().iter().collect(),
            confirmed:w.get_confirmed(),reread:w.get_reread(),cancel:stop.clone(),window:window.clone()};
        submit(&ui,&sender,Command::FileLists(Box::new(job)));
        if !ui.get_busy(){w.set_busy(false);w.set_writing(false);w.set_message("未提交，请稍后重试。".into());}
    });
    let (main,window)=(ui.as_weak(),w.as_weak());
    w.on_dismiss(move||{
        let (Some(ui),Some(w))=(main.upgrade(),window.upgrade()) else{return};
        if w.get_busy(){
            if !w.get_writing(){cancel.store(true,Ordering::Release);w.set_message("正在取消，请稍候。".into());}
            return;
        }
        if w.get_dirty() && !desktop_shell::confirm_with_default_no(w.window(),"关闭词表组合","放弃本次未保存的词表组合？").unwrap_or(false){return;}
        w.invoke_act("release".into());
        close(&ui,&w);
    });
    let window=w.as_weak();
    w.window().on_close_requested(move||{
        if let Some(w)=window.upgrade(){w.invoke_dismiss();}
        slint::CloseRequestResponse::KeepWindowShown
    });
    let (main,window)=(ui.as_weak(),w.as_weak());
    ui.on_open_file_list(move|editing|{
        let (Some(ui),Some(w))=(main.upgrade(),window.upgrade()) else{return};
        if ui.get_owned_dialog_open()||ui.get_busy()||ui.get_index_running()||ui.get_scanning()||!ui.get_ready(){return;}
        if editing && ui.get_rule_dirty(){ui.set_rule_status("请先保存或放弃当前编辑，再重组保存来源。".into());return;}
        w.set_busy(false);w.set_writing(false);w.set_pending(false);w.set_editing(editing);
        w.set_exact(true);w.set_advanced(editing);w.set_reread(false);w.set_confirmed(false);
        w.set_checked_paths(false);w.set_relation(0);w.set_generation(0);w.set_dirty(false);
        w.set_rule_name("词表组合".into());w.set_outer(Default::default());w.set_message("".into());
        w.invoke_reset_selection();w.invoke_reset_view();
        w.window().set_size(slint::LogicalSize::new(784.,721.));
        ui.set_owned_dialog_open(true);
        if let Err(e)=desktop_shell::show_owned_window(&ui,w.window()){
            ui.set_owned_dialog_open(false);ui.set_rule_status(e.to_string().into());return;
        }
        w.invoke_act("open".into());
    });
}



#[cfg(test)]
pub(super) fn verify_relation_selection(){
    let w=FileListWindow::new().unwrap();
    for text in ["","0"," 100 ","32768"]{
        w.set_outer(ListSourceOptions{gap:text.into(),..Default::default()});
        assert!(validate_settings(&w,false));
    }
    for text in ["+1","-1","32769","123456789","3.5"]{
        w.set_outer(ListSourceOptions{gap:text.into(),..Default::default()});
        assert!(!validate_settings(&w,false));
        assert!(w.get_outer().expanded && w.get_advanced());
    }
    w.set_outer(Default::default());
    w.set_sources(ModelRc::new(VecModel::from(vec![ListSourceOptions{line:1,path:"甲".into(),..Default::default()}])));
    assert!(validate_settings(&w,false));
    assert!(!validate_settings(&w,true));
    assert!(w.get_sources().row_data(0).unwrap().expanded && w.get_message().contains("甲"));
    let mut s=Selection::new(true);
    for (path,all) in [(r"C:\甲",false),(r"C:\乙",false),(r"C:\丙",true)]{
        s.apply(Action::Add(vec![path.into()],all)).unwrap();
    }
    render(&w,&s);
    assert_eq!((w.get_selected(),w.get_relation()),(2,1));
    let original=w.get_expression();
    w.invoke_select_source(1);
    assert_eq!(w.get_relation(),0);
    w.invoke_select_source(2);
    assert_eq!(w.get_relation(),1);
    assert_eq!(original,w.get_expression());
    assert!(!w.get_dirty());
    w.set_sources(ModelRc::new(VecModel::from(vec![
        ListSourceOptions{saved:true,encoding:6,saved_encoding:1,..Default::default()},
        ListSourceOptions{encoding:6,..Default::default()}])));
    w.set_confirmed(true);w.set_preview("旧预览".into());
    refresh_read_mode(&w);
    assert_eq!(w.get_sources().iter().map(|r|r.encoding).collect::<Vec<_>>(),[1,6]);
    assert!(!w.get_confirmed() && w.get_preview().is_empty());
    s.apply(Action::Move(-1)).unwrap();
    render(&w,&s);
    assert_eq!((w.get_selected(),w.get_relation()),(1,0));
    s.apply(Action::Remove).unwrap();
    render(&w,&s);
    assert_eq!((w.get_selected(),w.get_relation()),(1,1));
    s.apply(Action::Restore).unwrap();
    render(&w,&s);
    assert_eq!((w.get_selected(),w.get_relation()),(1,0));
    w.invoke_select_source(2);
    w.invoke_select_source(0);
    assert_eq!(w.get_relation(),1);
    s.edit("existing".into());
    s.apply(Action::Add(vec![r"C:\丁".into()],false)).unwrap();
    render(&w,&s);
    assert_eq!((w.get_selected(),w.get_relation()),(0,0));
    assert!(w.get_has_base());
    let mut names=Selection::new(true);
    names.apply(Action::Add(vec![r"C:\甲\É.txt".into(),r"C:\乙\é.txt".into()],false)).unwrap();
    render(&w,&names);
    assert_eq!(w.get_captions().row_data(0).unwrap(),r"C:\甲\É.txt");
    assert_eq!(w.get_source_paths().row_data(1).unwrap(),r"C:\乙\é.txt");
}
