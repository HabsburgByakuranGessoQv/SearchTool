
//! Checkpoint ownership stays with the file seen at load. A partial restore
//! must never authorize replacement on exit.
use crate::{Result,require,activity_snapshot as snapshot,archive_open,profile_copy::DirectoryBinding,
    search_favorites::{catalog_lock,publish_catalog},package_entry::sha256};
use std::{fs::{self,OpenOptions},path::Path,io::{Read,ErrorKind},os::windows::fs::OpenOptionsExt,collections::BTreeSet};
const FILE:&str="activity-recovery.fsactivity";
const LOCK:&str="activity-recovery.fsactivity.lock";
const CHANGED:&str="活动条件恢复记录已变化，原记录已保留，请重新读取。";
type Stamp=(archive_open::Identity,String);

#[derive(Default)]
pub(super) struct Recovery {
    stamp:Option<Stamp>,count:usize,adopted:BTreeSet<usize>,error:Option<String>,
    pub startup:Option<String>,
}
fn load(data:&Path)->Result<(Option<Stamp>,Option<Vec<u8>>)>{
    for item in fs::read_dir(data)?{
        let entry=item?;
        let name=entry.file_name().to_string_lossy().to_ascii_lowercase();
        if name.strip_prefix("activity-recovery.fsactivity.").and_then(|s|s.strip_suffix(".tmp"))
            .is_some_and(|s|s.len()==32 && s.bytes().all(|c|c.is_ascii_hexdigit())){
            return Err("活动条件有未完成的保存记录，请核对原记录和临时文件。".into());
        }
    }
    let file=match OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(data.join(FILE)){
        Ok(f)=>f,Err(e) if e.kind()==ErrorKind::NotFound=>return Ok((None,None)),Err(e)=>return Err(e.into())
    };
    let identity=archive_open::observe(&file,true)?;
    let size=file.metadata()?.len();
    require((1..=snapshot::LIMIT as u64).contains(&size),"活动条件记录为空或超过24MiB。")?;
    let mut bytes=Vec::with_capacity(size as usize);
    (&file).take(size+1).read_to_end(&mut bytes)?;
    require(bytes.len() as u64==size && identity==archive_open::observe(&file,true)?,CHANGED)?;
    let hash=sha256(&bytes[..],size)?;
    Ok((Some((identity,hash)),Some(bytes)))
}
fn locked(data:&Path)->Result<(Option<Stamp>,Option<Vec<u8>>)>{
    let _dir=DirectoryBinding::open(data)?;
    let _gate=catalog_lock(data,LOCK)?;
    load(data)
}
impl Recovery {
    pub fn pending(&self)->bool{self.error.is_some() || self.adopted.len()<self.count}
    pub fn existing(&self)->bool{self.stamp.is_some()}
    pub fn adopted(&self,i:usize)->bool{self.adopted.contains(&i)}
    pub fn mark(&mut self,indices:&[usize]){self.adopted.extend(indices.iter().copied());}
    pub fn reload(&mut self,data:&Path)->Result<()>{
        let read=(||->Result<_>{
            let (stamp,bytes)=locked(data)?;
            let count=match bytes {Some(bytes)=>snapshot::decode(&bytes)?.0.len(),None=>0};
            Ok((stamp,count))
        })();
        match read {
            Ok((stamp,count))=>{
                if self.stamp.as_ref().map(|s|&s.1)!=stamp.as_ref().map(|s|&s.1){self.adopted.clear();}
                self.stamp=stamp;self.count=count;self.error=None;Ok(())
            }
            Err(e)=>{self.error=Some(e.to_string());Err(e)}
        }
    }
    pub fn verified(&self,data:&Path)->Result<Vec<u8>>{
        if let Some(error)=&self.error{return Err(error.clone().into());}
        let (stamp,bytes)=locked(data)?;
        require(stamp==self.stamp,CHANGED)?;
        Ok(bytes.ok_or(CHANGED)?)
    }
    pub fn save(&mut self,data:&Path,bytes:&[u8],protected:&[std::path::PathBuf])->Result<()>{
        require(!self.pending(),"上次活动条件尚未完整恢复，原记录已保留。")?;
        if let Err(error)=self.publish(data,bytes,protected){
            let reason=format!("本次活动条件的保存结果尚未确认；返回软件后可重新读取记录核对。\n{error}");
            self.error=Some(reason.clone());
            return Err(reason.into());
        }
        Ok(())
    }
    fn publish(&mut self,data:&Path,bytes:&[u8],protected:&[std::path::PathBuf])->Result<()>{
        let count=snapshot::decode(bytes)?.0.len();
        let _dir=DirectoryBinding::open(data)?;
        let _gate=catalog_lock(data,LOCK)?;
        let (current,old)=load(data)?;
        require(current==self.stamp,CHANGED)?;
        let target=data.join(FILE);
        for path in protected{
            require(!crate::search_favorites::same(target.to_str().ok_or(CHANGED)?,path.to_str().ok_or(CHANGED)?),
                "活动条件恢复位置与查找来源重合，未保存。")?;
            if let Some((identity,_))=&current {
                match fs::symlink_metadata(path) {
                    Ok(m) if !m.is_dir()=>require(!crate::result_save_copy::stamp(path)?.is_some_and(|stamp|identity.same_file(&stamp)),
                        "活动条件恢复文件与查找来源身份重合。")?,
                    Ok(_)=>{},Err(e) if e.kind()==ErrorKind::NotFound=>{},Err(e)=>return Err(e.into())
                }
            }
        }
        if old.as_deref()!=Some(bytes){
            drop(old);
            publish_catalog(data,FILE,"活动条件记录",bytes,snapshot::LIMIT,current.map(|s|s.0))?;
            let (updated,confirmed)=load(data)?;
            require(confirmed.as_deref()==Some(bytes),CHANGED)?;
            self.stamp=updated;
        }
        self.count=count;
        self.adopted=(0..count).collect();
        Ok(())
    }
}

#[cfg(test)]
mod tests{
    use super::*;
    fn sample(value:u8)->Result<Vec<u8>>{
        snapshot::encode((0..2).map(|i|snapshot::Form{label:format!("条件{i}"),bytes:vec![value,i],location:None}).collect(),1)
    }
    #[test]
    fn partial_recovery_preserves_old_checkpoint_and_external_changes()->Result<()>{
        let dir=std::path::PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").unwrap())
            .join(format!("recovery-test-{}",crate::new_guid()?));
        fs::create_dir(&dir)?;
        let first=sample(1)?;let second=sample(2)?;
        let mut writer=Recovery::default();
        writer.save(&dir,&first,&[])?;
        let mut startup=Recovery::default();startup.reload(&dir)?;
        assert!(startup.pending());
        startup.mark(&[0]);startup.reload(&dir)?;
        assert!(startup.adopted(0) && startup.pending());
        assert!(startup.save(&dir,&second,&[]).is_err());
        assert_eq!(startup.verified(&dir)?,first);
        startup.mark(&[1]);assert!(!startup.pending());
        writer.save(&dir,&second,&[])?;
        assert!(startup.verified(&dir).is_err());
        assert!(startup.save(&dir,&first,&[]).is_err());
        assert!(startup.pending() && startup.verified(&dir).is_err());
        assert!(startup.save(&dir,&first,&[]).is_err());
        assert_eq!(fs::read(dir.join(FILE))?,second);
        startup.reload(&dir)?;
        assert_eq!(startup.verified(&dir)?,second);
        assert!(startup.pending() && !startup.adopted(0));
        let pending=dir.join(format!("{FILE}.{}.tmp",crate::new_guid()?));
        fs::write(&pending,b"incomplete")?;
        assert!(startup.reload(&dir).is_err() && startup.pending());
        assert_eq!(fs::read(dir.join(FILE))?,second);
        fs::remove_file(pending)?;fs::remove_file(dir.join(FILE))?;fs::remove_file(dir.join(LOCK))?;fs::remove_dir(dir)?;
        Ok(())
    }
}
