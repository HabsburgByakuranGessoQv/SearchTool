//! Shared rule organization format, compatible with the WPF catalog.
//! This never republishes or rewrites rule definitions.
use super::{field,require,Result,report_transfer,condition_settings::read_bounded,profile_copy::DirectoryBinding,package_entry::plain,rule_workspace,ChoiceRow};
use serde_json::{json,Value};
use slint::ComponentHandle;
use std::{collections::{BTreeMap,BTreeSet},fs::{self,File,OpenOptions},io,os::windows::fs::{OpenOptionsExt,MetadataExt},path::Path,time::{SystemTime,UNIX_EPOCH}};
const FILE:&str="rule-organization.json";
const LIMIT:u64=256*1024;
#[derive(Clone,Debug,PartialEq,Eq)]
pub(super) struct Info{pub group:String,pub tags:Vec<String>,pub enabled:bool}
impl Default for Info{fn default()->Self{Self{group:String::new(),tags:vec![],enabled:true}}}
fn valid_id(id:&str)->bool{!id.trim().is_empty()&&id.encode_utf16().count()<=256&&!id.contains('\0')}
impl Info{
    pub fn from_parts(group:&str,tags:Vec<String>,enabled:bool)->Result<Self>{
        let group=group.trim().to_owned();
        require(group.encode_utf16().count()<=80&&!group.chars().any(char::is_control)&&tags.len()<=8,"分组或标记超过范围")?;
        let tags=tags.into_iter().map(|s|s.trim().to_owned()).collect::<Vec<_>>();
        let mut seen=BTreeSet::new();
        require(tags.iter().all(|s|(1..=64).contains(&s.encode_utf16().count())&&!s.chars().any(char::is_control)&&seen.insert(s)),"标记须为1至64字符且不重复")?;
        Ok(Self{group,tags,enabled})
    }
    pub fn from_form(group:&str,tags:&str,enabled:bool)->Result<Self>{
        require(tags.encode_utf16().count()<=4096,"标记文字过长")?;
        Self::from_parts(group,tags.split(['\r','\n']).filter(|s|!s.trim().is_empty()).map(str::to_owned).collect(),enabled)
    }
    fn label(&self)->String{
        [self.group.clone(),self.tags.join(" · ")].into_iter().filter(|s|!s.is_empty()).collect::<Vec<_>>().join(" · ")
    }
}
type Entries=BTreeMap<String,Info>;
fn parse(bytes:&[u8])->Result<Entries>{
    let bytes=bytes.strip_prefix(&[0xef,0xbb,0xbf]).unwrap_or(bytes);
    let v=report_transfer::parse(bytes)?;
    require(report_transfer::exact(&v,&["rules"]),"规则整理文件格式无效")?;
    let rows=v["rules"].as_array().ok_or("规则整理列表无效")?;
    require(rows.len()<=1000,"规则整理项目过多")?;
    let mut result=Entries::new();
    for row in rows{
        require(report_transfer::exact(row,&["id","group","tags","enabled"]),"规则整理字段无效")?;
        let id=field(row,"id")?;
        let tags=row["tags"].as_array().ok_or("规则标记无效")?.iter().map(|v|v.as_str().map(str::to_owned).ok_or("规则标记无效")).collect::<std::result::Result<Vec<_>,_>>()?;
        let info=Info::from_parts(field(row,"group")?,tags,row["enabled"].as_bool().ok_or("规则启停标记无效")?)?;
        require(valid_id(id)&&result.insert(id.into(),info).is_none(),"规则整理身份无效或重复")?;
    }
    Ok(result)
}
fn read(data:&Path)->Result<(Option<Vec<u8>>,Entries)>{
    let raw=read_bounded(&data.join(FILE),LIMIT)?;
    let entries=raw.as_deref().map(parse).transpose()?.unwrap_or_default();Ok((raw,entries))
}
pub(super) fn load(data:&Path)->Result<Entries>{
    let _binding=DirectoryBinding::open(data)?;Ok(read(data)?.1)
}
pub(super) fn prepare_rule_copy(data: &Path, id: &str, info: &Info) -> Result<()> {
    if *info == Info::default() { return Ok(()); }
    let current = load(data)?.get(id).cloned().unwrap_or_default();
    require(current == Info::default() || current == *info, "规则副本的分组或启停已变化")?;
    update(data, &[(id.to_owned(), current, info.clone())]).map(|_| ())
}
pub(super) fn guard_enabled(data:&Path,rules:&[Value])->Result<Option<(DirectoryBinding,File)>>{
    if rules.is_empty(){return Ok(None);}
    let binding=DirectoryBinding::open(data)?;
    let guard=lock(&data.join("rule-organization.lock"))?;
    let entries=read(data).map_err(|error|format!("规则设置暂时无法读取，请检查后重试。{error}"))?.1;
    for rule in rules{
        let id=field(rule,"id")?;
        require(valid_id(id),"所选规则标识无效，请重新选择。")?;
        if entries.get(id).is_some_and(|v|!v.enabled) {
            let name=rule["name"].as_str().filter(|name|!name.trim().is_empty()).unwrap_or(id);
            return Err(format!("规则“{name}”已停用，请先启用并保存，或选择其他规则。").into());
        }
    }
    Ok(Some((binding,guard)))
}
fn lock(path:&Path)->Result<File>{
    match fs::symlink_metadata(path){
        Ok(_)=>require(plain(path)?.is_file(),"规则整理锁不是普通文件")?,
        Err(e) if e.kind()==io::ErrorKind::NotFound=>{},Err(e)=>return Err(e.into())
    }
    let file=OpenOptions::new().read(true).write(true).create(true).truncate(false).share_mode(0).custom_flags(0x00200000).open(path)?;
    let m=file.metadata()?;
    require(m.is_file()&&m.file_attributes()&0x00441400==0,"规则整理锁身份无效")?;Ok(file)
}
fn require_clear_journal(data:&Path)->Result<()>{
    if let Some(raw)=read_bounded(&data.join("rule-package-journal.json"),1024*1024)?{
        let v=report_transfer::parse(&raw)?;
        require(report_transfer::exact(&v,&["format","lastConfirmed","pending"])&&v["format"]==1&&
            v["lastConfirmed"].as_array().is_some_and(|a|a.len()<=1024)&&v["pending"].is_null(),
            "规则包登记待确认或无法读取，暂不修改规则整理")?;
        let mut seen=BTreeSet::new();
        for row in v["lastConfirmed"].as_array().unwrap(){
            require(row.as_object().is_some_and(|o|o.keys().all(|k|matches!(k.as_str(),"id"|"name"|"hash"|"organizationHash")))&&
                row["id"].as_str().is_some_and(|s|valid_id(s)&&seen.insert(s))&&
                row["name"].as_str().is_some_and(|s|!s.trim().is_empty()&&s.encode_utf16().count()<=100)&&
                row["hash"].as_str().is_some_and(super::package_entry::hex)&&
                (row["organizationHash"].is_null()||row["organizationHash"].as_str().is_some_and(super::package_entry::hex)),
                "规则包登记身份无效，暂不修改规则整理")?;
        }
    }
    Ok(())
}
fn update(data:&Path,changes:&[(String,Info,Info)])->Result<Entries>{
    let mut ids=BTreeSet::new();
    require(!changes.is_empty()&&changes.len()<=1000&&changes.iter().all(|(id,_,_)|valid_id(id)&&ids.insert(id)),"规则身份无效或重复")?;
    let _binding=DirectoryBinding::open(data)?;
    let _guard=lock(&data.join("rule-organization.lock"))?;
    let _journal=lock(&data.join("rule-package-journal.json.lock"))?;
    require_clear_journal(data)?;
    let (observed,mut entries)=read(data)?;
    for (id,expected,_) in changes{
        require(entries.get(id).cloned().unwrap_or_default()==*expected,"规则整理已变化，请重新读取")?;
    }
    if changes.iter().all(|(_,expected,requested)|expected==requested){return Ok(entries);}
    for (id,_,requested) in changes{
        if *requested==Info::default(){entries.remove(id);}else{entries.insert(id.clone(),requested.clone());}
    }
    require(entries.len()<=1000,"规则整理项目过多")?;
    let rows=entries.iter().map(|(id,v)|json!({"id":id,"group":v.group,"tags":v.tags,"enabled":v.enabled})).collect::<Vec<_>>();
    let bytes=serde_json::to_vec(&json!({"rules":rows}))?;
    require(bytes.len() as u64<=LIMIT&&parse(&bytes)?==entries,"规则整理配置无法确认")?;
    let stamp=SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
    let target=data.join(FILE);let temp=data.join(format!("rule-organization-{}-{stamp}.tmp",std::process::id()));
    super::result_export::write_setting(&target,temp,&bytes,observed.is_some(),||
        require(read_bounded(&target,LIMIT)?==observed,"规则整理已变化，未覆盖原配置"))?;
    require(read_bounded(&target,LIMIT)?.as_deref()==Some(bytes.as_slice()),"规则整理保存回读不一致")?;Ok(entries)
}
pub(super) struct Catalog{
    token:String,rules:Vec<Value>,entries:Entries,selected:Option<String>,marked:BTreeSet<String>,search:Vec<u16>,filter:i32,group:Option<String>,
}
pub(super) fn search_name(rule:&Value)->Option<String>{
    fn valid(node:&Value,depth:usize)->bool{
        if depth>32{return false;}
        match node["type"].as_str(){
            Some("Contains"|"StartsWith"|"EndsWith"|"Equals")=>node["text"].is_string(),
            Some("NoExtension")=>true,
            Some("WordList")=>node["wordList"]["path"].is_string(),
            Some("Pattern")=>node["parts"].as_array().is_some_and(|parts|!parts.is_empty()&&parts.iter().all(|part|match part["type"].as_str(){
                Some("Text")=>part["text"].is_string(),
                Some("AnyText"|"OneCharacter"|"LegacyCharacter"|"LegacyWordStart"|"LegacyWordEnd")=>true,
                _=>false
            })),
            Some("All"|"Any"|"Not")=>node["children"].as_array().is_some_and(|items|!items.is_empty()&&
                (node["type"]!="Not"||items.len()==1)&&items.iter().all(|item|valid(item,depth+1))),
            _=>false
        }
    }
    let scope=match rule.get("nameScope"){
        None=>"名称",Some(v) if v=="Name"=>"名称",Some(v) if v=="FullPath"=>"完整路径",_=>return None
    };
    let node=&rule["nameCondition"];
    valid(node,1).then(||format!("{scope}：{}，{}",super::task_conditions::describe_name(node),
        if rule["nameMatchCase"]==true{"区分大小写"}else{"不区分大小写"}))
}
fn matches_saved(rule:&Value,name:&str,info:&Info,search:&[u16],incomplete:&mut bool)->bool{
        use windows::Win32::Globalization::{FindStringOrdinal,FIND_FROMSTART};
        let contains=|text:&str| {
            let text:Vec<_>=text.encode_utf16().collect();
            !text.is_empty() && unsafe { FindStringOrdinal(FIND_FROMSTART,&text,search,true) } >= 0
        };
        if search.is_empty()||contains(name)||contains(&info.group)||info.tags.iter().any(|tag|contains(tag)){return true;}
        // WPF checks each field independently, and stops at the first hit.
        let mut check=|description:Option<String>|match description{
            Some(text)=>contains(&text),
            None=>{*incomplete=true;false}
        };
        if !rule["nameCondition"].is_null() && check(search_name(rule)){return true;}
        rule["nameOnly"]!=true && check(super::task_conditions::describe_saved_rule(&rule["condition"]).ok())
    }

#[derive(Default)]
pub(super) struct ListFilter {
    entries: Entries,
    search: Vec<u16>,
    group: Option<String>,
    unavailable: bool,
}

fn sorted_groups(rules:&[Value],entries:&Entries)->Vec<String>{
        use windows::{core::PCWSTR, Win32::Globalization::{CompareStringEx, COMPARE_STRING_FLAGS, CSTR_EQUAL, CSTR_GREATER_THAN, CSTR_LESS_THAN}};
        let mut groups = rules.iter().filter_map(|r| entries.get(r["id"].as_str()?))
            .map(|info| &info.group).filter(|s| !s.is_empty()).collect::<BTreeSet<_>>()
            .into_iter().cloned().collect::<Vec<_>>();
        groups.sort_by(|a,b| {
            let (left,right) = (a.encode_utf16().collect::<Vec<_>>(), b.encode_utf16().collect::<Vec<_>>());
            match unsafe { CompareStringEx(PCWSTR::null(), COMPARE_STRING_FLAGS(0), &left, &right, None, None, None) } {
                CSTR_LESS_THAN => std::cmp::Ordering::Less,
                CSTR_EQUAL => std::cmp::Ordering::Equal,
                CSTR_GREATER_THAN => std::cmp::Ordering::Greater,
                _ => left.cmp(&right),
            }
        });
        groups
}

// Keep the filter identity and its displayed index in sync. A removed
// named group must not silently re-activate when its name is later reused.
fn group_choices(mut groups:Vec<String>,selected:&mut Option<String>)->(Vec<String>,i32){
    let index=match selected.as_deref(){
        None=>0,
        Some("")=>1,
        Some(name)=>match groups.iter().position(|g|g==name){
            Some(i)=>2+i as i32,
            None=>{*selected=None;0}
        }
    };
    groups.splice(0..0,["全部分组".to_owned(),"未分组".to_owned()]);
    (groups,index)
}

impl ListFilter {
    pub fn refresh(&mut self, data: &Path) {
        let result = load(data);
        self.unavailable = result.is_err();
        self.entries = result.unwrap_or_default();
    }

    pub fn set(&mut self, text: &str, group: Option<String>) {
        self.search = text.encode_utf16().collect();
        self.group = group;
    }

    pub fn view(&mut self, rules: &[Value], editing: &str) -> (Vec<super::Row>, i32, Vec<String>, i32, String) {
        let (groups,selected_group)=group_choices(sorted_groups(rules,&self.entries),&mut self.group);
        let group=self.group.as_ref();
        let mut incomplete = false;
        let mut rows = Vec::new();
        let mut selected = -1;
        let mut saved = false;
        let empty = Info::default();
        for rule in rules {
            let (Some(id), Some(name)) = (rule["id"].as_str(), rule["name"].as_str()) else { incomplete = true; continue };
            saved |= id == editing;
            let info = self.entries.get(id).unwrap_or(&empty);
            if group.is_some_and(|g| g != &info.group) || !matches_saved(rule,name,info,&self.search,&mut incomplete) { continue; }
            if id == editing { selected = rows.len() as i32; }
            let detail = [info.group.clone(), info.tags.join("、")].into_iter()
                .filter(|v| !v.is_empty()).collect::<Vec<_>>().join(" · ");
            let label = if self.unavailable { format!("{name}（设置不可用）") }
                else if !info.enabled { format!("{name}（已停用）") } else { name.to_owned() };
            rows.push(super::Row { key:id.into(), name:label.into(), detail:detail.into(),
                badge:if !info.enabled { "停用".into() } else if !rule_workspace::editable(rule) { "只读".into() } else { "".into() } });
        }
        use super::result_scope::formatted_count;
        let mut count = format!("显示 {} / {} 个规则集", formatted_count(rows.len() as u64), formatted_count(rules.len() as u64));
        if saved && selected < 0 { count.push_str(" · 当前编辑项未显示"); }
        if incomplete { count.push_str(" · 部分条件无法查找"); }
        if self.unavailable { count.push_str(" · 分组和标记读取失败"); }
        (rows, selected, groups, selected_group, count)
    }
}

impl Catalog{
    pub fn open(value:Value,data:&Path)->Result<Self>{
        let (token,rules)=rule_workspace::snapshot(value)?;
        Ok(Self{token,rules,entries:load(data)?,selected:None,marked:BTreeSet::new(),search:Vec::new(),filter:0,group:None})
    }
    fn groups(&self)->Vec<String>{
        sorted_groups(&self.rules,&self.entries)
    }
    pub fn group_labels(&mut self)->(Vec<String>,i32){
        group_choices(self.groups(),&mut self.group)
    }
    pub fn filter(&mut self,search:&str,filter:i32,group:i32)->Result<()>{
        require((0..=2).contains(&filter)&&group>=0,"规则筛选状态无效")?;
        let group=match group{0=>None,1=>Some(String::new()),_=>Some(self.groups().get((group-2) as usize).ok_or("分组已变化，请重新选择")?.clone())};
        if self.filter!=filter || self.group!=group || !self.search.iter().copied().eq(search.encode_utf16()){
            self.search=search.encode_utf16().collect();
            self.filter=filter;
            self.group=group;
            self.marked.clear();
        }
        Ok(())
    }
    pub fn rows(&self)->Result<(Vec<ChoiceRow>,bool)>{
        let mut incomplete=false;
        let mut rows=Vec::new();
        for r in &self.rules{
            let id=field(r,"id")?;let name=field(r,"name")?;
            let info=self.entries.get(id).cloned().unwrap_or_default();
            if !self.matches(r,name,&info,&mut incomplete){continue;}
            rows.push(ChoiceRow{key:id.into(),name:name.into(),detail:info.label().into(),badge:if info.enabled{"启用".into()}else{"停用".into()},checked:self.marked.contains(id)});
        }
        Ok((rows,incomplete))
    }
    fn matches(&self,rule:&Value,name:&str,info:&Info,incomplete:&mut bool)->bool{
        if self.filter==1&&!info.enabled||self.filter==2&&info.enabled||self.group.as_ref().is_some_and(|group|*group!=info.group){return false;}
        matches_saved(rule,name,info,&self.search,incomplete)
    }
    pub fn mark(&mut self,id:&str,checked:bool)->Result<()>{
        let rule=self.rules.iter().find(|rule|rule["id"]==id).ok_or("规则已不存在")?;
        require(self.matches(rule,field(rule,"name")?,&self.entries.get(id).cloned().unwrap_or_default(),&mut false),"规则不在当前筛选结果中")?;
        if checked{self.marked.insert(id.into());}else{self.marked.remove(id);}
        Ok(())
    }
    pub fn marked(&self)->usize{self.marked.len()}
    pub fn select(&mut self,id:&str)->Result<(String,Info)>{
        let rule=self.rules.iter().find(|r|r["id"]==id).ok_or("规则已不存在")?;
        self.selected=Some(id.to_owned());
        Ok((field(rule,"name")?.to_owned(),self.entries.get(id).cloned().unwrap_or_default()))
    }
    pub fn selected_info(&self)->Option<Info>{
        self.selected.as_ref().map(|id|self.entries.get(id).cloned().unwrap_or_default())
    }
    pub fn apply(&mut self,id:&str,info:Info,latest:Value,data:&Path)->Result<()>{
        require(self.selected.as_deref()==Some(id),"请重新选择规则")?;
        self.confirm_rules(latest)?;
        let expected=self.entries.get(id).cloned().unwrap_or_default();
        self.entries=update(data,&[(id.into(),expected,info)])?;
        // Saving may hide the edited row. Keep the editor and the query,
        // and only fall back to all groups if the group itself disappeared.
        self.group_labels();
        self.marked.clear();
        Ok(())
    }
    pub fn set_enabled(&mut self,enabled:bool,latest:Value,data:&Path)->Result<Vec<String>>{
        self.confirm_rules(latest)?;
        let changes=self.marked.iter().map(|id|{
            let expected=self.entries.get(id).cloned().unwrap_or_default();
            let requested=Info{enabled,..expected.clone()};(id.clone(),expected,requested)
        }).collect::<Vec<_>>();
        self.entries=update(data,&changes)?;
        self.marked.clear();
        Ok(changes.into_iter().map(|(id,_,_)|id).collect())
    }
    fn confirm_rules(&self,latest:Value)->Result<()>{
        let (token,rules)=rule_workspace::snapshot(latest)?;
        require(token==self.token&&rule_workspace::same_rules(&rules,&self.rules),"规则目录已变化，请重新读取")
    }
}
#[cfg(test)]mod tests{
    use super::*;
    #[test]
    fn management_and_main_filter_share_group_order_and_identity(){
        let rules=vec![
            json!({"id":"a","name":"采购","condition":{}}),
            json!({"id":"b","name":"运输","condition":{}}),
            json!({"id":"c","name":"其他","condition":{}}),
        ];
        let mut catalog=Catalog{token:"B".repeat(64),rules:rules.clone(),entries:Entries::new(),
            selected:None,marked:BTreeSet::new(),search:vec![],filter:0,group:None};
        let mut list=ListFilter::default();
        for (id,group) in [("a","中"),("b","安")]{
            let entry=Info::from_parts(group,vec![],true).unwrap();
            catalog.entries.insert(id.into(),entry.clone());
            list.entries.insert(id.into(),entry);
        }
        let (labels,index)=catalog.group_labels();
        assert_eq!(index,0);
        assert_eq!(labels,list.view(&rules,"").2);
        for (index,label) in labels.iter().enumerate(){
            let group=match index{0=>None,1=>Some(String::new()),_=>Some(label.clone())};
            list.set("",group);
            catalog.filter("",0,index as i32).unwrap();
            let left=list.view(&rules,"").0.into_iter().map(|r|r.key).collect::<Vec<_>>();
            let right=catalog.rows().unwrap().0.into_iter().map(|r|r.key).collect::<Vec<_>>();
            assert_eq!(left,right);
            assert_eq!(left.len(),if index==0{3}else{1});
        }
    }

    #[test]
    fn removed_group_cannot_reactivate_after_the_same_label_returns(){
        let rules=[json!({"id":"a","name":"采购","condition":{}}),json!({"id":"b","name":"运输","condition":{}})];
        let mut list=ListFilter::default();
        list.entries.insert("a".into(),Info::from_parts("业务",vec![],true).unwrap());
        list.set("",Some("业务".into()));
        assert_eq!(list.view(&rules,"b").1,-1);
        let (rows,index,_,group,_)=list.view(&rules[1..],"b");
        assert_eq!((rows.len(),index,group),(1,0,0));
        let (rows,index,_,group,_)=list.view(&rules,"b");
        assert_eq!((rows.len(),index,group),(2,1,0));
        list.set("",Some(String::new()));
        assert_eq!(list.view(&rules[..1],"a").3,1);
        assert_eq!(list.view(&rules,"b").0[0].key.as_str(),"b");
        let mut selected=Some("业务".to_owned());
        assert_eq!(group_choices(vec!["A".into(),"业务".into()],&mut selected).1,3);
        assert_eq!(group_choices(vec!["业务".into()],&mut selected).1,2);
    }

    #[test]
    fn editor_list_filters_saved_fields_in_order_and_preserves_hidden_identity() {
        let mut list = ListFilter::default();
        let mut rules = vec![
            json!({"id":"a","name":"采购","nameCondition":{"type":"Contains","text":"发票"},
                "condition":{"type":"Words","words":["alpha"]}}),
            json!({"id":"b","name":"其他","nameOnly":true,"condition":{"type":"Words","words":["alpha"]}}),
        ];
        list.entries.insert("a".into(), Info::from_parts("业务",vec!["季度".into(),"报销".into()],false).unwrap());
        for term in ["采购", "发票", "ALPHA", "业务", "报销"] {
            list.set(term,None);
            let (rows,selected,groups,group,count) = list.view(&rules,"b");
            assert_eq!(rows.len(),1);
            assert_eq!(rows[0].key.as_str(),"a");
            assert_eq!(rows[0].detail.as_str(),"业务 · 季度、报销");
            assert_eq!(rows[0].badge.as_str(),"停用");
            assert_eq!(rows[0].name.as_str(),"采购（已停用）");
            assert_eq!(selected,-1);
            assert_eq!(groups,["全部分组","未分组","业务"]);
            assert_eq!(group,0);
            assert_eq!(count,"显示 1 / 2 个规则集 · 当前编辑项未显示");
        }
        list.set("已停用",None);
        assert!(list.view(&rules,"a").0.is_empty());
        list.unavailable=true;
        list.set("",None);
        assert_eq!(list.view(&rules,"a").0[0].name.as_str(),"采购（设置不可用）");
        list.unavailable=false;
        list.set("",Some(String::new()));
        let (rows,index,_,group,_) = list.view(&rules,"b");
        assert_eq!((rows.len(),index,group),(1,0,1));
        list.set("其他",Some("业务".into()));
        assert!(list.view(&rules,"draft").0.is_empty());
        list.set("",None);
        assert_eq!(list.view(&rules,"b").1,1);
        rules[0]["nameScope"] = json!("bad");
        list.set("Alpha",None);
        let (rows,index,_,_,count)=list.view(&rules,"a");
        assert_eq!((rows.len(),index),(1,0));
        assert_eq!(count,"显示 1 / 2 个规则集 · 部分条件无法查找");
        list.set("无关",Some(String::new()));
        assert_eq!(list.view(&rules,"draft").4,"显示 0 / 2 个规则集");
    }
    #[test]fn saved_search_preserves_literal_newlines_and_spaces(){
        let node=json!({"type":"Not","children":[{"type":"Words","words":["首\n  次行","乙\r\n   丙"]}]});
        let expected="不满足：\r\n  包含任意一个词：\r\n    “首\n  次行”\r\n    “乙\r\n   丙”";
        assert_eq!(super::super::task_conditions::describe_saved_rule(&node).unwrap(),expected);
        let rules=vec![json!({"id":"a","name":"测试","condition":node})];
        let mut list=ListFilter::default();
        for (term,hits) in [(expected,1),("首\n  次行",1),("首\r\n次行",0),("乙\r\n 丙",0)]{
            list.set(term,None);
            assert_eq!(list.view(&rules,"a").0.len(),hits,"{term:?}");
        }
    }
    #[test]fn long_condition_search_agrees_across_lists(){
        let term="中😀 ".repeat(257);
        let mut c=Catalog{token:String::new(),rules:vec![json!({"id":"a","name":"采购",
            "condition":{"type":"Words","words":[format!("{term}尾")]}})],
            entries:Entries::default(),selected:None,marked:BTreeSet::new(),search:vec![],filter:0,group:None};
        let mut list=ListFilter::default();
        for (query,count) in [(format!("{term}尾"),1),(format!("{term}末"),0)]{
            c.filter(&query,0,0).unwrap();
            list.set(&query,None);
            assert_eq!(c.rows().unwrap().0.len(),count);
            assert_eq!(list.view(&c.rules,"a").0.len(),count);
        }
    }
    #[test]fn condition_search_and_mark_share_visibility(){
        let mut c=Catalog{token:String::new(),rules:vec![json!({"id":"a","name":"采购",
            "nameCondition":{"type":"Contains","text":"发票"},"condition":{"type":"Words","words":["alpha"]}})],
            entries:Entries::default(),selected:None,marked:BTreeSet::new(),search:vec![],filter:0,group:None};
        let verify=|c:&mut Catalog,term:&str,hit:bool,warning:bool|{
            c.filter(term,0,0).unwrap();
            let (rows,incomplete)=c.rows().unwrap();
            assert_eq!((rows.len(),incomplete),(usize::from(hit),warning),"{term}");
            assert_eq!(c.mark("a",true).is_ok(),hit);
        };
        verify(&mut c,"发票",true,false);
        verify(&mut c,"ALPHA",true,false);
        verify(&mut c,"无关",false,false);
        c.rules[0]["nameOnly"]=json!(true);
        verify(&mut c,"alpha",false,false);
        c.rules[0]["nameOnly"]=json!(false);
        c.rules[0]["nameScope"]=json!("bad");
        verify(&mut c,"alpha",true,true);
        verify(&mut c,"采购",true,false);
        c.rules[0]["nameScope"]=json!("Name");
        c.rules[0]["condition"]=json!({"type":"bad"});
        verify(&mut c,"发票",true,false);
        verify(&mut c,"alpha",false,true);
    }
    #[test]
    fn mixed_conditions_keep_coverage_after_save_and_batch() {
        let root = std::path::PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").unwrap())
            .join(format!("fs-org-mixed-{}-{}", std::process::id(),
                SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()));
        fs::create_dir(&root).unwrap();
        let source = json!({"token":"C".repeat(64),"rules":[
            {"id":"a","name":"采购","condition":{"type":"Words","words":["alpha"]}},
            {"id":"b","name":"运输","nameCondition":{"type":"Contains","text":"alpha"},"condition":{}},
            {"id":"c","name":"其他","condition":{"type":"unknown"}}
        ]});
        let mut editor = Catalog::open(source.clone(), &root).unwrap();
        let check = |editor: &Catalog, ids: &[&str], warning: bool| {
            let (rows, incomplete) = editor.rows().unwrap();
            assert_eq!(incomplete, warning);
            assert_eq!(rows.iter().map(|r| r.key.as_str()).collect::<Vec<_>>(), ids);
        };
        editor.filter("alpha", 0, 0).unwrap();
        check(&editor, &["a","b"], true);
        editor.select("a").unwrap();
        editor.apply("a", Info::from_form("业务", "合同", true).unwrap(), source.clone(), &root).unwrap();
        check(&editor, &["a","b"], true);
        for enabled in [false, true] {
            for id in ["a","b"] { editor.mark(id, true).unwrap(); }
            assert!(editor.mark("c", true).is_err());
            assert_eq!(editor.set_enabled(enabled, source.clone(), &root).unwrap(), ["a","b"]);
            assert_eq!(editor.marked(), 0);
            assert_eq!(editor.selected_info().unwrap(), Info::from_form("业务", "合同", enabled).unwrap());
            check(&editor, &["a","b"], true);
            editor.filter("alpha", 2, 0).unwrap();
            check(&editor, if enabled { &[] } else { &["a","b"] }, false);
            editor.filter("alpha", 0, 0).unwrap();
        }
        assert!(!load(&root).unwrap().contains_key("c"));
        for name in [FILE, "rule-organization.lock", "rule-package-journal.json.lock"] {
            if root.join(name).exists() { fs::remove_file(root.join(name)).unwrap(); }
        }
        fs::remove_dir(root).unwrap();
    }
    #[test]fn shared_catalog_roundtrip_and_pending_guard(){
        let base=std::path::PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").unwrap());
        let root=base.join(format!("fs-org-{}-{}",std::process::id(),SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()));
        fs::create_dir(&root).unwrap();
        struct Fixture(std::path::PathBuf);impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
        let _fixture=Fixture(root.clone());
        let mut initial=vec![0xef,0xbb,0xbf];initial.extend(serde_json::to_vec(&json!({"rules":[{"id":"a","group":"采购","tags":["合同"],"enabled":false}]})).unwrap());
        let selected=[json!({"id":"a","name":"采购"})];
        let mut filter=ListFilter::default();
        fs::write(root.join(FILE),b"{").unwrap();
        filter.refresh(&root);
        assert!(filter.disabled_ids().is_none());
        assert!(guard_enabled(&root,&[]).unwrap().is_none());
        let message=guard_enabled(&root,&selected).err().unwrap().to_string();
        assert!(message.starts_with("规则设置暂时无法读取，请检查后重试。"));
        assert_eq!(fs::read(root.join(FILE)).unwrap(),b"{");
        fs::write(root.join(FILE),&initial).unwrap();
        filter.refresh(&root);
        assert_eq!(filter.disabled_ids(),Some(vec!["a".to_string()]));
        let disabled=guard_enabled(&root,&selected).err().unwrap().to_string();
        assert_eq!(disabled,"规则“采购”已停用，请先启用并保存，或选择其他规则。");
        let a=Info::from_parts("采购",vec!["合同".into()],false).unwrap();
        assert_eq!(load(&root).unwrap()["a"],a);assert!(guard_enabled(&root,&[json!({"id":"a"})]).is_err());
        let catalog=json!({"token":"A".repeat(64),"rules":[{"id":"a","name":"原规则","condition":{}},{"id":"b","name":"其他","condition":{}}]});
        let mut editor=Catalog::open(catalog.clone(),&root).unwrap();
        editor.filter("合同",2,2).unwrap();
        assert_eq!(editor.rows().unwrap().0.len(),1);
        assert!(editor.mark("b",true).is_err());
        editor.mark("a",true).unwrap();
        editor.filter("合同",2,2).unwrap();
        assert_eq!(editor.marked(),1);
        editor.filter("",1,0).unwrap();
        assert_eq!(editor.rows().unwrap().0.len(),1);
        assert_eq!(editor.marked(),0);
        editor.filter("原规则",2,2).unwrap();
        assert_eq!(editor.marked(),0);
        assert_eq!(editor.rows().unwrap().0.len(),1);
        editor.select("a").unwrap();
        fs::write(root.join("rule-package-journal.json"),br#"{"format":1,"lastConfirmed":[],"pending":{}}"#).unwrap();
        assert!(editor.apply("a",Info::default(),catalog.clone(),&root).is_err());assert_eq!(fs::read(root.join(FILE)).unwrap(),initial);
        fs::write(root.join("rule-package-journal.json"),br#"{"format":1,"lastConfirmed":[],"pending":null}"#).unwrap();
        editor.apply("a",Info::default(),catalog.clone(),&root).unwrap();assert!(guard_enabled(&root,&[json!({"id":"a"})]).is_ok());
        assert!(load(&root).unwrap().is_empty());
        assert_eq!(editor.group_labels().1,0);
        assert_eq!(editor.filter,2);
        assert_eq!(String::from_utf16(&editor.search).unwrap(),"原规则");
        assert!(editor.rows().unwrap().0.is_empty());
        assert_eq!(editor.selected.as_deref(),Some("a"));
        assert_eq!(editor.selected_info(),Some(Info::default()));
        let changed=Info::from_parts("新组",vec![],false).unwrap();
        update(&root,&[("a".into(),Info::default(),changed)]).unwrap();
        assert!(editor.apply("a",a,catalog.clone(),&root).is_err());
        assert_eq!(load(&root).unwrap()["a"].group,"新组");
        let mut editor=Catalog::open(catalog.clone(),&root).unwrap();
        editor.mark("a",true).unwrap();editor.mark("b",true).unwrap();
        let change_b=Info::from_parts("外部组",vec!["保留".into()],true).unwrap();
        let held=guard_enabled(&root,&[json!({"id":"b"})]).unwrap();
        assert!(update(&root,&[("b".into(),Info::default(),change_b.clone())]).is_err());
        drop(held);
        update(&root,&[("b".into(),Info::default(),change_b)]).unwrap();
        let before=fs::read(root.join(FILE)).unwrap();
        assert!(editor.set_enabled(true,catalog.clone(),&root).is_err());
        assert_eq!(fs::read(root.join(FILE)).unwrap(),before);
        let mut editor=Catalog::open(catalog.clone(),&root).unwrap();
        editor.mark("a",true).unwrap();editor.mark("b",true).unwrap();
        let locked=OpenOptions::new().read(true).share_mode(1).open(root.join(FILE)).unwrap();
        assert!(editor.set_enabled(true,catalog.clone(),&root).is_err());
        assert_eq!(fs::read(root.join(FILE)).unwrap(),before);
        assert!(fs::read_dir(&root).unwrap().all(|f|f.unwrap().path().extension().is_none_or(|ext|ext!="tmp")));
        drop(locked);
        editor.select("a").unwrap();
        assert!(!editor.selected_info().unwrap().enabled);
        assert_eq!(editor.set_enabled(true,catalog,&root).unwrap(),["a","b"]);
        assert!(editor.selected_info().unwrap().enabled);
        assert_eq!(editor.marked(),0);
        let saved=load(&root).unwrap();
        assert!(saved["a"].enabled&&saved["b"].enabled);
        assert_eq!(saved["b"].tags,["保留"]);
    }
}


// The inline form follows the selected rule, independently of the filtered list.
#[derive(Clone,Debug,PartialEq,Eq)]
pub(super) struct Inline {
    id:String,
    expected:Info,
    group:String,
    tags:String,
    enabled:bool,
}
impl Inline {
    fn read(ui:&super::SearchWindow)->Self{
        Self{
            id:ui.get_rule_id().into(),
            expected:Info{group:ui.get_inline_base_group().into(),
                tags:ui.get_inline_base_tags().lines().map(str::to_owned).collect(),
                enabled:ui.get_inline_base_enabled()},
            group:ui.get_inline_group().into(),tags:ui.get_inline_tags().into(),enabled:ui.get_inline_enabled()
        }
    }
    pub fn changed(ui:&super::SearchWindow)->bool{
        let input=Self::read(ui);
        input.normalized().map_or(true,|value|value!=input.expected)
    }
    pub fn capture(ui:&super::SearchWindow)->Option<Self>{
        ui.get_inline_dirty().then(||Self::read(ui))
    }
    fn normalized(&self)->Result<Info>{
        Info::from_form(&self.group,&self.tags,self.enabled)
    }
    pub fn validate(&self,id:&str,observed:Option<&Info>)->Result<Info>{
        require(self.id==id && valid_id(id),"规则集已变化，请重新选择。")?;
        let value=self.normalized()?;
        require(observed==Some(&self.expected),"规则整理已变化，请重新读取，当前输入已保留。")?;
        Ok(value)
    }
    pub fn show(ui:&super::SearchWindow,info:Option<Info>,reset:bool){
        if !reset && ui.get_inline_dirty(){return;}
        let available=info.is_some();
        let value=info.unwrap_or_else(||Info{enabled:false,..Info::default()});
        ui.set_inline_notice(Default::default());
        ui.set_inline_available(available);
        ui.set_inline_base_group(value.group.clone().into());
        ui.set_inline_base_tags(value.tags.join("\n").into());
        ui.set_inline_base_enabled(value.enabled);
        ui.set_inline_group(value.group.into());
        ui.set_inline_tags(ui.get_inline_base_tags());
        ui.set_inline_enabled(value.enabled);
        ui.set_inline_dirty(false);
        if reset{ui.set_inline_expanded(false);}
    }
}

impl ListFilter {
    pub fn available(&self) -> bool { !self.unavailable }
    pub fn disabled_ids(&self)->Option<Vec<String>>{
        self.available().then(||self.entries.iter().filter(|(_,entry)|!entry.enabled)
            .map(|(id,_)|id.clone()).collect())
    }
    pub fn batch(&mut self, data: &Path, ids: &[String], enabled: bool) -> Result<()> {
        let changes = ids.iter().map(|id| {
            let old = self.organization(id).ok_or("规则设置暂时无法保存，请检查后重试。")?;
            Ok((id.clone(), old.clone(), Info { enabled, ..old }))
        }).collect::<Result<Vec<_>>>()?;
        self.entries = update(data, &changes)?;
        Ok(())
    }

    pub fn organization(&self,id:&str)->Option<Info>{
        (!self.unavailable && valid_id(id)).then(||self.entries.get(id).cloned().unwrap_or_default())
    }
    pub fn store_inline(&mut self,data:&Path,input:Inline,value:Info)->Result<()>{
        self.entries=update(data,&[(input.id,input.expected,value)])?;
        self.unavailable=false;
        Ok(())
    }
}

#[cfg(test)]
#[test]
fn inline_group_requires_same_rule_and_unchanged_baseline(){
    let initial=Info::default();
    let mut input=Inline{id:"x".into(),expected:initial.clone(),group:" 采购 ".into(),
        tags:"第一\r第二\n第三\r\n".into(),enabled:false};
    let value=input.validate("x",Some(&initial)).unwrap();
    assert_eq!(value.group,"采购");
    assert_eq!(value.tags,["第一","第二","第三"]);
    assert!(!value.enabled);
    assert!(input.validate("y",Some(&initial)).is_err());
    assert!(input.validate("x",None).is_err());
    assert!(input.validate("x",Some(&value)).is_err());
    input.tags="重复\n 重复 ".into();
    assert!(input.validate("x",Some(&initial)).is_err());
}
pub(super) fn ensure_editor_enabled(disabled:Option<&str>,rules:&[Value])->Result<()>{
    if let Some(id)=disabled.filter(|id|!id.is_empty()){
        if let Some(rule)=rules.iter().find(|rule|rule["id"]==id){
            let name=field(rule,"name")?;
            return Err(format!("规则“{name}”已停用，请先启用并保存，或选择其他规则。").into());
        }
    }
    Ok(())
}

#[cfg(test)]
#[test]
fn disabled_editor_only_rejects_the_matching_selected_identity(){
    let selected=[json!({"id":"a","name":"采购"}),json!({"id":"b","name":"发票"})];
    assert!(ensure_editor_enabled(Some("b"),&selected).is_err());
    assert!(ensure_editor_enabled(Some("B"),&selected).is_ok());
    assert!(ensure_editor_enabled(Some("a"),&[]).is_ok());
    assert!(ensure_editor_enabled(None,&selected).is_ok());
}
#[cfg(test)]
#[test]
fn inline_organization_write_readback_and_conflict_do_not_replace_other_settings()->Result<()>{
    let data=std::env::temp_dir().join(format!("inline-org-{}-{}",std::process::id(),
        SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos()));
    fs::create_dir(&data)?;
    let input=Inline{id:"rule".into(),expected:Info::default(),group:"采购".into(),tags:"发票".into(),enabled:false};
    let mut list=ListFilter::default();
    let desired=input.validate("rule",list.organization("rule").as_ref())?;
    {
        let _held=lock(&data.join("rule-organization.lock"))?;
        assert!(list.store_inline(&data,input.clone(),desired.clone()).is_err());
        assert!(!data.join(FILE).exists());
    }
    list.store_inline(&data,input.clone(),desired.clone())?;
    assert_eq!(load(&data)?.get("rule"),Some(&desired));
    let snapshot=fs::read(data.join(FILE))?;
    assert!(list.store_inline(&data,input,Info::default()).is_err());
    assert_eq!(fs::read(data.join(FILE))?,snapshot);
    for file in [FILE,"rule-organization.lock","rule-package-journal.json.lock"]{
        fs::remove_file(data.join(file))?;
    }
    fs::remove_dir(data)?;
    Ok(())
}
impl Inline {
    pub(super) fn report(self,weak:&slint::Weak<super::SearchWindow>,observed:Option<Info>,saved:bool,message:String){
        super::post(weak,move|ui|{
            if ui.get_rule_id().as_str()!=self.id.as_str() || Self::capture(&ui).as_ref()!=Some(&self){return;}
            ui.set_inline_notice(message.clone().into());
            ui.set_status(message.clone().into());
            ui.set_rule_status(message.into());
            let Some(current)=observed.filter(|info|info!=&self.expected) else{return;};
            if ui.get_section()!=2 || ui.get_exit_pending() || ui.get_owned_dialog_open(){return;}
            let before=super::rule_form(&ui);
            let prefix=if saved{"规则已保存，但"}else{"规则尚未写入，"};
            let question=format!("{prefix}分组、标记或启停设置已在其他窗口更改。\n是否放弃这些设置的当前修改并加载最新设置？");
            if !matches!(super::desktop_shell::confirm_warning_no(ui.window(),"规则设置已变化",&question),Ok(true)){return;}
            if ui.get_section()!=2 || ui.get_exit_pending() || ui.get_owned_dialog_open() ||
                ui.get_rule_id().as_str()!=self.id.as_str() || super::rule_form(&ui)!=before{
                ui.set_status("确认期间编辑发生变化，分组、标记和启停设置未重新载入。".into());
                return;
            }
            ui.set_inline_dirty(false);
            Self::show(&ui,Some(current),false);
            let notice=if saved{"规则已保存，已加载最新的分组、标记和启停设置。"}
                else{"已加载最新的分组、标记和启停设置，规则的其他输入已保留。"};
            ui.set_rule_status(notice.into());
            ui.set_status(notice.into());
        });
    }
}
#[cfg(test)]
pub(super) fn verify_inline_editor(ui:&super::SearchWindow){
    ui.set_rule_id("A".into());
    Inline::show(ui,Some(Info::default()),true);
    assert!(!Inline::changed(ui));
    ui.set_inline_group("业务".into());
    ui.set_inline_dirty(Inline::changed(ui));
    assert!(ui.get_rule_dirty());
    Inline::show(ui,Some(Info::default()),false);
    assert_eq!(ui.get_inline_group(),"业务");
    ui.set_inline_group("  ".into());
    ui.set_inline_dirty(Inline::changed(ui));
    assert!(!ui.get_rule_dirty());
    ui.set_rule_content_dirty(true);
    ui.set_inline_enabled(false);
    ui.set_inline_dirty(Inline::changed(ui));
    assert!(Inline::capture(ui).is_some());
    Inline::show(ui,Some(Info::default()),true);
    assert!(ui.get_rule_dirty() && !ui.get_inline_dirty());
    ui.set_rule_content_dirty(false);
    ui.set_rule_id(Default::default());
}
