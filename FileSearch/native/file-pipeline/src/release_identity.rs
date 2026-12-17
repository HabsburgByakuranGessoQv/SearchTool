//! Compile-time release identity. An authenticated outer executable is the
//! trust anchor; adjacent JSON, command arguments and runtime environment
//! variables are never accepted as replacement digests.
use super::{Result,require,field,hex,sha256,plain,pinned,manifest,lock,new_file,prepare,copy_verified};
use serde_json::{json,Value};
use std::{ffi::c_void,fs::{self,File,OpenOptions},io::{self,Read,Write,Seek},os::windows::{fs::{MetadataExt,OpenOptionsExt},io::AsRawHandle},
    path::{Component,Path,PathBuf,Prefix}};
include!(concat!(env!("OUT_DIR"),"/release_anchor.rs"));

#[derive(Clone,Debug,PartialEq,Eq)]
pub(super) struct Identity{
    pub layout:String,
    pub image:String,
    pub decoder:String,
}
impl Identity{
    fn parse(text:&str)->Result<Self>{
        let fields=text.split(':').collect::<Vec<_>>();
        require(fields.len()==4&&fields[0]=="v1"&&fields[1..].iter().all(|s|hex(s)&&!s.bytes().any(|b|b.is_ascii_lowercase())),
            "发行绑定无效")?;
        Ok(Self{layout:fields[1].into(),image:fields[2].into(),decoder:fields[3].into()})
    }
    pub(super) fn embedded()->Result<Option<Self>>{
        EMBEDDED_RELEASE_ANCHOR.map(Self::parse).transpose()
    }
    pub(super) fn from_qa(marker:&Value)->Result<Self>{
        let identity=Self{layout:field(marker,"packageManifestSha256")?.to_ascii_uppercase(),
            image:field(marker,"compactImageSha256")?.to_ascii_uppercase(),decoder:field(marker,"compactDecoderSha256")?.to_ascii_uppercase()};
        require([&identity.layout,&identity.image,&identity.decoder].iter().all(|s|hex(s)),"Invalid QA package digest")?;
        Ok(identity)
    }
    fn text(&self)->String{format!("v1:{}:{}:{}",self.layout,self.image,self.decoder)}
    fn key(&self)->Result<String>{
        let text=self.text();
        sha256(text.as_bytes(),text.len() as u64)
    }
    fn cache_marker(&self)->Value{
        json!({"kind":"SearchToolBoundRuntimeV1","layout":self.layout,"image":self.image,"decoder":self.decoder})
    }
}

// Reject network and nonordinary paths *before* walking descendants.
// Both normal and extended-length drive paths are supported.
#[link(name="kernel32")]
extern "system"{fn GetDriveTypeW(root:*const u16)->u32;}
#[repr(C)]
struct Guid{a:u32,b:u16,c:u16,d:[u8;8]}
#[link(name="shell32")]
extern "system"{fn SHGetKnownFolderPath(id:*const Guid,flags:u32,token:*mut c_void,out:*mut *mut u16)->i32;}
#[link(name="ole32")]
extern "system"{fn CoTaskMemFree(p:*mut c_void);}
struct KnownPath(*mut u16);
impl Drop for KnownPath{fn drop(&mut self){unsafe{CoTaskMemFree(self.0.cast());}}}
fn drive_letter(p:&Path)->Result<u8>{
    let drive=match p.components().next(){
        Some(Component::Prefix(prefix))=>match prefix.kind(){Prefix::Disk(d)|Prefix::VerbatimDisk(d)=>d,_=>return Err("必须选择本机磁盘目录".into())},
        _=>return Err("必须选择完整本机目录".into())
    };
    require(p.is_absolute()&&!p.components().any(|c|matches!(c,Component::ParentDir|Component::CurDir)),"目录路径无效")?;
    Ok(drive)
}
fn local_drive(p:&Path,fixed_only:bool)->Result<()>{
    let drive=drive_letter(p)?;
    let root=[drive as u16,b':' as u16,b'\\' as u16,0];
    let kind=unsafe{GetDriveTypeW(root.as_ptr())};
    require(if fixed_only{kind==3}else{matches!(kind,2|3|5|6)},"不支持网络或未知磁盘位置")
}
fn ordinary_dir(p:&Path)->Result<()>{
    let m=plain(p)?;
    require(m.is_dir()&&m.file_attributes()&(0x1000|0x00400000)==0,"位置不是本机普通目录")
}
fn checked_dir(path:&Path,fixed_only:bool)->Result<PathBuf>{
    local_drive(path,fixed_only)?;
    // Walk root to leaf before opening any untrusted descendant.
    let mut cursor=PathBuf::new();
    for c in path.components(){
        cursor.push(c.as_os_str());
        match c{
            Component::Prefix(_)=>{},
            Component::RootDir=>ordinary_dir(&cursor)?,
            Component::Normal(name)=>{
                require(name.to_str().is_some_and(|s|super::safe_relative(s)&&!s.contains('/')),"目录名称无效")?;
                ordinary_dir(&cursor)?;
            },
            _=>return Err("目录路径无效".into())
        }
    }
    let canonical=path.canonicalize()?;
    local_drive(&canonical,fixed_only)?;
    // A mapped path may have a different final spelling. Check that spelling
    // too, so a locally mounted alias cannot bypass the ordinary-path rule.
    let mut cursor=PathBuf::new();
    for c in canonical.components(){
        cursor.push(c.as_os_str());
        if !matches!(c,Component::Prefix(_)){ordinary_dir(&cursor)?;}
    }
    Ok(canonical)
}
fn local_app_data()->Result<PathBuf>{
    // FOLDERID_LocalAppData; resolve the current account via the OS,
    // not the potentially overridden LOCALAPPDATA environment variable.
    const ID:Guid=Guid{a:0xF1B32785,b:0x6FBA,c:0x4FCF,d:[0x9D,0x55,0x7B,0x8E,0x7F,0x15,0x70,0x91]};
    let mut ptr=std::ptr::null_mut();
    let hr=unsafe{SHGetKnownFolderPath(&ID,0,std::ptr::null_mut(),&mut ptr)};
    let raw=KnownPath(ptr);
    require(hr>=0&&!raw.0.is_null(),"无法确认当前账户的本地应用目录")?;
    let mut n=0usize;
    // Shell returns a NUL-terminated CoTaskMemAlloc string.
    while n<32768&&unsafe{*raw.0.add(n)}!=0{n+=1;}
    require(n>0&&n<32768,"本地应用目录无效")?;
    let value=String::from_utf16(unsafe{std::slice::from_raw_parts(raw.0,n)})?;
    checked_dir(Path::new(&value),true)
}
fn create_child(parent:&Path,name:&str)->Result<PathBuf>{
    require(super::safe_relative(name)&&!name.contains('/'),"Invalid cache name")?;
    let path=parent.join(name);
    match fs::create_dir(&path){
        Ok(())=>{},
        Err(e) if e.kind()==io::ErrorKind::AlreadyExists=>{},
        Err(e)=>return Err(e.into())
    }
    ordinary_dir(&path)?;
    require(path.canonicalize()?.parent()==Some(parent.canonicalize()?.as_path()),"运行缓存目录归属不一致")?;
    Ok(path)
}
fn read_marker(path:&Path)->Result<Value>{
    let m=plain(path)?;
    require(m.is_file()&&m.len()<=4096,"运行缓存归属标记无效")?;
    use std::os::windows::fs::OpenOptionsExt;
    let f=fs::OpenOptions::new().read(true).share_mode(1).open(path)?;
    let mut bytes=Vec::new();f.take(4097).read_to_end(&mut bytes)?;
    require(bytes.len() as u64==m.len(),"运行缓存归属标记变化")?;
    Ok(serde_json::from_slice(&bytes)?)
}
fn cache_root(local:&Path,identity:&Identity)->Result<PathBuf>{
    let parent=create_child(local,"SearchToolNative-r1")?;
    let _lease=lock(&parent)?;
    // Short name keeps the legacy decoder and downstream runtime paths
    // short; the complete identity is still verified in the marker.
    let key=identity.key()?;
    let path=parent.join(&key[..24]);
    // Publish the marker only into a newly created version directory.
    // An existing unmarked or differently marked tree is never adopted.
    let fresh=match fs::create_dir(&path){
        Ok(())=>true,
        Err(e) if e.kind()==io::ErrorKind::AlreadyExists=>false,
        Err(e)=>return Err(e.into())
    };
    ordinary_dir(&path)?;
    require(path.canonicalize()?.parent()==Some(parent.canonicalize()?.as_path()),"运行缓存目录归属不一致")?;
    let marker=path.join("release-cache.json");
    if fresh{
        let mut f=new_file(&marker)?;
        f.write_all(&serde_json::to_vec(&identity.cache_marker())?)?;f.sync_all()?;
    }
    require(read_marker(&marker)?==identity.cache_marker(),"已有运行缓存归属不一致，保留原文件")?;
    Ok(path)
}
pub(super) struct Source{
    pub package:PathBuf,
    pub directory:PathBuf,
    pub layout:Vec<u8>,
    pub archive:File,
    pub decoder:File,
}
pub(super) fn verify_assets(package:&Path,identity:&Identity)->Result<Source>{
    verify_layout(package,identity,EMBEDDED_DESKTOP_XZ.is_some())
}
fn verify_layout(package:&Path,identity:&Identity,compact_desktop:bool)->Result<Source>{
    let package=checked_dir(package,false)?;
    let directory=if compact_desktop{
        for item in ["preview.exe","layout.json","program.tar.xz","bootstrap","desktop.xz","file-manifest.json"]{
            require(matches!(fs::symlink_metadata(package.join(item)),Err(e) if e.kind()==io::ErrorKind::NotFound),
                "发行包混有旧文件，请完整解压至空目录")?;
        }
        let resources=package.join("Resources");
        ordinary_dir(&resources)?;
        require(matches!(fs::symlink_metadata(resources.join("preview.exe")),Err(e) if e.kind()==io::ErrorKind::NotFound),
            "发行包中有重复的桌面程序")?;
        resources
    }else{
        require(matches!(fs::symlink_metadata(package.join("Resources")),Err(e) if e.kind()==io::ErrorKind::NotFound),
            "发行包混有新版资源目录，请完整解压至空目录")?;
        package.clone()
    };
    ordinary_dir(&directory.join("bootstrap"))?;
    require(fs::read_dir(directory.join("bootstrap"))?.take(2).count()==1,"Unexpected decoder directory")?;
    let mut layout_pin=pinned(&directory.join("layout.json"),&identity.layout,1024*1024)?;
    let mut layout=Vec::new();layout_pin.read_to_end(&mut layout)?;
    let _=manifest(&layout)?;
    let archive=pinned(&directory.join("program.tar.xz"),&identity.image,super::MAX_BYTES)?;
    let decoder=pinned(&directory.join("bootstrap/xzdec.exe"),&identity.decoder,4*1024*1024)?;
    Ok(Source{package,directory,layout,archive,decoder})
}
const DESKTOP_LIMIT:u64=64*1024*1024;
struct PreviewInput{
    file:File,
    bytes:u64,
    decoder:Option<File>,
}
fn preview_input(source:&Source,expected:&str,xz:Option<(&str,u64,u64)>)->Result<PreviewInput>{
    if let Some((digest,compressed,bytes))=xz{
        require((1..=DESKTOP_LIMIT).contains(&compressed)&&(1..=DESKTOP_LIMIT).contains(&bytes),"桌面资源长度无效")?;
        let file=pinned(&source.directory.join("desktop.xz"),digest,compressed)?;
        require(file.metadata()?.len()==compressed,"桌面资源长度不一致")?;
        // Keep the verified decoder available even if prepare() returns warm.
        Ok(PreviewInput{file,bytes,decoder:Some(source.decoder.try_clone()?)})
    }else{
        let file=pinned(&source.directory.join("preview.exe"),expected,DESKTOP_LIMIT)?;
        Ok(PreviewInput{bytes:file.metadata()?.len(),file,decoder:None})
    }
}
fn write_preview(mut input:impl Read,output:&mut impl Write,bytes:u64,expected:&str)->Result<()>{
    require((1..=DESKTOP_LIMIT).contains(&bytes),"桌面程序长度无效")?;
    copy_verified(&mut input,output,bytes,expected,&mut vec![0u8;65536])?;
    require(input.read(&mut [0u8;1])?==0,"桌面程序长度超过预期")
}
// Mark only the still-open object created by this attempt. A failed cleanup
// must never fall back to removing an unverified path or a directory tree.
fn discard_stage(handle:&File)->io::Result<()>{
    use windows_sys::Win32::Storage::FileSystem::{SetFileInformationByHandle,FileDispositionInfo,FILE_DISPOSITION_INFO};
    let info=FILE_DISPOSITION_INFO{DeleteFile:true};
    let ok=unsafe{SetFileInformationByHandle(handle.as_raw_handle(),FileDispositionInfo,
        (&info as *const FILE_DISPOSITION_INFO).cast(),std::mem::size_of_val(&info) as u32)};
    if ok==0{return Err(io::Error::last_os_error());}
    Ok(())
}
fn create_preview(stage:&Path,expected:&str,bytes:u64,write:impl FnOnce(&mut File)->Result<()>)->Result<()>{
    fs::create_dir(stage)?;
    // DELETE and FILE_READ_ATTRIBUTES on the new directory. Forbid parent
    // replacement during decoding, and never follow a reparse point.
    let dir=OpenOptions::new().access_mode(0x10080).share_mode(3).custom_flags(0x02200000).open(stage)?;
    let metadata=dir.metadata()?;
    require(metadata.is_dir()&&metadata.file_attributes()&0x400==0,"桌面暂存目录无效")?;
    let result=(||->Result<()>{
        let mut out=OpenOptions::new().read(true).write(true).access_mode(0xc0010000).share_mode(0)
            .create_new(true).open(stage.join("SearchTool.exe"))?;
        let result=(||->Result<()>{
            write(&mut out)?;
            out.sync_all()?;
            out.rewind()?;
            require(sha256(&mut out,bytes)?.eq_ignore_ascii_case(expected),"桌面暂存文件校验失败")
        })();
        if result.is_err(){discard_stage(&out)?;}
        result
    })();
    if result.is_err(){discard_stage(&dir)?;}
    result
}
fn stage_preview(root:&Path,expected:&str,bytes:u64,write:impl FnOnce(&mut File)->Result<()>)->Result<(PathBuf,File,bool)>{
    require(hex(expected),"预览入口摘要无效")?;
    let _lease=lock(root)?;
    let folder=root.join(format!("preview-{}",&expected[..24]));
    let exe=folder.join("SearchTool.exe");
    let fresh=match fs::symlink_metadata(&folder){
        Ok(_)=>false,
        Err(e) if e.kind()==io::ErrorKind::NotFound=>{
            let nonce=std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)?.as_nanos();
            let stage=root.join(format!("preview-stage-{}-{nonce}",std::process::id()));
            create_preview(&stage,expected,bytes,write)?;
            require(!folder.exists(),"预览入口目录已出现")?;
            fs::rename(stage,&folder)?;
            true
        },
        Err(e)=>return Err(e.into())
    };
    ordinary_dir(&folder)?;
    require(fs::read_dir(&folder)?.take(2).count()==1,"已有预览入口含未知文件")?;
    let pin=pinned(&exe,expected,DESKTOP_LIMIT)?;
    require(pin.metadata()?.len()==bytes,"已有桌面程序长度不符")?;
    Ok((exe,pin,fresh))
}

#[derive(Clone, Copy)]
struct CommandRole { directory: &'static str, assembly: &'static str }

fn command_role(entry: &Path) -> Result<Option<CommandRole>> {
    let name = entry.file_name().and_then(|name| name.to_str()).unwrap_or("");
    let role = if name.eq_ignore_ascii_case("Search.Cli.exe") {
        CommandRole { directory: "cli", assembly: "Search.Cli" }
    } else if name.eq_ignore_ascii_case("Search.Mcp.exe") {
        CommandRole { directory: "mcp", assembly: "Search.Mcp" }
    } else {
        return Ok(None);
    };
    let directory = entry.parent().and_then(Path::file_name).and_then(|name| name.to_str());
    require(directory.is_some_and(|name| name.eq_ignore_ascii_case(role.directory)),
        "命令程序必须位于绑定包的对应目录")?;
    Ok(Some(role))
}

impl CommandRole {
    fn files(self, layout: &[u8]) -> Result<Vec<(String, String)>> {
        let prefix = format!("{}/", self.directory);
        let mut files = Vec::new();
        for (digest, entry) in manifest(layout)? {
            for name in entry.paths.into_iter().filter(|name| name.starts_with(&prefix)) {
                files.push((name, digest.clone()));
            }
        }
        for extension in ["exe", "dll", "deps.json", "runtimeconfig.json"] {
            let required = format!("{prefix}{}.{extension}", self.assembly);
            require(files.iter().any(|(name, _)| name == &required), "运行清单缺少所选命令程序")?;
        }
        Ok(files)
    }

    fn run(self, identity: &Identity, entry: &Path, args: &[std::ffi::OsString]) -> Result<i32> {
        let directory = entry.parent().ok_or("命令目录无效")?;
        ordinary_dir(directory)?;
        let package = directory.parent().ok_or("发行包目录无效")?;
        let source = verify_assets(package, identity)?;
        let files = self.files(&source.layout)?;
        let root = cache_root(&local_app_data()?, identity)?;
        let directory = source.directory.clone();
        prepare(&root, &directory, true, identity, Some(source))?;
        let tree = root.join("headless");
        let command_dir = tree.join(self.directory);
        ordinary_dir(&command_dir)?;
        let mut pins = Vec::with_capacity(files.len());
        for (name, digest) in files {
            pins.push(pinned(&tree.join(name), &digest, 256 * 1024 * 1024)?);
        }
        let exe = command_dir.join(format!("{}.exe", self.assembly));
        let spelling = exe.to_str().ok_or("命令程序路径无效")?;
        let launch = Path::new(spelling.strip_prefix(r"\\?\").unwrap_or(spelling));
        require(launch.as_os_str().to_string_lossy().encode_utf16().count() < 260, "本机应用目录过深")?;
        let mut command = std::process::Command::new(launch);
        // The detached Host inherits this environment from CLI --start-host.
        super::private_runtime::configure_runtime(&mut command, &tree.join("core/reader/runtime"))?;
        // The CLI and stdio MCP adapter own their streams and exit status.
        // Launcher diagnostics go to stderr through main's error handler.
        let status = command.args(args).status()?;
        drop(pins);
        Ok(status.code().unwrap_or(1))
    }
}

fn is_upgrade_command(args:&[std::ffi::OsString])->bool{
    matches!((args.first().and_then(|value|value.to_str()),args.len()),
        (Some("--import-wpf-data"),3)|(Some("--finish-data-upgrade"),1)|(Some("--recover-data-upgrade"),2))
}

fn verified_desktop_bridge(source:&Source,entry:&Path)->Result<(PathBuf,File)> {
    let directory=source.package.join("mcp");
    ordinary_dir(&directory)?;
    let bridge=directory.join("Search.Mcp.exe");
    let role=command_role(&bridge)?.ok_or("连接程序位置无效")?;
    role.files(&source.layout)?;
    let expected=match EMBEDDED_COMMAND_LAUNCHER_SHA256 {
        Some(expected)=>expected.to_owned(),
        None=>{
            require(!cfg!(searchtool_gui_launcher),"连接程序启动器未绑定")?;
            let mut current=File::open(entry)?;
            let bytes=current.metadata()?.len();
            require((1..=4*1024*1024).contains(&bytes),"连接程序启动器大小无效")?;
            sha256(&mut current,bytes)?
        }
    };
    let pin=pinned(&bridge,&expected,4*1024*1024)?;
    let spelling=bridge.to_str().ok_or("连接程序位置编码无效")?;
    let path=PathBuf::from(spelling.strip_prefix(r"\\?\").unwrap_or(spelling));
    Ok((path,pin))
}

#[path = "../../desktop/src/launch_request.rs"]
mod launch_request;

pub(super) fn run(identity:Identity,args:&[std::ffi::OsString])->Result<i32>{
    let entry=std::env::current_exe()?;
    if let Some(role)=command_role(&entry)? { return role.run(&identity,&entry,args); }
    let preview=EMBEDDED_PREVIEW_SHA256;
    let upgrade=PRODUCTION_DATA&&is_upgrade_command(args);
    let portable_gui=PRODUCTION_DATA&&cfg!(searchtool_gui_launcher)
        &&entry.file_name().is_some_and(|name|name.eq_ignore_ascii_case("SearchTool.exe"));
    let desktop=portable_gui && !upgrade && !matches!(args.first().and_then(|v| v.to_str()),
        Some("--verify-release"|"--prepare-release"|"--launch-production"));
    if desktop { launch_request::parse(args)?; }
    let launch_mode=if PRODUCTION_DATA{"--launch-production"}else{"--launch-preview"};
    let (mode,package)=if upgrade||(args.is_empty()||desktop)&&preview.is_some(){
        (launch_mode,entry.parent().ok_or("预览包目录无效")?.to_owned())
    }else{
        require(args.len()==2,"请输入完整包目录")?;
        let mode=args[0].to_str().ok_or("启动方式无效")?;
        require(matches!(mode,"--verify-release"|"--prepare-release")||mode==launch_mode&&preview.is_some(),
            "此绑定候选不支持指定启动方式")?;
        (mode,PathBuf::from(&args[1]))
    };
    let source=verify_assets(&package,&identity)?;
    let desktop_bridge=if PRODUCTION_DATA&&!upgrade&&mode==launch_mode{
        verified_desktop_bridge(&source,&entry).ok()
    }else{None};
    let preview_pin=preview.map(|digest|preview_input(&source,digest,EMBEDDED_DESKTOP_XZ)).transpose()?;
    let mut receipt=json!({"releaseIdentity":identity.key()?,"layoutSha256":identity.layout,
        "imageSha256":identity.image,"decoderSha256":identity.decoder,"sourceVerified":true,
        "hostStarted":false,"distributionReady":false});
    if let Some(digest)=preview{receipt["previewSha256"]=json!(digest);}
    if let Some((digest,compressed,bytes))=EMBEDDED_DESKTOP_XZ{
        receipt["portableLayout"]=json!(2);
        receipt["desktopXzSha256"]=json!(digest);
        receipt["desktopXzBytes"]=json!(compressed);
        receipt["desktopPeBytes"]=json!(bytes);
    }
    if mode=="--prepare-release"||mode==launch_mode{
        let root=cache_root(&local_app_data()?,&identity)?;
        let package=source.package.clone();
        let directory=source.directory.clone();
        let prepared=prepare(&root,&directory,true,&identity,Some(source))?;
        receipt["mode"]=json!("prepare-release");receipt["runtimeRoot"]=json!(root.join("headless"));
        receipt["preparation"]=prepared;
        if mode==launch_mode{
            let PreviewInput{file,bytes,decoder}=preview_pin.ok_or("预览入口缺失")?;
            let expected=preview.ok_or("预览入口未绑定")?;
            let (exe,pin,fresh)=stage_preview(&root,expected,bytes,|out|{
                if let Some(mut decoder)=decoder{
                    // try_clone shares the cursor with backend preparation.
                    decoder.rewind()?;
                    let (path,pin)=super::short_decoder(&root,decoder,&identity.decoder)?;
                    let start=std::time::Instant::now();
                    let (_,stats)=super::decode(&root,file,&path,pin,|input|write_preview(input,out,bytes,expected))?;
                    receipt["desktopDecodeMs"]=json!(start.elapsed().as_millis() as u64);
                    receipt["desktopDecoderPeakCommitBytes"]=json!(stats.peak_commit);
                    receipt["desktopDecoderPeakWorkingSetBytes"]=json!(stats.peak_ws);
                    Ok(())
                }else{write_preview(file,out,bytes,expected)}
            })?;
            if EMBEDDED_DESKTOP_XZ.is_some(){receipt["desktopDecoded"]=json!(fresh);}
            // prepare already verified the complete published runtime.
            // Staging the preview changes only its separate sibling tree;
            // the child independently verifies the runtime before opening data.
            // Hold the verified executable handle through the entire
            // child's lifetime; never launch the historical QA inner EXE.
            let spelling=exe.to_str().ok_or("预览入口路径无效")?;
            let launch=Path::new(spelling.strip_prefix(r"\\?\").unwrap_or(spelling));
            require(launch.as_os_str().to_string_lossy().encode_utf16().count()<260,"本机应用目录过深，无法建立短入口")?;
            let mut command=std::process::Command::new(launch);
            command.arg(if PRODUCTION_DATA{"--bound-production"}else{"--bound-preview"})
                .current_dir(launch.parent().ok_or("预览入口目录无效")?)
                .env("SEARCHTOOL_PORTABLE_FOLDER", &package)
                .env_remove("SEARCHTOOL_STARTUP_ENTRY")
                .stdin(std::process::Stdio::null());
            if upgrade{command.args(args);}
            if desktop{
                command.env("SEARCHTOOL_STARTUP_ENTRY", &entry);
            }
            if desktop{command.args(args);}
            if let Some((path,_pin))=&desktop_bridge{command.arg("--desktop-mcp-bridge").arg(path);}
            let mut child=command.spawn()?;
            let status=child.wait()?;drop(pin);
            if upgrade{return Ok(status.code().unwrap_or(1));}
            receipt["mode"]=json!(&launch_mode[2..]);receipt["previewExited"]=json!(true);
            receipt["previewExitCode"]=json!(status.code());
            // Outer process cannot attest to the child's actual Host RPCs.
            receipt.as_object_mut().unwrap().remove("hostStarted");
            println!("{}",receipt);
            return Ok(status.code().unwrap_or(1));
        }
    }else{
        receipt["mode"]=json!("verify-release");
    }
    println!("{}",receipt);
    Ok(0)
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn command_roles_require_their_bound_directory_and_complete_managed_entry() {
        let cli = command_role(Path::new(r"C:\Package\cli\Search.Cli.exe")).unwrap().unwrap();
        assert!(command_role(Path::new(r"C:\Package\mcp\Search.Cli.exe")).is_err());
        assert!(command_role(Path::new(r"C:\Package\SearchTool.exe")).unwrap().is_none());
        let mcp = command_role(Path::new(r"C:\Package\mcp\Search.Mcp.exe")).unwrap().unwrap();
        let mut files = ["exe", "dll", "deps.json", "runtimeconfig.json"].map(|extension| {
            json!({"path": format!("cli/Search.Cli.{extension}"), "bytes": 1, "sha256": "A".repeat(64)})
        }).to_vec();
        assert_eq!(cli.files(&serde_json::to_vec(&files).unwrap()).unwrap().len(), 4);
        assert!(mcp.files(&serde_json::to_vec(&files).unwrap()).is_err());
        files.pop();
        assert!(cli.files(&serde_json::to_vec(&files).unwrap()).is_err());
    }
    fn fixture()->(PathBuf,Fixture){
        let base=std::env::var_os("CARGO_TARGET_DIR").map(PathBuf::from).unwrap_or_else(std::env::temp_dir);
        let nonce=std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos();
        let root=base.join(format!("fs-release-check-{}-{nonce}",std::process::id()));
        fs::create_dir(&root).unwrap();(root.clone(),Fixture(root))
    }
    #[test]fn preview_entry_stage_is_immutable_and_digest_bound(){
        let (root,_fixture)=fixture();
        let input=root.join("input.exe");let content=b"synthetic-not-executed";
        fs::write(&input,content).unwrap();
        let digest=sha256(content.as_slice(),content.len() as u64).unwrap();
        let bytes=content.len() as u64;
        let (exe,pin,fresh)=stage_preview(&root,&digest,bytes,|out|{
            write_preview(pinned(&input,&digest,DESKTOP_LIMIT)?,out,bytes,&digest)
        }).unwrap();
        assert!(fresh);
        assert_eq!(fs::read(&exe).unwrap(),content);drop(pin);
        let (warm,pin,fresh)=stage_preview(&root,&digest,bytes,|_|panic!("rewrote warm desktop")).unwrap();
        assert!(!fresh);
        assert_eq!(warm,exe);drop(pin);
        fs::write(&exe,b"changed").unwrap();
        assert!(stage_preview(&root,&digest,bytes,|_|panic!("replaced corrupt cache")).is_err());
        assert_eq!(fs::read(&exe).unwrap(),b"changed");
    }
    #[test]fn desktop_stream_rejects_truncation_corruption_overrun_and_failed_decoder(){
        let (root,_fixture)=fixture();
        let digest=sha256(b"abc".as_slice(),3).unwrap();
        for input in ["ab","abz","abcd","abc"]{
            let result=stage_preview(&root,&digest,3,|out|{
                let stream=write_preview(input.as_bytes(),out,3,&digest);
                if input=="abc"{stream?;return Err("simulated decoder exit failure".into());}
                stream
            });
            assert!(result.is_err());
            assert!(fs::read_dir(&root).unwrap().all(|p|p.unwrap().file_name()=="compact-prepare.lock"));
        }
        assert!(write_preview(&[][..],&mut Vec::new(),DESKTOP_LIMIT+1,&digest).is_err());
    }
    struct Fixture(PathBuf);
    impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
    fn identity_for(layout:&[u8],archive:&[u8],decoder:&[u8])->Identity{
        let hash=|b:&[u8]|sha256(b,b.len() as u64).unwrap();
        Identity{layout:hash(layout),image:hash(archive),decoder:hash(decoder)}
    }
    #[test]fn release_anchor_and_version_isolation(){
        let a=identity_for(b"layout",b"archive",b"decoder");
        assert_eq!(Identity::parse(&a.text()).unwrap(),a);
        assert!(Identity::parse(&a.text().to_ascii_lowercase()).is_err());
        assert!(Identity::parse(&format!("{}:extra",a.text())).is_err());
        assert!(Identity::parse("v1").is_err());
        let b=identity_for(b"layout",b"archive2",b"decoder");
        assert_ne!(a.key().unwrap(),b.key().unwrap());
        let (root,_fixture)=fixture();
        let first=cache_root(&root,&a).unwrap();
        assert_eq!(cache_root(&root,&a).unwrap(),first);
        fs::write(first.join("keep.txt"),b"keep").unwrap();
        let second=cache_root(&root,&b).unwrap();
        assert_ne!(first,second);
        assert_eq!(fs::read(first.join("keep.txt")).unwrap(),b"keep");
        let c=identity_for(b"layout3",b"archive",b"decoder");
        let unmarked=root.join("SearchToolNative-r1").join(&c.key().unwrap()[..24]);
        fs::create_dir(&unmarked).unwrap();
        assert!(cache_root(&root,&c).is_err());
        assert!(!unmarked.join("release-cache.json").exists());
        fs::write(first.join("release-cache.json"),b"{}").unwrap();
        assert!(cache_root(&root,&a).is_err());
        assert_eq!(fs::read(first.join("keep.txt")).unwrap(),b"keep");
        for p in [r"C:relative",r"\\server\share",r"\\.\C:\folder",r"C:\a\..\b"]{
            assert!(drive_letter(Path::new(p)).is_err(),"{p}");
        }
    }
    #[test]fn warm_preparation_checks_full_tree_without_executing_decoder(){
        let (root,_fixture)=fixture();
        let package=root.join("package");fs::create_dir(&package).unwrap();
        fs::create_dir(package.join("bootstrap")).unwrap();
        let files=[
            ("SearchTool.exe",b"desktop".as_slice()),
            ("core/Search.CoreHost.exe",b"host".as_slice()),
            ("core/reader/text-worker/native-worker.v1",b"worker".as_slice()),
            ("core/reader/runtime/shared/Microsoft.NETCore.App/a.dll",b"runtime".as_slice()),
        ];
        let rows=files.iter().map(|(name,data)|json!({"path":name,"bytes":data.len(),"sha256":sha256(*data,data.len() as u64).unwrap()})).collect::<Vec<_>>();
        let layout=serde_json::to_vec(&rows).unwrap();
        let image=b"not executable";let decoder=b"not executable";
        let identity=identity_for(&layout,image,decoder);
        fs::write(package.join("layout.json"),&layout).unwrap();
        fs::write(package.join("program.tar.xz"),image).unwrap();
        fs::write(package.join("bootstrap/xzdec.exe"),decoder).unwrap();
        let cache=cache_root(&root,&identity).unwrap();
        let tree=cache.join("headless");
        for (name,data) in files{
            let path=tree.join(name);fs::create_dir_all(path.parent().unwrap()).unwrap();fs::write(path,data).unwrap();
        }
        fs::write(tree.join("file-manifest.json"),&layout).unwrap();
        let run=||{
            let source=verify_layout(&package,&identity,false)?;
            let directory=source.directory.clone();
            prepare(&cache,&directory,true,&identity,Some(source))
        };
        assert_eq!(run().unwrap()["mode"],"warm");
        fs::write(tree.join("SearchTool.exe"),b"changed").unwrap();
        assert!(run().is_err());
        assert_eq!(fs::read(tree.join("SearchTool.exe")).unwrap(),b"changed");
        fs::remove_file(tree.join("SearchTool.exe")).unwrap();
        let layout=serde_json::to_vec(&rows[1..]).unwrap();
        let identity=identity_for(&layout,image,decoder);
        fs::write(package.join("layout.json"),&layout).unwrap();
        fs::write(tree.join("file-manifest.json"),&layout).unwrap();
        let source=verify_layout(&package,&identity,false).unwrap();
        let directory=source.directory.clone();
        assert_eq!(prepare(&cache,&directory,true,&identity,Some(source)).unwrap()["mode"],"warm");
        assert!(prepare(&cache,&package,true,&identity,None).is_err());
    }
    #[test]fn three_assets_are_bound_even_with_rewritten_adjacent_manifest(){
        let (root,_fixture)=fixture();
        fs::create_dir(root.join("bootstrap")).unwrap();
        let layout=serde_json::to_vec(&json!([{"path":"a.dll","bytes":1,"sha256": "A".repeat(64)}])).unwrap();
        let image=b"not an executable test image";
        let decoder=b"not an executable test decoder";
        let identity=identity_for(&layout,image,decoder);
        fs::write(root.join("layout.json"),&layout).unwrap();
        fs::write(root.join("program.tar.xz"),image).unwrap();
        fs::write(root.join("bootstrap/xzdec.exe"),decoder).unwrap();
        drop(verify_layout(&root,&identity,false).unwrap());
        for name in ["layout.json","program.tar.xz","bootstrap/xzdec.exe"]{
            let path=root.join(name);let bytes=fs::read(&path).unwrap();
            let mut changed=bytes.clone();changed[0]^=1;
            fs::write(&path,&changed).unwrap();
            fs::write(root.join("file-manifest.json"),b"rewritten untrusted manifest").unwrap();
            assert!(verify_layout(&root,&identity,false).is_err(),"{name}");
            fs::write(&path,&bytes).unwrap();
        }
        drop(verify_layout(&root,&identity,false).unwrap());
    }
    #[test]fn compact_desktop_binds_resource_root_and_lengths_without_running_tools(){
        let (root,_fixture)=fixture();
        let assets=root.join("Resources");
        fs::create_dir_all(assets.join("bootstrap")).unwrap();
        let layout=serde_json::to_vec(&json!([{"path":"a.dll","bytes":1,"sha256":"A".repeat(64)}])).unwrap();
        let identity=identity_for(&layout,b"image",b"decoder");
        fs::write(assets.join("layout.json"),layout).unwrap();
        fs::write(assets.join("program.tar.xz"),b"image").unwrap();
        fs::write(assets.join("bootstrap/xzdec.exe"),b"decoder").unwrap();
        fs::write(assets.join("desktop.xz"),b"xyz").unwrap();
        let digest=sha256(b"xyz".as_slice(),3).unwrap();
        let source=verify_layout(&root,&identity,true).unwrap();
        assert_eq!(source.package,root.canonicalize().unwrap());
        assert_eq!(source.directory,assets.canonicalize().unwrap());
        assert!(preview_input(&source,&digest,Some((&digest,3,5))).unwrap().decoder.is_some());
        for sizes in [(2,5),(4,5),(3,0),(3,DESKTOP_LIMIT+1)]{
            assert!(preview_input(&source,&digest,Some((&digest,sizes.0,sizes.1))).is_err());
        }
        fs::write(assets.join("desktop.xz"),b"qyz").unwrap();
        assert!(preview_input(&source,&digest,Some((&digest,3,5))).is_err());
        fs::write(root.join("preview.exe"),b"old").unwrap();
        assert!(verify_layout(&root,&identity,true).is_err());
        assert!(verify_layout(&root,&identity,false).is_err());
    }
    #[test]fn bound_build_checks_the_explicit_frozen_package(){
        // This test is exercised with real assets only in the explicitly
        // bound build. It does not execute the decoder or desktop.
        if let Some(identity)=Identity::embedded().unwrap(){
            let path=PathBuf::from(std::env::var_os("SEARCHTOOL_RELEASE_TEST_PACKAGE").expect("Bound test requires explicit frozen package"));
            let source=verify_assets(&path,&identity).unwrap();
            eprintln!("Bound input verified: {} layout bytes; {} image bytes; {} decoder bytes",source.layout.len(),source.archive.metadata().unwrap().len(),source.decoder.metadata().unwrap().len());
            if let Some(expected)=EMBEDDED_PREVIEW_SHA256{
                let preview=preview_input(&source,expected,EMBEDDED_DESKTOP_XZ).unwrap();
                eprintln!("Bound preview input verified: {} bytes",preview.file.metadata().unwrap().len());
            }
        }else{
            assert!(Identity::embedded().unwrap().is_none());
        }
    }
}
