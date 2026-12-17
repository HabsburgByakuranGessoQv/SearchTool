//! Bound FILELIST previews. Only a confirmed request may issue fileListPrepare.
use super::{field, require, package_entry::{hex, sha256}, file_list_selection::{normalize, same, expression, Source}, Result};
use base64::{Engine,engine::general_purpose::STANDARD};
use serde_json::{json,Value};

fn snapshot_digest(encoded:&str)->Result<String>{
    const LIMIT:usize=2*1024*1024;
    require(!encoded.is_empty() && encoded.len()<=LIMIT.div_ceil(3)*4, "词表组合来源过大或为空。")?;
    let raw=STANDARD.decode(encoded)?;
    require((1..=LIMIT).contains(&raw.len()) && STANDARD.encode(&raw)==encoded, "词表组合来源不完整。")?;
    sha256(&raw[..],raw.len() as u64)
}

fn path(row:&Value)->Result<&str>{ field(&row["reference"],"path") }

fn validate_prepared(rule:Value)->Result<Value>{
    require(rule["nameOnly"]!=true && rule["condition"].is_object() && rule["bodyTextSource"].is_null(),
        "词表组合准备结果无效。")?;
    snapshot_digest(field(&rule,"bodyFileListSnapshot")?)?;
    require(serde_json::to_vec(&rule)?.len()+2<=768*1024,"规则集内容过多，请减少不再使用的词条。")?;
    Ok(rule)
}

fn reduce(request:&mut Value, original:&Saved, extra:&Saved, paths:&[String],
    mut call:impl FnMut(&str,Value)->Result<Value>)->Result<()> {
    let exact=original.exact;
    require(exact==extra.exact,"词表路径解释不一致，请重新预览。")?;
    let used=|p:&str|paths.iter().any(|q|same(p,q,exact));
    for row in extra.view["sources"].as_array().unwrap(){
        let p=path(row)?;
        require(original.source(p).is_none() && used(p),"新增词表重复或未被使用。")?;
    }
    let rows=original.view["sources"].as_array().unwrap();
    let keep=rows.iter().filter(|s|used(path(s).unwrap())).collect::<Vec<_>>();
    require(keep.len()<rows.len(),"词表内容合计过大，请分为多个规则集；原规则未改变。")?;
    if keep.is_empty(){
        request["snapshot"]=extra.snapshot.clone().into();
        request["expectedSha256"]=extra.view["sha256"].clone();
        request["additionalSnapshot"]=Value::Null;
    } else {
        let expr=keep.iter().map(|s|format!("FILELIST \"{}\"",path(s).unwrap())).collect::<Vec<_>>().join(" OR ");
        let reduced=validate_prepared(call("fileListRevise",json!({"snapshot":original.snapshot,
            "expectedSha256":original.view["sha256"],"expression":expr,"wildcards":original.view["wildcards"]}))?)?;
        let encoded=field(&reduced,"bodyFileListSnapshot")?;
        let view=Saved::inspect(encoded,call("fileListInspect",json!({"snapshot":encoded}))?)?;
        require(view.exact==exact && view.view["expression"]==expr && view.view["wildcards"]==original.view["wildcards"] &&
            view.view["outerOptions"]==original.view["outerOptions"] && view.view["sources"]==json!(keep),
            "保留的词表内容或设置无法确认，原规则未改变。")?;
        request["snapshot"]=encoded.into();
        request["expectedSha256"]=view.view["sha256"].clone();
    }
    Ok(())
}

#[derive(Clone)]
pub struct Saved {
    snapshot:String,
    pub view:Value,
    pub exact:bool,
}

impl Saved {
    pub fn inspect(encoded:&str,view:Value)->Result<Self>{
        require(snapshot_digest(encoded)?==field(&view,"sha256")?, "已保存词表的来源摘要不一致。")?;
        let exact=view.get("exactPaths").map_or(Some(false),Value::as_bool).ok_or("词表路径比较方式无效。")?;
        let raw:Value=serde_json::from_slice(&STANDARD.decode(encoded)?)?;
        let version=field(&raw,"format")?.strip_prefix("filesearch.reference-filelists/v");
        require(if exact {matches!(version,Some("2"|"4"|"6"))} else {matches!(version,Some("1"|"5"|"7"))},
            "词表组合来源的路径解释不一致。")?;
        let sources=view["sources"].as_array().ok_or("词表组合缺少来源。")?;
        require((1..=16).contains(&sources.len()) && view["wildcards"].is_boolean() &&
            (1..=4096).contains(&field(&view,"expression")?.encode_utf16().count()), "词表组合内容无效。")?;
        for (i,row) in sources.iter().enumerate(){
            let p=path(row)?;
            require(normalize(p)?==p && hex(field(&row["reference"],"previewSha256")?) &&
                !sources[..i].iter().any(|r|same(path(r).unwrap(),p,exact)), "保存来源路径或摘要无效。")?;
        }
        Ok(Self{snapshot:encoded.to_owned(),view,exact})
    }
    pub fn source(&self,p:&str)->Option<&Value>{
        self.view["sources"].as_array()?.iter().find(|row|same(path(row).unwrap(),p,self.exact))
    }
}

pub struct Review {
    query:Value,
    paths:Vec<String>,
    saved:Option<Saved>,
}

impl Review {
    pub fn matches_query(&self,text:&str,wildcards:bool,outer:&Value)->bool {
        self.query["expression"]==text && self.query["wildcards"]==wildcards && &self.query["outerOptions"]==outer
    }
    pub fn discover(text:&str,wildcards:bool,outer:Value,saved:Option<Saved>,
        mut call:impl FnMut(&str,Value)->Result<Value>)->Result<Self>{
        require((1..=4096).contains(&text.encode_utf16().count()),"请填写有效组合条件。")?;
        let query=json!({"expression":text,"wildcards":wildcards,"outerOptions":outer,
            "legacyPaths":saved.as_ref().is_some_and(|s|!s.exact)});
        let found=call("fileListDiscover",query.clone())?;
        let rows=found.as_array().ok_or("无法核对词表路径。")?;
        require((1..=16).contains(&rows.len()),"请核对 1 至 16 份词表。")?;
        let mut paths:Vec<String>=vec![];
        for row in rows {
            let p=row.as_str().ok_or("词表路径无效。")?;
            require(normalize(p)?==p && !paths.iter().any(|old|same(old,p,query["legacyPaths"]!=true)), "词表路径重复或未规范化。")?;
            paths.push(p.to_owned());
        }
        Ok(Self{query,paths,saved})
    }
    pub fn selections(&self)->Vec<Value>{
        self.paths.iter().map(|p|self.saved.as_ref().and_then(|s|s.source(p)).cloned().unwrap_or_else(||
            json!({"reference":{"path":p,"encoding":"Automatic","matchWholeName":true,"previewSha256":null},
                "wildcards":false,"requireAll":false,"normalizeQuotes":false}))).collect()
    }

    pub fn prepare(&self,mut rows:Vec<Value>,confirmed:bool,reread:bool,
        mut call:impl FnMut(&str,Value)->Result<Value>)->Result<Value>{
        require(confirmed && rows.len()==self.paths.len(),"请重新核对全部来源。")?;
        let mut added=Vec::new();
        for (i,(row,p)) in rows.iter_mut().zip(&self.paths).enumerate(){
            let saved=self.saved.as_ref().and_then(|s|s.source(p));
            if let Some(original)=saved {
                require(path(row)?==path(original)? && (reread || row["reference"]==original["reference"]),
                    "已保存来源发生变化，请重新核对。")?;
            } else {
                require(path(row)?==p && row["reference"]["previewSha256"].is_null(),"新增词表来源发生变化。")?;
                added.push(i);
            }
            if reread {row["reference"]["previewSha256"]=Value::Null;}
        }
        let mut request=self.query.clone();
        let Some(saved)=self.saved.as_ref().filter(|_|!reread) else{
            request["sources"]=Value::Array(rows);
            return validate_prepared(call("fileListPrepare",request)?);
        };
        let mut extra=Value::Null;
        let mut added_view=None;
        if !added.is_empty(){
            let items=added.iter().map(|&i|Source{path:self.paths[i].clone(),all:false}).collect::<Vec<_>>();
            request["expression"]=expression("",&items)?.into();
            request["sources"]=Value::Array(added.iter().map(|&i|rows[i].clone()).collect());
            let prepared=validate_prepared(call("fileListPrepare",request)?)?;
            extra=prepared["bodyFileListSnapshot"].clone();
            let view=call("fileListInspect",json!({"snapshot":extra}))?;
            let verified=Saved::inspect(extra.as_str().ok_or("新增词表未能完整读取。")?,view)?;
            require(verified.exact==saved.exact && verified.view["sources"].as_array().unwrap().len()==added.len(),"新增词表数目发生变化。")?;
            for i in added {
                let row=verified.source(&self.paths[i]).ok_or("新增词表身份无法确认。")?;
                rows[i]["reference"]["previewSha256"]=row["reference"]["previewSha256"].clone();
            }
            added_view=Some(verified);
        }
        let mut revision=json!({"snapshot":saved.snapshot,"expectedSha256":saved.view["sha256"],
            "expression":self.query["expression"],"wildcards":self.query["wildcards"],"sources":rows,
            "changeOuterOptions":true,"outerOptions":self.query["outerOptions"],"additionalSnapshot":extra});
        const MAX:usize=1024*1024-4096;
        if let Some(added)=added_view.filter(|_|serde_json::to_vec(&revision).map_or(true,|v|v.len()>MAX)){
            reduce(&mut revision,saved,&added,&self.paths,&mut call)?;
            require(serde_json::to_vec(&revision)?.len()<=MAX,"词表内容合计过大，请分为多个规则集；原规则未改变。")?;
        }
        validate_prepared(call("fileListRevise",revision)?)
    }
}

pub fn replace_body(original:&Value,candidate:&Value)->Result<Value>{
    require(original["nameOnly"]!=true && original["bodyFileListSnapshot"].is_string() &&
        candidate["condition"].is_object() && candidate["bodyTextSource"].is_null() && candidate["nameOnly"]!=true,
        "词表组合缺少已保存的来源，无法替换。")?;
    snapshot_digest(field(candidate,"bodyFileListSnapshot")?)?;
    let mut result=original.clone();
    // RuleSet.BodyTextSource is omitted when null. The save receipt compares full JSON objects.
    result.as_object_mut().ok_or("原规则结构无效。")?.remove("bodyTextSource");
    result["bodyFileListSnapshot"]=candidate["bodyFileListSnapshot"].clone();
    result["condition"]=candidate["condition"].clone();
    for key in ["includeFileName","includeFolderPath","bodyLines","bodyLineByLine"] {
        if let Some(value)=original["condition"].get(key){result["condition"][key]=value.clone();}
        else {result["condition"].as_object_mut().unwrap().remove(key);}
    }
    Ok(result)
}

#[cfg(test)]
mod tests {
    use super::*;
    const SNAP:&str="eyJmb3JtYXQiOiJmaWxlc2VhcmNoLnJlZmVyZW5jZS1maWxlbGlzdHMvdjIifQ==";
    fn prepared()->Value{json!({"bodyFileListSnapshot":SNAP,"condition":{"type":"Words"}})}
    fn view(p:&str)->Value{
        json!({"expression":"test","wildcards":false,"exactPaths":true,"sha256":snapshot_digest(SNAP).unwrap(),
            "sources":[{"reference":{"path":p,"previewSha256":"A".repeat(64),"encoding":"Automatic"},
                "wildcards":false,"requireAll":false,"normalizeQuotes":false}]})
    }
    fn review(added:bool)->Review{
        let saved=Saved::inspect(SNAP,view(r"C:\甲")).unwrap();
        Review::discover("test",false,Value::Null,Some(saved),|cmd,_|{
            assert_eq!(cmd,"fileListDiscover");
            Ok(if added {json!([r"C:\甲",r"D:\乙"])} else {json!([r"C:\甲"])})
        }).unwrap()
    }
    #[test]
    fn saved_only_never_reads_sources_unless_explicitly_requested(){
        let r=review(false);
        let mut rows=r.selections();
        rows[0]["requireAll"]=json!(true);
        r.prepare(rows.clone(),true,false,|cmd,request|{
            assert_eq!(cmd,"fileListRevise");
            assert_eq!(request["sources"],json!(rows));
            assert!(request["additionalSnapshot"].is_null());
            Ok(prepared())
        }).unwrap();
        r.prepare(rows,true,true,|cmd,request|{
            assert_eq!(cmd,"fileListPrepare");
            assert!(request["sources"][0]["reference"]["previewSha256"].is_null());
            Ok(prepared())
        }).unwrap();
    }
    #[test]
    fn mixed_sources_bind_added_snapshot_before_revision(){
        let r=review(true);
        let mut commands=vec![];
        r.prepare(r.selections(),true,false,|cmd,payload|{
            commands.push(cmd.to_owned());
            match cmd {
                "fileListPrepare"=>{
                    assert_eq!(payload["sources"].as_array().unwrap().len(),1);
                    assert_eq!(payload["expression"],r#"FILELIST "D:\乙""#);
                    Ok(prepared())
                }
                "fileListInspect"=>Ok(view(r"D:\乙")),
                "fileListRevise"=>{
                    assert_eq!(payload["sources"][1]["reference"]["previewSha256"],"A".repeat(64));
                    assert_eq!(payload["additionalSnapshot"],SNAP);
                    Ok(prepared())
                }
                _=>panic!()
            }
        }).unwrap();
        assert_eq!(commands,["fileListPrepare","fileListInspect","fileListRevise"]);
    }
    #[test]
    fn review_requires_matching_expression_and_outer_options(){
        let r=review(true);
        assert!(r.matches_query("test",false,&Value::Null));
        assert!(!r.matches_query("changed",false,&Value::Null));
        assert!(!r.matches_query("test",true,&Value::Null));
        assert!(!r.matches_query("test",false,&json!({"legacyLikeProfile":1})));
    }
    #[test]
    fn confirmation_and_snapshot_identity_are_required(){
        let r=review(true);
        assert!(r.prepare(r.selections(),false,false,|_,_|panic!()).is_err());
        let mut rows=r.selections();
        rows[1]["reference"]["path"]=json!(r"C:\other");
        assert!(r.prepare(rows,true,false,|_,_|panic!()).is_err());
        assert!(Saved::inspect("YWJk",view(r"C:\甲")).is_err());
        assert!(r.prepare(r.selections(),true,false,|cmd,_|match cmd{
            "fileListPrepare"=>Ok(prepared()),
            "fileListInspect"=>Ok(view(r"C:\wrong")),
            _=>panic!("unverified revision")
        }).is_err());
    }
    #[test]
    fn replacement_retains_name_fields_and_body_scope(){
        let original=json!({"id":"saved","name":"名称","bodyFileListSnapshot":"YWJk","nameScope":"FullPath",
            "condition":{"type":"Words","bodyLines":[2,3],"includeFileName":true}});
        let candidate=json!({"id":"new","name":"other","bodyFileListSnapshot":SNAP,"condition":{"type":"Any","bodyLineByLine":true}});
        let result=replace_body(&original,&candidate).unwrap();
        for key in ["name","id","nameScope"]{assert_eq!(result[key],original[key]);}
        assert_eq!(result["condition"],json!({"type":"Any","bodyLines":[2,3],"includeFileName":true}));
        assert_eq!(result["bodyFileListSnapshot"],SNAP);
        assert!(result.get("bodyTextSource").is_none());
    }

    #[test]
    fn revision_reduction_checks_every_retained_setting(){
        let mut old=view(r"C:\甲");
        old["sources"].as_array_mut().unwrap().push(view(r"C:\乙")["sources"][0].clone());
        let saved=Saved::inspect(SNAP,old).unwrap();
        let extra=Saved::inspect(SNAP,view(r"C:\新")).unwrap();
        let mut request=json!({"additionalSnapshot":SNAP});
        reduce(&mut request,&saved,&extra,&[r"C:\新".into()],|_,_|panic!()).unwrap();
        assert!(request["additionalSnapshot"].is_null());
        for mutate in [false,true] {
            let mut reduced=view(r"C:\甲");
            reduced["expression"]=json!(r#"FILELIST "C:\甲""#);
            if mutate {reduced["sources"][0]["requireAll"]=json!(true);}
            let mut request=json!({"additionalSnapshot":SNAP});
            let result=reduce(&mut request,&saved,&extra,&[r"C:\甲".into(),r"C:\新".into()],|cmd,_|match cmd{
                "fileListRevise"=>Ok(prepared()),
                "fileListInspect"=>Ok(reduced.clone()),
                _=>panic!()
            });
            assert_eq!(result.is_err(),mutate);
        }
        let mut wrong=view(r"C:\甲");
        wrong["exactPaths"]=json!(false);
        assert!(Saved::inspect(SNAP,wrong).is_err());
        assert!(validate_prepared(json!({"nameOnly":true,"bodyFileListSnapshot":SNAP})).is_err());
    }
}

