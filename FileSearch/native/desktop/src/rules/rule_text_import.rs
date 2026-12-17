
//! Import preview is tied to a catalog token and a dialog generation.
//! Only the checked DTOs are saved. Saving rechecks file identity without replacing the preview.
use super::*;
use base64::{Engine,engine::general_purpose::STANDARD};
use crate::{Command,ImportDetail,ImportRow,RuleTextImportWindow,desktop_shell,folder_picker,submit};
use slint::{ComponentHandle,Model};
use std::{path::PathBuf,rc::Rc,sync::mpsc::SyncSender,cell::RefCell};

const ENCODINGS:[&str;7]=["Automatic","Utf8","Utf16LittleEndian","Utf16BigEndian","Utf32LittleEndian","Utf32BigEndian","Chinese"];
const LIMIT:usize=8;
#[path="import_edit.rs"] mod edit;
#[path="import_preview.rs"] mod preview;
#[path="reference_import.rs"] pub(crate) mod reference;
#[derive(Clone)]
struct Checked {label:String,preview:Value}
impl Checked {
    fn kind(&self)->&str{self.preview["kind"].as_str().expect("verified preview")}
}
fn check_preview(result:&Value,kind:&str)->Result<usize>{
    let count=preview_entries(result,kind)?;
    let source=&result["source"];
    rule_source::source_bytes(source)?;
    require(source["wildcards"].is_boolean() && source["requireAll"].is_boolean() && source["normalizeQuotes"].is_boolean()
        && source["encoding"].as_str().is_some_and(|s|ENCODINGS.contains(&s))
        && (source["referenceCase"]==true)==(kind=="Content"),"词表原文选项无法确认。")?;
    Ok(count)
}

fn request(row:&ImportRow,root:&Path,policy:&Policy)->Result<Value>{
    let body=row.kind==1;
    let regex=body && row.regex;
    let wildcard=!regex && row.wildcards;
    let mut value=json!({"kind":if body{"Content"}else{"Name"},"file":null,"text":null,"wildcards":wildcard,
        "requireAll":row.all,"normalizeQuotes":row.quotes,"countMatchedRows":body && row.count_rows,"regexOperands":regex});
    if row.path.is_empty() || row.copy{
        require(!row.text.is_empty() && !row.text.contains('\0') && row.text.encode_utf16().count()<=128*1024,"请检查粘贴的文字，文字过长时可拆成几份导入。")?;
        value["text"]=json!(row.text.as_str());
    }else{
        let path=rule_source::import_path(root,row.path.as_str(),policy)?;
        let encoding=ENCODINGS.get(row.encoding as usize).ok_or("无效的词表编码。")?;
        value["file"]=json!({"path":path,"encoding":encoding,"matchWholeName":true,"previewSha256":null});
    }
    if body && !regex{
        if !row.gap.trim().is_empty(){
            let gap=row.gap.trim();
            value["legacyDefaultNearGap"]=json!(gap.parse::<u32>().ok().filter(|&n|n<=32768 && gap.bytes().all(|b|b.is_ascii_digit()))
                .ok_or("旧词距请输入 0 至 32768 之间的整数，或留空。")?);
        }
        if row.profile!=0{require((1..=3).contains(&row.profile),"请核对旧版相似方式。")?;value["legacyLikeProfile"]=json!(row.profile-1);}
        if wildcard && row.line_length!=0{value["legacyLineLength"]=json!(match row.line_length{1=>8192,2=>20480,_=>return Err("长行设置无效。".into())});}
    }
    require(serde_json::to_vec(&value)?.len()<768*1024,"词表输入超过通信限制。")?;
    Ok(value)
}

fn verify_request(input:&Value,preview:&Value)->Result<()>{
    let kind=field(input,"kind")?;
    check_preview(preview,kind)?;
    let source=&preview["source"];
    let encoding=input["file"]["encoding"].as_str().unwrap_or("Utf8");
    require(source["encoding"]==encoding &&
        ["wildcards","requireAll","normalizeQuotes","countMatchedRows","regexOperands"].iter()
        .all(|&k|(source[k]==true)==(input[k]==true)) &&
        ["legacyLineLength","legacyDefaultNearGap","legacyLikeProfile"].iter().all(|&k|source[k]==input[k]),
        "词表预检选项与提交内容不同。")?;
    if let Some(text)=input["text"].as_str(){
        let bytes=rule_source::source_bytes(source)?;
        let normalized=text.replace("\r\n","\n").replace('\r',"\n").replace('\n',"\r\n");
        require(bytes.strip_prefix(&[239,187,191]).unwrap_or(&bytes)==normalized.as_bytes(),"粘贴文字与原文回执不同。")?;
    }
    Ok(())
}
fn has_field(rule:&Value,kind:&str)->bool{
    if kind=="Name"{!rule["nameCondition"].is_null()}else{rule["nameOnly"]!=true}
}
fn needs_merge(entries:&[Checked],target:i32,current:Option<&Value>)->bool{
    target!=0 && entries.iter().enumerate().any(|(i,item)|entries[..i].iter().any(|prev|prev.kind()==item.kind())
        || target==3 && current.is_some_and(|r|has_field(r,item.kind())))
}
fn merge(entries:&[Checked],target:i32,current:Option<&Value>,all:bool,check_only:bool,mut call:impl FnMut(Value)->Result<Value>)->Result<Vec<Checked>>{
    let mut output=Vec::<Checked>::new();
    for item in entries{
        let kind=item.kind();
        if output.iter().any(|old|old.kind()==kind){continue;}
        let mut sources=Vec::new();
        let mut count_conflict=false;
        if let Some(rule)=current.filter(|r|target==3 && has_field(r,kind)){
            let src=&rule[source_key(kind)];
            require(src.is_object(),"当前条件缺少可核对的原文。可以先分别导入，或明确替换对应条件。")?;
            rule_source::source_bytes(src)?;
            count_conflict=src["countMatchedRows"]==true && rule["condition"]["children"].as_array().is_some_and(|v|v.len()>1)
                && (src["requireAll"]==true)!=all;
            sources.push(src.clone());
        }
        for part in entries.iter().filter(|e|e.kind()==kind){
            let src=&part.preview["source"];
            count_conflict|=src["countMatchedRows"]==true && part.preview["entries"].as_u64().unwrap_or(0)>1 && (src["requireAll"]==true)!=all;
            sources.push(src.clone());
        }
        if sources.len()==1{output.push(item.clone());continue;}
        let counted=sources.iter().filter(|s|s["countMatchedRows"]==true).count();
        require(counted==0 || counted==sources.len(),"词表计数方式不同，请分别保存或先统一计数方式。")?;
        require(!count_conflict,"词表原有的行关系与所选关系不同，请选择相同关系或分别保存。")?;
        let profile=sources.iter().map(|s|&s["legacyLikeProfile"]).find(|p|!p.is_null());
        require(sources.iter().all(|s|s["legacyLikeProfile"].is_null() || Some(&s["legacyLikeProfile"])==profile),
            "这些词表的旧版相似方式不同，请分别保存。")?;
        let input=json!({"kind":kind,"sources":sources,"requireAll":all});
        require(serde_json::to_vec(&input)?.len()<768*1024,"合并的词表超过通信限制。")?;
        if check_only{continue;}
        let preview=call(input)?;
        check_preview(&preview,kind)?;
        let source=&preview["source"];
        require(source["encoding"]=="Utf8" && source["requireAll"]==all &&
            source["wildcards"]==sources[0]["wildcards"] &&
            (source["regexOperands"]==true)==(sources[0]["regexOperands"]==true) &&
            (source["referenceCase"]==true)==sources.iter().any(|s|s["referenceCase"]==true) &&
            source["legacyLineLength"]==sources[0]["legacyLineLength"] &&
            source["legacyDefaultNearGap"]==sources[0]["legacyDefaultNearGap"] &&
            &source["legacyLikeProfile"]==profile.unwrap_or(&Value::Null) &&
            (source["countMatchedRows"]==true)==(counted>0),"合并后的匹配设置与提交内容不同。")?;
        output.push(Checked{label:item.label.clone(),preview});
    }
    Ok(output)
}
pub(super) fn unique_name(label:&str,rules:&[Value])->String{
    let mut base=label.trim().to_owned();
    if base.is_empty(){base="导入词表".into();}
    for n in 1..=rules.len()+1{
        let suffix=if n==1{String::new()}else{format!("（{n}）")};
        while base.encode_utf16().count()+suffix.encode_utf16().count()>100{base.pop();}
        let name=format!("{}{suffix}",base.trim_end());
        if !rules.iter().any(|r|crate::file_list_selection::same(r["name"].as_str().unwrap_or_default(),&name,false)){return name;}
    }
    unreachable!("more candidates than catalog entries")
}
fn displayable(body:&Value,depth:usize)->bool{
    depth<=8 && body["children"].as_array().is_none_or(|nodes|nodes.iter().all(|node|displayable(node,depth+1)))
}
fn assemble(entries:&[Checked],target:i32,current:Option<&Value>,catalog:&[Value])->Result<(Vec<Value>,usize,String)>{
    require((1..=LIMIT).contains(&entries.len()) && (0..=3).contains(&target),"请先完成全部词表检查。")?;
    let prior=if target>=2{Some(current.ok_or("请先保存当前规则集。")?)}else{None};
    let mut rules=catalog.iter().filter(|r|prior.is_none_or(|old|old["id"]!=r["id"])).cloned().collect::<Vec<_>>();
    let selected=rules.len();
    let mut notice=String::new();
    for group in entries.chunks(if target==0{1}else{entries.len()}){
        let mut rule=if let Some(old)=prior{old.clone()}else{
            json!({"id":crate::new_guid()?,"name":unique_name(&group[0].label,&rules),"nameOnly":true,
                "condition":condition("Words",vec![]),"matchCase":false})
        };
        let mut kinds=BTreeSet::new();
        for part in group{
            let kind=part.kind();
            require(kinds.insert(kind),"请先检查同用途词表的合并结果。")?;
            let preview=&part.preview;
            if kind=="Name"{rule["nameCondition"]=preview["nameCondition"].clone();}
            else{
                require(preview["bodyCondition"]["type"]=="LegacyMatchedRows" || displayable(&preview["bodyCondition"],0),"正文条件层级过深，请拆分后再导入。")?;
                let (body,scope)=wordlist_body_scope(&rule["condition"],&preview["bodyCondition"])?;
                if let Some(msg)=scope{notice=msg;}
                rule["condition"]=body;
                rule.as_object_mut().unwrap().remove("nameOnly");
                require(rule["bodyFileListSnapshot"].is_null(),"现有正文来自词表组合，不能静默覆盖来源。")?;
            }
            rule[source_key(kind)]=preview["source"].clone();
        }
        if target==1 && kinds.len()==2{notice="名称和正文需同时满足。".into();}
        rules.push(rule);
    }
    require(rules.len()<=1000,"规则数量超过限制。")?;
    Ok((rules,selected,notice))
}


#[derive(Default)]
struct Session {
    token:Option<String>,
    checked:Vec<(i32,Value,Value)>,
    plan:Option<(i32,Vec<Value>,usize)>,
}
type Shared=Arc<std::sync::Mutex<Session>>;
pub(crate) struct Job {
    window:slint::Weak<RuleTextImportWindow>,
    session:Shared,
    stop:Arc<AtomicBool>,
    action:String,version:i32,rows:Vec<ImportRow>,target:i32,relation:i32,current:String,retain:bool,
    settings:Option<(usize,PathBuf)>,
}
#[derive(Default)]
struct Feedback {
    lines:Vec<ImportDetail>,
    rows:Vec<ImportRow>,needs_merge:bool, ready:bool,merged:bool, notice:String,message:String,
    meanings:Vec<crate::ImportMeaning>,tree:Vec<crate::ImportPreviewNode>,impact:String,
}
fn describe(result:&Value)->String{
    if let Some(issues)=result["issues"].as_array().filter(|v|!v.is_empty()){
        return issues.iter().map(|issue|{
            let n=issue["line"].as_u64().unwrap_or(0);
            let col=issue["column"].as_u64().map(|c|format!("，第 {c} 列附近")).unwrap_or_default();
            let prefix=if n>0{format!("第 {n} 行{col}：")}else{String::new()};
            format!("{prefix}{}",issue["reason"].as_str().unwrap_or("请检查词表"))
        }).collect::<Vec<_>>().join("\n");
    }
    result["sample"].as_array().into_iter().flatten().map(|row|
        format!("第 {} 行：{}",row["line"],row["text"].as_str().unwrap_or_default())).collect::<Vec<_>>().join("\n")
}
impl Job {
    fn active(&self)->Result<()>{require(!self.stop.load(Ordering::Acquire),"已停止词表检查。")}
    fn prepare(&self,session:&mut Session,book:&Book,peer:&mut Peer,root:&Path,policy:&Policy,out:&mut Feedback)->Result<()>{
        session.plan=None;
        let mut items=Vec::new();
        let mut checked=Vec::new();
        for row in &self.rows{
            self.active()?;
            let mut display=row.clone();
            display.total=0;display.selected=0;display.passed=false;
            let result=(||->Result<()>{
                // 文件首次打开时读取完整原文。未修改的文件仍用文件请求，不套粘贴上限。
                if !display.path.is_empty() && !display.copy && (display.digest.is_empty() || display.loaded_encoding!=display.encoding) {
                    display.text="".into();display.original="".into();display.digest="".into();display.snapshot="".into();
                    read_copy(&mut display,root,policy)?;
                }
                if display.path.is_empty() && display.text.is_empty() {
                    return Err("请输入或粘贴要查找的内容。".into());
                }
                let mut input=request(&display,root,policy)?;
                input["includeDiagnostics"]=json!(true);
                input["includeLineMeanings"]=json!(true);
                let mut result=if let Some((_,_,v))=session.checked.iter().find(|(id,q,v)|*id==row.id && q==&input
                    && (display.path.is_empty() || display.copy || v["source"]["sha256"].as_str().is_some_and(|s|s.eq_ignore_ascii_case(&display.digest)))){
                    v.clone()
                }else{peer.preview_text_import(false,input.clone(),&self.stop)?};
                self.active()?;
                if result["issues"].as_array().is_some_and(|a|!a.is_empty()) {
                    edit::diagnostics(&mut display,&result,&mut out.lines)?;
                    return Err("请核对这份词表。".into());
                }
                verify_request(&input,&result)?;
                if !display.path.is_empty() && !display.copy {
                    require(field(&result["source"],"sha256")?.eq_ignore_ascii_case(&display.digest),"文件已变化，原文已保留。请重新读取。")?;
                }
                preview::collect_meanings(&display,&result,&mut out.meanings);
                display.passed=true;
                checked.push((row.id,input,result.clone()));
                preserve_copy(&display,&mut result)?;
                display.status=format!("{} 条 · {}",result["entries"],result["encoding"].as_str().unwrap_or_default()).into();
                items.push(Checked{label:row.label.to_string(),preview:result});
                Ok(())
            })();
            if let Err(error)=result{if display.total==0 {display.status=error.to_string().into();}}
            out.rows.push(display);
        }
        self.active()?;
        session.checked=checked;
        if items.len()!=self.rows.len() || items.is_empty() {
            let msg=out.rows.iter().find(|row| !session.checked.iter().any(|(id,_,_)|*id==row.id))
                .map(|r| if out.rows.len()>1 {format!("{} · {}",r.label,r.status)}else{r.status.to_string()})
                .unwrap_or_else(||"请先添加词表。".into());
            return Err(msg.into());
        }
        let current=if self.target>=2{
            require(!self.retain && !book.conflict,"请先保存当前规则集。")?;
            Some(book.selected_saved(&self.current)?)
        }else{None};
        out.impact=preview::impact(self.target,current,&items);
        out.needs_merge=needs_merge(&items,self.target,current);
        if self.target==1 && items.iter().any(|r|r.kind()=="Name") && items.iter().any(|r|r.kind()=="Content"){
            out.notice="名称和正文需同时满足。".into();
        }
        if out.needs_merge {
            require(matches!(self.relation,0|1),"请选择同用途词表之间的匹配关系。名称和正文仍需同时满足。")?;
            if self.action!="merge"{
                // Check relation compatibility without reading sources again.
                merge(&items,self.target,current,self.relation==1,true,|_|unreachable!())?;
                out.ready=true;
                out.message="请先预览合并后的词表。".into();
                return Ok(());
            }
            items=merge(&items,self.target,current,self.relation==1,false,|input|{
                self.active()?;
                peer.preview_text_import(true,input,&self.stop)
            })?;
            out.merged=true;
        }
        self.active()?;
        let (rules,index,notice)=assemble(&items,self.target,current,&book.rules)?;
        require(serde_json::to_vec(&rules)?.len()<768*1024,"规则内容过多，请拆分后再导入。")?;
        for rule in &rules[index..]{
            self.active()?;
            preview::project(&Draft::open(rule.clone(),false)?,&mut out.tree);
        }
        if !notice.is_empty(){out.notice=notice;}
        out.ready=true;
        out.message=if self.target<2 {
            let count=rules.len()-index;
            format!("将新建 {count} 个规则集 · {} 条有效输入",session.checked.iter().map(|(_,_,item)|item["entries"].as_u64().unwrap_or(0)).sum::<u64>())
        }else{"已检查，可保存".into()};
        session.plan=Some((self.version,rules,index));
        Ok(())
    }

    fn run(&self,book:&mut Book,peer:&mut Peer,root:&Path,policy:&Policy,main:&slint::Weak<SearchWindow>,out:&mut Feedback)->Result<bool>{
        self.active()?;
        let mut session=self.session.lock().map_err(|_|"词表草稿不可用，请重新打开。")?;
        if book.token.is_none(){book.load(peer.call("ruleSnapshot",json!({}))?)?;}
        let token=book.token.as_deref().ok_or("请先读取规则。")?;
        require(!book.conflict && session.token.get_or_insert_with(||token.to_owned()).as_str()==token,"规则集已变化，请关闭预览后重新导入。")?;
        if self.action=="save"{
            edit::verify_sources(&self.rows,root,policy)?;
            let (version,rules,index)=session.plan.take().ok_or("请先完成全部词表检查。")?;
            require(version==self.version,"词表输入已经变化，请重新检查。")?;
            let count=rules.len()-index;
            let first=&rules[index];
            let draft=if self.retain{None}else{Some(Draft::open(first.clone(),false)?)};
            self.active()?;
            book.write_verified_rules(&rules,true,true,peer)?;
            if let Some(draft)=draft{
                book.draft=Some(draft);book.import_pending=false;book.source_edit=None;
                book.text_export=None;book.selection_export=None;
                book.render(main);
                post(main, |ui| ui.invoke_reveal_selected_rule());
            }else{book.render_list(main);}
            out.message=if count==1{format!("已保存规则集“{}”。",field(first,"name")?)}else{format!("已保存 {count} 个规则集。")};
            return Ok(true);
        }
        if let Some((index,path))=&self.settings{
            let path=crate::wordlist_legacy_picker::checked_file(path,root,policy)?;
            let settings:crate::rule_wordlist_editor::LegacySettings=serde_json::from_value(peer.file_list("readLegacyWordListSettings",json!(path),&self.stop)?)?;
            require(settings.valid(),"旧设置结果无法确认。")?;
            out.rows=self.rows.clone();
            let row=out.rows.get_mut(*index).ok_or("词表已变化。")?;
            row.old_profile=0;row.old_gap="".into();row.old_length=0;row.old_quotes=0;
            if let Some(n)=settings.profile{row.old_profile=n+1;}
            if let Some(n)=settings.near_gap{row.old_gap=n.to_string().into();}
            if let Some(n)=settings.line_length{row.old_length=if n==8192{1}else{2};}
            if let Some(q)=settings.normalize_quotes{row.old_quotes=if q{2}else{1};}
            out.message="已读取旧设置，请核对。".into();
            return Ok(false);
        }
        self.prepare(&mut session,book,peer,root,policy,out)?;
        Ok(false)
    }
}


fn decode_copy(bytes:&[u8],encoding:i32)->Result<String>{
    let requested=ENCODINGS.get(encoding as usize).ok_or("无效的词表编码。")?;
    let (codec,skip)=Codec::detect(bytes,requested)?;
    codec.decode(&bytes[skip..])
}
fn preserve_copy(row:&ImportRow,result:&mut Value)->Result<()>{
    if row.copy && row.text==row.original{
        let encoding=ENCODINGS.get(row.encoding as usize).ok_or("无效的词表编码。")?;
        let source=&mut result["source"];
        source["base64"]=json!(row.snapshot.as_str());
        source["sha256"]=json!(row.digest.as_str());
        source["encoding"]=json!(encoding);
        let bytes=rule_source::source_bytes(source)?;
        require(decode_copy(&bytes,row.encoding)?==row.text.as_str(),"副本的原始字节与预览不一致。")?;
        result["encoding"]=json!(row.format.as_str());
    }
    Ok(())
}
fn read_source(row:&ImportRow,root:&Path,policy:&Policy)->Result<Vec<u8>>{
    use std::io::Read;
    use std::os::windows::fs::{OpenOptionsExt,MetadataExt};
    let path=rule_source::import_path(root,row.path.as_str(),policy)?;
    let file=std::fs::OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(&path)?;
    let meta=file.metadata()?;
    require(meta.is_file() && meta.file_attributes() & (0x400|0x1000|0x400000|0x40000)==0 && (1..=1024*1024).contains(&meta.len()),"词表文件不可用或过大。")?;
    let mut bytes=Vec::new();
    file.take(meta.len()+1).read_to_end(&mut bytes)?;
    require(bytes.len() as u64==meta.len() && !bytes.is_empty(),"词表文件读取不完整。")?;
    Ok(bytes)
}
fn read_copy(row:&mut ImportRow,root:&Path,policy:&Policy)->Result<()>{
    let bytes=read_source(row,root,policy)?;
    let text=decode_copy(&bytes,row.encoding)?;
    require(!text.is_empty() && !text.contains('\0') ,"文件中没有可读取的文字，请核对编码。")?;
    row.digest=rule_source::sha256(&bytes)?.into();
    row.snapshot=STANDARD.encode(&bytes).into();
    row.format=Codec::detect(&bytes,ENCODINGS[row.encoding as usize])?.0.label().into();
    row.original=text.into();row.text=row.original.clone();row.copy=false;row.loaded_encoding=row.encoding;
    Ok(())
}

fn hide(ui:&SearchWindow,w:&RuleTextImportWindow){
    desktop_shell::hide_owned_window(ui,w.window());
    ui.set_owned_dialog_open(false);
    w.set_first_input("".into());w.set_rows(Default::default());w.set_view(Default::default());w.set_issues(Default::default());w.set_choices(Default::default());
    w.set_lines(Default::default());w.set_checked_version(-1);
    w.set_previewing(false);w.set_tree(Default::default());w.set_meanings(Default::default());w.set_impact("".into());w.set_notice("".into());w.set_message("".into());
    ui.set_rule_source_return(3);
    w.invoke_release();
}
impl Job {
    pub(crate) fn execute(self,book:&mut Book,peer:&mut Peer,root:&Path,policy:&Policy,main:&slint::Weak<SearchWindow>){
        let mut out=Feedback::default();
        let result=self.run(book,peer,root,policy,main,&mut out);
        let saved=matches!(result,Ok(true));
        let failed=result.is_err();
        if let Err(err)=result{out.message=err.to_string();}
        let blocked=book.conflict;
        if blocked{book.render(main);}
        post(main,move|ui|{
            let Some(w)=self.window.upgrade() else{return;};
            if !w.window().is_visible(){return;}
            w.set_busy(false);w.set_writing(false);
            if saved{
                hide(&ui,&w);
                ui.set_rule_status(out.message.into());
                return;
            }
            if w.get_closing(){hide(&ui,&w);return;}
            if w.get_version()!=self.version || self.stop.load(Ordering::Acquire){if w.get_rows().row_count()>0 {w.invoke_defer_check();}return;}
            if self.rows.len()==out.rows.len(){
                if self.settings.is_none(){
                    w.set_lines(ModelRc::new(VecModel::from(out.lines)));
                    w.set_checked_version(self.version);
                }
                let model=w.get_rows();
                for (i,mut row) in out.rows.into_iter().enumerate(){
                    if let Some(live)=model.row_data(i){row.selected=live.selected;}
                    model.set_row_data(i,row);
                }
            }
            w.set_blocked(blocked);
            w.set_message(out.message.into());
            w.set_notice(out.notice.into());
            if self.settings.is_none() {
                out.meanings.sort_unstable_by_key(|m|(m.file,m.line));
                w.set_meanings(ModelRc::new(VecModel::from(out.meanings)));
                if failed{out.tree.clear();}
                w.set_tree(ModelRc::new(VecModel::from(out.tree)));
                w.set_impact(out.impact.into());
                if failed {w.set_previewing(false);}
            }
            w.set_ready(out.ready && !failed);
            w.set_needs_merge(out.needs_merge);
            w.set_merged(out.merged);
            if !failed && out.merged {w.invoke_show_preview();}
            if let Some((index,_))=&self.settings {if !failed && *index==w.get_active() as usize {w.set_settings_pending(true);}else{w.invoke_defer_check();}}
            w.invoke_refresh();
        });
    }
}


fn dropped_package(files:&mut Vec<PathBuf>)->Result<Option<String>>{
    let hint="请拖入一份本机规则备份（JSON），或 1 至 8 份本机 TXT/LST 词表。";
    require((1..=LIMIT).contains(&files.len()),hint)?;
    for path in files.iter(){
        require(crate::search_scope::local_absolute(path) &&
            path.to_str().is_some_and(|s|!s.contains(['\r','\n','\0']) && s.encode_utf16().count()<=32760) &&
            path.file_name().and_then(|s|s.to_str()).is_some_and(crate::package_entry::safe_relative),hint)?;
        let ext=path.extension().and_then(|x|x.to_str()).unwrap_or("");
        if files.len()==1 && ext.eq_ignore_ascii_case("json"){
            return Ok(Some(path.to_str().ok_or(hint)?.to_owned()));
        }
        require(ext.eq_ignore_ascii_case("txt") || ext.eq_ignore_ascii_case("lst"),hint)?;
    }
    let mut seen=std::collections::HashSet::new();
    files.retain(|p|seen.insert(p.as_os_str().to_owned()));
    Ok(None)
}

pub(crate) fn drop_rules(ui:&SearchWindow,w:&RuleTextImportWindow,tx:&SyncSender<Command>,mut files:Vec<PathBuf>)->Result<()>{
    require(!w.get_line_open(),"请先完成当前行的编辑。")?;
    require(crate::rule_menu_ready(ui) && !ui.get_rule_conflict(),"请先完成当前操作，再拖入规则备份或词表。")?;
    let inline=ui.get_rule_import_open();
    require(!inline || (ui.get_rule_import_name().is_empty() && ui.get_rule_import_text().is_empty()
        && ui.get_rule_import_path().is_empty()),"请先完成或取消正在编辑的词表，已保留当前输入。")?;
    if let Some(path)=dropped_package(&mut files)?{
        require(!ui.get_rule_dirty(),"请先保存或放弃当前规则修改，再导入规则备份。")?;
        ui.set_rule_import_open(false);
        submit(ui,tx,Command::RulePackage(crate::rule_packages::Action::Picked(path)));
    }else{
        ui.invoke_open_text_import();
        if w.window().is_visible(){
            ui.set_rule_import_open(false);
            append(w,files,None,true)?;
        }
    }
    Ok(())
}

#[test]
fn rule_drop_validates_the_whole_batch_before_preview(){
    let txt=PathBuf::from(r"C:\词表\名称.TxT");
    let lst=PathBuf::from(r"C:\词表\正文.LST");
    let json=PathBuf::from(r"C:\词表\备份.JSON");
    let mut files=vec![txt.clone(),lst.clone(),txt.clone()];
    assert_eq!(dropped_package(&mut files).unwrap(),None);
    assert_eq!(files,vec![txt.clone(),lst.clone()]);
    assert_eq!(dropped_package(&mut vec![json.clone()]).unwrap().as_deref(),json.to_str());
    assert!(dropped_package(&mut vec![txt.clone();8]).is_ok());
    for mut bad in [vec![],vec![txt.clone();9],vec![json.clone(),txt],vec![json.clone(),json],
        vec![lst,"C:\\x.exe".into()],vec!["relative.txt".into()],vec![r"\\host\share\x.txt".into()]]{
        assert!(dropped_package(&mut bad).is_err());
    }
}

fn append(w:&RuleTextImportWindow,files:Vec<PathBuf>,paste:Option<String>,drop:bool)->Result<()>{
    if w.get_line_open() || w.get_writing() || w.get_closing() || w.get_blocked() || w.get_composing(){return Err("请先完成当前操作，再添加文件。".into());}
    require(w.get_first_input().is_empty() || paste.as_deref()==Some(w.get_first_input().as_str()),
        "编辑区里还有未处理的文字，请先缩短或移走这些文字。")?;
    w.invoke_finish_edit();
    let mut rows=w.get_rows().iter().collect::<Vec<_>>();
    require(files.len()+usize::from(paste.is_some())+rows.len()<=LIMIT,"一次最多导入 8 份词表，请分批处理。")?;
    let mut files=files;
    let mut seen=std::collections::HashSet::new();
    files.retain(|p|seen.insert(p.clone()));
    if let Some(n)=rows.iter().position(|r|files.iter().any(|p|p==Path::new(r.path.as_str()))) {
        w.set_active(n as i32);w.invoke_refresh();w.invoke_locate(rows[n].selected.max(1));
        return Err("文件已经在列表中。请选择其他文件，当前内容已保留。".into());
    }
    let count=files.len()+usize::from(paste.is_some());
    require(count>0,"请先选择词表。")?;
    if drop{
        require(files.iter().all(|p|p.extension().and_then(|x|x.to_str()).is_some_and(|s|
            s.eq_ignore_ascii_case("txt") || s.eq_ignore_ascii_case("lst"))),"请一次拖入 1 至 8 个本机 TXT 或 LST 文件。其他文件可用“添加文件”选择。")?;
    }
    let mut serial=w.get_serial();
    for path in files.into_iter().map(Some).chain(paste.as_ref().map(|_|None)){
        let label=path.as_ref().map_or("粘贴词表",|p|p.file_stem().and_then(|s|s.to_str()).unwrap_or("词表"));
        let label=if label.trim().is_empty(){"词表"}else{label};
        serial=serial.checked_add(1).ok_or("请重新打开导入窗口。")?;
        let file=path.as_ref().map(|p|p.to_str().ok_or("词表路径无效。")).transpose()?.unwrap_or("");
        let filename=path.as_ref().and_then(|p|p.file_name()).and_then(|s|s.to_str()).unwrap_or(label);
        rows.push(ImportRow{id:serial,filename:filename.into(),path:file.into(),label:label.into(),kind:if label.contains("名称")||label.contains("文件名"){0}else{1},
            wildcards:true,text:paste.as_deref().unwrap_or("").into(),..Default::default()});
    }
    w.set_serial(serial);
    if w.get_rows().row_count()>0 {
        if let Some(previous)=rows.get_mut(w.get_active() as usize){previous.selected=w.get_selected();}
    }
    w.set_active((rows.len()-count) as i32);
    w.set_selected(1);
    w.set_rows(ModelRc::new(VecModel::from(rows)));
    w.invoke_modified();
    w.invoke_focus_source();
    Ok(())
}
fn discard(w:&RuleTextImportWindow,index:Option<usize>)->bool{
    (w.get_first_input().is_empty() && !w.get_rows().iter().enumerate().any(|(i,r)|index.is_none_or(|n|n==i) && (r.copy || r.path.is_empty() && !r.text.is_empty() || r.renamed || r.options_changed)))
        || desktop_shell::confirm_with_default_no(w.window(),"导入词表","放弃未导入的修改？原文件不会改变。").unwrap_or(false)
}
pub(crate) fn wire(ui:&SearchWindow,w:&RuleTextImportWindow,start:PathBuf,tx:&SyncSender<Command>){
    use slint::winit_030::winit::event::WindowEvent;
    let session=Rc::new(RefCell::new(Shared::default()));
    let stop=Rc::new(RefCell::new(Arc::new(AtomicBool::new(false))));
    let weak=w.as_weak();
    let batch=Rc::new(RefCell::new(Vec::new()));
    let timer=slint::Timer::default();
    desktop_shell::track_window_icons_with(w.window(),move|window,event|{
        let WindowEvent::DroppedFile(file)=event else{return;};
        if !window.is_visible(){return;}
        if batch.borrow().len()<=LIMIT{batch.borrow_mut().push(file.clone());}
        if timer.running(){return;}
        let (weak,files)=(weak.clone(),batch.clone());
        timer.start(slint::TimerMode::SingleShot,std::time::Duration::ZERO,move||{
            let paths=std::mem::take(&mut *files.borrow_mut());
            if let Some(w)=weak.upgrade().filter(|w|w.window().is_visible()){
                if let Err(e)=append(&w,paths,None,true){w.set_message(e.to_string().into());}
            }
        });
    });
    let (owner,window)=(ui.as_weak(),w.as_weak());
    ui.on_open_text_import(move||{
        let (Some(ui),Some(w))=(owner.upgrade(),window.upgrade()) else{return;};
        if !ui.get_ready() || ui.get_busy() || ui.get_section()!=2 || ui.get_owned_dialog_open() || ui.get_rule_conflict() ||
            ui.get_index_running() || ui.get_scanning() || ui.get_exit_pending(){return;}
        w.invoke_reset();
        let mut targets:Vec<slint::SharedString>=vec!["分别新建规则集".into(),"放入同一个规则集".into()];
        let name=ui.get_rule_saved_name();
        if !ui.get_rule_dirty() && !name.is_empty(){
            targets.extend([format!("替换「{name}」的对应条件").into(),format!("追加到「{name}」").into()]);
        }
        w.set_targets(ModelRc::new(VecModel::from(targets)));
        w.window().set_size(slint::LogicalSize::new(744.,581.));
        ui.set_owned_dialog_open(true);
        if let Err(e)=desktop_shell::show_owned_window(&ui,w.window()){
            ui.set_owned_dialog_open(false);ui.set_rule_status(e.to_string().into());
        }else{w.invoke_focus_add();}
    });
    let delayed=w.as_weak();
    let timer=slint::Timer::default();
    w.on_defer_check(move||{
        let weak=delayed.clone();
        timer.start(slint::TimerMode::SingleShot,std::time::Duration::from_millis(220),move||{
            if let Some(w)=weak.upgrade().filter(|w|w.window().is_visible() && w.get_rows().row_count()>0 && !w.get_ready() && !w.get_closing()){
                w.invoke_act("check".into(),-1);
            }
        });
    });
    preview::wire(w);
    let history=edit::wire(w);
    let cache=session.clone();
    w.on_release(move||{*cache.borrow_mut()=Shared::default();*history.borrow_mut()=Default::default();});
    let cancel=stop.clone();
    w.on_interrupt(move||cancel.borrow().store(true,Ordering::Release));
    let (owner,window)=(ui.as_weak(),w.as_weak());
    w.on_dismiss(move||{
        let (Some(ui),Some(w))=(owner.upgrade(),window.upgrade()) else{return;};
        if w.get_line_open() || w.get_composing(){return;}
        w.invoke_finish_edit();
        if w.get_writing() || w.get_closing() || !discard(&w,None){return;}
        if w.get_busy(){w.set_closing(true);w.invoke_interrupt();}else{hide(&ui,&w);}
    });
    let window=w.as_weak();
    w.window().on_close_requested(move||{
        if let Some(w)=window.upgrade(){w.invoke_dismiss();}
        slint::CloseRequestResponse::KeepWindowShown
    });
    let (owner,window,tx)=(ui.as_weak(),w.as_weak(),tx.clone());
    w.on_act(move|op,index|{
        let (Some(ui),Some(w))=(owner.upgrade(),window.upgrade()) else{return;};
        if !w.window().is_visible() || w.get_closing() || w.get_writing() || w.get_blocked(){return;}
        let operation=op.as_str();
        if w.get_line_open() && operation!="check" {return;}
        let result=(||->Result<()>{
            match operation{
                "add"=>{if let Some(paths)=folder_picker::pick_file_lists(w.window(),&start)?{append(&w,paths,None,false)?;}return Ok(());}
                "start"=>{
                    let text=w.get_first_input();
                    if w.get_rows().row_count()>0 || text.is_empty(){return Ok(());}
                    require(text.encode_utf16().count()<=128*1024,"粘贴的文字过长，请分批导入。")?;
                    append(&w,vec![],Some(text.to_string()),false)?;
                    w.set_first_input("".into());
                    w.invoke_select_range(w.get_view().row_count() as i32,text.len() as i32,text.len() as i32);
                    return Ok(());
                }
                "paste"=>{
                    let text=crate::result_text_paste::clipboard_text().map_err(|_|"无法读取剪贴板，请重试。")?
                        .filter(|s|!s.is_empty()).ok_or("请先复制要导入的词表文字。")?;
                    require(text.encode_utf16().count()<=128*1024,"粘贴的文字过长，请分批导入。")?;
                    return append(&w,vec![],Some(text),false);
                }
                "remove"|"original"=>{
                    let mut rows=w.get_rows().iter().collect::<Vec<_>>();
                    let n=index as usize;
                    if n>=rows.len() || !discard(&w,Some(n)){return Ok(());}
                    if operation=="remove"{rows.remove(n);}else{
                        rows[n].copy=false;rows[n].text="".into();rows[n].original="".into();rows[n].digest="".into();rows[n].snapshot="".into();
                    }
                    w.set_active(index.min((rows.len() as i32-1).max(0)));
                    w.set_selected(rows.get(w.get_active() as usize).map_or(1,|r|r.selected.max(1)));
                    w.set_rows(ModelRc::new(VecModel::from(rows)));w.invoke_forget();w.invoke_modified();return Ok(());
                }
                "check"|"merge"|"save"|"settings"=>(),
                _=>return Err("未知的词表导入操作。".into())
            }
            if w.get_busy() || ui.get_busy() || w.get_composing(){
                if operation=="check"{w.invoke_defer_check();}
                return Ok(());
            }
            let settings=if operation=="settings"{
                let Some(path)=folder_picker::pick_legacy_file(w.window(),&start)? else{return Ok(());};
                Some((index as usize,path))
            }else{None};
            require(ui.get_ready() && !ui.get_exit_pending() && ui.get_section()==2 && !ui.get_scanning() && !ui.get_index_running(),"当前规则已变化。")?;
            let save=operation=="save";
            if save && (!w.get_ready() || w.get_tree().row_count()==0 || w.get_checked_version()!=w.get_version() || w.get_needs_merge() && !w.get_merged()){return Ok(());}
            let cancel=Arc::new(AtomicBool::new(false));
            *stop.borrow_mut()=cancel.clone();
            let job=Job{window:w.as_weak(),session:session.borrow().clone(),stop:cancel,
                action:operation.into(),
                version:w.get_version(),rows:w.get_rows().iter().collect(),target:w.get_target(),relation:w.get_relation(),
                current:ui.get_rule_id().into(),retain:ui.get_rule_dirty(),settings};
            w.set_busy(true);w.set_writing(save);w.set_ready(false);
            w.set_message(if save{"正在保存规则集…"}else if operation=="merge"{"正在检查合并结果…"}else{"正在检查词表…"}.into());
            submit(&ui,&tx,Command::TextImport(Box::new(job)));
            if !ui.get_busy(){w.set_busy(false);w.set_writing(false);return Err("词表检查未提交，请重试。".into());}
            Ok(())
        })();
        if let Err(err)=result{w.set_message(err.to_string().into());}
    });
}


#[cfg(test)]
pub(crate) fn verify_inputs(){
    let w=RuleTextImportWindow::new().unwrap();
    w.invoke_reset();
    assert!(append(&w,vec!["a.txt".into(),"b.zip".into()],None,true).is_err());
    assert_eq!(w.get_rows().row_count(),0);
    append(&w,vec!["名称.TXT".into(),"正文.lst".into()],None,true).unwrap();
    assert_eq!(w.get_rows().row_data(0).unwrap().kind,0);
    assert_eq!(w.get_rows().row_data(1).unwrap().kind,1);
    let version=w.get_version();
    assert!(append(&w,vec!["a.txt".into();7],None,true).is_err());
    assert_eq!(version,w.get_version());
    append(&w,vec![],Some("中文".into()),false).unwrap();
    assert_eq!(w.get_rows().row_data(2).unwrap().text,"中文");
    assert!(version<w.get_version());
}
#[cfg(test)]
mod tests{
    use super::*;
    fn checked(kind:&str)->Checked{
        let mut preview=json!({"kind":kind,"entries":2,"issues":[],"source":{"base64":"YQ0KYg==",
            "sha256":rule_source::sha256(b"a\r\nb").unwrap(),"wildcards":true,"encoding":"Utf8",
            "normalizeQuotes":false,"requireAll":false,"referenceCase":kind=="Content"}});
        preview[if kind=="Content"{"bodyCondition"}else{"nameCondition"}]=json!({"type":"Words"});
        Checked{label:"词表A".into(),preview}
    }
    #[test]
    fn paste_verifies_normalized_lines_and_hash(){
        let mut item=checked("Content");
        let input=json!({"kind":"Content","text":"a\nb","wildcards":true});
        verify_request(&input,&item.preview).unwrap();
        item.preview["source"]["base64"]=json!("YQ0KYw==");
        assert!(verify_request(&input,&item.preview).is_err());
    }
    #[test]
    fn separate_and_joint_targets(){
        let parts=[checked("Name"),checked("Content")];
        let (rules,idx,_)=assemble(&parts,0,None,&[json!({"name":"词表a"})]).unwrap();
        assert_eq!(idx,1);
        assert_eq!(rules[1]["name"],"词表A（2）");
        assert_eq!(rules[2]["name"],"词表A（3）");
        assert!(unique_name(&"😀".repeat(70),&[]).encode_utf16().count()<=100);
        let (rules,_,notice)=assemble(&parts,1,None,&[]).unwrap();
        assert_eq!(rules.len(),1);
        assert!(!notice.is_empty());
        assert!(rules[0]["nameCondition"].is_object() && rules[0]["condition"]["type"]=="Words");
        assert!(needs_merge(&parts,3,Some(&rules[0])));
        assert!(!needs_merge(&parts,2,Some(&rules[0])));
        let mut calls=0;
        merge(&parts,3,Some(&rules[0]),false,false,|q|{
            calls+=1;
            assert_eq!(q["sources"].as_array().unwrap().len(),2);
            Ok(checked(q["kind"].as_str().unwrap()).preview)
        }).unwrap();
        assert_eq!(calls,2);
    }
    #[test]
    fn reject_changed_merge_relation(){
        let parts=[checked("Name"),checked("Name")];
        assert!(merge(&parts,1,None,true,false,|_|Ok(checked("Name").preview)).is_err());
    }
    #[test]
    fn reject_count_conflict_before_rpc(){
        let mut item=checked("Content");
        item.preview["source"]["countMatchedRows"]=json!(true);
        assert!(merge(&[item.clone(),item],1,None,true,false,|_|panic!()).is_err());
    }
    #[test]
    fn copy_decoding(){
        assert_eq!(decode_copy(&[0xd6,0xd0,0xce,0xc4],0).unwrap(),"中文");
        assert_eq!(decode_copy(&[0xff,0xfe,65,0],0).unwrap(),"A");
        assert!(decode_copy(&[0xff],1).is_err());
    }
}

#[cfg(test)]
fn import_location(text:&str,line:i32,entry:&Value)->Option<(i32,i32)>{
    if line<1{return None;}
    let mut base=0;
    for _ in 1..line{
        base+=text[base..].find(['\r','\n'])?;
        base+=if text[base..].starts_with("\r\n"){2}else{1};
    }
    let raw=text[base..].split(['\r','\n']).next()?;
    let range=if entry["column"].is_null(){0..raw.len()}else{
        crate::rule_wordlist_editor::issue_navigation::selection(raw,
            entry["column"].as_i64()?.try_into().ok()?,entry["spanLength"].as_i64()?.try_into().ok()?)?
    };
    Some(((base+range.start).try_into().ok()?,(base+range.end).try_into().ok()?))
}

#[cfg(test)]
#[test]
fn physical_selection_in_copy(){
    let text="甲\r\n😀中\r末\n尾";
    let (a,b)=import_location(text,2,&json!({"column":2,"spanLength":1})).unwrap();
    assert_eq!(&text[a as usize..b as usize],"😀");
    assert_eq!(import_location(text,4,&Value::Null),Some((17,20)));
    assert!(import_location(text,5,&Value::Null).is_none());
}


#[cfg(test)]
#[test]
fn unchanged_copy_keeps_bytes_and_edited_copy_keeps_host_encoding(){
    let original=[0xff,0xfe,65,0,13,0,66,0];
    let mut row=ImportRow{copy:true,original:"A\rB".into(),text:"A\rB".into(),
        snapshot:STANDARD.encode(original).into(),format:"UTF-16 LE".into(),
        digest:rule_source::sha256(&original).unwrap().into(),..Default::default()};
    let mut result=json!({"source":{"encoding":"Utf8"}});
    preserve_copy(&row,&mut result).unwrap();
    assert_eq!(rule_source::source_bytes(&result["source"]).unwrap(),original);
    assert_eq!(result["source"]["encoding"],"Automatic");
    row.text="A\rC".into();
    let edited=json!({"source":{"encoding":"Utf8"}});
    let mut result=edited.clone();
    preserve_copy(&row,&mut result).unwrap();
    assert_eq!(result,edited);
}
