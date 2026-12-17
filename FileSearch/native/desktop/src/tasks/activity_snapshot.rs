
//! WPF ActivityConditionsSnapshot v1/v2. Only condition bytes, optional
//! location spelling and labels may leave this module. No execution state.
use crate::{require,Result,report_transfer,package_entry::sha256,rule_example_manifest::escaped};
use serde::{Serialize,Deserialize};
use serde_json::Value;
use base64::{Engine,engine::general_purpose::STANDARD};

pub(super) const LIMIT:usize=24*1024*1024;
const TOTAL:usize=16*1024*1024;
const ENTRY:usize=512*1024;
const KIND:&str="file-search-activity-conditions";
const INVALID:&str="活动条件快照条目或摘要无效。";
const LOCATION:&str="活动条件的位置原文无法确认。";
#[derive(Serialize,Deserialize)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
struct Record {
    label:String,conditions:String,sha256:String,
    #[serde(skip_serializing_if="Option::is_none")]
    location:Option<Value>,
    #[serde(skip_serializing_if="Option::is_none")]
    location_sha256:Option<String>,
}
#[derive(Serialize,Deserialize)]
#[serde(rename_all="camelCase",deny_unknown_fields)]
struct Document {kind:String,format:u8,active_index:usize,forms:Vec<Record>}
pub(super) struct Form {pub label:String,pub bytes:Vec<u8>,pub location:Option<Value>}
fn digest(bytes:&[u8])->Result<String>{Ok(sha256(bytes,bytes.len() as u64)?.to_ascii_uppercase())}

// System.Text.Json hashes the DTO in declaration order, including both nullable
// arrays. Value's map order and serde_json's escaping differ from Protocol.Json.
pub(super) fn location_bytes(value:&Value)->Result<Vec<u8>>{
    let object=value.as_object().ok_or(LOCATION)?;
    require(object.keys().all(|key|matches!(key.as_str(),"rootsText"|"excludedText"|"literalRoots"|"literalExcluded"))
        && value["literalRoots"].is_null()==value["literalExcluded"].is_null(),LOCATION)?;
    let mut out=String::from("{");
    for (i,key) in ["rootsText","excludedText"].iter().enumerate(){
        if i>0{out.push(',');}
        let text=value[*key].as_str().ok_or(LOCATION)?;
        require(text.encode_utf16().count()<=65536,LOCATION)?;
        out.push_str(&format!("\"{key}\":"));escaped(&mut out,text,TOTAL)?;
    }
    for (key,field) in [("literalRoots","rootsText"),("literalExcluded","excludedText")] {
        out.push_str(&format!(",\"{key}\":"));
        if value[key].is_null(){out.push_str("null");continue;}
        let lines=value[field].as_str().ok_or(LOCATION)?.split(['\r','\n']).collect::<std::collections::HashSet<_>>();
        let mut seen=std::collections::HashSet::new();
        out.push('[');
        for (i,item) in value[key].as_array().ok_or(LOCATION)?.iter().enumerate(){
            let text=item.as_str().ok_or(LOCATION)?;
            require(!text.trim().is_empty() && !text.contains('\0') && lines.contains(text) && seen.insert(text),LOCATION)?;
            if i>0{out.push(',');}
            escaped(&mut out,text,TOTAL)?;
        }
        out.push(']');
    }
    out.push('}');
    Ok(out.into_bytes())
}
fn account(label:&str,bytes:&[u8],location:Option<&Value>,total:&mut usize)->Result<Option<String>>{
    require(!label.trim().is_empty() && label.encode_utf16().count()<=512 && !label.chars().any(char::is_control)
        && (1..=ENTRY).contains(&bytes.len()),INVALID)?;
    *total+=bytes.len();
    let hash=if let Some(value)=location{
        let canonical=location_bytes(value)?;
        *total+=canonical.len();Some(digest(&canonical)?)
    }else{None};
    require(*total<=TOTAL,"条件载荷总量超过16MiB。")?;
    Ok(hash)
}
pub(super) fn encode(forms:Vec<Form>,active:usize)->Result<Vec<u8>>{
    require(forms.len()<=32 && active<forms.len(),INVALID)?;
    let mut total=0;let mut records=vec![];let mut format=1;
    for Form{label,bytes,location} in forms {
        let location_sha256=account(&label,&bytes,location.as_ref(),&mut total)?;
        if location.is_some(){format=2;}
        records.push(Record{label,sha256:digest(&bytes)?,conditions:STANDARD.encode(bytes),location,location_sha256});
    }
    let data=serde_json::to_vec(&Document{kind:KIND.into(),format,active_index:active,forms:records})?;
    require(data.len()<=LIMIT,"活动条件快照超过24MiB。")?;
    Ok(data)
}
pub(super) fn decode(bytes:&[u8])->Result<(Vec<Form>,usize)>{
    require((1..=LIMIT).contains(&bytes.len()),"活动条件快照为空或过大。")?;
    let document:Document=serde_json::from_value(report_transfer::parse(bytes.strip_prefix(&[239,187,191]).unwrap_or(bytes))?)?;
    require(document.kind==KIND && document.forms.len()<=32 && document.active_index<document.forms.len()
        && document.format==if document.forms.iter().any(|r|r.location.is_some()){2}else{1},INVALID)?;
    let mut total=0;let mut forms=vec![];
    for record in document.forms{
        require(record.conditions.len()<=ENTRY.div_ceil(3)*4,INVALID)?;
        let bytes=STANDARD.decode(record.conditions)?;
        require(digest(&bytes)?==record.sha256,INVALID)?;
        require(account(&record.label,&bytes,record.location.as_ref(),&mut total)?==record.location_sha256,LOCATION)?;
        forms.push(Form{label:record.label,bytes,location:record.location});
    }
    Ok((forms,document.active_index))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn protocol_location_digest_is_ordered_and_uses_utf16_escapes()->Result<()>{
        let mut value=json!({"excludedText":"","rootsText":"中文+😀\r\nD:\\a"});
        assert_eq!(digest(&location_bytes(&value)?)?,"DF4E073314C9510EC6F71B071D519581636E43A349ACA6C8D5495A8F09A9C118");
        value["literalRoots"]=json!(["D:\\a"]);
        assert!(location_bytes(&value).is_err());
        value["literalExcluded"]=json!([]);
        let mut empty=value.clone();empty["literalRoots"]=json!([]);
        assert_eq!(digest(&location_bytes(&empty)?)?,"000B33F5071F62C426A66B26CDE7FD19BFD689D436C64A518EDF13D52BEFC9D5");
        location_bytes(&value)?;
        value["literalRoots"]=json!(["D:\\a","D:\\a"]);
        assert!(location_bytes(&value).is_err());
        Ok(())
    }
    #[test]
    fn version_and_digest_must_cover_all_entries_before_restore()->Result<()>{
        let make=|location|Form{label:"活动条件".into(),bytes:vec![1,2,3],location};
        let legacy=encode(vec![make(None)],0)?;
        assert_eq!(decode(&legacy)?.0.len(),1);
        let bytes=encode(vec![make(None),make(Some(json!({"rootsText":"","excludedText":""})))],1)?;
        let (forms,active)=decode(&bytes)?;
        assert_eq!((forms.len(),active),(2,1));
        for (key,bad) in [("/activeIndex",json!(2)),("/format",json!(1)),("/forms/0/conditions",json!("AAAA")),
            ("/forms/1/location/rootsText",json!("Z:\\")),("/forms/1/locationSha256",Value::Null)]{
            let mut doc:Value=serde_json::from_slice(&bytes)?;
            *doc.pointer_mut(key).unwrap()=bad;
            assert!(decode(&serde_json::to_vec(&doc)?).is_err());
        }
        Ok(())
    }
}

use std::{fs::{File,OpenOptions},path::{Path,PathBuf},os::windows::fs::OpenOptionsExt,sync::atomic::AtomicBool};
use crate::{Peer,Policy,profile_copy::DirectoryBinding,history_tasks::Review};
#[derive(Default)]
pub(super) struct Protection {
    pub paths:Vec<PathBuf>,
    definitions:Vec<Value>,
}
fn condition_sources(node:&Value,paths:&mut Vec<PathBuf>){
    for path in [&node["wordList"]["path"],&node["wordListSource"]["path"],
        &node["fileHash"]["reference"]["path"],&node["fileHash"]["snapshot"]["path"]]{
        if let Some(path)=path.as_str().filter(|p|!p.is_empty()){paths.push(path.into());}
    }
    if let Some(children)=node["children"].as_array(){for child in children {condition_sources(child,paths);}}
}
pub(super) struct Locks(Vec<(String,String,File,DirectoryBinding)>);
impl Protection {
    pub fn add(&mut self,review:&Review){
        let request=&review.request;
        condition_sources(&request["content"],&mut self.paths);
        condition_sources(&request["nameCondition"],&mut self.paths);
        for rule in request["selectedRules"].as_array().into_iter().flatten(){
            condition_sources(&rule["condition"],&mut self.paths);
            condition_sources(&rule["nameCondition"],&mut self.paths);
        }
        let definition=review.live_locations().map_or_else(||crate::dynamic_locations::Draft::default().definition(),
            |live|live.definition().clone());
        if !self.definitions.contains(&definition){self.definitions.push(definition);}
    }
    pub fn pin(&mut self,peer:&mut Peer,root:&Path,policy:&Policy)->Result<Locks>{
        let mut locks=Locks(vec![]);
        let mut bytes=0u64;
        for definition in &self.definitions{
            let mut payload=crate::history_tasks::location_authority(root,policy)?;
            payload["dynamicLocations"]=definition.clone();
            let reply=peer.read_location_with_cleanup("readDesktopConditionSources",payload,&AtomicBool::new(false))?;
            for path in reply["paths"].as_array().ok_or(LOCATION)?{
                let path=PathBuf::from(path.as_str().ok_or(LOCATION)?);
                require(crate::search_scope::local_absolute(&path),LOCATION)?;
                self.paths.push(path);
            }
            for source in reply["sources"].as_array().ok_or(LOCATION)?{
                let name=crate::field(source,"path")?;
                let size=crate::count(source,"bytes")?;
                let hash=crate::field(source,"sha256")?;
                if let Some((_,old,_,_))=locks.0.iter().find(|(p,_,_,_)|crate::search_favorites::same(name,p)){
                    require(old==hash,"批量快照的共享来源身份不一致，未发布。")?;
                    continue;
                }
                require(locks.0.len()<32 && size<=8*1024*1024-bytes,"批量快照的递归来源总量超过32份或8MiB，未发布。")?;
                bytes+=size;
                let path=Path::new(name);
                require(crate::search_scope::local_absolute(path),LOCATION)?;
                let parent=DirectoryBinding::open(path.parent().ok_or(LOCATION)?)?;
                let file=OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(path)?;
                let stamp=crate::archive_open::observe(&file,true)?;
                require(file.metadata()?.len()==size && sha256(&file,size)?.eq_ignore_ascii_case(hash) &&
                    stamp==crate::archive_open::observe(&file,true)?,"间接清单在核对期间变化，未保存。")?;
                self.paths.push(path.to_owned());
                locks.0.push((name.into(),hash.into(),file,parent));
            }
        }
        self.paths.sort();self.paths.dedup();
        require(self.paths.len()<=8192,"保护范围过多，未保存条件。")?;
        Ok(locks)
    }
}