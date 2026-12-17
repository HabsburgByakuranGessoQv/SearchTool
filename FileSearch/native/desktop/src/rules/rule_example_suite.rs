//! Only the existing Host evaluates saved-rule samples. No rule writes.
use super::{field, require, new_guid, Peer, Result, rule_workspace, search_scope::Policy,
    package_entry::sha256, result_export::{self, cancelled}, report_transfer, wordlist_legacy_picker,
    profile_copy::DirectoryBinding, rule_example_manifest::{self as manifest, Entry}};
use serde_json::{Value, json};
use std::{fs::OpenOptions, io::{Read,Write}, path::Path, os::windows::fs::{MetadataExt,OpenOptionsExt},
    collections::HashMap, sync::atomic::{AtomicBool,Ordering}};

const MAX_FILE:u64 = 2*1024*1024;

pub struct Catalog {
    pub token:String,
    pub choices:Vec<(String,String)>,
    pub labels:HashMap<String,String>,
    rules:HashMap<String,Value>,
}

impl Catalog {
    pub fn read(peer:&mut Peer)->Result<Self>{
        let (token, list)=rule_workspace::snapshot(peer.call("ruleSnapshot",json!({}))?)?;
        let names=list.iter().map(|r|Ok((field(r,"id")?,field(r,"name")?))).collect::<Result<Vec<_>>>()?;
        let labels=manifest::labels(names)?;
        let mut choices=Vec::new();
        let mut rules=HashMap::new();
        for r in list {
            let id=field(&r,"id")?.to_owned();
            if r["nameTextSource"].is_object() || r["bodyTextSource"].is_object(){
                choices.push((id.clone(),labels[&id].clone()));
            }
            rules.insert(id,r);
        }
        Ok(Self{token,choices,labels,rules})
    }
}

fn file_bytes(path:&Path,max:u64,stop:&AtomicBool)->Result<Vec<u8>>{
    cancelled(stop)?;
    let _parent=DirectoryBinding::open_scan(path.parent().ok_or("样例缺少本机目录。")?)?;
    let file=OpenOptions::new().read(true).share_mode(1).custom_flags(0x00200000).open(path)?;
    let meta=file.metadata()?;
    require(meta.is_file() && meta.file_attributes()&(0x400|0x1000|0x40000|0x400000)==0,
        "请选择本机完整可用的普通样例文件。")?;
    require((2..=max).contains(&meta.len()),"样例来源为空或过大。")?;
    let mut bytes=Vec::with_capacity(meta.len() as usize);
    file.take(meta.len()+1).read_to_end(&mut bytes)?;
    require(bytes.len() as u64==meta.len(),"样例来源读取时发生变化。")?;
    cancelled(stop)?;
    Ok(bytes)
}

fn ensure_new_target(path:&Path,sources:&[Entry],original:Option<&Path>,app:&Path)->Result<()>{
    use crate::file_list_selection::same;
    require(path.is_absolute(),"请选择完整本机路径。")?;
    let target=std::path::absolute(path)?;
    let name=target.to_str().ok_or("保存位置无效。")?;
    let app=app.to_str().ok_or("程序目录无效。")?;
    let app=app.strip_prefix(r"\\?\").unwrap_or(app);
    require(!target.ancestors().any(|p|p.to_str().is_some_and(|s|same(s,app,false))),"请在软件目录外保存。")?;
    for source in sources.iter().map(|e|Path::new(&e.examples_file)).chain(original) {
        let source=std::path::absolute(source)?;
        require(!same(source.to_str().ok_or("来源路径无效。")?,name,false),
            "即使来源已移走，也不能另存到登记清单或样例路径。")?;
    }
    Ok(())
}

pub struct Access<'a>{
    pub root:&'a Path,
    pub policy:&'a Policy,
    pub stop:&'a AtomicBool,
}
impl Access<'_>{
    fn local(&self,path:&Path)->Result<std::path::PathBuf>{
        cancelled(self.stop)?;
        wordlist_legacy_picker::checked_file(path,self.root,self.policy)
    }
    // A missing sample may be repaired in the editor. Preparing or saving
    // still requires the full file and a successful Host verification.
    fn registered_source(&self,path:&Path)->Result<std::path::PathBuf>{
        if !self.policy.preview(){return self.local(path)}
        cancelled(self.stop)?;
        let mut parts=path.components();
        let mut cursor=std::path::PathBuf::from(parts.next().ok_or("缺少磁盘。")?.as_os_str());
        cursor.push(parts.next().ok_or("缺少根目录。")?.as_os_str());
        let _root=DirectoryBinding::open_scan(&cursor)?;
        let mut missing=false;
        for part in parts{
            require(part.as_os_str().to_str().is_some_and(super::package_entry::safe_relative),"样例路径无效。")?;
            if missing{continue}
            cursor.push(part.as_os_str());
            match std::fs::symlink_metadata(&cursor){
                Ok(m)=>require(m.file_attributes()&(0x400|0x1000|0x40000|0x400000)==0,"样例路径含链接或未在本机完整可用。")?,
                Err(e) if e.kind()==std::io::ErrorKind::NotFound=>missing=true,
                Err(e)=>return Err(e.into()),
            }
        }
        if missing{Ok(path.to_owned())}else{self.local(path)}
    }
    pub fn load(&self,path:&Path)->Result<(Vec<Entry>,String)>{
        let path=self.local(path)?;
        let bytes=file_bytes(&path,manifest::MAX_BYTES as u64,self.stop)?;
        let entries=manifest::decode(&bytes,&path,|p|self.registered_source(p).map_err(|e|e.to_string()))?;
        Ok((entries,sha256(&bytes[..],bytes.len() as u64)?))
    }
    pub fn encode(&self,entries:&[Entry])->Result<Vec<u8>>{
        Ok(manifest::encode(entries,|p|self.local(p).map_err(|e|e.to_string()))?)
    }
    pub fn save(&self,path:&Path,bytes:&[u8],sources:&[Entry],original:Option<&Path>)->Result<()>{
        require((2..=8*1024*1024).contains(&bytes.len()),"批次样例集合文件为空或过大。")?;
        let exe=std::env::current_exe()?;
        let verify=||ensure_new_target(path,sources,original,exe.parent().ok_or("程序目录无效。")?);
        verify()?;
        let name=path.file_name().and_then(|s|s.to_str()).ok_or("文件名无效。")?;
        let parent=path.parent().and_then(Path::to_str).ok_or("保存位置无效。")?;
        let dest=result_export::destination(self.root,self.policy,parent,name,result_export::Format::RuleExamples)?;
        result_export::publish(dest,self.stop,|mut file,_|{
            file.write_all(bytes)?;
            verify()?;
            Ok(json!({"bytes":bytes.len()}))
        })?;
        Ok(())
    }
}

pub struct Target {
    pub entry:Entry,
    pub label:String,
    pub source_hash:String,
    pub examples:Value,
    pub context:Value,
    pub interpretation:String,
    pub state:&'static str,
    pub outcomes:Option<Vec<Value>>,
}

fn exchange(peer:&mut Peer,context:&Value,path:Option<&str>,upload:&[u8],stop:&AtomicBool)->Result<Vec<u8>>{
    let mut bytes=Vec::new();
    let operation=if path.is_some(){"read"}else{"evaluate"};
    peer.wordlist_examples(json!({"context":context,"operation":operation,"path":path,"sampleBytes":upload.len()}),
        upload,stop,|mut pipe,id|report_transfer::receive_examples(&mut pipe,id,&mut bytes,MAX_FILE))?;
    cancelled(stop)?;
    Ok(bytes)
}

fn interpretation(rule:&Value,kind:&str,endings:&str)->Result<String>{
    let name=kind=="Name";
    let source=&rule[if name{"nameTextSource"}else{"bodyTextSource"}];
    require(source.is_object(),"目标规则没有指定类型的保真词表，未用其他规则替代。")?;
    let c=&rule["condition"];
    let mut v=json!({"kind":kind,"textLineEndings":endings,
        "matchCase":rule[if name{"nameMatchCase"}else{"matchCase"}],
        "includeFileName":!name && c["includeFileName"]==true,
        "includeFolderPath":!name && c["includeFolderPath"]==true,
        "nameScope":null,"bodyLines":null,"bodyLineByLine":!name && c["bodyLineByLine"]==true,"editorLikeOverride":false});
    if name {v["nameScope"]=rule["nameScope"].clone()} else {v["bodyLines"]=c["bodyLines"].clone()}
    for key in ["encoding","wildcards","requireAll","normalizeQuotes","regexOperands","referenceCase",
        "legacyLineLength","legacyDefaultNearGap","legacyLikeProfile","countMatchedRows"]{
        v[key]=source[key].clone();
    }
    Ok(manifest::report_json(&v)?)
}

pub fn prepare(peer:&mut Peer,access:&Access<'_>,catalog:&Catalog,entries:&[Entry])->Result<Vec<Target>>{
    require((1..=manifest::MAX_ENTRIES).contains(&entries.len()),"样例集合须包含1至256个明确目标。")?;
    let mut total=0;
    let mut samples=0;
    let mut targets=Vec::new();
    for entry in entries {
        let rule=catalog.rules.get(&entry.rule_id).ok_or("集合中的规则不存在，未开始核对。")?;
        let path=access.local(Path::new(&entry.examples_file))?;
        let raw=file_bytes(&path,MAX_FILE,access.stop)?;
        total+=raw.len();
        require(total<=16*1024*1024,"样例文件合计超过16MiB，未开始核对。")?;
        let examples=report_transfer::parse(&raw)?;
        let kind=field(&examples,"kind")?;
        let endings=if examples["version"]==1{"All"}else{field(&examples,"textLineEndings")?};
        let expression=field(&examples,"expression")?;
        require(matches!(kind,"Name"|"Content") && expression.encode_utf16().count()<=4096 &&
            matches!(endings,"All"|"WindowsOnly"|"WindowsAndLf"|"WindowsAndCr"),"正反例文件格式无效。")?;
        let rows=examples["examples"].as_array().ok_or("正反例文件缺少样本。")?;
        require((1..=64).contains(&rows.len()),"每个正反例文件须包含1至64个样本。")?;
        samples+=rows.len();
        require(samples<=2048,"集合合计超过2048样本，未开始核对。")?;
        let interpretation=interpretation(rule,kind,endings)?;
        let context=json!({"document":{"ruleId":entry.rule_id,"expectedToken":catalog.token,"kind":kind},
            "expression":expression,"samples":[],"textLineEndings":endings});
        // Host checks the saved rule, interpretation key and every sample. Do not
        // admit a file changed between the local parse and the Host's own read.
        let verified=exchange(peer,&context,Some(&entry.examples_file),&[],access.stop)?;
        require(raw==verified,"核对过程中样例文件发生变化，请重新载入。")?;
        targets.push(Target{entry:entry.clone(),label:catalog.labels[&entry.rule_id].clone(),
            source_hash:sha256(&raw[..],raw.len() as u64)?,examples,context,interpretation,
            state:"NotRun",outcomes:None});
    }
    cancelled(access.stop)?;
    Ok(targets)
}

fn verdict(rows:&[Value],reply:Value)->Result<(&'static str,Vec<Value>)>{
    let results=reply["outcomes"].as_array().filter(|v|v.len()==rows.len() && !v.is_empty())
        .ok_or("目标报告没有覆盖所有样本。")?;
    let mut complete=true;
    let mut passed=true;
    for (sample,item) in rows.iter().zip(results) {
        let expected=sample["expectedMatch"].as_bool().ok_or("样本预期无效。")?;
        require(field(sample,"name")?==field(item,"name")? && item["expectedMatch"]==expected,
            "样本报告与登记目标不一致。")?;
        let status=&item["actual"];
        let decision=if status=="Matched" || status=="NotMatched" {
            let ok=(status=="Matched")==expected;
            passed&=ok;
            json!(ok)
        } else {
            require(status.is_null() || status=="Undetermined","样本匹配状态无效。")?;
            complete=false;
            Value::Null
        };
        require(item["meetsExpectation"]==decision,"样本报告的结论与实际匹配状态不一致。")?;
    }
    require(reply["complete"]==complete && reply["allPassed"]==(passed&&complete),"样本核对汇总不一致。")?;
    Ok((if !complete{"Unknown"}else if passed{"Passed"}else{"Failed"},results.clone()))
}

impl Target {
    pub fn samples(&self)->&[Value]{self.examples["examples"].as_array().expect("verified examples")}
    fn evaluate(&mut self,peer:&mut Peer,stop:&AtomicBool)->Result<()>{
        let items=self.samples().iter().map(|row|json!({"name":row["name"],"expectedMatch":row["expectedMatch"],
            "sample":{"text":row["text"],"fileName":row["fileName"],"folder":row["folder"]}})).collect::<Vec<_>>();
        let upload=serde_json::to_vec(&items)?;
        let bytes=exchange(peer,&self.context,None,&upload,stop)?;
        let (state,results)=verdict(self.samples(),report_transfer::parse(&bytes)?)?;
        cancelled(stop)?;
        self.outcomes=Some(results);
        self.state=state;
        Ok(())
    }
}

#[derive(Default)]
pub struct Suite {
    pub hash:String,
    pub targets:Vec<Target>,
    run:Option<(String,String,String)>,
}
fn now()->String{chrono::Utc::now().to_rfc3339_opts(chrono::SecondsFormat::Millis,true)}
impl Suite {
    pub fn new(hash:String,targets:Vec<Target>)->Self{Self{hash,targets,run:None}}
    pub fn run(&mut self,peer:&mut Peer,stop:&AtomicBool,mut progress:impl FnMut(usize,&Target))->Result<()>{
        require(!self.targets.is_empty(),"没有已准备的目标。")?;
        let id=new_guid()?;
        let start=now();
        for t in &mut self.targets {t.outcomes=None;t.state="NotRun";}
        let mut result=Ok(());
        for (index,t) in self.targets.iter_mut().enumerate() {
            if let Err(e)=cancelled(stop){result=Err(e);break}
            t.state="Running";progress(index,t);
            result=t.evaluate(peer,stop);
            if result.is_err(){t.state=if stop.load(Ordering::Acquire){"Cancelled"}else{"Error"};}
            progress(index,t);
            if result.is_err(){break}
        }
        self.run=Some((format!("{}-{}-{}-{}-{}",&id[..8],&id[8..12],&id[12..16],&id[16..20],&id[20..]),start,now()));
        result
    }

    pub fn report(&self,catalog:&Catalog)->Result<Vec<u8>>{
        let digest=|s:&str|s.len()==64 && s.bytes().all(|b|b.is_ascii_hexdigit());
        require(digest(&self.hash) && digest(&catalog.token) && self.targets.iter().all(|t|digest(&t.source_hash)),
            "批次报告来源摘要无效。")?;
        require(self.targets.iter().map(|t|t.samples().len()).sum::<usize>()<=2048,"报告样本总数超过限制。")?;
        require((1..=manifest::MAX_ENTRIES).contains(&self.targets.len()) && self.run.as_ref().is_none_or(|(_,start,end)|start<=end),"批次报告身份或时间范围无效。")?;
        let mut targets=Vec::new();
        let mut groups:Vec<(&str,Vec<usize>)>=Vec::new();
        for (index,t) in self.targets.iter().enumerate(){
            let id=&t.entry.rule_id;
            require(t.context["document"]["expectedToken"]==catalog.token && t.context["document"]["ruleId"]==*id &&
                t.context["document"]["kind"]==t.examples["kind"] && t.state!="Running","报告目标不属于同一登记规则快照。")?;
            let outcomes=t.outcomes.clone().unwrap_or_else(||t.samples().iter().map(|sample|json!({
                "name":sample["name"],"expectedMatch":sample["expectedMatch"],"actual":null,"meetsExpectation":null,
                "reason":format!("没有已确认的本次结果：{}",t.state)})).collect());
            let complete=matches!(t.state,"Passed"|"Failed");
            if complete || t.state=="Unknown" {
                let (actual,_)=verdict(t.samples(),json!({"outcomes":outcomes,"complete":complete,"allPassed":t.state=="Passed"}))?;
                require(actual==t.state && self.run.is_some(),"目标状态不能由这些样本结果证明。")?;
            } else {
                require(t.outcomes.is_none() && (t.state=="NotRun" || self.run.is_some() && matches!(t.state,"Cancelled"|"Error")),
                    "目标状态不完整。")?;
            }
            targets.push(json!({"index":index,"ruleId":id,"ruleName":catalog.rules[id]["name"],
                "sourcePath":t.entry.examples_file,"sourceHash":t.source_hash,"ruleSnapshotToken":catalog.token,
                "expression":t.examples["expression"],"kind":t.examples["kind"],"interpretationKey":t.examples["interpretationKey"],
                "interpretation":t.interpretation,"state":t.state,"complete":complete,"allPassed":t.state=="Passed","outcomes":outcomes}));
            if let Some((_,indices))=groups.iter_mut().find(|(key,_)|*key==id.as_str()){indices.push(index)}
            else {groups.push((id,vec![index]));}
        }
        let rules=groups.iter().map(|(id,indices)|json!({"ruleId":id,"targetIndices":indices,
            "plannedTargets":indices.len(),"plannedSamples":indices.iter().map(|&i|self.targets[i].samples().len()).sum::<usize>(),
            "complete":indices.iter().all(|&i|targets[i]["complete"]==true),
            "allPassed":indices.iter().all(|&i|targets[i]["allPassed"]==true),
            "notRun":indices.iter().filter(|&&i|self.targets[i].state=="NotRun").count(),
            "unresolved":indices.iter().filter(|&&i|targets[i]["complete"]!=true).count()})).collect::<Vec<_>>();
        let run=self.run.as_ref();
        let bytes=manifest::report_json(&json!({"kind":"file-search-example-suite-report","format":1,"capturedAt":now(),
            "manifestHash":self.hash,"runId":run.map(|v|&v.0),"started":run.map(|v|&v.1),"ended":run.map(|v|&v.2),
            "plannedTargets":targets.len(),"plannedSamples":self.targets.iter().map(|t|t.samples().len()).sum::<usize>(),
            "plannedRules":rules.len(),"complete":targets.iter().all(|t|t["complete"]==true),
            "allPassed":targets.iter().all(|t|t["allPassed"]==true),"wholeTableCountingVerified":false,
            "scope":"仅显式样例的匹配决策；不证明148条整表次数、定位、导出或历史快照兼容。不是可导入的通过凭据。",
            "rules":rules,"targets":targets}))?.into_bytes();
        require(bytes.len()<=8*1024*1024,"批次报告超过8MiB，未截断目标或样本。")?;
        Ok(bytes)
    }
}


#[cfg(test)]
mod tests {
    #[test]
    fn moved_inputs_and_install_tree_remain_protected(){
        let entries=[Entry{rule_id:"a".into(),examples_file:r"D:\gone\É.json".into()}];
        let check=|p:&str|ensure_new_target(Path::new(p),&entries,Some(Path::new(r"D:\清单.json")),Path::new(r"\\?\D:\App"));
        for path in [r"d:\gone\é.JSON",r"d:\a\..\清单.JSON",r"d:\APP\sub\x.json","x.json"]{
            assert!(check(path).is_err(),"{path}");
        }
        assert!(check(r"D:\App2\x.json").is_ok());
    }

    use super::*;
    fn sample()->Value {json!({"name":"甲","expectedMatch":true})}
    fn reply(actual:&str,verdict:Value,complete:bool,passed:bool)->Value {
        json!({"outcomes":[{"name":"甲","expectedMatch":true,"actual":actual,"meetsExpectation":verdict}],
            "complete":complete,"allPassed":passed})
    }
    #[test]
    fn verdict_rejects_inconsistent_and_incomplete_claims(){
        let samples=[sample()];
        for (status,hit,complete,passed,state) in [
            ("Matched",json!(true),true,true,"Passed"),("NotMatched",json!(false),true,false,"Failed"),
            ("Undetermined",Value::Null,false,false,"Unknown")
        ]{
            let valid=reply(status,hit,complete,passed);
            assert_eq!(verdict(&samples,valid.clone()).unwrap().0,state);
            let mut invalid=valid.clone();invalid["allPassed"]=json!(!passed);
            assert!(verdict(&samples,invalid).is_err());
            let mut invalid=valid.clone();invalid["outcomes"][0]["name"]=json!("乙");
            assert!(verdict(&samples,invalid).is_err());
            let mut invalid=valid;invalid["outcomes"][0]["meetsExpectation"]=json!(!passed);
            assert!(verdict(&samples,invalid).is_err());
        }
        assert!(verdict(&samples,json!({"outcomes":[]})).is_err());
    }
    #[test]
    fn unrun_and_cancelled_targets_never_pass_or_lose_planned_rows(){
        let token="A".repeat(64);
        let catalog=Catalog{token:token.clone(),choices:vec![],labels:HashMap::new(),
            rules:HashMap::from([("r".into(),json!({"name":"采购"}))])};
        let target=|i|Target{entry:Entry{rule_id:"r".into(),examples_file:format!("D:/qa/{i}.json")},
            label:"采购".into(),source_hash:"C".repeat(64),context:json!({"document":{"kind":"Name","ruleId":"r","expectedToken":token}}),
            examples:json!({"examples":[sample()],"kind":"Name","expression":"甲","interpretationKey":"d".repeat(64)}),
            interpretation:"{}".into(),state:"NotRun",outcomes:None};
        let mut suite=Suite::new("B".repeat(64),vec![target(0),target(1)]);
        let report=||report_transfer::parse(&suite.report(&catalog).unwrap()).unwrap();
        let initial=report();
        assert_eq!(initial["rules"][0]["notRun"],2);
        assert_eq!(initial["plannedSamples"],2);
        assert_eq!(initial["allPassed"],false);
        suite.run=Some((new_guid().unwrap(),now(),now()));
        suite.targets[0].state="Cancelled";
        let stopped=report_transfer::parse(&suite.report(&catalog).unwrap()).unwrap();
        assert_eq!(stopped["rules"][0]["unresolved"],2);
        assert_eq!(stopped["wholeTableCountingVerified"],false);
        suite.targets[0].state="Running";
        assert!(suite.report(&catalog).is_err());
        suite.targets[0].state="Passed";
        assert!(suite.report(&catalog).is_err());
        suite.targets[0].state="NotRun";
        suite.targets[1].context["document"]["expectedToken"]=json!("Z");
        assert!(suite.report(&catalog).is_err());
    }
    #[test]
    fn saved_source_kind_is_not_substituted(){
        let r=json!({"bodyTextSource":{"encoding":"Utf8"},"condition":{"includeFileName":true}});
        assert!(interpretation(&r,"Name","All").is_err());
        let body:Value=serde_json::from_str(&interpretation(&r,"Content","WindowsOnly").unwrap()).unwrap();
        assert_eq!(body.get("nameScope"),Some(&Value::Null));
        assert_eq!(body.get("legacyLikeProfile"),Some(&Value::Null));
        assert_eq!(body["includeFileName"],true);
        assert_eq!(body["textLineEndings"],"WindowsOnly");
    }
}
