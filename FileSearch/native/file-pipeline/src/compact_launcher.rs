#![cfg_attr(searchtool_gui_launcher, windows_subsystem = "windows")]
//! Native bootstrap for a QA or explicitly release-bound package. The archive
//! contains content-addressed regular files, never executable paths. A fresh
//! tree is verified completely before publication; existing trees are never
//! overwritten, and interrupted/unknown stages are not deleted.
use serde_json::{json,Value};
use std::{collections::{BTreeMap,BTreeSet},error::Error,fs::{self,File,OpenOptions},
    io::{self,BufReader,Read,Seek,SeekFrom,Write},os::windows::{fs::{OpenOptionsExt,MetadataExt},process::CommandExt,io::AsRawHandle},
    path::{Path,PathBuf},process::{Command,Stdio},sync::{Arc,Mutex,mpsc},
    thread,time::{Duration,Instant,SystemTime,UNIX_EPOCH}};
type Result<T>=std::result::Result<T,Box<dyn Error>>;
fn require(ok:bool,reason:&str)->Result<()>{
    if ok{Ok(())}else{Err(io::Error::new(io::ErrorKind::InvalidData,reason).into())}
}
fn field<'a>(v:&'a Value,key:&str)->Result<&'a str>{v[key].as_str().ok_or_else(||format!("Missing {key}").into())}
#[path="../../desktop/src/package_entry.rs"]
#[allow(dead_code)]
mod package_entry;
use package_entry::{Digest,sha256,hex,plain,safe_relative,verify_tree};
#[path = "../../private_runtime.rs"]
mod private_runtime;
mod release_identity;
use release_identity::{Identity,Source};
const MAX_BYTES:u64=512*1024*1024;
const MAX_FILES:usize=2000;
const NO_WINDOW:u32=0x08000000;
#[repr(C)]
#[derive(Default)]
struct MemoryCounters{
    cb:u32,faults:u32,peak_ws:usize,ws:usize,quota_peak_paged:usize,quota_paged:usize,
    quota_peak_nonpaged:usize,quota_nonpaged:usize,pagefile:usize,peak_pagefile:usize,private_usage:usize
}
#[link(name="kernel32")]
extern "system"{fn K32GetProcessMemoryInfo(h:*mut std::ffi::c_void,p:*mut MemoryCounters,cb:u32)->i32;}
#[derive(Default)]
struct DecodeStats{samples:u64,peak_ws:usize,peak_commit:usize}
struct Blob{size:u64,paths:Vec<String>}
type Blobs=BTreeMap<String,Blob>;

fn relative(s:&str)->bool{
    safe_relative(s)
}
fn manifest(bytes:&[u8])->Result<Blobs>{
    require(!bytes.is_empty()&&bytes.len()<=1024*1024,"Manifest size invalid")?;
    let rows:Vec<Value>=serde_json::from_slice(bytes.strip_prefix(&[239,187,191]).unwrap_or(bytes))?;
    require(!rows.is_empty()&&rows.len()<=MAX_FILES,"Manifest count invalid")?;
    let mut blobs=Blobs::new();let mut paths=BTreeSet::new();let mut total=0u64;
    for row in rows{
        require(row.as_object().is_some_and(|x|x.len()==3),"Manifest fields invalid")?;
        let p=field(&row,"path")?;let h=field(&row,"sha256")?.to_ascii_lowercase();
        let size=row["bytes"].as_u64().ok_or("Invalid length")?;
        total=total.checked_add(size).ok_or("Manifest overflow")?;
        let key=p.to_lowercase();
        require(relative(p)&&hex(&h)&&size<=256*1024*1024&&total<=MAX_BYTES&&
            key!="file-manifest.json"&&paths.insert(key),"Invalid or duplicate manifest path")?;
        let entry=blobs.entry(h).or_insert_with(||Blob{size,paths:vec![]});
        require(entry.size==size,"Digest length differs")?;entry.paths.push(p.to_owned());
    }
    // Reject a file which is also an ancestor of another declared file.
    for path in &paths{
        let mut p=path.as_str();
        while let Some((parent,_))=p.rsplit_once('/'){
            require(!paths.contains(parent),"Manifest file/directory conflict")?;p=parent;
        }
    }
    Ok(blobs)
}
fn octal(raw:&[u8])->Result<u64>{
    let text=std::str::from_utf8(raw)?.trim_matches(['\0',' ']);
    require(!text.is_empty()&&text.bytes().all(|b|(b'0'..=b'7').contains(&b)),"Invalid tar octal")?;
    Ok(u64::from_str_radix(text,8)?)
}
fn header(h:&[u8;512])->Result<(&str,u64)>{
    require(h[64..100].iter().all(|&b|b==0)&&matches!(h[156],0|b'0')&&
        h[157..257].iter().all(|&b|b==0)&&&h[257..265]==b"ustar\0\x30\x30"&&
        h[345..500].iter().all(|&b|b==0),"Not a plain content-addressed USTAR member")?;
    let checksum=h.iter().enumerate().map(|(i,&b)|if (148..156).contains(&i){32}else{b as u64}).sum::<u64>();
    require(octal(&h[148..156])?==checksum,"Tar checksum differs")?;
    let digest=std::str::from_utf8(&h[..64])?;
    require(hex(digest)&&digest.bytes().all(|b|!b.is_ascii_uppercase()),"Invalid tar member digest")?;
    Ok((digest,octal(&h[124..136])?))
}
fn zeroes(input:&mut impl Read,n:usize)->Result<()>{
    let mut buf=[0u8;512];require(n<=buf.len(),"Invalid tar padding")?;
    input.read_exact(&mut buf[..n])?;require(buf[..n].iter().all(|&b|b==0),"Nonzero tar padding")
}
fn new_file(path:&Path)->Result<File>{
    Ok(OpenOptions::new().write(true).create_new(true).share_mode(0).open(path)?)
}
fn destination(stage:&Path,relative:&str)->Result<PathBuf>{
    let mut p=stage.to_owned();let parts:Vec<_>=relative.split('/').collect();
    for name in &parts[..parts.len()-1]{
        p.push(name);
        match fs::create_dir(&p){Ok(())=>{},Err(e) if e.kind()==io::ErrorKind::AlreadyExists=>{},Err(e)=>return Err(e.into())}
        require(plain(&p)?.is_dir(),"Stage ancestor is not an ordinary directory")?;
    }
    p.push(parts.last().unwrap());Ok(p)
}
fn pinned(path:&Path,expected:&str,limit:u64)->Result<File>{
    let m=plain(path)?;require(m.is_file()&&m.len()<=limit&&hex(expected)&&m.file_attributes()&(0x1000|0x00400000)==0,"Invalid pinned asset")?;
    let mut f=OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(path)?;
    let opened=f.metadata()?;
    require(opened.is_file()&&opened.file_attributes()&(0x400|0x1000|0x00400000)==0&&opened.len()==m.len()&&sha256(&mut f,m.len())?.eq_ignore_ascii_case(expected),"Pinned asset digest differs")?;
    f.seek(SeekFrom::Start(0))?;Ok(f)
}
fn copy_verified(input:&mut impl Read,output:&mut impl Write,mut size:u64,expected:&str,buffer:&mut [u8])->Result<()>{
    require(!buffer.is_empty(),"Missing transfer buffer")?;
    let mut hash=Digest::new()?;
    while size!=0{
        let n=size.min(buffer.len() as u64) as usize;
        input.read_exact(&mut buffer[..n])?;
        hash.update(&buffer[..n])?;
        output.write_all(&buffer[..n])?;
        size-=n as u64;
    }
    require(hash.finish()?.eq_ignore_ascii_case(expected),"Archive member digest differs")
}
fn unpack(mut input:impl Read,stage:&Path,mut blobs:Blobs)->Result<usize>{
    let count=blobs.len();
    // Reuse one bounded transfer buffer. Verify input while writing, then
    // reuse the exclusive file handle for aliases instead of reopening each
    // member for a separate digest pass. The complete stage AND published
    // tree are still read back and checked by verify_tree.
    let mut buffer=vec![0u8;256*1024];
    loop{
        let mut block=[0u8;512];input.read_exact(&mut block)?;
        if block.iter().all(|&b|b==0){
            zeroes(&mut input,512)?;
            // Python USTAR pads the final record to 10 KiB. No second
            // archive, trailing nonzero bytes or unbounded output allowed.
            let mut tail=Vec::new();input.take(10241).read_to_end(&mut tail)?;
            require(tail.len()<=10240&&tail.iter().all(|&b|b==0)&&blobs.is_empty(),"Archive trailing data or missing members")?;
            return Ok(count);
        }
        let (digest,size)=header(&block)?;
        let blob=blobs.remove(digest).ok_or("Unknown or repeated archive member")?;
        require(blob.size==size,"Archive member length differs")?;
        let first=destination(stage,&blob.paths[0])?;
        let mut source=OpenOptions::new().read(true).write(true).create_new(true).share_mode(0).open(&first)?;
        copy_verified(&mut input,&mut source,size,digest,&mut buffer)?;
        source.flush()?;
        for path in blob.paths.iter().skip(1){
            source.seek(SeekFrom::Start(0))?;
            let mut out=new_file(&destination(stage,path)?)?;
            copy_verified(&mut source,&mut out,size,digest,&mut buffer)?;
            out.flush()?;
        }
        zeroes(&mut input,((512-size%512)%512) as usize)?;
    }
}
// The backend is USTAR, the desktop is one raw PE. Share only the pinned
// decoder process, watchdog and exit handling, never the two stream parsers.
fn decode<T>(root:&Path,archive:File,decoder_path:&Path,decoder_pin:File,
    consume:impl FnOnce(BufReader<std::process::ChildStdout>)->Result<T>)->Result<(T,DecodeStats)>{
    let system=PathBuf::from(std::env::var_os("SystemRoot").ok_or("Missing SystemRoot")?).join("System32");
    let mut child=Command::new(decoder_path).arg("-").current_dir(&system).env_clear()
        .env("SystemRoot",system.parent().unwrap()).env("WINDIR",system.parent().unwrap()).env("PATH",&system)
        .creation_flags(NO_WINDOW).stdin(Stdio::from(archive)).stdout(Stdio::piped()).stderr(Stdio::null()).spawn()?;
    let Some(output)=child.stdout.take() else{
        let _=child.kill();let _=child.wait();return Err("Missing decoder output".into());
    };
    let child=Arc::new(Mutex::new(child));let (done,wait)=mpsc::channel::<()>();
    let guard=child.clone();let timer=thread::Builder::new().spawn(move||{
        let clock=Instant::now();let mut stats=DecodeStats::default();
        loop{
            if let Ok(mut p)=guard.lock(){
                let mut m=MemoryCounters{cb:std::mem::size_of::<MemoryCounters>() as u32,..Default::default()};
                if unsafe{K32GetProcessMemoryInfo(p.as_raw_handle(),&mut m,m.cb)}!=0{
                    stats.samples+=1;stats.peak_ws=stats.peak_ws.max(m.peak_ws);stats.peak_commit=stats.peak_commit.max(m.peak_pagefile);
                }
                if clock.elapsed()>=Duration::from_secs(120){let _=p.kill();break;}
            }
            if !matches!(wait.recv_timeout(Duration::from_millis(50)),Err(mpsc::RecvTimeoutError::Timeout)){break;}
        }
        stats
    }).inspect_err(|_|{
        let mut p=child.lock().unwrap();let _=p.kill();let _=p.wait();
    })?;
    let result=consume(BufReader::with_capacity(256*1024,output));
    // Do not hold the mutex while waiting: the watchdog must be able to
    // terminate only this decoder on timeout. No Host is started yet.
    if result.is_err(){let _=child.lock().unwrap().kill();}
    let status=(||->Result<_>{loop{
        if let Some(s)=child.lock().unwrap().try_wait()?{return Ok(s);}
        thread::sleep(Duration::from_millis(20));
    }})();
    if status.is_err(){
        let mut p=child.lock().unwrap();let _=p.kill();let _=p.wait();
    }
    let _=done.send(());let stats=timer.join().map_err(|_|"Decoder watchdog failed")?;drop(decoder_pin);
    let value=result?;
    require(status?.success(),"Decoder failed")?;
    require(plain(root)?.is_dir(),"Owned root disappeared")?;
    Ok((value,stats))
}
fn lock(root:&Path)->Result<File>{
    let path=root.join("compact-prepare.lock");let start=Instant::now();
    loop{
        match fs::symlink_metadata(&path){
            Ok(_)=>{require(plain(&path)?.is_file(),"Invalid prepare lock")?;},
            Err(e) if e.kind()==io::ErrorKind::NotFound=>{},Err(e)=>return Err(e.into())
        }
        match OpenOptions::new().read(true).write(true).create(true).truncate(false).share_mode(0).open(&path){
            Ok(f)=>return Ok(f),
            Err(e) if matches!(e.raw_os_error(),Some(32|33))&&start.elapsed()<Duration::from_secs(120)=>thread::sleep(Duration::from_millis(50)),
            Err(e)=>return Err(e.into())
        }
    }
}
// The archive may be at an arbitrarily deep ordinary path inside the
// owned fixture, but the executable and runtime tree must remain short.
// Check every ancestor before canonicalizing; do not accept a junction
// or a directory reached through an unowned alias.
fn package_location(root:&Path,entry:&Path)->Result<(PathBuf,bool)>{
    let canonical=root.canonicalize()?;
    require(entry.file_name().and_then(|n|n.to_str())==Some("SearchTool.exe")&&plain(entry)?.is_file(),"Wrong compact entry")?;
    let package=entry.parent().ok_or("Missing package directory")?;
    let mut cursor=package;
    loop{
        require(plain(cursor)?.is_dir(),"Nonordinary package ancestor")?;
        if cursor.canonicalize()?==canonical{break;}
        cursor=cursor.parent().ok_or("Package is outside owned root")?;
    }
    let package=package.canonicalize()?;
    let relative=package.strip_prefix(&canonical)?;
    let shallow=relative==Path::new("compact");
    require(shallow||relative.starts_with("packages")&&relative.components().count()>=2,"Unowned package location")?;
    Ok((package,!shallow))
}
fn short_decoder(root:&Path,mut source:File,expected:&str)->Result<(PathBuf,File)>{
    // Do not launch the legacy decoder in a deep directory or copy the
    // whole archive. Only its pinned, digest-bound bytes are staged here.
    let folder=root.join("compact-decoder");
    let exe=folder.join("xzdec.exe");
    match fs::symlink_metadata(&folder){
        Ok(_)=>{
            require(plain(&folder)?.is_dir()&&fs::read_dir(&folder)?.count()==1,"Unexpected decoder cache")?;
        },
        Err(e) if e.kind()==io::ErrorKind::NotFound=>{
            let nonce=SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
            let stage=root.join(format!("decoder-stage-{}-{nonce}",std::process::id()));
            fs::create_dir(&stage)?;
            let path=stage.join("xzdec.exe");
            {
                let mut out=new_file(&path)?;
                let size=source.metadata()?.len();
                let mut buffer=vec![0u8;65536];
                copy_verified(&mut source,&mut out,size,expected,&mut buffer)?;
                out.flush()?;
            }
            drop(pinned(&path,expected,4*1024*1024)?);
            require(!folder.exists(),"Decoder cache appeared")?;
            fs::rename(stage,&folder)?;
        },
        Err(e)=>return Err(e.into())
    }
    let pin=pinned(&exe,expected,4*1024*1024)?;
    Ok((exe,pin))
}
fn prepare(root:&Path,package:&Path,relocated:bool,identity:&Identity,source:Option<Source>)->Result<Value>{
    let clock=Instant::now();let _lock=lock(root)?;
    let with_qa_desktop=source.is_none();
    let expected=&identity.layout;
    let (bytes,pins)=if let Some(source)=source{
        require(source.directory==package,"Release source identity differs")?;
        (source.layout,Some((source.archive,source.decoder)))
    }else{
        let mut manifest_pin=pinned(&package.join("layout.json"),expected,1024*1024)?;
        let mut bytes=Vec::new();manifest_pin.read_to_end(&mut bytes)?;
        (bytes,None)
    };
    let blobs=manifest(&bytes)?;
    let target=root.join("headless");
    match fs::symlink_metadata(&target){
        Ok(_)=>{verify_tree(&target,expected,with_qa_desktop)?;return Ok(json!({"mode":"warm","members":0,"elapsedMs":clock.elapsed().as_millis() as u64,"separateRuntimeRoot":relocated}));},
        Err(e) if e.kind()==io::ErrorKind::NotFound=>{},Err(e)=>return Err(e.into())
    }
    let decoder=package.join("bootstrap/xzdec.exe");
    let (archive,decoder_pin)=if let Some(pins)=pins{pins}else{
        let archive=pinned(&package.join("program.tar.xz"),&identity.image,MAX_BYTES)?;
        require(plain(&package.join("bootstrap"))?.is_dir()&&fs::read_dir(package.join("bootstrap"))?.take(2).count()==1,"Unknown decoder directory")?;
        let decoder_pin=pinned(&decoder,&identity.decoder,4*1024*1024)?;
        (archive,decoder_pin)
    };
    let (decoder,decoder_pin)=if relocated{
        short_decoder(root,decoder_pin,&identity.decoder)?
    }else{(decoder,decoder_pin)};
    let nonce=SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
    let stage=root.join(format!("compact-stage-{}-{nonce}",std::process::id()));
    fs::create_dir(&stage)?;
    // Fresh stage is not a launchable location. No recursive deletion on
    // error. A later run can prepare another fresh tree without touching it.
    let decode_clock=Instant::now();
    let (members,stats)=decode(root,archive,&decoder,decoder_pin,|reader|unpack(reader,&stage,blobs))?;
    let decode_ms=decode_clock.elapsed().as_millis() as u64;
    new_file(&stage.join("file-manifest.json"))?.write_all(&bytes)?;
    let verify_clock=Instant::now();
    verify_tree(&stage,expected,with_qa_desktop)?;
    let stage_ms=verify_clock.elapsed().as_millis() as u64;
    require(!target.exists(),"Target appeared during preparation")?;
    fs::rename(&stage,&target)?;
    let verify_clock=Instant::now();
    verify_tree(&target,expected,with_qa_desktop)?;
    Ok(json!({"mode":"cold","members":members,"elapsedMs":clock.elapsed().as_millis() as u64,
        "separateRuntimeRoot":relocated,
        "decodeMs":decode_ms,"stageVerifyMs":stage_ms,"publishedVerifyMs":verify_clock.elapsed().as_millis() as u64,
        "decoderMemorySamples":stats.samples,"decoderPeakWorkingSetBytes":stats.peak_ws,"decoderPeakCommitBytes":stats.peak_commit}))
}
fn short_entry(root:&Path,entry:&Path)->Result<()>{
    let folder=root.join("launcher");
    require(plain(&folder)?.is_dir()&&plain(entry)?.is_file()&&
        entry.canonicalize()?==folder.join("SearchTool.exe").canonicalize()?&&
        entry.file_name().and_then(|n|n.to_str())==Some("SearchTool.exe"),"Wrong short entry")
}
fn read_binding(bytes:&[u8],expected:&str)->Result<PathBuf>{
    require(!bytes.is_empty()&&bytes.len()<=65536,"Invalid binding size")?;
    let binding:Value=serde_json::from_slice(bytes)?;
    require(binding.as_object().is_some_and(|v|v.len()==3)&&binding["kind"]=="SearchToolCompactBindingQa"&&
        field(&binding,"layoutManifestSha256")?.eq_ignore_ascii_case(expected),"Binding identity differs")?;
    let entry=PathBuf::from(field(&binding,"packageEntry")?);
    require(entry.is_absolute(),"Binding must contain an absolute package entry")?;
    Ok(entry)
}
fn bind_package(root:&Path,source:&Path,marker:&Value)->Result<Value>{
    let _lock=lock(root)?;
    require(source.is_absolute(),"Package must use an absolute path")?;
    let entry=source.join("SearchTool.exe");
    let (package,relocated)=package_location(root,&entry)?;
    require(relocated,"Short entry binding requires an owned packages directory")?;
    let _entry=pinned(&entry,field(marker,"compactLauncherSha256")?,4*1024*1024)?;
    let expected=field(marker,"packageManifestSha256")?;
    let mut layout=pinned(&package.join("layout.json"),expected,1024*1024)?;
    let mut bytes=Vec::new();layout.read_to_end(&mut bytes)?;let _=manifest(&bytes)?;
    let _archive=pinned(&package.join("program.tar.xz"),field(marker,"compactImageSha256")?,MAX_BYTES)?;
    require(plain(&package.join("bootstrap"))?.is_dir()&&fs::read_dir(package.join("bootstrap"))?.count()==1,"Unknown decoder directory")?;
    let _decoder=pinned(&package.join("bootstrap/xzdec.exe"),field(marker,"compactDecoderSha256")?,4*1024*1024)?;
    let binding=json!({"kind":"SearchToolCompactBindingQa","layoutManifestSha256":expected,
        "packageEntry":package.join("SearchTool.exe").to_str().ok_or("Invalid source spelling")?});
    // A binding is not a trust root. The independent marker still pins
    // executable/image identities. Do not overwrite an existing binding.
    let mut file=new_file(&root.join("compact-binding.json"))?;
    file.write_all(&serde_json::to_vec(&binding)?)?;
    file.sync_all()?;
    Ok(json!({"mode":"bound","sourceEntryUnits":entry.as_os_str().to_string_lossy().encode_utf16().count(),
        "shortEntry":true,"layoutManifestSha256":expected}))
}
fn run()->Result<i32>{
    let args:Vec<_>=std::env::args_os().skip(1).collect();
    if let Some(identity)=Identity::embedded()?{
        return release_identity::run(identity,&args);
    }
    require(!args.first().is_some_and(|s|s=="--verify-release"||s=="--prepare-release"||s=="--launch-preview"),"此构建没有编译时发行绑定")?;
    require(std::env::var("USERNAME").as_deref()==Ok("FileSearchQA"),"Owned QA only")?;
    let entry=std::env::current_exe()?;
    let bind=args.len()==3&&args[0]=="--bind-package-qa";
    let bound=bind||args.is_empty()||args.len()==2&&args[0]=="--prepare-bound-qa";
    let launch=args.is_empty()||args.len()==2&&args[0]=="--packaged-qa";
    require(bound||launch||args.len()==2&&args[0]=="--prepare-qa","Invalid compact entry arguments")?;
    let root=if args.is_empty(){
        entry.parent().and_then(Path::parent).ok_or("Missing short entry root")?.to_owned()
    }else{PathBuf::from(&args[1])};
    let marker=package_entry::qa_marker(&root)?;
    for p in [&root,&root.join("data"),&root.join("files")]{require(plain(p)?.is_dir(),"Missing ordinary fixture directory")?;}
    let _short_pin=if bound{
        short_entry(&root,&entry)?;
        Some(pinned(&entry,field(&marker,"shortLauncherSha256")?,4*1024*1024)?)
    }else{None};
    if bind{
        println!("{}",bind_package(&root,&PathBuf::from(&args[2]),&marker)?);
        return Ok(0);
    }
    let source_entry=if bound{
        let path=root.join("compact-binding.json");let m=plain(&path)?;
        require(m.is_file()&&m.len()<=65536,"Invalid binding file")?;
        let f=OpenOptions::new().read(true).share_mode(1).open(path)?;
        let mut bytes=Vec::new();f.take(65537).read_to_end(&mut bytes)?;
        read_binding(&bytes,field(&marker,"packageManifestSha256")?)?
    }else{entry};
    let (package,relocated)=package_location(&root,&source_entry)?;
    let _entry=pinned(&source_entry,field(&marker,"compactLauncherSha256")?,4*1024*1024)?;
    let identity=Identity::from_qa(&marker)?;
    let mut receipt=prepare(&root,&package,relocated,&identity,None)?;
    receipt["shortEntry"]=json!(bound);
    println!("{}",receipt);
    if !launch{return Ok(0);}
    let mut child=Command::new(root.join("headless/SearchTool.exe")).arg("--packaged-qa").arg(&root)
        .current_dir(&root).stdin(Stdio::null()).spawn()?;
    Ok(child.wait()?.code().unwrap_or(1))
}
fn main() {
    let (code, error) = match run() {
        Ok(code) => (code, None),
        Err(error) => {
            eprintln!("Compact preparation refused: {error}");
            (1, Some(error.to_string()))
        }
    };
    #[cfg(searchtool_gui_launcher)]
    if code != 0 && (std::env::args_os().len() == 1 || error.is_some() && std::env::args_os().nth(1)
        .is_some_and(|v| v=="--scan-file" || v=="--scan-folder" || v=="--open-workspace" || v=="--data"
            || Path::new(&v).extension().is_some_and(|ext| ext.eq_ignore_ascii_case("fsw")))) {
        use windows_sys::Win32::UI::WindowsAndMessaging::{MB_ICONERROR, MessageBoxW};
        let detail=error.unwrap_or_else(|| format!("桌面程序已退出，错误代码 {code}。"));
        let message: Vec<u16>=format!("无法启动 SearchTool。\n{detail}").encode_utf16().chain([0]).collect();
        let title: Vec<u16>="SearchTool".encode_utf16().chain([0]).collect();
        unsafe { MessageBoxW(std::ptr::null_mut(),message.as_ptr(),title.as_ptr(),MB_ICONERROR); }
    }
    #[cfg(not(searchtool_gui_launcher))]
    let _ = error;
    std::process::exit(code);
}

#[cfg(test)]mod tests{
    use super::*;
    fn member(name:&str,size:u64)->[u8;512]{
        let mut h=[0u8;512];h[..64].copy_from_slice(name.as_bytes());
        h[124..135].copy_from_slice(format!("{size:011o}").as_bytes());h[156]=b'0';h[257..265].copy_from_slice(b"ustar\0\x30\x30");
        checksum(&mut h);h
    }
    fn checksum(h:&mut [u8;512]){h[148..156].fill(b' ');let sum=h.iter().map(|&b|b as u32).sum::<u32>();h[148..154].copy_from_slice(format!("{sum:06o}").as_bytes());h[154]=0;h[155]=b' ';}
    #[test]fn strict_content_headers(){
        let digest="a".repeat(64);let h=member(&digest,513);
        assert_eq!(header(&h).unwrap(),(digest.as_str(),513));
        for i in [0,64,124,156,157,257,345]{
            let mut bad=h;bad[i]=b'!';checksum(&mut bad);assert!(header(&bad).is_err());
        }
        let mut bad=h;bad[100]=b'1';assert!(header(&bad).is_err());
    }
    #[test]fn manifest_bounds_and_dedup(){
        let h="a".repeat(64);let rows=json!([{"path":"one/a.dll","sha256":h,"bytes":42},{"path":"two/a.dll","sha256":h,"bytes":42}]);
        let blobs=manifest(&serde_json::to_vec(&rows).unwrap()).unwrap();assert_eq!(blobs.len(),1);assert_eq!(blobs.values().next().unwrap().paths.len(),2);
        for p in ["ONE/A.DLL","one","one/a.dll/child","NUL","x/COM¹.txt","x/a:ads","../x","file-manifest.json"]{
            let mut bad=rows.clone();bad[1]["path"]=json!(p);assert!(manifest(&serde_json::to_vec(&bad).unwrap()).is_err(),"{p}");
        }
        let mut bad=rows;bad[1]["bytes"]=json!(41);assert!(manifest(&serde_json::to_vec(&bad).unwrap()).is_err());
    }
    #[test]fn binding_is_absolute_and_manifest_bound(){
        let hash="A".repeat(64);
        let entry=r"C:\owned\packages\中文 空格\SearchTool.exe";
        let mut v=json!({"kind":"SearchToolCompactBindingQa","layoutManifestSha256":hash,"packageEntry":entry});
        assert_eq!(read_binding(&serde_json::to_vec(&v).unwrap(),&hash).unwrap(),PathBuf::from(entry));
        assert!(read_binding(&serde_json::to_vec(&v).unwrap(),&"B".repeat(64)).is_err());
        v["packageEntry"]=json!("relative/SearchTool.exe");
        assert!(read_binding(&serde_json::to_vec(&v).unwrap(),&hash).is_err());
        v["packageEntry"]=json!(entry);v["extra"]=json!(true);
        assert!(read_binding(&serde_json::to_vec(&v).unwrap(),&hash).is_err());
        assert!(read_binding(&vec![b' ';65537],&hash).is_err());
    }
    #[test]fn verified_streaming_copy_preserves_bytes_and_rejects_corruption(){
        let data:Vec<u8>=(0..100003).map(|i|(i%251) as u8).collect();
        let hash=sha256(data.as_slice(),data.len() as u64).unwrap();
        for block in [1,17,4096,65536]{
            let mut buffer=vec![0;block];let mut output=Vec::new();
            let mut input=data.as_slice();
            copy_verified(&mut input,&mut output,data.len() as u64,&hash,&mut buffer).unwrap();
            assert!(input.is_empty());assert_eq!(output,data);
            assert!(copy_verified(&mut data.as_slice(),&mut Vec::new(),data.len() as u64+1,&hash,&mut buffer).is_err());
            assert!(copy_verified(&mut data.as_slice(),&mut Vec::new(),data.len() as u64,&"0".repeat(64),&mut buffer).is_err());
        }
    }
}
