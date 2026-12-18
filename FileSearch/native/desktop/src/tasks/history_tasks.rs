//! Bounded Host history and explicit frozen-request reuse. Never import
//! or execute a portable file merely by opening it.
use super::{count,field,require,Result,Peer,HistoryRow,job_state,search_scope::{Confirmed,Policy,Scope},profile_copy::DirectoryBinding,
    condition_settings::read_bounded,package_entry::safe_relative,result_export::{self,Format,Output}};
use super::history_caption::{self, Topic};
use base64::{engine::general_purpose::STANDARD,Engine};
use serde_json::{json,Value};
use std::{collections::{BTreeMap,HashSet},path::{Path,PathBuf,Component,Prefix},sync::atomic::AtomicBool};
use std::os::windows::fs::MetadataExt;
const PAGE:usize=50;
const FILE_LIMIT:u64=512*1024;
pub(super) const START_LIMIT:usize=240*1024;
#[derive(Clone,Default)]
pub(super) struct History{cursors:Vec<String>,next:Option<String>,visible:BTreeMap<String,(String,bool,String,Topic)>,revision:u64,search:Option<Search>}
#[derive(Clone)]
struct Search{text:String,mode:i32,terms:Vec<Vec<u16>>}
pub(super) struct View{pub rows:Vec<HistoryRow>,pub previous:bool,pub more:bool,pub number:usize,pub revision:String,pub proof:Value,pub search_status:String}
fn cursor(v:&Value)->Result<String>{
    let s=v.as_str().ok_or("历史分页标记无效")?;
    require(!s.is_empty()&&s.len()<=4096,"历史分页标记无效")?;Ok(s.to_owned())
}
impl History{
    pub fn accepts(&self,id:&str,revision:&str)->Result<&str>{
        require(revision.parse::<u64>().ok()==Some(self.revision),"历史页面已变化，请重新选择")?;
        self.visible.get(id).map(|entry|entry.0.as_str()).ok_or("任务不在当前历史页".into())
    }
    pub fn finished(&self,id:&str,revision:&str)->Result<&str>{
        let started=self.accepts(id,revision)?;
        require(self.visible.get(id).is_some_and(|entry|entry.1),"请选择已完成的任务")?;
        Ok(started)
    }
    pub fn comparison_task(&self, id: &str, revision: &str) -> Result<super::history_comparison::Task> {
        let started = self.accepts(id, revision)?;
        let (_, _, location, topic) = self.visible.get(id).ok_or("任务不在当前历史页")?;
        Ok(super::history_comparison::Task {
            id: id.to_owned(), started: chrono::DateTime::parse_from_rfc3339(started)?, location: location.clone(), topic: topic.text(),
        })
    }
    pub fn read(&mut self,direction:i32,revision:&str,mut fetch:impl FnMut(Value)->Result<Value>)->Result<View>{
        self.read_page(direction,revision,false,|_,request|fetch(request))
    }
    pub fn search(&mut self,text:&str,mode:i32,mut fetch:impl FnMut(&str,Value)->Result<Value>)->Result<View>{
        require((0..=3).contains(&mode),"历史查找范围无效")?;
        let terms=super::history_search::terms(text,mode==2)?;
        let mut next=self.clone();
        next.search=if terms.is_empty(){None}else{Some(Search{text:text.trim().into(),mode,terms})};
        let view=next.read_with(0,"",&mut fetch)?;
        *self=next;Ok(view)
    }
    pub fn read_with(&mut self,direction:i32,revision:&str,fetch:impl FnMut(&str,Value)->Result<Value>)->Result<View>{
        self.read_page(direction,revision,true,fetch)
    }
    fn read_page(&mut self,direction:i32,revision:&str,desktop:bool,mut fetch:impl FnMut(&str,Value)->Result<Value>)->Result<View>{
        require((0..=2).contains(&direction),"历史分页操作无效")?;
        if direction!=0{require(revision.parse::<u64>().ok()==Some(self.revision),"历史页面已变化，请重新选择")?;}
        let requested=match direction{
            0=>None,
            1=>{require(self.cursors.len()<10000,"历史页数超过候选预算，请刷新")?;Some(self.next.clone().ok_or("没有下一页")?)},
            _=>{require(self.cursors.len()>1,"没有上一页")?;Some(self.cursors[self.cursors.len()-2].clone())}
        };
        let mut cursor_to_read=requested.clone();let mut first=None;let mut seen=HashSet::new();let mut ids=HashSet::new();
        let mut examined=0usize;let mut selected=Vec::new();let mut final_next=None;let mut page_budget=0usize;
        let mut missing = 0;
        let mut topics = Vec::new();
        let maximum=if self.search.as_ref().is_some_and(|s|matches!(s.mode,0|3)){10}else{1};
        for _ in 0..maximum {
            let mut request=json!({"cursor":cursor_to_read,"pageSize":PAGE});
            if desktop { request["includeDisplaySummary"]=json!(true); }
            let response=fetch("history",request)?;
            let actual=cursor(&response["cursor"])?;
            require(cursor_to_read.as_ref().is_none_or(|s|s==&actual)&&seen.insert(actual.clone()),"历史分页身份已变化")?;
            if first.is_none(){first=Some(actual.clone());}
            let next=if response["nextCursor"].is_null(){None}else{Some(cursor(&response["nextCursor"])?)};
            require(next.as_ref().is_none_or(|n|n!=&actual&&!seen.contains(n)),"历史后续游标重复")?;
            let jobs=response["items"].as_array().ok_or("历史记录无效")?;
            require(jobs.len()<=PAGE&&(next.is_none()||jobs.len()==PAGE),"历史页大小无效")?;
            examined+=jobs.len();
            for job in jobs {
                let id=field(job,"id")?;let started=field(job,"started")?;let location=field(job,"location")?;
                require(!id.is_empty()&&ids.insert(id.to_owned()),"历史任务身份重复或无效")?;
                let summary = &job["displaySummary"];
                let topic = Topic::projected(summary);
                if desktop && topic.is_none() { missing += 1; }
                let topic = topic.unwrap_or_default();
                let include=if let Some(search)=&self.search {
                    if search.mode==0 {super::history_search::summary(id,location,&search.terms)?}
                    else if search.mode==3 {super::history_search::titled(id,location,&topic.text(),&search.terms)?}
                    else {
                        let details=fetch("status",json!({"jobId":id}))?;
                        require(field(&details,"id")?==id&&field(&details,"started")?==started,"历史条件快照身份不一致")?;
                        super::history_search::saved(id,&details["request"],&search.terms,search.mode==2,&mut page_budget)?
                    }
                }else{true};
                if include {
                    let display = history_caption::location(if topic.head.is_empty() { &Value::Null } else { summary }, location);
                    topics.push((topic, display));
                    let mut original = job.clone();
                    if let Some(fields) = original.as_object_mut() { fields.remove("displaySummary"); }
                    selected.push(original);
                }
            }
            final_next=next.clone();
            if !selected.is_empty()||next.is_none(){break;}
            cursor_to_read=next;
        }
        let actual=first.ok_or("历史页缺失")?;let next=final_next;
        let retained=match direction{0=>&self.cursors[..0],1=>self.cursors.as_slice(),_=>&self.cursors[..self.cursors.len()-1]};
        if direction!=2{require(!retained.contains(&actual),"历史分页循环")?;}
        require(next.as_ref().is_none_or(|n|n!=&actual&&!retained.contains(n)),"历史后续游标重复")?;
        let mut visible=BTreeMap::new();let mut rows=Vec::new();
        let collisions = history_caption::collisions(selected.iter().filter_map(|j| j["id"].as_str()));
        for (job,(topic,(display,location_suffix))) in selected.iter().zip(topics){
            let id=field(job,"id")?;let started=field(job,"started")?;let state=field(job,"status")?;let location=field(job,"location")?;
            let finished=matches!(state,"Completed"|"CompletedWithIssues");
            require(!id.is_empty()&&id.len()<=256&&started.len()<=64&&chrono::DateTime::parse_from_rfc3339(started).is_ok()&&
                matches!(state,"Queued"|"Running"|"Pausing"|"Paused"|"Stopping"|"Stopped"|"Completed"|"CompletedWithIssues"|"Failed"|"RecoveryNeeded")&&
                location.encode_utf16().count()<=512&&visible.insert(id.to_owned(),(started.to_owned(),finished,format!("{display}{location_suffix}"),topic.clone())).is_none(),"历史任务身份无效")?;
            let stamp=chrono::DateTime::parse_from_rfc3339(started)?.with_timezone(&chrono::Local);
            let short_id=history_caption::short(id);
            let collision=collisions.contains(&short_id);
            let time=stamp.format(if collision {"%Y-%m-%d %H:%M:%S"}else{"%Y-%m-%d %H:%M"}).to_string();
            let state_text=if state=="CompletedWithIssues" {"已完成，有待核查项"} else {job_state(state)};
            let counts=format!("已记录 {} 项 · 找到 {}",super::grouped_count(count(job,"processed")?),super::grouped_count(count(job,"matches")?));
            let issues=count(job,"issues")?;
            let mut detail = format!("{}　{location}\n{} · {state_text} · {counts} · 问题 {}",topic.text(),stamp.format("%Y-%m-%d %H:%M:%S"),super::grouped_count(issues));
            if let Some(n)=job["undetermined"].as_u64(){detail.push_str(&format!(" · 待确认 {}",super::grouped_count(n)));}
            if !topic.notes.is_empty() {detail.push_str(&format!(" · {}", topic.notes));}
            detail.push_str(&format!("\n完整编号 {id}"));
            let recover=matches!(state,"Paused"|"Stopped"|"Failed"|"RecoveryNeeded");
            rows.push(HistoryRow{key:id.into(),started:started.into(),name:display.into(),location_suffix:location_suffix.into(),time:time.into(),state_text:state_text.into(),
                topic:topic.head.into(),topic_suffix:topic.suffix.into(),short_id:short_id.into(),collision,
                counts:counts.into(),detail:detail.into(),badge:if finished{"completed".into()}else if recover{"resume".into()}else{"".into()}});
        }
        match direction{0=>{self.cursors.clear();self.cursors.push(actual);},1=>self.cursors.push(actual),_=>{self.cursors.pop();}}
        self.next=next;self.visible=visible;self.revision+=1;
        let mut search_status = if let Some(search) = &self.search {
            let tail = match (rows.is_empty(),self.next.is_some()) {
                (true,true) => "这批记录中没有找到，可继续下一页。",
                (true,false) => "这批记录中没有找到，已查到本次历史末尾。",
                (false,true) => "可继续下一页。",
                (false,false) => "已查到本次历史末尾。",
            };
            let hint = match search.mode {
                3 => "查其他规则名请选择“位置与条件文字”，查完整路径请选择“完整保存位置”。",
                2 => "仅查保存的位置和条件文字，不查原词表或结果正文。",
                1 => "仅查完整包含、排除位置和任务编号。",
                _ => "仅查位置摘要和任务编号。",
            };
            format!("“{}” 本次检查{}项，显示{}项。{tail}刷新可查看新增记录。{hint}",search.text,examined,rows.len())
        } else if rows.is_empty() { "还没有查找记录".into() } else { String::new() };
        if missing > 0 {
            let warning = if self.search.as_ref().is_some_and(|s| s.mode==3) {
                format!("有 {missing} 项标题不可用，仅检查了这些记录的位置摘要和任务编号。可改用“位置与条件文字”。")
            } else { "部分标题不可用，已保留位置和时间。".to_owned() };
            search_status.insert_str(0,&warning);
        }
        Ok(View{rows,previous:self.cursors.len()>1,more:self.next.is_some(),number:self.cursors.len(),revision:self.revision.to_string(),proof:Value::Array(selected),search_status})
    }
}
fn path_list(request:&Value,key:&str)->Result<Vec<PathBuf>>{
    let rows=request[key].as_array().ok_or("冻结位置列表缺失")?;
    require(rows.len()<=256,"冻结位置列表超过限制")?;
    rows.iter().map(|v|{
        let s=v.as_str().ok_or("冻结位置文字无效")?;let p=PathBuf::from(s);
        require(!s.contains(['\0','\r','\n'])&&s.encode_utf16().count()<=32760&&p.is_absolute()&&
            matches!(p.components().next(),Some(Component::Prefix(prefix)) if matches!(prefix.kind(),Prefix::Disk(_)))&&
            p.components().all(|c|!matches!(c,Component::ParentDir)),"冻结位置不是普通本机路径")?;
        Ok(p)
    }).collect()
}
// ScanPathTextContract shares one budget across name and body trees of every rule.
fn check_history_tree(node: &Value, depth: usize, remaining: &mut usize) -> Result<()> {
    if node.is_null() { return Ok(()); }
    require(depth <= 64 && *remaining > 0 && node.is_object(), "规则结构无效或超过限制。")?;
    *remaining -= 1;
    if !node["children"].is_null() {
        for child in node["children"].as_array().ok_or("规则子项无效")? {
            check_history_tree(child, depth + 1, remaining)?;
        }
    }
    Ok(())
}
fn historical_path_text(request: &Value, key: &str) -> Result<String> {
    let rows = request[key].as_array().ok_or("冻结位置列表缺失")?;
    require(rows.len() <= 256, "冻结位置列表超过限制")?;
    let paths = rows.iter().map(|row| row.as_str().ok_or("冻结位置文字无效"))
        .collect::<std::result::Result<Vec<_>, _>>()?;
    Ok(paths.join("\n"))
}
fn no_external_sources(v:&Value,depth:usize)->Result<()>{
    require(depth<=96,"冻结条件嵌套过深")?;
    match v{
        Value::Object(o)=>{
            for (key,value) in o{
                if matches!(key.as_str(),"linkedScan"|"resultScope"|"wordList"|"wordListSource"|"bodyFileListSnapshot"|"reference"|"snapshot"){
                    require(value.is_null(),"冻结条件使用独立来源或结果范围，当前不能安全复用")?;
                }
                no_external_sources(value,depth+1)?;
            }
        },
        Value::Array(a)=>{for value in a{no_external_sources(value,depth+1)?;}},
        _=>{}
    }
    Ok(())
}
pub(super) fn admit_transient_content(content: &Value) -> Result<()> {
    no_external_sources(content, 0)
}
fn admit_shape(request:&Value)->Result<()> {
    require(request.is_object()&&request["isRuleTrial"]!=true&&serde_json::to_vec(request)?.len()<START_LIMIT,"冻结条件无效、过大或属于规则试用")?;
    match super::temporary_sources::Source::in_content(&request["content"])? {
        Some(source) if source.reference_path().is_some() => {
            let mut remaining = request.clone();
            // Only the top-level temporary source can be reselected from a scan form.
            // Linked results, nested sources, and sources in saved rules keep their own admission rules.
            if source.is_hash() {
                remaining["content"]["fileHash"]["reference"] = Value::Null;
                remaining["content"]["fileHash"]["snapshot"] = Value::Null;
            } else {
                remaining["content"]["wordList"] = Value::Null;
                remaining["content"]["wordListSource"] = Value::Null;
            }
            no_external_sources(&remaining, 0)?;
        }
        _ => no_external_sources(request, 0)?,
    }
    let rules=request["selectedRules"].as_array().ok_or("冻结规则列表无效")?;
    require(rules.len()+usize::from(!request["content"].is_null())<=64,"冻结规则根超过容量")
}
fn admit_main_source(request: &Value, root: &Path, policy: &Policy) -> Result<()> {
    if let Some(source) = super::temporary_sources::Source::in_content(&request["content"])? {
        source.check_file(root, policy)?;
    }
    Ok(())
}
pub(super) fn admit(request:&Value,root:&Path,policy:&Policy)->Result<()>{
    admit_shape(request)?;
    admit_main_source(request, root, policy)?;
    let roots=path_list(request,"roots")?;let excluded=path_list(request,"excludedRoots")?;
    require(!roots.is_empty(),"冻结条件没有具体查找位置")?;
    if roots.iter().any(|path|super::package_entry::plain(path).is_ok_and(|info|info.is_file())) {
        return admit_resolved(request,root,policy);
    }
    let recursive=request["includeSubfolders"].as_bool().ok_or("冻结条件缺少子目录设置")?;
    let input=super::search_scope::draft_text(&roots);
    let scope=Scope::from_input_for(root,&input,recursive,policy)?.confirmed(root,policy)?;
    require(scope.roots==roots&&scope.excluded.iter().all(|p|excluded.contains(p)),"冻结条件的路径身份或必要排除范围已变化")?;
    if !policy.preview(){for path in &roots{DirectoryBinding::open(path)?;}}
    Ok(())
}
pub(super) fn admit_resolved(request:&Value,root:&Path,policy:&Policy)->Result<()> {
    admit_shape(request)?;
    admit_main_source(request, root, policy)?;
    let roots=path_list(request,"roots")?;
    let excluded=path_list(request,"excludedRoots")?;
    require(!roots.is_empty(),"动态位置没有查找目标")?;
    if let Policy::Preview{protected}=policy {
        require(protected.iter().all(|path|excluded.contains(path)),"动态位置缺少必要排除范围")?;
    }
    let qa_files=root.join("files");
    for path in roots {
        require(policy.preview()||path.starts_with(&qa_files),"动态位置超出允许范围")?;
        let metadata=super::package_entry::plain(&path)?;
        require(metadata.file_attributes()&(0x1000|0x00400000)==0,"动态位置是离线文件或目录")?;
        let directory=if metadata.is_dir(){path.as_path()}else{path.parent().ok_or("无效的查找文件位置")?};
        if policy.preview(){policy.check_local(directory)?;}else{DirectoryBinding::open(directory)?;}
        require(path.canonicalize()?.to_str().and_then(|s|s.strip_prefix(r"\\?\")).is_some_and(|s|Path::new(s)==path),"动态位置不是规范本机路径")?;
    }
    Ok(())
}

pub(super) fn location_authority(root: &Path, policy: &Policy) -> Result<Value> {
    let (within,protected)=match policy {
        Policy::Qa=>(Some(root.join("files")),vec![]),
        Policy::Preview{protected}=>(None,protected.clone()),
    };
    let exe=std::env::current_exe()?;
    let cached_folder=exe.parent().ok_or("应用目录无效")?;
    let portable_folder=policy.preview().then(|| std::env::var_os("SEARCHTOOL_PORTABLE_FOLDER")).flatten();
    let app_folder=portable_folder.as_deref().map(Path::new).unwrap_or(cached_folder);
    let app_folder=app_folder.to_str().ok_or("应用目录编码无效")?;
    let app_folder=app_folder.strip_prefix(r"\\?\").unwrap_or(app_folder);
    Ok(json!({"within":within,"protectedPaths":protected,"applicationFolder":app_folder,"workingDirectory":std::env::current_dir()?}))
}

pub(super) fn location_payload(request:&Value,definition:&Value,location:&Value,root:&Path,policy:&Policy)->Result<Value>{
    let mut payload = location_authority(root, policy)?;
    payload["request"] = request.clone();
    payload["dynamicLocations"] = definition.clone();
    payload["location"] = location.clone();
    // The resolver validates user paths and adds its protected exclusions itself.
    if let Policy::Preview { protected } = policy {
        if let Some(exclusions) = payload["request"].get_mut("excludedRoots").and_then(Value::as_array_mut) {
            exclusions.retain(|path| !path.as_str().is_some_and(|text| protected.iter().any(|item| item == Path::new(text))));
        }
    }
    Ok(payload)
}

#[derive(Clone, serde::Serialize, serde::Deserialize)]
pub(super) struct LiveLocations {
    definition: Value,
    location: Value,
}
impl LiveLocations {
    pub(super) fn definition(&self)->&Value{&self.definition}
    pub(super) fn add_protection(&self,paths:&mut Vec<PathBuf>){
        paths.extend(self.definition["sources"].as_array().into_iter().flatten().filter_map(Value::as_str).map(PathBuf::from));
        if let Some(path)=self.definition["segmented"]["anchor"].as_str(){paths.push(PathBuf::from(path));}
    }
    pub(super) fn spelling(&self)->Option<&Value>{(!self.location.is_null()).then_some(&self.location)}
    pub(super) fn new(definition: Value, location: Value) -> Self { Self { definition, location } }

    pub(super) fn title(&self) -> String {
        if let Some(roots)=self.location["rootsText"].as_str().filter(|roots|!roots.trim().is_empty()) {
            return format!("动态位置 · {}", roots.lines().next().unwrap_or_default());
        }
        "动态位置 · 开始时展开".into()
    }
    pub(super) fn resolve(&self, mut call:impl FnMut(&str,Value)->Result<Value>, request:Value, root:&Path, policy:&Policy)->Result<Value> {
        admit_shape(&request)?;
        let response=call("resolveDesktopConditionLocations",location_payload(&request,&self.definition,&self.location,root,policy)?)?;
        admit_resolved(&response,root,policy)?;
        let mut unchanged=response.clone();
        let actual=unchanged.as_object_mut().ok_or("动态位置回执无效")?;
        let mut expected=request;
        let expected=expected.as_object_mut().ok_or("动态条件无效")?;
        for key in ["roots","excludedRoots","folderFilter"] { actual.remove(key);expected.remove(key); }
        require(actual==expected,"后台展开改变了无关查找条件")?;
        Ok(response)
    }
}
#[derive(serde::Serialize, serde::Deserialize)]
pub(super) struct LiveForm {
    pub locations: LiveLocations,
    pub scope: Confirmed,
}
struct DesktopSource {
    bytes: Vec<u8>,
    locations: LiveLocations,
    can_use_concrete: bool,
}
enum Origin{History{id:String,started:String},Workspace{saved:String,job:String},File{label:String,desktop:Option<DesktopSource>},CurrentForm(Option<LiveLocations>)}
pub(super) struct Review{origin:Origin,pub request:Value}
pub(super) struct EditableForm {
    pub recursive:bool,
    pub scope: Option<Scope>,
    pub live: Option<LiveForm>,
    pub conditions: super::scan_conditions::Conditions,
    pub body: super::scan_conditions::Body,
    pub match_case: bool,
    pub rules: super::scan_rules::Selection,
}
// Preparing a historical form must not require the original source files to
// still exist. Admission and filesystem checks remain part of starting a scan.
pub(super) struct HistoricalForm {
    pub roots: String,
    pub recursive: bool,
    pub conditions: super::scan_conditions::Conditions,
    pub body: super::scan_conditions::Body,
    pub match_case: bool,
    pub rules: super::scan_rules::Selection,
    pub result_scope: Option<Value>,
    pub transient_content: Option<Value>,
}
fn encode(call: &mut impl FnMut(&str,Value)->Result<Value>, request: &Value) -> Result<Vec<u8>> {
    let encoded=call("encodeScanConditions",request.clone())?;
    decode_bytes(&encoded)
}
fn decode_bytes(encoded:&Value) -> Result<Vec<u8>> {
    let encoded=encoded.as_str().ok_or("后台条件编码回执无效")?;
    require(encoded.len()<=((FILE_LIMIT as usize).div_ceil(3)*4),"条件文件超过512KiB")?;
    let bytes=STANDARD.decode(encoded)?;
    require(!bytes.is_empty()&&bytes.len() as u64<=FILE_LIMIT,"条件文件超过512KiB或为空")?;
    Ok(bytes)
}
pub(super) fn normalize(call: &mut impl FnMut(&str,Value)->Result<Value>, request: &Value) -> Result<Value> {
    let encoded = encode(call, request)?;
    call("decodeScanConditions", json!(STANDARD.encode(encoded)))
}
impl Review{
    pub(super) fn frozen(id:&str,started:&str,request:Value)->Self{
        Self{origin:Origin::History{id:id.into(),started:started.into()},request}
    }
    pub fn history(id:&str,started:&str,status:Value)->Result<Self>{
        require(status["id"]==id&&status["started"]==started&&status["request"].is_object(),"任务开始身份或条件已变化")?;
        Ok(Self::frozen(id,started,status["request"].clone()))
    }
    pub(super) fn prepare_history_display(&self) -> Result<HistoricalForm> {
        require(matches!(self.origin, Origin::History { .. }), "未确认原任务的历史条件")?;
        require(self.request["linkedScan"].is_null(),"链接扫描尚未闭合及统一验收，不能启动或恢复执行。")?;
        // WPF ValidateHistoryRequest checks the original groups before projecting complex content.
        require(self.request["expandCompoundTar"] != true ||
            (self.request["searchArchives"] == true && self.request["resultScope"].is_null()),
            "记录中的压缩包查找条件无效，请重新选择扫描记录。")?;
        for (key, values) in [
            ("target", &["Files", "Folders", "FilesAndFolders"][..]),
            ("nameScope", &["Name", "FullPath"][..]),
            ("ruleRelation", &["Any", "All"][..]),
        ] {
            if let Some(value) = self.request.get(key) {
                require(value.as_str().is_some_and(|v| values.contains(&v)),
                    "记录中的查找选项无效，请重新选择扫描记录。")?;
            }
        }
        let selected = self.request["selectedRules"].as_array().ok_or("冻结规则列表无效")?;
        require(selected.len() + usize::from(!self.request["content"].is_null()) <= 64,
            "最多同时使用64组条件。")?;
        let mut remaining = 16_384;
        check_history_tree(&self.request["content"], 1, &mut remaining)?;
        check_history_tree(&self.request["nameCondition"], 1, &mut remaining)?;
        let mut ids = std::collections::HashSet::new();
        for rule in selected {
            let id = rule["id"].as_str().unwrap_or_default();
            require(!id.trim().is_empty() && id.encode_utf16().count() <= 128 && ids.insert(id),
                "记录中的规则标识无效或重复，请重新选择扫描记录。")?;
            require(rule["condition"].is_object(), "记录中的查找条件不完整，请重新选择扫描记录。")?;
            check_history_tree(&rule["condition"], 1, &mut remaining)?;
            check_history_tree(&rule["nameCondition"], 1, &mut remaining)?;
        }
        let roots = historical_path_text(&self.request, "roots")?;
        let excluded = historical_path_text(&self.request, "excludedRoots")?;
        let recursive = self.request["includeSubfolders"].as_bool().ok_or("冻结条件缺少子目录设置")?;
        let content = &self.request["content"];
        require(content.is_null() || matches!(content["type"].as_str(), Some(
            "Words" | "All" | "Any" | "Not" | "WordList" | "FileHash" | "FuzzyText" |
            "LegacyWordPattern" | "Near" | "LineRange" | "VisualPattern" | "LegacyMatchedRows"
        )), "记录中的正文条件类型无效")?;
        require(content["wordListSource"].is_null() || !content["wordList"].is_null(),
            "记录中的词表来源不完整，请重新选择扫描记录。")?;
        if let Some(words) = content.get("words") {
            require(content["type"]!="Near" || !words.as_array().is_some_and(|v|v.len()>2),
                "记录中的词距条件包含无法显示的额外文字，请重新选择扫描记录。")?;
            require(words.as_array().is_some_and(|items| items.iter().all(Value::is_string)),
                "记录中的正文条件不完整，请重新选择扫描记录。")?;
        }
        let simple = content.is_null() || matches!(content["type"].as_str(), Some("Words" | "Near" | "WordList" | "FileHash"));
        let transient_content = (!simple).then(|| content.clone());
        let mut projection = self.request.clone();
        if !simple { projection["content"] = Value::Null; }
        let (mut conditions, body, match_case) = super::scan_conditions::Conditions::from_request(&projection)?;
        conditions.draft.excluded_locations = excluded;
        let mut rules = super::scan_rules::Selection::from_request(&self.request)?;
        if let Some(content) = &transient_content {
            rules.select_historical_content(content.clone(), match_case)?;
        }
        Ok(HistoricalForm {
            roots, recursive, conditions, body, match_case, rules,
            result_scope: self.request.get("resultScope").filter(|v| !v.is_null()).cloned(), transient_content,
        })
    }
    pub fn workspace(saved:&str,job:&str,status:&Value)->Result<Self>{
        require(status["id"]==job&&status["request"].is_object(),"工作区原任务条件无效")?;
        Ok(Self{origin:Origin::Workspace{saved:saved.into(),job:job.into()},request:status["request"].clone()})
    }
    pub fn title(&self)->String{
        match &self.origin {
            Origin::History{id,started}=>format!("历史查找 · {} · 完整编号 {id}",Topic::frozen(&self.request).label(id,started,false)),
            Origin::Workspace{saved,job}=>format!("工作区 {saved} · 原任务 {job}"),
            Origin::File{label,desktop:Some(_)}=>format!("WPF 条件文件：{label}"),
            Origin::File{label,..}=>format!("条件文件：{label}"),
            Origin::CurrentForm(_)=>"保存当前查找条件".into(),
        }
    }
    pub fn is_file(&self) -> bool { matches!(self.origin, Origin::File { .. }) }
    pub fn can_fill(&self) -> bool { self.is_file() || matches!(self.origin, Origin::Workspace { .. }) }
    pub fn is_current_form(&self) -> bool { matches!(self.origin, Origin::CurrentForm(_)) }
    pub(super) fn with_activity_spelling(self,outer:Option<Value>,peer:&mut Peer,root:&Path,policy:&Policy)->Result<Self>{
        let Some(location)=outer else{return Ok(self)};
        let mut definition=super::dynamic_locations::Draft::default().definition();
        if let Origin::File{desktop:Some(source),..}=&self.origin{
            if let Some(embedded)=source.locations.spelling(){
                require(super::activity_snapshot::location_bytes(embedded)?==super::activity_snapshot::location_bytes(&location)?,
                    "活动条件的位置原文不一致。")?;
                return Ok(self);
            }
            definition=source.locations.definition.clone();
        }
        // Only the shared codec may decide whether spelling needs live expansion.
        let encoded=peer.call("encodeDesktopScanConditions",json!({"request":self.request,"dynamicLocations":definition,"location":location}))?;
        let bytes=decode_bytes(&encoded)?;
        let review=Self::from_bytes(|op,p|peer.call(op,p),root,policy,"活动条件".into(),bytes)?;
        require(review.request==self.request,"活动条件的位置原文改变了查找请求。")?;
        Ok(review)
    }
    pub fn live_locations(&self) -> Option<&LiveLocations> {
        match &self.origin {
            Origin::File{desktop:Some(source),..} if !source.can_use_concrete=>Some(&source.locations),
            Origin::CurrentForm(live)=>live.as_ref(),
            _=>None,
        }
    }
    pub fn details(&self) -> Result<String> {
        let locations=match &self.origin { Origin::File{desktop:Some(source),..}=>Some(&source.locations),_=>self.live_locations() };
        Ok(match locations {
            Some(locations) => serde_json::to_string_pretty(&json!({
                "request": self.request, "location": locations.location, "dynamicLocations": locations.definition,
            }))?,
            _ => serde_json::to_string_pretty(&self.request)?,
        })
    }
    fn empty_template(&self)->bool{
        matches!(self.origin,Origin::File{..}|Origin::CurrentForm(_)) &&
            self.request["roots"].as_array().is_some_and(Vec::is_empty) && self.request["resultScope"].is_null()
    }
    pub fn admission(&self, root:&Path, policy:&Policy) -> Result<()> {
        if self.empty_template() {
            admit_shape(&self.request)?;
            path_list(&self.request,"excludedRoots")?;
            return admit_main_source(&self.request,root,policy);
        }
        if self.live_locations().is_some() {
            admit_shape(&self.request)?;
            return admit_main_source(&self.request, root, policy);
        }
        admit(&self.request,root,policy)
    }
    pub fn capture(mut call: impl FnMut(&str,Value)->Result<Value>, root: &Path, policy: &Policy, request: Value, live:Option<LiveLocations>) -> Result<Self> {
        let request = normalize(&mut call, &request)?;
        let review=Self { origin: Origin::CurrentForm(live), request };
        review.admission(root, policy)?;
        Ok(review)
    }
    pub fn editable(&self, call: impl FnMut(&str,Value)->Result<Value>, root: &Path, policy: &Policy) -> Result<EditableForm> {
        require(self.can_fill(), "请先打开条件文件或审阅工作区任务")?;
        self.form(call, root, policy)
    }

    fn form(&self, mut call: impl FnMut(&str, Value) -> Result<Value>, root: &Path, policy: &Policy) -> Result<EditableForm> {
        self.admission(root, policy)?;
        let (mut conditions, body, match_case) = super::scan_conditions::Conditions::from_request(&self.request)?;
        let roots = path_list(&self.request, "roots")?;
        let excluded = path_list(&self.request, "excludedRoots")?;
        let protected = policy.excluded()?;
        conditions.draft.excluded_locations = super::search_scope::draft_text(&excluded.iter()
            .filter(|path| !protected.contains(path)).cloned().collect::<Vec<_>>());
        let recursive = self.request["includeSubfolders"].as_bool().ok_or("冻结条件缺少子目录设置")?;
        let spelling=match &self.origin{
            Origin::File{desktop:Some(source),..} if source.locations.spelling().is_some()=>Some(&source.locations),
            _=>self.live_locations(),
        };
        let (scope, live, template) = if let Some(locations)=spelling {
            if let Some(text) = locations.location["excludedText"].as_str() {
                conditions.draft.excluded_locations = text.to_owned();
            }
            let template=Confirmed{roots,recursive,excluded};
            (None,Some(LiveForm{locations:locations.clone(),scope:template.clone()}),template)
        } else if self.empty_template(){
            (None,None,Confirmed{roots,recursive,excluded})
        } else {
            let scope=Scope::from_input_for(root, &super::search_scope::draft_text(&roots), recursive, policy)?;
            let mut template=scope.confirmed(root,policy)?;
            template.excluded = excluded;
            (Some(scope),None,template)
        };
        let rules = super::scan_rules::Selection::from_request(&self.request)?;
        let selected = rules.resolved(|_| Err("缺少冻结规则定义".into()))?;
        let mut projected = conditions.selected_body(&template, selected, &body, match_case, rules.multiple, rules.relation)?;
        if matches!(self.origin, Origin::History { .. }) {
            // Match context belongs to the captured job and global preferences, outside the search form.
            if let Some(context) = self.request.get("matchContext") {
                super::match_context::frozen(&self.request)?;
                projected["matchContext"] = context.clone();
            }
        }
        let projected = normalize(&mut call, &projected)?;
        let mut expected = self.request.clone();
        if conditions.draft.date_mode != 0 {
            // Saved relative selections get fresh day bounds in the editable form.
            let (after, before) = if conditions.draft.date_kind == 0 { ("modifiedAfter", "modifiedBefore") } else { ("dateAfter", "dateBefore") };
            for key in [after, before] {
                require(expected[key].is_string() && projected[key].is_string(), "相对日期文件的冻结边界无效")?;
                expected[key] = projected[key].clone();
            }
        }
        if expected["contentMatchCase"].is_null() && !expected["content"].is_null() {
            expected["contentMatchCase"] = json!(match_case);
        }
        if expected["nameContains"] == "" && projected["nameContains"].is_null() {
            expected["nameContains"] = Value::Null;
        }
        require(projected == expected, "无法完整填回此条件文件，可在审阅页按冻结条件执行")?;
        Ok(EditableForm { recursive, scope, live, conditions, body, match_case, rules })
    }
    fn current(&self,call:&mut impl FnMut(&str,Value)->Result<Value>,root:&Path,policy:&Policy)->Result<Value>{
        self.admission(root,policy)?;
        if let Origin::History{id,started}=&self.origin{
            let actual=call("status",json!({"jobId":id}))?;
            require(actual["id"]==*id&&actual["started"]==*started&&actual["request"]==self.request,"历史任务冻结条件已变化，请重新打开")?;
        }
        Ok(self.request.clone())
    }
    pub fn confirm(&self,peer:&mut Peer,root:&Path,policy:&Policy)->Result<Value>{
        require(!self.is_current_form(), "请在查找页执行当前表单")?;
        require(!self.empty_template() || self.live_locations().is_some(),"请先填回条件并选择查找位置。")?;
        let request=self.current(&mut |operation,payload|peer.call(operation,payload),root,policy)?;
        match self.live_locations(){Some(live)=>live.resolve(|op,payload|peer.call(op,payload),request,root,policy),None=>Ok(request)}
    }
    pub fn load(call:impl FnMut(&str,Value)->Result<Value>,root:&Path,policy:&Policy,path:&str)->Result<Self>{
        let path=PathBuf::from(path);
        let name=path.file_name().and_then(|v|v.to_str()).ok_or("请选择本机条件文件")?;
        require(safe_relative(name)&&!name.contains('/')&&path.extension().and_then(|s|s.to_str()).is_some_and(|s|s.eq_ignore_ascii_case("json")),"请选择JSON条件文件")?;
        let parent=DirectoryBinding::open(path.parent().ok_or("条件文件目录无效")?)?;
        if policy.preview(){policy.check_local(&parent.path)?;}
        else{require(parent.path==root.join("exports")||parent.path==root.join("imports"),"开发版仅允许专用导入或导出目录")?;}
        require(parent.path.join(name)==path&&path.canonicalize()?.to_str().and_then(|s|s.strip_prefix(r"\\?\")).is_some_and(|p|Path::new(p)==path),"条件文件路径身份无效")?;
        let bytes=read_bounded(&path,FILE_LIMIT)?.ok_or("条件文件不存在")?;
        Self::from_bytes(call,root,policy,path.display().to_string(),bytes)
    }
    pub(super) fn from_bytes(mut call:impl FnMut(&str,Value)->Result<Value>,root:&Path,policy:&Policy,label:String,bytes:Vec<u8>)->Result<Self>{
        require(!bytes.is_empty() && bytes.len() as u64<=FILE_LIMIT,"条件文件为空或超过大小限制")?;
        let json_bytes = bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(&bytes);
        if serde_json::from_slice::<Value>(json_bytes).is_ok_and(|value| value["kind"] == "file-search-desktop-conditions") {
            let mut decoded = call("decodeDesktopScanConditions", json!(STANDARD.encode(&bytes)))?;
            let can_use_concrete = decoded["canUseConcrete"].as_bool().ok_or("后台未确认 WPF 位置定义")?;
            require(decoded["request"].is_object() && decoded["dynamicLocations"].is_object() &&
                decoded.get("location").is_some_and(|location| location.is_null() || location.is_object()),"WPF 条件解码回执无效")?;
            let locations=LiveLocations{definition:decoded["dynamicLocations"].take(),location:decoded["location"].take()};
            let source = DesktopSource { bytes, locations, can_use_concrete };
            return Ok(Self{origin:Origin::File{label,desktop:Some(source)},request:decoded["request"].take()});
        }
        let request=call("decodeScanConditions",json!(STANDARD.encode(bytes)))?;
        let review=Self{origin:Origin::File{label,desktop:None},request};
        review.admission(root,policy)?;
        Ok(review)
    }
    pub(super) fn condition_bytes(&self,mut call:impl FnMut(&str,Value)->Result<Value>,root:&Path,policy:&Policy)->Result<Vec<u8>>{
        let request=self.current(&mut call,root,policy)?;
        let bytes = if let Origin::File{desktop:Some(source),..} = &self.origin {
            source.bytes.clone()
        } else if let Some(live)=self.live_locations() {
            let encoded=call("encodeDesktopScanConditions",json!({"request":request,"dynamicLocations":live.definition,"location":live.location}))?;
            let bytes=decode_bytes(&encoded)?;
            let decoded=call("decodeDesktopScanConditions",json!(STANDARD.encode(&bytes)))?;
            require(decoded["request"]==request && decoded["dynamicLocations"]==live.definition && decoded["location"]==live.location,
                "后台条件编解码改变了动态定义，本次不保存")?;
            bytes
        } else {
            let bytes = encode(&mut call, &request)?;
            let decoded=call("decodeScanConditions",json!(STANDARD.encode(&bytes)))?;
            require(decoded==request,"后台条件编解码改变了冻结条件，本次不保存")?;
            bytes
        };
        Ok(bytes)
    }
    pub fn save(&self,call:impl FnMut(&str,Value)->Result<Value>,root:&Path,policy:&Policy,folder:&str,name:&str)->Result<Value>{
        require(!name.is_empty(),"请输入新文件名")?;
        let bytes=self.condition_bytes(call,root,policy)?;
        let dest=result_export::destination(root,policy,folder,&format!("{name}.json"),Format::Conditions)?;
        result_export::publish(dest,&AtomicBool::new(false),|file,_|{
            let mut out=Output::new(file)?;out.write(&bytes)?;let (bytes,sha)=out.finish()?;
            Ok(json!({"bytes":bytes,"sha256":sha,"kind":"frozen-conditions"}))
        })
    }
}
