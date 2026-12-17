//! Desktop v1.5 search-favorites.json. Conditions are opaque until a load
//! explicitly asks the existing Host decoder to verify them.
use super::{Result,require,field,new_guid,archive_open,profile_copy::DirectoryBinding,
    result_export::{Temporary,rename_handle},package_entry::sha256,report_transfer};
use base64::{Engine,engine::general_purpose::STANDARD};
use serde::Serialize;
use std::{fs::{self,File,OpenOptions},io::{Read,Write,ErrorKind},os::windows::fs::OpenOptionsExt,
    path::Path,time::{Duration,Instant}};
use windows::Win32::Globalization::{CompareStringOrdinal,CSTR_EQUAL,FindStringOrdinal,FIND_FROMSTART,
    CompareStringEx,COMPARE_STRING_FLAGS,CSTR_LESS_THAN,CSTR_GREATER_THAN};
use windows::core::PCWSTR;

const FILE:&str="search-favorites.json";
const LIMIT:usize=16*1024*1024;
const CONDITION_LIMIT:usize=512*1024;
const MAX:usize=256;
const BAD:&str="收藏文件损坏或格式不受支持，原记录已保留。";
const CHANGED:&str="这项收藏已经变化，请重新打开收藏菜单。";

#[derive(Serialize)]
struct Entry {id:String,name:String,conditions:String,tags:String}
#[derive(Serialize)]
struct Catalog {format:u8,items:Vec<Entry>}

fn valid_id(id:&str)->bool {id.len()==32 && id.bytes().all(|b|b.is_ascii_hexdigit())}
fn name(text:&str)->Result<String>{
    require(!text.trim().is_empty() && text.encode_utf16().count()<=80 && !text.chars().any(char::is_control),
        "收藏名称请输入 1 到 80 个字符，不能包含换行或控制字符。")?;
    Ok(text.trim().into())
}
fn tags(text:&str)->Result<String>{
    require(text.encode_utf16().count()<=512 && !text.chars().any(char::is_control),
        "标签最多512个字符，不含换行和控制字符；可用空格分隔。")?;
    Ok(text.into())
}
pub(super) fn same(a:&str,b:&str)->bool{
    let a:Vec<_>=a.encode_utf16().collect();
    let b:Vec<_>=b.encode_utf16().collect();
    unsafe {CompareStringOrdinal(&a,&b,true)==CSTR_EQUAL}
}
fn encode(bytes:&[u8])->Result<String>{
    require((1..=CONDITION_LIMIT).contains(&bytes.len()),"收藏内容无法读取，原记录已保留。")?;
    Ok(STANDARD.encode(bytes))
}
impl Entry{
    fn revision(&self)->Result<String>{
        let bytes=serde_json::to_vec(self)?;
        sha256(&bytes[..],bytes.len() as u64)
    }
    fn bytes(&self)->Result<Vec<u8>>{
        require(self.conditions.len()<=CONDITION_LIMIT.div_ceil(3)*4,BAD)?;
        let bytes=STANDARD.decode(&self.conditions).map_err(|_|BAD)?;
        require((1..=CONDITION_LIMIT).contains(&bytes.len()),BAD)?;
        Ok(bytes)
    }
}
impl Catalog{
    fn parse(bytes:&[u8])->Result<Self>{
        require(bytes.len()<=LIMIT,"收藏文件过大，原记录已保留。")?;
        let value=report_transfer::parse(bytes.strip_prefix(&[0xef,0xbb,0xbf]).unwrap_or(bytes)).map_err(|_|BAD)?;
        require(report_transfer::exact(&value,&["format","items"]),BAD)?;
        let version=value["format"].as_u64().filter(|n|matches!(*n,1|2)).ok_or("收藏版本暂不支持，原记录已保留。")?;
        let items=value["items"].as_array().filter(|a|a.len()<=MAX).ok_or(BAD)?;
        let mut catalog=Self{format:2,items:Vec::with_capacity(items.len())};
        for item in items{
            require(if version==1 {report_transfer::exact(item,&["id","name","conditions"])}
                else {report_transfer::exact(item,&["id","name","conditions","tags"])},BAD)?;
            let id=field(item,"id")?;
            let title=field(item,"name")?;
            require(valid_id(id) && name(title)?==title && !catalog.items.iter().any(|e|e.id==id || same(&e.name,title)),BAD)?;
            let entry=Entry{id:id.into(),name:title.into(),conditions:field(item,"conditions")?.into(),
                tags:if version==1 {String::new()}else{tags(field(item,"tags")?)?}};
            entry.bytes()?;
            catalog.items.push(entry);
        }
        Ok(catalog)
    }
    fn index(&self,id:&str,revision:&str)->Result<usize>{
        let index=self.items.iter().position(|e|e.id==id).ok_or(CHANGED)?;
        require(self.items[index].revision()?==revision,CHANGED)?;
        Ok(index)
    }
    fn change(&mut self,action:Change)->Result<()>{
        match action {
            Change::Add(title,bytes)=>{
                require(self.items.len()<MAX,"最多保存 256 项收藏。")?;
                let title=name(&title)?;
                self.unique("",&title)?;
                self.items.push(Entry{id:new_guid()?,name:title,conditions:encode(&bytes)?,tags:String::new()});
            }
            Change::Modify(id,revision,edit)=>{
                let i=self.index(&id,&revision)?;
                match edit{
                    Edit::Name(text)=>{let title=name(&text)?;self.unique(&id,&title)?;self.items[i].name=title;}
                    Edit::Tags(text)=>self.items[i].tags=tags(&text)?,
                    Edit::Update(bytes)=>self.items[i].conditions=encode(&bytes)?,
                    Edit::Remove=>{self.items.remove(i);}
                }
            }
        }
        Ok(())
    }
    fn unique(&self,id:&str,title:&str)->Result<()>{
        require(!self.items.iter().any(|e|e.id!=id && same(&e.name,title)),
            "已有同名收藏，请换一个名称，或从原收藏菜单更新条件。")
    }
}

pub(super) enum Change {Add(String,Vec<u8>),Modify(String,String,Edit)}
pub(super) enum Edit {Name(String),Tags(String),Update(Vec<u8>),Remove}

fn lock(data:&Path)->Result<File>{
    catalog_lock(data,"search-favorites.lock")
}

pub(super) fn catalog_lock(data:&Path,name:&str)->Result<File>{
    let path=data.join(name);
    let start=Instant::now();
    loop {
        match OpenOptions::new().read(true).write(true).create(true).truncate(false).share_mode(0)
            .custom_flags(0x00200000).open(&path) {
            Ok(file)=>{archive_open::observe(&file,true)?;return Ok(file);}
            Err(e) if matches!(e.raw_os_error(),Some(32|33)) && start.elapsed()<Duration::from_millis(500)=>
                std::thread::sleep(Duration::from_millis(25)),
            Err(e)=>return Err(e.into()),
        }
    }
}

fn load(data:&Path)->Result<(Catalog,Option<archive_open::Identity>)>{
    for entry in fs::read_dir(data)?{
        let file=entry?.file_name().to_string_lossy().to_ascii_lowercase();
        if file.strip_prefix("search-favorites.json.").and_then(|s|s.strip_suffix(".tmp")).is_some_and(valid_id){
            return Err("收藏记录未完成保存，临时记录已保留，请检查数据目录。".into());
        }
    }
    let file=match OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(data.join(FILE)){
        Ok(f)=>f,
        Err(e) if e.kind()==ErrorKind::NotFound=>return Ok((Catalog{format:2,items:vec![]},None)),
        Err(e)=>return Err(e.into())
    };
    let stamp=archive_open::observe(&file,true)?;
    let size=file.metadata()?.len();
    require(size<=LIMIT as u64,"收藏文件过大，原记录已保留。")?;
    let mut bytes=Vec::with_capacity(size as usize);
    (&file).take(LIMIT as u64+1).read_to_end(&mut bytes)?;
    require(bytes.len() as u64==size && stamp==archive_open::observe(&file,true)?,CHANGED)?;
    Ok((Catalog::parse(&bytes)?,Some(stamp)))
}

pub(super) fn read(data:&Path,id:&str,revision:&str)->Result<Vec<u8>>{
    let _folder=DirectoryBinding::open(data)?;
    let _lock=lock(data)?;
    let (catalog,_)=load(data)?;
    catalog.items[catalog.index(id,revision)?].bytes()
}

fn publish(data:&Path,catalog:&Catalog,expected:Option<archive_open::Identity>)->Result<()>{
    let bytes=serde_json::to_vec(catalog)?;
    require(bytes.len()<=LIMIT,"收藏内容过多，原记录已保留。请另存条件文件或减少收藏。")?;
    publish_catalog(data,FILE,"收藏",&bytes,LIMIT,expected)
}

pub(super) fn publish_catalog(data:&Path,name:&str,label:&str,bytes:&[u8],limit:usize,expected:Option<archive_open::Identity>)->Result<()>{
    let target=data.join(name);
    let temporary=||->Result<_>{Ok(data.join(format!("{name}.{}.tmp",new_guid()?)))};
    let mut staged=Temporary::create_at(temporary()?)?;
    staged.file.write_all(&bytes)?;
    staged.file.sync_all()?;
    if let Some(stamp)=expected{
        // Lock by handle, then publish with no-replace. Both interrupted files
        // have the legacy pending name so neither client assumes an empty store.
        let old=OpenOptions::new().access_mode(0x10080).share_mode(1).custom_flags(0x00200000).open(&target)?;
        require(archive_open::observe(&old,true)?==stamp,"目标文件已变化，请重新读取。")?;
        let backup=temporary()?;
        rename_handle(&old,&backup)?;
        if let Err(error)=staged.publish(&target){
            rename_handle(&old,&target).map_err(|_|format!("{label}未保存，原文件保留在“{}”，请核对。{error}",backup.display()))?;
            return Err(error);
        }
        archive_open::remove_owned(&old).map_err(|error|format!("{label}已保存，原文件仍保留在“{}”。{error}",backup.display()))?;
    }else{
        staged.publish(&target)?;
    }
    drop(staged);
    require(super::condition_settings::read_bounded(&target,limit as u64)?.as_deref()==Some(bytes),
        "写入后未能确认，请重新读取。")
}

pub(super) struct Summary { pub id:String,pub name:String,pub tags:String,pub revision:String }
pub(super) fn list(data:&Path,change:Option<Change>)->Result<Vec<Summary>>{
    let _folder=DirectoryBinding::open(data)?;
    let _lock=lock(data)?;
    let (mut catalog,stamp)=load(data)?;
    if let Some(change)=change {
        catalog.change(change)?;
        publish(data,&catalog,stamp)?;
    }
    let mut rows=catalog.items.into_iter().map(|entry|{
        let revision=entry.revision()?;
        let key:Vec<_>=entry.name.encode_utf16().collect();
        Ok((key,Summary{id:entry.id,name:entry.name,tags:entry.tags,revision}))
    }).collect::<Result<Vec<_>>>()?;
    rows.sort_by(|(a,_),(b,_)|match unsafe {CompareStringEx(PCWSTR::null(),COMPARE_STRING_FLAGS(1),a,b,None,None,None)}{
        CSTR_LESS_THAN=>std::cmp::Ordering::Less,CSTR_GREATER_THAN=>std::cmp::Ordering::Greater,_=>std::cmp::Ordering::Equal,
    });
    Ok(rows.into_iter().map(|(_,s)|s).collect())
}

fn includes(title:&str,tags:&str,terms:&[Vec<u16>])->bool{
    if terms.is_empty(){return true;}
    let title:Vec<_>=title.encode_utf16().collect();
    let tags:Vec<_>=tags.encode_utf16().collect();
    terms.iter().all(|term|[&title,&tags].iter().any(|s|!s.is_empty() &&
        unsafe{FindStringOrdinal(FIND_FROMSTART,s,term,true)}>=0))
}

use super::{Command,State,Peer,SearchInput,SearchWindow,FavoriteWindow,FavoriteEntry,Policy,post,submit,desktop_shell};
use slint::{ComponentHandle,Model,ModelRc,VecModel,Weak,
    winit_030::{winit::event::{Ime,WindowEvent},EventResult,WinitWindowAccessor}};
use std::sync::mpsc::SyncSender;

pub(super) enum Action {
    Menu(super::task_navigation::Position, bool),
    Apply {mode:i32,id:String,revision:String,text:String,input:Box<SearchInput>},
}

pub(super) fn execute(action:Action,s:&mut State,peer:&mut Peer,root:&Path,data:&Path,policy:&Policy,weak:&Weak<SearchWindow>){
    if let Action::Menu(position,history) = action {
        let current=super::task_navigation::source(s,position);
        s.navigation.capture_menu(current);
        s.navigation.publish(s,weak);
        if history {
            post(weak,|ui|{
                if ui.get_section()==1 && !ui.get_exit_pending() && !ui.get_owned_dialog_open() {
                    ui.invoke_show_opened_menu();
                }
            });
            return;
        }
        s.blanks.menu(s.job.is_none(),weak);
        s.sessions.menu(s.job.as_deref(),&s.navigation,weak);
        let (rows,error)=match list(data,None) {
            Ok(rows)=>(rows,String::new()),
            Err(error)=>(Vec::new(),format!("收藏暂不可读取：{error}")),
        };
        post(weak,move|ui|{
            if ui.get_section()!=0 || ui.get_exit_pending() || ui.get_owned_dialog_open(){return;}
            ui.set_favorites(ModelRc::new(VecModel::from(rows.into_iter().map(|e|FavoriteEntry{
                key:e.id.into(),name:e.name.into(),tags:e.tags.into(),revision:e.revision.into()
            }).collect::<Vec<_>>())));
            if !error.is_empty(){ui.set_status(error.clone().into());}
            ui.set_favorites_error(error.into());
            ui.invoke_show_saved_menu();
        });
        return;
    }
    let Action::Apply{mode,id,revision,text,input}=action else {return;};
    let result=(||->Result<&str>{
        if mode==3 {
            let bytes=read(data,&id,&revision)?;
            let review=super::history_tasks::Review::from_bytes(|op,p|peer.call(op,p),root,policy,"已收藏条件".into(),bytes)?;
            let form=review.editable(|op,p|peer.call(op,p),root,policy)?;
            // The decoder can outlive an update in another process.
            read(data,&id,&revision)?;
            super::blank_sessions::load_form(s,form,root,policy,weak,"收藏条件已载入，确认后可开始扫描。");
            return Ok("收藏条件已载入，确认后可开始扫描。");
        }
        let (change,message)=match mode{
            1|4=>{
                require(s.conditions_valid && s.result_scope.is_none(),"请先确认查找条件和具体位置。")?;
                let scope=super::read_template_location(s,root,policy,&input,peer)?;
                let review=super::capture_current_conditions(s,&input,&scope,peer,data,root,policy,weak)?;
                let bytes=review.condition_bytes(|op,p|peer.call(op,p),root,policy)?;
                let change=if mode==1 {Change::Add(text,bytes)}else{Change::Modify(id,revision,Edit::Update(bytes))};
                (change,"条件已收藏。载入收藏后需确认再开始扫描。")
            }
            5=>(Change::Modify(id,revision,Edit::Name(text)),"收藏已重命名。"),
            6=>(Change::Modify(id,revision,Edit::Tags(text)),"收藏标签已保存，查找条件和旧任务不变。"),
            7=>(Change::Modify(id,revision,Edit::Remove),"收藏已删除，已有任务和结果保留。"),
            _=>return Err("未知的收藏操作。".into()),
        };
        list(data,Some(change))?;
        Ok(message)
    })();
    let message=match result{Ok(text)=>text.to_string(),Err(error)=>format!("收藏操作未确认：{error}")};
    post(weak,move|ui|{ui.set_status(message.into());ui.invoke_focus_saved_menu();});
}

fn refresh(ui:&SearchWindow,window:&FavoriteWindow){
    let key=usize::try_from(window.get_selected()).ok().and_then(|i|window.get_rows().row_data(i)).map(|r|r.key);
    let query=window.get_query();
    let terms:Vec<Vec<u16>>=query.split_whitespace().map(|t|t.encode_utf16().collect()).collect();
    let rows:Vec<_>=ui.get_favorites().iter().filter(|r|includes(&r.name,&r.tags,&terms)).collect();
    let index=if rows.is_empty(){-1}else{rows.iter().position(|r|key.as_ref()==Some(&r.key)).unwrap_or(0) as i32};
    window.set_total(ui.get_favorites().row_count() as i32);
    window.set_rows(ModelRc::new(VecModel::from(rows)));
    window.set_selected(index);
}

fn close(ui:&SearchWindow,window:&FavoriteWindow){
    super::desktop_shell::hide_owned_window(ui,window.window());
    ui.set_owned_dialog_open(false);
    window.set_rows(Default::default());
    window.set_current(Default::default());
    window.set_query(Default::default());
    window.set_value(Default::default());
    ui.invoke_focus_saved_menu();
    super::finish_deferred_session_notice(ui);
}

fn choose(ui:&SearchWindow,window:&FavoriteWindow,tx:&SyncSender<Command>,mode:i32,row:FavoriteEntry,owned:bool){
    if ui.get_busy() || ui.get_owned_dialog_open()!=owned || ui.get_exit_pending() || ui.get_exit_preparing() ||
        ui.get_section()!=0 || !ui.get_start_pending_key().is_empty() || ui.get_start_record_error() || !ui.get_ready() || ui.get_index_running() {return;}
    if mode==3 {
        if owned {close(ui,window);}
        submit(ui,tx,Command::Favorites(Action::Apply{mode,id:row.key.into(),revision:row.revision.into(),text:String::new(),
            input:Box::new(SearchInput::from_ui(ui))}));
        return;
    }
    window.set_mode(mode);
    window.set_problem(Default::default());
    window.set_ui_font(ui.get_ui_font());
    window.set_dark(ui.get_dark());
    window.set_composing(false);
    window.set_value(if mode==6 {row.tags.clone()}else{row.name.clone()});
    window.set_current(row);
    if mode==2 {window.set_query(Default::default());refresh(ui,window);}
    if !owned{
        ui.set_owned_dialog_open(true);
        if let Err(e)=desktop_shell::show_owned_window(ui,window.window()){
            ui.set_owned_dialog_open(false);
            ui.set_status(format!("无法打开收藏窗口：{e}").into());
            ui.invoke_focus_saved_menu();
            return;
        }
    }
    window.set_focus_request(true);
}

pub(super) fn wire(ui:&SearchWindow,dialog:&FavoriteWindow,tx:&SyncSender<Command>){
    let _=dialog.window().has_winit_window();
    let owner=ui.as_weak();
    let sender=tx.clone();
    ui.on_load_saved_menu(move||if let Some(ui)=owner.upgrade(){
        submit(&ui,&sender,Command::Favorites(Action::Menu(super::task_navigation::Position::capture(&ui),false)));
    });
    let owner=ui.as_weak();
    let sender=tx.clone();
    ui.on_load_opened_menu(move||if let Some(ui)=owner.upgrade(){
        if super::opened_menu_available(&ui,1) {
            submit(&ui,&sender,Command::Favorites(Action::Menu(super::task_navigation::Position::capture(&ui),true)));
        }
    });
    for owned in [false,true]{
        let owner=ui.as_weak();let window=dialog.as_weak();let sender=tx.clone();
        let act=move|mode,row|if let (Some(ui),Some(dialog))=(owner.upgrade(),window.upgrade()){
            choose(&ui,&dialog,&sender,mode,row,owned);
        };
        if owned {dialog.on_decide(act);}else{ui.on_favorite_action(act);}
    }
    let owner=ui.as_weak();let window=dialog.as_weak();
    dialog.on_filter(move|_|if let (Some(ui),Some(dialog))=(owner.upgrade(),window.upgrade()){
        refresh(&ui,&dialog);
    });
    dialog.on_limit(|text,max|{
        let mut length=0;
        for (i,ch) in text.char_indices(){
            length+=ch.len_utf16();
            if length>max.max(0) as usize {return text[..i].into();}
        }
        text
    });
    let owner=ui.as_weak();let window=dialog.as_weak();
    dialog.on_dismiss(move||if let (Some(ui),Some(dialog))=(owner.upgrade(),window.upgrade()){
        close(&ui,&dialog);
    });
    let owner=ui.as_weak();let window=dialog.as_weak();let sender=tx.clone();
    dialog.on_submit(move||{
        let (Some(ui),Some(dialog))=(owner.upgrade(),window.upgrade()) else{return;};
        if dialog.get_composing() || ui.get_busy() || ui.get_exit_pending() || !ui.get_owned_dialog_open() ||
            ui.get_section()!=0 || !ui.get_start_pending_key().is_empty() || ui.get_start_record_error() || ui.get_index_running() {return;}
        let mode=dialog.get_mode();
        let row=dialog.get_current();
        let value=dialog.get_value();
        let text=match mode{1|5=>name(&value),6=>tags(&value),4|7=>Ok(String::new()),_=>return};
        let text=match text{Ok(value)=>value,Err(error)=>{dialog.set_problem(error.to_string().into());dialog.set_focus_request(true);return;}};
        let action=Action::Apply{mode,id:row.key.into(),revision:row.revision.into(),text,input:Box::new(SearchInput::from_ui(&ui))};
        close(&ui,&dialog);
        submit(&ui,&sender,Command::Favorites(action));
    });
    let window=dialog.as_weak();
    dialog.window().on_close_requested(move||{
        if let Some(dialog)=window.upgrade(){dialog.invoke_dismiss();}
        slint::CloseRequestResponse::KeepWindowShown
    });
    let window=dialog.as_weak();
    dialog.window().on_winit_window_event(move|_,event|{
        if let Some(dialog)=window.upgrade(){
            match event{
                WindowEvent::Ime(Ime::Preedit(text,_))=>dialog.set_composing(!text.is_empty()),
                WindowEvent::Ime(Ime::Commit(_)|Ime::Disabled)|WindowEvent::Focused(false)=>dialog.set_composing(false),
                _=>{}
            }
        }
        EventResult::Propagate
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn v1_upgrade_is_explicit_and_corrupt_catalogs_are_not_accepted(){
        let entry=json!({"id":"1".repeat(32),"name":"采购","conditions":"AQID"});
        let mut v=json!({"format":1,"items":[entry]});
        let decode=|v:&serde_json::Value|Catalog::parse(&serde_json::to_vec(v).unwrap());
        let old=decode(&v).unwrap();
        assert_eq!(old.items[0].bytes().unwrap(),[1,2,3]);
        assert!(old.items[0].tags.is_empty());
        assert_eq!(old.format,2);
        v["format"]=json!(2);
        assert!(decode(&v).is_err());
        v["items"][0]["tags"]=json!("合同 年度");
        assert!(decode(&v).is_ok());
        v["items"][0]["unexpected"]=json!(true);
        assert!(decode(&v).is_err());
        assert!(Catalog::parse(br#"{"format":2,"format":1,"items":[]}"#).is_err());
        assert!(name(&"😀".repeat(40)).is_ok());
        assert!(name(&"😀".repeat(41)).is_err());
        assert!(tags("a\tb").is_err());
        assert!(encode(&vec![1;CONDITION_LIMIT+1]).is_err());
    }

    #[test]
    fn favorite_terms_require_every_word_across_title_and_tags(){
        let terms=|s:&str|s.split_whitespace().map(|t|t.encode_utf16().collect::<Vec<_>>()).collect::<Vec<_>>();
        assert!(includes("采购Alpha","合同 😀",&terms("合 同 ALPHA 😀")));
        assert!(!includes("采购Alpha","合同 😀",&terms("合 同 ALPHA 😀 缺")));
        assert!(!includes("采购Alpha","合同 😀",&terms("A.*")));
    }

    #[test]
    fn favorite_publish_rejects_stale_rows_and_pending_files(){
        let dir=std::path::PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").unwrap())
            .join(format!("favorites-test-{}",new_guid().unwrap()));
        fs::create_dir(&dir).unwrap();
        let row=list(&dir,Some(Change::Add("采购A".into(),vec![1,2,3]))).unwrap().remove(0);
        assert_eq!(read(&dir,&row.id,&row.revision).unwrap(),[1,2,3]);
        assert!(list(&dir,Some(Change::Add("采购a".into(),vec![9]))).is_err());
        let change=|edit|Change::Modify(row.id.clone(),row.revision.clone(),edit);
        let updated=list(&dir,Some(change(Edit::Tags("合同".into())))).unwrap().remove(0);
        assert!(read(&dir,&row.id,&row.revision).is_err());
        assert!(list(&dir,Some(change(Edit::Remove))).is_err());
        let pending=dir.join(format!("{FILE}.{}.tmp",new_guid().unwrap()));
        fs::write(&pending,b"incomplete").unwrap();
        let prior=fs::read(dir.join(FILE)).unwrap();
        assert!(list(&dir,None).is_err());
        assert_eq!(fs::read(dir.join(FILE)).unwrap(),prior);
        fs::remove_file(pending).unwrap();
        assert_eq!(read(&dir,&updated.id,&updated.revision).unwrap(),[1,2,3]);
        assert!(list(&dir,Some(Change::Modify(updated.id,updated.revision,Edit::Remove))).unwrap().is_empty());
        fs::remove_file(dir.join(FILE)).unwrap();
        fs::remove_file(dir.join("search-favorites.lock")).unwrap();
        fs::remove_dir(dir).unwrap();
    }
}
