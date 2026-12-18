//! Persist only confirmed options in the active data space.
use super::{require,Result,scan_conditions::{Conditions,Draft},profile_copy::DirectoryBinding,package_entry::plain,report_transfer};
use serde_json::json;
use std::{fs::{self,OpenOptions},io::{self,Read,Write},path::{Path,PathBuf},os::windows::fs::{OpenOptionsExt,MetadataExt},time::{SystemTime,UNIX_EPOCH}};
const NAME:&str="native-scan-conditions.json";
const LIMIT:u64=256*1024;
fn read(path:&Path)->Result<Option<Vec<u8>>>{
    read_bounded(path,LIMIT)
}
pub(super) fn read_bounded(path:&Path,limit:u64)->Result<Option<Vec<u8>>>{
    let m=match fs::symlink_metadata(path){
        Ok(_)=>plain(path)?,Err(e) if e.kind()==io::ErrorKind::NotFound=>return Ok(None),Err(e)=>return Err(e.into())
    };
    require(m.is_file()&&m.len()<=limit&&m.file_attributes()&0x00441000==0,"设置文件不是有效普通文件")?;
    let f=OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(path)?;
    let actual=f.metadata()?;
    require(actual.is_file()&&actual.len()==m.len()&&actual.file_attributes()&0x00441400==0,"查找条件文件已变化")?;
    let mut bytes=Vec::new();f.take(limit+1).read_to_end(&mut bytes)?;
    require(bytes.len() as u64==m.len(),"查找条件文件读取不完整")?;
    Ok(Some(bytes))
}
fn parse(bytes:&[u8])->Result<Conditions>{
    let v=report_transfer::parse(bytes)?;
    require(report_transfer::exact(&v,&["version","conditions"])&&v["version"]==1,"查找条件配置版本无效")?;
    Conditions::parse(serde_json::from_value::<Draft>(v["conditions"].clone())?)
}
pub(super) fn load(data:&Path)->Result<Conditions>{
    let _binding=DirectoryBinding::open(data)?;
    match read(&data.join(NAME))? {
        Some(bytes) => parse(&bytes),
        None => Conditions::parse(Draft { content: false, ..Draft::default() }),
    }
}
pub(super) fn save(data:&Path,conditions:&Conditions)->Result<Option<PathBuf>>{
    let _binding=DirectoryBinding::open(data)?;
    let target=data.join(NAME);let observed=read(&target)?;
    let bytes=serde_json::to_vec(&json!({"version":1,"conditions":conditions.draft}))?;
    let mut saved = conditions.clone();
    saved.draft.execution = Default::default();
    require(bytes.len() as u64<=LIMIT&&parse(&bytes)?==saved,"查找条件配置无法确认")?;
    let stamp=SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
    let write=|path:&Path,bytes:&[u8]|->Result<()>{
        let mut f=OpenOptions::new().write(true).create_new(true).share_mode(0).open(path)?;
        f.write_all(bytes)?;f.sync_all()?;Ok(())
    };
    let backup=if let Some(old)=observed.as_ref().filter(|b|parse(b).is_err()){
        let path=data.join(format!("native-scan-conditions-{}-{stamp}.bak",std::process::id()));
        write(&path,old)?;
        require(read(&path)?.as_deref()==Some(old.as_slice()),"损坏条件备份校验失败")?;Some(path)
    }else{None};
    let temp=data.join(format!("native-scan-conditions-{}-{stamp}.tmp",std::process::id()));
    write(&temp,&bytes)?;
    require(read(&target)?==observed,"查找条件文件已变化，请重新应用")?;
    fs::rename(&temp,&target)?;
    require(read(&target)?.as_deref()==Some(bytes.as_slice()),"查找条件保存后回读不一致")?;
    Ok(backup)
}
