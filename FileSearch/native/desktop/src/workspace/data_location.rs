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
