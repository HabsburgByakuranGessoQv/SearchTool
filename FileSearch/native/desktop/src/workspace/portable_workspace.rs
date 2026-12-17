use super::{count, field, report_transfer, require, result_export, Peer, Result, Row};
use serde_json::{json, Value};
use std::{collections::BTreeSet, fs::OpenOptions,  os::windows::fs::{MetadataExt, OpenOptionsExt},
    path::Path, sync::{Arc,atomic::AtomicBool}};

#[path="portable_columns.rs"]
pub(crate) mod columns;
#[path="portable_save.rs"]
pub(crate) mod save;

const MAX_SESSIONS: usize = 32;
const MAX_RECORDS: u64 = 1_000_000;
const MAX_PACKAGES: usize = 512;
const PAGE_SIZE: usize = 64;
const MAX_SESSION_BYTES: u64 = 4 * 1024 * 1024;
const MAX_PAGE_BYTES: u64 = 8 * 1024 * 1024;

pub(super) enum Action {
    CheckImport(String,Arc<AtomicBool>),EndImport(String),EndSave(String),Enter(Arc<AtomicBool>), Add(String, String), AddFiltered(String), Remove(String), Save(bool), Open(String,Arc<AtomicBool>), Select(String,Position,Arc<AtomicBool>),
    Toggle(String,Position), Active(String,i32,Position), Filter(String,bool,Position,Arc<AtomicBool>), Page(bool,String,bool,Position,Arc<AtomicBool>), Close, Back, Copy(Option<String>, String, String, Arc<AtomicBool>), Import(String, Arc<AtomicBool>), Review,
}

#[derive(Default)]
pub(super) struct Workspace {
    draft: Vec<DraftJob>,
    save_id: Option<(String,bool)>,
    import_id: Option<(String,u64,String)>,
    entries: Vec<Entry>,
    lease: Option<String>,
    pending_close: Option<String>,
    view: Option<View>,
    page: Option<Page>,
    remembered: std::collections::BTreeMap<usize,Navigation>,
}

struct DraftJob { id:String, started:String, view:Option<FrozenView> }
pub(super) struct FrozenView { pub query:Value, pub expected_count:u64 }
struct Entry { id: String, stamp: Value, problem: String }
struct View { saved: String, sessions: Vec<Session> }
struct Session { format:u64, history:bool, id: String, started: String, caption: String, count: u64, kind: String, annotation_boundary: Option<u64> }
struct SavedItem { cells:Vec<String>, details:String, sequence:u64, id:String, display:String, annotation:Option<super::result_annotations::Entry> }
pub(super) type Position=(f32,f32,bool);
#[derive(Default,Clone)]
struct Navigation {
    vertical:f32,
    filter:Option<String>, history:bool, cursors:Vec<(u64,u64)>, partial:bool,
    active:Option<(String,u64)>,anchor:Option<u64>,
    layout:columns::Layout,selected:BTreeSet<(String,u64)>,notice:String,
}
impl Navigation {
    fn gesture(&mut self,visible:&[Version],index:usize,mode:i32)->Result<bool>{
        require(index<visible.len() && (0..=5).contains(&mode),"所选结果已变化")?;
        let target=&visible[index];
        let anchor=self.anchor.and_then(|n|visible.iter().position(|v|v.1==n)).unwrap_or(index);
        let range=match mode{2|3=>anchor.min(index)..anchor.max(index)+1,4=>0..visible.len(),_=>index..index+1};
        self.active=Some(target.clone());
        if mode==5{return Ok(false);}
        if !matches!(mode,2|3) || self.anchor.is_none(){self.anchor=Some(target.1);}
        if mode==1 && self.selected.remove(target){return Ok(false);}
        if matches!(mode,0|2){for v in visible {self.selected.remove(v);}}
        let mut refused=false;
        for v in &visible[range]{
            if self.selected.contains(v){continue;}
            if self.selected.len()>=4096{refused=true;continue;}
            self.selected.insert(v.clone());
        }
        Ok(refused)
    }
    fn published(&mut self,items:&[SavedItem]){
        self.anchor=None;
        if self.active.is_none(){
            self.active=items.iter().map(|row|(row.id.clone(),row.sequence)).find(|key|self.selected.contains(key));
        }
    }
    fn anchor(&mut self,after:u64){
        self.partial=after!=0;
        self.cursors=vec![(0,0)];
        if self.partial{self.cursors.push((after,0));}
    }
    fn move_page(&mut self,forward:bool,cursor:(u64,u64),text:String,history:bool)->Result<()>{
        require(text.encode_utf16().count()<=1024 && !text.contains(char::from(0)),"位置筛选不能超过 1024 个字符或包含空字符。")?;
        if forward {
            self.cursors.push(cursor);
            if self.cursors.len()>33 {self.cursors.remove(0);}
        }else{
            require(self.cursors.len()>1,"没有上一页")?;
            self.cursors.pop();
        }
        let filter=(!text.is_empty()).then_some(text);
        if self.filter!=filter || self.history!=history {
            // Prior counts apply only to the previous query. Keep cursor identities.
            for (_,seen) in &mut self.cursors{*seen=0;}
            self.filter=filter;
            self.history=history;
            self.partial=cursor.0!=0;
        }
        if cursor.0==0{self.partial=false;}
        Ok(())
    }
}
struct Scope { rules:columns::Rules, sort:String, descending:bool, records:u64, marks:Value, issue_group:Option<String> }
fn can_reuse(request:&Value)->bool{
    request["resultScope"].is_null() && request["isRuleTrial"]!=true &&
        request["roots"].as_array().is_some_and(|roots|!roots.is_empty())
}
fn describe_conditions(request:&Value)->String{
    let text=crate::task_conditions::describe(request).unwrap_or_else(|error|format!("保存条件暂无法显示：{error}"));
    crate::task_conditions::preview_prefix(text,"（界面仅显示前部，完整条件仍在保存包内。）")
}
fn saved_scope(kind:&str,query:&Value)->String{
    match kind{
        "All"=>match query["view"].as_str(){
            Some("Found")=>"全部已找到",Some("Undetermined")=>"全部待确认",Some("Issues")=>"全部有问题项目",_=>"全部结果"
        }.into(),
        "Filtered"=>{
            let labels=["读取不完整","无法读取","未检查","其他问题","无法访问","文件或位置不存在","不支持的格式","无法读取（原因未知）"];
            match crate::issue_groups::NAMES.iter().position(|g|query["issueGroup"]==*g){
                Some(i)=>format!("筛选后结果（{}）",labels[i]),None=>"筛选后结果".into()
            }
        }
        "Selected"=>"已选项目".into(),
        _=>"保存范围无法确认".into(),
    }
}
struct Page { conditions:String, saved_scope:String, index: usize, job: Value, boundary: u64, nav:Navigation, scope:Scope, next: Option<u64>, items: Vec<SavedItem> }

impl Session {
    fn local_start(&self,pattern:&str)->String {
        time(&self.started).map(|t|t.with_timezone(&chrono::Local).format(pattern).to_string())
            .unwrap_or_else(|_|self.started.clone())
    }
}

impl Page {
    fn description(&self,session:&Session)->(String,String) {
        use crate::grouped_count;
        let markers=match session.annotation_boundary {
            Some(n)=>format!("标记快照边界 {n}，仅对应保存的原观察。"),
            None=>"本包未保存标记，不能视为未标记。".into(),
        };
        let sort=match self.scope.sort.as_str(){
            "path"=>"原文件路径","name"=>"名称","type"=>"类型","count"=>"命中次数","size"=>"大小",
            "modified"=>"修改时间","created"=>"创建时间","accessed"=>"访问时间",_=>"保存序号",
        };
        let direction=if self.scope.descending {"降序"} else {"升序"};
        let summary=format!("原任务开始于 {}；保存范围：{}，{} 项，连同历史或依据共 {} 条。 {markers}\n按保存时的{sort}{direction}翻页，每页最多 {PAGE_SIZE} 条；未知次数和日期保留原排序规则。位置筛选只作用于已保存范围。",
            session.local_start("%Y-%m-%d %H:%M"),self.saved_scope,grouped_count(session.count),grouped_count(self.scope.records));
        let stored=if self.nav.history {self.scope.records} else {session.count};
        let mut status=format!("本页 {} 条，所选显示范围保存了 {} 条。已选 {} 项。",self.items.len(),
            grouped_count(stored),grouped_count(self.nav.selected.len() as u64));
        if self.nav.filter.is_some(){status.push_str(" 已筛选保存位置，未把保存总数当作筛选总数。");}
        status.push_str(" 不检查原文件现在是否变化。前页最多记住32页；会话切换保留本窗口已确认的筛选、页位和选择，不写回保存包。");
        if !self.nav.notice.is_empty(){status.push(' ');status.push_str(&self.nav.notice);}
        (summary,status)
    }
}

pub(super) struct Display {
    pub page_status:String, pub opened:String, pub conditions:String, pub reuse:bool, pub draft: Vec<Row>, pub entries: Vec<Row>, pub sessions: Vec<Row>, pub items: Vec<(String,bool,Vec<String>)>, pub columns:Vec<(usize,String,columns::Width)>, pub offset:f32, pub vertical:f32,pub expanded:bool,
    pub details:String, pub filter:String, pub history:bool, pub active:String, pub reading: bool, pub previous: bool, pub next: bool, pub summary: String, pub has_annotations: bool,
}

use super::new_guid as new_id;

fn valid_id(id: &str) -> bool {
    !id.trim().is_empty() && id.encode_utf16().count() <= 256 && !id.contains('\0')
}

pub(super) fn saved_id(id: &str) -> bool {
    id.len() == 32 && id.bytes().all(|ch| matches!(ch, b'0'..=b'9' | b'a'..=b'f')) && id.bytes().any(|ch| ch != b'0')
}

fn time(value: &str) -> Result<chrono::DateTime<chrono::FixedOffset>> {
    require(value.len() <= 64, "无效的任务开始时间")?;
    use chrono::Datelike;
    let date=chrono::DateTime::parse_from_rfc3339(value)?;
    let utc=date.naive_utc();
    // Match DateTimeOffset: non-default, minute offsets within ±14 hours and 100 ns ticks.
    let minimum=chrono::NaiveDate::from_ymd_opt(1,1,1).unwrap().and_hms_opt(0,0,0).unwrap();
    require((1..=9999).contains(&date.year()) && utc>minimum && utc.year()<=9999 &&
        date.offset().local_minus_utc().abs()<=14*3600 && date.timestamp_subsec_nanos()<1_000_000_000 &&
        date.timestamp_subsec_nanos()%100==0,"工作区时间无效")?;
    Ok(date)
}

fn row(key: &str, name: impl Into<slint::SharedString>, detail: impl Into<slint::SharedString>, badge: &str) -> Row {
    Row { key: key.into(), name: name.into(), detail: detail.into(), badge: badge.into() }
}

fn close_lease(peer:&mut Peer,slot:&mut Option<String>)->Result<()>{
    release_view(slot,|id|peer.call("portableViewClose",json!({"viewId":id})))
}

fn release_view(slot:&mut Option<String>,close:impl FnOnce(&str)->Result<Value>)->Result<()>{
    if let Some(id)=slot.as_deref(){
        let reply=close(id)?;
        require(reply["viewId"]==id && reply["closed"].is_boolean(),"只读视图关闭回执无效")?;
        *slot=None;
    }
    Ok(())
}

impl Workspace {
    pub fn add(&mut self, id: String, started: String, view:Option<FrozenView>) -> Result<()> {
        require(self.save_id.is_none(),"请先核对上次保存。")?;
        require(valid_id(&id), "无效的原任务标识")?;
        time(&started)?;
        if let Some(existing)=self.draft.iter().find(|job|job.id==id){
            require(existing.view.is_none()&&view.is_none(),"同一任务已在工作区草稿，请先移除原范围")?;
            return Ok(());
        }
        require(self.draft.len() < MAX_SESSIONS, "一个工作区最多 32 个任务")?;
        self.draft.push(DraftJob{id,started,view});
        self.save_id = None;
        Ok(())
    }

    pub fn remove(&mut self, id: &str)->Result<()> {
        require(self.save_id.is_none(),"请先核对上次保存。")?;
        self.draft.retain(|job| job.id != id);
        Ok(())
    }

    pub fn refresh(&mut self, peer: &mut Peer) -> Result<()> {
        self.refresh_with_cancel(peer,&AtomicBool::new(false))
    }
    pub fn refresh_with_cancel(&mut self,peer:&mut Peer,cancel:&AtomicBool)->Result<()> {
        let reply = peer.workspace_read("portableList", json!({}),cancel)?;
        check_read(cancel)?;
        let entries = reply["entries"].as_array().ok_or("工作区目录回执无效")?;
        require(entries.len() <= MAX_PACKAGES, "工作区目录超过容量")?;
        let mut seen = BTreeSet::new();
        let mut checked = Vec::with_capacity(entries.len());
        for entry in entries {
            let id = field(entry, "id")?;
            require(saved_id(id) && seen.insert(id), "工作区标识无效或重复")?;
            let stamp = &entry["stamp"];
            let problem = entry["problem"].as_str().unwrap_or("");
            if stamp.is_null() {
                require(!problem.is_empty() && problem.len() <= 1024, "工作区读取状态无效")?;
            } else {
                require(problem.is_empty() && count(stamp, "bytes")? <= report_transfer::LIMIT && count(stamp, "bytes")? > 0 &&
                    count(stamp, "volume")? <= u32::MAX as u64 && count(stamp, "identity").is_ok() && count(stamp, "lastWriteTime").is_ok(),
                    "工作区文件身份无效")?;
            }
            checked.push(Entry { id: id.into(), stamp: stamp.clone(), problem: problem.into() });
        }
        checked.sort_by_key(|entry| std::cmp::Reverse(entry.stamp["lastWriteTime"].as_u64()));
        self.entries = checked;
        Ok(())
    }

    pub fn save(&mut self, peer: &mut Peer, include_annotations:bool) -> Result<Value> {
        require(!self.draft.is_empty(), "请先选择要保存的已完成任务")?;
        require(include_annotations||self.draft.iter().all(|job|job.view.is_none()),"标记筛选范围必须同时保存处理标记与备注")?;
        let reconcile=self.save_id.is_some();
        let id = match &self.save_id {
            Some((id,include)) => {
                require(*include==include_annotations,"请使用上次的标记保存选项重试原工作区")?;
                id.clone()
            }
            None => { let id = new_id()?; self.save_id = Some((id.clone(),include_annotations)); id }
        };
        let jobs: Vec<_> = self.draft.iter().map(|job|{
            let mut record=json!({"jobId":job.id,"started":job.started});
            if let Some(view)=&job.view{record["view"]=json!({"query":view.query,"expectedCount":view.expected_count});}
            record
        }).collect();
        let reply = if reconcile {
            peer.call("portableImportReceipt",json!({"id":id,"stamp":null}))?
        }else{match peer.call("portableCreateAll", json!({"operationId":id,"jobs":jobs,"includeAnnotations":include_annotations})) {
            Ok(reply) => reply,
            Err(error) => match peer.call("portableImportReceipt", json!({"id":id,"stamp":null})) {
                Ok(reply) => reply,
                Err(_) => return Err(format!("保存未确认（工作区 {id}）：{error}").into()),
            },
        }};
        let (active, sessions) = summaries(&reply, &id, &Value::Null)?;
        require(reply["integrity"]["header"]["kind"] == "Workspace" && self.draft[0].id == active &&
            sessions.len() == self.draft.len(), "工作区保存回执与原任务不一致")?;
        for ((session,job),wire) in sessions.iter().zip(&self.draft).zip(reply["sessions"].as_array().unwrap()){
            require(session.id==job.id&&time(&session.started)?==time(&job.started)?&&wire["includesHistory"]==false&&
                session.annotation_boundary.is_some()==include_annotations,"工作区原任务或标记载荷身份已变化")?;
            if let Some(view)=&job.view{
                require(session.kind=="Filtered"&&session.count==view.expected_count&&
                    session.annotation_boundary==view.query["annotationFilter"]["boundary"].as_u64(),"工作区保存范围与标记视图不一致")?;
            }else{require(session.kind=="All","工作区保存范围与原任务不一致")?;}
        }
        self.draft.clear();
        self.save_id = None;
        Ok(reply)
    }

    pub fn import(&mut self, peer: &mut Peer, root: &Path, policy: &super::Policy, path: &str, stop: &AtomicBool) -> Result<Value> {
        use super::{package_entry::safe_relative,profile_copy::DirectoryBinding,workspace_upload};
        require(self.import_id.is_none(),"请先核对上次导入。")?;
        let source = Path::new(path);
        let name = source.file_name().and_then(|name|name.to_str()).ok_or("请选择本机工作区文件")?;
        require(safe_relative(name) && source.extension().and_then(|v|v.to_str()).is_some_and(|v|v.eq_ignore_ascii_case("fsw")), "请选择 .fsw 工作区文件")?;
        let parent = DirectoryBinding::open(source.parent().ok_or("工作区文件目录无效")?)?;
        if policy.preview() { policy.check_local(&parent.path)?; }
        else { require(parent.path==root.join("exports") || parent.path==root.join("imports"),"开发版仅允许专用导入或导出目录")?; }
        require(parent.path.join(name)==source && source.canonicalize()?.to_str().and_then(|p|p.strip_prefix(r"\\?\")).is_some_and(|p|Path::new(p)==source),
            "工作区文件路径身份无效")?;
        let mut input = OpenOptions::new().read(true).share_mode(1).custom_flags(0x0020_0000).open(source)?;
        let metadata = input.metadata()?;
        let length = metadata.len();
        require(metadata.is_file() && metadata.file_attributes() & (0x400|0x1000|0x00400000) == 0 && (1..=report_transfer::LIMIT).contains(&length),
            "工作区文件不可读取或超过 1 GiB")?;
        let operation=new_id()?;
        let mut submitted=None;
        let result=workspace_upload::send(peer,&operation,&mut input,length,stop,&mut submitted);
        let Some(seal)=submitted else{
            return match result {Err(e)=>Err(e),Ok(_)=>Err("未确认完整上传。".into())};
        };
        self.import_id=Some((operation.clone(),length,seal));
        match result {
            Ok(saved)=>self.accept_import(saved).map_err(|error|
                format!("导入回执未确认，请先核对原标识：{operation}。不会自动重复导入。{error}").into()),
            Err(_) if stop.load(std::sync::atomic::Ordering::Acquire)=>Err(format!(
                "已取消等待，导入结果未确认，请先核对原标识：{operation}。不会自动重复导入。").into()),
            Err(error)=>{
                // Only the explicit recovery action may resolve an ambiguous submission.
                if error.is::<workspace_upload::Rejected>() {
                    let _=super::evidence(root,"workspace-import-rejected",&json!({"reason":error.to_string(),"operationId":operation}));
                }
                Err(format!("导入结果未确认，请先核对原标识：{operation}。取消或丢失回复不能证明未保存，不会自动重复导入。{error}").into())
            },
        }
    }

    fn accept_import(&mut self,saved:Value)->Result<Value>{
        let (id,length,seal)=self.import_id.as_ref().ok_or("没有待核对的导入。")?;
        summaries(&saved,id,&Value::Null)?;
        require(count(&saved["integrity"],"bytes")?==*length &&
            field(&saved["integrity"],"sha256")?.eq_ignore_ascii_case(seal),
            "工作区导入回执与原文件长度或摘要不一致。")?;
        self.import_id=None;
        Ok(saved)
    }
    pub fn reconcile_import(&mut self,peer:&mut Peer,id:&str,cancel:&AtomicBool)->Result<Value>{
        require(self.pending_import()==id && !id.is_empty(),"导入标识已变化。")?;
        peer.workspace_read("portableImportReceipt",json!({"id":id,"stamp":null}),cancel)
            .and_then(|saved|{
                require(!saved.is_null(),"尚未取得保存回执。")?;
                self.accept_import(saved)
            })
            .map_err(|error|format!("暂未确认导入，后台仍可能提交，请稍后按原标识核对：{id}。{error}").into())
    }
    pub fn pending_import(&self)->&str{self.import_id.as_ref().map_or("",|p|p.0.as_str())}
    pub fn pending_save(&self)->&str{self.save_id.as_ref().map_or("",|p|p.0.as_str())}
    pub fn end_import(&mut self,id:&str)->Result<()>{
        require(!id.is_empty() && self.pending_import()==id,"导入标识已变化。")?;
        self.import_id=None;Ok(())
    }
    pub fn end_save(&mut self,id:&str)->Result<()>{
        require(!id.is_empty() && self.pending_save()==id,"保存标识已变化。")?;
        self.save_id=None;Ok(())
    }

    fn selection(&self, id: &str) -> Result<Value> {
        let entry = self.entries.iter().find(|entry| entry.id == id).ok_or("请刷新已保存的工作区")?;
        require(!entry.stamp.is_null(), "工作区不可读取，请核对文件后刷新")?;
        Ok(json!({"id":id,"stamp":entry.stamp}))
    }

    pub fn open(&mut self, peer: &mut Peer, id: &str,cancel:&AtomicBool) -> Result<()> {
        self.open_checked(peer,id,None,cancel)
    }

    pub fn show_imported(&mut self,peer:&mut Peer,saved:&Value,cancel:&AtomicBool)->Result<(String,Option<Value>)>{
        let id=field(saved,"id")?;
        match check_read(cancel).and_then(|_|self.refresh_with_cancel(peer,cancel))
            .and_then(|_|self.open_checked(peer,id,Some(saved),cancel)){
            Ok(())=>Ok((format!("导入已保存并以只读视图打开：{} 个会话、{} 项结果。标识：{id}",
                count(&saved["integrity"],"sessions")?,count(&saved["integrity"],"includedResults")?),self.proof())),
            // A failed import view may leave the previous package open. Never attribute it to this import.
            Err(error)=>Ok((format!("导入已经保存，标识：{id}；此次打开未完成，可从目录重新打开。{error}"),None)),
        }
    }

    fn open_checked(&mut self,peer:&mut Peer,id:&str,expected:Option<&Value>,cancel:&AtomicBool)->Result<()>{
        let selection = self.selection(id)?;
        // Keep the current page and session positions until the replacement is ready.
        close_lease(peer,&mut self.pending_close)?;
        let lease = new_id()?;
        self.pending_close = Some(lease.clone());
        let opened = (|| -> Result<(View, Page)> {
            let reply = peer.workspace_read("portableViewOpen", json!({"viewId":lease,"selection":selection,"includeSearchCaptions":true}),cancel)?;
            require(reply["viewId"] == lease && reply["idleSeconds"] == 1800 && reply["searchCaptions"].is_object(), "只读视图身份无效")?;
            let (active, mut sessions) = summaries(&reply["saved"], id, &reply["searchCaptions"])?;
            prepare_session_rows(&mut sessions,&reply["saved"]["integrity"]["header"])?;
            if let Some(saved)=expected {
                require(saved["integrity"]==reply["saved"]["integrity"],"目录中的工作区与导入回执不一致")?;
            }
            let index = sessions.iter().position(|session| session.id == active).ok_or("工作区当前任务无效")?;
            let page = read_session(peer, &lease, index, &sessions[index],None,cancel)?;
            check_read(cancel)?;
            Ok((View { saved: id.into(), sessions }, page))
        })();
        match opened {
            Ok((view, page)) => {
                std::mem::swap(&mut self.lease,&mut self.pending_close);
                self.view=Some(view);
                self.page=Some(page);
                self.remembered.clear();
                close_lease(peer,&mut self.pending_close)
                    .map_err(|error|format!("已打开新保存包，原视图关闭尚未确认：{error}").into())
            }
            Err(error) => match close_lease(peer,&mut self.pending_close) {
                Ok(()) => Err(error),
                Err(cleanup) => Err(format!("{error}；视图关闭尚未确认：{cleanup}").into()),
            },
        }
    }

    pub fn close(&mut self, peer: &mut Peer) -> Result<()> {
        close_lease(peer,&mut self.pending_close)?;
        close_lease(peer,&mut self.lease)?;
        self.view = None;
        self.page = None;
        self.remembered.clear();
        Ok(())
    }

    pub fn remember(&mut self,(x,y,expanded):Position){
        if let Some(p)=self.page.as_mut(){
            p.nav.layout.offset=(-x).clamp(0.,10000000.);
            p.nav.vertical=(-y).clamp(0.,2048.);
            p.nav.layout.details=expanded;
        }
    }

    pub fn select(&mut self, peer: &mut Peer, id: &str,cancel:&AtomicBool) -> Result<()> {
        let lease = self.lease.as_deref().ok_or("请打开工作区")?;
        let view = self.view.as_ref().ok_or("请打开工作区")?;
        let index = view.sessions.iter().position(|session| session.id == id).ok_or("任务不在此工作区")?;
        if self.page.as_ref().is_some_and(|page| page.index == index) { return Ok(()); }
        let replacement=read_session(peer, lease, index, &view.sessions[index],self.remembered.get(&index),cancel)?;
        check_read(cancel)?;
        self.remembered.remove(&index);
        if let Some(old)=self.page.replace(replacement){self.remembered.insert(old.index,old.nav);}
        Ok(())
    }

    pub fn filter(&mut self,peer:&mut Peer,text:String,history:bool,cancel:&AtomicBool)->Result<()>{
        require(text.encode_utf16().count()<=1024 && !text.contains(char::from(0)),"位置筛选不能超过 1024 个字符或包含空字符。")?;
        let lease=self.lease.as_deref().ok_or("请打开工作区")?;
        let view=self.view.as_ref().ok_or("请打开工作区")?;
        let page=self.page.as_mut().ok_or("请打开工作区任务")?;
        let mut nav=Navigation{layout:page.nav.layout.clone(),selected:page.nav.selected.clone(),notice:page.nav.notice.clone(),filter:(!text.is_empty()).then_some(text),history,cursors:vec![(0,0)],..Default::default()};
        let (items,next,_)=read_page(peer,lease,&view.sessions[page.index],page.boundary,&page.scope,&nav,None,cancel)?;
        check_read(cancel)?;
        nav.published(&items);
        page.nav=nav;page.items=items;page.next=next;
        Ok(())
    }

    pub fn gesture(&mut self,key:&str,mode:i32)->Result<String>{
        let page=self.page.as_mut().ok_or("请打开工作区任务")?;
        let index=page.items.iter().position(|row|row.sequence.to_string()==key).ok_or("所选结果已变化")?;
        let versions=page.items.iter().map(|row|(row.id.clone(),row.sequence)).collect::<Vec<_>>();
        Ok(if page.nav.gesture(&versions,index,mode)?{"只读窗口最多临时选择 4096 条记录，超出部分未增加。".into()}else{String::new()})
    }

    pub fn page(&mut self, peer: &mut Peer, forward: bool,text:String,history:bool,cancel:&AtomicBool) -> Result<()> {
        let lease = self.lease.as_deref().ok_or("请打开工作区")?;
        let view = self.view.as_ref().ok_or("请打开工作区")?;
        let page = self.page.as_mut().ok_or("请打开工作区任务")?;
        let (cursor, seen) = if forward {
            (page.next.ok_or("没有下一页")?,page.nav.cursors.last().unwrap().1 + page.items.len() as u64)
        } else {
            require(page.nav.cursors.len() > 1, "没有上一页")?;
            page.nav.cursors[page.nav.cursors.len() - 2]
        };
        let session = &view.sessions[page.index];
        let mut nav=page.nav.clone();
        nav.move_page(forward,(cursor,seen),text,history)?;
        let (items, next,_)=read_page(peer,lease,session,page.boundary,&page.scope,&nav,None,cancel)?;
        check_read(cancel)?;
        nav.active=None;nav.vertical=0.;nav.published(&items);
        page.nav=nav;
        page.items = items;
        page.next = next;
        Ok(())
    }

    pub fn review(&self) -> Result<super::history_tasks::Review> {
        let view = self.view.as_ref().ok_or("请打开工作区")?;
        let page = self.page.as_ref().ok_or("请打开工作区任务")?;
        require(can_reuse(&page.job["request"]),"该会话使用结果范围、规则试用或缺少具体位置，不能转换成普通查找条件。")?;
        super::history_tasks::Review::workspace(&view.saved, &view.sessions[page.index].id, &page.job)
    }

    pub fn proof(&self) -> Option<Value> {
        let view = self.view.as_ref()?;
        let page = self.page.as_ref()?;
        let session = &view.sessions[page.index];
        let mut result=json!({"savedId":view.saved,"viewId":self.lease,"jobId":session.id,"started":session.started,"boundary":page.boundary,
            "includedCount":session.count,"items":page.items.iter().map(|item|json!({"id":item.id,"path":item.display})).collect::<Vec<_>>() });
        if let Some(boundary)=session.annotation_boundary{
            result["annotationBoundary"]=json!(boundary);
            result["selectionKind"]=json!(session.kind);
            for (wire,item) in result["items"].as_array_mut()?.iter_mut().zip(&page.items){
                let entry=item.annotation.as_ref()?;
                wire["mark"]=entry.mark_wire();wire["revision"]=json!(entry.revision());
            }
        }
        Some(result)
    }

    pub fn copy(&self, peer: &mut Peer, root: &Path, policy: &super::Policy, selected: Option<&str>, folder: &str, name: &str,cancel:&AtomicBool) -> Result<Value> {
        let id=selected.or_else(||self.view.as_ref().map(|view|view.saved.as_str())).ok_or("请选择要另存的工作区")?;
        let selection = self.selection(id)?;
        let bytes = count(&selection["stamp"], "bytes")?;
        check_read(cancel)?;
        let target = result_export::destination(root, policy, folder, name, result_export::Format::Workspace)?;
        result_export::publish(target, cancel, |file, _| {
            peer.workspace_rows("portableCopy", selection, cancel, |mut pipe, request|
                receive_copy(&mut pipe,request,file,bytes))
        })
    }

    pub fn display(&self) -> Display {
        let draft = self.draft.iter().map(|job| row(&job.id, job.started.as_str(),
            if job.view.is_some(){"当前标记筛选"}else{"全部结果"}, "")).collect();
        let entries = self.entries.iter().map(|entry| {
            let stamp = entry.stamp["lastWriteTime"].as_i64().unwrap_or(0);
            let timestamp = chrono::DateTime::from_timestamp(stamp / 10_000_000 - 11_644_473_600, 0)
                .map(|time|time.with_timezone(&chrono::Local).format("%Y-%m-%d %H:%M:%S").to_string()).unwrap_or_default();
            let detail = if entry.stamp.is_null() { entry.problem.clone() } else { format!("{} 字节 · {}", entry.stamp["bytes"], entry.id) };
            row(&entry.id, if entry.stamp.is_null() { entry.id.clone() } else { timestamp }, detail, if entry.stamp.is_null() { "不可读取" } else { "" })
        }).collect();
        let (sessions, items, previous, next, summary, page_status) = match (&self.view, &self.page) {
            (Some(view), Some(page)) => {
                let sessions = view.sessions.iter().enumerate().map(|(i, session)|row(&session.id, session.caption.as_str(),
                    format!("{} · {} 项",session.local_start("%m-%d %H:%M"),crate::grouped_count(session.count)), if i == page.index { "当前" } else { "" })).collect();
                let session=&view.sessions[page.index];
                let items=page.items.iter().map(|item|{
                    (item.sequence.to_string(),page.nav.selected.contains(&(item.id.clone(),item.sequence)),item.cells.clone())
                }).collect();
                let (summary,status)=page.description(session);
                (sessions,items,page.nav.cursors.len()>1,page.next.is_some(),summary,status)
            },
            _ => (Vec::new(), Vec::new(), false, false, format!("已选 {} 个任务",self.draft.len()),String::new()),
        };
        let has_annotations=self.view.as_ref().zip(self.page.as_ref()).is_some_and(|(view,page)|view.sessions[page.index].annotation_boundary.is_some());
        let nav=self.page.as_ref().map(|p|&p.nav);
        let filter=nav.and_then(|n|n.filter.clone()).unwrap_or_default();
        let history=nav.is_some_and(|n|n.history);
        let active=nav.and_then(|n|n.active.as_ref()).map(|a|a.1.to_string()).unwrap_or_default();
        let details=self.page.as_ref().and_then(|page|{
            let (id,seq)=page.nav.active.as_ref()?;
            page.items.iter().find(|item|item.sequence==*seq && item.id==*id).map(|item|item.details.clone())
        }).unwrap_or_default();
        let layout=nav.map(|n|n.layout.clone()).unwrap_or_default();
        Display { page_status, opened:self.view.as_ref().map(|v|v.saved.clone()).unwrap_or_default(),conditions:self.page.as_ref().map(|p|p.conditions.clone()).unwrap_or_default(),
            reuse:self.page.as_ref().is_some_and(|p|can_reuse(&p.job["request"])),vertical:nav.map_or(0.,|n|n.vertical),columns:layout.columns(has_annotations),offset:layout.offset,expanded:layout.details,details, filter, history, active, draft, entries, sessions, items, reading:self.view.is_some(), previous, next, summary,has_annotations }
    }
}

// Called only after summaries has checked that the groups cover each job exactly once.
// Keep receipt order intact during validation. Only the reader uses grouped display order.
fn prepare_session_rows(sessions:&mut [Session],header:&Value)->Result<()> {
    if let Some(groups)=header["searchGroups"].as_array() {
        let mut next=0;
        for group in groups {
            let tasks=group["tasks"].as_array().ok_or("保存包搜索分组无效")?;
            let label=field(group,"label")?;
            for (i,task) in tasks.iter().enumerate() {
                let index=sessions.iter().enumerate().skip(next)
                    .find(|(_,session)|task["jobId"]==session.id).map(|(i,_)|i)
                    .ok_or("搜索分组中的任务无法确认")?;
                sessions.swap(next,index);
                let session=&mut sessions[next];
                session.caption=format!("查找 {}/{} · {} · {label}",i+1,tasks.len(),session.caption);
                next+=1;
            }
        }
        require(next==sessions.len(),"保存包搜索分组不完整")?;
    } else {
        for (i,session) in sessions.iter_mut().enumerate() {
            session.caption=format!("查找 {} · {}",i+1,session.caption);
        }
    }
    Ok(())
}

// The channel signals cancellation to the Host. Drain the final reply before the
// cancellable publisher decides whether the temporary file can be made visible.
pub(super) fn receive_copy(pipe:&mut impl std::io::Read,request:&str,mut file:&std::fs::File,bytes:u64)->Result<Value> {
    let receipt=report_transfer::receive(pipe,request,&mut file,bytes,&AtomicBool::new(false))?;
    require(count(&receipt,"length")?==bytes,"工作区交接文件长度变化")?;
    Ok(json!({"bytes":bytes,"sha256":receipt["sha256"]}))
}

fn check_search_groups(header:&Value, sessions:&[Session])->Result<()> {
    const INVALID:&str="保存包的所选搜索归属、任务身份或范围无法确认。";
    if header["searchGroups"].is_null() { return Ok(()); }
    let groups=header["searchGroups"].as_array().ok_or(INVALID)?;
    require(count(header,"format")? >= 3 && (1..=sessions.len()).contains(&groups.len()),INVALID)?;
    let mut ids=BTreeSet::new();
    let mut jobs=BTreeSet::new();
    for group in groups {
        let id=field(group,"id")?;
        let label=field(group,"label")?;
        let tasks=group["tasks"].as_array().ok_or(INVALID)?;
        require(saved_id(id) && ids.insert(id) && group["selectedSearchesOnly"]==true &&
            !label.trim().is_empty() && label.encode_utf16().count()<=512 && !label.chars().any(char::is_control) &&
            (1..=sessions.len()).contains(&tasks.len()),INVALID)?;
        for task in tasks {
            let job=field(task,"jobId")?;
            let session=sessions.iter().find(|session|session.id==job).ok_or(INVALID)?;
            require(jobs.insert(job) && time(field(task,"started")?)?==time(&session.started)?,INVALID)?;
        }
    }
    require(jobs.len()==sessions.len(),INVALID)
}

fn summaries(value: &Value, id: &str, captions: &Value) -> Result<(String, Vec<Session>)> {
    let header = &value["integrity"]["header"];
    let active = field(header, "activeJobId")?;
    let entries = value["sessions"].as_array().ok_or("工作区会话回执无效")?;
    let records=count(&value["integrity"],"records")?;
    let format=count(header,"format")?;
    time(field(header,"savedAt")?)?;
    // Imported packages keep their original header ID, distinct from the local receipt ID.
    require(saved_id(id) && saved_id(&field(header,"id")?.to_ascii_lowercase()) &&
        (1..=24).contains(&format) &&
        (header["kind"]=="Workspace" || (header["kind"]=="Session" && entries.len()==1)) &&
        records<=MAX_RECORDS && count(&value["integrity"],"includedResults")?<=records,
        "工作区文件头、版本或记录数无效")?;
    require(value["id"] == id && (1..=MAX_SESSIONS).contains(&entries.len()) && count(header,"sessionCount")? == entries.len() as u64 &&
        count(&value["integrity"],"sessions")? == entries.len() as u64 && (1..=report_transfer::LIMIT).contains(&count(&value["integrity"],"bytes")?) &&
        super::package_entry::hex(field(&value["integrity"],"sha256")?), "工作区摘要无效")?;
    let mut seen = BTreeSet::new();
    let mut total = 0;
    let mut sessions = Vec::with_capacity(entries.len());
    for entry in entries {
        let job = field(entry,"jobId")?;
        let started = field(entry,"started")?;
        time(started)?;
        require(entry["includesHistory"].is_boolean(),"工作区任务历史标志无效")?;
        let rows = count(entry,"includedCount")?;
        require(valid_id(job) && seen.insert(job) && rows <= MAX_RECORDS - total, "工作区原任务或结果数无效")?;
        total += rows;
        let caption = if captions.is_null() { started } else { field(captions,job)? };
        require(!caption.is_empty() && caption.len() <= 4096, "工作区任务说明无效")?;
        let kind=field(entry,"selectionKind")?;
        require(matches!(kind,"All"|"Filtered"|"Selected"),"工作区范围类型无效")?;
        let annotation_boundary=annotation_boundary(entry)?;
        require(annotation_boundary.is_none()||count(header,"format")?>=2,"旧工作区声明了不支持的标记载荷")?;
        sessions.push(Session { format, history:entry["includesHistory"]==true, id:job.into(), started:started.into(), caption:caption.into(), count:rows, kind:kind.into(),annotation_boundary });
    }
    require(seen.contains(active) && count(&value["integrity"],"includedResults")? == total, "工作区当前任务或结果总数无法确认")?;
    check_search_groups(header,&sessions)?;
    Ok((active.into(),sessions))
}

fn annotation_boundary(value:&Value)->Result<Option<u64>>{
    if value["annotationBoundary"].is_null(){return Ok(None);}
    Ok(Some(value["annotationBoundary"].as_u64().filter(|n|*n<=i64::MAX as u64).ok_or("工作区标记边界无效")?))
}

fn check_read(cancel:&AtomicBool)->Result<()>{
    require(!cancel.load(std::sync::atomic::Ordering::Acquire),"已取消读取。")
}
fn transfer_json(peer: &mut Peer, command: &str, payload: Value, maximum: u64,cancel:&AtomicBool) -> Result<Value> {
    let mut bytes = Vec::new();
    // Drain the Host receipt even if a late cancellation arrives after the final frame.
    peer.workspace_rows(command,payload,cancel,|mut pipe,request|
        report_transfer::receive(&mut pipe,request,&mut bytes,maximum,&AtomicBool::new(false)))?;
    check_read(cancel)?;
    report_transfer::parse(&bytes)
}

type Version=(String,u64);
fn verify_versions(request:&Value,response:&Value)->Result<BTreeSet<Version>>{
    require(response["jobId"]==request["jobId"] && response["viewId"]==request["viewId"],"所选版本身份不一致")?;
    let mut requested=request["members"].as_array().ok_or("选择请求无效")?.iter();
    let mut present=BTreeSet::new();
    for member in response["members"].as_array().ok_or("选择回执无效")?{
        require(requested.any(|v|v==member),"保存版本未请求、重复或顺序不符")?;
        present.insert((field(member,"itemId")?.to_owned(),count(member,"sequence")?));
    }
    Ok(present)
}

fn restore_versions(peer:&mut Peer,lease:&str,job:&str,boundary:u64,layout:&Value,cancel:&AtomicBool)
    ->Result<(BTreeSet<Version>,Option<Version>,Option<Version>,String)>{
    let key=|v:&Value|->Result<Version>{
        let id=field(v,"itemId")?;
        let sequence=count(v,"sequence")?;
        require(valid_id(id)&&(1..=boundary).contains(&sequence),"选择版本无效")?;
        Ok((id.to_owned(),sequence))
    };
    let values=layout["selected"].as_array().ok_or("选择清单缺失")?;
    require(values.len()<=4096,"选择清单超过容量")?;
    let mut selected=values.iter().map(&key).collect::<Result<BTreeSet<_>>>()?;
    require(selected.len()==values.len(),"选择版本重复")?;
    let optional=|v:&Value|if v.is_null(){Ok(None)}else{key(v).map(Some)};
    let active=optional(&layout["active"])?;
    let first=optional(&layout["pageFirst"])?;
    let mut versions=selected.clone();
    versions.extend(active.iter().chain(first.iter()).cloned());
    if versions.is_empty(){return Ok((selected,None,None,String::new()));}
    let members=versions.iter().map(|(id,n)|json!({"itemId":id,"sequence":n})).collect::<Vec<_>>();
    let request=json!({"viewId":lease,"jobId":job,"members":members});
    require(serde_json::to_vec(&request)?.len()<=512*1024,"选择请求超过容量")?;
    let response=peer.workspace_read("portableViewSelection",request.clone(),cancel)?;
    let present=verify_versions(&request,&response)?;
    selected.retain(|v|present.contains(v));
    let mut notices=Vec::new();
    let missing=values.len()-selected.len();
    if missing!=0{notices.push(format!("布局中有 {} 项选择不在本包快照内，未恢复这些选择。",crate::grouped_count(missing as u64)));}
    if first.as_ref().is_some_and(|v|!present.contains(v)){notices.push("原页首版本未包含在此包中，改从活动版本或首页打开。".into());}
    if active.as_ref().is_some_and(|v|!present.contains(v)){notices.push("原活动版本未包含在此包中，不恢复该活动项。".into());}
    Ok((selected,active.filter(|v|present.contains(v)),first.filter(|v|present.contains(v)),notices.join(" ")))
}

fn session_scope(response:&Value,expected:&Session)->Result<(u64,Scope)> {
    let session=&response["session"];
    let job=&session["job"];
    let query=&session["query"];
    let boundary=count(session,"boundary")?;
    let last=count(job,"lastSequence")?;
    let processed=count(job,"processed")?;
    let started=time(field(job,"started")?)?;
    super::job_control::Phase::parse(job)?;
    require(response["kind"]=="session" && job["id"]==expected.id && started==time(&expected.started)? &&
        valid_id(field(job,"commandId")?) && job["request"].is_object() &&
        (job["finished"].is_null() || time(field(job,"finished")?)? >= started) &&
        query["jobId"]==expected.id && query["boundary"]==boundary && boundary<=last && last<=i64::MAX as u64 &&
        count(session,"includedCount")?==expected.count && expected.count<=processed &&
        processed<=i64::MAX as u64 && count(job,"discovered")?<=i64::MAX as u64 &&
        count(job,"matches")?<=processed && count(job,"issues")?<=processed && count(job,"undetermined")?<=processed &&
        session["includeHistory"]==expected.history && session["selectionKind"]==expected.kind &&
        annotation_boundary(session)?==expected.annotation_boundary,"工作区任务与归档身份不一致")?;
    let records=count(session,"recordCount")?;
    let sort=field(query,"sort")?.to_ascii_lowercase();
    require(matches!(sort.as_str(),"sequence"|"path"|"name"|"type"|"size"|"count"|"modified"|"created"|"accessed") &&
        (expected.count..=MAX_RECORDS).contains(&records) && (boundary!=0 || records==0),
        "工作区排序或历史总量无效")?;
    let filter=&query["annotationFilter"];
    let filtered=expected.kind=="Filtered";
    if !filter.is_null() {
        let marks=filter["marks"].as_array().ok_or("工作区标记清单无效")?;
        let mut seen=BTreeSet::new();
        require(expected.kind!="All" && expected.annotation_boundary.is_some_and(|n|filter["boundary"]==n) &&
            (1..=4).contains(&marks.len()) && marks.iter().all(|m|matches!(m.as_str(),
                Some("None"|"Todo"|"Reviewed"|"Irrelevant")) && seen.insert(m.as_str())),
            "工作区标记筛选与保存边界不符")?;
    }
    // Selected sessions can carry the display filter, but selection spans pages and filters.
    let issue_group=if !query["issueGroup"].is_null() {
        let group=field(query,"issueGroup")?;
        let minimum=if matches!(group,"AccessBlocked"|"SourceMissing"|"UnsupportedFormat"|"UnknownReadFailure"){18}else{16};
        require(expected.kind!="All" && expected.format>=minimum && query["view"]=="Issues" &&
            crate::issue_groups::NAMES.contains(&group),"问题分类与结果范围不一致，请重新选择。")?;
        filtered.then(||group.to_owned())
    }else{None};
    let scope=Scope{rules:columns::Rules::new(&job["request"]),sort,
        descending:query["descending"].as_bool().ok_or("工作区排序方向无效")?,records,
        marks:if filtered {filter["marks"].clone()} else {Value::Null},issue_group};
    Ok((boundary,scope))
}

fn read_session(peer: &mut Peer, lease: &str, index: usize, expected: &Session, remembered:Option<&Navigation>,cancel:&AtomicBool) -> Result<Page> {
    let response = transfer_json(peer,"portableViewSession",json!({"viewId":lease,"jobId":expected.id}),MAX_SESSION_BYTES,cancel)?;
    let session = &response["session"];
    let job = &session["job"];
    let (boundary,scope)=session_scope(&response,expected)?;
    let query=&session["query"];
    let mut nav=remembered.cloned().unwrap_or_else(||Navigation{cursors:vec![(0,0)],..Default::default()});
    let layout=&session["view"];
    let mut first=None;
    if remembered.is_none() && !layout.is_null(){
        match columns::Layout::parse(layout,&expected.id,boundary){
            Err(error)=>nav.notice=format!("保存布局无法使用，已使用默认列。{error}"),
            Ok(presentation)=>{
        nav.layout=presentation;
        match restore_versions(peer,lease,&expected.id,boundary,layout,cancel){
            Ok((selected,active,anchor,notice))=>{
                nav.selected=selected;nav.active=active;first=anchor.or_else(||nav.active.clone());
                nav.notice=notice;
            }
            Err(error)=>nav.notice=format!("所选版本未能核对，本次未恢复选择或原位置：{error}"),
        }
    }
        }
    }
    check_read(cancel)?;
    let (items,next,after)=read_page(peer,lease,expected,boundary,&scope,&nav,first.as_ref().map(|p|p.1),cancel)?;
    if let Some((id,sequence))=first{
        require(items.first().is_some_and(|item|item.id==id && item.sequence==sequence),"已保存的页首版本不一致")?;
        nav.anchor(after);
    }
    nav.published(&items);
    Ok(Page { conditions:describe_conditions(&job["request"]),saved_scope:saved_scope(&expected.kind,query),
        index, job:job.clone(), boundary, nav,scope, next, items })
}

fn read_page(peer:&mut Peer,lease:&str,session:&Session,boundary:u64,scope:&Scope,nav:&Navigation,start:Option<u64>,cancel:&AtomicBool)
    ->Result<(Vec<SavedItem>,Option<u64>,u64)>{
    let after=nav.cursors.last().ok_or("无效页位")?.0;
    let fetch=|peer:&mut Peer,size|transfer_json(peer,"portableViewOrderedRows",json!({
        "sort":scope.sort,"descending":scope.descending,"startAtSequence":start,
        "page":{"viewId":lease,"jobId":session.id,"afterSequence":after,"pageSize":size,
            "includeHistory":nav.history,"filter":nav.filter}}),MAX_PAGE_BYTES,cancel);
    let (reply,size)=match fetch(peer,PAGE_SIZE){
        Ok(reply)=>(reply,PAGE_SIZE),
        Err(error) if error.to_string().contains("分页超出容量")=>(fetch(peer,1)?,1),
        Err(error)=>return Err(error),
    };
    parse_ordered(&reply,lease,session,boundary,scope,nav,start,size)
}

fn record_details(item:&Value,cells:&[String],note:&str)->Result<String>{
    use std::fmt::Write;
    let coverage=match item["coverage"].as_str(){
        Some("Complete")=>"完整",Some("Partial")=>"部分",Some("Unreadable")=>"无法读取",
        Some("NotScanned")=>"尚未检查",Some("Excluded")=>"已排除",Some("Deferred")=>"按需待统计",_=>"无法确认"
    };
    let mut text=format!("{}\n{} · 版本 {}\n保存结论：{}；命中次数：{}\n读取状态：{coverage}\n{}\n{note}\n",
        cells[3],cells[0],cells[11],cells[7],cells[5],item["reason"].as_str().unwrap_or(""));
    if !item["recheckFrom"].is_null(){
        let source=count(item,"recheckFrom")?;
        require(source>0 && source<count(item,"sequence")?,"重查来源版本无效")?;
        writeln!(&mut text,"重查来源版本：{source}")?;
    }
    text.push_str("以下位置来自已保存记录，并未重新读取文件：\n");
    let total=count(item,"locationCount")?;
    let hits=item["locations"].as_array().ok_or("保存位置列表缺失")?;
    require(hits.len() as u64==total.min(200),"保存位置列表不完整")?;
    for hit in hits{
        let offset=count(hit,"offset")?;
        let length=count(hit,"length")?;
        let word=field(hit,"word")?;
        if text.len()<=256000 {
            writeln!(&mut text,"位置 {}，长度 {}：{word}",crate::grouped_count(offset),crate::grouped_count(length))?;
        }
    }
    if total>200{text.push_str("本页详情只显示前 200 个位置。\n");}
    Ok(crate::task_conditions::preview_prefix(text,"（界面只显示前部，完整记录仍在保存包内。）"))
}

fn parse_ordered(reply:&Value,lease:&str,session:&Session,boundary:u64,scope:&Scope,nav:&Navigation,start:Option<u64>,size:usize)
    ->Result<(Vec<SavedItem>,Option<u64>,u64)>{
    use windows::Win32::Globalization::{FindStringOrdinal,FIND_FROMSTART};
    let (cursor,seen)=*nav.cursors.last().ok_or("无效页位")?;
    let after=count(reply,"afterSequence")?;
    let total=if nav.history{scope.records}else{session.count};
    require(reply["viewId"]==lease && reply["jobId"]==session.id && after<=boundary &&
        (start.is_some()||after==cursor) && reply["sort"]==scope.sort && reply["descending"]==scope.descending &&
        reply.get("startAtSequence")==Some(&json!(start)) && reply["includeHistory"]==nav.history &&
        reply.get("filter")==Some(&json!(nav.filter)) && count(reply,"storedCount")?==total,"工作区分页身份无效")?;
    let entries=reply["items"].as_array().ok_or("工作区结果页无效")?;
    let visited=seen+entries.len() as u64;
    let partial=nav.filter.is_some()||nav.partial||(start.is_some()&&after!=0);
    require(entries.len()<=size && visited<=total && (!entries.is_empty() || total==0 || (nav.filter.is_some()&&after==0)),
        "工作区页大小无效")?;
    let mut sequences=BTreeSet::new();
    let mut ids=BTreeSet::new();
    let mut rows=Vec::with_capacity(entries.len());
    let mut previous:Option<(&str,i64,&str,u64)>=None;
    let needle=nav.filter.as_ref().map(|s|s.encode_utf16().collect::<Vec<_>>());
    for entry in entries{
        let item=&entry["item"];
        let id=field(item,"id")?;
        let path=field(item,"path")?;
        let display=field(item,"displayPath")?;
        let sequence=count(item,"sequence")?;
        let role=match field(entry,"role")?{
            "Snapshot" if ids.insert(id)=>"保存结果",
            "History" if nav.history=>"历史记录",
            "Dependency" if nav.history=>"重查依据",
            _=>return Err("工作区结果来源无效".into()),
        };
        require(item["jobId"]==session.id && (1..=boundary).contains(&sequence) && sequence!=after && sequences.insert(sequence)
            && valid_id(id) && !path.trim().is_empty() && !path.contains('\0') && !display.trim().is_empty() && !display.contains('\0'),
            "工作区结果身份无效")?;
        if let Some(term)=&needle{
            let text=display.encode_utf16().collect::<Vec<_>>();
            require(unsafe{FindStringOrdinal(FIND_FROMSTART,&text,term,true)}>=0,"工作区结果不属于位置筛选")?;
        }
        let key=match scope.sort.as_str(){
            "path"|"name"|"type"=>(field(entry,"sortKey")?,0,id,sequence),
            _=>("",entry["sortKey"].as_i64().ok_or("排序键无效")?,id,sequence),
        };
        require((scope.sort!="sequence" || entry["sortKey"]==sequence) &&
            (scope.sort!="path" || key.0==path) &&
            previous.is_none_or(|prev|if scope.descending{prev>key}else{prev<key}),"工作区排序不一致")?;
        previous=Some(key);
        let _status=match field(item,"match")?{
            "Matched"=>"已找到","NotMatched"=>"未找到","Undetermined"=>"待确认",_=>return Err("工作区匹配状态无效".into()),
        };
        let annotation=super::result_annotations::Entry::from_portable(item,&entry["annotation"],session.annotation_boundary)?;
        if let Some(group)=scope.issue_group.as_deref().filter(|_|entry["role"]=="Snapshot"){
            require(entry["issueGroups"].as_array().is_some_and(|groups|groups.iter().any(|g|g==group)),
                "保存结果与问题分类不一致，未替换当前视图。")?;
        }
        if entry["role"]=="Snapshot" && !scope.marks.is_null(){
            let mark=annotation.as_ref().ok_or("缺少筛选标记")?.mark_wire();
            require(scope.marks.as_array().is_some_and(|marks|marks.contains(&mark)),"工作区标记不属于保存的筛选")?;
        }
        let note=match (&annotation,session.annotation_boundary){
            (Some(entry),Some(b))=>entry.description(b),
            _=>"此保存包未包含处理标记与备注，不能据此推断未标记。".to_owned(),
        };
        let cells=scope.rules.cells(item,role,annotation.as_ref())?;
        let details=record_details(item,&cells,&note)?;
        rows.push(SavedItem{cells,details,id:id.into(),sequence,display:display.into(),annotation});
    }
    let last=rows.last().map(|r|r.sequence);
    let next=match reply.get("nextSequence"){
        Some(Value::Null) if visited==total || partial=>None,
        Some(value) if last.is_some() && value.as_u64()==last && visited<total=>last,
        _=>return Err("工作区后续页游标无效".into()),
    };
    Ok((rows,next,after))
}

#[cfg(test)]
fn parse_page(reply:&Value,lease:&str,session:&Session,boundary:u64,after:u64,seen:u64,size:usize)
    ->Result<(Vec<SavedItem>,Option<u64>,u64)>{
    let scope=Scope{rules:Default::default(),sort:"sequence".into(),descending:false,records:session.count,marks:Value::Null,issue_group:None};
    let nav=Navigation{cursors:vec![(after,seen)],..Default::default()};
    parse_ordered(reply,lease,session,boundary,&scope,&nav,None,size)
}

#[cfg(test)]
mod tests {
    #[test]
    #[ignore = "requires isolated HostFrame transfer archives and captured ordered replies"]
    fn host_transfer_archive_replay() -> Result<()> {
        let root=std::env::var_os("SEARCHTOOL_ARCHIVES").ok_or("missing archives")?;
        let file=std::env::var_os("SEARCHTOOL_HOST_ROWS").ok_or("missing replies")?;
        let replies=report_transfer::parse(&std::fs::read(file)?)?;
        let mut jobs=Vec::new();
        let archives=replies.as_array().ok_or("missing archives")?;
        assert_eq!(archives.len(),5);
        for entry in archives {
            let opened=report_transfer::parse(field(entry,"opened")?.as_bytes())?;
            let saved=&opened["saved"];
            let id=field(saved,"id")?;
            assert!(saved_id(id));
            let bytes=std::fs::read(Path::new(&root).join(format!("{id}.fsw")))?;
            let length=bytes.len() as u64;
            let (full,seal)=super::super::workspace_upload::test_archive(&bytes,id)?;
            assert!(full.eq_ignore_ascii_case(field(entry,"sha256")?));
            let mut workspace=Workspace::default();
            workspace.import_id=Some((id.into(),length,seal));
            workspace.accept_import(saved.clone())?;
            let (_,sessions)=summaries(saved,id,&opened["searchCaptions"])?;
            let pages=entry["pages"].as_array().ok_or("missing pages")?;
            assert_eq!(sessions.len(),pages.len());
            for (session,page) in sessions.iter().zip(pages) {
                let metadata=report_transfer::parse(field(page,"session")?.as_bytes())?;
                let rows=report_transfer::parse(field(page,"rows")?.as_bytes())?;
                let (boundary,scope)=session_scope(&metadata,session)?;
                let nav=Navigation{cursors:vec![(0,0)],..Default::default()};
                let (items,next,_)=parse_ordered(&rows,field(&opened,"viewId")?,session,boundary,&scope,&nav,None,PAGE_SIZE)?;
                assert!(next.is_none());
                let ids=items.iter().map(|r|(r.id.as_str(),r.sequence)).collect::<Vec<_>>();
                match session.id.as_str() {
                    "second-pipe" if session.annotation_boundary==Some(1)=>{
                        assert_eq!(ids,[("checked-nonmatch",3)]);
                        assert_eq!(items[0].annotation.as_ref().unwrap().mark_wire(),"Todo");
                    }
                    "second-pipe"=>assert_eq!(ids,[("second-item",2),("checked-nonmatch",3)]),
                    "a"=>assert!(ids.is_empty()),
                    "pipe-source"|"native-pipe"=>assert_eq!(ids,[("item",1)]),
                    _=>panic!("unexpected job"),
                }
                println!("format={} job={} boundary={} rows={ids:?}",session.format,session.id,boundary);
                jobs.push(session.id.clone());
            }
        }
        jobs.sort();
        assert_eq!(jobs,["a","native-pipe","native-pipe","pipe-source","second-pipe","second-pipe"]);
        Ok(())
    }

    #[test]
    fn pending_view_close_keeps_identity_until_acknowledged(){
        let mut pending=Some("new".to_string());
        assert!(release_view(&mut pending,|_|Err("断开".into())).is_err());
        assert!(release_view(&mut pending,|_|Ok(json!({"viewId":"old","closed":true}))).is_err());
        assert_eq!(pending.as_deref(),Some("new"));
        release_view(&mut pending,|id|Ok(json!({"viewId":id,"closed":false}))).unwrap();
        release_view(&mut pending,|_|panic!("重复关闭")).unwrap();
    }
    use super::*;

    #[test]
    fn extended_selection_follows_version_and_preserves_other_pages(){
        let mut nav=Navigation::default();
        let rows=vec![("same".into(),1),("same".into(),3),("other".into(),5)];
        nav.selected.insert(("elsewhere".into(),7));
        nav.gesture(&rows,0,0).unwrap();
        nav.gesture(&rows,2,2).unwrap();
        assert_eq!(nav.selected.len(),4);
        nav.gesture(&rows,1,1).unwrap();
        assert!(!nav.selected.contains(&rows[1]) && nav.selected.contains(&rows[0]));
        nav.gesture(&rows,2,5).unwrap();
        assert_eq!(nav.active.as_ref(),Some(&rows[2]));
        nav.gesture(&rows,2,0).unwrap();
        assert_eq!(nav.selected.len(),2);
        for i in 0..4094{nav.selected.insert((format!("f{i}"),100+i));}
        assert!(nav.gesture(&rows,0,4).unwrap());
        assert_eq!(nav.selected.len(),4096);
        assert!(nav.gesture(&rows,3,0).is_err());
    }
    #[test]
    fn frozen_scope_and_reuse_respect_trial_and_result_boundaries(){
        assert!(can_reuse(&json!({"roots":["X:/归档"]})));
        for request in [json!({"roots":[]}),json!({"roots":["a"],"resultScope":{}}),json!({"roots":["a"],"isRuleTrial":true})]{
            assert!(!can_reuse(&request));
        }
        assert_eq!(saved_scope("All",&json!({"view":"Issues"})),"全部有问题项目");
        assert_eq!(saved_scope("Filtered",&json!({"issueGroup":"SourceMissing"})),"筛选后结果（文件或位置不存在）");
    }
    #[test]
    fn saved_anchor_returns_home_and_keeps_only_32_previous_pages(){
        let mut nav=Navigation::default();
        nav.anchor(23);
        assert_eq!(nav.cursors,[(0,0),(23,0)]);
        assert!(nav.partial);
        nav.move_page(false,(0,0),String::new(),false).unwrap();
        assert!(!nav.partial);
        for n in 1..=40{nav.move_page(true,(n,n),String::new(),false).unwrap();}
        assert_eq!(nav.cursors.len(),33);
        assert_eq!(nav.cursors[0],(8,8));
        nav.move_page(false,(39,39),"报告".into(),true).unwrap();
        assert_eq!(nav.cursors.last(),Some(&(39,0)));
        assert!(nav.history && nav.partial);
        assert_eq!(nav.filter.as_deref(),Some("报告"));
        let saved=nav.cursors.clone();
        assert!(nav.move_page(true,(40,0),"𠀀".repeat(513),false).is_err());
        assert_eq!(nav.cursors,saved);
    }
    #[test]
    fn membership_requires_ordered_subset_and_matching_view(){
        let a=json!({"itemId":"a","sequence":1});
        let b=json!({"itemId":"b","sequence":2});
        let request=json!({"viewId":"view","jobId":"job","members":[a,b]});
        let mut response=request.clone();
        response["members"]=json!([b]);
        assert_eq!(verify_versions(&request,&response).unwrap().len(),1);
        response["members"]=json!([b,a]);assert!(verify_versions(&request,&response).is_err());
        response["members"]=json!([b,b]);assert!(verify_versions(&request,&response).is_err());
        response["members"]=json!([]);response["viewId"]=json!("other");
        assert!(verify_versions(&request,&response).is_err());
    }

    #[test]
    fn reader_groups_identical_captions_and_distinguishes_stored_totals() {
        let started="2026-12-13T00:00:00+08:00";
        let make=|id:&str|Session{format:24,history:true,id:id.into(),started:started.into(),
            caption:"同名条件".into(),count:1234,kind:"Selected".into(),annotation_boundary:Some(9)};
        let mut sessions=vec![make("a"),make("b"),make("c")];
        let task=|id:&str|json!({"jobId":id,"started":started});
        let header=json!({"format":24,"searchGroups":[
            {"id":"1".repeat(32),"label":"甲","selectedSearchesOnly":true,"tasks":[task("c"),task("a")]},
            {"id":"2".repeat(32),"label":"乙","selectedSearchesOnly":true,"tasks":[task("b")]}]});
        check_search_groups(&header,&sessions).unwrap();
        prepare_session_rows(&mut sessions,&header).unwrap();
        assert_eq!(sessions.iter().map(|s|s.id.as_str()).collect::<Vec<_>>(),["c","a","b"]);
        assert_eq!(sessions[1].caption,"查找 2/2 · 同名条件 · 甲");
        assert_eq!(sessions[2].caption,"查找 1/1 · 同名条件 · 乙");
        let mut plain=vec![make("a"),make("b")];
        prepare_session_rows(&mut plain,&json!({})).unwrap();
        assert_eq!(plain[1].caption,"查找 2 · 同名条件");
        let mut page=Page{conditions:String::new(),saved_scope:"已选项目".into(),index:1,
            job:Value::Null,boundary:5000,nav:Navigation::default(),items:vec![],next:None,
            scope:Scope{rules:Default::default(),sort:"path".into(),descending:true,
                records:3456,marks:Value::Null,issue_group:None}};
        let (summary,status)=page.description(&sessions[1]);
        assert!(summary.contains("原文件路径降序") && summary.contains("标记快照边界 9"));
        assert!(status.contains("保存了 1,234 条") && !status.contains("已筛选保存位置"));
        page.nav.filter=Some("未命中".into());
        page.nav.history=true;
        page.nav.notice="未恢复原位置".into();
        let (_,status)=page.description(&sessions[1]);
        assert!(status.contains("本页 0 条") && status.contains("保存了 3,456 条") &&
            status.contains("未把保存总数当作筛选总数") && status.ends_with("未恢复原位置"));
    }

    #[test]
    fn session_scope_separates_frozen_page_from_job_progress_and_selected_marks() {
        let mut expected=Session{format:24,history:true,id:"job".into(),started:"2020-01-01T00:00:00Z".into(),
            caption:String::new(),count:1,kind:"Selected".into(),annotation_boundary:Some(8)};
        let mut wire=json!({"kind":"session","session":{"job":{"id":"job","commandId":"cmd","request":{},
            "started":expected.started,"status":"Completed","processed":5,"discovered":5,"matches":1,
            "issues":0,"undetermined":0,"lastSequence":5},"boundary":3,"includedCount":1,"recordCount":2,
            "includeHistory":true,"selectionKind":"Selected","annotationBoundary":8,
            "query":{"jobId":"job","boundary":3,"sort":"sequence","descending":false,
            "annotationFilter":{"boundary":8,"marks":["Todo"]}}}});
        let (boundary,scope)=session_scope(&wire,&expected).unwrap();
        assert_eq!(boundary,3);
        assert!(scope.marks.is_null());
        for (path,value) in [("/query/jobId",json!("another")),("/query/boundary",json!(4)),
            ("/job/lastSequence",json!(2)),("/includeHistory",json!(false)),("/job/processed",json!(0)),
            ("/query/annotationFilter/boundary",json!(9)),("/query/annotationFilter/marks",json!(["Todo","Todo"])),
            ("/query/annotationFilter/marks",json!(["Unknown"]))] {
            let mut invalid=wire.clone();
            *invalid["session"].pointer_mut(path).unwrap()=value;
            assert!(session_scope(&invalid,&expected).is_err(),"{path}");
        }
        expected.kind="Filtered".into();
        wire["session"]["selectionKind"]=json!("Filtered");
        assert_eq!(session_scope(&wire,&expected).unwrap().1.marks,json!(["Todo"]));
        expected.kind="All".into();
        wire["session"]["selectionKind"]=json!("All");
        assert!(session_scope(&wire,&expected).is_err());
    }

    #[test]
    fn ordered_history_accepts_versions_but_rejects_foreign_filter_or_bad_cursor(){
        let session=Session{format:24,history:true,id:"job".into(),started:"2020-01-01T00:00:00Z".into(),caption:String::new(),count:1,kind:"All".into(),annotation_boundary:None};
        let scope=Scope{rules:Default::default(),sort:"path".into(),descending:true,records:3,marks:Value::Null,issue_group:None};
        let nav=Navigation{history:true,filter:Some("中文A".into()),cursors:vec![(0,0)],..Default::default()};
        let row=|sequence:u64,role:&str|json!({"role":role,"sortKey":"中文a","item":{"locations":[],"locationCount":0,"id":"same","name":"文档","extension":"","size":0,"matchCount":0,"ruleResults":[],"jobId":"job",
            "sequence":sequence,"path":"中文a","displayPath":"中文a","match":"Matched"}});
        let mut reply=json!({"viewId":"view","jobId":"job","afterSequence":0,"storedCount":3,"nextSequence":null,
            "includeHistory":true,"filter":"中文A","sort":"path","descending":true,"startAtSequence":null,
            "items":[row(7,"Snapshot"),row(2,"History")]});
        let valid=|v:&Value|parse_ordered(v,"view",&session,7,&scope,&nav,None,64).is_ok();
        assert!(valid(&reply));
        let grouped=Scope{rules:Default::default(),sort:"path".into(),descending:true,records:3,
            marks:Value::Null,issue_group:Some("SourceMissing".into())};
        let matches=|v:&Value|parse_ordered(v,"view",&session,7,&grouped,&nav,None,64).is_ok();
        assert!(!matches(&reply));
        reply["items"][0]["issueGroups"]=json!(["Unreadable","AccessBlocked"]);
        assert!(!matches(&reply));
        reply["items"][0]["issueGroups"]=json!(["Unreadable","SourceMissing"]);
        assert!(matches(&reply));
        reply["nextSequence"]=json!(7);assert!(!valid(&reply));
        reply["nextSequence"]=Value::Null;
        reply["items"][1]["item"]["displayPath"]=json!("无关");assert!(!valid(&reply));
        reply["items"]=json!([row(2,"History"),row(7,"Snapshot")]);assert!(!valid(&reply));
        reply["items"]=json!([]);assert!(valid(&reply));
        reply["filter"]=Value::Null;assert!(!valid(&reply));
    }

    #[test]
    fn saved_positions_are_bounded_and_never_invent_missing_hits(){
        let mut item=json!({"coverage":"Partial","sequence":3,"recheckFrom":2,"locationCount":201,
            "locations":vec![json!({"offset":12345,"length":2,"word":"正文"});200]});
        let cells=vec![String::new();14];
        let text=record_details(&item,&cells,"未保存").unwrap();
        assert!(text.contains("重查来源版本：2") && text.contains("只显示前 200"));
        assert_eq!(text.matches("位置 12,345，长度 2：正文").count(),200);
        item["locations"].as_array_mut().unwrap().pop();
        assert!(record_details(&item,&cells,"").is_err());
        item["locationCount"]=json!(199);
        item["locations"][0]["word"]=json!("𠀀".repeat(33000));
        assert!(record_details(&item,&cells,"").unwrap().contains("完整记录仍在保存包内"));
    }
    #[test]
    fn byte_limited_short_pages_still_enforce_boundaries_and_final_count() {
        let session=Session{format:24,history:true,id:"job".into(),started:"2020-01-01T00:00:00Z".into(),caption:"查找".into(),count:2,kind:"All".into(),annotation_boundary:None};
        let first=json!({"sort":"sequence","descending":false,"startAtSequence":null,"viewId":"view","jobId":"job","afterSequence":0,"includeHistory":false,"filter":null,"storedCount":2,
            "items":[{"role":"Snapshot","sortKey":3,"item":{"locations":[],"locationCount":0,"id":"first","name":"文档","extension":"","size":0,"matchCount":0,"ruleResults":[],"jobId":"job","sequence":3,"path":"C:\\a.txt","displayPath":"C:\\a.txt","match":"Matched"}}],"nextSequence":3});
        assert_eq!(parse_page(&first,"view",&session,5,0,0,PAGE_SIZE).unwrap().1,Some(3));
        let mut truncated=first.clone(); truncated["nextSequence"]=Value::Null;
        assert!(parse_page(&truncated,"view",&session,5,0,0,PAGE_SIZE).is_err());
        let mut second=truncated;
        second["items"][0]["item"]["sequence"]=json!(5);
        second["items"][0]["sortKey"]=json!(5);
        second["afterSequence"]=json!(3);
        assert!(parse_page(&second,"view",&session,5,3,1,PAGE_SIZE).unwrap().1.is_none());
        second["items"][0]["item"]["jobId"]=json!("other");
        assert!(parse_page(&second,"view",&session,5,3,1,PAGE_SIZE).is_err());
    }
}


#[cfg(test)]
mod pending_tests {
    use super::*;
    #[test]
    fn mismatched_receipt_never_clears_import_and_stale_end_is_ignored()->Result<()>{
        let mut workspace=Workspace::default();
        let id="1".repeat(32);
        let digest="72BDDA8048DB4B2F98E8898D333F5ED5E3ED3CE54AF5BD58839606A9BEBF7D3F".to_owned();
        workspace.import_id=Some((id.clone(),1385,digest.clone()));
        let mut receipt=json!({"id":id,"integrity":{"header":{"activeJobId":"a","sessionCount":1,"format":2,
            "id":"2".repeat(32),"kind":"Session","savedAt":"2026-12-13T00:00:00+08:00"},
            "sessions":1,"records":0,"bytes":1385,"sha256":"018BB675DFFB802F7E4D4AE33EEE48AA62D0A4A3B7F8A294BCF3E3D611331443","includedResults":0},
            "sessions":[{"jobId":"a","started":"2026-12-13T00:00:00+08:00","selectionKind":"Selected","includedCount":0,"includesHistory":false}]});
        assert!(workspace.accept_import(receipt.clone()).is_err());
        assert!(workspace.end_import("different").is_err());
        assert_eq!(workspace.pending_import(),id);
        receipt["integrity"]["sha256"]=json!(digest);
        let group=json!({"id":"3".repeat(32),"label":"归档","selectedSearchesOnly":true,
            "tasks":[{"jobId":"a","started":"2026-12-12T16:00:00Z"}]});
        receipt["integrity"]["header"]["searchGroups"]=json!([group]);
        assert!(workspace.accept_import(receipt.clone()).is_err());
        receipt["integrity"]["header"]["format"]=json!(3);
        for (key,value) in [("/integrity/header/searchGroups/0/tasks/0/started",json!("2026-12-12T16:00:01Z")),
            ("/integrity/header/searchGroups/0/tasks/0/jobId",json!("b")),
            ("/integrity/header/searchGroups/0/selectedSearchesOnly",json!(false)),
            ("/integrity/header/searchGroups/0/label",json!(" ")),("/sessions/0/includesHistory",Value::Null)] {
            let mut invalid=receipt.clone();
            *invalid.pointer_mut(key).unwrap()=value;
            assert!(workspace.accept_import(invalid).is_err());
            assert_eq!(workspace.pending_import(),id);
        }
        workspace.accept_import(receipt)?;
        assert!(workspace.pending_import().is_empty());
        Ok(())
    }
    #[test]
    fn pending_save_keeps_frozen_draft_until_explicit_end()->Result<()>{
        let mut workspace=Workspace::default();
        let t="2026-12-13T00:00:00+08:00";
        workspace.add("a".into(),t.into(),None)?;
        workspace.save_id=Some(("original".into(),true));
        assert!(workspace.add("b".into(),t.into(),None).is_err());
        assert!(workspace.remove("a").is_err());
        assert!(workspace.end_save("stale").is_err());
        assert_eq!(workspace.draft.len(),1);
        workspace.end_save("original")?;
        workspace.remove("a")?;
        assert!(workspace.draft.is_empty());
        Ok(())
    }
}