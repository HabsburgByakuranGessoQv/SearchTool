
use super::*;
use preview_text_layout::DocumentLayout;

fn selected(text:&str, a:i32, b:i32)->Option<&str>{
    let range=a.min(b) as usize..a.max(b) as usize;
    if range.is_empty() || range.len()>4096*3 {return None;}
    text.get(range).filter(|s| !s.contains('\0') && s.encode_utf16().count()<=4096)
}

fn line(text:&str, cursor:i32)->&str{
    let bytes=text.as_bytes();
    let mut at=(cursor.max(0) as usize).min(bytes.len());
    if at>0 && bytes.get(at)==Some(&b'\n') && bytes[at-1]==b'\r' {at-=1;}
    let mut start=at;
    while start>0 && !matches!(bytes[start-1],b'\r'|b'\n'){start-=1;}
    while at<bytes.len() && !matches!(bytes[at],b'\r'|b'\n'){at+=1;}
    &text[start..at]
}

fn replacement(original:&Value, word:&str)->Result<Value>{
    let count=original["selectedRules"].as_array().ok_or("冻结规则列表无效")?.len();
    require(count<64,"原查找条件已达上限，请先减少规则集。")?;
    let mut request=original.clone();
    request["content"]=json!({"type":"Words","words":[word]});
    if count==1 {request["ruleRelation"]=json!("All");}
    request["requireContentAndAnyRule"]=json!(count>1 && request["ruleRelation"]=="Any");
    Ok(request)
}

pub(super) struct Selection {
    input:SearchInput, revision:String, item:String, word:String,
}

impl Selection {
    fn current(&self,ui:&SearchWindow)->bool{
        ui.get_preview_find_source() && ui.get_page_revision()==self.revision.as_str()
            && ui.get_selected()==self.item.as_str() && ui.get_section()==0
            && selected(&ui.get_preview_text(),ui.get_preview_text_anchor(),ui.get_preview_text_cursor())==Some(self.word.as_str())
            && SearchInput::from_ui(ui)==self.input
    }

    pub(super) fn prepare(self:Box<Self>,state:&mut State,root:&Path,policy:&Policy,weak:&slint::Weak<SearchWindow>)->Result<()>{
        if !state.accepts_page(&self.revision) {return Ok(());}
        let original=state.frozen_request.as_ref().ok_or("缺少原查找条件。")?;
        let replacing=!original["content"].is_null();
        let review=history_tasks::Review::frozen(state.job.as_deref().ok_or("缺少原任务。")?,
            state.job_started.as_deref().ok_or("缺少任务开始身份。")?,replacement(original,&self.word)?);
        let prepared=prepare_historical_task_form(&review,root,policy)?;
        let dirty=state.task_form_baseline.is_none() || task_form_changed(state,&self.input);
        let (send,answer)=mpsc::sync_channel(1);
        post(weak,move|ui|{
            let accepted=self.current(&ui) && (!dirty || {
                let extra=if replacing {"原正文条件会被替换。"}else{""};
                desktop_shell::confirm_with_default_no(ui.window(),"新建查找",
                    &format!("当前输入的查找条件已修改。继续后将使用此记录的原范围、规则集和所选文字。{extra}是否继续？"))
                    .unwrap_or(false) && self.current(&ui)
            });
            let _=send.send(accepted);
        });
        if !answer.recv().unwrap_or(false){return Ok(());}
        let input=install_saved_task_form(state,prepared);
        render_current_form(state,root,policy,weak,input,if replacing {"已用所选文字替换原正文条件，请检查条件后开始查找。"}
            else {"已填入所选文字，请检查条件后开始查找。"});
        post(weak,|ui|{
            let window=ui.as_weak();
            slint::Timer::single_shot(std::time::Duration::ZERO,move||{
                if let Some(ui)=window.upgrade(){ui.invoke_focus_temporary_words();}
            });
        });
        Ok(())
    }
}

pub(super) fn wire(ui:&SearchWindow,tx:&mpsc::SyncSender<Command>,data:&Path){
    ui.on_valid_preview_selection(|text,a,b|selected(&text,a,b).is_some());
    ui.on_has_preview_line(|text,c|!line(&text,c).is_empty());
    let window=ui.as_weak();
    let sender=tx.clone();
    ui.on_search_preview_selection(move|a,b|{
        let Some(ui)=window.upgrade() else{return};
        let text=ui.get_preview_text();
        let Some(word)=selected(&text,a,b) else{return};
        submit(&ui,&sender,Command::SelectionSearch(Box::new(Selection{
            input:SearchInput::from_ui(&ui),revision:ui.get_page_revision().into(),
            item:ui.get_selected().into(),word:word.into(),
        })));
    });
    let window=ui.as_weak();
    ui.on_copy_preview_line(move|cursor|{
        let Some(ui)=window.upgrade() else{return};
        if !ui.get_preview_find_source(){return;}
        let text=ui.get_preview_text();
        let row=line(&text,cursor);
        if row.is_empty(){return;}
        let message=if row.encode_utf16().take(4194305).count()>4194304 {"当前显示行过长，请选择部分文字复制。"}
            else if desktop_shell::copy_text(ui.window(),row).is_ok() {"已复制当前显示行。"}
            else {"无法写入剪贴板，请稍后重试。"};
        ui.set_status(message.into());
    });
    let window=ui.as_weak();
    let data=data.to_owned();
    ui.on_toggle_preview_wrap(move||{
        let Some(ui)=window.upgrade() else{return};
        if ui.get_exit_pending(){return;}
        let wrap=!ui.get_preview_wrap();
        let top=DocumentLayout::read_named(ui.window(),"main-preview-document")
            .map(|layout|layout.offset(0.,-ui.get_preview_text_view_y()));
        ui.set_preview_wrap(wrap);
        if let Some(byte)=top{
            let window=ui.as_weak();
            let text=ui.get_preview_text();
            let item=ui.get_selected();
            slint::Timer::single_shot(std::time::Duration::from_millis(16),move||{
                let Some(ui)=window.upgrade() else{return};
                if ui.get_preview_text()!=text || ui.get_selected()!=item || ui.get_preview_wrap()!=wrap{return;}
                if let Some(layout)=DocumentLayout::read_named(ui.window(),"main-preview-document"){
                    ui.invoke_restore_returned_text_position(layout.row_top(byte),0.);
                }
            });
        }
        if desktop_preferences::update(&data,|fields|{
            fields.insert("wrapPreviewText".into(),json!(wrap)); Ok(true)
        }).is_err(){ui.set_status("本次已更改自动换行，设置未能保存。".into());}
    });
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn line_boundaries(){
        let text="甲🙂\r\n乙\n\r末";
        for i in [0,3,7,8]{assert_eq!(line(text,i),"甲🙂");}
        assert_eq!(line(text,9),"乙");
        assert_eq!(line(text,13),"");
        assert_eq!(line(text,i32::MAX),"末");
        assert_eq!(line("abc\n",4),"");
    }
    #[test]
    fn literal_limits(){
        let text="🙂".repeat(2048);
        assert!(selected(&text,8192,0).is_some());
        assert!(selected(&text,1,4).is_none());
        assert!(selected(&(text+"甲"),0,8195).is_none());
        assert!(selected("a\0b",0,3).is_none());
        assert_eq!(selected(" \n",0,2),Some(" \n"));
    }
    #[test]
    fn relation_and_capacity(){
        for n in [0,1,2,63,64]{
            let original=json!({"selectedRules":vec![json!({});n],"ruleRelation":"Any","content":{"type":"Near"}});
            let changed=replacement(&original,"甲\n乙");
            if n==64 {assert!(changed.is_err()); continue;}
            let changed=changed.unwrap();
            assert_eq!(original["content"]["type"],"Near");
            assert_eq!(changed["content"]["words"],json!(["甲\n乙"]));
            assert_eq!(changed["ruleRelation"]=="All",n==1);
            assert_eq!(changed["requireContentAndAnyRule"],n>1);
        }
    }
}
#[test]
fn selected_literal_round_trip(){
    let original=json!({"roots":[r"Z:\missing\input"],"excludedRoots":[],"includeSubfolders":true,
        "selectedRules":[],"content":{"type":"Near"},"contentMatchCase":true});
    for word in [" 甲\n乙🙂 "," \r\n","a,b"]{
        let review=history_tasks::Review::frozen("job","started",replacement(&original,word).unwrap());
        let prepared=prepare_historical_task_form(&review,Path::new(r"Z:\missing"),&Policy::Qa).unwrap();
        let scope=Confirmed{roots:vec![PathBuf::from(r"Z:\missing\input")],recursive:true,excluded:vec![]};
        let result=prepared.input.request(&scope,vec![]).unwrap();
        assert_eq!(result["content"]["words"],json!([word]));
        assert_eq!(result["contentMatchCase"],true);
        assert_eq!(result["roots"],original["roots"]);
    }
}