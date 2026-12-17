//! The applied view owns its cursor chain. Filtering is performed by the
//! original Host against the frozen result boundary, never by the UI page.
use super::{require,Result,scan_conditions};
use serde_json::{json,Value};
use serde::Serialize;
use chrono::{DateTime, Datelike, Local, NaiveDate, TimeZone, Utc};
use std::path::{Component, Path, Prefix};

#[derive(Clone,Debug,Default,PartialEq,Eq,Serialize)]
pub(super) struct Draft{
    pub view:i32,pub path:String,pub extensions:String,pub sort:i32,pub descending:bool,
    pub marks:[bool;4],
    pub issue_group:Option<u8>,
    pub folders:Vec<String>,
    pub advanced: Advanced,
    pub range_input: Option<RangeInput>,
}

#[test]
fn issue_group_is_only_sent_for_a_valid_issues_view() {
    let query = Query::parse(Draft { view: 3, issue_group: Some(6), ..Draft::default() }).unwrap();
    assert_eq!(query.request("job", Some(20), None, 50)["issueGroup"], "SourceMissing");
    assert!(Query::parse(Draft { view: 1, issue_group: Some(6), ..Draft::default() }).is_err());
    assert!(Query::parse(Draft { view: 3, issue_group: Some(9), ..Draft::default() }).is_err());
    assert!(query.without_filters().request("job", Some(20), None, 50)["issueGroup"].is_null());
}
impl Draft {
    pub fn range_for_edit(&self)->Result<RangeInput>{
        match &self.range_input {
            Some(input)=>Ok(input.clone()),
            None=>RangeInput::from_range(self.advanced.range.as_ref()),
        }
    }
}

#[derive(Clone,Debug,Default,PartialEq,Eq,Serialize)]
pub(super) struct Advanced {
    pub rule_ids: Vec<String>,
    pub range: Option<Range>,
    pub text_filters: Vec<TextFilter>,
}

#[derive(Clone,Debug,Default,PartialEq,Eq,Serialize)]
#[serde(rename_all="camelCase")]
pub(super) struct Range {
    pub minimum_bytes: Option<i64>, pub maximum_bytes: Option<i64>,
    pub modified_from_ticks: Option<i64>, pub modified_through_ticks: Option<i64>,
    pub created_from_ticks: Option<i64>, pub created_through_ticks: Option<i64>,
    pub accessed_from_ticks: Option<i64>, pub accessed_through_ticks: Option<i64>,
    pub minimum_hits: Option<i64>, pub maximum_hits: Option<i64>,
}

#[derive(Clone,Debug,Default,PartialEq,Eq,Serialize)]
pub(super) struct RangeInput {
    pub minimum_mb:String, pub maximum_mb:String,
    pub modified_from:String, pub modified_through:String,
    pub created_from:String, pub created_through:String,
    pub accessed_from:String, pub accessed_through:String,
    pub minimum_hits:String, pub maximum_hits:String,
}

impl RangeInput {
    pub fn parse(&self) -> Result<Option<Range>> { self.parse_in(&Local) }

    pub fn from_range(range:Option<&Range>) -> Result<Self> { Self::from_range_in(range,&Local) }

    fn from_range_in(range:Option<&Range>,zone:&impl TimeZone) -> Result<Self> {
        let Some(range)=range else {return Ok(Self::default());};
        Advanced {range:Some(range.clone()),..Default::default()}.validate()?;
        fn size(value:Option<i64>)->String {
            value.map(|n| super::file_attribute_input::size_display(&n.to_string())).unwrap_or_default()
        }
        fn hits(value:Option<i64>)->String {value.map(|n|n.to_string()).unwrap_or_default()}
        fn day(value:Option<i64>,zone:&impl TimeZone)->Result<String> {
            let Some(ticks)=value else {return Ok(String::new());};
            let seconds=ticks/10_000_000-62_135_596_800;
            let nanos=((ticks%10_000_000)*100) as u32;
            let instant=DateTime::<Utc>::from_timestamp(seconds,nanos).ok_or("日期超出有效范围。")?;
            let local=instant.with_timezone(zone);
            require((1..=9999).contains(&local.year()),"日期超出有效范围。")?;
            Ok(local.date_naive().format("%Y-%m-%d").to_string())
        }
        Ok(Self {minimum_mb:size(range.minimum_bytes),maximum_mb:size(range.maximum_bytes),
            modified_from:day(range.modified_from_ticks,zone)?,modified_through:day(range.modified_through_ticks,zone)?,
            created_from:day(range.created_from_ticks,zone)?,created_through:day(range.created_through_ticks,zone)?,
            accessed_from:day(range.accessed_from_ticks,zone)?,accessed_through:day(range.accessed_through_ticks,zone)?,
            minimum_hits:hits(range.minimum_hits),maximum_hits:hits(range.maximum_hits)})
    }

    fn parse_in(&self, zone:&impl TimeZone) -> Result<Option<Range>> {
        fn size(text:&str)->Result<Option<i64>> {
            let value=super::file_attribute_input::size_bytes(text, "")?;
            if value.is_empty(){Ok(None)}else{Ok(Some(value.parse()?))}
        }
        fn hits(text:&str)->Result<Option<i64>> {
            let text=text.trim(); if text.is_empty(){return Ok(None);}
            require(text.len()<=19 && text.bytes().all(|c|c.is_ascii_digit()),"命中次数请填写非负整数。")?;
            Ok(Some(text.parse::<i64>().map_err(|_|"命中次数请填写非负整数。")?))
        }
        fn day(text:&str,end:bool,zone:&impl TimeZone)->Result<Option<i64>> {
            let text=text.trim(); if text.is_empty(){return Ok(None);}
            require(text.len()==10 && text.as_bytes()[4]==b'-' && text.as_bytes()[7]==b'-',"请按“年-月-日”填写日期，例如 2026-01-31。")?;
            let day=NaiveDate::parse_from_str(text,"%Y-%m-%d").map_err(|_|"请按“年-月-日”填写日期，例如 2026-01-31。")?;
            require((1..=9999).contains(&day.year()),"日期超出有效范围。")?;
            let local=if end {day.and_hms_nano_opt(23,59,59,999_999_900)} else {day.and_hms_opt(0,0,0)}.ok_or("日期无效")?;
            let fixed=super::scan_conditions::local_boundary_at(local,end,zone)?;
            let ticks=(fixed.timestamp()+62_135_596_800).checked_mul(10_000_000)
                .and_then(|n| n.checked_add(i64::from(fixed.timestamp_subsec_nanos()/100))).ok_or("日期超出有效范围。")?;
            Ok(Some(ticks))
        }
        let range=Range {minimum_bytes:size(&self.minimum_mb)?,maximum_bytes:size(&self.maximum_mb)?,
            modified_from_ticks:day(&self.modified_from,false,zone)?,modified_through_ticks:day(&self.modified_through,true,zone)?,
            minimum_hits:hits(&self.minimum_hits)?,maximum_hits:hits(&self.maximum_hits)?,
            created_from_ticks:day(&self.created_from,false,zone)?,created_through_ticks:day(&self.created_through,true,zone)?,
            accessed_from_ticks:day(&self.accessed_from,false,zone)?,accessed_through_ticks:day(&self.accessed_through,true,zone)?};
        if range==Range::default(){return Ok(None);}
        Advanced {range:Some(range.clone()),..Default::default()}.validate()?;
        Ok(Some(range))
    }
}

#[derive(Clone,Debug,PartialEq,Eq,Serialize)]
#[serde(rename_all="camelCase")]
pub(super) struct TextFilter { pub field: String, pub relation: String, pub terms: Vec<String> }

pub(super) fn rule_choices(request:&Value,has_content_attribution:bool)->Result<Vec<(String,String)>> {
    let mut choices=Vec::new();
    if !request["content"].is_null() && (request["contentMatchCase"].is_boolean() || has_content_attribution) {
        choices.push((String::new(),"本次查找".into()));
    }
    let rules=request["selectedRules"].as_array().ok_or("冻结规则列表无效")?;
    for rule in rules {
        let id=rule["id"].as_str().ok_or("冻结规则标识无效")?;
        let name=rule["name"].as_str().ok_or("冻结规则名称无效")?;
        choices.push((id.into(),name.into()));
    }
    Ok(choices)
}

impl TextFilter {
    pub fn from_input(field:i32,relation:i32,text:&str)->Result<Self> {
        let field=["Name","Folder"].get(usize::try_from(field).unwrap_or(usize::MAX)).ok_or("请选择筛选位置和方式。")?;
        let relation=["Any","All","Exclude"].get(usize::try_from(relation).unwrap_or(usize::MAX)).ok_or("请选择筛选位置和方式。")?;
        require(text.encode_utf16().count()<=8192,"结果文字筛选无效或过长，请检查筛选条件。")?;
        let terms=text.replace("\r\n","\n").replace('\r',"\n").split('\n')
            .filter(|term|!term.is_empty()).map(str::to_owned).collect();
        let filter=Self {field:(*field).into(),relation:(*relation).into(),terms};
        Advanced {text_filters:vec![filter.clone()],..Default::default()}.validate()?;
        Ok(filter)
    }
    pub fn label(&self)->String {
        format!("{} {}：{}",if self.field=="Name" {"名称"} else {"所在位置"},
            match self.relation.as_str() {"Any"=>"包含任一","All"=>"包含全部",_=>"不含"},self.terms.join("、"))
    }
    pub fn equivalent_ascii(&self,other:&Self)->bool {
        fn terms(filter:&TextFilter)->Vec<String> {
            let mut terms=filter.terms.iter().map(|term|term.to_ascii_uppercase()).collect::<Vec<_>>();
            terms.sort();terms.dedup();terms
        }
        self.field==other.field && self.relation==other.relation && terms(self)==terms(other)
    }
}

impl Advanced {
    fn validate(&self) -> Result<()> {
        require(self.rule_ids.len() <= 64 && self.rule_ids.iter().all(|id|
            id.encode_utf16().count() <= 256 && !id.contains('\0') && (id.is_empty() || !id.trim().is_empty())), "结果规则筛选无效")?;
        if let Some(r) = &self.range {
            for (lo, hi, maximum, error) in [
                (r.minimum_bytes,r.maximum_bytes,i64::MAX,"大小下限不能超过上限，且不能小于零。"),
                (r.modified_from_ticks,r.modified_through_ticks,3_155_378_975_999_999_999,"请填写有效的修改日期范围，起始日期不能晚于截止日期。"),
                (r.created_from_ticks,r.created_through_ticks,3_155_378_975_999_999_999,"请填写有效的创建日期范围，起始日期不能晚于截止日期。"),
                (r.accessed_from_ticks,r.accessed_through_ticks,3_155_378_975_999_999_999,"请填写有效的访问日期范围，起始日期不能晚于截止日期。"),
                (r.minimum_hits,r.maximum_hits,i64::MAX,"命中次数下限不能超过上限，且不能小于零。")] {
                require(lo.is_none_or(|x| (0..=maximum).contains(&x)) && hi.is_none_or(|x| (0..=maximum).contains(&x)) &&
                    (lo.is_none() || hi.is_none() || lo <= hi), error)?;
            }
        }
        let mut total=0usize;
        require(self.text_filters.len() <= 8, "结果文字筛选无效或过长，请检查筛选条件。")?;
        for filter in &self.text_filters {
            require(matches!(filter.field.as_str(),"Name"|"Folder") && matches!(filter.relation.as_str(),"Any"|"All"|"Exclude") &&
                (1..=16).contains(&filter.terms.len()), "结果文字筛选无效或过长，请检查筛选条件。")?;
            for term in &filter.terms {
                let length=term.encode_utf16().count(); total+=length;
                require((1..=1024).contains(&length) && !term.contains('\0') && total<=8192, "结果文字筛选无效或过长，请检查筛选条件。")?;
            }
        }
        Ok(())
    }
    fn is_empty(&self) -> bool { self.rule_ids.is_empty() && self.range.is_none() && self.text_filters.is_empty() }
}

pub(super) fn historical_folder(value:&str)->Option<String>{
    let path=Path::new(value);
    let mut parts=path.components();
    if value.encode_utf16().take(32768).count()>32767||value.contains(['\0','\r','\n'])||
        !matches!(parts.next(),Some(Component::Prefix(prefix)) if matches!(prefix.kind(),Prefix::Disk(_)))||
        parts.next()!=Some(Component::RootDir)||!parts.all(|part|matches!(part,Component::Normal(name) if !name.to_string_lossy().contains(':'))){return None;}
    Some(path.components().collect::<std::path::PathBuf>().to_str()?.to_owned())
}
pub(super) fn typed_folder(input:&str)->Result<Option<String>> {
    let value=input.trim();
    let value=if value.len()>=2 && value.starts_with('"') && value.ends_with('"') {&value[1..value.len()-1]}else{value};
    if value.is_empty(){return Ok(None);}
    require(value.encode_utf16().count()<=32767 && !value.contains(['\0','\r','\n']),"请填写本机文件夹的完整路径。")?;
    let mut components=Path::new(value).components();
    let prefix=components.next().filter(|part|matches!(part,Component::Prefix(prefix) if matches!(prefix.kind(),Prefix::Disk(_))))
        .ok_or("请填写本机文件夹的完整路径。")?;
    require(components.next()==Some(Component::RootDir),"请填写本机文件夹的完整路径。")?;
    let mut path=std::path::PathBuf::from(prefix.as_os_str());path.push(r"\");
    for component in components {
        match component {
            Component::Normal(name) if !name.to_string_lossy().contains(':')=>path.push(name),
            Component::CurDir=>{},
            Component::ParentDir=>{path.pop();},
            _=>return Err("请填写本机文件夹的完整路径。".into()),
        }
    }
    let value=path.to_str().ok_or("文件夹路径无效。")?;
    Ok(Some(historical_folder(value).ok_or("请填写本机文件夹的完整路径。")?))
}
#[derive(Clone,Debug,PartialEq,Eq,Serialize)]
pub(super) struct Query{pub draft:Draft,extensions:Vec<String>,annotation_boundary:Option<u64>}
impl Default for Query{fn default()->Self{Self::parse(Draft::default()).expect("valid default view")}}
pub(super) fn quick_tag(text:&str)->String {
    if text.is_empty(){return String::new();}
    if quick_text_too_long(text){return "名称或路径：文字过长，请缩短".into();}
    if text.trim().is_empty(){return format!("名称或路径：空白（{}个字符）",text.encode_utf16().count());}
    let prefix=match (text.starts_with(char::is_whitespace),text.ends_with(char::is_whitespace)){
        (true,true)=> "（首尾有空白）", (true,false)=> "（开头有空白）",
        (false,true)=> "（末尾有空白）", _=>"",
    };
    format!("名称或路径：{prefix}{text}")
}

pub(super) fn quick_text_too_long(text:&str)->bool {
    text.encode_utf16().nth(1024).is_some()
}

impl Query{
    pub fn initial(trial: bool) -> Self {
        Self::parse(Draft { view: if trial { 0 } else { 1 }, ..Draft::default() })
            .expect("valid initial result view")
    }
    pub fn parse(mut draft:Draft)->Result<Self>{
        require(matches!(draft.view,0..=3)&&matches!(draft.sort,0..=8),"结果视图或排序方式无效")?;
        require(draft.issue_group.is_none_or(|group| draft.view == 3 && (1..=8).contains(&group)), "问题分类无效，请重新选择。")?;
        require(!quick_text_too_long(&draft.path)&&!draft.path.contains('\0'),"路径筛选文字过长或无效")?;
        if let Some(input)=draft.range_input.take() { draft.advanced.range=input.parse()?; }
        draft.advanced.validate()?;
        if draft.advanced.range.as_ref() == Some(&Range::default()) { draft.advanced.range = None; }
        draft.folders.sort_by(|a,b|a.encode_utf16().cmp(b.encode_utf16()));
        draft.folders.dedup();
        require(draft.folders.len()<=64,"同类筛选最多选择64项。")?;
        let extensions=scan_conditions::extensions(&draft.extensions,64)?;
        require(extensions.len()<=64,"同类筛选最多选择64项。")?;
        // Host normalizes extensions with a 64-character bound before
        // filtering; validate the normalized spelling too.
        require(extensions.iter().all(|s|s.encode_utf16().count()<=64),"结果扩展名过长")?;
        Ok(Self{draft,extensions,annotation_boundary:None})
    }
    pub fn with_range(&self,input:RangeInput)->Result<Self>{
        let mut draft=self.draft.clone();
        draft.range_input=Some(input);
        let mut query=Self::parse(draft)?;
        query.use_mark_boundary(self.mark_boundary());
        Ok(query)
    }
    pub fn sorted(&self,sort:i32,quick:Option<String>)->Result<Self>{
        let mut draft=self.draft.clone();
        if let Some(text)=quick {
            require(draft.view==1,"结果视图已变化，请重新排序。")?;
            draft.path=text;
        }
        draft.descending=draft.sort==sort && !draft.descending;
        draft.sort=sort;
        let mut query=Self::parse(draft)?;
        query.use_mark_boundary(self.mark_boundary());
        Ok(query)
    }
    pub fn with_quick_text(&self,text:String)->Result<Self>{
        let mut draft=self.draft.clone();draft.path=text;
        let mut query=Self::parse(draft)?;
        query.use_mark_boundary(self.mark_boundary());
        Ok(query)
    }
    pub fn type_filters(&self)->&[String]{&self.extensions}
    pub fn has_found_filters(&self)->bool {
        !self.draft.path.is_empty()||!self.extensions.is_empty()||!self.draft.folders.is_empty()||!self.draft.advanced.is_empty()
    }
    pub fn unfiltered_total(&self,total:u64,response:&Value)->Option<u64>{
        if !self.has_marks() && (self.view()!="Found" || !self.has_found_filters()) {return Some(total);}
        match self.view() {
            "Found"=>response["foundTotal"].as_u64(),
            "Undetermined"=>response["undeterminedTotal"].as_u64(),
            _=>None,
        }
    }
    fn with_types(&self,types:Vec<String>)->Result<Self>{
        let mut draft=self.draft.clone();
        draft.extensions=types.iter().map(|value|if value.is_empty(){"."}else{value.as_str()}).collect::<Vec<_>>().join(",");
        let mut query=Self::parse(draft)?;
        query.use_mark_boundary(self.mark_boundary());
        Ok(query)
    }
    pub fn add_types(&self,text:&str)->Result<Self>{
        require(text.encode_utf16().count()<=65536,"文件类型条件过长")?;
        let mut types=self.extensions.clone();
        for raw in text.split([',','，',';','；',' ','\t','\r','\n']).filter(|s|!s.is_empty()) {
            let extension=if raw=="无扩展名" {""} else {raw.trim_start_matches(['*','.'])};
            require((raw=="无扩展名"||!extension.is_empty())&&!extension.contains(['\\','/',':','?','*','\0']),"请填写有效的文件类型，例如 pdf。")?;
            let normalized=if extension.is_empty(){String::new()}else{format!(".{}",extension.to_lowercase())};
            require(normalized.encode_utf16().count()<=64,"请填写有效的文件类型，例如 pdf。")?;
            if !types.contains(&normalized) {types.push(normalized);}
        }
        require(types.len()<=64,"同类筛选最多选择64项。")?;
        self.with_types(types)
    }
    pub fn remove_type(&self,value:&str)->Result<Self>{
        let mut types=self.extensions.clone();
        require(types.iter().any(|item|item==value),"文件类型筛选已变化。")?;
        types.retain(|item|item!=value);
        self.with_types(types)
    }
    pub fn range_tags(&self)->Vec<(i32,String)> {
        let Some(range)=self.draft.advanced.range.as_ref() else {return Vec::new();};
        let input=RangeInput::from_range(Some(range)).unwrap_or_else(|_|RangeInput {
            minimum_mb:range.minimum_bytes.map(|n|super::file_attribute_input::size_display(&n.to_string())).unwrap_or_default(),
            maximum_mb:range.maximum_bytes.map(|n|super::file_attribute_input::size_display(&n.to_string())).unwrap_or_default(),
            minimum_hits:range.minimum_hits.map(|n|n.to_string()).unwrap_or_default(),
            maximum_hits:range.maximum_hits.map(|n|n.to_string()).unwrap_or_default(),..Default::default()
        });
        fn bounds(first:&str,last:&str)->String {
            if first.is_empty() {format!("至 {last}")} else if last.is_empty() {format!("从 {first} 起")} else {format!("{first} 至 {last}")}
        }
        let mut tags=Vec::new();
        if range.minimum_bytes.is_some()||range.maximum_bytes.is_some() {tags.push((0,format!("大小：{} MB",bounds(&input.minimum_mb,&input.maximum_mb))));}
        for (id,name,lo,hi,first,last) in [(1,"修改日期",range.modified_from_ticks,range.modified_through_ticks,&input.modified_from,&input.modified_through),
            (2,"创建日期",range.created_from_ticks,range.created_through_ticks,&input.created_from,&input.created_through),
            (3,"访问日期",range.accessed_from_ticks,range.accessed_through_ticks,&input.accessed_from,&input.accessed_through)] {
            if lo.is_some()||hi.is_some() {let value=if first.is_empty()&&last.is_empty(){"日期超出显示范围".into()}else{bounds(first,last)};tags.push((id,format!("{name}：{value}")));}
        }
        if range.minimum_hits.is_some()||range.maximum_hits.is_some() {tags.push((4,format!("命中：{}（未确定也保留）",bounds(&input.minimum_hits,&input.maximum_hits))));}
        tags
    }
    pub fn without_range_group(&self,group:i32)->Result<Self>{
        let mut draft=self.draft.clone();
        let range=draft.advanced.range.as_mut().ok_or("结果范围已变化。")?;
        match group {
            0=>{range.minimum_bytes=None;range.maximum_bytes=None;},
            1=>{range.modified_from_ticks=None;range.modified_through_ticks=None;},
            2=>{range.created_from_ticks=None;range.created_through_ticks=None;},
            3=>{range.accessed_from_ticks=None;range.accessed_through_ticks=None;},
            4=>{range.minimum_hits=None;range.maximum_hits=None;},
            _=>return Err("结果范围已变化。".into()),
        }
        let mut query=Self::parse(draft)?;
        query.use_mark_boundary(self.mark_boundary());
        Ok(query)
    }
    pub fn with_view_draft(&self,mut draft:Draft,clear_filters:bool)->Result<Self>{
        if !clear_filters {
            draft.advanced.rule_ids=self.draft.advanced.rule_ids.clone();
            draft.advanced.text_filters=self.draft.advanced.text_filters.clone();
        }
        let mut query=Self::parse(draft)?;
        query.use_mark_boundary(self.mark_boundary());
        Ok(query)
    }
    pub fn view(&self)->&'static str{["All","Found","Undetermined","Issues"][self.draft.view as usize]}
    pub fn sort(&self)->&'static str{["path","name","type","size","modified","count","sequence","created","accessed"][self.draft.sort as usize]}
    pub fn request(&self,job:&str,boundary:Option<u64>,cursor:Option<&str>,size:usize)->Value{
        let found = self.draft.view == 1;
        let mut request=json!({"jobId":job,"view":self.view(),"filter":(found && !self.draft.path.is_empty()).then_some(&self.draft.path),
            "extensions":if found { self.extensions.as_slice() } else { &[] },"sort":self.sort(),"descending":self.draft.descending,
            "pageSize":size,"boundary":boundary,"cursor":cursor});
        if found&&!self.draft.folders.is_empty(){request["folders"]=json!(self.draft.folders);}
        if found {
            if !self.draft.advanced.rule_ids.is_empty(){request["ruleIds"]=json!(self.draft.advanced.rule_ids);}
            if let Some(range)=&self.draft.advanced.range {request["range"]=json!(range);}
            if !self.draft.advanced.text_filters.is_empty(){request["textFilters"]=json!(self.draft.advanced.text_filters);}
        }
        if self.has_marks(){
            let marks=["None","Todo","Reviewed","Irrelevant"].into_iter().zip(self.draft.marks)
                .filter_map(|(name,on)|on.then_some(name)).collect::<Vec<_>>();
            request["annotationFilter"]=json!({"marks":marks});
            if let Some(boundary)=self.annotation_boundary{request["annotationFilter"]["boundary"]=json!(boundary);}
        }
        if let Some(group) = self.draft.issue_group { request["issueGroup"] = json!(super::issue_groups::NAMES[(group - 1) as usize]); }
        request
    }
    pub fn has_marks(&self)->bool{self.draft.marks.contains(&true)}
    pub fn mark_labels(&self) -> impl Iterator<Item = &'static str> + '_ {
        ["未标记", "待处理", "已查看", "不相关"].into_iter().zip(self.draft.marks)
            .filter_map(|(label, selected)| selected.then_some(label))
    }
    pub fn mark_boundary(&self)->Option<u64>{self.annotation_boundary}
    pub fn fresh_result(mut self)->Self {self.use_mark_boundary(None);self}
    pub fn without_filters(&self) -> Self {
        Self::parse(Draft { view: self.draft.view, sort: self.draft.sort, descending: self.draft.descending,
            ..Draft::default() }).expect("previously validated view and sort")
    }
    pub fn use_mark_boundary(&mut self,boundary:Option<u64>){
        self.annotation_boundary=boundary.filter(|_|self.has_marks());
    }
    pub fn response_mark_boundary(&self,response:&Value)->Result<Option<u64>>{
        let value=&response["annotationBoundary"];
        if !self.has_marks(){require(value.is_null(),"普通结果页返回了意外的标记边界")?;return Ok(None);}
        let bound=value.as_u64().filter(|n|*n<=i64::MAX as u64).ok_or("标记筛选页缺少正确的提交边界")?;
        require(self.annotation_boundary.is_none_or(|old|old==bound),"标记筛选页改变了固定的提交边界")?;
        Ok(Some(bound))
    }
    pub fn validate_rows(&self,response:&Value)->Result<()>{
        self.response_mark_boundary(response)?;
        let rows=response["items"].as_array().ok_or("结果条目无效")?;
        // Issues has its own coverage predicate in the Host; do not
        // reimplement it as NotMatched or Undetermined on the client.
        if self.view()=="Found"{require(rows.iter().all(|r|r["match"]=="Matched"),"找到视图收到不一致条目")?;}
        if self.view()=="Undetermined"{require(rows.iter().all(|r|r["match"]=="Undetermined"),"待确认视图收到不一致条目")?;}
        Ok(())
    }
    pub fn label(&self, trial: bool)->String{
        let all=if trial { "试用文件" } else { "全部" };
        let mut label=[all,"已找到","待确认","读取问题"][self.draft.view as usize].to_owned();
        if self.draft.view == 1 && (!self.draft.path.is_empty()||!self.extensions.is_empty()||!self.draft.folders.is_empty()||!self.draft.advanced.is_empty()){label.push_str(" · 已筛选");}
        if self.has_marks(){
            let marks=self.mark_labels().collect::<Vec<_>>();
            label.push_str(" · ");label.push_str(&marks.join("、"));
        }
        if self.draft.sort!=0||self.draft.descending{
            label.push_str(" · ");
            label.push_str(["路径","名称","类型","大小","修改时间","匹配次数","发现顺序","创建时间","访问时间"][self.draft.sort as usize]);
            label.push_str(if self.draft.descending{" ↓"}else{" ↑"});
        }
        label
    }
}
#[cfg(test)]mod tests{
    use super::*;
    #[test]
    fn range_input_reports_parse_errors_in_legacy_order() {
        let input=RangeInput {minimum_hits:"-1".into(),created_from:"invalid".into(),..Default::default()};
        assert_eq!(input.parse_in(&chrono::Utc).unwrap_err().to_string(),"命中次数请填写非负整数。");
        let input=RangeInput {modified_from:"invalid".into(),..input};
        assert_eq!(input.parse_in(&chrono::Utc).unwrap_err().to_string(),"请按“年-月-日”填写日期，例如 2026-01-31。");
    }
    #[test]
    fn reversed_result_ranges_report_the_legacy_field_error() {
        let cases = [
            (RangeInput {minimum_mb:"2".into(),maximum_mb:"1".into(),..Default::default()}, "大小下限不能超过上限，且不能小于零。"),
            (RangeInput {modified_from:"2026-02-02".into(),modified_through:"2026-02-01".into(),..Default::default()}, "请填写有效的修改日期范围，起始日期不能晚于截止日期。"),
            (RangeInput {created_from:"2026-02-02".into(),created_through:"2026-02-01".into(),..Default::default()}, "请填写有效的创建日期范围，起始日期不能晚于截止日期。"),
            (RangeInput {accessed_from:"2026-02-02".into(),accessed_through:"2026-02-01".into(),..Default::default()}, "请填写有效的访问日期范围，起始日期不能晚于截止日期。"),
            (RangeInput {minimum_hits:"2".into(),maximum_hits:"1".into(),..Default::default()}, "命中次数下限不能超过上限，且不能小于零。"),
        ];
        for (input, expected) in cases {
            assert_eq!(input.parse_in(&chrono::Utc).unwrap_err().to_string(), expected);
        }
    }
    #[test]
    fn result_text_input_keeps_terms_and_rejects_invalid_input() {
        let filter=TextFilter::from_input(1,2,"甲\r\n\n 乙 \r丙").unwrap();
        assert_eq!(filter.field,"Folder");
        assert_eq!(filter.relation,"Exclude");
        assert_eq!(filter.terms,vec!["甲"," 乙 ","丙"]);
        assert_eq!(TextFilter::from_input(0,0,"\r\n").unwrap_err().to_string(),"结果文字筛选无效或过长，请检查筛选条件。");
        assert!(TextFilter::from_input(2,0,"甲").is_err());
        assert!(TextFilter::from_input(0,0,&"字".repeat(1025)).is_err());
        assert!(TextFilter::from_input(0,0,&vec!["x";17].join("\n")).is_err());
    }
    #[test]
    fn rule_options_come_from_frozen_request_and_observed_content_attribution() {
        let request=json!({"content":{},"contentMatchCase":null,"selectedRules":[{"id":"r","name":"原规则"}]});
        assert_eq!(rule_choices(&request,false).unwrap(),vec![("r".into(),"原规则".into())]);
        assert_eq!(rule_choices(&request,true).unwrap(),vec![("".into(),"本次查找".into()),("r".into(),"原规则".into())]);
        let mut new=request.clone();new["contentMatchCase"]=json!(false);
        assert_eq!(rule_choices(&new,false).unwrap().len(),2);
        assert!(rule_choices(&json!({"selectedRules":[{"id":"x"}]}),false).is_err());
    }
    #[test]
    fn result_text_duplicate_terms_ignore_ascii_case_order_and_repetition() {
        let first=TextFilter::from_input(0,1,"ABC\n报告\nabc").unwrap();
        let second=TextFilter::from_input(0,1,"报告\nAbc").unwrap();
        assert!(first.equivalent_ascii(&second));
        assert!(!first.equivalent_ascii(&TextFilter::from_input(1,1,"报告\nabc").unwrap()));
        assert!(!first.equivalent_ascii(&TextFilter::from_input(0,1,"报告\nabd").unwrap()));
    }
    #[test]
    fn range_draft_restores_unvalidated_input_before_applied_value() {
        let draft=Draft {range_input:Some(RangeInput {minimum_hits:"未完成".into(),..Default::default()}),
            advanced:Advanced {range:Some(Range {minimum_hits:Some(2),..Default::default()}),..Default::default()},
            ..Default::default()};
        assert_eq!(draft.range_for_edit().unwrap().minimum_hits,"未完成");
        let applied=Draft {range_input:None,..draft};
        assert_eq!(applied.range_for_edit().unwrap().minimum_hits,"2");
    }
    #[test]
    fn removing_one_range_tag_keeps_other_filters_and_bounds() {
        let mut query=Query::parse(Draft {view:1,marks:[true,false,false,false],advanced:Advanced {
            rule_ids:vec!["rule".into()],range:Some(Range {minimum_bytes:Some(1_048_576),maximum_hits:Some(3),..Default::default()}),
            ..Default::default()},..Default::default()}).unwrap();
        query.use_mark_boundary(Some(5));
        assert_eq!(query.range_tags(),vec![(0,"大小：从 1 起 MB".into()),(4,"命中：至 3（未确定也保留）".into())]);
        let changed=query.without_range_group(0).unwrap().request("job",Some(10),None,50);
        assert!(changed["range"]["minimumBytes"].is_null());
        assert_eq!(changed["range"]["maximumHits"],3);
        assert_eq!(changed["ruleIds"],json!(["rule"]));
        assert_eq!(changed["annotationFilter"]["boundary"],5);
        assert!(query.without_range_group(5).is_err());
        assert!(query.without_range_group(0).unwrap().without_range_group(4).unwrap().draft.advanced.range.is_none());
    }
    #[test]
    fn result_range_inputs_match_calendar_and_reject_invalid_ranges() {
        let input=RangeInput {minimum_mb:"1".into(),maximum_mb:"2".into(),
            modified_from:"2020-07-02".into(),modified_through:"2020-07-02".into(),
            minimum_hits:"0".into(),maximum_hits:"10".into(),..Default::default()};
        let range=input.parse_in(&chrono::Utc).unwrap().unwrap();
        assert_eq!((range.minimum_bytes,range.maximum_bytes),(Some(1_048_576),Some(2_097_152)));
        assert_eq!((range.minimum_hits,range.maximum_hits),(Some(0),Some(10)));
        assert_eq!(range.modified_through_ticks.unwrap()-range.modified_from_ticks.unwrap(),863_999_999_999);
        let reopened=RangeInput::from_range_in(Some(&range),&chrono::Utc).unwrap();
        assert_eq!(reopened.parse_in(&chrono::Utc).unwrap(),Some(range));
        let one_byte=Range {minimum_bytes:Some(1),..Default::default()};
        assert_eq!(RangeInput::from_range_in(Some(&one_byte),&chrono::Utc).unwrap().parse_in(&chrono::Utc).unwrap(),Some(one_byte));
        assert!(RangeInput {minimum_mb:"2".into(),maximum_mb:"1".into(),..Default::default()}.parse_in(&chrono::Utc).is_err());
        assert!(RangeInput {minimum_hits:"-1".into(),..Default::default()}.parse_in(&chrono::Utc).is_err());
        assert!(RangeInput {modified_from:"2020-02-30".into(),..Default::default()}.parse_in(&chrono::Utc).is_err());
        assert!(RangeInput::default().parse_in(&chrono::Utc).unwrap().is_none());
        let draft=Draft {view:1,range_input:Some(RangeInput {minimum_mb:"2".into(),maximum_mb:"1".into(),..Default::default()}),..Default::default()};
        assert!(Query::parse(draft.clone()).is_err());
        assert_eq!(draft.range_input.unwrap().minimum_mb,"2");
    }
    #[test]
    fn applying_range_preserves_other_filters_and_boundary() {
        let mut original=Query::parse(Draft {view:1,path:"报告".into(),extensions:"txt".into(),
            marks:[false,true,false,false],advanced:Advanced {rule_ids:vec!["rule-a".into()],
                text_filters:vec![TextFilter {field:"Name".into(),relation:"All".into(),terms:vec!["季度".into()]}],
                ..Default::default()},..Default::default()}).unwrap();
        original.use_mark_boundary(Some(7));
        let changed=original.with_range(RangeInput {minimum_hits:"2".into(),..Default::default()}).unwrap();
        let page=changed.request("job",Some(9),None,50);
        assert_eq!(page["filter"],"报告");
        assert_eq!(page["extensions"],json!([".txt"]));
        assert_eq!(page["ruleIds"],json!(["rule-a"]));
        assert_eq!(page["textFilters"][0]["terms"],json!(["季度"]));
        assert_eq!(page["annotationFilter"]["boundary"],7);
        assert_eq!(page["range"]["minimumHits"],2);
        assert!(original.with_range(RangeInput {minimum_hits:"3".into(),maximum_hits:"2".into(),..Default::default()}).is_err());
        assert!(original.request("job",Some(9),None,50).get("range").is_none());
    }
    #[test]
    fn applying_view_preserves_advanced_filters_unless_cleared() {
        let mut original=Query::parse(Draft {view:1,marks:[false,true,false,false],
            advanced:Advanced {rule_ids:vec!["rule-a".into()],
                text_filters:vec![TextFilter {field:"Name".into(),relation:"Any".into(),terms:vec!["报告".into()]}],
                ..Default::default()},..Default::default()}).unwrap();
        original.use_mark_boundary(Some(4));
        let draft=Draft {view:1,sort:3,marks:original.draft.marks,
            range_input:Some(RangeInput {minimum_hits:"1".into(),..Default::default()}),..Default::default()};
        let page=original.with_view_draft(draft.clone(),false).unwrap().request("job",Some(9),None,50);
        assert_eq!(page["ruleIds"],json!(["rule-a"]));
        assert_eq!(page["textFilters"][0]["terms"],json!(["报告"]));
        assert_eq!(page["range"]["minimumHits"],1);
        assert_eq!(page["annotationFilter"]["boundary"],4);
        let cleared=original.with_view_draft(Draft {view:1,..Default::default()},true).unwrap().request("job",Some(9),None,50);
        assert!(cleared.get("ruleIds").is_none() && cleared.get("textFilters").is_none());
        assert!(cleared.get("annotationFilter").is_none());
    }
    #[test]
    fn advanced_filters_bind_to_found_view_and_validate_boundaries() {
        let advanced=Advanced {
            rule_ids: vec!["rule-a".into()],
            range: Some(Range { minimum_bytes:Some(32), maximum_hits:Some(2), ..Default::default() }),
            text_filters: vec![TextFilter { field:"Name".into(),relation:"All".into(),terms:vec!["报告".into()] }],
        };
        let q=Query::parse(Draft {view:1,advanced:advanced.clone(),..Default::default()}).unwrap();
        let page=q.request("job",Some(8),Some("next"),50);
        assert_eq!(page["ruleIds"],json!(["rule-a"]));
        assert_eq!(page["range"]["minimumBytes"],32);
        assert_eq!(page["range"]["maximumHits"],2);
        assert_eq!(page["textFilters"],json!([{"field":"Name","relation":"All","terms":["报告"]}]));
        let other=Query::parse(Draft {view:2,advanced:advanced.clone(),..Default::default()}).unwrap().request("job",Some(8),None,50);
        assert!(other.get("range").is_none() && other.get("ruleIds").is_none() && other.get("textFilters").is_none());
        let mut bad=advanced.clone(); bad.range.as_mut().unwrap().maximum_bytes=Some(31);
        assert!(Query::parse(Draft {advanced:bad,..Default::default()}).is_err());
        let mut bad=advanced; bad.text_filters[0].terms=vec!["x".repeat(1025)];
        assert!(Query::parse(Draft {advanced:bad,..Default::default()}).is_err());
        let q=Query::parse(Draft {view:1,advanced:Advanced {range:Some(Range::default()),..Default::default()},..Default::default()}).unwrap();
        assert!(q.request("job",None,None,50).get("range").is_none());
    }
    #[test]fn historical_folder_filters_preserve_case_and_only_apply_to_found_rows(){
        assert_eq!(historical_folder(r"C:\QA\Child\").as_deref(),Some(r"C:\QA\Child"));
        assert_eq!(historical_folder(r"C:\").as_deref(),Some(r"C:\"));
        assert!(historical_folder(r"C:\QA\..\Other").is_none());
        assert!(historical_folder(r"\\server\share\QA").is_none());
        let folders=vec![r"C:\QA\lower".to_owned(),r"C:\QA\Lower".to_owned(),r"C:\QA\lower".to_owned()];
        let mut draft=Draft{view:1,folders,..Draft::default()};
        let request=Query::parse(draft.clone()).unwrap().request("job",Some(2),None,10);
        assert_eq!(request["folders"],json!([r"C:\QA\Lower",r"C:\QA\lower"]));
        draft.view=2;
        assert!(Query::parse(draft).unwrap().request("job",Some(2),None,10).get("folders").is_none());
    }
    #[test]
    fn typed_folder_accepts_quoted_local_paths_and_normalizes_components() {
        assert_eq!(typed_folder("  \"C:\\QA\\A\\..\\B\\\"  ").unwrap().as_deref(),Some(r"C:\QA\B"));
        assert_eq!(typed_folder("   ").unwrap(),None);
        assert!(typed_folder(r"\\server\share").is_err());
        assert!(typed_folder(r"C:relative").is_err());
        assert!(typed_folder("C:\\QA\nother").is_err());
    }
    #[test]fn result_query_keeps_scope_and_sort_explicit(){
        let query=Query::parse(Draft{view:1,path:" 目录 ".into(),extensions:"TXT;pdf;.".into(),sort:5,descending:true,..Draft::default()}).unwrap();
        let r=query.request("job",Some(42),Some("old"),50);
        assert_eq!(r["jobId"],"job");assert_eq!(r["boundary"],42);assert_eq!(r["cursor"],"old");
        assert_eq!(r["filter"]," 目录 ");assert_eq!(r["extensions"],json!([".txt",".pdf",""]));
        assert_eq!(r["view"],"Found");assert_eq!(r["sort"],"count");assert_eq!(r["descending"],true);
        assert_eq!(query.label(false),"已找到 · 已筛选 · 匹配次数 ↓");
        let first=query.request("job",Some(42),None,50);assert!(first["cursor"].is_null());
        let refresh=query.request("job",None,None,50);assert!(refresh["boundary"].is_null());
        assert!(query.validate_rows(&json!({"items":[{"match":"Matched"}]})).is_ok());
        assert!(query.validate_rows(&json!({"items":[{"match":"NotMatched"}]})).is_err());
    }
    #[test]
    fn task_view_defaults_and_keeps_found_filters_out_of_other_ranges() {
        assert_eq!(Query::initial(false).view(), "Found");
        assert_eq!(Query::initial(true).view(), "All");
        let mut draft = Draft { view: 1, path: "name".into(), extensions: "TXT".into(), ..Draft::default() };
        for view in [0, 2, 3, 1] {
            draft.view = view;
            let request = Query::parse(draft.clone()).unwrap().request("job", Some(8), None, 50);
            if view == 1 {
                assert_eq!(request["filter"], "name");
                assert_eq!(request["extensions"], json!([".txt"]));
            } else {
                assert!(request["filter"].is_null());
                assert_eq!(request["extensions"], json!([]));
            }
        }
    }
    #[test]fn mark_filter_pins_host_boundary_until_refresh(){
        let mut q=Query::parse(Draft{marks:[false,true,false,true],..Draft::default()}).unwrap();
        let request=q.request("job",Some(7),None,50);
        assert_eq!(request["annotationFilter"],json!({"marks":["Todo","Irrelevant"]}));
        assert!(q.validate_rows(&json!({"items":[]})).is_err());
        assert_eq!(q.response_mark_boundary(&json!({"annotationBoundary":0})).unwrap(),Some(0));
        q.use_mark_boundary(Some(0));
        assert_eq!(q.request("job",Some(7),Some("next"),50)["annotationFilter"]["boundary"],0);
        assert!(q.validate_rows(&json!({"annotationBoundary":1,"items":[]})).is_err());
        q.use_mark_boundary(None);
        assert!(q.validate_rows(&json!({"annotationBoundary":1,"items":[]})).is_ok());
        assert!(Query::default().validate_rows(&json!({"annotationBoundary":1,"items":[]})).is_err());
    }
    #[test]
    fn fresh_filter_query_refreshes_both_boundaries_then_pins_paging() {
        let mut original=Query::parse(Draft {view:1,marks:[false,true,false,false],..Draft::default()}).unwrap();
        original.use_mark_boundary(Some(7));
        let mut fresh=original.with_quick_text("合同".into()).unwrap().fresh_result();
        let first=fresh.request("job",None,None,50);
        assert!(first["boundary"].is_null());
        assert!(first["annotationFilter"].get("boundary").is_none());
        fresh.use_mark_boundary(fresh.response_mark_boundary(&json!({"annotationBoundary":9})).unwrap());
        let next=fresh.request("job",Some(12),Some("next"),50);
        assert_eq!(next["boundary"],12);assert_eq!(next["annotationFilter"]["boundary"],9);
        assert!(fresh.response_mark_boundary(&json!({"annotationBoundary":10})).is_err());
        assert_eq!(original.mark_boundary(),Some(7));
    }
    #[test]fn invalid_queries_cannot_be_sent(){
        for draft in [Draft{view:4,..Draft::default()},Draft{sort:-1,..Draft::default()},Draft{path:"x".repeat(1025),..Draft::default()},Draft{extensions:"*.?".into(),..Draft::default()}]{
            assert!(Query::parse(draft).is_err());
        }
        let q=Query::default();let r=q.request("job",None,None,50);
        assert_eq!(r["view"],"All");assert_eq!(r["sort"],"path");assert!(r["filter"].is_null());
        assert_eq!(r["extensions"],json!([]));
        assert_eq!(q.label(false),"全部");
        assert_eq!(q.label(true),"试用文件");
    }
    #[test]
    fn result_type_filter_obeys_legacy_limit_after_deduplication() {
        let values=(0..64).map(|n|format!("x{n}")).collect::<Vec<_>>();
        let mut draft=Draft {view:1,extensions:values.join(","),..Default::default()};
        assert_eq!(Query::parse(draft.clone()).unwrap().request("job",Some(1),None,10)["extensions"].as_array().unwrap().len(),64);
        draft.extensions.push_str(",X0");
        assert!(Query::parse(draft.clone()).is_ok());
        draft.extensions.push_str(",x64");
        assert!(Query::parse(draft).is_err());
    }
    #[test]
    fn add_and_remove_result_types_preserves_other_filters() {
        let mut query=Query::parse(Draft {view:1,path:"报告".into(),marks:[true,false,false,false],
            advanced:Advanced {rule_ids:vec!["r".into()],..Default::default()},..Default::default()}).unwrap();
        query.use_mark_boundary(Some(7));
        let added=query.add_types("PDF,*.txt；无扩展名 pdf").unwrap();
        assert_eq!(added.type_filters(),[".pdf",".txt",""]);
        let removed=added.remove_type(".txt").unwrap().request("job",Some(9),None,10);
        assert_eq!(removed["extensions"],json!([".pdf",""]));
        assert_eq!(removed["filter"],"报告");assert_eq!(removed["ruleIds"],json!(["r"]));
        assert_eq!(removed["annotationFilter"]["boundary"],7);
        assert!(added.add_types("*.?").is_err());
        assert!(added.remove_type(".missing").is_err());
    }
    #[test]
    fn sort_commits_the_visible_filter_once_without_mutating_the_displayed_page() {
        let mut original=Query::parse(Draft {view:1,path:"旧".into(),sort:1,extensions:"txt".into(),
            marks:[true,false,false,false],..Default::default()}).unwrap();
        original.use_mark_boundary(Some(9));
        let sorted=original.sorted(1,Some(" 中文😀 ".into())).unwrap();
        let page=sorted.request("job",Some(42),None,10);
        assert_eq!(page["filter"]," 中文😀 ");
        assert_eq!(page["sort"],"name");
        assert_eq!(page["descending"],true);
        assert_eq!(page["extensions"],json!([".txt"]));
        assert_eq!(page["annotationFilter"]["boundary"],9);
        assert!(!sorted.sorted(1,None).unwrap().draft.descending);
        let cleared=sorted.sorted(3,Some(String::new())).unwrap();
        assert!(!cleared.draft.descending && cleared.draft.path.is_empty());
        assert_eq!(cleared.sort(),"size");
        assert!(original.sorted(1,Some("字".repeat(1025))).is_err());
        assert!(original.sorted(9,None).is_err());
        assert!(Query::initial(true).sorted(1,Some("误用".into())).is_err());
        assert_eq!(original.draft.path,"旧");
        assert!(!original.draft.descending);
    }
    #[test]
    fn quick_text_preserves_spaces_and_existing_conditions() {
        let mut query=Query::parse(Draft {view:1,extensions:"txt".into(),marks:[true,false,false,false],
            advanced:Advanced {rule_ids:vec!["r".into()],..Default::default()},..Default::default()}).unwrap();
        query.use_mark_boundary(Some(7));
        let changed=query.with_quick_text(" 报告 ".into()).unwrap().request("job",Some(9),None,10);
        assert_eq!(changed["filter"]," 报告 ");assert_eq!(changed["extensions"],json!([".txt"]));
        assert_eq!(changed["ruleIds"],json!(["r"]));assert_eq!(changed["annotationFilter"]["boundary"],7);
        assert_eq!(quick_tag("  "),"名称或路径：空白（2个字符）");
        assert_eq!(quick_tag(""),"");
        assert_eq!(quick_tag(" 报告"),"名称或路径：（开头有空白） 报告");
        assert_eq!(quick_tag("报告　"),"名称或路径：（末尾有空白）报告　");
        assert_eq!(quick_tag(" 报告 "),"名称或路径：（首尾有空白） 报告 ");
        assert_eq!(quick_tag(&"😀".repeat(513)),"名称或路径：文字过长，请缩短");
        assert!(query.with_quick_text("报告".into()).unwrap().has_found_filters());
        assert!(!query.with_quick_text("报告".into()).unwrap().without_filters().has_found_filters());
        assert!(query.with_quick_text("x".repeat(1025)).is_err());
        assert!(query.request("job",Some(9),None,10)["filter"].is_null());
    }
    #[test]
    fn advanced_filters_do_not_misreport_filtered_total_as_all() {
        let response=json!({"foundTotal":100,"undeterminedTotal":12});
        for advanced in [Advanced {rule_ids:vec!["r".into()],..Default::default()},
            Advanced {range:Some(Range {minimum_bytes:Some(1),..Default::default()}),..Default::default()},
            Advanced {text_filters:vec![TextFilter {field:"Name".into(),relation:"Any".into(),terms:vec!["甲".into()]}],..Default::default()}] {
            let query=Query::parse(Draft {view:1,advanced,..Default::default()}).unwrap();
            assert_eq!(query.unfiltered_total(2,&response),Some(100));
            assert_eq!(query.unfiltered_total(2,&json!({})),None);
        }
        let query=Query::parse(Draft {view:2,advanced:Advanced {rule_ids:vec!["r".into()],..Default::default()},..Default::default()}).unwrap();
        assert_eq!(query.unfiltered_total(12,&response),Some(12));
        let marked=Query::parse(Draft {view:2,marks:[true,false,false,false],..Default::default()}).unwrap();
        assert_eq!(marked.unfiltered_total(2,&response),Some(12));
    }
}
