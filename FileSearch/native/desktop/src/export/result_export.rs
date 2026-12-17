//! Complete frozen-result export. The page source is the existing Host,
//! not the currently realized UI rows. Opt-in statistics are a separate observation.
use super::{require,field,count,Result,result_page::Page,result_query::Query,archive_open::Identity,
    owned_client::{Peer,RejectedCommand},package_entry::{plain,sha256,Digest,safe_relative},
    profile_copy::{DirectoryBinding,require_absent},result_recheck::{self,Outcome},result_save_copy,search_scope::Policy};
use serde_json::{json,Value};
use std::{collections::{HashMap,HashSet},ffi::c_void,fs::{self,File,OpenOptions},io::{self,BufWriter,Read,Seek,SeekFrom,Write},
    os::windows::{ffi::OsStrExt,fs::OpenOptionsExt,io::AsRawHandle},path::{Path,PathBuf},
    sync::atomic::{AtomicBool,Ordering},time::{SystemTime,UNIX_EPOCH}};

const EXPORT_PAGE_SIZE:usize=50;
const MAX_ROWS:u64=100_000;
const MAX_BYTES:u64=1024*1024*1024;
#[derive(Clone,Copy)]
pub(super) enum Format{Csv,Tsv,Jsonl,ReportText,ReportJsonl,Zip,Folder,SourceJsonl,KeywordSummary,KeywordsByFile,Conditions,Activity,Workspace,IndexSnapshot,RuleText,RuleExamples,Styled(super::report_layout::Style),Locations}
impl Format{
    pub fn parse(index:i32)->Result<Self>{
        use super::report_layout::Style;
        match index{0=>Ok(Self::Csv),1=>Ok(Self::Tsv),2=>Ok(Self::Jsonl),3=>Ok(Self::ReportText),4=>Ok(Self::ReportJsonl),5=>Ok(Self::Zip),6=>Ok(Self::Folder),7=>Ok(Self::SourceJsonl),8=>Ok(Self::KeywordSummary),9=>Ok(Self::KeywordsByFile),
            10=>Ok(Self::Styled(Style::Grouped)),11=>Ok(Self::Styled(Style::Csv)),12=>Ok(Self::Styled(Style::Tsv)),13=>Ok(Self::Styled(Style::Xml)),14=>Ok(Self::Styled(Style::Html)),15=>Ok(Self::Locations),_=>Err("未知导出格式".into())}
    }
    pub fn extension(self)->&'static str{match self{Self::Csv=>"csv",Self::Tsv=>"tsv",Self::Jsonl|Self::ReportJsonl|Self::SourceJsonl|Self::KeywordSummary|Self::KeywordsByFile=>"jsonl",Self::ReportText|Self::RuleText|Self::Locations=>"txt",Self::Zip=>"zip",Self::Folder=>"",Self::Conditions|Self::RuleExamples=>"json",Self::Workspace=>"fsw",Self::IndexSnapshot=>"flidx",Self::Activity=>"fsactivity",Self::Styled(style)=>style.extension()}}
    pub fn report(self)->bool{matches!(self,Self::ReportText|Self::ReportJsonl|Self::SourceJsonl|Self::KeywordSummary|Self::KeywordsByFile|Self::Styled(_))}
    pub fn keywords(self)->bool{matches!(self,Self::KeywordSummary|Self::KeywordsByFile)}
    pub fn supports_annotations(self)->bool{matches!(self,Self::Csv|Self::Tsv|Self::Styled(_))}
    pub fn copies(self)->bool{matches!(self,Self::Zip|Self::Folder)}
    pub fn folder(self)->bool{matches!(self,Self::Folder)}
    fn separator(self)->u8{if matches!(self,Self::Tsv){b'\t'}else{b','}}
}
pub(super) struct Snapshot{
    pub job:String,pub boundary:u64,pub query:Query,pub total:Option<u64>,
    pub selected:Option<super::result_selection::Selected>,
    pub ordered:Option<OrderedRows>,
    pub annotation_boundary:Option<u64>,
}

pub(super) struct OrderedRows {
    file: File,
    records: Vec<(u64, usize)>,
}

impl Snapshot {
    pub(super) fn prepare_selection(&mut self,parent:&Path,cancel:&AtomicBool,
        mut fetch:impl FnMut(Value)->Result<Value>)->Result<()> {
        let Some(selected)=&self.selected else { return Ok(()); };
        let Some(order)=&selected.order else { return Ok(()); };
        let query=Query::parse(super::result_query::Draft { sort:6, ..Default::default() })?;
        let source=Snapshot { job:self.job.clone(), boundary:self.boundary, query,
            total:None, selected:None, ordered:None, annotation_boundary:None };
        let mut pager=Pager::new(&source);
        pager.selection_scan_sequence=Some(0);
        let mut file=super::result_report::scratch(parent)?;
        let mut found=HashMap::with_capacity(order.len());
        let mut bytes=0;
        while !pager.finished && found.len()<order.len() {
            let (page,response)=pager.next(cancel,&mut fetch)?;
            for (item,row) in page.items.iter().zip(response["items"].as_array().unwrap()) {
                if !super::result_selection::project(selected,item)? { continue; }
                cancelled(cancel)?;
                let record=serde_json::to_vec(row)?;
                let next=bytes+record.len() as u64;
                require(next<=256*1024*1024,"已选结果暂存超过 256 MiB，请减少选择。")?;
                file.write_all(&record)?;
                require(found.insert(item.id.clone(),(bytes,record.len())).is_none(),"导出结果身份重复或无效")?;
                bytes=next;
            }
        }
        let records=order.iter().map(|id|found.remove(id).ok_or("已选结果缺失，请刷新后重新选择。"))
            .collect::<std::result::Result<Vec<_>,_>>()?;
        self.ordered=Some(OrderedRows { file, records });
        Ok(())
    }
}
pub(super) fn cancelled(flag:&AtomicBool)->Result<()>{
    if flag.load(Ordering::Acquire){Err(io::Error::new(io::ErrorKind::Interrupted,"已取消导出").into())}else{Ok(())}
}
fn within(path:&Path,root:&Path)->bool{
    Path::new(&path.to_string_lossy().to_lowercase()).starts_with(Path::new(&root.to_string_lossy().to_lowercase()))
}
pub(super) fn qa_directory(root:&Path)->Result<PathBuf>{
    let _root=DirectoryBinding::open(root)?;
    let path=root.join("exports");
    match fs::create_dir(&path){Ok(())=>{},Err(e) if e.kind()==io::ErrorKind::AlreadyExists=>{},Err(e)=>return Err(e.into())}
    Ok(DirectoryBinding::open(&path)?.path)
}
pub(super) fn destination(root:&Path,policy:&Policy,folder:&str,name:&str,format:Format)->Result<Destination>{
    let dest=checked_destination(root,policy,DirectoryBinding::open(Path::new(folder))?,name,format)?;
    require_absent(&dest.target)?;
    Ok(dest)
}
fn checked_destination(root:&Path,policy:&Policy,parent:DirectoryBinding,name:&str,format:Format)->Result<Destination>{
    require(!name.is_empty()&&name.encode_utf16().count()<=240&&safe_relative(name)&&!name.contains('/'),
        "请输入合法的新文件名，不包含目录或保留设备名")?;
    require(format.folder()||Path::new(name).extension().and_then(|v|v.to_str()).is_some_and(|v|v.eq_ignore_ascii_case(format.extension())),
        "文件名扩展名须与导出格式一致")?;
    if policy.preview(){
        policy.check_local(&parent.path)?;
    }else{
        require(parent.path==root.join("exports"),"开发版仅允许专用导出目录")?;
    }
    let target=parent.path.join(name);
    require(target.as_os_str().encode_wide().count()<=32760&&!within(&target,&root.join("data")),"导出位置无效")?;
    Ok(Destination{parent,target,replacement:None})
}
pub(super) struct Destination{parent:DirectoryBinding,target:PathBuf,replacement:Option<Replacement>}
struct Replacement { original: Identity, data: PathBuf }
pub(super) struct FileTarget { pub folder: String, pub name: String, pub approved: Option<(DirectoryBinding, Identity)> }
pub(super) enum Target { File(FileTarget), Clipboard }

impl FileTarget {
    pub(super) fn destination(self,root:&Path,policy:&Policy,data:&Path,format:Format)->Result<Destination>{
        let Some((parent, original)) = self.approved else {
            return destination(root,policy,&self.folder,&self.name,format);
        };
        require(!format.folder() && parent.path == Path::new(&self.folder), "导出位置已变化，请重新选择。")?;
        let mut dest = checked_destination(root,policy,parent,&self.name,format)?;
        require(result_save_copy::stamp(&dest.target)? == Some(original), "目标文件已变化，请重新选择并确认保存位置。")?;
        dest.replacement = Some(Replacement { original, data: data.to_owned() });
        Ok(dest)
    }
}

impl Destination {
    pub(super) fn approved_identity(&self)->Option<Identity>{ self.replacement.as_ref().map(|value| value.original) }

    pub(super) fn protect_sources(&self,roots:&[PathBuf])->Result<()> {
        let Some(original)=self.approved_identity() else { return Ok(()); };
        let actual=self.parent.physical_path().join(self.target.file_name().ok_or("导出文件名无效。")?);
        for root in roots {
            let overlaps=if plain(root)?.is_dir() {
                within(&self.target,root) || within(&actual,DirectoryBinding::open_scan(root)?.physical_path())
            } else {
                within(&self.target,root) || result_save_copy::stamp(root)?.is_some_and(|identity| original.same_file(&identity))
            };
            require(!overlaps,"导出位置与源文件或软件数据重合，请另选一个文件名或位置。")?;
        }
        Ok(())
    }
}

pub(super) fn protection_roots(peer:&mut Peer,request:&Value,cancel:&AtomicBool)->Result<Vec<PathBuf>>{
    let mut request=request.clone();
    let mut seen=HashSet::new();
    loop {
        cancelled(cancel)?;
        let roots=request["roots"].as_array().ok_or("扫描来源无法确认，请重新选择记录后导出。")?;
        let scope=&request["resultScope"];
        if scope.is_null() {
            require(!roots.is_empty(),"扫描来源无法确认，请重新选择记录后导出。")?;
            return roots.iter().map(|value| {
                let path=PathBuf::from(value.as_str().ok_or("扫描来源无法确认。")?);
                require(super::search_scope::local_absolute(&path),"扫描来源不是有效的本机路径。")?;
                Ok(path)
            }).collect();
        }
        let job=field(scope,"sourceJobId")?;
        let boundary=count(scope,"boundary")?;
        require(roots.is_empty() && seen.insert(job.to_owned()),"扫描来源记录无法确认，请重新选择记录后导出。")?;
        let parent=peer.call("status",json!({"jobId":job}))?;
        require(parent["id"]==job && count(&parent,"lastSequence")?>=boundary,"扫描来源记录无法确认，请重新选择记录后导出。")?;
        request=parent["request"].clone();
    }
}
#[derive(Debug)]
pub(super) struct TemporaryFileCreationError(Box<dyn std::error::Error>);
impl std::fmt::Display for TemporaryFileCreationError {
    fn fmt(&self, output: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        std::fmt::Display::fmt(&self.0, output)
    }
}
impl std::error::Error for TemporaryFileCreationError {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> { Some(self.0.as_ref()) }
}
#[link(name="kernel32")]
extern "system"{
    fn SetFileInformationByHandle(file:*mut c_void,class:u32,info:*const c_void,size:u32)->i32;
}
#[repr(C)]
struct RenameInfo{replace:u8,root:*mut c_void,name_length:u32,name:[u16;1]}
pub(super) struct Temporary{pub(super) file:File,path:PathBuf,settled:bool}
impl Temporary{
    fn create(parent:&Path)->Result<Self>{
        let stamp=SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
        let path=parent.join(format!(".searchtool-export-{}-{stamp}.tmp",std::process::id()));
        Self::create_at(path)
    }
    pub(super) fn create_at(path:PathBuf)->Result<Self>{
        // GENERIC_WRITE | DELETE | FILE_READ_ATTRIBUTES. Keep the original
        // handle exclusively through rename or cleanup.
        let file=OpenOptions::new().write(true).access_mode(0x40010080).share_mode(0)
            .custom_flags(0x00200000).create_new(true).open(&path)?;
        Ok(Self{file,path,settled:false})
    }
    pub(super) fn remove(&mut self)->Result<()>{
        let yes:u8=1;
        if unsafe{SetFileInformationByHandle(self.file.as_raw_handle(),4,(&yes as *const u8).cast(),1)}==0{
            return Err(io::Error::last_os_error().into());
        }
        self.settled=true;Ok(())
    }
    pub(super) fn publish(&mut self,target:&Path)->Result<()>{
        self.publish_replacing(target,false)
    }
    pub(super) fn publish_replacing(&mut self,target:&Path,replace:bool)->Result<()>{
        rename_handle_mode(&self.file,target,replace)?;
        self.settled=true;Ok(())
    }
    pub(super) fn is_published(&self)->bool{self.settled}
}
pub(super) fn rename_handle(file:&File,target:&Path)->Result<()>{
    rename_handle_mode(file,target,false)
}
fn rename_handle_mode(file:&File,target:&Path,replace:bool)->Result<()>{
        let mut wide=vec![92u16,92,63,92];
        wide.extend(target.as_os_str().encode_wide().map(|c|if c==47{92}else{c}));
        let bytes=wide.len()*2;
        let offset=std::mem::offset_of!(RenameInfo,name);
        let size=(offset+bytes+2).max(std::mem::size_of::<RenameInfo>());
        let mut buffer=vec![0usize;size.div_ceil(std::mem::size_of::<usize>())];
        let ptr=buffer.as_mut_ptr().cast::<u8>();
        unsafe{
            ptr.add(std::mem::offset_of!(RenameInfo,replace)).write(u8::from(replace));
            ptr.add(std::mem::offset_of!(RenameInfo,name_length)).cast::<u32>().write(bytes as u32);
            std::ptr::copy_nonoverlapping(wide.as_ptr(),ptr.add(offset).cast::<u16>(),wide.len());
            if SetFileInformationByHandle(file.as_raw_handle(),3,ptr.cast(),size as u32)==0{return Err(io::Error::last_os_error().into());}
        }
        Ok(())
}
impl Drop for Temporary{fn drop(&mut self){if !self.settled{let _=self.remove();}}}
pub(super) fn write_setting(target:&Path,temp:PathBuf,bytes:&[u8],replace:bool,confirm:impl FnOnce()->Result<()>)->Result<()>{
    let mut staged=Temporary::create_at(temp)?;
    let result=(||->Result<()>{
        staged.file.write_all(bytes)?;
        staged.file.sync_all()?;
        confirm()?;
        rename_handle_mode(&staged.file,target,replace)?;
        staged.settled=true;
        Ok(())
    })();
    if let Err(error)=result{
        if let Err(cleanup)=staged.remove(){return Err(format!("{error}；规则整理暂存文件清理未确认：{cleanup}").into());}
        return Err(error);
    }
    Ok(())
}
enum Writer<'a> {
    File(BufWriter<&'a File>),
    Clipboard { text: &'a mut String, characters: usize },
}

pub(super) struct Output<'a>{writer:Writer<'a>,bytes:u64,hash:Digest,limit:u64}
impl<'a> Output<'a>{
    pub fn new(file:&'a File)->Result<Self>{Self::with_limit(file,MAX_BYTES)}
    pub fn with_limit(file:&'a File,limit:u64)->Result<Self>{
        require(limit<=super::zip_stream::OUTPUT_LIMIT,"导出容量设置无效")?;
        Ok(Self{writer:Writer::File(BufWriter::with_capacity(64*1024,file)),bytes:0,hash:Digest::new()?,limit})
    }
    pub fn clipboard(text: &'a mut String) -> Result<Self> {
        require(text.is_empty(), "剪贴板输出应从空文本开始。")?;
        Ok(Self { writer: Writer::Clipboard { text, characters: 0 }, bytes: 0, hash: Digest::new()?, limit: MAX_BYTES })
    }
    fn is_clipboard(&self) -> bool { matches!(self.writer, Writer::Clipboard { .. }) }
    pub fn bom(&mut self) -> Result<()> {
        if self.is_clipboard() { Ok(()) } else { self.write(&[0xef, 0xbb, 0xbf]) }
    }
    pub fn write(&mut self,bytes:&[u8])->Result<()>{
        let next=self.bytes.checked_add(bytes.len() as u64).ok_or("导出字节数溢出")?;
        require(next<=self.limit,"导出超过当前格式的容量预算，请缩小筛选范围")?;
        match &mut self.writer {
            Writer::File(file) => file.write_all(bytes)?,
            Writer::Clipboard { text, characters } => {
                let value = std::str::from_utf8(bytes)?;
                require(!value.contains('\0'), "内容包含无效文字，请改为导出文件。")?;
                *characters += value.encode_utf16().count();
                require(*characters <= super::result_clipboard::MAX_CHARACTERS, "内容过多，请缩小范围或导出为文件。")?;
                text.push_str(value);
            }
        }
        self.hash.update(bytes)?;self.bytes=next;Ok(())
    }
    pub fn line(&mut self,value:&Value)->Result<()>{
        self.write(&serde_json::to_vec(value)?)?;self.write(b"\n")
    }
    pub fn finish(mut self)->Result<(u64,String)>{self.flush()?;Ok((self.bytes,self.hash.finish()?))}
}
impl Write for Output<'_>{
    fn write(&mut self,bytes:&[u8])->io::Result<usize>{
        Output::write(self,bytes).map_err(|e|io::Error::other(e.to_string()))?;Ok(bytes.len())
    }
    fn flush(&mut self)->io::Result<()>{match &mut self.writer{Writer::File(file)=>file.flush(),Writer::Clipboard{..}=>Ok(())}}
}
fn text_field(row:&Value,key:&str)->Result<String>{
    if row[key].is_null(){Ok(String::new())}else{Ok(field(row,key)?.to_owned())}
}
// Preserve the raw source identity as data, not a local path to open.
// Spreadsheet cells quote every value and neutralize formula prefixes.
fn quote(out:&mut Vec<u8>,value:&str){
    out.push(b'"');
    if needs_formula_prefix(value){out.push(b'\'');}
    for b in value.bytes(){out.push(b);if b==b'"'{out.push(b'"');}}
    out.push(b'"');
}
pub(super) fn formula_initial(ch:char)->bool{"=+-@＝＋－＠".contains(ch)}
pub(super) fn needs_formula_prefix(value:&str)->bool{
    value.starts_with(['\t','\r','\n'])||value.trim_start().chars().next().is_some_and(formula_initial)
}
pub(super) fn table_row(output:&mut Output<'_>,separator:u8,cells:impl IntoIterator<Item=String>,buffer:&mut Vec<u8>)->Result<()>{
    buffer.clear();
    for (index,cell) in cells.into_iter().enumerate(){
        if index>0{buffer.push(separator);}
        quote(buffer,&cell);
    }
    buffer.extend_from_slice(b"\r\n");output.write(buffer)
}
const HEADERS:[&str;23]=["名称","来源路径","项目类型","内部成员原名","内部成员身份JSON","大小（字节）","匹配状态","覆盖状态","命中次数原值","计数完整原值","显示提示","说明","规则结论JSON","修改时间","创建时间","访问时间","检查序号","任务ID","结果ID","快照边界","来源SHA256","读取器","按需统计及复核JSON"];
const CLIPBOARD_HEADERS: [&str; 10] = ["名称", "路径", "大小", "命中次数", "状态", "说明", "规则结论", "计数完整", "检查序号", "项目类型"];
const TIME_HEADERS: [&str; 3] = ["修改时间", "创建时间", "访问时间"];
const STATISTICS_HEADERS:[&str;7]=["统计命中次数","统计状态","统计说明","统计规则结论","统计完整","统计记录","统计时间"];
fn table_cells(row:&Value,label:&str,boundary:u64)->Result<Vec<String>>{
    let archive=&row["archiveMember"];let mail=&row["mailAttachment"];
    require(archive.is_null()||mail.is_null(),"结果同时含两种内部成员身份")?;
    let (kind,name,identity)=if !archive.is_null(){
        require(archive.is_object()&&archive["containerPath"]==row["path"],"压缩包成员身份不一致")?;
        ("压缩包成员",field(archive,"entryName")?.to_owned(),serde_json::to_string(archive)?)
    }else if !mail.is_null(){
        require(mail.is_object()&&mail["messagePath"]==row["path"],"邮件附件身份不一致")?;
        ("邮件附件",field(mail,"name")?.to_owned(),serde_json::to_string(mail)?)
    }else{(if row["isDirectory"]==true{"文件夹"}else{"文件"},String::new(),String::new())};
    Ok(vec![field(row,"name")?.into(),field(row,"path")?.into(),kind.into(),name,identity,
        row["size"].as_i64().ok_or("结果大小无效")?.to_string(),field(row,"match")?.into(),field(row,"coverage")?.into(),
        count(row,"matchCount")?.to_string(),row["countComplete"].as_bool().ok_or("计数状态无效")?.to_string(),label.into(),
        text_field(row,"reason")?,serde_json::to_string(&row["ruleResults"])?,text_field(row,"modified")?,text_field(row,"createdUtc")?,
        text_field(row,"accessedUtc")?,count(row,"sequence")?.to_string(),field(row,"jobId")?.into(),field(row,"id")?.into(),
        boundary.to_string(),text_field(row,"sourceHash")?,text_field(row,"provider")?,
        serde_json::to_string(&json!({"deferredSearch":row["deferredSearch"],"recheck":row["recheck"]}))?])
}

struct StatisticsRule<'a>{name:&'a str,name_only:bool,legacy_count:bool,split_body:bool}
struct StatisticsRules<'a>{rules:HashMap<&'a str,StatisticsRule<'a>>,counting_notice:String}
impl<'a> StatisticsRules<'a>{
    fn read(request:&'a Value)->Result<Self>{
        let mut rules=HashMap::new();
        let mut legacy=Vec::new();
        let mut insert=|id:&'a str,name:&'a str,name_only:bool,condition:&Value|{
            let legacy_count=condition["type"]=="LegacyMatchedRows";
            if legacy_count&&!name_only{legacy.push(name);}
            let split_body=condition["includeFileName"]==true||condition["includeFolderPath"]==true;
            require(rules.insert(id,StatisticsRule{name,name_only,legacy_count,split_body}).is_none(),
                "原统计规则身份重复")
        };
        if !request["content"].is_null(){insert("","本次查找",false,&request["content"])?;}
        let selected=request["selectedRules"].as_array().ok_or("原统计规则列表无法确认")?;
        for rule in selected{
            let id=field(rule,"id")?;
            require(!id.is_empty(),"原统计规则身份无效")?;
            insert(id,field(rule,"name")?,rule["nameOnly"]==true,&rule["condition"])?;
        }
        let counting_notice=if legacy.is_empty(){String::new()}else{
            format!("计数方式（{}）：仅统计符合整行条件的命中，同一位置不重复计算。",legacy.join("、"))
        };
        Ok(Self{rules,counting_notice})
    }
}

fn displayed_values(item: &Value, notice: &str, source: &StatisticsRules<'_>) -> Result<([String; 5], bool)> {
    let count_value=count(item,"matchCount")?;
    let complete=item["countComplete"].as_bool().ok_or("统计完整状态无效")?;
    let rules=item["ruleResults"].as_array().ok_or("统计规则结论无效")?;
    let coverage=field(item,"coverage")?;
    let name_only=item["provider"]=="名称条件";
    let file_hash=item["provider"]=="文件校验";
    let directory=item["isDirectory"]==true;
    let has_body=!directory&&!name_only&&!file_hash&&coverage!="Excluded";
    let reason=text_field(item,"reason")?;
    let changed=item["changedDuringRead"]==true||matches!(reason.as_str(),"读取时文件发生变化，请重新检查。"|
        "读取时文件发生变化，请重新检查。 临时加密快照未能确认清理，请检查系统临时目录。");
    let unconfirmed=complete&&rules.iter().any(|rule|rule["countComplete"]!=true);
    let sheet=item["provider"]=="document:segments-v1"
        &&matches!(item["extension"].as_str(),Some(".xlsx"|".xlsm"|".xltx"|".xltm"|".xls"|".xlt"|".ods"))
        &&!item["scanLayoutIdentity"].as_str().is_some_and(|layout|layout.starts_with("v2:"));
    let count_unavailable=changed||unconfirmed||sheet&&count_value>0;
    let unread=matches!(coverage,"Unreadable"|"NotScanned");
    let uncounted_legacy=rules.iter().any(|rule|rule["countComplete"]==false
        &&rule["ruleId"].as_str().and_then(|id|source.rules.get(id)).is_some_and(|rule|rule.legacy_count));
    let hits=if !has_body||count_unavailable||uncounted_legacy||count_value==0&&(!complete||unread){
        String::new()
    }else{count_value.to_string()};
    let state=if coverage=="Excluded"{"已排除"}else{match field(item,"match")?{
        "Matched"=>"已找到","Undetermined"=>"待确认","NotMatched"=>"不符合",_=>return Err("统计匹配状态无效".into()),
    }};
    let count_notice=if !changed&&has_body&&unconfirmed{
        if uncounted_legacy{"词表规则的命中次数未确定，请重新检查。"}else{"部分规则的命中次数未确定，无法确认总次数，请重新检查。"}
    }else if sheet&&count_value>0{"原值与显示值可能分别计数，命中次数未确定。"}else{""};
    let lower=if has_body&&!complete&&!changed&&!sheet&&count_value>0{
        format!("已确认至少 {count_value} 处，其他命中次数尚未确定。")
    }else{String::new()};
    let details=[reason.as_str(),count_notice,lower.as_str(),source.counting_notice.as_str()]
        .into_iter().filter(|text|!text.is_empty()).collect::<Vec<_>>().join("\r\n");
    let explanation=[notice,details.as_str()].into_iter().filter(|text|!text.is_empty()).collect::<Vec<_>>().join(" ");
    let conclusions=if coverage=="Excluded"{"未读取正文，未判断规则".into()}else{
        rules.iter().map(|result|->Result<String>{
            let Some(rule)=source.rules.get(field(result,"ruleId")?) else{return Ok("归属未记录".into());};
            let state=match field(result,"match")?{
                "Matched"=>"符合","NotMatched"=>"不符合","Undetermined"=>"不能确认",_=>return Err("统计规则匹配状态无效".into()),
            };
            let matched=count(result,"matchCount")?;
            let exact=result["countComplete"].as_bool().ok_or("统计规则完整状态无效")?;
            let detail=if rule.name_only{"（仅名称条件）".into()}
                else if name_only{"（未应用内容条件）".into()}
                else if file_hash{"（文件校验）".into()}
                else if changed{format!("，读取时文件变化，曾观察到{matched}处，当前次数未确定")}
                else if unread&&matched==0{"，正文未读取".into()}
                else if rule.legacy_count{
                    let count=if sheet&&matched>0{format!("已读取内容位置{matched}处（原值与显示值可能分别计数，命中次数未确定）")}
                        else if exact{format!("正文{matched}次")}else{"正文命中次数尚未确定".into()};
                    format!("，仅统计符合条件的命中，{count}")
                }else if !exact&&matched==0{
                    let body=if rule.split_body{"正文"}else{""};
                    format!("，{body}命中次数尚未确定")
                }else if sheet&&matched>0{format!("，已读取内容位置{matched}处（原值与显示值可能分别计数，命中次数未确定）")}
                else{
                    let body=if rule.split_body{"正文"}else{""};
                    let lower=if exact{""}else{"至少"};
                    format!("，{body}{lower}{matched}次")
                };
            Ok(format!("{}：{state}{detail}",rule.name))
        }).collect::<Result<Vec<_>>>()?.join("；")
    };
    let completeness=if !has_body{""}else if count_unavailable{"未确定"}else if complete{"是"}else{"否"};
    let incomplete = has_body && (count_unavailable || !complete || uncounted_legacy);
    Ok(([hits, state.into(), explanation, conclusions, completeness.into()], incomplete))
}

fn statistics_values(item: &Value, notice: &str, source: &StatisticsRules<'_>) -> Result<([String; 7], Option<bool>)> {
    let sequence = count(item, "sequence")?;
    let origin = &item["recheck"];
    let from = count(origin, "fromSequence")?;
    require(from > 0 && from < sequence, "统计记录的原序号无效")?;
    let timestamp = chrono::DateTime::parse_from_rfc3339(field(origin, "observedAt")?)?;
    let ([hits, state, explanation, conclusions, completeness], incomplete) = displayed_values(item, notice, source)?;
    Ok(([hits, state, explanation, conclusions, completeness, sequence.to_string(),
        timestamp.format("%Y-%m-%d %H:%M:%S %:z").to_string()], Some(incomplete)))
}

fn statistics_cells(row:&Value,source:&StatisticsRules<'_>,complete_counts:bool,cancel:&AtomicBool,
    fetch:impl FnOnce(&str,Value)->Result<Value>)->Result<([String;7], Option<bool>)>{
    let pending=|reason:String|([String::new(),String::new(),reason,String::new(),String::new(),String::new(),String::new()], None);
    if row["deferredSearch"].is_null(){
        return if row["recheck"].is_null(){Ok(pending(String::new()))}
            else{statistics_values(row,result_recheck::notice(row),source)};
    }
    if !complete_counts{return Ok(pending("未选择补全命中次数。".into()));}
    let response=result_recheck::complete_with(row,fetch);
    cancelled(cancel)?;
    match response{
        Ok(Outcome::Applied{item,notice})=>statistics_values(&item,&notice,source),
        Ok(Outcome::Superseded{notice})=>Ok(pending(notice)),
        Err(error) if error.downcast_ref::<RejectedCommand>().is_some_and(|rejected|
            matches!(rejected.code.as_str(),"ReadBusy"|"ExclusionUnavailable"|"ReadTimeout"))
            ||error.downcast_ref::<io::Error>().is_some_and(|e|e.kind()==io::ErrorKind::TimedOut)=>
            Ok(pending(format!("本次未补全：{error}"))),
        Err(error)=>Err(error),
    }
}

// Shared by plain result lists and evidence reports; the latter must not
// silently acquire a different snapshot or a weaker cursor guard.
pub(super) struct Pager<'a>{
    snapshot:&'a Snapshot,cursor:Option<String>,total:Option<u64>,seen:HashSet<String>,
    cursors:HashSet<String>,scanned:u64,pub rows:u64,pub pages:u64,pub finished:bool,
    selection_scan_sequence:Option<u64>,
}
impl<'a> Pager<'a>{
    pub fn new(snapshot:&'a Snapshot)->Self{
        Self{snapshot,cursor:None,total:snapshot.total,seen:HashSet::new(),cursors:HashSet::new(),scanned:0,rows:0,pages:0,finished:false,selection_scan_sequence:None}
    }
    pub fn request(&self)->Value{self.snapshot.query.request(&self.snapshot.job,Some(self.snapshot.boundary),self.cursor.as_deref(),EXPORT_PAGE_SIZE)}
    pub fn next(&mut self,cancel:&AtomicBool,fetch:impl FnOnce(Value)->Result<Value>)->Result<(Page,Value)>{
        cancelled(cancel)?;
        if let Some(ordered)=&self.snapshot.ordered {
            require(!self.finished,"导出已到最后一页")?;
            let mut file=&ordered.file;
            let start=self.rows as usize;
            let mut end=start;
            let mut page_bytes=0usize;
            for &(_,size) in ordered.records[start..].iter().take(EXPORT_PAGE_SIZE) {
                if end>start && page_bytes+size>16*1024*1024 { break; }
                page_bytes+=size;
                end+=1;
            }
            let mut items=Vec::with_capacity(end-start);
            let mut bytes=Vec::new();
            for &(offset,size) in &ordered.records[start..end] {
                cancelled(cancel)?;
                file.seek(SeekFrom::Start(offset))?;
                bytes.resize(size,0);
                file.read_exact(&mut bytes)?;
                items.push(serde_json::from_slice::<Value>(&bytes)?);
            }
            let response=json!({"total":ordered.records.len(),"boundary":self.snapshot.boundary,"items":items});
            let page=Page::parse(&response,&self.snapshot.job,Some(self.snapshot.boundary),None,EXPORT_PAGE_SIZE)?;
            self.rows=end as u64;
            self.pages+=1;
            self.finished=end==ordered.records.len();
            Ok((page,response))
        } else {
            let mut response=fetch(self.request())?;
            cancelled(cancel)?;
            let page=self.observe(&mut response)?;
            Ok((page,response))
        }
    }
    pub fn observe(&mut self,response:&mut Value)->Result<Page>{
        require(!self.finished,"导出已到最后一页")?;
        self.snapshot.query.validate_rows(response)?;
        let mut page=Page::parse(response,&self.snapshot.job,Some(self.snapshot.boundary),self.cursor.as_deref(),EXPORT_PAGE_SIZE)?;
        require(self.total.is_none_or(|n|n==page.total)&&(self.selection_scan_sequence.is_some()||page.total<=MAX_ROWS),
            "导出范围变化或超过100000项预算，请缩小筛选范围")?;
        require(self.scanned<=page.total&&page.items.len() as u64<=page.total-self.scanned,"导出结果数量不一致")?;
        for item in &page.items{
            let unique=if let Some(last)=&mut self.selection_scan_sequence {
                let advances=item.sequence>*last;
                *last=item.sequence;
                advances
            } else { self.seen.insert(item.id.clone()) };
            require(item.id.len()<=1024&&unique,"导出结果身份重复或无效")?;
        }
        self.total=Some(page.total);self.pages+=1;self.scanned+=page.items.len() as u64;
        match &page.next{
            None=>{require(self.scanned==page.total,"导出未取得全部结果")?;self.finished=true;},
            Some(next)=>{
                require(self.scanned<page.total&&!page.items.is_empty()&&self.cursors.insert(sha256(next.as_bytes(),next.len() as u64)?),
                    "导出游标重复或结果范围不完整")?;
                self.cursor=Some(next.clone());
            }
        }
        if let Some(selected)=&self.snapshot.selected{
            let mask=page.items.iter().map(|i|super::result_selection::project(selected,i)).collect::<Result<Vec<_>>>()?;
            let mut index=0usize;page.items.retain(|_|{let keep=mask[index];index+=1;keep});
            index=0;page.display.retain(|_|{let keep=mask[index];index+=1;keep});
            index=0;response["items"].as_array_mut().unwrap().retain(|_|{let keep=mask[index];index+=1;keep});
            page.total=selected.len() as u64;
        }
        self.rows+=page.items.len() as u64;
        require(self.rows<=page.total&&(!self.finished||self.rows==page.total),"已选结果缺失或导出总数不一致")?;
        Ok(page)
    }
}
fn stream(mut output:Output<'_>,snapshot:&Snapshot,format:Format,cancel:&AtomicBool,annotations:bool,
    source_request:&Value,complete_counts:bool,
    mut fetch:impl FnMut(&str,Value)->Result<Value>,mut progress:impl FnMut(u64,u64))->Result<Value>{
    require(matches!(format,Format::Csv|Format::Tsv|Format::Jsonl|Format::Locations),"该格式必须使用独立导出流程")?;
    let extended=source_request["deferMatchCounts"]==true&&matches!(format,Format::Csv|Format::Tsv);
    require(!complete_counts||extended,"当前任务和格式无法补全命中次数")?;
    let clipboard_table = output.is_clipboard() && matches!(format, Format::Tsv);
    let statistics = (extended || clipboard_table).then(|| StatisticsRules::read(source_request)).transpose()?;
    let body_conditions = statistics.as_ref().is_some_and(|rules| rules.rules.values().any(|rule| !rule.name_only));
    let mut incomplete = 0u64;
    let mut pager=Pager::new(snapshot);let mut buffer=Vec::with_capacity(4096);
    let mut annotation_boundary=snapshot.annotation_boundary;
    if !matches!(format,Format::Jsonl){ output.bom()?; }
    if matches!(format,Format::Csv|Format::Tsv){
        let columns=if annotations{&super::result_annotations::COLUMNS[..]}else{&[]};
        let statistics=if extended{&STATISTICS_HEADERS[..]}else{&[]};
        if clipboard_table {
            let headers = CLIPBOARD_HEADERS.into_iter().chain(statistics.iter().copied()).chain(TIME_HEADERS)
                .chain(columns.iter().copied()).collect::<Vec<_>>().join("\t");
            output.write(headers.as_bytes())?;
            output.write(b"\r\n")?;
        } else {
            table_row(&mut output,format.separator(),HEADERS.into_iter().chain(statistics.iter().copied())
                .chain(columns.iter().copied()).map(str::to_owned),&mut buffer)?;
        }
    }
    loop{
        let (page,response)=pager.next(cancel,|request| {
            if annotations { super::result_annotations::page_with_sources(fetch("pageAnnotationSources",request)?) }
            else { fetch("page",request) }
        })?;
        if pager.pages==1&&matches!(format,Format::Jsonl){
            output.line(&json!({"kind":"snapshot","version":1,"total":page.total,
                "query":snapshot.query.request(&snapshot.job,Some(snapshot.boundary),None,EXPORT_PAGE_SIZE),
                "selection":super::result_selection::description(snapshot.selected.as_ref())}))?;
        }
        let rows=response["items"].as_array().unwrap();
        let notes=if annotations{
            super::result_annotations::for_export(rows,&mut annotation_boundary,|request|{
                cancelled(cancel)?;
                fetch("resultAnnotationsRead",request)
            })?
        }else{Vec::new()};
        for (index,(row,display)) in rows.iter().zip(&page.display).enumerate(){
            cancelled(cancel)?;
            // The JSONL is a protocol record export, not a claim that
            // stored hit locations contain a complete content report.
            if matches!(format,Format::Jsonl){
                output.line(&json!({"kind":"result","record":row,"displayCount":display.badge}))?;
            }else if matches!(format,Format::Locations){
                let member = super::preview_basis::member_display_path(row);
                let path = member.as_deref().unwrap_or(field(row,"path")?);
                require(!path.trim().is_empty()&&!path.contains(['\r','\n','\0']),
                    "有项目的位置包含换行或无效文字，请改用表格导出。")?;
                output.write(path.as_bytes())?;
                output.write(b"\r\n")?;
            }else{
                let (mut cells, row_incomplete) = if clipboard_table {
                    let source = statistics.as_ref().ok_or("缺少原统计规则。")?;
                    let ([hits, state, explanation, conclusions, complete], row_incomplete) = displayed_values(row, "", source)?;
                    let member = super::preview_basis::member_display_path(row);
                    let path = member.as_deref().unwrap_or(field(row, "path")?);
                    let directory = row["isDirectory"] == true;
                    let size = if directory { String::new() } else { row["size"].as_i64().ok_or("结果大小无效")?.to_string() };
                    let kind = if !row["mailAttachment"].is_null() { "邮件附件" } else if !row["archiveMember"].is_null() { "压缩包内文件" }
                        else if directory { "文件夹" } else { "文件" };
                    (vec![field(row, "name")?.into(), path.into(), size, hits, state, explanation, conclusions,
                        complete, count(row, "sequence")?.to_string(), kind.into()], row_incomplete)
                } else { (table_cells(row, &display.badge, snapshot.boundary)?, false) };
                let mut counted_incomplete = row_incomplete;
                if extended {
                    let source = statistics.as_ref().ok_or("缺少原统计规则。")?;
                    let (values, observed_incomplete) = statistics_cells(row, source, complete_counts, cancel, &mut fetch)?;
                    cells.extend(values);
                    counted_incomplete = observed_incomplete.unwrap_or(row_incomplete);
                }else{
                    require(row["deferredSearch"].is_null(),"导出记录缺少按需统计安排，请重新选择记录。")?;
                }
                if clipboard_table {
                    incomplete += u64::from(counted_incomplete && (extended || body_conditions));
                    for name in ["modified", "createdUtc", "accessedUtc"] {
                        let timestamp = row[name].as_str().and_then(|value| chrono::DateTime::parse_from_rfc3339(value).ok());
                        cells.push(timestamp.filter(|value| chrono::Datelike::year(value) > 1)
                            .map(|value| value.with_timezone(&chrono::Local).format("%Y-%m-%d %H:%M:%S %:z").to_string()).unwrap_or_default());
                    }
                }
                if let Some(entry)=notes.get(index){cells.extend(entry.cells(annotation_boundary.ok_or("标记提交边界缺失")?));}
                table_row(&mut output,format.separator(),cells,&mut buffer)?;
            }
        }
        progress(pager.rows,page.total);
        if pager.finished{break;}
    }
    cancelled(cancel)?;
    if matches!(format,Format::Jsonl){output.line(&json!({"kind":"complete","rows":pager.rows,"boundary":snapshot.boundary}))?;}
    let (bytes,digest)=output.finish()?;
    let mut receipt=json!({"jobId":snapshot.job,"boundary":snapshot.boundary,"view":snapshot.query.view(),
        "rows":pager.rows,"pages":pager.pages,"bytes":bytes,"sha256":digest,"format":format.extension()});
    if clipboard_table { receipt["incomplete"] = json!(incomplete); }
    if annotations{receipt["annotationsIncluded"]=json!(true);receipt["annotationBoundary"]=json!(annotation_boundary);}
    Ok(receipt)
}
pub(super) fn export(dest:Destination,snapshot:&Snapshot,format:Format,cancel:&AtomicBool,annotations:bool,
    source_request:&Value,complete_counts:bool,
    fetch:impl FnMut(&str,Value)->Result<Value>,progress:impl FnMut(u64,u64))->Result<Value>{
    publish(dest,cancel,|file,_|stream(Output::new(file)?,snapshot,format,cancel,annotations,source_request,complete_counts,fetch,progress))
}
pub(super) fn clipboard(text: &mut String, snapshot: &Snapshot, format: Format, cancel: &AtomicBool,
    annotations: bool, source_request: &Value, complete_counts: bool, fetch: impl FnMut(&str, Value) -> Result<Value>,
    progress: impl FnMut(u64, u64)) -> Result<Value> {
    require(matches!(format, Format::Csv | Format::Locations), "所选格式不能复制到剪贴板。")?;
    let format = if matches!(format, Format::Csv) { Format::Tsv } else { format };
    stream(Output::clipboard(text)?, snapshot, format, cancel, annotations, source_request, complete_counts, fetch, progress)
}
pub(super) fn publish(dest:Destination,cancel:&AtomicBool,write:impl FnOnce(&File,&Path)->Result<Value>)->Result<Value>{
    cancelled(cancel)?;
    let mut temp=Temporary::create(&dest.parent.path).map_err(TemporaryFileCreationError)?;
    let result=(||->Result<Value>{
        let mut receipt=write(&temp.file,&dest.parent.path)?;
        temp.file.sync_all()?;
        require(temp.file.metadata()?.len()==count(&receipt,"bytes")?,"导出文件字节数不一致")?;
        cancelled(cancel)?;
        let current=DirectoryBinding::open(&dest.parent.path)?;
        require(current.identity()==dest.parent.identity(),"导出目录身份变化")?;
        if let Some(replacement)=&dest.replacement {
            cancelled(cancel)?;
            result_save_copy::replace(&replacement.data,&dest.target,&dest.parent,&mut temp,&replacement.original,||cancelled(cancel))?;
        } else {
            require_absent(&dest.target)?;
            cancelled(cancel)?;
            temp.publish(&dest.target)?;
        }
        receipt["path"]=json!(dest.target);receipt["published"]=json!(true);
        Ok(receipt)
    })();
    match result{
        Ok(v)=>Ok(v),
        Err(e) if temp.is_published()=>Err(e),
        Err(e)=>match temp.remove(){
            Ok(())=>Err(e),
            Err(cleanup)=>{temp.settled=true;Err(format!("{e}；临时文件未能清理（{cleanup}）：{}",temp.path.display()).into())}
        }
    }
}

// A directory is not a single provisional file. Hold its original handle
// without delete sharing and publish it only after the caller verifies its
// members. Do not recursively erase a directory on error: a concurrent
// same-user process could have inserted unrelated data.
pub(super) fn publish_directory(dest:Destination,cancel:&AtomicBool,write:impl FnOnce(&Path)->Result<Value>)->Result<Value>{
    use std::os::windows::fs::MetadataExt;
    cancelled(cancel)?;
    let stamp=SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
    let stage=dest.parent.path.join(format!(".searchtool-copy-incomplete-{}-{stamp}",std::process::id()));
    fs::create_dir(&stage)?;
    let result=(||->Result<Value>{
        let handle=OpenOptions::new().access_mode(0x10080).share_mode(3).custom_flags(0x02200000).open(&stage)?;
        let m=handle.metadata()?;
        require(m.is_dir()&&m.file_attributes()&0x400==0,"暂存目录身份无效")?;
        let mut receipt=write(&stage)?;
        cancelled(cancel)?;
        let current=DirectoryBinding::open(&dest.parent.path)?;
        require(current.identity()==dest.parent.identity(),"导出目录身份变化")?;
        require_absent(&dest.target)?;
        cancelled(cancel)?;
        rename_handle(&handle,&dest.target)?;
        receipt["path"]=json!(dest.target);receipt["published"]=json!(true);
        Ok(receipt)
    })();
    result.map_err(|e|format!("{e}；目录副本未发布，暂存保留：{}",stage.display()).into())
}

#[cfg(test)]
mod tests{
    use super::*;
    struct Fixture(PathBuf);
    impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
    fn fixture()->(PathBuf,Fixture){
        let base=PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").expect("isolated build target"));
        let root=base.join(format!("fs-export-{}-{}",std::process::id(),SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()));
        fs::create_dir(&root).unwrap();(root.clone(),Fixture(root))
    }
    fn row(n:u64)->Value{
        let mut row=json!({"id":format!("record-{n:03}"),"jobId":"export-job","path":format!(r"C:\fixture\file-{n:03}.txt"),
            "name":format!("文件-{n:03}.txt"),"sequence":n,"size":n*17,"match":"Matched","coverage":"Complete",
            "matchCount":n,"countComplete":true,"provider":"text","reason":null,"extension":".txt",
            "modified":"2026-11-27T00:00:00+00:00","ruleResults":[{"ruleId":"r","match":"Matched","matchCount":n,"countComplete":true}]});
        match n{
            1=>{row["name"]=json!("=1+2.txt");row["reason"]=json!("第一行\r\n第二行,引号\"与中文");},
            2=>{
                row["path"]=json!(r"C:\fixture\container.zip");row["name"]=json!("成员,\"甲.txt");
                row["archiveMember"]=json!({"containerPath":row["path"],"containerSha256":"A".repeat(64),"entryIndex":7,"entryName":"目录/成员,\"甲.txt","uncompressedSize":34});
            },
            3=>{
                row["path"]=json!(r"C:\fixture\message.eml");row["name"]=json!(" +附件.txt");
                row["mailAttachment"]=json!({"messagePath":row["path"],"messageSha256":"B".repeat(64),"partIndex":2,"name":" +附件.txt","decodedSize":51});
            },
            4=>{row["countComplete"]=json!(false);row["ruleResults"][0]["countComplete"]=json!(false);row["coverage"]=json!("Partial");},
            _=>{}
        }
        row
    }
    fn snapshot(total:Option<u64>)->Snapshot{
        Snapshot{job:"export-job".into(),boundary:200,selected:None,ordered:None,annotation_boundary:None,query:Query::parse(super::super::result_query::Draft{
            view:1,sort:6,..Default::default()}).unwrap(),total}
    }
    fn page(request:&Value,total:u64)->Value{
        assert_eq!(request["jobId"],"export-job");assert_eq!(request["boundary"],200);
        assert_eq!(request["view"],"Found");assert_eq!(request["sort"],"sequence");assert_eq!(request["pageSize"],50);
        let offset=match request["cursor"].as_str(){None=>0,Some("p50")=>50,Some("p100")=>100,_=>panic!("unexpected cursor")};
        let end=(offset+50).min(total);
        json!({"boundary":200,"total":total,"items":((offset+1)..=end).map(row).collect::<Vec<_>>(),
            "nextCursor":if end<total{Some(format!("p{end}"))}else{None}})
    }
    fn output(root:&Path,name:&str,format:Format)->Destination{
        let folder=qa_directory(root).unwrap();
        destination(root,&Policy::Qa,folder.to_str().unwrap(),name,format).unwrap()
    }
    fn no_temps(root:&Path){
        assert!(fs::read_dir(root.join("exports")).unwrap().all(|e|!e.unwrap().file_name().to_string_lossy().ends_with(".tmp")));
    }
    #[test]
    fn clipboard_table_uses_wpf_columns_and_checks_only_the_frozen_selection() {
        let mut selected = snapshot(Some(4));
        let plain_page = |query: &Value| {
            let mut response = page(query, 4);
            response["items"][0]["reason"] = Value::Null;
            response
        };
        let response = plain_page(&selected.query.request(&selected.job, Some(selected.boundary), None, 50));
        let parsed = Page::parse(&response, &selected.job, Some(selected.boundary), None, 50).unwrap();
        let mut selection = super::super::result_selection::Selection::default();
        for index in [0, 3] { selection.set(&parsed.items, Some(&parsed.items[index].id), true).unwrap(); }
        selected.selected = Some(selection.snapshot().unwrap());
        let mut text = String::new();
        let request = json!({"selectedRules":[{"id":"r","name":"测试规则","nameOnly":false,"condition":{"type":"Words"}}]});
        let receipt = clipboard(&mut text, &selected, Format::Csv, &AtomicBool::new(false), false, &request, false,
            |command, query| { assert_eq!(command, "page"); Ok(plain_page(&query)) }, |_, _| {}).unwrap();
        let rows = text.lines().collect::<Vec<_>>();
        assert_eq!(rows.len(), 3);
        assert_eq!(rows[0], CLIPBOARD_HEADERS.into_iter().chain(TIME_HEADERS).collect::<Vec<_>>().join("\t"));
        assert_eq!(rows[1].split('\t').count(), 13);
        assert!(rows[1].starts_with("\"'=1+2.txt\"\t"));
        assert!(rows[2].contains("file-004.txt"));
        assert_eq!(receipt["rows"], 2);
        assert_eq!(receipt["incomplete"], 1);
    }

    #[test]
    fn clipboard_counts_utf16_and_keeps_empty_or_refused_text_unpublished() {
        let mut text = String::new();
        let mut output = Output::clipboard(&mut text).unwrap();
        output.bom().unwrap();
        let value = "😀".repeat(super::super::result_clipboard::MAX_CHARACTERS / 2);
        output.write(value.as_bytes()).unwrap();
        assert!(output.write(b"x").is_err());
        drop(output);
        assert_eq!(text, value);

        let mut empty = String::new();
        let snapshot = snapshot(Some(0));
        let result = clipboard(&mut empty, &snapshot, Format::Locations, &AtomicBool::new(false), false, &Value::Null, false,
            |_, query| Ok(page(&query, 0)), |_, _| {}).unwrap();
        assert_eq!(result["rows"], 0);
        assert!(empty.is_empty());
    }

    #[test]
    fn unfiltered_table_reads_annotations_at_the_original_display_boundary() {
        let mut original = Query::parse(super::super::result_query::Draft {
            view: 1, sort: 6, ..Default::default()
        }).unwrap();
        original.draft.marks[1] = true;
        original.use_mark_boundary(Some(7));
        let mut all = snapshot(Some(1));
        all.annotation_boundary = original.mark_boundary();
        all.query = original.without_filters();
        let mut text = String::new();
        let request = json!({"selectedRules":[{"id":"r","name":"原任务规则","nameOnly":false,"condition":{"type":"Words"}}]});
        let receipt = clipboard(&mut text, &all, Format::Csv, &AtomicBool::new(false), true, &request, false,
            |command, query| match command {
                "pageAnnotationSources" => {
                    assert!(query["annotationFilter"].is_null());
                    Ok(json!({"page":page(&query, 1),"sources":["A".repeat(64)]}))
                }
                "resultAnnotationsRead" => {
                    assert_eq!(query["boundary"], 7);
                    let key = &query["items"][0];
                    Ok(json!({"boundary":7,"items":[{
                        "key":key,"sourceIdentity":"A".repeat(64),"sourceHash":null,
                        "annotation":{"key":key,"sourceIdentity":"A".repeat(64),"sourceHash":null,
                            "revision":6,"mark":"Todo","note":"旧边界备注","updatedAt":"2026-11-30T10:00:00Z"}
                    }]}))
                }
                _ => panic!("unexpected export call {command}"),
            }, |_, _| {}).unwrap();
        assert!(text.contains("旧边界备注"));
        assert_eq!(receipt["annotationBoundary"], 7);
    }
    #[test]
    fn export_respects_frozen_advanced_filters_and_all_scope_removes_them() {
        use super::super::result_query::{Advanced,Draft,Range,TextFilter};
        let filtered=Query::parse(Draft {view:1,sort:6,advanced:Advanced {
            range:Some(Range {minimum_bytes:Some(32),maximum_hits:Some(2),..Default::default()}),
            rule_ids:vec!["rule-a".into()],
            text_filters:vec![TextFilter {field:"Name".into(),relation:"All".into(),terms:vec!["报告".into()]}],
            ..Default::default()},..Default::default()}).unwrap();
        let mut snapshot=snapshot(Some(1));
        snapshot.query=filtered.clone();
        let mut text=String::new();
        clipboard(&mut text,&snapshot,Format::Locations,&AtomicBool::new(false),false,&Value::Null,false,
            |_,request| {assert_eq!(request["range"]["minimumBytes"],32);assert_eq!(request["range"]["maximumHits"],2);
                assert_eq!(request["ruleIds"],json!(["rule-a"]));assert_eq!(request["textFilters"][0]["terms"],json!(["报告"]));Ok(page(&request,1))},|_,_|{}).unwrap();
        snapshot.query=filtered.without_filters();
        clipboard(&mut String::new(),&snapshot,Format::Locations,&AtomicBool::new(false),false,&Value::Null,false,
            |_,request| {assert!(request.get("range").is_none()&&request.get("ruleIds").is_none()&&request.get("textFilters").is_none());Ok(page(&request,1))},|_,_|{}).unwrap();
    }
    #[test]
    fn location_text_preserves_members_and_refuses_multiline_paths() {
        let (root, _fixture) = fixture();
        let cancel = AtomicBool::new(false);
        let format = Format::Locations;
        let receipt = export(output(&root, "locations.txt", format), &snapshot(Some(3)), format, &cancel,
            false, &Value::Null, false, |_, request| Ok(page(&request, 3)), |_, _| {}).unwrap();
        assert_eq!(receipt["rows"], 3);
        let bytes = fs::read(root.join("exports/locations.txt")).unwrap();
        assert_eq!(&bytes[..3], &[0xef, 0xbb, 0xbf]);
        let contents = std::str::from_utf8(&bytes[3..]).unwrap();
        assert_eq!(contents.lines().collect::<Vec<_>>(), [r"C:\fixture\file-001.txt",
            r#"C:\fixture\container.zip\目录\成员,"甲.txt"#, r"C:\fixture\message.eml\ +附件.txt"]);
        assert_eq!(contents.matches("\r\n").count(), 3);

        let refused = export(output(&root, "refused.txt", format), &snapshot(Some(3)), format, &cancel,
            false, &Value::Null, false, |_, request| {
                let mut response = page(&request, 3);
                response["items"][0]["path"] = json!("line1\nline2");
                Ok(response)
            }, |_, _| {});
        assert!(refused.is_err());
        assert!(!root.join("exports/refused.txt").exists());
        no_temps(&root);
    }
    fn success(root:&Path)->Vec<Value>{
        let cancel=AtomicBool::new(false);let mut receipts=Vec::new();
        for format in [Format::Csv,Format::Tsv,Format::Jsonl]{
            let name=format!("完整结果.{}",format.extension());let dest=output(root,&name,format);
            let mut progress=Vec::new();
            let receipt=export(dest,&snapshot(Some(123)),format,&cancel,false,&Value::Null,false,|_,r|Ok(page(&r,123)),|rows,total|progress.push((rows,total))).unwrap();
            assert_eq!(receipt["rows"],123);assert_eq!(receipt["pages"],3);assert_eq!(receipt["published"],true);
            assert_eq!(progress,vec![(50,123),(100,123),(123,123)]);
            let path=root.join("exports").join(&name);let bytes=fs::read(&path).unwrap();
            assert_eq!(receipt["bytes"],bytes.len() as u64);
            assert_eq!(receipt["sha256"],sha256(bytes.as_slice(),bytes.len() as u64).unwrap());
            if matches!(format,Format::Jsonl){
                let records=std::str::from_utf8(&bytes).unwrap().lines().map(|line|serde_json::from_str::<Value>(line).unwrap()).collect::<Vec<_>>();
                assert_eq!(records.len(),125);assert_eq!(records[0]["total"],123);assert_eq!(records[0]["query"]["boundary"],200);
                for n in 1..=123{assert_eq!(records[n]["record"],row(n as u64));}
                assert_eq!(records[124]["rows"],123);
            }else{
                assert_eq!(&bytes[..3],&[0xEF,0xBB,0xBF]);
                let text=std::str::from_utf8(&bytes[3..]).unwrap();
                assert!(text.contains("\"'=1+2.txt\""));assert!(text.contains("\"第一行\r\n第二行,引号\"\"与中文\""));
                assert!(text.contains("成员,\"\"甲.txt"));assert!(text.contains("\"' +附件.txt\""));
            }
            receipts.push(receipt);
        }
        no_temps(root);receipts
    }
    #[test]fn export_complete_three_pages_all_formats(){
        let (root,_fixture)=fixture();success(&root);
        let cancel=AtomicBool::new(false);
        let receipt=export(output(&root,"empty.jsonl",Format::Jsonl),&snapshot(Some(0)),Format::Jsonl,&cancel,false,&Value::Null,false,
            |_,r|Ok(page(&r,0)),|_,_|{}).unwrap();
        assert_eq!(receipt["rows"],0);assert_eq!(receipt["pages"],1);no_temps(&root);
    }
    #[test]fn selected_export_traverses_empty_middle_page_and_rejects_missing_identity(){
        let (root,_fixture)=fixture();
        let mut selection=super::super::result_selection::Selection::default();
        for n in [2,123]{
            let parsed=Page::parse(&json!({"total":1,"boundary":200,"items":[row(n)],"nextCursor":null}),"export-job",Some(200),None,EXPORT_PAGE_SIZE).unwrap();
            selection.set(&parsed.items,None,true).unwrap();
        }
        let mut snap=snapshot(Some(123));snap.selected=Some(selection.snapshot().unwrap());
        let cancel=AtomicBool::new(false);
        let mut progress=Vec::new();
        let receipt=export(output(&root,"selected.jsonl",Format::Jsonl),&snap,Format::Jsonl,&cancel,false,&Value::Null,false,|_,r|Ok(page(&r,123)),|n,total|progress.push((n,total))).unwrap();
        assert_eq!(receipt["rows"],2);assert_eq!(receipt["pages"],3);assert_eq!(progress,vec![(1,2),(1,2),(2,2)]);
        let text=fs::read_to_string(root.join("exports/selected.jsonl")).unwrap();
        let records=text.lines().map(|l|serde_json::from_str::<Value>(l).unwrap()).collect::<Vec<_>>();
        assert_eq!(records.len(),4);assert_eq!(records[0]["selection"]["items"],2);
        assert_eq!(records[1]["record"],row(2));assert_eq!(records[2]["record"],row(123));
        for fault in ["missing","changed"]{
            let result=export(output(&root,"failed.jsonl",Format::Jsonl),&snap,Format::Jsonl,&cancel,false,&Value::Null,false,|_,r|{
                let mut p=page(&r,123);
                if r["cursor"]=="p100"{
                    if fault=="missing"{p["items"][22]["id"]=json!("different");}else{p["items"][22]["sequence"]=json!(124);}
                }
                Ok(p)
            },|_,_|{});
            assert!(result.is_err());assert!(!root.join("exports/failed.jsonl").exists());no_temps(&root);
        }
    }
    #[test]
    fn workspace_copy_drains_receipt_and_honours_late_cancel_before_publish() {
        let (root,_fixture)=fixture();
        let bytes=b"workspace copy";
        let target=root.join("exports").join("copy.fsw");
        for (cancelled,extra) in [(true,0u64),(false,1),(false,0)] {
            let stop=AtomicBool::new(false);
            let wire=crate::report_transfer::tests::wire(bytes,"copy");
            let mut input=wire.as_slice();
            let result=publish(output(&root,"copy.fsw",Format::Workspace),&stop,|file,_| {
                stop.store(cancelled,Ordering::Release);
                crate::portable_workspace::receive_copy(&mut input,"copy",file,bytes.len() as u64+extra)
            });
            assert!(input.is_empty());
            assert_eq!(result.is_ok(),!cancelled && extra==0);
            assert_eq!(target.exists(),result.is_ok());
            no_temps(&root);
        }
        assert_eq!(fs::read(target).unwrap(),bytes);
    }

    #[test]fn bad_pages_and_cancellation_never_publish(){
        let (root,_fixture)=fixture();
        let cancel=AtomicBool::new(false);
        for fault in ["duplicate","short","wrong-total","cycle","wrong-job","boundary","too-many"]{
            let name=format!("{fault}.jsonl");let mut calls=0;
            let result=export(output(&root,&name,Format::Jsonl),&snapshot(Some(123)),Format::Jsonl,&cancel,false,&Value::Null,false,|_,r|{
                calls+=1;let mut p=page(&r,123);
                if calls==2{
                    match fault{
                        "duplicate"=>p["items"][0]["id"]=json!("record-001"),
                        "short"=>p["nextCursor"]=Value::Null,
                        "wrong-total"=>p["total"]=json!(124),
                        "cycle"=>p["nextCursor"]=json!("p50"),
                        "wrong-job"=>p["items"][0]["jobId"]=json!("other"),
                        "boundary"=>p["boundary"]=json!(199),
                        "too-many"=>p["total"]=json!(MAX_ROWS+1),
                        _=>unreachable!()
                    }
                }Ok(p)
            },|_,_|{});
            assert!(result.is_err(),"{fault}");assert!(!root.join("exports").join(name).exists());no_temps(&root);
        }
        let mut calls=0;
        let result=export(output(&root,"cancel.csv",Format::Csv),&snapshot(Some(123)),Format::Csv,&cancel,false,&Value::Null,false,
            |_,r|{calls+=1;Ok(page(&r,123))},|_,_|{cancel.store(true,Ordering::Release);});
        assert!(result.is_err());assert_eq!(calls,1);
        assert!(!root.join("exports/cancel.csv").exists());no_temps(&root);
    }
    #[test]fn deferred_table_keeps_original_boundary_and_only_completes_on_request(){
        let (root,_fixture)=fixture();
        let request=json!({"deferMatchCounts":true,"selectedRules":[{"id":"r","name":"冻结规则"}]});
        let mut original=row(1);
        original["coverage"]=json!("Deferred");
        original["reason"]=Value::Null;
        original["countComplete"]=json!(false);
        original["deferredSearch"]=json!({"format":2});
        original["ruleResults"][0]["countComplete"]=json!(false);
        let mut observed=row(1);
        observed["reason"]=Value::Null;
        observed["sequence"]=json!(201);
        observed["matchCount"]=json!(77);
        observed["ruleResults"][0]["matchCount"]=json!(77);
        observed["locations"]=json!([]);
        observed["recheck"]=json!({"fromSequence":1,"observedAt":"2026-12-04T02:00:00+08:00","sourceRelation":"Changed"});
        let cancel=AtomicBool::new(false);
        for (name,format,complete) in [("checked.csv",Format::Csv,true),("unchecked.tsv",Format::Tsv,false),
            ("busy.csv",Format::Csv,true),("cancelled.csv",Format::Csv,true),("invalid.csv",Format::Csv,true)]{
            let mut requests=0;
            let export=export(output(&root,name,format),&snapshot(Some(1)),format,&cancel,false,&request,complete,
                |command,arguments|{
                    if command=="page"{
                        let mut reply=page(&arguments,1);
                        reply["items"]=json!([original]);
                        return Ok(reply);
                    }
                    assert_eq!(command,result_recheck::COMMAND);
                    assert_eq!(arguments,json!({"jobId":"export-job","itemId":"record-001","sequence":1}));
                    requests+=1;
                    match name{
                        "busy.csv"=>return Err(RejectedCommand{code:"ReadBusy".into(),message:"正在核对其他文件。".into()}.into()),
                        "cancelled.csv"=>cancel.store(true,Ordering::Release),
                        _=>{}
                    }
                    let mut item=observed.clone();
                    if name=="invalid.csv"{item["jobId"]=json!("different");}
                    Ok(json!({"baseSequence":1,"outcome":"Committed","item":item}))
                },|_,_|{});
            let path=root.join("exports").join(name);
            assert_eq!(requests,usize::from(complete));
            if matches!(name,"cancelled.csv"|"invalid.csv"){
                assert!(export.is_err()&&!path.exists());
                cancel.store(false,Ordering::Release);
                continue;
            }
            assert_eq!(export.unwrap()["boundary"],200);
            let text=fs::read_to_string(path).unwrap();
            assert!(text.contains("\"统计命中次数\"")&&text.contains("\"统计时间\""));
            match name{
                "checked.csv"=>{
                    assert!(text.contains("\"Deferred\",\"1\",\"false\""));
                    assert!(text.contains("\"1\",\"export-job\",\"record-001\",\"200\""));
                    assert!(text.ends_with("\"77\",\"已找到\",\"文件已变化，已按当前内容重新检查。\",\"冻结规则：符合，77次\",\"是\",\"201\",\"2026-12-04 02:00:00 +08:00\"\r\n"));
                }
                "unchecked.tsv"=>assert!(text.contains("未选择补全命中次数。")&&!text.contains("\"77\"")),
                "busy.csv"=>assert!(text.contains("本次未补全：正在核对其他文件。")&&!text.contains("\"77\"")),
                _=>unreachable!(),
            }
        }
        no_temps(&root);
    }
    #[test]fn existing_and_competing_targets_are_preserved(){
        let (root,_fixture)=fixture();
        let folder=qa_directory(&root).unwrap();let folder_text=folder.to_str().unwrap();
        let path=folder.join("occupied.csv");fs::write(&path,b"keep").unwrap();
        assert!(destination(&root,&Policy::Qa,folder_text,"occupied.csv",Format::Csv).is_err());
        assert!(destination(&root,&Policy::Qa,folder_text,"NUL.csv",Format::Csv).is_err());
        assert!(destination(&root,&Policy::Qa,folder_text,"../bad.csv",Format::Csv).is_err());
        assert!(destination(&root,&Policy::Qa,folder_text,"wrong.txt",Format::Csv).is_err());
        assert!(destination(&root,&Policy::Qa,root.to_str().unwrap(),"outside.csv",Format::Csv).is_err());
        let target=folder.join("race.csv");let cancel=AtomicBool::new(false);
        let result=export(output(&root,"race.csv",Format::Csv),&snapshot(Some(123)),Format::Csv,&cancel,false,&Value::Null,false,
            |_,r|Ok(page(&r,123)),|rows,total|{if rows==total{fs::write(&target,b"other").unwrap();}});
        assert!(result.is_err());assert_eq!(fs::read(target).unwrap(),b"other");assert_eq!(fs::read(path).unwrap(),b"keep");
        no_temps(&root);
    }
    #[test]
    fn standard_selected_export_replays_saved_order_outside_the_current_filter() {
        let (root,_fixture)=fixture();
        let cancel=AtomicBool::new(false);
        let boundary=100_001;
        let rows=json!({"total":3,"boundary":boundary,"items":[row(102),row(6),row(1)]});
        let clicked=Page::parse(&rows,"export-job",Some(boundary),None,3).unwrap();
        let mut selection=super::super::result_selection::Selection::default();
        for item in &clicked.items { selection.set(&clicked.items,Some(&item.id),true).unwrap(); }
        selection.set(&clicked.items,Some(&clicked.items[0].id),false).unwrap();
        selection.set(&clicked.items,Some(&clicked.items[0].id),true).unwrap();
        let mut snap=snapshot(None);
        snap.boundary=boundary;
        snap.query=Query::parse(super::super::result_query::Draft{view:1,path:"not in selection".into(),..Default::default()}).unwrap();
        snap.selected=Some(selection.export_snapshot(boundary).unwrap());
        snap.prepare_selection(&root,&cancel,|mut request| {
            assert_eq!(request["view"],"All");
            assert!(request["filter"].is_null());
            assert_eq!(request["sort"],"sequence");
            assert_eq!(request["boundary"],boundary);
            request["view"]=json!("Found");
            request["boundary"]=json!(200);
            let mut response=page(&request,100_001);
            response["boundary"]=json!(boundary);
            Ok(response)
        }).unwrap();
        let mut text=String::new();
        clipboard(&mut text,&snap,Format::Locations,&cancel,false,&Value::Null,false,
            |_,_|panic!("ordered selection must use the verified rows"),|_,_|{}).unwrap();
        let paths=text.lines().collect::<Vec<_>>();
        assert_eq!(paths.len(),3);
        for (path,name) in paths.iter().zip(["file-102.txt","file-006.txt","file-001.txt"]) {
            assert!(path.ends_with(name),"{path}");
        }
    }

    #[test]
    fn replacing_an_approved_export_preserves_newer_files_and_restores_on_cancel() {
        let (root, _fixture) = fixture();
        let data = root.join("data");
        fs::create_dir(&data).unwrap();
        let folder = qa_directory(&root).unwrap();
        let name = "existing.csv";
        let target = folder.join(name);
        fs::write(&target, b"original").unwrap();
        let approved = || FileTarget {
            folder: folder.to_str().unwrap().into(), name: name.into(),
            approved: Some((DirectoryBinding::open(&folder).unwrap(), result_save_copy::stamp(&target).unwrap().unwrap())),
        };
        let cancel = AtomicBool::new(false);
        let dest = approved().destination(&root,&Policy::Qa,&data,Format::Csv).unwrap();
        assert!(dest.protect_sources(&[folder.clone()]).is_err());
        assert!(dest.protect_sources(&[target.clone()]).is_err());
        let changed = publish(dest,&cancel,|mut file,_| {
            file.write_all(b"export")?;
            fs::write(&target,b"external change")?;
            Ok(json!({"bytes":6}))
        });
        assert!(changed.unwrap_err().to_string().contains("目标文件已变化"));
        assert_eq!(fs::read(&target).unwrap(),b"external change");

        let approval = result_save_copy::stamp(&target).unwrap().unwrap();
        let binding = DirectoryBinding::open(&folder).unwrap();
        let mut staged = Temporary::create(&folder).unwrap();
        staged.file.write_all(b"export").unwrap();
        let interrupted = result_save_copy::replace(&data,&target,&binding,&mut staged,&approval,|| {
            assert!(!target.exists());
            cancel.store(true,Ordering::Release);
            cancelled(&cancel)
        }).unwrap_err();
        assert_eq!(interrupted.downcast_ref::<io::Error>().unwrap().kind(),io::ErrorKind::Interrupted);
        assert_eq!(fs::read(&target).unwrap(),b"external change");
        drop(staged);
        cancel.store(false,Ordering::Release);

        let dest = approved().destination(&root,&Policy::Qa,&data,Format::Csv).unwrap();
        let receipt = publish(dest,&cancel,|mut file,_| {
            file.write_all(b"export")?;
            Ok(json!({"bytes":6}))
        }).unwrap();
        assert_eq!(receipt["published"],true);
        assert_eq!(fs::read(&target).unwrap(),b"export");
        assert_eq!(fs::read_dir(&folder).unwrap().count(),1);
        assert_eq!(fs::read_dir(data.join("archive-copy-recovery")).unwrap().count(),0);
    }
    #[test]fn independent_export_fixture(){
        let Some(path)=std::env::var_os("SEARCHTOOL_EXPORT_FIXTURE")else{return;};
        let root=PathBuf::from(path);
        let base=PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").expect("isolated build target"));
        assert_eq!(root.canonicalize().unwrap().parent(),Some(base.canonicalize().unwrap().as_path()));
        assert!(root.file_name().and_then(|s|s.to_str()).is_some_and(|s|s.strip_prefix("fs-export-fixture-")
            .is_some_and(|n|n.len()==32&&n.bytes().all(|b|b.is_ascii_hexdigit()))));
        let marker:Value=serde_json::from_slice(&fs::read(root.join("fixture.json")).unwrap()).unwrap();
        assert_eq!(marker,json!({"kind":"SearchToolSyntheticResultExport","path":root}));
        assert!(!root.join("exports").exists());
        let receipts=success(&root);
        let mut proof=OpenOptions::new().write(true).create_new(true).open(root.join("rust-receipts.json")).unwrap();
        proof.write_all(&serde_json::to_vec(&receipts).unwrap()).unwrap();proof.sync_all().unwrap();
    }
}
