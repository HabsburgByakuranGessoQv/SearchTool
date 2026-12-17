//! 导入副本只在内存里修改。没有当前原文和解析器确认的诊断，绝不猜测有错的行。
use super::*;
use crate::{ImportChoice, ImportLine};
use slint::SharedString;
use std::collections::{BTreeMap, VecDeque};
#[path="import_line.rs"] mod line_editor;

type Window = RuleTextImportWindow;
type SS = SharedString;

pub(super) fn verify_sources(rows:&[ImportRow], root:&Path, policy:&Policy)->Result<()> {
    for row in rows.iter().filter(|r|!r.path.is_empty()) {
        require(rule_source::sha256(&read_source(row,root,policy)?)?.eq_ignore_ascii_case(&row.digest),
            &format!("“{}”已变化。已保留当前修改，请核对后重新读取。",row.filename))?;
    }
    Ok(())
}

// CRLF 是一个换行。保留空行、最后一行及原始换行方式。
fn ranges(text:&str)->impl Iterator<Item=std::ops::Range<usize>> + '_ {
    let mut start=0;
    std::iter::from_fn(move||{
        let rest=text.get(start..)?;
        let end=start+rest.find(['\r','\n']).unwrap_or(rest.len());
        let range=start..end;
        start=end+if text[end..].starts_with("\r\n"){2}else{1};
        Some(range)
    })
}

fn pasted_digest(text:&str)->Result<String>{
    let mut bytes=vec![239,187,191];
    bytes.extend(text.replace("\r\n","\n").replace('\r',"\n").replace('\n',"\r\n").as_bytes());
    rule_source::sha256(&bytes)
}

fn recommendation(issue:&Value, kind:&str,original:&str)->(SS,SS) {
    let Some(item)=issue["suggestions"].as_array().and_then(|list| list.iter().find(|s|s["kind"]==kind)) else{return Default::default()};
    let text=item["text"].as_str().unwrap_or_default();
    let meaning=item["meaning"].as_str().unwrap_or_default();
    if text.is_empty() || text==original || text.contains(['\r','\n','\0']) || meaning.is_empty() || item["safe"]!=false {
        return Default::default();
    }
    (text.into(),meaning.into())
}

pub(super) fn diagnostics(row:&mut ImportRow,reply:&Value,details:&mut Vec<ImportDetail>)->Result<()> {
    let issues=reply["issues"].as_array().ok_or("检查未完成，请重试。")?;
    let kind=if row.kind==0{"Name"}else{"Content"};
    require(reply["kind"]==kind && !issues.is_empty() && reply["source"].is_null()
        && reply["nameCondition"].is_null() && reply["bodyCondition"].is_null(),"检查结果与用途不符，请重试。")?;
    let digest=if row.path.is_empty() || row.copy {pasted_digest(&row.text)?} else {row.digest.to_string()};
    require(!digest.is_empty() && field(reply,"diagnosticSha256")?.eq_ignore_ascii_case(&digest),
        "文件内容与检查结果不同。已保留原文，请重新读取。")?;
    let mut iter=ranges(&row.text).enumerate();
    let mut pending=Vec::new();
    for issue in issues {
        let line=issue["line"].as_u64().and_then(|n|i32::try_from(n).ok()).ok_or("无法确认提示位置。")?;
        let reason=field(issue,"reason")?;
        if line==0 {return Err(reason.to_string().into());}
        let (_,range)=iter.find(|(i,_)| *i+1==line as usize).ok_or("无法确认提示位置，请重新检查。")?;
        let raw=&row.text[range.clone()];
        require(!raw.is_empty() && !reason.trim().is_empty(),"提示与原文不一致，请重新检查。")?;
        let code=issue["code"].as_str().unwrap_or("");
        let hint=match code {
            "Quotes"=>"请确认引号的用法",
            "MissingClose"=>"请核对右括号",
            "NeedGap"=>"请指定原词距",
            "NeedProfile"=>"请选择原相似方式",
            _=>"查看说明"
        };
        let mut d=ImportDetail{file:row.id,line,code:code.into(),caption:reason.into(),hint:hint.into(),
            before:raw.into(),start:range.start as i32,end:range.end as i32,..Default::default()};
        if let (Some(column),Some(length))=(issue["column"].as_i64(),issue["spanLength"].as_i64()) {
            if let (Ok(c),Ok(n))=(column.try_into(),length.try_into()){
                if let Some(r)=crate::rule_wordlist_editor::issue_navigation::selection(raw,c,n){
                    // 不把半个代理对或未知范围画成真实错误位置。
                    d.precise=raw[..r.start].encode_utf16().count()+1==c as usize
                        && raw[r.clone()].encode_utf16().count()==n as usize;
                    if d.precise {d.start+=r.start as i32;d.end=(range.start+r.end) as i32;}
                }
            }
        }
        match code {
            "Quotes" if !row.quotes && !row.regex => {
                (d.phrase,d.phrase_info)=recommendation(issue,"Phrase",raw);
                (d.literal,d.literal_info)=recommendation(issue,"Literal",raw);
            }
            "MissingClose" => (d.close,d.close_info)=recommendation(issue,"Close",raw),
            _=>()
        }
        pending.push(d);
    }
    row.total=pending.len() as i32;
    row.status=format!("有 {} 行待确认",row.total).into();
    details.extend(pending);
    Ok(())
}

fn current(w:&Window)->Option<ImportRow>{w.get_rows().row_data(w.get_active() as usize)}
fn details(w:&Window)->Vec<ImportDetail>{
    if w.get_checked_version()!=w.get_version(){return Vec::new();}
    w.get_lines().iter().collect()
}

fn refresh(w:&Window) {
    let row=current(w).unwrap_or_default();
    let hints=details(w).into_iter().filter(|d|d.file==row.id).map(|d|(d.line,d)).collect::<BTreeMap<_,_>>();
    let mut view=Vec::new();
    let mut issues=Vec::new();
    if row.id>0 {
        for (i,range) in ranges(&row.text).enumerate() {
            let number=(i+1) as i32;
            let mut item=ImportLine{number,offset:range.start as i32,start:range.start as i32,end:range.end as i32,
                content:row.text[range].into(),..Default::default()};
            if let Some(d)=hints.get(&number) {
                item.hint=d.hint.clone();item.start=d.start;item.end=d.end;
                item.reason=line_editor::reason(d).into();
                item.settings=matches!(d.code.as_str(),"NeedGap"|"NeedProfile");
                if d.precise && d.before==item.content {
                    let a=(d.start-item.offset) as usize;
                    let b=(d.end-item.offset) as usize;
                    if let (Some(before),Some(mark))=(item.content.get(..a),item.content.get(a..b)){
                        item.prefix=before.into();item.mark=mark.into();item.precise=true;
                    }
                }
                issues.push(item.clone());
            } else {
                let meaning=super::preview::line_summary(w,row.id,number);
                item.summary=if meaning.is_empty() || meaning.contains('「') {meaning}
                    else{format!("{meaning}   ·   {}",item.content).into()};
            }
            view.push(item);
        }
    }
    w.set_view(ModelRc::new(VecModel::from(view)));
    w.set_issues(ModelRc::new(VecModel::from(issues)));
    let multiple=w.get_rows().row_count()>1;
    w.set_sources(ModelRc::new(VecModel::from(w.get_rows().iter().enumerate().map(|(i,r)|{
        let label=if r.filename.is_empty(){r.label.clone()}else{r.filename.clone()};
        let mut text=if multiple{format!("{}. {label}",i+1)}else{label.to_string()};
        if r.copy || r.renamed || r.options_changed {text.push_str(" · 已改");}
        if r.total>0 && w.get_version()==w.get_checked_version(){text.push_str(&format!(" · {} 行待确认",r.total));}
        text.into()
    }).collect::<Vec<SS>>())));
}

fn replace_lines(text:&str, changes:&BTreeMap<i32,(SS,SS)>)->Result<String>{
    let mut out=String::new();
    let mut offset=0;
    let mut count=0;
    for (i,range) in ranges(text).enumerate(){
        if let Some((expected,replacement))=changes.get(&(i as i32+1)){
            require(&text[range.clone()]==expected.as_str(),"原文已变化，请重新检查。")?;
            out.push_str(&text[offset..range.start]);
            out.push_str(replacement);
            offset=range.end;
            count+=1;
        }
    }
    require(count==changes.len(),"待修改的行已变化。")?;
    out.push_str(&text[offset..]);
    Ok(out)
}

#[derive(Default)]
pub(super) struct History {
    undo:VecDeque<Vec<Edit>>,redo:Vec<Vec<Edit>>
}
struct Edit {
    id:i32, change:crate::rule_wordlist_editor::TextChange, before:i32, after:i32,
}
type Stack=Rc<RefCell<History>>;

fn record(w:&Window, stack:&Stack, changes:Vec<(usize,String,i32)>)->Result<()>{
    require(!w.get_writing() && !w.get_closing() && !w.get_blocked(),"请先完成当前操作。")?;
    let rows=w.get_rows();
    let mut edits=Vec::new();
    let mut staged=Vec::new();
    for (index,text,line) in changes {
        let mut row=rows.row_data(index).ok_or("词表已移除。")?;
        if text==row.text.as_str(){continue;}
        require(text.len()<=4*1024*1024,"内容太长，已保留修改前的文字。请分批处理。")?;
        require(!text.contains('\0'),"文字中含有无法保存的字符。")?;
        require(row.path.is_empty() || !row.digest.is_empty(),"请先读取文件。")?;
        let before=if index==w.get_active() as usize{w.get_selected()}else{row.selected};
        edits.push(Edit{id:row.id,change:crate::rule_wordlist_editor::TextChange::between(&row.text,&text,None,0),before,after:line});
        row.text=text.into();row.selected=line;
        row.copy=!row.path.is_empty() && row.text!=row.original;
        staged.push((index,row));
    }
    if edits.is_empty(){return Ok(());}
    {
        let mut h=stack.borrow_mut();
        h.redo.clear();
        h.undo.push_back(edits);
        while h.undo.len()>1 && (h.undo.len()>64 || h.undo.iter().flatten().map(|e|e.change.stored_bytes()).sum::<usize>()>8*1024*1024){
            h.undo.pop_front();
        }
    }
    for (i,row) in staged{rows.set_row_data(i,row);}
    w.invoke_modified();
    Ok(())
}
fn replay(w:&Window, stack:&Stack,redo:bool)->Result<()>{
    if w.get_writing() || w.get_closing() || w.get_blocked(){return Ok(());}
    let rows=w.get_rows();
    let mut h=stack.borrow_mut();
    let Some(batch)=(if redo{h.redo.last()}else{h.undo.back()}) else{return Ok(())};
    let mut staged=Vec::new();
    for e in batch {
        let i=rows.iter().position(|r|r.id==e.id).ok_or("来源已经变化。")?;
        let mut row=rows.row_data(i).ok_or("来源已经移除。")?;
        let mut value=row.text.to_string();
        e.change.replay(&mut value,redo).ok_or("内容已经变化，无法撤销。")?;
        row.text=value.into();
        row.copy=!row.path.is_empty() && row.text!=row.original;
        row.selected=if redo{e.after}else{e.before};
        staged.push((i,row));
    }
    if redo{let b=h.redo.pop().unwrap();h.undo.push_back(b);}
    else{let b=h.undo.pop_back().unwrap();h.redo.push(b);}
    drop(h);
    let (idx,first)=staged.first().ok_or("没有可撤销的修改。")?;
    let (idx,n)=(*idx,first.selected.max(1));
    for (i,row) in staged{rows.set_row_data(i,row);}
    w.set_active(idx as i32);w.set_selected(n);
    w.invoke_modified();
    w.invoke_locate(n);
    Ok(())
}


fn search(w:&Window,stack:&Stack,query:&str,replacement:&str,action:i32,a:i32,b:i32)->Result<()> {
    require(!query.is_empty(),"请输入要查找的文字。")?;
    let r=current(w).ok_or("请先选择一份词表。")?;
    let text=r.text.as_str();
    let start=(a.min(b).max(0) as usize).min(text.len());
    let end=(a.max(b).max(0) as usize).min(text.len());
    let before=text.get(..start).ok_or("请重新选择文字。")?;
    let after=text.get(end..).ok_or("请重新选择文字。")?;
    let bounds=if action==3 {
        let count=text.matches(query).count();
        require(count>0,"没有找到这段文字。")?;
        let size=(text.len()-count*query.len()).saturating_add(count.saturating_mul(replacement.len()));
        require(size<=4*1024*1024,"替换后的文字太长，请缩小范围。")?;
        let value=text.replace(query,replacement);
        record(w,stack,vec![(w.get_active() as usize,value,1)])?;
        w.set_message(format!("已替换 {count} 处，可按 Ctrl+Z 撤销。").into());
        return Ok(());
    }else if action==2 && text.get(start..end)==Some(query) {
        let line=ranges(text).take_while(|v|v.start<=start).count() as i32;
        record(w,stack,vec![(w.get_active() as usize,format!("{before}{replacement}{after}"),line)])?;
        start..start+replacement.len()
    }else{
        let i=if action==0 {before.rfind(query).or_else(||text.rfind(query))}
            else{after.find(query).map(|n|end+n).or_else(||text.find(query))}.ok_or("没有找到这段文字。")?;
        i..i+query.len()
    };
    let line=ranges(text).take_while(|v|v.start<=bounds.start).count() as i32;
    w.invoke_select_range(line,bounds.start as i32,bounds.end as i32);
    Ok(())
}

fn proposal(d:&ImportDetail,k:i32)->(&SS,&SS){
    match k {1=>(&d.literal,&d.literal_info),2=>(&d.close,&d.close_info),_=>(&d.phrase,&d.phrase_info)}
}

fn review(w:&Window,line:i32,all:bool) {
    let Some(r)=current(w) else{return;};
    let mut choices=Vec::new();
    let mut counts=[0;3];
    let mut hint=String::new();
    for d in details(w){
        if !all && d.file!=r.id || line>0 && d.line!=line{continue;}
        if line>0 {hint=d.caption.to_string();}
        let Some((i,src))=w.get_rows().iter().enumerate().find(|(_,row)|row.id==d.file) else{continue};
        for k in 0..3 {
            let (text,info)=proposal(&d,k);
            if text.is_empty(){continue;}
            counts[k as usize]+=1;
            let source=if all{format!("{}. {} · ",i+1,src.label)}else{String::new()};
            choices.push(ImportChoice{file:d.file,line:d.line,kind:k,checked:false,
                title:format!("{source}第 {} 行   {}",d.line,info).into(),
                before:d.before.clone(),after:text.clone()});
        }
    }
    w.set_phrase_count(counts[0]);w.set_literal_count(counts[1]);w.set_close_count(counts[2]);
    if choices.is_empty() && hint.is_empty(){hint="这些条件需要逐项核对，请选择对应行查看说明。".into();}
    w.set_explanation(hint.into());
    w.set_choices(ModelRc::new(VecModel::from(choices)));
    w.set_review_version(w.get_version());
    w.set_reviewing(true);
}

fn apply(w:&Window,stack:&Stack)->Result<()> {
    require(w.get_version()==w.get_review_version() && w.get_checked_version()==w.get_version(),"内容已更新，请重新检查。")?;
    let mut changes=BTreeMap::new();
    let details=details(w).into_iter().map(|d|((d.file,d.line),d)).collect::<BTreeMap<_,_>>();
    let mut count=0;
    for c in w.get_choices().iter().filter(|c|c.checked){
        require(details.get(&(c.file,c.line)).is_some_and(|d|d.before==c.before &&
            !c.after.is_empty() && proposal(d,c.kind).0==&c.after),"当前建议已失效，请重新检查。")?;
        let rows=changes.entry(c.file).or_insert_with(BTreeMap::new);
        require(rows.insert(c.line,(c.before,c.after)).is_none(),"同一行只能选择一种修改方式。")?;
        count+=1;
    }
    require(count>0,"请先选择要应用的建议。")?;
    let mut batch=Vec::new();
    for (file,edits) in changes {
        let (index,row)=w.get_rows().iter().enumerate().find(|(_,r)|r.id==file).ok_or("词表已变化。")?;
        let text=replace_lines(&row.text,&edits)?;
        require(text.encode_utf16().count()<=128*1024,"修改后的内容超过可保存长度，已保留原文。")?;
        batch.push((index,text,*edits.keys().next().unwrap()));
    }
    record(w,stack,batch)?;
    w.set_message(format!("已修改 {count} 行，正在复检。可按 Ctrl+Z 撤销。").into());
    Ok(())
}

pub(super) fn wire(w:&Window)->Stack {
    let stack=Stack::default();
    line_editor::wire(w,stack.clone());
    let window=w.as_weak();
    w.on_choose(move|value,checked|{
        let Some(w)=window.upgrade() else{return};
        let model=w.get_choices();
        let single=if value>=3 {model.row_data((value-3) as usize)}else{None};
        let kind=single.as_ref().map_or(value,|c|c.kind);
        for (i,mut item) in model.iter().enumerate(){
            if single.as_ref().is_some_and(|c|c.file!=item.file || c.line!=item.line){continue;}
            let selected=if kind<0 || kind==item.kind {checked}
                else if checked && kind<2 && item.kind<2 {false}else{continue};
            if selected!=item.checked{item.checked=selected;model.set_row_data(i,item);}
        }
    });
    let window=w.as_weak();
    w.on_refresh(move||if let Some(w)=window.upgrade(){refresh(&w)});
    let window=w.as_weak();
    w.on_line_index(move|offset,filtered|{
        let Some(w)=window.upgrade() else{return 0};
        let list=if filtered{w.get_issues()}else{w.get_view()};
        let (mut lo,mut hi)=(0,list.row_count());
        while lo<hi{
            let mid=(lo+hi)/2;
            let Some(row)=list.row_data(mid) else{break};
            if if filtered{row.number<offset}else{row.offset<=offset}{lo=mid+1;}else{hi=mid;}
        }
        if filtered {lo as i32}else{lo.saturating_sub(1) as i32}
    });
    let (window,h)=(w.as_weak(),stack.clone());
    w.on_change(move|line,text|{
        let Some(w)=window.upgrade() else{return};
        let Some(r)=current(&w) else{return};
        let result=(||->Result<()>{
            let new=if line==0{text.to_string()}else{
                line_editor::validate(&text)?;
                let span=ranges(&r.text).nth(line as usize-1).ok_or("请重新选择要修改的行。")?;
                let mut value=r.text.to_string();
                value.replace_range(span,&text);
                value
            };
            record(&w,&h,vec![(w.get_active() as usize,new,if line>0{line}else{w.get_selected().max(1)})])
        })();
        if let Err(err)=result {w.set_ready(false);w.set_message(err.to_string().into());}
    });
    let (window,h)=(w.as_weak(),stack.clone());
    w.on_history(move|redo|if let Some(w)=window.upgrade(){
        if let Err(err)=replay(&w,&h,redo){w.set_message(err.to_string().into());}
    });
    let h=stack.clone();
    w.on_forget(move||*h.borrow_mut()=History::default());
    let (window,h)=(w.as_weak(),stack.clone());
    w.on_search(move|query,replacement,action,a,b|if let Some(w)=window.upgrade(){
        if let Err(err)=search(&w,&h,&query,&replacement,action,a,b){w.set_message(err.to_string().into());}
    });
    let window=w.as_weak();
    w.on_review(move|line,all|if let Some(w)=window.upgrade(){review(&w,line,all)});
    let (window,h)=(w.as_weak(),stack.clone());
    w.on_apply_choices(move||if let Some(w)=window.upgrade(){
        if let Err(err)=apply(&w,&h){w.set_message(err.to_string().into());}
    });
    stack
}


#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn suggestions_require_the_checked_document_and_exact_rejected_line() {
        let text="\"NEAR\"\r\n\r𠀀 NEAR 合同\n“项目”";
        let mut row=ImportRow{id:4,kind:1,text:text.into(),..Default::default()};
        let mut result=json!({"kind":"Content","diagnosticSha256":pasted_digest(text).unwrap(),
            "issues":[{"line":3,"reason":"需要原来的距离","code":"NeedGap","column":4,"spanLength":4},
                {"line":4,"reason":"核对引号","code":"Quotes","suggestions":[
                {"text":"\"项目\"","kind":"Phrase","meaning":"只搜文字","safe":false}]}]});
        let mut details=Vec::new();
        diagnostics(&mut row,&result,&mut details).unwrap();
        assert_eq!(details.len(),2);
        assert_eq!(&text[details[0].start as usize..details[0].end as usize],"NEAR");
        assert!(details[0].precise && !details[1].precise);
        assert_eq!(details[1].phrase.as_str(),"\"项目\"");
        assert_eq!(details[1].line,4);
        for change in [json!(0),json!(5),json!(3)] {
            result["issues"][1]["line"]=change;
            let mut stale=Vec::new();
            assert!(diagnostics(&mut row,&result,&mut stale).is_err() && stale.is_empty());
        }
        result["issues"][1]["line"]=json!(4);
        row.text="新版本".into();
        assert!(diagnostics(&mut row,&result,&mut Vec::new()).is_err());
    }

    #[test]
    fn no_warning_from_valid_literals_or_untrusted_hints() {
        let mut row=ImportRow{id:7,text:"\"“引号”\"".into(),..Default::default()};
        let mut result=json!({"kind":"Name","diagnosticSha256":pasted_digest(&row.text).unwrap(),"issues":[]});
        let mut hints=Vec::new();
        assert!(diagnostics(&mut row,&result,&mut hints).is_err() && hints.is_empty());
        result["issues"]=json!([{"line":1,"reason":"弯引号或样式引号","suggestions":[
            {"kind":"Phrase","text":"替换","meaning":"可能改变含义","safe":false}]}]);
        diagnostics(&mut row,&result,&mut hints).unwrap();
        assert!(hints[0].phrase.is_empty() && hints[0].literal.is_empty());
    }

    #[test]
    fn apply_group_preserves_unselected_text_and_can_replay_across_views() {
        let original="甲\r\n\r甲\n𠀀\r乙";
        let mut changes=BTreeMap::from([(1,("甲".into(),"新".into())),(5,("乙".into(),"末".into()))]);
        let mut result=replace_lines(original,&changes).unwrap();
        assert_eq!(result,"新\r\n\r甲\n𠀀\r末");
        let delta=crate::rule_wordlist_editor::TextChange::between(original,&result,None,0);
        delta.replay(&mut result,false).unwrap();
        assert_eq!(result,original);
        delta.replay(&mut result,true).unwrap();
        assert_eq!(result,"新\r\n\r甲\n𠀀\r末");
        changes.insert(4,("错误".into(),"坏".into()));
        assert!(replace_lines(original,&changes).is_err());
    }

    #[test]
    fn import_window_confirms_choices_as_a_single_reversible_batch() {
        use slint::platform::{Platform, WindowAdapter, software_renderer::{MinimalSoftwareWindow, RepaintBufferType}};
        struct Headless;
        impl Platform for Headless {
            fn create_window_adapter(&self)->std::result::Result<Rc<dyn WindowAdapter>,slint::PlatformError>{
                Ok(MinimalSoftwareWindow::new(RepaintBufferType::NewBuffer))
            }
        }
        slint::platform::set_platform(Box::new(Headless)).unwrap();
        let w=Window::new().unwrap();
        let _history=wire(&w);
        w.invoke_reset();
        let original="\"NEAR\"\r\n\r\n“合同”\n𠀀";
        for _ in 0..2 {append(&w,Vec::new(),Some(original.into()),false).unwrap();}
        assert_eq!(w.get_view().row_count(),4);
        let reply=json!({"kind":"Content","diagnosticSha256":pasted_digest(original).unwrap(),
            "issues":[{"line":3,"reason":"请核对引号","code":"Quotes","column":1,"spanLength":1,"suggestions":[
                {"text":"\"合同\"","kind":"Phrase","meaning":"只查文字","safe":false},
                {"text":"\"“合同”\"","kind":"Literal","meaning":"带引号查","safe":false}]}]});
        let mut hints=Vec::new();
        for mut row in w.get_rows().iter(){diagnostics(&mut row,&reply,&mut hints).unwrap();}
        w.set_lines(ModelRc::new(VecModel::from(hints)));
        w.set_checked_version(w.get_version());
        w.invoke_refresh();
        assert_eq!(w.get_issues().row_count(),1);
        let issue=w.get_issues().row_data(0).unwrap();
        assert!(issue.precise && issue.mark=="“" && issue.prefix.is_empty());
        w.invoke_review(0,true);
        assert_ne!(w.get_choices().row_data(0).unwrap().title,w.get_choices().row_data(2).unwrap().title);
        assert_eq!(w.get_choices().row_count(),4);
        assert!(w.get_choices().iter().all(|c|!c.checked));
        w.invoke_choose(1,true);
        w.invoke_choose(0,true);
        assert_eq!(w.get_choices().iter().filter(|c|c.checked && c.kind==0).count(),2);
        assert!(w.get_choices().iter().all(|c|!c.checked || c.kind==0));
        w.set_review_version(w.get_version()-1);
        w.invoke_apply_choices();
        assert!(w.get_rows().iter().all(|r|r.text==original));
        w.set_review_version(w.get_version());
        w.invoke_apply_choices();
        assert!(w.get_rows().iter().all(|r|r.text=="\"NEAR\"\r\n\r\n\"合同\"\n𠀀"));
        assert_eq!(w.get_issues().row_count(),0);
        assert!(!w.get_ready());
        w.set_full(true);
        w.invoke_history(false);
        assert!(w.get_rows().iter().all(|r|r.text==original));
        w.set_full(false);
        w.invoke_history(true);
        w.invoke_change(4,"收据".into());
        w.invoke_search("收据".into(),"票据".into(),3,0,0);
        assert_eq!(w.get_view().row_data(3).unwrap().content,"票据");
        w.invoke_history(false);
        assert_eq!(w.get_view().row_data(3).unwrap().content,"收据");
    }
}
