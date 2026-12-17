use super::{evidence,field,json,post,require,ChoiceRow,ModelRc,Peer,Result,SearchWindow,VecModel,
    package_entry::{hex,plain},profile_copy::DirectoryBinding,result_export,search_scope::Policy};
use serde_json::Value;
use std::sync::{Arc, atomic::{AtomicBool, Ordering}};
use std::{collections::BTreeSet,path::{Component,Path,PathBuf,Prefix}};

// The worker retains the old workspace until the UI accepts the entire read.
fn publish_read(weak: &slint::Weak<SearchWindow>, cancel: Option<Arc<AtomicBool>>,
    current: impl FnOnce(&SearchWindow) -> bool + Send + 'static,
    apply: impl FnOnce(SearchWindow) + Send + 'static) -> bool {
    let Some(token) = cancel else { post(weak, apply); return true; };
    if token.load(Ordering::Acquire) { return false; }
    let (send, receive) = std::sync::mpsc::sync_channel(0);
    post(weak, move |ui| {
        if accept_read(&token, send, || !ui.get_exit_pending() && !ui.get_exit_preparing() && current(&ui)) {
            apply(ui);
        }
    });
    receive.recv_timeout(std::time::Duration::from_secs(30)).unwrap_or(false)
}

fn accept_read(cancel: &AtomicBool, send: std::sync::mpsc::SyncSender<bool>, current: impl FnOnce() -> bool) -> bool {
    // The UI is the only cancellation writer. A dropped receiver rejects late callbacks.
    let accepted = !cancel.load(Ordering::Acquire) && current();
    send.send(accepted).is_ok() && accepted
}

#[path = "package_preview.rs"]
pub(super) mod dialog;

pub(super) enum Action{
    Selected(String, String, BTreeSet<usize>),
    Open,Refresh,Picked(String),Backup(PathBuf,String),ReviewRollback,Preview(String),Export(String),Mark(String,bool),Inspect(String),Import(String),Rollback,Observe,EndObservation,
}

#[derive(Default)]
struct Organization { group: String, tags: Vec<String> }

struct Preview{
    organization:Vec<Organization>,capacity:Option<usize>,
    path:PathBuf,sha:String,token:String,available:usize,rows:Vec<(String,bool)>,marked:BTreeSet<usize>,
}

#[derive(Default)]
pub(super) struct Workspace{
    preview:Option<Preview>,state:Option<Value>,detail:String,
}

fn package_path(root:&Path,policy:&Policy,text:&str,export:bool)->Result<PathBuf>{
    require(text.encode_utf16().count()<=32760&&!text.contains(['\r','\n','\0']),"规则包路径无效")?;
    let path=Path::new(text);
    require(path.is_absolute()&&matches!(path.components().next(),Some(Component::Prefix(prefix)) if matches!(prefix.kind(),Prefix::Disk(_)))&&
        !path.components().any(|component|matches!(component,Component::ParentDir)),"请输入完整本机规则包路径")?;
    let parent=path.parent().ok_or("规则包缺少目录")?;
    let name=path.file_name().and_then(|name|name.to_str()).ok_or("规则包缺少文件名")?;
    require(super::package_entry::safe_relative(name)&&name.to_ascii_lowercase().ends_with(if export{".fsbackup.json"}else{".json"}),
        "备份请输入新的 .fsbackup.json 文件名，导入请选择 JSON 规则包")?;
    let canonical=if policy.preview(){policy.check_local(parent)?}else{
        let actual=DirectoryBinding::open(parent)?.path;
        require(actual==result_export::qa_directory(root)?||!export&&actual==root.join("imports"),"规则包位置不在本轮专用目录")?;
        actual
    };
    let path=canonical.join(name);
    if !export{require(plain(&path)?.is_file(),"请选择已存在的本机普通文件")?;}
    Ok(path)
}

fn digest(reply:&Value,key:&str)->Result<String>{
    let value=field(reply,key)?;
    require(hex(value),"规则包回执摘要无效")?;
    Ok(value.to_owned())
}

fn preview_reply(path:PathBuf,reply:&Value)->Result<Preview>{
    let sha=digest(reply,"sha256")?;
    let token=digest(reply,"token")?;
    let available=reply["available"].as_u64().filter(|count|*count<=1000).ok_or("规则包可用容量无效")? as usize;
    let items=reply["rows"].as_array().filter(|items|(1..=1000).contains(&items.len())).ok_or("规则包预览行无效")?;
    let capacity=if reply["backup"]==true {
        Some(reply["organizationCapacity"].as_u64().filter(|n|*n<=1000).ok_or("规则整理容量无效，请核对后台版本。")? as usize)
    } else { None };
    let mut organization=Vec::with_capacity(items.len());
    let mut rows=Vec::with_capacity(items.len());
    for (index,row) in items.iter().enumerate(){
        require(row["index"].as_u64()==Some(index as u64),"规则包预览序号无效")?;
        let name=field(row,"name")?;
        require(!name.is_empty()&&name.encode_utf16().count()<=768*1024,"规则包规则名称无效")?;
        organization.push(if capacity.is_some() {
            let group=field(row,"group")?.to_owned();
            let tags:Vec<String>=serde_json::from_value(row["tags"].clone())?;
            require(tags.len()<=8,"规则标记数量无效")?;
            Organization {group,tags}
        } else { Organization::default() });
        rows.push((name.into(),row["enabled"].as_bool().ok_or("规则包启停状态无效")?));
    }
    Ok(Preview{path,sha,token,available,rows,organization,capacity,marked:BTreeSet::new()})
}

fn pick_backup(weak:&slint::Weak<SearchWindow>,initial:PathBuf,rule_id:String)->Result<Option<PathBuf>> {
    use slint::ComponentHandle;
    let (send,receive)=std::sync::mpsc::sync_channel(1);
    post(weak,move|ui|{
        let current=||ui.get_section()==2 && ui.get_rule_id()==rule_id.as_str() && !ui.get_rule_import_open()
            && !ui.get_exit_pending() && !ui.get_exit_preparing() && !ui.get_owned_dialog_open();
        if !current(){let _=send.send(Ok(None));return;}
        let form=super::rule_form(&ui);
        ui.set_owned_dialog_open(true);
        let picked=super::folder_picker::save_file(ui.window(),&initial,"备份全部已保存规则（不含未保存编辑）",
            "保存","规则备份.fsbackup.json","json","规则备份");
        ui.set_owned_dialog_open(false);
        let _=send.send(if current() && super::rule_form(&ui)==form {picked.map_err(|e|e.to_string())}else{Ok(None)});
    });
    Ok(receive.recv().map_err(|_|"无法选择规则备份位置。")??)
}

fn backup_count(value:&Value)->Result<u64>{
    digest(value,"token")?;
    value["count"].as_u64().filter(|n|(1..=1000).contains(n)).ok_or("规则备份回执数量无效".into())
}

fn backup_message(root:&Path,result:&Value,plan:Option<&Value>)->Result<String>{
    let count=backup_count(result)?;
    if let Some(plan)=plan {
        require(result["token"]==plan["token"] && result["count"]==plan["count"],
            "备份回执与选择位置前的规则不一致，请核对目标文件。")?;
    }
    evidence(root,"rule-package-exported",&json!({"count":count,"token":result["token"]}))?;
    Ok(format!("已备份{count}个已保存规则及分组、标记和启停。无法核对或未关联的旧词表、未保存编辑、样例和历史结果未包含。"))
}

fn import_question(plan:&Value, preview:&Preview, count:usize) -> Result<String> {
    require(plan["sha256"] == preview.sha && plan["token"] == preview.token &&
        plan["count"] == count && count > 0 && plan["backup"] == preview.capacity.is_some(),
        "规则包或本机规则已变化，请重新预览。")?;
    let mut question = format!("新增{count}个规则集？已有规则不替换，旧任务不变。\n\n");
    question.push_str(&confirmation_names(plan,count)?);
    if count>12 { question.push_str("\n…"); }
    question.push_str("\n\n保留包内条件和原词表；本机外部引用不会自动复制，导入不会扫描或读取引用文件。");
    question.push_str(if preview.capacity.is_some() { "分组、标记及启停状态随备份导入。" }
        else { "分组、标记、启停不在旧内容包内；新规则默认启用。" });
    question.push_str("样例和历史结果不在包内。");
    Ok(question)
}

fn confirmation_names(plan:&Value,count:usize) -> Result<String> {
    require(count>0 && plan["count"]==count,"规则包登记数量无效。")?;
    let names = plan["names"].as_array().filter(|names|names.len()==count.min(12))
        .ok_or("规则包确认名称数量无效。")?;
    let mut question=String::new();
    for (index, name) in names.iter().enumerate() {
        let name=name.as_str().filter(|s|!s.trim().is_empty() && !s.contains('\0')).ok_or("规则包确认名称无效。")?;
        if index>0 { question.push_str("\r\n"); }
        question.push_str("• ");
        question.push_str(name);
    }
    Ok(question)
}

pub(super) enum Change { Imported(String), PreserveSelection }

fn pending_notice(pending:&Value,status:&Value)->Result<String>{
    if field(pending,"action")?=="Rollback" {
        return Ok("撤销规则尚未全部确认不存在；部分状态不代表失败，不会重发。".into());
    }
    let count=pending["count"].as_u64().filter(|n|(1..=1024).contains(n)).ok_or("规则包登记数量无效")?;
    let number=|key:&str|status[key].as_u64().filter(|n|*n<=count).ok_or("规则包核对数量无效");
    let (matching,missing,changed)=(number("matching")?,number("missing")?,number("changed")?);
    require(matching+missing+changed==count && matching<count,"规则包核对数量与登记不一致")?;
    Ok(format!("已核对 {count} 条：{matching} 条一致，{missing} 条未找到，{changed} 条内容已变化。未找到不代表保存失败，登记保留，不会重发。"))
}

fn confirm_rollback(weak:&slint::Weak<SearchWindow>, plan:&Value,count:usize) -> Result<bool> {
    let names=confirmation_names(plan,count)?;
    let question=format!("撤销最近已确认导入，移除这{count}个未改动的新规则？\n\n{names}\n\n如果规则条件、分组、标记或启停设置已修改，将不能整批撤销。其他规则及旧任务不变，不删除原包、样例或外部文件。之后若需恢复，可重新导入原包。");
    confirm_warning(weak,"撤销规则包导入",question,None)
}

fn end_question(pending:&Value)->Result<String>{
    let action=match field(pending,"action")? {
        "Import"=>"导入","Rollback"=>"撤销",_=>return Err("规则包登记操作无效".into()),
    };
    let count=pending["count"].as_u64().filter(|n|(1..=1024).contains(n)).ok_or("规则包登记数量无效")?;
    let warning=if pending["protectsOrganization"].as_bool().ok_or("无法核对整理设置保护状态")? {
        "\n原操作仍可能晚到；结束登记后，相关规则的整理设置将不再受待确认保护。"
    }else{""};
    Ok(format!("结束这次{action}的待确认登记？涉及{count}个规则。\n\n这不证明原操作成功或失败，不会改规则或补发请求。以后再次导入可能重复已有内容；请先检查现有规则。最近已确认批次保留，仍需逐项未改动检查后才能撤销。{warning}"))
}

fn confirm_warning(weak:&slint::Weak<SearchWindow>,title:&'static str,question:String,identity:Option<String>)->Result<bool>{
    use slint::ComponentHandle;
    let (send,receive)=std::sync::mpsc::sync_channel(1);
    post(weak,move|ui|{
        let current=|| ui.get_section()==2 && !ui.get_exit_pending() && !ui.get_exit_preparing()
            && identity.as_ref().map_or_else(||!ui.get_rule_dirty(),|id|ui.get_package_recovery()==id.as_str());
        if !current() || ui.get_owned_dialog_open() { let _=send.send(Ok(false)); return; }
        ui.set_owned_dialog_open(true);
        let answer=crate::desktop_shell::confirm_warning_no(ui.window(),title,&question);
        ui.set_owned_dialog_open(false);
        let _=send.send(answer.map(|yes|yes && current()).map_err(|e|e.to_string()));
    });
    Ok(receive.recv().map_err(|_|"无法确认规则包操作。")??)
}

fn confirm_import(weak:&slint::Weak<SearchWindow>, path:PathBuf, question:String, selected:bool) -> Result<bool> {
    use slint::ComponentHandle;
    let (send, receive) = std::sync::mpsc::sync_channel(1);
    post(weak, move |ui| {
        let current = || !ui.get_exit_pending() && !ui.get_exit_preparing() && !ui.get_rule_dirty()
            && matches!(ui.get_section(),2|15) && Path::new(ui.get_rule_package_path().as_str()) == path;
        let result = (|| -> Result<bool> {
            if selected && !ui.invoke_package_prepared("".into()) { return Ok(false); }
            if !current() || ui.get_owned_dialog_open() { return Ok(false); }
            ui.set_owned_dialog_open(true);
            let answer = crate::desktop_shell::confirm_with_default_no(ui.window(), "导入规则内容", &question);
            ui.set_owned_dialog_open(false);
            Ok(answer? && current())
        })().map_err(|e|e.to_string());
        let _ = send.send(result);
    });
    Ok(receive.recv().map_err(|_|"无法确认规则导入。")??)
}

// Keep the full transport error in the receipt, but show the same reason as WPF.
fn package_notice(raw: String) -> String {
    if let Some((_, value)) = raw.strip_prefix("Host rulePackage").and_then(|s| s.split_once(": ")) {
        if let Ok(reason) = serde_json::from_str::<String>(value) {
            if !reason.trim().is_empty() { return reason; }
        }
    }
    raw
}

fn recovery_key(state:Option<&Value>)->String{
    let Some(state)=state else{return "error".into()};
    let p=&state["pending"];
    if p.is_null(){return String::new()}
    format!("{}:{}",p["action"].as_str().unwrap_or_default(),p["operationId"].as_str().unwrap_or_default())
}

pub(super) fn recovery_items(list:&str,package:&str,dirty:bool)->Vec<(&'static str,&'static str,bool)>{
    let mut rows=Vec::new();
    if list=="error"{rows.push(("list-reload","重新读取词表保存状态",true));}
    else if !list.is_empty(){
        rows.push(("list-observe","核对词表组合保存",true));
        rows.push(("list-end","结束词表保存核对…",true));
    }
    if package=="error"{rows.push(("reload","重新读取规则包登记",true));}
    else if !package.is_empty(){
        if package.starts_with("Import:"){rows.push(("observe","核对规则包保存",!dirty));}
        else if package.starts_with("Rollback:"){rows.push(("observe","核对规则包撤销结果",true));}
        rows.push(("reload","重新读取规则包登记",true));
        rows.push(("end","结束待确认登记核对…",true));
    }
    rows
}

impl Workspace{
    pub fn read_recovery(&mut self,peer:&mut Peer,weak:&slint::Weak<SearchWindow>){
        let message=self.refresh(peer).unwrap_or_else(|e|format!("规则包登记读取未完成：{}",package_notice(e.to_string())));
        let render = self.render(message);
        post(weak, move |ui| render(&ui));
    }
    pub fn recover(&mut self,action:&str,identity:&str,peer:&mut Peer,root:&Path,policy:&Policy,weak:&slint::Weak<SearchWindow>)->Option<Change>{
        if recovery_key(self.state.as_ref())!=identity{
            post(weak,|ui|ui.set_rule_status("待确认登记已变化，请重新读取。".into()));
            return None;
        }
        let cmd=match action{
            "reload"=>Action::Refresh,
            "observe" if !matches!(identity,""|"error")=>Action::Observe,
            "end" if !matches!(identity,""|"error")=>{
                let confirmed=(||->Result<bool>{
                    self.refresh(peer)?;
                    require(recovery_key(self.state.as_ref())==identity,"待确认登记已变化，请重新读取。")?;
                    let state=self.state.as_ref().ok_or("没有待结束的规则包核对。")?;
                    confirm_warning(weak,"仅结束登记核对",end_question(&state["pending"])?,Some(identity.to_owned()))
                })();
                if !matches!(confirmed,Ok(true)){
                    let message=confirmed.err().map(|e|package_notice(e.to_string())).unwrap_or_default();
                    let render=self.render(message.clone());
                    post(weak,move|ui|{
                        render(&ui);
                        if !message.is_empty(){ui.set_rule_status(message.into());}
                    });
                    return None;
                }
                Action::EndObservation
            },
            _=>return None,
        };
        self.execute(cmd,peer,root,policy,weak,None)
    }
    pub fn clear(&mut self){*self=Self::default();}

    pub fn execute(&mut self,action:Action,peer:&mut Peer,root:&Path,policy:&Policy,weak:&slint::Weak<SearchWindow>,
        cancel: Option<Arc<AtomicBool>>) -> Option<Change> {
        let mut change=None;
        let read = |peer: &mut Peer, command: &str, payload: Value| {
            peer.read_rule_package(command, payload, cancel.as_deref().ok_or("缺少规则包读取标识。")?)
        };
        let from_menu=matches!(&action,Action::Backup(..)|Action::Picked(_)|Action::ReviewRollback|Action::Refresh|Action::Observe|Action::EndObservation);
        let rollback=matches!(&action,Action::ReviewRollback);
        let selected=matches!(&action,Action::Selected(..));
        let inspecting=if let Action::Inspect(key)=&action { key.parse::<i32>().ok() } else { None };
        // Keep the previous preview and its selection together if the new read is cancelled.
        let previous = match &action {
            Action::Picked(_) => Some(std::mem::take(self)),
            Action::Preview(_) => Some(Self {
                state: self.state.clone(), preview: self.preview.take(), detail: std::mem::take(&mut self.detail),
            }),
            _ => None,
        };
        let previous_detail = inspecting.map(|_| std::mem::take(&mut self.detail));
        let expected_path = match &action { Action::Preview(path) => Some(path.clone()), _ => None };
        let mut picked_path = None;
        let mut loaded=None;
        let mut refresh_after=matches!(action,Action::Rollback|Action::Observe|Action::EndObservation);
        let mut confirming_import=false;
        let mut declined=false;
        let result=(||->Result<String>{
            match action{
                Action::Open=>{
                    self.clear();
                    let folder=if policy.preview(){String::new()}else{result_export::qa_directory(root)?.join("rules.fsbackup.json").display().to_string()};
                    post(weak,move|ui|{ui.set_rule_package_path(folder.into());ui.set_section(15);});
                    self.refresh(peer)
                }
                Action::Picked(text)=>{
                    self.clear();
                    self.refresh(peer)?;
                    require(self.state.as_ref().is_some_and(|s|s["pending"].is_null()),"有待确认的规则包操作，请先核对。")?;
                    let path=package_path(root,policy,&text,false)?;
                    let response=read(peer,"rulePackagePreview",json!({"path":path}))?;
                    let preview=preview_reply(path,&response)?;
                    require(self.state.as_ref().is_some_and(|s|s["token"]==preview.token),"规则已变化，请重新选择备份。")?;
                    evidence(root,"rule-package-previewed",&json!({"sha256":preview.sha,"count":preview.rows.len(),"backup":response["backup"]}))?;
                    self.preview=Some(preview);
                    loaded=Some(response);
                    picked_path=Some(text);
                    Ok("请选择要新增的规则".into())
                }
                Action::Refresh=>self.refresh(peer).map(|s|if s.is_empty(){"已重新读取规则包登记。".into()}else{s}),
                Action::Preview(text)=>{
                    self.preview=None;self.detail.clear();
                    let path=package_path(root,policy,&text,false)?;
                    let response=read(peer,"rulePackagePreview",json!({"path":path}))?;
                    let preview=preview_reply(path,&response)?;
                    evidence(root,"rule-package-previewed",&json!({"sha256":preview.sha,"count":preview.rows.len(),"backup":response["backup"]}))?;
                    self.preview=Some(preview);
                    loaded=Some(response);
                    Ok("请选择要新增的规则".into())
                }
                action @ (Action::Selected(..) | Action::Import(_)) => {
                    let preview=self.preview.as_ref().ok_or("请先预览规则包")?;
                    let indices = match action {
                        Action::Selected(sha,token,marked) => {
                            require(preview.sha==sha && preview.token==token,"规则包或本机规则已变化，请重新预览。")?;
                            marked
                        }
                        Action::Import(text) => {
                            require(package_path(root,policy,&text,false)?==preview.path,"规则包路径已变化，请重新预览")?;
                            preview.marked.clone()
                        }
                        _ => unreachable!(),
                    };
                    preview.validate_selection(&indices)?;
                    let payload=json!({"path":preview.path,"sha256":preview.sha,"token":preview.token,"indices":indices});
                    let plan=peer.call("rulePackagePlan",payload.clone())?;
                    let question=import_question(&plan,preview,indices.len())?;
                    // Confirmation closes the preview before showing the native question.
                    confirming_import=true;
                    if !confirm_import(weak,preview.path.clone(),question,selected)? {
                        declined=true;
                        return Ok(String::new());
                    }
                    self.preview=None;
                    self.detail.clear();
                    refresh_after=true;
                    let result=peer.call("rulePackageImport",payload)?;
                    let count=receipt(&result,indices.len())?;
                    evidence(root,"rule-package-imported",&result)?;
                    if selected { change=Some(Change::Imported(result["ids"][0].as_str().ok_or("规则包回执身份无效")?.to_owned())); }
                    Ok(format!("已新增{count}个规则集，原规则和旧任务保留。"))
                }
                Action::Mark(key,checked)=>{
                    let preview=self.preview.as_mut().ok_or("规则包尚未预览")?;
                    let index=selected_index(&key,preview)?;
                    if checked{
                        require(preview.marked.contains(&index)||preview.marked.len()<preview.available,"所选规则超过本机余量")?;
                        preview.marked.insert(index);
                    }else{preview.marked.remove(&index);}
                    Ok(String::new())
                }
                Action::Inspect(key)=>{
                    let preview=self.preview.as_ref().ok_or("规则包尚未预览")?;
                    let index=selected_index(&key,preview)?;
                    let response=read(peer,"rulePackageInspect",json!({"path":preview.path,"sha256":preview.sha,"index":index}))?;
                    require(response["index"]==index&&response["sha256"]==preview.sha&&response["rule"]["name"]==preview.rows[index].0,"规则包详细信息身份不一致")?;
                    self.detail=serde_json::to_string_pretty(&json!({"rule":response["rule"],"organization":response["organization"]}))?;
                    Ok(String::new())
                }
                Action::Backup(initial,rule_id)=>{
                    let plan=peer.call("rulePackageBeginBackup",json!({}))?;
                    let id=field(&plan,"id")?;
                    let picked=(||->Result<Option<PathBuf>>{
                        backup_count(&plan)?;
                        let Some(path)=pick_backup(weak,initial,rule_id)? else{return Ok(None)};
                        Ok(Some(package_path(root,policy,path.to_str().ok_or("规则包路径无效")?,true)?))
                    })();
                    // Close the Host snapshot on cancel and on local validation errors too.
                    let path=picked.as_ref().ok().and_then(Option::as_ref);
                    let result=peer.call("rulePackageFinishBackup",json!({"id":id,"path":path}));
                    let Some(_)=picked? else{
                        require(result?["cancelled"]==true,"未确认取消备份。")?;
                        declined=true;
                        return Ok(String::new());
                    };
                    backup_message(root,&result?,Some(&plan))
                }
                Action::Export(text)=>{
                    let path=package_path(root,policy,&text,true)?;
                    let result=peer.call("rulePackageExport",json!({"path":path}))?;
                    backup_message(root,&result,None)
                }
                Action::ReviewRollback|Action::Rollback=>{
                    if rollback { self.clear(); self.refresh(peer)?; }
                    let state=self.state.as_ref().ok_or("请先读取规则包登记")?;
                    require(state["pending"].is_null(),"有待确认的规则包操作，请先核对。")?;
                    require(state["lastCount"].as_u64().unwrap_or(0)>0,"没有持久登记的已确认导入批次。")?;
                    let count=state["lastCount"].as_u64().ok_or("没有已确认导入批次")? as usize;
                    let digest=digest(state,"lastBatchSha256")?;
                    let payload=json!({"token":state["token"],"batchSha256":digest});
                    if rollback {
                        let plan=peer.call("rulePackageRollbackPlan",payload.clone())?;
                        if !confirm_rollback(weak,&plan,count)? { return Ok(String::new()); }
                        refresh_after=true;
                    }
                    let result=peer.call("rulePackageRollback",payload)?;
                    receipt(&result,count)?;
                    self.preview=None;self.detail.clear();
                    evidence(root,"rule-package-rolled-back",&result)?;
                    if rollback { change=Some(Change::PreserveSelection); }
                    Ok(format!("已移除本批{count}个新规则；其他规则、旧任务、原包及组织数据保留。"))
                }
                Action::Observe|Action::EndObservation=>{
                    let state=self.state.as_ref().ok_or("请先读取规则包登记")?;
                    let id=field(&state["pending"],"operationId")?;
                    let ending=matches!(action,Action::EndObservation);
                    let status=peer.call(if ending{"rulePackageEndObservation"}else{"rulePackageObserve"},json!({"operationId":id}))?;
                    evidence(root,"rule-package-observed",&status)?;
                    Ok(match field(&status,"outcome")?{
                        "confirmed" if !ending=>{
                            digest(&status,"token")?;
                            change=Some(Change::PreserveSelection);
                            "已只读核对并更新持久登记；没有重复提交，其他规则和旧任务保留。".into()
                        }
                        "ended" if ending=>"已结束该登记核对，没有改规则、证明原结果或重发操作。".into(),
                        "pending" if !ending=>pending_notice(&state["pending"],&status)?,
                        _=>return Err("规则包核对回执无效".into()),
                    })
                }
            }
        })();
        if cancel.as_ref().is_some_and(|flag| flag.load(Ordering::Acquire)) {
            self.restore_read(previous, previous_detail);
            return None;
        }
        if declined { return None; }
        if selected && !confirming_import {
            if let Err(error)=&result {
                let message=package_notice(error.to_string());
                post(weak,move|ui|{ui.invoke_package_prepared(message.into());});
                return None;
            }
        }
        let mut message=match result{
            Ok(value)=>value,
            Err(error)=>{
                let message=error.to_string();
                let _=evidence(root,"rule-package-rejected",&json!({"reason":message}));
                package_notice(message)
            }
        };
        if refresh_after{
            if let Err(error)=self.refresh(peer){message.push_str(&format!("；登记读取未完成：{}",package_notice(error.to_string())));}
        }
        let notice = (from_menu || selected || change.is_some()).then(||message.clone());
        let detail = inspecting.map(|index| (index, if message.is_empty(){self.detail.clone()}else{message.clone()}));
        let render = self.render(message);
        let accepted = publish_read(weak,cancel,move |ui| {
            if from_menu { return ui.get_section()==2 && !ui.get_rule_dirty() && !ui.get_owned_dialog_open(); }
            if let Some(path) = expected_path {
                return ui.get_section()==15 && ui.get_rule_package_path() == path.as_str() && !ui.get_owned_dialog_open();
            }
            true
        }, move |ui| {
            if let Some(path) = picked_path { ui.set_rule_package_path(path.into()); }
            if let Some(text) = notice.filter(|_|ui.get_section()==2) {
                if ui.get_rule_status().as_str() == text { ui.invoke_announce_status(text.into()); }
                else { ui.set_rule_status(text.into()); }
            }
            render(&ui);
            if let Some((index, text)) = detail { ui.invoke_package_inspected(index,text.into()); }
            if let Some(response) = loaded { ui.invoke_package_loaded(response.to_string().into()); }
        });
        if !accepted {
            self.restore_read(previous, previous_detail);
            return None;
        }
        change
    }

    pub(super) fn can_refresh_editor(weak:&slint::Weak<SearchWindow>) -> bool {
        let (send, receive) = std::sync::mpsc::sync_channel(1);
        post(weak, move |ui| {
            let ready = ui.get_section()==2 && !ui.get_rule_dirty()
                && !ui.get_exit_pending() && !ui.get_exit_preparing() && !ui.get_owned_dialog_open();
            let _ = send.send(ready);
        });
        receive.recv_timeout(std::time::Duration::from_secs(30)).unwrap_or(false)
    }

    fn restore_read(&mut self, previous: Option<Self>, detail: Option<String>) {
        if let Some(previous) = previous { *self = previous; }
        if let Some(detail) = detail { self.detail = detail; }
    }

    fn refresh(&mut self,peer:&mut Peer)->Result<String>{
        self.state=None;
        let state=peer.call("rulePackageState",json!({}))?;
        digest(&state,"token")?;
        let last=state["lastCount"].as_u64().filter(|count|*count<=1024).ok_or("规则包登记数量无效")?;
        if last>0{digest(&state,"lastBatchSha256")?;}
        if !state["pending"].is_null(){
            require(field(&state["pending"],"operationId")?.len()==32&&matches!(field(&state["pending"],"action")?,"Import"|"Rollback"),"待确认登记无效")?;
        }
        let message=if state["pending"].is_object(){"有待确认的规则包操作".into()}else{String::new()};
        self.state=Some(state);
        Ok(message)
    }

    fn render(&self,message:String) -> impl FnOnce(&SearchWindow) + Send + 'static {
        let rows=self.preview.as_ref().map(|preview|preview.rows.iter().enumerate().map(|(i,(name,enabled))|ChoiceRow{
            key:i.to_string().into(),name:name.as_str().into(),detail:"".into(),badge:if *enabled{"启用".into()}else{"停用".into()},checked:preview.marked.contains(&i),
        }).collect::<Vec<_>>()).unwrap_or_default();
        let chosen=self.preview.as_ref().map_or(0,|preview|preview.marked.len()) as i32;
        let detail=self.detail.clone();
        let ready=self.state.is_some();
        let recovery=recovery_key(self.state.as_ref());
        let pending=self.state.as_ref().is_some_and(|state|state["pending"].is_object());
        let last=self.state.as_ref().and_then(|state|state["lastCount"].as_u64()).unwrap_or(0) as i32;
        move |ui| {
            ui.set_rule_package_rows(ModelRc::new(VecModel::from(rows)));ui.set_rule_package_chosen(chosen);ui.set_rule_package_detail(detail.into());
            ui.set_package_recovery(recovery.into());
            ui.set_rule_package_ready(ready);ui.set_rule_package_pending(pending);ui.set_rule_package_last(last);
            ui.set_rule_package_confirm(0);ui.set_rule_package_status(message.into());
        }
    }
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn queued_preview_cancel_preserves_workspace_and_ignores_abandoned_reply() {
        use std::sync::mpsc::sync_channel;
        for (cancelled, current) in [(true, true), (false, false), (false, true)] {
            let (send, receive) = sync_channel::<bool>(0);
            let (queued, ready) = sync_channel(0);
            let cancel = AtomicBool::new(false);
            let worker = std::thread::spawn(move || {
                let mut old = Workspace::default();
                let value = json!({"sha256":"A".repeat(64),"token":"B".repeat(64),"available":1,
                    "rows":[{"index":0,"name":"原规则","enabled":true}]});
                let mut preview = preview_reply("old.json".into(), &value).unwrap();
                preview.marked.insert(0);
                old.preview = Some(preview);
                old.detail = "原摘要".into();
                let mut workspace = Workspace::default();
                workspace.detail = "新摘要".into();
                queued.send(()).unwrap();
                if !receive.recv().unwrap() { workspace.restore_read(Some(old), None); }
                workspace
            });
            ready.recv().unwrap();
            cancel.store(cancelled, Ordering::Release);
            let published = accept_read(&cancel, send, || current);
            assert_eq!(published, !cancelled && current);
            let workspace = worker.join().unwrap();
            if published {
                assert_eq!(workspace.detail, "新摘要");
            } else {
                let old = workspace.preview.unwrap();
                assert_eq!(old.path, Path::new("old.json"));
                assert_eq!(old.marked, BTreeSet::from([0]));
                assert_eq!(workspace.detail, "原摘要");
            }
        }
        let (send, receive) = sync_channel(0);
        drop(receive);
        assert!(!accept_read(&AtomicBool::new(false), send, || true));
    }

    #[test]
    fn import_confirmation_binds_names_capacity_and_source() {
        let value=json!({"sha256":"A".repeat(64),"token":"B".repeat(64),"available":20,
            "rows":(0..13).map(|i|json!({"index":i,"name":format!("规则{i}"),"enabled":true})).collect::<Vec<_>>()});
        let preview=preview_reply("backup.json".into(),&value).unwrap();
        let mut plan=json!({"sha256":preview.sha,"token":preview.token,"count":13,"backup":false,
            "names":(0..12).map(|i|format!("规则{i}（2）")).collect::<Vec<_>>()});
        let text=import_question(&plan,&preview,13).unwrap();
        assert!(text.contains("新增13个规则集？") && text.contains("• 规则11（2）\n…") && text.contains("新规则默认启用"));
        assert_eq!(text.matches("• ").count(),12);
        assert!(import_question(&plan,&preview,12).is_err());
        plan["token"]=json!("C".repeat(64));
        assert!(import_question(&plan,&preview,13).is_err());
    }

    #[test]
    fn recovery_is_bound_to_action_and_id_and_respects_dirty_import(){
        let key=|kind:&str,id:&str|recovery_key(Some(&json!({"pending":{"action":kind,"operationId":id}})));
        assert_ne!(key("Import","a"),key("Import","b"));
        assert_ne!(key("Import","a"),key("Rollback","a"));
        let rows=recovery_items("file",&key("Import","a"),true);
        assert_eq!(rows.len(),5);
        assert_eq!(rows[2],("observe","核对规则包保存",false));
        assert_eq!(recovery_items("",&key("Rollback","a"),true)[0],("observe","核对规则包撤销结果",true));
        assert_eq!(recovery_items("error",&recovery_key(None),true).iter().map(|r|r.0).collect::<Vec<_>>(),["list-reload","reload"]);
        assert!(recovery_items("",&recovery_key(Some(&json!({"pending":null}))),false).is_empty());
    }
    #[test]
    fn preview_retains_duplicate_names_and_requires_ordinal_identity(){
        let path=PathBuf::from("backup.fsbackup.json");
        let mut reply=json!({"sha256":"A".repeat(64),"token":"B".repeat(64),"available":2,
            "rows":[{"index":0,"name":"同名","enabled":false},{"index":1,"name":"同名","enabled":true}]});
        let preview=preview_reply(path.clone(),&reply).unwrap();
        assert_eq!(preview.rows,vec![("同名".into(),false),("同名".into(),true)]);
        assert!(preview.marked.is_empty());
        assert_eq!(selected_index("1",&preview).unwrap(),1);
        assert!(selected_index("2",&preview).is_err());
        reply["rows"][1]["index"]=json!(0);
        assert!(preview_reply(path,&reply).is_err());
    }
    #[test]
    fn backup_receipt_rejects_empty_oversized_and_changed_snapshots(){
        let plan=json!({"token":"A".repeat(64),"count":2});
        assert_eq!(backup_count(&plan).unwrap(),2);
        for count in [0,1001] {
            assert!(backup_count(&json!({"token":plan["token"],"count":count})).is_err());
        }
        for changed in [json!({"token":"B".repeat(64),"count":2}), json!({"token":plan["token"],"count":1})] {
            assert!(backup_message(Path::new(""),&changed,Some(&plan)).unwrap_err().to_string().contains("不一致"));
        }
    }
    #[test]
    fn end_registration_warning_follows_organization_protection(){
        let mut pending=json!({"action":"Import","count":2});
        assert!(end_question(&pending).is_err());
        pending["protectsOrganization"]=json!(false);
        assert!(!end_question(&pending).unwrap().contains("晚到"));
        pending["protectsOrganization"]=json!(true);
        let question=end_question(&pending).unwrap();
        assert!(question.contains("涉及2个规则") && question.contains("晚到"));
    }
    #[test]
    fn pending_observation_requires_complete_counts_and_never_infers_failure() {
        let pending=json!({"action":"Import","count":3});
        let status=json!({"matching":1,"missing":1,"changed":1});
        assert!(pending_notice(&pending,&status).unwrap().contains("1 条未找到，1 条内容已变化"));
        assert!(pending_notice(&pending,&json!({"matching":1,"missing":1,"changed":0})).is_err());
        assert!(pending_notice(&pending,&json!({"matching":3,"missing":0,"changed":0})).is_err());
        assert!(pending_notice(&json!({"action":"Rollback"}),&json!({})).unwrap().contains("不会重发"));
    }
    #[test]
    fn rollback_confirmation_checks_count_and_limits_names() {
        let names=vec!["规则";12];
        let plan=json!({"count":13,"names":names});
        assert_eq!(confirmation_names(&plan,13).unwrap().split("\r\n").count(),12);
        assert!(confirmation_names(&plan,12).is_err());
        assert!(confirmation_names(&json!({"count":2,"names":["甲"]}),2).is_err());
        assert!(confirmation_names(&json!({"count":1,"names":[" "]}),1).is_err());
    }
    #[test]
    fn rollback_rejects_duplicate_and_partial_identity_receipts(){
        let a="a".repeat(32);
        let b="b".repeat(32);
        let token="C".repeat(64);
        assert_eq!(receipt(&json!({"token":token,"ids":[a,b]}),2).unwrap(),2);
        assert!(receipt(&json!({"token":token,"ids":[a,a]}),2).is_err());
        assert!(receipt(&json!({"token":token,"ids":[a]}),2).is_err());
    }
}

fn selected_index(key:&str,preview:&Preview)->Result<usize>{
    key.parse::<usize>().ok().filter(|index|*index<preview.rows.len()).ok_or("规则包预览选择无效".into())
}

fn receipt(value:&Value,expected:usize)->Result<usize>{
    digest(value,"token")?;
    let ids=value["ids"].as_array().ok_or("规则包回执缺少身份")?;
    let mut seen=BTreeSet::new();
    require(expected>0&&ids.len()==expected&&ids.iter().all(|id|id.as_str().is_some_and(|id|
        id.len()==32&&id.bytes().all(|b|b.is_ascii_hexdigit())&&seen.insert(id))),"规则包回执身份无效")?;
    Ok(ids.len())
}
