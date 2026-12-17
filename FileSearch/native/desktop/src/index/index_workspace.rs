//! Native index controls for the owned QA directory. The Host owns index
//! publication, source verification, query deadlines and durable storage.
use super::{count, evidence, field, owned_client::RejectedCommand, post, require, IndexManagerRow, InputIndexChoice, InputIndexRow, Peer, Result, Row, SearchWindow};
use serde_json::{Value,json};
use slint::{ModelRc,VecModel};
use std::{collections::{BTreeMap,HashSet},io,path::Path,sync::atomic::{AtomicBool,AtomicU32,Ordering},time::{Duration,Instant,SystemTime,UNIX_EPOCH}};

#[path = "index_snapshot.rs"]
pub(super) mod snapshot;

pub(super) enum Action{Open,Refresh,Choose,Create,CreateDefinition(Value,bool),
    Edit(String,String,slint::Weak<super::IndexManagerWindow>), Reconcile(String), Renew(String,String,String),
    Replace(Value,String,bool,bool),Select,SelectMany(Vec<String>),Disable,Cancel,Query { words: Vec<String>, case: bool, all: bool, whole: bool }}

pub(super) struct InputCatalog {
    pub status: String,
    pub can_choose: bool,
    pub can_manage: bool,
    pub can_disable: bool,
    pub selection_key: String,
    pub choices: Vec<InputIndexChoice>,
}

pub(super) struct InputQuery {
    pub rows: Vec<InputIndexRow>,
    pub message: String,
}

fn selection_key(selected: &BTreeMap<String, String>) -> String {
    selected.iter().map(|(id, generation)| format!("{id}:{generation}")).collect::<Vec<_>>().join(",")
}

fn identifier(s:&str)->bool{s.len()==32&&s.bytes().all(|c|c.is_ascii_digit()||(b'a'..=b'f').contains(&c))&&s.bytes().any(|c|c!=b'0')}
fn new_id()->Result<String>{
    static SERIAL:AtomicU32=AtomicU32::new(0);
    let sequence=SERIAL.try_update(Ordering::Relaxed,Ordering::Relaxed,|n|n.checked_add(1)).map_err(|_|"Index identity exhausted")?;
    let stamp=u64::try_from(SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos())?;
    Ok(format!("{:08x}{stamp:016x}{sequence:08x}",std::process::id()))
}
fn text(v:&Value,key:&str,max:usize)->Result<()>{
    require(v[key].is_null()||v[key].as_str().is_some_and(|s|s.encode_utf16().count()<=max),"Invalid index text")
}
fn utc(v:&Value)->bool{v.as_str().is_some_and(|s|s.len()<=40&&s.len()>=20&&(s.ends_with("+00:00")||s.ends_with('Z')))}
fn id(v:&Value,key:&str)->Result<String>{let s=field(v,key)?;require(identifier(s),"Invalid index identity")?;Ok(s.into())}

#[derive(Clone)]
struct Operation{command:String,index:Option<String>,kind:String,status:String,settled:bool,generation:Option<String>,notice:String,progress:Option<[u64;4]>}
impl Operation{
    fn parse(v:&Value)->Result<Self>{
        let command=id(v,"commandId")?;
        let kind=field(v,"kind")?;require(matches!(kind,"Refresh"|"Create"|"Update"|"Rebuild"|"Select"|"SelectMany"|"Reconcile"|"Renew"|"ImportSnapshot"),"Invalid index operation kind")?;
        let index=if v["indexId"].is_null(){None}else{Some(id(v,"indexId")?)};
        require(index.is_none()==matches!(kind,"Refresh"|"SelectMany"),"Invalid operation target")?;
        let status=field(v,"status")?;
        require(matches!(status,"Running"|"Cancelling"|"Completed"|"Cancelled"|"Failed"|"NeedsReconcile"),"Invalid index operation status")?;
        let settled=v["resourcesSettled"].as_bool().ok_or("Missing index settlement")?;
        let running=matches!(status,"Running"|"Cancelling");
        require(utc(&v["startedUtc"])&&if running{!settled&&v["finishedUtc"].is_null()}else{utc(&v["finishedUtc"])},"Invalid index operation settlement")?;
        let generation=if v["generationId"].is_null(){None}else{Some(id(v,"generationId")?)};
        text(v,"notice",2048)?;
        let progress=if v["progress"].is_null(){None}else{
            let p=&v["progress"];let sources=count(p,"sources")?;
            require(sources<=100000&&count(p,"completeBodies")?.checked_add(count(p,"nameOnly")?).and_then(|n|n.checked_add(count(p,"uncovered").ok()?))==Some(sources)&&count(p,"accountedBytes")?<=128*1024*1024,"Invalid index progress")?;
            Some([sources,count(p,"completeBodies")?,count(p,"nameOnly")?,count(p,"uncovered")?])
        };
        Ok(Self{command,index,kind:kind.into(),status:status.into(),settled,generation,notice:v["notice"].as_str().unwrap_or("").into(),progress})
    }
}
fn describe(op: &Operation) -> String {
    let status = match op.status.as_str() {
        "Running" => "进行中",
        "Cancelling" => "正在停止并等待清理",
        "Completed" if op.settled => "已完成",
        "Completed" => "已保存，正在结束清理",
        "Cancelled" if op.settled => "已停止",
        "Cancelled" => "正在等待停止完成",
        "NeedsReconcile" => "需核对保存状态",
        _ => "未完成",
    };
    let mut message = format!("操作 {}：{status}", op.command);
    if let Some([sources, bodies, names, uncovered]) = op.progress {
        message.push_str(&format!("；来源 {}，完整正文 {}，仅名称 {}，未覆盖 {}",
            grouped(sources), grouped(bodies), grouped(names), grouped(uncovered)));
    }
    message
}

fn entry_detail(row: &Value) -> String {
    let number = |name: &str| row[name].as_u64().map(grouped).unwrap_or_else(|| "未知".into());
    format!("标识 {}；当前代次 {}；保留提交 {}；未提交/暂存 {}；保存字节 {}。",
        row["id"].as_str().unwrap_or_default(), row["generationId"].as_str().unwrap_or("尚未确认"),
        number("retainedCommits"), number("orphanedFiles"), number("storedBytes"))
}

struct Catalog{available:bool,closing:bool,notice:String,selected:BTreeMap<String,String>,entries:Vec<Value>,operation:Option<Operation>}
impl Catalog{
    fn contains_generation(&self, key: &str, generation: &str) -> bool {
        identifier(generation) && self.entries.iter().any(|row| row["id"] == key && row["generationId"] == generation)
    }
    fn parse(v:&Value)->Result<Self>{
        let available=v["available"].as_bool().ok_or("Missing index availability")?;
        let closing=v["closing"].as_bool().ok_or("Missing index closing state")?;
        let enabled=v["enabled"].as_bool().ok_or("Missing index enabled state")?;
        let entries=v["indexes"].as_array().ok_or("Missing index catalog")?;
        require(entries.len()<=32,"Index catalog too large")?;text(v,"notice",2048)?;
        let mut all=BTreeMap::new();
        for e in entries{
            let key=id(e,"id")?;text(e,"name",160)?;text(e,"notice",2048)?;
            for (name, limit) in [("retainedCommits",128),("orphanedFiles",260),("storedBytes",512*1024*1024)] {
                require(e[name].is_null() || e[name].as_u64().is_some_and(|n|n <= limit), "Invalid index storage count")?;
            }
            require(utc(&e["checkedUtc"]),"Invalid index check time")?;
            let generation=if e["generationId"].is_null(){None}else{
                let g=id(e,"generationId")?;let sources=count(e,"sources")?;
                require(utc(&e["updatedUtc"])&&sources<=100000&&count(e,"completeBodies")?.checked_add(count(e,"nameOnly")?).and_then(|n|n.checked_add(count(e,"uncovered").ok()?))==Some(sources),"Invalid index coverage")?;Some(g)
            };
            require(all.insert(key,generation).is_none(),"Duplicate index identity")?;
        }
        let ids=if v["selectedIndexIds"].is_null(){
            v["selectedIndexId"].as_str().map(|s|vec![s.to_owned()]).unwrap_or_default()
        }else{v["selectedIndexIds"].as_array().ok_or("Invalid index selection")?.iter().map(|s|s.as_str().map(str::to_owned).ok_or("Invalid selected index ID")).collect::<std::result::Result<Vec<_>,_>>()?};
        require(ids.len()<=8&&enabled==!ids.is_empty()&&(!enabled||available&&!closing)&&v["selectedIndexId"].as_str()==ids.first().map(String::as_str),"Inconsistent index selection")?;
        let mut selected=BTreeMap::new();
        for key in ids{let g=all.get(&key).and_then(|v|v.as_ref()).ok_or("Selected generation absent")?;
            require(selected.insert(key,g.clone()).is_none(),"Duplicate selected index")?;}
        let operation=if v["operation"].is_null(){None}else{Some(Operation::parse(&v["operation"])? )};
        Ok(Self{available,closing,notice:v["notice"].as_str().unwrap_or_default().into(),selected,entries:entries.clone(),operation})
    }
    fn idle(&self)->bool{self.available&&!self.closing&&self.operation.as_ref().is_none_or(|op|op.settled)}
    fn single(&self)->Option<&Value>{if self.entries.len()==1&&self.entries[0]["generationId"].is_string(){Some(&self.entries[0])}else{None}}
    fn query_selection(&self) -> Option<&BTreeMap<String, String>> {
        (self.available && !self.closing && !self.selected.is_empty()).then_some(&self.selected)
    }
}
struct Pending {
    command: String,
    index: Option<String>,
    kind: String,
    due: Instant,
    cancel_sent: bool,
    choose_until: Option<Instant>,
    selection: Vec<String>,
    select_on_create: bool,
}
#[derive(Default)]
pub(super) struct Workspace {
    catalog: Option<Catalog>,
    catalog_loaded: bool,
    pending: Option<Pending>,
    uncertain: Option<String>,
    files: snapshot::Files,
    receipt: Option<(&'static str, Value)>,
    picker_ready: bool,
    input_notice: Option<String>,
}
impl Workspace{
    pub(super) fn needs_reconcile(&self) -> bool { self.uncertain.is_some() }
    pub(super) fn running(&self)->bool{self.pending.is_some()}
    pub(super) fn due(&self)->Option<Instant>{self.pending.as_ref().map(|p|p.due)}
    pub(super) fn take_picker_ready(&mut self) -> bool { std::mem::take(&mut self.picker_ready) }
    pub(super) fn manager_rows(&self) -> Vec<IndexManagerRow> {
        self.catalog.iter().flat_map(|catalog| &catalog.entries).map(|row| {
            let number = |name: &str| row[name].as_u64().map(grouped).unwrap_or_default().into();
            IndexManagerRow {
                id: row["id"].as_str().unwrap_or_default().into(),
                detail: entry_detail(row).into(),
                generation: row["generationId"].as_str().unwrap_or_default().into(),
                name: row["name"].as_str().unwrap_or_default().into(),
                sources: number("sources"), complete_bodies: number("completeBodies"),
                name_only: number("nameOnly"), uncovered: number("uncovered"),
                notice: row["notice"].as_str().unwrap_or_default().into(),
            }
        }).collect()
    }
    pub(super) fn manager_status(&self) -> (String,String) {
        let Some(catalog) = &self.catalog else { return ("状态尚未核对。".into(), String::new()); };
        let mut state = if catalog.selected.is_empty() { "本次未选用索引加速。".to_owned() }
            else { format!("本次已选用 {} 个索引加速。",catalog.selected.len()) };
        if catalog.closing { state.push_str(" 后台正在退出。"); }
        if !catalog.notice.is_empty() { state.push(' '); state.push_str(&catalog.notice); }
        let mut message = String::new();
        if let Some(pending) = &self.pending {
            if !catalog.operation.as_ref().is_some_and(|op|op.command == pending.command) {
                message.push_str(&format!("\n未确认操作标识 {}",pending.command));
            }
        }
        if let Some(op) = &catalog.operation { message.push('\n'); message.push_str(&describe(op)); }
        (state,message)
    }
    pub(super) fn manager_available(&self) -> bool {
        !self.running() && self.catalog.as_ref().is_some_and(Catalog::idle)
    }
    pub(super) fn input_catalog(&self) -> InputCatalog {
        let catalog = self.catalog.as_ref();
        let mut status = match catalog {
            None => "索引状态尚未核对；普通扫描可独立使用。".into(),
            Some(c) if c.selected.is_empty() => "未选用本机索引。".into(),
            Some(c) => {
                let names = c.selected.keys().map(|key| c.entries.iter()
                    .find(|item| item["id"].as_str() == Some(key.as_str()))
                    .and_then(|item| item["name"].as_str()).unwrap_or(key.as_str())).collect::<Vec<_>>().join("、");
                format!("本次索引：{names}。范围由上方查找条件决定。")
            }
        };
        if let Some(notice) = self.input_notice.as_deref() {
            status.push(' ');
            status.push_str(notice);
        }
        let selection_key = catalog.and_then(Catalog::query_selection).map(selection_key).unwrap_or_default();
        let choices = catalog.map(|c| c.entries.iter().filter_map(|entry| {
            let id = entry["id"].as_str()?;
            let help = entry["notice"].as_str().map(str::to_owned).unwrap_or_else(|| format!("完整正文 {}，未覆盖 {}",
                grouped(entry["completeBodies"].as_u64().unwrap_or(0)), grouped(entry["uncovered"].as_u64().unwrap_or(0))));
            Some(InputIndexChoice {
                id: id.into(), name: entry["name"].as_str().unwrap_or(id).into(), checked: c.selected.contains_key(id),
                selectable: entry["generationId"].is_string(), help: help.into(),
            })
        }).collect()).unwrap_or_default();
        InputCatalog { status, selection_key, choices,
            can_choose: !self.running() && catalog.is_none_or(Catalog::idle),
            can_manage: catalog.is_none_or(|c| !c.closing),
            can_disable: !self.running() && catalog.is_some_and(|c| c.available && !c.closing),
        }
    }
    fn clear_query(weak:&slint::Weak<SearchWindow>){post(weak,|u|{u.set_index_results(ModelRc::new(VecModel::<Row>::default()));u.set_index_query_status("尚未执行输入预查".into());});}
    pub(super) fn invalidate_query(&self,weak:&slint::Weak<SearchWindow>){Self::clear_query(weak);}
    fn message(weak:&slint::Weak<SearchWindow>,msg:String){post(weak,move|u|u.set_index_status(msg.into()));}
    fn render(&self,weak:&slint::Weak<SearchWindow>){
        let ready=self.catalog.as_ref().is_some_and(Catalog::idle)&&!self.running();
        let entries=self.catalog.as_ref().map(|c|c.entries.as_slice()).unwrap_or(&[]);
        let catalog_rows=entries.iter().map(|e|Row{key:e["id"].as_str().unwrap_or("").into(),name:e["name"].as_str().unwrap_or("本机索引").into(),
            detail:format!("{} 个来源 · 完整正文 {} · 未覆盖 {}",e["sources"],e["completeBodies"],e["uncovered"]).into(),
            badge:if self.catalog.as_ref().unwrap().selected.contains_key(e["id"].as_str().unwrap_or("")){"已选用".into()}else{"未选用".into()}}).collect::<Vec<_>>();
        let can_create=ready&&self.catalog_loaded&&entries.is_empty();
        let can_select=ready&&self.catalog.as_ref().is_some_and(|c|c.selected.is_empty()&&c.single().is_some());
        let enabled=self.catalog.as_ref().is_some_and(|c|!c.selected.is_empty());
        let running=self.running();let can_cancel=self.pending.as_ref().is_some_and(|p|!p.cancel_sent)&&self.catalog.as_ref().and_then(|c|c.operation.as_ref()).is_some_and(|o|o.status=="Running");
        post(weak,move|u|{u.set_index_catalog(ModelRc::new(VecModel::from(catalog_rows)));u.set_index_running(running);
            u.set_index_can_create(can_create);u.set_index_can_select(can_select);u.set_index_can_query(ready&&enabled);u.set_index_can_disable(ready&&enabled);u.set_index_can_cancel(can_cancel);u.set_index_can_refresh(ready);});
    }
    pub(super) fn refresh_input_state(&mut self,peer:&mut Peer,root:&Path)->Result<()>{
        let value=peer.call("bodyIndexState",json!({}))?;
        self.catalog=Some(Catalog::parse(&value)?);evidence(root,"index-state",&value)
    }
    fn settle(&mut self,op:Operation,peer:&mut Peer,root:&Path,weak:&slint::Weak<SearchWindow>)->Result<()>{
        let pending=self.pending.as_mut().ok_or("No owned index operation")?;
        require(op.command==pending.command&&op.index==pending.index&&op.kind==pending.kind,"Index operation identity differs")?;
        let settled=op.settled;
        let label=match op.status.as_str(){"Running"=>"正在处理索引","Cancelling"=>"正在取消索引操作","Completed"=>"索引操作已完成","Cancelled"=>"索引操作已取消","NeedsReconcile"=>"索引需要核对","Failed"=>"索引操作失败",_=>unreachable!()};
        let message = format!("{label}{}{}{}",op.progress.map(|n|format!(" · 已处理 {} 项",n[0])).unwrap_or_default(),if settled{""}else{" · 等待资源确认"},if op.notice.is_empty(){String::new()}else{format!(" · {}",op.notice)});
        Self::message(weak, message.clone());
        self.input_notice = (!settled || matches!(op.status.as_str(), "Failed" | "NeedsReconcile")).then_some(message);
        if !settled{
            let now = Instant::now();
            if pending.choose_until.is_some_and(|deadline| now >= deadline) {
                pending.choose_until = None;
                self.input_notice = Some("目录仍在核对，请稍后再打开选择。".into());
            }
            pending.due=now+Duration::from_millis(if pending.choose_until.is_some() { 75 } else { 400 });
            if let Some(c)=&mut self.catalog{c.operation=Some(op);}self.render(weak);return Ok(());
        }
        let pending=self.pending.take().unwrap();
        if op.status == "NeedsReconcile" || (op.kind == "Reconcile" && op.status != "Completed") {
            self.uncertain = pending.index.clone();
        } else {
            self.uncertain = None;
            self.receipt = None;
        }
        self.refresh_input_state(peer,root)?;
        let mut selection_confirmed = None;
        if op.status=="Completed"{
            self.catalog_loaded|=pending.kind=="Refresh";
            if matches!(pending.kind.as_str(),"Create"|"Update"|"Rebuild"|"Renew"|"ImportSnapshot"|"Select"){
                let key=pending.index.as_deref().ok_or("Missing selected index")?;
                let generation=op.generation.as_ref().ok_or("Completed selection lacks generation")?;
                let catalog = self.catalog.as_ref().unwrap();
                require(catalog.entries.iter().any(|entry| entry["id"] == key && entry["generationId"] == generation.as_str())
                    && (pending.kind == "Select" || generation == &pending.command), "Completed index generation differs")?;
                if pending.kind == "Select" || pending.select_on_create {
                    require(catalog.selected.get(key) == Some(generation), "Selected generation differs")?;
                }
            }
            if pending.kind == "SelectMany" {
                let confirmed = self.catalog.as_ref().unwrap().selected.keys().eq(pending.selection.iter());
                selection_confirmed = Some(confirmed);
                if !confirmed {
                    self.input_notice = Some("索引选择随后已变化；已核对当前选用状态。".into());
                }
            }
            if let Some(deadline) = pending.choose_until {
                self.picker_ready = Instant::now() < deadline && self.catalog.as_ref().is_some_and(Catalog::idle);
            }
        }
        let mut receipt = json!({"commandId":op.command,"indexId":op.index,"kind":op.kind,"status":op.status,"generationId":op.generation,"resourcesSettled":true});
        if let Some(confirmed) = selection_confirmed { receipt["selectionConfirmed"] = json!(confirmed); }
        evidence(root,"index-operation-settled",&receipt)?;
        self.render(weak);Ok(())
    }
    pub(super) fn poll(&mut self,peer:&mut Peer,root:&Path,weak:&slint::Weak<SearchWindow>)->Result<()>{
        let Some(p)=&self.pending else{return Ok(())};let command=p.command.clone();
        let result=peer.call("bodyIndexCommand",json!({"commandId":command}))?;
        require(result["commandId"]==command,"Index lookup identity differs")?;
        if result["operation"].is_null() {
            if let Some((rpc, payload)) = &self.receipt {
                let target = p.index.as_deref().ok_or("Missing receipt target")?;
                let receipt = peer.call(rpc, payload.clone())?;
                let committed = committed_receipt(&receipt, &payload["commandId"], target)?;
                evidence(root, "index-publication-receipt", &receipt)?;
                self.uncertain = (!committed).then(|| target.to_owned());
                if committed { self.receipt = None; }
                self.pending = None;
                self.refresh_input_state(peer,root)?;
                Self::message(weak, if committed { "已核对保存回执，未重复写入。" }
                    else { "未找到已确认的提交，请核对保存状态。原文件已保留，未重试写入。" }.into());
                self.render(weak);
                return Ok(());
            }
        }
        self.settle(Operation::parse(&result["operation"])?,peer,root,weak)
    }
    pub(super) fn query_input(&mut self, peer: &mut Peer, root: &Path, request: Value, expected_selection: &str,
        cancel: &AtomicBool,
    ) -> Result<Option<InputQuery>> {
        if cancel.load(Ordering::Acquire) { return Ok(None); }
        self.refresh_input_state(peer, root)?;
        let Some(selected) = self.catalog.as_ref().and_then(Catalog::query_selection).cloned() else { return Ok(None); };
        if cancel.load(Ordering::Acquire) || selection_key(&selected) != expected_selection { return Ok(None); }
        let command = new_id()?;
        let started = Instant::now();
        let result = match peer.query_body_index(json!({"requestId":command,"request":request}), cancel) {
            Ok(value) => value,
            Err(error) if cancel.load(Ordering::Acquire) && (error.downcast_ref::<io::Error>()
                .is_some_and(|error| error.kind() == io::ErrorKind::Interrupted) || error.downcast_ref::<RejectedCommand>()
                .is_some_and(|error| !matches!(error.code.as_str(), "ReadCleanupFailed" | "ProtocolMismatch"))) => return Ok(None),
            Err(error) => return Err(error),
        };
        let elapsed = started.elapsed().as_millis() as u64;
        let query = parse_query(&result, &command, &selected);
        self.refresh_input_state(peer, root)?;
        if cancel.load(Ordering::Acquire) || self.catalog.as_ref().and_then(Catalog::query_selection) != Some(&selected) {
            return Ok(None);
        }
        let query = query?.input();
        evidence(root, "index-query", &json!({"elapsedMs":elapsed,"result":result}))?;
        Ok(Some(query))
    }
    pub(super) fn execute(&mut self,action:Action,peer:&mut Peer,root:&Path,weak:&slint::Weak<SearchWindow>,scope:Option<&super::search_scope::Confirmed>,conditions:&super::scan_conditions::Conditions,public_filters:Option<(&super::Policy,&super::common_exclusions::Stored)>)->Result<()>{
        if matches!(action,Action::Open){
            if !self.running(){Self::clear_query(weak);self.refresh_input_state(peer,root)?;Self::message(weak,"索引为可选功能。先读取索引列表，再明确建立或选用。".into());self.render(weak);}
            return Ok(());
        }
        if matches!(action,Action::Cancel){
            if let Some(p)=&mut self.pending{if !p.cancel_sent{p.cancel_sent=true;let command=p.command.clone();
                let result=peer.call("bodyIndexCancel",json!({"commandId":command}))?;
                self.settle(Operation::parse(&result)?,peer,root,weak)?;}}
            return Ok(());
        }
        if self.running(){return Ok(());}
        if self.needs_reconcile() && !matches!(action, Action::Reconcile(_)) {
            Self::message(weak, "请先核对上次索引操作的保存状态。".into());
            self.render(weak);
            return Ok(());
        }
        self.picker_ready = false;
        self.input_notice = None;
        Self::clear_query(weak);self.refresh_input_state(peer,root)?;
        let catalog=self.catalog.as_ref().unwrap();
        if !catalog.idle(){Self::message(weak,"索引资源尚未就绪，请核对后再操作".into());self.render(weak);return Ok(());}
        let command=new_id()?;
        let choose_until = matches!(action, Action::Choose).then(|| Instant::now() + Duration::from_secs(15));
        let select_on_create = matches!(&action, Action::Create | Action::CreateDefinition(_, true) | Action::Replace(_, _, _, true));
        let mut selection = Vec::new();
        let (rpc,payload,kind,index)=match action{
            Action::Refresh | Action::Choose => ("bodyIndexRefresh",json!({"commandId":command}),"Refresh",None),
            Action::Create=>{
                if !self.catalog_loaded||!catalog.entries.is_empty(){Self::message(weak,"请先读取索引列表；当前开发版仅建立一个测试索引".into());self.render(weak);return Ok(());}
                let key=new_id()?;require(key!=command,"Index identifiers collided")?;
                let scope=scope.ok_or("缺少已确认查找位置")?;
                let reader=conditions.reader_settings();
                let def=json!({"format":1,"id":key,"name":"本机正文索引","scope":{"roots":scope.roots,"excludedRoots":scope.excluded,"extensions":[],"includeSubfolders":scope.recursive,"includeFileNames":true,"indexContents":true,"searchArchives":false,"searchMailAttachments":false,"textEncoding":reader["textEncoding"],"textLineEndings":reader["textLineEndings"],"readUnknownAsText":reader["readUnknownAsText"]}});
                ("bodyIndexBuild",json!({"commandId":command,"kind":"Create","definition":def,"expectedGenerationId":null,"selectOnComplete":true}),"Create",Some(key))
            }
            Action::CreateDefinition(mut definition, select) => {
                let key = new_id()?;
                require(key != command && definition["id"].is_null(), "Index identifiers collided")?;
                definition["id"] = json!(key);
                ("bodyIndexBuild", json!({"commandId": command, "kind": "Create", "definition": definition,
                    "expectedGenerationId": null, "selectOnComplete": select}), "Create", Some(key))
            }
            Action::Renew(source, generation, name) => {
                if !catalog.contains_generation(&source, &generation) || catalog.entries.len() >= 32 {
                    Self::message(weak, "原索引代次已变化或索引已达上限，未创建整理副本。".into());
                    self.render(weak);
                    return Ok(());
                }
                let key = new_id()?;
                require(key != source && command != generation, "Index renewal identifiers collided")?;
                ("bodyIndexRenew", json!({"commandId":command,"sourceIndexId":source,
                    "sourceGenerationId":generation,"indexId":key,"name":name}), "Renew", Some(key))
            }
            Action::Reconcile(key) => {
                let key = self.uncertain.clone().unwrap_or(key);
                if self.uncertain.is_none() && !catalog.entries.iter().any(|row| row["id"] == key) {
                    Self::message(weak, "所选索引已变化，请刷新目录。".into());
                    self.render(weak);
                    return Ok(());
                }
                ("bodyIndexReconcile", json!({"commandId":command,"indexId":key}), "Reconcile", Some(key))
            }
            Action::Edit(key, generation, dialog) => {
                if catalog.contains_generation(&key, &generation) {
                    match peer.call("bodyIndexDefinition", json!({"indexId":key})) {
                        Ok(value) if value["id"] == key => super::index_manager::load(dialog, key, generation, value, weak),
                        Ok(_) => Self::message(weak, "索引标识不符，请刷新目录。".into()),
                        Err(error) if error.is::<RejectedCommand>() => Self::message(weak, format!("无法读取索引范围：{error}")),
                        Err(error) => return Err(error),
                    }
                } else { Self::message(weak, "索引代次已变化，请重新载入范围。".into()); }
                self.render(weak);
                return Ok(());
            }
            Action::Replace(definition, generation, rebuild, select) => {
                let key = id(&definition, "id")?;
                if !catalog.contains_generation(&key, &generation) {
                    Self::message(weak, "索引代次已变化，请重新载入范围。".into());
                    self.render(weak);
                    return Ok(());
                }
                let kind = if rebuild { "Rebuild" } else { "Update" };
                ("bodyIndexBuild", json!({"commandId":command,"kind":kind,"definition":definition,
                    "expectedGenerationId":generation,"selectOnComplete":select}), kind, Some(key))
            }
            Action::Select=>{
                let Some(e)=catalog.single()else{Self::message(weak,"本阶段仅支持一个已保存索引的选用".into());self.render(weak);return Ok(())};
                let key=id(e,"id")?;
                ("bodyIndexSelect",json!({"commandId":command,"indexId":key}),"Select",Some(key))
            }
            Action::SelectMany(mut ids) => {
                ids.sort_unstable();
                if !(1..=8).contains(&ids.len()) || ids.windows(2).any(|pair| pair[0] == pair[1]) {
                    self.input_notice = Some("请选择一至八个索引。".into());
                    return Ok(());
                }
                if !ids.iter().all(|id| identifier(id) && catalog.entries.iter()
                    .any(|entry| entry["id"].as_str() == Some(id.as_str()) && entry["generationId"].is_string())) {
                    self.input_notice = Some("所选索引已变化，请重新打开选择。".into());
                    return Ok(());
                }
                let payload = json!({"commandId":command,"indexIds":ids});
                selection = ids;
                ("bodyIndexSelectMany", payload, "SelectMany", None)
            }
            Action::Disable=>{
                let result=peer.call("bodyIndexDisable",json!({}))?;let c=Catalog::parse(&result)?;
                require(c.selected.is_empty(),"Index disable not confirmed")?;self.catalog=Some(c);evidence(root,"index-disabled",&result)?;
                Self::message(weak,"索引已停用，保存的索引文件保留".into());self.render(weak);return Ok(());
            }
            Action::Query { words, case, all, whole }=>{
                if catalog.selected.is_empty()||!valid_words(&words){Self::message(weak,"请先选用索引，并输入1至32个普通词语".into());self.render(weak);return Ok(());}
                let selected=catalog.selected.clone();let label=words.join(" / ");
                let scope=scope.ok_or("缺少已确认查找位置")?;
                let request=match conditions.clone().with_temporary_body(true,all,whole).with_body_scope(Default::default()).ordinary(scope,&words,case,true).and_then(|request|match public_filters{
                    Some((policy, common))=>super::common_exclusions::apply(common,request)
                        .and_then(|request|super::public_filters::prepare(peer,request,root,policy)),
                    None=>Ok(request),
                }){
                    Ok(request)=>request,
                    Err(e)=>{Self::message(weak,e.to_string());self.render(weak);return Ok(());}
                };
                let payload=json!({"requestId":command,"request":request});
                Self::message(weak,"正在核对当前文件并执行临时预查…".into());
                let started=Instant::now();let result=peer.call("bodyIndexQuery",payload);
                let elapsed=started.elapsed().as_millis() as u64;
                let result=match result{Ok(v)=>v,Err(e)=>{self.refresh_input_state(peer,root)?;Self::message(weak,format!("预查未完成：{e}"));self.render(weak);return Ok(());}};
                let (rows,summary)=query_rows(&result,&command,&selected)?;
                self.refresh_input_state(peer,root)?;
                if self.catalog.as_ref().unwrap().selected!=selected{Self::message(weak,"索引代次已变化，旧预查结果未发布".into());self.render(weak);return Ok(());}
                evidence(root,"index-query",&json!({"elapsedMs":elapsed,"result":result}))?;
                post(weak,move|u|{u.set_index_results(ModelRc::new(VecModel::from(rows)));u.set_index_query_status(format!("临时预查 · {label} · {summary} · {elapsed} ms").into());});
                Self::message(weak,"预查完成。结果不保存到历史，可执行正式查找获取完整结果。".into());self.render(weak);return Ok(());
            }
            _=>unreachable!()
        };
        self.pending=Some(Pending{command:command.clone(),index,kind:kind.into(),due:Instant::now(),cancel_sent:false,choose_until,selection,select_on_create});
        // No retries or second admission after an uncertain mutation response.
        evidence(root,"index-operation-submitted",&json!({"commandId":command,"kind":kind,"rpc":rpc}))?;
        match rpc {
            "bodyIndexBuild" => self.receipt = Some(("bodyIndexBuildReceipt", payload.clone())),
            "bodyIndexRenew" => self.receipt = Some(("bodyIndexRenewalReceipt", payload.clone())),
            _ => (),
        }
        let result = match peer.call(rpc, payload) {
            Err(error) if matches!(rpc, "bodyIndexBuild" | "bodyIndexRenew" | "bodyIndexReconcile") && error.downcast_ref::<RejectedCommand>()
                .is_some_and(|reply| reply.code == "InvalidInput") => {
                self.pending = None;
                if !self.needs_reconcile() { self.receipt = None; }
                Self::message(weak, format!("索引操作未受理：{error}"));
                self.render(weak);
                return Ok(());
            }
            other => other?,
        };
        self.settle(Operation::parse(&result)?,peer,root,weak)
    }
}
fn committed_receipt(receipt: &Value, command: &Value, target: &str) -> Result<bool> {
    require(id(receipt, "commandId")? == command.as_str().ok_or("Missing receipt command")?
        && id(receipt, "indexId")? == target, "Index receipt identity differs")?;
    match field(receipt, "state")? {
        "Committed" => Ok(true),
        "Uncommitted" | "Unknown" => Ok(false),
        _ => Err("Invalid publication state".into()),
    }
}

fn valid_words(words:&[String])->bool{!words.is_empty()&&words.len()<=32&&words.iter().all(|w|!w.is_empty()&&w.encode_utf16().count()<=1024)&&words.iter().map(|w|w.encode_utf16().count()).sum::<usize>()<=8192}

fn grouped(value: u64) -> String {
    let mut digits = value.to_string();
    let mut position = digits.len();
    while position > 3 {
        position -= 3;
        digits.insert(position, ',');
    }
    digits
}

struct QueryRow<'a> {
    path: &'a str,
    coverage: &'a str,
    reason: Option<&'a str>,
    matched: Option<bool>,
    complete: bool,
    count: u64,
}

struct QueryRows<'a> {
    rows: Vec<QueryRow<'a>>,
    processed: u64,
    matches: u64,
    issues: u64,
    unknown: u64,
    more: bool,
}

impl QueryRows<'_> {
    fn input(self) -> InputQuery {
        let message = format!("已预查 {} 个来源，命中 {} 个，匹配状态未确认 {} 个；显示 {} 条命中或问题。{} 这是读取当时的结果，未保存任务。",
            grouped(self.processed), grouped(self.matches), grouped(self.unknown), grouped(self.rows.len() as u64),
            if self.more { " 还有条目未显示，请正式扫描查看完整结果。" } else { "" });
        let rows = self.rows.into_iter().map(|row| {
            let match_text = match row.matched {
                None => "未确认".into(),
                Some(matched) => {
                    let label = if matched { "命中" } else { "未命中" };
                    if row.complete { format!("{label} {}", grouped(row.count)) } else { format!("{label}，次数未确定") }
                }
            };
            let state = row.reason.unwrap_or(if row.coverage != "完整" { "覆盖不完整" }
                else if row.complete { "读取时已确认" } else { "已读取，次数未确定" });
            InputIndexRow { path: row.path.into(), match_text: match_text.into(), state: state.into() }
        }).collect();
        InputQuery { rows, message }
    }
}

fn parse_query<'a>(v: &'a Value, request: &str, selected: &BTreeMap<String, String>) -> Result<QueryRows<'a>> {
    require(v["requestId"]==request&&identifier(request)&&utc(&v["checkedUtc"]),"Index query identity differs")?;
    let ids=v["indexes"].as_array().ok_or("Missing query generations")?;
    require(!ids.is_empty()&&ids.len()<=8,"Invalid query generations")?;
    let mut seen=BTreeMap::new();
    for item in ids{require(seen.insert(id(item,"indexId")?,id(item,"generationId")?).is_none(),"Duplicate query generation")?;}
    require(&seen==selected,"Query generations differ from selection")?;
    let processed=count(v,"processed")?;let matches=count(v,"matches")?;let issues=count(v,"issues")?;let unknown=count(v,"undetermined")?;
    let more=v["hasMore"].as_bool().ok_or("Missing preview boundary")?;
    let items=v["rows"].as_array().ok_or("Missing preview rows")?;
    require(processed<=10000&&matches<=processed&&issues<=processed&&unknown<=processed&&items.len()<=200&&items.len() as u64<=processed,"Invalid index query totals")?;
    let mut bytes=0usize;let mut paths=HashSet::new();let mut rows=Vec::with_capacity(items.len());
    for item in items{
        let path=field(item,"path")?;let len=path.encode_utf16().count();text(item,"reason",240)?;
        require(len>0&&len<=32767&&paths.insert(path),"Invalid or duplicate query path")?;
        let reason = item["reason"].as_str();
        bytes+=256+2*(len+reason.unwrap_or("").encode_utf16().count());require(bytes<=1024*1024,"Index query presentation too large")?;
        let coverage=match field(item,"coverage")?{"Complete"=>"完整","Partial"=>"部分覆盖","Unreadable"=>"无法读取","NotScanned"=>"未检查","Excluded"=>"已排除","Deferred"=>"待检查",_=>return Err("Unknown query coverage".into())};
        let complete = item["countComplete"].as_bool().ok_or("Missing query count completeness")?;
        let matched = match field(item, "match")? {
            "Matched" => Some(true), "NotMatched" => Some(false), "Undetermined" => None,
            _ => return Err("Unknown query match state".into()),
        };
        rows.push(QueryRow { path, coverage, reason, matched, complete, count: count(item, "matchCount")? });
    }
    Ok(QueryRows { rows, processed, matches, issues, unknown, more })
}

fn query_rows(v: &Value, request: &str, selected: &BTreeMap<String, String>) -> Result<(Vec<Row>, String)> {
    let QueryRows { rows, processed, matches, issues, unknown, more } = parse_query(v, request, selected)?;
    let summary=format!("检查 {processed} · 匹配 {matches} · 问题 {issues} · 待确认 {unknown}{}",if more{format!(" · 仅显示 {} 项",rows.len())}else{String::new()});
    let rows = rows.into_iter().map(|row| {
        let badge = match row.matched {
            Some(true) if row.complete => format!("{} 处", row.count),
            Some(true) => "匹配 · 次数待确认".into(),
            Some(false) => "未找到".into(),
            None => "待确认".into(),
        };
        let name = Path::new(row.path).file_name().and_then(|s| s.to_str()).unwrap_or(row.path);
        let reason = row.reason.filter(|s| !s.is_empty()).map(|s| format!(" · {s}")).unwrap_or_default();
        Row { key: row.path.into(), name: name.into(), detail: format!("{} · {}{reason}", row.coverage, row.path).into(), badge: badge.into() }
    }).collect();
    Ok((rows,summary))
}
#[cfg(test)]mod tests{
    use super::*;
    const ID:&str="11111111111111111111111111111111";
    const GEN:&str="22222222222222222222222222222222";
    const QUERY:&str="33333333333333333333333333333333";
    #[test]
    fn publication_receipt_is_bound_to_original_command_and_target() {
        let mut receipt = json!({"commandId":GEN,"indexId":ID,"state":"Committed"});
        assert!(committed_receipt(&receipt, &json!(GEN), ID).unwrap());
        assert!(committed_receipt(&receipt, &json!(ID), ID).is_err());
        assert!(committed_receipt(&receipt, &json!(GEN), GEN).is_err());
        for state in ["Uncommitted", "Unknown"] {
            receipt["state"] = json!(state);
            assert!(!committed_receipt(&receipt, &json!(GEN), ID).unwrap());
        }
        receipt["state"] = json!("Completed");
        assert!(committed_receipt(&receipt, &json!(GEN), ID).is_err());
    }

    #[test]fn query_is_bounded_and_generation_bound(){
        let selected=BTreeMap::from([(ID.into(),GEN.into())]);let mut v=json!({"requestId":QUERY,"checkedUtc":"2026-11-26T00:00:00Z","indexes":[{"indexId":ID,"generationId":GEN}],"processed":2,"matches":1,"issues":0,"undetermined":0,"hasMore":false,"rows":[{"path":"C:\\qa\\hit.txt","match":"Matched","coverage":"Complete","matchCount":2,"countComplete":true}]});
        assert_eq!(query_rows(&v,QUERY,&selected).unwrap().0[0].badge.as_str(),"2 处");
        let input = parse_query(&v, QUERY, &selected).unwrap().input();
        assert_eq!(input.rows[0].match_text.as_str(), "命中 2");
        assert_eq!(input.rows[0].state.as_str(), "读取时已确认");
        assert_eq!(input.message, "已预查 2 个来源，命中 1 个，匹配状态未确认 0 个；显示 1 条命中或问题。 这是读取当时的结果，未保存任务。");
        v["rows"][0]["countComplete"]=json!(false);assert_eq!(query_rows(&v,QUERY,&selected).unwrap().0[0].badge.as_str(),"匹配 · 次数待确认");
        assert_eq!(parse_query(&v, QUERY, &selected).unwrap().input().rows[0].match_text.as_str(), "命中，次数未确定");
        v["indexes"][0]["generationId"]=json!(ID);assert!(query_rows(&v,QUERY,&selected).is_err());
        v["indexes"][0]["generationId"]=json!(GEN);let row=v["rows"][0].clone();v["rows"].as_array_mut().unwrap().push(row);assert!(query_rows(&v,QUERY,&selected).is_err());
    }
    #[test]
    fn manager_shows_uncertain_storage_separately_from_zero() {
        let row = json!({"id":ID,"retainedCommits":0,"orphanedFiles":null,"storedBytes":123456});
        assert_eq!(entry_detail(&row), format!("标识 {ID}；当前代次 尚未确认；保留提交 0；未提交/暂存 未知；保存字节 123,456。"));
    }
    #[test]fn catalog_and_operation_reject_false_selection(){
        let mut v=json!({"enabled":true,"available":true,"closing":false,"selectedIndexId":ID,"selectedIndexIds":[ID],"indexes":[{"id":ID,"generationId":GEN,"checkedUtc":"2026-11-26T00:00:00Z","updatedUtc":"2026-11-26T00:00:00Z","sources":3,"completeBodies":2,"nameOnly":0,"uncovered":1}],"operation":null});
        let catalog = Catalog::parse(&v).unwrap();
        assert!(catalog.idle());
        assert!(catalog.contains_generation(ID, GEN));
        assert!(!catalog.contains_generation(ID, ID));
        assert!(!catalog.contains_generation(GEN, GEN));
        let input = Workspace { catalog: Some(catalog), ..Default::default() }.input_catalog();
        assert_eq!(input.selection_key, format!("{ID}:{GEN}"));
        assert!(input.choices[0].checked && input.choices[0].selectable);
        assert!(input.can_choose && input.can_manage && input.can_disable);
        v["selectedIndexIds"]=json!([ID,ID]);assert!(Catalog::parse(&v).is_err());
        let mut op=json!({"commandId":GEN,"indexId":ID,"kind":"Create","status":"Running","startedUtc":"2026-11-26T00:00:00Z","resourcesSettled":false});
        assert!(Operation::parse(&op).is_ok());op["resourcesSettled"]=json!(true);assert!(Operation::parse(&op).is_err());
    }
}
