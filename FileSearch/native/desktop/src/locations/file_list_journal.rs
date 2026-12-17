//! Shared WPF FileListSaveJournal. A missing result never permits automatic resubmission.
use super::{condition_settings::read_bounded, new_guid, profile_copy::DirectoryBinding,
    require, result_export::write_setting, result_save_copy::stamp, Peer, Result};
use serde::{Deserialize,Serialize};
use serde_json::Value;
use std::{fs::OpenOptions,os::windows::fs::OpenOptionsExt,path::Path};

const FILE:&str="file-list-save-journal.json";
const CHANGED:&str="词表组合保存登记已变化，请重新读取。";

#[derive(Clone,Debug,Serialize,Deserialize,PartialEq,Eq)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
pub(super) struct Pending {
    operation_id:String,
    pub id:String,
    hash:String,
}

#[derive(Serialize,Deserialize)]
#[serde(deny_unknown_fields)]
struct Document {
    format:u8,
    // WPF requires the property even for the resolved/null state.
    #[serde(deserialize_with="read_pending")]
    pending:Option<Pending>,
}
fn read_pending<'de,D:serde::Deserializer<'de>>(d:D)->std::result::Result<Option<Pending>,D::Error>{
    Option::deserialize(d)
}

fn parse(bytes:&[u8])->Result<Option<Pending>>{
    let doc:Document=serde_json::from_slice(bytes)?;
    require(doc.format==1,"词表组合保存登记格式不支持，原记录保留。")?;
    if let Some(p)=&doc.pending {
        require(p.operation_id.len()==32 && p.operation_id.bytes().all(|b|b.is_ascii_hexdigit()) &&
            p.operation_id.bytes().any(|b|b!=b'0') && !p.id.trim().is_empty() && p.id.encode_utf16().count()<=256 &&
            super::package_entry::hex(&p.hash) && !p.hash.bytes().any(|b|b.is_ascii_lowercase()),
            "词表组合保存登记身份无效。")?;
    }
    Ok(doc.pending)
}

enum Change<'a>{Load,Begin(&'a Pending),Resolve(&'a Pending)}
fn journal(data:&Path,change:Change<'_>)->Result<Option<Pending>>{
    let _dir=DirectoryBinding::open(data)?;
    // Reads are side-effect-free. Mutations re-read under the WPF lock.
    let _lock=if matches!(&change,Change::Load){None}else{
        Some(OpenOptions::new().read(true).write(true).create(true).truncate(false)
            .share_mode(0).custom_flags(0x00200000).open(data.join(format!("{FILE}.lock")))?)
    };
    let path=data.join(FILE);
    let identity=stamp(&path)?;
    let bytes=read_bounded(&path,16384)?;
    require(identity.is_some()==bytes.is_some() && stamp(&path)?==identity,CHANGED)?;
    let current=bytes.as_deref().map(parse).transpose()?.flatten();
    let pending=match change{
        Change::Load=>return Ok(current),
        Change::Begin(value)=>{
            require(current.is_none(),"已有待核对的词表组合保存，请先核对。")?;
            Some(value.clone())
        }
        Change::Resolve(expected)=>{
            require(current.as_ref()==Some(expected),CHANGED)?;
            None
        }
    };
    let next=serde_json::to_vec(&Document{format:1,pending})?;
    let roundtrip=parse(&next)?;
    write_setting(&path,data.join(format!("{FILE}.{}.tmp",new_guid()?)),&next,identity.is_some(),||{
        require(read_bounded(&path,16384)?==bytes && stamp(&path)?==identity,CHANGED)
    })?;
    Ok(roundtrip)
}

fn digest(peer:&mut Peer,rule:&Value)->Result<String>{
    let reply=peer.call("getFileListRuleHash",rule.clone())?;
    Ok(reply.as_str().filter(|s|super::package_entry::hex(s)).ok_or("无法确认组合规则摘要。")?.to_owned())
}

// The menu carries the complete expected identity. A different on-disk
// operation must never be resolved by a stale menu or confirmation dialog.
pub(super) fn publish(data:&Path,main:&slint::Weak<super::SearchWindow>) {
    let state=match load(data) {
        Ok(None)=>String::new(),
        Ok(Some(pending))=>serde_json::to_string(&pending).unwrap_or_else(|_|"error".into()),
        Err(_)=>"error".into()
    };
    super::post(main,move|ui|ui.set_file_list_recovery(state.into()));
}

pub(super) fn recover(data:&Path,action:&str,identity:&str,retain:bool,book:&mut super::rule_workspace::Book,
    peer:&mut Peer,main:&slint::Weak<super::SearchWindow>)->Result<&'static str>{
    let actual=load(data)?;
    if action=="reload" {
        return Ok(if actual.is_some(){"已有待核对的词表组合保存，请先核对。"}else{"没有待核对的词表组合保存。"});
    }
    let expected:Pending=serde_json::from_str(identity)?;
    require(actual.as_ref()==Some(&expected),CHANGED)?;
    match action{
        "observe"=>{
            book.observe_file_list(data,peer,retain,&expected,main)?;
            Ok(if retain{"已核对词表组合保存，当前未保存编辑保留。"}else{"已核对词表组合保存。"})
        }
        "end"=>{
            expected.resolve(data)?;
            Ok("已结束登记核对，未修改规则，也未证明原操作结果。")
        }
        _=>Err("未知的核对操作。".into())
    }
}

pub(super) fn load(data:&Path)->Result<Option<Pending>>{journal(data,Change::Load)}
impl Pending {
    pub fn begin(data:&Path,peer:&mut Peer,rule:&Value)->Result<Self>{
        let pending=Self{operation_id:new_guid()?,id:super::field(rule,"id")?.to_owned(),hash:digest(peer,rule)?};
        journal(data,Change::Begin(&pending))?;
        Ok(pending)
    }
    pub fn verify(&self,data:&Path,peer:&mut Peer,rules:&[Value])->Result<()>{
        let rule=rules.iter().find(|v|v["id"]==self.id).ok_or("尚未找到一致的保存结果，请稍后核对，不要重复保存。")?;
        require(digest(peer,rule)?==self.hash,"保存结果不一致，请稍后核对，不要重复保存。")?;
        self.resolve(data)
    }
    pub fn resolve(&self,data:&Path)->Result<()>{
        journal(data,Change::Resolve(self)).map(|_|())
    }
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn strict_pending_identity_and_null(){
        assert!(parse(br#"{"format":1,"pending":null}"#).unwrap().is_none());
        for broken in [r#"{"format":1}"#,r#"{"format":1,"pending":null,"pending":null}"#,
            r#"{"format":2,"pending":null}"#,r#"{"format":1,"pending":null,"extra":1}"#]{
            assert!(parse(broken.as_bytes()).is_err());
        }
    }
    #[test]
    fn lock_contention_and_wrong_operation_keep_original(){
        let data=std::path::PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").unwrap()).join(format!("file-list-{}",new_guid().unwrap()));
        std::fs::create_dir(&data).unwrap();
        assert!(load(&data).unwrap().is_none());
        assert_eq!(std::fs::read_dir(&data).unwrap().count(),0);
        let mut p=Pending{operation_id:new_guid().unwrap(),id:"测试".into(),hash:"A".repeat(64)};
        journal(&data,Change::Begin(&p)).unwrap();
        assert!(journal(&data,Change::Begin(&p)).is_err());
        let first=p.clone();
        p.operation_id=new_guid().unwrap();
        assert!(p.resolve(&data).is_err());
        let lock=data.join(format!("{FILE}.lock"));
        let guard=OpenOptions::new().read(true).share_mode(0).open(&lock).unwrap();
        assert_eq!(load(&data).unwrap().as_ref(),Some(&first));
        assert!(first.resolve(&data).is_err());
        drop(guard);
        assert_eq!(load(&data).unwrap().as_ref(),Some(&first));
        first.resolve(&data).unwrap();
        assert!(load(&data).unwrap().is_none());
        for path in [data.join(FILE),lock]{std::fs::remove_file(path).unwrap();}
        std::fs::remove_dir(data).unwrap();
    }
}

