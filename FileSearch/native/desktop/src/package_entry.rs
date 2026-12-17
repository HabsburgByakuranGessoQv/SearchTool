//! Direct native QA package entry. No managed bootstrap or endpoint helper.
//! The package manifest is bound to the owned fixture marker; this is not
//! a production signature or a replacement for the Host's data policy.
use super::{Result,require,field};
use serde_json::Value;
use std::{collections::BTreeSet,ffi::c_void,fs::{self,File,OpenOptions},io::Read,
    os::windows::fs::{MetadataExt,OpenOptionsExt},path::{Component,Path,PathBuf}};

#[link(name="bcrypt")]
extern "system" {
    fn BCryptOpenAlgorithmProvider(h:*mut *mut c_void,id:*const u16,implementation:*const u16,flags:u32)->i32;
    fn BCryptCreateHash(a:*mut c_void,h:*mut *mut c_void,obj:*mut u8,obj_len:u32,secret:*const u8,secret_len:u32,flags:u32)->i32;
    fn BCryptHashData(h:*mut c_void,b:*const u8,n:u32,flags:u32)->i32;
    fn BCryptFinishHash(h:*mut c_void,b:*mut u8,n:u32,flags:u32)->i32;
    fn BCryptDestroyHash(h:*mut c_void)->i32;
    fn BCryptCloseAlgorithmProvider(h:*mut c_void,flags:u32)->i32;
}
#[link(name="secur32")]
extern "system" {fn GetUserNameExW(format:u32,buffer:*mut u16,size:*mut u32)->u8;}
#[link(name="kernel32")]
extern "system" {fn ProcessIdToSessionId(pid:u32,session:*mut u32)->i32;}
pub(super) struct Digest{alg:*mut c_void,hash:*mut c_void}
impl Drop for Digest{fn drop(&mut self){unsafe{
    if !self.hash.is_null(){BCryptDestroyHash(self.hash);}
    if !self.alg.is_null(){BCryptCloseAlgorithmProvider(self.alg,0);}
}}}
impl Digest{
    pub(super) fn new()->Result<Self>{
        let mut s=Self{alg:std::ptr::null_mut(),hash:std::ptr::null_mut()};
        let id=[83u16,72,65,50,53,54,0];
        require(unsafe{BCryptOpenAlgorithmProvider(&mut s.alg,id.as_ptr(),std::ptr::null(),0)}==0,"无法初始化包校验")?;
        require(unsafe{BCryptCreateHash(s.alg,&mut s.hash,std::ptr::null_mut(),0,std::ptr::null(),0,0)}==0,"无法创建包校验")?;
        Ok(s)
    }
    pub(super) fn update(&mut self,bytes:&[u8])->Result<()>{
        require(bytes.len()<=u32::MAX as usize,"包校验块过大")?;
        require(unsafe{BCryptHashData(self.hash,bytes.as_ptr(),bytes.len() as u32,0)}==0,"包校验失败")
    }
    pub(super) fn finish(self)->Result<String>{
        let mut hash=[0u8;32];require(unsafe{BCryptFinishHash(self.hash,hash.as_mut_ptr(),32,0)}==0,"包校验失败")?;
        let alphabet=b"0123456789ABCDEF";
        let mut result=String::with_capacity(64);
        for b in hash{result.push(alphabet[(b>>4) as usize] as char);result.push(alphabet[(b&15) as usize] as char);}
        Ok(result)
    }
}
pub(super) fn sha256(mut r:impl Read,expected:u64)->Result<String>{
    let mut s=Digest::new()?;
    let mut bytes=[0u8;65536];let mut total=0u64;
    loop{
        let n=r.read(&mut bytes)?;if n==0{break;}
        total=total.checked_add(n as u64).ok_or("Package length overflow")?;
        require(total<=expected,"包文件长度变化")?;
        s.update(&bytes[..n])?;
    }
    require(total==expected,"包文件长度不一致")?;
    s.finish()
}
pub(super) fn hex(s:&str)->bool{s.len()==64&&s.bytes().all(|b|b.is_ascii_hexdigit())}
pub(super) fn safe_relative(s:&str)->bool{
    !s.is_empty()&&s.len()<=1024&&!s.contains([':', '\\','\0','\r','\n'])&&
    s.split('/').all(|p|{
        if p.is_empty()||p=="."||p==".."||p.ends_with(['.',' '])||
            p.chars().any(|c|c.is_control()||matches!(c,'<'|'>'|'"'|'|'|'?'|'*')){return false;}
        let stem=p.split('.').next().unwrap().trim_end_matches(' ').to_ascii_uppercase();
        !matches!(stem.as_str(),"CON"|"PRN"|"AUX"|"NUL"|"CONIN$"|"CONOUT$")&&
            !["COM","LPT"].iter().any(|prefix|stem.strip_prefix(prefix).is_some_and(|n|
                n.len()==1&&n.as_bytes()[0].is_ascii_digit()||matches!(n,"¹"|"²"|"³")))
    })&&
    Path::new(s).components().all(|p|matches!(p,Component::Normal(_)))
}
pub(super) fn plain(path:&Path)->Result<fs::Metadata>{
    let m=fs::symlink_metadata(path)?;
    require(m.file_attributes()&0x400==0,"候选包含重解析点")?;Ok(m)
}
fn open_checked(path:&Path,limit:u64)->Result<(File,u64)>{
    let m=plain(path)?;
    require(m.is_file()&&m.len()<=limit&&m.file_attributes()&(0x1000|0x00400000)==0,"候选文件类型或长度无效")?;
    let file=OpenOptions::new().read(true).share_mode(1).open(path)?;
    let opened=file.metadata()?;
    require(opened.is_file()&&opened.len()==m.len()&&opened.file_attributes()&(0x400|0x1000|0x00400000)==0,"候选文件在读取前变化")?;
    Ok((file,opened.len()))
}
pub(super) fn read_bounded(path:&Path,limit:u64)->Result<Vec<u8>>{
    let (mut file,size)=open_checked(path,limit)?;
    let mut bytes=Vec::with_capacity(size as usize);
    (&mut file).take(limit+1).read_to_end(&mut bytes)?;
    require(bytes.len() as u64==size,"候选文件读取不完整")?;
    Ok(bytes)
}
fn qa_root_name(s:&str)->bool{
    s.len()==13&&s.starts_with("fsru-")&&s[5..].bytes().all(|b|b.is_ascii_hexdigit())
}
fn account_name()->Result<String>{
    let mut name=[0u16;1024];let mut len=name.len() as u32;
    require(unsafe{GetUserNameExW(2,name.as_mut_ptr(),&mut len)}!=0&&len>0&&(len as usize)<name.len(),"无法确认本机账户身份")?;
    let n=name.iter().position(|&c|c==0).ok_or("Invalid account")?;
    Ok(String::from_utf16(&name[..n])?)
}
pub(super) fn qa_marker(root:&Path)->Result<Value>{
    let account=account_name()?;
    require(std::env::var("USERNAME").as_deref()==Ok("FileSearchQA")&&
        account.split_once('\\').is_some_and(|(d,u)|!d.is_empty()&&u.eq_ignore_ascii_case("FileSearchQA")),"仅允许专用 QA 客机")?;
    require(root.is_absolute()&&root.file_name().and_then(|s|s.to_str()).is_some_and(qa_root_name)&&plain(root)?.is_dir(),"Invalid owned root")?;
    let canonical=root.canonicalize()?;
    let local=PathBuf::from(std::env::var_os("LOCALAPPDATA").ok_or("Missing LocalAppData")?).canonicalize()?;
    require(canonical.parent()==Some(local.as_path())&&canonical.file_name()==root.file_name(),"Invalid owned root")?;
    let bytes=read_bounded(&root.join("owned-ui.json"),1024*1024)?;
    let marker:Value=serde_json::from_slice(&bytes)?;
    require(marker["kind"]=="SearchToolNativeDesktopQa"&&marker["root"]==root.to_str().ok_or("Invalid root")?,"Fixture marker differs")?;
    Ok(marker)
}
fn inventory(root:&Path,dir:&Path,depth:usize,found:&mut BTreeSet<String>)->Result<()>{
    require(depth<=24,"候选目录过深")?;
    for e in fs::read_dir(dir)?{
        let p=e?.path();let m=plain(&p)?;
        if m.is_dir(){inventory(root,&p,depth+1,found)?;}
        else{
            require(m.is_file(),"候选包含非普通文件")?;
            let name=p.strip_prefix(root)?.to_str().ok_or("Invalid package name")?.replace('\\',"/");
            require(safe_relative(&name)&&found.len()<2000&&found.insert(name),"候选文件名无效")?;
        }
    }Ok(())
}
pub(super) fn verify(root:&Path,marker:&Value)->Result<PathBuf>{
    let package=root.join("headless");
    require(plain(&package)?.is_dir(),"候选包目录缺失")?;
    let entry=package.join("SearchTool.exe");
    require(std::env::current_exe()?.canonicalize()?==entry.canonicalize()?,"候选入口身份不一致")?;
    verify_tree(&package,field(marker,"packageManifestSha256")?,true)
}
pub(super) fn verify_tree(package:&Path,expected:&str,with_qa_desktop:bool)->Result<PathBuf>{
    require(plain(package)?.is_dir(),"候选包目录缺失")?;
    let manifest=package.join("file-manifest.json");
    let bytes=read_bounded(&manifest,1024*1024)?;
    require(hex(expected)&&sha256(bytes.as_slice(),bytes.len() as u64)?.eq_ignore_ascii_case(expected),"候选清单摘要不一致")?;
    let content=bytes.strip_prefix(&[239,187,191]).unwrap_or(&bytes);
    let entries:Vec<Value>=serde_json::from_slice(content)?;
    require(!entries.is_empty()&&entries.len()<=2000,"候选清单文件数无效")?;
    let mut found=BTreeSet::new();inventory(package,package,0,&mut found)?;
    require(found.remove("file-manifest.json")&&found.len()==entries.len(),"候选文件集合不一致")?;
    let mut total=0u64;let mut names=BTreeSet::new();
    for row in entries{
        require(row.as_object().is_some_and(|o|o.len()==3),"候选清单字段无效")?;
        let path=field(&row,"path")?.replace('\\',"/");
        let digest=field(&row,"sha256")?;
        let size=row["bytes"].as_u64().ok_or("Invalid package length")?;
        total=total.checked_add(size).ok_or("Package size overflow")?;
        require(safe_relative(&path)&&hex(digest)&&size<=256*1024*1024&&total<=512*1024*1024&&
            found.remove(&path)&&names.insert(path.to_lowercase()),"候选文件清单不一致")?;
        let (file,actual)=open_checked(&package.join(&path),size)?;
        require(actual==size&&sha256(file,size)?.eq_ignore_ascii_case(digest),"候选文件校验失败")?;
    }
    for name in &names{
        let mut path=name.as_str();
        while let Some((parent,_))=path.rsplit_once('/'){
            require(!names.contains(parent),"候选清单文件与目录冲突")?;path=parent;
        }
    }
    let worker="core/reader/text-worker/";
    let native=names.contains(&format!("{worker}native-worker.v1"));
    let managed=["search.readworker.dll","search.readworker.deps.json","search.readworker.runtimeconfig.json","search.contracts.dll"]
        .iter().all(|name|names.contains(&format!("{worker}{name}")));
    require(found.is_empty()&&(!with_qa_desktop||names.contains("searchtool.exe"))&&names.contains("core/search.corehost.exe")&&
        (native||(!with_qa_desktop&&managed&&names.contains(&format!("{worker}search.readworker.exe"))))&&
        !names.iter().any(|n|n.contains("/microsoft.windowsdesktop.app/")||n.ends_with("/search.desktop.dll")||n.ends_with("/search.bundle.dll")),
        "候选运行时或入口不符合无WPF布局")?;
    let runtime=package.join("core/reader/runtime");
    require(plain(&runtime)?.is_dir()&&runtime.join("shared/Microsoft.NETCore.App").is_dir(),"私有后台运行时缺失")?;
    Ok(runtime)
}
fn endpoint_identity(directory:&str,account:&str,session:u32)->Result<String>{
    require(!directory.is_empty()&&account.split_once('\\').is_some_and(|(d,u)|!d.is_empty()&&!u.is_empty()&&!u.contains('\\')),"本机端点身份无效")?;
    let identity=format!("{directory}|{account}|{session}|core");
    let digest=sha256(identity.as_bytes(),identity.len() as u64)?;
    Ok(format!("FileSearch-{}",&digest[..32]))
}
pub(super) fn endpoint(data:&Path)->Result<String>{
    require(plain(data)?.is_dir(),"数据目录无效")?;
    let canonical=data.canonicalize()?;
    let path=canonical.to_str().ok_or("数据目录编码无效")?;
    let directory=path.strip_prefix(r"\\?\").unwrap_or(path);
    require(directory.as_bytes().get(1..3)==Some(b":\\")&&!directory.ends_with('\\'),"不是本机普通数据目录")?;
    let account=account_name()?;
    let mut session=0;require(unsafe{ProcessIdToSessionId(std::process::id(),&mut session)}!=0,"无法确认本机会话")?;
    endpoint_identity(directory,&account,session)
}
#[cfg(test)]mod tests{
    use super::*;
    #[test]fn package_relative_paths_and_sha(){
        assert!(safe_relative("core/reader/runtime/a.dll"));
        for p in ["","/x","../x","core//x","core/./x","C:/x","core\\x","x.","x ","NUL","x/COM¹.txt","x/LPT2","aux.log","CONIN$","a/COM1 .txt","a/?.dll","x/\u{7f}"]{assert!(!safe_relative(p),"{p}");}
        for p in ["core/reader/a.dll","core/中文/a.b","core/COM10.txt"]{assert!(safe_relative(p),"{p}");}
        assert_eq!(sha256(&b"abc"[..],3).unwrap(),"BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD");
        assert!(sha256(&b"abc"[..],2).is_err());assert!(sha256(&b"abc"[..],4).is_err());
    }
    #[test]fn fixture_root_identity_is_bounded(){
        assert!(qa_root_name("fsru-a1b2c3d4"));
        for s in ["fsru-","fsru-notowned","fsru-a1b2c3d4-x","fsru-zzzzzzzz","fsru-中文","FSRU-a1b2c3d4"]{assert!(!qa_root_name(s),"{s}");}
    }
    #[test]fn tree_verification_rejects_mutations_and_unknown_members(){
        // Static verification only. The dummy executable bytes below are
        // never executed. Keep the fixture in the existing D: build area.
        let base=std::env::var_os("CARGO_TARGET_DIR").map(PathBuf::from).unwrap_or_else(std::env::temp_dir);
        let nonce=std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos();
        let root=base.join(format!("fs-package-check-{}-{nonce}",std::process::id()));
        fs::create_dir(&root).unwrap();
        struct Fixture(PathBuf);
        impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
        let _fixture=Fixture(root.clone());
        let files=[
            ("SearchTool.exe",b"desktop".as_slice()),
            ("core/Search.CoreHost.exe",b"host".as_slice()),
            ("core/reader/text-worker/native-worker.v1",b"worker".as_slice()),
            ("core/reader/runtime/shared/Microsoft.NETCore.App/a.dll",b"runtime".as_slice()),
        ];
        let mut rows=Vec::new();
        for (name,data) in files{
            let path=root.join(name);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(&path,data).unwrap();
            rows.push(serde_json::json!({"path":name,"bytes":data.len(),"sha256":sha256(data,data.len() as u64).unwrap()}));
        }
        let manifest=root.join("file-manifest.json");
        let publish=|rows:&[Value]|{
            let bytes=serde_json::to_vec(rows).unwrap();
            fs::write(&manifest,&bytes).unwrap();
            sha256(bytes.as_slice(),bytes.len() as u64).unwrap()
        };
        let expected=publish(&rows);
        let runtime=root.join("core/reader/runtime");
        assert_eq!(verify_tree(&root,&expected,true).unwrap(),runtime);
        assert!(verify_tree(&root,&"0".repeat(64),true).is_err());
        // Same length modification must be caught by the digest.
        let host=root.join("core/Search.CoreHost.exe");
        fs::write(&host,b"xxxx").unwrap();
        assert!(verify_tree(&root,&expected,true).is_err());
        fs::write(&host,b"host").unwrap();
        let extra=root.join("core/unknown.dll");
        fs::write(&extra,b"extra").unwrap();
        assert!(verify_tree(&root,&expected,true).is_err());
        fs::remove_file(&extra).unwrap();
        let mut bad=rows.clone();bad[0]["extra"]=serde_json::json!(true);
        assert!(verify_tree(&root,&publish(&bad),true).is_err());
        bad=rows.clone();bad[0]["path"]=serde_json::json!("core/NUL");
        assert!(verify_tree(&root,&publish(&bad),true).is_err());
        bad=rows.clone();bad[0]["bytes"]=serde_json::json!(8);
        assert!(verify_tree(&root,&publish(&bad),true).is_err());
        fs::write(&manifest,vec![b' ';1024*1024+1]).unwrap();
        assert!(verify_tree(&root,&expected,true).is_err());
        assert_eq!(publish(&rows),expected);
        fs::remove_file(root.join("SearchTool.exe")).unwrap();
        let runtime_only=publish(&rows[1..]);
        assert_eq!(verify_tree(&root,&runtime_only,false).unwrap(),runtime);
        assert!(verify_tree(&root,&runtime_only,true).is_err());
        fs::write(root.join("SearchTool.exe"),b"desktop").unwrap();
        assert_eq!(publish(&rows),expected);
        assert_eq!(verify_tree(&root,&expected,true).unwrap(),runtime);
        fs::remove_file(root.join(files[2].0)).unwrap();
        let mut managed=vec![rows[1].clone(),rows[3].clone()];
        fs::remove_file(root.join("SearchTool.exe")).unwrap();
        for name in ["Search.ReadWorker.exe","Search.ReadWorker.dll","Search.ReadWorker.deps.json","Search.ReadWorker.runtimeconfig.json","Search.Contracts.dll"]{
            let path=format!("core/reader/text-worker/{name}");
            let data=name.as_bytes();
            fs::write(root.join(&path),data).unwrap();
            managed.push(serde_json::json!({"path":path,"bytes":data.len(),"sha256":sha256(data,data.len() as u64).unwrap()}));
        }
        assert_eq!(verify_tree(&root,&publish(&managed),false).unwrap(),runtime);
        fs::remove_file(root.join(managed.pop().unwrap()["path"].as_str().unwrap())).unwrap();
        assert!(verify_tree(&root,&publish(&managed),false).is_err());
    }
    #[test]fn endpoint_is_bound_to_directory_account_session(){
        let a=endpoint_identity(r"C:\QA\data",r"QA\User",1).unwrap();
        assert_eq!(a.len(),43);assert_eq!(a,endpoint_identity(r"C:\QA\data",r"QA\User",1).unwrap());
        assert_ne!(a,endpoint_identity(r"C:\QA\data",r"QA\User",2).unwrap());
        assert_ne!(a,endpoint_identity(r"C:\QA\Data",r"QA\User",1).unwrap());
        assert!(endpoint_identity(r"C:\QA\data","User",1).is_err());
    }
}
