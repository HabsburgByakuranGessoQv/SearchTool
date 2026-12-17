//! File and ZIP exports share one source-validation and manifest pipeline.
//! Only historical results are copied; directories are never expanded.
use super::{require,field,count,Result,owned_client::Peer,package_entry::{plain,hex,Digest,sha256,safe_relative},
    profile_copy::DirectoryBinding,search_scope::Policy,report_transfer,
    result_export::{self,Destination,Format,Snapshot,Pager,Output,cancelled},zip_stream::Zip,
    copy_layout::{Names,Options}};
use chrono::{DateTime,Datelike,Timelike,Utc};
use serde_json::{json,Value};
use std::{collections::{BTreeMap,HashSet},fs::{self,File,OpenOptions},io::{self,Read,Write,Seek,SeekFrom,BufRead,BufReader,BufWriter},ffi::c_void,
    os::windows::{fs::{MetadataExt,OpenOptionsExt},io::AsRawHandle},path::{Path,PathBuf,Component,Prefix},sync::atomic::AtomicBool};
const FOLDER_ITEMS:u64=10000;
const ZIP_ITEMS:u64=100000;
const MAX_BYTES:u64=super::zip_stream::INPUT_LIMIT;
const MAX_MANIFEST:u64=128*1024*1024;
const BAD_ATTR:u32=0x400|0x1000|0x4000|0x40000|0x00400000;
const MANIFEST:&str="文件清单.jsonl";
const NOTE:&str="使用说明.txt";
const NOTE_TEXT:&str="本目录或ZIP为已选历史结果的文件副本。文件清单.jsonl保存实际副本名、原路径及成员身份、校验摘要和原记录时间。文件夹不递归复制，只有已选子项会写入其中。被父子偏好省略的记录在清单中标注。普通文件按原大小、修改时间和可用SHA256确认；未保存SHA256的记录仅按大小和时间核对。内部项由原后台按历史身份确认。目录元数据选项保留普通文件观察到的三种时间及DOS四属性；ZIP使用DOS修改时间与属性，精确时间在清单；内部项仅保留已知修改时间。不复制ACL、备用数据流或硬链接关系。";

fn local(path:&Path)->bool{
    path.is_absolute()&&matches!(path.components().next(),Some(Component::Prefix(p)) if matches!(p.kind(),Prefix::Disk(_)))&&
        path.components().all(|c|matches!(c,Component::Prefix(_)|Component::RootDir)||matches!(c,Component::Normal(n) if n.to_str().is_some_and(safe_relative)))
}
// Exact component prefixes are deliberately conservative for Windows
// directories with case-sensitive lookup enabled. Never admit a different
// path by case folding a security-relevant source root.
struct Admission<'a>{root:&'a Path,policy:&'a Policy,roots:Vec<PathBuf>,excluded:Vec<PathBuf>,approved_target:Option<super::archive_open::Identity>}
impl<'a> Admission<'a>{
    fn new(root:&'a Path,policy:&'a Policy,request:&Value)->Result<Self>{
        let list=|name:&str|->Result<Vec<PathBuf>>{
            let rows=request[name].as_array().ok_or("原查找范围缺失")?;
            require(rows.len()<=256,"原查找范围过大")?;
            rows.iter().map(|v|{
                let path=PathBuf::from(v.as_str().ok_or("原查找路径无效")?);
                require(local(&path),"原查找路径不是规范本机目录")?;Ok(path)
            }).collect()
        };
        let roots=list("roots")?;require(!roots.is_empty(),"原查找范围为空")?;
        Ok(Self{root,policy,roots,excluded:list("excludedRoots")?,approved_target:None})
    }
    fn path(&self,row:&Value)->Result<PathBuf>{
        let path=PathBuf::from(field(row,"path")?);
        require(local(&path)&&self.roots.iter().any(|p|path.starts_with(p)),"结果不属于原查找位置")?;
        let folded=path.to_string_lossy().to_lowercase();
        require(!self.excluded.iter().any(|p|Path::new(&folded).starts_with(Path::new(&p.to_string_lossy().to_lowercase()))),"结果位于原排除范围")?;
        if self.policy.preview(){
            self.policy.check_local(if row["isDirectory"]==true{&path}else{path.parent().ok_or("源目录无效")?})?;
        }else{require(path.starts_with(self.root.join("files")),"开发版禁止复制测试文件范围外的来源")?;}
        Ok(path)
    }
}
fn modified(row:&Value)->Result<Option<u64>>{
    let value=field(row,"modified")?;
    let dt=DateTime::parse_from_rfc3339(value)?;
    if dt.year()==1&&dt.month()==1&&dt.day()==1&&dt.hour()==0&&dt.minute()==0&&dt.second()==0&&dt.nanosecond()==0{return Ok(None);}
    let ticks=(dt.timestamp() as i128+11644473600)*10_000_000+dt.timestamp_subsec_nanos() as i128/100;
    require(dt.timestamp_subsec_nanos()%100==0&&ticks>=0&&ticks<=u64::MAX as i128,"历史修改时间无效")?;
    Ok(Some(ticks as u64))
}
fn zip_time(row:&Value)->(u16,u16){
    let Some(dt)=row["modified"].as_str().and_then(|s|DateTime::parse_from_rfc3339(s).ok()).map(|v|v.with_timezone(&Utc))else{return (33,0);};
    if !(1980..=2107).contains(&dt.year()){return (33,0);}
    (((dt.year()-1980) as u16)<<9|(dt.month() as u16)<<5|dt.day() as u16,
     (dt.hour() as u16)<<11|(dt.minute() as u16)<<5|(dt.second()/2) as u16)
}
fn numbered_name(row:&Value,n:u64)->Result<String>{
    // The opaque member name is a label, never a path. A bounded unique
    // ordinal avoids case/normalization and file-directory collisions.
    let raw=field(row,"name")?;
    let leaf=raw.rsplit(['\\','/']).next().unwrap_or("");
    let mut safe=String::new();
    for c in leaf.chars(){
        let c=if c.is_control()||matches!(c,'<'|'>'|':'|'"'|'|'|'?'|'*'|'/'|'\\'){'_'}else{c};
        if safe.encode_utf16().count()+c.len_utf16()>160{break;}
        safe.push(c);
    }
    let safe=safe.trim().trim_end_matches(['.',' ']);
    let name=format!("{n:06}_{}",if safe.is_empty()||safe=="."||safe==".."{"项目"}else{safe});
    require(safe_relative(&name)&&!name.contains('/'),"无法构造安全副本名称")?;
    Ok(name)
}
pub(super) trait Source{
    fn page(&mut self,request:Value)->Result<Value>;
    fn member(&mut self,request:Value,output:&mut dyn Write,maximum:u64,cancel:&AtomicBool)->Result<Value>;
}
impl Source for Peer{
    fn page(&mut self,request:Value)->Result<Value>{self.call("page",request)}
    fn member(&mut self,request:Value,mut output:&mut dyn Write,maximum:u64,cancel:&AtomicBool)->Result<Value>{
        self.transfer("archiveTransfer",request,|pipe,id|report_transfer::receive(pipe,id,&mut output,maximum,cancel))
    }
}
struct Checked<'a>{out:&'a mut dyn Write,digest:Digest,bytes:u64,size:u64,cancel:&'a AtomicBool}
impl<'a> Checked<'a>{
    fn new(out:&'a mut dyn Write,size:u64,cancel:&'a AtomicBool)->Result<Self>{Ok(Self{out,digest:Digest::new()?,bytes:0,size,cancel})}
    fn finish(self)->Result<String>{require(self.bytes==self.size,"文件读取长度不一致")?;self.digest.finish()}
}
impl Write for Checked<'_>{
    fn write(&mut self,b:&[u8])->io::Result<usize>{
        // Write::write_all retries Interrupted indefinitely. Cancellation
        // is terminal, not an OS short/interrupted write to be retried.
        cancelled(self.cancel).map_err(|e|io::Error::other(e.to_string()))?;
        if b.len() as u64>self.size-self.bytes{return Err(io::Error::other("文件超过历史大小"));}
        let n=self.out.write(b)?;
        self.digest.update(&b[..n]).map_err(|e|io::Error::other(e.to_string()))?;self.bytes+=n as u64;Ok(n)
    }
    fn flush(&mut self)->io::Result<()>{self.out.flush()}
}
fn pin_file(path:&Path)->Result<(DirectoryBinding,File)>{
    let parent=DirectoryBinding::open(path.parent().ok_or("源文件目录无效")?)?;
    let before=plain(path)?;
    require(before.is_file()&&before.file_attributes()&BAD_ATTR==0,"源文件类型或属性无法确认")?;
    let file=OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(path)?;
    let actual=file.metadata()?;
    require(actual.is_file()&&actual.file_attributes()&BAD_ATTR==0&&before.len()==actual.len()&&before.last_write_time()==actual.last_write_time(),
        "源文件准备期间已变化")?;
    let canonical=path.canonicalize()?;
    require(canonical.to_str().and_then(|s|s.strip_prefix(r"\\?\")).is_some_and(|s|Path::new(s)==path),"源文件路径别名或链接无法确认")?;
    Ok((parent,file))
}
fn admit_item(admission:&Admission<'_>,row:&Value,size:u64)->Result<PathBuf>{
    let path=admission.path(row)?;
    require(row["coverage"]!="Excluded"&&row["reason"].as_str().is_none_or(|s|!matches!(s,
        "读取时文件发生变化，请重新检查。"|"读取时文件发生变化，请重新检查。 临时加密快照未能确认清理，请检查系统临时目录。"))&&
        row["linkedSource"].is_null(),"结果已排除、变化或为未支持的链接来源")?;
    let a=&row["archiveMember"];let m=&row["mailAttachment"];
    require(a.is_null()||m.is_null(),"内部成员身份冲突")?;
    if row["isDirectory"]==true{
        require(a.is_null()&&m.is_null()&&size==0,"目录结果身份无效")?;
    }else if !a.is_null()||!m.is_null(){
        let (r,path_key,hash_key,size_key,index_key,name_key)=if !a.is_null(){
            (a,"containerPath","containerSha256","uncompressedSize","entryIndex","entryName")
        }else{(m,"messagePath","messageSha256","decodedSize","partIndex","name")};
        require(r.is_object()&&r[path_key]==row["path"]&&r[hash_key].as_str().is_some_and(hex)&&r[size_key].as_u64()==Some(size)&&
            r[index_key].as_u64().is_some_and(|n|n<=i32::MAX as u64)&&r[name_key].as_str().is_some_and(|s|!s.is_empty()&&s.encode_utf16().count()<=32767&&!s.contains('\0')),
            "内部成员历史身份不一致")?;
    }
    require(row["sourceHash"].is_null()||row["sourceHash"].as_str().is_some_and(hex),"历史文件摘要无效")?;
    modified(row)?;
    Ok(path)
}
fn copy_item(admission:&Admission<'_>,row:&Value,size:u64,out:&mut dyn Write,source:&mut dyn Source,cancel:&AtomicBool)->Result<Value>{
    cancelled(cancel)?;
    let path=admit_item(admission,row,size)?;
    let a=&row["archiveMember"];let m=&row["mailAttachment"];
    if row["isDirectory"]==true{
        let _binding=DirectoryBinding::open(&path)?;
        return Ok(json!({"kind":"directory-not-expanded","size":0,"sha256":null,"verification":"directory-exists"}));
    }
    let (_parent,mut file)=pin_file(&path)?;
    if let Some(target)=&admission.approved_target {
        require(!super::archive_open::observe(&file,false)?.same_file(target),"导出位置与源文件重合，请另选一个文件名或位置。")?;
    }
    let before=file.metadata()?;
    let expected=if row["sourceHash"].is_null(){None}else{
        let digest=field(row,"sourceHash")?;require(hex(digest),"历史文件摘要无效")?;Some(digest)
    };
    let mut sink=Checked::new(out,size,cancel)?;
    let (kind,verification)=if !a.is_null()||!m.is_null(){
        require(size<=report_transfer::LIMIT,"后台内部成员单项最多1GiB，请缩小范围")?;
        let (kind,reference,path_key,hash_key,size_key,index_key)=if !a.is_null(){
            ("archive-member",a,"containerPath","containerSha256","uncompressedSize","entryIndex")
        }else{("mail-attachment",m,"messagePath","messageSha256","decodedSize","partIndex")};
        require(reference.is_object()&&reference[path_key]==row["path"]&&reference[hash_key].as_str().is_some_and(hex)&&
            reference[size_key].as_u64()==Some(size)&&reference[index_key].as_u64().is_some_and(|n|n<=i32::MAX as u64),
            "内部成员历史身份不一致")?;
        // Container bytes remain pinned while Host independently checks its
        // frozen identity and streams the *member*, not the container.
        let job=field(row,"jobId")?;let item=field(row,"id")?;
        require(job.encode_utf16().count()<=256&&item.encode_utf16().count()<=256,"内部成员请求身份无效")?;
        let receipt=source.member(json!({"jobId":job,"itemId":item,"sequence":row["sequence"]}),&mut sink,size,cancel)?;
        let digest=sink.finish()?;
        require(count(&receipt,"length")?==size&&digest.eq_ignore_ascii_case(field(&receipt,"sha256")?)&&
            expected.is_none_or(|hash|digest.eq_ignore_ascii_case(hash)),"内部文件回执或原摘要不一致")?;
        let after=file.metadata()?;
        require(before.len()==after.len()&&before.last_write_time()==after.last_write_time(),"容器在传输期间发生变化")?;
        return Ok(json!({"kind":kind,"size":size,"sha256":digest,"verification":"host-member-identity-and-receipt",
            "modifiedTicks":modified(row)?}));
    }else{
        let time=modified(row)?;
        require(before.len()==size&&time.is_none_or(|ticks|ticks==before.last_write_time())&&(time.is_some()||expected.is_some()),
            "源文件大小或修改时间变化，或原记录不足以确认")?;
        let mut buffer=[0u8;65536];
        loop{
            cancelled(cancel)?;
            let n=file.read(&mut buffer)?;if n==0{break;}
            sink.write_all(&buffer[..n])?;
        }
        ("file",if expected.is_some(){"size-time-and-sha256"}else{"size-and-time-only"})
    };
    let digest=sink.finish()?;let after=file.metadata()?;
    require(after.len()==before.len()&&after.last_write_time()==before.last_write_time()&&expected.is_none_or(|hash|digest.eq_ignore_ascii_case(hash)),
        "源文件在复制期间发生变化或摘要不符")?;
    Ok(json!({"kind":kind,"size":size,"sha256":digest,"verification":verification,"observedAttributes":before.file_attributes(),
        "createdTicks":before.creation_time(),"accessedTicks":before.last_access_time(),"modifiedTicks":before.last_write_time()}))
}

pub(super) struct PreparedFiles {
    pub file: File,
    pub descriptors: Vec<u8>,
    pub receipts: Vec<(u64, String)>,
}

pub(super) fn prepare_virtual(
    source: &mut impl Source, root: &Path, data: &Path, policy: &Policy, request: &Value,
    job: &str, boundary: u64, selection: &super::result_selection::Selection,
    items: &[&super::result_page::Item], cancel: &AtomicBool,
) -> Result<PreparedFiles> {
    cancelled(cancel)?;
    let admission = Admission::new(root, policy, request)?;
    let descriptors = super::virtual_files::descriptors(items)?;
    let mut receipts = Vec::with_capacity(items.len());
    let _directory = DirectoryBinding::open(data)?;
    let path = data.join(format!(".file-search-transfer-{}.tmp", super::new_guid()?));
    let mut file = super::virtual_stream::create_private(&path)?;
    let mut position = 0u64;
    let mut append = |item: &super::result_page::Item, row: &Value, source: &mut dyn Source| -> Result<()> {
        cancelled(cancel)?;
        selection.validate_transfer(item)?;
        let wanted = items.get(receipts.len()).ok_or("所选记录数量不一致。")?;
        require(item.id == wanted.id && row["id"] == item.id && row["jobId"] == job &&
            row["sequence"] == item.sequence && (1..=boundary).contains(&item.sequence) &&
            row["isDirectory"] != true && row["changedDuringRead"] != true,
            "所选项目与当前结果范围不一致，请刷新后重选。")?;
        let size = count(row, "size")?;
        let receipt = copy_item(&admission, row, size, &mut file, source, cancel)?;
        position = position.checked_add(size).ok_or("文件长度超过可用范围。")?;
        require(file.stream_position()? == position, "临时文件位置无法确认。")?;
        receipts.push((size, field(&receipt, "sha256")?.to_owned()));
        Ok(())
    };
    if items.iter().any(|item| item.basis.is_contained() && item.member_copy.is_none()) {
        // Off-page member JSON was released. Replay the frozen selection in dictionary
        // order and check each original member digest before accepting its content.
        let mut snapshot = Snapshot { job: job.into(), boundary, total: None, query: Default::default(),
            selected: Some(selection.export_snapshot(boundary)?), ordered: None, annotation_boundary: None };
        snapshot.prepare_selection(data, cancel, |request| source.page(request))?;
        let mut pager = Pager::new(&snapshot);
        while !pager.finished {
            let (page, response) = pager.next(cancel, |request| source.page(request))?;
            for (item, row) in page.items.iter().zip(response["items"].as_array().ok_or("结果页缺少记录。")?) {
                append(item, row, source)?;
            }
        }
    } else {
        for item in items {
            if let Some(row) = item.member_copy.as_deref() {
                append(item, row, source)?;
            } else {
                let (size, time) = item.shell.as_ref().and_then(|t| t.transfer_metadata())
                    .ok_or("所选文件缺少原始信息。")?;
                let modified = match time {
                    Some(ticks) => DateTime::<Utc>::from_timestamp((ticks / 10_000_000) as i64 - 11644473600,
                        ((ticks % 10_000_000) * 100) as u32).ok_or("历史修改时间无效")?.to_rfc3339(),
                    None => "0001-01-01T00:00:00Z".into(),
                };
                let row = json!({"jobId":job, "id":item.id, "sequence":item.sequence,
                    "size":size, "modified":modified, "sourceHash":item.hash, "path":item.basis.display_path()});
                append(item, &row, source)?;
            }
        }
    }
    cancelled(cancel)?;
    require(receipts.len() == items.len() && file.metadata()?.len() == position, "复制文件不完整。")?;
    Ok(PreparedFiles { file, descriptors, receipts })
}

pub(super) fn stage_member(peer: &mut Peer, root: &Path, policy: &Policy, request: &Value,
    row: &Value, output: &mut File, cancel: &AtomicBool) -> Result<(u64, String)>
{
    let directory = &row["isDirectory"];
    require((directory.is_null() || directory == false) &&
        (row["archiveMember"].is_object() ^ row["mailAttachment"].is_object()),
        "请在本页选择一个可打开的内部文件。")?;
    let size = count(row, "size")?;
    let verified = copy_item(&Admission::new(root, policy, request)?, row, size, output, peer, cancel)?;
    Ok((size, field(&verified, "sha256")?.to_owned()))
}
trait Sink{
    fn item(&mut self,name:&str,row:&Value,size:u64,copy:impl FnOnce(&mut dyn Write)->Result<Value>)->Result<Value>;
    fn auxiliary(&mut self,name:&str,size:u64,digest:&str,reader:&mut dyn Read,cancel:&AtomicBool)->Result<()>;
}
fn copy_aux(out:&mut dyn Write,size:u64,digest:&str,reader:&mut dyn Read,cancel:&AtomicBool)->Result<Value>{
    let mut sink=Checked::new(out,size,cancel)?;
    let mut buffer=vec![0u8;64*1024];
    loop{
        cancelled(cancel)?;
        let n=reader.read(&mut buffer)?;if n==0{break;}
        sink.write_all(&buffer[..n])?;
    }
    let actual=sink.finish()?;
    require(actual==digest,"副本清单摘要不一致")?;
    Ok(json!({"size":size,"sha256":actual}))
}
struct ZipSink<W:Write>{zip:Zip<W>,metadata:bool}
impl<W:Write> Sink for ZipSink<W>{
    fn item(&mut self,name:&str,row:&Value,size:u64,copy:impl FnOnce(&mut dyn Write)->Result<Value>)->Result<Value>{
        let directory=row["isDirectory"]==true;
        let entry=if directory{format!("{name}/")}else{name.into()};
        let stored=matches!(Path::new(name).extension().and_then(|s|s.to_str()).map(str::to_ascii_lowercase).as_deref(),
            Some("zip"|"7z"|"rar"|"gz"|"xz"|"bz2"|"png"|"jpg"|"jpeg"|"webp"|"mp4"|"mp3"|"docx"|"xlsx"|"pptx"|"pdf"));
        let (date,time)=if self.metadata&&!directory{zip_time(row)}else{(33,0)};
        let receipt=self.zip.entry(&entry,size,stored,directory,date,time,copy)?;
        if self.metadata&&!directory{
            if let Some(attributes)=receipt["observedAttributes"].as_u64(){self.zip.set_last_attributes(attributes as u32)?;}
        }
        Ok(receipt)
    }
    fn auxiliary(&mut self,name:&str,size:u64,digest:&str,reader:&mut dyn Read,cancel:&AtomicBool)->Result<()>{
        self.zip.entry(name,size,false,false,33,0,|out|{copy_aux(out,size,digest,reader,cancel)?;Ok(())})
    }
}
#[repr(C)]
struct BasicInfo{created:i64,accessed:i64,modified:i64,changed:i64,attributes:u32,padding:u32}
#[link(name="kernel32")]
extern "system"{
    fn SetFileInformationByHandle(file:*mut c_void,class:u32,info:*const c_void,size:u32)->i32;
    fn GetFileInformationByHandle(file:*mut c_void,info:*mut u32)->i32;
}
fn apply_metadata(file:&File,receipt:&Value)->Result<()>{
    let ticks=|key:&str|->Result<i64>{
        match receipt[key].as_u64(){None=>Ok(0),Some(n)=>Ok(i64::try_from(n)?)}
    };
    let attrs=receipt["observedAttributes"].as_u64().map(|n|n as u32&0x27);
    let info=BasicInfo{created:ticks("createdTicks")?,accessed:ticks("accessedTicks")?,modified:ticks("modifiedTicks")?,changed:0,
        attributes:attrs.map(|n|if n==0{0x80}else{n}).unwrap_or(0),padding:0};
    if info.created==0&&info.accessed==0&&info.modified==0&&attrs.is_none(){return Ok(());}
    require(unsafe{SetFileInformationByHandle(file.as_raw_handle(),0,(&info as *const BasicInfo).cast(),std::mem::size_of::<BasicInfo>() as u32)}!=0,
        &format!("无法保留普通文件元数据：{}",io::Error::last_os_error()))?;
    let observed=file.metadata()?;
    require((info.created==0||observed.creation_time()==info.created as u64)&&
        (info.accessed==0||observed.last_access_time()==info.accessed as u64)&&
        (info.modified==0||observed.last_write_time()==info.modified as u64)&&
        attrs.is_none_or(|n|observed.file_attributes()&0x27==n),"副本元数据回读不一致")
}
fn pin_output_dir(path:&Path)->Result<(File,(u32,u64))>{
    require(plain(path)?.is_dir(),"暂存子目录无效")?;
    let file=OpenOptions::new().access_mode(0x80).share_mode(3).custom_flags(0x02200000).open(path)?;
    let meta=file.metadata()?;
    require(meta.is_dir()&&meta.file_attributes()&BAD_ATTR==0,"暂存子目录身份变化")?;
    let mut info=[0u32;13];
    require(unsafe{GetFileInformationByHandle(file.as_raw_handle(),info.as_mut_ptr())}!=0,"无法确认暂存子目录身份")?;
    let id=((info[11] as u64)<<32)|info[12] as u64;
    require(id!=0,"暂存子目录身份无效")?;
    Ok((file,(info[7],id)))
}
enum Expected{Directory(u32,u64),File{size:u64,digest:String,metadata:Option<Value>}}
struct FolderSink<'a>{root:&'a Path,inventory:BTreeMap<String,Expected>,metadata:bool}
impl<'a> FolderSink<'a>{
    fn new(root:&'a Path,metadata:bool)->Self{Self{root,inventory:BTreeMap::new(),metadata}}
    // Keep every active ancestor pinned while creating/opening its child.
    // Only directories created by this transaction can be reused.
    fn directories(&mut self,name:&str,include_leaf:bool)->Result<Vec<File>>{
        require(safe_relative(name),"副本名称无效")?;
        let parts=name.split('/').collect::<Vec<_>>();
        let limit=if include_leaf{parts.len()}else{parts.len()-1};
        let mut current=String::new();let mut pins=Vec::new();
        for part in &parts[..limit]{
            if !current.is_empty(){current.push('/');}current.push_str(part);
            let path=self.root.join(&current);
            if !self.inventory.contains_key(&current){
                require(self.inventory.len()<100000,"副本目录节点超过预算")?;
                fs::create_dir(&path)?;
                let (file,(volume,id))=pin_output_dir(&path)?;
                self.inventory.insert(current.clone(),Expected::Directory(volume,id));pins.push(file);
            }else{
                let (file,(volume,id))=pin_output_dir(&path)?;
                require(matches!(self.inventory.get(&current),Some(Expected::Directory(v,i)) if *v==volume&&*i==id),"暂存子目录被替换或冲突")?;
                pins.push(file);
            }
        }
        Ok(pins)
    }
    fn save(&mut self,name:&str,metadata:bool,copy:impl FnOnce(&mut dyn Write)->Result<Value>)->Result<Value>{
        require(!self.inventory.contains_key(name)&&safe_relative(name),"副本名称重复或无效")?;
        let _pins=self.directories(name,false)?;
        let path=self.root.join(name);
        let mut file=OpenOptions::new().write(true).create_new(true).share_mode(0).custom_flags(0x00200000).open(path)?;
        let receipt=copy(&mut file)?;file.sync_all()?;
        let size=count(&receipt,"size")?;let digest=field(&receipt,"sha256")?.to_owned();
        require(file.metadata()?.len()==size,"目录副本写入长度不一致")?;
        self.inventory.insert(name.into(),Expected::File{size,digest,metadata:metadata.then(||receipt.clone())});Ok(receipt)
    }
    fn verify(&self,cancel:&AtomicBool)->Result<()>{
        let mut seen=0usize;
        self.verify_at("",cancel,&mut seen)?;
        require(seen==self.inventory.len(),"暂存目录成员缺失")
    }
    fn verify_at(&self,relative:&str,cancel:&AtomicBool,seen:&mut usize)->Result<()>{
        for entry in fs::read_dir(self.root.join(relative))?{
            cancelled(cancel)?;
            let entry=entry?;let name=entry.file_name();let name=name.to_str().ok_or("暂存文件名无效")?;
            let key=if relative.is_empty(){name.to_owned()}else{format!("{relative}/{name}")};
            let expected=self.inventory.get(&key).ok_or("暂存目录出现未知文件")?;
            let path=entry.path();let metadata=plain(&path)?;
            match expected{
                Expected::Directory(v,i)=>{
                    let (_pin,(volume,id))=pin_output_dir(&path)?;
                    require((*v,*i)==(volume,id),"暂存目录身份已变化")?;
                    self.verify_at(&key,cancel,seen)?;
                },
                Expected::File{size,digest,metadata:preserved}=>{
                    require(metadata.is_file()&&metadata.file_attributes()&BAD_ATTR==0&&metadata.len()==*size,"暂存文件身份已变化")?;
                    let mut file=OpenOptions::new().read(true).access_mode(if preserved.is_some(){0x80000100}else{0x80000000})
                        .share_mode(1).custom_flags(0x00200000).open(path)?;
                    require(file.metadata()?.file_attributes()&BAD_ATTR==0,"暂存文件属性已变化")?;
                    copy_aux(&mut io::sink(),*size,digest,&mut file,cancel)?;
                    if let Some(info)=preserved{apply_metadata(&file,info)?;}
                }
            }*seen+=1;
        }
        Ok(())
    }
}
impl Sink for FolderSink<'_>{
    fn item(&mut self,name:&str,row:&Value,_size:u64,copy:impl FnOnce(&mut dyn Write)->Result<Value>)->Result<Value>{
        if row["isDirectory"]==true{
            let result=copy(&mut io::sink())?;
            let _pins=self.directories(name,true)?;Ok(result)
        }else{self.save(name,self.metadata,copy)}
    }
    fn auxiliary(&mut self,name:&str,size:u64,digest:&str,reader:&mut dyn Read,cancel:&AtomicBool)->Result<()>{
        self.save(name,false,|out|copy_aux(out,size,digest,reader,cancel))?;
        Ok(())
    }
}
// Parent/contained preferences must see both sides of the entire scope.
// Default "both" keeps the previous single-pass path. Otherwise spool one
// validated snapshot on an exclusive delete-on-close handle, never query it
// a second time or retain all ResultItem graphs in memory.
struct Selection{file:File,parents:HashSet<PathBuf>,contained:HashSet<PathBuf>}
fn contained(row:&Value)->bool{!row["archiveMember"].is_null()||!row["mailAttachment"].is_null()}
impl Selection{
    fn prepare(parent:&Path,pager:&mut Pager<'_>,admission:&Admission<'_>,source:&mut impl Source,cancel:&AtomicBool,max_items:u64)->Result<Self>{
        let mut file=super::result_report::scratch(parent)?;
        let mut parents=HashSet::new();let mut members=HashSet::new();
        let mut bytes=0usize;let mut path_bytes=0usize;
        {
            let mut writer=BufWriter::with_capacity(65536,&mut file);
            loop{
                let (page,response)=pager.next(cancel,|request|source.page(request))?;
                require(page.total<=max_items,"文件副本项数超过当前格式预算，请缩小范围")?;
                for row in response["items"].as_array().unwrap(){
                    cancelled(cancel)?;
                    let size=count(row,"size")?;
                    let path=admit_item(admission,row,size)?;
                    if row["isDirectory"]!=true{
                        let set=if contained(row){&mut members}else{&mut parents};
                        if !set.contains(&path){
                            let len=field(row,"path")?.len();
                            require(len<=32*1024*1024-path_bytes,"父子来源索引超过32MiB预算")?;
                            path_bytes+=len;set.insert(path);
                        }
                    }
                    let record=serde_json::to_vec(row)?;
                    require(record.len()<=1024*1024&&record.len()+1<=256*1024*1024-bytes,"父子选择暂存超过预算")?;
                    writer.write_all(&record)?;writer.write_all(b"\n")?;bytes+=record.len()+1;
                }
                if pager.finished{break;}
            }
            writer.flush()?;
        }
        require(file.metadata()?.len()==bytes as u64,"父子选择暂存长度不一致")?;
        file.seek(SeekFrom::Start(0))?;
        Ok(Self{file,parents,contained:members})
    }
}
struct Manifest{writer:BufWriter<File>,bytes:u64,hash:Digest}
impl Manifest{
    fn new(parent:&Path)->Result<Self>{
        Ok(Self{writer:BufWriter::with_capacity(65536,super::result_report::scratch(parent)?),bytes:0,hash:Digest::new()?})
    }
    fn record(&mut self,row:&Value)->Result<()>{
        let bytes=serde_json::to_vec(row)?;
        require(bytes.len() as u64+1<=MAX_MANIFEST-self.bytes,"副本清单超过128MiB预算")?;
        self.writer.write_all(&bytes)?;self.writer.write_all(b"\n")?;
        self.hash.update(&bytes)?;self.hash.update(b"\n")?;
        self.bytes+=bytes.len() as u64+1;Ok(())
    }
    fn finish(mut self)->Result<(File,u64,String)>{
        self.writer.flush()?;
        let mut file=self.writer.into_inner().map_err(|e|e.into_error())?;
        require(file.metadata()?.len()==self.bytes,"副本清单暂存长度不一致")?;
        file.seek(SeekFrom::Start(0))?;
        Ok((file,self.bytes,self.hash.finish()?))
    }
}
struct Batch{manifest:Manifest,files:u64,directories:u64,total:u64,metadata_only:u64,skipped:u64,names:Names,options:Options}
impl Batch{
    fn new(admission:&Admission<'_>,options:Options,parent:&Path)->Result<Self>{
        Ok(Self{manifest:Manifest::new(parent)?,files:0,directories:0,total:0,metadata_only:0,skipped:0,names:Names::new(&admission.roots,options)?,options})
    }
    fn processed(&self)->u64{self.files+self.directories+self.skipped}
    fn row(&mut self,row:&Value,admission:&Admission<'_>,sink:&mut impl Sink,source:&mut impl Source,cancel:&AtomicBool,skip:bool)->Result<()>{
        cancelled(cancel)?;
        let size=count(row,"size")?;
        let path=admit_item(admission,row,size)?;
        let (entry,info)=if skip{
            self.skipped+=1;
            (Value::Null,json!({"kind":"skipped","reason":if self.options.parents==1{"prefer-contained"}else{"prefer-parent"}}))
        }else{
            require(size<=MAX_BYTES-self.total,"文件副本超过16GiB预算")?;
            let name=if self.options.layout==0{numbered_name(row,self.files+self.directories+1)?}else{self.names.add(row,&path)?};
            let mut info=sink.item(&name,row,size,|out|copy_item(admission,row,size,out,source,cancel))?;
            if !self.options.metadata{
                if let Some(fields)=info.as_object_mut(){
                    for key in ["createdTicks","accessedTicks","modifiedTicks"]{fields.remove(key);}
                }
            }
            self.total+=size;
            if row["isDirectory"]==true{self.directories+=1;}else{self.files+=1;}
            if info["verification"]=="size-and-time-only"{self.metadata_only+=1;}
            (json!(if row["isDirectory"]==true{format!("{name}/")}else{name}),info)
        };
        let record=json!({"entry":entry,"source":row["path"],"originalName":row["name"],"jobId":row["jobId"],"id":row["id"],"sequence":row["sequence"],
            "archiveMember":row["archiveMember"],"mailAttachment":row["mailAttachment"],"originalModified":row["modified"],
            "createdUtc":row["createdUtc"],"accessedUtc":row["accessedUtc"],"copy":info});
        self.manifest.record(&record)
    }
}
fn run(snapshot:&Snapshot,admission:&Admission<'_>,options:Options,scratch_parent:&Path,sink:&mut impl Sink,source:&mut impl Source,cancel:&AtomicBool,max_items:u64,mut progress:impl FnMut(u64,u64))->Result<Value>{
    let mut pager=Pager::new(snapshot);let mut batch=Batch::new(admission,options,scratch_parent)?;
    if options.parents!=0{
        let Selection{file,parents,contained:members}=Selection::prepare(scratch_parent,&mut pager,admission,source,cancel,max_items)?;
        let mut reader=BufReader::with_capacity(65536,file);
        let mut line=Vec::new();
        loop{
            cancelled(cancel)?;
            line.clear();
            let n=(&mut reader).take(1024*1024+2).read_until(b'\n',&mut line)?;
            if n==0{break;}
            require(n<=1024*1024+1&&line.last()==Some(&b'\n')&&batch.processed()<pager.rows,"父子选择暂存记录无效")?;
            let row=report_transfer::parse(&line[..n-1])?;
            let path=Path::new(field(&row,"path")?);
            let skip=row["isDirectory"]!=true&&
                (options.parents==1&&!contained(&row)&&members.contains(path)||options.parents==2&&contained(&row)&&parents.contains(path));
            batch.row(&row,admission,sink,source,cancel,skip)?;
            progress(batch.processed(),pager.rows);
        }
        // The exclusive spool closes and is deleted before publication.
        drop(reader);
    }else{
    loop{
        let (page,response)=pager.next(cancel,|request|source.page(request))?;
        require(page.total<=max_items,"文件副本项数超过当前格式预算，请缩小范围")?;
        for row in response["items"].as_array().unwrap(){
            batch.row(row,admission,sink,source,cancel,false)?;
            progress(batch.processed(),page.total);
        }
        if pager.finished{break;}
    }
    }
    cancelled(cancel)?;
    require(batch.processed()==pager.rows,"副本项目总数不一致")?;
    let notes=format!("{NOTE_TEXT}\r\n选择：{}；省略 {} 项。\r\n",options.receipt(),batch.skipped);
    let (mut manifest,manifest_size,manifest_hash)=batch.manifest.finish()?;
    require(manifest_size+notes.len() as u64<=MAX_BYTES-batch.total,"副本含清单后超过16GiB预算")?;
    sink.auxiliary(MANIFEST,manifest_size,&manifest_hash,&mut manifest,cancel)?;
    drop(manifest);
    let mut note=notes.as_bytes();
    let note_hash=sha256(note,note.len() as u64)?;
    sink.auxiliary(NOTE,note.len() as u64,&note_hash,&mut note,cancel)?;
    Ok(json!({"jobId":snapshot.job,"boundary":snapshot.boundary,"rows":pager.rows,"pages":pager.pages,"files":batch.files,"directories":batch.directories,
        "copiedBytes":batch.total,"metadataOnly":batch.metadata_only,"manifestBytes":manifest_size,"manifestSha256":manifest_hash,
        "fileCopies":true,"skipped":batch.skipped,"options":options.receipt(),
        "selection":super::result_selection::description(snapshot.selected.as_ref())}))
}
pub(super) fn export(dest:Destination,snapshot:&Snapshot,request:&Value,root:&Path,policy:&Policy,format:Format,options:Options,cancel:&AtomicBool,peer:&mut Peer,progress:impl FnMut(u64,u64))->Result<Value>{
    export_with(dest,snapshot,request,root,policy,format,options,cancel,peer,progress)
}
fn export_with(dest:Destination,snapshot:&Snapshot,request:&Value,root:&Path,policy:&Policy,format:Format,options:Options,cancel:&AtomicBool,source:&mut impl Source,progress:impl FnMut(u64,u64))->Result<Value>{
    let mut admission=Admission::new(root,policy,request)?;
    admission.approved_target=dest.approved_identity();
    if format.folder(){
        result_export::publish_directory(dest,cancel,|path|{
            let mut sink=FolderSink::new(path,options.metadata);
            let mut receipt=run(snapshot,&admission,options,path,&mut sink,source,cancel,FOLDER_ITEMS,progress)?;
            sink.verify(cancel)?;receipt["format"]=json!("folder");Ok(receipt)
        })
    }else{
        require(matches!(format,Format::Zip),"文件副本格式无效")?;
        result_export::publish(dest,cancel,|file,parent|{
            let mut sink=ZipSink{zip:Zip::new(Output::with_limit(file,super::zip_stream::OUTPUT_LIMIT)?),metadata:options.metadata};
            let mut receipt=run(snapshot,&admission,options,parent,&mut sink,source,cancel,ZIP_ITEMS,progress)?;
            let (bytes,digest)=sink.zip.finish()?.finish()?;
            receipt["bytes"]=json!(bytes);receipt["sha256"]=json!(digest);receipt["format"]=json!("zip");Ok(receipt)
        })
    }
}

#[cfg(test)]
mod tests{
    use super::*;
    use crate::{result_query::{Draft,Query},report_transfer::tests::wire};
    use chrono::SecondsFormat;
    use std::{io::Cursor,sync::atomic::Ordering,time::{SystemTime,UNIX_EPOCH}};
    struct Fixture(PathBuf);
    impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
    fn fixture()->(PathBuf,Fixture){
        let base=PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").expect("isolated build target"));
        let root=base.join(format!("fs-copy-export-{}-{}",std::process::id(),SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()));
        fs::create_dir(&root).unwrap();(root.clone(),Fixture(root))
    }
    fn stamp(path:&Path)->String{
        let ticks=fs::metadata(path).unwrap().last_write_time();
        let unix=ticks as i128-11644473600i128*10_000_000;
        DateTime::<Utc>::from_timestamp(unix.div_euclid(10_000_000) as i64,(unix.rem_euclid(10_000_000)*100) as u32)
            .unwrap().to_rfc3339_opts(SecondsFormat::Nanos,true)
    }
    fn record(path:&Path,n:u64,bytes:&[u8],directory:bool)->Value{
        json!({"id":format!("record-{n}"),"jobId":"copies-job","path":path,"name":path.file_name().unwrap().to_str().unwrap(),
            "sequence":n,"size":bytes.len(),"modified":stamp(path),"isDirectory":directory,
            "match":"Matched","coverage":"Complete","matchCount":1,"countComplete":true,"provider":"text",
            "sourceHash":if directory{Value::Null}else{json!(sha256(bytes,bytes.len() as u64).unwrap())},"ruleResults":[]})
    }
    struct Fake{rows:Vec<Value>,members:BTreeMap<u64,Vec<u8>>,calls:usize,fail:bool}
    impl Source for Fake{
        fn page(&mut self,request:Value)->Result<Value>{
            assert_eq!(request["boundary"],100);assert_eq!(request["jobId"],"copies-job");
            let start=if request["cursor"].is_null(){0}else{assert_eq!(request["cursor"],"next");50};
            let end=(start+50).min(self.rows.len());
            Ok(json!({"boundary":100,"total":self.rows.len(),"items":&self.rows[start..end],"nextCursor":if end<self.rows.len(){Some("next")}else{None}}))
        }
        fn member(&mut self,request:Value,mut output:&mut dyn Write,maximum:u64,cancel:&AtomicBool)->Result<Value>{
            self.calls+=1;
            let n=count(&request,"sequence")?;
            assert_eq!(request["jobId"],"copies-job");assert_eq!(request["itemId"],format!("record-{n}"));
            let bytes=self.members.get(&n).expect("virtual member");
            let mut stream=wire(bytes,"member");
            if self.fail{stream.pop();}
            report_transfer::receive(&mut Cursor::new(stream),"member",&mut output,maximum,cancel)
        }
    }
    fn seed(root:&Path)->Fake{
        let files=root.join("files");fs::create_dir(&files).unwrap();
        let mut rows=Vec::new();let mut members=BTreeMap::new();
        // Repeated names from distinct directories and a compressible file.
        for n in 1..=50u64{
            let parent=files.join(format!("目录-{n:02}"));fs::create_dir(&parent).unwrap();
            let path=parent.join(if n==3{"照片.png"}else{"合同.txt"});
            let bytes=if n==1{vec![b'A';131089]}else if n==2{Vec::new()}else{format!("编号{n}：合成正文\n").repeat(12).into_bytes()};
            fs::write(&path,&bytes).unwrap();
            let mut row=record(&path,n,&bytes,false);
            if n==2{row["sourceHash"]=Value::Null;} // metadata-only evidence
            rows.push(row);
        }
        let archive=files.join("container.zip");let container=b"synthetic container, not member";fs::write(&archive,container).unwrap();
        let member=vec![42u8;65537];
        let mut row=record(&archive,51,&member,false);
        row["name"]=json!("../NUL.txt");
        row["archiveMember"]=json!({"containerPath":archive,"containerSha256":sha256(container.as_slice(),container.len() as u64).unwrap(),
            "entryIndex":7,"entryName":"../../NUL.txt","uncompressedSize":member.len()});
        rows.push(row);members.insert(51,member);
        let mail=files.join("message.eml");let message=b"synthetic mail";fs::write(&mail,message).unwrap();
        let payload="邮件附件\n😀".repeat(17).into_bytes();
        let mut row=record(&mail,52,&payload,false);
        row["name"]=json!("附件.txt");
        row["mailAttachment"]=json!({"messagePath":mail,"messageSha256":sha256(message.as_slice(),message.len() as u64).unwrap(),"partIndex":2,
            "name":"附件.txt","decodedSize":payload.len()});
        rows.push(row);members.insert(52,payload);
        let folder=files.join("空目录");fs::create_dir(&folder).unwrap();
        fs::write(folder.join("unselected.txt"),b"not selected").unwrap();
        rows.push(record(&folder,53,b"",true));
        Fake{rows,members,calls:0,fail:false}
    }
    fn snapshot(n:u64)->Snapshot{
        Snapshot{job:"copies-job".into(),boundary:100,total:Some(n),query:Query::parse(Draft{sort:6,..Default::default()}).unwrap(),selected:None,ordered:None,annotation_boundary:None}
    }
    fn request(root:&Path)->Value{json!({"roots":[root.join("files")],"excludedRoots":[]})}
    fn destination(root:&Path,name:&str,format:Format)->Destination{
        let folder=result_export::qa_directory(root).unwrap();
        result_export::destination(root,&Policy::Qa,folder.to_str().unwrap(),name,format).unwrap()
    }
    fn export(root:&Path,source:&mut Fake,name:&str,format:Format,cancel:&AtomicBool,progress:impl FnMut(u64,u64))->Result<Value>{
        export_with(destination(root,name,format),&snapshot(source.rows.len() as u64),&request(root),root,&Policy::Qa,format,Options::default(),cancel,source,progress)
    }
    #[test]
    fn shortcut_open_checks_every_hop_and_never_dispatches_link_bytes() {
        use crate::result_shell::{open_ordinary, Request, Target};
        let (root, _fixture) = fixture();
        let folder = root.join("files");
        fs::create_dir(&folder).unwrap();
        let first = folder.join("甲.lnk");
        let second = folder.join("乙.LNK");
        let document = folder.join("文本.txt");
        fs::write(&document, b"abc").unwrap();
        let link = |relative: &str, consent: bool| {
            let mut data = vec![0u8; 76];
            data[0] = 76;
            data[4..20].copy_from_slice(&[1,20,2,0,0,0,0,0,192,0,0,0,0,0,0,70]);
            data[20] = 136 | u8::from(consent);
            if consent { data.extend([2,0,0,0]); }
            data.extend((relative.encode_utf16().count() as u16).to_le_bytes());
            data.extend(relative.encode_utf16().flat_map(u16::to_le_bytes));
            data.extend([0;4]);
            data
        };
        let bytes = link("乙.LNK", false);
        fs::write(&first, &bytes).unwrap();
        fs::write(&second, link(r".\文本.txt", true)).unwrap();
        let mut item = crate::result_selection::tests::item("甲.lnk", 1);
        item.shell = Target::from_row(&record(&first, 1, &bytes, false), first.to_str().unwrap());
        let batch = [Request::from_item(&item, Some("job")).unwrap()];
        let mut sent = 0;
        for accept in [false, true] {
            let opened = open_ordinary(&batch, None, &root, &Policy::Qa, || true, |message, shortcut| {
                assert!(shortcut == crate::result_shell::OpenDialog::Shortcut && message.contains("乙.LNK") && message.contains("文本.txt"));
                Ok(accept)
            }, |resolved| {
                assert_eq!(resolved.copy_source(&root, &Policy::Qa)?, document);
                sent += 1;
                Ok(())
            }).unwrap();
            assert_eq!(opened, accept);
        }
        assert_eq!(sent, 1);
        let prompts = std::cell::RefCell::new(Vec::new());
        let many = vec![batch[0].clone(); 11];
        assert!(!open_ordinary(&many, None, &root, &Policy::Qa, || true, |_, shortcut| {
            let shortcut = shortcut == crate::result_shell::OpenDialog::Shortcut;
            prompts.borrow_mut().push(shortcut);
            Ok(shortcut)
        }, |_| panic!("cancelled batch")).unwrap());
        assert_eq!(prompts.into_inner(), [vec![true; 11], vec![false]].concat());
        let changed = open_ordinary(&batch, None, &root, &Policy::Qa, || true, |_, _| {
            fs::write(&second, link(r".\文二.txt", true))?;
            Ok(true)
        }, |_| panic!("modified")).unwrap_err();
        assert!(changed.to_string().contains("快捷方式内容已变化"));
        for invalid in ["甲.lnk", r"..\outside.txt", r"\\server\file", "文件:stream"] {
            fs::write(&second, link(invalid, false)).unwrap();
            assert!(open_ordinary(&batch, None, &root, &Policy::Qa, || true,
                |_, _| panic!("invalid"), |_| panic!("invalid")).is_err());
        }
        let parse = |data: &[u8]| crate::exclusion_picker::shortcut::open_location(data, &first, |_, _| false);
        for end in 0..bytes.len() { assert!(parse(&bytes[..end]).is_err()); }
        for flag in [16, 32] {
            let mut invalid = bytes.clone();
            invalid[20] |= flag;
            assert!(parse(&invalid).unwrap_err().to_string().contains("启动设置"));
        }
    }

    #[test]
    fn picker_rechecks_each_approval_and_stops_on_cancel_or_removal() {
        use crate::{result_save_copy::stamp, result_shell::reconfirm_source};
        let (root, _fixture) = fixture();
        let path = root.join("选取.txt");
        let read = || stamp(&path).unwrap().unwrap();
        fs::write(&path, b"a").unwrap();
        let original = read();
        fs::write(&path, b"ab").unwrap();
        let mut count = 0;
        let approved = reconfirm_source(original, || Ok(read()), || {
            count += 1;
            if count == 1 { fs::write(&path, b"abc")?; }
            assert!(count <= 2);
            Ok(true)
        }).unwrap().unwrap();
        assert_eq!(count, 2);
        assert!(approved == read());
        assert!(reconfirm_source(approved, || Ok(read()), || panic!("unchanged")).unwrap().is_some());
        fs::write(&path, b"abcd").unwrap();
        assert!(reconfirm_source(approved, || Ok(read()), || Ok(false)).unwrap().is_none());
        assert!(reconfirm_source(approved, || stamp(&path)?.ok_or_else(|| "missing".into()), || {
            fs::remove_file(&path)?;
            Ok(true)
        }).is_err());
    }

    #[test]
    fn open_single_reconfirms_until_stable_or_cancelled() {
        use crate::result_shell::{open_ordinary, OpenDialog, Request, Target};
        let (root, _fixture) = fixture();
        let folder = root.join("files");
        fs::create_dir(&folder).unwrap();
        let path = folder.join("文本.txt");
        fs::write(&path, b"a").unwrap();
        let mut item = crate::result_selection::tests::item("文本.txt", 1);
        item.shell = Target::from_row(&record(&path, 1, b"a", false), path.to_str().unwrap());
        let requests = [Request::from_item(&item, Some("job")).unwrap()];
        for accept in [false, true] {
            fs::write(&path, b"ab").unwrap();
            let count = std::cell::Cell::new(0);
            let mut sent = false;
            let opened = open_ordinary(&requests, None, &root, &Policy::Qa, || true, |prompt, dialog| {
                let n = count.get();
                count.set(n + 1);
                if n == 0 {
                    assert_eq!(dialog, OpenDialog::Files);
                    fs::write(&path, b"abc")?;
                    return Ok(true);
                }
                assert_eq!(dialog, OpenDialog::FileAction);
                assert_eq!(prompt, "文件已变化，是否使用当前文件？");
                assert!(n <= 2);
                if n == 1 && accept { fs::write(&path, b"abcd")?; }
                Ok(accept)
            }, |_| { sent = true; Ok(()) }).unwrap();
            assert_eq!((opened, sent), (accept, accept));
            assert_eq!(count.get(), if accept { 3 } else { 2 });
        }
    }

    #[test]
    fn open_checks_before_dispatch_after_approval_and_between_files() {
        use crate::result_shell::{open_ordinary, Request, Target};
        let (root, _fixture) = fixture();
        let folder = root.join("files");
        fs::create_dir(&folder).unwrap();
        let files = [folder.join("甲.txt"), folder.join("乙.txt")];
        let requests = files.iter().enumerate().map(|(index, path)| {
            fs::write(path, b"abc").unwrap();
            let mut item = crate::result_selection::tests::item(path.file_name().unwrap().to_str().unwrap(), index as u64 + 1);
            item.shell = Target::from_row(&record(path, item.sequence, b"abc", false), path.to_str().unwrap());
            Request::from_item(&item, Some("job")).unwrap()
        }).collect::<Vec<_>>();
        let mut sent = 0;
        let failure = open_ordinary(&requests, None, &root, &Policy::Qa, || true,
            |_, _| panic!("unchanged batch"), |_| {
                sent += 1;
                fs::write(&files[1], b"changed")?;
                Ok(())
            }).unwrap_err().to_string();
        assert_eq!(sent, 1);
        assert!(failure.contains("已有 1 项") && failure.contains("乙.txt"));
        let cancelled = open_ordinary(&requests, None, &root, &Policy::Qa, || true, |prompt, _| {
            assert_eq!(prompt, "所选文件中有 1 项已变化：\n乙.txt\n是否打开当前的 2 项？");
            Ok(false)
        }, |_| panic!("cancelled")).unwrap();
        assert!(!cancelled);
        let failure = open_ordinary(&requests, None, &root, &Policy::Qa, || true, |_, _| {
            fs::rename(&files[0], folder.join("old.txt"))?;
            fs::write(&files[0], b"abc")?;
            Ok(true)
        }, |_| panic!("replacement")).unwrap_err().to_string();
        assert!(failure.contains("甲.txt") && failure.contains("在检查后发生变化"));
        assert!(!open_ordinary(&requests, None, &root, &Policy::Qa, || false,
            |_, _| panic!("stale selection"), |_| panic!("stale selection")).unwrap());
        let failure = open_ordinary(&requests, None, &root, &Policy::Qa, || true,
            |_, _| Ok(true), |_| Err("模拟失败".into())).unwrap_err().to_string();
        assert_eq!(failure, "“甲.txt”打开未完成，之前已有 0 项交给系统处理；模拟失败");
        fs::remove_file(&files[1]).unwrap();
        let missing = open_ordinary(&requests, None, &root, &Policy::Qa, || true,
            |_, _| panic!("incomplete batch"), |_| panic!("incomplete batch")).unwrap_err().to_string();
        assert!(missing.contains("乙.txt") && missing.contains("已移动或删除"));
    }

    #[test]
    fn drag_rechecks_file_length_and_time_and_directory_time() {
        use crate::result_shell::Target;
        let (root, _fixture) = fixture();
        let folder = root.join("files");
        fs::create_dir(&folder).unwrap();
        let file = folder.join("拖出.txt");
        fs::write(&file, b"abc").unwrap();
        for path in [&file, &folder] {
            let mut row = record(path, 1, b"abc", path.is_dir());
            let name = path.to_str().unwrap();
            let target = Target::from_row(&row, name).unwrap();
            assert_eq!(target.drag_path(&root, &Policy::Qa).unwrap(), name);
            row["modified"] = json!("2000-01-01T00:00:00Z");
            assert!(Target::from_row(&row, name).unwrap().drag_path(&root, &Policy::Qa).is_err());
            if path.is_file() {
                row["modified"] = json!(stamp(path));
                row["size"] = json!(4);
                let stale = Target::from_row(&row, name).unwrap();
                assert!(stale.drag_path(&root, &Policy::Qa).is_err());
                assert!(stale.clipboard_path(&root, &Policy::Qa).is_ok());
            }
        }
    }

    #[test]
    fn virtual_copy_mixed_page_and_hidden_members_use_verified_bytes_and_clean_up() {
        use crate::{result_selection::Selection, result_page::Page};
        let (root, _fixture) = fixture();
        let mut source = seed(&root);
        let response = json!({"items": source.rows, "total":53, "boundary":100});
        let page = Page::parse(&response, "copies-job", Some(100), None, 100).unwrap();
        let rows = [&page.items[0], &page.items[50], &page.items[51]];
        let mut selection = Selection::default();
        for item in rows { selection.set(std::slice::from_ref(item), None, true).unwrap(); }
        let cancel = AtomicBool::new(false);
        let run = |source: &mut Fake, all| {
            let visible = if all { &page.items[..1] } else { &page.items[..] };
            let items = selection.clipboard_items(visible, all)?;
            prepare_virtual(source, &root, &root, &Policy::Qa, &request(&root), "copies-job", 100,
                &selection, &items, &cancel)
        };
        let mut expected = vec![b'A';131089];
        expected.extend_from_slice(&source.members[&51]);
        expected.extend_from_slice(&source.members[&52]);
        for all in [false, true] {
            let mut prepared = run(&mut source, all).unwrap();
            assert_eq!(prepared.receipts.len(), 3);
            prepared.file.rewind().unwrap();
            let mut bytes = Vec::new();
            prepared.file.read_to_end(&mut bytes).unwrap();
            assert_eq!(bytes, expected);
        }
        source.rows[50]["archiveMember"]["entryIndex"] = json!(8);
        assert!(run(&mut source, true).is_err());
        source.rows[50]["archiveMember"]["entryIndex"] = json!(7);
        source.fail = true;
        assert!(run(&mut source, false).is_err());
        cancel.store(true, Ordering::Release);
        assert!(run(&mut source, true).is_err());
        assert_eq!(fs::read_dir(&root).unwrap().count(), 1);
    }

    fn success(root:&Path)->Vec<Value>{
        let mut source=seed(root);let cancel=AtomicBool::new(false);
        let mut receipts=Vec::new();
        for (name,format) in [("文件副本.zip",Format::Zip),("文件副本",Format::Folder)]{
            let receipt=export(root,&mut source,name,format,&cancel,|_,_|{}).unwrap();
            assert_eq!(receipt["rows"],53);assert_eq!(receipt["pages"],2);
            assert_eq!(receipt["files"],52);assert_eq!(receipt["directories"],1);
            assert_eq!(receipt["metadataOnly"],1);assert_eq!(receipt["published"],true);
            receipts.push(receipt);
        }
        assert_eq!(source.calls,4);
        let target=root.join("exports/文件副本");
        assert_eq!(fs::read(target.join("000051_NUL.txt")).unwrap(),source.members[&51]);
        assert_eq!(fs::read(target.join("000052_附件.txt")).unwrap(),source.members[&52]);
        assert!(fs::read_dir(target.join("000053_空目录")).unwrap().next().is_none());
        assert_eq!(fs::read(root.join("files/空目录/unselected.txt")).unwrap(),b"not selected");
        assert_eq!(fs::read_dir(root.join("exports")).unwrap().count(),2);
        receipts
    }
    fn layout_success(root:&Path)->Vec<Value>{
        fs::create_dir(root).unwrap();
        let mut source=seed(root);let cancel=AtomicBool::new(false);
        // The parent rows are on page one and their members are on page two.
        let container=root.join("files/container.zip");
        let mail=root.join("files/message.eml");
        source.rows[0]=record(&container,1,&fs::read(&container).unwrap(),false);
        source.rows[1]=record(&mail,2,&fs::read(&mail).unwrap(),false);
        let folder=root.join("files/目录-04");
        fs::write(folder.join("unselected.txt"),b"must not expand").unwrap();
        source.rows.push(record(&folder,54,b"",true));
        // A real file with fixed times and hidden/archive flags. Metadata is
        // checked by the independent reader against the copied manifest.
        let photo=root.join("files/目录-03/照片.png");
        let ticks=133_485_408_000_000_000u64;
        {
            let file=OpenOptions::new().access_mode(0x180).share_mode(0).open(&photo).unwrap();
            apply_metadata(&file,&json!({"createdTicks":ticks-10000000,"accessedTicks":ticks-20000000,"modifiedTicks":ticks,"observedAttributes":34})).unwrap();
        }
        source.rows[2]=record(&photo,3,&fs::read(&photo).unwrap(),false);
        let execute=|source:&mut Fake,name:&str,format,options|{
            export_with(destination(root,name,format),&snapshot(source.rows.len() as u64),&request(root),root,&Policy::Qa,format,options,&cancel,source,|_,_|{})
        };
        let prefer=Options::parse(1,0,1,true).unwrap();
        let zip=execute(&mut source,"source.zip",Format::Zip,prefer).unwrap();
        let folder_receipt=execute(&mut source,"source",Format::Folder,prefer).unwrap();
        for r in [&zip,&folder_receipt]{
            assert_eq!(r["rows"],54);assert_eq!(r["files"],50);assert_eq!(r["directories"],2);
            assert_eq!(r["skipped"],2);assert_eq!(r["pages"],2);
        }
        assert_eq!(source.calls,4);
        let base=root.join("exports/source/files/来源01_files");
        assert!(!base.join("container.zip").exists());assert!(!base.join("message.eml").exists());
        assert_eq!(fs::read(base.join("container.zip_内部文件/_/_/_NUL.txt")).unwrap(),source.members[&51]);
        assert!(base.join("目录-04/合同.txt").is_file());assert!(!base.join("目录-04/unselected.txt").exists());
        let copied=fs::metadata(base.join("目录-03/照片.png")).unwrap();
        assert_eq!(copied.file_attributes()&0x27,34);assert_eq!(copied.last_write_time(),ticks);
        assert_eq!(copied.creation_time(),ticks-10000000);
        let common=execute(&mut source,"common.zip",Format::Zip,Options::parse(2,0,2,false).unwrap()).unwrap();
        assert_eq!(common["skipped"],2);assert_eq!(source.calls,4);
        let flat=execute(&mut source,"flat.zip",Format::Zip,Options::parse(3,0,0,false).unwrap()).unwrap();
        assert_eq!(flat["skipped"],0);assert_eq!(flat["files"],52);assert_eq!(source.calls,6);
        assert!(execute(&mut source,"strict.zip",Format::Zip,Options::parse(3,1,0,false).unwrap()).is_err());
        assert!(!root.join("exports/strict.zip").exists());
        assert_eq!(fs::read_dir(root.join("exports")).unwrap().count(),4);
        vec![zip,folder_receipt,common,flat]
    }
    #[test]fn layouts_parent_policies_and_metadata_work_across_pages(){
        let (root,_fixture)=fixture();layout_success(&root.join("layout-check"));
    }
    #[test]fn cancelled_writer_does_not_return_retryable_interruption(){
        let cancel=AtomicBool::new(true);let mut bytes=Vec::new();
        let mut sink=Checked::new(&mut bytes,1,&cancel).unwrap();
        assert_eq!(sink.write_all(b"x").unwrap_err().kind(),io::ErrorKind::Other);
        assert!(bytes.is_empty());
    }
    // This explicit fixture alone writes multi-GiB data. Default test runs
    // retain the small regressions and do not allocate large files.
    fn large_success(root:&Path)->Value{
        use std::time::Instant;
        #[link(name="kernel32")]
        extern "system"{
            fn DeviceIoControl(file:*mut c_void,code:u32,input:*const c_void,input_len:u32,output:*mut c_void,
                output_len:u32,returned:*mut u32,overlapped:*mut c_void)->i32;
        }
        const SIZE:u64=4*1024*1024*1024+257;
        fs::create_dir(root).unwrap();let files=root.join("files");fs::create_dir(&files).unwrap();
        let make=|path:&Path|{
            let mut f=OpenOptions::new().write(true).create_new(true).open(path).unwrap();
            let mut returned=0u32;
            // NTFS sparse synthetic input avoids reserving 8GiB for zeros.
            assert_ne!(unsafe{DeviceIoControl(f.as_raw_handle(),0x900C4,std::ptr::null(),0,
                std::ptr::null_mut(),0,&mut returned,std::ptr::null_mut())},0);
            f.set_len(SIZE).unwrap();f.write_all(b"ZIP64 synthetic beginning").unwrap();
            f.seek(SeekFrom::End(-19)).unwrap();f.write_all(b"ZIP64 synthetic end").unwrap();
            f.sync_all().unwrap();
        };
        let stored=files.join("large-stored.zip");let deflated=files.join("large-deflated.txt");
        make(&stored);make(&deflated);
        let digest=sha256(File::open(&stored).unwrap(),SIZE).unwrap();
        let mut first=record(&stored,1,b"",false);
        first["size"]=json!(SIZE);first["sourceHash"]=json!(digest);
        let mut second=record(&deflated,2,b"",false);
        second["size"]=json!(SIZE);second["sourceHash"]=json!(digest);
        let tail=files.join("tail.txt");fs::write(&tail,b"after 4GiB offset").unwrap();
        let third=record(&tail,3,b"after 4GiB offset",false);
        let mut source=Fake{rows:vec![first,second,third],members:BTreeMap::new(),calls:0,fail:false};
        let cancel=AtomicBool::new(false);
        let timer=Instant::now();
        let receipt=export(root,&mut source,"large.zip",Format::Zip,&cancel,|_,_|{}).unwrap();
        assert_eq!(receipt["rows"],3);assert_eq!(receipt["copiedBytes"],SIZE*2+17);
        assert!(receipt["bytes"].as_u64().unwrap()>u32::MAX as u64);assert_eq!(source.calls,0);
        let elapsed=timer.elapsed().as_millis();
        let many=root.join("many.zip");
        let mut writer=Zip::new(BufWriter::with_capacity(65536,OpenOptions::new().write(true).create_new(true).open(&many).unwrap()));
        for n in 0..65536{
            writer.entry(&format!("entry-{n:05}.txt"),0,true,false,33,0,|_|Ok(())).unwrap();
        }
        let file=writer.finish().unwrap().into_inner().unwrap();file.sync_all().unwrap();drop(file);
        let many_bytes=fs::metadata(&many).unwrap().len();
        json!({"receipt":receipt,"sourceSize":SIZE,"sourceSha256":digest,"elapsedMs":elapsed,
            "sourceSparse":true,"manyPath":many,"manyEntries":65536,"manyBytes":many_bytes,
            "manySha256":sha256(File::open(&many).unwrap(),many_bytes).unwrap()})
    }
    #[test]fn independent_zip64_fixture(){
        let Some(path)=std::env::var_os("SEARCHTOOL_ZIP64_FIXTURE")else{return;};
        let root=PathBuf::from(path);let base=PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").unwrap());
        assert_eq!(root.canonicalize().unwrap().parent(),Some(base.canonicalize().unwrap().as_path()));
        assert!(root.file_name().and_then(|s|s.to_str()).is_some_and(|s|s.strip_prefix("fs-copy-export-fixture-")
            .is_some_and(|n|n.len()==32&&n.bytes().all(|b|b.is_ascii_hexdigit()))));
        let marker:Value=serde_json::from_slice(&fs::read(root.join("fixture.json")).unwrap()).unwrap();
        assert_eq!(marker,json!({"kind":"SearchToolSyntheticCopyExport","path":root}));
        let proof=large_success(&root.join("zip64-check"));
        let mut file=OpenOptions::new().write(true).create_new(true).open(root.join("zip64-receipt.json")).unwrap();
        file.write_all(&serde_json::to_vec(&proof).unwrap()).unwrap();file.sync_all().unwrap();
    }
    #[test]fn copy_export_preserves_members_and_numbered_names(){
        let (root,_fixture)=fixture();success(&root);
    }
    #[test]fn source_changes_and_malformed_members_never_publish_zip(){
        let (root,_fixture)=fixture();let mut source=seed(&root);let cancel=AtomicBool::new(false);
        let original=source.rows[0].clone();
        let cases=[
            ("size",json!({"size":1})),
            ("digest",json!({"sourceHash":"0".repeat(64)})),
            ("time",json!({"modified":"2020-01-01T00:00:00Z"})),
            ("outside",json!({"path":root.join("outside.txt")})),
            ("excluded",json!({"coverage":"Excluded"})),
            ("link",json!({"linkedSource":{"fixture":true}}))
        ];
        for (name,changes) in cases{
            source.rows[0]=original.clone();
            for (key,value) in changes.as_object().unwrap(){source.rows[0][key]=value.clone();}
            let output=format!("{name}.zip");
            assert!(export(&root,&mut source,&output,Format::Zip,&cancel,|_,_|{}).is_err(),"{name}");
            assert!(!root.join("exports").join(output).exists());
        }
        source.rows[0]=original;
        source.rows[50]["archiveMember"]["uncompressedSize"]=json!(2);
        assert!(export(&root,&mut source,"bad-member.zip",Format::Zip,&cancel,|_,_|{}).is_err());
        source.rows[50]["archiveMember"]["uncompressedSize"]=json!(65537);
        source.fail=true;
        assert!(export(&root,&mut source,"bad-frame.zip",Format::Zip,&cancel,|_,_|{}).is_err());
        assert_eq!(fs::read_dir(root.join("exports")).unwrap().count(),0);
    }
    #[test]fn copy_cancel_and_conflict_keep_original_targets(){
        let (root,_fixture)=fixture();let mut source=seed(&root);let cancel=AtomicBool::new(false);
        assert!(export(&root,&mut source,"cancel.zip",Format::Zip,&cancel,|n,_|{if n==2{cancel.store(true,Ordering::Release);}}).is_err());
        assert!(!root.join("exports/cancel.zip").exists());
        assert_eq!(fs::read_dir(root.join("exports")).unwrap().count(),0);
        cancel.store(false,Ordering::Release);
        let target=root.join("exports/race");
        let err=export(&root,&mut source,"race",Format::Folder,&cancel,|n,total|{
            if n==total{fs::create_dir(&target).unwrap();fs::write(target.join("keep.txt"),b"keep").unwrap();}
        }).unwrap_err().to_string();
        assert!(err.contains("暂存保留"));
        assert_eq!(fs::read(target.join("keep.txt")).unwrap(),b"keep");
        let stages=fs::read_dir(root.join("exports")).unwrap().filter_map(|v|v.ok())
            .filter(|v|v.file_name().to_string_lossy().starts_with(".searchtool-copy-incomplete-")).collect::<Vec<_>>();
        assert_eq!(stages.len(),1);assert!(stages[0].path().join(MANIFEST).is_file());
    }
    #[test]fn independent_copy_fixture(){
        let Some(path)=std::env::var_os("SEARCHTOOL_COPY_EXPORT_FIXTURE")else{return;};
        let root=PathBuf::from(path);let base=PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").unwrap());
        assert_eq!(root.canonicalize().unwrap().parent(),Some(base.canonicalize().unwrap().as_path()));
        assert!(root.file_name().and_then(|s|s.to_str()).is_some_and(|s|s.strip_prefix("fs-copy-export-fixture-")
            .is_some_and(|n|n.len()==32&&n.bytes().all(|b|b.is_ascii_hexdigit()))));
        let marker:Value=serde_json::from_slice(&fs::read(root.join("fixture.json")).unwrap()).unwrap();
        assert_eq!(marker,json!({"kind":"SearchToolSyntheticCopyExport","path":root}));
        assert!(!root.join("exports").exists()&&!root.join("files").exists());
        let receipts=success(&root);
        let mut proof=OpenOptions::new().write(true).create_new(true).open(root.join("rust-receipts.json")).unwrap();
        proof.write_all(&serde_json::to_vec(&receipts).unwrap()).unwrap();proof.sync_all().unwrap();
        let layouts=layout_success(&root.join("layout-check"));
        let mut proof=OpenOptions::new().write(true).create_new(true).open(root.join("layout-receipts.json")).unwrap();
        proof.write_all(&serde_json::to_vec(&layouts).unwrap()).unwrap();proof.sync_all().unwrap();
    }
}
