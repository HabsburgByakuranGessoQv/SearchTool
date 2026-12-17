//! Verified keyword reports. A physical match belongs to one
//! logical hit; primary/alternative and rule attribution can overlap.
//! Compact bounded relations are sorted, then joined to the term stream.
//! Only the final reset epoch may contribute to counts.
use super::{count,field,require,Result,package_entry::sha256,report_transfer::exact,
    result_report::{next_record,record_valid},result_export::{cancelled,Output}};
use serde_json::{json,Value};
use std::{collections::{BTreeMap,HashMap,HashSet},fs::File,io::{BufReader,Seek,SeekFrom},sync::{Arc,atomic::AtomicBool}};
pub(super) const TRANSFER_LIMIT:u64=512*1024*1024;
const RELATION_LIMIT:usize=262144;
const ATTRIBUTION_LIMIT:usize=1048576;
const MEMORY_LIMIT:usize=64*1024*1024;
const KEYS:[&str;9]=["kind","slot","definition","position","offset","length","roots","word","version"];
const DEF_KEYS:[&str;11]=["text","kind","matchCase","wholeWords","maximumEdits","legacyLikeProfile","visualExpression",
    "referenceCaseExpression","legacyLineLength","firstLine","lastLine"];

fn definition(v:&Value)->Result<Arc<str>>{
    require(exact(v,&DEF_KEYS)&&v["matchCase"].is_boolean()&&v["wholeWords"].is_boolean(),"关键词配置字段无效")?;
    let kind=field(v,"kind")?;
    let length=|key:&str,max:usize,optional:bool|->Result<usize>{
        if optional&&v[key].is_null(){return Ok(0);}
        let n=field(v,key)?.encode_utf16().count();
        require((1..=max).contains(&n),"关键词配置文字无效")?;Ok(n)
    };
    length("text",32768,false)?;length("visualExpression",8192,true)?;length("referenceCaseExpression",8192,true)?;
    let optional=|key:&str,max:u64|->Result<Option<u64>>{
        if v[key].is_null(){return Ok(None);}
        let n=count(v,key)?;require(n<=max,"关键词配置数值无效")?;Ok(Some(n))
    };
    let edits=optional("maximumEdits",32768)?;let profile=optional("legacyLikeProfile",2)?;
    let line_length=optional("legacyLineLength",20480)?;
    let first=optional("firstLine",i32::MAX as u64)?;let last=optional("lastLine",i32::MAX as u64)?;
    require(matches!(kind,"literal"|"fuzzy"|"legacy-pattern"|"visual-pattern")&&
        (kind=="fuzzy")==edits.is_some()&&(profile.is_none()||kind=="fuzzy")&&
        (kind!="fuzzy"||profile.is_some()||edits.is_some_and(|n|n<=3))&&
        (kind=="visual-pattern")==!v["visualExpression"].is_null()&&
        (v["referenceCaseExpression"].is_null()||kind=="visual-pattern")&&
        (line_length.is_none()||kind=="legacy-pattern"&&matches!(line_length,Some(8192|20480)))&&
        first!=Some(0)&&last!=Some(0)&&last.is_none_or(|n|first.is_some_and(|a|a<=n)),"关键词配置组合无效")?;
    Ok(Arc::from(serde_json::to_string(v)?))
}
fn envelope(v:&Value)->Result<&str>{
    require(exact(v,&KEYS)&&v["version"]==1,"关键词证据版本或字段无效")?;
    field(v,"kind")
}
fn blank(v:&Value)->bool{
    ["offset","length","roots"].iter().all(|k|v[*k].as_u64()==Some(0))&&v["word"].is_null()
}
fn slot(v:&Value)->Result<u16>{
    let n=count(v,"slot")?;require(n<1024,"关键词配置编号无效")?;Ok(n as u16)
}
#[derive(Clone,Copy)]
struct Relation{offset:u64,len:u32,ordinal:u32,roots:u64,hash:[u8;32]}
fn key(v:&Value)->Result<(u64,u32)>{
    let offset=count(v,"offset")?;let length=count(v,"length")?;
    require((1..=32768).contains(&length)&&offset<=i64::MAX as u64-length,"关键词物理位置无效")?;
    Ok((offset,length as u32))
}
fn word_hash(s:&str)->Result<[u8;32]>{
    let hash=sha256(s.as_bytes(),s.len() as u64)?;
    let mut bytes=[0u8;32];
    for (i,byte) in bytes.iter_mut().enumerate(){*byte=u8::from_str_radix(&hash[i*2..i*2+2],16)?;}
    Ok(bytes)
}
impl Relation{
    fn new(v:&Value,ordinal:u32)->Result<Self>{
        let (offset,len)=key(v)?;
        Ok(Self{offset,len,ordinal,roots:count(v,"roots")?,hash:word_hash(field(v,"word")?)?})
    }
    fn key(&self)->(u64,u32){(self.offset,self.len)}
}
fn term<'a>(v:&'a Value,root_count:usize,definitions:&BTreeMap<u16,Arc<str>>)->Result<((u64,u32),u16,u64,&'a str)>{
    let slot=slot(v)?;let key=key(v)?;let mask=count(v,"roots")?;let word=field(v,"word")?;
    require(v["definition"].is_null()&&v["position"].is_null()&&definitions.contains_key(&slot)&&
        mask!=0&&(root_count==64||mask>>root_count==0)&&word.encode_utf16().count()==key.1 as usize,"关键词归属或文字无效")?;
    Ok((key,slot,mask,word))
}
#[derive(Clone,Copy)]
struct Attribution{ordinal:u32,word:u32,slot:u16,roots:u64}
#[derive(Default)]
struct Words{ids:HashMap<Arc<str>,u32>,text:Vec<Arc<str>>,bytes:usize}
impl Words{
    fn id(&mut self,word:&str)->Result<u32>{
        if let Some(&id)=self.ids.get(word){return Ok(id);}
        require(self.text.len()<131072&&word.len()+128<=MEMORY_LIMIT-self.bytes,"实际词驻留超过容量，请分批导出")?;
        let id=self.text.len() as u32;let word:Arc<str>=Arc::from(word);
        self.bytes+=word.len()+128;self.ids.insert(word.clone(),id);self.text.push(word);Ok(id)
    }
}
#[derive(Default)]
struct Counter{count:u64,files:u64,last:Option<u32>}
impl Counter{
    fn observe(&mut self,ordinal:u32)->Result<()>{
        if self.last!=Some(ordinal){
            self.count=self.count.checked_add(1).ok_or("关键词次数溢出")?;
            self.files=1;self.last=Some(ordinal);
        }
        Ok(())
    }
    fn merge(&mut self,other:&Self)->Result<()>{
        self.count=self.count.checked_add(other.count).ok_or("关键词次数溢出")?;
        self.files=self.files.checked_add(other.files).ok_or("关键词文件数溢出")?;Ok(())
    }
}

pub(super) type Classify<'a> = dyn FnMut(&[&str]) -> Result<Value> + 'a;

#[derive(Default)]
pub(super) struct OrdinalGroups {
    words: HashMap<Arc<str>,Arc<str>>,
    representatives: HashMap<i32,Vec<Arc<str>>>,
    bytes:usize,
}

impl OrdinalGroups {
    fn classify(classify:&mut Classify<'_>,words:&[&str])->Result<Vec<(i32,usize)>>{
        let response=classify(words)?;
        let rows=response.as_array().filter(|rows|rows.len()==words.len()).ok_or("关键词分组回执数量不符")?;
        let mut groups:Vec<(i32,usize)>=Vec::with_capacity(rows.len());
        for (index,row) in rows.iter().enumerate(){
            require(exact(row,&["hash","first"]),"关键词分组回执字段无效")?;
            let hash=i32::try_from(row["hash"].as_i64().ok_or("关键词分组摘要无效")?)?;
            let first=count(row,"first")? as usize;
            require(first<=index&&(first==index||groups.get(first)==Some(&(hash,first))),"关键词代表词无效")?;
            groups.push((hash,first));
        }
        Ok(groups)
    }

    fn resolve(&mut self,words:impl IntoIterator<Item=Arc<str>>,classify:&mut Classify<'_>,cancel:&AtomicBool)->Result<()>{
        let mut seen=HashSet::new();
        let pending=words.into_iter().filter(|word|!self.words.contains_key(word)&&seen.insert(word.clone()))
            .map(|word|{let units=word.encode_utf16().count();(word,units)}).collect::<Vec<_>>();
        let mut start=0;
        while start<pending.len(){
            cancelled(cancel)?;
            let mut end=start;let mut units=0;
            while end<pending.len()&&end-start<64&&units+pending[end].1<=65536{units+=pending[end].1;end+=1;}
            require(end>start,"关键词分组输入过长")?;
            let chunk=&pending[start..end];
            let refs=chunk.iter().map(|entry|entry.0.as_ref()).collect::<Vec<_>>();
            let groups=Self::classify(classify,&refs)?;
            for (index,&(hash,first)) in groups.iter().enumerate(){
                cancelled(cancel)?;
                let word=&chunk[index].0;
                require(self.words.len()<131072&&word.len()+128<=MEMORY_LIMIT-self.bytes,"关键词别名超过报告容量，请分批导出")?;
                self.bytes+=word.len()+128;
                let representative=if first<index{self.words[&chunk[first].0].clone()}
                else{
                    let bucket=self.representatives.entry(hash).or_default();
                    let mut found=None;
                    for previous in bucket.iter(){
                        let pair=Self::classify(classify,&[previous,word])?;
                        require(pair[0].0==hash&&pair[1].0==hash,"关键词分组身份在报告期间发生变化")?;
                        if pair[1].1==0{found=Some(previous.clone());break;}
                    }
                    found.unwrap_or_else(||{bucket.push(word.clone());word.clone()})
                };
                self.words.insert(word.clone(),representative);
            }
            start=end;
        }
        Ok(())
    }
}

#[derive(Default)]
struct ConfiguredEntry {
    definition:Arc<str>,
    total:Counter,
    variants:BTreeMap<Arc<str>,Counter>,
}

#[derive(Default)]
struct ConfiguredCounts {
    entries:BTreeMap<(u8,Arc<str>),ConfiguredEntry>,
    bytes:usize,
    variants:usize,
}

impl ConfiguredCounts {
    fn entry(&mut self,key:&(u8,Arc<str>),definition:&Arc<str>)->Result<&mut ConfiguredEntry>{
        if !self.entries.contains_key(key){
            let cost=256+key.1.len()+definition.len();
            require(self.entries.len()<65536&&cost<=MEMORY_LIMIT-self.bytes,"配置词种类超过报告容量，请分批导出")?;
            self.bytes+=cost;
            self.entries.insert(key.clone(),ConfiguredEntry{definition:definition.clone(),..Default::default()});
        }
        Ok(self.entries.get_mut(key).unwrap())
    }
    fn variant(&mut self,key:&(u8,Arc<str>),word:&Arc<str>)->Result<&mut Counter>{
        let entry=self.entries.get_mut(key).unwrap();
        if !entry.variants.contains_key(word){
            let cost=128+word.len();
            require(self.variants<131072&&cost<=MEMORY_LIMIT-self.bytes,"实际匹配词超过报告容量，请分批导出")?;
            self.bytes+=cost;self.variants+=1;
            entry.variants.insert(word.clone(),Counter::default());
        }
        Ok(entry.variants.get_mut(word).unwrap())
    }
    fn observe(&mut self,word:&Arc<str>,key:&Arc<str>,definition:&Arc<str>,mut mask:u64,ordinal:u32)->Result<()>{
        while mask!=0{
            let root=mask.trailing_zeros() as u8;mask&=mask-1;
            let key=(root,key.clone());
            self.entry(&key,definition)?.total.observe(ordinal)?;
            self.variant(&key,word)?.observe(ordinal)?;
        }
        Ok(())
    }
    fn merge(&mut self,other:&Self,cancel:&AtomicBool)->Result<()>{
        for (key,source) in &other.entries{
            cancelled(cancel)?;
            self.entry(key,&source.definition)?.total.merge(&source.total)?;
            for (word,counter) in &source.variants{
                cancelled(cancel)?;
                self.variant(key,word)?.merge(counter)?;
            }
        }
        Ok(())
    }
}

struct AttributionCount {
    definition: Arc<str>,
    counter: Counter,
}

#[derive(Default)]
struct Entry{total:Counter,roots:u64,sources:BTreeMap<(u8,Arc<str>),AttributionCount>}
#[derive(Default)]
pub(super) struct Counts{words:BTreeMap<Arc<str>,Entry>,bytes:usize,sources:usize,configured:Option<ConfiguredCounts>}
impl Counts{
    pub fn new(configured:bool)->Self{Self{configured:configured.then(ConfiguredCounts::default),..Default::default()}}
    fn reserve(&mut self,n:usize)->Result<()>{
        require(n<=MEMORY_LIMIT-self.bytes,"关键词统计超过64MiB估算预算，请分批导出")?;
        self.bytes+=n;Ok(())
    }
    fn ensure_word(&mut self,word:&Arc<str>)->Result<()>{
        if !self.words.contains_key(word){
            require(self.words.len()<131072,"实际词种类超过容量")?;self.reserve(256+word.len())?;
            self.words.insert(word.clone(),Entry::default());
        }
        Ok(())
    }
    fn source(&mut self,word:&Arc<str>,key:&(u8,Arc<str>),definition:&Arc<str>)->Result<&mut Counter>{
        self.ensure_word(word)?;
        if !self.words[word].sources.contains_key(key){
            let bytes = if key.1 == *definition { key.1.len() } else { key.1.len() + definition.len() };
            require(self.sources<131072,"关键词配置归属数量超过容量")?;self.reserve(192+bytes)?;
            self.sources+=1;
            self.words.get_mut(word).unwrap().sources.insert(key.clone(),
                AttributionCount{definition:definition.clone(),counter:Counter::default()});
        }
        Ok(&mut self.words.get_mut(word).unwrap().sources.get_mut(key).unwrap().counter)
    }
    fn observe(&mut self,word:&Arc<str>,key:&Arc<str>,definition:&Arc<str>,mut mask:u64,ordinal:u32)->Result<()>{
        self.ensure_word(word)?;
        let entry=self.words.get_mut(word).unwrap();entry.total.observe(ordinal)?;entry.roots|=mask;
        while mask!=0{
            let root=mask.trailing_zeros() as u8;mask&=mask-1;
            self.source(word,&(root,key.clone()),definition)?.observe(ordinal)?;
        }
        Ok(())
    }
    pub fn merge(&mut self,other:&Self,cancel:&AtomicBool)->Result<()>{
        if let Some(target)=self.configured.as_mut(){
            return target.merge(other.configured.as_ref().ok_or("关键词分组方式不一致")?,cancel);
        }
        require(other.configured.is_none(),"关键词分组方式不一致")?;
        for (word,source) in &other.words{
            cancelled(cancel)?;self.ensure_word(word)?;
            let target=self.words.get_mut(word).unwrap();target.total.merge(&source.total)?;target.roots|=source.roots;
            for (key,attribution) in &source.sources{
                cancelled(cancel)?;
                self.source(word,key,&attribution.definition)?.merge(&attribution.counter)?;
            }
        }
        Ok(())
    }
    pub fn emit(&self,out:&mut Output<'_>,item:Option<&str>,cancel:&AtomicBool)->Result<()>{
        require(self.configured.is_none(),"关键词分组方式不一致")?;
        for (word,entry) in &self.words{
            cancelled(cancel)?;
            out.line(&json!({"kind":"keyword","itemId":item,"word":word.as_ref(),"count":entry.total.count,"files":entry.total.files,"roots":entry.roots}))?;
            for ((root,_),source) in &entry.sources{
                cancelled(cancel)?;
                let definition:Value=serde_json::from_str(&source.definition)?;
                out.line(&json!({"kind":"keyword-source","itemId":item,"word":word.as_ref(),"root":root,
                    "definition":definition,"count":source.counter.count,"files":source.counter.files}))?;
            }
        }
        Ok(())
    }

    pub fn emit_styled(&self,out:&mut Output<'_>,layout:&mut super::report_layout::Layout,path:&str,roots:&[Value],
        complete:bool,cancel:&AtomicBool)->Result<()>{
        let status=if complete { "已确认" } else if layout.standard {
            "仅含已确认部分，次数和文件数为下限，不能当作完整总数。"
        } else { "仅含已确认部分，次数和文件数为下限" };
        let label=|index:usize|->Result<String>{
            let root=roots.get(index).ok_or("关键词规则编号无效")?;
            Ok(format!("{}. {}",index+1,field(root,"name")?))
        };
        if let Some(configured)=&self.configured{
            let mut entries=configured.entries.iter().map(|((root,_),entry)|Ok((*root,serde_json::from_str::<Value>(&entry.definition)?,entry)))
                .collect::<Result<Vec<_>>>()?;
            entries.sort_by(|a,b|a.0.cmp(&b.0)
                .then_with(||a.1["text"].as_str().unwrap_or("").encode_utf16().cmp(b.1["text"].as_str().unwrap_or("").encode_utf16()))
                .then_with(||a.1["kind"].as_str().cmp(&b.1["kind"].as_str())));
            for (root,definition,entry) in entries{
                cancelled(cancel)?;
                let name=label(root as usize)?;
                let configured=field(&definition,"text")?;
                let condition=condition_label(&definition,layout.standard)?;
                layout.keyword_row(out,[path,&name,configured,&condition,"配置词合计","",&entry.total.count.to_string(),&entry.total.files.to_string(),status])?;
                for (word,counter) in &entry.variants{
                    cancelled(cancel)?;
                    layout.keyword_row(out,[path,&name,configured,&condition,"实际匹配词",word,&counter.count.to_string(),&counter.files.to_string(),status])?;
                }
            }
            return Ok(());
        }
        for (word,entry) in &self.words{
            cancelled(cancel)?;
            let names=(0..roots.len()).filter(|index|entry.roots & (1 << index)!=0).map(label)
                .collect::<Result<Vec<_>>>()?.join("、");
            layout.keyword_row(out,[path,&names,"","跨规则按实际文字精确合并","实际文字合计",word,
                &entry.total.count.to_string(),&entry.total.files.to_string(),status])?;
            for ((root,_),source) in &entry.sources{
                cancelled(cancel)?;
                let definition:Value=serde_json::from_str(&source.definition)?;
                let name=label(*root as usize)?;
                let condition=condition_label(&definition,layout.standard)?;
                layout.keyword_row(out,[path,&name,field(&definition,"text")?,&condition,"配置词来源（可重叠）",word,
                    &source.counter.count.to_string(),&source.counter.files.to_string(),status])?;
            }
        }
        Ok(())
    }
}

// Read the entire strict stream once to validate all envelopes and capture
// the final reset epoch's definitions and position relations. Then join
// sorted physical terms to those relations; sort only compact attribution
// rows by logical ordinal for deduplicated per-word/per-source counts.
pub(super) fn verify(input:&mut File,expected:u64,root_count:usize,alternatives:bool,configured:bool,
    ordinal_comparison:Option<(&mut OrdinalGroups,&mut Classify<'_>)>,cancel:&AtomicBool)->Result<Counts>{
    require((1..=64).contains(&root_count)&&input.metadata()?.len()<=TRANSFER_LIMIT,"关键词证据范围无效")?;
    input.seek(SeekFrom::Start(0))?;
    let mut reader=BufReader::with_capacity(65536,&mut *input);
    let mut line=Vec::new();let mut bytes=0u64;let mut reset=None;
    let mut definitions=BTreeMap::new();let mut definition_bytes=0usize;let mut used=HashSet::new();
    let mut positions:Vec<Relation>=Vec::new();let mut ordinal=0u32;
    let mut previous_position=None;let mut previous_term=None;
    while let Some(v)=next_record(&mut reader,&mut line)?{
        cancelled(cancel)?;bytes+=line.len() as u64;
        match envelope(&v)?{
            "reset"=>{
                require(v["slot"]==-1&&v["definition"].is_null()&&v["position"].is_null()&&blank(&v),"关键词重置记录无效")?;
                reset=Some(bytes);definitions.clear();definition_bytes=0;used.clear();positions.clear();
                ordinal=0;previous_position=None;previous_term=None;
            },
            "definition"=>{
                require(reset.is_some()&&v["position"].is_null()&&blank(&v),"关键词定义记录无效")?;
                let n=slot(&v)?;let value=definition(&v["definition"])?;
                require(value.len()<=16*1024*1024-definition_bytes&&!definitions.contains_key(&n),"关键词定义重复或超限")?;
                definition_bytes+=value.len();definitions.insert(n,value);
            },
            "position"=>{
                require(reset.is_some()&&v["slot"]==-1&&v["definition"].is_null()&&blank(&v),"关键词位置记录无效")?;
                let position=&v["position"];
                let key=record_valid(position,root_count,alternatives)?.ok_or("关键词位置不能重置")?;
                require(previous_position.is_none_or(|p|p<key),"关键词逻辑命中顺序无效")?;
                let extra=usize::from(!position["alternative"].is_null());
                require(positions.len()+1+extra<=RELATION_LIMIT,"关键词物理位置超过候选预算")?;
                positions.push(Relation::new(position,ordinal)?);
                if extra!=0{positions.push(Relation::new(&position["alternative"],ordinal)?);}
                ordinal+=1;previous_position=Some(key);
            },
            "term"=>{
                require(reset.is_some(),"关键词缺少重置记录")?;
                let (key,slot,_,_)=term(&v,root_count,&definitions)?;
                require(previous_term.is_none_or(|p|p<=key),"关键词物理位置顺序无效")?;
                used.insert(slot);previous_term=Some(key);
            },
            _=>return Err("未知关键词记录类型".into())
        }
    }
    drop(reader);
    let start=reset.ok_or("关键词报告缺少重置记录")?;
    require(ordinal as u64==expected&&used.len()==definitions.len(),"关键词逻辑命中数或定义使用不一致")?;
    positions.sort_unstable_by_key(Relation::key);
    require(positions.windows(2).all(|w|w[0].key()<w[1].key()),"关键词物理位置重复归入逻辑命中")?;
    let mut words=Words::default();let mut attributed=Vec::new();
    let mut index=0usize;let mut mask=0u64;let mut current=None;let mut word_id=0u32;let mut slots=HashSet::new();
    input.seek(SeekFrom::Start(start))?;
    let mut reader=BufReader::with_capacity(65536,input);
    while let Some(v)=next_record(&mut reader,&mut line)?{
        cancelled(cancel)?;
        if envelope(&v)?!="term"{continue;}
        let (key,slot,roots,word)=term(&v,root_count,&definitions)?;
        if current!=Some(key){
            if current.is_some(){
                require(mask==positions[index].roots,"关键词物理位置根掩码不完整")?;index+=1;
            }
            let relation=positions.get(index).ok_or("关键词额外物理位置")?;
            require(relation.key()==key&&relation.hash==word_hash(word)?,"关键词与历史物理位置文字不一致")?;
            word_id=words.id(word)?;slots.clear();mask=0;current=Some(key);
        }
        let relation=&positions[index];
        require(words.text[word_id as usize].as_ref()==word&&roots&relation.roots==roots&&slots.insert(slot),
            "关键词重复归属、实际文字或根掩码不一致")?;
        mask|=roots;
        require(attributed.len()<ATTRIBUTION_LIMIT,"关键词归属记录超过候选预算")?;
        attributed.push(Attribution{ordinal:relation.ordinal,word:word_id,slot,roots});
    }
    if current.is_some(){require(mask==positions[index].roots,"关键词最终位置根掩码不完整")?;index+=1;}
    require(index==positions.len(),"关键词缺少物理位置归属")?;
    drop(positions);
    let normalized = if let Some((groups,classify))=ordinal_comparison{
        let mut keys=BTreeMap::new();
        let mut insensitive=Vec::new();
        for (&slot,definition) in &definitions{
            cancelled(cancel)?;
            let value:Value=serde_json::from_str(definition)?;
            let fold=value["matchCase"]==false&&!(value["kind"]=="fuzzy"&&!value["legacyLikeProfile"].is_null());
            if fold{insensitive.push(Arc::from(field(&value,"text")?));}
            keys.insert(slot,(value,fold));
        }
        groups.resolve(insensitive,classify,cancel)?;
        Some(keys.into_iter().map(|(slot,(mut value,fold))|->Result<(u16,Arc<str>)>{
            if fold{
                let representative = &groups.words[field(&value,"text")?];
                if value["text"].as_str() != Some(representative.as_ref()){
                    value["text"]=json!(representative.as_ref());
                    return Ok((slot,Arc::from(serde_json::to_string(&value)?)));
                }
            }
            Ok((slot,definitions[&slot].clone()))
        }).collect::<Result<BTreeMap<_,_>>>()?)
    } else {
        None
    };
    let keys = normalized.as_ref().unwrap_or(&definitions);
    if configured{
        attributed.sort_unstable_by_key(|a|(a.ordinal,a.slot,a.word));
        let mut counts=ConfiguredCounts::default();
        for a in attributed{
            cancelled(cancel)?;
            counts.observe(&words.text[a.word as usize],&keys[&a.slot],&definitions[&a.slot],a.roots,a.ordinal)?;
        }
        return Ok(Counts{configured:Some(counts),..Default::default()});
    }
    attributed.sort_unstable_by_key(|a|(a.ordinal,a.word,a.slot));
    let mut counts=Counts::default();
    for a in attributed{
        cancelled(cancel)?;
        counts.observe(&words.text[a.word as usize],&keys[&a.slot],&definitions[&a.slot],a.roots,a.ordinal)?;
    }
    Ok(counts)
}

fn condition_label(value:&Value,standard:bool)->Result<String>{
    let kind=match field(value,"kind")?{
        "literal"=>"文字","legacy-pattern"=>"旧词表样式","fuzzy"=>"相似文字","visual-pattern"=>"可视样式",
        _=>return Err("关键词类型无效".into()),
    };
    let mut parts=vec![kind.to_owned(),if value["matchCase"]==true{"区分大小写".into()}else{"不区分大小写".into()}];
    if value["wholeWords"]==true{parts.push("整词".into());}
    let label_separator = if standard { "：" } else { " " };
    if let Some(profile)=value["legacyLikeProfile"].as_u64(){
        let label = if standard {
            ["较严格", "适中", "较宽松"][profile as usize].to_owned()
        } else { profile.to_string() };
        parts.push(format!("旧版相似方式{label_separator}{label}"));
    }
    else if let Some(edits)=value["maximumEdits"].as_u64(){parts.push(format!("最大差异 {edits}"));}
    for (key,label) in [("legacyLineLength","旧行长"),("firstLine","起始行"),("lastLine","结束行")]{
        if let Some(number)=value[key].as_u64(){parts.push(format!("{label} {number}"));}
    }
    for (key,label) in [("visualExpression","表达式"),("referenceCaseExpression","参考表达式")]{
        if let Some(text)=value[key].as_str(){parts.push(format!("{label}{label_separator}{text}"));}
    }
    Ok(parts.join(if standard { "；" } else { " · " }))
}
