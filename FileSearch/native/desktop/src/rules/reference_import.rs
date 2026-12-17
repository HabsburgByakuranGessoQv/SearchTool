
//! Import an old list into the current editor. Applying does not write a rule.
use super::*;
use crate::ReferenceImportWindow;

pub(crate) fn scope(c:&Value)->String{
    let lines=&c["bodyLines"];
    let mode=if c["bodyLineByLine"]==true{"逐正文行判断"}else if lines.is_null(){"按整个文件判断"}else{"按正文范围判断"};
    let range=if lines.is_null(){String::new()}else if lines["last"].is_null(){
        format!("，从正文第 {} 行开始",lines["first"])
    }else{format!("，正文第 {} 至 {} 行",lines["first"],lines["last"])};
    let meta=match(c["includeFileName"]==true,c["includeFolderPath"]==true){
        (true,true)=>"，并沿用文件名和所在位置范围",(true,false)=>"，并沿用文件名范围",
        (false,true)=>"，并沿用所在位置范围",_=>""
    };
    format!("转换后沿用当前范围：{mode}{range}{meta}。请确认原词表的查找方式。")
}

fn conversion(input:&Value)->Value{
    let mut request=input.clone();
    let map=request.as_object_mut().unwrap();
    map.remove("kind");map.remove("text");
    let reference=map.remove("file").unwrap();
    map.insert("reference".into(),reference);
    map.insert("includeOriginalBytes".into(),json!(true));
    request
}
fn converted(input:&Value,reply:&Value)->Result<Value>{
    let original=&reply["source"];
    let name=input["kind"]=="Name";
    require(original["path"]==input["file"]["path"] && original["encoding"].as_str().is_some_and(|e|!e.is_empty()),"旧词表来源与请求不一致。")?;
    let mut source=json!({"base64":reply["originalBytes"],"sha256":original["sha256"],
        "encoding":input["file"]["encoding"],"wildcards":input["wildcards"],"requireAll":input["requireAll"],
        "normalizeQuotes":input["normalizeQuotes"]});
    if !name{source["referenceCase"]=json!(true);}
    for k in ["countMatchedRows","regexOperands","legacyLineLength","legacyLikeProfile","legacyDefaultNearGap"]{
        if !input[k].is_null() && input[k]!=false{source[k]=input[k].clone();}
    }
    require(original["bytes"].as_u64()==Some(rule_source::source_bytes(&source)?.len() as u64),"原始词表字节数不同。")?;
    let mut preview=json!({"kind":input["kind"],"entries":original["entries"],"issues":reply["issues"],"source":source});
    preview[if name{"nameCondition"}else{"bodyCondition"}]=reply["condition"].clone();
    verify_request(input,&preview)?;
    Ok(preview)
}

fn candidate(old:&Draft,form:&Form,preview:&Value)->Result<(Draft,String)>{
    let mut draft=old.clone();
    if draft.editable{draft.apply(form.clone())?;}
    let mut rule=draft.original.clone();
    let name=preview["kind"]=="Name";
    if draft.editable{
        rule["matchCase"]=json!(draft.case);
        if !draft.name_only && name{rule["condition"]=draft.root.serialize(1,&mut 0)?;}
        if let Some(node)=&draft.name_root{
            if !name{rule["nameCondition"]=node.serialize(1,&mut 0)?;}
            if draft.name_case{rule["nameMatchCase"]=json!(true);}else{rule.as_object_mut().unwrap().remove("nameMatchCase");}
            if draft.full_path{rule["nameScope"]=json!("FullPath");}else{rule.as_object_mut().unwrap().remove("nameScope");}
        }
    }
    rule["name"]=json!(form.name);
    if draft.name_only{
        rule["nameOnly"]=json!(true);rule["matchCase"]=json!(false);
        rule["condition"]=condition("Words",vec![]);
    }else{
        rule.as_object_mut().unwrap().remove("nameOnly");
        rule["condition"]=with_scope(&rule["condition"],&draft.scope)?;
    }
    if draft.editable && text_sources(&draft.original){
        let mut updated=rule.clone();
        detach_changed_sources(&draft.original,&mut updated);
        let other=if name{"bodyTextSource"}else{"nameTextSource"};
        require(rule[other]==updated[other],"另一项条件已修改，请先保存并确认原词表的处理方式。")?;
    }
    let mut notice=String::new();
    if name{
        rule["nameCondition"]=preview["nameCondition"].clone();
        rule["nameTextSource"]=preview["source"].clone();
    }else{
        require(!draft.name_only,"请先选择规则集并启用文件内容条件。")?;
        let body=&preview["bodyCondition"];
        require(body["type"]=="LegacyMatchedRows" || displayable(body,0),"条件较多或层级过深，请拆分词表后重试。")?;
        let (condition,change)=wordlist_body_scope(&rule["condition"],body)?;
        notice=change.unwrap_or_default();
        rule["condition"]=condition;
        rule["bodyTextSource"]=preview["source"].clone();
        rule.as_object_mut().unwrap().remove("bodyFileListSnapshot");
    }
    let mut next=Draft::open(rule,true)?;
    next.copied_organization=draft.copied_organization;
    next.reference_pending=true;
    next.domain(if name{Domain::Name}else{old.domain})?;
    Ok((next,notice))
}
struct CheckedDraft{token:String,form:Form,original:Value,input:Value,preview:Value}
#[derive(Default)]
struct State{checked:Option<CheckedDraft>,digest:String}
type Cache=Arc<std::sync::Mutex<State>>;
pub(crate) struct Job{
    dialog:slint::Weak<ReferenceImportWindow>,cache:Cache,stop:Arc<AtomicBool>,
    row:ImportRow,id:String,form:Form,apply:bool,settings:Option<PathBuf>,
}
#[derive(Default)]
struct Output{status:String,summary:String,issues:String,ready:bool}
impl Job{
    fn run(&mut self,book:&mut Book,peer:&mut Peer,root:&Path,policy:&Policy,out:&mut Output)->Result<()>{
        require(!self.stop.load(Ordering::Acquire),"已取消检查。")?;
        let mut cache=self.cache.lock().map_err(|_|"请重新打开转换窗口。")?;
        let draft=book.draft.as_ref().ok_or("请先选择规则集。")?;
        require(!book.conflict && !book.import_pending && book.source_edit.is_none() && draft.original["id"]==self.id,"规则条件已变化，请重新检查词表。")?;
        let token=book.token.as_deref().ok_or("请先读取规则。")?;
        if let Some(path)=&self.settings{
            cache.checked=None;
            let path=crate::wordlist_legacy_picker::checked_file(path,root,policy)?;
            let s:crate::rule_wordlist_editor::LegacySettings=serde_json::from_value(peer.file_list("readLegacyWordListSettings",json!(path),&self.stop)?)?;
            require(s.valid(),"旧设置结果无法确认。")?;
            if let Some(n)=s.profile{self.row.profile=n+1;}
            if let Some(n)=s.near_gap{self.row.gap=n.to_string().into();}
            if let Some(n)=s.line_length{self.row.line_length=if n==8192{1}else{2};}
            if let Some(q)=s.normalize_quotes{self.row.quotes=q;}
            out.status="已读取旧设置，请核对后检查词表。".into();
            return Ok(());
        }
        let input=request(&self.row,root,policy)?;
        if self.apply{
            let checked=cache.checked.take().ok_or("请先检查词表。")?;
            require(checked.token==token && checked.form==self.form && checked.original==draft.original && checked.input==input,
                "规则条件已变化，请重新检查词表。")?;
            let (next,_)=candidate(draft,&self.form,&checked.preview)?;
            book.draft=Some(next);
            book.text_export=None;book.selection_export=None;
            return Ok(());
        }
        cache.checked=None;
        let name=self.row.kind==0;
        let reply=peer.convert_reference(name,self.row.quotes,conversion(&input),&self.stop)?;
        require(!self.stop.load(Ordering::Acquire),"已取消检查。")?;
        let source=&reply["source"];
        let digest=field(source,"sha256")?;
        if !cache.digest.is_empty() && !cache.digest.eq_ignore_ascii_case(digest){
            out.status="词表内容与上次读取时不同。".into();
        }
        cache.digest=digest.into();
        let failures=reply["issues"].as_array().ok_or("词表检查回执不完整。")?;
        if !failures.is_empty(){
            out.status.push_str(&format!("有 {} 项暂不能转换，当前条件未改变。",failures.len()));
            out.issues=describe(&reply);
            return Ok(());
        }
        let preview=converted(&input,&reply)?;
        let (_,notice)=candidate(draft,&self.form,&preview)?;
        out.summary=if name{crate::task_conditions::describe_name(&reply["condition"])}
            else{crate::task_conditions::describe_saved_rule(&reply["condition"])?};
        out.status.push_str(&format!("已检查 {} 行（{}）。请核对条件，使用后保存规则集。{}",source["entries"],field(source,"encoding")?,notice));
        cache.checked=Some(CheckedDraft{token:token.into(),form:self.form.clone(),original:draft.original.clone(),input,preview});
        out.ready=true;
        Ok(())
    }
    pub(crate) fn execute(mut self,book:&mut Book,peer:&mut Peer,root:&Path,policy:&Policy,main:&slint::Weak<SearchWindow>){
        let mut out=Output::default();
        let result=self.run(book,peer,root,policy,&mut out);
        let applied=self.apply && result.is_ok();
        if applied{book.render(main);}
        if let Err(e)=result{out.status=e.to_string();}
        post(main,move|ui|{
            let Some(w)=self.dialog.upgrade() else{return;};
            w.set_busy(false);w.set_applying(false);
            if w.get_closing() || applied{
                hide_reference(&ui,&w);
                if applied{ui.set_rule_status(if self.row.kind==0{"名称条件已转换，请检查后保存规则集。"}else{"条件已转换，请检查后保存规则集。"}.into());}
                return;
            }
            if self.settings.is_some(){w.set_input(self.row);}
            w.set_status(out.status.into());w.set_issues(out.issues.into());
            w.set_summary(out.summary.into());w.set_ready(out.ready);
        });
    }
}


fn hide_reference(ui:&SearchWindow,w:&ReferenceImportWindow){
    let name=w.get_input().kind==0;
    desktop_shell::hide_owned_window(ui,w.window());
    ui.set_owned_dialog_open(false);
    w.invoke_reset();w.set_input(Default::default());
    ui.set_rule_source_return(if name{6}else{5});
    w.invoke_action("release".into());
}
pub(crate) fn wire(ui:&SearchWindow,w:&ReferenceImportWindow,start:PathBuf,tx:&SyncSender<Command>){
    desktop_shell::track_window_icons(w.window());
    let cache=Rc::new(RefCell::new(Cache::default()));
    let cancel=Rc::new(RefCell::new(Arc::new(AtomicBool::new(false))));
    let (owner,window,folder)=(ui.as_weak(),w.as_weak(),start.clone());
    ui.on_open_reference_import(move|name|{
        let (Some(ui),Some(w))=(owner.upgrade(),window.upgrade())else{return;};
        if !ui.get_ready() || ui.get_busy() || ui.get_owned_dialog_open() || ui.get_exit_pending() ||
            ui.get_section()!=2 || ui.get_rule_conflict() || ui.get_rule_import_pending() || ui.get_scanning() || ui.get_index_running() ||
            (!name && ui.get_rule_name_only()){return;}
        let id=ui.get_rule_id();
        let path=match folder_picker::pick_name_word_list(ui.window(),&folder){
            Ok(Some(p))=>p,Ok(None)=>return,Err(e)=>{ui.set_rule_status(e.to_string().into());return;}
        };
        if ui.get_rule_id()!=id || ui.get_busy() || ui.get_section()!=2 || ui.get_exit_pending(){return;}
        let Some(file)=path.to_str()else{ui.set_rule_status("词表路径无效。".into());return;};
        w.invoke_reset();w.set_closing(false);w.set_busy(false);w.set_applying(false);w.set_expanded(false);
        w.set_scope(if name{"按名称或完整路径判断。请确认原词表的查找方式。".into()}else{ui.get_reference_scope()});
        w.set_input(ImportRow{kind:if name{0}else{1},wildcards:true,path:file.into(),
            filename:path.file_name().and_then(|s|s.to_str()).unwrap_or(file).into(),..Default::default()});
        w.window().set_size(slint::LogicalSize::new(494.,if name{380.}else{600.}));
        ui.set_owned_dialog_open(true);
        if let Err(e)=desktop_shell::show_owned_window(&ui,w.window()){
            ui.set_owned_dialog_open(false);ui.set_rule_status(e.to_string().into());
        }else{w.invoke_focus_first();}
    });
    let (owner,window,stop)=(ui.as_weak(),w.as_weak(),cancel.clone());
    w.on_dismiss(move||{
        let (Some(ui),Some(w))=(owner.upgrade(),window.upgrade())else{return;};
        if w.get_applying() || w.get_closing(){return;}
        if w.get_busy(){
            w.set_closing(true);stop.borrow().store(true,Ordering::Release);
            w.set_status("正在取消检查，请稍候。".into());
        }else{hide_reference(&ui,&w);}
    });
    let window=w.as_weak();
    w.window().on_close_requested(move||{
        if let Some(w)=window.upgrade(){w.invoke_dismiss();}
        slint::CloseRequestResponse::KeepWindowShown
    });
    let (owner,window,tx)=(ui.as_weak(),w.as_weak(),tx.clone());
    w.on_action(move|op|{
        if op=="release"{*cache.borrow_mut()=Cache::default();return;}
        let (Some(ui),Some(w))=(owner.upgrade(),window.upgrade())else{return;};
        if w.get_busy() || w.get_closing() || !w.window().is_visible(){return;}
        if op=="copy"{
            let text=w.get_issues();
            if !text.is_empty(){
                w.set_status(match desktop_shell::copy_text(w.window(),text.as_str()){
                    Ok(())=>format!("已复制 {} 项问题，当前条件未改变。",text.lines().count()).into(),
                    Err(e)=>e.to_string().into()
                });
            }
            return;
        }
        if ui.get_busy() || ui.get_section()!=2 || ui.get_exit_pending() || ui.get_rule_conflict(){return;}
        let settings=if op=="settings"{
            match folder_picker::pick_legacy_file(w.window(),&start){
                Ok(Some(p))=>Some(p),Ok(None)=>return,Err(e)=>{w.set_status(e.to_string().into());return;}
            }
        }else{None};
        let apply=op=="apply";
        if apply && !w.get_ready(){return;}
        let stop=Arc::new(AtomicBool::new(false));
        *cancel.borrow_mut()=stop.clone();
        let job=Job{cache:cache.borrow().clone(),dialog:w.as_weak(),stop,row:w.get_input(),id:ui.get_rule_id().into(),
            form:crate::rule_form(&ui),apply,settings};
        w.invoke_reset();w.set_busy(true);w.set_applying(apply);
        w.set_status(if apply{"正在替换条件…"}else{"正在检查…"}.into());
        submit(&ui,&tx,Command::ReferenceImport(Box::new(job)));
        if !ui.get_busy(){w.set_applying(false);w.set_busy(false);w.set_status("未提交，请重试。".into());}
    });
}


#[cfg(test)]
mod tests{
    use super::*;
    use crate::rule_workspace::tests::form;
    #[test]
    fn conversion_checks_digest_path_and_length(){
        let input=json!({"kind":"Content","file":{"path":"C:\\QA\\中文.txt","encoding":"Automatic"},
            "wildcards":true,"requireAll":false,"normalizeQuotes":true,"regexOperands":false,"countMatchedRows":false});
        let request=conversion(&input);
        assert_eq!(request["reference"],input["file"]);
        assert_eq!(request["includeOriginalBytes"],true);
        assert!(request.get("file").is_none() && request.get("kind").is_none());
        let reply=json!({"originalBytes":"YQ==","issues":[],"condition":condition("Words",vec!["a".into()]),
            "source":{"path":input["file"]["path"],"entries":1,"bytes":1,"encoding":"UTF-8","sha256":rule_source::sha256(b"a").unwrap()}});
        let preview=converted(&input,&reply).unwrap();
        assert_eq!(preview["source"]["referenceCase"],true);
        assert!(preview["source"].get("regexOperands").is_none());
        for (key,value) in [("bytes",json!(2)),("path",json!("another")),("sha256",json!("A".repeat(64)))]{
            let mut bad=reply.clone();bad["source"][key]=value;
            assert!(converted(&input,&bad).is_err());
        }
    }
    #[test]
    fn replacing_name_keeps_unsaved_body_and_persists_only_after_save(){
        let value=json!({"id":"a".repeat(32),"name":"原规则","matchCase":false,"condition":condition("Words",vec!["原文".into()])});
        let old=Draft::open(value.clone(),false).unwrap();
        let mut f=form(&old);
        f.name="未保存名称".into();f.words="未保存正文".into();
        let preview=json!({"kind":"Name","nameCondition":name_condition("Contains","发票"),"source":{"sha256":"A".repeat(64)}});
        let (next,_)=candidate(&old,&f,&preview).unwrap();
        assert_eq!(old.original,value);
        assert_eq!(next.name,"未保存名称");
        assert_eq!(next.original["condition"]["words"],json!(["未保存正文"]));
        assert!(next.dirty && next.reference_pending && !next.editable);
        let body=json!({"kind":"Content","bodyCondition":condition("Words",vec!["新正文".into()]),"source":{"sha256":"B".repeat(64)}});
        let (both,_)=candidate(&next,&form(&next),&body).unwrap();
        assert_eq!(both.original["nameCondition"],preview["nameCondition"]);
        assert_eq!(both.original["nameTextSource"],preview["source"]);
        assert_eq!(both.original["bodyTextSource"],body["source"]);
    }
    #[test]
    fn scope_reports_line_range_and_metadata(){
        let text=scope(&json!({"bodyLines":{"first":4,"last":12},"includeFolderPath":true,"bodyLineByLine":true}));
        assert!(text.contains("逐正文行判断") && text.contains("第 4 至 12 行") && text.contains("所在位置"));
    }
}
