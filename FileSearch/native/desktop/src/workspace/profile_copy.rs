//! Offline, copy-only preparation of a new QA data space. No database
//! connection, no destructive cleanup and no replacement of existing trees.
//! The caller owns the desktop session lease and has confirmed Host exit.
use super::{package_entry::{plain,safe_relative,Digest,sha256},require,Result};
use serde_json::{json,Value};
use std::{collections::{BTreeMap,BTreeSet},ffi::c_void,fs::{self,File,OpenOptions},io::{self,Read,Write},
    os::windows::{ffi::OsStrExt,fs::{MetadataExt,OpenOptionsExt},io::AsRawHandle},path::{Component,Path,PathBuf,Prefix},
    time::{SystemTime,UNIX_EPOCH}};

const MAX_ENTRIES:usize=65_536;
const MAX_BYTES:u64=64*1024*1024*1024;
const MAX_DEPTH:usize=64;
const OPEN_REPARSE:u32=0x00200000;
const BACKUP_SEMANTICS:u32=0x02000000;
const UNSUPPORTED_ATTRS:u32=0x400|0x1000|0x4000|0x40000|0x00400000; // link, offline, EFS, recall
const WORKSPACES:[&str;6]=["reader-workspace","reader-workspace-2","reader-workspace-recovery","rdr","rdr-2","rdr-recovery"];
const DB_SIDECARS:[&str;3]=["results.sqlite-wal","results.sqlite-shm","results.sqlite-journal"];
const OWNER:&str="native-profile-owner.json";

#[repr(C)]
struct StreamData{size:i64,name:[u16;296]}
#[link(name="kernel32")]
extern "system"{
    fn FindFirstStreamW(path:*const u16,level:u32,data:*mut StreamData,flags:u32)->*mut c_void;
    fn FindNextStreamW(handle:*mut c_void,data:*mut StreamData)->i32;
    fn FindClose(handle:*mut c_void)->i32;
    fn MoveFileExW(source:*const u16,target:*const u16,flags:u32)->i32;
    fn GetDriveTypeW(root:*const u16)->u32;
    fn GetFileInformationByHandle(handle:*mut c_void,info:*mut u32)->i32;
    fn GetFinalPathNameByHandleW(handle:*mut c_void,path:*mut u16,size:u32,flags:u32)->u32;
    fn QueryDosDeviceW(device:*const u16,target:*mut u16,size:u32)->u32;
}
fn wide(path:&Path)->Vec<u16>{
    // All admitted paths are local absolute drive paths. The explicit
    // extended spelling keeps the raw Win32 calls independent of MAX_PATH.
    let mut units=Vec::new();
    if matches!(path.components().next(),Some(Component::Prefix(p)) if matches!(p.kind(),std::path::Prefix::Disk(_))){
        units.extend([92,92,63,92]);
    }
    units.extend(path.as_os_str().encode_wide().map(|c|if c==47{92}else{c}));
    units.push(0);units
}
struct Streams(*mut c_void);
impl Drop for Streams{fn drop(&mut self){unsafe{FindClose(self.0);}}}
fn ordinary(meta:&fs::Metadata,directory:bool)->bool{
    meta.file_attributes()&UNSUPPORTED_ATTRS==0&&if directory{meta.is_dir()}else{meta.is_file()}
}
fn no_named_streams(path:&Path,directory:bool)->Result<()>{
    let path=wide(path);
    let mut data=StreamData{size:0,name:[0;296]};
    let h=unsafe{FindFirstStreamW(path.as_ptr(),0,&mut data,0)};
    if h as isize == -1{
        // A directory can legitimately have no data stream. An unsupported
        // filesystem or another error is not evidence of absence.
        let e=io::Error::last_os_error();
        if directory&&e.raw_os_error()==Some(38){return Ok(());}
        return Err(e.into());
    }
    let guard=Streams(h);
    let mut seen=false;
    loop{
        let n=data.name.iter().position(|&c|c==0).ok_or("数据流名称无效")?;
        let name=String::from_utf16(&data.name[..n])?;
        require(name=="::$DATA"&&!seen,"数据含附加数据流，不能无损复制")?;
        seen=true;
        if unsafe{FindNextStreamW(guard.0,&mut data)}==0{
            require(io::Error::last_os_error().raw_os_error()==Some(38),"无法完整确认数据流")?;
            return Ok(());
        }
    }
}
fn pin_dir(path:&Path)->Result<File>{
    require(ordinary(&plain(path)?,true),"数据目录不是普通本机目录")?;
    let file=OpenOptions::new().access_mode(0x80).share_mode(3)
        .custom_flags(OPEN_REPARSE|BACKUP_SEMANTICS).open(path)?;
    require(ordinary(&file.metadata()?,true),"数据目录身份变化")?;
    Ok(file)
}
fn pin_chain(path:&Path, scan:bool)->Result<Vec<File>>{
    let drive=match path.components().next(){
        Some(Component::Prefix(p))=>match p.kind(){Prefix::Disk(d)|Prefix::VerbatimDisk(d)=>d,_=>return Err("数据位置必须是本机固定磁盘".into())},
        _=>return Err("数据位置必须是本机完整目录".into())
    };
    let disk=[drive as u16,58,92,0];
    let drive_type=unsafe{GetDriveTypeW(disk.as_ptr())};
    if scan {
        require(path.is_absolute()&&matches!(drive_type,2|3|5|6),"请选择可用的本机磁盘位置")?;
    } else {
        require(path.is_absolute()&&drive_type==3,"数据位置必须是本机固定磁盘")?;
    }
    let mut path_so_far=PathBuf::new();let mut pins=Vec::new();
    for part in path.components(){
        path_so_far.push(part.as_os_str());
        match part{
            Component::Prefix(_)=>{},
            Component::RootDir=>pins.push(pin_dir(&path_so_far)?),
            Component::Normal(n)=>{
                require(n.to_str().is_some_and(safe_relative),"数据目录名称无效")?;
                pins.push(pin_dir(&path_so_far)?);
            },
            _=>return Err("数据目录路径无效".into())
        }
    }
    Ok(pins)
}

fn matches_pinned_directory_case(requested: &Path, canonical: &Path, pins: &[File]) -> bool {
    use windows::Win32::{Foundation::HANDLE, Globalization::{CSTR_EQUAL, CompareStringOrdinal},
        Storage::FileSystem::{FILE_CASE_SENSITIVE_INFO, FileCaseSensitiveInfo, GetFileInformationByHandleEx}};

    let mut requested = requested.components();
    let mut canonical = canonical.components();
    if requested.clone().count() != canonical.clone().count() { return false; }
    let (Some(Component::Prefix(a)), Some(Component::Prefix(b))) = (requested.next(), canonical.next()) else { return false; };
    let (Prefix::Disk(a), Prefix::Disk(b)) = (a.kind(), b.kind()) else { return false; };
    if !a.eq_ignore_ascii_case(&b) || requested.next() != Some(Component::RootDir)
        || canonical.next() != Some(Component::RootDir) { return false; }

    requested.zip(canonical).zip(pins).all(|((a, b), parent)| {
        if a == b { return true; }
        let a = a.as_os_str().encode_wide().collect::<Vec<_>>();
        let b = b.as_os_str().encode_wide().collect::<Vec<_>>();
        if unsafe { CompareStringOrdinal(&a, &b, true) } != CSTR_EQUAL { return false; }
        let mut info = FILE_CASE_SENSITIVE_INFO::default();
        unsafe { GetFileInformationByHandleEx(HANDLE(parent.as_raw_handle()), FileCaseSensitiveInfo,
            (&mut info as *mut FILE_CASE_SENSITIVE_INFO).cast(), std::mem::size_of::<FILE_CASE_SENSITIVE_INFO>() as u32) }
            .is_ok() && info.Flags == 0
    })
}

fn bound_directory(path:&Path, scan:bool, allow_case_difference:bool)->Result<(PathBuf,Vec<File>)>{
    let pins=pin_chain(path,scan)?;
    let canonical=path.canonicalize()?;
    let raw=canonical.to_str().ok_or("目录位置编码无效")?;
    let normal=PathBuf::from(raw.strip_prefix(r"\\?\").ok_or("无法确认本机规范位置")?);
    require(path == normal || allow_case_difference && matches_pinned_directory_case(path, &normal, &pins),
        "请使用规范本机目录，不使用映射盘或路径别名")?;
    let drive=match normal.components().next(){
        Some(Component::Prefix(p))=>match p.kind(){Prefix::Disk(d)=>d,_=>return Err("无效磁盘位置".into())},
        _=>return Err("无效磁盘位置".into()),
    };
    let mut mapping=vec![0u16;32768];
    let count=unsafe{QueryDosDeviceW([drive as u16,58,0].as_ptr(),mapping.as_mut_ptr(),mapping.len() as u32)};
    require(count>0&&(count as usize)<=mapping.len(),"无法确认磁盘映射")?;
    let end=mapping[..count as usize].iter().position(|&v|v==0).ok_or("磁盘映射无效")?;
    let device=String::from_utf16(&mapping[..end])?.to_ascii_lowercase();
    let fixed=device.starts_with(r"\device\harddisk");
    if scan {
        let direct= [r"\device\cdrom",r"\device\ramdisk",r"\device\floppy"].iter().any(|prefix| device.starts_with(prefix));
        require(fixed||direct,"请选择实际本机磁盘，不使用映射盘或路径别名")?;
    } else {
        require(fixed,"外部位置必须位于真实本机固定磁盘")?;
    }
    Ok((normal,pins))
}

pub(super) fn result_folder_spelling(path:&Path)->Option<String>{
    let (resolved,_pins)=bound_directory(path,true,true).ok()?;
    resolved.to_str().map(str::to_owned)
}

pub(super) fn checked_scan_directory(path:&Path)->Result<PathBuf>{
    let (normal,_pins)=bound_directory(path,true,false)?;
    Ok(normal)
}

pub(super) fn with_scan_directory<T>(path: &Path, use_dir: impl FnOnce(&Path) -> T) -> Result<T> {
    let (normal, _pins) = bound_directory(path, true, true)?;
    Ok(use_dir(&normal))
}

// Retain the ordinary ancestry and bind the exact directory object, not
// only a drive letter or a string that could be remapped later.
pub(super) struct DirectoryBinding{
    pub path:PathBuf,
    pub volume:u32,
    pub file_id:u64,
    physical_path:String,
    _pins:Vec<File>,
}
impl DirectoryBinding{
    pub(super) fn open(path:&Path)->Result<Self>{
        Self::bind(path,false)
    }
    pub(super) fn open_scan(path:&Path)->Result<Self>{
        Self::bind(path,true)
    }
    fn bind(path:&Path,scan:bool)->Result<Self>{
        let (normal,pins)=bound_directory(path,scan,false)?;
        let mut info=[0u32;13];
        let handle=pins.last().ok_or("目录句柄缺失")?;
        require(unsafe{GetFileInformationByHandle(handle.as_raw_handle(),info.as_mut_ptr())}!=0,"无法确认目录文件身份")?;
        let file_id=((info[11] as u64)<<32)|info[12] as u64;
        require(info[7]!=0&&file_id!=0,"无法确认数据目录卷与文件身份")?;
        let mut physical=vec![0u16;32768];
        let size=unsafe{GetFinalPathNameByHandleW(handle.as_raw_handle(),physical.as_mut_ptr(),physical.len() as u32,1)};
        require(size>0&&(size as usize)<physical.len(),"无法确认物理卷路径")?;
        let physical_path=String::from_utf16(&physical[..size as usize])?;
        require(physical_path.starts_with(r"\\?\Volume{"),"物理卷路径无效")?;
        Ok(Self{path:normal,volume:info[7],file_id,physical_path,_pins:pins})
    }
    pub(super) fn physical_path(&self)->&Path{ Path::new(&self.physical_path) }
    pub(super) fn identity(&self)->Value{
        json!({"volume":format!("{:08X}",self.volume),"fileId":format!("{:016X}",self.file_id),"physicalPath":self.physical_path})
    }
}
pub(super) struct OfflineSource{
    pub path:PathBuf,
    _directories:Vec<File>,
    _writer:File,
}
impl OfflineSource{
    pub(super) fn open(path:&Path)->Result<Self>{
        let directories=pin_chain(path,false)?;
        let lock=path.join("writer.lock");
        require(ordinary(&plain(&lock)?,false),"源数据写锁不存在或无效")?;
        let writer=OpenOptions::new().read(true).write(true).share_mode(0).custom_flags(OPEN_REPARSE).open(&lock)?;
        require(ordinary(&writer.metadata()?,false),"源数据写锁身份变化")?;
        Ok(Self{path:path.to_owned(),_directories:directories,_writer:writer})
    }
    pub(super) fn pin_search_database(&self)->Result<(File,u32)>{
        let (mut file,_)=read_file(&self.path.join("results.sqlite"))?;
        let mut header=[0;100];
        file.read_exact(&mut header)?;
        let schema=u32::from_be_bytes(header[60..64].try_into()?);
        let app_id=u32::from_be_bytes(header[68..72].try_into()?);
        // Match SqliteResultStore.ApplicationId. The owned Host validates
        // the complete schema on the copy before it can become active.
        require(&header[..16]==b"SQLite format 3\0"&&app_id==1179861832&&schema>0,"旧位置缺少可识别的 SearchTool 结果库")?;
        Ok((file,schema))
    }
}
#[derive(Clone,Debug,PartialEq,Eq)]
struct Member{bytes:u64,sha:String}
#[derive(Default,Debug,PartialEq,Eq)]
struct Tree{
    dirs:BTreeSet<PathBuf>,
    files:BTreeMap<PathBuf,Member>,
    names:BTreeSet<String>,
    excluded:BTreeSet<String>,
    bytes:u64,
}
impl Tree{
    fn admit(&mut self,path:&Path)->Result<()>{
        let text=path.to_str().ok_or("数据文件名称编码无效")?;
        require(text.encode_utf16().count()<=32760&&self.names.len()<MAX_ENTRIES&&
            self.names.insert(text.to_lowercase()),"数据目录数量、路径或名称冲突")?;
        Ok(())
    }
    fn member(&mut self,path:&Path,member:Member)->Result<()>{
        self.bytes=self.bytes.checked_add(member.bytes).ok_or("数据容量溢出")?;
        require(self.bytes<=MAX_BYTES,"数据超过本次开发版复制预算")?;
        self.files.insert(path.to_owned(),member);Ok(())
    }
    fn content_eq(&self,other:&Self)->bool{
        self.dirs==other.dirs&&self.files==other.files&&self.bytes==other.bytes
    }
    fn receipt(&self,source:&Path,target:&Path)->Value{
        let database=&self.files[Path::new("results.sqlite")];
        json!({"source":source,"target":target,"files":self.files.len(),"directories":self.dirs.len(),
            "bytes":self.bytes,"retainedAtSource":self.excluded,"sourceRechecked":true,"targetRechecked":true,
            "databaseBytes":database.bytes,"databaseSha256":database.sha})
    }
}
fn read_file(path:&Path)->Result<(File,u64)>{
    let m=plain(path)?;
    require(ordinary(&m,false)&&m.len()<=MAX_BYTES,"数据文件无效或超限")?;
    let file=OpenOptions::new().read(true).share_mode(1).custom_flags(OPEN_REPARSE).open(path)?;
    let opened=file.metadata()?;
    require(ordinary(&opened,false)&&opened.len()==m.len(),"数据文件读取前发生变化")?;
    no_named_streams(path,false)?;
    Ok((file,opened.len()))
}
// A migration target must still contain the exact copied database before
// its first launch. Never let the Host silently create a new empty database
// in place of a missing copy. The caller holds the writer reservation.
pub(super) fn check_database(path:&Path,bytes:u64,digest:&str)->Result<()>{
    for name in DB_SIDECARS{require_absent(&path.join(name))?;}
    let (file,actual)=read_file(&path.join("results.sqlite"))?;
    require(actual==bytes&&sha256(file,actual)?==digest,"新数据空间的结果库已变化，不能按原副本重试")
}

// Reserve the conventional Host writer lock even for a never-started
// target. Only creates an empty lock in an independently verified space.
// No data files are created or repaired.
pub(super) fn reserve_writer(path:&Path)->Result<File>{
    let lock=path.join("writer.lock");
    let file=match fs::symlink_metadata(&lock){
        Ok(m)=>{
            require(ordinary(&m,false),"数据空间写锁无效")?;
            OpenOptions::new().read(true).write(true).share_mode(0).custom_flags(OPEN_REPARSE).open(&lock)?
        },
        Err(e) if e.kind()==io::ErrorKind::NotFound=>
            OpenOptions::new().read(true).write(true).create_new(true).share_mode(0).custom_flags(OPEN_REPARSE).open(&lock)?,
        Err(e)=>return Err(e.into())
    };
    require(ordinary(&file.metadata()?,false),"数据空间写锁身份变化")?;
    Ok(file)
}
pub(super) fn reserve_idle(path:&Path)->Result<File>{
    let writer=reserve_writer(path)?;
    let endpoint=super::package_entry::endpoint(path)?;
    require(super::owned_client::endpoint_absent(&format!(r"\\.\pipe\{endpoint}")),"无法确认数据空间后台已退出")?;
    Ok(writer)
}
fn new_file(path:&Path)->Result<File>{
    Ok(OpenOptions::new().write(true).create_new(true).share_mode(0).open(path)?)
}
fn transfer(mut input:File,output:Option<&Path>,size:u64,buffer:&mut[u8])->Result<Member>{
    let mut output=output.map(new_file).transpose()?;
    let mut hash=Digest::new()?;let mut remaining=size;
    while remaining!=0{
        let n=remaining.min(buffer.len() as u64) as usize;
        input.read_exact(&mut buffer[..n])?;
        hash.update(&buffer[..n])?;
        if let Some(file)=output.as_mut(){file.write_all(&buffer[..n])?;}
        remaining-=n as u64;
    }
    require(input.read(&mut buffer[..1])?==0,"数据文件长度发生变化")?;
    if let Some(file)=output.as_mut(){file.sync_all()?;}
    Ok(Member{bytes:size,sha:hash.finish()?})
}
#[derive(Clone,Copy,PartialEq,Eq)]
enum View{Source,Stage}
fn walk(base:&Path,relative:&Path,dest:Option<&Path>,view:View,depth:usize,tree:&mut Tree,buffer:&mut[u8],progress:&mut impl FnMut(usize,u64))->Result<()>{
    require(depth<=MAX_DEPTH,"数据目录层级超限")?;
    let here=base.join(relative);
    let _pin=pin_dir(&here)?;
    no_named_streams(&here,true)?;
    for entry in fs::read_dir(&here)?{
        let entry=entry?;
        let name=entry.file_name();
        let name=name.to_str().ok_or("数据文件名称编码无效")?;
        require(safe_relative(name)&&!name.contains('/'),"数据文件名称无效")?;
        let path=entry.path();let rel=relative.join(name);
        if depth==0{
            let key=name.to_ascii_lowercase();
            if view==View::Source&&key=="writer.lock"{
                require(name=="writer.lock","数据写锁名称冲突")?;
                tree.excluded.insert(name.into());continue;
            }
            if key==OWNER{
                require(name==OWNER&&ordinary(&plain(&path)?,false),"数据空间标记无效")?;
                if view==View::Source{tree.excluded.insert(name.into());}
                continue;
            }
            if view==View::Source&&WORKSPACES.contains(&key.as_str()){
                require(name==key&&ordinary(&plain(&path)?,true),"读取工作目录身份无效")?;
                tree.excluded.insert(name.into());continue;
            }
            require(!DB_SIDECARS.contains(&key.as_str()),"结果数据库仍有日志侧文件，请先完成后台恢复")?;
        }
        tree.admit(&rel)?;
        let m=plain(&path)?;
        if m.is_dir(){
            require(ordinary(&m,true),"数据目录不可复制")?;
            tree.dirs.insert(rel.clone());
            if let Some(dest)=dest{fs::create_dir(dest.join(&rel))?;}
            walk(base,&rel,dest,view,depth+1,tree,buffer,progress)?;
        }else{
            let (input,size)=read_file(&path)?;
            require(tree.bytes.checked_add(size).is_some_and(|n|n<=MAX_BYTES),"数据超过本次开发版复制预算")?;
            let destination=dest.map(|d|d.join(&rel));
            let member=transfer(input,destination.as_deref(),size,buffer)?;
            tree.member(&rel,member)?;
            progress(tree.files.len(),tree.bytes);
        }
    }
    Ok(())
}
fn snapshot(path:&Path,destination:Option<&Path>,view:View,buffer:&mut[u8],progress:&mut impl FnMut(usize,u64))->Result<Tree>{
    let mut tree=Tree::default();
    walk(path,Path::new(""),destination,view,0,&mut tree,buffer,progress)?;
    Ok(tree)
}
pub(super) fn require_absent(path:&Path)->Result<()>{
    match fs::symlink_metadata(path){
        Err(e) if e.kind()==io::ErrorKind::NotFound=>Ok(()),
        Err(e)=>Err(e.into()),
        Ok(_)=>Err("目标数据空间已存在，不会覆盖".into())
    }
}
pub(super) fn publish_move(source:&Path,target:&Path,replace:bool)->Result<()>{
    let flags=8|u32::from(replace); // write through, optionally replace
    if unsafe{MoveFileExW(wide(source).as_ptr(),wide(target).as_ptr(),flags)}==0 {
        return Err(io::Error::last_os_error().into());
    }
    Ok(())
}
// Keep the source lease in the caller through pointer publication. Both
// directories must be authorized by the outer profile plan before calling.
pub(super) fn copy(source:&OfflineSource,parent:&Path,target:&Path,owner:&[u8],mut progress:impl FnMut(usize,u64))->Result<Value>{
    let _parent=pin_chain(parent,false)?;
    require(target.parent()==Some(parent)&&!target.starts_with(&source.path),"目标数据位置无效")?;
    require_absent(target)?;
    let stamp=SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
    let stage=parent.join(format!(".native-copy-{}-{stamp}",std::process::id()));
    fs::create_dir(&stage)?;
    let mut buffer=vec![0u8;1024*1024];
    let first={
        let _stage=pin_dir(&stage)?;
        let first=snapshot(&source.path,Some(&stage),View::Source,&mut buffer,&mut progress)?;
        require(first.files.contains_key(Path::new("results.sqlite")),"源结果数据库缺失")?;
        let mut marker=new_file(&stage.join(OWNER))?;
        marker.write_all(owner)?;marker.sync_all()?;drop(marker);
        let second=snapshot(&source.path,None,View::Source,&mut buffer,&mut |_,_|{})?;
        require(first==second,"源数据在复制期间发生变化")?;
        let target_tree=snapshot(&stage,None,View::Stage,&mut buffer,&mut |_,_|{})?;
        require(first.content_eq(&target_tree),"目标数据完整性校验失败")?;
        let (marker,bytes)=read_file(&stage.join(OWNER))?;
        require(bytes==owner.len() as u64&&sha256(marker,bytes)?==sha256(owner,bytes)?,"目标数据空间标记校验失败")?;
        first
    };
    require_absent(target)?;
    // Move within the target volume, with write-through and no replacement.
    // Never remove the stage on failure: it may be valuable for diagnostics.
    publish_move(&stage,target,false).map_err(|e|format!("完整数据暂存未能发布，原数据保留：{e}"))?;
    Ok(first.receipt(&source.path,target))
}

#[cfg(test)]
mod tests{
    use super::*;
    struct Fixture(PathBuf);
    impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
    fn fixture()->(PathBuf,Fixture){
        let base=std::env::var_os("CARGO_TARGET_DIR").map(PathBuf::from).unwrap_or_else(std::env::temp_dir);
        let root=base.join(format!("fs-profile-copy-{}-{}",std::process::id(),SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()));
        fs::create_dir(&root).unwrap();(root.clone(),Fixture(root))
    }
    fn seed(root:&Path)->PathBuf{
        let source=root.join("source");fs::create_dir(&source).unwrap();
        fs::write(source.join("writer.lock"),b"").unwrap();
        fs::write(source.join("results.sqlite"),b"fixture-not-a-real-database").unwrap();
        fs::write(source.join(OWNER),b"old owner").unwrap();
        fs::create_dir_all(source.join("body-indexes/empty")).unwrap();
        fs::write(source.join("body-indexes/中文.bin"),vec![7u8;1024*1024+17]).unwrap();
        fs::create_dir(source.join("reader-workspace")).unwrap();
        fs::write(source.join("reader-workspace/identity"),b"old identity").unwrap();
        source
    }
    #[test]fn copy_preserves_source_and_publishes_only_verified_tree(){
        let (root,_fixture)=fixture();let source=seed(&root);
        let lease=OfflineSource::open(&source).unwrap();
        assert!(OfflineSource::open(&source).is_err());
        let target=root.join("new");
        let receipt=copy(&lease,&root,&target,b"new owner",|_,_|{}).unwrap();
        assert_eq!(receipt["files"],2);assert_eq!(receipt["directories"],2);
        assert_eq!(fs::read(target.join("results.sqlite")).unwrap(),fs::read(source.join("results.sqlite")).unwrap());
        assert_eq!(fs::read(target.join(OWNER)).unwrap(),b"new owner");
        assert!(target.join("body-indexes/empty").is_dir());
        assert!(!target.join("reader-workspace").exists());assert!(!target.join("writer.lock").exists());
        assert_eq!(fs::read(source.join("reader-workspace/identity")).unwrap(),b"old identity");
        assert!(copy(&lease,&root,&target,b"new owner",|_,_|{}).is_err());
        assert_eq!(fs::read(target.join(OWNER)).unwrap(),b"new owner");
        drop(lease);
        assert!(OfflineSource::open(&source).is_ok());
    }
    #[test]fn failed_copy_never_publishes_destination(){
        let (root,_fixture)=fixture();let source=seed(&root);
        let lease=OfflineSource::open(&source).unwrap();
        let target=root.join("new");
        fs::write(source.join("results.sqlite-wal"),b"pending").unwrap();
        assert!(copy(&lease,&root,&target,b"owner",|_,_|{}).is_err());assert!(!target.exists());
        fs::remove_file(source.join("results.sqlite-wal")).unwrap();
        // Enumeration order is unspecified. At the final progress event
        // every file has been copied and its read handle has been released.
        let r=copy(&lease,&root,&target,b"owner",|n,_|{
            if n==2{
                let path=source.join("results.sqlite");let mut bytes=fs::read(&path).unwrap();bytes[0]^=1;fs::write(path,bytes).unwrap();
            }
        });
        assert!(r.is_err());assert!(!target.exists());
    }
    #[test]fn named_streams_and_competing_target_are_not_lost(){
        let (root,_fixture)=fixture();let source=seed(&root);
        let lease=OfflineSource::open(&source).unwrap();
        let target=root.join("new");
        let stream=source.join("results.sqlite:extra");
        fs::write(&stream,b"synthetic alternate stream").unwrap();
        assert!(copy(&lease,&root,&target,b"owner",|_,_|{}).is_err());
        assert!(!target.exists());
        assert_eq!(fs::read(&stream).unwrap(),b"synthetic alternate stream");
        fs::remove_file(&stream).unwrap();
        let result=copy(&lease,&root,&target,b"owner",|n,_|{
            if n==2{
                fs::create_dir(&target).unwrap();
                fs::write(target.join("existing.txt"),b"keep").unwrap();
            }
        });
        assert!(result.is_err());
        assert_eq!(fs::read(target.join("existing.txt")).unwrap(),b"keep");
        assert!(!target.join("results.sqlite").exists());
    }
}
