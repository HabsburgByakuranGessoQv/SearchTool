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
