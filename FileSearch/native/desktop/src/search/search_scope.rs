//! Confirmed search scope, independent of package and Host storage locations.
//! QA relative scopes and explicit ordinary-preview absolute scopes have
//! separate formats and admission policies. Neither silently expands.
use super::{package_entry::{plain,safe_relative},require,Result};
use serde_json::{json,Value};
use std::{collections::BTreeSet,fs::{self,OpenOptions},io::{self,Read,Write},path::{Component,Path,PathBuf,Prefix},
    time::{SystemTime,UNIX_EPOCH}};

const MAX_SETTINGS:u64=65536;
const MAX_ROOTS:usize=256;
const MAX_REQUEST_PATHS:usize=128*1024;
#[derive(Clone,Debug,PartialEq,Eq,serde::Serialize,serde::Deserialize)]
pub(super) struct Scope{relative:Vec<PathBuf>,pub(super) recursive:bool,absolute:bool}
impl Default for Scope{fn default()->Self{Self{relative:vec![PathBuf::new()],recursive:true,absolute:false}}}
#[derive(Clone,Debug)]
pub(super) enum Policy{Qa,Preview{protected:Vec<PathBuf>}}
#[derive(Clone,serde::Serialize,serde::Deserialize)]
pub(super) struct Confirmed{pub roots:Vec<PathBuf>,pub recursive:bool,pub excluded:Vec<PathBuf>}
impl Policy{
    pub(super) fn preview(&self)->bool{matches!(self,Self::Preview{..})}
    pub(super) fn check_local(&self,path:&Path)->Result<PathBuf>{
        require(local_absolute(path),"请输入完整本机目录")?;
        // The managed source contract rejects extended paths. Ordinary
        // preview supports normal drive spelling; the picker uses it.
        require(matches!(path.components().next(),Some(Component::Prefix(p)) if matches!(p.kind(),Prefix::Disk(_))),"请选择普通本机磁盘路径")?;
        let checked=super::profile_copy::checked_scan_directory(path)?;
        let Self::Preview{protected}=self else{return Err("普通预览范围未授权".into());};
        let canonical=checked.to_string_lossy().to_lowercase();
        for parent in protected{
            let base=parent.to_string_lossy().to_lowercase();
            require(!Path::new(&canonical).starts_with(Path::new(&base)),"不能直接查找软件数据或运行缓存目录")?;
        }
        Ok(checked)
    }
    pub(super) fn check_location(&self,path:&Path)->Result<PathBuf>{
        require(local_absolute(path)&&matches!(path.components().next(),Some(Component::Prefix(p)) if matches!(p.kind(),Prefix::Disk(_)))&&
            path.components().skip(2).all(|c|matches!(c,Component::Normal(n) if n.to_str().is_some_and(safe_relative))),"请选择普通本机文件或文件夹")?;
        let parent=self.check_local(path.parent().unwrap_or(path))?;
        let metadata=ordinary_location(path)?;
        if metadata.is_dir(){return self.check_local(path);}
        let canonical=path.canonicalize()?;
        require(canonical.to_str().and_then(|s|s.strip_prefix(r"\\?\")).is_some_and(|s|Path::new(s)==path),
            "请选择原文件位置，不使用路径别名")?;
        Ok(parent.join(path.file_name().ok_or("无效的查找文件名")?))
    }
    pub(super) fn excluded(&self)->Result<Vec<PathBuf>>{
        match self{
            Self::Qa=>Ok(vec![]),
            Self::Preview{protected}=>{
                for path in protected{super::profile_copy::DirectoryBinding::open(path)?;}
                Ok(protected.clone())
            }
        }
    }
}
pub(super) fn local_absolute(p:&Path)->bool{
    matches!(p.components().next(),Some(Component::Prefix(prefix)) if matches!(prefix.kind(),Prefix::Disk(_)|Prefix::VerbatimDisk(_)))&&
        p.is_absolute()&&!p.components().any(|c|matches!(c,Component::ParentDir))
}
fn relative(p:&Path)->bool{
    p.components().all(|c|match c{Component::Normal(s)=>s.to_str().is_some_and(|s|!s.contains([':', '\0','\r','\n'])&&!s.ends_with(['.',' '])),_=>false})
}
fn units(s:&str)->bool{s.encode_utf16().count()<=32760&&!s.contains(['\0','\r','\n'])}
fn settings(data:&Path)->PathBuf{data.join("native-scope.json")}
fn ordinary_dir(p:&Path)->Result<()>{require(plain(p)?.is_dir(),"查找位置必须是普通目录")}
fn ordinary_location(path:&Path)->Result<fs::Metadata>{
    use std::os::windows::fs::MetadataExt;
    let info=plain(path)?;
    require((info.is_file()||info.is_dir())&&info.file_attributes()&(0x1000|0x00400000)==0,
        "请选择本机可用的普通文件或文件夹")?;
    Ok(info)
}
fn parse_relative(s:&str)->Result<PathBuf>{
    let p=PathBuf::from(s);require(units(s)&&relative(&p),"范围设置目录无效")?;Ok(p)
}
pub(super) fn draft_text(paths:&[PathBuf])->String{
    paths.iter().map(|p|p.to_string_lossy()).collect::<Vec<_>>().join("\n")
}
pub(super) fn from_scan_draft(
    root: &Path, input: &str, recursive: bool, policy: &Policy, peer: &mut super::Peer,
) -> Result<Scope> {
    resolve_scan_draft(root, input, recursive, policy, |command, payload| peer.call(command, payload))
}

pub(super) fn resolve_scan_draft(
    root: &Path, input: &str, recursive: bool, policy: &Policy, call: impl FnOnce(&str, Value) -> Result<Value>,
) -> Result<Scope> {
    if !input.lines().any(needs_location_expansion) {
        return Scope::from_input_for(root, input, recursive, policy);
    }
    let location = location_spelling(input, "")?;
    let request = json!({"includeSubfolders": recursive});
    let definition = json!({"enabled": false, "sources": []});
    let payload = super::history_tasks::location_payload(&request, &definition, &location, root, policy)?;
    let mut resolved = call("resolveDesktopConditionLocations", payload)?;
    let roots: Vec<PathBuf> = serde_json::from_value(resolved["roots"].take())?;
    Scope::from_input_for(root, &draft_text(&roots), recursive, policy)
}

pub(super) fn location_spelling(input: &str, excluded: &str) -> Result<Value> {
    fn literals(text: &str) -> BTreeSet<&str> {
        text.lines().filter(|line| !line.trim().is_empty() && !needs_location_expansion(line)).collect()
    }
    validate_location_text(input)?;
    validate_location_text(excluded)?;
    Ok(json!({"rootsText": input, "excludedText": excluded, "literalRoots": literals(input), "literalExcluded": literals(excluded)}))
}

pub(super) fn validate_location_text(text: &str) -> Result<()> {
    require(text.len() <= MAX_REQUEST_PATHS && text.encode_utf16().count() <= 65_536, "目录列表过大")
}

pub(super) fn read_exclusions(peer: &mut super::Peer, root: &Path, policy: &Policy, draft: &str) -> Result<Vec<PathBuf>> {
    resolve_exclusions(root, policy, draft, |command, payload| peer.call(command, payload))
}

pub(super) fn resolve_exclusions(
    root: &Path, policy: &Policy, draft: &str, call: impl FnOnce(&str, Value) -> Result<Value>,
) -> Result<Vec<PathBuf>> {
    if draft.trim().is_empty() { return Ok(Vec::new()); }
    let mut payload = super::history_tasks::location_authority(root, policy)?;
    payload["location"] = location_spelling("", draft)?;
    let mut result = call("previewDesktopLocationExpression", payload)?;
    Ok(serde_json::from_value(result["excluded"].take())?)
}

impl Confirmed {
    pub(super) fn add_exclusions(&mut self, paths: Vec<PathBuf>) -> Result<()> {
        for path in paths {
            if !self.excluded.iter().any(|item| item.as_os_str().eq_ignore_ascii_case(path.as_os_str())) {
                self.excluded.push(path);
            }
        }
        require(self.excluded.len() <= MAX_ROOTS, "排除位置数量超过限制。")
    }
}

fn needs_location_expansion(line: &str) -> bool {
    let text = line.trim();
    text.starts_with("$(") || text.starts_with('"') || (text.starts_with('%') && text.ends_with('%'))
}

#[cfg(test)]
#[test]
fn adding_locations_preserves_spelling_and_enforces_the_draft_limit() -> Result<()> {
    let original = "$(DesktopFolder)\r\n\"C:\\test\\one.txt\"";
    let next = append_locations(original, &[
        "$(desktopfolder)".into(), "C:\\TEST\\one.txt".into(), "C:\\test\\two.txt".into(),
    ])?;
    assert_eq!(next, format!("{original}\nC:\\test\\two.txt"));
    assert!(needs_location_expansion("  $(Profile) "));
    assert!(needs_location_expansion("\"C:\\%LITERAL%\\one.txt\""));
    assert!(!needs_location_expansion("C:\\%LITERAL%\\one.txt"));
    let full = (0..MAX_ROOTS).map(|i| format!("C:\\fixture\\{i}\n")).collect::<String>();
    assert!(append_locations(&full, &["C:\\fixture\\overflow".into()]).is_err());
    assert!(append_locations(original, &["bad\nvalue".into()]).is_err());
    Ok(())
}

pub(super) fn append_locations(existing: &str, added: &[String]) -> Result<String> {
    let mut seen = existing.lines().map(|line| line.trim().trim_matches('"').to_lowercase())
        .collect::<BTreeSet<_>>();
    let mut draft = existing.to_owned();
    for path in added {
        require(!path.is_empty() && units(path), "所选位置包含无法识别的文字，请重新选择。")?;
        if !seen.insert(path.to_lowercase()) { continue; }
        if !draft.is_empty() && !draft.ends_with(['\r', '\n']) { draft.push('\n'); }
        draft.push_str(path);
    }
    require(draft.len() <= MAX_REQUEST_PATHS && draft.lines().filter(|line| !line.is_empty()).count() <= MAX_ROOTS,
        "最多添加256个扫描位置，请先移除部分位置。")?;
    Ok(draft)
}
pub(super) fn summary(paths:&[PathBuf])->String{
    if paths.len()==1{paths[0].display().to_string()}
    else{format!("{} 个位置 · {}",paths.len(),paths.first().map(|p|p.display().to_string()).unwrap_or_default())}
}

pub(super) fn drop_draft(existing:&str,paths:&[PathBuf])->Result<String>{
    require((1..=MAX_ROOTS).contains(&paths.len()),"最多拖入 256 个位置")?;
    let mut draft=existing.trim_end_matches(['\r','\n']).to_owned();
    for path in paths {
        let value=path.to_str().filter(|s|!s.is_empty()&&units(s)).ok_or("拖入位置编码或长度无效")?;
        if !draft.is_empty(){draft.push('\n');}
        draft.push_str(value);
        require(draft.len()<=MAX_REQUEST_PATHS,"拖入位置列表过大")?;
    }
    Ok(draft)
}

impl Scope{
    fn parse(bytes:&[u8])->Result<Self>{
        require(bytes.len() as u64<=MAX_SETTINGS,"范围设置过大")?;
        let v:Value=serde_json::from_slice(bytes)?;
        require(v.as_object().is_some_and(|o|o.len()==3),"范围设置格式不受支持")?;
        let absolute=v["version"]==3;
        let paths=match v["version"].as_u64(){
            Some(1)=>vec![parse_relative(v["relative"].as_str().ok_or("范围设置缺少目录")?)?],
            Some(2)=>{
                let list=v["roots"].as_array().ok_or("范围设置缺少目录列表")?;
                require((1..=MAX_ROOTS).contains(&list.len()),"范围设置目录数量无效")?;
                list.iter().map(|r|parse_relative(r.as_str().ok_or("范围设置目录无效")?)).collect::<Result<Vec<_>>>()?
            },
            Some(3)=>{
                let list=v["roots"].as_array().ok_or("范围设置缺少目录列表")?;
                require((1..=MAX_ROOTS).contains(&list.len()),"范围设置目录数量无效")?;
                list.iter().map(|r|{
                    let text=r.as_str().ok_or("范围设置目录无效")?;
                    let path=PathBuf::from(text);
                    require(units(text)&&local_absolute(&path),"预览范围目录无效")?;
                    Ok(path)
                }).collect::<Result<Vec<_>>>()?
            },
            _=>return Err("范围设置格式不受支持".into())
        };
        require(paths.iter().collect::<BTreeSet<_>>().len()==paths.len(),"范围设置含重复目录")?;
        let recursive=v["recursive"].as_bool().ok_or("范围设置缺少子目录选项")?;
        Ok(Self{relative:paths,recursive,absolute})
    }
    fn bytes(&self)->Result<Vec<u8>>{
        require((1..=MAX_ROOTS).contains(&self.relative.len()),"目录数量超出限制")?;
        let bytes=if self.absolute{
            serde_json::to_vec(&json!({"version":3,"roots":self.relative,"recursive":self.recursive}))?
        }else if self.relative.len()==1{
            serde_json::to_vec(&json!({"version":1,"relative":self.relative[0],"recursive":self.recursive}))?
        }else{serde_json::to_vec(&json!({"version":2,"roots":self.relative,"recursive":self.recursive}))?};
        require(bytes.len() as u64<=MAX_SETTINGS,"范围设置过大")?;
        Ok(bytes)
    }
    pub(super) fn checked(&self,root:&Path)->Result<Vec<PathBuf>>{
        require(!self.absolute,"QA范围不能使用普通预览绝对路径")?;
        let base=root.join("files");
        require((1..=MAX_ROOTS).contains(&self.relative.len()),"查找范围无效")?;
        ordinary_dir(root)?;ordinary_dir(&base)?;
        let canonical_base=base.canonicalize()?;
        let mut paths=Vec::with_capacity(self.relative.len());let mut seen=BTreeSet::new();
        for relative_path in &self.relative{
            require(relative(relative_path),"查找范围无效")?;
            let mut path=base.clone();
            let mut parts=relative_path.components().peekable();
            while let Some(part)=parts.next(){
                path.push(part.as_os_str());
                if parts.peek().is_some(){ordinary_dir(&path)?;}else{ordinary_location(&path)?;}
            }
            let canonical=path.canonicalize()?;
            require(canonical.starts_with(&canonical_base),"查找位置超出允许范围")?;
            require(path.to_str().is_some_and(units),"查找位置过长或编码无效")?;
            require(seen.insert(canonical),"范围设置含重复目录")?;
            paths.push(path);
        }
        require(serde_json::to_vec(&paths)?.len()<=MAX_REQUEST_PATHS,"目录列表过大")?;
        Ok(paths)
    }
    pub(super) fn confirmed(&self,root:&Path,policy:&Policy)->Result<Confirmed>{
        require(self.absolute==policy.preview(),"查找范围格式与运行模式不一致")?;
        let roots=if self.absolute{
            require((1..=MAX_ROOTS).contains(&self.relative.len()),"查找范围无效")?;
            let mut paths=Vec::new();let mut seen=BTreeSet::new();
            for path in &self.relative{
                let path=policy.check_location(path)?;
                require(seen.insert(path.to_string_lossy().to_lowercase()),"范围设置含重复目录")?;
                paths.push(path);
            }
            paths
        }else{self.checked(root)?};
        let excluded=policy.excluded()?;
        require(serde_json::to_vec(&(&roots,&excluded))?.len()<=MAX_REQUEST_PATHS,"目录列表过大")?;
        Ok(Confirmed{roots,recursive:self.recursive,excluded})
    }
    pub(super) fn from_input(root:&Path,input:&str,recursive:bool)->Result<Self>{
        require(input.len()<=MAX_REQUEST_PATHS,"目录列表过大")?;
        let lines=input.lines().filter(|s|!s.is_empty()).collect::<Vec<_>>();
        require((1..=MAX_ROOTS).contains(&lines.len()),"请输入1至256个目录，每行一个")?;
        let base=root.join("files");ordinary_dir(&base)?;
        let canonical_base=base.canonicalize()?;
        // Check the spelling actually supplied by the user before following
        // canonical paths; an alias/junction to an allowed location is not
        // an authorization to traverse an otherwise unowned directory.
        let mut paths=Vec::new();let mut seen=BTreeSet::new();
        for line in lines{
            let p=Path::new(line);
            require(units(line)&&local_absolute(p)&&p.components().skip(2).all(|c|
                matches!(c,Component::Normal(n) if n.to_str().is_some_and(safe_relative))),"请输入本机完整文件或目录路径")?;
            require(p.to_str().is_some_and(|s|Path::new(&s.to_lowercase()).starts_with(Path::new(&base.to_string_lossy().to_lowercase()))),
                "当前开发版只允许专用测试文件目录及其子目录")?;
            let metadata=ordinary_location(p)?;
            let mut cursor=if metadata.is_dir(){p}else{p.parent().ok_or("查找文件缺少所在目录")?};
            loop{
                ordinary_dir(cursor)?;
                if cursor.canonicalize()?==canonical_base{break;}
                cursor=cursor.parent().ok_or("当前开发版只允许独立测试文件目录及其子目录")?;
            }
            let canonical=p.canonicalize()?;
            let path=canonical.strip_prefix(&canonical_base)?.to_owned();
            if seen.insert(canonical){paths.push(path);}
        }
        let scope=Self{relative:paths,recursive,absolute:false};
        scope.checked(root)?;
        Ok(scope)
    }
    pub(super) fn from_input_for(root:&Path,input:&str,recursive:bool,policy:&Policy)->Result<Self>{
        if !policy.preview(){return Self::from_input(root,input,recursive);}
        require(input.len()<=MAX_REQUEST_PATHS,"目录列表过大")?;
        let lines=input.lines().filter(|s|!s.is_empty()).collect::<Vec<_>>();
        require((1..=MAX_ROOTS).contains(&lines.len()),"请输入1至256个目录，每行一个")?;
        let mut paths=Vec::new();let mut seen=BTreeSet::new();
        for line in lines{
            require(units(line),"查找位置文字无效")?;
            let path=policy.check_location(Path::new(line))?;
            if seen.insert(path.to_string_lossy().to_lowercase()){paths.push(path);}
        }
        let scope=Self{relative:paths,recursive,absolute:true};
        scope.confirmed(root,policy)?;
        scope.bytes()?;
        Ok(scope)
    }
    pub(super) fn load(root:&Path,data:&Path)->Result<Self>{
        Self::load_for(root,data,&Policy::Qa)?.ok_or_else(||"范围设置缺失".into())
    }
    pub(super) fn load_for(root:&Path,data:&Path,policy:&Policy)->Result<Option<Self>>{
        ordinary_dir(data)?;
        let path=settings(data);
        let scope=match fs::symlink_metadata(&path){
            Err(e) if e.kind()==io::ErrorKind::NotFound=>{
                if policy.preview(){return Ok(None);}
                Self::default()
            },
            Err(e)=>return Err(e.into()),
            Ok(_)=>{
                let m=plain(&path)?;
                require(m.is_file()&&m.len()<=MAX_SETTINGS,"范围设置文件无效")?;
                let mut bytes=Vec::new();
                fs::File::open(path)?.take(MAX_SETTINGS+1).read_to_end(&mut bytes)?;
                Self::parse(&bytes)?
            }
        };
        scope.confirmed(root,policy)?;Ok(Some(scope))
    }
    pub(super) fn save(&self,root:&Path,data:&Path)->Result<()>{
        self.save_for(root,data,&Policy::Qa)
    }
    pub(super) fn save_for(&self,root:&Path,data:&Path,policy:&Policy)->Result<()>{
        self.confirmed(root,policy)?;
        let folder=data;ordinary_dir(folder)?;
        let target=settings(data);
        match fs::symlink_metadata(&target){
            Ok(_)=>require(plain(&target)?.is_file(),"范围设置目标不是普通文件")?,
            Err(e) if e.kind()==io::ErrorKind::NotFound=>{},
            Err(e)=>return Err(e.into())
        }
        let bytes=self.bytes()?;
        let stamp=SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
        let temporary=folder.join(format!("native-scope-{}-{stamp}.tmp",std::process::id()));
        let mut f=OpenOptions::new().write(true).create_new(true).open(&temporary)?;
        f.write_all(&bytes)?;f.sync_all()?;drop(f);
        // On Windows std::fs::rename replaces an existing regular file.
        // Never truncate the prior settings or remove unknown temporary files.
        fs::rename(&temporary,&target)?;
        Ok(())
    }
}

#[cfg(test)]mod tests{
    use super::*;
    #[test]fn scope_settings_are_versioned_and_bounded(){
        let scope=Scope{relative:vec![PathBuf::from(r"中文 空格\nested")],recursive:false,absolute:false};
        assert_eq!(Scope::parse(&scope.bytes().unwrap()).unwrap(),scope);
        assert_eq!(Scope::parse(&Scope::default().bytes().unwrap()).unwrap(),Scope::default());
        for value in [
            json!({"version":2,"relative":"","recursive":true}),
            json!({"version":1,"relative":"../other","recursive":true}),
            json!({"version":1,"relative":"C:/other","recursive":true}),
            json!({"version":1,"relative":"folder:stream","recursive":true}),
            json!({"version":1,"relative":"folder. ","recursive":true}),
            json!({"version":1,"relative":"","recursive":"true"}),
            json!({"version":1,"relative":"","recursive":true,"extra":1}),
        ]{assert!(Scope::parse(&serde_json::to_vec(&value).unwrap()).is_err(),"{value}");}
        assert!(Scope::parse(&vec![b' ';65537]).is_err());
    }
    #[test]fn preview_scope_requires_explicit_selection_and_preserves_exclusions(){
        let base=PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").expect("isolated target"));
        let root=base.join(format!("fs-preview-scope-{}-{}",std::process::id(),
            SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()));
        fs::create_dir(&root).unwrap();
        struct Fixture(PathBuf);
        impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
        let _fixture=Fixture(root.clone());
        let data=root.join("data");let cache=root.join("cache");let docs=root.join("中文资料");
        for path in [&data,&cache,&docs]{fs::create_dir(path).unwrap();}
        let policy=Policy::Preview{protected:vec![data.clone(),cache.clone()]};
        assert!(Scope::load_for(&root,&data,&policy).unwrap().is_none());
        assert!(Scope::from_input_for(&root,"",true,&policy).is_err());
        assert!(Scope::from_input_for(&root,data.to_str().unwrap(),true,&policy).is_err());
        let input=format!("{}\n{}\n{}",root.display(),docs.display(),docs.display());
        let scope=Scope::from_input_for(&root,&input,true,&policy).unwrap();
        let confirmed=scope.confirmed(&root,&policy).unwrap();
        assert_eq!(confirmed.roots,vec![root.clone(),docs.clone()]);
        assert_eq!(confirmed.excluded,vec![data.clone(),cache.clone()]);
        assert!(scope.checked(&root).is_err());
        scope.save_for(&root,&data,&policy).unwrap();
        assert_eq!(Scope::load_for(&root,&data,&policy).unwrap(),Some(scope));
        assert!(Scope::load(&root,&data).is_err());
        fs::rename(&docs,root.join("retained")).unwrap();
        assert!(Scope::load_for(&root,&data,&policy).is_err());
    }
    #[test]fn multiple_roots_keep_order_and_nested_choices(){
        let old=json!({"version":1,"relative":"child","recursive":false});
        let single=Scope::parse(&serde_json::to_vec(&old).unwrap()).unwrap();
        assert_eq!(serde_json::from_slice::<Value>(&single.bytes().unwrap()).unwrap(),old);
        let multi=json!({"version":2,"roots":["child","child/deep","sibling"],"recursive":true});
        let scope=Scope::parse(&serde_json::to_vec(&multi).unwrap()).unwrap();
        assert_eq!(Scope::parse(&scope.bytes().unwrap()).unwrap(),scope);
        assert_eq!(scope.relative[1],PathBuf::from("child/deep"));
        for roots in [json!([]),json!(["a","a"]),json!(["a","../other"]),json!(vec!["x";257])]{
            assert!(Scope::parse(&serde_json::to_vec(&json!({"version":2,"roots":roots,"recursive":true})).unwrap()).is_err());
        }
    }
    #[test]fn mixed_locations_roundtrip_without_expanding_a_file(){
        let base=PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").expect("isolated target"));
        let root=base.join(format!("fs-scope-mixed-{}-{}",std::process::id(),
            SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()));
        let files=root.join("files");let folder=files.join("中文 目录");let data=root.join("data");
        fs::create_dir_all(&folder).unwrap();fs::create_dir(&data).unwrap();
        struct Fixture(PathBuf);
        impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
        let _fixture=Fixture(root.clone());
        let explicit=files.join("独立 文件.txt");let protected=data.join("outside.txt");
        fs::write(&explicit,b"selected").unwrap();fs::write(&protected,b"excluded").unwrap();
        let draft=drop_draft("",&[explicit.clone(),folder.clone(),explicit.clone()]).unwrap();
        for policy in [Policy::Qa,Policy::Preview{protected:vec![data.clone()]}] {
            let scope=Scope::from_input_for(&root,&draft,false,&policy).unwrap();
            assert_eq!(scope.confirmed(&root,&policy).unwrap().roots,[explicit.clone(),folder.clone()]);
            scope.save_for(&root,&data,&policy).unwrap();
            assert_eq!(Scope::load_for(&root,&data,&policy).unwrap(),Some(scope));
            let invalid=drop_draft(&draft,&[protected.clone()]).unwrap();
            assert!(Scope::from_input_for(&root,&invalid,false,&policy).is_err());
        }
        assert!(drop_draft("",&[PathBuf::from("C:\\bad\nlocation")]).is_err());
    }
    #[test]fn scope_input_is_local_absolute(){
        for p in [r"C:\ordinary\中文",r"\\?\C:\deep\folder"]{assert!(local_absolute(Path::new(p)));}
        for p in [r"C:relative",r"\rooted",r"\\server\share",r"\\.\C:\folder",r"C:\a\..\b","relative"]{
            assert!(!local_absolute(Path::new(p)),"{p}");
        }
    }
}
