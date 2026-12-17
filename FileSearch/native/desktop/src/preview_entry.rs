//! Ordinary-account preview, deliberately independent of the QA fixture.
//! The compiled runtime anchor authenticates the frozen runtime tree, not
//! the publisher. An authenticated outer executable is still required.
use super::{package_entry::{self,plain,sha256},profile_copy::DirectoryBinding,require,Result};
use serde_json::{json,Value};
use std::{ffi::c_void,fs::{self,File,OpenOptions},io::{self,Read,Write},os::windows::fs::{OpenOptionsExt,MetadataExt},path::{Path,PathBuf}};
include!(concat!(env!("OUT_DIR"),"/preview_runtime.rs"));

#[repr(C)]
struct Guid{a:u32,b:u16,c:u16,d:[u8;8]}
#[link(name="shell32")]
extern "system"{fn SHGetKnownFolderPath(id:*const Guid,flags:u32,token:*mut c_void,out:*mut *mut u16)->i32;}
#[link(name="ole32")]
extern "system"{fn CoTaskMemFree(p:*mut c_void);}
struct ShellPath(*mut u16);
impl Drop for ShellPath{fn drop(&mut self){unsafe{CoTaskMemFree(self.0.cast());}}}
fn local_app_data()->Result<PathBuf>{
    const ID:Guid=Guid{a:0xF1B32785,b:0x6FBA,c:0x4FCF,d:[0x9D,0x55,0x7B,0x8E,0x7F,0x15,0x70,0x91]};
    let mut ptr=std::ptr::null_mut();
    let hr=unsafe{SHGetKnownFolderPath(&ID,0,std::ptr::null_mut(),&mut ptr)};
    let raw=ShellPath(ptr);
    require(hr>=0&&!raw.0.is_null(),"无法确认本机应用数据目录")?;
    let mut n=0;
    while n<32768&&unsafe{*raw.0.add(n)}!=0{n+=1;}
    require(n>0&&n<32768,"本机应用数据目录无效")?;
    let path=PathBuf::from(String::from_utf16(unsafe{std::slice::from_raw_parts(raw.0,n)})?);
    Ok(DirectoryBinding::open(&path)?.path)
}
struct Anchor{key:String,layout:String,marker:Value}
impl Anchor{
    fn parse(value:&str)->Result<Self>{
        let parts=value.split(':').collect::<Vec<_>>();
        require(parts.len()==4&&parts[0]=="v1"&&parts[1..].iter().all(|s|package_entry::hex(s)&&!s.bytes().any(|b|b.is_ascii_lowercase())),"预览运行时绑定无效")?;
        Ok(Self{key:sha256(value.as_bytes(),value.len() as u64)?,layout:parts[1].into(),
            marker:json!({"kind":"SearchToolBoundRuntimeV1","layout":parts[1],"image":parts[2],"decoder":parts[3]})})
    }
}
pub(super) fn enabled()->bool{PREVIEW_RUNTIME.is_some()}
pub(super) fn production()->bool{PRODUCTION_DATA}
fn read_marker(path:&Path)->Result<Value>{
    let m=plain(path)?;require(m.is_file()&&m.len()<=4096,"预览数据归属记录无效")?;
    let f=OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(path)?;
    let opened=f.metadata()?;
    require(opened.is_file()&&opened.file_attributes()&(0x400|0x1000|0x00400000)==0&&opened.len()==m.len(),"预览归属记录已变化")?;
    let mut bytes=Vec::new();f.take(4097).read_to_end(&mut bytes)?;
    require(bytes.len() as u64==m.len(),"预览归属记录读取不完整")?;
    Ok(serde_json::from_slice(&bytes)?)
}
fn verified_runtime(local:&Path,entry:&Path,anchor:&Anchor)->Result<(PathBuf,PathBuf)>{
    let cache=local.join("SearchToolNative-r1");
    let version=cache.join(&anchor.key[..24]);
    let _cache=DirectoryBinding::open(&version)?;
    require(read_marker(&version.join("release-cache.json"))?==anchor.marker,"预览运行树身份不一致")?;
    let entry_dir=entry.parent().ok_or("预览入口位置无效")?;
    let _entry_dir=DirectoryBinding::open(entry_dir)?;
    require(entry_dir.parent()==Some(version.as_path())&&entry.file_name().and_then(|s|s.to_str())==Some("SearchTool.exe"),"预览程序不在绑定的短入口目录")?;
    let m=plain(entry)?;require(m.is_file()&&m.len()<=64*1024*1024,"预览程序文件无效")?;
    let f=OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(entry)?;
    let opened=f.metadata()?;
    require(opened.is_file()&&opened.file_attributes()&(0x400|0x1000|0x00400000)==0&&opened.len()==m.len(),"预览入口身份已变化")?;
    let digest=sha256(f,m.len())?;
    require(entry_dir.file_name().and_then(|s|s.to_str())==Some(format!("preview-{}",&digest[..24]).as_str()),"预览入口摘要不一致")?;
    let package=version.join("headless");
    let _package=DirectoryBinding::open(&package)?;
    let runtime=package_entry::verify_tree(&package,&anchor.layout,false)?;
    Ok((package,runtime))
}
fn open_data(local:&Path,runtime_key:&str)->Result<PathBuf>{
    let root=local.join("SearchToolNative-preview-v1");
    let fresh=match fs::create_dir(&root){
        Ok(())=>true,
        Err(e) if e.kind()==io::ErrorKind::AlreadyExists=>false,
        Err(e)=>return Err(e.into()),
    };
    let binding=DirectoryBinding::open(&root)?;
    let marker=root.join("preview-owner.json");
    if fresh{
        // Do not adopt any pre-existing business database. Only a newly
        // created work root may create its initial data directory.
        fs::create_dir(root.join("data"))?;
    }
    let data=DirectoryBinding::open(&root.join("data"))?;
    let expected=json!({"version":1,"kind":"SearchToolOrdinaryPreview","root":binding.identity(),"data":data.identity(),"runtimeFamily":runtime_key});
    if fresh{
        let mut f=OpenOptions::new().write(true).create_new(true).share_mode(0).open(&marker)?;
        f.write_all(&serde_json::to_vec(&expected)?)?;f.sync_all()?;
    }
    require(read_marker(&marker)?==expected,"已有预览数据目录归属不明，不会采用")?;
    Ok(root)
}
fn production_owner(root:&Path)->Result<Value>{
    fn id(binding:DirectoryBinding)->Value{
        json!({"volume":format!("{:08X}",binding.volume),"fileId":format!("{:016X}",binding.file_id)})
    }
    Ok(json!({"version":1,"kind":"SearchToolNativeData",
        "root":id(DirectoryBinding::open(root)?),"data":id(DirectoryBinding::open(&root.join("data"))?)}))
}
fn open_production_data(local:&Path)->Result<PathBuf>{
    let root=local.join("SearchToolNative-v1");
    let name="native-production-owner.json";
    match fs::symlink_metadata(&root){
        Ok(_)=>{},
        Err(e) if e.kind()==io::ErrorKind::NotFound=>{
            let _parent=DirectoryBinding::open(local)?;
            let stamp=std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)?.as_nanos();
            let stage=local.join(format!(".searchtool-native-init-{}-{stamp}",std::process::id()));
            fs::create_dir(&stage)?;
            fs::create_dir(stage.join("data"))?;
            let mut file=OpenOptions::new().write(true).create_new(true).share_mode(0).open(stage.join(name))?;
            file.write_all(&serde_json::to_vec(&production_owner(&stage)?)?)?;
            file.sync_all()?;
            drop(file);
            if let Err(error)=super::profile_copy::publish_move(&stage,&root,false){
                // A concurrent initializer may have published its own complete root.
                if fs::symlink_metadata(&root).is_err(){return Err(error);}
            }
        },
        Err(e)=>return Err(e.into()),
    }
    let _binding=DirectoryBinding::open(&root)?;
    require(read_marker(&root.join(name))?==production_owner(&root)?,"已有正式数据目录归属不明，已保留原目录")?;
    Ok(root)
}
pub(super) struct Entry{
    pub root:PathBuf,pub package:PathBuf,pub runtime:PathBuf,pub protected:Vec<PathBuf>,
    pub picker_start:PathBuf,
    pub _lease:File,
    pub _data_binding:DirectoryBinding,
    pub _package_binding:DirectoryBinding,
}
pub(super) fn open()->Result<Entry>{
    open_or_forward(None)?.ok_or_else(||"需要独占桌面会话。".into())
}
pub(super) fn open_or_forward(request: Option<&super::launch_request::Request>)->Result<Option<Entry>>{
    let anchor=Anchor::parse(PREVIEW_RUNTIME.ok_or("此程序没有普通账户预览绑定")?)?;
    let local=local_app_data()?;
    let entry=std::env::current_exe()?;
    let spelling=entry.to_str().ok_or("预览入口路径无效")?;
    let entry=PathBuf::from(spelling.strip_prefix(r"\\?\").unwrap_or(spelling));
    let (package,runtime)=verified_runtime(&local,&entry,&anchor)?;
    let root=if production(){open_production_data(&local)?}else{open_data(&local,&anchor.key)?};
    let lease=match super::data_location::session_lease(&root) {
        Ok(file)=>file,
        Err(error)=>{
            if let Some(request)=request.filter(|_| production() && error.downcast_ref::<io::Error>()
                .is_some_and(|e| e.raw_os_error()==Some(32))) {
                super::window_launch::forward(&root,request)?;
                return Ok(None);
            }
            return Err(error);
        }
    };
    let data_binding=DirectoryBinding::open(&root.join("data"))?;
    let package_binding=DirectoryBinding::open(&package)?;
    if !production(){
        let endpoint=package_entry::endpoint(&data_binding.path)?;
        let _writer=super::profile_copy::reserve_writer(&data_binding.path)?;
        require(super::owned_client::endpoint_absent(&format!(r"\\.\pipe\{endpoint}")),"原预览后台仍在运行")?;
    }
    Ok(Some(Entry{protected:vec![root.clone(),local.join("SearchToolNative-r1")],picker_start:local,
        root,package,runtime,_lease:lease,_data_binding:data_binding,_package_binding:package_binding}))
}

#[cfg(test)]mod tests{
    use super::*;
    struct Fixture(PathBuf);
    impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
    #[test]fn preview_work_root_is_not_an_existing_data_adoption(){
        let base=PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").expect("isolated target"));
        let root=base.join(format!("fs-preview-root-{}-{}",std::process::id(),
            std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos()));
        fs::create_dir(&root).unwrap();let _fixture=Fixture(root.clone());
        let unknown=root.join("SearchToolNative-preview-v1");fs::create_dir(&unknown).unwrap();
        fs::write(unknown.join("keep"),b"keep").unwrap();
        assert!(open_data(&root,&"A".repeat(64)).is_err());assert_eq!(fs::read(unknown.join("keep")).unwrap(),b"keep");
        fs::rename(&unknown,root.join("retained")).unwrap();
        let key="A".repeat(64);
        let data=open_data(&root,&key).unwrap();
        assert_eq!(open_data(&root,&key).unwrap(),data);
        fs::write(data.join("data/results.sqlite"),b"isolated").unwrap();
        assert_eq!(fs::read(open_data(&root,&key).unwrap().join("data/results.sqlite")).unwrap(),b"isolated");
        assert!(open_data(&root,&"B".repeat(64)).is_err());
        fs::rename(data.join("data"),data.join("retained-data")).unwrap();
        assert!(open_data(&root,&key).is_err());assert!(!data.join("data").exists());
    }
    #[test]fn preview_anchor_is_explicit_and_strict(){
        let value=format!("v1:{}:{}:{}","A".repeat(64),"B".repeat(64),"C".repeat(64));
        let anchor=Anchor::parse(&value).unwrap();
        assert_eq!(anchor.layout,"A".repeat(64));
        assert!(Anchor::parse(&value.to_ascii_lowercase()).is_err());
        assert!(Anchor::parse("v1").is_err());
    }
}
