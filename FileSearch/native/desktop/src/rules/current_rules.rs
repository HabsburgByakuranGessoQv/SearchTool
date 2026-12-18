//! Validate current-content results against the frozen scan, never the live form.
use super::{Result, count, require};
use serde_json::Value;
use std::collections::HashSet;

const INVALID:&str="暂时无法确认当前内容，请重新读取。";

// The three states form an ordered set for conjunction (min) and disjunction (max).
#[derive(Clone,Copy,PartialEq,Eq,PartialOrd,Ord)]
enum Outcome { No, Unknown, Yes }
impl Outcome {
    fn parse(value:&Value)->Result<Self>{
        match value.as_str() {
            Some("Matched")=>Ok(Self::Yes),
            Some("NotMatched")=>Ok(Self::No),
            Some("Undetermined")=>Ok(Self::Unknown),
            _=>Err(INVALID.into()),
        }
    }
    fn label(self)->&'static str {
        match self {Self::Yes=>"符合",Self::No=>"不符合",Self::Unknown=>"待确认"}
    }
}

pub(super) fn status(request:&Value,page:&Value,scope:Option<&str>)->Result<String>{
    let all=match request["ruleRelation"].as_str(){
        Some("All")=>true,Some("Any")=>false,_=>return Err(INVALID.into()),
    };
    let required=request["requireContentAndAnyRule"].as_bool().ok_or(INVALID)?;
    let content=!request["content"].is_null();
    let rules=request["selectedRules"].as_array().ok_or(INVALID)?;
    require(!required || (!all && content && !rules.is_empty()),INVALID)?;
    let mut ids=Vec::new();
    if content {ids.push("");}
    for rule in rules {
        ids.push(rule["id"].as_str().filter(|id|!id.trim().is_empty()).ok_or(INVALID)?);
    }
    let allowed=ids.iter().copied().collect::<HashSet<_>>();
    let results=page["currentRuleResults"].as_array().ok_or(INVALID)?;
    require((1..=64).contains(&ids.len()) && allowed.len()==ids.len() && ids.len()==results.len() &&
        scope.is_none_or(|id|allowed.contains(id)),INVALID)?;
    let grouped=page["alternativeGrouping"].as_bool().ok_or(INVALID)?;
    let fallback=page["alternativeFallback"].as_bool().ok_or(INVALID)?;
    require(!(grouped && fallback) && (!(grouped || fallback) || page["provider"]=="document:segments-v1"),INVALID)?;
    let rows=page["locations"].as_array().ok_or(INVALID)?;
    let mut attribution=Vec::new();
    for row in rows {
        let mut attributed=HashSet::new();
        for hit in [row,&row["alternative"]].into_iter().filter(|h|!h.is_null()) {
            let list=hit["ruleIds"].as_array().ok_or(INVALID)?;
            require(!list.is_empty(),INVALID)?;
            let mut unique=HashSet::new();
            for id in list {
                let id=id.as_str().ok_or(INVALID)?;
                require(allowed.contains(id) && unique.insert(id),INVALID)?;
                attributed.insert(id);
            }
        }
        require(!row.is_null() && (grouped || row["alternative"].is_null()) &&
            scope.is_none_or(|id|attributed.contains(id)),INVALID)?;
        attribution.push(attributed);
    }
    let mut combined=if all {Outcome::Yes} else {Outcome::No};
    let mut first=Outcome::Yes;
    let mut selected=None;
    for (result,id) in results.iter().zip(ids) {
        require(result["ruleId"]==id,INVALID)?;
        let outcome=Outcome::parse(&result["match"])?;
        let n=count(result,"matchCount")?;
        let complete=result["countComplete"].as_bool().ok_or(INVALID)?;
        let seen=attribution.iter().filter(|set|set.contains(id)).count() as u64;
        require(n<=i64::MAX as u64 && (seen<=n || (fallback && n==0 && !complete) ||
            (grouped && scope!=Some(id) && n>0)),INVALID)?;
        if scope==Some(id) {selected=Some(outcome);}
        if required && id.is_empty() {first=outcome;}
        else if all {combined=combined.min(outcome);}
        else {combined=combined.max(outcome);}
    }
    combined=combined.min(first);
    require(Outcome::parse(&page["currentMatch"])?==combined,INVALID)?;
    let label=if selected.is_some() {"当前规则"} else {"当前结果"};
    let partial=match page["coverage"].as_str(){
        Some("Complete")=>"",Some("Partial")=>"（仅已读取部分）",_=>return Err(INVALID.into()),
    };
    let notice=if fallback {" · 原值与显示值可能分别计数，命中次数未确定"} else {""};
    Ok(format!("{label}：{}{partial}{notice}",selected.unwrap_or(combined).label()))
}

use super::{field, preview_basis::{is_hash,utf8_offset}, selected_context::{Anchor,Pair,Scope}};
use serde_json::json;

#[derive(Clone,PartialEq,Eq,serde::Serialize)]
pub(super) struct Mark {
    request:String,
    facts:String,
    pub anchor:Option<Anchor>,
}

pub(super) fn fingerprint(value:&Value)->Result<String> {
    // Local comparison only. Host layout hashes are opaque and must never be derived from this.
    let bytes=serde_json::to_string(value)?.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<_>>();
    super::package_entry::sha256(bytes.as_slice(),bytes.len() as u64)
}

pub(super) struct Session {
    page:Value,
    index:usize,
    mark:Mark,
    note:String,
    pairs:Vec<(Anchor,Option<Pair>)>,
}

pub(super) struct View {
    pub ranges: std::sync::Arc<[std::ops::Range<u64>]>,
    pub text:String, pub selection:(i32,i32), pub note:String, pub label:String,
    pub offset:u64, pub more:bool, pub pair:Option<Pair>, pub mark:Mark,
    pub hash:String, pub provider:String, pub layout:String, pub coverage:String,
}

pub(super) struct Target<'a> {
    pub request:&'a Value, pub job:&'a str, pub item:&'a str, pub sequence:u64, pub rule:Option<&'a str>,
}

impl Target<'_> {
    fn key(&self)->Value {
        json!({"jobId":self.job,"itemId":self.item,"sequence":self.sequence,"currentRules":true})
    }

    fn page(&self,prior:Option<&Session>,cursor:Option<(u64,u64)>,backward:bool,
        read:&mut impl FnMut(&str,Value)->Result<Value>)->Result<Session>{
        let mut payload=self.key();
        payload["ruleId"]=json!(self.rule);
        payload["pageSize"]=json!(32);
        payload["backward"]=json!(backward);
        let request=fingerprint(self.request)?;
        if let Some(old)=prior {
            require(request==old.mark.request,INVALID)?;
            old.bind(&mut payload);
        }
        if let Some((offset,length))=cursor {
            require(prior.is_some(),INVALID)?;
            payload["cursor"]=json!({"offset":offset,"length":length});
        }
        let page=read("navigateHits",payload)?;
        let note=status(self.request,&page,self.rule)?;
        let provider=field(&page,"provider")?;
        require(matches!(provider,"text"|"document:segments-v1") && is_hash(field(&page,"sourceHash")?) &&
            is_hash(field(&page,"layoutHash")?) && page["scanLayoutComparison"]=="Unknown" &&
            page["resolvedAnchor"].is_null(),INVALID)?;
        let facts=fingerprint(&json!([self.job,self.item,self.sequence,self.rule,page["sourceHash"],provider,
            page["layoutHash"],page["coverage"],page["eligibleCount"],page["alternativeGrouping"],
            page["alternativeFallback"],page["currentMatch"],page["currentRuleResults"]]))?;
        require(prior.is_none_or(|p|p.mark.facts==facts),INVALID)?;
        let rows=page["locations"].as_array().ok_or(INVALID)?;
        let n=count(&page,"eligibleCount")?;
        let previous=page["hasPrevious"].as_bool().ok_or(INVALID)?;
        let next=page["hasNext"].as_bool().ok_or(INVALID)?;
        require(rows.len()<=32 && (rows.len() as u64)<=n && n<=i64::MAX as u64 &&
            (cursor.is_some() || (if backward {!next && previous==(n>rows.len() as u64)}
                else {!previous && next==(n>rows.len() as u64)}) && (n==0)==rows.is_empty()),INVALID)?;
        let rules=page["currentRuleResults"].as_array().ok_or(INVALID)?.iter()
            .filter_map(|r|r["ruleId"].as_str().map(str::to_owned)).collect::<HashSet<_>>();
        let scope=Scope{id:self.rule,label:"当前规则",rules:&rules};
        let mut pairs=Vec::new();
        let mut words=0;
        let mut last=None;
        for row in rows {
            let (anchor,pair,length)=Anchor::current(row,&scope,provider=="document:segments-v1",page["alternativeGrouping"]==true)?;
            let pos=anchor.primary();
            words+=length;
            require(words<=32768 && last.is_none_or(|p|p<pos) &&
                cursor.is_none_or(|p|if backward {pos<p} else {pos>p}),INVALID)?;
            last=Some(pos);
            pairs.push((anchor,pair));
        }
        let index=if backward {pairs.len().saturating_sub(1)} else {0};
        let mark=Mark{request,facts,anchor:pairs.get(index).map(|v|v.0)};
        Ok(Session{page,index,mark,note,pairs})
    }

    pub fn restore(&self,mark:&Mark,mut read:impl FnMut(&str,Value)->Result<Value>)->Result<Session>{
        require(fingerprint(self.request)?==mark.request,INVALID)?;
        let mut session=self.page(None,None,false,&mut read)?;
        require(session.mark.facts==mark.facts,INVALID)?;
        if let Some(anchor)=mark.anchor {
            let (offset,length)=anchor.primary();
            if !session.pairs.iter().any(|p|p.0.primary()==anchor.primary()) {
                let cursor=if length>1 {(offset,length-1)} else {(offset.checked_sub(1).ok_or(INVALID)?,i32::MAX as u64)};
                session=self.page(Some(&session),Some(cursor),false,&mut read)?;
            }
            let mut primary=anchor;
            primary.displayed=false;
            session.index=session.pairs.iter().position(|p|p.0==primary).ok_or(INVALID)?;
            require(!anchor.displayed || session.pair().is_some(),INVALID)?;
            session.mark.anchor=Some(anchor);
        } else {require(session.pairs.is_empty(),INVALID)?;}
        Ok(session)
    }

    pub fn step(&self,slot:&mut Option<Session>,backward:bool,alternative:Option<(Anchor,String,String)>,
        mut read:impl FnMut(&str,Value)->Result<Value>)->Result<Option<View>> {
        let mut replacement=None;
        let (index,displayed)=if let Some((anchor,layout,coverage))=alternative {
            let old=slot.as_ref().ok_or(INVALID)?;
            require(old.mark.anchor==Some(anchor) && old.pair().is_some() &&
                old.page["layoutHash"]==layout && old.page["coverage"]==coverage,INVALID)?;
            (old.index,!anchor.displayed)
        } else if let Some(old)=slot.as_ref().filter(|p|!p.pairs.is_empty()) {
            let next=if backward {old.index.checked_sub(1)} else {(old.index+1<old.pairs.len()).then_some(old.index+1)};
            if let Some(index)=next {(index,false)} else {
                let edge=old.page[if backward {"hasPrevious"} else {"hasNext"}]==true;
                if !edge && old.page["coverage"]=="Partial" {return Ok(None);}
                let cursor=edge.then(||old.pairs[old.index].0.primary());
                let new=self.page(Some(old),cursor,backward,&mut read)?;
                if new.pairs.is_empty() {return Ok(None);}
                let index=new.index;
                replacement=Some(new);
                (index,false)
            }
        } else {
            let new=self.page(None,None,backward,&mut read)?;
            let index=new.index;
            replacement=Some(new);
            (index,false)
        };
        let session=replacement.as_ref().or(slot.as_ref()).ok_or(INVALID)?;
        require(session.mark.request==fingerprint(self.request)?,INVALID)?;
        let mut payload=self.key();
        session.bind(&mut payload);
        payload["layoutRuleId"]=json!(self.rule);
        let mut mark=session.mark.clone();
        mark.anchor=session.pairs.get(index).map(|p|{let mut a=p.0;a.displayed=displayed;a});
        let mut selection=(0,0);
        let mut offset=0;
        let mut length=16384;
        let mut context=None;
        let mut label="当前没有可显示的命中位置。".to_string();
        if let Some(anchor)=mark.anchor {
            let row=&session.page["locations"][index];
            let hit=if displayed {&row["alternative"]} else {row};
            let (pos,len)=anchor.selected();
            offset=count(hit,"contextOffset")?;
            let text=field(hit,"contextText")?;
            length=text.encode_utf16().count().max(2);
            let start=pos.checked_sub(offset).ok_or(INVALID)?;
            selection=(utf8_offset(text,start).ok_or(INVALID)? as i32,utf8_offset(text,start+len).ok_or(INVALID)? as i32);
            context=Some(text);
            label=format!("当前词语位置 · {}",hit["location"].as_str().map(str::to_owned).unwrap_or_else(||format!("字符 {}",pos+1)));
        }
        payload["offset"]=json!(offset);
        payload["characters"]=json!(length);
        let reply=read("preview",payload)?;
        let text=field(&reply,"text")?;
        require(reply["contentStatus"]=="Available" && reply["sourceChanged"]==false &&
            reply["layoutChanged"]!=true && reply["partialReadBoundary"]!=true &&
            reply["layoutCoverage"]==session.page["coverage"] && reply["layoutHash"]==session.page["layoutHash"] &&
            count(&reply,"offset")?==offset && text.encode_utf16().count()<=length &&
            context.is_none_or(|c|text.starts_with(c)),INVALID)?;
        let view=View{ranges:crate::detached_text::page_ranges(&session.page,self.rule),text:context.unwrap_or(text).into(),selection,note:session.note.clone(),label,offset,
            more:reply["hasMore"].as_bool().ok_or(INVALID)? || context.is_some_and(|c|c.len()<text.len()),
            pair:session.pairs.get(index).and_then(|p|p.1.clone()),mark:mark.clone(),
            hash:field(&session.page,"sourceHash")?.into(),provider:field(&session.page,"provider")?.into(),
            layout:field(&session.page,"layoutHash")?.into(),coverage:field(&session.page,"coverage")?.into()};
        if replacement.is_some() {*slot=replacement;}
        let session=slot.as_mut().ok_or(INVALID)?;
        session.index=index;
        session.mark=mark;
        Ok(Some(view))
    }
}

impl Session {
    fn bind(&self,payload:&mut Value){
        payload["expectedSourceHash"]=self.page["sourceHash"].clone();
        payload["expectedProvider"]=self.page["provider"].clone();
        payload["expectedLayoutHash"]=self.page["layoutHash"].clone();
    }
    pub fn source(&self)->(&str,&str) {
        (self.page["sourceHash"].as_str().unwrap_or_default(),self.page["provider"].as_str().unwrap_or_default())
    }
    pub fn pair(&self)->Option<Pair> {self.pairs.get(self.index).and_then(|p|p.1.clone())}
    pub fn note(&self)->&str {&self.note}
    pub fn directions(&self)->(bool,bool) {
        super::selected_context::directions(self.page["coverage"]=="Partial",self.index,self.pairs.len(),
            self.page["hasPrevious"]==true,self.page["hasNext"]==true)
    }
    pub fn empty(&self)->bool {self.pairs.is_empty()}
}
