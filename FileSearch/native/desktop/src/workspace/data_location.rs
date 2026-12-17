//! Isolated data-space selection. The running Host always retains its
//! original data directory; a saved selection is only for the next launch.
//! Used by owned desktop profiles, including the bound production entry.
use super::{package_entry::plain,require,Result};
use serde_json::{json,Value};
use std::{fs::{self,File,OpenOptions},io::{self,Read,Write},path::{Path,PathBuf},
    os::windows::fs::{MetadataExt,OpenOptionsExt},time::{SystemTime,UNIX_EPOCH}};

const LIMIT:u64=4096;
const POINTER:&str="native-data-location.json";
const MARKER:&str="native-profile-owner.json";
#[path="migration_activation.rs"]
mod migration_activation;
pub(super) use migration_activation::Pending;
pub(super) fn session_lease(root:&Path)->Result<File>{
    ordinary_dir(root)?;
    let path=root.join("native-desktop-session.lock");
    match fs::symlink_metadata(&path){
        Ok(_)=>require(plain(&path)?.is_file(),"数据空间会话锁无效")?,
        Err(e) if e.kind()==io::ErrorKind::NotFound=>{},
        Err(e)=>return Err(e.into())
    }
    // Keep across the entire UI/Host lifetime. A second desktop must not
    // overwrite the root's selection or evidence while the first is alive.
    Ok(OpenOptions::new().read(true).write(true).create(true).truncate(false).share_mode(0).open(path)?)
}
#[derive(Clone,Debug,Default,PartialEq,Eq)]
pub(super) enum Selection{
    #[default]
    Original,
    Profile(String),
    External(String),
}
fn name_valid(s:&str)->bool{
    // Lower-case canonical ASCII spelling avoids Windows case aliases,
    // reserved device names, path separators and alternate streams.
    let bytes=s.as_bytes();
    (1..=48).contains(&bytes.len())&&bytes[0].is_ascii_lowercase()&&
        bytes.iter().all(|b|b.is_ascii_lowercase()||b.is_ascii_digit()||*b==b'-'||*b==b'_')&&
        !matches!(s,"data"|"con"|"prn"|"aux"|"nul")&&
        !(s.len()==4&&matches!(&s[..3],"com"|"lpt")&&bytes[3].is_ascii_digit())
}
fn ordinary_dir(path:&Path)->Result<()>{
    let m=plain(path)?;
    // Offline or recalled folders must not be adopted as a data location.
    require(m.is_dir()&&m.file_attributes()&(0x1000|0x00400000)==0,"数据位置必须是本机普通目录")
}
fn read_optional_bytes(path:&Path)->Result<Option<Vec<u8>>>{
    let m=match fs::symlink_metadata(path){
        Ok(_)=>plain(path)?,
        Err(e) if e.kind()==io::ErrorKind::NotFound=>return Ok(None),
        Err(e)=>return Err(e.into())
    };
    require(m.is_file()&&m.len()<=LIMIT&&m.file_attributes()&(0x1000|0x00400000)==0,"数据位置配置文件无效")?;
    let mut file=OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(path)?;
    let opened=file.metadata()?;
    require(opened.is_file()&&opened.file_attributes()&(0x400|0x1000|0x00400000)==0&&opened.len()==m.len(),"数据位置配置在读取前发生变化")?;
    let mut bytes=Vec::new();
    (&mut file).take(LIMIT+1).read_to_end(&mut bytes)?;
    require(bytes.len() as u64<=LIMIT,"数据位置配置文件过大")?;
    require(bytes.len() as u64==opened.len(),"数据位置配置读取不完整")?;
    Ok(Some(bytes))
}
fn read_optional(path:&Path)->Result<Option<Value>>{
    read_optional_bytes(path)?.map(|bytes|serde_json::from_slice(&bytes).map_err(Into::into)).transpose()
}
fn write_new_bytes(path:&Path,bytes:&[u8])->Result<()>{
    require(bytes.len() as u64<=LIMIT,"数据位置配置文件过大")?;
    let mut file=OpenOptions::new().write(true).create_new(true).share_mode(0).open(path)?;
    file.write_all(bytes)?;file.sync_all()?;Ok(())
}
fn write_new(path:&Path,value:&Value)->Result<()>{
    write_new_bytes(path,&serde_json::to_vec(value)?)
}
fn replace_pointer(root:&Path,value:&Value,expected:Option<Option<&[u8]>>)->Result<()>{
    ordinary_dir(root)?;
    let target=root.join(POINTER);
    match fs::symlink_metadata(&target){
        Ok(_)=>require(plain(&target)?.is_file(),"数据位置配置目标不是普通文件")?,
        Err(e) if e.kind()==io::ErrorKind::NotFound=>{},
        Err(e)=>return Err(e.into())
    }
    let stamp=SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
    let temporary=root.join(format!("native-data-{}-{stamp}.tmp",std::process::id()));
    write_new(&temporary,value)?;
    if let Some(expected)=expected{
        require(read_optional_bytes(&target)?.as_deref()==expected,"启动配置已变化，请重新检查")?;
    }
    super::profile_copy::publish_move(&temporary,&target,true)?;
    Ok(())
}
fn owner(root:&Path,name:&str)->Result<Value>{
    let canonical=root.canonicalize()?;
    let path=canonical.to_str().ok_or("数据空间归属路径编码无效")?;
    Ok(json!({"version":1,"kind":"SearchToolNativeProfileQa","root":path,"name":name}))
}
const EXTERNAL:&str="native-external-parent.json";
struct ExternalParent{
    directory:super::profile_copy::DirectoryBinding,
    record:Value,
}
impl ExternalParent{
    fn digest(&self,child:&super::profile_copy::DirectoryBinding)->Result<String>{
        require(child.path.parent()==Some(self.directory.path.as_path()),"外部空间父目录已变化")?;
        let bytes=serde_json::to_vec(&json!({"parent":self.record,"space":child.identity()}))?;
        super::package_entry::sha256(bytes.as_slice(),bytes.len() as u64)
    }
}
fn external_record(root:&Path,directory:&super::profile_copy::DirectoryBinding)->Result<Value>{
    let canonical=root.canonicalize()?;
    let parent=directory.path.canonicalize()?;
    require(!parent.starts_with(&canonical)&&!canonical.starts_with(&parent)&&directory.path.parent().is_some(),
        "外部数据位置不能与当前工作根重叠")?;
    Ok(json!({"version":1,"kind":"SearchToolExternalParentQa","root":canonical,"parent":directory.path,"identity":directory.identity()}))
}
fn external_parent(root:&Path)->Result<ExternalParent>{
    let record=read_optional(&root.join(EXTERNAL))?.ok_or("没有已授权的外部数据位置")?;
    let path=PathBuf::from(record["parent"].as_str().ok_or("外部位置授权无效")?);
    let directory=super::profile_copy::DirectoryBinding::open(&path)?;
    require(record==external_record(root,&directory)?,"外部数据位置身份已变化")?;
    require(read_optional(&directory.path.join(EXTERNAL))?==Some(record.clone()),"外部数据位置归属无法确认")?;
    Ok(ExternalParent{directory,record})
}
pub(super) fn external_parent_display(root:&Path)->Option<String>{
    external_parent(root).ok().map(|p|p.directory.path.display().to_string())
}
struct TargetParent{
    path:PathBuf,
    external:Option<ExternalParent>,
}
impl TargetParent{
    fn owner(&self,root:&Path,name:&str)->Result<Value>{
        if let Some(external)=&self.external{
            Ok(json!({"version":2,"kind":"SearchToolNativeProfileQa","binding":external.record,"name":name}))
        }else{owner(root,name)}
    }
    fn same(&self,other:&Self)->bool{
        self.path==other.path&&self.external.as_ref().map(|p|&p.record)==other.external.as_ref().map(|p|&p.record)
    }
}
impl Selection{
    pub(super) fn from_input(input:&str)->Result<Self>{
        if input=="data"{return Ok(Self::Original);}
        if let Some(name)=input.strip_prefix("external:"){
            require(name_valid(name),"外部数据空间名称无效")?;
            return Ok(Self::External(input.to_owned()));
        }
        require(name_valid(input),"请输入 data 或 1 至 48 位小写字母开头的英文、数字、下划线或短横线名称")?;
        Ok(Self::Profile(input.to_owned()))
    }
    pub(super) fn label(&self)->&str{
        match self{Self::Original=>"data",Self::Profile(name)|Self::External(name)=>name}
    }
    fn value(&self)->Value{json!({"version":if matches!(self,Self::External(_)){2}else{1},"selection":self.label()})}
    fn pointer_value(&self,external:Option<&ExternalParent>,child:Option<&super::profile_copy::DirectoryBinding>)->Result<Value>{
        let mut value=self.value();
        if matches!(self,Self::External(_)){
            let parent=external.ok_or("外部位置授权缺失")?;
            let child=child.ok_or("外部空间身份缺失")?;
            require(child.path==parent.directory.path.join(self.name()?),"外部空间名称已变化")?;
            value["bindingSha256"]=json!(parent.digest(child)?);
        }
        Ok(value)
    }
    fn parse(value:&Value)->Result<Self>{
        let selection=Self::from_input(value["selection"].as_str().ok_or("数据位置配置缺少选择")?)?;
        let external=matches!(selection,Self::External(_));
        require(value.as_object().is_some_and(|o|o.len()==if external{3}else{2}),"数据位置配置字段无效")?;
        require(value["version"]==selection.value()["version"],"数据位置配置版本无效")?;
        if external{
            require(value["bindingSha256"].as_str().is_some_and(super::package_entry::hex),"外部位置绑定无效")?;
        }
        Ok(selection)
    }
    fn parse_at_root(root:&Path,value:&Value)->Result<Self>{
        let selection=Self::parse(value)?;
        if matches!(selection,Self::External(_)){
            let parent=external_parent(root)?;
            let child=selection.external_lease(root)?.ok_or("外部空间身份缺失")?;
            require(value["bindingSha256"]==parent.digest(&child)?,"外部位置授权与启动配置不一致")?;
        }
        Ok(selection)
    }
    fn name(&self)->Result<&str>{
        let name=match self{
            Self::Original=>return Err("复制需要新的独立数据空间名称".into()),
            Self::Profile(name)=>name.as_str(),
            Self::External(label)=>label.strip_prefix("external:").ok_or("外部数据空间名称无效")?,
        };
        require(name_valid(name),"数据空间名称无效")?;Ok(name)
    }
    fn parent(&self,root:&Path,create:bool)->Result<TargetParent>{
        self.name()?;
        if matches!(self,Self::External(_)){
            let external=external_parent(root)?;
            return Ok(TargetParent{path:external.directory.path.clone(),external:Some(external)});
        }
        let parent=root.join("profiles");
        if create{
            match fs::create_dir(&parent){
                Ok(())=>{},
                Err(e) if e.kind()==io::ErrorKind::AlreadyExists=>{},
                Err(e)=>return Err(e.into())
            }
        }
        match fs::symlink_metadata(&parent){
            Ok(_)=>{
                ordinary_dir(&parent)?;
                require(parent.canonicalize()?.parent()==Some(root.canonicalize()?.as_path()),"数据空间父目录无效")?;
            },
            Err(e) if !create&&e.kind()==io::ErrorKind::NotFound=>{},
            Err(e)=>return Err(e.into())
        }
        Ok(TargetParent{path:parent,external:None})
    }
    pub(super) fn checked(&self,root:&Path)->Result<PathBuf>{
        ordinary_dir(root)?;
        let path=match self{
            Self::Original=>root.join("data"),
            Self::Profile(_)|Self::External(_)=>{
                let name=self.name()?;
                let parent=self.parent(root,false)?;ordinary_dir(&parent.path)?;
                let path=parent.path.join(name);ordinary_dir(&path)?;
                require(path.canonicalize()?.parent()==Some(parent.path.canonicalize()?.as_path()),"数据空间位置超出允许范围")?;
                require(read_optional(&path.join(MARKER))?==Some(parent.owner(root,name)?),"无法确认已有数据空间归属；不会自动采用")?;
                path
            }
        };
        ordinary_dir(&path)?;
        let canonical=path.canonicalize()?;
        require((matches!(self,Self::External(_))||canonical.starts_with(root.canonicalize()?))&&canonical.to_str().is_some(),"数据位置编码或归属无效")?;
        Ok(path)
    }
    pub(super) fn external_lease(&self,root:&Path)->Result<Option<super::profile_copy::DirectoryBinding>>{
        if !matches!(self,Self::External(_)){return Ok(None);}
        let path=self.checked(root)?;
        let lease=super::profile_copy::DirectoryBinding::open(&path)?;
        require(self.checked(root)?==path,"外部数据位置已变化")?;
        Ok(Some(lease))
    }
    pub(super) fn load(root:&Path)->Result<Self>{
        ordinary_dir(root)?;
        let result=match read_optional(&root.join(POINTER))?{
            Some(v)=>Self::parse_at_root(root,&v)?,
            None=>Self::Original
        };
        result.checked(root)?;Ok(result)
    }
    pub(super) fn select(&self,root:&Path)->Result<PathBuf>{
        ordinary_dir(root)?;
        require(read_optional(&root.join(POINTER))?.is_none_or(|v|v["version"]!=3),"请先完成未决的数据迁移")?;
        let prepared=if !matches!(self,Self::Original){
            let name=self.name()?;
            let parent=self.parent(root,true)?;
            let path=parent.path.join(name);
            match fs::create_dir(&path){
                Ok(())=>{
                    ordinary_dir(&path)?;
                    write_new(&path.join(MARKER),&parent.owner(root,name)?)?;
                },
                Err(e) if e.kind()==io::ErrorKind::AlreadyExists=>{},
                Err(e)=>return Err(e.into())
            }
            Some(parent)
        }else{None};
        let path=self.checked(root)?;
        let _external=self.external_lease(root)?;
        if let Some(prepared)=prepared.as_ref(){
            require(prepared.same(&self.parent(root,false)?),"数据位置授权已变化")?;
        }
        let pointer=self.pointer_value(prepared.as_ref().and_then(|p|p.external.as_ref()),_external.as_ref())?;
        replace_pointer(root,&pointer,None)?;
        Ok(path)
    }
}

// Recovery never adopts a directory from the corrupt pointer. Only choices
// independently checked against the owned fixture are presented and accepted.
// The caller holds the same session lease as a normal desktop launch.
pub(super) struct Recovery{original:Vec<u8>,choices:Vec<(Selection,PathBuf)>,external:Option<ExternalParent>,external_choices:std::collections::BTreeMap<String,Value>}
impl Recovery{
    pub(super) fn inspect(root:&Path)->Result<Self>{
        ordinary_dir(root)?;
        let bytes=read_optional_bytes(&root.join(POINTER))?.ok_or("启动配置不存在，不能备份修复")?;
        require(!serde_json::from_slice::<Value>(&bytes).is_ok_and(|v|v["version"]==3),"未决迁移必须使用专用恢复流程，保留两套数据")?;
        let currently_valid=serde_json::from_slice::<Value>(&bytes).ok().and_then(|v|Selection::parse_at_root(root,&v).ok())
            .is_some_and(|selection|selection.checked(root).is_ok());
        require(!currently_valid,"启动配置已恢复有效，请重新打开软件")?;
        let mut choices=Vec::new();
        if let Ok(path)=Selection::Original.checked(root){choices.push((Selection::Original,path));}
        let profiles=root.join("profiles");
        match fs::symlink_metadata(&profiles){
            Err(e) if e.kind()==io::ErrorKind::NotFound=>{},
            Ok(_) if ordinary_dir(&profiles).is_ok()=>{
                let mut names=Vec::new();
                for entry in fs::read_dir(&profiles)?.take(257){
                    let entry=entry?;
                    names.push(entry.file_name());
                }
                require(names.len()<=256,"数据空间数量超过恢复列表限制")?;
                names.sort();
                for name in names{
                    let Some(name)=name.to_str().filter(|s|name_valid(s)) else{continue;};
                    let selection=Selection::Profile(name.into());
                    if let Ok(path)=selection.checked(root){choices.push((selection,path));}
                }
            },
            // The original data space can still be offered when profiles
            // is unreadable or linked. Never enumerate that directory.
            _=>{}
        }
        let external=external_parent(root).ok();
        let mut external_choices=std::collections::BTreeMap::new();
        if let Some(parent)=&external{
            let mut names=Vec::new();
            for entry in fs::read_dir(&parent.directory.path)?.take(257){names.push(entry?.file_name());}
            require(names.len()<=256,"外部数据空间数量超过恢复列表限制")?;
            names.sort();
            for name in names{
                let Some(name)=name.to_str().filter(|s|name_valid(s))else{continue;};
                let selection=Selection::External(format!("external:{name}"));
                if let Ok(Some(child))=selection.external_lease(root){
                    external_choices.insert(selection.label().to_owned(),child.identity());
                    choices.push((selection,child.path.clone()));
                }
            }
        }
        require(!choices.is_empty(),"没有可确认的现有数据空间")?;
        Ok(Self{original:bytes,choices,external,external_choices})
    }
    pub(super) fn choices(&self)->&[(Selection,PathBuf)]{&self.choices}
    pub(super) fn repair(&self,root:&Path,label:&str)->Result<PathBuf>{
        let (selection,path)=self.choices.iter().find(|(s,_)|s.label()==label).ok_or("请先明确选择现有数据空间")?;
        if matches!(selection,Selection::External(_)){
            let parent=external_parent(root)?;
            require(self.external.as_ref().is_some_and(|p|p.record==parent.record),"外部数据位置授权已变化")?;
        }
        let _external=selection.external_lease(root)?;
        if let Some(child)=_external.as_ref(){
            require(self.external_choices.get(label)==Some(&child.identity()),"所选外部空间身份已变化")?;
        }
        require(selection.checked(root)?==*path,"所选数据空间已变化")?;
        let pointer=root.join(POINTER);
        require(read_optional_bytes(&pointer)?.as_deref()==Some(self.original.as_slice()),"启动配置已变化，请重新检查")?;
        let stamp=SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
        let backup=root.join(format!("native-data-recovery-{}-{stamp}.bak",std::process::id()));
        write_new_bytes(&backup,&self.original)?;
        require(read_optional_bytes(&backup)?.as_deref()==Some(self.original.as_slice()),"启动配置备份校验失败")?;
        // Revalidate the destination and the observed pointer before publish.
        require(selection.checked(root)?==*path,"所选数据空间已变化")?;
        if matches!(selection,Selection::External(_)){
            let parent=external_parent(root)?;
            require(self.external.as_ref().is_some_and(|p|p.record==parent.record),"外部数据位置授权已变化")?;
        }
        replace_pointer(root,&selection.pointer_value(self.external.as_ref(),_external.as_ref())?,Some(Some(&self.original)))?;
        Ok(backup)
    }
}

// Freeze the copy intent before stopping the Host. Inspecting a plan does
// not create a directory or change the user's next-launch selection.
pub(super) struct CopyPlan{
    root:PathBuf,
    source:PathBuf,
    target:Selection,
    parent:TargetParent,
    observed:Option<Vec<u8>>,
}
impl CopyPlan{
    pub(super) fn inspect(root:&Path,current:&Path,name:&str)->Result<Self>{
        ordinary_dir(root)?;
        let observed=read_optional_bytes(&root.join(POINTER))?;
        let selected=match &observed{
            Some(bytes)=>Selection::parse_at_root(root,&serde_json::from_slice(bytes)?)?,
            None=>Selection::Original
        };
        require(selected.checked(root)?==current,"下次启动位置已另行选择，请先恢复当前空间为下次使用位置")?;
        let target=Selection::from_input(name)?;
        let parent=target.parent(root,false)?;
        super::profile_copy::require_absent(&parent.path.join(target.name()?))?;
        Ok(Self{root:root.to_owned(),source:current.to_owned(),target,parent,observed})
    }
    pub(super) fn run(self,progress:impl FnMut(usize,u64))->Result<Value>{
        require(read_optional_bytes(&self.root.join(POINTER))?==self.observed,"启动位置已变化，取消复制")?;
        let selected=Selection::load(&self.root)?;
        require(selected.checked(&self.root)?==self.source,"源数据位置已变化")?;
        let source=super::profile_copy::OfflineSource::open(&self.source)?;
        let source_choice=migration_activation::BoundChoice::capture(&self.root,
            match &self.observed{Some(bytes)=>serde_json::from_slice(bytes)?,None=>Selection::Original.value()})?;
        let parent=self.target.parent(&self.root,true)?;
        require(self.parent.same(&parent),"目标父目录授权已变化")?;
        let name=self.target.name()?;
        let path=parent.path.join(name);
        let marker=serde_json::to_vec(&parent.owner(&self.root,name)?)?;
        let mut receipt=super::profile_copy::copy(&source,&parent.path,&path,&marker,progress)?;
        require(Selection::load(&self.root)?==selected&&selected.checked(&self.root)?==self.source,"源位置授权已变化，保留副本")?;
        require(parent.same(&self.target.parent(&self.root,false)?),"目标父目录授权已变化，保留副本")?;
        require(self.target.checked(&self.root)?==path,"已发布的数据空间归属不一致")?;
        let _target_lease=self.target.external_lease(&self.root)?;
        // Keep the original writer lock through the final pointer commit.
        // A complete copy with an uncommitted pointer remains available
        // for explicit selection; never merge or replace a target.
        let target_choice=migration_activation::BoundChoice::capture(&self.root,
            self.target.pointer_value(parent.external.as_ref(),_target_lease.as_ref())?)?;
        let pending=Pending::prepared(source_choice,target_choice,&receipt,false)?;
        replace_pointer(&self.root,&pending,Some(self.observed.as_deref()))
            .map_err(|e|format!("副本已保留在 {}，但下次启动位置未切换：{e}",path.display()))?;
        receipt["selection"]=json!(self.target.label());
        receipt["pointerCommitted"]=json!(true);
        receipt["sourceRetained"]=json!(true);
        receipt["activationPending"]=json!(true);
        Ok(receipt)
    }
}

// The conventional empty writer lease may already exist in a new native space.
fn pristine_original(path:&Path)->Result<bool>{
    for entry in fs::read_dir(path)?{
        let entry=entry?;
        if entry.file_name()!="writer.lock"{return Ok(false);}
    }
    Ok(true)
}

pub(super) fn prepare_wpf_import(root:&Path,source:&Path,name:&str,protected:&[PathBuf])->Result<Value>{
    use super::profile_copy::{self,DirectoryBinding,OfflineSource};
    let source=DirectoryBinding::open(source)?;
    let separated=|left:&Path,right:&Path|!left.starts_with(right)&&!right.starts_with(left);
    require(protected.iter().all(|path|separated(path,&source.path)),"旧数据位置与本软件运行树或数据空间重合")?;
    let target=Selection::from_input(name)?;
    require(matches!(target,Selection::Profile(_)),"请输入新的内部数据空间名称")?;
    let observed=read_optional_bytes(&root.join(POINTER))?;
    let pointer=match &observed{
        Some(bytes)=>serde_json::from_slice(bytes)?,
        None=>Selection::Original.value(),
    };
    let current=Selection::parse_at_root(root,&pointer)?;
    let current_binding=DirectoryBinding::open(&current.checked(root)?)?;
    require(separated(&current_binding.path,&source.path),"旧数据位置与当前数据空间重合")?;
    let _active_idle=profile_copy::reserve_idle(&current_binding.path)?;
    let was_empty=current==Selection::Original&&pristine_original(&current_binding.path)?;
    if !was_empty{
        require(plain(&current_binding.path.join("results.sqlite"))?.is_file(),"当前数据空间的结果库缺失")?;
    }
    let source_choice=migration_activation::BoundChoice::capture(root,pointer)?;
    let lease=OfflineSource::open(&source.path)?;
    let (_database,schema)=lease.pin_search_database()?;
    require(super::owned_client::endpoint_absent(&format!(r"\\.\pipe\{}",super::package_entry::endpoint(&source.path)?)),
        "旧版后台尚未退出")?;
    let parent=target.parent(root,true)?;
    let destination=parent.path.join(target.name()?);
    let marker=serde_json::to_vec(&parent.owner(root,target.name()?)?)?;
    let mut receipt=profile_copy::copy(&lease,&parent.path,&destination,&marker,|_,_|{})?;
    let target_choice=migration_activation::BoundChoice::capture(root,target.value())?;
    let pending=Pending::prepared(source_choice,target_choice,&receipt,was_empty)?;
    replace_pointer(root,&pending,Some(observed.as_deref()))?;
    receipt["legacySchema"]=json!(schema);
    receipt["mode"]=json!("import-wpf-data");
    receipt["state"]=json!("prepared");
    Ok(receipt)
}

#[cfg(test)]mod tests{
    use super::*;
    #[test]
    fn legacy_import_recovers_a_pristine_native_baseline() {
        let base=PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").expect("isolated target"));
        let stamp=SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos();
        let path=base.join(format!("fs-legacy-import-{}-{stamp}",std::process::id()));
        struct Fixture(PathBuf);
        impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
        let _fixture=Fixture(path.clone());
        let root=path.join("native");
        let old=path.join("old");
        fs::create_dir_all(root.join("data")).unwrap();
        fs::create_dir_all(&old).unwrap();
        fs::write(old.join("writer.lock"),[]).unwrap();
        let mut db=[0u8;100];
        db[..16].copy_from_slice(b"SQLite format 3\0");
        db[60..64].copy_from_slice(&51u32.to_be_bytes());
        fs::write(old.join("results.sqlite"),db).unwrap();
        assert!(prepare_wpf_import(&root,&old,"first",std::slice::from_ref(&root)).is_err());
        assert!(!root.join(POINTER).exists());
        db[68..72].copy_from_slice(&1179861832u32.to_be_bytes());
        fs::write(old.join("results.sqlite"),db).unwrap();
        prepare_wpf_import(&root,&old,"first",std::slice::from_ref(&root)).unwrap();
        let target=root.join("profiles/first");
        let busy=super::super::profile_copy::reserve_writer(&target).unwrap();
        assert!(Pending::inspect(&root).unwrap().unwrap().begin(&root,&target).is_err());
        let pending=Pending::inspect(&root).unwrap().unwrap();
        assert!(pending.needs_review()&&!pending.attempted());
        assert!(pending.recover(&root,"restore").is_err());
        drop(busy);
        pending.recover(&root,"restore").unwrap();
        assert_eq!(Selection::load(&root).unwrap(),Selection::Original);
        assert!(!root.join("data/results.sqlite").exists());
        assert_eq!(fs::read(old.join("results.sqlite")).unwrap(),db);
        assert_eq!(fs::read(target.join("results.sqlite")).unwrap(),db);
    }
    // Model-only acknowledgement used by older filesystem tests. This
    // does not start a Host or provide evidence of product activation.
    fn acknowledge_model(root:&Path,data:&Path){
        Pending::inspect(root).unwrap().unwrap().begin(root,data).unwrap().confirm(root,data).unwrap();
    }
    #[test]fn migration_activation_keeps_both_spaces_and_blocks_uncertain_switches(){
        let base=PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").expect("isolated build target"));
        let root=base.join(format!("fs-activation-{}-{}",std::process::id(),SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()));
        fs::create_dir(&root).unwrap();
        struct Fixture(PathBuf);
        impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
        let _fixture=Fixture(root.clone());
        let source=root.join("data");fs::create_dir(&source).unwrap();
        fs::write(source.join("results.sqlite"),b"fixture").unwrap();
        fs::write(source.join("writer.lock"),b"").unwrap();
        let _lease=session_lease(&root).unwrap();
        let prepare=|name:&str|{
            let receipt=CopyPlan::inspect(&root,&source,name).unwrap().run(|_,_|{}).unwrap();
            assert_eq!(receipt["activationPending"],true);
            root.join("profiles").join(name)
        };
        let read=||Pending::inspect(&root).unwrap().unwrap();
        let raw=||fs::read(root.join(POINTER)).unwrap();
        let first=prepare("first");
        let prepared=raw();
        assert!(!read().needs_review());
        assert!(Selection::load(&root).is_err());
        assert!(Selection::Original.select(&root).is_err());
        assert!(Recovery::inspect(&root).is_err());
        assert!(CopyPlan::inspect(&root,&source,"blocked").is_err());
        assert!(read().confirm(&root,&first).is_err());
        drop(read());
        assert_eq!(raw(),prepared);
        assert!(!first.join("writer.lock").exists());
        // Missing target before any launch can be explicitly rolled back.
        let retained=root.join("profiles/first-retained");
        fs::rename(&first,&retained).unwrap();
        assert!(read().target(&root).is_err());
        let backup=read().recover(&root,"restore").unwrap();
        assert_eq!(fs::read(backup).unwrap(),prepared);
        assert_eq!(Selection::load(&root).unwrap(),Selection::Original);
        assert_eq!(fs::read(retained.join("results.sqlite")).unwrap(),b"fixture");
        let second=prepare("second");
        // Same-length corruption cannot silently create/activate another DB.
        fs::write(second.join("results.sqlite"),b"changed").unwrap();
        assert!(read().begin(&root,&second).is_err());
        assert!(read().needs_review()&&!read().attempted());
        let checking=raw();
        assert!(read().recover(&root,"retry").is_err());
        assert_eq!(raw(),checking);
        let backup=read().recover(&root,"restore").unwrap();
        assert_eq!(fs::read(backup).unwrap(),checking);
        assert_eq!(fs::read(second.join("results.sqlite")).unwrap(),b"changed");
        let third=prepare("third");
        let attempt=read().begin(&root,&third).unwrap();
        assert!(attempt.attempted());
        let attempted=raw();
        assert!(read().begin(&root,&third).is_err());
        let busy=crate::profile_copy::reserve_writer(&third).unwrap();
        assert!(read().recover(&root,"restore").is_err());
        assert!(read().recover(&root,"retry").is_err());
        assert_eq!(raw(),attempted);drop(busy);
        let retained=root.join("profiles/third-retained");
        fs::rename(&third,&retained).unwrap();
        assert!(read().recover(&root,"restore").is_err());
        assert_eq!(raw(),attempted);
        fs::rename(&retained,&third).unwrap();
        let backup=read().recover(&root,"retry").unwrap();
        assert_eq!(fs::read(backup).unwrap(),attempted);
        assert!(!read().needs_review());
        let next=read().begin(&root,&third).unwrap();
        let observed=raw();
        let mut changed:Value=serde_json::from_slice(&observed).unwrap();changed["phase"]=json!("checking");
        fs::write(root.join(POINTER),serde_json::to_vec(&changed).unwrap()).unwrap();
        assert!(next.confirm(&root,&third).is_err());
        fs::write(root.join(POINTER),observed).unwrap();
        read().confirm(&root,&third).unwrap(); // model only; no Host started
        assert_eq!(Selection::load(&root).unwrap().label(),"third");
        assert!(Pending::inspect(&root).unwrap().is_none());
        assert_eq!(fs::read(source.join("results.sqlite")).unwrap(),b"fixture");
        assert_eq!(fs::read(third.join("results.sqlite")).unwrap(),b"fixture");
    }
    fn enroll_fixture_parent(root:&Path,parent:&Path)->Value{
        let directory=crate::profile_copy::DirectoryBinding::open(parent).unwrap();
        let record=external_record(root,&directory).unwrap();
        write_new(&parent.join(EXTERNAL),&record).unwrap();
        fs::write(root.join(EXTERNAL),serde_json::to_vec(&record).unwrap()).unwrap();
        record
    }
    #[test]fn external_binding_refuses_substitution_and_recovers(){
        let base=std::env::var_os("CARGO_TARGET_DIR").map(PathBuf::from).unwrap_or_else(std::env::temp_dir);
        let fixture=base.join(format!("fs-external-{}-{}",std::process::id(),SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()));
        fs::create_dir(&fixture).unwrap();
        struct Fixture(PathBuf);
        impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
        let _fixture=Fixture(fixture.clone());
        let root=fixture.join("root");let external=fixture.join("external");let other=fixture.join("other");
        let data=root.join("data");
        fs::create_dir_all(&data).unwrap();fs::create_dir(&external).unwrap();fs::create_dir(&other).unwrap();
        fs::write(data.join("results.sqlite"),b"fixture").unwrap();fs::write(data.join("writer.lock"),b"").unwrap();
        let _lease=session_lease(&root).unwrap();
        let selection=Selection::from_input("external:work-a").unwrap();
        assert!(Selection::from_input("external:../data").is_err());
        assert!(Selection::parse(&json!({"version":2,"selection":"external:work-a"})).is_err());
        assert!(selection.select(&root).is_err());
        assert!(!external.join("work-a").exists());
        let authority=enroll_fixture_parent(&root,&external);
        assert!(external_record(&root,&crate::profile_copy::DirectoryBinding::open(&data).unwrap()).is_err());
        assert!(external_record(&root,&crate::profile_copy::DirectoryBinding::open(&fixture).unwrap()).is_err());
        let plan=CopyPlan::inspect(&root,&data,"external:copy-a").unwrap();
        assert!(!root.join(POINTER).exists());
        let receipt=plan.run(|_,_|{}).unwrap();
        assert_eq!(receipt["selection"],"external:copy-a");
        assert_eq!(receipt["target"],json!(external.join("copy-a")));
        acknowledge_model(&root,&external.join("copy-a"));
        let copied=Selection::load(&root).unwrap();
        let pointer=fs::read(root.join(POINTER)).unwrap();
        let parsed:Value=serde_json::from_slice(&pointer).unwrap();
        assert_eq!(parsed["version"],2);
        assert_eq!(parsed["selection"],"external:copy-a");
        assert!(crate::package_entry::hex(parsed["bindingSha256"].as_str().unwrap()));
        let path=copied.checked(&root).unwrap();
        let lease=copied.external_lease(&root).unwrap().unwrap();
        assert_eq!(lease.path,path);drop(lease);
        assert_eq!(fs::read(path.join("results.sqlite")).unwrap(),b"fixture");
        // Even a byte-identical ownership marker at the same logical path
        // is insufficient when the directory object has been replaced.
        let saved_owner=fs::read(path.join(MARKER)).unwrap();
        let retained=external.join("retained-original");
        fs::rename(&path,&retained).unwrap();
        fs::create_dir(&path).unwrap();
        fs::write(path.join(MARKER),&saved_owner).unwrap();
        assert!(copied.checked(&root).is_ok());
        assert!(Selection::load(&root).is_err());
        fs::remove_file(path.join(MARKER)).unwrap();
        fs::remove_dir(&path).unwrap();
        fs::rename(&retained,&path).unwrap();
        assert_eq!(Selection::load(&root).unwrap(),copied);
        fs::remove_file(external.join(EXTERNAL)).unwrap();
        assert!(Selection::load(&root).is_err());
        write_new(&external.join(EXTERNAL),&authority).unwrap();
        assert_eq!(Selection::load(&root).unwrap(),copied);
        // A completely valid but different authorized parent must not
        // silently reinterpret an already persisted logical profile name.
        let replacement=enroll_fixture_parent(&root,&other);
        assert_ne!(replacement["identity"],authority["identity"]);
        let parent=copied.parent(&root,false).unwrap();
        fs::create_dir(other.join("copy-a")).unwrap();
        write_new(&other.join("copy-a").join(MARKER),&parent.owner(&root,"copy-a").unwrap()).unwrap();
        drop(parent);
        assert!(copied.checked(&root).is_ok());
        assert!(Selection::load(&root).is_err());
        let recovery=Recovery::inspect(&root).unwrap();
        assert_eq!(recovery.choices().iter().map(|(s,_)|s.label()).collect::<Vec<_>>(),vec!["data","external:copy-a"]);
        let backup=recovery.repair(&root,"data").unwrap();
        assert_eq!(fs::read(backup).unwrap(),pointer);
        drop(recovery);
        fs::write(root.join(EXTERNAL),serde_json::to_vec(&authority).unwrap()).unwrap();
        copied.select(&root).unwrap();
        assert_eq!(Selection::load(&root).unwrap(),copied);
        fs::write(root.join(POINTER),b"{").unwrap();
        let recovery=Recovery::inspect(&root).unwrap();
        recovery.repair(&root,"external:copy-a").unwrap();
        drop(recovery);
        assert_eq!(Selection::load(&root).unwrap(),copied);
        // Reverse direction: copy back to a new local space, not over data.
        fs::write(path.join("writer.lock"),b"").unwrap();
        CopyPlan::inspect(&root,&path,"returned").unwrap().run(|_,_|{}).unwrap();
        acknowledge_model(&root,&root.join("profiles/returned"));
        assert_eq!(Selection::load(&root).unwrap().label(),"returned");
        assert_eq!(fs::read(root.join("profiles/returned/results.sqlite")).unwrap(),b"fixture");
        Selection::Original.select(&root).unwrap();
        let plan=CopyPlan::inspect(&root,&data,"external:another").unwrap();
        fs::write(root.join(EXTERNAL),serde_json::to_vec(&replacement).unwrap()).unwrap();
        assert!(plan.run(|_,_|{}).is_err());
        assert!(!other.join("another").exists());
        assert_eq!(Selection::load(&root).unwrap(),Selection::Original);
        fs::write(root.join(EXTERNAL),serde_json::to_vec(&authority).unwrap()).unwrap();
        let plan=CopyPlan::inspect(&root,&data,"external:late").unwrap();
        let mut changed=false;
        let result=plan.run(|_,_|{
            if !changed{
                fs::write(root.join(EXTERNAL),serde_json::to_vec(&replacement).unwrap()).unwrap();
                changed=true;
            }
        });
        assert!(changed&&result.is_err());
        assert!(!other.join("late").exists());
        assert_eq!(fs::read(external.join("late/results.sqlite")).unwrap(),b"fixture");
        assert_eq!(Selection::load(&root).unwrap(),Selection::Original);
    }
    #[test]fn sqlite_fixture_external_copy(){
        // The explicit integration driver creates a fresh, marked fixture.
        // Normal unit runs never touch a supplied database or external path.
        let Some(path)=std::env::var_os("SEARCHTOOL_SQLITE_COPY_FIXTURE")else{return;};
        let fixture=PathBuf::from(path);
        let base=PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").expect("fixture target directory"));
        assert_eq!(fixture.canonicalize().unwrap().parent(),Some(base.canonicalize().unwrap().as_path()));
        assert!(fixture.file_name().and_then(|s|s.to_str()).is_some_and(|s|s.strip_prefix("fs-sqlite-copy-").is_some_and(|n|n.len()==32&&n.bytes().all(|b|b.is_ascii_hexdigit()))));
        assert_eq!(read_optional(&fixture.join("fixture.json")).unwrap(),Some(json!({"kind":"SearchToolSyntheticSqliteCopy","path":fixture})));
        let root=fixture.join("root");let external=fixture.join("external");let data=root.join("data");
        let _lease=session_lease(&root).unwrap();
        enroll_fixture_parent(&root,&external);
        let receipt=CopyPlan::inspect(&root,&data,"external:sqlite-copy").unwrap().run(|_,_|{}).unwrap();
        assert_eq!(receipt["activationPending"],true);
        assert!(Selection::load(&root).is_err());
        let pending=Pending::inspect(&root).unwrap().unwrap();
        let (selected,lease)=pending.target(&root).unwrap();
        assert_eq!(selected.label(),"external:sqlite-copy");
        let target=lease.path.clone();
        assert_eq!(target,external.join("sqlite-copy"));
        assert_eq!(fs::read(target.join("native-scope.json")).unwrap(),fs::read(data.join("native-scope.json")).unwrap());
        assert!(!target.join("rdr").exists());
        assert_eq!(fs::read(data.join("rdr/identity")).unwrap(),b"source-only");
        let source_identity=crate::profile_copy::DirectoryBinding::open(&data).unwrap();
        let target_identity=crate::profile_copy::DirectoryBinding::open(&target).unwrap();
        assert!(!target.join("writer.lock").exists());
        let attempt=pending.begin(&root,&target).unwrap();
        assert!(attempt.attempted());
        let attempted_bytes=fs::read(root.join(POINTER)).unwrap();
        let backup=attempt.recover(&root,"restore").unwrap();
        assert_eq!(fs::read(&backup).unwrap(),attempted_bytes);
        assert_eq!(Selection::load(&root).unwrap(),Selection::Original);
        let proof=json!({"receipt":receipt,"sourceIdentity":source_identity.identity(),"targetIdentity":target_identity.identity(),
            "distinctVolume":source_identity.volume!=target_identity.volume,"activationModelOnly":true,
            "rollbackVerified":true,"targetHostStarted":false});
        write_new(&fixture.join("rust-receipt.json"),&proof).unwrap();
    }
    #[test]fn selection_has_a_strict_version_and_name(){
        for name in ["data","new","project-2","work_3"]{
            let selection=Selection::from_input(name).unwrap();
            assert_eq!(Selection::parse(&selection.value()).unwrap(),selection);
        }
        for name in ["","Data","../data","C:\\files","foo/bar","foo:stream","a.","con","lpt1","com9","a b","新位置"]{
            assert!(Selection::from_input(name).is_err(),"{name}");
        }
        for value in [json!({"version":2,"selection":"data"}),json!({"version":1,"selection":"data","path":"x"}),json!({"version":1}),json!({"version":1,"selection":false})]{
            assert!(Selection::parse(&value).is_err(),"{value}");
        }
        assert!(Selection::from_input(&"a".repeat(49)).is_err());
    }
    #[test]fn copy_plan_only_switches_after_a_verified_copy(){
        let base=std::env::var_os("CARGO_TARGET_DIR").map(PathBuf::from).unwrap_or_else(std::env::temp_dir);
        let root=base.join(format!("fs-copy-plan-{}-{}",std::process::id(),SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()));
        fs::create_dir(&root).unwrap();
        struct Fixture(PathBuf);
        impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
        let _fixture=Fixture(root.clone());
        let source=root.join("data");fs::create_dir(&source).unwrap();
        fs::write(source.join("results.sqlite"),b"fixture").unwrap();
        fs::write(source.join("writer.lock"),b"").unwrap();
        let _lease=session_lease(&root).unwrap();
        let plan=CopyPlan::inspect(&root,&source,"copy-a").unwrap();
        assert!(!root.join(POINTER).exists());
        assert!(!root.join("profiles").exists());
        drop(plan);
        let plan=CopyPlan::inspect(&root,&source,"copy-a").unwrap();
        let busy=crate::profile_copy::OfflineSource::open(&source).unwrap();
        assert!(plan.run(|_,_|{}).is_err());
        assert!(!root.join(POINTER).exists());drop(busy);
        let plan=CopyPlan::inspect(&root,&source,"copy-a").unwrap();
        fs::write(source.join("results.sqlite-journal"),b"pending").unwrap();
        assert!(plan.run(|_,_|{}).is_err());
        assert!(!root.join(POINTER).exists());
        assert!(!root.join("profiles/copy-a").exists());
        fs::remove_file(source.join("results.sqlite-journal")).unwrap();
        let receipt=CopyPlan::inspect(&root,&source,"copy-a").unwrap().run(|_,_|{}).unwrap();
        assert_eq!(receipt["pointerCommitted"],true);
        acknowledge_model(&root,&root.join("profiles/copy-a"));
        let selected=Selection::load(&root).unwrap();
        assert_eq!(selected.label(),"copy-a");
        assert_eq!(fs::read(selected.checked(&root).unwrap().join("results.sqlite")).unwrap(),b"fixture");
        assert_eq!(fs::read(source.join("results.sqlite")).unwrap(),b"fixture");
        assert!(CopyPlan::inspect(&root,&source,"copy-b").is_err());
        Selection::Original.select(&root).unwrap();
        assert!(CopyPlan::inspect(&root,&source,"copy-a").is_err());
        let plan=CopyPlan::inspect(&root,&source,"copy-b").unwrap();
        selected.select(&root).unwrap();
        assert!(plan.run(|_,_|{}).is_err());
        assert!(!root.join("profiles/copy-b").exists());
        assert_eq!(Selection::load(&root).unwrap(),selected);
        Selection::Original.select(&root).unwrap();
        let plan=CopyPlan::inspect(&root,&source,"copy-c").unwrap();
        let mut changed=false;
        let result=plan.run(|_,_|{
            if !changed{selected.select(&root).unwrap();changed=true;}
        });
        assert!(result.is_err()&&changed);
        assert_eq!(Selection::load(&root).unwrap(),selected);
        let retained=Selection::from_input("copy-c").unwrap().checked(&root).unwrap();
        assert_eq!(fs::read(retained.join("results.sqlite")).unwrap(),b"fixture");
        assert_eq!(fs::read(source.join("results.sqlite")).unwrap(),b"fixture");
    }
    #[test]fn selection_preserves_original_and_refuses_unowned_spaces(){
        let base=std::env::var_os("CARGO_TARGET_DIR").map(PathBuf::from).unwrap_or_else(std::env::temp_dir);
        let root=base.join(format!("fs-native-data-test-{}-{}",std::process::id(),SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()));
        fs::create_dir(&root).unwrap();
        // Remove only the uniquely created test fixture, never a supplied
        // data directory. No Host or real user files are used.
        struct Fixture(PathBuf);
        impl Drop for Fixture{fn drop(&mut self){let _=fs::remove_dir_all(&self.0);}}
        let _fixture=Fixture(root.clone());
        fs::create_dir(root.join("data")).unwrap();
        let lease=session_lease(&root).unwrap();
        assert!(session_lease(&root).is_err());
        drop(lease);
        drop(session_lease(&root).unwrap());
        fs::write(root.join("data/original.txt"),b"original").unwrap();
        assert_eq!(Selection::load(&root).unwrap(),Selection::Original);
        let a=Selection::from_input("work-a").unwrap();
        assert_eq!(a.select(&root).unwrap(),root.join("profiles/work-a"));
        assert_eq!(Selection::load(&root).unwrap(),a);
        fs::create_dir(root.join("profiles/unknown")).unwrap();
        let before=fs::read(root.join(POINTER)).unwrap();
        assert!(Selection::from_input("unknown").unwrap().select(&root).is_err());
        assert_eq!(fs::read(root.join(POINTER)).unwrap(),before);
        Selection::Original.select(&root).unwrap();
        assert_eq!(Selection::load(&root).unwrap(),Selection::Original);
        assert_eq!(fs::read(root.join("data/original.txt")).unwrap(),b"original");
        assert!(a.checked(&root).is_ok());
        // A change to the startup pointer must never implicitly change
        // the current session's scope settings destination.
        use crate::search_scope::Scope;
        let original=root.join("data");let alternate=a.checked(&root).unwrap();
        let alpha=root.join("files/alpha");let beta=root.join("files/beta");
        fs::create_dir_all(&alpha).unwrap();fs::create_dir(&beta).unwrap();
        let first=Scope::from_input(&root,alpha.to_str().unwrap(),false).unwrap();
        first.save(&root,&original).unwrap();
        let original_bytes=fs::read(original.join("native-scope.json")).unwrap();
        a.select(&root).unwrap();
        assert_eq!(Scope::load(&root,&alternate).unwrap(),Scope::default());
        assert_eq!(Scope::load(&root,&original).unwrap(),first);
        let second=Scope::from_input(&root,beta.to_str().unwrap(),true).unwrap();
        second.save(&root,&alternate).unwrap();
        assert_eq!(Scope::load(&root,&alternate).unwrap(),second);
        assert_eq!(fs::read(original.join("native-scope.json")).unwrap(),original_bytes);
        Selection::Original.select(&root).unwrap();
        assert_eq!(Scope::load(&root,&original).unwrap(),first);
        assert_eq!(Scope::load(&root,&alternate).unwrap(),second);
        fs::write(root.join(POINTER),b"{").unwrap();
        assert!(Selection::load(&root).is_err());
        let recovery=Recovery::inspect(&root).unwrap();
        assert_eq!(recovery.choices().iter().map(|(s,_)|s.label()).collect::<Vec<_>>(),vec!["data","work-a"]);
        // Observation and cancellation are read-only; an unknown choice
        // cannot create a directory or write a backup.
        assert!(recovery.repair(&root,"unknown").is_err());
        assert!(recovery.repair(&root,"new-profile").is_err());
        assert!(!root.join("profiles/new-profile").exists());
        assert_eq!(fs::read(root.join(POINTER)).unwrap(),b"{");
        assert_eq!(fs::read_dir(&root).unwrap().filter_map(|r|r.ok()).filter(|r|r.file_name().to_string_lossy().ends_with(".bak")).count(),0);
        fs::write(root.join(POINTER),b"{changed").unwrap();
        assert!(recovery.repair(&root,"data").is_err());
        assert_eq!(fs::read(root.join(POINTER)).unwrap(),b"{changed");
        let fresh=Recovery::inspect(&root).unwrap();
        let backup=fresh.repair(&root,"work-a").unwrap();
        assert_eq!(fs::read(&backup).unwrap(),b"{changed");
        assert_eq!(Selection::load(&root).unwrap(),a);
        assert!(fresh.repair(&root,"data").is_err());
        assert!(Recovery::inspect(&root).is_err());
        assert_eq!(Scope::load(&root,&original).unwrap(),first);
        assert_eq!(Scope::load(&root,&alternate).unwrap(),second);
        fs::write(root.join(POINTER),b"{\"version\":1,\"selection\":\"unknown\"}").unwrap();
        let invalid=Recovery::inspect(&root).unwrap();
        assert_eq!(invalid.choices().len(),2);
        let backup2=invalid.repair(&root,"data").unwrap();
        assert_ne!(backup,backup2);
        assert_eq!(fs::read(backup).unwrap(),b"{changed");
        assert_eq!(fs::read(backup2).unwrap(),b"{\"version\":1,\"selection\":\"unknown\"}");
        assert_eq!(Selection::load(&root).unwrap(),Selection::Original);
        fs::write(root.join(POINTER),vec![b'x';LIMIT as usize+1]).unwrap();
        assert!(Recovery::inspect(&root).is_err());
        assert_eq!(fs::metadata(root.join(POINTER)).unwrap().len(),LIMIT+1);
    }
}
