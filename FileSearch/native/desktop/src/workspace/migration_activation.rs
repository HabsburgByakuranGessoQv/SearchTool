//! One durable pointer owns both sides of an unconfirmed migration.
//! Neither the copy operation nor a failed launch can silently activate it.
use super::{pristine_original,read_optional_bytes,replace_pointer,write_new_bytes,Selection,POINTER};
use crate::{package_entry::{plain,sha256,hex},profile_copy::{self,DirectoryBinding},owned_client::{require,Result}};
use serde_json::{json,Value};
use std::{path::{Path,PathBuf},time::{SystemTime,UNIX_EPOCH}};

fn exact(v:&Value,n:usize)->bool{v.as_object().is_some_and(|o|o.len()==n)}
fn digest(v:&Value)->Result<String>{
    let bytes=serde_json::to_vec(v)?;
    sha256(bytes.as_slice(),bytes.len() as u64)
}
pub(super) struct BoundChoice{pointer:Value,identity:String}
impl BoundChoice{
    pub(super) fn capture(root:&Path,pointer:Value)->Result<Self>{
        let selected=Selection::parse_at_root(root,&pointer)?;
        let binding=DirectoryBinding::open(&selected.checked(root)?)?;
        let identity=digest(&binding.identity())?;
        Ok(Self{pointer,identity})
    }
    fn parse(v:&Value)->Result<Self>{
        require(exact(v,2),"迁移位置记录无效")?;
        let pointer=v["pointer"].clone();
        Selection::parse(&pointer)?;
        let identity=v["identity"].as_str().filter(|s|hex(s)).ok_or("迁移目录身份无效")?.to_owned();
        Ok(Self{pointer,identity})
    }
    fn value(&self)->Value{json!({"pointer":self.pointer,"identity":self.identity})}
    fn resolve(&self,root:&Path)->Result<(Selection,DirectoryBinding)>{
        let selection=Selection::parse_at_root(root,&self.pointer)?;
        let binding=DirectoryBinding::open(&selection.checked(root)?)?;
        require(digest(&binding.identity())?==self.identity,"迁移数据空间已被替换")?;
        Ok((selection,binding))
    }
    fn label(&self)->&str{self.pointer["selection"].as_str().unwrap_or("")}
}

pub(crate) struct Pending{
    raw:Vec<u8>,
    record:Value,
    source:BoundChoice,
    target:BoundChoice,
    bytes:u64,
    digest:String,
}
impl Pending{
    pub(super) fn prepared(source:BoundChoice,target:BoundChoice,receipt:&Value,source_was_empty:bool)->Result<Value>{
        let mut record=json!({"version":3,"phase":"prepared","source":source.value(),"target":target.value(),
            "databaseBytes":receipt["databaseBytes"],"databaseSha256":receipt["databaseSha256"]});
        if source_was_empty{record["sourceWasEmpty"]=json!(true);}
        Self::parse(serde_json::to_vec(&record)?)?;
        Ok(record)
    }
    fn parse(raw:Vec<u8>)->Result<Self>{
        let record:Value=serde_json::from_slice(&raw)?;
        let empty=record.get("sourceWasEmpty").is_some();
        require(exact(&record,6+usize::from(empty))&&record["version"]==3&&matches!(record["phase"].as_str(),Some("prepared"|"checking"|"attempted")),
            "未决迁移记录格式无效")?;
        let source=BoundChoice::parse(&record["source"])?;
        let target=BoundChoice::parse(&record["target"])?;
        require(!empty||(record["sourceWasEmpty"]==true&&source.pointer==Selection::Original.value()),"空白原数据位置记录无效")?;
        require(source.label()!=target.label()&&source.identity!=target.identity,"迁移源与目标身份冲突")?;
        let bytes=record["databaseBytes"].as_u64().filter(|n|*n>0&&*n<=64*1024*1024*1024).ok_or("迁移数据库长度无效")?;
        let digest=record["databaseSha256"].as_str().filter(|s|hex(s)).ok_or("迁移数据库摘要无效")?.to_owned();
        Ok(Self{raw,record,source,target,bytes,digest})
    }
    pub(crate) fn inspect(root:&Path)->Result<Option<Self>>{
        let Some(raw)=read_optional_bytes(&root.join(POINTER))?else{return Ok(None);};
        let value:Value=serde_json::from_slice(&raw)?;
        if value["version"]!=3{return Ok(None);}
        Ok(Some(Self::parse(raw)?))
    }
    pub(crate) fn attempted(&self)->bool{self.record["phase"]=="attempted"}
    pub(crate) fn needs_review(&self)->bool{self.record["phase"]!="prepared"}
    fn unchanged(&self,root:&Path)->Result<()>{
        require(read_optional_bytes(&root.join(POINTER))?.as_deref()==Some(self.raw.as_slice()),"未决迁移配置已变化")
    }
    pub(crate) fn target(&self,root:&Path)->Result<(Selection,DirectoryBinding)>{
        self.unchanged(root)?;
        self.target.resolve(root)
    }
    pub(crate) fn begin(self,root:&Path,data:&Path)->Result<Self>{
        require(!self.needs_review(),"新位置上次启动未确认")?;
        let (_,binding)=self.target(root)?;
        require(binding.path==data,"本次启动位置与迁移记录不一致")?;
        // A failed preflight must not loop on every restart. Checking
        // records a durable review barrier, but not a spawned Host.
        let mut next=self.record.clone();next["phase"]=json!("checking");
        replace_pointer(root,&next,Some(Some(&self.raw)))?;
        let checking=Self::parse(serde_json::to_vec(&next)?)?;
        checking.unchanged(root)?;
        let _idle=profile_copy::reserve_idle(&binding.path)?;
        profile_copy::check_database(data,self.bytes,&self.digest)?;
        next["phase"]=json!("attempted");
        replace_pointer(root,&next,Some(Some(&checking.raw)))?;
        let attempt=Self::parse(serde_json::to_vec(&next)?)?;
        attempt.unchanged(root)?;
        Ok(attempt)
    }
    // Only the real worker calls this after its owned Host has connected
    // and returned a valid history. The database may legitimately have
    // changed during initialization; never compare post-launch bytes to
    // the pre-launch copy and never rewrite a database during recovery.
    pub(crate) fn confirm(self,root:&Path,data:&Path)->Result<()>{
        require(self.attempted(),"迁移启动尚未登记")?;
        let (_,binding)=self.target(root)?;
        require(binding.path==data&&plain(&data.join("results.sqlite"))?.is_file(),"新位置结果库无法确认")?;
        replace_pointer(root,&self.target.pointer,Some(Some(&self.raw)))
    }
    pub(crate) fn recovery_choices(&self,root:&Path)->Vec<(String,String,PathBuf)>{
        let mut choices=Vec::new();
        if let Ok((_,binding))=self.source.resolve(root){
            choices.push(("restore".into(),"返回原数据位置".into(),binding.path.clone()));
        }
        if let Ok((_,binding))=self.target.resolve(root){
            choices.push(("retry".into(),"重试迁移后的数据位置".into(),binding.path.clone()));
        }
        choices
    }
    pub(crate) fn recover(&self,root:&Path,action:&str)->Result<PathBuf>{
        require(matches!(action,"restore"|"retry"),"请选择明确的迁移恢复操作")?;
        self.unchanged(root)?;
        // No automatic switching. An attempted target must be reachable
        // and idle; missing or uncertain process state is a blocker.
        let target=self.target.resolve(root);
        let target=match target{
            Ok((_,binding))=>Some(binding),
            Err(e) if self.attempted()||action=="retry"=>return Err(format!("无法确认新位置后台已退出：{e}").into()),
            Err(_)=>None,
        };
        let _target_idle=target.as_ref().map(|binding|profile_copy::reserve_idle(&binding.path)).transpose()?;
        let mut source_binding=None;
        let mut source_idle=None;
        let next=match action{
            "restore"=>{
                let (_,binding)=self.source.resolve(root)?;
                source_idle=Some(profile_copy::reserve_idle(&binding.path)?);
                if self.record["sourceWasEmpty"]==true{
                    require(pristine_original(&binding.path)?,"原空白数据位置已变化，已保留当前配置")?;
                }else{
                    require(plain(&binding.path.join("results.sqlite"))?.is_file(),"原结果库缺失")?;
                }
                source_binding=Some(binding);
                self.source.pointer.clone()
            },
            "retry"=>{
                let binding=target.as_ref().ok_or("新位置不可用")?;
                profile_copy::check_database(&binding.path,self.bytes,&self.digest)?;
                let mut value=self.record.clone();value["phase"]=json!("prepared");value
            },
            _=>unreachable!()
        };
        self.unchanged(root)?;
        let stamp=SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
        let backup=root.join(format!("native-data-migration-{}-{stamp}.bak",std::process::id()));
        write_new_bytes(&backup,&self.raw)?;
        require(read_optional_bytes(&backup)?.as_deref()==Some(self.raw.as_slice()),"迁移配置备份校验失败")?;
        replace_pointer(root,&next,Some(Some(&self.raw)))?;
        drop(source_idle);drop(source_binding);
        Ok(backup)
    }
}
