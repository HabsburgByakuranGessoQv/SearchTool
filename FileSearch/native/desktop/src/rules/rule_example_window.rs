use super::{Command,Peer,Result,RuleSuiteWindow,SearchWindow,SuiteRow,desktop_shell,folder_picker,
    require,submit,rule_example_manifest::{Entry,MAX_ENTRIES},rule_example_suite::{Catalog,Suite,Target,Access},
    search_scope::Policy};
use slint::{ComponentHandle,Model,ModelRc,VecModel};
use std::{path::{Path,PathBuf},sync::{Arc,Mutex,atomic::{AtomicBool,Ordering},mpsc::SyncSender}};

#[derive(Default)]
struct Data {
    catalog:Option<Catalog>,
    entries:Vec<Entry>,
    source:Option<PathBuf>,
    suite:Suite,
    prepared:Option<Vec<u8>>,
    dirty:bool,
    selected:i32,
}

fn row(t:&Target)->SuiteRow{
    let state=match t.state {
        "NotRun"=>"未执行","Running"=>"核对中","Passed"=>"符合预期","Failed"=>"不符合预期",
        "Unknown"=>"未确认","Cancelled"=>"已停止/未确认",_=>"错误/未确认"
    };
    let mut details=format!("规则：{}\n样本文件：{}\n条件：{}\n本次状态：{}\n",
        t.label,t.entry.examples_file,t.examples["expression"].as_str().unwrap_or_default(),state);
    if t.outcomes.is_none(){details.push_str("样例：\n");}
    for (i,item) in t.samples().iter().enumerate(){
        if i>0{details.push('\n');}
        let expected=if item["expectedMatch"]==true{"匹配"}else{"不匹配"};
        let name=item["name"].as_str().unwrap_or_default();
        details.push_str(&format!("{name}：预期{expected}"));
        if let Some(results)=&t.outcomes {
            let r=&results[i];
            let actual=match r["actual"].as_str(){Some("Matched")=>"匹配",Some("NotMatched")=>"不匹配",_=>"未确认"};
            let reason=match r["meetsExpectation"].as_bool(){
                Some(true)=>"符合",Some(false)=>"不符",None=>r["reason"].as_str().unwrap_or("未确认")
            };
            details.push_str(&format!("，实际{actual}，{reason}"));
        }
    }
    SuiteRow{source_index:0,label:t.label.as_str().into(),path:t.entry.examples_file.as_str().into(),count:t.samples().len() as i32,
        kind:if t.examples["kind"]=="Name"{"名称"}else{"正文"}.into(),state:state.into(),details:details.into()}
}

// Only the view is sorted. Jobs and saved manifests always use the source ordinal.
fn selected_source(w:&RuleSuiteWindow)->i32 {
    w.get_rows().row_data(w.get_selected() as usize).map_or(-1,|row|row.source_index)
}
fn sort_view(rows:&mut [SuiteRow],order:i32,selected:i32)->i32 {
    let column=order.unsigned_abs();
    let mut keys=vec![Vec::new();rows.len()];
    if matches!(column,2|3|5|6) {
        for row in rows.iter(){
            let text=match column {2=>&row.label,3=>&row.kind,5=>&row.state,_=>&row.path};
            keys[row.source_index as usize]=text.encode_utf16().collect();
        }
    }
    rows.sort_by(|a,b|{
        let cmp=match column {
            4=>a.count.cmp(&b.count),
            2|3|5|6=>super::rule_wordlist_editor::compare_wordlist_text(
                &keys[a.source_index as usize],&keys[b.source_index as usize]),
            _=>a.source_index.cmp(&b.source_index),
        };
        (if order<0 {cmp.reverse()} else {cmp}).then(a.source_index.cmp(&b.source_index))
    });
    rows.iter().position(|r|r.source_index==selected).map_or(-1,|n|n as i32)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn sorted_view_keeps_original_identity_with_duplicate_labels() {
        let mut rows:Vec<_> = [(0,"B",10),(1,"A",2),(2,"A",10)].into_iter()
            .map(|(source_index,label,count)|SuiteRow{source_index,label:label.into(),count,..Default::default()}).collect();
        for (order,expected,selected) in [(2,[1,2,0],1),(-2,[0,1,2],2),(4,[1,0,2],2),(-4,[0,2,1],1),(-1,[2,1,0],0),(0,[0,1,2],2)] {
            assert_eq!(sort_view(&mut rows,order,2),selected);
            assert_eq!(rows.iter().map(|r|r.source_index).collect::<Vec<_>>(),expected);
        }
        assert_eq!(sort_view(&mut rows,3,-1),-1);
        assert_eq!(sort_view(&mut [],6,0),-1);
    }
}

fn present(w:&RuleSuiteWindow,mut rows:Vec<SuiteRow>,selected:i32){
    let index=sort_view(&mut rows,w.get_sort_order(),selected);
    w.set_rows(ModelRc::new(VecModel::from(rows)));
    w.set_selected(index);
}

impl Data {
    fn render(&self,w:&RuleSuiteWindow){
        let Some(catalog)=&self.catalog else{return};
        let mut rows:Vec<SuiteRow>=if w.get_editing() {
            self.entries.iter().map(|e|SuiteRow{
                label:catalog.labels.get(&e.rule_id).map(String::as_str).unwrap_or("规则已不存在").into(),
                path:e.examples_file.as_str().into(),..Default::default()
            }).collect()
        } else {self.suite.targets.iter().map(row).collect()};
        for (index,row) in rows.iter_mut().enumerate(){row.source_index=index as i32;}
        present(w,rows,self.selected);
        w.set_loaded(true);
        w.set_dirty(self.dirty);

    }

    fn change(&mut self,w:&RuleSuiteWindow,action:&str,initial:&Path)->Result<()>{
        let current=selected_source(w) as usize;
        if action!="add" && current>=self.entries.len(){return Ok(())}
        let mut selected=selected_source(w);
        match action{
            "add"|"change"=>{
                let (id,_)=self.catalog.as_ref().and_then(|c|c.choices.get(w.get_choice() as usize)).ok_or("没有可选择的词表规则。")?;
                if action=="change"{self.entries[current].rule_id=id.clone();}
                else{
                    require(self.entries.len()<MAX_ENTRIES,"已达到256目标上限。")?;
                    let Some(paths)=folder_picker::pick_examples(w.window(),initial,false,true)? else{return Ok(())};
                    require(paths.len()<=MAX_ENTRIES-self.entries.len(),"选择数量超限，未截断加入。")?;
                    let additions=paths.into_iter().map(|p|Ok(Entry{rule_id:id.clone(),
                        examples_file:p.into_os_string().into_string().map_err(|_|"样例来源路径无效。")?})).collect::<Result<Vec<_>>>()?;
                    self.entries.extend(additions);
                }
            }
            "replace"=>{
                let Some(mut paths)=folder_picker::pick_examples(w.window(),initial,false,false)? else{return Ok(())};
                require(paths.len()==1,"请选择一个样例文件。")?;
                self.entries[current].examples_file=paths.pop().unwrap().into_os_string().into_string().map_err(|_|"样例来源路径无效。")?;
            }
            "remove"=>{self.entries.remove(current);selected=-1;}
            "up"|"down"=>{
                selected+=if action=="up"{-1}else{1};
                require((selected as usize)<self.entries.len(),"已到列表边界。")?;
                self.entries.swap(current,selected as usize);
                w.set_sort_order(0);
            }
            _=>return Err("未知清单编辑操作。".into())
        }
        self.selected=selected;
        self.dirty=true;
        self.render(w);
        w.set_status(format!("{}个目标，尚未校验；不会自动运行匹配。",self.entries.len()).into());
        Ok(())
    }
}

pub struct Job {
    action:String, path:Option<PathBuf>, data:Arc<Mutex<Data>>, window:slint::Weak<RuleSuiteWindow>,
    stop:Arc<AtomicBool>, editing:bool, main:slint::Weak<SearchWindow>,
}
impl Job{
    fn work(&self,peer:&mut Peer,access:&Access<'_>)->Result<String>{
        let mut data=self.data.lock().map_err(|_|"样例窗口已失效，请重新打开。")?;
        let d=&mut *data;
        let path=||self.path.as_deref().ok_or("请选择本机文件。");
        if self.action=="open"{
            let catalog=Catalog::read(peer)?;
            if !self.editing{
                let (entries,hash)=access.load(path()?)?;
                let targets=super::rule_example_suite::prepare(peer,access,&catalog,&entries)?;
                d.suite=Suite::new(hash,targets);
                d.entries=entries;
                d.source=self.path.clone();
                d.selected=0;
            }else{d.selected=-1;}
            d.catalog=Some(catalog);
            return Ok(if self.editing{"选择已保存的词表规则并添加样例文件。".into()}else{
                format!("已准备 {} 条条件、{} 个样本，尚未核对。",d.entries.len(),d.suite.targets.iter().map(|t|t.samples().len()).sum::<usize>())
            });
        }
        let catalog=d.catalog.as_ref().ok_or("请重新打开样例窗口。")?;
        match self.action.as_str(){
            "load" if self.editing=>{
                let (entries,_)=access.load(path()?)?;
                d.entries=entries;d.dirty=false;d.source=self.path.clone();d.selected=-1;
                Ok(format!("已载入 {} 条，尚未检查或核对。规则不存在时可选择其他规则。",d.entries.len()))
            }
            "check"|"save" if self.editing=>{
                let bytes=access.encode(&d.entries)?;
                let targets=super::rule_example_suite::prepare(peer,access,catalog,&d.entries)?;
                if self.action=="save"{
                    d.prepared=Some(bytes);
                    Ok("清单检查完成，尚未核对样本。".into())
                }else{
                    let count=targets.iter().map(|t|t.samples().len()).sum::<usize>();
                    Ok(format!("已检查 {} 条条件、{count} 个样本；尚未核对匹配结果。",targets.len()))
                }
            }
            "publish"=>{
                let bytes=d.prepared.take().ok_or("请重新检查清单。")?;
                access.save(path()?,&bytes,&d.entries,d.source.as_deref())?;
                if self.editing{d.dirty=false;}
                Ok(if self.editing{"已另存清单，尚未核对样本。"}else{"已另存本次结果，未核对和未确认的样本均已保留。"}.into())
            }
            "save"=>{
                d.prepared=Some(d.suite.report(catalog)?);
                Ok("报告已准备，尚未保存。".into())
            }
            "run" if !self.editing=>{
                d.suite.run(peer,access.stop,|index,t|{
                    let mut value=row(t);
                    value.source_index=index as i32;
                    let window=self.window.clone();
                    let _=slint::invoke_from_event_loop(move||if let Some(w)=window.upgrade(){
                        let model=w.get_rows();
                        if let Some(pos)=model.iter().position(|r|r.source_index==index as i32){
                            model.set_row_data(pos,value);
                        }
                    });
                })?;
                Ok(if d.suite.targets.iter().all(|t|t.state=="Passed"){"本次样本全部符合预期。"}
                    else if d.suite.targets.iter().all(|t|matches!(t.state,"Passed"|"Failed")){"核对完成，部分样本与预期不符。"}
                    else{"核对结束，部分样本尚未确认。"}.into())
            }
            _=>Err("不支持的样例操作。".into()),
        }
    }
    pub fn execute(self,peer:&mut Peer,root:&Path,policy:&Policy){
        let access=Access{root,policy,stop:&self.stop};
        let result=self.work(peer,&access);
        let prepared=result.is_ok() && self.action=="save";
        let message=result.unwrap_or_else(|e|if self.editing && self.stop.load(Ordering::Acquire){
            "操作已停止，当前清单修改保留。".into()
        }else if self.action=="run"{
            if self.stop.load(Ordering::Acquire){"已停止或核对时间过长；未完成的样本尚未确认。".into()}
            else{format!("核对中断，未执行目标不算通过：{e}")}
        }else if self.action=="open" && !self.editing{
            if self.stop.load(Ordering::Acquire){"已停止准备，没有执行样例。".into()}
            else{format!("集合准备失败，未执行任何样例：{e}")}
        }else{format!("未确认完成：{e}")});
        let _=slint::invoke_from_event_loop(move||{
            if let Some(ui)=self.main.upgrade(){ui.set_busy(false);}
            let Some(w)=self.window.upgrade() else{return};
            if let Ok(mut d)=self.data.lock(){
                if self.action=="open"{
                    if let Some(catalog)=&d.catalog{
                        w.set_rules(ModelRc::new(VecModel::from(catalog.choices.iter().map(|(_,s)|s.as_str().into()).collect::<Vec<_>>())));
                        w.set_choice(if catalog.choices.is_empty(){-1}else{0});
                    }
                }else if !self.editing{d.selected=selected_source(&w);}
                d.render(&w);
            }
            w.set_busy(false);w.set_status(message.into());
            if w.get_closing(){w.set_closing(false);w.invoke_dismiss();}
            else if prepared && !self.stop.load(Ordering::Acquire){w.invoke_act("publish".into());}
            if prepared && !w.get_busy(){
                if let Ok(mut d)=self.data.try_lock(){d.prepared=None;}
            }
        });
    }
}

fn confirm(w:&RuleSuiteWindow)->bool{
    !w.get_dirty() || desktop_shell::confirm_with_default_no(w.window(),"编辑样例清单",
        "清单修改尚未另存。放弃这些清单修改？不会改变原样例或规则。").unwrap_or(false)
}
pub fn wire(ui:&SearchWindow,w:&RuleSuiteWindow,initial:PathBuf,tx:&SyncSender<Command>){
    let state=Arc::new(Mutex::new(Data::default()));
    let stop=Arc::new(AtomicBool::new(false));
    let (main,window)=(ui.as_weak(),w.as_weak());
    let cancel=stop.clone();
    let data=state.clone();
    let sender=tx.clone();
    let picker=initial.clone();
    let deadline=slint::Timer::default();
    let view=w.as_weak();
    w.on_sort(move|column|{
        let Some(w)=view.upgrade() else{return};
        if w.get_busy() || !w.get_loaded() || !(0..=6).contains(&column){return}
        let selected=selected_source(&w);
        w.set_sort_order(if w.get_sort_order()==column {-column}else{column});
        present(&w,w.get_rows().iter().collect(),selected);
    });
    w.on_act(move|action|{
        let (Some(ui),Some(w))=(main.upgrade(),window.upgrade()) else{return};
        let action=action.as_str();
        if action=="stop"{
            cancel.store(true,Ordering::Release);
            w.set_status("正在停止，等待当前操作实际结束…".into());return;
        }
        if w.get_busy() || ui.get_busy() || !ui.get_ready(){return}
        let editing=w.get_editing();
        let result=(||->Result<()>{
            let path=match action{
                "open" if !editing=>Some(PathBuf::from(w.get_manifest_path().as_str())),
                "open"|"run"|"check"=>None,
                "load"=>{
                    if !confirm(&w){return Ok(())}
                    let Some(mut paths)=folder_picker::pick_examples(w.window(),&initial,true,true)? else{return Ok(())};
                    require(paths.len()==1,"请选择一个集合清单。")?;
                    paths.pop()
                }
                "save"=>None,
                "publish"=>{
                    let (title,name,filter)=if editing{("另存新集合清单（不覆盖原文件）","正反例集合清单.json","集合清单")}
                        else{("另存正反例批次报告（只写新文件）","正反例批次报告.json","批次报告")};
                    let Some(path)=folder_picker::save_file(w.window(),&initial,title,"保存",name,"json",filter)? else{return Ok(())};
                    Some(path)
                }
                _=>return data.try_lock().map_err(|_|"正在更新清单，请稍候。")?.change(&w,action,&initial),
            };
            if action=="run" {
                let mut d=data.try_lock().map_err(|_|"请稍后重试。")?;
                d.selected=selected_source(&w);
                for t in &mut d.suite.targets {t.state="NotRun";t.outcomes=None;}
                d.render(&w);
            }
            deadline.stop();
            cancel.store(false,Ordering::Release);
            if action=="run"{
                let token=cancel.clone();
                deadline.start(slint::TimerMode::SingleShot,std::time::Duration::from_secs(300),
                    move||token.store(true,Ordering::Release));
            }
            w.set_busy(true);
            w.set_status(if action=="run"{"正在核对样本…"}else{"正在检查规则和样本是否对应…"}.into());
            let job=Job{main:main.clone(),action:action.into(),path,data:data.clone(),window:window.clone(),stop:cancel.clone(),editing};
            submit(&ui,&sender,Command::RuleExamples(Box::new(job)));
            if !ui.get_busy(){w.set_busy(false);return Err("未提交，请稍后重试。".into());}
            Ok(())
        })();
        if let Err(e)=result{w.set_status(e.to_string().into());}
    });
    let (main,window)=(ui.as_weak(),w.as_weak());
    w.on_dismiss(move||{
        let (Some(ui),Some(w))=(main.upgrade(),window.upgrade()) else{return};
        if w.get_busy(){w.set_closing(true);w.invoke_act("stop".into());return;}
        if !confirm(&w){return}
        let Ok(mut d)=state.try_lock() else{return};
        *d=Data::default();
        w.set_rows(ModelRc::default());w.set_rules(ModelRc::default());w.set_manifest_path("".into());
        desktop_shell::hide_owned_window(&ui,w.window());ui.set_owned_dialog_open(false);
        ui.invoke_focus_rule_management();
    });
    let window=w.as_weak();
    w.window().on_close_requested(move||{
        if let Some(w)=window.upgrade(){w.invoke_dismiss();}
        slint::CloseRequestResponse::KeepWindowShown
    });
    let (main,window)=(ui.as_weak(),w.as_weak());
    ui.on_open_rule_examples(move|editing|{
        let (Some(ui),Some(w))=(main.upgrade(),window.upgrade()) else{return};
        if ui.get_section()!=2 || ui.get_owned_dialog_open() || ui.get_busy() || !ui.get_ready()
            || ui.get_index_running() || ui.get_scanning() || ui.get_exit_pending(){return}
        if !editing {
            match folder_picker::pick_examples(ui.window(),&picker,true,false){
                Ok(Some(paths)) if paths.len()==1=>{
                    let Some(path)=paths[0].to_str() else{ui.set_rule_status("清单路径无效。".into());return};
                    w.set_manifest_path(path.into());
                }
                Ok(_)=>return,
                Err(e)=>{ui.set_rule_status(e.to_string().into());return}
            }
        }
        w.set_sort_order(0);w.set_editing(editing);w.set_busy(false);w.set_loaded(false);w.set_selected(-1);w.set_choice(-1);
        w.set_dirty(false);w.set_closing(false);w.set_status("".into());
        w.window().set_size(if editing{slint::LogicalSize::new(984.,581.)}else{slint::LogicalSize::new(1034.,681.)});
        ui.set_owned_dialog_open(true);
        if let Err(e)=desktop_shell::show_owned_window(&ui,w.window()){
            ui.set_owned_dialog_open(false);ui.set_rule_status(e.to_string().into());return
        }
        w.invoke_act("open".into());
    });
}

